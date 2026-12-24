using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Util;

/// <summary>
/// The ONE latest-episode query for a matched podcast container, shared by every
/// entry point that resolves a podcast to its newest episode (JF-599): the
/// PlayPodcast intent handler, the disambiguation "yes" confirm (YesIntentHandler),
/// and the APL carousel tap (AplUserEventHandler). Podcasts live under two storage
/// shapes: a MusicAlbum of Audio tracks (the community plugins, direct children so
/// ParentId) or a Series of Episode items under season folders (the IlPost plugin,
/// the series is an ANCESTOR so AncestorIds). The series shape takes only the newest
/// episode (Limit 1, ordered DateCreated-desc like the TvNextUpService newest
/// core) and skips
/// virtual placeholder episodes; the album shape keeps its pre-JF-599 form.
/// </summary>
public static class PodcastEpisodeResolver
{
    /// <summary>
    /// Gets a value indicating whether the matched podcast container is the Series
    /// storage shape (IlPost) rather than the MusicAlbum shape (community plugins).
    /// </summary>
    /// <param name="podcast">The matched podcast container item.</param>
    /// <returns>True when episodes must be resolved by ancestor, not parent.</returns>
    public static bool IsSeriesShape(BaseItem podcast)
        => podcast is MediaBrowser.Controller.Entities.TV.Series;

    /// <summary>
    /// Resolves the effective JF-1017 episode-advance policy for a user: the
    /// per-user setting when explicitly set, the
    /// <see cref="Jellyfin.Plugin.AlexaSkill.Configuration.PodcastEpisodeAdvance.SilenceAfterLatest"/> default otherwise
    /// (null means an existing user who never touched the setting, and the
    /// 2026-12-22 incident is the argument for the default).
    /// </summary>
    /// <param name="user">The plugin user.</param>
    /// <returns>The effective policy value.</returns>
    public static Jellyfin.Plugin.AlexaSkill.Configuration.PodcastEpisodeAdvance ResolveAdvancePolicy(Entities.User? user)
        => user?.PodcastEpisodeAdvance ?? Jellyfin.Plugin.AlexaSkill.Configuration.PodcastEpisodeAdvance.SilenceAfterLatest;

    /// <summary>
    /// The ONE series-latest probe (JF-1017), the same query shape the launcher
    /// uses (<see cref="BuildLatestEpisodeQuery"/>: newest by DateCreated,
    /// Episode-typed, ancestor-scoped, virtual items skipped) scoped by series
    /// id instead of a matched container. Answers whether <paramref name="episode"/>
    /// IS that newest item; false on any query/shape failure so the callers'
    /// non-latest fall-through stays the conservative default. No type-level
    /// podcast-vs-TV discriminator exists (the PlayPodcast matching doc records
    /// why), so the probe is deliberately shape-blind: a real TV series whose
    /// newest episode finishes takes the same gate.
    /// </summary>
    /// <param name="libraryManager">The library manager for the probe query.</param>
    /// <param name="jellyfinUser">The Jellyfin user (scopes the query).</param>
    /// <param name="episode">The finishing episode candidate.</param>
    /// <param name="logger">The caller's logger (probe triage lines).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True when the episode is the series' newest by DateCreated.</returns>
    public static async Task<bool> IsLatestEpisodeOfSeriesAsync(
        ILibraryManager libraryManager,
        Jellyfin.Database.Implementations.Entities.User jellyfinUser,
        BaseItem episode,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        Guid seriesId = episode switch
        {
            MediaBrowser.Controller.Entities.TV.Episode tvEpisode => tvEpisode.SeriesId,
            _ => Guid.Empty
        };
        if (seriesId == Guid.Empty)
        {
            return false;
        }

        var query = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            AncestorIds = new[] { seriesId },
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            Limit = 1,
            IsVirtualItem = false,
            // Season-0 specials excluded exactly like the NewestUnplayed query and the
            // legacy C1 chain: a special added most recently must not make the true
            // latest regular episode read not-latest (the merge-review finding 1).
            ParentIndexNumberNotEquals = 0,
            OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
            DtoOptions = new DtoOptions(true)
        };

        IReadOnlyList<BaseItem> newest = await RetryHelper.ExecuteWithRequestBudgetAsync(
            () => libraryManager.GetItemList(query),
            logger,
            "PodcastAdvanceLatestProbe",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // An empty probe result returns TRUE (latest): for the SilenceAfterLatest
        // default, unknown must mean silence, never a fall-through to the legacy
        // advance that this policy exists to gate (the merge-review finding 3).
        bool isLatest = newest is not { Count: > 0 } || newest[0].Id == episode.Id;
        logger.LogDebug(
            "PodcastAdvanceLatestProbe: seriesId={SeriesId} episode={EpisodeId} newest={NewestId} isLatest={IsLatest}",
            seriesId, episode.Id, newest is { Count: > 0 } ? newest[0].Id.ToString() : "none", isLatest);
        return isLatest;
    }

    /// <summary>Gets the storage-shape tag for debug logs ("series" or "album").</summary>
    /// <param name="podcast">The matched podcast container.</param>
    /// <returns>The shape name.</returns>
    private static string DescribeShape(BaseItem podcast)
        => IsSeriesShape(podcast) ? "series" : "album";

    /// <summary>
    /// The ONE podcast resolve-to-launch sequence (JF-605), shared by every entry
    /// point that plays a podcast's newest episode (the intent handler, the
    /// disambiguation "yes", the APL carousel tap). Policies reconciled
    /// deliberately: the episode query ALWAYS rides the shared request-budget
    /// retry (the APL tap used to call GetItemList raw, JF-609); the empty answer
    /// is ALWAYS <c>NoEpisodesInPodcast</c> (podcast-specific wording beats the
    /// folder-generic key the tap used to speak); the launch offset defaults to 0
    /// (fresh play) and a tap passes <paramref name="offsetFor"/> so an in-progress
    /// episode resumes.
    /// </summary>
    /// <param name="libraryManager">The library manager for the episode query.</param>
    /// <param name="launch">The caller's launch builder (codec-routed audio source, JF-507).</param>
    /// <param name="logger">The caller's logger (retry + triage lines).</param>
    /// <param name="retryLabel">The caller-scoped retry/triage label.</param>
    /// <param name="podcast">The matched podcast container (MusicAlbum or Series).</param>
    /// <param name="jellyfinUser">The linked Jellyfin user (every caller resolves one first; BaseHandler.ResolveJellyfinUser never yields a null user with a null error).</param>
    /// <param name="user">The plugin user.</param>
    /// <param name="session">The Jellyfin session (now-playing queue + item).</param>
    /// <param name="context">The Alexa context.</param>
    /// <param name="locale">The request locale, for the empty answer.</param>
    /// <param name="offsetFor">Optional map from the resolved episode to a resume offset in ms (the APL tap); null plays from 0.</param>
    /// <param name="attachScreen">Optional post-build hook receiving the response and the resolved episode. Currently DEAD WIRING: no caller passes one (all three entry points omit it), and the APL podcast screen actually comes from the chokepoint's JF-623 auto-attach, which only fires on a directive-carrying response. Kept for the documented APL tap shape and gated on the delivered-launch verdict since JF-732, so a future caller cannot un-gate it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The play response, or the no-episodes Tell.</returns>
    public static async Task<SkillResponse> PlayLatestEpisodeAsync(
        ILibraryManager libraryManager,
        PlaybackLaunchBuilder launch,
        ILogger logger,
        string retryLabel,
        BaseItem podcast,
        Jellyfin.Database.Implementations.Entities.User jellyfinUser,
        Entities.User user,
        SessionInfo session,
        Context? context,
        string locale,
        Func<BaseItem, int>? offsetFor = null,
        Action<SkillResponse, BaseItem>? attachScreen = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jellyfinUser);

        logger.LogDebug("{Label}: podcast container='{Name}' id={Id} shape={Shape}", retryLabel, podcast.Name, podcast.Id, DescribeShape(podcast));
        var episodeQuery = BuildLatestEpisodeQuery(podcast, jellyfinUser);

        IReadOnlyList<BaseItem> episodes = await RetryHelper.ExecuteWithRequestBudgetAsync(
            () => libraryManager.GetItemList(episodeQuery),
            logger,
            retryLabel,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (episodes.Count == 0)
        {
            logger.LogWarning("{Label}: podcast '{Name}' (id={Id}) has no episodes", retryLabel, podcast.Name, podcast.Id);
            return ResponseBuilder.Tell(ResponseStrings.Get("NoEpisodesInPodcast", locale, podcast.Name));
        }

        BaseItem episode = episodes[0];
        logger.LogDebug("{Label}: newest episode='{EpisodeName}' id={EpisodeId}", retryLabel, episode.Name, episode.Id);
        string itemId = episode.Id.ToString();

        // The codec-routed audio source (JF-507): a series-shape Episode whose
        // audio codec has no Echo decoder (a TV series matched by name, eac3/ac3)
        // rides the audio-only HLS transcode; an Audio item resolves to the same
        // static URL GetStreamUrl built. JF-636: the user's standing podcast rate
        // redirects the launch to the atempo speed endpoint when set (the speed
        // branch supersedes the codec branch there); rate 1000 keeps this path
        // byte-identical to the pre-JF-636 launch.
        // JF-693: the request locale threads into the launch so the JF-687 refusal
        // Tell answers in the user's language (JF-699 item 1: the refusal is now the
        // throwing guard translated by RequestPipeline with the request's own locale,
        // so no locale threading remains here).
        int offsetMs = offsetFor?.Invoke(episode) ?? 0;
        AudioLaunchSource source = launch.ResolveAudioLaunchSource(
            episode, itemId, user, offsetMs, ratePerMille: PlaybackSpeed.ResolveStandingRate(user));
        SkillResponse response = launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll, source, itemId, episode, user, context);

        // JF-1017 (the task's decided bonus): the podcast launcher ALWAYS
        // resolves the series' newest episode, so when the user opted into the
        // audio announces the launch says so ("title, l'ultimo disponibile")
        // instead of the generic now-playing line. Attached before the
        // AttachNowPlayingIfLaunched verdict below; the sibling now-playing
        // path is not wired for this response (BuildAudioPlayerResponse's
        // internal announce only fires when announceLocale was passed, which
        // this call site does not), so no double speech can occur.
        launch.AttachPodcastLatestAnnounceIfEnabled(response, episode, user, locale);

        // JF-699 item 1: the builder either threw the StreamTokenNotConfigured
        // refusal (RequestPipeline answers it; nothing below runs) or delivered the
        // launch, so the JF-693 delivered-launch verdict wrapper is gone. JF-732:
        // the writes and the attachScreen hook ride ONE delivered-launch verdict,
        // because the APL podcast arm returns at this delegation BEFORE its
        // caller's shared attach. The hook is currently dead wiring (see the param
        // doc; the APL screen comes from the chokepoint's JF-623 auto-attach, which
        // only fires on a directive-carrying response), so the gate is belt: a
        // future caller cannot un-gate it.
        if (PlaybackLaunchBuilder.AttachNowPlayingIfLaunched(response, session, episode))
        {
            attachScreen?.Invoke(response, episode);
        }

        return response;
    }

    /// <summary>
    /// Builds the newest-episode query for a matched podcast container, newest
    /// first. Private since JF-605: <see cref="PlayLatestEpisodeAsync"/> is the
    /// only consumer, so no caller can bypass its retry-budgeted read.
    /// </summary>
    /// <param name="podcast">The matched podcast container (MusicAlbum or Series).</param>
    /// <param name="jellyfinUser">The linked Jellyfin user (never null: all callers resolve one).</param>
    /// <returns>The query for the episode read.</returns>
    private static InternalItemsQuery BuildLatestEpisodeQuery(BaseItem podcast, Jellyfin.Database.Implementations.Entities.User jellyfinUser)
    {
        bool isSeriesShape = IsSeriesShape(podcast);
        var query = new InternalItemsQuery
        {
            User = jellyfinUser,
            Recursive = true,
            // Episode ONLY under a Series (JF-611): no real storage shape puts an
            // Audio item under a Series ancestor (live-probed: zero Audio under
            // the Podcasts and Shows libraries, zero Series under Music), so an
            // Audio arm here would be dead predicate weight misdocumenting the
            // two-shape data model this resolver encodes. Both shapes take only
            // the newest child (Limit 1) and skip virtual placeholders: the only
            // consumer reads episodes[0] and queues a single item.
            IncludeItemTypes = isSeriesShape
                ? new[] { BaseItemKind.Episode }
                : new[] { BaseItemKind.Audio },
            Limit = 1,
            IsVirtualItem = false,
            OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
            DtoOptions = new DtoOptions(true)
        };
        if (isSeriesShape)
        {
            query.AncestorIds = new[] { podcast.Id };
        }
        else
        {
            query.ParentId = podcast.Id;
        }

        return query;
    }
}
