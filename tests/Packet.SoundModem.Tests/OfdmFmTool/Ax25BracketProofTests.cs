using System.Globalization;
using AwesomeAssertions;
using Xunit;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// Story 2.1a of the link-tuneables design (packet-net/pdn-soundmodem#1027): with the decode delayed on the sample clock, does holding a stack's timers on its own station's Receiving to BurstFinished bracket
/// prevent T1 expiries that holding them on ChannelBusy alone does not?
/// The transfers are two AX.25 stacks over the two-station rig. Each stack's clock is held by its own station only. A T1 expiry is counted wrong (unnecessary) from the two modems' record of what they decoded, not from
/// either hold: the frame T1 was timing had already been decoded by the peer. The seed drives both stations' random sources and a small receiver noise.
/// </summary>
public class Ax25BracketProofTests
{
    private const int Rate = 48000;
    private const int Bytes = 20000;

    /// <summary>
    /// White noise on what each station hears. With the rig's CSMA persistence at 255 and no losses every seed runs the same schedule, whatever its random sources, so the noise is what makes seeds differ: a few bursts in a transfer fail to decode.
    /// 0.017 is the lowest level tried (0.002, 0.006, 0.012, 0.015, 0.017) at which all of seeds 1 to 8 differ at a 0 s decode delay and all complete; it was fixed before any policy was compared.
    /// </summary>
    private const double Noise = 0.017;

    /// <summary>The measured Raspberry Pi 4 receive time over the burst's airtime (M0LTE.OfdmFm#71).</summary>
    private const double PiFactor = 1.339;

    /// <summary>The grid models collisions: both overlapping bursts are lost and the stacks retry, so no run is cut short and the means have no survivor bias.</summary>
    private const CollisionModel Model = CollisionModel.Lose;

    private static bool Gated => Environment.GetEnvironmentVariable("SM_BRACKET_GATE") == "1";

    private static readonly (string Name, int Samples, double Factor)[] Delays =
    [
        ("0 s", 0, 0),
        ("1 s", Rate, 0),
        ("3 s", 3 * Rate, 0),
        ("1.339 x airtime", 0, PiFactor),
    ];

    private static async Task<TransferResult> OneAsync(int seed, (string Name, int Samples, double Factor) delay, TimerHoldPolicy policy, CollisionModel collisions = CollisionModel.Strict, bool sharedCarrier = true)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, decodeDelaySamples: delay.Samples, t1FromReplyWait: true, stationSeed: seed, decodeDelayAirtimeFactor: delay.Factor, receiverNoise: Noise, collisions: collisions, sharedCarrier: sharedCarrier);
        bench.HoldTimers = policy;
        await bench.StartAsync();
        return await bench.TransferAsync(Bytes);
    }

    private static void HoldsOnEveryRun(TransferResult run, CollisionModel collisions)
    {
        run.WrongT1Expiries.Should().BeLessThanOrEqualTo(run.T1Expiries);
        run.UnnecessaryRetransmissions.Should().BeLessThanOrEqualTo(run.Retransmissions);
        if (run.Completed)
        {
            run.Result.Should().Be(0, "a completed run delivered every byte undamaged");
            if (collisions == CollisionModel.Strict)
            {
                run.Collisions.Should().Be(0, "a strict run that saw an overlap was ended there");
            }

            run.BytesPerSecond.Should().BeGreaterThan(0);
        }
        else
        {
            run.BytesPerSecond.Should().Be(0, "a run that did not complete has no throughput to report");
        }
    }

    [Fact]
    public async Task Each_T1_uses_the_reply_wait_of_the_burst_that_carried_its_frame_and_a_lost_burst_is_a_genuine_expiry()
    {
        // One burst of the transfer is lost, so a T1 really runs out. Its length must be the wait the library gave for the burst that carried the frame (the TransmittedEvent's upper reply wait, applied before the stack's
        // completion re-arms T1), not the previous burst's, which is what a handler subscribed after the link's would give. The waits must differ between bursts or the check could not tell the two apart.
        await using var bench = new Ax25Bench(t1FromReplyWait: true);
        bench.LoseFirstTransferBurst();
        await bench.StartAsync();
        TransferResult run = await bench.TransferAsync(Bytes);

        run.Completed.Should().BeTrue();
        run.T1Expiries.Should().BeGreaterThan(0, "a lost burst makes T1 run out");
        run.WrongT1Expiries.Should().BeLessThan(run.T1Expiries, "the expiry after a lost burst is genuine: the peer never decoded the frame");
        (double mean, double min, double max) = bench.ReplyWaits;
        max.Should().BeGreaterThan(min, "the bursts of one transfer carry different reply waits, or this test would not tell the burst's own wait from the previous one's");

        int checkedExpiries = 0;
        foreach (Ax25Bench.Side side in new[] { bench.Caller, bench.Answerer })
        {
            for (int e = 0; e < side.Expiries.Count; e++)
            {
                DateTimeOffset expiry = side.Expiries[e];
                double busyAtExpiry = side.ExpiryBusy[e];

                // T1 is armed when the burst's transmission is reported and runs that burst's own wait on the stack clock, but not while the stack holds it: the transport's busy time between the report and the expiry (counted in the
                // bench's 20 ms steps, so to within a step either side) is not part of the wait. The expiry is the report's time plus that wait plus that busy time, to within a clock step.
                side.Transmits.Where(t => (expiry - t.At).TotalSeconds - (busyAtExpiry - t.BusySeconds) - t.ReplyWaitUpperSeconds is >= -0.041 and <= 0.041).Should().NotBeEmpty($"the expiry at {expiry:HH:mm:ss.fff} on {side.Call} follows a burst by exactly that burst's own reply wait, less the time the stack held its timers");
                checkedExpiries++;
            }
        }

        checkedExpiries.Should().Be((int)run.T1Expiries);
        Console.WriteLine($"BRACKET reply-wait check: expiries={run.T1Expiries} wrong={run.WrongT1Expiries} waits mean/min/max={mean:0.00}/{min:0.00}/{max:0.00}");
    }

    [Fact]
    public async Task The_seed_changes_the_run()
    {
        Assert.SkipWhen(!Gated, "set SM_BRACKET_GATE=1: the seeded bracket proof for story 2.1a");
        var runs = new List<TransferResult>();
        for (int seed = 1; seed <= 8; seed++)
        {
            TransferResult run = await OneAsync(seed, Delays[0], TimerHoldPolicy.Bracket);
            runs.Add(run);
            Console.WriteLine($"BRACKET seeds delay=0 s policy=Bracket seed={seed} completed={run.Completed} result={run.Result} collisions={run.Collisions} seconds={run.Seconds:0.000} bps={run.BytesPerSecond:0.0} t1={run.T1Expiries} retx={run.Retransmissions} polls={run.Polls}");
        }

        runs.Select(r => (r.Seconds, r.Retransmissions, r.T1Expiries, r.Polls)).Distinct().Count().Should().BeGreaterThan(1, "eight seeds are not one run repeated");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public async Task The_bracket_is_compared_with_the_channel_hold_at_each_decode_delay(int delayIndex, bool sharedCarrier)
    {
        Assert.SkipWhen(!Gated, "set SM_BRACKET_GATE=1: the seeded bracket proof for story 2.1a");
        Assert.SkipWhen(sharedCarrier && Environment.GetEnvironmentVariable("SM_BRACKET_ONLY") == "deaf", "SM_BRACKET_ONLY=deaf: only the rows without the shared carrier");
        var delay = Delays[delayIndex];
        foreach (TimerHoldPolicy policy in new[] { TimerHoldPolicy.ChannelBusy, TimerHoldPolicy.Bracket })
        {
            var runs = new List<TransferResult>();
            for (int seed = 1; seed <= 32; seed++)
            {
                TransferResult run = await OneAsync(seed, delay, policy, Model, sharedCarrier);
                runs.Add(run);
                HoldsOnEveryRun(run, Model);
                Console.WriteLine($"BRACKET carrier={sharedCarrier} delay={delay.Name} policy={policy} seed={seed} completed={run.Completed} result={run.Result} collisions={run.Collisions} t1={run.T1Expiries} wrong={run.WrongT1Expiries} retx={run.Retransmissions} unnecessaryRetx={run.UnnecessaryRetransmissions} polls={run.Polls} seconds={run.Seconds:0.000} bps={run.BytesPerSecond:0.0}");
            }

            var completed = runs.Where(r => r.Completed).ToList();
            string bps = completed.Count == 0 ? "n/a" : completed.Average(r => r.BytesPerSecond).ToString("0.0", CultureInfo.InvariantCulture);
            Console.WriteLine(
                $"BRACKET-TOTAL carrier={sharedCarrier} delay={delay.Name} policy={policy} seeds=32 wrong={runs.Sum(r => r.WrongT1Expiries)} t1={runs.Sum(r => r.T1Expiries)} retx={runs.Sum(r => r.Retransmissions)} unnecessaryRetx={runs.Sum(r => r.UnnecessaryRetransmissions)} polls={runs.Sum(r => r.Polls)} "
                + $"collisions={runs.Sum(r => r.Collisions)} collidedRuns={runs.Count(r => r.Collisions > 0)} completed={completed.Count} notCompleted={runs.Count - completed.Count} bpsMeanOfCompleted={bps}");
        }
    }
}
