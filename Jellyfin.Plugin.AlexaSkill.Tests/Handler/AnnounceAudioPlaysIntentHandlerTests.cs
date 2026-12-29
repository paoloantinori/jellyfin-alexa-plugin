#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-1027 phase-3 pins (AnnounceAudioPlaysIntentHandler, the third row of
/// the voice-setter family): the spoken announce decision writes the
/// per-user <see cref="Entities.User.AnnounceAudioPlays"/> flag only (a
/// literal on/off, never the global defaults), confirms in a
/// session-closing Tell, and an unresolvable slot answers the
/// not-understood Tell without touching the stored value.
/// </summary>
[Collection("Plugin")]
public class AnnounceAudioPlaysIntentHandlerTests : PluginTestBase, IDisposable
{
    private readonly Mock<ISessionManager> _sessionManagerMock = new();
    private readonly PluginConfiguration _config = new();
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(b => { });

    public AnnounceAudioPlaysIntentHandlerTests()
    {
        TestHelpers.EnsurePluginInstance(_config, _loggerFactory, cfg => { }, "jf1027-announce-intent-test");
    }

    public void Dispose()
    {
        _loggerFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private AnnounceAudioPlaysIntentHandler CreateHandler()
        => new(_sessionManagerMock.Object, _config, _loggerFactory);

    private static IntentRequest CreateIntentRequest(Slot? announceSlot)
        => TestHelpers.CreateResolvedSlotIntent(
            IntentNames.AnnounceAudioPlays, IntentNames.Slots.AnnounceAudioPlaysMode, announceSlot);

    private (Request Request, Context Context, Entities.User User, SessionInfo Session) Scene(Slot? slot)
    {
        var request = CreateIntentRequest(slot);
        var user = new Entities.User { Id = Guid.NewGuid() };
        var session = TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);
        return (request, TestHelpers.CreateTestContext("jf1027-announce-voice"), user, session);
    }

    [Theory]
    [InlineData("annunciare il brano", "on", true)]
    [InlineData("non annunciare il brano", "off", false)]
    public async Task SpokenDecision_WritesPerUserFlag_AndConfirms(string raw, string id, bool expected)
    {
        var (request, context, user, session) = Scene(
            TestHelpers.ResolvedSlot(raw, raw, slotName: IntentNames.Slots.AnnounceAudioPlaysMode, id: id));

        SkillResponse response = await CreateHandler().HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.Equal(expected, user.AnnounceAudioPlays);
        Assert.NotNull(response.Response.OutputSpeech);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public async Task Apply_NeverTouchesTheGlobalDefaults()
    {
        // The consult's split: the voice writes the per-user AUDIO flag only;
        // both global defaults keep their stored values through a flip.
        _config.AnnounceAudioPlays = false;
        _config.DefaultAnnounceNowPlaying = true;
        var (request, context, user, session) = Scene(
            TestHelpers.ResolvedSlot("annunciare il brano", "annunciare il brano", slotName: IntentNames.Slots.AnnounceAudioPlaysMode, id: "on"));

        await CreateHandler().HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.True(user.AnnounceAudioPlays);
        Assert.False(_config.AnnounceAudioPlays);
        Assert.True(_config.DefaultAnnounceNowPlaying);
    }

    [Fact]
    public async Task UnresolvableSlot_AnswersNotUnderstood_KeepsStoredValue()
    {
        var (request, context, user, session) = Scene(slot: null);
        user.AnnounceAudioPlays = true;

        SkillResponse response = await CreateHandler().HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.True(user.AnnounceAudioPlays);
        Assert.NotNull(response.Response.OutputSpeech);
    }
}
