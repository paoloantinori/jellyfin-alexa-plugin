using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.AlexaSkill.Controller;

/// <summary>
/// The audio-speed route's ARCHITECTURE B half (JF-1018): the paced
/// progressive MP3 serve that replaces the variant's HLS pipeline for every
/// non-1x rate. Eight device rounds (JF-1016) proved the Echo AudioPlayer's
/// HLS/MPEG-TS stack terminates speed streams at 4-5 segments on every
/// listing shape, while Amazon's own SSML reference states the player gains
/// nothing over a statically served MP3 because Alexa PRE-FETCHES audio.
/// This partial file owns the route, its serve core, the ffmpeg argument
/// builder, and the completion monitor; the shared machinery (route
/// validation, per-key lock, encode gate + JF-428 pin protocol, registries,
/// supersede kills, cache budget) stays in the main partial where every
/// sibling path already lives. Rate 1000 keeps its static-proxy path
/// untouched (the launch side never mints a speed URL for it). The legacy
/// HLS routes (StreamHlsAudioSpeed and its segment sibling) stay routable
/// for streams launched BEFORE a deploy of this architecture, whose URLs
/// must keep answering for the duration of that playback; their removal is
/// the post-validation follow-up.
/// </summary>
public partial class VideoAudioController
{
    /// <summary>
    /// The completed progressive-MP3 encode's file name (the cache layout
    /// contract): defined ONCE on <see cref="VideoAudioCache"/> (the
    /// eviction sweep and the stub cleanup read it there) and aliased here
    /// for the route family's readability.
    /// </summary>
    internal const string SpeedMp3FileName = VideoAudioCache.SpeedMp3FileName;

    /// <summary>
    /// The growing output file ffmpeg writes during the encode (the cache
    /// layout contract, defined on <see cref="VideoAudioCache"/>): served
    /// paced while it grows; a crashed or killed encode leaves it behind
    /// as debris (never renamed, never served as complete).
    /// </summary>
    internal const string SpeedMp3PartialFileName = VideoAudioCache.SpeedMp3PartialFileName;

    /// <summary>
    /// The paced serve's hard wall-clock ceiling when the item's duration is
    /// unknown (no runtime metadata AND the ffprobe fallback failed). SIZED
    /// FOR LEGITIMATE LONG CONTENT (the code-review F5 finding): an
    /// unknown-duration book chapter can legitimately run for hours, and a
    /// 30-minute ceiling would close its response mid-book, the
    /// premature-EOF failure class this route exists to avoid. Six hours
    /// covers any single-item listen; the pathological no-progress case
    /// remains bounded by the MONITOR's 30-minute stall kill (a dead writer
    /// ends the serve long before this ceiling), so this ceiling only
    /// backstops a stuck-liveness shape.
    /// </summary>
    private static readonly TimeSpan SpeedMp3UnknownDurationCeiling = TimeSpan.FromHours(6);

    /// <summary>
    /// How long the route waits for ffmpeg's first MP3 frames before
    /// answering, and how long a concurrent same-key request waits for the
    /// lock-holder's encode to register. At the JF-1018 Phase-0 measured
    /// throughput (~78x output realtime on the deployment host) the whole
    /// 45s burst lands in well under one second; the ceiling only guards
    /// pathological cases (encode-gate queueing behind another encode, a
    /// cold source fetch), and stays far inside the media-fetch window the
    /// HLS family's 20s first-segment wait already proves the fetcher
    /// tolerates.
    /// </summary>
    private static readonly TimeSpan SpeedMp3FirstFramesCeiling = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Stream a PLAYBACK-SPEED atempo variant as a PACED PROGRESSIVE MP3
    /// (JF-1018 Architecture B): the AudioPlayer is a pre-fetcher (Amazon's
    /// own SSML reference: no benefit to HLS over a static MP3), and its
    /// HLS/MPEG-TS stack dies at 4-5 segments on this content class across
    /// every listing shape (JF-1016's 8 device rounds). The serve: the
    /// encode launches in the background through the shared encode-gate
    /// machinery, then the growing MP3 is served at ~1x output bitrate with
    /// an initial burst head-start, at MP3 frame boundaries, block-waiting
    /// for any Range past the write head, ending only at the true end. A
    /// completed (item, rate, start) encode is a plain static MP3 on every
    /// later play. The route carries a templated [HttpHead] twin (the Echo
    /// HEAD-probes stream URLs; a GET-only route 405s at the routing layer
    /// with zero logs): the HEAD arm answers from the cache alone and never
    /// launches an encode.
    /// The <c>?start=</c> ticks are CONTENT-relative exactly as the legacy
    /// HLS route's (input-seek; the served output timeline starts at 0; the
    /// paired directive offset is 0), and the JF-636 stream-vs-content
    /// arithmetic is unchanged.
    /// </summary>
    /// <param name="itemId">The Jellyfin item ID (GUID-validated, token-scoped).</param>
    /// <param name="ratePerMille">Playback rate in per-mille form; must be one of the six served steps.</param>
    /// <param name="startTicks">Optional CONTENT resume position in .NET ticks (0 to play from the start).</param>
    /// <returns>The paced progressive MP3, or an error result.</returns>
    [HttpGet("~/alexaskill/api/audio-speed/{itemId}/{ratePerMille:int}/audio.mp3")]
    [HttpHead("~/alexaskill/api/audio-speed/{itemId}/{ratePerMille:int}/audio.mp3")]
    [AllowAnonymous]
    public async Task<ActionResult> StreamAudioSpeedProgressive(
        [FromRoute] string itemId,
        [FromRoute] int ratePerMille,
        [FromQuery(Name = "start")] long? startTicks = null)
    {
        // The ratified split of the audio-speed siblings (JF-671): the
        // playlist-family route answers id 400, then token 401, then the
        // rate 400 in the Core (the fetcher first presents its token here).
        ActionResult? routeError = ValidateSignedRoute(itemId);
        if (routeError != null)
        {
            return routeError;
        }

        bool isHead = HttpMethods.IsHead(HttpContext.Request.Method);
        return await StreamAudioSpeedProgressiveCore(itemId, ratePerMille, startTicks ?? 0, isHead).ConfigureAwait(false);
    }

    /// <summary>
    /// The progressive route's serve core: rate validation, the completed
    /// (item, rate, start) cache, the per-key lock with its concurrent/live
    /// arms, the supersede kills, the gated encode launch, the first-frames
    /// wait, and the paced result. Mirrors <c>StreamHlsAudioSpeedCore</c>'s
    /// ladder shape deliberately (same cache key, same device hint, same
    /// ffprobe duration fallback) so the two transports stay diffable while
    /// both are live.
    /// </summary>
    /// <param name="itemId">GUID-validated item ID.</param>
    /// <param name="ratePerMille">Playback rate in per-mille form (validated against the served steps).</param>
    /// <param name="startTicks">CONTENT encode start position in ticks (0 = from the beginning).</param>
    /// <param name="isHead">True for the HEAD arm: cache-only answers, never an encode launch.</param>
    /// <returns>The paced serve, the static completed file, or an error result.</returns>
    private async Task<ActionResult> StreamAudioSpeedProgressiveCore(string itemId, int ratePerMille, long startTicks, bool isHead)
    {
#pragma warning disable CA3003 // every path below derives from the route-gated GUID itemId plus numeric rate/start parameters
        if (!PlaybackSpeed.IsValidPerMille(ratePerMille))
        {
            _logger.LogWarning("AudioSpeed MP3: rejected unserved rate {RatePerMille}/1000 for item {ItemId}", ratePerMille, itemId);
            return BadRequest(new { error = "Unsupported playback rate" });
        }

        var validation = ValidateVideoAudioRequest(itemId);
        if (validation.Error != null)
        {
            return validation.Error;
        }

        if (startTicks < 0)
        {
            startTicks = 0;
        }

        // Read once: the supersede hook and the live-serve arm need the owning
        // device hint from the same request query (the JF-636 shape).
        string? deviceIdHint = HttpContext.Request.Query["d"];

        string cacheKey = AudioSpeedCacheKey(itemId, ratePerMille, startTicks);

        string hlsDir = _cache.GetHlsDirectoryPath(cacheKey, 0); // art-irrelevant encode, art ticks 0 (JF-636)
        string partPath = Path.Combine(hlsDir, SpeedMp3PartialFileName);
        string completedPath = Path.Combine(hlsDir, SpeedMp3FileName);

        // Fast path FIRST (the merge-round N2 hoist, the GET-side twin of the
        // F3 HEAD finding): a completed encode is the proven static shape and
        // needs neither the ffprobe duration sizing nor the lock, so a replay
        // of a runtime-less item must not spawn ffprobe for a number only the
        // fresh-encode branch consumes. Both arms answer it identically (the
        // HEAD helper's own completed probe is the belt for a completion
        // landing between here and its call).
        FileInfo? completedFast = _cache.GetCompletedProgressiveMp3(cacheKey, 0);
        if (completedFast != null)
        {
            _logger.LogDebug("VideoAudio audio-speed MP3: serving completed encode for item {ItemId} (rate={RatePerMille}/1000, start={StartTicks})", itemId, ratePerMille, startTicks);
            return PhysicalFile(completedFast.FullName, "audio/mpeg", enableRangeProcessing: true);
        }

        // HEAD (the Echo's stream-URL probe): answer from the cache alone. A
        // completed encode already returned above; a live or absent encode
        // gets the radio-style headers with no length. NEVER launch an encode
        // for a probe (the lint lesson, inverted): a HEAD twin that runs the
        // full action would make every probe a launch, and probes are cheap
        // and frequent. The branch sits ABOVE the ffprobe duration fallback
        // deliberately (the code-review F3 finding): the probe's answer feeds
        // only the GET arm's sizing, so a HEAD on a runtime-less item must
        // not spawn ffprobe for a number the headers-only answer never reads.
        if (isHead)
        {
            return AnswerSpeedMp3Head(cacheKey, partPath);
        }

        long remainingTicks = Math.Max(0, (validation.Item.RunTimeTicks ?? 0) - startTicks);
        if (remainingTicks == 0)
        {
            // The fresh-episode probe, same as both variant twins (JF-1016
            // device round 8): a runtime-less fresh episode sizes the paced
            // serve and the encode-gate estimate from the probed duration.
            long? probed = await ProbeMediaDurationTicksAsync(validation.FfmpegPath, validation.Item.Path).ConfigureAwait(false);
            if (probed is > 0)
            {
                remainingTicks = Math.Max(0, probed.Value - startTicks);
                _logger.LogInformation("VideoAudio audio-speed MP3: item {ItemId} has no runtime metadata; ffprobe-derived duration {Seconds:F1}s sizes the paced serve", itemId, remainingTicks / 10000000.0);
            }
        }

        // The Range read of the GET arm: exactly one open-ended range is the
        // honored resume shape (serve from that byte, block-waiting when it
        // is past the write head); closed ranges and suffix ranges cannot be
        // answered on a growing file (the end is unknown) and fall back to
        // the full serve. The completed file's static path answers every
        // range shape properly on later plays.
        long serveStart = 0;
        bool isRangeRequest = false;
        try
        {
            var rangeHeader = Request.GetTypedHeaders().Range;
            if (rangeHeader?.Ranges.Count == 1)
            {
                RangeItemHeaderValue range = rangeHeader.Ranges.First();
                if (range.From.HasValue && !range.To.HasValue && range.From.Value >= 0)
                {
                    serveStart = range.From.Value;
                    isRangeRequest = true;
                }
            }
        }
        catch (FormatException)
        {
            // Malformed Range header: serve the full stream.
        }

        using (await LockHlsItemAsync(cacheKey, 0).ConfigureAwait(false))
        {
            // In-lock re-probe (the concurrent-completion window).
            FileInfo? completed = _cache.GetCompletedProgressiveMp3(cacheKey, 0);
            if (completed != null)
            {
                _logger.LogDebug("VideoAudio audio-speed MP3: serving encode completed by a concurrent request for item {ItemId} (rate={RatePerMille}/1000, start={StartTicks})", itemId, ratePerMille, startTicks);
                return PhysicalFile(completed.FullName, "audio/mpeg", enableRangeProcessing: true);
            }

            // A live encode of this key: serve its growing file, never a
            // second ffmpeg against the live directory (the family's
            // liveness armor). The registry names the process only after
            // the launcher's first-frames wait proved it live, so the brief
            // window before that registration is bridged by a bounded wait
            // (the launcher resolves it within its own first-frames ceiling:
            // the process registers, or the launch fails and clears the
            // mark).
            ActionResult ServeGrowing(Func<bool> writerAlive)
                => new PacedProgressiveMp3Result(
                    partPath,
                    writerAlive,
                    serveStart,
                    isRangeRequest,
                    headersOnly: false,
                    maxServeDuration: SpeedMp3ServeCeiling(remainingTicks, ratePerMille),
                    _logger,
                    "VideoAudio audio-speed MP3");

            if (OwnTicksGenerationLiveOrRegistering(_activeEpisodeEncodes, cacheKey, 0))
            {
                Process? live = await WaitForLiveSpeedMp3ProcessAsync(cacheKey).ConfigureAwait(false);
                if (live != null && System.IO.File.Exists(partPath))
                {
                    _logger.LogDebug("VideoAudio audio-speed MP3: serving growing encode for item {ItemId} (rate={RatePerMille}/1000, start={StartTicks})", itemId, ratePerMille, startTicks);
                    return ServeGrowing(LiveWriterAlive(live));
                }

                if (System.IO.File.Exists(partPath))
                {
                    // Registered-live mark, no registry process, part present:
                    // the launcher is between its wait and its registration.
                    // Serve the growing file with a file-growth liveness read
                    // rather than failing the request the encode is feeding.
                    _logger.LogDebug("VideoAudio audio-speed MP3: serving growing encode of {CacheKey} via the growth-watch fallback (registry window miss)", cacheKey);
                    return ServeGrowing(GrowthWatchWriterAlive(cacheKey, partPath));
                }

                // The encode may have COMPLETED during the bounded wait (the
                // code-review F2 finding): the rename removes the part file
                // both existence checks above read, so before refusing, give
                // the completed cache its final probe and serve the finished
                // static file when the wait straddled the rename.
                FileInfo? completedAfterWait = _cache.GetCompletedProgressiveMp3(cacheKey, 0);
                if (completedAfterWait != null)
                {
                    _logger.LogDebug("VideoAudio audio-speed MP3: encode of {CacheKey} completed during the live-serve wait; serving the finished static file", cacheKey);
                    return PhysicalFile(completedAfterWait.FullName, "audio/mpeg", enableRangeProcessing: true);
                }

                // Own-live mark, no part, no process, no completed file after
                // the bounded wait: a breach-shaped state (a stuck
                // registration). Fail LOUD rather than starting a second
                // ffmpeg against a live writer (the JF-678 rework F1 policy).
                _logger.LogWarning(
                    "VideoAudio audio-speed MP3: own generation of {CacheKey} is marked live but no encode process or output file appeared within {Ceiling}; refusing to double-encode",
                    cacheKey, SpeedMp3FirstFramesCeiling);
                return StatusCode(503, new { error = "Audio speed encode is starting; retry shortly" });
            }

            // Fresh encode. The supersede kills run INSIDE the per-key lock
            // after the cache fast paths, exactly as the legacy variant core
            // (JF-636/JF-668): the abandoned prior writer must be dead before
            // this launch's directory mutations.
            KillDisplacedSpeedEncode(cacheKey);
            KillSupersededSpeedEncodes(itemId, cacheKey, deviceIdHint);

            Directory.CreateDirectory(hlsDir);

            // Debris so ffmpeg always starts over clean targets: the legacy
            // HLS artifacts of this key (a pre-Architecture-B encode) and a
            // crashed prior MP3 encode's partial. In-lock, after the
            // displaced kill (the same contract as DeleteHlsEncodeDebris).
            _cache.DeleteHlsEncodeDebris(hlsDir);
            TryDelete(partPath);

            // The source URL shape is the legacy variant's: the atempo filter
            // decodes whatever container the item lives in, so audio items
            // ride /Audio and video-kind items /Videos.
            bool videoKind = validation.Item is MediaBrowser.Controller.Entities.Movies.Movie
                or MediaBrowser.Controller.Entities.TV.Episode;
            string sourceUrl = videoKind
                ? $"{validation.ServerUrl}/Videos/{itemId}/stream?static=true"
                : $"{validation.ServerUrl}/Audio/{itemId}/stream?static=true";

            var ffmpegArgs = BuildAudioSpeedMp3FfmpegArguments(sourceUrl, startTicks, ratePerMille, partPath);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("VideoAudio audio-speed MP3: ffmpeg arguments: {Args}", string.Join(" ", ffmpegArgs));
            }

            // Register the resolved (single-root: cache-root generation)
            // directory and mark before the process start, the JF-782
            // register-before-mark pair every encode path goes through.
            ActiveEncodeHandle activeEncode = RegisterAndMarkEncodeActive(_activeEpisodeEncodes, cacheKey, 0, hlsDir);

            Process ffmpegProcess;
            try
            {
                ffmpegProcess = await StartFfmpegProcessGatedAsync(
                    validation.FfmpegPath,
                    ffmpegArgs,
                    EstimateSpeedMp3EncodeBytes(remainingTicks, ratePerMille),
                    hlsDir).ConfigureAwait(false);
            }
            catch
            {
                activeEncode.Clear();
                throw;
            }

            // The pre-handoff failure guard, the same shape as the legacy
            // variant core (the "Pre-handoff failure: this scope still owns
            // the process" guard): from the mark to the live registration, an
            // exception escaping the wait or the registration would leave the
            // generation mark set forever with no owner (every later same-key
            // request takes the breach-shaped refusal arm and 503s until
            // restart) while the process runs unowned, undisposed, holding an
            // encode-gate slot and its JF-428 pin. Kill-and-clear owns the
            // mark here; the wait's own failure arm did its clear inside.
            try
            {
                ActionResult? firstFramesFailure = await WaitForFirstSpeedMp3FramesAsync(
                    ffmpegProcess,
                    partPath,
                    activeEncode,
                    itemId,
                    ratePerMille).ConfigureAwait(false);
                if (firstFramesFailure != null)
                {
                    return firstFramesFailure;
                }

                // Registered only once the encode is provably live (same as
                // the legacy variant): the failure paths never enter the
                // registry, so a registry entry always names a running encode
                // to supersede.
                RegisterLiveSpeedEncode(ffmpegProcess, cacheKey, deviceIdHint);
            }
            catch
            {
                // Pre-handoff failure: this scope still owns the process.
                activeEncode.KillAndClear(ffmpegProcess);
                throw;
            }

            // The monitor owns the process from here (disposal, stall kill,
            // completion rename); the paced result reads liveness through a
            // predicate over the same instance.
            StartSpeedMp3Monitor(
                ffmpegProcess,
                partPath,
                completedPath,
                activeEncode,
                itemId,
                ratePerMille,
                startTicks);

            _logger.LogDebug(
                "VideoAudio audio-speed MP3: serving paced progressive encode for item {ItemId} (rate={RatePerMille}/1000, start={StartTicks}, serve start byte {ServeStart})",
                itemId, ratePerMille, startTicks, serveStart);
            return new PacedProgressiveMp3Result(
                partPath,
                LiveWriterAlive(ffmpegProcess),
                serveStart,
                isRangeRequest,
                headersOnly: false,
                maxServeDuration: SpeedMp3ServeCeiling(remainingTicks, ratePerMille),
                _logger,
                "VideoAudio audio-speed MP3");
        }
#pragma warning restore CA3003
    }

    /// <summary>
    /// The HEAD arm's answer: static headers for a completed encode, the
    /// radio-style headers for a live one, the same headers with a
    /// not-running writer when neither exists. No encode is ever launched
    /// and no body is ever written (the result's headersOnly arm, which
    /// consumes neither the pacing constants nor a serve ceiling, so no
    /// duration sizing is threaded in).
    /// </summary>
    private ActionResult AnswerSpeedMp3Head(string cacheKey, string partPath)
    {
#pragma warning disable CA3003 // partPath derives from the route-gated GUID itemId plus numeric parameters
        FileInfo? completedHead = _cache.GetCompletedProgressiveMp3(cacheKey, 0);
        if (completedHead != null)
        {
            return PhysicalFile(completedHead.FullName, "audio/mpeg", enableRangeProcessing: true);
        }

        Process? liveForHead = LiveSpeedEncodeProcess(cacheKey);
        Func<bool> writerAlive = liveForHead != null && System.IO.File.Exists(partPath)
            ? LiveWriterAlive(liveForHead)
            : static () => false;
        return new PacedProgressiveMp3Result(
            partPath,
            writerAlive,
            serveStart: 0,
            isRangeRequest: false,
            headersOnly: true,
            maxServeDuration: SpeedMp3UnknownDurationCeiling,
            _logger,
            "VideoAudio audio-speed MP3");
#pragma warning restore CA3003
    }

    /// <summary>
    /// The writer-liveness predicate over a live speed encode's process: a
    /// disposed process (the monitor's finally, long after the serve started)
    /// reads as done instead of throwing.
    /// </summary>
    private static Func<bool> LiveWriterAlive(Process process)
        => () =>
        {
            try
            {
                return !process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        };

    /// <summary>
    /// Bridge the launcher's first-frames window for a concurrent same-key
    /// request: poll for the registry process (or the mark clearing) within
    /// the first-frames ceiling. Non-null when the process registered; null
    /// when the window expired or the mark cleared (the caller decides
    /// between serving a present part file and the loud refusal).
    /// </summary>
    private async Task<Process?> WaitForLiveSpeedMp3ProcessAsync(string cacheKey)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < SpeedMp3FirstFramesCeiling)
        {
            Process? live = LiveSpeedEncodeProcess(cacheKey);
            if (live != null)
            {
                return live;
            }

            if (!OwnTicksGenerationLiveOrRegistering(_activeEpisodeEncodes, cacheKey, 0))
            {
                // The launch failed and cleared its mark: nothing to wait for.
                return null;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// The growth-watch liveness predicate for the registry-miss arm: the
    /// writer is alive while the output file keeps growing between
    /// observations. REGISTRY-FIRST (the code-review F4 hardening): once the
    /// launcher's registration lands, the exact process predicate takes over
    /// from the heuristic, so the arm's answer converges on the family's
    /// precise liveness read instead of a file-shape guess. The stability
    /// window is sized against the encode's own stall semantics (15 seconds
    /// without growth reads as done, NOT a couple of polls: a cold source
    /// pausing a live encode for seconds must not read as finished, the
    /// premature-EOF class this route exists to avoid), and an unreadable
    /// file reads as done so the serve closes at the last served byte rather
    /// than spinning on a dead source.
    /// </summary>
    private static Func<bool> GrowthWatchWriterAlive(string cacheKey, string partPath)
    {
        long lastLength = -1;
        DateTime stableSinceUtc = DateTime.MaxValue;
        return () =>
        {
            // The registry read is exact and cheap; the heuristic is the
            // fallback only while no process is registered.
            Process? registered = LiveSpeedEncodeProcess(cacheKey);
            if (registered != null)
            {
                return LiveWriterAlive(registered)();
            }

            try
            {
#pragma warning disable CA3003 // path derived from GUID-validated itemId upstream
                long length = new FileInfo(partPath).Length;
#pragma warning restore CA3003
                if (length != lastLength)
                {
                    lastLength = length;
                    stableSinceUtc = DateTime.UtcNow;
                    return true;
                }

                return stableSinceUtc == DateTime.MaxValue || DateTime.UtcNow - stableSinceUtc < GrowthWatchStableWindow;
            }
            catch (IOException)
            {
                return false;
            }
        };
    }

    /// <summary>
    /// The growth-watch heuristic's no-progress window: 15 seconds without
    /// file growth reads as writer-done. Deliberately far below the monitor's
    /// stall-kill budget (30 minutes) because this predicate only drives the
    /// exotic registry-miss arm, and far above any legitimate growth gap a
    /// healthy encode exhibits (the measured ~78x throughput advances the
    /// file many times per second).
    /// </summary>
    private static readonly TimeSpan GrowthWatchStableWindow = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The paced serve's wall-clock ceiling from the item's remaining
    /// CONTENT duration and rate: the output timeline lasts
    /// remaining x 1000/rate seconds and the serve paces at ~1x output, so
    /// a healthy serve ends within that duration plus a generous slack for
    /// the burst and slow tails; an unknown duration keeps the fixed
    /// pathological-case ceiling.
    /// </summary>
    private static TimeSpan SpeedMp3ServeCeiling(long remainingTicks, int ratePerMille)
    {
        if (remainingTicks <= 0)
        {
            return SpeedMp3UnknownDurationCeiling;
        }

        double outputSeconds = remainingTicks / 10000000.0 * 1000.0 / Math.Max(1, ratePerMille);
        return TimeSpan.FromSeconds(outputSeconds + 120);
    }

    /// <summary>
    /// Wait for ffmpeg's first MP3 output bytes before answering. The FAST
    /// exit is the full 45s burst (at the Phase-0 measured throughput it lands
    /// in well under a second); the CEILING decision keeps the family's bar,
    /// NOT the burst bar (the merge-round B3 finding: the legacy first-segment
    /// wait accepted ONE segment (~0.5x output realtime) in ~20s, while
    /// demanding the whole burst in 10s was a 4.5x floor that killed a healthy
    /// encode under a transient source stall). At the ceiling: a LIVE process
    /// with ANY output bytes serves anyway (the paced serve block-waits at the
    /// write head by design, and the monitor's stall budget owns genuine
    /// slowness); only a live process with ZERO bytes, or a dead process with
    /// no output, kills the encode and answers the family's 500.
    /// </summary>
    /// <param name="ffmpegProcess">The started ffmpeg process (caller-owned until this returns).</param>
    /// <param name="partPath">The growing output file.</param>
    /// <param name="activeEncode">The encode's handle; the failure path's clear is its KillAndClear.</param>
    /// <param name="itemId">The item ID (failure logging).</param>
    /// <param name="ratePerMille">The rate (failure logging).</param>
    /// <returns>The failure response to answer with, or null when the first frames appeared.</returns>
    private async Task<ActionResult?> WaitForFirstSpeedMp3FramesAsync(
        Process ffmpegProcess,
        string partPath,
        ActiveEncodeHandle activeEncode,
        string itemId,
        int ratePerMille)
    {
        long burstBytes = (long)(PacedProgressiveMp3Result.DefaultBurstSeconds * PacedProgressiveMp3Result.DefaultBytesPerSecond);
        TimeSpan ceiling = SpeedMp3FirstFramesCeilingForTest ?? SpeedMp3FirstFramesCeiling;
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < ceiling)
        {
#pragma warning disable CA3003 // partPath derived from GUID-validated itemId upstream
            var info = new FileInfo(partPath);
#pragma warning restore CA3003
            if (info.Exists && info.Length >= burstBytes)
            {
                return null;
            }

            if (ffmpegProcess.HasExited)
            {
                // A small content item can complete before reaching the
                // burst size: any bytes at all with a finished process are a
                // complete (if small) file, so serve it.
                if (info.Exists && info.Length > 0)
                {
                    _logger.LogDebug("VideoAudio audio-speed MP3: encode for item {ItemId} (rate={RatePerMille}/1000) completed within the first-frames window ({Bytes} bytes)", itemId, ratePerMille, info.Length);
                    return null;
                }

                break;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        // The ceiling (or a dead process with no output) is the decision
        // point. A live process that produced ANY bytes is a slow writer, not
        // a failed one: serve paced and let the monitor's stall budget own
        // the slowness (killing here would fail a launch the architecture
        // exists to make resilient).
#pragma warning disable CA3003 // partPath derived from GUID-validated itemId upstream
        var deadlineInfo = new FileInfo(partPath);
#pragma warning restore CA3003
        if (!ffmpegProcess.HasExited && deadlineInfo.Exists && deadlineInfo.Length > 0)
        {
            _logger.LogDebug(
                "VideoAudio audio-speed MP3: first frames for item {ItemId} (rate={RatePerMille}/1000) still below the burst bar at the {Ceiling}s ceiling with the encode running ({Bytes} bytes); serving paced, the monitor's stall budget owns slow sources",
                itemId, ratePerMille, ceiling.TotalSeconds, deadlineInfo.Length);
            return null;
        }

        _logger.LogWarning(
            "VideoAudio audio-speed MP3: ffmpeg failed to produce first frames for item {ItemId} (rate={RatePerMille}/1000, exit code {ExitCode})",
            itemId, ratePerMille, SafeExitCode(ffmpegProcess));
        activeEncode.KillAndClear(ffmpegProcess);
        return StatusCode(500, new { error = "Audio speed MP3 generation failed" });
    }

    /// <summary>
    /// JF-1018 merge-round B3 test seam (the HlsMonitorStallBudgetOverride
    /// convention): when non-null, replaces the first-frames wait's ceiling so
    /// the deadline decision (serve-anyway on partial bytes with a live
    /// writer; kill on zero bytes) is pinnable without a 10s wall-clock test.
    /// </summary>
    internal TimeSpan? SpeedMp3FirstFramesCeilingForTest { get; set; }

    /// <summary>
    /// Build the atempo to libmp3lame 192k stereo progressive MP3 arguments
    /// (JF-1018): the same input-seek and atempo head as the legacy HLS
    /// builder (one definition of the seek/atempo semantics while both
    /// transports live), with the MP3 tail replacing the HLS event tail.
    /// libmp3lame at ~192k stereo measured ~78x OUTPUT realtime on the
    /// deployment host (JF-1018 Phase 0), far above the paced serve's 1x
    /// need. ffmpeg's mp3 muxer writes the Xing/Info header and seeks back
    /// to fix it at completion, so the COMPLETED cache file carries a
    /// truthful duration header, while the growing phase serves the
    /// placeholder header a radio-style reader treats as an unknown-length
    /// live stream (exactly the no-Content-Length contract the paced serve
    /// answers under).
    /// </summary>
    /// <param name="sourceUrl">Static stream URL of the source item (ffmpeg input).</param>
    /// <param name="startTicks">CONTENT start position in .NET ticks (0 to encode from the beginning).</param>
    /// <param name="ratePerMille">Playback rate in per-mille form (atempo = perMille/1000).</param>
    /// <param name="outputPath">The growing output file path (SpeedMp3PartialFileName).</param>
    /// <returns>List of ffmpeg arguments (one token per entry).</returns>
    internal static List<string> BuildAudioSpeedMp3FfmpegArguments(
        string sourceUrl,
        long startTicks,
        int ratePerMille,
        string outputPath)
    {
        var args = new List<string>();

        // Input seek BEFORE -i: the served output timeline starts at 0 for
        // the content position (the JF-636 shape both transports share).
        if (startTicks > 0)
        {
            args.Add("-ss");
            args.Add(FormatSecondsInvariant(startTicks));
        }

        args.Add("-i");
        args.Add(sourceUrl);

        // Audio ONLY: the AudioPlayer surface has no video.
        args.Add("-map");
        args.Add("0:a:0");

        // atempo (one instance covers the whole served 0.75..2.0 range), then
        // the measured-throughput MP3 encode.
        args.Add("-af");
        args.Add($"atempo={(ratePerMille / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
        args.Add("-c:a");
        args.Add("libmp3lame");
        args.Add("-b:a");
        args.Add("192k");
        args.Add("-ac");
        args.Add("2");

        // Progressive MP3: one growing file, no segments, no playlist.
        args.Add("-f");
        args.Add("mp3");
        args.Add("-y");
        args.Add(outputPath);

        return args;
    }

    /// <summary>
    /// The encode-gate cache-budget estimate for a progressive speed MP3
    /// (the JF-428 headroom input): the output bytes at CBR 192kbps over
    /// the OUTPUT duration (remaining content scaled by the inverse rate,
    /// the JF-636 review's output-not-content rule). An unknown duration
    /// reserves one hour's output (the FlatHourlyEncodeBytes floor
    /// convention; under-reserving is the failure that matters).
    /// </summary>
    /// <param name="remainingTicks">The remaining CONTENT duration in ticks (0 when unknown).</param>
    /// <param name="ratePerMille">The playback rate in per-mille form.</param>
    /// <returns>The estimated on-disk size of the completed encode.</returns>
    internal static long EstimateSpeedMp3EncodeBytes(long remainingTicks, int ratePerMille)
    {
        const long bytesPerOutputSecond = (long)PacedProgressiveMp3Result.DefaultBytesPerSecond;
        if (remainingTicks <= 0)
        {
            return 3600L * bytesPerOutputSecond;
        }

        double outputSeconds = remainingTicks / 10000000.0 * 1000.0 / Math.Max(1, ratePerMille);
        return (long)(outputSeconds * bytesPerOutputSecond);
    }

    /// <summary>
    /// Start the progressive speed encode's background monitor (the
    /// StartHlsMonitor convention): owns the process's exit wait, the
    /// stall kill, the COMPLETION RENAME (the consult's change 5: an
    /// exit-0 encode's partial becomes the completed static MP3
    /// atomically), the encode flag clear, and the process disposal.
    /// </summary>
    private void StartSpeedMp3Monitor(
        Process process,
        string partPath,
        string completedPath,
        ActiveEncodeHandle activeEncode,
        string itemId,
        int ratePerMille,
        long startTicks)
        => _ = MonitorFfmpegSpeedMp3Async(process, partPath, completedPath, activeEncode, itemId, ratePerMille, startTicks);

    /// <summary>
    /// Monitor a progressive speed MP3 encode: wait for the process to exit
    /// (extending while the output file keeps growing, the file-length twin
    /// of <c>WaitForExitOrEncodeStallAsync</c>, needed because a single
    /// growing file does not update the DIRECTORY mtime a directory walk
    /// would read), kill a stalled encode, RENAME the output to the
    /// completed name on a clean exit (the completed-encode cache of the
    /// consult's change 5: the rename is atomic, so the completed name
    /// exists only complete), and run the post-encode eviction sweep. The
    /// finally's generation-aware clear and disposal mirror
    /// <c>MonitorFfmpegHlsAsync</c>.
    /// </summary>
    /// <param name="process">The encode process (owned and disposed here).</param>
    /// <param name="partPath">The growing output file.</param>
    /// <param name="completedPath">The completed name the output renames to on a clean exit.</param>
    /// <param name="activeEncode">The encode's handle; the finally clears generation-aware.</param>
    /// <param name="itemId">The item ID (logging).</param>
    /// <param name="ratePerMille">The rate (logging).</param>
    /// <param name="startTicks">The encode's content start (logging).</param>
    private async Task MonitorFfmpegSpeedMp3Async(
        Process process,
        string partPath,
        string completedPath,
        ActiveEncodeHandle activeEncode,
        string itemId,
        int ratePerMille,
        long startTicks)
    {
        // The fixed non-transcode stall ceiling (the family's default tier);
        // the test seam override applies here exactly as for the HLS monitors.
        TimeSpan stallBudget = HlsMonitorStallBudgetOverride ?? TimeSpan.FromMinutes(30);
        try
        {
            bool stalled = await WaitForExitOrMp3GrowthStallAsync(process, partPath, stallBudget).ConfigureAwait(false);
            if (stalled)
            {
                _logger.LogWarning(
                    "VideoAudio audio-speed MP3: encoding STALLED for item {ItemId} (rate={RatePerMille}/1000, start={StartTicks}): no output growth for {StallBudget}",
                    itemId, ratePerMille, startTicks, stallBudget);
                TryKillLiveProcess(
                    process,
                    "VideoAudio audio-speed MP3: killing the stalled encode for item {ItemId} (no output growth for {StallBudget})",
                    itemId, stallBudget);
                return;
            }

            int exitCode = SafeExitCode(process);
            if (exitCode == 0)
            {
#pragma warning disable CA3003 // paths derived from GUID-validated itemId upstream
                // The byte count reads BEFORE the move (the code-review F7
                // finding): reading it after would let a concurrent eviction
                // that deletes the just-renamed file turn the success log into
                // a false "rename failed" verdict.
                long completedBytes = PartFileLength(partPath);
                try
                {
                    System.IO.File.Move(partPath, completedPath);
                    _logger.LogInformation(
                        "VideoAudio audio-speed MP3: encode complete for item {ItemId} (rate={RatePerMille}/1000, start={StartTicks}): {Bytes} bytes renamed to the completed cache; later plays serve the static file",
                        itemId, ratePerMille, startTicks, completedBytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // No rename, no completed cache: the partial stays as
                    // debris (cleaned by the next same-key encode) and later
                    // plays re-encode; a broken completion never serves as
                    // static.
                    _logger.LogWarning(ex, "VideoAudio audio-speed MP3: completed encode rename failed for item {ItemId}; the completed cache stays cold", itemId);
                }
#pragma warning restore CA3003
            }
            else
            {
                _logger.LogWarning(
                    "VideoAudio audio-speed MP3: encoding FAILED for item {ItemId} (rate={RatePerMille}/1000): ffmpeg exit code {ExitCode}; the partial stays as debris",
                    itemId, ratePerMille, exitCode);
            }

            // Background eviction: don't block (the family's post-encode sweep).
            _ = Task.Run(() => _cache.EvictIfNeeded(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VideoAudio audio-speed MP3: ffmpeg monitoring failed for item {ItemId}", itemId);
        }
        finally
        {
            // Generation-aware clear (the family's finally contract): only
            // the generation that set its art-tick slot may clear it.
            activeEncode.Clear();
            process.Dispose();
        }
    }

    /// <summary>
    /// The file-growth twin of <c>WaitForExitOrEncodeStallAsync</c>: wait for
    /// the process to exit, extending the wait while the output FILE keeps
    /// growing (a single growing file never updates its directory's mtime,
    /// so the directory-walk progress signal the HLS monitors use is blind
    /// here). The growth evidence is <see cref="FileInfo.Length"/> across
    /// polls.
    /// </summary>
    /// <param name="process">The ffmpeg process to wait on.</param>
    /// <param name="partPath">The growing output file (progress evidence source).</param>
    /// <param name="stallBudget">The no-progress window before declaring a stall.</param>
    /// <returns>True when the budget elapsed with no growth (a hung encode to kill); false when the process exited.</returns>
    private async Task<bool> WaitForExitOrMp3GrowthStallAsync(Process process, string partPath, TimeSpan stallBudget)
    {
        long lastLength = PartFileLength(partPath);
        while (true)
        {
            using var stallCts = new CancellationTokenSource(stallBudget);
            try
            {
                await process.WaitForExitAsync(stallCts.Token).ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException)
            {
                long observed = PartFileLength(partPath);
                if (observed <= lastLength)
                {
                    return true;
                }

                lastLength = observed;
                _logger.LogInformation("VideoAudio audio-speed MP3: encode still writing after {StallBudget} without exiting (slow source?), extending the monitor budget", stallBudget);
            }
        }
    }

    private static long PartFileLength(string partPath)
    {
        try
        {
#pragma warning disable CA3003 // partPath derived from GUID-validated itemId upstream
            var info = new FileInfo(partPath);
#pragma warning restore CA3003
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
