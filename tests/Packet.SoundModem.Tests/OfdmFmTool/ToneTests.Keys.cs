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
    public async Task The_arrows_move_the_card_one_step_and_leave_the_audio_and_the_time_alone()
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
        keys.Press(ToneKey.Down);
        await keys.ShownAsync("Speaker -21.00 dB, 2 s left");
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        card.Find("Speaker")!.Playback!.Raw.Should().Be(16);
        float[] tone = rig.Output.Keyups[1];
        tone.Should().HaveCount((Rate * 320 / 1000) + (2 * Rate), "a key does not lengthen the tone");
        ((double)tone.Max(MathF.Abs)).Should().BeApproximately(0.8, 0.0005, "the card moves, not the audio");
        rig.Events[^1].Should().Be("unkey");
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Up/Down arrows change Speaker.", StringComparison.Ordinal));
        rig.Lines[^2].Should().EndWith("Tone stopped; PTT released");
        rig.Lines[^1].Should().EndWith("Speaker -21.00 dB, kept until reboot; sudo alsactl store keeps it");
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
        await keys.ShownAsync("--level -0.5 dB, 2 s left");
        keys.Press(ToneKey.Down);
        await keys.ShownAsync("--level -1.0 dB, 2 s left");
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        float[] tone = rig.Output.Keyups[1];
        tone.Should().HaveCount((Rate * 320 / 1000) + (2 * Rate));
        ((double)tone[^Rate..].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -1.0 / 20), 0.0005);
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Up/Down arrows change --level; no sound card mixer control in dB.", StringComparison.Ordinal));
        rig.Lines[^1].Should().EndWith("--level -1.0 dB; give this to later commands");
    }

    [Fact]
    public async Task Ctrl_c_while_adjusting_releases_the_ptt_and_still_says_the_level()
    {
        var keys = new FakeTerminal();
        await using var rig = new Rig("--channel 12.5", blockKeyup: 2, terminal: keys, mixer: FakeMixer.Cm108());
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Speaker -20.00 dB, 20 s left");

        rig.Stopping.Interrupt(keyboard: true);
        rig.Events.Should().EndWith("unkey by stop");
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
    public void The_playback_control_is_the_daemons_first_choice_and_needs_a_db_scale()
    {
        var level = new FakeLevel { Max = 10, Raw = 5, MinDb = -10, MaxDb = 0 };
        var raw = new FakeLevel { Max = 10, Raw = 5 };

        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Master", Playback = level }, new FakeControl { Name = "PCM", Playback = level }))!
            .Hint.Should().Be("Up/Down arrows change PCM.");
        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Speaker" }, new FakeControl { Name = "PCM", Playback = level }))!
            .Hint.Should().Be("Up/Down arrows change PCM.");
        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Speaker", Playback = raw })).Should().BeNull();
        MixerToneLevel.TryOpen(new FakeMixer("hw:1", new FakeControl { Name = "Mic", Capture = level })).Should().BeNull();
        MixerToneLevel.TryOpen(new ThrowingMixer()).Should().BeNull();
        MixerToneLevel.TryOpen(null).Should().BeNull();
    }

    [Fact]
    public void The_tools_own_level_keeps_to_the_range_of_level()
    {
        var level = new DigitalToneLevel(new NullOutput(), 0);

        level.Final().Should().Be("--level 0.0 dB, unchanged");
        level.Step(1);
        level.Current().Should().Be("--level 0.4 dB");
        level.Output.Gain.Should().BeApproximately((float)Math.Pow(10, 0.4 / 20), 1e-6f);
        for (int i = 0; i < 100; i++)
        {
            level.Step(-1);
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

        Task run = new ToneAdjuster(keys, level, clock).RunAsync(started.Task, sent.Task, 3, _ => { }, CancellationToken.None);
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
        var typed = new Queue<ConsoleKey?>([ConsoleKey.A, ConsoleKey.UpArrow, ConsoleKey.DownArrow]);
        var terminal = new ConsoleToneTerminal(written.Add, () => typed.Count > 0 ? typed.Dequeue() : null, new FakeTimeProvider());

        (await terminal.ReadAsync(CancellationToken.None)).Should().Be(ToneKey.Up);
        (await terminal.ReadAsync(CancellationToken.None)).Should().Be(ToneKey.Down);
        terminal.Line("one");
        terminal.Status("long status");
        terminal.Status("long status");
        terminal.Status("short");
        terminal.Line("two");
        terminal.ClearStatus();
        terminal.Line("three");

        written.Should().Equal("one\n", "\rlong status", "\rshort      ", "\r     \rtwo\nshort", "\r     \r", "three\n");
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
