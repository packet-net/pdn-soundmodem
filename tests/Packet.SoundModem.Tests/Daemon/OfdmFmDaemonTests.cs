using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Kiss;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Audio;
using Packet.SoundModem.Tests.Kiss;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using System.Collections.Concurrent;
using Packet.SoundModem.Waterfall;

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

    [Theory]
    [InlineData(null, null, "ofdm-fm: Receive level set: capture 20 dB (hiss at -24 dBFS)")]
    [InlineData(5.0, null, "ofdm-fm: Receive level left as set: capture 5 dB (hiss at -30 dBFS)")]
    [InlineData(null, 5.0, "ofdm-fm: Receive level left as set: capture 5 dB (hiss at -30 dBFS)")]
    public void The_Receive_Level_Is_Set_Unless_The_Operator_Chose_One(double? configured, double? remembered, string expected)
    {
        var channel = new SoundModemChannel(48000);
        var lines = new List<string>();
        var journal = new StationJournal("", lines.Add, lines.Add);
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        var card = FakeMixer.Cm108();
        string state = Path.Combine(_dir, "mixer-state.json");
        if (remembered is double db)
        {
            MixerStateFile.TryWrite(state, new MixerState { Device = "card", CaptureGainDb = db }, out _).Should().BeTrue();
        }

        MixerRuntime runtime = MixerRuntime.Start(
            card, new AlsaMixerConfig { CaptureGainDb = configured, StateFile = state }, "soundmodem.json", "card", _ => { }, out _)!;
        using var service = new OfdmFmStationService(channel, config, journal, page: null, options: new() { RunJobsInline = true });
        service.SetReceiveLevel(soundCard: true, card, runtime, 48000, captureControls: null);
        var air = new HissSource(card) { AtZeroDb = -30 - (card.CaptureDb("Mic")!.Value) };
        if (expected.Contains("set: capture 20", StringComparison.Ordinal))
        {
            air.AtZeroDb = -44;
        }

        for (int i = 0; i < 60; i++)
        {
            channel.ProcessReceive(air.Noise(0.1));
        }

        lines.Should().Contain(expected);
    }

    [Fact]
    public void A_Station_With_No_Sound_Card_Sets_No_Receive_Level()
    {
        var channel = new SoundModemChannel(48000);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(channel, config, journal, page: null, options: new() { RunJobsInline = true });

        service.SetReceiveLevel(soundCard: false, mixer: null, runtime: null, 48000, captureControls: null);

        service.Host.ReceiveLevel.Should().BeNull();
    }

    [Fact]
    public void A_Host_Callsign_Is_Accepted_And_The_Station_Will_Then_Transmit()
    {
        var channel = new SoundModemChannel(48000);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });

        service.SetIdentity("M0LTE").Should().Be(Packet.ModemHost.IdentityResult.Accepted);
        service.Callsign.Should().Be("M0LTE");

        OfdmFmFramePort.Plan(FramePortFrames.Rr("M0LTE", "G4ABC"))
            .Should().NotBeNull("the frame port is the station's transmitter and reads a normal AX.25 frame");
    }

    [Fact]
    public async Task Sethw_Gives_The_Station_Its_Callsign_And_Is_Echoed()
    {
        var channel = new SoundModemChannel(48000);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });
        await using var server = new KissTcpServer(channel, port: 0, subChannel: 0);
        server.Start();
        using KissTestClient client = await KissTestClient.ConnectAsync(server);

        await client.SendAsync(new KissFrame(0, KissCommand.SetHardware,
            System.Text.Encoding.ASCII.GetBytes("M0LTE")));

        await client.ReadUntilAsync(
            frames => frames.Any(f => f.Command == KissCommand.SetHardware), "the SETHW echo");
        service.Callsign.Should().Be("M0LTE");
    }

    [Fact]
    public async Task A_Reserved_Ui_Frame_Gives_The_Callsign_And_Is_Not_Transmitted()
    {
        var channel = new SoundModemChannel(48000);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });
        byte[] frame = Ax25UiFrame.Build(
            "G4ABC", "PDNID", System.Text.Encoding.ASCII.GetBytes("M0LTE"));

        Func<Task> send = () => channel.EnqueueTransmit(0, frame);

        await send.Should().ThrowAsync<FrameConsumedException>(
            "the identity frame is taken for the port and never announced");
        service.Callsign.Should().Be("M0LTE");
        service.Host.Snapshot().Should().BeEmpty("the identity frame never goes on air");
    }

    [Theory]
    [InlineData("M0LTE-1 \r")]
    [InlineData("M0LTE-1\r\n")]
    [InlineData("M0LTE-1\t")]
    public async Task A_Reserved_Ui_Frame_Padded_As_Bpq_Sends_Its_Beacon_Text_Still_Gives_The_Callsign(string text)
    {
        // BPQ's beacon text (BTEXT to UNPROTO=PDNID), which is how BPQ gives this port a callsign,
        // ends with a space and a carriage return.
        var channel = new SoundModemChannel(48000);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });
        byte[] frame = Ax25UiFrame.Build("G4ABC", "PDNID", System.Text.Encoding.ASCII.GetBytes(text));

        Func<Task> send = () => channel.EnqueueTransmit(0, frame);

        await send.Should().ThrowAsync<FrameConsumedException>();
        service.Callsign.Should().Be("M0LTE-1");
    }

    [Fact]
    public async Task Sethw_With_A_Trailing_Line_Ending_Gives_The_Callsign()
    {
        var channel = new SoundModemChannel(48000);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });
        await using var server = new KissTcpServer(channel, port: 0, subChannel: 0);
        server.Start();
        using KissTestClient client = await KissTestClient.ConnectAsync(server);

        await client.SendAsync(new KissFrame(0, KissCommand.SetHardware,
            System.Text.Encoding.ASCII.GetBytes("M0LTE\r\n")));

        await client.ReadUntilAsync(
            frames => frames.Any(f => f.Command == KissCommand.SetHardware), "the SETHW echo");
        service.Callsign.Should().Be("M0LTE");
    }

    [Fact]
    public async Task Kiss_Timing_Parameters_On_The_Modem_Driven_Port_Change_Nothing()
    {
        var channel = new SoundModemChannel(48000);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });
        await using var server = new KissTcpServer(channel, port: 0, subChannel: 0);
        server.Start();
        using KissTestClient client = await KissTestClient.ConnectAsync(server);
        int txDelay = channel.Csma.TxDelayMilliseconds;
        int persistence = channel.Csma.Persistence;
        int slot = channel.Csma.SlotTimeMilliseconds;

        await client.SendAsync(new KissFrame(0, KissCommand.TxDelay, [20]));
        await client.SendAsync(new KissFrame(0, KissCommand.Persistence, [40]));
        await client.SendAsync(new KissFrame(0, KissCommand.SlotTime, [10]));
        await client.FenceAsync();

        channel.Csma.TxDelayMilliseconds.Should().Be(txDelay);
        channel.Csma.Persistence.Should().Be(persistence);
        channel.Csma.SlotTimeMilliseconds.Should().Be(slot);
    }

    [Fact]
    public async Task A_Frame_Goes_Through_The_Daemon_Port_Between_Two_Stations_On_A_Fake_Clock()
    {
        await using var a = new StationRig(seed: 11);
        await using var b = new StationRig(seed: 12);
        var timeline = new Lock();
        a.Air.Timeline = timeline;
        b.Air.Timeline = timeline;
        a.Air.Radiated = chunk => b.Channel.ProcessReceive(chunk);
        b.Air.Radiated = chunk => a.Channel.ProcessReceive(chunk);
        a.Host.SetIdentity("G4ABC").Should().Be(Packet.ModemHost.IdentityResult.Accepted);
        b.Host.SetIdentity("M0XYZ").Should().Be(Packet.ModemHost.IdentityResult.Accepted);
        using var portA = OfdmFmFramePort.Attach(a.Channel, 0, a.Host);
        using var portB = OfdmFmFramePort.Attach(b.Channel, 0, b.Host);
        var heard = new ConcurrentQueue<byte[]>();
        b.Channel.FrameReceived += (_, frame) => heard.Enqueue(frame);
        a.StartTransmitter();
        b.StartTransmitter();

        byte[] frame = Ax25UiFrame.Build(
            "G4ABC", "IDENT", System.Text.Encoding.ASCII.GetBytes("hello from the daemon port"));
        Task sent = a.Channel.EnqueueTransmit(0, frame);
        await StationRig.PumpAsync(
            () => sent.IsCompleted && heard.Count >= 1, "the frame to reach the other station", a, b);

        sent.IsFaulted.Should().BeFalse($"the port refused it: {sent.Exception?.GetBaseException().Message}");
        sent.IsCompletedSuccessfully.Should().BeTrue("the port completes when the burst has gone");
        heard.Should().ContainSingle().Which.Should().Equal(frame);
    }

    [Fact]
    public async Task Two_Daemon_Stations_Exchange_A_Kiss_Frame_With_Ackmode_And_Identities()
    {
        await using var a = new StationRig(seed: 11);
        await using var b = new StationRig(seed: 12);
        var timeline = new Lock();
        a.Air.Timeline = timeline;
        b.Air.Timeline = timeline;
        a.Air.Radiated = chunk => b.Channel.ProcessReceive(chunk);
        b.Air.Radiated = chunk => a.Channel.ProcessReceive(chunk);
        var journal = new StationJournal("", _ => { }, _ => { });
        using var serviceA = new OfdmFmStationService(
            a.Channel, new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" }, journal, null, a.Host);
        using var serviceB = new OfdmFmStationService(
            b.Channel, new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" }, journal, null, b.Host);
        a.StartTransmitter();
        b.StartTransmitter();
        await using var aServer = new KissTcpServer(a.Channel, port: 0, subChannel: 0);
        await using var bServer = new KissTcpServer(b.Channel, port: 0, subChannel: 0);
        aServer.Start();
        bServer.Start();
        using KissTestClient aClient = await KissTestClient.ConnectAsync(aServer);
        using KissTestClient bClient = await KissTestClient.ConnectAsync(bServer);

        // A gets its callsign from SETHW.
        await aClient.SendAsync(new KissFrame(0, KissCommand.SetHardware,
            System.Text.Encoding.ASCII.GetBytes("G4ABC")));
        await aClient.ReadUntilAsync(
            frames => frames.Any(f => f.Command == KissCommand.SetHardware), "A's SETHW echo");
        serviceA.Callsign.Should().Be("G4ABC");

        // A different callsign is refused, and the refusal names the one in use. The handler goes
        // on before the frame is sent: the applied SETHW echo is written to this client before its
        // event is raised, so a handler added after reading the echo can be handed that applied
        // event instead of this refusal. Only the attempt naming G9XYZ can settle it.
        var refused = new TaskCompletionSource<KissHardwareEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        aServer.HardwareCommand += e =>
        {
            if (e.Description.Contains("G9XYZ", StringComparison.Ordinal))
            {
                refused.TrySetResult(e);
            }
        };
        await aClient.SendAsync(new KissFrame(0, KissCommand.SetHardware,
            System.Text.Encoding.ASCII.GetBytes("G9XYZ")));
        KissHardwareEvent verdict = await refused.Task.Within("A's refused SETHW");
        verdict.Applied.Should().BeFalse();
        verdict.Description.Should().Contain("G4ABC");
        serviceA.Callsign.Should().Be("G4ABC");

        // B gets its callsign from the reserved identity frame, which never goes on air.
        byte[] identity = Ax25UiFrame.Build(
            "M0XYZ", "PDNID", System.Text.Encoding.ASCII.GetBytes("M0XYZ"));
        await bClient.SendAsync(new KissFrame(0, KissCommand.Data, identity));
        await bClient.FenceAsync();
        serviceB.Callsign.Should().Be("M0XYZ");

        // TXTAIL is ignored on the port.
        int tail = a.Channel.Csma.TxTailMilliseconds;
        await aClient.SendAsync(new KissFrame(0, KissCommand.TxTail, [10]));
        await aClient.FenceAsync();
        a.Channel.Csma.TxTailMilliseconds.Should().Be(tail);

        // A frame goes in at A and comes out at B, and A's ACKMODE id comes back after the burst.
        byte[] payload = new byte[40];
        new Random(7).NextBytes(payload);
        byte[] frame = Ax25UiFrame.Build("G4ABC", "IDENT", payload);
        byte[] id = [0x12, 0x34];
        var heard = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acked = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        // On a task of its own: PumpAsync can feed a long stretch of audio before its first real
        // await, and run inline it would hold the test here until the give-up.
        Task pump = Task.Run(() => StationRig.PumpAsync(
            () => heard.Task.IsCompleted && acked.Task.IsCompleted,
            "the frame to reach B and its ACKMODE answer to return", a, b));
        Task readAtB = Task.Run(async () =>
        {
            await bClient.ReadUntilAsync(
                frames => frames.Any(f => f.Command == KissCommand.Data), "B's data frame");
            heard.TrySetResult(bClient.Frames.Last(f => f.Command == KissCommand.Data).Payload);
        });
        Task readAck = Task.Run(async () =>
        {
            await aClient.ReadUntilAsync(
                frames => frames.Any(f => f.Command == KissCommand.AckModeData
                    && f.Payload.Length >= 2 && f.Payload[0] == id[0] && f.Payload[1] == id[1]),
                "A's ACKMODE answer");
            acked.TrySetResult(aClient.Frames.Last(f => f.Command == KissCommand.AckModeData).Payload);
        });

        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. id, .. frame]));
        await Task.WhenAll(pump, readAtB, readAck);

        (await heard.Task).Should().Equal(frame);
        (await acked.Task).Should().Equal(id);
    }

    [Fact]
    public async Task A_Host_With_No_Callsign_Is_Told_So_Once_A_Minute()
    {
        var channel = new SoundModemChannel(48000);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var journal = new StationJournal("", lines.Enqueue, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });
        await using var server = new KissTcpServer(channel, port: 0, subChannel: 0);
        server.Start();
        using KissTestClient client = await KissTestClient.ConnectAsync(server);
        byte[] frame = Ax25UiFrame.Build("G4ABC", "IDENT", [1, 2, 3]);

        await client.SendAsync(new KissFrame(0, KissCommand.Data, frame));
        await client.ReadUntilAsync(
            frames => frames.Any(f => f.Command == KissCommand.Data), "the no-callsign advisory");
        System.Text.Encoding.ASCII.GetString(
                client.Frames.Last(f => f.Command == KissCommand.Data).Payload)
            .Should().Contain("no transmitter callsign");

        await client.SendAsync(new KissFrame(0, KissCommand.Data, frame));
        await client.FenceAsync();
        client.Frames.Count(f => f.Command == KissCommand.Data).Should().Be(
            1, "the advisory is sent at most once a minute to a client");
    }

    [Fact]
    public async Task An_Ignored_Kiss_Setting_Is_Warned_Once_And_Counted()
    {
        var channel = new SoundModemChannel(48000);
        var lines = new ConcurrentQueue<string>();
        var journal = new StationJournal("", lines.Enqueue, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });
        await using var server = new KissTcpServer(channel, port: 0, subChannel: 0);
        server.Start();

        foreach (int count in new[] { 34, 33, 33 })
        {
            using KissTestClient client = await KissTestClient.ConnectAsync(server);
            for (int i = 0; i < count; i++)
            {
                await client.SendAsync(new KissFrame(0, KissCommand.TxDelay, [20]));
            }

            await client.FenceAsync();
        }

        lines.Where(l => l.Contains("txdelay ignored", StringComparison.Ordinal))
            .Should().ContainSingle("the warning is once per setting per port per start");
        service.IgnoredKissSettings["txdelay"].Should().Be(100, "every one is counted");
    }

    [Fact]
    public async Task On_The_Shared_Port_All_Four_Ignored_Commands_Are_Counted_And_Change_Nothing()
    {
        var channel = new SoundModemChannel(48000);
        var lines = new ConcurrentQueue<string>();
        var journal = new StationJournal("", lines.Enqueue, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var service = new OfdmFmStationService(
            channel, config, journal, page: null, options: new() { RunJobsInline = true });
        await using var server = new KissTcpServer(channel, port: 0);
        server.Start();
        using KissTestClient client = await KissTestClient.ConnectAsync(server);
        int txDelay = channel.Csma.TxDelayMilliseconds;
        int persistence = channel.Csma.Persistence;
        int slot = channel.Csma.SlotTimeMilliseconds;
        int tail = channel.Csma.TxTailMilliseconds;

        await client.SendAsync(new KissFrame(0, KissCommand.TxDelay, [20]));
        await client.SendAsync(new KissFrame(0, KissCommand.Persistence, [40]));
        await client.SendAsync(new KissFrame(0, KissCommand.SlotTime, [10]));
        await client.SendAsync(new KissFrame(0, KissCommand.TxTail, [5]));
        await client.FenceAsync();

        channel.Csma.TxDelayMilliseconds.Should().Be(txDelay);
        channel.Csma.Persistence.Should().Be(persistence);
        channel.Csma.SlotTimeMilliseconds.Should().Be(slot);
        channel.Csma.TxTailMilliseconds.Should().Be(tail);
        service.IgnoredKissSettings.Should().BeEquivalentTo(
            new Dictionary<string, int>
            {
                ["txdelay"] = 1,
                ["persistence"] = 1,
                ["slottime"] = 1,
                ["txtail"] = 1,
            });
    }

    [Fact]
    public async Task A_Burst_Over_The_Key_Up_Bound_Is_Refused_And_Not_Keyed()
    {
        await using var a = new StationRig(seed: 11, maxKeyUpSeconds: 0.2);
        var notices = new ConcurrentQueue<string>();
        a.Host.Notice += notices.Enqueue;
        a.Host.SetIdentity("G4ABC").Should().Be(Packet.ModemHost.IdentityResult.Accepted);
        a.StartTransmitter();
        byte[] payload = new byte[200];
        new Random(5).NextBytes(payload);

        a.Host.Send(payload, LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(1))
            .Should().Be(Packet.ModemHost.SendResult.Accepted);
        await StationRig.PumpAsync(
            () => notices.Any(n => n.Contains("key-up bound", StringComparison.Ordinal)),
            "the key-up bound to refuse the burst", a);

        a.Transmitted.Should().BeEmpty("the burst is refused back to the station, not parked");
        a.Air.Keyups.Should().BeEmpty("nothing was keyed");
        notices.Should().ContainSingle(n => n.Contains("duty limit", StringComparison.Ordinal));
    }

}
