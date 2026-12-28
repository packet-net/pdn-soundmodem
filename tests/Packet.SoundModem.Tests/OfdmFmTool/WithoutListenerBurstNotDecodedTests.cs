using AwesomeAssertions;
using Packet.Ax25;
using Packet.Ax25.Transport;
using Packet.SoundModem.OfdmFmTool.Ax25;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// The view <see cref="Ax25Link"/> hands its listener: Packet.Ax25 0.59 acts on BurstNotDecoded itself, while this tool already acts on the same report through <see cref="LostBurstRecovery"/>.
/// The view hides only that event and leaves every other facet alone.
/// </summary>
public class WithoutListenerBurstNotDecodedTests
{
    private sealed class FakeTransport : IAx25Transport, ITxCompletionTransport, ILinkAdvisor
    {
        public bool Busy { get; set; }

        public event Action? BusyChanged;

        public event Action<LinkBurstFinished>? BurstFinished;

        public event Action<LinkAdvice>? AdviceChanged;

        public event Action<LinkBurstNotDecoded>? BurstNotDecoded;

        public int Sends { get; private set; }

        public int CompletionSends { get; private set; }

        public int Receives { get; private set; }

        public bool Disposed { get; private set; }

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            Sends++;
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Receives++;
            await Task.CompletedTask;
            yield return new Ax25InboundFrame(new byte[] { 1, 2, 3 }, 0, DateTimeOffset.UnixEpoch);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            CompletionSends++;
            return Task.FromResult(new TxCompletion(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        }

        public LinkAdvice? AdviceFor(string peer) => new LinkAdvice(peer, true, 9600, 9600, 100, 1000, 0.1, 0.2, Packet.Ax25.Transport.LinkPathState.Up);

        public void RaiseBusy() => BusyChanged?.Invoke();

        public void RaiseFinished() => BurstFinished?.Invoke(new LinkBurstFinished("M0XYZ-1", true));

        public void RaiseAdvice() => AdviceChanged?.Invoke(AdviceFor("M0XYZ-1")!.Value);

        public void RaiseNotDecoded() => BurstNotDecoded?.Invoke(new LinkBurstNotDecoded("G4ABC-1", "M0XYZ-1", true, [1]));
    }

    private sealed class FakeAdvisorOnly : IAx25Transport, ILinkAdvisor
    {
        public bool Busy => false;

        public event Action? BusyChanged
        {
            add { }
            remove { }
        }

        public event Action<LinkBurstFinished>? BurstFinished
        {
            add { }
            remove { }
        }

        public event Action<LinkAdvice>? AdviceChanged
        {
            add { }
            remove { }
        }

        public event Action<LinkBurstNotDecoded>? BurstNotDecoded;

        public LinkAdvice? AdviceFor(string peer) => null;

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void RaiseNotDecoded() => BurstNotDecoded?.Invoke(new LinkBurstNotDecoded("G4ABC-1", "M0XYZ-1", true, [1]));
    }

    private sealed class FakePlain : IAx25Transport
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task The_view_hides_only_BurstNotDecoded_and_forwards_the_rest()
    {
        var inner = new FakeTransport();
        IAx25Transport wrapped = WithoutListenerBurstNotDecoded.Wrap(inner);

        ILinkAdvisor advisor = wrapped.Should().BeAssignableTo<ILinkAdvisor>().Subject;
        ITxCompletionTransport completion = wrapped.Should().BeAssignableTo<ITxCompletionTransport>().Subject;

        int busy = 0;
        int finished = 0;
        int advice = 0;
        int notDecoded = 0;
        advisor.BusyChanged += () => busy++;
        advisor.BurstFinished += _ => finished++;
        advisor.AdviceChanged += _ => advice++;
        advisor.BurstNotDecoded += _ => notDecoded++;

        inner.Busy = true;
        inner.RaiseBusy();
        inner.RaiseFinished();
        inner.RaiseAdvice();
        inner.RaiseNotDecoded();

        busy.Should().Be(1);
        finished.Should().Be(1);
        advice.Should().Be(1);
        notDecoded.Should().Be(0, "the listener must not act on a report the tool's LostBurstRecovery already handles");
        advisor.Busy.Should().BeTrue();
        advisor.AdviceFor("M0XYZ-1")!.Value.PathState.Should().Be(Packet.Ax25.Transport.LinkPathState.Up);

        await wrapped.SendAsync(new byte[] { 1 });
        await completion.SendAwaitingCompletionAsync(new byte[] { 2 });
        await using (IAsyncEnumerator<Ax25InboundFrame> frames = wrapped.ReceiveAsync().GetAsyncEnumerator())
        {
            (await frames.MoveNextAsync()).Should().BeTrue();
        }

        inner.Sends.Should().Be(1);
        inner.CompletionSends.Should().Be(1);
        inner.Receives.Should().Be(1);
        await wrapped.DisposeAsync();
        inner.Disposed.Should().BeTrue();
    }

    [Fact]
    public void A_transport_with_only_advice_keeps_only_advice()
    {
        var inner = new FakeAdvisorOnly();
        IAx25Transport wrapped = WithoutListenerBurstNotDecoded.Wrap(inner);

        ILinkAdvisor advisor = wrapped.Should().BeAssignableTo<ILinkAdvisor>().Subject;
        wrapped.Should().NotBeAssignableTo<ITxCompletionTransport>();

        int notDecoded = 0;
        advisor.BurstNotDecoded += _ => notDecoded++;
        inner.RaiseNotDecoded();
        notDecoded.Should().Be(0);
    }

    [Fact]
    public void A_transport_with_neither_facet_is_returned_as_it_is()
    {
        var inner = new FakePlain();

        WithoutListenerBurstNotDecoded.Wrap(inner).Should().BeSameAs(inner);
    }
}
