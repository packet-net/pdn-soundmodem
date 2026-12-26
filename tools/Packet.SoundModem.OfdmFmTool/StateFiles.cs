using System.Security.Cryptography;
using System.Text;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// Where the tool keeps what it remembers, under <c>${XDG_STATE_HOME:-$HOME/.local/state}/pdn-ofdm/</c>: the time of its last identification, one file for each callsign and device, and the level
/// <c>tone</c> was left on, one for each sound card. Not a setting.
/// </summary>
internal static class StateFiles
{
    /// <summary>The file for this callsign on this device, or null when there is no home to keep it in.</summary>
    public static string? NotePath(string callsign, string device, Func<string, string?> environment) =>
        Folder(environment) is { } folder ? Path.Combine(folder, IdentificationNote.FileName(callsign, device)) : null;

    /// <summary>The saved level's file for this card, or null when there is no home to keep it in.</summary>
    public static string? LevelPath(string card, Func<string, string?> environment)
    {
        if (Folder(environment) is not { } folder)
        {
            return null;
        }

        string safe = string.Concat(card.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_'));
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(card)).AsSpan(0, 4)).ToLowerInvariant();
        return Path.Combine(folder, $"level-{(safe.Length > 60 ? safe[..60] : safe)}-{hash}.json");
    }

    private static string? Folder(Func<string, string?> environment)
    {
        string? state = environment("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(state) || !Path.IsPathRooted(state))
        {
            string? home = environment("HOME");
            if (string.IsNullOrEmpty(home) || !Path.IsPathRooted(home))
            {
                return null;
            }

            state = Path.Combine(home, ".local", "state");
        }

        return Path.Combine(state, "pdn-ofdm");
    }
}
