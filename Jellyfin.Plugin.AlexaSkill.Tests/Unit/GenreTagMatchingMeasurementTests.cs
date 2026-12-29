using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.AlexaSkill.Alexa;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Unit;

/// <summary>
/// JF-1029 measurement harness (measurement only, no shipping code): scores
/// three genre-matching arms against the committed live-library snapshot
/// (scripts/measurements/genre_snapshot_2026-12-29.json) using the spoken-phrase
/// fixture (genre_fixture_2026-12-29.yaml). Everything runs offline from the
/// snapshot; no network access. Production context being measured: the
/// PlayByGenre handler passes the genre slot to Jellyfin's Genres filter as an
/// exact tag string, so a spoken phrase only plays when it equals a library
/// MusicGenres tag verbatim. The arms:
/// Arm 1 (today): case-insensitive exact equality of the spoken phrase against
/// the raw tag list (untrimmed; whether Jellyfin itself trims the query is
/// unverified, so trimming is left to arm 2).
/// Arm 2 (the simple competitor): split compound tags on ';', normalize
/// (trim, lowercase, hyphens to spaces, '&amp;' to 'and', collapse whitespace),
/// drop junk tags, then FuzzyMatcher.FindBestMatchWithScore (the canonical
/// FindBestMatch path, same defaults production uses; threshold 60 =
/// FuzzyMatcher.DefaultThreshold). The same class's ranking entry
/// (FuzzyMatcher.RankMatches) is printed as a diagnostic arm because the
/// containment early exit measurably changes outcomes. RankMatches is not a
/// pure no-early-exit twin: it also drops the maxLenDiff length band and the
/// JF-598 containment tie-break, and it returns early only on an exact 100.
/// On this snapshot the band difference changes no rank-mode outcome
/// (verified: zero phrases flip when the band is applied to the ranking scan).
/// Arm 3 (ceiling): whether ANY expected tag for the phrase exists in the
/// normalized universe at all; the upper bound on any matcher.
/// The junk rule and fixture policy are documented in the fixture header and
/// the measurement report (claudedocs/measurement_genre-tag-matching_2026-12-29.md).
/// Totals are PINNED so the measured numbers are recorded in the test output;
/// changing the snapshot, fixture, or matcher semantics requires changing the
/// pins deliberately.
/// </summary>
public sealed class GenreTagMatchingMeasurementTests
{
    private readonly ITestOutputHelper _output;

    public GenreTagMatchingMeasurementTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private const string SnapshotFileName = "genre_snapshot_2026-12-29.json";
    private const string FixtureFileName = "genre_fixture_2026-12-29.yaml";
    private const int SnapshotTagCount = 324;
    private const int FixturePhraseCount = 59;
    private const int PinnedUniverseSize = 232;
    private const int PinnedArm1Hits = 38;
    private const int PinnedArm2Hits = 31;
    private const int PinnedArm2RankTopHits = 52;
    private const int PinnedCeilingHits = 55;
    private const int PinnedTranslationGap = 2;
    private const int PinnedSynonymGap = 1;
    private const int PinnedRankedSteal = 21;
    private const int PinnedNoTagExists = 4;

    // GetFullPath is load-bearing (ArtistQueryShapeGuardTests precedent): a path
    // that still carries ".." segments misbehaves in enumeration on .NET Linux.
    private static readonly string MeasurementsDir = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "scripts", "measurements"));

    // The two locales the maintainer device-tests; the fixture mixes them.
    private static readonly string[] DeviceTestLocales = { "en-US", "it-IT" };

    // Non-genre metadata carried in the live MusicGenres vocabulary: labels,
    // placeholders, and non-musical buckets. None of them is a genre a spoken
    // phrase can name. Dropped by the junk rule (arm 2 only).
    private static readonly HashSet<string> NonGenreMetadataTags = new(StringComparer.Ordinal)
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
        "the national",
    };

    private sealed record FixturePhrase(string Id, string Locale, string Phrase, string Gap, IReadOnlyList<string> ExpectedTags);

    [Fact]
    public void SnapshotAndFixtureIntegrity()
    {
        List<string> tags = LoadSnapshot();
        Assert.Equal(SnapshotTagCount, tags.Count);
        Assert.Equal(tags.Count, tags.Distinct(StringComparer.Ordinal).Count());

        List<FixturePhrase> phrases = ParseFixture();
        Assert.Equal(FixturePhraseCount, phrases.Count);
        Assert.All(phrases, p => Assert.False(string.IsNullOrWhiteSpace(p.Id)));
        Assert.Equal(phrases.Count, phrases.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(phrases, p => Assert.Contains(p.Locale, DeviceTestLocales));
        Assert.All(phrases, p => Assert.Contains(p.Gap, new[] { "none", "translation", "synonym" }));

        // Every annotated expectation is reachable in the normalized universe and
        // every empty expectation is genuinely absent: the fixture's ceiling flags
        // are consistent by construction.
        HashSet<string> universe = BuildUniverse(tags).ToHashSet(StringComparer.Ordinal);
        Assert.All(phrases, p => Assert.Equal(
            p.ExpectedTags.Count > 0,
            p.ExpectedTags.Any(t => universe.Contains(NormalizeGenre(t)))));
    }

    [Fact]
    public void ThreeArmMeasurementMatchesPinnedTotals()
    {
        List<string> rawTags = LoadSnapshot();
        List<string> universe = BuildUniverse(rawTags);
        HashSet<string> universeSet = universe.ToHashSet(StringComparer.Ordinal);
        List<FixturePhrase> phrases = ParseFixture();

        Assert.Equal(PinnedUniverseSize, universe.Count);

        var rows = new List<(FixturePhrase Phrase, bool Ceiling, bool Arm1, bool Arm2, bool Arm2Rank, string Winner, int Score, string RankTop, string Class)>();
        foreach (FixturePhrase p in phrases)
        {
            HashSet<string> expectedNorm = p.ExpectedTags.Select(NormalizeGenre).ToHashSet(StringComparer.Ordinal);
            bool ceiling = p.ExpectedTags.Count > 0 && expectedNorm.Overlaps(universeSet);

            bool arm1 = rawTags.Any(t => string.Equals(t, p.Phrase, StringComparison.OrdinalIgnoreCase));

            string query = NormalizeGenre(p.Phrase);
            var best = FuzzyMatcher.FindBestMatchWithScore(query, universe, c => c);
            string winner = best?.Item ?? string.Empty;
            int score = best?.Score ?? 0;
            bool arm2 = score >= FuzzyMatcher.DefaultThreshold && expectedNorm.Contains(winner);

            List<string> ranked = FuzzyMatcher.RankMatches(query, universe, c => c, FuzzyMatcher.DefaultThreshold);
            string rankTop = ranked.FirstOrDefault() ?? string.Empty;
            bool arm2Rank = expectedNorm.Contains(rankTop);

            string klass;
            if (arm2)
            {
                klass = "hit";
            }
            else if (!ceiling)
            {
                klass = "no_tag_exists";
            }
            else if (arm2Rank)
            {
                // The expected tag IS the top-ranked candidate once the containment
                // early exit is removed: the miss is a ranking artifact, not a
                // vocabulary gap.
                klass = "ranked_steal";
            }
            else
            {
                klass = p.Gap switch
                {
                    "translation" => "translation_gap",
                    "synonym" => "synonym_gap",
                    _ => "unclassified",
                };
            }

            rows.Add((p, ceiling, arm1, arm2, arm2Rank, winner, score, rankTop, klass));
        }

        _output.WriteLine($"universe: {universe.Count} normalized candidates from {rawTags.Count} raw tags");
        _output.WriteLine($"{"id",-7}{"phrase",-19}{"ceil",5}{"a1",4}{"a2",4}{"a2r",5}  {"winner@score",-26}{"rankTop",-18}class");
        foreach (var r in rows)
        {
            _output.WriteLine(
                $"{r.Phrase.Id,-7}{r.Phrase.Phrase,-19}{(r.Ceiling ? "Y" : "n"),5}{(r.Arm1 ? 1 : 0),4}{(r.Arm2 ? 1 : 0),4}{(r.Arm2Rank ? 1 : 0),5}  {r.Winner}@{r.Score,-20}{r.RankTop,-18}{r.Class}");
        }

        int arm1Hits = rows.Count(r => r.Arm1);
        int arm2Hits = rows.Count(r => r.Arm2);
        int arm2RankHits = rows.Count(r => r.Arm2Rank);
        int ceilingHits = rows.Count(r => r.Ceiling);
        var classCounts = rows.GroupBy(r => r.Class).ToDictionary(g => g.Key, g => g.Count());

        _output.WriteLine(string.Empty);
        _output.WriteLine($"arm1 (exact, today):              {arm1Hits}/{rows.Count}");
        _output.WriteLine($"arm2 (normalize + FindBestMatch):  {arm2Hits}/{rows.Count}");
        _output.WriteLine($"arm2 rank-mode diagnostic:         {arm2RankHits}/{rows.Count}");
        _output.WriteLine($"arm3 ceiling (tag exists):         {ceilingHits}/{rows.Count}");
        foreach (KeyValuePair<string, int> kv in classCounts.OrderBy(kv => kv.Key))
        {
            _output.WriteLine($"class {kv.Key,-17} = {kv.Value}");
        }

        foreach (var r in rows.Where(r => r.Class == "no_tag_exists" && r.Score >= FuzzyMatcher.DefaultThreshold))
        {
            _output.WriteLine($"false positive: '{r.Phrase.Phrase}' (no correct tag exists) would play '{r.Winner}' at {r.Score}");
        }

        // Pinned totals (JF-1029 measured 2026-12-29 against the committed snapshot).
        Assert.Equal(PinnedArm1Hits, arm1Hits);
        Assert.Equal(PinnedArm2Hits, arm2Hits);
        Assert.Equal(PinnedArm2RankTopHits, arm2RankHits);
        Assert.Equal(PinnedCeilingHits, ceilingHits);
        Assert.Equal(PinnedTranslationGap, classCounts.GetValueOrDefault("translation_gap"));
        Assert.Equal(PinnedSynonymGap, classCounts.GetValueOrDefault("synonym_gap"));
        Assert.Equal(PinnedRankedSteal, classCounts.GetValueOrDefault("ranked_steal"));
        Assert.Equal(PinnedNoTagExists, classCounts.GetValueOrDefault("no_tag_exists"));
        Assert.Equal(0, classCounts.GetValueOrDefault("unclassified"));

        // Structural sanity: no arm can exceed the ceiling, and every arm-2 hit
        // below the ceiling is counted in exactly one class.
        Assert.All(rows, r => Assert.True(!r.Arm2 || r.Ceiling));
        Assert.All(rows, r => Assert.True(!r.Arm2Rank || r.Ceiling));
        Assert.Equal(rows.Count, classCounts.Values.Sum());
    }

    private static List<string> LoadSnapshot()
    {
        string path = Path.Combine(MeasurementsDir, SnapshotFileName);
        Assert.True(File.Exists(path), $"snapshot not found at {path}");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("tags")
            .EnumerateArray()
            .Select(e => e.GetString() ?? throw new InvalidDataException("null tag in snapshot"))
            .ToList();
    }

    /// <summary>
    /// Parses the fixture's restricted YAML shape (documented in the fixture
    /// header): a single 'phrases:' list whose entries are '  - key: value'
    /// starts followed by '    key: value' lines; values are unquoted scalars
    /// or an inline '[a, b]' list. Anything else fails loudly so fixture edits
    /// cannot silently drop rows.
    /// </summary>
    private static List<FixturePhrase> ParseFixture()
    {
        string path = Path.Combine(MeasurementsDir, FixtureFileName);
        Assert.True(File.Exists(path), $"fixture not found at {path}");

        var phrases = new List<FixturePhrase>();
        string? id = null, locale = null, phrase = null, gap = "none";
        List<string>? expected = null;
        var seenKeys = new HashSet<string>();

        void Flush()
        {
            if (id == null)
            {
                // Stray key/value lines before the first entry (or after a
                // malformed one) must not be swallowed: an inert field absorbed
                // this way would pass every pinned total while documenting a
                // wrong annotation.
                if (locale != null || phrase != null || gap != "none" || expected != null)
                {
                    throw new InvalidDataException("fixture has key/value lines outside an entry (before the first '  - ' start)");
                }

                return;
            }

            phrases.Add(new FixturePhrase(
                id, locale ?? throw new InvalidDataException($"phrase {id}: locale missing"),
                phrase ?? throw new InvalidDataException($"phrase {id}: phrase missing"),
                gap, expected ?? throw new InvalidDataException($"phrase {id}: expected_tags missing")));
            id = null;
            locale = null;
            phrase = null;
            gap = "none";
            expected = null;
            seenKeys.Clear();
        }

        foreach (string rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.TrimEnd();
            if (line.Length == 0 || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            if (line == "phrases:")
            {
                continue;
            }

            string body;
            if (line.StartsWith("  - ", StringComparison.Ordinal))
            {
                Flush();
                body = line.Substring(4);
            }
            else if (line.StartsWith("    ", StringComparison.Ordinal))
            {
                body = line.Substring(4);
            }
            else
            {
                throw new InvalidDataException($"fixture line not understood: '{rawLine}'");
            }

            int colon = body.IndexOf(':');
            if (colon < 0)
            {
                throw new InvalidDataException($"fixture line has no key/value pair: '{rawLine}'");
            }

            string key = body[..colon].Trim();
            string value = body[(colon + 1)..].Trim();
            if (!seenKeys.Add(key))
            {
                throw new InvalidDataException($"duplicate fixture key '{key}' in phrase {id ?? "(no id yet)"}");
            }

            switch (key)
            {
                case "id":
                    id = value;
                    break;
                case "locale":
                    locale = value;
                    break;
                case "phrase":
                    phrase = value;
                    break;
                case "gap":
                    gap = value;
                    break;
                case "expected_tags":
                    if (value == "[]")
                    {
                        expected = new List<string>();
                    }
                    else if (value.StartsWith('[') && value.EndsWith(']'))
                    {
                        expected = value[1..^1].Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                    }
                    else
                    {
                        throw new InvalidDataException($"expected_tags is not an inline list: '{value}'");
                    }

                    break;
                default:
                    throw new InvalidDataException($"unknown fixture key '{key}'");
            }
        }

        Flush();
        return phrases;
    }

    /// <summary>
    /// Arm 2 normalization, applied to BOTH the spoken phrase and every tag:
    /// trim, lowercase (invariant), hyphens to spaces, '&amp;' to ' and ', collapse
    /// whitespace runs. FuzzyMatcher's own Normalize (trim + lowercase) is
    /// idempotent on the result.
    /// </summary>
    private static string NormalizeGenre(string raw)
    {
        string s = raw.Trim().ToLowerInvariant().Replace("&", " and ").Replace('-', ' ');
        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// The junk rule (arm 2): a tag is junk when it is under two characters
    /// (the snapshot's single-letter 'A' is contained in almost every phrase and
    /// would win every containment score), contains no letter or digit
    /// (placeholder punctuation like '---'), starts with a pure-digit token
    /// ('254', and the numeric-prefix artifacts '6 Grunge', '17 Rock', '21 Ska',
    /// '24 Soundtrack', which duplicate real genres), or names non-genre metadata
    /// (labels, placeholders, non-musical buckets; the explicit list above).
    /// Applied per compound tag AND per split component (a '17' component inside
    /// a compound is junk too).
    /// </summary>
    private static bool IsJunkTag(string tag)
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

    private static List<string> BuildUniverse(IReadOnlyList<string> rawTags)
    {
        var universe = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawTag in rawTags)
        {
            if (IsJunkTag(rawTag))
            {
                continue;
            }

            foreach (string part in rawTag.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IsJunkTag(part))
                {
                    continue;
                }

                string n = NormalizeGenre(part);
                if (n.Length > 0 && seen.Add(n))
                {
                    universe.Add(n);
                }
            }
        }

        return universe;
    }
}
