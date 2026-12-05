using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// The tool's simulated AX.25 transfers with the tuner using the modem's burst room and reply wait against the arithmetic it replaced. The seed drives the station's own randomness, a small
/// path gain and the noise, so the runs differ; every seed is reported. The one-way transfer compares the data sender's T1 expiries, repeats and polls; the two-way transfer has both ends
/// sending I frames and measures the delivered bytes each way.
/// </summary>
[Collection(nameof(LinkTunerTransferTests))]
public class LinkTunerTransferTests
{
    private const int Bytes = 20000;

    [Fact]
    public async Task A_clean_transfer_on_eight_seeds_never_expires_before_a_reply_and_is_no_slower()
    {
        for (int seed = 1; seed <= 8; seed++)
        {
            Result before = await RunAsync(seed, legacy: true, impaired: false);
            Result after = await RunAsync(seed, legacy: false, impaired: false);
            Console.WriteLine(
                $"clean seed {seed}: before {before.KbitPerSecond:0.00} kbit/s, {before.Expiries} T1 expiries, {before.Repeated} repeats, {before.Polls} polls; "
                + $"after {after.KbitPerSecond:0.00} kbit/s, {after.Expiries} T1 expiries, {after.Repeated} repeats, {after.Polls} polls");

            after.KbitPerSecond.Should().BeGreaterThanOrEqualTo(before.KbitPerSecond, $"clean seed {seed} delivers at least what the old guess did");
            after.Expiries.Should().Be(0, $"clean seed {seed}: no timer expires before the reply it waits for");
            after.Repeated.Should().Be(0, $"clean seed {seed}: nothing is sent twice");
            after.Polls.Should().Be(0, $"clean seed {seed}: no poll is needed");
        }
    }

    [Fact(Skip = "the two-station bench has no shared carrier indication; on some seeded noisy paths both stations retry and the rig refuses the overlapping keyups, so the 32-seed grid waits on story 2.4's busy signal")]
    public async Task A_path_that_steps_down_over_the_32_seed_grid_is_no_slower_on_every_seed_and_sends_no_more_than_the_old_guess()
    {
        var results = new List<(int Seed, Result Before, Result After)>();
        for (int seed = 1; seed <= 32; seed++)
        {
            Result before = await RunAsync(seed, legacy: true, impaired: true, bytes: 5000);
            Result after = await RunAsync(seed, legacy: false, impaired: true, bytes: 5000);
            results.Add((seed, before, after));
            Console.WriteLine(
                $"stepped seed {seed} (5000 bytes): before {before.KbitPerSecond:0.00} kbit/s, {before.Expiries} T1 expiries, {before.Repeated} repeats, {before.Polls} polls; "
                + $"after {after.KbitPerSecond:0.00} kbit/s, {after.Expiries} T1 expiries, {after.Repeated} repeats, {after.Polls} polls");
        }

        double beforeTotal = results.Sum(r => r.Before.KbitPerSecond);
        double afterTotal = results.Sum(r => r.After.KbitPerSecond);
        Console.WriteLine($"stepped total: before {beforeTotal:0.00} kbit/s, after {afterTotal:0.00} kbit/s");
        foreach ((int seed, Result before, Result after) in results)
        {
            after.KbitPerSecond.Should().BeGreaterThanOrEqualTo(before.KbitPerSecond, $"stepped seed {seed} delivers at least what the old guess did");
            after.Repeated.Should().BeLessThanOrEqualTo(before.Repeated, $"stepped seed {seed} sends no more frames twice than the old guess did");
            after.Polls.Should().BeLessThanOrEqualTo(before.Polls, $"stepped seed {seed} polls no more than the old guess did");
            after.Expiries.Should().BeLessThanOrEqualTo(before.Expiries, $"stepped seed {seed} has no more T1 expiries than the old guess");
        }

        afterTotal.Should().BeGreaterThanOrEqualTo(beforeTotal, "the 32-seed delivered total is no worse");
    }

    [Fact(Skip = "the two-station bench has no shared carrier indication; with both ends sending the rig refuses the overlapping keyups, and the two-way measurement waits on story 2.4's busy signal")]
    public async Task A_two_way_transfer_on_eight_seeds_is_no_slower_each_way_and_has_no_more_expiries_than_the_old_guess()
    {
        for (int seed = 1; seed <= 8; seed++)
        {
            TwoWay before = await RunTwoWayAsync(seed, legacy: true);
            TwoWay after = await RunTwoWayAsync(seed, legacy: false);
            Console.WriteLine(
                $"two-way seed {seed}: before caller {before.CallerKbitPerSecond:0.00} kbit/s, {before.CallerExpiries} T1 expiries, {before.CallerRepeated} repeats, {before.CallerPolls} polls; "
                + $"answerer {before.AnswererKbitPerSecond:0.00} kbit/s, {before.AnswererExpiries} T1 expiries, {before.AnswererRepeated} repeats, {before.AnswererPolls} polls; "
                + $"after caller {after.CallerKbitPerSecond:0.00} kbit/s, {after.CallerExpiries} T1 expiries, {after.CallerRepeated} repeats, {after.CallerPolls} polls; "
                + $"answerer {after.AnswererKbitPerSecond:0.00} kbit/s, {after.AnswererExpiries} T1 expiries, {after.AnswererRepeated} repeats, {after.AnswererPolls} polls");

            after.CallerKbitPerSecond.Should().BeGreaterThanOrEqualTo(before.CallerKbitPerSecond, $"two-way seed {seed}: the caller's way is no slower");
            after.AnswererKbitPerSecond.Should().BeGreaterThanOrEqualTo(before.AnswererKbitPerSecond, $"two-way seed {seed}: the answerer's way is no slower");
            after.CallerExpiries.Should().BeLessThanOrEqualTo(before.CallerExpiries, $"two-way seed {seed}: the caller has no more T1 expiries");
            after.AnswererExpiries.Should().BeLessThanOrEqualTo(before.AnswererExpiries, $"two-way seed {seed}: the answerer has no more T1 expiries");
        }
    }

    private static async Task<Result> RunAsync(int seed, bool legacy, bool impaired, int bytes = Bytes)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, callerSeed: 100 + seed, answererSeed: 200 + seed);
        await bench.StartAsync();
        if (impaired)
        {
            bench.NoiseFor = (side, keyup) => ReferenceEquals(side, bench.Answerer) && keyup >= 4 ? 0.1 : 0;
        }

        if (legacy)
        {
            bench.Caller.Link.TuningOverride = OldGuess;
            bench.Answerer.Link.TuningOverride = OldGuess;
        }

        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", bytes, null, stop.Token);
        await bench.PumpAsync(() => calling.IsCompleted, "the transfer and the link to end");

        (await calling).Should().Be(0, $"seed {seed}: every byte arrived");
        string result = bench.Caller.Link.Said.Single(line => line.StartsWith("Received ", StringComparison.Ordinal));
        double kbit = double.Parse(result.Split(" kbit/s")[0].Split(", ")[^1], System.Globalization.CultureInfo.InvariantCulture);
        (long _, long repeated) = bench.Answerer.Link.CountsFor("G4ABC-1");
        long expiries = bench.Answerer.Link.TimerExpiries;
        long polls = bench.Answerer.Link.Polls;
        stop.Cancel();
        await answering;
        return new Result(kbit, expiries, repeated, polls);
    }

    private static async Task<TwoWay> RunTwoWayAsync(int seed, bool legacy)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, callerSeed: 100 + seed, answererSeed: 200 + seed);
        await bench.StartAsync();
        if (legacy)
        {
            bench.Caller.Link.TuningOverride = OldGuess;
            bench.Answerer.Link.TuningOverride = OldGuess;
        }

        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        var typed = new ScriptedReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, stop.Token);
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the banner");

        DateTimeOffset start = bench.Clock.GetUtcNow();
        typed.Say("SEND 2000");
        await bench.PumpAsync(() => calling.IsCompleted || bench.Caller.Link.Said.Count(IsPatternLine) >= 5, "the answerer's data to start");
        string longLine = new string('y', 200);
        typed.Say(longLine);
        await bench.PumpAsync(
            () => calling.IsCompleted || (bench.Caller.Link.Said.Count(IsPatternLine) >= 25 && bench.Caller.Link.Said.Contains(longLine)),
            "both directions to be delivered");
        DateTimeOffset end = bench.Clock.GetUtcNow();

        calling.IsCompleted.Should().BeFalse($"two-way seed {seed}: the link held in both directions");
        bench.Caller.Link.Said.Count(IsPatternLine).Should().BeGreaterThanOrEqualTo(25, $"two-way seed {seed}: the answerer's data arrived");
        bench.Caller.Link.Said.Should().Contain(longLine, $"two-way seed {seed}: the caller's line was echoed back");

        double elapsed = (end - start).TotalSeconds;
        double callerKbit = (2000 + longLine.Length) * 8 / elapsed / 1000;
        double answererKbit = ("SEND 2000\r".Length + longLine.Length + 1) * 8 / elapsed / 1000;
        (long _, long callerRepeated) = bench.Caller.Link.CountsFor("M0XYZ-1");
        (long _, long answererRepeated) = bench.Answerer.Link.CountsFor("G4ABC-1");
        var result = new TwoWay(
            callerKbit, bench.Caller.Link.TimerExpiries, callerRepeated, bench.Caller.Link.Polls,
            answererKbit, bench.Answerer.Link.TimerExpiries, answererRepeated, bench.Answerer.Link.Polls);

        stop.Cancel();
        await answering;
        (await calling).Should().Be(0, $"two-way seed {seed}: the disconnect was answered");
        return result;
    }

    private static bool IsPatternLine(string line) => line.Length == 79 && line.All(c => c is >= '!' and <= '~');

    /// <summary>The arithmetic the tuner replaced: a guessed 2.5 s ceiling, 0.35 s overhead, T2, a 2 s channel wait, a 20-byte acknowledgement, 0.5 s decode and a 1.5 margin.</summary>
    private static Tuning OldGuess(LinkStateEvent? state)
    {
        if (state is not { Located: true } known
            || known.RateBitsPerSecond is not { } outRate
            || known.RecommendedRateBitsPerSecond is not { } backRate
            || outRate <= 0
            || backRate <= 0)
        {
            return new Tuning(1, LinkTuner.FirstContactT1);
        }

        const int frameBytes = 282;
        double burstBytes = outRate * (2.5 - 0.35) / 8;
        int k = Math.Clamp((int)(burstBytes / frameBytes), 1, LinkTuner.MostFrames);
        TimeSpan peerBurst = TimeSpan.FromSeconds(Math.Max(2.5, (frameBytes * 8 / backRate) + 0.35));
        TimeSpan acknowledgement = TimeSpan.FromSeconds((20 * 8 / backRate) + 0.35);
        TimeSpan answer = TimeSpan.FromSeconds(1) + TimeSpan.FromSeconds(2) + peerBurst + acknowledgement + TimeSpan.FromSeconds(0.5);
        TimeSpan t1 = TimeSpan.FromSeconds(Math.Ceiling(answer.TotalSeconds * 1.5));
        return new Tuning(k, t1 < TimeSpan.FromSeconds(6) ? TimeSpan.FromSeconds(6) : t1);
    }

    private readonly record struct Result(double KbitPerSecond, long Expiries, long Repeated, long Polls);

    private readonly record struct TwoWay(
        double CallerKbitPerSecond, long CallerExpiries, long CallerRepeated, long CallerPolls,
        double AnswererKbitPerSecond, long AnswererExpiries, long AnswererRepeated, long AnswererPolls);
}

/// <summary>The transfer bench runs alone: minutes of sample-clock audio and the real threads the two stations use starve the timing-sensitive station tests beside it.</summary>
[CollectionDefinition(nameof(LinkTunerTransferTests), DisableParallelization = true)]
public sealed class LinkTunerTransferCollection;
