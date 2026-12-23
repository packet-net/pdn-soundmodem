using System.Globalization;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Ident;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The arithmetic of <c>pdn-ofdm tone</c>: which tone's carrier null falls where the modem's bursts peak at a target deviation.</summary>
internal static class DeviationTone
{
    /// <summary>The peak deviation targets for the two channel spacings, kHz, as docs/17-trial-ofdm-fm.md "Set the levels" gives them.</summary>
    public const double Deviation12Khz5 = 3.0;

    /// <summary>See <see cref="Deviation12Khz5"/>.</summary>
    public const double Deviation25Khz = 5.0;

    /// <summary>The range <c>--deviation</c> takes, kHz.</summary>
    public const double MinDeviationKhz = 0.5;

    /// <summary>See <see cref="MinDeviationKhz"/>.</summary>
    public const double MaxDeviationKhz = 7.5;

    /// <summary>The tone's peak, a fraction of full scale before <c>--level</c>: the daemon's test tone and the modulators use 0.8, and it stays under full scale at the most <c>--level</c> allows.</summary>
    public const double Amplitude = 0.8;

    /// <summary>What the modem's bursts peak at, a fraction of full scale before <c>--level</c>.</summary>
    public const double BurstPeak = 0.95;

    /// <summary>
    /// The tone, in Hz. A tone of f Hz nulls the carrier at <see cref="TestTone.BesselNullIndex"/> x f peak deviation. Deviation follows amplitude, so where the bursts peak at D the tone deviates
    /// D x <see cref="Amplitude"/> / <see cref="BurstPeak"/>. <c>--level</c> scales both and drops out.
    /// </summary>
    public static double ToneHz(double deviationKhz) => deviationKhz * 1000 * Amplitude / (BurstPeak * TestTone.BesselNullIndex);
}

/// <summary>
/// <c>pdn-ofdm tone</c>: the callsign in Morse, then one steady tone, each a keyup of its own through the channel's transmitter. There is no station host, so nothing else is queued.
/// </summary>
internal static class ToneCommand
{
    public const int DefaultSeconds = 20;

    /// <summary>The most <c>--seconds</c> takes: the tone, the channel's TXDELAY and its tail must end inside <see cref="Transmitter.KeyUpLimit"/>.</summary>
    public const int MaxSeconds = 25;

    /// <returns>0 when the tone went on the air, whether it ran out or was stopped; otherwise 1.</returns>
    public static async Task<int> RunAsync(ToolOptions options, SoundModemChannel channel, IdentificationNote? note, StampedLog log, TimeProvider time, CancellationToken stop)
    {
        // Someone is waiting at the radio: key as soon as the channel is free.
        channel.Csma.Persistence = 255;
        var morse = new OfdmFmStationHostOptions();
        double hz = DeviationTone.ToneHz(options.DeviationKhz);
        float gain = (float)Math.Pow(10, options.TransmitLevelDb / 20);
        bool toneStarted = false;
        try
        {
            // Every run: the tone has no in-band identification, and this goes first so that stopping the tone early cannot lose it.
            string call = MorseGenerator.IdText(options.Call, null);
            await SendAsync(channel, () => MorseGenerator.Real(call, morse.MorseToneHz, morse.MorseAmplitude, morse.MorseWordsPerMinute, channel.SampleRate), null, stop);
            log.Write($"Identified in Morse as {call}");
            note?.WriteMorse(time.GetUtcNow());

            await SendAsync(
                channel,
                () =>
                {
                    float[] tone = new TestTone([hz], DeviationTone.Amplitude * gain, channel.SampleRate, options.ToneSeconds).Render();
                    toneStarted = true;
                    log.Write($"Tone {hz.ToString("0", CultureInfo.InvariantCulture)} Hz for {options.ToneSeconds} s: raise the transmit level until the carrier disappears on a receiver, then stop. "
                        + $"That puts the modem's bursts at {options.DeviationKhz.ToString("0.0#", CultureInfo.InvariantCulture)} kHz peak deviation.");
                    return tone;
                },
                () => stop.IsCancellationRequested,
                stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (InvalidOperationException refused)
        {
            // A PTT that would not key has already been reported by the channel's PttFailed.
            if (!stop.IsCancellationRequested)
            {
                log.Write($"Not transmitted: {refused.Message}");
                return 1;
            }
        }

        log.Write(toneStarted ? "Tone stopped; PTT released" : "Stopped before the tone; PTT released");
        return toneStarted ? 0 : 1;
    }

    /// <summary>Queues one transmission of its own and waits until the channel has unkeyed after it, so that the release at the end of the run cannot cut it short.</summary>
    private static async Task SendAsync(SoundModemChannel channel, Func<float[]> render, Func<bool>? stopEarly, CancellationToken stop)
    {
        var unkeyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(bool transmitting)
        {
            if (!transmitting)
            {
                unkeyed.TrySetResult();
            }
        }

        channel.TransmittingChanged += Changed;
        try
        {
            await channel.EnqueueTransmit(
                txDelay =>
                {
                    float[] audio = render();
                    var keyed = new float[(channel.SampleRate * txDelay / 1000) + audio.Length];
                    audio.CopyTo(keyed, keyed.Length - audio.Length);
                    return keyed;
                },
                stopEarly: stopEarly,
                withdraw: stop).WaitAsync(stop);
            await unkeyed.Task.WaitAsync(stop);
        }
        finally
        {
            channel.TransmittingChanged -= Changed;
        }
    }
}
