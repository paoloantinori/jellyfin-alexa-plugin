using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using global::Alexa.NET;
using global::Alexa.NET.Request;
using global::Alexa.NET.Request.Type;
using global::Alexa.NET.Response;
using global::Alexa.NET.Response.Directive;
using Alexa.NET.Assertions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Entities;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Model.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// Tests for ResumeIntentHandler fallback tier 4: Jellyfin server-side progress
/// when no AudioPlayer token, no session FullNowPlayingItem, and no DeviceQueue state exists.
/// </summary>
[Collection("Plugin")]
public class ResumeIntentHandlerServerProgressTests : PluginTestBase, IDisposable
{
    private readonly HandlerTestFixture _fx = new HandlerTestFixture("http://localhost:8096", configure: c => c.StreamProxyEnabled = false);
    private readonly JellyfinUser _jellyfinUser;
    private readonly Guid _sessionUserId;

    public ResumeIntentHandlerServerProgressTests()
    {
        _jellyfinUser = TestHelpers.CreateJellyfinUser();
        _sessionUserId = Guid.NewGuid();

        TestHelpers.EnsurePluginInstance(
            _fx.Config,
            _fx.LoggerFactory,
            c => { },
            "resume-server-progress-tests");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    private sealed class RecordingResumeHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILoggerFactory loggerFactory,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager)
        : ResumeIntentHandler(sessionManager, config, loggerFactory, libraryManager, userManager, userDataManager)
    {
        public ProgressiveSpeechCapture Progressive { get; } = new();

        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Progressive.Record(context, request, message);
    }

    private RecordingResumeHandler CreateHandler()
    {
        return new RecordingResumeHandler(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LoggerFactory,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object);
    }

    private static IntentRequest CreateResumeRequest()
    {
        return new IntentRequest
        {
            Type = "IntentRequest",
            Locale = "en-US",
            Intent = new global::Alexa.NET.Request.Intent { Name = "AMAZON.ResumeIntent" }
        };
    }

    private static Context CreateContextNoAudioPlayer()
    {
        return new Context
        {
            System = new global::Alexa.NET.Request.AlexaSystem
            {
                Device = new global::Alexa.NET.Request.Device { DeviceID = "test-device" },
                User = new global::Alexa.NET.Request.User { AccessToken = Guid.NewGuid().ToString() },
                ApiAccessToken = "test-token",
                ApiEndpoint = "https://api.amazonalexa.com"
            },
            AudioPlayer = new PlaybackState
            {
                PlayerActivity = "IDLE"
            }
        };
    }

    private SessionInfo CreateEmptySession()
    {
        var session = TestHelpers.CreateTestSession(_fx.SessionManager.Object, _fx.LoggerFactory);
        session.UserId = _sessionUserId;
        // FullNowPlayingItem is null by default -- triggers server-side fallback
        _fx.UserManager.Setup(x => x.GetUserById(_sessionUserId)).Returns(_jellyfinUser);
        return session;
    }

    [Fact]
    public async Task ServerProgressFallback_AudioBook_ReturnsAudioWithOffset()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        // Server has an audiobook chapter with progress at 5 minutes
        var audioItem = new Audio
        {
            Name = "Chapter 7",
            Id = Guid.NewGuid(),
            Path = "/audiobooks/book/chapter7.mp3"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { audioItem });

        long progressTicks = TimeSpan.FromMinutes(5).Ticks;
        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = progressTicks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response);

        // Should return AudioPlayer directive with correct offset
        var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Equal(PlayBehavior.ReplaceAll, audioDirective.PlayBehavior);

        int expectedOffsetMs = (int)TimeSpan.FromMinutes(5).TotalMilliseconds;
        Assert.Equal(expectedOffsetMs, audioDirective.AudioItem.Stream.OffsetInMilliseconds);
    }

    [Fact]
    public async Task ServerProgressFallback_Movie_ReturnsVideoAppResponse()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        // Server has a movie with progress at 30 minutes
        var movie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Name = "Test Movie",
            Id = Guid.NewGuid(),
            Path = "/movies/test.mkv"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });

        long progressTicks = TimeSpan.FromMinutes(30).Ticks;
        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = progressTicks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response);

        Assert.NotNull(response.Response.Directives);
        Assert.Single(response.Response.Directives);

        // JF-501: the announce rides the progressive-response vehicle; the final launch
        // response carries the directive ONLY. The progressive speech contains the movie
        // name and position information.
        Assert.Null(response.Response.OutputSpeech);
        Assert.True(handler.Progressive.Contains("Test Movie"), "progressive announce must speak the movie title");
        Assert.True(handler.Progressive.Contains("30m"), "progressive announce must speak the resume position");
    }

    /// <summary>
    /// JF-565: the server-progress fallback is a RESUME ask, so an episode routed to
    /// the HLS remux must carry the stored position on the launch URL (?start=):
    /// VideoApp has no offset parameter, the slice IS the resume mechanism.
    /// </summary>
    [Fact]
    public async Task ServerProgressFallback_RemuxEpisode_MintsStartSliceOnLaunchUrl()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        var episodeId = Guid.NewGuid();
        var episode = new TestHelpers.TestEpisodeWithStreams(
            "The Convention",
            episodeId,
            TestHelpers.TestStream(MediaStreamType.Video, "h264"),
            TestHelpers.TestStream(MediaStreamType.Audio, "eac3"));
        episode.RunTimeTicks = TimeSpan.FromMinutes(30).Ticks;

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode });

        long resumeTicks = TimeSpan.FromMinutes(10).Ticks;
        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = resumeTicks, Played = false });

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        var directive = Assert.IsType<VideoAppLaunchDirective>(Assert.Single(response.Response.Directives));
        Assert.Contains($"/alexaskill/api/video-audio/episode/{episodeId}/stream.m3u8?start={resumeTicks}&token=", directive.VideoItem.Source, StringComparison.Ordinal);
    }

    /// <summary>
    /// JF-586: the server-progress resume of an EPISODE on a SCREENLESS device (an
    /// Echo Dot) degrades to the AudioPlayer audio-only launch instead of the
    /// screen-required refusal; a decodable episode keeps the static /Audio stream
    /// with the stored position on the DIRECTIVE (AudioPlayer can seek a static
    /// stream; the VideoApp Static route cannot).
    /// </summary>
    [Fact]
    public async Task ServerProgressFallback_Episode_ScreenlessDevice_DegradesToAudioPlayer()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = TestHelpers.CreateScreenlessContext();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        var episodeId = Guid.NewGuid();
        var episode = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Name = "The Convention",
            Id = episodeId,
            Path = "/tv/the-office/s03e02.mkv",
            RunTimeTicks = TimeSpan.FromMinutes(30).Ticks
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode });

        long resumeTicks = TimeSpan.FromMinutes(20).Ticks;
        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = resumeTicks, Played = false });

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        var directive = Assert.IsType<AudioPlayerPlayDirective>(Assert.Single(response.Response.Directives));
        Assert.Contains($"/Audio/{episodeId}/stream?static=true&api_key=", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Equal((int)TimeSpan.FromMinutes(20).TotalMilliseconds, directive.AudioItem.Stream.OffsetInMilliseconds);
        Assert.True(response.Response.ShouldEndSession, "JF-299: the AudioPlayer play ends the session");
        Assert.DoesNotContain("requires a device with a screen", TestHelpers.GetSpeechText(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerProgressFallback_NoProgress_ReturnsNoMediaPlaying()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        // No items with progress on the server
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response.OutputSpeech);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Contains("nothing is currently playing", speech, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ServerProgressFallback_AnnouncesPosition_WhenEnabled()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = true
        });

        var session = CreateEmptySession();

        // Server has an audio item with progress at 2 minutes 30 seconds
        var audioItem = new Audio
        {
            Name = "Test Song",
            Id = Guid.NewGuid(),
            Path = "/music/test.mp3"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { audioItem });

        long progressTicks = TimeSpan.FromMinutes(2).Ticks + TimeSpan.FromSeconds(30).Ticks;
        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = progressTicks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response.OutputSpeech);

        // Output speech should contain position announcement (from ResumingAtPosition string)
        var speech = Assert.IsType<PlainTextOutputSpeech>(response.Response.OutputSpeech);
        Assert.Contains("resuming", speech.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ServerProgressFallback_SkipsPlayedItems()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        var inProgressItem = new Audio
        {
            Name = "In Progress Song",
            Id = Guid.NewGuid(),
            Path = "/music/inprogress.mp3"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.Is<InternalItemsQuery>(q => q.IsPlayed == false)))
            .Returns(new List<BaseItem> { inProgressItem });

        var inProgressUserData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = TimeSpan.FromMinutes(1).Ticks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), inProgressItem))
            .Returns(inProgressUserData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);

        // Should play the in-progress item, not the played one
        var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Contains(inProgressItem.Id.ToString(), audioDirective.AudioItem.Stream.Url);
        Assert.Equal((int)TimeSpan.FromMinutes(1).TotalMilliseconds, audioDirective.AudioItem.Stream.OffsetInMilliseconds);
    }

    [Fact]
    public async Task ServerProgressFallback_SkipsZeroProgressItems()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        // Item with zero progress should be skipped
        var zeroProgressItem = new Audio
        {
            Name = "Zero Progress Song",
            Id = Guid.NewGuid(),
            Path = "/music/zero.mp3"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { zeroProgressItem });

        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = 0,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response.OutputSpeech);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Contains("nothing is currently playing", speech, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ServerProgressFallback_NullSession_ReturnsNoMediaPlaying()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();
        var user = TestHelpers.CreateTestUser();

        // null session should return NoMediaPlaying (handler checks session == null)
        var response = await handler.HandleAsync(request, context, user, null!, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response.OutputSpeech);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Contains("nothing is currently playing", speech, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ServerProgressFallback_Episode_ReturnsVideoAppResponse()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        // Server has a TV episode with progress
        var episode = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Name = "Test Episode",
            Id = Guid.NewGuid(),
            Path = "/tv/show/s01e01.mkv"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode });

        long progressTicks = TimeSpan.FromMinutes(15).Ticks;
        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = progressTicks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);

        Assert.NotNull(response.Response.Directives);
        Assert.Single(response.Response.Directives);
    }

    /// <summary>
    /// JF-563: with NativeControlsForBooks on, fallback-4 resumes an audiobook through
    /// the same sliced VideoApp HLS playlist PlayBook uses (tracker position first), not
    /// the flat /Audio stream.
    /// </summary>
    [Fact]
    public async Task ServerProgressFallback_AudioBook_NativeControlsOn_ResumesViaSlicedHlsPlaylist()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        var tracker = TestHelpers.CreatePositionTracker("resume-ab");
        var ledger = TestHelpers.CreateDeviceQueueManager("resume-ab-ledger");
        using var pluginQueueSwap = TestHelpers.SwapPluginQueueManager(ledger);
        // Declaration order is deliberate (the JF-633 review): reverse-declaration
        // disposal runs the TRACKER first, the ledger second, the old literal order.
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var context = CreateContextNoAudioPlayer();

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            });

            var session = CreateEmptySession();

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Chapter 7",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter7.mp3"
            };

            // JF-794: the builders' verified climb resolves the ParentId to the book
            // FOLDER (the chapter file sits directly inside it).
            _fx.SetupBookFolder(bookFolderId, "The Book", "/audiobooks/book");

            _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
                .Returns(new List<BaseItem> { chapter });

            // Tracker holds segment 31 (conservative resume position 30 * 10s = 5 min);
            // server-side progress says 2 min. The tracker must win (PlayBook's order).
            tracker.RecordSegment(bookFolderId.ToString(), 31);
            var userData = new UserItemData
            {
                Key = "test",
                PlaybackPositionTicks = TimeSpan.FromMinutes(2).Ticks,
                Played = false
            };

            _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
                .Returns(userData);

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            var videoDirective = Assert.IsType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
                Assert.Single(response.Response.Directives));
            Assert.Empty(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Contains(
                $"alexaskill/api/video-audio/audiobook/{bookFolderId}/stream.m3u8?start={TimeSpan.FromMinutes(5).Ticks}&token=",
                videoDirective.VideoItem!.Source,
                StringComparison.Ordinal);

            // JF-563 review: the VideoApp launch bypasses the AudioPlayer chokepoint, so
            // the builder must have recorded the device last-played ledger itself.
            Assert.Equal(chapter.Id.ToString(), ledger.GetLastPlayedItemId("test-device"));
            // JF-894: the resume record follows the accepted verified climb, so it
            // always mints the book verdict route.
            Assert.Equal(DeviceQueueManager.LaunchRoute.VideoAppAudiobook, ledger.GetLastPlayedSnapshot("test-device").Route);
        }
        finally
        {
            // Config flag only (not resource teardown): the tracker and ledger
            // teardown lives in the swap scopes above (JF-633 chained all resource
            // teardown through the usings).
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-694 mint-site pin: a ONE-chapter book holding a recorded position must mint the
    /// sliced resume URL. The tracker is seeded with the translated contract the record
    /// layer now writes for the one-chapter shape (pinned controller-side by
    /// GetSegment_SingleChapterAudioBookLeaf_RecordsUnderBookKeyOnConcatTimeline: the
    /// BOOK key at the translated 10s-timeline index), so this pin locks that the mint
    /// reads THAT key and passes the position through unchanged: the VideoApp source is
    /// audiobook/{parent}/stream.m3u8?start=50s. The serve side of that URL is pinned by
    /// the JF-686 slice tests.
    /// RED (the position seeded under the chapter LEAF key instead, the pre-JF-694
    /// candidate-1 shape the old Folder-only gate would have produced): the mint reads
    /// the book key, sees a cold tracker, and answers the fresh no-start launch, so the
    /// ?start= assert flips.
    /// </summary>
    [Fact]
    public async Task ServerProgressFallback_OneChapterBook_BookKeyPosition_MintsSlicedResumeUrl()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        var tracker = TestHelpers.CreatePositionTracker("resume-jf694-onechapter");
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var context = CreateContextNoAudioPlayer();

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            });

            var session = CreateEmptySession();

            // The ONE-chapter shape: the book folder's only child is the chapter itself,
            // so the concat endpoint redirects to the chapter-leaf serve the record path
            // now tracks.
            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "The Only Chapter",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/one-chapter-book/the-only-chapter.mp3"
            };

            // JF-794: the builders' verified climb resolves the ParentId to the book
            // FOLDER (the chapter file sits directly inside it).
            _fx.SetupBookFolder(bookFolderId, "One Chapter Book", "/audiobooks/one-chapter-book");

            _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
                .Returns(new List<BaseItem> { chapter });

            // The translated record shape (NOT a raw 4s index): book key, index 6.
            tracker.RecordSegment(bookFolderId.ToString("N"), 6);
            var userData = new UserItemData
            {
                Key = "test",
                PlaybackPositionTicks = TimeSpan.FromSeconds(20).Ticks,
                Played = false
            };

            _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
                .Returns(userData);

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            var videoDirective = Assert.IsType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
                Assert.Single(response.Response.Directives));
            Assert.Empty(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Contains(
                $"alexaskill/api/video-audio/audiobook/{bookFolderId}/stream.m3u8?start={TimeSpan.FromSeconds(50).Ticks}&token=",
                videoDirective.VideoItem!.Source,
                StringComparison.Ordinal);
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-563: cold tracker (fresh restart) keeps the sliced launch; the slice falls back
    /// to the server-side progress ticks, the same fallback PlayBook applies.
    /// </summary>
    [Fact]
    public async Task ServerProgressFallback_AudioBook_NativeControlsOn_ColdTracker_FlatChapterResume()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var context = CreateContextNoAudioPlayer();

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            });

            var session = CreateEmptySession();

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Chapter 7",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter7.mp3"
            };

            _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
                .Returns(new List<BaseItem> { chapter });

            var userData = new UserItemData
            {
                Key = "test",
                PlaybackPositionTicks = TimeSpan.FromMinutes(5).Ticks,
                Played = false
            };

            _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
                .Returns(userData);

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            // JF-567 review major: server progress is CHAPTER-relative and must never
            // slice the whole-book concat timeline; with a cold tracker the book
            // flat-resumes at the chapter offset (no VideoApp directive).
            var audioDirective = Assert.IsType<global::Alexa.NET.Response.Directive.AudioPlayerPlayDirective>(
                Assert.Single(response.Response.Directives!));
            Assert.Equal(
                (int)TimeSpan.FromMinutes(5).TotalMilliseconds,
                audioDirective.AudioItem.Stream.OffsetInMilliseconds);
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-563 flag-off pin: the AudioBook type alone must not flip the path; the flat
    /// AudioPlayer stream with the progress offset is unchanged.
    /// </summary>
    [Fact]
    public async Task ServerProgressFallback_AudioBook_NativeControlsOff_KeepsFlatAudioStream()
    {
        var handler = CreateHandler();
        var request = CreateResumeRequest();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = false
        });

        var session = CreateEmptySession();

        var chapter = new AudioBook
        {
            Name = "Chapter 7",
            Id = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            Path = "/audiobooks/book/chapter7.mp3"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { chapter });

        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = TimeSpan.FromMinutes(5).Ticks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);

        var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Equal((int)TimeSpan.FromMinutes(5).TotalMilliseconds, audioDirective.AudioItem.Stream.OffsetInMilliseconds);
        Assert.Contains($"/Audio/{chapter.Id}/stream?static=true", audioDirective.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    /// <summary>
    /// JF-563: the TAIL path (item resolved from the session, the shape a VideoApp book
    /// launch leaves behind because it never sets the AudioPlayer token) must ride the
    /// same sliced playlist, not flat-launch the chapter and lose the seek bar.
    /// </summary>
    [Fact]
    public async Task SessionHeldBook_NativeControlsOn_ResumesViaSlicedHlsPlaylist()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        var tracker = TestHelpers.CreatePositionTracker("resume-ab-tail");
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var context = CreateContextNoAudioPlayer();

            var user = TestHelpers.CreateTestUser();
            var pluginUser = new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            };
            _fx.Config.AddUser(pluginUser);

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Chapter 3",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter3.mp3"
            };

            // JF-794: the builders' verified climb resolves the ParentId to the book
            // FOLDER (the chapter file sits directly inside it).
            _fx.SetupBookFolder(bookFolderId, "The Book", "/audiobooks/book");

            var session = CreateEmptySession();
            session.FullNowPlayingItem = chapter;

            tracker.RecordSegment(bookFolderId.ToString(), 61); // conservative position: 60 * 10s = 10 min

            // JF-861 twin rows: the SAME tracker-warm resume under the flag OFF
            // (no position announce) and ON (the announce fires) - the ON row
            // keeps this pin two-sided, so a silent break of the announce
            // machinery cannot masquerade as flag honoring.
            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            var videoDirective = Assert.IsType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
                Assert.Single(response.Response.Directives));
            Assert.Empty(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Contains(
                $"alexaskill/api/video-audio/audiobook/{bookFolderId}/stream.m3u8?start={TimeSpan.FromMinutes(10).Ticks}&token=",
                videoDirective.VideoItem!.Source,
                StringComparison.Ordinal);

            // JF-501: the announce rides the progressive vehicle; the final launch
            // response carries the directive ONLY.
            Assert.Null(response.Response.OutputSpeech);
            Assert.False(handler.Progressive.Contains("Chapter 3"), $"expected no position announce with the flag off, got: {handler.Progressive.AllText}");

            // Flag ON row: same resume, the position announce now rides the
            // progressive vehicle (AddUser stores the instance, so the flag
            // flip on the stored record is what the handler's config lookup reads).
            pluginUser.AnnouncePositionOnResume = true;
            var onHandler = CreateHandler();
            var onSession = CreateEmptySession();
            onSession.FullNowPlayingItem = chapter;
            var onResponse = await onHandler.HandleAsync(
                CreateResumeRequest(), CreateContextNoAudioPlayer(), user, onSession, CancellationToken.None);

            Assert.NotNull(onResponse);
            Assert.Null(onResponse.Response.OutputSpeech);
            Assert.True(onHandler.Progressive.Contains("Chapter 3"), $"expected the position announce with the flag on, got: {onHandler.Progressive.AllText}");
        }
        finally
        {
            // Config flag only (not resource teardown): the tracker teardown lives
            // in the swap scope above (JF-633).
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-563 fresh tail shape: a session-held book with NO position anywhere (cold
    /// tracker, no session progress) launches fresh through the VideoApp HLS entry with
    /// no start slice instead of flat-launching.
    /// </summary>
    [Fact]
    public async Task SessionHeldBook_NativeControlsOn_NoPosition_LaunchesFreshWithoutSlice()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var context = CreateContextNoAudioPlayer();

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            });

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Chapter 3",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter3.mp3"
            };

            // JF-794: the builders' verified climb resolves the ParentId to the book
            // FOLDER (the chapter file sits directly inside it).
            _fx.SetupBookFolder(bookFolderId, "The Book", "/audiobooks/book");

            var session = CreateEmptySession();
            session.FullNowPlayingItem = chapter;

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            var videoDirective = Assert.IsType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
                Assert.Single(response.Response.Directives));
            Assert.Contains(
                $"alexaskill/api/video-audio/audiobook/{bookFolderId}/stream.m3u8?token=",
                videoDirective.VideoItem!.Source,
                StringComparison.Ordinal);
            Assert.DoesNotContain("start=", videoDirective.VideoItem!.Source, StringComparison.Ordinal);
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-563: a DISPLACED AudioPlayer token (a different item actually playing) stays
    /// authoritative; the session-held book must not hijack that resume.
    /// </summary>
    [Fact]
    public async Task SessionHeldBook_NativeControlsOn_DisplacedToken_KeepsTokenItemFlat()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        var tracker = TestHelpers.CreatePositionTracker("resume-ab-displaced");
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var songId = Guid.NewGuid();
            var context = new Context
            {
                System = new global::Alexa.NET.Request.AlexaSystem
                {
                    Device = new global::Alexa.NET.Request.Device { DeviceID = "test-device" },
                    User = new global::Alexa.NET.Request.User { AccessToken = Guid.NewGuid().ToString() },
                    ApiAccessToken = "test-token",
                    ApiEndpoint = "https://api.amazonalexa.com"
                },
                AudioPlayer = new PlaybackState
                {
                    PlayerActivity = "IDLE",
                    Token = songId.ToString(),
                    OffsetInMilliseconds = 90_000
                }
            };

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            });

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Chapter 3",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter3.mp3"
            };

            var session = CreateEmptySession();
            session.FullNowPlayingItem = chapter;

            tracker.RecordSegment(bookFolderId.ToString(), 61);

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            // The token's item keeps the flat AudioPlayer path; no VideoApp directive.
            var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Contains($"/Audio/{songId}/stream?static=true", audioDirective.AudioItem.Stream.Url, StringComparison.Ordinal);
            Assert.DoesNotContain("audiobook/", audioDirective.AudioItem.Stream.Url, StringComparison.Ordinal);

            // JF-758: the token's item is not in the mocked library, so the launch
            // degrades to the null-item contract; the STALE session chapter's name
            // must not ride the token item's stream (pre-belt it did, the JF-750
            // wrong-item class this shape was shipping).
            Assert.Equal(string.Empty, audioDirective.AudioItem.Metadata?.Title);
        }
        finally
        {
            // Config flag only (not resource teardown): the tracker teardown lives
            // in the swap scope above (JF-633).
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-758 resolved arm, the twin of the displaced test above: when the displaced
    /// token's item IS resolvable in the library, the launch metadata must name the
    /// TOKEN item (the item that actually plays), not the session-held chapter. The
    /// degrade twin above pins only the unresolvable shape; without this pin a
    /// regression that nulls the resolved item would pass it (empty title either way).
    /// </summary>
    [Fact]
    public async Task SessionHeldBook_DisplacedTokenItemResolvable_MetadataNamesTokenItem()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var songId = Guid.NewGuid();
            var tokenSong = new global::MediaBrowser.Controller.Entities.Audio.Audio
            {
                Name = "Token Song",
                Id = songId
            };
            _fx.LibraryManager.Setup(l => l.GetItemById(songId)).Returns(tokenSong);

            var context = new Context
            {
                System = new global::Alexa.NET.Request.AlexaSystem
                {
                    Device = new global::Alexa.NET.Request.Device { DeviceID = "test-device" },
                    User = new global::Alexa.NET.Request.User { AccessToken = Guid.NewGuid().ToString() },
                    ApiAccessToken = "test-token",
                    ApiEndpoint = "https://api.amazonalexa.com"
                },
                AudioPlayer = new PlaybackState
                {
                    PlayerActivity = "IDLE",
                    Token = songId.ToString(),
                    OffsetInMilliseconds = 90_000
                }
            };

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            });

            var chapter = new AudioBook
            {
                Name = "Chapter 3",
                Id = Guid.NewGuid(),
                ParentId = Guid.NewGuid(),
                Path = "/audiobooks/book/chapter3.mp3"
            };

            var session = CreateEmptySession();
            session.FullNowPlayingItem = chapter;

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            // The token item keeps the flat AudioPlayer path, and its OWN name rides
            // the metadata (the resolved arm of the JF-758 pairing fix).
            var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Contains($"/Audio/{songId}/stream?static=true", audioDirective.AudioItem.Stream.Url, StringComparison.Ordinal);
            Assert.Equal("Token Song", audioDirective.AudioItem.Metadata?.Title);
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-758 offset arm (the gate-marker round): the displaced-token tail with a
    /// session-sourced offset (fallback 2, device offset absent). The PlayState row
    /// counts whatever the session last progress-reported, and with a displaced
    /// token that is most plausibly the TOKEN item itself, so the tail must
    /// re-derive the offset from the token item's OWN sources (its UserData here:
    /// 90s) rather than zero it (a position-correct resume would restart at 0:00)
    /// or keep it (a stale foreign row would seek another item's position).
    /// </summary>
    [Fact]
    public async Task SessionHeldBook_DisplacedToken_SessionOffset_ReDerivesFromTokenItemsOwnPosition()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var songId = Guid.NewGuid();
            var tokenSong = new global::MediaBrowser.Controller.Entities.Audio.Audio
            {
                Name = "Token Song",
                Id = songId
            };
            _fx.LibraryManager.Setup(l => l.GetItemById(songId)).Returns(tokenSong);
            _fx.UserDataManager.Setup(x => x.GetUserData(
                    It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), It.IsAny<BaseItem>()))
                .Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => item == tokenSong
                    ? new UserItemData { Key = "displaced-token", PlaybackPositionTicks = 900_000_000 }
                    : null);

            // Device offset absent: fallback 1 skips and the offset is session-sourced.
            var context = new Context
            {
                System = new global::Alexa.NET.Request.AlexaSystem
                {
                    Device = new global::Alexa.NET.Request.Device { DeviceID = "test-device" },
                    User = new global::Alexa.NET.Request.User { AccessToken = Guid.NewGuid().ToString() },
                    ApiAccessToken = "test-token",
                    ApiEndpoint = "https://api.amazonalexa.com"
                },
                AudioPlayer = new PlaybackState
                {
                    PlayerActivity = "IDLE",
                    Token = songId.ToString(),
                    OffsetInMilliseconds = 0
                }
            };

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            });

            var chapter = new AudioBook
            {
                Name = "Chapter 3",
                Id = Guid.NewGuid(),
                ParentId = Guid.NewGuid(),
                Path = "/audiobooks/book/chapter3.mp3"
            };

            var session = CreateEmptySession();
            session.FullNowPlayingItem = chapter;
            // The displaced session row: 3 minutes belonging to the session
            // pointer's world, not the token item's.
            session.PlayState = new MediaBrowser.Model.Session.PlayerStateInfo { PositionTicks = 180_000_000 };

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Contains($"/Audio/{songId}/stream?static=true", audioDirective.AudioItem.Stream.Url, StringComparison.Ordinal);
            // THE JF-758 offset assertion: the launch carries the TOKEN item's own
            // 90-second position (90_000ms), neither the foreign session row's
            // 3 minutes nor a zeroed restart.
            Assert.Equal(90_000, audioDirective.AudioItem.Stream.OffsetInMilliseconds);
            Assert.Equal("Token Song", audioDirective.AudioItem.Metadata?.Title);
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-563 review (reshaped by the JF-794 code-review F2 clamp doctrine, then
    /// INVERTED by the gate-marker blocker 1): on a screenless device the book
    /// resume degrades to the flat AudioPlayer path, and a book-absolute tracker
    /// position beyond the position-holding chapter's runtime cannot be expressed
    /// on the chapter-flat stream, so the chapter restarts from 0 - but the mark
    /// is a VALID whole-book position (the user is 3h into an 8h book; the mark
    /// lives under the VERIFIED folder key) and MUST SURVIVE: the next resume on
    /// the Show (where the concat can express it) keeps working. Clearing it here
    /// was data loss.
    /// </summary>
    [Fact]
    public async Task SessionHeldBook_NativeControlsOn_ScreenlessDevice_BeyondChapterRuntime_RestartsChapterButPreservesBookMark()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        var tracker = TestHelpers.CreatePositionTracker("resume-ab-screenless");
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var context = TestHelpers.CreateScreenlessContext();

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = false
            });

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Chapter 3",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter3.mp3",
                RunTimeTicks = TimeSpan.FromMinutes(5).Ticks
            };

            _fx.SetupBookFolder(bookFolderId, "The Book", "/audiobooks/book");

            var session = CreateEmptySession();
            session.FullNowPlayingItem = chapter;

            // Tracker says 10 min on the BOOK timeline; the position-holding chapter
            // is only 5 min long. The chapter-flat stream cannot express the 10 min
            // (the JF-565 clamp restarts the chapter at 0), but the book-absolute
            // mark itself is valid and must survive for the capable-device resume.
            tracker.RecordSegment(bookFolderId.ToString(), 61);

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Empty(response.Response.Directives.OfType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>());
            Assert.Equal(0, audioDirective.AudioItem.Stream.OffsetInMilliseconds);
            Assert.Contains($"/Audio/{chapter.Id}/stream?static=true", audioDirective.AudioItem.Stream.Url, StringComparison.Ordinal);

            // GATE-MARKER BLOCKER 1: the whole-book mark SURVIVES the screenless
            // flat resume (it is valid book-absolute data under the verified folder
            // key; the Show resume keeps reading it).
            Assert.Equal(TimeSpan.FromMinutes(10).Ticks, tracker.GetPositionTicks(bookFolderId.ToString()));
        }
        finally
        {
            // Config flag only (not resource teardown): the tracker teardown lives
            // in the swap scope above (JF-633).
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-860 read-side policy pin (the orphaned-mark announce divergence the
    /// pre-deploy triage filed): the native-controls book resume SPEAKS the
    /// tracker position (NowPlayingWithPosition), so its read runs through the
    /// identity gate. The ORPHANED row: a mark recorded under the book's
    /// PREVIOUS membership (15 chapters/45 minutes; the current enumeration is
    /// 12/36 minutes) reads as ABSENT - no start= slice minted from it and no
    /// position announce, the honest fresh launch answers (pre-JF-860 both
    /// rows minted the raw max: the announce said a position the serve's gate
    /// then dropped, "Position: 4h" over a 0:00 restart). The LIVE control
    /// row: a mark on the current timeline still announces and slices at its
    /// own position, byte-identical to the pre-JF-860 shape. JF-861: the announce
    /// now also honors AnnouncePositionOnResume, so this pin runs the flag ON
    /// (see the user seed below) and the rows' announce split stays purely the
    /// identity gate's verdict.
    /// </summary>
    [Fact]
    public async Task SessionHeldBook_NativeControlsOn_OrphanedForeignTimelineMark_NotSlicedNotAnnounced()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        long threeMinutes = TimeSpan.FromMinutes(3).Ticks;
        var tracker = TestHelpers.CreatePositionTracker("jf860-announce-gate");
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                // JF-861: the book arm's announce honors AnnouncePositionOnResume, so
                // this pin runs the flag ON - the live row's announce then proves the
                // identity gate honored the current-timeline mark, and the orphaned
                // row's silence proves the gate dropped the foreign mark (a flag-off
                // run would silence BOTH rows and blind the pin).
                AnnouncePositionOnResume = true
            });

            // Two verified book folders whose CURRENT membership enumerates 12
            // chapters of 3 minutes each (the timeline identity 12/36 minutes
            // the read-side gate resolves; the mock answers both folders'
            // chapters queries with the same row set).
            Guid orphanedFolderId = Guid.NewGuid();
            Guid liveFolderId = Guid.NewGuid();
            var chapterByFolder = new Dictionary<Guid, AudioBook>();
            foreach ((Guid folderId, string label) in new[] { (orphanedFolderId, "Orphaned"), (liveFolderId, "Live") })
            {
                var chapter = new AudioBook
                {
                    Name = $"{label} Book Chapter 3",
                    Id = Guid.NewGuid(),
                    ParentId = folderId,
                    Path = $"/audiobooks/{label.ToLowerInvariant()}-book/chapter3.mp3",
                    RunTimeTicks = TimeSpan.FromMinutes(30).Ticks
                };
                chapterByFolder[folderId] = chapter;
                _fx.SetupBookFolder(folderId, $"{label} Book", $"/audiobooks/{label.ToLowerInvariant()}-book");
                _fx.LibraryManager.Setup(m => m.GetItemById(chapter.Id)).Returns(chapter);
            }

            var chapters = new List<BaseItem>();
            for (int i = 1; i <= 12; i++)
            {
                chapters.Add(new AudioBook { Name = $"Chapter {i}", Id = Guid.NewGuid(), RunTimeTicks = threeMinutes });
            }

            _fx.LibraryManager
                .Setup(m => m.GetItemList(It.IsAny<MediaBrowser.Controller.Entities.InternalItemsQuery>()))
                .Returns(chapters);

            // Mark 121 (reads back 20 minutes) on both books: one under the
            // PREVIOUS membership (orphaned), one under the current (live).
            tracker.RecordSegment(orphanedFolderId.ToString(), 121, new TimelineIdentity(15, 15 * threeMinutes));
            tracker.RecordSegment(liveFolderId.ToString(), 121, new TimelineIdentity(12, 12 * threeMinutes));

            async Task<(SkillResponse Response, RecordingResumeHandler Handler)> ResumeAsync(AudioBook chapter)
            {
                var handler = CreateHandler();
                var session = CreateEmptySession();
                session.FullNowPlayingItem = chapter;
                SkillResponse response = await handler.HandleAsync(
                    CreateResumeRequest(), TestHelpers.CreateContextWithVideoApp(), user, session, CancellationToken.None);
                return (response, handler);
            }

            // ORPHANED row: the foreign-timeline mark reads as absent - no
            // start= slice, no position announce, the fresh launch answers.
            (SkillResponse orphaned, RecordingResumeHandler orphanedHandler) = await ResumeAsync(chapterByFolder[orphanedFolderId]);
            VideoAppLaunchDirective orphanedLaunch = Assert.Single(orphaned.Response.Directives.OfType<VideoAppLaunchDirective>());
            Assert.DoesNotContain("start=", orphanedLaunch.VideoItem.Source, StringComparison.Ordinal);
            Assert.False(orphanedHandler.Progressive.Contains("Position:"), $"expected no position announce, got: {orphanedHandler.Progressive.AllText}");

            // LIVE control row: the current timeline's mark announces at its own
            // position and mints the matching slice.
            (SkillResponse live, RecordingResumeHandler liveHandler) = await ResumeAsync(chapterByFolder[liveFolderId]);
            VideoAppLaunchDirective liveLaunch = Assert.Single(live.Response.Directives.OfType<VideoAppLaunchDirective>());
            Assert.Contains($"start={TimeSpan.FromMinutes(20).Ticks}", liveLaunch.VideoItem.Source, StringComparison.Ordinal);
            Assert.True(liveHandler.Progressive.Contains("Position: 20m 0s"), $"expected the position announce, got: {liveHandler.Progressive.AllText}");
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    // ---- JF-988: the hardware Play tap on a VideoApp medium answers the compliant empty ----
    // The JF-983 wire gate proved a PlaybackController response may carry ONLY
    // AudioPlayer directives, so the tap cannot resume a screen-medium item (a book
    // under NativeControlsForBooks, a movie). TapVideoAppMediumNoOp answers the same
    // compliant Empty the already-PLAYING arm uses BEFORE the gate sees the response,
    // so no VideoApp.Launch is delivered and the gate's leg-bug Warning stays silent.
    // The tap on a paused AUDIO item resumes normally (pinned by the AudioPlayer
    // directives in the resume tests above, which run through the same HandleAsync).

    private static void AssertCompliantTapEmpty(SkillResponse response)
    {
        Assert.NotNull(response);
        // ResponseBuilder.Empty() carries an EMPTY directive list (not null) in this
        // Alexa.NET version; the contract is no directives of any kind, which is
        // byte-equal to the already-PLAYING arm's Empty() shape.
        Assert.True(response.Response.Directives == null || response.Response.Directives.Count == 0, $"expected no directives, got: {response.Response.Directives?.Count}");
        Assert.Empty(response.Response.Directives.OfType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>());
        Assert.Empty(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Null(response.Response.OutputSpeech);
        Assert.Null(response.Response.Card);
        Assert.Null(response.Response.Reprompt);
        Assert.True(response.Response.ShouldEndSession == true, "the compliant tap Empty ends the session");
    }

    /// <summary>
    /// The play tap on a PAUSED audiobook (NativeControlsForBooks on, warm tracker,
    /// the exact fixture that voice-resumes through the sliced VideoApp HLS playlist)
    /// answers the compliant Empty: no directives, no speech, session ended, and
    /// above all NO VideoApp.Launch built for the wire.
    /// </summary>
    [Fact]
    public async Task TapPlay_PausedBook_NativeControlsOn_AnswersCompliantEmpty()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        var tracker = TestHelpers.CreatePositionTracker("tap-jf988-book");
        var ledger = TestHelpers.CreateDeviceQueueManager("tap-jf988-book-ledger");
        using var pluginQueueSwap = TestHelpers.SwapPluginQueueManager(ledger);
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var handler = CreateHandler();
            var request = TestHelpers.CreatePlayCommand();
            var context = CreateContextNoAudioPlayer();

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = true
            });

            var session = CreateEmptySession();

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Chapter 7",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter7.mp3"
            };
            _fx.SetupBookFolder(bookFolderId, "The Book", "/audiobooks/book");
            _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
                .Returns(new List<BaseItem> { chapter });
            tracker.RecordSegment(bookFolderId.ToString(), 31);
            _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
                .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = TimeSpan.FromMinutes(2).Ticks, Played = false });

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            AssertCompliantTapEmpty(response);
            Assert.Empty(response.Response.Directives.OfType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>());
            Assert.Empty(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            // The tap arm must not fire the announce (the JF-501 progressive vehicle
            // never carries a tap's speech; the empty answer says nothing either).
            Assert.False(handler.Progressive.Contains("Chapter 7"), $"the tap must not speak: {handler.Progressive.AllText}");
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// The play tap on a PAUSED movie (fallback 4's VideoApp movie launch, the exact
    /// fixture that voice-resumes through VideoApp.Launch) answers the compliant
    /// Empty for the same platform reason.
    /// </summary>
    [Fact]
    public async Task TapPlay_PausedMovie_AnswersCompliantEmpty()
    {
        var handler = CreateHandler();
        var request = TestHelpers.CreatePlayCommand();
        var context = CreateContextNoAudioPlayer();

        var user = TestHelpers.CreateTestUser();
        _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = user.Id,
            AnnouncePositionOnResume = true
        });

        var session = CreateEmptySession();

        var movie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Name = "Test Movie",
            Id = Guid.NewGuid(),
            Path = "/movies/test.mkv"
        };
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = TimeSpan.FromMinutes(30).Ticks, Played = false });

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        AssertCompliantTapEmpty(response);
        Assert.Empty(response.Response.Directives.OfType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>());
        Assert.False(handler.Progressive.Contains("Test Movie"), $"the tap must not speak: {handler.Progressive.AllText}");
    }

    /// <summary>
    /// Contrast pin: the VOICE resume of the same paused book keeps its exact
    /// pre-JF-988 shape (the sliced VideoApp.Launch with the announce speech riding
    /// the final response). TapVideoAppMediumNoOp is a no-op for every non-tap
    /// request, so the voice paths are byte-identical.
    /// </summary>
    [Fact]
    public async Task VoiceResume_PausedBook_NativeControlsOn_KeepsVideoAppLaunchAndSpeech()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        var tracker = TestHelpers.CreatePositionTracker("tap-jf988-voice-contrast");
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var handler = CreateHandler();
            var request = CreateResumeRequest();
            var context = CreateContextNoAudioPlayer();

            var user = TestHelpers.CreateTestUser();
            _fx.Config.AddUser(new Jellyfin.Plugin.AlexaSkill.Entities.User
            {
                Id = user.Id,
                AnnouncePositionOnResume = true
            });

            var session = CreateEmptySession();

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Chapter 7",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter7.mp3"
            };
            _fx.SetupBookFolder(bookFolderId, "The Book", "/audiobooks/book");
            _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
                .Returns(new List<BaseItem> { chapter });
            tracker.RecordSegment(bookFolderId.ToString(), 31);
            _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
                .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = TimeSpan.FromMinutes(2).Ticks, Played = false });

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            var videoDirective = Assert.IsType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
                Assert.Single(response.Response.Directives));
            Assert.Contains(
                $"alexaskill/api/video-audio/audiobook/{bookFolderId}/stream.m3u8?start={TimeSpan.FromMinutes(5).Ticks}&token=",
                videoDirective.VideoItem!.Source,
                StringComparison.Ordinal);
            // The position announce rides the JF-501 progressive vehicle (a successful
            // progressive send CLEARS the final response's OutputSpeech): the voice
            // shape is the VideoApp.Launch plus the spoken announce, exactly the
            // pre-JF-988 voice behavior the arm must not touch.
            Assert.True(handler.Progressive.Contains("Chapter 7"), $"expected the position announce, got: {handler.Progressive.AllText}");
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }
}
