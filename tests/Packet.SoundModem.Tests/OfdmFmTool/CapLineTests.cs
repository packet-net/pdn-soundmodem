using AwesomeAssertions;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>The cap's one operator line: the figure, that it is unverified at startup, and the deviation its limits assume until calibration.</summary>
public class CapLineTests
{
    [Fact]
    public void The_line_says_the_cap_and_that_its_limits_are_unverified_until_calibration()
    {
        CapLine.Describe(11).Should().Be(
            "Occupied bandwidth cap 11 kHz, unverified: its limits assume 5.85 kHz peak deviation at full scale until calibration measures the transmitter");
    }

    [Fact]
    public void A_figure_with_a_fraction_is_shown_to_two_places_without_trailing_zeroes()
    {
        CapLine.Describe(16).Should().StartWith("Occupied bandwidth cap 16 kHz,");
        CapLine.Describe(10.5).Should().StartWith("Occupied bandwidth cap 10.5 kHz,");
    }
}
