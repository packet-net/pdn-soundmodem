using System.Globalization;

namespace Packet.SoundModem.Audio;

/// <summary>
/// Sets a sound card's capture level from an FM receiver's open-squelch hiss, once, at start; after that it only turns the level down, a little, if the audio clips.
/// </summary>
/// <remarks>
/// <para><b>What the target is for.</b> A signal's audio is set by deviation, not by the hiss. On the recordings, bursts peak about level with the hiss's rms on the bench receiver and about 7 dB above it on the data ports;
/// a discriminator model puts a 5 kHz deviation signal between -1 and +8 dB, and 10 kHz (twice too far) at up to +13 dB. So a hiss at <see cref="TargetDbfs"/> leaves at least 11 dB before any of those clips.
/// Downwards, the adaptive OFDM-FM station takes no hiss floor below 5e-3 rms (-46 dBFS) in the band above 10 kHz, which on the bench receiver sits 11.5 dB under the whole audio: about 10 dB of room.
/// Within <see cref="ToleranceDb"/> of the target the level is left alone.</para>
/// <para><b>What counts as hiss.</b> The loudest second, in the last four, that is steady (every 100 ms within 3 dB), noise-like (a peak at least 6 dB over its rms, or clipping) and above -60 dBFS. The loudest,
/// because a carrier makes an FM receiver quieter; noise-like, so that a tone is not taken for hiss. Anything else in those four seconds 6 dB or more above it means the channel is not idle, and it listens on
/// (10 s at most). One raise is at most <see cref="MaxRaiseDb"/>, and more only after hiss is heard again where the raise should have put it. A hiss too quiet for the control to make usable is not raised at all.
/// A carrier that lasts the whole of the listening cannot be told from hiss.</para>
/// <para><b>Time</b> is the count of samples given to <see cref="Process"/>: there is no clock. Give it the audio the card heard, not the station's own transmissions, from one thread.</para>
/// <para><b>Turning down.</b> Never more than <see cref="MaxTurnDownDb"/> in all: the hiss stays within the tolerance it was set to, and the adaptive station's hiss floor follows the receive level down, so
/// carrier sense stays working. Past the bound, a restart sets the level afresh.</para>
/// <para>The constructor does not touch the mixer: nothing is asked of the card until audio is being processed.</para>
/// </remarks>
public sealed class ReceiveLevelSetter
{
    /// <summary>Where the hiss is put, dBFS rms.</summary>
    public const double TargetDbfs = -24.0;

    /// <summary>How far from <see cref="TargetDbfs"/> a hiss may sit and be left alone, dB.</summary>
    public const double ToleranceDb = 3.0;

    /// <summary>The most the level is turned down after the start, in all, dB.</summary>
    public const double MaxTurnDownDb = 3.0;

    /// <summary>One step of turning down, dB.</summary>
    public const double TurnDownStepDb = 3.0;

    /// <summary>The most one change raises the level, dB.</summary>
    public const double MaxRaiseDb = 12.0;

    /// <summary>A hiss under this, dBFS rms, gives the station no floor (on the bench receiver), so carrier is not sensed.</summary>
    public const double MinimumUsableDbfs = -34.5;

    /// <summary>A hiss over this, dBFS rms, leaves no room for the strongest signals.</summary>
    public const double MaximumUsableDbfs = -13.0;

    /// <summary>The line for silence, a closed squelch or a dead input.</summary>
    public const string NoNoiseLine = "No receiver noise heard: open the squelch, or check the audio lead";

    private const double SilenceDbfs = -60.0;
    private const float FullScale = 0.999f;
    private const int StretchBlocks = 10;
    private const int FirstListenBlocks = 40;

    // Other audio this much above the hiss chosen (6 dB, a power ratio of 4) means the channel was not idle.
    private const double BusyPowerRatio = 3.98;
    private const int FirstListenMostBlocks = 100;
    private const int LaterListenMostBlocks = 40;
    private const int MostSets = 3;

    // A second with this many samples at full scale has clipped; this many such seconds within a minute turn the level down.
    private const int ClippedSamplesPerWindow = 10;
    private const int ClippedWindowsToAct = 3;
    private const int ClipMemoryWindows = 60;
    private const int HoldOffWindows = 5;

    private readonly IAlsaMixer? _mixer;
    private readonly IReadOnlyList<string> _captureControls;
    private string? _control;
    private bool _controlSought;
    private readonly Action<string> _say;
    private readonly Func<bool> _operatorSet;
    private readonly int _blockSamples;
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly double[] _power = new double[FirstListenMostBlocks];
    private readonly bool[] _noiseLike = new bool[FirstListenMostBlocks];

    private int _blocks;
    private int _skip;
    private int _count;
    private double _sum;
    private double _squares;
    private float _low;
    private float _high;
    private int _clipped;
    private int _sets;
    private double _expectedDbfs;
    private double _foundDb;
    private bool _cappedRaise;

    private int _window;
    private readonly long[] _clippedWindows = new long[ClippedWindowsToAct];
    private int _clippedSeen;
    private long _windowNumber;
    private long _holdUntil;
    private double _turnedDown;
    private bool _clipSaid;

    /// <param name="mixer">The capture card's mixer, or null when the card has none.</param>
    /// <param name="sampleRate">The rate of the audio given to <see cref="Process"/>.</param>
    /// <param name="say">Where each line goes. Called from <see cref="Process"/>.</param>
    /// <param name="operatorSet">True while an operator has chosen the capture level (a config file or page setting): the card is then never written to.</param>
    /// <param name="captureControls">Names to look for the capture control under; null for <see cref="MixerSettings.DefaultCaptureControls"/>.</param>
    public ReceiveLevelSetter(
        IAlsaMixer? mixer, int sampleRate, Action<string> say, Func<bool>? operatorSet = null, IReadOnlyList<string>? captureControls = null)
    {
        ArgumentNullException.ThrowIfNull(say);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1000);
        _mixer = mixer;
        _say = say;
        _operatorSet = operatorSet ?? (static () => false);
        _captureControls = captureControls ?? MixerSettings.DefaultCaptureControls;
        _blockSamples = sampleRate / 10;
        _skip = 2 * _blockSamples;
        ResetBlock();
    }

    /// <summary>True once the start-up pass is over, whatever it did. The station should be given no audio before this.</summary>
    public bool Ready => _completed.Task.IsCompleted;

    /// <summary>True when the start-up pass heard only silence, and said <see cref="NoNoiseLine"/>.</summary>
    public bool HeardSilence { get; private set; }

    /// <summary>How far the level has been turned down for clipping since the start, dB.</summary>
    public double TurnedDownDb => _turnedDown;

    /// <summary>Completes when <see cref="Ready"/> becomes true. It never does if no audio arrives.</summary>
    public Task Completed => _completed.Task;

    /// <summary>
    /// The station has been transmitting: the half second that follows is not listened to. A radio's receive audio can thump as it comes back, which is not a signal that clips.
    /// </summary>
    public void NoteTransmission()
    {
        ResetBlock();
        _skip = Math.Max(_skip, 5 * _blockSamples);
    }

    /// <summary>Takes a block of received audio.</summary>
    public void Process(ReadOnlySpan<float> samples)
    {
        foreach (float sample in samples)
        {
            if (_skip > 0)
            {
                _skip--;
                continue;
            }

            float x = float.IsFinite(sample) ? sample : 0f;
            _sum += x;
            _squares += (double)x * x;
            _low = Math.Min(_low, x);
            _high = Math.Max(_high, x);
            if (x >= FullScale || x <= -FullScale)
            {
                _clipped++;
            }

            if (++_count == _blockSamples)
            {
                EndBlock();
            }
        }
    }

    private void ResetBlock()
    {
        _count = 0;
        _sum = 0;
        _squares = 0;
        _low = float.MaxValue;
        _high = float.MinValue;
        if (!Ready)
        {
            _clipped = 0;
        }
    }

    private void EndBlock()
    {
        if (Ready)
        {
            EndClipBlock();
            ResetBlock();
            return;
        }

        double mean = _sum / _count;
        double power = Math.Max((_squares / _count) - (mean * mean), 0);
        double peak = Math.Max(_high - mean, mean - _low);
        _power[_blocks] = power;

        // A peak of twice the rms is 6 dB: a sine has 3, noise over 100 ms has 8 or more. Noise loud enough to clip loses its peaks, so clipping counts too.
        _noiseLike[_blocks] = power > 0 && Db(power) > SilenceDbfs && (peak * peak >= 4 * power || _clipped * 100 >= _count);
        _blocks++;
        ResetBlock();
        Judge();
    }

    private void Judge()
    {
        bool first = _sets == 0;
        if (_blocks < (first ? FirstListenBlocks : StretchBlocks))
        {
            return;
        }

        double? level = LoudestHiss(Math.Max(0, _blocks - FirstListenBlocks), out bool idle);
        if (level is double hiss && idle)
        {
            Act(hiss);
            return;
        }

        bool silent = true;
        for (int i = 0; i < _blocks; i++)
        {
            silent &= !(_power[i] > 0 && Db(_power[i]) > SilenceDbfs);
        }

        if (silent && first)
        {
            HeardSilence = true;
            _say(NoNoiseLine);
            Finish();
            return;
        }

        if (_blocks < (first ? FirstListenMostBlocks : LaterListenMostBlocks))
        {
            return;
        }

        GiveUp(level is null ? "the audio is not steady noise" : "the channel is not idle");
    }

    // The loudest steady second of noise from the block given, and whether nothing else since then stands well above it.
    private double? LoudestHiss(int from, out bool idle)
    {
        double best = 0;
        for (int start = from; start + StretchBlocks <= _blocks; start++)
        {
            double sum = 0;
            double min = double.MaxValue;
            double max = 0;
            bool noise = true;
            for (int i = start; i < start + StretchBlocks; i++)
            {
                noise &= _noiseLike[i];
                sum += _power[i];
                min = Math.Min(min, _power[i]);
                max = Math.Max(max, _power[i]);
            }

            // Within 3 dB.
            if (noise && max <= 2 * min)
            {
                best = Math.Max(best, sum / StretchBlocks);
            }
        }

        idle = true;
        for (int i = from; i < _blocks; i++)
        {
            idle &= _power[i] < BusyPowerRatio * best;
        }

        return best > 0 ? Db(best) : null;
    }

    private void Act(double level)
    {
        double error = TargetDbfs - level;
        if (_operatorSet())
        {
            string outside = level < MinimumUsableDbfs ? ", too quiet: carrier detection may not work"
                : level > MaximumUsableDbfs ? ", too loud: strong signals may clip"
                : "";
            SayLevel("left as set", level, outside);
            Finish();
            return;
        }

        // More than one raise is wanted only if the hiss turned up where the first should have put it.
        if (_cappedRaise && level < _expectedDbfs - ToleranceDb)
        {
            GiveUp("the channel is not idle");
            return;
        }

        if (Math.Abs(error) <= ToleranceDb)
        {
            SayLevel(_sets == 0 ? "good" : "set", level);
            Finish();
            return;
        }

        string way = error > 0 ? "too quiet" : "too loud";
        if (!ReadCapture(out double now, out MixerDbRange? range))
        {
            _say($"Receive level: hiss is {way} at {Format(level, "0")} dBFS and there is no capture control to set");
            Finish();
            return;
        }

        if (error > 0 && level + (range!.MaxDb - now) < MinimumUsableDbfs)
        {
            double left = Restore() ?? now;
            _say($"Receive level: hiss is too quiet at {Format(level, "0")} dBFS, more than capture can make up; left at {Format(left)} dB");
            Finish();
            return;
        }

        double wanted = Math.Clamp(now + Math.Min(error, MaxRaiseDb), range!.MinDb, range.MaxDb);
        if (Math.Abs(wanted - now) < 0.5)
        {
            string end = error > 0 ? "maximum" : "minimum";
            _say($"Receive level: hiss is {way} at {Format(level, "0")} dBFS with capture at its {end}, {Format(now)} dB");
            Finish();
            return;
        }

        if (_sets == MostSets)
        {
            _say($"Receive level: hiss is still {way} at {Format(level, "0")} dBFS, capture left at {Format(now)} dB");
            Finish();
            return;
        }

        if (!_mixer!.TrySetDb(_control!, MixerDirection.Capture, wanted))
        {
            _say($"Receive level: hiss is {way} at {Format(level, "0")} dBFS and the capture control would not move");
            Finish();
            return;
        }

        if (_sets++ == 0)
        {
            _foundDb = now;
        }

        _cappedRaise = error > MaxRaiseDb;
        _expectedDbfs = level + (wanted - now);
        _blocks = 0;
        _skip = 3 * _blockSamples;
    }

    // No pass worth setting from: the level goes back to what it was found at.
    private void GiveUp(string why)
    {
        double? restored = Restore();
        if (_operatorSet())
        {
            _say(ReadCapture(out double set, out _) ? $"Receive level left as set: capture {Format(set)} dB" : "Receive level left as set");
        }
        else
        {
            _say(restored is double db ? $"Receive level not set: {why}; left at {Format(db)} dB" : $"Receive level not set: {why}");
        }

        Finish();
    }

    // Undoes this start's changes, unless the operator has since chosen a level.
    private double? Restore()
    {
        if (_sets == 0 || _operatorSet() || !_mixer!.TrySetDb(_control!, MixerDirection.Capture, _foundDb))
        {
            return null;
        }

        return _foundDb;
    }

    private void SayLevel(string what, double level, string also = "") => _say(
        ReadCapture(out double db, out _)
            ? $"Receive level {what}: capture {Format(db)} dB (hiss at {Format(level, "0")} dBFS){also}"
            : $"Receive level {what} (hiss at {Format(level, "0")} dBFS){also}");

    private bool ReadCapture(out double decibels, out MixerDbRange? range)
    {
        decibels = 0;
        range = null;
        if (_mixer is not null && !_controlSought)
        {
            _controlSought = true;
            _control = MixerSetup.Find(_mixer, _captureControls);
        }

        if (_mixer is null || _control is null)
        {
            return false;
        }

        range = _mixer.ReadDbRange(_control, MixerDirection.Capture);
        _mixer.Refresh();
        if (range is null || !_mixer.TryReadVolume(_control, MixerDirection.Capture, out _, out double? read) || read is null)
        {
            return false;
        }

        decibels = read.Value;
        return true;
    }

    private void Finish()
    {
        _completed.TrySetResult();
        _clipped = 0;
        _window = 0;
    }

    // After the start: seconds that clip, and nothing else.
    private void EndClipBlock()
    {
        if (++_window < 10)
        {
            return;
        }

        _window = 0;
        _windowNumber++;
        bool clipped = _clipped >= ClippedSamplesPerWindow;
        _clipped = 0;
        if (!clipped || _windowNumber <= _holdUntil)
        {
            return;
        }

        if (_clippedSeen == ClippedWindowsToAct)
        {
            Array.Copy(_clippedWindows, 1, _clippedWindows, 0, ClippedWindowsToAct - 1);
            _clippedSeen--;
        }

        _clippedWindows[_clippedSeen++] = _windowNumber;
        if (_clippedSeen == ClippedWindowsToAct && _windowNumber - _clippedWindows[0] < ClipMemoryWindows)
        {
            _clippedSeen = 0;
            _holdUntil = _windowNumber + HoldOffWindows;
            TurnDown();
        }
    }

    private void TurnDown()
    {
        if (_operatorSet())
        {
            SayClipping("Receive audio clipping: turn the receive level down");
            return;
        }

        if (!ReadCapture(out double now, out MixerDbRange? range))
        {
            SayClipping("Receive audio clipping: turn the radio's volume down");
            return;
        }

        if (_turnedDown >= MaxTurnDownDb - 0.5)
        {
            SayClipping("Receive audio still clipping: restart to set the level again");
            return;
        }

        double wanted = Math.Max(now - Math.Min(TurnDownStepDb, MaxTurnDownDb - _turnedDown), range!.MinDb);
        if (now - wanted < 0.5 || !_mixer!.TrySetDb(_control!, MixerDirection.Capture, wanted))
        {
            SayClipping("Receive audio clipping: turn the radio's receive audio down");
            return;
        }

        double read = ReadCapture(out double after, out _) ? after : wanted;
        if (now - read < 0.5 || _turnedDown + (now - read) > MaxTurnDownDb + 0.5)
        {
            // The card's steps are too coarse: it did not move, or moved past the bound.
            _mixer.TrySetDb(_control!, MixerDirection.Capture, now);
            SayClipping("Receive audio clipping: turn the radio's receive audio down");
            return;
        }

        _turnedDown += Math.Max(now - read, 0);
        _say($"Receive audio clipping: capture turned down to {Format(read)} dB");
    }

    private void SayClipping(string line)
    {
        if (!_clipSaid)
        {
            _clipSaid = true;
            _say(line);
        }
    }

    private static double Db(double power) => 10 * Math.Log10(power);

    private static string Format(double value, string format = "0.#") => value.ToString(format, CultureInfo.InvariantCulture);
}
