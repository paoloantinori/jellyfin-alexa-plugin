using System;
using System.Collections.Generic;
using System.Globalization;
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
/// Handler for PlayByDecadeIntent requests. Plays media from a specific decade/era.
/// </summary>
public class PlayByDecadeIntentHandler : BaseHandler
{
    private const int MaxQueryResults = 500;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly Cache.GenreVocabularyCache? _genreVocabularyCache;

    private static readonly Dictionary<string, int> WordDecadeMap = new()
    {
        { "fifties", 1950 },
        { "sixties", 1960 },
        { "seventies", 1970 },
        { "eighties", 1980 },
        { "nineties", 1990 },
        { "noughties", 2000 },
        { "two thousands", 2000 },
        { "twenty tens", 2010 },
        { "twenty twenties", 2020 },
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayByDecadeIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="genreVocabularyCache">Optional TTL cache for the JF-643 kana genre-resolution tier's vocabulary (JF-645).</param>
    public PlayByDecadeIntentHandler(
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
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.PlayByDecade, StringComparison.Ordinal);
    }

    /// <summary>
    /// Play songs from a specific decade.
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

        // The RAW spoken text: the user's words, for the not-found speech below
        // (code-review round finding: speaking the resolved id would put the
        // English token "80s" inside Hindi TTS for the very locale JF-399 fixes).
        string? decadeSpoken = null;
        // The parse input: the ER resolution id first, the raw spoken text only as
        // the no-match fallback (the SeekVocabulary.Matches consuming pattern,
        // JF-869; the genre slot below is canonical-first for the same reason).
        // JF-399 / issue #39 (2026-10-22): the Decade type's ids are the stable
        // cross-locale decades ("50s"/"2000s" in hi-IN/en-US/ar-SA, "1950" in
        // it-IT) and every id shape parses through the numeric path below, so
        // native VALUES (Devanagari, Arabic) and their synonyms resolve with zero
        // per-locale tables here: hi-IN's swap and ar-SA's existing native values
        // both ride this read.
        string? decadeSlot = null;
        if (intentRequest.Intent.Slots != null && intentRequest.Intent.Slots.TryGetValue("decade", out Slot? decadeSlotObj))
        {
            decadeSpoken = decadeSlotObj.Value;
            decadeSlot = SlotValueHelper.GetResolvedValue(decadeSlotObj) is { } decadeResolved
                ? (decadeResolved.Id ?? decadeResolved.Name ?? decadeSlotObj.Value)
                : decadeSlotObj.Value;
        }

        if (string.IsNullOrEmpty(decadeSlot))
        {
            LogMiss("DidNotCatchDecade", intentRequest);
            return ResponseBuilder.Tell(BuildDidNotCatchDecadeSpeech(locale));
        }

        int[]? years = ParseDecadeYears(decadeSlot);
        if (years == null)
        {
            LogMiss("DidNotCatchDecade", intentRequest);
            return ResponseBuilder.Tell(BuildDidNotCatchDecadeSpeech(locale));
        }

        RunFireAndForget(SendProgressiveResponse(context, request, ResponseStrings.Get("SearchingMedia", locale)));

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        var query = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            Limit = MaxQueryResults,
            OrderBy = new[] { (ItemSortBy.Random, SortOrder.Ascending) },
            Years = years,
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            DtoOptions = new DtoOptions(true)
        };
        ApplyLibraryFilter(query, user, _libraryManager);

        // Optional genre filter if provided
        string? genreSlot = null;
        string? genreCanonical = null;
        if (intentRequest.Intent.Slots != null && intentRequest.Intent.Slots.TryGetValue("genre", out Slot? genreSlotObj) && !string.IsNullOrWhiteSpace(genreSlotObj.Value))
        {
            genreSlot = genreSlotObj.Value;
            // JF-642: ja-JP's GenreType canonical ('Jazz') is the exact library
            // tag; it wins over the spoken form. Other locales carry no
            // resolution.
            // JF-645 (the JF-643 pattern): a raw kana slot ('ジャズ') is romanized
            // for the exact Genres query; the not-found speech speaks decadeSlot,
            // so no speech divergence here.
            genreCanonical = SlotValueHelper.GetCanonicalValue(genreSlotObj);
            query.Genres = new[] { genreCanonical ?? KatakanaRomanizer.Romanize(genreSlot) };
        }

        IReadOnlyList<BaseItem> items = await RetryAsync(() => _libraryManager.GetItemList(query), "GetDecadeItems", cancellationToken).ConfigureAwait(false);

        if (items.Count == 0 && genreSlot != null)
        {
            // JF-645: resolve a kana genre slot against the library's genre
            // vocabulary and re-query with the canonical tag, the decade
            // constraint intact (contract on
            // SearchService.ResolveKanaGenreTagAsync; Latin slots and ER-resolved
            // canonicals return null before any vocabulary fetch).
            string? resolvedGenre = await Search.ResolveKanaGenreTagAsync(
                genreCanonical, genreSlot, jellyfinUser, user, _libraryManager, _genreVocabularyCache, cancellationToken).ConfigureAwait(false);
            if (resolvedGenre != null)
            {
                Logger.LogInformation(
                    "PlayByDecade: kana genre slot resolved to library tag '{Genre}' (JF-645)",
                    resolvedGenre);
                query.Genres = new[] { resolvedGenre };
                items = await RetryAsync(() => _libraryManager.GetItemList(query), "GetDecadeItems", cancellationToken).ConfigureAwait(false);
            }
        }

        // JF-979: drop decade items the audio launch can never play, from the
        // whole set the queue commits (rationale on
        // CopyPlayableAudioLaunchItems); an all-blocked list falls to the
        // zero-results branch below unchanged.
        List<BaseItem> playableItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(items, Logger, "PlayByDecade");

        if (playableItems.Count == 0)
        {
            // JF-994: this shape keeps the PLAIN Tell. The parse succeeded, so
            // the spoken decade is valid model vocabulary; nothing in hand
            // names which decades the library actually holds, and finding out
            // would be a new library query after the miss.
            LogMiss("NotFoundDecade", intentRequest);
            return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundDecade", locale, decadeSpoken ?? decadeSlot!));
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
    /// JF-994: the decade did-not-catch speech with the constructive tail
    /// naming canonical decades. The decade set (1950s..2020s) is static
    /// interaction-model data, so unlike the genre path no library state is
    /// consulted: the appended sentence is a fixed per-locale key
    /// (DecadeSuggestions, no format arg) naming decades phrased in the
    /// model's own slot vocabulary so the follow-up utterance resolves. The
    /// response STAYS a session-ending Tell (JF-299/JF-387/JF-987 evidence).
    /// Shared by both DidNotCatchDecade sites (empty slot and parse failure);
    /// the query-returned-nothing shape keeps the plain NotFoundDecade Tell.
    /// </summary>
    /// <param name="locale">The request locale.</param>
    /// <returns>The miss speech.</returns>
    internal static string BuildDidNotCatchDecadeSpeech(string locale)
        => ResponseStrings.Get("DidNotCatchDecade", locale) + " " + ResponseStrings.Get("DecadeSuggestions", locale);

    /// <summary>
    /// Parse a decade string into an array of years for InternalItemsQuery.Years.
    /// Handles formats like: "80s", "eighties", "1980s", "1980", "the 80s".
    /// </summary>
    /// <param name="decade">The decade string to parse.</param>
    /// <returns>An array of years in the decade, or null if parsing fails.</returns>
    internal static int[]? ParseDecadeYears(string decade)
    {
        if (string.IsNullOrWhiteSpace(decade))
        {
            return null;
        }

        decade = decade.Trim().ToLowerInvariant();

        // Remove common prefix
        if (decade.StartsWith("the ", StringComparison.Ordinal))
        {
            decade = decade[4..];
        }

        // Check word-form decades first (e.g. "eighties", "the two thousands")
        if (WordDecadeMap.TryGetValue(decade, out int wordDecadeStart))
        {
            return BuildDecadeYears(wordDecadeStart);
        }

        // Remove common suffixes for numeric forms
        decade = decade.Replace("'s", string.Empty, StringComparison.Ordinal)
                       .TrimEnd('s');

        // Try direct numeric parse (handles "80", "1980", etc.)
        if (int.TryParse(decade, NumberStyles.None, CultureInfo.InvariantCulture, out int year))
        {
            int decadeStart;

            if (year >= 1000)
            {
                decadeStart = (year / 10) * 10;
            }
            else if (year <= 99)
            {
                // Short form like "80" -> derive century
                int century = year <= 29 ? 2000 : 1900;
                decadeStart = ((century + year) / 10) * 10;
            }
            else
            {
                return null;
            }

            return BuildDecadeYears(decadeStart);
        }

        return null;
    }

    private static int[] BuildDecadeYears(int decadeStart)
    {
        var years = new int[10];
        for (int i = 0; i < 10; i++)
        {
            years[i] = decadeStart + i;
        }

        return years;
    }
}
