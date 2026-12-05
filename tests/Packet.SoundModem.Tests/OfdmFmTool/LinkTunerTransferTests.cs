using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// The tool's simulated AX.25 transfers on eight fixed seeds, with the tuner using the modem's burst room and reply wait against the arithmetic it replaced. The seed drives the station's own
/// randomness as well as the noise, so the eight runs differ; every seed is reported. The one-way transfer compares the data sender's T1 expiries, repeats and polls; the two-way transfer has
/// both ends sending.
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

    [Fact]
    public async Task A_path_that_steps_down_on_eight_seeds_is_no_slower_over_the_eight_and_sends_no_more_than_the_old_guess()
    {
        double beforeTotal = 0;
        double afterTotal = 0;
        for (int seed = 1; seed <= 8; seed++)
        {
            Result before = await RunAsync(seed, legacy: true, impaired: true);
            Result after = await RunAsync(seed, legacy: false, impaired: true);
            Console.WriteLine(
                $"stepped seed {seed}: before {before.KbitPerSecond:0.00} kbit/s, {before.Expiries} T1 expiries, {before.Repeated} repeats, {before.Polls} polls; "
                + $"after {after.KbitPerSecond:0.00} kbit/s, {after.Expiries} T1 expiries, {after.Repeated} repeats, {after.Polls} polls");

            beforeTotal += before.KbitPerSecond;
            afterTotal += after.KbitPerSecond;
            after.KbitPerSecond.Should().BeGreaterThanOrEqualTo(before.KbitPerSecond * 0.97, $"stepped seed {seed} stays within the 3 percent gate");
            after.Repeated.Should().BeLessThanOrEqualTo(before.Repeated, $"stepped seed {seed} sends no more frames twice than the old guess did");
            after.Polls.Should().BeLessThanOrEqualTo(before.Polls, $"stepped seed {seed} polls no more than the old guess did");
            after.Expiries.Should().BeLessThanOrEqualTo(before.Expiries, $"stepped seed {seed} has no more T1 expiries than the old guess");
        }

        afterTotal.Should().BeGreaterThanOrEqualTo(beforeTotal, "the eight-seed delivered total is no worse");
    }

    private static bool IsPatternLine(string line) => line.Length == 79 && line.All(c => c is >= '!' and <= '~');

    private static async Task<Result> RunAsync(int seed, bool legacy, bool impaired)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, callerSeed: 100 + seed, answererSeed: 200 + seed);
        await bench.StartAsync();
        if (impaired)
        {
            bench.NoiseFor = (side, keyup) => ReferenceEquals(side, bench.Answerer) && keyup >= 4 ? 0.1 : 0;
        }

        // The seed drives the station's own random source (the side seeds below) and a small noise, so the eight runs are not one run repeated.
        if (!impaired)
        {
            bench.NoiseFor = (side, keyup) => ReferenceEquals(side, bench.Answerer) ? 0.005 : 0;
        }

        if (legacy)
        {
            bench.Caller.Link.TuningOverride = OldGuess;
            bench.Answerer.Link.TuningOverride = OldGuess;
        }

        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", Bytes, null, stop.Token);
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
}

/// <summary>The transfer bench runs alone: minutes of sample-clock audio and the real threads the two stations use starve the timing-sensitive station tests beside it.</summary>
[CollectionDefinition(nameof(LinkTunerTransferTests), DisableParallelization = true)]
public sealed class LinkTunerTransferCollection;
