using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for AMAZON.ResumeIntent intents and resume directive.
/// Restores playback from the last known position using a four-tier fallback:
/// 1. Alexa AudioPlayer context (most accurate when device retains state)
/// 2. Jellyfin session play state
/// 3. DeviceQueue persisted state (survives device state loss after pause)
/// 4. Jellyfin server-side progress (queries last played item with resume position)
/// JF-507 critical review: no fallback 1-3 offset may be minted into the audio-only
/// transcode's ?start= as if it were item-absolute when it is not. JF-522 re-scoped
/// the provenance split: fallback 1 (the AudioPlayer context offset) is written by
/// AMAZON and counts the previous playback's OUTPUT timeline, stream-relative by
/// platform contract, so it still goes through the shared rebase in
/// PlaybackLaunchBuilder.ResolveResumedAudioLaunch (JF-514/JF-520: base+offset against the
/// launch-scoped base, drop to a 0-restart when none is recorded); fallbacks 2-3
/// (session PlayState, DeviceQueue.CurrentPositionTicks) are persisted ITEM-ABSOLUTE
/// by the event writers since the JF-522 writer fix (the stop event composes the
/// stream's launch base at write time), so they pass through unchanged. Values a
/// rolling deploy may still carry from the pre-JF-522 raw regime mint early, never
/// past the true position, and heal on the first post-deploy stop. JF-521: a
/// stream-relative composition that reaches or exceeds the item's runtime (when
/// known) is never minted; the raw offset wins.
/// JF-983 (issue #48): the SOLE claimer of the hardware Play tap
/// (PlaybackController.PlayCommandIssued; Amazon documents it as "start or resume
/// playback", this ladder's semantics. PlayIntentHandler formerly won the
/// alphabetical tie and its Enqueue/Empty arms made the tap an intermittent
/// no-op). The already-PLAYING arm's Empty() (ShouldEndSession=true, no speech,
/// no directives) complies with the tap response contract: audio already playing
/// means the button has nothing to do. JF-988: the tap on a PAUSED VideoApp
/// medium (the NativeControlsForBooks book resume, fallback 4's movie/episode
/// launch) answers the same compliant Empty via TapVideoAppMediumNoOp: the tap
/// class allows only AudioPlayer directives, so the launch would be rejected
/// on the wire anyway and the tap cannot resume a screen-medium item.
/// Fallback 4 is structurally safe: its video branch launches via the VideoApp path
/// (never resolves an audio launch, never records a base) and its audio branch uses
/// the raw static URL (audio items never transcode). The NativeControlsForBooks book
/// branches (JF-563: fallback-4 AND the tail, via one shared helper) have the same
/// property: the sliced VideoApp playlist launch never resolves an audio launch or
/// records a base, the fallback ticks they mint are only ever item-absolute (a book
/// never transcodes, so its raw-static output timeline IS its item timeline), and a
/// screenless device degrades to the raw-static AudioPlayer shape.
/// </summary>
public class ResumeIntentHandler : BaseHandler
{
    private readonly Cast.CastDispatcher? _castDispatcher;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly DeviceQueueManager? _queueManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="ResumeIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="queueManager">Optional per-device queue manager for pause/resume state.</param>
    public ResumeIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILoggerFactory loggerFactory,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        DeviceQueueManager? queueManager = null,
        Cast.CastDispatcher? castDispatcher = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _queueManager = queueManager;
        _castDispatcher = castDispatcher;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        PlaybackControllerRequest? playbackControllerRequest = request as PlaybackControllerRequest;
        return (intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.AmazonResume, System.StringComparison.Ordinal)) ||
            (playbackControllerRequest != null && playbackControllerRequest.PlaybackRequestType is PlaybackControllerRequestType.Play);
    }

    /// <summary>
    /// Resume paused media playback.
    /// Uses four-tier fallback for position recovery: Alexa context, Jellyfin session, DeviceQueue, server-side progress.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Skill response with AudioPlayer directive, or error message.</returns>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        string locale = GetLocale(request);
        var intentReq = request as IntentRequest;
        Logger.LogDebug("ResumeIntent: entered, locale={Locale}, playerActivity={Activity}", locale, context.AudioPlayer?.PlayerActivity);

        // JF-1012: on a cast-bound device, resume means the RECEIVER's queue resumes
        // (the Echo holds none). Null (no binding/flag/refusal) falls through to the
        // ordinary resume ladder unchanged.
        string? castDeviceId = context.System?.Device?.DeviceID;
            // The Echo-owns-playback gate (code-review A1): when the Echo itself is
            // actively playing (a book chapter, or audio left after a failed cast), the
            // ordinary paths below own the word; the cast command runs only when the
            // Echo is idle, the steady state of a cast-bound device whose play was
            // replaced by the cast confirmation.
            string? echoActivity = context.AudioPlayer?.PlayerActivity;
            bool echoOwnsPlayback = string.Equals(echoActivity, "PLAYING", System.StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(context.AudioPlayer?.Token) && string.Equals(echoActivity, "PAUSED", System.StringComparison.Ordinal));
        if (_castDispatcher != null && !string.IsNullOrEmpty(castDeviceId) && !echoOwnsPlayback)
        {
            SkillResponse? castAnswer = await _castDispatcher.TryTransportCommandAsync(request, user.Id, castDeviceId, Cast.CastTransportCommand.Resume).ConfigureAwait(false);
            if (castAnswer != null)
            {
                // The hardware Play tap rides this handler (CanHandle claims it): a
                // PlaybackController response may carry NO speech (JF-983), so the tap
                // answers the silent flag-off shape, not the spoken line.
                return request is PlaybackControllerRequest
                    ? ResponseBuilder.Empty()
                    : castAnswer;
            }
        }

        if (string.Equals(context.AudioPlayer?.PlayerActivity, "PLAYING", StringComparison.Ordinal))
        {
            Logger.LogDebug("ResumeIntent: already PLAYING, returning empty");
            return ResponseBuilder.Empty();
        }

        // Prefer AudioPlayer token (survives session cleanup after PlaybackStopped),
        // fall back to session's now-playing item ID. JF-910 audit: the token may be
        // COMPOSITE (the JF-655 launch generation, the JF-447 sleep deadline), and
        // adopting it RAW put the suffix into the tail's stream URL path and the
        // launch mint, so it is canonicalized to the bare item id at this ONE intake
        // (the codec's canonicalizer owns the rule); every compare in this file
        // already goes through the codec.
        string? item_id = StreamTokenCodec.CanonicalizeItemId(context.AudioPlayer?.Token)
            ?? session?.FullNowPlayingItem?.Id.ToString();

        int offset = 0;

        Logger.LogDebug(
            "ResumeIntent: device={DeviceId}, audioPlayer token={Token} activity={Activity} offset={AudioOffset}ms, session itemId={SessionItem}",
            context.System?.Device?.DeviceID,
            context.AudioPlayer?.Token,
            context.AudioPlayer?.PlayerActivity,
            context.AudioPlayer?.OffsetInMilliseconds,
            session?.FullNowPlayingItem?.Id.ToString());

        // JF-522 per-fallback provenance: only fallback 1 (the AudioPlayer context
        // offset, written by AMAZON) is stream-relative by platform contract. The
        // plugin-written fallbacks 2-3 (session PlayState, DeviceQueue position) are
        // persisted ITEM-ABSOLUTE since the JF-522 writer fix, so they pass through
        // unchanged; the pre-JF-522 values a rolling deploy may still hold are read
        // conservatively (they mint early, never past the true position).
        bool offsetIsStreamRelative = false;

        if (!string.IsNullOrEmpty(item_id))
        {
            // Fallback 1: Alexa AudioPlayer context (most accurate when device retains state).
            // The device offset is relative to the PREVIOUS playback's output timeline,
            // which for a transcode-routed item starts at that stream's ?start= point.
            // The tail rebases it against the launch-scoped base (JF-520/JF-522, the same
            // correction the offer/Yes path shipped in JF-514); no base drops it.
            if (context.AudioPlayer != null && context.AudioPlayer.OffsetInMilliseconds > 0)
            {
                offset = (int)context.AudioPlayer.OffsetInMilliseconds;
                offsetIsStreamRelative = true;
                Logger.LogDebug("ResumeIntent: using AudioPlayer context offset={OffsetMs}ms (device-derived, output-timeline-relative)", offset);
            }
            // Fallback 2: Jellyfin session play state. Persisted item-absolute by the
            // event writers since JF-522 (launch base composed at write time).
            else if (session?.PlayState != null)
            {
                offset = ResumeMath.TicksToMs(session.PlayState.PositionTicks ?? 0);
                Logger.LogDebug(
                    "ResumeIntent: using session playState offset={OffsetMs}ms (ticks={Ticks}, item-absolute since JF-522)",
                    offset, session.PlayState?.PositionTicks);
            }
        }

        // Fallback 3: the device resume truth-source (JF-619: the ONE resolver shared
        // with the LaunchRequest offer; survives after AudioPlayer.Stop clears context
        // AND session). HOISTED out of the item_id!=null guard (live incident
        // 2026-09-22): a one-shot resume arriving after PlaybackStopped has BOTH a null
        // token and a null session item - the exact shape this fallback was built for -
        // and the old placement made it unreachable there, so resume fell straight to
        // server-side progress and launched a stale unrelated in-progress episode while
        // the queue held the item stopped seconds earlier.
        //
        // The resolver names a WINNER (fresher stamp) and this fallback tries the
        // winner FIRST, then the OTHER arm (review round: a winner with no resumable
        // position - a launch that never started - must not discard the loser's good
        // item-absolute position). Per-source gates: the QueuePointer arm holds items
        // the device played through AudioPlayer (audio, audio-routed episodes, flat
        // books) with the persisted item-absolute position; the LastPlayed arm is
        // launch-time and video-inclusive, but a Movie/Episode from it means a VideoApp
        // play, which only fallback 4's VideoApp branch can resume properly (the tail
        // here builds an audio-only launch), so those kinds are left to fallback 4.
        // The adopted id is MATERIALIZED through the library before use; a deleted
        // item, an item finished elsewhere (Played), or a content-disabled kind falls
        // through instead of minting a dead or wrong-shaped launch; the resolved
        // BaseItem rides to the tail so the codec probe (JF-507) and the audiobook
        // branch see a real item. The token guard keeps a DISPLACED token
        // authoritative. offset==0 is the sole gate because item_id empty implies
        // offset 0 here (offset is only assigned inside the block above).
        BaseItem? queueItem = null;
        if (offset == 0 && _queueManager != null)
        {
            string deviceId = context.System?.Device?.DeviceID ?? string.Empty;
            (string? winnerId, DeviceQueueManager.DeviceResumeSource winnerSource) = _queueManager.GetDeviceResumePointer(deviceId);
            DeviceQueue? queue = _queueManager.GetQueue(deviceId);
            (string? loserId, DeviceQueueManager.DeviceResumeSource loserSource) = winnerSource == DeviceQueueManager.DeviceResumeSource.QueuePointer
                ? (queue?.LastPlayedItemId, DeviceQueueManager.DeviceResumeSource.LastPlayed)
                : (queue?.CurrentItemId, DeviceQueueManager.DeviceResumeSource.QueuePointer);

            Jellyfin.Database.Implementations.Entities.User? queueUser =
                session != null ? ResolveJellyfinUser(_userManager, session.UserId, locale).User : null;

            foreach ((string? tryId, DeviceQueueManager.DeviceResumeSource trySource) in
                     new[] { (winnerId, winnerSource), (loserId, loserSource) })
            {
                if (string.IsNullOrEmpty(tryId) || queueItem != null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(context.AudioPlayer?.Token)
                    && !StreamTokenCodec.NamesItem(context.AudioPlayer.Token, tryId))
                {
                    continue;
                }

                BaseItem? candidate = Guid.TryParse(tryId, out Guid tryGuid)
                    ? _libraryManager.GetItemById(tryGuid)
                    : null;

                // The ONE kind ladder (JF-629); the null tail (a shape outside the
                // four content kinds) skips the candidate, this consumer's meaning.
                Jellyfin.Data.Enums.BaseItemKind? candidateKind = Util.ItemKindLadder.TryKind(candidate);

                if (trySource == DeviceQueueManager.DeviceResumeSource.LastPlayed
                    && candidateKind is BaseItemKind.Movie or BaseItemKind.Episode)
                {
                    Logger.LogInformation(
                        "ResumeIntent: device resume candidate {ItemId} (LastPlayed, video kind) left to fallback 4's VideoApp resume",
                        tryId);
                    continue;
                }

                UserItemData? pointerData = candidate != null && queueUser != null
                    ? _userDataManager.GetUserData(queueUser, candidate)
                    : null;

                // JF-1025: the sticky-Played fix. The gate used to be an
                // unconditional `pointerData?.Played == true` on BOTH arms, which for
                // music (Jellyfin's Played flag survives later partial listens on the
                // 12.x lines this plugin ships against) rejected the device pointer
                // for any song the household had ever finished: the post-stop one-shot
                // resume then fell to the server-side progress fallback and launched
                // an unrelated in-progress item, the exact 2026-09-22 incident class
                // JF-617/JF-619 were built to close. The QueuePointer arm now dates
                // the finish against the pointer's own JF-619 write stamp through the
                // ONE shared predicate (DeviceQueueManager.PlayedElsewhereSincePointerWrite):
                // a Played flag whose LastPlayedDate is OLDER than the stop is
                // yesterday's finish, not a foreign completion, and the pointer wins.
                // The LastPlayed arm keeps the unconditional flag: its
                // ResolveResumeTicks discipline reads a finished item whose server
                // position reset to 0 (the completed-listen reset) as a fresh
                // start, suppressing the plugin store's older mid-listen position
                // (the JF-581 rule: a completed listen is the later truth) - and
                // for a played item with a PERSISTED server position,
                // ResolveResumeTicks returns that position before the flag is ever
                // consulted, so the unconditional flag is the only leg that kills
                // the candidate. A sticky-Played winner rejected here falls to the
                // QueuePointer loser, which the stamp-aware gate now accepts.
                bool fromQueuePointer = trySource == DeviceQueueManager.DeviceResumeSource.QueuePointer;
                bool played = pointerData?.Played == true;
                bool playedElsewhere = fromQueuePointer
                    ? DeviceQueueManager.PlayedElsewhereSincePointerWrite(pointerData, queue?.CurrentItemWrittenAt)
                    : played;
                if (fromQueuePointer && played && !playedElsewhere)
                {
                    Logger.LogDebug(
                        "ResumeIntent: device resume candidate {ItemId} carries a sticky Played flag predating the pointer write; the pointer is the device's own stop, not a foreign completion (JF-1025)",
                        tryId);
                }

                // Queue-pointer source: the persisted item-absolute position. LastPlayed
                // source: the offer's discipline (ResolveResumeTicks; a null UserData
                // seed still lets its plugin-store fallback arm fire, which is what it
                // was built for on the 2026-09-16 write-loss incident).
                long pointerTicks = fromQueuePointer
                    ? queue?.CurrentPositionTicks ?? 0
                    : DeviceQueueManager.ResolveResumeTicks(
                        _queueManager, deviceId, tryId!,
                        pointerData?.PlaybackPositionTicks ?? 0,
                        playedElsewhere, Logger, "ResumeIntent");

                if (candidate != null && candidateKind != null && !playedElsewhere && pointerTicks > 0
                    && FilterByContentAccess(new[] { candidateKind.Value }).Length > 0)
                {
                    item_id = tryId;
                    queueItem = candidate;
                    offset = ResumeMath.TicksToMs(pointerTicks);
                    Logger.LogInformation(
                        "ResumeIntent: using device resume pointer for device {DeviceId} (source={Source}): item={ItemId}, offset={OffsetMs}ms",
                        deviceId, trySource, item_id, offset);
                }
                else
                {
                    Logger.LogInformation(
                        "ResumeIntent: device resume candidate {ItemId} (source={Source}) rejected ({Reason}); falling through to the next candidate",
                        tryId, trySource,
                        candidate == null ? "item no longer in the library" : candidateKind == null ? "unsupported item kind" : playedElsewhere ? "marked played elsewhere" : pointerTicks <= 0 ? "no resumable position recorded" : "content type disabled");
                }
            }
        }

        // Fallback 4: Jellyfin server-side progress (queries last played item with resume position)
        if (string.IsNullOrEmpty(item_id))
        {
            Logger.LogDebug("ResumeIntent: no item_id from context/session, trying server-side progress fallback");
            if (session == null)
            {
                return MissTell("NoMediaPlaying", (IntentRequest)request, locale);
            }

            var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
            if (userError != null)
            {
                return userError;
            }

            // JF-327: the re-fetch (fresh config) would drop the device-library
            // scoping applied at the request funnel; re-apply it (idempotent).
            // The input is never null here (?? user), and Apply is null-in/null-out,
            // so the null-forgiving fallback is defensive only.
            Entities.User pluginUser = Util.DeviceLibraryBindingResolver.Apply(
                context, _config.GetUserById(user.Id) ?? user, _config, Logger) ?? user;
            BaseItemKind[] contentTypes = FilterByContentAccess(new[] { BaseItemKind.Audio, BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.AudioBook });

            var (resumeItem, resumeTicks) = FindLastPlayedItemWithProgress(
                jellyfinUser!,
                _libraryManager,
                _userDataManager,
                pluginUser,
                contentTypes,
                Logger);

            if (resumeItem != null)
            {
                Logger.LogInformation(
                    "ResumeIntent: using server-side progress fallback: item={ItemName} ({ItemId}), position={Position}",
                    resumeItem.Name, resumeItem.Id, ResumeMath.FormatPosition(resumeTicks));

                item_id = resumeItem.Id.ToString();
                offset = ResumeMath.TicksToMs(resumeTicks);

                // NativeControlsForBooks (JF-563): an audiobook resumes through the same
                // VideoApp HLS entry PlayBook uses (the sliced ?start= playlist), not the
                // flat /Audio stream that loses the seek bar the flag exists to provide.
                // Gated at the caller, NOT in IsVideoAppLaunchItem: the predicate is the
                // durable movie-shaped kind list whose other callers (the resume offer's
                // screenless gate, Repeat's displacement classification) must not treat a
                // book as video, and the flag is mutable config (the JF-499 W1 split).
                SkillResponse? bookResponse = await TryBuildNativeControlsBookResumeAsync(
                    resumeItem, resumeTicks, user, context, request, locale).ConfigureAwait(false);
                if (bookResponse != null)
                {
                    return bookResponse;
                }

                // Video items use the VideoApp launch directive (the shared predicate owns
                // the kind list, JF-505; LiveTvChannel included)
                if (PlaybackLaunchBuilder.IsVideoAppLaunchItem(resumeItem))
                {
                    // JF-498 codec-routed source; JF-505 screenless-device gate (shared launch builder).
                    // JF-501: the announce is spoken progressively (directive-only final response).
                    // JF-565: this fallback is a resume ask, so the launch carries the
                    // stored position (the ?start= slice; VideoApp has no offset
                    // parameter). Review finding: the position-bearing announce is
                    // gated on actual DELIVERY (Static route and the runtime clamp
                    // degrade to a fresh start).
                    string resumeUrl = Launch.GetVideoAppLaunchUrl(resumeItem, user, resumeTicks, out bool resumeDelivered);
                    // A MOVIE keeps the pre-existing positional announce (the documented
                    // limitation: VideoApp movies cannot seek, the position is informational).
                    bool claimPosition = resumeDelivered || resumeItem is MediaBrowser.Controller.Entities.Movies.Movie;
                    IOutputSpeech announce = claimPosition
                        ? new PlainTextOutputSpeech(
                            ResponseStrings.Get("NowPlayingWithPosition", locale, resumeItem.Name, ResumeMath.FormatPosition(resumeTicks)))
                        : new PlainTextOutputSpeech(ResponseStrings.Get("NowPlaying", locale, resumeItem.Name));
                    // JF-586: on a screenless device (an Echo Dot) an EPISODE degrades to
                    // the AudioPlayer audio-only launch instead of the screen-required
                    // refusal; movies/live TV keep the capability refusal inside the
                    // shared builder.
                    SkillResponse videoLaunch = await Launch.BuildEpisodeLaunchResponseAsync(
                        context,
                        request,
                        locale,
                        resumeItem,
                        user,
                        resumeUrl,
                        resumeTicks,
                        announce).ConfigureAwait(false);

                    // JF-988: the play tap cannot resume a VideoApp medium; see
                    // TapVideoAppMediumNoOp. The screenless degrade (an AudioPlayer
                    // directive) passes through and keeps the audible audio resume.
                    return TapVideoAppMediumNoOp(request, videoLaunch) ?? videoLaunch;
                }

                // Audio/AudioBook items use AudioPlayer response with offset
                // (JF-699 item 1: a refusal throws and RequestPipeline answers it;
                // a seek-mode audio item can delegate to the token-gated video-audio
                // endpoint inside the chokepoint).
                var audioResponse = Launch.BuildAudioPlayerResponse(
                    PlayBehavior.ReplaceAll,
                    Launch.GetStreamUrl(item_id, user),
                    item_id,
                    resumeItem,
                    user,
                    context,
                    offset,
                    libraryManager: _libraryManager);

                // Announce resume position if enabled. JF-693: the announce rides a
                // delivered launch only (the static URL never refuses today; the gate
                // keeps the JF-687 refusal Tell safe here too).
                if (offset > 0 && pluginUser.AnnouncePositionOnResume)
                {
                    string positionStr = ResumeMath.FormatTimeSpan(TimeSpan.FromMilliseconds(offset), locale);
                    PlaybackLaunchBuilder.AttachAnnounceIfLaunched(
                        audioResponse,
                        new PlainTextOutputSpeech
                        {
                            Text = ResponseStrings.Get("ResumingAtPosition", locale, positionStr)
                        });
                }

                return audioResponse;
            }

            return MissTell("NoMediaPlaying", (IntentRequest)request, locale);
        }

        // JF-563: the same book routing for a session-held book. A VideoApp launch never
        // sets the AudioPlayer token, so a book resume typically reaches this tail via
        // FullNowPlayingItem; without this branch it would flat-launch and lose the
        // sliced-resume seek bar. The token guard keeps a DISPLACED token authoritative
        // (a different item playing), mirroring the DeviceQueue fallback's discipline.
        if (string.IsNullOrEmpty(context.AudioPlayer?.Token)
            || StreamTokenCodec.NamesItem(context.AudioPlayer.Token, session?.FullNowPlayingItem?.Id.ToString()))
        {
            SkillResponse? bookResponse = await TryBuildNativeControlsBookResumeAsync(
                queueItem ?? session?.FullNowPlayingItem,
                // offset is MILLISECONDS here (every writer of it converts to ms);
                // the helper's fallback parameter is ticks. Convert once, mirroring
                // the YesIntent resume-confirm call site (review major, JF-567).
                TimeSpan.FromMilliseconds(offset).Ticks,
                user, context, request, locale).ConfigureAwait(false);
            if (bookResponse != null)
            {
                return bookResponse;
            }
        }

        // The tail's item: the queue-resolved BaseItem when fallback 3 adopted it
        // (review finding: the codec probe and the APL metadata need a real item, and
        // session.FullNowPlayingItem is null in every newly reachable queue shape),
        // otherwise the session's now-playing item.
        BaseItem? tailItem = queueItem ?? session?.FullNowPlayingItem;

        // JF-758 launch pairing: the tail's metadata item must be the item item_id
        // NAMES, never the session pointer it displaced. Pre-belt this tail launched
        // a displaced token's stream with the STALE session item's metadata (the
        // JF-750 wrong-item class, live in the SessionHeldBook_DisplacedToken shape
        // the server-progress suite pins); the builders' pairing belt now rejects
        // that pair at first fire. The compare goes through StreamTokenCodec (the
        // one-parser rule every token-vs-id comparison in this file follows), so a
        // composite token ({guid}|launch:n, {guid}|sleep:t) resolves to the item it
        // names and is followed too. A queue-adopted tail (fallback 3 above) never
        // lands here in practice: adoption sets item_id and queueItem together from
        // one candidate id, so the compare reads equal and skips. An id that names
        // the session item keeps it; an id the library cannot resolve (deleted item,
        // unknown-suffix token) degrades to the null-item contract, never a
        // mismatch.
        if (tailItem != null
            && StreamTokenCodec.TryGetItemId(item_id, out Guid launchedId)
            && launchedId != tailItem.Id)
        {
            BaseItem? tokenItem = _libraryManager.GetItemById(launchedId);
            Logger.LogDebug(
                "ResumeIntent: token names item {TokenItemId}, displaced from the session item {SessionItemId}; launch metadata follows the token (resolved in library: {TokenItemResolved})",
                launchedId, tailItem.Id, tokenItem != null);
            tailItem = tokenItem;

            // The session-sourced offset (fallback 2) counts whatever item the
            // session last progress-reported, and with a displaced token that is
            // most plausibly the TOKEN item itself: the progress writers report the
            // actually-playing item with item-absolute ticks (JF-522), so zeroing
            // would throw away the token item's own position and restart a
            // position-correct resume at 0:00. The honest re-derivation: resolve the
            // offset from the TOKEN item's own sources through the ONE
            // UserData-first resolver (UserData, then the plugin store, played
            // items at 0), which keeps the common displaced-with-own-position shape
            // resuming where it left off and reads 0 for a genuinely foreign
            // session row (a stale position for another item is this item's
            // nothing). Only the device-derived stream-relative offset (fallback 1)
            // is kept as-is: it already counts the token item's own stream
            // timeline.
            if (!offsetIsStreamRelative)
            {
                string? swapDeviceId = context.System?.Device?.DeviceID;
                Jellyfin.Database.Implementations.Entities.User? swapUser =
                    session != null ? ResolveJellyfinUser(_userManager, session.UserId, locale).User : null;
                UserItemData? tokenUserData = tokenItem != null && swapUser != null
                    ? _userDataManager.GetUserData(swapUser, tokenItem)
                    : null;
                offset = ResumeMath.TicksToMs(DeviceQueueManager.ResolveResumeTicks(
                    _queueManager,
                    swapDeviceId,
                    launchedId.ToString(),
                    tokenUserData?.PlaybackPositionTicks ?? 0,
                    tokenUserData?.Played == true,
                    Logger,
                    "ResumeIntent displaced token"));
            }
        }

        // The tail's JF-514 correction, adopted from the offer path (JF-520) and
        // re-scoped by JF-522: the AudioPlayer-context offset (Amazon-written) stays
        // stream-relative forever, so the tail rebases ONLY that one against the
        // launch-scoped base. PlaybackLaunchBuilder.ResolveResumedAudioLaunch owns the shared
        // shape: probe + read the active launch base, rebase base+offset
        // (item-absolute) when one exists, drop to a 0-restart when none does
        // (pre-deploy launch, wiped scope), pass through for raw-static items and
        // item-absolute offsets. The base read lives INSIDE the helper, structurally
        // before the resolve/directive that overwrites it (JF-520; was
        // comment-enforced here in JF-514).
        AudioLaunchSource source = Launch.ResolveResumedAudioLaunch(
            tailItem, item_id!, user, offset, offsetIsStreamRelative,
            context?.System?.Device?.DeviceID, _queueManager, "ResumeIntent");

        var response = Launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll,
            source,
            item_id!,
            tailItem,
            user,
            context,
            queueManager: _queueManager,
            libraryManager: _libraryManager);

        Logger.LogDebug(
            "ResumeIntent: final response itemId={ItemId}, offset={OffsetMs}ms",
            item_id, source.OffsetMs);

        // Proactive position announcement when enabled and we have a non-zero offset.
        // Uses the EFFECTIVE offset (source.OffsetMs): a dropped stream-relative offset
        // must not be announced as the position playback restarts from.
        // JF-693: the transcode/speed-routed source can be token-gated, so the announce
        // rides a delivered launch only; the JF-687 refusal Tell keeps its message.
        if (source.OffsetMs > 0)
        {
            Entities.User? pluginUser = _config.GetUserById(user.Id);
            if (pluginUser?.AnnouncePositionOnResume == true)
            {
                string positionStr = ResumeMath.FormatTimeSpan(TimeSpan.FromMilliseconds(source.OffsetMs), locale);
                PlaybackLaunchBuilder.AttachAnnounceIfLaunched(
                    response,
                    new PlainTextOutputSpeech
                    {
                        Text = ResponseStrings.Get("ResumingAtPosition", locale, positionStr)
                    });
            }
        }

        return response;
    }

    /// <summary>
    /// JF-988: the recognized-platform-limit arm for a hardware Play tap on a
    /// VideoApp medium. The JF-983 wire gate proved from the live Amazon docs that a
    /// PlaybackController response may carry ONLY AudioPlayer directives, so a
    /// VideoApp.Launch built for a play tap is rejected on the wire and there is NO
    /// compliant directive that could resume the item: the tap cannot resume a
    /// screen-medium item (a book under NativeControlsForBooks, a movie/episode), a
    /// platform limit in the same family as the JF-564 video notes (VideoApp
    /// playback has no pause directive and no voice resumption either). The honest
    /// answer is the same compliant Empty the already-PLAYING arm returns
    /// (ShouldEndSession=true, no speech, no directives): a Tell is BANNED on the
    /// tap class, so there is nothing the button can say. The arm lives HERE, not in
    /// the gate, because the handler knows the medium before the banned directive is
    /// built; the gate stays a pure contract belt whose Warning keeps meaning
    /// 'a fix fired here is a leg bug'. Applied AFTER the builders so the
    /// screenless-device degrade (the builders' AudioPlayer flat-resume arm) passes
    /// through untouched: that resume is a legal, audible tap response. With this arm
    /// answering compliant Empty at the source, the gate never sees a VideoApp
    /// directive from this handler and its Warning stays silent.
    /// </summary>
    /// <param name="request">The skill request, for the tap provenance check (null is not a tap).</param>
    /// <param name="response">The response the arm built.</param>
    /// <returns>The compliant Empty when this is a tap carrying a VideoApp.Launch; null to keep the built response.</returns>
    private SkillResponse? TapVideoAppMediumNoOp(Request? request, SkillResponse response)
    {
        if (request is null || !BaseHandler.IsTapRequest(request) || !PlaybackLaunchBuilder.HasVideoAppLaunchDirective(response))
        {
            return null;
        }

        Logger.LogInformation(
            "ResumeIntent: hardware Play tap on a VideoApp medium answers the documented compliant empty (PlaybackController responses allow only AudioPlayer directives, so the tap cannot resume a book/movie); recognized platform limit, not a leg bug");
        return ResponseBuilder.Empty();
    }

    /// <summary>
    /// JF-563: the NativeControlsForBooks resume of an audiobook, shared by fallback-4
    /// (server-side progress) and the tail (a session-held book; a VideoApp launch never
    /// sets the AudioPlayer token, so a book resume usually arrives via
    /// FullNowPlayingItem). Rides the same sliced VideoApp HLS playlist PlayBook uses,
    /// tracker position first, the caller's fallback ticks when the tracker is cold.
    /// Returns null when the item is not a book or NativeControlsForBooks is off, so
    /// the caller falls through to its normal path. The position announce honors
    /// AnnouncePositionOnResume (JF-861, like the flat-resume siblings); the launch
    /// itself is unconditional. On a screenless device both builders degrade to the
    /// AudioPlayer flat resume, so the flag cannot break the play.
    /// </summary>
    /// <param name="item">The book item to resume (chapter or single-file book).</param>
    /// <param name="fallbackTicks">The caller's best position (server progress or session offset; item-absolute for a book, which never transcodes). SIGN-ONLY CONTRACT (JF-584): the value is used solely for its &gt;0 / &lt;=0 split (fresh vs flat-resume); it is never a slice value, so a units error here cannot mis-seek; but anyone promoting it to a slice must first fix the chapter-vs-book timeline (the JF-567 review major).</param>
    /// <param name="user">The user for the stream URL.</param>
    /// <param name="context">The Alexa context, for the JF-505 screenless-device check.</param>
    /// <param name="request">The skill request, for the JF-501 progressive announce vehicle.</param>
    /// <param name="locale">The request locale for response strings.</param>
    /// <returns>The book resume response, or null when this is not a NativeControlsForBooks-on book resume.</returns>
    private async Task<SkillResponse?> TryBuildNativeControlsBookResumeAsync(
        BaseItem? item,
        long fallbackTicks,
        Entities.User user,
        Context? context,
        Request? request,
        string locale)
    {
        if (item is null
            || !AudiobookItems.IsAudioBook(item)
            || Plugin.Instance?.Configuration?.NativeControlsForBooks != true)
        {
            return null;
        }

        string bookKey = AudiobookItems.ResolveTrackedBookKey(item, _libraryManager);
        // Review major (JF-567): the fallback ticks are CHAPTER-relative (server
        // progress of the chapter leaf), while the sliced playlist runs the WHOLE-BOOK
        // concat timeline; slicing with a chapter-relative value lands mid-chapter-1.
        // Only the TRACKER's book-timeline position may slice; a cold tracker returns
        // null so the caller flat-resumes the chapter at its own offset instead (the
        // same discipline the LaunchRequest resume offer already applies).
        Alexa.Playback.AudiobookPositionTracker? positionTracker = Plugin.Instance?.AudiobookPositionTracker;
        long trackedTicks = positionTracker?.GetPositionTicks(bookKey) ?? 0;

        // JF-860 read-side policy (canonical statement on the tracker's class
        // doc): this arm SPEAKS the tracker position (NowPlayingWithPosition
        // below), so the read runs through the SAME timeline-identity
        // arbitration the serve applies - an orphaned foreign-timeline mark
        // reads as ABSENT here too, and the announce can never name a position
        // the serve's gate will drop. Only a WARM key pays the identity
        // enumeration (the cost contract on TryResolveTrackedTimelineIdentity);
        // a gated read of 0 falls into the honest arms below (the flat chapter
        // resume at the server-progress offset, or a fresh launch with no
        // position announce).
        if (trackedTicks > 0
            && positionTracker != null
            && AudiobookItems.TryResolveTrackedTimelineIdentity(item, _libraryManager, user, Logger) is { } liveIdentity)
        {
            long gatedTicks = positionTracker.GetPositionTicks(bookKey, liveIdentity);
            if (gatedTicks != trackedTicks)
            {
                Logger.LogInformation(
                    "ResumeIntent: audiobook '{BookName}' ({BookKey}) identity-gated tracker read {GatedTicks} ticks (raw max {RawTicks} ticks, timeline {ChapterCount} chapters / {DurationTicks} ticks): an orphaned foreign-timeline mark reads as absent so the announce matches the serve",
                    item.Name, bookKey, gatedTicks, trackedTicks, liveIdentity.ChapterCount, liveIdentity.DurationTicks);
                trackedTicks = gatedTicks;
            }
        }

        Logger.LogInformation(
            "ResumeIntent: audiobook '{BookName}' ({BookKey}) tracker={TrackedTicks} ticks, fallback={FallbackTicks} ticks (chapter-relative, not book-timeline)",
            item.Name, bookKey, trackedTicks, fallbackTicks);

        if (trackedTicks <= 0)
        {
            if (fallbackTicks <= 0)
            {
                // No position in either source: the same fresh VideoApp launch
                // PlayBook's no-progress path uses (no start slice), kept silent
                // (JF-699 item 1: a refusal throws; RequestPipeline answers it).
                // JF-799: bookChapterLaunch threads the launch context; behavior-
                // neutral today (the entry gate above guarantees an AudioBook
                // item, for which the gated and ungated climbs are identical) and
                // it keeps this site honest if that gate is ever relaxed for the
                // remapped shape.
                SkillResponse freshBookLaunch = Launch.BuildVideoAppAudioResponse(item.Id.ToString(), item, user, context: context, libraryManager: _libraryManager, bookChapterLaunch: true);

                // JF-988: the play tap cannot resume a VideoApp medium; see
                // TapVideoAppMediumNoOp.
                return TapVideoAppMediumNoOp(request, freshBookLaunch) ?? freshBookLaunch;
            }

            // Chapter progress only: return null so the caller flat-resumes the
            // chapter at its own (chapter-relative) offset.
            return null;
        }

        long startTicks = trackedTicks;

        SkillResponse bookResponse = Launch.BuildAudiobookResumeResponse(item, startTicks, user, context, _libraryManager);

        // JF-988: the play tap cannot resume a VideoApp medium; see
        // TapVideoAppMediumNoOp. Fires BEFORE the announce block (a tap response may
        // carry no speech at all); the screenless AudioPlayer degrade passes through.
        // A null answer FALLS THROUGH to the announce block below (the JF-861
        // announce rides the voice resume): this site keeps its null-check idiom,
        // the ?? form would skip the announce for every voice resume.
        SkillResponse? tapBookNoOp = TapVideoAppMediumNoOp(request, bookResponse);
        if (tapBookNoOp != null)
        {
            return tapBookNoOp;
        }

        // JF-861: the announce honors AnnouncePositionOnResume like its siblings.
        // JF-501: the announce rides the progressive vehicle on a VideoApp launch (a
        // directive-only final response can have its speech cut); non-intent requests
        // and failed sends keep it on the final response. JF-699 item 1: throw-or-
        // launch (a refusal throws and RequestPipeline answers it, so the JF-693
        // refusal gate is gone); the remaining HasLaunchDirective check is the roster
        // belt, kept as a DIRECT assignment (not the attach helper) because the
        // vehicle's null-on-success result must CLEAR the speech, which the
        // null-means-keep attach helper cannot express.
        if (PlaybackLaunchBuilder.HasLaunchDirective(bookResponse)
            && _config.GetUserById(user.Id)?.AnnouncePositionOnResume == true)
        {
            bookResponse.Response.OutputSpeech = await Launch.SpeakVideoLaunchAnnounceAsync(
                context,
                request,
                new PlainTextOutputSpeech(
                    ResponseStrings.Get("NowPlayingWithPosition", locale, item.Name, ResumeMath.FormatPosition(startTicks)))).ConfigureAwait(false);
        }

        return bookResponse;
    }
}
