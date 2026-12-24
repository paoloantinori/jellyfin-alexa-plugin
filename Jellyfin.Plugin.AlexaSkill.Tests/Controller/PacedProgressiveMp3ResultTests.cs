using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Controller;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Xunit;
using static Jellyfin.Plugin.AlexaSkill.Tests.Unit.TestHelpers;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Controller;

/// <summary>
/// Behavior tests of the paced progressive MP3 serve (JF-1018 Architecture
/// B), driven at the ActionResult level against a temp file the test grows
/// and a controlled writer-liveness predicate: the Range-past-head
/// BLOCK-WAIT (never 416), the burst-then-throttle pacing, the
/// frame-boundary flush discipline, the true-EOF-only final pass, and the
/// HEAD arm's headers-only answer. The pacing is exercised with an injected
/// clock and small in-test pace constants so every fact asserts byte
/// counts and write ORDER, never response latency (the project's coverage
/// caveat bans latency-asserting tests). No Plugin statics are touched:
/// the class runs in the parallel phase.
/// </summary>
public class PacedProgressiveMp3ResultTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ILogger _logger = LoggerFactory.Create(b => { }).CreateLogger("paced-mp3-tests");

    public PacedProgressiveMp3ResultTests()
    {
        _tempDir = CreateRegisteredTempDir("paced-mp3-test");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch (IOException)
        {
            // Best-effort cleanup
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>An MPEG-1 Layer III 192kbps 44.1kHz frame header (0xFF 0xFB 0xB0 0x00): 626-byte frames (144 x 192000 / 44100).</summary>
    private static readonly byte[] Mpeg1Layer3Header192k44k1 = [0xFF, 0xFB, 0xB0, 0x00];

    /// <summary>One complete 626-byte MP3 frame followed by <paramref name="trailingBytes"/> of an unfinished next frame.</summary>
    private static byte[] FramePlusTrailingBytes(int trailingBytes)
    {
        var bytes = new byte[626 + trailingBytes];
        Mpeg1Layer3Header192k44k1.CopyTo(bytes, 0);
        for (int i = 626; i < bytes.Length; i++)
        {
            bytes[i] = 0x55; // payload-ish filler, no sync words
        }

        return bytes;
    }

    private PacedProgressiveMp3Result BuildResult(
        string filePath,
        Func<bool> writerAlive,
        long serveStart = 0,
        bool isRangeRequest = false,
        bool headersOnly = false,
        TimeSpan? maxServeDuration = null)
        => new(
            filePath,
            writerAlive,
            serveStart,
            isRangeRequest,
            headersOnly,
            maxServeDuration ?? TimeSpan.FromSeconds(30),
            _logger,
            "VideoAudio audio-speed MP3");

    /// <summary>
    /// Execute one serve against a recording response body and return the
    /// recorded per-flush byte counts plus the response. Every flush's size
    /// is what the frame-boundary and pacing facts assert against.
    /// </summary>
    private static async Task<(int[] FlushSizes, HttpResponse Response)> ExecuteAsync(PacedProgressiveMp3Result result)
    {
        var recorder = new RecordingStream(() => TimeSpan.Zero);
        (int[] flushes, HttpResponse response) = await ExecuteAsync(result, recorder);
        return (flushes, response);
    }

    /// <summary>
    /// The clock-stamping twin: every recorded flush carries the injected
    /// clock's reading AT THE WRITE, so the pacing invariant (no flush
    /// beyond the burst + elapsed allowance) is asserted against the same
    /// clock the serve consumed, with no assumptions about how many clock
    /// reads one loop iteration performs.
    /// </summary>
    private static async Task<(int[] FlushSizes, HttpResponse Response)> ExecuteAsync(PacedProgressiveMp3Result result, RecordingStream recorder)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = recorder;
        await result.ExecuteResultAsync(new ActionContext(context, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        return (recorder.FlushSizes.ToArray(), context.Response);
    }

    // ---- Mp3FrameEdge: the frame-boundary flush discipline (consult change 4) ----

    [Fact]
    public void Mp3FrameEdge_Mpeg1Layer3_192k44k1_FrameLengthIs626()
    {
        Assert.True(Mp3FrameEdge.TryGetFrameLength(Mpeg1Layer3Header192k44k1, out int frameLength));
        Assert.Equal(626, frameLength);
    }

    [Fact]
    public void Mp3FrameEdge_InvalidBitrateIndex_IsNotAFrame()
    {
        // Bitrate index 15 (byte2 top nibble 0xF) is invalid and must not count
        // as a boundary.
        Assert.False(Mp3FrameEdge.TryGetFrameLength([0xFF, 0xFB, 0xF8, 0x00], out _));
    }

    [Fact]
    public void Mp3FrameEdge_LastCompleteFrameEnd_HoldsBackTruncatedTail()
    {
        byte[] window = FramePlusTrailingBytes(trailingBytes: 100);
        long visible = 626 + 100; // the head ends inside the next frame

        long aligned = Mp3FrameEdge.LastCompleteFrameEnd(window, windowFileStart: 0, visible);

        Assert.Equal(626, aligned);
    }

    [Fact]
    public void Mp3FrameEdge_LastCompleteFrameEnd_NoSync_ReturnsZero()
    {
        byte[] window = new byte[512];
        Array.Fill(window, (byte)0x55);

        Assert.Equal(0, Mp3FrameEdge.LastCompleteFrameEnd(window, windowFileStart: 0, visible: 512));
    }

    // ---- the pacing ceiling (pure arithmetic; consult change 1) ----

    [Fact]
    public void PacingAllowedCeiling_BurstThenRate()
    {
        // At serve start only the burst is allowed.
        Assert.Equal(100, PacedProgressiveMp3Result.PacingAllowedCeiling(serveStart: 0, TimeSpan.Zero, burstBytes: 100, bytesPerSecond: 50));
        // The allowance grows at the output bitrate from the serve's start.
        Assert.Equal(150, PacedProgressiveMp3Result.PacingAllowedCeiling(serveStart: 0, TimeSpan.FromSeconds(1), burstBytes: 100, bytesPerSecond: 50));
        // The burst is position-relative: a resumed serve gets its head-start
        // at ITS start byte.
        Assert.Equal(1_100, PacedProgressiveMp3Result.PacingAllowedCeiling(serveStart: 1_000, TimeSpan.Zero, burstBytes: 100, bytesPerSecond: 50));
    }

    // ---- the serve loop ----

    [Fact]
    public async Task Serve_CompleteFile_WriterDone_ServesEveryByte()
    {
        byte[] content = FramePlusTrailingBytes(trailingBytes: 100);
        string path = Path.Combine(_tempDir, "complete.mp3");
        await File.WriteAllBytesAsync(path, content);

        var result = BuildResult(path, static () => false);
        (int[] flushes, HttpResponse _) = await ExecuteAsync(result);

        Assert.Equal(content.Length, flushes.Sum());
    }

    /// <summary>
    /// The frame-boundary flush while the encode is LIVE: the serve flushes
    /// only to the last complete frame inside the visible head, holding back
    /// the truncated next frame; when the writer then ends, the TRUE-EOF
    /// pass serves the remainder (the requirement's "except at true EOF").
    /// </summary>
    [Fact]
    public async Task Serve_LiveHeadEndsMidFrame_HoldsBackUntilWriterEnds()
    {
        byte[] content = FramePlusTrailingBytes(trailingBytes: 100);
        string path = Path.Combine(_tempDir, "growing.mp3");
        await File.WriteAllBytesAsync(path, content);

        // Writer alive for the first liveness read, done from the second on:
        // the first pass must stop at the 626-byte frame boundary, and the
        // writer-done pass must emit the held-back remainder.
        int reads = 0;
        var result = BuildResult(path, () => ++reads <= 1);
        (int[] flushes, HttpResponse _) = await ExecuteAsync(result);

        Assert.Equal(content.Length, flushes.Sum());
        // The FIRST flush is the frame-aligned window: exactly one complete
        // frame, none of the truncated tail. The hold-back is what keeps a
        // client-replayed buffer prefix starting clean (the JF-1016 round-1
        // stale-buffer lesson).
        Assert.Equal(626, flushes[0]);
    }

    /// <summary>
    /// The Range-past-the-write-head contract (consult change 2): the serve
    /// BLOCK-WAITS for the head to advance past the requested byte instead
    /// of answering 416 or closing empty; when the writer then completes,
    /// the client receives exactly the grown remainder. The growing is
    /// coordinated by a background append, not by wall-clock sleeps in the
    /// assertions.
    /// </summary>
    [Fact]
    public async Task Serve_RangePastHead_BlockWaitsForGrowth_Never416()
    {
        string path = Path.Combine(_tempDir, "growing-range.mp3");
        byte[] head = FramePlusTrailingBytes(trailingBytes: 0);
        await File.WriteAllBytesAsync(path, head); // 626 visible bytes

        var appendDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = BuildResult(path, () => !appendDone.Task.IsCompleted, serveStart: 1_000);
        result.PollIntervalForTest = TimeSpan.FromMilliseconds(25);

        var serve = ExecuteAsync(result);
        await Task.Delay(150);

        // The writer advances the head past the requested byte and ends.
        await using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(new string('x', 1_000)));
        }

        appendDone.SetResult(true);
        (int[] flushes, HttpResponse response) = await serve;

        Assert.Equal(StatusCodes.Status200OK, response.StatusCode); // never 416
        // 626 + 1000 = 1626 visible; the serve started at byte 1000, so the
        // client received the 626 bytes from the requested position.
        Assert.Equal(626, flushes.Sum());
    }

    /// <summary>
    /// An in-head Range answers 206 with the truthful-prefix Content-Range
    /// (the growing file has no final bound; the completed file's static path
    /// answers full ranges on later plays).
    /// </summary>
    [Fact]
    public async Task Serve_RangeWithinHead_Answers206WithPrefixContentRange()
    {
        byte[] content = FramePlusTrailingBytes(trailingBytes: 0);
        string path = Path.Combine(_tempDir, "range-in-head.mp3");
        await File.WriteAllBytesAsync(path, content);

        var result = BuildResult(path, static () => false, serveStart: 10, isRangeRequest: true);
        (int[] flushes, HttpResponse response) = await ExecuteAsync(result);

        Assert.Equal(StatusCodes.Status206PartialContent, response.StatusCode);
        Assert.Equal("bytes 10-625/*", response.Headers.ContentRange.ToString());
        Assert.Equal(616, flushes.Sum());
    }

    /// <summary>
    /// The burst-then-throttle order (consult change 1): the first flush is
    /// the burst allowance, and no flush ever exceeds the pacing ceiling at
    /// its own instant (an injected clock that advances one second per loop
    /// iteration makes the throttle arithmetic deterministic; no latency is
    /// asserted).
    /// </summary>
    [Fact]
    public async Task Serve_BurstThenThrottle_NoFlushExceedsTheAllowance()
    {
        byte[] content = new byte[3_000];
        for (int i = 0; i < content.Length; i += 626)
        {
            Mpeg1Layer3Header192k44k1.CopyTo(content, i); // frame-aligned filler
        }

        string path = Path.Combine(_tempDir, "paced.mp3");
        await File.WriteAllBytesAsync(path, content);

        var result = BuildResult(path, static () => false);
        result.BurstSecondsForTest = 0.1;   // burst = 100 bytes at 1000 B/s
        result.BytesPerSecondForTest = 1_000;
        result.PollIntervalForTest = TimeSpan.FromMilliseconds(5);

        // The injected clock: fixed for the first reads (the burst pass), then
        // one second per subsequent read. The loop may read the clock any
        // number of times per iteration; the invariant assertion below stamps
        // each WRITE with the clock's own reading, so it never depends on the
        // read-count shape.
        int reads = 0;
        Func<TimeSpan> clock = () =>
        {
            int read = Interlocked.Increment(ref reads);
            long ticks = read <= 2 ? 0 : (read - 2) * TimeSpan.TicksPerSecond;
            return new TimeSpan(ticks);
        };
        result.ClockForTest = clock;

        var recorder = new RecordingStream(clock);
        (int[] flushes, HttpResponse _) = await ExecuteAsync(result, recorder);

        Assert.Equal(3_000, flushes.Sum());
        Assert.Equal(100, flushes[0]); // the burst

        // The pacing invariant, asserted against the same injected clock: no
        // flush ever takes the cumulative served past the burst plus the
        // elapsed pace at the flush's own instant.
        long cumulative = 0;
        for (int i = 0; i < flushes.Length; i++)
        {
            long allowance = 100 + (long)(recorder.FlushClocks[i].TotalSeconds * 1_000);
            Assert.True(cumulative + flushes[i] <= allowance,
                $"flush {i} of {flushes[i]} bytes took the cumulative {cumulative} past the pacing allowance {allowance}");
            cumulative += flushes[i];
        }
    }

    /// <summary>
    /// The HEAD arm (consult change 2): identical headers, zero body bytes.
    /// </summary>
    [Fact]
    public async Task Head_Arm_WritesHeadersButNoBody()
    {
        byte[] content = FramePlusTrailingBytes(trailingBytes: 0);
        string path = Path.Combine(_tempDir, "head.mp3");
        await File.WriteAllBytesAsync(path, content);

        var result = BuildResult(path, static () => false, headersOnly: true);
        (int[] flushes, HttpResponse response) = await ExecuteAsync(result);

        Assert.Equal(0, flushes.Sum());
        Assert.Equal("audio/mpeg", response.ContentType);
        Assert.Equal("bytes", response.Headers.AcceptRanges.ToString());
    }

    /// <summary>
    /// A recording response body: every Write is one flush (the paced serve
    /// calls FlushAsync after each), so the flush SIZES are the observable
    /// of the frame-boundary and pacing facts. The optional clock stamps
    /// each flush for the pacing invariant.
    /// </summary>
    private sealed class RecordingStream(Func<TimeSpan>? clock = null) : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly object _gate = new();
        private readonly Func<TimeSpan> _clock = clock ?? (static () => TimeSpan.Zero);

        public System.Collections.Generic.List<int> FlushSizes { get; } = new();

        public System.Collections.Generic.List<TimeSpan> FlushClocks { get; } = new();

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                _inner.Write(buffer, offset, count);
                FlushSizes.Add(count);
                FlushClocks.Add(_clock());
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override bool CanRead => false;

        public override bool CanSeek => true;

        public override bool CanWrite => true;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }
    }
}
