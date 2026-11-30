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
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-994: the ONE per-miss Information line (BaseHandler.LogMiss). Every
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

    private static IntentRequest CreateIntent(string intentName, Dictionary<string, string>? slots = null, string locale = "es-ES")
    {
        var intent = new Intent { Name = intentName };
        if (slots != null)
        {
            intent.Slots = slots.ToDictionary(kv => kv.Key, kv => new Slot { Name = kv.Key, Value = kv.Value });
        }

        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

    private ILoggerFactory CaptureFactory => TestCaptureLogger.CreateCaptureLoggerFactory(_logs);

    private List<string> MissLines()
        => TestCaptureLogger.Snapshot(_logs)
            .Where(r => r.Message.Contains("Skill miss:", StringComparison.Ordinal))
            .Select(r => r.Message)
            .ToList();

    // AC#1: the static core logs ONE Information line with the key, the intent
    // name, and every filled slot as name=value.
    [Fact]
    public void StaticCore_LogsKeyIntentAndFilledSlots()
    {
        var logger = CaptureFactory.CreateLogger("miss-test");
        BaseHandler.LogMiss(logger, "NotFoundGenre", CreateIntent(
            IntentNames.PlayByGenre,
            new Dictionary<string, string> { ["genre"] = "jazz", ["empty"] = "  " }));

        var line = Assert.Single(MissLines());
        Assert.Contains("key=NotFoundGenre", line, StringComparison.Ordinal);
        Assert.Contains("intent=PlayByGenreIntent", line, StringComparison.Ordinal);
        Assert.Contains("genre=jazz", line, StringComparison.Ordinal);
        Assert.DoesNotContain("empty=", line, StringComparison.Ordinal);
        Assert.Equal(
            LogLevel.Information,
            TestCaptureLogger.Snapshot(_logs).Single(r => r.Message.Contains("Skill miss:", StringComparison.Ordinal)).Level);
    }

    // AC#2: an intent with no filled slots renders the explicit "(none)".
    [Fact]
    public void StaticCore_NoFilledSlots_RendersNone()
    {
        var logger = CaptureFactory.CreateLogger("miss-test");
        BaseHandler.LogMiss(logger, "NoMediaPlaying", CreateIntent(IntentNames.PlayByGenre));

        var line = Assert.Single(MissLines());
        Assert.Contains("slots=(none)", line, StringComparison.Ordinal);
    }

    // AC#3: a real genre miss (handler-level wiring) logs the miss line with
    // the spoken genre value.
    [Fact]
    public async Task PlayByGenreMiss_LogsMissLineWithSlotValue()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        var handler = new PlayByGenreIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.UserDataManager.Object, CaptureFactory);
        await handler.HandleAsync(
            CreateIntent(IntentNames.PlayByGenre, new Dictionary<string, string> { ["genre"] = "xyzzyfoo" }),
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
            CreateIntent(IntentNames.PlayByGenre, new Dictionary<string, string> { ["genre"] = "jazz" }),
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
            CreateIntent(IntentNames.PlayByDecade, new Dictionary<string, string> { ["decade"] = "sometime last century" }, "en-US"),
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
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());

        var handler = new PlayChannelIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, new Mock<ILiveTvStreamResolver>().Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            CreateIntent(IntentNames.PlayChannel, new Dictionary<string, string> { ["channel"] = "rai uno" }, "it-IT"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        var line = Assert.Single(MissLines());
        Assert.Contains("key=NotFoundChannel", line, StringComparison.Ordinal);
        Assert.Contains("channel=rai uno", line, StringComparison.Ordinal);
        // The plain Tell, byte-identical: no suggestion sentence is appended.
        Assert.Equal(
            ResponseStrings.Get("NotFoundChannel", "it-IT", "rai uno"),
            TestHelpers.GetSpeechText(response));
    }
}
