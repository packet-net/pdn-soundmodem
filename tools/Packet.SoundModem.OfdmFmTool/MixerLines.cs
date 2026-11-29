using Packet.SoundModem.Audio;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// The tool's own account of what it did to the sound card's mixer, in place of the daemon's start-up journal.
/// The daemon's start-up pass switches the AGC and the microphone boost off and leaves every level as the card has it; the state file it reads belongs to a station with an operator page, which this tool does not have.
/// </summary>
internal static class MixerLines
{
    /// <summary>
    /// Replaces the daemon's mixer lines with one line saying what the tool set, or with nothing when it set nothing. Every other line is kept, in order.
    /// </summary>
    public static IReadOnlyList<string> Collapse(IEnumerable<string> lines, IAlsaMixer? mixer, MixerReport? report)
    {
        string? said = Line(mixer, report);
        var kept = new List<string>();
        bool written = false;
        foreach (string line in lines)
        {
            if (line.StartsWith(MixerSetup.JournalPrefix, StringComparison.Ordinal))
            {
                if (!written && said is not null)
                {
                    kept.Add(said);
                    written = true;
                }

                continue;
            }

            kept.Add(line);
        }

        if (!written && said is not null)
        {
            kept.Add(said);
        }

        return kept;
    }

    /// <summary>
    /// What the start-up pass set: the AGC and the mic boost, whichever the card has. Null when it has neither, so nothing was set.
    /// </summary>
    public static string? Line(IAlsaMixer? mixer) => Line(mixer, report: null);

    /// <summary>
    /// The same line, with any level the pass put on the card from a state file. A level left as the card has it is not mentioned, because it was not set.
    /// </summary>
    public static string? Line(IAlsaMixer? mixer, MixerReport? report)
    {
        if (mixer is null)
        {
            return null;
        }

        var parts = new List<string>();
        foreach ((string name, IReadOnlyList<string> controls) in new[]
        {
            ("AGC", MixerSettings.DefaultAgcControls),
            ("mic boost", MixerSettings.DefaultMicBoostControls),
        })
        {
            if (MixerSetup.Find(mixer, controls) is not string control || Read(mixer, control) is not bool state)
            {
                // Not a control this pass could switch off, which is the ordinary answer on many cards.
                continue;
            }

            parts.Add(state ? $"{name} is still on" : $"{name} off");
        }

        if (report is not null)
        {
            if (report.Sources.CaptureGain != MixerSource.None && report.Capture is { } capture)
            {
                parts.Add($"capture {Level(capture)}");
            }

            if (report.Sources.Playback != MixerSource.None && report.Playback is { } playback)
            {
                parts.Add($"playback {Level(playback)}");
            }
        }

        return parts.Count == 0 ? null : $"Mixer on {mixer.Card}: {Join(parts)}";
    }

    private static string Level(MixerVolumeState state) =>
        state.HasDbScale ? $"{MixerSetup.Db(state.Decibels!.Value)} dB" : $"{state.Percent}%";

    /// <summary>A control's state after the pass, or null when the card offers neither a switch nor a level to read.</summary>
    private static bool? Read(IAlsaMixer mixer, string control)
    {
        mixer.Refresh();
        if (mixer.TryReadSwitch(control, out bool on))
        {
            return on;
        }

        if (mixer.TryReadVolume(control, MixerDirection.Capture, out int percent, out _))
        {
            // A boost presented as a level rather than a switch is off at the bottom of its range.
            return percent >= 50;
        }

        return null;
    }

    private static string Join(IReadOnlyList<string> parts) => parts.Count switch
    {
        0 => "nothing",
        1 => parts[0],
        2 => $"{parts[0]} and {parts[1]}",
        _ => string.Join(", ", parts.Take(parts.Count - 1)) + $" and {parts[^1]}",
    };
}
