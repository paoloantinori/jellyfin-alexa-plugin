using System;
using System.IO;
using Jellyfin.Plugin.AlexaSkill.Alexa.Cast;
using Xunit;

namespace Jellyfin.Plugin.AlexaSkill.Tests.Alexa.Cast;

/// <summary>
/// The CASTV2 codec tests (JF-1011): the golden bytes come from the spike's Python
/// probe codec (claudedocs/spike_chromecast-cast-arm_2026-12-08.md), an INDEPENDENT
/// implementation that was byte-validated against a real Nest Mini on 2026-12-08, so
/// these pins hold the C# encoder to the live wire, not to itself.
/// </summary>
public sealed class CastV2CodecTests
{
    /// <summary>Golden frame: CONNECT to receiver-0 on the connection namespace, produced by the probe's codec.</summary>
    private const string GoldenConnectHex =
        "000000590800120873656e6465722d741a0a72656365697665722d30222875726e3a782d636173743a636f6d2e676f6f676c652e636173742e74702e636f6e6e656374696f6e280032137b2274797065223a2022434f4e4e454354227d";

    /// <summary>Golden frame: PING to a transportId on the media namespace, produced by the probe's codec.</summary>
    private const string GoldenPingHex =
        "000000480800120873656e6465722d741a0474722d31222075726e3a782d636173743a636f6d2e676f6f676c652e636173742e6d65646961280032107b2274797065223a202250494e47227d";

    /// <summary>Hex-decodes the golden reference bytes.</summary>
    private static byte[] Hex(string hex)
    {
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        }

        return bytes;
    }

    [Fact]
    public void Encode_MatchesTheProbeGoldenBytes()
    {
        byte[] encoded = CastV2Codec.Encode("sender-t", "receiver-0", "urn:x-cast:com.google.cast.tp.connection", "{\"type\": \"CONNECT\"}");
        Assert.Equal(Hex(GoldenConnectHex), encoded);
    }

    [Fact]
    public void Encode_MediaNamespaceFrame_MatchesTheProbeGoldenBytes()
    {
        byte[] encoded = CastV2Codec.Encode("sender-t", "tr-1", "urn:x-cast:com.google.cast.media", "{\"type\": \"PING\"}");
        Assert.Equal(Hex(GoldenPingHex), encoded);
    }

    [Fact]
    public void Encode_Decode_RoundTrips()
    {
        string payload = "{\"type\":\"QUEUE_LOAD\",\"items\":[{\"media\":{\"contentId\":\"https://example.org/a?x=1&y=ü\"}}]}";
        byte[] encoded = CastV2Codec.Encode("sender-round", "transport-42", "urn:x-cast:com.google.cast.media", payload);

        Assert.True(CastV2Codec.TryDecode(encoded, out int consumed, out CastV2Message message));
        Assert.Equal(encoded.Length, consumed);
        Assert.Equal("sender-round", message.SourceId);
        Assert.Equal("transport-42", message.DestinationId);
        Assert.Equal("urn:x-cast:com.google.cast.media", message.Namespace);
        Assert.Equal(payload, message.PayloadJson);
    }

    [Fact]
    public void TryDecode_TwoFramesInOneBuffer_ConsumesOnlyTheFirst()
    {
        byte[] first = CastV2Codec.Encode("s", "d1", "urn:x-cast:a", "{\"type\":\"A\"}");
        byte[] second = CastV2Codec.Encode("s", "d2", "urn:x-cast:b", "{\"type\":\"B\"}");
        byte[] both = new byte[first.Length + second.Length];
        first.CopyTo(both, 0);
        second.CopyTo(both, first.Length);

        Assert.True(CastV2Codec.TryDecode(both, out int consumed, out CastV2Message message));
        Assert.Equal(first.Length, consumed);
        Assert.Equal("urn:x-cast:a", message.Namespace);

        Assert.True(CastV2Codec.TryDecode(both.AsSpan(consumed).ToArray(), out int consumed2, out CastV2Message secondMessage));
        Assert.Equal(second.Length, consumed2);
        Assert.Equal("urn:x-cast:b", secondMessage.Namespace);
    }

    [Fact]
    public void TryDecode_TruncatedBody_ReturnsFalse()
    {
        byte[] frame = CastV2Codec.Encode("s", "d", "urn:x-cast:a", "{\"type\":\"A\"}");
        // Keep the header plus one body byte short.
        Assert.False(CastV2Codec.TryDecode(frame[..^1], out _, out _));
    }

    [Fact]
    public void TryDecode_ShortHeader_ReturnsFalse()
    {
        Assert.False(CastV2Codec.TryDecode(new byte[] { 0, 0 }, out _, out _));
    }

    [Fact]
    public void TryDecode_OversizedDeclaredLength_Throws()
    {
        var oversized = new byte[8];
        oversized[0] = 0x7F;
        oversized[1] = 0xFF;
        oversized[2] = 0xFF;
        oversized[3] = 0xFF;
        Assert.Throws<InvalidOperationException>(() => CastV2Codec.TryDecode(oversized, out _, out _));
    }

    [Fact]
    public void TryDecode_UnknownStringField_IsSkipped()
    {
        // Hand-built frame carrying an unknown field 9 (length-delimited) before the
        // known fields: a receiver adding a field must not break the client.
        // body: field9("zzz"), field4(ns), field6(payload), field1(varint 0), field5(varint 0)
        byte[] ns = "urn:x-cast:a"u8.ToArray();
        byte[] payload = "{\"type\":\"A\"}"u8.ToArray();
        byte[] unknown = "zzz"u8.ToArray();
        var body = new MemoryStream();
        body.WriteByte((9 << 3) | 2);
        body.WriteByte((byte)unknown.Length);
        body.Write(unknown);
        body.WriteByte((4 << 3) | 2);
        body.WriteByte((byte)ns.Length);
        body.Write(ns);
        body.WriteByte((6 << 3) | 2);
        body.WriteByte((byte)payload.Length);
        body.Write(payload);
        byte[] bodyBytes = body.ToArray();

        var frame = new byte[4 + bodyBytes.Length];
        frame[0] = (byte)(bodyBytes.Length >> 24);
        frame[1] = (byte)(bodyBytes.Length >> 16);
        frame[2] = (byte)(bodyBytes.Length >> 8);
        frame[3] = (byte)bodyBytes.Length;
        bodyBytes.CopyTo(frame, 4);

        Assert.True(CastV2Codec.TryDecode(frame, out _, out CastV2Message message));
        Assert.Equal("urn:x-cast:a", message.Namespace);
        Assert.Equal("{\"type\":\"A\"}", message.PayloadJson);
    }
}
