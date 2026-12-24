using Packet.SoundModem.Channel;

namespace Packet.SoundModem.Daemon;

/// <summary>
/// Bounds the daemon's orderly shutdown: once stopping has begun, the process ends within
/// <see cref="Limit"/> whatever is still running (issue #790).
/// </summary>
/// <remarks>
/// <para><b>Why.</b> A station that says it is stopping and then does not is the worst state it
/// can be in: off the air, but still listening on every port, so hosts attach, a head end takes
/// a transmit lease and nothing is ever sent. GB7RDG sat like that for 21 minutes on 2026-11-08,
/// after the Flex ended its session, until <c>systemctl restart</c> gave up and SIGKILLed it. The
/// orderly path closes things one after another and any one of them can wait for ever on
/// something outside this process; the cause found then is fixed where it was, and this is what
/// makes the next one cost 20 seconds rather than a slot.</para>
/// <para><b>What it does.</b> <see cref="Begin"/> starts the clock, from whichever door stopping
/// came through: a lost radio, a station fault, an applied configuration change, Ctrl-C, SIGTERM
/// or SIGHUP.
/// <see cref="Dispose"/> stops it, and is the last thing the orderly shutdown does. If the clock
/// runs out first, one journal line names what had not closed and the process exits with code 1,
/// which the shipped unit's <c>Restart=on-failure</c> restarts. A fixed value, no setting: there
/// is no station for which "hang for ever" is the right answer.</para>
/// <para><b>What it names.</b> The parts the daemon registered with
/// <see cref="Track(string?, IDisposable?)"/> and friends that had not closed, in the order the
/// shutdown closes them, so the first one named is the one it was stuck on. Cheap by design: names and flags, nothing that
/// could itself hang.</para>
/// </remarks>
internal sealed class ShutdownDeadline : IDisposable
{
    /// <summary>How long the orderly shutdown gets. Ordinarily it takes well under a second; the
    /// slowest legitimate step is a Flex slice removal or an ALSA read, each a few seconds at
    /// most.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>What a host, a lease holder or a test caller is told while the station stops.</summary>
    internal const string Refusal =
        "this station is stopping so the service can restart it; try again once it is back";

    private readonly Action<string> _journal;
    private readonly Action<int> _exit;
    private readonly TimeProvider _time;
    private readonly TimeSpan _limit;
    private readonly Lock _gate = new();
    private readonly List<Part> _parts = [];
    private ITimer? _clock;
    private ITimer? _keyupClock;
    private Thread? _releasing;
    private long _releaseStarted;
    private volatile bool _releaseFailed;
    private bool _finished;
    private volatile bool _stopping;

    /// <param name="journal">Where the one line goes when the deadline is missed.</param>
    /// <param name="exit">Ends the process with the code given; <see cref="Environment.Exit"/> in
    /// the daemon, something a test can watch in a test.</param>
    /// <param name="time">The clock; <see cref="TimeProvider.System"/> when null.</param>
    /// <param name="limit">The deadline; <see cref="Limit"/> when null. Only tests change it.</param>
    public ShutdownDeadline(
        Action<string> journal, Action<int> exit, TimeProvider? time = null, TimeSpan? limit = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(exit);
        _journal = journal;
        _exit = exit;
        _time = time ?? TimeProvider.System;
        _limit = limit ?? Limit;
    }

    /// <summary>How long the last unkey before a forced exit may take before the exit goes ahead
    /// anyway.</summary>
    internal static readonly TimeSpan LastUnkeyWait = TimeSpan.FromSeconds(1);

    /// <summary>How long a key-up in progress has to end by itself once stopping begins, before the
    /// PTT is released under it (an audio output that has blocked never ends it). A stopping
    /// transmitter still sends up to <see cref="SoundModemChannel.StopLatencySeconds"/> of audio
    /// whole and fades a longer burst, and the frame is then reported sent, so the grace is that
    /// plus 2 s for the drain and the unkey: a shorter one cuts frames that would have gone
    /// out.</summary>
    internal static readonly TimeSpan KeyupGrace =
        TimeSpan.FromSeconds(SoundModemChannel.StopLatencySeconds + 2);

    /// <summary>
    /// Releases the station's PTT for good. The transmitter unkeys itself on the way down; this is
    /// for the case where it never got that far. A process that ends keyed leaves a CM108 pin or a
    /// rigctld transmitting until something opens it again, which after <c>systemctl stop</c> is
    /// never. Run on a thread of its own, once however many callers ask; together they wait at
    /// most <see cref="LastUnkeyWait"/> from when it started, so an unkey that would block (a radio
    /// that is gone) costs that second and no more. An attempt that threw is tried again by the
    /// next caller. Null for a station that cannot key.
    /// </summary>
    public Action? LastUnkey { get; set; }

    /// <summary>Whether the transmitter has a key-up it has not finished; null is taken as
    /// yes.</summary>
    public Func<bool>? StillKeyed { get; set; }

    /// <summary>Wires <see cref="LastUnkey"/> and <see cref="StillKeyed"/> to the station's
    /// PTT.</summary>
    internal void Guard(ReleasablePtt ptt)
    {
        ArgumentNullException.ThrowIfNull(ptt);
        LastUnkey = ptt.Release;
        StillKeyed = () => ptt.Keyed;
    }

    /// <summary>Whether stopping has begun. Work that would never be carried out is refused from
    /// then on.</summary>
    public bool IsStopping => _stopping;

    /// <summary><see cref="Refusal"/> while stopping, null otherwise: the shape every refusal
    /// check in the daemon already takes.</summary>
    public string? RefusalReason => _stopping ? Refusal : null;

    /// <summary>Stopping has begun: start the clock. Safe to call any number of times, from any
    /// thread, including from inside a cancellation callback; only the first starts it.</summary>
    public void Begin()
    {
        lock (_gate)
        {
            if (_stopping || _finished)
            {
                return;
            }

            _stopping = true;
            _clock = _time.CreateTimer(_ => Expire(), null, _limit, Timeout.InfiniteTimeSpan);
            _keyupClock = _time.CreateTimer(
                _ => ReleaseIfStillKeyed(), null, KeyupGrace, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Releases the PTT now through <see cref="LastUnkey"/>. Nothing happens before there
    /// is a PTT to release.</summary>
    public void ReleasePtt() => TryLastUnkey();

    /// <summary>A station fault: release the PTT, then either <paramref name="stop"/> the station in
    /// order or, when <paramref name="stalled"/> (the orderly shutdown cannot get past a wedged
    /// receive loop), exit with code 1.</summary>
    public void StationFaulted(bool stalled, Action stop)
    {
        ArgumentNullException.ThrowIfNull(stop);
        Begin();
        ReleasePtt();
        if (stalled)
        {
            _exit(1);
            return;
        }

        stop();
    }

    /// <summary>SIGHUP: release the PTT at once, start the clock, then <paramref name="stop"/> the
    /// station in order.</summary>
    public void HangUp(Action stop)
    {
        ArgumentNullException.ThrowIfNull(stop);
        ReleasePtt();
        Begin();
        stop();
    }

    /// <summary>Cancels the run from a handler that releases the PTT first. The release can take up
    /// to <see cref="LastUnkeyWait"/>, and the run can end and dispose its token meanwhile; there is
    /// then nothing left to stop, and an exception on the handler's thread would end the process
    /// before the rest had closed (issue #1110).</summary>
    internal static void CancelRun(CancellationTokenSource run)
    {
        try
        {
            run.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run has already ended.
        }
    }

    /// <summary>Registers a part the shutdown closes by disposing it, and hands back the thing to
    /// dispose instead. A null name, or a null <paramref name="inner"/>, registers nothing (the
    /// part does not exist on this station); <paramref name="inner"/> is still disposed.</summary>
    public IDisposable Track(string? name, IDisposable? inner)
    {
        Part? part = inner is null ? null : Register(name);
        return new Disposer(() =>
        {
            try
            {
                inner?.Dispose();
            }
            finally
            {
                part?.Close();
            }
        });
    }

    /// <summary>As <see cref="Track(string?, IDisposable?)"/>, for a part closed asynchronously.
    /// A null <paramref name="inner"/> is a part this station does not have: nothing is
    /// registered, and the result disposes nothing.</summary>
    public IAsyncDisposable Track(string name, IAsyncDisposable? inner)
    {
        Part? part = inner is null ? null : Register(name);
        return new AsyncPart(inner, part);
    }

    /// <summary>Registers a part that closes when <paramref name="task"/> ends, however it ends.</summary>
    public void Watch(string name, Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        Part part = Register(name)!;
        _ = task.ContinueWith(
            _ => part.Close(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Registers a part that is running now and closes when the result is disposed: a
    /// loop the shutdown waits for, such as the receive loop.</summary>
    public IDisposable Running(string name)
    {
        Part part = Register(name)!;
        return new Disposer(part.Close);
    }

    /// <summary>The orderly shutdown finished: stop the clock.</summary>
    public void Dispose()
    {
        ITimer? clock;
        ITimer? keyupClock;
        lock (_gate)
        {
            _finished = true;
            clock = _clock;
            keyupClock = _keyupClock;
            _clock = null;
            _keyupClock = null;
        }

        clock?.Dispose();
        keyupClock?.Dispose();
    }

    /// <summary>The parts not yet closed, in the order the shutdown closes them (the reverse of
    /// the order they were registered in, as <c>using</c> declarations are disposed).</summary>
    internal IReadOnlyList<string> StillOpen()
    {
        lock (_gate)
        {
            var open = new List<string>();
            for (int i = _parts.Count - 1; i >= 0; i--)
            {
                if (!_parts[i].Closed)
                {
                    open.Add(_parts[i].Name);
                }
            }

            return open;
        }
    }

    private Part? Register(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var part = new Part(name);
        lock (_gate)
        {
            _parts.Add(part);
        }

        return part;
    }

    private void Expire()
    {
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }
        }

        IReadOnlyList<string> open = StillOpen();
        string what = open.Count == 0
            ? "every tracked part had closed, so it was stuck somewhere untracked"
            : $"still open, in closing order: {string.Join(", ", open)}";
        _journal(
            $"shutdown: not finished {_limit.TotalSeconds:0} s after it began ({what}); "
            + "exiting with code 1 so the service restarts");
        TryLastUnkey();
        _exit(1);
    }

    private void ReleaseIfStillKeyed()
    {
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }
        }

        if (StillKeyed?.Invoke() ?? true)
        {
            TryLastUnkey();
        }
    }

    private void TryLastUnkey()
    {
        Thread releasing;
        TimeSpan left;
        lock (_gate)
        {
            if (_releasing is null || _releaseFailed)
            {
                if (LastUnkey is not { } unkey)
                {
                    return;
                }

                _releaseFailed = false;
                _releasing = new Thread(() =>
                {
                    try
                    {
                        unkey();
                    }
                    catch (Exception)
                    {
                        // Best effort: the exit goes ahead whatever the PTT says.
                        _releaseFailed = true;
                    }
                })
                {
                    IsBackground = true,
                    Name = "shutdown-unkey",
                };
                _releaseStarted = _time.GetTimestamp();
                _releasing.Start();
            }

            releasing = _releasing;
            left = LastUnkeyWait - _time.GetElapsedTime(_releaseStarted);
        }

        if (left > TimeSpan.Zero)
        {
            releasing.Join(left);
        }
    }

    private sealed class Part(string name)
    {
        private volatile bool _closed;

        public string Name { get; } = name;

        public bool Closed => _closed;

        public void Close() => _closed = true;
    }

    private sealed class AsyncPart(IAsyncDisposable? inner, Part? part) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (inner is not null)
                {
                    await inner.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                part?.Close();
            }
        }
    }
}
