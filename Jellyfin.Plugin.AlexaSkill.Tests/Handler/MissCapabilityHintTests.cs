#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-994 phase 2: the feature-flagged capability hint on miss Tells. The hint
/// rides <see cref="BaseHandler.MissTell"/> only, behind
/// <see cref="PluginConfiguration.MissCapabilityHints"/> (DEFAULT OFF: useful yet
/// annoying, maintainer decision 2026-11-30). Flag OFF must leave the miss speech
/// byte-identical; flag ON appends ONE localized hint sentence after the miss
/// speech on a plain content miss. Deliberately NOT hinted, pinned here: the
/// composed genre/decade suggestion Tells (they already carry real names; they
/// never route through MissTell, so the hint cannot double up) and the
/// state-error keys (NoMediaPlaying family: nothing constructive exists).
/// Every response stays a session-ending Tell.
/// </summary>
[Collection("Plugin")]
public class MissCapabilityHintTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();
    private readonly List<(LogLevel Level, string Message)> _logs = new();

    private ILoggerFactory CaptureFactory => TestCaptureLogger.CreateCaptureLoggerFactory(_logs);

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static HandlerTestFixture FlagOnFixture()
        => new(configure: c => c.MissCapabilityHints = true);

    private void SetupEmptyLibrary(HandlerTestFixture fx)
    {
        fx.SetupUserMock();
        fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());
    }

    // The key resolves in EVERY locale resource (never falls back to the key name
    // and never renders empty): the 17-locale coverage guard.
    [Theory]
    [MemberData(nameof(LocaleRows))]
    public void MissCapabilityHintKey_ResolvesInEveryLocale(string locale)
    {
        string hint = ResponseStrings.Get("MissCapabilityHint", locale);

        Assert.NotEqual("MissCapabilityHint", hint, StringComparer.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(hint));
    }

    public static IEnumerable<object[]> LocaleRows() => TestLocales.LocaleRows();

    // The flag defaults to false (maintainer decision: off by default).
    [Fact]
    public void ConfigDefault_MissCapabilityHintsIsFalse()
    {
        Assert.False(new PluginConfiguration().MissCapabilityHints);
    }

    // AC: flag OFF is byte-identical on a hinted path: the empty-slot genre miss
    // returns EXACTLY the key's render, no hint sentence, no trailing space.
    [Fact]
    public async Task FlagOff_ByGenreEmptySlot_ByteIdenticalPlainTell()
    {
        var handler = new PlayByGenreIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.UserDataManager.Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "  ") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(ResponseStrings.Get("DidNotCatchGenre", "es-ES"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "es-ES"), speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: flag OFF is byte-identical on a format-arg hinted path: the channel
    // miss (the JF-994 decision-rule plain Tell) keeps its exact pre-phase-2
    // render with the {0} slot filled.
    [Fact]
    public async Task FlagOff_ChannelMissWithArg_ByteIdenticalPlainTell()
    {
        SetupEmptyLibrary(_fx);

        var handler = new PlayChannelIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, new Mock<ILiveTvStreamResolver>().Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayChannel, new[] { ("channel", "rai uno") }, "it-IT"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(ResponseStrings.Get("NotFoundChannel", "it-IT", "rai uno"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "it-IT"), speech, StringComparison.Ordinal);
    }

    // AC: flag ON appends the hint sentence exactly once AFTER the miss speech
    // (miss first, hint second), still a session-ending Tell.
    [Fact]
    public async Task FlagOn_ByGenreEmptySlot_AppendsHintExactlyOnce()
    {
        var fx = FlagOnFixture();
        var handler = new PlayByGenreIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, fx.UserDataManager.Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "  ") }, "es-ES"),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string miss = ResponseStrings.Get("DidNotCatchGenre", "es-ES");
        string hint = ResponseStrings.Get("MissCapabilityHint", "es-ES");
        string speech = TestHelpers.GetSpeechText(response);

        Assert.Equal(miss + " " + hint, speech);
        Assert.Equal(1, CountOccurrences(speech, hint));
        Assert.StartsWith(miss, speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: flag ON appends the hint after the FORMATTED miss speech (the {0}
    // render with the spoken channel), same order and single occurrence.
    [Fact]
    public async Task FlagOn_ChannelMiss_AppendsHintAfterFormattedSpeech()
    {
        var fx = FlagOnFixture();
        SetupEmptyLibrary(fx);

        var handler = new PlayChannelIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, new Mock<ILiveTvStreamResolver>().Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayChannel, new[] { ("channel", "rai uno") }, "it-IT"),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string miss = ResponseStrings.Get("NotFoundChannel", "it-IT", "rai uno");
        string hint = ResponseStrings.Get("MissCapabilityHint", "it-IT");
        string speech = TestHelpers.GetSpeechText(response);

        Assert.Equal(miss + " " + hint, speech);
        Assert.Equal(1, CountOccurrences(speech, hint));
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: with the flag ON the composed GENRE suggestion path is unchanged: the
    // not-found arm speaks the plain NotFoundGenre sentence (nothing cached to
    // suggest in these tests) and does NOT gain the hint. It never routes
    // through MissTell, so the hint cannot double up on the constructive shape.
    [Fact]
    public async Task FlagOn_GenreNotFoundPlainShape_Unchanged()
    {
        var fx = FlagOnFixture();
        SetupEmptyLibrary(fx);

        var handler = new PlayByGenreIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, fx.UserDataManager.Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "es-ES"), speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: with the flag ON the composed DECADE suggestion path is unchanged: the
    // parse-failure shape speaks DidNotCatchDecade + DecadeSuggestions (the
    // phase-1 constructive speech, single-sourced by its shared builder) and
    // does NOT gain the capability hint.
    [Fact]
    public async Task FlagOn_DecadeParseFailure_ComposedSuggestionsUnchanged()
    {
        var fx = FlagOnFixture();
        SetupEmptyLibrary(fx);

        var handler = new PlayByDecadeIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByDecade, ("decade", "sometime last century")),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(PlayByDecadeIntentHandler.BuildDidNotCatchDecadeSpeech("en-US"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "en-US"), speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: state errors are NEVER hinted, even with the flag ON: MediaInfo with
    // no playback evidence answers the exact NoMediaPlaying sentence.
    [Fact]
    public async Task FlagOn_NoMediaPlaying_StateErrorNeverHinted()
    {
        var fx = FlagOnFixture();

        var handler = new MediaInfoIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, CaptureFactory);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.MediaInfo),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(ResponseStrings.Get("NoMediaPlaying", "en-US"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "en-US"), speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }
}
