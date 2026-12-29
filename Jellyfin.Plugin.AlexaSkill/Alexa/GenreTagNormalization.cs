using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AlexaSkill.Alexa;

/// <summary>
/// The JF-1033 spoken-genre normalization: the one definition of the matching form
/// a library genre tag takes when a spoken phrase is resolved against the genre
/// vocabulary (the JF-1029 measured arm, shipped by the maintainer's 2026-12-29
/// decision). The live MusicGenres vocabulary is dirty: compound strings
/// ("Alternative Rock;Grunge;Rock"), case and hyphen variants ("Hip Hop" and
/// "Hip-Hop"), leading-space artifacts (" Rock"), numeric fragments ("6 Grunge"),
/// and non-genre metadata (record labels, buckets), so the exact Genres query only
/// played 38 of the 59 measured spoken phrases. Splitting compounds on ';',
/// normalizing both sides, and matching through the ranking entry reaches the
/// measured 52 (three below the 55 ceiling; the residue is translation and synonym
/// gaps plus no-tag asks, out of scope by decision).
/// <para>
/// The junk rule is load-bearing, not cosmetic: without the under-two-characters
/// rule the single-letter tag "A" alone drops the normalized arm to 12 of 59 (it
/// is contained in almost every phrase and wins every containment score), and the
/// numeric-prefix artifacts ("17 Rock", "24 Soundtrack") sit at containment 90
/// against the real tags they duplicate. The full rule and its measurements live in
/// scripts/measurements/genre_fixture_2026-12-29.yaml (header) and
/// claudedocs/measurement_genre-tag-matching_2026-12-29.md; the pinned harness
/// (GenreTagMatchingMeasurementTests) carries the same rule on the measurement
/// side and must keep passing unchanged.
/// </para>
/// <para>
/// This is a DIFFERENT contract from <see cref="Util.GenreListNormalizer"/> (speech
/// hygiene over an item's genre list, casing preserved); here the output is a
/// matching key, and the map back to the RAW tag is kept because the server-side
/// Genres filter is exact CleanValue equality (source-verified at Jellyfin
/// v10.11.8 and on the 12.x line's BaseItemRepository.TranslateQuery:
/// RemoveDiacritics plus lowercase, no trim, ANY-of across the query's tags), so
/// only the library's own spelling replays.
/// </para>
/// </summary>
public static class GenreTagNormalization
{
    /// <summary>
    /// Non-genre metadata carried in the live MusicGenres vocabulary (JF-1029):
    /// record labels (Geffen Records, Heavenly Records, Columbia), a band name
    /// (The National), and non-musical buckets or placeholders. None of them is a
    /// genre a spoken phrase can name, so they never enter the match universe.
    /// Kept lowercase for the ordinal lookup in <see cref="IsJunkTag"/>. SCOPE
    /// CAVEAT (review finding F2): this is the MEASURED household's list, fixed
    /// verbatim by the maintainer's decision; a library whose real tags collide
    /// with an entry (a genuine 'BGM' genre) only loses FUZZY-variant resolution
    /// for it, the exact query still reaches the tag.
    /// </summary>
    private static readonly FrozenSet<string> NonGenreMetadataTags = new[]
    {
        "<unknown>",
        "sconosciuto",
        "genre",
        "misc",
        "other",
        "data",
        "bgm",
        "bass players",
        "podcast",
        "sound clip",
        "geffen records",
        "heavenly records",
        "columbia",
        "the national"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Normalizes a genre tag component or spoken phrase to its matching form:
    /// trim, lowercase invariant, hyphens to spaces, "&amp;" to " and ", collapse
    /// whitespace runs. Applied to BOTH sides of the comparison (the JF-1029 arm-2
    /// normalization, verbatim; FuzzyMatcher's own Normalize is idempotent on the
    /// result).
    /// </summary>
    /// <param name="raw">The raw tag component or spoken phrase.</param>
    /// <returns>The normalized matching form (never null; may be empty).</returns>
    public static string NormalizeGenre(string raw)
    {
        string s = raw.Trim().ToLowerInvariant().Replace("&", " and ").Replace('-', ' ');
        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// The junk rule (JF-1029, load-bearing): a tag component is junk when it is
    /// under two characters after trim, contains no letter or digit (placeholder
    /// punctuation like "---"), starts with a pure-digit token ("254" and the
    /// numeric-prefix artifacts "6 Grunge", "17 Rock", "21 Ska", "24 Soundtrack",
    /// which duplicate real genres), or names non-genre metadata from the explicit
    /// list. Applied per whole tag AND per split component.
    /// </summary>
    /// <param name="tag">The whole tag or split component.</param>
    /// <returns>True when the tag is junk and must not enter the match universe.</returns>
    public static bool IsJunkTag(string tag)
    {
        string t = tag.Trim();
        if (t.Length < 2)
        {
            return true;
        }

        if (!t.Any(char.IsLetterOrDigit))
        {
            return true;
        }

        string firstToken = t.Split(' ')[0];
        if (firstToken.Length > 0 && firstToken.All(char.IsDigit))
        {
            return true;
        }

        return NonGenreMetadataTags.Contains(t.ToLowerInvariant());
    }

    /// <summary>
    /// Builds the resolution table from a library's raw genre-tag names: the match
    /// universe (every non-junk normalized component, deduplicated, ORDINAL order)
    /// and the winner-to-query-tags map (each normalized component back to every
    /// raw tag carrying it, deduplicated, candidate order). A simple tag is the
    /// degenerate single-component case and maps to itself; a compound
    /// ("Disco;Electro") contributes each component and maps both back to the
    /// whole compound string, the only spelling the exact Genres filter can replay
    /// (the server matches ANY of the query's tags, source-verified v10.11.8, so
    /// one query covers every tag that names the genre). The universe is sorted
    /// ordinally so the ranking entry's equal-score tie-break is deterministic
    /// across index refreshes (the loader's GetItemList row order is unordered;
    /// without the sort, two containing tags tied at 90 would be picked by
    /// database order and could flip after a refresh, review finding F3; the
    /// exact-normalized winner is unique either way, the universe being
    /// deduplicated, so the sort flips no measured outcome).
    /// </summary>
    /// <param name="rawTagNames">The raw genre-tag names (null and empty entries skipped).</param>
    /// <returns>The frozen resolution table.</returns>
    public static GenreTagResolutionTable BuildResolutionTable(IEnumerable<string> rawTagNames)
    {
        var universe = new List<string>();
        var queryTags = new Dictionary<string, List<string>>();
        var seenValues = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawTag in rawTagNames)
        {
            if (string.IsNullOrEmpty(rawTag) || IsJunkTag(rawTag))
            {
                continue;
            }

            foreach (string part in rawTag.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IsJunkTag(part))
                {
                    continue;
                }

                string normalized = NormalizeGenre(part);
                if (normalized.Length == 0)
                {
                    continue;
                }

                if (seenValues.Add(normalized))
                {
                    universe.Add(normalized);
                }

                if (!queryTags.TryGetValue(normalized, out List<string>? tags))
                {
                    tags = new List<string>();
                    queryTags[normalized] = tags;
                }

                // A tag carrying the same normalized component twice ("Rock; Rock")
                // is added once; distinct tags accumulate in candidate order.
                if (!tags.Contains(rawTag))
                {
                    tags.Add(rawTag);
                }
            }
        }

        universe.Sort(StringComparer.Ordinal);
        return new GenreTagResolutionTable(universe, queryTags);
    }
}

/// <summary>
/// The frozen state <see cref="GenreTagNormalization.BuildResolutionTable"/> emits
/// and <see cref="GenreVocabularyIndexSnapshot"/> carries (JF-1033): the match
/// universe the ranking entry scans and the map from a winning normalized value to
/// the raw library tags the caller queries with. Frozen at construction like the
/// snapshot itself (JF-448: the builder's locals are defensively copied, so no
/// later mutation of the loader's collections can leak into a published table).
/// </summary>
public sealed record GenreTagResolutionTable
{
    /// <summary>The match universe: non-junk normalized components, deduplicated, ordinal order.</summary>
    public IReadOnlyList<string> Universe { get; }

    /// <summary>Winning normalized value to the raw library tags carrying it (candidate order, deduplicated).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> QueryTagsByNormalizedTag { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="GenreTagResolutionTable"/> class,
    /// freezing the builder's locals.
    /// </summary>
    /// <param name="universe">The match universe, as built.</param>
    /// <param name="queryTagsByNormalizedTag">The winner-to-raw-tags map, as built.</param>
    internal GenreTagResolutionTable(IEnumerable<string> universe, IReadOnlyDictionary<string, List<string>> queryTagsByNormalizedTag)
    {
        Universe = universe.ToArray();
        QueryTagsByNormalizedTag = queryTagsByNormalizedTag.ToFrozenDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)kvp.Value.ToArray());
    }
}
