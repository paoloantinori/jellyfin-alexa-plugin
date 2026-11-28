using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using global::Alexa.NET;
using global::Alexa.NET.Request;
using global::Alexa.NET.Request.Type;
using global::Alexa.NET.Response;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Alexa.NET.Assertions;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

[Collection("Plugin")]
public class PlayRandomIntentHandlerTests : PluginTestBase
{
    private readonly Mock<ISessionManager> _sessionManagerMock;
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly Mock<IUserManager> _userManagerMock;
    private readonly PluginConfiguration _config;
    private readonly ILoggerFactory _loggerFactory;

    public PlayRandomIntentHandlerTests()
    {
        _sessionManagerMock = new Mock<ISessionManager>();
        _libraryManagerMock = new Mock<ILibraryManager>();
        _userManagerMock = new Mock<IUserManager>();
        _config = new PluginConfiguration { StreamProxyEnabled = false };
        TestHelpers.SetServerAddress(_config, "https://test.example.com");
        _loggerFactory = LoggerFactory.Create(b => { });
    }

    private sealed class RecordingPlayRandomHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILoggerFactory loggerFactory)
        : PlayRandomIntentHandler(sessionManager, config, libraryManager, userManager, loggerFactory)
    {
        public ProgressiveSpeechCapture Progressive { get; } = new();

        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Progressive.Record(context, request, message);
    }

    private RecordingPlayRandomHandler CreateHandler()
    {
        return new RecordingPlayRandomHandler(
            _sessionManagerMock.Object,
            _config,
            _libraryManagerMock.Object,
            _userManagerMock.Object,
            _loggerFactory);
    }

    private static IntentRequest CreateIntentRequest(string? mediaType = null, string? genre = null)
    {
        var intent = new Intent { Name = IntentNames.PlayRandom };
        intent.Slots = new Dictionary<string, Slot>();

        if (mediaType != null)
        {
            intent.Slots["media_type"] = new Slot { Name = "media_type", Value = mediaType };
        }

        if (genre != null)
        {
            intent.Slots["genre"] = new Slot { Name = "genre", Value = genre };
        }

        return new IntentRequest { Intent = intent, Locale = "en-US", RequestId = "test-req" };
    }

    private static Context CreateContext()
    {
        return TestHelpers.CreateTestContext();
    }

    private SessionInfo CreateSession()
    {
        return TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);
    }

    private static Entities.User CreateUser()
    {
        return TestHelpers.CreateTestUser();
    }

    private void SetupUserMock()
    {
        _userManagerMock.Setup(u => u.GetUserById(It.IsAny<Guid>()))
            .Returns(TestHelpers.CreateJellyfinUser());
    }

    [Fact]
    public async Task HandleAsync_RandomEpisodePickOnScreenlessDevice_DegradesToAudioPlayer()
    {
        // JF-587: the random pick is an Episode and the device has no VideoApp
        // capability (the Echo Dot shape) -> the audio-only AudioPlayer launch,
        // not the screen-required refusal.
        SetupUserMock();
        var episode = new TestHelpers.TestEpisodeWithStreams(
            "Ep. Pilot",
            Guid.NewGuid(),
            TestHelpers.TestStream(MediaBrowser.Model.Entities.MediaStreamType.Video, "h264"),
            TestHelpers.TestStream(MediaBrowser.Model.Entities.MediaStreamType.Audio, "aac"));
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode });

        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateIntentRequest(),
            TestHelpers.CreateScreenlessContext(),
            CreateUser(),
            TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory),
            CancellationToken.None);

        var play = Assert.IsType<global::Alexa.NET.Response.Directive.AudioPlayerPlayDirective>(
            Assert.Single(response.Response.Directives!));
        Assert.Contains("/Audio/", play.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    [Fact]
    public void CanHandle_PlayRandomIntent_ReturnsTrue()
    {
        var handler = CreateHandler();
        var request = CreateIntentRequest();

        Assert.True(handler.CanHandle(request));
    }

    [Fact]
    public void CanHandle_OtherIntent_ReturnsFalse()
    {
        var handler = CreateHandler();
        var request = new IntentRequest
        {
            Intent = new Intent { Name = "PlaySongIntent" },
            RequestId = "test-req"
        };

        Assert.False(handler.CanHandle(request));
    }

    [Fact]
    public void CanHandle_NonIntentRequest_ReturnsFalse()
    {
        var handler = CreateHandler();
        var request = new LaunchRequest { RequestId = "test-req" };

        Assert.False(handler.CanHandle(request));
    }

    [Fact]
    public async Task HandleAsync_NoItems_ReturnsNotFoundMessage()
    {
        var handler = CreateHandler();
        var request = CreateIntentRequest();
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();

        SetupUserMock();
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        SkillResponse response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response?.OutputSpeech);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public async Task HandleAsync_WithAudioItems_ReturnsAudioPlayerResponse()
    {
        var handler = CreateHandler();
        var request = CreateIntentRequest(mediaType: "audio");
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();

        SetupUserMock();

        var audioItem = TestHelpers.CreateSong("Test Song", Guid.NewGuid());

        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { audioItem });

        SkillResponse response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response?.Directives);
        Assert.NotEmpty(response.Response.Directives);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public async Task HandleAsync_WithGenreFilter_PassesGenreToQuery()
    {
        var handler = CreateHandler();
        var request = CreateIntentRequest(genre: "rock");
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();

        SetupUserMock();

        InternalItemsQuery? capturedQuery = null;
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Callback<InternalItemsQuery>(q => capturedQuery = q)
            .Returns(new List<BaseItem> { TestHelpers.CreateSong("Rock Song", Guid.NewGuid()) });

        await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(capturedQuery);
        Assert.NotNull(capturedQuery.Genres);
        Assert.Contains("rock", capturedQuery.Genres);
    }

    [Fact]
    public async Task HandleAsync_WithVideoMediaType_FiltersToMoviesAndEpisodes()
    {
        var handler = CreateHandler();
        var request = CreateIntentRequest(mediaType: "video");
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();

        SetupUserMock();

        InternalItemsQuery? capturedQuery = null;
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Callback<InternalItemsQuery>(q => capturedQuery = q)
            .Returns(new List<BaseItem>());

        await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(capturedQuery);
        Assert.NotNull(capturedQuery.IncludeItemTypes);
        Assert.Equal(2, capturedQuery.IncludeItemTypes.Length);
    }

    [Fact]
    public async Task HandleAsync_WithNoMediaType_DefaultsToVideo()
    {
        var handler = CreateHandler();
        var request = CreateIntentRequest();
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();

        SetupUserMock();

        InternalItemsQuery? capturedQuery = null;
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Callback<InternalItemsQuery>(q => capturedQuery = q)
            .Returns(new List<BaseItem>());

        await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(capturedQuery);
        Assert.NotNull(capturedQuery.IncludeItemTypes);
        Assert.Equal(2, capturedQuery.IncludeItemTypes.Length);
        Assert.Equal(BaseItemKind.Movie, capturedQuery.IncludeItemTypes[0]);
        Assert.Equal(BaseItemKind.Episode, capturedQuery.IncludeItemTypes[1]);
    }

    [Fact]
    public async Task HandleAsync_WithGenreButNoItems_ReturnsGenreNotFound()
    {
        var handler = CreateHandler();
        var request = CreateIntentRequest(genre: "polka");
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();

        SetupUserMock();
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        SkillResponse response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response?.OutputSpeech);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public async Task HandleAsync_VideoNameWithReservedChars_AnnouncesEscapedSsml()
    {
        // JF-323: the now-playing SSML announce must escape reserved chars in the item name,
        // else a name with & < > yields invalid SSML -> InvalidResponse.
        var handler = CreateHandler();
        var request = CreateIntentRequest(); // default mediaType -> video
        var user = CreateUser();
        var session = CreateSession();
        SetupUserMock();

        var movie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Name = "Rock & Roll <Live>",
            Id = Guid.NewGuid(),
        };
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });

        SkillResponse response = await handler.HandleAsync(request, CreateContext(), user, session, CancellationToken.None);

        // JF-501: the (escaped) SSML announce now rides the progressive-response vehicle
        // verbatim; the final launch response carries the directive ONLY.
        response.HasDirective<VideoAppLaunchDirective>();
        Assert.Null(response.Response.OutputSpeech);
        Assert.True(handler.Progressive.Contains("Rock &amp; Roll &lt;Live&gt;"), "progressive announce must carry the escaped SSML title");
        Assert.False(handler.Progressive.Contains("Rock & Roll <Live>"), "progressive announce must not carry the raw unescaped title");
    }

    /// <summary>
    /// JF-501: with the announce toggle OFF the launch must keep today's silent shape:
    /// no progressive announce (only the SearchingMedia ping may arrive) and no
    /// OutputSpeech on the final response.
    /// </summary>
    [Fact]
    public async Task HandleAsync_AnnounceOff_SendsNoProgressiveAnnounceAndNoOutputSpeech()
    {
        var handler = CreateHandler();
        var request = CreateIntentRequest(); // default mediaType -> video
        var user = CreateUser();
        user.AnnounceNowPlaying = false;
        var session = CreateSession();
        SetupUserMock();

        var movie = new MediaBrowser.Controller.Entities.Movies.Movie
        {
            Name = "Rock & Roll <Live>",
            Id = Guid.NewGuid(),
        };
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });

        SkillResponse response = await handler.HandleAsync(request, CreateContext(), user, session, CancellationToken.None);

        response.HasDirective<VideoAppLaunchDirective>();
        Assert.Null(response.Response.OutputSpeech);
        Assert.False(handler.Progressive.Contains("Rock & Roll"), "announce off must not send a progressive announce");
    }

    // --- JF-921: the audio arm never launches a live or zero-duration draw ---

    [Fact]
    public async Task HandleAsync_LiveAndZeroDurationDraws_SkipToNextPlayableAudio_JF921()
    {
        // The 2026-10-31 incident shape, pinned at the pick site: an explicitly
        // zero-duration Audio draw is the reachable masquerade (the typed pool
        // cannot admit the live-TV kinds; their rows here pin the filter's
        // defensive symmetry with the launch chokepoint). Every unplayable draw
        // is removed before the pick, whatever the shuffle order put first.
        SetupUserMock();
        var channel = new MediaBrowser.Controller.LiveTv.LiveTvChannel
        {
            Name = "100% NEWS (576p)",
            Id = Guid.NewGuid()
        };
        var zeroDurationSong = TestHelpers.CreateSong("Broken Meta Song", Guid.NewGuid());
        zeroDurationSong.RunTimeTicks = 0;
        var playableSong = TestHelpers.CreateSong("Real Song", Guid.NewGuid());
        playableSong.RunTimeTicks = TimeSpan.FromMinutes(3).Ticks;
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { channel, zeroDurationSong, playableSong });

        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(mediaType: "music"),
            CreateContext(),
            CreateUser(),
            CreateSession(),
            CancellationToken.None);

        var play = Assert.IsType<global::Alexa.NET.Response.Directive.AudioPlayerPlayDirective>(
            Assert.Single(response.Response.Directives!));
        Assert.Contains(playableSong.Id.ToString(), play.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(channel.Id.ToString(), play.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.DoesNotContain(zeroDurationSong.Id.ToString(), play.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleAsync_AllDrawsUnplayable_AnswersRandomNotFoundTell_JF921()
    {
        // Bounded-redraw exhaustion: every drawn item is unplayable through the
        // audio launch, so the pick falls to the existing not-found Tell (the
        // same wording the empty-pool path speaks; no new locale string).
        SetupUserMock();
        var channel = new MediaBrowser.Controller.LiveTv.LiveTvChannel
        {
            Name = "100% NEWS (576p)",
            Id = Guid.NewGuid()
        };
        var program = new MediaBrowser.Controller.LiveTv.LiveTvProgram
        {
            Name = "News Now",
            Id = Guid.NewGuid(),
            RunTimeTicks = null
        };
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { channel, program });

        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(mediaType: "music"),
            CreateContext(),
            CreateUser(),
            CreateSession(),
            CancellationToken.None);

        Assert.True(response.Response.ShouldEndSession);
        Assert.Empty(response.Response.Directives!);
        Assert.Equal(
            Jellyfin.Plugin.AlexaSkill.Alexa.Locale.ResponseStrings.Get("NotFoundRandom", "en-US"),
            TestHelpers.GetSpeechText(response));
    }

    [Fact]
    public async Task HandleAsync_AllDrawsUnplayableUnderGenre_SpeaksGenreNotFound_JF921()
    {
        // The genre-slot twin of the exhaustion pin: the hoisted not-found
        // message must keep its genre form (NotFoundRandomGenre with the user's
        // own slot word), not fall back to the bare NotFoundRandom wording.
        SetupUserMock();
        var channel = new MediaBrowser.Controller.LiveTv.LiveTvChannel
        {
            Name = "100% NEWS (576p)",
            Id = Guid.NewGuid()
        };
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { channel });

        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(mediaType: "music", genre: "polka"),
            CreateContext(),
            CreateUser(),
            CreateSession(),
            CancellationToken.None);

        Assert.True(response.Response.ShouldEndSession);
        Assert.Empty(response.Response.Directives!);
        Assert.Equal(
            Jellyfin.Plugin.AlexaSkill.Alexa.Locale.ResponseStrings.Get("NotFoundRandomGenre", "en-US", "polka"),
            TestHelpers.GetSpeechText(response));
    }

    /// <summary>
    /// JF-950 constraint, pick-site half: a zero-runtime Episode draw stays
    /// eligible because it launches via the VideoApp arm (the .strm podcast
    /// shape); only the audio arm's draws are filtered.
    /// </summary>
    [Fact]
    public async Task HandleAsync_ZeroRuntimeEpisodeDraw_StillLaunchesViaVideoAppArm_JF921()
    {
        SetupUserMock();
        var episode = new TestHelpers.TestEpisodeWithStreams(
            "Zero Runtime Episode",
            Guid.NewGuid(),
            TestHelpers.TestStream(MediaBrowser.Model.Entities.MediaStreamType.Video, "h264"),
            TestHelpers.TestStream(MediaBrowser.Model.Entities.MediaStreamType.Audio, "aac"));
        _libraryManagerMock
            .Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode });

        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(mediaType: "video"),
            TestHelpers.CreateContextWithVideoApp(),
            CreateUser(),
            CreateSession(),
            CancellationToken.None);

        Assert.Single(response.Response.Directives!);
        Assert.IsType<VideoAppLaunchDirective>(response.Response.Directives[0]);
    }

    // --- JF-645: katakana genre slot vs Latin genre tags (the JF-643 pattern) ---

    [Fact]
    public async Task HandleAsync_KatakanaGenreSlot_ResolvesToLatinTag_AndPlays_JF645()
    {
        // 'ジャズ' romanizes to 'jazu'; the exact Genres filter misses, the JF-643
        // kana resolution tier (wired here by JF-645) matches the vocabulary
        // phonetically and the re-query with the canonical tag 'Jazz' returns
        // playable audio.
        var handler = CreateHandler();
        var request = CreateIntentRequest(mediaType: "music", genre: "ジャズ");
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();
        SetupUserMock();

        var jazzSong = TestHelpers.CreateSong("Jazz Song", Guid.NewGuid());
        var genreTable = new Dictionary<string, BaseItem> { ["Jazz"] = jazzSong };
        var audioQueries = new List<string>();
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => GenreFlow.Dispatch(q, genreTable, audioQueries));

        SkillResponse response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response);
        Assert.NotNull(response.Response?.Directives);
        Assert.NotEmpty(response.Response.Directives);
        Assert.Equal(new[] { "jazu", "Jazz" }, audioQueries);
    }

    [Fact]
    public async Task HandleAsync_LatinGenreSlot_NeverRunsVocabularyResolution_JF645()
    {
        // The kana gate: a Latin genre query keeps its exact-match behavior and
        // must not even fetch the genre vocabulary.
        var handler = CreateHandler();
        var request = CreateIntentRequest(mediaType: "music", genre: "jazz");
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();
        SetupUserMock();

        // DISCRIMINATING shape: the genre table is EMPTY, so the first (exact)
        // query misses and the handler ENTERS the resolution branch; only the
        // tier's Latin gate (null before any vocabulary fetch) keeps the flag
        // false. A wiring that fetches the vocabulary on a Latin miss fails here.
        bool vocabularyQueried = false;
        var genreTable = new Dictionary<string, BaseItem>();
        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => GenreFlow.Dispatch(q, genreTable, new List<string>(), () => vocabularyQueried = true));

        await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.False(vocabularyQueried);
    }

    [Fact]
    public async Task HandleAsync_KatakanaGenreSlot_VocabularyMiss_KeepsGenreNotFound_JF645()
    {
        // A kana slot whose romanized form matches no vocabulary tag (the mock
        // vocabulary holds Jazz/Rock/Pop; 'クラシック' = classical shares no code)
        // falls through to the genre not-found unchanged, speaking the RAW slot.
        var handler = CreateHandler();
        var request = CreateIntentRequest(mediaType: "music", genre: "クラシック");
        var context = CreateContext();
        var user = CreateUser();
        var session = CreateSession();
        SetupUserMock();

        _libraryManagerMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => GenreFlow.Dispatch(q, new Dictionary<string, BaseItem>(), new List<string>()));

        SkillResponse response = await handler.HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.NotNull(response.Response?.OutputSpeech);
        Assert.True(response.Response.ShouldEndSession);
        string speech = TestHelpers.GetSpeechText(response);
        Assert.Contains("クラシック", speech, StringComparison.Ordinal);
    }

}
