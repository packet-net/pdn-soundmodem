using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

public class TrafficPttTests
{
    private sealed class OrderedPtt(Action<string> note) : IPttControl
    {
        public TaskCompletionSource Unkeyed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Key() => note("ptt:key");

        public void Unkey()
        {
            note("ptt:unkey");
            Unkeyed.TrySetResult();
        }
    }

    private sealed class BlockingOutput(int sampleRate) : IAudioOutput
    {
        private readonly ManualResetEventSlim _letGo = new(false);
        private int _blocked;

        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SampleRate { get; } = sampleRate;

        public void Write(ReadOnlySpan<float> samples)
        {
            if (Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                Writing.TrySetResult();
                _letGo.Wait();
            }
        }

        public void Drain()
        {
        }

        public void LetGo() => _letGo.Set();
    }

    private sealed class RunningInput(int sampleRate) : IAudioInput
    {
        private int _reads;

        public int SampleRate { get; } = sampleRate;

        public int Read(Span<float> buffer)
        {
            if (Interlocked.Increment(ref _reads) > 500)
            {
                return 0;
            }

            buffer.Clear();
            return buffer.Length;
        }
    }

    private sealed class FakeDevice(IPttControl ptt, IAudioOutput output, IAudioInput input) : StationDevice(DeviceKinds.Pipe, "fake")
    {
        public override Task<DeviceOpening> OpenAsync(DeviceOpenContext context) =>
            Task.FromResult(new DeviceOpening { Ptt = ptt, Playback = output, Input = input });
    }

    [Fact]
    public async Task Ctrl_c_during_traffic_releases_the_ptt_before_anything_else()
    {
        var clock = new FakeTimeProvider();
        var order = new List<string>();
        var gate = new Lock();
        void Note(string line)
        {
            lock (gate)
            {
                order.Add(line);
            }
        }

        var ptt = new OrderedPtt(Note);
        var output = new BlockingOutput(48000);
        var input = new RunningInput(48000);
        var device = new FakeDevice(ptt, output, input);
        using var stopping = new Stopping(clock, line => Note("log:" + line), _ => { });
        var options = new ToolOptions
        {
            Verb = Verb.Traffic,
            Device = "fake",
            Ptt = "serial:/dev/fake",
            Call = "G4ABC-1",
            To = "M0XYZ-1",
            SizeGiven = true,
            Size = 64,
            DurationSeconds = 300,
        };

        Task<int> run = Runner.RunAsync(options, clock, stopping, line => Note("log:" + line), (_, _) => device);
        try
        {
            await Eventually.SignalAsync(output.Writing.Task, "the traffic command to key the PTT");
            lock (gate)
            {
                order.Should().Contain("ptt:key");
            }

            stopping.Interrupt(keyboard: true);
            await Eventually.SignalAsync(ptt.Unkeyed.Task, "Ctrl-C to release the PTT");
            output.LetGo();
            _ = await Eventually.SignalAsync(run, "the traffic run to end");

            string[] snapshot;
            lock (gate)
            {
                snapshot = [.. order];
            }

            int unkey = Array.IndexOf(snapshot, "ptt:unkey");
            int summary = Array.FindIndex(snapshot, l => l.Contains("log:", StringComparison.Ordinal)
                && l.Contains("Traffic sent to M0XYZ-1: ", StringComparison.Ordinal));
            unkey.Should().BeGreaterThanOrEqualTo(0, "the PTT was keyed and released");
            summary.Should().BeGreaterThanOrEqualTo(0, "the traffic summary was printed");
            unkey.Should().BeLessThan(summary, "the PTT is released before the summary and the rest of the shutdown");
        }
        finally
        {
            output.LetGo();
        }
    }
}
