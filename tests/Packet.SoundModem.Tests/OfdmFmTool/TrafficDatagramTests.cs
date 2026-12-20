using System.Buffers.Binary;
using AwesomeAssertions;
using Packet.ModemHost;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

public class TrafficDatagramTests
{
    [Fact]
    public void The_header_is_magic_a_32_bit_sequence_and_the_send_time_then_a_printable_pattern()
    {
        DateTimeOffset sent = DateTimeOffset.FromUnixTimeMilliseconds(1_234_567_890_123);
        byte[] datagram = Traffic.Make(0x11223344, sent, 48);

        datagram.Should().HaveCount(48);
        datagram.AsSpan(0, 4).ToArray().Should().Equal("PDNT"u8.ToArray());
        BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4)).Should().Be(0x11223344);
        BinaryPrimitives.ReadUInt64BigEndian(datagram.AsSpan(8)).Should().Be(1_234_567_890_123UL);
        for (int i = 16; i < datagram.Length; i++)
        {
            datagram[i].Should().BeInRange((byte)0x20, (byte)0x7E);
            datagram[i].Should().Be((byte)(0x20 + ((i - 16) % 95)));
        }

        Traffic.TryRead(datagram, out uint sequence, out DateTimeOffset read).Should().BeTrue();
        sequence.Should().Be(0x11223344);
        read.Should().Be(sent);
    }

    [Fact]
    public void A_payload_without_the_magic_or_too_short_is_not_a_traffic_datagram()
    {
        Traffic.TryRead(new byte[16], out _, out _).Should().BeFalse();
        Traffic.TryRead(Traffic.Make(1, DateTimeOffset.UnixEpoch, 16), out _, out _).Should().BeTrue();
        Traffic.TryRead(new byte[15], out _, out _).Should().BeFalse();
        byte[] wrong = Traffic.Make(1, DateTimeOffset.UnixEpoch, 32);
        wrong[0] = (byte)'X';
        Traffic.TryRead(wrong, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void A_gap_and_a_duplicate_are_counted_separately_from_the_datagrams_received()
    {
        var counts = new TrafficCounts();
        counts.Add(1, 40);
        counts.Add(2, 40);
        counts.Add(4, 40);
        counts.Add(4, 40);

        counts.Received.Should().Be(4, "received counts every traffic datagram, the duplicate too");
        counts.Lost.Should().Be(1, "sequence 3 is the gap");
        counts.Duplicates.Should().Be(1);
        counts.Bytes.Should().Be(160);
        counts.NextExpected.Should().Be(5);
    }

    [Fact]
    public void A_lost_first_datagram_is_a_gap_from_sequence_one()
    {
        var counts = new TrafficCounts();
        counts.Add(2, 32);
        counts.Add(3, 32);

        counts.Received.Should().Be(2);
        counts.Lost.Should().Be(1, "each run starts at sequence 1");
        counts.Duplicates.Should().Be(0);
    }

    [Fact]
    public void A_status_line_carries_the_rates_formats_signal_lead_in_and_burst_counts()
    {
        var address = LinkAddress.FromAscii("M0XYZ-1");
        var link = new LinkStateEvent(address, true, 31, 70_400, 54_900, 300, LinkKnowledge.Report, 2, false, 280, 1.2, 2.4, LinkPathState.Up);

        string line = StatusLines.Format("M0XYZ-1", link, null, 29, 29.4, 88, 3, 1);

        line.Should().Be("Neighbour M0XYZ-1: out 70.4 kbit/s (format 31), back 54.9 kbit/s (format 29), signal 29 dB, lead-in 88 ms, 3 decoded, 1 failed in the last 10 s");
    }

    [Fact]
    public void A_status_line_leaves_out_what_the_station_has_not_learned_yet()
    {
        string line = StatusLines.Format("address 12345678", null, null, null, null, null, 0, 0);

        line.Should().Be("Neighbour address 12345678: 0 decoded, 0 failed in the last 10 s");
    }
}
