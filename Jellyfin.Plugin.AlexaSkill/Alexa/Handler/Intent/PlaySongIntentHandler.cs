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
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for PlaySongIntent requests.
/// </summary>
public class PlaySongIntentHandler : BaseHandler
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IArtistIndex? _artistIndex;
    private readonly DeviceQueueManager? _queueManager;
    private readonly ISongNgramIndex? _songNgramIndex;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaySongIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="artistIndex">Optional in-memory artist index for fast search.</param>
    /// <param name="queueManager">Optional per-device queue manager for crash recovery.</param>
    /// <param name="songNgramIndex">Optional in-memory song n-gram index for the exact-miss title fallback (JF-383).</param>
    public PlaySongIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory,
        IArtistIndex? artistIndex = null,
        DeviceQueueManager? queueManager = null,
        ISongNgramIndex? songNgramIndex = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _artistIndex = artistIndex;
        _queueManager = queueManager;
        _songNgramIndex = songNgramIndex;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        // JF-940: this handler also serves PlayLibrarySongIntent, the JF-874
        // twin-intent shape (PlayVideo serves PlayMovieIntent the same way):
        // the carrier-noun NLU arm lands here and reads its LibrarySong slot.
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null
            && (string.Equals(intentRequest.Intent.Name, IntentNames.PlaySong, System.StringComparison.Ordinal)
                || string.Equals(intentRequest.Intent.Name, IntentNames.PlayLibrarySong, System.StringComparison.Ordinal));
    }

    /// <summary>
    /// Play a specific song by name, optionally filtered by artist.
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

        // JF-940: the twin intent's SongTitle-typed slot carries the same raw
        // spoken title as the free-text song slot (static custom types are
        // training guidelines, not constraints); read whichever slot the
        // arrival carries. No request substitution: the musician slot's ER
        // resolutions (catalog-wired JellyfinArtist in it-IT) survive intact.
        bool isLibrarySong = string.Equals(intentRequest.Intent.Name, IntentNames.PlayLibrarySong, System.StringComparison.Ordinal);
        string? songQuery = intentRequest.Intent.Slots?.TryGetValue(
            isLibrarySong ? IntentNames.Slots.LibrarySong : "song", out var songSlot) == true ? songSlot.Value : null;
        string? musicianQuery = intentRequest.Intent.Slots?.TryGetValue("musician", out var musicianSlot) == true ? musicianSlot.Value : null;
        // JF-659: the ER canonical feeds the artist search; musicianQuery keeps
        // driving the not-found speech (the JF-642 F-1 lesson; SlotValueHelper
        // owns the full contract).
        string? canonicalMusician = Util.SlotValueHelper.GetCanonicalValue(intentRequest, "musician");
        // JF-426: strip a leading Italian article Amazon failed to strip (see PlayArtistSongs).
        musicianQuery = musicianQuery is null ? null : Util.ArtistSearch.StripLeadingArticle(musicianQuery, locale);

        Logger.LogDebug("PlaySong: entered, locale={Locale}", locale);

        // Elicitation-trap cancel hatch; the shared leg and its rationale live in
        // BaseHandler.BuildCancelDuringOpenElicit (JF-550).
        if (BuildCancelDuringOpenElicit(intentRequest, locale, "PlaySong") is { } elicitCancel)
        {
            return elicitCancel;
        }

        // JF-419.3 per-path gates, both BEFORE the "searching" announcement: a
        // musician-scoped request resolves the artist first (targeted, bounded
        // queries) and never touches the song index, so it gates on the ARTIST
        // index like PlayArtistSongs; a title-only request's fast path IS the song
        // n-gram index, whose full-catalog cold window outlasts the artist's.
        if (!string.IsNullOrWhiteSpace(musicianQuery))
        {
            GuardIndexReady(_artistIndex);
        }
        else
        {
            GuardIndexReady(_songNgramIndex);
        }

        if (string.IsNullOrWhiteSpace(songQuery))
        {
            // Context-preserving elicit (JF-413): the next utterance fills the song
            // slot inside the PlaySongIntent dialog; PlaySongIntent is registered in
            // dialog.intents in all 17 locales (verified 2026-08-29).
            Logger.LogDebug("PlaySong: empty song slot, eliciting via Dialog.ElicitSlot");
            return BuildDialogElicitResponse(
                "ElicitSongName",
                locale,
                IntentNames.Slots.Song,
                IntentNames.PlaySong,
                Util.ElicitSlots.For(IntentNames.PlaySong));
        }

        // JF-467: primary-path music gate (shared contract on IfMediaTypeDisabled).
        // Placement here is forced by two constraints: the warming gate must stay
        // before the slot elicitation (enabled cold-start behavior is unchanged) and
        // the music gate must stay after it (empty-slot prompt precedence), so a
        // disabled+valid-slot request during the cold window can surface the warming
        // message once; once warm, the disabled response is immediate.
        SkillResponse? musicDisabled = IfMediaTypeDisabled(c => c.MusicEnabled, request);
        if (musicDisabled != null)
        {
            return musicDisabled;
        }

        // JF-715: the RAW slot value feeds the gate-consume composite below (its
        // constraint probe owns the normalization from the raw form); the local
        // songQuery keeps its own search-path normalization as before.
        string rawSongQuery = songQuery!;
        songQuery = MultiValueErDisambiguation.StripSongCarrierPhrase(songQuery);
        // JF-643: the song title feeds the SearchTerm index and the keyword-matcher
        // fallbacks below, both Latin-script; romanize the query once (a ja-JP title
        // slot arrives as katakana).
        // JF-654: the kana-origin flag is captured on the RAW song slot, BEFORE the
        // romanization erases the script evidence (the song slot is free-text: no ER
        // canonical ever rides it); it feeds the title-fallback kana bar below. The
        // PRIMARY SearchTerm path stays ungated: a server-side index match on a
        // romaji string is literal, not the fuzzy wrong-accept class the bar kills.
        bool kanaOrigin = Util.ArtistSearch.IsKanaOriginQuery(null, songQuery);
        // JF-871: the PRE-romanization query is what the fuzzy suggestion's decline
        // context stores (the kana flag's own capture point): the decline re-derives
        // kana-origin from it and romanizes it, reproducing this local exactly.
        string preRomanizedSongQuery = songQuery;
        songQuery = Util.KatakanaRomanizer.Romanize(songQuery);

        RunFireAndForget(SendProgressiveResponse(context, request, ResponseStrings.Get("SearchingMedia", locale)));

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        List<Guid> artistsIds = new List<Guid>();
        string? matchedArtistName = null;
        List<BaseItem>? gateJoinedSongs = null;
        if (!string.IsNullOrWhiteSpace(musicianQuery))
        {
            // JF-715: the gate-consume composite shared by the three song+musician
            // sites (PlaySong + the AddToQueue/PlayNext twins; full contract on
            // TryArbitrateOrSearchAsync). Site-specific tail kept HERE: the
            // generic-word artist-play bypass below, which consumes the same
            // resolved artist. JF-982: the site's song index wires the composite's
            // artist-miss joined-phrase title retry (the song+musician twin of
            // the n-gram fallback the no-musician leg below already runs).
            var (gateTerminal, gateArtistIds, gateArtistName, joinedSongs, joinedQuery) = await MultiValueErDisambiguation.TryArbitrateOrSearchAsync(
                intentRequest, user, _artistIndex, _libraryManager, Logger, locale,
                rawSongQuery,
                canonicalMusician ?? musicianQuery,
                musicianQuery,
                "GetArtists",
                cancellationToken,
                context: context,
                songNgramIndex: _songNgramIndex,
                phoneticSongSearchEnabled: _config.PhoneticSongSearchEnabled).ConfigureAwait(false);
            if (gateTerminal != null)
            {
                return gateTerminal;
            }

            artistsIds = gateArtistIds;
            matchedArtistName = gateArtistName;
            if (joinedSongs != null)
            {
                // JF-982: the artist miss recovered the title through the joined-
                // phrase retry; the composite's romanized join becomes the
                // effective title ask so the fuzzy scoring, miss wording, and
                // cascade below cohere with what actually matched. The locals
                // captured on the song fragment (kanaOrigin,
                // preRomanizedSongQuery) keep their values: every reader sits on
                // a leg this path skips (the fallback block, the decline context)
                // except the cascade edge an all-blocked retry hit list reaches,
                // where a Latin fragment plus a kana musician leaves the kana bar
                // disarmed; that ultra-rare edge degrades to the pre-JF-982
                // not-found behavior class, never a wrong play.
                gateJoinedSongs = joinedSongs;
                songQuery = joinedQuery!;
            }
        }

        // When the song query is a generic word like "musica"/"music" and we have
        // a valid artist, skip the song search and go straight to artist playback.
        // This avoids 1-4 wasted DB queries searching for a literal "music" song.
        // JF-697: the article probe does NOT feed the song search below, which
        // runs the pre-gate value (carrier-stripped, romanized slot) so
        // article-titled real songs still match by title.
        // JF-715: the ONE raw-slot probe (the composite's constraint probe;
        // idempotent on the raw value, so no second derivation here).
        if (MultiValueErDisambiguation.IsGenericSongConstraint(rawSongQuery)
            && !string.IsNullOrWhiteSpace(musicianQuery) && artistsIds.Count > 0)
        {
            Logger.LogInformation(
                "PlaySong: song slot '{SongQuery}' is a generic music word, playing artist songs for '{Artist}'",
                songQuery, matchedArtistName);
            return await PlayArtistSongsFallback(
                artistsIds[0], matchedArtistName!, jellyfinUser!, user, session, context, locale, cancellationToken).ConfigureAwait(false);
        }

        // JF-982: a joined-phrase retry hit IS the search result (the composite
        // already ran the no-musician leg's index chain on the joined phrase);
        // the artist-scoped SearchTerm query below stays the no-retry shape.
        IReadOnlyList<BaseItem> songs;
        if (gateJoinedSongs != null)
        {
            songs = gateJoinedSongs;
        }
        else
        {
            songs = await Search.SearchWithAsrFallbackAsync(songQuery,
            searchTerm =>
            {
                var q = new InternalItemsQuery()
                {
                    User = jellyfinUser,
                    Recursive = true,
                    SearchTerm = searchTerm,
                    ArtistIds = artistsIds.ToArray(),
                    IncludeItemTypes = new[] { BaseItemKind.Audio },
                    DtoOptions = new DtoOptions(true)
                };
                ApplyLibraryFilter(q, user, _libraryManager);
                return RetryAsync(() => _libraryManager.GetItemList(q), "GetSongs", cancellationToken);
            }).ConfigureAwait(false);
        }
        Logger.LogDebug("PlaySong: Jellyfin returned {SongCount} songs for query='{SongQuery}'", songs.Count, songQuery);

        // NOTE: PlaySong does NOT use SearchItemsFuzzyAsync - the Audio catalog is too large
        // (thousands of tracks -> 11s scan -> exceeds Alexa's 8s timeout -> InvalidResponse).
        // Song search is handled by SearchWithAsrFallbackAsync above, the keyword-matcher
        // fallbacks below (JF-383, bounded/O(1)), and the n-gram index via FindSongIntent.
        // The generic fuzzy helper is safe for smaller catalogs (albums, videos, books,
        // channels, playlists) but NOT for Audio.

        // JF-383: the exact SearchTerm query misses abbreviated tagged titles ("decatur
        // street" vs "Decatur St."). Before giving up, try the keyword matchers, which
        // canonicalize abbreviations. Both fallbacks are bounded and respect the NOTE
        // above: with a musician, fetch only that artist's songs (NOT the full catalog)
        // and score them; without one, consult the n-gram index (O(1) lookup).
        if (songs.Count == 0)
        {
            if (artistsIds.Count > 0)
            {
                IReadOnlyList<BaseItem> artistSongs = await Search.GetArtistSongsAsync(
                    jellyfinUser, user, _libraryManager, artistsIds.ToArray(),
                    "GetSongsByArtistTitleFallback", cancellationToken,
                    limit: 500).ConfigureAwait(false);

                var keywordTokens = Util.KeywordMatcher.Tokenize(songQuery, locale);

                // JF-384: the helper's phonetic fallback prevents one accent-drifted
                // keyword from vetoing the match.
                var scoredByKeywords = Util.KeywordMatcher.ScoreWithPhoneticFallback(artistSongs, keywordTokens, locale, _config.PhoneticSongSearchEnabled);
                // JF-654: the song-side kana bar before any fallback candidate
                // reaches the auto-play/disambiguation flows below (one shared
                // definition, Util.SongIndexSearch.ApplyKanaOriginBar).
                scoredByKeywords = Util.SongIndexSearch.ApplyKanaOriginBar(scoredByKeywords, songQuery, kanaOrigin);
                if (scoredByKeywords.Count > 0)
                {
                    songs = scoredByKeywords.Select(s => s.Item).ToList();
                    Logger.LogDebug("PlaySong: title fallback (artist songs + keyword matcher) matched {Count} songs for query='{Query}'", songs.Count, songQuery);
                }
            }
            else
            {
                // JF-440: the ONE index lookup chain (was a private copy with its own
                // readiness contract). The JF-419.3 entry gate guarantees readiness;
                // null/disabled returns empty and the DB fallback below owns the query.
                // The filter is resolved to physical library folder ids (JF-455), the
                // same id space the index maps hold; null means unrestricted.
                var keywordTokens = Util.KeywordMatcher.Tokenize(songQuery, locale);
                Guid[]? songTopParents = Util.LibraryFilter.ResolveForUser(user, _libraryManager, Logger);
                var scoredByIndex = _songNgramIndex.SearchWithPhoneticFallback(keywordTokens, locale, songTopParents, _config.PhoneticSongSearchEnabled);
                // JF-654: same shared bar as the artist-songs branch above (the
                // two branches are the JF-383/JF-384 title fallback's halves).
                scoredByIndex = Util.SongIndexSearch.ApplyKanaOriginBar(scoredByIndex, songQuery, kanaOrigin);
                if (scoredByIndex.Count > 0)
                {
                    songs = scoredByIndex.Select(s => s.Item).ToList();
                    Logger.LogDebug("PlaySong: title fallback (n-gram index) matched {Count} songs for query='{Query}'", songs.Count, songQuery);
                }
            }
        }

        // JF-980: the head launch below draws songs[0] through the JF-921-gated
        // chokepoint, and a blocked candidate must not reach the disambiguation
        // prompt either, so the final candidate set is filtered after all the
        // derive/fallback arms above and BEFORE the zero-results branches; an
        // all-blocked draw falls to the same not-found/cascade wording an empty
        // draw already uses (rationale on CopyPlayableAudioLaunchItems).
        int preFilterCount = songs.Count;
        songs = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(songs, Logger, "PlaySong");

        // JF-993: the filter sits BEFORE the Count branches by design, so a
        // MULTI-candidate list that collapses to exactly ONE playable survivor
        // falls out of the multi shape's reach: HandleFuzzyMiss's JF-508 gate
        // (and its ask) only runs on Count > 1, while the single-candidate tail
        // below serves unconditionally, so the survivor auto-plays with no bar
        // at all (the wrong-play class JF-992 closed at the composite for
        // Count == 1 stayed reachable at Count == 2-then-collapse, for every
        // PlaySong source). The collapse survivor therefore clears the SAME
        // JF-508 acceptance the multi shape uses (KeywordMatcher
        // .HasFullKeywordCoverage, the ONE definition; the query is the
        // effective songQuery the spoken ask used, the adopted join for retry
        // hits and the raw slot otherwise), with the multi shape's
        // FuzzyMatchBehavior.AutoPlay exemption HONORED (the site's own
        // multi-shape gate exempts AutoPlay users, and a blocked co-candidate
        // must not flip an AutoPlay user's outcome from play to refusal; the
        // JF-992 composite's no-exemption divergence is the
        // manufactured-single-hit doctrine and stays in the composite). A TRUE
        // single (the list was never multi) is deliberately NOT gated: the
        // single-hit phonetic recovery is the protected JF-384 accent-drift
        // class, the doctrine JF-992 pinned as "stricter than the no-musician
        // leg" for manufactured joins only. On refusal the survivor is dropped
        // and the existing zero-results branches answer (the JF-980 all-blocked
        // precedent: the same not-found/cascade wording an empty draw uses).
        if (songs.Count == 1
            && preFilterCount > 1
            && user.FuzzyMatchBehavior != FuzzyMatchBehavior.AutoPlay
            && !Util.KeywordMatcher.HasFullKeywordCoverage(
                Util.KeywordMatcher.Tokenize(songQuery, locale),
                Util.KeywordMatcher.ScoringName(songs[0].Name),
                locale))
        {
            Logger.LogDebug(
                "PlaySong: JF-921 collapse left one partial-coverage survivor '{SongName}' for query='{Query}'; refusing the ungated serve (JF-993)",
                songs[0].Name, songQuery);
            songs = new List<BaseItem>();
        }

        if (songs.Count == 0 && !string.IsNullOrWhiteSpace(musicianQuery) && artistsIds.Count > 0)
        {
            LogMiss("NotFoundSongByNameAndArtist", intentRequest);
            return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundSongByNameAndArtist", locale, songQuery, matchedArtistName!));
        }
        else if (songs.Count == 0)
        {
            // Cross-media-type fallback: no songs found and no musician slot.
            // The NLU may have routed an artist name to PlaySongIntent by mistake
            // (e.g. "mettere gli strokes" → song="strokes" instead of artist="strokes").
            // JF-871: the cascade tail (artist, then album JF-345, then video JF-865,
            // then the honest not-found) lives on the shared
            // BaseHandler.RunSongMissCascadeAsync so the DECLINE of a fuzzy song
            // suggestion runs the same tiers (a rejected "intendevi X?" counts as a
            // song-tier miss). The tiers' own docs carry the precedence rationale.
            return await RunSongMissCascadeAsync(
                songQuery, kanaOrigin, request, context, locale,
                jellyfinUser!, user, session,
                _libraryManager, _userDataManager, _queueManager, _artistIndex,
                "PlaySong", cancellationToken).ConfigureAwait(false);
        }

        // JF-871: the cross-media seams below (the exact-video preemption and the
        // suggestion decline context) run only for the title-only shape, the same
        // scope the miss cascade's legs run in.
        bool noMusicianShape = string.IsNullOrWhiteSpace(musicianQuery);

        if (songs.Count > 1)
        {
            Logger.LogDebug("PlaySong: {Count} songs matched, running disambiguation", songs.Count);
            // JF-776: scoring through the romaji reading (ScoringName), speech
            // keeps the display name (the JF-755 speechSelector seam).
            var (missOutcome, missResponse) = await HandleFuzzyMiss(
                songQuery,
                songs,
                s => Util.KeywordMatcher.ScoringName(s.Name),
                best => new List<(Guid, string)> { (best.Id, best.Name) },
                DisambiguationHelper.MediaTypeSong,
                locale,
                async best =>
                {
                    songs = new List<BaseItem> { best };
                    string iid = best.Id.ToString();
                    int fuzzOffset = GetItemResumeOffset(best, jellyfinUser!, locale);
                    if (fuzzOffset > 0)
                    {
                        Logger.LogInformation(
                            "PlaySong fuzzy auto-play: resuming '{SongName}' from {OffsetMs}ms",
                            best.Name, fuzzOffset);
                    }

                    // JF-699 item 5: the launch build runs BEFORE the session writes
                    // (a refusal throws; no phantom now-playing for a launch that will
                    // not happen), the same reorder as the inline path below.
                    SkillResponse fuzzyPlay = Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(iid, user), iid, best, user, context, fuzzOffset, announceLocale: locale);
                    session.NowPlayingQueue = new List<QueueItem> { new() { Id = best.Id } };
                    session.FullNowPlayingItem = best;
                    return await SwapOntoAnnounceVehicleAsync(fuzzyPlay, request, context, user).ConfigureAwait(false);
                },
                user: user,
                speechSelector: s => s.Name,
                // JF-871 ranking: an EXACT-title video outranks the sub-threshold
                // fuzzy song near-hit, so it is offered BEFORE the "intendevi X?"
                // prompt instead of after a confirmed miss (the video tier sat last
                // in the cascade and a near-hit intercepted it: "brano sunny dancer"
                // with the film in the library answered "intendevi Sunny?"). Only
                // the no-musician shape (the cascade legs run there too); a fuzzy
                // video hit does NOT preempt (exactOnly), so a real near-miss song
                // ask keeps its suggestion.
                confirmAlternativeAsync: noMusicianShape
                    ? () => CrossMedia.TryVideoFallbackAsync(
                        songQuery, jellyfinUser!, user, session, context, locale,
                        _libraryManager,
                        "PlaySong:exact-video-preempt", request, cancellationToken,
                        exactOnly: true)
                    : null,
                // JF-871 decline: the rejected suggestion counts as a song-tier miss,
                // so the ask carries the query NoIntentHandler resumes the cascade
                // with (see RunSongMissCascadeAsync).
                sessionExtras: noMusicianShape
                    ? new (string Key, object Value)[]
                    {
                        (DisambiguationHelper.AttrSongSuggestionQuery, preRomanizedSongQuery)
                    }
                    : null).ConfigureAwait(false);

            if (missOutcome != FuzzyMissOutcome.NotFound)
            {
                return missResponse!;
            }

            var matches = songs.Take(3).Select(s => (s.Id, s.Name, (string?)Launch.GetImageUrl(s.Id.ToString("N"), user))).ToList();
            return DisambiguationHelper.AskFirstMatch(matches, DisambiguationHelper.MediaTypeSong, locale, context);
        }

        string item_id = songs[0].Id.ToString();

        int offsetMs = GetItemResumeOffset(songs[0], jellyfinUser!, locale);

        if (offsetMs > 0)
        {
            Logger.LogInformation(
                "PlaySong: resuming '{SongName}' from {OffsetMs}ms (saved position)",
                songs[0].Name, offsetMs);
        }

        Logger.LogDebug(
            "PlaySong: returning AudioPlayer, itemId={ItemId}, song='{SongName}', offsetMs={OffsetMs}",
            item_id, songs[0].Name, offsetMs);

        // JF-699 item 5: the launch build runs BEFORE the session writes (a refusal
        // throws; no phantom now-playing for a launch that will not happen).
        SkillResponse playResponse = Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(item_id, user), item_id, songs[0], user, context, offsetMs, announceLocale: locale);

        List<QueueItem> queueItems = new List<QueueItem>();
        queueItems.Add(new QueueItem { Id = songs[0].Id });

        session.NowPlayingQueue = queueItems;
        session.FullNowPlayingItem = songs[0];

        // JF-635 item 3 (live: 'magnolia' announce cut): on the VideoApp route the
        // fast-start player steals the channel before a FINAL-response speech finishes
        // (the JF-501 shape); whatever speech the response carries rides the progressive
        // vehicle, the album path's mechanism.
        return await SwapOntoAnnounceVehicleAsync(playResponse, request, context, user).ConfigureAwait(false);
    }

    /// <summary>
    /// JF-635: the single-song announce vehicle swap (the AlbumPlayService pattern):
    /// when the response actually took the VideoApp route and carries speech, the speech
    /// moves to a progressive response so it completes BEFORE the launch response opens
    /// the player; on vehicle failure it stays on the final response. No-ops for the
    /// AudioPlayer route (no directive, no swap). The VideoApp sniff is the shared
    /// <see cref="PlaybackLaunchBuilder.HasVideoAppLaunchDirective"/> predicate since
    /// JF-699 item 4.
    /// </summary>
    private async Task<SkillResponse> SwapOntoAnnounceVehicleAsync(SkillResponse response, Request? request, Context? context, Entities.User user)
    {
        if (request == null
            || response.Response.OutputSpeech is null
            || !PlaybackLaunchBuilder.HasVideoAppLaunchDirective(response))
        {
            return response;
        }

        response.Response.OutputSpeech = await Launch.SpeakVideoLaunchAnnounceAsync(context, request, response.Response.OutputSpeech).ConfigureAwait(false);
        return response;
    }

    /// <summary>
    /// Check server-side playback progress for a single item and return resume offset in ms.
    /// Returns 0 if the item has no saved position or is marked as fully played.
    /// </summary>
    private int GetItemResumeOffset(BaseItem item, Jellyfin.Database.Implementations.Entities.User jellyfinUser, string locale)
    {
        UserItemData? data = _userDataManager.GetUserData(jellyfinUser, item);
        if (data == null)
        {
            Logger.LogDebug("PlaySong resume check: no UserItemData for '{SongName}'", item.Name);
            return 0;
        }

        Logger.LogDebug(
            "PlaySong resume check: '{SongName}' — PositionTicks={Ticks}, Played={Played}, IsFavorite={Fav}",
            item.Name, data.PlaybackPositionTicks, data.Played, data.IsFavorite);

        if (data.PlaybackPositionTicks > 0 && !data.Played)
        {
            int offset = (int)TimeSpan.FromTicks(data.PlaybackPositionTicks).TotalMilliseconds;
            Logger.LogInformation(
                "PlaySong resume check: '{SongName}' has saved position {Ticks} ticks ({OffsetMs}ms), will resume",
                item.Name, data.PlaybackPositionTicks, offset);
            return offset;
        }

        Logger.LogDebug(
            "PlaySong resume check: '{SongName}' — no resume needed (ticks={Ticks}, played={Played})",
            item.Name, data.PlaybackPositionTicks, data.Played);
        return 0;
    }

    /// <summary>
    /// Fallback when the song slot contains a generic music word (e.g. "musica"/"music")
    /// but the musician slot has a valid artist. Plays the artist's songs instead of
    /// returning "not found". Delegates to <see cref="CrossMediaFallback.BuildArtistSongsResponseAsync"/>.
    /// </summary>
    private Task<SkillResponse> PlayArtistSongsFallback(
        Guid artistId,
        string artistName,
        Jellyfin.Database.Implementations.Entities.User jellyfinUser,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale,
        CancellationToken cancellationToken,
        string? announcement = null)
    {
        return CrossMedia.BuildArtistSongsResponseAsync(
            artistId, artistName, jellyfinUser, user, session, context, locale,
            _libraryManager, _userDataManager, _queueManager,
            "PlaySong fallback",
            announcement, cancellationToken);
    }
}
