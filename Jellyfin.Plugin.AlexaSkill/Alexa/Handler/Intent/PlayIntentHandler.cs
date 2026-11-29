using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for PlayIntent intents and play directive.
/// JF-983 (issue #48): the hardware Play tap (PlaybackController.PlayCommandIssued)
/// is NOT claimed here; ResumeIntentHandler owns it (Amazon documents the command
/// as "start or resume playback", the resume ladder's semantics). PlayIntent is
/// declared in no interaction model (JF-451), so this class's intent leg has no
/// voice path to preserve. RETENTION REASON (the JF-983 final review): the class
/// is production-unreachable but eight test files reference it (the
/// EveryRegisteredHandler probe family and the dispatch/session/warming rosters
/// pin the registration table's shape with it present); deleting it is a
/// coordinated cleanup of those rosters, not a rider on this change.
/// </summary>
public class PlayIntentHandler : BaseHandler
{
    private readonly ILibraryManager? _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlayIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Session manager instance.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="loggerFactory">Logger factory instance.</param>
    /// <param name="libraryManager">Optional library manager (the JF-921 queue-head guard resolves the head item by id; null keeps today's unguarded behavior for constructions without one).</param>
    public PlayIntentHandler(ISessionManager sessionManager, PluginConfiguration config, ILoggerFactory loggerFactory, ILibraryManager? libraryManager = null) : base(sessionManager, config, loggerFactory)
    {
        _libraryManager = libraryManager;
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        // JF-983 (issue #48): the hardware Play TAP is NO LONGER claimed here.
        // Amazon documents PlayCommandIssued as "sent when the user uses (play) to
        // start or resume playback", which is the resume ladder
        // ResumeIntentHandler owns (context token, session, device queue, server
        // progress, with positions); this handler's arms (Enqueue the now-playing
        // item from offset 0, or Empty when the session is cleared) are both wrong
        // for a button and made the reporter's play tap an intermittent silent
        // no-op. ResumeIntentHandler is the sole claimer now; its intent leg
        // (AMAZON.ResumeIntent, voice) is unchanged.
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.Play, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// Play a media.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A skill response.</returns>
    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        Logger.LogDebug("PlayIntent: invoked, nowPlayingItem={HasNowPlayingItem}, queueSize={QueueSize}", session.FullNowPlayingItem != null, session.NowPlayingQueue is { Count: > 0 } ? session.NowPlayingQueue.Count : 0);

        // check if something is currently playing which we can resume
        if (session.FullNowPlayingItem != null)
        {
            string item_id = session.FullNowPlayingItem.Id.ToString();
            Logger.LogDebug("PlayIntent: resuming from FullNowPlayingItem, itemId={ItemId}", item_id);
            return Task.FromResult<SkillResponse>(Launch.BuildAudioPlayerResponse(PlayBehavior.Enqueue, Launch.GetStreamUrl(item_id, user), item_id, session.FullNowPlayingItem, user, context));
        }
        else if (session.NowPlayingQueue is { Count: > 0 })
        {
            // resume the first item in the queue
            string item_id = session.NowPlayingQueue[0].Id.ToString();
            Logger.LogDebug("PlayIntent: resuming from NowPlayingQueue[0], itemId={ItemId}", item_id);

            // JF-921 review F3: this arm passes item: null, which the chokepoint
            // gate exempts (the raw-static-URL null-item contract), so the
            // restart-wiped shape (FullNowPlayingItem wiped, NowPlayingQueue
            // surviving, the JF-574/JF-577 family) would still emit the broken
            // Enqueue for an unplayable head. Resolve the head and apply the same
            // composite here; an unresolvable id or no threaded manager keeps
            // today's behavior (bounded to this arm, the raw-static contract stays).
            BaseItem? head = _libraryManager?.GetItemById(session.NowPlayingQueue[0].Id);
            if (head != null && PlaybackLaunchBuilder.IsBlockedAudioLaunch(head))
            {
                throw new Exceptions.UnplayableByAudioLaunchException(item_id, head.Name, head.GetType().Name, head.RunTimeTicks);
            }

            return Task.FromResult<SkillResponse>(Launch.BuildAudioPlayerResponse(PlayBehavior.Enqueue, Launch.GetStreamUrl(item_id, user), item_id, null, user, context));
        }

        Logger.LogDebug("PlayIntent: nothing to play, returning empty response");
        return Task.FromResult<SkillResponse>(ResponseBuilder.Empty());
    }
}