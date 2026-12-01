#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Response;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cache;
using Jellyfin.Plugin.AlexaSkill.Alexa.Handler;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Handler;

/// <summary>
/// JF-994/JF-997: the constructive genre miss. The miss Tell appends a locale
/// sentence naming up to three genres ONLY when the background-warmed genre
/// vocabulary index has data in hand (JF-997: the third
/// DebouncedLibraryIndexService derivation; the arm it replaced read the kana
/// tier's GenreVocabularyCache, whose only producer sits behind the kana gate,
/// so non-kana households never had suggestions at all). An absent, warming,
/// disabled, or empty index keeps the plain NotFoundGenre Tell
/// byte-identically, because fetching the vocabulary would be a new library
/// query after the miss (the JF-994 constraint). The handler arms run through
/// the REAL index service over the fixture's library mock wherever the real
/// read path matters (ready, empty, warming); the index's own load/filter
/// contract is pinned in GenreVocabularyIndexServiceTests. The picker keeps
/// ONE definition on the vocabulary itself
/// (<see cref="GenreVocabulary.SuggestNames"/>, the cache layer next to its
/// data type).
/// </summary>
[Collection("Plugin")]
public class GenreMissSuggestionTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();

    private PlayByGenreIntentHandler CreateHandler(IGenreVocabularyIndex? genreIndex = null)
        => new(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object,
            LoggerFactory.Create(b => { }),
            genreVocabularyIndex: genreIndex);

    /// <summary>
    /// The genre-miss library: every item query answers empty (no playable genre
    /// items, no artist-fallback hits), while the genre-vocabulary LOAD query
    /// (the only Genre/MusicGenre-kind query on this path) answers
    /// <paramref name="indexGenres"/> when the index is meant to be primed.
    /// </summary>
    private void SetupGenreMiss(List<BaseItem>? indexGenres = null)
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
                indexGenres != null
                    && q.IncludeItemTypes != null
                    && (q.IncludeItemTypes.Contains(BaseItemKind.Genre) || q.IncludeItemTypes.Contains(BaseItemKind.MusicGenre))
                    ? indexGenres
                    : new List<BaseItem>());
    }

    /// <summary>
    /// A REAL index service over the fixture's library mock, started (so it has
    /// loaded and published). The caller must Dispose it (event subscriptions
    /// and timers).
    /// </summary>
    private async Task<GenreVocabularyIndexService> CreateStartedIndexAsync()
    {
        var service = new GenreVocabularyIndexService(
            _fx.LibraryManager.Object,
            _fx.LoggerFactory.CreateLogger<GenreVocabularyIndexService>());
        await service.StartAsync(CancellationToken.None);
        return service;
    }

    // AC#1 (JF-997 shape): no index in hand (the minimal/test ctor, and any
    // construction without the optional dependency) keeps the PLAIN Tell
    // byte-identically.
    [Fact]
    public async Task GenreMiss_NoIndexInHand_KeepsPlainTell()
    {
        SetupGenreMiss();

        var handler = CreateHandler();
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        Assert.Equal(
            ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo"),
            TestHelpers.GetSpeechText(response));
    }

    // AC#2 (JF-997 shape): a READY index over an empty library is the same
    // nothing-in-hand arm (the suggestion is null, not a fetch).
    [Fact]
    public async Task GenreMiss_ReadyIndexOverEmptyLibrary_KeepsPlainTell()
    {
        SetupGenreMiss(indexGenres: new List<BaseItem>());

        var service = await CreateStartedIndexAsync();
        try
        {
            Assert.True(service.IsReady);
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
                _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            Assert.Equal(
                ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo"),
                TestHelpers.GetSpeechText(response));
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#3 (the JF-997 constraint-2 pin): a WARMING index (present but not yet
    // loaded) throws from the read, and the miss tail CATCHES the refusal: the
    // response is the byte-identical plain Tell, never a SkillWarmingUp escape
    // (the miss already ran its item queries; the suggestion is enrichment).
    [Fact]
    public async Task GenreMiss_WarmingIndex_KeepsPlainTellByteIdentically()
    {
        SetupGenreMiss();

        var service = new GenreVocabularyIndexService(
            _fx.LibraryManager.Object,
            _fx.LoggerFactory.CreateLogger<GenreVocabularyIndexService>());
        try
        {
            Assert.False(service.IsReady); // never started: the warming shape
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
                _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            Assert.Equal(
                ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo"),
                TestHelpers.GetSpeechText(response));
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#3a (JF-997 shape): a self-disabled index (the give-up path) degrades
    // identically: the read returns null and the plain Tell speaks. The real
    // disabled-read contract is pinned in GenreVocabularyIndexServiceTests;
    // this arm pins the handler wiring alone (the mock mirrors the disabled
    // service's null answer).
    [Fact]
    public async Task GenreMiss_DisabledIndex_KeepsPlainTell()
    {
        SetupGenreMiss();

        var index = new Mock<IGenreVocabularyIndex>();
        index.SetupGet(i => i.IsReady).Returns(false);
        index.SetupGet(i => i.IsDisabled).Returns(true);
        index.Setup(i => i.SuggestGenreNames()).Returns((string?)null);

        var handler = CreateHandler(index.Object);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        Assert.Equal(
            ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo"),
            TestHelpers.GetSpeechText(response));
    }

    // AC#4 (JF-997 shape): a READY index with vocabulary appends the suggestion
    // sentence naming the shortest names, joined with a comma; the plain
    // sentence still leads. The vocabulary rides the index LOAD query (the
    // kana tier's cache is no longer the source).
    [Fact]
    public async Task GenreMiss_ReadyIndex_AppendsShortestNames()
    {
        SetupGenreMiss(new List<BaseItem>
        {
            new MusicGenre { Name = "Blues", Id = Guid.NewGuid() },
            new MusicGenre { Name = "Jazz", Id = Guid.NewGuid() },
            new MusicGenre { Name = "Rock", Id = Guid.NewGuid() },
            new MusicGenre { Name = "Ambient Electronica Explorations", Id = Guid.NewGuid() }
        });

        var service = await CreateStartedIndexAsync();
        try
        {
            var handler = CreateHandler(service);
            SkillResponse response = await handler.HandleAsync(
                TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
                _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

            string speech = TestHelpers.GetSpeechText(response);
            string plain = ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo");
            Assert.StartsWith(plain + " ", speech, StringComparison.Ordinal);
            Assert.Contains(ResponseStrings.Get("GenreSuggestions", "es-ES", "Jazz, Rock, Blues"), speech, StringComparison.Ordinal);
        }
        finally
        {
            service.Dispose();
        }
    }

    // AC#5: the joined-string hygiene, pinned on the picker directly:
    // shortest first, ordinal-stable on length ties, capped at three.
    [Fact]
    public void SuggestNames_PicksThreeShortestNames()
    {
        Assert.Equal(
            "Pop, Jazz, Rock",
            Vocabulary("Rock", "Jazz", "Pop", "Blues", "Soul").SuggestNames());
    }

    // AC#5a: the cap holds when the tie group itself fills the slots.
    [Fact]
    public void SuggestNames_CapsAtThree()
    {
        Assert.Equal("Jazz, Rock, Soul", Vocabulary("Blues", "Jazz", "Rock", "Soul").SuggestNames());
    }

    // AC#5b: absurdly long auto-tag names are skipped, not spoken.
    [Fact]
    public void SuggestNames_SkipsAbsurdlyLongNames()
    {
        Assert.Equal(
            "Jazz",
            Vocabulary("A Very Long Auto Generated Tag Name Beyond Thirty Chars", "Jazz").SuggestNames());
    }

    // AC#5c: blank names never reach the joined string.
    [Fact]
    public void SuggestNames_SkipsBlankNames()
    {
        Assert.Equal(
            "Jazz",
            Vocabulary("  ", string.Empty, "Jazz").SuggestNames());
    }

    // AC#5d: nothing survives the filters means no suggestion (null), the
    // caller's plain-Tell arm.
    // The quality gate (live 2026-12-01: "A", "---", "254" are real tag noise).
    [Fact]
    public void SuggestNames_RejectsTagNoise_LetterlessOrSingleChar()
    {
        var names = Vocabulary("A", "---", "254", "Jazz", "Rock");
        Assert.Equal("Jazz, Rock", GenreVocabulary.SuggestNames(names.Candidates));
    }

    [Fact]
    public void SuggestNames_NothingSurvives_ReturnsNull()
    {
        Assert.Null(Vocabulary("A Very Long Auto Generated Tag Name Beyond Thirty Chars").SuggestNames());
        Assert.Null(Vocabulary().SuggestNames());
    }

    // AC#5e (JF-994 review fix): the picker enforces the name-dedup contract
    // itself, case-insensitively, so a vocabulary handed duplicate entries
    // (Genre and MusicGenre rows for the same tag) never speaks a name twice.
    // The first occurrence wins (its casing is what gets spoken); the
    // shortest-first order and the cap are unchanged.
    [Fact]
    public void SuggestNames_DedupsDuplicateNamesCaseInsensitively()
    {
        Assert.Equal(
            "Jazz, Rock",
            Vocabulary("Jazz", "jazz", "JAZZ", "Rock", "Rock").SuggestNames());
    }

    private static GenreVocabulary Vocabulary(params string[] names)
    {
        var candidates = new List<BaseItem>();
        foreach (string name in names)
        {
            candidates.Add(new MusicGenre { Name = name, Id = Guid.NewGuid() });
        }

        return new GenreVocabulary(candidates, new Dictionary<Guid, (string Primary, string? Alternate)>());
    }
}
