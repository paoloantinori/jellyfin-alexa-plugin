using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Xunit;
using EntityUser = Jellyfin.Plugin.AlexaSkill.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// The tier A cast dispatcher (JF-923.5): the byte-identity matrix (design section 2) and
/// the precondition battery of design section 1. With ANY precondition unmet, or on any
/// target failure or fault, the response comes back byte-identical; only a fully
/// preconditions-met launch replaces the directives with the spoken confirmation.
/// Collection "Plugin" (the JF-800 parallel-phase contract): the battery drives the
/// shared Plugin.Instance configuration and QueueContinuationStore, both shared statics.
/// JF-1028: the class inherits PluginTestBase per the PluginCollection contract; without
/// the per-test reset the ctor adopts the previous class's leftover config through
/// TestHelpers.EnsurePluginInstance's reuse branch (the observed flake:
/// PlayAlbumIntentHandlerTests' fixture StreamProxyEnabled=false silently failed this
/// battery's whole launch path). The guard fact
/// ParallelPhaseStaticSurfaceTests.PluginCollectionMembers_TouchingTheSharedStatics_ResetPerTest
/// enforces the contract mechanically.
/// </summary>
[Collection("Plugin")]
public class CastDispatcherTests : PluginTestBase
{
    private const string BoundDevice = "amzn1.ask.device.CASTBOUND";
    private static readonly Guid UserId = Guid.NewGuid();

    private readonly RecordingCastTarget _target = new();
    private readonly CastDispatcher _dispatcher;
    private readonly PluginConfiguration _liveConfig;

    public CastDispatcherTests()
    {
        // The dispatcher reads Plugin.Instance.Configuration LIVE (design section 10), so
        // the battery drives the shared plugin instance's config; every mutation here is
        // scoped and restored in the using it returns. JF-1028: the PluginTestBase base
        // ctor resets the shared statics first, so EnsurePluginInstance always takes its
        // CONSTRUCTION branch (the syncFlag reuse branch never runs: the no-op below),
        // and the baseline applies HERE so a battery row that skips the per-row
        // re-application still starts from it.
        TestHelpers.EnsurePluginInstance(new PluginConfiguration(), Microsoft.Extensions.Logging.LoggerFactory.Create(b => { }), c => { }, "cast-dispatcher");
        _liveConfig = Plugin.Instance!.Configuration;
        ApplyConfig(_liveConfig);
        _dispatcher = BuildDispatcher(_target, MusicLibrary());
    }

    private static void ApplyConfig(PluginConfiguration config)
    {
        config.CastEnabled = true;
        config.ServerAddress = "https://jf.example.com";
        config.StreamTokenSecret = "cast-test-secret";
        config.CastTargetBindings.Clear();
        config.CastTargetBindings.Add(new CastTargetBinding { DeviceId = BoundDevice, Host = "192.168.1.50", Label = "Cucina", TargetKind = "sonos" });
        // JF-1014: the named-target tiers reset here too, so no battery row inherits
        // another row's (or another class's) default-target state.
        config.CastTargets.Clear();
        config.DefaultCastTarget = string.Empty;
        EntityUser? user = config.Users.FirstOrDefault(u => u.Id == UserId);
        if (user == null)
        {
            config.Users.Add(new EntityUser { Id = UserId });
        }
        else
        {
            user.DefaultCastTarget = null;
        }
    }

    /// <summary>Scopes a live-config mutation for one battery row (restores in Dispose).</summary>
    private IDisposable ConfigScope(Action<PluginConfiguration> mutate)
    {
        bool castEnabled = _liveConfig.CastEnabled;
        mutate(_liveConfig);
        return new Restore(() => _liveConfig.CastEnabled = castEnabled);
    }

    private sealed class Restore : IDisposable
    {
        private readonly Action _undo;
        public Restore(Action undo) => _undo = undo;
        public void Dispose() => _undo();
    }

    // --- Response/request shapes the matrix drives ---

    private static SkillResponse ReplaceAllPlay(int offsetMs = 0)
    {
        var directive = new AudioPlayerPlayDirective
        {
            PlayBehavior = PlayBehavior.ReplaceAll,
            AudioItem = new AudioItem
            {
                Stream = new AudioItemStream
                {
                    Url = "https://jf.example.com/alexaskill/api/stream/audio/x?token=t&u=u",
                    Token = Guid.NewGuid().ToString("N"),
                    OffsetInMilliseconds = offsetMs,
                },
            },
        };
        return new SkillResponse
        {
            Version = "1.0",
            SessionAttributes = new Dictionary<string, object> { ["k"] = "v" },
            Response = new ResponseBody { Directives = new List<IDirective> { directive }, ShouldEndSession = true },
        };
    }

    private static SkillResponse EnqueuePlay()
    {
        var directive = new AudioPlayerPlayDirective
        {
            PlayBehavior = PlayBehavior.Enqueue,
            AudioItem = new AudioItem
            {
                Stream = new AudioItemStream { Url = "https://jf/next", Token = Guid.NewGuid().ToString("N"), OffsetInMilliseconds = 0 },
            },
        };
        return new SkillResponse { Version = "1.0", Response = new ResponseBody { Directives = new List<IDirective> { directive } } };
    }

    private static IntentRequest MusicIntent() => new()
    {
        Type = "IntentRequest",
        RequestId = "r1",
        Locale = "it-IT",
        Intent = new Intent { Name = "PlayAlbumIntent" },
    };

    private static string Serialize(SkillResponse response) => JsonConvert.SerializeObject(response);

    private static SkillResponse ReplaceAllPlayFor(Guid launchItemId)
    {
        var directive = new AudioPlayerPlayDirective
        {
            PlayBehavior = PlayBehavior.ReplaceAll,
            AudioItem = new AudioItem
            {
                Stream = new AudioItemStream
                {
                    Url = "https://jf.example.com/alexaskill/api/stream/audio/x?token=t&u=u",
                    Token = launchItemId.ToString("N"),
                    OffsetInMilliseconds = 0,
                },
            },
        };
        return new SkillResponse
        {
            Version = "1.0",
            Response = new ResponseBody { Directives = new List<IDirective> { directive }, ShouldEndSession = true },
        };
    }

    // --- The byte-identity matrix (design section 2): every row asserts the ORIGINAL
    // response byte-identical (the same instance), and the cast target untouched except
    // where the row explicitly arms one. ---

    public static IEnumerable<object[]> ByteIdentityRows()
    {
        yield return new object[] { "flag off" };
        yield return new object[] { "unbound device" };
        yield return new object[] { "no play directive" };
        yield return new object[] { "enqueue play" };
        yield return new object[] { "offset-bearing play" };
        yield return new object[] { "tap request" };
        yield return new object[] { "launch request" };
        yield return new object[] { "event request" };
        yield return new object[] { "non-music queue" };
        yield return new object[] { "elapsed over 5s" };
        yield return new object[] { "target failed" };
        yield return new object[] { "target fault" };
        yield return new object[] { "dispatcher fault" };
    }

    [Theory]
    [MemberData(nameof(ByteIdentityRows))]
    public async Task ByteIdentityMatrix_TheOriginalResponseGoesOutUnchanged(string row)
    {
        // The shared plugin config is LIVE state other test classes also drive: re-apply
        // the battery's baseline before every row so a concurrent class's mutation cannot
        // flip a row's expected precondition.
        ApplyConfig(_liveConfig);
        (Request request, SkillResponse response, int elapsedMs, string deviceId, ICastTarget? target, ILibraryManager? library, IDisposable scope) = row switch
        {
            "flag off" => Row(MusicIntent(), ReplaceAllPlay(), scope: ConfigScope(c => c.CastEnabled = false)),
            "unbound device" => Row(MusicIntent(), ReplaceAllPlay(), deviceId: "amzn1.ask.device.UNBOUND"),
            "no play directive" => Row(MusicIntent(), new SkillResponse { Version = "1.0", Response = new ResponseBody { OutputSpeech = new PlainTextOutputSpeech { Text = "ciao" } } }),
            "enqueue play" => Row(MusicIntent(), EnqueuePlay()),
            "offset-bearing play" => Row(MusicIntent(), ReplaceAllPlay(offsetMs: 45000)),
            "tap request" => Row(TestHelpers.CreatePlayCommand(), ReplaceAllPlay()),
            "launch request" => Row(new LaunchRequest { Type = "LaunchRequest", RequestId = "r2", Locale = "it-IT" }, new SkillResponse { Version = "1.0", Response = new ResponseBody { OutputSpeech = new PlainTextOutputSpeech { Text = "benvenuto" } } }),
            "event request" => Row(new AudioPlayerRequest { Type = "AudioPlayer.PlaybackStarted", Token = Guid.NewGuid().ToString("N") }, ReplaceAllPlay()),
            "elapsed over 5s" => Row(MusicIntent(), ReplaceAllPlay(), elapsedMs: 5200),
            "target failed" => Row(MusicIntent(), ReplaceAllPlay(), target: new FixedOutcomeTarget(CastOutcome.Failed)),
            "target fault" => Row(MusicIntent(), ReplaceAllPlay(), target: new FaultTarget(new InvalidOperationException("boom"))),
            "dispatcher fault" => Row(MusicIntent(), ReplaceAllPlay(), target: new FixedOutcomeTarget(CastOutcome.Launched), library: ThrowingLibrary()),
            "non-music queue" => Row(MusicIntent(), ReplaceAllPlay(), target: new FixedOutcomeTarget(CastOutcome.Launched), library: BookLibrary()),
            _ => throw new ArgumentOutOfRangeException(nameof(row), row),
        };

        using (scope)
        {
            var dispatcher = target == null ? _dispatcher : BuildDispatcher(target, library ?? MusicLibrary());
            string before = Serialize(response);
            SkillResponse after = await dispatcher.TryCastAsync(request, deviceId, response, UserId, TimeSpan.FromMilliseconds(elapsedMs));

            Assert.Equal(before, Serialize(after));
            Assert.Same(response, after);
        }
    }

    private static (Request, SkillResponse, int, string, ICastTarget?, ILibraryManager?, IDisposable) Row(
        Request request,
        SkillResponse response,
        int elapsedMs = 0,
        string deviceId = BoundDevice,
        ICastTarget? target = null,
        ILibraryManager? library = null,
        IDisposable? scope = null)
        => (request, response, elapsedMs, deviceId, target, library, scope ?? NullScope.Instance);

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose()
        {
        }
    }

    // --- The launch path ---

    [Fact]
    public async Task LaunchRequest_WithAReplaceAllPlay_IsAnAllowedClassAndCasts()
    {
        ApplyConfig(_liveConfig);
        // Design section 1: IntentRequest AND LaunchRequest are the two allowed classes.
        SkillResponse after = await _dispatcher.TryCastAsync(
            new LaunchRequest { Type = "LaunchRequest", RequestId = "r2", Locale = "it-IT" }, BoundDevice, ReplaceAllPlay(), UserId, TimeSpan.Zero);
        Assert.NotSame(after, null);
        Assert.Empty(after.Response.Directives);
        Assert.Single(_target.Requests);
    }

    [Fact]
    public async Task Launch_SpokeConfirmation_ReplacesDirectivesAndEndsSession()
    {
        ApplyConfig(_liveConfig);
        SkillResponse response = ReplaceAllPlay();
        SkillResponse after = await _dispatcher.TryCastAsync(MusicIntent(), BoundDevice, response, UserId, TimeSpan.Zero);

        Assert.NotSame(response, after);
        Assert.Empty(after.Response.Directives);
        Assert.True(after.Response.ShouldEndSession);
        Assert.Null(after.SessionAttributes);
        Assert.Equal("Riproduzione su Cucina.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
        Assert.Single(_target.Requests);
    }

    [Fact]
    public async Task Launch_UnlabeledBinding_SpeaksTheHost()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargetBindings.Clear();
        _liveConfig.CastTargetBindings.Add(new CastTargetBinding { DeviceId = BoundDevice, Host = "sonos.kitchen.lan" });
        try
        {
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntent(), BoundDevice, ReplaceAllPlay(), UserId, TimeSpan.Zero);
            Assert.Equal("Riproduzione su sonos.kitchen.lan.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_Urls_AreCredentialFreeProxyShape()
    {
        ApplyConfig(_liveConfig);
        await _dispatcher.TryCastAsync(MusicIntent(), BoundDevice, ReplaceAllPlay(), UserId, TimeSpan.Zero);

        CastRequest request = _target.Requests.Single();
        Assert.All(request.Tracks, t =>
        {
            Assert.Contains("token=", t.Url, StringComparison.Ordinal);
            Assert.Contains($"u={UserId}", t.Url, StringComparison.Ordinal);
            Assert.DoesNotContain("api_key", t.Url, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ApiKey", t.Url, StringComparison.Ordinal);
            Assert.DoesNotContain("JellyfinToken", t.Url, StringComparison.Ordinal);
            Assert.StartsWith("https://jf.example.com/alexaskill/api/stream/audio/", t.Url, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Launch_NoContinuationStoreEntry_FetchMoreIsNull()
    {
        ApplyConfig(_liveConfig);
        // The JF-927 shuffle arm leaves no continuation store entry: the queue is complete
        // by construction, so FetchMore must be null (design section 9).
        await _dispatcher.TryCastAsync(MusicIntent(), BoundDevice, ReplaceAllPlay(), UserId, TimeSpan.Zero);
        Assert.Null(_target.Requests.Single().FetchMore);
    }

    [Fact]
    public async Task Launch_ContinuationStoreEntry_FetchMoreIsWired()
    {
        ApplyConfig(_liveConfig);
        string deviceId = "amzn1.ask.device.CONTINUED";
        _liveConfig.CastTargetBindings.Add(new CastTargetBinding { DeviceId = deviceId, Host = "192.168.1.99" });
        try
        {
            var continuation = new Jellyfin.Plugin.AlexaSkill.Alexa.QueueContinuation
            {
                SourceType = "Album",
                ParentId = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                StartIndex = 0,
                TotalCount = 100,
            };
            Jellyfin.Plugin.AlexaSkill.Alexa.QueueContinuationStore.Set(UserId, deviceId, continuation);

            await _dispatcher.TryCastAsync(MusicIntent(), deviceId, ReplaceAllPlay(), UserId, TimeSpan.Zero);
            Assert.NotNull(_target.Requests.Single().FetchMore);
        }
        finally
        {
            Jellyfin.Plugin.AlexaSkill.Alexa.QueueContinuationStore.Remove(UserId, deviceId);
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task FetchMore_OverflowPageAllUnresolved_ReturnsEmptySkipPageThenServesTheContinuation()
    {
        ApplyConfig(_liveConfig);
        string deviceId = "amzn1.ask.device.OVERFLOW";
        _liveConfig.CastTargetBindings.Add(new CastTargetBinding { DeviceId = deviceId, Host = "192.168.1.77" });
        var queueManager = TestHelpers.CreateDeviceQueueManager("cast-overflow");
        try
        {
            // The queue spans the launch-batch cap: 50 resolvable songs, then ONE
            // overflow id whose item is gone (a source album deleted/rescanned between
            // launch and tail), and a continuation entry that still serves two items.
            Guid launchItemId = Guid.NewGuid();
            var rowTokens = new List<string> { launchItemId.ToString("N") };
            var knownIds = new HashSet<Guid> { launchItemId };
            while (rowTokens.Count < CastDispatcher.LaunchBatchCap)
            {
                Guid id = Guid.NewGuid();
                rowTokens.Add(id.ToString("N"));
                knownIds.Add(id);
            }

            rowTokens.Add(Guid.NewGuid().ToString("N")); // the vanished overflow id
            queueManager.SetQueue(deviceId, rowTokens, 0);

            var continuationSongs = new List<MediaBrowser.Controller.Entities.BaseItem>
            {
                new MediaBrowser.Controller.Entities.Audio.Audio { Id = Guid.NewGuid(), Name = "tail 1" },
                new MediaBrowser.Controller.Entities.Audio.Audio { Id = Guid.NewGuid(), Name = "tail 2" },
            };
            var library = new Mock<ILibraryManager>();
            foreach (Guid id in knownIds)
            {
                library.Setup(l => l.GetItemById(id))
                    .Returns(new MediaBrowser.Controller.Entities.Audio.Audio { Id = id, Name = $"song {id.ToString("N")[..4]}" });
            }

            // The vanished id (and any other unknown id) resolves to nothing: the loose
            // mock answers null where no explicit setup exists.
            library.Setup(l => l.GetItemsResult(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>()))
                .Returns(new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Controller.Entities.BaseItem> { Items = continuationSongs, TotalRecordCount = 2 });

            var continuation = new Jellyfin.Plugin.AlexaSkill.Alexa.QueueContinuation
            {
                SourceType = "Album",
                ParentId = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                StartIndex = 0,
                TotalCount = 2,
            };
            Jellyfin.Plugin.AlexaSkill.Alexa.QueueContinuationStore.Set(UserId, deviceId, continuation);

            var dispatcher = new CastDispatcher(
                new[] { _target },
                library.Object,
                queueManager,
                new Mock<IUserManager>().Object,
                Microsoft.Extensions.Logging.LoggerFactory.Create(b => { }).CreateLogger<CastDispatcher>());
            await dispatcher.TryCastAsync(MusicIntent(), deviceId, ReplaceAllPlayFor(launchItemId), UserId, TimeSpan.Zero);

            Func<CancellationToken, Task<IReadOnlyList<CastTrack>?>>? fetchMore = _target.Requests.Single().FetchMore;
            Assert.NotNull(fetchMore);

            // Page 1: the overflow page resolved to ZERO items. The contract this pins:
            // an EMPTY page (keep going), never the null that the pre-fix tail read as
            // terminal, silently truncating everything behind the vanished album.
            IReadOnlyList<CastTrack>? page1 = await fetchMore!(CancellationToken.None);
            Assert.NotNull(page1);
            Assert.Empty(page1);

            // Page 2: the continuation is served PAST the unresolved page.
            IReadOnlyList<CastTrack>? page2 = await fetchMore(CancellationToken.None);
            Assert.NotNull(page2);
            Assert.Equal(new[] { continuationSongs[0].Id, continuationSongs[1].Id }, page2.Select(t => t.ItemId));

            // Page 3: the source is genuinely exhausted now (null is the only terminal).
            Assert.Null(await fetchMore(CancellationToken.None));
        }
        finally
        {
            Jellyfin.Plugin.AlexaSkill.Alexa.QueueContinuationStore.Remove(UserId, deviceId);
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_RequestTokenCancelled_DoesNotCancelTheCastBudget()
    {
        ApplyConfig(_liveConfig);
        CancellationTokenSource requestCts = new();
        bool observed = false;
        _target.OnLaunch = (request, budget) =>
        {
            // The budget must NOT be linked to the request token: cancelling the request
            // mid-cast must not cancel the cast (design section 3).
            Assert.True(budget.CanBeCanceled);
            Assert.False(budget.IsCancellationRequested);
            requestCts.Cancel();
            Assert.False(budget.IsCancellationRequested);
            observed = true;
            return Task.FromResult(CastOutcome.Launched);
        };

        await _dispatcher.TryCastAsync(MusicIntent(), BoundDevice, ReplaceAllPlay(), UserId, TimeSpan.Zero);
        Assert.True(observed);
    }

    // --- JF-1012: transport commands ---

    [Fact]
    public async Task TransportCommand_NoBinding_ReturnsNull()
    {
        ApplyConfig(_liveConfig);
        var dispatcher = BuildDispatcher(new RecordingCastTarget(), MusicLibrary());
        SkillResponse? answer = await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "unbound-device", CastTransportCommand.Stop);
        Assert.Null(answer);
    }

    [Fact]
    public async Task TransportCommand_Stop_IsSilentAndCarriesTheStopDirective()
    {
        ApplyConfig(_liveConfig);
        var dispatcher = BuildDispatcher(new RecordingCastTarget(), MusicLibrary());
        SkillResponse? answer = await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, BoundDevice, CastTransportCommand.Stop);
        Assert.NotNull(answer);
        // The audio-stop invariant (review A3): the cast stop rides the ONE stop
        // builder, so the AudioPlayer.Stop directive is present (a no-op on an idle
        // Echo, the guarantee in wrong-sink states) with no speech and the session ended.
        Assert.NotNull(answer!.Response.Directives);
        Assert.Contains(answer.Response.Directives, d => d.Type == "AudioPlayer.Stop");
        Assert.Null(answer.Response.OutputSpeech);
        Assert.True(answer.Response.ShouldEndSession);
    }

    [Fact]
    public async Task TransportCommand_Pause_SpeaksTheSpeakerLine()
    {
        ApplyConfig(_liveConfig);
        var dispatcher = BuildDispatcher(new RecordingCastTarget(), MusicLibrary());
        SkillResponse? answer = await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, BoundDevice, CastTransportCommand.Pause);
        Assert.NotNull(answer);
        Assert.NotNull(answer!.Response.OutputSpeech);
        Assert.True(answer.Response.ShouldEndSession);
    }

    [Fact]
    public async Task TransportCommand_CastDisabled_ReturnsNull()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastEnabled = false;
        try
        {
            var dispatcher = BuildDispatcher(new RecordingCastTarget(), MusicLibrary());
            Assert.Null(await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, BoundDevice, CastTransportCommand.Stop));
        }
        finally
        {
            _liveConfig.CastEnabled = true;
        }
    }

    // --- JF-1014: the named-default tiers at the seams ---

    [Fact]
    public async Task TransportCommand_UserDefaultTarget_ReachesTheTarget()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.90", Label = "Salotto", TargetKind = "sonos" });
        _liveConfig.Users.Single(u => u.Id == UserId).DefaultCastTarget = "salotto";
        var target = new RecordingCastTarget();
        var dispatcher = BuildDispatcher(target, MusicLibrary());
        try
        {
            SkillResponse? answer = await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.ONLYDEFAULT", CastTransportCommand.Pause);

            Assert.NotNull(answer);
            // The command reached the NAMED target's host, not a device row (there is none).
            (string host, CastTransportCommand command) = Assert.Single(target.TransportCalls);
            Assert.Equal("192.168.1.90", host);
            Assert.Equal(CastTransportCommand.Pause, command);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_DeviceRow_WinsOverTheUserDefault()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.90" });
        _liveConfig.Users.Single(u => u.Id == UserId).DefaultCastTarget = "salotto";
        var target = new RecordingCastTarget();
        var dispatcher = BuildDispatcher(target, MusicLibrary());
        try
        {
            SkillResponse? answer = await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, BoundDevice, CastTransportCommand.Stop);

            Assert.NotNull(answer);
            Assert.Equal("192.168.1.50", Assert.Single(target.TransportCalls).Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_UnknownUserDefaultName_FallsThrough()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.Users.Single(u => u.Id == UserId).DefaultCastTarget = "gone";
        var target = new RecordingCastTarget();
        var dispatcher = BuildDispatcher(target, MusicLibrary());
        try
        {
            SkillResponse? answer = await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.ONLYDEFAULT", CastTransportCommand.Stop);

            Assert.Null(answer);
            Assert.Empty(target.TransportCalls);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_UserDefaultTarget_Casts_WhenNoDeviceRow()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.90", Label = "Salotto", TargetKind = "sonos" });
        _liveConfig.Users.Single(u => u.Id == UserId).DefaultCastTarget = "salotto";
        try
        {
            SkillResponse response = ReplaceAllPlay();
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntent(), "amzn1.ask.device.ONLYDEFAULT", response, UserId, TimeSpan.Zero);

            // The launch seam resolves the user's named default identically: the spoken
            // confirmation names the target's label and the launch reached the target.
            Assert.NotSame(response, after);
            Assert.Empty(after.Response.Directives);
            Assert.Equal("Riproduzione su Salotto.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Single(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    // --- JF-1026: the request-time spoken cast target (tier 0) ---

    /// <summary>An intent request whose castTarget slot carries <paramref name="castTargetValue"/> (null: no slot).</summary>
    private static IntentRequest MusicIntentWithCastSlot(string? castTargetValue) => new()
    {
        Type = "IntentRequest",
        RequestId = "r1",
        Locale = "it-IT",
        Intent = new Intent
        {
            Name = "PlayArtistSongsIntent",
            Slots = castTargetValue == null
                ? null
                : new Dictionary<string, Slot>
                {
                    [IntentNames.Slots.CastTarget] = new Slot { Name = IntentNames.Slots.CastTarget, Value = castTargetValue },
                },
        },
    };

    [Fact]
    public async Task Launch_SpokenTarget_CastsToTheNamedTarget_WithNoBindingOrDefault()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", Label = "Cucina", TargetKind = "sonos" });
        try
        {
            SkillResponse response = ReplaceAllPlay();
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", response, UserId, TimeSpan.Zero);

            // The spoken name resolved tier 0: the confirmation names the DEFINITION's
            // label and the launch reached the definition's host (no device row, no
            // default exists: the chain alone would have answered local).
            Assert.NotSame(response, after);
            Assert.Empty(after.Response.Directives);
            Assert.Equal("Riproduzione su Cucina.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Equal("192.168.21.149", _target.Requests.Single().Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_SpokenTarget_OverridesTheDeviceRow()
    {
        ApplyConfig(_liveConfig);
        // The device carries an explicit binding row (192.168.1.50, the JF-1014 tier-1
        // win against config names); the SPOKEN ask beats it for this request only.
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.90", Label = "Salotto", TargetKind = "sonos" });
        try
        {
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("salotto"), BoundDevice, ReplaceAllPlay(), UserId, TimeSpan.Zero);

            Assert.Equal("Riproduzione su Salotto.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Equal("192.168.1.90", _target.Requests.Single().Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_SpokenTarget_OverridesTheUserDefault()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.90", TargetKind = "sonos" });
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        _liveConfig.Users.Single(u => u.Id == UserId).DefaultCastTarget = "salotto";
        try
        {
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            // The user's named default (salotto) never runs: the spoken ask (cucina)
            // wins, and no cast target kind resolution error appears.
            Assert.Equal("192.168.21.149", _target.Requests.Single().Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_UnknownSpokenTarget_ReplacesThePlayWithTheNamedError()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            SkillResponse response = ReplaceAllPlay();
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("salotto"), "amzn1.ask.device.NOBINDING", response, UserId, TimeSpan.Zero);

            // The JF-1014 terminal rule: never a different speaker, and the invoking
            // Echo IS a different speaker than the one asked for. The play is REPLACED
            // (no directive, session-ending Tell) by the error naming the configured
            // targets; the cast target is never touched.
            Assert.NotSame(response, after);
            Assert.Empty(after.Response.Directives);
            Assert.True(after.Response.ShouldEndSession);
            Assert.Equal("Non ho trovato nessun altoparlante chiamato salotto. Altoparlanti configurati: cucina.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_UnknownSpokenTarget_EmptyTable_SpeaksTheNoTargetsLine()
    {
        ApplyConfig(_liveConfig);
        // The live state until the named-target config add rides the deploy wave.
        try
        {
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            Assert.Empty(after.Response.Directives);
            Assert.Equal("Non ci sono altoparlanti configurati. Puoi aggiungerne uno con un nome dalla configurazione del plugin.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_UnknownSpokenTarget_NonPlayResponse_GoesOutUnchanged()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // A not-found answer or a disambiguation prompt: the spoken-name error
            // never replaces a non-play response.
            SkillResponse response = new SkillResponse
            {
                Version = "1.0",
                Response = new ResponseBody { OutputSpeech = new PlainTextOutputSpeech { Text = "non ho trovato l'artista" }, ShouldEndSession = true },
            };
            string before = Serialize(response);
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("salotto"), BoundDevice, response, UserId, TimeSpan.Zero);

            Assert.Equal(before, Serialize(after));
            Assert.Same(response, after);
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_SpokenTarget_FuzzyContainmentDrift_ResolvesAtTheBar()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", Label = "Cucina", TargetKind = "sonos" });
        try
        {
            // The realistic ASR drift: the slot swallows an article ('in la cucina').
            // The exact tier misses; the fuzzy layer's containment hit clears the
            // auto-play-grade bar and resolves the named target.
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("la cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            Assert.Equal("Riproduzione su Cucina.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Equal("192.168.21.149", _target.Requests.Single().Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_SpokenTarget_FuzzyBelowTheBar_AnswersTheNamedError()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("xyzzyfoo"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            Assert.Empty(after.Response.Directives);
            Assert.Equal("Non ho trovato nessun altoparlante chiamato xyzzyfoo. Altoparlanti configurati: cucina.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_PlainAsk_NoSlotOrBlankSlot_StaysLocalWithEmptyChain()
    {
        ApplyConfig(_liveConfig);
        // The maintainer's just-made live state: CastTargets may hold names, but with no
        // binding row and no default the plain ask stays LOCAL (the original play goes
        // out unchanged), and a blank slot fill reads as no slot (anti-pattern #7).
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            SkillResponse noSlot = ReplaceAllPlay();
            SkillResponse afterNoSlot = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot(null), "amzn1.ask.device.NOBINDING", noSlot, UserId, TimeSpan.Zero);
            Assert.Same(noSlot, afterNoSlot);

            SkillResponse blankSlot = ReplaceAllPlay();
            SkillResponse afterBlank = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("   "), "amzn1.ask.device.NOBINDING", blankSlot, UserId, TimeSpan.Zero);
            Assert.Same(blankSlot, afterBlank);
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_SpokenTarget_CastDisabled_KeepsTheLocalPlay()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        // The ConfigScope's Dispose restores CastEnabled; no finally needed.
        using (ConfigScope(c => c.CastEnabled = false))
        {
            // A disabled feature produces no spoken errors either: the flag gate
            // precedes the spoken tier, and the local play goes out unchanged.
            SkillResponse response = ReplaceAllPlay();
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", response, UserId, TimeSpan.Zero);

            Assert.Same(response, after);
            Assert.Empty(_target.Requests);
        }
    }

    [Fact]
    public async Task TransportCommand_SpokenSlotIgnored_ResolvesTheChain()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.90", TargetKind = "sonos" });
        try
        {
            // The transport seam carries no spoken tier (JF-1026 design note at the
            // call site): a pause request that happens to carry the slot still
            // resolves the JF-1014 chain, here the device row.
            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(MusicIntentWithCastSlot("salotto"), UserId, BoundDevice, CastTransportCommand.Pause);

            Assert.NotNull(answer);
            Assert.Equal("192.168.1.50", Assert.Single(_target.TransportCalls).Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    // --- JF-1028 items 1 and 2: the dialog-surviving spoken target, the last-room memory ---

    /// <summary>An open-session multi-turn response: the disambiguation Ask shape (no play directive, session stays open).</summary>
    private static SkillResponse DisambiguationAsk()
        => new()
        {
            Version = "1.0",
            SessionAttributes = new Dictionary<string, object> { ["disambig_type"] = "artist", ["disambig_index"] = 0 },
            Response = new ResponseBody
            {
                OutputSpeech = new PlainTextOutputSpeech { Text = "Vuoi i Pink Floyd? Di' no per il successivo." },
                Reprompt = new Reprompt { OutputSpeech = new PlainTextOutputSpeech { Text = "Vuoi i Pink Floyd?" } },
                ShouldEndSession = false,
            },
        };

    private static Dictionary<string, object> DialogSession(string targetName)
        => new() { [CastDispatcher.DialogCastTargetAttribute] = targetName };

    /// <summary>A confirm-turn intent (the yes that answers the disambiguation Ask): no castTarget slot at all.</summary>
    private static IntentRequest YesIntent() => new()
    {
        Type = "IntentRequest",
        RequestId = "r3",
        Locale = "it-IT",
        Intent = new Intent { Name = "AMAZON.YesIntent" },
    };

    private static Context IdleContext() => new() { AudioPlayer = new PlaybackState { PlayerActivity = "IDLE" } };

    private static Context PlayingContext() => new() { AudioPlayer = new PlaybackState { PlayerActivity = "PLAYING", Token = Guid.NewGuid().ToString("N") } };

    private static Context PausedWithTokenContext() => new() { AudioPlayer = new PlaybackState { PlayerActivity = "PAUSED", Token = Guid.NewGuid().ToString("N") } };

    [Fact]
    public async Task Launch_SpokenTarget_OpenSessionResponse_CarriesTheDialogAttribute()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // Item 1, the write half: the cast ask's first answer is the JF-420.2
            // disambiguation Ask (open session, no play directive). The spoken target
            // must survive the question: it is stamped onto the SAME response object,
            // beside the disambig_* attributes, and no launch happens.
            SkillResponse ask = DisambiguationAsk();
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ask, UserId, TimeSpan.Zero);

            Assert.Same(ask, after);
            Assert.Equal("cucina", after.SessionAttributes[CastDispatcher.DialogCastTargetAttribute]);
            Assert.Equal("artist", after.SessionAttributes["disambig_type"]);
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_SpokenTarget_SessionEndingResponse_IsNotStamped()
    {
        ApplyConfig(_liveConfig);
        try
        {
            // The JF-387 shape: a session-ending response (a not-found Tell) never
            // carries the dialog attribute, so the override dies with the dialog.
            SkillResponse answer = new()
            {
                Version = "1.0",
                Response = new ResponseBody { OutputSpeech = new PlainTextOutputSpeech { Text = "non ho trovato l'artista" }, ShouldEndSession = true },
            };
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", answer, UserId, TimeSpan.Zero);

            Assert.Same(answer, after);
            Assert.Null(after.SessionAttributes);
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_ConfirmTurn_DialogAttribute_CastsToTheNamedTarget()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", Label = "Cucina", TargetKind = "sonos" });
        try
        {
            // Item 1, the read half: the confirm turn (a yes with NO castTarget slot)
            // re-resolves the target from the dialog-carried attribute, overriding the
            // empty chain exactly like the slot tier did on the ask turn.
            SkillResponse after = await _dispatcher.TryCastAsync(YesIntent(), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero, DialogSession("cucina"));

            Assert.Empty(after.Response.Directives);
            Assert.Equal("Riproduzione su Cucina.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Equal("192.168.21.149", _target.Requests.Single().Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_ConfirmTurn_SpokenSlot_WinsOverTheDialogAttribute()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.90", TargetKind = "sonos" });
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("salotto"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero, DialogSession("cucina"));

            Assert.Equal("192.168.1.90", _target.Requests.Single().Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_ConfirmTurn_BlankSlot_FallsThroughToTheDialogAttribute()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // A blank fill reads as no slot (anti-pattern #7): the dialog attribute is
            // the surviving ask's target, not the blank fill.
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("   "), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero, DialogSession("cucina"));

            Assert.Equal("192.168.21.149", _target.Requests.Single().Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_ConfirmTurn_UnknownDialogTarget_ReplacesThePlayWithTheNamedError()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            SkillResponse after = await _dispatcher.TryCastAsync(YesIntent(), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero, DialogSession("xyzzyfoo"));

            Assert.Empty(after.Response.Directives);
            Assert.True(after.Response.ShouldEndSession);
            Assert.Equal("Non ho trovato nessun altoparlante chiamato xyzzyfoo. Altoparlanti configurati: cucina.", ((PlainTextOutputSpeech)after.Response.OutputSpeech).Text);
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_ChainMiss_AfterSpokenLaunch_UsesTheLastRoomMemory()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", Label = "Cucina", TargetKind = "sonos" });
        try
        {
            // Item 2: the voice cast leaves no binding, so the bare 'pausa' previously
            // resolved nothing. The launch wrote the last-room memory; the transport
            // seam, on a chain miss with a verifiably idle Echo, now reaches the room.
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);
            Assert.Single(_target.Requests);

            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Pause, IdleContext());

            Assert.NotNull(answer);
            Assert.True(answer!.Response.ShouldEndSession);
            Assert.Equal("Pausa su Cucina.", ((PlainTextOutputSpeech)answer.Response.OutputSpeech).Text);
            Assert.Equal("192.168.21.149", Assert.Single(_target.TransportCalls).Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_ChainBinding_StillWinsOverTheMemory()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // The explicit tiers keep winning: a spoken launch on the BOUND device wrote
            // the memory, but the transport seam resolves the JF-1014 chain first.
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), BoundDevice, ReplaceAllPlay(), UserId, TimeSpan.Zero);

            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, BoundDevice, CastTransportCommand.Pause, IdleContext());

            Assert.NotNull(answer);
            Assert.Equal("192.168.1.50", Assert.Single(_target.TransportCalls).Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_CancelInContinuingSession_MemoryStandsDown()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // F-A (fable's review of JF-1028): a Cancel inside an open session (the
            // caller marks it; dialog attributes present) is the user cancelling the
            // QUESTION: the memory must not stop the remembered room. The write
            // happened, the Echo is idle, the chain misses: every other condition
            // for the memory to serve holds, and the mark alone stands it down.
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(
                MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Stop, IdleContext(), cancelInContinuingSession: true);

            Assert.Null(answer);
            Assert.Empty(_target.TransportCalls);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_StopWithoutTheCancelMark_MemoryStillServes()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // The guard is the MARK, not the word: a bare Stop (no open session, the
            // one-shot 'stop the kitchen' ask) keeps the JF-1012 behavior and the
            // memory serves it.
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(
                MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Stop, IdleContext(), cancelInContinuingSession: false);

            Assert.NotNull(answer);
            Assert.Equal("192.168.21.149", Assert.Single(_target.TransportCalls).Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_CancelMark_OnPause_MemoryStillServes()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // The guard is Stop-ONLY: Pause stays served in every session shape (a
            // paused question cannot exist; pausing the room is always the ask).
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(
                MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Pause, IdleContext(), cancelInContinuingSession: true);

            Assert.NotNull(answer);
            Assert.Equal("192.168.21.149", Assert.Single(_target.TransportCalls).Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_MemoryExpired_FallsThroughToTheEchoAnswer()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-29T20:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        CastDispatcher dispatcher = BuildDispatcher(_target, MusicLibrary(), new CastTargetMemory(() => clock.Now));
        try
        {
            await dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);
            clock.Now = clock.Now.Add(CastDispatcher.LastTargetMemoryTtl).Add(TimeSpan.FromMinutes(1));

            SkillResponse? answer = await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Pause, IdleContext());

            Assert.Null(answer);
            Assert.Empty(_target.TransportCalls);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_Memory_FailsSafeWhenTheEchoOwnsPlayback()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);
            _target.TransportCalls.Clear();

            // The Echo started (or paused-with-a-token) its own playback since the cast:
            // the word belongs to the local device and a stale memory must not stop the
            // wrong room. A missing Context is UNCERTAIN and fails safe the same way.
            Assert.Null(await _dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Stop, PlayingContext()));
            Assert.Null(await _dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Stop, PausedWithTokenContext()));
            Assert.Null(await _dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Stop, alexaContext: null));
            Assert.Empty(_target.TransportCalls);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_Memory_PausedWithoutToken_ServesTheRoom()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // The PAUSED-without-token shape is an idle Echo (the local stream ended
            // long ago); the cast receiver is the only plausible owner of the word.
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(
                MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Resume,
                new Context { AudioPlayer = new PlaybackState { PlayerActivity = "PAUSED" } });

            Assert.NotNull(answer);
            Assert.Equal("192.168.21.149", Assert.Single(_target.TransportCalls).Host);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_Memory_FailsSafeOnTheBareStoppedVideoAppShape()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // Review F1: active VideoApp playback commonly reports a bare STOPPED (the
            // documented Echo Show shape), and a stalled local stream reports
            // BUFFER_UNDERRUN. The memory tier is an IDLE allowlist, so both shapes
            // stand down: the word stays with the local device.
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);
            _target.TransportCalls.Clear();

            Assert.Null(await _dispatcher.TryTransportCommandAsync(
                MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Pause,
                new Context { AudioPlayer = new PlaybackState { PlayerActivity = "STOPPED", Token = Guid.NewGuid().ToString("N") } }));
            Assert.Null(await _dispatcher.TryTransportCommandAsync(
                MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Pause,
                new Context { AudioPlayer = new PlaybackState { PlayerActivity = "BUFFER_UNDERRUN" } }));
            Assert.Empty(_target.TransportCalls);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task Launch_SpokenTarget_VideoAppLaunchResponse_IsNotStamped()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // Review F3: the seam only casts AudioPlayer play shapes, so a VideoApp
            // music launch (the seek-mode album concat, an open-session shape) plays
            // locally and must not leave the room armed for a later room-less play in
            // the same dialog.
            SkillResponse videoAppLaunch = new()
            {
                Version = "1.0",
                Response = new ResponseBody
                {
                    Directives = new List<IDirective> { new Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective() },
                    ShouldEndSession = null,
                },
            };
            SkillResponse after = await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", videoAppLaunch, UserId, TimeSpan.Zero);

            Assert.Same(videoAppLaunch, after);
            Assert.True(after.SessionAttributes == null || !after.SessionAttributes.ContainsKey(CastDispatcher.DialogCastTargetAttribute));
            Assert.Empty(_target.Requests);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_MemoryNotWritten_ByAFailedSpokenLaunch()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            CastDispatcher dispatcher = BuildDispatcher(new FixedOutcomeTarget(CastOutcome.Failed), MusicLibrary());
            await dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.NOBINDING", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            SkillResponse? answer = await dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.NOBINDING", CastTransportCommand.Pause, IdleContext());

            Assert.Null(answer);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_MemoryNotWritten_ByAChainResolutionLaunch()
    {
        ApplyConfig(_liveConfig);
        try
        {
            // A plain (no-slot) launch on the bound device succeeds, but only SPOKEN
            // launches write the memory: with the binding later removed, the chain
            // misses and the memory holds nothing (a chain launch is not a voice-cast
            // room the user asked for by name).
            await _dispatcher.TryCastAsync(MusicIntent(), BoundDevice, ReplaceAllPlay(), UserId, TimeSpan.Zero);
            Assert.Single(_target.Requests);
            _liveConfig.CastTargetBindings.Clear();

            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, BoundDevice, CastTransportCommand.Pause, IdleContext());

            Assert.Null(answer);
            Assert.Empty(_target.TransportCalls);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    [Fact]
    public async Task TransportCommand_Memory_IsDeviceScoped()
    {
        ApplyConfig(_liveConfig);
        _liveConfig.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "sonos" });
        try
        {
            // The memory keys on the REQUESTING Echo: a cast asked from the kitchen Echo
            // never serves a pause word spoken to another Echo.
            await _dispatcher.TryCastAsync(MusicIntentWithCastSlot("cucina"), "amzn1.ask.device.ECHOONE", ReplaceAllPlay(), UserId, TimeSpan.Zero);

            SkillResponse? answer = await _dispatcher.TryTransportCommandAsync(MusicIntent(), UserId, "amzn1.ask.device.ECHOTWO", CastTransportCommand.Pause, IdleContext());

            Assert.Null(answer);
            Assert.Empty(_target.TransportCalls);
        }
        finally
        {
            ApplyConfig(_liveConfig);
        }
    }

    private sealed class MutableClock(DateTimeOffset start)
    {
        public DateTimeOffset Now { get; set; } = start;
    }

    // --- Harness ---

    private static CastDispatcher BuildDispatcher(ICastTarget target, ILibraryManager library, CastTargetMemory? memory = null)
        => new(new[] { target }, library, TestHelpers.CreateDeviceQueueManager("cast-dispatcher"), new Mock<IUserManager>().Object, Microsoft.Extensions.Logging.LoggerFactory.Create(b => { }).CreateLogger<CastDispatcher>(), memory);


    private static ILibraryManager MusicLibrary()
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns<Guid>(id => new MediaBrowser.Controller.Entities.Audio.Audio { Id = id, Name = $"Song {id.ToString("N")[..4]}", RunTimeTicks = 20000000L * 1000 });
        return library.Object;
    }

    private static ILibraryManager BookLibrary()
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns<Guid>(id => new MediaBrowser.Controller.Entities.AudioBook { Id = id, Name = $"Book {id.ToString("N")[..4]}", RunTimeTicks = 36000000000L });
        return library.Object;
    }

    private static ILibraryManager ThrowingLibrary()
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Throws(new InvalidOperationException("library exploded"));
        return library.Object;
    }

    /// <summary>A recording fake target: keeps every CastRequest and transport call, scripts outcome/fault.</summary>
    private sealed class RecordingCastTarget : ICastTarget
    {
        public List<CastRequest> Requests { get; } = new();
        public List<(string Host, CastTransportCommand Command)> TransportCalls { get; } = new();
        public Func<CastRequest, CancellationToken, Task<CastOutcome>>? OnLaunch;

        public bool Matches(CastTargetBinding binding) => string.IsNullOrEmpty(binding?.TargetKind) || string.Equals(binding.TargetKind, "sonos", StringComparison.OrdinalIgnoreCase);

        public Task<CastOutcome> TryLaunchAsync(CastRequest request, CancellationToken budget)
        {
            Requests.Add(request);
            return OnLaunch != null ? OnLaunch(request, budget) : Task.FromResult(CastOutcome.Launched);
        }

        public Task<bool> TryTransportCommandAsync(string host, CastTransportCommand command, CancellationToken budget)
        {
            TransportCalls.Add((host, command));
            return Task.FromResult(true);
        }
    }

    private sealed class FixedOutcomeTarget(CastOutcome outcome) : ICastTarget
    {
        public bool Matches(CastTargetBinding binding) => true;
        public Task<CastOutcome> TryLaunchAsync(CastRequest request, CancellationToken budget) => Task.FromResult(outcome);
        public Task<bool> TryTransportCommandAsync(string host, CastTransportCommand command, CancellationToken budget) => Task.FromResult(true);
    }

    private sealed class FaultTarget(Exception fault) : ICastTarget
    {
        public bool Matches(CastTargetBinding binding) => true;
        public Task<CastOutcome> TryLaunchAsync(CastRequest request, CancellationToken budget) => throw fault;
        public Task<bool> TryTransportCommandAsync(string host, CastTransportCommand command, CancellationToken budget) => Task.FromResult(true);
    }
}
