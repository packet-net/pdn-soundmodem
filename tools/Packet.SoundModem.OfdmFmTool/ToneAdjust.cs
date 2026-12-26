using System.Globalization;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Linux;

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
/// <remarks>
/// Nothing moves until a key is pressed, however the card was when the run started. A <c>--level</c> given to the run scales what is sent on top and is neither shown nor saved.
/// </remarks>
internal sealed class ToneLevel
{
    /// <summary>How long the card waits after the tool has turned down, so that what was already queued for the card at the old level has played.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    private const double CoarseDb = 1;
    private const double FineDb = 0.1;

    private readonly PlaybackControl? _card;
    private readonly double _given;
    private readonly double _started;
    private readonly TimeProvider _time;
    private readonly TimeSpan _settle;
    private double _own;

    /// <param name="card">The card's control, or null.</param>
    /// <param name="output">Where the audio goes.</param>
    /// <param name="ownDb">The tool's own part as the run starts: the saved one, or 0.</param>
    /// <param name="givenDb">The run's <c>--level</c>.</param>
    public ToneLevel(PlaybackControl? card, IAudioOutput output, double ownDb, double givenDb, TimeProvider time, TimeSpan settle)
    {
        _card = card;
        _own = ownDb;
        _given = givenDb;
        _started = LevelSplit.Kept(ownDb + givenDb);
        _time = time;
        _settle = settle;
        Output = new ScaledOutput(output);
    }

    /// <summary>The output to transmit through: what it is given was rendered at the run's level, and is scaled by the change since.</summary>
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

    /// <summary>
    /// One step louder (1) or quieter (-1). Stops at the ends of what can be reached. Of the two parts, the one that turns down moves first, so that the level on the air is never above both where it was
    /// and where it is going. <paramref name="cancel"/> cuts the wait short and the card is still moved.
    /// </summary>
    public async Task StepAsync(int direction, bool fine, CancellationToken cancel = default)
    {
        Pressed = true;
        double by = direction * (fine ? FineDb : CoarseDb);
        if (_card is null)
        {
            SetOwn(LevelSplit.Kept(_own + by));
            return;
        }

        if (_card.Read() is not (double card, _))
        {
            return;
        }

        double total = LevelSplit.Reachable(card + _own + by, _card.BottomDb, _card.TopDb);
        (int steps, double there) = _card.Find(total) ?? (0, card);
        double own = LevelSplit.Own(total, there);
        bool down = own < _own;
        if (down)
        {
            SetOwn(own);
        }

        // The card's change is heard at once and the tool's only when the queued audio has gone: going up, wait for that.
        if (down && steps > 0 && _settle > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(_settle, _time, cancel);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _card.Move(steps);

        // Made up from where the card says it is, so that the figure shown is true of a card that did not take the step.
        if (_card.Read() is (double now, _))
        {
            SetOwn(LevelSplit.Own(total, now));
        }
    }

    /// <summary>Whether an arrow has been acted on.</summary>
    public bool Pressed { get; private set; }

    /// <summary>Brings every channel to the first's step, for a level saved with no arrow pressed: a restore will do the same.</summary>
    public void Align() => _card?.Move(0);

    /// <summary>The level to save for <paramref name="card"/>, or null when the control will not say where it is.</summary>
    public SavedLevel? Snapshot(string card)
    {
        if (_card is null)
        {
            return new SavedLevel(card, null, Math.Round(_own, 4), null, _own);
        }

        return _card.Read() is (double at, _) ? new SavedLevel(card, _card.Control, Math.Round(at + _own, 4), at, _own) : null;
    }

    private void SetOwn(double own)
    {
        _own = own;
        Output.Gain = (float)Math.Pow(10, (LevelSplit.Kept(_own + _given) - _started) / 20);
    }

    /// <summary>A level as printed, to a tenth of a dB.</summary>
    public static string Figure(double decibels) => (Math.Round(decibels, 1) + 0.0).ToString("0.0", CultureInfo.InvariantCulture);

    private static string Total(double decibels, bool muted) => $"Level {Figure(decibels)} dB" + (muted ? " muted" : "");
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

    /// <summary>The quietest step of at least <paramref name="decibels"/>: how far off it is, and its level. Null when the card cannot say.</summary>
    public (int Steps, double Decibels)? Find(double decibels)
    {
        _mixer.Refresh();
        int steps = _mixer.StepsTo(Control, MixerDirection.Playback, decibels);
        return _mixer.ReadStepDb(Control, MixerDirection.Playback, steps) is double there ? (steps, there) : null;
    }

    /// <summary>
    /// Puts every channel on the step <paramref name="steps"/> from the first channel's, as a restore does, so that what is heard is what will be restored. 0 brings the others to the first.
    /// </summary>
    public void Move(int steps)
    {
        _mixer.Refresh();
        _mixer.TrySetStep(Control, MixerDirection.Playback, steps);
    }
}

/// <summary>Acts on the arrows and keeps the status line while the tone is on the air.</summary>
internal sealed class ToneAdjuster(IToneTerminal terminal, ToneLevel level, LevelMemory memory, TimeProvider time)
{
    private static readonly TimeSpan Redraw = TimeSpan.FromMilliseconds(250);

    private bool _failed;

    public ToneLevel Level => level;

    /// <summary>
    /// The run's last word on the level. It is saved when the tone ended without a fault and either an arrow was acted on or it is to replace a saved level that could not be used; otherwise a saved
    /// level in force is named.
    /// </summary>
    /// <param name="ended">The tone ran out or was stopped, and nothing failed.</param>
    public void Conclude(bool ended, Action<string> say)
    {
        if (!ended || _failed || !(level.Pressed || memory.Replacing))
        {
            if (memory.InForce is { } saved)
            {
                say($"Level {ToneLevel.Figure(saved.TotalDb)} dB, saved for this card.");
            }

            return;
        }

        SavedLevel? now;
        try
        {
            if (!level.Pressed)
            {
                level.Align();
            }

            now = level.Snapshot(memory.Card);
        }
        catch (Exception e)
        {
            say($"Level not saved: {e.Message}");
            return;
        }

        if (now is null)
        {
            say("Level not saved: the mixer will not say where it is.");
        }
        else
        {
            string figure = $"Level {ToneLevel.Figure(now.TotalDb)} dB";
            SavedWhere saved = memory.Write(now, out string why);
            say(saved switch
            {
                SavedWhere.Machine => $"{figure}, saved for this card.",
                SavedWhere.User => $"{figure}, saved for this user only.",
                _ => $"{figure}, not saved: {why}",
            });
        }
    }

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
                    await level.StepAsync(pressed is ToneKey.Up or ToneKey.Right ? 1 : -1, pressed is ToneKey.Left or ToneKey.Right, reading.Token);
                    key = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            _failed = true;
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
