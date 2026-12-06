using System;
using System.Collections.Generic;
using System.Linq;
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
    // JF-1005: the six-token 292-999 shape the window fix exists for.
    [InlineData(299, "fr", "deux cent quatre-vingt-dix-neuf")]
    [InlineData(2, "en", "two")]
    [InlineData(83, "en", "eighty-three")]
    [InlineData(182, "en", "one hundred eighty-two")]
    [InlineData(2, "it", "due")]
    [InlineData(21, "it", "ventuno")]
    [InlineData(83, "it", "ottantatré")]
    [InlineData(88, "it", "ottantotto")]
    [InlineData(182, "it", "centottantadue")]
    // JF-1005: the split-hundreds round-trip anchors (compound form).
    [InlineData(120, "it", "centoventi")]
    [InlineData(278, "it", "duecentosettantotto")]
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
    // JF-1005 (the MaxWindow fix): the six-token French 292-999 shapes fold past
    // the old hand-pinned window of 5 and rode through as junk text tokens.
    [InlineData("deux cent quatre vingt dix neuf", "299")]
    [InlineData("blink deux cent quatre vingt dix neuf", "blink 299")]
    // English words.
    [InlineData("u two", "u 2")]
    [InlineData("m eighty three", "m 83")]
    [InlineData("sum forty-one", "sum 41")]
    // Italian words.
    [InlineData("u due", "u 2")]
    [InlineData("m ottantatré", "m 83")]
    [InlineData("m ottanta tre", "m 83")]
    // JF-1005: the Italian split-hundred forms (both ASR shapes: the compound
    // hundreds word split from the rest, and the hundred digit split from it;
    // "cento venti" is the 100-199 shape where both forms coincide).
    [InlineData("duecento settantotto", "278")]
    [InlineData("due cento venti", "220")]
    [InlineData("m duecento venti", "m 220")]
    [InlineData("cento venti", "120")]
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
        // JF-1005: the six-token French shape yields the same digit + compact
        // pair every shorter number word always did.
        Assert.Equal(new[] { "m 299", "m299" }, SpokenNumbers.QueryVariants("m deux cent quatre vingt dix neuf", "fr-FR"));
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
    public void QueryVariants_NoNumberWordsOrDigits_NoSeparatorOnlyVariants()
    {
        // Review finding 1: ToDigits' screen-miss early return still normalizes
        // separators (hyphens and double spaces to single spaces), so "ac-dc" used
        // to yield the separator-only variant "ac dc" and pay the full warm-pool
        // probe for it (plus a false "(spoken number words)" database retry on a
        // cold index) - a variant carrying nothing the original query did not. A
        // query with neither a number word nor a digit run yields ZERO variants.
        Assert.Empty(SpokenNumbers.QueryVariants("ac-dc", "fr-FR"));
        Assert.Empty(SpokenNumbers.QueryVariants("ac-dc", "en-US"));
        Assert.Empty(SpokenNumbers.QueryVariants("ac-dc", "it-IT"));
        Assert.Empty(SpokenNumbers.QueryVariants("pink  floyd", "fr-FR"));
        Assert.Empty(SpokenNumbers.QueryVariants("soul-coughing", "it-IT"));

        // The number-word query still yields its variants (the positive pin).
        Assert.Equal(new[] { "u 2", "u2" }, SpokenNumbers.QueryVariants("u due", "it-IT"));
    }

    [Fact]
    public void DigitSynonyms_SplitsSpellsAndBaresDigits()
    {
        // The bare digit first-class: the trainer DELIVERS "2" for a spoken "due"
        // (lab run 20261204-180459-u2-numberword-cov-a1), so ER needs the digit
        // itself on the value, not only inside the split and spelled forms.
        // JF-1006: the ENGLISH word family rides every supported locale,
        // appended after the locale's own family and ahead of the bare digit
        // (RVH 2026-12-06: "u two" on an it-IT Echo matched nothing).
        Assert.Equal(new[] { "U 2", "U deux", "U two", "2" }, SpokenNumbers.DigitSynonyms("U2", "fr-FR"));
        Assert.Equal(new[] { "M 83", "M quatre-vingt-trois", "M eighty-three", "83" }, SpokenNumbers.DigitSynonyms("M83", "fr-FR"));
        Assert.Equal(new[] { "Blink 182", "Blink one hundred eighty-two", "Blink one eighty two", "182" }, SpokenNumbers.DigitSynonyms("Blink-182", "en-US"));
        Assert.Equal(new[] { "Blink 182", "Blink centottantadue", "Blink one hundred eighty-two", "Blink one eighty two", "182" }, SpokenNumbers.DigitSynonyms("Blink-182", "it-IT"));
        Assert.Equal(new[] { "Maroon five", "5" }, SpokenNumbers.DigitSynonyms("Maroon 5", "en-US"));
        Assert.Equal(new[] { "U 2", "U due", "U two", "2" }, SpokenNumbers.DigitSynonyms("U2", "it-IT"));
        Assert.Empty(SpokenNumbers.DigitSynonyms("Pink Floyd", "fr-FR"));
        // A name that IS the digit adds no self-synonym: the value itself is what
        // ER receives. "25" still gains its spelled form; "1989" (> MaxNumber,
        // spelled is a no-op) gains nothing at all.
        Assert.Equal(new[] { "twenty-five" }, SpokenNumbers.DigitSynonyms("25", "en-US"));
        Assert.Empty(SpokenNumbers.DigitSynonyms("1989", "en-US"));
    }

    [Fact]
    public void DigitSynonyms_EnglishFamilyTrailsTheLocalOne_TheOrderPin()
    {
        // JF-1006 ORDER pin, the load-bearing one: the dynamic-entity budget
        // (DynamicEntityBuilder.TryAddSlotValue) keeps the first-added synonyms
        // and drops the last-appended first, so under budget pressure the
        // ENGLISH forms must fall off before the local family ever does; the
        // English family is appended AFTER the locale's own words, never ahead
        // of "U due". The bare digit rides LAST (the pinned JF-1006 payload
        // shape), which under this budget makes it the FIRST casualty of a
        // squeeze; the catalog, not the dynamic list, is the authoritative
        // digit surface (the pre-existing DigitSynonyms contract).
        List<string> it = SpokenNumbers.DigitSynonyms("U2", "it-IT").ToList();
        Assert.Equal("U 2", it[0]);
        Assert.True(it.IndexOf("U due") < it.IndexOf("U two"), "the local word family must precede the English one");

        List<string> fr = SpokenNumbers.DigitSynonyms("U2", "fr-FR").ToList();
        Assert.True(fr.IndexOf("U deux") < fr.IndexOf("U two"), "the local word family must precede the English one");
        Assert.Equal("2", fr[^1]);

        // The en locales keep exactly one English family (their own): the local
        // and English walks coincide and the distinct-filter collapses them.
        Assert.Equal(new[] { "U 2", "U two", "2" }, SpokenNumbers.DigitSynonyms("U2", "en-US"));
    }

    [Fact]
    public void DigitSynonyms_EnglishThreeDigit_CarriesTheColloquialPairReading()
    {
        // JF-1006: SpellEnglish(182) = "one hundred eighty-two" is a form nobody
        // says; the pair reading ("one eighty two", hundreds word + spelled tail,
        // "hundred" dropped) is the said form and rides WITH the full one, in
        // every supported locale (the English family). 311 pairs into the teens
        // shape; a round hundred has no pair shape ("three hundred" IS the said
        // form, and the colloquial walk degenerates to the full one). "Room 311"
        // already carries its space, so the split form IS the name and adds
        // nothing (the "Maroon 5" rule).
        Assert.Equal(new[] { "Room three hundred eleven", "Room three eleven", "311" }, SpokenNumbers.DigitSynonyms("Room 311", "en-US"));
        Assert.Contains("Blink one eighty two", (IReadOnlyList<string>)SpokenNumbers.DigitSynonyms("Blink-182", "it-IT"));
        Assert.Equal(
            new[] { "Sum three hundred", "300" },
            SpokenNumbers.DigitSynonyms("Sum 300", "en-US"));
        // A single-digit tail has no pair shape (101 is said "one oh one", a
        // shape with no observation): the colloquial walk falls back to the
        // full form.
        Assert.Equal(new[] { "Room one hundred one", "101" }, SpokenNumbers.DigitSynonyms("Room 101", "en-US"));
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
    public void GenerateSynonyms_ArtistOptIn_AppendsDigitFormsAfterThePhoneticOnes()
    {
        // fr carries the French phonetic family capped at PerNameVariantCap; the
        // digit forms append AFTER it, outside the cap (the PartialNameSynonyms
        // rule: rare shapes must never crowd the phonetic family out): the trailing
        // positions pin both membership and ordering. JF-1006: the English word
        // family rides after the French one ("M eighty-three"; 83 is 2-digit, so
        // no colloquial pair reading) and the bare digit stays last. The artist
        // opt-in carries them (review finding 2); the plain two-argument form
        // must not.
        List<string> fr = PhoneticSynonymGenerator.GenerateSynonyms("M83", "fr-FR", includeDigitSynonyms: true);
        Assert.Equal("M 83", fr[^4]);
        Assert.Equal("M quatre-vingt-trois", fr[^3]);
        Assert.Equal("M eighty-three", fr[^2]);
        Assert.Equal("83", fr[^1]);
        Assert.DoesNotContain("83", PhoneticSynonymGenerator.GenerateSynonyms("M83", "fr-FR"), StringComparer.Ordinal);
    }

    [Fact]
    public void GenerateSynonyms_DigitFormsOnCapFreeLocales_AndScope()
    {
        // en-US has no phonetic generator: the digit forms ARE the whole family.
        Assert.Equal(new[] { "U 2", "U two", "2" }, PhoneticSynonymGenerator.GenerateSynonyms("U2", "en-US", includeDigitSynonyms: true));
        // Out-of-scope locales keep their pre-port behavior exactly (here: no
        // family at all before the port, none after) even WITH the artist opt-in:
        // the fr/en/it scope gate stands ahead of the opt-in.
        Assert.Empty(PhoneticSynonymGenerator.GenerateSynonyms("U2", "de-DE"));
        Assert.Empty(PhoneticSynonymGenerator.GenerateSynonyms("U2", "de-DE", includeDigitSynonyms: true));
    }

    [Fact]
    public void GenerateSynonyms_DigitForms_ArtistSurfacesOnly()
    {
        // Review finding 2: the JF-923.4 approved scope is ARTIST number-word
        // recognition. The two-argument generator is what every NON-artist
        // consumer rides (the song leg through SongTitlePreparation, the
        // album/series/audiobook/movie catalog legs, the non-artist dynamic
        // arms), and none of them may widen into digit synonyms silently: a
        // spoken bare number word resolving to an arbitrary digit-bearing title
        // is an ungated confidently-wrong play.
        Assert.Empty(PhoneticSynonymGenerator.GenerateSynonyms("U2", "en-US"));
        Assert.DoesNotContain("182", PhoneticSynonymGenerator.GenerateSynonyms("Blink-182", "it-IT"), StringComparer.Ordinal);
        Assert.DoesNotContain(
            "2",
            SongTitlePreparation.SongSynonyms("U2", "it-IT", phoneticSynonymsEnabled: true),
            StringComparer.Ordinal);
        Assert.Equal(new[] { "U 2", "U due", "U two", "2" }, PhoneticSynonymGenerator.GenerateSynonyms("U2", "it-IT", includeDigitSynonyms: true));
    }

    [Fact]
    public void CatalogValueFactory_DigitSynonymsTruncateAndCarryTheBareDigit()
    {
        // AC #1: the digit synonyms ride the ONE catalog construction path, so the
        // 140-char slot truncation applies to every form. The truncation leg uses a
        // long name whose phonetic family is over the limit; since the JF-1006 mint
        // restriction that name is NOT identity-shaped (131 characters), so its bare
        // digit no longer rides and the carry leg moved to a second, identity-shaped
        // entry ("Sum 41", a whole digit token of a short band name): the bare digit
        // (what the trainer DELIVERS for a spoken number word) survives on THAT
        // entry. The artist leg's generator (the opt-in form) is what feeds both.
        string longName = new string('x', 130) + "2";
        CatalogValue? entry = CatalogValueFactory.Create(
            CatalogType.Artist,
            Guid.NewGuid(),
            longName,
            PhoneticSynonymGenerator.GenerateSynonyms(longName, "it-IT", includeDigitSynonyms: true));

        Assert.NotNull(entry);
        Assert.NotNull(entry!.Name.Synonyms);
        Assert.All(entry.Name.Synonyms!, s => Assert.True(s.Length <= 140, $"synonym over the 140-char slot limit: '{s}'"));
        Assert.DoesNotContain("2", entry.Name.Synonyms!, StringComparer.Ordinal);

        CatalogValue? bandEntry = CatalogValueFactory.Create(
            CatalogType.Artist,
            Guid.NewGuid(),
            "Sum 41",
            PhoneticSynonymGenerator.GenerateSynonyms("Sum 41", "it-IT", includeDigitSynonyms: true));

        Assert.NotNull(bandEntry);
        Assert.Contains("41", bandEntry!.Name.Synonyms!, StringComparer.Ordinal);
    }
}
