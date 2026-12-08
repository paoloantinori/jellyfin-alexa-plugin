using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Jellyfin.Plugin.AlexaSkill.Alexa.Cast;

/// <summary>
/// The CASTV2 wire codec (JF-1011): one protobuf <c>CastMessage</c> per 4-byte
/// big-endian length-prefixed frame over the receiver's TLS socket (port 8009).
/// Hand-rolled per the spike verdict (claudedocs/spike_chromecast-cast-arm_2026-12-08.md,
/// Fable peer consult): SIX fields, two wire types, no schema dependency.
/// </summary>
/// <remarks>
/// Field map (the live-verified shape; the spike's Python probe byte-validated it
/// against a real Nest Mini on 2026-12-08):
/// <list type="bullet">
/// <item>1: protocol_version, varint, always 0 (CASTV2_1_0);</item>
/// <item>2: source_id, length-delimited string;</item>
/// <item>3: destination_id, length-delimited string;</item>
/// <item>4: namespace, length-delimited string;</item>
/// <item>5: payload_type, varint, always 0 (UTF8 JSON);</item>
/// <item>6: payload_utf8, length-delimited string.</item>
/// </list>
/// The decoder skips unknown fields (forward compatibility: a receiver adding a
/// field must not break the client) and rejects a frame whose declared length
/// exceeds the sane bound, so a corrupt stream surfaces as a parse failure
/// instead of a giant allocation.
/// </remarks>
internal static class CastV2Codec
{
    /// <summary>The largest frame the codec will decode (the largest payload we send is the QUEUE_LOAD batch; receiver frames are smaller).</summary>
    internal const int MaxFrameBytes = 512 * 1024;

    /// <summary>Encodes one frame.</summary>
    /// <param name="sourceId">The sender identity ("sender-...").</param>
    /// <param name="destinationId">The destination ("receiver-0" or the app's transportId).</param>
    /// <param name="namespace">The protocol namespace URI.</param>
    /// <param name="payloadJson">The JSON payload text.</param>
    /// <returns>The framed bytes, ready to write to the socket.</returns>
    internal static byte[] Encode(string sourceId, string destinationId, string @namespace, string payloadJson)
    {
        // The payload is the frame's dominant string (the whole QUEUE_LOAD batch): it is
        // UTF8-encoded ONCE and shared by the sizing and the writing pass; the three
        // tiny id/namespace strings keep the count-then-encode shape.
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
        int bodyLength = VarintSize(0) + StringFieldSize(sourceId) + StringFieldSize(destinationId)
            + StringFieldSize(@namespace) + VarintSize(0) + 1 + VarintByteCount(payloadBytes.Length) + payloadBytes.Length;
        var frame = new byte[4 + bodyLength];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)bodyLength);
        int i = 4;
        WriteVarintField(ref i, frame, 1, 0);
        WriteStringField(ref i, frame, 2, sourceId);
        WriteStringField(ref i, frame, 3, destinationId);
        WriteStringField(ref i, frame, 4, @namespace);
        WriteVarintField(ref i, frame, 5, 0);
        frame[i++] = (byte)((6 << 3) | 2);
        i += EncodeVarint(frame, i, payloadBytes.Length);
        payloadBytes.CopyTo(frame, i);
        return frame;
    }

    /// <summary>
    /// Attempts to decode one frame from the buffer head. Unknown fields are skipped
    /// by wire type; a field repeated by a hostile peer takes the LAST value (protobuf
    /// semantics), and a truncated header or body yields false so the caller can read
    /// more bytes before retrying.
    /// </summary>
    /// <param name="buffer">The bytes read so far (the frame is consumed from the head on success).</param>
    /// <param name="consumed">On success, the byte count consumed from the buffer head.</param>
    /// <param name="message">On success, the decoded message.</param>
    /// <returns>False when the buffer holds no complete frame yet; throws <see cref="InvalidOperationException"/> on a structurally invalid frame (oversized declared length).</returns>
    internal static bool TryDecode(ReadOnlySpan<byte> buffer, out int consumed, out CastV2Message message)
    {
        consumed = 0;
        message = default;
        if (buffer.Length < 4)
        {
            return false;
        }

        uint declared = BinaryPrimitives.ReadUInt32BigEndian(buffer);
        if (declared > MaxFrameBytes)
        {
            throw new InvalidOperationException($"CASTV2 frame declares {declared} bytes, over the {MaxFrameBytes} sane bound");
        }

        if (buffer.Length < 4 + declared)
        {
            return false;
        }

        ReadOnlySpan<byte> body = buffer.Slice(4, (int)declared);
        string source = string.Empty, destination = string.Empty, ns = string.Empty, payload = string.Empty;
        int i = 0;
        while (i < body.Length)
        {
            byte tag = body[i++];
            int field = tag >> 3;
            int wireType = tag & 0x07;
            if (wireType == 0)
            {
                // Varint (fields 1 and 5 here): read and discard; the values are constants.
                _ = ReadVarint(body, ref i);
            }
            else if (wireType == 2)
            {
                // The unsigned comparison cannot be fooled by a length varint at or
                // above 2^31 (an int cast would go negative and slip the guard,
                // surfacing as the wrong exception type downstream; code-review A6).
                ulong length = ReadVarint(body, ref i);
                if (length > (ulong)(body.Length - i))
                {
                    throw new InvalidOperationException("CASTV2 frame ends inside a length-delimited field");
                }

                string text = Encoding.UTF8.GetString(body.Slice(i, (int)length));
                i += (int)length;
                switch (field)
                {
                    case 2: source = text; break;
                    case 3: destination = text; break;
                    case 4: ns = text; break;
                    case 6: payload = text; break;
                }
            }
            else
            {
                // Fixed32/fixed64/groups: a shape this client never speaks and cannot
                // skip safely, so it is a protocol break, not silence.
                throw new InvalidOperationException($"CASTV2 frame carries wire type {wireType} the codec does not speak");
            }
        }

        consumed = 4 + (int)declared;
        message = new CastV2Message(source, destination, ns, payload);
        return true;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> body, ref int i)
    {
        ulong value = 0;
        int shift = 0;
        while (true)
        {
            if (i >= body.Length)
            {
                throw new InvalidOperationException("CASTV2 frame ends inside a varint");
            }

            byte b = body[i++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }

            shift += 7;
            if (shift > 63)
            {
                throw new InvalidOperationException("CASTV2 varint exceeds 10 bytes");
            }
        }
    }

    private static int VarintSize(int value)
        => 1 + VarintByteCount(value);

    private static int StringFieldSize(string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        return 1 + VarintByteCount(byteCount) + byteCount;
    }

    private static void WriteVarintField(ref int i, byte[] frame, int field, int value)
    {
        frame[i++] = (byte)(field << 3);
        i += EncodeVarint(frame, i, value);
    }

    private static void WriteStringField(ref int i, byte[] frame, int field, string value)
    {
        frame[i++] = (byte)((field << 3) | 2);
        int byteCount = Encoding.UTF8.GetByteCount(value);
        i += EncodeVarint(frame, i, byteCount);
        i += Encoding.UTF8.GetBytes(value, 0, value.Length, frame, i);
    }

    private static int EncodeVarint(byte[] target, int offset, int value)
    {
        ulong v = (ulong)value;
        int written = 0;
        while (true)
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            target[offset + written++] = (byte)(b | (v == 0 ? 0 : 0x80));
            if (v == 0)
            {
                return written;
            }
        }
    }

    private static int VarintByteCount(int value)
    {
        int count = 1;
        uint v = (uint)value;
        while (v >= 0x80)
        {
            v >>= 7;
            count++;
        }

        return count;
    }
}

/// <summary>One decoded CASTV2 frame: the four strings the client consumes (varint fields are constants).</summary>
/// <param name="SourceId">The sender the frame claims to be.</param>
/// <param name="DestinationId">The destination the frame answers to.</param>
/// <param name="Namespace">The protocol namespace URI.</param>
/// <param name="PayloadJson">The JSON payload text.</param>
internal readonly record struct CastV2Message(string SourceId, string DestinationId, string Namespace, string PayloadJson);
