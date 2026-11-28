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
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Audio = MediaBrowser.Controller.Entities.Audio.Audio;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-981 pins: the two coupled seams that refused a drop-in
/// CopyPlayableAudioLaunchItems filter (the album play composition and the shared
/// artist-songs launch) must skip blocked items through their WHOLE index-bearing
/// machinery, not just at the head. The INDEX CONTRACT the production comments
/// document is what these facts pin: every continuation offset/count/total stays
/// in RAW database space (a blocked row keeps its slot, so no offset shifts and
/// no continuation page re-serves or skips a row), while every queue, launch,
/// resume decision, and runtime-prefix walk sees only the playable view. The
/// coupling pins beyond the JF-980 blocked-skip/exhaustion pair: a blocked row
/// mid-list must not resurface through the NearlyFinished continuation fetch
/// (nor kill the continuation when its whole batch is blocked: the fetch loops),
/// and both deep-resume legs (the UserData walk and the seek-mode tracker walk)
/// must keep their raw indices (a filtered-space derivation would re-page at the
/// wrong row and seed a shifted offset).
/// </summary>
[Collection("Plugin")]
public class CoupledSeamUnplayableSkipTests : PluginTestBase, IDisposable
{
    private readonly HandlerTestFixture _fx = new();
    private readonly DeviceQueueManager _queueManager;
    private readonly PlaybackNearlyFinishedEventHandler _nearlyFinished;

    public CoupledSeamUnplayableSkipTests()
    {
        _queueManager = TestHelpers.CreateDeviceQueueManager("CoupledSeamUnplayableSkipTests");
        TestHelpers.EnsurePluginInstance(_fx.Config, _fx.LoggerFactory, c => { }, "coupled-seam-skip-tests");
        _nearlyFinished = new PlaybackNearlyFinishedEventHandler(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.LoggerFactory);
    }

    // JF-535: dispose so the 2s debounce flush runs deterministically at test end.
    // Store cleanup stays per-key in each fact's finally (the ProgressiveQueueTests
    // convention; a wholesale Clear could race a parallel collection's entry).
    public void Dispose()
    {
        _queueManager.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The PlayAlbum handler with the truthful progressive-send stand-in (the
    /// JF-501 virtual seam; the seek-mode fact's announce vehicle is the one
    /// member these facts exercise that sends progressively).
    /// </summary>
    private sealed class RecordingPlayAlbumHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory,
        PlaySongIntentHandler songHandler,
        DeviceQueueManager queueManager)
        : PlayAlbumIntentHandler(sessionManager, config, libraryManager, userManager, userDataManager, loggerFactory, songHandler, queueManager)
    {
        protected override Task<bool> SendProgressiveResponse(global::Alexa.NET.Request.Context context, global::Alexa.NET.Request.Type.Request request, string message)
            => Task.FromResult(true);
    }

    private RecordingPlayAlbumHandler CreateAlbumHandler()
        => new(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object,
            _fx.LoggerFactory,
            _fx.CreateSongHandler(),
            _queueManager);

    private static global::Alexa.NET.Request.Type.IntentRequest CreateAlbumIntent(string album)
        => TestHelpers.CreateSlotsIntent(IntentNames.PlayAlbum, ("album", album));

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

    /// <summary>
    /// The shared album fixture (the SetupDeepResumeAlbum shape): a paging-honoring
    /// tracks mock (page 1 = 5 rows, batches of 10, the unpaged deep fetch = all),
    /// with the rows named in <paramref name="blockedIndexes"/> swapped for the
    /// zero-runtime blocked fixture and optional in-progress UserData on
    /// <paramref name="progressRowIndex"/> (raw index; the probe matchers model it
    /// so the JF-797 discriminator behaves like the server). The album arm feeds
    /// the seek-mode fact's warmed tracker key; the other facts discard it.
    /// </summary>
    private (MusicAlbum Album, List<BaseItem> Tracks) SetupAlbum(
        int trackCount,
        int[]? blockedIndexes = null,
        int? progressRowIndex = null,
        long positionTicks = 0)
    {
        blockedIndexes ??= Array.Empty<int>();
        var album = new MusicAlbum { Name = "Coupled Seam Album", Id = Guid.NewGuid(), ProductionYear = 2020 };
        List<BaseItem> tracks = new(trackCount);
        for (int i = 0; i < trackCount; i++)
        {
            if (blockedIndexes.Contains(i))
            {
                tracks.Add(TestHelpers.CreateBlockedSong($"Coupled Seam Album track {i + 1:00}"));
            }
            else
            {
                Audio song = TestHelpers.CreatePlayableSong($"Coupled Seam Album track {i + 1:00}");
                song.Album = album.Name;
                song.ParentId = album.Id;
                song.RunTimeTicks = TimeSpan.FromMinutes(4).Ticks;
                tracks.Add(song);
            }
        }

        Guid? progressRowId = progressRowIndex is int idx ? tracks[idx].Id : null;

        // The album search resolves the album (any GetItemList query), as in
        // AlbumDeepResumeTests; the tracks queries (paged, probed, deep) run
        // through the ONE paging-honoring mock.
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { album });
        TestHelpers.SetupAlbumPages(
            _fx.LibraryManager,
            tracks,
            playedRow: null,
            resumableRow: progressRowId != null && positionTicks > 0 ? c => c.Id == progressRowId : null);
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, tracks.ToArray());

        if (progressRowId != null && positionTicks > 0)
        {
            var inProgress = new UserItemData
            {
                Key = "test",
                Played = false,
                PlaybackPositionTicks = positionTicks
            };
            _fx.UserDataManager.Setup(x => x.GetUserData(It.IsAny<JellyfinUser>(), It.IsAny<BaseItem>()))
                .Returns((JellyfinUser _, BaseItem item) => item.Id == progressRowId ? inProgress : null);
        }

        return (album, tracks);
    }

    /// <summary>
    /// The staged artist play through the REAL fallback builder (the JF-683 pin's
    /// call shape; the artist id, users, locale, and label are invariant across
    /// the artist facts and the library mock matches any query).
    /// </summary>
    private Task<SkillResponse> PlayStagedArtistSongsAsync(SessionInfo session, Context context)
    {
        CrossMediaFallback crossMedia = new(
            _fx.Config,
            _fx.LoggerFactory.CreateLogger<CrossMediaFallback>(),
            TestHelpers.CreateLaunchBuilder(_fx.Config),
            requestTimeoutMs: 6000);

        return crossMedia.BuildArtistSongsResponseAsync(
            Guid.NewGuid(),
            "Staged Artist",
            TestHelpers.CreateJellyfinUser(),
            TestHelpers.CreateTestUser(),
            session,
            context,
            "it-IT",
            _fx.LibraryManager.Object,
            _fx.UserDataManager.Object,
            queueManager: null,
            "PlaySong fallback",
            announcement: null,
            CancellationToken.None);
    }

    /// <summary>
    /// Advances the session into the NearlyFinished prefetch window at the given
    /// current track (sets the now-playing item and drives the event handler with
    /// the track's token).
    /// </summary>
    private Task AdvanceIntoNearlyFinished(SessionInfo session, BaseItem current)
        => _nearlyFinished.HandleAsync(
            TestHelpers.CreateNearlyFinishedRequest(current.Id.ToString()),
            TestHelpers.CreateContextWithToken(current.Id.ToString()),
            TestHelpers.CreateTestUser(),
            session,
            CancellationToken.None);

    private static AudioPlayerPlayDirective GetPlayDirective(SkillResponse response)
    {
        AudioPlayerPlayDirective? playDirective = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(playDirective);
        return playDirective!;
    }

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

    // ========== Album seam: the head (page + continuation seed) ==========

    // The all-playable control: the filter is a no-op copy and every committed
    // shape stays byte-identical (the HARD CONSTRAINT the change rides on).
    [Fact]
    public async Task AlbumHead_AllPlayable_NoOpControl_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(12);
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(tracks[0].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, tracks.Take(5).ToArray());
            Assert.Equal(tracks[0].Id, session.FullNowPlayingItem!.Id);

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(5, continuation!.StartIndex);
            Assert.Equal(12, continuation.TotalCount);
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // Blocked rows in page 1 are skipped at the head AND stay out of the committed
    // queue, while the continuation seed keeps the RAW page count as its database
    // offset (5, not the filtered 3) against the RAW total (12).
    [Fact]
    public async Task AlbumHead_BlockedRows_SkipToPlayableAndSeedRawOffset_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(12, blockedIndexes: new[] { 0, 3 });
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(tracks[1].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, tracks[1], tracks[2], tracks[4]);
            Assert.Equal(tracks[1].Id, session.FullNowPlayingItem!.Id);
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(5, continuation!.StartIndex);
            Assert.Equal(12, continuation.TotalCount);
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    [Fact]
    public async Task AlbumHead_AllBlocked_FallsToNoSongsInAlbum_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> _) = SetupAlbum(7, blockedIndexes: Enumerable.Range(0, 7).ToArray());
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);

            TestHelpers.AssertExhaustedToTell(response, session, "no songs");
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The head advance pin (code-review JF-981): an ALL-BLOCKED FIRST page is not
    // the album's verdict while playable rows sit beyond it. The head advances to
    // the first page carrying a playable row, launches it, and seeds the
    // continuation at the RAW offset past every consumed page (5 + 5 = 10), so
    // the tail resumes the database sequence with no row re-served or skipped.
    [Fact]
    public async Task AlbumHead_AllBlockedFirstPage_AdvancesToPlayableRowsBeyond_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(12, blockedIndexes: new[] { 0, 1, 2, 3, 4 });
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(tracks[5].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, tracks.Skip(5).Take(5).ToArray());
            Assert.Equal(tracks[5].Id, session.FullNowPlayingItem!.Id);
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(10, continuation!.StartIndex);
            Assert.Equal(12, continuation.TotalCount);
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // ========== Album seam: the continuation tail (the NearlyFinished fetch) ==========

    // The coupling pin: a blocked row in a LATER page neither resurfaces into the
    // queue nor shifts the served sequence (the raw-offset discipline means the
    // tail serves exactly the playable rows of page 2, in order, no more, no
    // fewer).
    [Fact]
    public async Task AlbumContinuation_BlockedRowMidList_DoesNotResurfaceOrShiftRows_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(12, blockedIndexes: new[] { 6 });
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);
            Assert.Equal(5, session.NowPlayingQueue!.Count);

            // Track 4 of the page enters the prefetch window (remaining 1 over
            // threshold 2); the fetch appends the tail's playable rows.
            session.FullNowPlayingItem = tracks[3];
            await AdvanceIntoNearlyFinished(session, tracks[3]);

            // The page's 5 rows plus the batch's playable rows (raw 5, then 7-11:
            // raw 6 is the blocked row). Serving raw 5 pins that the filter
            // removes ONLY the blocked row, never its neighbors.
            List<BaseItem> expected = tracks.Take(6).Concat(tracks.Skip(7)).ToList();
            TestHelpers.AssertQueueIs(session, expected.ToArray());
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());

            // The whole album is served (5 + 10 raw rows -> 11 playable); the
            // store entry ends at the advanced raw offset.
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The loop pin: an ALL-BLOCKED batch is not exhaustion. Rows 6-15 are blocked
    // wholesale; without the loop the caller's zero-batch contract would drop the
    // continuation and tracks 16-25 would never reach the queue.
    [Fact]
    public async Task AlbumContinuation_AllBlockedBatch_LoopsToNextBatch_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(25, blockedIndexes: Enumerable.Range(5, 10).ToArray());
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);
            Assert.Equal(5, session.NowPlayingQueue!.Count);

            session.FullNowPlayingItem = tracks[3];
            await AdvanceIntoNearlyFinished(session, tracks[3]);

            List<BaseItem> expected = tracks.Take(5).Concat(tracks.Skip(15)).ToList();
            TestHelpers.AssertQueueIs(session, expected.ToArray());
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The terminal pin (code-review JF-981): the album's FINAL batch being
    // all-blocked exits through the empty-return path (the store drops via the
    // handler's zero-batch contract) without disturbing the committed queue and
    // without looping past the source's end.
    [Fact]
    public async Task AlbumContinuation_TerminalAllBlockedBatch_EndsCleanlyAtTheRealTotal_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(8, blockedIndexes: new[] { 5, 6, 7 });
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);
            Assert.Equal(5, session.NowPlayingQueue!.Count);

            session.FullNowPlayingItem = tracks[3];
            await AdvanceIntoNearlyFinished(session, tracks[3]);

            // The final 3 raw rows are all blocked: the loop advances to the real
            // total (8), returns the empty playable batch, and the handler's
            // zero-batch contract removes the store; the page's queue stands.
            TestHelpers.AssertQueueIs(session, tracks.Take(5).ToArray());
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // ========== Album seam: the deep-resume re-page ==========

    // The raw-index translation pin: blocked rows BEFORE the position-holding
    // track must not shift the re-page, and a blocked row INSIDE the re-page
    // window drops out of the installed page without moving the offsets. Progress
    // sits on raw index 25 of 40 (two blocked rows before it, one inside the
    // window); the re-sliced page starts exactly at raw 25 and the rebased
    // continuation offset is 30 (25 + the RAW window of 5) against the REAL total
    // 40 - a filtered-space derivation would answer 28.
    [Fact]
    public async Task AlbumDeepResume_BlockedRowsBeforeResumeTrack_RePageKeepsRawIndices_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(
            40, blockedIndexes: new[] { 2, 7, 27 }, progressRowIndex: 25, positionTicks: TimeSpan.FromMinutes(1).Ticks);
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(tracks[25].Id.ToString(), directive.AudioItem.Stream.Token);
            // The raw window is raw[25..29]; raw 27 is blocked, so the installed
            // page holds the other four rows of the window.
            TestHelpers.AssertQueueIs(session, tracks[25], tracks[26], tracks[28], tracks[29]);
            Assert.Equal(tracks[25].Id, session.FullNowPlayingItem!.Id);
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(30, continuation!.StartIndex);
            Assert.Equal(40, continuation.TotalCount);
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The resume-row pin: a blocked row CARRYING progress must never become the
    // re-page row (the rescan sees the playable subsequence only). The page scan
    // and the deep rescan both skip it, so the fresh ask starts at the first
    // playable row.
    [Fact]
    public async Task AlbumDeepResume_BlockedRowCarryingProgress_NeverBecomesTheResumeRow_JF981()
    {
        _fx.SetupUserMock();
        (MusicAlbum _, List<BaseItem> tracks) = SetupAlbum(
            12, blockedIndexes: new[] { 1 }, progressRowIndex: 1, positionTicks: TimeSpan.FromMinutes(1).Ticks);
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(tracks[0].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, tracks[0], tracks[2], tracks[3], tracks[4]);
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The tracker-leg translation pin (the seek-mode JF-625 route, the twin the
    // UserData facts cannot reach): a tracked album position landing beyond the
    // initial page re-pages through the SAME filtered-to-raw bridge, so the
    // blocked rows before the landing point neither shift the re-page row nor the
    // concat start offset. 23 playable rows precede raw 25 (blocked 2 and 7
    // contribute no runtime) = 5520s, plus a 60s in-track partial.
    [Fact]
    public async Task AlbumDeepResume_TrackerPositionBeyondPage_BlockedRowsDoNotShiftTheLanding_JF981()
    {
        _fx.SetupUserMock();
        _fx.Config.NativeControlsForAudio = true;
        (MusicAlbum album, List<BaseItem> tracks) = SetupAlbum(40, blockedIndexes: new[] { 2, 7 });
        RecordingPlayAlbumHandler handler = CreateAlbumHandler();
        SessionInfo session = CreateSession();
        Context context = TestHelpers.CreateContextWithVideoApp("test-device");

        using var trackerSwap = TestHelpers.WarmTrackerAt(album.Id, TimeSpan.FromSeconds(23 * 240 + 60), "coupled-seam-tracker");
        try
        {
            SkillResponse response = await handler.HandleAsync(CreateAlbumIntent("coupled seam album"), context, _fx.CreateUser(), session, CancellationToken.None);

            var launch = Assert.Single(response.Response.Directives.OfType<VideoAppLaunchDirective>());
            // The concat start = the playable prefix before raw 25 (5520s) plus
            // the tracker's 60s in-track partial; a filtered-space walk would
            // have summed the same prefix but landed the re-page at the WRONG
            // row (raw 23's slot) and poisoned the queue below it.
            Assert.Contains($"start={TimeSpan.FromSeconds(5520 + 60).Ticks}", launch.VideoItem.Source, StringComparison.Ordinal);
            TestHelpers.AssertQueueIs(session, tracks.Skip(25).Take(5).ToArray());
            Assert.Equal(tracks[25].Id, session.FullNowPlayingItem!.Id);
            AssertQueueHoldsNoBlocked(session, tracks.ToArray());

            QueueContinuation? continuation = GetContinuation(session, context);
            Assert.NotNull(continuation);
            Assert.Equal(30, continuation!.StartIndex);
            Assert.Equal(40, continuation.TotalCount);
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // ========== Artist seam: CrossMediaFallback.BuildArtistSongsResponseAsync ==========

    // The head skips blocked rows into the sort/resume/queue/launch while the
    // continuation seed keeps the RAW page count as its end-unknown offset.
    [Fact]
    public async Task ArtistHead_BlockedRows_SkipToPlayableAndSeedRawOffset_JF981()
    {
        _fx.SetupUserMock();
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
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(page);
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, page.ToArray());

        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await PlayStagedArtistSongsAsync(session, context);

            TestHelpers.AssertLaunchedPlayable(response, session, blocked, playables);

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

    [Fact]
    public async Task ArtistHead_AllBlocked_FallsToNoSongsForArtist_JF981()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>
            {
                TestHelpers.CreateBlockedSong("Blocked Artist One"),
                TestHelpers.CreateBlockedSong("Blocked Artist Two"),
                TestHelpers.CreateBlockedSong("Blocked Artist Three")
            });

        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await PlayStagedArtistSongsAsync(session, context);

            TestHelpers.AssertExhaustedToTell(response, session, "Staged Artist");
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The head advance pin (code-review JF-981, the artist twin): an all-blocked
    // first page advances to the playable catalog beyond it and seeds the
    // continuation at the RAW offset (5), never the filtered count (0).
    [Fact]
    public async Task ArtistHead_AllBlockedFirstPage_AdvancesToPlayableRowsBeyond_JF981()
    {
        _fx.SetupUserMock();
        List<BaseItem> firstPage = Enumerable.Range(0, 5)
            .Select(i => (BaseItem)TestHelpers.CreateBlockedSong($"Blocked Artist Song {i + 1:00}"))
            .ToList();
        List<BaseItem> secondPage = Enumerable.Range(0, 4)
            .Select(i => (BaseItem)TestHelpers.CreatePlayableSong($"Deep Artist Song {i + 1:00}"))
            .ToList();
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, firstPage.Concat(secondPage).ToArray());

        // Call order: the head's first page, the advance loop's second page.
        _fx.LibraryManager.SetupSequence(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(firstPage)
            .Returns(secondPage);

        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            SkillResponse response = await PlayStagedArtistSongsAsync(session, context);

            AudioPlayerPlayDirective directive = GetPlayDirective(response);
            Assert.Equal(secondPage[0].Id.ToString(), directive.AudioItem.Stream.Token);
            TestHelpers.AssertQueueIs(session, secondPage.ToArray());
            Assert.Equal(secondPage[0].Id, session.FullNowPlayingItem!.Id);
            AssertQueueHoldsNoBlocked(session, firstPage.Concat(secondPage).ToArray());

            // The advance consumed the whole catalog (5 blocked + 4 playable, the
            // short second page ends the end-unknown source), so no continuation
            // seeds: the raw offset discipline would have placed it past every
            // consumed row had more remained.
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The artist tail coupling pin (the JF-683 Norah-Jones shape with a poisoned
    // row): the batch's playable rows append in order, the blocked row never
    // resurfaces, and the short batch still marks the end-unknown continuation
    // exhausted.
    [Fact]
    public async Task ArtistContinuation_BlockedRowInBatch_DoesNotResurface_JF981()
    {
        _fx.SetupUserMock();
        List<BaseItem> allTracks = Enumerable.Range(0, 13)
            .Select(i => (BaseItem)TestHelpers.CreatePlayableSong($"Artist Song {i + 1:00}"))
            .ToList();
        allTracks[6] = TestHelpers.CreateBlockedSong("Artist Song 07");
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, allTracks.ToArray());

        // Call order: the head's page query (Limit=5), then the continuation
        // batch (Limit=10, serves the 8 remaining raw rows).
        _fx.LibraryManager.SetupSequence(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(allTracks.Take(5).ToList())
            .Returns(allTracks.Skip(5).ToList());

        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            await PlayStagedArtistSongsAsync(session, context);
            Assert.Equal(5, session.NowPlayingQueue!.Count);

            session.FullNowPlayingItem = allTracks[3];
            await AdvanceIntoNearlyFinished(session, allTracks[3]);

            List<BaseItem> expected = allTracks.Take(6).Concat(allTracks.Skip(7)).ToList();
            TestHelpers.AssertQueueIs(session, expected.ToArray());
            AssertQueueHoldsNoBlocked(session, allTracks.ToArray());

            // The 8-raw-row batch is short, so the end-unknown continuation is
            // marked exhausted and the store entry drops.
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }

    // The artist loop pin: an all-blocked first batch must not drop the
    // continuation (the caller's zero-batch contract would end the artist at 5
    // tracks); the fetch loops to the next batch and appends its playable rows.
    [Fact]
    public async Task ArtistContinuation_AllBlockedBatch_LoopsToNextBatch_JF981()
    {
        _fx.SetupUserMock();
        List<BaseItem> page = Enumerable.Range(0, 5)
            .Select(i => (BaseItem)TestHelpers.CreatePlayableSong($"Artist Song {i + 1:00}"))
            .ToList();
        List<BaseItem> blockedBatch = Enumerable.Range(0, 10)
            .Select(i => (BaseItem)TestHelpers.CreateBlockedSong($"Blocked Batch Song {i + 1:00}"))
            .ToList();
        List<BaseItem> playableBatch = Enumerable.Range(0, 8)
            .Select(i => (BaseItem)TestHelpers.CreatePlayableSong($"Late Artist Song {i + 1:00}"))
            .ToList();
        List<BaseItem> everyone = page.Concat(blockedBatch).Concat(playableBatch).ToList();
        TestHelpers.SetupLibraryResolves(_fx.LibraryManager, everyone.ToArray());

        _fx.LibraryManager.SetupSequence(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(page)
            .Returns(blockedBatch)
            .Returns(playableBatch);

        SessionInfo session = CreateSession();
        Context context = _fx.CreateContext();

        try
        {
            await PlayStagedArtistSongsAsync(session, context);
            Assert.Equal(5, session.NowPlayingQueue!.Count);

            session.FullNowPlayingItem = page[3];
            await AdvanceIntoNearlyFinished(session, page[3]);

            List<BaseItem> expected = page.Concat(playableBatch).ToList();
            TestHelpers.AssertQueueIs(session, expected.ToArray());
            AssertQueueHoldsNoBlocked(session, everyone.ToArray());
            Assert.Null(GetContinuation(session, context));
        }
        finally
        {
            ClearContinuation(session, context);
        }
    }
}
