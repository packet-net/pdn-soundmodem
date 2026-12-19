using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.Ax25;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using Packet.Ax25.ModemHost;
using Packet.Ax25.OfdmFm;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// The <see cref="ILinkAdvisor"/> facet of <see cref="ModemAx25Transport"/> over the two-station rig on the sample clock and a fake stack clock. The tests are the consumer: they enumerate the receive stream themselves
/// (no listener), so they can hold the stack's pump and see exactly what the facet says and when. Nothing waits on real time.
/// </summary>
public class OfdmFmAx25TransportAdvisorTests
{
    private const string Caller = "G4ABC-1";
    private const string Answerer = "M0XYZ-1";

    private static byte[] DataFrame(int ns, int info = 120) =>
        Ax25Frame.I(Callsign.Parse(Answerer), Callsign.Parse(Caller), nr: 0, ns: (byte)ns, new byte[info], extended: true).ToBytes();

    /// <summary>What the host did, from its own events, for the test to hold the transport against.</summary>
    private sealed class HostLedger
    {
        private readonly Lock _gate = new();
        private long _frames;

        public HostLedger(OfdmFmStationHost host)
        {
            host.Received += e =>
            {
                lock (_gate)
                {
                    if (e.Protocol == LinkProtocol.Ax25Frame)
                    {
                        _frames++;
                    }
                }
            };
            host.BurstFinished += e =>
            {
                lock (_gate)
                {
                    ClosedAt.Add(_frames);
                }
            };
            host.Receiving += e =>
            {
                lock (_gate)
                {
                    Opened++;
                }
            };
        }

        /// <summary>For each burst the host closed, in order, the AX.25 frames it had handed up by then.</summary>
        public List<long> ClosedAt { get; } = [];

        public int Opened { get; private set; }

        public long ClosedCount()
        {
            lock (_gate)
            {
                return ClosedAt.Count;
            }
        }

        public long CumulativeAt(int closeIndex)
        {
            lock (_gate)
            {
                return ClosedAt[closeIndex];
            }
        }
    }

    /// <summary>The transport's facet and receive stream, written down in the order they come.</summary>
    private sealed class Consumer
    {
        private readonly Lock _gate = new();
        private readonly Func<Task>? _beforeReturn;

        public Consumer(ModemAx25Transport transport, HostLedger ledger, Func<Task>? beforeReturn = null, Action<int, LinkBurstFinished>? onFinished = null)
        {
            Transport = transport;
            _beforeReturn = beforeReturn;
            transport.BusyChanged += () =>
            {
                lock (_gate)
                {
                    Log.Add(transport.Busy ? "busy" : "idle");
                }
            };
            transport.BurstFinished += finished =>
            {
                int index;
                int returned;
                lock (_gate)
                {
                    index = Finished++;
                    returned = Returned;
                    Log.Add("finished");
                }

                // Rule 3: raised after the consumer has come back from every frame the burst carried.
                if (returned < ledger.CumulativeAt(index))
                {
                    lock (_gate)
                    {
                        Violations.Add($"close {index} raised with {returned} frames returned of {ledger.CumulativeAt(index)}");
                    }
                }

                onFinished?.Invoke(index, finished);
            };
            Task = System.Threading.Tasks.Task.Run(RunAsync);
        }

        public ModemAx25Transport Transport { get; }

        public Task Task { get; }

        /// <summary>Completes when the stack has been handed its first frame.</summary>
        public TaskCompletionSource FirstFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Stop { get; } = new();

        public List<string> Log { get; } = [];

        public List<string> Violations { get; } = [];

        public int Finished { get; private set; }

        public int Returned { get; private set; }

        public string[] Snapshot()
        {
            lock (_gate)
            {
                return [.. Log];
            }
        }

        private async Task RunAsync()
        {
            try
            {
                await foreach (Ax25InboundFrame frame in Transport.ReceiveAsync(Stop.Token))
                {
                    lock (_gate)
                    {
                        Log.Add("frame");
                    }

                    FirstFrame.TrySetResult();

                    if (_beforeReturn is not null)
                    {
                        await _beforeReturn();
                    }

                    lock (_gate)
                    {
                        Returned++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static async Task AtRestAsync(ModemAx25Transport transport)
    {
        while (true)
        {
            Task changed = transport.Changed();
            if (transport.AtRest)
            {
                return;
            }

            await Eventually.SignalAsync(changed, "the transport to be at rest");
        }
    }

    private static async Task SendAsync(ModemAx25Transport from, params byte[][] frames)
    {
        foreach (byte[] frame in frames)
        {
            await from.SendAsync(frame);
        }
    }

    [Fact]
    public async Task Every_burst_the_host_opens_and_closes_appears_once_through_the_facet_with_its_frames_first_and_busy_falling_before_the_close()
    {
        await using var bench = new Ax25Bench(stationSeed: 1);
        var ledger = new HostLedger(bench.Answerer.Rig.Host);
        var callerLedger = new HostLedger(bench.Caller.Rig.Host);
        bench.Caller.Rig.StartTransmitter();
        bench.Answerer.Rig.StartTransmitter();
        var rx = new Consumer(bench.Answerer.Link.Transport, ledger);
        var tx = new Consumer(bench.Caller.Link.Transport, callerLedger);
        ModemAx25Transport sender = bench.Caller.Link.Transport;

        await SendAsync(sender, DataFrame(0), DataFrame(1), DataFrame(2));
        await bench.PumpAsync(() => bench.Answerer.Rig.Received.Count(r => r.Datagram.Length > 0) >= 3 && rx.Finished == ledger.ClosedCount(), "the three frames and every close");
        await AtRestAsync(rx.Transport);

        string[] log = rx.Snapshot();
        rx.Violations.Should().BeEmpty();
        ledger.Opened.Should().BeGreaterThan(0);
        rx.Finished.Should().Be(ledger.Opened, "one facet close for every header the host read");
        rx.Finished.Should().Be((int)ledger.ClosedCount());
        log.Count(l => l == "frame").Should().Be(3);
        rx.Transport.Busy.Should().BeFalse();

        // Busy changes strictly alternate, starts on, ends off, and each close is preceded by the fall that releases it.
        string[] busy = [.. log.Where(l => l is "busy" or "idle")];
        busy.First().Should().Be("busy");
        busy.Last().Should().Be("idle");
        for (int i = 1; i < busy.Length; i++)
        {
            busy[i].Should().NotBe(busy[i - 1]);
        }

        // Every close comes after the frames it carried: the log never shows a close before the frame count of its burst.
        int frames = 0;
        int closes = 0;
        foreach (string entry in log)
        {
            if (entry == "frame")
            {
                frames++;
            }
            else if (entry == "finished")
            {
                frames.Should().BeGreaterThanOrEqualTo((int)ledger.CumulativeAt(closes), $"close {closes} follows its frames");
                closes++;
            }
        }

        rx.Stop.Cancel();
        tx.Stop.Cancel();
        await rx.Task;
        await tx.Task;
    }

    [Fact]
    public async Task With_the_stacks_pump_held_the_close_and_busy_wait_for_it_and_release_in_order_when_it_comes_back()
    {
        await using var bench = new Ax25Bench(stationSeed: 2);
        var ledger = new HostLedger(bench.Answerer.Rig.Host);
        bench.Caller.Rig.StartTransmitter();
        bench.Answerer.Rig.StartTransmitter();
        var gate = new SemaphoreSlim(0);
        var rx = new Consumer(bench.Answerer.Link.Transport, ledger, () => gate.WaitAsync());
        ModemAx25Transport sender = bench.Caller.Link.Transport;

        await SendAsync(sender, DataFrame(0), DataFrame(1), DataFrame(2));
        await StationRig.PumpAsync(() => bench.Answerer.Rig.Received.Length >= 3 && bench.Answerer.Rig.BurstFinished.Length == bench.Answerer.Rig.Receiving.Length && !bench.Answerer.Rig.Busy, "the three frames heard and every burst closed by the host", bench.Caller.Rig, bench.Answerer.Rig);

        // The host has closed every burst and the channel is quiet, but the stack has not come back from the first frame: nothing is finished, and busy is still on.
        bench.Answerer.Rig.Busy.Should().BeFalse("the channel itself is quiet");
        await Eventually.SignalAsync(rx.FirstFrame.Task, "the stack to be handed its first frame");
        rx.Transport.Busy.Should().BeTrue("a burst's frames are still with the stack");

        // Only a burst that carried no frame (the cold identification) can have been closed: the stack is still inside the first frame.
        int frameless = ledger.ClosedAt.Count(c => c == 0);
        rx.Snapshot().Count(l => l == "finished").Should().Be(frameless, "the stack has not been through the frames yet, so no close of a burst that carried one has been raised");

        // Let the stack through its frames one at a time: no close until the stack has come back for the next frame after the last of its burst.
        for (int i = 0; i < 3; i++)
        {
            gate.Release();
        }

        await AtRestAsync(rx.Transport);
        rx.Violations.Should().BeEmpty();
        rx.Finished.Should().Be((int)ledger.ClosedCount());
        rx.Transport.Busy.Should().BeFalse();
        string[] log = rx.Snapshot();
        log.Last(l => l is "busy" or "idle").Should().Be("idle");
        log.Last().Should().Be("finished", "the close of the last burst is the last thing the stack is told");
        log.Count(l => l == "frame").Should().Be(3);
        int lastIdle = Array.LastIndexOf(log, "idle");
        int lastFinished = Array.LastIndexOf(log, "finished");
        lastIdle.Should().BeLessThan(lastFinished, "busy falls before the close is raised, so the stack's timers are running again when the close is acted on");
        rx.Stop.Cancel();
        gate.Release();
        await rx.Task;
    }

    [Fact]
    public async Task A_handler_of_the_close_may_send_and_what_it_sends_reaches_the_other_station()
    {
        await using var bench = new Ax25Bench(stationSeed: 3);
        var ledger = new HostLedger(bench.Answerer.Rig.Host);
        var callerLedger = new HostLedger(bench.Caller.Rig.Host);
        bench.Caller.Rig.StartTransmitter();
        bench.Answerer.Rig.StartTransmitter();
        int sentBack = 0;
        ModemAx25Transport receiver = bench.Answerer.Link.Transport;
        var rx = new Consumer(receiver, ledger, onFinished: (index, finished) =>
        {
            if (ledger.CumulativeAt(index) >= 1 && Interlocked.Increment(ref sentBack) == 1)
            {
                // From the thread that enumerates the receive stream, between frames: a send is allowed.
                _ = receiver.SendAsync(Ax25Frame.Ui(Callsign.Parse(Caller), Callsign.Parse(Answerer), new byte[] { 0x41 }).ToBytes());
            }
        });
        var tx = new Consumer(bench.Caller.Link.Transport, callerLedger);

        await SendAsync(bench.Caller.Link.Transport, DataFrame(0));
        await bench.PumpAsync(() => bench.Caller.Rig.Received.Length >= 1 && rx.Finished >= 1, "the reply sent from the close");

        bench.Caller.Rig.Received.Should().NotBeEmpty("the frame sent from inside the close reached the other station");
        rx.Stop.Cancel();
        tx.Stop.Cancel();
        await rx.Task;
        await tx.Task;
    }

    /// <summary>One data frame from the caller to the answerer; the answerer's sample count when its channel last went quiet, when the host closed the last burst, and when its transport's busy last fell.</summary>
    private static async Task<(long ChannelOff, long HostClose, long BusyOff)> OneBurstAsync(int decodeSamples)
    {
        await using var bench = new Ax25Bench(stationSeed: 4, decodeDelaySamples: decodeSamples);
        OfdmFmStationHost host = bench.Answerer.Rig.Host;
        var ledger = new HostLedger(host);
        var callerLedger = new HostLedger(bench.Caller.Rig.Host);
        bench.Caller.Rig.StartTransmitter();
        bench.Answerer.Rig.StartTransmitter();
        long channelOff = -1;
        long hostClose = -1;
        long busyOff = -1;
        host.ChannelBusy += e =>
        {
            if (!e.Busy)
            {
                channelOff = host.SampleCount;
            }
        };
        host.BurstFinished += _ => hostClose = host.SampleCount;
        var rx = new Consumer(bench.Answerer.Link.Transport, ledger);
        rx.Transport.BusyChanged += () =>
        {
            if (!rx.Transport.Busy)
            {
                busyOff = host.SampleCount;
            }
        };
        var tx = new Consumer(bench.Caller.Link.Transport, callerLedger);

        await SendAsync(bench.Caller.Link.Transport, DataFrame(0));
        await bench.PumpAsync(() => bench.Answerer.Rig.Received.Length >= 1 && rx.Finished == ledger.Opened && ledger.ClosedCount() == ledger.Opened, "the burst to be decoded and closed");
        await AtRestAsync(rx.Transport);
        rx.Stop.Cancel();
        tx.Stop.Cancel();
        await rx.Task;
        await tx.Task;
        return (channelOff, hostClose, busyOff);
    }

    [Fact]
    public async Task Busy_falls_when_the_stack_has_the_burst_so_it_outlasts_the_channel_by_exactly_the_modelled_decode()
    {
        const int DecodeSamples = 48000;
        (long channelOff0, long close0, long busyOff0) = await OneBurstAsync(0);
        (long channelOff, long close, long busyOff) = await OneBurstAsync(DecodeSamples);
        Console.WriteLine($"ADVISOR no delay: channel off {channelOff0}, host close {close0}, busy off {busyOff0}; with {DecodeSamples}: channel off {channelOff}, host close {close}, busy off {busyOff}");

        busyOff0.Should().BeInRange(close0, close0 + 960, "with no delay busy falls as the host closes the burst and the stack is through it, read at the end of the audio block that closed it");
        busyOff.Should().Be(close, "busy falls at the host's close, not before and not after: the stack is not slowed by the facet");
        channelOff.Should().Be(channelOff0, "the delay does not touch the channel");
        (busyOff - channelOff).Should().Be((busyOff0 - channelOff0) + DecodeSamples, "busy outlasts the channel by exactly the decode that was modelled");
    }

    [Fact]
    public async Task A_close_the_stack_never_comes_back_for_releases_busy_at_the_bound_with_one_warning_and_a_late_close_is_swallowed()
    {
        await using var bench = new Ax25Bench(stationSeed: 5);
        bench.Caller.Rig.StartTransmitter();
        bench.Answerer.Rig.StartTransmitter();
        ModemAx25Transport receiver = bench.Answerer.Link.Transport;
        OfdmFmStationHost host = bench.Answerer.Rig.Host;
        var warnings = new List<string>();
        receiver.Warning += warnings.Add;
        int busyChanges = 0;
        receiver.BusyChanged += () => Interlocked.Increment(ref busyChanges);
        int closes = 0;
        receiver.BurstFinished += _ => Interlocked.Increment(ref closes);

        // The deadline the transport works out for a header: the burst's stated end, less where the station's clock is, never below zero, plus the decode limit, from the stack clock when the header is read.
        // The stack clock does not move while the rigs are pumped, so every header is read at the same instant and the latest deadline is the one with the most still to run.
        double behind = 0;
        DateTimeOffset openedAt = bench.Answerer.Clock.GetUtcNow();
        host.Receiving += e => behind = Math.Max(behind, Math.Max(0, e.ExpectedEndSeconds - (host.SampleCount / 48000.0)));

        // Nobody enumerates the receive stream: the burst's frames are never taken, so its close is never raised.
        await SendAsync(bench.Caller.Link.Transport, DataFrame(0));
        await StationRig.PumpAsync(() => bench.Answerer.Rig.Received.Length >= 1 && bench.Answerer.Rig.BurstFinished.Length == bench.Answerer.Rig.Receiving.Length && !bench.Answerer.Rig.Busy, "the frame heard and every burst closed by the host", bench.Caller.Rig, bench.Answerer.Rig);

        receiver.Busy.Should().BeTrue("the burst's frames are waiting for a stack that has not come");
        closes.Should().Be(0);
        DateTimeOffset deadline = openedAt + TimeSpan.FromSeconds(behind) + ModemAx25Transport.DecodeLimit;
        Console.WriteLine($"ADVISOR bound: behind {behind:0.000} s, deadline {deadline:HH:mm:ss.fff}, now {bench.Answerer.Clock.GetUtcNow():HH:mm:ss.fff}");

        bench.Answerer.Clock.Advance(deadline - bench.Answerer.Clock.GetUtcNow() - TimeSpan.FromMilliseconds(1));
        receiver.Busy.Should().BeTrue("one millisecond before the bound");
        warnings.Should().BeEmpty();

        bench.Answerer.Clock.Advance(TimeSpan.FromMilliseconds(1));
        receiver.Busy.Should().BeFalse("at the bound the transport lets the stack's timers go");
        warnings.Should().HaveCount(1);
        busyChanges.Should().Be(2, "once on, once off");

        // Nothing more is said later.
        bench.Answerer.Clock.Advance(TimeSpan.FromSeconds(60));
        warnings.Should().HaveCount(1);
        busyChanges.Should().Be(2);
    }

    [Fact]
    public async Task Advice_follows_the_stations_link_state_and_a_completion_carries_the_reply_wait_of_its_burst()
    {
        await using var bench = new Ax25Bench(stationSeed: 6);
        var ledger = new HostLedger(bench.Answerer.Rig.Host);
        var callerLedger = new HostLedger(bench.Caller.Rig.Host);
        bench.Caller.Rig.StartTransmitter();
        bench.Answerer.Rig.StartTransmitter();
        ModemAx25Transport sender = bench.Caller.Link.Transport;
        var advice = new List<LinkAdvice>();
        sender.AdviceChanged += a =>
        {
            lock (advice)
            {
                advice.Add(a);
            }
        };
        var rx = new Consumer(bench.Answerer.Link.Transport, ledger);
        var tx = new Consumer(sender, callerLedger);

        Task<TxCompletion> completion = sender.SendAwaitingCompletionAsync(DataFrame(0));
        await bench.PumpAsync(() => completion.IsCompleted, "the frame to leave");
        TxCompletion done = await completion;

        TransmittedEvent[] sent = bench.Caller.Rig.Transmitted;
        sent.Should().NotBeEmpty();
        done.ReplyWaitUpper.Should().NotBeNull();
        done.ReplyWaitUpper!.Value.TotalSeconds.Should().BeApproximately(sent.Last(t => !t.Address.IsEveryone).ReplyWaitUpperSeconds, 1e-6, "the completion carries the upper reply wait of the burst that took the frame");

        // The advice is the station's own record for the peer, raised only when it changed.
        LinkStateEvent known = bench.Caller.Rig.Host.Snapshot().Single(s => !s.Address.IsEveryone && System.Text.Encoding.ASCII.GetString(s.Address.Bytes) == Answerer);
        LinkAdvice? current = sender.AdviceFor(Answerer);
        current.Should().NotBeNull();
        current!.Value.Peer.Should().Be(Answerer);
        current.Value.Located.Should().Be(known.Located);
        current.Value.BurstRoomBytes.Should().Be(known.BurstRoom);
        current.Value.DatagramRoomBytes.Should().Be(known.DatagramRoom);
        current.Value.RateOutBitsPerSecond.Should().Be(known.RateBitsPerSecond);
        current.Value.RateBackBitsPerSecond.Should().Be(known.RecommendedRateBitsPerSecond);
        current.Value.ReplyWaitUpperSeconds.Should().Be(known.ReplyWaitUpperSeconds);
        lock (advice)
        {
            advice.Should().NotBeEmpty();
            for (int i = 1; i < advice.Count; i++)
            {
                if (advice[i].Peer == advice[i - 1].Peer)
                {
                    advice[i].Should().NotBe(advice[i - 1], "advice is raised on change");
                }
            }
        }

        sender.AdviceFor("NOBODY-9").Should().BeNull();
        rx.Stop.Cancel();
        tx.Stop.Cancel();
        await rx.Task;
        await tx.Task;
    }

    [Fact]
    public async Task With_the_real_stack_an_acknowledgement_never_goes_before_the_frames_of_the_burst_it_acknowledges()
    {
        await using var bench = new Ax25Bench(stationSeed: 7);
        await bench.StartAsync();
        OfdmFmStationHost host = bench.Caller.Rig.Host;

        // The caller receives; its host's record of what it has decoded, and the stack's record of the acknowledgements it sends, are read against each other.
        long decoded = 0;
        long decodedAtLastClose = 0;
        int checkedAcks = 0;
        int acksWithFrames = 0;
        var wrong = new List<string>();
        host.Received += e =>
        {
            if (e.Protocol == LinkProtocol.Ax25Frame && Ax25Frame.TryParse(e.Datagram.ToArray(), Ax25ParseOptions.Lenient, extended: true, out Ax25Frame? frame) && frame is not null && frame.FrameType == Ax25FrameType.I)
            {
                Interlocked.Increment(ref decoded);
            }
        };
        host.BurstFinished += _ => Interlocked.Exchange(ref decodedAtLastClose, Interlocked.Read(ref decoded));
        bench.Caller.Link.FrameObserved += (sent, frame) =>
        {
            if (sent && frame.FrameType == Ax25FrameType.Rr)
            {
                long owed = Interlocked.Read(ref decodedAtLastClose);
                int nr = frame.Nr;
                lock (wrong)
                {
                    checkedAcks++;
                    if (owed > 0)
                    {
                        acksWithFrames++;
                    }

                    if (nr < owed)
                    {
                        wrong.Add($"RR N(R)={nr} sent after a burst that had delivered {owed} I frames");
                    }
                }
            }
        };

        TransferResult run = await bench.TransferAsync(20000);

        run.Completed.Should().BeTrue();
        wrong.Should().BeEmpty("each acknowledgement carries every frame of the burst that triggered it");
        acksWithFrames.Should().BeGreaterThan(0, "the transfer sent acknowledgements for received data");
        Console.WriteLine($"ADVISOR acknowledgements checked {checkedAcks}, after data {acksWithFrames}");
    }

    [Fact]
    public async Task A_bound_timer_that_fires_early_by_the_transports_clock_does_not_leave_busy_on()
    {
        await using var bench = new Ax25Bench(stationSeed: 5, answererClockLags: true);
        bench.Caller.Rig.StartTransmitter();
        bench.Answerer.Rig.StartTransmitter();
        ModemAx25Transport receiver = bench.Answerer.Link.Transport;
        OfdmFmStationHost host = bench.Answerer.Rig.Host;
        var warnings = new List<string>();
        receiver.Warning += warnings.Add;
        double behind = 0;
        DateTimeOffset openedAt = bench.Answerer.Clock.GetUtcNow();
        host.Receiving += e => behind = Math.Max(behind, Math.Max(0, e.ExpectedEndSeconds - (host.SampleCount / 48000.0)));

        await SendAsync(bench.Caller.Link.Transport, DataFrame(0));
        await StationRig.PumpAsync(() => bench.Answerer.Rig.Received.Length >= 1 && bench.Answerer.Rig.BurstFinished.Length == bench.Answerer.Rig.Receiving.Length && !bench.Answerer.Rig.Busy, "the frame heard", bench.Caller.Rig, bench.Answerer.Rig);
        receiver.Busy.Should().BeTrue();

        // From here the wall time the transport reads runs 1 ms behind the timers that fire.
        ((LaggingTime)bench.Answerer.LinkTime).Lag = TimeSpan.FromMilliseconds(1);
        DateTimeOffset deadline = openedAt + TimeSpan.FromSeconds(behind) + ModemAx25Transport.DecodeLimit;
        bench.Answerer.Clock.Advance(deadline - bench.Answerer.Clock.GetUtcNow());
        receiver.Busy.Should().BeTrue("the timer fired 1 ms early by the transport's clock: it is pointed at what is left, not abandoned");
        warnings.Should().BeEmpty();
        bench.Answerer.Clock.Advance(TimeSpan.FromMilliseconds(1));
        receiver.Busy.Should().BeFalse();
        warnings.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_burst_opened_after_the_bound_keeps_busy_on_and_the_late_close_of_an_older_dropped_one_is_ignored()
    {
        await using var bench = new Ax25Bench(stationSeed: 8, decodeDelaySamples: 20 * 48000);
        bench.Caller.Rig.StartTransmitter();
        bench.Answerer.Rig.StartTransmitter();
        ModemAx25Transport receiver = bench.Answerer.Link.Transport;
        OfdmFmStationHost host = bench.Answerer.Rig.Host;
        double behind = 0;
        host.Receiving += e => behind = Math.Max(behind, Math.Max(0, e.ExpectedEndSeconds - (host.SampleCount / 48000.0)));
        int closes = 0;
        receiver.BurstFinished += _ => Interlocked.Increment(ref closes);
        using var stop = new CancellationTokenSource();
        Task drain = Task.Run(async () =>
        {
            try
            {
                await foreach (Ax25InboundFrame frame in receiver.ReceiveAsync(stop.Token))
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        // Older bursts: opened, their closes held back by the modelled 20 s decode, so they are open when the bound passes. Pumped until the burst carrying the frame has gone and been heard, not until the first burst
        // heard: the caller identifies first, and since M0LTE.OfdmFm 0.8.3 detects in 77 ms steps the channel is seen clear in the gap after the identification, before the frame's own burst, which would then come after the bound.
        await SendAsync(bench.Caller.Link.Transport, DataFrame(0));
        await StationRig.PumpAsync(() => bench.Caller.Rig.Transmitted.Length >= 1 && !bench.Answerer.Rig.Busy, "the first bursts heard", bench.Caller.Rig, bench.Answerer.Rig);
        int older = bench.Answerer.Rig.Receiving.Length;
        older.Should().BeGreaterThan(0, "the older bursts were heard");
        bench.Answerer.Rig.BurstFinished.Length.Should().BeLessThan(older, "their closes are still held back");
        receiver.Busy.Should().BeTrue();

        bench.Answerer.Clock.Advance(TimeSpan.FromSeconds(behind) + ModemAx25Transport.DecodeLimit);
        receiver.Busy.Should().BeFalse("the bound dropped the older brackets");

        // A newer burst opens after the bound.
        await SendAsync(bench.Caller.Link.Transport, DataFrame(1));
        await StationRig.PumpAsync(() => bench.Caller.Rig.Transmitted.Length >= 2 && !bench.Answerer.Rig.Busy, "the newer burst heard", bench.Caller.Rig, bench.Answerer.Rig);
        int newer = bench.Answerer.Rig.Receiving.Length - older;
        newer.Should().BeGreaterThan(0, "the newer burst was heard");
        receiver.Busy.Should().BeTrue("the newer burst is open");

        // The older closes come now. They are ignored: busy stays on for the newer burst and nothing is finished yet.
        await StationRig.PumpAsync(() => bench.Answerer.Rig.BurstFinished.Length >= older, "the older closes raised by the host", bench.Caller.Rig, bench.Answerer.Rig);
        await AtRestAsync(receiver);
        receiver.Busy.Should().BeTrue("a close of an older dropped burst must not release a burst opened after the bound");
        closes.Should().Be(0);

        await StationRig.PumpAsync(() => bench.Answerer.Rig.BurstFinished.Length == bench.Answerer.Rig.Receiving.Length, "every close raised by the host", bench.Caller.Rig, bench.Answerer.Rig);
        await AtRestAsync(receiver);
        closes.Should().Be(newer, "the newer bursts close normally");
        receiver.Busy.Should().BeFalse();
        stop.Cancel();
        await drain;
    }
}
