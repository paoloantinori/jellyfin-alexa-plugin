using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for PlayByGenreIntent requests. Plays media filtered by genre.
/// </summary>
public class PlayByGenreIntentHandler : BaseHandler
{
    private const int MaxQueryResults = 500;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IArtistIndex? _artistIndex;
    private readonly DeviceQueueManager? _queueManager;
    private readonly Cache.GenreVocabularyCache? _genreVocabularyCache;
    private readonly IGenreVocabularyIndex? _genreVocabularyIndex;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayByGenreIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="artistIndex">Optional in-memory artist index for fast search.</param>
    /// <param name="queueManager">Optional per-device queue manager for crash recovery.</param>
    /// <param name="genreVocabularyCache">Optional TTL cache for the JF-643 kana genre-resolution tier's vocabulary (JF-645 item 3).</param>
    /// <param name="genreVocabularyIndex">Optional background-warmed genre vocabulary index for the constructive miss suggestion (JF-997); null keeps the plain Tell.</param>
    public PlayByGenreIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory,
        IArtistIndex? artistIndex = null,
        DeviceQueueManager? queueManager = null,
        Cache.GenreVocabularyCache? genreVocabularyCache = null,
        IGenreVocabularyIndex? genreVocabularyIndex = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _artistIndex = artistIndex;
        _queueManager = queueManager;
        _genreVocabularyCache = genreVocabularyCache;
        _genreVocabularyIndex = genreVocabularyIndex;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.PlayByGenre, StringComparison.Ordinal);
    }

    /// <summary>
    /// Play songs from a specific genre.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A skill response.</returns>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        string locale = GetLocale(request);
        IntentRequest intentRequest = (IntentRequest)request;

        string? genreSlot = null;
        string? canonicalGenre = null;
        if (intentRequest.Intent.Slots != null && intentRequest.Intent.Slots.TryGetValue("genre", out Slot? genreSlotObj))
        {
            genreSlot = genreSlotObj.Value;
            canonicalGenre = Util.SlotValueHelper.GetCanonicalValue(genreSlotObj);
        }

        if (string.IsNullOrWhiteSpace(genreSlot))
        {
            return MissTell("DidNotCatchGenre", intentRequest, locale);
        }

        // JF-466 (JF-467 convention): the payoff is genre MUSIC through the audio
        // stream URL, so the global music flag gates the whole entry. Without the
        // gate, FilterByContentAccess would hand the genre query an EMPTY
        // IncludeItemTypes, which Jellyfin reads as "all kinds" (verified at
        // 10.11.11): a genre shared with movies (e.g. "Action") would queue and
        // play non-audio items. Placed after the slot prompt, before the warming
        // gate and the searching announcement, so a disabled request issues no
        // library query at all.
        SkillResponse? genreMusicDisabled = IfMediaTypeDisabled(c => c.MusicEnabled, request);
        if (genreMusicDisabled != null)
        {
            return genreMusicDisabled;
        }

        // Layer-1 gate (GuardIndexReady): the genre queries hit the same cold database
        // the artist index loading proxies (JF-463 wiring); gate before the
        // announcement, same placement as PlayMoodMusic.
        GuardIndexReady(_artistIndex);

        RunFireAndForget(SendProgressiveResponse(context, request, ResponseStrings.Get("SearchingMedia", locale)));

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        // JF-643: the Genres filter is exact-match against the library's Latin genre
        // tags; a ja-JP slot value arrives as katakana ('ジャズ' vs 'Jazz'), so the
        // QUERY is romanized. The not-found speech below keeps the raw slot value
        // (the user's own words).
        // JF-642: ja-JP's genre slot is the custom GenreType, so a matched genre
        // arrives with the canonical Latin tag name ('Jazz') in entity resolution.
        // The canonical feeds the query VERBATIM (never romanized: the exact tag
        // match is the point) and the kana tier below never fires for it: an
        // ER-resolved query is exact by construction. The raw value keeps driving
        // the speech and the JF-463 artist fallback. For the other locales the
        // DESIGN ASSUMPTION is that AMAZON.Genre and it-IT's SearchQuery resolve
        // no matching authority and keep the raw-value path (the en-US ER probe
        // in the JF-642 battery is designated to verify this; if Amazon's built-in canonical
        // rewrites the spoken text there, the miss falls through to the raw-keyed
        // artist fallback, which is the pre-JF-642 outcome for a genre miss).
        string genreQuery = canonicalGenre ?? Util.KatakanaRomanizer.Romanize(genreSlot);

        Task<IReadOnlyList<BaseItem>> GetGenreItemsAsync(IReadOnlyList<string> genres)
        {
            var query = new InternalItemsQuery
            {
                User = jellyfinUser,
                Recursive = true,
                Limit = MaxQueryResults,
                Genres = genres.ToArray(),
                IncludeItemTypes = FilterByContentAccess(new[] { BaseItemKind.Audio }),
                OrderBy = new[] { (ItemSortBy.Random, SortOrder.Ascending) },
                DtoOptions = new DtoOptions(true)
            };
            ApplyLibraryFilter(query, user, _libraryManager);

            return RetryAsync(() => _libraryManager.GetItemList(query), "GetGenreItems", cancellationToken);
        }

        IReadOnlyList<BaseItem> items = await GetGenreItemsAsync(new[] { genreQuery }).ConfigureAwait(false);

        string? kanaResolvedGenre = null;
        if (items.Count == 0)
        {
            // JF-643: resolve a kana slot against the library's genre vocabulary
            // and re-query with the canonical tag (full contract, gate, and cache
            // on SearchService.ResolveKanaGenreTagAsync, ONE definition since the
            // JF-645 lift). A no-match falls through to the artist fallback and
            // not-found unchanged. The resolved tag is kept for the JF-1033
            // tier's skip below.
            kanaResolvedGenre = await Search.ResolveKanaGenreTagAsync(
                canonicalGenre, genreSlot, jellyfinUser, user, _libraryManager, _genreVocabularyCache, cancellationToken).ConfigureAwait(false);
            if (kanaResolvedGenre != null)
            {
                Logger.LogInformation(
                    "PlayByGenre: kana genre '{Query}' resolved to library tag '{Genre}' (JF-643)",
                    genreQuery, kanaResolvedGenre);
                items = await GetGenreItemsAsync(new[] { kanaResolvedGenre }).ConfigureAwait(false);
            }
        }

        // JF-1033: the normalized resolution tier's item leg (the read, the
        // re-query with the RAW tags carrying the winner, and the playable copy).
        // The exact query only plays a spoken phrase that equals a library tag
        // verbatim (38 of the 59 measured phrases); resolving the value against
        // the background-warmed genre vocabulary's NORMALIZED universe (compound
        // tags split on ';', case/hyphen/ampersand variants folded, junk tags
        // dropped, the RANK-mode matcher entry) reaches the measured 52/59. The
        // call site runs it ONLY after the artist fallback also missed, so the
        // tier is strictly additive over today's outcomes.
        async Task<List<BaseItem>> ResolveNormalizedGenreItemsAsync()
        {
            IReadOnlyList<string>? normalizedTags = TryResolveIndexedGenreTags(genreQuery, user);
            if (normalizedTags is not { Count: > 0 })
            {
                return new List<BaseItem>();
            }

            Logger.LogInformation(
                "PlayByGenre: genre '{Query}' normalized-resolved to {Count} library tag(s) via the genre vocabulary index (JF-1033): {Tags}",
                genreQuery,
                normalizedTags.Count,
                string.Join(", ", normalizedTags.Take(5)) + (normalizedTags.Count > 5 ? ", ..." : string.Empty));
            IReadOnlyList<BaseItem> resolved = await GetGenreItemsAsync(normalizedTags).ConfigureAwait(false);
            return PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(resolved, Logger, "PlayByGenre");
        }

        // JF-979: drop genre items the audio launch can never play, from the
        // whole set the queue commits (rationale on
        // CopyPlayableAudioLaunchItems); an all-blocked draw falls into the
        // zero-results branch below unchanged (the JF-463 artist fallback,
        // then NotFoundGenre).
        List<BaseItem> playableItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(items, Logger, "PlayByGenre");

        if (playableItems.Count == 0)
        {
            // JF-463: the genre slot is free-text (AMAZON.Genre in 16 locales,
            // AMAZON.SearchQuery in it-IT, and ja-JP's custom GenreType still passes
            // unmatched words through as raw ER_NO_MATCH text), so bare verb+title
            // utterances ("Reproduce abbey road", es) can land here with a title
            // captured as the genre. Mirror the PlayMoodMusic recovery: try the shared
            // cross-media artist fallback (word-count guard + threshold inside); on a
            // miss fall through to the genre not-found unchanged.
            // The fallback keeps precedence over the JF-1033 tier below by DESIGN
            // (review finding F1): a title that fuzzy-matches BOTH an artist and a
            // genre word ("metallica" resolves genre "metal" at containment 90 and
            // artist "Metallica" at a confident score) must keep playing the
            // ARTIST, which is what today's behavior already did; the genre tier
            // only rescues requests the fallback could not.
            SkillResponse? artistFallback = await CrossMedia.TryEntityFallbackAsync(
                genreSlot, jellyfinUser!, user, session, context, locale,
                _libraryManager, _userDataManager, _queueManager, _artistIndex,
                "PlayByGenre artist fallback", cancellationToken).ConfigureAwait(false);
            if (artistFallback != null)
            {
                return artistFallback;
            }

            // JF-1033: the normalized resolution, run last among the rescues.
            // Skipped when the kana tier already resolved (its re-query just
            // missed; resolving the same value again would re-query the same raw
            // tags, review finding F4). A resolution that still returns no
            // playable items falls through to the not-found Tell unchanged.
            // Residue NOT addressed here by decision (the declined model spike):
            // the translation gaps (colonne sonore, colonna sonora) and the
            // synonym gap (musica leggera). Known measured cost, the accepted
            // arm: two no-tag phrases ('swing', 'reggaeton') accept a wrong
            // containment scorer at 90 and play the containing genre (the
            // measurement's no-tag class,
            // claudedocs/measurement_genre-tag-matching_2026-12-29.md).
            if (kanaResolvedGenre == null)
            {
                playableItems = await ResolveNormalizedGenreItemsAsync().ConfigureAwait(false);
            }
        }

        if (playableItems.Count == 0)
        {
            LogMiss("NotFoundGenre", intentRequest);
            return ResponseBuilder.Tell(BuildGenreMissSpeech(locale, genreSlot, TryBuildIndexedGenreSuggestions()));
        }

        List<QueueItem> queueItems = new List<QueueItem>();
        for (int i = 0; i < playableItems.Count; i++)
        {
            queueItems.Add(new QueueItem { Id = playableItems[i].Id });
        }

        string itemId = playableItems[0].Id.ToString();

        // JF-699 item 5: launch build BEFORE the now-playing writes (the ordering
        // policy lives on EnsureStreamTokenDeliverable).
        SkillResponse response = Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(itemId, user), itemId, playableItems[0], user, context);
        session.NowPlayingQueue = queueItems;
        session.FullNowPlayingItem = playableItems[0];
        return response;
    }

    /// <summary>
    /// JF-994: the genre miss speech, constructively naming up to three
    /// genres when the request path has in-hand data (the background-warmed
    /// genre vocabulary index; <see cref="TryBuildIndexedGenreSuggestions"/>),
    /// and the unchanged plain Tell otherwise. Appending a second locale
    /// sentence (GenreSuggestions, taking the joined names as its one format
    /// arg) keeps the plain NotFoundGenre key untouched for every
    /// no-suggestion path. The response STAYS a session-ending Tell: no Ask,
    /// no session state, per the JF-299/JF-387/JF-987 evidence.
    /// </summary>
    /// <param name="locale">The request locale.</param>
    /// <param name="genreSlot">The user's spoken genre (the plain Tell's arg).</param>
    /// <param name="suggestions">The joined genre names, or null when nothing is in hand.</param>
    /// <returns>The miss speech.</returns>
    private static string BuildGenreMissSpeech(string locale, string genreSlot, string? suggestions)
    {
        string plain = ResponseStrings.Get("NotFoundGenre", locale, genreSlot);
        return suggestions == null
            ? plain
            : plain + " " + ResponseStrings.Get("GenreSuggestions", locale, suggestions);
    }

    /// <summary>
    /// JF-997: the in-hand genre suggestions, warm-index read ONLY. The miss path
    /// may not issue a new library query (no request-level clock exists against
    /// Alexa's ~8s window), so the one legal source is the background-warmed genre
    /// vocabulary index (a pure in-memory read, available to every household: the
    /// cache this arm used to read is populated only behind the kana gate, which
    /// left the suggestion dead for all non-kana households, the JF-997 filing);
    /// on a null the caller keeps the plain Tell. The read is ENRICHMENT-ONLY:
    /// the miss already ran its item queries and the artist fallback, so a
    /// warming index degrades to null here (the MediaInfo precedent) instead of
    /// refusing the answer, and an absent or disabled index and an empty
    /// vocabulary degrade the same way.
    /// </summary>
    /// <returns>The joined suggestion names, or null when nothing is in hand.</returns>
    private string? TryBuildIndexedGenreSuggestions()
    {
        if (_genreVocabularyIndex == null)
        {
            return null;
        }

        try
        {
            return _genreVocabularyIndex.SuggestGenreNames();
        }
        catch (Exceptions.SkillWarmingUpException)
        {
            Logger.LogDebug("PlayByGenre: skipping genre suggestions during genre vocabulary index warm-up");
            return null;
        }
    }

    /// <summary>
    /// JF-1033: the normalized-genre resolution read, warm-index ONLY (the same
    /// degradation contract as the suggestion read): null on an absent index, on
    /// the warming refusal (caught here: this tier RESCUES a miss, it must never
    /// replace a real answer with a SkillWarmingUp escape), on a disabled or
    /// empty index, and when no normalized candidate reaches the user's fuzzy
    /// threshold. A non-null result is the raw tag list the exact Genres query
    /// replays.
    /// </summary>
    /// <param name="genreQuery">The genre query text as built for the exact query.</param>
    /// <param name="user">The plugin user (per-user fuzzy threshold override).</param>
    /// <returns>The raw library tags to query, or null when the tier has nothing.</returns>
    private IReadOnlyList<string>? TryResolveIndexedGenreTags(string genreQuery, Entities.User user)
    {
        if (_genreVocabularyIndex == null)
        {
            return null;
        }

        try
        {
            return _genreVocabularyIndex.ResolveGenreTags(genreQuery, FuzzyMatcher.GetDefaultThreshold(user));
        }
        catch (Exceptions.SkillWarmingUpException)
        {
            Logger.LogDebug("PlayByGenre: skipping normalized genre resolution during genre vocabulary index warm-up");
            return null;
        }
    }
}
