using System.Globalization;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// What the station goes by to hear that the channel is in use, in words: the radio's own indication while it gives one, else the receiver's hiss, else only the bursts it decodes.
/// </summary>
/// <remarks>
/// Whether the radio reports, and whether its link works, comes from the source the tool opened (<see cref="LoggedCarrier"/>). The hiss comes from the station's Detail trace, because M0LTE.OfdmFm gives its band to a host in no other way.
/// </remarks>
/// <param name="radioAsked">True when <c>--carrier</c> names a radio.</param>
internal sealed class CarrierMethod(bool radioAsked)
{
    /// <summary>How long the station has to judge the hiss, seconds of its own clock. It says nothing of silence (a closed squelch), so after this there is none until it says otherwise.</summary>
    internal const double HissWaitSeconds = 30;

    private readonly Lock _gate = new();
    private Action<string>? _say;
    private string? _said;
    private bool _radio;
    private bool _radioHeard;
    private bool _linkDown;
    private bool _hissKnown;
    private (int Low, int High)? _hiss;

    /// <summary>The method in a few words for the status display, and whether it is worth a warning: none, or a radio that is lost or has no link. A radio with nothing to report yet is no fault.</summary>
    public (string Text, bool Warn) Short
    {
        get
        {
            lock (_gate)
            {
                bool finding = !_radio && !_radioHeard && !_hissKnown;
                string method = _radio ? "radio (Tait)"
                    : finding ? "finding"
                    : _hiss is { } band ? $"hiss {band.Low}-{band.High} kHz"
                    : "none";
                return (method + RadioNote(), !_radio && (_radioHeard || _linkDown || (!finding && _hiss is null)));
            }
        }
    }

    /// <summary>Says the method now, if it is known, and again each time it changes.</summary>
    public void Follow(Action<string> say)
    {
        lock (_gate)
        {
            _say = say;
            SayIfChanged();
        }
    }

    /// <summary>The serial link to the radio is known not to work (true), or is not known to be at fault (false).</summary>
    public void Link(bool down)
    {
        lock (_gate)
        {
            if (down != _linkDown)
            {
                _linkDown = down;
                SayIfChanged();
            }
        }
    }

    /// <summary>The radio gives its indication (true), or has stopped (false).</summary>
    public void Radio(bool answering)
    {
        lock (_gate)
        {
            _radio = answering;
            _radioHeard |= answering;
            SayIfChanged();
        }
    }

    /// <summary>A line of the station's trace: those about the hiss are read, the rest ignored.</summary>
    public void Trace(string text)
    {
        (int Low, int High)? band;
        if (text.StartsWith("Hiss floor ", StringComparison.Ordinal))
        {
            if (text.EndsWith(" at the top of the band", StringComparison.Ordinal))
            {
                band = (10, 16);
            }
            else if (Between(text) is { } lower)
            {
                band = lower;
            }
            else
            {
                return;
            }
        }
        else if (text.StartsWith("No hiss floor", StringComparison.Ordinal) || text == "Stopped holding for a carrier: quiet for 60 s")
        {
            // At 60 s the station gives the floor up; it stops holding sooner without doing so.
            band = null;
        }
        else
        {
            return;
        }

        lock (_gate)
        {
            _hissKnown = true;
            _hiss = band;
            SayIfChanged();
        }
    }

    /// <summary>The station's clock reads this many seconds.</summary>
    public void At(double seconds)
    {
        lock (_gate)
        {
            if (seconds >= HissWaitSeconds && !_hissKnown)
            {
                _hissKnown = true;
                SayIfChanged();
            }
        }
    }

    private static (int Low, int High)? Between(string text)
    {
        // "Hiss floor -67 dBFS between 4 and 5 kHz"
        string[] words = text.Split(' ');
        return words is [.., "between", var low, "and", var high, "kHz"]
            && int.TryParse(low, NumberStyles.None, CultureInfo.InvariantCulture, out int from)
            && int.TryParse(high, NumberStyles.None, CultureInfo.InvariantCulture, out int to)
            ? (from, to)
            : null;
    }

    private string RadioNote() =>
        !radioAsked || _radio ? ""
        : _radioHeard ? " (radio lost)"
        : _linkDown ? " (radio: no link)"
        : " (radio: no report yet)";

    private void SayIfChanged()
    {
        // Until the hiss has been judged there is nothing to claim, unless a radio that was in charge has gone.
        if (_say is null || (!_radio && !_radioHeard && !_hissKnown))
        {
            return;
        }

        string method = _radio ? "radio (Tait)" : _hiss is { } band ? $"hiss, {band.Low} to {band.High} kHz" : "none, decoding only";
        string line = $"Carrier detect: {method}{RadioNote()}";
        if (line != _said)
        {
            _said = line;
            _say(line);
        }
    }
}
