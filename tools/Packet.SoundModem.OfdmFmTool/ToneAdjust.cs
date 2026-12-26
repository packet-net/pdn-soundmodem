using System.Globalization;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Audio;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>A key <c>pdn-ofdm tone</c> acts on.</summary>
internal enum ToneKey
{
    /// <summary>1 dB louder.</summary>
    Up,

    /// <summary>1 dB quieter.</summary>
    Down,

    /// <summary>0.1 dB quieter.</summary>
    Left,

    /// <summary>0.1 dB louder.</summary>
    Right,
}

/// <summary>The keys and the status line of an interactive <c>pdn-ofdm tone</c>.</summary>
internal interface IToneTerminal
{
    /// <summary>Forgets keys already typed.</summary>
    void Discard();

    /// <summary>The next arrow. Ends only with a key, a cancellation or a terminal that has gone.</summary>
    Task<ToneKey> ReadAsync(CancellationToken cancel);

    /// <summary>Draws the status line, in place of the one before.</summary>
    void Status(string text);

    /// <summary>Removes the status line.</summary>
    void ClearStatus();
}

/// <summary>
/// How one total level is held: the card's playback control at the quietest step at or above it, and the tool's own level (<c>--level</c>) making up the rest, so that the tool only turns down,
/// except above the card's top step. <see cref="IAlsaMixer.StepsTo"/> finds the step.
/// </summary>
internal static class LevelSplit
{
    /// <summary>The total nearest <paramref name="total"/> that the card's range and the range of <c>--level</c> can make between them.</summary>
    public static double Reachable(double total, double bottomDb, double topDb) =>
        Math.Clamp(total, bottomDb + ToolOptions.MinLevelDb, topDb + ToolOptions.MaxLevelDb);

    /// <summary>The tool's part of <paramref name="total"/> with the card at <paramref name="cardDb"/>.</summary>
    public static double Own(double total, double cardDb) => Kept(total - cardDb);

    /// <summary>Held to the range of <c>--level</c>, and rounded so that steps there and back land on the same figure.</summary>
    public static double Kept(double own) => Math.Clamp(Math.Round(own, 4), ToolOptions.MinLevelDb, ToolOptions.MaxLevelDb) + 0.0;
}

/// <summary>
/// What the arrows change: one figure, the card's playback level in dB plus the tool's own level. Up and Down move it 1 dB, Left and Right 0.1 dB. With no card control in dB it is the tool's level alone.
/// </summary>
/// <remarks>Nothing moves until a key is pressed, however the card and <c>--level</c> were when the run started.</remarks>
internal sealed class ToneLevel
{
    private const double CoarseDb = 1;
    private const double FineDb = 0.1;

    private readonly PlaybackControl? _card;
    private readonly double _initial;
    private double _own;

    public ToneLevel(PlaybackControl? card, IAudioOutput output, double levelDb)
    {
        _card = card;
        _initial = _own = levelDb;
        Output = new ScaledOutput(output);
    }

    /// <summary>The output to transmit through: what it is given, scaled by the change from <c>--level</c>.</summary>
    public ScaledOutput Output { get; }

    /// <summary>Said once, when the tone starts.</summary>
    public string Hint => "Up/Down 1 dB, Left/Right 0.1 dB.";

    /// <summary>The level now, for the status line.</summary>
    public string Current()
    {
        if (_card is null)
        {
            return Total(_own, muted: false);
        }

        return _card.Read() is (double card, bool muted) ? Total(card + _own, muted) : "Level unreadable";
    }

    /// <summary>One step louder (1) or quieter (-1). Stops at the ends of what can be reached.</summary>
    public void Step(int direction, bool fine)
    {
        double by = direction * (fine ? FineDb : CoarseDb);
        if (_card is null)
        {
            SetOwn(LevelSplit.Kept(_own + by));
        }
        else if (_card.Read() is (double card, _))
        {
            double total = LevelSplit.Reachable(card + _own + by, _card.BottomDb, _card.TopDb);
            _card.MoveTo(total);

            // Made up from where the card says it is, so that the figure shown is true of a card that did not take the step.
            if (_card.Read() is (double now, _))
            {
                SetOwn(LevelSplit.Own(total, now));
            }
        }
    }

    /// <summary>Said when the run ends: the total, and how it is held. One line.</summary>
    public void SayFinal(Action<string> say)
    {
        string later = _own == 0 ? "" : $"--level {Number(_own)} on later commands";
        if (_card is null)
        {
            say(later.Length == 0 ? Current() : $"{Current()}: {later}");
            return;
        }

        try
        {
            if (_card.Read() is (double card, bool muted))
            {
                string held = $"{_card.Control} {MixerSetup.Db(card)} dB" + (later.Length == 0 ? "" : $", {later}");
                say($"{Total(card + _own, muted)}: {held}; sudo alsactl store keeps the card setting over a reboot");
                return;
            }

            say("Level unreadable" + (later.Length == 0 ? "" : $"; {later}"));
        }
        catch (Exception e)
        {
            say($"Level unreadable: {e.Message}" + (later.Length == 0 ? "" : $"; {later}"));
        }
    }

    private void SetOwn(double own)
    {
        _own = own;
        Output.Gain = (float)Math.Pow(10, (_own - _initial) / 20);
    }

    private static string Total(double decibels, bool muted) =>
        $"Level {(Math.Round(decibels, 1) + 0.0).ToString("0.0", CultureInfo.InvariantCulture)} dB" + (muted ? " muted" : "");

    private static string Number(double value) => value.ToString("0.0#", CultureInfo.InvariantCulture);
}

/// <summary>The sound card's playback control, where it has a dB scale.</summary>
internal sealed class PlaybackControl
{
    /// <summary>What a card's mute step reads as is far below this.</summary>
    private const double MutedBelowDb = -10000;

    private readonly IAlsaMixer _mixer;

    private PlaybackControl(IAlsaMixer mixer, string control, MixerDbRange range)
    {
        _mixer = mixer;
        Control = control;
        BottomDb = range.MinDb;
        TopDb = range.MaxDb;
    }

    public string Control { get; }

    /// <summary>The quietest level that is not mute.</summary>
    public double BottomDb { get; }

    public double TopDb { get; }

    /// <summary>The first of the daemon's playback controls that has a playback volume with a dB scale, or null when none has.</summary>
    public static PlaybackControl? TryOpen(IAlsaMixer? mixer)
    {
        if (mixer is null)
        {
            return null;
        }

        try
        {
            foreach (string name in MixerSettings.DefaultPlaybackControls)
            {
                if (MixerSetup.Find(mixer, [name]) is string control && mixer.HasVolume(control, MixerDirection.Playback)
                    && mixer.ReadDbRange(control, MixerDirection.Playback) is { } range)
                {
                    return new PlaybackControl(mixer, control, range);
                }
            }
        }
        catch (Exception)
        {
            // A card that has gone, or a libasound with part of the mixer missing: the tool's own level does instead.
        }

        return null;
    }

    /// <summary>Where the card is, or null when it will not say. Muted is its switch off or its mute step, which counts as the bottom of its range.</summary>
    public (double Decibels, bool Muted)? Read()
    {
        _mixer.Refresh();
        if (!_mixer.TryReadVolume(Control, MixerDirection.Playback, out _, out double? read) || read is not double decibels)
        {
            return null;
        }

        bool off = _mixer.TryReadSwitch(Control, MixerDirection.Playback, out bool on) && !on;
        return decibels < MutedBelowDb ? (BottomDb, true) : (decibels, off);
    }

    /// <summary>Puts the card on the quietest step of at least <paramref name="decibels"/>. A card already there is not written to.</summary>
    public void MoveTo(double decibels)
    {
        _mixer.Refresh();
        int steps = _mixer.StepsTo(Control, MixerDirection.Playback, decibels);
        if (steps != 0)
        {
            _mixer.TryStepVolume(Control, MixerDirection.Playback, steps);
        }
    }
}

/// <summary>An output with a gain that may change while a transmission is being written.</summary>
internal sealed class ScaledOutput(IAudioOutput inner) : IAudioOutput
{
    private volatile float _gain = 1;
    private float[] _scaled = [];

    public float Gain
    {
        get => _gain;
        set => _gain = value;
    }

    public int SampleRate => inner.SampleRate;

    public void Write(ReadOnlySpan<float> samples)
    {
        float gain = _gain;
        if (gain == 1)
        {
            inner.Write(samples);
            return;
        }

        if (_scaled.Length < samples.Length)
        {
            _scaled = new float[samples.Length];
        }

        for (int i = 0; i < samples.Length; i++)
        {
            _scaled[i] = samples[i] * gain;
        }

        inner.Write(_scaled.AsSpan(0, samples.Length));
    }

    public void Drain() => inner.Drain();
}

/// <summary>Acts on the arrows and keeps the status line while the tone is on the air.</summary>
internal sealed class ToneAdjuster(IToneTerminal terminal, ToneLevel level, TimeProvider time)
{
    private static readonly TimeSpan Redraw = TimeSpan.FromMilliseconds(250);

    public ToneLevel Level => level;

    /// <summary>Forgets keys already typed. Never throws.</summary>
    public void Discard()
    {
        try
        {
            terminal.Discard();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Runs until <paramref name="sent"/> completes or <paramref name="stop"/>. Never throws and never holds the transmission: a terminal or a mixer that fails ends the adjusting, not the tone.
    /// </summary>
    /// <param name="started">Completes when the tone starts; keys before that do nothing.</param>
    /// <param name="sent">The tone's transmission.</param>
    /// <param name="seconds">How long the tone lasts.</param>
    public async Task RunAsync(Task started, Task sent, int seconds, Action<string> say, CancellationToken stop)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task<ToneKey>? key = null;
        try
        {
            await Task.WhenAny(started, sent);
            if (!started.IsCompleted)
            {
                return;
            }

            long from = time.GetTimestamp();
            terminal.Discard();
            while (!sent.IsCompleted && !stop.IsCancellationRequested)
            {
                int left = Math.Clamp((int)Math.Ceiling(seconds - time.GetElapsedTime(from).TotalSeconds), 0, seconds);
                terminal.Status($"{level.Current()}, {left} s left");
                key ??= terminal.ReadAsync(reading.Token);
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(reading.Token);
                await Task.WhenAny(sent, key, Task.Delay(Redraw, time, tick.Token));
                await tick.CancelAsync();
                if (key.IsCompleted && !sent.IsCompleted && !stop.IsCancellationRequested)
                {
                    ToneKey pressed = await key;
                    level.Step(pressed is ToneKey.Up or ToneKey.Right ? 1 : -1, pressed is ToneKey.Left or ToneKey.Right);
                    key = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            say($"Arrow keys off: {e.Message}");
        }
        finally
        {
            await reading.CancelAsync();
            if (key is not null)
            {
                // Observed, whatever it ended with.
                await key.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            try
            {
                terminal.ClearStatus();
                terminal.Discard();
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
            }
        }
    }
}
