using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cache;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa;

/// <summary>
/// Background service that maintains an in-memory index of the library's genre
/// vocabulary for the constructive genre-miss suggestion (JF-997 option C: the
/// third <see cref="DebouncedLibraryIndexService{TSnapshot}"/> derivation, after
/// ArtistIndexService and SongNgramIndexService; the lifecycle is the base's, never
/// a copy). The JF-994 suggestion arm read the JF-643 kana tier's
/// <see cref="GenreVocabularyCache"/>, whose only producer sits behind
/// ResolveKanaGenreTagAsync's kana gate, so on every non-kana household the miss
/// tail never had vocabulary in hand and the GenreSuggestions sentence never spoke;
/// this index warms the same vocabulary server-wide at startup, so the miss tail
/// reads pure in-memory data with zero post-miss queries (the JF-994 constraint)
/// in every household. The kana tier itself is untouched and keeps its
/// request-scoped cache: this index serves the suggestion read and the JF-1033
/// spoken-genre resolution (the normalized match universe and the map back to
/// the raw tags, derived from the same candidates at publish).
/// <para>
/// Scope shape: the load is server-wide (both genre item kinds, the shared
/// <see cref="SearchService.MaxGenreVocabulary"/> bound, name-deduplicated like
/// the kana tier's build) with each candidate's top parent resolved into the
/// snapshot map; the per-request library scope is applied at READ time through
/// the base's FilterByLibraryScope, the same approximation the artist index makes
/// for its user-scoped queries. Genre items are items-by-name in Jellyfin
/// (TopParentId NULL in the metadata layout), so a parentless genre self-maps and
/// reaches only unrestricted readers, mirroring what the kana tier's
/// TopParentIds-filtered vocabulary query returns for restricted users.
/// </para>
/// </summary>
public class GenreVocabularyIndexService : DebouncedLibraryIndexService<GenreVocabularyIndexSnapshot>, IGenreVocabularyIndex
{
    /// <inheritdoc />
    protected override string IndexName => "genre vocabulary";

    /// <inheritdoc />
    // Genre and MusicGenre are the index's own rows. Audio too: a scan that
    // introduces a NEW genre tag persists the audio items first, and whether the
    // genre item itself raises an ItemAdded event is a Jellyfin implementation
    // detail this filter must not lean on, so the audio event is the reliable
    // refresh trigger (the song n-gram index already refreshes on every Audio
    // change; the 5s debounce plus the 30s max-pending cap keep this reload,
    // bounded by MaxGenreVocabulary rows, cheap either way).
    protected override bool ShouldRefreshOn(ItemChangeEventArgs eventArgs) => eventArgs.Item is Genre or MusicGenre or Audio;

    /// <summary>
    /// Initializes a new instance of the <see cref="GenreVocabularyIndexService"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager for the load query and change events.</param>
    /// <param name="logger">Logger instance.</param>
    public GenreVocabularyIndexService(ILibraryManager libraryManager, ILogger<GenreVocabularyIndexService> logger)
        : base(GenreVocabularyIndexSnapshot.Empty, libraryManager, logger)
    {
    }

    /// <inheritdoc />
    public string? SuggestGenreNames()
    {
        // Layer-2 choke point (see IndexWarmingGate): a present-but-cold index throws
        // so no caller can silently treat warming as "no suggestions". The ONE caller
        // is enrichment-only and catches the refusal (the MediaInfo precedent); a
        // DISABLED index degrades instead: null suggestion, plain Tell.
        IndexWarmingGate.EnsureReady(this);

        if (!IsReady)
        {
            return null;
        }

        // The suggestion is GLOBAL by design (2026-12-01 code-review decision,
        // production-verified: 359/359 genre rows carry NO TopParentId, so any
        // library-scope filter would drop every candidate for every user with a
        // configured scope and kill the feature again, the exact JF-997 class;
        // the same fail-closed shape exists in the kana tier's TopParentIds
        // query). The leak is names only: the retry query still enforces the
        // user's library access.
        return Cache.GenreVocabulary.SuggestNames(CurrentSnapshot.Candidates);
    }

    /// <inheritdoc />
    public IReadOnlyList<string>? ResolveGenreTags(string spokenGenre, int threshold)
    {
        // Layer-2 choke point, the same contract as SuggestGenreNames: a
        // present-but-cold index THROWS so no caller can silently read warming
        // state as "no resolution". The ONE caller is the PlayByGenre miss-path
        // rescue tier, which catches the refusal and degrades to the artist
        // fallback and the plain Tell (the enrichment precedent); a DISABLED
        // index degrades instead: null, treat-as-absent.
        IndexWarmingGate.EnsureReady(this);

        if (!IsReady)
        {
            return null;
        }

        // Pin one snapshot (JF-432): the universe and the map come from the same
        // published state, never a torn old/new mix.
        GenreVocabularyIndexSnapshot snapshot = CurrentSnapshot;
        if (snapshot.Resolution.Universe.Count == 0)
        {
            return null;
        }

        // The RANKING entry is the measured requirement (JF-1029): the canonical
        // FindBestMatchWithScore measured 31/59, BELOW the exact match's 38,
        // because its containment early exit lets longer containing tags
        // ('alternative pop' for 'pop') and, through the JF-342 exemption, short
        // contained tags ('rock' for 'alt rock') steal exact matches. The ranking
        // entry measured 52/59 on the same universe (its band and tie-break
        // differences flip zero phrases there).
        string normalizedQuery = GenreTagNormalization.NormalizeGenre(spokenGenre);
        List<string> ranked = FuzzyMatcher.RankMatches(normalizedQuery, snapshot.Resolution.Universe, static t => t, threshold);
        if (ranked.Count == 0)
        {
            return null;
        }

        // Every universe entry is built FROM a raw tag, so a miss here is
        // structurally impossible; the TryGetValue fail-closed to null is the
        // defensive shape only.
        return snapshot.Resolution.QueryTagsByNormalizedTag.TryGetValue(ranked[0], out IReadOnlyList<string>? tags)
            ? tags
            : null;
    }

    /// <inheritdoc />
    protected override async Task LoadAsync(CancellationToken cancellationToken)
    {
        // MusicGenre ONLY (2026-12-01 code-review fix, production-verified: the
        // audio-side tags are MusicGenre rows and the video-side ones are plain
        // Genre rows; loading both let the shortest-name picker speak video-only
        // tags the audio-filtered retry can never play). The shared
        // MaxGenreVocabulary bound is the kana tier's own.
        var query = new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.MusicGenre },
            Limit = SearchService.MaxGenreVocabulary,
            // All fields (QueryAllItemsAsync's DtoOptions(true)): the top-parent walk
            // below needs ParentId, which the kana tier's lighter DtoOptions(false)
            // does not guarantee hydrated.
            DtoOptions = new DtoOptions(true)
        };

        IReadOnlyList<BaseItem> genres = await Task.Run(() => LibraryManager.GetItemList(query), cancellationToken).ConfigureAwait(false);

        // Deduplicate by name (Genre + MusicGenre twins) exactly like the kana tier's
        // build, and resolve each candidate's library scope through the shared
        // per-load chain memo.
        var topParentMap = new Dictionary<Guid, Guid>(genres.Count);
        var chainMemo = new Dictionary<Guid, Guid>();
        var candidates = new List<BaseItem>(genres.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (BaseItem genre in genres)
        {
            if (string.IsNullOrEmpty(genre.Name) || !seen.Add(genre.Name))
            {
                continue;
            }

            candidates.Add(genre);
            topParentMap[genre.Id] = ResolveTopParentIdMemoized(genre, chainMemo);
        }

        // One publish: candidates and the parent map land together (JF-432); the
        // snapshot constructor freezes the loader's locals (JF-448, review F5)
        Publish(new GenreVocabularyIndexSnapshot(candidates, topParentMap));

        Logger.LogInformation("Genre vocabulary index {Action}: {Count} genre tags",
            candidates.Count > 0 ? "loaded" : "initialized (empty library)",
            candidates.Count);
    }
}
