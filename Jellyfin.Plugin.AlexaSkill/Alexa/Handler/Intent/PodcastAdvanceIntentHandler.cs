using System;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Handler;

/// <summary>
/// Handler for PodcastAdvanceIntent (JF-1017): sets the per-user podcast
/// episode-advance policy (see <see cref="PodcastEpisodeAdvance"/>) from voice.
/// "Attivare" maps to <see cref="PodcastEpisodeAdvance.NewestUnplayed"/> (after
/// the series' latest episode finishes, advance to the newest unplayed older
/// one); "disattivare" maps to the default
/// <see cref="PodcastEpisodeAdvance.SilenceAfterLatest"/> (silence after the
/// latest finish). The third value,
/// <see cref="PodcastEpisodeAdvance.CurrentBehavior"/>, is deliberately NOT
/// voice-reachable: it is the legacy opt-out, and a spoken "current behavior"
/// formula has no natural wording in any locale; it stays settable through
/// the config. The decision, persistence, and confirmation flow live on the
/// shared voice-setter table (<see cref="VoiceSetterTable"/>); this class
/// keeps only the routing and the locale resolution. It-IT landed first
/// (JF-1017); JF-1027 phase 1 carried the sample family to all 17 locales.
/// </summary>
public class PodcastAdvanceIntentHandler : BaseHandler
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PodcastAdvanceIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Session manager instance.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="loggerFactory">Logger factory instance.</param>
    public PodcastAdvanceIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILoggerFactory loggerFactory) : base(sessionManager, config, loggerFactory)
    {
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.PodcastAdvance, StringComparison.Ordinal);
    }

    /// <summary>
    /// Set or clear the per-user podcast episode-advance policy and confirm in speech.
    /// </summary>
    /// <param name="request">The skill request which should be handled.</param>
    /// <param name="context">The context of the skill intent request.</param>
    /// <param name="user">The user instance.</param>
    /// <param name="session">The session instance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Skill response with the confirmation Tell (session ends; a settings utterance opens no conversation).</returns>
    public override Task<SkillResponse> HandleAsync(Request request, Context context, Entities.User user, SessionInfo session, CancellationToken cancellationToken)
    {
        string locale = GetLocale(request);
        IntentRequest intentRequest = (IntentRequest)request;
        // The registry lookup IS the dispatch path (CanHandle has already
        // guaranteed the name resolves); the ?? arm is the CanHandle
        // invariant, never a live route.
        VoiceSetterRow row = VoiceSetterTable.For(intentRequest.Intent.Name)
            ?? VoiceSetterTable.PodcastAdvance;
        return Task.FromResult(VoiceSetterTable.Execute(row, intentRequest, locale, user, Logger));
    }
}
