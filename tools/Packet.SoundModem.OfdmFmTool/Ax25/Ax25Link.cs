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
using M0LTE.OfdmFm.Hosting;
using Packet.Ax25.ModemHost;
using Packet.Ax25.OfdmFm;

namespace Packet.SoundModem.OfdmFmTool.Ax25;

/// <summary>
/// Connected-mode AX.25 over the OFDM-FM station, in one process: the frame port, the adapter that gives it to the stack, and packet.net's <see cref="Ax25Listener"/> on top. It does no AX.25 of its own.
/// The commands are <see cref="AnswerAsync"/> (accept connections and run <see cref="AnswerBehaviour"/> on each) and <see cref="CallAsync"/> (connect, then talk or measure a transfer).
/// </summary>
internal sealed class Ax25Link : IAsyncDisposable
{
    private readonly ModemFramePort _port;
    private readonly OfdmFmStationHost _host;
    private readonly OfdmFmLinkTuning _tuning;
    private readonly LostBurstRecovery _recovery;
    private readonly StampedLog _log;
    private readonly Callsign _call;
    private readonly string _callText;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, RepeatCounter> _counters = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _said = new();
    private Ax25Listener? _listener;
    private Action<Ax25Session, DataLinkSignal>? _onSignal;
    private volatile bool _closing;
    private long _t1Expiries;
    private long _polls;

    /// <summary>For a test comparing a proposed tuning with this one; null uses <see cref="LinkTuner"/>.</summary>
    internal Func<LinkStateEvent?, Tuning>? TuningOverride
    {
        get => _tuning.TuningOverride;
        set => _tuning.TuningOverride = value;
    }

    /// <summary>The status display to tell of the data each way and the timer's expiries, or null for none.</summary>
    internal LiveView? Live { get; init; }

    /// <summary>How many T1 expiries the stack has reported on either session.</summary>
    internal long TimerExpiries => Interlocked.Read(ref _t1Expiries);

    /// <summary>How many polls the stack has transmitted, on either session.</summary>
    internal long Polls => Interlocked.Read(ref _polls);

    /// <param name="host">The station host, already given its identity.</param>
    /// <param name="call">This station's callsign, as the stack and the modem both spell it.</param>
    /// <param name="time">The clock the stack's timers and the transfer are timed on.</param>
    /// <param name="log">Where lines go.</param>
    public Ax25Link(OfdmFmStationHost host, string call, TimeProvider time, StampedLog log)
    {
        _log = log;
        _time = time;
        _callText = call;
        _call = Callsign.Parse(call);
        _host = host;

        // Before the port's own handler, so that the retry time of a burst is set before the report of that burst can complete the send the stack is awaiting, and a T1 armed on that completion reads it.
        _tuning = new OfdmFmLinkTuning(host);
        _tuning.Applied += (_, peer, tuning) =>
            Say($"Link to {peer}: window {tuning.K}, acknowledgement timer {tuning.T1V.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s");
        host.Transmitted += OnTransmitted;
        _port = ModemFramePort.Attach(host);
        Transport = new ModemAx25Transport(_port, host, time);
        Transport.Refused += reason =>
        {
            // A port that is being closed refuses whatever was still waiting for the air. That is the end of the run, not news about the link.
            if (!_closing)
            {
                Say($"Modem refused a frame: {reason}");
            }
        };
        _recovery = new LostBurstRecovery(_call, _port, Transport, Say);
        host.BurstNotDecoded += OnBurstNotDecoded;
    }

    /// <summary>Every line this link has written, as it was written (the log's own queue is written out later).</summary>
    internal IReadOnlyCollection<string> Said => _said;

    private void Say(string line)
    {
        _said.Enqueue(line);
        _log.Write(line);
    }

    /// <summary>The adapter, for a bench that waits for the stack to be at rest.</summary>
    internal ModemAx25Transport Transport { get; }

    /// <summary>How long <c>answer --once</c> and a call wait, after the session has ended, for what they still owe the channel (the reply to the other end's DISC) to go on air.</summary>
    internal static readonly TimeSpan ReplyGrace = TimeSpan.FromSeconds(10);

    /// <summary>How long a call that is asked to stop waits for the answer to its DISC before it gives up.</summary>
    /// <remarks>This is the tool's own deadline on the stack clock, not one of the stack's timers, so the link advisor's hold on T1, T3 and TM201 does not defer it.</remarks>
    internal static readonly TimeSpan DisconnectGrace = TimeSpan.FromSeconds(10);

    /// <summary>Starts the stack.</summary>
    public async Task StartAsync()
    {
        var listener = new Ax25Listener(WithoutListenerBurstNotDecoded.Wrap(Transport.ForStack()), LinkSettings.Options(_call, Configure), _time);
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
        object? redialled = null;

        void Connected(Ax25Session session, string peer)
        {
            _counters[peer] = new RepeatCounter(session.Context.IsExtended ? 128 : 8);
            _tuning.Attach(session);
            _recovery.Attach(session);
            _tuning.Retune(session);
            var behaviour = new AnswerBehaviour(
                _callText,
                bytes =>
                {
                    _tuning.Retune(session);
                    session.PostEvent(new DlDataRequest(bytes, Ax25Frame.PidNoLayer3));
                },
                () => session.PostEvent(new DlDisconnectRequest()),
                () => _counters.TryGetValue(peer, out RepeatCounter? counter) ? counter.Counts : (0, 0));
            behaviours[session] = behaviour;
            Say($"Connected from {peer}");
            behaviour.Connected();
        }

        _onSignal = (session, signal) =>
        {
            string peer = session.Context.Remote.ToString();
            switch (signal)
            {
                case DataLinkConnectIndication when redialled is null || !ReferenceEquals(session.CurrentTrigger, redialled):
                    Connected(session, peer);
                    break;
                case DataLinkDataIndication data:
                    if (behaviours.TryGetValue(session, out AnswerBehaviour? known))
                    {
                        known.Data(data.Info.Span);
                    }

                    break;
                case DataLinkDisconnectIndication or DataLinkDisconnectConfirm:
                    Say($"Disconnected from {peer}");
                    _tuning.Detach(session);
                    _recovery.Detach(session);
                    if (behaviours.TryRemove(session, out _))
                    {
                        ended.TrySetResult();
                    }

                    break;
                case DataLinkErrorIndication { Code: "F" }:
                    // The peer called again on a link that was up here: its program was killed and restarted, and never disconnected. The stack resets the link, and gives a connect indication as well only if it had frames
                    // unacknowledged (AX.25 2.2 figures C4.4 and C4.5). Without this the new caller gets no banner, and its --get takes the first line of the data for one.
                    redialled = session.CurrentTrigger;
                    Connected(session, peer);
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
    /// <paramref name="input"/> and prints each line that arrives, until the link goes or <paramref name="stop"/> is cancelled. At the end of the input it disconnects once the other end has acknowledged every line.
    /// </summary>
    /// <remarks>
    /// Stopped while connected, the call sends a DISC and waits for the answer for at most <see cref="DisconnectGrace"/>; the transmitter must still be running for that. Stopped while dialling, it gives up at once.
    /// <paramref name="atOnce"/> ends any of those waits straight away: the PTT has been released and nothing more can be sent.
    /// </remarks>
    /// <returns>0 when the link was made and what was asked for was done, else 1.</returns>
    public async Task<int> CallAsync(string to, int? get, TextReader? input, CancellationToken stop, CancellationToken atOnce = default)
    {
        Callsign remote = Callsign.Parse(to);
        // The continuation of this one runs where it is completed, inside the stack's own dispatch: what the call does next is then done before the stack gives control back, which a bench can rely on. Nothing there may block.
        var connected = new TaskCompletionSource();
        // Not this one: what follows it is the end of the run, which must not hold the stack's thread and lock.
        var closed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var measurement = get is { } wanted ? new GetMeasurement(wanted, _time) : null;
        var lines = new LineAssembler();
        int outcome = 1;
        bool askedStats = false;
        Ax25Session? link = null;
        TypedLines? typed = null;

        void Send(string text) => link!.PostEvent(new DlDataRequest(Encoding.ASCII.GetBytes(text), Ax25Frame.PidNoLayer3));
        void Disconnect() => link!.PostEvent(new DlDisconnectRequest());

        _onSignal = (session, signal) =>
        {
            switch (signal)
            {
                case DataLinkConnectConfirm:
                    if (measurement is null && input is not null && typed is null)
                    {
                        typed = new TypedLines(session, line => Say("> " + line));
                    }

                    link = session;
                    _counters[remote.ToString()] = new RepeatCounter(session.Context.IsExtended ? 128 : 8);
                    _tuning.Attach(session);
                    _recovery.Attach(session);
                    _tuning.Retune(session);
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
                        AllBytesDelivered?.Invoke();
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
                    _tuning.Detach(session);
                    _recovery.Detach(session);
                    closed.TrySetResult(null);
                    break;
                case DataLinkResetIndication when typed is not null:
                    typed.Discarded();
                    Say($"Link to {to} was reset: lines not yet delivered are lost");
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
        CancellationToken typingStopped = typingStop.Token;

        async Task TypeAsync()
        {
            while (await input!.ReadLineAsync(typingStopped).ConfigureAwait(false) is { } line)
            {
                // A line finished after the call has ended has nowhere to go: a blocked read takes no notice of the token.
                if (typingStopped.IsCancellationRequested)
                {
                    return;
                }

                typed!.Enter(line);
                Send(line + "\r");
            }

            if (!typingStopped.IsCancellationRequested)
            {
                // A DISC throws away what has not been acknowledged. If the other end has gone, the stack's own retries run out and end the link.
                typed!.WhenDelivered(() =>
                {
                    if (!typingStopped.IsCancellationRequested)
                    {
                        Disconnect();
                    }
                });
            }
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
                // On a thread of its own: this runs inside the stack's dispatch, under the session's lock, and Console.In blocks its caller until a line is entered, whatever its async methods say.
                // The session takes posts from any thread.
                typing = Task.Factory.StartNew(TypeAsync, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).Unwrap();
                Typing = typing;
            }

            if (await Task.WhenAny(closed.Task, stopped.Task).ConfigureAwait(false) != closed.Task)
            {
                // The grace is armed before the DISC goes out, so anything that sees the DISC out (a test's trace, the log) knows the
                // deadline it waits for is running. Armed after it, the DISC could be seen, and the stack's clock moved, before the
                // delay existed, and then nothing moves it again and the call never gives up.
                Task expired = ArmGrace(DisconnectGrace, atOnce, out CancellationTokenSource expiry);
                using (expiry)
                {
                    Disconnect();
                    if (!await WithinAsync(closed.Task, expired, expiry).ConfigureAwait(false))
                    {
                        Say($"No answer to the disconnect from {to}; stopping");
                        return 1;
                    }
                }
            }

            string? reason = await closed.Task.ConfigureAwait(false);

            // The caller of this stops the transmitter. When the other end disconnected, the UA it is waiting for has only just been queued.
            await SettledAsync(ReplyGrace, atOnce).ConfigureAwait(false);
            if (reason is not null)
            {
                Say($"Link to {to} lost: {reason}");
                return 1;
            }

            return measurement is null ? 0 : outcome;
        }
        finally
        {
            typed?.Dispose();

            // The input may be a terminal that is waiting for a key: it is told to stop and not waited for.
            await typingStop.CancelAsync().ConfigureAwait(false);
            _ = typing?.ContinueWith(ended => _ = ended.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            // The dial is not waited for: one that was stopped may still be polling, and how it ended has been read above.
        }
    }

    /// <summary>The loop that reads an interactive call's input, for a test; null until the link is up.</summary>
    internal Task? Typing { get; private set; }

    /// <summary>The delay a call waiting for the answer to its DISC runs down: <paramref name="grace"/> on the stack's clock, ended at once by <paramref name="atOnce"/>. Armed before the DISC is posted, so a DISC on the wire means this is running.</summary>
    private Task ArmGrace(TimeSpan grace, CancellationToken atOnce, out CancellationTokenSource expiry)
    {
        expiry = CancellationTokenSource.CreateLinkedTokenSource(atOnce);
        return Task.Delay(grace, _time, expiry.Token);
    }

    /// <summary>True if <paramref name="task"/> completes before <paramref name="expiry"/>, false when the grace runs out or <paramref name="cancellation"/> is cancelled first; the expiry is cancelled either way.</summary>
    private static async Task<bool> WithinAsync(Task task, Task expiry, CancellationTokenSource cancellation)
    {
        try
        {
            return await Task.WhenAny(task, expiry).ConfigureAwait(false) == task;
        }
        finally
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Waits until the stack is at rest and owes the channel nothing (<see cref="ModemAx25Transport.Idle"/>), for at most <paramref name="grace"/> on the stack's clock.</summary>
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
        LinkStateEvent? state = _tuning.LinkStateFor(peer);
        string rate(double? bps) => bps is { } b ? $"{PingSummary.Rate(b)} kbit/s" : "not known";
        return state is { } known
            ? $"Modem rates to {peer}: {rate(known.RateBitsPerSecond)} out, {rate(known.RecommendedRateBitsPerSecond)} back"
            : $"Modem rates to {peer}: not known";
    }

    /// <summary>The stack's counts of the I frames it sent to a peer and how many were repeats.</summary>
    internal (long Sent, long Repeated) CountsFor(string peer) => _counters.TryGetValue(peer, out RepeatCounter? counter) ? counter.Counts : (0, 0);

    /// <summary>The sessions the stack holds, for a test.</summary>
    internal IReadOnlyList<Ax25Session> Sessions => _listener?.ActiveSessions ?? [];

    /// <summary>T1 expiries this link's sessions have seen, for the bracket proof.</summary>
    internal long T1Expiries => Interlocked.Read(ref _t1Expiries);

    /// <summary>For the bracket proof: do not let LinkTuner set T1V; the bench sets it from each TransmittedEvent's upper reply wait.</summary>
    internal bool T1FromReplyWait
    {
        get => _tuning.T1FromReplyWait;
        set => _tuning.T1FromReplyWait = value;
    }

    /// <summary>Raised for each burst the station reports transmitted, after the retry time has been set from it. For the bracket proof.</summary>
    internal event Action<TransmittedEvent>? BurstTransmitted;

    /// <summary>Raised once, on the stack's thread, when the last byte of a measured transfer has been handed to the application. For the bracket proof.</summary>
    internal event Action? AllBytesDelivered;

    /// <summary>Raised for each frame the stack sends (true) or receives (false), with the parsed frame. For the bracket proof.</summary>
    internal event Action<bool, Ax25Frame>? FrameObserved;

    private void OnTransmitted(TransmittedEvent e)
    {
        // The tuning has already set this burst's retry time: its handler was subscribed before this one.
        _recovery.Transmitted(e.Address);
        BurstTransmitted?.Invoke(e);
    }

    private void OnBurstNotDecoded(BurstNotDecodedEvent e) => _recovery.NotDecoded(e.Address);

    /// <summary>Raised on the stack's thread for each T1 expiry, before the stack acts on it. For the bracket proof.</summary>
    internal event Action? T1Expired;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _closing = true;
        if (_listener is not null)
        {
            await _listener.DisposeAsync().ConfigureAwait(false);
        }

        _host.Transmitted -= OnTransmitted;
        _host.BurstNotDecoded -= OnBurstNotDecoded;
        _recovery.Dispose();
        _tuning.Dispose();
        await Transport.DisposeAsync().ConfigureAwait(false);
        _port.Dispose();
    }

    private void Configure(Ax25Session session)
    {
        session.DataLinkSignalEmitted += (_, signal) =>
        {
            if (signal is DataLinkDataIndication data)
            {
                Live?.DataReceived(data.Info.Length);
            }

            _onSignal?.Invoke(session, signal);
        };
        session.TransitionFired += (_, _) =>
        {
            if (session.CurrentTrigger is T1Expiry)
            {
                Interlocked.Increment(ref _t1Expiries);
                Live?.Retry();
                T1Expired?.Invoke();
                LogTimerExpiry(session);
            }
        };
    }

    /// <summary>The T1 expiry and the retry count, with the modem's path state at that moment (packet-net/pdn-soundmodem#1016, for #1009).</summary>
    private void LogTimerExpiry(Ax25Session session)
    {
        T1ExpiryFacts facts = _tuning.ExpiryFactsFor(session);
        string state = facts.PathState switch
        {
            LinkPathState.Up => "up",
            LinkPathState.BeingQueried => "being queried",
            LinkPathState.Gone => "gone",
            _ => "unknown",
        };

        Say($"Link to {session.Context.Remote}: T1 expiry, retry {facts.Retry} of {facts.Retries}, path {state}");
    }

    /// <summary>For a test or a detail trace: every frame the stack sends or receives, in a few words.</summary>
    internal Action<string>? FrameTrace { get; set; }

    private void OnFrameTraced(object? sender, Ax25FrameEventArgs e)
    {
        _recovery.Observe(e.Direction == FrameDirection.Transmitted, e.Frame);
        FrameObserved?.Invoke(e.Direction == FrameDirection.Transmitted, e.Frame);
        if (e.Direction == FrameDirection.Transmitted && e.Frame.IsCommand && e.Frame.PollFinal)
        {
            Interlocked.Increment(ref _polls);
        }

        FrameTrace?.Invoke($"{(e.Direction == FrameDirection.Transmitted ? "tx" : "rx")} {e.Frame.FrameType} {e.Frame.Source.Callsign}>{e.Frame.Destination.Callsign} ns={e.Frame.Ns} nr={e.Frame.Nr} pf={e.Frame.PollFinal} cmd={e.Frame.IsCommand} info={e.Frame.Info.Length}");
        if (e.Direction == FrameDirection.Transmitted && e.Frame.FrameType == Ax25FrameType.I)
        {
            string peer = e.Frame.Destination.Callsign.ToString();
            if (_counters.TryGetValue(peer, out RepeatCounter? counter)
                && counter.Sent(Convert.ToInt32((object?)e.Frame.Ns ?? 0, CultureInfo.InvariantCulture)))
            {
                Live?.DataSent(e.Frame.Info.Length);
            }
        }
    }

    /// <summary>
    /// Follows the lines entered in a call through the stack: tells <paramref name="sent"/> of each when the stack has sent the last of it, and says when everything has been acknowledged.
    /// The stack queues without limit and sends a window at a time, so a line entered may be a long way from sent.
    /// </summary>
    private sealed class TypedLines : IDisposable
    {
        private readonly Ax25Session _session;
        private readonly Action<string> _sent;
        private readonly ConcurrentQueue<string> _entered = new();

        // The rest is only touched under the session's lock: its transitions and signals are raised inside it.
        private readonly Queue<long> _lineEnds = new();
        private long _queued;
        private Action? _delivered;

        public TypedLines(Ax25Session session, Action<string> sent)
        {
            _session = session;
            _sent = sent;
            session.TransitionFired += OnTransition;
        }

        /// <summary>A line is about to be posted to the session with a carriage return after it. From the one thread that posts them.</summary>
        public void Enter(string line) => _entered.Enqueue(line);

        /// <summary>Runs <paramref name="delivered"/> once, when everything posted has been acknowledged: at once if it has been.</summary>
        public void WhenDelivered(Action delivered)
        {
            Volatile.Write(ref _delivered, delivered);
            Check();
        }

        /// <summary>The stack has thrown away what it had queued.</summary>
        public void Discarded()
        {
            for (; _lineEnds.Count > 0; _lineEnds.Dequeue())
            {
                _entered.TryDequeue(out _);
            }
        }

        public void Dispose() => _session.TransitionFired -= OnTransition;

        private void OnTransition(object? sender, TransitionSpec transition)
        {
            if (_session.CurrentTrigger is DlDataRequest request)
            {
                // A long line is posted as several requests; the last of them ends in the carriage return.
                _queued++;
                if (request.Data.Span is [.., (byte)'\r'])
                {
                    _lineEnds.Enqueue(_queued);
                }
            }

            // In any other state the queue has been thrown away, or is waiting for the link to come back.
            if (_session.CurrentState is "Connected" or "TimerRecovery")
            {
                long gone = _queued - _session.Context.IFrameQueue.Count;
                while (_lineEnds.TryPeek(out long end) && end <= gone)
                {
                    _lineEnds.Dequeue();
                    if (_entered.TryDequeue(out string? line))
                    {
                        _sent(line);
                    }
                }
            }

            Check();
        }

        private void Check()
        {
            if (Volatile.Read(ref _delivered) is not null && _session.AllSentDataAcknowledged)
            {
                Interlocked.Exchange(ref _delivered, null)?.Invoke();
            }
        }
    }
}
