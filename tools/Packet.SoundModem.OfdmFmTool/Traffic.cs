using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The traffic datagram, this tool's own convention: the wire format is in <see cref="TrafficDatagram"/>.</summary>
internal static class Traffic
{
    public const byte Protocol = TrafficDatagram.Protocol;

    public const int HeaderSize = TrafficDatagram.HeaderSize;

    public static byte[] Make(uint sequence, DateTimeOffset sentUtc, int size) => TrafficDatagram.Make(sequence, sentUtc, size);

    public static bool TryRead(ReadOnlySpan<byte> payload, out uint sequence, out DateTimeOffset sentUtc) =>
        TrafficDatagram.TryRead(payload, out sequence, out sentUtc);
}
