using AwesomeAssertions;
using M0LTE.OfdmFm;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25;
using Packet.Core;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.OfdmFmTool.Ax25;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.OfdmFmTool;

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
internal enum TimerHoldPolicy
{
    /// <summary>The stack clock always advances.</summary>
    None,

    /// <summary>The stack clock stops while the channel is busy: the PH-BUSY timer hold on carrier sense alone.</summary>
    ChannelBusy,

    /// <summary>The stack clock stops while the channel is busy or a burst from the peer is still being decoded (Receiving to BurstFinished).</summary>
    Bracket,
}

internal sealed class Ax25Bench : IAsyncDisposable
{
    private const int BlockMilliseconds = 20;
    private readonly Lock _timeline = new();
    private long _t1Expiries;
    private long _wrongT1Expiries;
    private long _bracketClearSteps;
    private long _replyWaits;
    private double _replyWaitSum;
    private double _replyWaitMin = double.PositiveInfinity;
    private double _replyWaitMax;

    public Ax25Bench(int noiseSeed = 5, int decodeDelaySamples = 0, bool t1FromReplyWait = false)
    {
        _noise = new Random(noiseSeed);
        Clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Caller = new Side("G4ABC-1", 11, Clock, decodeDelaySamples, t1FromReplyWait);
        Answerer = new Side("M0XYZ-1", 12, Clock, decodeDelaySamples, t1FromReplyWait);
        Caller.Rig.Air.Timeline = _timeline;
        Answerer.Rig.Air.Timeline = _timeline;
        Caller.Rig.Air.Radiated = chunk => Hear(Caller, Answerer, chunk);
        Answerer.Rig.Air.Radiated = chunk => Hear(Answerer, Caller, chunk);
        Caller.Link.T1Expired += () => OnT1Expired(Caller);
        Answerer.Link.T1Expired += () => OnT1Expired(Answerer);
        if (t1FromReplyWait)
        {
            Caller.Rig.Host.Transmitted += e => OnReplyWait(Caller, e);
            Answerer.Rig.Host.Transmitted += e => OnReplyWait(Answerer, e);
        }
    }

    /// <summary>How the stack clock is held against the channel and the bracket. Set before <see cref="StartAsync"/>.</summary>
    public TimerHoldPolicy HoldTimers { get; set; }

    /// <summary>T1 expiries seen by both stacks.</summary>
    public long T1Expiries => Interlocked.Read(ref _t1Expiries);

    /// <summary>T1 expiries seen while the stack's own station had an open bracket, so a reply from the peer was being received or decoded: the wrong ones the bracket is meant to remove.</summary>
    public long WrongT1Expiries => Interlocked.Read(ref _wrongT1Expiries);

    /// <summary>Pump steps of <see cref="BlockMilliseconds"/> spent with a bracket open and the channel clear: the decode window the bracket policy holds the stack clock through and the channel policy does not.</summary>
    public long BracketClearSteps => Interlocked.Read(ref _bracketClearSteps);

    /// <summary>The mean, smallest and largest upper reply wait the library gave for a transmitted burst, seconds; zero until one has been sent.</summary>
    public (double Mean, double Min, double Max) ReplyWaits
    {
        get
        {
            long count = Interlocked.Read(ref _replyWaits);
            return count == 0 ? (0, 0, 0) : (Volatile.Read(ref _replyWaitSum) / count, Volatile.Read(ref _replyWaitMin), Volatile.Read(ref _replyWaitMax));
        }
    }

    private void OnReplyWait(Side side, TransmittedEvent e)
    {
        side.Link.SetT1FromReplyWait(e);
        Interlocked.Increment(ref _replyWaits);
        lock (_timeline)
        {
            _replyWaitSum += e.ReplyWaitUpperSeconds;
            _replyWaitMin = Math.Min(_replyWaitMin, e.ReplyWaitUpperSeconds);
            _replyWaitMax = Math.Max(_replyWaitMax, e.ReplyWaitUpperSeconds);
        }
    }

    private void OnT1Expired(Side self)
    {
        Interlocked.Increment(ref _t1Expiries);
        if (self.Rig.BracketOpen)
        {
            Interlocked.Increment(ref _wrongT1Expiries);
        }
    }

    public FakeTimeProvider Clock { get; }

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

    /// <summary>Asked for each burst a station puts on the air: the standard deviation of white noise added to what the other station hears, 0 for none. Fixed seed; the noise only has to be there.</summary>
    public Func<Side, int, double>? NoiseFor { get; set; }

    private readonly Random _noise;

    public async Task StartAsync()
    {
        await Caller.StartAsync();
        await Answerer.StartAsync();
    }

    /// <summary>Feeds audio and moves the stack clock until <paramref name="until"/> holds. <paramref name="until"/> is looked at only when everything is at rest.</summary>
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

    private bool TimersHeld()
    {
        if (HoldTimers == TimerHoldPolicy.None)
        {
            return false;
        }

        bool busy = Caller.Rig.Busy || Answerer.Rig.Busy;
        return HoldTimers == TimerHoldPolicy.ChannelBusy ? busy : busy || Caller.Rig.BracketOpen || Answerer.Rig.BracketOpen;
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

                bool busy = Caller.Rig.Busy || Answerer.Rig.Busy;
                bool bracket = Caller.Rig.BracketOpen || Answerer.Rig.BracketOpen;
                if (bracket && !busy)
                {
                    Interlocked.Increment(ref _bracketClearSteps);
                }

                if (!TimersHeld())
                {
                    Clock.Advance(TimeSpan.FromMilliseconds(BlockMilliseconds));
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

        double sigma = NoiseFor?.Invoke(from, keyup) ?? 0;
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

        public Side(string call, int seed, TimeProvider clock, int decodeDelaySamples = 0, bool t1FromReplyWait = false)
        {
            Call = call;
            Rig = new StationRig(seed: seed, cold: true, decodeDelaySamples: decodeDelaySamples);
            Log = new StampedLog(clock, line => { lock (_lines) { _lines.Add(line); } });
            Session = new ToolSession(Rig.Host, call, null, false, true, Log, clock) { Ax25Mode = true };
            Session.Start().Should().BeNull();
            Link = new Ax25Link(Rig.Host, Rig.Channel, call, clock, Log) { T1FromReplyWait = t1FromReplyWait };

            // Two sources, not one combined: each signal is awaited on its own, so none collects a continuation at every look.
            Rests = [new RestSource(() => Link.Transport.AtRest, Link.Transport.Changed), new RestSource(() => Session.AtRest, Session.Changed)];
        }

        public string Call { get; }

        public StationRig Rig { get; }

        public StampedLog Log { get; }

        public ToolSession Session { get; }

        public Ax25Link Link { get; }

        public RestSource[] Rests { get; }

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
