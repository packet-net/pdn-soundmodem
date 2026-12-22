namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// What the tool prints when its sound device or PTT will not open: the daemon's diagnostic cut to
/// what is wrong and what to do. The daemon's text is a paragraph about its service and config file.
/// </summary>
internal static class OpenFailure
{
    /// <summary>At most two lines, from what the device printed while it failed to open. The device
    /// may have said other things first (the PTT it did open, a mixer), so the failure is looked
    /// for; a refusal not worded "cannot open" is the last thing said.</summary>
    public static IReadOnlyList<string> Lines(IReadOnlyList<string> said)
    {
        int at = 0;
        while (at < said.Count && !said[at].StartsWith("cannot open", StringComparison.Ordinal))
        {
            at++;
        }

        if (at >= said.Count - 1)
        {
            return [said.Count == 0 ? "cannot open the device" : said[^1]];
        }

        string first = said[at];
        string error = said[at + 1];
        string what = $"{first}: {error}";
        return Remedy(first, denied: error.Contains("denied", StringComparison.OrdinalIgnoreCase)) is { } remedy
            ? [what, remedy]
            : [what];
    }

    private static string? Remedy(string first, bool denied)
    {
        if (first.StartsWith("cannot open the cm108 PTT", StringComparison.Ordinal))
        {
            return denied
                ? "Run: sudo usermod -aG audio $USER, then log in again; if already in audio, replug the interface"
                : "List the devices: ls -l /dev/hidraw*";
        }

        if (first.StartsWith("cannot open the serial PTT", StringComparison.Ordinal))
        {
            return denied
                ? "Run: sudo usermod -aG dialout $USER, then log in again"
                : "List the ports: ls -l /dev/serial/by-id/ /dev/ttyUSB* /dev/ttyACM*";
        }

        return first.StartsWith("cannot open the sound device", StringComparison.Ordinal)
            ? "List the cards: aplay -l (none listed: sudo usermod -aG audio $USER, then log in again)"
            : null;
    }
}
