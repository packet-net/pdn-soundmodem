using System.Collections.Concurrent;
using M0LTE.OfdmFm;
using Packet.Ax25;
using Packet.Ax25.Session;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>The retry count, the retry limit and the modem's path state at a T1 expiry, for a host to write its own line.</summary>
/// <param name="Retry">The session's retry counter, <see cref="Ax25SessionContext.RC"/>.</param>
/// <param name="Retries">The session's retry limit, <see cref="Ax25SessionContext.N2"/>, which is the session's own figure and not a host setting.</param>
/// <param name="PathState">The modem's path state to the peer, or null when nothing is known.</param>
public readonly record struct T1ExpiryFacts(int Retry, int Retries, LinkPathState? PathState);

/// <summary>
/// Applies what the modem says about the link to a peer to that peer's <see cref="Ax25Session"/>: the window from <see cref="LinkTuner.Compute(LinkStateEvent)"/> and the acknowledgement timer from
/// the last burst's own upper reply wait (<see cref="TransmittedEvent.ReplyWaitUpperSeconds"/>). One instance serves every session on one <see cref="OfdmFmStationHost"/>; a session is attached when its
/// link is made and detached when it ends. A link is identified by its local and remote address, so two sessions to the same peer from different local calls are tuned independently.
/// </summary>
/// <remarks>
/// <para><b>What it holds.</b> The latest <see cref="LinkStateEvent"/> per peer address, the session attached to each local and remote pair, the last tuning applied to each pair, and the per-burst timer the
/// last <see cref="OfdmFmStationHost.Transmitted"/> gave a link. A link-state update must not shorten the timer for a burst that has just gone: the next burst's own figure replaces it. A
/// <see cref="TransmittedEvent"/> names the peer and not the local identity, so its timer is given to every attached session to that peer; the next burst replaces it. The constructor takes one copy of the
/// host's link list to seed that per-peer state, so the tuning must be made outside a host event; after it is made, no handler and no public member calls the host.</para>
/// <para><b>The rule.</b> <see cref="OfdmFmStationHost.LinkState"/> and <see cref="OfdmFmStationHost.Transmitted"/> are raised on the host's threads, the first inside the host's lock. The handlers here only
/// copy the event's own figures and never call the host. <see cref="Applied"/> is raised where the change was made, so a handler of it is inside that lock when a link state caused the change: it must not call
/// the host either.</para>
/// <para><b>Order.</b> Make this before <see cref="OfdmFmFramePort.Attach"/> and before the <see cref="OfdmFmAx25Transport"/>, so the timer for a burst is set before the port's report of that burst completes
/// the send the stack is awaiting. The stack's acknowledgement timer armed on that completion then reads it.</para>
/// </remarks>
public sealed class OfdmFmLinkTuning : IDisposable
{
    private readonly OfdmFmStationHost _host;
    private readonly ConcurrentDictionary<uint, LinkStateEvent> _latest = new();
    private readonly ConcurrentDictionary<LinkKey, Ax25Session> _linked = new();
    private readonly ConcurrentDictionary<LinkKey, Tuning> _applied = new();
    private readonly Dictionary<LinkKey, TimeSpan> _perBurst = [];
    private readonly Lock _timerGate = new();
    private bool _disposed;

    /// <param name="host">The station whose link state and transmissions this follows.</param>
    /// <remarks>Make it outside a host event: the constructor takes the host's link list once, so a tuning made after the station has learned a peer tunes the first session to it without waiting for a
    /// fresh link state. After the constructor, no handler and no public member calls the host.</remarks>
    public OfdmFmLinkTuning(OfdmFmStationHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        host.LinkState += OnLinkState;
        host.Transmitted += OnTransmitted;

        // One copy of what the host already knows, taken here and not from a handler: a tuning made after the station has learned a peer must tune the first session to it, not wait for the next link state.
        // TryAdd, so a link state raised while this runs is not overwritten by the older copy.
        foreach (LinkStateEvent state in host.Snapshot())
        {
            if (HasKey(state.Address))
            {
                _latest.TryAdd(state.Address.Key, state);
            }
        }
    }

    /// <summary>Raised when the tuning a link is using changes, with the link's local and remote <c>CALL-SSID</c> text and the window and timer now set. It is raised where the change was made, so a
    /// handler is inside the host's lock when a link state caused the change, and must not call the host.</summary>
    public event Action<string, string, Tuning>? Applied;

    /// <summary>For a test comparing a proposed tuning with this one; null uses <see cref="LinkTuner"/>. The tool's bench sets it through its own link; it never calls the host.</summary>
    internal Func<LinkStateEvent?, Tuning>? TuningOverride { get; set; }

    /// <summary>For a test putting two timer rules through the same bench: the rule that turns an upper reply wait and the rate back into T1V, in place of <see cref="LinkTuner.Timer"/>. The tool's bench sets it; it never calls the host.</summary>
    internal Func<double, double, TimeSpan>? TimerRule { get; set; }

    /// <summary>For the bracket proof: do not let <see cref="LinkTuner"/> set T1V; the caller sets it from each burst's upper reply wait instead. The tool's bench sets it; it never calls the host.</summary>
    internal bool T1FromReplyWait { get; set; }

    /// <summary>Links <paramref name="session"/> to its local and remote address, so link-state and burst reports reach it until <see cref="Detach"/>. The session is not tuned by this: call
    /// <see cref="Retune"/> after attaching. Takes the host's lock through no call of its own; it never calls the host. Throws <see cref="ObjectDisposedException"/> once the tuning is disposed.</summary>
    public void Attach(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _linked[LinkKey.Of(session)] = session;
    }

    /// <summary>Unlinks <paramref name="session"/> and forgets its last burst's timer and its applied tuning, so a session that has gone is not retuned and a later reconnect raises
    /// <see cref="Applied"/> again. It never calls the host.</summary>
    public void Detach(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        LinkKey key = LinkKey.Of(session);
        if (_linked.TryGetValue(key, out Ax25Session? current) && ReferenceEquals(current, session))
        {
            _linked.TryRemove(key, out _);
        }

        ForgetBurst(key);
        _applied.TryRemove(key, out _);
    }

    /// <summary>Sets the link's window and acknowledgement timer from what the modem says now. From the stack's own thread, never from inside a host event. It reads this tuning's own copy of the link
    /// state and never calls the host.</summary>
    public void Retune(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Apply(session, _latest.TryGetValue(LinkKey.Of(session).Remote, out LinkStateEvent known) ? known : null);
    }

    /// <summary>Sets the link's window and acknowledgement timer from <paramref name="state"/>, or to first contact when it is null. It writes the session's context and never calls the host; from the
    /// stack's own thread, never from inside a host event.</summary>
    public void Apply(Ax25Session session, LinkStateEvent? state)
    {
        ArgumentNullException.ThrowIfNull(session);
        Tuning tuning = TuningOverride?.Invoke(state)
            ?? (state is { } known ? LinkTuner.Compute(LinkView.From(known), TimerRule) : LinkTuner.Compute(new LinkView(false, null, null, 0, null)));
        LinkKey key = LinkKey.Of(session);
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
            Applied?.Invoke(session.Context.Local.ToString(), session.Context.Remote.ToString(), effective);
        }
    }

    /// <summary>What the modem last said about the link to <paramref name="peer"/> (its <c>CALL-SSID</c> text), or null when nothing is known. It reads this tuning's own copy and never calls the
    /// host, so it may be used by a handler inside the host's lock.</summary>
    public LinkStateEvent? LinkStateFor(string peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return _latest.TryGetValue(LinkAddress.FromAscii(peer).Key, out LinkStateEvent known) ? known : null;
    }

    /// <summary>The window and timer last applied to the link from <paramref name="local"/> to <paramref name="remote"/> (<c>CALL-SSID</c> text each), or null when that link is not attached. It reads
    /// this tuning's own state and never calls the host.</summary>
    public Tuning? TuningFor(string local, string remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        var key = new LinkKey(LinkAddress.FromAscii(local).Key, LinkAddress.FromAscii(remote).Key);
        return _applied.TryGetValue(key, out Tuning tuning) ? tuning : null;
    }

    /// <summary>The facts a host writes its own T1 expiry line from: the session's retry count and limit and the modem's path state to its peer. It reads this tuning's own state and never calls the
    /// host, so it may be used by a handler inside the host's lock.</summary>
    public T1ExpiryFacts ExpiryFactsFor(Ax25Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        LinkPathState? path = _latest.TryGetValue(LinkKey.Of(session).Remote, out LinkStateEvent known) ? known.PathState : null;
        return new T1ExpiryFacts(session.Context.RC, session.Context.N2, path);
    }

    /// <summary>Unsubscribes from the host. Call it from outside a host event, and not again after this returns.</summary>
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

    private void ForgetBurst(LinkKey key)
    {
        lock (_timerGate)
        {
            _perBurst.Remove(key);
        }
    }

    private void OnLinkState(LinkStateEvent state)
    {
        // Raised inside the host's lock: no call back into the host, only the event's own figures.
        if (!HasKey(state.Address))
        {
            return;
        }

        _latest[state.Address.Key] = state;
        foreach (KeyValuePair<LinkKey, Ax25Session> link in _linked)
        {
            if (link.Key.Remote == state.Address.Key)
            {
                Apply(link.Value, state);
            }
        }
    }

    private void OnTransmitted(TransmittedEvent e)
    {
        // A burst to everyone (a beacon, NODES, an unproto frame) belongs to no link, and Everyone
        // has no key: a throw here is inside the host's lock on the receive thread.
        if (!HasKey(e.Address))
        {
            return;
        }

        if (T1FromReplyWait)
        {
            SetT1FromReplyWait(e);
        }
        else
        {
            SetT1FromBurst(e);
        }
    }

    /// <summary>The burst that just went: its own upper reply wait is the one the stack's timer should wait for, not the full-burst figure in the link state. The event names the peer, not the local
    /// identity, so every attached session to that peer gets the figure.</summary>
    private void SetT1FromBurst(TransmittedEvent e)
    {
        if (TuningOverride is not null)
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

        TimeSpan t1 = TimerRule is { } rule ? rule(e.ReplyWaitUpperSeconds, backRate) : LinkTuner.Timer(e.ReplyWaitUpperSeconds);
        lock (_timerGate)
        {
            foreach (KeyValuePair<LinkKey, Ax25Session> link in _linked)
            {
                if (link.Key.Remote == e.Address.Key)
                {
                    _perBurst[link.Key] = t1;
                    link.Value.Context.T1V = t1;
                    link.Value.Context.Srt = t1 / 2;
                }
            }
        }
    }

    /// <summary>For the bracket proof: gives every session to the peer the retry time the library says this burst's reply should take.</summary>
    private void SetT1FromReplyWait(TransmittedEvent e)
    {
        if (e.Address.IsEveryone)
        {
            return;
        }

        TimeSpan t1 = TimeSpan.FromSeconds(e.ReplyWaitUpperSeconds);
        foreach (KeyValuePair<LinkKey, Ax25Session> link in _linked)
        {
            if (link.Key.Remote == e.Address.Key)
            {
                link.Value.Context.T1V = t1;
                link.Value.Context.Srt = t1 / 2;
            }
        }
    }

    /// <summary>Everyone and the empty address name no link and have no key.</summary>
    private static bool HasKey(LinkAddress address) => !address.IsEveryone && !address.IsEmpty;

    private readonly record struct LinkKey(uint Local, uint Remote)
    {
        public static LinkKey Of(Ax25Session session) => new(
            LinkAddress.FromAscii(session.Context.Local.ToString()).Key,
            LinkAddress.FromAscii(session.Context.Remote.ToString()).Key);
    }
}
