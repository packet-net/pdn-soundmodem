using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

public class OccupancyLinesTests
{
    private static ChannelOccupancyShare Share(double busy, double own = 0, double others = 0, double unreadable = 0) => new(busy, own, others, unreadable);

    [Fact]
    public void A_minute_line_comes_at_the_end_of_each_whole_minute_and_not_before()
    {
        var lines = new OccupancyLines();

        lines.Add(10, Share(0.5)).Should().BeNull("the first whole minute has not ended");
        lines.Add(50, Share(0.5)).Should().BeNull();
        lines.Add(60, Share(0.4, 0.1, 0.2, 0.1)).Should().Be("Channel in the last minute: 40% busy, 10% own, 20% others, 10% unreadable");
        lines.Add(70, Share(0.4, 0.1, 0.2, 0.1)).Should().BeNull("that minute has been printed");
        lines.Add(120, Share(0.2, 0.1, 0.1, 0)).Should().Be("Channel in the last minute: 20% busy, 10% own, 10% others, 0% unreadable");
    }

    [Fact]
    public void The_whole_run_adds_the_whole_minutes_and_reads_the_part_minute_from_the_last_report()
    {
        var lines = new OccupancyLines();
        lines.Add(60, Share(0.5));
        lines.Add(120, Share(0.25));

        // Two whole minutes at their own reports: 30 s and 15 s busy. The last 30 s at the report at 150 s: 30 s busy. That is 75 s of 150.
        lines.Run(150, Share(1.0)).Should().Be("Channel over 2 min 30 s: 50% busy, 0% own, 0% others, 0% unreadable");
    }

    [Fact]
    public void A_run_under_a_minute_is_read_from_its_one_report()
    {
        var lines = new OccupancyLines();

        lines.Run(42, Share(0.5, 0.2, 0.2, 0.1)).Should().Be("Channel over 42 s: 50% busy, 20% own, 20% others, 10% unreadable");
    }

    [Fact]
    public void A_run_of_no_time_prints_nothing()
    {
        new OccupancyLines().Run(0, Share(0)).Should().BeNull();
    }

    [Fact]
    public void A_length_of_run_reads_as_a_person_says_it()
    {
        OccupancyLines.Duration(42).Should().Be("42 s");
        OccupancyLines.Duration(180).Should().Be("3 min");
        OccupancyLines.Duration(222).Should().Be("3 min 42 s");
    }
}
