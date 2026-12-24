using System;
using System.Threading;
using System.Threading.Tasks;
using Alexa.NET;
using Alexa.NET.Request;
using Alexa.NET.Request.Type;
using Alexa.NET.Response;
using Alexa.NET.Response.Directive;
using Jellyfin.Plugin.AlexaSkill.Alexa.Locale;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Alexa.Util;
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
/// formula has no natural it-IT wording; it stays settable through the config.
/// DELIBERATELY SINGLE-LOCALE (it-IT model only, the maintainer-facing-setting
/// precedent; the 16-locale gap is tracked on the task): the handler's
/// confirmation strings fall back to en-US through ResponseStrings for any
/// other locale that could theoretically deliver the intent.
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

        Slot? slot = intentRequest.Intent.Slots != null
            && intentRequest.Intent.Slots.TryGetValue(IntentNames.Slots.PodcastAdvanceAction, out Slot? foundSlot)
            ? foundSlot
            : null;

        // The canonical id ("on"/"off") is the routing truth; the resolved VALUE
        // name ("attivare"/"disattivare") is the fallback so a resolution-miss
        // delivery of a well-formed raw fill still routes (the slot-value-gotcha
        // pairing, id first then raw).
        string? id = SlotValueHelper.GetResolvedValue(slot)?.Id;
        string? raw = SlotValueHelper.GetSlotValue(intentRequest, IntentNames.Slots.PodcastAdvanceAction);
        string decision = id ?? raw ?? string.Empty;

        Logger.LogDebug("PodcastAdvance: entered, locale={Locale}, slotValue={SlotValue}, resolvedId={ResolvedId}", locale, slot?.Value, id);

        PodcastEpisodeAdvance? target = decision switch
        {
            "on" => PodcastEpisodeAdvance.NewestUnplayed,
            "attiva" or "attivare" or "attivazione" or "accendi" or "accendere" => PodcastEpisodeAdvance.NewestUnplayed,
            "off" => PodcastEpisodeAdvance.SilenceAfterLatest,
            "disattiva" or "disattivare" or "disattivazione" or "spegni" or "spegnere" => PodcastEpisodeAdvance.SilenceAfterLatest,
            _ => null
        };

        if (target == null)
        {
            // No elicit: the intent carries no dialog registration (nothing to
            // re-ask against), so the honest re-ask rides the session-ending
            // Tell and the user repeats the whole utterance.
            Logger.LogDebug("PodcastAdvance: no resolvable on/off slot, returning the not-understood Tell");
            LogMiss("PodcastAdvanceNotUnderstood", intentRequest);
            return Task.FromResult<SkillResponse>(ResponseBuilder.Tell(
                ResponseStrings.Get("PodcastAdvanceNotUnderstood", locale)));
        }

        user.PodcastEpisodeAdvance = target;
        Plugin.Instance?.Configuration.PersistUnderLedgerLock();

        Logger.LogInformation(
            "PodcastAdvance: per-user policy set to {Policy} (spoken decision '{Decision}')",
            target, decision);

        string key = target == PodcastEpisodeAdvance.NewestUnplayed
            ? "PodcastAdvanceOn"
            : "PodcastAdvanceOff";
        return Task.FromResult<SkillResponse>(ResponseBuilder.Tell(ResponseStrings.Get(key, locale)));
    }
}
