using System;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

public class ShuffleOffIntentHandler : BaseHandler
{
    private readonly ILibraryManager _libraryManager;
    private readonly Playback.DeviceQueueManager? _queueManager;

    public ShuffleOffIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        ILoggerFactory loggerFactory,
        Playback.DeviceQueueManager? queueManager = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _queueManager = queueManager;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null
            && (string.Equals(intentRequest.Intent.Name, IntentNames.AmazonShuffleOff, StringComparison.Ordinal)
                || string.Equals(intentRequest.Intent.Name, IntentNames.ShuffleAllOff, StringComparison.Ordinal));
    }

    /// <summary>
    /// Disable shuffle for the current device queue. Clears the authoritative
    /// per-device <see cref="Playback.DeviceQueue.PlaybackOrder"/>, restores the
    /// original (pre-shuffle) queue order captured by
    /// <see cref="Playback.DeviceQueueManager.ShuffleRemaining"/>, and mirrors it
    /// into <c>session.NowPlayingQueue</c>.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The spoken shuffle confirmation Tell, or the honest no-media/refusal tell when nothing is playing or a VideoApp-family medium owns the screen.</returns>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        PlaybackState? requestState = context.AudioPlayer;
        string deviceId = context.GetDeviceId();
        string? currentToken = requestState?.Token;
        Guid currentId = Guid.Empty;
        // Round-3 sweep: the shared codec, not raw Guid.TryParse, so a
        // generation- or sleep-suffixed token still resolves (the raw parse fails
        // composites and the index re-sync below would silently skip).
        bool tokenValid = StreamTokenCodec.TryGetItemId(currentToken, out currentId);

        Logger.LogDebug("ShuffleOff: entered, token={Token}, offset={OffsetMs}ms", currentToken, requestState?.OffsetInMilliseconds);

        string locale = GetLocale(request);

        // JF-890: the shared write-family medium gate; rationale on
        // TryAnswerModeWriteMediumGate.
        SkillResponse? gated = Progress.TryAnswerModeWriteMediumGate(
            context, session, _libraryManager, _queueManager, locale, "ShuffleOff",
            videoFamilyKey: "CannotShuffleContent", seekModeKey: "CannotShuffleInSeekMode");
        if (gated != null)
        {
            return gated;
        }

        // JF-892 idle guard, the ONE predicate (the loop twin ApplyRepeatModeAsync
        // and the favorite/media-info/playlist-edit families carry the same line):
        // with no current evidence, nothing is playing NOW, and the write below
        // would create and persist an empty device queue over nothing (JF-629).
        if (!PlaybackLaunchBuilder.HasCurrentPlaybackEvidence(context, session))
        {
            Logger.LogDebug("ShuffleOff: idle device (no token, no session item), returning the no-media tell");
            LogMiss("NoMediaPlaying", (IntentRequest)request);
            return ResponseBuilder.Tell(ResponseStrings.Get("NoMediaPlaying", locale));
        }

        // Keep Jellyfin's session PlayState in sync (shown in the dashboard UI).
        if (tokenValid)
        {
            await Progress.ReportPlaybackProgress(session, deviceId, currentId, requestState?.OffsetInMilliseconds ?? 0, PlaybackOrder.Default, _queueManager, cancellationToken).ConfigureAwait(false);
        }

        // Authoritative plugin-side state: clear flag and restore original order.
        _queueManager?.SetPlaybackOrder(deviceId, "Default");
        if (_queueManager != null)
        {
            _queueManager.RestoreOrder(deviceId);

            // JF-424.1: restoring the original order changes which item follows the
            // current one, so an entry pre-computed under the shuffle order is stale.
            Playback.NextTrackPrecomputeCache.Invalidate(deviceId);
            if (tokenValid)
            {
                // RestoreOrder reverts ItemIds to the original sequence, which can
                // move the currently-playing item to a different index. Re-sync
                // CurrentIndex so persisted state (and PlaybackStoppedEventHandler's
                // displacement heuristic) still matches what's actually playing.
                _queueManager.MoveTo(deviceId, currentId.ToString());
            }

            ProgressReporter.MirrorQueueToSession(_queueManager.GetOrCreateQueue(deviceId), session);
        }

        // JF-928: the ShuffleOn twin: restore ORDERED continuation batches
        // (an artist-minted or mid-playback-shuffled entry must not keep
        // shuffling appended batches against the explicit off). RestoreOrder
        // above keeps restoring the pre-shuffle queue order untouched. Full
        // rationale, gate, and no-op shapes on TryUpdateShuffleForLiveQueue.
        QueueContinuationStore.TryUpdateShuffleForLiveQueue(session.UserId, deviceId, session, shuffle: false);

        // Spoken confirmation (review round 2026-09-22): same class as the loop
        // family's speech-less session end that read as "nothing happened".
        return ResponseBuilder.Tell(ResponseStrings.Get("ShuffleDisabled", locale));
    }
}