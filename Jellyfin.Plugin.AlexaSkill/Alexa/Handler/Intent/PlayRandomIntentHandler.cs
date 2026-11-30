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
using Jellyfin.Plugin.AlexaSkill.Alexa.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for PlayRandom intents. Plays random media from the user's library.
/// </summary>
public class PlayRandomIntentHandler : BaseHandler
{
    private const int MaxQueryResults = 500;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly Cache.GenreVocabularyCache? _genreVocabularyCache;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayRandomIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="genreVocabularyCache">Optional TTL cache for the JF-643 kana genre-resolution tier's vocabulary (JF-645).</param>
    public PlayRandomIntentHandler(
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
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.PlayRandom, StringComparison.Ordinal);
    }

    /// <summary>
    /// Play random media items from the user's library.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Play directive with random items.</returns>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        string locale = GetLocale(request);
        IntentRequest intentRequest = (IntentRequest)request;

        string? mediaTypeSlot = null;
        string? genreSlot = null;
        string? genreCanonical = null;

        if (intentRequest.Intent.Slots != null)
        {
            if (intentRequest.Intent.Slots.TryGetValue("media_type", out Slot? mediaSlot))
            {
                mediaTypeSlot = mediaSlot.Value;
            }

            if (intentRequest.Intent.Slots.TryGetValue("genre", out Slot? genreSlotObj))
            {
                genreSlot = genreSlotObj.Value;
                // JF-642: ja-JP's GenreType canonical ('Jazz') is the exact
                // library tag; kept separate from genreSlot, which feeds the
                // not-found speech and must speak the user's own words.
                genreCanonical = SlotValueHelper.GetCanonicalValue(genreSlotObj);
            }
        }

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
            DtoOptions = new DtoOptions(true)
        };
        ApplyLibraryFilter(query, user, _libraryManager);

        BaseItemKind[] playableKinds = ResolvePlayableKinds(mediaTypeSlot);
        if (playableKinds.Length == 0)
        {
            // JF-466: every kind applicable to this request is disabled by content
            // access. Skip the query (an empty IncludeItemTypes would widen it to
            // all types) and speak the shared disabled-type response: the
            // empty-library not-found below would be false ("add music" while
            // music exists but is disabled). The gate sits BEFORE the
            // "searching" announcement (JF-466 review) so a disabled request
            // speaks one message, not two.
            Logger.LogInformation("PlayRandom: all playable kinds for media type '{MediaType}' disabled by configuration", mediaTypeSlot);
            return ResponseBuilder.Tell(ResponseStrings.Get("MediaTypeNotAvailable", locale));
        }

        RunFireAndForget(SendProgressiveResponse(context, request, ResponseStrings.Get("SearchingMedia", locale)));

        query.IncludeItemTypes = playableKinds;

        if (!string.IsNullOrWhiteSpace(genreSlot))
        {
            // JF-645 (the JF-643 pattern): the Genres filter is exact-match against
            // the library's Latin tags, so a ja-JP genre slot arrives as katakana
            // ('ジャズ' vs 'Jazz') and the QUERY is romanized. The ER canonical
            // (JF-642, when one resolved) feeds the query VERBATIM; the not-found
            // speech keeps genreSlot (the user's own words).
            query.Genres = new[] { genreCanonical ?? Util.KatakanaRomanizer.Romanize(genreSlot) };
        }

        IReadOnlyList<BaseItem> items = await RetryAsync(() => _libraryManager.GetItemList(query), "GetRandomItems", cancellationToken).ConfigureAwait(false);

        if (items.Count == 0 && !string.IsNullOrWhiteSpace(genreSlot))
        {
            // JF-645: resolve a kana genre slot against the library's genre
            // vocabulary and re-query with the canonical tag (contract on
            // SearchService.ResolveKanaGenreTagAsync; Latin slots and ER-resolved
            // canonicals return null before any vocabulary fetch).
            string? resolvedGenre = await Search.ResolveKanaGenreTagAsync(
                genreCanonical, genreSlot, jellyfinUser, user, _libraryManager, _genreVocabularyCache, cancellationToken).ConfigureAwait(false);
            if (resolvedGenre != null)
            {
                Logger.LogInformation(
                    "PlayRandom: kana genre slot resolved to library tag '{Genre}' (JF-645)",
                    resolvedGenre);
                query.Genres = new[] { resolvedGenre };
                items = await RetryAsync(() => _libraryManager.GetItemList(query), "GetRandomItems", cancellationToken).ConfigureAwait(false);
            }
        }

        string notFoundMsg = !string.IsNullOrWhiteSpace(genreSlot)
            ? ResponseStrings.Get("NotFoundRandomGenre", locale, genreSlot)
            : ResponseStrings.Get("NotFoundRandom", locale);
        if (items.Count == 0)
        {
            // JF-994: the all-unplayable draw below returns the SAME message with
            // no miss line, so notFoundMsg stays shared; the key is named once
            // here to keep the log and the message's ternaries aligned.
            string missKey = string.IsNullOrWhiteSpace(genreSlot) ? "NotFoundRandom" : "NotFoundRandomGenre";
            LogMiss(missKey, intentRequest);
            return ResponseBuilder.Tell(notFoundMsg);
        }

        // Shuffle items
        List<BaseItem> shuffled = items.ToList();
        Shuffler.Shuffle(shuffled);

        // JF-921: the audio arm below launches any non-Movie/Episode draw through the
        // static /Audio URL, which a live-TV-kind item or one with an explicitly zero
        // duration can never play (its static URL serves an HLS manifest AudioPlayer
        // cannot play, and the launch would record a last-played ledger entry every
        // later bare open replays). The typed pool cannot admit the live-TV kinds today
        // (IncludeItemTypes is exactly Audio or Movie/Episode), so the runtime signal is
        // the reachable half here and the kind half is defensive symmetry with the
        // launch chokepoint, where a queued channel IS reachable. Skip such draws and
        // take the next candidate of the shuffled order (the bounded redraw: one pass
        // over the at most MaxQueryResults drawn items, no re-query loop). The composite
        // owns the Movie/Episode exemption (the VideoApp arm's zero-runtime .strm
        // handling, the JF-950 constraint); an all-unplayable pool falls to the
        // not-found Tell.
        int skippedUnplayable = shuffled.RemoveAll(PlaybackLaunchBuilder.IsBlockedAudioLaunch);
        if (skippedUnplayable > 0)
        {
            Logger.LogDebug(
                "PlayRandom: skipped {Count} live-TV or zero-duration item(s) unplayable through the audio launch (JF-921)",
                skippedUnplayable);
        }

        if (shuffled.Count == 0)
        {
            return ResponseBuilder.Tell(notFoundMsg);
        }

        // For albums, expand the first album to tracks
        if (shuffled[0] is MediaBrowser.Controller.Entities.Audio.MusicAlbum album)
        {
            IReadOnlyList<BaseItem> tracks = await ExpandAlbumToTracks(album, jellyfinUser!, cancellationToken).ConfigureAwait(false);
            if (tracks.Count > 0)
            {
                shuffled = tracks.ToList();
                Shuffler.Shuffle(shuffled);
            }
        }

        BaseItem firstItem = shuffled[0];

        string itemId = firstItem.Id.ToString();

        // Use VideoApp for movies/episodes, AudioPlayer for audio
        // JF-699 item 5: the session writes follow the launch build in both arms
        // (the ordering policy lives on EnsureStreamTokenDeliverable; a refusal
        // must not leave a phantom now-playing).
        SkillResponse response;
        if (firstItem is MediaBrowser.Controller.Entities.Movies.Movie
            or MediaBrowser.Controller.Entities.TV.Episode)
        {
            // JF-498 codec-routed source; JF-505 screenless-device gate (shared launch builder).
            // JF-501: the announce is spoken progressively (directive-only final response).
            // JF-587: the episode screenless degrade (audio-only on Dots); movies keep
            // the capability refusal inside the builder. Fresh play: no resume ticks.
            response = await Launch.BuildEpisodeLaunchResponseAsync(
                context,
                request,
                locale,
                firstItem,
                user,
                Launch.GetVideoAppLaunchUrl(firstItem, user),
                resumeTicks: 0,
                SpeechBuilder.BuildNowPlayingSpeech(firstItem.Name, locale, Launch.GetAnnounceNowPlaying(user))).ConfigureAwait(false);
        }
        else
        {
            response = Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(itemId, user), itemId, firstItem, user, context, libraryManager: _libraryManager);
        }

        // JF-714/JF-718: the now-playing writes ride a DELIVERED launch (a random
        // MOVIE ask on a screenless device is the canonical phantom shape); the
        // extraction helper homes the rationale. The queue rides as a lazy Select:
        // the helper materializes it ONLY inside the gate, so the whole 500-item
        // shuffle is never allocated on the Tell path (the JF-714 efficiency shape,
        // preserved by construction).
        PlaybackLaunchBuilder.AttachNowPlayingIfLaunched(
            response, session, shuffled.Select(i => new QueueItem { Id = i.Id, PlaylistItemId = null }), firstItem);
        return response;
    }

    // JF-466: returns the content-access-filtered kinds for the slot instead of
    // assigning them to the query, so the caller can treat an EMPTY result as a
    // hard zero: an empty IncludeItemTypes means "all kinds" to Jellyfin (verified
    // at 10.11.11), so issuing the query anyway would return items of ANY type
    // (e.g. movies through the audio stream URL when only music is disabled).
    private BaseItemKind[] ResolvePlayableKinds(string? mediaTypeSlot)
    {
        if (string.IsNullOrEmpty(mediaTypeSlot))
        {
            return FilterByContentAccess(new[] { BaseItemKind.Movie, BaseItemKind.Episode });
        }

        if (SlotMappings.MediaTypeToItemKinds.TryGetValue(mediaTypeSlot.ToLowerInvariant(), out BaseItemKind[]? types) && types != null)
        {
            return FilterByContentAccess(types);
        }

        return FilterByContentAccess(new[] { BaseItemKind.Audio });
    }

    private async Task<IReadOnlyList<BaseItem>> ExpandAlbumToTracks(MediaBrowser.Controller.Entities.Audio.MusicAlbum album, Jellyfin.Database.Implementations.Entities.User jellyfinUser, CancellationToken cancellationToken)
    {
        return await RetryAsync(
            () => _libraryManager.GetItemList(new InternalItemsQuery
            {
                User = jellyfinUser,
                ParentId = album.Id,
                IncludeItemTypes = new[] { BaseItemKind.Audio },
                Recursive = true,
                DtoOptions = new DtoOptions(true)
            }),
            "GetAlbumTracks",
            cancellationToken).ConfigureAwait(false);
    }
}
