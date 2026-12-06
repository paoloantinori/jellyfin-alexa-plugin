using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;

/// <summary>
/// Response interceptor that records per-intent response time and errors into RequestCounters.
/// </summary>
public class MetricsResponseInterceptor : IResponseInterceptor
{
    private readonly RequestCounters _counters;
    private readonly ILogger _logger;

    public MetricsResponseInterceptor(RequestCounters counters, ILogger<MetricsResponseInterceptor> logger)
    {
        _counters = counters;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task ProcessAsync(RequestContext context, CancellationToken cancellationToken)
    {
        // JF-1005: the intent-name rule's ONE core; the counter's convention
        // (intent name, else the REQUEST TYPE) is the thin
        // <see cref="IntentNames.IntentNameOrType"/> wrapper - the pre-JF-1005
        // private GetIntentName was one of its three hand-rolled copies.
        string intent = IntentNames.IntentNameOrType(context.SkillRequest, context.RequestType);
        double elapsedMs = (DateTimeOffset.UtcNow - context.StartedAt).TotalMilliseconds;

        _counters.RecordResponseTime(intent, elapsedMs);

        if (context.Response?.Response?.ShouldEndSession == null)
        {
            _logger.LogDebug("Response for {Intent} had no body after {Elapsed:F0}ms", intent, elapsedMs);
        }

        return Task.CompletedTask;
    }
}
