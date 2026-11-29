using System.Globalization;
using M0LTE.OfdmFm;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// The channel occupancy the tool prints: a line for each whole minute of the station's clock, and the whole run at the end.
/// </summary>
/// <remarks>
/// The station reports the last minute every ten seconds. A whole minute is read from the report that lands on its end, so the minute from 60 s to 120 s is the report at 120 s. The run's figures are those
/// whole minutes added up, plus the part minute to the end: the last report, which covers the minute before the end, is used for it. Nothing here reads a clock of its own; every time comes from a report.
/// </remarks>
internal sealed class OccupancyLines
{
    private readonly Lock _gate = new();
    private long _minutes;
    private double _busy;
    private double _own;
    private double _others;
    private double _unreadable;

    /// <summary>
    /// Takes one of the station's reports and returns the line for a whole minute that has just ended, or null when none did.
    /// </summary>
    public string? Add(double atSeconds, ChannelOccupancyShare lastMinute)
    {
        lock (_gate)
        {
            long minute = (long)(atSeconds / 60.0);
            if (minute <= _minutes)
            {
                return null;
            }

            // Reports are ten seconds apart, so the first one after a whole minute is that minute's own report, not one from inside it.
            _minutes = minute;
            _busy += 60 * lastMinute.Busy;
            _own += 60 * lastMinute.Own;
            _others += 60 * lastMinute.OthersRead;
            _unreadable += 60 * lastMinute.Unreadable;
            return "Channel in the last minute: " + Text(lastMinute.Busy, lastMinute.Own, lastMinute.OthersRead, lastMinute.Unreadable);
        }
    }

    /// <summary>The line for the whole run, from the station's figures at its end, or null when no time has passed.</summary>
    public string? Run(double atSeconds, ChannelOccupancyShare lastMinute)
    {
        lock (_gate)
        {
            if (atSeconds <= 0)
            {
                return null;
            }

            double part = atSeconds - (60 * _minutes);
            double busy = _busy + (part * lastMinute.Busy);
            double own = _own + (part * lastMinute.Own);
            double others = _others + (part * lastMinute.OthersRead);
            double unreadable = _unreadable + (part * lastMinute.Unreadable);
            return $"Channel over {Duration(atSeconds)}: {Text(busy / atSeconds, own / atSeconds, others / atSeconds, unreadable / atSeconds)}";
        }
    }

    private static string Text(double busy, double own, double others, double unreadable) =>
        $"{Percent(busy)}% busy, {Percent(own)}% own, {Percent(others)}% others, {Percent(unreadable)}% unreadable";

    private static string Percent(double share) => (share * 100).ToString("F0", CultureInfo.InvariantCulture);

    /// <summary>A length of run as a person reads it: 42 s, 3 min, 3 min 42 s.</summary>
    public static string Duration(double seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);
        int minutes = (int)span.TotalMinutes;
        if (minutes == 0)
        {
            return $"{span.Seconds} s";
        }

        return span.Seconds == 0 ? $"{minutes} min" : $"{minutes} min {span.Seconds} s";
    }
}
