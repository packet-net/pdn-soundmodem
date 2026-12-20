using System.Globalization;
using Packet.ModemHost;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The tool's one live status line for a known neighbour.</summary>
internal static class StatusLines
{
    public static string Format(
        string name,
        LinkStateEvent? link,
        double? backRateBitsPerSecond,
        int? backFormat,
        double? signalDb,
        double? leadInMilliseconds,
        int decoded,
        int failed)
    {
        var parts = new List<string>();
        if (link is { Located: true } known)
        {
            if (known.RateBitsPerSecond is double outRate)
            {
                string outPart = $"out {Rate(outRate)} kbit/s";
                if (known.Format is int outFormat)
                {
                    outPart += $" (format {outFormat})";
                }

                parts.Add(outPart);
            }

            double? back = known.RecommendedRateBitsPerSecond ?? backRateBitsPerSecond;
            if (back is double backRate)
            {
                string backPart = $"back {Rate(backRate)} kbit/s";
                if (backFormat is int recommendedFormat)
                {
                    backPart += $" (format {recommendedFormat})";
                }

                parts.Add(backPart);
            }
        }
        else if (backRateBitsPerSecond is double backRate)
        {
            parts.Add($"back {Rate(backRate)} kbit/s");
        }

        if (signalDb is double signal && double.IsFinite(signal))
        {
            parts.Add($"signal {Math.Round(signal).ToString("0", CultureInfo.InvariantCulture)} dB");
        }

        if (leadInMilliseconds is double lead && double.IsFinite(lead))
        {
            parts.Add($"lead-in {lead.ToString("F0", CultureInfo.InvariantCulture)} ms");
        }

        parts.Add($"{decoded} decoded, {failed} failed in the last 10 s");
        return $"Neighbour {name}: {string.Join(", ", parts)}";
    }

    private static string Rate(double bitsPerSecond) => PingSummary.Rate(bitsPerSecond);
}
