using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The Chromecast cast target (JF-1011): hands the whole queue to a Google Cast
/// receiver's Default Media Receiver (app CC1AD845) over CASTV2 and closes, letting
/// the RECEIVER own the queue and the transitions. Hand-rolled per the spike verdict
/// (claudedocs/spike_chromecast-cast-arm_2026-12-08.md, Fable peer consult): no
/// library, no mDNS (the host is configured, multicast does not cross the household
/// VLAN boundary anyway), no stay-connected session. The wire facts below are
/// live-measured against a Nest Mini on 2026-12-08, from the plugin's own network
/// position, through the per-receiver firewall rule the backup_routers lane applied.
/// </summary>
/// <remarks>
/// Launch sequence (each step live-proven; timings measured):
/// 1. TLS connect to <c>host:8009</c> (0.03-0.06s). The receiver presents a
///    self-signed certificate: accepted for this endpoint only, never globally.
/// 2. <c>CONNECT</c> to <c>receiver-0</c>, then <c>LAUNCH</c> CC1AD845; the
///    <c>RECEIVER_STATUS</c> answer carries the app's <c>transportId</c> (0.11s).
///    The sender must answer the receiver's heartbeat <c>PING</c> with <c>PONG</c>
///    while waiting, or the receiver closes the socket after ~5s (spike fact, two
///    probe iterations died exactly there).
/// 3. virtual <c>CONNECT</c> to the transportId, then ONE <c>QUEUE_LOAD</c> with
///    the whole first batch (autoplay, REPEAT_OFF): the MEDIA_STATUS ack measured
///    0.07s. The receiver then owns the queue: it advances, preloads, and survives
///    the sender's disconnect until the last item ends (Google queueing docs, the
///    spike's survey section 2).
/// 4. socket CLOSED. The background tail appends the remaining pages the same
///    per-request way every later command works: reconnect, GET_STATUS chain,
///    QUEUE_INSERT append, close (no long-lived session by design). The append
///    rides QUEUE_INSERT, the queueing protocol's ONLY insert message (Google's
///    QueueInsertRequestData: items must carry NO itemId, no insertBefore =
///    append at the end); QUEUE_UPDATE+items is an update-existing-items message
///    by itemId, which the receiver tolerates for a variable number of pages and
///    then refuses with INVALID_REQUEST/INVALID_PARAMS (live defect JF-1013: 10
///    then 20 tail tracks accepted before the refusal, live-probed 2026-12-08:
///    page 1 accepted, page 2 refused, the SAME items accepted immediately as
///    QUEUE_INSERT). The mediaSessionId is STABLE across the per-request
///    connections (probed: one session id start to end), so no re-read dance is
///    needed beyond the existing GET_STATUS chain.
/// On any failure before the QUEUE_LOAD ack the outcome is
/// <see cref="CastOutcome.Failed"/> and the caller returns the original AudioPlayer
/// response unchanged. Logging names host and item ids ONLY, never URLs and never
/// payloads (they carry the stream token, the same discipline as the Sonos arm).
/// </remarks>
public sealed class ChromecastCastTarget : ICastTarget
{
    /// <summary>The TargetKind value this arm owns.</summary>
    public const string TargetKindChromecast = "chromecast";

    /// <summary>The Default Media Receiver app id (Google's built-in URL player; no SDK registration needed).</summary>
    internal const string DefaultMediaReceiverAppId = "CC1AD845";

    internal const string ConnectNamespace = "urn:x-cast:com.google.cast.tp.connection";
    internal const string HeartbeatNamespace = "urn:x-cast:com.google.cast.tp.heartbeat";
    internal const string ReceiverNamespace = "urn:x-cast:com.google.cast.receiver";
    internal const string MediaNamespace = "urn:x-cast:com.google.cast.media";

    /// <summary>The CONNECT payload (byte-identical to the dictionary form it replaces; sent 2x per connection).</summary>
    private const string ConnectPayloadJson = "{\"type\":\"CONNECT\",\"userAgent\":\"jellyfin-alexa-skill\"}";

    /// <summary>The heartbeat PONG payload (sent on every receiver PING; the connection dies after ~5s unanswered, spike fact).</summary>
    private const string PongPayloadJson = "{\"type\":\"PONG\"}";

    private const string ReceiverDestination = "receiver-0";
    private const int CastPort = 8009;

    /// <summary>How long one socket read may block while waiting for the awaited event (the receiver answers in tens of ms; this only bounds the wait).</summary>
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How long one socket write may block (a stalled receiver must fail the cast, not pin the request; the connect/handshake cap is 2s, this matches).</summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The tail's overall bound, mirroring the Sonos arm's tail timeout.</summary>
    private static readonly TimeSpan TailTimeout = TimeSpan.FromSeconds(30);

    private readonly Func<string, CancellationToken, Task<IChromecastChannel>> _channelFactory;
    private readonly ILogger<ChromecastCastTarget> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _hostLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _hostGenerations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="ChromecastCastTarget"/> class (production:
    /// a TLS channel per connection; the receiver's self-signed certificate is accepted for
    /// this endpoint only).
    /// </summary>
    /// <param name="logger">The logger.</param>
    public ChromecastCastTarget(ILogger<ChromecastCastTarget> logger)
        : this((host, ct) => TlsChannel.ConnectAsync(host, ct), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ChromecastCastTarget"/> class with an
    /// injected channel factory: the test seam (the scripted-receiver tests drive a fake
    /// channel; no TLS, no socket).
    /// </summary>
    /// <param name="channelFactory">Opens one channel per connection to the given host.</param>
    /// <param name="logger">The logger.</param>
    internal ChromecastCastTarget(Func<string, CancellationToken, Task<IChromecastChannel>> channelFactory, ILogger<ChromecastCastTarget> logger)
    {
        _channelFactory = channelFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool Matches(CastTargetBinding binding)
        => string.Equals(binding?.TargetKind, TargetKindChromecast, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<CastOutcome> TryLaunchAsync(CastRequest request, CancellationToken budget)
    {
        if (request.Tracks.Count == 0 || string.IsNullOrWhiteSpace(request.Host))
        {
            return CastOutcome.NotApplicable;
        }

        string host = request.Host;
        SemaphoreSlim hostLock = _hostLocks.GetOrAdd(host, _ => new SemaphoreSlim(1, 1));
        try
        {
            await hostLock.WaitAsync(budget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            _logger.LogWarning("Chromecast cast: budget expired on {Host} while waiting for the host mutex, nothing was sent to the receiver", host);
            return CastOutcome.Failed;
        }

        try
        {
            // Same per-host generation contract as the Sonos arm (design section 8):
            // the launch bumps the generation under the mutex, so a stale tail on the
            // same host aborts before its next insert.
            int generation = _hostGenerations.AddOrUpdate(host, 1, (_, old) => old + 1);

            var stopwatch = Stopwatch.StartNew();
            try
            {
                using IChromecastChannel channel = await _channelFactory(host, budget).ConfigureAwait(false);
                await channel.SendAsync(ConnectNamespace, ReceiverDestination, ConnectPayloadJson).ConfigureAwait(false);

                await channel.SendAsync(ReceiverNamespace, ReceiverDestination, Json(new Dictionary<string, object> { ["type"] = "LAUNCH", ["appId"] = DefaultMediaReceiverAppId, ["requestId"] = NextRequestId() })).ConfigureAwait(false);
                string transportId = await ReadTransportIdAsync(channel, budget).ConfigureAwait(false);

                await channel.SendAsync(ConnectNamespace, transportId, ConnectPayloadJson).ConfigureAwait(false);

                await channel.SendAsync(MediaNamespace, transportId, BuildQueueLoad(request.Tracks)).ConfigureAwait(false);
                int mediaSessionId = await ReadMediaSessionIdAsync(channel, budget).ConfigureAwait(false);

                _logger.LogInformation(
                    "Chromecast cast: playback accepted on {Host} in {ElapsedMs} ms, media session {MediaSessionId}, {Count} track(s) queued, item {ItemId}",
                    host,
                    stopwatch.ElapsedMilliseconds,
                    mediaSessionId,
                    request.Tracks.Count,
                    request.Tracks[0].ItemId.ToString("N"));

                // The socket closes here BY DESIGN: the receiver owns the queue and
                // keeps playing after the sender leaves (spike survey, Google queueing
                // docs). The tail rides per-request connections.
                channel.Close();

                if (request.FetchMore != null)
                {
                    _ = Task.Run(() => AppendTailAsync(host, request, generation), CancellationToken.None);
                }

                return CastOutcome.Launched;
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                // A LAUNCH without a QUEUE_LOAD ack leaves the receiver's app idle at
                // worst: no media session was confirmed, nothing was asked to play.
                _logger.LogWarning("Chromecast cast: budget expired on {Host} after {ElapsedMs} ms, the receiver state is unchanged (no media session confirmed)", host, stopwatch.ElapsedMilliseconds);
                return CastOutcome.Failed;
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or TimeoutException or System.Security.Authentication.AuthenticationException)
            {
                _logger.LogWarning("Chromecast cast: launch failed on {Host} after {ElapsedMs} ms: {Reason}", host, stopwatch.ElapsedMilliseconds, ex.Message);
                return CastOutcome.Failed;
            }
        }
        finally
        {
            hostLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryTransportCommandAsync(string host, CastTransportCommand command, CancellationToken budget)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        try
        {
            using IChromecastChannel channel = await _channelFactory(host, budget).ConfigureAwait(false);
            await channel.SendAsync(ConnectNamespace, ReceiverDestination, ConnectPayloadJson).ConfigureAwait(false);
            await channel.SendAsync(ReceiverNamespace, ReceiverDestination, Json(new Dictionary<string, object> { ["type"] = "GET_STATUS", ["requestId"] = NextRequestId() })).ConfigureAwait(false);

            // No app = nothing of ours is playing: false, so the caller falls through
            // to the ordinary Echo answer instead of claiming a stop that did nothing.
            // An app-less RECEIVER_STATUS throws: the outer handler turns it into the
            // logged false (the inner catch it replaces was byte-identical).
            string transportId = await ReadTransportIdAsync(channel, budget, failOnAppAbsent: true).ConfigureAwait(false);

            await channel.SendAsync(ConnectNamespace, transportId, ConnectPayloadJson).ConfigureAwait(false);
            await channel.SendAsync(MediaNamespace, transportId, Json(new Dictionary<string, object> { ["type"] = "GET_STATUS", ["requestId"] = NextRequestId() })).ConfigureAwait(false);

            // failOnEmptyStatus: the receiver's no-media-session answer is MEDIA_STATUS
            // with status:[] (spike-measured after STOP), which throws here instead of
            // burning the whole budget; the outer handler turns it into the logged false.
            int mediaSessionId = await ReadMediaSessionIdAsync(channel, budget, failOnEmptyStatus: true).ConfigureAwait(false);

            string commandType = command switch
            {
                CastTransportCommand.Stop => "STOP",
                CastTransportCommand.Pause => "PAUSE",
                _ => "PLAY",
            };
            await channel.SendAsync(MediaNamespace, transportId, Json(new Dictionary<string, object>
            {
                ["type"] = commandType,
                ["mediaSessionId"] = mediaSessionId,
                ["requestId"] = NextRequestId(),
            })).ConfigureAwait(false);
            await ReadInsertAckAsync(channel, budget).ConfigureAwait(false);
            _logger.LogInformation("Chromecast cast: {Command} executed on {Host}, media session {MediaSessionId}", commandType, host, mediaSessionId);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidOperationException or TimeoutException or System.Security.Authentication.AuthenticationException)
        {
            _logger.LogInformation("Chromecast cast: {Command} failed on {Host}: {Reason}", command, host, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// The background tail: drains the continuation pages (FetchMore) into the receiver
    /// queue with per-page short connections (the same shape every later command uses).
    /// The launch batch itself needs NO tail here: unlike the Sonos arm (which appends
    /// only the first track before Play as a SOAP-budget workaround), the Chromecast
    /// launch QUEUE_LOADs the WHOLE first batch in one call, so seeding this tail with
    /// the remaining first-batch tracks would enqueue them TWICE (the /simplify
    /// altitude round's finding 1: the Sonos premise copied into an arm that lacks it).
    /// A newer cast on the host aborts the stale tail by generation, checked again
    /// UNDER the host mutex around each insert (design section 8, the Sonos arm's
    /// per-append mutex+recheck shape: without it a stale page could append into a
    /// NEWER cast's media session between the loop-top check and the insert).
    /// </summary>
    private async Task AppendTailAsync(string host, CastRequest request, int generation)
    {
        using var cts = new CancellationTokenSource(TailTimeout);
        SemaphoreSlim hostLock = _hostLocks.GetOrAdd(host, _ => new SemaphoreSlim(1, 1));
        int added = 0;
        try
        {
            // The cancellation term is the Sonos arm's load-bearing guard: an EMPTY
            // page never reaches InsertOnePageAsync where the token would otherwise
            // bite, so without this term a source that keeps answering empty pages
            // synchronously would spin with zero cancellation observation.
            while (request.FetchMore != null && !cts.IsCancellationRequested)
            {
                List<CastTrack> pending;
                IReadOnlyList<CastTrack>? batch = await request.FetchMore(cts.Token).ConfigureAwait(false);
                if (batch is null)
                {
                    break;
                }

                // An EMPTY page is skip-me (the dispatcher's contract: the source may
                // still serve more), never the terminal null.
                pending = new List<CastTrack>(batch);
                if (pending.Count == 0)
                {
                    continue;
                }

                await InsertOnePageAsync(hostLock, host, generation, pending, cts.Token).ConfigureAwait(false);
                added += pending.Count;
            }

            if (added > 0)
            {
                _logger.LogDebug("Chromecast cast: {Added} more track(s) inserted into the queue on {Host}", added, host);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or InvalidOperationException or TimeoutException or System.Security.Authentication.AuthenticationException)
        {
            // One warning, no retry loop (design section 9, same contract as the Sonos
            // arm). The count is the ACKED pages only: a page whose insert the receiver
            // applied but whose ack was lost is not counted, so the queue may hold more
            // than this number (code-review N6).
            _logger.LogWarning(ex, "Chromecast cast: queue tail interrupted after {Added} inserted track(s) on {Host} (the failed page may also have been applied)", added, host);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Chromecast cast: queue tail failed unexpectedly after {Added} inserted track(s) on {Host}", added, host);
        }
    }

    /// <summary>
    /// One page insert: takes the host mutex and rechecks the generation UNDER it (a
    /// newer launch between the loop-top check and this insert would have replaced the
    /// media session this page is about to append into), then runs the per-request
    /// insert on a fresh short connection.
    /// </summary>
    private async Task InsertOnePageAsync(SemaphoreSlim hostLock, string host, int generation, List<CastTrack> pending, CancellationToken cancellationToken)
    {
        await hostLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_hostGenerations.TryGetValue(host, out int current) && current != generation)
            {
                throw new OperationCanceledException("a newer cast took the host");
            }

            IChromecastChannel channel = await _channelFactory(host, cancellationToken).ConfigureAwait(false);
            await using (channel.ConfigureAwait(false))
            {
                await InsertQueueItemsAsync(channel, pending, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            hostLock.Release();
        }
    }

    /// <summary>
    /// One per-request insert (the shape every post-launch command takes): reconnect,
    /// GET_STATUS for the running app's transportId, virtual CONNECT, GET_STATUS for the
    /// media session, QUEUE_INSERT appending the items at the end (the queueing
    /// protocol's insert message; no itemId on the items, no insertBefore = append,
    /// no currentItemId = the playing item is untouched), and the insert's answer
    /// READ: a refused insert must fail the tail (code-review A3), never log as
    /// success.
    /// </summary>
    private async Task InsertQueueItemsAsync(IChromecastChannel channel, IReadOnlyList<CastTrack> tracks, CancellationToken cancellationToken)
    {
        await channel.SendAsync(ConnectNamespace, ReceiverDestination, ConnectPayloadJson).ConfigureAwait(false);
        await channel.SendAsync(ReceiverNamespace, ReceiverDestination, Json(new Dictionary<string, object> { ["type"] = "GET_STATUS", ["requestId"] = NextRequestId() })).ConfigureAwait(false);
        // On the INSERT path an applications-less RECEIVER_STATUS means the media app is
        // GONE (another sender dismissed it, the receiver rebooted): aborting now beats
        // the endless 1s-slice wait that would pin the host mutex for the whole tail
        // timeout and fail every fresh cast on the host (code-review A4); the endless
        // wait stays correct after LAUNCH, where the app is still coming up.
        string transportId = await ReadTransportIdAsync(channel, cancellationToken, failOnAppAbsent: true).ConfigureAwait(false);
        await channel.SendAsync(ConnectNamespace, transportId, ConnectPayloadJson).ConfigureAwait(false);
        await channel.SendAsync(MediaNamespace, transportId, Json(new Dictionary<string, object> { ["type"] = "GET_STATUS", ["requestId"] = NextRequestId() })).ConfigureAwait(false);
        // failOnEmptyStatus: a gone session answers MEDIA_STATUS status:[] and must
        // abort the tail here (the JF-1013 worker's observation), not spin on 1s read
        // slices until the 30s tail timeout while holding the host mutex (the same
        // A4 class the transport path already fixes).
        int mediaSessionId = await ReadMediaSessionIdAsync(channel, cancellationToken, failOnEmptyStatus: true).ConfigureAwait(false);
        await channel.SendAsync(MediaNamespace, transportId, BuildQueueInsert(mediaSessionId, tracks)).ConfigureAwait(false);
        await ReadInsertAckAsync(channel, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the RECEIVER_STATUS that carries the Default Media Receiver's
    /// transportId (answers heartbeat PINGs while waiting; bounded by the budget).
    /// On the LAUNCH path an applications-less status keeps waiting (the app is coming
    /// up); on the INSERT path (<paramref name="failOnAppAbsent"/>) it aborts: the app
    /// is gone and waiting would pin the host mutex for the whole tail timeout.
    /// </summary>
    private async Task<string> ReadTransportIdAsync(IChromecastChannel channel, CancellationToken budget, bool failOnAppAbsent = false)
    {
        while (true)
        {
            CastV2Message message = await channel.ReadAsync(budget).ConfigureAwait(false);
            if (message.Namespace == ReceiverNamespace && message.PayloadJson.Contains("\"RECEIVER_STATUS\"", StringComparison.Ordinal))
            {
                using JsonDocument document = JsonDocument.Parse(message.PayloadJson);
                // A RECEIVER_STATUS without applications (the idle screen) is an answer,
                // not the one being waited for: keep waiting on the LAUNCH path only.
                if (failOnAppAbsent
                    && (!document.RootElement.TryGetProperty("status", out JsonElement statusProbe)
                        || !statusProbe.TryGetProperty("applications", out JsonElement appsProbe)
                        || appsProbe.ValueKind != JsonValueKind.Array
                        || !appsProbe.EnumerateArray().Any(a => a.TryGetProperty("appId", out JsonElement id) && id.GetString() == DefaultMediaReceiverAppId)))
                {
                    throw new InvalidOperationException("the receiver's media app is gone, the tail aborts");
                }

                if (document.RootElement.TryGetProperty("status", out JsonElement status)
                    && status.TryGetProperty("applications", out JsonElement applications)
                    && applications.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement app in applications.EnumerateArray())
                    {
                        if (app.TryGetProperty("transportId", out JsonElement transport)
                            && app.TryGetProperty("appId", out JsonElement appId)
                            && appId.GetString() == DefaultMediaReceiverAppId
                            && !string.IsNullOrEmpty(transport.GetString()))
                        {
                            return transport.GetString()!;
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Waits for the MEDIA_STATUS carrying a media session id (the QUEUE_LOAD ack).
    /// A LOAD_FAILED answer is an explicit failure (named in the exception, no payload
    /// logged).
    /// </summary>
    private async Task<int> ReadMediaSessionIdAsync(IChromecastChannel channel, CancellationToken budget, bool failOnEmptyStatus = false)
    {
        while (true)
        {
            CastV2Message message = await channel.ReadAsync(budget).ConfigureAwait(false);
            if (message.Namespace != MediaNamespace)
            {
                continue;
            }

            if (message.PayloadJson.Contains("\"LOAD_FAILED\"", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("the receiver refused the queue load (LOAD_FAILED)");
            }

            // An INVALID_REQUEST answer to the GET_STATUS is the same gone-session class
            // as the empty status (code-review P1): on the failOnEmptyStatus paths it
            // must abort now, never spin on read slices until the caller's timeout.
            if (failOnEmptyStatus && message.PayloadJson.Contains("\"INVALID_REQUEST\"", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("the receiver refused the media status request");
            }

            if (message.PayloadJson.Contains("\"MEDIA_STATUS\"", StringComparison.Ordinal))
            {
                using JsonDocument document = JsonDocument.Parse(message.PayloadJson);
                // The empty status array (status:[]) is the receiver's "no media
                // session" answer: an answer, not the ack being waited for.
                if (document.RootElement.TryGetProperty("status", out JsonElement statuses)
                    && statuses.ValueKind == JsonValueKind.Array)
                {
                    if (failOnEmptyStatus && statuses.GetArrayLength() == 0)
                    {
                        throw new InvalidOperationException("the receiver has no media session");
                    }

                    foreach (JsonElement status in statuses.EnumerateArray())
                    {
                        if (status.TryGetProperty("mediaSessionId", out JsonElement id)
                            && id.ValueKind == JsonValueKind.Number
                            && id.TryGetInt32(out int sessionId))
                        {
                            return sessionId;
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The ONE media-item projection both queue payloads share (a metadata field lands
    /// once, not twice): a track as the receiver's TRACK_METADATA item shape. autoplay
    /// is true for BOTH payloads: it means "play when the item becomes current" (the
    /// QueueItem contract), so it starts the QUEUE_LOAD batch AND lets the queue advance
    /// into tail items; false on inserted items would stall playback at the first tail
    /// track, and no itemId is ever set (the receiver assigns it; a set itemId on an
    /// insert is an INVALID_PARAMS refusal, the JF-1013 probe's exact reply).
    /// </summary>
    private static Dictionary<string, object> BuildQueueItem(CastTrack track)
        => new()
        {
            ["autoplay"] = true,
            ["media"] = new Dictionary<string, object>
            {
                ["contentId"] = track.Url,
                ["streamType"] = "BUFFERED",
                ["metadata"] = new Dictionary<string, object>
                {
                    ["metadataType"] = 3, // TRACK_METADATA
                    ["title"] = track.Title,
                    ["artist"] = track.Artist ?? string.Empty,
                    ["albumName"] = track.Album ?? string.Empty,
                },
            },
        };

    /// <summary>
    /// Reads the QUEUE_INSERT's answer on the media namespace: a MEDIA_STATUS is the
    /// ack (the receiver also broadcasts a QUEUE_CHANGE frame first, which this loop
    /// steps over), an INVALID_REQUEST means the receiver refused the insert, which
    /// must fail the tail instead of being logged as an insert (code-review A3).
    /// </summary>
    private async Task ReadInsertAckAsync(IChromecastChannel channel, CancellationToken budget)
    {
        while (true)
        {
            CastV2Message message = await channel.ReadAsync(budget).ConfigureAwait(false);
            if (message.Namespace != MediaNamespace)
            {
                continue;
            }

            if (message.PayloadJson.Contains("\"INVALID_REQUEST\"", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("the receiver refused the queue insert (INVALID_REQUEST)");
            }

            if (message.PayloadJson.Contains("\"MEDIA_STATUS\"", StringComparison.Ordinal))
            {
                return;
            }
        }
    }

    /// <summary>Builds the QUEUE_LOAD payload: the whole batch, autoplay, no repeat.</summary>
    internal static string BuildQueueLoad(IReadOnlyList<CastTrack> tracks)
        => Json(new Dictionary<string, object>
        {
            ["type"] = "QUEUE_LOAD",
            ["requestId"] = NextRequestId(),
            ["items"] = tracks.Select(BuildQueueItem),
            ["repeatMode"] = "REPEAT_OFF",
            ["startIndex"] = 0,
        });

    /// <summary>
    /// Builds the QUEUE_INSERT payload that appends items at the end of the live queue:
    /// the queueing protocol's insert message (QueueInsertRequestData; items carry NO
    /// itemId, the absent insertBefore appends at the end, the absent currentItemId
    /// leaves the playing item untouched). QUEUE_UPDATE+items must NOT be used here: it
    /// is the update-existing-items message, which the receiver refuses with
    /// INVALID_REQUEST/INVALID_PARAMS after a variable number of tolerated pages (the
    /// JF-1013 live defect; same-session QUEUE_INSERT accepted where it refused,
    /// live-probed 2026-12-08).
    /// </summary>
    internal static string BuildQueueInsert(int mediaSessionId, IReadOnlyList<CastTrack> tracks)
        => Json(new Dictionary<string, object>
        {
            ["type"] = "QUEUE_INSERT",
            ["requestId"] = NextRequestId(),
            ["mediaSessionId"] = mediaSessionId,
            ["items"] = tracks.Select(BuildQueueItem),
        });

    private static int _requestSeed;

    private static int NextRequestId() => Interlocked.Increment(ref _requestSeed);

    private static string Json(object payload) => JsonSerializer.Serialize(payload);

    /// <summary>
    /// Normalizes a configured cast host to the dial endpoint "host:8009" shape: the
    /// scheme-bearing and empty shapes are refused with a clear message (the same
    /// host-shape discipline as the Sonos arm; the config PATCH enforces it at save
    /// time, this guard keeps a hand-edited row from dying as a bare parse failure).
    /// A host already naming a port is honored verbatim.
    /// </summary>
    /// <param name="host">The configured receiver host.</param>
    /// <returns>The dial target "host[:port]".</returns>
    internal static string DialTarget(string host)
    {
        string trimmed = host.Trim();
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException("the Chromecast cast host is empty");
        }

        // The ONE scheme-bearing-host definition (the same helper the config PATCH
        // calls), so the save gate and this dial guard cannot drift.
        if (SonosCastTarget.IsSchemeBearingHost(trimmed))
        {
            throw new InvalidOperationException($"the Chromecast cast host '{trimmed}' carries a URL scheme; configure the bare host (IP, name, or host:port)");
        }

        if (trimmed.StartsWith('['))
        {
            return trimmed.EndsWith(']') ? $"{trimmed}:{CastPort}" : trimmed;
        }

        int colons = trimmed.Count(c => c == ':');
        if (colons > 1)
        {
            // A bare IPv6 literal: bracket before the port is appended (the same shape
            // as the Sonos arm's ControlBase; unbracketed it would parse as host ":"
            // port "1" and die as a confusing DNS failure).
            return $"[{trimmed}]:{CastPort}";
        }

        if (colons == 1)
        {
            // A host:port shape: the port must be numeric, here rather than at the later
            // int.Parse (whose FormatException would bypass the launch failure mapping
            // and surface as a generic dispatcher fault, code-review A8).
            string portPart = trimmed[(trimmed.LastIndexOf(':') + 1)..];
            if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                throw new InvalidOperationException($"the Chromecast cast host '{trimmed}' names a non-numeric port; configure host:port with a number");
            }

            return trimmed;
        }

        return trimmed + ":" + CastPort.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>One CASTV2 connection (the test seam; the production implementation rides TLS).</summary>
    internal interface IChromecastChannel : IAsyncDisposable, IDisposable
    {
        /// <summary>Sends one frame.</summary>
        /// <param name="namespace">The protocol namespace.</param>
        /// <param name="destinationId">The destination (receiver-0 or a transportId).</param>
        /// <param name="payloadJson">The JSON payload.</param>
        Task SendAsync(string @namespace, string destinationId, string payloadJson);

        /// <summary>
        /// Reads the next frame, answering the receiver's heartbeat PING with PONG while
        /// waiting (the receiver closes the socket after ~5s of unanswered PINGs; spike
        /// fact, the two probe iterations that died exactly there).
        /// </summary>
        /// <param name="cancellationToken">Bounds the wait.</param>
        /// <returns>The next frame that is not a heartbeat PING handled here.</returns>
        Task<CastV2Message> ReadAsync(CancellationToken cancellationToken);

        /// <summary>Closes the connection (the launch path closes deliberately once the queue is accepted).</summary>
        void Close();
    }

    /// <summary>The production channel: TCP + TLS to the receiver's 8009, framed reads/writes.</summary>
    internal sealed class TlsChannel : IChromecastChannel
    {
        private readonly TcpClient _tcp;
        private readonly SslStream _tls;
        private readonly byte[] _readBuffer = new byte[64 * 1024];
        /// <summary>The framed bytes read so far, [0.._pendingLength): a flat array, not a List, so a
        /// partial frame costs one span copy per TCP read and a decode attempt costs none.</summary>
        private byte[] _pending = new byte[16 * 1024];
        private int _pendingLength;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly string _sourceId = "sender-" + Guid.NewGuid().ToString("N")[..8];

        private TlsChannel(TcpClient tcp, SslStream tls)
        {
            _tcp = tcp;
            _tls = tls;
        }

        /// <summary>
        /// Connects to the receiver. The receiver presents a SELF-SIGNED certificate
        /// (no CA signs it); it is accepted for this cast endpoint only. Pinning is
        /// deliberately out of scope for tier A (the spike verdict's restricted shape):
        /// the connection is plain TCP+TLS to a configured LAN host, the payload it
        /// carries is public URL text, and the risk named in the spike report is the
        /// token riding the URL, which the short-TTL cast mint bounds (fact d).
        /// </summary>
        /// <param name="host">The receiver host (IP or name).</param>
        /// <param name="cancellationToken">Bounds the connect and handshake.</param>
        /// <returns>The connected channel.</returns>
        public static async Task<IChromecastChannel> ConnectAsync(string host, CancellationToken cancellationToken)
        {
            string target = DialTarget(host);
            int colon = target.LastIndexOf(':');
            string hostPart = target[..colon];
            int port = int.Parse(target[(colon + 1)..], CultureInfo.InvariantCulture);

            var tcp = new TcpClient();
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connect.CancelAfter(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync(hostPart, port, connect.Token).ConfigureAwait(false);

            var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshake.CancelAfter(TimeSpan.FromSeconds(2));
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = hostPart,
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.None,
                    // CA5359 suppressed: the receiver presents a self-signed certificate
                    // (no CA signs a Chromecast); accepting it for this configured LAN
                    // endpoint is the documented tier A decision (see the class remarks),
                    // and the exposure the analyzer worries about (a MITM standing in for
                    // the speaker) yields at worst a stream URL the attacker could also
                    // sniff; the token bound is CastTokenTtl.
#pragma warning disable CA5359 // Do not disable server certificate validation
                    RemoteCertificateValidationCallback = AcceptReceiverCertificate,
#pragma warning restore CA5359
                },
                handshake.Token).ConfigureAwait(false);
            return new TlsChannel(tcp, tls);
        }

        private static bool AcceptReceiverCertificate(object sender, X509Certificate? certificate, X509Chain? chain, System.Net.Security.SslPolicyErrors errors)
            => true;

        /// <inheritdoc />
        public async Task SendAsync(string @namespace, string destinationId, string payloadJson)
        {
            byte[] frame = CastV2Codec.Encode(_sourceId, destinationId, @namespace, payloadJson);
            // Writes are BOUNDED exactly like reads and the handshake: a receiver that
            // completes TLS then stops reading (or a hostile endpoint at the configured
            // host) must fail the cast, never pin the Alexa request and the host mutex
            // for the OS TCP timeout (minutes); a QUEUE_LOAD is ~15-25KB, milliseconds
            // on a LAN, so the cap never bites a healthy receiver (code-review A1).
            using var write = new CancellationTokenSource(WriteTimeout);
            await _writeLock.WaitAsync(write.Token).ConfigureAwait(false);
            try
            {
                await _tls.WriteAsync(frame, write.Token).ConfigureAwait(false);
                await _tls.FlushAsync(write.Token).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <inheritdoc />
        public async Task<CastV2Message> ReadAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                // The sane-length bound fires at the HEADER, before a single body byte
                // is buffered: a hostile declared length must throw here, not after
                // the pending buffer has doubled its way toward it (code-review A2).
                if (_pendingLength >= 4)
                {
                    uint declaredHeader = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(_pending.AsSpan(0, 4));
                    if (declaredHeader > CastV2Codec.MaxFrameBytes)
                    {
                        throw new InvalidOperationException($"CASTV2 frame declares {declaredHeader} bytes, over the {CastV2Codec.MaxFrameBytes} sane bound");
                    }
                }

                // Decode straight off the pending span (no copy per attempt: the old
                // ToArray re-copied the whole buffer every idle tick and every partial
                // read), and only when a full frame can possibly be buffered.
                if (_pendingLength >= 4
                    && _pendingLength >= 4 + System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(_pending.AsSpan(0, 4))
                    && CastV2Codec.TryDecode(_pending.AsSpan(0, _pendingLength), out int consumed, out CastV2Message message))
                {
                    _pendingLength -= consumed;
                    Buffer.BlockCopy(_pending, consumed, _pending, 0, _pendingLength);
                    if (message.Namespace == HeartbeatNamespace && message.PayloadJson.Contains("\"PING\"", StringComparison.Ordinal))
                    {
                        await SendAsync(HeartbeatNamespace, ReceiverDestination, PongPayloadJson).ConfigureAwait(false);
                        continue;
                    }

                    return message;
                }

                using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                read.CancelAfter(ReadTimeout);
                int received;
                try
                {
                    received = await _tls.ReadAsync(_readBuffer, read.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The ReadTimeout slice elapsed with no bytes: loop and retry until
                    // the caller's own token (the budget) decides the wait is over.
                    continue;
                }

                if (received == 0)
                {
                    throw new IOException("the receiver closed the CASTV2 connection");
                }

                if (_pendingLength + received > _pending.Length)
                {
                    int doubled = Math.Max(_pending.Length * 2, _pendingLength + received);
                    var grown = new byte[doubled];
                    Buffer.BlockCopy(_pending, 0, grown, 0, _pendingLength);
                    _pending = grown;
                }

                Buffer.BlockCopy(_readBuffer, 0, _pending, _pendingLength, received);
                _pendingLength += received;
            }
        }

        /// <inheritdoc />
        public void Close()
        {
            try
            {
                _tls.Close();
                _tcp.Close();
            }
            catch (IOException)
            {
                // Closing twice or after a peer reset is not a launch outcome.
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Close();
            _writeLock.Dispose();
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
