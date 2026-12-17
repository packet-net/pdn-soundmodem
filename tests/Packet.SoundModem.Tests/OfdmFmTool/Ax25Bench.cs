using System.Globalization;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25;
using Packet.Core;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.OfdmFmTool.Ax25;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using Packet.Ax25.OfdmFm;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>How a station's stack clock is held against the channel and the bracket.</summary>
internal enum TimerHoldPolicy
{
    /// <summary>The stack clock always advances.</summary>
    None,

    /// <summary>The stack clock stops while this station's channel is busy: the PH-BUSY timer hold on carrier sense alone.</summary>
    ChannelBusy,

    /// <summary>The stack clock stops while this station's channel is busy or a burst it heard is still being decoded (its own Receiving to BurstFinished).</summary>
    Bracket,
}

/// <summary>What two radios keyed at once do on the bench.</summary>
internal enum CollisionModel
{
    /// <summary>The run is ended where it happens: which radio's audio is written first is the thread scheduler's, so the run cannot be reproduced. Each overlap is counted.</summary>
    Strict,

    /// <summary>
    /// Both bursts are lost. Each station is given the other's carrier (busy from the other's key-down to its key-up, so the station holds its transmissions while it is up), and a radio that is keyed hears nothing. A key-up that overlaps another is marked, and
    /// everything it radiates from then on reaches the other station as silence, so neither burst decodes; the run carries on and the stacks recover by retrying.
    /// </summary>
    Lose,
}

/// <summary>What one transfer measured. The counts are the bench's own, taken independently of the policy that held the clocks.</summary>
/// <param name="Completed">Every byte arrived and none was damaged, and the run was not ended by a collision (under <see cref="CollisionModel.Strict"/>).</param>
/// <param name="Collisions">Overlaps of two key-ups seen. Under <see cref="CollisionModel.Strict"/> the run is ended at the first, and recovery is not simulated; under <see cref="CollisionModel.Lose"/> both bursts are lost and the run goes on.</param>
/// <param name="T1Expiries">T1 expiries at either stack.</param>
/// <param name="WrongT1Expiries">T1 expiries that came before a reply on its way: the peer had decoded the frame T1 was timing, and either had not answered it yet or answered before the expiry with a frame that later arrived. An expiry whose every answer was lost is not wrong.</param>
/// <param name="Retransmissions">I frames sent again.</param>
/// <param name="UnnecessaryRetransmissions">I frames sent again after the peer had already decoded the earlier copy.</param>
/// <param name="Polls">Command frames with the poll bit set, I and supervisory.</param>
/// <param name="BytesPerSecond">Application bytes handed to the caller over the caller's sample clock from the start of the call to the last byte; zero unless <paramref name="Completed"/>.</param>
/// <param name="Seconds">That sample-clock time, seconds; zero unless <paramref name="Completed"/>.</param>
/// <remarks>The counters are the bench's, not reset between calls: use one bench per transfer.</remarks>
internal sealed record TransferResult(int Result, bool Completed, long Collisions, long T1Expiries, long WrongT1Expiries, long Retransmissions, long UnnecessaryRetransmissions, long Polls, double BytesPerSecond, double Seconds);

/// <summary>
/// Two stations on the two-station rig, each with the AX.25 stack on top, on a stack clock that only the bench moves.
/// </summary>
/// <remarks>
/// <para><b>The rule.</b> The stack clock and the audio move only when nothing is in hand anywhere: every rig is at rest (nothing queued, nothing keyed, no end-of-transmission signal owed, as <see cref="StationRig"/> defines it) and
/// both adapters are at rest (<see cref="OfdmFmAx25Transport.AtRest"/>: every frame the modem heard has been through the stack's pump and the pump is waiting, and every report of a transmission has become the completion the stack awaits).
/// Each signal is taken before the state it describes is looked at. Frames waiting in the modem for the air are not the stack's work: the pump feeds audio so that they go.</para>
/// <para><b>The threads, and why each hop ends where the bench can see it.</b></para>
/// <list type="table">
/// <item><term>The bench's thread</term><description>Feeds a block to each rig, then moves the stack clock. <c>FakeTimeProvider.Advance</c> runs the stack's timer callbacks inline, so T1, T2 and T3 expire here, and the SDL, which runs to completion on whatever thread posts to it, reacts here too, handing its frames to the adapter before <c>Advance</c> returns.</description></item>
/// <item><term>A transmitter thread per rig</term><description>Plays a burst, feeding the other rig's channel through the air. The rig counts it until the keyup ends and the host has its end signal.</description></item>
/// <item><term>The port's delivery thread</term><description>Takes a received frame from the host's queue to the adapter. The adapter's count of datagrams the host heard against frames the stack has finished with covers the whole path.</description></item>
/// <item><term>A pool thread, the stack's pump</term><description>Reads the adapter's queue and handles each frame inline: parse, SDL, the replies handed to the adapter, the application's handlers. It is back asking for the next frame only when that is all done, which is what the adapter counts.</description></item>
/// <item><term>A pool thread, the port's completions</term><description>The modem's report of a transmission completes the port's task there, and a continuation of the adapter completes the task the stack awaits, inline, so the stack's re-arm of T1 runs in it. The adapter counts reports against completions.</description></item>
/// </list>
/// <para>The stack's own dial polls in real time (<c>ConnectAsync</c>), but only to return the session and to raise an event nobody here uses; it changes nothing in the link, and the call is followed through the link's signals instead.</para>
/// </remarks>
internal sealed class Ax25Bench : IAsyncDisposable
{
    private const int BlockMilliseconds = 20;
    private const int SampleRate = 48000;
    private readonly Lock _timeline = new();
    private readonly Lock _ledger = new();
    private long _ordinal;
    private long _bracketOnlySteps;
    private long _deliveredAt = -1;
    private long _replyWaits;
    private double _replyWaitSum;
    private double _replyWaitMin = double.PositiveInfinity;
    private double _replyWaitMax;

    /// <param name="noiseSeed">Seeds the receiver noise.</param>
    /// <param name="decodeDelaySamples">A fixed delay of each burst's hand-up, in samples of the receiving station's own clock.</param>
    /// <param name="t1FromReplyWait">T1 is set from each burst's upper reply wait, not the tuner.</param>
    /// <param name="stationSeed">When given, seeds both stations' random sources (the host's and the channel's, a different pair for each station) and nothing else is fixed.</param>
    /// <param name="decodeDelayAirtimeFactor">When above zero, each burst's hand-up is delayed by this many times that burst's airtime, in place of <paramref name="decodeDelaySamples"/>.</param>
    /// <param name="sharedCarrier">Under <see cref="CollisionModel.Lose"/>: give each station the other's carrier. Off, the stations cannot hear each other key and collide whenever both queue at once.</param>
    /// <param name="receiverNoise">The standard deviation of white noise added to everything a station hears, 0 for none.</param>
    public Ax25Bench(int noiseSeed = 5, int decodeDelaySamples = 0, bool t1FromReplyWait = false, int? stationSeed = null, double decodeDelayAirtimeFactor = 0, double receiverNoise = 0, CollisionModel collisions = CollisionModel.Strict, bool sharedCarrier = true, bool answererClockLags = false)
    {
        _noise = new Random(noiseSeed);
        _receiverNoise = receiverNoise;
        DateTimeOffset epoch = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Func<int>? callerDelay = decodeDelayAirtimeFactor > 0 ? () => (int)Math.Round(decodeDelayAirtimeFactor * Answerer!.Rig.Air.KeyedSamples) : null;
        Func<int>? answererDelay = decodeDelayAirtimeFactor > 0 ? () => (int)Math.Round(decodeDelayAirtimeFactor * Caller!.Rig.Air.KeyedSamples) : null;
        (int callerHost, int callerChannel, int answererHost, int answererChannel) = stationSeed is { } n ? (1000 + 2 * n, 3000 + 2 * n, 1001 + 2 * n, 3001 + 2 * n) : (11, 3, 12, 3);
        _collisions = collisions;
        Caller = new Side("G4ABC-1", callerHost, callerChannel, epoch, decodeDelaySamples, callerDelay, t1FromReplyWait, e => OnDecoded(Caller!, e));
        Answerer = new Side("M0XYZ-1", answererHost, answererChannel, epoch, decodeDelaySamples, answererDelay, t1FromReplyWait, e => OnDecoded(Answerer!, e), answererClockLags);
        Caller.Rig.Air.Timeline = _timeline;
        Answerer.Rig.Air.Timeline = _timeline;
        Caller.Rig.Air.Radiated = chunk => Hear(Caller, Answerer, chunk);
        Answerer.Rig.Air.Radiated = chunk => Hear(Answerer, Caller, chunk);
        Caller.Peer = Answerer;
        Answerer.Peer = Caller;
        Caller.LedgerLock = _ledger;
        Answerer.LedgerLock = _ledger;
        Watch(Caller, Answerer);
        Watch(Answerer, Caller);
        if (collisions == CollisionModel.Lose)
        {
            Caller.Rig.Air.AllowOverlap = true;
            Answerer.Rig.Air.AllowOverlap = true;
            Caller.Rig.Air.OnKeyed = () => NoteKeyed(Caller, Answerer);
            Answerer.Rig.Air.OnKeyed = () => NoteKeyed(Answerer, Caller);

            if (sharedCarrier)
            {
                // The carrier indication each station is given of the other: busy from the other's key-down to its key-up.
                Caller.Rig.Air.OnKeyed += () => Answerer.Rig.Host.IndicateCarrierForTests(true);
                Answerer.Rig.Air.OnKeyed += () => Caller.Rig.Host.IndicateCarrierForTests(true);
                Caller.Rig.Air.OnUnkey = () => Answerer.Rig.Host.IndicateCarrierForTests(false);
                Answerer.Rig.Air.OnUnkey = () => Caller.Rig.Host.IndicateCarrierForTests(false);
            }
        }
        Caller.Link.AllBytesDelivered += () => Interlocked.CompareExchange(ref _deliveredAt, Caller.Rig.Host.SampleCount, -1);
    }

    private readonly CollisionModel _collisions;
    private long _heardChunks;
    private long _silencedChunks;
    private long _deafChunks;

    /// <summary>Chunks of audio a station heard whole, heard as silence because the burst that carried them overlapped another, and did not hear because it was keyed itself. Under <see cref="CollisionModel.Lose"/>.</summary>
    public (long Heard, long Silenced, long Deaf) ChunkFates => (Interlocked.Read(ref _heardChunks), Interlocked.Read(ref _silencedChunks), Interlocked.Read(ref _deafChunks));

    private readonly Lock _collisionGate = new();
    private long _collisionCount;

    private void NoteKeyed(Side self, Side other)
    {
        // One check, under one lock, counts and marks together: a counted collision always has both bursts marked lost. Whichever thread keyed second sees the other keyed; if the other thread saw it too, both are already marked and it is not counted twice.
        lock (_collisionGate)
        {
            if (other.Rig.Air.Keyed && !(self.Rig.Air.Collided && other.Rig.Air.Collided))
            {
                self.Rig.Air.Collided = true;
                other.Rig.Air.Collided = true;
                _collisionCount++;
            }
        }
    }

    /// <summary>How each station's stack clock is held against the channel and the bracket. Set before <see cref="StartAsync"/>.</summary>
    public TimerHoldPolicy HoldTimers { get; set; }

    /// <summary>T1 expiries seen by both stacks.</summary>
    public long T1Expiries => Caller.T1Expiries + Answerer.T1Expiries;

    /// <summary>
    /// T1 expiries that came before a reply on its way. The frame T1 was timing (the oldest I frame not yet acknowledged, else the last command sent) had been decoded by the peer, and the peer had either not answered it yet
    /// or had answered it before the expiry with a frame that arrived after. An expiry after a decoded frame whose every answer was lost on the air is genuine: nothing was coming, and only the expiry recovers. Defined from what
    /// the two modems decoded and what each stack sent and received, not from either hold policy. See <see cref="Side.WrongT1Expiries"/>.
    /// </summary>
    public long WrongT1Expiries => Caller.WrongT1Expiries + Answerer.WrongT1Expiries;

    /// <summary>I frames sent again by either stack.</summary>
    public long Retransmissions => Caller.Retransmissions + Answerer.Retransmissions;

    /// <summary>I frames sent again after the peer had already decoded the earlier copy.</summary>
    public long UnnecessaryRetransmissions => Caller.UnnecessaryRetransmissions + Answerer.UnnecessaryRetransmissions;

    /// <summary>Command frames with the poll bit set (I and supervisory) sent by either stack.</summary>
    public long Polls => Caller.Polls + Answerer.Polls;

    /// <summary>Overlaps of two key-ups: under <see cref="CollisionModel.Lose"/> each counted once, with both bursts marked lost; under Strict, key-ups that began while the other radio was keyed.</summary>
    public long Collisions => _collisions == CollisionModel.Lose ? Volatile.Read(ref _collisionCount) : Caller.Rig.Air.Overlaps + Answerer.Rig.Air.Overlaps;

    /// <summary>Pump steps of <see cref="BlockMilliseconds"/> in which a stack clock was held by the bracket and not by its channel: the decode window the bracket policy holds through and the channel policy does not, summed over the two stations.</summary>
    public long BracketOnlySteps => Interlocked.Read(ref _bracketOnlySteps);

    /// <summary>The mean, smallest and largest upper reply wait the library gave for a transmitted burst, seconds; zero until one has been sent.</summary>
    public (double Mean, double Min, double Max) ReplyWaits
    {
        get
        {
            lock (_ledger)
            {
                return _replyWaits == 0 ? (0, 0, 0) : (_replyWaitSum / _replyWaits, _replyWaitMin, _replyWaitMax);
            }
        }
    }

    /// <summary>Caller's stack clock. The two stacks' clocks start together and part company only when a hold stops one.</summary>
    public FakeTimeProvider Clock => Caller.Clock;

    private void Watch(Side self, Side peer)
    {
        self.Link.FrameObserved += (sent, frame) => OnFrame(self, peer, sent, frame);
        self.Link.T1Expired += () => OnT1Expired(self, peer);
        self.Link.BurstTransmitted += e => OnBurstTransmitted(self, e);
    }

    private static int Number(object? value) => Convert.ToInt32(value ?? 0, CultureInfo.InvariantCulture);

    private void OnDecoded(Side self, ReceivedEvent e)
    {
        // On the receive thread inside the host's lock, before any modelled delay: the frame has been received by this station.
        if (e.Protocol != LinkProtocol.Ax25Frame || !Ax25Frame.TryParse(e.Datagram.ToArray(), Ax25ParseOptions.Lenient, extended: true, out Ax25Frame? frame) || frame is null)
        {
            return;
        }

        lock (_ledger)
        {
            self.Decoded.Add((++_ordinal, frame.FrameType, Number(frame.Ns), frame.PollFinal));
        }
    }

    private void OnFrame(Side self, Side peer, bool sent, Ax25Frame frame)
    {
        Ax25FrameType type = frame.FrameType;
        bool numbered = type is Ax25FrameType.I or Ax25FrameType.Rr or Ax25FrameType.Rnr or Ax25FrameType.Rej;
        lock (_ledger)
        {
            long ordinal = ++_ordinal;
            var seen = new Seen(ordinal, type, Number(frame.Ns), Number(frame.Nr), numbered, frame.PollFinal, frame.IsCommand);
            (sent ? self.Sent : self.Received).Add(seen);
            if (!sent)
            {
                if (numbered)
                {
                    self.Acknowledge(Number(frame.Nr));
                }

                return;
            }

            if (type == Ax25FrameType.I)
            {
                int ns = Number(frame.Ns);
                if (self.Unacked.Contains(ns))
                {
                    self.Retransmissions++;
                    if (peer.Decoded.Any(d => d.Type == Ax25FrameType.I && d.Ns == ns && d.Ordinal > self.TxOrdinal[ns]))
                    {
                        self.UnnecessaryRetransmissions++;
                    }
                }
                else
                {
                    self.Unacked.Add(ns);
                }

                self.TxOrdinal[ns] = ordinal;
            }

            if (frame.IsCommand && frame.PollFinal)
            {
                self.LastCommand = (ordinal, type);
                if (numbered)
                {
                    self.Polls++;
                }
            }
        }
    }

    private void OnT1Expired(Side self, Side peer)
    {
        lock (_ledger)
        {
            self.T1Expiries++;
            long now = ++_ordinal;
            if (self.Unacked.Count > 0)
            {
                int ns = self.Unacked[0];
                self.Timed.Add(new TimedExpiry(now, Ax25FrameType.I, ns, self.TxOrdinal[ns]));
            }
            else
            {
                (long ordinal, Ax25FrameType type) = self.LastCommand;
                self.Timed.Add(new TimedExpiry(now, type, -1, ordinal));
            }

            self.Expiries.Add(self.Clock.GetUtcNow());
            self.ExpiryBusy.Add(self.BusySeconds);
        }
    }

    private void OnBurstTransmitted(Side self, TransmittedEvent e)
    {
        lock (_ledger)
        {
            self.Transmits.Add((self.Clock.GetUtcNow(), e.ReplyWaitUpperSeconds, self.BusySeconds));
            _replyWaits++;
            _replyWaitSum += e.ReplyWaitUpperSeconds;
            _replyWaitMin = Math.Min(_replyWaitMin, e.ReplyWaitUpperSeconds);
            _replyWaitMax = Math.Max(_replyWaitMax, e.ReplyWaitUpperSeconds);
        }
    }

    public Side Caller { get; }

    public Side Answerer { get; }

    public int? ErasedTransferKeyup { get; private set; }

    /// <summary>Erase the whole first answering burst carrying the start of the requested pattern, including any other frames it shares the burst with.</summary>
    public void LoseFirstTransferBurst()
    {
        byte[] prefix = TestPattern.Make(32);
        Answerer.Rig.Air.OnKey = () =>
        {
            if (ErasedTransferKeyup is null && CarriesTransfer(Answerer.Rig.Requests[^1].Samples, prefix))
            {
                ErasedTransferKeyup = Answerer.Rig.Air.KeyAttempts;
            }
        };
    }

    private static bool CarriesTransfer(float[] audio, byte[] prefix)
    {
        var reader = new HeaderReader();
        foreach (FormatOpening opening in Enum.GetValues<FormatOpening>())
        {
            if (!reader.TryRead(audio, BurstRenderer.DefaultLeadSamples, opening, out BurstHeader header) || header.Kind != BurstKind.Data)
            {
                continue;
            }

            var payload = new byte[PayloadReceiver.PayloadRoom(header)];
            var result = new PayloadReceiver().Receive(audio, BurstRenderer.DefaultLeadSamples, header, reader.Bits, payload);
            if (!result.CheckPassed || !PayloadCodec.TryUnpack(payload.AsSpan(0, result.PayloadBytes), header.Destination == 0, out _, out var frames))
            {
                continue;
            }

            while (frames.TryNext(out var bytes))
            {
                if (Ax25Frame.TryParse(bytes, Ax25ParseOptions.Lenient, extended: true, out var frame) && frame.FrameType == Ax25FrameType.I && frame.Info.Span.StartsWith(prefix))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Asked for each burst a station puts on the air: the standard deviation of white noise added to what the other station hears, 0 for none. Overrides <c>receiverNoise</c>.</summary>
    public Func<Side, int, double>? NoiseFor { get; set; }

    private readonly Random _noise;
    private readonly double _receiverNoise;

    public async Task StartAsync()
    {
        await Caller.StartAsync();
        await Answerer.StartAsync();
    }

    /// <summary>Feeds audio and moves the stack clocks until <paramref name="until"/> holds. <paramref name="until"/> is looked at only when everything is at rest.</summary>
    public async Task PumpAsync(Func<bool> until, string because)
    {
        try
        {
            await PumpCoreAsync(until, because);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{because}: caller {Caller.Link.Transport.Describe()} session rest {Caller.Session.AtRest}; answerer {Answerer.Link.Transport.Describe()} session rest {Answerer.Session.AtRest}");
        }
    }

    /// <summary>
    /// A call of <paramref name="bytes"/> bytes from the caller to the answerer, run to the end of the link; the counters are the bench's, so use one bench per call. Under <see cref="CollisionModel.Strict"/> a collision (two radios keyed at once)
    /// ends the run where it happens: it is counted, recovery from it is not simulated (which radio's audio is written first is the thread scheduler's), and the run is reported as not completed with no throughput, not as a failed transfer.
    /// Under <see cref="CollisionModel.Lose"/> both bursts are lost and the run goes on. Elapsed time is the caller's sample clock; during an overlap each station's clock runs through the other's audio as silence, so overlap time counts twice and a run with collisions reads somewhat slow.
    /// </summary>
    public async Task<TransferResult> TransferAsync(int bytes)
    {
        using var stop = new CancellationTokenSource();
        Task<int> answering = Answerer.Link.AnswerAsync(stop.Token);
        long started = Caller.Rig.Host.SampleCount;
        Task<int> calling = Caller.Link.CallAsync(Answerer.Call, bytes, null, stop.Token);
        bool collided = false;
        try
        {
            await PumpAsync(() => calling.IsCompleted, "the transfer and the link to end");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("two radios on one timeline", StringComparison.Ordinal))
        {
            collided = true;
        }

        int result = 1;
        if (!collided && calling.IsCompleted)
        {
            result = await calling;
        }

        await stop.CancelAsync();
        if (!collided)
        {
            await answering;
        }

        long delivered = Interlocked.Read(ref _deliveredAt);
        bool completed = !collided && result == 0 && delivered >= 0;
        double seconds = completed ? (delivered - started) / (double)SampleRate : 0;
        long collisions = Collisions;
        lock (_ledger)
        {
            return new TransferResult(result, completed, collisions, T1Expiries, WrongT1Expiries, Retransmissions, UnnecessaryRetransmissions, Polls, completed && seconds > 0 ? bytes / seconds : 0, seconds);
        }
    }

    private bool Held(Side side)
    {
        switch (HoldTimers)
        {
            case TimerHoldPolicy.ChannelBusy:
                return side.Rig.Busy;
            case TimerHoldPolicy.Bracket:
                if (!side.Rig.Busy && side.Rig.BracketOpen)
                {
                    Interlocked.Increment(ref _bracketOnlySteps);
                }

                return side.Rig.Busy || side.Rig.BracketOpen;
            default:
                return false;
        }
    }

    private Task PumpCoreAsync(Func<bool> until, string because) =>
        StationRig.PumpAsync(
            [.. Caller.Rests, .. Answerer.Rests],
            () =>
            {
                if (until())
                {
                    return true;
                }

                // Each stack's clock is held by its own station's state alone. A station's channel is busy for the whole of any burst on the air, its own or the peer's, so no stack's clock runs during airtime in either policy:
                // the policies differ only in the window after a burst ends while its decode is still running.
                foreach (Side side in new[] { Caller, Answerer })
                {
                    if (!Held(side))
                    {
                        if (side.Link.Transport.Busy)
                        {
                            lock (_ledger)
                            {
                                side.BusySeconds += BlockMilliseconds / 1000.0;
                            }
                        }

                        side.Clock.Advance(TimeSpan.FromMilliseconds(BlockMilliseconds));
                    }
                }

                return false;
            },
            because,
            Caller.Rig,
            Answerer.Rig);

    public async ValueTask DisposeAsync()
    {
        await Caller.DisposeAsync();
        await Answerer.DisposeAsync();
    }

    private void Hear(Side from, Side to, ReadOnlySpan<float> chunk)
    {
        int keyup = from.Rig.Air.KeyAttempts;
        if (from == Answerer && keyup == ErasedTransferKeyup)
        {
            to.Rig.Channel.ProcessReceive(new float[chunk.Length]);
            return;
        }

        if (_collisions == CollisionModel.Lose)
        {
            if (to.Rig.Air.Keyed)
            {
                // A keyed radio hears nothing, but its clock goes on through the other's audio, as silence, so the two stations' clocks stay equal.
                Interlocked.Increment(ref _deafChunks);
                to.Rig.Channel.ProcessReceive(new float[chunk.Length]);
                return;
            }

            if (from.Rig.Air.Collided)
            {
                Interlocked.Increment(ref _silencedChunks);
                to.Rig.Channel.ProcessReceive(new float[chunk.Length]);
                return;
            }

            Interlocked.Increment(ref _heardChunks);
        }

        double sigma = NoiseFor?.Invoke(from, keyup) ?? _receiverNoise;
        if (sigma > 0)
        {
            // The rig's air is clean; a path that gets worse is white noise on what is heard. Under the timeline lock, so one thread draws at a time.
            float[] noisy = chunk.ToArray();
            for (int i = 0; i < noisy.Length; i++)
            {
                double u1 = 1.0 - _noise.NextDouble();
                double u2 = _noise.NextDouble();
                noisy[i] += (float)(sigma * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
            }

            to.Rig.Channel.ProcessReceive(noisy);
            return;
        }

        to.Rig.Channel.ProcessReceive(chunk);
    }

    internal sealed class Side : IAsyncDisposable
    {
        private readonly List<string> _lines = [];

        public Side(string call, int seed, int channelSeed, DateTimeOffset epoch, int decodeDelaySamples, Func<int>? decodeDelaySource, bool t1FromReplyWait, Action<ReceivedEvent> decoded, bool lags = false)
        {
            Call = call;
            Clock = new FakeTimeProvider(epoch);
            LinkTime = lags ? new LaggingTime(Clock) : Clock;
            Rig = new StationRig(seed: seed, cold: true, decodeDelaySamples: decodeDelaySamples, decodeDelaySource: decodeDelaySource, decoded: decoded, channelSeed: channelSeed);
            Log = new StampedLog(Clock, line => { lock (_lines) { _lines.Add(line); } });
            Session = new ToolSession(Rig.Host, call, null, false, true, Log, Clock) { Ax25Mode = true };
            Session.Start().Should().BeNull();
            Link = new Ax25Link(Rig.Host, call, LinkTime, Log) { T1FromReplyWait = t1FromReplyWait };

            // Two sources, not one combined: each signal is awaited on its own, so none collects a continuation at every look.
            Rests = [new RestSource(() => Link.Transport.AtRest, Link.Transport.Changed), new RestSource(() => Session.AtRest, Session.Changed)];
        }

        public string Call { get; }

        /// <summary>The clock the stack is given: <see cref="Clock"/>, or one whose wall time can be made to run behind its timers.</summary>
        public TimeProvider LinkTime { get; }

        /// <summary>This station's own stack clock.</summary>
        public FakeTimeProvider Clock { get; }

        public StationRig Rig { get; }

        public StampedLog Log { get; }

        public ToolSession Session { get; }

        public Ax25Link Link { get; }

        public RestSource[] Rests { get; }

        // The bench's ledger, all under its lock.
        internal List<(long Ordinal, Ax25FrameType Type, int Ns, bool PollFinal)> Decoded { get; } = [];

        internal Dictionary<int, long> TxOrdinal { get; } = [];

        internal List<int> Unacked { get; } = [];

        internal (long Ordinal, Ax25FrameType Type) LastCommand { get; set; }

        internal long T1Expiries { get; set; }

        /// <summary>
        /// This stack's T1 expiries that came before a reply on its way (see <see cref="Ax25Bench.WrongT1Expiries"/>), worked out from the ledger as it stands, so an answer that arrives after the expiry is counted when it
        /// arrives. For each expiry: did the peer decode the frame T1 was timing before the expiry? If not, the expiry is not wrong. If it did, which answers to it (frames whose N(R) acknowledges the I frame, or F responses to
        /// the command) did the peer send between decoding it and the expiry? None: the answer was still to come, so wrong. Some: wrong if any of them reached this stack, before or after the expiry; if all were lost, not wrong.
        /// </summary>
        internal long WrongT1Expiries
        {
            get
            {
                lock (LedgerLock)
                {
                    return Timed.Count(IsWrong);
                }
            }
        }

        private bool IsWrong(TimedExpiry expiry)
        {
            Side peer = Peer!;
            bool command = expiry.Type != Ax25FrameType.I;
            if (command && expiry.SentOrdinal <= 0)
            {
                return false;
            }

            long decodedAt = peer.Decoded
                .Where(d => d.Ordinal > expiry.SentOrdinal && d.Ordinal < expiry.Ordinal && d.Type == expiry.Type && (command ? d.PollFinal : d.Ns == expiry.Ns))
                .Select(d => d.Ordinal)
                .DefaultIfEmpty(-1)
                .Min();
            if (decodedAt < 0)
            {
                return false;
            }

            bool Answers(Seen f) => command ? f.PollFinal && !f.IsCommand : f.Numbered && Acknowledges(f.Nr, expiry.Ns);
            List<Seen> answered = [.. peer.Sent.Where(f => f.Ordinal > decodedAt && f.Ordinal < expiry.Ordinal && Answers(f))];
            if (answered.Count == 0)
            {
                return true;
            }

            // A frame this stack received is the latest one the peer sent with the same content before it arrived. It answered before the expiry if that is one of the answers above.
            foreach (Seen got in Received.Where(f => f.Ordinal > answered[0].Ordinal && Answers(f)))
            {
                Seen source = peer.Sent.LastOrDefault(f => f.Ordinal < got.Ordinal && f.SameFrame(got));
                if (answered.Contains(source))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>True when N(R) <paramref name="nr"/> acknowledges the I frame numbered <paramref name="ns"/> (modulo 128, within half the sequence space).</summary>
        private static bool Acknowledges(int nr, int ns) => ((nr - ns + 128) % 128) is >= 1 and <= 64;

        /// <summary>The peer station, for <see cref="WrongT1Expiries"/>. Set by the bench.</summary>
        internal Side? Peer { get; set; }

        /// <summary>The bench's ledger lock, for <see cref="WrongT1Expiries"/>. Set by the bench.</summary>
        internal Lock LedgerLock { get; set; } = new();

        /// <summary>Every frame this stack sent, in ledger order.</summary>
        internal List<Seen> Sent { get; } = [];

        /// <summary>Every frame this stack received, in ledger order.</summary>
        internal List<Seen> Received { get; } = [];

        /// <summary>What each T1 expiry was timing, in ledger order.</summary>
        internal List<TimedExpiry> Timed { get; } = [];

        internal long Retransmissions { get; set; }

        internal long UnnecessaryRetransmissions { get; set; }

        internal long Polls { get; set; }

        /// <summary>The stack-clock time of each T1 expiry.</summary>
        internal List<DateTimeOffset> Expiries { get; } = [];

        /// <summary>The stack-clock time each burst was reported transmitted, and the upper reply wait it came with.</summary>
        internal List<(DateTimeOffset At, double ReplyWaitUpperSeconds, double BusySeconds)> Transmits { get; } = [];

        /// <summary>The seconds this station's stack clock has run while its transport said busy (the stack holds T1 then), as of each T1 expiry in <see cref="Expiries"/> and as of each burst in <see cref="Transmits"/>.</summary>
        internal List<double> ExpiryBusy { get; } = [];

        /// <summary>Stack-clock seconds that passed while the transport was busy, counted in the bench's steps.</summary>
        internal double BusySeconds { get; set; }

        /// <summary>An acknowledgement up to but not including <paramref name="nr"/> reached the stack.</summary>
        internal void Acknowledge(int nr)
        {
            int at = Unacked.IndexOf(nr);
            if (at > 0)
            {
                Unacked.RemoveRange(0, at);
            }
            else if (at < 0 && Unacked.Count > 0 && nr == (Unacked[^1] + 1) % 128)
            {
                Unacked.Clear();
            }
        }
        public async Task StartAsync()
        {
            await Link.StartAsync();
            Rig.StartTransmitter();
        }

        public async Task<string[]> LinesAsync()
        {
            await Log.DisposeAsync();
            lock (_lines)
            {
                return [.. _lines];
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Link.DisposeAsync();
            await Session.DisposeAsync();
            await Log.DisposeAsync();
            await Rig.DisposeAsync();
        }
    }
}

/// <summary>Lines for an interactive call, given by the test when everything is at rest. A line given is taken up inline: the call sends it before <see cref="Say"/> returns.</summary>
internal sealed class ScriptedReader : TextReader
{
    private readonly Queue<string> _waiting = [];
    private TaskCompletionSource<string?>? _wanted;

    public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        lock (_waiting)
        {
            if (_waiting.TryDequeue(out string? line))
            {
                return new ValueTask<string?>(line);
            }

            _wanted = new TaskCompletionSource<string?>();
            return new ValueTask<string?>(_wanted.Task);
        }
    }

    public void Say(string line)
    {
        TaskCompletionSource<string?>? wanted;
        lock (_waiting)
        {
            wanted = _wanted;
            _wanted = null;
            if (wanted is null)
            {
                _waiting.Enqueue(line);
                return;
            }
        }

        wanted.TrySetResult(line);
    }
}

/// <summary>A clock whose timers are the inner clock's but whose wall time can be made to lag it, as a tick clock and the wall clock can disagree (an NTP step).</summary>
internal sealed class LaggingTime(TimeProvider inner) : TimeProvider
{
    public TimeSpan Lag { get; set; }

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() - Lag;

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => inner.CreateTimer(callback, state, dueTime, period);
}

/// <summary>A frame a stack sent or received, as the ledger saw it.</summary>
internal readonly record struct Seen(long Ordinal, Ax25FrameType Type, int Ns, int Nr, bool Numbered, bool PollFinal, bool IsCommand)
{
    /// <summary>True when <paramref name="other"/> carries the same frame, wherever and whenever it was seen.</summary>
    public bool SameFrame(Seen other) => Type == other.Type && Ns == other.Ns && Nr == other.Nr && PollFinal == other.PollFinal && IsCommand == other.IsCommand;
}

/// <summary>What a T1 expiry was timing: the oldest unacknowledged I frame (<paramref name="Ns"/>) or the last command sent (<paramref name="Type"/>), and the ledger ordinal it was sent at.</summary>
internal readonly record struct TimedExpiry(long Ordinal, Ax25FrameType Type, int Ns, long SentOrdinal);
