using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Playback;

/// <summary>
/// Manages independent playback queues per Echo device with persistence.
/// Queues are stored in a ConcurrentDictionary keyed by device ID and
/// persisted to individual JSON files in the plugin data directory.
/// Writes are debounced to avoid excessive I/O during rapid queue changes.
/// </summary>
public sealed class DeviceQueueManager : IDisposable
{
    /// <summary>
    /// The ONE persistence contract for queue files (camelCase member naming).
    /// Internal for the InternalsVisibleTo test seam: the legacy-shape fixtures
    /// write their files through THIS options instance, so a naming-policy
    /// change cannot silently strand a fixture's member names in
    /// <see cref="DeviceQueue.LegacyAndUnknownMembers"/> (the fold would skip
    /// them and the pin would degrade to vacuous green with no obvious cause).
    /// </summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly TimeSpan DebounceInterval = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, DeviceQueue> _queues = new(StringComparer.Ordinal);
    private readonly KeyedOneShotDebounce _debounce = new(DebounceInterval);

    /// <summary>
    /// JF-655: the per-device ACTIVE-AUDIO flag, the event-owned playback signal the
    /// re-launch paths gate on. Deliberately a manager-level store, NOT a
    /// <see cref="DeviceQueue"/> field: it must never reach the persisted queue
    /// files, because a restart-persisted active flag would read as truth on a fresh
    /// boot and re-launch stale audio (the exact bug class JF-655 closes). Being
    /// in-memory on the DI-singleton manager, a plugin/process start begins with
    /// every flag clear by construction; only a live <c>PlaybackStarted</c> event
    /// sets one again.
    /// DRIFT GUARD (review finding, accepted as a parallel store rather than derived
    /// from <see cref="Playback.PlaybackReportOrdering"/>'s LastStart/PendingStop):
    /// that state is static and token-keyed where tests need per-instance isolation,
    /// so the two live in parallel by design; a future TERMINAL-event path (a new
    /// stop-shaped AudioPlayer event consumer) must update BOTH stores (the clear
    /// here plus the ordering registration) or the flag and the ordering state will
    /// disagree about whether the device is playing.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _activeAudioPlaybackDevices = new(StringComparer.Ordinal);

    /// <summary>
    /// JF-858: the in-memory link from a device to the video-audio STREAM KEY its
    /// most recent plugin-served VideoApp launch minted (deviceId -&gt;
    /// <see cref="VideoAudioStreamLedgerLink"/>). Written beside the launch's
    /// <see cref="RecordLastPlayed"/> call by the linked launch sites (the two
    /// VideoApp-audio builders plus the episode-remux arm of the last-played
    /// interceptor; the writer set is enumerated on
    /// <see cref="RecordVideoAudioStreamLink"/>), read by
    /// <see cref="RefreshLastPlayedStampForStream"/> when a segment fetch
    /// observes the stream being consumed live. Manager-level in-memory like the
    /// JF-655 flag and deliberately NOT a <see cref="DeviceQueue"/> field: it must
    /// never reach the persisted queue files, because a restart-persisted link
    /// would let a fresh process's segment fetches keep refreshing a stamp for a
    /// launch it never served (stale over-freshness); a process start begins with
    /// every link clear, and only a real launch in THIS process re-arms one.
    /// </summary>
    private readonly ConcurrentDictionary<string, VideoAudioStreamLedgerLink> _videoAudioStreamLinks = new(StringComparer.Ordinal);

    /// <summary>
    /// JF-918 (upstream issue #43): the stream-launch ownership index (item key
    /// "N" -&gt; the device whose AudioPlayer.Play directive created the stream),
    /// the join key that attributes an AudioPlayer EVENT to the device that
    /// launched the stream it reports. On hardware whose voice endpoint and
    /// playback endpoint are two different Alexa deviceIds (Sonos Era with
    /// Alexa built-in; multi-room group coordinators), intents arrive from the
    /// voice device while playback events arrive from the playback endpoint,
    /// and every per-device store keyed by the RAW event deviceId (the Jellyfin
    /// session the funnel resolves, this manager's queues, repeat/shuffle/
    /// launch scopes) would read an empty second identity instead of the
    /// launching device's state: album playback dies after every track. The
    /// ONE writer is <see cref="RecordLaunchBase"/> (every AudioPlayer.Play
    /// directive, ReplaceAll AND Enqueue, passes through it at the launch
    /// chokepoint; the Enqueue leg is what keeps the index alive across track
    /// boundaries, since track 2+ of a queue is enqueued by the event path, not
    /// launched by an intent); the ONE reader is <see cref="ResolveDeviceAlias"/>.
    /// In-memory by design, the JF-655 flag's freshness rule: a restart-persisted
    /// index would let a fresh process attribute events to a launch it never
    /// served, so a restart mid-playback leaves events unaliased (pre-fix
    /// behavior) until the next launch re-arms the entry. BOUNDED: the write
    /// path opportunistically drops entries older than
    /// <see cref="StreamOwnerTtl"/> once over <see cref="MaxStreamOwnerEntries"/>
    /// (a full sweep needs no lock; the values are immutable records and a
    /// concurrent reader can see either the live or the swept state, never a
    /// torn one). <see cref="Clear(string)"/> reclaims every entry a cleared
    /// device owns (the JF-739/JF-858 side-map discipline).
    /// </summary>
    private readonly ConcurrentDictionary<string, StreamLaunchOwner> _streamLaunchOwners = new(StringComparer.Ordinal);

    /// <summary>
    /// JF-918: one ownership entry: the launching device and when the directive
    /// was issued (the TTL stamp the bounded sweep reads).
    /// </summary>
    /// <param name="DeviceId">The device whose directive launched the stream.</param>
    /// <param name="WrittenAt">When the directive was issued.</param>
    private sealed record StreamLaunchOwner(string DeviceId, DateTimeOffset WrittenAt);

    /// <summary>
    /// JF-918: how old an ownership entry may be before the bounded sweep may
    /// drop it. Staleness is hygiene, not correctness (a REAL second device
    /// playing the same item re-points the entry at itself with its own launch,
    /// and <see cref="ResolveDeviceAlias"/>'s own-state gate independently
    /// refuses to re-attribute any device that holds queue or ledger state);
    /// the TTL only bounds the map's size for households that launch many items
    /// across many devices. Internal for the InternalsVisibleTo test seam (the
    /// caps idiom): the TTL-sweep pin seeds its boundary from this constant so
    /// a change cannot silently degrade it to vacuous green.
    /// </summary>
    internal static readonly TimeSpan StreamOwnerTtl = TimeSpan.FromHours(24);

    /// <summary>
    /// JF-918: the ownership index's soft cap. Over it, the write path sweeps
    /// expired entries; none expired means the map transiently over-runs the
    /// cap (the JF-723 over-cap tolerance class) rather than blocking the
    /// directive-time write. Internal for the InternalsVisibleTo test seam (the
    /// caps idiom), same as <see cref="MaxLaunchBaseEntries"/>.
    /// </summary>
    internal const int MaxStreamOwnerEntries = 512;

    /// <summary>
    /// JF-522: the launch-scope maps are the first per-item stores with writers on TWO
    /// threads (the request pipeline records at directive time; the AudioPlayer event
    /// thread promotes at PlaybackStarted), so unlike the sibling stores their
    /// mutations and reads serialize on this lock (the JF-425/JF-447 interleaving
    /// class: an unsynchronized Dictionary write can throw inside an event handler
    /// before the keep-alive ack Amazon requires).
    /// </summary>
    private readonly object _launchScopeLock = new();

    /// <summary>
    /// JF-739: the recently-recorded stamp registry backing the bounded-map
    /// trims' freshness rule (deviceId -> { "N" map key -> UtcNow stamp }).
    /// GUARDED BY <see cref="_launchScopeLock"/>: every stamp write
    /// (<see cref="StampRecentRecord"/>, called by all THREE bounded-map write
    /// paths: RecordLaunchBase, RecordStoppedPositionAndTrim,
    /// PromotePendingLaunchBase) and every consultation
    /// (<see cref="BuildTrimMembershipSet"/> from both trim families) already
    /// sits inside that lock's critical sections, so a plain dictionary is
    /// safe and the stamp becomes visible to a sibling trim atomically with
    /// the map write it protects. In-memory by design (no
    /// persisted shape change: any restart outlives the
    /// <see cref="RecentRecordFreshnessWindow"/>). HONEST BOUND: an ACTIVE
    /// device's registry holds only window-span records (every stamp write
    /// prunes that device's expired keys) and <see cref="Clear"/> reclaims a
    /// reset device wholesale; a device that bursts then goes SILENT pins its
    /// last write-window's stamps until process exit (nothing runs for a
    /// silent device), bounded by distinct-device count times writes per
    /// window - a few KB at displacement-storm scale, accepted over a sweep
    /// timer for 5-second-lifetime data.
    /// </summary>
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _recentRecordStamps = new(StringComparer.Ordinal);

    private TimeProvider _time = TimeProvider.System;

    /// <summary>
    /// JF-739: time source for the stamp registry (the write-side stamps and
    /// the trim-side expiry filter). READ-ONLY on every surface: production
    /// always runs on <see cref="TimeProvider.System"/>, and tests install a
    /// fake through <see cref="SetTimeForTest"/> to advance past
    /// <see cref="RecentRecordFreshnessWindow"/> deterministically instead of
    /// sleeping the window (the JF-424.2 seam shape, instance-scoped).
    /// </summary>
    public TimeProvider Time => _time;

    /// <summary>
    /// JF-739 (gate-marker GM-F3): the ONE test-only installer for
    /// <see cref="Time"/>, and it fails fast on a SECOND assignment: a manager
    /// left on a fake clock would freeze stamp expiry for every device on it,
    /// so with the per-test manager instances any second assignment is a
    /// fixture leaking its fake into a shared instance, and the guard turns
    /// that silent freeze into a loud test failure.
    /// </summary>
    internal void SetTimeForTest(TimeProvider provider)
    {
        if (!ReferenceEquals(_time, TimeProvider.System))
        {
            throw new InvalidOperationException(
                "JF-739: Time is already faked on this manager instance; a second SetTimeForTest means a fixture leaked its fake (stamp expiry would stay frozen for every device).");
        }

        _time = provider;
    }

    private readonly string _dataDirectory;
    private readonly ILogger<DeviceQueueManager> _logger;
    private volatile bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceQueueManager"/> class.
    /// Loads persisted queues from disk on startup.
    /// </summary>
    /// <param name="dataDirectory">The directory where queue state files are stored.</param>
    /// <param name="logger">Logger instance.</param>
    public DeviceQueueManager(string dataDirectory, ILogger<DeviceQueueManager> logger)
    {
        _dataDirectory = dataDirectory;
        _logger = logger;

        LoadAllFromDisk();
    }

    /// <summary>
    /// Gets the queue for a device, creating an empty one if none exists.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>The device's queue.</returns>
    public DeviceQueue GetOrCreateQueue(string deviceId)
    {
        return _queues.GetOrAdd(deviceId, _ => new DeviceQueue());
    }

    /// <summary>
    /// Gets the queue for a device WITHOUT creating one. Returns null if the
    /// device has no registered queue. Use this for read-only lookups (e.g.
    /// resolving the next item) to avoid synthesizing empty queue entries on
    /// every playback tick for devices that never registered a queue.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>The device's queue, or null if none exists.</returns>
    public DeviceQueue? GetQueue(string deviceId)
    {
        return _queues.TryGetValue(deviceId, out DeviceQueue? queue) ? queue : null;
    }

    /// <summary>
    /// The ONE enum-to-string translation for this manager's repeat-mode
    /// vocabulary ("None"/"One"/"All", the strings <see cref="SetQueue"/>,
    /// <see cref="SetRepeatMode"/> and <see cref="Advance"/> read and write),
    /// defined beside the vocabulary so a future mode addition cannot miss the
    /// mapping. The loop write (ProgressReporter.ApplyRepeatModeAsync) and every
    /// repeat read (ProgressReporter.ResolveRepeatMode) translate through here.
    /// </summary>
    /// <param name="mode">The repeat mode to translate.</param>
    /// <returns>The queue's repeat-mode string.</returns>
    internal static string ToQueueRepeatModeString(RepeatMode mode) => mode switch
    {
        RepeatMode.RepeatOne => "One",
        RepeatMode.RepeatAll => "All",
        _ => "None",
    };

    /// <summary>
    /// The ONE string-to-enum translation back from this manager's repeat-mode
    /// vocabulary; unknown or legacy values read as
    /// <see cref="RepeatMode.RepeatNone"/> (the
    /// conservative direction: an unreadable mode advances the queue instead of
    /// looping it forever). <see cref="Advance"/> compares through this helper
    /// so the comparison and the translation cannot drift apart.
    /// </summary>
    /// <param name="queueRepeatMode">The queue's repeat-mode string.</param>
    /// <returns>The parsed repeat mode.</returns>
    internal static RepeatMode FromQueueRepeatModeString(string? queueRepeatMode) => queueRepeatMode switch
    {
        "One" => RepeatMode.RepeatOne,
        "All" => RepeatMode.RepeatAll,
        _ => RepeatMode.RepeatNone,
    };

    /// <summary>
    /// JF-568: which directive route carried a recorded last play. The route, not
    /// the item KIND, is what distinguishes "an Episode the skill last launched via
    /// AudioPlayer" (the JF-507 audio-only transcode and the JF-589 audio-route
    /// episodes, where transport directives work) from "the same Episode launched
    /// via VideoApp" (where they do not).
    /// </summary>
    public enum LaunchRoute
    {
        /// <summary>An <c>AudioPlayer.Play</c> directive launched the stream.</summary>
        Audio,

        /// <summary>A <c>VideoApp.Launch</c> directive launched the stream.</summary>
        VideoApp,

        /// <summary>JF-894: a <c>VideoApp.Launch</c> directive launched a VERIFIED
        /// audiobook concat (the launch site's climb accepted a book folder, so the
        /// launch site KNOWS the medium is a book); since JF-898 the fresh launch's
        /// rejected-climb single-item arm mints it too (a book-intent launch whose
        /// climb failed closed, behind the book discriminator, so the intent is
        /// known even when the folder is not). Recorded as its own route value
        /// because the launch-time knowledge cannot be re-derived safely at
        /// classification time: the ledger item is the chapter leaf, which for the
        /// remapped rows (JF-784/JF-799) is plain Audio-typed, indistinguishable from
        /// seek-mode music by kind (a song sits directly inside its MusicAlbum, the
        /// same shape the verified climb accepts). The classification kernel answers
        /// <c>PlayingMedium.VideoAppAudiobook</c> for this route. Legacy entries
        /// persisted with the bare <see cref="VideoApp"/> name keep the pre-JF-894
        /// kind-ladder classification (no migration); an old plugin build reading a
        /// new file fails the route parse to null (the legacy tie) and degrades to
        /// the kind ladder the same way.</summary>
        VideoAppAudiobook
    }

    /// <summary>
    /// JF-894: the ONE "was this recorded by a VideoApp launch" route predicate
    /// (the enum is the single source of the family membership), consumed by the
    /// screen-owner belt and the RateItem keep-alive arm. A new VideoApp-family
    /// route value must be added HERE, not re-spelled at each reader.
    /// </summary>
    internal static bool IsVideoAppRoute(LaunchRoute? route)
        => route is LaunchRoute.VideoApp or LaunchRoute.VideoAppAudiobook;

    /// <summary>
    /// Records the last user-initiated play on a device. Called from the
    /// BuildAudioPlayerResponse chokepoint on every ReplaceAll play, so it captures
    /// all play paths (intent handlers, APL carousel taps, resume confirmations).
    /// This is the device-specific source of truth that survives VideoApp.Launch
    /// plays which do not update context.AudioPlayer.Token.
    /// JF-568: the launch route is recorded beside the item id (see
    /// <see cref="LaunchRoute"/>), and the short-circuit compares BOTH: the same
    /// item re-launched on the other route (a screenless-degrade play followed by a
    /// VideoApp play of the same item, or the BuildAudioPlayerResponse delegation
    /// that re-records inside BuildVideoAppAudioResponse) must update the route, not
    /// short-circuit on the unchanged item id.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID that was played.</param>
    /// <param name="launchRoute">The directive route that launched the item.</param>
    public void RecordLastPlayed(string deviceId, string itemId, LaunchRoute launchRoute)
    {
        DeviceQueue queue = GetOrCreateQueue(deviceId);
        string routeName = launchRoute.ToString();

        // Short-circuit when NOTHING changed: avoids timer churn and redundant
        // disk writes when the same item is replayed or re-issued on the same route.
        // The FRESHNESS STAMP still refreshes (JF-619 review): a relaunch is a real
        // "this is what the device is on now" event, and freezing the old stamp would
        // permanently lose arbitration to an older queue-pointer write.
        if (string.Equals(queue.LastPlayedItemId, itemId, StringComparison.Ordinal)
            && string.Equals(queue.LastPlayedLaunchRoute, routeName, StringComparison.Ordinal))
        {
            queue.LastPlayedWrittenAt = DateTime.UtcNow;
            SchedulePersistInternal(deviceId);
            return;
        }

        queue.LastPlayedItemId = itemId;
        queue.LastPlayedLaunchRoute = routeName;
        queue.LastPlayedWrittenAt = DateTime.UtcNow;
        SchedulePersistInternal(deviceId);

        _logger.LogDebug(
            "Recorded last played for device {DeviceId}: item={ItemId}, route={Route}",
            deviceId, itemId, routeName);
    }

    /// <summary>
    /// JF-984 (issue #50): the directive-time current-item write the JF-447 stop-order
    /// guard always assumed. The guard reads <see cref="DeviceQueue.CurrentItemId"/> as
    /// "the item the newest AudioPlayer.Play directive named, written strictly before
    /// the old stream's stop can arrive", but no launch path ever wrote it: the
    /// pointer's only production writers were the stop handler's own GUARDED write
    /// (blocked exactly when the guard fires), the near-track-end recovery pointer, and
    /// a test seam, so after a queue reset every real pause over a surviving queue
    /// contradicted the stale pointer, the guard fired, and it blocked the only
    /// mid-track write that could repair it (self-perpetuating; the reporter's
    /// every-pause misfire). This is the launch-side writer, called at the
    /// <c>PlaybackLaunchBuilder.BuildAudioPlayerResponse</c> chokepoint for every
    /// ReplaceAll directive issued through it (the same place the last-played ledger
    /// is recorded, so a launch cannot record one item and point at another for any
    /// codec-parseable id; an unparseable id records the ledger only, the pre-JF-984
    /// shape, which no production caller passes; the sleep-timer re-issues build
    /// their directives outside the chokepoint and replay the SAME item, so they
    /// neither need this write nor get it). It moves the queue index
    /// first when the item is queued (the MoveTo + pointer pair the stop handler and
    /// ShuffleOff already use, keeping CurrentIndex from desyncing from
    /// CurrentItemId for the index readers: Advance, LaunchRequest, FollowMe); a
    /// non-queued item keeps the stop handler's shape (MoveTo silently fails, the
    /// pointer still names the played item). The position is the stream's item-absolute
    /// START (launch base + rate-scaled directive offset: 0 for a fresh play, the
    /// resume point for a resume/atempo relaunch), so crash-resume and follow-me never
    /// read the previous item's position under the new item's name. HONEST BOUNDS
    /// (the GetLastPlayedSnapshot idiom): the lookup, move, and pointer assignment
    /// are un-locked, so a concurrent ReplaceQueue can strand this write on an
    /// orphaned queue object - the same caveat the stop handler's identical pair has
    /// always carried; the queue-building callers' SetQueue carries the pointer triple
    /// (CopySurvivingStores), so the post-launch reset does not lose it (EXCEPT the
    /// VideoApp-routed queue launches, whose resets drop the triple by design: those
    /// launches write no pointer, JF-990 in CopySurvivingStores).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The launched item ID in any GUID form (canonicalized to the dashed production pointer shape).</param>
    /// <param name="positionTicks">The item-absolute position the launched stream starts at.</param>
    public void RecordLaunchCurrentItem(string deviceId, string itemId, long positionTicks)
    {
        // Canonicalize through the shared codec (the stop handler stores the CLEAN
        // parsed id; a composite-suffixed launch id here would park a pointer no
        // reader compares equal and would never satisfy MoveTo's dashed membership).
        if (!StreamTokenCodec.TryGetItemId(itemId, out Guid parsed))
        {
            return;
        }

        string cleanItemId = parsed.ToString();
        DeviceQueue queue = GetOrCreateQueue(deviceId);
        if (!MoveTo(deviceId, cleanItemId))
        {
            // Non-queued single plays: MoveTo neither moved nor scheduled, so this
            // write's own mutation carries the persist duty (a successful MoveTo
            // already scheduled one; the debounce serializes the post-pointer state).
            SchedulePersistInternal(deviceId);
        }

        queue.SetCurrentItemPointer(cleanItemId, positionTicks);

        _logger.LogDebug(
            "Recorded launch current item for device {DeviceId}: item={ItemId}, startTicks={Ticks}",
            deviceId, cleanItemId, positionTicks);
    }

    /// <summary>
    /// Gets the last-played item ID for a device without creating a queue entry.
    /// Read-side counterpart to <see cref="RecordLastPlayed"/>. Returns null if the
    /// device has no recorded play.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>The last-played item ID, or null if none recorded.</returns>
    public string? GetLastPlayedItemId(string deviceId)
        => GetLastPlayedSnapshot(deviceId).ItemId;

    /// <summary>
    /// JF-626: the ledger's item id and route as ONE snapshot, read off a single
    /// queue lookup. The arbitration readers (PlaybackLaunchBuilder.ResolvePlayingMedium
    /// and ResolveCurrentPlayingItem) pair the two values into one verdict, and two
    /// independent reads could straddle a concurrent write, so every id+route
    /// consumer reads this snapshot instead. HONEST BOUNDS (JF-626 review): the
    /// single lookup removes the torn-READ shape entirely, but the pair is still
    /// not atomic against the write side (RecordLastPlayed assigns the id and the
    /// route in sequence), so a request thread interleaving between those two
    /// assignments can still observe the old id with the new route; only an
    /// immutable ledger entry (assigned as one reference) would close that.
    /// JF-789 added the freshness stamp (<see cref="DeviceQueue.LastPlayedWrittenAt"/>)
    /// as the third value, same single-lookup shape: the recency bounds (the
    /// resolver tail and the screen-owner belt) read it beside the pair, and the
    /// same honest-bounds caveat extends to it (RecordLastPlayed assigns the stamp
    /// last, so an interleaved reader can observe the old id with the NEW stamp;
    /// the stamp is refreshed on every relaunch, so a torn triple is at worst as
    /// permissive as the unbounded pre-JF-789 read for one request).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>The recorded item id, route, and freshness stamp; (null, null, null) when the device has nothing recorded.</returns>
    public (string? ItemId, LaunchRoute? Route, DateTime? WrittenAt) GetLastPlayedSnapshot(string deviceId)
    {
        return _queues.TryGetValue(deviceId, out DeviceQueue? queue)
            ? (queue.LastPlayedItemId, ParseRoute(queue.LastPlayedLaunchRoute), queue.LastPlayedWrittenAt)
            : (null, null, null);
    }

    /// <summary>
    /// JF-858: how stale the last-played stamp may be before a live segment
    /// observation refreshes it (<see cref="RefreshLastPlayedStampForStream"/>).
    /// Well under <see cref="LastPlayedRecencyWindow"/> (a live stream's stamp never
    /// ages past this interval plus one segment cadence, so window-bounded readers -
    /// the belt's hole arms, the resolver tail, the flat gates' window arm - keep
    /// their answers mid-playback at any session length), while capping the persist
    /// churn at roughly one debounced disk write per interval per playing device
    /// (segments arrive every few seconds; a per-segment refresh would schedule a
    /// persist per segment). Internal for the InternalsVisibleTo test seam (the
    /// caps idiom): the throttle pins seed their boundary from this constant so an
    /// interval change cannot silently degrade them to vacuous green.
    /// </summary>
    internal static readonly TimeSpan LastPlayedStampRefreshInterval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// JF-858 write side of the segment-observed stamp refresh: records that the
    /// device's most recent VideoApp-audio launch minted its stream URL under
    /// <paramref name="streamKey"/> while recording <paramref name="ledgerItemId"/>
    /// in the last-played ledger, so a later segment observation for that key can
    /// refresh the SAME ledger entry's freshness stamp
    /// (<see cref="RefreshLastPlayedStampForStream"/>). The writer set is the
    /// VideoApp launch sites whose streams the plugin's own segment endpoint
    /// serves: the two VideoApp-audio builders (<c>PlaybackLaunchBuilder.BuildVideoAppAudioResponse</c>
    /// and <c>BuildAudiobookResumeResponse</c>) plus the EPISODE-REMUX arm of
    /// <c>LastPlayedResponseInterceptor</c> (the JF-498 codec-routed movie/episode,
    /// whose segments the same endpoint serves under the item GUID), each calling
    /// this immediately beside its <see cref="RecordLastPlayed"/> call so the link
    /// and the ledger entry cannot describe different launches. Launches whose
    /// VideoApp stream is NOT a plugin endpoint (codec-compatible movies/episodes
    /// and live TV on the NATIVE <c>/Videos</c> URL) record no link deliberately:
    /// no plugin-side observation exists for those streams, and their belt
    /// protection never depends on the window anyway (a resolvable video-kind
    /// entry classifies through the UNBOUNDED kind ladder, the belt's
    /// classifier-first arm).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID (the link key, same as the ledger key).</param>
    /// <param name="streamKey">The URL key the stream was minted under (any GUID format; normalized internally to the ONE map-key rule).</param>
    /// <param name="ledgerItemId">The item id the same launch recorded in the ledger (any GUID format; normalized internally to the ONE map-key rule).</param>
    public void RecordVideoAudioStreamLink(string deviceId, string streamKey, string ledgerItemId)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(streamKey) || string.IsNullOrEmpty(ledgerItemId))
        {
            return;
        }

        _videoAudioStreamLinks[deviceId] = new VideoAudioStreamLedgerLink(
            NormalizeToMapKeyFormat(streamKey),
            NormalizeToMapKeyFormat(ledgerItemId));
    }

    /// <summary>
    /// JF-858 refresh side: a GetSegment fetch for the stream keyed
    /// <paramref name="streamKey"/> is the plugin's only observable proof that a
    /// VideoApp stream is being consumed LIVE (segment requests are
    /// anonymous - no device, user, or api key, the position tracker's own doc), so
    /// this refreshes the freshness stamp of every device whose launch link names
    /// the key, throttled to <see cref="LastPlayedStampRefreshInterval"/>. This is
    /// the write-side half that shrinks the belt's JF-789 ACCEPTED RESIDUAL to
    /// nothing: a belt-only session longer than the recency window (the seek-mode
    /// same-item shape, an album concat past its first hour) kept belt protection
    /// only while its launch stamp stayed fresh; with segments refreshing the
    /// stamp, a genuinely live stream never ages out and only truly idle devices
    /// do. GUARDS (the JF-694 write-gate discipline, applied to this new write):
    /// (1) the LINK gate - only devices that launched this exact stream through a
    /// linked launch site in THIS process are refreshed (a bare segment fetch for
    /// an unlinked key, e.g. a stale browser tab on an old token-gated URL from
    /// before a restart, refreshes nothing); (2) the LEDGER-MATCH gate - only when
    /// the device's ledger still names the linked item (compared through the ONE
    /// map-key rule on BOTH sides, so a dashed-vs-"N" format drift can never
    /// silently disarm the refresh; a later launch that rewrote the ledger owns
    /// the stamp now, its own link or route governs); (3) the THROTTLE gate - a
    /// stamp younger than the interval is left alone, so per-segment fetches
    /// coalesce into one persist cadence; (4) the WINDOW gate - a stamp already
    /// outside <see cref="LastPlayedRecencyWindow"/> is NOT refreshed: the refresh
    /// EXTENDS a within-window session, it never RESURRECTS an aged entry.
    /// Segment requests are anonymous, so a SIBLING device playing the same
    /// stream cannot be told from this device, and without the window gate that
    /// sibling's fetches would keep a co-listed idle device's entry fresh forever
    /// (the cross-device resurrect shape); with it, a device stops being
    /// refreshable exactly when its own stamp would have aged out anyway. The
    /// honest residual: a stream PAUSED past the whole window and then resumed by
    /// touch (no voice relaunch to re-record) keeps the belt's documented aged
    /// behavior until the next launch - the restart-straddle's sibling. A NULL
    /// stamp is deliberately NOT refreshed: null is the legacy tie (the window
    /// doc's policy) and already reads as within-window, so refreshing it would
    /// only disturb <see cref="GetDeviceResumePointer"/>'s null-stamp tie rule.
    /// The stamp write is the same un-locked field assignment
    /// <see cref="RecordLastPlayed"/> performs, inside the same
    /// <see cref="GetLastPlayedSnapshot"/> honest-bounds caveat (a torn read is at
    /// worst as permissive as the unbounded pre-JF-789 read for one request). A
    /// device whose queue was cleared drops its link here (defense-in-depth;
    /// <see cref="Clear"/> is the canonical reclaim).
    /// </summary>
    /// <param name="streamKey">The segment URL's item id (any GUID format; normalized through the ONE map-key rule).</param>
    public void RefreshLastPlayedStampForStream(string streamKey)
    {
        if (string.IsNullOrEmpty(streamKey))
        {
            return;
        }

        string key = NormalizeToMapKeyFormat(streamKey);
        foreach (KeyValuePair<string, VideoAudioStreamLedgerLink> link in _videoAudioStreamLinks)
        {
            if (!string.Equals(link.Value.StreamKey, key, StringComparison.Ordinal))
            {
                continue;
            }

            DeviceQueue? queue = GetQueue(link.Key);
            if (queue == null)
            {
                // The cleared/reset device: the link is dead weight, reclaim it.
                _videoAudioStreamLinks.TryRemove(link.Key, out _);
                continue;
            }

            if (string.IsNullOrEmpty(queue.LastPlayedItemId)
                || !string.Equals(NormalizeToMapKeyFormat(queue.LastPlayedItemId), link.Value.LedgerItemId, StringComparison.Ordinal))
            {
                continue;
            }

            DateTime now = DateTime.UtcNow;
            if (queue.LastPlayedWrittenAt is not { } stamp
                || now - stamp < LastPlayedStampRefreshInterval
                || now - stamp >= LastPlayedRecencyWindow)
            {
                continue;
            }

            queue.LastPlayedWrittenAt = now;
            SchedulePersistInternal(link.Key);
            _logger.LogDebug(
                "Refreshed last-played stamp for device {DeviceId}: live segment observation for stream {StreamKey}",
                link.Key, key);
        }
    }

    /// <summary>
    /// JF-691: record the enqueue as the device was told it: the AudioPlayer token
    /// the directive's <c>ExpectedPreviousToken</c> names, and the item the
    /// directive carries. The ONE writer is the
    /// <c>PlaybackLaunchBuilder.BuildAudioPlayerResponse</c> chokepoint; the reader
    /// and the rationale live on
    /// <c>PlaybackFinishedEventHandler.EnqueuedForThisBoundary</c> (see
    /// <see cref="DeviceQueue.LastEnqueueAfterToken"/>). Short-circuits when
    /// NOTHING changed (the RecordLastPlayed idiom): Amazon multi-fires
    /// NearlyFinished, and identical re-enqueues must not churn the persist timer.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID (the device-store key).</param>
    /// <param name="afterToken">The stream token the enqueue was issued after.</param>
    /// <param name="nextItemId">The item ID the enqueued stream will play.</param>
    public void RecordEnqueue(string deviceId, string afterToken, string nextItemId)
    {
        DeviceQueue queue = GetOrCreateQueue(deviceId);
        if (string.Equals(queue.LastEnqueueAfterToken, afterToken, StringComparison.Ordinal)
            && string.Equals(queue.LastEnqueueNextItemId, nextItemId, StringComparison.Ordinal))
        {
            return;
        }

        queue.LastEnqueueAfterToken = afterToken;
        queue.LastEnqueueNextItemId = nextItemId;
        SchedulePersistInternal(deviceId);

        _logger.LogDebug(
            "Recorded enqueue for device {DeviceId}: afterToken={AfterToken}, nextItem={NextItemId}",
            deviceId, afterToken, nextItemId);
    }

    /// <summary>
    /// JF-910 read side of the JF-691 enqueue record: whether a SAME-ITEM repeat
    /// is still PENDING on the device, i.e. the loop-off race shape. True when a
    /// loop mode is set on the queue, the record's after-token IS the given
    /// current stream token (the enqueued follow-up was issued after the stream
    /// the request context still echoes, so it has not started playing), and the
    /// recorded next item names that same stream's item. The after-token compare
    /// is Ordinal (stream identity: the record stores the raw
    /// <c>ExpectedPreviousToken</c> twin) while the next-item compare goes
    /// through the codec (item identity: a generation-suffixed enqueued token
    /// still names its item); once the enqueued stream starts, the context token
    /// no longer Ordinal-equals the record's after-token and this answers false.
    /// A sequential advance to a DIFFERENT item never trips it. ACCEPTED
    /// same-item shapes that do: RepeatAll over a single-item queue (the wrap
    /// enqueues the only member) and a user-initiated same-item AddToQueue/PlayNext
    /// issued while a loop is on; both are indistinguishable from the repeat
    /// artifact and clearing them on LoopOff matches the user's ask.
    /// Takes the CALLER'S queue snapshot: a LoopOff gate must pass the queue it
    /// read BEFORE its SetRepeatMode write (the pre-write mode is one of the
    /// legs), and re-fetching here could observe a SetQueue replacement between
    /// the two reads (the torn-read window the rehydration helper documents).
    /// </summary>
    /// <param name="queue">The caller's pre-write queue snapshot (null answers false).</param>
    /// <param name="currentStreamToken">The raw AudioPlayer token of the request context.</param>
    /// <returns>True when a pending same-item repeat is recorded for the current stream.</returns>
    internal static bool HasPendingSameItemRepeat(DeviceQueue? queue, string? currentStreamToken)
        => queue != null
            && FromQueueRepeatModeString(queue.RepeatMode) != RepeatMode.RepeatNone
            && string.Equals(queue.LastEnqueueAfterToken, currentStreamToken, StringComparison.Ordinal)
            && StreamTokenCodec.NamesItem(currentStreamToken, queue.LastEnqueueNextItemId);

    /// <summary>
    /// JF-920: the COMPARE-AND-CLAIM clear behind the Finished path's ignored-
    /// ENQUEUE fallback. Amazon multi-fires terminal events (the same multi-fire
    /// the JF-691 record doc names), and the fallback waits a multi-second grace
    /// BEFORE launching, so two concurrent duplicate Finished events can both
    /// pass their verdicts; an unconditional <see cref="ClearEnqueueRecord"/>
    /// would then let both launch. The claim is atomic under
    /// <see cref="_launchScopeLock"/>: it clears the record ONLY when the
    /// record's after-token still names the caller's boundary, so exactly one
    /// concurrent caller wins the boundary's fallback launch.
    /// </summary>
    /// <param name="deviceId">The device whose record is claimed.</param>
    /// <param name="afterToken">The boundary's finished stream token the caller verified before its grace.</param>
    /// <returns>True when the caller won the claim (the record named this boundary and is now cleared); false when another caller already claimed or replaced it.</returns>
    internal bool TryClaimEnqueueRecordForLaunch(string deviceId, string afterToken)
    {
        lock (_launchScopeLock)
        {
            if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue)
                || !string.Equals(queue.LastEnqueueAfterToken, afterToken, StringComparison.Ordinal))
            {
                return false;
            }

            queue.LastEnqueueAfterToken = null;
            queue.LastEnqueueNextItemId = null;
        }

        SchedulePersistInternal(deviceId);
        _logger.LogDebug("Claimed the enqueue record for the fallback launch on device {DeviceId}", deviceId);
        return true;
    }

    /// <summary>
    /// JF-910 retire side of the JF-691 enqueue record: the clear that must
    /// accompany a ClearQueue(CLEAR_ENQUEUED) that removes a pending enqueue.
    /// The record is the durable twin of a directive the device was told about;
    /// once that directive's stream is retired device-side, the record describes
    /// an enqueue that no longer exists, and its stale after-token would make
    /// <c>PlaybackFinishedEventHandler.EnqueuedForThisBoundary</c> pass for the
    /// finishing boundary (the keep-alive arm answers as if playback continued,
    /// leaving the session open over a device that stopped). A null record is
    /// the same state a device with no enqueue ever issued reads (the Finished
    /// veto's deleted-successor shape).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID (the device-store key).</param>
    internal void ClearEnqueueRecord(string deviceId)
    {
        if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            return;
        }

        if (queue.LastEnqueueAfterToken == null && queue.LastEnqueueNextItemId == null)
        {
            return;
        }

        queue.LastEnqueueAfterToken = null;
        queue.LastEnqueueNextItemId = null;
        SchedulePersistInternal(deviceId);

        _logger.LogDebug("Cleared the enqueue record for device {DeviceId}", deviceId);
    }

    /// <summary>
    /// JF-655: marks the device as ACTIVELY playing AudioPlayer audio. Written by the
    /// <c>PlaybackStarted</c> event handler only: the Echo sending that event is the
    /// platform's own playback report, and no launch-site shortcut may set it (the
    /// e2e/simulated environment fires no events, so a directive-time setter would
    /// pin the flag on devices where nothing ever played).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    public void MarkAudioPlaybackStarted(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        _activeAudioPlaybackDevices[deviceId] = 1;
    }

    /// <summary>
    /// JF-655: clears the device's active-audio flag. Written by the
    /// Stopped/Finished/Failed event handlers for every NON-displacement terminal
    /// event: the stream that stopped is the one the flag names. DISPLACEMENT
    /// terminal events (a newer stream already started; the displaced old stream's
    /// late Stopped/Finished/Failed) must NOT clear, because the device is actively
    /// playing the newer stream (code-review finding: Started(new) can be processed
    /// before the displaced Stopped(old)).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    public void MarkAudioPlaybackStopped(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        _activeAudioPlaybackDevices.TryRemove(deviceId, out _);
    }

    /// <summary>
    /// JF-655 read side: whether a <c>PlaybackStarted</c> is currently in effect for
    /// the device (no terminal event since). In-memory only: false on a fresh
    /// manager (plugin/process start) even for devices whose persisted ledger
    /// entries survive, which is the property the re-launch gates rely on.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>True when the device has an active AudioPlayer stream per its events.</returns>
    public bool IsAudioPlaybackActive(string deviceId)
        => !string.IsNullOrEmpty(deviceId) && _activeAudioPlaybackDevices.ContainsKey(deviceId);

    /// <summary>
    /// JF-619: the ONE device resume truth-source. The queue pointer
    /// (<see cref="DeviceQueue.CurrentItemId"/>, written by AudioPlayer stop events and,
    /// since JF-984, at the ReplaceAll launch chokepoint by
    /// <see cref="RecordLaunchCurrentItem"/>) and
    /// the last-played record (<see cref="DeviceQueue.LastPlayedItemId"/>, written at
    /// launch time by <c>RecordLastPlayed</c>, video-inclusive) used to be read by
    /// DIFFERENT entry points (bare ResumeIntent vs the LaunchRequest offer), so one
    /// device could offer two different resumes. The resolver picks the pointer with
    /// the FRESHER write stamp, with a grace window: a stop event for the song a voice
    /// request just paused can land seconds AFTER the launch it yielded to (the
    /// documented pause-on-voice-request shape), and within that window the
    /// LAUNCH-time record wins (launches express user intent; delayed stops are
    /// bookkeeping). Null stamps (pre-JF-619 files) keep the audio-biased queue
    /// pointer, matching the live semantics of "riprendi" after an interrupted song;
    /// UPGRADE-WINDOW TRANSIENT (review finding, accepted): an old file whose offer
    /// used to read the last-played record alone may name the audio item once after
    /// upgrade, until the first write to either store restores stamped arbitration.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>The winning item id and which store it came from; (null, QueuePointer) when the device has nothing recorded.</returns>
    public (string? ItemId, DeviceResumeSource Source) GetDeviceResumePointer(string deviceId)
    {
        if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            return (null, DeviceResumeSource.QueuePointer);
        }

        if (string.IsNullOrEmpty(queue.CurrentItemId))
        {
            return (queue.LastPlayedItemId, DeviceResumeSource.LastPlayed);
        }

        if (string.IsNullOrEmpty(queue.LastPlayedItemId))
        {
            return (queue.CurrentItemId, DeviceResumeSource.QueuePointer);
        }

        // Legacy files (either stamp null): the old tie rule, queue pointer wins.
        if (queue.CurrentItemWrittenAt is null || queue.LastPlayedWrittenAt is null)
        {
            return (queue.CurrentItemId, DeviceResumeSource.QueuePointer);
        }

        DateTime currentAt = queue.CurrentItemWrittenAt.Value;
        DateTime lastAt = queue.LastPlayedWrittenAt.Value;

        // Fresh stamps: newer wins, with the delayed-stop grace window tilted to the
        // launch-time record (a stop landing just after a newer launch is the pause
        // that voice request caused, not a fresher truth).
        return lastAt >= currentAt - LaunchVsStopGrace
            ? (queue.LastPlayedItemId, DeviceResumeSource.LastPlayed)
            : (queue.CurrentItemId, DeviceResumeSource.QueuePointer);
    }

    /// <summary>
    /// The delayed-stop grace window for <see cref="GetDeviceResumePointer"/>: a
    /// PlaybackStopped for the song a voice request paused routinely arrives seconds
    /// after the launch that request triggered, so a queue-pointer stamp inside this
    /// window after a launch-time record does not outrank it.
    /// </summary>
    private static readonly TimeSpan LaunchVsStopGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// JF-789: the playback-session recency window bounding the last-played
    /// ledger's ANSWERING roles: <c>PlaybackLaunchBuilder.ResolveCurrentPlayingItem</c>'s
    /// final non-displacement tail, and <c>PlaybackLaunchBuilder.ResolveScreenOwningMedium</c>'s
    /// belt (both read the stamp through <see cref="GetLastPlayedSnapshot"/>).
    /// Outside the window the ledger stops answering "this is what the device is
    /// on now": the tail resolves nothing and the belt lets the classifier's own
    /// answer stand, so idle devices get their families' no-media tells instead
    /// of acting on (or refusing over) a days-old playback. The evidence-backed
    /// resolver arms (the live mismatched-token displacement, the AudioPlayer
    /// token, the session items) are deliberately NOT bounded by this window:
    /// each is backed by a request-carried or session-held fact, not by the
    /// launch-time ledger write alone. The classifier's ledger-only route/kind
    /// ladder (<c>PlaybackLaunchBuilder.ResolvePlayingMedium</c>) itself REMAINS
    /// unbounded: the belt's classifier-first arm keeps its JF-789 stance (the
    /// resolvable video-kind ladder refuses at any age, pinned by the loop
    /// suite's days-old-resolvable proof), and the belt's two hole arms stay
    /// window-bounded exactly as JF-789 shipped them. JF-858 bounded the FLAT
    /// TRANSPORT GATES instead, at the call sites (the per-family red proofs
    /// JF-789 demanded): Pause/Next/Previous/Repeat now read the corroborated
    /// classifier answer (<c>PlaybackLaunchBuilder.ResolvePlayingMediumForFlatTransportGate</c>),
    /// which keeps a VideoApp-family answer only when live evidence exists
    /// (the ONE HasCurrentPlaybackEvidence predicate) OR the entry is within
    /// THIS window, so the aged evidence-free idle shape no longer refuses at
    /// those gates. That corroborated composite deliberately pairs this window
    /// with the evidence arm, because the flat gates must keep refusing on LIVE
    /// long-session shapes (minute 61 of a movie, whose stamp is aged but whose
    /// session-held item is evidence) - the shape a window-only bound would
    /// have wrongly released.
    /// One further route-only reader stays deliberately unbounded (JF-789
    /// review): RateItem's keep-alive check
    /// (<c>RateItemIntentHandler.PlayingMediumIsVideoAppAudio</c>,
    /// <see cref="IsVideoAppRoute"/> true attaches the NowPlaying keep-alive,
    /// both VideoApp routes since JF-894). Its failure asymmetry is
    /// the opposite of the gates: attaching on an aged entry only renders an
    /// extra document, while refusing on a live one dismisses a playing player
    /// (the JF-635 bug the keep-alive exists to prevent), so the conservative
    /// direction is to keep attaching.
    /// VALUE (60 minutes, no device evidence backs any number today): the WIDEST
    /// of the 30-60 minute playback-session range the JF-789 plan names, chosen so
    /// the bound bites only clearly-idle devices; a shorter window would start
    /// refusing mid-session shapes (a long album, a movie's second hour) whose
    /// only session evidence is the ledger.
    /// NULL-STAMP POLICY (legacy tie): a null stamp (pre-JF-619 files, and files
    /// persisted between JF-568 and JF-619 that carry a route but no stamp)
    /// resolves as WITHIN the window, so old files keep the pre-JF-789 unbounded
    /// behavior exactly as <see cref="GetDeviceResumePointer"/> treats null
    /// stamps as the legacy tie; the first <see cref="RecordLastPlayed"/> after
    /// upgrade restores stamped arbitration.
    /// </summary>
    public static readonly TimeSpan LastPlayedRecencyWindow = TimeSpan.FromMinutes(60);

    /// <summary>
    /// JF-789 read side of <see cref="LastPlayedRecencyWindow"/>: is the ledger
    /// entry's write stamp fresh enough for the ledger's answering roles? Null
    /// stamps are the legacy tie (within the window; see the window's doc).
    /// </summary>
    /// <param name="writtenAt">The stamp read beside the ledger pair.</param>
    /// <returns>True when the entry may answer as current evidence.</returns>
    public static bool IsWithinLastPlayedRecencyWindow(DateTime? writtenAt)
        => writtenAt is null || writtenAt.Value >= DateTime.UtcNow - LastPlayedRecencyWindow;

    /// <summary>Which store a JF-619 device resume pointer came from.</summary>
    public enum DeviceResumeSource
    {
        /// <summary>The AudioPlayer stop-event queue pointer (audio-biased on ties).</summary>
        QueuePointer,

        /// <summary>The last-played record, written by launch-time recording (video-inclusive).</summary>
        LastPlayed,
    }

    /// <summary>
    /// JF-858: the launch-time pairing a VideoApp launch leaves for the
    /// segment-observed stamp refresh - the stream URL's key (the concat parent or
    /// the single item, whichever the URL was minted under) beside the ledger item
    /// id the SAME launch recorded, so a segment observation can be routed back to
    /// exactly the ledger entry it proves live (the URL key alone cannot: the
    /// concat shapes record a CHAPTER/TRACK leaf in the ledger while the segments
    /// name the parent folder).
    /// </summary>
    /// <param name="StreamKey">The stream URL's item key, "N"-normalized at the writer.</param>
    /// <param name="LedgerItemId">The item id the same launch passed to <see cref="RecordLastPlayed"/>, "N"-normalized at the writer (the refresh compares the ledger side through the same rule).</param>
    internal readonly record struct VideoAudioStreamLedgerLink(string StreamKey, string LedgerItemId);

    /// <summary>The route-name parse shared by the snapshot read (null on legacy or unparsable names).</summary>
    private static LaunchRoute? ParseRoute(string? routeName)
        => Enum.TryParse<LaunchRoute>(routeName, out LaunchRoute route) ? route : null;

    /// <summary>
    /// The ONE writer for a launch scope. JF-637 enforced the base/rate pairing
    /// with a three-helper lockstep family over four half-maps; JF-648 moved
    /// the invariant into the data structure (base and rate are one
    /// <see cref="LaunchScope"/> value in one dictionary entry), so the pairing
    /// can no longer be broken by any write, the trim's eviction order, or the
    /// reset-carry, and the family collapses to this single setter. The
    /// pending/active target is the caller's choice:
    /// <see cref="RecordLaunchBase"/>'s enqueued branch writes pending; its
    /// active branch writes active and removes the item's pending scope (the
    /// new stream supersedes the still-pending enqueue);
    /// <see cref="PromotePendingLaunchBase"/> moves the extracted pending
    /// scope here. The ONE tolerated legacy shape (a pre-JF-636 base persisted
    /// with no rate, folded with a null rate) is documented on
    /// <see cref="LaunchScope"/>.
    /// </summary>
    private static void WriteLaunchScope(Dictionary<string, LaunchScope> scopes, string key, long baseMs, int ratePerMille)
    {
        scopes[key] = new LaunchScope { BaseMs = baseMs, RatePerMille = ratePerMille };
    }

    /// <summary>
    /// JF-522 launch-scope write: records the item-absolute base of the
    /// <c>AudioPlayer.Play</c> directive just issued for an item on a device. An
    /// ENQUEUED directive routes to <see cref="DeviceQueue.PendingLaunchScopes"/>
    /// (promoted to active at the item's next PlaybackStarted, keeping the running
    /// stream's active scope intact for wrapped/repeat-one queues); every other
    /// behavior routes to <see cref="DeviceQueue.ActiveLaunchScopes"/> and retires
    /// any pending entry for the same item (the new stream supersedes it). Keys are
    /// normalized to "N" format, matching the writer/reader event handlers' codec
    /// parsing. Short-circuits on an unchanged value (the
    /// <see cref="RecordLastPlayed"/> shape) to avoid persist churn.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID the directive launches (any GUID format).</param>
    /// <param name="baseMs">The item-absolute launch base in milliseconds (the minted
    /// <c>?start=</c> on the transcode route, 0 on the raw-static route).</param>
    /// <param name="enqueued">True when the directive plays <c>Enqueue</c>/<c>ReplaceEnqueued</c>.</param>
    /// <param name="ratePerMille">The stream's playback rate in per-mille form (JF-636:
    /// 1000 = identity, the raw-static/transcode streams; 750..2000 = an atempo
    /// stream whose device offsets must scale before composing the base).</param>
    /// <remarks>JF-723: the entry this call writes is exempt from this call's own
    /// cap-pressure trim (see <see cref="TrimLaunchBaseIfNeeded"/>), because the
    /// launch build runs before the queue commit on the play paths and the trim
    /// would otherwise judge the fresh entry against the OLD queue's membership.
    /// JF-739: the entry is additionally exempt from EVERY trim inside the
    /// freshness window (<see cref="StampRecentRecord"/>), which closes the
    /// sibling-trim half of that same derive-to-commit ordering.</remarks>
    public void RecordLaunchBase(string deviceId, string itemId, long baseMs, bool enqueued, int ratePerMille = 1000)
    {
        if (!StreamTokenCodec.TryGetItemId(itemId, out Guid parsedItemId))
        {
            return;
        }

        string key = parsedItemId.ToString("N");

        // JF-918: the ownership write sits BEFORE the lock and before the
        // unchanged-value short-circuits below: every directive (a fresh launch
        // AND an identical re-issue) must stamp this device as the stream's
        // owner, or a short-circuited repeat directive would leave a previous
        // device's stale entry attracting the events for the stream it no
        // longer owns. No queue is created here (an unattributed-device guard:
        // GetOrCreateQueue would synthesize an empty queue entry and poison
        // ResolveDeviceAlias's own-state gate against the very alias it grants).
        StampStreamOwner(key, deviceId);

        lock (_launchScopeLock)
        {
            DeviceQueue queue = GetOrCreateQueue(deviceId);

            // JF-739: every launch record (fresh write OR unchanged-value
            // short-circuit) refreshes the freshness stamp BEFORE the branch:
            // the entry this call writes or leaves in place must survive ANY
            // sibling trim inside the derive-to-commit window, not just this
            // call's own trim (the relaunch precedent is RecordLastPlayed's
            // JF-619 stamp refresh).
            StampRecentRecord(deviceId, key);

            if (enqueued)
            {
                if (queue.PendingLaunchScopes.TryGetValue(key, out LaunchScope? existingPending)
                    && existingPending.BaseMs == baseMs
                    && existingPending.RatePerMille == ratePerMille)
                {
                    return;
                }

                WriteLaunchScope(queue.PendingLaunchScopes, key, baseMs, ratePerMille);
            }
            else
            {
                // The short-circuit considers the RATE too (JF-636): a speed change
                // re-launches from the same content position, so base and rate are
                // independent (base 0 at 1.5x, then base 0 at 2.0x); skipping on an
                // unchanged base alone would leave the stale rate composing the new
                // stream's offsets.
                if (queue.ActiveLaunchScopes.TryGetValue(key, out LaunchScope? existingActive)
                    && existingActive.BaseMs == baseMs
                    && existingActive.RatePerMille == ratePerMille
                    && !queue.PendingLaunchScopes.ContainsKey(key))
                {
                    return;
                }

                WriteLaunchScope(queue.ActiveLaunchScopes, key, baseMs, ratePerMille);

                // The new stream supersedes the still-pending enqueue: retire
                // its pending scope (base and rate together, structurally).
                queue.PendingLaunchScopes.Remove(key);
            }

            TrimLaunchBaseIfNeeded(deviceId, queue, key);
        }

        SchedulePersistInternal(deviceId);

        _logger.LogDebug(
            "Recorded {Scope} launch base for device {DeviceId}: item={ItemId}, base={BaseMs}ms, rate={RatePerMille}/1000",
            enqueued ? "pending" : "active", deviceId, itemId, baseMs, ratePerMille);
    }

    /// <summary>
    /// JF-522: promotes an item's pending (enqueued) launch base to active, called
    /// when the item's stream starts. No-op without a pending entry (a ReplaceAll
    /// launch already wrote active at directive time; a pre-deploy enqueue left none,
    /// and the stale active entry of an older stream of the same item is then left to
    /// the runtime guard at the writers). Unparsable item IDs are ignored.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The started item ID (any GUID format; composite stream
    /// tokens must be codec-parsed by the caller first).</param>
    public void PromotePendingLaunchBase(string deviceId, string itemId)
    {
        if (!StreamTokenCodec.TryGetItemId(itemId, out Guid parsedItemId)
            || !_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            return;
        }

        string key = parsedItemId.ToString("N");
        long baseMs;
        int ratePerMille;
        lock (_launchScopeLock)
        {
            if (!queue.PendingLaunchScopes.Remove(key, out LaunchScope? pending))
            {
                return;
            }

            // JF-636: the rate rides with its base (an atempo stream enqueued into a
            // wrapped queue scales its offsets from the moment it starts). The
            // null half is the tolerated pre-JF-636 legacy shape (a pending base
            // persisted before the rate existed, folded with a null rate); see
            // LaunchScope.
            baseMs = pending.BaseMs;
            ratePerMille = pending.RatePerMille ?? 1000;
            WriteLaunchScope(queue.ActiveLaunchScopes, key, baseMs, ratePerMille);

            // JF-739 (gate-marker GM-F1): the promotion is the launch family's
            // THIRD write into the bounded maps, and the freshness rule must
            // cover it: the promote typically fires LONG after the enqueue's
            // stamp expired (enqueue, then the track starts later), and
            // CopySurvivingStores can have carried the pending pair across a
            // queue replace whose ItemIds do not contain the item, so without
            // a fresh stamp here the just-promoted ACTIVE scope is non-queued
            // and immediately evictable by the next sibling trim (the
            // JF-723/JF-739 silent-loss class: the stream plays while the
            // readers compose base 0 / rate identity).
            StampRecentRecord(deviceId, key);
        }

        SchedulePersistInternal(deviceId);

        _logger.LogDebug(
            "Promoted pending launch base to active for device {DeviceId}: item={ItemId}, base={BaseMs}ms, rate={RatePerMille}/1000",
            deviceId, itemId, baseMs, ratePerMille);
    }

    /// <summary>
    /// JF-522 read side: the ACTIVE launch base for an item on a device (the stream
    /// most recently started on it, or issued via ReplaceAll), without creating a
    /// queue entry. Null means no launch scope is recorded (pre-deploy launch, cleared
    /// queue file): callers treat null as base 0.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID in any GUID format (normalized to "N").</param>
    /// <returns>The active launch base in milliseconds, or null when none.</returns>
    public long? GetActiveLaunchBase(string deviceId, string itemId)
    {
        if (!StreamTokenCodec.TryGetItemId(itemId, out Guid parsedItemId)
            || !_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            return null;
        }

        lock (_launchScopeLock)
        {
            return queue.ActiveLaunchScopes.TryGetValue(parsedItemId.ToString("N"), out LaunchScope? scope)
                ? scope.BaseMs
                : null;
        }
    }

    /// <summary>
    /// JF-636 rate half of the launch-scope read: the ACTIVE playback rate for an
    /// item on a device, the rate of the stream whose events must scale their raw
    /// device offsets. Null means no rate is recorded (no scope at all, or the
    /// tolerated pre-JF-636 scope folded with a null rate, see
    /// <see cref="LaunchScope"/>). Most callers compose no scaling for null and
    /// for 1000 alike; SetPlaybackSpeed's cycle-step is the one consumer that
    /// DISTINGUISHES them (null seeds the step from the user's standing
    /// preference, the reason the fold preserves null rather than normalizing
    /// to 1000).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID in any GUID format (normalized to "N").</param>
    /// <returns>The active playback rate in per-mille form, or null when none.</returns>
    public int? GetActivePlaybackRate(string deviceId, string itemId)
        => GetActiveLaunchScope(deviceId, itemId).RatePerMille;

    /// <summary>
    /// JF-636: BOTH halves of the launch scope in ONE lock acquisition. The base
    /// and its rate are written together under <c>_launchScopeLock</c>; reading
    /// them through the two individual getters can straddle a concurrent
    /// <see cref="RecordLaunchBase"/> and pair base1 with rate2, so every reader
    /// that uses both values (the event-side composition, the resume rebase)
    /// reads them through this combined snapshot instead.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID in any GUID format (normalized to "N").</param>
    /// <returns>The active launch base in milliseconds (null when none) and the active playback rate in per-mille form (null when none).</returns>
    public (long? BaseMs, int? RatePerMille) GetActiveLaunchScope(string deviceId, string itemId)
    {
        if (!StreamTokenCodec.TryGetItemId(itemId, out Guid parsedItemId)
            || !_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            return (null, null);
        }

        string key = parsedItemId.ToString("N");
        lock (_launchScopeLock)
        {
            return queue.ActiveLaunchScopes.TryGetValue(key, out LaunchScope? scope)
                ? (scope.BaseMs, scope.RatePerMille)
                : (null, null);
        }
    }

    /// <summary>
    /// JF-918 write side: stamps a device as the owner of the stream its
    /// AudioPlayer.Play directive just created, and opportunistically bounds the
    /// map (expired entries first; over-cap tolerance when all entries are
    /// fresh). LAST-WRITE-WINS is the intended semantics: a second device
    /// launching the SAME item re-points the entry at itself, exactly what the
    /// displaced-device events need to NOT be re-attributed (their own ledger
    /// and queue state independently refuse the alias too; see
    /// <see cref="ResolveDeviceAlias"/>).
    /// </summary>
    /// <param name="key">The item key in "N" form (the codec-parsed directive item).</param>
    /// <param name="deviceId">The device issuing the directive.</param>
    private void StampStreamOwner(string key, string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        _streamLaunchOwners[key] = new StreamLaunchOwner(deviceId, Time.GetUtcNow());

        if (_streamLaunchOwners.Count <= MaxStreamOwnerEntries)
        {
            return;
        }

        DateTimeOffset now = Time.GetUtcNow();
        foreach (KeyValuePair<string, StreamLaunchOwner> entry in _streamLaunchOwners)
        {
            if (now - entry.Value.WrittenAt >= StreamOwnerTtl)
            {
                _streamLaunchOwners.TryRemove(new KeyValuePair<string, StreamLaunchOwner>(entry.Key, entry.Value));
            }
        }
    }

    /// <summary>
    /// JF-918 read side (upstream issue #43): given the deviceId a request
    /// CARRIES and the stream token it references, return the deviceId that
    /// should own the request's per-device state. On hardware whose voice
    /// endpoint and playback endpoint are different Alexa deviceIds (Sonos Era
    /// with Alexa built-in), AudioPlayer events arrive from the playback
    /// endpoint while the queue, session, repeat mode, and launch scopes all
    /// live under the voice endpoint that launched the stream; resolving this
    /// alias at the request funnel lets the event read the launching device's
    /// state (album auto-advance, loop, positions) instead of a freshly created
    /// empty identity. Callers restrict this to CONTROL-shaped requests
    /// (AudioPlayer events, PlaybackController tap commands): an intent can
    /// CREATE per-device state, and aliasing a state-creating request onto the
    /// launch device would let a lagging context token overwrite the live
    /// queue (code-review JF-918 finding 1).
    /// The alias grants ONLY when BOTH of these hold (the gate, each leg
    /// independently load-bearing):
    /// 1. the token parses (through <see cref="StreamTokenCodec"/>, composite
    ///    sleep/launch tokens included) to an item with a LIVE ownership entry
    ///    naming a DIFFERENT device;
    /// 2. the requesting device is COMPLETELY stateless: no queue items AND an
    ///    empty last-played ledger. This is the durable shape of the playback
    ///    endpoint (it never issues directives or intents, so no launch write
    ///    ever lands under its id), and any prior launch makes a device real:
    ///    its ledger is a single last-played slot, so a ledger that merely
    ///    "does not name this item" could advance away and strand the
    ///    protection (code-review JF-918 finding 2). A pre-fix empty-queue
    ///    file with empty ledger (old event-side writes) still qualifies.
    /// Failure of either leg returns the requester's own id unchanged, which
    /// is exactly today's single-device behavior. ACCEPTED RESIDUAL: a user
    /// clearing a real device's queue mid-playback (Clear removes the whole
    /// queue object including its ledger) momentarily returns it to the
    /// stateless shape; the same-seconds cross-device same-item launch that
    /// would then misattribute one in-flight event is the same accepted race
    /// window class the JF-858 link reclaim documents.
    /// </summary>
    /// <param name="requestDeviceId">The raw deviceId from the request context.</param>
    /// <param name="streamToken">The AudioPlayer stream token the request references (the event's own token, or the context playback state's).</param>
    /// <returns>The canonical deviceId for per-device state: the launching device when aliased, otherwise the requester's own id.</returns>
    public string ResolveDeviceAlias(string requestDeviceId, string? streamToken)
    {
        if (string.IsNullOrEmpty(requestDeviceId)
            || string.IsNullOrEmpty(streamToken)
            || !StreamTokenCodec.TryGetItemId(streamToken, out Guid parsedItemId))
        {
            return requestDeviceId;
        }

        string key = parsedItemId.ToString("N");
        if (!_streamLaunchOwners.TryGetValue(key, out StreamLaunchOwner? owner)
            || string.Equals(owner.DeviceId, requestDeviceId, StringComparison.Ordinal))
        {
            return requestDeviceId;
        }

        // The stateless gate: any queue item or any ledger entry makes the
        // requester a real playback device that owns streams under its own id.
        if (_queues.TryGetValue(requestDeviceId, out DeviceQueue? ownQueue)
            && (ownQueue.ItemIds.Count > 0 || !string.IsNullOrEmpty(ownQueue.LastPlayedItemId)))
        {
            return requestDeviceId;
        }

        // No per-event log here (JF-683 one-line discipline): the funnel's single
        // Information line covers exactly this request set.
        return owner.DeviceId;
    }

    /// <summary>
    /// JF-375 test/record seam: sets the queue's live now-playing pointer exactly
    /// as the PlaybackStopped event path does (CurrentItemId + CurrentPositionTicks).
    /// Follow-me reads this as its freshest cross-device position signal.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID in any GUID format (normalized to "N").</param>
    /// <param name="positionTicks">The playback position in ticks.</param>
    internal void RecordNowPlaying(string deviceId, string itemId, long positionTicks)
    {
        if (!Guid.TryParse(itemId, out Guid parsed))
        {
            return;
        }

        DeviceQueue queue = GetOrCreateQueue(deviceId);
        // The PRODUCTION pointer shape: PlaybackStoppedEventHandler stores the
        // dashed Guid.ToString() form, not "N" (review C1 - the read must stay
        // format-agnostic because this is what it sees in the wild).
        queue.SetCurrentItemPointer(parsed.ToString(), positionTicks);
    }

    /// <summary>
    /// JF-375 test/record seam: writes the durable per-item position store as the
    /// PlaybackStopped event path does (ItemPositions, "N"-keyed), WITHOUT a
    /// JF-812 kind stamp: the write never stamps, so a FRESH entry stays
    /// kindless (which the deep-resume valve conservatively releases, the
    /// pre-JF-812 shape) while an entry stamped by a resolved stop KEEPS its
    /// stamp (BuildPositionRecord's preserve rule; a position-only write is not
    /// evidence the item changed kind).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID in any GUID format (normalized to "N").</param>
    /// <param name="positionTicks">The playback position in ticks.</param>
    internal void RecordItemPosition(string deviceId, string itemId, long positionTicks)
    {
        if (!Guid.TryParse(itemId, out Guid parsed) || positionTicks <= 0)
        {
            return;
        }

        // Gate-marker tail F2: the write seam locks too - the dictionary write can
        // race a locked read's enumeration mid-resize otherwise.
        lock (_launchScopeLock)
        {
            DeviceQueue queue = GetOrCreateQueue(deviceId);
            string key = parsed.ToString("N");
            // Position-only write (the pre-JF-812 shape): stampedKind null, so
            // an existing kind stamp rides along untouched.
            queue.ItemPositions[key] = BuildPositionRecord(queue.ItemPositions, key, positionTicks, stampedKind: null);
        }
    }

    /// <summary>
    /// JF-860: the ONE constructor for a stored position record, owning the
    /// kind-stamp preservation contract in a single place. A non-null
    /// <paramref name="stampedKind"/> (the resolved stop's stamp) is written;
    /// null PRESERVES whatever kind the entry already carries, because a
    /// position-only write (the JF-375 seam) or an unresolved re-stop is not
    /// evidence the item changed kind (the JF-812 rule), and a fresh key folds
    /// to the DESIGNED kindless state (null Kind, the valve's conservative
    /// release).
    /// </summary>
    /// <param name="map">The position store the existing kind is read from.</param>
    /// <param name="key">The "N"-keyed item id.</param>
    /// <param name="ticks">The item-absolute position in ticks.</param>
    /// <param name="stampedKind">The resolved stop's kind stamp, or null to preserve.</param>
    /// <returns>The record to store for <paramref name="key"/>.</returns>
    private static ItemPositionRecord BuildPositionRecord(
        Dictionary<string, ItemPositionRecord> map,
        string key,
        long ticks,
        string? stampedKind)
        => new()
        {
            Ticks = ticks,
            Kind = stampedKind ?? map.GetValueOrDefault(key)?.Kind,
        };

    /// <summary>
    /// JF-581 read side: the stored per-item position (ItemPositions, written
    /// unconditionally by the PlaybackStopped handler) for an item on a device,
    /// without creating a queue entry. Null when no positive position is recorded.
    /// The plugin-owned store this exposes is immune to the server-side UserData
    /// write loss the resume seeds must survive (live incident 2026-09-16).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID in any GUID format (normalized to "N").</param>
    /// <returns>The stored position in ticks, or null when none.</returns>
    public long? GetStoredPositionTicks(string deviceId, string itemId)
    {
        if (!Guid.TryParse(itemId, out Guid parsedItemId))
        {
            return null;
        }

        // Gate-marker tail F2: the read takes _launchScopeLock like the aggregate
        // sibling HasAnyBookShapedStoredPosition: an unlocked TryGetValue can race the locked
        // structural write/trim in RecordStoppedPositionAndTrim mid-resize (Dictionary
        // is not thread-safe for concurrent read plus write; the die-before-the-ack
        // JF-425/JF-447/JF-738 class this store's contract names).
        lock (_launchScopeLock)
        {
            return _queues.TryGetValue(deviceId, out DeviceQueue? queue)
                && queue.ItemPositions.TryGetValue(parsedItemId.ToString("N"), out ItemPositionRecord? record)
                && record.Ticks > 0
                ? record.Ticks
                : null;
        }
    }

    /// <summary>
    /// JF-1008 (code-review round 1, the resurrection guard): clear one item's
    /// stored position. The natural-finish path calls this so a completed listen
    /// cannot leave its own older mid-listen stop behind: ItemPositions has no
    /// Played concept, and a stop at 45s that is later superseded by the track
    /// being heard to the end would otherwise resurrect at 45s on every future
    /// ask, forever (the finished listen is the later truth; the entry must not
    /// outlive it). The ONE removal API for the position map: same lock as every
    /// other ItemPositions access, debounced persist after a real removal.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID the stored position is scoped to.</param>
    /// <param name="itemId">The finished item, in any GUID format.</param>
    public void ClearStoredPosition(string deviceId, Guid itemId)
    {
        lock (_launchScopeLock)
        {
            if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue)
                || !queue.ItemPositions.Remove(itemId.ToString("N")))
            {
                return;
            }
        }

        SchedulePersistInternal(deviceId);
    }

    /// <summary>
    /// JF-1008 (code-review round 1, the album deep-resume valve): whether the
    /// device holds ANY stored position, without creating a queue entry. The
    /// album head's deep-resume discriminator cannot name the item it is looking
    /// for (the position may sit on a track beyond the fetched page), so it asks
    /// the store whether it holds anything at all, exactly the book head's
    /// <see cref="HasAnyBookShapedStoredPosition"/> shape; unlike the book valve
    /// there is NO kind filter, because the album path's positions ARE the
    /// song-shaped entries the book valve skips. Locked like every other
    /// whole-collection read of live state (the JF-425/JF-447/JF-738 class).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>True when at least one stored position is positive.</returns>
    public bool HasAnyStoredPosition(string deviceId)
    {
        lock (_launchScopeLock)
        {
            return _queues.TryGetValue(deviceId, out DeviceQueue? queue)
                && queue.ItemPositions.Values.Any(record => record.Ticks > 0);
        }
    }

    /// <summary>
    /// JF-797 (the book head's deep-resume discriminator), tightened JF-812:
    /// whether the device's queue holds a stored position entry that may be BOOK
    /// progress (ticks &gt; 0 and not stamped song-shaped), without creating a queue
    /// entry. The aggregate sibling of <see cref="GetStoredPositionTicks"/> on the
    /// same JF-581 read side: the discriminator cannot name the item it is looking
    /// for (progress may sit on a chapter beyond the fetched page), so it asks
    /// whether the store holds anything plausible; the whole-collection read stays
    /// here, on the owner of the store's layout and trim semantics, instead of
    /// reaching into the raw dictionaries at the call site.
    /// KIND SEMANTICS (JF-812): the write site stamps the stopped item's kind
    /// IN the position record (<see cref="DeviceQueue.ItemPositions"/>), and only
    /// entries stamped <see cref="PositionKindOther"/> (a resolved non-book item:
    /// plain songs, audio-route episodes) are skipped. KINDLESS entries (every
    /// entry on a pre-JF-812 store, and a write whose item could not be resolved;
    /// <see cref="ItemPositionRecord.Kind"/> null) still RELEASE: an old store's
    /// book position must keep the JF-581 guarantee (a server-side UserData
    /// write loss with the position only here), and the ambiguity of a missing
    /// stamp resolves toward the resume. The skip set is a DENY LIST by design
    /// (only the KNOWN song-shape skips), so an unrecognized future stamp also
    /// releases, the conservative side the valve has always erred on.
    /// Code-review F1 (JF-797): the enumeration runs under
    /// <see cref="_launchScopeLock"/> like every other whole-collection read of
    /// live state, because the locked write/trim path
    /// (<see cref="RecordStoppedPositionAndTrim"/>) can mutate the map
    /// mid-enumeration and the version check would throw on the request thread
    /// (the JF-425/JF-447/JF-738 class; the ItemIds twin is the locked read at
    /// <see cref="IsItemQueued"/>).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>True when at least one stored position is positive and not stamped song-shaped.</returns>
    public bool HasAnyBookShapedStoredPosition(string deviceId)
    {
        lock (_launchScopeLock)
        {
            // Ordinal string != (null-safe): a kindless record reads null Kind,
            // and null != "Other" releases; the kindless semantics live right
            // here. One map since JF-860: the scan is record-local, with no
            // cross-map lookup to drift out of pairing.
            return _queues.TryGetValue(deviceId, out DeviceQueue? queue)
                && queue.ItemPositions.Values.Any(record =>
                    record.Ticks > 0
                    && record.Kind != PositionKindOther);
        }
    }

    /// <summary>
    /// JF-581/JF-565: the ONE UserData-first, plugin-store-fallback resume-position
    /// resolution for a read-side seed. UserData is preferred (cross-client, survives
    /// plugin data loss); when it reads non-positive the plugin-owned
    /// <see cref="GetStoredPositionTicks"/> backs it up, because the live 2026-09-16
    /// incident proved the server-side UserData writes can be lost for Alexa sessions
    /// while this store (written unconditionally by the PlaybackStopped handler) held
    /// the real ticks. A PLAYED item is the exception: completion legitimately resets
    /// UserData to 0, and the store still holds an older mid-listen position that must
    /// not resurrect over the finished listen. Static (not instance) so a caller with
    /// no manager reference (cold plugin instance) resolves without a null dance; a
    /// null manager simply means no fallback arm.
    /// </summary>
    /// <param name="queueManager">The manager owning the per-item position store; null disables the fallback arm.</param>
    /// <param name="deviceId">The Alexa device ID the stored position is scoped to.</param>
    /// <param name="itemId">The item ID in any GUID format.</param>
    /// <param name="userDataTicks">The UserData playback position the caller already read (0 when unread).</param>
    /// <param name="userDataPlayed">Whether UserData marks the item Played.</param>
    /// <param name="logger">Optional logger; the seed fires an Information line (the server-side write-loss diagnostic).</param>
    /// <param name="logLabel">Caller identity for the seed log line.</param>
    /// <returns>The effective resume position in ticks (0 when nothing is stored).</returns>
    public static long ResolveResumeTicks(
        DeviceQueueManager? queueManager,
        string? deviceId,
        string itemId,
        long userDataTicks,
        bool userDataPlayed,
        ILogger? logger = null,
        string logLabel = "ResumeSeed")
    {
        if (userDataTicks > 0)
        {
            return userDataTicks;
        }

        if (userDataPlayed)
        {
            return 0;
        }

        long? storedTicks = queueManager?.GetStoredPositionTicks(deviceId ?? string.Empty, itemId);
        if (storedTicks != null)
        {
            logger?.LogInformation(
                "{Label}: item {ItemId} UserData position was 0 (server-side write loss, JF-581); seeded from ItemPositionState: {Ticks} ticks",
                logLabel, itemId, storedTicks.Value);
            return storedTicks.Value;
        }

        return 0;
    }

    /// <summary>
    /// JF-1025: the QueuePointer resume arm's played-elsewhere gate, made
    /// stamp-aware. For music, Jellyfin's Played flag is sticky on the server
    /// lines this plugin ships against: v12.0 removed the OnPlaybackStart
    /// reset of the flag for resume-capable items (v10.11.8's
    /// SessionManager.OnPlaybackStart still clears it at every listen start,
    /// the one line where a partial listen can reset it), and v12.4 goes
    /// further and freezes LastPlayedDate for an already-played item, so
    /// re-listening changes NEITHER field. An unconditional Played rejection
    /// on the queue-pointer arm therefore threw away the device pointer for
    /// any song the household had ever finished, and the post-stop one-shot
    /// resume fell to the server-side progress fallback (the 2026-09-22
    /// incident class; live evidence on the 12.4 box: both probe songs
    /// Played=true with months-old LastPlayedDate, every bare resume rejected
    /// as "marked played elsewhere"). The gate now means what its name says:
    /// the item counts as finished elsewhere only when the most recent listen
    /// that set Played began AFTER the pointer's write stamp
    /// (<see cref="DeviceQueue.CurrentItemWrittenAt"/>, written by the
    /// stop/nearly-finished handlers and the JF-984 directive-time launch
    /// writer). LastPlayedDate is the marker the server maintains at listen
    /// START for a not-yet-played item, so any FIRST finish after the stop
    /// trips the comparison (the v12.4 freeze is the START-stamp only: a
    /// foreign re-finish whose progress/stop reports land RE-STAMPS
    /// LastPlayedDate, so reporting clients are detected; the genuinely
    /// undetectable residual is the foreign re-LISTEN that never reports
    /// past the resume threshold, which no UserData gate can see); on the 10.11.8
    /// line a later partial listen also clears Played at its own start,
    /// which answers false here before any comparison. CONSERVATIVE NULLS:
    /// both keep the pre-JF-1025 rejection, following the codebase's
    /// null-stamp CONVENTION (a null stamp reads as the pre-stamp-era
    /// behavior) while deliberately answering a different question than
    /// <see cref="GetDeviceResumePointer"/>'s tie: the resolver's null tie
    /// hands ARBITRATION to the pointer, this gate still REJECTS on the flag,
    /// because a null pointer stamp means the pre-JF-619 legacy file whose
    /// finish cannot be dated against an undated stop; and a Played item
    /// with a null LastPlayedDate has no real server writer (every Played
    /// writer also stamps the date) and reads as undatable.
    /// </summary>
    /// <param name="userData">The user data read for the queue-pointer candidate; null when no session user resolved or the item did not materialize (answers false, as before JF-1025).</param>
    /// <param name="pointerWrittenAt">The JF-619 write stamp of the queue pointer the candidate came from; null on pre-JF-619 queue files.</param>
    /// <returns>True when the item should be treated as finished elsewhere since the device stop.</returns>
    internal static bool PlayedElsewhereSincePointerWrite(UserItemData? userData, DateTime? pointerWrittenAt)
    {
        if (userData?.Played != true)
        {
            return false;
        }

        if (pointerWrittenAt is null || userData.LastPlayedDate is null)
        {
            return true;
        }

        return userData.LastPlayedDate.Value > pointerWrittenAt.Value;
    }

    /// <summary>
    /// Bounds the two launch-scope dictionaries (the pending and active
    /// scope-per-key maps, JF-648) exactly like the sibling trims
    /// (JF-514/JF-522): over the cap, remove the oldest entries whose item is
    /// not in the current queue; entries for queued items all stay. The
    /// eviction's whole-scope atomicity (the JF-648 collapse), the JF-723
    /// exemption, and the JF-738 membership normalization are documented on
    /// the trim method itself (<see cref="TrimLaunchBaseIfNeeded"/>).
    /// Internal for the InternalsVisibleTo test seam (the VideoAudioCache /
    /// KeyedOneShotDebounce pattern): the JF-723 pins seed their cap pressure from
    /// this constant so a cap change cannot silently degrade them to vacuous green.
    /// </summary>
    internal const int MaxLaunchBaseEntries = 200;

    /// <summary>
    /// JF-723 (derive-to-commit window): the entry <see cref="RecordLaunchBase"/>
    /// just wrote is EXEMPT from this trim via <paramref name="freshlyRecordedKey"/>
    /// (treated as queued by THIS call's trim only). The play paths build the
    /// launch BEFORE committing the queue (the JF-687/JF-699/JF-713
    /// refusal-before-phantom-state ordering), so this trim runs while the OLD
    /// queue is still the stored one and the freshly launched item (on the
    /// playlist arms, an item of the queue that is ABOUT to be committed) is not
    /// in the membership the trim judges against. Without the exemption, a
    /// cap-pressure trim could evict the fresh entry mid-window, and its absence
    /// reads as base 0 / rate identity at every reader (a silent rate-identity on
    /// a nonzero-base launch). The exemption can leave a map at cap+1 until the
    /// next launch ages the entry (the same over-cap tolerance
    /// <see cref="TrimPositionMap"/> already grants queued-pinned maps); the entry
    /// is NOT immortal: the NEXT launch's trim evicts it if it is still neither
    /// queued nor fresh. SIBLING SCOPE (JF-739, fixed here): a SIBLING
    /// <see cref="RecordLaunchBase"/> interleaved inside the same derive-to-commit
    /// window (a PlaybackNearlyFinished enqueue or queue-editing launch between
    /// the build and the commit) runs THIS trim with only ITS key exempt, while
    /// the earlier entry's item is still absent from the STORED queue; the
    /// freshness stamps close that hole (every still-fresh key is as protected as
    /// a queued one, see <see cref="BuildTrimMembershipSet"/>), so
    /// the identity guard below is now the per-call fast path of the same rule
    /// rather than the whole protection.
    /// MEMBERSHIP (JF-738): the queued set is built through
    /// <see cref="NormalizeToMapKeyFormat(IEnumerable{string})"/>, so the stored queue's DASHED ids do
    /// protect the maps' "N"-keyed entries; before JF-738 the set was a raw
    /// ItemIds copy, never matched a key, and this trim ran as pure
    /// insertion/slot-order FIFO (which is how a fresh insert could be its own
    /// evictee at saturation); the exemption above held under BOTH behaviors by
    /// construction. Membership alone does NOT protect the derive-to-commit
    /// window's fresh entry (its item is not yet in the STORED queue), which is
    /// why the JF-739 stamps exist beside it.
    /// ATOMICITY (JF-648): the trim evicts WHOLE scopes (base and rate are one
    /// entry of the pending/active scope maps), so the pre-JF-648 residual (the
    /// four half-maps' independent per-map eviction splitting a legacy
    /// mixed-age pair near the cap) is structurally closed; red-proven by
    /// RecordLaunchBase_LegacyMixedAgeFileAtCap_TrimsWholeScopesNeverOneHalf_JF648.
    /// </summary>
    /// <param name="deviceId">The device whose launch-scope maps are bounded (the
    /// stamp registry key).</param>
    /// <param name="queue">The device queue whose two launch-scope maps are bounded.</param>
    /// <param name="freshlyRecordedKey">The "N"-normalized key RecordLaunchBase just
    /// wrote; never this trim's evictee (the JF-723 guard).</param>
    private void TrimLaunchBaseIfNeeded(string deviceId, DeviceQueue queue, string freshlyRecordedKey)
    {
        if (queue.ActiveLaunchScopes.Count <= MaxLaunchBaseEntries
            && queue.PendingLaunchScopes.Count <= MaxLaunchBaseEntries)
        {
            return;
        }

        // The JF-723 identity guard and the JF-739 freshness stamps ride the same
        // membership build: neither the just-recorded key nor any other
        // still-fresh entry is this trim's evictee.
        HashSet<string> queuedItems = BuildTrimMembershipSet(deviceId, queue, freshlyRecordedKey);
        TrimPositionMap(queue.ActiveLaunchScopes, queuedItems, MaxLaunchBaseEntries);
        TrimPositionMap(queue.PendingLaunchScopes, queuedItems, MaxLaunchBaseEntries);
    }

    /// <summary>
    /// JF-738: projects queue ItemIds into the bounded maps' own key format for
    /// the trims' queued-membership sets. Every bounded map on a device queue is
    /// keyed <c>ToString("N")</c> at its writers (<see cref="RecordLaunchBase"/>,
    /// <see cref="RecordItemPosition"/>, the PlaybackStopped position write)
    /// while production queue ItemIds are dashed <c>Guid.ToString()</c> (every
    /// <see cref="SetQueue"/> caller stores <c>i.Id.ToString()</c>;
    /// <see cref="Enqueue"/> stores dashed too), so a raw copy of
    /// <see cref="DeviceQueue.ItemIds"/> never matched a map key and the
    /// membership half of the trim policy was inert: the trims ran as pure
    /// insertion/slot-order FIFO and a QUEUED item's entry was evictable like
    /// any other. Entries that do not parse as a GUID keep their raw form, so a
    /// non-GUID key still compares equal to itself. Iterator form: both
    /// consumers sit behind their own count gates
    /// (<see cref="TrimLaunchBaseIfNeeded"/>'s two-map OR gate;
    /// <see cref="RecordStoppedPositionAndTrim"/>'s map-count gate), so the
    /// projection runs only when a map is OVER its cap (NOT a transient state
    /// for a fully-navigated queue, whose maps sit pinned at queue length; see
    /// <see cref="BuildTrimMembershipSet"/>'s honest-cost note), and
    /// <see cref="BuildTrimMembershipSet"/> drains it immediately into the
    /// capacity-hinted membership set (one set, shared by the launch-scope
    /// trim's two scope maps). JF-741: the per-element rule is the single-string
    /// core <see cref="NormalizeToMapKeyFormat(string)"/> (the ONE parse-or-raw
    /// rule, shared with AudiobookPositionTracker's NormalizeKey), not a local
    /// expression.
    /// </summary>
    /// <param name="itemIds">The stored queue's item ids, any GUID format.</param>
    /// <returns>The ids re-keyed to "N" where parseable, raw otherwise.</returns>
    internal static IEnumerable<string> NormalizeToMapKeyFormat(IEnumerable<string> itemIds)
    {
        foreach (string id in itemIds)
        {
            yield return NormalizeToMapKeyFormat(id);
        }
    }

    /// <summary>
    /// JF-741: the ONE single-string parse-or-raw canonicalization rule: any GUID
    /// format parses and re-keys to <c>ToString("N")</c>; a non-GUID string (and
    /// null/empty, which never parse) passes through unchanged at runtime. The
    /// non-nullable annotations deliberately match both pre-fold signatures (the
    /// fold changes nothing observable): no production caller passes null, and a
    /// contract-breaking null flows through raw exactly as both former copies
    /// did. Consumed by the enumerable projection above (the trim-membership
    /// re-key) AND by <c>AudiobookPositionTracker.NormalizeKey</c> (the tracker's
    /// record/read key agreement: the record path's dashed URL itemId and the
    /// resume path's "N" book key must land on ONE dictionary entry), so the rule
    /// can only change in one place. Do not re-inline a parse-or-raw copy at
    /// either consumer: the key-format mismatches this rule exists to prevent
    /// (JF-738's inert trim membership; the tracker's silent record/read drift)
    /// are exactly what a second, later-divergent copy reintroduces. HOME: this
    /// type is the rule's senior owner (the JF-738 membership re-key and the
    /// "N"-keyed bounded maps it serves); a neutral shared home (the filing's
    /// GuidKey alternative) is deliberately NOT taken while both consumers sit in
    /// this namespace. If a THIRD consumer outside Alexa/Playback ever appears,
    /// promote the rule to that neutral home in the same change (both structural
    /// pins name this type and move with it).
    /// </summary>
    /// <param name="itemId">The id, any GUID format (or any non-GUID string).</param>
    /// <returns>The id re-keyed to "N" when parseable as a GUID, the input otherwise.</returns>
    internal static string NormalizeToMapKeyFormat(string itemId)
    {
        return Guid.TryParse(itemId, out Guid parsed) ? parsed.ToString("N") : itemId;
    }

    /// <summary>
    /// JF-738: the ONE membership-set builder for the bounded-map trims: the
    /// stored queue's ids re-keyed to the maps' "N" format (through
    /// <see cref="NormalizeToMapKeyFormat(IEnumerable{string})"/>) plus the caller's fresh key (the
    /// JF-723 identity-guard shape: the entry a write just created is never that
    /// write's own trim's evictee; idempotent on an already-"N" key) UNION the
    /// device's unexpired JF-739 freshness stamps (see
    /// <see cref="StampRecentRecord"/>). Every <see cref="TrimPositionMap"/>
    /// WRITE-ADJACENT call site must consume its set through this builder: a
    /// raw <c>queue.ItemIds</c> set never matches an "N"-keyed map (the
    /// inert-membership bug JF-738 fixed), and the fresh-key guard and the
    /// freshness stamps belong beside the normalization, not re-derived per
    /// caller. The JF-739 stamps are why the builder is an INSTANCE method
    /// taking <paramref name="deviceId"/>: a sibling record interleaved inside
    /// the derive-to-commit window runs its trim with only its own key exempt
    /// while the earlier entry's item is still absent from the STORED queue,
    /// and in the queued-cap-pressure shape that fresh entry is the ONLY
    /// non-queued key, so the sibling's needed removal would evict it with
    /// certainty unless every still-fresh key joins the membership here. MUST
    /// be called under <see cref="_launchScopeLock"/> (the stamp registry's
    /// guard; both trim families already sit inside it). OVER-CAP TOLERANCE:
    /// fresh entries are unevictable for the window, so a write burst can
    /// leave a map at cap + (stamped keys in the window, BOTH families: the
    /// union is one shared registry by design, so a fresh LAUNCH record also
    /// shields that key's position entry and vice versa - deliberate, the
    /// coherent freshness rule of JF-739 DoD #2); bounded by the write rate
    /// and transient, the same tolerance class the JF-723 guard grants at
    /// cap+1.
    /// Capacity-hinted (queue size + the fresh key).
    /// HONEST COST (GM-F3): with membership restored, a map whose backing queue
    /// is fully navigated is pinned at QUEUE LENGTH, not at the cap (every
    /// queued item's entry stays), so an over-cap write on a large queue pays an
    /// O(queue-length) GUID normalization here, under
    /// <see cref="_launchScopeLock"/>; bounded by the write frequencies (a
    /// launch record, a qualifying stop), microseconds at playlist scale. The
    /// pin itself is the documented contract ("entries for queued items all
    /// stay"), not a leak.
    /// </summary>
    /// <param name="deviceId">The device whose stamps join the membership (the
    /// stamp registry key).</param>
    /// <param name="queue">The device queue whose ItemIds form the membership.</param>
    /// <param name="freshKey">The "N"-normalized key the caller's write just
    /// created; treated as queued by THIS trim only (the JF-723 guard).</param>
    /// <returns>The queued+fresh membership set in the maps' "N" key format.</returns>
    internal HashSet<string> BuildTrimMembershipSet(string deviceId, DeviceQueue queue, string freshKey)
    {
        HashSet<string> queuedItems = new(queue.ItemIds.Count + 1, StringComparer.OrdinalIgnoreCase);
        foreach (string normalizedId in NormalizeToMapKeyFormat(queue.ItemIds))
        {
            queuedItems.Add(normalizedId);
        }

        queuedItems.Add(freshKey);

        if (_recentRecordStamps.TryGetValue(deviceId, out Dictionary<string, DateTimeOffset>? deviceStamps))
        {
            DateTimeOffset now = Time.GetUtcNow();
            foreach (KeyValuePair<string, DateTimeOffset> stamp in deviceStamps)
            {
                if (now - stamp.Value < RecentRecordFreshnessWindow)
                {
                    queuedItems.Add(stamp.Key);
                }
            }
        }

        return queuedItems;
    }

    /// <summary>
    /// JF-739: how long a freshly recorded bounded-map entry stays exempt from
    /// EVERY trim, not just its own record's. The derive-to-commit window the
    /// sibling trims interleave into is sub-second; the window covers it plus
    /// launch-build latency with margin, and stays far under the
    /// <see cref="LaunchVsStopGrace"/> scale (a different, delayed-stop
    /// purpose). Internal for the InternalsVisibleTo test seam (the caps
    /// idiom): the aging pins advance the clock past this window to prove
    /// expiry under the rule ON, rather than disabling the rule.
    /// </summary>
    internal static readonly TimeSpan RecentRecordFreshnessWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// JF-739: stamps a bounded-map key as recently recorded (the THREE
    /// bounded-map write paths call this: <see cref="RecordLaunchBase"/> on
    /// every launch record, including its unchanged-value short-circuits per
    /// the JF-619 <see cref="RecordLastPlayed"/> relaunch precedent;
    /// <see cref="RecordStoppedPositionAndTrim"/> on every qualifying stop;
    /// and <see cref="PromotePendingLaunchBase"/> when an enqueued stream
    /// starts, since the promote fires long after the enqueue's stamp expired
    /// and its item can be absent from the carried-over queue), and
    /// prunes the device's expired stamps so the registry holds only
    /// window-span records (a device's wholesale reclaim is <see cref="Clear"/>'s
    /// registry removal; this prune only drops expired KEYS, and the
    /// just-written entry always keeps the dictionary non-empty in production).
    /// MUST be called under <see cref="_launchScopeLock"/> (the registry's
    /// guard). The stamp is what a SIBLING trim consults through
    /// <see cref="BuildTrimMembershipSet"/>: until it expires, no trim on this
    /// device may evict the entry, which is exactly the protection the
    /// derive-to-commit window needs (the entry's own record already exempts
    /// it from its own trim via the JF-723 fresh-key guard; the stamp extends
    /// that to every other trim until the queue commit lands or the entry ages).
    /// </summary>
    /// <param name="deviceId">The device the record landed on.</param>
    /// <param name="mapKey">The "N"-normalized map key just written (or left in
    /// place by a short-circuit).</param>
    private void StampRecentRecord(string deviceId, string mapKey)
    {
        if (!_recentRecordStamps.TryGetValue(deviceId, out Dictionary<string, DateTimeOffset>? deviceStamps))
        {
            deviceStamps = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            _recentRecordStamps[deviceId] = deviceStamps;
        }

        DateTimeOffset now = Time.GetUtcNow();
        deviceStamps[mapKey] = now;

        List<string>? expiredKeys = null;
        foreach (KeyValuePair<string, DateTimeOffset> stamp in deviceStamps)
        {
            if (now - stamp.Value >= RecentRecordFreshnessWindow)
            {
                (expiredKeys ??= new List<string>()).Add(stamp.Key);
            }
        }

        if (expiredKeys != null)
        {
            foreach (string expiredKey in expiredKeys)
            {
                deviceStamps.Remove(expiredKey);
            }
        }
    }

    /// <summary>
    /// JF-738 GM-F4: the ItemPositions cap (the name keeps the historical
    /// ItemPositionState identity the JF-738/JF-812 pins cite), beside its sibling
    /// <see cref="MaxLaunchBaseEntries"/> (the cap governing a manager-owned map
    /// lives on the manager that owns the map and the trim). Internal for the
    /// InternalsVisibleTo test seam (the MaxLaunchBaseEntries idiom): the JF-738
    /// position-trim pins seed their cap pressure from this constant so a cap
    /// change cannot silently degrade them to vacuous green.
    /// </summary>
    internal const int MaxItemPositionStateEntries = 200;

    /// <summary>
    /// JF-812: the BOOK kind stamp for <see cref="ItemPositionRecord.Kind"/>,
    /// written when the stopped item resolves as book-shaped
    /// (<c>AudiobookItems.IsAudioBookOrChapter</c>). Stored as the plain name string
    /// (the <see cref="DeviceQueue.LastPlayedLaunchRoute"/> serialization shape).
    /// </summary>
    internal const string PositionKindBook = "Book";

    /// <summary>
    /// JF-812: the NON-BOOK kind stamp for <see cref="ItemPositionRecord.Kind"/>
    /// (a resolved plain song, an audio-route episode): the one stamp the JF-797
    /// deep-resume valve SKIPS (every other shape, kindless included, releases).
    /// </summary>
    internal const string PositionKindOther = "Other";

    /// <summary>
    /// JF-522/JF-738: the ONE locked write-then-trim path for ItemPositions
    /// (the PlaybackStopped handler's position persist). The WRITE and the TRIM
    /// are one locked unit (GM-F1): the write is a structural Add for a new key
    /// (a dictionary version bump; same-key updates are not), and the trim's
    /// map enumeration inside <see cref="TrimPositionMap"/> throws on a
    /// concurrent structural change, so a sibling stop's unlocked write on the
    /// same device must not be able to interleave (the JF-425/JF-447 class of
    /// dying inside an event handler before the keep-alive ack Amazon
    /// requires). The membership build shares the same lock against
    /// <see cref="Enqueue"/>'s in-place <see cref="DeviceQueue.ItemIds"/>
    /// mutation (the GM-F2 class). The count gate keeps the whole trim body off
    /// the under-cap happy path (one qualifying stop per track); see
    /// <see cref="BuildTrimMembershipSet"/> for the over-cap cost shape.
    /// JF-738 DoD #2, the fresh-entry guard: the key THIS call just wrote is
    /// treated as queued by THIS call's trim only (the JF-723 identity-guard
    /// shape). Membership protects the stopped item just when it is QUEUED; the
    /// single-item play shape has no queue at all (the JF-424.1
    /// store-unconditional rationale), so without the guard the fresh entry is
    /// evictable by its own trim at cap pressure, and resume-after-pause loses
    /// the seed the JF-581 incident made load-bearing. The guard can leave the
    /// map at cap+1 until the next write ages the entry; the trim still trims
    /// aged non-queued entries. JF-739 (DoD #2, the window guard): the same key
    /// is stamped into the recent-record registry, so a sibling stop's trim on
    /// the same device cannot evict it inside the freshness window (see
    /// <see cref="StampRecentRecord"/>: both write families stamp, both trim
    /// families consult, one freshness rule).
    /// JF-812 (the kind stamp): the write also stamps the stopped item's KIND
    /// IN the position record (<see cref="DeviceQueue.ItemPositions"/>), so the
    /// JF-797 deep-resume valve can skip song-shaped entries. JF-860: ONE record
    /// per key carries the ticks and the kind together, so the trim evicts WHOLE
    /// records and the kinds-subset-of-positions invariant is structural (the
    /// pre-JF-860 hand evicted-key mirror is deleted; no orphan growth at cap
    /// churn is POSSIBLE, not merely prevented).
    /// </summary>
    /// <param name="deviceId">The device whose queue is persisted (debounced).</param>
    /// <param name="queue">The device queue whose ItemPositions is written and bounded.</param>
    /// <param name="itemId">The stopped item (keyed "N").</param>
    /// <param name="positionTicks">The item-absolute position in ticks.</param>
    /// <param name="bookShaped">JF-812: whether the stopped item resolved as
    /// book-shaped (<c>AudiobookItems.IsAudioBookOrChapter</c> at the write site).
    /// Null (the item did not resolve) writes NO stamp, so the entry stays
    /// KINDLESS (the valve's conservative release) and any earlier truthful stamp
    /// for the same key is kept: a failed lookup is not evidence the item changed
    /// kind.</param>
    /// <param name="cap">The maximum entry count (defaults to
    /// <see cref="MaxItemPositionStateEntries"/>).</param>
    internal void RecordStoppedPositionAndTrim(string deviceId, DeviceQueue queue, Guid itemId, long positionTicks, bool? bookShaped, int cap = MaxItemPositionStateEntries)
    {
        string key = itemId.ToString("N");
        lock (_launchScopeLock)
        {
            // The resolved stop's stamp is written; an unresolved re-stop
            // (bookShaped null) preserves the earlier truthful stamp inside
            // BuildPositionRecord (the JF-812 rule).
            queue.ItemPositions[key] = BuildPositionRecord(
                queue.ItemPositions,
                key,
                positionTicks,
                stampedKind: bookShaped.HasValue
                    ? (bookShaped.Value ? PositionKindBook : PositionKindOther)
                    : null);

            StampRecentRecord(deviceId, key);
            if (queue.ItemPositions.Count > cap)
            {
                TrimPositionMap(queue.ItemPositions, BuildTrimMembershipSet(deviceId, queue, key), cap);
            }
        }

        SchedulePersistInternal(deviceId);
    }

    /// <summary>
    /// JF-738 GM-F2: the ONE locked ItemIds membership read. An unlocked LINQ
    /// Contains on the live list (the stop handler's queue-contradiction check)
    /// enumerates via the List enumerator, whose version check throws when
    /// <see cref="Enqueue"/> mutates the list in place under
    /// <see cref="_launchScopeLock"/> (the JF-425/JF-447 die-before-the-ack
    /// class). OrdinalIgnoreCase preserves the previous comparison semantics.
    /// </summary>
    /// <param name="queue">The device queue whose membership is read.</param>
    /// <param name="itemId">The item id, any casing.</param>
    /// <returns>True when the item is in the stored queue.</returns>
    internal bool IsItemQueued(DeviceQueue queue, string itemId)
    {
        lock (_launchScopeLock)
        {
            return queue.ItemIds.Contains(itemId, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The ONE per-map eviction policy shared by every bounded position map on a
    /// device queue (JF-522; previously three inline copies across this class and
    /// PlaybackStoppedEventHandler): over the cap, remove the oldest entries whose
    /// item is not queued; entries for queued items all stay. The map's own
    /// count gate keeps the set construction off the happy path. JF-860: the
    /// pre-JF-860 evicted-keys RETURN seam is deleted with the last mirrored-map
    /// caller (the position store's kind stamps now live IN the entries, so a
    /// trim cannot split a pair and no caller needs the mirror).
    /// </summary>
    /// <param name="map">The bounded dictionary.</param>
    /// <param name="queuedItems">The queued item ids, compared case-insensitively.
    /// FORMAT CONTRACT (JF-738): an entry is protected only when its KEY is
    /// string-equal (ignoring case) to a member of this set, and every bounded
    /// map is "N"-keyed, so a write-adjacent call site must build its set through
    /// <see cref="BuildTrimMembershipSet"/> (which carries the JF-723 fresh-key
    /// guard AND the JF-739 freshness stamps); a raw copy of queue ItemIds
    /// (dashed in production) never matches an "N"-keyed map, which is exactly
    /// the inert-membership bug JF-738 fixed. New call sites must not assume
    /// "any key format" matches.</param>
    /// <param name="cap">The maximum entry count.</param>
    /// <typeparam name="T">The map's value type (whole position records, whole launch scopes).</typeparam>
    internal static void TrimPositionMap<T>(Dictionary<string, T> map, IEnumerable<string> queuedItems, int cap)
    {
        if (map.Count <= cap)
        {
            return;
        }

        HashSet<string> queued = queuedItems as HashSet<string> ?? new HashSet<string>(queuedItems, StringComparer.OrdinalIgnoreCase);
        List<string> keysToRemove = new();
        foreach (var kvp in map)
        {
            if (!queued.Contains(kvp.Key))
            {
                keysToRemove.Add(kvp.Key);
            }
        }

        // Remove oldest non-queued entries until under cap (fewer evictable
        // keys than toRemove is the tolerated over-cap shape, so the truncation
        // is guarded, not assumed).
        int toRemove = map.Count - cap;
        if (keysToRemove.Count > toRemove)
        {
            keysToRemove.RemoveRange(toRemove, keysToRemove.Count - toRemove);
        }

        foreach (string key in keysToRemove)
        {
            map.Remove(key);
        }
    }

    /// <summary>
    /// Carries the reset-surviving per-item stores (positions with their JF-812
    /// kind stamps, and the launch-scope maps) from an old queue into its
    /// replacement (JF-522: one definition for the surviving-store set, so a
    /// new surviving store is wired once, not per reset path). The launch
    /// scopes carry their base and rate halves together BY CONSTRUCTION since
    /// JF-648 (one entry per key in the pending/active scope maps), and the
    /// positions their ticks and kind stamps together BY CONSTRUCTION since
    /// JF-860 (one <see cref="ItemPositionRecord"/> per key; the former
    /// ItemPositionState/ItemPositionKinds parallel-map carry, the store's last
    /// convention-enforced pairing, is what this change collapsed).
    /// JF-693 (code-review finding 1): the LAST-PLAYED record survives too. It is a
    /// fact about a LAUNCH, not about the queue's contents, and the PlayBook paths
    /// now call <see cref="SetQueue"/> AFTER the launch builder (the JF-687
    /// refusal-before-phantom-state ordering), so a reset that dropped it would wipe
    /// the record the builder just wrote on every successful book launch (the medium
    /// classifiers read it: SleepTimer/SetPlaybackSpeed JF-632 gates, resume
    /// arbitration). Old-order callers (SetQueue before the launch) are unaffected:
    /// their builder record still lands last and overwrites whatever survived.
    /// </summary>
    /// <param name="oldQueue">The queue being replaced (null starts everything empty).</param>
    /// <param name="queue">The fresh queue to populate.</param>
    private static void CopySurvivingStores(DeviceQueue? oldQueue, DeviceQueue queue)
    {
        queue.ItemPositions = oldQueue?.ItemPositions ?? new Dictionary<string, ItemPositionRecord>();
        queue.ActiveLaunchScopes = oldQueue?.ActiveLaunchScopes ?? new Dictionary<string, LaunchScope>();
        queue.PendingLaunchScopes = oldQueue?.PendingLaunchScopes ?? new Dictionary<string, LaunchScope>();
        queue.LastPlayedItemId = oldQueue?.LastPlayedItemId;
        queue.LastPlayedLaunchRoute = oldQueue?.LastPlayedLaunchRoute;

        // JF-693 review (coordinator F1): the FRESHNESS STAMP rides with the record.
        // A carried record without its stamp reads as a legacy entry in
        // GetDeviceResumePointer's tie rule (either stamp null => queue pointer wins),
        // so the just-launched book would lose resume arbitration to the old song's
        // stop-event pointer on the displaced-stop shape.
        queue.LastPlayedWrittenAt = oldQueue?.LastPlayedWrittenAt;

        // JF-984 (code-review finding 1): the CURRENT-ITEM POINTER triple survives
        // too, by the same launch-fact argument as the last-played record. The
        // directive-time RecordLaunchCurrentItem write lands inside the launch
        // builder, and the JF-687 ordering has every queue-building caller SetQueue
        // AFTER that builder, so a reset that dropped the triple would null the
        // pointer the directive just advanced on these very paths - re-opening the
        // JF-447 exposure (the displaced old stream's stop finds no pointer to
        // contradict) that the write exists to close. The stamp rides with the id
        // (the JF-693 tie-rule argument verbatim); the position rides with the pair
        // because ResumeIntent/FollowMe read (CurrentItemId, CurrentPositionTicks)
        // as one signal (the JF-990 exception below).
        //
        // JF-990: the carry SKIPS the triple when the outgoing queue's freshest
        // launch fact is a VideoApp-route record. The VideoApp queue launches (the
        // native-controls delegation/album concat, the book resume and fresh launch
        // through ApplyBookPlaybackState) run their builder BEFORE SetQueue, and the
        // builder records its last-played entry with a VideoApp-family route while
        // NEVER writing the pointer: a VideoApp launch has no AudioPlayer queue
        // identity to advance (the concat stream emits no AudioPlayer events, so no
        // stop or nearly-finished would ever reposition a written pointer; the
        // launched medium is not an AudioPlayer queue member MoveTo could advance),
        // and a position-0 write would park a pointer ResumeIntent/FollowMe read as
        // the resume signal forever. Carrying the old queue's triple here therefore
        // resurrects the DEAD AudioPlayer stream's pointer under the new queue; the
        // pre-JF-984 reset dropped it, and this skip restores exactly that
        // shape: the resume readers (GetDeviceResumePointer, and
        // LaunchRequestHandler.ResolveActualLastPlayed's stale-token check, which
        // matches the token against the raw CurrentItemId too) fall to the
        // last-played record the same launch wrote, so the bare open offers the
        // just-launched album/book instead of reading the dead stream as current.
        // The stamp comparison bounds the skip to the launch record being the
        // NEWEST fact on the outgoing queue (the filed shape: X stopped, then the
        // VideoApp launch): a pointer written AFTER the record (a displaced stop
        // landing between the builder and this reset) still carries, the JF-984
        // behavior, and its residual is pre-existing arbitration, not this bug.
        // RESIDUALS, stated honestly: (1) a displaced AudioPlayer stop landing
        // AFTER this reset writes the dead song's pointer onto the NEW queue with a
        // fresh stamp (the stop classifies REAL: a VideoApp launch writes no
        // AudioPlayer START, so nothing displaces it, and the null pointer offers
        // no contradiction); that shape is pre-JF-984 parity, not a regression,
        // and it is the stop handler's classification to fix if ever. (2) The
        // predicate reads route, record stamp, and pointer stamp as three un-locked
        // property reads, so a concurrent RecordLastPlayed sequence can tear
        // against it; the same honest-bounds caveat RecordLaunchCurrentItem and
        // GetLastPlayedSnapshot document, and equally narrow in practice (one
        // device, one in-flight launch). (3) The skip INFERS the "VideoApp launches
        // write no pointer" invariant at reset time; a future directive-time
        // pointer writer inside the VideoApp builders must revisit (or invert) this
        // gate, because a same-clock-tick launch record and pointer write satisfy
        // the >= comparison and the reset would drop the fresh pointer.
        // Non-queue-building VideoApp launches (movies/episodes via the response
        // interceptor, live-TV channels, a bare chapter resume) never reset the
        // queue, so their pointer survives untouched, deliberately: that
        // pointer is the JF-619 K2 fallback (an unusable VideoApp winner retries
        // the queue-pointer loser).
        // The local names the JF-990 skip's full condition. A NULL pointer stamp
        // (the pre-JF-619 persisted-queue legacy: CurrentItemId set, stamp null,
        // per DeviceQueue's own doc) counts as OLDER than the record, so the
        // legacy shape skips too (final-review round: the property pattern's
        // both-stamps demand let a legacy pointer carry under a VideoApp launch,
        // resurfacing the dead song through GetDeviceResumePointer's legacy tie).
        // A null RECORD stamp (no launch fact) keeps the carry: nothing names a
        // fresher VideoApp launch to skip against.
        bool skipTheCarry = oldQueue is { LastPlayedWrittenAt: { } lastAt, CurrentItemId: not null }
            && IsVideoAppRoute(ParseRoute(oldQueue.LastPlayedLaunchRoute))
            && (oldQueue.CurrentItemWrittenAt is not { } pointerAt || lastAt >= pointerAt);

        if (!skipTheCarry)
        {
            queue.CurrentItemId = oldQueue?.CurrentItemId;
            queue.CurrentPositionTicks = oldQueue?.CurrentPositionTicks ?? 0;
            queue.CurrentItemWrittenAt = oldQueue?.CurrentItemWrittenAt;
        }
    }

    /// <summary>
    /// Sets the queue for a device and schedules a debounced persist to disk.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemIds">The list of media item IDs for the queue.</param>
    /// <param name="currentIndex">The index of the currently playing item.</param>
    /// <param name="repeatMode">Repeat mode: "None", "One", "All".</param>
    /// <param name="playbackOrder">Playback order: "Default" or "Shuffle".</param>
    public void SetQueue(string deviceId, List<string> itemIds, int currentIndex, string repeatMode = "None", string playbackOrder = "Default")
    {
        // JF-713 gate-marker: the stored queue owns its lists (the ownership
        // contract CommitShuffledQueue already documents); storing the caller's
        // List by reference let a later caller-side mutation silently mutate the
        // live queue, and it blinded the shuffle refusal pin (a seeded sentinel
        // shared by reference could not distinguish untouched from
        // mutated-in-place).
        var queue = new DeviceQueue
        {
            ItemIds = new List<string>(itemIds),
            CurrentIndex = currentIndex,
            RepeatMode = repeatMode,
            PlaybackOrder = playbackOrder,
            LastModifiedUtc = DateTime.UtcNow,
        };
        ReplaceQueue(deviceId, queue);

        _logger.LogDebug(
            "Queue set for device {DeviceId}: {Count} items, index={Index}, repeat={Repeat}, order={Order}",
            deviceId, itemIds.Count, currentIndex, repeatMode, playbackOrder);
    }

    /// <summary>
    /// The ONE queue-replacement tail shared by <see cref="SetQueue"/> and
    /// <see cref="CommitShuffledQueue"/> (the JF-713 code-review finding: the
    /// CopySurvivingStores doc promises a reset-surviving store is wired once, so
    /// the reset tail around it must exist once too; a future tail step added to
    /// one reset path only would silently diverge the other). Carries the
    /// surviving stores off the outgoing queue, installs the replacement, and
    /// schedules the debounced persist.
    /// </summary>
    /// <param name="deviceId">The device whose queue is replaced.</param>
    /// <param name="queue">The replacement queue, fully populated.</param>
    private void ReplaceQueue(string deviceId, DeviceQueue queue)
    {
        CopySurvivingStores(_queues.TryGetValue(deviceId, out DeviceQueue? oldQueue) ? oldQueue : null, queue);

        _queues[deviceId] = queue;
        SchedulePersistInternal(deviceId);
    }

    /// <summary>
    /// DERIVES (but does not store) a freshly-shuffled queue order: snapshots the
    /// original order and Fisher-Yates shuffles ALL items (including position 0, so
    /// the first-played track is random). The playlist shuffle arm's JF-713 derive
    /// step; pair with <see cref="CommitShuffledQueue"/> after the launch build.
    /// <paramref name="rng"/> is injectable for deterministic unit tests; defaults
    /// to the process-global Random.Shared. ADDITIVE: does not alter
    /// SetQueue/ShuffleRemaining/RestoreOrder (JF-301 path).
    /// </summary>
    /// <param name="itemIds">The list of media item IDs to shuffle.</param>
    /// <param name="rng">Optional injectable random source (defaults to Random.Shared).</param>
    /// <returns>The derived snapshot (shuffle order + original order); nothing is written.</returns>
    public PendingShuffledQueue DeriveShuffledQueue(List<string> itemIds, Random? rng = null)
    {
        Random random = rng ?? Random.Shared;

        List<string> original = new List<string>(itemIds);
        List<string> shuffled = new List<string>(itemIds);
        FisherYates(shuffled, random);

        return new PendingShuffledQueue(shuffled, original);
    }

    /// <summary>
    /// Commits a derived shuffle snapshot as the device's queue: stores the
    /// snapshot's shuffled order VERBATIM (no re-shuffle; defensive copies, so the
    /// stored queue owns its lists and a post-commit mutation of the snapshot, or
    /// committing one snapshot to two devices, can never alias a live queue) with
    /// PlaybackOrder=Shuffle + CurrentIndex=0 and the pre-shuffle order for
    /// <see cref="RestoreOrder"/>, carrying surviving stores. The JF-713 commit
    /// step; the caller MUST pass the snapshot its launch build derived from.
    /// Returns the stored queue so the caller can mirror it into the session queue.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="pending">The snapshot derived by <see cref="DeriveShuffledQueue"/>.</param>
    /// <returns>The stored queue (the same instance GetOrCreateQueue returns).</returns>
    public DeviceQueue CommitShuffledQueue(string deviceId, PendingShuffledQueue pending)
    {
        var queue = new DeviceQueue
        {
            ItemIds = new List<string>(pending.ShuffledItemIds),
            OriginalItemIds = new List<string>(pending.OriginalItemIds),
            CurrentIndex = 0,
            RepeatMode = "None",
            PlaybackOrder = "Shuffle",
            LastModifiedUtc = DateTime.UtcNow,
        };
        ReplaceQueue(deviceId, queue);

        _logger.LogDebug(
            "Shuffled queue set for device {DeviceId}: {Count} items, order=Shuffle",
            deviceId, pending.ShuffledItemIds.Count);
        return queue;
    }

    /// <summary>
    /// Where <see cref="Enqueue"/> inserts an item into the queue (JF-578): the
    /// two queue-editing intent shapes.
    /// </summary>
    public enum QueueInsertPlacement
    {
        /// <summary>After the last item (the AddToQueue ask).</summary>
        End,

        /// <summary>
        /// Right after the current item, or at the front when there is no current
        /// item or it is not queued (the PlayNext ask).
        /// </summary>
        AfterCurrent
    }

    /// <summary>
    /// JF-578: the ONE queue-MEMBERSHIP writer for the non-play paths (AddToQueue,
    /// PlayNext, through <c>ProgressReporter.EnqueueToBothStores</c>): inserts an
    /// item into the device queue at the given placement and schedules the debounced
    /// persist, so an add survives a restart instead of living only in the wiped
    /// session queue. Placement is computed against the DEVICE queue (the
    /// authoritative membership store, JF-447): End appends after the last item;
    /// AfterCurrent inserts after <paramref name="currentItemId"/>'s position (the
    /// caller's resolved current item: the session's now-playing item, or on the
    /// JF-577 rehydrated shape the coherent playing token) and falls back to the
    /// FRONT when there is no current item or it is not queued (the PlayNext
    /// session-side fallback shape).
    /// POINTER BOOKKEEPING: <see cref="DeviceQueue.CurrentIndex"/> keeps pointing
    /// at the same physical item (it advances by one exactly when the insertion
    /// point is at or before it); the playback-position pointers
    /// (<see cref="DeviceQueue.CurrentItemId"/> and
    /// <see cref="DeviceQueue.CurrentPositionTicks"/>) are owned by the playback
    /// event writers and the directive-time launch writer
    /// (<see cref="RecordLaunchCurrentItem"/>, JF-984) and are deliberately
    /// untouched here.
    /// SHUFFLE COHERENCE: on a shuffled queue the insert lands in the physical
    /// (shuffled) <see cref="DeviceQueue.ItemIds"/> order, which is what plays;
    /// when a pre-shuffle snapshot exists the item is also appended to
    /// <see cref="DeviceQueue.OriginalItemIds"/> so <see cref="RestoreOrder"/>
    /// keeps the user's added item instead of silently dropping it (its
    /// restored-order position is the end: the original-order position of a "next"
    /// ask under shuffle is undefined, its membership is not). A missing or empty
    /// queue is SEEDED with the single item and CurrentIndex=-1 (the store records
    /// no current item; that pointer is owned by the play paths'
    /// <see cref="SetQueue"/> and <see cref="MoveTo"/>).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The media item ID to insert.</param>
    /// <param name="placement">Where to insert the item.</param>
    /// <param name="currentItemId">The caller's resolved current item, positioning
    /// the AfterCurrent insert (ignored for End).</param>
    public void Enqueue(string deviceId, Guid itemId, QueueInsertPlacement placement, Guid? currentItemId = null)
    {
        // JF-578 review: the mutation body runs under the launch-scope lock - this is
        // the FIRST in-place ItemIds mutation an intent thread performs, and the
        // event thread concurrently indexes the same list from
        // PlaybackNearlyFinished/MoveTo (the JF-522 two-thread-writer rationale).
        lock (_launchScopeLock)
        {
            DeviceQueue queue = GetOrCreateQueue(deviceId);
            bool seeded = queue.ItemIds.Count == 0;
            int insertIndex = ResolveInsertIndex(queue, placement, currentItemId);

            queue.ItemIds.Insert(insertIndex, itemId.ToString());
            if (seeded)
            {
                // A seeded queue has no current item: the doc contract says the
                // pointer starts at -1, not at the freshly inserted item (review S1;
                // the ternary this replaces was a no-op - ResolveInsertIndex already
                // returns 0 on an empty queue - and an existing queue with ItemIds
                // empty but CurrentIndex >= 0 (SetQueue with an empty list) would
                // otherwise end up pointing past the single seeded item).
                queue.CurrentIndex = -1;
            }
            else if (queue.CurrentIndex >= insertIndex)
            {
                // An insert at or before the pointer shifted that item one position
                // right; advance the pointer so it keeps naming the same item.
                queue.CurrentIndex++;
            }

            queue.OriginalItemIds?.Add(itemId.ToString());
            queue.LastModifiedUtc = DateTime.UtcNow;
            SchedulePersistInternal(deviceId);

            _logger.LogDebug(
                "Enqueue: device {DeviceId} inserted item {ItemId} at index {InsertIndex} ({Placement}{Seed}); queue={Count} items, currentIndex={CurrentIndex}",
                deviceId, itemId, insertIndex, placement, seeded ? ", seeded" : string.Empty, queue.ItemIds.Count, queue.CurrentIndex);
        }
    }

    /// <summary>
    /// The THREE-WAY placement policy, defined once (review finding R1): the end
    /// for End; behind the current for AfterCurrent when the current is found;
    /// the front otherwise. ProgressReporter's session-leg insert passes its own
    /// store's count and current index so both legs cannot drift.
    /// </summary>
    /// <param name="placement">Where to insert.</param>
    /// <param name="count">The store's current item count.</param>
    /// <param name="currentIndex">The store's index of the current item, or -1.</param>
    /// <returns>The insert index.</returns>
    internal static int ResolveInsertPosition(QueueInsertPlacement placement, int count, int currentIndex)
    {
        if (placement == QueueInsertPlacement.End)
        {
            return count;
        }

        return currentIndex >= 0 ? currentIndex + 1 : 0;
    }

    /// <summary>
    /// The insert position <see cref="Enqueue"/> uses against a non-empty queue.
    /// Delegates to <see cref="ResolveInsertPosition"/>: the three-way placement
    /// policy (end; behind the current when queued; front otherwise) has ONE
    /// definition because the session-leg mirror in ProgressReporter encodes the
    /// same policy on a different store type.
    /// </summary>
    private static int ResolveInsertIndex(DeviceQueue queue, QueueInsertPlacement placement, Guid? currentItemId)
    {
        int count = queue.ItemIds.Count;
        int current = currentItemId != null
            ? queue.ItemIds.IndexOf(currentItemId.Value.ToString())
            : -1;
        return ResolveInsertPosition(placement, count, current);
    }

    /// <summary>Fisher–Yates shuffle, in place. Used by DeriveShuffledQueue.
    /// (ShuffleRemaining keeps its own inline loop unchanged — spec non-goal.)</summary>
    private static void FisherYates(List<string> list, Random rng)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    /// <summary>
    /// Advances the current index to the next item in the queue.
    /// Handles RepeatOne (stay on same), RepeatAll (wrap around), and sequential modes.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>The next item ID, or null if playback should end.</returns>
    public string? Advance(string deviceId)
    {
        if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            _logger.LogDebug("Advance: no queue found for device {DeviceId}", deviceId);
            return null;
        }

        if (queue.ItemIds.Count == 0 || queue.CurrentIndex < 0)
        {
            _logger.LogDebug("Advance: empty queue or no current index for device {DeviceId}", deviceId);
            return null;
        }

        int fromIndex = queue.CurrentIndex;

        // The mode parses through the ONE vocabulary translation so the compare
        // and every other read/write of the repeat mode cannot drift apart (JF-906).
        RepeatMode queueRepeatMode = FromQueueRepeatModeString(queue.RepeatMode);

        // RepeatOne: stay on same track
        if (queueRepeatMode == RepeatMode.RepeatOne)
        {
            _logger.LogDebug("Advance: device {DeviceId} RepeatOne — staying at index {Index}, item={ItemId}", deviceId, fromIndex, queue.ItemIds[fromIndex]);
            return queue.ItemIds[queue.CurrentIndex];
        }

        int nextIndex = queue.CurrentIndex + 1;

        // Wrap around for RepeatAll
        if (nextIndex >= queue.ItemIds.Count)
        {
            if (queueRepeatMode == RepeatMode.RepeatAll)
            {
                nextIndex = 0;
            }
            else
            {
                _logger.LogDebug("Advance: device {DeviceId} reached end of queue at index {Index}, no wrap", deviceId, fromIndex);
                return null;
            }
        }

        queue.CurrentIndex = nextIndex;
        queue.LastModifiedUtc = DateTime.UtcNow;
        SchedulePersistInternal(deviceId);

        _logger.LogDebug(
            "Advance: device {DeviceId} moved from index {FromIndex} to {ToIndex}, next item={ItemId}",
            deviceId, fromIndex, nextIndex, queue.ItemIds[nextIndex]);

        return queue.ItemIds[nextIndex];
    }

    /// <summary>
    /// Moves to a specific item in the queue by its ID.
    /// Used when PlaybackNearlyFinished resolves the next track and needs to update the pointer.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="itemId">The item ID to move to.</param>
    /// <returns>True if the item was found and pointer updated.</returns>
    public bool MoveTo(string deviceId, string itemId)
    {
        if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            _logger.LogDebug("MoveTo: no queue found for device {DeviceId}", deviceId);
            return false;
        }

        int index = queue.ItemIds.IndexOf(itemId);
        if (index < 0)
        {
            _logger.LogDebug("MoveTo: item {ItemId} not found in queue for device {DeviceId}", itemId, deviceId);
            return false;
        }

        int fromIndex = queue.CurrentIndex;
        queue.CurrentIndex = index;
        queue.LastModifiedUtc = DateTime.UtcNow;
        SchedulePersistInternal(deviceId);

        _logger.LogDebug(
            "MoveTo: device {DeviceId} moved from index {FromIndex} to {ToIndex}, item={ItemId}",
            deviceId, fromIndex, index, itemId);

        return true;
    }

    /// <summary>
    /// Updates the repeat mode for a device's queue.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="repeatMode">The new repeat mode.</param>
    public void SetRepeatMode(string deviceId, string repeatMode)
    {
        DeviceQueue queue = GetOrCreateQueue(deviceId);
        queue.RepeatMode = repeatMode;
        queue.LastModifiedUtc = DateTime.UtcNow;
        SchedulePersistInternal(deviceId);
    }

    /// <summary>
    /// Updates the playback order for a device's queue.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="playbackOrder">The new playback order.</param>
    public void SetPlaybackOrder(string deviceId, string playbackOrder)
    {
        DeviceQueue queue = GetOrCreateQueue(deviceId);
        queue.PlaybackOrder = playbackOrder;
        queue.LastModifiedUtc = DateTime.UtcNow;
        SchedulePersistInternal(deviceId);
    }

    /// <summary>
    /// Shuffles the queue items after the currently-playing item, keeping the
    /// current item first. Snapshots the original order into
    /// <see cref="DeviceQueue.OriginalItemIds"/> so <see cref="RestoreOrder"/> can
    /// revert. No-op for queues with fewer than three items or when the current
    /// item is already at (or within one of) the end. Used by
    /// <c>ShuffleOnIntentHandler</c> so sequential queue advancement plays a
    /// shuffled order regardless of the indirect Jellyfin PlayState flag.
    /// JF-928 PAIRING: this reshuffles only the live window; the caller that
    /// flips shuffle MID-PLAYBACK must also re-mint the stored continuation's
    /// per-batch shuffle semantics via
    /// <c>QueueContinuationStore.TryUpdateShuffleForLiveQueue</c> (the twins do),
    /// or the window's exhaustion appends the rest of the source in source order.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="currentItemId">The currently-playing item ID (kept first).</param>
    public void ShuffleRemaining(string deviceId, string currentItemId)
    {
        if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            _logger.LogDebug("ShuffleRemaining: no queue for device {DeviceId}", deviceId);
            return;
        }

        if (queue.ItemIds.Count < 3)
        {
            return;
        }

        int current = queue.ItemIds.IndexOf(currentItemId);
        if (current < 0 || current >= queue.ItemIds.Count - 2)
        {
            // Current not found, or too close to the end to shuffle meaningfully.
            return;
        }

        // Snapshot original order only on first shuffle — don't clobber an
        // existing snapshot if shuffle is toggled repeatedly mid-playback.
        queue.OriginalItemIds ??= new List<string>(queue.ItemIds);

        List<string> head = queue.ItemIds.Take(current + 1).ToList();
        List<string> tail = queue.ItemIds.Skip(current + 1).ToList();

        // Fisher–Yates shuffle on the tail. Uses the process-global Random.Shared
        // (do not seed it — it is shared across callers).
        for (int i = tail.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (tail[i], tail[j]) = (tail[j], tail[i]);
        }

        queue.ItemIds = head.Concat(tail).ToList();
        queue.PlaybackOrder = "Shuffle";
        queue.LastModifiedUtc = DateTime.UtcNow;
        SchedulePersistInternal(deviceId);

        _logger.LogDebug(
            "ShuffleRemaining: shuffled tail ({Count} items) for device {DeviceId} after index {Index}",
            tail.Count, deviceId, current);
    }

    /// <summary>
    /// Restores the queue to its pre-shuffle order. No-op if the queue is not
    /// currently shuffled (<see cref="DeviceQueue.OriginalItemIds"/> is null).
    /// Used by <c>ShuffleOffIntentHandler</c>.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    public void RestoreOrder(string deviceId)
    {
        if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue) || queue.OriginalItemIds == null)
        {
            return;
        }

        queue.ItemIds = new List<string>(queue.OriginalItemIds);
        queue.OriginalItemIds = null;
        queue.PlaybackOrder = "Default";
        queue.LastModifiedUtc = DateTime.UtcNow;
        SchedulePersistInternal(deviceId);

        _logger.LogDebug("RestoreOrder: restored original order for device {DeviceId}", deviceId);
    }

    /// <summary>
    /// Clears the queue for a specific device.
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    public void Clear(string deviceId)
    {
        // JF-739: reclaim the device's stamp registry entry BEFORE the queue
        // removal (the registry's own prune only drops expired KEYS, so without
        // this a cleared-and-never-heard-from-again device would pin its last
        // window's stamps for the manager's lifetime). The ORDER closes the
        // interleave: a concurrent record between the two steps has its map
        // entries land on the outgoing queue object (they die with the
        // TryRemove) while its stamp merely outlives them as harmless
        // over-protection; a record after the TryRemove re-creates the queue
        // and stamps AFTER this removal, so its in-window entry keeps its
        // protection. A removal AFTER the queue removal would instead erase a
        // live re-created queue's fresh stamp (the protection loss JF-739
        // exists to prevent).
        lock (_launchScopeLock)
        {
            _recentRecordStamps.Remove(deviceId);
        }

        // JF-858: the device's stream link is a second device-keyed side map, and
        // this is its canonical lifecycle reclaim (the refresh walk's lazy drop is
        // defense-in-depth that only fires when someone fetches a segment for the
        // dead key); Clear stays the ONE home that reclaims every such map, so the
        // next side map cannot miss it (the JF-739 class).
        _videoAudioStreamLinks.TryRemove(deviceId, out _);

        // JF-918: the ownership index is the third device-related side map (an
        // ITEM-keyed map whose ENTRIES a device owns). A reset device must stop
        // attracting foreign events: without this sweep, a stale entry would keep
        // aliasing playback-endpoint events to a queue that no longer exists (the
        // alias would resolve to a GetOrCreateQueue-synthesized empty queue, the
        // exact broken shape the fix exists to close).
        foreach (KeyValuePair<string, StreamLaunchOwner> entry in _streamLaunchOwners)
        {
            if (string.Equals(entry.Value.DeviceId, deviceId, StringComparison.Ordinal))
            {
                _streamLaunchOwners.TryRemove(new KeyValuePair<string, StreamLaunchOwner>(entry.Key, entry.Value));
            }
        }

        _queues.TryRemove(deviceId, out _);

        // Disarm BEFORE the file delete (JF-449): Disarm is a barrier, so a
        // persist callback that already started finishes its write here, and
        // the delete below removes what it wrote; a queued straggler finds the
        // entry gone and no-ops. Timer.Dispose alone does not wait for an
        // already-started callback, which is how Clear could previously
        // resurrect the deleted queue file.
        _debounce.Disarm(deviceId);

        // Delete persisted file
        string filePath = GetQueueFilePath(deviceId);
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete queue file for device {DeviceId}", deviceId);
        }

        _logger.LogDebug("Queue cleared for device {DeviceId}", deviceId);
    }

    /// <summary>
    /// Persists all modified queues to disk immediately.
    /// Call during graceful shutdown to ensure no data loss.
    /// </summary>
    public void PersistAll()
    {
        foreach (var kvp in _queues)
        {
            PersistToDisk(kvp.Key, kvp.Value);
        }
    }

    /// <summary>
    /// Gets the number of active device queues.
    /// </summary>
    public int ActiveQueueCount => _queues.Count;

    /// <summary>
    /// Schedules a debounced persist to disk for a device's queue.
    /// Call after modifying queue state directly (e.g., ItemPositions updates).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    public void SchedulePersist(string deviceId)
    {
        SchedulePersistInternal(deviceId);
    }

    /// <summary>
    /// Returns all active device queues, optionally excluding a specific device.
    /// Each entry includes the device ID and its queue state.
    /// </summary>
    /// <param name="excludeDeviceId">Optional device ID to exclude from results.</param>
    /// <returns>A list of device-queue pairs for all active devices (excluding the specified one).</returns>
    public List<(string DeviceId, DeviceQueue Queue)> GetAllActiveQueues(string? excludeDeviceId = null)
    {
        var result = new List<(string DeviceId, DeviceQueue Queue)>();

        foreach (var kvp in _queues)
        {
            if (excludeDeviceId != null && string.Equals(kvp.Key, excludeDeviceId, StringComparison.Ordinal))
            {
                continue;
            }

            if (kvp.Value.ItemIds.Count > 0 && kvp.Value.CurrentIndex >= 0)
            {
                result.Add((kvp.Key, kvp.Value));
            }
        }

        return result;
    }

    private void SchedulePersistInternal(string deviceId)
    {
        // Payload is captured at ARM time, not looked up at fire time (JF-449):
        // every mutation path re-arms, so the armed payload is always the latest
        // state, while a straggler callback can no longer depend on live
        // dictionary state that a Clear may already have removed. The entry
        // check in the debounce gate is what stops such a stale payload.
        if (!_queues.TryGetValue(deviceId, out DeviceQueue? queue))
        {
            return;
        }

        // Arm owns the disposed guard (volatile flag plus in-lock re-check, the
        // JF-429 idiom moved into the shared helper).
        _debounce.Arm(deviceId, () => PersistToDisk(deviceId, queue));
    }

    private void PersistToDisk(string deviceId, DeviceQueue queue)
    {
        // JF-648 (code-review F4): the extension-data buffer's "never
        // re-serialized" promise is STRUCTURAL, not comment-enforced: nulling
        // it here means even a future deserialization path that forgets the
        // fold cannot resurrect captured legacy/unknown members into a
        // persisted file (the both-shapes hybrid this migration declares
        // unwritable).
        queue.LegacyAndUnknownMembers = null;

        string filePath = GetQueueFilePath(deviceId);
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (dir != null && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(queue, JsonOptions);
            File.WriteAllText(filePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist queue for device {DeviceId}", deviceId);
        }
    }

    private void LoadAllFromDisk()
    {
        if (!Directory.Exists(_dataDirectory))
        {
            _logger.LogDebug("Queue data directory does not exist yet: {Path}", _dataDirectory);
            return;
        }

        try
        {
            foreach (string file in Directory.GetFiles(_dataDirectory, "queue_*.json"))
            {
                try
                {
                    string json = File.ReadAllText(file);
                    DeviceQueue? queue = JsonSerializer.Deserialize<DeviceQueue>(json, JsonOptions);
                    if (queue != null)
                    {
                        // JF-648/JF-860: the ONE fold entry for the legacy
                        // persisted shapes (old files load with their pairs
                        // intact; see DeviceQueue.FoldLegacyMembers for the
                        // ordering rule and DeviceQueue.FoldLegacyPositionMaps /
                        // FoldLegacyLaunchScopeMaps for the conflict and orphan
                        // rules). This load path is the only DeviceQueue
                        // deserialization site, so every queue that enters
                        // _queues carries only the collapsed maps.
                        queue.FoldLegacyMembers();

                        // Extract device ID from filename: queue_<deviceId>.json
                        string fileName = Path.GetFileNameWithoutExtension(file);
                        string deviceId = fileName["queue_".Length..];
                        _queues[deviceId] = queue;
                        _logger.LogDebug("Loaded queue for device {DeviceId}: {Count} items", deviceId, queue.ItemIds.Count);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to load queue file: {File}", file);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to scan queue data directory: {Path}", _dataDirectory);
        }

        _logger.LogInformation("Loaded {Count} device queues from disk", _queues.Count);
    }

    private string GetQueueFilePath(string deviceId)
    {
        // Use a safe filename derived from device ID (which may contain special chars)
        string safeName = deviceId.Replace("/", "_", StringComparison.Ordinal)
                                  .Replace("\\", "_", StringComparison.Ordinal)
                                  .Replace(":", "_", StringComparison.Ordinal);
        return Path.Combine(_dataDirectory, $"queue_{safeName}.json");
    }

    /// <summary>
    /// Dispose debounce timers and persist all queues. Unified teardown order
    /// (JF-449): flag, then timer teardown, then the final flush. The teardown
    /// is a barrier for in-flight persist callbacks, so no debounce write can
    /// run concurrently with (or after) the final flush.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _debounce.Dispose();

        PersistAll();
    }

    /// <summary>
    /// The shared debounce map. Internal test seam: race tests use it to
    /// shrink the interval and to park a callback mid-flight
    /// (<see cref="KeyedOneShotDebounce.BeforeCallbackGate"/>).
    /// </summary>
    internal KeyedOneShotDebounce TestDebounce => _debounce;

    /// <summary>
    /// Fire the device's pending debounce payload synchronously (test seam for
    /// the JF-449 interleavings; no-op when disarmed or disposed).
    /// </summary>
    /// <param name="deviceId">The Alexa device ID.</param>
    internal void FirePersistForTest(string deviceId) => _debounce.FireNow(deviceId);
}
