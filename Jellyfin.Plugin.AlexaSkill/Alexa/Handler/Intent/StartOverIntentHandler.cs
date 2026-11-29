using System;
using System.Collections.Generic;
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
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for AMAZON.StartOverIntent intents.
/// Restarts the currently playing item or the last-played item with progress when nothing is playing.
/// </summary>
public class StartOverIntentHandler : BaseHandler
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILiveTvStreamResolver _streamResolver;

    /// <summary>
    /// Round-3 review: the same-item re-launch below threads its manager into the
    /// chokepoint so the launch-token mint reads the same store the event handlers
    /// write (the JF-522 per-call idiom; null keeps the Plugin.Instance fallback).
    /// </summary>
    private readonly Alexa.Playback.DeviceQueueManager? _queueManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="StartOverIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="streamResolver">The live-TV stream resolver (PlaybackInfo URL for channel rejoins).</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    public StartOverIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILiveTvStreamResolver streamResolver,
        ILoggerFactory loggerFactory,
        Alexa.Playback.DeviceQueueManager? queueManager = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _streamResolver = streamResolver;
        _queueManager = queueManager;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.AmazonStartOver, StringComparison.Ordinal);
    }

    /// <summary>
    /// Restart the currently playing media, or the last-played item with progress when nothing is playing.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Skill response with playback directive or error message.</returns>
    public override async Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        string locale = GetLocale(request);
        BaseItem? item = session?.FullNowPlayingItem;

        Logger.LogDebug("StartOver: entered, hasNowPlaying={HasNowPlaying}", item != null);

        if (session == null)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoMediaPlaying", locale));
        }

        // Resolve the Jellyfin user for progress clearing
        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return userError;
        }

        // JF-986 (live round 2026-11-29): a StartOver arriving inside the open
        // pause window finds session state STRUCTURALLY absent: the pause's
        // AudioPlayer.Stop directive makes Amazon deliver PlaybackStopped, whose
        // stop report (ProgressReporter.ReportStopOrderedAsync -> core
        // SessionManager.RemoveNowPlayingItem) clears FullNowPlayingItem, while the
        // context's AudioPlayer token survives the stop (the documented resume
        // gotcha; the same source ResumeIntent's tier 1 trusts). The token
        // therefore fills the CLEARED-session shape ahead of the server-wide
        // progress fallback below, whose IsPlayed=false + position filters make a
        // sub-MinResumeDuration paused song invisible (the stop report marks it
        // Played), the live bug that restarted a stale in-progress audiobook
        // instead of the song paused seconds earlier. The token deliberately does
        // NOT override a PRESENT session item: on the JF-918 split-device
        // household an intent's context token is the lagging echo of whatever the
        // group is playing, while the session item is the launch-written current
        // one. The device-scoped token also names the item whoever played it, so a
        // multi-profile household restarts the device's item under this request's
        // api key (the exposure ResumeIntent's token tier already ships). The
        // token is parsed through the shared codec (JF-910 composite
        // |launch:/|sleep: tokens), materialized through the library, and gated on
        // the same kind ladder + content access the fallback query uses, so a
        // deleted item, a foreign kind, or a content-disabled kind falls through
        // to the fallback unchanged. This leg deliberately does NOT route through
        // PlaybackLaunchBuilder.ResolveCurrentPlayingItem (the JF-626 "one
        // resolver" for the currently-playing item): its
        // displacement/DTO/ledger-tail arms would change the legs this handler
        // must keep byte-identical, and it carries no kind-ladder/content-access
        // gate. A second pure gated token-first consumer is the hoist trigger
        // (the ItemKindLadder two-consumer precedent).
        if (item == null && StreamTokenCodec.TryGetItemId(context.AudioPlayer?.Token, out Guid tokenItemId))
        {
            // JF-991 (the displacement leg, mirrored minimally from
            // PlaybackLaunchBuilder.ResolveCurrentPlayingItem's displacement arm):
            // VideoApp launches (books/movies) never touch context.AudioPlayer.Token,
            // so a past AudioPlayer song's token persists on a screen device across a
            // later VideoApp launch. When the device ledger's recorded route is a
            // VideoApp family route AND its item id DIFFERS from the token, the token
            // is the lagging echo of a displaced stream, and filling it here would
            // restart the stale song instead of the VideoApp medium the ladder below
            // resolves. The resolver additionally gates the verdict on the ledger
            // item's kind classification; this leg keeps only the cheap route+id
            // guards and falls through to the EXISTING ladder (the server-wide
            // progress query, which answers the ledger item or the honest
            // not-found), so no DTO/ledger-tail arm is dragged in. The route
            // predicate is the ONE family membership helper
            // (DeviceQueueManager.IsVideoAppRoute, JF-894): a null route (the
            // pre-JF-568 legacy shape, music only ever AudioPlayer) and the plain
            // Audio route both keep the token filling, so the live-validated JF-986
            // Flex shape (song paused, bare "ricomincia", same song from 0) is
            // byte-identical, as is the ordinary Audio-routed queue-advance shape.
            if (TokenTierWasDisplaced(context, tokenItemId, out string? ledgerItemId, out DeviceQueueManager.LaunchRoute? ledgerRoute))
            {
                Logger.LogInformation(
                    "StartOver: AudioPlayer token item {TokenItemId} was displaced by the {Route} launch of ledger item {LedgerItemId}; the token fill is declined",
                    tokenItemId, ledgerRoute, ledgerItemId);
            }
            else
            {
                BaseItem? tokenCandidate = _libraryManager.GetItemById(tokenItemId);
                BaseItemKind? tokenKind = ItemKindLadder.TryKind(tokenCandidate);
                if (tokenKind != null && FilterByContentAccess(new[] { tokenKind.Value }).Length > 0)
                {
                    item = tokenCandidate!;
                    Logger.LogInformation(
                        "StartOver: resolved item {ItemName} ({ItemId}) from the AudioPlayer token (playerActivity {Activity})",
                        item.Name, item.Id, context.AudioPlayer?.PlayerActivity);
                }
            }
        }

        // If nothing currently playing, try to find last played item with progress
        if (item == null)
        {
            BaseItemKind[] contentTypes = FilterByContentAccess(new[] { BaseItemKind.Audio, BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.AudioBook });
            var (resumeItem, _) = FindLastPlayedItemWithProgress(jellyfinUser!, _libraryManager, _userDataManager, user, contentTypes);

            if (resumeItem == null)
            {
                return ResponseBuilder.Tell(ResponseStrings.Get("NoMediaToRestart", locale));
            }

            item = resumeItem;
            Logger.LogInformation("StartOver: found last-played item {ItemName} ({ItemId})", item.Name, item.Id);
        }

        // Live TV (JF-564): a "restart" of live TV is a rejoin of the live stream.
        // The static /Audio/{id}/stream endpoint the audio branch below would use
        // returns HTTP 500 for a live source, so the channel rides the SAME launch
        // block PlayChannel uses: ILiveTvStreamResolver resolution + VideoApp.Launch,
        // with the resolver's not-available Tell when the stream cannot be resolved.
        // Sits above the progress clear: a live source has no resume position, so the
        // channel must not pay the user-data read/write.
        if (item is MediaBrowser.Controller.LiveTv.LiveTvChannel)
        {
            if (IfFeatureDisabled(c => c.LiveTvEnabled, request) is { } liveTvDisabled)
            {
                return liveTvDisabled;
            }

            return await Launch.BuildChannelLaunchResponseAsync(
                _streamResolver, item, context, request, user, session, locale, cancellationToken).ConfigureAwait(false);
        }

        // JF-693 (code-review finding 2): the durable position clears ride a DELIVERED
        // restart only. The launch branches below can answer the JF-687 empty-secret
        // refusal Tell instead of a directive (the book concat, the episode remux and
        // the codec-routed transcode URLs are all token-gated), and a refused "start
        // over" must not destroy the user's saved position: zeroing PlaybackPositionTicks
        // and the book tracker is unrecoverable once the secret is fixed. None of the
        // launches reads the cleared state (every branch restarts from 0 by
        // construction), so clearing after the verdict is behavior-neutral on success.
        void ClearRestartedPosition()
        {
            UserItemData? userData = _userDataManager.GetUserData(jellyfinUser!, item);
            if (userData != null)
            {
                userData.PlaybackPositionTicks = 0;
                _userDataManager.SaveUserData(jellyfinUser!, item, userData, UserDataSaveReason.PlaybackProgress, CancellationToken.None);
            }

            // The tracker's high-water mark never decreases, so the stale position must be
            // dropped here or the next resume would jump back near where the user just
            // restarted from. Cleared for every successful restart (the tracker is only
            // READ under the books flag), so a flag-off restart cannot leave a stale mark
            // behind either.
            Plugin.Instance?.AudiobookPositionTracker?.Clear(AudiobookItems.ResolveTrackedBookKey(item, _libraryManager));
        }

        async Task<SkillResponse> BuildRestartLaunchAsync()
        {
            // NativeControlsForBooks (JF-563): restart a book from 0 through the same VideoApp
            // HLS entry PlayBook uses. BuildVideoAppAudioResponse routes a multi-chapter book
            // to the concat endpoint and a single-chapter one to the per-item endpoint whose
            // controller re-mints the chapter-scoped token, so no URL is hand-built here.
            // Gated at the caller, NOT in IsVideoAppLaunchItem: the predicate is the durable
            // movie-shaped kind list (its other callers must not treat a book as video) and
            // the flag is mutable config (the JF-499 W1 split; see ResumeIntentHandler).
            if (AudiobookItems.IsAudioBook(item)
                && Plugin.Instance?.Configuration?.NativeControlsForBooks == true)
            {
                return await Launch.BuildAudiobookVideoAppLaunchResponseAsync(
                    item.Id.ToString(),
                    item,
                    new PlainTextOutputSpeech(ResponseStrings.Get("RestartingContent", locale, item.Name)),
                    user,
                    context,
                    request,
                    _libraryManager).ConfigureAwait(false);
            }

            // Use VideoApp for movies/episodes, AudioPlayer for audio/audiobooks
            if (item is MediaBrowser.Controller.Entities.Movies.Movie
                or MediaBrowser.Controller.Entities.TV.Episode)
            {
                // JF-498 codec-routed source; JF-505 screenless-device gate (shared launch builder).
                // JF-501: the announce is spoken progressively (directive-only final response).
                // JF-586: on a screenless device (an Echo Dot) an EPISODE restart degrades
                // to the AudioPlayer audio-only launch instead of the screen-required
                // refusal (the progress was just cleared, so resumeTicks stays 0); a movie
                // keeps the capability refusal inside the shared builder.
                return await Launch.BuildEpisodeLaunchResponseAsync(
                    context,
                    request,
                    locale,
                    item,
                    user,
                    Launch.GetVideoAppLaunchUrl(item, user),
                    resumeTicks: 0,
                    new PlainTextOutputSpeech(ResponseStrings.Get("RestartingContent", locale, item.Name))).ConfigureAwait(false);
            }

            // JF-699 item 1: a token-gated refusal throws (RequestPipeline answers
            // it; a seek-mode music item delegates to the token-gated video-audio
            // endpoint inside the chokepoint).
            return Launch.BuildAudioPlayerResponse(
                PlayBehavior.ReplaceAll, Launch.GetStreamUrl(item.Id.ToString(), user), item.Id.ToString(), item, user, context,
                queueManager: _queueManager, libraryManager: _libraryManager);
        }

        SkillResponse restartResponse = await BuildRestartLaunchAsync().ConfigureAwait(false);

        // JF-693/JF-699: the durable position clears ride a DELIVERED restart only.
        // NOT tautological even post-JF-699: the episode/movie arm routes through
        // BuildEpisodeLaunchResponseAsync, which can answer the VideoRequiresScreen
        // capability Tell on a screenless device (a Tell, no directive); the JF-687
        // refusal now throws before this point, but the capability case still needs
        // the gate.
        if (!PlaybackLaunchBuilder.HasLaunchDirective(restartResponse))
        {
            return restartResponse;
        }

        ClearRestartedPosition();
        return restartResponse;
    }

    /// <summary>
    /// The JF-991 displacement predicate for the token fill above: does the device
    /// ledger record a VideoApp-family launch whose item id DIFFERS from the
    /// token's? Mirrors the cheap data-in-hand guards of
    /// PlaybackLaunchBuilder.ResolveCurrentPlayingItem's displacement arm
    /// (lastPlayedId present, non-empty token already implied by the caller,
    /// id mismatch, route not Audio) WITHOUT the resolver's ledger-item resolve
    /// and kind classification (this leg falls through to the ladder instead of
    /// returning the ledger item, so no DTO/ledger-tail arms are dragged). The
    /// ledger read rides the same null contract the resolver's
    /// ReadLastPlayedSnapshot defines once (deviceId present, the caller's
    /// queueManager falling back to Plugin.Instance's), inlined here because the
    /// helper is PlaybackLaunchBuilder-internal.
    /// </summary>
    /// <param name="context">The Alexa context (the device id keys the ledger).</param>
    /// <param name="tokenItemId">The item id the AudioPlayer token names.</param>
    /// <param name="ledgerItemId">The ledger's recorded item id when displaced.</param>
    /// <param name="ledgerRoute">The ledger's recorded launch route when displaced.</param>
    /// <returns>True when the ledger names a VideoApp-family route with a differing id.</returns>
    private bool TokenTierWasDisplaced(
        Context context,
        Guid tokenItemId,
        out string? ledgerItemId,
        out DeviceQueueManager.LaunchRoute? ledgerRoute)
    {
        ledgerItemId = null;
        ledgerRoute = null;
        string? deviceId = context.System?.Device?.DeviceID;
        DeviceQueueManager? ledgerManager = deviceId != null
            ? _queueManager ?? Plugin.Instance?.DeviceQueueManager
            : null;
        (ledgerItemId, ledgerRoute, _) = ledgerManager?.GetLastPlayedSnapshot(deviceId!) ?? (null, null, null);
        return ledgerItemId != null
            && Guid.TryParse(ledgerItemId, out Guid ledgerGuid)
            && ledgerGuid != tokenItemId
            && DeviceQueueManager.IsVideoAppRoute(ledgerRoute);
    }
}
