using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// JF-690: the multi-value ER arbitration gate, the ONE definition shared by the
/// musician-slot paths. When Alexa's entity resolution returns MORE THAN ONE
/// distinct canonical value for a slot (the JF-684 shared-first-word shape: the
/// live "pink" returning [P!nk, Pink Floyd] because both catalog entries carry a
/// "pink"-matching synonym), the plain single-value read
/// (<see cref="SlotValueHelper.GetCanonicalValue(Slot)"/>) keeps only Amazon's
/// rank #1 and the exact-name hit auto-plays through the JF-420.1 equality
/// bypass with no prompt, silently. This gate resolves EVERY candidate against
/// the user's library (the exact layer first, then the JF-884 fuzzy layer for
/// canonical values Amazon promoted from a phonetic variant: see
/// <see cref="ArtistSearch.ResolveErCandidates"/>), DEDUPED BY RESOLVED ARTIST
/// ID, and when TWO OR MORE distinct library artists resolve, fires the existing
/// JF-420.2 yes/no disambiguation
/// (<see cref="DisambiguationHelper.AskMultipleArtists"/>) with real library ids
/// (the confirm leg resolves ids via GetItemById, so raw ER names without ids
/// are dead on "yes"). Candidates that no longer exist in the library (stale
/// catalog) drop out before the prompt, and an ambiguity that collapses to ONE
/// library artist returns that artist instead of letting the stale rank-#1
/// canonical drive a not-found. JF-884: the gate runs on the single-value shape
/// too, so a VARIANT canonical ("P!nk floyd") whose resolves collapse to the one
/// library artist ("Pink Floyd") plays it instead of prompting. JF-885: a
/// two-or-more ask is skipped when Amazon's rank-1 is the DOMINANT match of the
/// slot rendition (the JF-420 auto-select margin over the best other resolved
/// artist; <see cref="TryResolveDominantRank1Artist"/>),
/// because the tail values are then coincidental token overlaps and the ask is
/// noise. The gate closes
/// without the in-memory index
/// (the cold/database path keeps today's rank-#1 behavior, the same accepted
/// trade-off class as the JF-420 alternative pool and the JF-652 near-tie pool).
/// JF-715: this class is also the home of the gate-consume composite the three
/// song+musician sites share (<see cref="TryArbitrateOrSearchAsync"/>), of its
/// constraint-slot probe (<see cref="IsGenericSongConstraint"/>, which OWNS the
/// raw-slot normalization), and of the generic-music-word vocabulary the probe
/// tests (moved from PlaySongIntentHandler so no handler reaches into another
/// handler's statics: the twins referenced PlaySongIntentHandler
/// .IsGenericMusicQuery cross-handler before the fold). JF-742: and of its
/// ARTIST-ONLY sibling (<see cref="TryArbitrateOrSearchArtistsAsync"/>), the
/// same gate-consume shape for the handlers whose content input is the musician
/// slot (PlayArtistSongs, QueryArtistLibrary, FindSong's two musician legs).
/// JF-876/JF-877: and of the movie leg's canonical resolution
/// (<see cref="ResolveErMovieCandidatesAsync"/>), the exact-library-name
/// resolution the PlayMovie gate consumes (no index machinery: bounded
/// per-canonical library reads; the ask/collapse decisions stay at the caller).
/// </summary>
internal static class MultiValueErDisambiguation
{
    // Alexa's NLU can misalign slot boundaries, causing carrier phrases like
    // "la canzone" to bleed into the song slot value. Strip them before probing.
    // JF-715: moved from PlaySongIntentHandler (which keeps consuming it for its
    // own search path) because the constraint-slot probe normalizes from the RAW
    // slot and the ONE definition must live with the probe, not in a handler the
    // probe would reference cross-handler.
    private static readonly string[] SongCarrierPhrases = new[]
    {
        // Phrases that appear right before {song} in utterance templates.
        // Within each locale group, longer phrases come first (e.g. "the song called " before "the song ").
        // English
        "the song called ", "a song called ",
        "that song ", "the song ", "the track ", "a song ", "a track ",
        // Italian
        "la canzone ", "il brano ", "il pezzo ", "la traccia ",
        "una canzone ", "un brano ", "un pezzo ", "una traccia ",
        "canzone ", "brano ", "pezzo ", "traccia ",
        // German
        "das lied ", "das stück ", "den titel ",
        "ein lied ", "ein stück ",
        // Spanish
        "la canción ", "el tema ", "una canción ", "canción ",
        // French
        "la chanson ", "le titre ", "le morceau ", "une chanson ", "chanson ",
        // Dutch
        "het liedje ", "het nummer ", "liedje ", "nummer ",
        // Portuguese
        "a música ", "a faixa ", "música ",
    };

    // Generic words meaning "music/songs" across supported locales.
    // When Alexa captures one of these as the {song} slot alongside a {musician} slot,
    // the user means "play music by <artist>" not "play a song titled 'music'".
    // JF-715: moved from PlaySongIntentHandler verbatim (the shared-home fold).
    internal static readonly HashSet<string> GenericMusicWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // English
        "music", "songs", "song", "track", "tracks", "tune", "tunes",
        // Italian
        "musica", "canzoni", "canzone", "brani", "brano", "pezzo", "traccia",
        // German
        "musik", "lieder", "lied", "titel", "song",
        // Spanish
        "música", "musica", "canciones", "canción", "cancion", "tema", "temas",
        // French
        "chansons", "chanson", "musique", "morceau", "titre", "titres",
        // Dutch
        "muziek", "liedjes", "liedje", "nummer", "nummers",
        // Portuguese
        "canções", "cancoes", "músicas", "musicas", "faixa", "faixas",
    };

    // JF-697: leading articles of every language the GenericMusicWords set covers
    // (en, it, de, es, fr, nl, pt). ASR delivers the carrier WITH its article
    // ("la musica di pink" -> song slot "la musica"), so the generic-word gate
    // must test the article-stripped form. Membership-test only: the probe never
    // feeds the song search, so a real song titled with an article ("La Vie En
    // Rose") still matches by title. Simple articles only by design: partitive
    // and contracted forms ("della musica", "de la musique") are a deliberate
    // scope cap, not yet observed in a captured slot.
    // Sibling tables, deliberately independent: ArtistSearch.ItalianLeadingArticles
    // (it-only, shapes the MUSICIAN search input), KeywordMatcher.StopWords
    // (per-locale tokenizer vocabulary; its any-locale union over-strips real
    // titles, and no existing helper covers the l'/un' elisions), and this
    // class's own SongCarrierPhrases (carrier+NOUN phrases with a trailing
    // space, which miss the no-trailing-space slot shape this table covers).
    // JF-715: moved from PlaySongIntentHandler verbatim (the shared-home fold).
    private static readonly string[] GenericMusicLeadingArticles = new[]
    {
        // Italian
        "il", "lo", "la", "i", "gli", "le", "un", "una",
        // English
        "the", "a", "an",
        // German
        "der", "die", "das", "den", "dem", "ein", "eine",
        // Spanish
        "el", "los", "las",
        // French
        "le", "les", "une",
        // Portuguese
        "o", "os", "as", "um", "uma",
        // Dutch
        "de", "het", "een",
    };

    /// <summary>
    /// JF-697 membership test for the generic-music-word fallback gate: true when
    /// the song query is a generic music word either bare or after stripping one
    /// leading article of the covered languages ("la musica" -> "musica"), OR
    /// when it is one of the observed whole-phrase fills whose substance is the
    /// generic music word (the JF-917 wrapper residues "on music"/"put on music"
    /// and the JF-962 hallucinated entity "give me music"; matched whole, never
    /// by derivation). The song search itself keeps the raw slot value.
    /// JF-715: moved from PlaySongIntentHandler and made PRIVATE: every caller
    /// now goes through <see cref="IsGenericSongConstraint"/> (the ONE raw-slot
    /// probe), so the membership level and the normalization level cannot
    /// diverge (simplify round: PlaySong's generic-word bypass used to re-derive
    /// the probe on its own normalized local, a second hand-synced derivation).
    /// </summary>
    private static bool IsGenericMusicQuery(string songQuery)
    {
        // When no article was stripped the probe returns the input unchanged, so
        // this single Contains covers the bare-word case too.
        if (GenericMusicWords.Contains(StripGenericMusicLeadingArticle(songQuery)))
        {
            return true;
        }

        // JF-917 (2026-10-21): the OBSERVED whole-phrase fills, matched as
        // whole phrases. The one-shot wrapper's invocation consumption eats the
        // verb of "put on" and can leave the particle in the slot: "ask
        // jellyfin player to put on music by pink floyd" delivered song
        // "on music" (live simulate 2026-10-20; the handler answered the honest
        // not-found "couldn't find any songs with the name on music") and the
        // generic-word bypass never fired. WHOLE-PHRASE matching is the load-
        // bearing choice (code-review round 3 F1): stripping "on" generically
        // would swallow the "on <generic word>" TITLE class ("On Track" by
        // Tame Impala) into the artist bypass; the observed-evidence table
        // (the JF-697 doctrine) keeps every unobserved shape, including "on
        // some music"/"on the music" and the it "su" sibling ("metti su
        // musica di X"), on the normal song path until a live capture
        // condemns them. Membership-only: the song search keeps the raw value.
        // JF-962 (decision 1.i, 2026-11-25): the third capture (register on the
        // table below) came through a different failure path but is the same
        // observed-fill class: the AMAZON.MusicRecording catalog expanded the
        // generic "music" of "give me music by coldplay" into a real song
        // entity, so the bypass never fired and the handler answered the honest
        // not-found. A tokenized containment was REJECTED for this extension
        // for the same round-3-F1 reason: "track"/"song" are themselves generic
        // words, so containment would swallow the "On Track" title class and
        // any real title containing a generic word ("Sweet Music"); the
        // captured fill joins this table whole instead.
        string? trimmedFill = songQuery?.Trim();
        foreach (string fill in ObservedWholePhraseFills)
        {
            if (string.Equals(trimmedFill, fill, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // The observed whole-phrase fills whose substance is the generic music
    // word; new shapes join on first live capture, never by derivation.
    // Register of the three captures:
    // - "on music" / "put on music": the JF-917 wrapper residues; the NLU's
    //   fill boundary varies per call (simulate 2026-10-20; the e2e harness's
    //   delivery 2026-10-21, log corr 0109f99f; both with musician filled and
    //   the AlexaEntities phantom resolution on the song slot).
    // - "give me music": the JF-962 en-US hallucinated entity (census
    //   re-verification 2026-11-25, decision 1.i; the ER delivered the title
    //   casing "Give Me Music", matched case-insensitively here).
    //   Accepted loss (the JF-697 bare-word class, extended): a library song
    //   titled exactly "Give Me Music" can no longer play AS the song when a
    //   musician is named alongside it; the fill and that title are
    //   string-indistinguishable on this path, and the probed live capture
    //   outranks the hypothetical title.
    private static readonly string[] ObservedWholePhraseFills =
    {
        "on music",
        "put on music",
        "give me music",
    };

    /// <summary>
    /// Strips ONE leading space-separated article from the query; returns the
    /// input unchanged when no article is present (null/empty included, matching
    /// the null-safe HashSet.Contains this probe replaced). Safe against real
    /// titles by construction: the caller only consumes the result as a
    /// GenericMusicWords membership probe.
    /// JF-715: moved from PlaySongIntentHandler verbatim (the shared-home fold);
    /// private with its consumer since the fold.
    /// </summary>
    private static string StripGenericMusicLeadingArticle(string songQuery)
    {
        if (string.IsNullOrEmpty(songQuery))
        {
            return songQuery;
        }

        string trimmed = songQuery.TrimStart();
        int space = trimmed.IndexOf(' ');
        if (space > 0)
        {
            string first = trimmed[..space];
            foreach (string article in GenericMusicLeadingArticles)
            {
                if (string.Equals(first, article, StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed[(space + 1)..].Trim();
                }
            }
        }

        return songQuery;
    }

    /// <summary>
    /// Strips a leading song carrier phrase that the NLU's statistical fill
    /// bled into the slot value (the ONE single-cut CarrierPhrase primitive,
    /// JF-610; returns the ORIGINAL query on no cut, the stripped remainder on
    /// a cut, preemptive policy).
    /// JF-715: moved from PlaySongIntentHandler (which keeps consuming it for
    /// its own search-path normalization); the constraint-slot probe owns it
    /// here so the three song+musician sites cannot diverge on carrier-bleed
    /// generic shapes.
    /// </summary>
    internal static string StripSongCarrierPhrase(string query)
    {
        string trimmed = query.TrimStart();
        return CarrierPhrase.TryStripLeading(ref trimmed, SongCarrierPhrases) ? trimmed : query;
    }

    /// <summary>
    /// JF-876: true when the RAW slot value of a NON-music media slot (the
    /// movie slot; JF-882 extended the guard family to the book, series_name,
    /// and ER-resolved album slots, plus the free-text PlayVideo title's
    /// miss-tail) carries a LEADING song-carrier phrase ("il brano ",
    /// "la canzone ", "the song ", ...), with the carrier-stripped title in
    /// <paramref name="songQuery"/>. The ONE table is
    /// <see cref="StripSongCarrierPhrase"/>, the same carrier vocabulary
    /// PlaySong strips from its own slot, so the slots cannot disagree on what
    /// counts as a song ask. Leading-only, like the strip itself: a media
    /// title that merely CONTAINS a song noun ("Un brano che vale") is not a
    /// misroute signal. A fill that IS the bare noun, or strips to nothing, is
    /// not a song ask (the CarrierPhrase empty-cut refusal plus the empty
    /// guard here). Lives HERE next to the strip it wraps, per the JF-715
    /// home rationale: the one definition lives with the table, not in a
    /// handler other sites would reference cross-handler.
    /// </summary>
    /// <param name="rawSlotValue">The RAW slot value (pre-ER).</param>
    /// <param name="songQuery">The carrier-stripped song title when true.</param>
    /// <returns>True when the value is a song ask misrouted to the slot.</returns>
    internal static bool TryDetectSongCarrier(string? rawSlotValue, out string songQuery)
    {
        songQuery = string.Empty;
        string trimmed = rawSlotValue?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return false;
        }

        string stripped = StripSongCarrierPhrase(trimmed);
        if (stripped.Length == 0 || string.Equals(stripped, trimmed, StringComparison.Ordinal))
        {
            return false;
        }

        songQuery = stripped;
        return true;
    }

    /// <summary>
    /// JF-882: the ONE composed question of the song-carrier guard family:
    /// does the RAW fill of a foreign media slot carry a leading song carrier
    /// AND fail the whole-span escape? Folds
    /// <see cref="TryDetectSongCarrier"/> with
    /// <see cref="Util.SlotValueHelper.IsWholeSpanCanonicalFill"/> so the five
    /// guard sites cannot disagree on the pairing; each site still owns WHERE
    /// it asks (entry vs miss tail) and its extra policy legs (PlayAlbum's
    /// canonical gate, PlayEpisode's number stand-down, the free-text title's
    /// no-escape shape passing a null canonical).
    /// </summary>
    /// <param name="rawSlotValue">The RAW fill of the foreign slot.</param>
    /// <param name="canonicalValue">The canonical read for the same slot (null on the free-text shapes).</param>
    /// <param name="songQuery">The carrier-stripped song title when true.</param>
    /// <returns>True when the fill is a song ask misrouted to the foreign slot.</returns>
    internal static bool IsSongCarrierMisroute(string? rawSlotValue, string? canonicalValue, out string songQuery)
        => TryDetectSongCarrier(rawSlotValue, out songQuery)
           && !Util.SlotValueHelper.IsWholeSpanCanonicalFill(rawSlotValue, canonicalValue);

    /// <summary>
    /// JF-882: the ONE delegation-request builder of the song-carrier guard
    /// family (the JF-876 F2 contract, stated once here instead of per site):
    /// the request a misrouted song ask is handed to the PlaySong handler with
    /// carries the RAW foreign fill as the song slot, never the
    /// carrier-stripped title, because PlaySong owns the ONE strip on its own
    /// slot and the delegated search must run exactly one cut deep like the
    /// direct path (passing the stripped title would cut «il brano canzone del
    /// sole» twice, to «del sole»). The synthesized request rides the source's
    /// RequestId and Locale (the <see cref="Util.IntentRequestSynthesis"/>
    /// contract). A foreign slot the misrouted ask ALSO filled (PlayAlbum's
    /// musician, the "il brano X di Y" steal shape) rides along so the
    /// delegated search keeps the scoping the correctly-routed ask would have
    /// had (code-review round 2). Each guard site keeps its own firing policy
    /// and only the mechanical tail lives here.
    /// </summary>
    /// <param name="source">The misrouted request (its RequestId and Locale ride the synthesis).</param>
    /// <param name="rawSlotFill">The RAW fill of the foreign slot.</param>
    /// <param name="musicianSlotFill">The RAW fill of the request's musician slot, when the foreign intent carries one that is filled.</param>
    /// <returns>The PlaySong intent request to dispatch.</returns>
    internal static IntentRequest BuildSongDelegation(IntentRequest source, string rawSlotFill, string? musicianSlotFill = null)
        => Util.IntentRequestSynthesis.Synthesize(
            IntentNames.PlaySong,
            source.RequestId,
            source.Locale,
            musicianSlotFill is null
                ? new[] { (IntentNames.Slots.Song, rawSlotFill) }
                : new[] { (IntentNames.Slots.Song, rawSlotFill), (IntentNames.Slots.Musician, musicianSlotFill) });

    /// <summary>
    /// JF-715: the ONE constraint-slot normalization for the song+musician gate
    /// sites: true when the RAW song slot value normalizes to a generic music
    /// word, via the full pipeline (carrier-phrase strip, katakana
    /// romanization, then the article-stripping membership probe). The three
    /// sites (PlaySong, AddToQueue, PlayNext) historically probed diverging
    /// values (PlaySong its carrier-stripped/romanized local, the twins the raw
    /// slot; no reachable divergence existed only because the table is
    /// Latin-only and the article probe covered both forms); the pipeline lives
    /// HERE so a future generic word whose stripped form differs cannot fork
    /// the probe per site. The pipeline is also idempotent on an
    /// already-normalized value (PlaySong's bypass probes its raw slot through
    /// it; the strip and romanize steps are identity on Latin), so every
    /// consumer reads the ONE derivation. Membership-test only: the song
    /// searches keep the values they always consumed.
    /// </summary>
    /// <summary>
    /// JF-715 rework (F2, review round): the has-constraint sentinel. The guard
    /// here and the probe's own entry read the SAME IsNullOrWhiteSpace policy;
    /// the doc comments name whitespace explicitly so a future editor
    /// tightening one spot (e.g. to IsNullOrEmpty) sees the other and the F2
    /// pin as the backstop.
    /// </summary>

    /// <param name="rawSongSlot">The RAW song slot value (pre-normalization).</param>
    /// <returns>True when the slot carries no song constraint worth preserving
    /// (a generic music word after article strip, or an observed whole-phrase
    /// fill whose substance is the generic word; see
    /// <see cref="IsGenericMusicQuery"/>).</returns>
    internal static bool IsGenericSongConstraint(string? rawSongSlot)
    {
        if (string.IsNullOrWhiteSpace(rawSongSlot))
        {
            return false;
        }

        string normalized = KatakanaRomanizer.Romanize(StripSongCarrierPhrase(rawSongSlot));

        // A slot whose entire value was carrier bleed normalizes to nothing: the
        // constraint is generic by construction (gate-marker rework F1; today's
        // CarrierPhrase refuses empty cuts so this cannot fire, the guard pins
        // the class against a future strip that could produce one). Trailing-
        // space carrier forms ("la canzone ") ride the article path below and
        // stay generic, the twins' pre-fold behavior.
        return normalized.Length == 0 || IsGenericMusicQuery(normalized);
    }

    /// <summary>
    /// The gate's outcome: the ask to return verbatim when the ambiguity is REAL
    /// (two or more distinct library artists), otherwise the SINGLE library
    /// artist the ER ambiguity collapsed to (the one real match among stale
    /// catalog candidates), or null on every closed-gate leg. <see cref="Pool"/>
    /// carries the pinned view's artist list whenever the gate fetched it, so a
    /// caller with its own pool cache can seed it instead of re-materializing.
    /// </summary>
    internal readonly record struct ErArtistArbitration(
        SkillResponse? Ask,
        BaseItem? ResolvedArtist,
        IReadOnlyList<BaseItem>? Pool);

    /// <summary>
    /// Arbitrate a multi-value ER match on the musician slot
    /// (<see cref="IntentNames.Slots.Musician"/>): return the yes/no multi-artist
    /// ask when the ER ambiguity is REAL in the user's library (at least two
    /// distinct library artists exactly named by the ER candidates); the ask's
    /// match order is the ER rank order, so "yes" keeps Amazon's rank-#1 ARTIST
    /// and "no" explores the alternative. When the list collapses to exactly ONE
    /// library artist (the other values are stale catalog entries), return that
    /// artist: it is proven library evidence and outranks a search driven by the
    /// stale rank-#1 canonical, which today answers not-found with the survivor
    /// sitting resolved. JF-884: the gate runs on the single-value shape too and
    /// the resolution dedupes by RESOLVED ARTIST ID across the exact and the
    /// phonetic layers, so a variant canonical ("P!nk floyd") whose resolves
    /// collapse to one library artist plays that artist instead of prompting.
    /// JF-885: the two-or-more ask is SKIPPED when Amazon's rank-1 is the
    /// dominant match of the slot rendition (the JF-420 auto-select margin over
    /// the best other resolved artist; see
    /// <see cref="TryResolveDominantRank1Artist"/>) and rank-1's artist plays
    /// instead, carried on the same survivor adoption the callers already own.
    /// All closed-gate legs (no ER values, no ready index, zero resolves) return
    /// the default struct (zero resolves carries the pool): the caller proceeds
    /// on its existing single-value path byte-identically.
    /// </summary>
    /// <param name="request">The intent request carrying the slot's entity resolution.</param>
    /// <param name="user">The plugin user (library scope resolution).</param>
    /// <param name="artistIndex">The handler's artist index: a live index or an
    /// already-pinned view (capture is idempotent, JF-448), so a caller that pinned
    /// for its own search chain hands the same view down; null or not ready closes the gate.</param>
    /// <param name="libraryManager">The library manager (scope resolution).</param>
    /// <param name="logger">The handler's logger (the gate logs every leg, JF-690's observability).</param>
    /// <param name="locale">The request locale (the ask's strings).</param>
    /// <param name="rawConstraintSlot">JF-715: the RAW song slot value. Non-empty
    /// (IsNullOrWhiteSpace, the same guard the probe's own entry applies) enables
    /// the constraint restriction the three song+musician sites share: the gate
    /// opens only when the slot normalizes to a generic music word
    /// (<see cref="IsGenericSongConstraint"/> owns the normalization), because
    /// with a REAL title in hand the confirm leg cannot preserve the requested
    /// song and the title keeps driving today's rank-#1 scoped search. Null,
    /// empty, or whitespace (the default and the degenerate `slot ?? ""` caller
    /// shape) runs the gate unrestricted, since an empty slot carries no song
    /// constraint worth preserving and closing the gate on it would strand
    /// multi-value musician requests (gate-marker rework F2: the sentinel
    /// conflated null with empty, permanently closing the gate for such
    /// callers).</param>
    /// <returns>The arbitration outcome (see summary).</returns>
    internal static ErArtistArbitration TryArbitrate(
        IntentRequest request,
        Entities.User user,
        IArtistIndex? artistIndex,
        ILibraryManager libraryManager,
        ILogger logger,
        string locale,
        string? rawConstraintSlot = null,
        Context? context = null)
    {
        if (!string.IsNullOrWhiteSpace(rawConstraintSlot) && !IsGenericSongConstraint(rawConstraintSlot))
        {
            return default;
        }

        IReadOnlyList<string> candidates = SlotValueHelper.GetCanonicalValues(request, IntentNames.Slots.Musician);
        if (candidates.Count == 0)
        {
            return default;
        }

        IArtistIndex? pinned = artistIndex?.IsReady == true ? artistIndex.Pin() : null;
        if (pinned == null)
        {
            logger.LogDebug(
                "MultiValueEr: {Count} ER values on the musician slot but no ready artist index; Amazon's top rank arbitrates (JF-690 cold path)",
                candidates.Count);
            return default;
        }

        Guid[]? topParentIds = LibraryFilter.ResolveForUser(user, libraryManager, logger);
        IReadOnlyList<BaseItem> pool = pinned.GetArtists(topParentIds);

        // JF-884: the resolution is ID-based across the exact AND the fuzzy
        // layer, and the gate runs on the single-value shape too (a variant
        // canonical resolving to the one library artist auto-plays it; the
        // full contract lives on ArtistSearch.ResolveErCandidates). The bar is
        // the decision-point idiom, not the recall floor: a resolve here can
        // auto-play with every downstream string gate stood down.
        int erThreshold = FuzzyMatcher.GetEffectiveThreshold(user, ArtistSearch.ErVariantResolutionThreshold);
        List<BaseItem> resolved = ArtistSearch.ResolveErCandidates(candidates, pool, pinned, erThreshold);
        if (resolved.Count == 1)
        {
            if (candidates.Count > 1)
            {
                logger.LogInformation(
                    "MultiValueEr: {Count} ER values on the musician slot collapse to the single library artist '{Artist}'; playing it (JF-690)",
                    candidates.Count, resolved[0].Name);
            }
            else
            {
                // The single-value leg is the ordinary catalog-resolved play;
                // Information would fire on every such request.
                logger.LogDebug(
                    "MultiValueEr: the ER canonical on the musician slot resolves to the single library artist '{Artist}'; playing it (JF-884)",
                    resolved[0].Name);
            }

            return new ErArtistArbitration(null, resolved[0], pool);
        }

        if (resolved.Count < 2)
        {
            logger.LogDebug(
                "MultiValueEr: {Count} ER values on the musician slot resolve to no library artist; proceeding on the single-value path (JF-690; viewId={ViewId}, poolId={PoolId})",
                candidates.Count,
                RuntimeHelpers.GetHashCode(pinned),
                RuntimeHelpers.GetHashCode(pool));
            return new ErArtistArbitration(null, null, pool);
        }

        // JF-885: before the ask, the rank-1 dominance bypass. Two library
        // artists is only worth a prompt when the rendition leaves them
        // genuinely tied; when rank-1 is what the user asked for, the tail is
        // coincidental token overlap ("pink floyd" also matching King Floyd on
        // the shared "floyd") and the ask is noise (the live 2026-10-13 e2e
        // evidence behind this gate).
        string? rendition = SlotValueHelper.GetSlotValue(request, IntentNames.Slots.Musician);
        BaseItem? dominant = TryResolveDominantRank1Artist(
            candidates[0], resolved, rendition, pool, pinned, erThreshold);
        if (dominant != null)
        {
            logger.LogInformation(
                "MultiValueEr: ER returned {Count} values on the musician slot naming {Resolved} library artists, but rank-1 '{Artist}' dominates the rendition '{Rendition}'; playing it, no ask (JF-885)",
                candidates.Count, resolved.Count, dominant.Name, rendition);
            return new ErArtistArbitration(null, dominant, pool);
        }

        logger.LogInformation(
            "MultiValueEr: ER returned {Count} values on the musician slot naming {Resolved} library artists ({Names}); asking which to play (JF-690)",
            candidates.Count, resolved.Count, string.Join(", ", resolved.Select(a => a.Name)));
        var matches = resolved
            .Select(a => new DisambiguationHelper.MatchInfo { Id = a.Id.ToString(), Name = a.Name })
            .ToList();
        return new ErArtistArbitration(DisambiguationHelper.AskMultipleArtists(matches, locale, context), null, pool);
    }

    /// <summary>
    /// JF-885: the rank-1 dominance bypass of the two-or-more ask: the library
    /// artist Amazon's RANK-1 canonical resolves to, when the slot rendition is
    /// decisively an ask for it by the JF-420 MARGIN transplanted to the ER
    /// layer, or null when the resolved artists stay genuinely tied and the ask
    /// must fire. Every resolved artist's query-side name is scored against the
    /// rendition with the ONE matcher definition the resolver itself uses
    /// (<see cref="FuzzyMatcher.Score"/>); rank-1 must beat the best OTHER
    /// resolved artist (its own split-rivals included, which is why a variant
    /// canonical that resolves two near-equal artists still asks) by
    /// <see cref="ArtistFairComparison.ContainmentVsFullNameMargin"/>,
    /// the JF-420 constant referenced, not re-invented. The comparison fires
    /// AT the bar (&gt;=), not strictly above it: the live shape sits exactly
    /// ON the bar under both renditions ("P!nk floyd": Pink Floyd 90 vs King
    /// Floyd 70; "pink floyd": 100 vs 80, both margins exactly 20, measured
    /// 2026-10-13), so an above-only rule would leave the live ask in place.
    /// The pinned non-regressions hold with room to spare: the JF-684 shape
    /// ("pink": P!nk 75 vs Pink Floyd 90, margin -15) and the Pearl Jam
    /// collaboration family ("pearl jam": 100 vs 90, margin 10) both keep the
    /// ask. The raw-score comparison is deliberate: containment-shaped pairs
    /// ride the matcher's ContainmentScore shortcut (90), so a containment
    /// rival of rank-1 stays CLOSE on this scale and the ask survives it
    /// (the conservative side; fair-scaling the rival instead would auto-play
    /// rank-1 P!nk for the pinned JF-684 "pink" ask).
    /// <para>
    /// Two deliberate scoping decisions. Rank-1 EXACTNESS alone (the rendition
    /// equaling the rank-1 canonical) is NOT a bypass leg: the pinned Pearl Jam
    /// collaboration family ("pearl jam" IS rank-1 "Pearl Jam" exactly, with
    /// "Pearl Jam w" and "Mad Season &amp; Pearl Jam" at 90) must keep its
    /// ask, and an exact-equality fast path is structurally unable to tell
    /// that family from its own target shape; lifting this for a
    /// JF-420.1-at-the-ER-layer fast path is a tracked decision that must move
    /// the Pearl Jam pin first. And the stale-catalog guard (code-review
    /// round): the margin alone compares only the ER-RESOLVED artists, so the
    /// bypass additionally requires that NO library artist in the pool
    /// outscores rank-1 against the rendition (strictly), keeping the ask when
    /// the rendition demonstrably names an artist Amazon never matched.
    /// </para>
    /// Rank-1's artist is identified by resolving the rank-1 canonical in
    /// ISOLATION: the full resolution dedupes by id in candidate order, but a
    /// rank-1 canonical that resolves to nothing leaves resolved[0] belonging
    /// to a LOWER-ranked candidate, and a tail value's resolve must never ride
    /// the rank-1 banner (null returns, the ask names the first real artist).
    /// The isolated call is the same ONE resolver over the same pool, view, and
    /// threshold with the same empty seen-set the rank-1 candidate sees in the
    /// full call, so its first element is exactly the full call's resolved[0]
    /// whenever it exists.
    /// </summary>
    /// <param name="rank1Canonical">Amazon's rank-1 canonical value (the first ER value).</param>
    /// <param name="resolved">The gate's resolved library artists (2 or more).</param>
    /// <param name="rendition">The RAW musician slot value (what the user asked for); null/whitespace never bypasses.</param>
    /// <param name="pool">The gate's scoped artist pool (the isolated rank-1 resolve).</param>
    /// <param name="pinned">The pinned index view (query-side names for scoring).</param>
    /// <param name="threshold">The ER resolution bar the gate already computed.</param>
    /// <returns>The rank-1 artist when the rendition is decisively its ask; null to keep the ask.</returns>
    private static BaseItem? TryResolveDominantRank1Artist(
        string rank1Canonical,
        IReadOnlyList<BaseItem> resolved,
        string? rendition,
        IReadOnlyList<BaseItem> pool,
        IArtistIndex pinned,
        int threshold)
    {
        if (string.IsNullOrWhiteSpace(rendition))
        {
            return null;
        }

        // Like-for-like scoring (the JF-755 doctrine; code-review round 2): a
        // kana rendition must be romanized before scoring against the pool's
        // romaji query keys, or every artist scores ~0 (no script overlap) and
        // the margin is noise. The romanization idiom is the one SearchAsync
        // itself uses at entry. A leading article in the rendition is NOT
        // stripped: it lowers rank-1 and rivals equally, so the margin is
        // invariant to it (documented calibration note, not a defect).
        string scoredRendition = KatakanaRomanizer.ContainsKana(rendition)
            ? KatakanaRomanizer.Romanize(rendition)
            : rendition;

        List<BaseItem> rank1Resolves = ArtistSearch.ResolveErCandidates(
            new[] { rank1Canonical }, pool, pinned, threshold);
        if (rank1Resolves.Count == 0)
        {
            return null;
        }

        BaseItem rank1Artist = rank1Resolves[0];

        int rank1Score = FuzzyMatcher.Score(scoredRendition, ArtistSearch.QueryNameFor(pinned, rank1Artist));
        int bestOther = 0;
        foreach (BaseItem artist in resolved)
        {
            if (artist.Id.Equals(rank1Artist.Id))
            {
                continue;
            }

            bestOther = Math.Max(bestOther, FuzzyMatcher.Score(scoredRendition, ArtistSearch.QueryNameFor(pinned, artist)));
        }

        // The margin constant is the JF-420 auto-select margin REFERENCED, but
        // this comparison runs on RAW FuzzyMatcher.Score values while the
        // handler gate runs FairComparisonScore-scaled operands: the two sites
        // are deliberately NOT co-calibrated (fair-scaling the rival here would
        // auto-play P!nk for the pinned JF-684 "pink" ask); recalibrating
        // either site must reason about its own scale, not assume the other.
        if (rank1Score - bestOther < ArtistFairComparison.ContainmentVsFullNameMargin)
        {
            return null;
        }

        // Code-review round (JF-885), the stale-catalog guard: the margin is
        // computed over the ER-RESOLVED artists only, but the catalog can lag
        // the library (the weekly sync), so the rendition can name a library
        // artist Amazon never matched ("king floyd" with King Floyd in the
        // library but not the catalog, ER returning token-overlapping
        // canonicals). When an unresolved library artist outscores rank-1, the
        // rendition is NOT decisively rank-1's ask and the ask keeps today's
        // mismatch surfacing instead of silently playing the wrong artist.
        // Strictly greater: a tie is the live "P!nk floyd" shape (a
        // containment-exempt pool rival scoring the same 90), which must keep
        // bypassing; a 0-margin tie riding through is the accepted
        // string-indistinguishability cost (the JF-377 class), pinned by the
        // live-case tests. Bounded scan (code-review round 2): only pool
        // artists whose query name SHARES a token with the rendition can
        // outscore it, so the guard pays its Levenshtein calls on the
        // token-overlapping subset, not the whole pool.
        HashSet<string> renditionTokens = new(
            scoredRendition.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        foreach (BaseItem artist in pool)
        {
            if (artist.Id.Equals(rank1Artist.Id))
            {
                continue;
            }

            string queryName = ArtistSearch.QueryNameFor(pinned, artist);
            bool sharesToken = false;
            foreach (string token in queryName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (renditionTokens.Contains(token))
                {
                    sharesToken = true;
                    break;
                }
            }

            if (sharesToken && FuzzyMatcher.Score(scoredRendition, queryName) > rank1Score)
            {
                return null;
            }
        }

        return rank1Artist;
    }

    /// <summary>
    /// JF-876/JF-877: the movie leg of the multi-value ER gate, the resolver the
    /// PlayMovie path consumes (the JF-690 artist shape WITHOUT its index
    /// machinery: movies have no in-memory index, so the library is read
    /// directly, bounded per canonical by the request budget the handler's own
    /// search pays). PlayMovieIntent's MovieTitle catalog slot can ER-match
    /// SEVERAL canonical values when two movies share a first substantive word
    /// (PartialNameSynonyms widened to Movie in JF-874; live it-IT 2026-10-19:
    /// «il film gruffalò» returned ER_SUCCESS [«Il Gruffalò e la sua
    /// piccolina», «Il Gruffalò»], Amazon's rank-1 naming the SEQUEL), and the
    /// plain rank-1 read silently auto-plays one of them. Every canonical is
    /// an EXACT library name per the JF-659 contract, so each resolves through
    /// the handler's own query shape (SearchTerm pre-filter scoped by the
    /// user's library filter, Movie-only, then the shared exact-name predicate
    /// <see cref="ArtistSearch.IsExactNameMatch"/>, the ONE definition
    /// CrossMediaFallback's video candidates already share), DEDUPLICATED BY
    /// RESOLVED ITEM ID, in Amazon's rank order (the winner-first order the
    /// confirm leg's "yes" relies on). The list carries AT MOST
    /// <see cref="DisambiguationHelper.FirstMatchStateCap"/> movies (the
    /// consumer's ask-state cap; ranks past it are unreachable through the
    /// yes/no cycle by the JF-735 verdict, so resolving them would only pay
    /// discarded query budget). Deliberately NO fuzzy layer (unlike
    /// <see cref="ArtistSearch.ResolveErCandidates"/>): the movie catalog
    /// mints no phonetic-variant canonicals, and a near-miss canonical
    /// resolving here could auto-play a movie the user never named. The ask
    /// and collapse DECISIONS stay at the caller (the handler owns the
    /// response shaping); the movie leg always asks on two or more distinct
    /// movies, the artist JF-885 rank-1 dominance bypass is deliberately NOT
    /// ported (maintainer call 2026-10-19: the live evidence shows Amazon
    /// ranks the sequel first, a 2s confirm beats a wrong evening film).
    /// </summary>
    /// <param name="request">The intent request carrying the movie slot's ER.</param>
    /// <param name="user">The plugin user (library scope resolution).</param>
    /// <param name="jellyfinUser">The resolved Jellyfin user (the query's User scope).</param>
    /// <param name="libraryManager">The library manager (the exact-name lookups).</param>
    /// <param name="logger">The handler's logger (the gate logs its closed legs).</param>
    /// <param name="cancellationToken">Request cancellation token.</param>
    /// <returns>The distinct resolved movies in ER rank order (at most
    /// <see cref="DisambiguationHelper.FirstMatchStateCap"/>); EMPTY on every
    /// closed-gate leg (fewer than two ER values, or nothing resolves), so the
    /// caller keeps its existing single-value path byte-identically.</returns>
    internal static async Task<List<BaseItem>> ResolveErMovieCandidatesAsync(
        IntentRequest request,
        Entities.User user,
        Jellyfin.Database.Implementations.Entities.User jellyfinUser,
        ILibraryManager libraryManager,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> candidates = SlotValueHelper.GetCanonicalValues(request, IntentNames.Slots.Movie);
        if (candidates.Count < 2)
        {
            return new List<BaseItem>();
        }

        List<BaseItem> resolved = new();
        HashSet<Guid> seen = new();

        // ONE wall-clock budget across the whole loop, not a fresh
        // AlexaRequestTimeoutMs per canonical (simplify battery 2026-10-19: a
        // miss-heavy or all-stale canonical list could otherwise stack up to
        // N x 6s of retry budgets on the play hot path before the chain's own
        // query runs). Each canonical pays only the REMAINING budget (the
        // JF-576 remainder pattern); once spent, the loop stops, keeping
        // whatever resolved: an ask (>=2) or the collapse (==1) still serve,
        // and the zero-resolve tail degrades to the caller's chain.
        var gateDeadline = System.Diagnostics.Stopwatch.StartNew();
        foreach (string canonical in candidates)
        {
            if (gateDeadline.ElapsedMilliseconds >= RetryHelper.AlexaRequestTimeoutMs)
            {
                logger.LogDebug(
                    "MultiValueEr: movie gate budget exhausted after {Resolved} resolved of {Count} canonicals; proceeding with what resolved (JF-877)",
                    resolved.Count,
                    candidates.Count);
                break;
            }

            // The handler's own search shape, Movie-only (the MovieTitle catalog
            // type syncs movies). The canonical feeds the query VERBATIM: the
            // JF-659 no-romanization contract (a kana-named movie's canonical IS
            // kana and exact-self-matches its own name).
            var query = new InternalItemsQuery
            {
                User = jellyfinUser,
                Recursive = true,
                SearchTerm = canonical,
                IncludeItemTypes = new[] { BaseItemKind.Movie },
                DtoOptions = new DtoOptions(true)
            };
            LibraryFilter.ApplyLibraryFilter(query, user, libraryManager, logger);

            IReadOnlyList<BaseItem> hits = await RetryHelper.ExecuteWithRequestBudgetAsync(
                () => libraryManager.GetItemList(query),
                logger,
                "GetErMovieCandidates",
                timeoutMs: (int)Math.Max(0, RetryHelper.AlexaRequestTimeoutMs - gateDeadline.ElapsedMilliseconds),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            BaseItem? exact = hits.FirstOrDefault(v => ArtistSearch.IsExactNameMatch(canonical, v.Name));
            if (exact != null && seen.Add(exact.Id))
            {
                resolved.Add(exact);

                // The consumer's ask state caps at FirstMatchStateCap, and any
                // count >= 2 beyond the collapse questions asks identically
                // (code-review JF-877: every canonical past the cap is a
                // request-budgeted query the ask discards). Stopping here keeps
                // the user-observable legs byte-identical (the ask stores the
                // first cap candidates either way); the gate's WALL time is
                // owned by the deadline above, this break only trims paid
                // queries the ask would discard anyway.
                if (resolved.Count >= DisambiguationHelper.FirstMatchStateCap)
                {
                    break;
                }
            }
        }

        if (resolved.Count == 0)
        {
            logger.LogDebug(
                "MultiValueEr: {Count} ER values on the movie slot resolve to no library movie; proceeding on the single-value path (JF-877)",
                candidates.Count);
        }

        return resolved;
    }

    /// <summary>
    /// JF-715: the gate-consume composite's outcome for the three song+musician
    /// sites. <see cref="Terminal"/> is the response to return verbatim (the
    /// multi-artist ask, or the artist not-found when the fall-through search
    /// found nothing); a null Terminal always comes with at least one artist id
    /// in <see cref="ArtistIds"/> and the representative match's display name in
    /// <see cref="MatchedArtistName"/> (the collapse survivor, or the search's
    /// full result list whose first entry is the representative). JF-982 adds the
    /// ONE exception to that pairing: when the artist search found NOTHING and the
    /// joined-phrase title retry recovered the ask (the ASR split an English
    /// title onto the carrier, issue #51: song="up", musician="the bottom"), a
    /// null Terminal comes with EMPTY <see cref="ArtistIds"/>, a null
    /// <see cref="MatchedArtistName"/>, the retry's hits in
    /// <see cref="JoinedPhraseSongs"/>, and the romanized joined phrase in
    /// <see cref="JoinedPhraseQuery"/>. The caller then serves the songs through
    /// its own normal flow and adopts the joined phrase as the effective title
    /// ask (scoring and miss wording stay coherent with what actually matched).
    /// </summary>
    internal readonly record struct SongMusicianGateResult(
        SkillResponse? Terminal,
        List<Guid> ArtistIds,
        string? MatchedArtistName,
        List<BaseItem>? JoinedPhraseSongs = null,
        string? JoinedPhraseQuery = null);

    /// <summary>
    /// JF-715: the gate-consume composite the three song+musician sites share
    /// (PlaySong, AddToQueue, PlayNext; the ~30-line sequence the JF-702
    /// adoption took from one instance to three, differing only in the retry
    /// label that rides <paramref name="retryLabel"/>). One shape: probe the
    /// constraint slot (the RAW song value; the normalization lives here, see
    /// <see cref="IsGenericSongConstraint"/>), arbitrate the multi-value ER,
    /// return the ask when the ambiguity is real, adopt the collapse survivor,
    /// and otherwise run the fall-through artist search SEEDED WITH THE GATE'S
    /// POOL (the JF-715 SearchAsync threading: the zero-resolve leg's scoped
    /// pool is consumed instead of re-materialized), speaking the artist
    /// not-found when the search finds nothing. JF-982 (issue #51): that
    /// not-found terminal first runs ONE joined-phrase title retry (see
    /// <see cref="TryJoinedPhraseTitleRetry"/>, the JF-439 symmetric site), so
    /// an ASR slot split that put TITLE words in the musician slot is recovered
    /// before the Tell; a retry miss keeps the Tell byte-identically. The
    /// handler keeps only its adopt-vs-not-found tail (PlaySong's generic-word
    /// artist-play bypass, the twins' queue operations) plus serving the
    /// retry's songs through its own normal flow.
    /// <para>
    /// The composite pins the index ONCE at entry and hands the pinned view to
    /// both the gate and the search, so the gate's pool and the chain's phonetic
    /// codes resolve from ONE publish whatever the caller passes (a live index
    /// or an already-pinned view; Pin is idempotent, JF-448).
    /// </para>
    /// </summary>
    /// <param name="request">The intent request carrying the musician slot's ER.</param>
    /// <param name="user">The plugin user (thresholds, library scope).</param>
    /// <param name="artistIndex">The handler's artist index (live or pinned; the composite pins).</param>
    /// <param name="libraryManager">The library manager (scope resolution; also the retry channel's query target).</param>
    /// <param name="logger">The handler's logger.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="rawSongSlot">The RAW song slot value (the constraint probe normalizes it here).</param>
    /// <param name="searchMusician">The artist search query (the ER canonical when the slot resolved, the raw value otherwise; the JF-659 contract stays at the caller's slot read).</param>
    /// <param name="musicianSpeechValue">The musician value in the user's own words (the not-found speech; PlaySong passes its article-stripped local, the twins the raw slot). JF-982: this is also the value the joined-phrase title retry joins onto the song slot, because the retry reconstructs what the USER SAID, not what Amazon's catalog canonicalized.</param>
    /// <param name="retryLabel">The site's retry label for the fall-back database channel (the one axis the three sites differed on; the retry budget is the shared Alexa request budget every handler's RetryAsync passes).</param>
    /// <param name="cancellationToken">Request cancellation token.</param>
    /// <param name="context">The request context (the ask's strings).</param>
    /// <param name="songNgramIndex">JF-982: the site's song n-gram index, wiring the
    /// artist-miss joined-phrase title retry. Null (or a retry that misses) keeps
    /// today's artist-not-found Tell byte-identically, so any caller that does not
    /// wire it is unaffected.</param>
    /// <param name="phoneticSongSearchEnabled">JF-982: the site's
    /// PhoneticSongSearchEnabled flag, so the retry's phonetic stage honors the
    /// same config the no-musician leg's does (defaults to the config default,
    /// true; the three sites pass their config value explicitly).</param>
    /// <returns>The gate outcome (see <see cref="SongMusicianGateResult"/>).</returns>
    internal static async Task<SongMusicianGateResult> TryArbitrateOrSearchAsync(
        IntentRequest request,
        Entities.User user,
        IArtistIndex? artistIndex,
        ILibraryManager libraryManager,
        ILogger logger,
        string locale,
        string? rawSongSlot,
        string searchMusician,
        string musicianSpeechValue,
        string retryLabel,
        CancellationToken cancellationToken,
        Context? context = null,
        ISongNgramIndex? songNgramIndex = null,
        bool phoneticSongSearchEnabled = true)
    {
        // The structural one-publish guarantee (simplify round): pin here, not
        // at the callers, so a caller that passes the live index cannot split
        // the gate's pool from the search's phonetic codes on a mid-request
        // refresh. The UNGUARDED Pin shape (the PlayAlbum precedent, code-review
        // round): a warming index pins to a NOT-READY view, so the search's
        // JF-419.2 EnsureReady choke point still throws the warming Tell (a
        // null-on-not-ready conversion would silently route ungated callers to
        // the cold database chain), while the gate below closes on a not-ready
        // view exactly as on null.
        IArtistIndex? pinnedArtistIndex = artistIndex?.Pin();

        ErArtistArbitration arbitration = TryArbitrate(
            request, user, pinnedArtistIndex, libraryManager, logger, locale, rawSongSlot, context);
        if (arbitration.Ask != null)
        {
            return new SongMusicianGateResult(arbitration.Ask, new List<Guid>(), null);
        }

        if (arbitration.ResolvedArtist is { } survivor)
        {
            return new SongMusicianGateResult(null, new List<Guid> { survivor.Id }, survivor.Name);
        }

        logger.LogDebug("MultiValueEr: gate closed ({Label}), searching for artist filter='{Musician}'", retryLabel, searchMusician);
        IReadOnlyList<BaseItem> artists = await ArtistSearch.SearchAsync(
            searchMusician, user, libraryManager, pinnedArtistIndex, logger,
            (q, ct) => RetryHelper.ExecuteWithRequestBudgetAsync(
                () => libraryManager.GetItemList(q), logger, retryLabel, cancellationToken: ct),
            locale, cancellationToken,
            preloadedPool: arbitration.Pool).ConfigureAwait(false);

        logger.LogDebug("MultiValueEr: ({Label}) artist search returned {Count} results for '{Musician}'", retryLabel, artists.Count, searchMusician);

        if (artists.Count == 0)
        {
            logger.LogDebug("MultiValueEr: artist search returned no result for '{Musician}'", searchMusician);

            // JF-982 (issue #51): the artist-miss joined-phrase title retry, the
            // symmetric site of JF-439. When the ASR splits an English title onto
            // the locale's carrier (de-DE: "up from the bottom" arriving as
            // song="up", musician="the bottom"), the musician slot carries TITLE
            // words, not an artist: joining the two slots reconstructs the spoken
            // title (the tokenizer strips the carrier-class words on both locale
            // sides) and the song-index chain the no-musician leg already uses
            // finds the real track. A miss keeps today's Tell byte-identically
            // (NO fall-through to the song-only cascade: the smaller change, and
            // the miss wording stays the artist-not-found the user heard before).
            if (TryJoinedPhraseTitleRetry(
                    rawSongSlot, musicianSpeechValue, locale, user, libraryManager,
                    songNgramIndex, phoneticSongSearchEnabled, logger)
                is { } joined)
            {
                return new SongMusicianGateResult(
                    null, new List<Guid>(), null, joined.Songs, joined.Query);
            }

            return new SongMusicianGateResult(
                ResponseBuilder.Tell(ResponseStrings.Get("NotFoundSongByArtist", locale, musicianSpeechValue)),
                new List<Guid>(),
                null);
        }

        var artistIds = new List<Guid>(artists.Count);
        foreach (BaseItem artist in artists)
        {
            artistIds.Add(artist.Id);
        }

        return new SongMusicianGateResult(null, artistIds, artists[0].Name);
    }

    /// <summary>
    /// JF-982 (issue #51): the artist-miss joined-phrase title retry, run at the
    /// song composite's artist-not-found terminal BEFORE the Tell is answered.
    /// When the musician slot carries TITLE words (the ASR split an English title
    /// onto the locale's carrier: de-DE "up from the bottom" arriving as song="up",
    /// musician="the bottom"), the join of the two RAW slot values reconstructs
    /// the spoken title, and the retry consults the SAME song-index chain the
    /// no-musician leg uses (<see cref="SongIndexSearch.SearchWithPhoneticFallback"/>,
    /// the JF-440 one-definition chain: exact n-gram stage, then the phonetic
    /// stage behind the site's flag) with the SAME acceptance (the chain's own
    /// coverage gates plus the shared JF-654 kana bar; no new thresholds) and
    /// ONE addition (JF-992): a single hit must also clear the JF-508
    /// short-query full-coverage gate (see the skip-legs note below).
    /// <para>
    /// Join form: <c>StripSongCarrierPhrase(rawSongSlot) + " " +
    /// musicianSpeechValue</c>, then the no-musician leg's normalization chain
    /// (kana-origin capture pre-romanization, romanize, tokenize). No carrier
    /// word is inserted: stop-word stripping carries the join on both locale
    /// sides, verified for the live shape (KeywordMatcher.StopWords: "the" and
    /// "from"/"by" ride the ALWAYS-stripped English set of JF-384, so the de-DE
    /// join "up the bottom" and the en-US join "up by the bottom" both tokenize
    /// to {up, bottom}; a "von" left inside the musician value strips under the
    /// de set). The ER canonical is deliberately NOT joined: the retry
    /// reconstructs what the user SAID.
    /// </para>
    /// <para>
    /// Skip legs, all degrading to the existing Tell: no wired song index; a
    /// generic-word song constraint (<see cref="IsGenericSongConstraint"/>: the
    /// slot carries no title, so joining it would manufacture a title the user
    /// never spoke); a warming song index (caught per the JF-440 opportunistic-
    /// fallback contract: PlaySong's musician path gates only the artist index by
    /// design, so the retry must not surface a warming Tell there); an empty or
    /// stop-words-only join; no index hit; and (JF-992) a SINGLE hit that fails
    /// the JF-508 short-query full-coverage gate, the artist-word-only phonetic
    /// admission the sites' direct single-candidate serve would otherwise play.
    /// </para>
    /// </summary>
    /// <param name="rawSongSlot">The RAW song slot value (carrier-stripped here, the composite's own strip).</param>
    /// <param name="musicianSpeechValue">The musician value in the user's own words.</param>
    /// <param name="locale">The request locale (the tokenizer's stop-word set).</param>
    /// <param name="user">The plugin user (library scope resolution).</param>
    /// <param name="libraryManager">The library manager (scope resolution).</param>
    /// <param name="songNgramIndex">The site's song n-gram index; null disables the retry.</param>
    /// <param name="phoneticSongSearchEnabled">The site's PhoneticSongSearchEnabled flag.</param>
    /// <param name="logger">The handler's logger.</param>
    /// <returns>The recovered songs with the romanized joined phrase, or null to keep the Tell.</returns>
    private static (List<BaseItem> Songs, string Query)? TryJoinedPhraseTitleRetry(
        string? rawSongSlot,
        string musicianSpeechValue,
        string locale,
        Entities.User user,
        ILibraryManager libraryManager,
        ISongNgramIndex? songNgramIndex,
        bool phoneticSongSearchEnabled,
        ILogger logger)
    {
        if (songNgramIndex == null
            || string.IsNullOrWhiteSpace(rawSongSlot)
            || string.IsNullOrWhiteSpace(musicianSpeechValue)
            || IsGenericSongConstraint(rawSongSlot))
        {
            return null;
        }

        // The no-musician leg's normalization chain, mirrored exactly: the
        // composite's own carrier strip on the song side, the kana-origin flag
        // captured on the joined phrase BEFORE romanization erases the script
        // evidence, then romanize and tokenize.
        string joined = StripSongCarrierPhrase(rawSongSlot).Trim() + " " + musicianSpeechValue.Trim();
        bool kanaOrigin = ArtistSearch.IsKanaOriginQuery(null, joined);
        string romanized = KatakanaRomanizer.Romanize(joined);

        string[] keywordTokens = KeywordMatcher.Tokenize(romanized, locale);
        if (keywordTokens.Length == 0)
        {
            return null;
        }

        Guid[]? topParentIds = LibraryFilter.ResolveForUser(user, libraryManager, logger);

        List<(BaseItem Item, double Score)> scored;
        try
        {
            scored = songNgramIndex.SearchWithPhoneticFallback(
                keywordTokens, locale, topParentIds, phoneticSongSearchEnabled);
        }
        catch (Exceptions.SkillWarmingUpException)
        {
            logger.LogDebug(
                "MultiValueEr: joined-phrase title retry skipped for '{Query}': song index warming (JF-982)",
                romanized);
            return null;
        }

        // The shared JF-654 kana bar, the same acceptance leg the no-musician
        // index fallback applies to its hits.
        scored = SongIndexSearch.ApplyKanaOriginBar(scored, romanized, kanaOrigin);
        if (scored.Count == 0)
        {
            return null;
        }

        // JF-992 (Fable R5): a SINGLE retry hit must pass the JF-508 short-query
        // full-coverage gate. The join is a MANUFACTURED query (the title words
        // plus an absent artist's name), and the phonetic stage's 50% coverage
        // admission lets a candidate in on the ARTIST WORD ALONE (the pinned
        // shape: song "karma" + musician "bodom" admitting "Bodom After
        // Midnight"). The sites cannot catch it themselves: every site tail
        // serves a single candidate DIRECTLY, and HandleFuzzyMiss's JF-508 gate
        // only guards the multi-candidate disambiguation shape. Requiring the
        // joined tokens to be fully covered (KeywordMatcher.HasFullKeywordCoverage,
        // the ONE definition the sites' auto-accepts use) makes the retry STRICTER
        // than the no-musician leg it mirrors (that leg still direct-serves a
        // single 50%-coverage phonetic hit for a query the user actually spoke):
        // the accepted cost is that a single accent-drifted phonetic recovery
        // whose spelling differs beyond diacritics ("cup" vs "Koop", phonetic
        // equality is NOT coverage per the JF-526 doctrine) now degrades to the
        // artist-not-found Tell, while a multi-hit list still flows to the site's
        // ask, where the JF-508 gate sees the adopted joined query (pinned at all
        // three sites). 3+ token joins stay ungated, the short-query boundary
        // every JF-508 site carries (pinned). Residual, tracked as JF-993: a
        // multi-hit list whose non-covering survivor stands alone after PlaySong's
        // JF-921 playable filter collapses the list is still served directly
        // there, the pre-existing post-filter single-serve shape every PlaySong
        // source shares.
        if (scored.Count == 1
            && !KeywordMatcher.HasFullKeywordCoverage(keywordTokens, scored[0].Item.Name, locale))
        {
            logger.LogDebug(
                "MultiValueEr: joined-phrase title retry refused for '{Query}': single hit '{Song}' does not cover the joined tokens (JF-992)",
                romanized, scored[0].Item.Name);
            return null;
        }

        logger.LogInformation(
            "MultiValueEr: artist miss recovered by the joined-phrase title retry: '{Query}' matched {Count} song(s) (JF-982)",
            romanized, scored.Count);
        return (scored.Select(s => s.Item).ToList(), romanized);
    }

    /// <summary>
    /// JF-742: the ARTIST-ONLY gate-consume composite's outcome. <see cref="Ask"/>
    /// is the response to return verbatim (the real multi-artist ask) and is
    /// terminal: no other field is read on that leg. <see cref="Artists"/> is the
    /// collapse survivor as a single-element list, or the fall-through search's
    /// full result list (possibly empty; every artist caller owns a DIFFERENT
    /// not-found tail, unlike the song composite's shared NotFoundSongByArtist
    /// terminal). <see cref="Pool"/> carries the gate's scoped fetch so a caller
    /// with its own pool cache (PlayArtistSongs' JF-420/JF-652 gates) seeds it
    /// instead of re-materializing; null on every closed-gate and skipped-gate
    /// leg. <see cref="PinnedIndex"/> is the ONE pinned view the gate and the
    /// search read, returned because PlayArtistSongs' post-search gates consume
    /// it (the song composite pins internally and returns no view, the first
    /// counterweight that kept these sites off it). <see cref="ErSurvivorAdopted"/>
    /// is true exactly when the gate ADOPTED the single artist the ER candidates
    /// resolved to (<see cref="Artists"/> is then that one-element survivor list):
    /// the caller's JF-377/JF-420 string gates are query-shape heuristics, and a
    /// canonical the ER resolution collapsed to a single library artist is the
    /// stronger exactness evidence (the JF-420.1 principle), so the handler
    /// treats the canonical as exact and skips them.
    /// </summary>
    internal readonly record struct ArtistGateSearchResult(
        SkillResponse? Ask,
        IReadOnlyList<BaseItem> Artists,
        IReadOnlyList<BaseItem>? Pool,
        IArtistIndex? PinnedIndex,
        bool ErSurvivorAdopted = false);

    /// <summary>
    /// JF-742: the ARTIST-ONLY sibling of <see cref="TryArbitrateOrSearchAsync"/>,
    /// folding the "pin view, TryArbitrate, ask-return, survivor-adopt, else
    /// SearchAsync(preloadedPool: pool)" sequence JF-715/JF-734 threaded at four
    /// hand-synced sites (a fifth consumer, PlayAlbumIntentHandler, is the
    /// DOCUMENTED non-fold: its arbitration is conditional on the empty-album
    /// branch, feeds matchedArtist/flag locals, and its search sits in a separate
    /// JF-492-fallback block, so the sequence there is interleaved, not copied).
    /// The sibling exists because the song composite structurally cannot host
    /// these sites (the JF-734 reviews' counterweights): it returns no pinned view
    /// while PlayArtistSongs needs one post-search; it hardcodes the default
    /// policy axes while PlayArtistSongs passes mode/asr/parallelDbTiers; it
    /// collapses results to ids plus one name while the artist handlers judge on
    /// IReadOnlyList&lt;BaseItem&gt;; it speaks the shared NotFoundSongByArtist
    /// terminal while each artist site owns a different tail. This composite
    /// therefore takes the policy axes as parameters, returns the pinned view and
    /// the full item list, and leaves every terminal tail and the survivor
    /// ADOPTION shape at the caller: the caller switches on the outcome (Ask to
    /// return it, Artists to adopt/judge, empty to run its own not-found).
    /// <para>
    /// Like the song composite, this pins ONCE at entry (the UNGUARDED
    /// <see cref="ArtistIndexExtensions.Pin"/>, idempotent on a caller-pinned
    /// view) and hands the view to both the gate and the search, so the pool and
    /// the phonetic codes resolve from ONE publish. The unguarded shape preserves
    /// the JF-419.2 warming choke at handlers whose entry gate covers only the
    /// song index (FindSong: a warming artist index pins to a NOT-READY view and
    /// SearchAsync's EnsureReady still throws, pinned by
    /// FindSong_MusicianLeg_ArtistIndexWarming_ThrowsAtTheChokePoint). On a
    /// DISABLED index the unguarded pin yields an empty-snapshot not-ready view,
    /// which is EQUIVALENT to the pre-fold null for every consumer at the sites
    /// that pass the live index (FindSong's legs, QueryArtistLibrary: SearchAsync
    /// takes the database branch on a not-ready view exactly as on null, and
    /// neither site reads the view post-search). One caller is NOT equivalent and
    /// therefore keeps the caller-pins-first GUARDED shape, handing its view in
    /// (PlayArtistSongs, the JF-742 code-review F1 catch): its Fast-mode best
    /// pick passes the view to SearchService.FuzzyMatchPhonetic, whose null
    /// branch runs the PLAIN matcher overload (early-return at the first
    /// ContainmentScore hit) while a not-ready view runs the phonetic overload
    /// (full scan for a winner above the phonetic floor), so null and an
    /// empty-snapshot view can pick DIFFERENT artists among multi database hits.
    /// </para>
    /// </summary>
    /// <param name="request">The intent request carrying the musician slot's ER.</param>
    /// <param name="user">The plugin user (thresholds, library scope).</param>
    /// <param name="artistIndex">The handler's artist index (live or already-pinned; the composite pins, idempotently on a view).</param>
    /// <param name="libraryManager">The library manager (scope resolution; also the retry channel's query target).</param>
    /// <param name="logger">The handler's logger.</param>
    /// <param name="locale">The request locale.</param>
    /// <param name="searchMusician">The artist search query (the ER canonical when the slot resolved, the raw value otherwise; the JF-659 contract stays at the caller's slot read).</param>
    /// <param name="arbitrate">REQUIRED (no default, the fail-open guard the JF-742 code-review F4 finding added): whether the ER-resolution gate runs at all. JF-884 widened the gate from multi-value-only to the single-value shape too (a VARIANT canonical resolving to one library artist plays it), so "runs" now also means it can ADOPT on single-value slots. The artist sites close it STRUCTURALLY, not through the generic-word probe: FindSong's first turn runs the gate only when the keywords slot is EMPTY (ANY non-empty keywords are in-hand content, a generic word included, a stricter predicate than <see cref="IsGenericSongConstraint"/>'s), and its AwaitingArtist leg only when the musician slot supplied the input (the transcript leg has no slot ER). PlayArtistSongs and QueryArtistLibrary pass true (their only content input IS the musician slot). A future site with in-hand content the ask cannot preserve MUST pass false explicitly; the required parameter makes that decision un-skippable.</param>
    /// <param name="mode">The caller's search-response policy (Fast skips recall tiers; Thorough runs the full chain).</param>
    /// <param name="asrCompoundWordFixEnabled">Whether the DB tier 1 retries ASR compound-word variants (Thorough only).</param>
    /// <param name="parallelDbTiers">Whether the Thorough DB tiers 2-4 run as Task.WhenAll (PlayArtistSongs' Fast/Thorough/Parallel caller; the other sites keep the sequential default).</param>
    /// <param name="cancellationToken">Request cancellation token.</param>
    /// <returns>The gate outcome (see <see cref="ArtistGateSearchResult"/>).</returns>
    internal static async Task<ArtistGateSearchResult> TryArbitrateOrSearchArtistsAsync(
        IntentRequest request,
        Entities.User user,
        IArtistIndex? artistIndex,
        ILibraryManager libraryManager,
        ILogger logger,
        string locale,
        string searchMusician,
        bool arbitrate,
        SearchResponseMode mode = SearchResponseMode.Thorough,
        bool asrCompoundWordFixEnabled = false,
        bool parallelDbTiers = false,
        Context? context = null,
        CancellationToken cancellationToken = default)
    {
        // The structural one-publish guarantee, same as the song composite: pin
        // here so the gate's pool and the search's phonetic codes cannot split on
        // a mid-request refresh; UNGUARDED (the class doc records the
        // warming-choke, disabled-index, and caller-pins-first consequences per
        // handler shape).
        IArtistIndex? pinnedArtistIndex = artistIndex?.Pin();

        var arbitration = default(ErArtistArbitration);
        if (arbitrate)
        {
            arbitration = TryArbitrate(
                request, user, pinnedArtistIndex, libraryManager, logger, locale, context: context);
            if (arbitration.Ask != null)
            {
                return new ArtistGateSearchResult(arbitration.Ask, Array.Empty<BaseItem>(), null, pinnedArtistIndex);
            }

            if (arbitration.ResolvedArtist is { } survivor)
            {
                // The survivor is adopted exactly the way every folded site did it
                // inline: a single-element artist list the caller's judgment gates
                // score like any search hit. The debug line carries the Id the
                // folded sites' per-leg collapse logs used to (JF-742 code-review
                // F3: the FindSong wrapper that owned it is gone; TryArbitrate's
                // Information line names the artist without it).
                logger.LogDebug("MultiValueEr: artist gate collapsed to the survivor '{Name}' (Id={Id})", survivor.Name, survivor.Id);
                return new ArtistGateSearchResult(
                    null, new List<BaseItem> { survivor }, arbitration.Pool, pinnedArtistIndex, ErSurvivorAdopted: true);
            }
        }

        // The fall-through search, SEEDED with the gate's pool when the gate ran
        // (the JF-715/JF-734 threading; null on every closed-gate and skipped-gate
        // leg keeps SearchAsync's internal fetch). All four folded sites shared
        // this exact retry channel and label, so it lives here once. closed = the
        // gate ran and found no survivor; skipped = arbitrate=false (FindSong's
        // legs that never run TryArbitrate).
        logger.LogDebug("MultiValueEr: artist gate {GateState}, searching for artist filter='{Musician}'", arbitrate ? "closed" : "skipped (arbitration off)", searchMusician);
        IReadOnlyList<BaseItem> artists = await ArtistSearch.SearchAsync(
            searchMusician, user, libraryManager, pinnedArtistIndex, logger,
            (q, ct) => RetryHelper.ExecuteWithRequestBudgetAsync(
                () => libraryManager.GetItemList(q), logger, "GetArtists", cancellationToken: ct),
            locale, cancellationToken,
            mode: mode,
            asrCompoundWordFixEnabled: asrCompoundWordFixEnabled,
            parallelDbTiers: parallelDbTiers,
            preloadedPool: arbitration.Pool).ConfigureAwait(false);

        logger.LogDebug("MultiValueEr: artist search returned {Count} results for '{Musician}'", artists.Count, searchMusician);

        return new ArtistGateSearchResult(null, artists, arbitration.Pool, pinnedArtistIndex);
    }
}
