using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Configuration;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// One cast target platform (JF-923.5 tier A): the seam the dispatcher calls after the
/// pipeline produced a castable play response. The interface speaks URLs and queue
/// entries (see <see cref="CastTrack"/>), never Alexa.NET types and never platform types,
/// so a second arm (a URL-based Chromecast receiver, DRAFT-4) implements the contract
/// unchanged. Tier B is deliberately NOT anticipated here: it intercepts before the
/// handler, a different seam by nature (design section 14, open question 1).
/// </summary>
public interface ICastTarget
{
    /// <summary>
    /// Whether this target handles the given binding (reads <see cref="CastTargetBinding.TargetKind"/>;
    /// null and "sonos" mean the Sonos arm, design section 5).
    /// </summary>
    /// <param name="binding">The binding resolved for the requesting device.</param>
    /// <returns>True when this target owns the binding's kind.</returns>
    bool Matches(CastTargetBinding binding);

    /// <summary>
    /// Sends one transport command (stop/pause/resume, JF-1012) to the target device,
    /// per-request: no session is kept, the target resolves its own current session
    /// (the Chromecast GET_STATUS chain; the Sonos AVTransport actions). False means
    /// the target could not execute it (no app/session, refusal, network, budget):
    /// the caller falls through to the ordinary Echo behavior unchanged.
    /// </summary>
    /// <param name="host">The target's LAN host (from the device's binding).</param>
    /// <param name="command">The transport command.</param>
    /// <param name="budget">The command's own budget token.</param>
    /// <returns>True when the receiver executed the command.</returns>
    Task<bool> TryTransportCommandAsync(string host, CastTransportCommand command, CancellationToken budget);

    /// <summary>
    /// Attempts the launch on the target device. Every failure (budget expiry, network,
    /// target-side fault) returns <see cref="CastOutcome.Failed"/> or
    /// <see cref="CastOutcome.NotApplicable"/>; the caller keeps the original response in
    /// both cases, and an exception out of this method is also caught by the caller's
    /// wrapped body (design section 1: ANY exception returns the ORIGINAL response).
    /// </summary>
    /// <param name="request">The launch request (tracks, optional continuation source, locale).</param>
    /// <param name="budget">The dispatcher's cast budget token (independent of the request token, design section 3).</param>
    /// <returns>The launch outcome.</returns>
    Task<CastOutcome> TryLaunchAsync(CastRequest request, CancellationToken budget);
}

/// <summary>One transport command a cast target can execute per-request (JF-1012).</summary>
public enum CastTransportCommand
{
    /// <summary>Stop the receiver's queue.</summary>
    Stop,

    /// <summary>Pause the receiver's queue.</summary>
    Pause,

    /// <summary>Resume the receiver's queue.</summary>
    Resume,
}
