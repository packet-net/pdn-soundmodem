using System.Globalization;
using Packet.SoundModem.Audio;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Ident;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The arithmetic of <c>pdn-ofdm tone</c>: which tone's carrier null falls where the modem's bursts peak at a target deviation.</summary>
internal static class DeviationTone
{
    /// <summary>
    /// The target for 12.5 kHz spacing, kHz: 2.5, the usual maximum there. A radio that limits at 2.5 kHz in its narrow setting can never reach a null placed above it, and the user would
    /// wind the level up into clipped bursts looking for one.
    /// </summary>
    public const double Deviation12Khz5 = 2.5;

    /// <summary>The target for 25 kHz spacing, kHz.</summary>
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
/// <c>pdn-ofdm tone</c>: the callsign in Morse when one is due, then one steady tone, each a keyup of its own through the channel's transmitter. There is no station host, so nothing else is queued.
/// </summary>
/// <remarks>After a PTT or audio failure nothing further is keyed.</remarks>
internal static class ToneCommand
{
    public const int DefaultSeconds = 20;

    /// <summary>The most <c>--seconds</c> takes: the tone, the channel's TXDELAY and its tail must end inside <see cref="Transmitter.KeyUpLimit"/>.</summary>
    public const int MaxSeconds = 25;

    /// <returns>0 when the tone went on the air, whether it ran out or was stopped, and the PTT was released; otherwise 1.</returns>
    /// <param name="carrier">The radio's carrier indication, or null for none.</param>
    /// <param name="afterIdentification">A test's hook, run between the two keyups.</param>
    /// <param name="adjuster">The arrow keys and status line while the tone is on the air, or null away from a terminal.</param>
    public static async Task<int> RunAsync(
        ToolOptions options, SoundModemChannel channel, Transmitter transmitter, IChannelBusySource? carrier, IdentificationNote? note, StampedLog log, TimeProvider time,
        CancellationToken stop, Action<Transmitter>? afterIdentification = null, ToneAdjuster? adjuster = null)
    {
        // Key as soon as the channel is clear. With no modem on the channel, only a carrier the radio has reported can say it is not.
        channel.Csma.Persistence = 255;
        var morse = new OfdmFmStationHostOptions();
        double hz = DeviationTone.ToneHz(options.DeviationKhz);
        double gain = Math.Pow(10, options.TransmitLevelDb / 20);
        string tone = $"{hz.ToString("0", CultureInfo.InvariantCulture)} Hz";
        string deviation = $"{options.DeviationKhz.ToString("0.0#", CultureInfo.InvariantCulture)} kHz";
        string call = MorseGenerator.IdText(options.Call, null);

        // In Morse unless one has gone from this callsign and device within the identification interval. It goes first, so that stopping the tone early cannot lose it.
        bool identify = !(note?.ReadMorse() is { } last && time.GetUtcNow() - last <= OfdmFmStationHostOptions.DefaultIdentificationInterval);
        string what = (identify ? $"{call} in Morse, then " : "") + $"{tone} for {options.ToneSeconds} s. Ctrl-C stops.";
        log.Write((options.Carrier is null ? null : carrier?.Busy) switch
        {
            true => $"Waiting for a clear channel, then {what}",
            false => $"Channel clear, transmitting: {what}",
            null when options.Carrier is not null => $"Carrier state unknown, transmitting without listening first: {what}",
            null => $"Transmitting without listening first: {what}",
        });

        adjuster?.Discard();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool toneStarted = false;
        Exception? failure = null;
        try
        {
            if (identify)
            {
                await SendAsync(channel, () => MorseGenerator.Real(call, morse.MorseToneHz, morse.MorseAmplitude * gain, morse.MorseWordsPerMinute, channel.SampleRate), null, stop);
                if (!transmitter.Failed)
                {
                    log.Write($"Identified in Morse as {call}");
                    note?.WriteMorse(time.GetUtcNow());
                }
            }

            if (!transmitter.Failed)
            {
                afterIdentification?.Invoke(transmitter);
                Task sent = SendAsync(
                    channel,
                    () =>
                    {
                        float[] audio = new TestTone([hz], DeviationTone.Amplitude * gain, channel.SampleRate, options.ToneSeconds).Render();
                        toneStarted = true;
                        log.Write($"Tone {tone} for {options.ToneSeconds} s. Watch the carrier on an SDR waterfall or through a narrow CW filter.");
                        log.Write($"Raise the radio or sound card level from low until the carrier first vanishes: the modem's bursts then peak at {deviation}.");
                        if (adjuster is not null)
                        {
                            log.Write(adjuster.Level.Hint);
                        }

                        started.TrySetResult();
                        return audio;
                    },
                    () => stop.IsCancellationRequested,
                    stop);
                if (adjuster is not null)
                {
                    await adjuster.RunAsync(started.Task, sent, options.ToneSeconds, log.Write, stop);
                }

                await sent;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (InvalidOperationException e) when (e.Message == ReleasablePtt.Refusal)
        {
            // The PTT was released, by a stop, before this keyup: a stop like any other, whether or not its token has been cancelled yet.
        }
        catch (Exception e)
        {
            failure = e;
        }

        // Released here, so that what is printed about it is known. A release that fails has said so itself.
        bool released = transmitter.Release();
        if (transmitter.AudioFailure is { } audioFailure)
        {
            failure = audioFailure;
        }

        if (transmitter.PttFailed)
        {
            // Already said: the channel's line for a keyup, the transmitter's for a release.
            SayLevel();
            return 1;
        }

        if (failure is not null)
        {
            log.Write($"Transmit failed: {failure.Message}" + (released ? "; PTT released" : ""));
            SayLevel();
            return 1;
        }

        if (released)
        {
            log.Write(toneStarted ? "Tone stopped; PTT released" : "Stopped before the tone; PTT released");
        }

        SayLevel();
        return released && toneStarted ? 0 : 1;

        // Where the arrows left the level, however the tone ended.
        void SayLevel()
        {
            if (adjuster is null || !toneStarted)
            {
                return;
            }

            try
            {
                log.Write(adjuster.Level.Final());
            }
            catch (EntryPointNotFoundException e)
            {
                log.Write($"Level unreadable: {e.Message}");
            }
        }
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
