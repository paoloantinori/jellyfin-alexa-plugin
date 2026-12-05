namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The result of a cast-target launch attempt (JF-923.5 tier A).
/// </summary>
public enum CastOutcome
{
    /// <summary>The speaker accepted the queue and playback started: the response may speak the confirmation.</summary>
    Launched,

    /// <summary>The target declines this request class (never applies): the caller keeps the original AudioPlayer response unchanged.</summary>
    NotApplicable,

    /// <summary>The target attempted the launch and failed: the original AudioPlayer response goes out unchanged.</summary>
    Failed
}
