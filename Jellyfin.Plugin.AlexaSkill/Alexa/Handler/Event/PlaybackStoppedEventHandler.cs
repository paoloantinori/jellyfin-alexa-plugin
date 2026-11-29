using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Diagnostics;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for PlaybackStopped events.
/// Saves the last playback position and item to DeviceQueue for resume-after-pause recovery.
/// Also persists real position to ItemPositions to bypass Jellyfin's MinAudiobookResume
/// threshold, and overwrites Jellyfin's UserData for cross-client consistency.
/// JF-522: every persisted position is ITEM-ABSOLUTE (the stream's launch-scoped base
/// composed into the raw device offset), so non-skill consumers of these stores see
/// true item positions.
/// </summary>
#pragma warning disable CA1711
public class PlaybackStoppedEventHandler : BaseHandler
#pragma warning restore CA1711
{
    private readonly DeviceQueueManager _queueManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackStoppedEventHandler"/> class.
    /// </summary>
    public PlaybackStoppedEventHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILoggerFactory loggerFactory,
        DeviceQueueManager queueManager,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager) : base(sessionManager, config, loggerFactory)
    {
        _queueManager = queueManager;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        AudioPlayerRequest? audioPlayerRequest = request as AudioPlayerRequest;
        return audioPlayerRequest != null && audioPlayerRequest.AudioRequestType == AudioRequestType.PlaybackStopped;
    }

    /// <inheritdoc/>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        AudioPlayerRequest req = (AudioPlayerRequest)request;
        string device = context.GetDeviceId();

        Logger.LogInformation(
            "PlaybackStopped: item={Token}, offset={OffsetMs}ms, playerActivity={Activity}",
            req.Token, req.OffsetInMilliseconds, context.AudioPlayer?.PlayerActivity);

        // JF-393 diagnostic interaction logging: report elapsed since playback start and
        // clear the marker (displacement transitions re-record on the next PlaybackStarted).
        if (InteractionDiagnostics.IsEnabled(user, _config))
        {
            string diagDevice = device;
            Logger.LogInformation(
                "[diag] playback stopped: device={DeviceId} item={Token} sincePlaybackStarted={SinceStart}s",
                diagDevice,
                req.Token,
                InteractionDiagnostics.SincePlaybackStarted(diagDevice)?.ToString("F1", CultureInfo.InvariantCulture) ?? "n/a");
            InteractionDiagnostics.RecordPlaybackStopped(diagDevice);
        }

        // JF-655: the stream is no longer active, so the re-launch gates' event-owned
        // signal clears. DISPLACEMENT stops are exempt (code-review finding): the
        // stop names the OLD stream while a newer PlaybackStarted already owns the
        // device, and Alexa can deliver that order (Started(new) before the
        // displaced Stopped(old)), so clearing here would flag an actively-playing
        // device inactive; the newer stream's own start owns the flag.
        var queue = _queueManager.GetOrCreateQueue(device);
        PlaybackReportOrdering.StopKind stopKind = PlaybackReportOrdering.ClassifyStop(device, req.Token);
        bool isDisplacement = stopKind != PlaybackReportOrdering.StopKind.Real;
        if (!isDisplacement)
        {
            _queueManager.MarkAudioPlaybackStopped(device);
        }

        // Detect displacement events (JF-447: against the device's latest START, not the
        // device queue, because several play paths never populate the queue): when a new
        // AudioPlayer.Play replaces the current track, Alexa sends PlaybackStopped for the
        // OLD item with a near-zero offset from the new track's start. This would overwrite
        // the real saved position of the old item.
        if (isDisplacement)
        {
            Logger.LogWarning(
                "PlaybackStopped: displacement detected, stopped item={StoppedToken} but the device's latest start is a different item. " +
                "Saving with offset=0 to avoid overwriting real progress.",
                req.Token);
        }

        // JF-447: composite sleep-timer tokens parse through the shared codec; the raw
        // new Guid(token) threw FormatException on them, killing this handler before the
        // ordering registration and before the response Amazon requires.
        StreamTokenCodec.TryGetItemId(req.Token, out Guid stopItemId);

        // JF-522 writer-side provenance: the raw device offset counts the OUTPUT
        // timeline of the stream that produced it, which for a transcode-routed launch
        // starts at the stream's launch base. The launch-SCOPED base (recorded at the
        // directive chokepoint, promoted at PlaybackStarted) converts it to the
        // item-absolute position every consumer of these stores expects: the server
        // PlayState and UserData, DeviceQueue.CurrentPositionTicks, and
        // ItemPositions. Displacement stops keep offset 0 below (nothing to
        // compose); base 0 and absent scopes return the raw ticks unchanged.
        long realPositionTicks = Progress.ComposeEventPositionTicks(
            device, stopItemId, req.OffsetInMilliseconds, "PlaybackStopped", _queueManager, _libraryManager);

        // Round-3 finding: the displacement zeroing splits by kind. A DIFFERENT-item
        // displacement keeps it (the near-zero offset counts the new track's
        // timeline, the JF-447 rationale). A SAME-item displacement reports the
        // event's own raw offset: it IS the item's real position at displacement
        // for identity-rate streams, and composing it through the launch scope
        // would mis-scale it with the NEW stream's base/rate (the wrong
        // generation's scope); an atempo old stream's raw offset keeps a
        // proportional error, still bounded below discarding the position
        // entirely as the old shape did.
        long positionTicks = stopKind switch
        {
            PlaybackReportOrdering.StopKind.DisplacedDifferentItem => 0,
            PlaybackReportOrdering.StopKind.DisplacedSameItem => TimeSpan.FromMilliseconds(Math.Max(req.OffsetInMilliseconds, 0)).Ticks,
            _ => realPositionTicks,
        };

        // JF-447 review hardening (event-order race): the classification above reads the
        // device's LATEST START, which is only written once PlaybackStarted(new) has been
        // PROCESSED; a displacement stop arriving before that start classifies REAL and
        // its near-zero offset would overwrite the old item's saved position (the
        // 4ab4704b class). The device queue pointer is directive-time truth: the play
        // path sets CurrentItemId when it issues the AudioPlayer.Play directive, strictly
        // before the old stream's stop can arrive. When the pointer names a DIFFERENT
        // item than the event token AND the stopped item is still in the queue, the
        // near-zero offset is suspect and the position overwrite below is skipped (the
        // stop report itself still goes out with unchanged semantics). JF-984 (issue
        // #50): the directive-time write the premise names is REAL since the
        // RecordLaunchCurrentItem writer landed at the BuildAudioPlayerResponse
        // chokepoint (every ReplaceAll directive issued THROUGH that chokepoint
        // advances the pointer, single plays and skips included, and the
        // queue-building callers' post-launch SetQueue carries the pointer across
        // the reset (the VideoApp-routed queue launches excepted: their resets drop
        // the triple, because a VideoApp launch writes no pointer, JF-990); the
        // sleep-timer re-issues build their directives outside it but
        // replay the SAME item, so they neither trip this guard nor repair a stale
        // pointer). A pointer naming the stopped item itself (the ordinary
        // post-launch pause) never fires, and a single play of a non-queued item
        // stays unaffected through the membership leg. The pointer's OTHER
        // legitimate different-item writer is UpdateRecoveryPointer near track end
        // (PlaybackNearlyFinished), so a pause in those final seconds of the finishing
        // item hits this guard too. ACCEPTED RESIDUALS, both bounded by the
        // unconditional server report above: the guard reads no offset magnitude, so
        // a REAL-classified contradicting stop carrying the old item's TRUE offset
        // (the voice-pause stop that lands after the launch it yielded to) also
        // skips the plugin-side stores, which keep their previous value; and
        // directive-time truth assumes the directive reaches the device, so a
        // response that dies on the wire while the old stream keeps playing leaves
        // the pointer on a never-started item and the old item's next real pause
        // fires once falsely - the same assumption the last-played ledger already
        // makes at the same site, repaired by the next successful launch.
        string cleanItemId = stopItemId != Guid.Empty ? stopItemId.ToString() : req.Token;
        bool queueContradictsEventToken =
            !isDisplacement
            && stopItemId != Guid.Empty
            && !string.IsNullOrEmpty(queue.CurrentItemId)
            && !string.Equals(queue.CurrentItemId, cleanItemId, StringComparison.OrdinalIgnoreCase)
            // JF-738 GM-F2: the locked membership read (an unlocked LINQ Contains
            // on the live list throws when Enqueue inserts mid-enumeration).
            && _queueManager.IsItemQueued(queue, cleanItemId);
        if (queueContradictsEventToken)
        {
            Logger.LogWarning(
                "PlaybackStopped: queue pointer={CurrentItemId} contradicts stopped item={Token} (item still queued); " +
                "treating offset={OffsetMs}ms as a suspect displacement (Started for the new item not processed yet), skipping the position overwrite",
                queue.CurrentItemId, req.Token, req.OffsetInMilliseconds);
        }

        PlaybackStopInfo playbackStopInfo = new PlaybackStopInfo
        {
            SessionId = session.Id,
            ItemId = stopItemId,
            PositionTicks = positionTicks,
        };

        Logger.LogDebug(
            "PlaybackStopped: saving to server, item={Token}, offsetMs={OffsetMs}, ticks={Ticks}, sessionId={SessionId}, displacement={IsDisplacement}",
            req.Token, req.OffsetInMilliseconds, playbackStopInfo.PositionTicks, session.Id, isDisplacement);

        // JF-425/JF-447: register BEFORE reporting so any still in-flight playback-start
        // report is already superseded; a displacement stop never gains correction duty
        // (folded into RecordStop) and its write's clearing of the new track's entry is
        // undone. The displacement flag is classified EARLY above (zeroed position).
        await Progress.ReportStopOrderedAsync(
            device, req.Token, playbackStopInfo, "displacement stop cleared the new track's entry").ConfigureAwait(false);

        Logger.LogInformation(
            "PlaybackStopped: saved to server, item={Token}, position={PositionTicks} ticks",
            req.Token, playbackStopInfo.PositionTicks);

        // Save playback position to DeviceQueue for resume-after-pause recovery.
        if (!isDisplacement && !queueContradictsEventToken && !string.IsNullOrEmpty(req.Token))
        {
            // JF-424.1 observation, covered by the JF-447 trust sweep: the position store
            // stays UNCONDITIONAL (single-item plays have no queue for MoveTo to succeed
            // on, and resume-after-pause depends on it), but when the item IS in the queue
            // the index pointer moves with it instead of desyncing from CurrentItemId.
            // JF-447 composite case: MoveTo and CurrentItemId take the codec-parsed CLEAN
            // id, mirroring UpdateRecoveryPointer's same-id-to-both shape. A raw composite
            // sleep token never matches the queue's bare-GUID ItemIds (MoveTo silently
            // fails) and would park a suffixed pointer that no reader compares equal.
            _queueManager.MoveTo(device, cleanItemId);
            queue.SetCurrentItemPointer(cleanItemId, realPositionTicks);
            Logger.LogDebug(
                "Saved playback position to DeviceQueue: device={DeviceId}, item={ItemId}, offset={OffsetMs}ms",
                device, req.Token, req.OffsetInMilliseconds);
        }

        // Persist real position to ItemPositions (bypasses Jellyfin's MinAudiobookResume)
        // and overwrite Jellyfin UserData for cross-client sync (web/mobile see correct position).
        if (!isDisplacement && !queueContradictsEventToken && realPositionTicks > 0 && stopItemId != Guid.Empty)
        {
            // JF-812: resolve the stopped item ONCE for this block. The KIND stamp
            // the position write takes below (book-shaped vs other: the JF-797
            // deep-resume valve on the book head keys on it, skipping song-shaped
            // entries) and the UserData self-verify beneath both read it. This is
            // the AudioPlayer event path (background, outside the Alexa window),
            // so the bounded GetItemById lookup (an in-memory platform LRU hit)
            // and IsAudioBookOrChapter's bounded ancestor walk are free to run
            // here. A failed resolution stores the position KINDLESS (the valve's
            // conservative release) and skips the self-verify: both are best-effort
            // decorations of the position write, which proceeds regardless.
            // RECALL BOUND (code-review F1): IsAudioBookOrChapter is the ONE book
            // discriminator (the JF-670 end-of-book gate), and every book this
            // plugin plays is DISCOVERED through an IncludeItemTypes=AudioBook
            // search (PlayBook's primary and fuzzy queries), so its chapters are
            // AudioBook-typed leaves, or Audio-typed chapters with AudioBook
            // ancestry (the JF-784 remap shape); exactly what the classifier
            // reads. A broader rule (any Audio under any Folder) would stamp
            // every folder-structured music library's songs as Book, re-opening
            // the permanent release JF-812 exists to close.
            BaseItem? stoppedItem = null;
            bool? stoppedItemBookShaped = null;
            try
            {
                stoppedItem = _libraryManager.GetItemById(stopItemId);
                // Null only when the item did NOT resolve: IsAudioBookOrChapter is
                // null-safe and answers false for null, which would stamp an
                // unresolved item as song-shaped (Other) instead of kindless.
                stoppedItemBookShaped = stoppedItem != null
                    ? AudiobookItems.IsAudioBookOrChapter(stoppedItem, _libraryManager)
                    : null;
            }
            catch (Exception ex)
            {
                stoppedItem = null;
                stoppedItemBookShaped = null;
                Logger.LogWarning(ex,
                    "PlaybackStopped: stopped item resolution failed; storing the position kindless (JF-812): item={ItemId}",
                    req.Token);
            }

            // 1. Save to plugin's per-item state and bound it: ONE locked manager
            // entry point for the write AND the trim (JF-738 GM-F1: the write is a
            // structural Add, and a sibling stop's unlocked write would throw
            // inside this trim's map enumeration; the membership build and the
            // fresh-entry guard ride the same lock, and the debounced persist is
            // scheduled by the manager).
            _queueManager.RecordStoppedPositionAndTrim(device, queue, stopItemId, realPositionTicks, stoppedItemBookShaped);
            Logger.LogDebug(
                "Saved to ItemPositionState: item={ItemId}, ticks={Ticks}, bookShaped={BookShaped}",
                req.Token, realPositionTicks, stoppedItemBookShaped);

            // 2. Self-verify the Jellyfin UserData write (JF-581): the report above
            //    routes through SessionManager.OnPlaybackStopped → UpdatePlayState,
            //    which never persisted for Alexa sessions on the live 12.1 incident
            //    (zero-runtime .strm items skip the percentage branches). Resolve the
            //    Jellyfin user from the SESSION id; the plugin identity id (user.Id,
            //    the LWA token GUID) is NOT a Jellyfin user id, and resolving through
            //    it silently skipped this whole block before JF-581; re-read after the
            //    report, and write the position directly when it did not land.
            //    SaveUserData bypasses UpdatePlayState, so the zero-runtime shape
            //    writes too. JF-812: the item is the ONE resolution made above.
            try
            {
                if (stoppedItem != null)
                {
                    var jellyfinUser = _userManager.GetUserById(session.UserId);
                    if (jellyfinUser != null)
                    {
                        var data = _userDataManager.GetUserData(jellyfinUser, stoppedItem);
                        // Compare against THIS stop's position, not against 0: on a
                        // write-loss server the first stop direct-writes X and the
                        // next stop at Y would otherwise read X (non-zero, our own
                        // earlier write) and skip, pinning UserData at X forever.
                        // Equality means the session report already landed exactly
                        // this position (healthy server); inequality means it did not.
                        if (data == null || data.PlaybackPositionTicks != realPositionTicks)
                        {
                            data ??= new UserItemData { Key = stopItemId.ToString("N") };
                            data.PlaybackPositionTicks = realPositionTicks;
                            _userDataManager.SaveUserData(jellyfinUser, stoppedItem, data, UserDataSaveReason.PlaybackProgress, CancellationToken.None);
                            Logger.LogInformation(
                                "PlaybackStopped: Jellyfin UserData position did not land via the session report; wrote it directly: item={ItemId}, ticks={Ticks}",
                                req.Token, realPositionTicks);
                        }
                        else
                        {
                            Logger.LogDebug(
                                "Jellyfin UserData position verified after session report: item={ItemId}, ticks={Ticks}",
                                req.Token, data.PlaybackPositionTicks);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex,
                    "Failed to overwrite UserData for cross-client sync: item={ItemId}",
                    req.Token);
            }
        }

        // End the session to dismiss the APL screen when playback stops
        // (user pause/stop, system stop, or error). Keep alive only for
        // displacement events where a new track is already starting.
        if (isDisplacement)
        {
            return BuildKeepAliveResponse();
        }

        Logger.LogInformation("PlaybackStopped: ending session to dismiss APL screen");
        return BuildEndSessionResponse();
    }

}
