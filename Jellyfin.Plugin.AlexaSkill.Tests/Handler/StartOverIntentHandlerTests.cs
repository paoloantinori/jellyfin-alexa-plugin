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
using Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Entities;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// Tests for StartOverIntentHandler: restarts currently playing or last-played item from the beginning.
/// </summary>
[Collection("Plugin")]
public class StartOverIntentHandlerTests : PluginTestBase, IDisposable
{
    private readonly HandlerTestFixture _fx = new HandlerTestFixture("http://localhost:8096", configure: c => c.StreamProxyEnabled = false);
    private readonly JellyfinUser _jellyfinUser;
    private readonly Guid _sessionUserId;
    private readonly Mock<global::Jellyfin.Plugin.AlexaSkill.Alexa.Util.ILiveTvStreamResolver> _resolverMock;

    public StartOverIntentHandlerTests()
    {
        _jellyfinUser = TestHelpers.CreateJellyfinUser();
        _sessionUserId = Guid.NewGuid();
        // By default the resolver returns a direct-remote stream so channel-restart
        // tests reach the VideoApp.Launch path; individual tests override this.
        _resolverMock = new Mock<global::Jellyfin.Plugin.AlexaSkill.Alexa.Util.ILiveTvStreamResolver>();
        _resolverMock
            .Setup(r => r.ResolveAsync(It.IsAny<BaseItem>(), It.IsAny<Entities.User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new global::Jellyfin.Plugin.AlexaSkill.Alexa.Util.LiveTvStream("https://remote.example/playlist.m3u8"));

        TestHelpers.EnsurePluginInstance(
            _fx.Config,
            _fx.LoggerFactory,
            c => { },
            "startover-tests");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    private sealed class RecordingStartOverHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        global::Jellyfin.Plugin.AlexaSkill.Alexa.Util.ILiveTvStreamResolver streamResolver,
        ILoggerFactory loggerFactory,
        Jellyfin.Plugin.AlexaSkill.Alexa.Playback.DeviceQueueManager? queueManager = null)
        : StartOverIntentHandler(sessionManager, config, libraryManager, userManager, userDataManager, streamResolver, loggerFactory, queueManager)
    {
        public ProgressiveSpeechCapture Progressive { get; } = new();

        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Progressive.Record(context, request, message);
    }

    private RecordingStartOverHandler CreateHandler(Jellyfin.Plugin.AlexaSkill.Alexa.Playback.DeviceQueueManager? queueManager = null)
    {
        return new RecordingStartOverHandler(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object,
            _resolverMock.Object,
            _fx.LoggerFactory,
            queueManager);
    }

    private static IntentRequest CreateStartOverRequest()
    {
        return new IntentRequest
        {
            Type = "IntentRequest",
            Locale = "en-US",
            Intent = new global::Alexa.NET.Request.Intent { Name = "AMAZON.StartOverIntent" }
        };
    }

    private SessionInfo CreateSessionWithNowPlaying(BaseItem item)
    {
        var session = TestHelpers.CreateTestSession(_fx.SessionManager.Object, _fx.LoggerFactory);
        session.UserId = _sessionUserId;
        session.FullNowPlayingItem = item;
        _fx.UserManager.Setup(x => x.GetUserById(_sessionUserId)).Returns(_jellyfinUser);
        return session;
    }

    private SessionInfo CreateEmptySession()
    {
        var session = TestHelpers.CreateTestSession(_fx.SessionManager.Object, _fx.LoggerFactory);
        session.UserId = _sessionUserId;
        _fx.UserManager.Setup(x => x.GetUserById(_sessionUserId)).Returns(_jellyfinUser);
        return session;
    }

    [Fact]
    public void CanHandle_StartOverIntent_ReturnsTrue()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();

        Assert.True(handler.CanHandle(request));
    }

    [Fact]
    public void CanHandle_OtherIntent_ReturnsFalse()
    {
        var handler = CreateHandler();
        var request = new IntentRequest
        {
            Type = "IntentRequest",
            Locale = "en-US",
            Intent = new global::Alexa.NET.Request.Intent { Name = "AMAZON.ResumeIntent" }
        };

        Assert.False(handler.CanHandle(request));
    }

    [Fact]
    public async Task HandleAsync_CurrentlyPlaying_RestartsFromBeginning()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        var audioItem = new Audio
        {
            Name = "Test Song",
            Id = Guid.NewGuid(),
            Path = "/music/test.mp3"
        };

        var session = CreateSessionWithNowPlaying(audioItem);

        // Set up existing progress
        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = TimeSpan.FromMinutes(2).Ticks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, audioItem))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response);

        // Should return AudioPlayer directive with offset 0 (restart from beginning)
        var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Equal(0, audioDirective.AudioItem.Stream.OffsetInMilliseconds);
        Assert.Equal(PlayBehavior.ReplaceAll, audioDirective.PlayBehavior);

        // Should have cleared the progress by saving with position = 0
        _fx.UserDataManager.Verify(
            x => x.SaveUserData(
                _jellyfinUser,
                audioItem,
                It.Is<UserItemData>(d => d.PlaybackPositionTicks == 0),
                UserDataSaveReason.PlaybackProgress,
                CancellationToken.None),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_CurrentlyPlayingMovie_RestartsWithVideoApp()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        var movie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Name = "Test Movie",
            Id = Guid.NewGuid(),
            Path = "/movies/test.mkv"
        };

        var session = CreateSessionWithNowPlaying(movie);

        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = TimeSpan.FromMinutes(45).Ticks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, movie))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);

        Assert.NotNull(response.Response.Directives);
        Assert.Single(response.Response.Directives);

        // JF-501: the restart announce rides the progressive-response vehicle; the final
        // launch response carries the directive ONLY.
        Assert.Null(response.Response.OutputSpeech);
        Assert.True(handler.Progressive.Contains("Starting"), "progressive announce must mention restarting");
        Assert.True(handler.Progressive.Contains("Test Movie"), "progressive announce must speak the title");

        // Should have cleared progress
        _fx.UserDataManager.Verify(
            x => x.SaveUserData(
                _jellyfinUser,
                movie,
                It.Is<UserItemData>(d => d.PlaybackPositionTicks == 0),
                UserDataSaveReason.PlaybackProgress,
                CancellationToken.None),
            Times.Once);
    }

    /// <summary>
    /// JF-586: restarting an EPISODE on a SCREENLESS device (an Echo Dot) degrades to
    /// the AudioPlayer audio-only launch instead of the screen-required refusal; the
    /// restart cleared the progress, so the degrade plays from the beginning.
    /// </summary>
    [Fact]
    public async Task HandleAsync_CurrentlyPlayingEpisode_ScreenlessDevice_DegradesToAudioPlayer()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = TestHelpers.CreateScreenlessContext();
        var user = TestHelpers.CreateTestUser();

        var episodeId = Guid.NewGuid();
        var episode = new MediaBrowser.Controller.Entities.TV.Episode
        {
            Name = "The Convention",
            Id = episodeId,
            Path = "/tv/the-office/s03e02.mkv"
        };

        var session = CreateSessionWithNowPlaying(episode);

        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = TimeSpan.FromMinutes(45).Ticks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, episode))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        var directive = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Contains($"/Audio/{episodeId}/stream?static=true&api_key=", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Equal(0, directive.AudioItem.Stream.OffsetInMilliseconds);
        Assert.True(response.Response.ShouldEndSession, "JF-299: the AudioPlayer play ends the session");
        Assert.Contains("The Convention", TestHelpers.GetSpeechText(response), StringComparison.Ordinal);
        Assert.DoesNotContain("requires a device with a screen", TestHelpers.GetSpeechText(response), StringComparison.Ordinal);
    }

    /// <summary>
    /// JF-501 plain-text arm: RestartingContent is a PlainTextOutputSpeech announce, so the
    /// progressive vehicle must <c>&lt;speak&gt;</c>-wrap it AND XML-escape the title (only
    /// the SSML arm had an escaping assert). Alexa rejects a malformed progressive payload
    /// outright, so escaping is load-bearing.
    /// </summary>
    [Fact]
    public async Task HandleAsync_CurrentlyPlayingMovie_PlainTextAnnounce_SpeakWrappedAndXmlEscaped()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        var movie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Name = "Rock & Roll <Live>",
            Id = Guid.NewGuid(),
            Path = "/movies/test.mkv"
        };

        var session = CreateSessionWithNowPlaying(movie);

        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = TimeSpan.FromMinutes(45).Ticks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, movie))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        // JF-501: the restart announce rides the progressive-response vehicle; the final
        // launch response carries the directive ONLY.
        Assert.Null(response.Response.OutputSpeech);
        Assert.True(
            handler.Progressive.Contains("<speak>Starting Rock &amp; Roll &lt;Live&gt; from the beginning.</speak>"),
            "the plain-text announce must be speak-wrapped and XML-escaped; captured: " + handler.Progressive.AllText);
    }

    [Fact]
    public async Task HandleAsync_NothingPlaying_WithServerProgress_RestartsFromBeginning()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        // Empty session (FullNowPlayingItem is null)
        var session = CreateEmptySession();

        // Server has an item with progress
        var audioItem = new Audio
        {
            Name = "Last Played Song",
            Id = Guid.NewGuid(),
            Path = "/music/last.mp3"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { audioItem });

        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = TimeSpan.FromMinutes(3).Ticks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);

        // Should play from beginning (offset 0)
        var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Equal(0, audioDirective.AudioItem.Stream.OffsetInMilliseconds);

        // Should have cleared progress before playing
        _fx.UserDataManager.Verify(
            x => x.SaveUserData(
                _jellyfinUser,
                It.IsAny<BaseItem>(),
                It.Is<UserItemData>(d => d.PlaybackPositionTicks == 0),
                UserDataSaveReason.PlaybackProgress,
                CancellationToken.None),
            Times.Once);
    }

    // ---- JF-986: the pause-shape item resolution (live round 2026-11-29: bare
    // "ricomincia" inside the open pause window restarted a STALE audiobook from an
    // earlier session instead of the song paused seconds earlier). ----

    /// <summary>
    /// JF-986 live regression: the pause's stop report clears
    /// session.FullNowPlayingItem (core SessionManager.RemoveNowPlayingItem), while
    /// the context's AudioPlayer token survives and names the just-paused song. The
    /// token must win over the server-wide "last item with progress" query, whose
    /// IsPlayed=false + position filters make a sub-MinResumeDuration paused song
    /// invisible (the stop report marks it Played) so a stale in-progress audiobook
    /// answered instead.
    /// </summary>
    [Fact]
    public async Task HandleAsync_PausedSongTokenInContext_RestartsThePausedSongNotTheStaleProgressItem()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();

        var pausedSong = new Audio
        {
            Name = "Not Too Late",
            Id = Guid.NewGuid(),
            Path = "/music/not-too-late.mp3"
        };
        var staleBook = new MediaBrowser.Controller.Entities.AudioBook
        {
            Name = "Una guerriera speciale",
            Id = Guid.NewGuid(),
            Path = "/audiobooks/guerriera.mp3"
        };

        var context = TestHelpers.CreateContextWithToken(pausedSong.Id.ToString(), playerActivity: "STOPPED");
        var user = TestHelpers.CreateTestUser();

        _fx.LibraryManager.Setup(x => x.GetItemById(pausedSong.Id)).Returns(pausedSong);

        // The pre-fix fallback pick: the server-wide progress query hands back the
        // stale audiobook (the exact live behavior this test pins against).
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { staleBook });

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, pausedSong))
            .Returns(new UserItemData
            {
                Key = "test",
                PlaybackPositionTicks = TimeSpan.FromSeconds(18).Ticks,
                Played = false
            });

        // The stale book's own progress: it must SURVIVE the restart (only the
        // restarted item's position clears; a leg mix-up zeroing the book's 23m37s
        // would silently destroy the user's place in it).
        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, staleBook))
            .Returns(new UserItemData
            {
                Key = "stale",
                PlaybackPositionTicks = TimeSpan.FromMinutes(23).Ticks + TimeSpan.FromSeconds(37).Ticks,
                Played = false
            });

        // The pause shape: FullNowPlayingItem cleared by the stop report.
        var session = CreateEmptySession();

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        var directive = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Contains($"/Audio/{pausedSong.Id}/stream?static=true", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(staleBook.Id.ToString(), directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Equal(0, directive.AudioItem.Stream.OffsetInMilliseconds);

        // The token leg resolved the item: the server-wide progress query must never
        // have run, the durable position clear targets the SONG, and the stale
        // book's position is never touched.
        _fx.LibraryManager.Verify(x => x.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
        _fx.UserDataManager.Verify(
            x => x.SaveUserData(
                _jellyfinUser,
                pausedSong,
                It.Is<UserItemData>(d => d.PlaybackPositionTicks == 0),
                UserDataSaveReason.PlaybackProgress,
                CancellationToken.None),
            Times.Once);
        _fx.UserDataManager.Verify(
            x => x.SaveUserData(
                _jellyfinUser,
                staleBook,
                It.IsAny<UserItemData>(),
                It.IsAny<UserDataSaveReason>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// JF-986 precedence pin (code-review finding 1): a PRESENT session
    /// now-playing item outranks a DISAGREEING AudioPlayer token. On the JF-918
    /// split-device household an intent's context token is the lagging echo of
    /// whatever the group is playing while the session item is the launch-written
    /// current one, so the token leg only fills the CLEARED-session pause shape.
    /// This is a contract pin (it also passes on the pre-JF-986 code): it exists
    /// so a future token-first simplification cannot silently regress the split
    /// household.
    /// </summary>
    [Fact]
    public async Task HandleAsync_SessionNowPlayingItem_OutranksADisagreeingAudioPlayerToken()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();

        var currentSong = new Audio
        {
            Name = "The Current Song",
            Id = Guid.NewGuid(),
            Path = "/music/current.mp3"
        };
        var laggingEchoSong = new Audio
        {
            Name = "The Lagging Echo",
            Id = Guid.NewGuid(),
            Path = "/music/lagging.mp3"
        };

        var context = TestHelpers.CreateContextWithToken(laggingEchoSong.Id.ToString(), playerActivity: "STOPPED");

        _fx.LibraryManager.Setup(x => x.GetItemById(laggingEchoSong.Id)).Returns(laggingEchoSong);
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, currentSong))
            .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = TimeSpan.FromMinutes(1).Ticks, Played = false });

        var user = TestHelpers.CreateTestUser();
        var session = CreateSessionWithNowPlaying(currentSong);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        var directive = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Contains($"/Audio/{currentSong.Id}/stream?static=true", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(laggingEchoSong.Id.ToString(), directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    // ---- JF-991: the token tier's displacement leg (a screen device's AudioPlayer
    // token persists across a later VideoApp launch, which never touches the token;
    // the fill-only tier restarted the STALE SONG instead of resolving the VideoApp
    // medium through the ladder). The guard mirrors
    // PlaybackLaunchBuilder.ResolveCurrentPlayingItem's displacement arm minimally:
    // ledger route in the VideoApp family AND id differing from the token declines
    // the fill. ----

    /// <summary>
    /// JF-991 displaced shape, ledger-resolved variant: song X played via AudioPlayer
    /// in the past (token X persists), then a movie launched via VideoApp
    /// (RecordLastPlayed names the VideoApp route with the movie id B). Bare
    /// "ricomincia" on an empty session must resolve B through the ladder (the
    /// server-wide progress query) and launch the MOVIE, never the stale song X.
    /// RED on the pre-JF-991 tree: the token tier filled X and shipped
    /// /Audio/{X}/stream.
    /// </summary>
    [Fact]
    public async Task HandleAsync_TokenDisplacedByVideoAppLaunch_LadderResolvesTheLedgerItemNotTheStaleSong()
    {
        var queueManager = TestHelpers.CreateDeviceQueueManager("jf991-displaced-movie");
        var handler = CreateHandler(queueManager);
        var request = CreateStartOverRequest();

        var staleSong = new Audio
        {
            Name = "Stale Song",
            Id = Guid.NewGuid(),
            Path = "/music/stale.mp3"
        };
        var ledgerMovie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Name = "Displacing Movie",
            Id = Guid.NewGuid(),
            Path = "/movies/displacing.mkv"
        };

        var context = TestHelpers.CreateContextWithToken(staleSong.Id.ToString(), playerActivity: "STOPPED");
        var user = TestHelpers.CreateTestUser();
        var session = CreateEmptySession();

        // The VideoApp displacement: the ledger names the movie on the VideoApp route.
        queueManager.RecordLastPlayed(
            "test-device", // CreateContextWithToken's default key
            ledgerMovie.Id.ToString(),
            Jellyfin.Plugin.AlexaSkill.Alexa.Playback.DeviceQueueManager.LaunchRoute.VideoApp);

        // The stale song must never even resolve: the guard declines before the fill.
        _fx.LibraryManager.Setup(x => x.GetItemById(staleSong.Id)).Returns(staleSong);
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { ledgerMovie });

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, ledgerMovie))
            .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = TimeSpan.FromMinutes(20).Ticks, Played = false });

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        var videoDirective = Assert.IsType<Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
            Assert.Single(response.Response.Directives!));
        Assert.Contains(ledgerMovie.Id.ToString(), videoDirective.VideoItem!.Source, StringComparison.Ordinal);
        Assert.DoesNotContain("/Audio/", ExtractDirectiveUrls(response), StringComparison.Ordinal);
        Assert.DoesNotContain(staleSong.Id.ToString(), ExtractDirectiveUrls(response), StringComparison.Ordinal);

        // The ladder resolved the movie: the server-wide progress query ran and the
        // movie's position cleared; the stale song's data is never touched.
        _fx.LibraryManager.Verify(x => x.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Once);
        _fx.UserDataManager.Verify(
            x => x.SaveUserData(
                _jellyfinUser,
                staleSong,
                It.IsAny<UserItemData>(),
                It.IsAny<UserDataSaveReason>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// JF-991 displaced shape, honest not-found variant: the ledger names an
    /// audiobook chapter (the VideoAppAudiobook route) whose id differs from the
    /// stale token, and the ladder finds nothing with progress. The response is the
    /// honest NoMediaToRestart Tell, never a restart of the stale song X.
    /// </summary>
    [Fact]
    public async Task HandleAsync_TokenDisplacedByBookLaunch_LadderAnswersHonestNotFoundNotTheStaleSong()
    {
        var queueManager = TestHelpers.CreateDeviceQueueManager("jf991-displaced-book");
        var handler = CreateHandler(queueManager);
        var request = CreateStartOverRequest();

        var staleSong = new Audio
        {
            Name = "Stale Song",
            Id = Guid.NewGuid(),
            Path = "/music/stale.mp3"
        };
        var ledgerChapter = new Audio
        {
            Name = "Book Chapter",
            Id = Guid.NewGuid(),
            Path = "/books/chapter01.mp3"
        };

        var context = TestHelpers.CreateContextWithToken(staleSong.Id.ToString(), playerActivity: "STOPPED");
        var user = TestHelpers.CreateTestUser();
        var session = CreateEmptySession();

        queueManager.RecordLastPlayed(
            "test-device",
            ledgerChapter.Id.ToString(),
            Jellyfin.Plugin.AlexaSkill.Alexa.Playback.DeviceQueueManager.LaunchRoute.VideoAppAudiobook);

        _fx.LibraryManager.Setup(x => x.GetItemById(staleSong.Id)).Returns(staleSong);
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response.Response.OutputSpeech);
        Assert.Contains("nothing to restart", TestHelpers.GetSpeechText(response), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(response.Response.Directives ?? new List<IDirective>());
    }

    /// <summary>
    /// JF-991 undisplaced pin: the ledger records the SAME item the token names on
    /// the plain Audio route (the ordinary music shape, and the live-validated
    /// JF-986 Flex shape's ledger state). The guard must NOT decline; the song
    /// restarts from 0 exactly as before.
    /// </summary>
    [Fact]
    public async Task HandleAsync_LedgerAudioRouteSameId_TokenStillFills()
    {
        var queueManager = TestHelpers.CreateDeviceQueueManager("jf991-undisplaced-sameid");
        var handler = CreateHandler(queueManager);
        var request = CreateStartOverRequest();

        var pausedSong = new Audio
        {
            Name = "Not Too Late",
            Id = Guid.NewGuid(),
            Path = "/music/not-too-late.mp3"
        };

        var context = TestHelpers.CreateContextWithToken(pausedSong.Id.ToString(), playerActivity: "STOPPED");
        var user = TestHelpers.CreateTestUser();
        var session = CreateEmptySession();

        queueManager.RecordLastPlayed(
            "test-device",
            pausedSong.Id.ToString(),
            Jellyfin.Plugin.AlexaSkill.Alexa.Playback.DeviceQueueManager.LaunchRoute.Audio);

        _fx.LibraryManager.Setup(x => x.GetItemById(pausedSong.Id)).Returns(pausedSong);
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, pausedSong))
            .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = TimeSpan.FromSeconds(18).Ticks, Played = false });

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        var directive = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Contains($"/Audio/{pausedSong.Id}/stream?static=true", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Equal(0, directive.AudioItem.Stream.OffsetInMilliseconds);

        // The token leg resolved the item, so the server-wide progress query never ran.
        _fx.LibraryManager.Verify(x => x.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
    }

    /// <summary>
    /// JF-991 test helper: every directive's serialized URL-bearing text, so the
    /// stale-song absence assertion covers the AudioPlayer and VideoApp shapes alike.
    /// </summary>
    private static string ExtractDirectiveUrls(SkillResponse response)
        => string.Join("\n", (response.Response.Directives ?? new List<IDirective>())
            .Select(d => d switch
            {
                AudioPlayerPlayDirective audio => audio.AudioItem.Stream.Url,
                Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective video => video.VideoItem?.Source,
                _ => null
            } ?? string.Empty));

    /// <summary>
    /// JF-986 fall-through gates (code-review finding 3): a token whose item does
    /// not resolve (deleted from the library) or resolves to a kind outside the
    /// kind ladder must NOT adopt the token; the server-wide progress fallback
    /// still answers.
    /// </summary>
    [Theory]
    [InlineData("deleted")]
    [InlineData("foreign-kind")]
    public async Task HandleAsync_TokenItemUnresolvableOrForeignKind_FallsBackToServerProgress(string shape)
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();

        Guid tokenId = Guid.NewGuid();
        BaseItem? tokenItem = shape == "deleted"
            ? null
            : new MediaBrowser.Controller.Entities.Audio.MusicAlbum
            {
                Name = "Not A Content Kind",
                Id = tokenId,
                Path = "/music/album"
            };

        var ledgerItem = new Audio
        {
            Name = "Ledger Song",
            Id = Guid.NewGuid(),
            Path = "/music/ledger.mp3"
        };

        var context = TestHelpers.CreateContextWithToken(tokenId.ToString(), playerActivity: "STOPPED");

        _fx.LibraryManager.Setup(x => x.GetItemById(tokenId)).Returns(tokenItem);
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { ledgerItem });

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = TimeSpan.FromMinutes(3).Ticks, Played = false });

        var user = TestHelpers.CreateTestUser();
        var session = CreateEmptySession();

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        var directive = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Contains($"/Audio/{ledgerItem.Id}/stream?static=true", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    /// <summary>
    /// JF-986 fall-through gate (code-review finding 3): a token whose kind is
    /// disabled by content-access config must not adopt the token; the fallback
    /// still answers (its own FilterByContentAccess on the four-kind list drops
    /// Audio too, so the honest NoMediaToRestart Tell is the expected answer when
    /// only the token's kind existed).
    /// </summary>
    [Fact]
    public async Task HandleAsync_TokenKindDisabledByConfig_FallsBackToServerProgress()
    {
        Plugin.Instance!.Configuration.MusicEnabled = false;
        try
        {
            var handler = CreateHandler();
            var request = CreateStartOverRequest();

            var tokenSong = new Audio
            {
                Name = "Disabled Kind Song",
                Id = Guid.NewGuid(),
                Path = "/music/disabled.mp3"
            };

            var context = TestHelpers.CreateContextWithToken(tokenSong.Id.ToString(), playerActivity: "STOPPED");

            _fx.LibraryManager.Setup(x => x.GetItemById(tokenSong.Id)).Returns(tokenSong);
            _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
                .Returns(new List<BaseItem>());

            var user = TestHelpers.CreateTestUser();
            var session = CreateEmptySession();

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            // The token leg was gated off (content-disabled kind), so the fallback
            // ran and found nothing: the honest NoMediaToRestart Tell, never a
            // launch of the disabled-kind item.
            Assert.NotNull(response.Response.OutputSpeech);
            Assert.Contains("nothing to restart", TestHelpers.GetSpeechText(response), StringComparison.OrdinalIgnoreCase);
            Assert.Empty(response.Response.Directives ?? new List<IDirective>());
        }
        finally
        {
            Plugin.Instance!.Configuration.MusicEnabled = true;
        }
    }

    /// <summary>
    /// JF-986 leg preservation: a STOPPED context WITHOUT a token (the VideoApp
    /// device shape, JF-868) must not activate the token leg; the server-wide
    /// progress fallback still answers, byte-identical to the pre-JF-986 behavior.
    /// </summary>
    [Fact]
    public async Task HandleAsync_StoppedContextWithoutToken_FallsBackToServerProgress()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = TestHelpers.CreateContextWithToken(null, playerActivity: "STOPPED");

        var user = TestHelpers.CreateTestUser();
        var session = CreateEmptySession();

        var audioItem = new Audio
        {
            Name = "Ledger Song",
            Id = Guid.NewGuid(),
            Path = "/music/ledger.mp3"
        };

        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { audioItem });

        _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "test", PlaybackPositionTicks = TimeSpan.FromMinutes(3).Ticks, Played = false });

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        var directive = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Contains($"/Audio/{audioItem.Id}/stream?static=true", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleAsync_NothingPlaying_NoServerProgress_ReturnsNoMediaToRestart()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        // Empty session (FullNowPlayingItem is null)
        var session = CreateEmptySession();

        // No items with progress on the server
        _fx.LibraryManager.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response.OutputSpeech);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Contains("nothing to restart", speech, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleAsync_NullSession_ReturnsNoMediaPlaying()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        // null session -> handler returns NoMediaPlaying
        var response = await handler.HandleAsync(request, context, user, null!, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response.OutputSpeech);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Contains("nothing is currently playing", speech, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleAsync_CurrentlyPlaying_NoExistingUserData_StillPlays()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        var audioItem = new Audio
        {
            Name = "New Song",
            Id = Guid.NewGuid(),
            Path = "/music/new.mp3"
        };

        var session = CreateSessionWithNowPlaying(audioItem);

        // No user data exists for this item
        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, audioItem))
            .Returns((UserItemData?)null);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);

        // Should still play from beginning even without existing progress to clear
        var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Equal(0, audioDirective.AudioItem.Stream.OffsetInMilliseconds);

        // SaveUserData should NOT be called when there is no existing userData
        _fx.UserDataManager.Verify(
            x => x.SaveUserData(
                It.IsAny<JellyfinUser>(),
                It.IsAny<BaseItem>(),
                It.IsAny<UserItemData>(),
                It.IsAny<UserDataSaveReason>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_UserNotFound_ReturnsUserNotFoundError()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        var audioItem = new Audio
        {
            Name = "Test Song",
            Id = Guid.NewGuid(),
            Path = "/music/test.mp3"
        };

        var session = CreateSessionWithNowPlaying(audioItem);

        // Override: user manager returns null (user not found)
        _fx.UserManager.Setup(x => x.GetUserById(_sessionUserId)).Returns((JellyfinUser?)null);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response.OutputSpeech);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Contains("user not found", speech, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// JF-563: with NativeControlsForBooks on, StartOver of a book relaunches from 0
    /// through the same VideoApp HLS concat entry PlayBook uses (no start slice) and
    /// drops the tracker's high-water position so the next resume cannot jump back.
    /// </summary>
    [Fact]
    public async Task HandleAsync_CurrentlyPlayingBook_NativeControlsOn_RestartsFromZeroViaHlsConcat()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        var tracker = TestHelpers.CreatePositionTracker("startover-ab");
        var ledger = TestHelpers.CreateDeviceQueueManager("startover-ab-ledger");
        using var pluginQueueSwap = TestHelpers.SwapPluginQueueManager(ledger);
        // Declaration order is deliberate (the JF-633 review): reverse-declaration
        // disposal runs the TRACKER first, the ledger second, the old literal order.
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);
        try
        {
            var handler = CreateHandler();
            var request = CreateStartOverRequest();
            var context = _fx.CreateContext();
            var user = TestHelpers.CreateTestUser();

            Guid bookFolderId = Guid.NewGuid();
            var chapter = new AudioBook
            {
                Name = "Test Book Chapter 7",
                Id = Guid.NewGuid(),
                ParentId = bookFolderId,
                Path = "/audiobooks/book/chapter7.mp3"
            };

            // JF-794: the builders' verified climb resolves the ParentId to the book
            // FOLDER (the chapter file sits directly inside it).
            _fx.SetupBookFolder(bookFolderId, "The Book", "/audiobooks/book");

            var session = CreateSessionWithNowPlaying(chapter);

            var userData = new UserItemData
            {
                Key = "test",
                PlaybackPositionTicks = TimeSpan.FromMinutes(42).Ticks,
                Played = false
            };

            _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, chapter))
                .Returns(userData);

            // A stale tracked position must not survive the restart.
            tracker.RecordSegment(bookFolderId.ToString(), 250);

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            var videoDirective = Assert.IsType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
                Assert.Single(response.Response.Directives));
            Assert.Empty(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Contains(
                $"alexaskill/api/video-audio/audiobook/{bookFolderId}/stream.m3u8?token=",
                videoDirective.VideoItem!.Source,
                StringComparison.Ordinal);
            Assert.DoesNotContain("start=", videoDirective.VideoItem!.Source, StringComparison.Ordinal);

            // Restart from 0: server-side progress AND the tracked high-water mark are gone.
            _fx.UserDataManager.Verify(
                x => x.SaveUserData(
                    _jellyfinUser,
                    chapter,
                    It.Is<UserItemData>(d => d.PlaybackPositionTicks == 0),
                    UserDataSaveReason.PlaybackProgress,
                    CancellationToken.None),
                Times.Once);
            Assert.Equal(0, tracker.GetPositionTicks(bookFolderId.ToString("N")));

            // JF-501: the restart announce rides the progressive-response vehicle; the
            // final launch response carries the directive ONLY.
            Assert.Null(response.Response.OutputSpeech);
            Assert.True(handler.Progressive.Contains("Starting"), "progressive announce must mention restarting");
            Assert.True(handler.Progressive.Contains("Test Book Chapter 7"), "progressive announce must speak the title");

            // JF-563 review: the VideoApp launch bypasses the AudioPlayer chokepoint, so
            // the builder must have recorded the device last-played ledger itself.
            Assert.Equal(chapter.Id.ToString(), ledger.GetLastPlayedItemId("test-device"));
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
    /// JF-563 single-chapter shape: a book item with no parent folder relaunches through
    /// the per-item video-audio endpoint (the entry whose controller re-mints the
    /// chapter-scoped token), never a hand-built audiobook concat URL.
    /// </summary>
    [Fact]
    public async Task HandleAsync_CurrentlyPlayingSingleFileBook_NativeControlsOn_UsesPerItemEndpoint()
    {
        Plugin.Instance!.Configuration.NativeControlsForBooks = true;
        try
        {
            var handler = CreateHandler();
            var request = CreateStartOverRequest();
            var context = _fx.CreateContext();
            var user = TestHelpers.CreateTestUser();

            var book = new AudioBook
            {
                Name = "Single File Book",
                Id = Guid.NewGuid(),
                Path = "/audiobooks/single.mp3"
            };

            var session = CreateSessionWithNowPlaying(book);

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            var videoDirective = Assert.IsType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
                Assert.Single(response.Response.Directives));
            Assert.Contains(
                $"alexaskill/api/video-audio/{book.Id}/stream.m3u8?token=",
                videoDirective.VideoItem!.Source,
                StringComparison.Ordinal);
            Assert.DoesNotContain("audiobook/", videoDirective.VideoItem!.Source, StringComparison.Ordinal);
        }
        finally
        {
            Plugin.Instance.Configuration.NativeControlsForBooks = false;
        }
    }

    /// <summary>
    /// JF-563 flag-off pin: the AudioBook type alone must not flip the path; the flat
    /// AudioPlayer restart from 0 is unchanged.
    /// </summary>
    [Fact]
    public async Task HandleAsync_CurrentlyPlayingBook_NativeControlsOff_KeepsFlatAudioStream()
    {
        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = _fx.CreateContext();
        var user = TestHelpers.CreateTestUser();

        var chapter = new AudioBook
        {
            Name = "Test Book Chapter 7",
            Id = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            Path = "/audiobooks/book/chapter7.mp3"
        };

        var session = CreateSessionWithNowPlaying(chapter);

        var userData = new UserItemData
        {
            Key = "test",
            PlaybackPositionTicks = TimeSpan.FromMinutes(42).Ticks,
            Played = false
        };

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, chapter))
            .Returns(userData);

        var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);

        var audioDirective = Assert.Single(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
        Assert.Equal(0, audioDirective.AudioItem.Stream.OffsetInMilliseconds);
        Assert.Contains($"/Audio/{chapter.Id}/stream?static=true", audioDirective.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    // --- JF-564: StartOver of a live TV channel must REJOIN the live stream via the
    // same resolver/VideoApp entry PlayChannel uses. The audio branch's static
    // /Audio/{id}/stream URL returns HTTP 500 for a live source. ---

    private static MediaBrowser.Controller.LiveTv.LiveTvChannel CreateChannel()
        => new()
        {
            Name = "CNN",
            Id = Guid.NewGuid()
        };

    [Fact]
    public async Task HandleAsync_CurrentlyPlayingLiveTvChannel_RejoinsViaVideoAppResolver()
    {
        // The entry set is load-bearing: other suites in the collection (e.g.
        // LiveTvFeatureFlagTests) flip the shared flag false WITHOUT restoring it.
        // Every test here restores true so the disabled-flag test cannot leak either.
        Plugin.Instance!.Configuration.LiveTvEnabled = true;
        try
        {
            var handler = CreateHandler();
            var request = CreateStartOverRequest();
            var context = _fx.CreateContext();
            var user = TestHelpers.CreateTestUser();

            var channel = CreateChannel();
            var session = CreateSessionWithNowPlaying(channel);

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response);

            // The rejoin is a VideoApp.Launch carrying the RESOLVER's URL, never the
            // 500-ing static audio stream.
            var videoDirective = Assert.IsType<global::Jellyfin.Plugin.AlexaSkill.Alexa.Directive.VideoAppLaunchDirective>(
                Assert.Single(response.Response.Directives));
            Assert.Equal("https://remote.example/playlist.m3u8", videoDirective.VideoItem!.Source);
            Assert.Empty(response.Response.Directives.OfType<AudioPlayerPlayDirective>());
            Assert.Equal("CNN", videoDirective.VideoItem.Metadata?.Title);
            // VideoApp.Launch must NOT include shouldEndSession.
            Assert.Null(response.Response.ShouldEndSession);

            // Same launch-block side effects as PlayChannel: the session queue pins the
            // channel and the launch announces the channel name progressively.
            Assert.NotNull(session.NowPlayingQueue);
            Assert.Single(session.NowPlayingQueue);
            Assert.Equal(channel.Id, session.NowPlayingQueue[0].Id);
            Assert.True(handler.Progressive.Contains("CNN"), "the rejoin must announce the channel name");
        }
        finally
        {
            Plugin.Instance!.Configuration.LiveTvEnabled = true;
        }
    }

    [Fact]
    public async Task HandleAsync_CurrentlyPlayingLiveTvChannel_ResolverNull_ReturnsNotAvailableTell()
    {
        Plugin.Instance!.Configuration.LiveTvEnabled = true;
        _resolverMock
            .Setup(r => r.ResolveAsync(It.IsAny<BaseItem>(), It.IsAny<Entities.User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((global::Jellyfin.Plugin.AlexaSkill.Alexa.Util.LiveTvStream?)null);
        try
        {
            var handler = CreateHandler();
            var request = CreateStartOverRequest();
            var context = _fx.CreateContext();
            var user = TestHelpers.CreateTestUser();

            var session = CreateSessionWithNowPlaying(CreateChannel());

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            // Unresolvable stream: the same honest not-available Tell PlayChannel speaks,
            // and no directive is emitted.
            Assert.Contains("not available", TestHelpers.GetSpeechText(response), StringComparison.OrdinalIgnoreCase);
            Assert.True(response.Response.ShouldEndSession);
            Assert.Empty(response.Response.Directives ?? new List<IDirective>());
        }
        finally
        {
            Plugin.Instance!.Configuration.LiveTvEnabled = true;
        }
    }

    [Fact]
    public async Task HandleAsync_CurrentlyPlayingLiveTvChannel_LiveTvDisabled_ReturnsFeatureDisabled()
    {
        Plugin.Instance!.Configuration.LiveTvEnabled = false;
        try
        {
            var handler = CreateHandler();
            var request = CreateStartOverRequest();
            var context = _fx.CreateContext();
            var user = TestHelpers.CreateTestUser();

            var session = CreateSessionWithNowPlaying(CreateChannel());

            var response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

            Assert.NotNull(response.Response.OutputSpeech);
            Assert.True(response.Response.ShouldEndSession);
            Assert.Empty(response.Response.Directives ?? new List<IDirective>());
            _resolverMock.Verify(
                r => r.ResolveAsync(It.IsAny<BaseItem>(), It.IsAny<Entities.User>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
        finally
        {
            Plugin.Instance!.Configuration.LiveTvEnabled = true;
        }
    }

    // ---- the JF-655 round-3 review: the non-speed mint shapes ----

    /// <summary>
    /// The coordinator round-3 pin for a NON-speed same-item re-launch: StartOver
    /// of the ACTIVELY-playing item mints a launch generation into its directive
    /// token, so the displaced old stream's late bare stop (delivered after the
    /// new stream's PlaybackStarted) classifies displacement and the active-audio
    /// flag survives.
    /// </summary>
    [Fact]
    public async Task StartOverRelaunch_LateOldStreamStopAfterNewStart_KeepsFlagActive()
    {
        var audioItem = new Audio { Name = "Restart Song", Id = Guid.NewGuid(), Path = "/music/restart.mp3" };
        _fx.LibraryManager.Setup(x => x.GetItemById(audioItem.Id)).Returns(audioItem);
        string deviceId = $"jf655-startover-{Guid.NewGuid():N}";
        using var queues = TestHelpers.CreateDeviceQueueManager("startover-jf655", _fx.LoggerFactory.CreateLogger<Jellyfin.Plugin.AlexaSkill.Alexa.Playback.DeviceQueueManager>());

        var startHandler = new PlaybackStartedEventHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LoggerFactory, _fx.LibraryManager.Object, queues);
        Context deviceContext = TestHelpers.CreateTestContext(deviceId);
        SessionInfo eventSession = TestHelpers.CreateTestSession(_fx.SessionManager.Object, _fx.LoggerFactory);
        eventSession.PlayState = new MediaBrowser.Model.Session.PlayerStateInfo();
        await startHandler.HandleAsync(
            new AudioPlayerRequest { Type = "AudioPlayer.PlaybackStarted", Token = audioItem.Id.ToString() },
            deviceContext, TestHelpers.CreateTestUser(), eventSession, CancellationToken.None);
        Assert.True(queues.IsAudioPlaybackActive(deviceId));

        var handler = new RecordingStartOverHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.UserDataManager.Object, _resolverMock.Object,
            _fx.LoggerFactory, queues);
        Context playingContext = TestHelpers.CreateTestContext(deviceId);
        playingContext.AudioPlayer = new PlaybackState
        {
            Token = audioItem.Id.ToString(),
            PlayerActivity = "PLAYING"
        };
        SkillResponse response = await handler.HandleAsync(
            CreateStartOverRequest(), playingContext, TestHelpers.CreateTestUser(),
            CreateSessionWithNowPlaying(audioItem), CancellationToken.None);

        var directive = Assert.Single(response.Response!.Directives!.OfType<AudioPlayerPlayDirective>());
        string relaunchedToken = directive.AudioItem.Stream.Token;
        Assert.NotEqual(audioItem.Id.ToString(), relaunchedToken);
        Assert.True(Jellyfin.Plugin.AlexaSkill.Alexa.Playback.StreamTokenCodec.TryGetItemId(relaunchedToken, out Guid relaunchedItem));
        Assert.Equal(audioItem.Id, relaunchedItem);

        await startHandler.HandleAsync(
            new AudioPlayerRequest { Type = "AudioPlayer.PlaybackStarted", Token = relaunchedToken },
            deviceContext, TestHelpers.CreateTestUser(), eventSession, CancellationToken.None);

        var stopHandler = new PlaybackStoppedEventHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LoggerFactory, queues,
            _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object);
        await stopHandler.HandleAsync(
            new AudioPlayerRequest { Type = "AudioPlayer.PlaybackStopped", Token = audioItem.Id.ToString() },
            deviceContext, TestHelpers.CreateTestUser(), eventSession, CancellationToken.None);

        Assert.True(queues.IsAudioPlaybackActive(deviceId));
    }

    /// <summary>
    /// The conditional mint's bare side on an IDLE device: with no active playback
    /// evidence (flag clear, context not playing), the StartOver directive keeps
    /// the bare item id every ordinary launch carried.
    /// </summary>
    [Fact]
    public async Task StartOver_IdleDevice_KeepsTheBareItemToken()
    {
        var audioItem = new Audio { Name = "Idle Song", Id = Guid.NewGuid(), Path = "/music/idle.mp3" };
        using var queues = TestHelpers.CreateDeviceQueueManager("startover-jf655-idle", _fx.LoggerFactory.CreateLogger<Jellyfin.Plugin.AlexaSkill.Alexa.Playback.DeviceQueueManager>());

        var handler = new RecordingStartOverHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.UserDataManager.Object, _resolverMock.Object,
            _fx.LoggerFactory, queues);
        SkillResponse response = await handler.HandleAsync(
            CreateStartOverRequest(), TestHelpers.CreateTestContext($"jf655-idle-{Guid.NewGuid():N}"),
            TestHelpers.CreateTestUser(), CreateSessionWithNowPlaying(audioItem), CancellationToken.None);

        var directive = Assert.Single(response.Response!.Directives!.OfType<AudioPlayerPlayDirective>());
        Assert.Equal(audioItem.Id.ToString(), directive.AudioItem.Stream.Token);
    }

    /// <summary>
    /// JF-693 (code-review finding 2): a REFUSED restart must not destroy durable
    /// resume state. With an empty StreamTokenSecret the book concat launch answers
    /// the JF-687 configuration Tell instead of a directive, and the server-side
    /// position clear and the book-tracker clear ride a DELIVERED restart only, so
    /// the user's saved position survives to resume once the configuration is fixed
    /// (zeroing it before the verdict made the restart unrecoverable).
    /// </summary>
    [Fact]
    public async Task HandleAsync_BookRestart_EmptySecret_RefusesAndKeepsTheSavedPosition()
    {
        _fx.Config.NativeControlsForBooks = true;
        _fx.Config.StreamTokenSecret = string.Empty;
        var tracker = TestHelpers.CreatePositionTracker("startover-refusal-jf693");
        using var trackerSwap = TestHelpers.SwapPluginPositionTracker(tracker);

        var handler = CreateHandler();
        var request = CreateStartOverRequest();
        var context = TestHelpers.CreateContextWithVideoApp();
        var user = TestHelpers.CreateTestUser();

        var book = new MediaBrowser.Controller.Entities.AudioBook
        {
            Name = "Long Book",
            Id = Guid.NewGuid(),
            Path = "/books/long.m4b"
        };
        var session = CreateSessionWithNowPlaying(book);

        _fx.UserDataManager.Setup(x => x.GetUserData(_jellyfinUser, book))
            .Returns(new UserItemData
            {
                Key = "test",
                PlaybackPositionTicks = TimeSpan.FromMinutes(90).Ticks,
                Played = false
            });

        string bookKey = Jellyfin.Plugin.AlexaSkill.Alexa.Util.ResumeMath.GetAudiobookBookKey(book);
        tracker.RecordSegment(book.Id.ToString(), 500);

        // JF-699 item 1: the refusal is the typed exception (RequestPipeline
        // translates it into the localized Tell); the handler tail, including the
        // durable position clears, never runs on a refusal.
        await Assert.ThrowsAsync<StreamTokenNotConfiguredException>(
            () => handler.HandleAsync(request, context, user, session, CancellationToken.None));

        // The durable position survives: no server-side clear, no tracker clear.
        _fx.UserDataManager.Verify(
            x => x.SaveUserData(
                It.IsAny<JellyfinUser>(),
                It.IsAny<BaseItem>(),
                It.IsAny<UserItemData>(),
                It.IsAny<UserDataSaveReason>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.True(tracker.GetPositionTicks(bookKey) > 0, "the book tracker position must survive a refused restart");
    }
}
