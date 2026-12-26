using System.Collections.Concurrent;
using System.Threading.Channels;
using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Linux;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary><c>pdn-ofdm tone</c> at a terminal: the arrows, the level they change and the status line.</summary>
public partial class ToneTests
{
    [Fact]
    public async Task The_arrows_move_one_figure_held_by_the_card_and_a_trim_and_leave_the_time_alone()
    {
        var keys = new FakeTerminal();
        FakeMixer card = FakeMixer.Cm108();
        await using var rig = new Rig("--channel 12.5 --seconds 2", blockKeyup: 2, terminal: keys, mixer: card);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Level -20.0 dB, 2 s left");

        keys.Press(ToneKey.Up);
        await keys.ShownAsync("Level -19.0 dB, 2 s left");
        keys.Press(ToneKey.Down);
        await keys.ShownAsync("Level -20.0 dB, 2 s left", times: 2);
        keys.Press(ToneKey.Left);
        await keys.ShownAsync("Level -20.1 dB, 2 s left");
        keys.Press(ToneKey.Down);
        await keys.ShownAsync("Level -21.1 dB, 2 s left");
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        card.PlaybackDb("Speaker").Should().Be(-21, "the quietest step at or above -21.1");
        float[] tone = rig.Output.Keyups[1];
        tone.Should().HaveCount((Rate * 320 / 1000) + (2 * Rate), "a key does not lengthen the tone");
        ((double)tone[^Rate..].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -0.1 / 20), 0.0005, "the tool makes up the rest");
        rig.Events[^1].Should().Be("unkey");
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Up/Down 1 dB, Left/Right 0.1 dB.", StringComparison.Ordinal));
        rig.Lines.Should().NotContain(line => line.Contains("Transmit level", StringComparison.Ordinal), "there is one level on the screen");
        rig.Lines[^2].Should().EndWith("Tone stopped; PTT released");
        rig.Lines[^1].Should().EndWith("Level -21.1 dB, saved for this card.");
        rig.Lines.Should().NotContain(line => line.Contains("Speaker", StringComparison.Ordinal) || line.Contains("--level", StringComparison.Ordinal) || line.Contains("alsactl", StringComparison.Ordinal));
        keys.Shown.Should().BeEmpty("the status line is removed");
    }

    [Fact]
    public async Task Without_a_usable_mixer_the_figure_is_the_tools_own_level()
    {
        var keys = new FakeTerminal();
        await using var rig = new Rig("--channel 12.5 --seconds 2", blockKeyup: 2, terminal: keys);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Level 0.0 dB, 2 s left");

        keys.Press(ToneKey.Down);
        await keys.ShownAsync("Level -1.0 dB, 2 s left");
        keys.Press(ToneKey.Right);
        await keys.ShownAsync("Level -0.9 dB, 2 s left");
        keys.Press(ToneKey.Left);
        await keys.ShownAsync("Level -1.0 dB, 2 s left", times: 2);
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        float[] tone = rig.Output.Keyups[1];
        tone.Should().HaveCount((Rate * 320 / 1000) + (2 * Rate));
        ((double)tone[^Rate..].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -1.0 / 20), 0.0005);
        rig.Lines[^1].Should().EndWith("Level -1.0 dB, saved for this card.");
    }

    [Fact]
    public async Task Ctrl_c_while_adjusting_releases_the_ptt_and_still_says_the_level()
    {
        var keys = new FakeTerminal();
        await using var rig = new Rig("--channel 12.5", blockKeyup: 2, terminal: keys, mixer: FakeMixer.Cm108());
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Level -20.0 dB, 60 s left");

        rig.Stopping.Interrupt(keyboard: true);
        // The run releases again on its own thread, so this need not be the last.
        rig.Events.Should().Contain("unkey by stop");
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        rig.Lines[^1].Should().EndWith("Tone stopped; PTT released", "no key was pressed, so there is nothing to save or say");
        Directory.GetFiles(Path.Combine(rig.State, "machine"), "level-*").Should().BeEmpty();
    }

    [Fact]
    public async Task A_terminal_that_fails_does_not_stop_the_tone_or_hold_the_ptt()
    {
        var keys = new FakeTerminal { Broken = true };
        await using var rig = new Rig("--channel 12.5 --seconds 1", terminal: keys, mixer: FakeMixer.Cm108());

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Events.Count(e => e == "key").Should().Be(2);
        rig.Events[^1].Should().Be("unkey");
        rig.Output.Keyups[1].Should().HaveCount((Rate * 320 / 1000) + Rate);
    }

    [Fact]
    public async Task Away_from_a_terminal_the_card_is_not_touched_and_nothing_new_is_said()
    {
        FakeMixer card = FakeMixer.Cm108();
        await using var rig = new Rig("--channel 12.5 --seconds 1", mixer: card);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
        card.Refreshes.Should().Be(0);
        rig.Lines.Should().NotContain(line => line.Contains("Up/Down", StringComparison.Ordinal) || line.Contains("unchanged", StringComparison.Ordinal));
        rig.Lines[^1].Should().EndWith("Tone stopped; PTT released");
    }

    [Theory]
    [InlineData(-20.0, -20.0, 0.0)]
    [InlineData(-19.9, -19.0, -0.9)]
    [InlineData(-19.1, -19.0, -0.1)]
    [InlineData(0.3, 0.0, 0.3)]
    [InlineData(5.0, 0.0, 0.4)]
    [InlineData(-36.5, -36.0, -0.5)]
    [InlineData(-80.0, -36.0, -30.0)]
    public void On_1_dB_steps_the_card_takes_the_step_at_or_above_and_the_tool_the_rest(double wanted, double cardDb, double own)
    {
        // The CM108's Speaker: raw 0 is mute, 1 to 37 are -36 to 0 dB.
        static double? Level(long raw) => raw == 0 ? null : raw - 37;
        double total = LevelSplit.Reachable(wanted, -36, 0);

        double at = Level(MixerStep.LowestAtOrAbove(0, 37, total, Level))!.Value;

        at.Should().Be(cardDb);
        LevelSplit.Own(total, at).Should().Be(own);
    }

    [Fact]
    public void Fine_and_uneven_steps_are_found_by_their_decibels_and_never_mute()
    {
        static double? Fine(long raw) => raw * 0.25;
        MixerStep.LowestAtOrAbove(-100, 0, -3.1, Fine).Should().Be(-12, "-3.00 is the first at or above -3.1");

        double?[] table = [null, -50, -30, -18, -12, -11, -10.5, 0];
        double? Uneven(long raw) => table[raw];
        MixerStep.LowestAtOrAbove(0, 7, -29, Uneven).Should().Be(3);
        MixerStep.LowestAtOrAbove(0, 7, -10.6, Uneven).Should().Be(6);
        MixerStep.LowestAtOrAbove(0, 7, -90, Uneven).Should().Be(1, "not the mute step");
        MixerStep.LowestAtOrAbove(0, 7, 3, Uneven).Should().Be(7);
    }

    [Fact]
    public async Task The_figure_stops_at_what_the_card_and_level_can_reach_between_them()
    {
        FakeMixer card = FakeMixer.Cm108();
        var level = Level(PlaybackControl.TryOpen(card), 0);

        for (int i = 0; i < 50; i++)
        {
            await level.StepAsync(1, false);
        }

        level.Current().Should().Be("Level 0.4 dB", "the top step, and the little that --level may raise");
        card.PlaybackDb("Speaker").Should().Be(0);
        for (int i = 0; i < 100; i++)
        {
            await level.StepAsync(-1, false);
        }

        level.Current().Should().Be("Level -66.0 dB");
        card.Find("Speaker")!.Playback!.Raw.Should().Be(1, "the step below is the card's mute");
    }

    [Fact]
    public async Task Nothing_moves_until_a_key_and_then_the_split_is_the_tools()
    {
        FakeMixer card = FakeMixer.Cm108();
        var level = Level(PlaybackControl.TryOpen(card), -3.3);

        level.Current().Should().Be("Level -23.3 dB");
        card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
        level.Output.Gain.Should().Be(1);

        await level.StepAsync(1, true);

        level.Current().Should().Be("Level -23.2 dB");
        card.PlaybackDb("Speaker").Should().Be(-23);
        level.Output.Gain.Should().BeApproximately((float)Math.Pow(10, (-0.2 + 3.3) / 20), 1e-5f);
    }

    [Fact]
    public async Task A_card_with_uneven_steps_still_shows_one_true_figure()
    {
        var card = new FakeMixer("hw:1", new FakeControl
        {
            Name = "PCM",
            Playback = new FakeLevel { Max = 3, Raw = 1, MinDb = -20, MaxDb = 0, Table = [-20, -13.5, -6, 0] },
        });
        var level = Level(PlaybackControl.TryOpen(card), 0);

        await level.StepAsync(1, false);

        level.Current().Should().Be("Level -12.5 dB");
        card.PlaybackDb("PCM").Should().Be(-6);
        level.Snapshot("card").Should().Be(new SavedLevel("card", "PCM", -12.5, -6, -6.5));
    }

    [Fact]
    public void The_playback_control_is_the_daemons_first_with_a_db_scale()
    {
        var level = new FakeLevel { Max = 10, Raw = 5, MinDb = -10, MaxDb = 0 };
        var raw = new FakeLevel { Max = 10, Raw = 5 };

        PlaybackControl.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Master", Playback = level }, new FakeControl { Name = "PCM", Playback = level }))!
            .Control.Should().Be("PCM");
        PlaybackControl.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Speaker" }, new FakeControl { Name = "PCM", Playback = level }))!
            .Control.Should().Be("PCM");
        PlaybackControl.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Speaker", Playback = raw })).Should().BeNull();
        PlaybackControl.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Speaker", Playback = raw }, new FakeControl { Name = "PCM", Playback = level }))!
            .Control.Should().Be("PCM");
        PlaybackControl.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Mic", Capture = level })).Should().BeNull();
        PlaybackControl.TryOpen(new ThrowingMixer()).Should().BeNull();
        PlaybackControl.TryOpen(null).Should().BeNull();
    }

    [Fact]
    public async Task The_tools_own_level_keeps_to_the_range_of_level()
    {
        var level = Level(null, 0);

        level.Pressed.Should().BeFalse();
        await level.StepAsync(1, false);
        level.Current().Should().Be("Level 0.4 dB");
        level.Output.Gain.Should().BeApproximately((float)Math.Pow(10, 0.4 / 20), 1e-6f);
        for (int i = 0; i < 100; i++)
        {
            await level.StepAsync(-1, false);
        }

        level.Current().Should().Be("Level -30.0 dB");
        level.Snapshot("card").Should().Be(new SavedLevel("card", null, -30, null, -30));
    }

    [Fact]
    public async Task Keys_typed_before_the_tone_are_dropped_and_the_seconds_count_down()
    {
        var keys = new FakeTerminal();
        var clock = new FakeTimeProvider();
        var level = Level(null, 0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        keys.Press(ToneKey.Down);

        Task run = new ToneAdjuster(keys, level, new LevelMemory(new SavedLevelStore(Path.Combine(Path.GetTempPath(), "pdn-ofdm-none"), null), "card"), clock).RunAsync(started.Task, sent.Task, 3, _ => { }, CancellationToken.None);
        keys.Shown.Should().BeEmpty("nothing is shown before the tone");
        started.SetResult();
        await keys.ShownAsync("Level 0.0 dB, 3 s left");
        using var patience = new CancellationTokenSource(Rig.Patience);
        while (!keys.Shown.EndsWith(", 0 s left", StringComparison.Ordinal))
        {
            patience.Token.ThrowIfCancellationRequested();
            clock.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
        }

        sent.SetResult();
        await run.WaitAsync(Rig.Patience);
        keys.Shown.Should().BeEmpty();
        level.Current().Should().Be("Level 0.0 dB", "the key was typed before the tone");
    }

    [Fact]
    public async Task The_console_terminal_redraws_in_place_and_keeps_lines_clear_of_the_status()
    {
        var written = new List<string>();
        var typed = new Queue<ConsoleKey?>([ConsoleKey.A, ConsoleKey.UpArrow, ConsoleKey.DownArrow, ConsoleKey.LeftArrow, ConsoleKey.RightArrow]);
        var terminal = new ConsoleToneTerminal(written.Add, () => typed.Count > 0 ? typed.Dequeue() : null, () => true, new FakeTimeProvider());

        (await terminal.ReadAsync(CancellationToken.None)).Should().Be(ToneKey.Up);
        (await terminal.ReadAsync(CancellationToken.None)).Should().Be(ToneKey.Down);
        (await terminal.ReadAsync(CancellationToken.None)).Should().Be(ToneKey.Left);
        (await terminal.ReadAsync(CancellationToken.None)).Should().Be(ToneKey.Right);
        terminal.Line("one");
        terminal.Status("long status");
        terminal.Status("long status");
        terminal.Status("short");
        terminal.Line("two");
        terminal.ClearStatus();
        terminal.Line("three");

        written.Should().Equal("one\n", "\rlong status", "\rshort      ", "\r     \rtwo\nshort", "\r     \r", "three\n");
    }

    [Fact]
    public void Nothing_of_the_status_line_is_drawn_from_the_background()
    {
        var written = new List<string>();
        bool foreground = true;
        var terminal = new ConsoleToneTerminal(written.Add, () => null, () => foreground, new FakeTimeProvider());
        terminal.Status("status");

        foreground = false;
        terminal.Status("later");
        terminal.Line("one");
        terminal.ClearStatus();
        foreground = true;
        terminal.Line("two");

        written.Should().Equal("\rstatus", "one\n", "two\n");
    }

    [Theory]
    [InlineData(5, 1, 6, true)]
    [InlineData(5, -1, 4, true)]
    [InlineData(10, 1, 10, false)]
    [InlineData(1, -1, 1, false)]
    [InlineData(0, -1, 0, false)]
    [InlineData(0, 1, 1, true)]
    public void A_step_stops_at_the_top_and_short_of_mute(long from, int steps, long to, bool moved)
    {
        long[] channels = [from];

        MixerStep.Move(channels, 0, 10, steps, raw => raw == 0).Should().Be(moved);

        channels[0].Should().Be(to);
    }

    [Fact]
    public void A_move_of_several_steps_down_ends_at_the_lowest_level_not_mute()
    {
        long[] channels = [10, 3];

        MixerStep.Move(channels, 0, 20, -4, raw => raw == 0).Should().BeTrue();

        channels.Should().Equal([6L, 1L]);
    }

    [Fact]
    public void Each_channel_steps_from_its_own_value()
    {
        long[] channels = [10, 4];

        MixerStep.Move(channels, 0, 10, 1, _ => false).Should().BeTrue("one channel still has room");
        channels.Should().Equal(10, 5);
        MixerStep.Move(channels, 0, 10, -1, _ => false).Should().BeTrue();
        channels.Should().Equal(9, 4);
        long[] low = [3, 1];
        MixerStep.Move(low, 0, 10, -1, raw => raw == 0).Should().BeTrue();
        low.Should().Equal([2L, 1L], "the quieter channel does not step into mute");
    }

    [Fact]
    public void A_control_switched_off_reads_muted()
    {
        var card = new FakeMixer("hw:1", new FakeControl { Name = "Speaker", PlaybackOn = false, Playback = new FakeLevel { Max = 10, Raw = 5, MinDb = -10, MaxDb = 0 } });
        var level = Level(PlaybackControl.TryOpen(card), 0);

        level.Current().Should().Be("Level -5.0 dB muted");
    }

    [Theory]
    [InlineData("", 65)]
    [InlineData("--seconds 40", 45)]
    [InlineData("--seconds 1", 30)]
    public async Task The_tones_key_up_limit_is_just_above_its_length(string seconds, int limit)
    {
        await using var rig = new Rig($"--channel 12.5 {seconds}", blockKeyup: 2);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);

        rig.Clock.Advance(TimeSpan.FromSeconds(limit) - TimeSpan.FromMilliseconds(1));
        rig.Events[^1].Should().Be("key", "the tone is still allowed");
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));

        rig.Events[^1].Should().Be("unkey");
        rig.Output.LetGo();
        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(1);
        rig.Lines.Should().ContainSingle(line => line.EndsWith($"transmit: keyed for {limit} s and the audio output is not taking samples; PTT released", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_mixer_that_throws_during_the_tone_leaves_the_tone_to_finish_and_the_ptt_released()
    {
        var keys = new FakeTerminal();
        var card = new FailingMixer(FakeMixer.Cm108());
        await using var rig = new Rig("--channel 12.5 --seconds 2", blockKeyup: 2, terminal: keys, mixer: card);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Level -20.0 dB, 2 s left");

        card.Gone = true;
        keys.Press(ToneKey.Up);
        using (var patience = new CancellationTokenSource(Rig.Patience))
        {
            // The tone is let go only once the failure has been met.
            while (!rig.Lines.Any(line => line.EndsWith("Arrow keys off: gone", StringComparison.Ordinal)))
            {
                patience.Token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }

        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        rig.Output.Keyups[1].Should().HaveCount((Rate * 320 / 1000) + (2 * Rate));
        rig.Events[^1].Should().Be("unkey");
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Arrow keys off: gone", StringComparison.Ordinal));
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Tone stopped; PTT released", StringComparison.Ordinal));
        rig.Lines[^1].Should().EndWith("Tone stopped; PTT released", "a level that could not be followed is not saved");
        Directory.GetFiles(Path.Combine(rig.State, "machine"), "level-*").Should().BeEmpty();
    }

    /// <summary>A card that works until it is <see cref="Gone"/>, then throws.</summary>
    private sealed class FailingMixer(FakeMixer card) : IAlsaMixer
    {
        private volatile bool _gone;

        public bool Gone
        {
            set => _gone = value;
        }

        public string Card => card.Card;

        public IReadOnlyList<string> Controls => card.Controls;

        public void Refresh() => Check();

        public bool TrySetDb(string control, MixerDirection direction, double decibels) => card.TrySetDb(control, direction, decibels);

        public double? ReadStepDb(string control, MixerDirection direction, int steps) => card.ReadStepDb(control, direction, steps);

        public bool TrySetStep(string control, MixerDirection direction, int steps) => card.TrySetStep(control, direction, steps);

        public MixerDbRange? ReadDbRange(string control, MixerDirection direction) => card.ReadDbRange(control, direction);

        public bool TrySetVolume(string control, MixerDirection direction, int percent) => card.TrySetVolume(control, direction, percent);

        public bool TryStepVolume(string control, MixerDirection direction, int steps)
        {
            Check();
            return card.TryStepVolume(control, direction, steps);
        }

        public int StepsTo(string control, MixerDirection direction, double decibels) => card.StepsTo(control, direction, decibels);

        public bool TryReadVolume(string control, MixerDirection direction, out int percent, out double? decibels)
        {
            Check();
            return card.TryReadVolume(control, direction, out percent, out decibels);
        }

        public bool TrySetSwitch(string control, bool on) => card.TrySetSwitch(control, on);

        public bool TryReadSwitch(string control, out bool on) => card.TryReadSwitch(control, out on);

        public void Dispose() => card.Dispose();

        private void Check()
        {
            if (_gone)
            {
                throw new IOException("gone");
            }
        }
    }

    private static ToneLevel Level(PlaybackControl? card, double own, double given = 0) =>
        new(card, new NullOutput(), own, given, new FakeTimeProvider(), TimeSpan.Zero);

    [Fact]
    public async Task Going_up_across_a_card_step_the_tool_turns_down_first_and_the_card_waits_for_the_queued_audio()
    {
        FakeMixer card = FakeMixer.Cm108();
        var clock = new FakeTimeProvider();
        var level = new ToneLevel(PlaybackControl.TryOpen(card), new NullOutput(), 0, 0, clock, ToneLevel.Settle);

        Task up = level.StepAsync(1, fine: true);

        level.Output.Gain.Should().BeApproximately((float)Math.Pow(10, -0.9 / 20), 1e-5f);
        card.PlaybackDb("Speaker").Should().Be(-20, "the card waits");
        up.IsCompleted.Should().BeFalse();
        clock.Advance(ToneLevel.Settle);
        await up.WaitAsync(Rig.Patience);
        card.PlaybackDb("Speaker").Should().Be(-19);

        // Going down, the card moves at once and only then does the tool turn up.
        Task down = level.StepAsync(-1, fine: true);
        down.IsCompleted.Should().BeTrue();
        card.PlaybackDb("Speaker").Should().Be(-20);
        level.Output.Gain.Should().Be(1);
    }

    [Fact]
    public async Task A_wait_cut_short_still_moves_the_card()
    {
        FakeMixer card = FakeMixer.Cm108();
        var level = new ToneLevel(PlaybackControl.TryOpen(card), new NullOutput(), 0, 0, new FakeTimeProvider(), ToneLevel.Settle);
        using var cancel = new CancellationTokenSource();

        Task up = level.StepAsync(1, fine: true, cancel.Token);
        await cancel.CancelAsync();
        await up.WaitAsync(Rig.Patience);

        card.PlaybackDb("Speaker").Should().Be(-19);
    }

    [Fact]
    public void The_scaled_output_disposes_what_it_wraps()
    {
        var inner = new NullOutput();

        new ScaledOutput(inner).Dispose();

        inner.Disposed.Should().BeTrue();
    }

    private sealed class NullOutput : IAudioOutput, IDisposable
    {
        public int SampleRate => Rate;

        public void Write(ReadOnlySpan<float> samples)
        {
        }

        public void Drain()
        {
        }

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    /// <summary>Keys pressed by the test, and what the status line says.</summary>
    private sealed class FakeTerminal : IToneTerminal
    {
        private readonly Channel<ToneKey> _keys = System.Threading.Channels.Channel.CreateUnbounded<ToneKey>();
        private readonly ConcurrentQueue<string> _drawn = new();
        private readonly SemaphoreSlim _draws = new(0);
        private volatile string _shown = "";

        public bool Broken { get; init; }

        public string Shown => _shown;

        public void Press(ToneKey key) => _keys.Writer.TryWrite(key);

        /// <summary>Waits until <paramref name="text"/> has been drawn after something else <paramref name="times"/> times.</summary>
        public async Task ShownAsync(string text, int times = 1)
        {
            while (Changes().Count(drawn => drawn == text) < times)
            {
                (await _draws.WaitAsync(Rig.Patience)).Should().BeTrue($"'{text}' should be shown, not '{Shown}'");
            }
        }

        public void Discard()
        {
            while (_keys.Reader.TryRead(out _))
            {
            }
        }

        public Task<ToneKey> ReadAsync(CancellationToken cancel) =>
            Broken ? Task.FromException<ToneKey>(new IOException("gone")) : _keys.Reader.ReadAsync(cancel).AsTask();

        public void Status(string text)
        {
            _shown = text;
            _drawn.Enqueue(text);
            _draws.Release();
        }

        public void ClearStatus() => _shown = "";

        private IEnumerable<string> Changes()
        {
            string before = "";
            foreach (string drawn in _drawn)
            {
                if (drawn != before)
                {
                    yield return drawn;
                }

                before = drawn;
            }
        }
    }
}
