using System.Reflection;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using M0LTE.OfdmFm.Hosting;
using Packet.Ax25.OfdmFm;

namespace Packet.SoundModem.Tests.OfdmFmTool;

[Collection(nameof(LinkTunerTransferTests))]
public class LinkTunerTests
{
    [Theory]
    [InlineData(StandardFormats.FirstContact)]
    [InlineData(20)]
    [InlineData(27)]
    [InlineData(31)]
    [InlineData(85)]
    public async Task K_frames_of_273_bytes_fill_a_real_burst_at_the_format_and_one_more_does_not(int format)
    {
        await using var rig = new StationRig(cold: true);
        rig.Host.SetIdentity("G4ABC");

        // The station's test seam that says where an address lives is internal to the library; locate the peer as a conversation would.
        typeof(M0LTE.OfdmFm.Station).GetMethod("Locate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(rig.Host.StationForTests, [LinkAddress.FromAscii("M0XYZ-1"), 2]);
        rig.StartTransmitter();

        int room = BurstRoomFor(format);
        int roomFrames = Math.Max(1, room / (OfdmFmLinkTuning.FrameBytes + 2));
        int k = Math.Clamp(roomFrames, 1, LinkTuner.MostFrames);
        LinkTuner.Compute(new LinkView(true, StandardFormats.Rate(format) * 1000, StandardFormats.Rate(format) * 1000, room, 2.203), OfdmFmLinkTuning.FrameBytes).K.Should().Be(k, $"the tuner's {k} frames are the room's {roomFrames}, capped at {LinkTuner.MostFrames}");

        for (int i = 1; i <= roomFrames + 1; i++)
        {
            rig.Host.Send(new byte[273], LinkAddress.FromAscii("M0XYZ-1"), LinkAddress.FromAscii("G4ABC"), LinkProtocol.Ax25Frame, new HostTag(i), reportWanted: false, format: format)
                .Should().Be(SendResult.Accepted);
        }

        await rig.PumpAsync(() => rig.Transmitted.Length >= roomFrames, "the first burst at the format");

        var first = rig.Transmitted.GroupBy(e => e.Burst).OrderBy(g => g.Key).First();
        first.Count().Should().Be(roomFrames, $"format {format} carries {room} bytes of room, {roomFrames} frames of 275 including the two-byte length");
        first.Select(e => e.Tag.Value).Should().NotContain(roomFrames + 1, "one more frame does not fit the burst");
    }

    /// <summary>The library's documented burst room at <paramref name="format"/>, mirroring <c>Station.BurstRoomFor</c>.</summary>
    private static int BurstRoomFor(int format)
    {
        int opening = StandardFormats.Describe(format).Opening switch
        {
            FormatOpening.Full => 2,
            FormatOpening.UpTo3000Hz => 5,
            _ => 9,
        };

        int symbols = 4;
        for (int s = 8; s <= StandardFormats.MaxSymbols; s += 4)
        {
            if (BurstRenderer.DefaultLeadSamples + ((opening + s) * BurstRenderer.SymbolSamples) > 120000)
            {
                break;
            }

            symbols = s;
        }

        return Math.Max(0, PayloadCodec.Capacity(format, symbols) - 4 - PayloadCodec.AddressBlockSize(1, false));
    }
}
