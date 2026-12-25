using AwesomeAssertions;
using M0LTE.Dsp;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Ota;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

/// <summary>
/// The burst level (<c>pdn-ofdm --level</c>) scales everything the station sends, the Morse identification included.
/// </summary>
/// <remarks>
/// Until 24 December 2026 these tests pinned the opposite (#999, #1000): the Morse kept its own level, so that it could be read however far the data was turned down. The owner reversed that under #1116: where the
/// level was used to set the deviation, a Morse at its own level went out wider than the bursts and risked distortion. What keeps the Morse audible now is the lowest level the tool takes, -30 dB.
/// </remarks>
public class OfdmFmStationHostLevelTests
{
    private const int Rate = 48000;

    [Theory]
    [InlineData(-6)]
    [InlineData(-30)]
    public async Task The_burst_level_scales_the_burst_and_the_morse_identification_alike(double levelDb)
    {
        await using var rig = new StationRig(cold: true, burstLevelDb: levelDb);
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        double gain = Math.Pow(10, levelDb / 20);
        float[] burst = new float[30000];
        Array.Fill(burst, 0.5f);
        int lead = 100 * Rate / 1000;

        float[] identified = rig.Host.RenderRequestForTests(new TransmitRequestEvent(102, burst, 0) { Identification = true }, 100);

        identified.Length.Should().Be(lead + burst.Length, "the identification request is the burst alone: no Morse tail");
        identified.AsSpan(0, lead).ToArray().Should().OnlyContain(x => x == 0f, "the lead-in is silence");
        identified.AsSpan(lead, burst.Length).ToArray().Should().OnlyContain(x => Math.Abs(x - (0.5 * gain)) < 1e-7);

        float[] morse = rig.Host.RenderMorseForTests(100).AsSpan(lead).ToArray();
        float[] unscaled = StationRig.ExpectedMorse();
        morse.Length.Should().Be(unscaled.Length);
        Enumerable.Range(0, morse.Length).Max(i => Math.Abs(morse[i] - (unscaled[i] * gain))).Should().BeLessThan(1e-6);
    }

    [Fact]
    public async Task A_burst_without_a_level_is_sent_as_the_modem_rendered_it()
    {
        await using var rig = new StationRig(cold: true);
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        float[] burst = new float[4000];
        Array.Fill(burst, 0.5f);

        float[] rendered = rig.Host.RenderRequestForTests(new TransmitRequestEvent(101, burst, 0) { Identification = false }, 0);

        rendered.Should().Equal(burst);
    }

    /// <summary>
    /// Issue #1116: on the air, the Morse peaks below the bursts sent with it, which are held to 0.95 before the level, at every level the tool takes and under the bandwidth caps the guide gives.
    /// </summary>
    [Theory]
    [InlineData(0.4, null)]
    [InlineData(0, null)]
    [InlineData(-3, null)]
    [InlineData(-6, null)]
    [InlineData(-12, null)]
    [InlineData(-30, null)]
    [InlineData(0, 11.0)]
    [InlineData(0, 16.0)]
    public async Task The_morse_identification_never_peaks_above_the_bursts(double levelDb, double? capKhz)
    {
        await using var rig = new StationRig(cold: true, burstLevelDb: levelDb, occupiedBandwidthKhz: capKhz);
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        rig.StartTransmitter();
        rig.Host.Send(new byte[40], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1 && rig.MorseSent.Length >= 1, "the identification, its Morse and the datagram to go");
        await rig.IdleAsync();
        double gain = Math.Pow(10, levelDb / 20);

        // The three keyups in the order they went: the identification burst, the Morse, the datagram.
        double[] peaks = [.. rig.Air.Keyups.Select(k => (double)k.Audio.Max(Math.Abs))];
        double expectedMorse = Math.Min(0.8, Math.Pow(10, rig.Host.StationForTests.LoudestToneDbfs(1500) / 20));

        peaks.Should().HaveCount(3);
        peaks[1].Should().BeApproximately(expectedMorse * gain, 1e-4);
        foreach (double burst in new[] { peaks[0], peaks[2] })
        {
            burst.Should().BeGreaterThan(peaks[1], "a burst must be the louder").And.BeLessThanOrEqualTo((0.95 * gain) + 1e-4);
        }
    }

    [Fact]
    public async Task With_no_cap_the_morse_is_bit_identical_to_before()
    {
        await using var rig = new StationRig(cold: true);
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);

        rig.Host.RenderMorseForTests(0).Should().Equal(StationRig.ExpectedMorse());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-6)]
    public async Task An_11_kHz_cap_holds_the_morse_about_4_1_dB_below_full_scale(double levelDb)
    {
        await using var rig = new StationRig(cold: true, burstLevelDb: levelDb, occupiedBandwidthKhz: 11);
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        rig.StartTransmitter();
        rig.Host.Send(new byte[40], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1 && rig.MorseSent.Length >= 1, "the identification, its Morse and the datagram to go");
        await rig.IdleAsync();
        double gain = Math.Pow(10, levelDb / 20);
        double allowedDb = rig.Host.StationForTests.LoudestToneDbfs(1500);

        double[] peaks = [.. rig.Air.Keyups.Select(k => (double)k.Audio.Max(Math.Abs))];

        allowedDb.Should().BeApproximately(-4.1, 0.1);
        peaks.Should().HaveCount(3);
        peaks[1].Should().BeApproximately(Math.Pow(10, allowedDb / 20) * gain, 1e-4);
        peaks[1].Should().BeLessThanOrEqualTo((0.8 * gain) + 1e-6, "never above the uncapped level");
    }

    [Fact]
    public async Task Changing_the_cap_while_the_morse_waits_for_the_channel_changes_its_level()
    {
        var radio = new FakeRadio();
        radio.Set(false);
        await using var rig = new StationRig(cold: true, radio: radio);
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        rig.StartTransmitter();
        var identEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ended = 0;
        rig.Channel.KeyupEnded += () =>
        {
            if (Interlocked.Increment(ref ended) == 1)
            {
                identEnded.TrySetResult();
            }
        };
        rig.Air.OnUnkey = () => radio.Set(true);
        rig.Host.Send(new byte[40], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);

        await rig.FeedUntilAsync(identEnded.Task, "the identification keyup to end");
        rig.Channel.TransmitQueued.Should().BeTrue("the Morse is queued behind the carrier");
        rig.Host.StationForTests.OccupiedBandwidthKhz = 11;
        rig.Air.OnUnkey = null;
        radio.Set(false);
        rig.NoteRadioChanged();

        await rig.Clock.RunUntilAsync(rig.PumpAsync(() => rig.MorseSent.Length >= 1 && rig.Transmitted.Length >= 1, "the Morse and the datagram to go once the channel clears"));
        await rig.IdleAsync();

        double[] peaks = [.. rig.Air.Keyups.Select(k => (double)k.Audio.Max(Math.Abs))];
        double capped = Math.Pow(10, rig.Host.StationForTests.LoudestToneDbfs(1500) / 20);
        peaks.Should().HaveCountGreaterThanOrEqualTo(2);
        peaks[1].Should().BeApproximately(capped, 1e-4, "the Morse is scaled when handed to the output, after the cap changed");
    }

    [Fact]
    public async Task Changing_the_cap_between_two_identifications_changes_the_second_morse_level()
    {
        await using var rig = new StationRig(cold: true, identificationInterval: TimeSpan.FromSeconds(10), morseInterval: TimeSpan.FromSeconds(10));
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        rig.StartTransmitter();
        rig.Host.Send(new byte[40], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1 && rig.MorseSent.Length >= 1, "the first identification and its Morse");
        await rig.IdleAsync();

        rig.Host.StationForTests.OccupiedBandwidthKhz = 11;
        long afterFirst = rig.Host.SampleCount;
        await rig.FeedToCountAsync(afterFirst + (11L * Rate));
        rig.Host.Send(new byte[40], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(2)).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 2 && rig.MorseSent.Length >= 2, "the second identification and its Morse");
        await rig.IdleAsync();

        double[] peaks = [.. rig.Air.Keyups.Select(k => (double)k.Audio.Max(Math.Abs))];
        double capped = Math.Pow(10, rig.Host.StationForTests.LoudestToneDbfs(1500) / 20);

        peaks.Should().HaveCount(6, "two identifications, two Morse and two datagrams");
        peaks[1].Should().BeApproximately(0.8, 1e-4, "the first Morse is uncapped");
        peaks[4].Should().BeApproximately(capped, 1e-4, "the second Morse follows the cap set between them");
        peaks[4].Should().BeLessThan(peaks[1]);
    }

    /// <summary>
    /// The occupied bandwidth (99 percent of the power) of the uncapped Morse on an FM carrier, from a software modulator with flat audio. The host holds the Morse to a cap through the library's LoudestToneDbfs.
    /// It moves in steps, a pair of 1.5 kHz sidebands at a time.
    /// </summary>
    /// <param name="fullScaleKhz">The peak deviation of full-scale audio: 5.85 is what the modem library assumes of a radio nobody has set; 2.5 / 0.95 and 5 / 0.95 are one set so that the bursts peak at 2.5 or 5 kHz.</param>
    [Theory]
    [InlineData(5.85, 0.4, 12)]
    [InlineData(5.85, 0, 12)]
    [InlineData(5.85, -3, 9)]
    [InlineData(5.85, -6, 6)]
    [InlineData(5.85, -12, 3)]
    [InlineData(5.85, -30, 0)]
    [InlineData(2.5 / 0.95, 0, 6)]
    [InlineData(5 / 0.95, 0, 12)]
    public async Task The_morse_identifications_occupied_bandwidth_is_known(double fullScaleKhz, double levelDb, double widthKhz)
    {
        await using var rig = new StationRig(cold: true, burstLevelDb: levelDb);
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);

        float[] iq = new FmModulator(new FmModulatorOptions { InputRate = Rate, OutputRate = Rate, PeakDeviationHz = fullScaleKhz * 1000 }).Modulate(rig.Host.RenderMorseForTests(0));

        OccupiedKhz(iq).Should().BeApproximately(widthKhz, 0.1);
    }

    /// <summary>The width that leaves half a percent of the power on each side, over the whole of <paramref name="iq"/>.</summary>
    private static double OccupiedKhz(float[] iq)
    {
        const int Size = 16384;
        var power = new double[Size];
        var re = new float[Size];
        var im = new float[Size];
        for (int at = 0; at + Size <= iq.Length / 2; at += Size / 2)
        {
            for (int k = 0; k < Size; k++)
            {
                double window = 0.5 - (0.5 * Math.Cos(2 * Math.PI * k / Size));
                re[k] = (float)(iq[2 * (at + k)] * window);
                im[k] = (float)(iq[(2 * (at + k)) + 1] * window);
            }

            Fft.Forward(re, im);
            for (int k = 0; k < Size; k++)
            {
                // Lowest frequency first.
                power[(k + (Size / 2)) % Size] += ((double)re[k] * re[k]) + ((double)im[k] * im[k]);
            }
        }

        double half = power.Sum() * 0.005;
        int low = 0;
        for (double sum = power[0]; sum < half; sum += power[low])
        {
            low++;
        }

        int high = Size - 1;
        for (double sum = power[high]; sum < half; sum += power[high])
        {
            high--;
        }

        return (high - low) * (Rate / 1000.0) / Size;
    }
}
