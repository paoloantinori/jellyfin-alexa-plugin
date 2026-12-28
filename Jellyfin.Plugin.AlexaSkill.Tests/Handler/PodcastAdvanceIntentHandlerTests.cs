#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-1017 voice-setter pins (PodcastAdvanceIntentHandler; it-IT landed
/// first and the JF-1027 phase-1 batch carried the family to all 17 locales):
/// the spoken on/off decision writes the per-user
/// <see cref="PodcastEpisodeAdvance"/> value ("attivare" → NewestUnplayed,
/// "disattivare" → SilenceAfterLatest), persists it, confirms in speech, and an
/// unresolvable slot answers the not-understood Tell without touching the
/// stored value. CurrentBehavior is deliberately not voice-reachable.
/// </summary>
[Collection("Plugin")]
public class PodcastAdvanceIntentHandlerTests : PluginTestBase, IDisposable
{
    private readonly Mock<ISessionManager> _sessionManagerMock = new();
    private readonly PluginConfiguration _config = new();
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(b => { });

    public PodcastAdvanceIntentHandlerTests()
    {
        TestHelpers.EnsurePluginInstance(_config, _loggerFactory, cfg => { }, "jf1017-intent-test");
    }

    public void Dispose()
    {
        _loggerFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private PodcastAdvanceIntentHandler CreateHandler()
        => new(_sessionManagerMock.Object, _config, _loggerFactory);

    private static IntentRequest CreateIntentRequest(Slot? advanceSlot)
    {
        var intent = new Intent { Name = IntentNames.PodcastAdvance };
        intent.Slots = new Dictionary<string, Slot>();
        if (advanceSlot != null)
        {
            intent.Slots[IntentNames.Slots.PodcastAdvanceAction] = advanceSlot;
        }

        return new IntentRequest { Intent = intent, Locale = "it-IT", RequestId = "test-req", DialogState = "COMPLETED" };
    }

    private (Request Request, Context Context, Entities.User User, SessionInfo Session) Scene(Slot? slot)
    {
        var sessionManager = new Mock<ISessionManager>();
        var request = CreateIntentRequest(slot);
        var user = new Entities.User { Id = Guid.NewGuid() };
        var session = TestHelpers.CreateTestSession(sessionManager.Object, _loggerFactory);
        return (request, TestHelpers.CreateTestContext("jf1017-voice"), user, session);
    }

    [Theory]
    [InlineData("attivare", "on")]
    [InlineData("attiva", "on")]
    [InlineData("disattivare", "off")]
    [InlineData("disattiva", "off")]
    public async Task SpokenDecision_WritesPerUserValue_AndConfirms(string raw, string id)
    {
        var (request, context, user, session) = Scene(
            TestHelpers.ResolvedSlot(raw, raw, slotName: IntentNames.Slots.PodcastAdvanceAction, id: id));

        SkillResponse response = await CreateHandler().HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.Equal(
            id == "on" ? PodcastEpisodeAdvance.NewestUnplayed : PodcastEpisodeAdvance.SilenceAfterLatest,
            user.PodcastEpisodeAdvance);
        Assert.NotNull(response.Response.OutputSpeech);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public async Task IdOnlyResolution_StillRoutes()
    {
        // The id is the routing truth: a resolution delivering only the id (a
        // canonical fill without an echoable value name) still routes.
        var (request, context, user, session) = Scene(
            TestHelpers.ResolvedSlot("attivazione", "attivazione", slotName: IntentNames.Slots.PodcastAdvanceAction, id: "on"));

        SkillResponse response = await CreateHandler().HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.Equal(PodcastEpisodeAdvance.NewestUnplayed, user.PodcastEpisodeAdvance);
        Assert.NotNull(response.Response.OutputSpeech);
    }

    [Fact]
    public async Task UnresolvableSlot_AnswersNotUnderstood_KeepsStoredValue()
    {
        var (request, context, user, session) = Scene(slot: null);
        user.PodcastEpisodeAdvance = PodcastEpisodeAdvance.CurrentBehavior;

        SkillResponse response = await CreateHandler().HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.Equal(PodcastEpisodeAdvance.CurrentBehavior, user.PodcastEpisodeAdvance);
        Assert.NotNull(response.Response.OutputSpeech);
    }
}
