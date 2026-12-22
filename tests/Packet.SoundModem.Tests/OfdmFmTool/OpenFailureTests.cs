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

    [Theory]
    [InlineData("cm108", true, "Run: sudo usermod -aG audio $USER, then log in again; if already in audio, replug the interface")]
    [InlineData("cm108", false, "List the devices: ls -l /dev/hidraw*")]
    [InlineData("serial", true, "Run: sudo usermod -aG dialout $USER, then log in again")]
    [InlineData("serial", false, "List the ports: ls -l /dev/serial/by-id/ /dev/ttyUSB* /dev/ttyACM*")]
    public void A_Ptt_That_Will_Not_Open_Says_What_To_Do(string type, bool denied, string remedy)
    {
        Exception error = denied ? new UnauthorizedAccessException(Denied) : new IOException("No such file.");

        OpenFailure.Lines(PttSaid(type, "/dev/x", error)).Should().Equal(
            $"cannot open the {type} PTT device \"/dev/x\": {error.Message}", remedy);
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
    public void A_Refusal_Worded_Otherwise_Is_The_Last_Thing_Said() =>
        OpenFailure.Lines(["audio: pipe in=a out=b", "audio: the pipe has gone"])
            .Should().Equal("audio: the pipe has gone");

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
            new PttConfig { Type = "cm108", Device = "/dev/hidraw0" }, null, new UnauthorizedAccessException(Denied));

        int exit = await Runner.RunAsync(options, clock, stopping, lines.Add, (_, _) => new DeniedDevice(diagnostic));

        exit.Should().Be(1);
        lines.Should().Contain(line => line.Contains("sudo usermod -aG audio $USER", StringComparison.Ordinal));
    }
}
