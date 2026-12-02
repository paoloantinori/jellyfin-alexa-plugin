using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// Invariants over locale response strings that the python validators cannot express
/// (they check key coverage, not string shape). JF-487 locks the welcome join and the
/// FindSong count grammar.
/// </summary>
public class LocaleStringsTests
{
    /// <summary>
    /// Separator characters that survive SSML tag-stripping in the Alexa app's
    /// speech transcript: Western comma/period/exclamation, Arabic comma, Japanese
    /// period and full-width exclamation. Scripts without spaces (ja) rely on these.
    /// </summary>
    private static readonly HashSet<char> VisibleSeparators = new(",.!。、،！？！?");

    [Theory]
    [MemberData(nameof(AllLocalesData))]
    public void WelcomeSsml_JoinCarriesVisibleSeparator(string locale)
    {
        // JF-487 defect 4 (device 2026-09-04: "Benvenuto in Jellyfin SkillCosa posso
        // riprodurre?"): the greeting and the follow-up question were joined by ONLY a
        // <break> tag; when the app strips the tag for display the two halves glue
        // together. The char immediately BEFORE the break must be a separator that
        // survives stripping.
        AssertSeparatorBeforeBreak(ResponseStrings.Get("WelcomeSsml", locale), "WelcomeSsml", locale);
        AssertSeparatorBeforeBreak(ResponseStrings.Get("WelcomePersonalizedSsml", locale), "WelcomePersonalizedSsml", locale);
    }

    [Theory]
    [MemberData(nameof(AllLocalesData))]
    public void FindSongFoundMultipleSingular_ExistsWithCountArg(string locale)
    {
        // JF-487 defect 3: the one-candidate prompt needs a grammatical-singular
        // variant ("1 canzone", "1 song"); the key must resolve (not fall back to the
        // key name) and keep the {0} count format arg.
        string singular = ResponseStrings.Get("FindSongFoundMultipleSingular", locale);
        Assert.NotEqual("FindSongFoundMultipleSingular", singular);
        Assert.Contains("{0}", singular);
    }

    /// <summary>
    /// JF-880: the multi-artist disambiguation lead must resolve in every locale
    /// (not fall back to the key NAME, which would speak the literal
    /// "DisambiguateMultipleArtists") and carry BOTH format args: {0} the TOTAL candidate
    /// count that leads the sentence and {1} the capped name list (the
    /// FindSongFoundMultiple sibling convention)
    /// (replacing the JF-729 trailing hint whose More key was removed). The lead
    /// count is always >= 2 at every call site, so plural forms are safe.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllLocalesData))]
    public void DisambiguateMultipleArtists_CarriesListAndTotalCountArgs(string locale)
    {
        string lead = ResponseStrings.Get("DisambiguateMultipleArtists", locale);
        Assert.NotEqual("DisambiguateMultipleArtists", lead);
        Assert.Contains("{0}", lead);
        Assert.Contains("{1}", lead);
    }

    /// <summary>
    /// JF-1001: the action-aware disambiguation prompts (the enqueue/play_next
    /// variants of the DisambiguatePrompt family) must resolve in every locale
    /// (not fall back to the key NAME) and the four prompts keep the {0} name arg
    /// the builders pass; the two reprompts are arg-free like
    /// DisambiguateReprompt.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllLocalesData))]
    public void DisambiguateQueueActionPrompts_ResolveAllLocales(string locale)
    {
        foreach (string key in new[]
        {
            "DisambiguateEnqueuePrompt", "DisambiguateEnqueuePromptSsml",
            "DisambiguatePlayNextPrompt", "DisambiguatePlayNextPromptSsml"
        })
        {
            string value = ResponseStrings.Get(key, locale);
            Assert.NotEqual(key, value);
            Assert.Contains("{0}", value);
        }

        foreach (string key in new[] { "DisambiguateEnqueueReprompt", "DisambiguatePlayNextReprompt" })
        {
            string value = ResponseStrings.Get(key, locale);
            Assert.NotEqual(key, value);
            Assert.NotEmpty(value);
        }
    }

    [Fact]
    public void FindSongCountGrammar_ItItalian_Inflects()
    {
        // it-IT (the device locale) genuinely inflects: singular "canzone", plural
        // "canzoni". The device spoke "1 canzoni".
        Assert.Contains("canzone", ResponseStrings.Get("FindSongFoundMultipleSingular", "it-IT"));
        Assert.Contains("canzoni", ResponseStrings.Get("FindSongFoundMultiple", "it-IT"));
    }

    [Fact]
    public void FindSongCountGrammar_EnUS_Inflects()
    {
        Assert.Contains("song", ResponseStrings.Get("FindSongFoundMultipleSingular", "en-US"));
        Assert.Contains("songs", ResponseStrings.Get("FindSongFoundMultiple", "en-US"));
    }

    /// <summary>
    /// JF-505: the screenless-device VideoApp capability Tell must resolve in every
    /// locale (not fall back to the key name or en-US).
    /// </summary>
    [Theory]
    [MemberData(nameof(AllLocalesData))]
    public void VideoRequiresScreen_ResolvesAllLocales(string locale)
    {
        string value = ResponseStrings.Get("VideoRequiresScreen", locale);
        Assert.NotEqual("VideoRequiresScreen", value);
        Assert.NotEmpty(value);
    }

    /// <summary>
    /// JF-590: no locale response string may wrap a title in an SSML emphasis tag.
    /// Amazon documents emphasis as louder AND slower plus a legacy-TTS quality
    /// fallback (research_alexassml-voice-tags_2026-09-18); titles are delimited by
    /// their adjacent break tags instead. Sweeps the raw locale resource so every
    /// key and a future locale 18 are covered, not just the 12 title keys.
    /// </summary>
    [Theory]
    [MemberData(nameof(ResponseStringLocaleRows))]
    public void ResponseStrings_ContainNoEmphasisTag(string locale)
    {
        string resourceName = $"Jellyfin.Plugin.AlexaSkill.Alexa.Locale.{locale}.json";
        using var stream = typeof(Jellyfin.Plugin.AlexaSkill.Util).Assembly
            .GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);
        using var reader = new System.IO.StreamReader(stream!);
        string raw = reader.ReadToEnd();
        Assert.DoesNotContain("<emphasis", raw, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// JF-593: a non-English locale must not carry a response string identical to
    /// en-US that contains real English words (Jellyfin/Alexa/Skill/api are brand
    /// names and exempt). The pre-sweep state had whole families untranslated
    /// (FindSong conversation, resume/restart, skip, book search). Sweeping the raw
    /// embedded resources keeps a future key or locale from landing untranslated.
    /// </summary>
    [Theory]
    [MemberData(nameof(NonEnglishResponseStringLocaleRows))]
    public void ResponseStrings_NonEnglishLocale_HasNoEnUsIdenticalProse(string locale)
    {
        var en = ReadLocaleResource("en-US");
        var target = ReadLocaleResource(locale);
        foreach (var (key, value) in target)
        {
            if (!en.TryGetValue(key, out string? enValue) || !HasEnglishWord(value))
            {
                continue;
            }

            if (IdenticalCrossLanguageValues.TryGetValue((locale, key), out string? expected))
            {
                // Exempted pairs stay PINNED to the known-good identity: if either
                // side later changes, this asserts instead of trusting forever.
                Assert.Equal(Normalize(expected), Normalize(value));
                continue;
            }

            Assert.False(
                Normalize(value) == Normalize(enValue),
                $"{key} [{locale}] is en-US prose (possibly a stale pre-contraction copy): '{value}'");
        }
    }

    /// <summary>
    /// Values that equal en-US because the WORD itself is the same in that language
    /// (French "minutes" is spelled like English; JF-618's SleepTimerUnitMinutes),
    /// pinned to the known-good literal: a later change on either side asserts here
    /// instead of passing as a trusted identity.
    /// </summary>
    private static readonly Dictionary<(string Locale, string Key), string> IdenticalCrossLanguageValues = new()
    {
        [("fr-FR", "SleepTimerUnitMinutes")] = "{0} minutes",
        [("fr-CA", "SleepTimerUnitMinutes")] = "{0} minutes",
    };

    /// <summary>
    /// Collapses contraction and punctuation drift so a stale English copy that
    /// predates an en-US contraction ("You are at the beginning." vs "You're at
    /// the beginning.") still compares equal to its origin.
    /// </summary>
    private static string Normalize(string value)
    {
        var text = value.ToLowerInvariant().Replace('’', '\'');
        foreach (var (expanded, contraction) in new[]
        {
            ("you are", "you're"), ("that is", "that's"), ("it is", "it's"),
            ("i am", "i'm"), ("there is", "there's"), ("what is", "what's"),
            ("we are", "we're"), ("do not", "don't"), ("did not", "didn't"),
            ("does not", "doesn't"), ("cannot", "can't"), ("could not", "couldn't"),
            ("i have", "i've"), ("you have", "you've"), ("is not", "isn't"),
        })
        {
            text = text.Replace(contraction, expanded);
        }

        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
    }

    public static TheoryData<string> NonEnglishResponseStringLocaleRows()
    {
        var data = new TheoryData<string>();
        foreach (string locale in TestLocales.ResponseStringLocales())
        {
            if (!locale.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
            {
                data.Add(locale);
            }
        }

        return data;
    }

    private static Dictionary<string, string> ReadLocaleResource(string locale)
    {
        string resourceName = $"Jellyfin.Plugin.AlexaSkill.Alexa.Locale.{locale}.json";
        using var stream = typeof(Jellyfin.Plugin.AlexaSkill.Util).Assembly
            .GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);
        using var doc = System.Text.Json.JsonDocument.Parse(stream!);
        return doc.RootElement.EnumerateObject()
            .Where(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.String)
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty);
    }

    /// <summary>ASCII letter runs of 2+ chars, excluding brand names; script-specific
    /// locales (hi/ja/ar) carry no ASCII words at all outside brands, so any hit is
    /// residue; Latin-script locales hit only on real English words after the fix.</summary>
    private static bool HasEnglishWord(string value)
    {
        var text = value;
        foreach (System.Text.RegularExpressions.Match word in System.Text.RegularExpressions.Regex.Matches(text, "[A-Za-z']+"))
        {
            var w = word.Value;
            if (w.Length >= 2
                && !string.Equals(w, "Jellyfin", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(w, "Alexa", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(w, "Skill", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(w, "api", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static TheoryData<string> ResponseStringLocaleRows()
    {
        var data = new TheoryData<string>();
        foreach (string locale in TestLocales.ResponseStringLocales())
        {
            data.Add(locale);
        }

        return data;
    }

    [Fact]
    public void VideoRequiresScreen_ItItalian_UsesTaskWording()
    {
        Assert.Contains("dispositivo con schermo", ResponseStrings.Get("VideoRequiresScreen", "it-IT"));
    }

    [Theory]
    [MemberData(nameof(ResponseStringLocaleRows))]
    public void AllSsmlKeys_ParseAsXmlInsideSpeak(string locale)
    {
        // Live device incident 2026-10-14 (Paolo's round): the JF-865
        // CrossMediaVideoOfferSsml was REJECTED by Alexa as "Invalid SSML
        // Output Speech ... [1,68]" because the locale value carried an
        // over-escaped literal backslash before the break tag's quotes
        // (time=\"200ms\"); the device parser dies at the backslash. The class
        // is every Ssml-suffixed template (23 keys x 17 locales; all are
        // runtime-wrapped in <speak> by SpeechBuilder), and simulate-skill
        // does NOT validate SSML, so the guard sweeps EVERY *Ssml key per
        // locale, parse-only (some values are tag-free plain prose, so no
        // element assertion), placeholders left in place ({n} is XML-inert).
        // The thrown XmlException names the parse position; the theory row
        // names the locale; ReadLocaleResource is the same loader the prose
        // sweeps in this file use.
        foreach (KeyValuePair<string, string> pair in ReadLocaleResource(locale))
        {
            if (!pair.Key.EndsWith("Ssml", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                _ = System.Xml.Linq.XElement.Parse($"<speak>{pair.Value}</speak>");
            }
            catch (System.Xml.XmlException ex)
            {
                Assert.Fail($"Ssml key '{pair.Key}' ({locale}) is not parseable XML: {ex.Message}");
            }
        }
    }

    public static TheoryData<string> AllLocalesData()
    {
        var data = new TheoryData<string>();
        foreach (string locale in TestLocales.AllLocales())
        {
            data.Add(locale);
        }

        return data;
    }

    private static void AssertSeparatorBeforeBreak(string ssml, string key, string locale)
    {
        int breakIndex = ssml.IndexOf("<break", StringComparison.Ordinal);
        Assert.True(breakIndex > 0, $"{key} [{locale}] must contain a <break> join");

        // Walk back over whitespace: the separator may sit one space before the tag
        // ("Skill, <break/>"); what must NOT happen is a letter/digit directly joined
        // to the tag ("Skill<break/>"), which strips to "SkillCosa...".
        int i = breakIndex - 1;
        while (i >= 0 && char.IsWhiteSpace(ssml[i]))
        {
            i--;
        }

        Assert.True(i >= 0 && VisibleSeparators.Contains(ssml[i]),
            $"{key} [{locale}] must carry a visible separator (comma/period/exclamation) before the <break> tag; found '{(i >= 0 ? ssml[i] : '?')}'");
    }
}
