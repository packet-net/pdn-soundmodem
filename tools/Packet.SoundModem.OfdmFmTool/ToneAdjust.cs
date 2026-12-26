using System.Globalization;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Audio;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>A key <c>pdn-ofdm tone</c> acts on.</summary>
internal enum ToneKey
{
    /// <summary>About 1 dB louder.</summary>
    Up,

    /// <summary>About 1 dB quieter.</summary>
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
/// What the arrows change. Up and Down move the card's playback control about 1 dB, or the tool's own level where there is no control in dB; Left and Right always move the tool's own level 0.1 dB.
/// </summary>
internal sealed class ToneLevel(MixerToneLevel? card, DigitalToneLevel own)
{
    /// <summary>Said once, when the tone starts.</summary>
    public string Hint => card is null
        ? "Up/Down 1 dB, Left/Right 0.1 dB, on --level; no mixer control in dB."
        : $"Up/Down 1 dB on {card.Control}, Left/Right 0.1 dB.";

    /// <summary>The level now, for the status line.</summary>
    public string Current() => card is null ? own.Current()
        : own.Changed ? $"{card.Current()}, {own.Short()}"
        : card.Current();

    /// <summary>One step louder (1) or quieter (-1). Stops at the ends of the range.</summary>
    public void Step(int direction, bool fine)
    {
        if (!fine && card is not null)
        {
            card.Step(direction);
        }
        else
        {
            own.Step(direction, fine);
        }
    }

    /// <summary>Said when the run ends: the card's setting, and the <c>--level</c> to use from now if that has moved.</summary>
    public void SayFinal(Action<string> say)
    {
        if (card is not null)
        {
            try
            {
                say(card.Final());
            }
            catch (Exception e)
            {
                say($"Level unreadable: {e.Message}");
            }
        }

        if (card is null || own.Changed)
        {
            say(own.Final());
        }
    }
}

/// <summary>The sound card's playback control, moved about 1 dB of card steps at a time.</summary>
internal sealed class MixerToneLevel
{
    /// <summary>What a card's mute step reads as is far below this.</summary>
    private const double MutedBelowDb = -10000;

    private const double CoarseDb = 1;

    private readonly IAlsaMixer _mixer;
    private readonly string _control;
    private readonly double? _initial;

    private MixerToneLevel(IAlsaMixer mixer, string control)
    {
        _mixer = mixer;
        _control = control;
        _initial = Read().Decibels;
    }

    /// <summary>The first of the daemon's playback controls that has a playback volume with a dB scale, or null when none has.</summary>
    public static MixerToneLevel? TryOpen(IAlsaMixer? mixer)
    {
        if (mixer is null)
        {
            return null;
        }

        try
        {
            foreach (string name in MixerSettings.DefaultPlaybackControls)
            {
                if (MixerSetup.Find(mixer, [name]) is string control && mixer.HasVolume(control, MixerDirection.Playback))
                {
                    if (mixer.ReadDbRange(control, MixerDirection.Playback) is not null)
                    {
                        return new MixerToneLevel(mixer, control);
                    }
                }
            }
        }
        catch (Exception)
        {
            // A card that has gone, or a libasound with part of the mixer missing: the tool's own level does instead.
        }

        return null;
    }

    public string Control => _control;

    public string Current()
    {
        (double? decibels, bool off) = Read();
        return Describe(decibels, off);
    }

    /// <summary>One step of about 1 dB louder (1) or quieter (-1).</summary>
    public void Step(int direction)
    {
        _mixer.Refresh();
        _mixer.TryStepVolume(_control, MixerDirection.Playback, _mixer.StepsFor(_control, MixerDirection.Playback, direction * CoarseDb));
    }

    public string Final()
    {
        (double? decibels, bool off) = Read();
        string now = Describe(decibels, off);
        if (decibels is null)
        {
            return now;
        }

        // The daemon sets a level from its config or state file when it starts, so this says no more than what alsactl does.
        return decibels == _initial ? $"{now}, unchanged" : $"{now}; sudo alsactl store keeps it over a reboot";
    }

    private (double? Decibels, bool Off) Read()
    {
        _mixer.Refresh();
        double? decibels = _mixer.TryReadVolume(_control, MixerDirection.Playback, out _, out double? read) ? read : null;
        return (decibels, _mixer.TryReadSwitch(_control, MixerDirection.Playback, out bool on) && !on);
    }

    private string Describe(double? decibels, bool off) => decibels is not double db ? $"{_control} unreadable"
        : off || db < MutedBelowDb ? $"{_control} muted"
        : $"{_control} {MixerSetup.Db(db)} dB";
}

/// <summary>The tool's own digital scale, <c>--level</c>, moved 1 dB or 0.1 dB at a time.</summary>
internal sealed class DigitalToneLevel(IAudioOutput output, double levelDb)
{
    private const double CoarseDb = 1;
    private const double FineDb = 0.1;

    private readonly double _initial = levelDb;
    private double _level = levelDb;

    /// <summary>The output to transmit through: what it is given, scaled by the change from <c>--level</c>.</summary>
    public ScaledOutput Output { get; } = new(output);

    /// <summary>Whether it is off the <c>--level</c> the run started with.</summary>
    public bool Changed => _level != _initial;

    public string Current() => $"--level {Number(_level)} dB";

    /// <summary>The level beside the card's, on the status line.</summary>
    public string Short() => $"level {Number(_level)} dB";

    public void Step(int direction, bool fine)
    {
        // Rounded so that steps there and back land on the same figure.
        _level = Math.Clamp(Math.Round(_level + (direction * (fine ? FineDb : CoarseDb)), 4), ToolOptions.MinLevelDb, ToolOptions.MaxLevelDb);
        Output.Gain = (float)Math.Pow(10, (_level - _initial) / 20);
    }

    public string Final() => !Changed
        ? $"{Current()}, unchanged"
        : $"{Current()}; give this to later commands";

    private static string Number(double value) => value.ToString("0.0#", CultureInfo.InvariantCulture);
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
