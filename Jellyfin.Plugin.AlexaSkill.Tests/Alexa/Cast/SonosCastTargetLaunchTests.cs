using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// The launch sequence of the Sonos cast target (JF-923.5, design sections 7+8) exercised
/// end to end against a local fake AVTransport service on the dev box (no Sonos needed):
/// the non-destructive ordering, the response-derived positions, the
/// <c>RemoveTrackRangeFromQueue</c> carrying the append's UpdateID, the one-shot stray-row
/// cleanup, the budget expiry, and the per-host generation abort of a stale tail.
/// </summary>
public class SonosCastTargetLaunchTests
{
    private static CastTrack Track(int n) => new(Guid.NewGuid(), $"Track {n}", "Artist", "Album", "mp3", TimeSpan.FromSeconds(100), $"https://jf/stream/{n}");

    private static async Task<int> AppendAsync(
        IReadOnlyList<CastTrack> tracks,
        Func<CancellationToken, Task<IReadOnlyList<CastTrack>?>>? fetchMore,
        FakeSonos sonos,
        string host,
        int budgetMs)
    {
        var target = new SonosCastTarget(new HttpClient(), NullLogger<SonosCastTarget>.Instance);
        using var budget = new CancellationTokenSource(budgetMs);
        CastOutcome outcome = await target.TryLaunchAsync(new CastRequest(host, tracks, fetchMore), budget.Token);
        return outcome switch
        {
            CastOutcome.Launched => 0,
            CastOutcome.Failed => 1,
            _ => 2,
        };
    }

    [Fact]
    public async Task Launch_FailedFirstAppend_NoContentAffectingStepRuns()
    {
        using var sonos = new FakeSonos();
        sonos.ExistingQueueRows = 3;

        // The SINGLE pre-Play append fails: the launch fails, no content-affecting step
        // runs, and the speaker's existing queue and playback are untouched.
        sonos.FailActionOnOccurrence("AddURIToQueue", 1);

        int result = await AppendAsync(new[] { Track(1), Track(2), Track(3) }, null, sonos, sonos.Host, 5000);
        Assert.Equal(1, result); // Failed

        string[] actions = sonos.RecordedActions.Select(a => a.Action).ToArray();
        Assert.Equal(new[] { "AddURIToQueue" }, actions);
        Assert.DoesNotContain("SetAVTransportURI", actions);
        Assert.DoesNotContain("Play", actions);
        Assert.DoesNotContain("RemoveTrackRangeFromQueue", actions);
    }

    [Fact]
    public async Task Launch_AppendResponseWithoutPositionNumbers_FailsCleanly()
    {
        using var sonos = new FakeSonos();
        sonos.MalformedAppendResponse = true;

        int result = await AppendAsync(new[] { Track(1) }, null, sonos, sonos.Host, 5000);
        Assert.Equal(1, result); // Failed: no guessed seek target
        string[] actions = sonos.RecordedActions.Select(a => a.Action).ToArray();
        Assert.Equal(new[] { "AddURIToQueue" }, actions);
    }

    [Fact]
    public async Task Launch_HappyPath_SeekTargetAndRangeRemovalComeFromTheAppendResponse()
    {
        using var sonos = new FakeSonos();
        sonos.ExistingQueueRows = 3;

        int result = await AppendAsync(new[] { Track(1), Track(2) }, null, sonos, sonos.Host, 5000);
        Assert.Equal(0, result); // Launched

        // ONE append before Play (the fork's proven shape), the old-prefix removal only
        // after Play, and the batch's remainder in the background tail.
        await sonos.TailSettledAsync();
        List<FakeSonos.RecordedAction> actions = sonos.RecordedActions;
        Assert.Equal(
            new[] { "AddURIToQueue", "SetAVTransportURI", "Seek", "Play", "RemoveTrackRangeFromQueue", "AddURIToQueue" },
            actions.Select(a => a.Action).ToArray());

        // No queue-length pre-read exists anywhere in the chain: every position derives
        // from the append response (first appended row = 3 old rows + 1).
        Assert.Contains("<Target>4</Target>", actions.First(a => a.Action == "Seek").Body, StringComparison.Ordinal);
        Assert.Contains("x-rincon-queue:RINCON_FAKE#0", actions.First(a => a.Action == "SetAVTransportURI").Body, StringComparison.Ordinal);

        // The old prefix (rows 1..3) is removed only AFTER Play, carrying the UpdateID
        // from the append response (FakeSonos mints NewUpdateID = occurrence number).
        int playIndex = actions.FindIndex(a => a.Action == "Play");
        int removeIndex = actions.FindIndex(a => a.Action == "RemoveTrackRangeFromQueue");
        Assert.True(removeIndex > playIndex, "old-row removal must come after Play");
        string removal = actions[removeIndex].Body;
        Assert.Contains("<UpdateID>1</UpdateID>", removal, StringComparison.Ordinal);
        Assert.Contains("<StartingIndex>1</StartingIndex>", removal, StringComparison.Ordinal);
        Assert.Contains("<NumberOfTracks>3</NumberOfTracks>", removal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Launch_CosmeticPrefixCleanupFailure_DoesNotFailTheLaunch()
    {
        using var sonos = new FakeSonos();
        sonos.ExistingQueueRows = 2;
        sonos.FailActionOnOccurrence("RemoveTrackRangeFromQueue", 1);

        int result = await AppendAsync(new[] { Track(1) }, null, sonos, sonos.Host, 5000);
        Assert.Equal(0, result); // still Launched: the stale rows sit ahead, the audio is correct
        Assert.Contains("Play", sonos.RecordedActions.Select(a => a.Action));
    }

    [Fact]
    public async Task Launch_BudgetExpiry_FailsWithNoQueueMutation()
    {
        using var sonos = new FakeSonos();
        sonos.HoldDeviceDescription = true;

        int result = await AppendAsync(new[] { Track(1) }, null, sonos, sonos.Host, 300);
        Assert.Equal(1, result); // Failed, inside the budget
        Assert.DoesNotContain("AddURIToQueue", sonos.RecordedActions.Select(a => a.Action));
    }

    [Fact]
    public async Task Tail_NewerCastOnTheHost_AbortsTheStaleTailBeforeAppending()
    {
        using var sonos = new FakeSonos();

        // Cast A holds its second append until the test says so.
        TaskCompletionSource gateArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sonos.OnAction("AddURIToQueue", occurrence => occurrence == 2, _ => { gateArmed.TrySetResult(); return releaseGate.Task; });

        var fetchMoreGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> castA = Task.Run(() => AppendAsync(
            new[] { Track(1), Track(2) },
            _ => { fetchMoreGate.Task.Wait(5000); return Task.FromResult<IReadOnlyList<CastTrack>?>(null); },
            sonos, sonos.Host, 20000));

        // A's tail starts appending track 2 of the first batch and parks on the gate.
        await gateArmed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Cast B launches on the same host while A's tail is mid-append.
        int resultB = await AppendAsync(new[] { Track(10) }, null, sonos, sonos.Host, 20000);
        Assert.Equal(0, resultB);

        // B's seek target is B's OWN first appended row (server row count decides, and A's
        // held append never landed): A appended row 1, B appended row 2.
        string seekB = sonos.RecordedActions.Last(a => a.Action == "Seek").Body;
        Assert.Contains("<Target>2</Target>", seekB, StringComparison.Ordinal);
        Assert.Contains("<NumberOfTracks>1</NumberOfTracks>", sonos.RecordedActions.Last(a => a.Action == "RemoveTrackRangeFromQueue").Body, StringComparison.Ordinal);

        // Release A's gate: its tail append lands, but the NEXT tail tick sees B's newer
        // generation and aborts. FetchMore then answers null (source exhausted), which
        // ends the stale tail with nothing further appended.
        fetchMoreGate.TrySetResult();
        releaseGate.TrySetResult();
        Assert.Equal(0, await castA);

        int tailAddsAfterB = sonos.RecordedActions
            .Select((a, i) => (a, i))
            .SkipWhile(x => x.a.Action != "RemoveTrackRangeFromQueue")
            .Count(x => x.a.Action == "AddURIToQueue");
        Assert.True(tailAddsAfterB <= 1, $"A's stale tail must leave at most one trailing row, left {tailAddsAfterB}");
    }

    [Fact]
    public async Task Tail_EmptyOverflowPageIsSkipped_NotTreatedAsTerminal()
    {
        using var sonos = new FakeSonos();

        // The script the dispatcher emits for a vanished source page: page 1 is the
        // all-unresolved overflow page (EMPTY, skip-me), page 2 serves the continuation
        // items, page 3 is the genuine exhaustion (null).
        int calls = 0;
        Task<IReadOnlyList<CastTrack>?> FetchMore(CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.IsCancellationRequested);
            calls++;
            return Task.FromResult<IReadOnlyList<CastTrack>?>(calls switch
            {
                1 => Array.Empty<CastTrack>(),
                2 => new[] { Track(7), Track(8) },
                _ => null,
            });
        }

        int result = await AppendAsync(new[] { Track(1) }, FetchMore, sonos, sonos.Host, 5000);
        Assert.Equal(0, result); // Launched

        // The tail must wait past the empty page and append BOTH continuation items:
        // the pre-fix tail read the empty page as terminal and silently truncated them.
        await sonos.TailSettledAsync();
        List<string> adds = sonos.RecordedActions
            .Where(a => a.Action == "AddURIToQueue")
            .Select(a => a.Body)
            .ToList();
        Assert.Equal(3, adds.Count);
        Assert.Contains("https://jf/stream/7", adds[1], StringComparison.Ordinal);
        Assert.Contains("https://jf/stream/8", adds[2], StringComparison.Ordinal);

        // The tail then saw the terminal null (exactly one ask per page, no spin).
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (calls < 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, CancellationToken.None);
        }

        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Launch_BudgetExpiresWhileWaitingForTheHostMutex_ReturnsFailedNotThrow()
    {
        using var sonos = new FakeSonos();
        var target = new SonosCastTarget(new HttpClient(), NullLogger<SonosCastTarget>.Instance);

        // Cast A takes the per-host mutex and parks INSIDE it at its single pre-Play
        // append (the held handler keeps the launch sequence between mutex and Play).
        TaskCompletionSource gateArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        sonos.OnAction("AddURIToQueue", occurrence => occurrence == 1, _ => { gateArmed.TrySetResult(); return releaseGate.Task; });

        Task<CastOutcome> castA = Task.Run(async () =>
        {
            using var budgetA = new CancellationTokenSource(20000);
            return await target.TryLaunchAsync(new CastRequest(sonos.Host, new[] { Track(1) }, null), budgetA.Token);
        });
        await gateArmed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // B's whole budget expires WHILE WAITING for the mutex: Failed (the triage
        // line fires and the dispatcher keeps its designed outcome), not an
        // OperationCanceledException out of TryLaunchAsync.
        using var budgetB = new CancellationTokenSource(200);
        CastOutcome outcomeB = await target.TryLaunchAsync(new CastRequest(sonos.Host, new[] { Track(2) }, null), budgetB.Token);
        Assert.Equal(CastOutcome.Failed, outcomeB);

        // B never reached the speaker: only A's single append is recorded.
        Assert.Single(sonos.RecordedActions.Where(a => a.Action == "AddURIToQueue"));

        releaseGate.TrySetResult();
        Assert.Equal(CastOutcome.Launched, await castA);
    }

    /// <summary>
    /// A scriptable fake Sonos AVTransport service on 127.0.0.1: answers
    /// <c>/xml/device_description.xml</c> with a fixed UDN and SOAP control posts with
    /// canned append responses (positions derived from a live row counter, the same
    /// semantics a real speaker reports), records every action, and supports per-action
    /// failure injection and held requests for the concurrency probes.
    /// </summary>
    private sealed class FakeSonos : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        public readonly List<RecordedAction> RecordedActions = new();
        private readonly List<(string Action, Func<int, bool> When, Func<RecordedAction, Task> Handler)> _handlers = new();
        private readonly HashSet<string> _failingActions = new();
        private readonly object _lock = new();
        private int _queueRows;
        private int _updateId;
        private int _addOccurrence;

        public string Host { get; }

        public FakeSonos()
        {
            int port = 15000 + Random.Shared.Next(20000);
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            Host = $"127.0.0.1:{port}";
            ExistingQueueRows = 0;
            _ = Task.Run(() => ServeAsync(_cts.Token));
        }

        public int ExistingQueueRows
        {
            get { lock (_lock) { return _queueRows; } }
            set { lock (_lock) { _queueRows = value; } }
        }

        public bool HoldDeviceDescription { get; set; }

        /// <summary>When set, the append answers with a body carrying no position numbers.</summary>
        public bool MalformedAppendResponse { get; set; }

        /// <summary>
        /// Waits until the recorded action count reaches <paramref name="count"/> (the
        /// background tail is fire-and-forget, so a test asserting tail actions waits for
        /// them to land) or the deadline passes.
        /// </summary>
        public async Task TailSettledAsync(int count = 6, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                lock (_lock)
                {
                    if (RecordedActions.Count >= count)
                    {
                        return;
                    }
                }

                await Task.Delay(25, CancellationToken.None);
            }
        }

        public void FailActionOnOccurrence(string action, int occurrence)
            => _handlers.Add((action, o => o == occurrence, r => { _failingActions.Add($"{r.Action}#{r.Occurrence}"); return Task.CompletedTask; }));

        public void OnAction(string action, Func<int, bool> when, Func<RecordedAction, Task> handler)
            => _handlers.Add((action, when, handler));

        public sealed record RecordedAction(string Action, string Body, int Occurrence);

        private async Task ServeAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(() => HandleAsync(ctx), ct);
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            string path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
            if (path == "/xml/device_description.xml")
            {
                if (HoldDeviceDescription)
                {
                    await Task.Delay(15000, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                byte[] desc = Encoding.UTF8.GetBytes("<root><device><UDN>uuid:RINCON_FAKE</UDN></device></root>");
                ctx.Response.ContentType = "text/xml";
                await ctx.Response.OutputStream.WriteAsync(desc, CancellationToken.None).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            if (path != "/MediaRenderer/AVTransport/Control")
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            string body = await reader.ReadToEndAsync().ConfigureAwait(false);
            string soapAction = ctx.Request.Headers["SOAPACTION"] ?? string.Empty;
            string action = soapAction.Contains('#') ? soapAction[(soapAction.LastIndexOf('#') + 1)..].Trim('"') : "Unknown";

            RecordedAction recorded;
            lock (_lock)
            {
                int occurrence = action == "AddURIToQueue" ? ++_addOccurrence : 0;
                recorded = new RecordedAction(action, body, occurrence);
                RecordedActions.Add(recorded);
            }

            foreach (var (handlerAction, when, handler) in _handlers)
            {
                if (handlerAction == action && when(recorded.Occurrence))
                {
                    await handler(recorded).ConfigureAwait(false);
                }
            }

            if (_failingActions.Contains($"{action}#{recorded.Occurrence}"))
            {
                byte[] fault = Encoding.UTF8.GetBytes("<s:Envelope><s:Body><s:Fault><errorCode>800</errorCode></s:Fault></s:Body></s:Envelope>");
                ctx.Response.StatusCode = 500;
                ctx.Response.ContentType = "text/xml";
                await ctx.Response.OutputStream.WriteAsync(fault, CancellationToken.None).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            string response = action switch
            {
                "AddURIToQueue" => AppendResponse(),
                _ => "<u:" + action + "Response xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\"/>",
            };

            byte[] ok = Encoding.UTF8.GetBytes(
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>" + response + "</s:Body></s:Envelope>");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/xml";
            await ctx.Response.OutputStream.WriteAsync(ok, CancellationToken.None).ConfigureAwait(false);
            ctx.Response.Close();
        }

        /// <summary>
        /// The canned append answer, the position semantics of a real speaker: one row per
        /// accepted append, the first-track number one past the rows before it (this fake
        /// serves one append per call), the update id minted per mutation.
        /// </summary>
        private string AppendResponse()
        {
            int first;
            int rows;
            int update;
            lock (_lock)
            {
                _queueRows++;
                _updateId++;
                first = _queueRows;
                rows = _queueRows;
                update = _updateId;
            }

            if (MalformedAppendResponse)
            {
                return "<u:AddURIToQueueResponse xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\"/>";
            }

            return "<u:AddURIToQueueResponse xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\">" +
                   $"<FirstTrackNumberEnqueued>{first}</FirstTrackNumberEnqueued>" +
                   $"<NewTrackListLength>{rows}</NewTrackListLength>" +
                   $"<NewUpdateID>{update}</NewUpdateID>" +
                   "</u:AddURIToQueueResponse>";
        }

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch
            {
            }
        }
    }
}
