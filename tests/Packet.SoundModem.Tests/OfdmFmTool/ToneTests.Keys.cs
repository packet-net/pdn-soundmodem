using System.Collections.Concurrent;
using System.Threading.Channels;
using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Audio;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary><c>pdn-ofdm tone</c> at a terminal: the arrows, the level they change and the status line.</summary>
public partial class ToneTests
{
    [Fact]
    public async Task The_arrows_move_the_card_and_leave_the_audio_and_the_time_alone()
    {
        var keys = new FakeTerminal();
        FakeMixer card = FakeMixer.Cm108();
        await using var rig = new Rig("--channel 12.5 --seconds 2", blockKeyup: 2, terminal: keys, mixer: card);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Speaker -20.00 dB, 2 s left");

        keys.Press(ToneKey.Up);
        await keys.ShownAsync("Speaker -19.00 dB, 2 s left");
        keys.Press(ToneKey.Down);
        await keys.ShownAsync("Speaker -20.00 dB, 2 s left", times: 2);
        keys.Press(ToneKey.Left);
        await keys.ShownAsync("Speaker -20.00 dB, level -0.1 dB, 2 s left");
        keys.Press(ToneKey.Down);
        await keys.ShownAsync("Speaker -21.00 dB, level -0.1 dB, 2 s left");
        keys.Press(ToneKey.Right);
        await keys.ShownAsync("Speaker -21.00 dB, 2 s left");
        keys.Press(ToneKey.Left);
        await keys.ShownAsync("Speaker -21.00 dB, level -0.1 dB, 2 s left", times: 2);
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        card.Find("Speaker")!.Playback!.Raw.Should().Be(16, "Left and Right leave the card alone");
        float[] tone = rig.Output.Keyups[1];
        tone.Should().HaveCount((Rate * 320 / 1000) + (2 * Rate), "a key does not lengthen the tone");
        ((double)tone[^Rate..].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -0.1 / 20), 0.0005, "only the 0.1 dB trim touches the audio");
        rig.Events[^1].Should().Be("unkey");
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Up/Down 1 dB on Speaker, Left/Right 0.1 dB.", StringComparison.Ordinal));
        rig.Lines[^3].Should().EndWith("Tone stopped; PTT released");
        rig.Lines[^2].Should().EndWith("Speaker -21.00 dB; sudo alsactl store keeps it over a reboot");
        rig.Lines[^1].Should().EndWith("--level -0.1 dB; give this to later commands");
        keys.Shown.Should().BeEmpty("the status line is removed");
    }

    [Fact]
    public async Task Without_a_usable_mixer_the_arrows_scale_the_tone_as_it_is_written()
    {
        var keys = new FakeTerminal();
        await using var rig = new Rig("--channel 12.5 --seconds 2", blockKeyup: 2, terminal: keys);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("--level 0.0 dB, 2 s left");

        keys.Press(ToneKey.Down);
        await keys.ShownAsync("--level -1.0 dB, 2 s left");
        keys.Press(ToneKey.Right);
        await keys.ShownAsync("--level -0.9 dB, 2 s left");
        keys.Press(ToneKey.Left);
        await keys.ShownAsync("--level -1.0 dB, 2 s left", times: 2);
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        float[] tone = rig.Output.Keyups[1];
        tone.Should().HaveCount((Rate * 320 / 1000) + (2 * Rate));
        ((double)tone[^Rate..].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -1.0 / 20), 0.0005);
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Up/Down 1 dB, Left/Right 0.1 dB, on --level; no mixer control in dB.", StringComparison.Ordinal));
        rig.Lines[^1].Should().EndWith("--level -1.0 dB; give this to later commands");
    }

    [Fact]
    public async Task Ctrl_c_while_adjusting_releases_the_ptt_and_still_says_the_level()
    {
        var keys = new FakeTerminal();
        await using var rig = new Rig("--channel 12.5", blockKeyup: 2, terminal: keys, mixer: FakeMixer.Cm108());
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Speaker -20.00 dB, 60 s left");

        rig.Stopping.Interrupt(keyboard: true);
        // The run releases again on its own thread, so this need not be the last.
        rig.Events.Should().Contain("unkey by stop");
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        rig.Lines[^2].Should().EndWith("Tone stopped; PTT released");
        rig.Lines[^1].Should().EndWith("Speaker -20.00 dB, unchanged");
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

    [Fact]
    public void The_card_stops_at_the_top_and_short_of_mute()
    {
        FakeMixer card = FakeMixer.Cm108();
        MixerToneLevel level = MixerToneLevel.TryOpen(card)!;

        for (int i = 0; i < 50; i++)
        {
            level.Step(1);
        }

        level.Current().Should().Be("Speaker 0.00 dB");
        for (int i = 0; i < 50; i++)
        {
            level.Step(-1);
        }

        level.Current().Should().Be("Speaker -36.00 dB");
        card.Find("Speaker")!.Playback!.Raw.Should().Be(1, "the step below is the card's mute");
    }

    [Fact]
    public void The_playback_control_is_the_daemons_first_with_a_db_scale()
    {
        var level = new FakeLevel { Max = 10, Raw = 5, MinDb = -10, MaxDb = 0 };
        var raw = new FakeLevel { Max = 10, Raw = 5 };

        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Master", Playback = level }, new FakeControl { Name = "PCM", Playback = level }))!
            .Control.Should().Be("PCM");
        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Speaker" }, new FakeControl { Name = "PCM", Playback = level }))!
            .Control.Should().Be("PCM");
        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Speaker", Playback = raw })).Should().BeNull();
        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Speaker", Playback = raw }, new FakeControl { Name = "PCM", Playback = level }))!
            .Control.Should().Be("PCM");
        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Mic", Capture = level })).Should().BeNull();
        MixerToneLevel.TryOpen(new ThrowingMixer()).Should().BeNull();
        MixerToneLevel.TryOpen(null).Should().BeNull();
    }

    [Fact]
    public void The_tools_own_level_keeps_to_the_range_of_level()
    {
        var level = new DigitalToneLevel(new NullOutput(), 0);

        level.Final().Should().Be("--level 0.0 dB, unchanged");
        level.Step(1, fine: false);
        level.Current().Should().Be("--level 0.4 dB");
        level.Output.Gain.Should().BeApproximately((float)Math.Pow(10, 0.4 / 20), 1e-6f);
        for (int i = 0; i < 100; i++)
        {
            level.Step(-1, fine: false);
        }

        level.Current().Should().Be("--level -30.0 dB");
    }

    [Fact]
    public async Task Keys_typed_before_the_tone_are_dropped_and_the_seconds_count_down()
    {
        var keys = new FakeTerminal();
        var clock = new FakeTimeProvider();
        var level = new DigitalToneLevel(new NullOutput(), 0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        keys.Press(ToneKey.Down);

        Task run = new ToneAdjuster(keys, new ToneLevel(null, level), clock).RunAsync(started.Task, sent.Task, 3, _ => { }, CancellationToken.None);
        keys.Shown.Should().BeEmpty("nothing is shown before the tone");
        started.SetResult();
        await keys.ShownAsync("--level 0.0 dB, 3 s left");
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
        level.Final().Should().Be("--level 0.0 dB, unchanged");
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

    [Theory]
    [InlineData(1.0, 1, 1)]
    [InlineData(1.0, -1, -1)]
    [InlineData(0.5, 1, 2)]
    [InlineData(0.4, 1, 2)]
    [InlineData(0.3, -1, -3)]
    [InlineData(3.0, 1, 1)]
    [InlineData(0.00390625, 1, 256)]
    public void A_coarse_step_is_the_card_steps_closest_to_1_dB(double dbPerStep, int sign, int steps) =>
        MixerStep.Nearest(5000, 0, 10000, sign, raw => raw * dbPerStep).Should().Be(steps);

    [Fact]
    public void A_coarse_step_is_at_least_one_and_does_not_count_past_the_mute_or_the_end()
    {
        static double? Level(long raw) => raw == 0 ? null : raw * 0.25;

        MixerStep.Nearest(10, 0, 20, 1, Level).Should().Be(4);
        MixerStep.Nearest(3, 0, 20, -1, Level).Should().Be(-2, "the step below 1 is mute");
        MixerStep.Nearest(1, 0, 20, -1, Level).Should().Be(-1);
        MixerStep.Nearest(0, 0, 20, 1, Level).Should().Be(1, "from mute, one step");
        MixerStep.Nearest(20, 0, 20, 1, Level).Should().Be(1);

        long[] channels = [10, 3];
        MixerStep.Move(channels, 0, 20, -4, raw => raw == 0).Should().BeTrue();
        channels.Should().Equal([6L, 1L], "the quieter channel goes to the lowest level, not to mute");
    }

    [Fact]
    public void Up_moves_the_card_about_1_dB_and_right_moves_the_tools_own_level()
    {
        var card = new FakeMixer("hw:1", new FakeControl { Name = "PCM", Playback = new FakeLevel { Max = 100, Raw = 50, MinDb = -40, MaxDb = 0 } });
        var own = new DigitalToneLevel(new NullOutput(), -3);
        var level = new ToneLevel(MixerToneLevel.TryOpen(card)!, own);

        level.Step(1, fine: false);
        level.Current().Should().Be("PCM -19.20 dB", "two steps of 0.4 dB");
        level.Step(1, fine: true);
        level.Current().Should().Be("PCM -19.20 dB, level -2.9 dB");
        card.Find("PCM")!.Playback!.Raw.Should().Be(52);
        level.Step(-1, fine: true);
        level.Step(-1, fine: false);
        level.Current().Should().Be("PCM -20.00 dB");
        var said = new List<string>();
        level.SayFinal(said.Add);
        said.Should().Equal("PCM -20.00 dB, unchanged");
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
    public void A_control_switched_off_reads_muted_and_still_reports_a_change()
    {
        var card = new FakeMixer("hw:1", new FakeControl { Name = "Speaker", PlaybackOn = false, Playback = new FakeLevel { Max = 10, Raw = 5, MinDb = -10, MaxDb = 0 } });
        MixerToneLevel level = MixerToneLevel.TryOpen(card)!;

        level.Current().Should().Be("Speaker muted");
        level.Final().Should().Be("Speaker muted, unchanged");
        level.Step(1);
        level.Final().Should().Be("Speaker muted; sudo alsactl store keeps it over a reboot");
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
        await keys.ShownAsync("Speaker -20.00 dB, 2 s left");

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
        rig.Lines[^1].Should().EndWith("Level unreadable: gone");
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

        public MixerDbRange? ReadDbRange(string control, MixerDirection direction) => card.ReadDbRange(control, direction);

        public bool TrySetVolume(string control, MixerDirection direction, int percent) => card.TrySetVolume(control, direction, percent);

        public bool TryStepVolume(string control, MixerDirection direction, int steps)
        {
            Check();
            return card.TryStepVolume(control, direction, steps);
        }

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

    private sealed class NullOutput : IAudioOutput
    {
        public int SampleRate => Rate;

        public void Write(ReadOnlySpan<float> samples)
        {
        }

        public void Drain()
        {
        }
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
