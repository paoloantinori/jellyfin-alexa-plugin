#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.DynamicEntities;

/// <summary>
/// Builds dynamic entity payloads from a user's Jellyfin library.
/// Artists are sourced from the in-memory <see cref="IArtistIndex"/> when available,
/// falling back to database queries. Albums are always queried from the database.
/// Injected into the Alexa NLU session via <c>Dialog.UpdateDynamicEntities</c>.
/// <para>
/// The full Build output is cached with a 2-minute TTL to avoid repeated DB queries
/// on every LaunchRequest/new session. The cache is invalidated automatically when
/// library items are added or removed.
/// </para>
/// </summary>
public class DynamicEntityBuilder : IDisposable
{
    private const int MaxTotalValueCount = 90;
    private const int DbQueryLimit = 55;
    private const int ArtistIndexLimit = 70;
    private const int LastPlayedCount = 5;

    // JF-646 review: the ja kana variants (up to 5 per name) would eat the
    // SHARED dynamic budget (90 total, 85 after the last-played reserve, spent
    // across artists then albums then series then audiobooks at 1+synonyms per
    // value: ~14 kana-enriched artists at cost 6 consume 84 of 85 and the
    // turn-2+ surface silently loses albums/series). The dynamic surface keeps
    // breadth instead: ja values carry the kana-first pair only. The full kana
    // coverage belongs to the catalog upload, which has no shared budget.
    private const int JaDynamicSynonymCap = 2;

    private static readonly TimeSpan LastPlayedCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OutputCacheTtl = TimeSpan.FromMinutes(2);

    // Full-output cache keyed by (userId, locale, includeSeries, includeAudiobooks).
    // Supersedes the per-tier _lastPlayedCache on cache hit since Build() returns early.
    private static readonly ConcurrentDictionary<OutputCacheKey, (DynamicEntitiesDirective Directive, DateTime ExpiresAt)> _outputCache = new();

    // Expired entries evicted lazily on cache miss. Keyed by (userId, locale):
    // the artist entries carry the musician slot type name, which became
    // locale-dependent with JF-415 (JellyfinArtist vs the AMAZON.Musician
    // built-in); a locale-less key would hand it-IT-cached values to a de-DE
    // session on the wrong type.
    private readonly ConcurrentDictionary<(Guid UserId, string Locale), (List<LastPlayedSlotValue> Values, DateTime ExpiresAt)> _lastPlayedCache = new();

    // The bound-library id is a cache-key dimension (review round 2): the device
    // binding changes the effective scope for the SAME user, so a key without it
    // serves a bound device whatever scope was first cached (unrestricted
    // included) for the TTL. Null = unbound (the vast majority of requests and
    // every legacy key shape).
    private readonly record struct OutputCacheKey(Guid UserId, string Locale, bool IncludeSeries, bool IncludeAudiobooks, string? BoundLibraryId);

    private static readonly Dictionary<CatalogType, string> SlotTypeNames = CatalogSlotTypes.Names;

    private static readonly HashSet<string> TvIntents = new(StringComparer.Ordinal)
    {
        IntentNames.PlayEpisode,
        IntentNames.PlayNextEpisode,
        IntentNames.PlayVideo,
        // JF-874: the catalog-backed wrapper twin is a video intent by
        // construction (same handler, same media), so a wrapper arriving inside
        // the 30s continuing-session window keeps the series-vocabulary push.
        IntentNames.PlayMovie,
        IntentNames.ContinueWatching,
        IntentNames.SearchMedia,
        IntentNames.InProgressMediaList
    };

    private static readonly HashSet<string> BookIntents = new(StringComparer.Ordinal)
    {
        IntentNames.PlayBook,
        IntentNames.GoToChapter
    };

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IArtistIndex? _artistIndex;
    private readonly ILogger<DynamicEntityBuilder> _logger;
    private bool _disposed;

    public DynamicEntityBuilder(
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILogger<DynamicEntityBuilder> logger,
        IArtistIndex? artistIndex = null)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _logger = logger;
        _artistIndex = artistIndex;

        _libraryManager.ItemAdded += OnLibraryChanged;
        _libraryManager.ItemRemoved += OnLibraryChanged;
    }

    /// <summary>
    /// Builds a <c>Dialog.UpdateDynamicEntities</c> directive for a new session.
    /// Includes artists, albums, and last-played items.
    /// </summary>
    public virtual DynamicEntitiesDirective? Build(
        Guid jellyfinUserId,
        string locale,
        Func<Guid[]?>? resolveScope,
        CancellationToken cancellationToken)
    {
        return Build(jellyfinUserId, locale, resolveScope, includeSeries: false, includeAudiobooks: false, cancellationToken);
    }

    /// <summary>
    /// Builds a <c>Dialog.UpdateDynamicEntities</c> directive from the user's library.
    /// Optionally includes series or audiobook entities based on conversation context.
    /// Always reserves 5 slots for last-played items.
    /// Results are cached for 2 minutes; cache is invalidated on library changes.
    /// The library scope arrives as a resolver invoked ONLY after the output-cache
    /// check misses, so cache hits pay no scope resolution (code-review round 2
    /// item 4). Inside the miss branch the resolver's result must be the FULLY
    /// RESOLVED scope (<see cref="LibraryFilter.ResolveForUser"/>, physical unioned
    /// with CollectionFolder ids; null = unrestricted), never raw collection-folder
    /// ids (JF-456).
    /// </summary>
    public virtual DynamicEntitiesDirective? Build(
        Guid jellyfinUserId,
        string locale,
        Func<Guid[]?>? resolveScope,
        bool includeSeries,
        bool includeAudiobooks,
        CancellationToken cancellationToken,
        string? boundLibraryId = null)
    {
        var cacheKey = new OutputCacheKey(jellyfinUserId, locale, includeSeries, includeAudiobooks, boundLibraryId);
        if (_outputCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
        {
            _logger.LogDebug("Dynamic entities cache hit for user {UserId}", jellyfinUserId);
            return cached.Directive;
        }

        Guid[]? topParentIds = resolveScope?.Invoke();

        EvictExpiredOutputCacheEntries();

        var user = _userManager.GetUserById(jellyfinUserId);
        if (user == null)
        {
            _logger.LogDebug("User {UserId} not found for dynamic entities", jellyfinUserId);
            return null;
        }

        var config = Plugin.Instance?.Configuration;
        bool musicEnabled = config?.MusicEnabled != false;
        bool videosEnabled = config?.VideosEnabled != false;
        bool booksEnabled = config?.BooksEnabled != false;

        // JF-415: the musician slot type is locale-dependent (JellyfinArtist on the
        // catalog-backed locales, the AMAZON.Musician built-in elsewhere); the
        // runtime target must match what that locale's model declares.
        string musicianSlotType = CatalogSlotTypes.ResolveMusicianSlotType(locale);

        // JF-826: slot-type names whose vocabulary this locale's saved model draws
        // from the user's live catalog. The directive below carries
        // updateBehavior REPLACE, so pushing any of these names would trade the
        // catalog supplier (full library + seed + phonetic synonyms) for the
        // shared-budget truncation, and catalog values outside the budget stop
        // resolving for the rest of the session (the JF-684 selection-gating
        // risk in-session). Suppression keys on the RESOLVED target names, so
        // the built-in musician locales keep their push and a future
        // ResolveMusicianSlotType flip joins here by construction. Album is
        // deliberately absent: its dynamic target (AMAZON.Album) is not a
        // catalog-wired name in any locale (JF-332). Computed inside the
        // output-cache miss: a directive cached before a sync mints an id can
        // outlive that state by at most the 2-minute TTL.
        var catalogWiredTypes = ResolveCatalogWiredTypeNames(
            config?.GetUserById(jellyfinUserId),
            locale,
            musicianSlotType);
        if (catalogWiredTypes.Count > 0)
        {
            _logger.LogDebug(
                "Dynamic entities: leaving catalog-wired types to the saved model (JF-826): {Types}",
                string.Join(", ", catalogWiredTypes));
        }

        int budget = MaxTotalValueCount;

        // Reserve budget for last-played items (5 slots)
        int baseBudget = budget - LastPlayedCount;

        List<DynamicSlotValue> artistValues = new();
        if (musicEnabled && !catalogWiredTypes.Contains(musicianSlotType))
        {
            if (_artistIndex?.IsReady == true)
            {
                artistValues = BuildArtistValuesFromIndex(topParentIds, locale, ref baseBudget);
            }
            else
            {
                artistValues = BuildSlotValues(user, BaseItemKind.MusicArtist, CatalogType.Artist, locale, topParentIds, ref baseBudget);
            }
        }

        List<DynamicSlotValue> albumValues = new();
        if (musicEnabled)
        {
            albumValues = BuildSlotValues(user, BaseItemKind.MusicAlbum, CatalogType.Album, locale, topParentIds, ref baseBudget);
        }

        List<DynamicSlotValue> seriesValues = new();
        if (includeSeries && videosEnabled && !catalogWiredTypes.Contains(SlotTypeNames[CatalogType.Series]))
        {
            seriesValues = BuildSlotValues(user, BaseItemKind.Series, CatalogType.Series, locale, topParentIds, ref baseBudget);
        }

        List<DynamicSlotValue> audiobookValues = new();
        if (includeAudiobooks && booksEnabled && !catalogWiredTypes.Contains(SlotTypeNames[CatalogType.Audiobook]))
        {
            audiobookValues = BuildSlotValues(user, BaseItemKind.AudioBook, CatalogType.Audiobook, locale, topParentIds, ref baseBudget);
        }

        // Sync budget: whatever base queries didn't use plus the reserved last-played slots
        budget = baseBudget + LastPlayedCount;
        var lastPlayedValues = BuildLastPlayedValues(user, locale, musicianSlotType, catalogWiredTypes, topParentIds, config, ref budget);

        if (artistValues.Count == 0 && albumValues.Count == 0 && seriesValues.Count == 0
            && audiobookValues.Count == 0 && lastPlayedValues.Count == 0)
        {
            _logger.LogDebug("No items found for dynamic entities");
            return null;
        }

        var directive = new DynamicEntitiesDirective();

        AddSlotType(directive, musicianSlotType, artistValues);
        AddSlotType(directive, SlotTypeNames[CatalogType.Album], albumValues);
        AddSlotType(directive, SlotTypeNames[CatalogType.Series], seriesValues);
        AddSlotType(directive, SlotTypeNames[CatalogType.Audiobook], audiobookValues);

        // Merge last-played items into their respective slot types (deduped)
        DistributeLastPlayed(directive, lastPlayedValues);

        _logger.LogDebug(
            "Built dynamic entities: {Artists} artists ({ArtistSource}), {Albums} albums, {Series} series, {Audiobooks} audiobooks, {LastPlayed} last-played ({Used} of {Max} budget)",
            artistValues.Count,
            _artistIndex?.IsReady == true ? "index" : "db",
            albumValues.Count,
            seriesValues.Count,
            audiobookValues.Count,
            lastPlayedValues.Count,
            MaxTotalValueCount - budget,
            MaxTotalValueCount);

        _outputCache[cacheKey] = (directive, DateTime.UtcNow.Add(OutputCacheTtl));
        return directive;
    }

    /// <summary>
    /// Determines whether the given intent name suggests TV/series context.
    /// </summary>
    public static bool IsTvContext(string intentName) => TvIntents.Contains(intentName);

    /// <summary>
    /// Determines whether the given intent name suggests audiobook context.
    /// </summary>
    public static bool IsBookContext(string intentName) => BookIntents.Contains(intentName);

    /// <summary>
    /// JF-826: resolves the slot-type names whose vocabulary this locale's saved
    /// model draws from the user's live catalog, so the dynamic push can leave
    /// them alone (see the call site for why replacing them is the defect).
    /// A type is wired when the user's stored catalog id for it exists (the
    /// sync's per-type write-back) AND the locale can host catalog wiring at all
    /// (the JF-543 ar-SA gate; the ids exist there too because catalogs are
    /// type-scoped, minted by the other locales' sync legs). The musician entry
    /// keys on the RESOLVED target: only the JF-415 catalog-backed locales push
    /// onto JellyfinArtist, the one wired musician name.
    /// Residual, accepted: a deliberately narrowed CatalogSyncLocales leaves the
    /// unlisted locales static-seeded while their type ids still exist, so they
    /// lose the push too; their sessions become consistent with their turn-1
    /// (seed-only) vocabulary instead of turn-2-only library recall. Re-keying
    /// on the sync's resolved locale scope would duplicate
    /// LibrarySyncService.ResolveSyncLocalesAsync's parse in a second owner.
    /// Same class, also accepted: in the window after a raw SMAPI model PUT
    /// stripped the wiring (the documented gotcha; the next sync re-injects),
    /// the ids still suppress the push, so the session runs on the static seed
    /// until the sync heals the model; there is no runtime per-locale,
    /// per-type wiring-present signal to key on instead (the sync ledger is a
    /// build-status row, and nothing may parse ledger text again, JF-721).
    /// Fifth-type obligation: this hand enumeration is one of the per-type edit
    /// sites a new synced CatalogType must touch; adding one without extending
    /// it leaves the new type's catalog vocabulary REPLACE-able again, which is
    /// why CatalogSlotTypesTests's exact-set pin on CatalogSlotTypeNames is
    /// kept loud: it fails on every addition, forcing that edit.
    /// </summary>
    private static HashSet<string> ResolveCatalogWiredTypeNames(
        Jellyfin.Plugin.AlexaSkill.Entities.User? pluginUser,
        string locale,
        string musicianSlotType)
    {
        var wired = new HashSet<string>(StringComparer.Ordinal);
        if (pluginUser == null || !CatalogManager.IsCatalogWiringSupported(locale))
        {
            return wired;
        }

        if (pluginUser.ArtistCatalogId != null
            && musicianSlotType == CatalogSlotTypes.CatalogSlotTypeNames[CatalogType.Artist])
        {
            wired.Add(musicianSlotType);
        }

        if (pluginUser.SeriesCatalogId != null)
        {
            wired.Add(SlotTypeNames[CatalogType.Series]);
        }

        if (pluginUser.AudiobookCatalogId != null)
        {
            wired.Add(SlotTypeNames[CatalogType.Audiobook]);
        }

        return wired;
    }

    /// <summary>
    /// Clears the full-output cache. Called automatically when library items are added or removed.
    /// Can also be called manually to force a refresh.
    /// </summary>
    public void InvalidateCache() => _outputCache.Clear();

    /// <summary>
    /// Evicts expired entries from the output cache. Called on cache miss to keep the dictionary bounded.
    /// </summary>
    private static void EvictExpiredOutputCacheEntries()
    {
        foreach (var kvp in _outputCache)
        {
            if (kvp.Value.ExpiresAt <= DateTime.UtcNow)
            {
                _outputCache.TryRemove(kvp.Key, out _);
            }
        }
    }

    private void OnLibraryChanged(object? sender, ItemChangeEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _outputCache.Clear();
        _lastPlayedCache.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _libraryManager.ItemAdded -= OnLibraryChanged;
        _libraryManager.ItemRemoved -= OnLibraryChanged;
        _disposed = true;
    }

    private static DynamicSlotType GetOrAddSlotType(DynamicEntitiesDirective directive, string slotTypeName)
    {
        var existing = directive.Types.FirstOrDefault(t => t.Name == slotTypeName);
        if (existing != null)
        {
            return existing;
        }

        var newType = new DynamicSlotType { Name = slotTypeName, Values = new List<DynamicSlotValue>() };
        directive.Types.Add(newType);
        return newType;
    }

    private static void AddSlotType(DynamicEntitiesDirective directive, string slotTypeName, List<DynamicSlotValue> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        GetOrAddSlotType(directive, slotTypeName).Values.AddRange(values);
    }

    private static void DistributeLastPlayed(DynamicEntitiesDirective directive, List<LastPlayedSlotValue> lastPlayedValues)
    {
        foreach (var lpv in lastPlayedValues)
        {
            var slotValue = new DynamicSlotValue
            {
                Id = lpv.Id,
                Name = new DynamicSlotValueName { Value = lpv.DisplayName }
            };

            var slotType = GetOrAddSlotType(directive, lpv.SlotTypeName);
            if (!slotType.Values.Any(v => v.Id == slotValue.Id))
            {
                slotType.Values.Add(slotValue);
            }
        }
    }

    private List<LastPlayedSlotValue> BuildLastPlayedValues(
        Jellyfin.Database.Implementations.Entities.User user,
        string locale,
        string musicianSlotType,
        HashSet<string> catalogWiredTypes,
        Guid[]? topParentIds,
        PluginConfiguration? config,
        ref int budget)
    {
        if (_lastPlayedCache.TryGetValue((user.Id, locale), out var cached) && cached.ExpiresAt > DateTime.UtcNow)
        {
            budget -= Math.Min(cached.Values.Count, budget);
            return cached.Values;
        }

        // Evict expired entries on cache miss
        foreach (var kvp in _lastPlayedCache)
        {
            if (kvp.Value.ExpiresAt <= DateTime.UtcNow)
            {
                _lastPlayedCache.TryRemove(kvp.Key, out _);
            }
        }

        var itemTypes = new List<BaseItemKind>();
        if (config?.MusicEnabled != false)
        {
            itemTypes.Add(BaseItemKind.Audio);
        }

        if (config?.VideosEnabled != false)
        {
            itemTypes.Add(BaseItemKind.Movie);
            itemTypes.Add(BaseItemKind.Episode);
        }

        if (config?.BooksEnabled != false)
        {
            itemTypes.Add(BaseItemKind.AudioBook);
        }

        if (itemTypes.Count == 0)
        {
            return new List<LastPlayedSlotValue>();
        }

        var query = new InternalItemsQuery
        {
            User = user,
            Recursive = true,
            IncludeItemTypes = itemTypes.ToArray(),
            OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
            Limit = 15,
            DtoOptions = new DtoOptions(true)
        };

        if (topParentIds != null)
        {
            query.TopParentIds = topParentIds;
        }

        IReadOnlyList<BaseItem> recentItems = _libraryManager.GetItemList(query) ?? Array.Empty<BaseItem>();
        var values = new List<LastPlayedSlotValue>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (BaseItem item in recentItems)
        {
            if (values.Count >= LastPlayedCount || budget <= 0)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(item.Name))
            {
                continue;
            }

            var (slotTypeName, catalogType) = GetSlotTypeForItem(item, musicianSlotType);
            if (slotTypeName == null)
            {
                continue;
            }

            // JF-826: a wired type's recent item must neither push nor consume a
            // slot, name, or budget, or wired-type recency crowds pushable
            // recency out of the same query window (the 5 audiobooks then the
            // one song shape). Skipped BEFORE the seenNames dedup: a discarded
            // wired item's name must not block a pushable same-name item.
            if (catalogWiredTypes.Contains(slotTypeName))
            {
                continue;
            }

            // Deduplicate by name to avoid "Song X" appearing twice
            if (!seenNames.Add(item.Name))
            {
                continue;
            }

            // Issue #41: the PREPARED display name gates the entry (a name that
            // sanitizes to empty was only rejected characters); DistributeLastPlayed
            // pushes this verbatim into the dynamic entities, where an empty value
            // bricks the response exactly like the raw '*'.
            string preparedDisplay = item.Name is null ? string.Empty : SlotValueHelper.Truncate(item.Name);
            if (string.IsNullOrWhiteSpace(preparedDisplay))
            {
                continue;
            }

            values.Add(new LastPlayedSlotValue
            {
                Id = CatalogValue.FormatId(catalogType, item.Id),
                DisplayName = preparedDisplay,
                SlotTypeName = slotTypeName
            });

            budget--;
        }

        _lastPlayedCache[(user.Id, locale)] = (values, DateTime.UtcNow.Add(LastPlayedCacheTtl));
        return values;
    }

    private (string? SlotTypeName, CatalogType CatalogType) GetSlotTypeForItem(BaseItem item, string musicianSlotType)
    {
        // Audio tracks → map to the musician slot type (locale-dependent, JF-415)
        // for better artist name recognition
        if (item is MediaBrowser.Controller.Entities.Audio.Audio audio
            && audio.Artists is { Count: > 0 })
        {
            return (musicianSlotType, CatalogType.Artist);
        }

        // Episodes → SeriesName slot for series recognition
        if (item is MediaBrowser.Controller.Entities.TV.Episode)
        {
            return (SlotTypeNames[CatalogType.Series], CatalogType.Series);
        }

        // Movies → SeriesName slot (reuses the video slot for unified last-played matching)
        if (item is MediaBrowser.Controller.Entities.Movies.Movie)
        {
            return (SlotTypeNames[CatalogType.Series], CatalogType.Series);
        }

        // Audiobooks → AudiobookTitle slot
        if (AudiobookItems.IsAudioBook(item))
        {
            return (SlotTypeNames[CatalogType.Audiobook], CatalogType.Audiobook);
        }

        // Plain audio without artist info
        if (item is MediaBrowser.Controller.Entities.Audio.Audio)
        {
            return (SlotTypeNames[CatalogType.Album], CatalogType.Album);
        }

        return (null, CatalogType.Artist);
    }

    private List<DynamicSlotValue> BuildArtistValuesFromIndex(
        Guid[]? topParentIds,
        string locale,
        ref int budget)
    {
        var allArtists = _artistIndex!.GetArtists(topParentIds);
        var values = new List<DynamicSlotValue>();

        foreach (BaseItem item in allArtists)
        {
            if (values.Count >= ArtistIndexLimit || !TryAddSlotValue(values, item, CatalogType.Artist, locale, ref budget))
            {
                break;
            }
        }

        return values;
    }

    private List<DynamicSlotValue> BuildSlotValues(
        Jellyfin.Database.Implementations.Entities.User user,
        BaseItemKind itemKind,
        CatalogType catalogType,
        string locale,
        Guid[]? topParentIds,
        ref int budget)
    {
        var query = new InternalItemsQuery
        {
            User = user,
            Recursive = true,
            IncludeItemTypes = new[] { itemKind },
            DtoOptions = new DtoOptions(true),
            Limit = DbQueryLimit,
            OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) }
        };

        // STRICT scope, no items-by-name bypass (includeItemsByName: false): these
        // values are injected into every new session, so the bypass would speak
        // excluded-library artist names to restricted users persistently, not just
        // transiently in a cold-window search (JF-457). Inert for the
        // non-item-by-name kinds anyway (Jellyfin evaluates the bypass only when an
        // item-by-name type is included in the query). Bypass rationale:
        // LibraryFilter.ApplyItemsByNameBypass (JF-456).
        LibraryFilter.ApplyLibraryFilter(query, topParentIds, includeItemsByName: false);

        IReadOnlyList<BaseItem> items = _libraryManager.GetItemList(query);

        var values = new List<DynamicSlotValue>();

        foreach (BaseItem item in items)
        {
            if (!TryAddSlotValue(values, item, catalogType, locale, ref budget))
            {
                break;
            }
        }

        return values;
    }

    private bool TryAddSlotValue(
        List<DynamicSlotValue> values,
        BaseItem item,
        CatalogType catalogType,
        string locale,
        ref int budget)
    {
        // Issue #41: the PREPARED name gates the entry (a name that sanitizes
        // to empty was only rejected characters): checked BEFORE the synonym
        // generation so a dropped name pays nothing, and the empty result is
        // never pushed (Amazon rejects it like the raw '*').
        string preparedName = item.Name is null ? string.Empty : SlotValueHelper.Truncate(item.Name);
        if (string.IsNullOrWhiteSpace(preparedName) || budget <= 0)
        {
            return budget > 0;
        }

        // Review finding 2 (JF-923.4c): the digit synonyms are ARTIST-facing only
        // (the JF-923.4 approved scope). This one funnel serves every dynamic slot
        // type, so the opt-in rides exactly the ARTIST catalogType; album, series,
        // audiobook and movie values keep the plain phonetic family, and a spoken
        // bare number word cannot resolve to an arbitrary digit-bearing title.
        var synonyms = PhoneticSynonymGenerator.GenerateSynonyms(
            preparedName,
            locale,
            includeDigitSynonyms: catalogType == CatalogType.Artist);

        // JF-646 review: cap the ja dynamic arm BEFORE the cost arithmetic (the
        // kana forms are ordered first, so Take keeps them).
        if (Util.LocalePrefix.Of(locale) == "ja" && synonyms.Count > JaDynamicSynonymCap)
        {
            synonyms = synonyms.Take(JaDynamicSynonymCap).ToList();
        }

        int cost = 1 + synonyms.Count;

        if (cost > budget)
        {
            int fitSynonyms = Math.Max(0, budget - 1);
            synonyms = synonyms.Take(fitSynonyms).ToList();
            cost = 1 + synonyms.Count;
        }

        if (cost > budget)
        {
            return false;
        }

        values.Add(new DynamicSlotValue
        {
            Id = CatalogValue.FormatId(catalogType, item.Id),
            Name = new DynamicSlotValueName
            {
                Value = preparedName,
                // Issue #41: a synonym that sanitizes to empty is dropped, not pushed.
                Synonyms = synonyms.Count > 0
                    ? synonyms.Select(SlotValueHelper.Truncate).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : null
            }
        });

        budget -= cost;
        return true;
    }

    private class LastPlayedSlotValue
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string SlotTypeName { get; set; } = string.Empty;
    }
}
