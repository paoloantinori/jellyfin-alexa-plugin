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
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// The JF-315 album/playlist-play collaborator (census cluster G, extracted from
/// BaseHandler batch 8): the ONE album query shape (BuildAlbumQuery, the JF-345
/// contract shared by PlayAlbum's own search and the song-to-album cascade), the
/// JF-469 calling-word strip, the JF-345 song-to-album cascade
/// (TryAlbumFallbackAsync), the ONE album play flow (BuildAlbumPlayResponseAsync,
/// the JF-338 AlbumIds retry + resume index + crash-recovery queue +
/// progressive continuation), and the shared playlist play flow
/// (BuildPlaylistPlayResponseAsync, the JF-455 visibility filter + shuffle arm).
/// NAMESPACE PLACEMENT (the CrossMediaFallback precedent, not the Util home of
/// SearchService/PlaybackLaunchBuilder): BuildPlaylistPlayResponseAsync resolves
/// its disambiguation through DisambiguationHelper (the MediaTypePlaylist
/// vocabulary and the AskFirstMatch prompt), which lives in THIS namespace; no
/// Util file references the Handler namespace and this extraction keeps it that way.
/// JF-408 DISCIPLINE (fuzzy-recall-vs-judgment-layers): the auto-play DECISION
/// block (HandleFuzzyMiss and FuzzyMissOutcome) deliberately STAYED on
/// BaseHandler (the batch-6 stay; rationale in the SearchService class doc).
/// The playlist flow reaches it through the composition-time delegate below, so
/// the moved body is exactly one more caller of the decision block, and the
/// decision stays at its decision point; the site-level JF-526 pre-check moved
/// WITH its call site as verbatim code. This class must never grow a NEW
/// judgment shape (that is a JF-408-class decision, not cleanup).
/// STATELESS by construction (readonly config + logger + the three composed
/// collaborators + the fuzzy-miss delegate), so the singleton-handlers
/// constraint BaseHandler documents is preserved.
/// COMPOSITION DECISION (the SearchService/PlaybackLaunchBuilder/CrossMediaFallback
/// precedent): BaseHandler constructs one instance per handler in its own ctor and
/// exposes it as the protected-internal readonly <c>AlbumPlay</c> property;
/// handlers consume it through that inherited get-only property, so the 61
/// handler ctors stay untouched.
/// </summary>
public sealed class AlbumPlayService
{
    /// <summary>
    /// Delegate seam to BaseHandler's own <see cref="BaseHandler.HandleFuzzyMiss"/>
    /// for <see cref="BaseItem"/> candidates (the one shape the playlist flow
    /// calls), wired at composition time. Non-generic on purpose: the single
    /// moved call site instantiates T = <see cref="BaseItem"/>, and a
    /// method-group conversion from the generic method would have to close the
    /// type argument anyway.
    /// </summary>
    /// <param name="query">The original search query.</param>
    /// <param name="candidates">The full list of candidate items.</param>
    /// <param name="selector">Function to extract the SCORING text from an item: the reading-side resolver when the caller adopted it, the display name otherwise.</param>
    /// <param name="matchExtractor">Function to create disambiguation match list from the best candidate.</param>
    /// <param name="mediaType">The media type for disambiguation state.</param>
    /// <param name="locale">The locale for localized responses.</param>
    /// <param name="autoPlayFunc">Optional async function to play the suggested item in AutoPlay mode.</param>
    /// <param name="user">The plugin user (threshold override).</param>
    /// <param name="speechSelector">Optional display-name selector for SPOKEN surfaces (the JF-755 seam, threaded by JF-776): pass it whenever <paramref name="selector"/> resolves through ScoringName, so the qualifier and the ask keep speaking the display name.</param>
    public delegate Task<(BaseHandler.FuzzyMissOutcome Outcome, SkillResponse? Response)> FuzzyMissHandler(
        string query,
        IReadOnlyList<BaseItem> candidates,
        Func<BaseItem, string> selector,
        Func<BaseItem, List<(Guid Id, string Name)>> matchExtractor,
        string mediaType,
        string locale,
        Func<BaseItem, Task<SkillResponse>>? autoPlayFunc,
        Entities.User? user,
        Func<BaseItem, string>? speechSelector = null);

    /// <summary>
    /// Minimum album-query length to attempt the bounded fuzzy album tier. Shorter
    /// queries (e.g. "red", "aria") produce too many substring false positives. Shared
    /// by PlayAlbum's own fuzzy fallback and the JF-345 song-to-album cascade.
    /// </summary>
    public const int MinFuzzyAlbumQueryLength = 4;

    /// <summary>
    /// JF-345: minimum fuzzy-match score for the song-to-album cascade (a bare
    /// "play abbey road" in the free-text locales routes to PlaySong, misses,
    /// and used to dead-end in a song not-found). Containment-grade (equal to
    /// <see cref="FuzzyMatcher.ContainmentScore"/>), deliberately STRICTER than the
    /// artist cascade's <see cref="CrossMediaFallback.CrossMediaArtistThreshold"/> because song/album
    /// name overlap is far more common than artist/mood overlap: only a near-exact
    /// album name substitutes. Apply via
    /// <c>FuzzyMatcher.GetEffectiveThreshold(user, CrossMediaAlbumThreshold)</c>
    /// so a user who raised FuzzyMatchThreshold is still respected.
    /// Moved here with its only consumer, TryAlbumFallbackAsync (JF-315 batch 8).
    /// </summary>
    public const int CrossMediaAlbumThreshold = 90;

    /// <summary>
    /// JF-469: calling-word prefixes that can bleed INTO a title slot value, keyed by
    /// the full locale string (the CancelWords vocabulary precedent). The it-IT NLU
    /// fills the album slot with the literal calling word for shapes the model layer
    /// cannot anchor (profile-nlu evidence, it-IT model rebuilt 2026-09-04, skill
    /// 33dfacd5, deterministic across double probes): 'cerca un album chiamato dark
    /// side of the moon' -> album "chiamato dark side of the moon"; "c'e un album
    /// chiamato thriller" -> album "chiamato thriller"; 'un album che si chiama
    /// surfer rosa' -> album "che si chiama surfer rosa". The JF-441 sample additions
    /// did not stop the fill, so the handler-side strip is the sanctioned fix.
    /// Entries carry a trailing space so a strip can never cut a word fragment (an
    /// album titled "Chiamatole" does not match "chiamato ").
    /// </summary>
    private static readonly Dictionary<string, string[]> AlbumCallingWordPrefixes = new(StringComparer.Ordinal)
    {
        // 'chiamato'/'chiamata' are the evidenced bleed and its natural gender twin;
        // 'che si chiama' is the second evidenced fill shape; 'di nome' is the same
        // natural family (today Amazon absorbs that span into the musician slot
        // instead, so it is listed for the fill shape, not a routed one).
        // Scope is it-IT ONLY by evidence: the other 16 locales carry calling-word
        // samples on SONG paths alone (called/llamada/chamada/appelee), never on the
        // album path, and their fills are clean (en-US probe 2026-09-04: 'find a
        // song called breathe' -> titleKeywords "breathe"). Add a locale key only
        // with a probe showing the same bleed in that locale.
        ["it-IT"] = new[] { "chiamato ", "chiamata ", "che si chiama ", "di nome " }
    };

    /// <summary>
    /// JF-469: strips a leading locale calling word from a raw slot value, for the
    /// one-bounded-retry pattern. CONTRACT: the strip is a FALLBACK, never a
    /// preemptive rewrite. The caller MUST first run its query with the RAW value and
    /// only retry with the stripped value on a confirmed miss (the JF-383
    /// ArtistIds-retry shape, one extra query), so an album actually titled
    /// "Chiamato qualcosa" stays findable through the raw query. The raw value also
    /// stays the value for every log line and the not-found speech (the user said
    /// "chiamato X"; the not-found names what they said).
    /// SANCTIONED DEVIATION (JF-489): the musician-slot caller skips the raw-first
    /// leg for its ARTIST query only, because "chiamato X" as an artist name is
    /// guaranteed garbage (no artist is named with a leading calling word in any
    /// locale vocabulary): it retries the stripped value as an ALBUM title first
    /// (raw-first still applies there), and the artist search runs on the stripped
    /// value. Raw-artist reachability is preserved through the JF-381 containment
    /// band (a calling-word-named artist like "Chiamato Moe" matches via
    /// containment when the user's query is the bare name).
    /// </summary>
    /// <param name="slotValue">The raw slot value as Alexa delivered it.</param>
    /// <param name="locale">The request locale; locales without an entry never strip.</param>
    /// <param name="stripped">The calling-word-stripped value when the method returns true.</param>
    /// <returns>True when a calling word was stripped and a non-empty title remains.</returns>
    public static bool TryStripLeadingAlbumCallingWord(string? slotValue, string locale, out string stripped)
    {
        stripped = string.Empty;
        if (string.IsNullOrWhiteSpace(slotValue) || !AlbumCallingWordPrefixes.TryGetValue(locale, out string[]? prefixes))
        {
            return false;
        }

        // The ONE single-cut primitive (JF-610): space-baked entries mean a bare
        // calling word ("chiamata" alone) never cuts - the raw value stays.
        string value = slotValue;
        if (Util.CarrierPhrase.TryStripLeading(ref value, prefixes))
        {
            stripped = value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The cheap DTO shape for queries that read only names/ids (JF-443/JF-446): no
    /// images, no userdata, no current program. Fresh instance per call (DtoOptions is
    /// mutable; a shared instance could be mutated through one query and leak into
    /// another). Shared by PlayAlbum's fuzzy fallback and the JF-345 song-to-album
    /// cascade.
    /// </summary>
    /// <returns>A minimal DtoOptions.</returns>
    public static DtoOptions CheapDtoOptions() => new DtoOptions(false) { EnableImages = false, EnableUserData = false, AddCurrentProgram = false };

    /// <summary>
    /// JF-661/JF-662: the kana-origin album bar, the ONE shared definition consumed
    /// by every album auto-play decision point fed by a kana-origin query (the JF-345
    /// song-to-album cascade's 90-bar acceptance and PlayAlbum's own JF-336 fuzzy
    /// arm's 60-bar): a real length-banded Double Metaphone code collision between
    /// the romanized query and the album name (the JF-654 title-collision shape,
    /// shared with the song bar; album names carry the same '(Deluxe Edition)'
    /// parenthetical-metadata suffixes, so the band reads the stripped name). NO
    /// plain-score leg by design: on the FuzzyMatcher scale plain PartialRatio
    /// reaches 90-99 for near-identical strings with no code collision and the
    /// containment floor itself scores exactly 90, so any plain leg would re-open
    /// the wrong-accept class the JF-652 review closed ('ビートルズ' romanized to
    /// 'bitoruzu' containment-matching 'Bitoruzu Deluxe' at the bar with the suffix
    /// widening the name past the band). The score bars (the callers' thresholds)
    /// compose unchanged; this predicate adds only the kana-specific collision
    /// evidence. JF-773: the collision input resolves through
    /// <see cref="Util.KeywordMatcher.ScoringName"/> (the same romanized-reading
    /// replacement the song bar applies since JF-755), so a kana-tagged album the
    /// fuzzy arms' score-time reading matched can actually collide; on the raw kana
    /// name the leg was structurally dead (empty codes, kana-vs-romaji length band),
    /// which would have refused every kana-tagged album the reachability fix just
    /// made reachable. Latin candidates are unchanged (ScoringName is the identity
    /// for kana-free names), so the JF-661/JF-662 refusal pins hold as pinned.
    /// </summary>
    /// <param name="romanizedQuery">The romanized (post-KatakanaRomanizer) query string.</param>
    /// <param name="album">The candidate album.</param>
    /// <returns>True when the album name carries a length-banded code collision with the query.</returns>
    internal static bool PassesKanaOriginAlbumAcceptance(string romanizedQuery, BaseItem album)
        => PassesKanaOriginAlbumAcceptance(
            DoubleMetaphone.Encode(romanizedQuery),
            romanizedQuery.Length,
            album);

    /// <summary>
    /// Codes-carried form of <see cref="PassesKanaOriginAlbumAcceptance(string, BaseItem)"/>
    /// (the PassesKanaOriginSongAcceptance / playlist encode-once shape): the JF-776
    /// refuse-and-continue walk evaluates the bar once per refused winner, so both
    /// album arms encode the query's codes once and close over them instead of
    /// re-encoding the identical query string per iteration.
    /// </summary>
    /// <param name="queryCodes">The Double Metaphone codes of the romanized query.</param>
    /// <param name="romanizedQueryLength">The romanized query's length (the band input).</param>
    /// <param name="album">The candidate album.</param>
    /// <returns>True when the album name carries a length-banded code collision with the query.</returns>
    internal static bool PassesKanaOriginAlbumAcceptance(
        (string Primary, string? Alternate) queryCodes,
        int romanizedQueryLength,
        BaseItem album)
        => Util.SongIndexSearch.PassesLengthBandedTitleCollision(
            queryCodes,
            romanizedQueryLength,
            Util.KeywordMatcher.ScoringName(album.Name));

    /// <summary>
    /// JF-663: the kana-origin playlist bar, the playlist-surface sibling of
    /// <see cref="PassesKanaOriginAlbumAcceptance(string, BaseItem)"/> (the song wrapper and the album
    /// predicate are the existing per-surface names over the ONE shared
    /// <see cref="Util.SongIndexSearch.PassesLengthBandedTitleCollision"/> primitive;
    /// no private strip+band+encode copy). Playlist names are the same title-shaped
    /// candidates with the same suffix-widening risk, so the bar is collision-only
    /// for the same containment-floor-scores-90 reason the album bar documents.
    /// </summary>
    /// <param name="romanizedQuery">The romanized (post-KatakanaRomanizer) query string.</param>
    /// <param name="playlist">The candidate playlist.</param>
    /// <returns>True when the playlist name carries a length-banded code collision with the query.</returns>
    internal static bool PassesKanaOriginPlaylistAcceptance(string romanizedQuery, BaseItem playlist)
        => PassesKanaOriginPlaylistAcceptance(
            DoubleMetaphone.Encode(romanizedQuery),
            romanizedQuery.Length,
            playlist);

    /// <summary>
    /// Codes-carried form of <see cref="PassesKanaOriginPlaylistAcceptance(string, BaseItem)"/>
    /// for callers that encode the query once and reuse it across several candidate
    /// checks (the PassesKanaOriginSongAcceptance encode-once shape): the
    /// multi-match narrowing in <see cref="BuildPlaylistPlayResponseAsync"/> loops
    /// this predicate over the server-narrowed candidate list. JF-776: the
    /// collision input resolves through <see cref="Util.KeywordMatcher.ScoringName"/>
    /// and moves TOGETHER with the playlist surface's candidate legs (the
    /// site-level FuzzyMatch pre-check and the HandleFuzzyMiss selector below,
    /// the JF-755/JF-773 coupling the JF-773 commit message recorded as this
    /// surface's pending move): on the raw kana name the leg is structurally
    /// dead (empty Double Metaphone codes, the kana-vs-romaji length band), so a
    /// bar left raw would refuse every kana-tagged playlist the candidate legs
    /// just made reachable.
    /// </summary>
    /// <param name="queryCodes">The Double Metaphone codes of the romanized query.</param>
    /// <param name="romanizedQueryLength">The romanized query's length (the band input).</param>
    /// <param name="playlist">The candidate playlist.</param>
    /// <returns>True when the playlist name carries a length-banded code collision with the query.</returns>
    internal static bool PassesKanaOriginPlaylistAcceptance(
        (string Primary, string? Alternate) queryCodes,
        int romanizedQueryLength,
        BaseItem playlist)
        => Util.SongIndexSearch.PassesLengthBandedTitleCollision(
            queryCodes,
            romanizedQueryLength,
            Util.KeywordMatcher.ScoringName(playlist.Name));

    private readonly PluginConfiguration _config;
    private readonly ILogger _logger;
    private readonly PlaybackLaunchBuilder _launch;
    private readonly SearchService _search;
    private readonly CrossMediaFallback _crossMedia;
    private readonly int _requestTimeoutMs;
    private readonly FuzzyMissHandler _handleFuzzyMiss;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlbumPlayService"/> class.
    /// </summary>
    /// <param name="config">The plugin configuration (announce toggle, the music-flag fallback).</param>
    /// <param name="logger">The logger (BaseHandler passes its own instance so moved log statements keep their pre-extraction category).</param>
    /// <param name="launch">The playback-launch collaborator (stream URLs and the AudioPlayer.Play response chokepoint both play flows build through).</param>
    /// <param name="search">The search collaborator (SafeGetItemsResult, the playlist fuzzy fallback, the playlist FuzzyMatch pre-check).</param>
    /// <param name="crossMedia">The cross-media-fallback collaborator (the word guard and the JF-412 embedded-winner walk the album cascade gates on).</param>
    /// <param name="requestTimeoutMs">The Alexa request timeout budget in milliseconds (BaseHandler passes <see cref="RetryHelper.AlexaRequestTimeoutMs"/>, single-sourced on RetryHelper since JF-572: it is the same 6s the controller's request cancellation enforces). Passed at composition, the SearchService precedent, so this class holds no BaseHandler reference.</param>
    /// <param name="handleFuzzyMiss">The handler's own <c>HandleFuzzyMiss</c> for BaseItem candidates, wired as a DELEGATE at composition time (the PlaybackLaunchBuilder SendProgressiveResponse seam precedent). The decision block STAYS on BaseHandler (JF-408, the batch-6 stay); the delegate's target is the handler instance itself, so it captures nothing request-scoped; handlers are singleton-lifetime, so the capture pins nothing the handler does not already own.</param>
    public AlbumPlayService(
        PluginConfiguration config,
        ILogger logger,
        PlaybackLaunchBuilder launch,
        SearchService search,
        CrossMediaFallback crossMedia,
        int requestTimeoutMs,
        FuzzyMissHandler handleFuzzyMiss)
    {
        _config = config;
        _logger = logger;
        _launch = launch;
        _search = search;
        _crossMedia = crossMedia;
        _requestTimeoutMs = requestTimeoutMs;
        _handleFuzzyMiss = handleFuzzyMiss;
    }

    /// <summary>
    /// Builds a MusicAlbum query scoped to the user's libraries (with library
    /// filtering). Pass a search term for the exact indexed lookup, or null for the
    /// broad fuzzy-fallback scan. THE ONE album query shape (JF-345): PlayAlbum's own
    /// search and the song-to-album cascade build the same query so the cascade can
    /// never widen into a differently-shaped scan.
    /// </summary>
    /// <param name="libraryManager">Library manager for the library-scope filter.</param>
    /// <param name="jellyfinUser">The Jellyfin user for the query.</param>
    /// <param name="user">The plugin user whose library filter applies.</param>
    /// <param name="searchTerm">The exact-lookup search term, or null for the fuzzy scan.</param>
    /// <param name="artistIds">Optional artist scoping (AlbumArtistIds when <paramref name="albumArtistsOnly"/> is set).</param>
    /// <param name="albumArtistsOnly">True to match albums BY the artist (AlbumArtistIds) instead of also compilations containing them (ArtistIds).</param>
    /// <returns>The album query.</returns>
    public InternalItemsQuery BuildAlbumQuery(
        ILibraryManager libraryManager,
        JellyfinUser? jellyfinUser,
        Entities.User user,
        string? searchTerm,
        Guid[]? artistIds,
        bool albumArtistsOnly = false)
    {
        var q = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.MusicAlbum },
            DtoOptions = new DtoOptions(true)
        };
        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            q.SearchTerm = searchTerm;
        }

        if (artistIds is { Length: > 0 })
        {
            if (albumArtistsOnly)
            {
                // AlbumArtistIds matches albums BY the artist; ArtistIds would also match
                // compilations merely CONTAINING a track by them (live finding: "un disco
                // dei Koop" resolved to a compilation featuring Koop, not Koop's album).
                q.AlbumArtistIds = artistIds;
            }
            else
            {
                // JF-358: this post-construction ArtistIds assignment is outside the
                // initializer scan's reach; the query (here and in its initializer)
                // must never gain a MediaTypes term: MediaTypes does not constrain
                // an ArtistIds query.
                q.ArtistIds = artistIds;
            }
        }

        Util.LibraryFilter.ApplyLibraryFilter(q, user, libraryManager);
        return q;
    }

    /// <summary>
    /// JF-345: song-to-album cascade. In the 16 free-text locales PlayAlbum's album slot
    /// is an <c>AMAZON.MusicRecording</c>-style free-text type (only it-IT has the
    /// catalog-backed AlbumName type), so a bare "play abbey road" routes away from
    /// PlayAlbum, misses, and dead-ends in a song not-found (deterministic since the
    /// bare album carriers were trimmed: PR #15 for the five English locales, JF-459
    /// for the other 11; before those trims the 11 were a routing coin flip. Caveat:
    /// "away from PlayAlbum" lands on PlaySong in 13 of the 16; in the es locales the
    /// bare Reproduce/Pon forms are captured by PlayByGenreIntent's bare genre carriers
    /// instead, so this cascade never fires for those shapes; JF-463). This gate recovers
    /// that recall: on a confirmed song miss (the
    /// caller only reaches it after its own song search AND the artist cascade both
    /// missed) it runs a bounded album search and plays a strong match with a
    /// FoundAlbumInstead announcement.
    ///
    /// PRECEDENCE (deliberate): song first (caller contract), then the ARTIST cascade,
    /// then this album tier. The album tier only sees queries where no artist matched at
    /// all. Album-before-artist was considered and rejected: self-titled albums are
    /// ubiquitous ("play metallica" would flip from today's correct artist playback to
    /// the single album named Metallica), and the artist gate is itself strict
    /// (>= max(normal, 85), phonetic floor 91), so when it fires it is not a weaker
    /// signal than an exact album name. Consequence: when a sub-strict artist match
    /// lands in the JF-363 Confirm band the artist offer wins and the album is never
    /// consulted; the offer is announced and declinable, so that overlap is acceptable.
    ///
    /// Gating (stricter than the artist cascade, per the task contract): the shared
    /// 2-content-word tokenized guard (<see cref="CrossMediaFallback.CrossMediaArtistMaxWords"/>), then
    /// <c>Math.Max(normal, CrossMediaAlbumThreshold=90)</c> (containment-grade; song and
    /// album names overlap far more than artists and moods), then the JF-408
    /// interior-containment rejection. JF-661: a kana-origin query adds the album
    /// kana bar on top of the threshold (a real length-banded Double Metaphone
    /// collision, <see cref="PassesKanaOriginAlbumAcceptance(string, BaseItem)"/>); a plain-fuzzy
    /// accept is the honest miss, and the bar composes over BOTH candidate tiers
    /// (the JF-652 precedent: the chain result is judged at the acceptance point
    /// whatever tier produced it, so a tier-1 SearchTerm winner needs the same
    /// collision evidence). The album tiers stay non-phonetic in their SCORING
    /// (no album phonetic index exists and no candidate codes are pre-computed);
    /// the kana bar carries the per-query Double Metaphone collision evidence
    /// instead. Bounded queries only (the f5c701c lesson): the
    /// indexed SearchTerm tier, then at most ONE cheap-DTO album-catalog scan (the same
    /// bounded shape PlayAlbum's own fuzzy fallback ships), never an Audio-catalog scan.
    /// </summary>
    /// <param name="slotText">The raw slot text that missed (e.g. the song slot value).</param>
    /// <param name="jellyfinUser">The Jellyfin user for queries.</param>
    /// <param name="user">The plugin user (threshold override, library filter).</param>
    /// <param name="session">The Jellyfin session receiving the queue.</param>
    /// <param name="context">The Alexa context (device id for crash-recovery persistence).</param>
    /// <param name="locale">The locale for response strings.</param>
    /// <param name="libraryManager">Library manager for queries.</param>
    /// <param name="userDataManager">User data manager for the resume-track lookup.</param>
    /// <param name="queueManager">Optional per-device queue manager for crash recovery.</param>
    /// <param name="logLabel">Label for log messages.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="kanaOrigin">JF-661: the flag captured on the caller's RAW
    /// PRE-romanization slot value (the JF-659 canonical invariant is the caller's
    /// to compute, it holds the slot). Null (the default) self-computes from
    /// <paramref name="slotText"/> BEFORE this method's own romanization; pin a
    /// value from a caller whose input is already romanized (see the JF-660
    /// TryEntityFallbackAsync shape).</param>
    /// <returns>The album play response with the announcement, or null when no album clears the bar (caller falls through to its own not-found).</returns>
    public async Task<SkillResponse?> TryAlbumFallbackAsync(
        string slotText,
        JellyfinUser jellyfinUser,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        ILibraryManager libraryManager,
        IUserDataManager userDataManager,
        Playback.DeviceQueueManager? queueManager,
        string logLabel,
        global::Alexa.NET.Request.Type.Request? request,
        CancellationToken cancellationToken,
        bool? kanaOrigin = null)
    {
        // JF-464: same music-disabled gate as the artist fallback. This cascade's
        // whole payoff is playing an album of music, and its queries skip
        // FilterByContentAccess, so the global flag must gate it here (null is the
        // shared no-match contract; the caller falls through to its own not-found).
        // JF-467: reads the LIVE Plugin.Instance configuration (IsMusicEnabled).
        if (!IsMusicEnabled)
        {
            _logger.LogInformation(
                "{Label}: album fallback skipped, music is disabled via configuration, query='{Query}'",
                logLabel, slotText);
            return null;
        }

        // JF-643: mirror of the artist gate's entry romanization, before the guard
        // to match its ordering (the SearchTerm tier and the fuzzy tier below
        // compare against Latin album names).
        // JF-661: the kana-origin flag is read from the PRE-romanization value (the
        // JF-652/JF-660 shape): the only production caller (PlaySong's cascade)
        // romanizes its song slot at entry and hands this gate the Latin local, so
        // it pins the flag captured on its raw slot; null (the default)
        // self-computes for raw-text callers.
        bool kana = kanaOrigin ?? Util.ArtistSearch.IsKanaOriginQuery(null, slotText);
        slotText = Util.KatakanaRomanizer.Romanize(slotText);

        if (!_crossMedia.PassesCrossMediaWordGuard(slotText, locale, fallbackNoun: "album", logLabel, out _))
        {
            return null;
        }

        // The query is the raw-and-romanized trimmed slot text, deliberately NOT the
        // stop-word-stripped token join the artist gate uses: album titles are rarely
        // article-prefixed, and both the SearchTerm index and full-name fuzzy favor
        // raw text.
        string query = slotText.Trim();

        // Tier 1 (indexed): exact SearchTerm over MusicAlbum, the same query PlayAlbum's
        // primary search runs.
        IReadOnlyList<BaseItem> candidates = await RetryAsync(
            () => libraryManager.GetItemList(BuildAlbumQuery(libraryManager, jellyfinUser, user, query, artistIds: null)),
            logLabel + ":GetAlbumsFallbackExact",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // Tier 2 (bounded fuzzy): only on an exact miss, one cheap-DTO scan of the album
        // catalog (hundreds of rows, not the Audio catalog's thousands; JF-446 shape).
        if (candidates.Count == 0 && query.Length >= MinFuzzyAlbumQueryLength)
        {
            var fuzzyQuery = BuildAlbumQuery(libraryManager, jellyfinUser, user, searchTerm: null, artistIds: null);
            fuzzyQuery.DtoOptions = CheapDtoOptions();
            candidates = await RetryAsync(
                () => libraryManager.GetItemList(fuzzyQuery),
                logLabel + ":GetAlbumsFallbackFuzzy",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        // Single best with the JF-408/478 embedded-containment guard. JF-412: the guard
        // blocks only an embedded WINNER, never the whole tier; a substitution below the
        // 90 containment-grade bar stays refused by design (the incident's 61 for "Waltz
        // for Koop" does not substitute a song query; the DIRECT album path plays it).
        // JF-773: the selector resolves through the score-time romaji reading
        // (KeywordMatcher.ScoringName) so a kana-tagged album competes on the reading
        // the always-romanized query is in (the JF-755 matched-reading pair; the
        // embedded-containment guard below judges the same pair).
        // JF-661: the kana-origin album bar composes over BOTH candidate tiers (the
        // JF-652 precedent: the chain result is judged at the acceptance point
        // whatever tier produced it). JF-776 (B1): the bar rides the walk as the
        // acceptance predicate instead of a post-walk refuse-and-stop, so a refused
        // suffixed sibling no longer shadows an exact album behind it (the walk's
        // >= 90 early exit is order-dependent, the JF-427 note); a refused library
        // with no alternate above threshold still lands the honest miss below (the
        // JF-661 bait pins).
        int threshold = FuzzyMatcher.GetEffectiveThreshold(user, CrossMediaAlbumThreshold);
        // The bar's query codes encode ONCE and only when the bar is armed (the
        // encode-once idiom the song/playlist codes-carried bars document);
        // disarmed (Latin) requests pay no encode at all.
        Func<BaseItem, bool>? albumBar = null;
        if (kana)
        {
            var queryCodes = DoubleMetaphone.Encode(query);
            albumBar = a => PassesKanaOriginAlbumAcceptance(queryCodes, query.Length, a);
        }

        var eligible = _crossMedia.FindBestNonEmbeddedMatch(
            query, candidates, a => Util.KeywordMatcher.ScoringName(a.Name), threshold, albumBar);
        if (eligible is not { } match)
        {
            _logger.LogDebug(
                "{Label}: no album above threshold={Threshold} (or all embedded) for query='{Query}', not substituting",
                logLabel, threshold, query);
            return null;
        }

        _logger.LogInformation(
            "{Label}: album fallback found '{AlbumName}' score={Score} for query='{Query}' (threshold={Threshold})",
            logLabel, match.Item.Name, match.Score, query, threshold);

        return await BuildAlbumPlayResponseAsync(
            match.Item,
            jellyfinUser,
            user,
            session,
            context,
            locale,
            libraryManager,
            userDataManager,
            queueManager,
            logLabel,
            // JF-345: the substitution announcement is opt-out; the album still plays
            // when the flag is off, it just starts silently.
            announcement: _config.AnnounceCrossMediaSubstitution
                ? ResponseStrings.Get("FoundAlbumInstead", locale, match.Item.Name)
                : null,
            request: request,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// JF-345: the ONE album play flow (was inline in PlayAlbumIntentHandler; extracted
    /// so the song-to-album cascade plays albums with the SAME queue semantics as a
    /// direct album request). Fetches the first track page by ParentId with the JF-338
    /// AlbumIds retry for malformed/split albums, applies the resume-track index (the
    /// full overload since JF-1008: the per-device ItemPositions tier the real
    /// AudioPlayer event handlers feed, with the UserData fallback, and the flat
    /// route launches the resume track at its stopped offset), persists the session
    /// queue and the crash-recovery queue, stores the progressive continuation for
    /// the remaining tracks, and lets the optional announcement override the speech.
    /// JF-981 (the designed skip treatment this composition needed instead of a
    /// drop-in filter): pages, re-page windows, and continuation batches are
    /// consumed as playable views while every offset stays raw; the INDEX
    /// CONTRACT lives at the head filter below.
    /// </summary>
    /// <param name="album">The album to play.</param>
    /// <param name="jellyfinUser">The Jellyfin user for queries and resume data.</param>
    /// <param name="user">The plugin user (stream URL token).</param>
    /// <param name="session">The Jellyfin session receiving the queue.</param>
    /// <param name="context">The Alexa context (device id for crash-recovery persistence).</param>
    /// <param name="locale">The locale for response strings.</param>
    /// <param name="libraryManager">Library manager for track queries.</param>
    /// <param name="userDataManager">User data manager for the resume-track lookup.</param>
    /// <param name="queueManager">Optional per-device queue manager for crash recovery.</param>
    /// <param name="logLabel">Label for log messages.</param>
    /// <param name="announcement">Optional spoken announcement replacing the default speech.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An AudioPlayer response for the album's first (resume-aware) track, or a localized tell when the album has no playable tracks.</returns>
    public async Task<SkillResponse> BuildAlbumPlayResponseAsync(
        BaseItem album,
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
        Request? request = null,
        CancellationToken cancellationToken = default)
    {
        // Get the first page of album tracks for fast time-to-audio.
        // Remaining tracks will be fetched on demand by PlaybackNearlyFinished.
        _logger.LogDebug("{Label}: querying tracks for album='{AlbumName}' (id={AlbumId})", logLabel, album.Name, album.Id);
        // JF-763: head/tail library-scope parity (the JF-666 tail rule): the head's
        // track pages run under the same per-user library scope as the tail's
        // continuation batches (FetchAlbumTracks) and this service's own album
        // search/playlist queries. Without it a restricted user's page 1 can
        // enumerate tag-linked tracks from EXCLUDED libraries (the JF-338 AlbumIds
        // retry's membership arm) that the filtered tail then never serves: an
        // excluded-library track plays and the tail's continuation switches row
        // sets mid-album. Row-neutral otherwise: the filter no-ops for unrestricted
        // users and passes every folder child of an album the filtered search just
        // found (the tail's production shape since JF-666).
        var tracksQuery = QueueContinuationFetcher.BuildScopedAlbumTracksQuery(
            jellyfinUser, user, libraryManager, _logger, album.Id, 0,
            ProgressiveQueueConstants.GetInitialFetchSize(), byAlbumIds: false);
        // Which arm served the page (folder ParentId vs the JF-338 AlbumIds retry
        // below): the JF-796 deep-resume fetch must reuse the arm that WORKED, or a
        // malformed-folder album's unpaged folder query would come back empty and
        // silently skip the deep scan.
        bool pageUsedAlbumIds = false;
        // JF-753: this page and the AlbumIds retry below drive the continuation
        // store gate, so the fallback total must be the sentinel
        // (unknownTotalOnFallback): a page-size total would read as "complete"
        // there and the album would truncate at this page on NRE-class servers
        // (the JF-673 audiobook head shape).
        QueryResult<BaseItem> albumResult = await RetryAsync(
            () => _search.SafeGetItemsResult(libraryManager, tracksQuery, unknownTotalOnFallback: true),
            logLabel + ":GetAlbumTracks",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("{Label}: Jellyfin returned {TrackCount} tracks (total={TotalCount})", logLabel, albumResult.Items.Count, _logger.IsEnabled(LogLevel.Debug) ? QueueContinuationFetcher.RenderTotal(albumResult.TotalRecordCount) : null);
        if (QueueContinuationFetcher.PageHasNoItems(albumResult))
        {
            // Tolerant fallback: for split / multi-disc / malformed-folder albums, the
            // folder-based ParentId query can return 0 even when the tracks exist (the
            // track's Album metadata still links them). Query by album membership, which
            // ignores folder structure. Verified on the malformed "Jazz Cafe" album:
            // ParentId+Recursive returns 0, AlbumIds returns all tracks. JF-338.
            _logger.LogDebug("{Label}: folder-based track query returned 0, retrying by AlbumIds for '{Name}'", logLabel, album.Name);
            pageUsedAlbumIds = true;
            var albumIdsQuery = QueueContinuationFetcher.BuildScopedAlbumTracksQuery(
                jellyfinUser, user, libraryManager, _logger, album.Id, 0,
                ProgressiveQueueConstants.GetInitialFetchSize(), byAlbumIds: true);
            albumResult = await RetryAsync(
                () => _search.SafeGetItemsResult(libraryManager, albumIdsQuery, unknownTotalOnFallback: true),
                logLabel + ":GetAlbumTracksByAlbumIds",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            _logger.LogDebug("{Label}: AlbumIds fallback returned {TrackCount} tracks (total={TotalCount})", logLabel, albumResult.Items.Count, _logger.IsEnabled(LogLevel.Debug) ? QueueContinuationFetcher.RenderTotal(albumResult.TotalRecordCount) : null);
        }

        if (QueueContinuationFetcher.PageHasNoItems(albumResult))
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoSongsInAlbum", locale, album.Name));
        }

        // JF-981 (the coupled-seam design): the head's PLAYABLE view. INDEX
        // CONTRACT for everything below: every COUNT/OFFSET/TOTAL that reaches the
        // continuation store stays in RAW database space (the triple counts RAW
        // rows consumed), while every LIST that reaches a queue, a launch, a
        // resume decision, or a runtime-prefix walk is a FILTERED copy. Blocked
        // rows keep their database slot, so no offset ever shifts and no
        // continuation page can re-serve or skip a row: the raw row count the
        // store seeds with still addresses the database row right after the last
        // consumed page, and the tail (FetchAlbumTracks) applies the same filter
        // to its batches. An ALL-BLOCKED FIRST page is not the whole album's
        // verdict: the head advances (the tail loop's own shape, code-review
        // JF-981) until a page carries a playable row or the raw source ends,
        // keeping rawConsumedRows the running database offset; only a source with
        // no playable row anywhere answers the exhaustion wording the YesIntent
        // album arm established.
        List<BaseItem> albumItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(
            albumResult.Items, _logger, logLabel);
        int rawConsumedRows = albumResult.Items.Count;
        while (albumItems.Count == 0
            && albumResult.Items.Count > 0
            && QueueContinuationFetcher.MoreRawRowsRemain(rawConsumedRows, albumResult.Items.Count, albumResult.TotalRecordCount))
        {
            _logger.LogDebug(
                "{Label}: page at offset {Offset} held only unplayable tracks (JF-981); advancing to the next page",
                logLabel, rawConsumedRows);
            QueryResult<BaseItem> nextPage = await RetryAsync(
                () => _search.SafeGetItemsResult(libraryManager,
                    QueueContinuationFetcher.BuildScopedAlbumTracksQuery(
                        jellyfinUser, user, libraryManager, _logger, album.Id, rawConsumedRows,
                        ProgressiveQueueConstants.GetInitialFetchSize(), byAlbumIds: pageUsedAlbumIds),
                    unknownTotalOnFallback: true),
                logLabel + ":GetAlbumTracksNextPlayablePage",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            rawConsumedRows += nextPage.Items.Count;
            albumResult = nextPage;
            albumItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(nextPage.Items, _logger, logLabel);
        }

        if (albumItems.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoSongsInAlbum", locale, album.Name));
        }

        // Check for existing queue position from server-side progress.
        // JF-1008 (the device-found inertness, corr 2cec4a50): the flat AudioPlayer
        // path now feeds its position source into the ONE resume decision. The
        // source already exists and is event-fed: the real PlaybackStopped handler
        // writes the device-reported, item-absolute offset into the durable
        // per-device ItemPositions store (JF-522/JF-424.1/JF-581), which survives
        // restarts and the fresh next-day session. This head previously passed no
        // queue manager, so that tier never ran here and the flat path's only read
        // was Jellyfin UserData, whose live reliability the JF-581 incident disproved
        // (and whose Played flag dead-ends previously completed albums). The read is
        // the FULL overload (stored tier first, UserData fallback), the audiobook
        // head's exact shape (AudiobookPlayResolver, JF-791): queueManager null keeps
        // the tier inert for callers that have none. PRECEDENCE (code-review round
        // 1, the deliberate decision): the per-track interleave keeps the shared
        // FindResumeTrackIndex contract, first-hit-in-scan-order across BOTH stores.
        // A stale stored stop on an early track can therefore outrank fresher
        // cross-client UserData progress on a later one; that is accepted for the
        // same reason the book head accepts it (the household is single-user; the
        // per-device store's own stops are the freshest signal for THAT device, and
        // the natural-finish clear in PlaybackFinished keeps completed listens from
        // leaving stale entries behind). Do not add a freshness arbitration here
        // without redesigning the book head's read too.
        // JF-797 item 1: the ticks are
        // READ here (resumePosition: true) even though the seek route discards them
        // (the concat timeline resolves its own position; unchanged): the
        // deep-resume gate below keys on the page scan's ticks, which are the only
        // signal that the page already found the FIRST in-progress track of the
        // whole album (the scan returns on the first hit and the page is a list
        // prefix). resumePosition never affects WHICH track the scan picks, only
        // the returned ticks.
        // AlbumResumeEnabled off (JF-923.1, the fork #43 port): "play album X" always
        // means the whole album from track 1. The page resume scan is skipped entirely
        // on the off path (its answer would be discarded, and it pays one UserData read
        // per track), and the tracker override and the deep-resume gate below are both
        // held closed by the same flag.
        bool albumResumeEnabled = GetAlbumResumeEnabled(user);
        string resumeDeviceId = context.GetDeviceId();
        // The seek route (the JF-625 video-audio concat) resolves its position
        // through the tracker arm and the collectionStartTicks below; the per-track
        // launch offset is a FLAT-route-only mechanism.
        bool seekRoute = albumResumeEnabled
            && _launch.GetVideoAppForAudio(user)
            && Interface.VideoAppCapabilities.DeviceSupportsVideoApp(context);
        int startIndex;
        long albumPageResumeTicks;
        if (albumResumeEnabled)
        {
            (startIndex, albumPageResumeTicks) = ResumeMath.FindResumeTrackIndex(
                albumItems, jellyfinUser, userDataManager, queueManager, resumeDeviceId,
                resumePosition: true, _logger);
        }
        else
        {
            _logger.LogInformation(
                "{Label}: album resume disabled; starting '{AlbumName}' at track 1",
                logLabel, album.Name);
            startIndex = 0;
            albumPageResumeTicks = 0;
        }

        // The continuation bookkeeping, computed here so the deep-resume block below
        // can rebase it: how many tracks the page has consumed (the database offset
        // is independent of the resume slice) and whether more remain. JF-753: the
        // gate is regime-aware (the ONE decision shared with the audiobook head).
        // JF-981: deliberately RAW per the INDEX CONTRACT above, and the
        // maybe-more bar is the OFFSET-aware form (rawConsumedRows counts every
        // consumed page, where the single-page form's fetchedCount was implicitly
        // its offset).
        int continuationStartIndex = rawConsumedRows;
        int continuationTotalCount = albumResult.TotalRecordCount;
        bool continuationHasMore = QueueContinuationFetcher.MoreRawRowsRemain(
            rawConsumedRows, albumResult.Items.Count, albumResult.TotalRecordCount);

        // JF-625 (criterion 3): in seek mode the album's whole-album stream records
        // progress in the AudiobookPositionTracker under the album GUID (segment
        // fetches; VideoApp emits no playback events, so UserData never moves on
        // that route). When the tracker has a position, IT is the resume truth for
        // the video route and overrides the audio-route UserData answer: map the
        // absolute album position onto the track timeline by walking the runtime
        // prefix. The in-track partial rides collectionStartTicks below (exact on a
        // warm cache; the cold-serve guard drops it to the track start).
        long trackedInTrackTicks = 0;
        // JF-796/JF-804: the absolute runtime prefix of the tracks BEFORE the
        // installed page window; nonzero only after a deep re-slice. The full
        // story lives at the albumStartTicks sum below.
        long deepResumePrefixTicks = 0;
        bool trackerOverrideEngaged = false;

        // The ONE unpaged album fetch (JF-803, the book head's FetchUnpagedBookAsync
        // shape): both deep-resume legs (the tracker-keyed twin inside the JF-625
        // arm below and the UserData leg further down) run the same scoped unpaged
        // query on the page's working arm with the same sentinel semantics; only
        // the triage label differs, so a future scoping change cannot be applied to
        // one leg and missed on the other.
        async Task<QueryResult<BaseItem>> FetchUnpagedAlbumAsync(string label)
            => await RetryAsync(
                () => _search.SafeGetItemsResult(libraryManager,
                    QueueContinuationFetcher.BuildScopedAlbumTracksQueryUnpaged(
                        jellyfinUser, user, libraryManager, _logger, album.Id, pageUsedAlbumIds),
                    // Same sentinel semantics as the paged fetches above: only
                    // Items is consumed here today, but the flag keeps the
                    // fallback honest for any future total read (JF-753).
                    unknownTotalOnFallback: true),
                label,
                cancellationToken: cancellationToken).ConfigureAwait(false);

        // The ONE apply of a deep-resume re-page onto this head's locals (JF-803,
        // the book head's ApplyRePage shape): both legs install the shared
        // re-page's page window, the page-relative start, the rebased continuation
        // triple, and the ABSOLUTE concat prefix (the summed runtime of the deep
        // rows before the window, this head's own axis the chapter-relative book
        // offset does not need; summed over the SCOPED row set the deep fetch
        // returned, self-checking against the source rows rather than resting on
        // the walk's internal arithmetic). Each leg then adds its own extra (the
        // tracker leg's in-track partials) and speaks its own log line.
        void ApplyAlbumRePage(QueueContinuationFetcher.DeepResumeRePage rePage)
        {
            // JF-981: the re-sliced window installs as the PLAYABLE view (the raw
            // window may contain blocked rows after the playable row it starts
            // at); the derived triple and the deep index stay RAW (the record
            // computed them over the raw full list, and the prefix sums are
            // unchanged for the zero-duration rows real blocked data carries).
            // The deep index the rescan delegates below pick is always a playable
            // row, so the filtered window is never empty and
            // albumItems[startIndex] stays safe.
            albumItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(rePage.Page, _logger, logLabel);
            startIndex = 0;
            deepResumePrefixTicks = rePage.FullList.Take(rePage.DeepIndex).Sum(i => i.RunTimeTicks ?? 0);
            continuationStartIndex = rePage.ContinuationStartIndex;
            continuationTotalCount = rePage.ContinuationTotalCount;
            continuationHasMore = rePage.ContinuationHasMore;
        }
        if (seekRoute
            && Plugin.Instance?.AudiobookPositionTracker?.GetPositionTicks(album.Id.ToString()) is long tracked and > 0)
        {
            trackerOverrideEngaged = true;
            var (trackedIndex, pageInTrackTicks) = WalkTrackerOntoTrack(albumItems, tracked);
            if (trackedIndex < albumItems.Count)
            {
                startIndex = trackedIndex;
                trackedInTrackTicks = pageInTrackTicks;
                _logger.LogInformation(
                    "{Label}: seek-mode album resume from tracker: track {Index} ({Name}), album position {Position}s (in-track {Partial}s)",
                    logLabel, startIndex, albumItems[startIndex].Name, tracked / TimeSpan.TicksPerSecond, trackedInTrackTicks / TimeSpan.TicksPerSecond);
            }
            else if (continuationHasMore)
            {
                // JF-804: the walk fell off the page end, so the tracked position
                // is BEYOND the page's runtime (hours into a long album; the page
                // carries GetInitialFetchSize tracks of it). Skipping the
                // startIndex assignment here (the pre-fix shape) minted the launch
                // with start=0 and silently lost the position. Resolve it against
                // the UNPAGED album instead: the JF-796/JF-797 deep-fetch shape,
                // TRACKER-keyed (the outer gate already proved the tracker warm, so
                // no user-data probe discriminates this fetch), reusing the page's
                // working ParentId/AlbumIds arm so the deep rows concatenate with
                // the page's. A position beyond even the full list (or an empty
                // deep answer) stays cold: the page's own resume answer stands.
                // JF-803: the fetch + walk + re-slice + rebase rides the ONE shared
                // deep-resume re-page (QueueContinuationFetcher.TryDeepResumeRePageAsync);
                // this site's WalkTrackerOntoTrack rescan and its deepIndex < count
                // accept ride the rescan delegate, with the fall-off miss log beside
                // the walk that produces it.
                QueueContinuationFetcher.DeepResumeRePage? trackerRePage = await QueueContinuationFetcher.TryDeepResumeRePageAsync(
                    () => FetchUnpagedAlbumAsync(logLabel + ":GetAlbumTracksTrackerDeepResume"),
                    fullAlbum =>
                    {
                        // JF-981: the deep rescan walks the PLAYABLE subsequence (a
                        // blocked row must never become the re-page row) but answers
                        // in RAW index space: RePageAt slices the raw list and
                        // derives the continuation triple as database offsets.
                        var (playableRows, rawIndexOf) = PlayableRowsWithRawIndexes(fullAlbum);
                        var (deepIndex, deepInTrackTicks) = WalkTrackerOntoTrack(playableRows, tracked);
                        if (deepIndex >= playableRows.Count)
                        {
                            _logger.LogInformation(
                                "{Label}: tracker position {Position}s did not map onto the unpaged album ({DeepCount} rows: empty fetch or position beyond the album's full runtime); keeping the page resume answer (track index {StartIndex})",
                                logLabel, tracked / TimeSpan.TicksPerSecond, fullAlbum.Count, startIndex);
                            return null;
                        }

                        return (rawIndexOf[deepIndex], deepInTrackTicks);
                    }).ConfigureAwait(false);

                if (trackerRePage is { } mapped)
                {
                    // Re-slice the page at the tracker's track (the JF-796 re-page
                    // shape): the launch, the queue, and the continuation all start
                    // at it, and the absolute prefix leads the concat offset below.
                    ApplyAlbumRePage(mapped);
                    trackedInTrackTicks = mapped.DeepTicks;

                    _logger.LogInformation(
                        "{Label}: seek-mode tracker resume found track {DeepIndex} ('{TrackName}') beyond the initial page; re-paging the album at it (album position {Position}s, in-track {Partial}s)",
                        logLabel, mapped.DeepIndex, mapped.Page[0].Name, tracked / TimeSpan.TicksPerSecond, mapped.DeepTicks / TimeSpan.TicksPerSecond);
                }
            }
        }

        // JF-796: the audio route's page-1-bounded resume (the JF-793 Finding 4
        // audiobook twin). FindResumeTrackIndex above scanned only the initial page,
        // so UserData progress on a track BEYOND the page (track 22 of 26) was
        // invisible and the fresh ask relaunched from track 1. The bounded
        // resolution mirrors the audiobook head's: when the page yields no position
        // and the album extends beyond it, fetch the album once unpaged (the same
        // scoped unpaged query shape the YesIntent album confirm uses, reusing the
        // page's working ParentId/AlbumIds arm) and re-run the ONE resume decision
        // on the full track list; a position found beyond the page re-slices the
        // page at that track, so the launch, the queue, and the continuation all
        // start there. JF-803: the fetch + rescan + re-slice + rebase rides the ONE
        // shared deep-resume re-page (QueueContinuationFetcher.TryDeepResumeRePageAsync,
        // three callers: this leg, the tracker-keyed twin above, and the book head).
        // THE TRACKER VETO is this site's own caller-side axis (the reason this
        // gate is NOT folded away with the shared helper): a warm tracker on the
        // seek route is the resume truth (JF-625 criterion 3, above), so this
        // deep fetch is skipped entirely whenever the tracker engaged,
        // mapped or not, and UserData can never overtake it (the tracker arm's own
        // JF-804 deep fetch above resolves the tracker's position instead); the
        // remaining divergences ride the delegates (the AlbumIds arm) and the
        // apply (the absolute concat prefix below, which the chapter-relative
        // book offset does not need).
        // JF-797 item 1 (the masking shape): the gate no longer requires
        // startIndex == 0. A PLAYED PREFIX on page 1 makes FindResumeTrackIndex
        // answer (after-last-played > 0, ticks 0), which the old gate read as
        // "resolved": the deep scan stayed cold even when a deeper in-progress
        // track existed beyond the page, and resume landed at the shallow prefix
        // position. ticks == 0 is the honest "the page's evidence is incomplete"
        // signal in every page answer; a ticks > 0 answer IS the first in-progress
        // track of the whole album, so no deep fetch can improve it.
        // JF-797 item 2 (the fresh-ask discriminator): the unpaged fetch is gated
        // by QueueContinuationFetcher.MayHaveResumeRelevantUserDataAsync (two
        // bounded IsPlayed/IsResumable probe queries over the page's own scoped
        // shape and working arm; a miss proves no row carries resume-relevant
        // user data, so a first-ever ask of a multi-page album pays the probes,
        // not the full-album fetch the JF-796 addendum's row-volume trade named).
        // JF-1008 (code-review round 1, the album valve): the probes alone would
        // keep the deep fetch cold for exactly the motivating write-loss shape
        // (the position lives ONLY in ItemPositions, UserData empty; the book
        // head layers its aggregate stored-position valve beside the probes for
        // the same reason, AudiobookPlayResolver's queueHoldsBookCandidateEntry).
        // The album twin is HasAnyStoredPosition: the device's store holds
        // anything at all, and the deep fetch runs. Cost trade (accepted, the
        // book head's own): a device with any stored song position may pay one
        // unpaged album fetch whose answer is "nothing here"; correctness of the
        // JF-581 write-loss resume beats that row-volume trade.
        bool albumResumeProbeHit = false;
        // One gate, two consumers (the probe and the deep fetch it releases):
        // the twin book head hoists the same shape (deepResumeEligible).
        bool albumDeepResumeGateOpen = albumResumeEnabled && !trackerOverrideEngaged && albumPageResumeTicks == 0 && continuationHasMore;
        if (albumDeepResumeGateOpen)
        {
            albumResumeProbeHit = await QueueContinuationFetcher.MayHaveResumeRelevantUserDataAsync(
                (probeStartIndex, probeLimit) => QueueContinuationFetcher.BuildScopedAlbumTracksQuery(
                    jellyfinUser, user, libraryManager, _logger, album.Id, probeStartIndex, probeLimit, byAlbumIds: pageUsedAlbumIds),
                probeQuery => RetryAsync(
                    () => _search.SafeGetItemsResult(libraryManager, probeQuery),
                    logLabel + ":GetAlbumTracksResumeProbe",
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            // The JF-1008 valve: a stored position alone releases the deep fetch
            // (the write-loss shape the probes cannot see).
            if (!albumResumeProbeHit && queueManager?.HasAnyStoredPosition(resumeDeviceId) == true)
            {
                albumResumeProbeHit = true;
            }

            // The gate's branching decision, logged for triage (the Debug Logging
            // Policy): which side the probes (or the valve) answered.
            _logger.LogDebug(
                "{Label}: deep-resume gate for '{AlbumName}': page answer carries no position and more pages remain; released by user-data probes or stored positions={ProbeHit}",
                logLabel, album.Name, albumResumeProbeHit);
        }

        if (albumDeepResumeGateOpen && albumResumeProbeHit)
        {
            QueueContinuationFetcher.DeepResumeRePage? albumRePage = await QueueContinuationFetcher.TryDeepResumeRePageAsync(
                () => FetchUnpagedAlbumAsync(logLabel + ":GetAlbumTracksDeepResume"),
                fullAlbum =>
                {
                    // JF-1008: the rescan is the FULL overload with the stored tier
                    // and resumePosition true, the audiobook head's exact twin
                    // (AudiobookPlayResolver's deep delegate): a position that
                    // lives only in ItemPositions must resolve beyond the page
                    // WITH its in-track offset, not merely at the track start.
                    // JF-981: the rescan sees the PLAYABLE subsequence (a blocked
                    // row can carry UserData and must never become the re-page
                    // row) and answers in RAW index space, like the tracker twin.
                    var (playableRows, rawIndexOf) = PlayableRowsWithRawIndexes(fullAlbum);
                    (int deepIndex, long deepTicks) = ResumeMath.FindResumeTrackIndex(
                        playableRows, jellyfinUser, userDataManager, queueManager, resumeDeviceId,
                        resumePosition: true, _logger);
                    return deepIndex > 0 ? (rawIndexOf[deepIndex], deepTicks) : null;
                }).ConfigureAwait(false);

            if (albumRePage is { } deep)
            {
                // The re-sliced page starts exactly at the position-holding track,
                // so the page-relative answer is index 0 by construction in every
                // return shape of FindResumeTrackIndex (in-progress hit or
                // after-last-played): no re-scan of the slice. The re-page's ticks
                // rebase the flat-route launch offset below (the deep-resume gate
                // above already consumed the page answer's zero, so the overwrite
                // here cannot confuse it); a cold tracker on the seek route still
                // gets the RIGHT absolute concat position through the prefix (its
                // own first-cut rule: the concat starts the resume track at its
                // beginning).
                ApplyAlbumRePage(deep);
                albumPageResumeTicks = deep.DeepTicks;

                _logger.LogInformation(
                    "{Label}: deep resume found track {DeepIndex} ('{TrackName}') beyond the initial page; re-paging the album at it",
                    logLabel, deep.DeepIndex, deep.FullList[deep.DeepIndex].Name);
            }
        }

        // JF-1008: the flat route launches the resume track AT its stopped offset,
        // as the AudioItemStream.OffsetInMilliseconds field of the per-track static
        // stream (the audiobook head's offsetMs shape), so the re-ask lands at the
        // stopped position and not merely at the stopped track's beginning. The
        // seek route never consumes it: its concat timeline resolves position
        // through the tracker arm and the collectionStartTicks sum below (the
        // launch builder also keeps an offset>0 launch on AudioPlayer, since
        // VideoApp has no offset support, so the two rules agree).
        // Code-review round 1 (the JF-565 clamp): a stored position at or past the
        // resume track's runtime (a stop in the track's final moments, or a file
        // re-tagged shorter after the stop) restarts the track instead of handing
        // the device an offset at/past EOF; an unknown runtime keeps the raw value.
        long flatResumeTicks = Math.Max(albumPageResumeTicks, 0);
        long resumeTrackRuntimeTicks = albumItems[startIndex].RunTimeTicks ?? 0;
        if (resumeTrackRuntimeTicks > 0 && flatResumeTicks >= resumeTrackRuntimeTicks)
        {
            flatResumeTicks = 0;
        }

        int resumeOffsetMs = seekRoute ? 0 : ResumeMath.TicksToMs(flatResumeTicks);

        if (startIndex > 0)
        {
            _logger.LogInformation(
                "{Label}: resuming queue from track {Index} ({Name})",
                logLabel, startIndex, albumItems[startIndex].Name);
        }

        if (resumeOffsetMs > 0)
        {
            _logger.LogInformation(
                "{Label}: flat-route album resume launches '{Track}' at the stopped offset {OffsetMs}ms (JF-1008)",
                logLabel, albumItems[startIndex].Name, resumeOffsetMs);
        }

        List<QueueItem> queueItems = new List<QueueItem>();
        for (int i = startIndex; i < albumItems.Count; i++)
        {
            queueItems.Add(new QueueItem { Id = albumItems[i].Id });
        }

        // JF-699 item 5: launch build BEFORE any queue/session/continuation write
        // (the ordering policy lives on EnsureStreamTokenDeliverable; in seek mode
        // this launch delegates to the token-gated album-concat URL, so a refusal
        // throws here and the writes below must not land).
        string item_id = albumItems[startIndex].Id.ToString();

        _logger.LogDebug(
            "{Label}: returning AudioPlayer, itemId={ItemId}, album='{AlbumName}', startIndex={StartIndex}, queueSize={QueueSize}",
            logLabel, item_id, album.Name, startIndex, queueItems.Count);
        // JF-625 queue-as-concat: in seek mode the album launches as ONE video-audio
        // concat stream keyed by the album GUID; the seek bar spans the whole album.
        // Album-level resume offset = the summed runtime of the tracks BEFORE the
        // resume track (the sliced-playlist ?start= mechanism; the in-track partial
        // position rides the seek route only through the tracker arm's
        // trackedInTrackTicks: a cold tracker on the seek route still resumes the
        // track at its beginning, unchanged; the flat route's own in-track launch
        // offset is resumeOffsetMs above).
        // JF-767 Finding B: this prefix sums over the SCOPED row set (JF-666/JF-763
        // head scope), and the launch below mints the concat URL whose token carries
        // this user's library scope, so the endpoint encodes the SAME scoped timeline
        // this offset counts on (the former unscoped-superset residual, closed).
        // JF-796/JF-804: a deep re-slice (the UserData deep resume or the tracker
        // walk's deep fetch) shifted the page window, so the absolute prefix of
        // the tracks BEFORE the window must lead the sum (the seek-mode concat
        // timeline is album-absolute; zero on every non-deep shape). Like the prefix
        // beside it, this sums over the SCOPED row set the deep fetch returned.
        long albumStartTicks = deepResumePrefixTicks + albumItems.Take(startIndex).Sum(i => i.RunTimeTicks ?? 0);
        // The seek-mode tracker path's in-track partial (tracked - prefix at the resume
        // track): added so a warm-cache slice lands mid-track where listening stopped.
        albumStartTicks += trackedInTrackTicks;

        SkillResponse albumResponse = _launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, _launch.GetStreamUrl(item_id, user), item_id, albumItems[startIndex], user, context, offsetInMilliseconds: resumeOffsetMs, announceLocale: locale, collectionParentId: album.Id, collectionStartTicks: albumStartTicks, libraryManager: libraryManager);

        session.NowPlayingQueue = queueItems;
        session.FullNowPlayingItem = albumItems[startIndex];

        // Persist queue to device storage for crash recovery
        queueManager?.SetQueue(
            context.System.Device.DeviceID,
            albumItems.Skip(startIndex).Select(i => i.Id.ToString()).ToList(),
            0);

        // Store continuation info so PlaybackNearlyFinished can fetch the rest.
        // StartIndex counts the tracks the queue has consumed (page start + page
        // count; the database offset is independent of the resume slice, and the
        // JF-796 deep resume rebases it to the position-holding track's page).
        // JF-753: the gate is regime-aware (the ONE decision shared with the
        // audiobook head, see QueueContinuationFetcher.InitialPageHasMore).
        if (continuationHasMore)
        {
            QueueContinuationStore.Set(
                session.UserId,
                context.System.Device.DeviceID,
                new QueueContinuation
                {
                    SourceType = "Album",
                    ParentId = album.Id,
                    StartIndex = continuationStartIndex,
                    TotalCount = continuationTotalCount,
                    UserId = jellyfinUser.Id,
                    // JF-674: identity = the queue page just installed (see MintedQueueItemIds).
                    MintedQueueItemIds = QueueContinuation.QueueIdsOf(queueItems)
                });
        }

        // The caller may pass an announcement (fuzzy name correction in PlayAlbum,
        // cross-media substitution in the JF-345 cascade) so the user knows what is
        // playing instead of what was asked (JF-339; JF-699 item 4: the string
        // overload of the gated attach absorbed the ApplyAnnouncement adapter).
        PlaybackLaunchBuilder.AttachAnnounceIfLaunched(albumResponse, announcement);

        // JF-625 (live 2026-09-24 + review): whatever speech the final response now
        // carries (the album announce, or the announcement override above, which is the
        // load-bearing correction) swaps onto the progressive-response vehicle WHEN the
        // response actually took the VideoApp route (observed on the directive, not
        // re-derived from the builder's gates): the fast-start VideoApp player steals
        // the audio channel before a FINAL-response speech finishes, while a progressive
        // speech completes BEFORE the launch response reaches the device. On success the
        // vehicle returns null (final response speechless); on failure (screenless
        // degrade path, send error) it returns the speech to ride the final response.
        if (request != null
            && albumResponse.Response.OutputSpeech is not null
            && PlaybackLaunchBuilder.HasVideoAppLaunchDirective(albumResponse))
        {
            // The vehicle speech: the caller's announcement when one was applied (the
            // load-bearing correction), else the ALBUM name - what an album play
            // announces, not the resume track the builder's attach named.
            IOutputSpeech? carried = announcement != null
                ? albumResponse.Response.OutputSpeech
                : SpeechBuilder.BuildNowPlayingSpeech(album.Name, locale, announceOn: true);
            albumResponse.Response.OutputSpeech = await _launch.SpeakVideoLaunchAnnounceAsync(context, request, carried).ConfigureAwait(false);
        }

        return albumResponse;
    }

    /// <summary>
    /// JF-981: the deep-resume legs' playable view with raw indexes (the ONE
    /// bridge between the filtered list space and the raw offset space). The rescan
    /// delegates must never pick a blocked row (a zero-runtime track can still carry
    /// UserData or tracker progress), yet <see cref="QueueContinuationFetcher.RePageAt"/>
    /// re-pages at a RAW index: it slices the raw list and derives the continuation
    /// triple as database offsets, which the tail's paged queries consume. The two
    /// returned lists are index-parallel (<c>PlayableRows[i]</c> is
    /// <c>rows[RawIndexOf[i]]</c>), so a filtered scan's answer translates by a
    /// single lookup. Keep this the only filtered-to-raw translation in the album
    /// flow; a second one would be a second index discipline to keep coherent.
    /// SCOPE PRECONDITION (code-review JF-981): Audio-pinned row sets only. The
    /// prefix-sum invariance the filtered walks ride on (a removed row changes no
    /// landing position) holds because a blocked AUDIO row contributes a zero
    /// runtime; a LiveTv-typed blocked row can carry a real runtime, so reusing
    /// this helper (or the filtered-page tracker walk) on a mixed-kind row set
    /// such as a playlist's children would skew the seek-mode offsets.
    /// </summary>
    /// <param name="rows">The raw full-list rows a deep fetch returned.</param>
    /// <returns>The playable subsequence and, per playable row, its raw index.</returns>
    private static (List<BaseItem> PlayableRows, List<int> RawIndexOf) PlayableRowsWithRawIndexes(IReadOnlyList<BaseItem> rows)
    {
        List<BaseItem> playableRows = new(rows.Count);
        List<int> rawIndexOf = new(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            if (!PlaybackLaunchBuilder.IsBlockedAudioLaunch(rows[i]))
            {
                playableRows.Add(rows[i]);
                rawIndexOf.Add(i);
            }
        }

        return (playableRows, rawIndexOf);
    }

    /// <summary>
    /// JF-625 criterion 3 / JF-804: maps the tracker's album-absolute position onto
    /// the track timeline by walking the runtime prefix of the given row set (the
    /// initial page, or the unpaged full album when the page walk falls off the
    /// page end). Returns the holding track's index and the in-track partial
    /// ticks; a fall-off-the-end answer returns index == items.Count with a zero
    /// partial, the honest "position not in this row set" signal the JF-804 deep
    /// fetch keys on.
    /// </summary>
    /// <param name="items">The track row set to walk (page order, the shared core's order).</param>
    /// <param name="trackedTicks">The tracker's album-absolute position in ticks.</param>
    /// <returns>The (index, in-track ticks) pair of the mapped track.</returns>
    private static (int Index, long InTrackTicks) WalkTrackerOntoTrack(List<BaseItem> items, long trackedTicks)
    {
        long prefix = 0;
        for (int i = 0; i < items.Count; i++)
        {
            long runtime = items[i].RunTimeTicks ?? 0;
            if (trackedTicks < prefix + runtime)
            {
                return (i, trackedTicks - prefix);
            }

            prefix += runtime;
        }

        return (items.Count, 0);
    }

    /// <summary>
    /// Shared playlist-play flow used by <c>PlayPlaylistIntentHandler</c>
    /// (shuffle=false) and the shuffle-play handler (shuffle=true). Resolves the playlist,
    /// builds the initial queue, optionally derives a shuffle snapshot and commits it
    /// after the launch build (JF-713, <see cref="Playback.DeviceQueueManager.DeriveShuffledQueue"/>/
    /// <see cref="Playback.DeviceQueueManager.CommitShuffledQueue"/>), persists the
    /// queue for crash recovery, stores progressive-continuation state, and returns an
    /// <c>AudioPlayer.Play</c> response for the first track.
    /// </summary>
    /// <param name="libraryManager">Library manager for querying playlists and items.</param>
    /// <param name="userManager">User manager for resolving the Jellyfin user.</param>
    /// <param name="queueManager">Optional per-device queue manager for crash recovery and shuffle.</param>
    /// <param name="playlistName">The playlist name to search for. MUST be non-empty: the callers own the empty-name elicit (JF-550) because it must name the invoking intent, and this builder serves both PlayPlaylistIntent and ShufflePlayIntent.</param>
    /// <param name="context">The Alexa context.</param>
    /// <param name="user">The plugin user.</param>
    /// <param name="session">The Jellyfin session.</param>
    /// <param name="locale">The locale for response strings.</param>
    /// <param name="shuffle">When true and <paramref name="queueManager"/> is non-null, derives the shuffled order via <see cref="Playback.DeviceQueueManager.DeriveShuffledQueue"/> and commits it after the launch build (JF-713).</param>
    /// <param name="rng">Optional injectable random source for deterministic shuffle (tests); null uses <see cref="Random.Shared"/>.</param>
    /// <param name="kanaOrigin">JF-663: the flag captured on the caller's post-strip, PRE-romanization slot value (the JF-652/JF-660/JF-661 threading shape; kana in the stripped NAME is the transliteration evidence, kana in a stripped carrier is not). Both production callers pin it; null self-computes from <paramref name="playlistName"/> before this method's own romanization for raw-text callers.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A skill response with an AudioPlayer directive, or a localized error tell.</returns>
    public async Task<SkillResponse> BuildPlaylistPlayResponseAsync(
        ILibraryManager libraryManager,
        IUserManager userManager,
        Playback.DeviceQueueManager? queueManager,
        string playlistName,
        Context context,
        Entities.User user,
        SessionInfo session,
        string locale,
        bool shuffle,
        Random? rng,
        bool? kanaOrigin,
        CancellationToken cancellationToken)
    {
        // Shared by PlayPlaylist (shuffle=false) and ShufflePlay (shuffle=true); the
        // shuffle flag distinguishes the calling path (follow-on logs keep the
        // "PlayPlaylist:" prefix as the shared method body is identical).
        _logger.LogDebug("BuildPlaylistPlayResponseAsync: entered, locale={Locale}, shuffle={Shuffle}", locale, shuffle);

        _logger.LogDebug("Play playlist: {0}", playlistName);

        // JF-643: the SearchTerm index, the fuzzy fallback, and the coverage gate all
        // compare against Latin-script playlist names; romanize the query once at the
        // shared entry.
        // JF-663: the kana-origin flag is read BEFORE that romanization (the
        // JF-652/JF-660/JF-661 shape: the romanization erases the script evidence
        // the bar keys on); both production callers pin the flag captured on their
        // raw slot, null self-computes for raw-text callers. spokenName keeps the
        // post-strip pre-romanization value past the reassignment so the gate
        // logs below can tell a kana-origin query from one that spoke the romaji
        // verbatim (byte-identical romanized log lines otherwise).
        bool kana = kanaOrigin ?? Util.ArtistSearch.IsKanaOriginQuery(null, playlistName);
        string spokenName = playlistName;
        playlistName = Util.KatakanaRomanizer.Romanize(playlistName);

        var (jellyfinUser, userError) = BaseHandler.ResolveJellyfinUser(userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        InternalItemsQuery query = new InternalItemsQuery()
        {
            User = jellyfinUser,
            SearchTerm = playlistName,
            IncludeItemTypes = new[] { BaseItemKind.Playlist },
            DtoOptions = new DtoOptions(true),
        };

        // Playlists are user-scoped, not library-scoped: native Jellyfin playlists
        // live outside any media library (the PlaylistsFolder), so the kind-aware
        // ApplyLibraryFilter skips the TopParentIds filter for the all-Playlist kind
        // set (JF-455; single decision point in LibraryFilter since JF-456). Trade-off:
        // .m3u playlists stored inside an excluded library surface too. Visibility is
        // NOT guaranteed by query.User on this path: GetItemsResult goes straight to
        // the repository without the IsVisible post-filter GetItemList applies, so
        // other users' private playlists can come back and must be filtered here
        // (code-review P1, JF-455). The track resolver separately filters tracks per user.
        Util.LibraryFilter.ApplyLibraryFilter(query, user, libraryManager, _logger);
        _logger.LogDebug("PlayPlaylist: querying Jellyfin with searchTerm='{PlaylistName}', types=Playlist", playlistName);
        QueryResult<BaseItem> playlists = await RetryAsync(() => _search.SafeGetItemsResult(libraryManager, query), "GetPlaylists", cancellationToken).ConfigureAwait(false);
        var visiblePlaylists = playlists.Items.Where(p => p.IsVisible(jellyfinUser)).ToList();
        if (visiblePlaylists.Count != playlists.Items.Count)
        {
            _logger.LogDebug("PlayPlaylist: filtered {HiddenCount} playlist(s) not visible to the user", playlists.Items.Count - visiblePlaylists.Count);
        }

        // One meaning for TotalRecordCount: the count of visible playlists in Items.
        // Rebuilding unconditionally keeps the filtered and unfiltered shapes identical
        // (JF-456; the conditional rebuild left TotalRecordCount meaning the raw count
        // whenever nothing was hidden).
        playlists = new QueryResult<BaseItem> { Items = visiblePlaylists, TotalRecordCount = visiblePlaylists.Count };

        _logger.LogDebug("PlayPlaylist: Jellyfin returned {ResultCount} playlists", playlists.TotalRecordCount);

        if (playlists.TotalRecordCount == 0)
        {
            // JF-663: the kana bar at the fuzzy fallback's single acceptance point.
            // A kana-origin query whose romaji plain-fuzzy scored into the default
            // bar (the containment floor scores exactly 90) would play silently with
            // no real length-banded Double Metaphone collision, the wrong-accept
            // class the JF-652 family bars. JF-777: the bar rides the fuzzy pick as
            // the acceptance predicate of the JF-776 B1 refuse-and-continue walk
            // (SearchItemsFuzzyAsync's optional bar, the FindBestNonEmbeddedMatch
            // idiom) instead of a post-pick refuse-and-stop, which shadowed the
            // exact playlist behind a suffixed sibling the scan listed first (the
            // pick's containment-class early exit is order-dependent, the JF-427
            // note); the walk's refusal log replaces this site's former line. The
            // query codes encode ONCE and only when armed (the encode-once idiom).
            Func<BaseItem, bool>? playlistBar = null;
            if (kana)
            {
                var queryCodes = DoubleMetaphone.Encode(playlistName);
                playlistBar = p => PassesKanaOriginPlaylistAcceptance(queryCodes, playlistName.Length, p);
            }

            var fuzzy = await _search.SearchItemsFuzzyAsync(playlistName, jellyfinUser, user, libraryManager, new[] { BaseItemKind.Playlist }, cancellationToken, "PlayPlaylistFuzzyFallback", locale: locale, acceptanceBar: playlistBar).ConfigureAwait(false);
            if (kana && fuzzy == null)
            {
                // The walk's own lines name each refused candidate (romanized query
                // + display name); this site line adds the SPOKEN form, which only
                // the caller holds, so an operator correlating by the utterance
                // from the voice history still finds the miss (the pre-JF-777
                // refusal line's correlation, kept as a Debug leg because the
                // walk's Information lines are the refusal surface).
                _logger.LogDebug(
                    "PlayPlaylist: kana fuzzy fallback found no playlist (refused by the bar, below threshold, or no candidates) for spoken='{SpokenName}' romanized='{Query}' (JF-663/JF-777)",
                    spokenName, playlistName);
            }

            if (fuzzy != null)
            {
                playlists = new QueryResult<BaseItem> { Items = new List<BaseItem> { fuzzy.Value.Item }, TotalRecordCount = 1 };
            }
            else
            {
                return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundPlaylist", locale, playlistName));
            }
        }

        // The ONE album-family multi-match disambiguation block (JF-976); this
        // arm's surface parameters are the named arguments below.
        var (disambiguationResponse, playlistMatch) = await ResolveMultiMatchDisambiguationAsync(
            playlists.Items,
            spokenName,
            playlistName,
            kana,
            user,
            context,
            locale,
            logLabel: "PlayPlaylist",
            candidateNoun: "playlists",
            kanaAcceptance: PassesKanaOriginPlaylistAcceptance,
            notFoundKey: "NotFoundPlaylist",
            mediaType: DisambiguationHelper.MediaTypePlaylist).ConfigureAwait(false);
        if (disambiguationResponse != null)
        {
            return disambiguationResponse;
        }

        BaseItem playlist = playlistMatch!;
        _logger.LogDebug("PlayPlaylist: matched playlist='{PlaylistName}' (id={PlaylistId})", playlist.Name, playlist.Id);

        // Playlist members are linked children in the Playlists join table, NOT ParentId-owned
        // rows; querying ILibraryManager with ParentId=playlist.Id always returns 0 (issue #10).
        // Use Playlist.GetManageableItems(), the same API the Jellyfin web UI uses.
        _logger.LogDebug("PlayPlaylist: resolving tracks for playlist='{PlaylistName}'", playlist.Name);
        IReadOnlyList<BaseItem> allTracks = PlaylistTrackResolver.GetAudioTracks(playlist as Playlist, jellyfinUser);
        _logger.LogDebug("PlayPlaylist: resolved {TrackCount} audio tracks for playlist='{PlaylistName}'", allTracks.Count, playlist.Name);

        if (allTracks.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("PlaylistEmpty", locale));
        }

        // JF-985 (the registry residual closed): the playable copy owns every list
        // this flow builds toward a queue, a launch, or a derive: the ordered
        // window, BOTH shuffle derives' snapshot source, the session mirror, and
        // the CachedTracks seed. Unlike the DB-offset arms (whose blocked rows
        // keep their database slots because the tail re-queries the SAME external
        // sequence at the stored offset), this flow's continuation pages a
        // PRIVATE in-memory list the mint itself owns: filtering the seed makes
        // the cache's slot space the filtered list BY CONSTRUCTION, so the
        // ordered arm's window edge (the filtered window count) and the slice
        // offsets can never disagree with the cached rows they index. A playlist
        // with no playable row anywhere answers the existing empty wording.
        List<BaseItem> playableTracks = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(allTracks, _logger, "PlayPlaylist");
        if (playableTracks.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("PlaylistEmpty", locale));
        }

        int totalCount = playableTracks.Count;
        List<BaseItem> playlistItems = playableTracks.Take(ProgressiveQueueConstants.GetInitialFetchSize()).ToList();

        List<QueueItem> queueItems = new List<QueueItem>();
        for (int i = 0; i < playlistItems.Count; i++)
        {
            BaseItem item = playlistItems[i];
            queueItems.Add(new QueueItem
            {
                Id = item.Id,
                PlaylistItemId = playlist.Id.ToString(),
            });
        }

        // JF-699 item 5 + JF-713: launch build BEFORE the session writes, the
        // crash-recovery SetQueue/CommitShuffledQueue tail, and the continuation store
        // (the ordering policy lives on EnsureStreamTokenDeliverable). The shuffle
        // arm is derive-then-commit like every other arm: the shuffled order is
        // derived ONCE into a PendingShuffledQueue snapshot, the first track (and
        // so the launch) is built FROM the snapshot, and the commit stores the SAME
        // snapshot after a successful build. A refused shuffle start therefore
        // leaves the device queue untouched too (the former JF-699 residual:
        // SetShuffledQueue used to land before the build, so a refused launch
        // replaced the device queue with an order that never played); the old
        // in-code reason for that order (shuffling again at commit would re-shuffle
        // and disagree with the stored order) is answered by REUSING the snapshot,
        // never re-deriving it.
        string deviceId = context.System.Device.DeviceID;
        BaseItem? firstItem;
        Playback.PendingShuffledQueue? pendingShuffle = null;

        if (shuffle && queueManager != null)
        {
            // JF-927 (issue #44): the shuffle snapshot derives from the FULL
            // playlist, never the progressive window. The committed shuffled
            // queue IS the whole play order; deriving from the window committed
            // a five-song shuffle and let the continuation append every later
            // track in SOURCE order, so "shuffle the playlist" played five
            // random songs then the rest unshuffled.
            // DEDUPED, first occurrence wins (review finding 1): the queue
            // advance resolves the current item by FIRST-match index
            // (SessionQueue.IndexOfQueueItem), so a duplicate id in the queue
            // makes the second occurrence resolve to the first's position and
            // cycles the inter-duplicate segment forever. Deduping matches the
            // continuation family's own "already queued" semantics (the
            // AppendUnseen/IdSet doctrine) and the pre-fix effective behavior
            // for beyond-window copies, which the continuation path deduped.
            // JF-985: the FULL list here is the full PLAYABLE list (filter
            // BEFORE the derive, never after): removing the never-playable rows
            // is not a window (the never-window rule targets Take(window)
            // truncation, and every playable row still derives), while a
            // post-derive filter would leave the snapshot's FirstItemId and the
            // committed order holding a blocked id. The dedup's first-occurrence
            // semantics are unchanged (it runs over the same sequence minus
            // the removed rows, so the surviving first occurrence of every
            // playable id is the same row as before).
            var seenIds = new HashSet<Guid>();
            List<string> fullIdList = playableTracks
                .Where(t => seenIds.Add(t.Id))
                .Select(t => t.Id.ToString())
                .ToList();
            pendingShuffle = queueManager.DeriveShuffledQueue(fullIdList, rng);
            firstItem = libraryManager.GetItemById(Guid.Parse(pendingShuffle.FirstItemId));
        }
        else
        {
            firstItem = libraryManager.GetItemById(queueItems[0].Id);
        }

        if (firstItem == null)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("MediaNotFound", locale));
        }

        string item_id = firstItem.Id.ToString();

        _logger.LogDebug(
            "PlayPlaylist: returning AudioPlayer, itemId={ItemId}, playlist='{PlaylistName}', queueSize={QueueSize}",
            item_id, playlist.Name, pendingShuffle != null ? totalCount : queueItems.Count);
        SkillResponse response = _launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, _launch.GetStreamUrl(item_id, user), item_id, firstItem, user, context);

        // The ordered arm seeds the window items; the shuffle arm seeds metadata
        // for the FULL list, so the mirror below preserves PlaylistItemId on
        // every entry (the mirror's fresh-item branch would otherwise mint bare
        // items for every track beyond the window; review finding 3). JF-985:
        // the full list is the playable copy (the queue never holds a blocked id).
        session.NowPlayingQueue = pendingShuffle != null
            ? playableTracks.Select(t => new QueueItem { Id = t.Id, PlaylistItemId = playlist.Id.ToString() }).ToList()
            : queueItems;
        session.FullNowPlayingItem = firstItem;

        if (pendingShuffle != null)
        {
            // JF-713: commit the SAME snapshot the launch built from (queueManager is
            // non-null on this arm: the snapshot is only derived under its null-check).
            // KNOWN RACE (the JF-712 derive-to-commit precedent): the commit's
            // whole-list replace is unlocked and the derive-to-commit window spans
            // the launch build, so a sibling that mutates the OLD device queue's
            // membership or pointer during the build (a playback event such as
            // PlaybackNearlyFinished, or a queue-editing intent such as AddToQueue)
            // has those writes dropped by the replace, where the pre-JF-713 order
            // (queue written first) let them land on the stored queue. The window
            // is bounded to siblings during one launch build and shares its shape
            // with the JF-699 SetQueue-after-build reorder on the ordered arm; the
            // builder's OWN mid-build writes (last-played ledger, launch scope,
            // and the JF-984 current-item pointer triple) are carried by
            // CopySurvivingStores (the pointer triple excepted when the launch
            // delegated to VideoApp, whose reset drops it by design: that launch
            // writes no pointer, JF-990). A lock belongs on
            // DeviceQueueManager.ReplaceQueue (extracted in this same change) if
            // the shape ever bites live. The launch-scope side of this same window
            // is covered by the JF-723 guard in TrimLaunchBaseIfNeeded (the fresh
            // entry is never its own trim's evictee) and by the JF-739 freshness
            // stamps (a sibling record's trim inside the window cannot evict it
            // either).
            Playback.DeviceQueue shuffledQueue = queueManager!.CommitShuffledQueue(deviceId, pendingShuffle);
            // Mirror the shuffled DeviceQueue order back into the session queue (metadata preserved).
            ProgressReporter.MirrorQueueToSession(shuffledQueue, session);
        }
        else
        {
            queueManager?.SetQueue(deviceId, queueItems.Select(q => q.Id.ToString()).ToList(), 0);
        }

        // Continuation lifecycle (JF-927): this launch replaces the device queue
        // wholesale in BOTH arms, so any stored continuation for this user/device
        // is stale the moment the replacement lands. Remove it UNCONDITIONALLY
        // (review finding 2: an ordered play of a playlist that fits one window
        // previously left the earlier play's entry alive, and the JF-674 gate is
        // subset-shaped, so a same-tracks playlist could append the OLD source's
        // tail); then the ordered arm re-seeds from its own window edge. The
        // shuffle arm never re-seeds: its committed queue is the FULL shuffled
        // order, already complete, and a seeded continuation would append the
        // source-order tail after it.
        QueueContinuationStore.Remove(session.UserId, context.System.Device.DeviceID);
        if (pendingShuffle == null && QueueContinuationFetcher.InitialPageHasMore(playlistItems.Count, totalCount))
        {
            QueueContinuationStore.Set(
                session.UserId,
                context.System.Device.DeviceID,
                new QueueContinuation
                {
                    SourceType = "Playlist",
                    ParentId = playlist.Id,
                    PlaylistId = playlist.Id,
                    StartIndex = playlistItems.Count,
                    TotalCount = totalCount,
                    UserId = jellyfinUser!.Id,
                    // Cache the resolved tracks so continuation batches slice this list
                    // instead of re-resolving every linked child on each PlaybackNearlyFinished.
                    // JF-985: the cache is the PLAYABLE copy, so every cached slice a
                    // continuation serves is playable by construction (the seed-side
                    // filter decision documented at the head; the fetcher's cached leg
                    // treats this list as pre-filtered by contract).
                    CachedTracks = playableTracks,
                    // JF-674: bind the entry to THIS queue page: the ordered
                    // capture validates against the ordered install.
                    MintedQueueItemIds = QueueContinuation.QueueIdsOf(queueItems)
                });
        }

        return response;
    }

    /// <summary>
    /// JF-974: album-shuffle as content-scoped play ('shuffle the album {album}' on
    /// ShufflePlayIntent). A SIBLING of <see cref="BuildPlaylistPlayResponseAsync"/>'s
    /// shuffle arm, not a shuffle parameter on <see cref="BuildAlbumPlayResponseAsync"/>:
    /// the ordered album flow is a resume machine (progressive pages, JF-796/JF-804 deep
    /// resume, JF-625 seek-mode concat) and shuffle semantics are FRESH play that must
    /// bypass all of it. Resolution mirrors the surfaces this service already owns: the
    /// album resolves through the ONE query shape (<see cref="BuildAlbumQuery"/>, the
    /// JF-345 contract PlayAlbum's title path runs) with the SearchItemsFuzzyAsync
    /// fallback the playlist path uses (kana-barred, the JF-663/JF-777 acceptance-bar
    /// idiom) and the playlist arm's multi-match machinery (the HandleFuzzyMiss
    /// decision block through the composition delegate, then the AskFirstMatch prompt)
    /// on the ALBUM media type; the tracks come from the unpaged scoped album query
    /// (the JF-338 ParentId-then-AlbumIds retry) so the shuffle derives from the FULL
    /// track list. The derive-commit tail is the playlist arm's tail verbatim (JF-927
    /// full-list derive deduped first-occurrence, JF-713 derive-then-commit around the
    /// launch build, MirrorQueueToSession, unconditional QueueContinuationStore.Remove,
    /// never a seeded continuation).
    /// HARD CONSTRAINT: the launch passes NO collectionParentId/collectionStartTicks.
    /// The JF-625 seek-mode concat those feed is a source-order whole-album timeline; a
    /// shuffled album is not a coherent concat timeline, so this arm always plays
    /// per-track AudioPlayer with the device queue driving advance. JF-923.1: this arm
    /// NEVER resumes regardless of the album-resume flag (a shuffled album starts
    /// fresh; it reads no user data at all, by the same fresh-play rule).
    /// </summary>
    /// <param name="libraryManager">Library manager for querying albums and tracks.</param>
    /// <param name="userManager">User manager for resolving the Jellyfin user.</param>
    /// <param name="queueManager">Optional per-device queue manager for the shuffle derive/commit (the playlist arm's null shape: without one there is no device queue to shuffle onto, so the album plays ordered from the full track list).</param>
    /// <param name="albumName">The album name to search for. MUST be non-empty: the caller owns the empty-slot elicit (JF-550, it must name the invoking intent and this builder serves ShufflePlayIntent only).</param>
    /// <param name="context">The Alexa context.</param>
    /// <param name="user">The plugin user.</param>
    /// <param name="session">The Jellyfin session.</param>
    /// <param name="locale">The locale for response strings.</param>
    /// <param name="rng">Optional injectable random source for deterministic shuffle (tests); null uses the derive call's own default.</param>
    /// <param name="kanaOrigin">JF-661/JF-663 threading: the flag captured on the caller's PRE-romanization slot value; null self-computes from <paramref name="albumName"/> before this method's own romanization.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A skill response with an AudioPlayer directive, or a localized error tell.</returns>
    public async Task<SkillResponse> BuildAlbumShufflePlayResponseAsync(
        ILibraryManager libraryManager,
        IUserManager userManager,
        Playback.DeviceQueueManager? queueManager,
        string albumName,
        Context context,
        Entities.User user,
        SessionInfo session,
        string locale,
        Random? rng,
        bool? kanaOrigin,
        CancellationToken cancellationToken)
    {
        _logger.LogDebug("BuildAlbumShufflePlayResponseAsync: entered, locale={Locale}", locale);

        _logger.LogDebug("ShuffleAlbum: resolving album '{AlbumName}'", albumName);

        // The playlist arm's entry wiring verbatim: kana flag BEFORE the shared
        // romanization (the JF-652/JF-660/JF-663 shape; the romanization erases the
        // script evidence the bar keys on), spokenName carrying the pre-romanization
        // value past the reassignment for the kana-miss log lines.
        bool kana = kanaOrigin ?? Util.ArtistSearch.IsKanaOriginQuery(null, albumName);
        string spokenName = albumName;
        albumName = Util.KatakanaRomanizer.Romanize(albumName);

        var (jellyfinUser, userError) = BaseHandler.ResolveJellyfinUser(userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        // The ONE album query shape (JF-345): the same RetryAsync-wrapped title query
        // PlayAlbum's title path and the song-to-album cascade run.
        _logger.LogDebug("ShuffleAlbum: querying Jellyfin with searchTerm='{AlbumName}', types=MusicAlbum", albumName);
        IReadOnlyList<BaseItem> albums = await RetryAsync(
            () => libraryManager.GetItemList(BuildAlbumQuery(libraryManager, jellyfinUser, user, albumName, artistIds: null)),
            "GetAlbumsShuffle",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("ShuffleAlbum: Jellyfin returned {ResultCount} albums", albums.Count);

        if (albums.Count == 0)
        {
            // The playlist path's fuzzy-fallback shape: SearchItemsFuzzyAsync with the
            // kana bar as the acceptance predicate of the JF-776 B1 refuse-and-continue
            // walk (a refused suffixed sibling never shadows the exact album behind
            // it; a refused library lands the honest miss below). The query codes
            // encode ONCE and only when the bar is armed (the encode-once idiom).
            Func<BaseItem, bool>? albumBar = null;
            if (kana)
            {
                var queryCodes = DoubleMetaphone.Encode(albumName);
                albumBar = a => PassesKanaOriginAlbumAcceptance(queryCodes, albumName.Length, a);
            }

            var fuzzy = await _search.SearchItemsFuzzyAsync(
                albumName, jellyfinUser, user, libraryManager, new[] { BaseItemKind.MusicAlbum },
                cancellationToken, "ShuffleAlbumFuzzyFallback", locale: locale, acceptanceBar: albumBar).ConfigureAwait(false);
            if (kana && fuzzy == null)
            {
                _logger.LogDebug(
                    "ShuffleAlbum: kana fuzzy fallback found no album (refused by the bar, below threshold, or no candidates) for spoken='{SpokenName}' romanized='{Query}'",
                    spokenName, albumName);
            }

            if (fuzzy != null)
            {
                albums = new List<BaseItem> { fuzzy.Value.Item };
            }
            else
            {
                return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundAlbumByName", locale, albumName));
            }
        }

        // The ONE album-family multi-match disambiguation block (JF-976); this
        // arm's surface parameters are the named arguments below.
        var (disambiguationResponse, albumMatch) = await ResolveMultiMatchDisambiguationAsync(
            albums,
            spokenName,
            albumName,
            kana,
            user,
            context,
            locale,
            logLabel: "ShuffleAlbum",
            candidateNoun: "albums",
            kanaAcceptance: PassesKanaOriginAlbumAcceptance,
            notFoundKey: "NotFoundAlbumByName",
            mediaType: DisambiguationHelper.MediaTypeAlbum).ConfigureAwait(false);
        if (disambiguationResponse != null)
        {
            return disambiguationResponse;
        }

        BaseItem album = albumMatch!;
        _logger.LogDebug("ShuffleAlbum: matched album='{AlbumName}' (id={AlbumId})", album.Name, album.Id);

        // The unpaged scoped FULL track list (the YesIntent MusicAlbum confirm's
        // JF-767 Finding A shape) with the JF-338 retry the page path uses: for
        // split / multi-disc / malformed-folder albums the folder-based ParentId
        // query returns 0 while the tracks exist (the Album tag still links them),
        // so query by album membership instead.
        _logger.LogDebug("ShuffleAlbum: resolving tracks for album='{AlbumName}'", album.Name);
        IReadOnlyList<BaseItem> allTracks = await RetryAsync(
            () => libraryManager.GetItemList(QueueContinuationFetcher.BuildScopedAlbumTracksQueryUnpaged(
                jellyfinUser, user, libraryManager, _logger, album.Id, byAlbumIds: false)),
            "GetAlbumTracksShuffle",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (allTracks.Count == 0)
        {
            _logger.LogDebug("ShuffleAlbum: folder-based track query returned 0, retrying by AlbumIds for '{Name}'", album.Name);
            allTracks = await RetryAsync(
                () => libraryManager.GetItemList(QueueContinuationFetcher.BuildScopedAlbumTracksQueryUnpaged(
                    jellyfinUser, user, libraryManager, _logger, album.Id, byAlbumIds: true)),
                "GetAlbumTracksShuffleByAlbumIds",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        _logger.LogDebug("ShuffleAlbum: resolved {TrackCount} tracks for album='{AlbumName}'", allTracks.Count, album.Name);

        if (allTracks.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoSongsInAlbum", locale, album.Name));
        }

        // JF-985 (the registry residual closed): the playable copy, the playlist
        // arm's own treatment applied to this sibling: the derive, the first-item
        // lookup, and the session mirror all consume it, so a blocked row neither
        // shuffles into the committed queue nor becomes the launched first item.
        // A catalog with no playable row anywhere answers the existing
        // no-songs wording.
        List<BaseItem> playableTracks = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(allTracks, _logger, "ShuffleAlbum");
        if (playableTracks.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoSongsInAlbum", locale, album.Name));
        }

        // The playlist arm's derive-commit tail. JF-927 (issue #44): the shuffle
        // snapshot derives from the FULL track list (an album always fits the
        // unpaged fetch, so there is no window to escape, but the shape stays the
        // playlist arm's), DEDUPED first-occurrence: the queue advance resolves the
        // current item by FIRST-match index (SessionQueue.IndexOfQueueItem), so a
        // duplicate id would cycle the inter-duplicate segment forever. JF-985:
        // the FULL list is the full PLAYABLE list, filter BEFORE the derive (the
        // playlist arm's reasoning: a post-derive filter would leave the
        // snapshot's committed order and FirstItemId holding a blocked id, and
        // removing never-playable rows is not a window).
        var seenIds = new HashSet<Guid>();
        List<string> fullIdList = playableTracks
            .Where(t => seenIds.Add(t.Id))
            .Select(t => t.Id.ToString())
            .ToList();

        // JF-699 item 5 + JF-713: derive BEFORE the launch build and commit the SAME
        // snapshot after it, so a refused launch leaves the device queue untouched
        // and a successful one stores exactly the order the launch built from.
        string deviceId = context.System.Device.DeviceID;
        Playback.PendingShuffledQueue? pendingShuffle = queueManager?.DeriveShuffledQueue(fullIdList, rng);
        // The first shuffled item is already materialized in the playable list (the
        // derive-commit tail's in-hand lookup, JF-974 simplify round): no
        // GetItemById round trip for an item this method holds.
        Guid firstShuffledId = pendingShuffle != null ? Guid.Parse(pendingShuffle.FirstItemId) : playableTracks[0].Id;
        BaseItem? firstItem = pendingShuffle != null
            ? playableTracks.FirstOrDefault(t => t.Id == firstShuffledId)
            : playableTracks[0];

        if (firstItem == null)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("MediaNotFound", locale));
        }

        string item_id = firstItem.Id.ToString();

        _logger.LogDebug(
            "ShuffleAlbum: returning AudioPlayer, itemId={ItemId}, album='{AlbumName}', queueSize={QueueSize}",
            item_id, album.Name, pendingShuffle != null ? fullIdList.Count : playableTracks.Count);
        // JF-974 HARD CONSTRAINT: no collectionParentId/collectionStartTicks (the
        // JF-625 seek-mode concat is a source-order timeline; a shuffled album is
        // not), so the launch is always the per-item stream shape. KNOWN
        // LIMITATION (code-review round, the playlist shuffle arm's own class):
        // on a seek-mode device (native controls on) BuildAudioPlayerResponse
        // delegates to the VideoApp stream, which emits NO playback events, so
        // the committed shuffled queue does not auto-advance there (one track
        // then stop); the queue drives advance only on the AudioPlayer path,
        // like the playlist shuffle.
        SkillResponse response = _launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, _launch.GetStreamUrl(item_id, user), item_id, firstItem, user, context);

        // LOAD-BEARING pre-seed (code-review round: an earlier simplify pass
        // removed it as redundant and was wrong): the mirror's preserve loop
        // appends every item already in session.NowPlayingQueue that is not in
        // the new device queue ("the playable queue never shrinks"), so the
        // pre-seed REPLACES the session queue with the album's own tracks and
        // leaves the mirror nothing stale to append. Without it, the previous
        // play session's queue survives behind the shuffled album. JF-985: the
        // playable copy (the queue never holds a blocked id).
        session.NowPlayingQueue = playableTracks.Select(t => new QueueItem { Id = t.Id }).ToList();
        session.FullNowPlayingItem = firstItem;

        if (pendingShuffle != null)
        {
            // JF-713: commit the SAME snapshot the launch built from (queueManager is
            // non-null whenever the snapshot exists: it is only derived under its
            // null-conditional access). The JF-712 derive-to-commit race note on the
            // playlist arm's commit applies verbatim to this twin window.
            Playback.DeviceQueue shuffledQueue = queueManager!.CommitShuffledQueue(deviceId, pendingShuffle);
            // Mirror the shuffled DeviceQueue order back into the session queue.
            ProgressReporter.MirrorQueueToSession(shuffledQueue, session);
        }

        // Continuation lifecycle (JF-927): this launch replaces the device queue
        // wholesale in the production arm, so any stored continuation for this
        // user/device is stale the moment the replacement lands. Remove it
        // UNCONDITIONALLY and NEVER re-seed: the committed shuffled queue is the
        // FULL shuffled order, already complete, and a seeded continuation would
        // append the source-order tail after it.
        QueueContinuationStore.Remove(session.UserId, context.System.Device.DeviceID);

        return response;
    }

    /// <summary>
    /// The ONE album-family multi-match disambiguation block (JF-976 hoist): the
    /// verbatim inline twin this class carried in the playlist arm of
    /// <see cref="BuildPlaylistPlayResponseAsync"/> and the multi-match arm of
    /// <see cref="BuildAlbumShufflePlayResponseAsync"/>, deduplicated into one
    /// place so a fix to the kana refusal shape, the coverage gate, or the
    /// miss-outcome handling cannot land on one arm and silently miss the other.
    /// Home: AlbumPlayService, the class that owns both arms and every
    /// collaborator the block needs (the search pre-check, the image lookup, the
    /// <see cref="FuzzyMissHandler"/> composition delegate). NOT a new judgment
    /// shape (the JF-408 class-doc rule): the acceptance decisions move
    /// verbatim; only the surface differences are parameters.
    /// </summary>
    /// <param name="serverCandidates">The server-narrowed candidate list.
    /// Both arms return their zero-hit not-found before this point (the
    /// fuzzy-fallback arm above), so a Count of 1 adopts the single hit
    /// directly; an empty list (a future arm forgetting the pre-guard)
    /// answers the arm's not-found Tell here rather than crashing the
    /// choke point.</param>
    /// <param name="spokenName">The pre-romanization spoken form, for the kana
    /// log lines (an operator correlating by the utterance from the voice
    /// history must still find the miss).</param>
    /// <param name="romanizedName">The romanized query (post-KatakanaRomanizer):
    /// the encode/fuzzy/tokenize input and the not-found format argument.</param>
    /// <param name="kana">The kana-origin flag captured on the caller's RAW
    /// pre-romanization slot value.</param>
    /// <param name="user">The plugin user (threshold override, image lookup).</param>
    /// <param name="context">The Alexa context (the AskFirstMatch ask's device).</param>
    /// <param name="locale">The locale for response strings and tokenization.</param>
    /// <param name="logLabel">The arm's log prefix (PlayPlaylist, ShuffleAlbum),
    /// so each arm's refusal and disambiguation lines keep naming their site.</param>
    /// <param name="candidateNoun">The plural candidate noun for the log lines
    /// (playlists, albums).</param>
    /// <param name="kanaAcceptance">The surface's codes-carried kana predicate
    /// (PassesKanaOriginPlaylistAcceptance / PassesKanaOriginAlbumAcceptance);
    /// the query codes encode ONCE and only when the bar is armed. The two
    /// current arguments are the IDENTICAL expression over the shared
    /// PassesLengthBandedTitleCollision primitive (the JF-663 surfaces have
    /// not diverged); the parameter is the documented seam for that future
    /// divergence, kept so a diverging surface has its own name to wire.</param>
    /// <param name="notFoundKey">The arm's not-found ResponseStrings key
    /// (single format argument: the romanized name).</param>
    /// <param name="mediaType">The DisambiguationHelper media type constant for
    /// the yes/no prompt and the AskFirstMatch ask.</param>
    /// <returns>(ImmediateResponse, Match): a non-null ImmediateResponse the
    /// caller must return verbatim (the kana-refusal Tell, the HandleFuzzyMiss
    /// response, or the AskFirstMatch ask); a null ImmediateResponse means Match
    /// carries the adopted item (the single server hit, the coverage-gated
    /// pre-check winner, or the HandleFuzzyMiss side-effect adoption).</returns>
    private async Task<(SkillResponse? ImmediateResponse, BaseItem? Match)> ResolveMultiMatchDisambiguationAsync(
        IReadOnlyList<BaseItem> serverCandidates,
        string spokenName,
        string romanizedName,
        bool kana,
        Entities.User user,
        Context context,
        string locale,
        string logLabel,
        string candidateNoun,
        Func<(string Primary, string? Alternate), int, BaseItem, bool> kanaAcceptance,
        string notFoundKey,
        string mediaType)
    {
        // The choke point's own zero guard (code-review round, JF-976): both
        // arms pre-guard their zero-hit with the fuzzy-fallback handling above,
        // but this helper is the designated home for future album-family arms,
        // and a new arm forgetting that pre-guard must get the honest not-found
        // Tell, not an IndexOutOfRange surfaced to Alexa as a 500.
        if (serverCandidates.Count == 0)
        {
            return (ResponseBuilder.Tell(ResponseStrings.Get(notFoundKey, locale, romanizedName)), null);
        }

        if (serverCandidates.Count <= 1)
        {
            return (null, serverCandidates[0]);
        }

        _logger.LogDebug("{Label}: {Count} {Noun} matched, running disambiguation", logLabel, serverCandidates.Count, candidateNoun);
        // JF-663: the kana bar composes over every acceptance point in this
        // branch (the site-level FuzzyMatch pre-check, the HandleFuzzyMiss
        // auto-play delegate, and the yes/no prompts below): with the flag set
        // the candidate list is narrowed once here to the collision-passing
        // candidates, so no plain-fuzzy acceptance can pick a non-colliding
        // bait the romaji scored into the bar. An emptied set is the honest
        // not-found; a collision-backed candidate still disambiguates and plays
        // normally. The single-server-hit branch above is deliberately NOT
        // barred, on the JF-661 notes' doctrine criterion: an acceptance that
        // speaks a SUBSTITUTION (a name the user did not say, like the
        // cascade's FoundAlbumInstead, whose tier-1 pin bars even a
        // server-narrowed winner) demands collision evidence, while the
        // single-hit branch is a direct play and rides the server's index
        // narrowing (contains-class here, not an exact match).
        IReadOnlyList<BaseItem> fuzzyCandidates = serverCandidates;
        if (kana)
        {
            var queryCodes = DoubleMetaphone.Encode(romanizedName);
            fuzzyCandidates = serverCandidates.Where(c => kanaAcceptance(queryCodes, romanizedName.Length, c)).ToList();
            if (fuzzyCandidates.Count == 0)
            {
                // Name the refused candidates, bounded: the server-narrowed
                // multi-match set is a handful, and triage needs to see WHICH
                // baits the bar refused.
                string refused = serverCandidates.Count <= 5
                    ? string.Join(", ", serverCandidates.Select(c => c.Name))
                    : $"{serverCandidates.Count} {candidateNoun}";
                _logger.LogInformation(
                    "{Label}: kana bar armed={Kana} refused every server candidate for spoken='{SpokenName}' romanized='{Query}': {Refused} matched with no length-banded Double Metaphone collision, treating as a miss (JF-663)",
                    logLabel, kana, spokenName, romanizedName, refused);
                return (ResponseBuilder.Tell(ResponseStrings.Get(notFoundKey, locale, romanizedName)), null);
            }
        }

        // JF-776: both candidate legs score through the romaji reading
        // (ScoringName) with speech keeping the display name (the JF-755
        // speechSelector seam).
        BaseItem? topMatch = _search.FuzzyMatch(romanizedName, fuzzyCandidates, p => KeywordMatcher.ScoringName(p.Name), user);
        // JF-526 (JF-508 sibling): this site-level pre-check returns before
        // HandleFuzzyMiss, so the short-query full-coverage gate must be applied
        // here too; a gated miss falls into HandleFuzzyMiss below, whose Confirm
        // mode asks the yes/no "did you mean" prompt.
        if (topMatch != null && KeywordMatcher.HasFullKeywordCoverage(KeywordMatcher.Tokenize(romanizedName, locale), topMatch.Name, locale))
        {
            return (null, topMatch);
        }

        BaseItem? match = null;
        var (missOutcome, missResponse) = await _handleFuzzyMiss(
            romanizedName,
            fuzzyCandidates,
            p => KeywordMatcher.ScoringName(p.Name),
            best => new List<(Guid, string)> { (best.Id, best.Name) },
            mediaType,
            locale,
            best =>
            {
                match = best;
                return Task.FromResult<SkillResponse>(null!);
            },
            user: user,
            speechSelector: p => p.Name).ConfigureAwait(false);

        if (missOutcome != BaseHandler.FuzzyMissOutcome.NotFound)
        {
            if (missResponse != null)
            {
                return (missResponse, null);
            }

            return (null, match);
        }

        var matches = fuzzyCandidates.Take(3).Select(p => (p.Id, p.Name, (string?)_launch.GetImageUrl(p.Id.ToString("N"), user))).ToList();
        return (DisambiguationHelper.AskFirstMatch(matches, mediaType, locale, context), null);
    }

    /// <summary>
    /// Live read of the global music flag (global-only: no per-user override exists).
    /// Moved here with the album cascade, its only caller (JF-315 batch 8 deleted
    /// the BaseHandler original the same turn): the expression is identical to the
    /// CrossMediaFallback twin, Plugin.Instance.Configuration FIRST so a
    /// standard-API configuration replacement takes effect without a restart
    /// (JF-467), falling back to the injected configuration only when the plugin
    /// instance is absent (off-host unit tests). BaseHandler's IfMediaTypeDisabled
    /// and FilterByContentAccess share the same live-read source but never called
    /// the property even before the move.
    /// </summary>
    private bool IsMusicEnabled => (Plugin.Instance?.Configuration ?? _config).MusicEnabled;

    /// <summary>
    /// JF-923.1 (the fork #43 AlbumResumeEnabled port, per-user override shape): the
    /// effective album-resume answer for a user, falling back to the global default.
    /// Per-user setting (when explicitly set, i.e. non-null) takes precedence. The
    /// precedence and the source log lines live on the shared
    /// <see cref="Util.PerUserOverride"/> core (JF-1005); the global default stays a LIVE
    /// <c>Plugin.Instance?.Configuration</c> read (the 37a0ec12 review finding F1 shape:
    /// a config save replaces the configuration object, so a captured reference would
    /// serve a stale flag until restart).
    /// </summary>
    /// <param name="user">The plugin user (per-user override).</param>
    /// <returns>True (the default) when album replay resumes from the last position.</returns>
    private bool GetAlbumResumeEnabled(Entities.User? user)
        => Util.PerUserOverride.Resolve(
            "AlbumResumeEnabled",
            user,
            u => u.AlbumResumeEnabled,
            () => (Plugin.Instance?.Configuration ?? _config).DefaultAlbumResumeEnabled,
            _logger,
            valueName: "on");

    /// <summary>Delegates to RetryHelper.ExecuteWithRequestBudgetAsync with
    /// the composition-injected request budget and this class's logger; kept as a thin alias so the moved
    /// members keep calling <c>RetryAsync</c> by name (see the entry point doc).</summary>
    private Task<T> RetryAsync<T>(Func<T> operation, string operationName, CancellationToken cancellationToken = default)
        => RetryHelper.ExecuteWithRequestBudgetAsync(operation, _logger, operationName, timeoutMs: _requestTimeoutMs, cancellationToken: cancellationToken);
}
