using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

/// <summary>
/// Issue #999: the burst level (<c>pdn-ofdm --level</c>) scales the modem's bursts and nothing else. The Morse identification keeps its own level, so a station sending its data 60 dB down still identifies at a level anyone can read.
/// The Morse is a separate key-up from the burst, so each is checked where it is rendered.
/// </summary>
public class OfdmFmStationHostLevelTests
{
    private const int Rate = 48000;

    [Fact]
    public async Task The_burst_level_scales_the_burst_and_leaves_the_morse_identification_at_its_own_level()
    {
        await using var rig = new StationRig(cold: true, burstLevelDb: -60);
        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        float[] burst = new float[30000];
        Array.Fill(burst, 0.5f);
        int lead = 100 * Rate / 1000;

        float[] identified = rig.Host.RenderRequestForTests(new TransmitRequestEvent(102, burst, 0) { Identification = true }, 100);

        identified.Length.Should().Be(lead + burst.Length, "the identification request is the burst alone: no Morse tail");
        identified.AsSpan(0, lead).ToArray().Should().OnlyContain(x => x == 0f, "the lead-in is silence");
        identified.AsSpan(lead, burst.Length).ToArray().Should().OnlyContain(x => Math.Abs(x - 0.0005f) < 1e-7f, "the burst is 60 dB down: 0.5 becomes 0.0005");

        float[] morse = rig.Host.RenderMorseForTests(100);
        morse.AsSpan(lead).ToArray().Should().Equal(StationRig.ExpectedMorse(), "the Morse is at its own level, not scaled with the burst");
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
}
