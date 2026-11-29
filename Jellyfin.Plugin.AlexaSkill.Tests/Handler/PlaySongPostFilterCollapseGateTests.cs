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
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Session;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-993: the JF-921 blocked-launch filter sits BEFORE PlaySong's Count
/// branches by design, so a MULTI-candidate list that collapses to exactly ONE
/// playable survivor falls out of the multi shape's reach. HandleFuzzyMiss's
/// JF-508 gate (and its ask) only runs on Count > 1, while the single-candidate
/// tail serves unconditionally. These pins drive the collapse shape through
/// HandleAsync on three sources (the JF-982 joined-phrase retry, the no-musician
/// n-gram fallback, the artist-scoped fallback): the phonetic stage hands back a
/// partial-coverage playable hit plus a zero-runtime JF-921-blocked hit, the
/// filter drops the blocked row, and the surviving partial candidate must NOT
/// auto-play. It falls to the same not-found/cascade wording an empty draw (or
/// the JF-980 all-blocked draw) already uses. The green controls pin the
/// boundaries: a COVERING survivor still plays, an AutoPlay-behavior user still
/// plays (the site's multi-shape exemption), 3+ token queries stay ungated (the
/// JF-508 short-query boundary), and a TRUE single (no collapse; the JF-384
/// accent-drift recovery class) keeps today's serve.
/// </summary>
[Collection("Plugin")]
public class PlaySongPostFilterCollapseGateTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new HandlerTestFixture();

    private static readonly string[] JoinTokens = { "karma", "bodom" };

    /// <summary>
    /// A phonetic-stage token-aware song index fake (the JoinedPhrasePhoneticCoverageTests
    /// shape): the exact stage records its tokens and ALWAYS misses (nothing covers
    /// both join tokens, KeywordMatcher.Score's 100% veto); the phonetic stage records
    /// its tokens and returns the staged hits ONLY for the expected tokens.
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

    private static IntentRequest CreateSongOnlyRequest(string song, string locale = "en-US")
    {
        var intent = new Intent { Name = IntentNames.PlaySong };
        intent.Slots = new Dictionary<string, Slot> { ["song"] = new Slot { Name = "song", Value = song } };
        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

    private static IntentRequest CreateSongWithMusicianRequest(string song, string musician, string locale = "en-US")
        => TestHelpers.CreatePlaySongIntent(song, new Slot { Name = "musician", Value = musician }, locale);

    private static void AssertNoPlay(SkillResponse response)
        => TestHelpers.AssertNoAudioPlayDirective(response);

    private static void AssertQueueUntouched(SessionInfo session)
    {
        Assert.Null(session.FullNowPlayingItem);
        Assert.True(session.NowPlayingQueue == null || session.NowPlayingQueue.Count == 0);
    }

    private static string SpeechOf(SkillResponse response)
        => TestHelpers.GetSpeechTextOrNull(response) ?? string.Empty;

    /// <summary>
    /// The real-predicate fact grounding the pins: under the two-word query
    /// "karma bodom" the survivor "Karma" does NOT pass the JF-508 gate ("bodom"
    /// is unaccounted) while "Up from the Bottom" fully accounts for {up, bottom},
    /// and a three-token query self-disarms the gate (the pinned JF-508 boundary).
    /// </summary>
    [Fact]
    public void RealPredicate_PartialSurvivorFails_CoveringSurvivorPasses_ThreeTokensSelfDisarm()
    {
        Assert.False(KeywordMatcher.HasFullKeywordCoverage(
            KeywordMatcher.Tokenize("karma bodom", "de-DE"), KeywordMatcher.ScoringName("Karma"), "de-DE"));
        Assert.True(KeywordMatcher.HasFullKeywordCoverage(
            KeywordMatcher.Tokenize("up the bottom", "de-DE"), KeywordMatcher.ScoringName("Up from the Bottom"), "de-DE"));
        Assert.True(KeywordMatcher.HasFullKeywordCoverage(
            KeywordMatcher.Tokenize("up from the bottom bodom", "de-DE"), KeywordMatcher.ScoringName("Bodom After Midnight"), "de-DE"));
    }

    // ---------------------------------------------------------------
    // RED: the collapse must not auto-play the partial survivor
    // (three sources: joined-phrase retry, no-musician n-gram
    // fallback, artist-scoped fallback)
    // ---------------------------------------------------------------

    // The JF-982 joined-phrase retry: song slot "karma" (a real title the library
    // does not have) + musician "bodom" (absent artist) joins to {karma, bodom};
    // the phonetic stage returns "Karma" (partial coverage: the karma word alone)
    // plus a zero-runtime JF-921-blocked "Bodom After Midnight". The filter drops
    // the blocked row, and the collapsed survivor must NOT auto-play: the honest
    // flow is the miss cascade's not-found Tell an empty draw already uses (the
    // artist genuinely does not exist, so the cascade branch, not the
    // by-artist Tell, is the shape this source's zero-results branch takes).
    [Fact]
    public async Task PlaySong_JoinedPhraseRetry_CollapseToPartialSurvivor_DoesNotAutoPlay()
    {
        var karma = new Audio { Name = "Karma", Id = Guid.NewGuid() };
        var blocked = TestHelpers.CreateBlockedSong("Bodom After Midnight");
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (karma, 80.0), (blocked, 40.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateSongWithMusicianRequest("karma", "bodom", "de-DE"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        AssertQueueUntouched(session);
        Assert.Contains("kein Lied mit dem Namen", SpeechOf(response));
        Assert.Contains("karma bodom", SpeechOf(response));
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
    }

    // The no-musician n-gram fallback: the song slot itself is the two-word query
    // ("karma bodom"), the exact stage misses, and the phonetic stage returns the
    // same partial-plus-blocked pair. The same collapse, the same refusal: the
    // song-miss cascade (all tiers empty here) ends in the honest not-found Tell.
    [Fact]
    public async Task PlaySong_NoMusician_NgramFallback_CollapseToPartialSurvivor_DoesNotAutoPlay()
    {
        var karma = new Audio { Name = "Karma", Id = Guid.NewGuid() };
        var blocked = TestHelpers.CreateBlockedSong("Bodom After Midnight");
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (karma, 80.0), (blocked, 40.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateSongOnlyRequest("karma bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        AssertQueueUntouched(session);
        Assert.Contains("couldn't find any songs with the name", SpeechOf(response));
        Assert.Contains("karma bodom", SpeechOf(response));
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
    }

    // The artist-scoped fallback (musician FOUND, so artistsIds is populated):
    // the artist's own songs contain the partial playable hit plus the blocked
    // row, the real ScoreWithPhoneticFallback admits both at 50% coverage, and
    // the collapse must refuse to the by-name-and-artist Tell this source's
    // zero-results branch already speaks.
    [Fact]
    public async Task PlaySong_ArtistScopedFallback_CollapseToPartialSurvivor_DoesNotAutoPlay()
    {
        _fx.SetupUserMock();
        var artistId = Guid.NewGuid();
        var karma = new Audio { Name = "Karma", Id = Guid.NewGuid() };
        var blocked = TestHelpers.CreateBlockedSong("Bodom After Midnight");
        var artist = new MusicArtist { Name = "The Twilight Singers", Id = artistId };

        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns<InternalItemsQuery>(q =>
            {
                // Artist search: the artist exists.
                if (q.IncludeItemTypes != null && q.IncludeItemTypes.Any(t => t == BaseItemKind.MusicArtist))
                {
                    return new List<BaseItem> { artist };
                }

                // Exact song search (SearchTerm): misses.
                if (q.SearchTerm != null && q.IncludeItemTypes != null && q.IncludeItemTypes.Any(t => t == BaseItemKind.Audio))
                {
                    return new List<BaseItem>();
                }

                // Artist-songs fallback (ArtistIds, no SearchTerm): the pair.
                if (q.ArtistIds != null && q.ArtistIds.Length > 0 && q.SearchTerm == null
                    && q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Audio))
                {
                    return new List<BaseItem> { karma, blocked };
                }

                return new List<BaseItem>();
            });

        var handler = CreateSongHandler(null);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateSongWithMusicianRequest("karma bodom", "twilight singers"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        AssertNoPlay(response);
        AssertQueueUntouched(session);
        Assert.Contains("couldn't find any songs with the name", SpeechOf(response));
        Assert.Contains("karma bodom", SpeechOf(response));
    }

    // ---------------------------------------------------------------
    // GREEN controls: the boundaries of the gate
    // ---------------------------------------------------------------

    // A COVERING survivor still auto-plays: the split-slot recovery join
    // {up, bottom} fully accounts for "Up from the Bottom", so the collapse
    // serve keeps today's behavior byte-identically (the tail serve, not the
    // fuzzy auto-play path).
    [Fact]
    public async Task PlaySong_JoinedPhraseRetry_CollapseToCoveringSurvivor_StillPlays()
    {
        var song = new Audio { Name = "Up from the Bottom", Id = Guid.NewGuid() };
        var blocked = TestHelpers.CreateBlockedSong("Karma");
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(
            new[] { "up", "bottom" }, (song, 75.0), (blocked, 40.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateSongWithMusicianRequest("up", "the bottom", "de-DE"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        Assert.NotNull(TestHelpers.GetPlayDirective(response));
        Assert.Equal(song.Id, session.FullNowPlayingItem!.Id);
        Assert.Single(phoneticReceived);
        Assert.Equal(new[] { "up", "bottom" }, phoneticReceived[0]);
    }

    // The AutoPlay-behavior exemption is HONORED at the collapse gate (the site's
    // own multi-shape gate exempts AutoPlay users, HandleFuzzyMiss's AutoPlay
    // disjunct; a blocked co-candidate must not flip an AutoPlay user's outcome
    // from play to refusal). The JF-992 composite's no-exemption divergence is
    // the manufactured-single-hit doctrine and stays in the composite.
    [Fact]
    public async Task PlaySong_JoinedPhraseRetry_CollapseToPartialSurvivor_AutoPlayUser_StillPlays()
    {
        var karma = new Audio { Name = "Karma", Id = Guid.NewGuid() };
        var blocked = TestHelpers.CreateBlockedSong("Bodom After Midnight");
        var (songIndex, _, _) = PhoneticStageSongIndex(JoinTokens, (karma, 80.0), (blocked, 40.0));
        SetupAllQueriesEmpty();

        var autoPlayUser = _fx.CreateUser();
        autoPlayUser.FuzzyMatchBehavior = FuzzyMatchBehavior.AutoPlay;

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateSongWithMusicianRequest("karma", "bodom", "de-DE"),
            _fx.CreateContext(), autoPlayUser, session, CancellationToken.None);

        Assert.NotNull(TestHelpers.GetPlayDirective(response));
        Assert.Equal(karma.Id, session.FullNowPlayingItem!.Id);
    }

    // The JF-508 short-query boundary: a 3+ token join self-disarms the gate
    // (each word of a long query carries less identifying meaning), so a partial
    // collapsed survivor of a three-token query still plays.
    [Fact]
    public async Task PlaySong_ThreeTokenJoin_CollapseToPartialSurvivor_StillPlays_TheJf508Boundary()
    {
        var song = new Audio { Name = "Bodom After Midnight", Id = Guid.NewGuid() };
        var blocked = TestHelpers.CreateBlockedSong("Karma");
        var threeTokens = new[] { "up", "bottom", "bodom" };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(threeTokens, (song, 50.0), (blocked, 40.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateSongWithMusicianRequest("up from the bottom", "bodom", "de-DE"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        Assert.NotNull(TestHelpers.GetPlayDirective(response));
        Assert.Equal(song.Id, session.FullNowPlayingItem!.Id);
        Assert.Single(phoneticReceived);
        Assert.Equal(threeTokens, phoneticReceived[0]);
    }

    // The TRUE single (the list was never multi) keeps today's ungated serve:
    // the single-hit phonetic recovery is the protected JF-384 accent-drift
    // class, the doctrine JF-992 pinned as "stricter than the no-musician leg"
    // for manufactured joins only. The gate arms on the COLLAPSE (a multi list
    // losing rows to the JF-921 filter), not on single recall.
    [Fact]
    public async Task PlaySong_NoMusician_NgramFallback_TrueSinglePartialHit_StillPlays()
    {
        var karma = new Audio { Name = "Karma", Id = Guid.NewGuid() };
        var (songIndex, _, phoneticReceived) = PhoneticStageSongIndex(JoinTokens, (karma, 80.0));
        SetupAllQueriesEmpty();

        var handler = CreateSongHandler(songIndex);
        var session = _fx.CreateSession();
        var response = await handler.HandleAsync(
            CreateSongOnlyRequest("karma bodom"),
            _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

        Assert.NotNull(TestHelpers.GetPlayDirective(response));
        Assert.Equal(karma.Id, session.FullNowPlayingItem!.Id);
        Assert.Single(phoneticReceived);
        Assert.Equal(JoinTokens, phoneticReceived[0]);
    }
}
