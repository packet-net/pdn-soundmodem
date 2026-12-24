using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>
/// Issue #790: once the daemon starts stopping, the process ends within 20 s whatever is still
/// running. GB7RDG sat off the air for 21 minutes after its Flex ended the session, still taking
/// KISS hosts and a transmit lease, until systemd SIGKILLed it.
/// </summary>
/// <remarks>
/// The daemon wires it exactly as these tests do: the host's token starts the clock
/// (<c>cancellation.Token.Register(shutdown.Begin)</c>), the radio loss cancels the token, and
/// the exit is <see cref="Environment.Exit"/>, here a list the test reads.
/// </remarks>
public class ShutdownDeadlineTests
{
    private sealed class Harness : IDisposable
    {
        internal Harness()
        {
            Deadline = new ShutdownDeadline(Journal.Add, Exits.Add, Time);
            Cancellation.Token.Register(Deadline.Begin);
        }

        internal FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 8, 11, 59, 13, TimeSpan.Zero));

        internal ShutdownDeadline Deadline { get; }

        internal CancellationTokenSource Cancellation { get; } = new();

        internal List<string> Journal { get; } = [];

        internal List<int> Exits { get; } = [];

        /// <summary>What FlexStationDevice's Disconnected handler does, through DeviceOpenContext.RadioLost.</summary>
        internal void RadioSessionEnds() => Cancellation.Cancel();

        public void Dispose() => Cancellation.Dispose();
    }

    /// <summary>A long-running worker that never looks at its token: the hosted service that
    /// will not stop.</summary>
    private sealed class StubbornWorker : IAsyncDisposable
    {
        private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask DisposeAsync() => new(_never.Task);
    }

    [Fact]
    public void A_Radio_Loss_With_A_Worker_That_Will_Not_Stop_Exits_With_Code_1_At_The_Deadline()
    {
        using var harness = new Harness();
        IAsyncDisposable worker = harness.Deadline.Track("Flex radio session", new StubbornWorker());
        using (harness.Deadline.Track("KISS servers", new Disposer(() => { })))
        {
            harness.RadioSessionEnds();

            // The orderly shutdown starts closing, in the daemon's order, and sticks on the worker.
            Task closing = worker.DisposeAsync().AsTask();

            harness.Time.Advance(ShutdownDeadline.Limit - TimeSpan.FromSeconds(1));
            harness.Exits.Should().BeEmpty("the orderly shutdown still has its 20 s");

            harness.Time.Advance(TimeSpan.FromSeconds(1));

            harness.Exits.Should().Equal([1], "exit 1 is the code the unit's Restart=on-failure restarts");
            closing.IsCompleted.Should().BeFalse("the worker never stopped; the exit did not wait for it");
            harness.Journal.Should().ContainSingle().Which.Should().Be(
                "shutdown: not finished 20 s after it began (still open, in closing order: KISS servers, "
                + "Flex radio session); exiting with code 1 so the service restarts");
        }
    }

    [Fact]
    public void The_Line_Names_The_Part_It_Was_Stuck_On_First()
    {
        using var harness = new Harness();
        _ = harness.Deadline.Track("frame log", new StubbornWorker());
        IAsyncDisposable flex = harness.Deadline.Track("Flex radio session", new StubbornWorker());
        var transmitter = new TaskCompletionSource();
        harness.Deadline.Watch("transmitter", transmitter.Task);
        IDisposable receiveLoop = harness.Deadline.Running("receive loop");

        harness.RadioSessionEnds();
        receiveLoop.Dispose();
        transmitter.SetResult();
        _ = flex.DisposeAsync();

        harness.Time.Advance(ShutdownDeadline.Limit);

        harness.Journal.Should().ContainSingle().Which.Should().Contain(
            "still open, in closing order: Flex radio session, frame log)",
            "the receive loop and the transmitter had stopped; the Flex session is where it stuck");
    }

    [Fact]
    public void An_Orderly_Shutdown_That_Finishes_In_Time_Never_Exits()
    {
        using var harness = new Harness();
        using (harness.Deadline.Track("Flex radio session", new Disposer(() => { })))
        {
            harness.RadioSessionEnds();
        }

        // Disposed last of all in the daemon, once everything else has closed.
        harness.Deadline.Dispose();
        harness.Time.Advance(TimeSpan.FromMinutes(5));

        harness.Exits.Should().BeEmpty();
        harness.Journal.Should().BeEmpty();
    }

    [Fact]
    public void Nothing_Is_Refused_And_No_Clock_Runs_Until_Stopping_Begins()
    {
        using var harness = new Harness();
        harness.Deadline.IsStopping.Should().BeFalse();
        harness.Deadline.RefusalReason.Should().BeNull();

        harness.Time.Advance(TimeSpan.FromHours(1));
        harness.Exits.Should().BeEmpty("a station running normally has no deadline");

        harness.RadioSessionEnds();
        harness.Deadline.IsStopping.Should().BeTrue();
        harness.Deadline.RefusalReason.Should().Be(ShutdownDeadline.Refusal);
    }

    [Fact]
    public void A_Second_Signal_Does_Not_Restart_The_Clock()
    {
        // systemctl restart's SIGTERM arriving after a radio loss used to do nothing at all; it
        // must not buy the hung shutdown more time either.
        using var harness = new Harness();
        _ = harness.Deadline.Track("Flex radio session", new StubbornWorker());

        harness.RadioSessionEnds();
        harness.Time.Advance(TimeSpan.FromSeconds(15));
        harness.Deadline.Begin();
        harness.Time.Advance(TimeSpan.FromSeconds(5));

        harness.Exits.Should().Equal([1]);
    }

    [Fact]
    public void A_Part_The_Station_Does_Not_Have_Is_Not_Named()
    {
        using var harness = new Harness();
        _ = harness.Deadline.Track("rig", (IAsyncDisposable?)null);
        _ = harness.Deadline.Track(null, new Disposer(() => { }));

        harness.RadioSessionEnds();
        harness.Time.Advance(ShutdownDeadline.Limit);

        harness.Journal.Should().ContainSingle().Which.Should().Contain("every tracked part had closed");
        harness.Exits.Should().Equal([1]);
    }

    [Fact]
    public void A_Forced_Exit_Unkeys_The_Station_First()
    {
        // The transmitter unkeys on its way down; a forced exit mid-keyup would otherwise leave a
        // CM108 or a rigctld transmitting until something opened it again.
        using var harness = new Harness();
        var order = new List<string>();
        var deadline = new ShutdownDeadline(_ => { }, code => order.Add($"exit {code}"), harness.Time)
        {
            LastUnkey = () => order.Add("unkey"),
        };
        _ = deadline.Track("transmitter", new StubbornWorker());

        deadline.Begin();
        harness.Time.Advance(ShutdownDeadline.Limit);

        order.Should().Equal(["unkey", "exit 1"]);
    }

    [Fact]
    public void An_Unkey_That_Blocks_Does_Not_Stop_The_Exit()
    {
        using var harness = new Harness();
        using var never = new ManualResetEventSlim();
        var exits = new List<int>();
        var deadline = new ShutdownDeadline(_ => { }, exits.Add, harness.Time)
        {
            LastUnkey = () => never.Wait(),
        };

        deadline.Begin();
        harness.Time.Advance(ShutdownDeadline.Limit);

        exits.Should().Equal([1], "the last unkey gets a second, and the exit goes ahead regardless");
    }

    [Fact]
    public void The_Line_Is_Plain_Ascii()
    {
        using var harness = new Harness();
        _ = harness.Deadline.Track("Flex radio session", new StubbornWorker());
        harness.RadioSessionEnds();
        harness.Time.Advance(ShutdownDeadline.Limit);

        harness.Journal.Should().OnlyContain(l => l.All(c => c < 0x80));
        ShutdownDeadline.Refusal.All(c => c < 0x80).Should().BeTrue();
    }

    private sealed class OrderPtt(List<string> order) : M0LTE.Radio.Audio.IPttControl
    {
        public void Key() => order.Add("key");

        public void Unkey() => order.Add("unkey");
    }

    /// <summary>A deadline wired to a PTT as the daemon wires it, and what reached both.</summary>
    private static (ShutdownDeadline Deadline, ReleasablePtt Ptt, List<string> Order, FakeTimeProvider Time) Wired()
    {
        var order = new List<string>();
        var time = new FakeTimeProvider();
        var ptt = new ReleasablePtt(new OrderPtt(order));
        var deadline = new ShutdownDeadline(_ => { }, code => order.Add($"exit {code}"), time);
        deadline.Guard(ptt);
        return (deadline, ptt, order, time);
    }

    [Fact]
    public void The_First_Station_Fault_Releases_The_Ptt_Before_Stopping()
    {
        (ShutdownDeadline deadline, ReleasablePtt ptt, List<string> order, _) = Wired();
        using var disposing = deadline;
        ptt.Key();

        deadline.StationFaulted(stalled: false, () => order.Add("stop"));

        order.Should().Equal("key", "unkey", "stop");
    }

    [Fact]
    public void A_Stalled_Fault_Releases_The_Ptt_Before_The_Exit()
    {
        (ShutdownDeadline deadline, ReleasablePtt ptt, List<string> order, _) = Wired();
        using var disposing = deadline;
        ptt.Key();

        deadline.StationFaulted(stalled: true, () => order.Add("stop"));

        order.Should().Equal("key", "unkey", "exit 1");
    }

    [Fact]
    public void The_Last_Unkey_Is_Sent_Once_However_Many_Ask()
    {
        (ShutdownDeadline deadline, ReleasablePtt ptt, List<string> order, _) = Wired();
        using var disposing = deadline;
        ptt.Key();

        deadline.StationFaulted(stalled: false, () => { });
        deadline.StationFaulted(stalled: true, () => { });
        deadline.ReleasePtt();    // what ProcessExit does on the way out

        order.Should().Equal("key", "unkey", "exit 1");
    }

    [Fact]
    public void A_Hang_Up_Releases_The_Ptt_Before_The_Station_Stops()
    {
        (ShutdownDeadline deadline, ReleasablePtt ptt, List<string> order, _) = Wired();
        using var disposing = deadline;
        ptt.Key();

        deadline.HangUp(() => order.Add("stop"));

        order.Should().Equal("key", "unkey", "stop");
        deadline.IsStopping.Should().BeTrue();
    }

    [Fact]
    public void A_Keyup_Still_Going_After_The_Grace_Is_Released()
    {
        (ShutdownDeadline deadline, ReleasablePtt ptt, List<string> order, FakeTimeProvider time) = Wired();
        using var disposing = deadline;
        ptt.Key();

        deadline.Begin();
        time.Advance(ShutdownDeadline.KeyupGrace - TimeSpan.FromMilliseconds(1));
        order.Should().Equal("key");

        time.Advance(TimeSpan.FromMilliseconds(1));

        order.Should().Equal("key", "unkey");
        ptt.Released.Should().BeTrue();
    }

    [Fact]
    public void A_Keyup_That_Ends_At_The_Clean_Stop_Is_Not_Cut()
    {
        (ShutdownDeadline deadline, ReleasablePtt ptt, List<string> order, FakeTimeProvider time) = Wired();
        using var disposing = deadline;
        ptt.Key();

        deadline.Begin();
        time.Advance(TimeSpan.FromSeconds(SoundModemChannel.StopLatencySeconds));
        order.Should().Equal("key");
        ptt.Unkey();
        time.Advance(ShutdownDeadline.KeyupGrace);

        order.Should().Equal("key", "unkey");
        ptt.Released.Should().BeFalse("there was nothing left to release");
    }

    /// <summary>Issue #1110: the run ends, and its token is disposed, while the handler is still
    /// releasing the PTT. The handler's own cancel then has nothing to stop, and must not throw.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Run_That_Ends_During_The_Ptt_Release_Is_Not_An_Error(bool hangUp)
    {
        using var harness = new Harness();
        var order = new List<string>();
        harness.Deadline.LastUnkey = () =>
        {
            order.Add("unkey");
            harness.Cancellation.Cancel();
            harness.Cancellation.Dispose();
        };
        void Stop()
        {
            order.Add("stop");
            ShutdownDeadline.CancelRun(harness.Cancellation);
        }

        Action handler = hangUp
            ? () => harness.Deadline.HangUp(Stop)
            : () => harness.Deadline.StationFaulted(stalled: false, Stop);

        handler.Should().NotThrow();
        order.Should().Equal("unkey", "stop");
        harness.Exits.Should().BeEmpty("the run ended in order");
    }

    /// <summary>A PTT whose first unkey fails, as a hidraw write does with EIO.</summary>
    private sealed class FailsFirstUnkey : M0LTE.Radio.Audio.IPttControl
    {
        private int _unkeys;

        public bool Keyed { get; private set; }

        public void Key() => Keyed = true;

        public void Unkey()
        {
            if (_unkeys++ == 0)
            {
                throw new IOException("EIO");
            }

            Keyed = false;
        }
    }

    [Fact]
    public void A_Release_That_Failed_Is_Tried_Again_At_The_Exit()
    {
        var radio = new FailsFirstUnkey();
        var ptt = new ReleasablePtt(radio);
        bool? keyedAtExit = null;
        using var deadline = new ShutdownDeadline(_ => { }, _ => keyedAtExit = radio.Keyed, new FakeTimeProvider());
        deadline.Guard(ptt);
        ptt.Key();

        deadline.StationFaulted(stalled: false, () => { });
        radio.Keyed.Should().BeTrue("the first unkey threw");
        deadline.StationFaulted(stalled: true, () => { });

        keyedAtExit.Should().BeFalse();
    }
}
