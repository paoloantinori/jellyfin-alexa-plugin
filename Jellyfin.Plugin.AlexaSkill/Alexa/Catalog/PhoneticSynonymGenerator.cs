#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;

/// <summary>
/// Dispatches phonetic synonym generation to locale-specific generators.
/// Each locale has different phonetic rules for adapting English names
/// so Alexa recognizes them when spoken by non-English speakers.
/// </summary>
public static class PhoneticSynonymGenerator
{
    /// <summary>
    /// The per-name catalog-slot cap shared by the Romance generators and the ja
    /// combiner (JF-362 raised it from 3 to 5 so the coverage variants fit;
    /// device-captured forms are ordered first so they survive the cap). The
    /// German/Dutch/ja-romaji arms deliberately keep their own local cap of 3
    /// instead: they emit at most 2 variants (the ja-romaji arm at most 1), so
    /// their cap never truncates, and unifying the number would change those
    /// arms' documented policy, not their output.
    /// </summary>
    internal const int PerNameVariantCap = 5;

    /// <summary>
    /// Generates phonetic variant strings for a name, using the rules
    /// appropriate for the given locale. Digit synonyms
    /// (<see cref="Util.SpokenNumbers.DigitSynonyms"/>) are NOT included: they are
    /// artist-facing only and ride the explicit
    /// <see cref="GenerateSynonyms(string, string, bool)"/> opt-in.
    /// </summary>
    /// <param name="name">The artist or album name to generate synonyms for.</param>
    /// <param name="locale">The Alexa request locale (e.g. "it-IT", "de-DE").</param>
    /// <returns>A list of phonetic variant strings, or empty if no transformation is needed.</returns>
#pragma warning disable CA1002 // Collection return type is intentional for caller convenience
    public static List<string> GenerateSynonyms(string name, string locale)
#pragma warning restore CA1002
        => GenerateSynonyms(name, locale, includeDigitSynonyms: false);

    /// <summary>
    /// The digit-synonym opt-in form (review finding 2): the JF-923.4 approved
    /// scope is ARTIST number-word recognition, so ONLY the artist surfaces pass
    /// <c>true</c> (the catalog sync's Artist leg, which the artist seed merge
    /// shares, and the dynamic entities' ARTIST slot type). Every other consumer
    /// keeps the two-argument form and gets NO digit synonyms: a spoken bare
    /// number word resolving to an arbitrary digit-bearing song/album/series/
    /// audiobook title is an ungated confidently-wrong play, the exact failure
    /// class the JF-923.4 substitution guard exists to prevent, and widening the
    /// digit forms to titles would need the multi-value ER arbitration plus a
    /// maintainer decision first.
    /// </summary>
    /// <param name="name">The artist or album name to generate synonyms for.</param>
    /// <param name="locale">The Alexa request locale (e.g. "it-IT", "de-DE").</param>
    /// <param name="includeDigitSynonyms">Whether to append
    /// <see cref="Util.SpokenNumbers.DigitSynonyms"/> after the phonetic family;
    /// artist surfaces only.</param>
    /// <returns>A list of phonetic variant strings, or empty if no transformation is needed.</returns>
#pragma warning disable CA1002 // Collection return type is intentional for caller convenience
    public static List<string> GenerateSynonyms(string name, string locale, bool includeDigitSynonyms)
#pragma warning restore CA1002
    {
        if (string.IsNullOrWhiteSpace(locale))
        {
            return new List<string>();
        }

        string prefix = Util.LocalePrefix.Of(locale);

        List<string> results = prefix switch
        {
            "it" => ItalianPhoneticSynonyms.Generate(name),
            "de" => GermanPhoneticSynonyms.Generate(name),
            "es" => SpanishPhoneticSynonyms.Generate(name),
            "fr" => FrenchPhoneticSynonyms.Generate(name),
            "pt" => PortuguesePhoneticSynonyms.Generate(name),
            "ja" => GenerateJapaneseSynonyms(name),
            "nl" => DutchPhoneticSynonyms.Generate(name),
            _ => new List<string>()
        };

        // JF-923.4: names with digits ("U2", "M83", "Blink-182") are spoken as number
        // words, and the production trainer DELIVERS the digit ("suona brani di due"
        // arrives with slot value "2", lab run 20261204-180459-u2-numberword-cov-a1),
        // so the catalog value carries the bare digit plus the split and spelled
        // forms. They ride OUTSIDE the phonetic cap (same rule as PartialNameSynonyms:
        // rare shapes must not crowd the family out) and only for fr/en/it, the
        // fork's coverage; every other locale keeps its pre-port behavior.
        // Review finding 2: the append is the artist-only opt-in, never the default.
        if (includeDigitSynonyms)
        {
            AppendDistinct(results, Util.SpokenNumbers.DigitSynonyms(name, locale));
        }

        return results;
    }

    /// <summary>
    /// JF-646: the ja locale's catalog synonyms are the KATAKANA renderings of
    /// the Latin names FIRST (ja ASR transcribes foreign names as kana, so the
    /// kana forms are the device-captured forms that must survive the cap and
    /// what catalog ER needs to resolve naturalized voice), then the
    /// Latin-to-Latin romaji approximations (JapanesePhoneticSynonyms). Capped
    /// like the Romance generators.
    /// </summary>
    private static List<string> GenerateJapaneseSynonyms(string name)
    {
        var results = KatakanaSynonymGenerator.Generate(name);
        results.AddRange(JapanesePhoneticSynonyms.Generate(name));
        return CappedDistinct(results, PerNameVariantCap);
    }

    /// <summary>
    /// The dedup+cap exit shared by the capping exits of the locale generator
    /// family (JF-657): case-insensitive Distinct in insertion order, truncated
    /// to <paramref name="cap"/> variants. The cap is per-arm policy; see
    /// <see cref="PerNameVariantCap"/> for the two values the family carries.
    /// </summary>
    internal static List<string> CappedDistinct(List<string> results, int cap)
        => results.Distinct(StringComparer.OrdinalIgnoreCase).Take(cap).ToList();

    // --- JF-362: pronunciation rules shared by the /ŋ/-absent Romance generators ---
    // Italian/Spanish/French/Portuguese L1 speakers all lack the velar nasal /ŋ/ as a
    // phoneme, so they realize English "-ing" as /in/ (a structural L1-transfer effect,
    // not the native-English "g-dropping" sociolinguistic variable). They also
    // monophthongize English /oʊ/ and may surface words like "soul" as "sol". These rules
    // live here once and are invoked by each of those four generators' TransformWord so
    // catalog behavior stays consistent across locales. German and Dutch are Germanic and
    // DO have /ŋ/ (Ding, singen, zingen) — they deliberately do NOT call this helper.
    // See claudedocs/research_jf362-italian-phonetic-synonyms_2026-07-22.md.

    /// <summary>
    /// Whole-word overrides for English words whose Romance-L1 pronunciation diverges from
    /// the spelling in ways the suffix/substring rules below cannot capture. Sparse and
    /// case-insensitive; extend per attested ASR capture, not speculatively.
    /// </summary>
    private static readonly Dictionary<string, string> RomanceWordOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["soul"] = "sol"
    };

    /// <summary>
    /// If <paramref name="word"/> is an override RESULT (e.g. "Sol" from "soul"->"sol"),
    /// restore it to the original vowel spelling ("Soul") so a second coverage variant can
    /// be derived from it. ASR is inconsistent about the override vowel — it captured both
    /// "sol coffin" and "soul coffin" — so both spellings must be offered. If the word was
    /// not produced by an override, returns it UNCHANGED (so non-override transformed words
    /// like "Cofin" are kept, not reverted to the original "Coughing"). Leading-case of the
    /// original is preserved.
    /// </summary>
    internal static string RestoreOverrideVowel(string word)
    {
        foreach (var kv in RomanceWordOverrides)
        {
            if (string.Equals(word, kv.Value, StringComparison.OrdinalIgnoreCase))
            {
                return PreserveCasing(word, kv.Key);
            }
        }

        return word;
    }

    /// <summary>
    /// Applies the /ŋ/-absent-Romance pronunciation rules to a single word, after the
    /// locale's own transforms. Two steps: (1) an explicit whole-word override if the word
    /// is in the map (returns immediately — the override is the full spoken form); (2) a
    /// terminal "-ing" -> "-in" suffix transform (the morphological -ing suffix only, so
    /// "England" is untouched). Called from the Italian/Spanish/French/Portuguese
    /// generators' TransformWord. NOT called from German/Dutch (they have /ŋ/).
    /// </summary>
    internal static string ApplyRomanceTailRules(string word)
    {
        if (string.IsNullOrEmpty(word))
        {
            return word;
        }

        if (RomanceWordOverrides.TryGetValue(word, out string? overridden))
        {
            return PreserveCasing(word, overridden);
        }

        // Terminal -ing suffix -> -in. Only the morphological suffix (word ends with "-ing"
        // and is longer than 3 chars, so bare "ing" is excluded — "England" is untouched
        // because the -ing there is not a suffix). Preserve the leading case of the matched
        // suffix: "Coughing" -> "Coughin", "coughing" -> "coughin".
        if (word.Length > 3 && word.EndsWith("ing", StringComparison.OrdinalIgnoreCase))
        {
            string stem = word[..^3];
            bool suffixWasCapitalized = char.IsUpper(word[^3]);
            return stem + (suffixWasCapitalized ? "In" : "in");
        }

        return word;
    }

    /// <summary>
    /// Applies the override's lowercase form to the original word's leading-character casing
    /// ("Soul" -> "Sol", "soul" -> "sol"), so generated synonyms match the name's casing.
    /// </summary>
    private static string PreserveCasing(string original, string lowerOverride)
    {
        if (original.Length > 0 && char.IsUpper(original[0]) && lowerOverride.Length > 0)
        {
            return char.ToUpperInvariant(lowerOverride[0]) + lowerOverride[1..];
        }

        return lowerOverride;
    }

    // --- JF-362 (device capture): coverage variants ---
    // The catalog-slot goal is COVERAGE, not precision: emit enough plausible spoken-form
    // variants that whichever way Alexa's Italian-locale ASR transcribes a Romance
    // pronunciation, at least one synonym matches. Entity resolution needs only one hit, so
    // extra near-miss synonyms are harmless. The two observed ASR artifacts this covers:
    // (1) ASR maps an /f/+/in/ sound onto the Italian loanword "coffin" (double-f), even
    // though the speaker produced a single /f/; (2) the soul->sol override captures one
    // monophthongization but ASR may also keep "soul". So for a transformed name we emit
    // additional variants: double each single intervocalic consonant, and where an override
    // changed a word, also keep a doubled-consonant form of it. See
    // claudedocs/research_jf362-italian-gemination-doubling_2026-07-23.md.

    /// <summary>
    /// Returns additional coverage variants of a transformed name, by doubling each single
    /// intervocalic consonant letter. E.g. "Sol Cofin" -> ["Sol Coffin"] (the intervocalic
    /// 'f' doubled). Bounded to one doubled-consonant variant per name (not the full
    /// combinatorial explosion) — the goal is to offer the common ASR-doubling, not every
    /// permutation. Word boundaries are respected; the first letter of each word is never
    /// doubled. Case-insensitive duplicates collapse at the caller's Distinct.
    /// </summary>
    internal static List<string> GetRomanceConsonantVariants(string transformed)
    {
        var variants = new List<string>();
        if (string.IsNullOrEmpty(transformed))
        {
            return variants;
        }

        // Build a variant where each single intervocalic consonant is doubled.
        var chars = transformed.ToCharArray();
        var sb = new System.Text.StringBuilder(transformed.Length + 4);
        bool changed = false;
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            sb.Append(c);
            if (IsDoubledCandidate(chars, i))
            {
                sb.Append(c);
                changed = true;
            }
        }

        if (changed)
        {
            variants.Add(sb.ToString());
        }

        return variants;
    }

    /// <summary>
    /// True when the char at <paramref name="i"/> is a single consonant (not already doubled,
    /// not preceded/followed by another consonant) sitting between two vowels — the position
    /// where Italian-locale ASR most often inserts a doubled consonant.
    /// </summary>
    private static bool IsDoubledCandidate(char[] chars, int i)
    {
        char c = char.ToLowerInvariant(chars[i]);
        if (IsVowel(c))
        {
            return false;
        }

        // Only plain Latin consonant letters (skip digraphs/diacritics).
        if (c < 'a' || c > 'z')
        {
            return false;
        }

        // Must be intervocalic: a vowel immediately before and after.
        bool prevVowel = i > 0 && IsVowel(char.ToLowerInvariant(chars[i - 1]));
        bool nextVowel = i + 1 < chars.Length && IsVowel(char.ToLowerInvariant(chars[i + 1]));
        if (!prevVowel || !nextVowel)
        {
            return false;
        }

        // Not already doubled (don't triple an existing double).
        bool alreadyDoubledNext = i + 1 < chars.Length && char.ToLowerInvariant(chars[i + 1]) == c;
        bool alreadyDoubledPrev = i > 0 && char.ToLowerInvariant(chars[i - 1]) == c;
        return !alreadyDoubledNext && !alreadyDoubledPrev;
    }

    /// <summary>
    /// Adds each variant not already present (case-insensitive) into
    /// <paramref name="results"/>: the one dedup-append idiom shared by the
    /// coverage-variant families and the JF-684 partial-name synonym append.
    /// </summary>
    internal static void AppendDistinct(List<string> results, IEnumerable<string> variants)
    {
        foreach (string variant in variants)
        {
            if (!results.Contains(variant, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(variant);
            }
        }
    }

    /// <summary>
    /// Adds each consonant-doubled coverage variant of <paramref name="source"/> into
    /// <paramref name="results"/>, skipping case-insensitive duplicates and empty input.
    /// This is the append-or-skip companion to <see cref="GetRomanceConsonantVariants"/>,
    /// shared by all four Romance generators so the dedup+guard logic lives once.
    /// </summary>
    internal static void AddConsonantVariants(List<string> results, string source)
    {
        if (string.IsNullOrEmpty(source))
        {
            return;
        }

        AppendDistinct(results, GetRomanceConsonantVariants(source));
    }

    private static bool IsVowel(char c) =>
        c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u' || c == 'è' || c == 'é' || c == 'à' || c == 'ì' || c == 'ò' || c == 'ù';

    // --- JF-379: velar-stop (c/k/ck/q) substitution family ---
    // Live evidence (2026-07-25, it-IT Echo): "Koop" heard as BOTH "cup" and "coop".
    // Romance-L1 speakers render foreign /k/ unpredictably across c/k/ck/q, and the
    // "oo" vowel drifts to /o/ and /u/. Same coverage goal as the doubling rules:
    // emit the plausible ASR outputs; entity resolution needs one hit.
    // Wired into ItalianPhoneticSynonyms ONLY for now: the device evidence is it-IT,
    // and QuGlide's /kw/ spelling is Italian orthography (Spanish writes /kw/ as "cu"
    // and allows no bare q; Portuguese splits qu/c by vowel) - those locales need
    // localized glide rules before wiring. Pan-Romance rollout belongs to JF-379's
    // staged generative plan, not a mirrored call site.

    /// <summary>
    /// Returns velar-stop coverage variants of a name: for each word containing a
    /// velar stop (k, q, or a HARD c - one not followed by e/i/y, where c reads /s/),
    /// the consonant swaps (ck collapses to c and k; k/c/q interchange) plus the
    /// "oo" vowel drifts (oo to o, oo to u) composed with the c-form, plus the
    /// Italian "qu" (/kw/) glide form. "Koop" yields Coop, Cup, Cop, Qoop, Quop.
    /// Each variant is the WHOLE name with only that word changed ("Simon Back" ->
    /// "Simon Bac", never a bare "Bac"); names with no velar stop yield nothing.
    /// </summary>
    /// <param name="name">The transformed (or original) name.</param>
    /// <returns>Variants covering the Romance-L1 /k/ transcription drift.</returns>
    internal static List<string> GetVelarStopVariants(string name)
    {
        var variants = new List<string>();
        if (string.IsNullOrWhiteSpace(name))
        {
            return variants;
        }

        // No IndexOfAny(VelarStopLetters) pre-filter here: WholeNameVariants already
        // rejects every name this check would, so the filter was a second source of
        // truth for "has a velar" (round-2 simplification).
        AppendDistinct(variants, WholeNameVariants(name, WordHasVelarStop, VelarStopWordVariants));

        return variants;
    }

    /// <summary>
    /// The ONE whole-name variant splice shared by the per-word coverage families
    /// (JF-379 velar, JF-916 h-drop): splits <paramref name="name"/> on spaces and, for
    /// each word <paramref name="qualifies"/> accepts, yields the whole name with that
    /// word replaced by each of <paramref name="transform"/>'s variants. Each iteration
    /// rewrites a DIFFERENT word, so the caller's yielded variants are distinct by
    /// construction; dedup against prior arms stays the caller's AppendDistinct job.
    /// </summary>
    private static IEnumerable<string> WholeNameVariants(
        string name,
        Func<string, bool> qualifies,
        Func<string, IEnumerable<string>> transform)
    {
        string[] words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int w = 0; w < words.Length; w++)
        {
            if (!qualifies(words[w]))
            {
                continue;
            }

            foreach (string variant in transform(words[w]))
            {
                var rebuilt = (string[])words.Clone();
                rebuilt[w] = variant;
                yield return string.Join(' ', rebuilt);
            }
        }
    }

    /// <summary>True when the word contains a velar-stop letter (see <see cref="IsVelarStopAt"/>).</summary>
    private static bool WordHasVelarStop(string word)
    {
        for (int i = 0; i < word.Length; i++)
        {
            if (IsVelarStopAt(word, i))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the letter at <paramref name="i"/> is a velar-stop drift site: k or q, or a hard c (<see cref="IsHardCAt"/>).</summary>
    private static bool IsVelarStopAt(string word, int i)
    {
        char c = char.ToLowerInvariant(word[i]);
        return c == 'k' || c == 'q' || (c == 'c' && IsHardCAt(word, i));
    }

    /// <summary>
    /// True when the c at <paramref name="i"/> reads /k/: NOT before e/i/y (soft c, /s/)
    /// and NOT before h. The "ch" digraph is excluded both ways - Italian "ch" is the
    /// NATIVE /k/ spelling before front vowels ("che"/"chi", so Italian-origin names
    /// like "Bianchi" must not drift), and English "ch" reads /tʃ/ - either way it is
    /// not a foreign /k/ drift site.
    /// </summary>
    private static bool IsHardCAt(string word, int i)
        => i + 1 >= word.Length
           || !(char.ToLowerInvariant(word[i + 1]) is 'e' or 'i' or 'y' or 'h');

    /// <summary>
    /// The per-word variant set, ordered by ASR attestation: the c-form first (the
    /// "coop" capture), then its oo-drifts ("cup", "cop"), then the q-form with its
    /// /kw/ glide ("Qoop"/"Quop" - Italian spells /kw/ as "qu", so /k/ before a
    /// rounded vowel can land there), then the ck collapse. The k-form itself is
    /// the input word and is not re-emitted.
    /// </summary>
    private static IEnumerable<string> VelarStopWordVariants(string word)
    {
        string cForm = SwapVelarStops(word, 'c');
        if (!string.Equals(cForm, word, StringComparison.OrdinalIgnoreCase))
        {
            yield return cForm;
            yield return DriftOo(cForm, 'u');
            yield return DriftOo(cForm, 'o');
        }

        string qForm = SwapVelarStops(word, 'q');
        if (!string.Equals(qForm, word, StringComparison.OrdinalIgnoreCase))
        {
            yield return qForm;
            yield return QuGlide(qForm);
        }

        // ck collapses to a single stop: Back -> Bac / Bak.
        string lower = word.ToLowerInvariant();
        int ck = lower.IndexOf("ck", StringComparison.Ordinal);
        if (ck >= 0)
        {
            yield return word.Remove(ck + 1, 1);
            yield return word.Remove(ck, 1);
        }
    }

    /// <summary>Replaces every velar-stop letter (k, q, hard c, and both halves of ck) with <paramref name="target"/>.</summary>
    private static string SwapVelarStops(string word, char target)
    {
        var chars = word.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = char.ToLowerInvariant(chars[i]);
            bool velar = IsVelarStopAt(word, i);
            if (velar)
            {
                chars[i] = char.IsUpper(chars[i]) ? char.ToUpperInvariant(target) : target;
            }
        }

        return new string(chars);
    }

    /// <summary>
    /// The Italian "qu" (/kw/) glide form of a q-form word: the vowel run after the
    /// q keeps only its first vowel, preceded by the u glide ("Qoop" -> "Quop").
    /// Returns the input unchanged when the q is not followed by a vowel (deduped
    /// away by the caller).
    /// </summary>
    private static string QuGlide(string qForm)
    {
        string lower = qForm.ToLowerInvariant();
        int q = lower.IndexOf('q');
        if (q < 0 || q + 1 >= qForm.Length || !IsVowel(lower[q + 1]))
        {
            return qForm;
        }

        int runEnd = q + 1;
        while (runEnd + 1 < qForm.Length && IsVowel(lower[runEnd + 1]))
        {
            runEnd++;
        }

        // A q already followed by "u" carries the glide already (Italian "qu"):
        // nothing to insert - "Qure"/"Quba" must not become "Quure"/"Quuba".
        if (lower[q + 1] == 'u')
        {
            return qForm;
        }

        // Keep the run's FIRST vowel after the inserted glide: "Qoop" -> "Quop",
        // "Qoughing" -> "Quoghing".
        return qForm[..(q + 1)] + 'u' + qForm[q + 1] + qForm[(runEnd + 1)..];
    }

    /// <summary>Replaces every "oo" cluster with the single given vowel (the cup/cop drift).</summary>
    private static string DriftOo(string word, char vowel)
    {
        var result = new char[word.Length];
        int writePos = 0;
        for (int i = 0; i < word.Length; i++)
        {
            if (i + 1 < word.Length
                && char.ToLowerInvariant(word[i]) == 'o'
                && char.ToLowerInvariant(word[i + 1]) == 'o')
            {
                result[writePos++] = char.IsUpper(word[i]) ? char.ToUpperInvariant(vowel) : vowel;
                i++;
            }
            else
            {
                result[writePos++] = word[i];
            }
        }

        return new string(result, 0, writePos);
    }

    /// <summary>
    /// The append-or-skip companion to <see cref="GetVelarStopVariants"/>, mirroring
    /// <see cref="AddConsonantVariants"/>: adds each variant not already present.
    /// </summary>
    internal static void AddVelarStopVariants(List<string> results, string source)
        => AppendDistinct(results, GetVelarStopVariants(source));

    // --- JF-916: English word-final silent-h drop ---
    // Live evidence (2026-10-20, it-IT): "mettere musica di nora jones" (the h-dropped
    // spelling of "Norah Jones") selected NO intent (the JF-684 catalog selection gate;
    // a spoken value matching no catalog value or synonym suppresses intent selection)
    // entirely. Italian has no /h/ phoneme, so a word-FINAL written h after a vowel is
    // not heard: "Norah" is transcribed "Nora", "Sarah" as "Sara". Each variant is the
    // WHOLE name with only that word changed ("Norah Jones" -> "Nora Jones", never a
    // bare "Nora"); names with no h-final-vowel word yield nothing.
    // SCOPE: word-final h only. Word-INITIAL h is a different (and already handled)
    // shape: ItalianPhoneticSynonyms.TransformWord strips a leading h inside its own
    // per-word transforms ("Heart" -> "eart"), so it needs no coverage variant here.
    // Wired into ItalianPhoneticSynonyms ONLY: the device evidence is it-IT. The
    // es/fr/pt Romance siblings also lack /h/, but no device capture attests the shape
    // there (the JF-379 pan-Romance deferral discipline: no mirrored call sites on
    // unproven evidence). German and Dutch are deliberately excluded on evidence
    // discipline too (no device capture attests the shape), NOT because their
    // orthography keeps this h: the rule fires on word-FINAL h after a vowel, and
    // German's Dehnungs-h (Kuh, gehen) is silent exactly like Italian's rendering;
    // the "Hannah keeps the initial aspiration" argument covers only word-INITIAL h,
    // a shape this rule does not touch.
    // The "th" digraph is untouched by construction: in "Thom"/"Smith" the h is not
    // word-final after a vowel (it is internal, or preceded by a consonant), and "th"
    // is a real phoneme with its own transform (th -> t).

    /// <summary>
    /// Returns h-drop coverage variants of a name: for each word ENDING in 'h' preceded
    /// by a vowel, the same name with that word's trailing h removed. "Norah Jones"
    /// yields ["Nora Jones"]; "Smith", "Thom" and h-less names yield nothing.
    /// </summary>
    /// <param name="name">The transformed (or original) name.</param>
    /// <returns>Variants covering the Italian-locale silent word-final h.</returns>
    internal static List<string> GetSilentHDropVariants(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return new List<string>();
        }

        return WholeNameVariants(
            name,
            WordEndsInVowelPlusH,
            word => new[] { word[..^1] }).ToList();
    }

    /// <summary>True when the word ends in 'h' (either case) preceded by a vowel.</summary>
    private static bool WordEndsInVowelPlusH(string word)
        => word.Length > 2
           && char.ToLowerInvariant(word[^1]) == 'h'
           && IsVowel(char.ToLowerInvariant(word[^2]));

    /// <summary>
    /// The append-or-skip companion to <see cref="GetSilentHDropVariants"/>, budget-
    /// bounded unlike <see cref="AddVelarStopVariants"/>: the rule emits one variant
    /// per qualifying word, so the append stops the moment the cap is reached instead
    /// of appending past it and letting the exit CappedDistinct truncate whichever
    /// family appended last (code-review round 3 F1: a whole-block pre-check cannot
    /// bound a multi-word append; this loop can).
    /// </summary>
    internal static void AddSilentHDropVariants(List<string> results, string source)
    {
        foreach (string variant in GetSilentHDropVariants(source))
        {
            if (results.Count >= PerNameVariantCap)
            {
                return;
            }

            AppendDistinct(results, new[] { variant });
        }
    }
}
