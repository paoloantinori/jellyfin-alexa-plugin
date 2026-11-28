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
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-980 pins: the remaining same-class sites the JF-979 review registry named
/// (PlayMoodMusic's mood-genre pick, the YesIntent confirmed album and artist
/// arms, PlaySong's songs head, SearchMedia's audio arm) must skip blocked
/// items (the JF-921 composite IsBlockedAudioLaunch: a live-TV kind or an
/// explicitly zero-duration non-Movie/Episode item) and launch the first
/// playable one instead of letting a blocked candidate turn the whole ask into
/// the MediaTypeNotAvailable refusal. Where the site queues the confirmed set
/// (the YesIntent arms) the committed queue must contain no blocked item
/// either, or the poison would resurface at the queue advance. An all-blocked
/// candidate set falls to the site's existing not-found/zero-results wording
/// with nothing committed.
/// </summary>
[Collection("Plugin")]
public class RemainingSiteUnplayableSkipTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();

    private sealed class RecordingPlayMoodMusicHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory)
        : PlayMoodMusicIntentHandler(sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private sealed class RecordingPlaySongHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory)
        : PlaySongIntentHandler(sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private sealed class RecordingSearchMediaHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory)
        : SearchMediaIntentHandler(sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private RecordingPlayMoodMusicHandler CreateMoodHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object, _fx.LoggerFactory);

    private RecordingPlaySongHandler CreateSongHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object, _fx.LoggerFactory);

    private RecordingSearchMediaHandler CreateSearchHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object, _fx.LoggerFactory);

    private YesIntentHandler CreateYesHandler()
        => new(_fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object, _fx.LoggerFactory);

    /// <summary>
    /// The playable twin stays at the bare-Audio null-runtime convention (a
    /// launchable .strm production shape); the blocked fixture is the shared
    /// TestHelpers.CreateBlockedSong zero-runtime shape.
    /// </summary>
    private static Audio PlayableSong(string name = "Playable Song")
        => TestHelpers.CreateSong(name, Guid.NewGuid());

    /// <summary>
    /// The single-match convenience over the hoisted wire-shape builder: a Yes
    /// confirm carrying exactly one candidate at the cursor.
    /// </summary>
    private static Dictionary<string, object> CreateSingleMatchAttrs(Guid itemId, string name, string mediaType)
        => TestHelpers.CreateDisambiguationAttrs(
            new List<DisambiguationHelper.MatchInfo> { new() { Id = itemId.ToString(), Name = name } },
            0,
            mediaType);

    /// <summary>
    /// Stages the mood genre draw (Audio + Genres) and empties every other query
    /// shape (the artist-genre fallback pool and the cross-media tail).
    /// </summary>
    private void StageMoodGenrePool(params BaseItem[] items)
        => _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns<InternalItemsQuery>(q =>
            {
                bool isAudioQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Audio);
                bool hasGenres = q.Genres != null && q.Genres.Count > 0;
                return hasGenres && isAudioQuery ? items.ToList() : new List<BaseItem>();
            });

    /// <summary>
    /// Stages the title-only song search (Audio without the artist kinds) and
    /// empties every cascade-shaped query (artist, album, video).
    /// </summary>
    private void StageSongSearchPool(params BaseItem[] items)
        => _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns<InternalItemsQuery>(q =>
            {
                bool isAudioQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Audio);
                bool isArtistQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.MusicArtist);
                return isAudioQuery && !isArtistQuery ? items.ToList() : new List<BaseItem>();
            });

    /// <summary>
    /// Stages the playable-kinds search results and empties the artist-fallback
    /// lookup (MusicArtist tiers).
    /// </summary>
    private void StageSearchResultsPool(params BaseItem[] items)
        => _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns<InternalItemsQuery>(q =>
            {
                bool isArtistQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.MusicArtist);
                return isArtistQuery ? new List<BaseItem>() : items.ToList();
            });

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

    // ========== PlayMoodMusic: the mood-genre pick (both draw arms) ==========

    [Fact]
    public async Task PlayMoodMusic_BlockedGenrePool_PickSkipsToPlayable_JF980()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Mood Song");
        var playable = PlayableSong("Playable Mood Song");

        // Only the genre draw (Audio + Genres) holds items; every artist-shaped
        // query (the fallback pool and the cross-media tail) finds nothing.
        StageMoodGenrePool(blocked, playable);
        var handler = CreateMoodHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayMoodMusic, ("mood", "zzqxmood")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task PlayMoodMusic_AllBlocked_FallsToNotFoundMood_JF980()
    {
        _fx.SetupUserMock();

        // The genre draw holds only blocked items and the artist-genre fallback
        // pool stays empty, so the all-blocked draw rides the same empty-pool
        // tail (cross-media fallback miss, then the mood not-found wording).
        StageMoodGenrePool(TestHelpers.CreateBlockedSong("Blocked Mood One"), TestHelpers.CreateBlockedSong("Blocked Mood Two"));
        var handler = CreateMoodHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayMoodMusic, ("mood", "zzqxmood")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertExhaustedToTell(response, session, "zzqxmood");
    }

    // ========== YesIntent: the confirmed album arm (the defensive JF-625 launch) ==========

    /// <summary>
    /// The album-discriminator payload that reaches the arm's own enumeration:
    /// neither a book payload (an AudioBook or book folder routes to the book
    /// flow) nor a MusicAlbum (which routes to the shared album play flow), so a
    /// Playlist labeled album is the arm's remaining shape.
    /// </summary>
    private static Playlist CreateAlbumDiscriminatorPayload()
        => new() { Name = "Staged Album Payload", Id = Guid.NewGuid() };

    [Fact]
    public async Task YesConfirm_AlbumArm_BlockedHead_SkipsToPlayableAndQueuesOnlyPlayable_JF980()
    {
        _fx.SetupUserMock();
        var payload = CreateAlbumDiscriminatorPayload();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Album Track");
        var playable = PlayableSong("Playable Album Track");
        _fx.LibraryManager.Setup(l => l.GetItemById(payload.Id)).Returns(payload);
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { blocked, playable });
        var handler = CreateYesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateYesIntentRequest(),
            _fx.CreateContext(),
            _fx.CreateUser(),
            session,
            CreateSingleMatchAttrs(payload.Id, payload.Name!, DisambiguationHelper.MediaTypeAlbum),
            CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task YesConfirm_AlbumArm_AllBlocked_FallsToNoSongsInAlbum_JF980()
    {
        _fx.SetupUserMock();
        var payload = CreateAlbumDiscriminatorPayload();
        _fx.LibraryManager.Setup(l => l.GetItemById(payload.Id)).Returns(payload);
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { TestHelpers.CreateBlockedSong("Blocked Album One"), TestHelpers.CreateBlockedSong("Blocked Album Two") });
        var handler = CreateYesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateYesIntentRequest(),
            _fx.CreateContext(),
            _fx.CreateUser(),
            session,
            CreateSingleMatchAttrs(payload.Id, payload.Name!, DisambiguationHelper.MediaTypeAlbum),
            CancellationToken.None);

        AssertExhaustedToTell(response, session, "no songs");
    }

    // ========== YesIntent: the confirmed artist arm ==========

    [Fact]
    public async Task YesConfirm_ArtistArm_BlockedHead_SkipsToPlayableAndQueuesOnlyPlayable_JF980()
    {
        _fx.SetupUserMock();
        var artist = new MusicArtist { Name = "Staged Artist", Id = Guid.NewGuid() };
        var blocked = TestHelpers.CreateBlockedSong("Blocked Artist Track");
        var playable = PlayableSong("Playable Artist Track");
        _fx.LibraryManager.Setup(l => l.GetItemById(artist.Id)).Returns(artist);
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { blocked, playable });
        var handler = CreateYesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateYesIntentRequest(),
            _fx.CreateContext(),
            _fx.CreateUser(),
            session,
            CreateSingleMatchAttrs(artist.Id, artist.Name!, DisambiguationHelper.MediaTypeArtist),
            CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task YesConfirm_ArtistArm_AllBlocked_FallsToNoSongsForArtist_JF980()
    {
        _fx.SetupUserMock();
        var artist = new MusicArtist { Name = "Staged Artist", Id = Guid.NewGuid() };
        _fx.LibraryManager.Setup(l => l.GetItemById(artist.Id)).Returns(artist);
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { TestHelpers.CreateBlockedSong("Blocked Artist One"), TestHelpers.CreateBlockedSong("Blocked Artist Two") });
        var handler = CreateYesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateYesIntentRequest(),
            _fx.CreateContext(),
            _fx.CreateUser(),
            session,
            CreateSingleMatchAttrs(artist.Id, artist.Name!, DisambiguationHelper.MediaTypeArtist),
            CancellationToken.None);

        AssertExhaustedToTell(response, session, "Staged Artist");
    }

    [Fact]
    public async Task YesConfirm_ArtistArm_AllPlayable_KeepsFullOrderedQueue_JF980()
    {
        _fx.SetupUserMock();
        var artist = new MusicArtist { Name = "Staged Artist", Id = Guid.NewGuid() };
        var firstPlayable = PlayableSong("Playable Artist A");
        var secondPlayable = PlayableSong("Playable Artist B");
        _fx.LibraryManager.Setup(l => l.GetItemById(artist.Id)).Returns(artist);
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { firstPlayable, secondPlayable });
        var handler = CreateYesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateYesIntentRequest(),
            _fx.CreateContext(),
            _fx.CreateUser(),
            session,
            CreateSingleMatchAttrs(artist.Id, artist.Name!, DisambiguationHelper.MediaTypeArtist),
            CancellationToken.None);

        // The no-op control (the JF-979 PlayFavorites twin): an unblocked catalog
        // keeps today's launch and the full ordered queue.
        AssertLaunchedPlayable(response, session, TestHelpers.CreateBlockedSong("Absent Blocked"), firstPlayable, secondPlayable);
    }

    // ========== YesIntent: the confirmed playlist arm (the code-review round's find) ==========

    [Fact]
    public async Task YesConfirm_PlaylistArm_BlockedHead_SkipsToPlayableAndQueuesOnlyPlayable_JF980()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Playlist Track");
        var playable = PlayableSong("Playable Playlist Track");

        // The TestItemsFolder double drives the arm's production
        // ((Folder)playlist).GetItemList shape (the JF-808 seam).
        var playlist = new TestHelpers.TestItemsFolder("Staged Playlist", Guid.NewGuid(), new List<BaseItem> { blocked, playable });
        _fx.LibraryManager.Setup(l => l.GetItemById(playlist.Id)).Returns(playlist);
        var handler = CreateYesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateYesIntentRequest(),
            _fx.CreateContext(),
            _fx.CreateUser(),
            session,
            CreateSingleMatchAttrs(playlist.Id, playlist.Name!, DisambiguationHelper.MediaTypePlaylist),
            CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task YesConfirm_PlaylistArm_AllBlocked_FallsToPlaylistEmpty_JF980()
    {
        _fx.SetupUserMock();
        var playlist = new TestHelpers.TestItemsFolder(
            "Staged Playlist",
            Guid.NewGuid(),
            new List<BaseItem> { TestHelpers.CreateBlockedSong("Blocked Playlist One"), TestHelpers.CreateBlockedSong("Blocked Playlist Two") });
        _fx.LibraryManager.Setup(l => l.GetItemById(playlist.Id)).Returns(playlist);
        var handler = CreateYesHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateYesIntentRequest(),
            _fx.CreateContext(),
            _fx.CreateUser(),
            session,
            CreateSingleMatchAttrs(playlist.Id, playlist.Name!, DisambiguationHelper.MediaTypePlaylist),
            CancellationToken.None);

        AssertExhaustedToTell(response, session, "empty");
    }

    // ========== PlaySong: the songs head ==========

    [Fact]
    public async Task PlaySong_BlockedDraw_SkipsToPlayableHeadAndQueuesOnlyPlayable_JF980()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Draw Song");
        var playable = PlayableSong("Playable Draw Song");

        // Only the title-only Audio search holds items; every cascade-shaped
        // query (artist, album, video) finds nothing.
        StageSongSearchPool(blocked, playable);
        var handler = CreateSongHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlaySong, ("song", "zzqx draw song")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task PlaySong_AllBlocked_FallsToCascadeNotFoundSong_JF980()
    {
        _fx.SetupUserMock();

        // The title draw holds only the blocked item; the filter empties it and
        // the existing miss cascade (artist, album, video tiers, all empty)
        // bottoms out at the honest song not-found wording.
        StageSongSearchPool(TestHelpers.CreateBlockedSong("Blocked Draw Song"));
        var handler = CreateSongHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlaySong, ("song", "zzqx draw song")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertExhaustedToTell(response, session, "zzqx draw song");
    }

    // ========== SearchMedia: the audio arm's feeding list ==========

    [Fact]
    public async Task SearchMedia_BlockedResult_SkipsToPlayableAutoPlay_JF980()
    {
        _fx.SetupUserMock();
        var blocked = TestHelpers.CreateBlockedSong("Blocked Search Song");
        var playable = PlayableSong("Playable Search Song");

        // Only the playable-kinds search holds items; the artist-fallback
        // lookup (MusicArtist tiers) finds nothing, so the deduplicated set is
        // the staged pair and the filter leaves the single playable result the
        // auto-play arm launches.
        StageSearchResultsPool(blocked, playable);
        var handler = CreateSearchHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.SearchMedia, ("query", "zzqx search song")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, playable);
    }

    [Fact]
    public async Task SearchMedia_AllBlocked_FallsToMediaNotFound_JF980()
    {
        _fx.SetupUserMock();

        // The playable-kinds search holds only the blocked item; the filter
        // empties the deduplicated set and the ask answers the honest
        // MediaNotFound the empty-scan paths already use.
        StageSearchResultsPool(TestHelpers.CreateBlockedSong("Blocked Search Song"));
        var handler = CreateSearchHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.SearchMedia, ("query", "zzqx search song")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertExhaustedToTell(response, session, "could not find");
    }

    [Fact]
    public async Task SearchMedia_NullRuntimeContainerKind_NotOverblocked_JF980()
    {
        _fx.SetupUserMock();
        // The mixed-kind no-overblock control (the JF-921 null-runtime-Audio twin's
        // shape, on the first JF-980 site whose list mixes kinds): a null-runtime
        // MusicAlbum result is NOT dropped by the filter (only an EXPLICITLY
        // zero-or-negative runtime blocks), so the sole-hit search still offers it
        // while the blocked audio beside it drops.
        var album = new MusicAlbum { Name = "Staged Album Result", Id = Guid.NewGuid() };
        var blocked = TestHelpers.CreateBlockedSong("Blocked Search Song");
        StageSearchResultsPool(album, blocked);
        var handler = CreateSearchHandler();
        var session = _fx.CreateSession();

        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.SearchMedia, ("query", "zzqx search song")), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertLaunchedPlayable(response, session, blocked, album);
    }
}
