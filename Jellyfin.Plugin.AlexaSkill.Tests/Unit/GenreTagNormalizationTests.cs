using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-1033: the spoken-genre normalization rule the resolution tier runs on
/// (the JF-1029 measured arm, shipped verbatim): the matching form (lowercase,
/// hyphens and whitespace collapsed, '&amp;' to 'and'), the junk rule (its four
/// clauses are load-bearing measurements, not taste: without the
/// under-two-characters clause the single-letter tag 'A' alone drops the
/// normalized arm to 12/59), and the resolution table build (compound split,
/// dedup, the map back to the RAW tag strings the exact Genres filter replays).
/// The measured fixture arms stay pinned, unchanged, in
/// GenreTagMatchingMeasurementTests.
/// </summary>
public sealed class GenreTagNormalizationTests
{
    // --- NormalizeGenre: the matching form, applied to both comparison sides ---

    [Theory]
    [InlineData("Rock", "rock")]                       // lowercase invariant
    [InlineData("  Hip Hop  ", "hip hop")]             // trim
    [InlineData("Hip-Hop", "hip hop")]                 // hyphens to spaces
    [InlineData("Contemporary R&B", "contemporary r and b")] // '&' to ' and '
    [InlineData("Rock   Rock", "rock rock")]           // whitespace runs collapse
    [InlineData("rock", "rock")]                       // idempotent on its own output
    [InlineData("  ", "")]                             // blank collapses to empty
    public void NormalizeGenre_MatchesTheMeasuredArm(string raw, string expected)
    {
        Assert.Equal(expected, GenreTagNormalization.NormalizeGenre(raw));
    }

    // --- IsJunkTag: the four load-bearing clauses ---

    [Theory]
    [InlineData("A")]              // under two characters after trim (the 12/59 tag)
    [InlineData("B ")]             // trim happens before the length check
    [InlineData("---")]            // no letter or digit anywhere
    [InlineData("254")]            // pure-digit tag
    [InlineData("6 Grunge")]       // numeric-prefix artifact
    [InlineData("17 Rock")]
    [InlineData("21 Ska")]
    [InlineData("24 Soundtrack")]
    [InlineData("Geffen Records")] // non-genre metadata: record label
    [InlineData("The National")]   // non-genre metadata: band name (case-insensitive list)
    [InlineData("podcast")]        // non-genre metadata: bucket
    public void IsJunkTag_DropsTheMeasuredJunkClasses(string tag)
    {
        Assert.True(GenreTagNormalization.IsJunkTag(tag));
    }

    [Theory]
    [InlineData("Rock")]
    [InlineData("R&B")]        // the ampersand survives; only '&' normalization treats it
    [InlineData("254ers")]     // first token is not PURE digits
    [InlineData("21st Century Rock")] // same: '21st' is not all digits
    [InlineData("Aor")]        // two-plus characters passes the length clause
    public void IsJunkTag_KeepsRealGenreTags(string tag)
    {
        Assert.False(GenreTagNormalization.IsJunkTag(tag));
    }

    // --- BuildResolutionTable: the universe and the map back to raw tags ---

    [Fact]
    public void Build_SimpleTag_MapsItsNormalizationToItself()
    {
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(new[] { "Rock" });

        Assert.Equal(new[] { "rock" }, table.Universe);
        Assert.Equal(new[] { "Rock" }, table.QueryTagsByNormalizedTag["rock"]);
    }

    [Fact]
    public void Build_CompoundTag_ContributesEachComponent_AndMapsBackToTheWholeCompound()
    {
        // The compound string is the only spelling the exact Genres filter can
        // replay for its components (the device-check case: a compound-tag genre
        // spoken bare).
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(new[] { "Disco;Electro;Funk" });

        Assert.Equal(new[] { "disco", "electro", "funk" }, table.Universe);
        Assert.Equal(new[] { "Disco;Electro;Funk" }, table.QueryTagsByNormalizedTag["disco"]);
        Assert.Equal(new[] { "Disco;Electro;Funk" }, table.QueryTagsByNormalizedTag["funk"]);
    }

    [Fact]
    public void Build_LeadingSpaceTag_PreservesTheRawSpelling()
    {
        // ' Rock' is the live library's standalone Rock tag; the raw string is
        // what the server-side CleanValue equality needs (no trim, v10.11.8).
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(new[] { " Rock" });

        Assert.Equal(new[] { "rock" }, table.Universe);
        Assert.Equal(new[] { " Rock" }, table.QueryTagsByNormalizedTag["rock"]);
    }

    [Fact]
    public void Build_JunkTags_ContributeNothing()
    {
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(
            new[] { "A", "---", "254", "6 Grunge", "Geffen Records" });

        Assert.Empty(table.Universe);
        Assert.Empty(table.QueryTagsByNormalizedTag);
    }

    [Fact]
    public void Build_JunkComponentInsideACompound_IsDroppedToo()
    {
        // The live tag 'Acoustic Rock;Folk Rock;17;Singer-Songwriter': the '17'
        // component is junk under the same rule, per tag AND per component.
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(
            new[] { "Acoustic Rock;Folk Rock;17;Singer-Songwriter" });

        Assert.Equal(new[] { "acoustic rock", "folk rock", "singer songwriter" }, table.Universe);
    }

    [Fact]
    public void Build_CaseAndHyphenVariants_CollapseToOneUniverseEntry_MappingToBoth()
    {
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(new[] { "Hip Hop", "Hip-Hop" });

        Assert.Equal(new[] { "hip hop" }, table.Universe);
        Assert.Equal(new[] { "Hip Hop", "Hip-Hop" }, table.QueryTagsByNormalizedTag["hip hop"]);
    }

    [Fact]
    public void Build_EveryTagCarryingTheWinner_AccumulatesInCandidateOrder()
    {
        // The winner maps to EVERY raw tag carrying it: the standalone tag and
        // the compounds, one ANY-of query away (server OR semantics, v10.11.8).
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(new[] { "Pop", "Pop;Rock" });

        Assert.Equal(new[] { "pop", "rock" }, table.Universe);
        Assert.Equal(new[] { "Pop", "Pop;Rock" }, table.QueryTagsByNormalizedTag["pop"]);
        Assert.Equal(new[] { "Pop;Rock" }, table.QueryTagsByNormalizedTag["rock"]);
    }

    [Fact]
    public void Build_DuplicateComponentInsideOneTag_AddsTheTagOnce()
    {
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(new[] { "Rock; Rock" });

        Assert.Equal(new[] { "rock" }, table.Universe);
        Assert.Equal(new[] { "Rock; Rock" }, table.QueryTagsByNormalizedTag["rock"]);
    }

    [Fact]
    public void Build_NullAndEmptyTagNames_AreSkipped()
    {
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(
            new[] { null!, string.Empty, "Rock" });

        Assert.Equal(new[] { "rock" }, table.Universe);
    }

    // The universe is ORDINAL-sorted regardless of the loader's row order, so
    // the ranking entry's equal-score tie-break (first candidate wins) is
    // deterministic across index refreshes (review finding F3).
    [Fact]
    public void Build_UniverseIsOrdinallySorted_RegardlessOfInputOrder()
    {
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(new[] { "Pop", "Alt Rock", "Blues" });

        Assert.Equal(new[] { "alt rock", "blues", "pop" }, table.Universe);
    }

    [Fact]
    public void Build_EmptyInput_ProducesTheEmptyTable()
    {
        GenreTagResolutionTable table = GenreTagNormalization.BuildResolutionTable(Array.Empty<string>());

        Assert.Empty(table.Universe);
        Assert.Empty(table.QueryTagsByNormalizedTag);
    }
}
