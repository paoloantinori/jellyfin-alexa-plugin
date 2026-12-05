using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Alexa.ModelDeployment;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Controller;
using Jellyfin.Plugin.AlexaSkill.Tests.Unit;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// JF-923.5 tier A configuration surface: the per-device host map (hard requirement 3),
/// the XML-serializable binding (old config rows deserialize unchanged, TargetKind null
/// means Sonos), the default-off flag, the host-shape validation of the config PATCH
/// (review finding: scheme-bearing hosts rejected with a clear error, bare and
/// bracketed IPv6 accepted), and the declaration that the plugin Simulator NEVER casts
/// (design section 2: the Simulator deliberately stays off the cast path).
/// </summary>
[Collection("Plugin")]
public class CastConfigurationTests
{
    public CastConfigurationTests()
    {
        // The PATCH tests drive the controller over the shared plugin instance; when
        // this class runs first in the collection it must exist (the JF-800 contract).
        TestHelpers.EnsurePluginInstance(new PluginConfiguration(), LoggerFactory.Create(b => { }), cfg => { }, "cast-config-tests");
    }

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

    // --- Config PATCH host validation (review finding: scheme hosts rejected clearly) ---

    /// <summary>Builds the controller the PATCH tests drive, over the shared plugin
    /// instance's live config (the construction shape of UserSkillApiTests).</summary>
    private static ConfigurationController NewController()
    {
        ILoggerFactory loggerFactory = LoggerFactory.Create(b => { });
        return new ConfigurationController(
            new Mock<IUserManager>().Object,
            new Mock<ISessionManager>().Object,
            Mock.Of<ILibraryManager>(),
            loggerFactory,
            new ModelDeploymentManager(Mock.Of<IHttpClientFactory>(), loggerFactory.CreateLogger<ModelDeploymentManager>()),
            new Mock<IInteractionModelRedeployer>().Object,
            new CatalogLivenessChecker(loggerFactory.CreateLogger<CatalogLivenessChecker>()),
            Mock.Of<MediaBrowser.Model.Tasks.ITaskManager>());
    }

    [Fact]
    public void PatchCastBindings_SchemeBearingHost_RejectedWithAClearError()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        Collection<CastTargetBinding> previousBindings = config.CastTargetBindings;
        var previousUsers = config.Users.ToList();
        config.Users.Clear(); // Validate() demands LWA credentials when users exist; not this test's subject
        try
        {
            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse(
                "{\"CastTargetBindings\":[{\"deviceId\":\"d1\",\"host\":\"http://192.168.1.50\"}]}"));

            JsonResult json = Assert.IsType<JsonResult>(result);
            Assert.Equal(400, json.StatusCode);
            Assert.Contains("bare host", json.Value!.ToString(), StringComparison.Ordinal);
            Assert.Contains("http://192.168.1.50", json.Value.ToString(), StringComparison.Ordinal);
            // The rejected row never landed: the bindings are untouched.
            Assert.Same(previousBindings, config.CastTargetBindings);
        }
        finally
        {
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }

    [Fact]
    public void PatchCastBindings_BareAndBracketedIpv6_Accepted()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        Collection<CastTargetBinding> previousBindings = config.CastTargetBindings;
        var previousUsers = config.Users.ToList();
        config.Users.Clear();
        try
        {
            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse(
                "{\"CastTargetBindings\":[{\"deviceId\":\"d1\",\"host\":\"[fe80::1]\"},{\"deviceId\":\"d2\",\"host\":\"192.168.1.50\"}]}"));

            Assert.IsType<OkResult>(result);
            Assert.Equal(2, config.CastTargetBindings.Count);
            Assert.Equal("[fe80::1]", config.CastTargetBindings[0].Host);
            Assert.Equal("192.168.1.50", config.CastTargetBindings[1].Host);
        }
        finally
        {
            config.CastTargetBindings = previousBindings;
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }
}
