using System;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Base handler for toggling favorite status on the currently playing item. The
/// current item comes from the ONE shared resolver
/// (<see cref="PlaybackLaunchBuilder.ResolveCurrentPlayingItem"/>, JF-626/JF-629):
/// the composite-safe AudioPlayer token, the session item, and the device ledger's
/// displacement arbitration, so "metti questa nei preferiti" resolves the same
/// item "ripeti" and "valuta" do after PlaybackStopped cleared the session DTO
/// or a VideoApp launch displaced the audio.
/// </summary>
public abstract class FavoriteToggleIntentHandler : BaseHandler
{
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly DeviceQueueManager? _queueManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="FavoriteToggleIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="queueManager">The device queue manager owning the last-played ledger the shared resolver reads; null falls back to <c>Plugin.Instance</c>'s (JF-627).</param>
    protected FavoriteToggleIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        IUserDataManager userDataManager,
        IUserManager userManager,
        ILibraryManager libraryManager,
        ILoggerFactory loggerFactory,
        DeviceQueueManager? queueManager = null) : base(sessionManager, config, loggerFactory)
    {
        _userDataManager = userDataManager;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _queueManager = queueManager;
    }

    /// <summary>
    /// Gets the intent name for this handler.
    /// </summary>
    protected abstract string IntentName { get; }

    /// <summary>
    /// Gets a value indicating whether the favorite flag should be set or cleared.
    /// </summary>
    protected abstract bool FavoriteValue { get; }

    /// <summary>
    /// Gets the response key for the result message.
    /// </summary>
    protected abstract string ResponseKey { get; }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentName, StringComparison.Ordinal);
    }

    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        string locale = GetLocale(request);

        // JF-629 idle guard, the ONE predicate (JF-785 migrated this family's
        // DTO-only guard onto it): without current evidence the resolver's
        // ledger tail (recency-bounded since JF-789, but still answering a
        // within-window idle device) must not favorite the idle device's
        // last-played item; the predicate's doc owns the evidence legs and the
        // REJECTED JF-789 fold. JF-788
        // unified this door's tell with the other guarded families
        // (playlist-edit, media-info, the ProgressReporter loop-mode applier;
        // NOT RepeatIntentHandler, an unguarded tail rider): NoMediaPlaying.
        // JF-893 ACCEPTED RESIDUAL: on stale audio residue (the halt-reported
        // frozen token; HasCurrentPlaybackEvidence's doc owns the boundary
        // fact, IsStaleAudioPlaybackResidue's doc the legs) the guard's TOKEN
        // leg still passes, so "mi piace" on a just-stopped or long-idle
        // device favorites the last-played item. Tolerated: the action is
        // item-scoped user data (reversible by the twin intent, and no
        // by-name favorite intent exists as an alternate route), and the
        // just-stopped favorite is the exact interaction JF-629 restored.
        // The long-idle half was weighed against a recency-bounded refusal
        // and rejected: the ledger stamp measures LAUNCH age, not halt age
        // (JF-789 step 5's lesson), so the split needs new halt-age state
        // for a LOW-severity reversible write (the JF-893 notes own the
        // full evaluation). Pinned by
        // HandleAsync_HaltReportedFrozenToken_StillFavorites_JF893.
        if (!PlaybackLaunchBuilder.HasCurrentPlaybackEvidence(context, session))
        {
            Logger.LogDebug("FavoriteToggle ({IntentName}): idle device (no token, no session item), answering NoMediaPlaying", IntentName);
            LogMiss("NoMediaPlaying", (IntentRequest)request);
            return Task.FromResult<SkillResponse>(ResponseBuilder.Tell(ResponseStrings.Get("NoMediaPlaying", locale)));
        }

        // The ONE current-item resolver; the tail is refused (JF-785 Leg A, the
        // resolver doc owns the contract) so unresolvable evidence falls to the
        // NoMediaPlaying tell below.
        BaseItem? item = Launch.ResolveCurrentPlayingItem(context, session, _libraryManager, _queueManager, IntentName, allowLedgerTailAnswers: false);
        if (item == null)
        {
            Logger.LogDebug("FavoriteToggle ({IntentName}): no resolvable current item, answering NoMediaPlaying", IntentName);
            LogMiss("NoMediaPlaying", (IntentRequest)request);
            return Task.FromResult<SkillResponse>(ResponseBuilder.Tell(ResponseStrings.Get("NoMediaPlaying", locale)));
        }

        Logger.LogDebug("FavoriteToggle ({IntentName}): item={ItemName}, favorite={FavoriteValue}", IntentName, item.Name, FavoriteValue);

        var (jellyfinUser, userError) = ResolveJellyfinUser(_userManager, user.Id, locale);
        if (userError != null)
        {
            return Task.FromResult<SkillResponse>(userError);
        }

        Jellyfin.Database.Implementations.Entities.User resolvedUser = jellyfinUser!;

        var data = _userDataManager.GetUserData(resolvedUser, item);
        if (data == null)
        {
            // NOT the JF-788 evidence door: the item resolved (it is playing),
            // only its user-data row is missing. The dedicated FavoriteNoItem
            // apology mirrors RateItem's RatingNoItem on this same shape; the
            // key is DIRECTION-NEUTRAL ("add ... or remove") because this base
            // is shared with UnmarkFavoriteIntentHandler. Decision record and
            // rejected alternatives: the JF-821 task file.
            return Task.FromResult<SkillResponse>(ResponseBuilder.Tell(ResponseStrings.Get("FavoriteNoItem", locale)));
        }

        data.IsFavorite = FavoriteValue;
        _userDataManager.SaveUserData(resolvedUser, item, data, UserDataSaveReason.UpdateUserRating, CancellationToken.None);

        return Task.FromResult<SkillResponse>(ResponseBuilder.Tell(ResponseStrings.Get(ResponseKey, locale)));
    }
}
