using System.Collections.Concurrent;
using M0LTE.OfdmFm;
using Packet.Ax25;
using Packet.Ax25.Session;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>
/// Applies what the modem says about the link to a peer to that peer's <see cref="Ax25Session"/>: the window from <see cref="LinkTuner.Compute(LinkStateEvent)"/> and the acknowledgement timer from
/// the last burst's own upper reply wait (<see cref="TransmittedEvent.ReplyWaitUpperSeconds"/>). One instance serves every session on one <see cref="OfdmFmStationHost"/>; a session is attached when its
/// link is made and detached when it ends.
/// </summary>
/// <remarks>
/// <para><b>What it holds.</b> The latest <see cref="LinkStateEvent"/> per peer address, the session attached to each address, the last tuning applied to each, and the per-burst timer the last
/// <see cref="OfdmFmStationHost.Transmitted"/> gave a link. A link-state update must not shorten the timer for a burst that has just gone: the next burst's own figure replaces it.</para>
/// <para><b>The rule.</b> <see cref="OfdmFmStationHost.LinkState"/> and <see cref="OfdmFmStationHost.Transmitted"/> are raised on the host's threads, the first inside the host's lock. The handlers here only
/// copy the event's own figures and never call the host. <see cref="Applied"/> is raised where the change was made, so a handler of it is inside that lock when a link state caused the change: it must not call
/// the host either.</para>
/// <para><b>Order.</b> Make this before the <see cref="OfdmFmAx25Transport"/> or any other listener of the host's transmissions, so the timer for a burst is set before the report of that burst completes the
/// send the stack is awaiting. The stack's acknowledgement timer armed on that completion then reads it.</para>
/// </remarks>
public sealed class OfdmFmLinkTuning : IDisposable
{
    private readonly OfdmFmStationHost _host;
    private readonly ConcurrentDictionary<uint, LinkStateEvent> _latest = new();
    private readonly ConcurrentDictionary<uint, Ax25Session> _linked = new();
    private readonly ConcurrentDictionary<uint, Tuning> _applied = new();
    private readonly Dictionary<uint, TimeSpan> _perBurst = [];
    private readonly Lock _timerGate = new();
    private bool _disposed;

    /// <param name="host">The station whose link state and transmissions this follows.</param>
    public OfdmFmLinkTuning(OfdmFmStationHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        host.LinkState += OnLinkState;
        host.Transmitted += OnTransmitted;
    }

    /// <summary>Raised when the tuning a peer's session is using changes, with the peer's <c>CALL-SSID</c> text and the window and timer now set.</summary>
    public event Action<string, Tuning>? Applied;

    /// <summary>For a test comparing a proposed tuning with this one; null uses <see cref="LinkTuner"/>.</summary>
    public Func<LinkStateEvent?, Tuning>? TuningOverride { get; set; }

    /// <summary>For the bracket proof: do not let <see cref="LinkTuner"/> set T1V; the caller sets it from each burst's upper reply wait instead.</summary>
    public bool T1FromReplyWait { get; set; }

    /// <summary>Links <paramref name="session"/> to its peer's address, so link-state and burst reports reach it until <see cref="Detach"/>. The session is not tuned by this: call <see cref="Retune"/> after attaching.</summary>
    public void Attach(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _linked[KeyOf(session)] = session;
    }

    /// <summary>The link has gone: its session and its last burst's timer are not kept for a later session with the same peer.</summary>
    public void Detach(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        uint key = KeyOf(session);
        if (_linked.TryGetValue(key, out Ax25Session? current) && ReferenceEquals(current, session))
        {
            _linked.TryRemove(key, out _);
        }

        ForgetBurst(key);
    }

    /// <summary>Sets the link's window and acknowledgement timer from what the modem says now. From the stack's own thread, never from inside a host event.</summary>
    public void Retune(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        uint key = KeyOf(session);
        Apply(session, ViewOf(key, fromEvent: null));
    }

    /// <summary>Sets the link's window and acknowledgement timer from <paramref name="state"/>, or to first contact when it is null.</summary>
    public void Apply(Ax25Session session, LinkStateEvent? state)
    {
        ArgumentNullException.ThrowIfNull(session);
        Tuning tuning = TuningOverride?.Invoke(state)
            ?? (state is { } known ? LinkTuner.Compute(known) : LinkTuner.Compute(new LinkView(false, null, null, 0, null)));
        uint key = KeyOf(session);
        TimeSpan timer = tuning.T1V;
        lock (_timerGate)
        {
            // A link-state update must not shorten the timer for a burst that has just gone; the next burst's figure replaces it.
            if (!T1FromReplyWait && TuningOverride is null && _perBurst.TryGetValue(key, out TimeSpan perBurst) && perBurst > timer)
            {
                timer = perBurst;
            }

            session.Context.K = tuning.K;
            if (!T1FromReplyWait)
            {
                session.Context.T1V = timer;
                session.Context.Srt = timer / 2;
            }
        }

        var effective = new Tuning(tuning.K, timer);
        if (!_applied.TryGetValue(key, out Tuning before) || before != effective)
        {
            _applied[key] = effective;
            Applied?.Invoke(session.Context.Remote.ToString(), effective);
        }
    }

    /// <summary>The link has gone: its last burst's timer must not be kept for a later session with the same peer.</summary>
    public void ForgetBurst(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ForgetBurst(KeyOf(session));
    }

    /// <summary>What the modem says about the link to <paramref name="peer"/> (its <c>CALL-SSID</c> text), or null when nothing is known.</summary>
    public LinkStateEvent? RatesFor(string peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return ViewOf(LinkAddress.FromAscii(peer).Key, fromEvent: null);
    }

    /// <summary>The line for a T1 expiry on an attached session: the retry count and the modem's path state at that moment.</summary>
    public string TimerExpiryLine(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        uint key = KeyOf(session);
        LinkPathState? path = ViewOf(key, fromEvent: null)?.PathState;
        string state = path switch
        {
            LinkPathState.Up => "up",
            LinkPathState.BeingQueried => "being queried",
            LinkPathState.Gone => "gone",
            _ => "unknown",
        };

        return $"Link to {session.Context.Remote}: T1 expiry, retry {session.Context.RC} of {session.Context.N2}, path {state}";
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.LinkState -= OnLinkState;
        _host.Transmitted -= OnTransmitted;
    }

    private static uint KeyOf(Ax25Session session) => LinkAddress.FromAscii(session.Context.Remote.ToString()).Key;

    private void ForgetBurst(uint key)
    {
        lock (_timerGate)
        {
            _perBurst.Remove(key);
        }
    }

    private void OnLinkState(LinkStateEvent state)
    {
        // Raised inside the host's lock: no call back into the host, only the event's own figures.
        _latest[state.Address.Key] = state;
        if (_linked.TryGetValue(state.Address.Key, out Ax25Session? session))
        {
            Apply(session, state);
        }
    }

    private void OnTransmitted(TransmittedEvent e)
    {
        if (T1FromReplyWait)
        {
            SetT1FromReplyWait(e);
        }
        else
        {
            SetT1FromBurst(e);
        }
    }

    /// <summary>The burst that just went: its own upper reply wait is the one the stack's timer should wait for, not the full-burst figure in the link state.</summary>
    private void SetT1FromBurst(TransmittedEvent e)
    {
        if (TuningOverride is not null)
        {
            return;
        }

        if (!_linked.TryGetValue(e.Address.Key, out Ax25Session? session))
        {
            return;
        }

        // The first-contact timer stands until the link is located and both rates are known.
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

    /// <summary>For the bracket proof: gives the session to the peer the retry time the library says this burst's reply should take.</summary>
    private void SetT1FromReplyWait(TransmittedEvent e)
    {
        if (e.Address.IsEveryone || !_linked.TryGetValue(e.Address.Key, out Ax25Session? session))
        {
            return;
        }

        TimeSpan t1 = TimeSpan.FromSeconds(e.ReplyWaitUpperSeconds);
        session.Context.T1V = t1;
        session.Context.Srt = t1 / 2;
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
}
