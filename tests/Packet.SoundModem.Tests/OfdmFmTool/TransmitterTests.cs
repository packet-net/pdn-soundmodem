using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// Issue #999: a write to the sound card or pipe that blocks while the radio is keyed must not be able to hold the PTT. The key-up limit and the stop wait run on a fake clock; the channel keys at once
/// (persistence 255), so nothing here waits on real time.
/// </summary>
public class TransmitterTests
{
    private const int SampleRate = 12000;

    /// <summary>A PTT that records what reached it, and whether the device's write was still stuck when it was unkeyed.</summary>
    private sealed class RecordingPtt(StuckOutput output) : IPttControl
    {
        private readonly Lock _gate = new();
        private readonly List<string> _events = [];

        public string[] Events
        {
            get
            {
                lock (_gate)
                {
                    return [.. _events];
                }
            }
        }

        public void Key() => Add("key");

        public void Unkey() => Add(output.Stuck ? "unkey while the write was stuck" : "unkey");

        private void Add(string what)
        {
            lock (_gate)
            {
                _events.Add(what);
            }
        }
    }

    /// <summary>A device whose writes block until the test lets them go, as a pipe with nobody reading does.</summary>
    private sealed class StuckOutput : IAudioOutput
    {
        private readonly ManualResetEventSlim _letGo = new();
        private volatile bool _stuck;

        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Blocks { get; init; } = true;

        public bool Stuck => _stuck;

        public int SampleRate => TransmitterTests.SampleRate;

        public void Write(ReadOnlySpan<float> samples)
        {
            if (!Blocks)
            {
                return;
            }

            _stuck = true;
            Writing.TrySetResult();
            _letGo.Wait();
            _stuck = false;
        }

        public void Drain()
        {
        }

        public void LetGo() => _letGo.Set();
    }

    private sealed class Finally(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private static SoundModemChannel Station()
    {
        var channel = new SoundModemChannel(SampleRate, randomSeed: 42);
        channel.AddModem(0, sink => new Afsk300MultiModem(SampleRate, sink, Afsk300Framing.Il2pCrc, 850, 5));
        channel.Csma.Persistence = 255;
        return channel;
    }

    private static byte[] Frame()
    {
        byte[] frame = new byte[24];
        byte[] header = [0x96, 0x82, 0x64, 0x88, 0x8A, 0xAE, 0xE4, 0x96, 0x96, 0x68, 0x90, 0x8A, 0x94, 0x6F, 0x03, 0xF0];
        header.CopyTo(frame, 0);
        frame.AsSpan(16).Fill(0x41);
        return frame;
    }

    [Fact]
    public async Task A_write_that_never_returns_while_keyed_has_the_ptt_released_at_the_key_up_limit()
    {
        var clock = new FakeTimeProvider();
        var output = new StuckOutput();
        var ptt = new RecordingPtt(output);
        var said = new List<string>();
        await using var transmitter = new Transmitter(ptt, clock, line => { lock (said) { said.Add(line); } });
        try
        {
            SoundModemChannel channel = Station();
            _ = channel.EnqueueTransmit(0, Frame());
            transmitter.Start(channel, output);
            await Eventually.SignalAsync(output.Writing.Task, "the transmitter to key and start writing");

            clock.Advance(Transmitter.KeyUpLimit - TimeSpan.FromMilliseconds(1));
            ptt.Events.Should().Equal(["key"], "the limit has not been reached");

            clock.Advance(TimeSpan.FromMilliseconds(1));
            ptt.Events.Should().Equal(["key", "unkey while the write was stuck"], "the PTT is released at the limit, with the write still stuck");
            transmitter.Released.Should().BeTrue();
            lock (said)
            {
                said.Should().ContainSingle().Which.Should().Be("transmit: keyed for 30 s and the audio output is not taking samples; PTT released");
            }
        }
        finally
        {
            // Let the stuck write go, so that the transmitter's own stop is not left waiting on a clock nobody moves.
            output.LetGo();
        }
    }

    [Fact]
    public async Task Stopping_releases_the_ptt_first_and_does_not_wait_for_a_write_that_never_returns()
    {
        var clock = new FakeTimeProvider();
        var output = new StuckOutput();
        var ptt = new RecordingPtt(output);
        var transmitter = new Transmitter(ptt, clock, _ => { });
        using var letGo = new Finally(output.LetGo);
        SoundModemChannel channel = Station();
        _ = channel.EnqueueTransmit(0, Frame());
        transmitter.Start(channel, output);
        await Eventually.SignalAsync(output.Writing.Task, "the transmitter to key and start writing");

        Task stopping = transmitter.DisposeAsync().AsTask();

        ptt.Events.Should().Equal(["key", "unkey while the write was stuck"], "the PTT is released before anything is waited for");
        stopping.IsCompleted.Should().BeFalse("the loop is still in its write, and is given its wait");
        clock.Advance(Transmitter.StopWait);
        await Eventually.CompletesAsync(stopping, "the stop to give up on the stuck loop once its wait has passed");
        stopping.IsCompletedSuccessfully.Should().BeTrue();

        // The write comes back after all: the loop finishes its keyup, and nothing keys the radio again.
        output.LetGo();
        await Eventually.CompletesAsync(transmitter.Loop, "the loop to end once its write returned");
        ptt.Events.Count(e => e == "key").Should().Be(1, "nothing keys the radio after the release");
    }

    [Fact]
    public async Task A_key_up_that_ends_normally_leaves_the_limit_disarmed()
    {
        var clock = new FakeTimeProvider();
        var output = new StuckOutput { Blocks = false };
        var ptt = new RecordingPtt(output);
        await using var transmitter = new Transmitter(ptt, clock, _ => { });
        SoundModemChannel channel = Station();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.TransmittingChanged += transmitting =>
        {
            if (!transmitting)
            {
                ended.TrySetResult();
            }
        };

        _ = channel.EnqueueTransmit(0, Frame());
        transmitter.Start(channel, output);
        await Eventually.SignalAsync(ended.Task, "the transmission to end");
        clock.Advance(Transmitter.KeyUpLimit * 2);

        transmitter.Released.Should().BeFalse("the key-up ended well inside the limit");
        ptt.Events.Should().Equal(["key", "unkey"]);
    }
}
