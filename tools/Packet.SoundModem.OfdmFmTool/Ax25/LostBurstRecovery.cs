using System.Collections.Concurrent;
using M0LTE.OfdmFm;
using Packet.Ax25;
using Packet.Ax25.ModemHost;
using Packet.Ax25.Session;
using Packet.Core;
using Packet.ModemHost;

namespace Packet.SoundModem.OfdmFmTool.Ax25;

/// <summary>
/// What a connected link does when the peer's modem says it could not decode this station's last burst (<see cref="BurstNotDecodedEvent"/>, M0LTE.OfdmFm#214). Without it the stack knows nothing of the loss until its
/// acknowledgement timer runs out, 13 s or more at the rates a handheld gets.
/// </summary>
/// <remarks>
/// <para><b>What is sent again.</b> The I frames not yet acknowledged, as after a REJ from the peer asking for the oldest of them; unless more of the window is still waiting for the air, for that goes next, the peer finds it
/// out of sequence, and its own REJ or SREJ asks for what is missing. With an enquiry (a poll) unanswered, the enquiry instead: its answer says what the peer has.
/// With nothing of ours outstanding, the last acknowledgement, brought up to the present N(R) and with its P/F bit kept, since only an answer with F set ends a peer's wait for one. The UA to a call that the peer has not
/// been heard from since goes again too.</para>
/// <para><b>The retry count</b> is not touched: the peer is there and said so. A path on which reports get through and nothing else does would then go on for ever, so after as many repeats as the link has retries with
/// nothing new acknowledged either way, the rest is left to the stack's own timer and its limit.</para>
/// <para><b>The acknowledgement timer.</b> The stack restarts it for the I frames, from the moment they have gone. A repeated enquiry leaves it running from when the first copy went. If it had run out in the moment before, its
/// enquiry is what is found unanswered here, and the transport does not send a second copy of a frame still waiting for the air, so nothing goes twice.</para>
/// <para><b>When.</b> The modem raises the event inside its lock, before it hands up what the burst that brought the news carried. So the event only makes a note, and the note is acted on when that burst has been through the
/// stack (<see cref="ModemAx25Transport.BurstFinished"/>), on the stack's own thread: an acknowledgement in the same burst is then already counted.</para>
/// </remarks>
internal sealed class LostBurstRecovery : IDisposable
{
    private readonly Callsign _call;
    private readonly ModemFramePort _port;
    private readonly ModemAx25Transport _transport;
    private readonly Action<string> _say;
    private readonly ConcurrentDictionary<uint, Link> _links = new();

    /// <param name="call">This station's callsign.</param>
    /// <param name="port">Tells whether data is still waiting for the air.</param>
    /// <param name="transport">Tells when a burst has been through the stack, and sends the frames repeated here.</param>
    /// <param name="say">Where a line for the operator goes.</param>
    public LostBurstRecovery(Callsign call, ModemFramePort port, ModemAx25Transport transport, Action<string> say)
    {
        _call = call;
        _port = port;
        _transport = transport;
        _say = say;
        transport.BurstFinished += OnBurstFinished;
    }

    /// <summary>Follows a link that has just been made. On the stack's thread.</summary>
    public void Attach(Ax25Session session)
    {
        uint key = KeyOf(session.Context.Remote);
        Link link = _links.GetOrAdd(key, _ => new Link());
        Release(link);
        link.Repeats = 0;
        link.Session = session;
        session.DataLinkSignalEmitted += OnSignal;
    }

    /// <summary>The link has ended.</summary>
    public void Detach(Ax25Session session)
    {
        uint key = KeyOf(session.Context.Remote);
        if (_links.TryGetValue(key, out Link? link) && ReferenceEquals(link.Session, session))
        {
            Release(link);
            _links.TryRemove(key, out _);
        }
    }

    private void Release(Link link)
    {
        if (link.Session is { } before)
        {
            before.DataLinkSignalEmitted -= OnSignal;
            link.Session = null;
        }
    }

    /// <summary>A frame the stack sent or received. On the stack's thread, as it happens.</summary>
    public void Observe(bool sent, Ax25Frame frame)
    {
        if (!sent)
        {
            // Every frame heard comes here, those between other stations too.
            if (frame.Destination.Callsign.Equals(_call) && _links.TryGetValue(KeyOf(frame.Source.Callsign), out Link? heard))
            {
                heard.Answer = null;
                if (!frame.IsCommand && frame.PollFinal)
                {
                    heard.Enquiry = null;
                }
            }

            return;
        }

        // Kept from before the link is made: the UA that answers a call goes before the stack says the link is up.
        Link link = _links.GetOrAdd(KeyOf(frame.Destination.Callsign), _ => new Link());
        if (frame.FrameType == Ax25FrameType.Ua)
        {
            link.Answer = frame;
            link.Enquiry = null;
            link.Supervisory = null;
        }
        else if (frame.FrameType.IsSupervisory())
        {
            link.Supervisory = frame;
            if (frame.IsCommand && frame.PollFinal)
            {
                link.Enquiry = frame;
            }
        }
    }

    /// <summary>The modem says the peer could not decode the last burst sent to it. Inside the modem's lock.</summary>
    public void NotDecoded(LinkAddress peer)
    {
        if (Known(peer) is { } link)
        {
            link.Lost = true;
        }
    }

    /// <summary>A burst to the peer has gone since, so what was said about the one before it no longer matters: a loss of this one will be reported in its turn. Inside the modem's lock.</summary>
    public void Transmitted(LinkAddress peer)
    {
        if (Known(peer) is { } link)
        {
            link.Lost = false;
        }
    }

    private Link? Known(LinkAddress peer) => !peer.IsEveryone && !peer.IsEmpty && _links.TryGetValue(peer.Key, out Link? link) ? link : null;

    private void OnBurstFinished(Packet.Ax25.Transport.LinkBurstFinished burst)
    {
        foreach (Link link in _links.Values)
        {
            if (link.Lost)
            {
                link.Lost = false;

                // A signal's handlers run under the session's own lock, so what is decided there is still true when it is acted on: an N(R) read outside it could be behind V(A) by then, which resets the link.
                link.Session?.RaiseDataLinkSignal(new BurstLost());
            }
        }
    }

    private void OnSignal(object? sender, DataLinkSignal signal)
    {
        if (signal is BurstLost && sender is Ax25Session session && _links.TryGetValue(KeyOf(session.Context.Remote), out Link? link) && ReferenceEquals(link.Session, session))
        {
            Recover(session, link);
        }
    }

    private void Recover(Ax25Session session, Link link)
    {
        Ax25SessionContext context = session.Context;
        if (session.CurrentState is not ("Connected" or "TimerRecovery"))
        {
            return;
        }

        if (link.Repeats == 0 || link.Progress != (context.VA, context.VR))
        {
            link.Repeats = 0;
            link.Progress = (context.VA, context.VR);
        }

        if (++link.Repeats > context.N2)
        {
            return;
        }

        if (link.Answer is { } answer)
        {
            Repeat(context, "answer to the call", answer);
        }
        else if (link.Enquiry is { } enquiry)
        {
            Repeat(context, "enquiry", Current(enquiry, context));
        }
        else if (context.VA != context.VS)
        {
            if (!context.PeerReceiverBusy && _port.OrdinaryWaiting == 0)
            {
                _say($"Link to {context.Remote}: data not decoded, sending it again");
                session.PostEvent(new RejReceived(Ax25Frame.Rej(context.Local, context.Remote, context.VA, isCommand: false, pollFinal: false, extended: context.IsExtended)));
            }
        }
        else if (link.Supervisory is { } acknowledgement && !context.AcknowledgePending)
        {
            Repeat(context, "acknowledgement", Current(acknowledgement, context));
        }
    }

    private void Repeat(Ax25SessionContext context, string what, Ax25Frame frame)
    {
        _say($"Link to {context.Remote}: {what} not decoded, sending it again");

        // The stack marks its modulo 128 frames in the address, and reading a frame back loses the mark. Put back, the bytes equal those of a copy still waiting for the air, which is how the transport knows it.
        _ = _transport.SendAsync((context.IsExtended ? frame.WithExtendedLinkMark() : frame).ToBytes());
    }

    private static Ax25Frame Current(Ax25Frame frame, Ax25SessionContext context) =>
        frame.Nr == context.VR ? frame : Ax25Frame.Rr(context.Remote, context.Local, context.VR, frame.IsCommand, frame.PollFinal, extended: context.IsExtended);

    private static uint KeyOf(Callsign call) => LinkAddress.FromAscii(call.ToString()).Key;

    /// <inheritdoc />
    public void Dispose() => _transport.BurstFinished -= OnBurstFinished;

    private sealed record BurstLost() : DataLinkSignal("burst not decoded");

    private sealed class Link
    {
        public volatile Ax25Session? Session;

        /// <summary>The last burst to the peer was not decoded, and nothing has been done about it.</summary>
        public volatile bool Lost;

        /// <summary>The UA sent, until the peer is heard.</summary>
        public Ax25Frame? Answer;

        /// <summary>The enquiry sent, until it is answered.</summary>
        public Ax25Frame? Enquiry;

        /// <summary>The last supervisory frame sent on the link.</summary>
        public Ax25Frame? Supervisory;

        /// <summary>Losses acted on with <see cref="Progress"/> as it is.</summary>
        public int Repeats;

        public (byte Acknowledged, byte Received) Progress;
    }
}
