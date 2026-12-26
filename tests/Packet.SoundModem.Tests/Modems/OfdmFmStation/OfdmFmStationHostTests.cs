using System.Collections.Concurrent;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Channel;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

/// <summary>
/// The host's receive half over a real <see cref="SoundModemChannel"/>. No clock is read anywhere: the only time is the count of samples the test feeds,
/// and the only waits are hang guards through <see cref="Eventually"/>.
/// </summary>
public class OfdmFmStationHostTests
{
    private const int Rate = 48000;
    private const int Block = 960;

    private static SoundModemChannel Channel(int rate = Rate) => new(rate, randomSeed: 3);

    private static OfdmFmStationHost Inline(SoundModemChannel channel) =>
        new(channel, new Random(1), new OfdmFmStationHostOptions { RunJobsInline = true });

    private static OfdmFmStationHost Workers(SoundModemChannel channel, Action? beforeJob = null) =>
        new(channel, new Random(1), new OfdmFmStationHostOptions { WorkerCount = 2, BeforeJob = beforeJob });

    /// <summary>A data burst to everyone at the first-contact format, carrying one datagram, with a lead-in and a second of quiet each side.</summary>
    private static float[] Burst(byte[] datagram)
    {
        int format = StandardFormats.FirstContact;
        var from = new byte[PayloadCodec.RunBytes];
        PayloadCodec.WriteRun(0x01020304, 0, 1, from);
        ExtensionItem[] items = [new ExtensionItem(PayloadCodec.FromTag, from)];
        int symbols = PayloadCodec.SymbolsFor(format, 2 + datagram.Length, PayloadCodec.AddressBlockSize(1, false))
            ?? throw new InvalidOperationException("the datagram does not fit a burst");
        var payload = new byte[PayloadCodec.Capacity(format, symbols)];
        int length = PayloadCodec.Pack(null, items, [datagram], payload);
        length.Should().BeGreaterThan(0);

        var renderer = new BurstRenderer();
        var burst = new float[renderer.SamplesFor(format, symbols)];
        renderer.RenderData(BurstHeader.Data(5, 0, format, symbols, 0), payload.AsSpan(0, length), burst);

        var all = new float[Rate + burst.Length + (2 * Rate)];
        burst.CopyTo(all, Rate);
        return all;
    }

    private static byte[] Datagram(int seed, int length)
    {
        var d = new byte[length];
        new Random(seed).NextBytes(d);
        return d;
    }

    private static void Feed(SoundModemChannel channel, ReadOnlySpan<float> samples)
    {
        for (int at = 0; at < samples.Length; at += Block)
        {
            channel.ProcessReceive(samples.Slice(at, Math.Min(Block, samples.Length - at)));
        }
    }

    private static void Quiet(SoundModemChannel channel, int blocks)
    {
        var silence = new float[Block];
        for (int i = 0; i < blocks; i++)
        {
            channel.ProcessReceive(silence);
        }
    }

    /// <summary>
    /// Keys the channel for real (a transmitter that plays nothing) and feeds <paramref name="blocks"/> blocks into it while it is keyed, as the capture loop does,
    /// so the channel raises its keyed-block event for each. Returns when the channel is unkeyed again and the transmitter has ended.
    /// </summary>
    private static async Task KeyedAsync(SoundModemChannel channel, int blocks)
    {
        channel.Csma.Persistence = 255;
        channel.Csma.TxDelayMilliseconds = 0;
        channel.Csma.TxTailMilliseconds = 0;
        var rig = new GatedRig(Rate);
        rig.Admit(100);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool fed = false;
        void OnChanged(bool transmitting)
        {
            if (transmitting && !fed)
            {
                fed = true;
                for (int i = 0; i < blocks; i++)
                {
                    channel.ProcessReceive(new float[Block]);
                }
            }
            else if (!transmitting)
            {
                ended.TrySetResult();
            }
        }

        channel.TransmittingChanged += OnChanged;
        using var stop = new CancellationTokenSource();
        Task sent = channel.EnqueueTransmit(_ => new float[Block]);
        Task transmitter = Task.Run(() => channel.RunTransmitterAsync(rig, rig, stop.Token));
        await Eventually.SignalAsync(ended.Task, "the transmitter to key and unkey");
        await Eventually.SignalAsync(sent, "the transmission to be reported sent");
        await stop.CancelAsync();
        // The transmitter has finished its own bookkeeping once it has stopped: the channel is unkeyed.
        await Eventually.CompletesAsync(transmitter, "the transmitter to stop");
        channel.TransmittingChanged -= OnChanged;
        fed.Should().BeTrue("the channel was keyed");
    }

    private static List<byte[]> Collect(OfdmFmStationHost host)
    {
        var got = new List<byte[]>();
        host.Received += e =>
        {
            lock (got)
            {
                got.Add(e.Datagram.ToArray());
            }
        };
        return got;
    }

    private static int Count(List<byte[]> got)
    {
        lock (got)
        {
            return got.Count;
        }
    }

    /// <summary>Feeds quiet blocks until <paramref name="count"/> datagrams have arrived: results are applied on the receive thread by the next block, so the audio has to keep coming.</summary>
    private static void FeedUntilReceived(SoundModemChannel channel, List<byte[]> got, int count)
    {
        var silence = new float[Block];
        Eventually.Until(() =>
        {
            channel.ProcessReceive(silence);
            return Count(got) >= count;
        }, $"{count} datagram(s) to be delivered");
    }

    [Fact]
    public async Task A_burst_with_keyed_blocks_each_side_is_delivered_once_with_jobs_inline()
    {
        SoundModemChannel channel = Channel();
        using OfdmFmStationHost host = Inline(channel);
        List<byte[]> got = Collect(host);
        byte[] datagram = Datagram(1, 60);
        float[] burst = Burst(datagram);
        long fed = 0;

        await KeyedAsync(channel, 10);
        fed += 10 * Block;
        Feed(channel, burst);
        fed += burst.Length;
        await KeyedAsync(channel, 10);
        fed += 10 * Block;
        Quiet(channel, 50);
        fed += 50 * Block;

        got.Should().HaveCount(1);
        got[0].Should().Equal(datagram);
        host.SampleCount.Should().Be(fed, "keyed blocks count as samples too");
    }

    [Fact]
    public async Task A_burst_with_keyed_blocks_each_side_is_delivered_once_with_worker_threads()
    {
        SoundModemChannel channel = Channel();
        using OfdmFmStationHost host = Workers(channel);
        List<byte[]> got = Collect(host);
        byte[] datagram = Datagram(2, 60);
        float[] burst = Burst(datagram);

        await KeyedAsync(channel, 10);
        Feed(channel, burst);
        await KeyedAsync(channel, 10);
        FeedUntilReceived(channel, got, 1);
        Quiet(channel, 50);

        got.Should().HaveCount(1);
        got[0].Should().Equal(datagram);
    }

    [Fact]
    public async Task A_second_burst_after_a_run_of_keyed_blocks_is_still_found_and_the_count_is_exact()
    {
        SoundModemChannel channel = Channel();
        using OfdmFmStationHost host = Inline(channel);
        List<byte[]> got = Collect(host);
        byte[] first = Datagram(3, 40);
        byte[] second = Datagram(4, 80);
        float[] burstOne = Burst(first);
        float[] burstTwo = Burst(second);

        Feed(channel, burstOne);
        await KeyedAsync(channel, 300);
        Feed(channel, burstTwo);
        Quiet(channel, 50);

        got.Should().HaveCount(2);
        got[0].Should().Equal(first);
        got[1].Should().Equal(second);
        host.SampleCount.Should().Be(burstOne.Length + (300L * Block) + burstTwo.Length + (50L * Block),
            "the station's clock counted the keyed stretch, so the second burst sits where it really was");
    }

    [Fact]
    public async Task Disposing_with_a_job_in_flight_waits_for_it_and_nothing_is_raised_afterwards()
    {
        SoundModemChannel channel = Channel();
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        int hooks = 0;
        OfdmFmStationHost host = Workers(channel, () =>
        {
            Interlocked.Increment(ref hooks);
            entered.Set();
            if (!gate.Wait(Eventually.HangGuard))
            {
                throw new TimeoutException("the gate was never opened");
            }
        });
        int events = 0;
        host.Received += _ => Interlocked.Increment(ref events);
        host.ChannelBusy += _ => Interlocked.Increment(ref events);
        host.LinkState += _ => Interlocked.Increment(ref events);
        float[] burst = Burst(Datagram(5, 50));

        Feed(channel, burst);
        await Eventually.SignalAsync(Task.Run(entered.Wait), "a worker to take a job");
        long countBefore = host.SampleCount;

        Task disposing = Task.Run(host.Dispose);
        gate.Set();
        await Eventually.SignalAsync(disposing, "Dispose to return");
        int eventsAtDispose = Volatile.Read(ref events);
        int hooksAtDispose = Volatile.Read(ref hooks);

        host.Dispose();
        Feed(channel, burst);
        Quiet(channel, 50);

        Volatile.Read(ref events).Should().Be(eventsAtDispose, "nothing is raised once Dispose has returned");
        Volatile.Read(ref hooks).Should().Be(hooksAtDispose, "no worker runs a job once Dispose has returned");
        host.SampleCount.Should().Be(countBefore, "the station is not given audio after Dispose");
    }

    [Fact]
    public void Disposing_twice_is_harmless_and_a_host_that_never_heard_anything_disposes_at_once()
    {
        SoundModemChannel channel = Channel();
        OfdmFmStationHost workers = Workers(channel);
        OfdmFmStationHost inline = Inline(Channel());

        workers.Dispose();
        workers.Dispose();
        inline.Dispose();
        inline.Dispose();
    }

    [Fact]
    public void Disposing_from_inside_a_handler_stops_the_rest_of_that_call()
    {
        SoundModemChannel channel = Channel();
        OfdmFmStationHost host = Inline(channel);
        int busy = 0;
        host.ChannelBusy += _ =>
        {
            busy++;
            host.Dispose();
        };

        Feed(channel, Burst(Datagram(6, 30)));

        busy.Should().Be(1, "the first event disposed the host, so no later one was raised");
    }

    [Fact]
    public void Lost_audio_is_counted_once_for_each_occasion_and_not_after_dispose()
    {
        SoundModemChannel channel = Channel();
        OfdmFmStationHost host = Inline(channel);
        host.AudioLostCount.Should().Be(0);

        channel.NoteReceiveAudioLost();
        host.AudioLostCount.Should().Be(1);
        Quiet(channel, 2);
        channel.NoteReceiveAudioLost();
        channel.NoteReceiveAudioLost();
        host.AudioLostCount.Should().Be(3);

        host.Dispose();
        channel.NoteReceiveAudioLost();
        host.AudioLostCount.Should().Be(3);
    }

    [Fact]
    public void Nothing_is_dropped_on_an_idle_host()
    {
        using OfdmFmStationHost host = Inline(Channel());

        host.BurstsDropped.Should().Be(0);
    }

    [Fact]
    public async Task Two_stations_exchange_datagrams_through_the_host_interface()
    {
        await using var a = new StationRig(seed: 11);
        await using var b = new StationRig(seed: 12);
        var timeline = new Lock();
        a.Air.Timeline = timeline;
        b.Air.Timeline = timeline;
        a.Air.Radiated = chunk => b.Channel.ProcessReceive(chunk);
        b.Air.Radiated = chunk => a.Channel.ProcessReceive(chunk);
        IPacketModem aModem = a.Host;
        IPacketModem bModem = b.Host;
        aModem.Capabilities.Should().Be(ModemCapabilities.AdaptiveModem);
        aModem.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        bModem.SetIdentity("M0XYZ").Should().Be(IdentityResult.Accepted);
        a.StartTransmitter();
        b.StartTransmitter();
        LinkAddress addressA = LinkAddress.FromAscii("G4ABC-1");
        LinkAddress addressB = LinkAddress.FromAscii("M0XYZ-1");

        var heardByB = new ConcurrentQueue<(byte[] Datagram, LinkAddress? From, LinkAddress? For, byte Protocol, Addressing Addressing)>();
        double clockInHandler = -1;
        long samplesInHandler = -1;
        bModem.Received += e =>
        {
            // Both read inside the handler, where the host's lock is held, so the clock cannot move between them.
            clockInHandler = bModem.NowSeconds;
            samplesInHandler = b.Host.SampleCount;
            heardByB.Enqueue((e.Datagram.ToArray(), e.From, e.For, e.Protocol, e.Addressing));
        };
        var heardByA = new ConcurrentQueue<(byte[] Datagram, LinkAddress? From, Addressing Addressing)>();
        aModem.Received += e => heardByA.Enqueue((e.Datagram.ToArray(), e.From, e.Addressing));
        var bSent = new ConcurrentQueue<TransmittedEvent>();
        bModem.Transmitted += bSent.Enqueue;
        double startsAt = aModem.NowSeconds;

        byte[] hello = new byte[48];
        new Random(21).NextBytes(hello);
        aModem.Send(hello, addressB, addressA, LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);
        aModem.Snapshot().Should().ContainSingle("the interface Send reached the station").Which.Address.Key.Should().Be(addressB.Key);
        await StationRig.PumpAsync(() => !heardByB.IsEmpty, "the datagram to reach the other station through the interface", a, b);

        (byte[] Datagram, LinkAddress? From, LinkAddress? For, byte Protocol, Addressing Addressing) heard = heardByB.Should().ContainSingle().Subject;
        heard.Datagram.Should().Equal(hello);
        heard.Protocol.Should().Be(LinkProtocol.NoLayer3);
        heard.Addressing.Should().Be(Addressing.ForAddressNotYetLocated);
        heard.From.Should().NotBeNull();
        heard.From!.Value.Key.Should().Be(addressA.Key, "the datagram says who it is from");
        heard.For.Should().NotBeNull();
        heard.For!.Value.Key.Should().Be(addressB.Key, "the datagram says who it is for");
        clockInHandler.Should().BeGreaterThanOrEqualTo(0, "NowSeconds is safe to call from inside a handler");
        aModem.NowSeconds.Should().BeGreaterThan(startsAt, "the interface exposes the station's clock");
        clockInHandler.Should().Be(samplesInHandler / 48000.0, "the interface clock is the station's sample count over 48000");

        byte[] reply = new byte[36];
        new Random(22).NextBytes(reply);
        var replyTag = new HostTag(2);
        bModem.Send(reply, heard.From!.Value, addressB, LinkProtocol.NoLayer3, replyTag).Should().Be(SendResult.Accepted);
        await StationRig.PumpAsync(() => !heardByA.IsEmpty && bSent.Any(e => e.Tag == replyTag), "the reply to reach the first station", a, b);

        (byte[] Datagram, LinkAddress? From, Addressing Addressing) answered = heardByA.Should().ContainSingle().Subject;
        answered.Datagram.Should().Equal(reply);
        answered.From.Should().NotBeNull();
        answered.From!.Value.Key.Should().Be(addressB.Key);
        answered.Addressing.Should().NotBe(Addressing.ToEveryone, "the reply is addressed, not a broadcast");
        bSent.Should().Contain(e => e.Tag == replyTag);

        var droppedByB = new List<DroppedEvent>();
        bModem.Dropped += droppedByB.Add;
        b.Host.Dispose();
        droppedByB.Should().NotContain(e => e.Tag == replyTag, "a datagram already transmitted has had its one outcome");
    }

    [Fact]
    public async Task A_host_that_only_listens_is_found_at_the_address_it_declared()
    {
        await using var a = new StationRig(seed: 11);
        await using var b = new StationRig(seed: 12);
        var timeline = new Lock();
        a.Air.Timeline = timeline;
        b.Air.Timeline = timeline;
        a.Air.Radiated = chunk => b.Channel.ProcessReceive(chunk);
        b.Air.Radiated = chunk => a.Channel.ProcessReceive(chunk);
        LinkAddress addressA = LinkAddress.FromAscii("G4ABC-1");
        LinkAddress addressB = LinkAddress.FromAscii("M0XYZ-1");
        a.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        b.Host.SetIdentity("M0XYZ").Should().Be(IdentityResult.Accepted);
        b.Host.AddOwnAddress(addressB);
        a.StartTransmitter();
        b.StartTransmitter();

        a.Host.Send(new byte[40], addressB, addressA, LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);
        await StationRig.PumpAsync(() => b.ModemSent.Any(e => e.Kind == ModemSentKind.Announcement), "the listener to say where the address is", a, b);
        await StationRig.PumpAsync(() => !a.Busy && !b.Busy, "the channel to clear", a, b);
        a.Host.Send(new byte[40], addressB, addressA, LinkProtocol.NoLayer3, new HostTag(2)).Should().Be(SendResult.Accepted);
        await StationRig.PumpAsync(() => b.Received.Length >= 2, "the second datagram", a, b);

        b.Received[0].Addressing.Should().Be(Addressing.ForAddressNotYetLocated);
        b.Received[1].Addressing.Should().Be(Addressing.ToThisStation, "the sender knows where the address is, though its host has sent nothing");
        b.Transmitted.Should().BeEmpty();
    }

    [Fact]
    public void Disposing_the_host_drops_a_queued_datagram_with_LinkClosed_exactly_once_and_raises_nothing_after()
    {
        SoundModemChannel channel = Channel();
        OfdmFmStationHost host = Inline(channel);
        host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        var dropped = new List<DroppedEvent>();
        int raised = 0;
        void Count() => Interlocked.Increment(ref raised);
        host.Dropped += e =>
        {
            dropped.Add(e);
            Count();
        };
        host.Received += _ => Count();
        host.Receiving += _ => Count();
        host.BurstFinished += _ => Count();
        host.LinkState += _ => Count();
        host.PathReport += _ => Count();
        host.Identified += _ => Count();
        host.ChannelBusy += _ => Count();
        host.ChannelOccupancyReported += _ => Count();
        host.Transmitted += _ => Count();
        host.ModemSent += _ => Count();
        host.BurstNotDecoded += _ => Count();
        host.Congestion += _ => Count();
        host.MorseIdentSent += _ => Count();
        host.IdentificationStarted += _ => Count();
        host.Notice += _ => Count();

        var tag = new HostTag(7);
        host.Send(new byte[40], LinkAddress.FromAscii("M0XYZ-1"), LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, tag).Should().Be(SendResult.Accepted);
        int before = Volatile.Read(ref raised);

        host.Dispose();

        dropped.Should().Equal([new DroppedEvent(tag, DropReason.LinkClosed)]);
        Volatile.Read(ref raised).Should().Be(before + 1, "disposing raises the one drop and nothing else");
        int atDispose = Volatile.Read(ref raised);

        Feed(channel, Burst(Datagram(1, 30)));
        Quiet(channel, 20);
        host.Dispose();
        Volatile.Read(ref raised).Should().Be(atDispose, "nothing is raised once Dispose has returned");
    }

    [Fact]
    public async Task Disposing_the_host_drops_a_datagram_in_a_built_burst_with_LinkClosed_exactly_once()
    {
        await using var rig = new StationRig();
        rig.WaitForTransmitter = false;
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        var dropped = new List<DroppedEvent>();
        rig.Host.Dropped += dropped.Add;
        var tag = new HostTag(17);
        rig.Host.Send(new byte[40], LinkAddress.FromAscii("M0XYZ-1"), LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, tag).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Channel.TransmitQueued, "the datagram to be handed to the audio layer in a built burst");
        rig.Transmitted.Should().BeEmpty("the burst has not been transmitted");
        rig.Channel.TransmitQueued.Should().BeTrue();

        rig.Host.Dispose();

        dropped.Should().Equal([new DroppedEvent(tag, DropReason.LinkClosed)]);
    }

    [Fact]
    public void Disposing_from_inside_a_handler_drops_what_is_outstanding_once()
    {
        SoundModemChannel channel = Channel();
        OfdmFmStationHost host = Inline(channel);
        host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        var dropped = new List<DroppedEvent>();
        host.Dropped += dropped.Add;
        var tag = new HostTag(18);
        host.Send(new byte[40], LinkAddress.FromAscii("M0XYZ-1"), LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, tag).Should().Be(SendResult.Accepted);
        host.ChannelBusy += _ => host.Dispose();

        Feed(channel, Burst(Datagram(6, 30)));

        dropped.Should().Equal([new DroppedEvent(tag, DropReason.LinkClosed)]);
    }

    [Fact]
    public async Task A_throwing_Dropped_subscriber_does_not_stop_Dispose_teardown()
    {
        await using var rig = new StationRig();
        rig.WaitForTransmitter = false;
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        int dropped = 0;
        rig.Host.Dropped += _ =>
        {
            dropped++;
            throw new InvalidOperationException("subscriber failed");
        };
        LinkAddress peer = LinkAddress.FromAscii("M0XYZ-1");
        LinkAddress me = LinkAddress.FromAscii("G4ABC-1");
        rig.Host.Send(new byte[40], peer, me, LinkProtocol.NoLayer3, new HostTag(21)).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Channel.TransmitQueued, "the first datagram to be handed to the audio layer in a built burst");
        rig.Host.Send(new byte[40], peer, me, LinkProtocol.NoLayer3, new HostTag(22)).Should().Be(SendResult.Accepted);
        rig.Channel.TransmitQueued.Should().BeTrue("the built burst is still waiting in the channel");

        Action dispose = () => rig.Host.Dispose();

        dispose.Should().Throw<InvalidOperationException>().WithMessage("subscriber failed");
        dropped.Should().Be(2, "both the queued and the built datagram were dropped despite the subscriber throwing");
        rig.Channel.TransmitQueued.Should().BeFalse("the teardown cancelled the waiting channel request after the subscriber threw");
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(12000)]
    public void A_channel_not_at_48000_Hz_is_refused_in_one_line(int rate)
    {
        SoundModemChannel channel = Channel(rate);

        Action act = () => _ = new OfdmFmStationHost(channel, new Random(1));

        act.Should().Throw<ArgumentException>()
            .WithMessage($"The adaptive OFDM-FM station needs a 48000 Hz channel; this one runs at {rate} Hz.");
    }
}
