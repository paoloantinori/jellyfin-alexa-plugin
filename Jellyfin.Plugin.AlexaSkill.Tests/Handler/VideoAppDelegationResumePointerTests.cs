using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using global::Alexa.NET;
using global::Alexa.NET.Request;
using global::Alexa.NET.Request.Type;
using global::Alexa.NET.Response;
using global::Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-990: the VideoApp delegation branch writes NO current-item pointer (no
/// AudioPlayer queue identity to advance), so these pins hold the carry-skip
/// contract: the SetQueue that follows a VideoApp-routed queue launch DROPS the
/// dead AudioPlayer queue's stale pointer instead of carrying it, and the bare open
/// after "X stopped, then a VideoApp album/book launch" offers the LAUNCHED item,
/// never the dead song. The Audio-path RecordLaunchCurrentItem carry (JF-984) is
/// pinned elsewhere and stays untouched.
/// </summary>
[Collection("Plugin")]
public class VideoAppDelegationResumePointerTests : PluginTestBase
{
    private const string DeviceId = "test-device";

    private readonly Mock<ISessionManager> _sessionManagerMock;
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly Mock<IUserManager> _userManagerMock;
    private readonly Mock<IUserDataManager> _userDataManagerMock;
    private readonly ILoggerFactory _loggerFactory;

    public VideoAppDelegationResumePointerTests()
    {
        _sessionManagerMock = new Mock<ISessionManager>();
        _libraryManagerMock = new Mock<ILibraryManager>();
        _userManagerMock = new Mock<IUserManager>();
        _userDataManagerMock = new Mock<IUserDataManager>();
        _loggerFactory = LoggerFactory.Create(b => { });

        _userManagerMock.Setup(u => u.GetUserById(It.IsAny<Guid>()))
            .Returns(TestHelpers.CreateJellyfinUser());
    }

    private SessionInfo CreateSession() => TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);

    private LaunchRequestHandler CreateLaunchHandler()
        => new LaunchRequestHandler(
            _sessionManagerMock.Object,
            new PluginConfiguration { ServerAddress = "http://localhost:8096", NativeControlsForAudio = true },
            _libraryManagerMock.Object,
            _userManagerMock.Object,
            _userDataManagerMock.Object,
            _loggerFactory);

    /// <summary>The bare-open context: the AudioPlayer token still names the dead song X.</summary>
    private static Context CreateContextWithStaleToken(string staleToken)
    {
        Context context = TestHelpers.CreateContextWithVideoApp(DeviceId);
        context.AudioPlayer = new PlaybackState
        {
            Token = staleToken,
            OffsetInMilliseconds = 0
        };
        return context;
    }

    private static string? ReadOfferedItemId(SkillResponse response)
    {
        Assert.NotNull(response.SessionAttributes);
        Assert.True(response.SessionAttributes.ContainsKey("resume_state"), "the bare open must carry a resume offer");
        return ResumeHelper.ReadState(response.SessionAttributes)!.ItemId;
    }

    /// <summary>
    /// Fable's demanded pin: X stopped (both stores name it), then a VideoApp-routed
    /// ALBUM queue launch through the REAL delegation path (the chokepoint's
    /// native-controls return, the AlbumPlayService shape) and its SetQueue tail, then
    /// the bare open. Pre-fix the carried stale pointer matched the dead token and the
    /// open resolved "not stale" (no offer for the launch); post-fix the reset drops
    /// the dead triple and the offer names the LAUNCHED item.
    /// </summary>
    [Fact]
    public async Task VideoAppAlbumLaunch_ClearsStalePointer_AndBareOpenOffersLaunchedItem()
    {
        var deadSong = Guid.NewGuid();
        var launchedTrack = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            ServerAddress = "http://localhost:8096/",
            NativeControlsForAudio = true
        };
        using DeviceQueueManager manager = new(TestHelpers.CreateRegisteredTempDir("jf990-pointer"), _loggerFactory.CreateLogger<DeviceQueueManager>());
        using IDisposable scope = TestHelpers.SwapPluginLedgerScope(config, _loggerFactory, manager, "jf990-plugin");

        // X stopped: the stop-event pointer and the launch ledger both name the dead song.
        manager.SetQueue(DeviceId, new List<string> { deadSong.ToString() }, 0);
        DeviceQueue seeded = manager.GetOrCreateQueue(DeviceId);
        seeded.CurrentItemId = deadSong.ToString();
        seeded.CurrentPositionTicks = TimeSpan.FromMinutes(2).Ticks;
        seeded.CurrentItemWrittenAt = DateTime.UtcNow.AddMinutes(-1);
        manager.RecordLastPlayed(DeviceId, deadSong.ToString(), DeviceQueueManager.LaunchRoute.Audio);

        // The VideoApp queue launch through the REAL delegation path (the AlbumPlayService
        // seek-mode shape: BuildAudioPlayerResponse with a collection parent on a
        // native-controls-audio device delegates to BuildVideoAppAudioResponse's ALBUM
        // CONCAT arm and returns BEFORE the chokepoint's pointer write).
        var user = TestHelpers.CreateTestUser();
        Guid albumId = Guid.NewGuid();
        PlaybackLaunchBuilder launch = TestHelpers.CreateLaunchBuilder(config);
        launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll,
            "https://stream/launched-track",
            launchedTrack.ToString(),
            new Audio { Id = launchedTrack, Name = "Launched Track", ParentId = albumId },
            user,
            TestHelpers.CreateContextWithVideoApp(DeviceId),
            collectionParentId: albumId,
            queueManager: manager);

        // The queue-building tail (the JF-687 ordering): SetQueue AFTER the builder.
        // The builder recorded a VideoApp-route last-played entry and wrote NO pointer,
        // so the reset must DROP the dead song's triple instead of carrying it (the
        // pre-JF-984 shape; JF-990's route-gated carry skip).
        manager.SetQueue(DeviceId, new List<string> { launchedTrack.ToString(), Guid.NewGuid().ToString() }, 0);
        DeviceQueue after = manager.GetOrCreateQueue(DeviceId);
        Assert.Null(after.CurrentItemId);
        Assert.Null(after.CurrentItemWrittenAt);

        // The resume truth-source falls to the last-played record THIS launch wrote.
        (string? resumeItemId, _) = manager.GetDeviceResumePointer(DeviceId);
        Assert.Equal(launchedTrack.ToString(), resumeItemId);

        // The reader hit: the bare open with the dead token offers the LAUNCHED item.
        _libraryManagerMock.Setup(l => l.GetItemById(launchedTrack))
            .Returns(new Audio { Id = launchedTrack, Name = "Launched Track" });
        _userDataManagerMock
            .Setup(u => u.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), It.IsAny<MediaBrowser.Controller.Entities.BaseItem>()))
            .Returns(new MediaBrowser.Controller.Entities.UserItemData { Key = "test", Played = false, PlaybackPositionTicks = TimeSpan.FromMinutes(1).Ticks });

        LaunchRequestHandler handler = CreateLaunchHandler();
        SkillResponse open = await handler.HandleAsync(
            new LaunchRequest { Locale = "en-US" },
            CreateContextWithStaleToken(deadSong.ToString()),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            CancellationToken.None);

        Assert.Equal(launchedTrack.ToString(), ReadOfferedItemId(open));
        Assert.Contains("Launched Track", TestHelpers.GetSpeechText(open), StringComparison.Ordinal);
    }

    /// <summary>
    /// The book arm of the same shape: the BuildAudiobookResumeResponse launch (the
    /// AudiobookPlayResolver tracked-resume path) followed by its ApplyBookPlaybackState
    /// SetQueue tail drops the stale pointer the same way, and the bare open offers the
    /// book chapter.
    /// </summary>
    [Fact]
    public async Task AudiobookResumeLaunch_ClearsStalePointer_AndResumeNamesLaunchedBook()
    {
        var deadSong = Guid.NewGuid();
        var config = new PluginConfiguration
        {
            ServerAddress = "http://localhost:8096/",
            NativeControlsForAudio = true
        };
        using DeviceQueueManager manager = new(TestHelpers.CreateRegisteredTempDir("jf990-book"), _loggerFactory.CreateLogger<DeviceQueueManager>());
        using IDisposable scope = TestHelpers.SwapPluginLedgerScope(config, _loggerFactory, manager, "jf990-book-plugin");

        manager.SetQueue(DeviceId, new List<string> { deadSong.ToString() }, 0);
        DeviceQueue seeded = manager.GetOrCreateQueue(DeviceId);
        seeded.CurrentItemId = deadSong.ToString();
        seeded.CurrentItemWrittenAt = DateTime.UtcNow.AddMinutes(-1);
        manager.RecordLastPlayed(DeviceId, deadSong.ToString(), DeviceQueueManager.LaunchRoute.Audio);

        var (chapter, bookFolder, library) = TestHelpers.CreateVerifiedBookChapter();
        PlaybackLaunchBuilder launch = TestHelpers.CreateLaunchBuilder(config);
        launch.BuildAudiobookResumeResponse(
            chapter,
            TimeSpan.FromMinutes(10).Ticks,
            TestHelpers.CreateTestUser(),
            TestHelpers.CreateContextWithVideoApp(DeviceId),
            library.Object);

        // The queue-building tail the real path runs (ApplyBookPlaybackState SetQueues
        // the book's tracks after the builder): the dead song's triple is dropped.
        manager.SetQueue(DeviceId, new List<string> { chapter.Id.ToString() }, 0);
        Assert.Null(manager.GetOrCreateQueue(DeviceId).CurrentItemId);

        (string? resumeItemId, _) = manager.GetDeviceResumePointer(DeviceId);
        Assert.Equal(chapter.Id.ToString(), resumeItemId);

        // The bare open offers the book chapter, not the dead song.
        _libraryManagerMock.Setup(l => l.GetItemById(chapter.Id)).Returns(chapter);
        _userDataManagerMock
            .Setup(u => u.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), It.IsAny<MediaBrowser.Controller.Entities.BaseItem>()))
            .Returns(new MediaBrowser.Controller.Entities.UserItemData { Key = "test", Played = false, PlaybackPositionTicks = TimeSpan.FromMinutes(10).Ticks });

        LaunchRequestHandler handler = CreateLaunchHandler();
        SkillResponse open = await handler.HandleAsync(
            new LaunchRequest { Locale = "en-US" },
            CreateContextWithStaleToken(deadSong.ToString()),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            CancellationToken.None);

        Assert.Equal(chapter.Id.ToString(), ReadOfferedItemId(open));
    }
}
