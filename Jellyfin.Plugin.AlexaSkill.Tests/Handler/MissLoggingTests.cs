#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-994: the ONE per-miss Information line (BaseHandler.LogMiss, collapsed
/// into <see cref="BaseHandler.MissTell"/> at the plain miss sites). Every
/// miss-shaped Tell must become measurable: one line naming the
/// ResponseStrings key, the intent, and the filled slot values. These tests
/// pin the static core's rendering and drive the handler-level wiring through
/// real miss paths (a genre miss, a decade parse failure, a channel miss),
/// plus the non-vacuity contract: a SUCCESSFUL genre play logs no miss line.
/// </summary>
[Collection("Plugin")]
public class MissLoggingTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();
    private readonly List<(LogLevel Level, string Message)> _logs = new();

    private ILoggerFactory CaptureFactory => TestCaptureLogger.CreateCaptureLoggerFactory(_logs);

    private List<(LogLevel Level, string Message)> MissRecords()
        => TestCaptureLogger.Snapshot(_logs)
            .Where(r => r.Message.Contains("Skill miss:", StringComparison.Ordinal))
            .ToList();

    private List<string> MissLines()
        => MissRecords().Select(r => r.Message).ToList();

    private void SetupEmptyLibrary()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());
    }

    // AC#1: the static core logs ONE Information line with the key, the intent
    // name, and every filled slot as name=value.
    [Fact]
    public void StaticCore_LogsKeyIntentAndFilledSlots()
    {
        var logger = CaptureFactory.CreateLogger("miss-test");
        BaseHandler.LogMiss(logger, "NotFoundGenre", TestHelpers.CreateSlotsIntent(
            IntentNames.PlayByGenre,
            ("genre", "jazz"),
            ("empty", "  ")));

        var line = Assert.Single(MissLines());
        Assert.Contains("key=NotFoundGenre", line, StringComparison.Ordinal);
        Assert.Contains("intent=PlayByGenreIntent", line, StringComparison.Ordinal);
        Assert.Contains("genre=jazz", line, StringComparison.Ordinal);
        Assert.DoesNotContain("empty=", line, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Information, Assert.Single(MissRecords()).Level);
    }

    // AC#2: an intent with no filled slots renders the explicit "(none)".
    // Direct construction (not TestHelpers.CreateSlotsIntent): the NULL-Slots
    // intent is the branch under test; the shared builder's empty-dictionary
    // shape does not cover it.
    [Fact]
    public void StaticCore_NoFilledSlots_RendersNone()
    {
        var logger = CaptureFactory.CreateLogger("miss-test");
        BaseHandler.LogMiss(logger, "NoMediaPlaying", new IntentRequest
        {
            Intent = new Intent { Name = IntentNames.PlayByGenre },
            Locale = "es-ES",
            RequestId = "test-req"
        });

        var line = Assert.Single(MissLines());
        Assert.Contains("slots=(none)", line, StringComparison.Ordinal);
    }

    // AC#3: a real genre miss (handler-level wiring) logs the miss line with
    // the spoken genre value.
    [Fact]
    public async Task PlayByGenreMiss_LogsMissLineWithSlotValue()
    {
        SetupEmptyLibrary();

        var handler = new PlayByGenreIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.UserDataManager.Object, CaptureFactory);
        await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        var line = Assert.Single(MissLines());
        Assert.Contains("key=NotFoundGenre", line, StringComparison.Ordinal);
        Assert.Contains("genre=xyzzyfoo", line, StringComparison.Ordinal);
    }

    // AC#4 (non-vacuity): a genre the library serves is a success, and a
    // success must log NO miss line.
    [Fact]
    public async Task PlayByGenreSuccess_LogsNoMissLine()
    {
        _fx.SetupUserMock();
        var jazzSong = new MediaBrowser.Controller.Entities.Audio.Audio { Name = "So What", Id = Guid.NewGuid() };
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { jazzSong });

        var handler = new PlayByGenreIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.UserDataManager.Object, CaptureFactory);
        await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "jazz") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        Assert.Empty(MissLines());
    }

    // AC#5: the decade parse-failure shape logs DidNotCatchDecade.
    [Fact]
    public async Task PlayByDecadeParseFailure_LogsDidNotCatchDecade()
    {
        _fx.SetupUserMock();
        var handler = new PlayByDecadeIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, CaptureFactory);
        await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByDecade, ("decade", "sometime last century")),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        var line = Assert.Single(MissLines());
        Assert.Contains("key=DidNotCatchDecade", line, StringComparison.Ordinal);
    }

    // AC#6 (JF-994 decision-rule outcome, pinned): the channel miss is
    // name-filtered, nothing is in hand, so it keeps the PLAIN Tell and only
    // gains the miss line.
    [Fact]
    public async Task PlayChannelMiss_LogsNotFoundChannel_AndKeepsPlainTell()
    {
        SetupEmptyLibrary();

        var handler = new PlayChannelIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, new Mock<ILiveTvStreamResolver>().Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayChannel, new[] { ("channel", "rai uno") }, "it-IT"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        var line = Assert.Single(MissLines());
        Assert.Contains("key=NotFoundChannel", line, StringComparison.Ordinal);
        Assert.Contains("channel=rai uno", line, StringComparison.Ordinal);
        // The plain Tell, byte-identical: no suggestion sentence is appended.
        Assert.Equal(
            ResponseStrings.Get("NotFoundChannel", "it-IT", "rai uno"),
            TestHelpers.GetSpeechText(response));
    }

    // AC#7 (MissTell): the collapsed helper is the miss line AND the plain Tell
    // of the SAME key. The empty-slot genre path returns before any library
    // work, so no library mock is needed; the request carries no filled slots,
    // so the line renders the explicit "(none)".
    [Fact]
    public async Task MissTellHandlerPath_LogsLineAndSpeaksKey()
    {
        var handler = new PlayByGenreIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.UserDataManager.Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "  ") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        var line = Assert.Single(MissLines());
        Assert.Contains("key=DidNotCatchGenre", line, StringComparison.Ordinal);
        Assert.Contains("intent=PlayByGenreIntent", line, StringComparison.Ordinal);
        Assert.Contains("slots=(none)", line, StringComparison.Ordinal);
        Assert.Equal(
            ResponseStrings.Get("DidNotCatchGenre", "es-ES"),
            TestHelpers.GetSpeechText(response));
    }
}
