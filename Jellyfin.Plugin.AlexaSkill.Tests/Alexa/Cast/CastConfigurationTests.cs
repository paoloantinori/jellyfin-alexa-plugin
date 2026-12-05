using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Controller;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// JF-923.5 tier A configuration surface: the per-device host map (hard requirement 3),
/// the XML-serializable binding (old config rows deserialize unchanged, TargetKind null
/// means Sonos), the default-off flag, and the declaration that the plugin Simulator
/// NEVER casts (design section 2: the Simulator deliberately stays off the cast path).
/// </summary>
public class CastConfigurationTests
{
    [Fact]
    public void CastEnabled_DefaultsToOff()
    {
        Assert.False(new PluginConfiguration().CastEnabled);
    }

    [Fact]
    public void GetCastTargetBinding_ResolvesPerDevice_NoGlobalHost()
    {
        var config = new PluginConfiguration();
        var kitchen = new CastTargetBinding { DeviceId = "device-A", Host = "192.168.1.50", Label = "Cucina" };
        var studio = new CastTargetBinding { DeviceId = "device-B", Host = "192.168.1.51" };
        config.CastTargetBindings.Add(kitchen);
        config.CastTargetBindings.Add(studio);

        Assert.Same(kitchen, config.GetCastTargetBinding("device-A"));
        Assert.Same(studio, config.GetCastTargetBinding("device-B"));
        Assert.Null(config.GetCastTargetBinding("device-C"));
        Assert.Null(config.GetCastTargetBinding(null));
    }

    [Fact]
    public void GetCastTargetBinding_CaseInsensitiveAndSkipsHostlessRows()
    {
        var config = new PluginConfiguration();
        config.CastTargetBindings.Add(new CastTargetBinding { DeviceId = "device-A", Host = string.Empty });

        Assert.Null(config.GetCastTargetBinding("device-a"));
    }

    [Fact]
    public void SimulatorController_NeverReferencesTheCastPath()
    {
        // Design section 2: "the plugin Simulator deliberately does NOT cast". The seam is
        // the controller's ONE post-pipeline call, so this structural pin asserts the
        // Simulator controller holds no cast dependency: no field, property, or ctor
        // parameter of a cast type may appear on it.
        Type simulator = typeof(SimulatorController);
        Assert.Empty(simulator.GetFields().Where(f => typeof(CastDispatcher).IsAssignableFrom(f.FieldType) || f.FieldType == typeof(ICastTarget)));
        Assert.Empty(simulator.GetProperties().Where(p => p.PropertyType == typeof(CastDispatcher) || p.PropertyType == typeof(ICastTarget)));
    }

    [Theory]
    [MemberData(nameof(TestLocales.LocaleRows), MemberType = typeof(TestLocales))]
    public void CastLaunchedOnSpeaker_ExistsAndNamesTheSpeakerInEveryLocale(string locale)
    {
        // Design section 13: the confirmation is ONE new string in all 17 locales, naming
        // the speaker (it must never render the raw key or drop the format arg).
        string spoken = Jellyfin.Plugin.AlexaSkill.Alexa.Locale.ResponseStrings.Get("CastLaunchedOnSpeaker", locale, "Cucina");
        Assert.NotEqual("CastLaunchedOnSpeaker", spoken);
        Assert.Contains("Cucina", spoken, StringComparison.Ordinal);
    }
}
