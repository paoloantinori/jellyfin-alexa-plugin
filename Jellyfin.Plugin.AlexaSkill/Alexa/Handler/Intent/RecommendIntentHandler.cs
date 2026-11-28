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
/// Handler for RecommendIntent requests. Recommends media based on the user's
/// listening/watching history by finding top genres from played items, then
/// suggesting unplayed items from those genres.
/// </summary>
public class RecommendIntentHandler : BaseHandler
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecommendIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    public RecommendIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, "RecommendIntent", StringComparison.Ordinal);
    }

    /// <summary>
    /// Recommend and play media based on the user's listening/watching history.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A skill response with a recommended item or a no-results message.</returns>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        if (IfFeatureDisabled(c => c.RecommendationsEnabled, request) is { } disabled)
        {
            return disabled;
        }

        string locale = GetLocale(request);
        IntentRequest intentRequest = (IntentRequest)request;

        string? mediaType = null;
        if (intentRequest.Intent.Slots != null && intentRequest.Intent.Slots.TryGetValue("media_type", out Slot? mediaSlot))
        {
            mediaType = mediaSlot.Value;
        }

        Logger.LogDebug("Recommend: entered, locale={Locale}, mediaType={MediaType}", locale, mediaType);

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        BaseItemKind[] itemTypes = FilterByContentAccess(GetItemTypes(mediaType));

        // JF-466: every kind applicable to this request is disabled by content
        // access. An empty IncludeItemTypes means "all kinds" to Jellyfin (verified
        // at 10.11.11), so issuing the history/genre/fallback queries would
        // recommend items of ANY type. Speak the shared disabled-type response:
        // the empty-library not-found would be false ("listen to more music"
        // while music is disabled). The gate sits BEFORE the "searching"
        // announcement (JF-466 review) so a disabled request speaks one
        // message, not two.
        if (itemTypes.Length == 0)
        {
            Logger.LogInformation("Recommend: all item types for media type '{MediaType}' disabled by configuration", mediaType);
            return ResponseBuilder.Tell(ResponseStrings.Get("MediaTypeNotAvailable", locale));
        }

        RunFireAndForget(SendProgressiveResponse(context, request, ResponseStrings.Get("SearchingMedia", locale)));

        // Step 1: Get user's most-played items to find their top genres
        var historyQuery = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            IncludeItemTypes = itemTypes,
            IsPlayed = true,
            Limit = 20,
            OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
            DtoOptions = new DtoOptions(true)
        };
        ApplyLibraryFilter(historyQuery, user, _libraryManager);

        IReadOnlyList<BaseItem> playedItems = await RetryAsync(() => _libraryManager.GetItemList(historyQuery), "GetPlayedItems", cancellationToken).ConfigureAwait(false);

        // Step 2: Collect distinct genres from played items
        List<string> genres = Util.GenreListNormalizer.Normalize(playedItems.SelectMany(i => i.Genres))
            .Take(3)
            .ToList();

        IReadOnlyList<BaseItem> recommendations;

        if (genres.Count > 0)
        {
            // Step 3: Query for unplayed items in those genres
            var recQuery = new InternalItemsQuery
            {
                User = jellyfinUser,
                Recursive = true,
                IncludeItemTypes = itemTypes,
                Genres = genres.ToArray(),
                IsPlayed = false,
                Limit = Plugin.Instance?.Configuration?.MaxRecommendationResults ?? 10,
                OrderBy = new[] { (ItemSortBy.Random, SortOrder.Ascending) },
                DtoOptions = new DtoOptions(true)
            };
            ApplyLibraryFilter(recQuery, user, _libraryManager);

            recommendations = await RetryAsync(() => _libraryManager.GetItemList(recQuery), "GetGenreRecommendations", cancellationToken).ConfigureAwait(false);
        }
        else
        {
            recommendations = Array.Empty<BaseItem>();
        }

        // Fallback: try recent unplayed items if no genre-based recommendations
        if (recommendations.Count == 0)
        {
            var fallbackQuery = new InternalItemsQuery
            {
                User = jellyfinUser,
                Recursive = true,
                IncludeItemTypes = itemTypes,
                IsPlayed = false,
                Limit = Plugin.Instance?.Configuration?.MaxRecommendationResults ?? 10,
                OrderBy = new[] { (ItemSortBy.Random, SortOrder.Ascending) },
                DtoOptions = new DtoOptions(true)
            };
            ApplyLibraryFilter(fallbackQuery, user, _libraryManager);

            recommendations = await RetryAsync(() => _libraryManager.GetItemList(fallbackQuery), "GetFallbackRecommendations", cancellationToken).ConfigureAwait(false);
        }

        // JF-979: the random pick below rides the gated audio chokepoint (or the
        // Movie VideoApp arm the composite exempts), so blocked candidates are
        // dropped AFTER both derive branches above and BEFORE the pick and the
        // zero-results check (rationale on CopyPlayableAudioLaunchItems); an
        // all-blocked pool falls to the existing NoRecommendations Tell.
        List<BaseItem> playableRecommendations = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(recommendations, Logger, "Recommend");

        if (playableRecommendations.Count == 0)
        {
            Logger.LogDebug("Recommend: no playable recommendations, returning Tell");
            return ResponseBuilder.Tell(ResponseStrings.Get("NoRecommendations", locale));
        }

        // Step 4: Pick a random item from results
        BaseItem item = playableRecommendations[Random.Shared.Next(playableRecommendations.Count)];
        Logger.LogDebug("Recommend: picked '{ItemName}' ({ItemId}) from {Count} candidates", item.Name, item.Id, playableRecommendations.Count);
        string itemId = item.Id.ToString();

        // Use VideoApp for movies, AudioPlayer for audio
        SkillResponse response;
        if (item is MediaBrowser.Controller.Entities.Movies.Movie)
        {
            var outputSpeech = SpeechBuilder.BuildOutputSpeech("RecommendPlayingSsml", "RecommendPlaying", locale, item.Name);

            // JF-498 codec-routed source; JF-505 screenless-device gate (shared launch builder).
            // JF-501: the announce is spoken progressively (directive-only final response).
            response = await Launch.BuildVideoAppLaunchResponseAsync(
                context,
                request,
                locale,
                Launch.GetVideoAppLaunchUrl(item, user),
                item.Name,
                outputSpeech).ConfigureAwait(false);
        }
        else
        {
            response = Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(itemId, user), itemId, item, user, context, libraryManager: _libraryManager);
        }

        // JF-699 item 5 / JF-714 / JF-718: the session writes follow the launch build
        // and ride the delivered-launch gate; the rationale lives on
        // AttachNowPlayingIfLaunched (a refusal throws; the movie arm can answer the
        // screenless capability Tell).
        PlaybackLaunchBuilder.AttachNowPlayingIfLaunched(response, session, item);

        // For audio, add NowPlaying speech before the audio directive
        // (JF-699 item 6: the write rides the delivered-launch gate; also safe by
        // construction since JF-699 item 1 - BuildAudioPlayerResponse throws the
        // refusal or always delivers a directive).
        if (item is not MediaBrowser.Controller.Entities.Movies.Movie
            && SpeechBuilder.GetSsml("NowPlayingSsml", locale, SpeechBuilder.EscapeXml(item.Name)) is { } nowPlayingSsml
            && Launch.GetAnnounceNowPlaying(user))
        {
            PlaybackLaunchBuilder.AttachAnnounceIfLaunched(
                response,
                new SsmlOutputSpeech { Ssml = $"<speak>{nowPlayingSsml}</speak>" });
        }

        return response;
    }

    private static BaseItemKind[] GetItemTypes(string? mediaType)
    {
        if (string.IsNullOrEmpty(mediaType))
        {
            return new[] { BaseItemKind.Audio, BaseItemKind.Movie };
        }

        if (SlotMappings.MediaTypeToItemKinds.TryGetValue(mediaType.ToLowerInvariant(), out BaseItemKind[]? types) && types != null)
        {
            return types;
        }

        return new[] { BaseItemKind.Audio, BaseItemKind.Movie };
    }
}
