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
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Lyrics;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-994 phase 2: the feature-flagged capability hint on miss Tells. The hint
/// rides <see cref="BaseHandler.MissTell"/> (and, since JF-999, the song
/// not-found cascade tail through the shared BaseHandler append helper), behind
/// <see cref="PluginConfiguration.MissCapabilityHints"/> (DEFAULT OFF: useful yet
/// annoying, maintainer decision 2026-11-30). Flag OFF must leave the miss speech
/// byte-identical; flag ON appends ONE localized hint sentence after the miss
/// speech on a plain content miss. Deliberately NOT hinted, pinned here: the
/// composed genre/decade suggestion Tells (they already carry real names; they
/// never route through MissTell, so the hint cannot double up) and the
/// state-error keys (NoMediaPlaying family: nothing constructive exists; every
/// member of BaseHandler.CapabilityHintExcludedKeys is pinned by a fact below).
/// Every response stays a session-ending Tell.
/// </summary>
[Collection("Plugin")]
public class MissCapabilityHintTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();

    private static HandlerTestFixture FlagOnFixture()
        => new(configure: c => c.MissCapabilityHints = true);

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

    // AC: the hinted ByGenre empty-slot path speaks the key's exact render with the
    // flag OFF (byte-identical, which pins the hint absence by construction) and
    // miss + " " + hint with the flag ON (equality pins both the order and the
    // exactly-once occurrence: miss and hint are distinct locale sentences).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HintedPath_ByGenreEmptySlot_AppendsHintOnlyWhenFlagOn(bool hintOn)
    {
        var fx = hintOn ? FlagOnFixture() : _fx;
        var handler = new PlayByGenreIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, fx.UserDataManager.Object, LoggerFactory.Create(b => { }));
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "  ") }, "es-ES"),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string miss = ResponseStrings.Get("DidNotCatchGenre", "es-ES");
        string hint = ResponseStrings.Get("MissCapabilityHint", "es-ES");
        string speech = TestHelpers.GetSpeechText(response);

        Assert.Equal(hintOn ? miss + " " + hint : miss, speech);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: the hinted channel path (the JF-994 decision-rule plain Tell, a format-arg
    // render with the {0} slot filled) is byte-identical with the flag OFF and gains
    // exactly one hint sentence after the formatted miss with the flag ON.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HintedPath_ChannelMissWithArg_AppendsHintOnlyWhenFlagOn(bool hintOn)
    {
        var fx = hintOn ? FlagOnFixture() : _fx;
        fx.SetupEmptyLibrary();

        var handler = new PlayChannelIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, new Mock<ILiveTvStreamResolver>().Object, LoggerFactory.Create(b => { }));
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayChannel, new[] { ("channel", "rai uno") }, "it-IT"),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string miss = ResponseStrings.Get("NotFoundChannel", "it-IT", "rai uno");
        string hint = ResponseStrings.Get("MissCapabilityHint", "it-IT");
        string speech = TestHelpers.GetSpeechText(response);

        Assert.Equal(hintOn ? miss + " " + hint : miss, speech);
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
        fx.SetupEmptyLibrary();

        var handler = new PlayByGenreIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, fx.UserDataManager.Object, LoggerFactory.Create(b => { }));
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
    // does NOT gain the capability hint. (No library setup: the parse-failure
    // path returns before the first GetItemList.)
    [Fact]
    public async Task FlagOn_DecadeParseFailure_ComposedSuggestionsUnchanged()
    {
        var fx = FlagOnFixture();

        var handler = new PlayByDecadeIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, LoggerFactory.Create(b => { }));
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByDecade, ("decade", "sometime last century")),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(PlayByDecadeIntentHandler.BuildDidNotCatchDecadeSpeech("en-US"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "en-US"), speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: the song not-found CASCADE tail (JF-999: the highest-frequency content
    // miss, raw LogMiss + Tell in JF-994 because its Tell is built for any
    // request type) carries the hint through the REAL production path the
    // maintainer hit on device: PlayLibrarySongIntent is served by
    // PlaySongIntentHandler (its CanHandle names the twin), the garbage title
    // fills the librarySong slot, and the empty library misses every tier.
    // Flag ON: miss + " " + hint, the equality pinning the exactly-once
    // occurrence (miss and hint are distinct locale sentences); flag OFF: the
    // exact plain NotFoundSongByName render.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CascadeTail_PlayLibrarySongMiss_AppendsHintOnlyWhenFlagOn(bool hintOn)
    {
        var fx = hintOn ? FlagOnFixture() : _fx;
        fx.SetupEmptyLibrary();

        var handler = new RecordingPlaySongHandler(fx);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(
                IntentNames.PlayLibrarySong, new[] { (IntentNames.Slots.LibrarySong, "xyzzyfoo") }, "it-IT"),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string miss = ResponseStrings.Get("NotFoundSongByName", "it-IT", "xyzzyfoo");
        string hint = ResponseStrings.Get("MissCapabilityHint", "it-IT");
        string speech = TestHelpers.GetSpeechText(response);

        Assert.Equal(hintOn ? miss + " " + hint : miss, speech);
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
            fx.UserManager.Object, LoggerFactory.Create(b => { }));
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.MediaInfo),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(ResponseStrings.Get("NoMediaPlaying", "en-US"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "en-US"), speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: the denylist contract pinned for its second member: StartOver with
    // nothing playing and no resume history answers the exact NoMediaToRestart
    // sentence, never the hint, even with the flag ON.
    [Fact]
    public async Task FlagOn_NoMediaToRestart_StateErrorNeverHinted()
    {
        var fx = FlagOnFixture();
        fx.SetupEmptyLibrary();

        var handler = new StartOverIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            fx.UserManager.Object, fx.UserDataManager.Object,
            new Mock<ILiveTvStreamResolver>().Object, LoggerFactory.Create(b => { }));
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.AmazonStartOver),
            fx.CreateContext(), fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(ResponseStrings.Get("NoMediaToRestart", "en-US"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "en-US"), speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    // AC: the denylist contract pinned for its third member: ShowLyrics with a
    // current item that is NOT an Audio song (the LyricsNoSynced arm of the
    // missKey ternary) answers the exact LyricsNoSynced sentence, never the
    // hint, even with the flag ON.
    [Fact]
    public async Task FlagOn_LyricsNoSynced_StateErrorNeverHinted()
    {
        var fx = FlagOnFixture();
        var videoId = Guid.NewGuid();
        var video = new Video { Id = videoId, Name = "Episode" };
        fx.LibraryManager.Setup(l => l.GetItemById(videoId)).Returns(video);

        var handler = new ShowLyricsIntentHandler(
            fx.SessionManager.Object, fx.Config, fx.LibraryManager.Object,
            new Mock<ILyricManager>().Object, LoggerFactory.Create(b => { }));
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.ShowLyricsIntent),
            TestHelpers.CreateContextWithToken(videoId.ToString(), "test-device", "PLAYING"),
            fx.CreateUser(), fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        Assert.Equal(ResponseStrings.Get("LyricsNoSynced", "en-US"), speech);
        Assert.DoesNotContain(ResponseStrings.Get("MissCapabilityHint", "en-US"), speech, StringComparison.Ordinal);
        Assert.True(response.Response.ShouldEndSession);
    }

    /// <summary>
    /// The JF-501 test seam for the cascade facts (the CrossMediaVideoFallbackTests
    /// shape): captures the "searching" progressive ping so the miss run never
    /// touches the Alexa API.
    /// </summary>
    private sealed class RecordingPlaySongHandler : PlaySongIntentHandler
    {
        public ProgressiveSpeechCapture Progressive { get; } = new();

        public RecordingPlaySongHandler(HandlerTestFixture fx)
            : base(
                fx.SessionManager.Object,
                fx.Config,
                fx.LibraryManager.Object,
                fx.UserManager.Object,
                fx.UserDataManager.Object,
                fx.LoggerFactory)
        {
        }

        protected override Task<bool> SendProgressiveResponse(Context context, Request request, string message)
            => Progressive.Record(context, request, message);
    }
}
