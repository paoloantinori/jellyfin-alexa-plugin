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
using MediaBrowser.Model.Session;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Microsoft.Extensions.Logging;
using VideoAppDirective = Jellyfin.Plugin.AlexaSkill.Alexa.Directive;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handles AMAZON.YesIntent during search disambiguation.
/// Plays the current match from the disambiguation state.
/// </summary>
public class YesIntentHandler : BaseHandler
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly DeviceQueueManager? _queueManager;
    private readonly IArtistIndex? _artistIndex;

    /// <summary>
    /// Initializes a new instance of the <see cref="YesIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface (JF-795: the book confirm leg's resume axis, consumed by the shared resolved-book play flow).</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="queueManager">Optional per-device queue manager (JF-514/JF-522: the launch-scope store behind the resume offset rebase and the directive-time base recording; JF-795: also the confirmed book's device-queue write and stored-position resume tier).</param>
    /// <param name="artistIndex">Optional in-memory artist index (JF-806: the confirm legs' warming gate; the artist index stands in for the shared cold database on the collection-fetch legs, the PlayAlbum gate's coarse precedent).</param>
    public YesIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory,
        DeviceQueueManager? queueManager = null,
        IArtistIndex? artistIndex = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _queueManager = queueManager;
        _artistIndex = artistIndex;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        return request is IntentRequest intentRequest
            && string.Equals(intentRequest.Intent.Name, IntentNames.AmazonYes, StringComparison.Ordinal);
    }

    /// <summary>
    /// Handle without session attributes - no disambiguation in progress.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the async operation.</returns>
    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        Logger.LogDebug("Yes: no session attributes, responding with unexpected-yes");
        return Task.FromResult(ResponseBuilder.Tell(ResponseStrings.Get("UnexpectedYes", GetLocale(request))));
    }

    /// <summary>
    /// Handle with session attributes - resolve resume confirmation, pagination, or disambiguation.
    /// Resume confirmation takes priority over pagination, which takes priority over disambiguation.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="sessionAttributes">The session attributes containing disambiguation, pagination, or resume state.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the async operation.</returns>
    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, Dictionary<string, object>? sessionAttributes, CancellationToken cancellationToken)
    {
        string locale = GetLocale(request);

        // JF-806 (point-lookup decisions, recorded so a future warming sweep knows
        // these were judged, not missed): the resume confirmation and the
        // pagination continuation below both run BEFORE the disambiguation legs
        // and resolve only bounded point lookups (one GetItemById plus the launch
        // build; the pagination page's item IDs via the SAME shared helper the
        // ungated ShowMoreIntent twin rides), so neither carries a warming gate;
        // their intent-handler twins are Layer-1 ungated too.

        // Check for resume confirmation first
        var resumeState = ResumeHelper.ReadState(sessionAttributes);
        if (resumeState != null)
        {
            Logger.LogDebug("Yes: confirming resume, itemId={ItemId}, offsetMs={OffsetMs}", resumeState.ItemId, resumeState.OffsetMs);
            return HandleResumeConfirmation(resumeState, user, session, context, locale);
        }

        // Check for active pagination state - "yes" acts as "show more"
        var paginationState = ListPaginationHelper.ReadState(sessionAttributes);
        if (paginationState != null)
        {
            Logger.LogDebug("Yes: continuing pagination type={ListType}", paginationState.Type);
            return HandlePaginationContinuation(paginationState, context, user, locale);
        }

        var state = DisambiguationHelper.ReadState(sessionAttributes);
        if (state == null)
        {
            Logger.LogDebug("Yes: no disambiguation state, responding with unexpected-yes");
            return Task.FromResult(ResponseBuilder.Tell(ResponseStrings.Get("UnexpectedYes", locale)));
        }

        var (matches, index, mediaType) = state.Value;
        if (index < 0 || index >= matches.Count)
        {
            Logger.LogDebug("Yes: disambiguation index {Index} out of range (count={MatchCount})", index, matches.Count);
            return Task.FromResult(ResponseBuilder.Tell(ResponseStrings.Get("UnexpectedYes", locale)));
        }

        // JF-1001: the ORIGIN ACTION behind the ask (enqueue/play_next for the
        // queue intents' asks, play for every other ask and for the action-less
        // in-flight sessions created before the deploy).
        string action = DisambiguationHelper.ReadAction(sessionAttributes);

        Logger.LogDebug("Yes: confirming disambiguation, mediaType={MediaType}, index={Index}, matchCount={MatchCount}, action={Action}", mediaType, index, matches.Count, action);

        // JF-1001 defensive: a non-play action is minted only by the song-only
        // queue intents (AddToQueue/PlayNext), so no other media type can carry
        // one from today's call sites. A future producer that breaks that
        // contract falls through to the play arms here (logged loudly) instead
        // of misrouting the confirm: the queue completions below are song-shaped.
        if (action != DisambiguationHelper.ActionPlay && mediaType != DisambiguationHelper.MediaTypeSong)
        {
            Logger.LogWarning(
                "Yes: non-play disambiguation action {Action} arrived on media type {MediaType}; no queue arm exists for it, playing instead",
                action, mediaType);
            action = DisambiguationHelper.ActionPlay;
        }

        if (!Guid.TryParse(matches[index].Id, out Guid itemId))
        {
            Logger.LogWarning("Invalid GUID format in disambiguation state: {Id}", matches[index].Id);
            // JF-994 review fix: the disambiguation-confirm path is also reached
            // from APL list taps (AplUserEventRequest), which is NOT an
            // IntentRequest; a hard cast here threw InvalidCastException on the
            // tap not-found. A tap request carries no slots to log, so when the
            // pattern match fails the miss line is skipped and the Tell is unchanged.
            if (request is IntentRequest missIntent)
            {
                LogMiss("MediaNotFound", missIntent);
            }

            return Task.FromResult(MissTellAnyRequest("MediaNotFound", locale));
        }

        BaseItem? item = _libraryManager.GetItemById(itemId);
        if (item == null)
        {
            // Same APL-tap shape as the invalid-GUID arm above: the request may
            // be an AplUserEventRequest, not an IntentRequest.
            if (request is IntentRequest missIntent)
            {
                LogMiss("MediaNotFound", missIntent);
            }

            return Task.FromResult(MissTellAnyRequest("MediaNotFound", locale));
        }

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, session.UserId, locale);
        if (userError != null)
        {
            return Task.FromResult<SkillResponse>(userError);
        }

        // JF-361: AudioBook items arrive with MediaTypeAlbum label (PlayBook disambiguation reuses
        // it). Route to the audiobook playback path instead of PlayAlbum. JF-793 code-review F1:
        // the payload can also be the book FOLDER itself (the candidate normalization emits
        // folder ids for multi-chapter books), and a Folder is not an AudioBook, so the bare
        // IsAudioBook gate misrouted those confirms into the PlayAlbum arm (unpaged whole-book
        // queue, no resume, no device queue, plain AudioPlayer under NativeControlsForBooks);
        // IsBookDisambiguationPayload covers both payload shapes while MusicAlbums stay on the
        // album leg. JF-795: the confirm rides the head's ONE resolved-book play flow (the
        // PodcastEpisodeResolver precedent), so the queue completeness (the JF-673/JF-674
        // continuation mint and the device queue) and the resume decision (page scan plus the
        // JF-793 finding-4 deep-resume re-slice) cannot drift from the direct ask; this
        // delegation returns the shared flow's task directly (the announcing launch builders
        // inside it are async), the sync play paths keep the Task.FromResult shape.
        if (mediaType == DisambiguationHelper.MediaTypeAlbum && AudiobookItems.IsBookDisambiguationPayload(item))
        {
            // JF-611 podcast-leg shape (adopted by the JF-795 /simplify round): the
            // feature flag gates here too, so a book prompt opened before an admin
            // disabled books cannot launch through the confirm (the confirm-must-
            // match-ask rule extends to the disabled answer the direct ask gives).
            SkillResponse? booksDisabled = IfFeatureDisabled(c => c.BooksEnabled, request);
            if (booksDisabled != null)
            {
                return Task.FromResult(booksDisabled);
            }

            // JF-806 warming axis (folded from the JF-805 gate marker; premise
            // updated by JF-807): the confirm rides the same resolved-book
            // composition as the direct ask (paged chapter fetch plus per-chapter
            // UserData reads), a cold-database surface during the post-restart
            // index load; the artist index stands in for the shared cold database
            // (the PlayAlbum Layer-1 gate's coarse precedent, no dedicated book
            // index existing). Since JF-807 the book ASK carries the same Layer-1
            // gate on the same stand-in index, so the ask and this confirm answer
            // identically in the warming window (the asymmetry this leg's original
            // comment documented is closed). Ordered AFTER the books gate, the
            // ask's own order, so the warming+disabled intersection answers the
            // FeatureDisabled Tell on both sides. Tradeoff every confirm-leg
            // warming gate shares (JF-806 code-review F5): the refusal's
            // session-ending Tell drops the disambiguation attributes (the JF-387
            // rule forbids attributes on terminal responses), so a restart mid
            // prompt costs the user one re-invoke once the load window passes.
            GuardIndexReady(_artistIndex);

            Logger.LogDebug("Yes: routing AudioBook item {ItemId} to audiobook playback", itemId);
            return AudiobookPlayResolver.PlayBookAsync(
                _libraryManager, Launch, Logger, "Yes",
                item, spokenBookName: null, jellyfinUser!, user, session, context, request, locale,
                _userDataManager, _queueManager, cancellationToken);
        }

        // JF-805: the MusicAlbum confirm rides the head's ONE album play flow
        // (AlbumPlayService.BuildAlbumPlayResponseAsync, the JF-795 book pattern /
        // PodcastEpisodeResolver precedent chain), so the confirm inherits the
        // initial page, the resume scan (in-page and the JF-796 deep resume),
        // the JF-625 tracker override, the continuation mint, and the
        // device-queue write from the ONE composition and cannot drift from the
        // direct ask. The composition re-fetches the track page (the books'
        // JF-795 answer: the routing branch rides the head's own fetch flow; the
        // disambiguation state carries only id/name pairs, so nothing
        // prefetched is wasted). The music gate keeps the disabled answer
        // identical to the direct ask's (the JF-611/JF-795 shape). The JF-803
        // divergence axes live INSIDE the composition and ride along.
        if (mediaType == DisambiguationHelper.MediaTypeAlbum
            && item is MediaBrowser.Controller.Entities.Audio.MusicAlbum)
        {
            // JF-806 warming axis (folded from the JF-805 gate marker): the routed
            // composition runs the ask's full cold-database surface (the paged
            // fetch, the JF-796 deep unpaged re-scan, the per-track UserData
            // reads), so the confirm pays the same Layer-1 refusal the direct ask
            // pays at entry (PlayAlbumIntentHandler; the artist index as the
            // coarse stand-in for the shared cold database). Warming BEFORE the
            // music gate, the ask's own order, so the warming+disabled
            // intersection answers the same SkillWarmingUp Tell the ask does.
            GuardIndexReady(_artistIndex);

            SkillResponse? musicDisabled = IfMediaTypeDisabled(c => c.MusicEnabled, request);
            if (musicDisabled != null)
            {
                return Task.FromResult(musicDisabled);
            }

            Logger.LogDebug("Yes: routing MusicAlbum item {ItemId} to the shared album play flow", itemId);
            return AlbumPlay.BuildAlbumPlayResponseAsync(
                item,
                jellyfinUser!,
                user,
                session,
                context,
                locale,
                _libraryManager,
                _userDataManager,
                _queueManager,
                "Yes",
                announcement: null,
                request: request,
                cancellationToken);
        }

        // JF-806 (point-lookup decision, the song leg's twin): the video confirm
        // launches the ALREADY-RESOLVED item and issues no library query, so it
        // carries no warming gate; its ask (PlayVideo) is Layer-1 ungated too.
        // JF-865: the video flag gates here (the books/podcasts legs' shape): since
        // the cross-media video OFFER can open a video disambiguation while video
        // is enabled, an admin disabling it mid-prompt must not let the confirm
        // launch what the direct ask now refuses.
        if (mediaType == DisambiguationHelper.MediaTypeVideo)
        {
            SkillResponse? videoDisabled = IfFeatureDisabled(c => c.VideoPlaybackEnabled, request);
            if (videoDisabled != null)
            {
                return Task.FromResult(videoDisabled);
            }

            return PlayVideo(item, user, session, locale, context, request);
        }

        // JF-599/JF-605: the podcast disambiguation confirm rides the same
        // shared resolve-to-launch tail as the intent handler, so "yes" can never
        // dead-end a multi-match podcast prompt. Fresh play, offset 0.
        // JF-611 review: the feature flag gates here too (a prompt opened before
        // an admin disabled podcasts must not launch through the confirm).
        if (mediaType == DisambiguationHelper.MediaTypePodcast)
        {
            SkillResponse? podcastsDisabled = IfFeatureDisabled(c => c.PodcastsEnabled, request);
            if (podcastsDisabled != null)
            {
                return Task.FromResult(podcastsDisabled);
            }

            // WARMING DECISION (JF-806 gate-marker tail F1): this leg stays warming-ungated
        // by the database-surface criterion - PodcastEpisodeResolver.BuildLatestEpisodeQuery
        // is Recursive but Limit=1, a bounded point lookup, not a cold-library scan (the
        // collection-fetch legs above carry the gate; this record closes the decision set).
        return Util.PodcastEpisodeResolver.PlayLatestEpisodeAsync(
                _libraryManager, Launch, Logger, "YesPodcastEpisodes", item, jellyfinUser!, user, session, context, locale,
                cancellationToken: cancellationToken);
        }

        // JF-806: the artist confirm leg. The music gate is the JF-467 ask gate
        // (PlayArtistSongs gates MusicEnabled at entry; the disabled answer is
        // byte-identical through the shared IfMediaTypeDisabled call), ordered
        // BEFORE the warming gate exactly as the ask orders them, so the
        // warming+disabled intersection answers MediaTypeNotAvailable like the
        // ask. The warming gate then refuses the leg's UNPAGED whole-catalog
        // ArtistIds query during the post-restart index load (the heaviest
        // cold-database surface any confirm leg runs; PlayArtistSongs pays the
        // same Layer-1 gate).
        if (mediaType == DisambiguationHelper.MediaTypeArtist)
        {
            SkillResponse? musicDisabled = IfMediaTypeDisabled(c => c.MusicEnabled, request);
            if (musicDisabled != null)
            {
                return Task.FromResult(musicDisabled);
            }

            GuardIndexReady(_artistIndex);
            return Task.FromResult(PlayArtist(item, jellyfinUser!, user, session, locale, context));
        }

        // JF-806: the song confirm leg's music gate (PlaySong's JF-467 ask gate;
        // a prompt opened before an admin disabled music must not launch through
        // the confirm). NO warming gate by decision: the leg's database surface
        // is the already-resolved single item (BuildSingleSongResponse issues no
        // library query), so the ask's Layer-1 gate protects only the search the
        // confirm has already completed; over-gating would refuse a bounded
        // path that works during the warming window. Bounded consequence
        // (JF-806 code-review F3): in the warming+disabled intersection the ask
        // answers SkillWarmingUp (its Layer-1 gates precede its music gate) while
        // this confirm answers MediaTypeNotAvailable; both are terminal refusals
        // differing only in the spoken string, and gating by database surface
        // rather than by ask-order mimicry is the deliberate choice here.
        if (mediaType == DisambiguationHelper.MediaTypeSong)
        {
            // JF-1001: an ask opened by a queue intent confirms into that
            // intent's completion, through the ONE confirmed-song queue-add
            // helper the direct intents run after their own resolution (the
            // confirm-must-match-ask rule: "aggiungi alla coda X" plus "sì"
            // appends to the queue instead of playing with ReplaceAll, and
            // "X come prossimo" inserts behind the current item). The branches
            // sit ABOVE the play arm's books/music gates: the asking intents
            // gate ONLY QueueManagementEnabled (never music, never books), so
            // the confirm mirrors the ask's own gate set and ordering.
            if (action == DisambiguationHelper.ActionEnqueue || action == DisambiguationHelper.ActionPlayNext)
            {
                SkillResponse? queueDisabled = IfFeatureDisabled(c => c.QueueManagementEnabled, request);
                if (queueDisabled != null)
                {
                    return Task.FromResult(queueDisabled);
                }

                bool enqueue = action == DisambiguationHelper.ActionEnqueue;
                return Task.FromResult(CompleteConfirmedQueueAdd(
                    session,
                    context,
                    item,
                    user,
                    locale,
                    _queueManager,
                    enqueue ? DeviceQueueManager.QueueInsertPlacement.End : DeviceQueueManager.QueueInsertPlacement.AfterCurrent,
                    enqueue ? "AddedToQueue" : "PlayNextConfirmed",
                    enqueue ? "YesEnqueue" : "YesPlayNext"));
            }

            // JF-802 (shape a, gate-only): a BOOK-shaped payload can arrive under
            // the song discriminator (Jellyfin types AudioBook as an Audio
            // derivative, so FindSong's song search matches single-file books and
            // labels the prompt MediaTypeSong); with books disabled the "yes" used
            // to launch it through the song arm while the direct ask (PlayBook's
            // BooksEnabled entry gate, before the slot is even read) refused. The
            // flag read comes first so the IsAudioBookOrChapter ancestor walk (the
            // book identity on this arm, the same anchor the end-of-book decision
            // uses) runs ONLY on the disabled path. GATE-MARKER TAIL F1 CORRECTION
            // of the first cut's claim: with books disabled, EVERY plain-song
            // confirm DOES enter the verdict and pays the walk's ancestor lookups
            // (up to 3 GetItemById) before falling through to the song play - the
            // correctness trade is deliberate (the gate must fire on book-shaped
            // items), the lookups are bounded point reads, and the enabled path
            // pays zero. Ordered books-first on a book-shaped item so the
            // both-flags-off intersection answers FeatureDisabled like the book ask
            // (whose entry gate never consults music). Routing a confirmed
            // single-file book to the book leg's
            // resume/continuation machinery instead is the filed deeper follow-up
            // (shape b); with books ON this arm still launches it through
            // BuildSingleSongResponse.
            if (Plugin.Instance?.Configuration is { BooksEnabled: false }
                && AudiobookItems.IsAudioBookOrChapter(item, _libraryManager))
            {
                SkillResponse? booksDisabled = IfFeatureDisabled(c => c.BooksEnabled, request);
                if (booksDisabled != null)
                {
                    return Task.FromResult(booksDisabled);
                }
            }

            SkillResponse? musicDisabled = IfMediaTypeDisabled(c => c.MusicEnabled, request);
            if (musicDisabled != null)
            {
                return Task.FromResult(musicDisabled);
            }

            return Task.FromResult(PlaySong(item, user, session, context, locale));
        }

        SkillResponse response = mediaType switch
        {
            DisambiguationHelper.MediaTypeAlbum => PlayAlbum(item, jellyfinUser!, user, session, locale, context, request),
            // WARMING + MUSIC DECISIONS (JF-806 gate-marker tail F1, the warming half
            // closed by JF-808): the playlist arm still carries NO music gate by
            // design (the ask gates nothing on the flag axis, verified across
            // PlayPlaylistIntentHandler/ShufflePlayIntentHandler; playlists are
            // cross-type always-allowed), but since JF-808 the WARMING axis is gated
            // inside the arm's method, before its recursive unpaged MediaTypes=Audio
            // fetch, matching the asks' Layer-1 gate on the same stand-in index.
            DisambiguationHelper.MediaTypePlaylist => PlayPlaylist(item, jellyfinUser!, user, session, locale, context),
            _ => MediaNotFoundTell(request, locale)
        };

        return Task.FromResult(response);
    }

    /// <summary>
    /// JF-994: the disambiguation-confirm switch's default arm (an unknown
    /// media type reaching the confirm), extracted so the miss line lands next
    /// to the Tell it measures like every other miss site. JF-994 review fix:
    /// the request can also be an APL tap (AplUserEventRequest), so the miss
    /// line logs only when the pattern match finds an IntentRequest and the
    /// graceful MediaNotFound Tell is returned either way.
    /// </summary>
    /// <param name="request">The skill request (the confirming intent or the APL tap).</param>
    /// <param name="locale">The request locale.</param>
    /// <returns>The MediaNotFound Tell.</returns>
    private SkillResponse MediaNotFoundTell(Request request, string locale)
    {
        if (request is IntentRequest missIntent)
        {
            LogMiss("MediaNotFound", missIntent);
        }

        // JF-999 consistency: the MissTell sites that speak MediaNotFound carry
        // the capability hint with the flag on; these arms speak the same
        // sentence and must match (the append needs no IntentRequest, so the
        // APL-tap shape is preserved).
        return MissTellAnyRequest("MediaNotFound", locale);
    }

    /// <summary>
    /// Handle pagination continuation: "yes" acts as "show more" when pagination state is active.
    /// </summary>
    private Task<SkillResponse> HandlePaginationContinuation(
        ListPaginationHelper.PaginationState paginationState,
        Context context,
        Entities.User user,
        string locale)
    {
        return Task.FromResult(ListPaginationHelper.BuildNextPageResponse(_libraryManager, paginationState, locale));
    }

    /// <summary>
    /// Handle resume confirmation: play the stored item from the stored offset.
    /// </summary>
    private Task<SkillResponse> HandleResumeConfirmation(
        ResumeHelper.ResumeState resumeState,
        Entities.User user,
        SessionInfo session,
        Context context,
        string locale)
    {
        BaseItem? item = null;
        if (Guid.TryParse(resumeState.ItemId, out Guid itemGuid))
        {
            item = _libraryManager.GetItemById(itemGuid);
        }

        if (item == null)
        {
            Logger.LogWarning("ResumeConfirmation: could not find item {ItemId}", resumeState.ItemId);
            return Task.FromResult(MissTellAnyRequest("MediaNotFound", locale));
        }

        string itemId = item.Id.ToString();
        // JF-693: the now-playing write and the resume announces below ride a
        // DELIVERED launch (the builder can answer the JF-687 empty-secret refusal
        // Tell instead of a directive; the refusal must not leave a phantom
        // now-playing behind nor be spoken over).

        // Audiobook resume via VideoApp resume playlist (keeps the seek bar). The position
        // slices the playlist via ?start= (ExoPlayer ignores #EXT-X-START); VideoApp.Launch has no offset param.
        if (resumeState.UseResumePlaylist)
        {
            long offeredTicks = TimeSpan.FromMilliseconds(Math.Min(resumeState.OffsetMs, int.MaxValue)).Ticks;
            string bookKey = AudiobookItems.ResolveTrackedBookKey(item, _libraryManager);
            // Tracker cleared between offer and confirm: fall back to the offered offset.
            long startTicks = ResumeMath.GetAudiobookStartTicks(bookKey, offeredTicks);

            // JF-699 item 1: the builder either threw the StreamTokenNotConfigured
            // refusal (RequestPipeline answers it; nothing below runs) or delivered
            // the launch, so the JF-693 verdict wrapper is gone and the state/announce
            // writes simply follow the launch.
            SkillResponse response = Launch.BuildAudiobookResumeResponse(item, startTicks, user, context, _libraryManager);

            session.FullNowPlayingItem = item;
            PlaybackLaunchBuilder.AttachAnnounceIfLaunched(
                response,
                _config.ResumeAnnounceTitle
                    ? SpeechBuilder.BuildOutputSpeech("ResumingSsml", "Resuming", locale, item.Name ?? ResponseStrings.Get("UnknownMedia", locale))
                    : SpeechBuilder.BuildOutputSpeech("ResumeBriefSsml", "ResumeBrief", locale));
            return Task.FromResult(response);
        }

        int offsetMs = (int)Math.Min(resumeState.OffsetMs, int.MaxValue);
        string? deviceId = context?.System?.Device?.DeviceID;

        // JF-514/JF-520/JF-522 provenance gate, shared with the ResumeIntent tail via
        // PlaybackLaunchBuilder.ResolveResumedAudioLaunch: the flag tells the helper which
        // timeline the offset counts (true = device-derived/stream-relative ->
        // rebase against the launch-scoped base, or drop to restart when none).
        // The ONLY seed that still flags stream-relative is the AudioPlayer-context
        // seed (Amazon wrote the offset; stream-relative by platform contract);
        // the device-last-played seed stopped flagging in JF-522 because the event
        // writers now persist item-absolute positions. Seed-binding (rebasing at the
        // offer seed and deleting the flag) stays REJECTED: the flag's remaining
        // consumer needs confirm-time base reads, and offers can outlive plugin
        // restarts that change what the base store holds.
        //
        // JF-507: the helper's resolve is the shared codec-gated audio-launch
        // decision. An EAC3-family video item resumed on the audio path (the
        // 2026-09-06 corr=f0240020 Dot incident: raw static audio died at 1ms)
        // routes to the audio-only episode HLS transcode with the offset baked
        // into the URL (?start=) and directive offset 0.
        AudioLaunchSource source = Launch.ResolveResumedAudioLaunch(
            item, itemId, user, offsetMs, resumeState.OffsetIsStreamRelative, deviceId, _queueManager, "ResumeConfirmation");
        SkillResponse standardResponse = Launch.BuildAudioPlayerResponse(
            PlayBehavior.ReplaceAll,
            source,
            itemId,
            item,
            user,
            context,
            queueManager: _queueManager,
            libraryManager: _libraryManager);

        // JF-699 item 1: throw-or-launch (the JF-507 transcode-routed source can be
        // token-gated; a refusal throws and RequestPipeline answers it, so nothing
        // below runs on it) - the state write and resume announce simply follow the
        // delivered launch.
        session.FullNowPlayingItem = item;

        // Replace default speech with resume announcement
        PlaybackLaunchBuilder.AttachAnnounceIfLaunched(
            standardResponse,
            _config.ResumeAnnounceTitle
                ? SpeechBuilder.BuildOutputSpeech(
                    "ResumingSsml", "Resuming", locale, item.Name ?? ResponseStrings.Get("UnknownMedia", locale))
                : SpeechBuilder.BuildOutputSpeech("ResumeBriefSsml", "ResumeBrief", locale));

        return Task.FromResult(standardResponse);
    }

    private SkillResponse PlaySong(BaseItem song, Entities.User user, SessionInfo session, Context context, string locale)
    {
        // JF-440: the ONE single-song play shape (adds the stale-continuation clear
        // the other sites already had).
        return CrossMedia.BuildSingleSongResponse(song, user, session, context, locale);
    }

    private SkillResponse PlayAlbum(BaseItem album, Jellyfin.Database.Implementations.Entities.User jellyfinUser, Entities.User user, SessionInfo session, string locale, Context? context, Request request)
    {
        // JF-806 warming axis, the gate-marker tail F3 shape extended: the defensive
        // arm's unpaged track queries are the same cold-database surface the routed
        // leg gates, so a future producer cannot re-open the warming axis either
        // (warming first, mirroring the routed leg's ask-parity order).
        GuardIndexReady(_artistIndex);

        // Gate-marker tail F3: the defensive arm carries the SAME music-disabled gate
        // the routed branch pays, so the future-producer scenarios this method's own
        // comment names (the routing intercept removed, a new direct caller) cannot
        // silently re-open the disabled axis the JF-805 unification closed.
        SkillResponse? musicDisabled = IfMediaTypeDisabled(c => c.MusicEnabled, request);
        if (musicDisabled != null)
        {
            return musicDisabled;
        }

        // JF-805: the MusicAlbum confirm routes through the ONE album play flow
        // (AlbumPlayService.BuildAlbumPlayResponseAsync) ABOVE, so this method now
        // serves the DEFENSIVE payloads only, and no live producer reaches it:
        // book payloads (AudioBook items and non-MusicAlbum FOLDERS,
        // IsBookDisambiguationPayload) route to PlayBookAsync, MusicAlbums route
        // to the shared composition, and PlayAlbum's own disambiguation matches
        // are MusicAlbum-only. What remains below is kept verbatim as the
        // belt-and-braces enumeration for a FUTURE DIRECT CALLER (a new call
        // site handing this method a MusicAlbum, or the routing intercept
        // above being removed; the JF-361/JF-672 defensive-leg convention):
        // the JF-767 Finding A MusicAlbum enumeration through the album
        // builder's JF-338 retry triple, the chapters sibling with its
        // MediaTypes=Audio axis (the JF-361 kind discipline
        // IncludeItemTypes=Audio would drop), and the single-file fallback;
        // never a private initializer with the refuted AlbumTrackOrder
        // composite.
        bool isMusicAlbum = album is MediaBrowser.Controller.Entities.Audio.MusicAlbum;
        var tracksQuery = isMusicAlbum
            ? QueueContinuationFetcher.BuildScopedAlbumTracksQueryUnpaged(
                jellyfinUser, user, _libraryManager, Logger, album.Id, byAlbumIds: false)
            : QueueContinuationFetcher.BuildScopedAudiobookChaptersQueryUnpaged(
                jellyfinUser, user, _libraryManager, Logger, album.Id);

        IReadOnlyList<BaseItem> albumItems = _libraryManager.GetItemList(tracksQuery);

        // JF-338 retry, MusicAlbum only (mirrors AlbumPlayService's head fallback): for
        // split / multi-disc / malformed-folder albums the folder-based ParentId query
        // returns 0 even when the tracks exist (the track's Album metadata still links
        // them), so a confirmed disambiguation would answer NoSongsInAlbum while the direct
        // ask plays. Query by album membership instead.
        if (albumItems.Count == 0 && isMusicAlbum)
        {
            albumItems = _libraryManager.GetItemList(
                QueueContinuationFetcher.BuildScopedAlbumTracksQueryUnpaged(
                    jellyfinUser, user, _libraryManager, Logger, album.Id, byAlbumIds: true));
        }

        // JF-361: single-file audiobooks (AudioBook items that ARE the audio track, with no
        // child chapters) would answer "NoSongsInAlbum" here, so fall back to treating the
        // item as its own single track, matching PlayBookIntentHandler's single-file logic.
        // DEFENSIVE-ONLY today (JF-672 gate-marker correction): an AudioBook confirm routes
        // to PlayBook() above before PlayAlbum, so nothing reaches this fallback with a
        // book; it guards a future producer (or the JF-791 folder resolution) that hands
        // this path a single-file book.
        if (albumItems.Count == 0 && album is MediaBrowser.Controller.Entities.IHasMediaSources)
        {
            albumItems = new List<BaseItem> { album };
        }

        // JF-980: the confirmed-set filter (rationale on
        // CopyPlayableAudioLaunchItems): the head launch below rides the
        // JF-921-gated chokepoint and the queue commits the whole set, so a
        // blocked track is skipped here instead of refusing the confirmed ask;
        // an all-blocked set falls to the existing NoSongsInAlbum Tell.
        albumItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(albumItems, Logger, "YesAlbum");

        if (albumItems.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoSongsInAlbum", locale, album.Name));
        }

        List<QueueItem> queueItems = albumItems.Select(i => new QueueItem { Id = i.Id }).ToList();
        string itemId = albumItems[0].Id.ToString();
        // JF-625: a confirmed MUSIC album plays the whole-album concat stream in seek
        // mode, same as a direct PlayAlbum request (the parallel-dispatch rule; a
        // confirm must not produce a different seek bar than the original ask).
        // MusicAlbum only: the JF-361 single-file audiobooks that also arrive here
        // have a non-album ParentId and must not build a collection URL.
        Guid? collectionParent = album is MediaBrowser.Controller.Entities.Audio.MusicAlbum ? album.Id : null;
        // JF-699 item 5 (code-review F2): launch build BEFORE the session writes; the
        // MusicAlbum leg mints the token-gated concat URL, so a JF-687 refusal must
        // not leave a phantom queue/now-playing behind (AlbumPlayService's ordering).
        SkillResponse response = Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(itemId, user), itemId, albumItems[0], user, context, collectionParentId: collectionParent);
        session.NowPlayingQueue = queueItems;
        session.FullNowPlayingItem = albumItems[0];
        return response;
    }

    private SkillResponse PlayArtist(BaseItem artist, Jellyfin.Database.Implementations.Entities.User jellyfinUser, Entities.User user, SessionInfo session, string locale, Context? context)
    {
        var artistQuery = new InternalItemsQuery()
        {
            User = jellyfinUser,
            Recursive = true,
            // JF-358: MediaTypes does not constrain an ArtistIds query (entire audio
            // library on 10.11.x, zero rows at offset on 12.x); use IncludeItemTypes.
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            // JF-690 (code-review finding): align the confirm leg with the direct
            // play paths (PlayArtistSongsIntentHandler, CrossMediaFallback), which
            // all order by popularity: an unsorted query started the confirm on an
            // arbitrary DB-order track. Deliberately NO Limit: this confirm plays
            // the artist's WHOLE catalog as the queue (the direct paths page via
            // QueueContinuationStore, which this confirm leg does not wire).
            OrderBy = CrossMediaFallback.PopularitySort,
            DtoOptions = new DtoOptions(true),
            ArtistIds = new[] { artist.Id }
        };
        ApplyLibraryFilter(artistQuery, user, _libraryManager);

        // JF-980: the confirmed-set filter (rationale on
        // CopyPlayableAudioLaunchItems): the head launch below rides the
        // JF-921-gated chokepoint and the queue commits the whole catalog, so a
        // blocked track is skipped here instead of refusing the confirmed ask;
        // an all-blocked catalog falls to the existing NoSongsForArtist Tell.
        List<BaseItem> playableItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(
            _libraryManager.GetItemList(artistQuery),
            Logger,
            "YesArtist");

        if (playableItems.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("NoSongsForArtist", locale, artist.Name));
        }

        List<QueueItem> queueItems = playableItems.Select(i => new QueueItem { Id = i.Id }).ToList();
        string itemId = playableItems[0].Id.ToString();

        // JF-699 item 5: launch build BEFORE the now-playing writes (the ordering
        // policy lives on EnsureStreamTokenDeliverable).
        SkillResponse response = Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(itemId, user), itemId, playableItems[0], user, context, libraryManager: _libraryManager);
        session.NowPlayingQueue = queueItems;
        session.FullNowPlayingItem = playableItems[0];
        return response;
    }

    private async Task<SkillResponse> PlayVideo(BaseItem video, Entities.User user, SessionInfo session, string locale, Context context, Request request)
    {
        // JF-498 codec-routed source; JF-505 screenless-device gate (shared launch builder).
        // JF-501: the announce is spoken progressively (directive-only final response).
        // JF-587: the episode screenless degrade (audio-only on Dots); movies keep
        // the capability refusal inside the builder. Fresh play: no resume ticks.
        // JF-699 item 5: the session writes follow the launch build (the ordering
        // policy lives on EnsureStreamTokenDeliverable; the codec-routed source is
        // token-gated).
        SkillResponse response = await Launch.BuildEpisodeLaunchResponseAsync(
            context,
            request,
            locale,
            video,
            user,
            Launch.GetVideoAppLaunchUrl(video, user),
            resumeTicks: 0,
            SpeechBuilder.BuildNowPlayingSpeech(video.Name, locale, Launch.GetAnnounceNowPlaying(user))).ConfigureAwait(false);
        // JF-714/JF-718: the video confirm arm's now-playing writes ride a DELIVERED
        // launch; the rationale lives on AttachNowPlayingIfLaunched.
        PlaybackLaunchBuilder.AttachNowPlayingIfLaunched(response, session, video);
        return response;
    }

    private SkillResponse PlayPlaylist(BaseItem playlist, Jellyfin.Database.Implementations.Entities.User jellyfinUser, Entities.User user, SessionInfo session, string locale, Context? context)
    {
        // JF-808 warming axis (the F3-inside-the-method shape, so a future direct
        // caller cannot re-open it either): the arm's cold surface is the
        // recursive UNPAGED MediaTypes=Audio whole-track fetch below (and the
        // queue build over it), the same cold-database cost the direct asks
        // (PlayPlaylistIntentHandler/ShufflePlayIntentHandler) pay their Layer-1
        // gate for; the artist index stands in for the shared cold database on
        // the SAME index the asks gate, so the confirm-must-match-ask rule
        // extends to the warming answer.
        GuardIndexReady(_artistIndex);

        IReadOnlyList<BaseItem> playlistItems = ((Folder)playlist).GetItemList(new InternalItemsQuery()
        {
            User = jellyfinUser,
            Recursive = true,
            MediaTypes = new[] { MediaType.Audio },
            DtoOptions = new DtoOptions(true),
        });

        // JF-980 (code-review round): the same confirmed-set filter the album and
        // artist arms above received (rationale on CopyPlayableAudioLaunchItems):
        // this arm is the same live list-head shape off the same mediaType switch,
        // so a blocked track is skipped instead of refusing the confirmed ask and
        // never reaches the committed queue; an all-blocked playlist falls to the
        // existing PlaylistEmpty Tell.
        playlistItems = PlaybackLaunchBuilder.CopyPlayableAudioLaunchItems(playlistItems, Logger, "YesPlaylist");

        if (playlistItems.Count == 0)
        {
            return ResponseBuilder.Tell(ResponseStrings.Get("PlaylistEmpty", locale));
        }

        List<QueueItem> queueItems = playlistItems.Select(i => new QueueItem { Id = i.Id, PlaylistItemId = playlist.Id.ToString() }).ToList();
        string itemId = playlistItems[0].Id.ToString();

        // JF-699 item 5: launch build BEFORE the now-playing writes (the ordering
        // policy lives on EnsureStreamTokenDeliverable).
        SkillResponse response = Launch.BuildAudioPlayerResponse(PlayBehavior.ReplaceAll, Launch.GetStreamUrl(itemId, user), itemId, playlistItems[0], user, context, libraryManager: _libraryManager);
        session.NowPlayingQueue = queueItems;
        session.FullNowPlayingItem = playlistItems[0];
        return response;
    }
}
