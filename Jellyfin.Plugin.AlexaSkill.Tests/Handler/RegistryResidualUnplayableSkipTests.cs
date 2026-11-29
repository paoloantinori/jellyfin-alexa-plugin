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
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Audio = MediaBrowser.Controller.Entities.Audio.Audio;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-985 pins: the three registry residual sites the JF-981 consumer walk
/// filed (the IsBlockedAudioLaunch registry in PlaybackLaunchBuilder) must
/// skip blocked items exactly like the seams they twin. Per site the pair
/// (blocked-skip + all-blocked exhaustion against the existing wording) plus
/// the coupling pins: the artist INLINE head seeds its continuation at the RAW
/// page offset and advances past an all-blocked first page (the
/// CrossMediaFallback twin's contract); the ordered playlist flow's cached
/// continuation serves no blocked row and shifts no served sequence because
/// the cache's slot space is the FILTERED list (the seed-side filter decision:
/// a private in-memory list with no external database offset to desync);
/// BOTH shuffle derives commit queues holding no blocked id while still
/// deriving from the FULL list (filter BEFORE the derive, never a window, the
/// JF-927 invariants); and the no-cache fallback leg of
/// QueueContinuationFetcher.FetchPlaylistItems applies the raw-advance/
/// playable-batch/loop-past-all-blocked slice discipline. The all-playable
/// no-op controls pin the byte-identical shapes (the HARD CONSTRAINT).
/// </summary>
[Collection("Plugin")]
public class RegistryResidualUnplayableSkipTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();
    private readonly PlaybackNearlyFinishedEventHandler _nearlyFinished;

    public RegistryResidualUnplayableSkipTests()
    {
        TestHelpers.EnsurePluginInstance(_fx.Config, _fx.LoggerFactory, c => { }, "registry-residual-skip-tests");
        _nearlyFinished = new PlaybackNearlyFinishedEventHandler(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.LoggerFactory);
    }

    private static IntentRequest CreateArtistIntent(string musician)
        => TestHelpers.CreateSlotsIntent(IntentNames.PlayArtistSongs, ("musician", musician));

    private SessionInfo CreateSession()
    {
        var session = TestHelpers.CreateTestSession(_fx.SessionManager.Object, _fx.LoggerFactory);
        session.DeviceId = "test-device";
        session.PlayState = new PlayerStateInfo();
        return session;
    }

    private static QueueContinuation? GetContinuation(SessionInfo session, Context context)
        => QueueContinuationStore.Get(session.UserId, context.System.Device.DeviceID!);

    private static void ClearContinuation(SessionInfo session, Context context)
        => QueueContinuationStore.Remove(session.UserId, context.System.Device.DeviceID!);

    private static AudioPlayerPlayDirective GetPlayDirective(SkillResponse response)
    {
        AudioPlayerPlayDirective? playDirective = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(playDirective);
        return playDirective!;
    }

    // The queue-purity check over a live session queue (the CoupledSeam suite's
    // local twin, exact name kept for cross-suite greppability; second copy,
    // hoists to TestHelpers on the third per the CreateBlockedSong policy).
    private static void AssertQueueHoldsNoBlocked(SessionInfo session, params BaseItem[] allTracks)
    {
        Guid[] zeroRuntimeIds = allTracks
            .Where(t => PlaybackLaunchBuilder.IsBlockedAudioLaunch(t))
            .Select(t => t.Id)
            .ToArray();
        Assert.True(
            session.NowPlayingQueue!.All(q => !zeroRuntimeIds.Contains(q.Id)),
            $"the committed queue must hold no blocked id, found: {string.Join(",", session.NowPlayingQueue.Where(q => zeroRuntimeIds.Contains(q.Id)).Select(q => q.Id))}");
    }

    /// <summary>
    /// The playlist fixture over the ONE owner (TestHelpers.SetupPlaylist with
    /// blocked rows, its StubBaseItemStatics mock-parameter shape).
    /// </summary>
    private (Playlist Playlist, List<Audio> Tracks) SetupPlaylist(
        int trackCount,
        int[]? blockedIndexes = null)
        => TestHelpers.SetupPlaylist(_fx.LibraryManager, _fx.UserManager, "registry residual songs", trackCount, blockedIndexes);

    /// <summary>
    /// The album-shuffle fixture over the ONE owner (TestHelpers.SetupAlbum
    /// with blocked rows).
    /// </summary>
    private (MusicAlbum Album, List<Audio> Tracks) SetupShuffleAlbum(
        int trackCount,
        int[]? blockedIndexes = null)
        => TestHelpers.SetupAlbum(_fx.LibraryManager, _fx.UserManager, "shuffle residual album", trackCount, duplicateFirstTrack: false, blockedIndexes: blockedIndexes);

    private AlbumPlayService CreateService()
        => TestHelpers.CreateAlbumPlayService(_fx.Config, _fx.LoggerFactory);

    /// <summary>
    /// The artist-inline-head staging (the PlayArtistSongsSearchModeAxisTests
    /// row-14 shape): the artist search queries (MusicArtist kinds) resolve the
    /// single exact artist, while ONLY the head's ArtistIds+Audio page queries
    /// answer the staged pages in call order (first page, then the advance
    /// loop's pages). Past the scripted pages the mock serves an EMPTY page,
    /// the way the real server ends an offset walk, so any future all-blocked
    /// full-page staging terminates the advance loop instead of looping on the
    /// same page forever.
    /// </summary>
    private void StageArtistCatalog(MusicArtist artist, List<BaseItem> firstPage, List<BaseItem>? secondPage = null)
    {
        int artistPageCalls = 0;
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                if (q.ArtistIds is not { Length: > 0 } || !q.IncludeItemTypes!.Contains(BaseItemKind.Audio))
                {
                    return new List<BaseItem> { artist };
                }

                artistPageCalls++;
                if (artistPageCalls == 1)
                {
                    return firstPage;
                }

                return secondPage ?? new List<BaseItem>();
            });
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, firstPage.Concat(secondPage ?? new List<BaseItem>()).ToArray());
    }

    private PlayArtistSongsIntentHandler CreateArtistHandler()
        => new(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object,
            _fx.LoggerFactory);

    // ========== Site 1: PlayArtistSongsIntentHandler's inline head ==========

    // The all-playable control: the filter is a no-op copy and every committed
    // shape stays byte-identical (the HARD CONSTRAINT the change rides on).
    [Fact]
    public async Task ArtistInlineHead_AllPlayable_NoOpControl_JF985()
    {
        _fx.SetupUserMock();
        var artist = new MusicArtist { Name = "Staged Artist", Id = Guid.NewGuid() };
        List<BaseItem> page = Enumerable.Range(0, 5)
            .Select(i => (BaseItem)TestHelpers.CreatePlayableSong($"Artist Song {i + 1:00}"))
            .ToList();
        StageArtistCatalog(artist, page);

        PlayArtistSongsIntentHandler handler = CreateArtistHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateArtistIntent("staged artist"), context, _fx.CreateUser(), session, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(page[0].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, page.ToArray());
            Assert.Equal(page[0].Id, session.FullNowPlayingItem!.Id);

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(5, continuation!.StartIndex);
            Assert.Equal(SearchService.UnknownTotal, continuation.TotalCount);
            Assert.Equal("Artist", continuation.SourceType);
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // Blocked rows are skipped into the sort/resume/queue/launch while the
    // continuation seed keeps the RAW page count (5, not the filtered 4) as its
    // end-unknown database offset.
    [Fact]
    public async Task ArtistInlineHead_BlockedRows_SkipToPlayableAndSeedRawOffset_JF985()
    {
        _fx.SetupUserMock();
        var artist = new MusicArtist { Name = "Staged Artist", Id = Guid.NewGuid() };
        BaseItem blocked = TestHelpers.CreateBlockedSong("Blocked Artist Song");
        BaseItem[] playables =
        {
            TestHelpers.CreatePlayableSong("Artist Song One"),
            TestHelpers.CreatePlayableSong("Artist Song Two"),
            TestHelpers.CreatePlayableSong("Artist Song Three"),
            TestHelpers.CreatePlayableSong("Artist Song Four")
        };
        List<BaseItem> page = new() { blocked };
        page.AddRange(playables);
        StageArtistCatalog(artist, page);

        PlayArtistSongsIntentHandler handler = CreateArtistHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateArtistIntent("staged artist"), context, _fx.CreateUser(), session, CancellationToken.None);

            TestHelpers.AssertLaunchedPlayable(response, session, blocked, playables);

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(5, continuation!.StartIndex);
            Assert.Equal(SearchService.UnknownTotal, continuation.TotalCount);
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    [Fact]
    public async Task ArtistInlineHead_AllBlocked_FallsToNoSongsForArtist_JF985()
    {
        _fx.SetupUserMock();
        var artist = new MusicArtist { Name = "Staged Artist", Id = Guid.NewGuid() };
        List<BaseItem> page = Enumerable.Range(0, 3)
            .Select(i => (BaseItem)TestHelpers.CreateBlockedSong($"Blocked Artist Song {i + 1:00}"))
            .ToList();
        StageArtistCatalog(artist, page);

        PlayArtistSongsIntentHandler handler = CreateArtistHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateArtistIntent("staged artist"), context, _fx.CreateUser(), session, CancellationToken.None);

            TestHelpers.AssertExhaustedToTell(response, session, "Staged Artist");
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The head advance pin (the CrossMediaFallback twin's contract): an
    // ALL-BLOCKED FIRST page advances to the playable catalog beyond it and
    // seeds nothing when the short second page ends the end-unknown source.
    [Fact]
    public async Task ArtistInlineHead_AllBlockedFirstPage_AdvancesToPlayableRowsBeyond_JF985()
    {
        _fx.SetupUserMock();
        var artist = new MusicArtist { Name = "Staged Artist", Id = Guid.NewGuid() };
        List<BaseItem> firstPage = Enumerable.Range(0, 5)
            .Select(i => (BaseItem)TestHelpers.CreateBlockedSong($"Blocked Artist Song {i + 1:00}"))
            .ToList();
        List<BaseItem> secondPage = Enumerable.Range(0, 4)
            .Select(i => (BaseItem)TestHelpers.CreatePlayableSong($"Deep Artist Song {i + 1:00}"))
            .ToList();
        StageArtistCatalog(artist, firstPage, secondPage);

        PlayArtistSongsIntentHandler handler = CreateArtistHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateArtistIntent("staged artist"), context, _fx.CreateUser(), session, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(secondPage[0].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, secondPage.ToArray());
            Assert.Equal(secondPage[0].Id, session.FullNowPlayingItem!.Id);
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // ========== Site 2a: the ordered playlist head + cached continuation ==========

    // The all-playable control: window, queue, and the seeded cache stay
    // byte-identical to the pre-change shapes.
    [Fact]
    public async Task PlaylistHead_AllPlayable_NoOpControl_JF985()
    {
        using var statics = TestHelpers.StubBaseItemStatics(_fx.LibraryManager);
        (Playlist _, List<Audio> tracks) = SetupPlaylist(12);
        AlbumPlayService svc = CreateService();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await svc.BuildPlaylistPlayResponseAsync(
                _fx.LibraryManager.Object, _fx.UserManager.Object, queueManager: null,
                "registry residual songs", context, TestHelpers.CreateTestUser(jellyfinToken: "tok"),
                session, "en-US", shuffle: false, rng: null, kanaOrigin: false, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(tracks[0].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, tracks.Take(5).ToArray());
            Assert.Equal(tracks[0].Id, session.FullNowPlayingItem!.Id);

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(5, continuation!.StartIndex);
            Assert.Equal(12, continuation.TotalCount);
            Assert.Equal(tracks.Select(t => t.Id).ToList(), continuation.CachedTracks!.Select(t => t.Id).ToList());
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // Blocked rows drop out of the window/queue/launch AND out of the seeded
    // cache: the cache's slot space is the filtered list (StartIndex 5 and
    // TotalCount 10 both count playable rows), which is what keeps every later
    // slice playable without any offset arithmetic.
    [Fact]
    public async Task PlaylistHead_BlockedRows_SkipToPlayableAndSeedFilteredCache_JF985()
    {
        using var statics = TestHelpers.StubBaseItemStatics(_fx.LibraryManager);
        (Playlist _, List<Audio> tracks) = SetupPlaylist(12, blockedIndexes: new[] { 1, 6 });
        AlbumPlayService svc = CreateService();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await svc.BuildPlaylistPlayResponseAsync(
                _fx.LibraryManager.Object, _fx.UserManager.Object, queueManager: null,
                "registry residual songs", context, TestHelpers.CreateTestUser(jellyfinToken: "tok"),
                session, "en-US", shuffle: false, rng: null, kanaOrigin: false, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(tracks[0].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, tracks[0], tracks[2], tracks[3], tracks[4], tracks[5]);
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(5, continuation!.StartIndex);
            Assert.Equal(10, continuation.TotalCount);
            List<Guid> expectedCache = tracks.Where(t => !PlaybackLaunchBuilder.IsBlockedAudioLaunch(t)).Select(t => t.Id).ToList();
            Assert.Equal(expectedCache, continuation.CachedTracks!.Select(t => t.Id).ToList());
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    [Fact]
    public async Task PlaylistHead_AllBlocked_FallsToPlaylistEmpty_JF985()
    {
        using var statics = TestHelpers.StubBaseItemStatics(_fx.LibraryManager);
        (Playlist _, List<Audio> _) = SetupPlaylist(4, blockedIndexes: new[] { 0, 1, 2, 3 });
        AlbumPlayService svc = CreateService();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await svc.BuildPlaylistPlayResponseAsync(
                _fx.LibraryManager.Object, _fx.UserManager.Object, queueManager: null,
                "registry residual songs", context, TestHelpers.CreateTestUser(jellyfinToken: "tok"),
                session, "en-US", shuffle: false, rng: null, kanaOrigin: false, CancellationToken.None);

            TestHelpers.AssertExhaustedToTell(response, session, "playlist is empty");
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The coupling pin: a blocked row mid-playlist neither resurfaces through
    // the cached continuation nor shifts the served sequence (exact queue ids:
    // every playable row in playlist order, nothing else, nothing reordered).
    [Fact]
    public async Task PlaylistContinuation_BlockedRowMidList_DoesNotResurfaceOrShiftRows_JF985()
    {
        using var statics = TestHelpers.StubBaseItemStatics(_fx.LibraryManager);
        (Playlist _, List<Audio> tracks) = SetupPlaylist(12, blockedIndexes: new[] { 6 });
        AlbumPlayService svc = CreateService();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            await svc.BuildPlaylistPlayResponseAsync(
                _fx.LibraryManager.Object, _fx.UserManager.Object, queueManager: null,
                "registry residual songs", context, TestHelpers.CreateTestUser(jellyfinToken: "tok"),
                session, "en-US", shuffle: false, rng: null, kanaOrigin: false, CancellationToken.None);
            Assert.Equal(5, session.NowPlayingQueue!.Count);

            // Window track 4 enters the prefetch window (remaining 1 over
            // threshold 2); the cached continuation serves the playable tail.
            session.FullNowPlayingItem = tracks[4];
            await _nearlyFinished.HandleAsync(
                TestHelpers.CreateNearlyFinishedRequest(tracks[4].Id.ToString()),
                TestHelpers.CreateContextWithToken(tracks[4].Id.ToString()),
                TestHelpers.CreateTestUser(),
                session,
                CancellationToken.None);

            List<Audio> expected = tracks.Where(t => !PlaybackLaunchBuilder.IsBlockedAudioLaunch(t)).ToList();
            TestHelpers.AssertQueueIs(session, expected.ToArray());
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());

            // The whole playable list is served (5 + the 6-row slice reaches the
            // filtered total 11); the store entry ends exhausted.
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // ========== Site 2b: the playlist shuffle derive ==========

    // The JF-927 shuffle-snapshot pin under the JF-985 filter: the snapshot
    // still derives from the FULL list (never the window; committed queue holds
    // every playable row) and the committed queue holds NO blocked id, because
    // the filter runs BEFORE the derive (the full PLAYABLE list). The deduped
    // first-occurrence source order is the playable subsequence verbatim.
    [Fact]
    public async Task PlaylistShuffle_BlockedRows_SnapshotDerivesFromFullPlayableList_JF985()
    {
        using var statics = TestHelpers.StubBaseItemStatics(_fx.LibraryManager);
        (Playlist _, List<Audio> tracks) = SetupPlaylist(12, blockedIndexes: new[] { 2, 7 });
        AlbumPlayService svc = CreateService();
        SessionInfo session = CreateSession();
        Context context = TestHelpers.CreateTestContext("playlist-shuffle-residual");
        string deviceId = context.System.Device.DeviceID!;
        Guid[] playableIds = tracks.Where(t => !PlaybackLaunchBuilder.IsBlockedAudioLaunch(t)).Select(t => t.Id).ToArray();
        Assert.Equal(10, playableIds.Length);

        using var queueManager = TestHelpers.CreateDeviceQueueManager("playlist-shuffle-residual");
        using var queueScope = TestHelpers.SwapPluginLedgerScope(_fx.Config, _fx.LoggerFactory, queueManager, "playlist-shuffle-residual");

        SkillResponse response = await svc.BuildPlaylistPlayResponseAsync(
            _fx.LibraryManager.Object, _fx.UserManager.Object, queueManager,
            "registry residual songs", context, TestHelpers.CreateTestUser(jellyfinToken: "tok"),
            session, "en-US", shuffle: true, rng: new Random(42), kanaOrigin: false, CancellationToken.None);

        DeviceQueue q = queueManager.GetQueue(deviceId)!;
        Assert.NotNull(q);
        Assert.Equal("Shuffle", q.PlaybackOrder);

        // The never-window bar: every playable row (10) is in the committed
        // shuffle, never just the window's five.
        Assert.Equal(playableIds.Length, q.ItemIds.Count);
        Assert.Equal(playableIds.Select(g => g.ToString()).ToList(), q.OriginalItemIds);
        Assert.Equal(new HashSet<string>(playableIds.Select(g => g.ToString())), new HashSet<string>(q.ItemIds));

        // The queue-purity bar: no blocked id anywhere committed or launched.
        Guid[] blockedIds = tracks.Where(PlaybackLaunchBuilder.IsBlockedAudioLaunch).Select(t => t.Id).ToArray();
        Assert.Empty(q.ItemIds.Where(id => blockedIds.Contains(Guid.Parse(id))));
        AudioPlayerPlayDirective directive = GetPlayDirective(response);
        Guid launched = Guid.Parse(q.ItemIds[0]);
        Assert.Equal(launched.ToString(), directive.AudioItem.Stream.Token);
        Assert.DoesNotContain(launched, blockedIds);

        // The session mirror carries the shuffled playable order with no blocked id.
        Assert.Equal(q.ItemIds.Select(Guid.Parse).ToList(), session.NowPlayingQueue!.Select(qi => qi.Id).ToList());
        AssertQueueHoldsNoBlocked(session, tracks.ToArray());

        // The shuffle arm never re-seeds a continuation (JF-927).
        Assert.Null(GetContinuation(session, context));
    }

    // ========== Site 2c: the album shuffle derive ==========

    // The album twin: same derive contract (full playable list, deduped
    // first-occurrence, no blocked id committed, no blocked first item).
    [Fact]
    public async Task AlbumShuffle_BlockedRows_CommittedQueueHoldsNoBlockedId_JF985()
    {
        (MusicAlbum _, List<Audio> tracks) = SetupShuffleAlbum(8, blockedIndexes: new[] { 1, 4 });
        AlbumPlayService svc = CreateService();
        SessionInfo session = CreateSession();
        Context context = TestHelpers.CreateTestContext("album-shuffle-residual");
        string deviceId = context.System.Device.DeviceID!;
        Guid[] playableIds = tracks.Where(t => !PlaybackLaunchBuilder.IsBlockedAudioLaunch(t)).Select(t => t.Id).ToArray();
        Assert.Equal(6, playableIds.Length);

        using var queueManager = TestHelpers.CreateDeviceQueueManager("album-shuffle-residual");
        using var queueScope = TestHelpers.SwapPluginLedgerScope(_fx.Config, _fx.LoggerFactory, queueManager, "album-shuffle-residual");

        SkillResponse response = await svc.BuildAlbumShufflePlayResponseAsync(
            _fx.LibraryManager.Object, _fx.UserManager.Object, queueManager,
            "shuffle residual album", context, TestHelpers.CreateTestUser(jellyfinToken: "tok"),
            session, "en-US", rng: new Random(42), kanaOrigin: false, CancellationToken.None);

        DeviceQueue q = queueManager.GetQueue(deviceId)!;
        Assert.NotNull(q);
        Assert.Equal("Shuffle", q.PlaybackOrder);
        Assert.Equal(playableIds.Select(g => g.ToString()).ToList(), q.OriginalItemIds);
        Assert.Equal(new HashSet<string>(playableIds.Select(g => g.ToString())), new HashSet<string>(q.ItemIds));

        Guid[] blockedIds = tracks.Where(PlaybackLaunchBuilder.IsBlockedAudioLaunch).Select(t => t.Id).ToArray();
        Assert.Empty(q.ItemIds.Where(id => blockedIds.Contains(Guid.Parse(id))));

        AudioPlayerPlayDirective directive = GetPlayDirective(response);
        Assert.Equal(q.ItemIds[0], directive.AudioItem.Stream.Token);
        Assert.DoesNotContain(Guid.Parse(q.ItemIds[0]), blockedIds);
        AssertQueueHoldsNoBlocked(session, tracks.ToArray());
        Assert.Null(GetContinuation(session, context));
    }

    [Fact]
    public async Task AlbumShuffle_AllBlocked_FallsToNoSongsInAlbum_JF985()
    {
        (MusicAlbum _, List<Audio> tracks) = SetupShuffleAlbum(5, blockedIndexes: new[] { 0, 1, 2, 3, 4 });
        AlbumPlayService svc = CreateService();
        SessionInfo session = CreateSession();
        Context context = TestHelpers.CreateTestContext("album-shuffle-all-blocked");

        using var queueManager = TestHelpers.CreateDeviceQueueManager("album-shuffle-all-blocked");
        using var queueScope = TestHelpers.SwapPluginLedgerScope(_fx.Config, _fx.LoggerFactory, queueManager, "album-shuffle-all-blocked");

        SkillResponse response = await svc.BuildAlbumShufflePlayResponseAsync(
            _fx.LibraryManager.Object, _fx.UserManager.Object, queueManager,
            "shuffle residual album", context, TestHelpers.CreateTestUser(jellyfinToken: "tok"),
            session, "en-US", rng: new Random(42), kanaOrigin: false, CancellationToken.None);

        TestHelpers.AssertExhaustedToTell(response, session, "no songs");
        Assert.Null(queueManager.GetQueue(context.System.Device.DeviceID!));
        Assert.Null(GetContinuation(session, context));
    }

    // ========== Site 3: FetchPlaylistItems (the no-cache fallback leg) ==========

    // The fallback-leg skip pin: the resolved raw list is this leg's slot space,
    // so the batch serves the playable subsequence while the offset advances
    // over every raw row (one fetch reaches the raw total 10).
    [Fact]
    public void PlaylistContinuationFallback_NoCache_SkipsBlockedRows_AdvancesOverRawRows_JF985()
    {
        using var statics = TestHelpers.StubBaseItemStatics(_fx.LibraryManager);
        (Playlist playlist, List<Audio> tracks) = SetupPlaylist(10, blockedIndexes: new[] { 3, 8 });
        _fx.SetupUserMock();

        var continuation = new QueueContinuation
        {
            SourceType = "Playlist",
            PlaylistId = playlist.Id,
            UserId = Guid.NewGuid(),
            StartIndex = 0,
            TotalCount = tracks.Count,
            // One batch spans the whole raw list: the shape under test is a
            // single fetch skipping the blocked rows while advancing over
            // every raw one (pinned explicitly, not via the config default).
            BatchSize = tracks.Count,
        };

        ILogger logger = _fx.LoggerFactory.CreateLogger("PlaylistContinuationFallback");
        IReadOnlyList<BaseItem> batch = QueueContinuationFetcher.FetchNextBatch(
            continuation, _fx.LibraryManager.Object, _fx.UserManager.Object, logger);

        List<Guid> expected = tracks.Where(t => !PlaybackLaunchBuilder.IsBlockedAudioLaunch(t)).Select(t => t.Id).ToList();
        Assert.Equal(expected, batch.Select(b => b.Id).ToList());
        Assert.Equal(tracks.Count, continuation.StartIndex);
    }

    // The fallback-leg loop pin: an ALL-BLOCKED slice is not exhaustion. Rows
    // 0-4 are blocked wholesale; the loop advances to the second slice and
    // serves its playable rows rather than dropping the playlist at 5 tracks.
    [Fact]
    public void PlaylistContinuationFallback_NoCache_AllBlockedSlice_LoopsToNextSlice_JF985()
    {
        using var statics = TestHelpers.StubBaseItemStatics(_fx.LibraryManager);
        (Playlist playlist, List<Audio> tracks) = SetupPlaylist(10, blockedIndexes: new[] { 0, 1, 2, 3, 4 });
        _fx.SetupUserMock();

        var continuation = new QueueContinuation
        {
            SourceType = "Playlist",
            PlaylistId = playlist.Id,
            UserId = Guid.NewGuid(),
            StartIndex = 0,
            TotalCount = tracks.Count,
            BatchSize = 5,
        };

        ILogger logger = _fx.LoggerFactory.CreateLogger("PlaylistContinuationFallbackLoop");
        IReadOnlyList<BaseItem> batch = QueueContinuationFetcher.FetchNextBatch(
            continuation, _fx.LibraryManager.Object, _fx.UserManager.Object, logger);

        List<Guid> expected = tracks.Skip(5).Select(t => t.Id).ToList();
        Assert.Equal(expected, batch.Select(b => b.Id).ToList());
        Assert.Equal(tracks.Count, continuation.StartIndex);
    }
}
