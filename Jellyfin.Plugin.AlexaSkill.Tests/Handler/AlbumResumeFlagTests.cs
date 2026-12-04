#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using global::Alexa.NET.Request;
using global::Alexa.NET.Request.Type;
using global::Alexa.NET.Response;
using global::Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Querying;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-923.1 (the fork #43 AlbumResumeEnabled port): the resume-off flag holds ALL
/// THREE resume gates of the album head closed. The pins ride the SAME fixture shape
/// as <see cref="AlbumDeepResumeTests"/> (in-page progress and beyond-page progress;
/// the deep fetch the flag must also suppress) plus the per-user override precedence
/// in both directions (per-user false over a true global, per-user true over a false
/// global). The global default is flipped per test through the fixture's live
/// <c>PluginConfiguration</c> reference (the resolver reads it at request time).
/// The JF-974 album-shuffle twin never resumes regardless of this flag; that
/// invariant stays pinned by the shuffle suite's full-queue commits (the twin takes no
/// user-data manager at all, so a resume slice is structurally unreachable there).
/// </summary>
[Collection("Plugin")]
public class AlbumResumeFlagTests : PluginTestBase, IDisposable
{
    private readonly HandlerTestFixture _fx;
    private readonly DeviceQueueManager _queueManager;

    public AlbumResumeFlagTests()
    {
        _fx = new HandlerTestFixture();
        _queueManager = TestHelpers.CreateDeviceQueueManager("AlbumResumeFlagTests");
        TestHelpers.EnsurePluginInstance(_fx.Config, _fx.LoggerFactory, c => { }, "album-resume-flag-tests");
    }

    public void Dispose() => _queueManager.Dispose();

    private void SetGlobalDefault(bool value) => _fx.Config.DefaultAlbumResumeEnabled = value;

    private PlayAlbumIntentHandler CreateHandler()
    {
        return new PlayAlbumIntentHandler(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object,
            _fx.LoggerFactory,
            _fx.CreateSongHandler(),
            _queueManager);
    }

    private static IntentRequest CreateIntentRequest(string album)
    {
        var intent = new Intent { Name = IntentNames.PlayAlbum };
        intent.Slots = new Dictionary<string, Slot>
        {
            ["album"] = new Slot { Name = "album", Value = album }
        };

        return new IntentRequest { Intent = intent, Locale = "en-US", RequestId = "test-req" };
    }

    private SessionInfo CreateSession()
    {
        var session = TestHelpers.CreateTestSession(_fx.SessionManager.Object, _fx.LoggerFactory);
        session.DeviceId = "test-device";
        return session;
    }

    /// <summary>
    /// The AlbumDeepResumeTests fixture shape: a paging-honoring tracks mock (initial
    /// page 5, the deep unpaged fetch all) with optional in-progress UserData on the
    /// track at <paramref name="progressTrackIndex"/>, plus a query recorder.
    /// </summary>
    private (MusicAlbum Album, List<BaseItem> Tracks) SetupAlbum(
        int trackCount,
        int? progressTrackIndex = null,
        List<InternalItemsQuery>? queries = null)
    {
        var album = new MusicAlbum { Name = "Resume Flag Album", Id = Guid.NewGuid(), ProductionYear = 2020 };
        List<BaseItem> tracks = Enumerable.Range(1, trackCount)
            .Select(i => (BaseItem)new Audio
            {
                Name = $"Resume Flag Album track {i:00}",
                Id = Guid.NewGuid(),
                Album = album.Name,
                ParentId = album.Id,
                RunTimeTicks = TimeSpan.FromMinutes(4).Ticks
            })
            .ToList();

        Guid? progressRowId = progressTrackIndex is int idx ? tracks[idx].Id : null;

        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { album });

        TestHelpers.SetupAlbumPages(
            _fx.LibraryManager,
            tracks,
            queries,
            playedRow: _ => false,
            resumableRow: c => c.Id == progressRowId);

        if (progressRowId != null)
        {
            var inProgress = new UserItemData
            {
                Key = "test",
                Played = false,
                PlaybackPositionTicks = TimeSpan.FromMinutes(1).Ticks
            };
            _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), It.IsAny<BaseItem>()))
                .Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) =>
                    item.Id == progressRowId ? inProgress : null);
        }

        return (album, tracks);
    }

    private static AudioPlayerPlayDirective GetPlayDirective(SkillResponse response)
    {
        AudioPlayerPlayDirective? playDirective = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(playDirective);
        return playDirective!;
    }

    private static void AssertNoResumeWork(List<InternalItemsQuery> queries)
    {
        // The whole resume machinery stays cold: no deep unpaged fetch, no probes.
        Assert.DoesNotContain(queries, q => q.Limit is null);
        Assert.Equal(0, queries.Count(q => q.IsPlayed == true || q.IsResumable == true));
    }

    /// <summary>
    /// The shared per-test arrangement (the four test bodies' identical preamble, the
    /// simplify round): set the global default, build the handler, the context and the
    /// session, stub the Jellyfin user, and stamp the per-user override onto the
    /// request user (null = inherit the global default). Each test adds only its
    /// fixture and its asserts.
    /// </summary>
    private (PlayAlbumIntentHandler Handler, Context Context, SessionInfo Session, Entities.User User) Arrange(
        bool globalDefault,
        bool? perUserOverride = null)
    {
        SetGlobalDefault(globalDefault);
        var handler = CreateHandler();
        var context = _fx.CreateContext();
        var session = CreateSession();
        _fx.SetupUserMock();
        Entities.User user = _fx.CreateUser();
        user.AlbumResumeEnabled = perUserOverride;
        return (handler, context, session, user);
    }

    // Global default OFF: in-page progress must NOT move the launch. Track 1 launches,
    // the page queue starts at track 1, the continuation keeps the page-1 offset, and
    // neither the resume probes nor the deep fetch ran.
    [Fact]
    public async Task HandleAsync_GlobalOff_InPageProgress_StartsAtTrackOne_NoResumeWork()
    {
        var (handler, context, session, user) = Arrange(globalDefault: false);

        var queries = new List<InternalItemsQuery>();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(26, progressTrackIndex: 2, queries: queries);

        try
        {
            SkillResponse response = await handler.HandleAsync(
                CreateIntentRequest("resume flag album"), context, user, session, CancellationToken.None);

            AudioPlayerPlayDirective playDirective = GetPlayDirective(response);
            Assert.Equal(tracks[0].Id.ToString(), playDirective.AudioItem.Stream.Token);
            Assert.Equal(tracks[0].Id, session.FullNowPlayingItem!.Id);
            Assert.Equal(tracks[0].Id, session.NowPlayingQueue[0].Id);

            QueueContinuation? continuation = QueueContinuationStore.Get(session.UserId, context.System.Device.DeviceID!);
            Assert.NotNull(continuation);
            Assert.Equal(5, continuation!.StartIndex);

            AssertNoResumeWork(queries);
        }
        finally
        {
            QueueContinuationStore.Remove(session.UserId, context.System.Device.DeviceID!);
        }
    }

    // Global default OFF: progress BEYOND the page (the deep-resume shape) is equally
    // held closed: track 1 launches and the unpaged deep fetch never runs.
    [Fact]
    public async Task HandleAsync_GlobalOff_ProgressBeyondPage_StartsAtTrackOne_NoDeepFetch()
    {
        var (handler, context, session, user) = Arrange(globalDefault: false);

        var queries = new List<InternalItemsQuery>();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(26, progressTrackIndex: 21, queries: queries);

        try
        {
            SkillResponse response = await handler.HandleAsync(
                CreateIntentRequest("resume flag album"), context, user, session, CancellationToken.None);

            AudioPlayerPlayDirective playDirective = GetPlayDirective(response);
            Assert.Equal(tracks[0].Id.ToString(), playDirective.AudioItem.Stream.Token);
            Assert.Equal(5, session.NowPlayingQueue.Count);
            Assert.Equal(tracks[4].Id, session.NowPlayingQueue[4].Id);

            AssertNoResumeWork(queries);
        }
        finally
        {
            QueueContinuationStore.Remove(session.UserId, context.System.Device.DeviceID!);
        }
    }

    // Per-user false overrides a true global (the precedence leg of AC #2).
    [Fact]
    public async Task HandleAsync_PerUserFalse_OverridesGlobalTrue_StartsAtTrackOne()
    {
        var (handler, context, session, user) = Arrange(globalDefault: true, perUserOverride: false);

        var queries = new List<InternalItemsQuery>();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(26, progressTrackIndex: 2, queries: queries);

        try
        {
            SkillResponse response = await handler.HandleAsync(
                CreateIntentRequest("resume flag album"), context, user, session, CancellationToken.None);

            AudioPlayerPlayDirective playDirective = GetPlayDirective(response);
            Assert.Equal(tracks[0].Id.ToString(), playDirective.AudioItem.Stream.Token);
            Assert.Equal(tracks[0].Id, session.FullNowPlayingItem!.Id);

            AssertNoResumeWork(queries);
        }
        finally
        {
            QueueContinuationStore.Remove(session.UserId, context.System.Device.DeviceID!);
        }
    }

    // Per-user true overrides a false global: the track-3 progress launches track 3
    // even though the global default disables resume (the other precedence leg).
    [Fact]
    public async Task HandleAsync_PerUserTrue_OverridesGlobalFalse_ResumesAtPosition()
    {
        var (handler, context, session, user) = Arrange(globalDefault: false, perUserOverride: true);

        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(26, progressTrackIndex: 2);

        try
        {
            SkillResponse response = await handler.HandleAsync(
                CreateIntentRequest("resume flag album"), context, user, session, CancellationToken.None);

            AudioPlayerPlayDirective playDirective = GetPlayDirective(response);
            Assert.Equal(tracks[2].Id.ToString(), playDirective.AudioItem.Stream.Token);
            Assert.Equal(tracks[2].Id, session.FullNowPlayingItem!.Id);
        }
        finally
        {
            QueueContinuationStore.Remove(session.UserId, context.System.Device.DeviceID!);
        }
    }
}
