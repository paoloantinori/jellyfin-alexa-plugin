#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-950 item 1 funnel pin: the handler funnel (BaseHandler.HandleRequestAsync)
/// resolves the access token through the linking-token store, exactly like the
/// request controller's gate. The first implementation routed only the
/// controller; the funnel kept its bare Guid.TryParse and every freshly minted
/// token died there with user-not-found on devices without a voice profile
/// (the handler-routing failure class the JF-327 funnel tests exist for).
/// </summary>
[Collection("Plugin")]
public class LinkingTokenFunnelTests : PluginTestBase
{
    public LinkingTokenFunnelTests()
    {
        // The funnel reads Plugin.Instance.Configuration.ServerAddress deep inside
        // the session lookup; a real Plugin instance is required.
        TestHelpers.EnsureRealPlugin();
    }

    private sealed class RecordingHandler : BaseHandler
    {
        public RecordingHandler(ISessionManager sessionManager, PluginConfiguration config, ILoggerFactory loggerFactory)
            : base(sessionManager, config, loggerFactory)
        {
        }

        public Entities.User? SeenUser { get; private set; }

        public override bool CanHandle(Request request) => request is IntentRequest;

        public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
        {
            SeenUser = user;
            return Task.FromResult(ResponseBuilder.Empty());
        }
    }

    private static (RecordingHandler Handler, Entities.User User) HandlerWithLinkedUser(out string mintedToken)
    {
        var user = new Entities.User
        {
            Id = Guid.NewGuid(),
            JellyfinToken = "funnel-token-" + Guid.NewGuid().ToString("N"),
        };
        var config = new PluginConfiguration();
        config.Users.Add(user);
        mintedToken = LinkingTokenStore.IssueToken(user);

        var sessionManager = new Mock<ISessionManager>();
        sessionManager
            .Setup(s => s.GetSessionByAuthenticationToken(user.JellyfinToken, It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync(new SessionInfo(sessionManager.Object, Mock.Of<ILogger<SessionInfo>>()));

        return (new RecordingHandler(sessionManager.Object, config, LoggerFactory.Create(b => { })), user);
    }

    private static (Request Request, Context Context) IntentWithToken(string accessToken)
        => (new IntentRequest { Type = "IntentRequest", Intent = new Intent { Name = "AnyIntent" } },
            new Context
            {
                System = new global::Alexa.NET.Request.AlexaSystem
                {
                    Device = new global::Alexa.NET.Request.Device { DeviceID = "funnel-device" },
                    User = new global::Alexa.NET.Request.User { AccessToken = accessToken },
                }
            });

    [Fact]
    public async Task HandleRequestAsync_RandomToken_HandlerReceivesUser()
    {
        (RecordingHandler handler, Entities.User user) = HandlerWithLinkedUser(out string token);
        (Request request, Context context) = IntentWithToken(token);

        await handler.HandleRequestAsync(request, context, alexaSession: null, cancellationToken: CancellationToken.None);

        Assert.Same(user, handler.SeenUser);
    }

    [Fact]
    public async Task HandleRequestAsync_LegacyGuid_ResolvesUntilFirstMint()
    {
        (RecordingHandler handler, Entities.User user) = HandlerWithLinkedUser(out _);
        (Request request, Context context) = IntentWithToken(user.Id.ToString());

        SkillResponse response = await handler.HandleRequestAsync(request, context, alexaSession: null, cancellationToken: CancellationToken.None);

        // The user holds a random token (HandlerWithLinkedUser minted one), so
        // the re-link already retired the identifier shape: the funnel answers
        // the SAME user-not-found refusal the unparseable token always got.
        Assert.Null(handler.SeenUser);
        Assert.NotNull(response?.Response?.OutputSpeech);
    }

    [Fact]
    public async Task HandleRequestAsync_UnknownToken_AnswersUserNotFound()
    {
        (RecordingHandler handler, Entities.User _) = HandlerWithLinkedUser(out _);
        (Request request, Context context) = IntentWithToken(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));

        SkillResponse response = await handler.HandleRequestAsync(request, context, alexaSession: null, cancellationToken: CancellationToken.None);

        Assert.Null(handler.SeenUser);
        Assert.NotNull(response?.Response?.OutputSpeech);
    }

    /// <summary>
    /// The internal-caller seam (JF-950 review): a caller that fabricates the
    /// request (the simulator) threads its already-resolved user, and the
    /// funnel uses it INSTEAD of the token arms, so an internal caller never
    /// authenticates through the revocable token surface.
    /// </summary>
    [Fact]
    public async Task HandleRequestAsync_ThreadedResolvedUser_SkipsTokenArms()
    {
        (RecordingHandler handler, Entities.User user) = HandlerWithLinkedUser(out _);
        (Request request, Context context) = IntentWithToken("definitely-not-a-token");

        await handler.HandleRequestAsync(request, context, alexaSession: null, user, CancellationToken.None);

        Assert.Same(user, handler.SeenUser);
    }

    /// <summary>
    /// The pipeline threads the resolved user from its ExecuteAsync argument
    /// onto the funnel call (the simulator's route), not just onto the
    /// interceptor context.
    /// </summary>
    [Fact]
    public async Task PipelineExecuteAsync_ResolvedUser_ReachesFunnel()
    {
        (RecordingHandler handler, Entities.User user) = HandlerWithLinkedUser(out _);
        (Request request, Context context) = IntentWithToken("definitely-not-a-token");

        var pipeline = new Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline.RequestPipeline(
            Enumerable.Empty<Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline.IRequestInterceptor>(),
            Enumerable.Empty<Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline.IResponseInterceptor>(),
            LoggerFactory.Create(b => { }).CreateLogger<Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline.RequestPipeline>());

        await pipeline.ExecuteAsync(handler, request, context, alexaSession: null, cancellationToken: CancellationToken.None, user);

        Assert.Same(user, handler.SeenUser);
    }
}
