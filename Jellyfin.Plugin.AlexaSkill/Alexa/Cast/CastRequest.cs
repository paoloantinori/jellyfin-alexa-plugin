using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// A cast launch request (JF-923.5 tier A): the first batch of tracks plus the optional
/// source of the remaining queue pages. Queue mechanics stay implementation-private
/// (design section 1): the target owns whatever its platform needs beyond these URLs.
/// The request carries no locale: the dispatcher resolves the spoken confirmation itself,
/// and no tier A target has a user-facing surface (add the field back the day an arm
/// actually speaks).
/// </summary>
/// <param name="Host">The target's LAN host (from the device's <see cref="Configuration.CastTargetBinding"/>).
/// Carried on the request rather than the interface call so <see cref="ICastTarget.TryLaunchAsync"/> keeps the
/// two-parameter shape the design fixes.</param>
/// <param name="Tracks">The first batch, in play order (at least one; plays first).</param>
/// <param name="FetchMore">Optional source of further tracks (the launch batch's overflow plus the progressive
/// queue's remaining pages via <c>QueueContinuationStore</c>/<c>QueueContinuationFetcher</c>), called repeatedly
/// in the background until it returns NULL (the source is exhausted). An EMPTY list is a skip-me page, not
/// exhaustion: a page whose ids all resolved to nothing (a source album deleted or rescanned mid-cast) appends
/// nothing but the source may still serve more, so the caller MUST ask again instead of treating the empty page
/// as terminal. Null FetchMore (no source at all) when the queue is complete by construction (the JF-927 shuffle
/// arm leaves no continuation store entry).</param>
public sealed record CastRequest(
    string Host,
    IReadOnlyList<CastTrack> Tracks,
    Func<CancellationToken, Task<IReadOnlyList<CastTrack>?>>? FetchMore);
