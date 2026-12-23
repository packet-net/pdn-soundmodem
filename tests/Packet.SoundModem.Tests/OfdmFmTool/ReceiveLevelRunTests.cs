using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>pdn-ofdm sets the receive level before it says it is listening. A fake card, fake audio and a fake clock.</summary>
public class ReceiveLevelRunTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private sealed class Input(Func<float[]?> next) : IAudioInput
    {
        public int SampleRate => 48000;

        public int Read(Span<float> buffer)
        {
            float[]? block = next();
            if (block is null)
            {
                return 0;
            }

            block.CopyTo(buffer);
            return block.Length;
        }
    }

    private sealed class Output : IAudioOutput
    {
        public int SampleRate => 48000;

        public void Write(ReadOnlySpan<float> samples)
        {
        }

        public void Drain()
        {
        }
    }

    private sealed class Device(IAudioInput input) : StationDevice(DeviceKinds.Pipe, "fake")
    {
        public override Task<DeviceOpening> OpenAsync(DeviceOpenContext context) =>
            Task.FromResult(new DeviceOpening { Ptt = new NullPtt(), Playback = new Output(), Input = input });
    }

    private static ToolOptions Listen => new() { Verb = Verb.Listen, Device = "fake", Call = "G4ABC-1" };

    [Fact]
    public async Task The_level_is_set_and_said_before_the_station_is_ready()
    {
        var clock = new FakeTimeProvider();
        var card = FakeMixer.Cm108();
        var air = new HissSource(card) { AtZeroDb = -45 };
        var lines = new List<string>();
        var gate = new Lock();
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new Stopping(clock, _ => { }, _ => { });
        int blocks = 0;
        var input = new Input(() => Interlocked.Increment(ref blocks) <= 100 ? air.Noise(0.1) : null);
        Task<int> run = Runner.RunAsync(Listen, clock, stopping, line =>
        {
            lock (gate)
            {
                lines.Add(line);
            }

            if (line.Contains("Listening as", StringComparison.Ordinal))
            {
                listening.TrySetResult();
            }
        }, (_, _) => new Device(input), testMixer: card);

        await listening.Task.WaitAsync(Timeout);
        stopping.Interrupt(keyboard: true);
        await run.WaitAsync(Timeout);

        lock (gate)
        {
            int set = lines.FindIndex(l => l.EndsWith("Receive level set: capture 21 dB (hiss at -24 dBFS)", StringComparison.Ordinal));
            set.Should().BeGreaterThanOrEqualTo(0, string.Join(" | ", lines));
            set.Should().BeLessThan(lines.FindIndex(l => l.Contains("Listening as", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task Ctrl_c_while_the_level_is_being_set_ends_the_command_without_listening()
    {
        var clock = new FakeTimeProvider();
        var lines = new List<string>();
        var gate = new Lock();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new Stopping(clock, _ => { }, _ => { });
        var input = new Input(() =>
        {
            reading.TrySetResult();
            Thread.Yield();
            return null;
        });
        Task<int> run = Runner.RunAsync(Listen, clock, stopping, line =>
        {
            lock (gate)
            {
                lines.Add(line);
            }
        }, (_, _) => new Device(input), testMixer: FakeMixer.Cm108());

        await reading.Task.WaitAsync(Timeout);
        run.IsCompleted.Should().BeFalse();
        stopping.Interrupt(keyboard: true);

        (await run.WaitAsync(Timeout)).Should().Be(0);
        lock (gate)
        {
            lines.Should().NotContain(l => l.Contains("Listening as", StringComparison.Ordinal));
        }
    }
}
