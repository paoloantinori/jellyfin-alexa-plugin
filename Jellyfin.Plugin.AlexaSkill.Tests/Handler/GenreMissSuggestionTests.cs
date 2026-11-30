#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Response;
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
/// JF-994: the constructive genre miss. The miss Tell appends a locale
/// sentence naming up to three genres ONLY when the request path holds a
/// cached genre vocabulary (the JF-643 kana tier's cache; a cache miss keeps
/// the plain NotFoundGenre Tell byte-identically, because fetching the
/// vocabulary would be a new library query after the miss). These tests pin
/// both arms plus the joined-string hygiene of the name picker, which has
/// ONE definition on the vocabulary itself
/// (<see cref="GenreVocabulary.SuggestNames"/>, the cache layer next to its
/// data type).
/// </summary>
[Collection("Plugin")]
public class GenreMissSuggestionTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();

    private PlayByGenreIntentHandler CreateHandler(GenreVocabularyCache? cache = null)
        => new(
            _fx.SessionManager.Object,
            _fx.Config,
            _fx.LibraryManager.Object,
            _fx.UserManager.Object,
            _fx.UserDataManager.Object,
            LoggerFactory.Create(b => { }),
            genreVocabularyCache: cache);

    private void SetupGenreMiss()
    {
        _fx.SetupUserMock();
        _fx.LibraryManager.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>());
    }

    private static GenreVocabularyCache PrimeCache(Guid jellyfinUserId, params string[] genreNames)
    {
        var cache = new GenreVocabularyCache();
        cache.Put(jellyfinUserId, null, Vocabulary(genreNames));
        return cache;
    }

    // AC#1: no cached vocabulary (the common case on a non-kana household)
    // keeps the PLAIN Tell byte-identically.
    [Fact]
    public async Task GenreMiss_NoVocabularyInHand_KeepsPlainTell()
    {
        SetupGenreMiss();

        var handler = CreateHandler(cache: null);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        Assert.Null(TestHelpers.GetPlayDirective(response));
        Assert.Equal(
            ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo"),
            TestHelpers.GetSpeechText(response));
    }

    // AC#2: an empty cache instance (present but no entry for this scope) is
    // the same nothing-in-hand arm.
    [Fact]
    public async Task GenreMiss_EmptyCache_KeepsPlainTell()
    {
        SetupGenreMiss();

        var handler = CreateHandler(cache: new GenreVocabularyCache());
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        Assert.Equal(
            ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo"),
            TestHelpers.GetSpeechText(response));
    }

    // AC#3: a cached vocabulary appends the suggestion sentence naming the
    // shortest names, joined with a comma; the plain sentence still leads.
    [Fact]
    public async Task GenreMiss_CachedVocabulary_AppendsShortestNames()
    {
        SetupGenreMiss();
        var jellyfinUser = TestHelpers.CreateJellyfinUser();
        _fx.UserManager.Setup(u => u.GetUserById(It.IsAny<Guid>())).Returns(jellyfinUser);
        var cache = PrimeCache(jellyfinUser.Id, "Blues", "Jazz", "Rock", "Ambient Electronica Explorations");

        var handler = CreateHandler(cache);
        SkillResponse response = await handler.HandleAsync(
            TestHelpers.CreateSlotsIntent(IntentNames.PlayByGenre, new[] { ("genre", "xyzzyfoo") }, "es-ES"),
            _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        string plain = ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo");
        Assert.StartsWith(plain + " ", speech, StringComparison.Ordinal);
        Assert.Contains(ResponseStrings.Get("GenreSuggestions", "es-ES", "Jazz, Rock, Blues"), speech, StringComparison.Ordinal);
    }

    // AC#4: the joined-string hygiene, pinned on the picker directly:
    // shortest first, ordinal-stable on length ties, capped at three.
    [Fact]
    public void SuggestNames_PicksThreeShortestNames()
    {
        Assert.Equal(
            "Pop, Jazz, Rock",
            Vocabulary("Rock", "Jazz", "Pop", "Blues", "Soul").SuggestNames());
    }

    // AC#4a: the cap holds when the tie group itself fills the slots.
    [Fact]
    public void SuggestNames_CapsAtThree()
    {
        Assert.Equal("Jazz, Rock, Soul", Vocabulary("Blues", "Jazz", "Rock", "Soul").SuggestNames());
    }

    // AC#4b: absurdly long auto-tag names are skipped, not spoken.
    [Fact]
    public void SuggestNames_SkipsAbsurdlyLongNames()
    {
        Assert.Equal(
            "Jazz",
            Vocabulary("A Very Long Auto Generated Tag Name Beyond Thirty Chars", "Jazz").SuggestNames());
    }

    // AC#4c: blank names never reach the joined string.
    [Fact]
    public void SuggestNames_SkipsBlankNames()
    {
        Assert.Equal(
            "Jazz",
            Vocabulary("  ", string.Empty, "Jazz").SuggestNames());
    }

    // AC#4d: nothing survives the filters means no suggestion (null), the
    // caller's plain-Tell arm.
    [Fact]
    public void SuggestNames_NothingSurvives_ReturnsNull()
    {
        Assert.Null(Vocabulary("A Very Long Auto Generated Tag Name Beyond Thirty Chars").SuggestNames());
        Assert.Null(Vocabulary().SuggestNames());
    }

    // AC#4e (JF-994 review fix): the picker enforces the name-dedup contract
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
