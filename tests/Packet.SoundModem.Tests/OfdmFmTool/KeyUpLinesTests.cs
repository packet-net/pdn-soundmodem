using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

public class KeyUpLinesTests
{
    [Fact]
    public void A_sender_with_measured_leads_gets_the_count_the_median_and_the_range()
    {
        KeyUpLines.Summary(new SenderKeyUp(0x1234, 24, 0, 78, 88, 96), "G4ABC-1")
            .Should().Be("Key-up leads from G4ABC-1: 24 measured, 88 ms median, 78 to 96 ms");
    }

    [Fact]
    public void Unmeasured_bursts_are_named_and_a_negative_lead_shows_as_one()
    {
        KeyUpLines.Summary(new SenderKeyUp(0x1234, 3, 2, -20, 68, 88), "M0XYZ-1")
            .Should().Be("Key-up leads from M0XYZ-1: 3 measured, 68 ms median, -20 to 88 ms; 2 not measured");
    }

    [Fact]
    public void A_sender_with_nothing_measured_still_gets_a_line()
    {
        KeyUpLines.Summary(new SenderKeyUp(0, 0, 4, 0, 0, 0), "a station not yet named")
            .Should().Be("Key-up leads from a station not yet named: 0 measured; 4 not measured");
    }
}
