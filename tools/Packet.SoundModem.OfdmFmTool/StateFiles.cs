using Packet.SoundModem.Linux;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// Where the tool keeps what it remembers, under <c>${XDG_STATE_HOME:-$HOME/.local/state}/pdn-ofdm/</c>: the time of its last identification, one file for each callsign and device, and, where the machine's own directory is closed to this user,
/// the level <c>tone</c> was left on (<see cref="SavedLevelStore"/>). Not a setting.
/// </summary>
internal static class StateFiles
{
    /// <summary>The file for this callsign on this device, or null when there is no home to keep it in.</summary>
    public static string? NotePath(string callsign, string device, Func<string, string?> environment) =>
        SavedLevelStore.DefaultUserDirectory(environment) is { } folder ? Path.Combine(folder, IdentificationNote.FileName(callsign, device)) : null;
}
