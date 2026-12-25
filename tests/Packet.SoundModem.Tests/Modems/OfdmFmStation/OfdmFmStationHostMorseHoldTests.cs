using AwesomeAssertions;
using M0LTE.OfdmFm;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Channel;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

/// <summary>
/// The hold behind a due Morse must not mute the station when the key-up-ended event was missed: the Morse goes on the next unkeyed block and the requests held behind it flow afterwards.
/// </summary>
public class OfdmFmStationHostMorseHoldTests
{
    private const int Rate = 48000;
    private const int Block = 960;
    private static readonly LinkAddress Me = LinkAddress.FromAscii("G4ABC-1");
    private static readonly float[] Quiet = new float[Block];

    /// <summary>Holds the identification's transmit-start report, which raises the station's ModemSent, until the channel's own KeyupEnded has run.</summary>
    private sealed class HoldFirstStart(IStationClockInput inner, ManualResetEventSlim reached, ManualResetEventSlim keyupEnded) : IStationClockInput
    {
        private int _first = 1;

        public void Push(ReadOnlySpan<float> samples) => inner.Push(samples);

        public void Skip(int count) => inner.Skip(count);

        public void TransmitStarted(long id, long sampleIndex)
        {
            if (Interlocked.Exchange(ref _first, 0) == 1)
            {
                reached.Set();
                if (!keyupEnded.Wait(Eventually.HangGuard))
                {
                    throw new TimeoutException("the channel's key-up end never ran");
                }
            }

            inner.TransmitStarted(id, sampleIndex);
        }

        public void TransmitEnded(long id, long sampleIndex) => inner.TransmitEnded(id, sampleIndex);
    }

    /// <summary>A sound card and PTT: the first write waits for the keyed block the test feeds, so the transmitter can unkey while that block is still being processed.</summary>
    private sealed class FirstWriteAir : IAudioOutput, IPttControl
    {
        private int _writes;

        public int SampleRate => Rate;

        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim StartReached { get; } = new(false);

        public void Write(ReadOnlySpan<float> samples)
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                Writing.TrySetResult();
                if (!StartReached.Wait(Eventually.HangGuard))
                {
                    throw new TimeoutException("the keyed block never started");
                }
            }
        }

        public void Drain()
        {
        }

        public void Key()
        {
        }

        public void Unkey()
        {
        }
    }

    private static async Task StopTransmitterAsync(Task transmitter)
    {
        try
        {
            await transmitter;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task WaitNoSignalsOwedAsync(OfdmFmStationHost host)
    {
        while (host.SignalsOwed)
        {
            var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnPosted() => posted.TrySetResult();
            host.SignalPosted += OnPosted;
            try
            {
                if (!host.SignalsOwed)
                {
                    break;
                }

                await Eventually.SignalAsync(posted.Task, "the host's end signal to post");
            }
            finally
            {
                host.SignalPosted -= OnPosted;
            }
        }
    }

    [Fact]
    public async Task A_morse_due_after_a_missed_key_up_end_is_queued_on_the_next_unkeyed_block_and_requests_flow()
    {
        var clock = new VirtualAir.Clock();
        var channel = new SoundModemChannel(Rate, clock, randomSeed: 1);
        channel.Csma.Persistence = 255;
        channel.Csma.SlotTimeMilliseconds = 0;
        channel.Csma.TxDelayMilliseconds = 0;
        channel.Csma.TxTailMilliseconds = 0;
        var air = new FirstWriteAir();
        using var firstStartReached = air.StartReached;
        using var firstKeyupEnded = new ManualResetEventSlim(false);
        using var firstStop = new CancellationTokenSource();
        int keyups = 0;
        TaskCompletionSource[] keyupSignals =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
        ];
        using var host = new OfdmFmStationHost(channel, new Random(1), new OfdmFmStationHostOptions
        {
            RunJobsInline = true,
            TimeProvider = clock,
            ClockInputWrapper = inner => new HoldFirstStart(inner, firstStartReached, firstKeyupEnded),
        });

        // Subscribed after the host so its KeyupEnded handler runs first: this test releases the racing keyed block only once the host has missed that event.
        channel.KeyupEnded += () =>
        {
            int ended = Interlocked.Increment(ref keyups);
            if (ended == 1)
            {
                firstKeyupEnded.Set();
                firstStop.Cancel();
            }

            if (ended <= keyupSignals.Length)
            {
                keyupSignals[ended - 1].TrySetResult();
            }
        };
        var morseSent = new List<string>();
        var transmitted = new List<TransmittedEvent>();
        host.MorseIdentSent += text =>
        {
            lock (morseSent)
            {
                morseSent.Add(text);
            }
        };
        host.Transmitted += e =>
        {
            lock (transmitted)
            {
                transmitted.Add(e);
            }
        };
        host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        host.Send(new byte[40], LinkAddress.Everyone, Me, LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);

        // Feed the station until it asks for its identification and the host hands it to the channel.
        for (int i = 0; i < 30000 && !channel.TransmitQueued; i++)
        {
            channel.ProcessReceive(Quiet);
        }

        channel.TransmitQueued.Should().BeTrue("the identification is queued");
        using var secondStop = new CancellationTokenSource();
        using var thirdStop = new CancellationTokenSource();
        Task? transmitter = Task.Run(() => channel.RunTransmitterAsync(air, air, firstStop.Token));
        try
        {
            await Eventually.SignalAsync(air.Writing.Task, "the identification to reach the output");

            // The keyed block starts while the channel is transmitting. Its transmit-start report waits here until the transmitter has unkeyed and the channel has raised KeyupEnded,
            // so the on-air mark arrives after the unkey and QueueMorse still sees the host's PTT flag set.
            channel.ProcessReceive(Quiet);
            await Eventually.CompletesAsync(transmitter, "the first transmitter run to stop");
            await StopTransmitterAsync(transmitter);
            transmitter = null;

            // The next unkeyed block must send the due Morse even though KeyupEnded was missed.
            channel.ProcessReceive(Quiet);
            channel.TransmitQueued.Should().BeTrue("the due Morse is queued on the next unkeyed block");

            transmitter = Task.Run(() => channel.RunTransmitterAsync(air, air, secondStop.Token));
            await Eventually.SignalAsync(keyupSignals[1].Task, "the Morse to go on its own keyup");
            await secondStop.CancelAsync();
            await Eventually.CompletesAsync(transmitter, "the second transmitter run to stop");
            await StopTransmitterAsync(transmitter);
            transmitter = null;
            await WaitNoSignalsOwedAsync(host);

            // Applying the Morse's end releases the hold in front of the station's datagram request. Feed the station's own clock until the request is handed over.
            for (int i = 0; i < 30000 && !channel.TransmitQueued; i++)
            {
                channel.ProcessReceive(Quiet);
            }

            channel.TransmitQueued.Should().BeTrue("the request held behind the Morse flows afterwards");
            transmitter = Task.Run(() => channel.RunTransmitterAsync(air, air, thirdStop.Token));
            await Eventually.SignalAsync(keyupSignals[2].Task, "the held datagram to go after the Morse");
            await thirdStop.CancelAsync();
            await Eventually.CompletesAsync(transmitter, "the third transmitter run to stop");
            await StopTransmitterAsync(transmitter);
            transmitter = null;
            await WaitNoSignalsOwedAsync(host);
            channel.ProcessReceive(Quiet);

            lock (morseSent)
            {
                morseSent.Should().Equal(["G4ABC"]);
            }

            lock (transmitted)
            {
                transmitted.Should().NotBeEmpty("the request held behind the Morse flows afterwards");
            }
        }
        finally
        {
            await firstStop.CancelAsync();
            await secondStop.CancelAsync();
            await thirdStop.CancelAsync();
            if (transmitter is { } running)
            {
                await Eventually.CompletesAsync(running, "the transmitter to stop");
                await StopTransmitterAsync(running);
            }
        }
    }
}
