using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cache;
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;
using AlexaSession = Alexa.NET.Request.Session;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Base handler class to handle skill requests.
/// </summary>
/// <remarks>
/// Handlers are registered as DI singletons (Registrator registers each handler type as
/// BaseHandler), so they MUST be stateless: no per-request mutable instance fields, or
/// concurrent Alexa requests will race on them. Injected dependencies should be readonly.
/// Per-request state belongs in the session/request parameters, not handler fields.
/// </remarks>
public abstract class BaseHandler
{
    /// <summary>
    /// Fast-fail budget in milliseconds for the request-path session lookup (JF-477).
    /// The lookup previously ran with the full <see cref="RetryHelper.AlexaRequestTimeoutMs"/> budget;
    /// during a transient auth-DB hiccup it hung the whole 6s before the handler's first
    /// line could run, and the ~8s Alexa window expired with zero log output (live
    /// incident 2026-09-03 corr=40edec8a). A session lookup that cannot answer in 2s
    /// cannot serve the request anyway: against the 6s controller cancellation and the
    /// 8s device window, 2s still leaves room for the handler's actual work while capping
    /// the worst case at a coherent not-found response instead of a silent timeout.
    /// The lookup result is cached in <see cref="SessionReferenceCache"/>, so this
    /// budget is only paid on a cache miss. The budget bounds the WHOLE call because
    /// ResolveSessionAsync dispatches the delegate via Task.Run (the callee's
    /// synchronous prefix contains a blocking EF read that observes no token).
    /// </summary>
    private const int SessionLookupTimeoutMs = 2000;

    /// <summary>
    /// JF-465: the ONE Layer-1 warming-gate preamble (JF-419 family). While the index
    /// is present but still loading, this refuses the request at entry (throws
    /// <see cref="Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions.SkillWarmingUpException"/>,
    /// translated once by the request pipeline into the session-ending SkillWarmingUp
    /// Tell) instead of letting the handler fall to the cold database path that can
    /// exceed Alexa's ~8-second response window (live incident 2026-08-31 07:59).
    /// Call at handler entry, BEFORE the "searching" progressive response (no
    /// announcement-then-refusal) and AFTER any cancel-word escape hatch (an open
    /// Dialog flow must still cancel during warming). A null or disabled index
    /// degrades (no gate). Layer 2 (the ArtistSearch choke point) still covers every
    /// unguarded caller. The gated-handler roster is asserted by WarmingGateCoverageTests:
    /// gating a new handler requires adding it there.
    /// </summary>
    /// <param name="artistIndex">The artist index the handler's request path uses.</param>
    protected static void GuardIndexReady(IArtistIndex? artistIndex) => IndexWarmingGate.EnsureReady(artistIndex);

    /// <summary>
    /// The song n-gram overload of <see cref="GuardIndexReady(IArtistIndex)"/>: the
    /// per-path gate for handlers whose fast resource IS the song n-gram index.
    /// </summary>
    /// <param name="songIndex">The song n-gram index the handler's request path uses.</param>
    protected static void GuardIndexReady(ISongNgramIndex? songIndex) => IndexWarmingGate.EnsureReady(songIndex);

    private protected readonly PluginConfiguration _config;

    /// <summary>
    /// The playback-launch collaborator (JF-315 batch 4 + the batch-5 VideoApp launch
    /// family + the batch-9 announce speech pair): stream/image URL building,
    /// AudioLaunchSource resolution, the
    /// AudioPlayer.Play / VideoApp-for-audio response chokepoints, and the VideoApp
    /// launch family (launch builders, medium classification, progressive announce,
    /// the resume-aware video-launch announce speech),
    /// extracted from this class. COMPOSITION, not per-handler
    /// injection: each handler constructs its own instance here so the 61 handler
    /// ctors stay untouched; consume it via this inherited get-only property (AC#6's
    /// readonly-field consumption). The collaborator is stateless (config + logger +
    /// the progressive-send delegate), so the singleton-handler constraint this class
    /// documents is preserved.
    /// </summary>
    protected internal PlaybackLaunchBuilder Launch { get; }

    /// <summary>
    /// The search collaborator (JF-315 batch 6, census cluster E): the library-search
    /// and fuzzy-RECALL machinery (SafeGetItemsResult, SearchWithAsrFallbackAsync,
    /// FuzzyMatch/FuzzyMatchPhonetic, GetArtistSongsAsync,
    /// SearchItemsFuzzyAsync, GetSearchResponseMode), extracted from this class.
    /// (CachedSearchAsync moved with the batch and was later DELETED there,
    /// JF-315 batch 11's 6b decision: zero production callers.)
    /// COMPOSITION, not per-handler injection (the PlaybackLaunchBuilder precedent):
    /// each handler constructs its own instance here so the 61 handler ctors stay
    /// untouched; consume it via this inherited get-only property. Stateless (config +
    /// logger + the passed request budget). The auto-play decision block
    /// (<see cref="HandleFuzzyMiss"/>) deliberately STAYED here; rationale lives in
    /// the SearchService class doc.
    /// </summary>
    protected internal SearchService Search { get; }

    /// <summary>
    /// The cross-media-fallback collaborator (JF-315 batch 7, census cluster F): the
    /// shared entity-fallback gates (TryEntityFallbackAsync with the JF-363 band and
    /// the JF-382 downgrade, TrySongFallback, PassesArtistMatchAcceptance, the
    /// word-count guard, FindBestNonEmbeddedMatch) and the play-shape sinks they
    /// resolve through (BuildArtistSongsResponseAsync, BuildSingleSongResponse,
    /// ApplyAnnouncement), extracted from this class. COMPOSITION, not per-handler
    /// injection (the SearchService precedent): each handler constructs its own
    /// instance here so the 61 handler ctors stay untouched; consume it via this
    /// inherited get-only property. Stateless (config + logger + the Launch
    /// collaborator + the passed request budget). Lives in the Handler namespace
    /// (not Util) because its offer ask is wired into DisambiguationHelper;
    /// rationale in the CrossMediaFallback class doc.
    /// </summary>
    protected internal CrossMediaFallback CrossMedia { get; }

    /// <summary>
    /// The album/playlist-play collaborator (JF-315 batch 8, census cluster G): the
    /// ONE album query shape (BuildAlbumQuery), the JF-469 calling-word strip, the
    /// JF-345 song-to-album cascade (TryAlbumFallbackAsync), the ONE album play flow
    /// (BuildAlbumPlayResponseAsync), and the shared playlist play flow
    /// (BuildPlaylistPlayResponseAsync), extracted from this class. COMPOSITION, not
    /// per-handler injection (the SearchService precedent): each handler constructs
    /// its own instance here so the 61 handler ctors stay untouched; consume it via
    /// this inherited get-only property. Stateless (config + logger + the
    /// Launch/Search/CrossMedia collaborators + the passed request budget + the
    /// fuzzy-miss delegate; see the AlbumPlayService class doc for the JF-408
    /// stay that delegate preserves). Lives in the Handler namespace (the
    /// CrossMediaFallback precedent: like that collaborator's offer ask, this
    /// family's playlist flow resolves disambiguation through
    /// DisambiguationHelper, which lives in the same namespace).
    /// </summary>
    protected internal AlbumPlayService AlbumPlay { get; }

    /// <summary>
    /// The playback-progress reporting collaborator (JF-315 batch 10, census cluster
    /// H): the JF-522 position-composition pair
    /// (ComposeItemAbsolutePosition/ComposeEventPositionTicks with the fail-open
    /// runtime guard), the SessionManager progress writers (ReportPlaybackProgress,
    /// ApplyRepeatModeAsync, ReportStopOrderedAsync), GetPostPlayBehavior, and the
    /// static MirrorQueueToSession, extracted from this class. COMPOSITION, not
    /// per-handler injection (the PlaybackLaunchBuilder precedent): each handler
    /// constructs its own instance here so the 61 handler ctors stay untouched;
    /// consume it via this inherited get-only property. The real dependencies are
    /// ctor-passed (this handler's SessionManager, config, logger, and the Launch
    /// collaborator); stateless beyond those, so the singleton-handler constraint
    /// is preserved.
    /// </summary>
    protected internal ProgressReporter Progress { get; }

    /// <summary>
    /// The radio-track source collaborator (JF-315 batch 10, census cluster H):
    /// the item-seeded and genre-seeded similar-track queries
    /// (FindRadioTracksAsync/FindRadioTracksByGenreAsync) the radio queues are
    /// built from, extracted from this class. COMPOSITION, not per-handler
    /// injection (the PlaybackLaunchBuilder precedent); stateless (logger + the
    /// composition-passed request budget). The Fisher-Yates Shuffle family the
    /// radio queues consume moved to the static <see cref="Util.Shuffler"/> the
    /// same batch.
    /// </summary>
    protected internal RadioTrackSource Radio { get; }

    /// <summary>
    /// The TV next-up collaborator (JF-315 batch 11, census cluster K's TV trio):
    /// the shared series-by-name resolution, the Jellyfin NextUp query core, and
    /// the next-up episode launch (JF-324 latest-episode fallback + resume-aware
    /// announce), extracted from this class. Consumed by the two TV-episode
    /// handlers (PlayEpisode, PlayNextEpisode). COMPOSITION, not per-handler
    /// injection (the PlaybackLaunchBuilder precedent): each handler constructs
    /// its own instance here so the handler ctors stay untouched; consume it
    /// via this inherited get-only property. Stateless (logger + the
    /// Search/Launch collaborators + the composition-passed request budget).
    /// Lives in the Handler namespace (the ProgressReporter precedent: the series
    /// resolution gates through <see cref="FilterByContentAccess"/>, in-namespace).
    /// </summary>
    protected internal TvNextUpService TvNextUp { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="BaseHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">The session manager instance.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="loggerFactory">The logger factory instance.</param>
    protected BaseHandler(ISessionManager sessionManager, PluginConfiguration config, ILoggerFactory loggerFactory)
    {
        SessionManager = sessionManager;
        _config = config;
        Logger = loggerFactory.CreateLogger<BaseHandler>();
        Search = new SearchService(config, Logger, RetryHelper.AlexaRequestTimeoutMs);
        // The method group preserves virtual dispatch to the SendProgressiveResponse
        // overrides (the JF-501 test seam); mechanism documented at the builder's ctor.
        Launch = new PlaybackLaunchBuilder(config, Logger, SendProgressiveResponse);
        CrossMedia = new CrossMediaFallback(config, Logger, Launch, RetryHelper.AlexaRequestTimeoutMs);
        // The lambda closes the generic fuzzy-miss decision block over BaseItem, the
        // one shape the playlist flow calls (the SendProgressiveResponse delegate-seam
        // precedent; the JF-408 decision block itself STAYS here, see AlbumPlayService).
        // JF-776: the seam carries the JF-755 speechSelector so the playlist flow can
        // score through the romaji reading while speech keeps the display name.
        AlbumPlay = new AlbumPlayService(
            config, Logger, Launch, Search, CrossMedia, RetryHelper.AlexaRequestTimeoutMs,
            (query, candidates, selector, matchExtractor, mediaType, locale, autoPlayFunc, user, speechSelector)
                => HandleFuzzyMiss(query, candidates, selector, matchExtractor, mediaType, locale, autoPlayFunc, user: user, speechSelector: speechSelector));
        // Progress takes this handler's SessionManager (the progress writers report
        // through it) and the already-built Launch (launch-base reads).
        Progress = new ProgressReporter(sessionManager, config, Logger, Launch);
        Radio = new RadioTrackSource(Logger, RetryHelper.AlexaRequestTimeoutMs);
        TvNextUp = new TvNextUpService(Logger, Search, Launch, RetryHelper.AlexaRequestTimeoutMs);
    }

    /// <summary>
    /// Gets or sets the session manager instance.
    /// </summary>
    protected ISessionManager SessionManager { get; set; }

    /// <summary>
    /// Gets or sets logger instance.
    /// </summary>
    protected ILogger Logger { get; set; }

    /// <summary>
    /// Handle a skill request by calling the class HandleAsync method and return a skill response.
    /// </summary>
    /// <param name="request">The skill request to handle.</param>
    /// <param name="context">The lambda context.</param>
    /// <param name="cancellationToken">Cancellation token for request timeout.</param>
    /// <returns>The skill response to the request.</returns>
    public Task<SkillResponse> HandleRequestAsync(Request request, Context context, CancellationToken cancellationToken = default)
    {
        return HandleRequestAsync(request, context, (AlexaSession?)null, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Handle a skill request with Alexa session attributes for disambiguation state.
    /// </summary>
    /// <param name="request">The skill request to handle.</param>
    /// <param name="context">The lambda context.</param>
    /// <param name="alexaSession">The Alexa session containing session attributes.</param>
    /// <param name="cancellationToken">Cancellation token for request timeout.</param>
    /// <param name="resolvedUser">The already-resolved plugin user for INTERNAL
    /// callers that fabricate the request themselves (the simulator; JF-950
    /// item 1 review): used as-is instead of the person-id and access-token
    /// arms, so an internal caller never authenticates through the revocable
    /// token surface. Null on Amazon-origin requests, which always resolve
    /// from the request's own context.</param>
    /// <returns>The skill response to the request.</returns>
    public async Task<SkillResponse> HandleRequestAsync(Request request, Context context, AlexaSession? alexaSession, Entities.User? resolvedUser = null, CancellationToken cancellationToken = default)
    {
        // JF-918 (upstream issue #43): canonicalize the split-device identity BEFORE
        // any per-device state is resolved (the session lookup below, the JF-327
        // device library binding, every handler's context.GetDeviceId() read). On
        // hardware whose voice endpoint and playback endpoint are different Alexa
        // deviceIds (Sonos Era with Alexa built-in), AudioPlayer events arrive from
        // the playback endpoint while the queue/session live under the voice
        // endpoint that launched the stream; reassigning the context's device id to
        // the launch device makes every downstream consumer agree on one identity.
        // The gate lives in DeviceQueueManager.ResolveDeviceAlias; a null manager
        // (test host without the plugin startup) leaves the request untouched.
        CanonicalizeSplitDeviceIdentity(request, context);

        // Voice-based identification takes priority over account linking so multi-user
        // households get the right library automatically when speaker recognition is active.
        // An INTERNAL caller that fabricated the request (the simulator, JF-950
        // item 1 review) threads its already-resolved user instead: the token
        // surface is a revocable credential and must not become the simulator's
        // authentication path.
        Entities.User? user = resolvedUser;
        if (user == null)
        {
            string? personId = context.System?.Person?.PersonId;
            user = !string.IsNullOrEmpty(personId)
                ? _config.GetUserByPersonId(personId)
                : null;
        }

        // Account linking via access token serves as the fallback for devices without speaker recognition.
        // JF-950 item 1: the token resolves through the linking-token store, the
        // same resolution the request controller's gate applies (random
        // revocable tokens matched by hash; the legacy bare-GUID shape only
        // while the user has never minted one). The funnel and the gate must
        // not disagree on what a valid access token is.
        if (user == null)
        {
            Util.LinkingTokenStore.TryResolve(_config, context.System!.User!.AccessToken, out Entities.User? tokenUser);
            user = tokenUser;
        }

        if (user == null)
        {
            Logger.LogError("User not found for access token or person ID");

            return BuildUserNotFoundResponse(request);
        }

        // JF-327 per-device default library binding, at the ONE funnel every request
        // flows through (handlers and the simulator both land here). Applying it at
        // the controller was dead wiring: the pipeline dispatches without the user
        // and this method re-resolves it from the untouched configuration. A
        // recognized voice profile (which may have resolved the user just above)
        // makes the resolver skip the binding: the person outranks the room.
        user = Util.DeviceLibraryBindingResolver.Apply(context, user, _config, Logger)
            ?? user; // null-in/null-out only; a non-null user never comes back null

        // JF-477: the session lookup runs on EVERY request of every dialog turn, and
        // Jellyfin's implementation queries the device/auth database per call. Serve it
        // from the live-reference cache when fresh; only a miss pays the lookup below.
        // TryGet also refuses entries whose shared per-device session was re-stamped by
        // another household profile since they were stored (expected-UserId check), so a
        // served hit is always attributed to the right Jellyfin user.
        string deviceId = context.System!.Device!.DeviceID;
        SessionInfo? session;
        if (SessionReferenceCache.TryGet(user.JellyfinToken, deviceId, out SessionInfo? cachedSession))
        {
            Logger.LogDebug("Session cache hit for device {DeviceId} (JF-477)", deviceId);
            session = cachedSession;
        }
        else
        {
            session = await ResolveSessionAsync(user.JellyfinToken, deviceId, cancellationToken).ConfigureAwait(false);
        }

        string serverUrl = _config.ServerAddress;

        if (session == null)
        {
            session = await SelfHealSessionAsync(user, deviceId, cancellationToken).ConfigureAwait(false);
        }

        if (session == null)
        {
            Logger.LogError("Session not found for user {UserId}", user.Id);
            return BuildSessionMissResponse(request, user, deviceId);
        }

        try
        {
            SkillResponse response = await HandleAsync(request, context, user, session, alexaSession?.Attributes, cancellationToken).ConfigureAwait(false);
            Plugin.Instance?.CircuitBreaker.RecordSuccess(serverUrl);
            return response;
        }
        catch (Exception ex) when (RetryHelper.IsTransient(ex, cancellationToken))
        {
            Plugin.Instance?.CircuitBreaker.RecordFailure(serverUrl, Logger);
            throw;
        }
    }

    /// <summary>
    /// JF-918 (upstream issue #43): canonicalizes the request's device id when the
    /// request comes from a device whose identity the household splits (a playback
    /// endpoint reporting AudioPlayer events for a stream the voice endpoint's
    /// directive launched; the Sonos Era shape). CONTROL-SHAPED requests only:
    /// AudioPlayer events (which carry their own authoritative token) and
    /// PlaybackController tap commands (whose context playback state names the
    /// stream they control). Intents are deliberately NOT canonicalized (code-review
    /// JF-918 finding 1): a play intent CREATES per-device state, an intent's
    /// context token is the lagging echo of whatever the group is playing, and the
    /// split itself never needs intent aliasing (the voice endpoint is the queue
    /// owner there). When the alias fires, the context's
    /// <c>System.Device.DeviceID</c> is REASSIGNED in place so every downstream
    /// per-device read (this funnel's session lookup, the JF-327 binding, all
    /// <see cref="Util.AlexaContextExtensions.GetDeviceId"/> and direct DeviceID
    /// consumers in the handlers) resolves the launch device's state; the physical
    /// sender survives in the controller's pre-funnel [diag] line and this method's
    /// own log line. No-op when the gate refuses (same device, unknown token, or a
    /// requester holding any per-device state of its own), which is every
    /// single-device Echo and every real second device in a household.
    /// </summary>
    /// <param name="request">The skill request (AudioPlayer events carry their own token).</param>
    /// <param name="context">The request context whose device id may be canonicalized.</param>
    private void CanonicalizeSplitDeviceIdentity(Request request, Context context)
    {
        // Control-shaped traffic only: events and tap commands, never intents.
        if (request is not (AudioPlayerRequest or PlaybackControllerRequest))
        {
            return;
        }

        DeviceQueueManager? queueManager = Plugin.Instance?.DeviceQueueManager;
        string rawDeviceId = context.GetDeviceId();
        if (queueManager == null || string.IsNullOrEmpty(rawDeviceId))
        {
            return;
        }

        string? streamToken = request is AudioPlayerRequest audioEvent ? audioEvent.Token : context.AudioPlayer?.Token;
        string canonicalDeviceId = queueManager.ResolveDeviceAlias(rawDeviceId, streamToken);
        if (string.Equals(canonicalDeviceId, rawDeviceId, StringComparison.Ordinal))
        {
            return;
        }

        Logger.LogInformation(
            "Split-device identity canonicalized: request device {EventDevice} reports the stream launched by {LaunchDevice}; all per-device state for this request resolves under the launch device (JF-918, issue #43)",
            rawDeviceId, canonicalDeviceId);
        context.System!.Device!.DeviceID = canonicalDeviceId;
    }

    /// <summary>
    /// Resolves the Jellyfin session on a cache miss with the JF-477 fast-fail budget:
    /// retry-with-backoff (bounded by <see cref="SessionLookupTimeoutMs"/> inside the
    /// retry helper) raced against the same budget, because the retry budget alone cannot
    /// cut a HANGING first call, which is the incident shape. On budget expiry the caller
    /// gets null and degrades to the existing session-not-found tell; the abandoned
    /// lookup keeps running and, when it eventually lands a live session, warm-fills the
    /// cache (full budget off the request path, where no user is waiting) so the retry a
    /// few seconds later is a cache hit. A successful lookup stores the live reference
    /// for the next request.
    /// </summary>
    /// <param name="token">The user's Jellyfin access token.</param>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="cancellationToken">Cancellation token for request timeout.</param>
    /// <returns>The live session, or null when the lookup missed or exceeded the budget.</returns>
    private async Task<SessionInfo?> ResolveSessionAsync(string? token, string deviceId, CancellationToken cancellationToken)
    {
        Task<SessionInfo?> lookup = StartSessionLookup(
            token, deviceId, "GetSessionByAuthToken", SessionLookupTimeoutMs, cancellationToken);

        SessionInfo? session;
        try
        {
            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budgetCts.CancelAfter(SessionLookupTimeoutMs);
            session = await lookup.WaitAsync(budgetCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The budget token fired, not the caller's: the request itself is still live,
            // so degrade coherently instead of eating the Alexa window.
            Logger.LogWarning(
                "Session lookup exceeded the {BudgetMs}ms fast-fail budget for device {DeviceId}; degrading to the not-found response (JF-477)",
                SessionLookupTimeoutMs,
                deviceId);
            WarmFillAbandonedLookupInBackground(lookup, token, deviceId);
            return null;
        }

        SessionReferenceCache.Store(token, deviceId, session);
        return session;
    }

    /// <summary>
    /// JF-588 self-heal on the session-miss path, fired ONLY in the JF-527 dead-token
    /// evidence shape (the user HAS a JellyfinToken AND the device has recorded play
    /// history, the same predicate <see cref="BuildSessionMissResponse"/> uses): it
    /// retries the session lookup ONCE under the same JF-477 fast-fail budget. A
    /// review pass proved the original re-register-via-LogSessionActivity cut inert
    /// (that primitive only touches the in-memory SessionInfo; it never writes the
    /// Devices row the lookup reads), so the value here is the RETRY: the morning
    /// miss persisted for hours until a restart, while some misses are transient
    /// and a fresh lookup a few seconds later catches them. Rationale: live incident
    /// 2026-09-18, a container auto-update left the server unable to resolve the
    /// alive, DB-verified token session for hours; the retry catches the transient
    /// class of that failure. The relink tell remains only when the retry also
    /// misses (or the evidence shape does not hold: no token, no history).
    /// </summary>
    /// <param name="user">The resolved plugin user.</param>
    /// <param name="deviceId">The Alexa device ID the request came from.</param>
    /// <param name="cancellationToken">Cancellation token for request timeout.</param>
    /// <returns>The recovered session, or null to keep today's miss degradation.</returns>
    private async Task<SessionInfo?> SelfHealSessionAsync(Entities.User user, string deviceId, CancellationToken cancellationToken)
    {
        bool hadPreviousPlay = Plugin.Instance?.DeviceQueueManager?.GetLastPlayedItemId(deviceId) != null;
        if (!user.HasJellyfinToken || !hadPreviousPlay)
        {
            return null;
        }

        // JF-588 review correction: the original cut called LogSessionActivity to
        // "re-register" the session, but that primitive only touches the in-memory
        // SessionInfo; it never writes the Devices row the lookup needs, so it could
        // not repair the incident's failure mode. What remains valuable is the RETRY:
        // the morning miss was transient-persistent until a restart, and one fresh
        // lookup a few seconds later catches the transient class.
        Logger.LogWarning(
            "Session lookup missed for user {UserId} on device {DeviceId} but the token has play history; retrying the lookup once (JF-588)",
            user.Id,
            deviceId);

        Task<SessionInfo?> lookup = StartSessionLookup(
            user.JellyfinToken, deviceId, "GetSessionByAuthToken-ReRegister", SessionLookupTimeoutMs, cancellationToken);

        SessionInfo? session;
        try
        {
            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budgetCts.CancelAfter(SessionLookupTimeoutMs);
            session = await lookup.WaitAsync(budgetCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning(
                "The JF-588 re-register retry exceeded the {BudgetMs}ms fast-fail budget for device {DeviceId}; degrading to the not-found response",
                SessionLookupTimeoutMs,
                deviceId);
            WarmFillAbandonedLookupInBackground(lookup, user.JellyfinToken, deviceId);
            return null;
        }

        if (session != null)
        {
            SessionReferenceCache.Store(user.JellyfinToken, deviceId, session);
        }

        return session;
    }

    /// <summary>
    /// Starts one session lookup with the JF-477 dispatch shape, shared by the
    /// request-path resolution and the JF-506 launch pre-warm. Task.Run dispatches
    /// the WHOLE delegate off the calling thread (JF-477 review P1):
    /// GetSessionByAuthenticationToken's synchronous prefix contains a blocking EF
    /// read (UserManager.GetUserById, verified at v10.11.11) that observes no
    /// cancellation token, so without this hop a hang there is unreachable by the
    /// WaitAsync budget, the retry budget, and the controller token alike, and the
    /// request hangs exactly as in the live incident.
    /// </summary>
    /// <param name="token">The user's Jellyfin access token.</param>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <param name="operationName">Retry/logging label.</param>
    /// <param name="timeoutMs">The retry helper's total timeout budget.</param>
    /// <param name="cancellationToken">Cancellation token (None for background lookups).</param>
    /// <returns>The in-flight lookup task.</returns>
    private Task<SessionInfo?> StartSessionLookup(
        string? token, string deviceId, string operationName, int timeoutMs, CancellationToken cancellationToken)
        => RetryHelper.ExecuteWithRetryAsync(
            () => Task.Run(() => SessionManager.GetSessionByAuthenticationToken(
                token, deviceId, Plugin.Instance!.Configuration.ServerAddress)),
            Logger,
            operationName,
            cancellationToken: cancellationToken,
            timeoutMs: timeoutMs);

    /// <summary>
    /// Awaits an abandoned (budget-expired) session lookup and, when it eventually
    /// completes, stores the result so the NEXT request is a cache hit (the warm/refill
    /// path may spend the full budget because no user is waiting on it). Self-protecting:
    /// it catches its own exceptions so the fire-and-forget task can never fault.
    /// </summary>
    /// <param name="lookup">The still-running lookup task.</param>
    /// <param name="token">The user's Jellyfin access token.</param>
    /// <param name="deviceId">The Alexa device ID.</param>
    /// <returns>A task representing the observation and warm-fill.</returns>
    private async Task WarmFillAbandonedLookupAsync(Task<SessionInfo?> lookup, string? token, string deviceId)
    {
        try
        {
            SessionInfo? late = await lookup.ConfigureAwait(false);
            if (late != null)
            {
                SessionReferenceCache.Store(token, deviceId, late);
                Logger.LogDebug("Late session lookup landed for device {DeviceId}; cache warm-filled (JF-477)", deviceId);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Abandoned session lookup faulted for device {DeviceId}", deviceId);
        }
    }

    /// <summary>
    /// CA2025 ownership boundary: the abandoned lookup task (a Task, which is
    /// IDisposable) is passed to the fire-and-forget warm-fill ONLY here, in a body
    /// with no disposal of its own. ResolveSessionAsync's budget CTS is disposed in
    /// that method on every exit path, and the analyzer cannot prove the background
    /// task's captures are disjoint from it, so the unawaited start is confined to
    /// this helper. After this call the background task alone observes the lookup.
    /// </summary>
    /// <param name="lookup">The still-running lookup task.</param>
    /// <param name="token">The user's Jellyfin access token.</param>
    /// <param name="deviceId">The Alexa device ID.</param>
    private void WarmFillAbandonedLookupInBackground(Task<SessionInfo?> lookup, string? token, string deviceId)
        => RunFireAndForget(WarmFillAbandonedLookupAsync(lookup, token, deviceId), "SessionLookupWarmFill");

    /// <summary>
    /// Determines whether this instance can handle the skill request.
    /// </summary>
    /// <param name="request">The Request type what this handler can process.</param>
    /// <returns>True if this handle can handle the given request type, false otherwise.</returns>
    public abstract bool CanHandle(Request request);

    /// <summary>
    /// Handle a skill request and return a skill response.
    /// </summary>
    /// <param name="request">The skill request to handle.</param>
    /// <param name="context">The lambda context.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">Cancellation token for request timeout.</param>
    /// <returns>The skill response to the request.</returns>
    public abstract Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken);

    /// <summary>
    /// Handle a skill request with session attributes for disambiguation state.
    /// By default delegates to the session-unaware overload. Handlers that need
    /// session attributes (e.g. Yes/No during disambiguation) should override this.
    /// </summary>
    /// <param name="request">The skill request to handle.</param>
    /// <param name="context">The lambda context.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="sessionAttributes">Session attributes from the Alexa request, or null.</param>
    /// <param name="cancellationToken">Cancellation token for request timeout.</param>
    /// <returns>The skill response to the request.</returns>
    public virtual Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, Dictionary<string, object>? sessionAttributes, CancellationToken cancellationToken)
    {
        return HandleAsync(request, context, user, session, cancellationToken);
    }

    /// <summary>
    /// Build a pause response: AudioPlayer.Stop with session ended.
    /// Alexa routes resume to the skill automatically when audio was playing.
    /// </summary>
    // The literal locale is unread on this path: the open-session strings load
    // only when keepSessionOpen is true, which this overload never passes.
    public static SkillResponse BuildPauseResponse() => BuildPauseResponse(keepSessionOpen: false, locale: "en-US");

    /// <summary>
    /// Build a pause response with explicit session handling (JF-482). The
    /// AudioPlayer.Stop directive is ALWAYS sent: audio must stop regardless of what
    /// happens to the session. <paramref name="keepSessionOpen"/>=true returns
    /// ShouldEndSession=false so bare follow-up commands stay in-skill (the
    /// PauseKeepsSession experiment retesting the JF-299-derived rule; JF-299's
    /// evidence was about play responses during active playback, a different
    /// contention point), and the open response carries a minimal OutputSpeech
    /// with NO Reprompt (JF-872, maintainer call 2026-10-13: the ~8s listen
    /// window opens on the open session alone, retiring the JF-488
    /// spoken-reprompt hypothesis). History: the JF-482 device matrix saw the
    /// platform close the silent open session (NEITHER speech NOR reprompt)
    /// with EXCEEDED_MAX_REPROMPTS ~8s after the response, with an error beep;
    /// the 2026-09-05 matrix re-ran clean with speech+reprompt; JF-872 keeps
    /// the speech and drops only the reprompt, a shape the 2026-11-29 A/B device
    /// round confirmed live (phase A spoke this exact pause shape and held the
    /// window; in-window transport commands routed). Only the PAUSE
    /// path may pass true: stop and cancel responses always end the session
    /// (JF-299 covers them, JF-482 does not retest them), and neither play
    /// responses nor any other session-ending response goes through this
    /// builder with the flag set. <paramref name="keepSessionOpen"/>=false
    /// stays byte-identical to the pre-JF-482 pause response: silent, no
    /// reprompt, session ended.
    /// </summary>
    /// <param name="keepSessionOpen">Whether the session stays open (ShouldEndSession=false).
    /// Audio stops in both modes; the open mode adds minimal speech, no reprompt.</param>
    /// <param name="locale">The request locale, used only for the open-session
    /// speech string.</param>
    public static SkillResponse BuildPauseResponse(bool keepSessionOpen, string locale)
    {
        var response = ResponseBuilder.AudioPlayerStop();
        response.Response.ShouldEndSession = !keepSessionOpen;
        if (keepSessionOpen)
        {
            // An open session carrying neither speech nor reprompt is the shape the
            // platform timed out on (JF-482 device matrix, test b); the minimal
            // speech stays. The REPROMPT is now omitted (JF-872, maintainer call
            // 2026-10-13: "keep it open without the prompt"): shouldEndSession
            // false alone opens the ~8s listen window, and after silence the
            // session just closes; the JF-488 spoken reprompt hypothesis is
            // retired. Device-round check: the mic opens silently and "riprendi"
            // inside the window works.
            response.Response.OutputSpeech = new PlainTextOutputSpeech
            {
                Text = ResponseStrings.Get("PauseSessionSpeech", locale)
            };
        }

        return response;
    }

    /// <summary>
    /// JF-1001: the ONE confirmed-song queue-add completion, shared by the two
    /// queue-editing intents (AddToQueue/PlayNext, after their own resolution)
    /// and the disambiguation confirm (YesIntentHandler's enqueue/play_next
    /// arms), so a "yes" after an AddToQueue/PlayNext ask cannot drift from what
    /// the direct intent does after resolving the same song. Owns, in the
    /// direct intents' order: the JF-921 blocked-audio-launch refusal BEFORE any
    /// queue or now-playing write (a blocked song must not land in both queue
    /// stores behind the refusal), the shared both-stores writer
    /// (<see cref="ProgressReporter.RehydrateAndEnqueueToBothStores"/>, the
    /// JF-578/JF-582 combined rehydrate-and-resolve prelude: a restart-wiped
    /// session queue is repaired first, so the add extends the surviving device
    /// queue instead of replacing its membership basis), the JF-424.1
    /// next-track precompute invalidation on the AfterCurrent placement (the
    /// insertion displaced the item that follows the current one, so any
    /// pre-computed next-track entry is stale by definition; the End placement
    /// displaces nothing), the fresh-playback ReplaceAll launch when nothing is
    /// genuinely playing (no now-playing item and no coherent playing token),
    /// and the confirmed Tell.
    /// </summary>
    /// <param name="session">The Jellyfin session whose queue to repair and write.</param>
    /// <param name="context">The Alexa context (device id and current stream token).</param>
    /// <param name="song">The resolved song to add.</param>
    /// <param name="user">The plugin user (stream URL credentials for the fresh launch).</param>
    /// <param name="locale">The request locale (the confirmed Tell).</param>
    /// <param name="queueManager">The caller's per-device queue manager, or null (session-only write).</param>
    /// <returns>The confirmed Tell, or the fresh-playback launch when nothing is playing.</returns>
    protected SkillResponse CompleteConfirmedQueueAdd(
        SessionInfo session,
        Context context,
        BaseItem song,
        Entities.User user,
        string locale,
        DeviceQueueManager? queueManager,
        string action,
        string logLabel)
    {
        // JF-1001 simplify: the placement/confirm-key triple is derived from the
        // one action axis, so a mismatched combination is unrepresentable; the
        // LOG label stays the caller's own (the yes-confirm says YesEnqueue, the
        // direct intents keep AddToQueue/PlayNext: the log-triage anchors).
        bool enqueue = action == DisambiguationHelper.ActionEnqueue;
        DeviceQueueManager.QueueInsertPlacement placement = enqueue
            ? DeviceQueueManager.QueueInsertPlacement.End
            : DeviceQueueManager.QueueInsertPlacement.AfterCurrent;
        string confirmKey = enqueue ? "AddedToQueue" : "PlayNextConfirmed";
        // JF-921 review F1: refuse BEFORE any queue or now-playing write (the
        // JF-699 derive-then-commit ordering): a blocked song would otherwise land
        // in both queue stores while the pipeline answers the refusal, leaving
        // phantom queue state behind the MediaTypeNotAvailable Tell.
        if (PlaybackLaunchBuilder.IsBlockedAudioLaunch(song))
        {
            throw new Exceptions.UnplayableByAudioLaunchException(song.Id.ToString(), song.Name, song.GetType().Name, song.RunTimeTicks);
        }

        Guid? currentItemId = ProgressReporter.RehydrateAndEnqueueToBothStores(
            queueManager, session, context, song.Id, placement, Logger, logLabel);

        // JF-424.1: an AfterCurrent insert displaced the item that follows the
        // current one, so any pre-computed next-track entry for this device is
        // stale by definition. Bound to the placement here so a future
        // AfterCurrent caller cannot forget it.
        if (placement == DeviceQueueManager.QueueInsertPlacement.AfterCurrent)
        {
            NextTrackPrecomputeCache.Invalidate(context.GetDeviceId());
        }

        // If nothing is genuinely playing (no now-playing item and no coherent
        // playing token), start playback; on the rehydrated shape there IS a
        // current item, so the add lands behind the live stream instead of a
        // ReplaceAll launching the added song over it.
        if (currentItemId == null)
        {
            session.FullNowPlayingItem = song;
            string itemId = song.Id.ToString();
            return Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(itemId, user), itemId, song, user, context);
        }

        Logger.LogInformation("{LogLabel}: queued {SongName} (placement={Placement})", logLabel, song.Name, placement);
        return ResponseBuilder.Tell(ResponseStrings.Get(confirmKey, locale, song.Name));
    }

    /// <summary>
    /// Build a keep-alive response that keeps the skill session alive without
    /// opening the mic. Used by AudioPlayer event handlers to allow subsequent
    /// events (e.g., PING from APL handleTick) to reach the backend.
    /// </summary>
    public static SkillResponse BuildKeepAliveResponse()
    {
        return new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody
            {
                ShouldEndSession = null
            }
        };
    }

    /// <summary>
    /// Whether the request is an Alexa EVENT/system request whose response may not
    /// carry outputSpeech, card, or reprompt (JF-507): every AudioPlayer event
    /// (PlaybackStarted/Finished/NearlyFinished/Stopped/Failed), SessionEndedRequest,
    /// SystemExceptionRequest, and, since JF-983, every PlaybackController
    /// CommandIssued tap (Play/Pause/Next/Previous). Amazon rejects any other shape
    /// with INVALID_RESPONSE "The following directives are not supported: Response
    /// may not contain an outputSpeech" (live incident 2026-09-06 17:12:52,
    /// corr=e54b0532/1eab419e: the JF-477 session-lookup fast-fail degraded a
    /// PlaybackFailed event to the UserNotFound Tell). Consumed by the shared
    /// <see cref="DegradeForEventRequest(Request?, string)"/> core (JF-708: the
    /// pipeline refusal translation, the user-not-found/session-miss degrades, and
    /// the controller's catch-path degrades all route through it) and by the
    /// circuit-breaker short-circuit.
    /// JF-983 (issue #48) landed the tap classification this method had deferred:
    /// the live PlaybackController Interface Reference documents the rule for the
    /// WHOLE class, uniformly across all four commands ("When responding to any
    /// PlaybackController request, you can only respond with AudioPlayer
    /// directives. The response can't include any of the standard properties such
    /// as outputSpeech, card, or reprompt"), and the reporter's hardware error text
    /// added the shouldEndSession clause ("Response may not contain an
    /// outputSpeech, Response may not have shouldEndSession set to false" on
    /// PauseCommandIssued, which discarded the whole response INCLUDING the
    /// AudioPlayer.Stop directive, so the tap did nothing). The success-path half
    /// of that contract (degrades are only the failure paths) is
    /// <see cref="ApplyPlaybackControllerResponseContract(SkillResponse)"/>, run by
    /// the RequestPipeline.
    /// </summary>
    /// <param name="request">The incoming skill request.</param>
    /// <returns>True when the response must be the empty keep-alive shape.</returns>
    public static bool IsEventRequest(Request request)
        => request is AudioPlayerRequest or SessionEndedRequest or SystemExceptionRequest or PlaybackControllerRequest;

    /// <summary>
    /// JF-983: whether the request is a HARDWARE TAP command (the
    /// PlaybackController family). The split from <see cref="IsEventRequest"/> is
    /// about which contract applies: IsEventRequest governs the FAILURE-path
    /// degrade (taps ARE in it: a failing tap answers the keep-alive like any
    /// event), while this predicate names tap PROVENANCE for success-path
    /// shaping (the silent flag-off pause, tapOrigin, the wire gate): a tap's
    /// success response must CARRY its AudioPlayer directives, not the bare
    /// keep-alive. The named predicate exists so the consumption sites read as
    /// the one concept they are (the JF-708 fold-four-inline-copies precedent);
    /// the per-handler CanHandle casts need the specific PlaybackRequestType and
    /// stay hand-written.
    /// </summary>
    /// <param name="request">The incoming skill request.</param>
    /// <returns>True when the request is a hardware tap command.</returns>
    public static bool IsTapRequest(Request request) => request is PlaybackControllerRequest;

    /// <summary>
    /// JF-983 (issue #48): enforce the documented PlaybackController tap-command
    /// response contract on a SUCCESS-path response, in place. Amazon's
    /// PlaybackController Interface Reference: "When responding to any
    /// PlaybackController request, you can only respond with AudioPlayer
    /// directives. The response can't include any of the standard properties such
    /// as outputSpeech, card, or reprompt"; the per-command Response sections add
    /// "Any other directives from other interfaces, such a Dialog directive"; the
    /// reporter's hardware error text (PauseCommandIssued) adds "Response may not
    /// have shouldEndSession set to false". Amazon rejects the WHOLE response for
    /// a violation, discarding its directives, so an invalid pause-tap response
    /// silently did nothing (issue #48: the AudioPlayer.Stop directive was the
    /// casualty). Applied: strips OutputSpeech, Reprompt, and Card; forces
    /// ShouldEndSession false to true (a tap has no session to keep open, the
    /// JF-482 open-session rationale is follow-up VOICE commands); keeps ONLY
    /// AudioPlayer.* directives. Runs in the RequestPipeline AFTER the response
    /// interceptor loop, as the final wire gate (a post-loop placement also covers
    /// interceptor-added mutations; the pause-tap leg fixes its shape at the
    /// source, so a sanitizer firing on the happy path is a leg-bug signal, which
    /// the pipeline logs as a Warning).
    /// </summary>
    /// <param name="response">The handler/interceptor response to sanitize in place.</param>
    /// <returns>The fixes applied, in stable order; empty when the response already complied.</returns>
    public static IReadOnlyList<string> ApplyPlaybackControllerResponseContract(SkillResponse response)
    {
        var fixes = new List<string>();

        if (response.Response.OutputSpeech != null)
        {
            response.Response.OutputSpeech = null;
            fixes.Add("outputSpeech stripped");
        }

        if (response.Response.Reprompt != null)
        {
            response.Response.Reprompt = null;
            fixes.Add("reprompt stripped");
        }

        if (response.Response.Card != null)
        {
            response.Response.Card = null;
            fixes.Add("card stripped");
        }

        // Directives before the shouldEndSession fix: the ResponseBody getter lets
        // an IEndSessionDirective (e.g. VideoApp.Launch) override the stored value,
        // so the false->true fix must read the store with non-AudioPlayer
        // directives already gone. Directives is IList<IDirective>, so the
        // Remove-list form below is the minimal correct shape (no List.RemoveAll).
        IDirective[] bannedDirectives = response.Response.Directives?
            .Where(d => !d.Type?.StartsWith("AudioPlayer.", System.StringComparison.Ordinal) == true)
            .ToArray() ?? Array.Empty<IDirective>();
        foreach (IDirective directive in bannedDirectives)
        {
            response.Response.Directives!.Remove(directive);
        }

        if (bannedDirectives.Length > 0)
        {
            fixes.Add("non-AudioPlayer directives stripped");
        }

        if (response.Response.ShouldEndSession == false)
        {
            response.Response.ShouldEndSession = true;
            fixes.Add("shouldEndSession forced from false to true");
        }

        return fixes;
    }

    /// <summary>
    /// JF-708: the ONE event-aware degrade. Every site that must answer a failure
    /// with a Tell routes through here: an Alexa EVENT request
    /// (<see cref="IsEventRequest"/>) gets the empty keep-alive response because
    /// Amazon rejects outputSpeech on event responses with INVALID_RESPONSE (the
    /// JF-507 live incident); a null request (the controller's catch paths, where
    /// deserialization may have failed) cannot be an event, so it keeps the Tell;
    /// everything else keeps the Tell. The string overload composes the message
    /// eagerly (a pure <see cref="ResponseStrings"/> lookup, harmless on the event
    /// leg); sites whose non-event response is NOT a single localized Tell, or
    /// whose construction must not run on event requests, use the
    /// <see cref="DegradeForEventRequest(Request?, Func{SkillResponse})"/> overload.
    /// Former inline copies folded here: BuildUserNotFoundResponse,
    /// BuildSessionMissResponse, the controller's per-catch degrades, and the
    /// RequestPipeline refusal translation (via
    /// <see cref="Exceptions.SkillRefusalException"/>).
    /// </summary>
    /// <param name="request">The deserialized request when available, else null.</param>
    /// <param name="tellMessage">The Tell message for non-event requests.</param>
    /// <returns>The keep-alive response for event requests, the Tell otherwise.</returns>
    public static SkillResponse DegradeForEventRequest(Request? request, string tellMessage)
        => DegradeForEventRequest(request, () => ResponseBuilder.Tell(tellMessage));

    /// <summary>
    /// The decision core behind <see cref="DegradeForEventRequest(Request?, string)"/>:
    /// the non-event response is supplied lazily so multi-branch degrades (the
    /// session-miss discrimination) pay nothing, and fire no diagnostic side
    /// effects, on event requests.
    /// </summary>
    /// <param name="request">The deserialized request when available, else null.</param>
    /// <param name="nonEventResponse">Builds the response for non-event requests; never invoked for event requests.</param>
    /// <returns>The keep-alive response for event requests, the factory's response otherwise.</returns>
    public static SkillResponse DegradeForEventRequest(Request? request, Func<SkillResponse> nonEventResponse)
        => request != null && IsEventRequest(request)
            ? BuildKeepAliveResponse()
            : nonEventResponse();

    /// <summary>
    /// The user/session-resolution degradation in the legal shape for the request:
    /// event requests (<see cref="IsEventRequest"/>) get the empty keep-alive
    /// response; every other request gets the localized UserNotFound Tell (JF-507).
    /// </summary>
    /// <param name="request">The incoming skill request.</param>
    /// <returns>The degradation response.</returns>
    private SkillResponse BuildUserNotFoundResponse(Request request)
        => DegradeForEventRequest(request, () => ResponseBuilder.Tell(ResponseStrings.Get("UserNotFound", GetLocale(request))));

    /// <summary>
    /// JF-527: the session-miss degradation, discriminated by evidence of a dead token.
    /// A Jellyfin server update (e.g. the 12.0 auto-update) invalidates per-user
    /// JellyfinTokens; those users previously heard the generic UserNotFound tell, which
    /// names no cause and no remedy. When the user HAS a token AND the device has a
    /// recorded previous play (DeviceQueueManager's persisted last-played item), the miss
    /// is a token that used to work: speak the actionable AccountRelinkRequired tell with
    /// a card pointing at the plugin settings page. Empty token or no play history keeps
    /// the existing UserNotFound tell. Event requests keep the keep-alive shape (JF-507)
    /// in every branch, decided once by the shared
    /// <see cref="DegradeForEventRequest(Request?, Func{SkillResponse})"/> core.
    /// </summary>
    /// <param name="request">The incoming skill request.</param>
    /// <param name="user">The resolved plugin user (user resolution succeeded; the session lookup missed).</param>
    /// <param name="deviceId">The Alexa device ID the request came from.</param>
    /// <returns>The degradation response.</returns>
    private SkillResponse BuildSessionMissResponse(Request request, Entities.User user, string deviceId)
        => DegradeForEventRequest(request, () => BuildSessionMissTell(request, user, deviceId));

    /// <summary>
    /// The session-miss NON-EVENT tail (JF-527): the dead-token AccountRelink Tell+Card
    /// when the evidence supports it, the plain UserNotFound Tell otherwise. Reached
    /// only through the lazy overload: its dead-token branch reads
    /// <see cref="DeviceQueueManager"/> and writes the AccountRelink diagnostic log,
    /// which must not fire on event requests (the pre-JF-708 early return guaranteed
    /// that; the laziness keeps it). The log half is pinned site-level in
    /// EventHandlerTests' JF-752 set; the queue-read half is unassertable (the read
    /// is non-virtual on a sealed class and leaves no trace, and the JF-588
    /// self-heal predicate already reads it once per miss), so it is guarded by
    /// this contract: keep the read HERE, inside the factory.
    /// </summary>
    /// <param name="request">The incoming skill request (never an event request here).</param>
    /// <param name="user">The resolved plugin user (user resolution succeeded; the session lookup missed).</param>
    /// <param name="deviceId">The Alexa device ID the request came from.</param>
    /// <returns>The non-event degradation response.</returns>
    private SkillResponse BuildSessionMissTell(Request request, Entities.User user, string deviceId)
    {
        bool hadPreviousPlay = Plugin.Instance?.DeviceQueueManager?.GetLastPlayedItemId(deviceId) != null;
        if (user.HasJellyfinToken && hadPreviousPlay)
        {
            Logger.LogInformation(
                "AccountRelink: dead Jellyfin token for user {UserId} on device {DeviceId} (token fingerprint {TokenFingerprint})",
                user.Id,
                deviceId,
                TokenFingerprint(user.JellyfinToken));

            string locale = GetLocale(request);
            string message = ResponseStrings.Get("AccountRelinkRequired", locale);
            SkillResponse response = ResponseBuilder.Tell(message);
            response.Response.Card = new StandardCard
            {
                Title = ResponseStrings.Get("AccountRelinkCardTitle", locale),
                Content = message
            };
            return response;
        }

        return ResponseBuilder.Tell(ResponseStrings.Get("UserNotFound", GetLocale(request)));
    }

    /// <summary>
    /// Non-reversible log fingerprint of a secret token: 12 hex chars of the SHA-256
    /// digest. Unlike a first-chars slice this leaks nothing about the token's content
    /// while still letting triage correlate repeated misses across requests (JF-527).
    /// </summary>
    /// <param name="token">The secret token.</param>
    /// <returns>The hex fingerprint.</returns>
    private static string TokenFingerprint(string token)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..12];

    /// <summary>
    /// Build a response that ends the skill session, causing APL documents to dismiss.
    /// Used when playback finishes and the queue is exhausted, or when the user stops playback.
    /// </summary>
    public static SkillResponse BuildEndSessionResponse()
    {
        return new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody
            {
                ShouldEndSession = true
            }
        };
    }

    /// <summary>
    /// Build a Dialog.ElicitSlot response (context-preserving elicit): the session stays
    /// inside the target intent's dialog, so the user's next utterance fills the named
    /// slot and already-filled slots survive the round-trip. The directive's
    /// updatedIntent declares EVERY slot of the target intent (allSlotNames) because
    /// Amazon rejects a partial updatedIntent (live INVALID_RESPONSE 2026-08-28 21:17:
    /// "All slots must be defined when sending updated intent in the Dialog.ElicitSlot
    /// directive"). The target intent must be registered in the model's dialog.intents
    /// with elicitationRequired=false (manual dialog control, CLAUDE.md anti-pattern #9).
    /// </summary>
    /// <param name="intentName">The intent whose dialog the elicit continues.</param>
    /// <param name="slotToElicit">The slot the user's next utterance fills.</param>
    /// <param name="allSlotNames">Every slot of the target intent, for updatedIntent.</param>
    /// <param name="prompt">The spoken question (also used as the reprompt when no explicit reprompt is given: every current elicit repeats its question when the user stays silent).</param>
    /// <param name="reprompt">Optional richer reprompt (JF-474): the re-prompt spoken when the user stays silent, distinct from the first ask (e.g. naming concrete answer choices) while the first ask stays short.</param>
    /// <param name="sessionAttributes">Session state for a flow that owns state (e.g. FindSong's search state); leave null when the dialog lives Amazon-side.</param>
    /// <param name="activeFlowKeys">The calling flow's session keys (JF-398 mutual exclusion); pass none when the elicit owns no flow state of its own.</param>
    /// <returns>The elicitation response.</returns>
    protected static SkillResponse BuildElicitSlotResponse(
        string intentName,
        string slotToElicit,
        string[] allSlotNames,
        string prompt,
        string? reprompt = null,
        Dictionary<string, object>? sessionAttributes = null,
        Dictionary<string, string?>? slotValues = null,
        params string[] activeFlowKeys)
    {
        var response = new SkillResponse
        {
            Version = "1.0",
            SessionAttributes = sessionAttributes,
            Response = new ResponseBody
            {
                ShouldEndSession = false,
                OutputSpeech = new PlainTextOutputSpeech { Text = prompt },
                Reprompt = new Reprompt(reprompt ?? prompt),
                Directives = new List<IDirective> { new ElicitSlotDirective(slotToElicit, intentName, allSlotNames, slotValues) }
            }
        };

        ConversationalFlows.MarkOthersInactive(response, activeFlowKeys);
        return response;
    }

    /// <summary>
    /// The locale-keyed form of <see cref="BuildElicitSlotResponse"/> for handlers whose
    /// elicit owns no session state of its own (the dialog lives Amazon-side): resolves
    /// <paramref name="promptKey"/> in the request locale and elicits
    /// <paramref name="slotToElicit"/> inside <paramref name="intentName"/>'s dialog,
    /// declaring EVERY intent slot in updatedIntent (Amazon rejects a partial one, live
    /// INVALID_RESPONSE 2026-08-28 21:17: "All slots must be defined when sending
    /// updated intent in the Dialog.ElicitSlot directive"). The target intent must be
    /// registered in the model's dialog.intents with elicitationRequired=false (manual
    /// dialog control, CLAUDE.md anti-pattern #9). JF-398 write-time mutual exclusion:
    /// no OTHER flow's stale state may ride along, so callers pass no active flow keys.
    /// This is the one home for that lesson (was duplicated per handler, JF-442).
    /// </summary>
    /// <param name="promptKey">The locale response-string key for the spoken question.</param>
    /// <param name="locale">The request locale, for the prompt string.</param>
    /// <param name="slotToElicit">The slot the user's next utterance fills.</param>
    /// <param name="intentName">The intent whose dialog the elicit continues.</param>
    /// <param name="allSlotNames">Every slot of the target intent, for updatedIntent.</param>
    /// <returns>The elicitation response.</returns>
    protected static SkillResponse BuildDialogElicitResponse(
        string promptKey,
        string locale,
        string slotToElicit,
        string intentName,
        params string[] allSlotNames)
        => BuildElicitSlotResponse(
            intentName,
            slotToElicit,
            allSlotNames,
            ResponseStrings.Get(promptKey, locale));

    /// <summary>
    /// The shared elicitation-trap cancel hatch (JF-550 hoist; the regime FindSong
    /// hit live 2026-08-28): while a Dialog.ElicitSlot is open, Alexa captures the
    /// user's next utterance INTO the elicited slot instead of routing it, so a
    /// bare stop/cancel word arrives as a slot value with dialogState IN_PROGRESS.
    /// That is a cancel, not a search for an item named "stop"/"ferma". Returns
    /// the session-ending cancel response when that shape is present, else null.
    /// FindSong keeps its own wider hatch (session-state-gated with the
    /// force-route disjuncts, JF-445); every other elicit-opening handler uses
    /// this one.
    /// </summary>
    /// <param name="intentRequest">The incoming intent request.</param>
    /// <param name="locale">The request locale, for the cancel vocabulary.</param>
    /// <param name="handlerTag">Handler name for the log line.</param>
    /// <returns>The cancel Tell, or null when no cancel was captured.</returns>
    protected SkillResponse? BuildCancelDuringOpenElicit(IntentRequest intentRequest, string locale, string handlerTag)
    {
        if (!Util.CancelWords.IsDialogInProgress(intentRequest))
        {
            return null;
        }

        if (Util.CancelWords.AnySlotIsCancelWord(intentRequest, locale))
        {
            Logger.LogInformation("{Handler}: captured cancel word during open elicit, ending flow", handlerTag);
            return ResponseBuilder.Tell(ResponseStrings.Get("FlowCancelled", locale));
        }

        return GetTrappedInvocationOneShotEscape(intentRequest, locale, handlerTag);
    }

    /// <summary>
    /// JF-620: a FULL one-shot spoken into the open question is an escape, not a
    /// slot answer (live incident: «Alexa, chiedi a mia collezione di attivare loop»
    /// captured whole as song_query and answered with a nonsense not-found). The
    /// detection needs the ask-carrier AND the invocation name, so an answer that
    /// merely contains "collezione" stays a real answer. The escaped command cannot
    /// be re-dispatched handler-side (it would need the NLU again), so the flow ends
    /// with an explicit hint to repeat it. The shared leg for every elicit-opening
    /// handler; FindSong (own wider hatch) calls it directly.
    /// </summary>
    /// <param name="intentRequest">The incoming intent request (dialog must be IN_PROGRESS).</param>
    /// <param name="locale">The request locale, for the carrier table and invocation names.</param>
    /// <param name="handlerTag">Handler name for the log line.</param>
    /// <returns>The escape Tell, or null when the capture is a real slot answer.</returns>
    protected SkillResponse? GetTrappedInvocationOneShotEscape(IntentRequest intentRequest, string locale, string handlerTag)
    {
        if (Util.CancelWords.AnySlotIsTrappedInvocationOneShot(
                intentRequest, locale, Config.RuntimeInvocationNameCandidates(locale)))
        {
            Logger.LogInformation("{Handler}: captured a full one-shot with the invocation name during open elicit, ending flow with the repeat hint (JF-620)", handlerTag);
            return ResponseBuilder.Tell(ResponseStrings.Get("ElicitTrapEscaped", locale));
        }

        return null;
    }

    /// <summary>
    /// Extract the locale from the request, defaulting to en-US if not available.
    /// </summary>
    /// <param name="request">The incoming request.</param>
    /// <returns>The locale string (e.g. "en-US", "it-IT").</returns>
    protected static string GetLocale(Request request)
    {
        return GetLocalePublic(request);
    }

    /// <summary>
    /// Reads a playlist-name slot as the (raw, carrier-stripped) pair (JF-600/602,
    /// hoisted to the one slot-extraction home in JF-610 so the play-path handlers
    /// share it with the edit family): the raw value feeds raw-first matching, the
    /// stripped value feeds speech and the create path. The strip lives on
    /// <see cref="Util.PlaylistNameNormalizer"/>.
    /// </summary>
    /// <param name="request">The intent request carrying the slot.</param>
    /// <param name="slotName">The slot name ("playlist" or "playlist_target").</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The raw and stripped names; both null when the slot is empty.</returns>
    protected static (string? Raw, string? Name) ReadPlaylistSlot(IntentRequest request, string slotName, string locale)
    {
        string? raw = GetSlotValue(request, slotName);
        return (raw, Util.PlaylistNameNormalizer.NormalizePlaylistName(raw, locale));
    }

    /// <summary>
    /// Extract a slot's raw spoken value (trimmed), or null when the slot is
    /// absent or whitespace (Alexa delivers partially-matched slots as empty or
    /// whitespace strings; IsNullOrWhiteSpace, not IsNullOrEmpty - CLAUDE.md
    /// anti-pattern #7). The one home for slot extraction (JF-594: the three
    /// former private copies diverged on exactly that check and on trimming)
    /// is <see cref="Util.SlotValueHelper.GetSlotValue(IntentRequest, string)"/>;
    /// this handler-facing entry delegates to it so static non-handler
    /// consumers share the same definition (JF-885).
    /// </summary>
    /// <param name="request">The intent request carrying the slots.</param>
    /// <param name="slotName">The slot name.</param>
    /// <returns>The trimmed slot value, or null.</returns>
    protected static string? GetSlotValue(IntentRequest request, string slotName)
        => Util.SlotValueHelper.GetSlotValue(request, slotName);

    /// <summary>
    /// JF-994 phase 2: the miss keys that never carry the capability hint even with
    /// <see cref="PluginConfiguration.MissCapabilityHints"/> on. They are STATE
    /// errors, not content misses: NoMediaPlaying (nothing is playing, the open
    /// session holds the stream paused), NoMediaToRestart (nothing to restart) and
    /// LyricsNoSynced (the playing track lacks synced lyrics). Nothing constructive
    /// exists for them, so suggesting capabilities there would be noise (the task's
    /// hard-ban rule for the NoMediaPlaying family). Keys match exactly, because
    /// they are the literal ResponseStrings keys the miss Tell speaks. The composed
    /// suggestion paths (genre/decade/channel constructive Tells) are excluded by
    /// construction: they emit raw <see cref="LogMiss(string, IntentRequest)"/> plus
    /// their own speech, never this helper. MAINTENANCE RULE: a future state-error
    /// key routed through <see cref="MissTell(string, IntentRequest, string, object[])"/>
    /// must be added here; MissCapabilityHintTests pins every member of this set.
    /// MediaNotFound deliberately stays OUT of the set: it is the shared CONTENT-miss
    /// key (YesIntent disambiguation, PlayFavorites/PlayLastAdded/FollowMe
    /// deleted-item arms), and the deleted-item shape is the same one phase-1
    /// answers with a graceful MediaNotFound Tell, so the flag-gated hint there is
    /// accepted (2026-11-30 code-review round).
    /// </summary>
    private static readonly HashSet<string> CapabilityHintExcludedKeys = new(StringComparer.Ordinal)
    {
        "NoMediaPlaying",
        "NoMediaToRestart",
        "LyricsNoSynced"
    };

    /// <summary>
    /// JF-994: the ONE per-miss observability line. Miss-shaped Tells
    /// (not-found, did-not-catch, no-media state errors) reach the user as
    /// ordinary responses indistinguishable from success in the logs, so which
    /// misses actually happen has never been measurable. Call at the miss tail,
    /// immediately before the Tell: emits ONE Information line naming the
    /// ResponseStrings key (the miss identity), the intent, and the filled
    /// slot values (the user's words), the Information-level aggregate of the
    /// debug-logging policy's resolved intent/slot capture. State errors
    /// (NoMediaPlaying and family) get LOGGING ONLY: nothing constructive
    /// exists for them. NEVER call on refusal paths (warming, token
    /// unconfigured, unplayable: those stay query-free per SkipColdLibraryWork),
    /// on AudioPlayer event handlers, or on PlaybackController tap paths.
    /// </summary>
    /// <param name="key">The ResponseStrings key the miss Tell speaks.</param>
    /// <param name="intentRequest">The intent request whose slots name what the user said.</param>
    protected void LogMiss(string key, IntentRequest intentRequest) => LogMiss(Logger, key, intentRequest);

    /// <summary>
    /// The static core of <see cref="LogMiss(string, IntentRequest)"/> for the
    /// handler-external call sites (the MultiValueErDisambiguation composites)
    /// that already hold the intent request; the slot rendering has this ONE
    /// definition.
    /// </summary>
    /// <param name="logger">The logger emitting the Information line.</param>
    /// <param name="key">The ResponseStrings key the miss Tell speaks.</param>
    /// <param name="intentRequest">The intent request whose slots name what the user said.</param>
    protected internal static void LogMiss(ILogger logger, string key, IntentRequest intentRequest)
    {
        var filled = new List<string>();
        if (intentRequest.Intent?.Slots != null)
        {
            foreach (KeyValuePair<string, Slot> pair in intentRequest.Intent.Slots)
            {
                string? value = pair.Value?.Value;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    filled.Add(pair.Key + "=" + value);
                }
            }
        }

        logger.LogInformation(
            "Skill miss: key={MissKey} intent={IntentName} slots={Slots}",
            key,
            intentRequest.Intent?.Name ?? "(unknown)",
            filled.Count > 0 ? string.Join("; ", filled) : "(none)");
    }

    /// <summary>
    /// JF-994: the miss Tell PLUS its per-miss Information line in one call, so
    /// the ResponseStrings key is single-sourced (the logged key is by
    /// construction the key the response speaks). Collapses the two-line
    /// LogMiss/Tell pair every plain miss site carried; sites whose speech
    /// differs from <c>ResponseStrings.Get(key)</c> (composed suggestions,
    /// cards, APL, SSML) keep the raw <see cref="LogMiss(string, IntentRequest)"/>
    /// next to their own Tell. Same response shape as before: a plain
    /// session-ending Tell. The zero-argument form renders exactly like
    /// <c>ResponseStrings.Get(key, locale)</c> (the no-format overload); the
    /// argument form renders like <c>ResponseStrings.Get(key, locale, args)</c>.
    /// JF-994 phase 2: when <see cref="PluginConfiguration.MissCapabilityHints"/>
    /// is on AND the key names a plain content miss, ONE localized hint sentence
    /// naming a few real capabilities is appended after the miss speech
    /// (maintainer-approved, DEFAULT OFF: useful yet annoying). With the flag off
    /// the speech is byte-identical to the pre-phase-2 render. State-error keys
    /// (<see cref="CapabilityHintExcludedKeys"/>) and the composed suggestion
    /// paths (which do not route through this helper) never carry the hint.
    /// JF-999: the append itself lives in <see cref="AppendCapabilityHint"/>, the
    /// ONE shared definition, so the raw cascade tail
    /// (<see cref="RunSongMissCascadeAsync"/>) carries the same hint without
    /// needing the IntentRequest this helper's log line consumes.
    /// </summary>
    /// <param name="key">The ResponseStrings key to log and speak.</param>
    /// <param name="intentRequest">The intent request whose slots name what the user said.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="args">The speech format arguments, if any.</param>
    /// <returns>The miss Tell.</returns>
    protected SkillResponse MissTell(string key, IntentRequest intentRequest, string locale, params object[] args)
    {
        LogMiss(key, intentRequest);
        string speech = args.Length == 0
            ? ResponseStrings.Get(key, locale)
            : ResponseStrings.Get(key, locale, args);
        return ResponseBuilder.Tell(AppendCapabilityHint(speech, locale, key));
    }

    /// <summary>
    /// JF-999: the ONE capability-hint append behind
    /// <see cref="PluginConfiguration.MissCapabilityHints"/>. Returns
    /// <paramref name="speech"/> unchanged unless the flag is on AND the key
    /// names a plain content miss (not in <see cref="CapabilityHintExcludedKeys"/>),
    /// in which case ONE localized hint sentence is appended after the miss speech
    /// (single-allocation concat). The append needs only the flag, the key and
    /// the locale: it is request-type-agnostic by design, so miss tails whose
    /// Tell is built for ANY request type (the song cascade tail in
    /// <see cref="RunSongMissCascadeAsync"/>, raw in JF-994 exactly because
    /// <see cref="MissTell(string, IntentRequest, string, object[])"/> requires
    /// the IntentRequest for its log line) carry the hint without reshaping
    /// their response construction. With the flag off every caller's speech is
    /// byte-identical to the plain render. Callers keep their own
    /// <see cref="LogMiss(string, IntentRequest)"/>: the log line never changes.
    /// </summary>
    /// <param name="speech">The miss speech already rendered for the response.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="key">The ResponseStrings key the miss speaks (the denylist key).</param>
    /// <returns>The speech with the hint appended, or the speech unchanged.</returns>
    protected string AppendCapabilityHint(string speech, string locale, string key)
    {
        if (_config.MissCapabilityHints && !CapabilityHintExcludedKeys.Contains(key))
        {
            return speech + " " + ResponseStrings.Get("MissCapabilityHint", locale);
        }

        return speech;
    }

    /// <summary>
    /// JF-999: the request-type-agnostic sibling of
    /// <see cref="MissTell(string, IntentRequest, string, object[])"/> for miss
    /// tails whose scope holds no IntentRequest (APL-tap arms, resume
    /// confirmations, launch tails): speaks Get(key) plus the optional
    /// capability hint, single-sourcing the key exactly like MissTell. The
    /// per-miss LOG line stays the caller's own responsibility (pattern-match
    /// the IntentRequest where one exists; some of these sites have none).
    /// </summary>
    /// <param name="key">The ResponseStrings key to speak (the denylist key).</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="args">The speech format arguments, if any.</param>
    /// <returns>The miss Tell.</returns>
    protected SkillResponse MissTellAnyRequest(string key, string locale, params object[] args)
        => ResponseBuilder.Tell(AppendCapabilityHint(
            args.Length == 0 ? ResponseStrings.Get(key, locale) : ResponseStrings.Get(key, locale, args),
            locale,
            key));

    /// <summary>
    /// Extract the locale from the request, defaulting to en-US if not available.
    /// Public version accessible from pipeline interceptors.
    /// </summary>
    /// <param name="request">The incoming request.</param>
    /// <returns>The locale string (e.g. "en-US", "it-IT").</returns>
    public static string GetLocalePublic(Request request)
    {
        return string.IsNullOrEmpty(request.Locale) ? "en-US" : request.Locale;
    }

    /// <summary>
    /// Returns a "feature disabled" response if the flag is off, or null if enabled.
    /// Reads from live configuration so config page changes take effect immediately.
    /// </summary>
    protected SkillResponse? IfFeatureDisabled(Func<PluginConfiguration, bool> isEnabled, Request request)
    {
        var config = Plugin.Instance?.Configuration;
        if (config != null && !isEnabled(config))
        {
            Logger.LogInformation("Feature is disabled via configuration");
            return ResponseBuilder.Tell(ResponseStrings.Get("FeatureDisabled", GetLocale(request)));
        }

        return null;
    }

    /// <summary>
    /// Filters an array of BaseItemKind values to only include types whose media type category
    /// is enabled in configuration.
    /// CONTRACT (JF-466): an EMPTY result means every requested kind is disabled,
    /// and Jellyfin treats an empty (length 0) IncludeItemTypes as NO type filter,
    /// not as match-nothing (verified against Jellyfin 10.11.11,
    /// BaseItemRepository: `if (filter.IncludeItemTypes.Length == 0)` applies only
    /// the exclude filter). Callers must treat an empty result as a hard zero
    /// (skip the query) or gate the entry, never assign it to IncludeItemTypes.
    /// Protected internal (JF-315 batch 11, was protected): the TvNextUpService
    /// collaborator gates its series resolution through this filter; the member
    /// itself stays here with its many handler callers (the batch-8
    /// ResolveJellyfinUser precedent).
    /// </summary>
    protected internal static BaseItemKind[] FilterByContentAccess(BaseItemKind[] types)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return types;
        }

        var allowed = new List<BaseItemKind>(types.Length);
        foreach (var type in types)
        {
            if (IsTypeAllowed(type, config))
            {
                allowed.Add(type);
            }
        }

        return allowed.Count == types.Length ? types : allowed.ToArray();
    }

    private static bool IsTypeAllowed(BaseItemKind type, PluginConfiguration config)
    {
        return type switch
        {
            BaseItemKind.Audio or BaseItemKind.MusicAlbum or BaseItemKind.MusicArtist => config.MusicEnabled,
            BaseItemKind.Movie or BaseItemKind.Episode or BaseItemKind.Series => config.VideosEnabled,
            BaseItemKind.AudioBook => config.BooksEnabled,
            BaseItemKind.Playlist => true, // playlists are cross-type, always allowed
            _ => true // unknown types pass through
        };
    }

    /// <summary>
    /// Checks if a media type category is disabled and returns a localized response.
    /// Use in handlers whose whole payoff is one media type (JF-467 gates the music-only
    /// handlers PlaySong/PlayAlbum/FindSong/PlayMoodMusic at entry this way): place the
    /// call AFTER the empty-slot prompt (a disabled user with no slot still gets the
    /// slot prompt) and BEFORE the first library query and the "searching" announcement.
    /// Reads Plugin.Instance live, so a standard config API replacement takes effect
    /// without a restart. Logs the disable at Information itself: callers need no
    /// second log line (the IfFeatureDisabled call sites follow the same bare idiom).
    /// </summary>
    protected SkillResponse? IfMediaTypeDisabled(Func<PluginConfiguration, bool> isEnabled, Request request)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return null;
        }

        if (!isEnabled(config))
        {
            Logger.LogInformation("Media type is disabled via configuration");
            return ResponseBuilder.Tell(ResponseStrings.Get("MediaTypeNotAvailable", GetLocale(request)));
        }

        return null;
    }

    /// <summary>
    /// Applies per-user library filtering to a query by setting TopParentIds.
    /// Resolves CollectionFolder IDs to physical folder IDs for correct filtering.
    /// No-op when the user has no library restrictions configured, and when every
    /// included kind lives outside any media library (playlists, live-TV channels:
    /// Util.LibraryFilter.IsOutOfLibraryKind), where the filter could only return
    /// zero rows. When the filter IS applied to a query that includes MusicArtist,
    /// the items-by-name bypass is set automatically (Util.LibraryFilter, JF-456).
    /// </summary>
    protected static void ApplyLibraryFilter(InternalItemsQuery query, Entities.User? user, ILibraryManager libraryManager, ILogger? logger = null)
        => Util.LibraryFilter.ApplyLibraryFilter(query, user, libraryManager, logger);

    /// <summary>
    /// Send a progressive response to keep the Alexa session alive during long operations.
    /// Resets the 8-second timeout. Only works with IntentRequest/LaunchRequest.
    /// Uses the dedicated HttpClientProgressive (factory-backed, fresh per call with a 2s
    /// timeout) because ProgressiveResponse sets BaseAddress internally, which cannot be
    /// modified on an HttpClient that has already sent a request.
    /// </summary>
    /// <remarks>
    /// Two delivery contracts share this method. The SearchingMedia ping call sites run it
    /// FIRE-AND-FORGET (via <see cref="RunFireAndForget"/>) so the 50-200ms Alexa API
    /// round-trip never blocks the final handler response. The one sanctioned AWAITED caller
    /// is <see cref="PlaybackLaunchBuilder.SpeakVideoLaunchAnnounceAsync"/> (JF-501): the launch announce must be
    /// SPOKEN BEFORE the final launch response reaches the device, because Amazon only plays
    /// a progressive response that arrives before the full response; reverting that caller
    /// to fire-and-forget silently reintroduces the mid-sentence cut the awaited send fixed.
    /// The entire body is wrapped in try/catch so the returned <see cref="Task"/> can never
    /// fault (discarded tasks stay analyzer-clean via <see cref="RunFireAndForget"/>, which
    /// observes the result to avoid CA2012).
    /// </remarks>
    /// <param name="context">The Alexa context containing API access token.</param>
    /// <param name="request">The request containing the request ID.</param>
    /// <param name="message">The message to speak to the user.</param>
    /// <returns>True when the message was sent; false on ANY failure (network, auth, timeout,
    /// internal error caught below), so the awaited caller can fall back to the final
    /// response instead of losing the message.</returns>
    /// <remarks>Virtual as the JF-501 test seam: unit tests subclass concrete handlers
    /// and override this to capture the progressive speech without network I/O.</remarks>
    protected virtual async Task<bool> SendProgressiveResponse(Context context, Request request, string message)
    {
        Logger.LogDebug("SendProgressiveResponse: sending message={Message}", message);
        try
        {
            // JF-314: use the dedicated progressive client (factory-backed, fresh per call, 2s timeout)
            var progressiveResponse = new ProgressiveResponse(
                context.System.ApiAccessToken,
                request.RequestId,
                context.System?.ApiEndpoint ?? "https://api.amazonalexa.com",
                Plugin.HttpClientProgressive);
            await progressiveResponse.SendSpeech(message).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            // Best-effort: never propagate. Swallowing here guarantees the discarded Task at
            // fire-and-forget call sites can never fault (no unobserved-exception escalation);
            // the bool lets the awaited JF-501 caller fall back to the final-response announce.
            Logger.LogWarning(ex, "Failed to send progressive response");
            return false;
        }
    }

    /// <summary>
    /// Safely run a best-effort <see cref="Task"/> fire-and-forget without awaiting it.
    /// Attaches a continuation that observes the task's completion, which prevents
    /// CA2012 (unobserved task exceptions) and keeps the build analyzer-clean under
    /// TreatWarningsAsErrors + AllEnabledByDefault. The task is expected to already be
    /// self-protecting (its own try/catch), so the continuation only logs on the rare
    /// case where the task still faults despite that.
    /// </summary>
    /// <param name="task">The task to run without awaiting.</param>
    /// <param name="operationName">Optional label for diagnostic logging if the task faults.</param>
    protected void RunFireAndForget(Task task, string operationName = "FireAndForget")
    {
        // CA2007: ConfigureAwait(false) is the project convention for library code.
        // CA2012: observing via ContinueWith marks the exception as observed.
        task.ConfigureAwait(false)
            .GetAwaiter()
            .OnCompleted(() =>
            {
                if (task.IsFaulted)
                {
                    Logger.LogWarning(task.Exception, "{Operation} task faulted unexpectedly", operationName);
                }
            });
    }

    /// <summary>
    /// Execute a synchronous Jellyfin API call with retry logic and exponential backoff.
    /// Thin delegation (JF-572) to the ONE shared request-budget entry point on
    /// RetryHelper; kept as a protected member because every handler calls it by
    /// this name. The budget defaults to the single-sourced
    /// <see cref="RetryHelper.AlexaRequestTimeoutMs"/>.
    /// </summary>
    /// <typeparam name="T">The return type.</typeparam>
    /// <param name="operation">The synchronous operation to execute.</param>
    /// <param name="operationName">Name for logging (e.g. "GetItemsList").</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result of the operation.</returns>
    protected Task<T> RetryAsync<T>(Func<T> operation, string operationName, CancellationToken cancellationToken = default)
        => RetryHelper.ExecuteWithRequestBudgetAsync(operation, Logger, operationName, cancellationToken: cancellationToken);

    /// <summary>
    /// Result of a fuzzy match attempt with suggestion support.
    /// Public (JF-315 batch 8, was protected): the AlbumPlayService fuzzy-miss
    /// delegate seam names this type in its public return tuple; the decision
    /// block itself stays here.
    /// </summary>
    public enum FuzzyMissOutcome
    {
        /// <summary>A close candidate was found and handled (returned as response).</summary>
        SuggestionHandled,
        /// <summary>No close candidate found; caller should handle "not found".</summary>
        NotFound
    }

    /// <summary>
    /// Handle the case when FuzzyMatch returns null. Checks config for behavior:
    /// - Confirm: returns "Did you mean X?" prompt via disambiguation session
    /// - AutoPlay: invokes playFunc with the closest match and returns an announcement response
    /// Returns (SuggestionHandled, response) when a suggestion was made, or (NotFound, null) when no close candidate exists.
    /// The NotFound outcome (best SCORED candidate below the EFFECTIVE suggestion
    /// threshold, FuzzyMatcher.GetSuggestionThreshold(user): the per-user
    /// FuzzySuggestionThreshold override, default 40, config range 0-100; or
    /// nothing scored at all, the length-band null) is the gate most
    /// AskFirstMatch callers' candidate lists pass through, which is why
    /// those lists are sub-threshold among scored candidates; see
    /// DisambiguationHelper.FirstMatchStateCap for the JF-735 verdict that
    /// rests on it (changing the threshold, the length band, or the outcome
    /// set invalidates it).
    /// The auto-play delegate is async (JF-538) so video-launch sites can send the
    /// JF-501 progressive announce inside the play builder before the launch response
    /// is built; delegates that only record a side effect wrap their null result in
    /// <see cref="Task.FromResult{TResult}"/> and keep the exact shape they had.
    /// </summary>
    /// <remarks>
    /// STAY-NOTE (JF-315 batch 6): this member and <see cref="FuzzyMissOutcome"/>
    /// deliberately did NOT move to SearchService. Full rationale in the
    /// SearchService class doc (the auto-play DECISION block stays at its decision
    /// point per the JF-408 fuzzy-recall-vs-judgment-layers memory). The fact unique
    /// to this site: it is seam-coupled to <see cref="Launch"/>'s progressive
    /// announce below (SpeakVideoLaunchAnnounceAsync rides the virtual
    /// SendProgressiveResponse the ~15 test harnesses override), which a
    /// collaborator move would have to re-thread.
    /// </remarks>
    /// <typeparam name="T">The item type.</typeparam>
    /// <param name="query">The original search query.</param>
    /// <param name="candidates">The full list of candidate items.</param>
    /// <param name="selector">Function to extract the comparable text from an
    /// item: scoring, the coverage gate, and logs read this. Since JF-755 a caller
    /// whose candidates carry an index-side alternate key (the artist romaji key,
    /// ArtistSearch.QueryNameFor) passes it HERE while passing the display name as
    /// <paramref name="speechSelector"/>; before that seam the one selector served
    /// both roles, so scoring through the romaji key would have SPOKEN 'kuin' for
    /// クイーン.</param>
    /// <param name="matchExtractor">Function to create disambiguation match list from the best candidate.</param>
    /// <param name="mediaType">The media type for disambiguation state.</param>
    /// <param name="locale">The locale for localized responses.</param>
    /// <param name="autoPlayFunc">Optional async function to play the suggested item in AutoPlay mode; a null result (the pre-JF-538 null sentinel, now the Task's value) means the delegate only recorded a side effect.</param>
    /// <param name="user">The plugin user (thresholds, behavior).</param>
    /// <param name="context">The request context for the progressive qualifier vehicle.</param>
    /// <param name="request">The request for the progressive qualifier vehicle.</param>
    /// <param name="speechSelector">Optional display-name selector for SPOKEN
    /// surfaces (the auto-play qualifier and the "did you mean" ask); defaults to
    /// <paramref name="selector"/> (the pre-JF-755 dual-use behavior).</param>
    /// <param name="confirmAlternativeAsync">JF-871: consulted ONLY in the Confirm
    /// branch, before the "did you mean" ask is built; a non-null response replaces
    /// the prompt (outcome stays SuggestionHandled, the caller returns it). The
    /// caller-owned ranking seam for "an EXACT cross-medium hit outranks a
    /// sub-threshold near-hit prompt" (PlaySong passes the exact-title video leg).
    /// Null (the default for every other caller) keeps the prompt byte-identical.</param>
    /// <param name="sessionExtras">JF-871: extra session entries layered onto the
    /// Confirm ask (the PlaySong decline-context query); their keys join the ask's
    /// ACTIVE key set, so the ask keeps them while every other flow's keys are
    /// superseded. Null (the default) keeps the attribute shape byte-identical.</param>
    /// <param name="disambiguationAction">JF-1001: the origin action a "yes" on
    /// the Confirm ask must run. The default keeps every existing caller's ask
    /// byte-identical (play, no action key); the queue intents pass their own
    /// action so their suggestion asks confirm into the queue completion. The
    /// Confirm prompt keys stay action-neutral (FuzzySuggestionPrompt is an
    /// identity question, "did you mean X?", not a listen offer).</param>
    /// <returns>A tuple indicating the outcome and optional response.</returns>
    protected async Task<(FuzzyMissOutcome Outcome, SkillResponse? Response)> HandleFuzzyMiss<T>(
        string query,
        IReadOnlyList<T> candidates,
        Func<T, string> selector,
        Func<T, List<(Guid Id, string Name)>> matchExtractor,
        string mediaType,
        string locale,
        Func<T, Task<SkillResponse>>? autoPlayFunc = null,
        Entities.User? user = null,
        Context? context = null,
        Request? request = null,
        Func<T, string>? speechSelector = null,
        Func<Task<SkillResponse?>>? confirmAlternativeAsync = null,
        (string Key, object Value)[]? sessionExtras = null,
        string disambiguationAction = DisambiguationHelper.ActionPlay)
        where T : class
    {
        if (candidates == null || candidates.Count == 0)
        {
            Logger.LogDebug("HandleFuzzyMiss: no candidates for query={Query}", query);
            return (FuzzyMissOutcome.NotFound, null);
        }

        // JF-643: the shared disambiguation/auto-play decision block is a query-side
        // choke point for every handler that delegates to it; romanizing here keeps
        // the matcher call and the full-keyword-coverage gate (which tokenizes the
        // query below) on the same Latin-script footing.
        query = Util.KatakanaRomanizer.Romanize(query);

        // JF-755: spoken surfaces read the display name even when scoring reads an
        // alternate key (the speechSelector seam above); the default keeps the
        // historical dual-use behavior for every other caller.
        Func<T, string> speak = speechSelector ?? selector;

        var bestWithScore = FuzzyMatcher.FindBestMatchWithScore(query, candidates, selector);

        if (bestWithScore == null || bestWithScore.Value.Item == null || bestWithScore.Value.Score < FuzzyMatcher.GetSuggestionThreshold(user))
        {
            Logger.LogDebug("HandleFuzzyMiss: query={Query}, candidates={CandidateCount}, best={BestMatch}, score={Score}, below suggestion threshold — not-found",
                query, candidates.Count,
                bestWithScore?.Item != null ? selector(bestWithScore.Value.Item) : "(null)",
                bestWithScore?.Score ?? 0);
            return (FuzzyMissOutcome.NotFound, null);
        }

        T best = bestWithScore.Value.Item;
        int score = bestWithScore.Value.Score;

        // High-confidence matches auto-accept regardless of FuzzyMatchBehavior.
        // Only borderline matches (SuggestionThreshold..DefaultThreshold) consult the per-user config.
        // Two-step judgment, not one effective bar: the AutoPlay disjunct admits
        // sub-threshold scores, so GetEffectiveThreshold does not apply here; the
        // no-qualifier bar's comment below records the composite.
        FuzzyMatchBehavior behavior = user?.FuzzyMatchBehavior ?? FuzzyMatchBehavior.Confirm;
        // JF-508: PartialRatio's sliding window cannot see word boundaries, so a short
        // query with one entirely-absent word can still cross the score bar: "soul
        // coffee" vs "Starfish & Coffee" scored 72 by aligning against the window
        // "sh & coffee" (3 char edits standing in for the whole missing word "soul";
        // device 2026-09-06 corr=269e622d auto-played it with the closest-match
        // announce). For short queries (<= 2 tokens after KeywordMatcher.Tokenize, the
        // same locale stop-word stripping the song search uses) the score-bar
        // auto-accept therefore additionally requires FULL keyword coverage: every
        // query token must appear in the best candidate's tokenized name. Partial
        // coverage falls through to the "did you mean" prompt below; one "yes" plays
        // it, so the cost of the extra turn is one word. 3+ word queries are unchanged
        // (each word carries less identifying meaning), and the explicit
        // FuzzyMatchBehavior.AutoPlay opt-in is deliberately NOT gated: the user asked
        // to never be prompted. JF-526: the predicate lives in
        // KeywordMatcher.HasFullKeywordCoverage (diacritic-insensitive, the ONE
        // definition) and is applied at the sibling auto-play sites too.
        bool autoAccept = (score >= FuzzyMatcher.GetDefaultThreshold(user)
                           && KeywordMatcher.HasFullKeywordCoverage(KeywordMatcher.Tokenize(query, locale), selector(best), locale))
            || (behavior == FuzzyMatchBehavior.AutoPlay && autoPlayFunc != null);

        if (autoAccept && autoPlayFunc != null)
        {
            Logger.LogDebug("HandleFuzzyMiss: query={Query}, best={BestMatch}, score={Score}, auto-accept=true — auto-playing",
                query, selector(best), score);
            SkillResponse? playResponse = await autoPlayFunc(best).ConfigureAwait(false);

            // autoPlayFunc may return null when the caller only uses it as a side-effect
            // to narrow the candidate list (e.g. PlayArtistSongsIntentHandler).
            if (playResponse == null)
            {
                return (FuzzyMissOutcome.SuggestionHandled, null);
            }

            // Near-exact or exact matches (score >= ContainmentScore) play directly
            // without the "closest match" qualifier; it would sound redundant. This is
            // deliberately the bare ContainmentScore, not the effective bar
            // FuzzyMatcher.GetEffectiveThreshold(user, ContainmentScore) would raise
            // it to: AutoPlay-mode entry above can bypass a raised user threshold, and
            // the qualifier keys off the score alone. In Confirm mode the two steps
            // compose into exactly that effective bar.
            if (score >= FuzzyMatcher.ContainmentScore)
            {
                return (FuzzyMissOutcome.SuggestionHandled, playResponse);
            }

            IOutputSpeech qualifier = SpeechBuilder.BuildOutputSpeech(
                "FuzzyAutoPlayAnnouncementSsml", "FuzzyAutoPlayAnnouncement", locale, speak(best), query);

            // JF-538 review finding: when the delegate's launch announce already rode the
            // progressive vehicle (directive-only play response, null OutputSpeech), the old
            // overwrite made the user hear BOTH the progressive now-playing announce and this
            // qualifier on the final response - and the qualifier was still exposed to the
            // fast-start player cut. Speak the qualifier progressively too (same JF-501
            // mechanism and guards; a failed send falls back to the final response, the
            // pre-JF-538 shape). Callers that do not pass context/request (audio paths, side
            // effect delegates) keep the classic overwrite untouched.
            // JF-693 (code-review finding 4) / JF-699 item 1: the JF-687 empty-secret
            // refusal now THROWS from the delegate's builder (RequestPipeline answers
            // it; this block never runs on a refusal), so the verdict wrapper is gone;
            // the qualifier write rides the delivered-launch gate as the roster belt
            // (a future non-launch builder return must not be spoken over). The
            // PROGRESSIVE send rides the same gate (gate-marker tail): JF-693 gated
            // the whole block on HasLaunchDirective, and speaking the qualifier into
            // the progressive channel for a non-launch response with null OutputSpeech
            // would announce a now-playing that is not happening, unretractable.
            if (PlaybackLaunchBuilder.HasLaunchDirective(playResponse)
                && playResponse.Response.OutputSpeech is null && context != null && request != null)
            {
                IOutputSpeech? fallback = await Launch.SpeakVideoLaunchAnnounceAsync(context, request, qualifier).ConfigureAwait(false);
                if (fallback == null)
                {
                    return (FuzzyMissOutcome.SuggestionHandled, playResponse);
                }

                qualifier = fallback;
            }

            PlaybackLaunchBuilder.AttachAnnounceIfLaunched(playResponse, qualifier);

            return (FuzzyMissOutcome.SuggestionHandled, playResponse);
        }

        // Confirm mode: "Did you mean X?"
        Logger.LogDebug("HandleFuzzyMiss: query={Query}, best={BestMatch}, score={Score}, candidates={CandidateCount} — disambiguating",
            query, selector(best), score, candidates.Count);
        // JF-871: before the near-hit ask is built, the caller's alternative may
        // outrank it (an EXACT cross-medium hit beats a sub-threshold fuzzy
        // suggestion). A null alternative falls through to today's prompt.
        if (confirmAlternativeAsync != null)
        {
            SkillResponse? alternative = await confirmAlternativeAsync().ConfigureAwait(false);
            if (alternative != null)
            {
                Logger.LogDebug("HandleFuzzyMiss: confirm alternative preempted the suggestion for query={Query}", query);
                return (FuzzyMissOutcome.SuggestionHandled, alternative);
            }
        }

        var matches = matchExtractor(best) ?? new List<(Guid, string)>();
        SkillResponse response = SpeechBuilder.AskLocalized(
            "FuzzySuggestionPromptSsml", "FuzzySuggestionPrompt", "FuzzySuggestionReprompt", locale, query, speak(best));

        var matchInfos = matches.Select(m => new DisambiguationHelper.MatchInfo { Id = m.Id.ToString(), Name = m.Name }).ToList();
        var extras = sessionExtras ?? Array.Empty<(string Key, object Value)>();
        response.SessionAttributes = DisambiguationHelper.BuildAttributes(matchInfos, 0, mediaType, disambiguationAction, extras);

        // JF-398: activating the disambiguation flow supersedes any other flow's state.
        // JF-690 review tail: the FIFTH plain ask site (the four DisambiguationHelper
        // builders were fixed in JF-690 itself) - mark ONLY the keys this ask writes,
        // so a stale cross-media OFFER's crossmedia_notfound_* decline keys are
        // superseded with the rest instead of surviving to answer a later "no" with
        // the OLD song/album not-found.
        // JF-871: the sessionExtras' keys are keys THIS ask writes (the PlaySong
        // decline context), so they join the active set instead of being superseded.
        // JF-1001: a non-play action is also a key THIS ask writes, so it joins the
        // active set (and a play ask's default set supersedes a stale action).
        var activeKeys = DisambiguationHelper
            .ActiveKeysForAction(disambiguationAction)
            .Concat(extras.Select(e => e.Key))
            .ToArray();
        ConversationalFlows.MarkOthersInactive(response, activeKeys);
        return (FuzzyMissOutcome.SuggestionHandled, response);
    }

    /// <summary>
    /// JF-871: the ONE song-miss cross-media cascade (artist, then album, then
    /// video, then the honest song not-found), extracted from PlaySong's inline
    /// miss tail so the DECLINE of a PlaySong fuzzy suggestion (the "intendevi
    /// X?" ask, whose rejection must count as a song-tier miss per JF-871) runs
    /// the same tiers in the same order as the first-turn miss. Precedence is
    /// unchanged from the inline tail it was extracted from (the JF-345/JF-865
    /// rationales live on the tiers themselves); only the call site count grew
    /// from one to two.
    /// </summary>
    /// <param name="songQuery">The carrier-stripped, ROMANIZED song query (the
    /// value the tiers search and the not-found speaks).</param>
    /// <param name="kanaOrigin">The kana-origin flag captured on the caller's raw
    /// slot (JF-654/JF-652/JF-661 bars); the decline call site re-derives it from
    /// the stored pre-romanization query.</param>
    /// <param name="request">The current skill request (the JF-501 progressive
    /// announce vehicle on the video tier's AutoServe launch).</param>
    /// <param name="context">The request context.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="jellyfinUser">The resolved Jellyfin user for queries.</param>
    /// <param name="user">The plugin user.</param>
    /// <param name="session">The Jellyfin session receiving now-playing writes.</param>
    /// <param name="libraryManager">Library manager for the tiers' queries.</param>
    /// <param name="userDataManager">User data manager (artist tier resume reads).</param>
    /// <param name="queueManager">Optional per-device queue manager.</param>
    /// <param name="artistIndex">Optional in-memory artist index.</param>
    /// <param name="logLabel">Tier log label (the calling site's name).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Always non-null: the first tier that answers, else the song not-found Tell.</returns>
    protected async Task<SkillResponse> RunSongMissCascadeAsync(
        string songQuery,
        bool kanaOrigin,
        Request? request,
        Context context,
        string locale,
        JellyfinUser jellyfinUser,
        Entities.User user,
        SessionInfo session,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        DeviceQueueManager? queueManager,
        IArtistIndex? artistIndex,
        string logLabel,
        CancellationToken cancellationToken)
    {
        // Artist tier: the NLU may have routed an artist name to the song slot.
        SkillResponse? artistFallback = await CrossMedia.TryEntityFallbackAsync(
            songQuery, jellyfinUser, user, session, context, locale,
            libraryManager, userDataManager, queueManager, artistIndex,
            logLabel, cancellationToken,
            notFoundMediaType: DisambiguationHelper.MediaTypeSong,
            kanaOrigin: kanaOrigin).ConfigureAwait(false);
        if (artistFallback != null)
        {
            return artistFallback;
        }

        // Album tier (JF-345): after the artist cascade, so a bare artist name
        // never reaches it while a bare album title does.
        SkillResponse? albumFallback = await AlbumPlay.TryAlbumFallbackAsync(
            songQuery, jellyfinUser, user, session, context, locale,
            libraryManager, userDataManager, queueManager,
            logLabel, request, cancellationToken,
            kanaOrigin: kanaOrigin).ConfigureAwait(false);
        if (albumFallback != null)
        {
            return albumFallback;
        }

        // Video tier (JF-865): last, a movie is the most distant guess.
        SkillResponse? videoFallback = await CrossMedia.TryVideoFallbackAsync(
            songQuery, jellyfinUser, user, session, context, locale,
            libraryManager,
            logLabel, request, cancellationToken).ConfigureAwait(false);
        if (videoFallback != null)
        {
            return videoFallback;
        }

        if (request is IntentRequest missIntentRequest)
        {
            LogMiss("NotFoundSongByName", missIntentRequest);
        }

        // JF-999: the shared request-type-agnostic append (see
        // AppendCapabilityHint) lets this raw JF-994 site carry the hint.
        return MissTellAnyRequest("NotFoundSongByName", locale, songQuery);
    }

    /// <summary>
    /// Find the most recently played item that has non-zero server-side progress
    /// (PlaybackPositionTicks > 0 and not marked as Played). Queries across the
    /// specified content types ordered by DatePlayed descending.
    /// </summary>
    /// <param name="jellyfinUser">The Jellyfin user for query context.</param>
    /// <param name="libraryManager">The library manager for querying items.</param>
    /// <param name="userDataManager">The user data manager for progress lookup.</param>
    /// <param name="pluginUser">The plugin user for library access filtering.</param>
    /// <param name="contentTypes">The content types to search (e.g. Audio, Movie, Episode).</param>
    /// <param name="maxCandidates">Maximum items to scan (default 50).</param>
    /// <returns>The best resume candidate and its position ticks, or (null, 0) if none found.</returns>
    protected static (BaseItem? Item, long PositionTicks) FindLastPlayedItemWithProgress(
        JellyfinUser jellyfinUser,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        Entities.User pluginUser,
        BaseItemKind[] contentTypes,
        ILogger? logger = null,
        int maxCandidates = 50)
    {
        // JF-466: an EMPTY IncludeItemTypes means "all kinds" to Jellyfin (verified
        // against 10.11.11 BaseItemRepository: length 0 applies no type filter), so
        // when content access disabled every requested kind the query must not run
        // at all, or it would return in-progress items of ANY type.
        if (contentTypes.Length == 0)
        {
            logger?.LogDebug("FindLastPlayedItemWithProgress: no content types allowed by configuration, skipping query");
            return (null, 0);
        }

        var query = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            IncludeItemTypes = contentTypes,
            IsPlayed = false,
            MinDateLastSavedForUser = DateTime.UtcNow.AddDays(-30),
            Limit = maxCandidates,
            OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
            DtoOptions = new DtoOptions(true)
        };
        ApplyLibraryFilter(query, pluginUser, libraryManager, logger);

        IReadOnlyList<BaseItem> recentItems = libraryManager.GetItemList(query);

        logger?.LogDebug(
            "FindLastPlayedItemWithProgress: found {Count} recently-played items for user {UserId}",
            recentItems.Count, jellyfinUser.Id);

        foreach (BaseItem item in recentItems)
        {
            UserItemData? userData = userDataManager.GetUserData(jellyfinUser, item);
            if (userData == null || userData.PlaybackPositionTicks <= 0)
            {
                continue;
            }

            logger?.LogDebug(
                "FindLastPlayedItemWithProgress: found item '{Name}' ({Id}) with positionTicks={Ticks}",
                item.Name, item.Id, userData.PlaybackPositionTicks);

            return (item, userData.PlaybackPositionTicks);
        }

        logger?.LogDebug("FindLastPlayedItemWithProgress: no item with progress found");
        return (null, 0);
    }

    /// <summary>
    /// Resolves a Jellyfin user by ID and returns either the user or an error response.
    /// </summary>
    /// <param name="userManager">The user manager to look up the user from.</param>
    /// <param name="userId">The Jellyfin user ID to resolve.</param>
    /// <param name="locale">The locale for the error response string.</param>
    /// <returns>A tuple: use <see cref="JellyfinUser"/> when not null, otherwise return <see cref="SkillResponse"/>.</returns>
    /// <remarks>Protected internal (JF-315 batch 8): the AlbumPlayService playlist flow
    /// resolves its Jellyfin user through this helper; the member itself stays here
    /// with its many handler callers (40+ call sites across the intent handlers,
    /// cluster K).</remarks>
    protected internal static (JellyfinUser? User, SkillResponse? Error) ResolveJellyfinUser(
        IUserManager userManager,
        Guid userId,
        string locale)
    {
        JellyfinUser? user = userManager.GetUserById(userId);
        if (user == null)
        {
            return (null, ResponseBuilder.Tell(ResponseStrings.Get("UserNotFound", locale)));
        }

        return (user, null);
    }

    /// <summary>
    /// Extract the first artist name from an audio item, or null for non-audio items.
    /// </summary>
    /// <param name="item">The media item.</param>
    /// <returns>The first artist name, or null.</returns>
    protected static string? GetArtistSubtitle(MediaBrowser.Controller.Entities.BaseItem item)
    {
        if (item is MediaBrowser.Controller.Entities.Audio.Audio a && a.Artists is { Count: > 0 })
        {
            return a.Artists[0];
        }

        return null;
    }
}
