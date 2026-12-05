using AwesomeAssertions;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>
/// The daemon's side of the adaptive OFDM-FM station: what the configuration accepts and refuses,
/// and that the station is attached as a port a KISS host reaches, listening only until a host
/// gives it a callsign.
/// </summary>
public class OfdmFmDaemonTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pdnsm-ofdm-cfg").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string json)
    {
        string path = Path.Combine(_dir, "soundmodem.json");
        File.WriteAllText(path, json);
        return path;
    }

    private (DaemonConfig? Config, string Error) Load(string modems)
    {
        string path = Write($$"""{"device":"null","modems":[{{modems}}]}""");
        DaemonConfig? config = DaemonConfig.TryLoad(path, out string error);
        return (config, error);
    }

    [Fact]
    public void An_Ofdm_Fm_Entry_Alone_Loads_And_Runs_The_Channel_At_48_KHz()
    {
        (DaemonConfig? config, string error) = Load(
            """{"subChannel":0,"mode":"ofdm-fm","occupiedBandwidthKhz":11,"port":8103}""");

        error.Should().BeEmpty();
        config!.Modems.Should().ContainSingle();
        config.Modems[0].OccupiedBandwidthKhz.Should().Be(11);
        StationFactory.DspRateOf(config.Modems).Should().Be(48000);
    }

    [Fact]
    public void Ofdm_Fm_Refuses_A_Second_Entry()
    {
        (DaemonConfig? config, string error) = Load(
            """{"subChannel":0,"mode":"ofdm-fm"},{"subChannel":1,"mode":"ofdm-fm"}""");

        config.Should().BeNull();
        error.Should().Contain("only one per channel");
    }

    [Fact]
    public void Ofdm_Fm_Refuses_Any_Other_Modem_Beside_It()
    {
        (DaemonConfig? config, string error) = Load(
            """{"subChannel":0,"mode":"ofdm-fm"},{"subChannel":1,"mode":"afsk1200"}""");

        config.Should().BeNull();
        error.Should().Contain("runs alone on its radio");
    }

    [Fact]
    public void Ofdm_Fm_Refuses_A_Frequency_Because_It_Occupies_The_Band_From_DC()
    {
        (DaemonConfig? config, string error) = Load(
            """{"subChannel":0,"mode":"ofdm-fm","frequency":1500}""");

        config.Should().BeNull();
        error.Should().Contain("from DC upwards");
    }

    [Fact]
    public void Ofdm_Fm_Refuses_A_Callsign_Setting_Because_Only_A_Host_Gives_One()
    {
        (DaemonConfig? config, string error) = Load(
            """{"subChannel":0,"mode":"ofdm-fm","identify":{"callsign":"M0LTE"}}""");

        config.Should().BeNull();
        error.Should().Contain("\"identify\" does not apply to ofdm-fm")
            .And.Contain("callsign comes only from a host");
    }

    [Theory]
    [InlineData("""{"subChannel":0,"mode":"ofdm-fm","bandwidth":2000}""", "\"bandwidth\" does not apply")]
    [InlineData("""{"subChannel":0,"mode":"ofdm-fm","acceptPlainIl2p":true}""", "\"acceptPlainIl2p\" does not apply")]
    [InlineData("""{"subChannel":0,"mode":"ofdm-fm","offsetPairs":2}""", "\"offsetPairs\" does not apply")]
    [InlineData("""{"subChannel":0,"mode":"ofdm-fm","transmitOnlyUnderLease":true}""", "\"transmitOnlyUnderLease\" does not apply")]
    public void Ofdm_Fm_Refuses_A_Setting_That_Belongs_To_Another_Mode(string modem, string expected)
    {
        (DaemonConfig? config, string error) = Load(modem);

        config.Should().BeNull();
        error.Should().Contain(expected);
    }

    [Fact]
    public void A_Bandwidth_Cap_Below_The_Narrowest_Burst_Is_Refused()
    {
        (DaemonConfig? config, string error) = Load(
            """{"subChannel":0,"mode":"ofdm-fm","occupiedBandwidthKhz":0.5}""");

        config.Should().BeNull();
        error.Should().Contain("narrowest OFDM-FM burst");
    }

    [Fact]
    public void A_Bandwidth_Cap_On_Another_Mode_Is_Refused()
    {
        (DaemonConfig? config, string error) = Load(
            """{"subChannel":0,"mode":"afsk1200","occupiedBandwidthKhz":11}""");

        config.Should().BeNull();
        error.Should().Contain("only an \"ofdm-fm\" entry takes one");
    }

    [Fact]
    public async Task The_Station_Is_A_Modem_Driven_Port_And_Transmits_Nothing_Without_A_Callsign()
    {
        var channel = new SoundModemChannel(48000);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });

        channel.Ports.Should().ContainKey(0);
        channel.Ports[0].Mode.Should().Be("ofdm-fm");
        channel.Ports[0].ModemDriven.Should().BeTrue("the KISS server must not apply TXDELAY and friends");
        service.Host.StationForTests.Callsign.Should().BeNull();

        Func<Task> send = () => channel.EnqueueTransmit(0, FramePortFrames.Rr("M0LTE", "G4ABC"));

        await send.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no callsign set*");
    }

    [Fact]
    public void Ofdm_Fm_Refuses_A_Leftover_Polyglot_Section()
    {
        string path = Write("""{"device":"null","modems":[{"subChannel":0,"mode":"ofdm-fm"}],"polyglotPort":8120}""");
        DaemonConfig? config = DaemonConfig.TryLoad(path, out string error);

        config.Should().BeNull();
        error.Should().Contain("polyglot");
    }

    [Fact]
    public void The_Identification_Note_Is_Kept_In_The_State_Directory()
    {
        string? withHome = OfdmFmStationService.NotePath(
            "/etc/pdn/soundmodem.json", "alsa:hw:1,0",
            name => name switch { "XDG_STATE_HOME" => _dir, _ => null });

        withHome.Should().NotBeNull();
        Path.GetDirectoryName(withHome).Should().Be(Path.Combine(_dir, "pdn-soundmodem"));
        Path.GetExtension(withHome).Should().Be(".txt");

        OfdmFmStationService.NotePath(null, "alsa:hw:1,0", _ => _dir).Should().BeNull(
            "a station configured from flags alone has no file to name");
        OfdmFmStationService.NotePath("/etc/pdn/soundmodem.json", "alsa", _ => null).Should().BeNull(
            "with no state directory and no home there is nowhere to keep it");
    }
}
