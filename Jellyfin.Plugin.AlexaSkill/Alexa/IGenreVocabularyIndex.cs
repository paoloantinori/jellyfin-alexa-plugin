using System;

namespace Jellyfin.Plugin.AlexaSkill.Alexa;

/// <summary>
/// Read surface of the in-memory genre vocabulary index (JF-997, the third
/// background-warmed index after <see cref="IArtistIndex"/> and
/// <see cref="ISongNgramIndex"/>): the genre names a constructive miss
/// suggestion may speak, read from pure in-memory state so the miss path issues
/// zero new library queries. The one consumer is PlayByGenreIntentHandler's
/// miss tail, an ENRICHMENT-ONLY caller that catches the warming refusal and
/// degrades to the plain Tell (the MediaInfo precedent); the readiness members
/// exist so <see cref="Util.IndexWarmingGate"/> and the tests can classify this
/// index exactly like its two siblings.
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
}
