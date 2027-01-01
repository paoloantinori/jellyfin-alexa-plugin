using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using User = Jellyfin.Plugin.AlexaSkill.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The tier A cast dispatcher (JF-923.5): the ONE post-pipeline seam the controller calls
/// (design section 1). Every decision is a cheap precondition read; ANY miss returns the
/// ORIGINAL response untouched, and the whole body is wrapped so any exception (budget,
/// target failure, or a dispatcher bug) also returns the original response unchanged,
/// with ONE sanctioned mutation (JF-1028 item 1): an OPEN response to a spoken-target
/// ask gains the <see cref="DialogCastTargetAttribute"/> session attribute so the room
/// survives a multi-turn confirm flow. That wrap is the fork's defect class closed at the
/// source. Logging names host and item ids only, never URLs and never SOAP bodies (they
/// carry the stream token).
/// </summary>
public sealed class CastDispatcher
{
    /// <summary>The cast's own budget in milliseconds, independent of the request token (design section 3).</summary>
    public const int CastBudgetMs = 2000;

    /// <summary>The cast is skipped when the pipeline already consumed this much of the request wall clock (design section 3).</summary>
    public const int PipelineElapsedSkipMs = 5000;

    /// <summary>The TRANSPORT command's own budget (JF-1012): 4-5 LAN round trips with
    /// no queue upload, tighter than the launch's 2s so a bound-but-unreachable receiver
    /// cannot add two full seconds to every stop/pause/resume word before the Echo answer.</summary>
    public const int TransportCommandBudgetMs = 750;

    /// <summary>
    /// The fuzzy bar for a SPOKEN cast target name (JF-1026): the auto-play-grade line
    /// of the JF-420 family (85, where 'P!nk floyd' auto-plays Pink Floyd), composed
    /// with the user's stricter personal threshold via
    /// <see cref="FuzzyMatcher.GetEffectiveThreshold"/>. Below it the ask answers the
    /// spoken not-found error: a wrong-room cast is worse than a not-found answer.
    /// </summary>
    private const int CastTargetFuzzyFloor = 85;

    /// <summary>
    /// The last-room memory's lifetime (JF-1028 item 2, the "memoria breve" bound): one
    /// hour. A bare transport word lands inside the listening session that followed the
    /// cast ask, minutes not hours later, and 1h comfortably covers even a paused
    /// session the user resumes late; the bound is deliberately far below the 10h signed
    /// stream-token TTL so a room remembered this morning can never be stopped tonight.
    /// The dispatcher's read-time local-playback fail-safe (TryTransportCommandAsync) is
    /// the second guard; the TTL only bounds HOW LONG the memory can act at all.
    /// </summary>
    public static readonly TimeSpan LastTargetMemoryTtl = TimeSpan.FromHours(1);

    /// <summary>
    /// The session attribute that carries the request-scoped spoken cast target across
    /// the dialog (JF-1028 item 1, "the room must survive the question"): written by the
    /// launch seam when a cast ask's response stays open (a multi-turn confirm flow such
    /// as the JF-420.2 artist disambiguation), read back on the dialog's later turns so
    /// the confirm turn's play re-resolves the same target. A plain string value (the
    /// DOD's no-ValueTuple rule). The override expires with the dialog: session-ending
    /// responses never carry it (the JF-387 shape the write gate mirrors), and the
    /// SessionAttributesInterceptor drops it with the session exactly like the
    /// disambig_* family it rides beside.
    /// </summary>
    public const string DialogCastTargetAttribute = "cast_target_dialog";

    /// <summary>
    /// Launch-batch cap: only this many queue items are resolved, gated, and URL-minted
    /// on the launch path (all inside the request wall clock, before the budgeted launch);
    /// the remainder of the play order and the continuation pages are resolved, gated, and
    /// minted lazily page by page in the background tail. The eager segment is bounded to
    /// cap in-memory item-cache hits plus cap HMAC mints (milliseconds), which is the
    /// documented residual against Alexa's ~8s window on top of the design's 5s skip + 2s
    /// budget arithmetic (design section 3).
    /// </summary>
    internal const int LaunchBatchCap = 50;

    private readonly IReadOnlyList<ICastTarget> _castTargets;
    private readonly ILibraryManager _libraryManager;
    private readonly DeviceQueueManager _deviceQueueManager;
    private readonly IUserManager _userManager;
    private readonly CastTargetMemory _lastSpokenTarget;
    private readonly ILogger<CastDispatcher> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CastDispatcher"/> class.
    /// </summary>
    /// <param name="castTargets">The registered cast targets (the Sonos arm, JF-923.5; the Chromecast arm, JF-1011); the one whose <see cref="ICastTarget.Matches"/> owns the binding's kind runs the launch.</param>
    /// <param name="libraryManager">The Jellyfin library manager (queue item resolution, music gate).</param>
    /// <param name="deviceQueueManager">The per-device queue owner (the play order source).</param>
    /// <param name="userManager">The Jellyfin user manager (continuation fetch user).</param>
    /// <param name="lastSpokenTarget">The last-room memory (JF-1028 item 2); the tests inject a clocked instance.</param>
    /// <param name="logger">The logger.</param>
    public CastDispatcher(
        IEnumerable<ICastTarget> castTargets,
        ILibraryManager libraryManager,
        DeviceQueueManager deviceQueueManager,
        IUserManager userManager,
        ILogger<CastDispatcher> logger,
        CastTargetMemory? lastSpokenTarget = null)
    {
        _castTargets = castTargets.ToList();
        _libraryManager = libraryManager;
        _deviceQueueManager = deviceQueueManager;
        _userManager = userManager;
        _lastSpokenTarget = lastSpokenTarget ?? new CastTargetMemory();
        _logger = logger;
    }

    /// <summary>
    /// Attempts the cast after the pipeline produced its response. Returns the ORIGINAL
    /// response unchanged unless every precondition held and the target reported
    /// <see cref="CastOutcome.Launched"/>, in which case the response speaks the cast
    /// confirmation instead of carrying the play directive (the Echo would otherwise also
    /// start playing the same queue, design sections 1+3). JF-1026: a request carrying a
    /// spoken castTarget (the it-IT 'suona X in cucina' family) resolves tier 0 against
    /// the admin CastTargets table, overriding every config tier for THIS request only;
    /// an unknown spoken name replaces the fresh play with the spoken not-found error
    /// (never a different speaker). The request-level cancellation
    /// is deliberately NOT a parameter: the cast's budget is its own CTS (design section
    /// 3), so a request-level cancel never shortens a cast in flight.
    /// </summary>
    /// <param name="request">The Alexa request (the class gate and the locale source).</param>
    /// <param name="deviceId">The requesting device id (the binding key).</param>
    /// <param name="skillResponse">The pipeline's response; unchanged on every miss and failure except the ONE sanctioned mutation: the JF-1028 dialog-target stamp, added to an OPEN (non-session-ending) response that carried a spoken castTarget slot.</param>
    /// <param name="userId">The plugin user id (the fetch user and URL mint selector).</param>
    /// <param name="pipelineElapsed">How much of the request wall clock the pipeline consumed.</param>
    /// <param name="sessionAttributes">The request's session attributes (JF-1028 item 1: the dialog-carried spoken target read); null when the caller has none.</param>
    /// <returns>The response to serialize: the original, or the cast confirmation.</returns>
    public async Task<SkillResponse> TryCastAsync(
        Request request,
        string deviceId,
        SkillResponse skillResponse,
        Guid userId,
        TimeSpan pipelineElapsed,
        IReadOnlyDictionary<string, object>? sessionAttributes = null)
    {
        // The whole body is wrapped: any exception returns the original response unchanged
        // (design section 1, the fork's defect class closed at the source).
        try
        {
            return await TryCastCoreAsync(request, deviceId, skillResponse, userId, pipelineElapsed, sessionAttributes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cast dispatcher fault: the original AudioPlayer response goes out unchanged (device {DeviceId})", deviceId);
            return skillResponse;
        }
    }

    /// <param name="request">The Alexa request (the class gate and the locale source).</param>
    /// <param name="deviceId">The requesting device id (the binding key).</param>
    /// <param name="skillResponse">The pipeline's response; unchanged on every miss and failure except the ONE sanctioned mutation: the JF-1028 dialog-target stamp, added to an OPEN (non-session-ending) response that carried a spoken castTarget slot.</param>
    /// <param name="userId">The plugin user id (the fetch user and URL mint selector).</param>
    /// <param name="pipelineElapsed">How much of the request wall clock the pipeline consumed.</param>
    /// <param name="sessionAttributes">The request's session attributes (the dialog-carried spoken target read, JF-1028 item 1).</param>
    private async Task<SkillResponse> TryCastCoreAsync(
        Request request,
        string deviceId,
        SkillResponse skillResponse,
        Guid userId,
        TimeSpan pipelineElapsed,
        IReadOnlyDictionary<string, object>? sessionAttributes)
    {
        // Class gate (design section 1): IntentRequest and LaunchRequest ONLY. The
        // allowlist subsumes BaseHandler.IsTapRequest/IsEventRequest (taps ARE events in
        // that classification, and an event response must stay the keep-alive ack: the
        // tap contract bans outputSpeech, JF-983), and also excludes the classes neither
        // predicate names (SessionEnded, SystemExceptionEncountered).
        if (request is not (IntentRequest or LaunchRequest))
        {
            return skillResponse;
        }

        // Config is read LIVE per call (design section 10): an injected snapshot goes stale
        // after a config replace (the known JF-1005 stale-read class).
        PluginConfiguration? config = Plugin.Instance?.Configuration;
        if (config == null || !config.CastEnabled)
        {
            return skillResponse;
        }

        // JF-1014: the plugin user resolves BEFORE the target (the user's named default
        // is resolution tier 2); the plugin-user null gate stays at its original
        // position below so non-castable responses do not log a user miss.
        User? pluginUser = config.GetUserById(userId);

        // JF-1026 tier 0: the request-time SPOKEN cast target (the castTarget slot
        // on the it-IT music play intents). Null on every other request shape
        // (LaunchRequest, any intent without the slot, a blank fill), and the
        // plain ask then resolves through the JF-1014 chain unchanged.
        // JF-1028 item 1: on an IntentRequest with no non-blank slot fill, the dialog
        // attribute written on an earlier turn of the same conversation (the
        // disambiguation confirm flow) re-resolves the same target. A blank slot fill
        // reads as no slot (anti-pattern #7), so it too defers to the dialog attribute:
        // the surviving ask's target, not the blank fill.
        string? spokenCastTarget = null;
        string? slotCastTarget = null;
        if (request is IntentRequest intentRequest)
        {
            slotCastTarget = SlotValueHelper.GetSlotValue(intentRequest, IntentNames.Slots.CastTarget);
            spokenCastTarget = !string.IsNullOrWhiteSpace(slotCastTarget)
                ? slotCastTarget
                : sessionAttributes != null
                    && sessionAttributes.TryGetValue(DialogCastTargetAttribute, out object? dialogTarget)
                    && dialogTarget is string dialogName
                    ? dialogName
                    : null;
        }

        // JF-1028 item 1, the write half: when THIS request carried a SPOKEN-slot target
        // and the pipeline's response stays open (a multi-turn confirm flow: the
        // play-shape gate below has not replaced anything yet), stamp the target onto the
        // response's session attributes so the confirm turn re-resolves it. The stamp
        // rides on the ORIGINAL response object: if a later gate replaces the response
        // (the cast confirmation, the spoken not-found), the stamped copy is discarded
        // with it. Session-ending responses never carry it (the JF-387 shape; fresh plays
        // end the session), so the override expires with the dialog by construction.
        // A VideoApp.Launch response is NOT stamped: the seam only casts
        // AudioPlayerPlayDirective shapes, so a VideoApp music launch (the seek-mode
        // album concat) plays locally and must not leave the room armed for a later
        // room-less play in the same dialog (review F3).
        if (!string.IsNullOrWhiteSpace(slotCastTarget)
            && skillResponse.Response != null
            && skillResponse.Response.ShouldEndSession != true
            && skillResponse.Response.Directives?.OfType<Directive.VideoAppLaunchDirective>().Any() != true)
        {
            skillResponse.SessionAttributes ??= new Dictionary<string, object>();
            skillResponse.SessionAttributes[DialogCastTargetAttribute] = slotCastTarget;
        }

        var castResolution = ResolveCastTargetOrLog(config, deviceId, pluginUser, spokenCastTarget);
        CastTargetBinding? binding = castResolution.Binding;
        ICastTarget? castTarget = castResolution.Target;
        string? unresolvedSpokenName = castResolution.UnresolvedSpokenName;

        // Round-1 scope: a fresh ReplaceAll music play at offset 0. An offset-bearing play
        // (resume/jump/skip) means the Echo path already carries a position and a cast
        // would restart from the head (design sections 1+4, R2-F2), so it is a miss.
        // Both resolution outcomes ride THROUGH this gate: the unknown spoken name
        // replaces only fresh plays, and the chain miss returns the original on
        // every other shape exactly as before.
        if (skillResponse.Response?.Directives?.OfType<AudioPlayerPlayDirective>().FirstOrDefault()
            is not { } playDirective
            || playDirective.PlayBehavior != PlayBehavior.ReplaceAll
            || playDirective.AudioItem?.Stream == null
            || playDirective.AudioItem.Stream.OffsetInMilliseconds != 0
            || !StreamTokenCodec.TryGetItemId(playDirective.AudioItem.Stream.Token, out Guid launchItemId))
        {
            return skillResponse;
        }

        // JF-1026: the unknown spoken name is TERMINAL (the JF-1014 rule: never a
        // different speaker, and the invoking Echo IS a different speaker than the
        // one the user asked for). The fresh play is REPLACED by the graceful
        // spoken error naming the configured targets; nothing plays anywhere.
        // The error rides AFTER the play-shape gate so it never replaces a
        // disambiguation prompt or a content not-found answer, and BEFORE the
        // cast machinery gates (budget, URL mint, music gate) it does not need.
        if (unresolvedSpokenName != null)
        {
            _logger.LogInformation("Cast: spoken target '{TargetName}' matches no configured cast target (device {DeviceId}), the fresh play is replaced by the spoken not-found answer", unresolvedSpokenName, deviceId);
            return BuildCastTargetNotFoundResponse(BaseHandler.GetLocalePublic(request), config, unresolvedSpokenName);
        }

        // The JF-1014 chain miss (no binding row, no default, no target owning the
        // kind): every other Echo in a cast household sits here permanently.
        // Debug: the plain ask's steady state on an unbound device.
        if (binding == null || castTarget == null)
        {
            _logger.LogDebug("Cast: device {DeviceId} has no resolved cast target (no binding row, no default, or no target owns its kind), the AudioPlayer response goes out unchanged", deviceId);
            return skillResponse;
        }

        // Hard requirement 1 (design section 3): the cast is skipped when the pipeline
        // already consumed 5s or more of the request wall clock.
        if (pipelineElapsed.TotalMilliseconds >= PipelineElapsedSkipMs)
        {
            _logger.LogInformation("Cast: skipped, the pipeline consumed {ElapsedMs} ms of the request budget (device {DeviceId})", (int)pipelineElapsed.TotalMilliseconds, deviceId);
            return skillResponse;
        }

        // The URL shape precondition: the cast mint refuses the legacy api_key fallback
        // shape (a long-lived Jellyfin credential must never enter the speaker's queue,
        // design section 6), so the proxy flag and a real token secret are required.
        // Flags-only check: no URL is minted and discarded just to read the gate.
        if (!PlaybackLaunchBuilder.CanMintCastUrl(config))
        {
            _logger.LogInformation("Cast: stream proxy or token secret unavailable, device {DeviceId} keeps the AudioPlayer response", deviceId);
            return skillResponse;
        }

        if (pluginUser == null)
        {
            _logger.LogInformation("Cast: plugin user {UserId} not found, device {DeviceId} keeps the AudioPlayer response", userId, deviceId);
            return skillResponse;
        }

        // The play order: the device queue from the launched item (the same order the Echo
        // queue carries, duplicates preserved like PlaylistTrackResolver keeps them). Only
        // the launch batch resolves eagerly; the overflow ids ride the tail.
        List<Guid> playOrder = ResolvePlayOrderIds(deviceId, launchItemId);
        List<MediaBrowser.Controller.Entities.BaseItem> firstBatchItems = ResolveItems(playOrder.Take(LaunchBatchCap));
        if (firstBatchItems.Count == 0 || !CastMusicGate.IsCastableMusic(firstBatchItems, _libraryManager))
        {
            // Non-music queues never cast (hard requirement 2, design section 4). Debug:
            // a book or video play on a bound device is a legitimate steady state.
            _logger.LogDebug("Cast: queue on device {DeviceId} is not castable music ({Count} item(s) resolved), the AudioPlayer response goes out unchanged", deviceId, firstBatchItems.Count);
            return skillResponse;
        }

        // The launch batch's URLs mint here; one null aborts the whole cast BEFORE the
        // target is touched (a half-minted cast would be worse than none).
        List<CastTrack>? firstBatch = MintTracks(firstBatchItems, config, userId);
        if (firstBatch == null)
        {
            _logger.LogInformation("Cast: stream URL unavailable, device {DeviceId} keeps the AudioPlayer response", deviceId);
            return skillResponse;
        }

        List<Guid> overflowIds = playOrder.Skip(LaunchBatchCap).ToList();
        Func<CancellationToken, Task<IReadOnlyList<CastTrack>?>>? fetchMore = BuildFetchMore(deviceId, userId, pluginUser, overflowIds);

        var castRequest = new CastRequest(binding.Host, firstBatch, fetchMore);

        // The cast's OWN budget, linked to nothing: the request-level cancel never
        // shortens the cast and the cast never eats request budget (design section 3).
        using var budgetCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(CastBudgetMs));
        CastOutcome outcome = await castTarget.TryLaunchAsync(castRequest, budgetCts.Token).ConfigureAwait(false);

        switch (outcome)
        {
            case CastOutcome.Launched:
                // JF-1028 item 2: only a SUCCESSFUL spoken-target launch writes the
                // last-room memory (a failed launch, a chain-resolution launch, and a
                // non-cast path write nothing).
                if (!string.IsNullOrWhiteSpace(spokenCastTarget))
                {
                    _lastSpokenTarget.Remember(deviceId, binding);
                }

                string speaker = string.IsNullOrWhiteSpace(binding.Label) ? binding.Host : binding.Label;
                // The interceptor logging note: the response body snapshot logged above
                // this line was taken BEFORE the cast seam and still carries the
                // AudioPlayer.Play directive, which a Launched cast REPLACES with the
                // spoken confirmation; the line states it so a triage reader does not
                // see a contradiction between the logged body and the spoken response.
                _logger.LogInformation("Cast: launched on {Host} for device {DeviceId}, item {ItemId}; the response body logged above was replaced by the spoken cast confirmation, the play directive never reached the device", binding.Host, deviceId, launchItemId.ToString("N"));
                return BuildCastConfirmation(BaseHandler.GetLocalePublic(request), speaker);
            case CastOutcome.NotApplicable:
                _logger.LogDebug("Cast: target declined the launch on {Host} (device {DeviceId}), the AudioPlayer response goes out unchanged", binding.Host, deviceId);
                return skillResponse;
            default:
                // Failed: triage gold, Information minimum (design section 14, open question 2).
                _logger.LogInformation("Cast: launch failed on {Host} (device {DeviceId}), the original AudioPlayer response goes out unchanged", binding.Host, deviceId);
                return skillResponse;
        }
    }

    /// <summary>
    /// Sends one transport command (stop/pause/resume, JF-1012) to the request's cast
    /// target, per-request. The target resolves through the ONE JF-1014 resolution
    /// (the device's binding row first, then the user's named default, then the global
    /// named default). Null when the cast does not apply (class gate, flag off, no
    /// resolution, no target, or the target could not execute): the caller falls
    /// through to the ordinary Echo answer byte-identically. On success the response
    /// is the cast answer: stop is SILENT (the StopIntent docs shape: session end,
    /// no speech) and carries no AudioPlayer directive (the Echo holds no queue on a
    /// cast-bound device; today's directive is a no-op there); pause/resume speak the
    /// speaker-naming line and end the session.
    /// </summary>
    /// <param name="request">The Alexa request (the class gate).</param>
    /// <param name="userId">The plugin user id (the per-user named-default tier of the resolution).</param>
    /// <param name="deviceId">The requesting device id (the binding key).</param>
    /// <param name="command">The transport command.</param>
    /// <param name="alexaContext">The Alexa request context (the local-playback fail-safe read of the memory tier, JF-1028 item 2); null is UNCERTAIN and the memory tier stands down.</param>
    /// <param name="cancelInContinuingSession">True when this Stop is an AMAZON.CancelIntent delivered inside an
    /// open session (dialog attributes present): the memory tier stands down for it (F-A, fable's review of
    /// JF-1028: the user cancelling a question must not stop the remembered room); the binding tier is unaffected.</param>
    /// <returns>The cast answer, or null to fall through.</returns>
    public async Task<SkillResponse?> TryTransportCommandAsync(Request request, Guid userId, string deviceId, CastTransportCommand command, Context? alexaContext = null, bool cancelInContinuingSession = false)
    {
        try
        {
            if (request is not (IntentRequest or PlaybackControllerRequest))
            {
                return null;
            }

            PluginConfiguration? config = Plugin.Instance?.Configuration;
            if (config == null || !config.CastEnabled)
            {
                return null;
            }

            // JF-1026: the transport seam carries NO spoken slot tier (the cast ask's
            // slot is launch-path data; pause/stop/resume resolve the JF-1014 chain).
            // JF-1028 item 2 lands the designed memory instead: when the chain misses
            // (no binding row, no default), the dispatcher's last-room memory of the
            // device's most recent SUCCESSFUL spoken-target launch serves the command,
            // so a bare 'pausa' after a voice cast reaches the receiver.
            var castResolution = ResolveCastTargetOrLog(config, deviceId, config.GetUserById(userId), spokenCastTarget: null);
            CastTargetBinding? binding = castResolution.Binding;
            ICastTarget? castTarget = castResolution.Target;

            // The memory tier (JF-1028 item 2), only when the chain missed: the
            // resolution core already filters blank hosts, so no Host re-check here.
            if (binding == null || castTarget == null)
            {
                // F-A (fable's review of JF-1028, 2026-12-29): the memory never
                // serves a Cancel that arrived inside an already-open session. The
                // scenario: the kitchen plays from a voice cast under an hour old,
                // the user answers 'annulla' to a disambiguation or elicit question,
                // and the memory would stop the kitchen cast when the user only
                // wanted the QUESTION gone. The caller marks the shape (an
                // AMAZON.CancelIntent delivered with dialog session attributes; the
                // SessionAttributesInterceptor guarantees attributes ride every open
                // session, so their presence is the practical continuing-session
                // signal). Stop and Pause stay served in every session shape, and a
                // one-shot Cancel with no open session keeps the JF-1012 behavior.
                if (cancelInContinuingSession && command == CastTransportCommand.Stop)
                {
                    return null;
                }

                // Fail-safe to local (return null) when the dispatcher cannot verify
                // the local device is free of content: a stale memory must never
                // cast-stop the WRONG room after the local device started its own
                // playback. EchoIsVerifiablyIdleForMemory is an IDLE allowlist, not an
                // ownership denylist: active VideoApp playback commonly reports a bare
                // STOPPED (the documented Echo Show shape) and a stalled local stream
                // reports BUFFER_UNDERRUN, and neither may serve the memory.
                if (!EchoIsVerifiablyIdleForMemory(alexaContext)
                    || !_lastSpokenTarget.TryGet(deviceId, LastTargetMemoryTtl, out CastTargetBinding remembered)
                    || (castTarget = _castTargets.FirstOrDefault(t => t.Matches(remembered))) == null)
                {
                    return null;
                }

                binding = remembered;
                _logger.LogInformation("Cast: {Command} resolved from the last-room memory (device {DeviceId}, host {Host})", command, deviceId, binding.Host);
            }

            using var budgetCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(TransportCommandBudgetMs));
            if (!await castTarget.TryTransportCommandAsync(binding.Host, command, budgetCts.Token).ConfigureAwait(false))
            {
                return null;
            }

            _logger.LogInformation("Cast: {Command} executed on {Host} for device {DeviceId}", command, binding.Host, deviceId);
            if (command == CastTransportCommand.Stop)
            {
                // The docs-mandated StopIntent shape: session end, no speech, and no
                // directive (the Echo has no queue to stop on a cast-bound device;
                // the CLAUDE.md never-Empty rule targets the MISSING DIRECTIVE, which
                // is deliberately omitted here and pinned by the dispatcher test).
                // Empty() is BuildResponse(null, shouldEndSession: true): the precedented
                // silent shape, without an empty-speech payload element.
                // The audio-stop invariant honored via the codebase's ONE stop builder
                // (BaseHandler.BuildPauseResponse = AudioPlayerStop directive + session
                // end, no speech): a no-op when the Echo is idle, the guarantee that the
                // Echo ALSO stops in the wrong-sink states (code-review A3).
                return Handler.BaseHandler.BuildPauseResponse();
            }

            string locale = BaseHandler.GetLocalePublic(request);
            string speaker = string.IsNullOrWhiteSpace(binding.Label) ? binding.Host : binding.Label;
            string key = command == CastTransportCommand.Pause ? "CastPausedOnSpeaker" : "CastResumedOnSpeaker";
            return ResponseBuilder.Tell(ResponseStrings.Get(key, locale, speaker));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cast transport command fault on device {DeviceId}, falling through to the Echo answer", deviceId);
            return null;
        }
    }

    /// <summary>
    /// The ONE 'the Echo itself owns playback' predicate (JF-1012 code-review A1,
    /// hoisted JF-1028): true when the requesting Echo's own AudioPlayer holds content
    /// (PLAYING, or PAUSED with a stream token). The transport handlers gate their cast
    /// call on its negation. The last-room memory tier uses the STRICTER
    /// <see cref="EchoIsVerifiablyIdleForMemory"/> allowlist instead, because for a
    /// memory hit the question is not who owns the word but whether the local device is
    /// PROVABLY free of content.
    /// </summary>
    /// <param name="alexaContext">The Alexa request context; null and unreadable activity read as NOT owning.</param>
    /// <returns>True when the Echo verifiably holds content.</returns>
    public static bool EchoOwnsPlayback(Context? alexaContext)
    {
        PlaybackState? audioPlayer = alexaContext?.AudioPlayer;
        string? activity = audioPlayer?.PlayerActivity;
        if (string.IsNullOrEmpty(activity))
        {
            return false;
        }

        if (string.Equals(activity, "PLAYING", StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(activity, "PAUSED", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(audioPlayer?.Token);
    }

    /// <summary>
    /// The last-room memory's read-time allowlist (JF-1028 item 2, review F1): true
    /// ONLY on the provably-content-free shapes. IDLE and FINISHED are the two terminal
    /// idle states; PAUSED without a stream token holds no content. Every other
    /// activity is UNCERTAIN and fails safe to local: STOPPED is the documented shape
    /// active VideoApp playback reports on an Echo Show (a bare STOPPED while the video
    /// plays, CLAUDE.md Stop/Session Routing reference), BUFFER_UNDERRUN/BUFFERING are a
    /// stalled local stream, and an unknown future value or a missing Context proves
    /// nothing. An ownership denylist (the EchoOwnsPlayback negation) would route the
    /// VideoApp and stalled-stream shapes straight into the memory tier and pause the
    /// wrong room.
    /// </summary>
    /// <param name="alexaContext">The Alexa request context; null is UNCERTAIN.</param>
    /// <returns>True only on the provably idle shapes.</returns>
    private static bool EchoIsVerifiablyIdleForMemory(Context? alexaContext)
    {
        PlaybackState? audioPlayer = alexaContext?.AudioPlayer;
        return audioPlayer?.PlayerActivity switch
        {
            "IDLE" or "FINISHED" => true,
            "PAUSED" => string.IsNullOrEmpty(audioPlayer.Token),
            _ => false,
        };
    }

    /// <summary>
    /// The ONE target-resolution call site both cast seams share (JF-1014): the config
    /// core's device-row-first order plus the single Information log for a configured
    /// default-target name that matched no named target (the core stays logger-free, so
    /// the log statement exists exactly once). JF-1026 adds tier 0: a SPOKEN cast
    /// target (the castTarget slot) resolves against the admin CastTargets table
    /// FIRST and wins over every config tier for THIS request only (the user's
    /// explicit ask beats every configured default; nothing is persisted, and the
    /// next plain ask resolves locally again). The JF-1014 invariant "a named
    /// target never overrides an explicit device row" guards a CONFIG name
    /// silently substituting a device's row; the spoken tier does not violate it
    /// because nothing is substituted silently: the user asked for this room, now.
    /// An unknown spoken name is reported through the result's UnresolvedSpokenName
    /// element for the caller's terminal handling, never substituted by the chain.
    /// </summary>
    /// <param name="config">The live plugin configuration.</param>
    /// <param name="deviceId">The requesting device id (the binding key).</param>
    /// <param name="pluginUser">The request's plugin user (the per-user named-default tier and the personal fuzzy bar); null skips both.</param>
    /// <param name="spokenCastTarget">The request-time spoken cast target name; null or blank when the ask is plain.</param>
    /// <returns>The resolved binding and matched target, plus the unresolved spoken name when tier 0 stopped there; a null binding when nothing resolves.</returns>
    private (CastTargetBinding? Binding, ICastTarget? Target, string? UnresolvedSpokenName) ResolveCastTargetOrLog(PluginConfiguration config, string deviceId, User? pluginUser, string? spokenCastTarget)
    {
        CastTargetBinding? binding;

        // JF-1026 tier 0: the spoken ask. The JF-1014 chain (device row, user
        // default, global default) runs only when the user did not name a
        // target for this request.
        if (!string.IsNullOrWhiteSpace(spokenCastTarget))
        {
            CastTargetDefinition? spoken = FindSpokenCastTarget(config, pluginUser, spokenCastTarget);
            if (spoken == null)
            {
                return (null, null, spokenCastTarget);
            }

            // The named tiers' synthesized-binding shape: host/kind/label from
            // the definition, empty DeviceId (the seams read host/kind/label only).
            binding = spoken.ToBinding();
        }
        else
        {
            CastTargetResolution resolution = config.ResolveCastTarget(deviceId, pluginUser);
            if (resolution.UnresolvedName is { } badName)
            {
                _logger.LogInformation("Cast: default target name '{TargetName}' matches no configured cast target (device {DeviceId}), skipping the cast", badName, deviceId);
            }

            binding = resolution.Binding;
        }

        // The matched target rides the resolution so BOTH seams hold literally ONE
        // resolution site (the /simplify dedup: the FirstOrDefault-on-Matches copy
        // that lived in each seam is gone; the JF-1026 tier keeps the ONE tail by
        // normalizing both branches to a binding first).
        return binding == null
            ? (null, null, null)
            : (binding, _castTargets.FirstOrDefault(t => t.Matches(binding)), null);
    }

    /// <summary>
    /// Resolves the SPOKEN cast target name against the admin CastTargets table
    /// (JF-1026): the JF-1014 reference-key compare first
    /// (<see cref="PluginConfiguration.FindCastTargetByName"/>, the same compare the
    /// config default tiers use, so a spoken ask and a configured default can never
    /// disagree about what a name means), then the fuzzy recall layer for ASR/accent
    /// drift at the auto-play-grade bar (<see cref="CastTargetFuzzyFloor"/>).
    /// JF-1027 phase 5: the cast picker's tap leg resolves the tapped row's name
    /// through this SAME seam (internal since then), so a spoken ask and a tap can
    /// never disagree about what a room name means either.
    /// </summary>
    /// <param name="config">The live plugin configuration.</param>
    /// <param name="pluginUser">The request's plugin user; a stricter personal fuzzy threshold raises the bar.</param>
    /// <param name="spokenName">The trimmed spoken name from the castTarget slot.</param>
    /// <returns>The matching definition, or null when no configured target owns the name.</returns>
    internal static CastTargetDefinition? FindSpokenCastTarget(PluginConfiguration config, User? pluginUser, string spokenName)
    {
        CastTargetDefinition? exact = PluginConfiguration.FindCastTargetByName(config.CastTargets, spokenName);
        if (exact != null)
        {
            return exact;
        }

        // The fuzzy recall layer through its ONE find-then-gate helper (FindBestMatch
        // wraps FindBestMatchWithScore plus exactly this threshold compare), the
        // judgment bar composed with the user's stricter personal threshold. The
        // candidates carry the EXACT tier's blank-host guard
        // (FindCastTargetByName never matches an unusable row; a hand-edited
        // config row with a name and no host must not fuzzy-win either, or the
        // synthesized binding would launch against an empty host).
        return FuzzyMatcher.FindBestMatch(
            spokenName,
            config.CastTargets.Where(t => !string.IsNullOrWhiteSpace(t.Host)),
            t => t.Name,
            FuzzyMatcher.GetEffectiveThreshold(pluginUser, CastTargetFuzzyFloor));
    }

    /// <summary>
    /// The cast picker's row projection (JF-1027 phase 5): the USABLE target
    /// names in configuration order. The picker lists only rows a tap could
    /// actually launch, so the filter mirrors the resolution seam's own guards
    /// (a non-blank Name to show and a non-blank Host to launch at; the fuzzy
    /// tier's blank-host guard, and FindCastTargetByName's unusable-row skip),
    /// and DEDUPES by the case-insensitive name the exact tier compares on:
    /// two admin rows sharing a name resolve to the SAME room through the
    /// spoken-target seam, so the picker must not render a second row whose
    /// tap would silently launch the first row's host. Deliberately NOT shared
    /// with <see cref="BuildCastTargetNotFoundResponse"/>, which speaks every
    /// NAMED row (an unlaunchable row the user asked for by name still belongs
    /// in the re-ask list, its own unchanged behavior).
    /// </summary>
    /// <param name="config">The live plugin configuration.</param>
    /// <returns>The trimmed, deduplicated names of the launchable configured targets, in order.</returns>
    internal static List<string> UsableCastTargetNames(PluginConfiguration config)
        => config.CastTargets
            .Where(t => !string.IsNullOrWhiteSpace(t.Name) && !string.IsNullOrWhiteSpace(t.Host))
            .Select(t => t.Name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The graceful spoken error for an unknown spoken cast target (JF-1026, the
    /// JF-1014 terminal rule): names the configured targets so the asker can re-ask,
    /// and answers the dedicated no-targets line when the admin table is empty (the
    /// live state until the named-target config add rides the deploy wave). A fresh
    /// Tell: session-ending, no play directive (the local Echo must not start the
    /// queue the user asked to hear elsewhere), no session attributes (the JF-387
    /// terminal shape). Internal since JF-1027 phase 5: the cast picker's tap leg
    /// answers the SAME line when a tapped row's name no longer resolves (the admin
    /// table changed between render and tap), so both consumers share one definition
    /// of the terminal answer.
    /// </summary>
    /// <param name="locale">The request locale (the string source).</param>
    /// <param name="config">The live plugin configuration (the target names to speak).</param>
    /// <param name="spokenName">The unmatched spoken name.</param>
    /// <returns>The spoken not-found response.</returns>
    internal static SkillResponse BuildCastTargetNotFoundResponse(string locale, PluginConfiguration config, string spokenName)
    {
        List<string> names = config.CastTargets
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => t.Name.Trim())
            .ToList();
        if (names.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("CastNoTargetsConfigured", locale));
        }

        return ResponseBuilder.Tell(ResponseStrings.Get("CastTargetNotFound", locale, spokenName, string.Join(", ", names)));
    }

    /// <summary>
    /// Rebuilds the response as the cast confirmation: the play directives are dropped
    /// (the Echo must not also start the same queue) and the codebase's session-ending
    /// Tell idiom (ResponseBuilder.Tell, BaseHandler's confirmation shape) names the
    /// speaker. A fresh Tell response carries no session attributes and Version "1.0",
    /// which is JF-387's terminal shape exactly (every pipeline response is "1.0", so
    /// the old hand-built copy of the original's Version was inert).
    /// </summary>
    private static SkillResponse BuildCastConfirmation(string locale, string speaker)
        => ResponseBuilder.Tell(ResponseStrings.Get("CastLaunchedOnSpeaker", locale, speaker));

    /// <summary>
    /// The play-order ids from the device queue, starting at the launched item and
    /// following the queue (the fork's PlayOrder semantics), or the single launched item
    /// when the queue is empty or does not contain it. Duplicates are PRESERVED
    /// (PlaylistTrackResolver's convention: a repeated track plays twice), and queue rows
    /// that parse to no item id are skipped.
    /// </summary>
    private List<Guid> ResolvePlayOrderIds(string deviceId, Guid launchItemId)
    {
        DeviceQueue? queue = _deviceQueueManager.GetQueue(deviceId);
        if (queue == null || queue.ItemIds.Count == 0)
        {
            return new List<Guid> { launchItemId };
        }

        // The launch id is the loop invariant: compare each row's PARSED token against
        // the Guid directly instead of NamesItem, which would re-parse the invariant's
        // string form on every scanned row (identical semantics: the launch id always
        // parses, so NamesItem's second leg was constant-true).
        int startIndex = queue.ItemIds.FindIndex(id => StreamTokenCodec.TryGetItemId(id, out Guid rowItemId) && rowItemId == launchItemId);
        if (startIndex < 0)
        {
            return new List<Guid> { launchItemId };
        }

        var ordered = new List<Guid>(queue.ItemIds.Count - startIndex);
        for (int i = startIndex; i < queue.ItemIds.Count; i++)
        {
            if (StreamTokenCodec.TryGetItemId(queue.ItemIds[i], out Guid id))
            {
                ordered.Add(id);
            }
        }

        return ordered;
    }

    /// <summary>
    /// Resolves item ids through the library manager, skipping ids that resolve to
    /// nothing (a library remap between launch and cast must not veto the whole queue on
    /// one vanished id; the launch batch emptying out entirely is the veto).
    /// </summary>
    private List<MediaBrowser.Controller.Entities.BaseItem> ResolveItems(IEnumerable<Guid> ids)
    {
        var resolved = new List<MediaBrowser.Controller.Entities.BaseItem>();
        foreach (Guid id in ids)
        {
            if (_libraryManager.GetItemById(id) is { } item)
            {
                resolved.Add(item);
            }
        }

        return resolved;
    }

    /// <summary>
    /// Maps a Jellyfin item to a cast track (metadata + its minted URL).
    /// </summary>
    private static CastTrack ToCastTrack(MediaBrowser.Controller.Entities.BaseItem item, string url)
    {
        string? artist = null;
        string? album = null;
        if (item is MediaBrowser.Controller.Entities.Audio.Audio audio)
        {
            artist = audio.Artists?.FirstOrDefault();
            album = audio.Album;
        }

        TimeSpan? duration = item.RunTimeTicks is { } ticks && ticks > 0 ? TimeSpan.FromTicks(ticks) : null;
        return new CastTrack(item.Id, item.Name ?? string.Empty, artist, album, item.Container, duration, url);
    }

    /// <summary>
    /// Builds the continuation source for the background tail (design section 9): first
    /// the play-order items beyond the launch batch cap (resolved, gated, and minted
    /// lazily per cap-sized page), then the progressive queue's remaining pages via
    /// <see cref="QueueContinuationStore"/> and <see cref="QueueContinuationFetcher"/>.
    /// Null when the queue is complete by construction (no store entry and the play order
    /// fits the cap; the JF-927 shuffle arm leaves no store entry, so a shuffled queue
    /// never fetches). The TERMINAL signal is a null result; an EMPTY list is a skip-me
    /// page: an overflow page whose ids all resolved to nothing (a source album deleted
    /// or rescanned mid-cast) must not silently truncate the remaining queue, so the
    /// empty page is returned as keep-going and the next call falls through to the next
    /// overflow page or the continuation. Every non-empty page is music-gated
    /// page-wise: a non-music row aborts the tail (the launch batch was gated whole
    /// before launch, so what already plays is music; the staged gate is the
    /// launch-batch cap's documented cost).
    /// </summary>
    private Func<CancellationToken, Task<IReadOnlyList<CastTrack>?>>? BuildFetchMore(
        string deviceId,
        Guid userId,
        User pluginUser,
        List<Guid> overflowIds)
    {
        QueueContinuation? continuation = QueueContinuationStore.Get(userId, deviceId);
        if (overflowIds.Count == 0 && continuation == null)
        {
            return null;
        }

        int overflowCursor = 0;

        return async cancellationToken =>
        {
            if (overflowCursor < overflowIds.Count)
            {
                int take = Math.Min(LaunchBatchCap, overflowIds.Count - overflowCursor);
                List<MediaBrowser.Controller.Entities.BaseItem> items = ResolveItems(overflowIds.GetRange(overflowCursor, take));
                overflowCursor += take;
                return GateAndMintPage(items, deviceId, userId);
            }

            if (continuation == null)
            {
                return null;
            }

            IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> batch = QueueContinuationFetcher.FetchNextBatch(
                continuation, _libraryManager, _userManager, _logger, pluginUser);
            if (batch.Count == 0)
            {
                return null;
            }

            return GateAndMintPage(batch, deviceId, userId);
        };
    }

    /// <summary>
    /// One tail page: gate it page-wise (a non-music row aborts the tail; the exception
    /// lands in the target's one-warning tail handler), then mint every URL. A null mint
    /// aborts the tail the same way.
    /// </summary>
    private List<CastTrack> GateAndMintPage(IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> items, string deviceId, Guid userId)
    {
        PluginConfiguration? config = Plugin.Instance?.Configuration;
        if (config == null || !CastMusicGate.IsCastableMusic(items, _libraryManager))
        {
            throw new InvalidOperationException($"a tail page on device {deviceId} is not castable music, the tail aborts");
        }

        List<CastTrack>? tracks = MintTracks(items, config, userId);
        if (tracks == null)
        {
            throw new InvalidOperationException("cast stream URL unavailable for a tail item, the tail aborts");
        }

        return tracks;
    }

    /// <summary>
    /// Mints every item's cast URL and maps the batch to tracks, in play order. Null when
    /// any mint refuses (proxy off or an empty secret): the launch batch and the tail
    /// pages both abort on a null mint, a half-minted batch is never sent, so the two
    /// call sites keep only their differing null handling (log-and-return the original
    /// response vs throw).
    /// </summary>
    private static List<CastTrack>? MintTracks(IReadOnlyList<MediaBrowser.Controller.Entities.BaseItem> items, PluginConfiguration config, Guid userId)
    {
        var tracks = new List<CastTrack>(items.Count);
        foreach (MediaBrowser.Controller.Entities.BaseItem item in items)
        {
            string? url = PlaybackLaunchBuilder.BuildCastStreamUrl(config, item.Id.ToString(), userId);
            if (url == null)
            {
                return null;
            }

            tracks.Add(ToCastTrack(item, url));
        }

        return tracks;
    }
}
