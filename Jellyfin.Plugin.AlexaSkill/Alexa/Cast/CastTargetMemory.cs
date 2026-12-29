using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AlexaSkill.Configuration;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The short-lived memory of the last request-scoped (spoken) cast target per device
/// (JF-1028 item 2): the dispatcher remembers the binding a successful voice-cast launch
/// resolved to, so a bare transport word ("pausa"/"ferma"/"riprendi") afterwards reaches
/// the cast receiver instead of resolving nothing on a device with no binding row and no
/// default (the JF-1012 transport gap).
/// The key is the REQUESTING Echo's device id, mirroring the DeviceQueueManager
/// per-device pattern; never user-global. Only a SUCCESSFUL spoken-target launch writes
/// (a failed launch, a non-cast launch, and a chain-resolution launch write nothing).
/// Reads are bounded by <see cref="CastDispatcher.LastTargetMemoryTtl"/>, and only the
/// transport seam consults the memory (the launch path always re-resolves, a fresh
/// explicit ask keeps winning). The store is in-memory process state: a plugin restart
/// simply clears it, which is safe (the receiver's own transport state is unaffected and
/// the word then falls through to the ordinary Echo answer).
/// Not user state, not config: a process-local cache with no persistence, so the
/// no-invisible-global-state principle is honored by the class owning every read and
/// write (the dispatcher holds the one instance; nothing else touches it).
/// </summary>
public sealed class CastTargetMemory
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>
    /// Initializes a new instance of the <see cref="CastTargetMemory"/> class. The clock
    /// parameter exists for the TTL tests; production uses the wall clock.
    /// </summary>
    /// <param name="clock">The time source; defaults to the system UTC clock.</param>
    public CastTargetMemory(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    private sealed class Entry
    {
        public CastTargetBinding Binding = null!;
        public DateTimeOffset RecordedUtc;
    }

    /// <summary>
    /// Records the binding a successful SPOKEN-target cast launch resolved to, replacing
    /// any earlier entry for the device (the most recent room wins).
    /// </summary>
    /// <param name="deviceId">The requesting Echo's device id.</param>
    /// <param name="binding">The resolved binding (host, label, kind); a defensive copy is stored.</param>
    public void Remember(string deviceId, CastTargetBinding binding)
    {
        if (string.IsNullOrEmpty(deviceId) || binding == null || string.IsNullOrWhiteSpace(binding.Host))
        {
            return;
        }

        lock (_lock)
        {
            _entries[deviceId] = new Entry
            {
                Binding = new CastTargetBinding
                {
                    DeviceId = deviceId,
                    Host = binding.Host,
                    Label = binding.Label,
                    TargetKind = binding.TargetKind,
                },
                RecordedUtc = _clock(),
            };
        }
    }

    /// <summary>
    /// Returns the device's remembered binding when one exists and is younger than
    /// <paramref name="ttl"/>; expired entries are evicted on read. The returned binding
    /// is a COPY: a caller mutating it cannot corrupt the store (review F4).
    /// </summary>
    /// <param name="deviceId">The requesting Echo's device id.</param>
    /// <param name="ttl">The memory's lifetime bound.</param>
    /// <param name="binding">The remembered binding, valid only when the result is true.</param>
    /// <returns>True when a fresh binding was remembered for this device.</returns>
    public bool TryGet(string deviceId, TimeSpan ttl, out CastTargetBinding binding)
    {
        binding = null!;
        if (string.IsNullOrEmpty(deviceId))
        {
            return false;
        }

        lock (_lock)
        {
            if (!_entries.TryGetValue(deviceId, out Entry? entry))
            {
                return false;
            }

            if (_clock() - entry.RecordedUtc > ttl)
            {
                _entries.Remove(deviceId);
                return false;
            }

            binding = new CastTargetBinding
            {
                DeviceId = entry.Binding.DeviceId,
                Host = entry.Binding.Host,
                Label = entry.Binding.Label,
                TargetKind = entry.Binding.TargetKind,
            };
            return true;
        }
    }
}
