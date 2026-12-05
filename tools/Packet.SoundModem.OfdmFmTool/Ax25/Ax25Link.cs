using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Packet.Ax25;
using Packet.Ax25.Sdl;
using Packet.Ax25.Session;
using M0LTE.OfdmFm;
using SdlAx25Event = Packet.Ax25.Sdl.Ax25Event;
using Packet.Core;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool.Ax25;

/// <summary>
/// Connected-mode AX.25 over the OFDM-FM station, in one process: the frame port, the adapter that gives it to the stack, and packet.net's <see cref="Ax25Listener"/> on top. It does no AX.25 of its own.
/// The commands are <see cref="AnswerAsync"/> (accept connections and run <see cref="AnswerBehaviour"/> on each) and <see cref="CallAsync"/> (connect, then talk or measure a transfer).
/// </summary>
internal sealed class Ax25Link : IAsyncDisposable
{
    private readonly OfdmFmFramePort _port;
    private readonly OfdmFmStationHost _host;
    private readonly ConcurrentDictionary<uint, LinkStateEvent> _latest = new();
    private readonly ConcurrentDictionary<uint, Ax25Session> _linked = new();
    private readonly ConcurrentDictionary<uint, Tuning> _applied = new();
    private readonly Dictionary<uint, TimeSpan> _perBurst = [];
    private readonly Lock _timerGate = new();
    private readonly StampedLog _log;
    private readonly Callsign _call;
    private readonly string _callText;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, RepeatCounter> _counters = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _said = new();
    private Ax25Listener? _listener;
    private Action<Ax25Session, DataLinkSignal>? _onSignal;
    private volatile bool _closing;
    private long _timerExpiries;
    private long _polls;

    /// <summary>For a test comparing a proposed tuning with this one; null uses <see cref="LinkTuner"/>.</summary>
    internal Func<LinkStateEvent?, Tuning>? TuningOverride { get; set; }

    /// <summary>How many T1 expiries the stack has reported on either session.</summary>
    internal long TimerExpiries => Interlocked.Read(ref _timerExpiries);

    /// <summary>How many polls the stack has transmitted, on either session.</summary>
    internal long Polls => Interlocked.Read(ref _polls);

    /// <param name="host">The station host, already given its identity.</param>
    /// <param name="channel">The channel the host listens on.</param>
    /// <param name="call">This station's callsign, as the stack and the modem both spell it.</param>
    /// <param name="time">The clock the stack's timers and the transfer are timed on.</param>
    /// <param name="log">Where lines go.</param>
    public Ax25Link(OfdmFmStationHost host, SoundModemChannel channel, string call, TimeProvider time, StampedLog log)
    {
        _log = log;
        _time = time;
        _callText = call;
        _call = Callsign.Parse(call);
        _host = host;

        // Before the frame port subscribes: the port completes the frame's task, and the stack re-arms T1 in that continuation with the timer set here.
        host.Transmitted += OnBurstTransmitted;
        _port = OfdmFmFramePort.Attach(channel, 0, host);
        Transport = new OfdmFmAx25Transport(_port, host, channel, 0, time);
        Transport.Refused += reason =>
        {
            // A port that is being closed refuses whatever was still waiting for the air. That is the end of the run, not news about the link.
            if (!_closing)
            {
                Say($"Modem refused a frame: {reason}");
            }
        };
        host.LinkState += OnLinkState;
    }

    /// <summary>Every line this link has written, as it was written (the log's own queue is written out later).</summary>
    internal IReadOnlyCollection<string> Said => _said;

    private void Say(string line)
    {
        _said.Enqueue(line);
        _log.Write(line);
    }

    /// <summary>The adapter, for a bench that waits for the stack to be at rest.</summary>
    internal OfdmFmAx25Transport Transport { get; }

    /// <summary>How long <c>answer --once</c> waits, after its session has ended, for what it still owes the channel (the reply to the caller's DISC) to go on air.</summary>
    internal static readonly TimeSpan ReplyGrace = TimeSpan.FromSeconds(10);

    /// <summary>How long a call that is asked to stop waits for the answer to its DISC before it gives up.</summary>
    internal static readonly TimeSpan DisconnectGrace = TimeSpan.FromSeconds(10);

    /// <summary>Starts the stack.</summary>
    public async Task StartAsync()
    {
        var listener = new Ax25Listener(Transport, LinkSettings.Options(_call, Configure), _time);
        listener.FrameTraced += OnFrameTraced;
        _listener = listener;
        await listener.StartAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Accepts connections until <paramref name="stop"/> is cancelled, or, with <paramref name="once"/>, until the first session has ended and what it still owed the channel has gone (the UA to the caller's DISC is
    /// queued in the same step that ends the session, and returning before it is keyed leaves the caller repeating its DISC). That wait is held to <see cref="ReplyGrace"/>, and ends at once with <paramref name="atOnce"/>.
    /// </summary>
    public async Task<int> AnswerAsync(CancellationToken stop, bool once = false, CancellationToken atOnce = default)
    {
        var behaviours = new ConcurrentDictionary<Ax25Session, AnswerBehaviour>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _onSignal = (session, signal) =>
        {
            string peer = session.Context.Remote.ToString();
            switch (signal)
            {
                case DataLinkConnectIndication:
                    _counters[peer] = new RepeatCounter(session.Context.IsExtended ? 128 : 8);
                    Remember(session);
                    Retune(session);
                    var behaviour = new AnswerBehaviour(
                        _callText,
                        bytes =>
                        {
                            Retune(session);
                            session.PostEvent(new DlDataRequest(bytes, Ax25Frame.PidNoLayer3));
                        },
                        () => session.PostEvent(new DlDisconnectRequest()),
                        () => _counters.TryGetValue(peer, out RepeatCounter? counter) ? counter.Counts : (0, 0));
                    behaviours[session] = behaviour;
                    Say($"Connected from {peer}");
                    behaviour.Connected();
                    break;
                case DataLinkDataIndication data:
                    if (behaviours.TryGetValue(session, out AnswerBehaviour? known))
                    {
                        known.Data(data.Info.Span);
                    }

                    break;
                case DataLinkDisconnectIndication or DataLinkDisconnectConfirm:
                    Say($"Disconnected from {peer}");
                    if (behaviours.TryRemove(session, out _))
                    {
                        ended.TrySetResult();
                    }

                    break;
                case DataLinkErrorIndication error:
                    // A DL-ERROR indication is information, not the end of the link: the session stays Connected and its own recovery carries on
                    // (AX.25 2.2 figure C4.4c still retransmits after raising A). Dropping the behaviour here took the answering app away and left the
                    // caller waiting for acknowledgements that the session was still able to send.
                    Say($"Link error with {peer}: {error.Code}");
                    break;
            }
        };

        Say($"Answering as {_callText}");
        Task stopped = Task.Delay(Timeout.InfiniteTimeSpan, stop);
        try
        {
            if (once)
            {
                if (await Task.WhenAny(stopped, ended.Task).ConfigureAwait(false) == ended.Task)
                {
                    await SettledAsync(ReplyGrace, atOnce).ConfigureAwait(false);
                }
            }
            else
            {
                await stopped.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }

    /// <summary>
    /// Connects to <paramref name="to"/>. With <paramref name="get"/>, asks for that many bytes, times them, prints the throughput and the frames sent again, and disconnects. Without it, sends each line of
    /// <paramref name="input"/> and prints each line that arrives, until the link goes or <paramref name="stop"/> is cancelled.
    /// </summary>
    /// <remarks>
    /// Stopped while connected, the call sends a DISC and waits for the answer for at most <see cref="DisconnectGrace"/>; the transmitter must still be running for that. Stopped while dialling, it gives up at once.
    /// <paramref name="atOnce"/> ends any of those waits straight away: the PTT has been released and nothing more can be sent.
    /// </remarks>
    /// <returns>0 when the link was made and what was asked for was done, else 1.</returns>
    public async Task<int> CallAsync(string to, int? get, TextReader? input, CancellationToken stop, CancellationToken atOnce = default)
    {
        Callsign remote = Callsign.Parse(to);
        // Continuations run where these are completed, inside the stack's own dispatch: what the call does next is then done before the stack gives control back, which a bench can rely on.
        var connected = new TaskCompletionSource();
        var closed = new TaskCompletionSource<string?>();
        var measurement = get is { } wanted ? new GetMeasurement(wanted, _time) : null;
        var lines = new LineAssembler();
        int outcome = 1;
        bool askedStats = false;
        Ax25Session? link = null;

        void Send(string text) => link!.PostEvent(new DlDataRequest(Encoding.ASCII.GetBytes(text), Ax25Frame.PidNoLayer3));
        void Disconnect() => link!.PostEvent(new DlDisconnectRequest());

        _onSignal = (session, signal) =>
        {
            switch (signal)
            {
                case DataLinkConnectConfirm:
                    link = session;
                    _counters[remote.ToString()] = new RepeatCounter(session.Context.IsExtended ? 128 : 8);
                    Remember(session);
                    Retune(session);
                    Say($"Connected to {to}");
                    connected.TrySetResult();
                    if (measurement is not null)
                    {
                        measurement.Requested();
                        Send($"SEND {get!.Value.ToString(CultureInfo.InvariantCulture)}\r");
                    }

                    break;
                case DataLinkDataIndication data when measurement is not null:
                    foreach (string line in measurement.Data(data.Info.Span))
                    {
                        if (line.StartsWith("STATS ", StringComparison.Ordinal))
                        {
                            string[] words = line.Split(' ');
                            long sent = words.Length > 1 && long.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out long s) ? s : 0;
                            long repeated = words.Length > 2 && long.TryParse(words[2], NumberStyles.None, CultureInfo.InvariantCulture, out long r) ? r : 0;
                            Say(measurement.Result(sent, repeated));
                            Say(RatesLine(remote.ToString()));
                            outcome = measurement.Damaged == 0 ? 0 : 1;
                            Disconnect();
                        }
                    }

                    if (measurement.GotAllBytes && !askedStats)
                    {
                        askedStats = true;
                        Send("STATS\r");
                    }

                    break;
                case DataLinkDataIndication data:
                    foreach (string line in lines.Add(data.Info.Span))
                    {
                        Say(line);
                    }

                    break;
                case DataLinkDisconnectIndication or DataLinkDisconnectConfirm:
                    Say($"Disconnected from {to}");
                    closed.TrySetResult(null);
                    break;
                case DataLinkErrorIndication error:
                    Say($"Link error with {to}: {error.Code}");
                    break;
            }
        };

        // The stack's own dial polls in real time, so its result is only read for a failure or a stop; the link itself is followed through its signals.
        Task dial = _listener!.ConnectAsync(remote, _call, extended: true, preConnectXidNegotiatesSrej: false, stop);
        _ = dial.ContinueWith(
            failed =>
            {
                // A dial still polling when the call is stopped ends cancelled even though the link was made; only a stop before that ends the call here.
                if (!failed.IsCanceled || !connected.Task.IsCompleted)
                {
                    closed.TrySetResult(failed.IsCanceled ? "stopped" : failed.Exception!.GetBaseException().Message);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration stopping = stop.Register(() => stopped.TrySetResult());

        Task? typing = null;
        using var typingStop = CancellationTokenSource.CreateLinkedTokenSource(stop);

        async Task TypeAsync()
        {
            while (await input!.ReadLineAsync(typingStop.Token).ConfigureAwait(false) is { } line)
            {
                Send(line + "\r");
            }

            Disconnect();
        }

        try
        {
            await Task.WhenAny(connected.Task, closed.Task, stopped.Task).ConfigureAwait(false);
            if (!connected.Task.IsCompleted)
            {
                // Stopped while dialling: the dial is given up, not waited out.
                string why = closed.Task.IsCompleted ? await closed.Task.ConfigureAwait(false) ?? "refused" : "stopped";
                Say($"Could not connect to {to}: {why}");
                return 1;
            }

            if (measurement is null && input is not null)
            {
                typing = TypeAsync();
            }

            if (await Task.WhenAny(closed.Task, stopped.Task).ConfigureAwait(false) != closed.Task)
            {
                Disconnect();
                if (!await WithinAsync(closed.Task, DisconnectGrace, atOnce).ConfigureAwait(false))
                {
                    Say($"No answer to the disconnect from {to}; stopping");
                    return 1;
                }
            }

            string? reason = await closed.Task.ConfigureAwait(false);
            if (reason is not null)
            {
                Say($"Link to {to} lost: {reason}");
                return 1;
            }

            return measurement is null ? 0 : outcome;
        }
        finally
        {
            // The input may be a terminal that is waiting for a key: it is told to stop and not waited for.
            await typingStop.CancelAsync().ConfigureAwait(false);
            _ = typing?.ContinueWith(ended => _ = ended.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            // The dial is not waited for: one that was stopped may still be polling, and how it ended has been read above.
        }
    }

    /// <summary>True if <paramref name="task"/> completes within <paramref name="grace"/> on the stack's clock; false when the grace runs out or <paramref name="atOnce"/> is cancelled first.</summary>
    private async Task<bool> WithinAsync(Task task, TimeSpan grace, CancellationToken atOnce)
    {
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(atOnce);
        Task expired = Task.Delay(grace, _time, expiry.Token);
        try
        {
            return await Task.WhenAny(task, expired).ConfigureAwait(false) == task;
        }
        finally
        {
            await expiry.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Waits until the stack is at rest and owes the channel nothing (<see cref="OfdmFmAx25Transport.Idle"/>), for at most <paramref name="grace"/> on the stack's clock.</summary>
    private async Task<bool> SettledAsync(TimeSpan grace, CancellationToken atOnce)
    {
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(atOnce);
        Task expired = Task.Delay(grace, _time, expiry.Token);
        try
        {
            while (true)
            {
                // The signal is taken before the state is looked at, so a change in between is not lost.
                Task changed = Transport.Changed();
                if (Transport.Idle)
                {
                    return true;
                }

                if (await Task.WhenAny(changed, expired).ConfigureAwait(false) == expired)
                {
                    return false;
                }
            }
        }
        finally
        {
            await expiry.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The modem's rate each way to a peer, for the end of a transfer.</summary>
    internal string RatesLine(string peer)
    {
        LinkStateEvent? state = ViewOf(LinkAddress.FromAscii(peer).Key, fromEvent: null);
        string rate(double? bps) => bps is { } b ? $"{PingSummary.Rate(b)} kbit/s" : "not known";
        return state is { } known
            ? $"Modem rates to {peer}: {rate(known.RateBitsPerSecond)} out, {rate(known.RecommendedRateBitsPerSecond)} back"
            : $"Modem rates to {peer}: not known";
    }

    private void Remember(Ax25Session session) => _linked[LinkAddress.FromAscii(session.Context.Remote.ToString()).Key] = session;

    private void OnLinkState(LinkStateEvent state)
    {
        // Raised inside the host's lock: no call back into the host, only the event's own figures.
        _latest[state.Address.Key] = state;
        if (_linked.TryGetValue(state.Address.Key, out Ax25Session? session))
        {
            Apply(session, state.Address.Key, state);
        }
    }

    /// <summary>The burst that just went: its own upper reply wait is the one the stack's timer should wait for, not the full-burst figure in the link state.</summary>
    private void OnBurstTransmitted(TransmittedEvent e)
    {
        if (TuningOverride is not null)
        {
            return;
        }

        if (!_linked.TryGetValue(e.Address.Key, out Ax25Session? session))
        {
            return;
        }

        // The first-contact timer stands until the link is located and both rates are known; a per-burst figure cannot be worked out before the way back is known.
        if (!_latest.TryGetValue(e.Address.Key, out LinkStateEvent known)
            || !known.Located
            || known.RateBitsPerSecond is not > 0
            || known.RecommendedRateBitsPerSecond is not { } backRate
            || backRate <= 0
            || known.ReplyWaitUpperSeconds is not > 0)
        {
            return;
        }

        TimeSpan t1 = LinkTuner.Timer(e.ReplyWaitUpperSeconds, backRate);
        lock (_timerGate)
        {
            _perBurst[e.Address.Key] = t1;
            session.Context.T1V = t1;
            session.Context.Srt = t1 / 2;
        }
    }

    private LinkStateEvent? ViewOf(uint key, LinkStateEvent? fromEvent)
    {
        if (fromEvent is { } given)
        {
            return given;
        }

        if (_latest.TryGetValue(key, out LinkStateEvent known))
        {
            return known;
        }

        foreach (LinkStateEvent state in _host.Snapshot())
        {
            _latest[state.Address.Key] = state;
        }

        return _latest.TryGetValue(key, out known) ? known : null;
    }

    /// <summary>Sets the link's window and acknowledgement timer from what the modem says now. From the stack's own thread, never from inside a host event.</summary>
    private void Retune(Ax25Session session)
    {
        uint key = LinkAddress.FromAscii(session.Context.Remote.ToString()).Key;
        lock (_timerGate)
        {
            _perBurst.Remove(key);
        }

        Apply(session, key, ViewOf(key, null));
    }

    private void Apply(Ax25Session session, uint key, LinkStateEvent? state)
    {
        Tuning tuning = TuningOverride?.Invoke(state)
            ?? (state is { } known ? LinkTuner.Compute(known) : LinkTuner.Compute(new LinkView(false, null, null, 0, null)));
        TimeSpan timer;
        lock (_timerGate)
        {
            // A link-state update must not shorten the timer for a burst that has just gone; the next burst's figure replaces it.
            timer = tuning.T1V;
            if (TuningOverride is null && _perBurst.TryGetValue(key, out TimeSpan perBurst) && perBurst > timer)
            {
                timer = perBurst;
            }

            session.Context.K = tuning.K;
            session.Context.T1V = timer;
            session.Context.Srt = timer / 2;
        }

        var effective = new Tuning(tuning.K, timer);
        if (!_applied.TryGetValue(key, out Tuning before) || before != effective)
        {
            _applied[key] = effective;
            Say($"Link to {session.Context.Remote}: window {effective.K}, acknowledgement timer {effective.T1V.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s");
        }
    }

    /// <summary>The stack's counts of the I frames it sent to a peer and how many were repeats.</summary>
    internal (long Sent, long Repeated) CountsFor(string peer) => _counters.TryGetValue(peer, out RepeatCounter? counter) ? counter.Counts : (0, 0);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _closing = true;
        if (_listener is not null)
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
        }

        _host.LinkState -= OnLinkState;
        _host.Transmitted -= OnBurstTransmitted;
        await Transport.DisposeAsync().ConfigureAwait(false);
        _port.Dispose();
    }

    private void Configure(Ax25Session session)
    {
        session.DataLinkSignalEmitted += (_, signal) => _onSignal?.Invoke(session, signal);
        session.TransitionFired += (_, transition) =>
        {
            if (transition.On == SdlAx25Event.T1Expiry)
            {
                Interlocked.Increment(ref _timerExpiries);
            }
        };
    }

    /// <summary>For a test or a detail trace: every frame the stack sends or receives, in a few words.</summary>
    internal Action<string>? FrameTrace { get; set; }

    private void OnFrameTraced(object? sender, Ax25FrameEventArgs e)
    {
        if (e.Direction == FrameDirection.Transmitted && e.Frame.IsCommand && e.Frame.PollFinal)
        {
            Interlocked.Increment(ref _polls);
        }

        FrameTrace?.Invoke($"{(e.Direction == FrameDirection.Transmitted ? "tx" : "rx")} {e.Frame.FrameType} {e.Frame.Source.Callsign}>{e.Frame.Destination.Callsign} ns={e.Frame.Ns} nr={e.Frame.Nr} pf={e.Frame.PollFinal} cmd={e.Frame.IsCommand} info={e.Frame.Info.Length}");
        if (e.Direction == FrameDirection.Transmitted && e.Frame.FrameType == Ax25FrameType.I)
        {
            string peer = e.Frame.Destination.Callsign.ToString();
            if (_counters.TryGetValue(peer, out RepeatCounter? counter))
            {
                counter.Sent(Convert.ToInt32((object?)e.Frame.Ns ?? 0, CultureInfo.InvariantCulture));
            }
        }
    }
}
