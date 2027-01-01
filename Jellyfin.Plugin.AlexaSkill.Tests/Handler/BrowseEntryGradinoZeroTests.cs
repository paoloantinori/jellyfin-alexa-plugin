using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Apl;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Xunit;
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using EntitiesUser = Jellyfin.Plugin.AlexaSkill.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// The gradino-zero browse-entry tests (JF-1027 arena approach, step zero): the
/// matcher's exact-word contract, the BrowseLibraryIntentHandler early branch
/// (match delegates, non-match and every other category byte-identical), and
/// the two shared services the branch delegates to, callable WITHOUT the
/// phase-4/5 intents.
/// </summary>
[Collection("Plugin")]
public class BrowseEntryGradinoZeroTests : PluginTestBase
{
    private readonly Mock<ISessionManager> _sessionManagerMock;
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly Mock<IUserManager> _userManagerMock;
    private readonly PluginConfiguration _config;
    private readonly ILoggerFactory _loggerFactory;

    public BrowseEntryGradinoZeroTests()
    {
        _sessionManagerMock = new Mock<ISessionManager>();
        _libraryManagerMock = new Mock<ILibraryManager>();
        _userManagerMock = new Mock<IUserManager>();
        _config = new PluginConfiguration();
        TestHelpers.SetServerAddress(_config, "https://test.example.com");
        _loggerFactory = LoggerFactory.Create(b => { });
        // The APL flags ride the config itself: EnsurePluginInstance installs
        // this config verbatim on first construction (the phase-5 test's
        // SetFlag lesson, mirrored), so the APL-gated picker leg opens.
        _config.AplVisualsEnabled = true;
        _config.AplEnhancedScreens = true;
        TestHelpers.EnsurePluginInstance(
            _config,
            _loggerFactory,
            c =>
            {
                c.AplVisualsEnabled = true;
                c.AplEnhancedScreens = true;
            },
            "browse-entry-gradino-zero-tests");
    }

    private BrowseLibraryIntentHandler CreateHandler()
        => new(
            _sessionManagerMock.Object,
            _config,
            _libraryManagerMock.Object,
            _userManagerMock.Object,
            _loggerFactory);

    private static IntentRequest CreateBrowseRequest(string? category, string locale = "it-IT", string? filter = null)
    {
        var intent = new Intent { Name = IntentNames.BrowseLibrary };
        intent.Slots = new Dictionary<string, global::Alexa.NET.Request.Slot>();
        if (category != null)
        {
            intent.Slots["browse_category"] = new global::Alexa.NET.Request.Slot { Name = "browse_category", Value = category };
        }

        if (filter != null)
        {
            intent.Slots["filter"] = new global::Alexa.NET.Request.Slot { Name = "filter", Value = filter };
        }

        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

    private static EntitiesUser CreateUser() => TestHelpers.CreateTestUser();

    private void SetupUserMock()
        => _userManagerMock.Setup(u => u.GetUserById(It.IsAny<Guid>()))
            .Returns(TestHelpers.CreateJellyfinUser());

    private static string? Speech(SkillResponse response)
        => (response.Response.OutputSpeech as PlainTextOutputSpeech)?.Text
            ?? (response.Response.OutputSpeech as SsmlOutputSpeech)?.Ssml;

    // ------------------------------------------------------------------
    // The matcher: normalization and exact-word matching
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("le impostazioni", "impostazioni")]
    [InlineData("le mie impostazioni", "impostazioni")]
    [InlineData("impostazioni", "impostazioni")]
    [InlineData("le stanze", "stanze")]
    [InlineData("stanze", "stanze")]
    [InlineData("gli artisti", "artisti")]
    [InlineData("IMPOSTAZIONI", "impostazioni")]
    [InlineData("impostazioni del server", "impostazioni del server")]
    [InlineData("le mie", null)]
    public void Normalize_StripsTheLeadingArticlesAndPossessives(string input, string? expected)
        => Assert.Equal(expected, BrowseEntryMatcher.Normalize(input));

    [Theory]
    [InlineData("le impostazioni", "it-IT", BrowseEntryTarget.Settings)]
    [InlineData("le mie impostazioni", "it-IT", BrowseEntryTarget.Settings)]
    [InlineData("impostazioni", "it-IT", BrowseEntryTarget.Settings)]
    [InlineData("le stanze", "it-IT", BrowseEntryTarget.CastTargets)]
    [InlineData("stanze", "it-IT", BrowseEntryTarget.CastTargets)]
    [InlineData("impostazioni del server", "it-IT", BrowseEntryTarget.None)]
    [InlineData("le impostazioni", "en-US", BrowseEntryTarget.None)]
    [InlineData("impostazioni", "de-DE", BrowseEntryTarget.None)]
    [InlineData("artisti", "it-IT", BrowseEntryTarget.None)]
    [InlineData("film", "it-IT", BrowseEntryTarget.None)]
    [InlineData(null, "it-IT", BrowseEntryTarget.None)]
    public void Match_IsExactWord_OnItLocaleOnly(string? category, string locale, BrowseEntryTarget expected)
        => Assert.Equal(expected, BrowseEntryMatcher.Match(category, locale));

    // ------------------------------------------------------------------
    // The handler branch: match delegates, non-match is untouched
    // ------------------------------------------------------------------

    [Fact]
    public async Task HandleAsync_SettingsCategory_DelegatesToTheSettingsReadService()
    {
        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateBrowseRequest("le impostazioni"), TestHelpers.CreateTestContext(), CreateUser(), TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory), CancellationToken.None);

        string? speech = Speech(response);
        Assert.NotNull(speech);
        Assert.Contains(ResponseStrings.Get("QuerySettingsTitle", "it-IT"), speech);
        // Table-driven: every registered row is named in the speech.
        Assert.Contains(ResponseStrings.Get("SettingsPodcastAdvanceName", "it-IT"), speech);
        Assert.Contains(ResponseStrings.Get("SettingsPostPlayName", "it-IT"), speech);
        Assert.Contains(ResponseStrings.Get("SettingsAnnounceAudioPlaysName", "it-IT"), speech);
        Assert.True(response.Response.ShouldEndSession.HasValue == false || response.Response.ShouldEndSession.Value, "a settings ask is a session-closing Tell, not an open session");
    }

    [Fact]
    public async Task HandleAsync_CastTargetsCategory_DelegatesToThePickerService_AndDegradesWithoutTargets()
    {
        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateBrowseRequest("le stanze"), TestHelpers.CreateTestContext(), CreateUser(), TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory), CancellationToken.None);

        Assert.Equal(
            ResponseStrings.Get("CastNoTargetsConfigured", "it-IT"),
            Speech(response));
    }

    [Fact]
    public async Task HandleAsync_OtherCategories_StayUntouched()
    {
        // The ordinary path: an unrecognized category falls to the Ask, exactly
        // like the pre-branch behavior (no delegation, no progressive send).
        var handler = CreateHandler();
        SetupUserMock();
        var response = await handler.HandleAsync(
            CreateBrowseRequest("server"), TestHelpers.CreateTestContext(), CreateUser(), TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory), CancellationToken.None);

        Assert.Equal(
            ResponseStrings.Get("DidNotCatchBrowseCategory", "it-IT"),
            Speech(response));
    }

    [Fact]
    public async Task HandleAsync_FilterCarrierShape_StayUntouched()
    {
        // The branch never reads the filter slot: a filter-only carrier shape
        // keeps its JF-557 genre route (the genre query path, which asks for a
        // genre when the filter is a non-resolvable browse prompt shape here;
        // the assertion is the prompt, not the settings speech either way).
        var handler = CreateHandler();
        var response = await handler.HandleAsync(
            CreateBrowseRequest(null, filter: "rock"), TestHelpers.CreateTestContext(), CreateUser(), TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory), CancellationToken.None);

        string? speech = Speech(response);
        Assert.NotNull(speech);
        Assert.DoesNotContain(ResponseStrings.Get("QuerySettingsTitle", "it-IT"), speech, StringComparison.Ordinal);
        Assert.DoesNotContain(ResponseStrings.Get("CastPickerNames", "it-IT"), speech, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleAsync_SettingsCategoryOnAnotherLocale_StayUntouched()
    {
        var handler = CreateHandler();
        SetupUserMock();
        var response = await handler.HandleAsync(
            CreateBrowseRequest("le impostazioni", locale: "en-US"), TestHelpers.CreateTestContext(), CreateUser(), TestHelpers.CreateTestSession(_sessionManagerMock.Object, _loggerFactory), CancellationToken.None);

        // The locale gate: the same fill on en-US is the ordinary unrecognized Ask.
        Assert.Equal(
            ResponseStrings.Get("DidNotCatchBrowseCategory", "en-US"),
            Speech(response));
    }

    // ------------------------------------------------------------------
    // The settings-read service (shared, no intent required)
    // ------------------------------------------------------------------

    [Fact]
    public void SettingsReadService_ReadsEveryTableRow_ThroughTheReadSeam()
    {
        var user = CreateUser();
        var states = SettingsReadService.ReadStates(user, _config);

        Assert.Equal(3, states.Count);
        Assert.All(states, s => Assert.IsType<bool>(s.On));
    }

    [Fact]
    public void SettingsReadService_IsReadOnly()
    {
        var user = CreateUser();
        var postPlayBefore = user.PostPlayBehavior;
        var advanceBefore = user.PodcastEpisodeAdvance;
        var announceBefore = user.AnnounceAudioPlays;

        SettingsReadService.BuildSettingsResponse("it-IT", user, _config, TestHelpers.CreateTestContext(), _loggerFactory.CreateLogger("test"));

        Assert.Equal(postPlayBefore, user.PostPlayBehavior);
        Assert.Equal(advanceBefore, user.PodcastEpisodeAdvance);
        Assert.Equal(announceBefore, user.AnnounceAudioPlays);
    }

    [Fact]
    public void SettingsReadService_WithoutApl_AttachesNoDirective()
    {
        var response = SettingsReadService.BuildSettingsResponse("it-IT", CreateUser(), _config, TestHelpers.CreateTestContext(), _loggerFactory.CreateLogger("test"));

        Assert.Empty(response.Response.Directives.OfType<AplRenderDocumentDirective>());
    }

    // ------------------------------------------------------------------
    // The cast-target picker service (shared, no intent required)
    // ------------------------------------------------------------------

    [Fact]
    public void CastPickerService_CastDisabled_AnswersTheNoTargetsLine()
    {
        _config.CastEnabled = false;
        var response = CastTargetsPickerService.BuildPickerResponse(
            "it-IT", CreateUser(), _config, TestHelpers.CreateTestContext(), null, _loggerFactory.CreateLogger("test"));

        Assert.Equal(ResponseStrings.Get("CastNoTargetsConfigured", "it-IT"), Speech(response));
    }

    [Fact]
    public void CastPickerService_NoUsableTargets_AnswersTheNoTargetsLine()
    {
        _config.CastEnabled = true;
        var response = CastTargetsPickerService.BuildPickerResponse(
            "it-IT", CreateUser(), _config, TestHelpers.CreateTestContext(), null, _loggerFactory.CreateLogger("test"));

        Assert.Equal(ResponseStrings.Get("CastNoTargetsConfigured", "it-IT"), Speech(response));
    }

    [Fact]
    public void CastDispatcher_UsableCastTargetNames_FiltersBlankRows_AndDedupesByName()
    {
        _config.CastEnabled = true;
        _config.CastTargets = new System.Collections.ObjectModel.Collection<CastTargetDefinition>
        {
            new() { Name = "Cucina", Host = "h1" },
            new() { Name = "cucina", Host = "h2" },
            new() { Name = "  ", Host = "h3" },
            new() { Name = "Salotto", Host = "" }
        };

        var names = CastDispatcher.UsableCastTargetNames(_config);

        Assert.Equal(new[] { "Cucina" }, names);
    }

    [Fact]
    public void CastPickerService_WithoutApl_AnswersTheSpokenStatusList()
    {
        _config.CastEnabled = true;
        _config.CastTargets = new System.Collections.ObjectModel.Collection<CastTargetDefinition>
        {
            new() { Name = "Cucina", Host = "h1" },
            new() { Name = "Salotto", Host = "h2" }
        };

        var response = CastTargetsPickerService.BuildPickerResponse(
            "it-IT", CreateUser(), _config, TestHelpers.CreateTestContext(), null, _loggerFactory.CreateLogger("test"));

        Assert.Contains("Cucina", Speech(response), StringComparison.Ordinal);
        Assert.Empty(response.Response.Directives.OfType<AplRenderDocumentDirective>());
    }

    [Fact]
    public void CastPickerService_WithApl_RendersTheInteractivePickerOnAnOpenSession()
    {
        _config.CastEnabled = true;
        _config.AplVisualsEnabled = true;
        _config.AplEnhancedScreens = true;
        _config.CastTargets = new System.Collections.ObjectModel.Collection<CastTargetDefinition>
        {
            new() { Name = "Cucina", Host = "h1" }
        };

        var response = CastTargetsPickerService.BuildPickerResponse(
            "it-IT", CreateUser(), _config, TestHelpers.CreateContextWithApl(), null, _loggerFactory.CreateLogger("test"));

        Assert.False(response.Response.ShouldEndSession, "the interactive-APL rule: the tappable document rides an OPEN session");
        var directive = Assert.Single(response.Response.Directives.OfType<AplRenderDocumentDirective>());
        Assert.Contains(AplHelper.CastPickerTapAction, JsonConvert.SerializeObject(directive), StringComparison.Ordinal);
        Assert.True(response.SessionAttributes!.ContainsKey(CastTargetsPickerService.SessionDataKey));

        var state = CastTargetsPickerService.ReadSessionData(response.SessionAttributes);
        Assert.NotNull(state);
        Assert.Equal(new[] { "Cucina" }, state!.RowNames);
        Assert.Null(state.Pending);
    }

    [Fact]
    public void CastPickerService_ReadSessionData_MalformedAnswersNull()
    {
        Assert.Null(CastTargetsPickerService.ReadSessionData(null));
        Assert.Null(CastTargetsPickerService.ReadSessionData(new Dictionary<string, object> { [CastTargetsPickerService.SessionDataKey] = "not json" }));
        Assert.Null(CastTargetsPickerService.ReadSessionData(new Dictionary<string, object> { [CastTargetsPickerService.SessionDataKey] = string.Empty }));
    }
}
