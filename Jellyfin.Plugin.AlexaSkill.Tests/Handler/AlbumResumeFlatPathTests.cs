#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Session;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-1008 (the device-found album-resume inertness, corr 2cec4a50): the repro the
/// task demanded, on the REAL production path. No UserData position is fabricated:
/// the ONLY position in these fixtures enters through the real AudioPlayer event
/// handlers (PlaybackStarted, then PlaybackStopped carrying the device-reported
/// offsetInMilliseconds), which write the durable per-device ItemPositions store
/// through the real PlaybackStoppedEventHandler. The suite then re-asks the album
/// through the real PlayAlbumIntentHandler/AlbumPlayService flow from a FRESH
/// session (the next-day shape) and asserts the re-ask lands on the resumed
/// position: the same track, launched at the stopped offset through the
/// AudioItemStream.OffsetInMilliseconds field.
///
/// The JF-923.1 suites could not catch this class: they seeded the resume answer
/// straight into the IUserDataManager mock, the very data source that is missing
/// or dead on the live flat path (server-side UserData write loss, the JF-581
/// incident; the Played flag; and the always-dropped in-track offset).
///
/// THE POISONING PIN (the JF-694 invariant): the flat event stream writes
/// ItemPositions ONLY. The AudiobookPositionTracker gains no mark for the album id
/// or for any song id, so the seek-mode live reads (the JF-625 arm and the concat
/// serve) stay untouched; plain songs still never record anything anywhere in the
/// tracker.
/// </summary>
[Collection("Plugin")]
public class AlbumResumeFlatPathTests : PluginTestBase, IDisposable
{
    /// <summary>The device test's ~45s listening position.</summary>
    private const long StopOffsetMs = 45_000;
    private const long StopOffsetTicks = StopOffsetMs * TimeSpan.TicksPerMillisecond;
    private const string DevicePrefix = "flat-resume-";

    private readonly HandlerTestFixture _fx;
    private readonly DeviceQueueManager _queueManager;

    public AlbumResumeFlatPathTests()
    {
        _fx = new HandlerTestFixture();
        _queueManager = TestHelpers.CreateDeviceQueueManager("album-resume-flat-path");
        TestHelpers.EnsurePluginInstance(_fx.Config, _fx.LoggerFactory, c => { }, "album-resume-flat-path");
    }

    public void Dispose() => _queueManager.Dispose();

    private PlayAlbumIntentHandler CreateHandler() => TestHelpers.CreatePlayAlbumHandler(_fx, _queueManager);

    /// <summary>
    /// The shared arrangement: a unique device (PlaybackReportOrdering state is
    /// process-static), a fresh session, the plugin user, the user stub, and the
    /// fixture album. Every track resolves through GetItemById so the stop
    /// handler's JF-812 kind resolution walks the real library lookups.
    /// </summary>
    private (string DeviceId, SessionInfo Session, Entities.User User) Arrange(
        (MusicAlbum Album, List<BaseItem> Tracks) album)
    {
        string deviceId = DevicePrefix + Guid.NewGuid().ToString("N");
        var session = TestHelpers.CreateDeviceTestSession(_fx.SessionManager, _fx.LoggerFactory, deviceId);
        _fx.SetupUserMock();
        Entities.User user = _fx.CreateUser();
        foreach (BaseItem track in album.Tracks)
        {
            _fx.LibraryManager.Setup(l => l.GetItemById(track.Id)).Returns(track);
        }

        return (deviceId, session, user);
    }

    /// <summary>
    /// The shared event stream + re-ask (the repro body, one definition): play the
    /// album through the real handler, assert the fresh launch starts the given
    /// track at offset 0, drive the REAL PlaybackStarted and PlaybackStopped
    /// handlers with that track's token and the device-reported stop offset, then
    /// re-ask from a FRESH session on the same device (the next-day shape) and
    /// return the re-ask's play directive. The SessionManager mock no-ops, modeling
    /// the live server's write-loss shape (JF-581), so the only durable position is
    /// the ItemPositions write the stop handler itself makes. The event tokens name
    /// the real playing track: a foreign token would classify as a displacement
    /// stop and zero the position.
    /// </summary>
    private async Task<AudioPlayerPlayDirective> PlayDriveEventsAndReAskAsync(
        string albumName,
        BaseItem playingTrack,
        string deviceId,
        SessionInfo session,
        Entities.User user)
    {
        SkillResponse firstPlay = await CreateHandler().HandleAsync(
            TestHelpers.CreatePlayAlbumIntentRequest(albumName),
            TestHelpers.CreateTestContext(deviceId), user, session, CancellationToken.None);
        AssertLaunch(TestHelpers.GetRequiredPlayDirective(firstPlay), playingTrack, 0);

        string trackToken = playingTrack.Id.ToString();
        var started = new PlaybackStartedEventHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LoggerFactory, _fx.LibraryManager.Object, _queueManager);
        await started.HandleAsync(
            TestHelpers.CreateAudioPlayerEventRequest("AudioPlayer.PlaybackStarted", trackToken),
            TestHelpers.CreateTestContext(deviceId), user, session, CancellationToken.None);

        var stopped = new PlaybackStoppedEventHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LoggerFactory, _queueManager,
            _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object);
        await stopped.HandleAsync(
            TestHelpers.CreateAudioPlayerEventRequest("AudioPlayer.PlaybackStopped", trackToken, StopOffsetMs),
            TestHelpers.CreateTestContext(deviceId), user, session, CancellationToken.None);

        SessionInfo reAskSession = TestHelpers.CreateDeviceTestSession(_fx.SessionManager, _fx.LoggerFactory, deviceId);
        try
        {
            SkillResponse reAsk = await CreateHandler().HandleAsync(
                TestHelpers.CreatePlayAlbumIntentRequest(albumName),
                TestHelpers.CreateTestContext(deviceId), user, reAskSession, CancellationToken.None);

            return TestHelpers.GetRequiredPlayDirective(reAsk);
        }
        finally
        {
            QueueContinuationStore.Remove(reAskSession.UserId, deviceId);
        }
    }

    private static void AssertLaunch(AudioPlayerPlayDirective playDirective, BaseItem track, long offsetMs)
    {
        Assert.Equal(track.Id.ToString(), playDirective.AudioItem.Stream.Token);
        Assert.Equal(offsetMs, playDirective.AudioItem.Stream.OffsetInMilliseconds);
    }

    /// <summary>
    /// THE REPRO (the task's verify-first demand): a fresh album, ~45s of playback,
    /// a real stop event, then the re-ask from a fresh session. The re-ask must
    /// resume the stopped position: the same track, launched at the stopped offset.
    /// </summary>
    [Fact]
    public async Task ReAsk_AfterRealEventStream_ResumesStoppedTrackAndOffset()
    {
        (MusicAlbum Album, List<BaseItem> Tracks) album = TestHelpers.SetupDeepResumeAlbum(
            _fx, 5, albumName: "Flat Resume Album");
        (string deviceId, SessionInfo session, Entities.User user) = Arrange(album);

        AudioPlayerPlayDirective launch = await PlayDriveEventsAndReAskAsync("flat resume album", album.Tracks[0], deviceId, session, user);

        AssertLaunch(launch, album.Tracks[0], StopOffsetMs);
    }

    /// <summary>
    /// The previously-completed album: every track carries Played=true UserData from
    /// an earlier full listen, so the UserData resume tier is dead by design
    /// (FindResumeTrackIndex requires an UNPLAYED in-progress track) and falls to
    /// restart-from-zero, exactly the device observation. The stored-position tier
    /// must override it.
    /// </summary>
    [Fact]
    public async Task ReAsk_AfterPlayedHistory_StoredPositionOverridesPlayedFlag()
    {
        (MusicAlbum Album, List<BaseItem> Tracks) album = TestHelpers.SetupDeepResumeAlbum(
            _fx, 5, albumName: "Played History Album", playedIndexes: new List<int> { 0, 1, 2, 3, 4 });
        (string deviceId, SessionInfo session, Entities.User user) = Arrange(album);

        AudioPlayerPlayDirective launch = await PlayDriveEventsAndReAskAsync("played history album", album.Tracks[0], deviceId, session, user);

        AssertLaunch(launch, album.Tracks[0], StopOffsetMs);
    }

    /// <summary>
    /// A stored position BEYOND the initial page: the deep-resume gate's rescan
    /// (the JF-796/JF-804 leg) must resolve it, and the re-ask must land at that
    /// track WITH its offset, not merely at the track start. No event stream here:
    /// the position is placed through the JF-375 test/record seam (the durable
    /// write the PlaybackStopped event path makes) on a track the initial page
    /// cannot see; the played prefix keeps the deep-resume probes honest.
    /// </summary>
    [Fact]
    public async Task ReAsk_StoredPositionBeyondInitialPage_DeepLegResumesTrackAndOffset()
    {
        (MusicAlbum Album, List<BaseItem> Tracks) album = TestHelpers.SetupDeepResumeAlbum(
            _fx, 26, albumName: "Beyond Page Album", playedIndexes: Enumerable.Range(0, 21).ToList());
        (string deviceId, SessionInfo session, Entities.User user) = Arrange(album);

        _queueManager.RecordItemPosition(deviceId, album.Tracks[21].Id.ToString(), StopOffsetTicks);

        SessionInfo reAskSession = TestHelpers.CreateDeviceTestSession(_fx.SessionManager, _fx.LoggerFactory, deviceId);
        try
        {
            SkillResponse reAsk = await CreateHandler().HandleAsync(
                TestHelpers.CreatePlayAlbumIntentRequest("beyond page album"),
                TestHelpers.CreateTestContext(deviceId), user, reAskSession, CancellationToken.None);

            AssertLaunch(TestHelpers.GetRequiredPlayDirective(reAsk), album.Tracks[21], StopOffsetMs);
        }
        finally
        {
            QueueContinuationStore.Remove(reAskSession.UserId, deviceId);
        }
    }

    /// <summary>
    /// The master gate (JF-923.1): DefaultAlbumResumeEnabled off means everything
    /// cold as today, stored position included: track 1 at offset 0.
    /// </summary>
    [Fact]
    public async Task ReAsk_FlagOff_StaysCold_DespiteStoredPosition()
    {
        _fx.Config.DefaultAlbumResumeEnabled = false;
        (MusicAlbum Album, List<BaseItem> Tracks) album = TestHelpers.SetupDeepResumeAlbum(
            _fx, 5, albumName: "Flag Off Album");
        (string deviceId, SessionInfo session, Entities.User user) = Arrange(album);

        AudioPlayerPlayDirective launch = await PlayDriveEventsAndReAskAsync("flag off album", album.Tracks[0], deviceId, session, user);

        AssertLaunch(launch, album.Tracks[0], 0);
    }

    /// <summary>
    /// THE POISONING PIN (JF-694): after the full flat event stream, the
    /// AudiobookPositionTracker holds NO mark for the album id or for ANY song id.
    /// The flat path's position source is ItemPositions only; the tracker's
    /// seek-mode live reads (the JF-625 arm and the concat serve) can never see
    /// song- or album-keyed marks from this path. Plain songs still record nothing
    /// anywhere in the tracker.
    /// </summary>
    [Fact]
    public async Task FlatEventStream_NeverWritesTheAudiobookTracker()
    {
        (MusicAlbum Album, List<BaseItem> Tracks) album = TestHelpers.SetupDeepResumeAlbum(
            _fx, 5, albumName: "Poison Pin Album");
        (string deviceId, SessionInfo session, Entities.User user) = Arrange(album);

        // A REAL tracker swapped onto the plugin instance, so the pin asserts against
        // the production singleton surface rather than a null-tolerant skip.
        using IDisposable trackerScope = TestHelpers.SwapPluginPositionTracker(
            TestHelpers.CreatePositionTracker("album-resume-flat-path"));
        await PlayDriveEventsAndReAskAsync("poison pin album", album.Tracks[0], deviceId, session, user);

        AudiobookPositionTracker tracker = Plugin.Instance!.AudiobookPositionTracker!;
        Assert.Equal(0, tracker.GetPositionTicks(album.Album.Id.ToString()));
        foreach (BaseItem track in album.Tracks)
        {
            Assert.Equal(0, tracker.GetPositionTicks(track.Id.ToString()));
        }

        // The intended source of the flat path's position, and nothing else.
        Assert.Equal(StopOffsetTicks, _queueManager.GetStoredPositionTicks(deviceId, album.Tracks[0].Id.ToString()));
    }

    /// <summary>
    /// Code-review round 1, the resurrection guard: a natural finish clears the
    /// item's stored position. The reviewer's scenario: stop mid-track at 45s,
    /// later hear the track through to its end (PlaybackFinished); the completed
    /// listen is the later truth, so every future ask must restart the album, not
    /// resurrect the stale 45s entry forever.
    /// </summary>
    [Fact]
    public async Task NaturalFinishAfterStop_ClearsStoredPosition_NoResurrection()
    {
        (MusicAlbum Album, List<BaseItem> Tracks) album = TestHelpers.SetupDeepResumeAlbum(
            _fx, 5, albumName: "Resurrection Album");
        (string deviceId, SessionInfo session, Entities.User user) = Arrange(album);

        await CreateHandler().HandleAsync(
            TestHelpers.CreatePlayAlbumIntentRequest("resurrection album"),
            TestHelpers.CreateTestContext(deviceId), user, session, CancellationToken.None);
        string trackToken = album.Tracks[0].Id.ToString();
        var started = new PlaybackStartedEventHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LoggerFactory, _fx.LibraryManager.Object, _queueManager);
        var stopped = new PlaybackStoppedEventHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LoggerFactory, _queueManager,
            _fx.LibraryManager.Object, _fx.UserManager.Object, _fx.UserDataManager.Object);
        await started.HandleAsync(
            TestHelpers.CreateAudioPlayerEventRequest("AudioPlayer.PlaybackStarted", trackToken),
            TestHelpers.CreateTestContext(deviceId), user, session, CancellationToken.None);
        await stopped.HandleAsync(
            TestHelpers.CreateAudioPlayerEventRequest("AudioPlayer.PlaybackStopped", trackToken, StopOffsetMs),
            TestHelpers.CreateTestContext(deviceId), user, session, CancellationToken.None);
        Assert.Equal(StopOffsetTicks, _queueManager.GetStoredPositionTicks(deviceId, trackToken));

        // A later session resumes, then the track is heard to its end (the 4-minute
        // fixture runtime). The finish must clear the stored 45s entry.
        SessionInfo resumeSession = TestHelpers.CreateDeviceTestSession(_fx.SessionManager, _fx.LoggerFactory, deviceId);
        SkillResponse resume = await CreateHandler().HandleAsync(
            TestHelpers.CreatePlayAlbumIntentRequest("resurrection album"),
            TestHelpers.CreateTestContext(deviceId), user, resumeSession, CancellationToken.None);
        try
        {
            AudioPlayerPlayDirective resumeDirective = TestHelpers.GetRequiredPlayDirective(resume);
            string resumedToken = resumeDirective.AudioItem.Stream.Token;
            await started.HandleAsync(
                TestHelpers.CreateAudioPlayerEventRequest("AudioPlayer.PlaybackStarted", resumedToken),
                TestHelpers.CreateTestContext(deviceId), user, resumeSession, CancellationToken.None);
            var finished = new PlaybackFinishedEventHandler(
                _fx.SessionManager.Object, _fx.Config, _fx.LoggerFactory, _queueManager, _fx.LibraryManager.Object);
            await finished.HandleAsync(
                TestHelpers.CreateAudioPlayerEventRequest("AudioPlayer.PlaybackFinished", resumedToken, 240_000),
                TestHelpers.CreateTestContext(deviceId), user, resumeSession, CancellationToken.None);

            Assert.Null(_queueManager.GetStoredPositionTicks(deviceId, trackToken));

            // And the re-ask restarts the album from track 1 at 0, not at the
            // stale 45s.
            SessionInfo reAskSession = TestHelpers.CreateDeviceTestSession(_fx.SessionManager, _fx.LoggerFactory, deviceId);
            SkillResponse reAsk = await CreateHandler().HandleAsync(
                TestHelpers.CreatePlayAlbumIntentRequest("resurrection album"),
                TestHelpers.CreateTestContext(deviceId), user, reAskSession, CancellationToken.None);
            AssertLaunch(TestHelpers.GetRequiredPlayDirective(reAsk), album.Tracks[0], 0);
        }
        finally
        {
            QueueContinuationStore.Remove(resumeSession.UserId, deviceId);
        }
    }

    /// <summary>
    /// Code-review round 1, the album valve: the write-loss shape (the position
    /// lives ONLY in ItemPositions; UserData carries nothing at all, so the
    /// IsPlayed/IsResumable probes miss) on a track BEYOND the initial page must
    /// still reach the deep fetch: the device's stored-position valve releases it,
    /// the book head's aggregate-valve shape.
    /// </summary>
    [Fact]
    public async Task ReAsk_StoredPositionOnlyBeyondPage_ValveReleasesDeepFetch()
    {
        (MusicAlbum Album, List<BaseItem> Tracks) album = TestHelpers.SetupDeepResumeAlbum(
            _fx, 26, albumName: "Write Loss Album");
        (string deviceId, SessionInfo session, Entities.User user) = Arrange(album);

        // No UserData anywhere (write loss), the position only on track 21.
        _queueManager.RecordItemPosition(deviceId, album.Tracks[21].Id.ToString(), StopOffsetTicks);

        SessionInfo reAskSession = TestHelpers.CreateDeviceTestSession(_fx.SessionManager, _fx.LoggerFactory, deviceId);
        try
        {
            SkillResponse reAsk = await CreateHandler().HandleAsync(
                TestHelpers.CreatePlayAlbumIntentRequest("write loss album"),
                TestHelpers.CreateTestContext(deviceId), user, reAskSession, CancellationToken.None);

            AssertLaunch(TestHelpers.GetRequiredPlayDirective(reAsk), album.Tracks[21], StopOffsetMs);
        }
        finally
        {
            QueueContinuationStore.Remove(reAskSession.UserId, deviceId);
        }
    }

    /// <summary>
    /// Code-review round 1, the JF-565 clamp: a stored position at or past the
    /// resume track's runtime (a stop in the final moments, or a file re-tagged
    /// shorter after the stop) restarts the track instead of launching at/past
    /// EOF. The fixture tracks run 4 minutes; the stored 5-minute position clamps
    /// to 0.
    /// </summary>
    [Fact]
    public async Task ReAsk_StoredPositionPastRuntime_ClampsToTrackStart()
    {
        (MusicAlbum Album, List<BaseItem> Tracks) album = TestHelpers.SetupDeepResumeAlbum(
            _fx, 5, albumName: "Clamp Album");
        (string deviceId, SessionInfo session, Entities.User user) = Arrange(album);

        _queueManager.RecordItemPosition(deviceId, album.Tracks[0].Id.ToString(), TimeSpan.FromMinutes(5).Ticks);

        SessionInfo reAskSession = TestHelpers.CreateDeviceTestSession(_fx.SessionManager, _fx.LoggerFactory, deviceId);
        try
        {
            SkillResponse reAsk = await CreateHandler().HandleAsync(
                TestHelpers.CreatePlayAlbumIntentRequest("clamp album"),
                TestHelpers.CreateTestContext(deviceId), user, reAskSession, CancellationToken.None);

            AssertLaunch(TestHelpers.GetRequiredPlayDirective(reAsk), album.Tracks[0], 0);
        }
        finally
        {
            QueueContinuationStore.Remove(reAskSession.UserId, deviceId);
        }
    }
}
