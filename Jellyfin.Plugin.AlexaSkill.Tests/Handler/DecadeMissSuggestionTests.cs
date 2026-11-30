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
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-994: the constructive decade miss. The canonical decade set
/// (1950s..2020s) is static interaction-model data, so BOTH
/// DidNotCatchDecade shapes (empty slot and parse failure) append the fixed
/// per-locale suggestion sentence; the query-returned-nothing shape keeps the
/// plain NotFoundDecade Tell (nothing in hand names which decades the library
/// holds, and a query would be new library work after the miss). All three
/// responses stay session-ending Tells.
/// </summary>
[Collection("Plugin")]
public class DecadeMissSuggestionTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();

    private PlayByDecadeIntentHandler CreateHandler()
        => new(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            LoggerFactory.Create(b => { }));

    private void SetupEmptyLibrary()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());
    }

    // AC#1: the parse-failure shape composes the plain sentence plus the
    // static suggestion sentence, in that order.
    [Fact]
    public async Task DecadeParseFailure_AppendsCanonicalDecadeSuggestions()
    {
        SetupEmptyLibrary();

        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByDecade, ("decade", "sometime last century")), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        string expected = ResponseStrings.Get("DidNotCatchDecade", "en-US")
            + " " + ResponseStrings.Get("DecadeSuggestions", "en-US");
        Assert.Equal(expected, TestHelpers.GetSpeechText(response));
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC#2: the empty-slot shape shares the composed speech.
    [Fact]
    public async Task DecadeSlotEmpty_AppendsCanonicalDecadeSuggestions()
    {
        SetupEmptyLibrary();

        var handler = CreateHandler();
        // Direct construction (not TestHelpers.CreateSlotsIntent): the NULL-Slots
        // intent is the shape this test exercises (LogMiss's null branch); the
        // shared builder's empty-dictionary shape does not cover it.
        var request = new IntentRequest
        {
            Intent = new Intent { Name = IntentNames.PlayByDecade },
            Locale = "en-US",
            RequestId = "test-req"
        };
        SkillResponse response = await handler.HandleAsync(
            request, _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        string expected = ResponseStrings.Get("DidNotCatchDecade", "en-US")
            + " " + ResponseStrings.Get("DecadeSuggestions", "en-US");
        Assert.Equal(expected, TestHelpers.GetSpeechText(response));
    }

    // AC#3: a PARSED decade whose query returned nothing keeps the plain
    // NotFoundDecade Tell, speaking the user's own words and no suggestion.
    [Fact]
    public async Task DecadeParsedButEmptyLibrary_KeepsPlainTell()
    {
        SetupEmptyLibrary();

        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByDecade, ("decade", "eighties")), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        Assert.Equal(
            ResponseStrings.Get("NotFoundDecade", "en-US", "eighties"),
            TestHelpers.GetSpeechText(response));
        Assert.DoesNotContain(ResponseStrings.Get("DecadeSuggestions", "en-US"), TestHelpers.GetSpeechText(response), StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC#4: the suggestion sentence names decades the model's Decade slot
    // vocabulary actually contains (the follow-up must resolve), pinned
    // against the en-US sentence.
    [Fact]
    public void DecadeSuggestions_NamesCanonicalDecades()
    {
        string suggestion = ResponseStrings.Get("DecadeSuggestions", "en-US");
        Assert.Contains("sixties", suggestion, StringComparison.Ordinal);
        Assert.Contains("seventies", suggestion, StringComparison.Ordinal);
        Assert.Contains("nineties", suggestion, StringComparison.Ordinal);
    }
}
