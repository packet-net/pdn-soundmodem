using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.Ax25;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Core;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using LinkPathState = Packet.ModemHost.LinkPathState;
using OfdmStation = M0LTE.OfdmFm.Station;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// The per-link tuning extracted from the tool: a link is identified by its local and remote address, so two sessions to one peer from different local calls keep their own window, timer and applied line,
/// and the methods a handler may use answer from the tuning's own state rather than calling the host.
/// </summary>
[Collection(nameof(LinkTunerTransferTests))]
public class OfdmFmLinkTuningTests
{
    private static readonly LinkAddress Peer = LinkAddress.FromAscii("M0XYZ-1");

    [Fact]
    public async Task A_burst_or_link_state_for_everyone_is_ignored_rather_than_thrown_on()
    {
        // A UI frame to everyone (a beacon, NODES) is Transmitted with Address Everyone, which has no
        // key. Thrown inside the host's lock, that took the hosting process down (#1047).
        await using var rig = new StationRig();
        using var tuning = new OfdmFmLinkTuning(rig.Host);
        MethodInfo onTransmitted = typeof(OfdmFmLinkTuning).GetMethod("OnTransmitted", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo onLinkState = typeof(OfdmFmLinkTuning).GetMethod("OnLinkState", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var burst = new TransmittedEvent(new HostTag(1), LinkAddress.Everyone, 1, 0, 250, 1.7, 30, 1.6, 3.9);
        var state = new LinkStateEvent(LinkAddress.Everyone, false, null, null, null, 0, default, 0, false, 0, null, null, null);

        Action transmitted = () => onTransmitted.Invoke(tuning, [burst]);
        Action linkState = () => onLinkState.Invoke(tuning, [state]);

        transmitted.Should().NotThrow();
        linkState.Should().NotThrow();
        tuning.LinkStateFor("M0XYZ-1").Should().BeNull();
    }

    [Fact]
    public async Task Two_sessions_to_one_peer_from_different_locals_are_tuned_independently()
    {
        await using var rig = new StationRig();
        rig.Host.SetIdentity("G4ABC");
        using var tuning = new OfdmFmLinkTuning(rig.Host);
        var applied = new List<(string Local, string Remote, Tuning Tuning)>();
        tuning.Applied += (local, remote, tuningApplied) => { lock (applied) { applied.Add((local, remote, tuningApplied)); } };

        var attached = new List<Ax25Session>();
        using var stop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = TimeSpan.FromMilliseconds(200),
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = session =>
            {
                lock (attached)
                {
                    attached.Add(session);
                }

                tuning.Attach(session);
            },
        }, rig.Clock);
        await listener.StartAsync();

        Task<Ax25Session> first = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, stop.Token);
        Task<Ax25Session> second = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-2"), extended: true, preConnectXidNegotiatesSrej: false, stop.Token);

        Ax25Session[] links;
        lock (attached)
        {
            links = [.. attached];
        }

        links.Should().HaveCount(2, "the two local calls are two cached sessions to the same peer");
        Ax25Session one = links[0];
        Ax25Session two = links[1];
        one.Context.Local.ToString().Should().Be("G4ABC-1");
        two.Context.Local.ToString().Should().Be("G4ABC-2");
        one.Context.Remote.ToString().Should().Be("M0XYZ-1");
        two.Context.Remote.ToString().Should().Be("M0XYZ-1");

        LinkStateEvent narrow = State(burstRoom: 1000);
        LinkStateEvent wide = State(burstRoom: 3000);
        tuning.Apply(one, narrow);
        tuning.Apply(two, wide);

        one.Context.K.Should().Be(3);
        two.Context.K.Should().Be(10);
        tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().Be(LinkTuner.Compute(narrow));
        tuning.TuningFor("G4ABC-2", "M0XYZ-1").Should().Be(LinkTuner.Compute(wide));

        // A link-state event is per peer, so it tunes every local session to that peer, not only the last one attached.
        LinkStateEvent middle = State(burstRoom: 2000);
        Raise(rig.Host, nameof(OfdmStation.LinkState), handler => rig.Host.LinkState += handler, middle);
        one.Context.K.Should().Be(7, "the first local session is still linked and was retuned");
        two.Context.K.Should().Be(7);
        tuning.LinkStateFor("M0XYZ-1").Should().Be(middle);
        tuning.LinkStateFor("M9ZZZ-1").Should().BeNull("an unknown peer is answered from the tuning's own state, with no call into the host");

        lock (applied)
        {
            applied.Should().HaveCount(4, "two applies and one link-state change for each of the two links");
            applied.Count(entry => entry.Tuning.K == 7).Should().Be(2);
            applied.Select(entry => entry.Local).Should().BeEquivalentTo(["G4ABC-1", "G4ABC-1", "G4ABC-2", "G4ABC-2"], "Applied names the local call that changed");
        }

        // A link that ends is not retuned and its applied line is raised again on a reconnect.
        tuning.Detach(one);
        tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().BeNull();
        tuning.TuningFor("G4ABC-2", "M0XYZ-1").Should().Be(LinkTuner.Compute(middle));
        tuning.Attach(one);
        tuning.Apply(one, narrow);
        lock (applied)
        {
            applied.Should().HaveCount(5, "a reconnect raises Applied again, because Detach forgot the old tuning");
            applied[^1].Local.Should().Be("G4ABC-1");
            applied[^1].Remote.Should().Be("M0XYZ-1");
            applied[^1].Tuning.K.Should().Be(3);
        }

        // The expiry facts are the session's own retry count and limit and the peer's path state, for a host to format its own line.
        one.Context.RC = 2;
        T1ExpiryFacts facts = tuning.ExpiryFactsFor(one);
        facts.Retry.Should().Be(2);
        facts.Retries.Should().Be(one.Context.N2);
        facts.PathState.Should().Be(LinkPathState.Up);

        await stop.CancelAsync();
        foreach (Task<Ax25Session> dial in new[] { first, second })
        {
            try
            {
                await dial;
            }
            catch (OperationCanceledException)
            {
            }
        }

        tuning.Dispose();
        Action attach = () => tuning.Attach(one);
        attach.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task A_tuning_made_after_the_host_learned_a_peer_tunes_the_first_attach_from_that_state()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 100, null, stop.Token);
        await bench.PumpAsync(() => calling.IsCompleted, "a short transfer so the caller's station learns the peer");
        (await calling).Should().Be(0);
        await stop.CancelAsync();
        await answering;

        using var tuning = new OfdmFmLinkTuning(bench.Caller.Rig.Host);
        LinkStateEvent? seeded = tuning.LinkStateFor("M0XYZ-1");
        seeded.Should().NotBeNull("the constructor copies the host's link list, and the station knows this peer");
        LinkStateEvent known = seeded!.Value;
        known.Located.Should().BeTrue();
        known.RateBitsPerSecond.Should().BeGreaterThan(0);
        known.RecommendedRateBitsPerSecond.Should().BeGreaterThan(0);
        Tuning expected = LinkTuner.Compute(known);
        expected.K.Should().BeGreaterThan(1, "the seeded link is past first contact, so the tuning can be told from the first-contact one");

        Ax25Session? session = null;
        using var dialStop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = LinkTuner.FirstContactT1,
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = built =>
            {
                session = built;
                tuning.Attach(built);
            },
        }, bench.Caller.Rig.Clock);
        await listener.StartAsync();
        Task<Ax25Session> dial = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, dialStop.Token);

        session.Should().NotBeNull("the link was made and attached");
        tuning.Retune(session!);
        session!.Context.K.Should().Be(expected.K, "the first attach after construction sees the state the constructor seeded");
        session.Context.T1V.Should().Be(expected.T1V);

        await dialStop.CancelAsync();
        try
        {
            await dial;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task A_retune_that_read_an_older_state_does_not_put_it_back_over_a_newer_one()
    {
        // #1055: Retune read _latest outside the lock that serialises the apply. A newer state stored and applied between that read and the lock was then overwritten by the older K and T1, and the
        // link ran on the stale tuning until the next report. The retune is held after its read, by the tuning's own compute seam, while the newer state is stored and applied.
        await using var rig = new StationRig();
        rig.Host.SetIdentity("G4ABC");
        using var tuning = new OfdmFmLinkTuning(rig.Host);

        LinkStateEvent older = State(burstRoom: 1000, replyWaitUpper: 0.9);
        LinkStateEvent newer = State(burstRoom: 3000, replyWaitUpper: 1.2);
        LinkTuner.Compute(older).K.Should().Be(3);
        LinkTuner.Compute(newer).K.Should().Be(10);
        LinkTuner.Compute(older).T1V.Should().NotBe(LinkTuner.Compute(newer).T1V, "the two states differ in the timer as well as the window");

        Ax25Session? session = null;
        using var stop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = TimeSpan.FromMilliseconds(200),
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = built =>
            {
                session = built;
                tuning.Attach(built);
            },
        }, rig.Clock);
        await listener.StartAsync();
        Task<Ax25Session> dial = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, stop.Token);
        session.Should().NotBeNull("the link was made and attached");

        Raise(rig.Host, nameof(OfdmStation.LinkState), handler => rig.Host.LinkState += handler, older);
        tuning.Retune(session!);
        session!.Context.K.Should().Be(LinkTuner.Compute(older).K, "the link starts on the state the station last reported");

        using var read = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        tuning.TuningOverride = state =>
        {
            if (state is { } seen && seen.BurstRoom == older.BurstRoom)
            {
                read.Set();
                release.Wait();
            }

            return state is { } known ? LinkTuner.Compute(known) : LinkTuner.Compute(new LinkView(false, null, null, 0, null));
        };

        // A thread of its own, not the pool: on a busy build machine a pool task can sit unstarted for seconds.
        var retune = new Thread(() => tuning.Retune(session!)) { IsBackground = true, Name = "held retune" };
        retune.Start();
        try
        {
            read.Wait(Eventually.HangGuard).Should().BeTrue("the retune to read the older state");

            Raise(rig.Host, nameof(OfdmStation.LinkState), handler => rig.Host.LinkState += handler, newer);
            session!.Context.K.Should().Be(LinkTuner.Compute(newer).K, "the newer state is applied while the retune is held");
        }
        finally
        {
            release.Set();
        }

        retune.Join(Eventually.HangGuard).Should().BeTrue("the held retune to finish");

        session!.Context.K.Should().Be(LinkTuner.Compute(newer).K, "the retune wrote the newest state, not the one it had read");
        session.Context.T1V.Should().Be(LinkTuner.Compute(newer).T1V, "nor the older timer");
        tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().Be(LinkTuner.Compute(newer));

        await stop.CancelAsync();
        try
        {
            await dial;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task A_retune_overtaken_by_a_newer_state_leaves_TuningFor_and_the_last_Applied_line_on_the_newer_one()
    {
        // #1055: the check and set of _applied ran outside the lock. After a retune wrote an older state and a newer one was applied and announced, the retune's late publish left TuningFor and the last
        // Applied line on the older tuning. The record is now made under the same lock as the write, and Applied is raised outside it.
        await using var rig = new StationRig();
        rig.Host.SetIdentity("G4ABC");
        using var tuning = new OfdmFmLinkTuning(rig.Host);
        var announced = new List<Tuning>();
        tuning.Applied += (_, _, applied) => { lock (announced) { announced.Add(applied); } };

        LinkStateEvent older = State(burstRoom: 1000, replyWaitUpper: 0.9);
        LinkStateEvent newer = State(burstRoom: 3000, replyWaitUpper: 1.2);
        Tuning newerTuning = LinkTuner.Compute(newer);

        // The station already knows the older state, and no link is attached yet, so nothing is applied from it: the held retune is the first write.
        Raise(rig.Host, nameof(OfdmStation.LinkState), handler => rig.Host.LinkState += handler, older);

        Ax25Session? session = null;
        using var stop = new CancellationTokenSource();
        await using var listener = new Ax25Listener(new SilentTransport(), new Ax25ListenerOptions
        {
            MyCall = Callsign.Parse("G4ABC"),
            N2 = 1,
            T1V = TimeSpan.FromMilliseconds(200),
            PreConnectXidNegotiatesSrej = false,
            ConfigureSession = built =>
            {
                session = built;
                tuning.Attach(built);
            },
        }, rig.Clock);
        await listener.StartAsync();
        Task<Ax25Session> dial = listener.ConnectAsync(Callsign.Parse("M0XYZ-1"), Callsign.Parse("G4ABC-1"), extended: true, preConnectXidNegotiatesSrej: false, stop.Token);
        session.Should().NotBeNull("the link was made and attached");

        using var written = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        tuning.BetweenWriteAndApplied = applied =>
        {
            if (applied == LinkTuner.Compute(older))
            {
                written.Set();
                release.Wait();
            }
        };

        var retune = new Thread(() => tuning.Retune(session!)) { IsBackground = true, Name = "held retune" };
        retune.Start();
        try
        {
            written.Wait(Eventually.HangGuard).Should().BeTrue("the retune to write the older state");
            Raise(rig.Host, nameof(OfdmStation.LinkState), handler => rig.Host.LinkState += handler, newer);
            tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().Be(newerTuning, "the newer state is recorded while the retune is held");
        }
        finally
        {
            release.Set();
        }

        retune.Join(Eventually.HangGuard).Should().BeTrue("the held retune to finish");

        tuning.TuningFor("G4ABC-1", "M0XYZ-1").Should().Be(newerTuning, "the retune did not put the older tuning back in the record");
        lock (announced)
        {
            announced[^1].Should().Be(newerTuning, "the last Applied line names the tuning the link is on");
        }

        await stop.CancelAsync();
        try
        {
            await dial;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static LinkStateEvent State(int burstRoom, double replyWaitUpper = 1.2) =>
        new(Peer, true, 3, 1200.0, 900.0, 200, default, 1.0, false, burstRoom, 0.9, replyWaitUpper, LinkPathState.Up);

    private static void Raise<T>(OfdmFmStationHost host, string name, Action<Action<T>> subscribe, T value)
    {
        var seen = new List<T>();
        subscribe(seen.Add);
        FieldInfo field = typeof(OfdmStation).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"no field behind {name}");
        var raise = (Action<T>?)field.GetValue(host.StationForTests)
            ?? throw new InvalidOperationException($"the host did not subscribe to {name}");
        raise(value);
        seen.Should().ContainSingle("the host re-raises the station event once");
    }

    /// <summary>A transport with no air: the listener builds the sessions and its dials wait for a confirm that never comes.</summary>
    private sealed class SilentTransport : IAx25Transport
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
