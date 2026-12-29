using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AlexaSkill.Alexa;

/// <summary>
/// Read surface of the in-memory genre vocabulary index (JF-997, the third
/// background-warmed index after <see cref="IArtistIndex"/> and
/// <see cref="ISongNgramIndex"/>): the genre names a constructive miss
/// suggestion may speak, and the JF-1033 spoken-genre resolution, both read
/// from pure in-memory state so the miss path issues zero new library queries
/// for the vocabulary itself. The consumers are PlayByGenreIntentHandler's miss
/// tail (an ENRICHMENT-ONLY read that catches the warming refusal and degrades
/// to the plain Tell, the MediaInfo precedent) and its JF-1033 normalized
/// resolution tier (a miss-path rescue that catches the refusal the same way);
/// the readiness members exist so <see cref="Util.IndexWarmingGate"/> and the
/// tests can classify this index exactly like its two siblings.
/// </summary>
public interface IGenreVocabularyIndex
{
    /// <summary>
    /// Whether the index has been loaded and is ready for reads.
    /// </summary>
    bool IsReady { get; }

    /// <summary>
    /// Whether the index gave up after repeated failed loads: treat as absent
    /// (reads return no suggestion) rather than warming.
    /// </summary>
    bool IsDisabled { get; }

    /// <summary>
    /// The constructive-miss suggestion: up to three audio-genre names picked
    /// by the SuggestNames picker on <see cref="Cache.GenreVocabulary"/> over
    /// the indexed candidates. GLOBAL by design (genre rows carry no top parent
    /// in Jellyfin's layout, so a library-scope filter would empty the
    /// vocabulary for every scoped user; the retry query still enforces
    /// access). Memory-only. Throws
    /// <see cref="Exceptions.SkillWarmingUpException"/> while the index is
    /// present but still loading, so an enrichment-only caller can degrade
    /// instead of silently reading warming state as "no suggestions".
    /// </summary>
    /// <returns>The joined suggestion names, or null when nothing survives the filters.</returns>
    string? SuggestGenreNames();

    /// <summary>
    /// JF-1033: resolves a spoken genre value against the warmed vocabulary and
    /// returns the RAW library tag strings the caller should hand the exact
    /// Genres query. The spoken value and every tag component are normalized
    /// (<see cref="GenreTagNormalization"/>: compound split on ';', lowercase,
    /// hyphens and whitespace collapsed, '&amp;' to 'and', junk tags dropped)
    /// and matched through <see cref="FuzzyMatcher.RankMatches"/>, the ranking
    /// entry the JF-1029 measurement requires (the canonical
    /// FindBestMatchWithScore measured 31/59, BELOW the exact match's 38,
    /// because its containment early exit lets longer containing tags steal
    /// exact matches; the ranking entry measured 52/59). The winner maps back
    /// to every raw tag carrying the winning component, because the
    /// server-side Genres filter matches ANY of the query's tags (source-verified
    /// at Jellyfin v10.11.8 and on the 12.x line's BaseItemRepository.TranslateQuery)
    /// and only the library's own spelling replays. GLOBAL
    /// like the suggestion read; the re-query still enforces library access.
    /// Throws <see cref="Exceptions.SkillWarmingUpException"/> while the index
    /// is present but still loading; the one caller is a miss-path rescue tier
    /// and catches the refusal (the enrichment precedent).
    /// </summary>
    /// <param name="spokenGenre">The genre query text as the caller built it (raw or ER canonical).</param>
    /// <param name="threshold">The minimum FuzzyMatcher score (the caller resolves FuzzyMatcher.GetDefaultThreshold for its user).</param>
    /// <returns>The raw library tags to query, or null when no candidate reaches the threshold (or the index is disabled or its vocabulary empty).</returns>
    IReadOnlyList<string>? ResolveGenreTags(string spokenGenre, int threshold);
}
