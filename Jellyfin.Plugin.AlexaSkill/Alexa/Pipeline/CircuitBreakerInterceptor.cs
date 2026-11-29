using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request.Type;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;

/// <summary>
/// Request interceptor that checks the circuit breaker before allowing handler execution.
/// When the Jellyfin backend is confirmed down, short-circuits with a "server unavailable" response
/// instead of wasting the 8-second Alexa timeout on doomed retries.
/// </summary>
public class CircuitBreakerInterceptor : IRequestInterceptor
{
    private readonly CircuitBreaker _circuitBreaker;
    private readonly PluginConfiguration _config;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CircuitBreakerInterceptor"/> class.
    /// </summary>
    /// <param name="circuitBreaker">The circuit breaker instance.</param>
    /// <param name="config">The plugin configuration (for server URL).</param>
    /// <param name="logger">Logger for circuit breaker events.</param>
    public CircuitBreakerInterceptor(CircuitBreaker circuitBreaker, PluginConfiguration config, ILogger<CircuitBreakerInterceptor> logger)
    {
        _circuitBreaker = circuitBreaker;
        _config = config;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<bool> ProcessAsync(RequestContext context, CancellationToken cancellationToken)
    {
        // Don't circuit-break system requests (exceptions, launch requests without backend
        // calls) or EVENT requests (JF-507): the short-circuit below answers with a Tell,
        // and outputSpeech on an AudioPlayer event response is an INVALID_RESPONSE
        // ("Response may not contain an outputSpeech"). An open circuit during a
        // PlaybackStopped/Failed event would compound the original failure with one.
        // JF-983 final review: hardware TAPS are NOT exempted (they must still get the
        // breaker's fast fail instead of burning the Alexa window on doomed retries),
        // but the short-circuit answer must be tap-compliant (the keep-alive, never a
        // Tell), because this return path bypasses the RequestPipeline wire gate.
        if (context.SkillRequest is LaunchRequest
            || (BaseHandler.IsEventRequest(context.SkillRequest) && !BaseHandler.IsTapRequest(context.SkillRequest)))
        {
            return Task.FromResult(true);
        }

        string serverUrl = _config.ServerAddress;

        if (!_circuitBreaker.IsRequestAllowed(serverUrl))
        {
            _logger.LogWarning("Circuit breaker OPEN for {ServerUrl}: short-circuiting {RequestType}", serverUrl, context.RequestType);
            context.Response = BaseHandler.DegradeForEventRequest(
                context.SkillRequest,
                () => ResponseBuilder.Tell(ResponseStrings.Get("ServerUnavailable", BaseHandler.GetLocalePublic(context.SkillRequest))));
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }
}
