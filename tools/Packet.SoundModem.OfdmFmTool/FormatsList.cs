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
        (int low2k, int high2k) = Fitting(2000);
        (int low3k, int high3k) = Fitting(3000);
        yield return $"A 2 kHz band (top 2 kHz or lower) takes formats {low2k} to {high2k}.";
        yield return $"A 3 kHz band (top 3 kHz or lower) takes formats {low3k} to {high3k}.";
    }

    private static (int Low, int High) Fitting(double topHz)
    {
        int low = int.MaxValue;
        int high = -1;
        for (int n = 0; n < StandardFormats.Count; n++)
        {
            if (StandardFormats.Describe(n).TopHz <= topHz)
            {
                low = Math.Min(low, n);
                high = Math.Max(high, n);
            }
        }

        return (low, high);
    }
}
