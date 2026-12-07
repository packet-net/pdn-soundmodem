using System.Globalization;
using Packet.SoundModem.Modems.OfdmFmStation;
using M0LTE.OfdmFm;
using Xunit;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// Story 2.4 and its follow-up (packet-net/pdn-soundmodem, phase B6): with the stack holding T1 while the transport is busy, does a T1 of the upper reply wait plus 1.5 s do better than the upper reply wait plus a full reply
/// burst plus our decode of it? Both rules go through the same bench, seed by seed, and every row is printed; the verdict is read from the rows. Gated because it is minutes of sample-clock audio.
/// Set SM_T1_GATE=1; SM_T1_MIN and SM_T1_MAX bound the seeds (1 to 8 by default, 32 for the grid), SM_T1_ONLY lists the scenarios to run. The seeds are the bench's, each given to both rules, never chosen.
/// </summary>
public class LinkTunerT1GateTests
{
    private const double Noise = 0.017;
    private const double PiFactor = 1.339;
    private const int Rate = 48000;

    private static readonly Func<double, double, TimeSpan> Old = (upper, back) =>
    {
        // The rule before B6, with the station's 2.5 s burst ceiling and the 0.5 s lead-in and opening spelled out.
        double fullBurst = Math.Max(2.5, ((LinkTuner.FrameBytes + 2) * 8 / back) + 0.5);
        return TimeSpan.FromSeconds(Math.Max(0, upper) + fullBurst + (ReplyWait.PeerDecodeFactor * fullBurst));
    };

    private static readonly Func<double, double, TimeSpan> New = (upper, _) => LinkTuner.Timer(upper);

    private static bool Gated => Environment.GetEnvironmentVariable("SM_T1_GATE") == "1";

    private static int MinSeed => int.TryParse(Environment.GetEnvironmentVariable("SM_T1_MIN"), CultureInfo.InvariantCulture, out int n) ? n : 1;

    private static bool Wanted(string scenario) => Environment.GetEnvironmentVariable("SM_T1_ONLY") is not { Length: > 0 } only || only.Split(',').Contains(scenario);

    private static int MaxSeed => int.TryParse(Environment.GetEnvironmentVariable("SM_T1_MAX"), CultureInfo.InvariantCulture, out int n) ? n : 8;

    private static async Task<TransferResult> OneAsync(string scenario, int seed, Func<double, double, TimeSpan> rule)
    {
        Ax25Bench bench = scenario switch
        {
            "clean" or "stepped" => new Ax25Bench(noiseSeed: seed, stationSeed: seed),
            "noise-d0" => new Ax25Bench(noiseSeed: seed, stationSeed: seed, receiverNoise: Noise, collisions: CollisionModel.Lose),
            "noise-d1s" => new Ax25Bench(noiseSeed: seed, decodeDelaySamples: Rate, stationSeed: seed, receiverNoise: Noise, collisions: CollisionModel.Lose),
            "noise-d1.339" => new Ax25Bench(noiseSeed: seed, stationSeed: seed, decodeDelayAirtimeFactor: PiFactor, receiverNoise: Noise, collisions: CollisionModel.Lose),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        await using (bench)
        {
            bench.Caller.Link.TimerRule = rule;
            bench.Answerer.Link.TimerRule = rule;
            await bench.StartAsync();
            if (scenario == "stepped")
            {
                bench.NoiseFor = (side, keyup) => ReferenceEquals(side, bench.Answerer) && keyup >= 4 ? 0.1 : 0;
            }

            return await bench.TransferAsync(scenario == "stepped" ? 5000 : 20000);
        }
    }

    private static string Row(string scenario, int seed, string rule, TransferResult r) =>
        $"T1GATE {scenario} seed={seed} rule={rule} completed={r.Completed} result={r.Result} collisions={r.Collisions} t1={r.T1Expiries} wrong={r.WrongT1Expiries} retx={r.Retransmissions} unnecessary={r.UnnecessaryRetransmissions} polls={r.Polls} seconds={r.Seconds.ToString("0.000", CultureInfo.InvariantCulture)} bps={r.BytesPerSecond.ToString("0.00", CultureInfo.InvariantCulture)}";

    [Theory]
    [InlineData("clean")]
    [InlineData("stepped")]
    [InlineData("noise-d0")]
    [InlineData("noise-d1s")]
    [InlineData("noise-d1.339")]
    public async Task One_way_transfers_old_rule_against_new_rule_on_each_seed(string scenario)
    {
        Assert.SkipWhen(!Gated, "set SM_T1_GATE=1: the T1 gate for phase B6");
        Assert.SkipWhen(!Wanted(scenario), "SM_T1_ONLY names other scenarios");
        for (int seed = MinSeed; seed <= MaxSeed; seed++)
        {
            TransferResult old = await OneAsync(scenario, seed, Old);
            TransferResult now = await OneAsync(scenario, seed, New);
            Console.WriteLine(Row(scenario, seed, "old", old));
            Console.WriteLine(Row(scenario, seed, "new", now));
        }
    }

    [Fact]
    public async Task Two_way_transfers_old_rule_against_new_rule_on_each_seed()
    {
        Assert.SkipWhen(!Gated, "set SM_T1_GATE=1: the T1 gate for phase B6");
        Assert.SkipWhen(!Wanted("twoway"), "SM_T1_ONLY names other scenarios");
        for (int seed = MinSeed; seed <= MaxSeed; seed++)
        {
            foreach ((string name, Func<double, double, TimeSpan> rule) in new[] { ("old", Old), ("new", New) })
            {
                var r = await LinkTunerTransferTests.RunTwoWayAsync(seed, legacy: false, bench =>
                {
                    bench.Caller.Link.TimerRule = rule;
                    bench.Answerer.Link.TimerRule = rule;
                });
                Console.WriteLine(
                    $"T1GATE twoway seed={seed} rule={name} completed={r.Completed} collisions={r.Collisions} "
                    + $"caller t1={r.CallerT1Expiries} wrong={r.CallerWrongExpiries} retx={r.CallerRetransmissions} polls={r.CallerPolls} bps={r.CallerBytesPerSecond.ToString("0.00", CultureInfo.InvariantCulture)} "
                    + $"answerer t1={r.AnswererT1Expiries} wrong={r.AnswererWrongExpiries} retx={r.AnswererRetransmissions} polls={r.AnswererPolls} bps={r.AnswererBytesPerSecond.ToString("0.00", CultureInfo.InvariantCulture)}");
            }
        }
    }
}
