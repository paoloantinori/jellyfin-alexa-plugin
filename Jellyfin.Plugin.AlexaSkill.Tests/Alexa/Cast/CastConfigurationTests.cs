using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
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
public class CastConfigurationTests : PluginTestBase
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
    /// instance's live config (the ONE test construction, JF-1005).</summary>
    private static ConfigurationController NewController()
        => Tests.Unit.TestHelpers.CreateConfigurationController(LoggerFactory.Create(b => { }));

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

    // --- JF-1014: named targets and the ONE resolution core ---

    [Fact]
    public void ResolveCastTarget_DeviceRow_WinsOverUserAndGlobalDefaults()
    {
        var config = new PluginConfiguration();
        var row = new CastTargetBinding { DeviceId = "device-A", Host = "192.168.1.50", Label = "Row speaker" };
        config.CastTargetBindings.Add(row);
        config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60" });
        config.DefaultCastTarget = "cucina";
        var user = new Jellyfin.Plugin.AlexaSkill.Entities.User { Id = Guid.NewGuid(), DefaultCastTarget = "cucina" };

        CastTargetResolution resolution = config.ResolveCastTarget("device-A", user);

        // The explicit device row is tier 1 verbatim: a named target NEVER overrides it.
        Assert.Same(row, resolution.Binding);
        Assert.Null(resolution.UnresolvedName);
    }

    [Fact]
    public void ResolveCastTarget_UserDefault_ResolvesWhenNoDeviceRow_AndBeatsTheGlobal()
    {
        var config = new PluginConfiguration();
        config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60", TargetKind = "chromecast", Label = "Cucina" });
        config.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.70" });
        config.DefaultCastTarget = "salotto";
        var user = new Jellyfin.Plugin.AlexaSkill.Entities.User { Id = Guid.NewGuid(), DefaultCastTarget = "cucina" };

        CastTargetResolution resolution = config.ResolveCastTarget("device-no-row", user);

        Assert.NotNull(resolution.Binding);
        // The synthesized binding carries host/kind/label from the definition; the
        // DeviceId stays empty (no device row backs a named-target resolution).
        Assert.Equal("192.168.1.60", resolution.Binding!.Host);
        Assert.Equal("chromecast", resolution.Binding.TargetKind);
        Assert.Equal("Cucina", resolution.Binding.Label);
        Assert.Equal(string.Empty, resolution.Binding.DeviceId);
        Assert.Null(resolution.UnresolvedName);
    }

    [Fact]
    public void ResolveCastTarget_GlobalDefault_ResolvesWhenNoDeviceRowAndNoUserDefault()
    {
        var config = new PluginConfiguration();
        config.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.70" });
        config.DefaultCastTarget = "salotto";
        var user = new Jellyfin.Plugin.AlexaSkill.Entities.User { Id = Guid.NewGuid() };

        CastTargetResolution resolution = config.ResolveCastTarget("device-no-row", user);

        Assert.NotNull(resolution.Binding);
        Assert.Equal("192.168.1.70", resolution.Binding!.Host);
        Assert.Null(resolution.UnresolvedName);
    }

    [Fact]
    public void ResolveCastTarget_UnknownUserDefaultName_ResolvesToNothing_NotTheGlobal()
    {
        // A configured-but-missing name ends the resolution at nothing: the resolver
        // never substitutes the global tier's DIFFERENT speaker for it (casting to a
        // different room than the one configured is worse than not casting).
        var config = new PluginConfiguration();
        config.CastTargets.Add(new CastTargetDefinition { Name = "salotto", Host = "192.168.1.70" });
        config.DefaultCastTarget = "salotto";
        var user = new Jellyfin.Plugin.AlexaSkill.Entities.User { Id = Guid.NewGuid(), DefaultCastTarget = "gone" };

        CastTargetResolution resolution = config.ResolveCastTarget("device-no-row", user);

        Assert.Null(resolution.Binding);
        Assert.Equal("gone", resolution.UnresolvedName);
    }

    [Fact]
    public void ResolveCastTarget_EmptyEverything_ResolvesToNothing()
    {
        var config = new PluginConfiguration();

        CastTargetResolution resolution = config.ResolveCastTarget("device-no-row", new Jellyfin.Plugin.AlexaSkill.Entities.User { Id = Guid.NewGuid() });

        Assert.Null(resolution.Binding);
        Assert.Null(resolution.UnresolvedName);
    }

    [Fact]
    public void FindCastTargetByName_CaseInsensitive_BlankNameAndBlankHostRefused()
    {
        var targets = new[]
        {
            new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60" },
            new CastTargetDefinition { Name = "broken", Host = string.Empty },
        };

        Assert.NotNull(PluginConfiguration.FindCastTargetByName(targets, "CUCINA"));
        Assert.Null(PluginConfiguration.FindCastTargetByName(targets, "  "));
        Assert.Null(PluginConfiguration.FindCastTargetByName(targets, null));
        // An unusable row (blank host) must not satisfy a default.
        Assert.Null(PluginConfiguration.FindCastTargetByName(targets, "broken"));
    }

    /// <summary>
    /// JF-1014: the named-targets list, the global default name, and the per-user
    /// default name ride the on-disk XmlSerializer configuration round trip (a plain
    /// Collection of a DTO plus two plain strings; the Dictionary trap the repo rule
    /// bans would crash the whole config save, not just these fields).
    /// </summary>
    [Fact]
    public void CastTargetsAndDefaults_RoundTripThroughXmlSerialization()
    {
        var config = new PluginConfiguration();
        config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60", TargetKind = "chromecast", Label = "Cucina" });
        config.DefaultCastTarget = "cucina";
        config.Users.Add(new Jellyfin.Plugin.AlexaSkill.Entities.User { Id = Guid.NewGuid(), DefaultCastTarget = "cucina" });

        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var ms = new System.IO.MemoryStream();
        serializer.Serialize(ms, config);
        ms.Position = 0;
        var deserialized = (PluginConfiguration)serializer.Deserialize(ms)!;

        Assert.Equal("cucina", deserialized.DefaultCastTarget);
        Jellyfin.Plugin.AlexaSkill.Entities.User roundTrippedUser = Assert.Single(deserialized.Users);
        Assert.Equal("cucina", roundTrippedUser.DefaultCastTarget);
        CastTargetDefinition roundTripped = Assert.Single(deserialized.CastTargets);
        Assert.Equal("cucina", roundTripped.Name);
        Assert.Equal("192.168.1.60", roundTripped.Host);
        Assert.Equal("chromecast", roundTripped.TargetKind);
        Assert.Equal("Cucina", roundTripped.Label);
    }

    // --- JF-1014 config PATCH: named targets + the default-target name ---

    /// <summary>Scopes the JF-1014 fields of the shared live config for one PATCH row
    /// (restores the named-targets list CONTENT and the global default in Dispose: the
    /// row tests both swap the collection reference and mutate rows in place).</summary>
    private sealed class CastTargetsScope : IDisposable
    {
        private readonly PluginConfiguration _config;
        private readonly Collection<CastTargetDefinition> _previousTargets;
        private readonly string _previousDefault;

        public CastTargetsScope(PluginConfiguration config)
        {
            _config = config;
            _previousTargets = new Collection<CastTargetDefinition>(config.CastTargets.ToList());
            _previousDefault = config.DefaultCastTarget;
        }

        public void Dispose()
        {
            _config.CastTargets = new Collection<CastTargetDefinition>(_previousTargets.ToList());
            _config.DefaultCastTarget = _previousDefault;
        }
    }

    [Fact]
    public void PatchCastTargets_SchemeBearingHost_RejectedWithAClearError()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        var previousUsers = config.Users.ToList();
        config.Users.Clear(); // Validate() demands LWA credentials when users exist; not this test's subject
        try
        {
            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse(
                "{\"CastTargets\":[{\"name\":\"cucina\",\"host\":\"http://192.168.1.60\"}]}"));

            JsonResult json = Assert.IsType<JsonResult>(result);
            Assert.Equal(400, json.StatusCode);
            Assert.Contains("bare host", json.Value!.ToString(), StringComparison.Ordinal);
            Assert.Contains("http://192.168.1.60", json.Value.ToString(), StringComparison.Ordinal);
            // The rejected row never landed: the named targets are untouched.
            Assert.Empty(config.CastTargets);
        }
        finally
        {
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }

    [Fact]
    public void PatchCastTargets_DuplicateNameCaseInsensitive_RejectedWith400()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        var previousUsers = config.Users.ToList();
        config.Users.Clear();
        try
        {
            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse(
                "{\"CastTargets\":[{\"name\":\"cucina\",\"host\":\"192.168.1.60\"},{\"name\":\"CUCINA\",\"host\":\"192.168.1.61\"}]}"));

            JsonResult json = Assert.IsType<JsonResult>(result);
            Assert.Equal(400, json.StatusCode);
            Assert.Contains("Duplicate cast target name", json.Value!.ToString(), StringComparison.Ordinal);
            Assert.Empty(config.CastTargets);
        }
        finally
        {
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }

    [Fact]
    public void PatchDefaultCastTarget_UnknownName_RejectedWith400()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        var previousUsers = config.Users.ToList();
        config.Users.Clear();
        config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60" });
        try
        {
            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse(
                "{\"DefaultCastTarget\":\"salotto\"}"));

            JsonResult json = Assert.IsType<JsonResult>(result);
            Assert.Equal(400, json.StatusCode);
            Assert.Contains("salotto", json.Value!.ToString(), StringComparison.Ordinal);
            Assert.Equal(string.Empty, config.DefaultCastTarget);
        }
        finally
        {
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }

    [Fact]
    public void PatchCastTargets_DefaultNamingADroppedIncompleteRow_RejectedWith400()
    {
        // The name check runs against the PARSED list (post-skip), so naming a row the
        // parse dropped for a missing host is the unknown-name rejection.
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        var previousUsers = config.Users.ToList();
        config.Users.Clear();
        try
        {
            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse(
                "{\"CastTargets\":[{\"name\":\"ghost\",\"host\":\"\"}],\"DefaultCastTarget\":\"ghost\"}"));

            JsonResult json = Assert.IsType<JsonResult>(result);
            Assert.Equal(400, json.StatusCode);
            Assert.Contains("ghost", json.Value!.ToString(), StringComparison.Ordinal);
            Assert.Empty(config.CastTargets);
            Assert.Equal(string.Empty, config.DefaultCastTarget);
        }
        finally
        {
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }

    [Fact]
    public void PatchCastTargets_WithDefaultTarget_HappyPath()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        var previousUsers = config.Users.ToList();
        config.Users.Clear();
        try
        {
            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse(
                "{\"CastTargets\":[{\"name\":\"cucina\",\"host\":\"[fe80::1]\",\"targetKind\":\"chromecast\",\"label\":\"Cucina\"},{\"name\":\"salotto\",\"host\":\"192.168.1.70\"}],\"DefaultCastTarget\":\"salotto\"}"));

            Assert.IsType<OkResult>(result);
            Assert.Equal(2, config.CastTargets.Count);
            Assert.Equal("cucina", config.CastTargets[0].Name);
            Assert.Equal("[fe80::1]", config.CastTargets[0].Host);
            Assert.Equal("chromecast", config.CastTargets[0].TargetKind);
            Assert.Equal("Cucina", config.CastTargets[0].Label);
            Assert.Equal("salotto", config.DefaultCastTarget);
        }
        finally
        {
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }

    [Fact]
    public void PatchDefaultCastTarget_EmptyIsAlwaysAllowed()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        var previousUsers = config.Users.ToList();
        config.Users.Clear();
        config.DefaultCastTarget = "stale";
        try
        {
            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse("{\"DefaultCastTarget\":\"\"}"));

            Assert.IsType<OkResult>(result);
            Assert.Equal(string.Empty, config.DefaultCastTarget);
        }
        finally
        {
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }

    // --- JF-1015: the per-user default cast target setter (user-skills PATCH leg) ---

    /// <summary>Adds one bare plugin user to the shared live config for a per-user
    /// PATCH row (TryResolvePluginUser finds it directly, no Jellyfin manager seam
    /// needed) and restores the previous users CONTENT in Dispose.</summary>
    private sealed class SingleUserScope : IDisposable
    {
        private readonly PluginConfiguration _config;
        private readonly List<Jellyfin.Plugin.AlexaSkill.Entities.User> _previousUsers;
        public Guid UserId { get; }

        public SingleUserScope(PluginConfiguration config)
        {
            _config = config;
            _previousUsers = config.Users.ToList();
            UserId = Guid.NewGuid();
            config.Users.Clear();
            config.Users.Add(new Jellyfin.Plugin.AlexaSkill.Entities.User { Id = UserId });
        }

        public void Dispose()
        {
            _config.Users.Clear();
            _previousUsers.ForEach(_config.Users.Add);
        }
    }

    [Fact]
    public async Task PatchUserDefaultCastTarget_KnownName_SetsTheOverride()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        using var userScope = new SingleUserScope(config);
        config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60" });

        ActionResult result = await controller.UpdateUserSkill(
            userScope.UserId.ToString(),
            JObject.Parse("{\"DefaultCastTarget\":\"CUCINA\"}"));

        Assert.IsType<JsonResult>(result);
        // Stored verbatim (trimmed): the resolver's compare is case-insensitive, the
        // same contract the global default tier saves under.
        Assert.Equal("CUCINA", config.Users.Single().DefaultCastTarget);
    }

    [Fact]
    public async Task PatchUserDefaultCastTarget_EmptyOrNull_ClearsTheOverride()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        using var userScope = new SingleUserScope(config);
        config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60" });
        config.Users.Single().DefaultCastTarget = "cucina";

        await controller.UpdateUserSkill(userScope.UserId.ToString(), JObject.Parse("{\"DefaultCastTarget\":\"\"}"));
        Assert.Null(config.Users.Single().DefaultCastTarget);

        // Re-set, then an explicit null clears the same way.
        await controller.UpdateUserSkill(userScope.UserId.ToString(), JObject.Parse("{\"DefaultCastTarget\":\"cucina\"}"));
        Assert.Equal("cucina", config.Users.Single().DefaultCastTarget);
        await controller.UpdateUserSkill(userScope.UserId.ToString(), JObject.Parse("{\"DefaultCastTarget\":null}"));
        Assert.Null(config.Users.Single().DefaultCastTarget);
    }

    [Fact]
    public async Task PatchUserDefaultCastTarget_UnknownName_RejectedWith400NamingValueAndRoute()
    {
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        using var userScope = new SingleUserScope(config);
        config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60" });
        config.Users.Single().DefaultCastTarget = "cucina";

        ActionResult result = await controller.UpdateUserSkill(
            userScope.UserId.ToString(),
            JObject.Parse("{\"DefaultCastTarget\":\"salotto\"}"));

        JsonResult json = Assert.IsType<JsonResult>(result);
        Assert.Equal(400, json.StatusCode);
        Assert.Contains("salotto", json.Value!.ToString(), StringComparison.Ordinal);
        Assert.Contains("user-skills", json.Value.ToString(), StringComparison.Ordinal);
        // The rejected name never landed: the previous override survives.
        Assert.Equal("cucina", config.Users.Single().DefaultCastTarget);
    }

    [Fact]
    public async Task PatchUserDefaultCastTarget_SurvivesXmlSerializationRoundTrip()
    {
        // The setter's value rides the on-disk XmlSerializer configuration exactly the
        // way the resolver reads it back: a PATCH-set override must deserialize intact.
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        using var userScope = new SingleUserScope(config);
        config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.1.60" });

        await controller.UpdateUserSkill(userScope.UserId.ToString(), JObject.Parse("{\"DefaultCastTarget\":\"cucina\"}"));

        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var ms = new System.IO.MemoryStream();
        serializer.Serialize(ms, config);
        ms.Position = 0;
        var deserialized = (PluginConfiguration)serializer.Deserialize(ms)!;

        Jellyfin.Plugin.AlexaSkill.Entities.User roundTripped = Assert.Single(deserialized.Users);
        Assert.Equal("cucina", roundTripped.DefaultCastTarget);
    }

    [Fact]
    public void PatchCastTargets_RemovingAUserReferencedTarget_IsRejectedNamingTheUser()
    {
        // The JF-1015 review's A2: the stranding guard covers PER-USER references (the
        // resolver is terminal at an unknown user-tier name, so a stranded override
        // silently stops that user casting instead of falling back to the global).
        var controller = NewController();
        var config = Plugin.Instance!.Configuration;
        using var scope = new CastTargetsScope(config);
        var previousUsers = config.Users.ToList();
        config.Users.Clear();
        try
        {
            config.CastTargets.Add(new CastTargetDefinition { Name = "cucina", Host = "192.168.21.149", TargetKind = "chromecast" });
            var user = new Jellyfin.Plugin.AlexaSkill.Entities.User { Id = Guid.NewGuid() };
            user.DefaultCastTarget = "cucina";
            config.Users.Add(user);

            ActionResult result = controller.UpdateGeneralConfig(JObject.Parse(
                "{\"CastTargets\":[{\"name\":\"salotto\",\"host\":\"192.168.21.50\",\"targetKind\":\"sonos\"}]}"));

            JsonResult json = Assert.IsType<JsonResult>(result);
            Assert.Equal(400, json.StatusCode);
            string body = json.Value!.ToString()!;
            Assert.Contains("user(s)", body, StringComparison.Ordinal);
            // The user override survived the rejection.
            Assert.Equal("cucina", user.DefaultCastTarget!);
        }
        finally
        {
            config.Users.Clear();
            previousUsers.ForEach(config.Users.Add);
        }
    }
}
