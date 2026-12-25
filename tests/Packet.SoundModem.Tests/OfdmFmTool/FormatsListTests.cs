using System.Globalization;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// The formats listing: one row for every standard format, in ladder order, with the low edge and top in kHz, the airtime for the size asked and the two band answers at the end.
/// </summary>
public class FormatsListTests
{
    private sealed record Row(int Number, double LowKhz, double TopKhz, double Rate, string Airtime);

    private static Row[] Rows(int size) =>
        [.. FormatsList.Text(size)
            .Where(line => line.StartsWith("  ", StringComparison.Ordinal) && line.TrimStart().Length > 0 && char.IsDigit(line.TrimStart()[0]))
            .Select(line =>
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return new Row(
                    int.Parse(parts[0], CultureInfo.InvariantCulture),
                    double.Parse(parts[1], CultureInfo.InvariantCulture),
                    double.Parse(parts[2], CultureInfo.InvariantCulture),
                    double.Parse(parts[3], CultureInfo.InvariantCulture),
                    parts[4]);
            })];

    [Fact]
    public void Every_standard_format_appears_once_in_ladder_order()
    {
        Row[] rows = Rows(32);
        rows.Should().HaveCount(StandardFormats.Count);
        rows.Select(r => r.Number).Should().OnlyHaveUniqueItems().And.BeSubsetOf(Enumerable.Range(0, StandardFormats.Count));
        rows.Select(r => r.Rate).Should().BeInAscendingOrder();
    }

    [Fact]
    public void The_first_row_is_the_slowest_format_and_the_last_the_fastest()
    {
        Row[] rows = Rows(32);
        int slowest = Enumerable.Range(0, StandardFormats.Count).MinBy(StandardFormats.Rate);
        int fastest = Enumerable.Range(0, StandardFormats.Count).MaxBy(StandardFormats.Rate);
        rows[0].Number.Should().Be(slowest);
        rows[^1].Number.Should().Be(fastest);
        rows[0].Rate.Should().BeApproximately(StandardFormats.Rate(slowest), 0.0005);
    }

    [Fact]
    public void The_edge_columns_are_in_khz()
    {
        Row[] rows = Rows(32);
        rows.Should().OnlyContain(r =>
            Math.Abs(r.LowKhz - (StandardFormats.Describe(r.Number).LowHz / 1000.0)) <= 0.001
            && Math.Abs(r.TopKhz - (StandardFormats.Describe(r.Number).TopHz / 1000.0)) <= 0.001);
    }

    [Fact]
    public void The_fit_answers_match_the_library_top_edge_for_every_format()
    {
        string[] text = [.. FormatsList.Text(32)];
        foreach ((double widthHz, string name) in new[] { (2000.0, "2 kHz"), (3000.0, "3 kHz") })
        {
            int count = 0;
            double widestTopHz = 0;
            for (int n = 0; n < StandardFormats.Count; n++)
            {
                FormatSpec spec = StandardFormats.Describe(n);
                bool fits = spec.TopHz <= widthHz;
                FormatsList.Fits(n, widthHz).Should().Be(fits, $"format {n} has top {spec.TopHz} Hz");
                if (fits)
                {
                    count++;
                    widestTopHz = Math.Max(widestTopHz, spec.TopHz);
                }
            }

            string widest = (widestTopHz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            text.Should().Contain($"A {name} band (top {name} or less): {count} formats, widest top {widest} kHz.");
        }

        FormatsList.Fits(512, 2000).Should().BeFalse("format 512 has an 8 kHz top");
        FormatsList.Fits(512, 3000).Should().BeFalse("format 512 has an 8 kHz top");
        FormatsList.Fits(StandardFormats.Number(3, 10, 0), 2000).Should().BeFalse("a 2.25 kHz top is above the 2 kHz band whatever its low edge");
        text.Should().NotContain("takes formats");
    }

    [Fact]
    public void The_airtime_column_gives_seconds_that_grow_with_the_payload_and_a_dash_where_the_payload_does_not_fit()
    {
        Row[] small = Rows(32);
        Row[] large = Rows(4000);
        small.Should().OnlyContain(r => r.Airtime != "-", "32 bytes fit every standard format in one burst");

        // The first row is the slowest format: 32 bytes take longer there than at the fastest.
        double slow = double.Parse(small[0].Airtime, CultureInfo.InvariantCulture);
        double fast = double.Parse(small[^1].Airtime, CultureInfo.InvariantCulture);
        slow.Should().BeGreaterThan(fast);

        // A row's airtime is the renderer's burst, lead-in included, plus the channel's 20 ms tail.
        int load = PayloadCodec.AddressBlockSize(1, forKey: true) + 2 + 32;
        int symbols = PayloadCodec.SymbolsFor(small[0].Number, load)!.Value;
        double expected = (new BurstRenderer().SamplesFor(small[0].Number, symbols) + 960) / 48000.0;
        slow.Should().BeApproximately(expected, 0.005);

        // 4000 bytes do not fit the narrow, slow formats in one burst, so those rows carry a dash.
        large.Should().Contain(r => r.Airtime == "-");
        large.Should().Contain(r => r.Airtime != "-");
    }

    [Fact]
    public void The_size_is_named_in_the_first_line()
    {
        string[] text = [.. FormatsList.Text(64)];
        text[0].Should().Be("One 64 byte datagram to an address not located (to everyone with a For item): lead-in, opening and the 20 ms tail included. Slowest first.");
    }
}
