using System;
using System.Collections.Generic;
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
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for PlayChannelIntent — searches for live TV channels by name
/// and launches playback via the Alexa VideoApp interface (VideoApp.Launch),
/// like movies and episodes, so channels actually play on Echo Show.
/// </summary>
public class PlayChannelIntentHandler : BaseHandler
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ILiveTvStreamResolver _streamResolver;

    public PlayChannelIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILiveTvStreamResolver streamResolver,
        ILoggerFactory loggerFactory) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _streamResolver = streamResolver;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.PlayChannel, StringComparison.Ordinal);
    }

    /// <inheritdoc/>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        if (IfFeatureDisabled(c => c.LiveTvEnabled, request) is { } disabled)
        {
            return disabled;
        }

        string locale = GetLocale(request);
        IntentRequest intentRequest = (IntentRequest)request;
        string? channelQuery = intentRequest.Intent.Slots?.TryGetValue("channel", out var slot) == true ? slot.Value : null;

        if (string.IsNullOrWhiteSpace(channelQuery))
        {
            LogMiss("DidNotCatchChannelName", intentRequest);
            return ResponseBuilder.Tell(ResponseStrings.Get("DidNotCatchChannelName", locale));
        }

        RunFireAndForget(SendProgressiveResponse(context, request, ResponseStrings.Get("SearchingMedia", locale)));

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        var channelSearchQuery = new InternalItemsQuery()
        {
            User = jellyfinUser,
            Recursive = true,
            // JF-645 (the JF-643 pattern): the channel name feeds the SearchTerm
            // index, Latin-script; a ja-JP channel slot arrives as katakana, so the
            // QUERY is romanized. The not-found speech keeps the raw channelQuery
            // and the fuzzy fallback romanizes internally (SearchService choke point).
            SearchTerm = Util.KatakanaRomanizer.Romanize(channelQuery),
            IncludeItemTypes = new[] { BaseItemKind.LiveTvChannel },
            DtoOptions = new DtoOptions(true)
        };
        ApplyLibraryFilter(channelSearchQuery, user, _libraryManager);

        IReadOnlyList<BaseItem> channels = await RetryAsync(
            () => _libraryManager.GetItemList(channelSearchQuery),
            "GetChannels",
            cancellationToken).ConfigureAwait(false);

        if (channels.Count == 0)
        {
            var fuzzy = await Search.SearchItemsFuzzyAsync(channelQuery, jellyfinUser, user, _libraryManager, new[] { BaseItemKind.LiveTvChannel }, cancellationToken, "PlayChannelFuzzyFallback", locale: locale).ConfigureAwait(false);
            if (fuzzy != null)
            {
                channels = new List<BaseItem> { fuzzy.Value.Item };
            }
            else
            {
                // JF-994 decision-rule outcome: this miss keeps the PLAIN Tell.
                // The query above is name-filtered (SearchTerm), and the fuzzy
                // fallback's full channel scan lives INSIDE
                // SearchItemsFuzzyAsync, which returns only the best match: at
                // this point the handler holds no channel list to name, and
                // fetching one would be a new library query after the miss.
                LogMiss("NotFoundChannel", intentRequest);
                return ResponseBuilder.Tell(ResponseStrings.Get("NotFoundChannel", locale, channelQuery));
            }
        }

        BaseItem channel = channels[0];

        return await Launch.BuildChannelLaunchResponseAsync(_streamResolver, channel, context, request, user, session, locale, cancellationToken).ConfigureAwait(false);
    }
}
