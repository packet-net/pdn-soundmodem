using System.Globalization;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>What the receiver's hiss says of the level the radio's volume knob gives.</summary>
internal enum HissLevel
{
    /// <summary>No hiss has been measured yet.</summary>
    Finding,

    /// <summary>Silence: a closed squelch or a dead lead.</summary>
    None,

    Low,

    Good,

    High,
}

/// <summary>What the meter reads: the level of the hiss, dBFS rms, or null for none; how it sits in the window; whether it is the last reading held over a burst; and whether the audio is clipping.</summary>
internal readonly record struct LevelReading(double? HissDbfs, HissLevel Level, bool Held, bool Clipping);

/// <summary>
/// Follows the receiver's hiss after the start, for the bar on the <c>--live</c> screen and the log's hints on the radio's volume. The window is <see cref="ReceiveLevelSetter"/>'s. It changes nothing on the card.
/// </summary>
/// <remarks>
/// <para><b>Hiss or signal.</b> A volume knob turned down and a carrier arriving both make the audio quieter, and the station takes a large turn down for a carrier for some seconds. The knob does not change the shape
/// of the hiss, and a carrier does. So the shape (the power of the audio's first and second differences against its own) is learned while the channel is clear, and audio is hiss while it keeps to it and no burst is
/// being read. On two bench receivers' recordings 99% of the hiss is within 1.5 dB, and so is 3 to 7% of what carriers give; within 1 dB it is 98% and 2%. So while the station says the channel is busy the match is to 1 dB and only a run of it counts.</para>
/// <para><b>Time</b> is the count of blocks of 100 ms given to <see cref="Process"/>: there is no clock. Give it the audio from the receive thread, where the station's events come too. Nothing is allocated except for a line that is said.</para>
/// </remarks>
internal sealed class ReceiveLevelMeter
{
    /// <summary>The bottom of the good window, dBFS rms.</summary>
    internal const double LowDbfs = ReceiveLevelSetter.TargetDbfs - ReceiveLevelSetter.ToleranceDb;

    /// <summary>The top of the good window, dBFS rms.</summary>
    internal const double HighDbfs = ReceiveLevelSetter.TargetDbfs + ReceiveLevelSetter.ToleranceDb;

    /// <summary>How far past the window a good level must go to be good no longer, dB.</summary>
    internal const double MarginDb = 1.0;

    /// <summary>How long the hiss must say the same before the log does: 5 s of hiss.</summary>
    internal const int SustainedBlocks = 50;

    private const double SilenceDbfs = -60.0;
    private const float FullScale = 0.999f;

    // Of the way to each new block, in dB, so up and down are alike: nine tenths of a step in half a second.
    private const double Smoothing = 0.4;
    private const double ShapeDb = 1.5;
    private const double BusyShapeDb = 1.0;
    private const double SteadyShapeDb = 1.0;
    private const int LearnBlocks = 10;
    private const int RelearnBlocks = 100;
    private const double SameLevelDb = 3.0;
    private const int RunWhileBusy = 3;
    private const int AfterOwnBlocks = 5;
    private const int ClippedSamples = 3;
    private const int ClippingShownBlocks = 20;

    private readonly Lock _gate = new();
    private readonly ReceiveLevelSetter _setter;
    private readonly Action<string> _say;
    private readonly int _blockSamples;

    private double _sum;
    private double _squares;
    private double _first;
    private double _second;
    private double _last;
    private double _lastFirst;
    private float _peak;
    private int _clipped;
    private int _count;
    private int _skipSamples;

    private bool _busy;
    private int _receiving;
    private double _shapeFirst;
    private double _shapeSecond;
    private bool _shapeKnown;
    private int _learned;
    private double _learnFirst;
    private double _learnSecond;
    private double _learnPower;
    private int _run;
    private double _pending;
    private double? _hissDb;
    private double? _lastHissDb;
    private int _silent;
    private int _clippingLeft;
    private bool _held;
    private HissLevel _level;
    private HissLevel _candidate;
    private int _candidateBlocks;
    private HissLevel? _said;

    /// <param name="setter">The start-up level setter: nothing is measured until it is done.</param>
    /// <param name="sampleRate">The rate of the audio.</param>
    /// <param name="say">Where each hint goes. Called from <see cref="Process"/>.</param>
    public ReceiveLevelMeter(ReceiveLevelSetter setter, int sampleRate, Action<string> say)
    {
        _setter = setter;
        _say = say;
        _blockSamples = sampleRate / 10;
    }

    /// <summary>The reading now. From any thread.</summary>
    public LevelReading Reading
    {
        get
        {
            lock (_gate)
            {
                return new LevelReading(_hissDb, _level, _held, _clippingLeft > 0);
            }
        }
    }

    /// <summary>Follows what the station says of the channel.</summary>
    public void Attach(OfdmFmStationHost host)
    {
        host.ChannelBusy += e => Busy(e.Busy);
        host.Receiving += _ => Receiving(true);
        host.BurstFinished += _ => Receiving(false);
    }

    /// <summary>The station says the channel is busy or clear.</summary>
    public void Busy(bool busy)
    {
        lock (_gate)
        {
            _busy = busy;
            Interrupt();
        }
    }

    /// <summary>A burst is being read, or is done with.</summary>
    public void Receiving(bool receiving)
    {
        lock (_gate)
        {
            _receiving = Math.Max(0, _receiving + (receiving ? 1 : -1));
            Interrupt();
        }
    }

    /// <summary>The station is transmitting. The half second after it is not listened to: the audio thumps as it comes back.</summary>
    public void Keyed()
    {
        lock (_gate)
        {
            _held = true;
            _skipSamples = AfterOwnBlocks * _blockSamples;
            _silent = 0;
            ResetBlock();
            Interrupt();
        }
    }

    /// <summary>Takes a block of received audio.</summary>
    public void Process(ReadOnlySpan<float> samples)
    {
        if (!_setter.Ready)
        {
            return;
        }

        lock (_gate)
        {
            foreach (float sample in samples)
            {
                if (_skipSamples > 0)
                {
                    _skipSamples--;
                    continue;
                }

                double x = float.IsFinite(sample) ? sample : 0;
                double first = x - _last;
                double second = first - _lastFirst;
                _last = x;
                _lastFirst = first;
                _sum += x;
                _squares += x * x;
                _first += first * first;
                _second += second * second;
                float size = Math.Abs((float)x);
                _peak = Math.Max(_peak, size);
                _clipped += size >= FullScale ? 1 : 0;
                if (++_count == _blockSamples)
                {
                    EndBlock();
                    ResetBlock();
                }
            }
        }
    }

    private void ResetBlock()
    {
        _count = 0;
        _sum = 0;
        _squares = 0;
        _first = 0;
        _second = 0;
        _peak = 0;
        _clipped = 0;
    }

    // What was going on when the last block was taken is over, so that block, not yet used, may hold some of what has begun.
    private void Interrupt()
    {
        _pending = 0;
        _run = 0;
        _learned = 0;
    }

    private void EndBlock()
    {
        _clippingLeft = _clipped >= ClippedSamples ? ClippingShownBlocks : Math.Max(0, _clippingLeft - 1);
        double mean = _sum / _count;
        double power = Math.Max((_squares / _count) - (mean * mean), 0);
        if (power <= 0 || Db(power) <= SilenceDbfs)
        {
            Interrupt();
            _held = true;

            // A carrier with nothing on it quiets the receiver as far as a closed squelch does.
            _silent = _busy || _receiving > 0 ? 0 : _silent + 1;
            if (_silent >= SustainedBlocks)
            {
                _level = HissLevel.None;
                _hissDb = null;
                Say(HissLevel.None);
            }

            return;
        }

        _silent = 0;
        double first = Db(Math.Max(_first / _count, 1e-20) / power);
        double second = Db(Math.Max(_second / _count, 1e-20) / power);

        // Hiss loud enough to clip loses its peaks and its shape. As the setter has it, clipping is then what tells it.
        if (_clipped * 100 >= _count && !_busy && _receiving == 0)
        {
            Interrupt();
            Take(power, clipped: true);
            return;
        }

        // As the setter has it: noise peaks at 6 dB or more over its rms, a tone at 3.
        bool noise = _receiving == 0 && _peak * _peak >= 4 * power;
        double within = _busy ? BusyShapeDb : ShapeDb;
        bool hiss = noise && _shapeKnown && Math.Abs(first - _shapeFirst) <= within && Math.Abs(second - _shapeSecond) <= within;
        if (!hiss)
        {
            _held = true;
            _pending = 0;
            _run = 0;
            Learn(noise && !_busy, first, second, power);
            return;
        }

        _learned = 0;
        if (!_busy)
        {
            _shapeFirst += 0.02 * (first - _shapeFirst);
            _shapeSecond += 0.02 * (second - _shapeSecond);
        }

        // Each block is used one late, when nothing has begun in the one after it.
        double use = _pending;
        _pending = power;
        if (++_run > (_busy ? RunWhileBusy : 1))
        {
            Take(use);
        }
        else
        {
            _held = true;
        }
    }

    // The shape is that of the first steady second. A carrier quiets a receiver, and one that outlasts the station's own limit is no longer called busy, so once hiss has been heard nothing quieter is learned.
    // What is louder is hiss after a second, and what is as loud after ten.
    private void Learn(bool usable, double first, double second, double power)
    {
        if (!usable || Db(power) < _lastHissDb - SameLevelDb)
        {
            _learned = 0;
            return;
        }

        if (_learned > 0
            && (Math.Abs(first - _learnFirst) > SteadyShapeDb || Math.Abs(second - _learnSecond) > SteadyShapeDb || power > 2 * _learnPower || _learnPower > 2 * power))
        {
            _learned = 0;
        }

        _learned++;
        _learnFirst = _learned == 1 ? first : _learnFirst + ((first - _learnFirst) / _learned);
        _learnSecond = _learned == 1 ? second : _learnSecond + ((second - _learnSecond) / _learned);
        _learnPower = _learned == 1 ? power : _learnPower + ((power - _learnPower) / _learned);
        bool louder = !(Db(_learnPower) <= _lastHissDb + SameLevelDb);
        if (_learned >= (louder ? LearnBlocks : RelearnBlocks))
        {
            _shapeKnown = true;
            _shapeFirst = _learnFirst;
            _shapeSecond = _learnSecond;
            Take(_learnPower);
            _learned = 0;
        }
    }

    private void Take(double power, bool clipped = false)
    {
        _held = false;
        double level = _hissDb is { } was ? was + (Smoothing * (Db(power) - was)) : Db(power);
        _hissDb = level;
        if (!clipped)
        {
            // Clipped hiss has shown no shape, so a turn down from it could not be told from a carrier.
            _lastHissDb = level;
        }

        // What the setter has turned down for clipping is not the user's to turn up again.
        double low = LowDbfs - _setter.TurnedDownDb;
        double margin = _level == HissLevel.Good ? MarginDb : 0;
        _level = level < low - margin ? HissLevel.Low : level > HighDbfs + margin ? HissLevel.High : HissLevel.Good;
        if (_level != _candidate)
        {
            _candidate = _level;
            _candidateBlocks = 0;
        }

        if (++_candidateBlocks >= SustainedBlocks)
        {
            Say(_level);
        }
    }

    private void Say(HissLevel level)
    {
        // The setter's own line at the start stands for good and for silence.
        _said ??= _setter.HeardSilence ? HissLevel.None : HissLevel.Good;
        if (level == _said)
        {
            return;
        }

        _said = level;
        string at = _hissDb is { } hiss ? $"(hiss at {hiss.ToString("0", CultureInfo.InvariantCulture)} dBFS)" : "";
        _say(level switch
        {
            HissLevel.None => ReceiveLevelSetter.NoNoiseLine,
            HissLevel.Low => $"Receive level low {at}: turn the radio's volume up",
            HissLevel.High => $"Receive level high {at}: turn the radio's volume down",
            _ => $"Receive level good {at}",
        });
    }

    private static double Db(double power) => 10 * Math.Log10(power);
}
