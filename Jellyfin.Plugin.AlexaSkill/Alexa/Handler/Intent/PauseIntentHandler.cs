using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for AMAZON.PauseIntent, AMAZON.StopIntent, AMAZON.CancelIntent, and
/// the hardware pause button (PlaybackControllerRequestType.Pause).
/// All paths send AudioPlayer.Stop. Stop/cancel end the session; pause ends it
/// unless PauseKeepsSession is on (JF-482 experiment: audio still stops, but the
/// session stays open so bare follow-up commands stay in-skill, and the response
/// speaks a minimal pause word plus a reprompt, JF-488: the silent open session
/// was closed by the platform with EXCEEDED_MAX_REPROMPTS). Alexa routes
/// resume to AMAZON.ResumeIntent automatically when audio was recently stopped.
/// JF-983 (issue #48): the hardware pause TAP always gets the flag-off shape
/// (silent, session ended): Amazon's PlaybackController contract rejects
/// outputSpeech and shouldEndSession=false on that request class and discards the
/// whole response including the AudioPlayer.Stop directive, and the JF-482
/// open-session rationale is follow-up VOICE commands, meaningless for a button.
/// JF-564: during a VideoApp-family medium (video, live TV, a NativeControlsForBooks
/// audiobook) pause and CANCEL cannot be honored as a PAUSE at all (there is no
/// VideoApp.Stop and no pause directive), so instead of the silent no-op stop those
/// cells speak an honest line (session still ends, AudioPlayer.Stop still sent for
/// any displaced audio). Stop keeps the docs-mandated silent shape
/// ("responses to StopIntent must end the session"); an empty ledger (cold device)
/// keeps the music semantics unchanged.
/// JF-847/JF-868 (device evidence 2026-10-09 and 2026-10-11): the line is
/// ALWAYS a stopped-by-voice Tell for a VideoApp-family medium. The 2026-10-09
/// PLAYING observation is one device state among several; the 2026-10-11
/// sessions (corr ab55dc39, de7f892a) are the common VideoApp shape: the context
/// reports a bare STOPPED with no token while the video actively plays, yet the
/// AudioPlayer.Stop directive DOES stop it. The former state-aware branch spoke
/// "cannot pause" while the video stopped, contradicting the behavior; the
/// playerActivity is now logged for triage only. JF-870/JF-871/JF-872: the
/// Tell names the medium: the audiobook branch speaks BookStoppedByVoice,
/// seek-mode music MusicStoppedByVoice, and every other VideoApp medium
/// (video, live TV) VideoStoppedByVoice. The platform model lives in the
/// repo-root CLAUDE.md Stop/Session Routing reference.
/// </summary>
public class PauseIntentHandler : BaseHandler
{
    private readonly ILibraryManager? _libraryManager;
    private readonly DeviceQueueManager? _queueManager;
    private readonly Cast.CastDispatcher? _castDispatcher;

    /// <summary>
    /// Initializes a new instance of the <see cref="PauseIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Session manager instance.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="loggerFactory">Logger factory instance.</param>
    /// <param name="libraryManager">The library manager, to resolve the ledger item of the JF-564 medium classification. Null keeps the pre-JF-564 behavior.</param>
    /// <param name="queueManager">Optional per-device queue manager (the last-played ledger the JF-564 medium classification reads).</param>
    public PauseIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILoggerFactory loggerFactory,
        ILibraryManager? libraryManager = null,
        DeviceQueueManager? queueManager = null,
        Cast.CastDispatcher? castDispatcher = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _queueManager = queueManager;
        _castDispatcher = castDispatcher;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        PlaybackControllerRequest? playbackControllerRequest = request as PlaybackControllerRequest;
        return (intentRequest != null && ((string.Equals(intentRequest.Intent.Name, IntentNames.AmazonPause, System.StringComparison.Ordinal) ||
            string.Equals(intentRequest.Intent.Name, IntentNames.AmazonStop, System.StringComparison.Ordinal)) ||
            string.Equals(intentRequest.Intent.Name, IntentNames.AmazonCancel, System.StringComparison.Ordinal))) ||
            (playbackControllerRequest != null && playbackControllerRequest.PlaybackRequestType is PlaybackControllerRequestType.Pause);
    }

    /// <summary>
    /// Pause or stop currently playing media.
    /// All paths send AudioPlayer.Stop. During a VideoApp-family medium (JF-564)
    /// pause and cancel speak the medium's stopped line with the session ended
    /// (JF-868: always, regardless of the context's playerActivity).
    /// Otherwise stop/cancel end the session; pause ends it unless PauseKeepsSession
    /// is on (JF-482), in which case the response also speaks a minimal pause word
    /// and carries a reprompt (JF-488; the silent open session timed out on-device).
    /// Pause optionally includes a position card.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">Cancellation token for request timeout.</param>
    /// <returns>A task representing the async operation.</returns>
    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        // The session-unaware path: no dialog attributes means no continuing
        // session, so the F-A cancel guard can never fire (cancelInContinuingSession
        // is false by construction).
        return HandleAsync(request, context, user, session, sessionAttributes: null, cancellationToken);
    }

    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, Dictionary<string, object>? sessionAttributes, CancellationToken cancellationToken)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        string? intentName = intentRequest?.Intent?.Name;
        bool isStop = string.Equals(intentName, IntentNames.AmazonStop, System.StringComparison.Ordinal);
        bool isCancel = string.Equals(intentName, IntentNames.AmazonCancel, System.StringComparison.Ordinal);

        // F-A (fable's review of JF-1028, 2026-12-29): a Cancel delivered inside an
        // open session (dialog attributes present; the SessionAttributesInterceptor
        // guarantees attributes ride every open session) is the user cancelling the
        // QUESTION, not the playback: the cast memory tier must stand down for it.
        // Stop and Pause stay served in every session shape.
        bool cancelInContinuingSession = isCancel && sessionAttributes is { Count: > 0 };

        Logger.LogDebug(
            "PauseIntent: isStop={IsStop}, isCancel={IsCancel}, activity={Activity}, offset={OffsetMs}ms",
            isStop, isCancel, context.AudioPlayer?.PlayerActivity, context.AudioPlayer?.OffsetInMilliseconds);

        // JF-1012: on a cast-bound device the transport word must reach the RECEIVER,
        // not the Echo's empty AudioPlayer. The command runs per-request on the
        // device's binding; null (no binding, flag off, receiver refused) falls
        // through to the ordinary paths below byte-identically. A PlaybackController
        // TAP must answer the JF-983 silent flag-off shape (Empty), never speech.
        // The Echo-owns-playback gate (code-review A1): when the Echo itself is
        // actively playing (a book chapter, or audio left after a failed cast), the
        // ordinary paths below own the word; the cast command runs only when the
        // Echo is idle, the steady state of a cast-bound device whose play was
        // replaced by the cast confirmation. The predicate is the ONE shared
        // definition on the dispatcher (hoisted JF-1028 with the memory tier that
        // also reads it).
        if (_castDispatcher != null && context.System?.Device?.DeviceID is { } castDeviceId && !Cast.CastDispatcher.EchoOwnsPlayback(context))
        {
            Cast.CastTransportCommand castCommand = isStop || isCancel ? Cast.CastTransportCommand.Stop : Cast.CastTransportCommand.Pause;
            SkillResponse? castAnswer = await _castDispatcher.TryTransportCommandAsync(request, user.Id, castDeviceId, castCommand, context, cancelInContinuingSession).ConfigureAwait(false);
            if (castAnswer != null)
            {
                return request is PlaybackControllerRequest
                    ? ResponseBuilder.Empty()
                    : castAnswer;
            }
        }

        // Stop keeps the docs-mandated silent shape: AudioPlayer.Stop plus a session
        // end, no speech ("responses to AMAZON.StopIntent must use shouldEndSession
        // true", the Stop/Session Routing reference).
        if (isStop)
        {
            Logger.LogDebug("PauseIntent: STOP, ending session with AudioPlayer.Stop");
            return BuildPauseResponse();
        }

        // JF-564/JF-868: during a VideoApp-family medium pause/cancel cannot PAUSE
        // (no VideoApp.Stop exists), so the skill speaks the medium's stopped line
        // instead of the old silent no-op stop. The line is ALWAYS a stopped Tell,
        // superseding the JF-847 PLAYING-only rule: the 2026-10-11 device sessions
        // (corr ab55dc39, de7f892a) showed the common VideoApp shape: the context
        // reports a bare STOPPED (no token, offset 0 or stale) while the video
        // actively plays, and the AudioPlayer.Stop directive DOES stop it, so the
        // former cannot-pause line contradicted the actual behavior. The
        // playerActivity is logged above for triage only. The response keeps the
        // AudioPlayer.Stop directive (the audio-stop invariant; a displaced audio
        // stream must still be told to stop) and ends the session as a Tell: these
        // are IntentRequests, so the JF-299 event-response rules do not apply. An
        // empty ledger (Unknown) falls through to the audio paths below unchanged.
        // JF-858: the corroborated flat-gate answer - aged and evidence-free
        // degrades to Unknown, so this branch never speaks the VideoApp line over an
        // idle device (the AudioPlayer.Stop directive is identical on both paths;
        // only the line differed). The decision record lives on
        // ResolvePlayingMediumForFlatTransportGate.
        PlaybackLaunchBuilder.PlayingMedium medium = Launch.ResolvePlayingMediumForFlatTransportGate(context, session, _libraryManager, _queueManager);
        if (PlaybackLaunchBuilder.IsVideoAppMedium(medium))
        {
            // JF-870/JF-871/JF-872: the stopped line names the medium. The
            // audiobook branch speaks the book line (a stopped book is not a
            // stopped video, the 2026-10-12 device round's "fermato il video"
            // over an audiobook) and the seek-mode music branch (the JF-625
            // VideoApp launch of a song or album concat) the music line; the
            // remaining VideoApp mediums (video, live TV) keep the video line.
            string lineKey = medium switch
            {
                PlaybackLaunchBuilder.PlayingMedium.VideoAppAudiobook => "BookStoppedByVoice",
                PlaybackLaunchBuilder.PlayingMedium.VideoAppAudio => "MusicStoppedByVoice",
                _ => "VideoStoppedByVoice",
            };
            Logger.LogDebug(
                "PauseIntent: {Medium} playing, activity {Activity}, speaking {LineKey}",
                medium, context.AudioPlayer?.PlayerActivity, lineKey);
            SkillResponse stopped = BuildPauseResponse();
            stopped.Response.OutputSpeech = new PlainTextOutputSpeech(
                ResponseStrings.Get(lineKey, GetLocale(request)));
            return stopped;
        }

        // Cancel on the audio path: silent AudioPlayer.Stop plus session end (JF-299
        // covers it; the JF-482 experiment does not retest it).
        if (isCancel)
        {
            Logger.LogDebug("PauseIntent: CANCEL, ending session with AudioPlayer.Stop");
            return BuildPauseResponse();
        }

        // Pause: AudioPlayer.Stop, session handling per PauseKeepsSession (JF-482
        // experiment; default OFF since JF-989, the 2026-11-29 A/B device round
        // that closed the JF-870 reopen). The open-response rationale (minimal
        // speech shape) is owned by the BuildPauseResponse doc in BaseHandler.
        // Audio stops in both modes; the optional position card below is
        // unaffected by the flag.
        // JF-983 (issue #48): the hardware PAUSE TAP gets the flag-off shape at the
        // source. Amazon's PlaybackController contract rejects outputSpeech AND
        // shouldEndSession=false on that request class, discarding the whole
        // response including the AudioPlayer.Stop directive, so a flag-on tap did
        // nothing; the JF-482 open-session rationale (bare follow-up VOICE
        // commands) is meaningless for a button. The voice path keeps the flag
        // byte-identical. The RequestPipeline contract gate is the belt for every
        // other leg (e.g. the VideoApp-medium stopped line above).
        bool isTapCommand = BaseHandler.IsTapRequest(request);
        string locale = GetLocale(request);
        var response = BuildPauseResponse(_config.PauseKeepsSession && !isTapCommand, locale);

        bool seekEnabled = Plugin.Instance?.Configuration?.SeekEnabled == true;
        bool announcePosition = Plugin.Instance?.Configuration?.PauseAnnouncePosition == true;
        bool hasNowPlaying = session?.FullNowPlayingItem != null;

        // The position card is another banned standard property on the tap class,
        // so it is voice-only too (JF-983).
        if (!isTapCommand && seekEnabled && announcePosition && hasNowPlaying)
        {
            string positionText = ResumeMath.BuildPositionDisplay(session!, locale);
            if (!string.IsNullOrEmpty(positionText))
            {
                response.Response.Card = new StandardCard
                {
                    Title = session!.FullNowPlayingItem!.Name ?? ResponseStrings.Get("NowPlayingCardTitle", locale),
                    Content = positionText
                };
            }
        }

        return response;
    }
}
