using System.Globalization;
using M0LTE.OfdmFm;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The tool's line for one sender's key-up leads, as the station measured them.</summary>
internal static class KeyUpLines
{
    /// <summary>
    /// One line: how many bursts were measured, the middle lead and the range, and how many could not be measured. A sender with nothing measured still gets a line, because a run where every lead went unmeasured is
    /// itself the news.
    /// </summary>
    public static string Summary(SenderKeyUp lead, string name)
    {
        string counts = lead.Measured == 0
            ? "0 measured"
            : $"{lead.Measured} measured, {Ms(lead.MedianMilliseconds)} ms median, {Ms(lead.MinimumMilliseconds)} to {Ms(lead.MaximumMilliseconds)} ms";
        return lead.Unmeasured == 0
            ? $"Key-up leads from {name}: {counts}"
            : $"Key-up leads from {name}: {counts}; {lead.Unmeasured} not measured";
    }

    private static string Ms(double milliseconds) => milliseconds.ToString("F0", CultureInfo.InvariantCulture);
}
