using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-923.4: numbers inside names, both ways. Digits spelled out for the catalog
/// synonyms (the load-bearing half: the production trainer DELIVERS the digit, so
/// the bare digit must ride the catalog value), spoken number words turned back
/// into digits for the search, and the <see cref="SpokenNumbers.MatchesArtistName"/>
/// substitution guard that keeps a spoken number word ("due") from riding a
/// substring hit on "U2" / "Sum 41". Ported from Tergin87/jellyfin-alexa-plugin,
/// with the JF-923.4 scope (fr/en/it only) and the mandatory guard added.
/// </summary>
public class SpokenNumbersTests
{
    [Theory]
    [InlineData(2, "fr", "deux")]
    [InlineData(21, "fr", "vingt et un")]
    [InlineData(71, "fr", "soixante et onze")]
    [InlineData(80, "fr", "quatre-vingts")]
    [InlineData(83, "fr", "quatre-vingt-trois")]
    [InlineData(99, "fr", "quatre-vingt-dix-neuf")]
    [InlineData(182, "fr", "cent quatre-vingt-deux")]
    [InlineData(200, "fr", "deux cents")]
    [InlineData(2, "en", "two")]
    [InlineData(83, "en", "eighty-three")]
    [InlineData(182, "en", "one hundred eighty-two")]
    [InlineData(2, "it", "due")]
    [InlineData(21, "it", "ventuno")]
    [InlineData(83, "it", "ottantatré")]
    [InlineData(88, "it", "ottantotto")]
    [InlineData(182, "it", "centottantadue")]
    public void Spell_WritesNumbersInEachLanguage(int n, string language, string expected)
    {
        Assert.Equal(expected, SpokenNumbers.Spell(n, language));
    }

    [Theory]
    // French words.
    [InlineData("u deux", "u 2")]
    [InlineData("U Deux", "U 2")]
    [InlineData("m quatre vingt trois", "m 83")]
    [InlineData("m quatre-vingt-trois", "m 83")]
    [InlineData("blink cent quatre vingt deux", "blink 182")]
    [InlineData("maroon cinq", "maroon 5")]
    // English words.
    [InlineData("u two", "u 2")]
    [InlineData("m eighty three", "m 83")]
    [InlineData("sum forty-one", "sum 41")]
    // Italian words.
    [InlineData("u due", "u 2")]
    [InlineData("m ottantatré", "m 83")]
    [InlineData("m ottanta tre", "m 83")]
    // No number words at all.
    [InlineData("pink floyd", "pink floyd")]
    [InlineData("the beatles", "the beatles")]
    // The locale-free signature IS the mixed-language pin: the French ASR wrote
    // U2 as "u. two" (fork device log), an English number word inside a French
    // request, so ToDigits reads the UNION of all three languages and every
    // language's rows above convert with no locale involved at all.
    public void ToDigits_ReplacesNumberWords(string spoken, string expected)
    {
        Assert.Equal(expected, SpokenNumbers.ToDigits(spoken));
    }

    [Fact]
    public void QueryVariants_GivesDigitAndCompactForms()
    {
        Assert.Equal(new[] { "u 2", "u2" }, SpokenNumbers.QueryVariants("u deux", "fr-FR"));
        // The ASR's rendering of a spelled letter, with its period (fork device log, M83).
        Assert.Equal(new[] { "m 83", "m83" }, SpokenNumbers.QueryVariants("m. quatre vingt trois", "fr-FR"));
        Assert.Equal(new[] { "u 2", "u2" }, SpokenNumbers.QueryVariants("u. two", "fr-FR"));
        Assert.Equal(new[] { "m 83", "m83" }, SpokenNumbers.QueryVariants("m quatre vingt trois", "fr-FR"));
        Assert.Equal(new[] { "maroon 5" }, SpokenNumbers.QueryVariants("maroon five", "en-US"));
        Assert.Equal(new[] { "u 2", "u2" }, SpokenNumbers.QueryVariants("u due", "it-IT"));
        Assert.Empty(SpokenNumbers.QueryVariants("pink floyd", "fr-FR"));
        Assert.Equal(new[] { "u2" }, SpokenNumbers.QueryVariants("u 2", "fr-FR"));
        Assert.Equal(new[] { "M83" }, SpokenNumbers.QueryVariants("M 83", "fr-FR"));
        Assert.Empty(SpokenNumbers.QueryVariants("m83", "fr-FR"));
    }

    [Fact]
    public void QueryVariants_OutsideScopeLocales_Empty()
    {
        // JF-923.4 scope: fr/en/it only; every other locale keeps its pre-port
        // behavior, so no digit variants are ever offered from them.
        Assert.Empty(SpokenNumbers.QueryVariants("u deux", "de-DE"));
        Assert.Empty(SpokenNumbers.QueryVariants("u due", "es-ES"));
        Assert.Empty(SpokenNumbers.QueryVariants("u two", "ja-JP"));
        Assert.Empty(SpokenNumbers.QueryVariants("u two", string.Empty));
    }

    [Fact]
    public void DigitSynonyms_SplitsSpellsAndBaresDigits()
    {
        // The bare digit first-class: the trainer DELIVERS "2" for a spoken "due"
        // (lab run 20261204-180459-u2-numberword-cov-a1), so ER needs the digit
        // itself on the value, not only inside the split and spelled forms.
        Assert.Equal(new[] { "U 2", "U deux", "2" }, SpokenNumbers.DigitSynonyms("U2", "fr-FR"));
        Assert.Equal(new[] { "M 83", "M quatre-vingt-trois", "83" }, SpokenNumbers.DigitSynonyms("M83", "fr-FR"));
        Assert.Equal(new[] { "Blink 182", "Blink one hundred eighty-two", "182" }, SpokenNumbers.DigitSynonyms("Blink-182", "en-US"));
        Assert.Equal(new[] { "Blink 182", "Blink centottantadue", "182" }, SpokenNumbers.DigitSynonyms("Blink-182", "it-IT"));
        Assert.Equal(new[] { "Maroon five", "5" }, SpokenNumbers.DigitSynonyms("Maroon 5", "en-US"));
        Assert.Equal(new[] { "U 2", "U due", "2" }, SpokenNumbers.DigitSynonyms("U2", "it-IT"));
        Assert.Empty(SpokenNumbers.DigitSynonyms("Pink Floyd", "fr-FR"));
        // A name that IS the digit adds no self-synonym: the value itself is what
        // ER receives. "25" still gains its spelled form; "1989" (> MaxNumber,
        // spelled is a no-op) gains nothing at all.
        Assert.Equal(new[] { "twenty-five" }, SpokenNumbers.DigitSynonyms("25", "en-US"));
        Assert.Empty(SpokenNumbers.DigitSynonyms("1989", "en-US"));
    }

    [Fact]
    public void DigitSynonyms_OutsideScopeLocales_Empty()
    {
        // JF-923.4 scope: the digit catalog forms ship for fr/en/it only; the other
        // locales keep their pre-port catalogs untouched.
        Assert.Empty(SpokenNumbers.DigitSynonyms("U2", "de-DE"));
        Assert.Empty(SpokenNumbers.DigitSynonyms("U2", "es-MX"));
        Assert.Empty(SpokenNumbers.DigitSynonyms("U2", "ja-JP"));
        Assert.Empty(SpokenNumbers.DigitSynonyms("U2", "ar-SA"));
    }

    [Fact]
    public void MatchesArtistName_ExactName_True()
    {
        Assert.True(SpokenNumbers.MatchesArtistName("u2", "U2"));
        Assert.True(SpokenNumbers.MatchesArtistName("Due", "due"));
        Assert.True(SpokenNumbers.MatchesArtistName("pink floyd", "Pink Floyd"));
    }

    [Fact]
    public void MatchesArtistName_WholeToken_True()
    {
        Assert.True(SpokenNumbers.MatchesArtistName("blink 182", "Blink-182"));
        Assert.True(SpokenNumbers.MatchesArtistName("182", "Blink-182"));
        Assert.True(SpokenNumbers.MatchesArtistName("blink", "Blink-182"));
        Assert.True(SpokenNumbers.MatchesArtistName("m 83", "M 83"));
    }

    [Fact]
    public void MatchesArtistName_SubstringOnly_False_TheGuard()
    {
        // THE JF-923.4 mandatory guard: a single number word converted to its digit
        // must never capture an artist whose name merely CONTAINS the digit, and the
        // split form ("u 2") must not hit the compact name ("U2") either: those are
        // the exact shapes that made the fork's probe play the wrong artist.
        Assert.False(SpokenNumbers.MatchesArtistName("2", "U2"));
        Assert.False(SpokenNumbers.MatchesArtistName("2", "Sum 41"));
        Assert.False(SpokenNumbers.MatchesArtistName("u 2", "U2"));
        Assert.False(SpokenNumbers.MatchesArtistName("due", "U2"));
        Assert.False(SpokenNumbers.MatchesArtistName("u deux", "U2"));
        Assert.False(SpokenNumbers.MatchesArtistName("3", "U2"));
        // A bare ONE-digit query is maximally promiscuous (it whole-token-matches
        // every digit-led name), so it never captures by containment; the spoken
        // "due chainz" arrives as the two-token variant "2 chainz" and matches.
        Assert.False(SpokenNumbers.MatchesArtistName("2", "2 Chainz"));
        Assert.True(SpokenNumbers.MatchesArtistName("2 chainz", "2 Chainz"));
    }

    [Fact]
    public void GenerateSynonyms_AppendsDigitFormsAfterThePhoneticOnes()
    {
        // fr carries the French phonetic family capped at PerNameVariantCap; the
        // digit forms append AFTER it, outside the cap (the PartialNameSynonyms
        // rule: rare shapes must never crowd the phonetic family out): the trailing
        // positions pin both membership and ordering.
        List<string> fr = PhoneticSynonymGenerator.GenerateSynonyms("M83", "fr-FR");
        Assert.Equal("M 83", fr[^3]);
        Assert.Equal("M quatre-vingt-trois", fr[^2]);
        Assert.Equal("83", fr[^1]);
    }

    [Fact]
    public void GenerateSynonyms_DigitFormsOnCapFreeLocales_AndScope()
    {
        // en-US has no phonetic generator: the digit forms ARE the whole family.
        Assert.Equal(new[] { "U 2", "U two", "2" }, PhoneticSynonymGenerator.GenerateSynonyms("U2", "en-US"));
        // Out-of-scope locales keep their pre-port behavior exactly (here: no
        // family at all before the port, none after).
        Assert.Empty(PhoneticSynonymGenerator.GenerateSynonyms("U2", "de-DE"));
    }

    [Fact]
    public void CatalogValueFactory_DigitSynonymsTruncateAndCarryTheBareDigit()
    {
        // AC #1: the digit synonyms ride the ONE catalog construction path, so the
        // 140-char slot truncation applies to every form, and the bare digit (what
        // the trainer DELIVERS for a spoken number word) survives on the entry.
        string longName = new string('x', 130) + "2";
        CatalogValue? entry = CatalogValueFactory.Create(
            CatalogType.Artist,
            Guid.NewGuid(),
            longName,
            PhoneticSynonymGenerator.GenerateSynonyms(longName, "it-IT"));

        Assert.NotNull(entry);
        Assert.NotNull(entry!.Name.Synonyms);
        Assert.All(entry.Name.Synonyms!, s => Assert.True(s.Length <= 140, $"synonym over the 140-char slot limit: '{s}'"));
        Assert.Contains("2", entry.Name.Synonyms!, StringComparer.Ordinal);
    }
}
