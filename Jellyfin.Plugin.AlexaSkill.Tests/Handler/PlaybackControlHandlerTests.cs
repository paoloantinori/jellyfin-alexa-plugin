using System;
using System.Threading;
using System.Threading.Tasks;
using global::Alexa.NET;
using global::Alexa.NET.Request;
using global::Alexa.NET.Request.Type;
using global::Alexa.NET.Response;
using global::Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Alexa.NET.Assertions;
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// Tests for pause/stop/cancel handlers.
/// Regression guards for:
/// - AudioPlayer.Stop directive must be present on ALL paths (stop, cancel, pause)
/// - ShouldEndSession must be true on all paths EXCEPT pause with PauseKeepsSession on
///   (JF-482 experiment: audio still stops, only the session stays open)
/// - No OutputSpeech on pause with the flag OFF (speech can make the device ignore
///   the Stop directive); with the flag ON the response deliberately speaks a
///   minimal pause word and carries a reprompt (JF-488: the silent open session
///   was closed by the platform with EXCEEDED_MAX_REPROMPTS)
/// - AudioPlayer.Play responses must use ShouldEndSession=true
/// </summary>
[Collection("Plugin")]
public class PlaybackControlHandlerTests : PluginTestBase
{
    private readonly Mock<ISessionManager> _sessionManagerMock;
    private readonly PluginConfiguration _config;
    private readonly ILoggerFactory _loggerFactory;

    public PlaybackControlHandlerTests()
    {
        _sessionManagerMock = new Mock<ISessionManager>();
        _config = new PluginConfiguration();
        _loggerFactory = LoggerFactory.Create(b => { });
    }

    private SessionInfo CreateSession() => TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);

    [Theory]
    [InlineData("AMAZON.PauseIntent", true)]
    [InlineData("AMAZON.StopIntent", true)]
    [InlineData("AMAZON.CancelIntent", true)]
    [InlineData("AMAZON.ResumeIntent", false)]
    public void PauseIntentHandler_CanHandle_ReturnsExpected(string intentName, bool expected)
    {
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        var request = new IntentRequest { Intent = new Intent { Name = intentName } };

        Assert.Equal(expected, handler.CanHandle(request));
    }

    [Fact]
    public void PauseIntentHandler_CanHandle_HardwarePauseButton()
    {
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        // PlaybackControllerRequest.PlaybackRequestType is read-only; deserialize from JSON
        var json = @"{""requestId"":""test"",""type"":""PlaybackController.PauseCommandIssued"",""timestamp"":""2024-01-01T00:00:00Z"",""locale"":""en-US"",""playbackRequestMethod"":""PAUSE""}";
        var request = JsonConvert.DeserializeObject<PlaybackControllerRequest>(json);

        Assert.NotNull(request);
        Assert.True(handler.CanHandle(request));
    }

    // === Regression: all paths must include AudioPlayer.Stop directive ===

    [Fact]
    public async Task PauseIntentHandler_Pause_ReturnsAudioPlayerStopDirective()
    {
        // Flag-off pinned explicitly since the JF-488 default flip (the fresh-config
        // default is now true); the flag-on pause shape has its own tests below.
        _config.PauseKeepsSession = false;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.NotNull(response);
        AssertHasAudioPlayerStopDirective(response);
        Assert.True(response.Response.ShouldEndSession);
        Assert.Null(response.Response.OutputSpeech);
    }

    [Fact]
    public async Task PauseIntentHandler_Stop_ReturnsAudioPlayerStopDirective()
    {
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.StopIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.NotNull(response);
        AssertHasAudioPlayerStopDirective(response);
        Assert.True(response.Response.ShouldEndSession);
        Assert.Null(response.Response.OutputSpeech);
        Assert.Null(response.Response.Card);
    }

    [Fact]
    public async Task PauseIntentHandler_Cancel_ReturnsAudioPlayerStopDirective()
    {
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.CancelIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.NotNull(response);
        AssertHasAudioPlayerStopDirective(response);
        Assert.True(response.Response.ShouldEndSession);
        Assert.Null(response.Response.OutputSpeech);
        Assert.Null(response.Response.Card);
    }

    // === Regression: pause must never include OutputSpeech when the flag is off ===

    [Fact]
    public async Task PauseIntentHandler_Pause_FlagOff_NeverIncludesOutputSpeech()
    {
        _config.PauseKeepsSession = false;
        _config.SeekEnabled = true;
        _config.PauseAnnouncePosition = true;
        TestHelpers.EnsurePluginInstance(
            _config, _loggerFactory,
            c => { c.SeekEnabled = true; c.PauseAnnouncePosition = true; },
            "pause-no-speech-test");

        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var session = CreateSession();
        session.FullNowPlayingItem = new MediaBrowser.Controller.Entities.Audio.Audio
        {
            Name = "Test Song",
            Id = Guid.NewGuid(),
            RunTimeTicks = 180 * TimeSpan.TicksPerSecond
        };

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            session, CancellationToken.None);

        // OutputSpeech must be null with the flag off; speaking causes the Echo to ignore the Stop directive
        Assert.Null(response.Response.OutputSpeech);
        Assert.Null(response.Response.Reprompt);
        Assert.True(response.Response.ShouldEndSession);
        AssertHasAudioPlayerStopDirective(response);
    }

    // === Regression: position card only when both seek + announce enabled ===

    [Fact]
    public async Task PauseIntentHandler_Pause_PositionCard_WhenSeekAndAnnounceEnabled()
    {
        _config.SeekEnabled = true;
        _config.PauseAnnouncePosition = true;
        TestHelpers.EnsurePluginInstance(
            _config, _loggerFactory,
            c => { c.SeekEnabled = true; c.PauseAnnouncePosition = true; },
            "pause-card-test");

        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var session = CreateSession();
        session.FullNowPlayingItem = new MediaBrowser.Controller.Entities.Audio.Audio
        {
            Name = "Test Song",
            Id = Guid.NewGuid(),
            RunTimeTicks = 180 * TimeSpan.TicksPerSecond
        };
        // BuildPositionDisplay uses NowPlayingItem.RunTimeTicks and PlayState.PositionTicks
        session.NowPlayingItem = new MediaBrowser.Model.Dto.BaseItemDto
        {
            Name = "Test Song",
            RunTimeTicks = 180 * TimeSpan.TicksPerSecond
        };
        session.PlayState = new PlayerStateInfo
        {
            PositionTicks = 30 * TimeSpan.TicksPerSecond
        };

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            session, CancellationToken.None);

        Assert.NotNull(response.Response.Card);
        Assert.IsType<StandardCard>(response.Response.Card);
        var card = (StandardCard)response.Response.Card;
        Assert.Equal("Test Song", card.Title);
        Assert.Contains("30 second", card.Content);
    }

    [Fact]
    public async Task PauseIntentHandler_Pause_NoCard_WhenAnnouncePositionOff()
    {
        _config.SeekEnabled = true;
        _config.PauseAnnouncePosition = false;
        TestHelpers.EnsurePluginInstance(
            _config, _loggerFactory,
            c => { c.SeekEnabled = true; c.PauseAnnouncePosition = false; },
            "pause-announce-off-test");

        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var session = CreateSession();
        session.FullNowPlayingItem = new MediaBrowser.Controller.Entities.Audio.Audio
        {
            Name = "Test Song",
            Id = Guid.NewGuid(),
            RunTimeTicks = 180 * TimeSpan.TicksPerSecond
        };

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            session, CancellationToken.None);

        Assert.Null(response.Response.Card);
    }

    [Fact]
    public async Task PauseIntentHandler_Pause_NoCard_WhenNoNowPlayingItem()
    {
        _config.SeekEnabled = true;
        _config.PauseAnnouncePosition = true;
        TestHelpers.EnsurePluginInstance(
            _config, _loggerFactory,
            c => { c.SeekEnabled = true; c.PauseAnnouncePosition = true; },
            "pause-no-item-test");

        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.Null(response.Response.Card);
    }

    // === Regression: ShouldEndSession=true when device already stopped ===

    [Fact]
    public async Task PauseIntentHandler_DeviceAlreadyStopped_EndsSession()
    {
        // Flag-off pinned explicitly since the JF-488 default flip (fresh-config
        // default is now true); these guards pin the flag-off pause shape.
        _config.PauseKeepsSession = false;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        var context = TestHelpers.CreateTestContext();
        context.AudioPlayer = new PlaybackState
        {
            PlayerActivity = "STOPPED",
            Token = "test-token"
        };

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            context,
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.NotNull(response);
        AssertHasAudioPlayerStopDirective(response);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public async Task PauseIntentHandler_DeviceFinished_EndsSession()
    {
        // Flag-off pinned explicitly since the JF-488 default flip (fresh-config
        // default is now true); these guards pin the flag-off pause shape.
        _config.PauseKeepsSession = false;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        var context = TestHelpers.CreateTestContext();
        context.AudioPlayer = new PlaybackState
        {
            PlayerActivity = "FINISHED",
            Token = "test-token"
        };

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            context,
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.NotNull(response);
        AssertHasAudioPlayerStopDirective(response);
        Assert.True(response.Response.ShouldEndSession);
    }

    // === BuildPauseResponse regression ===

    [Fact]
    public void BuildPauseResponse_EndsSession_WithAudioPlayerStop()
    {
        var response = BaseHandler.BuildPauseResponse();

        Assert.NotNull(response);
        Assert.True(response.Response.ShouldEndSession);
        AssertHasAudioPlayerStopDirective(response);
    }

    // === JF-482/JF-488: PauseKeepsSession experiment (default ON since 2026-09-05) ===
    // Flag off keeps today's pause response byte-identical; flag on keeps the
    // session open BUT the AudioPlayer.Stop directive must still be sent (audio
    // stops regardless of session handling). With the flag on the response also
    // speaks a minimal pause word and carries a reprompt (JF-488: the JF-482
    // device matrix saw the platform close the silent open session with
    // EXCEEDED_MAX_REPROMPTS ~8s after the response, with an error beep; whether
    // the reprompt prevents that is the unverified hypothesis under device test).
    // Stop/cancel are pinned to the session-ending behavior under BOTH flag values
    // (JF-299 covers them; the JF-482 experiment does not retest them).

    [Fact]
    public async Task PauseIntentHandler_Pause_FlagOff_ResponseIdenticalToLegacyPauseResponse()
    {
        // Flag off (the default) must be byte-identical to the pre-JF-482 pause response.
        _config.PauseKeepsSession = false;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.Equal(
            JsonConvert.SerializeObject(BaseHandler.BuildPauseResponse()),
            JsonConvert.SerializeObject(response));
    }

    [Fact]
    public async Task PauseIntentHandler_Pause_FlagOn_KeepsSessionButStopsAudio()
    {
        _config.PauseKeepsSession = true;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.NotNull(response);
        // The session stays open (the experiment's desired UX)...
        Assert.False(response.Response.ShouldEndSession);
        // ...but audio must stop regardless: the Stop directive is the invariant.
        AssertHasAudioPlayerStopDirective(response);
    }

    [Fact]
    public async Task PauseIntentHandler_Pause_FlagOn_SpeaksMinimalPauseWithoutReprompt()
    {
        // JF-872 (maintainer call 2026-10-13): the open-session pause keeps the
        // minimal speech (a chatty sentence risks masking the Stop directive)
        // and OMITS the reprompt: shouldEndSession false alone opens the ~8s
        // listen window, retiring the JF-488 spoken-reprompt hypothesis. The
        // JF-482 matrix's failing shape was neither speech NOR reprompt; this
        // keeps the speech.
        _config.PauseKeepsSession = true;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        var speech = Assert.IsType<PlainTextOutputSpeech>(response.Response.OutputSpeech);
        Assert.Equal("Paused.", speech.Text);

        Assert.Null(response.Response.Reprompt);
        Assert.False(response.Response.ShouldEndSession!.Value);
    }

    [Fact]
    public async Task PauseIntentHandler_Pause_FlagOn_LocalizesSpeech()
    {
        // The JF-488 speech follows the request locale (it-IT is the locale
        // of the JF-482 device tests); the reprompt is gone (JF-872).
        _config.PauseKeepsSession = true;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" }, Locale = "it-IT" },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        var speech = Assert.IsType<PlainTextOutputSpeech>(response.Response.OutputSpeech);
        Assert.Equal("Pausa.", speech.Text);

        Assert.Null(response.Response.Reprompt);
    }

    [Theory]
    [InlineData("AMAZON.StopIntent")]
    [InlineData("AMAZON.CancelIntent")]
    public async Task PauseIntentHandler_StopAndCancel_FlagOn_StillEndSession(string intentName)
    {
        // Stop/cancel KEEP ending the session even with the flag on: JF-299's
        // evidence covers them and the JF-482 experiment does not retest them.
        _config.PauseKeepsSession = true;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = intentName } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.NotNull(response);
        Assert.True(response.Response.ShouldEndSession);
        AssertHasAudioPlayerStopDirective(response);
    }

    [Fact]
    public void PauseKeepsSession_DefaultsToTrue()
    {
        // JF-488 device verification (2026-09-05): the matrix re-ran clean WITH the
        // reprompt (no EXCEEDED_MAX_REPROMPTS, no beep, in-skill follow-up routing,
        // exact-offset resume), so the JF-482 decision line flips the default ON.
        Assert.True(new PluginConfiguration().PauseKeepsSession);
    }

    // === JF-983 (issue #48): the hardware pause tap gets the flag-off shape ===
    // Amazon's PlaybackController contract rejects outputSpeech AND
    // shouldEndSession=false on the tap class and discards the WHOLE response
    // including the AudioPlayer.Stop directive, so the default-config tap
    // (PauseKeepsSession=true) did nothing on hardware. The tap leg fixes the
    // shape at the source; the voice path keeps the flag byte-identical.

    private static PlaybackControllerRequest CreatePauseTap()
        => new() { Type = "PlaybackController.PauseCommandIssued", Locale = "en-US" };

    [Fact]
    public async Task PauseIntentHandler_HardwarePauseTap_FlagOn_ForcesFlagOffShape()
    {
        // Default config (PauseKeepsSession=true), the reporter's exact state.
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var response = await handler.HandleAsync(
            CreatePauseTap(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        // The tap must actually stop playback: the Stop directive is the invariant
        // the INVALID_RESPONSE used to discard.
        AssertHasAudioPlayerStopDirective(response);
        // The documented tap contract: no outputSpeech, session not left open.
        Assert.Null(response.Response.OutputSpeech);
        Assert.Null(response.Response.Reprompt);
        Assert.NotEqual(false, response.Response.ShouldEndSession);
        // Byte-identical to the flag-off pause (the reporter's confirmed workaround
        // shape): the tap is exactly the flag-off response, nothing more.
        Assert.Equal(
            JsonConvert.SerializeObject(BaseHandler.BuildPauseResponse()),
            JsonConvert.SerializeObject(response));
    }

    [Fact]
    public async Task PauseIntentHandler_FlagOn_VoiceKeepsSession_TapEndsSession()
    {
        // The regression pin for the voice path: the flag still governs VOICE
        // pause (JF-482/JF-872 shape preserved) while the tap forces the closed
        // shape under the SAME config.
        _config.PauseKeepsSession = true;
        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        SkillResponse voice = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);
        SkillResponse tap = await handler.HandleAsync(
            CreatePauseTap(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        // Voice: open session, minimal speech (the JF-482/JF-872 experiment).
        Assert.False(voice.Response.ShouldEndSession);
        Assert.NotNull(voice.Response.OutputSpeech);
        AssertHasAudioPlayerStopDirective(voice);

        // Tap: closed session, silent.
        Assert.True(tap.Response.ShouldEndSession);
        Assert.Null(tap.Response.OutputSpeech);
        AssertHasAudioPlayerStopDirective(tap);
    }

    [Fact]
    public async Task PauseIntentHandler_HardwarePauseTap_PositionAnnounceEnabled_NoCard()
    {
        // The position card is another banned standard property on the tap class:
        // with seek+announce on and a now-playing item present, the VOICE pause
        // carries the card while the tap stays card-less.
        _config.SeekEnabled = true;
        _config.PauseAnnouncePosition = true;
        TestHelpers.EnsurePluginInstance(
            _config, _loggerFactory,
            c => { c.SeekEnabled = true; c.PauseAnnouncePosition = true; },
            "pause-tap-card-test");

        var handler = new PauseIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);

        var session = CreateSession();
        session.FullNowPlayingItem = new MediaBrowser.Controller.Entities.Audio.Audio
        {
            Name = "Test Song",
            Id = Guid.NewGuid(),
            RunTimeTicks = 180 * TimeSpan.TicksPerSecond
        };
        session.NowPlayingItem = new MediaBrowser.Model.Dto.BaseItemDto
        {
            Name = "Test Song",
            RunTimeTicks = 180 * TimeSpan.TicksPerSecond
        };
        session.PlayState = new MediaBrowser.Model.Session.PlayerStateInfo
        {
            PositionTicks = 30 * TimeSpan.TicksPerSecond
        };

        SkillResponse voice = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            session, CancellationToken.None);
        SkillResponse tap = await handler.HandleAsync(
            CreatePauseTap(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        Assert.NotNull(voice.Response.Card);
        Assert.Null(tap.Response.Card);
    }

    // === Fallback tests ===

    [Fact]
    public void FallbackIntentHandler_CanHandle_MatchesFallbackIntent()
    {
        var handler = new FallbackIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        var request = new IntentRequest { Intent = new Intent { Name = "AMAZON.FallbackIntent" } };

        Assert.True(handler.CanHandle(request));
    }

    [Fact]
    public async Task FallbackIntentHandler_Handle_ReturnsFallbackMessage()
    {
        var handler = new FallbackIntentHandler(_sessionManagerMock.Object, _config, _loggerFactory);
        var response = await handler.HandleAsync(
            new IntentRequest { Intent = new Intent { Name = "AMAZON.FallbackIntent" } },
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(), CancellationToken.None);

        var speech = response.Tells<PlainTextOutputSpeech>();
        Assert.Contains("could not understand", speech.Text, StringComparison.OrdinalIgnoreCase);
    }

    // === Helpers ===

    /// <summary>
    /// Assert that the response contains a StopDirective (AudioPlayer.Stop).
    /// Regression guard: ResponseBuilder.Empty() does NOT include this directive,
    /// so audio continues playing after stop/cancel commands.
    /// </summary>
    private static void AssertHasAudioPlayerStopDirective(SkillResponse response)
    {
        Assert.NotNull(response.Response.Directives);
        Assert.Contains(response.Response.Directives, d => d is StopDirective);
    }

    private static Context CreateContext() => TestHelpers.CreateTestContext();
}
