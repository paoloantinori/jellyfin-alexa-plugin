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

    private PlayAlbumIntentHandler CreateHandler() => TestHelpers.CreatePlayAlbumHandler(_fx, _queueManager);

    private static IntentRequest CreateIntentRequest(string album) => TestHelpers.CreatePlayAlbumIntentRequest(album);

    private SessionInfo CreateSession() => TestHelpers.CreateDeviceTestSession(_fx.SessionManager, _fx.LoggerFactory);

    /// <summary>
    /// The AlbumDeepResumeTests fixture shape (the JF-1005 hoist,
    /// <see cref="TestHelpers.SetupDeepResumeAlbum"/>): a paging-honoring tracks
    /// mock (initial page 5, the deep unpaged fetch all) with in-progress UserData
    /// (fixed at one minute) on the track at <paramref name="progressTrackIndex"/>,
    /// plus a query recorder.
    /// </summary>
    private (MusicAlbum Album, List<BaseItem> Tracks) SetupAlbum(
        int trackCount,
        int? progressTrackIndex = null,
        List<InternalItemsQuery>? queries = null)
        => TestHelpers.SetupDeepResumeAlbum(
            _fx,
            trackCount,
            albumName: "Resume Flag Album",
            progressTrackIndex: progressTrackIndex,
            positionTicks: TimeSpan.FromMinutes(1).Ticks,
            queries: queries);

    private static AudioPlayerPlayDirective GetPlayDirective(SkillResponse response)
        => TestHelpers.GetRequiredPlayDirective(response);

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
