using System.Globalization;
using M0LTE.OfdmFm;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// The standard formats in ladder order, slowest first, with the low edge and top in kHz, rate and the airtime a datagram of a given size takes at each: the numbers to pick a rung by hand.
/// The airtime is the burst plus the channel's 20 ms tail, for a datagram to an address the station has not located (to everyone with a For item), which is how a one-way run sends it.
/// </summary>
internal static class FormatsList
{
    /// <summary>The largest payload size the listing will work out, in bytes.</summary>
    public const int MaxSize = 4000;

    private const int TailSamples = 960;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static IEnumerable<string> Text(int size)
    {
        yield return $"One {size} byte datagram to an address not located (to everyone with a For item): lead-in, opening and the 20 ms tail included. Slowest first.";
        yield return "format  low kHz  top kHz  kbit/s  airtime s";

        var order = new List<(int Number, double Rate)>(StandardFormats.Count);
        for (int n = 0; n < StandardFormats.Count; n++)
        {
            order.Add((n, StandardFormats.Rate(n)));
        }

        order.Sort((x, y) =>
        {
            int byRate = x.Rate.CompareTo(y.Rate);
            return byRate != 0 ? byRate : x.Number.CompareTo(y.Number);
        });

        int load = PayloadCodec.AddressBlockSize(1, forKey: true) + 2 + size;
        foreach ((int number, double rate) in order)
        {
            FormatSpec spec = StandardFormats.Describe(number);
            string airtime = PayloadCodec.SymbolsFor(number, load) is int symbols
                ? ((new BurstRenderer().SamplesFor(number, symbols) + TailSamples) / (double)BurstRenderer.SampleRate).ToString("0.00", Inv)
                : "-";
            yield return $"{number,6}  {spec.LowHz / 1000.0,7:0.###}  {spec.TopHz / 1000.0,7:0.###}  {rate,7:0.###}  {airtime,9}";
        }

        yield return "";
        foreach ((double widthHz, string name) in new[] { (2000.0, "2 kHz"), (3000.0, "3 kHz") })
        {
            int count = 0;
            double widestTopHz = 0;
            for (int n = 0; n < StandardFormats.Count; n++)
            {
                if (Fits(n, widthHz))
                {
                    count++;
                    widestTopHz = Math.Max(widestTopHz, StandardFormats.Describe(n).TopHz);
                }
            }

            yield return $"A {name} band (width {name} or less): {count} formats, widest top {(widestTopHz / 1000.0).ToString("0.###", Inv)} kHz.";
        }
    }

    /// <summary>Whether format <paramref name="format"/> occupies a width no more than <paramref name="widthHz"/>: its nominal top less its first tone.</summary>
    internal static bool Fits(int format, double widthHz)
    {
        FormatSpec spec = StandardFormats.Describe(format);
        return spec.TopHz - spec.LowHz <= widthHz;
    }
}
