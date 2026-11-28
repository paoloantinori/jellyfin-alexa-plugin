#nullable enable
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
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-979 pins: the five list-head handlers (PlayFavorites, PlayLastAdded,
/// Recommend, PlayByGenre, PlayByDecade) must skip blocked items (the JF-921
/// composite IsBlockedAudioLaunch: a live-TV kind or an explicitly
/// zero-duration non-Movie/Episode item) and launch the first playable one
/// instead of letting a single blocked head turn the whole ask into the
/// MediaTypeNotAvailable refusal. Where the handler queues the full list
/// (PlayFavorites, PlayLastAdded, PlayByGenre, PlayByDecade), the committed
/// queue must contain no blocked item either, or the poison would resurface at
/// the queue advance. An all-blocked candidate list falls to the handler's
/// existing zero-results wording with nothing committed.
/// </summary>
[Collection("Plugin")]
public class ListHeadUnplayableSkipTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();

    private sealed class RecordingPlayFavoritesHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILoggerFactory loggerFactory)
        : PlayFavoritesIntentHandler(sessionManager, config, libraryManager, userManager, loggerFactory)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private sealed class RecordingPlayLastAddedHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILoggerFactory loggerFactory)
        : PlayLastAddedIntentHandler(sessionManager, config, libraryManager, userManager, loggerFactory)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private sealed class RecordingRecommendHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory)
        : RecommendIntentHandler(sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private sealed class RecordingPlayByGenreHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory)
        : PlayByGenreIntentHandler(sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private sealed class RecordingPlayByDecadeHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILoggerFactory loggerFactory)
        : PlayByDecadeIntentHandler(sessionManager, config, libraryManager, userManager, loggerFactory)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private RecordingPlayFavoritesHandler CreateFavoritesHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.LoggerFactory);

    private RecordingPlayLastAddedHandler CreateLastAddedHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.LoggerFactory);

    private RecordingRecommendHandler CreateRecommendHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object, _fx.LoggerFactory);

    private RecordingPlayByGenreHandler CreateGenreHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object, _fx.LoggerFactory);

    private RecordingPlayByDecadeHandler CreateDecadeHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.LoggerFactory);

    /// <summary>
    /// The playable twin stays at the bare-Audio null-runtime convention (a
    /// launchable .strm production shape); the blocked fixture is the shared
    /// TestHelpers.CreateBlockedSong zero-runtime shape.
    /// </summary>
    private static Audio PlayableSong(string name = "Playable Song")
        => TestHelpers.CreateSong(name, Guid.NewGuid());

    private static IntentRequest CreateSlotsIntent(string intentName, params (string Name, string Value)[] slots)
    {
        var intent = new Intent { Name = intentName, Slots = new Dictionary<string, Slot>() };
        foreach ((string name, string value) in slots)
        {
            intent.Slots[name] = new Slot { Name = name, Value = value };
        }

        return new IntentRequest { Intent = intent, Locale = "en-US", RequestId = "test-req" };
    }

    private static void AssertLaunchedPlayable(SkillResponse response, SessionInfo session, BaseItem blocked, params BaseItem[] playablesInOrder)
    {
        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.NotNull(directive!.AudioItem.Stream?.Url);
        Assert.Contains(playablesInOrder[0].Id.ToString(), directive!.AudioItem.Stream!.Url!, StringComparison.Ordinal);
        Assert.DoesNotContain(blocked.Id.ToString(), directive!.AudioItem.Stream!.Url!, StringComparison.Ordinal);
        Assert.NotNull(session.NowPlayingQueue);
        Assert.Equal(playablesInOrder.Select(p => p.Id).ToArray(), session.NowPlayingQueue!.Select(q => q.Id).ToArray());
        Assert.NotNull(session.FullNowPlayingItem);
        Assert.Equal(playablesInOrder[0].Id, session.FullNowPlayingItem!.Id);
    }

    private static void AssertExhaustedToTell(SkillResponse response, SessionInfo session, string expectedFragment)
    {
        Assert.Null(TestHelpers.GetPlayDirective(response));
        // SessionInfo seeds NowPlayingQueue with an empty list in its ctor, so
        // "nothing committed" is zero entries, never a null queue.
        Assert.True(session.NowPlayingQueue?.Count == 0, "no queue entry may be committed on the all-blocked Tell");
        Assert.Null(session.FullNowPlayingItem);
        string? speech = TestHelpers.GetSpeechTextOrNull(response);
        Assert.NotNull(speech);
        Assert.Contains(expectedFragment, speech!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlayFavorites_BlockedHead_SkipsToPlayableAndQueuesOnlyPlayable_JF979()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Favorite");
        var firstPlayable = PlayableSong("Playable Favorite A");
        var secondPlayable = PlayableSong("Playable Favorite B");
        // The blocked item sits BETWEEN two playables: a head-only filter would
        // pass the first fact shape while leaving the poison at track 2, and a
        // source-mutating filter would corrupt the cache/library-owned list.
        var favoriteItems = new List<BaseItem> { firstPlayable, blocked, secondPlayable };
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(favoriteItems);
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, blocked, firstPlayable, secondPlayable);
        var handler = CreateFavoritesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayFavorites), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, firstPlayable, secondPlayable);
        Assert.Equal(3, favoriteItems.Count);
    }

    [Fact]
    public async Task PlayFavorites_AllPlayable_KeepsFullOrderedQueue_JF979()
    {
        _fx.SetupUserMock();
        var firstPlayable = PlayableSong("Playable Favorite A");
        var secondPlayable = PlayableSong("Playable Favorite B");
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { firstPlayable, secondPlayable });
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, firstPlayable, secondPlayable);
        var handler = CreateFavoritesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayFavorites), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        // The no-op control: an unblocked draw keeps today's byte-identical
        // launch and the full ordered queue.
        AssertLaunchedPlayable(response, session, TestHelpers.CreateBlockedSong("Absent Blocked"), firstPlayable, secondPlayable);
    }

    [Fact]
    public async Task PlayFavorites_AllBlocked_FallsToNoFavoriteItems_JF979()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { TestHelpers.CreateBlockedSong("Blocked One"), TestHelpers.CreateBlockedSong("Blocked Two") });
        var handler = CreateFavoritesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayFavorites), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertExhaustedToTell(response, session, "favorite");
    }

    [Fact]
    public async Task PlayLastAdded_BlockedHead_SkipsToPlayableAndQueuesOnlyPlayable_JF979()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Recent");
        var playable = PlayableSong("Playable Recent");
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { blocked, playable });
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, blocked, playable);
        var handler = CreateLastAddedHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayLastAdded), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task PlayLastAdded_AllBlocked_FallsToNoNewlyAddedItems_JF979()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { TestHelpers.CreateBlockedSong("Blocked Recent One"), TestHelpers.CreateBlockedSong("Blocked Recent Two") });
        var handler = CreateLastAddedHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayLastAdded), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertExhaustedToTell(response, session, "newly added");
    }

    [Fact]
    public async Task Recommend_BlockedPool_SkipsToPlayable_JF979()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Rec");
        var playable = PlayableSong("Playable Rec");

        // No play history: the recent-unplayed fallback query is the pool.
        _fx.LibraryManager.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.IsPlayed == true)))
            .Returns(new List<BaseItem>());
        _fx.LibraryManager.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.IsPlayed != true)))
            .Returns(new List<BaseItem> { blocked, playable });
        var handler = CreateRecommendHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.Recommend), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task Recommend_AllBlocked_FallsToNoRecommendations_JF979()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.IsPlayed == true)))
            .Returns(new List<BaseItem>());
        _fx.LibraryManager.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.IsPlayed != true)))
            .Returns(new List<BaseItem> { TestHelpers.CreateBlockedSong("Blocked Rec One"), TestHelpers.CreateBlockedSong("Blocked Rec Two") });
        var handler = CreateRecommendHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.Recommend), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertExhaustedToTell(response, session, "recommendations");
    }

    [Fact]
    public async Task PlayByGenre_BlockedHead_SkipsToPlayableAndQueuesOnlyPlayable_JF979()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Genre Song");
        var playable = PlayableSong("Playable Genre Song");
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { blocked, playable });
        var handler = CreateGenreHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayByGenre, ("genre", "blues")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task PlayByGenre_AllBlocked_FallsToNotFoundGenre_JF979()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Genre Song");

        // The genre draw (Audio + Genres) holds only the blocked item; every
        // artist-fallback query (the zero-results tail the all-blocked draw
        // rides) finds nothing, so the handler speaks its existing genre
        // not-found wording (PlayByGenreFallbackTests' query discrimination).
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns<InternalItemsQuery>(q =>
            {
                bool isAudioQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Audio);
                bool hasGenres = q.Genres != null && q.Genres.Count > 0;
                if (hasGenres && isAudioQuery)
                {
                    return new List<BaseItem> { blocked };
                }

                return new List<BaseItem>();
            });
        var handler = CreateGenreHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayByGenre, ("genre", "zzqxgenre")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertExhaustedToTell(response, session, "zzqxgenre");
    }

    [Fact]
    public async Task PlayByDecade_BlockedHead_SkipsToPlayableAndQueuesOnlyPlayable_JF979()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Decade Song");
        var playable = PlayableSong("Playable Decade Song");
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { blocked, playable });
        var handler = CreateDecadeHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayByDecade, ("decade", "eighties")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task PlayByDecade_AllBlocked_FallsToNotFoundDecade_JF979()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { TestHelpers.CreateBlockedSong("Blocked Decade One"), TestHelpers.CreateBlockedSong("Blocked Decade Two") });
        var handler = CreateDecadeHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            CreateSlotsIntent(IntentNames.PlayByDecade, ("decade", "eighties")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertExhaustedToTell(response, session, "eighties");
    }
}
