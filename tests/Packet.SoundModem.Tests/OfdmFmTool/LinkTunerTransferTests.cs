using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.Ax25;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using M0LTE.OfdmFm.Hosting;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// The tool's simulated AX.25 transfers with the tuner using the modem's burst room and reply wait against the arithmetic it replaced. The seed drives the station's own randomness through the bench's
/// station seed; every seed is reported. The one-way transfer uses the bench's own ledger for T1 expiries, wrong expiries (before a reply on its way), retransmissions and polls; the two-way transfer has both ends sending I frames
/// while the answerer sends 20000 bytes and the caller sends long lines.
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
            TransferResult before = await RunAsync(seed, legacy: true, impaired: false, Bytes);
            TransferResult after = await RunAsync(seed, legacy: false, impaired: false, Bytes);
            Report($"clean seed {seed}", before, after);

            after.Completed.Should().BeTrue($"clean seed {seed}: every byte arrived");
            after.BytesPerSecond.Should().BeGreaterThanOrEqualTo(before.BytesPerSecond, $"clean seed {seed} delivers at least what the old guess did");
            after.WrongT1Expiries.Should().Be(0, $"clean seed {seed}: no timer expires while the reply is already there");
            after.T1Expiries.Should().Be(0, $"clean seed {seed}: no timer expires before the reply it waits for");
            after.Retransmissions.Should().Be(0, $"clean seed {seed}: nothing is sent twice");
            after.Collisions.Should().Be(0, $"clean seed {seed}: no two radios key together");
        }
    }

    /// <summary>
    /// The answerer's fourth key-up and later are heard through noise. Since M0LTE.OfdmFm 0.8.2 holds a reply turn for the host's datagrams (M0LTE.OfdmFm#106), that fourth key-up carries the first full window, so on most seeds
    /// the window is lost with either tuning, and with it the only acknowledgement of the caller's own frame. Recovery then takes one expiry if the answerer's T1 runs out first (its poll acknowledges the caller too) and two if
    /// the caller's does. Which comes first follows the T1 each tuning gives each end: the old guess gives the answerer the shorter timer, the tuner gives both ends about the same, and the caller, which sent first, runs out first.
    /// So per seed: no expiry before a reply on its way and no more collisions. Over the 32 seeds: the delivered total within 4 percent, the frames sent twice, and expiries and polls each at most one more per seed than the
    /// old guess. The tuner's timer is longer by design, so each genuine expiry costs it more. On 25 December 2026 against published M0LTE.OfdmFm 0.9.0 the old guess expires 45 times and repeats 663 frames over the grid,
    /// the tuner 64 and 640, and the tuner's total is 3.55 percent below the old guess's (3265.45 against 3385.53 B/s), all of it that longer timer on the extra genuine expiries; 4 percent allows for it with room. Before
    /// 0.9.0 both tunings expired 68 times and repeated 647 frames, 1.29 percent below (3083.37 against 3123.77 B/s) under 2 percent.
    /// </summary>
    [Fact]
    public async Task A_path_that_steps_down_over_the_32_seed_grid_never_expires_before_a_reply_on_its_way_and_keeps_the_total_and_the_repeats()
    {
        var results = new List<(int Seed, TransferResult Before, TransferResult After)>();
        for (int seed = 1; seed <= 32; seed++)
        {
            TransferResult before = await RunAsync(seed, legacy: true, impaired: true, 5000);
            TransferResult after = await RunAsync(seed, legacy: false, impaired: true, 5000);
            results.Add((seed, before, after));
            Report($"stepped seed {seed}", before, after);
        }

        double beforeTotal = results.Sum(r => r.Before.BytesPerSecond);
        double afterTotal = results.Sum(r => r.After.BytesPerSecond);
        long beforeRepeats = results.Sum(r => r.Before.Retransmissions);
        long afterRepeats = results.Sum(r => r.After.Retransmissions);
        Console.WriteLine(
            $"stepped total: before {beforeTotal:0.00} B/s, {results.Sum(r => r.Before.T1Expiries)} T1 ({results.Sum(r => r.Before.WrongT1Expiries)} wrong), {beforeRepeats} repeats, {results.Sum(r => r.Before.Polls)} polls, {results.Sum(r => r.Before.Collisions)} collisions; "
            + $"after {afterTotal:0.00} B/s, {results.Sum(r => r.After.T1Expiries)} T1 ({results.Sum(r => r.After.WrongT1Expiries)} wrong), {afterRepeats} repeats, {results.Sum(r => r.After.Polls)} polls, {results.Sum(r => r.After.Collisions)} collisions");
        foreach ((int seed, TransferResult before, TransferResult after) in results)
        {
            after.Completed.Should().BeTrue($"stepped seed {seed}: every byte arrived");
            after.Collisions.Should().BeLessThanOrEqualTo(before.Collisions, $"stepped seed {seed} collides no more than the old guess");
            after.WrongT1Expiries.Should().Be(0, $"stepped seed {seed}: no timer expires before a reply that was on its way");
        }

        // The peer reports the window it could not decode when the rate steps down, and the link sends it again at once, so neither side's T1 runs out: both deliver about 5063 B/s over the grid with 640 frames repeated. Before
        // that the old guess expired 45 times (3385.53 B/s) and the tuner, whose T1 is longer because it covers a full reply burst and a Raspberry Pi 4's decode of each burst, 64 times (3265.45 B/s). 4 percent still catches a
        // slower window.
        afterTotal.Should().BeGreaterThanOrEqualTo(beforeTotal * 0.96, "the 32-seed delivered total is within 4 percent of the old guess");
        afterRepeats.Should().BeLessThanOrEqualTo(beforeRepeats, "over the 32 seeds the tuner sends no more frames twice than the old guess");
        results.Sum(r => r.After.T1Expiries).Should().BeLessThanOrEqualTo(results.Sum(r => r.Before.T1Expiries) + results.Count, "the caller's expiry after a lost window is at most one more per seed than the old guess");
        results.Sum(r => r.After.Polls).Should().BeLessThanOrEqualTo(results.Sum(r => r.Before.Polls) + results.Count, "each such expiry is one poll");
    }

    /// <summary>
    /// The wrong-expiry count catches a timer shorter than the turn and leaves the genuine expiries out. T1 is set to <paramref name="t1Milliseconds"/> once the link is located, with the old guess's window; the transfer still
    /// completes, and the expiries and the ones counted wrong are pinned. On the clean path with M0LTE.OfdmFm main, 100 ms runs out once, before a reply that was coming. Since M0LTE.OfdmFm 0.8.3 reads a header within a 77 ms detector
    /// step and answers as soon as the channel clears, the reply's carrier comes, and the transport holds T1, within 150 ms of the end of the burst: 150 ms to 800 ms never run out on clean seeds 1 to 4, and the 150 ms row pins that. (On 0.8.2 a 250 ms
    /// timer still ran out there.) On the stepped path the peer
    /// reports the window it could not decode and it goes again at once, so 400 ms never runs out either. An expiry after a window that was never heard is in <see cref="A_T1_that_runs_out_after_a_window_never_heard_is_not_counted_wrong"/>.
    /// </summary>
    [Theory]
    [InlineData(100, false, 1, 1, 1)]
    [InlineData(150, false, 1, 0, 0)]
    [InlineData(400, true, 3, 0, 0)]
    [InlineData(400, true, 6, 0, 0)]
    public async Task A_T1_shorter_than_the_turn_is_counted_as_expiring_before_a_reply_on_its_way(int t1Milliseconds, bool impaired, int seed, int expiries, int wrong)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, stationSeed: seed);
        await bench.StartAsync();
        if (impaired)
        {
            bench.NoiseFor = (side, keyup) => ReferenceEquals(side, bench.Answerer) && keyup >= 4 ? 0.1 : 0;
        }

        bench.Caller.Link.TuningOverride = ShortT1(t1Milliseconds);
        bench.Answerer.Link.TuningOverride = ShortT1(t1Milliseconds);
        TransferResult run = await bench.TransferAsync(5000);
        Report($"{t1Milliseconds} ms T1, {(impaired ? "stepped" : "clean")} seed {seed}", run, run);

        run.Completed.Should().BeTrue($"a {t1Milliseconds} ms T1: every byte still arrives");
        run.T1Expiries.Should().Be(expiries, $"a {t1Milliseconds} ms T1 on seed {seed}");
        run.WrongT1Expiries.Should().Be(wrong, $"a {t1Milliseconds} ms T1 on seed {seed}: these expiries came before a reply on its way");
    }

    [Fact]
    public async Task A_T1_that_runs_out_after_a_window_never_heard_is_not_counted_wrong()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        bool erased = false;
        bench.HarmBursts(bench.Answerer, frames =>
        {
            bool now = !erased && frames.Count(f => f.FrameType == Ax25FrameType.I) > 1;
            erased |= now;
            return now ? Harm.Erase : Harm.None;
        });
        bench.Caller.Link.TuningOverride = ShortT1(400);
        bench.Answerer.Link.TuningOverride = ShortT1(400);

        TransferResult run = await bench.TransferAsync(5000);

        run.Completed.Should().BeTrue();
        bench.Answerer.T1Expiries.Should().Be(1, "nothing reports a burst that was never heard");
        bench.Caller.T1Expiries.Should().Be(1, "the acknowledgement of its request was in the same burst");
        run.WrongT1Expiries.Should().Be(0, "no reply was on its way");
    }

    /// <summary>The old guess with T1 replaced once the link is located.</summary>
    private static Func<LinkStateEvent?, Tuning> ShortT1(int milliseconds) => state =>
    {
        Tuning guess = OldGuess(state);
        return guess.T1V == LinkTuner.FirstContactT1 ? guess : guess with { T1V = TimeSpan.FromMilliseconds(milliseconds) };
    };

    [Fact]
    public async Task A_two_way_transfer_on_eight_seeds_is_no_slower_each_way_and_has_no_more_wrong_expiries_than_the_old_guess()
    {
        for (int seed = 1; seed <= 8; seed++)
        {
            TwoWay before = await RunTwoWayAsync(seed, legacy: true);
            TwoWay after = await RunTwoWayAsync(seed, legacy: false);
            Console.WriteLine(
                $"two-way seed {seed}: before caller {before.CallerBytesPerSecond:0.00} B/s, {before.CallerT1Expiries} T1 ({before.CallerWrongExpiries} wrong), {before.CallerRetransmissions} repeats, {before.CallerPolls} polls; "
                + $"answerer {before.AnswererBytesPerSecond:0.00} B/s, {before.AnswererT1Expiries} T1 ({before.AnswererWrongExpiries} wrong), {before.AnswererRetransmissions} repeats, {before.AnswererPolls} polls, {before.Collisions} collisions, completed {before.Completed}; "
                + $"after caller {after.CallerBytesPerSecond:0.00} B/s, {after.CallerT1Expiries} T1 ({after.CallerWrongExpiries} wrong), {after.CallerRetransmissions} repeats, {after.CallerPolls} polls; "
                + $"answerer {after.AnswererBytesPerSecond:0.00} B/s, {after.AnswererT1Expiries} T1 ({after.AnswererWrongExpiries} wrong), {after.AnswererRetransmissions} repeats, {after.AnswererPolls} polls, {after.Collisions} collisions, completed {after.Completed}");

            after.Completed.Should().BeTrue($"two-way seed {seed}: both directions delivered");
            after.Collisions.Should().Be(0, $"two-way seed {seed}: the two ends take turns");
            after.CallerBytesPerSecond.Should().BeGreaterThanOrEqualTo(before.CallerBytesPerSecond, $"two-way seed {seed}: the caller's way delivers at least what the old guess did");
            after.AnswererBytesPerSecond.Should().BeGreaterThanOrEqualTo(before.AnswererBytesPerSecond, $"two-way seed {seed}: the answerer's way delivers at least what the old guess did");
            after.CallerT1Expiries.Should().BeLessThanOrEqualTo(before.CallerT1Expiries, $"two-way seed {seed}: the caller has no more T1 expiries");
            after.AnswererT1Expiries.Should().BeLessThanOrEqualTo(before.AnswererT1Expiries, $"two-way seed {seed}: the answerer has no more T1 expiries");
            after.CallerWrongExpiries.Should().BeLessThanOrEqualTo(before.CallerWrongExpiries, $"two-way seed {seed}: the caller has no more wrong T1 expiries");
            after.AnswererWrongExpiries.Should().BeLessThanOrEqualTo(before.AnswererWrongExpiries, $"two-way seed {seed}: the answerer has no more wrong T1 expiries");
            after.CallerRetransmissions.Should().BeLessThanOrEqualTo(before.CallerRetransmissions, $"two-way seed {seed}: the caller repeats no more");
            after.AnswererRetransmissions.Should().BeLessThanOrEqualTo(before.AnswererRetransmissions, $"two-way seed {seed}: the answerer repeats no more");
        }
    }

    private static async Task<TransferResult> RunAsync(int seed, bool legacy, bool impaired, int bytes)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, stationSeed: seed);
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

        return await bench.TransferAsync(bytes);
    }

    private static void Report(string what, TransferResult before, TransferResult after) =>
        Console.WriteLine(
            $"{what}: before {before.BytesPerSecond:0.00} B/s, {before.T1Expiries} T1 ({before.WrongT1Expiries} wrong), {before.Retransmissions} repeats, {before.Polls} polls, {before.Collisions} collisions, completed {before.Completed}; "
            + $"after {after.BytesPerSecond:0.00} B/s, {after.T1Expiries} T1 ({after.WrongT1Expiries} wrong), {after.Retransmissions} repeats, {after.Polls} polls, {after.Collisions} collisions, completed {after.Completed}");

    private static async Task<TwoWay> RunTwoWayAsync(int seed, bool legacy)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, stationSeed: seed);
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

        // The answerer sends 20000 bytes; the caller sends a long line after every 25 pattern lines, so both ends have I frames on the air and each end's RRs ride behind the other's data.
        DateTimeOffset start = bench.Caller.Clock.GetUtcNow();
        typed.Say("SEND 20000");
        string[] lines = [.. Enumerable.Range(0, 10).Select(i => $"line {i:00} " + new string((char)('a' + i), 191))];
        bool collided = false;
        try
        {
            for (int i = 0; i < lines.Length; i++)
            {
                await bench.PumpAsync(() => bench.Caller.Link.Said.Count(IsPatternLine) >= 25 * (i + 1), $"pattern {i}");
                typed.Say(lines[i]);
                await bench.PumpAsync(() => bench.Caller.Link.Said.Contains(lines[i]), $"echo {i}");
            }

            await bench.PumpAsync(() => bench.Caller.Link.Said.Count(IsPatternLine) >= 250, "all the pattern");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("two radios on one timeline", StringComparison.Ordinal))
        {
            collided = true;
        }

        // The counts are read here, before BYE: an answer still on the air now is not yet in the wrong count. Everything is at rest at this point, so none is.
        DateTimeOffset end = bench.Caller.Clock.GetUtcNow();
        double elapsed = Math.Max(0.001, (end - start).TotalSeconds);
        int echoed = collided ? 0 : lines.Count(bench.Caller.Link.Said.Contains);
        int callerBytes = lines.Take(echoed).Sum(line => line.Length + 1);
        int answererBytes = collided ? 0 : 20000 + callerBytes;
        var result = new TwoWay(
            !collided && echoed == lines.Length && bench.Caller.Link.Said.Count(IsPatternLine) == 250,
            callerBytes / elapsed, bench.Caller.T1Expiries, bench.Caller.WrongT1Expiries, bench.Caller.Retransmissions, bench.Caller.Polls,
            answererBytes / elapsed, bench.Answerer.T1Expiries, bench.Answerer.WrongT1Expiries, bench.Answerer.Retransmissions, bench.Answerer.Polls,
            bench.Collisions);

        if (collided)
        {
            stop.Cancel();
            return result;
        }

        typed.Say("BYE");
        await bench.PumpAsync(
            () => bench.Caller.Link.Transport.Idle
                && bench.Caller.Link.Said.Any(line => line.StartsWith("Disconnected from", StringComparison.Ordinal))
                && bench.Answerer.Link.Said.Any(line => line.StartsWith("Disconnected from", StringComparison.Ordinal)),
            "both ends to see the link end");
        await Eventually.SignalAsync(calling, "the call to end");
        (await calling).Should().Be(0, "the call ends cleanly");
        stop.Cancel();
        await answering;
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

    private readonly record struct TwoWay(
        bool Completed,
        double CallerBytesPerSecond, long CallerT1Expiries, long CallerWrongExpiries, long CallerRetransmissions, long CallerPolls,
        double AnswererBytesPerSecond, long AnswererT1Expiries, long AnswererWrongExpiries, long AnswererRetransmissions, long AnswererPolls,
        long Collisions);
}

/// <summary>
/// The transfer bench shares the suite with the rest of it. It was once run alone, because the
/// minutes of sample-clock audio and the two stations' real threads starved the
/// timing-sensitive station tests beside it. Those tests now own their threads and wait on
/// signals (#1032, #860); run alone at the end, the bench added its whole length to the release
/// Test step instead (191 s on butwhoscounting, 478 s on hyperv-gha), and the step was cut inside
/// it on 6 December 2026. Beside the rest, its own time is shared with theirs.
/// </summary>
[CollectionDefinition(nameof(LinkTunerTransferTests))]
public sealed class LinkTunerTransferCollection;
