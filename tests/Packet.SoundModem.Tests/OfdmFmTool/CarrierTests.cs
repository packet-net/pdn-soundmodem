using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>The radio's carrier indication through the tool: the option, its two lines, and what the station does with it. A fake source stands in for the radio; no port is opened.</summary>
public class CarrierTests
{
    private static readonly LinkAddress Me = LinkAddress.FromAscii("G4ABC-1");

    [Fact]
    public void The_option_is_read_on_every_command()
    {
        string[] common = ["--device", "d", "--ptt", "serial:x", "--call", "G4ABC-1", "--carrier", "tait:/dev/serial/by-id/usb-Tait-if00"];

        CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC-1", "--carrier", "tait:/dev/ttyUSB0"]).Options!.Carrier.Should().Be("tait:/dev/ttyUSB0");
        CommandLine.Parse([.. new[] { "send" }, .. common, "--to", "M0XYZ-1", "hello"]).Options!.Carrier.Should().Be("tait:/dev/serial/by-id/usb-Tait-if00");
        CommandLine.Parse([.. new[] { "ping" }, .. common, "--to", "M0XYZ-1"]).Options!.Carrier.Should().NotBeNull();
        CommandLine.Parse([.. new[] { "answer" }, .. common]).Options!.Carrier.Should().NotBeNull();
        CommandLine.Parse([.. new[] { "call" }, .. common, "--to", "M0XYZ-1"]).Options!.Carrier.Should().NotBeNull();
        CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC-1"]).Options!.Carrier.Should().BeNull("without the option nothing changes");
    }

    [Theory]
    [InlineData("tait:")]
    [InlineData("tait")]
    [InlineData("flex:radio")]
    [InlineData("/dev/ttyUSB0")]
    [InlineData("tait:/dev/tty USB0")]
    [InlineData("")]
    public void A_bad_spec_is_one_plain_line(string spec)
    {
        ParseResult result = CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC-1", "--carrier", spec]);

        result.Options.Should().BeNull();
        result.Error.Should().Be("--carrier must be tait:DEVICE, such as tait:/dev/ttyUSB0");
    }

    [Fact]
    public void The_spec_gives_the_control_port()
    {
        CarrierSpec.Parse("tait:/dev/ttyUSB0", out string port).Should().BeNull();
        port.Should().Be("/dev/ttyUSB0");
    }

    [Fact]
    public void The_tool_says_when_the_radio_first_answers_when_it_stops_and_when_it_is_back_and_says_nothing_of_present_and_gone()
    {
        var radio = new FakeRadio();
        var lines = new List<string>();
        var carrier = new LoggedCarrier(radio, "the radio on /dev/ttyUSB0", lines.Add);

        _ = carrier.Busy;
        lines.Should().BeEmpty("a radio that has not spoken yet is not news");
        radio.Set(false);
        carrier.Busy.Should().BeFalse();
        radio.Set(true);
        carrier.Busy.Should().BeTrue();
        radio.Set(false);
        _ = carrier.Busy;
        radio.Set(null);
        carrier.Busy.Should().BeNull();
        _ = carrier.Busy;
        radio.Set(true);
        carrier.Busy.Should().BeTrue();

        lines.Should().Equal(
            "Carrier indication from the radio on /dev/ttyUSB0 available",
            "Carrier indication from the radio on /dev/ttyUSB0 lost: the station goes by what it hears",
            "Carrier indication from the radio on /dev/ttyUSB0 back");
    }

    [Fact]
    public void The_method_in_charge_is_said_once_it_is_known_and_when_it_changes()
    {
        var lines = new List<string>();
        var method = new CarrierMethod(radioAsked: false);
        method.Follow(lines.Add);
        lines.Should().BeEmpty("nothing is known yet");

        method.Trace("Hiss floor -67 dBFS between 4 and 5 kHz");
        method.Trace("Hiss floor -63 dBFS between 4 and 5 kHz");
        method.Trace("Stopped holding for a carrier: quiet for 20 s");
        method.Trace("Heard M0XYZ-1: 1 datagram, signal 30 dB");
        method.Trace("Stopped holding for a carrier: quiet for 60 s");
        method.Trace("No hiss floor: the top of the band is too quiet");
        method.Trace("Hiss floor -33 dBFS at the top of the band");

        lines.Should().Equal("Carrier detect: hiss, 4 to 5 kHz", "Carrier detect: none, decoding only", "Carrier detect: hiss, 10 to 16 kHz");
    }

    [Fact]
    public void A_radio_that_is_lost_leaves_what_is_really_in_charge_and_takes_over_again_when_it_is_back()
    {
        var radio = new FakeRadio();
        var lines = new List<string>();
        var method = new CarrierMethod(radioAsked: true);
        var carrier = new LoggedCarrier(radio, "the radio", _ => { }, method);
        method.Follow(lines.Add);

        void Set(bool? busy)
        {
            radio.Set(busy);
            _ = carrier.Busy;
        }

        Set(false);
        Set(true);
        Set(null);
        Set(false);
        method.Trace("Hiss floor -33 dBFS at the top of the band");
        Set(null);
        Set(true);

        lines.Should().Equal(
            "Carrier detect: radio (Tait)",
            "Carrier detect: none, decoding only (radio lost)",
            "Carrier detect: radio (Tait)",
            "Carrier detect: hiss, 10 to 16 kHz (radio lost)",
            "Carrier detect: radio (Tait)");
    }

    [Fact]
    public void Silence_that_says_nothing_of_the_hiss_is_none_after_thirty_seconds_of_the_stations_clock()
    {
        var lines = new List<string>();
        var method = new CarrierMethod(radioAsked: false);
        method.Follow(lines.Add);
        method.At(20);
        lines.Should().BeEmpty();
        method.Short.Should().Be(("finding", false));
        method.At(30);
        method.At(40);
        method.Short.Should().Be(("none", true));
        method.Trace("Hiss floor -33 dBFS at the top of the band");
        method.At(50);
        lines.Should().Equal("Carrier detect: none, decoding only", "Carrier detect: hiss, 10 to 16 kHz");
    }

    [Fact]
    public void A_radio_not_yet_heard_is_said_so_and_what_was_known_before_the_log_follows_is_said_then()
    {
        var lines = new List<string>();
        var silent = new CarrierMethod(radioAsked: true);
        silent.Follow(lines.Add);
        silent.Trace("Hiss floor -33 dBFS at the top of the band");
        var early = new CarrierMethod(radioAsked: true);
        early.Radio(true);
        early.Follow(lines.Add);

        lines.Should().Equal("Carrier detect: hiss, 10 to 16 kHz (radio: no report yet)", "Carrier detect: radio (Tait)");
    }

    [Fact]
    public void A_link_that_does_not_work_is_told_from_a_radio_with_nothing_to_report()
    {
        var radio = new FakeRadio();
        bool down = false;
        var lines = new List<string>();
        var method = new CarrierMethod(radioAsked: true);
        var carrier = new LoggedCarrier(radio, "the radio", _ => { }, method, () => down);
        method.Follow(lines.Add);
        method.Trace("Hiss floor -33 dBFS at the top of the band");
        _ = carrier.Busy;
        method.Short.Should().Be(("hiss 10-16 kHz (radio: no report yet)", false));
        down = true;
        _ = carrier.Busy;
        _ = carrier.Busy;
        method.Short.Should().Be(("hiss 10-16 kHz (radio: no link)", true));

        lines.Should().Equal("Carrier detect: hiss, 10 to 16 kHz (radio: no report yet)", "Carrier detect: hiss, 10 to 16 kHz (radio: no link)");
    }

    // The next two run the real modem, so that a change of the library's words fails here. Each ends or is checked before the 30 s fallback could give the same answer.

    [Theory]
    [InlineData(18000, "Carrier detect: hiss, 10 to 16 kHz")]
    [InlineData(4500, "Carrier detect: hiss, 5 to 7 kHz")]
    [InlineData(0, "Carrier detect: none, decoding only")]
    public async Task The_modem_in_use_really_says_what_the_method_is_read_from(double audioTopHz, string expected) =>
        (await HeardByTheModemAsync(Hiss(audioTopHz, rms: 0.1, seconds: 20))).Should().Equal(expected);

    [Theory]
    [InlineData(18000, "Carrier detect: hiss, 10 to 16 kHz")]
    [InlineData(4500, "Carrier detect: hiss, 5 to 7 kHz")]
    public async Task The_modem_in_use_really_says_when_it_gives_the_hiss_up_after_a_minute_of_quiet(double audioTopHz, string found)
    {
        // The quiet is a carrier's: not steady, and with the hiss's own shape gone. On a low band the modem lets go of a steady one sooner with the band kept, and reads one of the hiss's shape as the level turned down.
        IEnumerable<float[]> quiet = Enumerable.Range(0, 65).SelectMany(second => Hiss(1500, rms: second % 2 == 0 ? 0.002 : 0.006, seconds: 1));
        (await HeardByTheModemAsync(Hiss(audioTopHz, rms: 0.1, seconds: 20).Concat(quiet))).Should().Equal(found, "Carrier detect: none, decoding only");
    }

    private static async Task<string[]> HeardByTheModemAsync(IEnumerable<float[]> audio)
    {
        await using var rig = new StationRig();
        var lines = new List<string>();
        await using var log = new StampedLog(TimeProvider.System, line => { lock (lines) { lines.Add(line[13..]); } });
        await using var session = new ToolSession(rig.Host, "G4ABC-1", null, detail: false, canTransmit: false, log, TimeProvider.System);
        session.Start().Should().BeNull();
        foreach (float[] block in audio)
        {
            rig.Channel.ProcessReceive(block);
        }

        await log.DisposeAsync();
        lines.Should().NotContain(l => l.Contains("iss floor", StringComparison.Ordinal), "the detail stays out of the ordinary log");
        return [.. lines.Where(l => l.StartsWith("Carrier detect", StringComparison.Ordinal))];
    }

    /// <summary>A receiver's hiss in 20 ms blocks: white noise through a steep low-pass. With no top at all, a steady tone in the voice band.</summary>
    private static IEnumerable<float[]> Hiss(double topHz, double rms, int seconds)
    {
        var random = new Random(1);
        var state = new double[8];
        double w = 2 * Math.PI * Math.Max(topHz, 100) / 48000;
        long n = 0;
        for (int b = 0; b < seconds * 50; b++)
        {
            var block = new float[960];
            for (int i = 0; i < block.Length; i++, n++)
            {
                if (topHz <= 0)
                {
                    block[i] = (float)(0.03 * Math.Sin(2 * Math.PI * 1000 * n / 48000));
                    continue;
                }

                double x = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
                double[] q = [0.5098, 0.6013, 0.9, 2.5629];
                for (int k = 0; k < 4; k++)
                {
                    double alpha = Math.Sin(w) / (2 * q[k]);
                    double a0 = 1 + alpha;
                    double b0 = (1 - Math.Cos(w)) / 2 / a0;
                    double y = (b0 * x) + state[k * 2];
                    state[k * 2] = (2 * b0 * x) - (-2 * Math.Cos(w) / a0 * y) + state[(k * 2) + 1];
                    state[(k * 2) + 1] = (b0 * x) - ((1 - alpha) / a0 * y);
                    x = y;
                }

                block[i] = (float)(rms * x);
            }

            yield return block;
        }
    }

    [Fact]
    public async Task Carrier_present_holds_the_stations_transmission_and_absent_releases_it()
    {
        var radio = new FakeRadio();
        var lines = new List<string>();
        radio.Set(true);
        await using var rig = new StationRig(radio: new LoggedCarrier(radio, "the radio", lines.Add));
        rig.Host.SetIdentity("G4ABC");
        rig.StartTransmitter();
        rig.WaitForTransmitter = false;
        rig.Host.Send(new byte[30], LinkAddress.Everyone, Me, LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);

        await rig.FeedAsync(60 * 50);
        rig.Air.KeyAttempts.Should().Be(0, "a minute of carrier from the radio and nothing was keyed");

        radio.Set(false);
        rig.WaitForTransmitter = true;
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the datagram to go once the radio said the carrier was gone");
        lines.Should().Equal("Carrier indication from the radio available");
    }

    [Fact]
    public async Task A_source_that_is_lost_falls_back_to_detection_and_the_tool_says_so()
    {
        var radio = new FakeRadio();
        var lines = new List<string>();
        radio.Set(true);
        await using var rig = new StationRig(radio: new LoggedCarrier(radio, "the radio", lines.Add));
        rig.Host.SetIdentity("G4ABC");
        rig.StartTransmitter();
        rig.WaitForTransmitter = false;
        rig.Host.Send(new byte[30], LinkAddress.Everyone, Me, LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);
        await rig.FeedAsync(30 * 50);
        rig.Air.KeyAttempts.Should().Be(0);

        radio.Set(null);
        rig.WaitForTransmitter = true;
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the datagram to go once the radio stopped answering");

        lines.Should().Equal("Carrier indication from the radio available", "Carrier indication from the radio lost: the station goes by what it hears");
    }

    [Fact]
    public async Task The_stations_trace_says_present_gone_and_not_available_at_the_detail_level()
    {
        var radio = new FakeRadio();
        await using var rig = new StationRig(radio: new LoggedCarrier(radio, "the radio", _ => { }));
        rig.WaitForTransmitter = false;
        var trace = new List<TraceEvent>();
        rig.Host.Trace += trace.Add;
        rig.Host.TraceLevel = TraceLevel.Detail;
        rig.Host.SetIdentity("G4ABC");

        radio.Set(true);
        await rig.FeedAsync(2);
        radio.Set(false);
        await rig.FeedAsync(2);
        radio.Set(null);
        await rig.FeedAsync(2);

        trace.Select(t => t.Text).Where(t => t.StartsWith("Carrier from the radio", StringComparison.Ordinal)).Should().Equal(
            "Carrier from the radio: present", "Carrier from the radio: gone", "Carrier from the radio: not available");
    }
}
