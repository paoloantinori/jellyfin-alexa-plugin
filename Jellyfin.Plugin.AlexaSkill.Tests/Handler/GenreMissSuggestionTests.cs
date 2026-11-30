#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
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
/// both arms plus the joined-string hygiene of the name picker.
/// </summary>
[Collection("Plugin")]
public class GenreMissSuggestionTests : PluginTestBase
{
    private readonly HandlerTestFixture _fx = new();

    private static IntentRequest CreateGenreIntent(string genre, string locale = "es-ES")
    {
        var intent = new Intent { Name = IntentNames.PlayByGenre };
        intent.Slots = new Dictionary<string, Slot>
        {
            ["genre"] = new Slot { Name = "genre", Value = genre }
        };
        return new IntentRequest { Intent = intent, Locale = locale, RequestId = "test-req" };
    }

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
        var candidates = new List<BaseItem>();
        foreach (string name in genreNames)
        {
            candidates.Add(new MusicGenre { Name = name, Id = Guid.NewGuid() });
        }

        cache.Put(jellyfinUserId, null, new GenreVocabulary(candidates, new Dictionary<Guid, (string Primary, string? Alternate)>()));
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
            CreateGenreIntent("xyzzyfoo"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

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
            CreateGenreIntent("xyzzyfoo"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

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
            CreateGenreIntent("xyzzyfoo"), _fx.CreateContext(), _fx.CreateUser(), _fx.CreateSession(), CancellationToken.None);

        string speech = TestHelpers.GetSpeechText(response);
        string plain = ResponseStrings.Get("NotFoundGenre", "es-ES", "xyzzyfoo");
        Assert.StartsWith(plain + " ", speech, StringComparison.Ordinal);
        Assert.Contains(ResponseStrings.Get("GenreSuggestions", "es-ES", "Jazz, Rock, Blues"), speech, StringComparison.Ordinal);
    }

    // AC#4: the joined-string hygiene, pinned on the picker directly:
    // shortest first, ordinal-stable on length ties, capped at three.
    [Fact]
    public void BuildGenreSuggestionNames_PicksThreeShortestNames()
    {
        Assert.Equal(
            "Pop, Jazz, Rock",
            PlayByGenreIntentHandler.BuildGenreSuggestionNames(Vocabulary("Rock", "Jazz", "Pop", "Blues", "Soul")));
    }

    // AC#4a: the cap holds when the tie group itself fills the slots.
    [Fact]
    public void BuildGenreSuggestionNames_CapsAtThree()
    {
        Assert.Equal("Jazz, Rock, Soul", PlayByGenreIntentHandler.BuildGenreSuggestionNames(Vocabulary("Blues", "Jazz", "Rock", "Soul")));
    }

    // AC#4b: absurdly long auto-tag names are skipped, not spoken.
    [Fact]
    public void BuildGenreSuggestionNames_SkipsAbsurdlyLongNames()
    {
        Assert.Equal(
            "Jazz",
            PlayByGenreIntentHandler.BuildGenreSuggestionNames(Vocabulary("A Very Long Auto Generated Tag Name Beyond Thirty Chars", "Jazz")));
    }

    // AC#4c: blank names never reach the joined string.
    [Fact]
    public void BuildGenreSuggestionNames_SkipsBlankNames()
    {
        Assert.Equal(
            "Jazz",
            PlayByGenreIntentHandler.BuildGenreSuggestionNames(Vocabulary("  ", string.Empty, "Jazz")));
    }

    // AC#4d: nothing survives the filters means no suggestion (null), the
    // caller's plain-Tell arm.
    [Fact]
    public void BuildGenreSuggestionNames_NothingSurvives_ReturnsNull()
    {
        Assert.Null(PlayByGenreIntentHandler.BuildGenreSuggestionNames(Vocabulary("A Very Long Auto Generated Tag Name Beyond Thirty Chars")));
        Assert.Null(PlayByGenreIntentHandler.BuildGenreSuggestionNames(Vocabulary()));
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
