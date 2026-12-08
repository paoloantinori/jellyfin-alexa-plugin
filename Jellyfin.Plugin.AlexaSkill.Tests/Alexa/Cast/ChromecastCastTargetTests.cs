using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// The Chromecast cast target tests (JF-1011): a scripted fake channel plays the
/// receiver (RECEIVER_STATUS with a transportId, MEDIA_STATUS acks, heartbeat PINGs)
/// so the launch flow, the failure paths, and the tail's per-request inserts are
/// asserted on the frames the client actually sends. The wire shapes are the ones the
/// spike measured live (claudedocs/spike_chromecast-cast-arm_2026-12-08.md).
/// </summary>
public sealed class ChromecastCastTargetTests
{
    private const string TransportId = "338a4a19-3088-43d3-95ff-f9128e8eb890";

    private static CastTrack Track(int n, string url = "https://example.org/stream.mp3?token=t")
        => new(Guid.NewGuid(), $"Track {n}", "Artist", "Album", "mp3", TimeSpan.FromMinutes(3), url);

    /// <summary>A fake channel: records every sent frame, answers from a scripted queue of receiver frames.</summary>
    private sealed class FakeChannel : ChromecastCastTarget.IChromecastChannel
    {
        private readonly Queue<(string Namespace, string Payload)> _scripted = new();
        public List<(string Namespace, string Destination, string Payload)> Sent { get; } = new();

        /// <summary>Scripts receiver answers; each frame carries its OWN namespace (a media
        /// answer on the media namespace, a receiver answer on the receiver namespace), the
        /// shape the wait loops select on.</summary>
        public FakeChannel Script(params (string Namespace, string Payload)[] frames)
        {
            foreach (var frame in frames)
            {
                _scripted.Enqueue(frame);
            }

            return this;
        }

        public Task SendAsync(string @namespace, string destinationId, string payloadJson)
        {
            Sent.Add((@namespace, destinationId, payloadJson));
            return Task.CompletedTask;
        }

        public Task<CastV2Message> ReadAsync(CancellationToken cancellationToken)
        {
            if (_scripted.Count == 0)
            {
                // The "unreachable/idle" shape: never answers; the caller's budget decides.
                cancellationToken.WaitHandle.WaitOne(200);
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(new CastV2Message("receiver-0", "sender-x", ChromecastCastTarget.HeartbeatNamespace, "{\"type\":\"PONG\"}"));
            }

            (string ns, string payload) = _scripted.Dequeue();
            return Task.FromResult(new CastV2Message("receiver-0", "sender-x", ns, payload));
        }

        public void Close()
        {
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The happy-path script: receiver ack + N media-ns frames. A LAUNCH
    /// consumes one media frame (the session id); an INSERT consumes three (session
    /// id, the QUEUE_CHANGE broadcast the receiver emits first, the ack): the dedicated
    /// tail tests script those three by hand, so no current AckChannel user exercises
    /// an insert.</summary>
    private static FakeChannel AckChannel(int mediaSessionId = 1, int mediaFrames = 1)
    {
        var channel = new FakeChannel().Script((ChromecastCastTarget.ReceiverNamespace, ReceiverStatusPayload()));
        for (int i = 0; i < mediaFrames; i++)
        {
            channel.Script((ChromecastCastTarget.MediaNamespace, MediaStatusPayload(mediaSessionId)));
        }

        return channel;
    }

    private static string ReceiverStatusPayload() => JsonSerializer.Serialize(new
    {
        type = "RECEIVER_STATUS",
        status = new { applications = new[] { new { appId = ChromecastCastTarget.DefaultMediaReceiverAppId, transportId = TransportId, displayName = "Default Media Receiver" } } },
    });

    private static string MediaStatusPayload(int mediaSessionId = 1) => JsonSerializer.Serialize(new
    {
        type = "MEDIA_STATUS",
        status = new[] { new { mediaSessionId, playerState = "IDLE" } },
    });

    private static ChromecastCastTarget TargetWith(FakeChannel channel)
        => new((_, _) => Task.FromResult<ChromecastCastTarget.IChromecastChannel>(channel), NullLogger<ChromecastCastTarget>.Instance);

    private static CastRequest RequestWith(IReadOnlyList<CastTrack> tracks, Func<CancellationToken, Task<IReadOnlyList<CastTrack>?>>? fetchMore = null)
        => new("192.168.21.149", tracks, fetchMore);

    [Theory]
    [InlineData("chromecast", true)]
    [InlineData("Chromecast", true)]
    [InlineData("CHROMECAST", true)]
    [InlineData("sonos", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void Matches_OwnsTheChromecastKindOnly(string? kind, bool expected)
    {
        var target = TargetWith(new FakeChannel());
        Assert.Equal(expected, target.Matches(new CastTargetBinding { DeviceId = "d", Host = "h", TargetKind = kind }));
    }

    [Fact]
    public async Task TryLaunch_HappyPath_SendsTheSpikeSequenceAndAcks()
    {
        var channel = AckChannel();
        var target = TargetWith(channel);
        var tracks = new[] { Track(1), Track(2) };

        CastOutcome outcome = await target.TryLaunchAsync(RequestWith(tracks), CancellationToken.None);

        Assert.Equal(CastOutcome.Launched, outcome);
        // The spike's sequence: CONNECT receiver-0, LAUNCH, [RECEIVER_STATUS read],
        // CONNECT transportId, QUEUE_LOAD to the transportId.
        Assert.Equal(ChromecastCastTarget.ConnectNamespace, channel.Sent[0].Namespace);
        Assert.Equal("receiver-0", channel.Sent[0].Destination);
        Assert.Contains("\"LAUNCH\"", channel.Sent[1].Payload);
        Assert.Equal(ChromecastCastTarget.ReceiverNamespace, channel.Sent[1].Namespace);
        Assert.Equal(ChromecastCastTarget.ConnectNamespace, channel.Sent[2].Namespace);
        Assert.Equal(TransportId, channel.Sent[2].Destination);
        Assert.Equal(ChromecastCastTarget.MediaNamespace, channel.Sent[3].Namespace);
        Assert.Equal(TransportId, channel.Sent[3].Destination);
        Assert.Contains("\"QUEUE_LOAD\"", channel.Sent[3].Payload);
    }

    [Fact]
    public async Task TryLaunch_QueueLoadCarriesEveryTrackUrlAndAutoplay()
    {
        var channel = AckChannel();
        var target = TargetWith(channel);
        var tracks = new[] { Track(1, "https://example.org/1.mp3?token=a"), Track(2, "https://example.org/2.mp3?token=b") };

        await target.TryLaunchAsync(RequestWith(tracks), CancellationToken.None);

        string queueLoad = channel.Sent.Single(s => s.Payload.Contains("QUEUE_LOAD")).Payload;
        using JsonDocument document = JsonDocument.Parse(queueLoad);
        JsonElement items = document.RootElement.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("https://example.org/1.mp3?token=a", items[0].GetProperty("media").GetProperty("contentId").GetString());
        Assert.Equal("https://example.org/2.mp3?token=b", items[1].GetProperty("media").GetProperty("contentId").GetString());
        Assert.True(items[0].GetProperty("autoplay").GetBoolean());
        Assert.Equal("REPEAT_OFF", document.RootElement.GetProperty("repeatMode").GetString());
    }

    [Fact]
    public async Task TryLaunch_LoadFailed_Fails()
    {
        var channel = new FakeChannel().Script((ChromecastCastTarget.ReceiverNamespace, ReceiverStatusPayload()), (ChromecastCastTarget.MediaNamespace, "{\"type\":\"LOAD_FAILED\"}"));
        var target = TargetWith(channel);

        CastOutcome outcome = await target.TryLaunchAsync(RequestWith(new[] { Track(1) }), CancellationToken.None);
        Assert.Equal(CastOutcome.Failed, outcome);
    }

    [Fact]
    public async Task TryLaunch_NoTransportIdWithinBudget_Fails()
    {
        // The receiver that never answers: the budget (100ms here) must decide, and no
        // QUEUE_LOAD may have been sent.
        var channel = new FakeChannel();
        var target = TargetWith(channel);
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        CastOutcome outcome = await target.TryLaunchAsync(RequestWith(new[] { Track(1) }), budget.Token);
        Assert.Equal(CastOutcome.Failed, outcome);
        Assert.DoesNotContain(channel.Sent, s => s.Payload.Contains("QUEUE_LOAD"));
    }

    [Fact]
    public async Task TryLaunch_EmptyHostOrTracks_NotApplicable()
    {
        var target = TargetWith(new FakeChannel());
        Assert.Equal(CastOutcome.NotApplicable, await target.TryLaunchAsync(new CastRequest(" ", new[] { Track(1) }, null), CancellationToken.None));
        Assert.Equal(CastOutcome.NotApplicable, await target.TryLaunchAsync(new CastRequest("h", Array.Empty<CastTrack>(), null), CancellationToken.None));
    }

    [Fact]
    public async Task TryLaunch_TailInsertsTheOverflowPerRequest()
    {
        // First connection: the launch. Later connections: the tail's QUEUE_INSERT
        // (whose ack is also read, hence the extra media frame on the tail channel;
        // the QUEUE_CHANGE broadcast the receiver emits before the ack is scripted in
        // to pin that the ack reader steps over it).
        var launchChannel = AckChannel();
        var tailChannel = new FakeChannel()
            .Script((ChromecastCastTarget.ReceiverNamespace, ReceiverStatusPayload()))
            .Script((ChromecastCastTarget.MediaNamespace, MediaStatusPayload(1)))
            .Script((ChromecastCastTarget.MediaNamespace, "{\"type\":\"QUEUE_CHANGE\",\"changeType\":\"INSERT\",\"itemIds\":[2],\"sequenceNumber\":1}"))
            .Script((ChromecastCastTarget.MediaNamespace, MediaStatusPayload(1)));
        var channels = new Queue<FakeChannel>(new[] { launchChannel, tailChannel });
        var target = new ChromecastCastTarget((_, _) => Task.FromResult<ChromecastCastTarget.IChromecastChannel>(channels.Dequeue()), NullLogger<ChromecastCastTarget>.Instance);

        string launchUrl1 = "https://example.org/1.mp3?token=a";
        string launchUrl2 = "https://example.org/2.mp3?token=b";
        string continuationUrl = "https://example.org/9.mp3?token=c";
        var continuation = new Queue<IReadOnlyList<CastTrack>?>(new IReadOnlyList<CastTrack>?[]
        {
            new[] { Track(9, continuationUrl) },
            null,
        });

        CastOutcome outcome = await target.TryLaunchAsync(
            RequestWith(new[] { Track(1, launchUrl1), Track(2, launchUrl2) }, ct => Task.FromResult(continuation.Count > 0 ? continuation.Dequeue() : null)),
            CancellationToken.None);
        Assert.Equal(CastOutcome.Launched, outcome);

        // The launch batch is WHOLE in the QUEUE_LOAD (the arm's design point; the
        // altitude round's finding 1 pinned this after the Sonos-premise copy made the
        // tail re-enqueue tracks 2..N).
        string queueLoad = launchChannel.Sent.Single(s => s.Payload.Contains("QUEUE_LOAD")).Payload;
        using (JsonDocument document = JsonDocument.Parse(queueLoad))
        {
            JsonElement items = document.RootElement.GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            Assert.Equal(launchUrl1, items[0].GetProperty("media").GetProperty("contentId").GetString());
            Assert.Equal(launchUrl2, items[1].GetProperty("media").GetProperty("contentId").GetString());
        }

        // The tail rides a Task.Run: give it a bounded moment to finish.
        Assert.True(await TestHelpers.WaitUntilAsync(
            () => tailChannel.Sent.Any(s => s.Payload.Contains("QUEUE_INSERT")),
            TimeSpan.FromSeconds(5)), "the tail never sent its QUEUE_INSERT");

        string insert = tailChannel.Sent.Single(s => s.Payload.Contains("QUEUE_INSERT")).Payload;
        using (JsonDocument document2 = JsonDocument.Parse(insert))
        {
            Assert.Equal(1, document2.RootElement.GetProperty("mediaSessionId").GetInt32());
            JsonElement items = document2.RootElement.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal(continuationUrl, items[0].GetProperty("media").GetProperty("contentId").GetString());

            // The JF-1013 contract: QUEUE_INSERT (never QUEUE_UPDATE+items, which the
            // receiver refuses with INVALID_PARAMS after a variable number of pages),
            // items autoplay=true (false stalls the queue when it reaches the item) and
            // NO itemId (a set itemId on an insert is an INVALID_PARAMS refusal), and
            // no currentItemId/insertBefore (append-only must not touch the item playing).
            Assert.True(items[0].GetProperty("autoplay").GetBoolean());
            Assert.False(items[0].TryGetProperty("itemId", out _));
            Assert.False(document2.RootElement.TryGetProperty("currentItemId", out _));
            Assert.False(document2.RootElement.TryGetProperty("insertBefore", out _));
        }

        Assert.DoesNotContain(tailChannel.Sent, s => s.Payload.Contains("QUEUE_UPDATE"));
    }

    [Fact]
    public void BuildQueueInsert_EveryItemCarriesTheAppendContract()
    {
        // Multi-page tail items (the JF-1013 shape contract): QUEUE_INSERT, every item
        // autoplay with NO itemId, no currentItemId/insertBefore (append at the end,
        // the playing item untouched), mediaSessionId carried.
        string payload = ChromecastCastTarget.BuildQueueInsert(7, new[] { Track(1), Track(2), Track(3) });
        using JsonDocument document = JsonDocument.Parse(payload);
        Assert.Equal("QUEUE_INSERT", document.RootElement.GetProperty("type").GetString());
        Assert.Equal(7, document.RootElement.GetProperty("mediaSessionId").GetInt32());
        Assert.False(document.RootElement.TryGetProperty("currentItemId", out _));
        Assert.False(document.RootElement.TryGetProperty("insertBefore", out _));
        JsonElement items = document.RootElement.GetProperty("items");
        Assert.Equal(3, items.GetArrayLength());
        foreach (JsonElement item in items.EnumerateArray())
        {
            Assert.True(item.GetProperty("autoplay").GetBoolean());
            Assert.False(item.TryGetProperty("itemId", out _));
            Assert.Equal("BUFFERED", item.GetProperty("media").GetProperty("streamType").GetString());
        }
    }

    [Fact]
    public async Task TryLaunch_RefusedInsertAbortsTheTailWithOneWarning()
    {
        // The receiver's refusal (the JF-1013 INVALID_REQUEST/INVALID_PARAMS class):
        // the tail must abort with the one-warning contract, never log the page as
        // inserted.
        var logRecords = new List<(LogLevel Level, string Message)>();
        using var loggerFactory = TestCaptureLogger.CreateCaptureLoggerFactory(logRecords);
        var launchChannel = AckChannel();
        var tailChannel = new FakeChannel()
            .Script((ChromecastCastTarget.ReceiverNamespace, ReceiverStatusPayload()))
            .Script((ChromecastCastTarget.MediaNamespace, MediaStatusPayload(1)))
            .Script((ChromecastCastTarget.MediaNamespace, "{\"type\":\"INVALID_REQUEST\",\"reason\":\"INVALID_PARAMS\",\"requestId\":9}"));
        var channels = new Queue<FakeChannel>(new[] { launchChannel, tailChannel });
        var target = new ChromecastCastTarget((_, _) => Task.FromResult<ChromecastCastTarget.IChromecastChannel>(channels.Dequeue()), loggerFactory.CreateLogger<ChromecastCastTarget>());

        CastOutcome outcome = await target.TryLaunchAsync(
            RequestWith(new[] { Track(1) }, ct => Task.FromResult<IReadOnlyList<CastTrack>?>(new[] { Track(9) })),
            CancellationToken.None);
        Assert.Equal(CastOutcome.Launched, outcome);

        Assert.True(await TestHelpers.WaitUntilAsync(
            () => TestCaptureLogger.Snapshot(logRecords).Any(r =>
                r.Level == LogLevel.Warning && r.Message.Contains("queue tail interrupted", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(5)), "the refused insert never aborted the tail");
        // 0 inserted: the refused page must not be counted as inserted (the exception
        // detail, where the receiver's INVALID_REQUEST rides, is the ILogger exception
        // argument, which the capture format does not fold into the message), and the
        // ONE-warning contract is pinned by Single (code-review N4: a future inner
        // catch logging per page must fail here, not pass silently).
        var snapshot = TestCaptureLogger.Snapshot(logRecords);
        var tailWarnings = snapshot.Where(r => r.Level == LogLevel.Warning && r.Message.Contains("queue tail interrupted", StringComparison.Ordinal)).ToList();
        Assert.Single(tailWarnings);
        Assert.Contains(tailWarnings, r => r.Message.Contains("queue tail interrupted after 0 inserted track(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TryLaunch_GoneSessionAbortsTheTailWithoutSpinning()
    {
        // The insert path's failOnEmptyStatus (code-review N1): a gone media session
        // answers MEDIA_STATUS status:[] and must abort the tail immediately, never
        // spin on read slices until the 30s tail timeout while holding the host mutex.
        var logRecords = new List<(LogLevel Level, string Message)>();
        using var loggerFactory = TestCaptureLogger.CreateCaptureLoggerFactory(logRecords);
        var launchChannel = AckChannel();
        var tailChannel = new FakeChannel()
            .Script((ChromecastCastTarget.ReceiverNamespace, ReceiverStatusPayload()))
            .Script((ChromecastCastTarget.MediaNamespace, "{\"type\":\"MEDIA_STATUS\",\"status\":[]}"));
        var channels = new Queue<FakeChannel>(new[] { launchChannel, tailChannel });
        var target = new ChromecastCastTarget((_, _) => Task.FromResult<ChromecastCastTarget.IChromecastChannel>(channels.Dequeue()), loggerFactory.CreateLogger<ChromecastCastTarget>());

        CastOutcome outcome = await target.TryLaunchAsync(
            RequestWith(new[] { Track(1) }, ct => Task.FromResult<IReadOnlyList<CastTrack>?>(new[] { Track(9) })),
            CancellationToken.None);
        Assert.Equal(CastOutcome.Launched, outcome);

        Assert.True(await TestHelpers.WaitUntilAsync(
            () => TestCaptureLogger.Snapshot(logRecords).Any(r =>
                r.Level == LogLevel.Warning && r.Message.Contains("queue tail interrupted after 0 inserted", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(5)), "the gone session never aborted the tail");
    }

    [Theory]
    [InlineData("STOP")]
    [InlineData("PAUSE")]
    [InlineData("PLAY")]
    public async Task TryTransportCommand_ExecutesOnTheLiveSession(string commandType)
    {
        var channel = AckChannel(mediaFrames: 2);
        var target = TargetWith(channel);
        var command = commandType switch
        {
            "STOP" => CastTransportCommand.Stop,
            "PAUSE" => CastTransportCommand.Pause,
            _ => CastTransportCommand.Resume,
        };

        bool executed = await target.TryTransportCommandAsync("192.168.21.149", command, CancellationToken.None);

        Assert.True(executed);
        var commandFrame = channel.Sent.Single(s => s.Payload.Contains($"\"{commandType}\""));
        Assert.Equal(ChromecastCastTarget.MediaNamespace, commandFrame.Namespace);
        Assert.Contains("\"mediaSessionId\":1", commandFrame.Payload);
    }

    [Fact]
    public async Task TryTransportCommand_NoApp_ReturnsFalse()
    {
        // The idle screen (applications-less RECEIVER_STATUS): the command must
        // decline, so the caller falls through to the ordinary Echo answer.
        var channel = new FakeChannel().Script((ChromecastCastTarget.ReceiverNamespace, "{\"type\":\"RECEIVER_STATUS\",\"status\":{}}"));
        var target = TargetWith(channel);

        Assert.False(await target.TryTransportCommandAsync("192.168.21.149", CastTransportCommand.Stop, CancellationToken.None));
        Assert.DoesNotContain(channel.Sent, s => s.Payload.Contains("\"STOP\""));
    }

    [Fact]
    public async Task TryTransportCommand_EmptyHost_ReturnsFalse()
        => Assert.False(await TargetWith(new FakeChannel()).TryTransportCommandAsync(" ", CastTransportCommand.Stop, CancellationToken.None));

    [Fact]
    public async Task TryLaunch_NoFetchMore_NeverSendsAQueueInsert()
    {
        // A complete-by-construction queue (no FetchMore): the whole batch rides the
        // QUEUE_LOAD and the tail does not even START, so nothing may ever send a
        // QUEUE_INSERT (the duplicate-enqueue regression class the altitude round
        // caught, pinned at its root shape).
        var launchChannel = AckChannel();
        var channels = new Queue<FakeChannel>(new[] { launchChannel });
        var target = new ChromecastCastTarget((_, _) => Task.FromResult<ChromecastCastTarget.IChromecastChannel>(channels.Dequeue()), NullLogger<ChromecastCastTarget>.Instance);

        CastOutcome outcome = await target.TryLaunchAsync(RequestWith(new[] { Track(1), Track(2), Track(3) }), CancellationToken.None);
        Assert.Equal(CastOutcome.Launched, outcome);

        await Task.Delay(300);
        Assert.DoesNotContain(launchChannel.Sent, s => s.Payload.Contains("QUEUE_INSERT"));
        Assert.Empty(channels);
    }

    [Fact]
    public async Task TryLaunch_NewerCastAbortsTheStaleTail()
    {
        var logRecords = new List<(LogLevel Level, string Message)>();
        using var loggerFactory = TestCaptureLogger.CreateCaptureLoggerFactory(logRecords);
        var launchChannel = AckChannel();
        var channels = new Queue<FakeChannel>(new[] { launchChannel });
        var target = new ChromecastCastTarget((_, _) => Task.FromResult<ChromecastCastTarget.IChromecastChannel>(channels.Dequeue()), loggerFactory.CreateLogger<ChromecastCastTarget>());

        // ONE launch track + the gated FetchMore: the tail's first loop iteration has an
        // empty pending list, so it parks INSIDE FetchMore without ever touching a
        // channel (with a second track the tail would race the test's channel enqueues).
        var gate = new TaskCompletionSource<IReadOnlyList<CastTrack>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CastOutcome first = await target.TryLaunchAsync(
            RequestWith(new[] { Track(1) }, _ => gate.Task),
            CancellationToken.None);
        Assert.Equal(CastOutcome.Launched, first);

        // A second launch on the SAME host bumps the generation.
        var secondLaunch = AckChannel();
        channels.Enqueue(secondLaunch);
        CastOutcome second = await target.TryLaunchAsync(RequestWith(new[] { Track(1) }), CancellationToken.None);
        Assert.Equal(CastOutcome.Launched, second);

        // Releasing the parked page NOW makes the first tail stale: it must abort on the
        // generation check BEFORE sending anything on a new connection. The wait is on
        // the abort's own warning line (positive proof the continuation ran), never a
        // fixed sleep that could pass vacuously.
        var staleTailChannel = new FakeChannel();
        channels.Enqueue(staleTailChannel);
        gate.SetResult(new[] { Track(9) });

        Assert.True(await TestHelpers.WaitUntilAsync(
            () => TestCaptureLogger.Snapshot(logRecords).Any(r => r.Message.Contains("queue tail interrupted", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(5)), "the stale tail never reported its abort");
        Assert.Empty(staleTailChannel.Sent);
    }

    [Theory]
    [InlineData("192.168.21.149", "192.168.21.149:8009")]
    [InlineData("192.168.21.149:8009", "192.168.21.149:8009")]
    [InlineData("cast.lan", "cast.lan:8009")]
    public void DialTarget_AppendsTheDefaultPortOnlyWhenAbsent(string host, string expected)
        => Assert.Equal(expected, ChromecastCastTarget.DialTarget(host));

    [Theory]
    [InlineData("http://192.168.21.149")]
    [InlineData("  ")]
    public void DialTarget_RejectsSchemeBearingAndEmptyHosts(string host)
        => Assert.Throws<InvalidOperationException>(() => ChromecastCastTarget.DialTarget(host));
}
