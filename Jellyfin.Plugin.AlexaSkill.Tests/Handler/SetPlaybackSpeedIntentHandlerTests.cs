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
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-636 facts for the SetPlaybackSpeed handler: the slot elicit, the
/// no-media Tell, the mid-play re-launch position carry (stream offset scaled
/// by the launch scope's rate, base composed, converted back into the new
/// stream's ?start=), rate cycling from the ACTIVE scope rate, the standing
/// preference write, and the JF-632 VideoApp-medium honest refusal.
/// </summary>
[Collection("Plugin")]
public class SetPlaybackSpeedIntentHandlerTests : PluginTestBase, IDisposable
{
    private const string DeviceId = "speed-tests-device";

    private readonly Mock<ISessionManager> _sessionManagerMock = new();
    private readonly Mock<ILibraryManager> _libraryManagerMock = new();
    private readonly Mock<MediaBrowser.Controller.Library.IUserManager> _userManagerMock = new();
    private readonly Mock<MediaBrowser.Controller.Library.IUserDataManager> _userDataManagerMock = new();
    private readonly PluginConfiguration _config = new() { StreamProxyEnabled = false };
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(b => { });
    private readonly DeviceQueueManager _queueManager;

    public SetPlaybackSpeedIntentHandlerTests()
    {
        TestHelpers.SetServerAddress(_config, "https://test.example.com");
        _queueManager = TestHelpers.CreateDeviceQueueManager(
            "setplaybackspeed", _loggerFactory.CreateLogger<DeviceQueueManager>());
    }

    public void Dispose()
    {
        _queueManager.Dispose();
        GC.SuppressFinalize(this);
    }

    private SetPlaybackSpeedIntentHandler CreateHandler()
        => new(
            _sessionManagerMock.Object,
            _config,
            _loggerFactory,
            _libraryManagerMock.Object,
            _queueManager);

    private static IntentRequest CreateIntentRequest(Slot? speedSlot = null, string locale = "it-IT")
    {
        var intent = new Intent { Name = IntentNames.SetPlaybackSpeed };
        intent.Slots = new Dictionary<string, Slot>();
        if (speedSlot != null)
        {
            intent.Slots[IntentNames.Slots.Speed] = speedSlot;
        }

        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req", DialogState = "COMPLETED" };
    }

    /// <summary>
    /// The rate slot: the authority's canonical echoes the raw value, so the id is
    /// the whole payload and the id is the graph trigger. JF-653 hoisted the ER
    /// graph to TestHelpers.ResolvedSlot (which triggers on the canonical, hence
    /// the nulling).
    /// </summary>
    private static Slot RateSlot(string value, string? id = null)
        => TestHelpers.ResolvedSlot(
            value,
            id == null ? null : value,
            slotName: IntentNames.Slots.Speed,
            id: id);

    private Context CreatePlayingContext(BaseItem item, long offsetMs)
    {
        var context = TestHelpers.CreateTestContext(DeviceId);
        context.AudioPlayer = new PlaybackState
        {
            Token = item.Id.ToString(),
            OffsetInMilliseconds = offsetMs,
            PlayerActivity = "PLAYING"
        };
        return context;
    }

    private SessionInfo CreateSession(BaseItem? nowPlaying)
    {
        var session = TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);
        session.FullNowPlayingItem = nowPlaying;
        return session;
    }

    private static Audio CreateEpisode(int runtimeMinutes)
        => new()
        {
            Name = "Podcast episode",
            Id = Guid.NewGuid(),
            RunTimeTicks = TimeSpan.FromMinutes(runtimeMinutes).Ticks
        };

    private void SetupItemLookup(BaseItem item)
        => _libraryManagerMock.Setup(m => m.GetItemById(item.Id)).Returns(item);

    // ---- slot handling ----

    [Fact]
    public async Task MissingSlot_AsksWithMicOpen_NeverDeadMicTell()
    {
        var handler = CreateHandler();
        SessionInfo session = CreateSession(null);

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(), TestHelpers.CreateTestContext(DeviceId), TestHelpers.CreateTestUser(), session, CancellationToken.None);

        Assert.NotNull(response.Response.Directives?.FirstOrDefault(d => d.Type == "Dialog.ElicitSlot"));
        Assert.Equal(false, response.Response.ShouldEndSession);
        Assert.NotNull(response.Response.Reprompt);
    }

    [Fact]
    public async Task UnrecognizedSpeedValue_AlsoAsks()
    {
        var handler = CreateHandler();
        SessionInfo session = CreateSession(null);

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("tartaruga")), TestHelpers.CreateTestContext(DeviceId), TestHelpers.CreateTestUser(), session, CancellationToken.None);

        Assert.NotNull(response.Response.Directives?.FirstOrDefault(d => d.Type == "Dialog.ElicitSlot"));
    }

    [Fact]
    public async Task NoResolvableItem_TellsNoMediaPlaying()
    {
        var handler = CreateHandler();
        SessionInfo session = CreateSession(null);

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("più veloce", PlaybackSpeed.FasterId)),
            TestHelpers.CreateTestContext(DeviceId),
            TestHelpers.CreateTestUser(),
            session,
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        Assert.Contains("Nessun contenuto in riproduzione", SpeechText(response), StringComparison.Ordinal);
    }

    // ---- the mid-play re-launch position carry ----

    [Fact]
    public async Task DirectRate_OnRawStaticStream_SeeksTheRawContentPosition()
    {
        // Rate 1000 scope (base 0): the raw device offset IS the content position.
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLaunchBase(DeviceId, episode.Id.ToString(), 0, enqueued: false, ratePerMille: 1000);

        var handler = CreateHandler();
        Context context = CreatePlayingContext(episode, offsetMs: 10 * 60 * 1000); // 10 content minutes
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")), context, user, CreateSession(episode), CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.Contains($"/alexaskill/api/audio-speed/{episode.Id}/1500/audio.mp3", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        // Content position 10min is the INPUT seek (ticks), and the directive
        // offset is 0 (the output timeline starts at the seek point).
        Assert.Contains($"start={TimeSpan.FromMinutes(10).Ticks}", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Equal(0, directive.AudioItem.Stream.OffsetInMilliseconds);
        Assert.Equal(1500, user.PodcastSpeedPerMille);
    }

    [Fact]
    public async Task RateChange_OnAtempoStream_ComposesBaseAndRateIntoTheNewSeek()
    {
        // Listening at 1.5x from content position 20min (base 20min, rate 1500):
        // the device reports 20min of STREAM (= 30min of content covered), so the
        // content position is 20 + 30 = 50min and the re-launch seeks THERE.
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLaunchBase(
            DeviceId, episode.Id.ToString(), 20 * 60 * 1000, enqueued: false, ratePerMille: 1500);

        var handler = CreateHandler();
        Context context = CreatePlayingContext(episode, offsetMs: 20 * 60 * 1000);
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("doppia velocità", "2000")), context, user, CreateSession(episode), CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.Contains($"/alexaskill/api/audio-speed/{episode.Id}/2000/audio.mp3", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Contains($"start={TimeSpan.FromMinutes(50).Ticks}", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Faster_CyclesFromTheActiveScopeRate_NotTheStandingPreference()
    {
        // Scope rate 1500; standing preference 750 (stale): a "faster" steps the
        // ACTIVE rate (1500 -> 1750), not the preference.
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLaunchBase(DeviceId, episode.Id.ToString(), 0, enqueued: false, ratePerMille: 1500);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();
        user.PodcastSpeedPerMille = 750;

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("più veloce", PlaybackSpeed.FasterId)),
            CreatePlayingContext(episode, offsetMs: 60_000),
            user,
            CreateSession(episode),
            CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.Contains($"/alexaskill/api/audio-speed/{episode.Id}/1750/audio.mp3", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Equal(1750, user.PodcastSpeedPerMille);
    }

    [Fact]
    public async Task Slower_AtBottomRate_StaysClampedAndSpeaksNormal()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLaunchBase(DeviceId, episode.Id.ToString(), 0, enqueued: false, ratePerMille: 750);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("più lentamente", PlaybackSpeed.SlowerId)),
            CreatePlayingContext(episode, offsetMs: 60_000),
            user,
            CreateSession(episode),
            CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        // 750 - 1 step clamps at 750; rate 1000+750-ladder bottom is 750.
        Assert.Contains($"/alexaskill/api/audio-speed/{episode.Id}/750/audio.mp3", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Faster_WithNoScopeRate_SeedsFromTheStandingPreference()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();
        user.PodcastSpeedPerMille = 1500;

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("più veloce", PlaybackSpeed.FasterId)),
            CreatePlayingContext(episode, offsetMs: 60_000),
            user,
            CreateSession(episode),
            CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.Contains($"/alexaskill/api/audio-speed/{episode.Id}/1750/audio.mp3", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NormalSpeed_LaunchesThePlainStreamAndPersistsThePreference()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLaunchBase(DeviceId, episode.Id.ToString(), 0, enqueued: false, ratePerMille: 1500);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();
        user.PodcastSpeedPerMille = 1500;

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("velocità normale", "1000")),
            CreatePlayingContext(episode, offsetMs: 5 * 60 * 1000),
            user,
            CreateSession(episode),
            CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        // Rate 1000 never rides the speed endpoint: the codec-routed/static URL.
        Assert.DoesNotContain("audio-speed", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        Assert.Contains($"/Audio/{episode.Id}/stream", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
        // The 1.5x stream's 5:00 of stream offset covered 7:30 of content, and the
        // static directive carries the CONTENT position.
        Assert.Equal((int)TimeSpan.FromMinutes(7.5).TotalMilliseconds, directive.AudioItem.Stream.OffsetInMilliseconds);
        Assert.Equal(1000, user.PodcastSpeedPerMille);
    }

    [Fact]
    public async Task ConfirmSpeech_NamesTheRate()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        var handler = CreateHandler();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            CreatePlayingContext(episode, offsetMs: 0),
            TestHelpers.CreateTestUser(),
            CreateSession(episode),
            CancellationToken.None);

        Assert.Contains("Velocità uno e mezzo", SpeechText(response), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PositionAtOrBeyondRuntime_FailClosedClampRestartsFromZero()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLaunchBase(DeviceId, episode.Id.ToString(), 0, enqueued: false, ratePerMille: 1000);

        var handler = CreateHandler();
        Context context = CreatePlayingContext(episode, offsetMs: 61 * 60 * 1000); // past the runtime

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")), context, TestHelpers.CreateTestUser(), CreateSession(episode), CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.DoesNotContain("start=", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    // ---- the JF-632 VideoApp-medium refusal ----

    [Fact]
    public async Task VideoAppRoutedLedger_RefusesHonestlyInsteadOfReLaunching()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            CreatePlayingContext(episode, offsetMs: 60_000),
            user,
            CreateSession(episode),
            CancellationToken.None);

        // No re-launch directive: the refusal carries AudioPlayer.Stop (the
        // JF-564/JF-632 shape) and the honest line.
        Assert.Null(TestHelpers.GetPlayDirective(response));
        TestHelpers.AssertHasAudioPlayerStopDirective(response);
        Assert.Contains("non posso cambiare la velocità", SpeechText(response), StringComparison.Ordinal);
        Assert.Null(user.PodcastSpeedPerMille);
    }

    /// <summary>
    /// JF-636 review: an audiobook (the multi-chapter concat HLS timeline, also on
    /// the flat-AudioPlayer path when NativeControlsForBooks is off) refuses with a
    /// plain Tell: the item-keyed atempo re-launch cannot span the concat timeline,
    /// and the legitimately playing book must NOT be stopped for the refusal.
    /// </summary>
    [Fact]
    public async Task AudiobookItem_RefusesWithPlainTell_WithoutStoppingPlayback()
    {
        var book = new MediaBrowser.Controller.Entities.AudioBook
        {
            Name = "Long book",
            Id = Guid.NewGuid(),
            RunTimeTicks = TimeSpan.FromHours(8).Ticks
        };
        SetupItemLookup(book);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            CreatePlayingContext(book, offsetMs: 60_000),
            user,
            CreateSession(book),
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        Assert.Null(response.Response.Directives?.FirstOrDefault(d => d.Type == "AudioPlayer.Stop"));
        Assert.Contains("audiolibri", SpeechText(response), StringComparison.Ordinal);
        Assert.Null(user.PodcastSpeedPerMille);
    }

    /// <summary>
    /// JF-789 step 3 red proof, the speed family's flip: the resolver's unbounded
    /// tail answered a DAYS-OLD VideoApp-routed ledger entry before the medium
    /// gate ran, so "speed" on an idle device spoke the video refusal
    /// (CannotChangeSpeedOverVideo) about a playback that ended days ago. The
    /// bounded tail answers null first, so the honest no-media tell speaks. RED
    /// on the pre-JF-789 tree: the refusal answered.
    /// </summary>
    [Fact]
    public async Task DaysOldVideoAppLedger_NoMediaInsteadOfVideoRefusal_JF789()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);
        TestHelpers.BackdateLastPlayedStamp(_queueManager, DeviceId, TimeSpan.FromDays(3));

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            TestHelpers.CreateTestContext(DeviceId),
            user,
            CreateSession(null),
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        Assert.Contains("Nessun contenuto in riproduzione", SpeechText(response), StringComparison.Ordinal);
        Assert.DoesNotContain("non posso cambiare la velocità", SpeechText(response), StringComparison.Ordinal);
        Assert.Null(user.PodcastSpeedPerMille);
    }

    // ---- the JF-891 stale-residue bound (the JF-890 mirror) ----

    /// <summary>
    /// THE JF-891 regression pin (the JF-890 mirror, live corr class 847bcda6):
    /// a fresh one-shot speed ask with NOTHING playing, the context reporting
    /// playerActivity=STOPPED over the VIDEO token frozen at the last stop, an
    /// empty session, and the VideoApp-routed movie ledger still within the
    /// recency window. The item resolver answers the movie and the belt answers
    /// the Video medium, so the pre-JF-891 code spoke the video refusal
    /// (CannotChangeSpeedOverVideo) about a playback that ended long ago; the
    /// honest answer is the no-media tell, as a PLAIN Tell (no Stop directive,
    /// nothing corroborated is playing), and no preference write may happen.
    /// </summary>
    [Fact]
    public async Task StaleStoppedVideoToken_EmptySession_NoMediaInsteadOfVideoRefusal_JF891()
    {
        var movie = TestHelpers.CreateMovie("Sunny Dancer");
        SetupItemLookup(movie);
        _queueManager.RecordLastPlayed(DeviceId, movie.Id.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            TestHelpers.CreateContextWithToken(movie.Id.ToString(), DeviceId, "STOPPED"),
            user,
            CreateSession(null),
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        Assert.Null(response.Response.Directives?.FirstOrDefault(d => d.Type == "AudioPlayer.Stop"));
        Assert.Contains("Nessun contenuto in riproduzione", SpeechText(response), StringComparison.Ordinal);
        Assert.DoesNotContain("non posso cambiare la velocità", SpeechText(response), StringComparison.Ordinal);
        Assert.Null(user.PodcastSpeedPerMille);
    }

    /// <summary>
    /// Guard b (the JF-890 active bound): the SAME video shape with the device
    /// reporting PLAYING keeps the honest video refusal (speed during active
    /// video still refuses; the JF-891 bound only ever disarms the stale shape).
    /// The empty session isolates the activity leg of the corroboration.
    /// </summary>
    [Fact]
    public async Task ActiveVideoPlaying_EmptySession_StillRefuses_JF891()
    {
        var movie = TestHelpers.CreateMovie("Active Movie");
        SetupItemLookup(movie);
        _queueManager.RecordLastPlayed(DeviceId, movie.Id.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            TestHelpers.CreateContextWithToken(movie.Id.ToString(), DeviceId, "PLAYING"),
            user,
            CreateSession(null),
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        TestHelpers.AssertHasAudioPlayerStopDirective(response);
        Assert.Contains("non posso cambiare la velocità", SpeechText(response), StringComparison.Ordinal);
        Assert.DoesNotContain("Nessun contenuto in riproduzione", SpeechText(response), StringComparison.Ordinal);
        Assert.Null(user.PodcastSpeedPerMille);
    }

    /// <summary>
    /// The JF-868 parity boundary of the JF-891 bound: an explicit STOPPED report
    /// does NOT disarm the refusal when the session still holds the item, because
    /// during ACTIVE VideoApp playback the common device shape IS a bare STOPPED
    /// (JF-868) and the held item is the VideoApp evidence leg.
    /// </summary>
    [Fact]
    public async Task HaltedReportSessionHoldsVideo_StillRefuses_JF891()
    {
        var movie = TestHelpers.CreateMovie("Held Movie");
        SetupItemLookup(movie);
        _queueManager.RecordLastPlayed(DeviceId, movie.Id.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            TestHelpers.CreateContextWithToken(movie.Id.ToString(), DeviceId, "STOPPED"),
            user,
            CreateSession(movie),
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        TestHelpers.AssertHasAudioPlayerStopDirective(response);
        Assert.Contains("non posso cambiare la velocità", SpeechText(response), StringComparison.Ordinal);
        Assert.Null(user.PodcastSpeedPerMille);
    }

    /// <summary>
    /// The seek-mode arm of the JF-891 stale shape: the ledger entry is a SONG
    /// recorded on the VideoApp route (the seek-mode belt hole: the classifier's
    /// token-ownership arm answers Audio and only the belt re-classifies to
    /// VideoAppAudio), the device reports STOPPED, the session is empty. The
    /// same staleness bound must hold on this arm: the no-media tell, never the
    /// video refusal, no re-launch. Observable-outcome pin only: the Audio
    /// arm's JF-655 gate answers the same Tell on this shape, so the belt's
    /// VideoAppAudio re-classification itself is not what this fact isolates.
    /// </summary>
    [Fact]
    public async Task StaleStoppedSeekModeToken_EmptySession_NoMediaInsteadOfVideoRefusal_JF891()
    {
        Audio seekSong = CreateEpisode(60);
        SetupItemLookup(seekSong);
        _queueManager.RecordLastPlayed(DeviceId, seekSong.Id.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            TestHelpers.CreateContextWithToken(seekSong.Id.ToString(), DeviceId, "STOPPED"),
            user,
            CreateSession(null),
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        Assert.Null(response.Response.Directives?.FirstOrDefault(d => d.Type == "AudioPlayer.Stop"));
        Assert.Contains("Nessun contenuto in riproduzione", SpeechText(response), StringComparison.Ordinal);
        Assert.DoesNotContain("non posso cambiare la velocità", SpeechText(response), StringComparison.Ordinal);
        Assert.Null(user.PodcastSpeedPerMille);
    }

    // ---- the JF-655 active-playback gate ----

    /// <summary>
    /// The e2e row's shape (live finding 2026-09-27): an Audio-routed last-played
    /// ledger entry from long ago makes the medium resolver answer Audio, but
    /// nothing is playing (no PlaybackStarted flag, no PLAYING context report, no
    /// session evidence). The re-launch must NOT fire; the honest no-media Tell
    /// answers, and the standing-rate preference stays untouched.
    /// </summary>
    [Fact]
    public async Task StaleAudioLedger_NoActiveSignal_TellsNoMediaInsteadOfReLaunching()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.Audio);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            TestHelpers.CreateTestContext(DeviceId), // cold: no AudioPlayer block
            user,
            CreateSession(null), // no session now-playing evidence
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        Assert.Contains("Nessun contenuto in riproduzione", SpeechText(response), StringComparison.Ordinal);
        Assert.Null(user.PodcastSpeedPerMille);
    }

    /// <summary>
    /// The genuinely-playing shape through the event-owned arm: the ledger says
    /// Audio and the device's PlaybackStarted flag is set (no PLAYING context
    /// report needed). The JF-636 re-launch applies.
    /// </summary>
    [Fact]
    public async Task StaleAudioLedger_EventActiveFlagSet_ReLaunchesAtTheRate()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.Audio);
        _queueManager.MarkAudioPlaybackStarted(DeviceId);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            TestHelpers.CreateTestContext(DeviceId),
            user,
            CreateSession(null),
            CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.Contains($"/alexaskill/api/audio-speed/{episode.Id}/1500/audio.mp3", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    /// <summary>
    /// The platform-report arm: the request context itself reports PLAYING, which
    /// is current evidence even with the event flag clear (a fresh process mid-play
    /// has the context report before any event lands).
    /// </summary>
    [Fact]
    public async Task StaleAudioLedger_PlayingContextReport_ReLaunchesAtTheRate()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.Audio);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            CreatePlayingContext(episode, offsetMs: 0),
            user,
            CreateSession(episode),
            CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.Contains($"/alexaskill/api/audio-speed/{episode.Id}/1500/audio.mp3", directive.AudioItem.Stream.Url, StringComparison.Ordinal);
    }

    /// <summary>
    /// The VideoApp refusal ignores the active flag by design: those launches emit
    /// no events, so no flag can exist for them; the honest refusal stands even
    /// with a (here artificial) flag set.
    /// </summary>
    [Fact]
    public async Task VideoAppRoutedLedger_ActiveFlagSet_StillRefuses()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.VideoApp);
        _queueManager.MarkAudioPlaybackStarted(DeviceId);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            CreatePlayingContext(episode, offsetMs: 60_000),
            user,
            CreateSession(episode),
            CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        TestHelpers.AssertHasAudioPlayerStopDirective(response);
        Assert.Contains("non posso cambiare la velocità", SpeechText(response), StringComparison.Ordinal);
    }

    /// <summary>
    /// The coordinator review's SAME-ITEM displacement pin, the exact live shape:
    /// the JF-636 speed re-launch replaces the stream of the item that is playing,
    /// and Amazon can deliver PlaybackStarted(new) BEFORE the displaced old
    /// stream's PlaybackStopped. The re-launch's directive mints a launch
    /// generation into its stream token (item identity alone cannot tell the two
    /// streams apart), so the late OLD stop classifies as displacement and the
    /// active-audio flag survives: a follow-up speed ask still applies instead of
    /// answering the false no-media Tell while audio plays.
    /// </summary>
    [Fact]
    public async Task SpeedRelaunch_LateOldStreamStopAfterNewStart_KeepsFlagActive()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.Audio);
        _queueManager.RecordLaunchBase(DeviceId, episode.Id.ToString(), 0, enqueued: false, ratePerMille: 1000);

        // The playing first-generation stream: a bare token, started for real.
        var startHandler = new PlaybackStartedEventHandler(
            _sessionManagerMock.Object, _config, _loggerFactory, _libraryManagerMock.Object, _queueManager);
        Context deviceContext = TestHelpers.CreateTestContext(DeviceId);
        SessionInfo eventSession = CreateSession(null);
        eventSession.PlayState = new MediaBrowser.Model.Session.PlayerStateInfo();
        await startHandler.HandleAsync(
            new AudioPlayerRequest { Type = "AudioPlayer.PlaybackStarted", Token = episode.Id.ToString() },
            deviceContext, TestHelpers.CreateTestUser(), eventSession, CancellationToken.None);
        Assert.True(_queueManager.IsAudioPlaybackActive(DeviceId));

        // The speed re-launch (same item, playing context): mints a NEW generation.
        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            CreatePlayingContext(episode, offsetMs: 60_000),
            TestHelpers.CreateTestUser(),
            CreateSession(episode),
            CancellationToken.None);
        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        string relaunchedToken = directive.AudioItem.Stream.Token;
        Assert.NotEqual(episode.Id.ToString(), relaunchedToken);
        Assert.True(StreamTokenCodec.TryGetItemId(relaunchedToken, out Guid relaunchedItem));
        Assert.Equal(episode.Id, relaunchedItem);
        Assert.True(StreamTokenCodec.TryGetLaunchGeneration(relaunchedToken, out _));

        // The inverted delivery order: Started(new) processed, THEN the displaced
        // OLD stream's bare stop arrives.
        await startHandler.HandleAsync(
            new AudioPlayerRequest { Type = "AudioPlayer.PlaybackStarted", Token = relaunchedToken },
            deviceContext, TestHelpers.CreateTestUser(), eventSession, CancellationToken.None);

        var stopHandler = new PlaybackStoppedEventHandler(
            _sessionManagerMock.Object, _config, _loggerFactory, _queueManager,
            _libraryManagerMock.Object, _userManagerMock.Object, _userDataManagerMock.Object);
        await stopHandler.HandleAsync(
            new AudioPlayerRequest { Type = "AudioPlayer.PlaybackStopped", Token = episode.Id.ToString() },
            deviceContext, TestHelpers.CreateTestUser(), eventSession, CancellationToken.None);

        Assert.True(_queueManager.IsAudioPlaybackActive(DeviceId));
    }

    /// <summary>
    /// The context arm of the mint gate (round-3 finding 2): a re-launch admitted
    /// via the request's own PLAYING report alone (the plugin-restart shape: the
    /// in-memory flag boots clear while the Echo still plays) MINTS the generation,
    /// because the mint gate now accepts exactly the evidence the re-launch gate
    /// accepts. The pre-round-3 shape (bare token on this evidence) was the
    /// misclassification surviving a plugin restart.
    /// </summary>
    [Fact]
    public async Task PlayingContextReport_FlagClear_SpeedDirective_MintsGeneration()
    {
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.Audio);

        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
            CreatePlayingContext(episode, offsetMs: 60_000),
            TestHelpers.CreateTestUser(),
            CreateSession(episode),
            CancellationToken.None);

        AudioPlayerPlayDirective? directive = TestHelpers.GetPlayDirective(response);
        Assert.NotNull(directive);
        Assert.NotEqual(episode.Id.ToString(), directive.AudioItem.Stream.Token);
        Assert.True(StreamTokenCodec.TryGetItemId(directive.AudioItem.Stream.Token, out Guid mintedItem));
        Assert.Equal(episode.Id, mintedItem);
    }

    // JF-1018 (consult change 6) note for the coverage reader: the
    // UNCONDITIONAL speed-launch generation mint (the chokepoint's
    // WithLaunchGeneration on every rate != 1000 directive) is pinned where
    // it is OBSERVABLE, on the launch sites that admit a speed launch with
    // the JF-655 active-evidence gate CLOSED (the TvNextUp standing-rate
    // fresh launch, the JF-1016 device-round-1 replay shape). Through THIS
    // handler the gate is open by construction (the JF-789 refusal demands
    // the same active signal the conditional mint reads), so every directive
    // here already carried a generation before JF-1018 and the
    // unconditional mint changes nothing observable.

    private static string SpeechText(SkillResponse response)
        => (response.Response.OutputSpeech as PlainTextOutputSpeech)?.Text ?? string.Empty;

    // ---- the JF-693 empty-secret refusal (residuals 2 + 4) ----

    /// <summary>
    /// JF-693, reshaped by JF-699 item 1: the atempo re-launch URL is ALWAYS
    /// token-gated, so with an empty StreamTokenSecret the JF-687 chokepoint refuses
    /// the launch by THROWING the typed exception (RequestPipeline translates it into
    /// the localized configuration Tell; the handler tail never runs). The standing-
    /// rate preference is therefore not persisted for a re-launch that will not
    /// happen, and no success speech can exist (there is no response at all from the
    /// handler).
    /// </summary>
    [Fact]
    public async Task EmptyStreamTokenSecret_Refuses_NoPersist()
    {
        _config.StreamTokenSecret = string.Empty;
        Audio episode = CreateEpisode(60);
        SetupItemLookup(episode);
        _queueManager.RecordLastPlayed(DeviceId, episode.Id.ToString(), DeviceQueueManager.LaunchRoute.Audio);
        _queueManager.MarkAudioPlaybackStarted(DeviceId);

        var handler = CreateHandler();
        var user = TestHelpers.CreateTestUser();

        await Assert.ThrowsAsync<StreamTokenNotConfiguredException>(
            () => handler.HandleAsync(
                CreateIntentRequest(RateSlot("uno e mezzo", "1500")),
                CreatePlayingContext(episode, offsetMs: 60_000),
                user,
                CreateSession(episode),
                CancellationToken.None));

        Assert.Null(user.PodcastSpeedPerMille);
    }
}
