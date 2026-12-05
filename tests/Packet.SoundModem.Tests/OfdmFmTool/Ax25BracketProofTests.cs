using AwesomeAssertions;
using Packet.SoundModem.OfdmFmTool;
using Xunit;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// Story 2.1a of the link-tuneables design (packet-net/pdn-soundmodem#1027): with the decode deliberately delayed on the sample clock, does the Receiving to BurstFinished bracket remove the T1 expiries that fire while a reply is still being decoded?
/// The simulated transfers are two AX.25 stacks over the two-station rig; the stack clock is held on the channel alone, or on the channel and the bracket, and a wrong T1 expiry is one raised while the stack's own station has a bracket open (a reply is being received or decoded).
/// </summary>
public class Ax25BracketProofTests
{
    private const int Rate = 48000;
    private const int Bytes = 20000;

    private static bool Gated => Environment.GetEnvironmentVariable("SM_BRACKET_GATE") == "1";

    private sealed record Run(int Seed, int Result, long T1, long Wrong, long WindowSteps, bool CallerOpen, bool AnswererOpen);

    private static async Task<Run> OneAsync(int seed, int delaySeconds, TimerHoldPolicy policy)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, decodeDelaySamples: delaySeconds * Rate);
        bench.HoldTimers = policy;
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", Bytes, null, stop.Token);
        await bench.PumpAsync(() => calling.IsCompleted, "the transfer and the link to end");
        int result = await calling;
        stop.Cancel();
        await answering;
        return new Run(seed, result, bench.T1Expiries, bench.WrongT1Expiries, bench.BracketClearSteps, bench.Caller.Rig.BracketOpen, bench.Answerer.Rig.BracketOpen);
    }

    [Fact]
    public async Task The_T1_counter_sees_a_real_expiry_when_a_burst_is_lost()
    {
        Assert.SkipWhen(!Gated, "set SM_BRACKET_GATE=1: the seeded bracket proof for story 2.1a");
        await using var bench = new Ax25Bench();
        bench.LoseFirstTransferBurst();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", Bytes, null, stop.Token);
        await bench.PumpAsync(() => calling.IsCompleted, "the transfer to complete after the lost burst");
        (await calling).Should().Be(0);
        stop.Cancel();
        await answering;

        bench.T1Expiries.Should().BeGreaterThan(0, "a lost burst makes T1 run out");
        Console.WriteLine($"BRACKET sanity t1={bench.T1Expiries} wrong={bench.WrongT1Expiries}");
    }

    [Fact]
    public async Task The_thirty_two_seed_grid_has_the_same_answer()
    {
        Assert.SkipWhen(!Gated, "set SM_BRACKET_GATE=1: the seeded bracket proof for story 2.1a");
        foreach (int delaySeconds in new[] { 0, 1, 3 })
        {
            foreach (TimerHoldPolicy policy in new[] { TimerHoldPolicy.ChannelBusy, TimerHoldPolicy.Bracket })
            {
                long t1 = 0;
                long wrong = 0;
                long clear = 0;
                for (int seed = 1; seed <= 32; seed++)
                {
                    Run run = await OneAsync(seed, delaySeconds, policy);
                    run.Result.Should().Be(0, $"delay {delaySeconds}, {policy}, seed {seed}: the transfer completes");
                    t1 += run.T1;
                    wrong += run.Wrong;
                    clear += run.WindowSteps;
                }

                Console.WriteLine($"BRACKET-GRID delay={delaySeconds} policy={policy} seeds=32 t1={t1} wrong={wrong} windowS={clear * 0.02:0.00}");
                if (policy == TimerHoldPolicy.Bracket)
                {
                    wrong.Should().Be(0, $"delay {delaySeconds}: the bracket leaves no wrong T1 expiry over 32 seeds");
                }
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task The_bracket_is_compared_with_the_channel_hold_at_each_decode_delay(int delaySeconds)
    {
        Assert.SkipWhen(!Gated, "set SM_BRACKET_GATE=1: the seeded bracket proof for story 2.1a");

        foreach (TimerHoldPolicy policy in new[] { TimerHoldPolicy.ChannelBusy, TimerHoldPolicy.Bracket })
        {
            var runs = new List<Run>();
            for (int seed = 1; seed <= 8; seed++)
            {
                Run run = await OneAsync(seed, delaySeconds, policy);
                runs.Add(run);
                Console.WriteLine($"BRACKET delay={delaySeconds} policy={policy} seed={seed} result={run.Result} t1={run.T1} wrong={run.Wrong} windowS={run.WindowSteps * 0.02:0.00} callerOpen={run.CallerOpen} answererOpen={run.AnswererOpen}");
            }

            runs.Should().OnlyContain(r => r.Result == 0, $"{policy}: every seed's byte count arrived undamaged");
            runs.Should().OnlyContain(r => !r.CallerOpen && !r.AnswererOpen, $"{policy}: every bracket closed");
            long wrong = runs.Sum(r => r.Wrong);
            Console.WriteLine($"BRACKET-SUM delay={delaySeconds} policy={policy} t1={runs.Sum(r => r.T1)} wrong={wrong} windowS={runs.Sum(r => r.WindowSteps) * 0.02:0.00}");
            if (policy == TimerHoldPolicy.Bracket)
            {
                wrong.Should().Be(0, $"delay {delaySeconds}: the bracket leaves no T1 expiry while a reply is being decoded");
            }
        }
    }
}
