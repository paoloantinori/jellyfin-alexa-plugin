using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The Sonos cast target (JF-923.5 tier A): pushes tracks into a Sonos speaker's native
/// queue over its UPnP AVTransport service (port 1400, the protocol the Sonos app and
/// SoCo use) and starts playback from the first one. SOAP engine ported from
/// Tergin87/jellyfin-alexa-plugin@5ea6d467 (escaping, parsing, payload builders); the
/// launch ordering is THIS design's non-destructive sequence (design section 7), and the
/// response-derived position plumbing plus <c>RemoveTrackRangeFromQueue</c> are NEW
/// device-untested wire surface the fork's engine never used.
/// </summary>
/// <remarks>
/// Launch sequence (design section 7, non-destructive by construction):
/// 1. read the player's UDN (reachability probe, cached per host, 1h TTL);
/// 2. <c>AddURIToQueue</c> the FIRST TRACK appended to the end of the existing queue
///    (the fork's proven shape: one append before Play keeps the launch well inside the
///    cast budget; the rest of the first batch and the remaining pages ride the tail),
///    with every downstream position derived from the append RESPONSE
///    (<c>FirstTrackNumberEnqueued</c>, <c>NewUpdateID</c>), never from a queue-length
///    pre-read;
/// 3. <c>SetAVTransportURI</c> to <c>x-rincon-queue:{UDN}#0</c>, <c>Seek TRACK_NR</c> the
///    response's first-track number, <c>Play</c>. Nothing before this step touched the
///    speaker's content, so a failure up to here leaves AT MOST ONE unacknowledged row
///    (an append whose response was lost), cleaned by the next cast's prefix removal,
///    and loses nothing audible;
/// 4. after Play succeeds, remove the OLD prefix rows with
///    <c>RemoveTrackRangeFromQueue</c> (StartIndex 1, count = first-1, the response's
///    UpdateID); failure here is cosmetic (stale rows sit ahead until the next cast);
/// 5. the remaining tracks append in the background under the host's generation token
///    (a newer cast on the host aborts the stale tail, design section 8).
/// On ANY failure before Play the outcome is <see cref="CastOutcome.Failed"/>, so the
/// caller returns the original AudioPlayer response unchanged. Logging names host and
/// item ids ONLY, never URLs and never SOAP bodies (they carry the stream token,
/// design section 1 R2-F12).
/// </remarks>
public sealed class SonosCastTarget : ICastTarget
{
    private const string AvTransportService = "urn:schemas-upnp-org:service:AVTransport:1";
    private const string AvTransportControlPath = "/MediaRenderer/AVTransport/Control";
    private const string DeviceDescriptionPath = "/xml/device_description.xml";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TailTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UdnCacheTtl = TimeSpan.FromHours(1);
    private static readonly Regex UdnPattern = new("<UDN>\\s*uuid:([^<\\s]+)\\s*</UDN>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The TargetKind value this arm owns (null or empty mean Sonos too, for pre-kind config rows).</summary>
    public const string TargetKindSonos = "sonos";

    /// <summary>The named HttpClient the factory serves this target's SOAP calls from (Registrator).</summary>
    public const string HttpClientName = "AlexaSkillSonosCast";

    private readonly Func<HttpClient> _httpClientFactory;
    private readonly ILogger<SonosCastTarget> _logger;
    private readonly ConcurrentDictionary<string, (string Udn, DateTime FetchedUtc)> _udnByHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _hostLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _hostGenerations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="SonosCastTarget"/> class. The client
    /// comes from the FACTORY per call, not held: a singleton pinning one HttpClient
    /// forever defeats the factory's handler rotation, so a speaker whose IP changes
    /// after a DHCP renewal would stay pinned to the dead endpoint until restart
    /// (code-review F4). Every call builds its own absolute Uri, so no BaseAddress
    /// mutation ever happens.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory serving <see cref="HttpClientName"/>.</param>
    /// <param name="logger">The logger.</param>
    public SonosCastTarget(System.Net.Http.IHttpClientFactory httpClientFactory, ILogger<SonosCastTarget> logger)
    {
        _httpClientFactory = () => httpClientFactory.CreateClient(HttpClientName);
        _logger = logger;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SonosCastTarget"/> class with a fixed
    /// client instead of the factory: the test seam (the fake-AVTransport listener tests
    /// drive a plain HttpClient).
    /// </summary>
    /// <param name="httpClient">The HTTP client to use for every SOAP call.</param>
    /// <param name="logger">The logger.</param>
    internal SonosCastTarget(HttpClient httpClient, ILogger<SonosCastTarget> logger)
    {
        _httpClientFactory = () => httpClient;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool Matches(CastTargetBinding binding)
        => string.IsNullOrEmpty(binding?.TargetKind)
            || string.Equals(binding.TargetKind, TargetKindSonos, StringComparison.OrdinalIgnoreCase);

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
            // The wait itself ate the budget (a concurrent launch or tail append holds
            // the host mutex): nothing was sent to the speaker, so Failed is the honest
            // triage outcome, not an exception out of the target (code-review: the
            // wait sat outside the failure mapping, so budget expiry here threw).
            _logger.LogWarning("Sonos cast: budget expired on {Host} while waiting for the host mutex, nothing was sent to the speaker", host);
            return CastOutcome.Failed;
        }

        try
        {
            // Design section 8: the launch sequence holds the per-host mutex for its WHOLE
            // duration and bumps the generation under it, so a concurrent tail append on
            // the same host sees a newer generation and aborts before its next append.
            int generation = _hostGenerations.AddOrUpdate(host, 1, (_, old) => old + 1);

            var stopwatch = Stopwatch.StartNew();
            try
            {
                // Step 1: reachability probe + UDN (cached per host, 1h TTL).
                string udn = await GetUdnAsync(host, budget).ConfigureAwait(false);

                // Step 2: append ONLY the first track before Play (the fork's proven
                // shape): one append keeps the launch inside the cast budget regardless
                // of batch size, and every downstream position comes from THIS response,
                // never a queue-length read (the insertion position must be explicit in
                // non-shuffle mode and the speaker reports where the row actually
                // landed). The rest of the batch rides the tail.
                string body = await AddToQueueAsync(host, request.Tracks[0], budget).ConfigureAwait(false);
                AppendResponse parsed = ParseAppendResponse(body);
                if (parsed.FirstTrackNumberEnqueued <= 0)
                {
                    // Without the response numbers the seek target and the prefix removal
                    // would be guesses, and a guessed seek can start the WRONG row. No
                    // row number is known, so no cleanup is attempted (a guessed number
                    // could delete a user row); an append whose response was lost leaves
                    // AT MOST ONE unacknowledged row, cleaned by the next cast's prefix
                    // removal.
                    throw new InvalidOperationException($"Sonos AddURIToQueue on {host} returned no FirstTrackNumberEnqueued");
                }

                int firstTrackNumber = parsed.FirstTrackNumberEnqueued;
                int pendingUpdateId = parsed.NewUpdateID;

                // Step 3: the first content-affecting steps. A failure in here leaves the
                // speaker on its current source in the worst case, the old queue intact
                // and at most the one appended row ahead of it.
                await InvokeAsync(
                    host,
                    "SetAVTransportURI",
                    new[] { Arg("InstanceID", "0"), Arg("CurrentURI", QueueUri(udn)), Arg("CurrentURIMetaData", string.Empty) },
                    budget).ConfigureAwait(false);
                await InvokeAsync(
                    host,
                    "Seek",
                    new[] { Arg("InstanceID", "0"), Arg("Unit", "TRACK_NR"), Arg("Target", firstTrackNumber.ToString(CultureInfo.InvariantCulture)) },
                    budget).ConfigureAwait(false);
                await InvokeAsync(host, "Play", new[] { Arg("InstanceID", "0"), Arg("Speed", "1") }, budget).ConfigureAwait(false);

                _logger.LogInformation(
                    "Sonos cast: playback started on {Host} in {ElapsedMs} ms, queue row {FirstTrack}, {Count} track(s) in flight, item {ItemId}",
                    host,
                    stopwatch.ElapsedMilliseconds,
                    firstTrackNumber,
                    request.Tracks.Count,
                    request.Tracks[0].ItemId.ToString("N"));

                // Step 4 (after Play succeeds): remove the OLD prefix rows so the cast
                // queue becomes rows 1..N. Cosmetic on failure: stale rows sit ahead of
                // the cast queue until the next cast cleans them, the audio is correct.
                if (firstTrackNumber > 1)
                {
                    await BestEffortRemovePrefixAsync(host, firstTrackNumber, pendingUpdateId, budget).ConfigureAwait(false);
                }

                // Step 5: background continuation (design sections 8+9). The tail carries
                // this launch's generation and re-takes the host mutex per append, so a
                // newer cast on the host aborts it cleanly.
                if (request.Tracks.Count > 1 || request.FetchMore != null)
                {
                    _ = Task.Run(() => AppendTailAsync(host, request, generation), CancellationToken.None);
                }

                return CastOutcome.Launched;
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                // One append ran at most, so at most one unacknowledged row can sit in
                // the queue (cleaned by the next cast's prefix removal); everything the
                // speaker already had is intact and its playback never changed.
                _logger.LogWarning("Sonos cast: budget expired on {Host} after {ElapsedMs} ms, the speaker's existing queue and playback are intact", host, stopwatch.ElapsedMilliseconds);
                return CastOutcome.Failed;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or UriFormatException)
            {
                _logger.LogWarning("Sonos cast: launch failed on {Host} after {ElapsedMs} ms, the speaker's existing queue and playback are intact: {Reason}", host, stopwatch.ElapsedMilliseconds, ex.Message);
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
            // State probe (code-review A2): commanding a speaker that is not playing
            // OUR stream would "succeed" against a stale or foreign queue and claim the
            // word; the transport state must show PLAYING/PAUSED_PLAYBACK (something
            // actively on) before any command runs, mirroring the Chromecast arm's
            // app+session gates.
            string info = await InvokeAsync(host, "GetTransportInfo", new[] { Arg("InstanceID", "0") }, budget).ConfigureAwait(false);
            string? state = ParseSoapValue(info, "CurrentTransportState");
            if (!string.Equals(state, "PLAYING", StringComparison.Ordinal) && !string.Equals(state, "PAUSED_PLAYBACK", StringComparison.Ordinal))
            {
                _logger.LogDebug("Sonos cast: no active transport on {Host} (state {State}), the command falls through", host, state ?? "unparsed");
                return false;
            }

            string action = command switch
            {
                CastTransportCommand.Stop => "Stop",
                CastTransportCommand.Pause => "Pause",
                _ => "Play",
            };
            await InvokeAsync(
                host,
                action,
                command == CastTransportCommand.Resume
                    ? new[] { Arg("InstanceID", "0"), Arg("Speed", "1") }
                    : new[] { Arg("InstanceID", "0") },
                budget).ConfigureAwait(false);

            _logger.LogInformation("Sonos cast: {Action} executed on {Host}", action, host);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or InvalidOperationException or UriFormatException)
        {
            _logger.LogInformation("Sonos cast: {Command} failed on {Host}: {Reason}", command, host, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Builds the MIME type a Jellyfin container string maps to, for the DIDL resource the
    /// speaker reads before fetching the stream (ported verbatim from the fork).
    /// </summary>
    /// <param name="container">Jellyfin's item container (possibly a comma list such as "mov,mp4,m4a,3gp,3g2,mj2").</param>
    /// <returns>The MIME type; audio/mpeg when the container is unknown.</returns>
    internal static string MimeTypeForContainer(string? container)
    {
        if (string.IsNullOrWhiteSpace(container))
        {
            return "audio/mpeg";
        }

        string[] parts = container.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "mp3": return "audio/mpeg";
                case "m4a":
                case "m4b":
                case "mp4":
                case "aac": return "audio/mp4";
                case "flac": return "audio/flac";
                case "ogg":
                case "oga":
                case "opus": return "audio/ogg";
                case "wav": return "audio/wav";
                case "aiff":
                case "aif": return "audio/aiff";
                case "wma": return "audio/x-ms-wma";
            }
        }

        return "audio/mpeg";
    }

    /// <summary>
    /// Builds the queue URI of a player from its UDN (the <c>RINCON_...</c> id). Ported.
    /// </summary>
    /// <param name="udn">The player's UDN without the <c>uuid:</c> prefix.</param>
    /// <returns>The <c>x-rincon-queue</c> URI.</returns>
    internal static string QueueUri(string udn) => $"x-rincon-queue:{udn}#0";

    /// <summary>
    /// Extracts the UDN from a Sonos device description document. Ported.
    /// </summary>
    /// <param name="deviceDescriptionXml">The <c>/xml/device_description.xml</c> body.</param>
    /// <returns>The UDN without the <c>uuid:</c> prefix, or null when absent.</returns>
    internal static string? ParseUdn(string deviceDescriptionXml)
    {
        Match match = UdnPattern.Match(deviceDescriptionXml ?? string.Empty);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// Parses the append response into the two numbers the launch path consumes (NEW wire
    /// surface, design section 7): the 1-based queue row the batch's first track took (the
    /// Seek target and the prefix-removal width derive from it) and the queue mutation id
    /// the prefix removal must carry. Malformed or missing values give 0 (the caller
    /// treats a non-positive first-track number as a failed append).
    /// </summary>
    /// <param name="appendResponseBody">The <c>AddURIToQueue</c> SOAP response body.</param>
    /// <returns>The parsed response values.</returns>
    internal static AppendResponse ParseAppendResponse(string appendResponseBody)
        => new(
            ParseSoapInt(appendResponseBody, "FirstTrackNumberEnqueued"),
            ParseSoapInt(appendResponseBody, "NewUpdateID"));

    /// <summary>
    /// The two numbers one <c>AddURIToQueue</c> response the launch path consumes (NEW
    /// wire surface, design section 7).
    /// </summary>
    /// <param name="FirstTrackNumberEnqueued">The 1-based queue row the appended batch's first track took (0 when unparsed).</param>
    /// <param name="NewUpdateID">The queue mutation id the follow-up <c>RemoveTrackRangeFromQueue</c> must carry (0 when unparsed).</param>
    internal sealed record AppendResponse(int FirstTrackNumberEnqueued, int NewUpdateID);

    /// <summary>
    /// Builds the DIDL-Lite metadata of a track: title, artist, album, duration (duration
    /// ADDED over the fork, design section 11), no art (the fork emitted
    /// <c>upnp:albumArtURI</c>; art would have to ride the token-gated image proxy route,
    /// never a raw URL). Ported from the fork's builder minus the art element.
    /// </summary>
    /// <param name="track">The track.</param>
    /// <returns>The DIDL-Lite document (unescaped; the SOAP builder escapes it as an argument).</returns>
    internal static string BuildDidlMetadata(CastTrack track)
    {
        var sb = new StringBuilder();
        sb.Append("<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns:r=\"urn:schemas-rinconnetworks-com:metadata-1-0/\" xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\">");
        // A unique id per row: with every item named "-1" the Sonos app's queue view
        // rendered anonymous lines although the stored metadata was complete (fork note).
        sb.Append("<item id=\"").Append(SecurityElement.Escape(track.ItemId.ToString("N"))).Append("\" parentID=\"-1\" restricted=\"true\">");
        string resAttrs = track.Duration is { } duration ? string.Format(CultureInfo.InvariantCulture, " duration=\"{0}\"", FormatHms(duration)) : string.Empty;
        sb.Append("<res protocolInfo=\"http-get:*:").Append(SecurityElement.Escape(MimeTypeForContainer(track.Container))).Append(":*\"").Append(resAttrs).Append('>')
            .Append(SecurityElement.Escape(track.Url)).Append("</res>");
        sb.Append("<dc:title>").Append(SecurityElement.Escape(track.Title)).Append("</dc:title>");
        if (!string.IsNullOrEmpty(track.Artist))
        {
            sb.Append("<dc:creator>").Append(SecurityElement.Escape(track.Artist)).Append("</dc:creator>");
        }

        if (!string.IsNullOrEmpty(track.Album))
        {
            sb.Append("<upnp:album>").Append(SecurityElement.Escape(track.Album)).Append("</upnp:album>");
        }

        sb.Append("<upnp:class>object.item.audioItem.musicTrack</upnp:class>");
        // Sonos reads the title/artist of a plain http item only when the item names
        // its owning service; RINCON_AssociatedZPUDN is the local-player marker every
        // controller library (SoCo, node-sonos) sends for such items (fork note).
        sb.Append("<desc id=\"cdudn\" nameSpace=\"urn:schemas-rinconnetworks-com:metadata-1-0/\">RINCON_AssociatedZPUDN</desc>");
        sb.Append("</item></DIDL-Lite>");
        return sb.ToString();
    }

    /// <summary>
    /// Builds the SOAP envelope of an AVTransport action. Ported.
    /// </summary>
    /// <param name="action">The action name (e.g. <c>Play</c>).</param>
    /// <param name="arguments">The ordered arguments; values are XML-escaped here.</param>
    /// <returns>The SOAP request body.</returns>
    internal static string BuildSoapEnvelope(string action, IReadOnlyList<KeyValuePair<string, string>> arguments)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\"?>");
        sb.Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>");
        sb.Append("<u:").Append(action).Append(" xmlns:u=\"").Append(AvTransportService).Append("\">");
        foreach (KeyValuePair<string, string> argument in arguments)
        {
            sb.Append('<').Append(argument.Key).Append('>').Append(SecurityElement.Escape(argument.Value)).Append("</").Append(argument.Key).Append('>');
        }

        sb.Append("</u:").Append(action).Append("></s:Body></s:Envelope>");
        return sb.ToString();
    }

    /// <summary>
    /// Reads the text of one element of a SOAP response (the first occurrence). Ported.
    /// </summary>
    /// <param name="body">The response body.</param>
    /// <param name="element">The element name.</param>
    /// <returns>The raw (still XML-escaped) text, or null when absent.</returns>
    internal static string? ParseSoapValue(string body, string element)
    {
        Match match = Regex.Match(body ?? string.Empty, $"<{element}>(.*?)</{element}>", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// Formats a duration as the UPnP res <c>duration</c> attribute expects
    /// (<c>H:MM:SS</c>, sub-second values rounded). Thin wrapper over the ONE
    /// shared core (<see cref="Util.DurationText.Hms"/>, JF-1005): DIDL always
    /// shows the hours field.
    /// </summary>
    /// <param name="duration">The duration.</param>
    /// <returns>The <c>H:MM:SS</c> text.</returns>
    internal static string FormatHms(TimeSpan duration)
        => Util.DurationText.Hms(duration);

    /// <summary>
    /// Step 4's best-effort prefix removal: <c>RemoveTrackRangeFromQueue</c> of the OLD
    /// rows 1..firstTrackNumber-1, carrying the append response's UpdateID. Failure is
    /// cosmetic (stale rows sit ahead until the next cast cleans them; the audio is
    /// correct), so every failure family is swallowed with one log line, no retry.
    /// </summary>
    private async Task BestEffortRemovePrefixAsync(string host, int firstTrackNumber, int updateId, CancellationToken budget)
    {
        try
        {
            await InvokeAsync(
                host,
                "RemoveTrackRangeFromQueue",
                new[]
                {
                    Arg("InstanceID", "0"),
                    Arg("UpdateID", updateId.ToString(CultureInfo.InvariantCulture)),
                    Arg("StartingIndex", "1"),
                    Arg("NumberOfTracks", (firstTrackNumber - 1).ToString(CultureInfo.InvariantCulture)),
                },
                budget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            _logger.LogDebug("Sonos cast: prefix cleanup on {Host} skipped, cast budget exhausted", host);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or UriFormatException)
        {
            _logger.LogWarning("Sonos cast: prefix cleanup failed on {Host} (cosmetic, stale rows sit ahead until the next cast): {Reason}", host, ex.Message);
        }
    }

    private async Task AppendTailAsync(string host, CastRequest request, int generation)
    {
        using var cts = new CancellationTokenSource(TailTimeout);
        int added = 0;
        SemaphoreSlim hostLock = _hostLocks.GetOrAdd(host, _ => new SemaphoreSlim(1, 1));
        try
        {
            for (int i = 1; i < request.Tracks.Count; i++)
            {
                await AppendOneAsync(hostLock, host, generation, request.Tracks[i], cts.Token).ConfigureAwait(false);
                added++;
            }

            // The progressive queue only materializes its first page at launch (the rest
            // normally arrive on PlaybackNearlyFinished, which a cast never receives):
            // drain the remaining pages here so the speaker holds the whole queue. NULL
            // is the terminal signal; an EMPTY page is skip-me (an overflow page whose
            // ids all resolved to nothing): the source may still serve more, so the
            // loop asks again instead of truncating the queue. The token bound on the
            // loop keeps a source that keeps answering empty pages from spinning past
            // the tail timeout (an empty page never reaches AppendOneAsync, where the
            // token and the generation check would otherwise bite).
            if (request.FetchMore != null)
            {
                while (!cts.IsCancellationRequested)
                {
                    IReadOnlyList<CastTrack>? batch = await request.FetchMore(cts.Token).ConfigureAwait(false);
                    if (batch is null)
                    {
                        break;
                    }

                    foreach (CastTrack track in batch)
                    {
                        await AppendOneAsync(hostLock, host, generation, track, cts.Token).ConfigureAwait(false);
                        added++;
                    }
                }
            }

            if (added > 0)
            {
                _logger.LogDebug("Sonos cast: {Added} more track(s) appended to the queue on {Host}", added, host);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or InvalidOperationException or UriFormatException)
        {
            // One warning, no retry loop (design section 9).
            _logger.LogWarning(ex, "Sonos cast: queue tail interrupted after {Added} appended track(s) on {Host}", added, host);
        }
        catch (Exception ex)
        {
            // The tail is fire-and-forget: an unexpected exception type must still leave
            // the one triage line the design's contract promises, not vanish unobserved
            // (code-review F3).
            _logger.LogWarning(ex, "Sonos cast: queue tail failed unexpectedly after {Added} appended track(s) on {Host}", added, host);
        }
    }

    /// <summary>
    /// One background tail append: takes the host mutex per append and checks the
    /// generation BEFORE the append, so a newer cast on the host aborts this stale tail
    /// cleanly (design section 8; with response-derived positions holding the mutex per
    /// append keeps another cast's batch positions valid against this tail's writes).
    /// </summary>
    private async Task AppendOneAsync(SemaphoreSlim hostLock, string host, int generation, CastTrack track, CancellationToken cancellationToken)
    {
        if (_hostGenerations.TryGetValue(host, out int current) && current != generation)
        {
            throw new OperationCanceledException("a newer cast took the host");
        }

        await hostLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_hostGenerations.TryGetValue(host, out int rechecked) && rechecked != generation)
            {
                throw new OperationCanceledException("a newer cast took the host");
            }

            await AddToQueueAsync(host, track, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            hostLock.Release();
        }
    }

    private async Task<string> AddToQueueAsync(string host, CastTrack track, CancellationToken cancellationToken)
    {
        return await InvokeAsync(
            host,
            "AddURIToQueue",
            new[]
            {
                Arg("InstanceID", "0"),
                Arg("EnqueuedURI", track.Url),
                Arg("EnqueuedURIMetaData", BuildDidlMetadata(track)),
                // 0 = append (the design's non-destructive ordering appends at the END).
                Arg("DesiredFirstTrackNumberEnqueued", "0"),
                Arg("EnqueueAsNext", "0"),
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> GetUdnAsync(string host, CancellationToken cancellationToken)
    {
        if (_udnByHost.TryGetValue(host, out var cached)
            && DateTime.UtcNow - cached.FetchedUtc < UdnCacheTtl)
        {
            return cached.Udn;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallTimeout);
        string xml = await _httpClientFactory().GetStringAsync(new Uri(ControlBase(host) + DeviceDescriptionPath), cts.Token).ConfigureAwait(false);
        string? udn = ParseUdn(xml);
        if (string.IsNullOrEmpty(udn))
        {
            throw new InvalidOperationException($"No UDN in the device description of {host}");
        }

        _udnByHost[host] = (udn, DateTime.UtcNow);
        _logger.LogDebug("Sonos cast: player {Host} has UDN {Udn}", host, udn);
        return udn;
    }

    /// <summary>
    /// Runs one AVTransport action with the given arguments. The action name and the
    /// failure message are the only log content: never a URL and never a SOAP body.
    /// </summary>
    private async Task<string> InvokeAsync(string host, string action, IReadOnlyList<KeyValuePair<string, string>> arguments, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CallTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ControlBase(host) + AvTransportControlPath));
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{AvTransportService}#{action}\"");
        request.Content = new StringContent(BuildSoapEnvelope(action, arguments), Encoding.UTF8, "text/xml");

        var stopwatch = Stopwatch.StartNew();
        using HttpResponseMessage response = await _httpClientFactory().SendAsync(request, cts.Token).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // UPnP faults come back as HTTP 500 with an <errorCode> (e.g. 714 illegal seek
            // target, 800 queue full). The errorCode alone is logged, never the body.
            Match code = Regex.Match(body, "<errorCode>(\\d+)</errorCode>", RegexOptions.CultureInvariant);
            string detail = code.Success ? $"UPnP error {code.Groups[1].Value}" : $"HTTP {(int)response.StatusCode}";
            throw new InvalidOperationException($"Sonos {action} on {host} failed: {detail}");
        }

        _logger.LogDebug("Sonos cast: {Action} on {Host} answered in {ElapsedMs} ms", action, host, stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
        return body;
    }

    private static int ParseSoapInt(string body, string element)
    {
        string? raw = ParseSoapValue(body, element);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;
    }

    /// <summary>
    /// Whether a configured cast host carries a URL scheme prefix ("http://..."), the
    /// one host shape every cast would build a malformed base from. The ONE definition:
    /// <c>ControlBase</c> rejects it at dial time and the config PATCH rejects it at
    /// save time, so the two checks cannot drift on what counts as scheme-bearing.
    /// </summary>
    /// <param name="host">The configured host text.</param>
    /// <returns>True when the host names a URL instead of a bare host.</returns>
    internal static bool IsSchemeBearingHost(string host)
        => host.Contains("://", StringComparison.Ordinal);

    /// <summary>
    /// Builds the base of the speaker's AVTransport endpoints: the Sonos port 1400 is
    /// appended unless the configured host already names an explicit port (so a user
    /// with a nonstandard port can type "192.168.1.50:1409", or "[fe80::1]:1409", and
    /// it is honored verbatim). A BARE IPv6 literal (several colons, no brackets) is
    /// bracketed, which the URI authority grammar requires: unbracketed it would throw
    /// <see cref="UriFormatException"/> on every call with no hint at the cause. A
    /// scheme prefix is rejected with a clear message (the host config names a HOST,
    /// never a URL; the config PATCH enforces the same rule at save time, this guard
    /// keeps a hand-edited config row from dying as a bare parse failure).
    /// </summary>
    /// <param name="host">The configured speaker host (IP, name, host:port, or a bare/bracketed IPv6 literal, optionally with :port).</param>
    /// <returns>The base URL text (path appended by the callers).</returns>
    internal static string ControlBase(string host)
    {
        string trimmed = host.Trim();
        if (IsSchemeBearingHost(trimmed))
        {
            throw new InvalidOperationException($"the Sonos cast host '{trimmed}' carries a URL scheme; configure the bare host (IP, name, host:port, or [ipv6]:port)");
        }

        if (trimmed.StartsWith('['))
        {
            // Bracketed IPv6: an explicit port may follow the closing bracket; without
            // one the default port is appended exactly like the colon-less host form.
            int close = trimmed.IndexOf(']');
            if (close == trimmed.Length - 1)
            {
                return $"http://{trimmed}:1400";
            }

            return $"http://{trimmed}";
        }

        // A bare IPv6 literal carries several colons (the shortest form, "::1", has
        // two); bracket it before the port is appended. A single colon stays the
        // honored host:port shape.
        int colons = 0;
        foreach (char c in trimmed)
        {
            if (c == ':')
            {
                colons++;
            }
        }

        if (colons > 1)
        {
            return $"http://[{trimmed}]:1400";
        }

        return colons == 1 ? $"http://{trimmed}" : $"http://{trimmed}:1400";
    }

    private static KeyValuePair<string, string> Arg(string name, string value) => new(name, value);
}
