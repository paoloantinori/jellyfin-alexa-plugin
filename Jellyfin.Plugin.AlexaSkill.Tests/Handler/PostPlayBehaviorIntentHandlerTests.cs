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
/// JF-1027 phase-2 pins (PostPlayBehaviorIntentHandler, the second row of the
/// voice-setter family): the spoken post-play decision writes the per-user
/// <see cref="PostPlayBehavior"/> value (the continue-with-similar-music
/// phrases → AutoPlay, the stop-at-the-end phrases → Stop), confirms in a
/// session-closing Tell, and an unresolvable slot answers the not-understood
/// Tell without touching the stored value.
/// </summary>
[Collection("Plugin")]
public class PostPlayBehaviorIntentHandlerTests : PluginTestBase, IDisposable
{
    private readonly Mock<ISessionManager> _sessionManagerMock = new();
    private readonly PluginConfiguration _config = new();
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(b => { });

    public PostPlayBehaviorIntentHandlerTests()
    {
        TestHelpers.EnsurePluginInstance(_config, _loggerFactory, cfg => { }, "jf1027-postplay-intent-test");
    }

    public void Dispose()
    {
        _loggerFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private PostPlayBehaviorIntentHandler CreateHandler()
        => new(_sessionManagerMock.Object, _config, _loggerFactory);

    private static IntentRequest CreateIntentRequest(Slot? postplaySlot)
        => TestHelpers.CreateResolvedSlotIntent(
            IntentNames.PostPlayBehavior, IntentNames.Slots.PostPlayMode, postplaySlot);

    private (Request Request, Context Context, Entities.User User, SessionInfo Session) Scene(Slot? slot)
    {
        var request = CreateIntentRequest(slot);
        var user = new Entities.User { Id = Guid.NewGuid() };
        var session = TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);
        return (request, TestHelpers.CreateTestContext("jf1027-postplay-voice"), user, session);
    }

    [Theory]
    [InlineData("continuare con musica simile", "on")]
    [InlineData("continua con musica simile", "on")]
    [InlineData("fermarsi alla fine", "off")]
    [InlineData("fermati alla fine", "off")]
    public async Task SpokenDecision_WritesPerUserValue_AndConfirms(string raw, string id)
    {
        var (request, context, user, session) = Scene(
            TestHelpers.ResolvedSlot(raw, raw, slotName: IntentNames.Slots.PostPlayMode, id: id));

        SkillResponse response = await CreateHandler().HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.Equal(
            id == "on" ? PostPlayBehavior.AutoPlay : PostPlayBehavior.Stop,
            user.PostPlayBehavior);
        Assert.NotNull(response.Response.OutputSpeech);
        Assert.True(response.Response.ShouldEndSession);
    }

    [Fact]
    public async Task UnresolvableSlot_AnswersNotUnderstood_KeepsStoredValue()
    {
        var (request, context, user, session) = Scene(slot: null);
        user.PostPlayBehavior = PostPlayBehavior.AutoPlay;

        SkillResponse response = await CreateHandler().HandleAsync(request, context, user, session, CancellationToken.None);

        Assert.Equal(PostPlayBehavior.AutoPlay, user.PostPlayBehavior);
        Assert.NotNull(response.Response.OutputSpeech);
    }
}
