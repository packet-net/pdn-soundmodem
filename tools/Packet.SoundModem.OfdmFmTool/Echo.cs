using System.Text;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// The ping's echo, this tool's own convention, carried as the datagram's payload under protocol byte <see cref="Protocol"/>: a kind byte, a two-byte sequence number (most significant first) and filler to the size asked for.
/// A request may also carry the sender's address, so that a listener can name a station it has only heard a ping from. A reply is the request with the kind changed, so it is the same length and keeps the address.
/// </summary>
/// <remarks>
/// The address sits after the three bytes the original convention used, behind two zero bytes that its filler can never produce, so a tool that predates the address still reads the kind and the sequence and answers.
/// </remarks>
internal static class Echo
{
    /// <summary>The protocol byte. Not one of the five the modem's protocol document names, and not one AX.25's PID field assigns: the rest is the host's to use.</summary>
    public const byte Protocol = 0xC1;

    /// <summary>Kind byte, then the sequence number.</summary>
    public const int HeaderSize = 3;

    /// <summary>The two marker bytes and the length byte that precede a carried address.</summary>
    public const int NameHeaderSize = 6;

    /// <summary>The longest address carried, which is the longest <c>--call</c>.</summary>
    public const int MostNameBytes = 16;

    public const byte Request = 1;

    public const byte Reply = 2;

    /// <summary>
    /// A request of <paramref name="size"/> bytes. The sender's address is carried when it is given and the size has room for it; the rest is filler.
    /// </summary>
    public static byte[] MakeRequest(ushort sequence, int size, string? name = null)
    {
        var payload = new byte[Math.Max(size, HeaderSize)];
        payload[0] = Request;
        payload[1] = (byte)(sequence >> 8);
        payload[2] = (byte)sequence;

        int fillerFrom = HeaderSize;
        if (!string.IsNullOrEmpty(name) && name.Length <= MostNameBytes && payload.Length >= NameHeaderSize + name.Length)
        {
            // Two zeroes, then the length. The original filler at these offsets is (i * 31) + sequence, which cannot be zero at both 3 and 4 for any sequence.
            payload[3] = 0;
            payload[4] = 0;
            payload[5] = (byte)name.Length;
            Encoding.ASCII.GetBytes(name, payload.AsSpan(NameHeaderSize));
            fillerFrom = NameHeaderSize + name.Length;
        }

        for (int i = fillerFrom; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31) + sequence);
        }

        return payload;
    }

    public static byte[] MakeReply(ReadOnlySpan<byte> request)
    {
        byte[] reply = request.ToArray();
        reply[0] = Reply;
        return reply;
    }

    public static bool TryRead(ReadOnlySpan<byte> payload, out byte kind, out ushort sequence) =>
        TryRead(payload, out kind, out sequence, out _);

    /// <summary>
    /// Reads the kind, the sequence and, when the request carries one, the sender's address. The address is null on a reply, on a request from a tool that did not carry one, and on anything that is not a well-formed address.
    /// </summary>
    public static bool TryRead(
        ReadOnlySpan<byte> payload, out byte kind, out ushort sequence, out string? name)
    {
        kind = 0;
        sequence = 0;
        name = null;
        if (payload.Length < HeaderSize || payload[0] is not (Request or Reply))
        {
            return false;
        }

        kind = payload[0];
        sequence = (ushort)((payload[1] << 8) | payload[2]);
        if (kind == Request && payload.Length >= NameHeaderSize && payload[3] == 0 && payload[4] == 0)
        {
            int length = payload[5];
            if (length is >= 1 and <= MostNameBytes && payload.Length >= NameHeaderSize + length)
            {
                ReadOnlySpan<byte> bytes = payload.Slice(NameHeaderSize, length);
                if (IsAddress(bytes))
                {
                    name = Encoding.ASCII.GetString(bytes);
                }
            }
        }

        return true;
    }

    private static bool IsAddress(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            if (b is not ((>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'/' or (byte)'-'))
            {
                return false;
            }
        }

        return true;
    }
}
