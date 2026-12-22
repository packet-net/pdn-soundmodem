namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// What the tool prints when its sound device or PTT will not open: the daemon's diagnostic cut to
/// what is wrong and what to do. The daemon's text is a paragraph about its service and config file.
/// </summary>
internal static class OpenFailure
{
    /// <summary>At most two lines, from what the device printed while it failed to open. The device
    /// may have said other things first (the PTT it did open, a mixer), so the failure is looked
    /// for; where no line starts "cannot ", the first thing said stands.</summary>
    public static IReadOnlyList<string> Lines(IReadOnlyList<string> said)
    {
        if (said.Count == 0)
        {
            return ["cannot open the device"];
        }

        int at = 0;
        while (at < said.Count && !said[at].StartsWith("cannot ", StringComparison.Ordinal))
        {
            at++;
        }

        if (at >= said.Count - 1)
        {
            return [said[at < said.Count ? at : 0]];
        }

        string first = said[at];
        string error = said[at + 1];
        string what = $"{first}: {error}";
        return Remedy(first, error) is { } remedy ? [what, remedy] : [what];
    }

    private static string? Remedy(string first, string error)
    {
        // A bad argument (a GPIO number out of range) names its parameter: nothing on the machine to fix.
        if (error.Contains("(Parameter '", StringComparison.Ordinal))
        {
            return null;
        }

        // Whether a PTT node is there decides the remedy, not the error's words: .NET reports a
        // serial port that does not exist as access denied.
        if (first.StartsWith("cannot open the cm108 PTT", StringComparison.Ordinal))
        {
            return File.Exists(Device(first))
                ? "Run: sudo usermod -aG audio $USER, then log in again; if already in audio, check the node: ls -l /dev/hidraw*"
                : "List the devices: ls -l /dev/hidraw*";
        }

        if (first.StartsWith("cannot open the serial PTT", StringComparison.Ordinal))
        {
            return File.Exists(Device(first))
                ? "Run: sudo usermod -aG dialout $USER, then log in again; if already in dialout, stop what is using it, such as: sudo systemctl stop pdn-soundmodem"
                : "List the ports: ls -l /dev/serial/by-id/ /dev/ttyUSB* /dev/ttyACM*";
        }

        if (!first.StartsWith("cannot open the sound device", StringComparison.Ordinal))
        {
            return null;
        }

        return error.Contains("Device or resource busy", StringComparison.OrdinalIgnoreCase)
            ? "Stop what is using it, such as: sudo systemctl stop pdn-soundmodem"
            : "List the cards: aplay -l (none listed: sudo usermod -aG audio $USER, then log in again)";
    }

    /// <summary>The quoted device at the end of a "cannot open the ... device" line.</summary>
    private static string Device(string first)
    {
        int open = first.IndexOf('"', StringComparison.Ordinal);
        int close = first.LastIndexOf('"');
        return close > open ? first[(open + 1)..close] : "";
    }
}
