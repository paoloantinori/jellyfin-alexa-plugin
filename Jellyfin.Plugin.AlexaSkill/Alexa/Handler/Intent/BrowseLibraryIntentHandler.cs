using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Apl;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for BrowseLibraryIntent requests.
/// Browses the media library by category (artist/album/genre) and returns a spoken list of results.
/// </summary>
public class BrowseLibraryIntentHandler : BaseHandler
{
    private const int VoicePageSize = 5;

    // AudioBook tracks share the same ParentId per book. Over-fetch to collect
    // enough distinct books after deduplication (most audiobooks have 5-20 tracks).
    private const int AudioBookOverfetchFactor = 20;

    private static int MaxDisplayItems => Plugin.Instance?.Configuration?.MaxListDisplayItems ?? 15;

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly Cache.GenreVocabularyCache? _genreVocabularyCache;

    /// <summary>
    /// Initializes a new instance of the <see cref="BrowseLibraryIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="genreVocabularyCache">Optional TTL cache for the JF-643 kana genre-resolution tier's vocabulary (JF-645).</param>
    public BrowseLibraryIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILoggerFactory loggerFactory,
        Cache.GenreVocabularyCache? genreVocabularyCache = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _genreVocabularyCache = genreVocabularyCache;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.BrowseLibrary, StringComparison.Ordinal);
    }

    /// <summary>
    /// Browse the media library by category and return a spoken list of results.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A skill response.</returns>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        if (IfFeatureDisabled(c => c.BrowseLibraryEnabled, request) is { } disabled)
        {
            return disabled;
        }

        string locale = GetLocale(request);
        IntentRequest intentRequest = (IntentRequest)request;

        // Elicitation-trap cancel hatch (JF-550; review fix: it MUST live here, at
        // entry, not inside HandleGenresQuery - the browse_category elicit's
        // captured answer re-enters through THIS method, and a cancel word never
        // resolves as a genre category, so the old placement was unreachable).
        if (BuildCancelDuringOpenElicit(intentRequest, locale, "BrowseLibrary") is { } elicitCancel)
        {
            return elicitCancel;
        }

        string? browseCategory = null;
        string? filter = null;

        if (intentRequest.Intent.Slots != null)
        {
            if (intentRequest.Intent.Slots.TryGetValue("browse_category", out Slot? catSlot))
            {
                browseCategory = SlotValueHelper.GetCanonicalValue(catSlot) ?? catSlot.Value;
            }

            if (intentRequest.Intent.Slots.TryGetValue("filter", out Slot? filterSlot))
            {
                filter = filterSlot.Value;
            }
        }

        Logger.LogDebug("BrowseLibrary: entered, locale={Locale}, browseCategory={Category}, filter={Filter}", locale, browseCategory, filter);

        // Gradino-zero browse entry (JF-1027 arena approach, step zero): an
        // EARLY branch on the browse_category slot ONLY (never filter, never
        // the filter-carrier path below), BEFORE the progressive SearchingMedia
        // announcement, matching the it-IT settings/rooms categories and
        // delegating to the two shared services; every other category, every
        // other locale, and every filter shape falls through byte-identically.
        switch (string.IsNullOrWhiteSpace(filter) ? BrowseEntryMatcher.Match(browseCategory, locale) : BrowseEntryTarget.None)
        {
            case BrowseEntryTarget.Settings:
                Logger.LogDebug("BrowseLibrary: browse-entry delegation to the settings read service");
                return SettingsReadService.BuildSettingsResponse(
                    locale, user, Plugin.Instance?.Configuration ?? _config, context, Logger);
            case BrowseEntryTarget.CastTargets:
                // sessionAttributes: null is deliberate here: the 5-arg entry
                // this handler implements does not receive them (BaseHandler
                // passes them only through the 6-arg virtual), and Pending has
                // no writer yet; when a pending-play writer lands, the caller
                // must move to the 6-arg entry to keep the re-ask contract.
                Logger.LogDebug("BrowseLibrary: browse-entry delegation to the cast-target picker service");
                return CastTargetsPickerService.BuildPickerResponse(
                    locale, user, Plugin.Instance?.Configuration ?? _config, context, null, Logger);
        }

        if (string.IsNullOrWhiteSpace(browseCategory))
        {
            if (string.IsNullOrWhiteSpace(filter))
            {
                Logger.LogDebug("BrowseLibrary: returning Ask (missing category)");
                string prompt = ResponseStrings.Get("DidNotCatchBrowseCategory", locale);
                return ResponseBuilder.Ask(prompt, new Reprompt(prompt));
            }

            // JF-557: the genre-filter carriers ("browse genres {filter}", "mostra
            // i generi {filter}", ...) name the category LITERALLY, so the request
            // arrives with only the filter filled. A present filter IS a genre
            // browse; route it to the genre path instead of asking for a category.
            Logger.LogDebug("BrowseLibrary: filter-only request, genre browse for '{Filter}'", filter);
            var (filterUser, filterUserError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
            if (filterUserError != null)
            {
                return filterUserError;
            }

            return await HandleGenresQuery(intentRequest, filter, locale, filterUser!, context, user, cancellationToken).ConfigureAwait(false);
        }

        RunFireAndForget(SendProgressiveResponse(context, request, ResponseStrings.Get("SearchingMedia", locale)));

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        Jellyfin.Database.Implementations.Entities.User resolvedUser = jellyfinUser!;

        string normalized = browseCategory.ToLowerInvariant();

        if (SlotMappings.IsGenreCategory(normalized))
        {
            Logger.LogDebug("BrowseLibrary: resolved as genre query, filter={Filter}", filter);
            return await HandleGenresQuery(intentRequest, filter, locale, resolvedUser, context, user, cancellationToken).ConfigureAwait(false);
        }

        if (!SlotMappings.BrowseCategoryToItemKind.TryGetValue(normalized, out BaseItemKind? itemKind) || !itemKind.HasValue)
        {
            Logger.LogDebug("BrowseLibrary: unrecognized category '{Category}', returning Ask", normalized);
            string prompt = ResponseStrings.Get("DidNotCatchBrowseCategory", locale);
            return ResponseBuilder.Ask(prompt, new Reprompt(prompt));
        }

        Logger.LogDebug("BrowseLibrary: resolved category to {ItemKind}", itemKind.Value);

        // JF-466: the category's kind is disabled by content access. An empty
        // IncludeItemTypes means "all kinds" to Jellyfin (verified at 10.11.11),
        // so the primary query would list items of ANY type and the fuzzy
        // fallback below re-queries the raw kind; answer with the shared
        // disabled-type response without querying at all. Known wart (JF-466
        // review, left as-is): the "searching" announcement above fires before
        // this gate, so a disabled request speaks two messages; hoisting the
        // gate would reorder announcement versus category resolution on the
        // enabled path, which this fix does not touch.
        if (FilterByContentAccess(new[] { itemKind.Value }).Length == 0)
        {
            Logger.LogInformation("BrowseLibrary: category '{Category}' ({ItemKind}) disabled by content access", browseCategory, itemKind.Value);
            return ResponseBuilder.Tell(ResponseStrings.Get("MediaTypeNotAvailable", locale));
        }

        IReadOnlyList<BaseItem> items = await QueryItems(itemKind.Value, filter, resolvedUser, user, cancellationToken).ConfigureAwait(false);

        if (items.Count == 0)
        {
            var fuzzy = await Search.SearchItemsFuzzyAsync(filter ?? string.Empty, resolvedUser, user, _libraryManager, new[] { itemKind.Value }, cancellationToken, "BrowseLibraryFuzzyFallback", locale: locale).ConfigureAwait(false);
            if (fuzzy != null)
            {
                items = new List<BaseItem> { fuzzy.Value.Item };
            }
            else
            {
                Logger.LogDebug("BrowseLibrary: no results for {Category}, returning Tell", browseCategory);
                return ResponseBuilder.Tell(ResponseStrings.Get("NoBrowseResults", locale, browseCategory));
            }
        }

        Logger.LogDebug("BrowseLibrary: found {ItemCount} items, building list response", items.Count);
        return BuildListResponse(items, locale, browseCategory, context, user);
    }

    /// <summary>
    /// Queries items of a specific type with an optional search term filter.
    /// </summary>
    /// <param name="itemType">The type of items to query.</param>
    /// <param name="filter">Optional search term to filter results.</param>
    /// <param name="jellyfinUser">The Jellyfin user for the query.</param>
    /// <returns>A list of matching items, limited to MaxDisplayItems.</returns>
    private async Task<IReadOnlyList<BaseItem>> QueryItems(BaseItemKind itemType, string? filter, Jellyfin.Database.Implementations.Entities.User jellyfinUser, Entities.User user, CancellationToken cancellationToken)
    {
        bool isAudioBook = itemType == BaseItemKind.AudioBook;

        var query = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            IncludeItemTypes = FilterByContentAccess(new[] { itemType }),
            // Over-fetch for AudioBook: many tracks share the same parent folder,
            // so we need raw items to deduplicate by ParentId before limiting.
            Limit = isAudioBook ? MaxDisplayItems * AudioBookOverfetchFactor : MaxDisplayItems,
            OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) },
            DtoOptions = new DtoOptions(true)
        };
        ApplyLibraryFilter(query, user, _libraryManager);

        if (!string.IsNullOrWhiteSpace(filter))
        {
            // JF-645 (the JF-643 pattern): the filter feeds the SearchTerm index,
            // Latin-script; a ja-JP filter slot arrives as katakana, so the QUERY is
            // romanized (the raw value keeps driving the caller's speech; the fuzzy
            // fallback romanizes internally at the SearchService choke point).
            query.SearchTerm = KatakanaRomanizer.Romanize(filter);
        }

        IReadOnlyList<BaseItem> raw = await RetryAsync(() => _libraryManager.GetItemList(query), $"Get{itemType}Items", cancellationToken).ConfigureAwait(false);

        if (!isAudioBook)
        {
            return raw;
        }

        // AudioBook: multi-file audiobooks produce one AudioBook item per chapter/track,
        // all sharing the same ParentId (the book folder). Resolve parent items to get
        // correct book-level names. Single-file audiobooks are kept as-is.
        //
        // Group by ParentId, but only resolve a multi-item group's parent when the tracks are
        // homogeneous (one Album/name = chapters of a single book). When several single-file
        // audiobooks sit directly under a library root, they share the root's ParentId but
        // have distinct Albums — treating that group as "one book" would resolve the library
        // root folder (e.g. "Audiobooks") and surface it as a result. Keeping heterogeneous
        // groups standalone avoids that.
        var grouped = raw.GroupBy(i => i.ParentId).ToList();
        var parentIdsToResolve = new List<Guid>();
        var standaloneBooks = new List<BaseItem>();

        foreach (var group in grouped)
        {
            if (group.Count() == 1)
            {
                standaloneBooks.Add(group.First());
                continue;
            }

            // Homogeneous group (a single Album — a multi-chapter book's tracks share one
            // Album, even when it's unset) → resolve its parent folder. Heterogeneous (distinct
            // Albums = separate single-file books that share a container folder, e.g. a library
            // root) → keep each standalone so the container is never surfaced as a "book".
            //
            // Known edge case: if 2+ single-file books under the SAME plain-Folder container
            // both lack Album metadata, they collide on the "" sentinel and are treated as
            // homogeneous, resolving the container. This is indistinguishable from a genuine
            // multi-chapter book with unset Album (which must resolve), so it's accepted; the
            // CollectionFolder/AggregateFolder filter below catches typed library roots.
            int distinctBooks = group
                .Select(i => (i as Audio)?.Album ?? string.Empty)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            if (distinctBooks == 1)
            {
                parentIdsToResolve.Add(group.Key);
            }
            else
            {
                standaloneBooks.AddRange(group);
                Logger.LogDebug("BrowseLibrary: kept {Count} heterogeneous AudioBook items standalone under shared parent {ParentId}", group.Count(), group.Key);
            }
        }

        if (parentIdsToResolve.Count == 0)
        {
            return standaloneBooks.Take(MaxDisplayItems).ToList();
        }

        var parentQuery = new InternalItemsQuery
        {
            User = jellyfinUser,
            ItemIds = parentIdsToResolve.ToArray(),
            OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) },
            DtoOptions = new DtoOptions(true)
        };

        IReadOnlyList<BaseItem> parents = await RetryAsync(() => _libraryManager.GetItemList(parentQuery), "GetAudioBookParents", cancellationToken).ConfigureAwait(false);

        // Filter out library root folders (CollectionFolder, AggregateFolder) — they are
        // organizational containers, not actual books. Defense in depth: the homogeneity
        // check above already prevents root resolution for the common flat-layout case.
        var filtered = parents.Where(p => p is not CollectionFolder && p is not AggregateFolder).ToList();
        if (filtered.Count != parents.Count)
        {
            Logger.LogDebug("BrowseLibrary: filtered out {RemovedCount} library root folders from AudioBook parents", parents.Count - filtered.Count);
        }

        return filtered.Concat(standaloneBooks).Take(MaxDisplayItems).ToList();
    }

    /// <summary>
    /// Handles the genres browse category. Genres require a filter; without one,
    /// prompts the user to specify a genre. With a filter, queries Audio items
    /// matching that genre and reports the count.
    /// </summary>
    /// <param name="filter">The genre filter string.</param>
    /// <param name="locale">The locale for localized responses.</param>
    /// <param name="jellyfinUser">The Jellyfin user for the query.</param>
    /// <returns>A skill response.</returns>
    private async Task<SkillResponse> HandleGenresQuery(IntentRequest intentRequest, string? filter, string locale, Jellyfin.Database.Implementations.Entities.User jellyfinUser, Context context, Entities.User user, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return BuildDialogElicitResponse("DidNotCatchBrowseCategory", locale, "browse_category", IntentNames.BrowseLibrary, Util.ElicitSlots.For(IntentNames.BrowseLibrary));
        }

        // JF-466: both browsable kinds are disabled by content access. An empty
        // IncludeItemTypes means "all kinds" to Jellyfin (verified at 10.11.11), so
        // the genre query would list items of ANY type; answer with the shared
        // disabled-type response without querying.
        BaseItemKind[] genreKinds = FilterByContentAccess(new[] { BaseItemKind.Audio, BaseItemKind.Movie });
        if (genreKinds.Length == 0)
        {
            Logger.LogInformation("BrowseLibrary: genre query '{Filter}' has no content types allowed by configuration", filter);
            return ResponseBuilder.Tell(ResponseStrings.Get("MediaTypeNotAvailable", locale));
        }

        var query = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            IncludeItemTypes = genreKinds,
            // JF-645 (the JF-643 pattern): the Genres filter is exact-match against
            // the library's Latin tags, so a ja-JP filter slot ('ジャズ' vs 'Jazz')
            // is romanized for the query; the speech paths below keep the raw
            // filter (the user's own words). The filter slot is free-text in every
            // locale, so no ER canonical ever rides it.
            Genres = new[] { KatakanaRomanizer.Romanize(filter) },
            Limit = MaxDisplayItems,
            OrderBy = new[] { (ItemSortBy.SortName, SortOrder.Ascending) },
            DtoOptions = new DtoOptions(true)
        };
        ApplyLibraryFilter(query, user, _libraryManager);

        IReadOnlyList<BaseItem> items = await RetryAsync(() => _libraryManager.GetItemList(query), "GetGenreItems", cancellationToken).ConfigureAwait(false);

        if (items.Count == 0)
        {
            // JF-645: resolve a kana genre filter against the library's genre
            // vocabulary and re-query with the canonical tag (contract on
            // SearchService.ResolveKanaGenreTagAsync; Latin filters return null
            // before any vocabulary fetch). The filter slot is free-text in every
            // locale, so no ER canonical ever rides it here.
            string? resolvedGenre = await Search.ResolveKanaGenreTagAsync(
                null, filter, jellyfinUser, user, _libraryManager, _genreVocabularyCache, cancellationToken).ConfigureAwait(false);
            if (resolvedGenre != null)
            {
                Logger.LogInformation(
                    "BrowseLibrary: kana genre filter resolved to library tag '{Genre}' (JF-645)",
                    resolvedGenre);
                query.Genres = new[] { resolvedGenre };
                items = await RetryAsync(() => _libraryManager.GetItemList(query), "GetGenreItems", cancellationToken).ConfigureAwait(false);
            }
        }

        if (items.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoBrowseResults", locale, filter));
        }

        return BuildListResponse(items, locale, filter, context, user);
    }

    private SkillResponse BuildListResponse(IReadOnlyList<BaseItem> items, string locale, string browseCategory, Context? context, Entities.User user)
    {
        int total = items.Count;
        int voiceCount = Math.Min(total, VoicePageSize);
        int displayCount = Math.Min(total, MaxDisplayItems);
        bool isTruncated = total > voiceCount;

        Logger.LogDebug("BrowseLibrary: BuildListResponse total={Total}, voiceCount={VoiceCount}, isTruncated={IsTruncated}", total, voiceCount, isTruncated);

        var voiceEntries = new List<string>();
        for (int i = 0; i < voiceCount; i++)
        {
            voiceEntries.Add(ResponseStrings.Get("BrowseItem", locale, (i + 1).ToString(CultureInfo.InvariantCulture), SpeechBuilder.EscapeXml(items[i].Name ?? string.Empty)));
        }

        string voiceListText = string.Join(". ", voiceEntries);

        string speech;
        if (isTruncated)
        {
            speech = ResponseStrings.Get("BrowseResultsPartial", locale, total.ToString(CultureInfo.InvariantCulture), browseCategory, voiceCount.ToString(CultureInfo.InvariantCulture), voiceListText);
            speech += " " + ResponseStrings.Get("ShowMorePrompt", locale);
        }
        else
        {
            speech = ResponseStrings.Get("BrowseResults", locale, total.ToString(CultureInfo.InvariantCulture), voiceListText);
        }

        SkillResponse response = ResponseBuilder.Ask(speech, new Reprompt(ResponseStrings.Get("CarouselReprompt", locale)));

        // Store pagination state for ShowMoreIntent when truncated
        if (isTruncated)
        {
            response.SessionAttributes = new Dictionary<string, object>();
            ListPaginationHelper.WriteState(
                response.SessionAttributes,
                ListPaginationHelper.ListType.BrowseLibrary,
                items.Take(displayCount).Select(i => i.Id.ToString()).ToArray(),
                voiceCount,
                VoicePageSize);
        }

        string title = char.ToUpper(browseCategory[0], CultureInfo.InvariantCulture) + browseCategory[1..];
        var aplItems = items.Take(displayCount).Select(i =>
            new Apl.ListDisplayItem(i.Name, i.Id.ToString("N"), GetArtistSubtitle(i), Launch.GetImageUrl(i.Id.ToString("N"), user))).ToList();
        AplDirectiveAttacher.TryAttachCarouselDirective(Logger, response, context, title, aplItems, locale: locale);

        return response;
    }
}
