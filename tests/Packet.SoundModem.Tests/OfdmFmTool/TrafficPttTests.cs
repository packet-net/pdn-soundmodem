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
        private volatile bool _stop;
        private int _reads;

        public int SampleRate { get; } = sampleRate;

        public void Stop() => _stop = true;

        public int Read(Span<float> buffer)
        {
            // 20 ms blocks: ending the input on the Sent-line signal normally stops it at the first
            // keyup, and the 450-read cap is a hard ceiling of 9 s on the station clock, above the
            // worst first grant (5 s start-up, 0.8 s clear and one 0.9 s slot) and below the 10 s
            // occupancy report, so no occupancy line can print while the keyup is blocked.
            if (_stop || Interlocked.Increment(ref _reads) > 450)
            {
                return 0;
            }

            int count = Math.Min(buffer.Length, 960);
            buffer[..count].Clear();
            return count;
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

        var output = new BlockingOutput(48000);
        var input = new RunningInput(48000);
        var ptt = new OrderedPtt(Note);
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

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Output(string line)
        {
            Note("log:" + line);
            if (line.Contains("Sent 1 datagram", StringComparison.Ordinal) || line.Contains("Sent identification as", StringComparison.Ordinal))
            {
                input.Stop();
                sent.TrySetResult();
            }
        }

        var timeout = TimeSpan.FromSeconds(60);
        Task<int> run = Runner.RunAsync(options, clock, stopping, Output, (_, _) => device);
        try
        {
            await output.Writing.Task.WaitAsync(timeout);
            await sent.Task.WaitAsync(timeout);
            lock (gate)
            {
                order.Should().Contain("ptt:key");
                order.Add("test:interrupt");
            }

            stopping.Interrupt(keyboard: true);
            await ptt.Unkeyed.Task.WaitAsync(timeout);
            output.LetGo();
            _ = await run.WaitAsync(timeout);

            string[] snapshot;
            lock (gate)
            {
                snapshot = [.. order];
            }

            int trigger = Array.IndexOf(snapshot, "test:interrupt");
            int unkey = Array.IndexOf(snapshot, "ptt:unkey");
            int firstLogAfterTrigger = Array.FindIndex(snapshot, trigger + 1, l => l.StartsWith("log:", StringComparison.Ordinal));
            int summary = Array.FindIndex(snapshot, l => l.Contains("log:", StringComparison.Ordinal)
                && l.Contains("Traffic sent to M0XYZ-1: ", StringComparison.Ordinal));
            trigger.Should().BeGreaterThanOrEqualTo(0);
            unkey.Should().BeGreaterThan(trigger, "Ctrl-C released the PTT");
            firstLogAfterTrigger.Should().BeGreaterThan(unkey, "the PTT release precedes every output line after Ctrl-C: {0}", string.Join(" | ", snapshot));
            summary.Should().BeGreaterThan(unkey, "the traffic summary is printed after the release");
        }
        finally
        {
            output.LetGo();
        }
    }
}
