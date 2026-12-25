using System.Globalization;
using M0LTE.OfdmFm;
using Packet.ModemHost;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The tool's one live status line for a known neighbour.</summary>
internal static class StatusLines
{
    public static string Format(
        string name,
        LinkStateEvent? link,
        double? signalDb,
        double? leadInMilliseconds,
        int? heldFormat,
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

            if (known.RecommendedRateBitsPerSecond is double backRate)
            {
                string backPart = $"back {Rate(backRate)} kbit/s";
                if (BackFormat(known) is int backFormat)
                {
                    backPart += $" (format {backFormat})";
                }

                parts.Add(backPart);
            }
        }

        if (heldFormat is int held)
        {
            parts.Add($"held to format {held}");
        }

        if (signalDb is double signal && double.IsFinite(signal))
        {
            parts.Add($"signal {Math.Round(signal).ToString("0", CultureInfo.InvariantCulture)} dB");
        }

        if (leadInMilliseconds is double lead && double.IsFinite(lead))
        {
            parts.Add($"key-up lead {lead.ToString("F0", CultureInfo.InvariantCulture)} ms");
        }

        parts.Add($"{decoded} decoded, {failed} failed in the last 10 s");
        return $"Neighbour {name}: {string.Join(", ", parts)}";
    }

    /// <summary>Reads a Detail trace's measured line: the neighbour's name, the held format if the line says it is held, and whether it is a failed burst's opening-only line.</summary>
    public static bool TryReadMeasured(string text, out string name, out int? heldFormat, out bool openingOnly)
    {
        name = "";
        heldFormat = null;
        openingOnly = false;
        if (!text.StartsWith("Measured ", StringComparison.Ordinal))
        {
            return false;
        }

        int colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 9)
        {
            return false;
        }

        name = text[9..colon];
        const string openingSuffix = " from the opening only";
        if (name.EndsWith(openingSuffix, StringComparison.Ordinal))
        {
            name = name[..^openingSuffix.Length];
            openingOnly = true;
        }

        int holdAt = text.IndexOf("held to format ", colon, StringComparison.Ordinal);
        if (holdAt < 0)
        {
            return true;
        }

        int from = holdAt + 15;
        int end = from;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        if (int.TryParse(text.AsSpan(from, end - from), NumberStyles.None, CultureInfo.InvariantCulture, out int format)
            && format is >= 0 and < StandardFormats.Count)
        {
            heldFormat = format;
        }

        return true;
    }

    /// <summary>Applies one Detail trace line to a neighbour's held formats: a held format is kept, and only a decoded burst's measured line without one clears it.</summary>
    public static void ApplyMeasuredHold(Dictionary<string, int> holds, string text)
    {
        if (!TryReadMeasured(text, out string name, out int? heldFormat, out bool openingOnly))
        {
            return;
        }

        if (heldFormat is int format)
        {
            holds[name] = format;
        }
        else if (!openingOnly)
        {
            holds.Remove(name);
        }
    }

    /// <summary>The format whose rate and edges the link state gives for the rate back, or null when no single format matches.</summary>
    public static int? BackFormat(LinkStateEvent? link)
    {
        if (link is not { Located: true } known || known.RecommendedRateBitsPerSecond is not double bitsPerSecond || known.Format is not int outFormat)
        {
            return null;
        }

        double kbit = bitsPerSecond / 1000.0;
        FormatSpec outSpec = StandardFormats.Describe(outFormat);
        int? sameEdges = null;
        for (int format = 0; format < StandardFormats.Count; format++)
        {
            FormatSpec spec = StandardFormats.Describe(format);
            if (spec.Low == outSpec.Low && spec.Top == outSpec.Top && Math.Abs(StandardFormats.Rate(format) - kbit) <= 1e-6)
            {
                if (sameEdges is not null)
                {
                    return null;
                }

                sameEdges = format;
            }
        }

        if (sameEdges is not null)
        {
            return sameEdges;
        }

        int? overall = null;
        for (int format = 0; format < StandardFormats.Count; format++)
        {
            if (Math.Abs(StandardFormats.Rate(format) - kbit) <= 1e-6)
            {
                if (overall is not null)
                {
                    return null;
                }

                overall = format;
            }
        }

        return overall;
    }

    private static string Rate(double bitsPerSecond) => PingSummary.Rate(bitsPerSecond);
}
