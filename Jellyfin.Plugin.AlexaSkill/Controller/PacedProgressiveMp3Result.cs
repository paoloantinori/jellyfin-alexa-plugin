#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.AlexaSkill.Controller;

/// <summary>
/// The paced progressive MP3 serve of a FFMPEG-GROWING output file (JF-1018
/// Architecture B): the AudioPlayer's HLS/MPEG-TS stack terminates speed
/// streams at 4-5 segments on every listing shape (8 device rounds, JF-1016),
/// while Amazon's own SSML reference states the player gains nothing over a
/// statically served MP3 because Alexa PRE-FETCHES audio instead of playing
/// off a media clock. This result serves the growing MP3 file the way the one
/// transport with daily multi-device proof works: a single continuous byte
/// stream, PACED at ~1x output bitrate so the write head always leads the
/// read, never exposing a premature EOF (the EOF-as-end-of-stream failure
/// class of JF-1016 device round 1, where the player treated a buffer edge
/// as the stream's end at 60s).
/// Serve contract, in order: an initial burst (the Alexa 8s launch window's
/// head-start, <see cref="DefaultBurstSeconds"/>), then a ~1x throttle;
/// every network flush ends at an MP3 FRAME boundary while the encode is
/// live (<see cref="Mp3FrameEdge"/>, so a client-replayed buffer prefix
/// never starts mid-frame); the response ends ONLY at the writer's true end
/// (encode exited and every byte served), a client abort, or the hard
/// ceiling; a serve start past the current write head BLOCK-WAITS for the
/// head to advance, never 416 (a growing file has no unsatisfiable range
/// while its writer lives). No Content-Length is sent (radio-style chunked;
/// the completed encode becomes a plain static file with a real length on
/// every later play through the controller's completed-encode cache).
/// </summary>
internal sealed class PacedProgressiveMp3Result : ActionResult
{
    /// <summary>
    /// The serve pace in bytes per second: the encode's CBR output bitrate
    /// (libmp3lame -b:a 192k stereo = 24000 bytes/s). The pace is on the
    /// OUTPUT timeline, which is exactly the timeline the device consumes
    /// one second of per wall second whatever the content rate is.
    /// </summary>
    internal const double DefaultBytesPerSecond = 192000.0 / 8;

    /// <summary>
    /// The initial burst head-start in OUTPUT seconds served unpaced before
    /// the ~1x throttle engages (the consult's change 1). SIZED FROM THE
    /// JF-1018 PHASE-0 MEASUREMENT on the deployment host (minix, the
    /// jellyfin container's ffmpeg 8.1.3-Jellyfin, a real 1488.5s Morning
    /// episode): the WORST measured run (atempo=0.7, the longest output at a
    /// fixed bitrate) encoded 1488.5s of content in 26.809s wall = 55.5x
    /// content realtime = ~79x OUTPUT realtime, and the 1.5x runs measured
    /// ~78x output realtime (12.77s wall for the same content). The
    /// read-side pace is 1x output, so the measured head-to-read speed
    /// ratio is ~78:1 at the WORST rate; a 45s burst therefore absorbs ~45
    /// wall seconds of a TOTAL write-head stall (a zero-progress encode at
    /// the worst measured throughput) before the paced read can reach the
    /// head, while the normal case only ever needs the burst to cover the
    /// sub-second head-start of a fresh encode. "A few tens of seconds" per
    /// the design; 45 sits at the generous end without ever approaching a
    /// cache-eviction-relevant size (45s x 24KB/s = ~1.08MB).
    /// </summary>
    internal const double DefaultBurstSeconds = 45.0;

    /// <summary>
    /// The poll interval of the serve loop while waiting for the write head
    /// (bytes to serve, pacing allowance to grow, or the writer's exit). At
    /// the measured ~78x throughput the head advances ~1.9MB/s, so 200ms
    /// polls observe ~370KB of growth per tick; short enough that the paced
    /// stream never visibly stutters, long enough to stay negligible CPU.
    /// </summary>
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The size of a single read/write chunk within one paced flush. The
    /// frame-aligned target can span megabytes (the burst); the loop slices
    /// it into bounded chunks so the write side never allocates a
    /// whole-interval buffer.
    /// </summary>
    private const int ChunkBytes = 64 * 1024;

    /// <summary>The tail window scanned for an MP3 frame boundary at the write head.</summary>
    private const int FrameScanWindowBytes = 4096;

    /// <summary>The growing output file (its length is re-read every iteration).</summary>
    private readonly string _filePath;

    /// <summary>Predicate telling whether the encode's ffmpeg process still runs. Once false (or throwing on a disposed process), the file's stable length is its true end.</summary>
    private readonly Func<bool> _writerAlive;

    /// <summary>The byte position the serve starts from (0 for a full serve; the Range start for a resumed one).</summary>
    private readonly long _serveStart;

    /// <summary>True when the request carried a Range the caller honored (drives 206 + Content-Range instead of 200).</summary>
    private readonly bool _isRangeRequest;

    /// <summary>True for the HEAD arm: identical headers, no body copy, never an encode (the caller guarantees the no-launch part).</summary>
    private readonly bool _headersOnly;

    /// <summary>Hard wall-clock ceiling of the whole serve; on expiry the response closes at the last frame-aligned position served.</summary>
    private readonly TimeSpan _maxServeDuration;

    private readonly ILogger _logger;
    private readonly string _logLabel;

    /// <summary>
    /// Internal test seams (the HlsMonitorStallBudgetOverride convention): the
    /// poll interval and the pace are injectable so behavior tests run without
    /// wall-clock sleeps or megabyte bursts. Null keeps the production values.
    /// Tests must assert ORDER and byte counts, never response latency (the
    /// project's coverage caveat bans latency-asserting tests).
    /// </summary>
    internal TimeSpan? PollIntervalForTest { get; set; }

    internal double? BytesPerSecondForTest { get; set; }

    internal double? BurstSecondsForTest { get; set; }

    internal Func<TimeSpan>? ClockForTest { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="PacedProgressiveMp3Result"/>
    /// class: the paced serve of one encode's growing output file. The caller
    /// owns the HTTP semantics decision (200 vs the honored Range's 206) and
    /// the encode's process handle wiring; this result owns the byte stream.
    /// </summary>
    /// <param name="filePath">The growing MP3 file (ffmpeg's output while it runs).</param>
    /// <param name="writerAlive">Whether the encode process still runs; the stable file length once it stops.</param>
    /// <param name="serveStart">Byte position to serve from.</param>
    /// <param name="isRangeRequest">Whether this answers a Range request (206 + Content-Range).</param>
    /// <param name="headersOnly">The HEAD arm: send identical headers, no body.</param>
    /// <param name="maxServeDuration">Hard serve ceiling; on expiry the stream closes at the last frame-aligned served position (logged).</param>
    /// <param name="logger">The controller's logger.</param>
    /// <param name="logLabel">The log prefix ("VideoAudio audio-speed MP3").</param>
    internal PacedProgressiveMp3Result(
        string filePath,
        Func<bool> writerAlive,
        long serveStart,
        bool isRangeRequest,
        bool headersOnly,
        TimeSpan maxServeDuration,
        ILogger logger,
        string logLabel)
    {
        _filePath = filePath;
        _writerAlive = writerAlive;
        _serveStart = serveStart;
        _isRangeRequest = isRangeRequest;
        _headersOnly = headersOnly;
        _maxServeDuration = maxServeDuration;
        _logger = logger;
        _logLabel = logLabel;
    }

    /// <inheritdoc />
    public override async Task ExecuteResultAsync(ActionContext context)
    {
        HttpResponse response = context.HttpContext.Response;
        CancellationToken aborted = context.HttpContext.RequestAborted;
        double bytesPerSecond = BytesPerSecondForTest ?? DefaultBytesPerSecond;
        double burstSeconds = BurstSecondsForTest ?? DefaultBurstSeconds;
        long burstBytes = Math.Max(1, (long)(burstSeconds * bytesPerSecond));
        TimeSpan pollInterval = PollIntervalForTest ?? DefaultPollInterval;

        // MONOTONIC by construction (the code-review F1 finding): a wall-clock
        // TimeOfDay default wraps to zero at UTC midnight, so an overnight
        // listen computed a NEGATIVE elapsed (the allowance froze below the
        // served position and the response hung at poll cadence with the
        // writer long finished). The Stopwatch is per-serve and never wraps.
        var monotonicClock = Stopwatch.StartNew();
        Func<TimeSpan> clock = ClockForTest ?? (() => monotonicClock.Elapsed);

        try
        {
            await ServeAsync(response, burstBytes, bytesPerSecond, pollInterval, clock, aborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The client went away between polls or mid-write; the loop's own
            // abort checks cover the cooperative exits, this covers the
            // cancellable awaits. Nothing to clean: the encode keeps running
            // for the cache regardless of any single connection.
            _logger.LogDebug("{Label}: progressive serve aborted by the client", _logLabel);
        }
        catch (IOException ex)
        {
            // A broken client connection mid-write. Same as above: the encode
            // is cache-owned, not connection-owned.
            _logger.LogDebug(ex, "{Label}: progressive serve connection failed mid-write", _logLabel);
        }
    }

    private async Task ServeAsync(
        HttpResponse response,
        long burstBytes,
        double bytesPerSecond,
        TimeSpan pollInterval,
        Func<TimeSpan> clock,
        CancellationToken aborted)
    {
        // The HEAD arm never touches the file: a probe against a cache-less,
        // encode-less route must answer headers without a FileNotFoundException
        // on an output that does not exist yet (and must never be the thing
        // that launches the encode).
        if (_headersOnly)
        {
            WriteHeaders(response, visibleAtStart: 0);
            return;
        }

#pragma warning disable CA3003 // path derived from GUID-validated itemId upstream (the controller's route gate)
        using var stream = new FileStream(
            _filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Write | FileShare.Delete,
            ChunkBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
#pragma warning restore CA3003

        long visibleAtStart = stream.Length;
        WriteHeaders(response, visibleAtStart);

        long served = _serveStart;

        var buffer = new byte[ChunkBytes];
        var scanWindow = new byte[FrameScanWindowBytes];
        TimeSpan startedAt = clock();
        bool writerDone = !WriterStillRunning();

        while (true)
        {
            long visible = stream.Length;

            // Frame-boundary flush discipline (the consult's change 4): while
            // the encode is live the serve cursor only ever advances to the
            // end of the last COMPLETE MP3 frame within the visible head, so
            // every network flush ends on a frame boundary; only the true end
            // of the file (writer done) may serve past alignment to the final
            // byte, the requirement's "except at true EOF" case.
            long alignedHead = writerDone ? visible : LastFrameAlignedHead(stream, visible, scanWindow);
            long allowed = PacingAllowedCeiling(_serveStart, clock() - startedAt, burstBytes, bytesPerSecond);
            long target = Math.Min(alignedHead, allowed);

            // The frame scan left the stream's position at its window; the
            // write loop reads from SERVED, so re-anchor here (the position is
            // never an implicit cursor across the loop's two phases).
            stream.Seek(served, SeekOrigin.Begin);

            while (served < target)
            {
                int toRead = (int)Math.Min(ChunkBytes, target - served);
                int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), aborted).ConfigureAwait(false);
                if (read <= 0)
                {
                    // The visible head receded (a vanished/deleted file mid-serve):
                    // nothing more can ever be read; close at the last served byte.
                    _logger.LogWarning("{Label}: progressive MP3 source became unreadable mid-serve at byte {Served} of {Path}", _logLabel, served, _filePath);
                    return;
                }

                await response.Body.WriteAsync(buffer.AsMemory(0, read), aborted).ConfigureAwait(false);
                await response.Body.FlushAsync(aborted).ConfigureAwait(false);
                served += read;
            }

            // The ONLY normal end of the response: the writer is done AND
            // every byte it ever wrote has been served. Anything else
            // (client abort, ceiling, unreadable source) is a logged
            // non-normal exit; a premature EOF (ending while the writer
            // still owes bytes) is structurally impossible here.
            if (writerDone && served >= visible)
            {
                _logger.LogDebug("{Label}: progressive serve complete: {Served} bytes of {Path}", _logLabel, served, _filePath);
                return;
            }

            if (aborted.IsCancellationRequested)
            {
                _logger.LogDebug("{Label}: progressive serve aborted by the client at byte {Served}", _logLabel, served);
                return;
            }

            if (clock() - startedAt >= _maxServeDuration)
            {
                // The encode stalled beyond every bound (the monitor's stall
                // kill plus this ceiling): close at the last frame-aligned
                // position rather than holding the connection indefinitely.
                _logger.LogWarning(
                    "{Label}: progressive serve hit the {Ceiling} wall-clock ceiling at byte {Served} of {Path} (encode stalled or paced far beyond the expected duration); closing at a frame boundary",
                    _logLabel, _maxServeDuration, served, _filePath);
                return;
            }

            writerDone = !WriterStillRunning();
            await Task.Delay(pollInterval, aborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The pacing ceiling: the byte position the serve is ALLOWED to have
    /// reached by now. The burst is position-relative (a resumed serve gets
    /// its head-start at ITS start byte, not the file's zero), then the
    /// allowance grows at the output bitrate from the serve's start. Pure
    /// arithmetic over the injected clock so the throttle is unit-testable
    /// without sleeping.
    /// </summary>
    internal static long PacingAllowedCeiling(
        long serveStart,
        TimeSpan elapsed,
        long burstBytes,
        double bytesPerSecond)
        => serveStart + burstBytes + (long)(elapsed.TotalSeconds * bytesPerSecond);

    /// <summary>
    /// Write the serve's headers: Content-Type audio/mpeg, Accept-Ranges
    /// advertised, NO Content-Length (the file is growing; the completed
    /// encode is served as a real static file by the controller's
    /// completed-encode cache, which is where a length ever appears). For a
    /// Range serve the Content-Range end is the CURRENT visible head minus
    /// one, the truthful prefix bound at answer time; the body deliberately
    /// continues past it to the file's true end (the growing-file serve has
    /// no expressible final bound, and closing at the visible head would
    /// read as premature EOF, the recorded device failure class). A strict
    /// client that treats the end bound as the body's length is the
    /// documented residual risk, probed on-device by the JF-1018 round.
    /// </summary>
    private void WriteHeaders(HttpResponse response, long visibleAtStart)
    {
        if (_isRangeRequest && _serveStart < visibleAtStart)
        {
            response.StatusCode = StatusCodes.Status206PartialContent;
            response.Headers[HeaderNames.ContentRange] =
                FormattableString.Invariant($"bytes {_serveStart}-{visibleAtStart - 1}/*");
        }
        else
        {
            // A Range start at or past the visible head is the block-wait
            // shape: answer 200-style (no partial window exists yet) and let
            // the serve loop hold the request until the head advances;
            // StatusCodes.Status200OK is the default and needs no write.
            response.StatusCode = StatusCodes.Status200OK;
        }

        response.ContentType = "audio/mpeg";
        response.Headers[HeaderNames.AcceptRanges] = "bytes";
    }

    /// <summary>
    /// The writer-liveness read: the process predicate, with a disposed
    /// process (the monitor's finally, long after this serve started)
    /// translating to writer-done instead of throwing.
    /// </summary>
    private bool WriterStillRunning()
    {
        try
        {
            return _writerAlive();
        }
        catch (InvalidOperationException)
        {
            // Process disposed (ObjectDisposedException derives from this);
            // a disposed encode is by definition not running.
            return false;
        }
    }

    /// <summary>
    /// The frame-aligned serve head within the visible bytes: the end of the
    /// last COMPLETE MP3 frame that fits, found by scanning the tail window
    /// backward (see <see cref="Mp3FrameEdge"/>). Falls back to the raw
    /// visible head when no parseable frame fits the window: MP3 frames are
    /// 417-1152 bytes so a 4096-byte window almost always holds one, and the
    /// fallback only ever un-aligns one flush of a continuous byte stream
    /// (the network reader re-syncs across flush boundaries); the hard
    /// no-truncated-FINAL-frame invariant is owned by the serve's end
    /// condition, which only fires at the writer's true end.
    /// </summary>
    private long LastFrameAlignedHead(FileStream stream, long visible, byte[] scanWindow)
    {
        long windowStart = Math.Max(_serveStart, visible - FrameScanWindowBytes);
        int windowLength = (int)(visible - windowStart);
        if (windowLength < 4)
        {
            return visible;
        }

        stream.Seek(windowStart, SeekOrigin.Begin);
        int read = 0;
        while (read < windowLength)
        {
            int got = stream.Read(scanWindow, read, windowLength - read);
            if (got <= 0)
            {
                break;
            }

            read += got;
        }

        long aligned = Mp3FrameEdge.LastCompleteFrameEnd(scanWindow.AsSpan(0, read), windowStart, visible);
        return aligned > 0 ? Math.Min(aligned, visible) : visible;
    }
}

/// <summary>
/// MP3 frame-header parsing for the paced serve's frame-boundary flush
/// discipline (JF-1018 consult change 4): the end of the last COMPLETE
/// frame inside a byte window. Pure and allocation-free so the alignment
/// rule is unit-testable on crafted frame headers.
/// </summary>
internal static class Mp3FrameEdge
{
    /// <summary>
    /// The end position (absolute file byte offset, exclusive) of the last
    /// complete MP3 frame fully contained in <paramref name="visible"/>,
    /// searched within <paramref name="window"/>. Scans BACKWARD from the
    /// visible head so the first parseable frame that fits is the one
    /// nearest the head. A sync word found inside a frame's payload (a false
    /// positive) is harmless by design: its computed length still lands
    /// inside the visible bytes, and the network stream is continuous, so
    /// alignment at a false boundary only shifts where one flush ends.
    /// Returns 0 when no frame boundary fits the window.
    /// </summary>
    /// <param name="window">The tail bytes of the file ending at the visible head.</param>
    /// <param name="windowFileStart">The absolute file offset of window[0].</param>
    /// <param name="visible">The absolute visible head of the file (the window ends here).</param>
    /// <returns>The absolute end of the last complete frame, or 0 when none fits.</returns>
    internal static long LastCompleteFrameEnd(ReadOnlySpan<byte> window, long windowFileStart, long visible)
    {
        for (int p = window.Length - 4; p >= 0; p--)
        {
            if (!IsSync(window, p) || !TryGetFrameLength(window.Slice(p, 4), out int frameLength))
            {
                continue;
            }

            long frameStart = windowFileStart + p;
            long frameEnd = frameStart + frameLength;
            if (frameEnd <= visible)
            {
                return frameEnd;
            }
        }

        return 0;
    }

    private static bool IsSync(ReadOnlySpan<byte> window, int p)
        => window[p] == 0xFF && (window[p + 1] & 0xE0) == 0xE0;

    /// <summary>
    /// The frame length of an MPEG audio frame header at the span's start
    /// (the standard header arithmetic): Layer I frames are 12-sample-slot
    /// quadruples, Layer II/III frames are 144-sample slots at MPEG-1 rates
    /// and 72 at MPEG-2/2.5, plus the padding byte. A bitrate index of 0
    /// (free format) or 15 (invalid) or a reserved samplerate index answers
    /// false: those headers cannot be sized and do not count as a boundary.
    /// </summary>
    internal static bool TryGetFrameLength(ReadOnlySpan<byte> header, out int frameLength)
    {
        frameLength = 0;
        int versionBits = (header[1] >> 3) & 0x3;
        int layerBits = (header[1] >> 1) & 0x3;
        if (versionBits == 1 || layerBits == 0)
        {
            // versionBits 1 is reserved; layerBits 0 is reserved.
            return false;
        }

        int bitrateIndex = (header[2] >> 4) & 0xF;
        int sampleRateIndex = (header[2] >> 2) & 0x3;
        int padding = (header[2] >> 1) & 0x1;
        if (bitrateIndex is 0 or 15 || sampleRateIndex == 3)
        {
            return false;
        }

        // versionBits: 3 = MPEG-1, 2 = MPEG-2, 0 = MPEG-2.5.
        bool mpeg1 = versionBits == 3;
        int sampleRate = sampleRateIndex switch
        {
            0 => mpeg1 ? 44100 : (versionBits == 2 ? 22050 : 11025),
            1 => mpeg1 ? 48000 : (versionBits == 2 ? 24000 : 12000),
            2 => mpeg1 ? 32000 : (versionBits == 2 ? 16000 : 8000),
            _ => 0,
        };

        if (sampleRate == 0)
        {
            return false;
        }

        // layerBits: 1 = Layer III, 2 = Layer II, 3 = Layer I (header encoding is inverted).
        if (layerBits == 3)
        {
            int bitrate = LayerIBitrate(bitrateIndex);
            if (bitrate == 0)
            {
                return false;
            }

            frameLength = (((12 * bitrate * 1000) / sampleRate) + padding) * 4;
            return frameLength > 0;
        }
        else
        {
            // Layer II and Layer III share the 144-slot formula at MPEG-1
            // and the 72-slot one at MPEG-2/2.5 (Layer III only at 2/2.5).
            // The bitrate tables list kbps values, so the formula scales by
            // 1000 before dividing by the sample rate in hertz.
            int bitrate = Layer2Or3Bitrate(bitrateIndex, mpeg1);
            if (bitrate == 0)
            {
                return false;
            }

            int slots = mpeg1 ? 144 : 72;
            frameLength = ((slots * bitrate * 1000) / sampleRate) + padding;
            return frameLength > 0;
        }
    }

    private static int Layer2Or3Bitrate(int index, bool mpeg1)
        => mpeg1
            ? index switch
            {
                1 => 32, 2 => 40, 3 => 48, 4 => 56, 5 => 64, 6 => 80, 7 => 96,
                8 => 112, 9 => 128, 10 => 160, 11 => 192, 12 => 224, 13 => 256, 14 => 320,
                _ => 0,
            }
            : index switch
            {
                1 => 8, 2 => 16, 3 => 24, 4 => 32, 5 => 40, 6 => 48, 7 => 56,
                8 => 64, 9 => 80, 10 => 96, 11 => 112, 12 => 128, 13 => 144, 14 => 160,
                _ => 0,
            };

    private static int LayerIBitrate(int index)
        => index switch
        {
            1 => 32, 2 => 64, 3 => 96, 4 => 128, 5 => 160, 6 => 192, 7 => 224,
            8 => 256, 9 => 288, 10 => 320, 11 => 352, 12 => 384, 13 => 416, 14 => 448,
            _ => 0,
        };
}
