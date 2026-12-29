using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Apl;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Alexa.Diagnostics;
using Jellyfin.Plugin.AlexaSkill.Controller.Handler;
using Jellyfin.Plugin.AlexaSkill.Diagnostics;
using Jellyfin.Plugin.AlexaSkill.Entities;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using RequestVerification = Alexa.NET.Request.RequestVerification;

namespace Jellyfin.Plugin.AlexaSkill.Controller;

/// <summary>
/// Controller class for api requests.
/// </summary>
[ApiController]
[Route("alexaskill/api/")]
public class AlexaSkillController : ControllerBase
{
    /// <summary>
    /// Uri of the plugin api.
    /// </summary>
    public const string ApiBaseUri = "alexaskill/api/";

    /// <summary>
    /// Cap for the redacted body excerpt logged at the controller catch (JF-931).
    /// </summary>
    private const int BodyExcerptLength = 4000;

    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly ILogger<AlexaSkillController> _logger;
    private readonly RequestCounters _counters;
    private readonly RequestPipeline _pipeline;
    private readonly IEnumerable<BaseHandler> _handlers;
    private readonly CastDispatcher? _castDispatcher;

    private readonly CsrfTokenHandler _csrfTokenHandler;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlexaSkillController"/> class.
    /// </summary>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILogger{RequestController}"/> interface.</param>
    /// <param name="counters">Request counters for metrics.</param>
    /// <param name="pipeline">The request pipeline for interceptor-based request processing.</param>
    /// <param name="handlers">The registered intent/event handlers.</param>
    /// <param name="castDispatcher">The tier A cast dispatcher (JF-923.5); DI supplies
    /// the production singleton, and the tests that never reach the post-pipeline seam
    /// pass null (the seam's null check is that test seam).</param>
    public AlexaSkillController(
        IUserManager userManager,
        ISessionManager sessionManager,
        ILoggerFactory loggerFactory,
        RequestCounters counters,
        RequestPipeline pipeline,
        IEnumerable<BaseHandler> handlers,
        CastDispatcher? castDispatcher)
    {
        _userManager = userManager;
        _sessionManager = sessionManager;
        _logger = loggerFactory.CreateLogger<AlexaSkillController>();
        _counters = counters;
        _pipeline = pipeline;
        _handlers = handlers;
        _castDispatcher = castDispatcher;

        _csrfTokenHandler = Plugin.Instance!.CsrfTokenHandler;
    }

    /// <summary>
    /// Get the account linking html page.
    /// </summary>
    /// <param name="clientId">The client id of the skill account linking request.</param>
    /// <param name="redirectUri">The redirect uri of the skill account linking request.</param>
    /// <param name="state">The state of the skill account linking request.</param>
    /// <param name="error">The error of the skill account linking request.</param>
    /// <returns>The account linking html page.</returns>
    [HttpGet("account-linking")]
    public ActionResult GetAccountLinking(
        [FromQuery(Name = "client_id")] string clientId,
        [FromQuery(Name = "redirect_uri")] string redirectUri,
        [FromQuery(Name = "state")] string state,
        [FromQuery(Name = "error")] string? error)
    {
        if (string.IsNullOrWhiteSpace(redirectUri) || string.IsNullOrWhiteSpace(state) || string.IsNullOrWhiteSpace(clientId))
        {
            return BadRequest("Missing required parameters: client_id, redirect_uri, and state are required.");
        }

        bool valid_redirect_uri = false;
        foreach (string url in Config.ValidRedirectUrls)
        {
            if (redirectUri.StartsWith(url, StringComparison.Ordinal))
            {
                valid_redirect_uri = true;
                break;
            }
        }

        if (!valid_redirect_uri)
        {
            _logger.LogError("Invalid redirect uri: {RedirectUri}", redirectUri);

            return new BadRequestResult();
        }

        if (!clientId.Equals(Plugin.Instance!.Configuration.AccountLinkingClientId, StringComparison.Ordinal))
        {
            _logger.LogError("Invalid client id: {ClientId}", clientId);

            return new BadRequestResult();
        }

        LogAccountLinkingRegion(redirectUri, "page requested");

        var assembly = typeof(Util).Assembly;
        Stream? resource = assembly.GetManifestResourceStream("Jellyfin.Plugin.AlexaSkill.Controller.Pages.account_linking.html");

        if (resource == null)
        {
            return StatusCode(500);
        }

        string page = new StreamReader(resource).ReadToEnd();

        page = page.Replace("{{ csrf_token }}", _csrfTokenHandler.GetNewCsrfToken().Token, StringComparison.Ordinal);

        if (error != null)
        {
            page = page.Replace("{{ error }}", System.Net.WebUtility.HtmlEncode(error), StringComparison.Ordinal);
        }
        else
        {
            page = page.Replace("{{ error }}", string.Empty, StringComparison.Ordinal);
        }

        return Content(page, "text/html");
    }

    /// <summary>
    /// Post the Jellyfin username and passwort for the account linking html page.
    /// </summary>
    /// <param name="csrfToken">The CSRF token to verify the account linking request.</param>
    /// <param name="username">The username of the Jellyfin account.</param>
    /// <param name="password">The password of the Jellyfin account.</param>
    /// <param name="clientId">The client id of the skill account linking request.</param>
    /// <param name="redirectUri">The redirect uri of the skill account linking request.</param>
    /// <param name="state">The state of the skill account linking request.</param>
    /// <returns>The html page.</returns>
    [HttpPost("account-linking")]
    public async Task<ActionResult> PostAccountLinking(
        [FromForm(Name = "csrf_token")] string csrfToken,
        [FromForm(Name = "username")] string username,
        [FromForm(Name = "password")] string password,
        [FromQuery(Name = "client_id")] string clientId,
        [FromQuery(Name = "redirect_uri")] string redirectUri,
        [FromQuery(Name = "state")] string state)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return BadRequest("Username and password are required.");
        }

        if (!_csrfTokenHandler.ValidateCsrfToken(csrfToken))
        {
            return Unauthorized();
        }

        bool valid_redirect_uri = false;
        foreach (string url in Config.ValidRedirectUrls)
        {
            if (redirectUri.StartsWith(url, StringComparison.Ordinal))
            {
                valid_redirect_uri = true;
                break;
            }
        }

        if (!valid_redirect_uri)
        {
            _logger.LogError("Invalid redirect uri: {RedirectUri}", redirectUri);

            return new BadRequestResult();
        }

        if (!clientId.Equals(Plugin.Instance!.Configuration.AccountLinkingClientId, StringComparison.Ordinal))
        {
            _logger.LogError("Invalid client id: {ClientId}", clientId);

            return new BadRequestResult();
        }

        AuthenticationRequest authenticationRequest = new AuthenticationRequest();
        authenticationRequest.Username = username;
        authenticationRequest.Password = password;
        authenticationRequest.AppVersion = Util.GetVersion();
        authenticationRequest.App = "Alexa Skill";
        authenticationRequest.DeviceId = "AlexaDevice";
        authenticationRequest.DeviceName = "Alexa enabled device";

        AuthenticationResult authenticationResult;
        try
        {
            authenticationResult = await _sessionManager.AuthenticateNewSession(authenticationRequest).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MediaBrowser.Controller.Authentication.AuthenticationException)
        {
            _logger.LogError(ex, "Failed to authenticate user");

            return Redirect("account-linking?error=invalid credentials&client_id=" + clientId + "&redirect_uri=" + redirectUri + "&state=" + state);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Something went wrong during authenticate the user");

            return Redirect("account-linking?error=unknown error&client_id=" + clientId + "&redirect_uri=" + redirectUri + "&state=" + state);
        }

        Entities.User? user = Plugin.Instance.Configuration.GetUserById(authenticationResult.User.Id);
        if (user == null)
        {
            return Redirect("account-linking?error=this user have no user skill&client_id=" + clientId + "&redirect_uri=" + redirectUri + "&state=" + state);
        }

        user.JellyfinToken = authenticationResult.AccessToken;
        user.TryTransitionToReady();

        // JF-950 item 1: the implicit-grant access token is a RANDOM revocable
        // token, not the user id. The identifier Amazon stores and echoes back
        // on every request must not itself be a credential on any future
        // request path that skips the skill-binding gate. Only the SHA-256
        // hash is persisted, in the same save as the JellyfinToken above.
        string linkingToken = LinkingTokenStore.IssueToken(user);
        Plugin.Instance!.Configuration.PersistUnderLedgerLock();

        // Implicit grant: the access token is returned in the URL fragment per the Alexa
        // implicit-grant flow. token_type MUST be "Bearer" (OAuth2 / Amazon spec), not "token".
        // Fragment values are application/x-www-form-urlencoded (RFC 6749 §4.2.2): percent-encode
        // them so an opaque Amazon `state` containing reserved chars (#, &, +, =) can't corrupt
        // the fragment or break the CSRF round-trip. Escaping is a no-op for the common (safe) case.
        string urlParams = $"access_token={Uri.EscapeDataString(linkingToken)}&state={Uri.EscapeDataString(state)}&token_type=Bearer";

        // Use a temporary (302) redirect, NOT a permanent (301) one. RedirectPermanent (301) is
        // cacheable by the Alexa in-app webview and can cause account-linking loops on retry; 302
        // is the OAuth-standard redirect status and is never cached. (GitHub issue #11)
        LogAccountLinkingRegion(redirectUri, "completed via implicit grant");

        return Redirect(redirectUri + "#" + urlParams);
    }

    /// <summary>
    /// Logs the Amazon region (host) of an account-linking redirect_uri. The host is chosen by
    /// Amazon based on the user's account marketplace — not the skill locale — and is the decisive
    /// signal when a region looks wrong (e.g. an es-MX skill bouncing to alexa.amazon.co.jp means
    /// the Amazon account is JP-marketplace). Logged at Information so it shows in default logs
    /// without enabling Debug. Region only: the bearer token is deliberately omitted.
    /// (GitHub issue #11)
    /// </summary>
    /// <param name="redirectUri">The redirect_uri Amazon provided.</param>
    /// <param name="action">Short phrase describing the linking stage (e.g. "page requested", "completed via implicit grant").</param>
    private void LogAccountLinkingRegion(string redirectUri, string action)
    {
        string amazonRegion = "unknown";
        try
        {
            amazonRegion = new Uri(redirectUri).Host;
        }
        catch (UriFormatException)
        {
            // redirect_uri is validated as a prefix of a known Amazon URL, so it should always
            // parse; fall back to "unknown" defensively.
        }

        _logger.LogInformation("Account linking {Action}; Amazon region {AmazonRegion}", action, amazonRegion);
    }

    /// <summary>
    /// Handle a Alexa skill request.
    /// </summary>
    /// <returns>A <see cref="ActionResult"/>.</returns>
    [HttpPost("alexa-request")]
    [Consumes("application/json")]
    public async Task<ActionResult> HandleIntentRequest()
    {
        // JF-507: visible to the catch blocks so a timeout/exception on an EVENT request
        // (AudioPlayer event, SessionEnded, SystemExceptionEncountered) degrades to the
        // keep-alive shape instead of an outputSpeech Tell Amazon rejects.
        // JF-931: visible to the catch blocks alongside req so a deserialization death
        // can still log a triageable body excerpt.
        string body = string.Empty;
        SkillRequest? req = null;
        try
        {
            using var reader = new StreamReader(Request.Body);
            body = await reader.ReadToEndAsync().ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(body))
            {
                _logger.LogWarning("Received empty request body");
                return SkillResponseContent(ResponseBuilder.Empty());
            }

            if (!await VerifyAlexaSignature(body, TimeSpan.FromSeconds(3)).ConfigureAwait(false))
            {
                _logger.LogWarning("Alexa request signature verification failed");
                return SkillResponseContent(ResponseBuilder.Tell("Unable to verify request authenticity."));
            }

            req = SkillRequestDeserializer.Deserialize(body);

            // JF-931: an Error.type value Alexa.NET's enum did not know was tolerated at
            // deserialization; the raw wire value would otherwise surface only at Debug
            // level (or on the handler's own line, if one exists). Warn here so every
            // carrier (AudioPlayer, SessionEnded, SystemExceptionEncountered) is visible.
            if (SkillRequestDeserializer.FindToleratedError(req) is { } toleratedError)
            {
                _logger.LogWarning(
                    "Tolerated unknown Alexa error.type '{RawWireType}' (mapped to {FallbackMember}) on {RequestType} [RequestId={RequestId}]",
                    toleratedError.RawWireType,
                    toleratedError.Type,
                    req?.Request?.Type ?? "unknown",
                    req?.Request?.RequestId);
            }

            // JF-957: the same warning surface for a tolerated unknown
            // SessionEndedRequest.Reason. Without it the handler's own line would
            // render only the Error fallback bucket, and the raw wire value Amazon
            // actually sent would be lost.
            if (SkillRequestDeserializer.FindToleratedReason(req) is { } toleratedReason)
            {
                _logger.LogWarning(
                    "Tolerated unknown Alexa session-ended reason '{RawWireReason}' (mapped to {FallbackMember}) [RequestId={RequestId}]",
                    toleratedReason.RawWireReason,
                    toleratedReason.Reason,
                    req?.Request?.RequestId);
            }

            // JF-311: Reject requests outside the 150-second timestamp window (replay protection).
            DateTime now = DateTime.UtcNow;
            if (req?.Request?.Timestamp is DateTime ts && !AlexaRequestTimestampPolicy.IsWithinWindow(ts, now))
            {
                _logger.LogWarning("Rejected stale Alexa request (timestamp={Timestamp}, age={Age:F0}s)", ts, (now - ts).TotalSeconds);
                return SkillResponseContent(ResponseBuilder.Empty());
            }
            if (req?.Context?.System?.User?.AccessToken == null
                && string.IsNullOrEmpty(req?.Context?.System?.Person?.PersonId))
            {
                _logger.LogWarning("Invalid skill request: missing access token and person ID");
                return SkillResponseContent(ResponseBuilder.Tell("Unable to process your request. Please try linking your account again."));
            }

            // JF-950 item 1: the incoming access token resolves through the
            // linking-token store (random revocable tokens matched by SHA-256
            // hash; the legacy bare-GUID shape resolves as the migration
            // fallback inside the store). The skill-binding gate below still
            // verifies the Amazon identity on every resolved shape; a token
            // that resolves to nobody falls into the same unknown-user refusal
            // the identifier-only lookup always produced.
            LinkingTokenStore.TryResolve(Plugin.Instance!.Configuration, req.Context.System.User?.AccessToken, out Entities.User? tokenUser);
            // Triage parity (JF-588): a legacy GUID that authenticates nobody
            // keeps its own value in the scope and the refusal log below, so a
            // wiped-config diagnosis does not collapse into Guid.Empty like the
            // unparseable-token shapes do.
            Guid userId = tokenUser?.Id
                ?? (Guid.TryParse(req.Context.System.User?.AccessToken, out Guid legacyUserId) ? legacyUserId : Guid.Empty);

            string requestId = req.Request?.RequestId ?? Guid.NewGuid().ToString("N")[..8];
            string deviceId = req.Context.System.Device?.DeviceID ?? "unknown";
            string requestType = req.Request?.Type ?? "unknown";
            // JF-923.2: the device captured beside the deviceId read above (the same
            // plain dereference shape, so the nullable flow state stays identical); the
            // Record call below uses it after the skill-binding gate.
            var seenDevice = req.Context.System.Device;

            _counters.IncrementRequests();
            _counters.IncrementType(requestType);

            using (_logger.BeginScope(new Dictionary<string, object>
            {
                ["RequestId"] = requestId,
                ["UserId"] = userId,
                ["DeviceId"] = deviceId,
                ["RequestType"] = requestType
            }))
            {
                _logger.LogInformation("Processing Alexa request of type: {RequestType}", requestType);
                _logger.LogDebug("Request body: {RequestBody}", RequestLogRedactor.Redact(body));

                Entities.User? user = tokenUser;

                // Fall back to voice-based identification
                if (user == null)
                {
                    string? personId = req.Context.System?.Person?.PersonId;
                    if (!string.IsNullOrEmpty(personId))
                    {
                        user = Plugin.Instance!.Configuration.GetUserByPersonId(personId);
                    }
                }

                if (user == null)
                {
                    _logger.LogError("User not found or invalid access token: {UserId}", userId);
                    return SkillResponseContent(BaseHandler.DegradeForEventRequest(req.Request, "User not found. Please link your account in the Jellyfin Alexa plugin settings."));
                }

                // Skill binding (security): the request must belong to THIS user's
                // skill. Signature verification only proves the request originates
                // from some Alexa-certified skill; without this comparison any
                // developer account could point its own skill at a public endpoint
                // and, knowing a linking token (the bare user id for pre-JF-950
                // legacy links, still accepted as the migration fallback), act as
                // that user. Amazon sets ApplicationId inside the signed envelope, so
                // skill code cannot forge it: a mismatch is by construction a
                // request routed here through a different skill. Fail closed on a
                // missing ApplicationId or an unprovisioned user skill.
                string? requestApplicationId = req.Context.System?.Application?.ApplicationId;
                if (!IsBoundToUserSkill(requestApplicationId, user))
                {
                    _logger.LogWarning(
                        "Rejected skill request not bound to the user's skill: user={UserId} requestApplication={RequestApplicationId} expectedSkill={ExpectedSkillId}",
                        userId,
                        string.IsNullOrEmpty(requestApplicationId) ? "(missing)" : requestApplicationId,
                        string.IsNullOrEmpty(user.UserSkill?.SkillId) ? "(no user skill)" : user.UserSkill.SkillId);
                    return SkillResponseContent(BaseHandler.DegradeForEventRequest(req.Request, "Unable to process your request. Please link your account again in the Jellyfin Alexa plugin settings."));
                }

                // JF-923.2 (the fork #43 RecentAlexaDevices port): the config page lists
                // the devices seen here so a device id can be picked by a click in the
                // Device Library Bindings editor instead of its id being copied from the
                // log. Recorded AFTER the binding gate so devices talking through a
                // foreign skill never enter the list; hasDisplay is the sticky display
                // flag (Display or APL in SupportedInterfaces). JF-1005: the intent-name
                // rule is the ONE core; the registry's convention (name, else the
                // REQUEST TYPE) is the IntentNames.IntentNameOrType wrapper.
                RecentAlexaDevices.Record(
                    seenDevice?.DeviceID,
                    IntentNames.IntentNameOrType(req.Request, requestType),
                    AplHelper.DeviceHasDisplayOrApl(seenDevice));

                if (req.Request == null)
                {
                    _logger.LogWarning("Received skill request with null request body");
                    return SkillResponseContent(ResponseBuilder.Empty());
                }

                // JF-393 diagnostic interaction logging (gated on per-user/global setting):
                // a "[diag]" line per request so intermittent routing failures (JF-392
                // 'alexa stop') can be correlated with on-device attempts. Play-initiating
                // intents are recorded as the new playback origin; every other request is
                // logged with its elapsed time since playback started on this device.
                if (InteractionDiagnostics.IsEnabled(user, Plugin.Instance!.Configuration))
                {
                    // JF-1005: the diag line's "none" convention is the pipeline's
                    // IntentNameOrNone wrapper over the ONE intent-name core.
                    string diagIntent = IntentNames.IntentNameOrNone(req.Request, requestType);
                    bool diagSessionNew = req.Session?.New ?? false;
                    if (req.Request is IntentRequest && InteractionDiagnostics.IsPlayInitiatingIntent(diagIntent))
                    {
                        InteractionDiagnostics.RecordPlayRequest(deviceId, diagIntent, diagSessionNew);
                        _logger.LogInformation(
                            "[diag] play request: intent={Intent} sessionNew={SessionNew} device={DeviceId} req={RequestId}",
                            diagIntent, diagSessionNew, deviceId, requestId);
                    }
                    else
                    {
                        double? diagSinceStart = InteractionDiagnostics.SincePlaybackStarted(deviceId);
                        _logger.LogInformation(
                            "[diag] request: type={Type} intent={Intent} sessionNew={SessionNew} device={DeviceId} sincePlaybackStarted={SinceStart}s req={RequestId}",
                            req.Request.Type, diagIntent, diagSessionNew, deviceId, diagSinceStart?.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a", requestId);
                    }
                }

                // The single-sourced request budget (JF-572): the same const the retry
                // helpers default to, so the controller cancellation and every retry
                // budget on the request path are one number.
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(RetryHelper.AlexaRequestTimeoutMs));

                // Routing selection (FindSong session force-route + first-CanHandle-wins
                // in registration order) lives in HandlerSelector, shared with the
                // routing test harness. intentName is still needed for the routing logs.
                string intentName = req.Request is IntentRequest intentReq ? intentReq.Intent?.Name ?? "null" : "n/a";

                HandlerSelection selection = HandlerSelector.Select(_handlers, req);

                if (selection.Handler is not BaseHandler selectedHandler)
                {
                    string locale = BaseHandler.GetLocalePublic(req.Request);
                    _logger.LogWarning("Unhandled skill request: {RequestType} intent={IntentName} locale={Locale}", req.Request.Type, intentName, locale);
                    return SkillResponseContent(BaseHandler.DegradeForEventRequest(req.Request, ResponseStrings.Get("CouldNotUnderstand", locale)));
                }

                if (selection.ForceRouted)
                {
                    _logger.LogDebug("Routing to FindSongIntentHandler due to active FindSong session (NLU intent was {Intent})", intentName);
                }

                long pipelineStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                SkillResponse skillResponse = await _pipeline.ExecuteAsync(selectedHandler, req.Request, req.Context, req.Session, cts.Token).ConfigureAwait(false);

                // JF-923.5 tier A: the ONE post-pipeline cast seam. The dispatcher's
                // precondition battery (request class, live CastEnabled flag, per-device
                // binding, directive shape, offset 0, music gate, 5s skip) returns the
                // ORIGINAL response unchanged on every miss, and its wrapped body returns
                // the original on ANY failure or fault, so a device without a cast binding
                // keeps byte-identical responses by construction (design section 2). The
                // ONE sanctioned mutation (JF-1028): an OPEN response to a spoken-target
                // ask gains the cast_target_dialog session attribute, so the room
                // survives a multi-turn confirm flow; session-ending responses never
                // carry it.
                if (_castDispatcher != null)
                {
                    // user.Id, NOT the token-derived userId above: a voice-profile
                    // (personId) user resolves with a Guid.Empty token id, and the cast
                    // path keys config lookup, URL minting, and the continuation store on
                    // the PLUGIN user id (code-review F1). The elapsed TimeSpan is
                    // computed only on this branch: the raw timestamps cost nothing on
                    // the requests that never cast.
                    skillResponse = await _castDispatcher.TryCastAsync(
                        req.Request, deviceId, skillResponse, user.Id, System.Diagnostics.Stopwatch.GetElapsedTime(pipelineStartTimestamp), req.Session?.Attributes).ConfigureAwait(false);
                }

                return SkillResponseContent(skillResponse);
            }
        }
        catch (OperationCanceledException)
        {
            _counters.IncrementErrors();
            string timeoutRef = Guid.NewGuid().ToString("N")[..8];
            _logger.LogWarning("Request processing timed out [ErrorRef:{ErrorRef}]", timeoutRef);
            // JF-931 review: the timeout path needs the body context exactly like the
            // generic catch; a request-shape-dependent hang is the triage class this
            // excerpt exists for, and omitting it here silently disproved the "no
            // unhandled exception passes without raw context" invariant.
            LogBodyExcerpt(body, timeoutRef, LogLevel.Warning);
            return SkillResponseContent(BaseHandler.DegradeForEventRequest(req?.Request, "Sorry, that took too long. Please try again."));
        }
        catch (Exception ex)
        {
            _counters.IncrementErrors();
            string errorRef = Guid.NewGuid().ToString("N")[..8];
            _logger.LogError(ex, "Unhandled exception processing Alexa request [ErrorRef:{ErrorRef}]", errorRef);
            LogBodyExcerpt(body, errorRef, LogLevel.Error);
            return SkillResponseContent(BaseHandler.DegradeForEventRequest(req?.Request, $"Something went wrong. Reference: {errorRef}"));
        }
    }

    /// <summary>
    /// Log the redacted body excerpt for triage (JF-931). Every catch on this endpoint
    /// calls it, so no failure class passes without raw request context. The Debug-level
    /// body line is filtered off at the default Serilog level; this excerpt is the only
    /// body context production logs keep for deserialization deaths and timeouts alike.
    /// </summary>
    /// <param name="body">The raw request body (empty when reading never completed).</param>
    /// <param name="errorRef">The error reference of the failing catch.</param>
    /// <param name="level">The log level of the excerpt line (Error for exceptions, Warning for timeouts).</param>
    private void LogBodyExcerpt(string body, string errorRef, LogLevel level)
    {
        if (body.Length == 0)
        {
            return;
        }

        _logger.Log(
            level,
            "Request body excerpt for triage [ErrorRef:{ErrorRef}]: {BodyExcerpt}",
            errorRef,
            SliceBodyExcerpt(RequestLogRedactor.Redact(body), BodyExcerptLength));
    }

    /// <summary>
    /// Cut a redacted body to at most <paramref name="cap"/> characters without splitting
    /// a surrogate pair. Internal and pure so tests pin the two edge rules: redaction
    /// happens BEFORE slicing at the call site (slicing first could cut a sensitive value
    /// mid-token so the redactor's full-match regex never fires on the truncated tail),
    /// and the step-back never returns a lone high surrogate.
    /// </summary>
    /// <param name="redactedBody">The already-redacted body text.</param>
    /// <param name="cap">The maximum excerpt length in characters.</param>
    /// <returns>The excerpt, never longer than the cap and never ending on a lone high surrogate.</returns>
    internal static string SliceBodyExcerpt(string redactedBody, int cap)
    {
        int cut = Math.Min(redactedBody.Length, cap);
        if (cut < redactedBody.Length && char.IsHighSurrogate(redactedBody[cut - 1]))
        {
            cut--;
        }

        return redactedBody[..cut];
    }

    private ContentResult SkillResponseContent(SkillResponse response)
    {
        string json = JsonConvert.SerializeObject(response);
        _counters.RecordResponseSize(json.Length);
        _logger.LogDebug("Skill response: {Len} bytes, directives: {Directives}", json.Length, response.Response.Directives.Count);

        return new ContentResult
        {
            Content = json,
            ContentType = "application/json"
        };
    }

    /// <summary>
    /// Skill binding (security): true only when the request's ApplicationId is
    /// the user's own skill. Signature verification alone proves the request
    /// comes from SOME Alexa-certified skill; without this binding any
    /// developer account could point its own skill at a public endpoint and,
    /// knowing a linking token (the bare user id for pre-JF-950 legacy links,
    /// still accepted as the migration fallback), act as that user.
    /// Amazon sets ApplicationId inside the signed envelope, so skill code
    /// cannot forge it. Fail closed: a missing ApplicationId or an
    /// unprovisioned user skill never binds.
    /// </summary>
    /// <param name="requestApplicationId">The signed envelope's ApplicationId.</param>
    /// <param name="user">The resolved plugin user.</param>
    /// <returns>True when the request belongs to this user's skill.</returns>
    internal static bool IsBoundToUserSkill(string? requestApplicationId, Entities.User user)
        => !string.IsNullOrEmpty(requestApplicationId)
            && !string.IsNullOrEmpty(user.UserSkill?.SkillId)
            && string.Equals(requestApplicationId, user.UserSkill.SkillId, StringComparison.Ordinal);

    /// <summary>
    /// Verifies the Alexa request signature using the Signature and SignatureCertChainUrl headers.
    /// Uses a cached certificate with a short download timeout to avoid blocking the response.
    /// </summary>
    /// <param name="body">The raw request body.</param>
    /// <param name="timeout">Maximum time allowed for verification.</param>
    /// <returns>True if the signature is valid, false otherwise.</returns>
    private async Task<bool> VerifyAlexaSignature(string body, TimeSpan timeout)
    {
        string? signature = Request.Headers["Signature"].FirstOrDefault();
        string? certChainUrl = Request.Headers["SignatureCertChainUrl"].FirstOrDefault();

        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(certChainUrl))
        {
            _logger.LogWarning("Missing Signature or SignatureCertChainUrl header");
            return false;
        }

        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var verifyTask = RequestVerification.Verify(
                signature,
                new Uri(certChainUrl),
                body,
                GetCertificateWithCache);

            if (await Task.WhenAny(verifyTask, Task.Delay(timeout, cts.Token)).ConfigureAwait(false) != verifyTask)
            {
                _logger.LogWarning("Signature verification timed out after {Timeout}ms", timeout.TotalMilliseconds);
                _ = verifyTask.ContinueWith(
                    t => _logger.LogDebug(t.Exception, "Timed-out verification task faulted"),
                    TaskContinuationOptions.OnlyOnFaulted);
                return false;
            }

            return await verifyTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during Alexa request signature verification");
            return false;
        }
    }

    private static readonly ConcurrentDictionary<string, X509Certificate2> CertificateCache = new();
    private static readonly HttpClient CertHttpClient = new() { Timeout = TimeSpan.FromSeconds(3) };

    private async Task<X509Certificate2> GetCertificateWithCache(Uri url)
    {
        var key = url.ToString();

        if (CertificateCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var response = await CertHttpClient.GetAsync(url).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
#pragma warning disable SYSLIB0057 // X509Certificate2(byte[]) obsolete in .NET 9
        var cert = new X509Certificate2(bytes);
#pragma warning restore SYSLIB0057
        CertificateCache[key] = cert;
        return cert;
    }

    [HttpGet("icon-small")]
    [AllowAnonymous]
    public ActionResult GetSmallIcon() => ServeIcon("icon-small");

    [HttpGet("icon-large")]
    [AllowAnonymous]
    public ActionResult GetLargeIcon() => ServeIcon("icon-large");

    private ActionResult ServeIcon(string size)
    {
        Stream? resource = typeof(AlexaSkillController).Assembly
            .GetManifestResourceStream($"Jellyfin.Plugin.AlexaSkill.{size}.png");
        return resource == null ? NotFound() : File(resource, "image/png");
    }
}