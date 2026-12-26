using System.Globalization;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Audio;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>A key <c>pdn-ofdm tone</c> acts on.</summary>
internal enum ToneKey
{
    Up,
    Down,
}

/// <summary>The keys and the status line of an interactive <c>pdn-ofdm tone</c>.</summary>
internal interface IToneTerminal
{
    /// <summary>Forgets keys already typed.</summary>
    void Discard();

    /// <summary>The next Up or Down. Ends only with a key, a cancellation or a terminal that has gone.</summary>
    Task<ToneKey> ReadAsync(CancellationToken cancel);

    /// <summary>Draws the status line, in place of the one before.</summary>
    void Status(string text);

    /// <summary>Removes the status line.</summary>
    void ClearStatus();
}

/// <summary>The level the arrows change.</summary>
internal interface IToneLevel
{
    /// <summary>Said once, when the tone starts.</summary>
    string Hint { get; }

    /// <summary>The level now, for the status line.</summary>
    string Current();

    /// <summary>One step louder (1) or quieter (-1). Stops at the ends of the range.</summary>
    void Step(int direction);

    /// <summary>Said once, when the run ends.</summary>
    string Final();
}

/// <summary>The sound card's playback control, moved one card step at a time.</summary>
internal sealed class MixerToneLevel : IToneLevel
{
    /// <summary>What a card's mute step reads as is far below this.</summary>
    private const double MutedBelowDb = -10000;

    private readonly IAlsaMixer _mixer;
    private readonly string _control;
    private readonly string _initial;

    private MixerToneLevel(IAlsaMixer mixer, string control)
    {
        _mixer = mixer;
        _control = control;
        _initial = Current();
    }

    /// <summary>The first of the daemon's playback controls that has a playback volume, or null when there is none or it has no dB scale.</summary>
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
                    return mixer.ReadDbRange(control, MixerDirection.Playback) is null ? null : new MixerToneLevel(mixer, control);
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            // A libasound with part of the mixer missing: the tool's own level does instead.
        }

        return null;
    }

    public string Hint => $"Up/Down arrows change {_control}.";

    public string Current()
    {
        _mixer.Refresh();
        if (!_mixer.TryReadVolume(_control, MixerDirection.Playback, out _, out double? decibels) || decibels is not double db)
        {
            return $"{_control} unreadable";
        }

        return db < MutedBelowDb ? $"{_control} muted" : $"{_control} {MixerSetup.Db(db)} dB";
    }

    public void Step(int direction)
    {
        _mixer.Refresh();
        _mixer.TryStepVolume(_control, MixerDirection.Playback, direction);
    }

    public string Final()
    {
        string now = Current();
        if (now.EndsWith("unreadable", StringComparison.Ordinal))
        {
            return now;
        }

        return now == _initial ? $"{now}, unchanged" : $"{now}, kept until reboot; sudo alsactl store keeps it";
    }
}

/// <summary>The tool's own digital scale, <c>--level</c>, moved 0.5 dB at a time: for a card with no playback control in dB.</summary>
internal sealed class DigitalToneLevel(IAudioOutput output, double levelDb) : IToneLevel
{
    public const double StepDb = 0.5;

    private readonly double _initial = levelDb;
    private double _level = levelDb;

    /// <summary>The output to transmit through: what it is given, scaled by the change from <c>--level</c>.</summary>
    public ScaledOutput Output { get; } = new(output);

    public string Hint => "Up/Down arrows change --level; no sound card mixer control in dB.";

    public string Current() => $"--level {Number(_level)} dB";

    public void Step(int direction)
    {
        _level = Math.Clamp(_level + (direction * StepDb), ToolOptions.MinLevelDb, ToolOptions.MaxLevelDb);
        Output.Gain = (float)Math.Pow(10, (_level - _initial) / 20);
    }

    public string Final() => _level == _initial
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
internal sealed class ToneAdjuster(IToneTerminal terminal, IToneLevel level, TimeProvider time)
{
    private static readonly TimeSpan Redraw = TimeSpan.FromMilliseconds(250);

    public IToneLevel Level => level;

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
                    level.Step(await key == ToneKey.Up ? 1 : -1);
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
