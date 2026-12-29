using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.AlexaSkill.Alexa;

/// <summary>
/// Immutable, atomically published state of <see cref="GenreVocabularyIndexService"/>
/// (the JF-432 single-snapshot invariant, same shape as the artist and song n-gram
/// snapshots): the deduplicated genre-tag candidates, the item-id to top-parent
/// map the per-request library-scope filter reads, and the JF-1033 normalized
/// resolution table the spoken-genre resolution reads. Frozen at construction
/// (JF-448, review F5): both collections are defensively copied from the loader's
/// build locals, so the loader cannot mutate a published snapshot afterwards.
/// </summary>
public sealed record GenreVocabularyIndexSnapshot
{
    /// <summary>
    /// The deduplicated genre-tag candidates (Genre and MusicGenre twins collapsed
    /// by name, the same dedup the kana tier's vocabulary build applies).
    /// </summary>
    public IReadOnlyList<BaseItem> Candidates { get; }

    /// <summary>Genre item ID to top-level library folder ID (frozen).</summary>
    public IReadOnlyDictionary<Guid, Guid> TopParentMap { get; }

    /// <summary>
    /// The JF-1033 normalized resolution table (match universe plus the map back to
    /// the raw tags the Genres filter replays), derived INSIDE the constructor from
    /// the same frozen candidates so a snapshot can never exist without its table
    /// and the two can never drift.
    /// </summary>
    public GenreTagResolutionTable Resolution { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="GenreVocabularyIndexSnapshot"/> class,
    /// freezing the loader's build locals into the published state.
    /// </summary>
    /// <param name="candidates">The deduplicated genre-tag candidates, as built.</param>
    /// <param name="topParentMap">Genre item ID to top-level library folder ID, as built.</param>
    internal GenreVocabularyIndexSnapshot(IEnumerable<BaseItem> candidates, IReadOnlyDictionary<Guid, Guid> topParentMap)
    {
        Candidates = candidates.ToArray();
        TopParentMap = topParentMap.ToFrozenDictionary();
        Resolution = GenreTagNormalization.BuildResolutionTable(Candidates.Select(c => c.Name));
    }

    /// <summary>The pre-load state: read paths see empty data until the first publish.</summary>
    public static GenreVocabularyIndexSnapshot Empty { get; } = new([], new Dictionary<Guid, Guid>());
}
