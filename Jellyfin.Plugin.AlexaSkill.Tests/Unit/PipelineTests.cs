using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;
using Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using AlexaSession = Alexa.NET.Request.Session;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

[Collection("Plugin")]
public class PipelineTests : PluginTestBase
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly Mock<ISessionManager> _sessionManagerMock;
    private readonly PluginConfiguration _config;
    private readonly Guid _testUserId;

    public PipelineTests()
    {
        _loggerFactory = LoggerFactory.Create(b => b.AddDebug());
        _sessionManagerMock = new Mock<ISessionManager>();
        _config = new PluginConfiguration();
        _testUserId = Guid.NewGuid();

        // Plugin.Instance is accessed by BaseHandler.HandleRequestAsync during auth.
        // Set it up with our test config so the pipeline can run through the full handler chain.
        EnsurePluginInstance();
    }

    /// <summary>
    /// Sets Plugin.Instance to a mock plugin with our test configuration.
    /// The Plugin constructor sets Plugin.Instance = this.
    /// IApplicationPaths must be fully mocked so that BasePlugin.Configuration
    /// can load without hitting null paths.
    /// </summary>
    private void EnsurePluginInstance()
    {
        if (Plugin.Instance != null)
        {
            return;
        }

        var tmpDir = TestHelpers.CreateRegisteredTempDir("alexa-skill-test");

        var appPaths = new Mock<MediaBrowser.Common.Configuration.IApplicationPaths>();
        appPaths.Setup(p => p.PluginsPath).Returns(tmpDir);
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(tmpDir);
        appPaths.Setup(p => p.DataPath).Returns(tmpDir);
        appPaths.Setup(p => p.CachePath).Returns(tmpDir);
        appPaths.Setup(p => p.LogDirectoryPath).Returns(tmpDir);
        appPaths.Setup(p => p.ConfigurationDirectoryPath).Returns(tmpDir);
        appPaths.Setup(p => p.SystemConfigurationFilePath).Returns(System.IO.Path.Combine(tmpDir, "system.xml"));
        appPaths.Setup(p => p.ProgramDataPath).Returns(tmpDir);
        appPaths.Setup(p => p.ProgramSystemPath).Returns(tmpDir);
        appPaths.Setup(p => p.TempDirectory).Returns(tmpDir);
        appPaths.Setup(p => p.VirtualDataPath).Returns(tmpDir);

        var xmlSerializer = new Mock<MediaBrowser.Model.Serialization.IXmlSerializer>();
        // Return a default PluginConfiguration when deserializing
        xmlSerializer
            .Setup(x => x.DeserializeFromFile(typeof(PluginConfiguration), It.IsAny<string>()))
            .Returns(new PluginConfiguration());

        var userManager = new Mock<MediaBrowser.Controller.Library.IUserManager>();

        // Create a real Plugin instance. Its constructor sets Plugin.Instance = this.
        var plugin = new Plugin(
            appPaths.Object,
            xmlSerializer.Object,
            _loggerFactory,
            userManager.Object);

        // BaseHandler.HandleRequestAsync reads Plugin.Instance.Configuration.ServerAddress.
        plugin.Configuration.ServerAddress = "http://localhost:8096";
    }

    // --- Helper: BaseHandler stub that bypasses the auth chain ---

    private class StubHandler : BaseHandler
    {
        private readonly Func<Task<SkillResponse>> _handleFunc;

        public StubHandler(
            ISessionManager sessionManager,
            PluginConfiguration config,
            ILoggerFactory loggerFactory,
            Func<Task<SkillResponse>> handleFunc)
            : base(sessionManager, config, loggerFactory)
        {
            _handleFunc = handleFunc;
        }

        // Override both HandleAsync overloads. The base HandleRequestAsync calls
        // the 6-param overload (with sessionAttributes) after auth succeeds.
        // Must use fully-qualified Entities.User to disambiguate from Alexa.NET.Request.User.
        public override Task<SkillResponse> HandleAsync(Request request, Context context, Jellyfin.Plugin.AlexaSkill.Entities.User user, SessionInfo session, CancellationToken cancellationToken)
        {
            return _handleFunc();
        }

        public override Task<SkillResponse> HandleAsync(Request request, Context context, Jellyfin.Plugin.AlexaSkill.Entities.User user, SessionInfo session, Dictionary<string, object>? sessionAttributes, CancellationToken cancellationToken)
        {
            return _handleFunc();
        }

        public override bool CanHandle(Request request) => true;
    }

    /// <summary>
    /// Creates a Context with a valid access token matching a registered test user.
    /// </summary>
    private Context CreateAuthenticatableContext()
    {
        return new Context
        {
            System = new global::Alexa.NET.Request.AlexaSystem
            {
                User = new global::Alexa.NET.Request.User { AccessToken = _testUserId.ToString() },
                Device = new Device { DeviceID = "test-device" }
            }
        };
    }

    /// <summary>
    /// Registers a test user in the config so GetUserById succeeds, and sets up
    /// the session manager mock to return a dummy session for the user's token.
    /// </summary>
    private void SetUpAuthChain()
    {
        var testUser = new Jellyfin.Plugin.AlexaSkill.Entities.User
        {
            Id = _testUserId,
            InvocationName = "test",
            JellyfinToken = "jellyfin-test-token"
        };
        _config.AddUser(testUser);

        var sessionInfo = TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory);
        _sessionManagerMock
            .Setup(sm => sm.GetSessionByAuthenticationToken(
                testUser.JellyfinToken,
                "test-device",
                It.IsAny<string>()))
            .ReturnsAsync(sessionInfo);
    }

    private static Request CreateSkillRequest(string type = "IntentRequest")
    {
        // Alexa.NET Request.Type is a plain string property set during JSON deserialization.
        // The concrete subclasses (IntentRequest, LaunchRequest, etc.) do not auto-set Type
        // in their constructors, so we must set it explicitly for testing.
        var request = type switch
        {
            "IntentRequest" => (Request)new IntentRequest(),
            "LaunchRequest" => new LaunchRequest(),
            "SessionEndedRequest" => new SessionEndedRequest(),
            _ => new IntentRequest()
        };
        request.Type = type;
        return request;
    }

    private static AlexaSession CreateSession(Dictionary<string, object>? attributes = null)
    {
        return new AlexaSession
        {
            Attributes = attributes ?? new Dictionary<string, object>()
        };
    }

    /// <summary>
    /// Creates a handler with auth chain set up, for pipeline tests that will
    /// actually invoke the handler through HandleRequestAsync.
    /// </summary>
    private StubHandler CreateHandler(Func<Task<SkillResponse>> handleFunc)
    {
        SetUpAuthChain();
        return new StubHandler(_sessionManagerMock.Object, _config, _loggerFactory, handleFunc);
    }

    /// <summary>
    /// Creates a handler for tests that don't exercise the full pipeline's auth chain
    /// (e.g., RequestContext construction tests where the handler is just a placeholder).
    /// </summary>
    private StubHandler CreatePlaceholderHandler()
    {
        return new StubHandler(
            _sessionManagerMock.Object,
            _config,
            _loggerFactory,
            () => Task.FromResult(ResponseBuilder.Empty()));
    }

    // =====================================================================
    // RequestContext tests
    // =====================================================================

    [Fact]
    public void RequestContext_Construction_SetsProperties()
    {
        var request = CreateSkillRequest("IntentRequest");
        var context = CreateAuthenticatableContext();
        var session = CreateSession();
        var handler = CreatePlaceholderHandler();

        var ctx = new RequestContext(request, context, session, handler);

        Assert.Same(request, ctx.SkillRequest);
        Assert.Same(context, ctx.AlexaContext);
        Assert.Same(session, ctx.AlexaSession);
        Assert.Same(handler, ctx.Handler);
        Assert.Null(ctx.Response);
    }

    [Fact]
    public void RequestContext_RequestType_ReturnsRequestTypeString()
    {
        var request = CreateSkillRequest("IntentRequest");
        var ctx = new RequestContext(request, CreateAuthenticatableContext(), null, CreatePlaceholderHandler());

        Assert.Equal("IntentRequest", ctx.RequestType);
    }

    [Fact]
    public void RequestContext_RequestType_LaunchRequest_ReturnsCorrectType()
    {
        var request = CreateSkillRequest("LaunchRequest");
        var ctx = new RequestContext(request, CreateAuthenticatableContext(), null, CreatePlaceholderHandler());

        Assert.Equal("LaunchRequest", ctx.RequestType);
    }

    [Fact]
    public void RequestContext_RequestType_SessionEndedRequest_ReturnsCorrectType()
    {
        var request = CreateSkillRequest("SessionEndedRequest");
        var ctx = new RequestContext(request, CreateAuthenticatableContext(), null, CreatePlaceholderHandler());

        Assert.Equal("SessionEndedRequest", ctx.RequestType);
    }

    [Fact]
    public void RequestContext_Response_Settable()
    {
        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler());

        var response = ResponseBuilder.Tell("hello");
        ctx.Response = response;

        Assert.Same(response, ctx.Response);
    }

    [Fact]
    public void RequestContext_StartedAt_DefaultAndSettable()
    {
        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler());

        Assert.Equal(default(DateTimeOffset), ctx.StartedAt);

        var now = DateTimeOffset.UtcNow;
        ctx.StartedAt = now;
        Assert.Equal(now, ctx.StartedAt);
    }

    [Fact]
    public void RequestContext_CorrelationId_DefaultsEmpty()
    {
        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler());

        Assert.Equal(string.Empty, ctx.CorrelationId);
    }

    [Fact]
    public void RequestContext_AlexaSession_CanBeNull()
    {
        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler());

        Assert.Null(ctx.AlexaSession);
    }

    // =====================================================================
    // RequestPipeline tests
    // =====================================================================

    /// <summary>
    /// JF-318 triage residual: the response-interceptor loop is the pipeline's
    /// resilience boundary - a failing interceptor logs and the pipeline continues;
    /// the handler's response (and every LATER interceptor) survives. A future edit
    /// that lets the exception propagate would break this contract silently.
    /// </summary>
    [Fact]
    public async Task Pipeline_FailingResponseInterceptor_ResponseSurvives_LaterInterceptorsRun()
    {
        var expectedResponse = ResponseBuilder.Tell("handled");
        var handler = CreateHandler(() => Task.FromResult(expectedResponse));

        var recording = new Mock<IResponseInterceptor>();
        recording
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Registration order: [throwing, recording]. Response interceptors run in
        // REVERSE, so recording runs FIRST and must still have run when the
        // throwing one (second in reverse) explodes.
        var throwing = new Mock<IResponseInterceptor>();
        throwing
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("interceptor exploded"));

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            new[] { throwing.Object, recording.Object },
            _loggerFactory.CreateLogger<RequestPipeline>());

        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.Same(expectedResponse, result);
        recording.Verify(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Pipeline_NoInterceptors_HandlerRunsAndResponseReturned()
    {
        var expectedResponse = ResponseBuilder.Tell("handled");
        var handler = CreateHandler(() => Task.FromResult(expectedResponse));
        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.Same(expectedResponse, result);
    }

    /// <summary>
    /// JF-983 (issue #48): the pipeline's final wire gate for hardware tap
    /// commands. A handler answering a PlaybackController tap with the invalid
    /// shape (speech, open session, non-AudioPlayer directive) gets it sanitized
    /// to the documented contract while the AudioPlayer.Stop directive survives;
    /// the same handler response to an INTENT request passes through untouched
    /// (the gate never runs off the tap class, and the JF-299 event rules are
    /// unaffected).
    /// </summary>
    [Fact]
    public async Task Pipeline_PlaybackControllerTap_EnforcesResponseContract()
    {
        SkillResponse InvalidTapShape() => BaseHandler.BuildPauseResponse(true, "en-US");

        var handler = CreateHandler(() => Task.FromResult(InvalidTapShape()));
        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var tapRequest = new PlaybackControllerRequest { Type = "PlaybackController.PauseCommandIssued", Locale = "en-US" };
        var result = await pipeline.ExecuteAsync(
            handler,
            tapRequest,
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.Null(result.Response.OutputSpeech);
        Assert.True(result.Response.ShouldEndSession);
        Assert.Contains(result.Response.Directives, d => d is StopDirective);

        // The same invalid shape to an INTENT request is NOT sanitized: the flag
        // still governs the voice path byte-identically.
        var voiceResult = await pipeline.ExecuteAsync(
            handler,
            new IntentRequest { Intent = new Intent { Name = "AMAZON.PauseIntent" }, Locale = "en-US" },
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.NotNull(voiceResult.Response.OutputSpeech);
        Assert.False(voiceResult.Response.ShouldEndSession);
    }

    [Fact]
    public async Task Pipeline_RequestInterceptorReturnsFalse_ShortCircuits()
    {
        var shortCircuitResponse = ResponseBuilder.Tell("blocked");
        var handlerCalled = false;

        var handler = CreateHandler(() =>
        {
            handlerCalled = true;
            return Task.FromResult(ResponseBuilder.Empty());
        });

        var interceptor = new Mock<IRequestInterceptor>();
        interceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Returns<RequestContext, CancellationToken>((ctx, _) =>
            {
                ctx.Response = shortCircuitResponse;
                return Task.FromResult(false);
            });

        var pipeline = new RequestPipeline(
            new[] { interceptor.Object },
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.Same(shortCircuitResponse, result);
        Assert.False(handlerCalled);
    }

    [Fact]
    public async Task Pipeline_RequestInterceptorReturnsTrue_HandlerRuns()
    {
        var expectedResponse = ResponseBuilder.Tell("proceed");
        var handlerCalled = false;
        var handler = CreateHandler(() =>
        {
            handlerCalled = true;
            return Task.FromResult(expectedResponse);
        });

        var interceptor = new Mock<IRequestInterceptor>();
        interceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult(true));

        var pipeline = new RequestPipeline(
            new[] { interceptor.Object },
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.True(handlerCalled);
        Assert.Same(expectedResponse, result);
    }

    [Fact]
    public async Task Pipeline_MultipleRequestInterceptors_AllRunInOrder()
    {
        var order = new List<int>();

        var interceptor1 = new Mock<IRequestInterceptor>();
        interceptor1
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add(1))
            .Returns(Task.FromResult(true));

        var interceptor2 = new Mock<IRequestInterceptor>();
        interceptor2
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add(2))
            .Returns(Task.FromResult(true));

        var handler = CreateHandler(() =>
        {
            order.Add(3);
            return Task.FromResult(ResponseBuilder.Empty());
        });

        var pipeline = new RequestPipeline(
            new[] { interceptor1.Object, interceptor2.Object },
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        await pipeline.ExecuteAsync(handler, CreateSkillRequest(), CreateAuthenticatableContext(), null, CancellationToken.None);

        Assert.Equal(new List<int> { 1, 2, 3 }, order);
    }

    [Fact]
    public async Task Pipeline_ResponseInterceptors_RunAfterHandler()
    {
        var executionOrder = new List<string>();

        var handler = CreateHandler(() =>
        {
            executionOrder.Add("handler");
            return Task.FromResult(ResponseBuilder.Empty());
        });

        var responseInterceptor = new Mock<IResponseInterceptor>();
        responseInterceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => executionOrder.Add("response-interceptor"))
            .Returns(Task.CompletedTask);

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            new[] { responseInterceptor.Object },
            _loggerFactory.CreateLogger<RequestPipeline>());

        await pipeline.ExecuteAsync(handler, CreateSkillRequest(), CreateAuthenticatableContext(), null, CancellationToken.None);

        Assert.Equal(new List<string> { "handler", "response-interceptor" }, executionOrder);
    }

    [Fact]
    public async Task Pipeline_ResponseInterceptors_RunInReverseOrder()
    {
        var order = new List<string>();

        var ri1 = new Mock<IResponseInterceptor>();
        ri1.Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("ri1"))
            .Returns(Task.CompletedTask);

        var ri2 = new Mock<IResponseInterceptor>();
        ri2.Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("ri2"))
            .Returns(Task.CompletedTask);

        var ri3 = new Mock<IResponseInterceptor>();
        ri3.Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("ri3"))
            .Returns(Task.CompletedTask);

        var handler = CreateHandler(() => Task.FromResult(ResponseBuilder.Empty()));

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            new[] { ri1.Object, ri2.Object, ri3.Object },
            _loggerFactory.CreateLogger<RequestPipeline>());

        await pipeline.ExecuteAsync(handler, CreateSkillRequest(), CreateAuthenticatableContext(), null, CancellationToken.None);

        // Reverse order: ri3, ri2, ri1
        Assert.Equal(new List<string> { "ri3", "ri2", "ri1" }, order);
    }

    [Fact]
    public async Task Pipeline_ResponseInterceptorException_DoesNotFailPipeline()
    {
        var handler = CreateHandler(() => Task.FromResult(ResponseBuilder.Tell("ok")));
        var secondInterceptorCalled = false;

        var failingInterceptor = new Mock<IResponseInterceptor>();
        failingInterceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var secondInterceptor = new Mock<IResponseInterceptor>();
        secondInterceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => secondInterceptorCalled = true)
            .Returns(Task.CompletedTask);

        // failingInterceptor registered first, runs last (reverse order). Second runs first.
        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            new[] { failingInterceptor.Object, secondInterceptor.Object },
            _loggerFactory.CreateLogger<RequestPipeline>());

        // Should not throw
        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(secondInterceptorCalled, "Second response interceptor should still run after first one fails");
    }

    [Fact]
    public async Task Pipeline_NullHandlerResponse_ReturnsResponseBuilderEmpty()
    {
        var handler = CreateHandler(() => Task.FromResult<SkillResponse>(null!));

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.NotNull(result);
        // ResponseBuilder.Empty() produces a response with an empty ResponseBody
        Assert.NotNull(result.Response);
    }

    [Fact]
    public async Task Pipeline_ShortCircuitWithNullResponse_ReturnsResponseBuilderEmpty()
    {
        var interceptor = new Mock<IRequestInterceptor>();
        interceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Returns<RequestContext, CancellationToken>((ctx, _) =>
            {
                ctx.Response = null;
                return Task.FromResult(false);
            });

        var handler = CreateHandler(() => Task.FromResult(ResponseBuilder.Empty()));

        var pipeline = new RequestPipeline(
            new[] { interceptor.Object },
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.NotNull(result.Response);
    }

    // =====================================================================
    // LoggingRequestInterceptor tests
    // =====================================================================

    [Fact]
    public async Task LoggingRequestInterceptor_SetsStartedAt()
    {
        var before = DateTimeOffset.UtcNow;
        var interceptor = new LoggingRequestInterceptor(_loggerFactory.CreateLogger<LoggingRequestInterceptor>());
        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler());

        await interceptor.ProcessAsync(ctx, CancellationToken.None);
        var after = DateTimeOffset.UtcNow;

        Assert.True(ctx.StartedAt >= before, "StartedAt should be >= time before ProcessAsync");
        Assert.True(ctx.StartedAt <= after, "StartedAt should be <= time after ProcessAsync");
    }

    [Fact]
    public async Task LoggingRequestInterceptor_ReturnsTrue()
    {
        var interceptor = new LoggingRequestInterceptor(_loggerFactory.CreateLogger<LoggingRequestInterceptor>());
        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler());

        var result = await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.True(result);
    }

    [Fact]
    public async Task LoggingRequestInterceptor_SetsCorrelationId()
    {
        var interceptor = new LoggingRequestInterceptor(_loggerFactory.CreateLogger<LoggingRequestInterceptor>());
        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler());

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.NotEmpty(ctx.CorrelationId);
        Assert.Equal(8, ctx.CorrelationId.Length);
        Assert.Matches("^[0-9a-f]{8}$", ctx.CorrelationId);
    }

    [Fact]
    public async Task LoggingRequestInterceptor_GeneratesUniqueCorrelationIds()
    {
        var interceptor = new LoggingRequestInterceptor(_loggerFactory.CreateLogger<LoggingRequestInterceptor>());

        var ctx1 = new RequestContext(CreateSkillRequest(), CreateAuthenticatableContext(), null, CreatePlaceholderHandler());
        var ctx2 = new RequestContext(CreateSkillRequest(), CreateAuthenticatableContext(), null, CreatePlaceholderHandler());

        await interceptor.ProcessAsync(ctx1, CancellationToken.None);
        await interceptor.ProcessAsync(ctx2, CancellationToken.None);

        Assert.NotEqual(ctx1.CorrelationId, ctx2.CorrelationId);
    }

    // =====================================================================
    // LoggingResponseInterceptor tests
    // =====================================================================

    [Fact]
    public async Task LoggingResponseInterceptor_DoesNotThrow()
    {
        var interceptor = new LoggingResponseInterceptor(_loggerFactory.CreateLogger<LoggingResponseInterceptor>());
        var ctx = new RequestContext(
            CreateSkillRequest("IntentRequest"),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler())
        {
            StartedAt = DateTimeOffset.UtcNow
        };

        // Should complete without exception
        await interceptor.ProcessAsync(ctx, CancellationToken.None);
    }

    [Fact]
    public async Task LoggingResponseInterceptor_WithElapsedInterval_LogsCorrectly()
    {
        var interceptor = new LoggingResponseInterceptor(_loggerFactory.CreateLogger<LoggingResponseInterceptor>());
        var ctx = new RequestContext(
            CreateSkillRequest("IntentRequest"),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler())
        {
            StartedAt = DateTimeOffset.UtcNow.AddMilliseconds(-500)
        };

        // Should not throw even with a significant elapsed time
        await interceptor.ProcessAsync(ctx, CancellationToken.None);
    }

    [Fact]
    public async Task LoggingResponseInterceptor_CanAccessCorrelationId()
    {
        var reqInterceptor = new LoggingRequestInterceptor(_loggerFactory.CreateLogger<LoggingRequestInterceptor>());
        var respInterceptor = new LoggingResponseInterceptor(_loggerFactory.CreateLogger<LoggingResponseInterceptor>());
        var ctx = new RequestContext(
            CreateSkillRequest("IntentRequest"),
            CreateAuthenticatableContext(),
            null,
            CreatePlaceholderHandler());

        await reqInterceptor.ProcessAsync(ctx, CancellationToken.None);
        Assert.NotEmpty(ctx.CorrelationId);

        // Response interceptor should not throw when CorrelationId is set
        await respInterceptor.ProcessAsync(ctx, CancellationToken.None);
    }

    // =====================================================================
    // SessionAttributesInterceptor tests
    // =====================================================================

    [Fact]
    public async Task SessionAttributesInterceptor_MergesAttributesWhenResponseHasNone()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var incomingAttrs = new Dictionary<string, object>
        {
            { "disambiguation_index", 2 },
            { "media_type", "Audio" }
        };

        // NOTE: Tell sets shouldEndSession=true, but the preserve test below is the one
        // that pins the session-ending behavior. This test now needs an open-session
        // response for the merge to apply (Ask leaves shouldEndSession=false).
        var response = ResponseBuilder.Ask("test", new Reprompt("test reprompt"));
        Assert.Null(response.SessionAttributes);

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CreatePlaceholderHandler());
        ctx.Response = response;

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.NotNull(ctx.Response.SessionAttributes);
        Assert.Equal(2, ctx.Response.SessionAttributes.Count);
        Assert.Equal(2, ctx.Response.SessionAttributes["disambiguation_index"]);
        Assert.Equal("Audio", ctx.Response.SessionAttributes["media_type"]);
    }

    // JF-387: session attributes on a response that ENDS the session are semantically
    // dead weight (the session dies, attributes are dropped), and they made the
    // interactive-session play response differ from the byte-equivalent one-shot one
    // (which carries no attributes because its session was new). "alexa stop" after a
    // FindSong-flow play was claimed by the device instead of routing PauseIntent to the
    // skill; the one-shot path worked. Eliminating the one observable difference between
    // the two play responses.
    [Fact]
    public async Task SessionAttributesInterceptor_SessionEndingResponse_DoesNotCopyAttributes()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var incomingAttrs = new Dictionary<string, object>
        {
            { "FindSongSessionData", "{\"State\":1,\"ArtistId\":\"abc\"}" },
            { "resume_state", "{\"itemId\":\"xyz\"}" }
        };

        var response = ResponseBuilder.Tell("In riproduzione");
        Assert.True(response.Response.ShouldEndSession);

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CreatePlaceholderHandler());
        ctx.Response = response;

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Null(ctx.Response.SessionAttributes);
    }

    [Fact]
    public async Task SessionAttributesInterceptor_DoesNotOverwriteExistingKeys()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var incomingAttrs = new Dictionary<string, object>
        {
            { "shared_key", "incoming_value" },
            { "incoming_only", "present" }
        };

        var response = ResponseBuilder.Ask("test", new Reprompt("test reprompt"));
        response.SessionAttributes = new Dictionary<string, object>
        {
            { "shared_key", "existing_value" },
            { "response_only", "kept" }
        };

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CreatePlaceholderHandler());
        ctx.Response = response;

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Equal(3, ctx.Response.SessionAttributes.Count);
        Assert.Equal("existing_value", ctx.Response.SessionAttributes["shared_key"]);
        Assert.Equal("present", ctx.Response.SessionAttributes["incoming_only"]);
        Assert.Equal("kept", ctx.Response.SessionAttributes["response_only"]);
    }

    // JF-394: a response can mark incoming attribute keys for REMOVAL via the
    // __remove_attributes marker. Without it, keys the flow considers concluded
    // (e.g. resume_state after the user declines) ride along forever and a later
    // stray "yes" acts on stale state.
    [Fact]
    public async Task SessionAttributesInterceptor_RemovalMarker_DropsListedIncomingKeys()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var incomingAttrs = new Dictionary<string, object>
        {
            { "resume_state", "{\"itemId\":\"xyz\"}" },
            { "media_type", "Audio" }
        };

        var response = ResponseBuilder.Ask("test", new Reprompt("test reprompt"));
        response.SessionAttributes = new Dictionary<string, object>
        {
            { SessionAttributeRemoval.MarkerKey, new List<object> { "resume_state" } }
        };

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CreatePlaceholderHandler());
        ctx.Response = response;

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.False(ctx.Response.SessionAttributes.ContainsKey("resume_state"));
        Assert.True(ctx.Response.SessionAttributes.ContainsKey("media_type"));
        // The marker itself must not leak to Alexa
        Assert.False(ctx.Response.SessionAttributes.ContainsKey(SessionAttributeRemoval.MarkerKey));
    }

    // Marker naming a key that is NOT in the incoming attributes: no crash, marker stripped.
    [Fact]
    public async Task SessionAttributesInterceptor_RemovalMarker_UnknownKey_NoCrashMarkerStripped()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var incomingAttrs = new Dictionary<string, object>
        {
            { "media_type", "Audio" }
        };

        var response = ResponseBuilder.Ask("test", new Reprompt("test reprompt"));
        response.SessionAttributes = new Dictionary<string, object>
        {
            { SessionAttributeRemoval.MarkerKey, new List<object> { "resume_state" } }
        };

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CreatePlaceholderHandler());
        ctx.Response = response;

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.Response.SessionAttributes);
        Assert.Equal("Audio", ctx.Response.SessionAttributes["media_type"]);
    }

    // ========== JF-398: conversational-flow mutual exclusion ==========

    [Fact]
    public void ConversationalFlows_MarkOthersInactive_ListsAllOtherFlowKeys()
    {
        var response = ResponseBuilder.Ask("test", new Reprompt("reprompt"));
        response.SessionAttributes = new Dictionary<string, object>
        {
            { "disambig_matches", "[]" }
        };

        ConversationalFlows.MarkOthersInactive(response, ConversationalFlows.DisambiguationKeys);

        var marker = Assert.IsAssignableFrom<IEnumerable<object>>(response.SessionAttributes[SessionAttributeRemoval.MarkerKey]);
        var marked = marker.Cast<string>().ToList();
        Assert.Contains("FindSongSessionData", marked);
        Assert.Contains("resume_state", marked);
        Assert.Contains("pagination_state", marked);
        // Active flow's own keys are NOT marked
        Assert.DoesNotContain("disambig_matches", marked);
        Assert.DoesNotContain("disambig_index", marked);
        Assert.DoesNotContain("crossmedia_notfound_query", marked);
    }

    // A disambiguation Ask issued while resume + pagination state was incoming: after the
    // interceptor merge only the disambiguation flow may survive.
    [Fact]
    public async Task ConversationalFlows_DisambiguationAsk_SupersedesResumeAndPagination()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var incomingAttrs = new Dictionary<string, object>
        {
            { "resume_state", "{\"itemId\":\"xyz\"}" },
            { "pagination_state", "{\"type\":\"Artist\",\"currentOffset\":0}" }
        };

        var response = DisambiguationHelper.AskNextMatch(
            new List<DisambiguationHelper.MatchInfo>
            {
                new() { Id = Guid.NewGuid().ToString(), Name = "Pink Floyd" }
            },
            0,
            DisambiguationHelper.MediaTypeArtist,
            "en-US");

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CreatePlaceholderHandler());
        ctx.Response = response;

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.True(ctx.Response.SessionAttributes.ContainsKey("disambig_matches"));
        Assert.False(ctx.Response.SessionAttributes.ContainsKey("resume_state"));
        Assert.False(ctx.Response.SessionAttributes.ContainsKey("pagination_state"));
    }

    [Fact]
    public async Task SessionAttributesInterceptor_NoopsWhenSessionHasNoAttributes()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        // Empty attributes dictionary
        var session = CreateSession(new Dictionary<string, object>());
        var response = ResponseBuilder.Tell("test");
        response.SessionAttributes = new Dictionary<string, object> { { "existing", "value" } };

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            session,
            CreatePlaceholderHandler());
        ctx.Response = response;

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        // Should not have added anything
        Assert.Single(ctx.Response.SessionAttributes);
        Assert.Equal("value", ctx.Response.SessionAttributes["existing"]);
    }

    [Fact]
    public async Task SessionAttributesInterceptor_NoopsWhenSessionIsNull()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var response = ResponseBuilder.Tell("test");
        response.SessionAttributes = new Dictionary<string, object> { { "existing", "value" } };

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null, // null session
            CreatePlaceholderHandler());
        ctx.Response = response;

        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.Response.SessionAttributes);
        Assert.Equal("value", ctx.Response.SessionAttributes["existing"]);
    }

    [Fact]
    public async Task SessionAttributesInterceptor_NoopsWhenResponseIsNull()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var incomingAttrs = new Dictionary<string, object> { { "key", "value" } };

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CreatePlaceholderHandler());
        ctx.Response = null; // null response

        // Should not throw
        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Null(ctx.Response);
    }

    [Fact]
    public async Task SessionAttributesInterceptor_NoopsWhenResponseResponseBodyIsNull()
    {
        var interceptor = new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>());

        var incomingAttrs = new Dictionary<string, object> { { "key", "value" } };

        // SkillResponse with null Response body
        var response = new SkillResponse { Version = "1.0", Response = null };

        var ctx = new RequestContext(
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CreatePlaceholderHandler());
        ctx.Response = response;

        // Should not throw
        await interceptor.ProcessAsync(ctx, CancellationToken.None);

        Assert.Null(ctx.Response.SessionAttributes);
    }

    // =====================================================================
    // Integration-style: full pipeline with real interceptors
    // =====================================================================

    [Fact]
    public async Task FullPipeline_LoggingAndSessionInterceptors_WorkTogether()
    {
        var incomingAttrs = new Dictionary<string, object>
        {
            { "state", "disambiguating" }
        };

        var handlerResponse = ResponseBuilder.Ask("picking", new Reprompt("picking?"));
        var handlerCalled = false;

        var handler = CreateHandler(() =>
        {
            handlerCalled = true;
            return Task.FromResult(handlerResponse);
        });

        var pipeline = new RequestPipeline(
            new IRequestInterceptor[]
            {
                new LoggingRequestInterceptor(_loggerFactory.CreateLogger<LoggingRequestInterceptor>())
            },
            new IResponseInterceptor[]
            {
                new LoggingResponseInterceptor(_loggerFactory.CreateLogger<LoggingResponseInterceptor>()),
                new SessionAttributesInterceptor(_loggerFactory.CreateLogger<SessionAttributesInterceptor>())
            },
            _loggerFactory.CreateLogger<RequestPipeline>());

        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest("IntentRequest"),
            CreateAuthenticatableContext(),
            CreateSession(incomingAttrs),
            CancellationToken.None);

        Assert.True(handlerCalled);
        Assert.Same(handlerResponse, result);

        // SessionAttributesInterceptor (registered second, runs first in reverse)
        // should have merged session attributes into the response
        Assert.NotNull(result.SessionAttributes);
        Assert.Equal("disambiguating", result.SessionAttributes["state"]);
    }

    [Fact]
    public async Task FullPipeline_ShortCircuitPreventsHandlerAndResponseInterceptors()
    {
        var responseInterceptorCalled = false;
        var handlerCalled = false;

        var blockingInterceptor = new Mock<IRequestInterceptor>();
        blockingInterceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Returns<RequestContext, CancellationToken>((ctx, _) =>
            {
                ctx.Response = ResponseBuilder.Tell("blocked");
                return Task.FromResult(false);
            });

        var responseInterceptor = new Mock<IResponseInterceptor>();
        responseInterceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => responseInterceptorCalled = true)
            .Returns(Task.CompletedTask);

        var handler = CreateHandler(() =>
        {
            handlerCalled = true;
            return Task.FromResult(ResponseBuilder.Empty());
        });

        var pipeline = new RequestPipeline(
            new[] { blockingInterceptor.Object },
            new[] { responseInterceptor.Object },
            _loggerFactory.CreateLogger<RequestPipeline>());

        var result = await pipeline.ExecuteAsync(
            handler,
            CreateSkillRequest(),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.False(handlerCalled, "Handler should not be called on short-circuit");
        Assert.False(responseInterceptorCalled, "Response interceptors should not run on short-circuit");
        Assert.Equal("blocked", ((PlainTextOutputSpeech)result.Response.OutputSpeech).Text);
    }

    [Fact]
    public async Task FullPipeline_CorrelationIdFlowsToEnd()
    {
        string? capturedCorrelationId = null;

        var capturingInterceptor = new Mock<IResponseInterceptor>();
        capturingInterceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback<RequestContext, CancellationToken>((ctx, _) => capturedCorrelationId = ctx.CorrelationId)
            .Returns(Task.CompletedTask);

        var pipeline = new RequestPipeline(
            new IRequestInterceptor[]
            {
                new LoggingRequestInterceptor(_loggerFactory.CreateLogger<LoggingRequestInterceptor>())
            },
            new IResponseInterceptor[]
            {
                capturingInterceptor.Object
            },
            _loggerFactory.CreateLogger<RequestPipeline>());

        await pipeline.ExecuteAsync(
            CreateHandler(() => Task.FromResult(ResponseBuilder.Tell("ok"))),
            CreateSkillRequest("IntentRequest"),
            CreateAuthenticatableContext(),
            null,
            CancellationToken.None);

        Assert.NotNull(capturedCorrelationId);
        Assert.NotEmpty(capturedCorrelationId);
        Assert.Equal(8, capturedCorrelationId.Length);
        Assert.Matches("^[0-9a-f]{8}$", capturedCorrelationId);
    }

    // ---------------------------------------------------------------------
    // JF-699 item 1: the JF-687 stream-token refusal is a TYPED exception the
    // pipeline translates ONCE (the SkillWarmingUpException precedent). These pins
    // hold the translation contract: intent requests answer the localized Tell in
    // the REQUEST's own locale (the per-call-site locale threading is gone), Alexa
    // event requests answer the speechless keep-alive (Amazon rejects outputSpeech
    // on event responses, the JF-507 INVALID_RESPONSE lesson (the pre-JF-699
    // builder-returned Tell was latently invalid there); the handler tail after the
    // refusing builder call never runs, and the response interceptors still run.
    // ---------------------------------------------------------------------

    /// <summary>
    /// A REAL refusing builder call inside the handler: the handler's post-builder
    /// tail (the flag write) must never run, and the pipeline answers the localized
    /// Tell in the request locale.
    /// </summary>
    [Fact]
    public async Task Pipeline_TranslatesStreamTokenRefusalToLocalizedTell_SkipsHandlerTail()
    {
        _config.StreamTokenSecret = string.Empty;
        TestHelpers.SetServerAddress(_config, "https://test.example.com");
        bool tailRan = false;

        var song = TestHelpers.CreateSong();
        var user = TestHelpers.CreateTestUser(jellyfinToken: "tok");
        var launch = TestHelpers.CreateLaunchBuilder(_config);
        var source = launch.ResolveAudioLaunchSource(song, song.Id.ToString(), user, 0, ratePerMille: 1500);

        var handler = CreateHandler(() =>
        {
            var response = launch.BuildAudioPlayerResponse(
                global::Alexa.NET.Response.Directive.PlayBehavior.ReplaceAll, source, song.Id.ToString(), song, user, null);
            tailRan = true;
            return Task.FromResult(response);
        });

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var request = new IntentRequest { Locale = "it-IT" };
        request.Type = "IntentRequest";

        SkillResponse result = await pipeline.ExecuteAsync(handler, request, CreateAuthenticatableContext(), null, CancellationToken.None);

        Assert.False(tailRan, "the handler tail after the refusing builder call must never run (JF-699 item 1)");
        Assert.True(result.Response.ShouldEndSession, "the translated refusal is a Tell");
        Assert.False(
            Jellyfin.Plugin.AlexaSkill.Alexa.Util.PlaybackLaunchBuilder.HasLaunchDirective(result),
            "a refused launch must not deliver any playback directive");
        var speech = Assert.IsType<PlainTextOutputSpeech>(result.Response.OutputSpeech);
        Assert.Equal(
            Jellyfin.Plugin.AlexaSkill.Alexa.Locale.ResponseStrings.Get("StreamTokenNotConfigured", "it-IT"),
            speech.Text);
    }

    /// <summary>
    /// The locale comes from the request alone (the JF-693 per-call-site threading
    /// seam is deleted): a request without a locale answers the en-US default, the
    /// same default GetLocalePublic applies everywhere else.
    /// </summary>
    [Fact]
    public async Task Pipeline_StreamTokenRefusal_LocalelessRequest_AnswersEnUs()
    {
        var handler = CreateHandler(() =>
            throw new StreamTokenNotConfiguredException());

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var request = CreateSkillRequest("IntentRequest");
        Assert.True(string.IsNullOrEmpty(request.Locale));

        SkillResponse result = await pipeline.ExecuteAsync(handler, request, CreateAuthenticatableContext(), null, CancellationToken.None);

        var speech = Assert.IsType<PlainTextOutputSpeech>(result.Response.OutputSpeech);
        Assert.Equal(
            Jellyfin.Plugin.AlexaSkill.Alexa.Locale.ResponseStrings.Get("StreamTokenNotConfigured", "en-US"),
            speech.Text);
    }

    /// <summary>
    /// An Alexa EVENT request (the PlaybackNearlyFinished rate-continuation enqueue
    /// is the reachable refusal shape there: atempo URLs are token-gated) gets the
    /// speechless keep-alive, because Amazon rejects outputSpeech on event responses.
    /// </summary>
    [Fact]
    public async Task Pipeline_StreamTokenRefusal_OnEventRequest_AnswersKeepAlive()
    {
        var handler = CreateHandler(() =>
            throw new StreamTokenNotConfiguredException());

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var request = new AudioPlayerRequest { Locale = "it-IT" };
        request.Type = "AudioPlayerPlaybackNearlyFinishedRequest";

        SkillResponse result = await pipeline.ExecuteAsync(handler, request, CreateAuthenticatableContext(), null, CancellationToken.None);

        Assert.Null(result.Response.OutputSpeech);
        Assert.False(
            Jellyfin.Plugin.AlexaSkill.Alexa.Util.PlaybackLaunchBuilder.HasLaunchDirective(result),
            "the event-request keep-alive carries no playback directive");
        Assert.Null(result.Response.ShouldEndSession);
    }

    /// <summary>
    /// JF-921: the unplayable-audio-launch refusal joins the translation family (a
    /// new refusal is a TYPE, never a catch block): a live-TV or zero-duration item
    /// refused at the BuildAudioPlayerResponse chokepoint answers the localized
    /// MediaTypeNotAvailable Tell in the request's locale, the same wording the
    /// live-TV stream resolver's own refusal uses, and no playback directive rides
    /// the answer.
    /// </summary>
    [Fact]
    public async Task Pipeline_TranslatesUnplayableAudioLaunchRefusalToLocalizedTell()
    {
        var channel = new MediaBrowser.Controller.LiveTv.LiveTvChannel
        {
            Name = "100% NEWS (576p)",
            Id = Guid.NewGuid()
        };
        var user = TestHelpers.CreateTestUser(jellyfinToken: "tok");
        var launch = TestHelpers.CreateLaunchBuilder(_config);
        string staticUrl = $"https://test.example.com/Audio/{channel.Id}/stream?static=true&api_key=tok";

        var handler = CreateHandler(() => Task.FromResult(launch.BuildAudioPlayerResponse(
            global::Alexa.NET.Response.Directive.PlayBehavior.ReplaceAll,
            staticUrl,
            channel.Id.ToString(),
            channel,
            user,
            null)));

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            Array.Empty<IResponseInterceptor>(),
            _loggerFactory.CreateLogger<RequestPipeline>());

        var request = new IntentRequest { Locale = "it-IT" };
        request.Type = "IntentRequest";

        SkillResponse result = await pipeline.ExecuteAsync(handler, request, CreateAuthenticatableContext(), null, CancellationToken.None);

        Assert.True(result.Response.ShouldEndSession, "the translated refusal is a Tell");
        Assert.False(
            Jellyfin.Plugin.AlexaSkill.Alexa.Util.PlaybackLaunchBuilder.HasLaunchDirective(result),
            "a refused launch must not deliver any playback directive");
        var speech = Assert.IsType<PlainTextOutputSpeech>(result.Response.OutputSpeech);
        Assert.Equal(
            Jellyfin.Plugin.AlexaSkill.Alexa.Locale.ResponseStrings.Get("MediaTypeNotAvailable", "it-IT"),
            speech.Text);
    }

    /// <summary>
    /// The warming-precedent interceptor stance: logging/metrics response
    /// interceptors still run after the translation (and the refusal sets
    /// SkipColdLibraryWork so DynamicEntities skips its library queries).
    /// </summary>
    [Fact]
    public async Task Pipeline_StreamTokenRefusal_ResponseInterceptorsStillRun_SkipsColdLibraryWork()
    {
        bool interceptorRan = false;
        bool? skipColdSeen = null;
        var interceptor = new Mock<IResponseInterceptor>();
        interceptor
            .Setup(i => i.ProcessAsync(It.IsAny<RequestContext>(), It.IsAny<CancellationToken>()))
            .Callback<RequestContext, CancellationToken>((ctx, _) =>
            {
                interceptorRan = true;
                skipColdSeen = ctx.SkipColdLibraryWork;
            })
            .Returns(Task.CompletedTask);

        var handler = CreateHandler(() =>
            throw new StreamTokenNotConfiguredException());

        var pipeline = new RequestPipeline(
            Array.Empty<IRequestInterceptor>(),
            new[] { interceptor.Object },
            _loggerFactory.CreateLogger<RequestPipeline>());

        await pipeline.ExecuteAsync(handler, CreateSkillRequest("IntentRequest"), CreateAuthenticatableContext(), null, CancellationToken.None);

        Assert.True(interceptorRan, "response interceptors must still run after the refusal translation");
        Assert.True(skipColdSeen == true, "the refusal must set SkipColdLibraryWork (the warming stance)");
    }
}
