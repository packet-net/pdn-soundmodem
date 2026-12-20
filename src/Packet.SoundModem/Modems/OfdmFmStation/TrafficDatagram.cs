using System.Buffers.Binary;
using System.Text;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>
/// The pdn-ofdm traffic datagram, carried under protocol byte <see cref="Protocol"/>: a 16-byte header, then a printable ASCII pattern.
/// The header is the magic <c>PDNT</c>, a 32-bit sequence number (most significant byte first) and the send time in UTC Unix milliseconds (64-bit, most significant byte first).
/// The pattern cycles through the printable ASCII bytes 0x20 to 0x7E from the end of the header to the end of the datagram.
/// </summary>
public static class TrafficDatagram
{
    /// <summary>The protocol byte. Not one of the five the modem's protocol document names, and not AX.25's PID field assigns: the rest is the host's to use.</summary>
    public const byte Protocol = 0xC2;

    /// <summary>The four magic bytes: P, D, N, T.</summary>
    public static ReadOnlySpan<byte> Magic => "PDNT"u8;

    /// <summary>Magic, sequence number and send time: 4 + 4 + 8 bytes.</summary>
    public const int HeaderSize = 16;

    /// <summary>The first byte of the pattern: space.</summary>
    public const byte PatternFirst = 0x20;

    /// <summary>The last byte of the pattern: tilde.</summary>
    public const byte PatternLast = 0x7E;

    /// <summary>A datagram of <paramref name="size"/> bytes with this header and a printable pattern after it.</summary>
    /// <param name="sequence">The 32-bit sequence number.</param>
    /// <param name="sentUtc">The send time, UTC.</param>
    /// <param name="size">The whole datagram's size in bytes, at least <see cref="HeaderSize"/>.</param>
    public static byte[] Make(uint sequence, DateTimeOffset sentUtc, int size)
    {
        if (size < HeaderSize)
        {
            throw new ArgumentOutOfRangeException(nameof(size), $"A traffic datagram needs at least its {HeaderSize}-byte header.");
        }

        var datagram = new byte[size];
        Magic.CopyTo(datagram);
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(4), sequence);
        BinaryPrimitives.WriteUInt64BigEndian(datagram.AsSpan(8), (ulong)sentUtc.ToUnixTimeMilliseconds());
        int span = PatternLast - PatternFirst + 1;
        for (int i = HeaderSize; i < size; i++)
        {
            datagram[i] = (byte)(PatternFirst + ((i - HeaderSize) % span));
        }

        return datagram;
    }

    /// <summary>Reads the header of a traffic datagram. False when the payload is too short or its magic does not match.</summary>
    public static bool TryRead(ReadOnlySpan<byte> payload, out uint sequence, out DateTimeOffset sentUtc)
    {
        sequence = 0;
        sentUtc = default;
        if (payload.Length < HeaderSize || !payload[..Magic.Length].SequenceEqual(Magic))
        {
            return false;
        }

        sequence = BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
        ulong milliseconds = BinaryPrimitives.ReadUInt64BigEndian(payload[8..]);
        if (milliseconds > long.MaxValue)
        {
            return false;
        }

        try
        {
            sentUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        return true;
    }

    /// <summary>The payload as printable ASCII: the header and pattern as text, or null when any byte is outside 0x20 to 0x7E.</summary>
    public static string? Ascii(ReadOnlySpan<byte> payload)
    {
        foreach (byte b in payload)
        {
            if (b is < PatternFirst or > PatternLast)
            {
                return null;
            }
        }

        return Encoding.ASCII.GetString(payload);
    }
}
