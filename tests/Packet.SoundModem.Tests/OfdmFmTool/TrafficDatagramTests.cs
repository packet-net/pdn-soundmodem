using System.Buffers.Binary;
using AwesomeAssertions;
using M0LTE.OfdmFm;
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
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(1, time, 40);
        counts.Add(2, time.AddSeconds(1), 40);
        counts.Add(4, time.AddSeconds(2), 40);
        counts.Add(4, time.AddSeconds(2), 40);

        counts.Received.Should().Be(4, "received counts every traffic datagram, the duplicate too");
        counts.Lost.Should().Be(1, "sequence 3 is the gap");
        counts.Duplicates.Should().Be(1);
        counts.Bytes.Should().Be(160);
        counts.NextExpected.Should().Be(5);
    }

    [Fact]
    public void Counting_starts_at_the_first_sequence_seen_not_at_one()
    {
        var counts = new TrafficCounts();
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(10, time, 32);
        counts.Add(11, time.AddSeconds(1), 32);

        counts.Received.Should().Be(2);
        counts.Lost.Should().Be(0, "listen started mid-run");
        counts.NextExpected.Should().Be(12);
    }

    [Fact]
    public void A_late_unseen_sequence_below_the_next_expected_is_reordering_not_loss_even_with_an_earlier_send_time()
    {
        var counts = new TrafficCounts();
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(1, time, 32);
        counts.Add(3, time.AddSeconds(1), 32);
        counts.Lost.Should().Be(1);
        TrafficRestart? restart = counts.Add(2, time, 32);

        restart.Should().BeNull();
        counts.Received.Should().Be(3);
        counts.Lost.Should().Be(0, "sequence 2 arrived late with an earlier send time and fills the gap");
        counts.Duplicates.Should().Be(0);
        counts.NextExpected.Should().Be(4);
    }

    [Fact]
    public void A_restart_is_only_sequence_1_arriving_with_a_newer_send_time()
    {
        var counts = new TrafficCounts();
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(1, time, 32);
        counts.Add(2, time.AddSeconds(1), 32);
        counts.Add(5, time.AddSeconds(2), 32);
        counts.Lost.Should().Be(2);

        TrafficRestart? restart = counts.Add(1, time.AddSeconds(3), 32);
        restart.Should().Be(new TrafficRestart(3, 2, 0, 96));
        counts.Received.Should().Be(1, "sequence 1 with a newer time started a new run");
        counts.Lost.Should().Be(0);
        counts.Duplicates.Should().Be(0);
        counts.Bytes.Should().Be(32);
        counts.NextExpected.Should().Be(2);
    }

    [Fact]
    public void A_late_duplicate_with_an_earlier_send_time_is_a_duplicate_not_a_restart()
    {
        var counts = new TrafficCounts();
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(1, time, 32);
        counts.Add(2, time.AddSeconds(1), 32);
        TrafficRestart? restart = counts.Add(1, time, 32);

        restart.Should().BeNull();
        counts.Received.Should().Be(3);
        counts.Duplicates.Should().Be(1);
        counts.Lost.Should().Be(0);
        counts.NextExpected.Should().Be(3);
    }

    [Fact]
    public void A_backward_clock_step_does_not_reset_counts()
    {
        var counts = new TrafficCounts();
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(1, time.AddSeconds(10), 32);
        TrafficRestart? restart = counts.Add(2, time, 32);

        restart.Should().BeNull();
        counts.Received.Should().Be(2);
        counts.Lost.Should().Be(0);
        counts.Duplicates.Should().Be(0);
        counts.NextExpected.Should().Be(3);
    }

    [Fact]
    public void A_repeat_of_sequence_1_with_the_first_ones_send_time_is_a_duplicate_not_a_restart()
    {
        var counts = new TrafficCounts();
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(1, time.AddSeconds(10), 32);
        counts.Add(2, time.AddSeconds(11), 32);
        TrafficRestart? restart = counts.Add(1, time.AddSeconds(10), 32);

        restart.Should().BeNull("a late copy of sequence 1 carries the first sequence 1's send time");
        counts.Received.Should().Be(3);
        counts.Duplicates.Should().Be(1);
        counts.Lost.Should().Be(0);
        counts.NextExpected.Should().Be(3);
    }

    [Fact]
    public void Sequence_1_with_a_different_send_time_restarts_even_after_a_clock_step()
    {
        var counts = new TrafficCounts();
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(1, time.AddSeconds(10), 32);
        counts.Add(2, time.AddSeconds(11), 32);
        TrafficRestart? restart = counts.Add(1, time.AddSeconds(5), 32);

        restart.Should().Be(new TrafficRestart(2, 0, 0, 64), "the clock stepped back and the far end restarted");
        counts.Received.Should().Be(1);
        counts.Bytes.Should().Be(32);
        counts.NextExpected.Should().Be(2);
        counts.Add(1, time.AddSeconds(5), 32).Should().BeNull("the same sequence 1 send time is now a duplicate");
        counts.Duplicates.Should().Be(1);
    }

    [Fact]
    public void A_duplicate_first_datagram_is_a_duplicate_not_a_restart()
    {
        var counts = new TrafficCounts();
        DateTimeOffset time = DateTimeOffset.FromUnixTimeMilliseconds(1000);
        counts.Add(1, time, 32);
        TrafficRestart? restart = counts.Add(1, time, 32);

        restart.Should().BeNull();
        counts.Received.Should().Be(2);
        counts.Duplicates.Should().Be(1);
    }

    [Fact]
    public void A_status_line_carries_the_rates_formats_signal_key_up_lead_hold_and_burst_counts()
    {
        var address = LinkAddress.FromAscii("M0XYZ-1");
        double outRate = StandardFormats.Rate(31) * 1000.0;
        double backRate = StandardFormats.Rate(29) * 1000.0;
        var link = new LinkStateEvent(address, true, 31, outRate, backRate, 300, LinkKnowledge.Report, 2, false, 280, 1.2, 2.4, LinkPathState.Up);

        string line = StatusLines.Format("M0XYZ-1", link, 29.4, 88, 18, 3, 1);

        line.Should().Be($"Neighbour M0XYZ-1: out {PingSummary.Rate(outRate)} kbit/s (format 31), back {PingSummary.Rate(backRate)} kbit/s (format 29), held to format 18, signal 29 dB, key-up lead 88 ms, 3 decoded, 1 failed in the last 10 s");
    }

    [Fact]
    public void The_back_format_comes_from_the_link_states_rate_and_edges_and_format_zero_is_kept()
    {
        var address = LinkAddress.FromAscii("M0XYZ-1");
        var link = new LinkStateEvent(address, true, 31, 70_400, StandardFormats.Rate(0) * 1000.0, 300, LinkKnowledge.Report, 2, false, 280, 1.2, 2.4, LinkPathState.Up);

        StatusLines.BackFormat(link).Should().Be(0);
        string line = StatusLines.Format("M0XYZ-1", link, null, null, null, 0, 0);
        line.Should().Contain($"back {PingSummary.Rate(StandardFormats.Rate(0) * 1000.0)} kbit/s (format 0)");

        var otherEdges = new LinkStateEvent(address, true, StandardFormats.FirstContact, 250, StandardFormats.Rate(0) * 1000.0, 300, LinkKnowledge.Report, 2, false, 280, 1.2, 2.4, LinkPathState.Up);
        StatusLines.BackFormat(otherEdges).Should().Be(0, "no format with the out format's edges matches, so the one matching format overall is used");
        StatusLines.Format("M0XYZ-1", otherEdges, null, null, null, 0, 0).Should().Contain($"back {PingSummary.Rate(StandardFormats.Rate(0) * 1000.0)} kbit/s (format 0)");

        var notFound = new LinkStateEvent(address, true, 31, 70_400, 12_345.0, 300, LinkKnowledge.Report, 2, false, 280, 1.2, 2.4, LinkPathState.Up);
        StatusLines.BackFormat(notFound).Should().BeNull("no format matches the rate");
        StatusLines.Format("M0XYZ-1", notFound, null, null, null, 0, 0).Should().Contain("back 12.3 kbit/s").And.NotContain("back 12.3 kbit/s (format");
    }

    [Fact]
    public void A_measured_trace_line_gives_the_neighbour_and_its_held_format_and_failed_lines_do_not_clear_it()
    {
        StatusLines.TryReadMeasured(
            "Measured M0XYZ-1: signal 31 dB, estimate now 29.8 dB, margin 3 dB, path good for 24.2 kbit/s [format 31, measurement 5, faster format 24 waits for a second burst, held to format 18 after a failure]",
            out string name, out int? held, out bool openingOnly).Should().BeTrue();
        name.Should().Be("M0XYZ-1");
        held.Should().Be(18);
        openingOnly.Should().BeFalse();

        StatusLines.TryReadMeasured(
            "Measured station 9 from the opening only: signal 20 dB, estimate now 29.8 dB, margin 3 dB, path good for 12.5 kbit/s [format 29, measurement 4]",
            out name, out held, out openingOnly).Should().BeTrue();
        name.Should().Be("station 9");
        held.Should().BeNull();
        openingOnly.Should().BeTrue();

        StatusLines.TryReadMeasured(
            "Measured M0XYZ-1: signal 31 dB, estimate now 29.8 dB, margin 3 dB, path good for 24.2 kbit/s [format 416, measurement 5, held to format 416 after a failure]",
            out name, out held, out openingOnly).Should().BeTrue();
        held.Should().Be(416, "a held format above the old 255 bound is kept");

        var holds = new Dictionary<string, int>();
        StatusLines.ApplyMeasuredHold(holds, "Measured M0XYZ-1: signal 31 dB, estimate now 29.8 dB, margin 3 dB, path good for 24.2 kbit/s [format 31, measurement 5, held to format 18 after a failure]");
        holds["M0XYZ-1"].Should().Be(18);
        StatusLines.ApplyMeasuredHold(holds, "Measured M0XYZ-1 from the opening only: signal 20 dB, estimate now 29.8 dB, margin 3 dB, path good for 12.5 kbit/s [format 31, measurement 6]");
        holds["M0XYZ-1"].Should().Be(18, "a failed burst's opening-only line does not clear the hold");
        StatusLines.ApplyMeasuredHold(holds, "Measured M0XYZ-1: signal 31 dB, estimate now 29.8 dB, margin 3 dB, path good for 24.2 kbit/s [format 31, measurement 7]");
        holds.Should().NotContainKey("M0XYZ-1", "a decoded burst's measured line without a hold clears it");
    }

    [Fact]
    public void A_status_line_leaves_out_what_the_station_has_not_learned_yet()
    {
        string line = StatusLines.Format("address 12345678", null, null, null, null, 0, 0);

        line.Should().Be("Neighbour address 12345678: 0 decoded, 0 failed in the last 10 s");
    }
}
