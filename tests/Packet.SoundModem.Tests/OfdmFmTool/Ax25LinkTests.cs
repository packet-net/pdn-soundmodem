using AwesomeAssertions;
using Packet.Ax25;
using Packet.Core;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.OfdmFmTool.Ax25;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using M0LTE.OfdmFm.Hosting;
using Packet.Ax25.ModemHost;
using Packet.Ax25.OfdmFm;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// Real AX.25 connected-mode sessions, packet.net's stack on both ends, over the two-station rig. Nothing waits on real time: see <see cref="Ax25Bench"/> for the rule that decides when the clock and the audio may move.
/// </summary>
public class Ax25LinkTests
{
    private static bool IsPatternLine(string line) => line.Length == 79 && line.All(c => c is >= '!' and <= '~');

    [Fact]
    public async Task From_cold_a_call_connects_gets_the_banner_has_lines_echoed_receives_2000_bytes_and_ends_with_BYE()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        var typed = new ScriptedReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, stop.Token);

        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the connection and the banner");
        typed.Say("hello over the modem");
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("hello over the modem"), "the echo");
        typed.Say("SEND 2000");
        await bench.PumpAsync(() => bench.Caller.Link.Said.Count(IsPatternLine) >= 25, "the 2000 bytes");
        typed.Say("BYE");
        await bench.PumpAsync(
            () => bench.Caller.Link.Transport.Idle && bench.Caller.Link.Said.Any(l => l.StartsWith("Disconnected from", StringComparison.Ordinal)) && bench.Answerer.Link.Said.Any(l => l.StartsWith("Disconnected from", StringComparison.Ordinal)),
            "both ends to see the link end");
        await Eventually.SignalAsync(calling, "the call to end");

        (await calling).Should().Be(0);
        bench.Caller.Link.Said.Should().Contain("Connected to M0XYZ-1");
        bench.Answerer.Link.Said.Should().Contain("Connected from G4ABC-1");
        bench.Caller.Link.Said.Count(IsPatternLine).Should().Be(25, "2000 bytes are 25 lines of 79 characters and a carriage return");
        stop.Cancel();
        await answering;

        // The identification came before the first transmission on each side, and the run kept its own check that no two radios were keyed at once.
        StationRig.IsIdentification(bench.Caller.Rig.Air.Keyups[0], bench.Caller.Rig).Should().BeTrue();
        StationRig.IsIdentification(bench.Answerer.Rig.Air.Keyups[0], bench.Answerer.Rig).Should().BeTrue();
        Console.WriteLine(string.Join(Environment.NewLine, await bench.Caller.LinesAsync()));
    }

    [Fact]
    public async Task A_get_of_2000_bytes_from_cold_times_them_and_reports_the_frames_the_answering_side_sent_again()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 2000, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the transfer and the link to end");

        (await calling).Should().Be(0);
        string result = bench.Caller.Link.Said.Single(l => l.StartsWith("Received 2000 bytes in ", StringComparison.Ordinal));
        Console.WriteLine(result);
        result.Should().MatchRegex(@"^Received 2000 bytes in \d+\.\d\d s, \d+\.\d\d kbit/s, \d+ of \d+ frames sent again$");
        stop.Cancel();
        await answering;
        Console.WriteLine("answerer keyups: " + string.Join(", ", bench.Answerer.Rig.Air.Keyups.Select(k => $"{k.Audio.Length / 48000.0:0.00}s")));
    }

    [Fact]
    public async Task When_a_burst_of_data_is_lost_the_stack_sends_it_again_the_transfer_still_completes_and_the_repeat_is_counted()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        bench.LoseFirstTransferBurst();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 2000, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the transfer to complete in spite of the lost burst");

        (await calling).Should().Be(0, "no byte was damaged and the link held");
        bench.ErasedTransferKeyup.Should().NotBeNull();
        string result = bench.Caller.Link.Said.Single(l => l.StartsWith("Received 2000 bytes in ", StringComparison.Ordinal));
        Console.WriteLine(result);
        (long sent, long repeated) = bench.Answerer.Link.CountsFor("G4ABC-1");
        repeated.Should().BeGreaterThan(0, "the lost burst's frames were sent again");
        result.Should().Contain($"{repeated} of ", "the count the answering side gave when asked, which is the repeats it had sent by then");
        sent.Should().BeGreaterThanOrEqualTo(repeated);
        stop.Cancel();
        await answering;
    }

    [Fact]
    public async Task A_get_of_20000_bytes_from_cold_follows_the_modems_rate_and_reaches_a_share_of_it()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 20000, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the transfer and the link to end");

        (await calling).Should().Be(0);
        Report("cold, clean path", bench);
        stop.Cancel();
        await answering;
    }

    [Fact]
    public async Task A_get_of_20000_bytes_with_one_burst_lost_still_completes_and_counts_the_repeats()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        bench.LoseFirstTransferBurst();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 20000, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the transfer to complete in spite of the lost burst");

        (await calling).Should().Be(0);
        Report("one burst lost", bench);
        bench.ErasedTransferKeyup.Should().NotBeNull();
        (long sent, long repeated) = bench.Answerer.Link.CountsFor("G4ABC-1");
        repeated.Should().BeGreaterThan(0);
        stop.Cancel();
        await answering;
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task A_path_that_gets_worse_part_way_through_a_transfer_shrinks_the_window_and_the_transfer_still_completes(int noiseSeed)
    {
        // White noise on the answering side's bursts from its fourth keyup on. The seeds are three draws of the same noise, not a search: the claim is the same for each.
        await using var bench = new Ax25Bench(noiseSeed);
        await bench.StartAsync();
        bench.NoiseFor = (side, keyup) => ReferenceEquals(side, bench.Answerer) && keyup >= 4 ? 0.1 : 0;
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 20000, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the transfer to end");

        (await calling).Should().Be(0, "every byte arrived and none was damaged");
        Report($"path steps down, seed {noiseSeed}", bench);
        int[] windows = [.. bench.Answerer.Link.Said
            .Where(l => l.StartsWith("Link to", StringComparison.Ordinal) && l.Contains("window ", StringComparison.Ordinal))
            .Select(l => int.Parse(l.Split("window ")[1].Split(',')[0], System.Globalization.CultureInfo.InvariantCulture))];
        windows.Should().StartWith([1, 32], "first contact, then the full window on the clean path");
        windows.Last().Should().BeLessThan(32, "the rate the modem allows fell, and the window with it");
        int firstBelow = Array.FindIndex(windows, 2, w => w < 32);
        firstBelow.Should().BeGreaterThanOrEqualTo(0, "the step is learned");
        windows.Skip(firstBelow).Should().OnlyContain(w => w < 32, "once the rate fell, the window stayed under the full one");
        bench.Caller.Link.Said.Single(l => l.StartsWith("Modem rates to", StringComparison.Ordinal)).Should().NotContain("70.4 kbit/s back");
        stop.Cancel();
        await answering;
    }

    private static void Report(string what, Ax25Bench bench)
    {
        string result = bench.Caller.Link.Said.Single(l => l.StartsWith("Received ", StringComparison.Ordinal));
        string rates = bench.Caller.Link.Said.Single(l => l.StartsWith("Modem rates to", StringComparison.Ordinal));
        Console.WriteLine($"[{what}] {result}\n[{what}] {rates}\n[{what}] answerer: " + string.Join(" | ", bench.Answerer.Link.Said.Where(l => l.StartsWith("Link to", StringComparison.Ordinal))));
        Console.WriteLine($"[{what}] caller: " + string.Join(" | ", bench.Caller.Link.Said.Where(l => l.StartsWith("Link to", StringComparison.Ordinal))));
    }

    /// <summary>Every frame a side's stack sends, as <see cref="Ax25Link.FrameTrace"/> words it.</summary>
    private static List<string> TraceSent(Ax25Bench.Side side)
    {
        var sent = new List<string>();
        side.Link.FrameTrace = line =>
        {
            if (line.StartsWith("tx ", StringComparison.Ordinal))
            {
                lock (sent)
                {
                    sent.Add(line);
                }
            }
        };
        return sent;
    }

    /// <summary>
    /// Completes when this end's stack sends its first DISC. A call asked to stop, or at the end of its input, sends it from a thread that may be a long time coming, so a test waits for this with the clock still before it pumps.
    /// Pumped through that wait, the clock can run out the grace of a call that was answered in time, or the idle time of a quiet link. Set after <see cref="TraceSent"/>, which replaces the trace.
    /// </summary>
    private static Task DiscSent(Ax25Bench.Side side)
    {
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string>? before = side.Link.FrameTrace;
        side.Link.FrameTrace = line =>
        {
            before?.Invoke(line);
            if (line.StartsWith($"tx {Ax25FrameType.Disc} ", StringComparison.Ordinal))
            {
                gone.TrySetResult();
            }
        };
        return gone.Task;
    }

    private static int Count(List<string> sent, Ax25FrameType type)
    {
        lock (sent)
        {
            return sent.Count(line => line.StartsWith($"tx {type} ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task While_the_keyboard_is_waited_for_the_call_acknowledges_what_arrives_and_each_line_goes_when_it_is_entered()
    {
        await using var bench = new Ax25Bench();
        var callerSent = TraceSent(bench.Caller);
        Task discSent = DiscSent(bench.Caller);
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        var keyboard = new BlockingReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, keyboard, stop.Token);
        try
        {
            // The banner is the answerer's first I frame. Nothing is entered, so the read has been blocked since the link came up.
            await bench.PumpAsync(() => bench.Answerer.Link.Sessions is [{ Context: { VS: 1, VA: 1 } }], "the banner to be acknowledged while the keyboard is waited for");
            await Eventually.SignalAsync(keyboard.Reading(1), "the call to read the keyboard");
            bench.Caller.Link.Said.Should().Contain("pdn-ofdm M0XYZ-1");
            bench.Answerer.Retransmissions.Should().Be(0, "the acknowledgement was not held up");

            // The clock stands still from here to the second read, so the frame went when the line was entered.
            Count(callerSent, Ax25FrameType.I).Should().Be(0);
            keyboard.Say("hello");
            await Eventually.SignalAsync(keyboard.Reading(2), "the call to come back for another line");
            Count(callerSent, Ax25FrameType.I).Should().Be(1, "the line was sent as soon as it was read");
            await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("hello"), "the echo, with the keyboard waited for again");
        }
        finally
        {
            keyboard.End();
        }

        // Everything sent has been acknowledged, so the DISC goes without any audio.
        await Eventually.SignalAsync(discSent, "the end of the input to send the call's DISC");
        await bench.PumpToEndAsync(bench.Caller, calling, "the end of the input to end the call");
        (await calling).Should().Be(0);
        Count(callerSent, Ax25FrameType.Disc).Should().Be(1, "the end of the input disconnects");
        await stop.CancelAsync();
        await answering;
    }

    [Fact]
    public async Task A_call_stopped_while_the_keyboard_is_waited_for_ends_and_the_reading_stops_at_the_next_line()
    {
        await using var bench = new Ax25Bench();
        var callerSent = TraceSent(bench.Caller);
        Task discSent = DiscSent(bench.Caller);
        await bench.StartAsync();
        using var answererStop = new CancellationTokenSource();
        using var callerStop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(answererStop.Token);
        var keyboard = new BlockingReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, keyboard, callerStop.Token);
        try
        {
            await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the connection and the banner");
            await Eventually.SignalAsync(keyboard.Reading(1), "the call to read the keyboard");
            await callerStop.CancelAsync();

            // The clock stands still while the call waits for a thread, before its DISC and after the answer: see the test of a call stopped while connected.
            await Eventually.SignalAsync(discSent, "the call's DISC to go");
            await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("Disconnected from M0XYZ-1"), "the answer to the DISC");
            await Eventually.SignalAsync(calling, "the call to end with the keyboard still waited for");
            (await calling).Should().Be(0, "the link was closed cleanly");
            bench.Answerer.Link.Said.Should().Contain("Disconnected from G4ABC-1", "the peer was told");

            // The read outlives the call; the line that ends it is dropped, and no other is asked for.
            Task reading = bench.Caller.Link.Typing!;
            keyboard.Say("too late");
            Task first = Task.WhenAny(reading, keyboard.Reading(2));
            await Eventually.SignalAsync(first, "the line to be read");
            reading.IsCompletedSuccessfully.Should().BeTrue("the call has ended, so the reading stops");
        }
        finally
        {
            keyboard.End();
        }

        Count(callerSent, Ax25FrameType.I).Should().Be(0);
        await answererStop.CancelAsync();
        await answering;
    }

    [Fact]
    public async Task Lines_are_logged_when_they_are_sent_and_the_end_of_the_input_waits_for_the_last_to_be_acknowledged()
    {
        // Both ends have data to send at once, so they may key together; the run carries on past that.
        await using var bench = new Ax25Bench(collisions: CollisionModel.Lose);
        var callerSent = TraceSent(bench.Caller);
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        var keyboard = new BlockingReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, keyboard, stop.Token);
        string[] lines = [.. Enumerable.Range(0, 60).Select(i => $"line {i:00}"), "a long line " + new string('x', 400), "the last"];
        try
        {
            await bench.PumpAsync(() => bench.Answerer.Link.Sessions is [{ Context: { VS: 1, VA: 1 } }], "the banner to be acknowledged");

            // No audio is fed until every line has been read, so nothing is acknowledged and the stack sends its window and no more.
            foreach (string line in lines)
            {
                keyboard.Say(line);
            }

            await Eventually.SignalAsync(keyboard.Reading(lines.Length + 1), "every line to be read");
            int sent = Count(callerSent, Ax25FrameType.I);
            sent.Should().BeInRange(1, 59, "the window is smaller than what was entered");
            Logged().Should().Equal(lines[..sent], "a line is logged when it is sent, not when it is entered");
        }
        finally
        {
            keyboard.End();
        }

        // The clock stands still until the reading thread has seen the end of the input.
        await Eventually.SignalAsync(bench.Caller.Link.Typing!, "the end of the input to be read");
        await bench.PumpToEndAsync(bench.Caller, calling, "the call to end");
        (await calling).Should().Be(0);
        Logged().Should().Equal(lines);
        bench.Answerer.Received.Where(f => f.Type == Ax25FrameType.I).Select(f => f.Ns).Distinct().Should().HaveCount(lines.Length + 1, "every frame arrived, two of them for the long line");
        await stop.CancelAsync();
        await answering;

        string[] Logged() => [.. bench.Caller.Link.Said.Where(l => l.StartsWith("> ", StringComparison.Ordinal)).Select(l => l[2..])];
    }

    [Fact]
    public async Task At_the_end_of_the_input_a_call_whose_other_end_has_gone_ends_when_the_stacks_retries_run_out()
    {
        await using var bench = new Ax25Bench(collisions: CollisionModel.Lose);
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        var typed = new BlockingReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, stop.Token);
        await bench.PumpAsync(() => bench.Answerer.Link.Sessions is [{ Context: { VS: 1, VA: 1 } }], "the banner to be acknowledged");
        bench.Answerer.SilentFrom = 0;
        typed.Say("anyone there");
        typed.End();

        // The clock stands still until the reading thread has sent the line and seen the end of the input.
        await Eventually.SignalAsync(bench.Caller.Link.Typing!, "the end of the input to be read");
        await bench.PumpToEndAsync(bench.Caller, calling, "the retries to run out");

        await calling;
        bench.Caller.Link.Said.Should().Contain("Disconnected from M0XYZ-1");
        bench.Caller.Link.Said.Should().Contain(l => l.Contains("T1 expiry, retry 10 of 10", StringComparison.Ordinal), "it was the link's own limit");
        await stop.CancelAsync();
        await answering;
    }

    [Fact]
    public async Task When_the_other_end_disconnects_the_call_returns_only_once_its_answer_has_gone()
    {
        await using var bench = new Ax25Bench();
        var answererSent = TraceSent(bench.Answerer);
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        var typed = new ScriptedReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, stop.Token);

        // The tool stops its transmitter as soon as the command returns, so it stops here.
        bool owedAtReturn = false;
        Task stopped = calling.ContinueWith(
            _ =>
            {
                owedAtReturn = !bench.Caller.Link.Transport.Idle;
                bench.Caller.Rig.StopTransmitter();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the connection and the banner");
        typed.Say("BYE");
        await bench.PumpToEndAsync(bench.Caller, stopped, "the call to end");
        await bench.PumpAsync(() => bench.Answerer.Link.Said.Contains("Disconnected from G4ABC-1"), "the answer to reach the other end");

        (await calling).Should().Be(0);
        owedAtReturn.Should().BeFalse("the UA to the DISC has gone");
        Count(answererSent, Ax25FrameType.Disc).Should().Be(1, "the first DISC was answered");
        await stop.CancelAsync();
        await answering;
    }

    [Fact]
    public async Task While_the_answerer_is_still_asking_after_a_killed_caller_it_takes_a_second_call()
    {
        await using var bench = new Ax25Bench(collisions: CollisionModel.Lose);
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        var typed = new ScriptedReader();
        _ = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, stop.Token);
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the connection and the banner");
        typed.Say("before");
        await bench.PumpAsync(() => bench.Answerer.Link.Sessions is [{ Context: { VS: 2, VA: 2 } }], "the echo to be acknowledged");

        // The caller is not heard from again; after the idle time the answerer polls it and waits for an answer.
        bench.Caller.SilentFrom = 0;
        await bench.PumpAsync(() => bench.Answerer.Link.Sessions is [{ CurrentState: "TimerRecovery" }], "the answerer to poll a quiet link");
        bench.Answerer.Link.Sessions[0].Context.VR.Should().NotBe(0, "the new caller starts from another number than the old one stopped at");

        await bench.RestartCallerAsync();
        bench.Answerer.Link.Sessions.Should().ContainSingle().Which.CurrentState.Should().Be("TimerRecovery");
        await SecondCallAsync(bench, stop.Token);
        await stop.CancelAsync();
        await answering;
    }

    [Fact]
    public async Task After_a_clean_disconnect_the_same_answerer_takes_a_second_call()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> first = bench.Caller.Link.CallAsync("M0XYZ-1", 1000, null, stop.Token);
        await bench.PumpToEndAsync(bench.Caller, first, "the first call to end");
        (await first).Should().Be(0);

        await bench.RestartCallerAsync();
        await SecondCallAsync(bench, stop.Token);
        await stop.CancelAsync();
        await answering;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_caller_that_was_killed_the_same_answerer_takes_a_second_call(bool midTransfer)
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        var typed = new ScriptedReader();
        _ = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, stop.Token);
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the connection and the banner");
        typed.Say("before");
        await bench.PumpAsync(() => bench.Answerer.Link.Sessions is [{ Context: { VS: 2, VA: 2 } }], "the echo to be acknowledged");
        if (midTransfer)
        {
            typed.Say("SEND 20000");
            await bench.PumpAsync(() => bench.Answerer.Link.Sessions is [{ Context: var c }] && c.VS != c.VA && bench.Caller.Link.Said.Any(IsPatternLine), "part of the transfer, with frames not acknowledged");
        }

        await bench.RestartCallerAsync();
        bench.Answerer.Link.Said.Should().NotContain("Disconnected from G4ABC-1", "nobody told the answerer");
        await SecondCallAsync(bench, stop.Token);
        await stop.CancelAsync();
        await answering;
    }

    /// <summary>A second call, from a program that knows nothing of the first: a transfer asked for by <c>--get</c>, which needs the banner to come first, and a clean end.</summary>
    private static async Task SecondCallAsync(Ax25Bench bench, CancellationToken stop)
    {
        Task<int> second = bench.Caller.Link.CallAsync("M0XYZ-1", 1000, null, stop);
        await bench.PumpToEndAsync(bench.Caller, second, "the second call to end");
        (await second).Should().Be(0, "every byte arrived and none was damaged");
        bench.Answerer.Link.Said.Count(line => line == "Connected from G4ABC-1").Should().Be(2);
        bench.Answerer.Link.Said.Should().NotContain(line => line.StartsWith("Link error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Answer_with_once_stops_after_the_first_session_has_ended()
    {
        await using var bench = new Ax25Bench();
        var callerSent = TraceSent(bench.Caller);
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token, once: true);

        // Issue #999: the tool stops its transmitter as soon as the command returns, so the answerer's does here. Whatever the answerer still owed the channel then is never sent.
        bool owedAtReturn = false;
        _ = answering.ContinueWith(
            _ =>
            {
                owedAtReturn = !bench.Answerer.Link.Transport.Idle;
                bench.Answerer.Rig.StopTransmitter();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 100, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the first session to end and the answerer to stop");
        await bench.PumpToEndAsync(bench.Answerer, answering, "the first session to end and the answerer to stop");

        (await answering).Should().Be(0);
        (await calling).Should().Be(0);
        owedAtReturn.Should().BeFalse("the answerer returns only once its UA to the DISC has gone");
        bench.Answerer.Link.Said.Should().Contain(line => line.StartsWith("Disconnected from", StringComparison.Ordinal));
        bench.Caller.Link.Said.Should().Contain("Disconnected from M0XYZ-1");
        bench.Caller.Link.Said.Should().NotContain(line => line.StartsWith("Link error", StringComparison.Ordinal), "the caller had its UA and did not run out of retries");
        Count(callerSent, Ax25FrameType.Disc).Should().Be(1, "the first DISC was answered: the caller did not key its radio to repeat it");
    }

    [Fact]
    public async Task A_call_stopped_while_connected_sends_its_disconnect_and_ends_when_it_is_answered()
    {
        await using var bench = new Ax25Bench();
        var callerSent = TraceSent(bench.Caller);
        Task discSent = DiscSent(bench.Caller);
        await bench.StartAsync();
        using var answererStop = new CancellationTokenSource();
        using var callerStop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(answererStop.Token);
        var typed = new ScriptedReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, callerStop.Token);
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the connection and the banner");

        await callerStop.CancelAsync();

        // The clock stands still while the call waits for a thread, before its DISC and after the answer: pumped through either wait it can run out the call's grace (see the next test).
        await Eventually.SignalAsync(discSent, "the call's DISC to go");
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("Disconnected from M0XYZ-1"), "the answer to the DISC");
        await Eventually.SignalAsync(calling, "the call to end");

        (await calling).Should().Be(0, "the link was closed cleanly");
        Count(callerSent, Ax25FrameType.Disc).Should().Be(1);
        bench.Caller.Link.Said.Should().Contain("Disconnected from M0XYZ-1");
        bench.Answerer.Link.Said.Should().Contain("Disconnected from G4ABC-1", "the peer was told");
        await answererStop.CancelAsync();
        await answering;
    }

    [Fact]
    public async Task A_call_stopped_while_connected_gives_up_after_its_grace_when_the_disconnect_is_not_answered()
    {
        await using var bench = new Ax25Bench();
        var callerSent = TraceSent(bench.Caller);
        Task discSent = DiscSent(bench.Caller);

        // The stack's acknowledgement timer for a link that is up is not the 30 s first-contact figure: the tool retunes it from
        // what the modem measures (13.9 s here), and the burst that carries the DISC sets it again from that burst's own reply
        // wait, as low as 10.7 s, 0.7 s longer than the grace. Only what falls inside the grace is this test's subject, so the
        // timer is pinned at first contact, well outside it, and no retry can land inside however long a thread takes.
        bench.Caller.Link.TuningOverride = state =>
            (state is { } known ? LinkTuner.Compute(known, OfdmFmLinkTuning.FrameBytes) : new Tuning(1, LinkTuner.FirstContactT1)) with { T1V = LinkTuner.FirstContactT1 };
        await bench.StartAsync();
        using var answererStop = new CancellationTokenSource();
        using var callerStop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(answererStop.Token);
        var typed = new ScriptedReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, callerStop.Token);
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the connection and the banner");

        // The answering station goes off the air: nothing will answer the DISC.
        bench.Answerer.Rig.StopTransmitter();
        DateTimeOffset stopped = bench.Clock.GetUtcNow();
        await callerStop.CancelAsync();

        // The give-up is a line the call writes after its continuation is resumed on a thread, and pumping until that line
        // leaves the clock running while the continuation waits: a 400 ms hold of that continuation took the stack clock to
        // 15.74 s, past the retuned timer, and the stack sent its DISC again (found 2, CI run 49155933311). The DISC is the
        // same: the call sends it from the continuation that sees the stop, and pumping until it went ran the clock for as
        // long as that continuation waited for a thread, once more than the whole grace, so the time the test then computed
        // was already past. Nothing needs the clock to send it, so the test waits for it as a signal with the clock stopped,
        // and moves the clock itself.
        await Eventually.SignalAsync(discSent, "the call's DISC to go");
        bench.Clock.GetUtcNow().Should().Be(stopped, "nothing moved the stack clock while the DISC went");
        TimeSpan step = TimeSpan.FromMilliseconds(20);

        // Short of the grace the call has not given up. The deadline was armed after the stop and before the DISC went, both
        // at this instant on the stack clock, so it is the grace from now: a grace of nothing would have returned here, and fail.
        bench.Clock.Advance(Ax25Link.DisconnectGrace - step);
        bench.Caller.Link.Said.Should().NotContain("No answer to the disconnect from M0XYZ-1; stopping", "the grace has not run out");
        calling.IsCompleted.Should().BeFalse("the grace has not run out");

        // Past the grace: the deadline has now run out, and the call's own line is the signal that it did.
        bench.Clock.Advance(2 * step);
        await Eventually.SignalAsync(calling, "the call to end");

        (await calling).Should().Be(1);
        bench.Caller.Link.Said.Should().Contain("No answer to the disconnect from M0XYZ-1; stopping");

        // It waited out its grace, and it did so on its own: with the stack's T1 at 30 s only the first DISC has gone when the
        // grace ends, and the stack's ten retries are still minutes away. Nothing here is timed on the real clock.
        (bench.Clock.GetUtcNow() - stopped).Should().BeGreaterThanOrEqualTo(Ax25Link.DisconnectGrace, "the grace, not the stack's ten retries");
        Count(callerSent, Ax25FrameType.Disc).Should().Be(1, "the stack's own T1 is at first contact, so the call gave up on its grace");
        await answererStop.CancelAsync();
        await answering;
    }

    [Fact]
    public async Task A_call_stopped_while_dialling_gives_up_at_once()
    {
        await using var bench = new Ax25Bench();
        var callerSent = TraceSent(bench.Caller);
        await bench.StartAsync();
        using var callerStop = new CancellationTokenSource();

        // Nobody is M9ZZZ-1: the SABM is never answered, and the stack would repeat it at its first-contact timer for minutes.
        Task<int> calling = bench.Caller.Link.CallAsync("M9ZZZ-1", null, new ScriptedReader(), callerStop.Token);
        await bench.PumpAsync(() => Count(callerSent, Ax25FrameType.Sabme) + Count(callerSent, Ax25FrameType.Sabm) >= 1, "the first SABM");
        DateTimeOffset stopped = bench.Clock.GetUtcNow();
        await callerStop.CancelAsync();

        // The stop is a signal, not something the stack has to be pumped to see: the call returns 1 as soon as the token is cancelled, so the task itself is the thing to wait on, and the clock must not have moved.
        await Eventually.SignalAsync(calling, "the call to give up");

        (await calling).Should().Be(1);
        bench.Caller.Link.Said.Should().Contain("Could not connect to M9ZZZ-1: stopped");
        (bench.Clock.GetUtcNow() - stopped).Should().Be(TimeSpan.Zero, "it is not waited out");
    }

    [Fact]
    public async Task A_link_error_is_reported_and_the_answering_session_carries_on()
    {
        // Issue #989, its own test (#999): a DL-ERROR indication is information, not the end of the link. An RR response with F=1, when the answerer has no poll outstanding, is DL-ERROR A (AX.25 2.2, Connected state).
        await using var bench = new Ax25Bench();
        var callerSent = TraceSent(bench.Caller);
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token, once: true);
        var typed = new ScriptedReader();
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", null, typed, stop.Token);
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("pdn-ofdm M0XYZ-1"), "the connection and the banner");
        typed.Say("before the error");
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("before the error"), "the echo");

        // Everything the answerer sent has been acknowledged, so the caller's last N(R) is the answerer's V(S): the RR is in sequence and differs from a real one only in its F bit.
        string last;
        lock (callerSent)
        {
            last = callerSent[^1];
        }

        byte nr = byte.Parse(last.Split("nr=")[1].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        byte[] unsolicited = Ax25Frame.Rr(new Callsign("M0XYZ", 1), new Callsign("G4ABC", 1), nr, isCommand: false, pollFinal: true, extended: true).ToBytes();
        await bench.Caller.Link.Transport.SendAsync(unsolicited);
        await bench.PumpAsync(() => bench.Answerer.Link.Said.Any(l => l.StartsWith("Link error with G4ABC-1", StringComparison.Ordinal)), "the answerer to report the link error");

        typed.Say("after the error");
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("after the error"), "the echo after the error");

        answering.IsCompleted.Should().BeFalse("with --once the answerer ends with the session, and the session did not end");
        bench.Answerer.Link.Said.Should().NotContain(l => l.StartsWith("Disconnected from", StringComparison.Ordinal));
        typed.Say("BYE");
        await bench.PumpToEndAsync(bench.Caller, calling, "the session to end");
        await bench.PumpToEndAsync(bench.Answerer, answering, "the session to end");
        (await calling).Should().Be(0);
    }

    [Fact]
    public async Task Answer_without_once_keeps_answering_after_the_first_session_has_ended()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 100, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the first session to end");

        (await calling).Should().Be(0);
        answering.IsCompleted.Should().BeFalse("without --once the command runs until it is stopped");
        stop.Cancel();
        (await answering).Should().Be(0);
    }

    [Fact]
    public async Task Frames_the_port_refuses_while_it_is_closing_are_not_reported()
    {
        await using var rig = new StationRig();
        rig.Host.SetIdentity("G4ABC-1");
        await using var log = new StampedLog(rig.Clock, _ => { });
        var link = new Ax25Link(rig.Host, "G4ABC-1", rig.Clock, log);
        await link.StartAsync();
        var refused = new TaskCompletionSource();
        link.Transport.Refused += _ => refused.TrySetResult();
        byte[] frame = Ax25Frame.Ui(new Callsign("M0XYZ", 1), new Callsign("G4ABC", 1), "x"u8, Ax25Frame.PidNoLayer3).ToBytes();
        Task<Packet.Ax25.Transport.TxCompletion> sent = link.Transport.SendAwaitingCompletionAsync(frame);

        await link.DisposeAsync();
        await Eventually.SignalAsync(refused.Task, "the transport to refuse the frame the closing port still held");
        await Assert.ThrowsAsync<InvalidOperationException>(() => sent);

        link.Said.Should().NotContain(line => line.Contains("frame port closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_frame_equal_to_one_still_waiting_in_the_modem_is_not_sent_again_and_its_task_ends_as_the_originals_does()
    {
        await using var rig = new StationRig();
        rig.Host.SetIdentity("G4ABC");
        using var port = ModemFramePort.Attach(rig.Host);
        var transport = new ModemAx25Transport(port, rig.Host, rig.Clock);
        byte[] frame = Ax25Frame.Ui(new Callsign("M0XYZ", 1), new Callsign("G4ABC", 1), "x"u8, Ax25Frame.PidNoLayer3).ToBytes();
        rig.StartTransmitter();

        Task<Packet.Ax25.Transport.TxCompletion> first = transport.SendAwaitingCompletionAsync(frame);
        Task<Packet.Ax25.Transport.TxCompletion> repeat = transport.SendAwaitingCompletionAsync(frame);
        Task<Packet.Ax25.Transport.TxCompletion> other = transport.SendAwaitingCompletionAsync(Ax25Frame.Ui(new Callsign("M0XYZ", 1), new Callsign("G4ABC", 1), "y"u8, Ax25Frame.PidNoLayer3).ToBytes());
        await rig.PumpAsync(() => first.IsCompleted && other.IsCompleted, "the frames to go");
        await rig.FeedAsync(100);
        await rig.IdleAsync();

        (await repeat).Completed.Should().Be((await first).Completed, "the repeat ends with the original");
        rig.Transmitted.Should().HaveCount(2, "one datagram for the two equal frames and one for the other");

        // Once the original has gone, an equal frame is a new one.
        Task<Packet.Ax25.Transport.TxCompletion> again = transport.SendAwaitingCompletionAsync(frame);
        await rig.PumpAsync(() => again.IsCompleted, "the frame to go again");
        rig.Transmitted.Should().HaveCount(3);
        await transport.DisposeAsync();
    }

    [Fact]
    public async Task A_frame_the_modem_refuses_is_reported_once_with_its_reason_and_the_task_fails()
    {
        await using var rig = new StationRig();
        rig.Host.SetIdentity("G4ABC");
        using var port = ModemFramePort.Attach(rig.Host);
        var transport = new ModemAx25Transport(port, rig.Host, rig.Clock);
        var reasons = new List<string>();
        transport.Refused += reasons.Add;
        byte[] tooBig = Ax25Frame.Ui(new Callsign("M0XYZ", 1), new Callsign("G4ABC", 1), new byte[600], Ax25Frame.PidNoLayer3).ToBytes();

        Task<Packet.Ax25.Transport.TxCompletion> sent = transport.SendAwaitingCompletionAsync(tooBig);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sent);
        reasons.Should().ContainSingle().Which.Should().Contain("too large");
        await transport.DisposeAsync();
    }

    [Fact]
    public async Task A_repeat_of_a_frame_the_port_closes_on_fails_as_the_original_does()
    {
        await using var rig = new StationRig();
        rig.Host.SetIdentity("G4ABC");
        var port = ModemFramePort.Attach(rig.Host);
        var transport = new ModemAx25Transport(port, rig.Host, rig.Clock);
        byte[] frame = Ax25Frame.Ui(new Callsign("M0XYZ", 1), new Callsign("G4ABC", 1), "x"u8, Ax25Frame.PidNoLayer3).ToBytes();

        Task<Packet.Ax25.Transport.TxCompletion> first = transport.SendAwaitingCompletionAsync(frame);
        Task<Packet.Ax25.Transport.TxCompletion> repeat = transport.SendAwaitingCompletionAsync(frame);
        port.Dispose();

        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => repeat);
        await transport.DisposeAsync();
    }
}
