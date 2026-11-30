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
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;
using SortOrder = Jellyfin.Database.Implementations.Enums.SortOrder;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for PlayAlbumIntent requests.
/// </summary>
public class PlayAlbumIntentHandler : BaseHandler
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly DeviceQueueManager? _queueManager;
    private readonly IArtistIndex? _artistIndex;

    // JF-882: the song-carrier guard's delegation target, REQUIRED (the
    // JF-876/JF-624 family shape: a dropped DI registration fails at container
    // construction, not on the first misrouted request).
    private readonly PlaySongIntentHandler _playSongHandler;

    /// <summary>
    /// JF-443: cap on the albums whose track counts are queried on the indefinite
    /// album-by-artist path (one COUNT query each, inside the Alexa response window).
    /// The cap takes the candidates in the existing deterministic order (newest
    /// ProductionYear, then Name, then Id), so the 100+-album tail costs nothing; all
    /// counted candidates still outrank every uncounted one under the same order.
    /// </summary>
    private const int MaxRankedAlbumCandidates = 12;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayAlbumIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="playSongHandler">The song-carrier misroute delegation target (JF-882).</param>
    /// <param name="queueManager">Optional per-device queue manager for crash recovery.</param>
    /// <param name="artistIndex">Optional in-memory artist index for fast search.</param>
    public PlayAlbumIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory,
        PlaySongIntentHandler playSongHandler,
        DeviceQueueManager? queueManager = null,
        IArtistIndex? artistIndex = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _playSongHandler = playSongHandler;
        _queueManager = queueManager;
        _artistIndex = artistIndex;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.PlayAlbum, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// Play a specific album by name, optionally filtered by artist.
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

        string? album = intentRequest.Intent.Slots?.TryGetValue("album", out var albumSlot) == true ? albumSlot.Value : null;
        string? musician = intentRequest.Intent.Slots?.TryGetValue("musician", out var musicianSlot) == true ? musicianSlot.Value : null;
        // JF-659: the ER canonical feeds the artist search and the JF-471 acceptance;
        // the raw value keeps driving the JF-489/JF-492 title retries (raw-spoken
        // calling-word analysis) and the not-found speech (the JF-642 F-1 lesson;
        // SlotValueHelper owns the full contract).
        string? canonicalMusician = Util.SlotValueHelper.GetCanonicalValue(intentRequest, "musician");
        // JF-426: strip a leading Italian article Amazon failed to strip (see PlayArtistSongs).
        musician = musician is null ? null : Util.ArtistSearch.StripLeadingArticle(musician, locale);
        // JF-643: both slots feed SearchTerm album queries and the fuzzy cascade below
        // (the musician slot also feeds the JF-489/JF-492 title retries), all comparing
        // against Latin library names; romanize once at the entry, before the calling
        // word logic (a romanized value is plain Latin input for it).
        // JF-660: the album flag is captured on the PRE-romanization value (the same
        // JF-652/JF-659 shape as the musician flag below); the entity fallback at the
        // album miss receives the ROMANIZED local, so it needs the flag pinned. The
        // later reassignments of `album` (JF-489/JF-492 retries, JF-411 resolution)
        // all guarantee a non-empty album result downstream, so the fallback is never
        // reached with their values and this capture stays the flag at that site.
        string? canonicalAlbum = Util.SlotValueHelper.GetCanonicalValue(intentRequest, "album");

        // JF-882: the JF-876 song-carrier misroute guard on the album slot, in
        // the CANONICAL-GATED variant: unlike the movie slot (catalog-backed in
        // its locales), the album slot is catalog-backed (AlbumName) in it-IT
        // ONLY, free-text (AMAZON.MusicRecording) in the other 16 locales, and
        // the runtime signal of the catalog-backed shape is exactly an ER
        // canonical on the slot. The guard therefore fires ONLY when the
        // canonical is present: there the same catalog ER pull that stole
        // "metti il brano X" to PlayMovieIntent (JF-876, X also an album
        // title) can steal the ask here, and the statistical fill swallows the
        // carrier noun into the fill (the JF-509 class). With NO canonical the
        // fill is free text and the carrier may legitimately ride the title
        // (an album genuinely titled "The Song Is You"; the F6 free-text
        // rationale), so the guard stands down and the album path's own
        // raw-first machinery owns the fill. The canonical gate doubles as the
        // unsynced stand-down, so the preemptive placement is safe here: a
        // genuine carrier-titled album keeps its path in BOTH catalog states.
        // On the misroute the delegation lands where the album outcome
        // survives: the song path's JF-871 miss cascade re-searches the
        // stripped title as an album (the JF-345 arm), so a title that is ONLY
        // an album still plays, announced.
        if (MultiValueErDisambiguation.TryDetectSongCarrier(album, out string detectedSongQuery))
        {
            if (canonicalAlbum == null)
            {
                Logger.LogDebug("PlayAlbum: song carrier in free-text album fill (no ER canonical), keeping the album path");
            }
            else if (Util.SlotValueHelper.IsWholeSpanCanonicalFill(album, canonicalAlbum))
            {
                Logger.LogDebug("PlayAlbum: song carrier in fill is the album title itself ('{Album}'), keeping the album path", album);
            }
            else
            {
                Logger.LogDebug("PlayAlbum: song carrier in ER-resolved album slot fill, delegating to PlaySong with '{SongQuery}'", detectedSongQuery);

                // The musician slot rides along (code-review round 2): a
                // misrouted "il brano X di Y" arrives with BOTH slots filled,
                // and the delegated ask must keep the artist scoping the
                // correctly-routed PlaySong ask would have had. The local is
                // the article-stripped fill at this point; PlaySong re-strips
                // idempotently.
                return await _playSongHandler.HandleAsync(
                    MultiValueErDisambiguation.BuildSongDelegation(intentRequest, album!, musician),
                    context, user, session, cancellationToken).ConfigureAwait(false);
            }
        }

        bool albumKanaOrigin = Util.ArtistSearch.IsKanaOriginQuery(canonicalAlbum, album);
        album = album is null ? null : Util.KatakanaRomanizer.Romanize(album);
        // JF-652: captured on the PRE-romanization value; feeds the JF-471
        // acceptance gate's kana bar below. JF-659: a canonical-bearing query keeps
        // the flag false (IsKanaOriginQuery owns the invariant), so the kana bar is
        // inert for it.
        bool musicianKanaOrigin = Util.ArtistSearch.IsKanaOriginQuery(canonicalMusician, musician);
        musician = musician is null ? null : Util.KatakanaRomanizer.Romanize(musician);

        Logger.LogDebug("PlayAlbum: entered, locale={Locale}", locale);

        // Elicitation-trap cancel hatch; the shared leg and its rationale live in
        // BaseHandler.BuildCancelDuringOpenElicit (JF-550).
        if (BuildCancelDuringOpenElicit(intentRequest, locale, "PlayAlbum") is { } elicitCancel)
        {
            return elicitCancel;
        }

        // Layer-1 gate (GuardIndexReady), deliberately coarse: album paths have no
        // in-memory index of their own to gate on, so the artist index stands in for
        // the shared cold database.
        GuardIndexReady(_artistIndex);

        // Elicit via Dialog.ElicitSlot so the session stays in the PlayAlbumIntent
        // dialog (the user's next utterance fills the slot; already-filled slots
        // survive the round-trip; a plain Ask let follow-ups fall through to general
        // NLU and lose the thread, on-device 2026-08-28 20:23: "quali ci sono" after
        // the elicit surfaced unrelated recently-added content). Branching is
        // slot-presence driven (JF-422):
        // - both empty: ask WHICH ALBUM. The common answer to a bare "riproduci un
        //   album" is a title, and the answer feeds the album-title search below.
        //   The previous artist-first order captured a title answer ("the dark side
        //   of the moon") into the musician slot and dead-ended in
        //   NotFoundAlbumByArtist for an album that exists. The 2026-08-28
        //   on-device case that motivated artist-first ("un disco dei Koop" arrived
        //   as "un disco dei", ASR swallowed the name) degrades gracefully since
        //   JF-446: an artist answer in the album slot reaches the SHARED cross-media
        //   gate below, which tokenizes before the word-count guard (articles like
        //   "di"/"dei" no longer count) and accepts via the phonetic artist search,
        //   so "di pink floyd" and ASR-drifted names play the artist too.
        // - musician filled, whether on the first shot or as an answer mid-dialog:
        //   fall through to the JF-411 album-by-artist resolution below, which
        //   plays an album without ever needing a title. The old IN_PROGRESS
        //   re-elicit of the title asked the "any album by X" user a question they
        //   cannot answer.
        if (string.IsNullOrWhiteSpace(album) && string.IsNullOrWhiteSpace(musician))
        {
            return BuildDialogElicitResponse(
                "ElicitAlbumName",
                locale,
                IntentNames.Slots.Album,
                IntentNames.PlayAlbum,
                Util.ElicitSlots.For(IntentNames.PlayAlbum));
        }

        // JF-467: primary-path music gate (shared contract on IfMediaTypeDisabled;
        // after the both-slots-empty elicitation so the musician-only JF-411 path is
        // also gated). Placement is forced by the same two constraints as the
        // PlaySong gate: see its note for the transient disabled+cold interaction.
        SkillResponse? musicDisabled = IfMediaTypeDisabled(c => c.MusicEnabled, request);
        if (musicDisabled != null)
        {
            return musicDisabled;
        }

        RunFireAndForget(SendProgressiveResponse(context, request, ResponseStrings.Get("SearchingMedia", locale)));

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        List<Guid> artistsIds = new List<Guid>();
        string? matchedArtistName = null;

        // JF-411/JF-427: album resolved from the artist filter when no title was given.
        BaseItem? resolvedAlbum = null;
        BaseItem? matchedArtist = null;

        // The musician-slot album-title retry results (set by the JF-489 calling-word
        // strip hit and the JF-492 artist-miss retry hit): they feed the album play
        // path directly (the retry IS the album-title query; re-running it below would
        // double the database cost inside the Alexa window).
        IReadOnlyList<BaseItem>? musicianSlotAlbumResults = null;

        // Set when the JF-489 calling-word retry already ran an album-TITLE query for
        // the value the artist search then consumed: the JF-492 artist-miss retry
        // would re-issue the identical query that already missed (nothing mutated the
        // library between the two calls), so it is skipped and the not-found speaks
        // straight away (code-review 2026-09-05, one redundant bounded query inside
        // the Alexa window otherwise).
        bool musicianSlotTitleRetryMissed = false;

        // JF-702: set when the ER-resolution gate resolved the artist (the
        // collapse survivor). JF-884 widened what resolves: exact library-name
        // equality OR the fuzzy layer's variant-canonical resolve at
        // ErVariantResolutionThreshold (the "P!nk floyd" -> "Pink Floyd" shape,
        // deduped by resolved id). The JF-471/JF-473 gates
        // below exist to re-judge SEARCH results (the word-coverage free pass); a
        // survivor is proven evidence and must not be re-scored against the stale
        // rank-#1 canonical the search never validated.
        bool arbitrationResolvedArtist = false;

        // JF-715: the gate's scoped pool, shipped on the arbitration result. On
        // the zero-resolve fall-through leg the artist search below consumes it
        // instead of re-materializing the same pinned-view fetch (null on every
        // closed-gate leg, byte-identical to before).
        IReadOnlyList<BaseItem>? arbitrationPool = null;

        // JF-448 (review F2), set inside the musician block so album-only requests
        // pay nothing: pin ONE index snapshot for the search AND the JF-471
        // acceptance gate below, so the phonetic codes the gate reads belong to the
        // same publish the chain searched (SearchAsync's own Pin is idempotent on a
        // view; Pin degrades to live reads when the implementation cannot pin).
        IArtistIndex? pinnedArtistIndex = null;

        // JF-489 (device corr=f919db65, 2026-09-04): the it-IT NLU can put the
        // calling word AND the title into the MUSICIAN slot ('cerca un album chiamato
        // surfer rosa' -> album EMPTY, musician "chiamato surfer rosa"; a different
        // theft shape than JF-469's album-slot bleed, so the JF-469 album-path strip
        // never fires here). The raw value is guaranteed garbage as an artist name,
        // so BEFORE the artist search the calling word is stripped and the remainder
        // is tried ONCE as an album TITLE (one bounded indexed retry, the JF-383
        // shape; the same BuildAlbumQuery shape the album-title path runs). A hit
        // plays the album through the existing album play path; a miss continues to
        // the artist search with the STRIPPED value, which also keeps an artist
        // literally prefixed with a calling word reachable (the stripped query
        // still containment-matches the full name inside the JF-381 band; only the
        // 14-char 'che si chiama' prefix is long enough to exceed it) and makes
        // every not-found below name the stripped value, never the raw
        // calling-word bleed. When the musician value has no calling-word prefix
        // the retry never fires and the existing album-by-artist path below is
        // untouched.
        if (!string.IsNullOrWhiteSpace(musician)
            && string.IsNullOrWhiteSpace(album)
            && AlbumPlayService.TryStripLeadingAlbumCallingWord(musician, locale, out string strippedMusicianTitle))
        {
            Logger.LogDebug(
                "PlayAlbum: musician='{Musician}' starts with an album calling word and the album slot is empty, trying the stripped '{Stripped}' as an album title first (JF-489)",
                musician, strippedMusicianTitle);
            IReadOnlyList<BaseItem> strippedTitleAlbums = await RetryAsync(
                () => _libraryManager.GetItemList(AlbumPlay.BuildAlbumQuery(_libraryManager, jellyfinUser, user, strippedMusicianTitle, artistIds: null)),
                "GetAlbumsMusicianCallingWordStripped",
                cancellationToken).ConfigureAwait(false);
            Logger.LogInformation(
                "PlayAlbum: musician calling-word bleed, stripped album-title retry '{Stripped}' returned {ResultCount} albums (JF-489)",
                strippedMusicianTitle, strippedTitleAlbums.Count);

            if (strippedTitleAlbums.Count > 0)
            {
                // Hit: the user asked for the album BY TITLE. Clear the musician so
                // the artist search, the JF-471/JF-473 gates and the
                // by-name-and-artist not-found all stay out of the way; the retry's
                // results reach the album play path below.
                musician = null;
                album = strippedMusicianTitle;
                musicianSlotAlbumResults = strippedTitleAlbums;
            }
            else
            {
                // Miss: the stripped value is the only defensible artist query. The
                // title query for it already ran and missed, which the JF-492
                // artist-miss retry below must not repeat.
                musician = strippedMusicianTitle;
                musicianSlotTitleRetryMissed = true;
            }
        }

        // JF-659: the search value (canonical when ER resolved the slot, the
        // post-JF-489 raw otherwise); declared after the retry block above since
        // that block can clear or replace `musician` on its own paths. The later
        // JF-471/JF-473 gates only run on the artist-hit path, where it is unchanged.
        string? musicianSearch = canonicalMusician ?? musician;

        if (!string.IsNullOrWhiteSpace(musician))
        {
            pinnedArtistIndex = _artistIndex.Pin();

            // JF-702: the shared multi-value-ER gate (it owns the full contract),
            // placed after the pin so it reuses THIS view, and restricted to the
            // musician-only shape (the JF-411 album-by-artist resolution, the
            // "un disco di pink" / "gli album di pink" forms): with an album TITLE
            // in hand the confirm leg cannot preserve the requested album, so a
            // multi-value musician keeps today's rank-#1 scoped title search (the
            // PlaySong generic-word restriction applied to this handler's
            // constraint slot). On the musician-only shape a REAL ambiguity asks
            // which artist (the confirm leg plays the artist's songs instead of
            // resolving an album, the accepted JF-690 contract shift) and a
            // stale-catalog collapse proceeds on the proven survivor, which the
            // JF-471/JF-473 re-judgment gates below deliberately skip (see the
            // arbitrationResolvedArtist flag).
            if (string.IsNullOrWhiteSpace(album))
            {
                var arbitration = MultiValueErDisambiguation.TryArbitrate(
                    intentRequest, user, pinnedArtistIndex, _libraryManager, Logger, locale);
                if (arbitration.Ask != null)
                {
                    return arbitration.Ask;
                }

                arbitrationPool = arbitration.Pool;

                if (arbitration.ResolvedArtist is { } resolvedArtist)
                {
                    matchedArtist = resolvedArtist;
                    matchedArtistName = resolvedArtist.Name;
                    artistsIds.Add(resolvedArtist.Id);
                    arbitrationResolvedArtist = true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(musician) && artistsIds.Count == 0)
        {
            // The closed-gate leg only: artistsIds non-empty means the JF-702
            // gate already resolved the survivor above and the search is skipped.
            Logger.LogDebug("PlayAlbum: searching for artist filter='{Musician}'", musicianSearch);
            IReadOnlyList<BaseItem> artists = await Util.ArtistSearch.SearchAsync(
                musicianSearch!, user, _libraryManager, pinnedArtistIndex, Logger,
                (q, ct) => RetryAsync(() => _libraryManager.GetItemList(q), "GetArtists", ct),
                locale, cancellationToken, preloadedPool: arbitrationPool).ConfigureAwait(false);

            Logger.LogDebug("PlayAlbum: artist search returned {Count} results for '{Musician}'", artists.Count, musicianSearch);

            if (artists.Count == 0)
            {
                // JF-492 (device corr=7a54cdf1, 2026-09-05): 'cerca un album chiamato
                // surfer rosa' can fill ONLY the musician slot with the bare title (NO
                // calling-word prefix: Amazon's statistical fill consumed 'chiamato'
                // entirely, and the fill shape drifts BETWEEN requests, so the JF-489
                // prefix strip does not fire for this shape). The artist search then
                // consumed the title as an artist query and found nothing, and the flow
                // dead-ended right here. When NO album title is in hand, retry ONCE, as
                // an ALBUM TITLE, the exact value the artist search consumed (post any
                // JF-489 calling-word strip), through the same bounded BuildAlbumQuery
                // shape the JF-489 retry uses, BEFORE speaking the not-found. Strictly
                // the artist-MISS case, so every artist-hit flow below (JF-411
                // resolution, JF-471/JF-473 gates, no-albums messaging) is untouched.
                // A hit plays the album through the album play path (musician cleared,
                // so the JF-471/JF-473 gates and the by-name-and-artist not-found stay
                // out of the way; the retry results feed the play path without a
                // re-query, the JF-489 hit-path mechanism); a miss keeps today's
                // not-found naming the searched value. Skipped entirely when the
                // JF-489 retry already missed this exact value as a title, and
                // JF-659 (gate review, finding 1): skipped entirely when the slot
                // is ER-resolved. An ER match is positive evidence the user named
                // an ARTIST, so the "the slot actually carried a title" premise is
                // void; keeping only the raw value was no guard in the catalog-
                // typed locales (raw == canonical modulo case, and the
                // case-insensitive SearchTerm erases the difference), so a
                // stale-catalog miss would still auto-play an unrelated album
                // literally titled like the artist.
                if (string.IsNullOrWhiteSpace(album) && canonicalMusician == null && !musicianSlotTitleRetryMissed)
                {
                    string artistMissTitle = musician!;
                    Logger.LogDebug(
                        "PlayAlbum: artist search missed and the album slot is empty, retrying '{Musician}' as an album title (JF-492)",
                        artistMissTitle);
                    IReadOnlyList<BaseItem> artistMissAlbums = await RetryAsync(
                        () => _libraryManager.GetItemList(AlbumPlay.BuildAlbumQuery(_libraryManager, jellyfinUser, user, artistMissTitle, artistIds: null)),
                        "GetAlbumsArtistMissTitleRetry",
                        cancellationToken).ConfigureAwait(false);
                    Logger.LogDebug(
                        "PlayAlbum: artist-miss album-title retry '{Musician}' returned {ResultCount} albums (JF-492)",
                        artistMissTitle, artistMissAlbums.Count);

                    if (artistMissAlbums.Count > 0)
                    {
                        musician = null;
                        album = artistMissTitle;
                        musicianSlotAlbumResults = artistMissAlbums;
                    }
                    else
                    {
                        LogMiss("NotFoundAlbumByArtist", intentRequest);
                        return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundAlbumByArtist", locale, musician!));
                    }
                }
                else
                {
                    // Either an album title is already in hand (both slots filled) or
                    // the JF-489 retry already missed this value as a title: keep
                    // today's artist-filtered not-found, the retry is scoped to the
                    // musician-only no-calling-word fill shape.
                    LogMiss("NotFoundAlbumByArtist", intentRequest);
                    return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundAlbumByArtist", locale, musician));
                }
            }
            else
            {
                matchedArtist = artists[0];
                matchedArtistName = artists[0].Name;
                foreach (BaseItem artist in artists)
                {
                    artistsIds.Add(artist.Id);
                }
            }
        }

        // JF-411: "un disco dei X" (indefinite album-by-artist, e.g. "un disco dei Koop") fills
        // only the musician slot. Rather than discarding the artist behind an album-name
        // reprompt (which loops when the user repeats the phrase), resolve one of the artist's
        // albums and play it.
        if (string.IsNullOrWhiteSpace(album) && artistsIds.Count > 0)
        {
            // JF-471 judgment layer (live 2026-09-03 corr=38498471): Amazon entity
            // resolution stole the album span of "riproduci album dark side of the
            // moon" into the musician slot (JF-469, not fixable at the model), the
            // search chain's JF-437 word-coverage tier matched the band "Dark Dark
            // Dark" (name word "dark" inside the query's {dark, side, moon}) at
            // honest fuzzy score 42 with NO phonetic collision, and the skill
            // silently played that band's album. The word-coverage tier is a free
            // pass (no score bar), and unlike PlayArtistSongs this path had no
            // downstream judgment. The gate re-scores the match through the SAME
            // matcher overload and threshold the fuzzy tiers use, so every match
            // the tiers themselves accepted still auto-plays (exact/containment
            // "pink floyd", ASR truncation "crash" -> "Crash Test Dummies",
            // qualifier queries "miles davis live", and the JF-381 phonetic
            // accent-drift class "cup" -> "Koop"); only the below-threshold free
            // pass is refused. Per the JF-363 band semantics a score below the
            // normal threshold is the always-not-found band, so the refusal is the
            // clean NotFoundAlbumByArtist (spoken with the user's own words), not an
            // offer. Scoped to the album-by-artist resolution: an album TITLE
            // present keeps today's behavior unchanged.
            if (matchedArtist != null
                && !arbitrationResolvedArtist
                && !CrossMedia.PassesArtistMatchAcceptance(matchedArtist, musicianSearch!, user, pinnedArtistIndex, out int acceptanceScore, musicianKanaOrigin))
            {
                Logger.LogInformation(
                    "PlayAlbum: artist match '{Artist}' for musician='{Musician}' fails the fuzzy/phonetic tier acceptance (word-coverage free pass, score={Score} below {Threshold}), refusing the album-by-artist auto-play (JF-471)",
                    matchedArtist.Name, musicianSearch, acceptanceScore, FuzzyMatcher.GetDefaultThreshold(user));
                LogMiss("NotFoundAlbumByArtist", intentRequest);
                return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundAlbumByArtist", locale, musician!));
            }

            // JF-473 (JF-377 parity): the acceptance gate above refuses the below-threshold
            // free pass, but a single-word artist whose name is genuinely CONTAINED in a
            // stolen album span passes it by construction ("dark side of the moon" with an
            // artist literally named "Dark": the containment shortcut scores 90, above the
            // bar). PlayArtistSongs has downgraded exactly this shape to a yes/no prompt
            // since JF-377 (nonsense queries and carrier-bleed real-artist queries are
            // string-indistinguishable, so prompt, never reject); this is the same shape
            // at the album-by-artist acceptance point, so both paths treat coincidental
            // containment identically. The shared predicate returns false for every
            // legitimate containment class the JF-471 pins protect (whole-word carrier
            // form "u2" in "un disco di u2", qualifier "miles davis live", exact/full-name
            // and ASR-truncation shapes), so those keep auto-playing. Yes routes through
            // YesIntentHandler.PlayArtist (disambig_type=artist); No walks the shared
            // disambiguation cycle to NoMoreMatches.
            if (matchedArtist != null
                && !arbitrationResolvedArtist
                && Util.ArtistSearch.IsCoincidentalContainmentMatch(musicianSearch!, matchedArtist.Name, locale))
            {
                Logger.LogInformation(
                    "PlayAlbum: artist match '{Artist}' for musician='{Musician}' is coincidental containment, downgrading the album-by-artist auto-play to a yes/no prompt (JF-473/JF-377)",
                    matchedArtist.Name, musicianSearch);
                var matches = new List<(Guid Id, string Name, string? ArtUrl)>
                {
                    (matchedArtist.Id, matchedArtist.Name, Launch.GetImageUrl(matchedArtist.Id.ToString("N"), user))
                };
                return DisambiguationHelper.AskFirstMatch(matches, DisambiguationHelper.MediaTypeArtist, locale, context);
            }

            InternalItemsQuery artistAlbumQuery = AlbumPlay.BuildAlbumQuery(_libraryManager, jellyfinUser, user, searchTerm: null, artistIds: artistsIds.ToArray(), albumArtistsOnly: true);

            // JF-427: explicit deterministic order; the query previously had NO OrderBy, so the
            // pick was an arbitrary database row that could change after an unrelated rescan. The
            // authoritative most-tracks ranking happens in memory (PickMostTracksRelease); these
            // keys give the fetch a stable shape and mirror its tie-breaks (AC#1).
            artistAlbumQuery.OrderBy = new[] { (ItemSortBy.ProductionYear, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending) };

            IReadOnlyList<BaseItem> artistAlbums = await RetryAsync(
                () => _libraryManager.GetItemList(artistAlbumQuery),
                "GetArtistAlbums",
                cancellationToken).ConfigureAwait(false);

            if (artistAlbums.Count == 0)
            {
                LogMiss("NotFoundAlbumByArtist", intentRequest);
                return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundAlbumByArtist", locale, matchedArtistName!));
            }

            // JF-427 selection policy: prefer the release with the MOST tracks (a full studio
            // release over a single/EP/live sampler), so "un disco di X" plays a defensible
            // album instead of an arbitrary row. JF-443: counts come from COUNT-only
            // queries over the top-K candidates in the deterministic order (was: one query
            // materializing every Audio row of the artist's ENTIRE catalog, 1,533 rows for
            // a 107-album artist on the live library, all deserialized inside the Alexa
            // window under RetryAsync).
            IReadOnlyList<BaseItem> rankedCandidates = RankByDeterministicOrder(artistAlbums)
                .Take(MaxRankedAlbumCandidates)
                .ToList();
            IReadOnlyDictionary<Guid, int> trackCounts = await GetAlbumTrackCountsAsync(jellyfinUser, rankedCandidates, cancellationToken).ConfigureAwait(false);
            resolvedAlbum = PickMostTracksRelease(artistAlbums, trackCounts);

            album = resolvedAlbum.Name;
            Logger.LogInformation(
                "PlayAlbum: no album title given, picked '{Album}' by artist '{Artist}' out of {CandidateCount} releases (most-tracks policy; indefinite album-by-artist, JF-411/JF-427)",
                album, matchedArtistName, artistAlbums.Count);
        }

        // JF-442: an album title is guaranteed from here on. Either the user said one
        // (the both-slots-empty case returned at the entry elicit above), a
        // musician-slot title retry set it (the JF-489 calling-word strip or the JF-492
        // artist-miss retry; the strip predicate never yields an empty remainder), or
        // the JF-411 block above resolved it. The old both-empty flow
        // guard here was unreachable for every library state except a MusicAlbum row
        // with a null/whitespace Name, which Jellyfin's scanner does not produce; the
        // proof is recorded in the JF-442 task notes.
        //
        // JF-427: carry the album resolved from the artist filter instead of re-querying by
        // its name. The re-query went through SearchTerm, which can miss on accent/index
        // normalization, and a miss cascaded into the artist-less full-catalog query plus
        // the library-wide fuzzy match below, all inside the 6s retry budget. The BaseItem
        // is already in hand.
        //
        // JF-743: the term the `albums` list below was actually QUERIED with. `album`
        // itself is the queried term on every producer except the JF-469 stripped retry,
        // which deliberately keeps the raw value ("chiamato X") for the not-found speech;
        // the exact-name pick-off in the multi-match block must compare against what was
        // queried, so the retry updates this shadow instead.
        string effectiveAlbumTerm = album!;
        IReadOnlyList<BaseItem> albums;
        if (resolvedAlbum != null)
        {
            Logger.LogDebug("PlayAlbum: using the album resolved from the artist filter, skipping the re-query by name");
            albums = new List<BaseItem> { resolvedAlbum };
        }
        else if (musicianSlotAlbumResults != null)
        {
            Logger.LogDebug("PlayAlbum: using the musician-slot album-title retry results (JF-489/JF-492), skipping the re-query by name");
            albums = musicianSlotAlbumResults;
        }
        else
        {
            var albumSearchQuery = AlbumPlay.BuildAlbumQuery(_libraryManager, jellyfinUser, user, album, artistsIds.ToArray());

            Logger.LogDebug("PlayAlbum: querying Jellyfin with searchTerm='{Album}', artistIds={ArtistIdsCount}, types=MusicAlbum", album, artistsIds.Count);
            albums = await RetryAsync(
                () => _libraryManager.GetItemList(albumSearchQuery),
                "GetAlbums",
                cancellationToken).ConfigureAwait(false);
            Logger.LogDebug("PlayAlbum: Jellyfin returned {ResultCount} albums", albums.Count);

            // JF-469 calling-word strip, RAW-FIRST fallback (the JF-383 ArtistIds-retry
            // shape): the it-IT NLU can bleed the literal calling word into the album
            // slot value ('cerca un album chiamato X' -> album "chiamato X"; the model
            // layer is evidenced insufficient, see TryStripLeadingAlbumCallingWord).
            // Only when the raw-value query above missed AND the value starts with a
            // locale calling word, retry ONCE with the stripped title, so an album
            // actually titled "Chiamato qualcosa" is still found by the raw query and
            // never displaced. The raw value stays in `album` for every log line and
            // the not-found speech below.
            if (albums.Count == 0 && AlbumPlayService.TryStripLeadingAlbumCallingWord(album, locale, out string strippedAlbumTitle))
            {
                albums = await RetryAsync(
                    () => _libraryManager.GetItemList(AlbumPlay.BuildAlbumQuery(_libraryManager, jellyfinUser, user, strippedAlbumTitle, artistsIds.ToArray())),
                    "GetAlbumsStrippedCallingWord",
                    cancellationToken).ConfigureAwait(false);
                Logger.LogInformation(
                    "PlayAlbum: raw album query '{RawAlbum}' missed, calling-word-stripped retry '{StrippedAlbum}' returned {ResultCount} albums (JF-469)",
                    album, strippedAlbumTitle, albums.Count);
                effectiveAlbumTerm = strippedAlbumTitle;
            }
        }

        if (albums.Count == 0 && !string.IsNullOrWhiteSpace(musician))
        {
            // album! per the title-guaranteed invariant documented above (JF-442).
            LogMiss("NotFoundAlbumByNameAndArtist", intentRequest);
            return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundAlbumByNameAndArtist", locale, album!, matchedArtistName!));
        }

        string? fuzzyAlbumAnnouncement = null;
        if (albums.Count == 0 && album!.Length >= AlbumPlayService.MinFuzzyAlbumQueryLength)
        {
            // Fuzzy fallback: ASR may transcribe the album name with accents or
            // Italian-vs-English spelling that Jellyfin's search index doesn't normalize
            // (e.g. "caffè" vs "Cafe"). Match against the user's albums via FuzzyMatcher
            // partial-ratio (Levenshtein, NOT Double Metaphone — true phonetic matching
            // would need a precomputed album index, cf. ArtistIndexService). JF-336.
            // Min-length guard: very short queries produce too many substring false
            // positives across a full-catalog scan (e.g. "red", "aria") — skip them.
            Logger.LogDebug("PlayAlbum: exact search miss, trying fuzzy fallback for '{Query}'", album);
            var phoneticAlbumQuery = AlbumPlay.BuildAlbumQuery(_libraryManager, jellyfinUser, user, searchTerm: null, artistIds: null);
            // JF-446 (finding 5): the full-catalog scan reads only a.Name downstream;
            // use the cheap DTO shape instead of materializing images/userdata/
            // current-program for every album in the library.
            phoneticAlbumQuery.DtoOptions = AlbumPlayService.CheapDtoOptions();
            IReadOnlyList<BaseItem> allAlbums = await RetryAsync(
                () => _libraryManager.GetItemList(phoneticAlbumQuery),
                "GetAlbumsPhonetic",
                cancellationToken).ConfigureAwait(false);

            // Single best with the JF-408/478 embedded-containment guard. JF-412: the
            // guard blocks only the embedded WINNER, not the whole tier (live shape:
            // "walls for cup" over the real catalog ranks "O" first at 90, refused, with
            // "Waltz for Koop" next at 61, above threshold, previously lost). NOTE: a
            // multi-match here still auto-plays the best; real disambiguation for
            // different-name collisions (several "Greatest Hits") is tracked in JF-341.
            // JF-773: the selector resolves through the score-time romaji reading
            // (KeywordMatcher.ScoringName) so a kana-tagged album competes on the
            // reading the always-romanized query is in (the JF-755 matched-reading
            // pair, shared with the cascade's arm in AlbumPlayService); the
            // announcement below still speaks the DISPLAY name.
            // JF-662: the kana-origin album bar on this arm, the FIRST fuzzy
            // acceptance point a kana album miss flows through and one gate before
            // the JF-660-fixed entity fallback below (with both gated, every
            // FUZZY album acceptance surface on PlayAlbum is covered; the exact
            // SearchTerm tier and the JF-411/JF-489/JF-492 hit paths are literal
            // indexed acceptance, the same class PlaySong's primary path keeps
            // ungated). The bare default threshold accepts the plain-fuzzy class
            // a romaji query false-accepts ('bitoruzu' plain-matched 'Bitorudzu'
            // at 75 with no code collision), so a kana-origin query demands the
            // real length-banded Double Metaphone collision (one shared
            // definition with the JF-345 cascade's JF-661 bar). JF-776 (B1): the
            // bar rides the JF-412 walk as the acceptance predicate instead of a
            // refuse-and-stop head-check, so a refused suffixed sibling listed
            // before the exact album no longer shadows it; a refused library with
            // no alternate above threshold still falls through to the honest
            // album not-found (the JF-662 bait pins). `album` is the ROMANIZED
            // local (JF-643); the flag was captured on the raw slot at entry, and
            // the capture stays exact here: every later reassignment of `album`
            // (JF-489/JF-492 retries, JF-411 resolution) guarantees a non-empty
            // album result, so this arm never runs with their values.
            // The bar's query codes encode once and only when armed (the
            // codes-carried encode-once idiom; disarmed requests pay no encode).
            Func<BaseItem, bool>? albumBar = null;
            if (albumKanaOrigin)
            {
                var albumQueryCodes = DoubleMetaphone.Encode(album);
                albumBar = a => AlbumPlayService.PassesKanaOriginAlbumAcceptance(albumQueryCodes, album.Length, a);
            }

            var fuzzyMatch = CrossMedia.FindBestNonEmbeddedMatch(
                album, allAlbums, a => Util.KeywordMatcher.ScoringName(a.Name), FuzzyMatcher.GetDefaultThreshold(user), albumBar);

            if (fuzzyMatch.HasValue)
            {
                Logger.LogInformation(
                    "PlayAlbum: fuzzy fallback matched album '{Name}' score={Score} for query='{Query}'",
                    fuzzyMatch.Value.Item.Name, fuzzyMatch.Value.Score, album);
                albums = new List<BaseItem> { fuzzyMatch.Value.Item };
                // The exact search missed, so the matched album name may differ from
                // what the user said (accents, spelling). Announce it so voice-only
                // devices know which album is playing (JF-339).
                fuzzyAlbumAnnouncement = ResponseStrings.Get("FoundAlbumInstead", locale, fuzzyMatch.Value.Item.Name);
            }
        }

        if (albums.Count == 0)
        {
            // Cross-media artist fallback (JF-446): the NLU may have routed an artist name
            // to PlayAlbumIntent, and an artist ANSWER to the both-empty album elicit
            // (JF-422) lands in this slot. The shared gate (TryEntityFallbackAsync)
            // tokenizes before the word-count guard (so "di pink floyd" no longer
            // dead-ends at 3 raw words) and accepts through the phonetic artist-search
            // thresholds, with the JF-363 Confirm/AutoServe band for sub-strict matches.
            // Search order is unchanged (deliberate, JF-446 finding 3): the album-title
            // search above runs first, so a self-titled album still preempts the artist
            // fallback; the artist answer only plays on a title miss.
            SkillResponse? artistFallback = await CrossMedia.TryEntityFallbackAsync(
                album!, jellyfinUser!, user, session, context, locale,
                _libraryManager, _userDataManager, _queueManager, _artistIndex,
                "PlayAlbum", cancellationToken,
                notFoundMediaType: DisambiguationHelper.MediaTypeAlbum,
                // JF-660: album is the ROMANIZED local; the flag captured on the raw
                // slot at entry keeps the JF-652 artist bar live here.
                kanaOrigin: albumKanaOrigin).ConfigureAwait(false);
            if (artistFallback != null)
            {
                return artistFallback;
            }

            LogMiss("NotFoundAlbumByName", intentRequest);
            return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundAlbumByName", locale, album!));
        }

        if (albums.Count > 1)
        {
            // Disambiguate distinct-name collisions only for Confirm users (AutoPlay users opted
            // out of prompts). Same-name duplicates always auto-play (a "X or X?" prompt is useless).
            // Divergence (JF-427): this path deliberately keeps the NAME ordering as its pick
            // policy and does NOT apply PickMostTracksRelease. The name sort also orders the
            // disambiguation prompt list, and the track-count policy would add a tracks query
            // to this multi-match hot path; the user named an album here, so alphabetical is
            // already a defensible pick. The two paths diverge on purpose.
            // JF-743 exact pick-off: the JF-427 alphabetical order also fed the Take(3)
            // below, which could bury the album whose name IS the queried title at rank 4
            // (query "rush" over Gold/Love/Midnight Rush + Rush): unaskable for Confirm
            // users and the wrong auto-play for AutoPlay users. An exact name (the shared
            // JF-420.1 predicate IsExactNameMatch: case-insensitive, end-trimmed) is the
            // strongest signal in the set, so it ranks FIRST against the term the list was
            // QUERIED with (effectiveAlbumTerm, so the JF-469 stripped retry is covered
            // too): the ask speaks it first, albums[0] plays it, and the remaining list
            // keeps the JF-427 alphabetical order. With no exact name present every
            // candidate shares the first ordering key and the ThenBy reproduces today's
            // order exactly; candidates tying on BOTH keys (same-name duplicates,
            // whatever their relation to the query) keep insertion order via LINQ's
            // stable sort, so the same-name auto-play below is unchanged.
            albums = albums
                .OrderByDescending(a => Util.ArtistSearch.IsExactNameMatch(effectiveAlbumTerm, a.Name))
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            bool exactRankedFirst = Util.ArtistSearch.IsExactNameMatch(effectiveAlbumTerm, albums[0].Name);
            if (exactRankedFirst)
            {
                Logger.LogDebug("PlayAlbum: exact name '{ExactName}' (id={ExactId}) ranked first among {Count} matches (JF-743)", albums[0].Name, albums[0].Id, albums.Count);
            }
            bool distinctNames = albums.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            if (distinctNames && user.FuzzyMatchBehavior != FuzzyMatchBehavior.AutoPlay)
            {
                Logger.LogDebug("PlayAlbum: {Count} distinct-name albums, prompting disambiguation", albums.Count);
                var matches = albums.Take(3).Select(a => (a.Id, a.Name, (string?)Launch.GetImageUrl(a.Id.ToString("N"), user))).ToList();
                return DisambiguationHelper.AskFirstMatch(matches, DisambiguationHelper.MediaTypeAlbum, locale, context);
            }

            Logger.LogDebug("PlayAlbum: {Count} albums, auto-playing the first", albums.Count);
            albums = new List<BaseItem> { albums[0] };
        }

        // First track page for fast time-to-audio; remaining tracks are fetched on
        // demand by PlaybackNearlyFinished. JF-345: the play flow lives in the
        // shared AlbumPlay collaborator (BuildAlbumPlayResponseAsync) so the
        // song-to-album cascade plays albums with the SAME queue semantics as a
        // direct album request.
        return await AlbumPlay.BuildAlbumPlayResponseAsync(
            albums[0],
            jellyfinUser!,
            user,
            session,
            context,
            locale,
            _libraryManager,
            _userDataManager,
            _queueManager,
            "PlayAlbum",
            // If the album came from the fuzzy fallback (exact search missed), speak the
            // matched name so the user knows what's playing (same mechanism as the
            // artist fallback's announcement in BuildArtistSongsResponseAsync, JF-339).
            announcement: fuzzyAlbumAnnouncement,
            request: intentRequest,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// JF-427/JF-443: track counts per album ID, from COUNT-only queries. Each query reads
    /// TotalRecordCount with Limit=0 so no row is materialized or deserialized (the pattern
    /// Jellyfin's own Folder.GetChildCount uses; on the NRE that SafeGetItemsResult catches,
    /// its GetItemList fallback materializes Take(0) rows, so the count degrades to 0 and
    /// the album falls to the deterministic tie-break instead of throwing). TWO query
    /// shapes, one per server-side linking mechanism (Jellyfin BaseItemRepository, verified
    /// at v10.11.8 and v10.11.11):
    /// - ParentId (primary) is the ENTITY link (e.ParentId == album.Id, the folder
    ///   hierarchy): it counts exactly the album's child tracks however their raw Album
    ///   tag is spelled. This removes the tag-matching edge of the old sweep (counts
    ///   grouped by the track's raw tag and looked up by MusicAlbum.Name), which zeroed
    ///   well-formed albums whose tags carry "Name (Disc 1)", accent or trailing-space
    ///   variants.
    /// - AlbumIds (fallback, fired only when the ParentId count is 0) is a raw-tag NAME
    ///   match, NOT an entity link: the server resolves the album entities by ID and
    ///   compares each track's raw Album tag string against the album's Name
    ///   (f.Name == e.Album). Some malformed/split albums have broken ParentId linkage
    ///   while the raw tag still links their tracks (the JF-338 "Jazz Cafe" shape; the
    ///   play path above keeps an AlbumIds retry for the same reason), so this second
    ///   query preserves their counts. Malformed albums are rare, so the extra query is
    ///   an uncommon cost.
    /// </summary>
    /// <param name="jellyfinUser">The Jellyfin user for the query.</param>
    /// <param name="albums">The candidate albums (already capped and ordered by the caller).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Album ID to track count; ids absent from the map count as 0.</returns>
    private async Task<IReadOnlyDictionary<Guid, int>> GetAlbumTrackCountsAsync(
        Jellyfin.Database.Implementations.Entities.User? jellyfinUser,
        IReadOnlyList<BaseItem> albums,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, int>();

        // Single-album elision (kept from the pre-JF-443 sweep): with <= 1 candidate the
        // count cannot change PickMostTracksRelease's pick; skip the query. On the live
        // library this covers 486 of 674 artists (single-album).
        if (albums.Count <= 1)
        {
            return counts;
        }

        foreach (BaseItem album in albums)
        {
            // Primary: the ParentId entity-link count (tag spelling irrelevant).
            QueryResult<BaseItem> result = await RetryAsync(
                () => Search.SafeGetItemsResult(_libraryManager, BuildTrackCountQuery(jellyfinUser, album.Id, byParentId: true)),
                "GetAlbumTrackCountByParentId",
                cancellationToken).ConfigureAwait(false);

            if (result.TotalRecordCount == 0)
            {
                // Fallback: the AlbumIds raw-tag name count, for malformed albums whose
                // ParentId linkage is broken but whose tracks still carry the album's
                // name tag (JF-338).
                result = await RetryAsync(
                    () => Search.SafeGetItemsResult(_libraryManager, BuildTrackCountQuery(jellyfinUser, album.Id, byParentId: false)),
                    "GetAlbumTrackCountByAlbumIds",
                    cancellationToken).ConfigureAwait(false);
            }

            counts[album.Id] = result.TotalRecordCount;
        }

        return counts;
    }

    /// <summary>
    /// Builds a COUNT-only track query for <see cref="GetAlbumTrackCountsAsync"/>: Limit=0
    /// keeps TotalRecordCount (the COUNT) while Take(0) skips item materialization
    /// entirely (verified against Jellyfin 10.11.8 BaseItemRepository.ApplyQueryPaging,
    /// which applies Take(Limit) in both the count and list paths).
    /// </summary>
    /// <param name="jellyfinUser">The Jellyfin user for the query.</param>
    /// <param name="albumId">The album to count the tracks of.</param>
    /// <param name="byParentId">True for the ParentId entity-link count; false for the AlbumIds raw-tag name count.</param>
    /// <returns>The COUNT-only query.</returns>
    private static InternalItemsQuery BuildTrackCountQuery(Jellyfin.Database.Implementations.Entities.User? jellyfinUser, Guid albumId, bool byParentId)
    {
        var q = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            Limit = 0,
            DtoOptions = AlbumPlayService.CheapDtoOptions()
        };

        if (byParentId)
        {
            q.ParentId = albumId;
        }
        else
        {
            q.AlbumIds = new[] { albumId };
        }

        return q;
    }

    /// <summary>
    /// JF-443: the deterministic candidate order for the COUNT cap: newest
    /// ProductionYear, then Name, then Id. This mirrors the fetch query's OrderBy
    /// (ProductionYear/SortName, JF-427) and PickMostTracksRelease's tie-breaks, but is
    /// computed in memory so the order stays TOTAL (Id breaks every remaining tie)
    /// regardless of database row order.
    /// </summary>
    /// <param name="albums">The artist's candidate albums.</param>
    /// <returns>The albums in deterministic order.</returns>
    private static IOrderedEnumerable<BaseItem> RankByDeterministicOrder(IReadOnlyList<BaseItem> albums)
    {
        return albums
            .OrderByDescending(a => a.ProductionYear ?? int.MinValue)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Id);
    }

    /// <summary>
    /// JF-427 selection policy for the indefinite album-by-artist path ("un disco di X"):
    /// prefer the release with the MOST tracks (a full studio release over a single, EP or
    /// live sampler), tie-broken by <see cref="RankByDeterministicOrder"/> (newest
    /// ProductionYear, then Name, then Id). Track count is not an ItemSortBy member in
    /// the Jellyfin 10.11 SDK, so the ranking runs in memory over the artist's albums;
    /// the tie-breaks make the order TOTAL and independent of database row order, so a
    /// library rescan cannot change which album plays.
    /// </summary>
    /// <param name="albums">The artist's candidate albums.</param>
    /// <param name="trackCountsByAlbumId">Track counts keyed by album ID, from <see cref="GetAlbumTrackCountsAsync"/>; uncounted candidates rank as 0 tracks.</param>
    /// <returns>The album to play.</returns>
    private static BaseItem PickMostTracksRelease(IReadOnlyList<BaseItem> albums, IReadOnlyDictionary<Guid, int> trackCountsByAlbumId)
    {
        // OrderByDescending is a stable sort in LINQ-to-Objects, so applying the count
        // key over RankByDeterministicOrder keeps that order as the tie-break; the count
        // cap and the tie-break therefore share ONE order definition by construction.
        return RankByDeterministicOrder(albums)
            .OrderByDescending(a => trackCountsByAlbumId.TryGetValue(a.Id, out int trackCount) ? trackCount : 0)
            .First();
    }
}