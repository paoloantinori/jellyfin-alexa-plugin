#nullable enable

using System;
using System.Collections.Generic;
using System.Net.Http;
using Jellyfin.Plugin.AlexaSkill.Alexa.Catalog;
using Jellyfin.Plugin.AlexaSkill.Alexa.ModelDeployment;
using Jellyfin.Plugin.AlexaSkill.Alexa.Playback;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Jellyfin.Plugin.AlexaSkill.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Playback;

/// <summary>
/// JF-923.2 (the fork #43 RecentAlexaDevices port): the registry's semantics (latest
/// state wins, first-seen stays sticky, the display flag is sticky upward, null ids
/// ignored, most-recent-first ordering) and the bounded capacity (the oldest
/// last-seen is evicted beyond <see cref="RecentAlexaDevices.Capacity"/>), plus the
/// elevation-gated GET endpoint contract that feeds the config page's device picker.
/// The registry is a shared static, so the class carries
/// <c>[Collection("Plugin")]</c> and each test clears around itself.
/// </summary>
[Collection("Plugin")]
public class RecentAlexaDevicesTests : PluginTestBase
{
    private static readonly DateTime T0 = new(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);

    public RecentAlexaDevicesTests()
    {
        // The controller ctor reads Plugin.Instance.LwaAuthorizationRequestHandler.
        // JF-1028: the PluginTestBase base resets the shared statics per test, so the
        // ensure runs HERE (per test, after the reset) rather than in the former static
        // ctor that a sibling-built instance once silently satisfied (the JF-1005
        // order dependency).
        Unit.TestHelpers.EnsurePluginInstance(
            new PluginConfiguration(),
            NullLoggerFactory.Instance,
            c => { },
            "recent-alexa-devices-tests");
    }

    private static void WithRegistry(Action action)
    {
        RecentAlexaDevices.Clear();
        try
        {
            action();
        }
        finally
        {
            RecentAlexaDevices.Clear();
        }
    }

    [Fact]
    public void Record_LatestStateWins_StickyFirstSeenAndDisplay()
    {
        WithRegistry(() =>
        {
            RecentAlexaDevices.Record("amzn1.ask.device.A", "PlayAlbumIntent", hasDisplay: false, T0);
            RecentAlexaDevices.Record("amzn1.ask.device.A", "AudioPlayer.PlaybackStarted", hasDisplay: false, T0.AddSeconds(3));
            RecentAlexaDevices.Record("amzn1.ask.device.B", "LaunchRequest", hasDisplay: true, T0.AddSeconds(1));
            RecentAlexaDevices.Record(null, "ignored", false, T0);
            RecentAlexaDevices.Record("   ", "ignored whitespace", false, T0);

            IReadOnlyList<RecentAlexaDevice> snapshot = RecentAlexaDevices.Snapshot();
            Assert.Equal(2, snapshot.Count);

            // Most recent first.
            Assert.Equal("amzn1.ask.device.A", snapshot[0].DeviceId);
            Assert.Equal("AudioPlayer.PlaybackStarted", snapshot[0].LastRequest);
            Assert.Equal(T0, snapshot[0].FirstSeenUtc);
            Assert.Equal(T0.AddSeconds(3), snapshot[0].LastSeenUtc);

            // The display flag is sticky upward: a screen request never downgrades,
            // and a speaker-only device stays a speaker.
            RecentAlexaDevices.Record("amzn1.ask.device.A", "AMAZON.StopIntent", hasDisplay: true, T0.AddSeconds(6));
            RecentAlexaDevices.Record("amzn1.ask.device.C", "AMAZON.HelpIntent", hasDisplay: false, T0.AddSeconds(7));
            snapshot = RecentAlexaDevices.Snapshot();
            Assert.Equal(3, snapshot.Count);
            Assert.False(snapshot[0].HasDisplay);
            Assert.Equal("amzn1.ask.device.C", snapshot[0].DeviceId);
            Assert.True(snapshot[1].HasDisplay);
            Assert.Equal("AMAZON.StopIntent", snapshot[1].LastRequest);
            Assert.True(snapshot[2].HasDisplay);
        });
    }

    [Fact]
    public void Record_BeyondCapacity_EvictsTheOldestLastSeen()
    {
        WithRegistry(() =>
        {
            for (int i = 0; i < RecentAlexaDevices.Capacity + 5; i++)
            {
                RecentAlexaDevices.Record($"device-{i:00}", "LaunchRequest", hasDisplay: false, T0.AddMinutes(i));
            }

            IReadOnlyList<RecentAlexaDevice> snapshot = RecentAlexaDevices.Snapshot();
            Assert.Equal(RecentAlexaDevices.Capacity, snapshot.Count);

            // The five oldest devices (device-00..04) are gone; the newest leads.
            Assert.DoesNotContain(snapshot, d => d.DeviceId == "device-00");
            Assert.DoesNotContain(snapshot, d => d.DeviceId == "device-04");
            Assert.Contains(snapshot, d => d.DeviceId == "device-05");
            Assert.Equal("device-36", snapshot[0].DeviceId);
        });
    }

    [Fact]
    public void GetRecentDevices_ReturnsSnapshotMostRecentFirst()
    {
        WithRegistry(() =>
        {
            RecentAlexaDevices.Record("amzn1.ask.device.old", "AMAZON.FallbackIntent", hasDisplay: false, T0);
            RecentAlexaDevices.Record("amzn1.ask.device.new", "PlayAlbumIntent", hasDisplay: true, T0.AddMinutes(2));

            ConfigurationController controller = Tests.Unit.TestHelpers.CreateConfigurationController(
                NullLoggerFactory.Instance);

            var result = Assert.IsType<JsonResult>(controller.GetRecentDevices());

            JArray devices = JArray.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(result.Value));
            Assert.Equal(2, devices.Count);
            Assert.Equal("amzn1.ask.device.new", (string)devices[0]["deviceId"]!);
            Assert.True((bool)devices[0]["hasDisplay"]!);
            Assert.Equal("PlayAlbumIntent", (string)devices[0]["lastRequest"]!);
            Assert.Equal("amzn1.ask.device.old", (string)devices[1]["deviceId"]!);
            Assert.Equal("AMAZON.FallbackIntent", (string)devices[1]["lastRequest"]!);
        });
    }
}
