using Packet.Ax25.Transport;

namespace Packet.SoundModem.OfdmFmTool.Ax25;

/// <summary>
/// Packet.Ax25 0.59's listener acts on BurstNotDecoded itself (runs T1 out at once for lost
/// data, resends a lost RR); this tool's <see cref="LostBurstRecovery"/> handles the same report
/// more fully and deliberately does not count a repeat as a retry, so hide only that event from
/// the listener and leave every other advisor facet in place.
/// </summary>
internal static class WithoutListenerBurstNotDecoded
{
    public static IAx25Transport Wrap(IAx25Transport transport) =>
        (transport is ITxCompletionTransport, transport is ILinkAdvisor) switch
        {
            (true, true) => new Both(transport, (ITxCompletionTransport)transport, (ILinkAdvisor)transport),
            (false, true) => new AdvisorOnly(transport, (ILinkAdvisor)transport),
            _ => transport,
        };

    private sealed class Both(IAx25Transport inner, ITxCompletionTransport completion, ILinkAdvisor advisor)
        : IAx25Transport, ITxCompletionTransport, ILinkAdvisor
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) =>
            inner.SendAsync(ax25, cancellationToken);

        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default) =>
            inner.ReceiveAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public Task<TxCompletion> SendAwaitingCompletionAsync(
            ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            completion.SendAwaitingCompletionAsync(ax25, timeout, cancellationToken);

        public bool Busy => advisor.Busy;

        public event Action? BusyChanged
        {
            add => advisor.BusyChanged += value;
            remove => advisor.BusyChanged -= value;
        }

        public event Action<LinkBurstFinished>? BurstFinished
        {
            add => advisor.BurstFinished += value;
            remove => advisor.BurstFinished -= value;
        }

        public event Action<LinkAdvice>? AdviceChanged
        {
            add => advisor.AdviceChanged += value;
            remove => advisor.AdviceChanged -= value;
        }

        public LinkAdvice? AdviceFor(string peer) => advisor.AdviceFor(peer);

        public event Action<LinkBurstNotDecoded>? BurstNotDecoded
        {
            add { }
            remove { }
        }
    }

    private sealed class AdvisorOnly(IAx25Transport inner, ILinkAdvisor advisor) : IAx25Transport, ILinkAdvisor
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) =>
            inner.SendAsync(ax25, cancellationToken);

        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default) =>
            inner.ReceiveAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public bool Busy => advisor.Busy;

        public event Action? BusyChanged
        {
            add => advisor.BusyChanged += value;
            remove => advisor.BusyChanged -= value;
        }

        public event Action<LinkBurstFinished>? BurstFinished
        {
            add => advisor.BurstFinished += value;
            remove => advisor.BurstFinished -= value;
        }

        public event Action<LinkAdvice>? AdviceChanged
        {
            add => advisor.AdviceChanged += value;
            remove => advisor.AdviceChanged -= value;
        }

        public LinkAdvice? AdviceFor(string peer) => advisor.AdviceFor(peer);

        public event Action<LinkBurstNotDecoded>? BurstNotDecoded
        {
            add { }
            remove { }
        }
    }
}
