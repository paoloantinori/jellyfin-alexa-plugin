using System;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.ModelDeployment;
using Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Controller;
using Jellyfin.Plugin.AlexaSkill.Entities;
using Jellyfin.Plugin.AlexaSkill.Diagnostics;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Controller;

/// <summary>
/// JF-950 item 1, the controller half: the implicit-grant response carries a
/// random token (never the user id), the stored entry is the hash, the revoke
/// endpoint removes the entry and persists, and the token resolves back
/// through the same configuration object the request controller reads.
/// </summary>
[Collection("Plugin")]
public class LinkingTokenFlowTests : PluginTestBase, IDisposable
{
    private const string TestClientId = "jf950-flow-client-id";
    private const string TestState = "opaque-state-1";

    private readonly ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;
    private readonly Mock<ISessionManager> _sessionManager = new();

    private static string ExpectedHash(string token)
        => TestHelpers.Sha256Hex(token);

    public LinkingTokenFlowTests()
    {
        TestHelpers.EnsurePluginInstance(
            new PluginConfiguration { AccountLinkingClientId = TestClientId },
            _loggerFactory,
            c => c.AccountLinkingClientId = TestClientId,
            "jf950-linking-flow");

        Plugin.Instance!.Configuration.Users.Clear();
    }

    public void Dispose()
    {
        // NullLoggerFactory.Instance is a shared stateless singleton; only the
        // shared config cleanup matters here.
        Plugin.Instance!.Configuration.Users.Clear();
    }

    private Entities.User AddPluginUser(Guid jellyfinUserId)
    {
        var user = new Entities.User
        {
            Id = jellyfinUserId,
            InvocationName = "test",
            UserSkill = new UserSkill { SkillId = "amzn1.ask.skill.jf950" }
        };
        Plugin.Instance!.Configuration.AddUser(user);
        return user;
    }

    private AlexaSkillController BuildSkillController(Guid jellyfinUserId)
    {
        var authResult = new MediaBrowser.Controller.Authentication.AuthenticationResult
        {
            AccessToken = "jf-session-token",
            User = new UserDto { Id = jellyfinUserId, Name = "paolo" }
        };
        _sessionManager
            .Setup(s => s.AuthenticateNewSession(It.IsAny<AuthenticationRequest>()))
            .ReturnsAsync(authResult);

        return new AlexaSkillController(
            new Mock<IUserManager>().Object,
            _sessionManager.Object,
            _loggerFactory,
            new RequestCounters(),
            new RequestPipeline(
                Enumerable.Empty<IRequestInterceptor>(),
                Enumerable.Empty<IResponseInterceptor>(),
                _loggerFactory.CreateLogger<RequestPipeline>()),
            Enumerable.Empty<BaseHandler>(),
            // No cast dispatcher: the linking-token POST route never reaches
            // the post-pipeline seam.
            null);
    }

    private Task<ActionResult> PostLinkingAsync(AlexaSkillController controller)
    {
        string csrf = Plugin.Instance!.CsrfTokenHandler.GetNewCsrfToken().Token;
        string redirectUri = Config.ValidRedirectUrls[0] + "vendor123";
        return controller.PostAccountLinking(csrf, "paolo", "password", TestClientId, redirectUri, TestState);
    }

    /// <summary>
    /// The mint half of the wire contract: the fragment's access_token is a
    /// fresh 64-hex random token, the user GUID is gone from the fragment,
    /// and only the SHA-256 hash lands in the stored config.
    /// </summary>
    [Fact]
    public async Task PostAccountLinking_IssuesRandomToken_NotTheUserId()
    {
        Guid jellyfinUserId = Guid.NewGuid();
        Entities.User user = AddPluginUser(jellyfinUserId);
        AlexaSkillController controller = BuildSkillController(jellyfinUserId);

        RedirectResult redirect = Assert.IsType<RedirectResult>(await PostLinkingAsync(controller));

        Assert.StartsWith(Config.ValidRedirectUrls[0] + "vendor123#", redirect.Url, StringComparison.Ordinal);
        System.Text.RegularExpressions.Match tokenMatch = Regex.Match(redirect.Url, "access_token=([0-9A-F]{64})");
        Assert.True(tokenMatch.Success, $"fragment must carry a 64-hex token: {redirect.Url}");
        string token = tokenMatch.Groups[1].Value;

        // The identifier is no longer the credential Amazon holds.
        Assert.DoesNotContain(jellyfinUserId.ToString(), redirect.Url);
        // The fragment contract around it is unchanged.
        Assert.Contains("token_type=Bearer", redirect.Url, StringComparison.Ordinal);
        Assert.Contains("state=" + Uri.EscapeDataString(TestState), redirect.Url, StringComparison.Ordinal);

        // Only the hash is stored, alongside the (unchanged) JellyfinToken flow.
        Assert.NotNull(user.ApiTokens);
        Assert.Single(user.ApiTokens!);
        Assert.Equal(ExpectedHash(token), user.ApiTokens[0].TokenHash);
        Assert.Equal("jf-session-token", user.JellyfinToken);
    }

    /// <summary>
    /// The resolve half: a token minted through the REAL linking response maps
    /// back to its user through the exact store call the request controller's
    /// access-token path makes, against the live configuration object that
    /// controller reads; after revocation it resolves to nobody.
    /// </summary>
    [Fact]
    public async Task MintedToken_ResolvesThroughRequestPathStore_RevokedDoesNot()
    {
        Guid jellyfinUserId = Guid.NewGuid();
        Entities.User user = AddPluginUser(jellyfinUserId);
        AlexaSkillController controller = BuildSkillController(jellyfinUserId);

        RedirectResult redirect = Assert.IsType<RedirectResult>(await PostLinkingAsync(controller));
        string token = Regex.Match(redirect.Url, "access_token=([0-9A-F]{64})").Groups[1].Value;

        bool resolved = LinkingTokenStore.TryResolve(Plugin.Instance!.Configuration, token, out var resolvedUser);
        Assert.True(resolved);
        Assert.Same(user, resolvedUser);

        Assert.True(LinkingTokenStore.Revoke(user, ExpectedHash(token)));
        Assert.False(LinkingTokenStore.TryResolve(Plugin.Instance!.Configuration, token, out var afterRevoke));
        Assert.Null(afterRevoke);
    }

    /// <summary>
    /// A revocation through the endpoint removes the entry AND persists (the
    /// framework serializer sees the save), so the revocation survives a restart.
    /// </summary>
    [Fact]
    public void RevokeLinkingToken_RemovesEntry_AndPersists()
    {
        Guid jellyfinUserId = Guid.NewGuid();
        Entities.User user = AddPluginUser(jellyfinUserId);
        string token = LinkingTokenStore.IssueToken(user);
        ConfigurationController controller = BuildConfigurationController();

        int savesBefore = TestHelpers.ConfigSerializerMock!.Invocations.Count;

        ActionResult result = controller.RevokeLinkingToken(jellyfinUserId.ToString(), ExpectedHash(token));

        Assert.IsType<OkResult>(result);
        Assert.Empty(user.ApiTokens!);
        Assert.False(LinkingTokenStore.TryResolve(Plugin.Instance!.Configuration, token, out _));
        Assert.Equal(
            savesBefore + 1,
            TestHelpers.ConfigSerializerMock.Invocations.Count);
    }

    [Fact]
    public void RevokeLinkingToken_UnknownHash_Answers404_NoPersist()
    {
        Guid jellyfinUserId = Guid.NewGuid();
        Entities.User user = AddPluginUser(jellyfinUserId);
        string token = LinkingTokenStore.IssueToken(user);
        ConfigurationController controller = BuildConfigurationController();

        int savesBefore = TestHelpers.ConfigSerializerMock!.Invocations.Count;

        JsonResult result = Assert.IsType<JsonResult>(controller.RevokeLinkingToken(jellyfinUserId.ToString(), ExpectedHash(token + "x")));

        Assert.Equal(404, result.StatusCode);
        Assert.Single(user.ApiTokens!);
        Assert.Equal(savesBefore, TestHelpers.ConfigSerializerMock.Invocations.Count);
    }

    [Fact]
    public void RevokeLinkingToken_UnknownUser_Answers404()
    {
        ConfigurationController controller = BuildConfigurationController();

        JsonResult result = Assert.IsType<JsonResult>(controller.RevokeLinkingToken(Guid.NewGuid().ToString(), "DEADBEEF"));

        Assert.Equal(404, result.StatusCode);
    }

    private ConfigurationController BuildConfigurationController()
    {
        return new ConfigurationController(
            Mock.Of<IUserManager>(),
            Mock.Of<ISessionManager>(),
            Mock.Of<ILibraryManager>(),
            _loggerFactory,
            new ModelDeploymentManager(
                Mock.Of<IHttpClientFactory>(),
                _loggerFactory.CreateLogger<ModelDeploymentManager>()),
            Mock.Of<IInteractionModelRedeployer>(),
            new CatalogLivenessChecker(_loggerFactory.CreateLogger<CatalogLivenessChecker>()),
            Mock.Of<MediaBrowser.Model.Tasks.ITaskManager>());
    }
}
