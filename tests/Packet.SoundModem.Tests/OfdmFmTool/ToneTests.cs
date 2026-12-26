using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Audio;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Ident;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary><c>pdn-ofdm tone</c>: the arithmetic, the command line, and a whole run against a fake sound card and PTT on a fake clock.</summary>
public partial class ToneTests
{
    private const int Rate = 48000;

    [Theory]
    [InlineData(2.5, 875.4)]
    [InlineData(5.0, 1750.7)]
    public void The_tone_nulls_where_the_bursts_peak_at_the_target(double deviationKhz, double expectedHz)
    {
        double hz = DeviationTone.ToneHz(deviationKhz);

        hz.Should().BeApproximately(expectedHz, 0.05);
        (2.405 * hz * 0.95 / 0.8).Should().BeApproximately(deviationKhz * 1000, 0.001, "the tone deviates 0.8/0.95 of what the bursts do");
    }

    [Fact]
    public void The_targets_are_the_usual_maximum_on_12_5_kHz_and_the_trial_page_figure_on_25_kHz()
    {
        DeviationTone.Deviation12Khz5.Should().Be(2.5);

        // docs/17-trial-ofdm-fm.md: 1746 Hz on 25 kHz.
        DeviationTone.ToneHz(DeviationTone.Deviation25Khz).Should().BeApproximately(1746, 1746 * 0.005);
    }

    [Fact]
    public void Channel_spacing_and_deviation_are_two_ways_to_say_the_target()
    {
        Parse("--channel 12.5").Options!.DeviationKhz.Should().Be(2.5);
        Parse("--channel 25 --carrier tait:/dev/ttyUSB1").Options!.Carrier.Should().Be("tait:/dev/ttyUSB1");
        Parse("--channel 25").Options!.DeviationKhz.Should().Be(5.0);
        Parse("--deviation 2.5").Options!.DeviationKhz.Should().Be(2.5);
        Parse("--channel 25").Options!.ToneSeconds.Should().Be(60);
        Parse("--channel 25 --seconds 25 --level -6").Options!.ToneSeconds.Should().Be(25);
    }

    [Theory]
    [InlineData("", "tone needs --channel 12.5|25 or --deviation KHZ")]
    [InlineData("--channel 25 --deviation 3", "tone needs --channel 12.5|25 or --deviation KHZ, not both")]
    [InlineData("--channel 25 --record a.wav", "--record does not apply to tone")]
    [InlineData("--channel 20", "--channel is 12.5 or 25")]
    [InlineData("--deviation 0.4", "--deviation needs")]
    [InlineData("--deviation 7.6", "--deviation needs")]
    [InlineData("--deviation NaN", "--deviation needs")]
    [InlineData("--channel 25 --seconds 61", "--seconds needs a whole number from 1 to 60")]
    [InlineData("--channel 25 --seconds 0", "--seconds needs")]
    [InlineData("--channel 25 --to M0XYZ", "--to does not apply to tone")]
    [InlineData("--channel 25 --txdelay 100", "--txdelay does not apply to tone")]
    [InlineData("--channel 25 --detail", "--detail does not apply to tone")]
    [InlineData("--channel 25 hello", "unexpected argument hello")]
    public void Mistakes_are_refused_in_one_line(string rest, string expectedStart)
    {
        ParseResult result = Parse(rest);

        result.Options.Should().BeNull();
        result.Error.Should().StartWith(expectedStart).And.NotContain("\n");
    }

    [Fact]
    public void Tone_needs_a_ptt_and_its_options_are_its_own()
    {
        CommandLine.Parse(["tone", "--device", "d", "--call", "G4ABC", "--channel", "25"]).Error.Should().StartWith("--ptt is needed");
        CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC", "--seconds", "5"]).Error.Should().StartWith("--seconds does not apply to listen");
    }

    [Theory]
    [InlineData("--channel 12.5", 875.4, 0.0)]
    [InlineData("--channel 25", 1750.7, -6.0)]
    public async Task A_run_sends_the_callsign_then_the_tone_and_nothing_else(string target, double hz, double levelDb)
    {
        await using var rig = new Rig($"{target} --seconds 2 --level {levelDb}");

        int exit = await rig.Run.WaitAsync(Rig.Patience);

        exit.Should().Be(0);
        rig.Events.Should().Equal("key", "drain", "unkey", "key", "drain", "unkey", "unkey", "unkey");
        float[][] keyups = rig.Output.Keyups;
        keyups.Should().HaveCount(2);

        // --level scales the Morse with the tone; 300 ms of TXDELAY silence leads each keyup and 20 ms of tail ends it.
        double gain = Math.Pow(10, levelDb / 20);
        float[] morse = MorseGenerator.Real("G4ABC-1", 1500, 0.8 * gain, 20, Rate);
        ((double)keyups[0].Max(MathF.Abs)).Should().BeApproximately(0.8 * gain, 0.0005);
        keyups[0].Should().Equal([.. new float[Rate * 300 / 1000], .. morse, .. new float[Rate * 20 / 1000]]);

        float[] tone = keyups[1];
        tone.Should().HaveCount((Rate * 320 / 1000) + (2 * Rate));
        tone[..(Rate * 300 / 1000)].Should().OnlyContain(sample => sample == 0);
        float[] steady = tone[(Rate * 300 / 1000)..^(Rate * 20 / 1000)];
        ((double)steady.Max(MathF.Abs)).Should().BeApproximately(0.8 * gain, 0.0005);
        DominantHz(steady).Should().BeApproximately(hz, 1);

        rig.Lines.Should().Contain(line => line.EndsWith("Identified in Morse as G4ABC-1", StringComparison.Ordinal));
        string khz = levelDb == 0 ? "2.5" : "5.0";
        rig.Lines.Should().Contain(line => line.EndsWith($"Transmitting without listening first: G4ABC-1 in Morse, then {hz:0} Hz for 2 s. Ctrl-C stops.", StringComparison.Ordinal));
        rig.Lines.Should().Contain(line => line.EndsWith($"Tone {hz:0} Hz for 2 s. Watch the carrier on an SDR waterfall or through a narrow CW filter.", StringComparison.Ordinal));
        rig.Lines.Should().Contain(line => line.EndsWith($"Raise the radio or sound card level from low until the carrier first vanishes: the modem's bursts then peak at {khz} kHz.", StringComparison.Ordinal));
        rig.Lines[^1].Should().EndWith("Tone stopped; PTT released");
        Directory.GetFiles(Path.Combine(rig.State, "pdn-ofdm")).Should().ContainSingle()
            .Which.Should().Match(path => File.ReadAllText(path).StartsWith("morse "));
    }

    [Fact]
    public async Task The_end_of_the_run_does_not_release_the_ptt_before_the_tone_has_played_out()
    {
        await using var rig = new Rig("--channel 12.5 --seconds 1", holdDrain: 2);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);

        rig.Events.Should().Equal(["key", "drain", "unkey", "key"], "the card is still playing the tone");
        rig.Lines.Should().NotContain(line => line.Contains("Tone stopped", StringComparison.Ordinal));
        rig.Output.LetGo();
        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
    }

    [Fact]
    public async Task Ctrl_c_releases_the_ptt_while_the_tone_is_still_being_written()
    {
        await using var rig = new Rig("--channel 12.5", blockKeyup: 2);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);

        rig.Stopping.Interrupt(keyboard: true).Should().BeTrue();

        rig.Events.Take(5).Should().Equal(["key", "drain", "unkey", "key", "unkey by stop"], "the stop itself releases the PTT before it does anything else, with the write still stuck");
        rig.Output.LetGo();
        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        rig.Events.Count(e => e == "key").Should().Be(2);
        rig.Lines[^1].Should().EndWith("Tone stopped; PTT released");
        rig.Output.Keyups[1].Length.Should().BeLessThan(Rate, "the rest of the minute is not written");
    }

    [Fact]
    public async Task Stopped_during_the_identification_no_tone_is_sent()
    {
        await using var rig = new Rig("--channel 12.5", blockKeyup: 1);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);

        rig.Stopping.Interrupt(keyboard: true);
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(1);
        rig.Events.Count(e => e == "key").Should().Be(1);
        rig.Lines[^1].Should().EndWith("Stopped before the tone; PTT released");
    }

    [Fact]
    public async Task The_warning_is_printed_before_anything_has_been_sent()
    {
        await using var rig = new Rig("--channel 12.5 --seconds 1", blockKeyup: 1);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);

        await rig.Warned.Task.WaitAsync(Rig.Patience);
        rig.Lines.Should().NotContain(line => line.Contains("Identified", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(899, false)]
    [InlineData(901, true)]
    [InlineData(2400, true)]
    public async Task The_callsign_is_sent_again_only_after_the_identification_interval(int secondsAgo, bool sent)
    {
        await using var rig = new Rig("--channel 12.5 --seconds 1", morseSecondsAgo: secondsAgo);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Events.Count(e => e == "key").Should().Be(sent ? 2 : 1);
        rig.Lines.Should().Contain(line => line.EndsWith(
            sent ? "first: G4ABC-1 in Morse, then 875 Hz for 1 s. Ctrl-C stops." : "first: 875 Hz for 1 s. Ctrl-C stops.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_a_busy_carrier_it_waits_for_a_clear_channel()
    {
        var carrier = new FakeCarrier();
        await using var rig = new Rig("--channel 12.5 --seconds 1 --carrier tait:/dev/fake", carrier: carrier);
        await rig.Warned.Task.WaitAsync(Rig.Patience);
        await carrier.Asked.Task.WaitAsync(Rig.Patience);

        for (int slot = 0; slot < 20; slot++)
        {
            rig.Clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        rig.Events.Should().BeEmpty("the channel is busy");
        rig.Lines.Should().Contain(line => line.EndsWith("Waiting for a clear channel, then G4ABC-1 in Morse, then 875 Hz for 1 s. Ctrl-C stops.", StringComparison.Ordinal));
        carrier.Clear();
        await rig.AdvanceUntilKeyedAsync();
        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);
        rig.Events.Count(e => e == "key").Should().Be(2);
    }

    [Theory]
    [InlineData(null, "Carrier state unknown, transmitting without listening first: G4ABC-1 in Morse")]
    [InlineData(false, "Channel clear, transmitting: G4ABC-1 in Morse")]
    public async Task It_claims_to_wait_only_for_a_carrier_that_is_reported(bool? busy, string expected)
    {
        await using var rig = new Rig("--channel 12.5 --seconds 1 --carrier tait:/dev/fake", carrier: new FakeCarrier(busy));

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Lines.Should().ContainSingle(line => line.Contains(expected, StringComparison.Ordinal));
        rig.Lines.Should().NotContain(line => line.Contains("Waiting for a clear channel", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_between_the_two_keyups_is_a_stop_not_a_failure(bool cancelled)
    {
        // Ctrl-C releases the PTT before it cancels the command: without the cancel, this is that gap.
        Rig? rig = null;
        await using Rig made = rig = new Rig("--channel 12.5 --seconds 1", holdDrain: 1, afterIdentification: transmitter =>
        {
            if (cancelled)
            {
                rig!.Stopping.Interrupt(keyboard: true);
            }
            else
            {
                transmitter.Release();
            }
        });
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(1);

        rig.Events.Count(e => e == "key").Should().Be(1);
        rig.Lines[^1].Should().EndWith("Stopped before the tone; PTT released");
        rig.Lines.Should().NotContain(line => line.Contains("failed", StringComparison.Ordinal) || line.Contains("ptt: ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Listen", false, 0)]
    [InlineData("Listen", true, 1)]
    [InlineData("Send", false, 0)]
    [InlineData("Send", true, 1)]
    public async Task A_command_whose_ptt_is_not_released_at_the_end_does_not_exit_0(string command, bool stuck, int expected)
    {
        Verb verb = Enum.Parse<Verb>(command);
        var options = new ToolOptions { Verb = verb, Device = "fake", Ptt = "serial:/dev/fake", Call = "G4ABC-1", To = "M0XYZ-1", Text = "hello" };
        await using var rig = new Rig(options, failUnkey: stuck ? 1 : 0, forGood: true);
        if (verb == Verb.Listen)
        {
            await rig.Listening.Task.WaitAsync(Rig.Patience);
            rig.Stopping.Interrupt(keyboard: true);
        }

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(expected);

        rig.Lines.Any(line => line.Contains("PTT release failed: check the radio", StringComparison.Ordinal)).Should().Be(stuck);
    }

    [Fact]
    public async Task A_ptt_that_will_not_key_sends_nothing_further()
    {
        await using var rig = new Rig("--channel 12.5 --seconds 1", failKey: 1);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(1);

        rig.Events.Count(e => e == "key").Should().Be(1);
        rig.Output.Keyups.Sum(k => k.Length).Should().Be(0);
        rig.Lines.Should().ContainSingle(line => line.EndsWith("ptt: stuck", StringComparison.Ordinal));
        rig.Lines.Should().NotContain(line => line.Contains("PTT released", StringComparison.Ordinal) || line.Contains("Identified", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, false, 1)]
    [InlineData(1, true, 1)]
    [InlineData(2, false, 2)]
    [InlineData(2, true, 2)]
    public async Task A_ptt_that_will_not_unkey_is_said_once_and_nothing_further_is_sent(int failUnkey, bool forGood, int keys)
    {
        await using var rig = new Rig("--channel 12.5 --seconds 1", failUnkey: failUnkey, forGood: forGood);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(1);

        rig.Events.Count(e => e == "key").Should().Be(keys);
        rig.Lines.Should().ContainSingle(line => line.Contains("PTT release failed", StringComparison.Ordinal))
            .Which.Should().EndWith("PTT release failed: check the radio");
        rig.Lines.Should().NotContain(line => line.Contains("PTT released", StringComparison.Ordinal) || line.Contains("ptt: ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, false, 1)]
    [InlineData(2, false, 2)]
    [InlineData(1, true, 1)]
    public async Task An_audio_output_that_throws_is_said_in_one_line_with_the_ptt_released(int keyup, bool onDrain, int keys)
    {
        await using var rig = new Rig("--channel 12.5 --seconds 1", failWrite: onDrain ? 0 : keyup, failDrain: onDrain ? keyup : 0);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(1);

        rig.Events.Count(e => e == "key").Should().Be(keys);
        rig.Events[^1].Should().Be("unkey");
        rig.Lines.Should().ContainSingle(line => line.Contains("fail", StringComparison.Ordinal))
            .Which.Should().EndWith("Transmit failed: gone; PTT released");
    }

    [Theory]
    [InlineData(true, "Hung up; PTT released, stopping")]
    [InlineData(false, "Hung up; PTT release failed: check the radio, stopping")]
    public void Stopping_says_released_only_when_it_was(bool confirmed, string expected)
    {
        var said = new List<string>();
        using var stopping = new Stopping(new FakeTimeProvider(), said.Add, _ => { });
        stopping.Arm(() => { }, said.Add, confirmed: () => confirmed);

        stopping.HangUp();

        said.Should().Equal(expected);
    }

    private sealed class FakeCarrier(bool? state = true) : IChannelBusySource
    {
        private volatile bool _cleared;

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool? Busy
        {
            get
            {
                Asked.TrySetResult();
                return _cleared ? false : state;
            }
        }

        public void Clear() => _cleared = true;
    }

    private static ParseResult Parse(string rest) =>
        CommandLine.Parse(["tone", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC-1", .. rest.Split(' ', StringSplitOptions.RemoveEmptyEntries)]);

    /// <summary>The frequency of one steady tone, from the spacing of its first and last rising zero crossings.</summary>
    private static double DominantHz(float[] samples)
    {
        var rising = new List<double>();
        for (int i = 1; i < samples.Length; i++)
        {
            if (samples[i - 1] < 0 && samples[i] >= 0)
            {
                rising.Add(i - 1 + (samples[i - 1] / (double)(samples[i - 1] - samples[i])));
            }
        }

        return (rising.Count - 1) * Rate / (rising[^1] - rising[0]);
    }

    /// <summary>One run of the command through <see cref="Runner"/>.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

        private readonly Lock _gate = new();
        private readonly List<string> _events = [];
        private readonly List<string> _lines = [];
        private volatile bool _ended;

        public Rig(
            string arguments, int blockKeyup = 0, int holdDrain = 0, int failWrite = 0, int failDrain = 0, int failKey = 0, int failUnkey = 0, bool forGood = false,
            int? morseSecondsAgo = null, IChannelBusySource? carrier = null, Action<Transmitter>? afterIdentification = null, IToneTerminal? terminal = null, IAlsaMixer? mixer = null, string? state = null)
            : this(Parse(arguments).Options!, blockKeyup, holdDrain, failWrite, failDrain, failKey, failUnkey, forGood, morseSecondsAgo, carrier, afterIdentification, terminal, mixer, state)
        {
        }

        public Rig(
            ToolOptions options, int blockKeyup = 0, int holdDrain = 0, int failWrite = 0, int failDrain = 0, int failKey = 0, int failUnkey = 0, bool forGood = false,
            int? morseSecondsAgo = null, IChannelBusySource? carrier = null, Action<Transmitter>? afterIdentification = null, IToneTerminal? terminal = null, IAlsaMixer? mixer = null, string? state = null)
        {
            _ownState = state is null;
            State = state ?? Path.Combine(Path.GetTempPath(), $"pdn-ofdm-tone-{Guid.NewGuid():N}");
            if (state is null)
            {
                // The machine's directory, as a package would have made it.
                Directory.CreateDirectory(Path.Combine(State, "machine"));
            }
            Output = new FakeOutput(this, blockKeyup, holdDrain, failWrite, failDrain);
            Stopping = new Stopping(Clock, Say, _ => { });
            // A command with a station needs audio, and the fake clock keeps pace with it, as its transmissions wait their slot on that clock. Not while keyed: a key-up is timed on it too.
            // tone reads no audio.
            var device = new FakeDevice(context =>
            {
                Context = context;
                RawAtOpen = (mixer as FakeMixer)?.Find("Speaker")?.Playback?.Raw;
            }, new FakePtt(this, failKey, failUnkey, forGood), Output, new SilentInput(() => _ended || Run is { IsCompleted: true }, () =>
            {
                if (Events is not [.., "key"] and not [.., "key", "drain"])
                {
                    Clock.Advance(TimeSpan.FromMilliseconds(20));
                }
            }));
            if (morseSecondsAgo is int ago)
            {
                var note = new IdentificationNote(Path.Combine(State, "pdn-ofdm", IdentificationNote.FileName("G4ABC-1", "d")), Clock, _ => { });
                note.WriteMorse(Clock.GetUtcNow() - TimeSpan.FromSeconds(ago));
            }

            Run = Runner.RunAsync(
                options, Clock, Stopping, Say, (_, _) => device, name => name == "XDG_STATE_HOME" ? State : null,
                carrier is null ? null : () => carrier, afterIdentification, mixer, terminal, () => [], Path.Combine(State, "machine"), TimeSpan.Zero);
        }

        public FakeTimeProvider Clock { get; } = new();

        /// <summary>Completes when listen says it is listening.</summary>
        public TaskCompletionSource Listening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the line saying it is about to transmit has been printed.</summary>
        public TaskCompletionSource Warned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Moves the fake clock on a slot at a time until the transmitter keys, and no further: a key-up is timed on the same clock.</summary>
        public async Task AdvanceUntilKeyedAsync()
        {
            using var patience = new CancellationTokenSource(Patience);
            while (!Run.IsCompleted && Events.Length == 0)
            {
                patience.Token.ThrowIfCancellationRequested();
                Clock.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Yield();
            }
        }

        private readonly bool _ownState;

        public string State { get; }

        /// <summary>Where the card's Speaker was as the device was opened, before any audio.</summary>
        public long? RawAtOpen { get; private set; }

        /// <summary>What the device was opened with.</summary>
        public DeviceOpenContext? Context { get; private set; }

        public FakeOutput Output { get; }

        public Stopping Stopping { get; }

        public Task<int> Run { get; }

        public string[] Events
        {
            get
            {
                lock (_gate)
                {
                    return [.. _events];
                }
            }
        }

        public string[] Lines
        {
            get
            {
                lock (_gate)
                {
                    return [.. _lines];
                }
            }
        }

        public void Note(string what)
        {
            lock (_gate)
            {
                _events.Add(what);
            }
        }

        private void Say(string line)
        {
            lock (_gate)
            {
                _lines.Add(line);
            }

            if (line.Contains("Ctrl-C stops.", StringComparison.Ordinal))
            {
                Warned.TrySetResult();
            }

            if (line.Contains("Listening as", StringComparison.Ordinal))
            {
                Listening.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _ended = true;
            Output.LetGo();
            await Run.WaitAsync(Patience);
            Stopping.Dispose();
            if (_ownState && Directory.Exists(State))
            {
                Directory.Delete(State, recursive: true);
            }
        }
    }

    private sealed class FakePtt(Rig rig, int failKey, int failUnkey, bool forGood) : IPttControl
    {
        private int _keys;
        private int _unkeys;

        public void Key()
        {
            rig.Output.Begin();
            rig.Note("key");
            if (Interlocked.Increment(ref _keys) == failKey)
            {
                throw new IOException("stuck");
            }
        }

        // Stopping releases on a thread of its own, which tells that release from the run's own.
        public void Unkey()
        {
            rig.Note(Thread.CurrentThread.Name == "ptt-release" ? "unkey by stop" : "unkey");
            int unkeys = Interlocked.Increment(ref _unkeys);
            if (failUnkey > 0 && (unkeys == failUnkey || (forGood && unkeys > failUnkey)))
            {
                throw new IOException("stuck");
            }
        }
    }

    /// <summary>Keeps what each keyup wrote; can hold the first write, or the drain, of one keyup until let go.</summary>
    private sealed class FakeOutput(Rig rig, int blockKeyup, int holdDrain, int failWrite, int failDrain) : IAudioOutput
    {
        private readonly ManualResetEventSlim _letGo = new();
        private readonly Lock _gate = new();
        private readonly List<List<float>> _keyups = [];

        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SampleRate => Rate;

        public float[][] Keyups
        {
            get
            {
                lock (_gate)
                {
                    return [.. _keyups.Select(k => k.ToArray())];
                }
            }
        }

        public void Begin()
        {
            lock (_gate)
            {
                _keyups.Add([]);
            }
        }

        public void Write(ReadOnlySpan<float> samples)
        {
            int keyup;
            lock (_gate)
            {
                _keyups[^1].AddRange(samples);
                keyup = _keyups.Count;
            }

            if (keyup == failWrite)
            {
                throw new IOException("gone");
            }

            if (keyup == blockKeyup && !_letGo.IsSet)
            {
                Blocked.TrySetResult();
                _letGo.Wait();
            }
        }

        public void Drain()
        {
            int keyup;
            lock (_gate)
            {
                keyup = _keyups.Count;
            }

            if (keyup == holdDrain && !_letGo.IsSet)
            {
                Blocked.TrySetResult();
                _letGo.Wait();
            }

            if (keyup == failDrain)
            {
                throw new IOException("gone");
            }

            rig.Note("drain");
        }

        public void LetGo() => _letGo.Set();
    }

    /// <summary>Silence until the run is over.</summary>
    private sealed class SilentInput(Func<bool> over, Action tick) : IAudioInput
    {
        public int SampleRate => Rate;

        public int Read(Span<float> buffer)
        {
            if (over())
            {
                return 0;
            }

            tick();
            Thread.Yield();
            int count = Math.Min(buffer.Length, 960);
            buffer[..count].Clear();
            return count;
        }
    }

    private sealed class FakeDevice(Action<DeviceOpenContext> opened, IPttControl ptt, IAudioOutput output, IAudioInput input) : StationDevice(DeviceKinds.Pipe, "fake")
    {
        public override Task<DeviceOpening> OpenAsync(DeviceOpenContext context)
        {
            opened(context);
            return Task.FromResult(new DeviceOpening { Ptt = ptt, Playback = output, Input = input });
        }
    }
}
