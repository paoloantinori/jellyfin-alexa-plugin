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
/// Handler for AnnounceAudioPlaysIntent (JF-1027 phase 3): sets the per-user
/// "now playing" announce on music plays (see
/// <see cref="Entities.User.AnnounceAudioPlays"/>) from voice. Unlike
/// PostPlay the flag is a literal on/off, so the shared "on"/"off" ids of the
/// OnOffMode vocabulary map directly ("on" = announce the song when music
/// starts, "off" = stay silent). The decision, persistence, and confirmation
/// flow live on the shared voice-setter table
/// (<see cref="VoiceSetterTable"/>); this class keeps only the routing and
/// the locale resolution, mirroring the PostPlayBehaviorIntentHandler shape.
/// </summary>
public class AnnounceAudioPlaysIntentHandler : BaseHandler
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AnnounceAudioPlaysIntentHandler"/> class.
    /// </summary>
    /// <param name="sessionManager">Session manager instance.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="loggerFactory">Logger factory instance.</param>
    public AnnounceAudioPlaysIntentHandler(
        ISessionManager sessionManager,
        PluginConfiguration config,
        ILoggerFactory loggerFactory) : base(sessionManager, config, loggerFactory)
    {
    }

    /// <inheritdoc/>
    public override bool CanHandle(Request request)
    {
        IntentRequest? intentRequest = request as IntentRequest;
        return intentRequest != null && string.Equals(intentRequest.Intent.Name, IntentNames.AnnounceAudioPlays, StringComparison.Ordinal);
    }

    /// <summary>
    /// Set the per-user music-play announcement flag and confirm in speech.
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
            ?? VoiceSetterTable.AnnounceAudioPlays;
        return Task.FromResult(VoiceSetterTable.Execute(row, intentRequest, locale, user, Logger));
    }
}
