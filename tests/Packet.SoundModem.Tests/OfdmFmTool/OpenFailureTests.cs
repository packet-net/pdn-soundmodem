using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

[CollectionDefinition(nameof(OpenFailureTests), DisableParallelization = true)]
public class OpenFailureCollection;

/// <summary>Issue #1100: a device that will not open says what to do, in two lines.</summary>
[Collection(nameof(OpenFailureTests))]
public class OpenFailureTests
{
    private const string Denied = "Access to the path '/dev/hidraw0' is denied.";

    private static string[] Said(string diagnostic) =>
        diagnostic.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string[] PttSaid(string type, string path, Exception error) =>
        Said(DeviceDiagnostics.Ptt(new PttConfig { Type = type, Device = path }, null, error));

    private const string HidrawRemedy =
        "Run: sudo usermod -aG audio $USER, then log in again; if already in audio, check the node: ls -l /dev/hidraw*";

    /// <summary>A path that exists stands for a node the user may not open.</summary>
    [Theory]
    [InlineData("cm108", HidrawRemedy)]
    [InlineData("serial", "Run: sudo usermod -aG dialout $USER, then log in again; if already in dialout, stop what is using it, such as: sudo systemctl stop pdn-soundmodem")]
    public void A_Ptt_Node_That_Is_There_Says_Which_Group(string type, string remedy)
    {
        string node = Path.GetTempFileName();
        try
        {
            var error = new UnauthorizedAccessException($"Access to the path '{node}' is denied.");

            OpenFailure.Lines(PttSaid(type, node, error)).Should().Equal(
                $"cannot open the {type} PTT device \"{node}\": {error.Message}", remedy);
        }
        finally
        {
            File.Delete(node);
        }
    }

    [Fact]
    public void A_Missing_Serial_Port_Lists_The_Ports_Though_Net_Calls_It_Denied()
    {
        // What SerialPort.Open throws on Linux for a port that does not exist.
        var error = new UnauthorizedAccessException("Access to the port '/dev/ttyUSB-absent' is denied.");

        OpenFailure.Lines(PttSaid("serial", "/dev/ttyUSB-absent", error)).Should().Equal(
            "cannot open the serial PTT device \"/dev/ttyUSB-absent\": Access to the port '/dev/ttyUSB-absent' is denied.",
            "List the ports: ls -l /dev/serial/by-id/ /dev/ttyUSB* /dev/ttyACM*");
    }

    [Fact]
    public void A_Missing_Hidraw_Node_Lists_The_Devices()
    {
        var error = new FileNotFoundException("Could not find file '/dev/hidraw-absent'.");

        OpenFailure.Lines(PttSaid("cm108", "/dev/hidraw-absent", error)).Should().Equal(
            "cannot open the cm108 PTT device \"/dev/hidraw-absent\": Could not find file '/dev/hidraw-absent'.",
            "List the devices: ls -l /dev/hidraw*");
    }

    [Fact]
    public void A_Bad_Argument_Has_No_Device_Remedy()
    {
        var error = Record.Exception(() => new Packet.SoundModem.Channel.Cm108Ptt("/dev/hidraw0", 9))!;

        OpenFailure.Lines(PttSaid("cm108", "/dev/hidraw0", error)).Should().ContainSingle()
            .Which.Should().StartWith("cannot open the cm108 PTT device \"/dev/hidraw0\": gpio");
    }

    [Fact]
    public void A_Busy_Sound_Card_Says_To_Stop_What_Holds_It()
    {
        string[] said = Said(DeviceDiagnostics.Audio(
            "plughw:0,0", null, new InvalidOperationException("snd_pcm_open(plughw:0,0): Device or resource busy")));

        OpenFailure.Lines(said).Should().Equal(
            "cannot open the sound device \"plughw:0,0\": snd_pcm_open(plughw:0,0): Device or resource busy",
            "Stop what is using it, such as: sudo systemctl stop pdn-soundmodem");
    }

    [Fact]
    public void A_FlexRadio_That_Will_Not_Answer_Is_Named()
    {
        string[] said = Said(DeviceDiagnostics.Flex("flex:mock", null, new IOException("no answer")));

        OpenFailure.Lines(said).Should().Equal("cannot reach the FlexRadio \"flex:mock\": no answer");
    }

    [Fact]
    public void A_Sound_Device_That_Will_Not_Open_Points_At_Aplay()
    {
        string[] said = Said(DeviceDiagnostics.Audio("plughw:9,0", null, new IOException("No such device")));

        OpenFailure.Lines(said).Should().Equal(
            "cannot open the sound device \"plughw:9,0\": No such device",
            "List the cards: aplay -l (none listed: sudo usermod -aG audio $USER, then log in again)");
    }

    [Fact]
    public void Lines_Printed_Before_The_Failure_Are_Passed_Over()
    {
        string[] said =
        [
            "ptt: cm108 /dev/hidraw0 (gpio 3)",
            "alsa: mixer: hw:9 has no mixer (no such card); levels left as the card has them",
            .. Said(DeviceDiagnostics.Audio("plughw:9,0", null, new IOException("No such device"))),
        ];

        OpenFailure.Lines(said).Should().Equal(
            "cannot open the sound device \"plughw:9,0\": No such device",
            "List the cards: aplay -l (none listed: sudo usermod -aG audio $USER, then log in again)");
    }

    [Fact]
    public void A_Refusal_Worded_Otherwise_Is_The_First_Thing_Said() =>
        OpenFailure.Lines(["unknown ptt type 'x'", "more"]).Should().Equal("unknown ptt type 'x'");

    private sealed class DeniedDevice(string diagnostic) : StationDevice(DeviceKinds.Pipe, "fake")
    {
        public override Task<DeviceOpening> OpenAsync(DeviceOpenContext context)
        {
            Console.WriteLine("ptt: cm108 /dev/hidraw1 (gpio 3)");
            Console.Error.WriteLine(diagnostic);
            return Task.FromResult(DeviceOpening.Refused(1));
        }
    }

    [Fact]
    public async Task A_Run_Prints_The_Remedy()
    {
        var clock = new FakeTimeProvider();
        var lines = new List<string>();
        using var stopping = new Stopping(clock, lines.Add, _ => { });
        ToolOptions options = CommandLine.Parse(
            ["listen", "--device", "null", "--call", "M0LTE-1"]).Options!;
        string diagnostic = DeviceDiagnostics.Ptt(
            new PttConfig { Type = "cm108", Device = "/dev/hidraw-absent" }, null, new UnauthorizedAccessException(Denied));

        int exit = await Runner.RunAsync(options, clock, stopping, lines.Add, (_, _) => new DeniedDevice(diagnostic));

        exit.Should().Be(1);
        lines.Should().HaveCount(3, "the version line, then two about the device");
        lines[1].Should().EndWith($"cannot open the cm108 PTT device \"/dev/hidraw-absent\": {Denied}");
        lines[2].Should().EndWith("List the devices: ls -l /dev/hidraw*");
    }

    /// <summary>Issue #1109: the tool has no dial setting, so a device that needs one is refused before it is opened.
    /// No device factory here: these are the daemon's own kinds, and none may get as far as a socket or a card.</summary>
    [Theory]
    [InlineData("ubersdr:127.0.0.1:1", "ubersdr")]
    [InlineData("openwebrx:http://127.0.0.1:1", "openwebrx")]
    [InlineData("rtltcp:127.0.0.1:1", "rtltcp")]
    [InlineData("sdrconnect:127.0.0.1:1", "sdrconnect")]
    [InlineData("iqcard:absent", "iqcard")]
    [InlineData("iqpipe:/dev/null", "iqpipe")]
    public async Task A_Device_That_Needs_A_Dial_Is_Refused_In_One_Line(string device, string kind)
    {
        // With a PTT as well, which these devices also refuse: the device is what has to change.
        foreach (string[] ptt in new string[][] { [], ["--ptt", "serial:/dev/ttyUSB-absent"] })
        {
            var clock = new FakeTimeProvider();
            var lines = new List<string>();
            using var stopping = new Stopping(clock, lines.Add, _ => { });
            ToolOptions options = CommandLine.Parse(["listen", "--device", device, "--call", "M0LTE-1", .. ptt]).Options!;

            int exit = await Runner.RunAsync(options, clock, stopping, lines.Add);

            exit.Should().Be(2);
            lines.Should().HaveCount(2, "the version line, then the refusal");
            lines[1].Should().EndWith($"--device {kind}: is not supported; use an ALSA name or pipe:IN,OUT[,RATE]");
        }
    }
}
