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
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Pipeline;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;
using SortOrder = Jellyfin.Database.Implementations.Enums.SortOrder;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// The JF-315 cross-media-fallback collaborator (census cluster F, extracted from
/// BaseHandler batch 7): the shared entity-fallback gates for greedy intents that
/// misroute an artist/song query (TryEntityFallbackAsync with its JF-363
/// suggestion band and the JF-382 coincidental-containment downgrade), the inverse
/// song fallback (TrySongFallback), the JF-471 decision-point acceptance
/// predicate, the JF-412 embedded-winner walk (FindBestNonEmbeddedMatch), the
/// JF-446/JF-479 word-count guard, the JF-363 offer ask, and the play-shape sinks
/// those fallbacks resolve through (BuildArtistSongsResponseAsync with the
/// progressive artist queue, BuildSingleSongResponse, and the JF-345
/// ApplyAnnouncement override).
/// JF-408 DISCIPLINE (fuzzy-recall-vs-judgment-layers, two reverted relocations):
/// the auto-play DECISION predicates moved here WITH their call sites as verbatim
/// code (the JF-382 end-gates inside TryEntityFallbackAsync, the JF-363 band
/// precedence, and PassesArtistMatchAcceptance keep their exact pre-extraction
/// semantics); this class must never grow a NEW judgment shape (that is a
/// JF-408-class decision, not cleanup). JF-865's video leg (TryVideoFallbackAsync,
/// the maintainer's JF-844 decision) is such a deliberate extension: a NEW
/// acceptance surface reusing the existing judgment pieces (the word guard, the
/// JF-412 walk, the JF-363 modes) rather than a new matcher semantics. JF-894's
/// containment-tie arbitration (ResolveContainmentTie) is the same class of
/// deliberate extension: a live wrong-artist auto-play (corr 72eca45c) fixed by
/// reusing the JF-420 fair-comparison core (ArtistFairComparison), not by new
/// matcher semantics.
/// NAMESPACE PLACEMENT, deliberate (divergence from the Util home of
/// SearchService/PlaybackLaunchBuilder): BuildCrossMediaArtistOfferAsk is wired
/// into DisambiguationHelper's session-attribute vocabulary, which lives in THIS
/// namespace; no Util file references the Handler namespace today and this
/// extraction keeps it that way. The collaborator still sits BELOW BaseHandler:
/// it receives the PlaybackLaunchBuilder at composition and never calls back into
/// the handler.
/// STATELESS by construction (readonly config + logger + launch builder), so the
/// singleton-handlers constraint BaseHandler documents is preserved.
/// COMPOSITION DECISION (the SearchService/PlaybackLaunchBuilder precedent):
/// BaseHandler constructs one instance per handler in its own ctor and exposes it
/// as the protected-internal readonly <c>CrossMedia</c> property; handlers consume
/// it through that inherited get-only property, so the 61 handler ctors stay
/// untouched.
/// </summary>
public sealed class CrossMediaFallback
{
    /// <summary>
    /// Minimum fuzzy-match score required for a cross-media-type artist fallback
    /// (album/song not found → play an artist instead). Higher than the normal
    /// default threshold because a wrong-artist false positive is worse than a
    /// clean "not found". The observed false positives ("la ballata del genesio"
    /// → "Lamb", "disco jazz caffè" → "Uazz") both scored 75. Apply via
    /// <c>FuzzyMatcher.GetEffectiveThreshold(user, CrossMediaArtistThreshold)</c>
    /// so a user who raised FuzzyMatchThreshold is still respected. Shared by the
    /// PlayAlbum and PlaySong cross-media fallbacks (JF-339).
    /// </summary>
    public const int CrossMediaArtistThreshold = 85;

    /// <summary>
    /// Maximum word count for a cross-media artist fallback query. A long query is a
    /// poor artist query and a wrong-artist false positive is worse than a clean
    /// "not found" (observed: "la ballata del genesio" → "Lamb"). Shared by the PlaySong
    /// cross-media fallback and the greedy-intent TryEntityFallbackAsync.
    /// </summary>
    public const int CrossMediaArtistMaxWords = 2;

    /// <summary>
    /// JF-865: minimum fuzzy-match score for the cross-media VIDEO fallback (a
    /// song-miss resolving against movies/episodes). Shares the artist bar's
    /// calibration (<see cref="CrossMediaArtistThreshold"/>: the observed
    /// wrong-substitution false positives scored 75, so the bar sits above them)
    /// under its own name, the <see cref="AlbumPlayService.CrossMediaAlbumThreshold"/>
    /// precedent (each leg names its own bar; the values may differ). Deliberately
    /// no JF-363 sub-strict band on this leg: a video substitution is the most
    /// distant cross-medium guess (a different device surface, not another music
    /// shape), so only a containment-grade/near-exact hit is ever offered or
    /// served; sub-strict matches land the honest song not-found. Apply via
    /// <c>FuzzyMatcher.GetEffectiveThreshold(user, CrossMediaVideoThreshold)</c>.
    /// </summary>
    public const int CrossMediaVideoThreshold = 85;

    /// <summary>
    /// JF-865: minimum query length to attempt the video leg's bounded fuzzy tier,
    /// the album cascade's <see cref="AlbumPlayService.MinFuzzyAlbumQueryLength"/>
    /// rationale (short queries produce too many substring false positives over a
    /// catalog scan). The tier-1 indexed SearchTerm query stays ungated, so a short
    /// exact title ("up") still resolves through it.
    /// </summary>
    public const int MinFuzzyVideoQueryLength = 4;

    /// <summary>
    /// JF-439: minimum KeywordMatcher score for the inverse cross-media song
    /// fallback to auto-play (the pre-extraction BaseHandler home since JF-440,
    /// moved here JF-315 batch 7). Live calibration
    /// (minix, 12766 songs): the WRONG half-coverage phonetic hit ('rolling
    /// stones' -> 'Like a Rolling Stone') scores ~34; the RIGHT near-full phonetic
    /// match ('screenwriters blues' -> 'Screenwriter's Blues') scores ~72; exact
    /// full coverage scores ~105. The bar at 65 keeps 31 points of rejection margin
    /// over the wrong-substitution class and 7 over the legitimate phonetic class.
    /// The artist-side mirror gates fuzzy scores at 85 (different scale, not shared).
    /// </summary>
    public const double CrossMediaSongThreshold = 65.0;

    /// <summary>
    /// Reorder candidates so the most-played/liked items come first: favorite or
    /// liked items, then play count, then community rating, then name. The fetch
    /// order of the artist-songs play paths (BuildArtistSongsResponseAsync here,
    /// PlayArtistSongsIntentHandler's own query) and the persisted
    /// QueueContinuation.SortOrder contract (PlaybackNearlyFinished replays it).
    /// </summary>
    public static readonly (ItemSortBy SortBy, SortOrder Order)[] PopularitySort =
    {
        (ItemSortBy.IsFavoriteOrLiked, SortOrder.Descending),
        (ItemSortBy.PlayCount, SortOrder.Descending),
        (ItemSortBy.CommunityRating, SortOrder.Descending),
        (ItemSortBy.SortName, SortOrder.Ascending)
    };

    private readonly PluginConfiguration _config;
    private readonly ILogger _logger;
    private readonly PlaybackLaunchBuilder _launch;
    private readonly int _requestTimeoutMs;

    /// <summary>
    /// Initializes a new instance of the <see cref="CrossMediaFallback"/> class.
    /// </summary>
    /// <param name="config">The plugin configuration (thresholds, shuffle and announce toggles).</param>
    /// <param name="logger">The logger (BaseHandler passes its own instance so moved log statements keep their pre-extraction category).</param>
    /// <param name="launch">The playback-launch collaborator (stream URLs and the AudioPlayer.Play response chokepoint the play-shape sinks build through).</param>
    /// <param name="requestTimeoutMs">The Alexa request timeout budget in milliseconds (BaseHandler passes <see cref="RetryHelper.AlexaRequestTimeoutMs"/>, single-sourced on RetryHelper since JF-572: it is the same 6s the controller's request cancellation enforces). Passed at composition, the SearchService precedent, so this class holds no BaseHandler reference.</param>
    public CrossMediaFallback(PluginConfiguration config, ILogger logger, PlaybackLaunchBuilder launch, int requestTimeoutMs)
    {
        _config = config;
        _logger = logger;
        _launch = launch;
        _requestTimeoutMs = requestTimeoutMs;
    }

    /// <summary>
    /// JF-412: best fuzzy match that is NOT an embedded-containment winner. The single
    /// match shape (find best, refuse if embedded) aborted the whole tier on a degenerate
    /// winner: live shape "walls for cup" over the real catalog ranks album "O" first at 90
    /// (the JF-408/478 incident class, correctly refused) with "Waltz for Koop" next at 61
    /// (plain partial-ratio; the 3-arg FindBestMatchWithScore carries no phonetic boost),
    /// above threshold, and the old code answered not-found. The guard must block only the
    /// embedded candidate: walk the best-match results, skipping every embedded winner, and
    /// take the first eligible one. The loop is load-bearing: FindBestMatchWithScore keeps
    /// the maxLenDiff length-band filter and its first-crossing-90 early exit, which
    /// RankMatches would change. Same-name ties pick arbitrarily (JF-341). Bounded: each
    /// iteration removes one candidate, and degenerate embedded winners are rare. NOTE (JF-776 gate-marker): the acceptanceBar widens the re-scan set - every containment-class reading scoring >=90 that fails the bar refuses one at a time, each refusal re-scanning all remaining candidates with a fresh ScoringName romanization; worst case O(N^2) on a many-suffix kana catalog (unbounded romanization cost on the request budget; the memoization skip was recorded).
    /// JF-776 (B1): <paramref name="acceptanceBar"/> extends the same walk to the
    /// kana-origin bars (both album arms pass
    /// <see cref="AlbumPlayService.PassesKanaOriginAlbumAcceptance(string, BaseItem)"/> when armed). The
    /// bar's pre-JF-776 shape was refuse-and-STOP at the single best, which shadowed an
    /// exact match behind a containment-class reading: FindBestMatchWithScore early-exits
    /// at the FIRST >= 90 winner, so a suffixed sibling listed before the exact album
    /// ('ヨルニカケルデラックス' before 'ヨルニカケル', GetItemList with no OrderBy, the
    /// JF-427 note) won the walk, the band refused it, and the exact album never got
    /// consulted. A bar refusal now skips the refused winner exactly as the embedded
    /// guard does; a refused library with no alternate above threshold still lands in
    /// the caller's honest miss (the JF-661/JF-662 bait pins).
    /// </summary>
    /// <param name="query">The query string.</param>
    /// <param name="candidates">The candidate pool.</param>
    /// <param name="selector">The scoring selector (the reading-side resolver at the album arms).</param>
    /// <param name="threshold">The minimum accepting score.</param>
    /// <param name="acceptanceBar">Optional extra acceptance predicate (the kana-origin
    /// collision bar); a winner it refuses is removed and the walk continues.</param>
    /// <returns>The first winner that clears the threshold and both guards, or null.</returns>
    public (BaseItem Item, int Score)? FindBestNonEmbeddedMatch(
        string query, IReadOnlyList<BaseItem> candidates, Func<BaseItem, string> selector, int threshold,
        Func<BaseItem, bool>? acceptanceBar = null)
    {
        var remaining = new List<BaseItem>(candidates);
        while (remaining.Count > 0)
        {
            var best = FuzzyMatcher.FindBestMatchWithScore(query, remaining, selector);
            if (best is not { } match || match.Score < threshold)
            {
                return null;
            }

            if (Util.ArtistSearch.IsEmbeddedContainment(query, selector(match.Item)))
            {
                // Information, not Debug: the JF-408/478 device correlations (corr=80bb4642)
                // were read from exactly these refusal lines; keep them visible.
                _logger.LogInformation(
                    "Embedded-containment match '{Name}' score={Score} for query='{Query}' skipped (JF-408/478/JF-412), walking down the ranking",
                    selector(match.Item), match.Score, query);
                remaining.Remove(match.Item);
                continue;
            }

            if (acceptanceBar is not null && !acceptanceBar(match.Item))
            {
                // Information, not Debug: same triage visibility as the embedded
                // skip (the JF-408/478 device correlations were read from these
                // refusal lines), and the DISPLAY name rides alongside the
                // compared reading so an operator correlating by what the user
                // said still finds the line. Deliberately mechanism-generic (the
                // walk is shared infrastructure): the refusing predicate's own
                // semantics live in its documentation, not in this line.
                _logger.LogInformation(
                    "Acceptance-bar refusal for query='{Query}': match '{Name}' (reading '{Reading}') score={Score} skipped, walking down the ranking (JF-661/JF-662/JF-776)",
                    query, match.Item.Name, selector(match.Item), match.Score);
                remaining.Remove(match.Item);
                continue;
            }

            return match;
        }

        return null;
    }

    /// <summary>
    /// Shared word-count guard for BOTH cross-media fallback gates (artist and album):
    /// tokenizes the slot text with the locale stop-word set and rejects queries whose
    /// content words exceed <see cref="CrossMediaArtistMaxWords"/> (a long query is a
    /// poor artist AND a poor album guess; JF-295's original rationale, JF-446 consolidation,
    /// JF-345 extension to the album gate). The guard counts spoken WORDS that carry
    /// content, not the tokenizer's alphanumeric fragments: a stylized name with
    /// intra-word punctuation ("P!nk") splits into two tokens but is ONE spoken word,
    /// and counting fragments rejected the JF-479 device shape "dei P!nk floyd"
    /// (article stripped + one spoken name + surname = 2 content words) as three.
    /// The <paramref name="tokens"/> out param keeps the fragment-level tokenize output
    /// (the join the artist gate searches); only the COUNT is word-level.
    /// </summary>
    /// <param name="slotText">The raw slot text.</param>
    /// <param name="locale">The request locale (stop-word set selection).</param>
    /// <param name="fallbackNoun">The fallback noun for the skip log ("artist"/"album"/"video").</param>
    /// <param name="logLabel">Log label.</param>
    /// <param name="tokens">The content-word tokens when the guard passes.</param>
    /// <returns>True when the query is short enough to attempt the fallback.</returns>
    public bool PassesCrossMediaWordGuard(string slotText, string locale, string fallbackNoun, string logLabel, out string[] tokens)
    {
        tokens = Util.KeywordMatcher.Tokenize(slotText, locale);
        int contentWords = CountContentWords(slotText, locale);
        if (contentWords == 0 || contentWords > CrossMediaArtistMaxWords)
        {
            _logger.LogDebug(
                "{Label}: skipping {Noun} fallback, {Count} content words in '{Query}' (guard {Max})",
                logLabel, fallbackNoun, contentWords, slotText, CrossMediaArtistMaxWords);
            return false;
        }

        return true;
    }

    /// <summary>
    /// How many whitespace-delimited words of the slot text carry content (their
    /// tokenized form is non-empty, i.e. they are not pure stop words). This is the
    /// word-count the cross-media guard judges on: punctuation inside a spoken word
    /// ("P!nk", "AC/DC") must not split one name into two words against the cap.
    /// JF-479.
    /// </summary>
    /// <param name="slotText">The raw slot text.</param>
    /// <param name="locale">The request locale (stop-word set selection).</param>
    /// <returns>The number of content-carrying spoken words.</returns>
    private static int CountContentWords(string slotText, string locale)
        => slotText
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Count(w => Util.KeywordMatcher.Tokenize(w, locale).Length > 0);

    /// <summary>
    /// Gets the effective cross-media artist suggestion behavior for a user, falling back to
    /// the global default. Per-user setting (when explicitly set, i.e. non-null) takes
    /// precedence. Controls whether a sub-strict-threshold artist match (found when a
    /// song/album wasn't) is offered for confirmation, auto-served, or ignored.
    /// </summary>
    public CrossMediaArtistSuggestion GetCrossMediaArtistSuggestion(Entities.User? user)
    {
        if (user?.CrossMediaArtistSuggestion is { } userMode)
        {
            _logger.LogDebug("CrossMediaArtistSuggestion: user={UserId} mode={Mode} source=PerUser", user.Id, userMode);
            return userMode;
        }

        _logger.LogDebug("CrossMediaArtistSuggestion: user={UserId} mode={Mode} source=GlobalDefault", user?.Id, _config.DefaultCrossMediaArtistSuggestion);
        return _config.DefaultCrossMediaArtistSuggestion;
    }

    /// <summary>
    /// Builds the cross-media artist OFFER response (Ask): "I didn't find a song/album
    /// '{query}'. Did you mean the artist {artist}?". Keeps the session open carrying the
    /// single best artist in the standard disambiguation session state, so YesIntentHandler
    /// routes a "yes" to PlayArtist unchanged. Also stashes the original not-found query +
    /// media type so NoIntentHandler can produce the correct clean not-found when the user
    /// declines (otherwise "no" would say "no more matches", which is wrong here). Single
    /// candidate only (per JF-363 design).
    /// </summary>
    /// <param name="query">The not-found song/album query (the raw slot value).</param>
    /// <param name="artist">The single best artist match to offer.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="notFoundMediaType">The media type the user originally asked for:
    /// exactly <see cref="DisambiguationHelper.MediaTypeSong"/> or
    /// <see cref="DisambiguationHelper.MediaTypeAlbum"/> (the wire value NoIntentHandler
    /// switches on for the decline response).</param>
    public SkillResponse BuildCrossMediaArtistOfferAsk(string query, BaseItem artist, string locale, string notFoundMediaType)
    {
        // Const guard (JF-446 simplify): the attribute written below is compared verbatim
        // by NoIntentHandler's decline path, so only the two MediaType consts are valid.
        if (notFoundMediaType != DisambiguationHelper.MediaTypeSong
            && notFoundMediaType != DisambiguationHelper.MediaTypeAlbum)
        {
            _logger.LogWarning(
                "CrossMediaArtistSuggestion: unexpected notFoundMediaType '{MediaType}' (must be MediaTypeSong or MediaTypeAlbum); the decline path will speak the song not-found",
                notFoundMediaType);
        }

        return BuildCrossMediaOfferAsk(
            query, artist, locale,
            "CrossMediaArtistOfferSsml", "CrossMediaArtistOffer",
            DisambiguationHelper.MediaTypeArtist, notFoundMediaType,
            "CrossMediaArtistSuggestion");
    }

    /// <summary>
    /// JF-865: builds the cross-media VIDEO offer response (Ask): "I didn't find a
    /// song '{query}'. Did you mean the movie {name}?". The JF-363 offer shape with
    /// the VIDEO discriminator: <c>disambig_type=video</c> routes a "yes" through
    /// YesIntentHandler's existing video confirm leg (which launches the item), so
    /// no new yes-path plumbing exists here. The decline keys carry the SONG media
    /// type unconditionally: the video leg only fires from a confirmed song miss
    /// (the sole caller contract), so a "no" speaks today's
    /// <c>NotFoundSongByName</c>, byte-identical to the pre-JF-865 miss path.
    /// </summary>
    /// <param name="query">The not-found song query (the slot value the decline speech names).</param>
    /// <param name="video">The single best video match to offer.</param>
    /// <param name="locale">The request locale.</param>
    public SkillResponse BuildCrossMediaVideoOfferAsk(string query, BaseItem video, string locale)
    {
        return BuildCrossMediaOfferAsk(
            query, video, locale,
            "CrossMediaVideoOfferSsml", "CrossMediaVideoOffer",
            DisambiguationHelper.MediaTypeVideo, DisambiguationHelper.MediaTypeSong,
            "CrossMediaVideoOffer");
    }

    /// <summary>
    /// JF-865 (simplify fold): the ONE cross-media offer-ask shape shared by the
    /// artist and video builders, i.e. the JF-363 Ask (the family's
    /// FuzzySuggestionReprompt), the single-candidate disambiguation state under the
    /// offer's discriminator, the crossmedia_notfound_* decline pair, and the JF-398
    /// flow supersession. The wiring that must not drift between the offer surfaces
    /// lives HERE once; the public builders keep their per-leg signatures, docs, and
    /// guards.
    /// </summary>
    private SkillResponse BuildCrossMediaOfferAsk(
        string query,
        BaseItem item,
        string locale,
        string ssmlKey,
        string plainKey,
        string disambigType,
        string notFoundMediaType,
        string logLabel)
    {
        SkillResponse response = SpeechBuilder.AskLocalized(
            ssmlKey, plainKey, "FuzzySuggestionReprompt", locale, query, item.Name);

        var matchInfos = new List<DisambiguationHelper.MatchInfo>
        {
            new() { Id = item.Id.ToString(), Name = item.Name }
        };

        response.SessionAttributes = DisambiguationHelper.BuildAttributes(
            matchInfos,
            0,
            disambigType,
            DisambiguationHelper.ActionPlay,
            // JF-363: carry the original not-found request so NoIntentHandler can decline to
            // the right "song/album not found" instead of the generic "no more matches".
            (DisambiguationHelper.AttrCrossmediaQuery, query),
            (DisambiguationHelper.AttrCrossmediaType, notFoundMediaType));

        // JF-398: activating a cross-media offer (a disambiguation flavor)
        // supersedes any other flow's state. JF-1001 review: the play-compat
        // rule applies here too (the offer writes no action key, so a stale
        // enqueue/play_next action from an earlier ask must be superseded).
        var offerActiveKeys = DisambiguationHelper.ActiveKeysForAction(DisambiguationHelper.ActionPlay)
            .Concat(new[]
            {
                DisambiguationHelper.AttrCrossmediaQuery,
                DisambiguationHelper.AttrCrossmediaType
            })
            .ToArray();
        ConversationalFlows.MarkOthersInactive(response, offerActiveKeys);

        _logger.LogDebug(
            "{LogLabel}: offering {MediaType} '{ItemName}' for not-found query='{Query}' (decline type={Type})",
            logLabel, disambigType, item.Name, query, notFoundMediaType);
        return response;
    }

    /// <summary>
    /// Build an AudioPlayer response that plays an artist's songs, sorted by popularity
    /// with optional shuffle and progressive queue continuation.
    /// Shared by PlaySongIntentHandler, PlayAlbumIntentHandler, and others that fall back
    /// to artist playback when the primary media-type search finds nothing.
    /// </summary>
    /// <param name="artistId">The artist's Jellyfin ID.</param>
    /// <param name="artistName">The artist's display name (for messages and logging).</param>
    /// <param name="jellyfinUser">The Jellyfin user for queries.</param>
    /// <param name="user">The Alexa user.</param>
    /// <param name="session">The current session.</param>
    /// <param name="context">The Alexa context.</param>
    /// <param name="locale">The locale for response strings.</param>
    /// <param name="libraryManager">Library manager for querying items.</param>
    /// <param name="userDataManager">User data manager for resume-position lookup.</param>
    /// <param name="queueManager">Optional per-device queue manager for crash recovery.</param>
    /// <param name="logLabel">Label for log messages (e.g. "PlaySong fallback").</param>
    /// <param name="announcement">Optional speech to announce before playback.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A skill response with AudioPlayer directive, or a "no songs" tell.</returns>
    public async Task<SkillResponse> BuildArtistSongsResponseAsync(
        Guid artistId,
        string artistName,
        JellyfinUser jellyfinUser,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        Playback.DeviceQueueManager? queueManager,
        string logLabel,
        string? announcement = null,
        CancellationToken cancellationToken = default)
    {
        // The ONE paged artist-songs fetch (JF-981): the head's page query as a
        // local function so the all-blocked advance loop below re-runs the exact
        // same shape (PopularitySort + library scope) at the advancing raw
        // offsets.
        async Task<IReadOnlyList<BaseItem>> FetchArtistPageAsync(int offset)
        {
            var artistSongsQuery = new InternalItemsQuery()
            {
                User = jellyfinUser,
                Recursive = true,
                // JF-358: IncludeItemTypes=Audio, not MediaTypes=Audio (see PlayArtistSongsIntentHandler).
                IncludeItemTypes = new[] { BaseItemKind.Audio },
                OrderBy = PopularitySort,
                DtoOptions = new DtoOptions(true),
                ArtistIds = new[] { artistId },
                StartIndex = offset,
                Limit = ProgressiveQueueConstants.GetInitialFetchSize()
            };
            LibraryFilter.ApplyLibraryFilter(artistSongsQuery, user, libraryManager);

            return await RetryAsync(
                () => libraryManager.GetItemList(artistSongsQuery),
                logLabel + ":GetArtistSongs",
                cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<BaseItem> artistItems = await FetchArtistPageAsync(0).ConfigureAwait(false);

        _logger.LogDebug("{Label}: fetched {Count} songs for artist='{Artist}'", logLabel, artistItems.Count, artistName);

        if (artistItems.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoSongsForArtist", locale, artistName));
        }

        // JF-981 (the coupled-seam design, the album head's INDEX CONTRACT applied
        // to the sort-state/startIndex coupling this method carries): the playable
        // copy feeds the in-memory sort, the resume index, the shuffle arm, the
        // queue, and the launch, while the continuation seed below keeps the RAW
        // page count as its database offset and drives the maybe-more bar with the
        // RAW count. Coherence: the tail's PopularitySort batches continue the
        // database sequence at that raw offset exactly as before (the in-memory
        // re-sort only ever permuted the page's own rows), the queue never holds a
        // blocked id, and the resume index only ever indexes the filtered lists.
        // The tail (QueueContinuationFetcher.FetchArtistSongs) applies the same
        // filter to its batches. An ALL-BLOCKED FIRST page is not the catalog's
        // verdict (code-review JF-981): the head advances until a page carries a
        // playable row or the raw source ends, keeping rawConsumedRows the
        // running database offset; only a catalog with no playable row anywhere
        // answers the existing zero-results wording.
        List<BaseItem> playableItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(artistItems, _logger, logLabel);
        int rawConsumedRows = artistItems.Count;
        while (playableItems.Count == 0
            && artistItems.Count > 0
            && QueueContinuationFetcher.MoreRawRowsRemain(rawConsumedRows, artistItems.Count, Util.SearchService.UnknownTotal))
        {
            _logger.LogDebug(
                "{Label}: page at offset {Offset} held only unplayable tracks (JF-981); advancing to the next page",
                logLabel, rawConsumedRows);
            IReadOnlyList<BaseItem> nextPage = await FetchArtistPageAsync(rawConsumedRows).ConfigureAwait(false);
            rawConsumedRows += nextPage.Count;
            artistItems = nextPage;
            playableItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(nextPage, _logger, logLabel);
        }

        if (playableItems.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoSongsForArtist", locale, artistName));
        }

        var (sortedItems, startIndex, _) = ResumeMath.SortAndFindResumeIndex(
            playableItems, jellyfinUser, userDataManager, resumePosition: false);

        if (_config.ShuffleArtistSongs)
        {
            var shuffled = sortedItems.ToList();
            Shuffler.Shuffle(shuffled);
            sortedItems = shuffled;
            startIndex = 0;
        }

        List<QueueItem> queueItems = new List<QueueItem>();
        for (int i = startIndex; i < sortedItems.Count; i++)
        {
            queueItems.Add(new QueueItem { Id = sortedItems[i].Id });
        }

        // JF-699 item 5: launch build BEFORE any queue/session/continuation write
        // (the ordering policy lives on EnsureStreamTokenDeliverable; a refusal
        // throws, so these writes must not land for a launch that will not happen).
        string itemId = sortedItems[startIndex].Id.ToString();
        _logger.LogDebug(
            "{Label}: returning AudioPlayer, itemId={ItemId}, startIndex={StartIndex}, queueSize={QueueSize}",
            logLabel, itemId, startIndex, queueItems.Count);
        SkillResponse response = _launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, _launch.GetStreamUrl(itemId, user), itemId, sortedItems[startIndex], user, context, announceLocale: locale);

        session.NowPlayingQueue = queueItems;
        session.FullNowPlayingItem = sortedItems[startIndex];

        // Persist queue to device storage for crash recovery
        queueManager?.SetQueue(
            context.System.Device.DeviceID,
            sortedItems.Skip(startIndex).Select(i => i.Id.ToString()).ToList(),
            0);

        // The ONE maybe-more bar shared with the album/book heads (JF-753), in its
        // always-end-unknown form (GetItemList has no count). JF-981: both reads
        // below are deliberately RAW (rawConsumedRows and the last raw page,
        // never the playable copy): the seed's StartIndex is the database offset
        // the tail's PopularitySort batches continue from, and the blocked rows
        // the filter removed still occupy their slots in that ordering.
        if (QueueContinuationFetcher.MoreRawRowsRemain(rawConsumedRows, artistItems.Count, Util.SearchService.UnknownTotal))
        {
            QueueContinuationStore.Set(
                session.UserId,
                context.System.Device.DeviceID,
                new QueueContinuation
                {
                    SourceType = "Artist",
                    ArtistId = artistId,
                    StartIndex = rawConsumedRows,
                    TotalCount = Util.SearchService.UnknownTotal,
                    UserId = jellyfinUser.Id,
                    SortOrder = PopularitySort,
                    Shuffle = _config.ShuffleArtistSongs,
                    // JF-674: identity = the queue page just installed (see MintedQueueItemIds).
                    MintedQueueItemIds = QueueContinuation.QueueIdsOf(queueItems)
                });
        }

        PlaybackLaunchBuilder.AttachAnnounceIfLaunched(response, announcement);

        return response;
    }

    /// <summary>
    /// JF-440: the ONE single-song play shape (was the 4th/5th inline copy across
    /// handlers): one-song session queue, full-item bookkeeping, stale progressive
    /// continuation cleared (a one-song queue replacing an artist's progressive queue
    /// must not let the OLD artist resume after the song), AudioPlayer response with
    /// the optional announcement overriding the speech. Crash-recovery SetQueue is
    /// deliberately NOT persisted: every single-song site historically skips it and a
    /// one-song queue is trivially re-requestable (the divergence is tracked in JF-440's
    /// notes; normalize rather than silently change crash-recovery behavior).
    /// </summary>
    /// <param name="song">The audio item to play.</param>
    /// <param name="user">The plugin user.</param>
    /// <param name="session">The Alexa session.</param>
    /// <param name="context">The Alexa context.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="announcement">Optional spoken announcement replacing the default speech.</param>
    /// <returns>The AudioPlayer play response.</returns>
    public SkillResponse BuildSingleSongResponse(
        BaseItem song,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        string? announcement = null)
    {
        // JF-699 item 5: launch build BEFORE the session/continuation writes (the
        // ordering policy lives on EnsureStreamTokenDeliverable; see the artist path
        // above).
        string itemId = song.Id.ToString();
        SkillResponse response = _launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, _launch.GetStreamUrl(itemId, user), itemId, song, user, context, announceLocale: locale);

        session.NowPlayingQueue = new List<QueueItem> { new() { Id = song.Id } };
        session.FullNowPlayingItem = song;
        QueueContinuationStore.Remove(session.UserId, context.System.Device.DeviceID);

        PlaybackLaunchBuilder.AttachAnnounceIfLaunched(response, announcement);

        return response;
    }

    /// <summary>
    /// JF-439/JF-440 inverse cross-media fallback: no artist matched, so try the song
    /// index with the musician value (the NLU coin-flips musician-shaped song titles
    /// into artist intents). Serves the best song above
    /// <see cref="CrossMediaSongThreshold"/> with a FoundSongInstead announcement;
    /// returns null (caller falls through to its clean not-found) when the index is
    /// absent/warming (an opportunistic fallback must never worsen the not-found
    /// path) or nothing clears the bar. NO word-count guard by design: a spaceless
    /// CJK title tokenizes to one token (JF-439 review).
    /// JF-654: for a kana-origin query the coverage bar composes with the song-side
    /// kana bar (one shared definition, SongIndexSearch
    /// .PassesKanaOriginSongAcceptance(string, BaseItem, double);
    /// the bar's evidence, the length band, and the live wrong-accept it kills are
    /// documented there). JF-777: the bar rides the chain as the JF-776 B1
    /// refuse-and-continue walk (the album arms' pattern) instead of the
    /// head-check refuse-and-stop, which shadowed an exact song behind a
    /// space-separated suffixed sibling the DB/scorer listed first (the pick's
    /// containment-class early exit is order-dependent, the JF-427 note); the
    /// scored chain arrives best-first, so removing a refused winner and
    /// re-running the pick is the index advance, and a bait with no
    /// bar-passing alternate above the threshold still lands the caller's
    /// honest not-found (the JF-654 bait pins). The kana-origin flag defaults
    /// to self-computed
    /// from the input pre-romanization (the TryEntityFallbackAsync shape), which
    /// is exact for every caller that passes the RAW slot value; the ONE
    /// exception that must pass it explicitly is PlayArtistSongsIntentHandler,
    /// whose entry already romanized its slot (JF-643), so the raw script
    /// evidence is gone by the time this method runs and self-computing here
    /// would see Latin and leave the bar inert (JF-654 review round 2).
    /// </summary>
    /// <param name="musician">The raw musician slot value.</param>
    /// <param name="user">The plugin user.</param>
    /// <param name="session">The Alexa session.</param>
    /// <param name="context">The Alexa context.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="songIndex">The song n-gram index (null in minimal setups).</param>
    /// <param name="libraryManager">Library manager for the library-filter walk.</param>
    /// <param name="cancellationToken">Shutdown token.</param>
    /// <param name="kanaOrigin">JF-654: whether the slot value contained kana.
    /// Null (the default) self-computes from the input BEFORE this method's own
    /// romanization; pass a value only from a caller whose input is already
    /// romanized (see the summary).</param>
    /// <returns>The play response, or null to fall through to the caller's not-found.</returns>
    public SkillResponse? TrySongFallback(
        string musician,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        ISongNgramIndex? songIndex,
        ILibraryManager libraryManager,
        string logLabel,
        CancellationToken cancellationToken,
        bool? kanaOrigin = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (songIndex == null)
        {
            return null;
        }

        // JF-654: the kana-origin flag is read BEFORE the romanization below
        // erases the script evidence, unless the caller pinned it (a caller whose
        // input arrived pre-romanized).
        bool kana = kanaOrigin ?? ArtistSearch.IsKanaOriginQuery(null, musician);

        // JF-643: the tokens feed the Latin-built n-gram index and KeywordMatcher,
        // so the query-side romanization happens before tokenization.
        musician = KatakanaRomanizer.Romanize(musician);

        var keywordTokens = KeywordMatcher.Tokenize(musician, locale);
        if (keywordTokens.Length == 0)
        {
            return null;
        }

        // The index's topParentMap holds PHYSICAL library folder ids; ResolveForUser
        // emits the union of both id spaces, so the membership test matches the index
        // maps (JF-439/JF-455) and returns null when the user is unrestricted.
        Guid[]? topParentIds = LibraryFilter.ResolveForUser(user, libraryManager, _logger);

        List<(BaseItem Item, double Score)> scored;
        try
        {
            scored = songIndex.SearchWithPhoneticFallback(keywordTokens, locale, topParentIds, _config.PhoneticSongSearchEnabled);
        }
        catch (Exceptions.SkillWarmingUpException)
        {
            // The warming gate's refusal answers the ORIGINAL request; this
            // opportunistic fallback must not convert a not-found into a warming Tell.
            _logger.LogDebug("{Label}: song fallback skipped, song index warming", logLabel);
            return null;
        }

        // JF-654/JF-777: the song-side kana bar rides the chain as the acceptance
        // predicate of the refuse-and-continue walk (see the method doc); the
        // bar's query codes encode ONCE and only when armed (the encode-once
        // idiom the codes-carried overloads document), so disarmed (Latin)
        // requests pay no encode at all.
        Func<BaseItem, double, bool>? songBar = null;
        if (kana)
        {
            var queryCodes = DoubleMetaphone.Encode(musician);
            songBar = (song, score) => Util.SongIndexSearch.PassesKanaOriginSongAcceptance(queryCodes, musician.Length, song, score);
        }

        if (scored.Count == 0)
        {
            _logger.LogDebug(
                "{Label}: song fallback rejected for query='{Query}' (best score 0 over 0 candidates, bar={Bar})",
                logLabel, musician, CrossMediaSongThreshold);
            return null;
        }

        int head = 0;
        while (true)
        {
            if (head >= scored.Count)
            {
                // The walked-out terminal state (every candidate refused by the
                // bar; the head only advances on a refusal), the same
                // exhaustion line the SearchMedia walk logs. The empty-pool
                // exit above and the below-threshold leg keep their Debug
                // shapes.
                _logger.LogInformation(
                    "{Label}: kana bar refused every song candidate for query='{Query}', no match (JF-777)",
                    logLabel, musician);
                return null;
            }

            if (scored[head].Score < CrossMediaSongThreshold)
            {
                _logger.LogDebug(
                    "{Label}: song fallback rejected for query='{Query}' (best score {Score:F0} over {Count} candidates, bar={Bar})",
                    logLabel, musician, scored[head].Score, scored.Count, CrossMediaSongThreshold);
                return null;
            }

            if (songBar != null && !songBar(scored[head].Item, scored[head].Score))
            {
                _logger.LogInformation(
                    "{Label}: kana-origin query '{Query}' matched song '{SongName}' at score {Score:F0} without a length-banded Double Metaphone collision or a near-exact plain score, skipping and walking down the ranking (JF-654/JF-777)",
                    logLabel, musician, scored[head].Item.Name, scored[head].Score);
                head++;
                continue;
            }

            break;
        }

        BaseItem song = scored[head].Item;
        _logger.LogInformation(
            "Song fallback found '{SongName}' itemId={ItemId} (score={Score:F0}) for query='{Query}'",
            song.Name, song.Id, scored[head].Score, musician);

        return BuildSingleSongResponse(
            song, user, session, context, locale,
            // JF-345: the third cross-media substitution announcement joins the flag
            // (an artist-intent request served a song is the same substitution class).
            announcement: _config.AnnounceCrossMediaSubstitution
                ? ResponseStrings.Get("FoundSongInstead", locale, song.Name)
                : null);
    }

    /// <summary>
    /// JF-471: decision-point acceptance for an artist handed back by
    /// <see cref="Util.ArtistSearch.SearchAsync"/> on a path that AUTO-PLAYS an album
    /// (PlayAlbum's album-by-artist resolution). The fuzzy tiers police their own
    /// results (tier-1 containment scores at least ContainmentScore by construction;
    /// tiers 2-4 accept only through <see cref="FuzzyMatcher"/> with the user's
    /// threshold, phonetic bonus, and the JF-381 collision floor), but the JF-437
    /// word-coverage tier (1.5) is a free pass: it returns any artist whose name
    /// word-set is a subset of the query's content words with NO score requirement.
    /// A judgment-less caller then silently plays an unrelated artist's album (live
    /// 2026-09-03 corr=38498471: the album span of "riproduci album dark side of the
    /// moon" was stolen into the musician slot by Amazon entity resolution (JF-469),
    /// tier 1.5 matched the band "Dark Dark Dark" (name word "dark" inside the
    /// query's {dark, side, moon}) at honest score 42 with NO phonetic collision,
    /// and the skill played that band's album with no announcement). PlayArtistSongs
    /// judges tier results downstream (JF-377 downgrade, JF-420 gate); this helper
    /// gives the album path the equivalent decision-point predicate.
    /// <para>
    /// The check IS the matcher, never a handler-side re-implementation of its
    /// semantics (the JF-420.3 lesson: private copies of matcher scoring drifted by
    /// 30+ points). Same overload, same threshold, same phonetic lookup the tiers
    /// use, so everything the fuzzy tiers themselves accepted still passes:
    /// containment/exact ("pink floyd"), ASR truncation ("crash" ->
    /// "Crash Test Dummies"), qualifier queries ("miles davis live"), and the JF-381
    /// phonetic accent-drift class ("cup" -> "Koop", length-banded collision floored
    /// above ContainmentScore).
    /// </para>
    /// <para>
    /// Two documented corners (JF-471 review): (1) the bar is the USER's threshold,
    /// and tier-1 containment matches were never threshold-gated before, so a user
    /// who sets FuzzyMatchThreshold above ContainmentScore (90) now sees containment
    /// matches refused HERE while PlayArtistSongs still auto-plays them (its bars
    /// are fixed constants); that is the user's own bar being respected, JF-363
    /// semantics. (2) In the disabled-index corner (IsReady false after
    /// MaxLoadAttempts) the chain takes the database branch whose tiers score with
    /// the PLAIN overload while this gate scores with the phonetic one; the
    /// divergence is fail-open only (the phonetic overload computes the identical
    /// PartialRatio plus an optional boost), so the gate can never refuse a match
    /// the plain tiers accepted.
    /// </para>
    /// </summary>
    /// <param name="artist">The chain's representative match (the first result).</param>
    /// <param name="query">The raw query the chain searched (the musician slot value).</param>
    /// <param name="user">The skill user (fuzzy threshold override).</param>
    /// <param name="artistIndex">The PINNED index view the search ran on, so the
    /// phonetic codes come from the SAME snapshot (JF-448); null degrades to the
    /// plain text overload, mirroring the database search path.</param>
    /// <returns>True when the match independently survives the fuzzy/phonetic
    /// acceptance the tiers themselves enforce. <paramref name="score"/> carries the
    /// acceptance score (0 when the matcher's length band excluded the candidate) for
    /// decision-point triage logs.</returns>
    public bool PassesArtistMatchAcceptance(
        BaseItem artist,
        string query,
        Entities.User? user,
        IArtistIndex? artistIndex,
        out int score,
        bool kanaOrigin = false)
    {
        int threshold = FuzzyMatcher.GetDefaultThreshold(user);

        // The pinned-index scoring ternary rides the shared helper (review round 2,
        // finding 3); the overload shape is identical to the tiers' own scoring.
        score = Util.ArtistSearch.ScoreBestWithCodes(query, new[] { artist }, artistIndex)?.Score ?? 0;

        // Latin queries (kanaOrigin false) keep the bare-threshold behavior
        // byte-identical; kana-origin adds the REAL code-collision requirement (one
        // shared definition in Util.ArtistSearch.PassesKanaOriginAcceptance).
        return !kanaOrigin
            ? score >= threshold
            : Util.ArtistSearch.PassesKanaOriginAcceptance(query, artist, score, threshold, artistIndex);
    }

    /// <summary>
    /// Entity fallback for greedy <c>AMAZON.SearchQuery</c> intents that misroute an
    /// artist query (e.g. it-IT "di miles davis" captured as a mood). Strips locale
    /// stop-words via <see cref="KeywordMatcher.Tokenize"/> (all 11 language prefixes of
    /// the 17 locales since JF-389; English stop words are stripped under every locale
    /// since JF-384), reuses
    /// the phonetic artist search pipeline, and respects the cross-media word-count guard
    /// (<see cref="CrossMediaArtistMaxWords"/>) and threshold. Returns null when no
    /// confident match is found so the caller falls through to its own not-found response.
    /// JF-464: returns null immediately when the global music flag
    /// (<see cref="PluginConfiguration.MusicEnabled"/>) is off: the fallback plays artist
    /// songs, and every caller must inherit that gate here rather than re-wire it.
    /// JF-446: the ONE cross-media artist gate. PlaySong and PlayAlbum route their
    /// no-results fallback here instead of inline copies (the copies counted RAW words,
    /// so an article-carrying elicit answer like "di pink floyd" dead-ended at the guard,
    /// and accepted via non-phonetic scoring, so ASR drift in [60,85) like "cup" for
    /// "Koop" never played). Acceptance scores through the SAME phonetic matcher the
    /// musician-slot path uses (FuzzyMatcher's Double Metaphone overload): a
    /// length-banded code collision floors at PhoneticFloorScore = 91 (ContainmentScore
    /// 90 + 1), above the strict bar of max(normal, 85) while the user's threshold
    /// stays at or below 91; a user threshold above 91 drops the floored collision
    /// into the sub-strict band instead, so accent drift plays while non-phonetic
    /// plausible matches stay in the JF-363
    /// Confirm/AutoServe band. The band is opt-in via <paramref name="notFoundMediaType"/>
    /// because its decline path must speak a media-type not-found: FindSong re-prompts
    /// for the title instead (not a terminal song not-found) and PlayMoodMusic declines
    /// to NotFoundMood, so neither can reuse the band's decline contract.
    /// JF-660: the kana-origin flag defaults to self-computed from the slot text
    /// pre-romanization, exact for PlayMoodMusic's mood and NEARLY exact for
    /// PlayByGenre's genre (the self-compute reads no ER canonical, so an
    /// ER-matched kana genre keeps the bar live where a canonical-aware flag
    /// would inert it; the divergence is fail-safe, the stricter direction).
    /// The callers whose entry already romanized the slot
    /// (PlaySong's song title, FindSong's keywords, PlayAlbum's album, all JF-643)
    /// MUST pin the flag captured on their raw values: self-computing on their
    /// pre-romanized input sees Latin and leaves the JF-652 artist bar inert (live
    /// leak, deployed a7d42b09: the kana song miss 'ビートルズ' was romanized to
    /// 'bitoruzu' before this gate, the flag computed false, and the JF-363 band
    /// offered the plain-fuzzy artist 'Sator' instead of the honest song not-found).
    /// </summary>
    /// <param name="notFoundMediaType">When non-null (<see cref="DisambiguationHelper.MediaTypeSong"/>
    /// or <see cref="DisambiguationHelper.MediaTypeAlbum"/>), enables the JF-363
    /// sub-strict band: a single best artist scoring in [normalThreshold, strict) is
    /// offered for confirmation (or auto-served per config), and the offer's decline
    /// speaks the media-type not-found. Null keeps the pre-band behavior (clean miss).</param>
    /// <param name="kanaOrigin">JF-660: the flag captured on the caller's RAW
    /// PRE-romanization slot value (the JF-659 canonical invariant is the caller's
    /// to compute, it holds the slot; computing it on a romanized local is always
    /// false and silently disarms the bar). Null (the default) self-computes from
    /// <paramref name="slotText"/> BEFORE this method's own romanization; pin a
    /// value only from a caller whose input is already romanized (see the summary).</param>
    public async Task<SkillResponse?> TryEntityFallbackAsync(
        string slotText,
        JellyfinUser jellyfinUser,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        Playback.DeviceQueueManager? queueManager,
        IArtistIndex? artistIndex,
        string logLabel,
        CancellationToken cancellationToken,
        string? notFoundMediaType = null,
        bool? kanaOrigin = null)
    {
        // Restored from the deleted PlaySong/PlayAlbum inline copies (JF-446 review):
        // the gate's entry point must name the query it is about to interpret.
        _logger.LogDebug(
            "{Label}: no results found, trying artist fallback with query='{Query}'",
            logLabel, slotText);

        // JF-643: romanize once at the shared entry so the word guard, the SearchAsync
        // chain, the phonetic confirm, and the word-coverage valve all interpret the
        // same Latin-script query. The raw value above is kept for triage: it is the
        // user's spoken words for the raw-text callers, and already romanized for the
        // pinned callers (downstream speech may speak the romanized form).
        // JF-652: the kana-origin flag is read from the PRE-romanization value,
        // the script evidence the romanization erases, unless the caller pinned it
        // (a caller whose input arrived pre-romanized; the TrySongFallback shape).
        // JF-659: through the ONE shared definition, canonical-less (an ER-matched
        // kana genre on PlayByGenre's raw path keeps the bar live: fail-safe, the
        // stricter direction; see the method doc).
        bool kana = kanaOrigin ?? Util.ArtistSearch.IsKanaOriginQuery(null, slotText);
        slotText = KatakanaRomanizer.Romanize(slotText);

        // JF-464: the fallback's whole payoff is playing music (artist songs), and its
        // artist queries skip FilterByContentAccess, so the global music flag must gate
        // it HERE at the shared entry rather than in any caller's wiring. JF-467: the
        // read is the LIVE Plugin.Instance configuration (IsMusicEnabled), so a
        // standard-API configuration replacement takes effect without a restart.
        if (!IsMusicEnabled)
        {
            _logger.LogInformation(
                "{Label}: artist fallback skipped, music is disabled via configuration, query='{Query}'",
                logLabel, slotText);
            return null;
        }

        if (!PassesCrossMediaWordGuard(slotText, locale, fallbackNoun: "artist", logLabel, out var tokens))
        {
            return null;
        }

        string cleaned = string.Join(' ', tokens);

        // JF-448 (review F2): pin the artist index once for this fallback so the search
        // chain below and the phonetic confirm after it read the SAME publish (a
        // mid-fallback refresh could otherwise serve the artist list of one snapshot
        // against another's phonetic codes). SearchAsync's own capture is idempotent on
        // this view, so no extra hop is added; Pin degrades to live reads when the
        // implementation cannot pin.
        IArtistIndex? pinnedArtistIndex = artistIndex.Pin();

        // JF-715 pool threading (the SearchAsync preloadedPool axis): the chain's
        // in-memory tier-1 materialization and the JF-652 near-tie pool below are
        // the SAME scoped fetch over the SAME pinned view, so it is materialized
        // ONCE here and handed to both consumers. Null on the cold/DB branch,
        // which never reads a pool (the tie leg then re-fetches through the view
        // or falls back to the chain results, the pre-JF-715 shape).
        IReadOnlyList<BaseItem>? scopedPool = pinnedArtistIndex?.IsReady == true
            ? pinnedArtistIndex.GetArtists(LibraryFilter.ResolveForUser(user, libraryManager, _logger))
            : null;

        IReadOnlyList<BaseItem> artists = await ArtistSearch.SearchAsync(
            cleaned, user, libraryManager, pinnedArtistIndex, _logger,
            (q, ct) => RetryAsync(() => libraryManager.GetItemList(q), logLabel + ":GetArtistsFallback", ct),
            locale, cancellationToken, preloadedPool: scopedPool).ConfigureAwait(false);

        if (artists.Count == 0)
        {
            return null;
        }

        // JF-892 (the JF-776 B1 shadowing class, DB path): the tier-1 SearchTerm
        // row list is unordered (GetItemList with no OrderBy, the JF-427 note),
        // so a coincidental-containment candidate listed BEFORE the exact-named
        // artist wins the single-best collapse's early exit at ContainmentScore
        // and the exact artist is never scored; the JF-382 downgrade then demotes
        // the coincidental winner and the no-offer callers answer the clean
        // not-found with the named artist in the library (live shape: query
        // 'goldbug stories' over rows [Bug, Goldbug Stories]). Exact-first
        // ORDERING of the chain results before the collapse, the JF-743
        // PlayAlbum exact-first precedent's shape: a pure stable reordering of
        // the candidate list at THIS acceptance point, never a matcher change
        // (the JF-408 doctrine: ScoreBestWithCodes stays the recall layer). An
        // exact-named candidate is the strongest signal (JF-420.1), and once it
        // is scored first the collapse returns it at 100 before any containment
        // rival's early exit can fire; every downstream gate then judges it as
        // it already judges any exact winner (the JF-382 downgrade cannot demote
        // an exact name, ResolveContainmentTie bypasses on equality). Rivals
        // stay in the list (reorder, not replace) so the tie gates'
        // chain-results pool is unchanged for every non-exact winner.
        BaseItem originalFirstRow = artists[0];
        artists = artists
            .OrderByDescending(a => Util.ArtistSearch.IsExactNameMatch(cleaned, Util.ArtistSearch.QueryNameFor(pinnedArtistIndex, a)))
            .ToList();

        // Information, not Debug: the reorder changed WHICH artist wins the
        // collapse (the debug-logging policy's handler-branching-decision
        // class), and the strict-accept line below cannot distinguish an exact
        // row that was listed first from one this reorder rescued.
        if (!ReferenceEquals(artists[0], originalFirstRow))
        {
            _logger.LogInformation(
                "{Label}: exact-named artist '{ArtistName}' listed behind '{FirstRow}' for query='{Query}', reordered ahead before the single-best collapse (JF-892)",
                logLabel, artists[0].Name, originalFirstRow.Name, cleaned);
        }

        // JF-446 finding 2: accept through the PHONETIC matcher when the artist index is
        // available (the same lookup Search.FuzzyMatchPhonetic and ArtistSearch's own tiers use).
        // Threshold rationale: the strict bar stays Math.Max(normal, CrossMediaArtistThreshold)
        // because this is still a cross-media GUESS (the user asked for another media
        // type), so only near-exact or phonetically-colliding matches auto-play. The
        // phonetic overload is what makes the shared thresholds meaningful: ASR drift
        // ("cup" for "Koop", both code KP) floors at PhoneticFloorScore and plays, while
        // the plain overload scored it below every bar and dead-ended (the defect the
        // inline copies carried).
        var best = Util.ArtistSearch.ScoreBestWithCodes(cleaned, artists, pinnedArtistIndex);
        int normalThreshold = FuzzyMatcher.GetDefaultThreshold(user);
        int threshold = FuzzyMatcher.GetEffectiveThreshold(user, CrossMediaArtistThreshold);
        BaseItem? bestItem = best.HasValue ? best.Value.Item : null;
        int bestScore = best.HasValue ? best.Value.Score : 0;

        // JF-894: only the STRICT-bar winner enters the containment-tie arbitration
        // below (the JF-363 suggestion band and the word-coverage valve carry their
        // own acceptance semantics; a raised user threshold can leave a band-scored
        // winner that is containment-band by score but sub-strict by the user's bar).
        bool strictAccepted = false;

        if (bestItem != null && bestScore >= threshold)
        {
            // JF-652: the kana-origin auto-play bar. A strict-bar score that carries
            // NO real Double Metaphone code collision is the plain-fuzzy class the
            // romaji query shape false-accepts ('ビートルズ' -> 'bitoruzu' accepted
            // 'Sator' at 60), so it is the honest miss here. The collision is checked
            // on the codes (one shared definition in
            // Util.ArtistSearch.PassesKanaOriginAcceptance), never inferred from the
            // score band: plain PartialRatio reaches 91-99 for near-identical strings
            // with no code collision, so a score alone proves no provenance (review
            // round, F1). The collision case goes through the near-tie check:
            // SearchAsync returns a single best, so the runner-up is invisible
            // without a pool rescan (the live 'クイーン' tie between Queen and Keane
            // resolved by iteration order).
            if (kana && !Util.ArtistSearch.PassesKanaOriginAcceptance(cleaned, bestItem, bestScore, normalThreshold, pinnedArtistIndex))
            {
                _logger.LogInformation(
                    "{Label}: kana-origin query '{Query}' matched artist '{ArtistName}' with score={Score} without a Double Metaphone code collision, treating as a miss (JF-652)",
                    logLabel, cleaned, bestItem.Name, bestScore);
                return null;
            }

            if (kana)
            {
                SkillResponse? tieOutcome = ResolveKanaOriginTie(
                    bestItem, bestScore, artists, cleaned, normalThreshold, user, pinnedArtistIndex, scopedPool, libraryManager, locale, logLabel, context);
                if (tieOutcome != null)
                {
                    return tieOutcome;
                }
            }

            // Strict (or phonetic-floor) match: fall through to playback below.
            // Restored from the deleted PlaySong/PlayAlbum inline copies (JF-446
            // review): the acceptance must name the artist and its score.
            _logger.LogInformation(
                "{Label}: artist fallback found '{ArtistName}' with score={Score} for query='{Query}' (threshold={Threshold})",
                logLabel, bestItem.Name, bestScore, cleaned, threshold);
            strictAccepted = true;
        }
        else if (kana && bestItem != null)
        {
            // JF-652: the sub-strict JF-363 band and the JF-440 word-coverage valve
            // are plain-fuzzy acceptance classes; a kana-origin query takes the same
            // honest miss as the strict-bar plain-fuzzy case above (never a confirm
            // prompt for the fuzzy tier).
            _logger.LogInformation(
                "{Label}: kana-origin query '{Query}' matched artist '{ArtistName}' below the strict bar (score={Score}, threshold={Threshold}), treating as a miss (JF-652)",
                logLabel, cleaned, bestItem.Name, bestScore, threshold);
            return null;
        }
        else if (bestItem != null && bestScore >= normalThreshold && notFoundMediaType != null)
        {
            // JF-363 sub-strict band [normalThreshold, threshold): offer or auto-serve
            // the single best artist instead of a dead-end miss. Confirm/AutoServe are
            // safe (no silent wrong substitution: Confirm asks first; AutoServe is
            // opt-in). The offer carries the RAW slot text so the decline speaks the
            // user's own words. Single candidate only (same design as the copies this
            // replaced: disambiguating among cross-media guesses is wrong UX).
            // JF-894 SCOPE NOTE: the single-candidate rule governs THIS sub-strict
            // band only; the strict-bar containment-tie arbitration below the JF-382
            // check deliberately asks among TIED candidates (two real artists scoring
            // alike is not a guess) and ignores the suggestion modes, the JF-652 kana
            // tie ask's shape.
            // PRECEDENCE (review finding, pinned by CrossMediaTypeFallbackTests
            // .JF363_BandWinsOverWordCoverageValve_Confirm): the band is checked
            // BEFORE the word-coverage valve so it wins for the callers that enabled
            // it (PlaySong/PlayAlbum). The valve auto-plays silently; letting it win
            // in the overlap would break the JF-363 contract of no silent
            // substitution in [normalThreshold, threshold).
            var suggestionMode = GetCrossMediaArtistSuggestion(user);
            if (suggestionMode == CrossMediaArtistSuggestion.Confirm)
            {
                return BuildCrossMediaArtistOfferAsk(slotText, bestItem, locale, notFoundMediaType);
            }

            if (suggestionMode == CrossMediaArtistSuggestion.Off)
            {
                _logger.LogDebug(
                    "{Label}: entity fallback artist '{Artist}' score={Score} in suggestion band but suggestion is Off, query='{Query}'",
                    logLabel, bestItem.Name, bestScore, cleaned);
                return null;
            }

            _logger.LogInformation(
                "{Label}: entity fallback artist suggestion AutoServe '{Artist}' score={Score} for query='{Query}'",
                logLabel, bestItem.Name, bestScore, cleaned);
        }
        else if (bestItem != null && bestScore >= normalThreshold
            && Util.ArtistSearch.WordCoverageCandidates(cleaned, new[] { bestItem }, locale, pinnedArtistIndex).Count > 0)
        {
            // JF-440 (F4): a word-coverage tier match scores LOW on the fuzzy scale
            // ('The Beatles' vs 'beatles live' = 27, below every cross-media gate),
            // so the fuzzy bar alone rejects exactly the qualifier-query class the
            // tier exists to serve. Accept the match when the artist is a
            // word-subset of the cleaned query (same predicate as the search tier).
            // Review round: the word-coverage acceptance also needs the NORMAL fuzzy
            // floor. Without it, a one-word subset of a 2-word mood slot ('soft rock'
            // -> artist 'Soft') auto-substitutes at any score; with it, the gate is a
            // safety valve for genuinely-artist-shaped queries that just miss the
            // strict cross-media bar, never a bypass of every bar (the JF-437 search
            // tier, with its full selection + downstream gates, owns the main path).
            // Scoped to callers WITHOUT the JF-363 band (the band branch above wins
            // the overlap first): FindSong and PlayMoodMusic keep the valve behavior
            // the shared gate always had.
            _logger.LogInformation(
                "{Label}: entity fallback artist '{Artist}' below fuzzy threshold ({Score}<{Threshold}) but accepted as a word-coverage match for query='{Query}'",
                logLabel, bestItem.Name, bestScore, threshold, cleaned);
        }
        else
        {
            _logger.LogDebug(
                "{Label}: entity fallback artist score={Score} below threshold={Threshold}, query='{Query}'",
                logLabel, bestScore, threshold, cleaned);
            return null;
        }

        // JF-382 surface 3: a coincidental containment (a short common-word artist name
        // riding the containment/phonetic-floor score exemption inside the slot text)
        // must not auto-play silently. The downgrade reuses the JF-363 yes/no offer ask
        // (its decline speaks the media-type not-found) whenever the caller wired that
        // machinery (notFoundMediaType) and suggestions are not Off; callers without the
        // band (FindSong re-prompts for the title, PlayMoodMusic speaks NotFoundMood)
        // have no artist yes/no contract, so they get the clean miss (null) and fall
        // through to their own not-found. DEVIATION, deliberate: an AutoServe user (who
        // opted into silent auto-play for GENUINE offers) also gets the ask here - the
        // prompt is still a no-silent-substitution outcome and "yes" plays; and an Off
        // user with a STRICT-bar (>=85) coincidental match now gets the clean miss
        // instead of the old silent auto-play (pinned by tests).
        // JF-755 (code review): the matched reading pair, like the PlayArtistSongs
        // gates (the raw kana name against the romanized query is script-blind, so
        // the coincidental-containment downgrade would never fire for a kana-named
        // artist reached through its romaji key).
        string winnerReading = Util.ArtistSearch.QueryNameFor(pinnedArtistIndex, bestItem!);
        if (Util.ArtistSearch.IsCoincidentalContainmentMatch(cleaned, winnerReading, locale))
        {
            // JF-896 (the JF-776 refuse-and-continue walk, adopted): the JF-892
            // exact-first reorder rescues only the EXACT subclass, so a coincidental
            // winner can still be shadowing a plausible NON-exact rival sitting in
            // the rival pool (live-shape arithmetic: rival raw ~92 / fair ~80 vs the
            // winner's fair ~18, yet the pre-JF-896 landing buried it under the clean
            // not-found). Before the downgrade lands, scan the pool through the ONE
            // shared rival scanner (ResolveContainmentTie's, extracted verbatim: it
            // refuses coincidental-shaped rivals, so the ask can never offer the very
            // class being demoted) and, when a qualified rival exists, land the
            // JF-420.2 multi-artist ask naming the rival(s) and the demoted winner.
            // NEVER a silent auto-play of the rival (the JF-377 lesson:
            // string-indistinguishable bug-vs-carrier-bleed cases cannot be
            // auto-resolved; the ask is the only no-regression landing) and never the
            // clean not-found that buries it. Deliberately NOT gated on the JF-363
            // machinery or suggestion modes, the JF-894 sibling's shape: an ask that
            // names the candidates is the no-silent-substitution outcome regardless
            // of the caller's wiring. Kana queries keep the JF-382 landing below (the
            // same !kana scope the JF-894 arbitration carries). An EXACT rival is not
            // this walk's rescue class: the JF-892 reorder already promotes an
            // exact-named chain candidate to the win upstream, so an exact name
            // reaching the downgrade is a pool-only miss handled by today's landing
            // (pinned byte-identical, JF892_CoincidentalOnlyNoExactArtist). A
            // coincidental winner with NO qualified rival keeps the downgrade's own
            // landing below, byte-identical (the no-false-positive pin,
            // JF896_CoincidentalWinner_RivalUnqualified_StillCleanNotFound).
            if (!kana)
            {
                IReadOnlyList<BaseItem> pool = ResolveRivalPool(scopedPool, pinnedArtistIndex, artists, user, libraryManager);
                List<(BaseItem Item, string Reading, int Raw, double Fair)> qualifiedRivals = ScanQualifiedRivals(
                        bestItem!, winnerReading,
                        ArtistFairComparison.IsWordSubset(winnerReading, cleaned),
                        cleaned, locale, pool, pinnedArtistIndex)
                    .Where(r => !Util.ArtistSearch.IsExactNameMatch(cleaned, r.Reading))
                    .ToList();
                if (qualifiedRivals.Count > 0)
                {
                    var bestRival = qualifiedRivals.MaxBy(r => r.Fair);
                    _logger.LogInformation(
                        "{Label}: coincidental-containment winner '{ArtistName}' for query='{Query}' is shadowing {RivalCount} qualified rival(s), best '{RivalName}', asking instead of the clean miss (JF-896)",
                        logLabel, bestItem!.Name, cleaned, qualifiedRivals.Count, bestRival.Item.Name);

                    // NO JF-420 margin filter, deliberately (the JF-894 sibling's ask
                    // filters rivals to the winner's fair margin): the winner here is
                    // the coincidental match with fair ~18, so a margin filter would
                    // drop every real rival and the winner from its OWN ask. The winner
                    // enters at its FAIR score (the review catch: the raw bestScore is
                    // the containment floor ~90 and would out-rank every rival in the
                    // fair-descending sort, headlining the ask with the very match the
                    // walk demotes), the JF-894 sibling's winnerFair shape.
                    List<(BaseItem Item, double Fair)> askRanked = qualifiedRivals
                        .OrderByDescending(r => r.Fair)
                        .Select(r => (r.Item, r.Fair))
                        .ToList();
                    askRanked.Add((bestItem!, ArtistFairComparison.FairComparisonScore(winnerReading, cleaned, bestScore)));
                    return AskRankedArtists(askRanked, locale, context);
                }
            }

            if (notFoundMediaType != null && GetCrossMediaArtistSuggestion(user) != CrossMediaArtistSuggestion.Off)
            {
                _logger.LogInformation(
                    "{Label}: artist fallback match '{ArtistName}' for query='{Query}' is coincidental-containment, downgrading to the offer ask (JF-382)",
                    logLabel, bestItem.Name, cleaned);
                return BuildCrossMediaArtistOfferAsk(slotText, bestItem, locale, notFoundMediaType);
            }

            _logger.LogInformation(
                "{Label}: artist fallback match '{ArtistName}' for query='{Query}' is coincidental-containment with no offer machinery, treating as a miss (JF-382)",
                logLabel, bestItem.Name, cleaned);
            return null;
        }

        // JF-894: the Latin containment-tie arbitration (the kana class has its own
        // JF-652 block in the strict branch above). It runs AFTER the JF-382
        // coincidental-containment downgrade, the PlayArtistSongs family order (its
        // JF-377 entry gate outranks its JF-420 gate): a coincidental winner keeps
        // its offer ask / clean miss, and the rival scan below refuses
        // coincidental-shaped rivals so an auto-selected rival can never be one the
        // JF-382 rule would have demoted. Returns the multi-artist ask when the
        // strict winner is only one of several tied artists, replaces an arbitrary
        // first-90 pick with a clearly dominant rival, or leaves a unique match to
        // play below. Deliberately NOT gated on the JF-363 suggestion modes: an ask
        // that names the tied candidates is the no-silent-substitution outcome the
        // JF-652 kana tie ask (this method's own sibling) already fires regardless
        // of the mode.
        if (!kana && strictAccepted)
        {
            ContainmentTieVerdict? containmentVerdict = ResolveContainmentTie(
                bestItem!, bestScore, artists, cleaned, scopedPool, pinnedArtistIndex, libraryManager, user, locale, logLabel, context);
            if (containmentVerdict?.Ask is { } containmentAsk)
            {
                return containmentAsk;
            }

            if (containmentVerdict?.AutoSelected is { } dominantRival)
            {
                bestItem = dominantRival;
                bestScore = containmentVerdict.Value.AutoSelectedScore;
            }
        }

        return await BuildArtistSongsResponseAsync(
            bestItem!.Id,
            bestItem.Name,
            jellyfinUser,
            user,
            session,
            context,
            locale,
            libraryManager,
            userDataManager,
            queueManager,
            logLabel,
            // JF-345: the cross-media substitution announcement (which artist is
            // playing instead of what was asked) is opt-out; the substitution itself
            // always plays. Same flag as the song-to-album cascade's announcement.
            announcement: _config.AnnounceCrossMediaSubstitution
                ? ResponseStrings.Get("FoundArtistInstead", locale, bestItem.Name)
                : null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// JF-865: the cross-media VIDEO leg, the maintainer's JF-844 FIX decision
    /// (handler-side multi-medium rescue instead of per-locale model
    /// densification). On a confirmed song miss it resolves the query against
    /// movies and episodes and offers/plays the single best hit through the JF-363
    /// suggestion modes; the CARRIER form ("riproduci il film X" and siblings)
    /// remains the guaranteed first-shot path and is NEVER cross-medium
    /// disambiguated: this leg runs only after the caller's own song search, the
    /// artist cascade, and the album cascade ALL missed (the wiring order at the
    /// PlaySong miss path; an artist/album match or offer wins the precedence).
    /// BOUNDARY (recorded once, from the JF-864 16-locale probe map): this rescues
    /// only the STEAL locales where the bare ask reaches a handler (en-US, de,
    /// es-US, fr-CA route "play &lt;movie&gt;" to PlaySong); it cannot help the
    /// NO_SELECTION locales (it-IT, en-GB, es-MX, fr-FR, pt-BR, hi) where the bare
    /// shape selects no intent and never reaches any handler, and the en-AU/es-ES
    /// (PlayByGenre) and ja (PlayArtistSongs) steals need their own fallback legs
    /// (the deferred follow-up: wiring those callers needs bespoke miss-path
    /// plumbing this PlaySong-scoped leg does not share).
    /// Gating: the live video flag, the shared 2-content-word tokenized guard
    /// (<see cref="PassesCrossMediaWordGuard"/>, fallbackNoun "video"), then
    /// <see cref="CrossMediaVideoThreshold"/> through
    /// <see cref="FindBestNonEmbeddedMatch"/> (the JF-412 embedded-containment
    /// guard, the album cascade's acceptance chokepoint). The suggestion modes are
    /// the SAME <see cref="CrossMediaArtistSuggestion"/> knob the artist band uses
    /// (per-user override, global default; one setting governs both cross-media
    /// suggestion surfaces): Confirm (default) returns the yes/no offer ask,
    /// AutoServe launches with the <c>FoundVideoInstead</c> announcement (the
    /// shared <see cref="PluginConfiguration.AnnounceCrossMediaSubstitution"/> flag),
    /// Off returns null so the caller keeps today's not-found byte-identical.
    /// Queries mirror the album cascade's two-tier shape: the indexed SearchTerm
    /// tier (PlayVideo's own primary query over Movie+Episode), then on an exact
    /// miss ONE bounded 500-row cheap-DTO catalog scan (the SearchItemsFuzzyAsync
    /// bound, the f5c701c lesson), never an Audio-catalog scan.
    /// KANA BAR, deliberately absent (code-review round): the artist/album legs
    /// carry JF-652/JF-661 collision bars because their romaji wrong-accepts were
    /// OBSERVED live; the ja steal shape routes to PlayArtistSongs, never here
    /// (the JF-864 probe map), so this leg has no observed kana wrong-accept
    /// class. Add a video bar only with that evidence (the class-doc rule: no new
    /// judgment shape without a live incident).
    /// </summary>
    /// <param name="slotText">The raw slot text that missed (the song slot value; already romanized by the PlaySong caller, the romanization below is idempotent).</param>
    /// <param name="jellyfinUser">The Jellyfin user for queries.</param>
    /// <param name="user">The plugin user (threshold override, library filter, suggestion mode).</param>
    /// <param name="session">The Jellyfin session receiving the now-playing write on AutoServe.</param>
    /// <param name="context">The Alexa context (device capability for the launch).</param>
    /// <param name="locale">The locale for response strings.</param>
    /// <param name="libraryManager">Library manager for queries.</param>
    /// <param name="logLabel">Label for log messages.</param>
    /// <param name="request">The skill request (the JF-501 progressive announce vehicle on the AutoServe launch).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="exactOnly">JF-871: accept only an EXACT-title video (the shared
    /// JF-420.1 equality predicate) and never run the bounded fuzzy tier. This is
    /// the PlaySong PREEMPTION shape (offered before a sub-threshold fuzzy song
    /// near-hit prompt through HandleFuzzyMiss's confirmAlternative seam), where a
    /// fuzzy video hit must NOT outrank the song suggestion: only a video whose
    /// name IS the query does. The flag, mode, and word-guard gates are shared
    /// with the cascade shape; the default (false) is byte-identical to the
    /// pre-JF-871 leg.</param>
    /// <returns>The offer ask or the launch response, or null when no video clears the bar / the flag or mode is off (caller falls through to its own not-found).</returns>
    public async Task<SkillResponse?> TryVideoFallbackAsync(
        string slotText,
        JellyfinUser jellyfinUser,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        ILibraryManager libraryManager,
        string logLabel,
        global::Alexa.NET.Request.Type.Request? request,
        CancellationToken cancellationToken,
        bool exactOnly = false)
    {
        // The video flag gates here (the IsMusicEnabled live-read idiom): offering a
        // movie the admin disabled would dead-end the "yes" at a launch the direct
        // ask refuses.
        if (!IsVideoPlaybackEnabled)
        {
            _logger.LogInformation(
                "{Label}: video fallback skipped, video playback is disabled via configuration, query='{Query}'",
                logLabel, slotText);
            return null;
        }

        // The JF-363 suggestion modes, the same knob the artist band resolves
        // through, read ONCE (the resolution logs its source; two reads spoke the
        // same decision twice). Off gates at the ENTRY (simplify/efficiency
        // round): this leg has no mode-independent consumer of the match, so an
        // Off admin must not pay the video queries only to discard the result;
        // today's not-found comes back byte-identical.
        var suggestionMode = GetCrossMediaArtistSuggestion(user);
        if (suggestionMode == CrossMediaArtistSuggestion.Off)
        {
            _logger.LogDebug(
                "{Label}: video fallback skipped, cross-media suggestion is Off, query='{Query}'",
                logLabel, slotText);
            return null;
        }

        slotText = KatakanaRomanizer.Romanize(slotText);

        if (!PassesCrossMediaWordGuard(slotText, locale, fallbackNoun: "video", logLabel, out _))
        {
            return null;
        }

        // Raw trimmed text, the album cascade's choice: the SearchTerm index and the
        // fuzzy tier both favor the raw title over a stop-word-stripped join.
        string query = slotText.Trim();

        // Tier 1 (indexed): exact SearchTerm over Movie+Episode, the query PlayVideo's
        // own primary search runs.
        InternalItemsQuery videoQuery = BuildVideoQuery(jellyfinUser, user, libraryManager, searchTerm: query, cheapDto: false, limit: null);
        IReadOnlyList<BaseItem> candidates = await RetryAsync(
            () => libraryManager.GetItemList(videoQuery),
            logLabel + ":GetVideosFallbackExact",
            cancellationToken).ConfigureAwait(false);

        // Tier 2 (bounded fuzzy): only on an exact miss, one cheap-DTO scan of the
        // video catalog capped at the SearchItemsFuzzyAsync bound. The JF-871
        // exactOnly shape never runs it: its acceptance is name equality, which the
        // indexed tier already returns, so a fuzzy pool could only add candidates
        // it would refuse.
        if (!exactOnly && candidates.Count == 0 && query.Length >= MinFuzzyVideoQueryLength)
        {
            InternalItemsQuery fuzzyQuery = BuildVideoQuery(jellyfinUser, user, libraryManager, searchTerm: null, cheapDto: true, limit: 500);
            candidates = await RetryAsync(
                () => libraryManager.GetItemList(fuzzyQuery),
                logLabel + ":GetVideosFallbackFuzzy",
                cancellationToken).ConfigureAwait(false);
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        BaseItem winner;
        if (exactOnly)
        {
            // JF-871: the preemption bar is EXACT name equality (the shared JF-420.1
            // predicate), picked directly rather than through the threshold walk: a
            // suffixed sibling listed before the exact title wins the walk's
            // underlying early-exit at ContainmentScore and shadows it (the JF-776
            // B1 class), while equality is not embedded-containment, so the walk's
            // guards add nothing here. First exact hit wins; same-name ties pick
            // arbitrarily (JF-341).
            BaseItem? exact = candidates.FirstOrDefault(v => Util.ArtistSearch.IsExactNameMatch(query, v.Name));
            if (exact == null)
            {
                _logger.LogDebug(
                    "{Label}: no exact-title video for query='{Query}', not preempting the song suggestion",
                    logLabel, query);
                return null;
            }

            winner = exact;
        }
        else
        {
            // Single best through the shared JF-412 walk (embedded-containment guard);
            // both tiers are judged at this one acceptance point, the album cascade's
            // rule. A below-bar library lands the caller's honest miss.
            int threshold = FuzzyMatcher.GetEffectiveThreshold(user, CrossMediaVideoThreshold);
            var eligible = FindBestNonEmbeddedMatch(
                query, candidates, v => KeywordMatcher.ScoringName(v.Name), threshold);
            if (eligible is not { } match)
            {
                _logger.LogDebug(
                    "{Label}: no video above threshold={Threshold} (or all embedded) for query='{Query}', not offering",
                    logLabel, threshold, query);
                return null;
            }

            _logger.LogInformation(
                "{Label}: video fallback found '{VideoName}' score={Score} for query='{Query}' (threshold={Threshold})",
                logLabel, match.Item.Name, match.Score, query, threshold);
            winner = match.Item;
        }

        // Confirm (the code default): the yes/no offer through the JF-363 plumbing.
        if (suggestionMode == CrossMediaArtistSuggestion.Confirm)
        {
            return BuildCrossMediaVideoOfferAsk(query, winner, locale);
        }

        // AutoServe: launch the movie/episode through the shared episode-launch
        // chokepoint (the JF-587 screenless episode degrade and the JF-501
        // progressive announce ride it), fresh play like the yes-confirm leg, with
        // the substitution announcement the other cross-media substitutions share.
        SkillResponse response = await _launch.BuildEpisodeLaunchResponseAsync(
            context,
            request,
            locale,
            winner,
            user,
            _launch.GetVideoAppLaunchUrl(winner, user),
            resumeTicks: 0,
            _config.AnnounceCrossMediaSubstitution
                ? SpeechBuilder.BuildOutputSpeech("FoundVideoInsteadSsml", "FoundVideoInstead", locale, winner.Name)
                : null).ConfigureAwait(false);

        // JF-714/JF-718: the now-playing write rides a DELIVERED launch (the
        // screenless capability Tell is not one).
        PlaybackLaunchBuilder.AttachNowPlayingIfLaunched(response, session, winner);
        return response;
    }

    /// <summary>
    /// JF-865 (simplify fold): the ONE video query shape for the leg's two tiers
    /// (the BuildAlbumQuery precedent), so a scoping or kind-set change lands once.
    /// Tier 1 passes a searchTerm with full DTOs (the winner feeds the launch);
    /// tier 2 passes no searchTerm with the shared cheap-DTO shape and the
    /// SearchItemsFuzzyAsync row bound. The library filter is applied here like
    /// every sibling leg's query.
    /// </summary>
    private static InternalItemsQuery BuildVideoQuery(
        JellyfinUser jellyfinUser,
        Entities.User user,
        ILibraryManager libraryManager,
        string? searchTerm,
        bool cheapDto,
        int? limit)
    {
        var query = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
            DtoOptions = cheapDto ? AlbumPlayService.CheapDtoOptions() : new DtoOptions(true)
        };
        if (searchTerm != null)
        {
            query.SearchTerm = searchTerm;
        }

        if (limit.HasValue)
        {
            query.Limit = limit.Value;
        }

        LibraryFilter.ApplyLibraryFilter(query, user, libraryManager);
        return query;
    }

    /// <summary>
    /// JF-652: the kana-origin near-tie check at the cross-media strict acceptance
    /// point. When the winner and the best rival both clear the full kana bar (see
    /// <see cref="Util.ArtistSearch.FindNearTiedRunnerUp"/>), the strict-bar
    /// acceptance is a silent coin flip between two real artists, so the
    /// multi-artist disambiguation ask (<see cref="DisambiguationHelper"/>.
    /// AskMultipleArtists, the PlayArtistSongs JF-420.2 shape) is fired instead of a
    /// wrong auto-play; null means a clear margin and playback proceeds. Pool
    /// sourcing (this method's only remaining job next to the ask) needs the FULL
    /// artist pool because the search chain returns a single best:
    /// <see cref="ResolveRivalPool"/> (the JF-457 contract lives there).
    /// </summary>
    private SkillResponse? ResolveKanaOriginTie(
        BaseItem bestItem,
        int bestScore,
        IReadOnlyList<BaseItem> chainResults,
        string cleanedQuery,
        int normalThreshold,
        Entities.User user,
        IArtistIndex? pinnedIndex,
        IReadOnlyList<BaseItem>? preloadedPool,
        ILibraryManager libraryManager,
        string locale,
        string logLabel,
        Context? context = null)
    {
        IReadOnlyList<BaseItem> pool = ResolveRivalPool(preloadedPool, pinnedIndex, chainResults, user, libraryManager);
        var pair = Util.ArtistSearch.FindNearTiedRunnerUp(cleanedQuery, bestItem, bestScore, pool, pinnedIndex, normalThreshold);
        if (pair == null)
        {
            return null;
        }

        _logger.LogInformation(
            "{Label}: kana-origin query '{Query}' is a near-tie between '{Top}' ({TopScore}) and '{RunnerUp}' ({RunnerScore}), disambiguating (JF-652)",
            logLabel, cleanedQuery, pair.Value.First.Name, pair.Value.FirstScore, pair.Value.Second.Name, pair.Value.SecondScore);
        var matchInfos = new List<DisambiguationHelper.MatchInfo>
        {
            new() { Id = pair.Value.First.Id.ToString(), Name = pair.Value.First.Name },
            new() { Id = pair.Value.Second.Id.ToString(), Name = pair.Value.Second.Name }
        };
        return DisambiguationHelper.AskMultipleArtists(matchInfos, locale, context);
    }

    /// <summary>
    /// The ONE rival-pool resolution for the two strict-acceptance tie checks
    /// (ResolveKanaOriginTie JF-652, ResolveContainmentTie JF-894): the caller's
    /// preloaded pool (JF-715, the same fetch the search chain consumed) first,
    /// then the pinned index's own scoped fetch (the cold shape re-fetching through
    /// the view), then the chain result list, library-scoped either way so an
    /// excluded-library name is never spoken (the JF-457 contract). Without an
    /// index the chain result list is the only pool.
    /// </summary>
    private IReadOnlyList<BaseItem> ResolveRivalPool(
        IReadOnlyList<BaseItem>? preloadedPool,
        IArtistIndex? pinnedIndex,
        IReadOnlyList<BaseItem> chainResults,
        Entities.User user,
        ILibraryManager libraryManager)
        => preloadedPool
            ?? pinnedIndex?.GetArtists(LibraryFilter.ResolveForUser(user, libraryManager, _logger))
            ?? chainResults;

    /// <summary>
    /// JF-894 verdict of the containment-tie arbitration: the multi-artist ask when
    /// tied candidates must be user-arbitrated, or the dominant rival that clearly
    /// beat the chain's winner (both null on a unique or redundant match: the winner
    /// auto-plays unchanged).
    /// </summary>
    private readonly record struct ContainmentTieVerdict(SkillResponse? Ask, BaseItem? AutoSelected, int AutoSelectedScore);

    /// <summary>
    /// JF-894: the Latin-script containment-tie arbitration at the cross-media strict
    /// acceptance point, the fair-comparison sibling of <see cref="ResolveKanaOriginTie"/>
    /// (which owns the kana-origin ties). Live shape (corr 72eca45c, 2026-10-16): the
    /// NLU degraded 'musica si nora jones' to mood='jones'; the strict bar accepted
    /// the FIRST 90-scoring containment tie ('Danko Jones') and auto-played it while
    /// 'Norah Jones' scored the same 90, so the pick was arbitrary
    /// (<see cref="Util.ArtistSearch.ScoreBestWithCodes"/> early-exits at the first
    /// <see cref="FuzzyMatcher.ContainmentScore"/> crossing; equal-score ties pick by
    /// candidate order). This gate routes that decision through the JF-420 discipline
    /// (<see cref="ArtistFairComparison"/>): every pool rival is scored (no early
    /// exit, through the ONE shared per-candidate phonetic scorer so Double Metaphone
    /// floor ties are visible) and fair-scaled by the bidirectional length fraction;
    /// a rival that clearly dominates the winner auto-selects (the 'P!nk floyd' leg),
    /// and any other qualifying rival within the JF-420 margin fires the JF-420.2
    /// yes/no multi-artist ask instead of a silent arbitrary pick. Bypasses:
    /// exact-name equality (JF-420.1: an exact request auto-plays), a unique match
    /// (no qualifying rival keeps the existing FoundArtistInstead auto-play), and a
    /// winner that beats every rival by more than the margin (the mirror dominance
    /// leg). Rival candidates are deduplicated by NAME (the JF-416 precedent: two
    /// library rows of one artist are one choice) and refused when
    /// coincidental-containment-shaped (the JF-382 rule, so an auto-selected rival
    /// always survives the downgrade the winner itself faced upstream). The gate runs
    /// AFTER the caller's JF-382 downgrade, the PlayArtistSongs family order, and is
    /// deliberately NOT gated on the JF-363 suggestion modes (the JF-652 kana sibling
    /// asks regardless of the mode; an ask that names the tied candidates is the
    /// no-silent-substitution outcome). Winners below the containment band that
    /// are not string-containments never enter (a sub-90 strict winner is a plain
    /// near-match with no tie evidence; the kana class is JF-652's).
    /// <para>
    /// The ask list keeps EVERY tied rival within the JF-420 margin of the winner's
    /// fair score, ordered fair-DESCENDING so "yes" plays the strongest candidate
    /// (the <see cref="Util.ArtistSearch.FindNearTiedRunnerUp"/> ordering precedent);
    /// the spoken list is capped by <see cref="DisambiguationHelper.MultipleArtistsSpeakCap"/>
    /// while the cycling state keeps them all reachable.
    /// </para>
    /// </summary>
    /// <param name="winner">The strict-bar winner the chain picked.</param>
    /// <param name="winnerScore">The winner's acceptance score.</param>
    /// <param name="chainResults">The search chain's result list (the pool fallback).</param>
    /// <param name="cleanedQuery">The stop-word-stripped, romanized query.</param>
    /// <param name="preloadedPool">The caller's materialized scoped pool (JF-715).</param>
    /// <param name="pinnedIndex">The pinned index view (query-side names).</param>
    /// <param name="libraryManager">Library manager for the scoped pool fallback.</param>
    /// <param name="user">The plugin user (library scope resolution).</param>
    /// <param name="locale">The request locale (ask speech).</param>
    /// <param name="logLabel">Log label.</param>
    /// <param name="context">The Alexa context (the tappable disambiguation list).</param>
    /// <returns>The verdict, or null when the gate does not apply.</returns>
    private ContainmentTieVerdict? ResolveContainmentTie(
        BaseItem winner,
        int winnerScore,
        IReadOnlyList<BaseItem> chainResults,
        string cleanedQuery,
        IReadOnlyList<BaseItem>? preloadedPool,
        IArtistIndex? pinnedIndex,
        ILibraryManager libraryManager,
        Entities.User user,
        string locale,
        string logLabel,
        Context? context = null)
    {
        string winnerReading = Util.ArtistSearch.QueryNameFor(pinnedIndex, winner);

        // JF-420.1: exact-name equality bypasses the arbitration entirely; an exact
        // request is the strongest possible signal and must auto-play.
        if (Util.ArtistSearch.IsExactNameMatch(cleanedQuery, winnerReading))
        {
            return null;
        }

        // The containment shape this gate arbitrates: the query sits inside the
        // winner's name ('jones' in 'Danko Jones', the live shape) or the score rides
        // the containment band (the exemption's fixed score and the phonetic floor
        // just above it).
        bool containmentShaped =
            winnerReading.Contains(cleanedQuery, StringComparison.OrdinalIgnoreCase)
            || winnerScore >= FuzzyMatcher.ContainmentScore;
        if (!containmentShaped)
        {
            return null;
        }

        // Pool sourcing (the ResolveKanaOriginTie contract, one home):
        // <see cref="ResolveRivalPool"/>.
        IReadOnlyList<BaseItem> pool = ResolveRivalPool(preloadedPool, pinnedIndex, chainResults, user, libraryManager);

        double winnerFair = ArtistFairComparison.FairComparisonScore(winnerReading, cleanedQuery, winnerScore);

        // The redundant-shorter-form skip's first conjunct is loop-invariant (the
        // winner's words versus the query's); hoisting it skips the per-candidate
        // subset recomputation in the common case where it is false.
        bool winnerWordsInQuery = ArtistFairComparison.IsWordSubset(winnerReading, cleanedQuery);

        List<(BaseItem Item, string Reading, int Raw, double Fair)> rivals = ScanQualifiedRivals(
            winner, winnerReading, winnerWordsInQuery, cleanedQuery, locale, pool, pinnedIndex);

        if (rivals.Count == 0)
        {
            return null;
        }

        // OrderByDescending is stable, so equal-fair ties keep pool order (the same
        // determinism-by-source-order the JF-427 notes document).
        var ranked = rivals.OrderByDescending(r => r.Fair).ToList();
        (BaseItem bestRivalItem, _, int bestRivalRaw, double bestRivalFair) = ranked[0];

        if (bestRivalFair >= ArtistFairComparison.AlternativeFullNameThreshold
            && bestRivalFair - winnerFair > ArtistFairComparison.ContainmentVsFullNameMargin)
        {
            _logger.LogInformation(
                "{Label}: containment tie winner '{Winner}' (fair {WinnerFair:F0}) clearly beaten by '{Rival}' (fair {RivalFair:F0}) for query='{Query}', auto-selecting (JF-894/JF-420)",
                logLabel, winner.Name, winnerFair, bestRivalItem.Name, bestRivalFair, cleanedQuery);
            return new ContainmentTieVerdict(null, bestRivalItem, bestRivalRaw);
        }

        // The mirror leg: the winner beats every rival by more than the margin, the
        // same clear-margin evidence the auto-select leg uses in the winner's favor.
        // No artist sits within the JF-420 margin of the winner, so the task's tie
        // condition is not met and the winner plays (this also keeps the ask list
        // below from ever degenerating to a single entry).
        if (winnerFair - bestRivalFair > ArtistFairComparison.ContainmentVsFullNameMargin)
        {
            _logger.LogDebug(
                "{Label}: containment match '{Winner}' (fair {WinnerFair:F0}) clearly beats every rival (best '{Rival}' fair {RivalFair:F0}) for query='{Query}', keeping the auto-play (JF-894)",
                logLabel, winner.Name, winnerFair, bestRivalItem.Name, bestRivalFair, cleanedQuery);
            return null;
        }

        _logger.LogInformation(
            "{Label}: containment tie for query='{Query}': winner '{Winner}' (fair {WinnerFair:F0}) vs {RivalCount} tied rival(s), best '{Rival}' (fair {RivalFair:F0}), disambiguating (JF-894/JF-420)",
            logLabel, cleanedQuery, winner.Name, winnerFair, ranked.Count, bestRivalItem.Name, bestRivalFair);

        // JF-420.2 ask: the winner plus every tied rival within the margin of the
        // winner's fair score (a rival far below it is not part of the tie), ordered
        // fair-descending so "yes" plays the strongest candidate.
        List<(BaseItem Item, double Fair)> askRanked = ranked
            .Where(r => winnerFair - r.Fair <= ArtistFairComparison.ContainmentVsFullNameMargin)
            .Select(r => (r.Item, r.Fair))
            .ToList();
        askRanked.Add((winner, winnerFair));
        return new ContainmentTieVerdict(AskRankedArtists(askRanked, locale, context), null, 0);
    }

    /// <summary>
    /// The ONE JF-420.2 multi-artist ask assembly (one home since JF-896, extracted
    /// from the JF-894 round's inline copy so the two ask sites cannot fork the
    /// composition): order fair-DESCENDING so "yes" plays the strongest candidate,
    /// project to <see cref="DisambiguationHelper.MatchInfo"/>, hand to
    /// <see cref="DisambiguationHelper.AskMultipleArtists"/>. The caller owns the
    /// member list and its filters (JF-894 margin-filters to the tie; JF-896 takes
    /// every qualified rival) and appends its winner to
    /// <paramref name="rankedInclWinner"/> before calling.
    /// </summary>
    private static SkillResponse AskRankedArtists(
        List<(BaseItem Item, double Fair)> rankedInclWinner, string locale, Context? context)
        => DisambiguationHelper.AskMultipleArtists(
            rankedInclWinner
                .OrderByDescending(t => t.Fair)
                .Select(t => new DisambiguationHelper.MatchInfo { Id = t.Item.Id.ToString(), Name = t.Item.Name })
                .ToList(),
            locale,
            context);

    /// <summary>
    /// The ONE qualified-rival scanner over the resolved rival pool, shared by the
    /// JF-894 containment-tie arbitration (<see cref="ResolveContainmentTie"/>) and
    /// the JF-896 coincidental-downgrade walk (the JF-382 block). Extracted verbatim
    /// from the JF-894 round so the two consumers cannot fork the walk (the
    /// JF-420.3 lesson: a private copy of the fair machinery drifted by 30+ points).
    /// The JF-420.3 rules, one home: score EVERY rival (no early exit) through the
    /// ONE shared per-candidate phonetic scorer (the like-for-like JF-755 doctrine,
    /// so a Double-Metaphone-floor rival stays visible), deduplicate by NAME
    /// (case-insensitive, the JF-416 precedent: two library rows of one artist are
    /// one choice), skip the redundant-shorter-form rival (the JF-420.3 skip), refuse
    /// coincidental-containment-shaped rivals (the JF-382 rule: a rival an auto-play
    /// gate would itself demote must never be surfaced), and keep only rivals whose
    /// RAW score clears <see cref="ArtistFairComparison.AlternativeFullNameThreshold"/>
    /// (the genuinely-plausible bar; the caller decides on the FAIR scores). Each
    /// rival carries its RESOLVED READING so callers filtering on the name (the JF-896
    /// exact-rival exclusion) never re-resolve it. The winner itself is excluded by
    /// id and by name.
    /// </summary>
    private static List<(BaseItem Item, string Reading, int Raw, double Fair)> ScanQualifiedRivals(
        BaseItem winner,
        string winnerReading,
        bool winnerWordsInQuery,
        string cleanedQuery,
        string locale,
        IReadOnlyList<BaseItem> pool,
        IArtistIndex? pinnedIndex)
    {
        List<(BaseItem Item, string Reading, int Raw, double Fair)> rivals = new();
        HashSet<Guid> seen = new() { winner.Id };
        HashSet<string> seenNames = new(StringComparer.OrdinalIgnoreCase) { winner.Name ?? string.Empty };
        BaseItem[] single = new BaseItem[1];
        foreach (BaseItem candidate in pool)
        {
            if (!seen.Add(candidate.Id))
            {
                continue;
            }

            string reading = Util.ArtistSearch.QueryNameFor(pinnedIndex, candidate);
            if (!seenNames.Add(candidate.Name ?? string.Empty))
            {
                continue;
            }

            if (winnerWordsInQuery && ArtistFairComparison.IsRedundantShorterForm(winnerReading, reading, cleanedQuery))
            {
                continue;
            }

            if (Util.ArtistSearch.IsCoincidentalContainmentMatch(cleanedQuery, reading, locale))
            {
                continue;
            }

            single[0] = candidate;
            int raw = Util.ArtistSearch.ScoreBestWithCodes(cleanedQuery, single, pinnedIndex)?.Score ?? 0;
            if (raw < ArtistFairComparison.AlternativeFullNameThreshold)
            {
                continue;
            }

            rivals.Add((candidate, reading, raw, ArtistFairComparison.FairComparisonScore(reading, cleanedQuery, raw)));
        }

        return rivals;
    }

    /// <summary>
    /// Live read of the global music flag (global-only: no per-user override exists).
    /// Copied, not moved (JF-315 batch 7): BaseHandler's own IsMusicEnabled was
    /// later deleted with its last caller, the album cascade, when that cascade
    /// moved to AlbumPlayService carrying its own twin (JF-315 batch 8; IfMediaTypeDisabled
    /// and FilterByContentAccess share the same live-read source but do not call the
    /// property), and the expression is identical: Plugin.Instance.Configuration
    /// FIRST so a standard-API configuration replacement takes effect without a
    /// restart (JF-467), falling back to the injected configuration only when the
    /// plugin instance is absent (off-host unit tests).
    /// </summary>
    private bool IsMusicEnabled => (Plugin.Instance?.Configuration ?? _config).MusicEnabled;

    /// <summary>
    /// JF-865: live read of the global video flag for the video fallback leg, the
    /// <see cref="IsMusicEnabled"/> idiom (Plugin.Instance FIRST so a standard-API
    /// configuration replacement takes effect without a restart, the injected
    /// configuration only when the plugin instance is absent).
    /// </summary>
    private bool IsVideoPlaybackEnabled => (Plugin.Instance?.Configuration ?? _config).VideoPlaybackEnabled;

    /// <summary>Delegates to RetryHelper.ExecuteWithRequestBudgetAsync with
    /// the composition-injected request budget and this class's logger; kept as a thin alias so the moved
    /// members keep calling <c>RetryAsync</c> by name (see the entry point doc).</summary>
    private Task<T> RetryAsync<T>(Func<T> operation, string operationName, CancellationToken cancellationToken = default)
        => RetryHelper.ExecuteWithRequestBudgetAsync(operation, _logger, operationName, timeoutMs: _requestTimeoutMs, cancellationToken: cancellationToken);
}
