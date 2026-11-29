#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-982 (issue #51, the JF-439 symmetric site): when the ASR splits an English
/// title onto the locale's carrier (de-DE "up from the bottom" arriving as
/// song="up", musician="the bottom"), the musician leg's artist search misses and
/// the song+musician composite used to answer the terminal NotFoundSongByArtist
/// Tell without ever trying the title. The composite's artist-miss leg now joins
/// the two RAW slot values ("up the bottom") and consults the SAME song-index
/// chain the no-musician leg uses (SearchWithPhoneticFallback, the JF-440 chain);
/// a hit plays through the site's own normal flow, a miss keeps the Tell
/// byte-identically. These pins drive the three sites through HandleAsync with a
/// TOKEN-AWARE song index so the join's tokenization is proven end-to-end (the
/// FakeSongIndex fixed-results fake cannot see tokens), plus the true-artist-miss
/// and the generic-constraint skip.
/// </summary>
[Collection("Plugin")]
public class JoinedPhraseTitleRetryTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new HandlerTestFixture();

    private const string ArtistMissTellMarker = "vom Kuenstler";

    /// <summary>
    /// A token-aware song index fake: records every Search's tokens and returns
    /// the hit ONLY when the tokens equal <paramref name="matchingTokens"/> (so a
    /// hit proves the production join actually tokenized to the expected words,
    /// not that some fixed fake played along). The phonetic stage returns empty
    /// so the exact stage's verdict is the whole story.
    /// </summary>
    private static (Mock<ISongNgramIndex> Index, List<string[]> Received) TokenAwareSongIndex(
        Audio hit, string[] matchingTokens)
    {
        var received = new List<string[]>();
        var songIndex = new Mock<ISongNgramIndex>();
        songIndex.SetupGet(s => s.IsReady).Returns(true);
        songIndex.Setup(s => s.Search(It.IsAny<string[]>(), It.IsAny<string>(), It.IsAny<Guid[]>()))
            .Callback<string[], string, Guid[]>((tokens, _, _) => received.Add(tokens))
            .Returns<string[], string, Guid[]>((tokens, _, _) =>
                tokens.SequenceEqual(matchingTokens)
                    ? new List<(BaseItem Item, double Score)> { (hit, 100.0) }
                    : new List<(BaseItem Item, double Score)>());
        songIndex.Setup(s => s.SearchPhonetic(It.IsAny<string[]>(), It.IsAny<string>(), It.IsAny<Guid[]>()))
            .Returns(new List<(BaseItem Item, double Score)>());
        return (songIndex, received);
    }

    /// <summary>
    /// The catch-all empty library mock: every query (the artist-search DB tiers,
    /// the song SearchTerm query, the LibraryFilter scope reads) answers empty, so
    /// the musician slot is a guaranteed artist miss and the only reachable song
    /// source is the joined-phrase retry.
    /// </summary>
    private void SetupAllQueriesEmpty()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());
    }

    private PlaySongIntentHandler CreateSongHandler(Mock<ISongNgramIndex>? songIndex)
        => new(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object,
            _fx.LoggerFactory,
            songNgramIndex: songIndex?.Object);

    private static IntentRequest CreatePlaySongRequest(string song, string musician, string locale)
        => TestHelpers.CreatePlaySongIntent(song, new Slot { Name = "musician", Value = musician }, locale);

    private static IntentRequest CreateQueueRequest(string intentName, string song, string musician, string locale = "de-DE")
    {
        var intent = new Intent { Name = intentName };
        intent.Slots = new Dictionary<string, Slot>
        {
            ["song"] = new Slot { Name = "song", Value = song },
            ["musician"] = new Slot { Name = "musician", Value = musician }
        };
        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

    private static void AssertPlayDirective(SkillResponse response)
        => Assert.NotNull(TestHelpers.GetPlayDirective(response));

    private static void AssertTellSpeech(SkillResponse response)
        => TestHelpers.AssertNoAudioPlayDirective(response);

    /// <summary>
    /// A soft speech reader (unlike <see cref="TestHelpers.GetSpeechText"/>, which
    /// ASSERTS plain-text speech exists): a successful play response carries no
    /// announce speech by default, and the hit tests only need the artist-miss
    /// wording to be ABSENT there.
    /// </summary>
    private static string SpeechOf(SkillResponse response)
        => (response.Response?.OutputSpeech as PlainTextOutputSpeech)?.Text ?? string.Empty;

    // ---------------------------------------------------------------
    // (1) The split-slot shape: the joined phrase recovers the title
    // ---------------------------------------------------------------

    // The live de-DE shape (issue #51): song="up", musician="the bottom"; the join
    // "up the bottom" must tokenize to {up, bottom} (English stop-word stripping,
    // JF-384) under the German locale and match the real title through the index.
    [Fact]
    public async Task PlaySong_SplitSlot_ArtistMiss_JoinedPhrasePlaysTitle()
    {
        var song = new Audio { Name = "Up from the Bottom", Id = Guid.NewGuid() };
        var (songIndex, received) = TokenAwareSongIndex(song, new[] { "up", "bottom" });
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var response = await handler.HandleAsync(
            CreatePlaySongRequest("up", "the bottom", "de-DE"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        AssertPlayDirective(response);
        Assert.DoesNotContain(ArtistMissTellMarker, SpeechOf(response));
        Assert.NotEmpty(received);
        Assert.Equal(new[] { "up", "bottom" }, received[0]);
    }

    // Decision (a)'s English-locale twin: the en carrier splits the same way
    // ("play the song up by the bottom" arriving as song="up", musician="by the
    // bottom"); "by" and "the" are English stop words, so the join tokenizes to
    // the same {up, bottom} under en-US.
    [Fact]
    public async Task PlaySong_SplitSlot_EnLocaleByJoin_TokenizesRight_AndPlaysTitle()
    {
        var song = new Audio { Name = "Up from the Bottom", Id = Guid.NewGuid() };
        var (songIndex, received) = TokenAwareSongIndex(song, new[] { "up", "bottom" });
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var response = await handler.HandleAsync(
            CreatePlaySongRequest("up", "by the bottom", "en-US"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        AssertPlayDirective(response);
        Assert.NotEmpty(received);
        Assert.Equal(new[] { "up", "bottom" }, received[0]);
    }

    // (2) The true artist miss: the retry RUNS (the recorded tokens prove it) and
    // the join matches nothing, so the artist-not-found Tell is kept unchanged
    // (decision (b): no fall-through to the song-only cascade).
    [Fact]
    public async Task PlaySong_TrueArtistMiss_JoinMiss_KeepsNotFoundSongByArtist()
    {
        var (songIndex, received) = TokenAwareSongIndex(
            new Audio { Name = "Unrelated", Id = Guid.NewGuid() }, new[] { "nothing", "matches", "this" });
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var response = await handler.HandleAsync(
            CreatePlaySongRequest("up", "the bottom", "de-DE"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        AssertTellSpeech(response);
        Assert.Contains(ArtistMissTellMarker, SpeechOf(response));
        Assert.NotEmpty(received);
        Assert.Equal(new[] { "up", "bottom" }, received[0]);
    }

    // The skip leg: a generic-word song constraint ("musica") carries no title,
    // so joining it would manufacture a title the user never spoke; the retry
    // must not fire even when the join WOULD match (the mock matches the join's
    // tokens), and the artist-not-found Tell is the honest answer.
    [Fact]
    public async Task PlaySong_GenericWordConstraint_SkipsTheJoinedPhraseRetry()
    {
        var (songIndex, received) = TokenAwareSongIndex(
            new Audio { Name = "Musica Bottom", Id = Guid.NewGuid() }, new[] { "musica", "bottom" });
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var response = await handler.HandleAsync(
            CreatePlaySongRequest("musica", "the bottom", "de-DE"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        AssertTellSpeech(response);
        Assert.Contains(ArtistMissTellMarker, SpeechOf(response));
        Assert.Empty(received);
    }

    // Decision (a)'s join-form verification, pinned directly on the tokenizer:
    // the German-locale join of the English title (the live shape), the
    // English-locale "by" carrier join, and the "von"-inside-the-slot variant
    // (the German carrier surviving in the musician value under de-DE) all
    // tokenize to exactly the title's two substantive words.
    [Fact]
    public void JoinedPhrase_JoinForms_TokenizeToTheTitleWords()
    {
        Assert.Equal(new[] { "up", "bottom" }, KeywordMatcher.Tokenize("up the bottom", "de-DE"));
        Assert.Equal(new[] { "up", "bottom" }, KeywordMatcher.Tokenize("up by the bottom", "en-US"));
        Assert.Equal(new[] { "up", "bottom" }, KeywordMatcher.Tokenize("up von the bottom", "de-DE"));
    }

    // ---------------------------------------------------------------
    // The twins: the same shape through the shared composite
    // ---------------------------------------------------------------

    [Fact]
    public async Task AddToQueue_SplitSlot_ArtistMiss_JoinedPhraseQueuesTitle()
    {
        var song = new Audio { Name = "Up from the Bottom", Id = Guid.NewGuid() };
        var (songIndex, received) = TokenAwareSongIndex(song, new[] { "up", "bottom" });
        SetupAllQueriesEmpty();

        var handler = new AddToQueueIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.LoggerFactory, songNgramIndex: songIndex.Object);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateQueueRequest(IntentNames.AddToQueue, "up", "the bottom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertPlayDirective(response);
        Assert.DoesNotContain(ArtistMissTellMarker, SpeechOf(response));
        Assert.Equal(song.Id, session.FullNowPlayingItem!.Id);
        Assert.NotEmpty(received);
        Assert.Equal(new[] { "up", "bottom" }, received[0]);
    }

    [Fact]
    public async Task AddToQueue_TrueArtistMiss_KeepsNotFoundSongByArtist()
    {
        var (songIndex, received) = TokenAwareSongIndex(
            new Audio { Name = "Unrelated", Id = Guid.NewGuid() }, new[] { "nothing", "matches", "this" });
        SetupAllQueriesEmpty();

        var handler = new AddToQueueIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.LoggerFactory, songNgramIndex: songIndex.Object);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateQueueRequest(IntentNames.AddToQueue, "up", "the bottom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertTellSpeech(response);
        Assert.Contains(ArtistMissTellMarker, SpeechOf(response));
        Assert.Equal(new[] { "up", "bottom" }, received[0]);
    }

    // (3) The third site's pin: PlayNext recovers through the same composite leg
    // and inserts the recovered title (nothing playing: front of the session
    // queue plus the start-playback launch).
    [Fact]
    public async Task PlayNext_SplitSlot_ArtistMiss_JoinedPhraseQueuesTitle()
    {
        var song = new Audio { Name = "Up from the Bottom", Id = Guid.NewGuid() };
        var (songIndex, received) = TokenAwareSongIndex(song, new[] { "up", "bottom" });
        SetupAllQueriesEmpty();

        var handler = new PlayNextIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.LoggerFactory, songNgramIndex: songIndex.Object);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateQueueRequest(IntentNames.PlayNext, "up", "the bottom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertPlayDirective(response);
        Assert.DoesNotContain(ArtistMissTellMarker, SpeechOf(response));
        Assert.Equal(song.Id, session.FullNowPlayingItem!.Id);
        Assert.NotEmpty(session.NowPlayingQueue);
        Assert.Equal(song.Id, session.NowPlayingQueue[0].Id);
        Assert.Equal(new[] { "up", "bottom" }, received[0]);
    }
}
