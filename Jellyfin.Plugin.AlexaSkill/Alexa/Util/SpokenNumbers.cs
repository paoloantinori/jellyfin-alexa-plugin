using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Util;

/// <summary>
/// Numbers inside names, as Alexa hears and writes them (JF-923.4, ported from
/// Tergin87/jellyfin-alexa-plugin@5ea6d467). An artist written "U2" or "M83" is spoken
/// "u due" / "m ottantatré" (it), "u two" / "m eighty three" (en), "u deux" / "m
/// quatre-vingt-trois" (fr), and Alexa's transcription keeps the words, so neither the
/// catalog match nor the library search sees the digits. Two directions:
/// <see cref="DigitSynonyms"/> spells a name's digits out for the catalog and dynamic
/// entity synonyms, <see cref="QueryVariants"/> turns a spoken query's number words
/// back into digits for the search. Since JF-1006 the catalog side spells the digits
/// in the locale's own words AND in English (every supported locale: English
/// pronunciations leak into all of them), the English family appended after the local
/// one. Scope is fr/en/it (the fork's coverage): every
/// other locale keeps its pre-port behavior, and the catalogs carry the digit forms
/// because the production trainer DELIVERS the digit (lab run
/// 20261204-180459-u2-numberword-cov-a1: "suona brani di due" arrives with slot value
/// "2"), so the synonym list must contain the bare digit for ER to resolve it.
/// </summary>
/// <remarks>
/// Numbers 0 to 999 in French, English and Italian; matching is accent-, case- and
/// hyphen-insensitive ("quatre-vingt-trois", "quatre vingt trois" and "Quatre Vingt
/// Trois" all read 83).
/// </remarks>
public static class SpokenNumbers
{
    private const int MaxNumber = 999;

    private static readonly string[] FrUnits = { "zéro", "un", "deux", "trois", "quatre", "cinq", "six", "sept", "huit", "neuf", "dix", "onze", "douze", "treize", "quatorze", "quinze", "seize", "dix-sept", "dix-huit", "dix-neuf" };
    private static readonly string[] EnUnits = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen" };
    private static readonly string[] EnTens = { string.Empty, string.Empty, "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };
    private static readonly string[] ItUnits = { "zero", "uno", "due", "tre", "quattro", "cinque", "sei", "sette", "otto", "nove", "dieci", "undici", "dodici", "tredici", "quattordici", "quindici", "sedici", "diciassette", "diciotto", "diciannove" };
    private static readonly string[] ItTens = { string.Empty, string.Empty, "venti", "trenta", "quaranta", "cinquanta", "sessanta", "settanta", "ottanta", "novanta" };

    private static readonly Regex DigitRun = new("\\d+", RegexOptions.CultureInvariant);
    private static readonly Regex LetterDigitBoundary = new("(?<=\\p{L})(?=\\d)|(?<=\\d)(?=\\p{L})", RegexOptions.CultureInvariant);
    private static readonly Regex Separators = new("[\\s\\-]+", RegexOptions.CultureInvariant);
    private static readonly Regex NameTokens = new("[^\\p{L}\\p{N}]+", RegexOptions.CultureInvariant);

    // Alexa writes a spelled letter with a period ("m. ottanta tre", fork device log
    // for M83): the period is not part of any library name.
    private static readonly Regex SpelledLetterPeriod = new("\\b(\\p{L}{1,2})\\.(?=\\s|$)", RegexOptions.CultureInvariant);

    // Join a lone letter or word to an adjacent number ("u 2" -> "u2", "m 83" ->
    // "m83"), the way band names are written; "maroon 5" stays as both forms are tried.
    private static readonly Regex LetterDigitJoin = new("(?<=^|\\s)(\\p{L}{1,2})\\s+(\\d+)(?=\\s|$)|(?<=^|\\s)(\\d+)\\s+(\\p{L}{1,2})(?=\\s|$)", RegexOptions.CultureInvariant);

    // The union reverse (fr + en + it, first wins on a key collision) as the ONLY
    // cached mapping: ToDigits always reads the union, so one Lazy holds it. The
    // screen's initializer derives from the same lazy value, so the screen cannot
    // exist without the union - the ordering invariant is structural, not a hidden
    // side-effect write inside the builder.
    private static readonly Lazy<Dictionary<string, int>> ReverseUnion = new(BuildReverseUnion);

    // The ToDigits screen: every token that appears in any number word (so "pink"
    // and "floyd" reject a query before the windowed scan). Lazy alongside the
    // union (review finding 3): the old static initializer forced ReverseUnion.Value
    // at TYPE init, so touching ANY member (IsSupported or DigitSynonyms from an
    // out-of-scope de-DE catalog sync) built the full three-language dictionary;
    // now an out-of-scope touch pays nothing. The screen's factory derives from
    // ReverseUnion.Value, so the screen cannot exist without the union - the
    // union-before-screen ordering invariant stays structural, not a hidden
    // side-effect write.
    private static readonly Lazy<HashSet<string>> NumberWordScreenLazy = new(
        () => new HashSet<string>(
            ReverseUnion.Value.Keys.SelectMany(key => key.Split(' ')),
            StringComparer.Ordinal));

    // JF-1005 (the MaxWindow fix): the windowed scan's cap DERIVED from the
    // longest folded key instead of the old hand-pinned 5, which could never
    // match the six-token French shapes ("deux cent quatre vingt dix neuf",
    // 292-999 with a hundreds word: the query folded to six tokens, the
    // window stopped at five, and the number words rode through as a junk
    // text token). Deriving from the dictionary makes the invariant
    // structural: the scan can always consider every key the dictionary
    // actually holds, in every language, however the vocabularies change.
    private static readonly Lazy<int> MaxWindowLazy = new(
        () => ReverseUnion.Value.Keys.Max(key => key.Count(c => c == ' ') + 1));

    /// <summary>
    /// Whether a locale prefix has its own number words here (JF-923.4 scope: the
    /// fork's fr/en/it coverage; every other locale keeps its pre-port behavior).
    /// </summary>
    /// <param name="language">The two-letter language code.</param>
    /// <returns>True for fr, en and it.</returns>
    public static bool IsSupported(string? language) => language is "fr" or "en" or "it";

    /// <summary>
    /// Spells a number in a language (0 to 999).
    /// </summary>
    /// <param name="n">The number.</param>
    /// <param name="language">The two-letter language code (fr, en, it; anything else spells English).</param>
    /// <returns>The words, hyphenated as the language writes them.</returns>
    public static string Spell(int n, string? language)
    {
        if (n < 0 || n > MaxNumber)
        {
            return n.ToString(CultureInfo.InvariantCulture);
        }

        return language switch
        {
            "fr" => SpellFrench(n),
            "it" => SpellItalian(n),
            _ => SpellEnglish(n),
        };
    }

    /// <summary>
    /// Replaces the number words of a spoken query by digits: "u due" gives "u 2",
    /// "m ottanta tre" gives "m 83". Unchanged text comes back as is. Language-free
    /// by design: every supported language's words are read at once (only
    /// <see cref="Spell"/> is language-specific).
    /// </summary>
    /// <param name="text">The spoken text.</param>
    /// <returns>The text with digits.</returns>
    public static string ToDigits(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text ?? string.Empty;
        }

        // Every supported language at once: the French ASR wrote U2 as "u. two"
        // (fork device log), an English number word inside a French request. No
        // number word means different values in two of the three languages, so the
        // union is safe.
        Dictionary<string, int> reverse = ReverseUnion.Value;
        string[] tokens = Separators.Split(text.Trim());

        // Screen first (the common query carries no number words at all): unless
        // some token is itself a number-word token, the windowed scan below can
        // never match, so the per-window joins and folds are skipped entirely.
        if (!ScreenHit(tokens))
        {
            return string.Join(' ', tokens);
        }

        var output = new List<string>(tokens.Length);
        int i = 0;
        while (i < tokens.Length)
        {
            bool matched = false;
            for (int window = Math.Min(MaxWindowLazy.Value, tokens.Length - i); window >= 1; window--)
            {
                string key = Fold(string.Join(' ', tokens, i, window));
                if (reverse.TryGetValue(key, out int value))
                {
                    output.Add(value.ToString(CultureInfo.InvariantCulture));
                    i += window;
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                output.Add(tokens[i]);
                i++;
            }
        }

        return string.Join(' ', output);
    }

    /// <summary>
    /// Whether any token of <paramref name="tokens"/> is itself a number-word
    /// token: the screen <see cref="ToDigits"/> uses to skip its windowed scan,
    /// shared with <see cref="QueryVariants"/> so the variant gate and the
    /// conversion screen cannot drift on what counts as a number word.
    /// </summary>
    /// <param name="tokens">The separator-split tokens.</param>
    /// <returns>True when at least one token is a number-word token.</returns>
    private static bool ScreenHit(string[] tokens)
        => tokens.Any(t => NumberWordScreenLazy.Value.Contains(Fold(t)));

    /// <summary>
    /// The search queries to try when a spoken query carries number words: the digit
    /// form ("u 2") and its compact form ("u2"), in that order, both different from the
    /// original. Empty when the query carries neither a number word nor a digit run,
    /// or the locale is outside the JF-923.4 scope (fr/en/it); a separator-only
    /// shape (hyphens, double spaces) is never a variant on its own (review
    /// finding 1).
    /// </summary>
    /// <param name="query">The spoken query.</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The variants.</returns>
    public static IReadOnlyList<string> QueryVariants(string? query, string? locale)
    {
        string language = LocalePrefix.Of(locale ?? string.Empty);
        if (string.IsNullOrWhiteSpace(query) || !IsSupported(language))
        {
            return Array.Empty<string>();
        }

        string original = SpelledLetterPeriod.Replace(query.Trim(), "$1");

        // Variants exist ONLY for a query that carries number words or digits
        // already (review finding 1): ToDigits' screen-miss early return still
        // normalizes separators (hyphens and double spaces to single spaces), so
        // without this gate every hyphenated or double-spaced fr/en/it query
        // ("ac-dc") would gain a separator-only variant, pay the full warm-pool
        // probe for it, and (on a cold index) a false "(spoken number words)"
        // database retry - for a variant carrying nothing the original query
        // did not.
        string[] originalTokens = Separators.Split(original);
        if (!DigitRun.IsMatch(original) && !ScreenHit(originalTokens))
        {
            return Array.Empty<string>();
        }

        string spaced = ToDigits(original);
        var variants = new List<string>();
        if (!string.Equals(spaced, original, StringComparison.OrdinalIgnoreCase))
        {
            variants.Add(spaced);
        }

        // Alexa also writes "m 83" with the digits already there: the compact "m83" is
        // how such names are spelled in a library, so it is a variant on its own.
        string compact = Compact(spaced);
        if (!string.Equals(compact, spaced, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(compact, original, StringComparison.OrdinalIgnoreCase))
        {
            variants.Add(compact);
        }

        return variants;
    }

    /// <summary>
    /// The synonyms a name with digits needs so Alexa recognises it spoken: the bare
    /// digit ("2" on "U2", what the production trainer DELIVERS for a spoken number
    /// word, per lab run 20261204-180459-u2-numberword-cov-a1), the letter/digit split
    /// ("U 2", "M 83") and the digits spelled out, the locale's own word family first
    /// ("U due", "M ottantatré") with the ENGLISH family appended after it in EVERY
    /// supported locale ("U two", "M eighty-three"; JF-1006, RVH 2026-12-06: "u two"
    /// spoken on an it-IT Echo matched no catalog value and the request died at the
    /// catalog gate; English pronunciations leak into every locale). The ORDER is
    /// load-bearing: the dynamic-entity budget keeps the first-added synonyms and
    /// drops the last-appended first, so the English family rides AFTER the local one
    /// and under pressure the English forms fall off, never "U due". Empty for names
    /// without digits and for locales outside the
    /// JF-923.4 scope (fr/en/it; every other locale keeps its pre-port behavior).
    /// The result rides OUTSIDE the phonetic per-name variant cap
    /// (<c>PhoneticSynonymGenerator.PerNameVariantCap</c>)
    /// (the JF-684 PartialNameSynonyms rule: rare shapes must not crowd out the
    /// phonetic family) and is truncated downstream by CatalogValueFactory. The
    /// DYNAMIC-entity path is a bounded budget that counts synonyms
    /// (<c>DynamicEntityBuilder.TryAddSlotValue</c>) and drops the last-appended
    /// first, so under budget pressure it may lose digit forms the catalog keeps:
    /// the catalog (rebuilt at each sync) is the authoritative digit surface.
    /// SCOPE (review finding 2): ARTIST-facing consumers only - the catalog
    /// sync's Artist leg and the dynamic ARTIST slot type, the JF-923.4 approved
    /// scope. Song, album, series and audiobook surfaces get NO digit synonyms:
    /// a spoken bare number word resolving to an arbitrary digit-bearing title
    /// is an ungated confidently-wrong play, and widening to titles would need
    /// the multi-value ER arbitration plus a maintainer decision first.
    /// </summary>
    /// <param name="name">The catalog name.</param>
    /// <param name="locale">The catalog locale.</param>
    /// <returns>The synonyms, distinct and different from the name.</returns>
    public static IReadOnlyList<string> DigitSynonyms(string? name, string? locale)
    {
        string language = LocalePrefix.Of(locale ?? string.Empty);
        if (string.IsNullOrWhiteSpace(name) || !IsSupported(language) || !DigitRun.IsMatch(name))
        {
            return Array.Empty<string>();
        }

        string spaced = Separators.Replace(LetterDigitBoundary.Replace(name, " "), " ").Trim();

        // One spelling walk per family, over the same split name: the locale's
        // own words, then the two English families (full and colloquial; for
        // digits outside the 3-digit pair-reading shape the colloquial spelling
        // IS the full one, so AddIfDistinct below collapses the duplicate).
        string Spelled(Func<int, string> spell)
            => DigitRun.Replace(
                spaced,
                m => int.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n <= MaxNumber ? spell(n) : m.Value);

        var results = new List<string>();
        void AddIfDistinct(string candidate)
        {
            if (!string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)
                && !results.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(candidate);
            }
        }

        AddIfDistinct(spaced);
        AddIfDistinct(Spelled(n => Spell(n, language)));

        // For an en locale the locale's own family IS the English full one
        // (Spell dispatches "en" to SpellEnglish), so a second identical walk
        // would only ever be dropped by the distinct-filter: skip it.
        if (language != "en")
        {
            AddIfDistinct(Spelled(SpellEnglish));
        }

        AddIfDistinct(Spelled(SpellEnglishColloquial));

        // The bare digits themselves: ER receives "2" for a spoken "due" (verified
        // live), so the digit run of the name must be a synonym on its own, not only
        // embedded in the split and spelled forms. A name that IS the digit ("1989",
        // "25") adds nothing here: the value itself is already what ER receives.
        // JF-1006 restriction: only IDENTITY-shaped runs mint. <paramref name="name"/>
        // (not <paramref name="spaced"/>) is the predicate's input: the letter/digit
        // boundary split and the separator collapse edit only their boundaries and
        // never a digit run, so the runs of the two strings are identical in content
        // and order, and the raw name keeps the token shapes the identity test reads.
        foreach (Match digit in DigitRun.Matches(name))
        {
            if (DigitRunIsIdentityShaped(name, digit))
            {
                AddIfDistinct(digit.Value);
            }
        }

        return results;
    }

    /// <summary>
    /// The JF-1006 bare-digit mint restriction (approved design, backlog night note
    /// 2026-12-06): a digit run mints a bare-digit synonym only when it is
    /// IDENTITY-shaped, one of two shapes:
    /// <list type="number">
    /// <item>A letters+digits COMPOUND token whose containing token is short
    /// (4 characters or fewer): the digit run the band is actually called by,
    /// "U2", "M83". The length cap excludes long digit-bearing tokens
    /// ("192kbps", "ABC123XYZ"); the short release-shaped ones ("2CD", "mp3",
    /// "x264") are excluded by the marker screen below, whose vocabulary
    /// exists precisely because the cap alone cannot catch them.</item>
    /// <item>A WHOLE digit token inside a short band name (25 characters or
    /// fewer, at most 4 tokens, no underscore or parenthesis) that carries NO
    /// volume/sequel word and NO release-marker token, and whose year-shaped
    /// digits stand alone: the name-tail the band is called by, "Sum 41",
    /// "The 1975", "2 Unlimited", "Blink-182". The scene-release shape
    /// (underscores, parentheses, hyphen-dense long names) fails the size
    /// screen, so an interior year token like the "2002" of a scene name
    /// cannot mint even when its own token is clean; the whole-digit branch's
    /// OWN screens below catch the shapes the size screen alone misses: the
    /// clean-sized sequel names whose digit is an ordinal tail ("Hits Vol 2",
    /// "Artist Part 3", "Greatest Disc 2", the marker word rides a SEPARATE
    /// token so the compound branch's screen never sees it), names carrying a
    /// release-marker token anywhere ("ESC 2002 2CD": the "2CD" token is
    /// refused itself, so it now disqualifies the NAME too), and the year-tail
    /// compilation name ("Club Hits 2003": a 4-digit year minting beside
    /// content words is a release label, not an identity; the year mints only
    /// when the REST of the name is articles, which is how "The 1975" keeps
    /// its deliberate mint).</item>
    /// </list>
    /// NEVER: a compound token carrying a release marker ("2CD": the "cd"
    /// marker screen), a digit run inside a long token generally, or a whole
    /// digit token of a release-metadata name. The 2026-12-06 device case is
    /// what this prevents: the scene-release artist names minted the bare "2"
    /// of "2CD" and the bare years "2002"/"2003", ER matched the spoken "due"
    /// to five entries at once, and the device answered a 5-way junk
    /// disambiguation. The mint must stay because the catalog gate (JF-684)
    /// otherwise kills the bare-number-word request outright; the restriction
    /// keeps only the shapes a digit-bearing BAND name takes.
    /// </summary>
    /// <param name="name">The raw catalog name.</param>
    /// <param name="digit">The digit-run match inside <paramref name="name"/>.</param>
    /// <returns>True when the run is identity-shaped.</returns>
    private static bool DigitRunIsIdentityShaped(string name, Match digit)
    {
        string token = ContainingToken(name, digit);
        bool compound = token.Any(char.IsLetter);
        if (compound)
        {
            return token.Length <= CompoundTokenMaxChars && !ContainsReleaseMarker(token);
        }

        return NameIsShortBandName(name)
            && !ContainsVolumeMarkerWord(name)
            && !TokensCarryReleaseMarker(name)
            && YearTailIsIdentityOnly(name, digit);
    }

    // The compound-token cap: a band compound is one or two letters plus one to
    // three digits ("U2", "M83"); anything longer carrying digits is a metadata
    // fragment in practice ("192kbps", "ABC123XYZ"). The SHORT metadata compounds
    // (4 characters and under: "x264", "720p", "mp3") are the marker screen's
    // job, not the cap's.
    private const int CompoundTokenMaxChars = 4;

    // The short-band-name screen for whole digit tokens: 25 characters and 4
    // tokens bound what a band NAME can be; an underscore or a parenthesis is
    // the scene-release tagger's punctuation and disqualifies the name outright,
    // and so does a SECOND hyphen: a band that IS its digits keeps at most the
    // one hyphen joining letters to digits ("Blink-182"), while two or more
    // hyphens carry a scene or remaster shape ("Artist-Live-2002-CD",
    // "Beatles - 1962-1966") whose interior years must not mint.
    private const int BandNameMaxChars = 25;
    private const int BandNameMaxTokens = 4;

    /// <summary>
    /// The release-metadata markers that ride digit-bearing tokens: disc/media
    /// carriers ("2CD", "1DVD", "2WEB") and the short codec/quality tags that
    /// pass the compound cap ("mp3", "x264", "720p"): the token carrying one
    /// is release metadata, never a band compound. The vocabulary is kept to
    /// what a 4-character-or-fewer digit-bearing token can hold: the longer
    /// scene tagger vocabulary (group names, "192kbps") is already excluded
    /// by the compound cap and needs no entry here. KNOWN TRADE-OFF: the
    /// markers match as substrings, so a band compound that embeds one
    /// ("XCD4", "5HD") is refused a mint; a known-miss beats an unknown mint
    /// (a refused digit dies at the catalog gate, a junk digit feeds the ER
    /// ask), which is the direction every other guard in this class takes.
    /// </summary>
    private static readonly string[] ReleaseMarkers =
    {
        "cd", "dvd", "vhs", "web", "hd", "bd", "mp3", "aac", "flac", "ac3", "m4a",
        "264", "720", "1080", "480"
    };

    private static bool ContainsReleaseMarker(string token)
    {
        string folded = token.ToLowerInvariant();
        return ReleaseMarkers.Any(folded.Contains);
    }

    private static bool NameIsShortBandName(string name)
        => name.Length <= BandNameMaxChars
            && name.IndexOf('_') < 0
            && name.IndexOf('(') < 0
            && name.IndexOf(')') < 0
            && CountHyphens(name) <= BandNameMaxHyphens
            && NameTokens.Split(name).Count(t => t.Length > 0) <= BandNameMaxTokens;

    private const int BandNameMaxHyphens = 1;

    private static int CountHyphens(string name) => name.Count(c => c == '-');

    /// <summary>
    /// The whole-digit branch's volume/sequel word screen (code-review
    /// should-fix, 2026-12-06): a name whose digit token is a SEPARATE word
    /// from the marker ("Hits Vol 2", "Artist Part 3", "Greatest Disc 2")
    /// passes the size screen and is invisible to the compound branch's token
    /// screen, so the name's own tokens are screened for the ordinal-carrying
    /// vocabulary. The list is deliberately small, the same known-miss-beats-
    /// unknown-mint trade-off as <see cref="ReleaseMarkers"/>: a compilation
    /// word not listed ("Volume Two" spelled out, "Chapter 3") still mints.
    /// </summary>
    private static readonly string[] VolumeMarkerWords = { "vol", "part", "pt", "disc", "disk" };

    private static bool ContainsVolumeMarkerWord(string name)
        => NameTokens.Split(name).Any(t => VolumeMarkerWords.Contains(t.ToLowerInvariant()));

    /// <summary>
    /// The name-level release-marker screen: a name carrying ANY token that
    /// itself fails the compound branch's marker screen ("ESC 2002 2CD": the
    /// "2CD" token is refused on its own, and before this screen it did not
    /// disqualify the name, so the clean year token "2002" still minted)
    /// cannot mint a bare digit from any of its tokens. Same substring
    /// trade-off as <see cref="ReleaseMarkers"/>.
    /// </summary>
    private static bool TokensCarryReleaseMarker(string name)
        => NameTokens.Split(name).Any(ContainsReleaseMarker);

    /// <summary>
    /// The year-shape guard: a 4-digit run in the plausible-year range may
    /// mint ONLY when the rest of the name is articles ("The 1975"), because
    /// a year minting beside content words is a release label, not an
    /// identity ("Club Hits 2003"). Deliberately NOT a blanket refusal of
    /// 4-digit years: "The 1975" is an identity mint this class must keep,
    /// and "Room 101"-shaped names are untouched (101 is not year-shaped).
    /// The article set is deliberately tiny; a band genuinely called
    /// "word year" (a content word beside a year digit) is a known miss
    /// under the standing trade-off.
    /// </summary>
    private static readonly HashSet<string> ArticleWords = new(StringComparer.OrdinalIgnoreCase) { "the", "a", "an" };

    private static bool YearTailIsIdentityOnly(string name, Match digit)
    {
        if (digit.Value.Length != 4 || !int.TryParse(digit.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int year)
            || year < 1900 || year > 2099)
        {
            return true;
        }

        return NameTokens.Split(name)
            .Where(t => t.Length > 0 && !int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .All(ArticleWords.Contains);
    }

    /// <summary>
    /// The maximal run of letters, digits and underscores <paramref name="digit"/>
    /// sits inside. The underscore is DELIBERATE, unlike the class's other
    /// tokenizer (<see cref="NameTokens"/>, which splits on it): scene-release glue
    /// ("U2_Remastered") must not split a compound apart, or the tagger's underscore
    /// would turn a tagged release into the bare band compound.
    /// </summary>
    private static string ContainingToken(string name, Match digit)
    {
        int start = digit.Index;
        while (start > 0 && (char.IsLetterOrDigit(name[start - 1]) || name[start - 1] == '_'))
        {
            start--;
        }

        int end = digit.Index + digit.Length;
        while (end < name.Length && (char.IsLetterOrDigit(name[end]) || name[end] == '_'))
        {
            end++;
        }

        return name[start..end];
    }

    /// <summary>
    /// The JF-923.4 substitution guard (the fork's mandatory fix, dossier section 3):
    /// whether a query variant NAMES an artist, by exact folded-name equality or by
    /// whole-token containment. The fork's original probe accepted any SUBSTRING hit,
    /// so a single number word ("due" to "2") matched "U2" or "Sum 41" inside the
    /// name and the search continued with the digit instead of the spoken name.
    /// "2" is not a whole token of "U2" (one token, "u2") nor of "Sum 41" (41), so
    /// neither artist can capture a bare spoken number word here.
    /// </summary>
    /// <param name="query">The query or variant to test.</param>
    /// <param name="artistName">The candidate artist name.</param>
    /// <returns>True on exact match or whole-token containment.</returns>
    public static bool MatchesArtistName(string? query, string? artistName)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(artistName))
        {
            return false;
        }

        string foldedQuery = Fold(query);
        HashSet<string> queryTokens = TokenSet(foldedQuery);
        string foldedName = Fold(artistName);
        return NamesFolded(foldedQuery, queryTokens, IsBareSingleDigit(queryTokens), foldedName, TokenSet(foldedName));
    }

    /// <summary>
    /// The one fold-and-tokenize pass <see cref="ResolveQuery"/> builds per artist
    /// name; shared with <see cref="MatchesArtistName"/> so the single-name and
    /// pool probes cannot drift on what "names" means. The query's token set and
    /// bare-single-digit flag are pure functions of the query text, so the caller
    /// computes each once instead of re-deriving them per artist name.
    /// </summary>
    private static bool NamesFolded(string foldedQuery, HashSet<string> queryTokens, bool queryIsBareSingleDigit, string foldedName, HashSet<string> nameTokens)
        => string.Equals(foldedQuery, foldedName, StringComparison.Ordinal)
            || (!queryIsBareSingleDigit
                && nameTokens.Count > 0
                && queryTokens.Count > 0
                && queryTokens.IsSubsetOf(nameTokens));

    /// <summary>
    /// A query that is nothing but ONE digit ("2"): the most promiscuous shape there
    /// is (it whole-token-matches every digit-led name, "2 Chainz"), so it never
    /// captures an artist by token containment; exact-name equality still applies.
    /// A spoken "due chainz" arrives as the two-token variant "2 chainz" and matches
    /// normally.
    /// </summary>
    private static bool IsBareSingleDigit(HashSet<string> queryTokens)
    {
        if (queryTokens.Count != 1)
        {
            return false;
        }

        string only = queryTokens.First();
        return only.Length == 1 && char.IsDigit(only[0]);
    }

    /// <summary>
    /// The warm-index probe behind the SearchAsync substitution: the first variant
    /// that NAMES an artist in the pool, or null. Null also covers an original query
    /// that already names an artist (the substitution must not run) and the
    /// no-variant-names-anything case; downstream both mean "search the original,
    /// drop the variants", so one return value serves both. One materializing pass:
    /// each artist name is FOLDED exactly once, then the original and every variant
    /// are tested against it, so a 10k-artist pool costs one walk however many
    /// variants the query carries. A name's TOKEN SET is materialized lazily
    /// (JF-1005 item 8): only when the query/variant under test failed the cheap
    /// exact folded comparison against that name AND the token-subset leg can
    /// actually fire (the query is neither a bare single digit nor token-free), so
    /// an exact hit (or a bare-digit query) pays no tokenization at all; each name
    /// is still tokenized AT MOST once across the whole probe.
    /// </summary>
    /// <param name="original">The spoken query as received.</param>
    /// <param name="variants">The digit variants (<see cref="QueryVariants"/>).</param>
    /// <param name="artistNames">The warm index's artist names (QueryNameFor keys).</param>
    /// <returns>The variant to substitute, or null to keep the original.</returns>
    public static string? ResolveQuery(string original, IReadOnlyList<string> variants, IEnumerable<string> artistNames)
    {
        List<string> foldedNames = artistNames.Select(Fold).ToList();
        var tokenSets = new HashSet<string>?[foldedNames.Count];

        // The shared per-query predicate over the pool: the exact folded
        // comparison first for EVERY name (cheap, no tokenization), then the
        // token-subset leg with the name's tokens materialized on first need
        // (only for the name whose exact leg just missed). The PER-NAME rule
        // stays <see cref="NamesFolded"/> (the one definition); when the subset
        // leg cannot fire, the shared EMPTY token set stands in. Soundness
        // rests on subsetCanFire being exactly the conjunction of NamesFolded's
        // two subset guards (queryIsBareSingleDigit and queryTokens.Count):
        // the stand-in set can never manufacture a match.
        bool Names(string foldedQuery, HashSet<string> queryTokens, bool queryIsBareSingleDigit)
        {
            bool subsetCanFire = !queryIsBareSingleDigit && queryTokens.Count > 0;
            for (int i = 0; i < foldedNames.Count; i++)
            {
                if (NamesFolded(foldedQuery, queryTokens, queryIsBareSingleDigit, foldedNames[i], EmptyTokens))
                {
                    return true;
                }

                if (subsetCanFire)
                {
                    HashSet<string> nameTokens = tokenSets[i] ??= TokenSet(foldedNames[i]);
                    if (NamesFolded(foldedQuery, queryTokens, queryIsBareSingleDigit, foldedNames[i], nameTokens))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // Fold and tokenize the original (and each variant below) exactly once:
        // the sets are pure functions of the query text, so the per-artist
        // predicates re-derived the same values on every iteration.
        string foldedOriginal = Fold(original);
        HashSet<string> originalTokens = TokenSet(foldedOriginal);
        if (Names(foldedOriginal, originalTokens, IsBareSingleDigit(originalTokens)))
        {
            return null;
        }

        foreach (string variant in variants)
        {
            string foldedVariant = Fold(variant);
            HashSet<string> variantTokens = TokenSet(foldedVariant);
            if (Names(foldedVariant, variantTokens, IsBareSingleDigit(variantTokens)))
            {
                return variant;
            }
        }

        return null;
    }

    private static HashSet<string> TokenSet(string folded)
        => new(NameTokens.Split(folded).Where(t => t.Length > 0), StringComparer.Ordinal);

    /// <summary>
    /// The shared empty stand-in <see cref="ResolveQuery"/> passes when the
    /// token-subset leg cannot fire, so the per-name rule stays one definition
    /// (<see cref="NamesFolded"/>) while the name's real tokens stay unbuilt.
    /// </summary>
    private static readonly HashSet<string> EmptyTokens = new(StringComparer.Ordinal);

    private static string Compact(string spaced)
        => LetterDigitJoin.Replace(spaced, m => m.Value.Replace(" ", string.Empty, StringComparison.Ordinal));

    private static Dictionary<string, int> BuildReverseUnion()
    {
        var reverse = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string each in new[] { "fr", "en", "it" })
        {
            foreach (KeyValuePair<string, int> pair in BuildReverse(each))
            {
                reverse.TryAdd(pair.Key, pair.Value);
            }
        }

        return reverse;
    }

    /// <summary>
    /// One language's number words to numbers, as a pure build (no cache, no
    /// lock; the union above is the only cached form).
    /// </summary>
    /// <param name="language">The two-letter language code.</param>
    /// <returns>The language's folded number-word keys with their values.</returns>
    private static Dictionary<string, int> BuildReverse(string language)
    {
        var reverse = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int n = 0; n <= MaxNumber; n++)
        {
            reverse.TryAdd(Fold(Spell(n, language)), n);
        }

        if (language == "it")
        {
            // Spoken Italian often separates tens and units ("ottanta tre").
            for (int n = 21; n <= 99; n++)
            {
                if (n % 10 != 0)
                {
                    reverse.TryAdd(Fold(ItTens[n / 10] + " " + ItUnits[n % 10]), n);
                }
            }

            // JF-1005: and the hundred from the rest, both split shapes the
            // ASR writes: the compound hundreds word split from the rest
            // ("duecento venti", the split-tens evidence's boundary one scale
            // up) and the hundred digit split from its own compound
            // ("due cento venti"; "centoventi" as "cento venti"). The rest
            // keeps its normal spelled (single-word) form, so the keys stay at
            // three tokens; a fully-split tail ("due cento settanta otto") is
            // deliberately not a key: each number owns its contiguous key, and
            // the split-tens rows above already cover the tens boundary alone.
            for (int n = 101; n <= 999; n++)
            {
                if (n % 100 != 0)
                {
                    int h = n / 100;
                    string rest = SpellItalian(n % 100);
                    string compoundHundreds = h == 1 ? "cento" : ItUnits[h] + "cento";
                    reverse.TryAdd(Fold(compoundHundreds + " " + rest), n);
                    if (h != 1)
                    {
                        // For h == 1 the split form folds to the same key as the
                        // compound one ("cento"), so the second TryAdd would no-op.
                        reverse.TryAdd(Fold(ItUnits[h] + " cento " + rest), n);
                    }
                }
            }
        }

        if (language == "fr")
        {
            // "quatre vingts" / "deux cents" with the plural the ASR sometimes writes.
            reverse.TryAdd("quatre vingts", 80);
            for (int h = 2; h <= 9; h++)
            {
                reverse.TryAdd(Fold(FrUnits[h] + " cents"), h * 100);
            }
        }

        return reverse;
    }

    private static string Fold(string text)
        // The ONE plugin fold (JF-620, KeywordMatcher.FoldDiacritics) under the
        // lowercase + separator collapse the number-word keys are built with.
        => KeywordMatcher.FoldDiacritics(Separators.Replace(text, " ").Trim().ToLowerInvariant());

    private static string SpellEnglish(int n)
    {
        if (n < 20)
        {
            return EnUnits[n];
        }

        if (n < 100)
        {
            return n % 10 == 0 ? EnTens[n / 10] : EnTens[n / 10] + "-" + EnUnits[n % 10];
        }

        string hundreds = EnUnits[n / 100] + " hundred";
        return n % 100 == 0 ? hundreds : hundreds + " " + SpellEnglish(n % 100);
    }

    /// <summary>
    /// The colloquial English pair reading of a 3-digit number (JF-1006): the
    /// hundreds digit word joined to the spelled two-digit tail with "hundred"
    /// dropped, the form people actually say for band-name numbers ("one eighty
    /// two" for 182, "three eleven" for 311). The tail is SPACED, not hyphenated
    /// ("eighty two"): this family exists to match the ASR's written shape. The
    /// full hyphenated form stays alongside it; whether ER normalizes its hyphens
    /// is an unverified assumption of the same class as the dot-tolerance one,
    /// and the post-sync acceptance probe is what verifies it. Round hundreds and
    /// single-digit tails (101 is said "one oh one", a shape with no observation)
    /// have no pair reading and fall back to the full <see cref="SpellEnglish"/>
    /// form, so the colloquial family degenerates to the full one there and the
    /// caller's distinct-filter collapses the duplicate. The QUERY side carries
    /// no pair-reading keys (out of scope for JF-1006): the catalog gate is the
    /// one intended surface for the shape.
    /// Italian and French deliberately have NO such family: their full forms ARE
    /// the said forms ("centottantadue"; "cent quatre-vingt-deux", where even the
    /// vigesimal 70-99 class "quatre-vingt-douze" is the everyday spoken shape,
    /// not a stilted long form like English "one hundred eighty-two"), so no
    /// parallel hole exists; the RVH-observed method rules also mean a colloquial
    /// it/fr pair reading would need an observed transcription first, never an
    /// a-priori table.
    /// </summary>
    /// <param name="n">The number (0 to 999).</param>
    /// <returns>The pair reading, or the full form outside the pair-reading shape.</returns>
    private static string SpellEnglishColloquial(int n)
    {
        // A pair reading needs a real two-digit tail: round hundreds and
        // single-digit tails have none (101 is "one oh one", not "one one").
        if (n < 100 || n % 100 < 10)
        {
            return SpellEnglish(n);
        }

        return EnUnits[n / 100] + " " + Separators.Replace(SpellEnglish(n % 100), " ");
    }

    private static string SpellFrench(int n)
    {
        if (n < 20)
        {
            return FrUnits[n];
        }

        if (n < 100)
        {
            int tens = n / 10;
            int units = n % 10;
            switch (tens)
            {
                case 7:
                case 9:
                {
                    // 70-79 and 90-99 ride on 60 and 80 plus 10-19.
                    string baseWord = tens == 7 ? "soixante" : "quatre-vingt";
                    int rest = n - (tens == 7 ? 60 : 80);
                    return n == 71 ? "soixante et onze" : baseWord + "-" + FrUnits[rest];
                }

                case 8:
                    return units == 0 ? "quatre-vingts" : "quatre-vingt-" + FrUnits[units];
                default:
                {
                    string tensWord = tens switch { 2 => "vingt", 3 => "trente", 4 => "quarante", 5 => "cinquante", _ => "soixante" };
                    return units == 0 ? tensWord : units == 1 ? tensWord + " et un" : tensWord + "-" + FrUnits[units];
                }
            }
        }

        int h = n / 100;
        string hundreds = h == 1 ? "cent" : FrUnits[h] + " cent";
        if (n % 100 == 0)
        {
            return h == 1 ? hundreds : hundreds + "s";
        }

        return hundreds + " " + SpellFrench(n % 100);
    }

    private static string SpellItalian(int n)
    {
        if (n < 20)
        {
            return ItUnits[n];
        }

        if (n < 100)
        {
            int tens = n / 10;
            int units = n % 10;
            string tensWord = ItTens[tens];
            if (units == 0)
            {
                return tensWord;
            }

            // The tens word drops its final vowel before uno and otto; tre takes an accent.
            string stem = units is 1 or 8 ? tensWord.Substring(0, tensWord.Length - 1) : tensWord;
            return stem + (units == 3 ? "tré" : ItUnits[units]);
        }

        int h = n / 100;
        string hundreds = h == 1 ? "cento" : ItUnits[h] + "cento";
        if (n % 100 == 0)
        {
            return hundreds;
        }

        // "cento" drops its final o before otto/ottanta ("centotto", "centottantadue").
        string rest = SpellItalian(n % 100);
        return (rest[0] == 'o' ? hundreds.Substring(0, hundreds.Length - 1) : hundreds) + rest;
    }
}
