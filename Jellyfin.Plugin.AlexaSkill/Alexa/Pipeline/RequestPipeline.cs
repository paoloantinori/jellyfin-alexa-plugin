using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using global::Alexa.NET;
using global::Alexa.NET.Request;
using global::Alexa.NET.Request.Type;
using global::Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Entities;
using Microsoft.Extensions.Logging;
using AlexaSession = global::Alexa.NET.Request.Session;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;

/// <summary>
/// Orchestrates request/response interceptors around handler execution.
/// </summary>
public class RequestPipeline
{
    private readonly IReadOnlyList<IRequestInterceptor> _requestInterceptors;
    private readonly ReadOnlyCollection<IResponseInterceptor> _responseInterceptors;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RequestPipeline"/> class.
    /// </summary>
    /// <param name="requestInterceptors">Interceptors to run before the handler.</param>
    /// <param name="responseInterceptors">Interceptors to run after the handler.</param>
    /// <param name="logger">Logger for pipeline diagnostics.</param>
    public RequestPipeline(
        IEnumerable<IRequestInterceptor> requestInterceptors,
        IEnumerable<IResponseInterceptor> responseInterceptors,
        ILogger<RequestPipeline> logger)
    {
        _requestInterceptors = requestInterceptors.ToList().AsReadOnly();
        _responseInterceptors = responseInterceptors.ToList().AsReadOnly(); // already ReadOnlyCollection
        _logger = logger;
    }

    /// <summary>
    /// Execute the full pipeline: request interceptors -> handler -> response interceptors.
    /// A logging scope with the correlation ID, locale, and intent name is created
    /// so all downstream log statements carry the same trace context.
    /// </summary>
    /// <param name="handler">The handler to execute.</param>
    /// <param name="skillRequest">The skill request.</param>
    /// <param name="context">The Alexa context.</param>
    /// <param name="alexaSession">The Alexa session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="resolvedUser">The already-resolved plugin user for INTERNAL
    /// callers that fabricate the request themselves (the simulator; JF-950
    /// item 1 review): threaded onto the request context so the funnel and the
    /// DynamicEntities interceptor use it instead of authenticating through
    /// the revocable access-token surface. Null on Amazon-origin requests.</param>
    /// <returns>The skill response.</returns>
    public async Task<SkillResponse> ExecuteAsync(
        BaseHandler handler,
        Request skillRequest,
        Context context,
        AlexaSession? alexaSession,
        CancellationToken cancellationToken,
        Entities.User? resolvedUser = null)
    {
        var requestContext = new RequestContext(skillRequest, context, alexaSession, handler)
        {
            ResolvedUser = resolvedUser
        };

        foreach (IRequestInterceptor interceptor in _requestInterceptors)
        {
            bool shouldContinue = await interceptor.ProcessAsync(requestContext, cancellationToken).ConfigureAwait(false);
            if (!shouldContinue)
            {
                _logger.LogDebug("Request interceptor {Interceptor} short-circuited pipeline corr={CorrelationId}", interceptor.GetType().Name, requestContext.CorrelationId);
                return requestContext.Response ?? ResponseBuilder.Empty();
            }
        }

        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = requestContext.CorrelationId,
            ["Intent"] = requestContext.IntentName,
            ["Locale"] = requestContext.Locale
        }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                requestContext.Response = await handler.HandleRequestAsync(skillRequest, context, alexaSession, requestContext.ResolvedUser, cancellationToken).ConfigureAwait(false);
            }
            catch (SkillRefusalException ex)
            {
                // JF-708: the ONE refusal-translation policy. A refusal is a
                // SkillRefusalException subtype carrying its ResponseStrings key and
                // log severity, so a new refusal adds a TYPE, never a catch block;
                // the full response policy (one event-aware degrade core, locale from
                // the request, the JF-507 keep-alive shape, warming's inherited
                // event-awareness and its unreachable-today record, the PlaybackController
                // classification) is documented ONCE on SkillRefusalException.
                // SkipColdLibraryWork keeps DynamicEntities from riding library
                // queries on a refusal answer; because refusals propagate as
                // exceptions, no handler tail (announce overwrites, now-playing
                // state, persists) runs on one (JF-699 item 1). Logging and metrics
                // interceptors still run below.
                _logger.Log(
                    ex.Severity,
                    ex,
                    "Skill request refused ({RefusalType}) intent={Intent} eventType={RequestType} corr={CorrelationId}",
                    ex.GetType().Name,
                    requestContext.IntentName,
                    requestContext.RequestType,
                    requestContext.CorrelationId);
                requestContext.SkipColdLibraryWork = true;
                requestContext.Response = BaseHandler.DegradeForEventRequest(
                    requestContext.SkillRequest,
                    () => ResponseBuilder.Tell(ResponseStrings.Get(ex.ResponseKey, BaseHandler.GetLocalePublic(requestContext.SkillRequest))));
            }
        }

        // Response interceptors run in reverse registration order (stack unwinding)
        for (int i = _responseInterceptors.Count - 1; i >= 0; i--)
        {
            try
            {
                await _responseInterceptors[i].ProcessAsync(requestContext, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Response interceptor {Interceptor} failed corr={CorrelationId}", _responseInterceptors[i].GetType().Name, requestContext.CorrelationId);
            }
        }

        // JF-983 (issue #48): the final wire gate for hardware tap commands. A
        // PlaybackController response may carry ONLY AudioPlayer directives and no
        // outputSpeech/card/reprompt (Amazon's PlaybackController Interface
        // Reference), and Amazon rejects the WHOLE response for a violation,
        // discarding its directives: the reporter's pause tap sent
        // AudioPlayer.Stop and did nothing because the JF-482 open-session speech
        // rode along. Runs after the interceptor loop so interceptor-added
        // mutations are covered too; the tap legs fix their shape at the source,
        // so a fix firing here is a leg bug, logged as a Warning for triage. The
        // JF-299 AudioPlayer EVENT rules are untouched: this gate never runs for
        // AudioPlayerRequest.
        if (BaseHandler.IsTapRequest(requestContext.SkillRequest) && requestContext.Response != null)
        {
            IReadOnlyList<string> fixes = BaseHandler.ApplyPlaybackControllerResponseContract(requestContext.Response);
            if (fixes.Count > 0)
            {
                _logger.LogWarning(
                    "PlaybackController tap response sanitized to the documented contract corr={CorrelationId}: {Fixes} (the handler leg should produce this shape at the source)",
                    requestContext.CorrelationId,
                    string.Join("; ", fixes));
            }
        }

        return requestContext.Response ?? ResponseBuilder.Empty();
    }
}
