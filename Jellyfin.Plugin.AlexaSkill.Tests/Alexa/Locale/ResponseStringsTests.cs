using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.AlexaSkill.Alexa.Exceptions;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Locale;

[Collection("Plugin")]
public class ResponseStringsTests
{
    private static readonly string[] AllExpectedKeys = new[]
    {
        "UserNotFound", "MediaNotFound", "MediaTypeNotAvailable", "AddedToFavorites", "RemovedFromFavorites",
        "NoMediaPlaying", "FavoriteNoItem", "RatingNoItem",
        "PlaybackFailed", "SomethingWrong", "CouldNotUnderstand",
        "DidNotCatchVideoTitle", "DidNotCatchChannelName", "NotFoundVideo", "NotFoundChannel",
        "DidNotCatchSeasonNumber",
        "NotFoundSongByArtist", "NotFoundSongByNameAndArtist", "NotFoundSongByName",
        "NotFoundAlbumByArtist", "NotFoundAlbumByNameAndArtist", "NotFoundAlbumByName",
        "NoSongsInAlbum", "NotFoundPlaylist", "PlaylistEmpty", "DidNotCatchPlaylistName", "NoFavoriteItems",
        "NoNewlyAddedItems", "NotFoundArtist", "NoSongsForArtist", "Welcome",
        "WelcomeReprompt", "NowPlaying", "NowPlayingWithPosition", "UnknownMedia",
        "HoursAndMinutes", "MinutesAndSeconds", "SecondsOnly", "PositionOfTotal",
        "TrackByArtist", "TrackByArtistFromAlbum", "SeasonEpisode", "PlayingEpisodeByAbsoluteNumber", "SeriesTitle",
        "TitleWithYear", "SearchingMedia", "DisambiguatePrompt", "DisambiguateNext",
        "NoMoreMatches", "DisambiguateReprompt", "UnexpectedYes",
        "StreamTokenNotConfigured",
        "SkillWarmingUp",
        "SkillUpdatingPrefix",
        "VideoStoppedByVoice", "CannotPauseVideoByVoice", "BookStoppedByVoice", "MusicStoppedByVoice",
        // JF-849: the rest of the Cannot* refusal family, enumerated from the
        // production surface (grep Cannot* keys; note some literals sit in
        // branch-bound variables, e.g. PauseIntentHandler's lineKey (a switch
        // expression since JF-871), not directly inside ResponseStrings.Get).
        // CannotPauseVideoByVoice has had no production speaker since the
        // JF-868 always-stopped-line change, and is RETAINED deliberately:
        // the JF-868 pins contemplate speaking it again if device evidence
        // ever shows the stop directive inert during video (the
        // Pause_DuringVideo_StaleTokenStoppedContext memory pin records that
        // supersession rule), so the wording stays warm in all 17 locales.
        "CannotRepeatContent", "CannotRepeatInSeekMode",
        // JF-890: the shuffle twins of the loop refusal pair, spoken by the
        // shared loop/shuffle write-family medium gate.
        "CannotShuffleContent", "CannotShuffleInSeekMode",
        "CannotSetSleepTimerInSeekMode", "CannotSetSleepTimerOverVideo",
        "CannotChangeSpeedOverVideo", "CannotChangeSpeedForBook",
        "CannotNavigateVideoByVoice", "CannotNavigateLiveTvByVoice", "CannotNavigateMusicByVoice",
        // JF-329 photo slideshow: the screen-required capability tell, the
        // album-resolution outcomes, and the showing announcements (incl. the
        // APL header title).
        "PhotosRequireScreen", "PhotoAlbumNotFound", "PhotoAlbumEmpty",
        "NoPhotosFound", "ShowingPhotoAlbum", "ShowingRecentPhotos", "RecentPhotosTitle",
        // JF-865 cross-media video leg: the yes/no offer (plain + SSML) and the
        // AutoServe substitution announcement, the JF-821/JF-824 ledger rule for
        // new user-facing keys.
        "CrossMediaVideoOffer", "CrossMediaVideoOfferSsml", "FoundVideoInstead"
    };

    /// <summary>
    /// JF-849 (code-review finding): the ledger above is hand-maintained, so a
    /// future Cannot* key minted in the locale files but never added here would
    /// drift exactly the way this ledger exists to prevent. This pin makes the
    /// family self-checking: the Cannot* key set in the en-US table (the parent
    /// every other locale mirrors) and the Cannot* subset of AllExpectedKeys must
    /// be identical. A new key added to the locale JSONs without a ledger row now
    /// fails here with a message naming the row to add.
    /// </summary>
    [Fact]
    public void CannotFamily_LocaleKeys_MatchTheLedger()
    {
        using var stream = typeof(Jellyfin.Plugin.AlexaSkill.Util).Assembly
            .GetManifestResourceStream("Jellyfin.Plugin.AlexaSkill.Alexa.Locale.en-US.json");
        Assert.NotNull(stream);
        using var doc = System.Text.Json.JsonDocument.Parse(stream!);
        var localeCannotKeys = doc.RootElement.EnumerateObject()
            .Where(p => p.Name.StartsWith("Cannot", StringComparison.Ordinal))
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var ledgerCannotKeys = AllExpectedKeys
            .Where(k => k.StartsWith("Cannot", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(localeCannotKeys.SetEquals(ledgerCannotKeys),
            "Cannot* family drifted between the en-US locale table and the ledger: " +
            "locale-only [" + string.Join(", ", localeCannotKeys.Except(ledgerCannotKeys)) +
            "], ledger-only [" + string.Join(", ", ledgerCannotKeys.Except(localeCannotKeys)) +
            "]. Add the missing row to AllExpectedKeys (and verify the key is spoken " +
            "by a handler and present in all 17 locale files).");
    }

    /// <summary>
    /// JF-708 (code-review finding): <see cref="ResponseStrings.Get"/> fails soft
    /// (returns the raw key, see Get_MissingKey_ReturnsKey), so a
    /// SkillRefusalException subtype whose ResponseKey is typo'd or missing from a
    /// locale file would be SPOKEN verbatim to the user in that locale. The ledger
    /// above (AllExpectedKeys, walked for all 17 locales by Get_AllKeysPresent) is
    /// the enforcement; this pin ties every refusal subtype to it: each subtype's
    /// ACTUAL ResponseKey (read from a constructed instance, never restated) must be
    /// in the ledger, and a NEW subtype nobody constructed here fails the roster
    /// assertion so its author adds it to both.
    /// </summary>
    [Fact]
    public void SkillRefusalSubtypeResponseKeys_AreCoveredByTheLedger()
    {
        var constructed = new Dictionary<Type, SkillRefusalException>
        {
            [typeof(SkillWarmingUpException)] = new SkillWarmingUpException("artist"),
            [typeof(StreamTokenNotConfiguredException)] = new StreamTokenNotConfiguredException(),
            [typeof(UnplayableByAudioLaunchException)] = new UnplayableByAudioLaunchException("item-id", "News", "LiveTvChannel", 0),
        };

        Type[] declared = typeof(SkillRefusalException).Assembly
            .GetTypes()
            .Where(t => t.IsSubclassOf(typeof(SkillRefusalException)) && !t.IsAbstract)
            .ToArray();

        Assert.True(
            declared.All(constructed.ContainsKey) && constructed.Count == declared.Length,
            "SkillRefusalException subtype roster drifted: declared [" +
            string.Join(", ", declared.Select(t => t.Name).OrderBy(n => n)) +
            "] vs constructed [" + string.Join(", ", constructed.Keys.Select(t => t.Name)) +
            "]. Construct the new subtype here and add its ResponseKey to AllExpectedKeys.");

        foreach (SkillRefusalException refusal in constructed.Values)
        {
            Assert.Contains(refusal.ResponseKey, AllExpectedKeys);
        }
    }

    [Fact]
    public void Get_EnUs_ReturnsEnglishString()
    {
        string result = ResponseStrings.Get("NoMediaPlaying", "en-US");
        Assert.Equal("Nothing is currently playing.", result);
    }

    [Fact]
    public void Get_EnUsDefaultLocale_ReturnsEnglishString()
    {
        string result = ResponseStrings.Get("NoMediaPlaying");
        Assert.Equal("Nothing is currently playing.", result);
    }

    [Fact]
    public void Get_ItIt_ReturnsItalianString()
    {
        string result = ResponseStrings.Get("NoMediaPlaying", "it-IT");
        Assert.Equal("Nessun contenuto in riproduzione.", result);
    }

    [Fact]
    public void Get_UnknownLocale_FallsBackToEnUs()
    {
        string result = ResponseStrings.Get("NoMediaPlaying", "zh-CN");
        Assert.Equal("Nothing is currently playing.", result);
    }

    [Fact]
    public void Get_MissingKey_ReturnsKey()
    {
        string result = ResponseStrings.Get("NonExistentKey", "en-US");
        Assert.Equal("NonExistentKey", result);
    }

    [Fact]
    public void Get_WithArgs_EnUs_FormatsCorrectly()
    {
        string result = ResponseStrings.Get("NotFoundVideo", "en-US", "Inception");
        Assert.Equal("Sorry, I couldn't find any video with the title Inception.", result);
    }

    [Fact]
    public void Get_WithArgs_ItIt_FormatsCorrectly()
    {
        string result = ResponseStrings.Get("NotFoundVideo", "it-IT", "Inception");
        Assert.Equal("Spiacente, non ho trovato nessun video con il titolo Inception.", result);
    }

    [Fact]
    public void Get_WithMultipleArgs_FormatsCorrectly()
    {
        string result = ResponseStrings.Get("NotFoundSongByNameAndArtist", "en-US", "Yesterday", "The Beatles");
        Assert.Equal("Sorry, I couldn't find any songs with the name Yesterday by The Beatles.", result);
    }

    [Theory]
    [MemberData(nameof(TestLocales.LocaleRows), MemberType = typeof(TestLocales))]
    public void Get_AllKeysPresent(string locale)
    {
        foreach (string key in AllExpectedKeys)
        {
            string value = ResponseStrings.Get(key, locale);
            Assert.NotEqual(key, value);
            Assert.NotEmpty(value);
        }
    }

    public static IEnumerable<object[]> EnglishVariantLocales() =>
        TestLocales.AllLocales()
            .Where(locale => locale.StartsWith("en-", StringComparison.OrdinalIgnoreCase)
                && !locale.Equals("en-US", StringComparison.OrdinalIgnoreCase))
            .Select(locale => new object[] { locale });

    [Theory]
    [MemberData(nameof(EnglishVariantLocales))]
    public void Get_EnglishVariants_MatchEnUs(string locale)
    {
        foreach (string key in AllExpectedKeys)
        {
            Assert.Equal(
                ResponseStrings.Get(key, "en-US"),
                ResponseStrings.Get(key, locale));
        }
    }

    [Fact]
    public void Get_NonEnglishLocales_ReturnDifferentStringsFromEnUs()
    {
        string[] nonEnglishLocales = TestLocales.NonEnglishLocales().ToArray();
        foreach (string locale in nonEnglishLocales)
        {
            Assert.NotEqual(
                ResponseStrings.Get("Welcome", "en-US"),
                ResponseStrings.Get("Welcome", locale));
        }
    }

    [Fact]
    public void Reset_ClearsCachedData()
    {
        ResponseStrings.Get("Welcome", "en-US");
        ResponseStrings.Reset();
        string result = ResponseStrings.Get("Welcome", "en-US");
        Assert.Equal("Welcome to Jellyfin Skill, what can I play?", result);
    }

    [Fact]
    public void Get_FallbackToLanguageRoot_ReturnsLanguageRootString()
    {
        // Scenario: "es-MX" missing a key, but "es" (language root) has it
        ResponseStrings.RegisterLocale("es", new Dictionary<string, string> { { "TestKeyRoot", "Valor raiz" } });

        string result = ResponseStrings.Get("TestKeyRoot", "es-MX");
        Assert.Equal("Valor raiz", result);

        // Clean up test locale
        ResponseStrings.Reset();
    }

    [Fact]
    public void Get_FallbackSkipsLanguageRoot_WhenExactMatchExists()
    {
        // Scenario: both "es-MX" and "es" have the key, exact locale wins
        ResponseStrings.RegisterLocale("es", new Dictionary<string, string> { { "TestExactVsRoot", "Root value" } });
        ResponseStrings.RegisterLocale("es-MX", new Dictionary<string, string>
        {
            { "TestExactVsRoot", "Exact value" },
        });

        string result = ResponseStrings.Get("TestExactVsRoot", "es-MX");
        Assert.Equal("Exact value", result);

        ResponseStrings.Reset();
    }

    [Fact]
    public void Get_FallbackChain_ExactToRootToEnUs()
    {
        // Scenario: "pt-BR" doesn't exist at all, no "pt" root, falls to en-US
        ResponseStrings.RegisterLocale("pt-BR", new Dictionary<string, string>());

        string result = ResponseStrings.Get("NoMediaPlaying", "pt-BR");
        Assert.Equal("Nothing is currently playing.", result); // en-US fallback

        ResponseStrings.Reset();
    }

    [Fact]
    public void Get_FallbackChain_SkipsRootWhenRootMissing_FallsToEnUs()
    {
        // Scenario: regional locale exists but is missing key, no language root, en-US has it
        ResponseStrings.RegisterLocale("pt-BR", new Dictionary<string, string>());

        string result = ResponseStrings.Get("NoMediaPlaying", "pt-BR");
        Assert.Equal("Nothing is currently playing.", result);

        ResponseStrings.Reset();
    }

    [Fact]
    public void Get_KeyNotFoundAnywhere_ReturnsKey()
    {
        ResponseStrings.RegisterLocale("xx-YY", new Dictionary<string, string>());

        string result = ResponseStrings.Get("CompletelyMissingKey", "xx-YY");
        Assert.Equal("CompletelyMissingKey", result);

        ResponseStrings.Reset();
    }

    [Fact]
    public void Get_LanguageRootFallback_DoesNotApplyToNonHyphenatedLocale()
    {
        // Scenario: locale "en" (no hyphen) should skip language root step and go to en-US
        ResponseStrings.RegisterLocale("en", new Dictionary<string, string>());

        string result = ResponseStrings.Get("NoMediaPlaying", "en");
        // "en" has no keys, language root is "" (no hyphen), so falls to en-US
        Assert.Equal("Nothing is currently playing.", result);

        ResponseStrings.Reset();
    }
}
