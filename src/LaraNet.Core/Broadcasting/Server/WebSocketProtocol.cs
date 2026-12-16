using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Core.Broadcasting.Server;

/// <summary>Websocket opcodes (RFC 6455 §5.2).</summary>
internal enum WebSocketOpcode : byte
{
    Continuation = 0x0,
    Text = 0x1,
    Binary = 0x2,
    Close = 0x8,
    Ping = 0x9,
    Pong = 0xA,
}

/// <summary>A frame header read from a client.</summary>
internal readonly record struct FrameHeader(bool Fin, WebSocketOpcode Opcode, long PayloadLength, bool Masked, uint Mask, int HeaderLength, bool Rsv);

/// <summary>Server-side RFC 6455: the handshake, frame parsing and frame building. No allocation per received frame.</summary>
internal static class WebSocketProtocol
{
    private static ReadOnlySpan<byte> Guid => "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"u8;

    public const int CloseNormal = 1000;
    public const int CloseGoingAway = 1001;
    public const int CloseProtocolError = 1002;
    public const int CloseInvalidPayload = 1007;
    public const int CloseMessageTooBig = 1009;

    /// <summary><c>Sec-WebSocket-Accept</c> for <paramref name="key"/>.</summary>
    public static string ComputeAccept(string key)
    {
        Span<byte> input = stackalloc byte[128];
        var keyLength = Encoding.ASCII.GetBytes(key.AsSpan().Trim(), input);
        Guid.CopyTo(input[keyLength..]);
        Span<byte> hash = stackalloc byte[20];
        SHA1.HashData(input[..(keyLength + Guid.Length)], hash);
        return Convert.ToBase64String(hash);
    }

    /// <summary>
    /// Checks a handshake request as Ratchet's <c>RequestVerifier</c> (Reverb's negotiator) does. Returns null when
    /// it is a valid version-13 upgrade, else the status to answer (400, or 426 for another version).
    /// </summary>
    public static int? CheckHandshake(HttpRequest request, out string? key)
    {
        key = null;
        if (!HttpMethods.IsGet(request.Method))
            return 405;
        if (!request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase))
            return 400;
        if (!request.Headers.Connection.ToString().Contains("upgrade", StringComparison.OrdinalIgnoreCase))
            return 400;
        var candidate = request.Headers.SecWebSocketKey.ToString().Trim();
        if (candidate.Length != 24 || !IsBase64Of16(candidate))
            return 400;
        if (request.Headers.SecWebSocketVersion.ToString().Trim() != "13")
            return 426;
        key = candidate;
        return null;
    }

    private static bool IsBase64Of16(string value)
    {
        Span<byte> decoded = stackalloc byte[18];
        return Convert.TryFromBase64String(value, decoded, out var written) && written == 16;
    }

    /// <summary>Tries to read one frame header from <paramref name="buffer"/>. False when more bytes are needed.</summary>
    public static bool TryReadHeader(in ReadOnlySequence<byte> buffer, out FrameHeader header)
    {
        header = default;
        if (buffer.Length < 2)
            return false;
        Span<byte> head = stackalloc byte[14];
        var available = (int)Math.Min(14, buffer.Length);
        buffer.Slice(0, available).CopyTo(head);
        var b0 = head[0];
        var b1 = head[1];
        var fin = (b0 & 0x80) != 0;
        var rsv = (b0 & 0x70) != 0;
        var opcode = (WebSocketOpcode)(b0 & 0x0F);
        var masked = (b1 & 0x80) != 0;
        long length = b1 & 0x7F;
        var offset = 2;
        if (length == 126)
        {
            if (available < 4)
                return false;
            length = BinaryPrimitives.ReadUInt16BigEndian(head[2..]);
            offset = 4;
        }
        else if (length == 127)
        {
            if (available < 10)
                return false;
            var l = BinaryPrimitives.ReadUInt64BigEndian(head[2..]);
            length = l > long.MaxValue ? long.MaxValue : (long)l;
            offset = 10;
        }
        uint mask = 0;
        if (masked)
        {
            if (available < offset + 4)
                return false;
            mask = BinaryPrimitives.ReadUInt32LittleEndian(head[offset..]);
            offset += 4;
        }
        header = new FrameHeader(fin, opcode, length, masked, mask, offset, rsv);
        return true;
    }

    /// <summary>XORs <paramref name="data"/> with the 4-byte <paramref name="mask"/>, starting at mask byte <paramref name="maskOffset"/>.</summary>
    public static void Unmask(Span<byte> data, uint mask, int maskOffset)
    {
        Span<byte> key = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(key, mask);
        for (var i = 0; i < data.Length; i++)
            data[i] ^= key[(i + maskOffset) & 3];
    }

    /// <summary>One complete, unmasked server frame.</summary>
    public static byte[] BuildFrame(WebSocketOpcode opcode, ReadOnlySpan<byte> payload)
    {
        var headerLength = payload.Length < 126 ? 2 : payload.Length <= ushort.MaxValue ? 4 : 10;
        var frame = new byte[headerLength + payload.Length];
        WriteHeader(frame, opcode, payload.Length);
        payload.CopyTo(frame.AsSpan(headerLength));
        return frame;
    }

    private static void WriteHeader(byte[] frame, WebSocketOpcode opcode, int payloadLength)
    {
        frame[0] = (byte)(0x80 | (byte)opcode);
        if (payloadLength < 126)
        {
            frame[1] = (byte)payloadLength;
        }
        else if (payloadLength <= ushort.MaxValue)
        {
            frame[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)payloadLength);
        }
        else
        {
            frame[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2), (ulong)payloadLength);
        }
    }

    /// <summary>A text frame holding <paramref name="text"/> as UTF-8.</summary>
    public static byte[] TextFrame(string text)
    {
        var count = Encoding.UTF8.GetByteCount(text);
        var headerLength = count < 126 ? 2 : count <= ushort.MaxValue ? 4 : 10;
        var frame = new byte[headerLength + count];
        WriteHeader(frame, WebSocketOpcode.Text, count);
        Encoding.UTF8.GetBytes(text, frame.AsSpan(headerLength));
        return frame;
    }

    /// <summary>A close frame with <paramref name="code"/> and an optional short reason (≤ 123 bytes).</summary>
    public static byte[] CloseFrame(int code, string? reason = null)
    {
        var reasonBytes = reason is null ? [] : Encoding.UTF8.GetBytes(reason);
        if (reasonBytes.Length > 123)
            reasonBytes = reasonBytes[..123];
        Span<byte> payload = stackalloc byte[2 + reasonBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)code);
        reasonBytes.CopyTo(payload[2..]);
        return BuildFrame(WebSocketOpcode.Close, payload);
    }

    /// <summary>The close code a client close frame carries (1005 when it has none).</summary>
    public static int ReadCloseCode(ReadOnlySpan<byte> payload)
        => payload.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(payload) : 1005;

    /// <summary>A close code a client may send (RFC 6455 §7.4).</summary>
    public static bool IsValidCloseCode(int code)
        => code is >= 1000 and <= 1003 or >= 1007 and <= 1014 or >= 3000 and <= 4999;
}
