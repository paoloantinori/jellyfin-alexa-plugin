using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for SleepTimerIntent. Encodes a stop deadline into the current
/// AudioPlayer token so that <c>PlaybackNearlyFinishedEventHandler</c> can
/// check it and stop playback when the deadline passes. JF-632: over a
/// VideoApp-routed medium no deadline can ever fire and the re-issue would be
/// parallel unstoppable audio, so the handler answers the honest refusal Tell
/// instead (the PauseIntentHandler JF-564 precedent).
/// </summary>
public class SleepTimerIntentHandler : BaseHandler
{
    private readonly ILibraryManager? _libraryManager;
    private readonly DeviceQueueManager? _queueManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="SleepTimerIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Session manager instance.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="loggerFactory">Logger factory instance.</param>
    /// <param name="libraryManager">The library manager, to resolve the ledger item of the JF-632 medium classification. Null keeps the pre-JF-632 behavior.</param>
    /// <param name="queueManager">Optional per-device queue manager (the last-played ledger the JF-632 medium classification reads).</param>
    public SleepTimerIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILoggerFactory loggerFactory,
        ILibraryManager? libraryManager = null,
        DeviceQueueManager? queueManager = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _queueManager = queueManager;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null
            && string.Equals(intentRequest.Intent.Name, "SleepTimerIntent", StringComparison.Ordinal);
    }

    /// <summary>
    /// Set (or cancel) a sleep timer for the currently playing media, or refuse
    /// honestly when the playing medium is VideoApp-routed (JF-632).
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Skill response with updated AudioPlayer directive.</returns>
    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        if (IfFeatureDisabled(c => c.SleepTimerEnabled, request) is { } disabled)
        {
            return Task.FromResult(disabled);
        }

        string locale = GetLocale(request);
        IntentRequest intentRequest = (IntentRequest)request;

        // Extract the sleep_duration slot (JF-618: AMAZON.DURATION; carries its own
        // unit, resolving "cinque minuti"/"trenta secondi"/"mezz'ora" to ISO 8601).
        string? durationSlot = null;
        if (intentRequest.Intent.Slots != null
            && intentRequest.Intent.Slots.TryGetValue("sleep_duration", out Slot? slot))
        {
            durationSlot = slot.Value;
        }

        Logger.LogDebug("SleepTimer: entered, durationSlot={DurationSlot}", durationSlot);

        // JF-550 (dead-mic sweep; JF-549 class).
        if (BuildCancelDuringOpenElicit(intentRequest, locale, "SleepTimer") is { } elicitCancel)
        {
            return Task.FromResult(elicitCancel);
        }

        TimeSpan? duration = Util.ResumeMath.ParseAlexaDuration(durationSlot);
        if (duration is null)
        {
            Logger.LogDebug("SleepTimer: invalid duration, eliciting");
            return Task.FromResult(BuildDialogElicitResponse("DidNotCatchSleepTimer", locale, "sleep_duration", IntentNames.SleepTimer, Util.ElicitSlots.For(IntentNames.SleepTimer)));
        }

        // Nothing currently playing.
        if (session.FullNowPlayingItem == null)
        {
            Logger.LogDebug("SleepTimer: no media playing, returning Tell");
            LogMiss("NoMediaPlaying", (IntentRequest)request);
            return Task.FromResult<SkillResponse>(ResponseBuilder.Tell(ResponseStrings.Get("NoMediaPlaying", locale)));
        }

        // JF-632: the re-issue below is a ReplaceAll AudioPlayer.Play, and a VideoApp
        // launch never touches context.AudioPlayer.Token, so over a VideoApp-routed
        // medium (movie, episode, live TV, a NativeControlsForBooks book, JF-625
        // seek-mode music) this handler would re-issue the STALE audio item over the
        // running video: parallel audio the platform cannot stop (no VideoApp.Stop
        // exists), and no deadline could ever fire anyway (VideoApp playback emits no
        // events; the sleep deadline is enforced only at PlaybackNearlyFinished on the
        // AudioPlayer path). The ONE belt-inclusive screen-owner answer (classifier
        // + raw ledger route + kind kernel, which also separates a VideoApp-routed
        // audiobook from seek-mode music) lives on
        // PlaybackLaunchBuilder.ResolveScreenOwningMedium (JF-635 extraction, shared
        // with the loop-family gate so the two cannot drift); the seek-mode judgment:
        // that medium IS audio and a timer over it is a legitimate wish, but the
        // re-issue directive would double the audio of the very track playing, and
        // its deadline could not fire on the eventless VideoApp path, so it refuses
        // too (seek-mode line). Unknown (cold ledger, no library manager,
        // unresolvable item) keeps the audio paths unchanged.
        PlaybackLaunchBuilder.PlayingMedium medium = Launch.ResolveScreenOwningMedium(context, _libraryManager, _queueManager);
        if (PlaybackLaunchBuilder.IsVideoAppMedium(medium))
        {
            Logger.LogDebug("SleepTimer: {Medium} playing, refusing the re-issue honestly", medium);
            string refusalKey = medium == PlaybackLaunchBuilder.PlayingMedium.VideoAppAudio
                ? "CannotSetSleepTimerInSeekMode"
                : "CannotSetSleepTimerOverVideo";

            // The JF-564 pause-refusal shape: the honest line rides a response that
            // still carries AudioPlayer.Stop, so any DISPLACED audio under the video
            // (the stale stream this very scenario describes) is cleaned up instead
            // of left running behind the refusal.
            SkillResponse refusal = BaseHandler.BuildPauseResponse(keepSessionOpen: false, locale);
            refusal.Response.OutputSpeech = new PlainTextOutputSpeech(ResponseStrings.Get(refusalKey, locale));
            return Task.FromResult(refusal);
        }

        string itemId = context.AudioPlayer?.Token ?? session.FullNowPlayingItem.Id.ToString();

        // The item id is CANONICALIZED through the shared StreamTokenCodec before use
        // (JF-447: the format's one owner; the event handlers parse it with the same
        // codec). During sleep playback the current token already carries a sleep
        // suffix, and using the RAW token would put a composite id into the stream URL
        // path (unmatchable) and into the replay Token (the old deadline would persist
        // and the sleep would still fire after a cancel; re-arming used to stack a
        // second suffix whose deadline parse then failed). Both the cancel replay and
        // the re-arm mint below build from the CLEAN id.
        Guid itemGuid = StreamTokenCodec.TryGetItemId(itemId, out Guid parsed)
            ? parsed
            : Guid.TryParse(itemId, out Guid bare) ? bare : Guid.Empty;

        // JF-522/JF-636: the sleep re-issue/replay builds its AudioPlayerPlayDirective
        // directly (the one production site outside the BuildAudioPlayerResponse
        // chokepoint), so it owns its launch scope itself. The replay source is
        // resolved through the ONE resume resolver first (JF-520 doctrine): a
        // device-derived offset counts the OUTPUT timeline of the stream that
        // produced it (an atempo speed stream OR a transcode launch), so it must be
        // rebased against the launch scope's base+rate before it can seek the
        // replay, and a speed-routed item keeps its rate instead of silently
        // reverting to 1x. The scope write below then records the RESOLVED source's
        // base and rate (never a hand-pinned 0 over a speed stream).
        int offsetInMilliseconds = 0;
        bool offsetIsDeviceDerived = context.AudioPlayer != null && context.AudioPlayer.OffsetInMilliseconds > 0;
        if (offsetIsDeviceDerived)
        {
            offsetInMilliseconds = (int)context.AudioPlayer!.OffsetInMilliseconds;
        }
        else if (session.PlayState?.PositionTicks != null)
        {
            offsetInMilliseconds = (int)TimeSpan.FromTicks(session.PlayState.PositionTicks.Value).TotalMilliseconds;
        }

        AudioLaunchSource replaySource = itemGuid == Guid.Empty
            ? new AudioLaunchSource(Launch.GetStreamUrl(Guid.Empty.ToString(), user), offsetInMilliseconds, LaunchBaseMs: 0)
            : Launch.ResolveResumedAudioLaunch(
                session.FullNowPlayingItem,
                itemGuid.ToString(),
                user,
                offsetInMilliseconds,
                offsetIsDeviceDerived,
                context.GetDeviceId() is { Length: > 0 } scopeDeviceId ? scopeDeviceId : null,
                _queueManager,
                "SleepTimer re-issue");

        // JF-628: the re-issue IS a user-initiated play, so the ledger names the
        // re-issued track and the launch scope records the RESOLVED source. Shared by
        // the cancel replay and the arm below (both are ReplaceAll re-issues); the
        // route guard the review proved necessary lives in the VideoApp-medium GATE
        // above (it refuses on any WITHIN-WINDOW VideoApp-routed entry, absorbed
        // from this belt; JF-789 recency-bounded the belt's two hole arms, so an
        // outside-window belt-only shape no longer refuses (the accepted residual
        // recorded on ResolveScreenOwningMedium); every shape that reaches this
        // write is one the gate just classified as audio.
        void RecordReissueLedger()
        {
            if (itemGuid != Guid.Empty
                && context.GetDeviceId() is { Length: > 0 } reissueDeviceId
                && Plugin.Instance?.DeviceQueueManager is { } queues)
            {
                queues.RecordLaunchBase(reissueDeviceId, itemGuid.ToString(), replaySource.LaunchBaseMs, enqueued: false, replaySource.RatePerMille);
                queues.RecordLastPlayed(reissueDeviceId, itemGuid.ToString(), DeviceQueueManager.LaunchRoute.Audio);
            }
        }

        // Cancel mode: a zero duration ("ferma dopo zero", the legacy "0") replays
        // without a sleep deadline. The comparison is on the TimeSpan, NOT a rounded
        // minute count (review finding: PT29S rounded to 0 minutes and CANCELLED
        // instead of arming a 29-second timer).
        // JF-693 review (coordinator F2): the cancel runs BEFORE the delivery gate
        // below. Its purpose is to DISARM the armed deadline; refusing it with the
        // unrelated empty-secret configuration error would leave the deadline armed
        // (a cancel is not a launch ask - it takes the replay it can get).
        if (duration.Value <= TimeSpan.Zero)
        {
            // No-token tell: an unparseable token (and no id left to fall back to)
            // must not mint a replay directive from Guid.Empty, whose stream URL
            // would point at nothing (review finding on the cancel branch).
            if (itemGuid == Guid.Empty)
            {
                Logger.LogDebug("SleepTimer: cancel mode found no parseable item id in token={Token}, returning Tell", itemId);
                LogMiss("NoMediaPlaying", (IntentRequest)request);
                return Task.FromResult<SkillResponse>(ResponseBuilder.Tell(ResponseStrings.Get("NoMediaPlaying", locale)));
            }

            Logger.LogDebug("SleepTimer: cancel mode (duration={Duration}), replaying without deadline", duration.Value);
            RecordReissueLedger();
            var cancelDirective = new AudioPlayerPlayDirective
            {
                PlayBehavior = PlayBehavior.ReplaceAll,
                AudioItem = new AudioItem
                {
                    Stream = new AudioItemStream
                    {
                        // The canonicalized GUID feeds the stream URL (a composite id
                        // in the URL path is unmatchable), and the replay Token is the
                        // CLEAN id string with NO sleep suffix: a cancel replays with
                        // no deadline, so PlaybackNearlyFinished sees nothing to enforce.
                        // JF-655 review: a replay replacing the actively-playing stream
                        // of the same item mints a launch generation (the shared
                        // conditional mint), so its displaced old stream's late
                        // terminal event cannot classify REAL and dark the flag.
                        Url = replaySource.Url,
                        Token = PlaybackLaunchBuilder.MintStreamToken(context, itemGuid.ToString(), _queueManager),
                        OffsetInMilliseconds = replaySource.OffsetMs
                    }
                }
            };

            return Task.FromResult<SkillResponse>(new SkillResponse
            {
                Version = "1.0",
                Response = new ResponseBody
                {
                    ShouldEndSession = true,
                    OutputSpeech = new PlainTextOutputSpeech(ResponseStrings.Get("CancelSleepTimer", locale)),
                    Directives = new List<IDirective> { cancelDirective }
                }
            });
        }

        // JF-693: the ARM re-issue is the one AudioPlayer.Play minted outside the
        // guarded BuildAudioPlayerResponse chokepoint, so the JF-687 delivery gate
        // runs HERE, before the arm's ledger write and directive: a token-gated
        // replay URL (a speed/transcode-routed source) with an empty
        // StreamTokenSecret is dead at the route gate, so the guard THROWS and
        // RequestPipeline answers with the localized configuration Tell (static
        // replay URLs carry no plugin token and still re-issue). JF-699 item 1: the
        // refusal-response handling is gone; placement is unchanged (the arm path
        // refuses before any write, the cancel branch above already re-issued).
        Launch.EnsureStreamTokenDeliverable(replaySource.Url);

        // JF-921 review F4: the same outsider position means the content gate runs
        // here too, before the arm's ledger write and mint: a blocked current item
        // (a pre-deploy poisoned ledger entry surviving the transition) would
        // otherwise re-issue a directive the device can never play AND re-record
        // the ledger, reopening the poison window the chokepoint closed. The
        // cancel branch above keeps the JF-693 disarm-first stance and stays
        // ungated (a cancel is not a launch ask).
        if (PlaybackLaunchBuilder.IsBlockedAudioLaunch(session.FullNowPlayingItem))
        {
            var blocked = session.FullNowPlayingItem;
            throw new Exceptions.UnplayableByAudioLaunchException(itemGuid.ToString(), blocked.Name, blocked.GetType().Name, blocked.RunTimeTicks);
        }

        RecordReissueLedger();

        // Encode the sleep deadline into the token through the shared StreamTokenCodec
        // (JF-447: the format's one owner; the event handlers parse it with the same
        // codec), from the CLEAN id canonicalized above (minting from a suffixed id
        // would stack a second suffix whose deadline parse then fails).
        long deadlineTicks = (DateTimeOffset.UtcNow + duration.Value).UtcTicks;

        // JF-655 review: the arm replaces the actively-playing stream of the same
        // item, so the token mints a launch generation BEFORE the sleep suffix (the
        // shared conditional mint); the generation lets the displacement classifier
        // tell this stream from the one it replaced, and the sleep deadline still
        // parses from its own suffix.
        string token = StreamTokenCodec.MintSleepTimerToken(
            PlaybackLaunchBuilder.MintStreamToken(context, itemGuid.ToString(), _queueManager),
            deadlineTicks);

        Logger.LogDebug("SleepTimer: setting {Duration} timer, token={Token}", duration.Value, token);

        var directive = new AudioPlayerPlayDirective
        {
            PlayBehavior = PlayBehavior.ReplaceAll,
            AudioItem = new AudioItem
            {
                Stream = new AudioItemStream
                {
                    // The canonicalized GUID also feeds the stream URL: during sleep
                    // playback the raw token carries the sleep suffix, which would put a
                    // composite id into the URL path (the same re-arm defect family).
                    Url = replaySource.Url,
                    Token = token,
                    OffsetInMilliseconds = replaySource.OffsetMs
                }
            }
        };

        // JF-618 platform-truth (live 2026-09-23, log corr f560baa9): the sleep
        // deadline is enforced ONLY at track boundaries (PlaybackNearlyFinished);
        // mid-track there are NO events, and AudioPlayer.Stop exists only inside a
        // response, so a deadline inside the current track stops the music at that
        // track's END. When the runtime is known and the deadline lands mid-track,
        // say so instead of promising a mid-song stop the platform cannot deliver.
        // JF-636: the remaining-time math needs the CONTENT position; on a
        // transcode/speed stream the resolved source carries it as
        // LaunchBaseMs + OffsetMs (the raw device offset is stream-relative).
        bool stopsAtTrackEnd = false;
        long? runtimeTicks = session.FullNowPlayingItem.RunTimeTicks;
        if (runtimeTicks is > 0)
        {
            long contentPositionMs = replaySource.LaunchBaseMs + replaySource.OffsetMs;
            long remainingTicks = runtimeTicks.Value - (contentPositionMs * TimeSpan.TicksPerMillisecond);
            long remainingMs = remainingTicks / TimeSpan.TicksPerMillisecond;
            stopsAtTrackEnd = duration.Value <= TimeSpan.FromMilliseconds(remainingMs);
        }

        string confirmKey = stopsAtTrackEnd ? "SleepTimerSetTrackEnd" : "SleepTimerSetFor";

        return Task.FromResult<SkillResponse>(new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody
            {
                ShouldEndSession = true,
                OutputSpeech = new PlainTextOutputSpeech(
                    ResponseStrings.Get(confirmKey, locale, Util.ResumeMath.FormatSpokenLargestUnit(duration.Value, locale))),
                Directives = new List<IDirective> { directive }
            }
        });
    }

}
