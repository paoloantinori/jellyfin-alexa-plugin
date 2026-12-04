using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Playback;

/// <summary>
/// The Alexa devices that talked to the skill since the server started, by device id:
/// when they were last seen, what they last sent, and whether they have a screen.
/// In memory only (a restart forgets them); the config page lists them so a device
/// id can be picked by a click in the Device Library Bindings editor instead of being
/// copied from the log. The list is also the future home of any per-device routing
/// surface, so its rows stay plain data (a click handler per row, added by the UI).
/// </summary>
public static class RecentAlexaDevices
{
    /// <summary>
    /// The most devices kept; the oldest is dropped beyond it.
    /// </summary>
    public const int Capacity = 32;

    private static readonly ConcurrentDictionary<string, RecentAlexaDevice> Devices = new(StringComparer.Ordinal);

    /// <summary>
    /// Records a request from a device.
    /// </summary>
    /// <param name="deviceId">The device id.</param>
    /// <param name="lastRequest">The request type or intent name.</param>
    /// <param name="hasDisplay">Whether the request declared a screen.</param>
    /// <param name="nowUtc">The clock (tests).</param>
    public static void Record(string? deviceId, string lastRequest, bool hasDisplay, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        DateTime now = nowUtc ?? DateTime.UtcNow;
        Devices.AddOrUpdate(
            deviceId,
            _ => new RecentAlexaDevice(deviceId, now, now, lastRequest, hasDisplay),
            (_, previous) => previous with
            {
                LastSeenUtc = now,
                LastRequest = lastRequest,
                HasDisplay = previous.HasDisplay || hasDisplay,
            });

        // Only an insert can exceed the capacity (an update replaces an existing
        // entry and cannot grow the count), so the eviction scan (a sort over the
        // whole map) is skipped on the steady-state update path.
        if (Devices.Count > Capacity)
        {
            int excess = Devices.Count - Capacity;
            foreach (RecentAlexaDevice stale in Devices.Values.OrderBy(e => e.LastSeenUtc).Take(excess))
            {
                // A record is immutable, so the identity check refuses to evict a
                // device whose entry was refreshed between the snapshot and the
                // removal (a concurrent update replaces the record object).
                Devices.TryGetValue(stale.DeviceId, out RecentAlexaDevice? current);
                if (ReferenceEquals(current, stale))
                {
                    Devices.TryRemove(stale.DeviceId, out _);
                }
            }
        }
    }

    /// <summary>
    /// The devices seen, most recent first.
    /// </summary>
    /// <returns>The entries.</returns>
    public static IReadOnlyList<RecentAlexaDevice> Snapshot() => Devices.Values.OrderByDescending(e => e.LastSeenUtc).ToList();

    /// <summary>
    /// Forgets every device (tests).
    /// </summary>
    internal static void Clear() => Devices.Clear();
}
