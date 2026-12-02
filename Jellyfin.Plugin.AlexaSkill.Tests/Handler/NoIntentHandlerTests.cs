using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Assertions;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

[Collection("Plugin")]
public class NoIntentHandlerTests : PluginTestBase
{
    private readonly Mock<ISessionManager> _sessionManagerMock;
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly Mock<IUserManager> _userManagerMock;
    private readonly Mock<IUserDataManager> _userDataManagerMock;
    private readonly PluginConfiguration _config;
    private readonly ILoggerFactory _loggerFactory;

    public NoIntentHandlerTests()
    {
        _sessionManagerMock = new Mock<ISessionManager>();
        _libraryManagerMock = new Mock<ILibraryManager>();
        _userManagerMock = new Mock<IUserManager>();
        _userDataManagerMock = new Mock<IUserDataManager>();
        _config = new PluginConfiguration();
        TestHelpers.SetServerAddress(_config, "http://localhost:8096");
        _loggerFactory = LoggerFactory.Create(b => { });
    }

    private NoIntentHandler CreateHandler()
    {
        return new NoIntentHandler(
            _sessionManagerMock.Object,
            _config,
            _libraryManagerMock.Object,
            _userManagerMock.Object,
            _userDataManagerMock.Object,
            _loggerFactory);
    }

    private SessionInfo CreateSession() => TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);

    private static IntentRequest CreateNoIntentRequest()
    {
        return new IntentRequest
        {
            Intent = new Intent { Name = "AMAZON.NoIntent" }
        };
    }

    private static Context CreateContext() => TestHelpers.CreateTestContext();

    private Dictionary<string, object> CreateDisambiguationAttrs(
        List<DisambiguationHelper.MatchInfo> matches,
        int index,
        string type)
    {
        return new Dictionary<string, object>
        {
            ["disambig_matches"] = JsonConvert.SerializeObject(matches),
            ["disambig_index"] = index,
            ["disambig_type"] = type
        };
    }

    [Fact]
    public void CanHandle_NoIntent_ReturnsTrue()
    {
        var handler = CreateHandler();
        var request = new IntentRequest { Intent = new Intent { Name = "AMAZON.NoIntent" } };
        Assert.True(handler.CanHandle(request));
    }

    [Fact]
    public void CanHandle_OtherIntent_ReturnsFalse()
    {
        var handler = CreateHandler();
        var request = new IntentRequest { Intent = new Intent { Name = "PlaySongIntent" } };
        Assert.False(handler.CanHandle(request));
    }

    [Fact]
    public async Task HandleAsync_NoSessionAttributes_ReturnsUnexpectedResponse()
    {
        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateNoIntentRequest(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            CancellationToken.None);

        var speech = response.Tells<PlainTextOutputSpeech>();
        Assert.Contains("not sure what you", speech.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleAsync_NoDisambiguationState_ReturnsUnexpectedResponse()
    {
        var handler = CreateHandler();
        var emptyAttrs = new Dictionary<string, object>();

        var response = await handler.HandleAsync(
            CreateNoIntentRequest(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            emptyAttrs,
            CancellationToken.None);

        var speech = response.Tells<PlainTextOutputSpeech>();
        Assert.Contains("not sure what you", speech.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleAsync_HasNextMatch_ReturnsAskResponse()
    {
        var match1 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "First Song" };
        var match2 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "Second Song" };
        var attrs = CreateDisambiguationAttrs(
            new List<DisambiguationHelper.MatchInfo> { match1, match2 },
            0,
            "song");

        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateNoIntentRequest(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            attrs,
            CancellationToken.None);

        // Should return an Ask (not Tell) with the next match name
        response.Asks();

        string speechText = response.Response.OutputSpeech is SsmlOutputSpeech ssml
            ? ssml.Ssml
            : Assert.IsType<PlainTextOutputSpeech>(response.Response.OutputSpeech).Text;
        Assert.Contains("Second Song", speechText);
    }

    [Fact]
    public async Task HandleAsync_NoMoreMatches_ReturnsNoMoreMatches()
    {
        var match1 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "Only Song" };
        var attrs = CreateDisambiguationAttrs(
            new List<DisambiguationHelper.MatchInfo> { match1 },
            0,
            "song");

        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateNoIntentRequest(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            attrs,
            CancellationToken.None);

        // Should return a Tell with "no more matches"
        var speech = response.Tells<PlainTextOutputSpeech>();
        Assert.Contains("no more matches", speech.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleAsync_LastMatch_ReturnsNoMoreMatches()
    {
        var match1 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "Song 1" };
        var match2 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "Song 2" };
        var match3 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "Song 3" };
        var attrs = CreateDisambiguationAttrs(
            new List<DisambiguationHelper.MatchInfo> { match1, match2, match3 },
            2,
            "album");

        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateNoIntentRequest(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            attrs,
            CancellationToken.None);

        // Index 2 is the last of 3 items; next index 3 is out of bounds
        var speech = response.Tells<PlainTextOutputSpeech>();
        Assert.Contains("no more matches", speech.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandleAsync_HasNextMatch_UpdatesSessionAttributes()
    {
        var match1 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "First Song" };
        var match2 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "Second Song" };
        var match3 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "Third Song" };
        var attrs = CreateDisambiguationAttrs(
            new List<DisambiguationHelper.MatchInfo> { match1, match2, match3 },
            0,
            "song");

        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateNoIntentRequest(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            attrs,
            CancellationToken.None);

        Assert.NotNull(response.SessionAttributes);
        Assert.Equal(1, response.SessionAttributes["disambig_index"]);
        Assert.Equal("song", response.SessionAttributes["disambig_type"]);
    }

    /// <summary>
    /// JF-1001: the origin action rides the "no" cycle exactly like the index
    /// (the cycling AskNextMatch re-writes it from the state it was handed), so
    /// the "yes" that ends an AddToQueue disambiguation still enqueues after the
    /// user declined the first candidate, instead of silently downgrading to a
    /// play.
    /// </summary>
    [Fact]
    public async Task HandleAsync_EnqueueAction_RidesTheNoCycle()
    {
        var match1 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "First Song" };
        var match2 = new DisambiguationHelper.MatchInfo { Id = Guid.NewGuid().ToString(), Name = "Second Song" };
        var attrs = TestHelpers.CreateDisambiguationAttrs(
            new List<DisambiguationHelper.MatchInfo> { match1, match2 },
            0,
            "song",
            DisambiguationHelper.ActionEnqueue);

        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateNoIntentRequest(),
            CreateContext(),
            TestHelpers.CreateTestUser(),
            CreateSession(),
            attrs,
            CancellationToken.None);

        response.Asks();
        Assert.NotNull(response.SessionAttributes);
        Assert.Equal(1, response.SessionAttributes["disambig_index"]);
        Assert.Equal(DisambiguationHelper.ActionEnqueue, response.SessionAttributes[DisambiguationHelper.AttrAction]);
    }
}
