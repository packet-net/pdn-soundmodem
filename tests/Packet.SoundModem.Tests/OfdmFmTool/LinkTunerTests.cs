using System.Reflection;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using LinkTuner = M0LTE.OfdmFm.Hosting.LinkTuner;
using LinkView = M0LTE.OfdmFm.Hosting.LinkView;
using OfdmFmLinkTuning = Packet.Ax25.OfdmFm.OfdmFmLinkTuning;
using Tuning = M0LTE.OfdmFm.Hosting.Tuning;

namespace Packet.SoundModem.Tests.OfdmFmTool;

[Collection(nameof(LinkTunerTransferTests))]
public class LinkTunerTests
{
    private static Tuning At(double outKbit, double backKbit, int burstRoomBytes = 4096, double replyUpper = 2.203, bool located = true) =>
        LinkTuner.Compute(new LinkView(located, outKbit * 1000, backKbit * 1000, burstRoomBytes, replyUpper), OfdmFmLinkTuning.FrameBytes);

    [Fact]
    public void Until_the_link_is_located_and_both_rates_are_known_it_is_one_frame_and_thirty_seconds()
    {
        LinkTuner.Compute(new LinkView(false, null, null, 0, null), OfdmFmLinkTuning.FrameBytes).Should().Be(new Tuning(1, TimeSpan.FromSeconds(30)));
        LinkTuner.Compute(new LinkView(false, 70400, 70400, 4096, 2.203), OfdmFmLinkTuning.FrameBytes).Should().Be(new Tuning(1, TimeSpan.FromSeconds(30)), "not located: the rates are not about this peer yet");
        LinkTuner.Compute(new LinkView(true, 70400, null, 4096, 2.203), OfdmFmLinkTuning.FrameBytes).Should().Be(new Tuning(1, TimeSpan.FromSeconds(30)), "the way back is not known");
        LinkTuner.Compute(new LinkView(true, null, 70400, 4096, 2.203), OfdmFmLinkTuning.FrameBytes).Should().Be(new Tuning(1, TimeSpan.FromSeconds(30)));
        LinkTuner.Compute(new LinkView(true, 0, 70400, 4096, 2.203), OfdmFmLinkTuning.FrameBytes).Should().Be(new Tuning(1, TimeSpan.FromSeconds(30)));
        LinkTuner.Compute(new LinkView(true, 70400, 70400, 4096, null), OfdmFmLinkTuning.FrameBytes).Should().Be(new Tuning(1, TimeSpan.FromSeconds(30)), "no reply wait: no path to time yet");
    }

    [Fact]
    public void The_window_is_the_frames_one_burst_carries()
    {
        At(12.5, 12.5, burstRoomBytes: 3574).K.Should().Be(12, "3574 bytes hold 12 frames of 275");
        At(26.1, 26.1, burstRoomBytes: 7456).K.Should().Be(27, "7456 bytes hold 27 frames of 275");
        At(70.4, 70.4, burstRoomBytes: 44).K.Should().Be(1, "first contact carries less than one full frame");
    }

    [Fact]
    public void The_window_is_the_burst_room_divided_by_a_frame_and_its_length()
    {
        At(70.4, 70.4, burstRoomBytes: 0).K.Should().Be(1);
        At(70.4, 70.4, burstRoomBytes: 274).K.Should().Be(1, "one frame needs 275 bytes, the frame and its two-byte length");
        At(70.4, 70.4, burstRoomBytes: 275).K.Should().Be(1);
        At(70.4, 70.4, burstRoomBytes: 550).K.Should().Be(2);
        At(70.4, 70.4, burstRoomBytes: 275 * LinkTuner.MostFrames).K.Should().Be(LinkTuner.MostFrames);
        At(70.4, 70.4, burstRoomBytes: 1_000_000).K.Should().Be(LinkTuner.MostFrames);
    }

    [Fact]
    public void The_window_is_the_frames_one_burst_carries_at_every_rate()
    {
        // The library's documented burst room: the payload's capacity at the airtime ceiling, less the prelude to a located address and
        // one From run. Its own real-burst test proves this figure; here it is the input the host divides.
        for (int format = 0; format < StandardFormats.Count; format++)
        {
            int room = BurstRoomFor(format);
            int expected = Math.Clamp(room / (OfdmFmLinkTuning.FrameBytes + 2), 1, LinkTuner.MostFrames);
            double rate = StandardFormats.Rate(format) * 1000;
            rate.Should().BeGreaterThan(0);

            LinkTuner.Compute(new LinkView(true, rate, rate, room, 2.203), OfdmFmLinkTuning.FrameBytes).K.Should().Be(
                expected, $"format {format} carries {room} bytes a burst");
        }
    }

    [Fact]
    public void The_timer_is_the_upper_wait_plus_a_full_reply_burst_and_our_decode_of_it()
    {
        At(70.4, 70.4).T1V.Should().Be(ExpectedTimer(2.203, 70400));
        At(70.4, 0.25).T1V.Should().Be(ExpectedTimer(2.203, 250));
    }

    [Fact]
    public void The_timer_follows_the_rate_back_only()
    {
        At(70.4, 70.4).T1V.Should().Be(At(0.25, 70.4).T1V, "the window follows the rate out, the timer the rate back");
        At(70.4, 0.25).T1V.Should().BeGreaterThan(At(70.4, 12.5).T1V, "a long frame at the slow back rate makes the reply burst longer");
    }

    [Fact]
    public void The_timer_never_falls_under_the_upper_reply_wait()
    {
        foreach (double rate in new[] { 250.0, 12500.0, 26100.0, 70400.0, 1e9 })
        {
            At(70.4, rate / 1000).T1V.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2.203));
        }
    }

    [Fact]
    public void The_timer_for_the_burst_that_just_went_is_its_own_upper_wait_plus_a_full_reply_burst_and_our_decode()
    {
        LinkTuner.Timer(5.0, 70400, OfdmFmLinkTuning.FrameBytes).Should().Be(ExpectedTimer(5.0, 70400));
        LinkTuner.Timer(5.0, 250, OfdmFmLinkTuning.FrameBytes).Should().Be(ExpectedTimer(5.0, 250));
        LinkTuner.Timer(-1, 70400, OfdmFmLinkTuning.FrameBytes).Should().Be(ExpectedTimer(0, 70400), "a nonsensical figure is held at no wait");
        Action nullBack = () => LinkTuner.Timer(5.0, null, OfdmFmLinkTuning.FrameBytes);
        nullBack.Should().Throw<ArgumentOutOfRangeException>("a timer for an unknown back rate would cover the wrong burst");
    }

    private static TimeSpan ExpectedTimer(double upperSeconds, double backBitsPerSecond)
    {
        double fullBurst = Math.Max(2.5, ((OfdmFmLinkTuning.FrameBytes + 2) * 8 / backBitsPerSecond) + 0.5);
        return TimeSpan.FromSeconds(upperSeconds + fullBurst + (ReplyWait.PeerDecodeFactor * fullBurst));
    }

    [Fact]
    public void A_falling_rate_shrinks_the_window_and_lengthens_the_timer()
    {
        Tuning fast = At(70.4, 70.4, burstRoomBytes: 20112);
        Tuning middle = At(26.1, 26.1, burstRoomBytes: 7456);
        Tuning slow = At(12.5, 0.25, burstRoomBytes: 3574);

        fast.K.Should().BeGreaterThan(middle.K);
        middle.K.Should().BeGreaterThan(slow.K);
        slow.T1V.Should().BeGreaterThan(fast.T1V);
    }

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
