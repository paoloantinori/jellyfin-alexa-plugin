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
using MediaBrowser.Controller.Session;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-992 (Fable R5): the joined-phrase retry's PHONETIC stage admits candidates
/// at 50% keyword coverage, so when the song slot is a REAL one-word title and the
/// musician slot names an artist NOT in the library, the manufactured join
/// ("karma bodom") can hand the site a candidate song that matched on the ARTIST
/// WORD ALONE (the exact stage's 100% veto refused it; the phonetic stage's 50%
/// bar admitted it). These pins drive the three song+musician sites through
/// HandleAsync with a PHONETIC-stage token-aware mock: the exact stage always
/// misses (the mock's Search returns empty, mirroring KeywordMatcher.Score's
/// full-coverage veto), the phonetic stage returns the staged candidates ONLY for
/// the expected join tokens (mirroring the real SongNgramIndexService.SearchPhonetic
/// admission, pinned against the real KeywordMatcher by the first fact below).
/// The split-slot recovery wall (exact-stage full-coverage hits) lives in
/// <see cref="JoinedPhraseTitleRetryTests"/> and must stay green.
/// </summary>
[Collection("Plugin")]
public class JoinedPhrasePhoneticCoverageTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new HandlerTestFixture();

    private const string ArtistMissTellMarker = "vom Kuenstler";

    /// <summary>
    /// The join's expected tokens for the artist-word shape: song slot "karma"
    /// (a real one-word title the library does NOT have) + musician "bodom" (an
    /// artist not in the library), spoken under de-DE. Neither word is a stop
    /// word, so the two-word join is exactly the JF-508 short-query shape.
    /// </summary>
    private static readonly string[] JoinTokens = { "karma", "bodom" };

    /// <summary>
    /// A phonetic-stage token-aware song index fake: the exact stage records its
    /// tokens and ALWAYS misses (nothing in the library covers both join tokens,
    /// KeywordMatcher.Score's 100% veto); the phonetic stage records its tokens
    /// and returns the staged hits ONLY when the tokens equal
    /// <paramref name="matchingTokens"/>, so a hit proves the production join
    /// tokenized to the expected words AND reached the phonetic stage (the exact
    /// stage's empty verdict is part of the proven shape).
    /// </summary>
    private static (Mock<ISongNgramIndex> Index, List<string[]> ExactReceived, List<string[]> PhoneticReceived) PhoneticStageSongIndex(
        string[] matchingTokens,
        params (Audio Song, double Score)[] phoneticHits)
    {
        var exactReceived = new List<string[]>();
        var phoneticReceived = new List<string[]>();
        var songIndex = new Mock<ISongNgramIndex>();
        songIndex.SetupGet(s => s.IsReady).Returns(true);
        songIndex.Setup(s => s.Search(It.IsAny<string[]>(), It.IsAny<string>(), It.IsAny<Guid[]>()))
            .Callback<string[], string, Guid[]>((tokens, _, _) => exactReceived.Add(tokens))
            .Returns(new List<(BaseItem Item, double Score)>());
        songIndex.Setup(s => s.SearchPhonetic(It.IsAny<string[]>(), It.IsAny<string>(), It.IsAny<Guid[]>()))
            .Callback<string[], string, Guid[]>((tokens, _, _) => phoneticReceived.Add(tokens))
            .Returns<string[], string, Guid[]>((tokens, _, _) =>
                tokens.SequenceEqual(matchingTokens)
                    ? phoneticHits.Select(h => ((BaseItem)h.Song, h.Score)).ToList()
                    : new List<(BaseItem Item, double Score)>());
        return (songIndex, exactReceived, phoneticReceived);
    }

    /// <summary>
    /// The catch-all empty library mock (the JoinedPhraseTitleRetryTests shape):
    /// every DB query answers empty, so the musician slot is a guaranteed artist
    /// miss and the only reachable song source is the joined-phrase retry.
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

    private static IntentRequest CreatePlaySongRequest(string song, string musician, string locale = "de-DE")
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

    private static void AssertNoPlay(SkillResponse response)
        => TestHelpers.AssertNoAudioPlayDirective(response);

    private static void AssertQueueUntouched(SessionInfo session)
    {
        Assert.Null(session.FullNowPlayingItem);
        Assert.True(session.NowPlayingQueue == null || session.NowPlayingQueue.Count == 0);
    }

    /// <summary>
    /// The soft speech reader, delegating to the shared both-shapes extraction
    /// (markup stripped): unlike <see cref="TestHelpers.GetSpeechText"/>, which
    /// ASSERTS plain-text speech exists, a Tell and the SSML suggestion prompt
    /// are both legitimate here.
    /// </summary>
    private static string SpeechOf(SkillResponse response)
        => TestHelpers.GetSpeechTextOrNull(response) ?? string.Empty;

    /// <summary>
    /// The real-matcher fact grounding the mock: the join "karma bodom" against a
    /// candidate whose title carries the ARTIST WORD ("Bodom After Midnight") is
    /// REFUSED by the exact stage (100% keyword coverage veto: "karma" is nowhere
    /// in the title) and ADMITTED by the phonetic stage at exactly 50% coverage
    /// (the "bodom" token match). The wrong-enqueue risk this task pins is the
    /// real KeywordMatcher behavior, not a mock artifact.
    /// </summary>
    [Fact]
    public void RealMatcher_ExactStageRefuses_PhoneticStageAdmitsAt50Percent()
    {
        var songs = new List<BaseItem> { new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() } };
        var tokens = KeywordMatcher.Tokenize("karma bodom", "de-DE");

        Assert.Equal(JoinTokens, tokens);
        Assert.Empty(KeywordMatcher.Score(songs, tokens, "de-DE"));
        Assert.NotEmpty(KeywordMatcher.ScorePhonetic(songs, tokens, "de-DE"));
    }

    // ---------------------------------------------------------------
    // (1) The single artist-word-only phonetic hit: no wrong play/enqueue
    // ---------------------------------------------------------------

    // The user asked for a REAL title ("karma") by an artist the library does not
    // have ("bodom"); the retry's phonetic stage hands back ONE candidate that
    // matched on the artist word alone (50% coverage). The candidate must NOT be
    // played: the artist-not-found Tell the pre-retry behavior answered stays the
    // honest outcome (a manufactured join is not evidence the user asked for
    // "Bodom After Midnight").
    [Fact]
    public async Task PlaySong_RealTitleAbsentArtist_SingleArtistWordPhoneticHit_KeepsTheArtistMissTell()
    {
        var wrongSong = new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() };
        var (songIndex, exactReceived, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (wrongSong, 50.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreatePlaySongRequest("karma", "bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        Assert.Contains(ArtistMissTellMarker, SpeechOf(response));
        AssertQueueUntouched(session);
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
        Assert.Single(exactReceived);
        Assert.Equal(JoinTokens, exactReceived[0]);
    }

    // The AddToQueue twin of the same shape: the wrong candidate must not be
    // enqueued (nor launched, the nothing-playing tail of the enqueue).
    [Fact]
    public async Task AddToQueue_RealTitleAbsentArtist_SingleArtistWordPhoneticHit_KeepsTheArtistMissTell()
    {
        var wrongSong = new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (wrongSong, 50.0));
        SetupAllQueriesEmpty();

        var handler = new AddToQueueIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.LoggerFactory, songNgramIndex: songIndex.Object);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateQueueRequest(IntentNames.AddToQueue, "karma", "bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        Assert.Contains(ArtistMissTellMarker, SpeechOf(response));
        AssertQueueUntouched(session);
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
    }

    // The PlayNext twin: the wrong candidate must not be inserted.
    [Fact]
    public async Task PlayNext_RealTitleAbsentArtist_SingleArtistWordPhoneticHit_KeepsTheArtistMissTell()
    {
        var wrongSong = new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (wrongSong, 50.0));
        SetupAllQueriesEmpty();

        var handler = new PlayNextIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.LoggerFactory, songNgramIndex: songIndex.Object);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateQueueRequest(IntentNames.PlayNext, "karma", "bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        Assert.Contains(ArtistMissTellMarker, SpeechOf(response));
        AssertQueueUntouched(session);
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
    }

    // ---------------------------------------------------------------
    // (2) The sites' JF-508 gate on the retry-hit path: it must see the
    // JOINED tokens, not the original fragment, and turn partial
    // coverage into a question
    // ---------------------------------------------------------------

    // Two phonetic hits, best "Karma" (fuzzy 100 on the "karma" window). Under
    // the JOINED query "karma bodom" the JF-508 full-coverage gate refuses the
    // auto-play ("bodom" is unaccounted on "Karma") and the site ASKS; under the
    // ORIGINAL fragment "karma" the gate would PASS and silently play "Karma".
    // The ask therefore proves the gate consumed the joined query (the composite's
    // adoption), and that partial coverage on the retry-hit path is a QUESTION,
    // never a play.
    [Fact]
    public async Task PlaySong_JoinedPhraseRetry_MultiPhoneticHits_Jf508GateSeesJoinedQuery_AsksInsteadOfPlaying()
    {
        var karma = new Audio { Name = "Karma", Id = Guid.NewGuid() };
        var bodomSong = new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (karma, 80.0), (bodomSong, 40.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreatePlaySongRequest("karma", "bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        AssertQueueUntouched(session);
        Assert.NotNull(response.SessionAttributes);
        Assert.True(response.SessionAttributes.ContainsKey(DisambiguationHelper.AttrMatches));
        Assert.NotEqual(true, response.Response?.ShouldEndSession);
        // Precondition pin: the best candidate's fuzzy score clears the default
        // threshold, so the auto-accept's only possible refusal source below is
        // the full-coverage gate (a below-threshold score would refuse it too
        // and the ask would prove nothing about the gate).
        var best = FuzzyMatcher.FindBestMatchWithScore(
            "karma bodom", new BaseItem[] { karma, bodomSong }, s => KeywordMatcher.ScoringName(s.Name));
        Assert.True(best!.Value.Score >= FuzzyMatcher.GetDefaultThreshold(null));

        // The CONFIRM ask specifically ("Meintest du Karma?", the one-match
        // FuzzySuggestionPrompt), not the below-threshold multi list. It speaks
        // the JOINED query in its {0} ("karma bodom"), and under the ORIGINAL
        // fragment "karma" the gate would PASS and silently play "Karma", so
        // the ask proves the gate read the JOINED tokens. Note the unquoted
        // "Karma" matches the SSML variant only (the plain-text variant renders
        // "Meintest du 'Karma'"); SpeechOf strips the markup either way.
        Assert.Contains("karma bodom", SpeechOf(response));
        Assert.Contains("Meintest du Karma", SpeechOf(response));
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
    }

    // The AddToQueue twin of the multi-hit shape (JF-992 review round: the
    // question flow was pinned at PlaySong only, leaving a twin regression
    // invisible): the same two partial-coverage phonetic hits must produce the
    // ask at the queue site too, never an enqueue of the best partial candidate.
    [Fact]
    public async Task AddToQueue_JoinedPhraseRetry_MultiPhoneticHits_AsksInsteadOfEnqueueing()
    {
        var karma = new Audio { Name = "Karma", Id = Guid.NewGuid() };
        var bodomSong = new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (karma, 80.0), (bodomSong, 40.0));
        SetupAllQueriesEmpty();

        var handler = new AddToQueueIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.LoggerFactory, songNgramIndex: songIndex.Object);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateQueueRequest(IntentNames.AddToQueue, "karma", "bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        AssertQueueUntouched(session);
        Assert.NotNull(response.SessionAttributes);
        Assert.True(response.SessionAttributes.ContainsKey(DisambiguationHelper.AttrMatches));
        Assert.NotEqual(true, response.Response?.ShouldEndSession);
        Assert.Contains("karma bodom", SpeechOf(response));
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
    }

    // The PlayNext twin of the multi-hit shape: the ask, never an insert.
    [Fact]
    public async Task PlayNext_JoinedPhraseRetry_MultiPhoneticHits_AsksInsteadOfInserting()
    {
        var karma = new Audio { Name = "Karma", Id = Guid.NewGuid() };
        var bodomSong = new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (karma, 80.0), (bodomSong, 40.0));
        SetupAllQueriesEmpty();

        var handler = new PlayNextIntentHandler(
            _fx.SessionManager.Object, _fx.Config, _fx.LibraryManager.Object,
            _fx.UserManager.Object, _fx.LoggerFactory, songNgramIndex: songIndex.Object);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateQueueRequest(IntentNames.PlayNext, "karma", "bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        AssertQueueUntouched(session);
        Assert.NotNull(response.SessionAttributes);
        Assert.True(response.SessionAttributes.ContainsKey(DisambiguationHelper.AttrMatches));
        Assert.NotEqual(true, response.Response?.ShouldEndSession);
        Assert.Contains("karma bodom", SpeechOf(response));
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
    }

    // The single-hit acceptance must not kill the retry's purpose: a candidate
    // that accounts for EVERY joined token (the de-DE split-slot recovery,
    // "up" + "the bottom" joining to {up, bottom} against the title "Up from the
    // Bottom") still plays when the PHONETIC stage is the leg that produced it.
    [Fact]
    public async Task PlaySong_SplitSlot_SinglePhoneticHitFullCoverage_StillPlaysTitle()
    {
        var song = new Audio { Name = "Up from the Bottom", Id = Guid.NewGuid() };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(new[] { "up", "bottom" }, (song, 75.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreatePlaySongRequest("up", "the bottom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        Assert.NotNull(TestHelpers.GetPlayDirective(response));
        Assert.DoesNotContain(ArtistMissTellMarker, SpeechOf(response));
        Assert.Equal(song.Id, session.FullNowPlayingItem!.Id);
        Assert.Single(phoneticReceived);
        Assert.Equal(new[] { "up", "bottom" }, phoneticReceived[0]);
    }

    // ---------------------------------------------------------------
    // The documented boundary: 3+ token joins stay ungated (the
    // JF-508 short-query scope, mirroring
    // KeywordMatcherTests.HasFullKeywordCoverage_ThreeWordQuery_NotGated)
    // ---------------------------------------------------------------

    // A 3-token join ("up from the bottom" + "bodom" tokenizes to
    // {up, bottom, bodom}) with a single candidate covering only "bodom":
    // HasFullKeywordCoverage self-disarms above 2 tokens, so the gate passes
    // the list through and the site serves it. This pins today's deliberate
    // boundary (each word of a long query carries less identifying meaning,
    // the JF-508 doctrine); a future widening of the gate to all token counts
    // turns this fact red before it silently refuses long-join recoveries.
    [Fact]
    public async Task PlaySong_ThreeTokenJoin_SinglePartialPhoneticHit_StillServed_TheJf508Boundary()
    {
        var song = new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() };
        var threeTokens = new[] { "up", "bottom", "bodom" };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(threeTokens, (song, 50.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreatePlaySongRequest("up from the bottom", "bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        Assert.NotNull(TestHelpers.GetPlayDirective(response));
        Assert.DoesNotContain(ArtistMissTellMarker, SpeechOf(response));
        Assert.Equal(song.Id, session.FullNowPlayingItem!.Id);
        Assert.Single(phoneticReceived);
        Assert.Equal(threeTokens, phoneticReceived[0]);
    }
}
