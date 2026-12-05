using System;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// One track handed to a cast target (JF-923.5 tier A): the Jellyfin item identity plus
/// the metadata the speaker shows, and the stream URL the speaker fetches itself. The
/// interface speaks URLs and queue entries, never Alexa.NET types and never Sonos types
/// (design section 1), so a URL-based receiver arm (DRAFT-4 Chromecast shape) implements
/// the same contract unchanged.
/// </summary>
/// <param name="ItemId">The Jellyfin item id (the DIDL item id and triage key).</param>
/// <param name="Title">The track title.</param>
/// <param name="Artist">The artist, when known.</param>
/// <param name="Album">The album, when known.</param>
/// <param name="Container">Jellyfin's container string (a possible comma list), for the DIDL MIME type.</param>
/// <param name="Duration">The track duration, when known (emitted as the DIDL res duration attribute; the fork omitted it, design section 11).</param>
/// <param name="Url">The credential-of-query-free proxy URL the speaker fetches (token + u= only; never api_key).</param>
public sealed record CastTrack(
    Guid ItemId,
    string Title,
    string? Artist,
    string? Album,
    string? Container,
    TimeSpan? Duration,
    string Url);
