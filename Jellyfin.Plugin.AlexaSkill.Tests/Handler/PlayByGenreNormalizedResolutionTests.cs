#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-1033: the PlayByGenre normalized resolution tier. The exact Genres query
/// only plays a spoken phrase equal to a library tag verbatim; when the artist
/// fallback ALSO misses, the handler resolves the value against the
/// background-warmed genre vocabulary index (normalized universe, RANK-mode
/// entry, junk tags dropped) and re-queries with the RAW tags carrying the
/// winner. The tier is strictly additive over today's outcomes: the JF-463
/// artist recovery keeps precedence (a title that matches both an artist and a
/// genre word still plays the artist, review finding F1). These tests run the
/// handler against the REAL index service over the fixture's library mock (the
/// GenreMissSuggestionTests shape); the rule and the read contract are pinned
/// in GenreTagNormalizationTests and GenreVocabularyIndexServiceTests. The
/// miss-path semantics behind the tier (artist fallback, plain Tell,
/// suggestions) must stay byte-identical.
/// </summary>
[Collection("Plugin")]
public class PlayByGenreNormalizedResolutionTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();

    private PlayByGenreIntentHandler CreateHandler(IGenreVocabularyIndex? genreIndex)
        => new(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object,
            _fx.LoggerFactory,
            genreVocabularyIndex: genreIndex);

    private static IntentRequest GenreIntent(string genre, string locale = "en-US")
    {
        var intent = new Intent { Name = IntentNames.PlayByGenre };
        intent.Slots = new Dictionary<string, Slot>
        {
            ["genre"] = new Slot { Name = "genre", Value = genre }
        };
        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

    /// <summary>
    /// A REAL index service started over the fixture's library mock (the
    /// vocabulary LOAD rides the mock's Genre/MusicGenre-kind query, answered by
    /// <see cref="SetupGenreFlow"/>). The caller must Dispose it.
    /// </summary>
    private async Task<GenreVocabularyIndexService> CreateStartedIndexAsync()
    {
        var service = new GenreVocabularyIndexService(
            _fx.LibraryManager.Object,
            _fx.LoggerFactory.CreateLogger<GenreVocabularyIndexService>());
        await service.StartAsync(CancellationToken.None);
        return service;
    }

    /// <summary>
    /// The mock dispatcher: vocabulary queries answer the index's rows (the
    /// index load only), genre item queries resolve through the table with the
    /// server's ANY-of semantics (an item plays when its tag matches ANY queried
    /// tag; Jellyfin v10.11.8 and the 12.x line, source-verified) and record
    /// every Genres array the handler issued, in order. LOCAL by design beside
    /// the shared TestHelpers.GenreFlow.Dispatch (review finding F5): the shared
    /// dispatcher reads only the FIRST tag of q.Genres and cannot serve this
    /// suite's multi-tag OR queries, per-test vocabulary rows, or query-array
    /// recording; extend the shared one when a third OR-shaped consumer appears.
    /// </summary>
    private void SetupGenreFlow(Dictionary<string, BaseItem> genreTable, List<string[]> genreQueriesSeen, IReadOnlyList<BaseItem> indexGenres)
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                if (GenreFlow.IsVocabularyQuery(q))
                {
                    return indexGenres;
                }

                if (q.Genres != null && q.Genres.Count > 0)
                {
                    genreQueriesSeen.Add(q.Genres.ToArray());
                    return genreTable
                        .Where(kvp => q.Genres.Contains(kvp.Key))
                        .Select(kvp => kvp.Value)
                        .ToList();
                }

                return new List<BaseItem>();
            });
    }

    private static IReadOnlyList<BaseItem> Tags(params string[] names)
        => names.Select(n => (BaseItem)new MusicGenre { Name = n, Id = Guid.NewGuid() }).ToList();

    // AC#1: a spoken variant that misses the exact query (hyphen vs the tag's
    // space) resolves through the index and re-queries with the RAW tag; the
    // exact query stays first, the tier's query second.
    [Fact]
    public async Task ExactMiss_NormalizedVariantHit_RequeriesRawTagAndPlays()
    {
        var song = new Audio { Name = "Hip Hop Song", Id = Guid.NewGuid() };
        var queries = new List<string[]>();
        SetupGenreFlow(
            new Dictionary<string, BaseItem> { ["Hip Hop"] = song },
            queries,
            Tags("Hip Hop"));

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("hip-hop"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            Assert.NotNull(TestHelpers.GetPlayDirective(response));
            Assert.Equal(2, queries.Count);
            Assert.Equal(new[] { "hip-hop" }, queries[0]);   // the exact query, unchanged
            Assert.Equal(new[] { "Hip Hop" }, queries[1]);   // the tier's re-query carries the RAW tag
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#2 (the measured requirement): the rank-mode pick at the handler. 'pop'
    // must resolve the standalone 'Pop' tag, never a longer containing tag,
    // even when the containing tag is the vocabulary's FIRST candidate (the
    // early-exit steal FindBestMatchWithScore measured at 31/59).
    [Fact]
    public async Task ExactMiss_RankMode_PicksExactNormalizedWinner_NotTheContainingTag()
    {
        var popSong = new Audio { Name = "Pop Song", Id = Guid.NewGuid() };
        var queries = new List<string[]>();
        SetupGenreFlow(
            new Dictionary<string, BaseItem>
            {
                ["Pop"] = popSong,
                ["Alternative Pop"] = new Audio { Name = "Alt Pop Song", Id = Guid.NewGuid() }
            },
            queries,
            Tags("Alternative Pop", "Pop")); // the containing tag listed FIRST

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("pop"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            Assert.NotNull(TestHelpers.GetPlayDirective(response));
            Assert.Equal(2, queries.Count);
            Assert.Equal(new[] { "Pop" }, queries[1]); // exactly the winner's tag, nothing else
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#3: a compound-tag genre spoken bare ('disco' with 'Disco' existing only
    // inside compound tags) re-queries with the whole compound string and plays
    // (the task's device-check case).
    [Fact]
    public async Task ExactMiss_CompoundComponentSpokenBare_PlaysTheCompoundTag()
    {
        var song = new Audio { Name = "Disco Song", Id = Guid.NewGuid() };
        var queries = new List<string[]>();
        SetupGenreFlow(
            new Dictionary<string, BaseItem> { ["Disco;Electro;Funk"] = song },
            queries,
            Tags("Disco;Electro;Funk"));

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("disco"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            Assert.NotNull(TestHelpers.GetPlayDirective(response));
            Assert.Equal(new[] { "disco" }, queries[0]);
            Assert.Equal(new[] { "Disco;Electro;Funk" }, queries[1]);
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#4: the winner maps to EVERY raw tag carrying it and the one ANY-of
    // re-query plays the union (the standalone tag and the compounds).
    [Fact]
    public async Task ExactMiss_WinnerQueriesEveryTagCarryingIt()
    {
        var popSong = new Audio { Name = "Pop Song", Id = Guid.NewGuid() };
        var compoundSong = new Audio { Name = "Pop Rock Song", Id = Guid.NewGuid() };
        var queries = new List<string[]>();
        SetupGenreFlow(
            new Dictionary<string, BaseItem>
            {
                ["Pop"] = popSong,
                ["Pop;Rock"] = compoundSong
            },
            queries,
            Tags("Pop", "Pop;Rock"));

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            var session = _fx.CreateSession();
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("pop"), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

            Assert.NotNull(TestHelpers.GetPlayDirective(response));
            Assert.Equal(2, queries.Count);
            Assert.Equal(new[] { "Pop", "Pop;Rock" }, queries[1].OrderBy(t => t, StringComparer.Ordinal).ToArray());
            Assert.Equal(2, session.NowPlayingQueue!.Count); // the OR union, both songs
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#5: junk tags never win at the handler level: the vocabulary carries the
    // measured noise ('A', '---', '254', the numeric-prefix artifact) and 'rock'
    // still resolves to the real tag.
    [Fact]
    public async Task ExactMiss_JunkVocabularyNeverWins()
    {
        var song = new Audio { Name = "Rock Song", Id = Guid.NewGuid() };
        var queries = new List<string[]>();
        SetupGenreFlow(
            new Dictionary<string, BaseItem> { ["Rock"] = song },
            queries,
            Tags("A", "---", "254", "17 Rock", "Rock"));

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("rock"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            Assert.NotNull(TestHelpers.GetPlayDirective(response));
            Assert.Equal(new[] { "Rock" }, queries[1]);
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#6 (the miss path unchanged): a value nothing resolves keeps the plain
    // NotFoundGenre Tell leading the speech, and the tier issues NO extra query
    // beyond the exact one.
    [Fact]
    public async Task ExactMiss_NothingResolves_KeepsPlainTell_NoRequery()
    {
        var queries = new List<string[]>();
        SetupGenreFlow(new Dictionary<string, BaseItem>(), queries, Tags("Rock"));

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("xyzzyfoo"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            Assert.Null(TestHelpers.GetPlayDirective(response));
            Assert.Single(queries);
            Assert.Equal(new[] { "xyzzyfoo" }, queries[0]);
            Assert.StartsWith(
                ResponseStrings.Get("NotFoundGenre", "en-US", "xyzzyfoo"),
                TestHelpers.GetSpeechText(response),
                StringComparison.Ordinal);
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#7: a WARMING index (present but not loaded) degrades identically: the
    // warming refusal is caught by the tier, the plain Tell answers, and no
    // SkillWarmingUp escape replaces a real answer (the enrichment precedent).
    [Fact]
    public async Task ExactMiss_WarmingIndex_KeepsPlainTell()
    {
        var queries = new List<string[]>();
        SetupGenreFlow(new Dictionary<string, BaseItem>(), queries, new List<BaseItem>());

        var service = new GenreVocabularyIndexService(
            _fx.LibraryManager.Object,
            _fx.LoggerFactory.CreateLogger<GenreVocabularyIndexService>());
        try
        {
            Assert.False(service.IsReady); // never started: the warming shape
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("rock"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            Assert.Null(TestHelpers.GetPlayDirective(response));
            Assert.Single(queries);
            Assert.StartsWith(
                ResponseStrings.Get("NotFoundGenre", "en-US", "rock"),
                TestHelpers.GetSpeechText(response),
                StringComparison.Ordinal);
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#8: the artist fallback still runs BEFORE the resolution tier:
    // 'abbey road' resolves nothing against a far-away vocabulary and plays the
    // confident artist match with the announcement (the JF-463 recovery,
    // unchanged by the new tier).
    [Fact]
    public async Task ExactMiss_ResolutionMiss_StillFeedsTheArtistFallback()
    {
        _fx.SetupUserMock();
        var artistId = Guid.NewGuid();
        var songs = new List<BaseItem> { new Audio { Name = "Come Together", Id = Guid.NewGuid() } };
        var indexGenres = Tags("Jazz");
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                if (GenreFlow.IsVocabularyQuery(q))
                {
                    return indexGenres;
                }

                bool isArtistQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.MusicArtist);
                bool isAudioQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Audio);
                bool hasGenres = q.Genres != null && q.Genres.Count > 0;

                if (hasGenres && isAudioQuery)
                {
                    return new List<BaseItem>(); // every genre query misses (exact and tier alike)
                }

                if (q.SearchTerm != null && isArtistQuery && !hasGenres)
                {
                    return new List<BaseItem> { new MusicArtist { Name = "Abbey Road", Id = artistId } };
                }

                if (q.ArtistIds != null && q.ArtistIds.Length > 0 && isAudioQuery)
                {
                    return songs;
                }

                return new List<BaseItem>();
            });

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            var session = _fx.CreateSession();
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("abbey road"), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

            Assert.NotNull(TestHelpers.GetPlayDirective(response));
            Assert.NotNull(session.NowPlayingQueue);
            Assert.Single(session.NowPlayingQueue);
            Assert.Contains("Abbey Road", TestHelpers.GetSpeechText(response), StringComparison.Ordinal);
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#9 (review finding F1): a title captured by the free-text genre slot
    // that fuzzy-matches BOTH a vocabulary genre ('metallica' contains 'metal',
    // containment 90) and a confident artist keeps playing the ARTIST: the
    // JF-463 recovery outranks the genre tier, so the tier is strictly additive
    // over today's outcomes and never steals a working artist play.
    [Fact]
    public async Task ExactMiss_TitleMatchingArtistAndGenre_PlaysTheArtist_NeverTheGenre()
    {
        _fx.SetupUserMock();
        var artistId = Guid.NewGuid();
        var songs = new List<BaseItem> { new Audio { Name = "Master of Puppets", Id = Guid.NewGuid() } };
        var indexGenres = Tags("Metal");
        var queries = new List<string[]>();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                if (GenreFlow.IsVocabularyQuery(q))
                {
                    return indexGenres;
                }

                bool isArtistQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.MusicArtist);
                bool isAudioQuery = q.IncludeItemTypes != null && q.IncludeItemTypes.Contains(BaseItemKind.Audio);
                bool hasGenres = q.Genres != null && q.Genres.Count > 0;

                if (hasGenres && isAudioQuery)
                {
                    queries.Add(q.Genres.ToArray());
                    return q.Genres.Contains("Metal")
                        ? new List<BaseItem> { new Audio { Name = "Metal Genre Song", Id = Guid.NewGuid() } } // the tier's re-query would hit
                        : new List<BaseItem>();                                                           // the exact 'metallica' tag misses
                }

                if (q.SearchTerm != null && isArtistQuery && !hasGenres)
                {
                    return new List<BaseItem> { new MusicArtist { Name = "Metallica", Id = artistId } };
                }

                if (q.ArtistIds != null && q.ArtistIds.Length > 0 && isAudioQuery)
                {
                    return songs;
                }

                return new List<BaseItem>();
            });

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            var session = _fx.CreateSession();
            SkillResponse response = await handler.HandleAsync(
                GenreIntent("metallica"), _fx.CreateContext(), _fx.CreateUser(), session, CancellationToken.None);

            Assert.NotNull(TestHelpers.GetPlayDirective(response));
            Assert.Contains("Metallica", TestHelpers.GetSpeechText(response), StringComparison.Ordinal);
            // The genre tier never re-queries: the only Genres query is the exact miss.
            Assert.Single(queries);
            Assert.Equal(new[] { "metallica" }, queries[0]);
        }
        finally
        {
            service.Dispose();
        }
    }
}
