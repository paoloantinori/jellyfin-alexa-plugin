using System;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// The last-room memory store itself (JF-1028 item 2): the write/read/TTL contract the
/// dispatcher's transport seam rides on. Pure in-memory state, no plugin statics, so the
/// class runs outside the Plugin collection.
/// </summary>
public class CastTargetMemoryTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    private static DateTimeOffset T0 => new(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);

    private static CastTargetBinding Binding(string host = "192.168.21.149", string label = "Cucina")
        => new() { DeviceId = "ignored-at-write", Host = host, Label = label, TargetKind = "sonos" };

    [Fact]
    public void FreshEntry_IsServed()
    {
        var memory = new CastTargetMemory(() => T0);
        memory.Remember("echo-1", Binding());

        Assert.True(memory.TryGet("echo-1", Ttl, out CastTargetBinding binding));
        Assert.Equal("192.168.21.149", binding.Host);
        Assert.Equal("Cucina", binding.Label);
        Assert.Equal("sonos", binding.TargetKind);
    }

    [Fact]
    public void EntryExactlyAtTheTtlBoundary_IsStillServed()
    {
        var clock = T0;
        var memory = new CastTargetMemory(() => clock);
        memory.Remember("echo-1", Binding());

        clock = T0 + Ttl;
        Assert.True(memory.TryGet("echo-1", Ttl, out _));
    }

    [Fact]
    public void EntryPastTheTtl_IsEvictedAndNeverResurrects()
    {
        var clock = T0;
        var memory = new CastTargetMemory(() => clock);
        memory.Remember("echo-1", Binding());

        clock = T0 + Ttl + TimeSpan.FromMinutes(1);
        Assert.False(memory.TryGet("echo-1", Ttl, out _));

        // Eviction is permanent: winding the clock back cannot resurrect the room.
        clock = T0;
        Assert.False(memory.TryGet("echo-1", Ttl, out _));
    }

    [Fact]
    public void EntriesAreDeviceScoped()
    {
        var memory = new CastTargetMemory(() => T0);
        memory.Remember("echo-1", Binding());

        Assert.False(memory.TryGet("echo-2", Ttl, out _));
    }

    [Fact]
    public void TheMostRecentRoomWins()
    {
        var memory = new CastTargetMemory(() => T0);
        memory.Remember("echo-1", Binding(host: "192.168.21.149"));
        memory.Remember("echo-1", Binding(host: "192.168.1.90", label: "Salotto"));

        Assert.True(memory.TryGet("echo-1", Ttl, out CastTargetBinding binding));
        Assert.Equal("192.168.1.90", binding.Host);
        Assert.Equal("Salotto", binding.Label);
    }

    [Fact]
    public void TheStoredBindingIsADefensiveCopyOnBothSides()
    {
        var memory = new CastTargetMemory(() => T0);
        CastTargetBinding written = Binding();
        memory.Remember("echo-1", written);

        written.Host = "192.168.1.90";
        Assert.True(memory.TryGet("echo-1", Ttl, out CastTargetBinding first));
        Assert.Equal("192.168.21.149", first.Host);

        // The read side returns a copy too: a caller mutating the handed-out binding
        // cannot corrupt the store (review F4).
        first.Host = "192.168.1.90";
        Assert.True(memory.TryGet("echo-1", Ttl, out CastTargetBinding second));
        Assert.Equal("192.168.21.149", second.Host);
    }

    [Fact]
    public void BlankHostOrDevice_WritesNothing()
    {
        var memory = new CastTargetMemory(() => T0);
        memory.Remember("echo-1", new CastTargetBinding { Host = "  ", Label = "Cucina" });
        memory.Remember(string.Empty, Binding());
        memory.Remember("echo-1", null!);

        Assert.False(memory.TryGet("echo-1", Ttl, out _));
        Assert.False(memory.TryGet(string.Empty, Ttl, out _));
    }
}
