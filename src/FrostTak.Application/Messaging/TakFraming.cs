namespace FrostTak.Application.Messaging;

/// <summary>
/// TAK Protocol v1 stream framing. A streaming message is
/// <c>0xbf &lt;varint length&gt; &lt;TakMessage payload&gt;</c>; the mesh/UDP
/// variant is <c>0xbf &lt;version varint&gt; 0xbf &lt;payload&gt;</c>. Pure byte
/// work — no protobuf dependency.
/// </summary>
public static class TakFraming
{
    public const byte Magic = 0xbf;

    public static byte[] FrameStreaming(ReadOnlySpan<byte> payload)
    {
        Span<byte> len = stackalloc byte[10];
        var n = WriteVarint((ulong)payload.Length, len);
        var frame = new byte[1 + n + payload.Length];
        frame[0] = Magic;
        len[..n].CopyTo(frame.AsSpan(1));
        payload.CopyTo(frame.AsSpan(1 + n));
        return frame;
    }

    /// <summary>
    /// Try to read one complete streaming frame from the front of
    /// <paramref name="buffer"/>. On success returns the payload and how many
    /// bytes to drop. <paramref name="corrupt"/> is set when the lead byte is
    /// not the magic — a desync the caller should treat as fatal.
    /// </summary>
    public static bool TryReadStreamingFrame(ReadOnlySpan<byte> buffer, out byte[] payload, out int consumed, out bool corrupt)
    {
        payload = [];
        consumed = 0;
        corrupt = false;

        if (buffer.Length == 0)
        {
            return false;
        }

        if (buffer[0] != Magic)
        {
            corrupt = true;
            return false;
        }

        if (!TryReadVarint(buffer[1..], out var length, out var varintLen))
        {
            return false; // length varint not fully arrived yet
        }

        var header = 1 + varintLen;
        if (buffer.Length < header + (int)length)
        {
            return false; // payload not fully arrived yet
        }

        payload = buffer.Slice(header, (int)length).ToArray();
        consumed = header + (int)length;
        return true;
    }

    public static int WriteVarint(ulong value, Span<byte> dest)
    {
        var i = 0;
        while (value >= 0x80)
        {
            dest[i++] = (byte)(value | 0x80);
            value >>= 7;
        }

        dest[i++] = (byte)value;
        return i;
    }

    public static bool TryReadVarint(ReadOnlySpan<byte> src, out ulong value, out int bytesRead)
    {
        value = 0;
        bytesRead = 0;
        var shift = 0;
        foreach (var b in src)
        {
            value |= (ulong)(b & 0x7f) << shift;
            bytesRead++;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
            if (shift >= 64)
            {
                return false; // malformed varint
            }
        }

        return false; // ran out of bytes mid-varint
    }
}
