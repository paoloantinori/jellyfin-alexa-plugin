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

public class ShuffleOnIntentHandler : BaseHandler
{
    private readonly ILibraryManager _libraryManager;
    private readonly Playback.DeviceQueueManager? _queueManager;

    public ShuffleOnIntentHandler(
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
            && (string.Equals(intentRequest.Intent.Name, IntentNames.AmazonShuffleOn, StringComparison.Ordinal)
                || string.Equals(intentRequest.Intent.Name, IntentNames.ShuffleAllOn, StringComparison.Ordinal));
    }

    /// <summary>
    /// Enable shuffle for the current device queue. Sets the authoritative
    /// per-device <see cref="Playback.DeviceQueue.PlaybackOrder"/> (the state
    /// <c>ResolveNextItemId</c> reads) AND physically reshuffles the remaining
    /// queue so sequential advancement plays a shuffled order. Also mirrors the
    /// new order into <c>session.NowPlayingQueue</c>.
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
        // composites and the physical reshuffle below would silently skip).
        bool tokenValid = StreamTokenCodec.TryGetItemId(currentToken, out currentId);

        Logger.LogDebug("ShuffleOn: entered, token={Token}, offset={OffsetMs}ms", currentToken, requestState?.OffsetInMilliseconds);

        string locale = GetLocale(request);

        // JF-890: the shared write-family medium gate; rationale on
        // TryAnswerModeWriteMediumGate.
        SkillResponse? gated = Progress.TryAnswerModeWriteMediumGate(
            context, session, _libraryManager, _queueManager, locale, "ShuffleOn",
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
            Logger.LogDebug("ShuffleOn: idle device (no token, no session item), returning the no-media tell");
            LogMiss("NoMediaPlaying", (IntentRequest)request);
            return ResponseBuilder.Tell(ResponseStrings.Get("NoMediaPlaying", locale));
        }

        // Keep Jellyfin's session PlayState in sync (shown in the dashboard UI).
        if (tokenValid)
        {
            await Progress.ReportPlaybackProgress(session, deviceId, currentId, requestState?.OffsetInMilliseconds ?? 0, PlaybackOrder.Shuffle, _queueManager, cancellationToken).ConfigureAwait(false);
        }

        // Authoritative plugin-side state: persisted per-device, read by the resolver.
        // Set even for short queues (where ShuffleRemaining is a no-op) so the flag
        // always reflects the user's intent.
        _queueManager?.SetPlaybackOrder(deviceId, "Shuffle");

        // JF-424.1: shuffle changes which item follows the current one, so any
        // pre-computed sequential next-track entry for this device is stale.
        Playback.NextTrackPrecomputeCache.Invalidate(deviceId);

        // Physically reorder the remaining queue (current item stays first) so the
        // effect does not depend on the indirect Jellyfin PlayState flag being read.
        if (_queueManager != null && tokenValid)
        {
            _queueManager.ShuffleRemaining(deviceId, currentId.ToString());
            ProgressReporter.MirrorQueueToSession(_queueManager.GetOrCreateQueue(deviceId), session);
        }

        // JF-928: ShuffleRemaining reshuffles only the live window; align the
        // stored continuation's per-batch shuffle semantics with it, or the
        // window's exhaustion appends the rest of the source in source order
        // (the JF-927 defect class via the ShuffleOn entry point). DELIBERATELY
        // unconditional like SetPlaybackOrder above: when the flag is set but the
        // physical reshuffle was skipped (unparseable token), the resolver
        // random-picks, so shuffled batches still honor the intent. Full
        // rationale, gate, and no-op shapes on TryUpdateShuffleForLiveQueue.
        QueueContinuationStore.TryUpdateShuffleForLiveQueue(session.UserId, deviceId, session, shuffle: true);

        // Spoken confirmation (review round 2026-09-22): a speech-less session end
        // reads on-device as "the command did nothing", the same defect the loop
        // family shipped with until the same evening's battery.
        return ResponseBuilder.Tell(ResponseStrings.Get("ShuffleEnabled", locale));
    }
}