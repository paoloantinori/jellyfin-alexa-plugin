using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Jellyfin.Plugin.AlexaSkill.Configuration;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// Sonos cast target (JF-923.5 tier A) payload builders and parsers: the ported fork
/// behaviors (escaping, UDN parsing, MIME mapping, SOAP envelope) plus the NEW wire
/// surface of design section 7 (append-response parsing, the RemoveTrackRangeFromQueue
/// argument shape asserted here as the envelope the launch path builds).
/// </summary>
public class SonosCastTargetTests
{
    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "audio/mp4")]
    [InlineData("mp3", "audio/mpeg")]
    [InlineData("flac", "audio/flac")]
    [InlineData("ogg", "audio/ogg")]
    [InlineData(null, "audio/mpeg")]
    [InlineData("weird", "audio/mpeg")]
    public void MimeTypeForContainer_MapsJellyfinContainers(string? container, string expected)
    {
        Assert.Equal(expected, SonosCastTarget.MimeTypeForContainer(container));
    }

    [Fact]
    public void ParseUdn_ReadsRinconIdFromDeviceDescription()
    {
        const string xml = "<root><device><friendlyName>Salon</friendlyName><UDN>uuid:RINCON_ABC123</UDN></device></root>";

        Assert.Equal("RINCON_ABC123", SonosCastTarget.ParseUdn(xml));
        Assert.Equal("x-rincon-queue:RINCON_ABC123#0", SonosCastTarget.QueueUri("RINCON_ABC123"));
        Assert.Null(SonosCastTarget.ParseUdn("<root/>"));
    }

    [Fact]
    public void BuildDidlMetadata_EscapesAndDescribesTheTrackWithDurationAndNoArt()
    {
        var track = new CastTrack(
            Guid.Parse("106c34c9-6c83-9e9a-25ed-a3e45af1cfca"),
            "L'Amour & la machine",
            "Alain Souchon",
            "C'est déjà ça",
            "mp4",
            TimeSpan.FromSeconds(250),
            "https://jf/alexaskill/api/stream/audio/x?token=t&u=u");

        string didl = SonosCastTarget.BuildDidlMetadata(track);

        Assert.Contains("<item id=\"106c34c96c839e9a25eda3e45af1cfca\" parentID=\"-1\" restricted=\"true\">", didl, StringComparison.Ordinal);
        Assert.Contains("<res protocolInfo=\"http-get:*:audio/mp4:*\" duration=\"0:04:10\">", didl, StringComparison.Ordinal);
        Assert.Contains("https://jf/alexaskill/api/stream/audio/x?token=t&amp;u=u</res>", didl, StringComparison.Ordinal);
        Assert.Contains("<dc:title>L&apos;Amour &amp; la machine</dc:title>", didl, StringComparison.Ordinal);
        Assert.Contains("<dc:creator>Alain Souchon</dc:creator>", didl, StringComparison.Ordinal);
        Assert.Contains("<upnp:album>C&apos;est déjà ça</upnp:album>", didl, StringComparison.Ordinal);
        Assert.Contains("<upnp:class>object.item.audioItem.musicTrack</upnp:class>", didl, StringComparison.Ordinal);
        Assert.Contains("<desc id=\"cdudn\" nameSpace=\"urn:schemas-rinconnetworks-com:metadata-1-0/\">RINCON_AssociatedZPUDN</desc>", didl, StringComparison.Ordinal);
        // Design section 11: no art element (the fork emitted upnp:albumArtURI).
        Assert.DoesNotContain("albumArtURI", didl, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildDidlMetadata_OmitsDurationWhenUnknown()
    {
        var track = new CastTrack(Guid.NewGuid(), "T", null, null, "mp3", null, "https://jf/u");

        string didl = SonosCastTarget.BuildDidlMetadata(track);

        Assert.DoesNotContain("duration=", didl, StringComparison.Ordinal);
        Assert.DoesNotContain("<dc:creator>", didl, StringComparison.Ordinal);
        Assert.DoesNotContain("<upnp:album>", didl, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSoapEnvelope_WrapsActionAndEscapesArguments()
    {
        string soap = SonosCastTarget.BuildSoapEnvelope(
            "AddURIToQueue",
            new[] { new KeyValuePair<string, string>("InstanceID", "0"), new KeyValuePair<string, string>("EnqueuedURIMetaData", "<DIDL-Lite/>") });

        Assert.StartsWith("<?xml version=\"1.0\"?><s:Envelope", soap, StringComparison.Ordinal);
        Assert.Contains("<u:AddURIToQueue xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\">", soap, StringComparison.Ordinal);
        Assert.Contains("<InstanceID>0</InstanceID>", soap, StringComparison.Ordinal);
        Assert.Contains("<EnqueuedURIMetaData>&lt;DIDL-Lite/&gt;</EnqueuedURIMetaData>", soap, StringComparison.Ordinal);
        Assert.EndsWith("</u:AddURIToQueue></s:Body></s:Envelope>", soap, StringComparison.Ordinal);
    }

    // --- NEW wire surface (design section 7): append-response plumbing ---

    [Fact]
    public void ParseAppendResponse_ReadsTheTwoConsumedResponseNumbers()
    {
        const string body = "<s:Envelope><s:Body><u:AddURIToQueueResponse " +
            "xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\">" +
            "<FirstTrackNumberEnqueued>5</FirstTrackNumberEnqueued>" +
            "<NewTrackListLength>14</NewTrackListLength>" +
            "<NewUpdateID>7</NewUpdateID>" +
            "</u:AddURIToQueueResponse></s:Body></s:Envelope>";

        SonosCastTarget.AppendResponse parsed = SonosCastTarget.ParseAppendResponse(body);

        Assert.Equal(5, parsed.FirstTrackNumberEnqueued);
        Assert.Equal(7, parsed.NewUpdateID);
    }

    [Fact]
    public void ParseAppendResponse_MalformedOrMissingValuesGiveZero()
    {
        SonosCastTarget.AppendResponse missing = SonosCastTarget.ParseAppendResponse("<nope/>");
        Assert.Equal((0, 0), (missing.FirstTrackNumberEnqueued, missing.NewUpdateID));
        SonosCastTarget.AppendResponse garbage = SonosCastTarget.ParseAppendResponse(
            "<FirstTrackNumberEnqueued>abc</FirstTrackNumberEnqueued><NewUpdateID>3</NewUpdateID>");
        Assert.Equal(0, garbage.FirstTrackNumberEnqueued);
        Assert.Equal(3, garbage.NewUpdateID);
    }

    [Fact]
    public void RemoveTrackRangeFromQueue_EnvelopeCarriesTheAppendUpdateID()
    {
        // The range removal must carry the UpdateID FROM THE APPEND RESPONSE (design
        // section 7 step 4): this pins the exact argument shape the launch path builds.
        string soap = SonosCastTarget.BuildSoapEnvelope(
            "RemoveTrackRangeFromQueue",
            new[]
            {
                new KeyValuePair<string, string>("InstanceID", "0"),
                new KeyValuePair<string, string>("UpdateID", "7"),
                new KeyValuePair<string, string>("StartingIndex", "1"),
                new KeyValuePair<string, string>("NumberOfTracks", "4"),
            });

        Assert.Contains("<u:RemoveTrackRangeFromQueue xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\">", soap, StringComparison.Ordinal);
        Assert.Contains("<UpdateID>7</UpdateID>", soap, StringComparison.Ordinal);
        Assert.Contains("<StartingIndex>1</StartingIndex>", soap, StringComparison.Ordinal);
        Assert.Contains("<NumberOfTracks>4</NumberOfTracks>", soap, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "0:00:00")]
    [InlineData(83, "0:01:23")]
    [InlineData(3723, "1:02:03")]
    [InlineData(-5, "0:00:00")]
    public void FormatHms_RendersTheResDurationAttribute(int seconds, string expected)
    {
        Assert.Equal(expected, SonosCastTarget.FormatHms(TimeSpan.FromSeconds(seconds)));
    }

    // --- Host normalization (review finding: IPv6 and scheme handling) ---

    [Theory]
    [InlineData("192.168.1.50", "http://192.168.1.50:1400")]
    [InlineData("192.168.1.50:1409", "http://192.168.1.50:1409")]
    [InlineData("sonos.kitchen.lan", "http://sonos.kitchen.lan:1400")]
    [InlineData("fe80::1", "http://[fe80::1]:1400")]
    [InlineData("::1", "http://[::1]:1400")]
    [InlineData("[fe80::1]", "http://[fe80::1]:1400")]
    [InlineData("[fe80::1]:1409", "http://[fe80::1]:1409")]
    [InlineData(" 192.168.1.50 ", "http://192.168.1.50:1400")]
    public void ControlBase_BuildsAUriParseableBaseForEveryHostShape(string host, string expected)
    {
        string built = SonosCastTarget.ControlBase(host);

        Assert.Equal(expected, built);
        // The whole point of the normalization: the base must parse as a URI authority
        // instead of throwing UriFormatException on the cast path.
        Assert.True(Uri.TryCreate(built + "/xml/device_description.xml", UriKind.Absolute, out Uri? _), $"{built} must be a parseable absolute URI");
    }

    [Theory]
    [InlineData("http://192.168.1.50")]
    [InlineData("https://sonos.kitchen.lan")]
    public void ControlBase_SchemeBearingHost_RejectedWithAClearMessage(string host)
    {
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => SonosCastTarget.ControlBase(host));

        Assert.Contains("bare host", ex.Message, StringComparison.Ordinal);
        Assert.Contains(host, ex.Message, StringComparison.Ordinal);
    }

    // --- Target kind matching (design section 5) ---
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("sonos", true)]
    [InlineData("SONOS", true)]
    [InlineData("chromecast", false)]
    public void Matches_ReadsTargetKind(string? targetKind, bool expected)
    {
        SonosCastTarget target = NewTarget();
        Assert.Equal(expected, target.Matches(new CastTargetBinding { DeviceId = "d", Host = "h", TargetKind = targetKind }));
    }

    private static SonosCastTarget NewTarget()
        => new(new System.Net.Http.HttpClient(), Microsoft.Extensions.Logging.Abstractions.NullLogger<SonosCastTarget>.Instance);

    [Fact]
    public async Task TryLaunchAsync_EmptyTracksOrHost_IsNotApplicable()
    {
        SonosCastTarget target = NewTarget();
        using var cts = new CancellationTokenSource(1000);

        Assert.Equal(CastOutcome.NotApplicable, await target.TryLaunchAsync(new CastRequest("h", Array.Empty<CastTrack>(), null), cts.Token));
        Assert.Equal(CastOutcome.NotApplicable, await target.TryLaunchAsync(new CastRequest(" ", new[] { new CastTrack(Guid.NewGuid(), "t", null, null, null, null, "u") }, null), cts.Token));
    }
}
