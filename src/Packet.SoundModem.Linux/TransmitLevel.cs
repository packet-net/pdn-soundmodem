using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Packet.SoundModem.Audio;

namespace Packet.SoundModem.Linux;

/// <summary>The transmit level <c>pdn-ofdm tone</c> was left on, for one sound card.</summary>
/// <param name="Card">The card, as <see cref="CardKey.For"/> names it.</param>
/// <param name="Control">The playback control, or null when the card has none in dB.</param>
/// <param name="TotalDb">The figure shown: the control's level and the digital part.</param>
/// <param name="CardDb">The control's level, or null without one.</param>
/// <param name="OwnDb">The digital part: a gain on everything sent, <see cref="MinOwnDb"/> to <see cref="MaxOwnDb"/>.</param>
/// <param name="SavedAt">When it was saved.</param>
public sealed record SavedLevel(string Card, string? Control, double TotalDb, double? CardDb, double OwnDb, DateTimeOffset? SavedAt = null)
{
    /// <summary>The least the digital part may be.</summary>
    public const double MinOwnDb = -30;

    /// <summary>The most: the modem's bursts peak at 0.95 of full scale, leaving this much before it.</summary>
    public const double MaxOwnDb = 0.4;
}

/// <summary>What tells one sound card from another, so that a level does not pass from one to the next.</summary>
public static class CardKey
{
    /// <summary>
    /// The card's ALSA id and what identifies the hardware behind it (<see cref="RadioInterface.Key"/>: USB vendor, product and serial number, or the port without one), or the device string when the
    /// card cannot be found.
    /// </summary>
    /// <param name="device">The ALSA device, as configured.</param>
    /// <param name="radios">The machine's cards (<see cref="Discover"/>).</param>
    public static string For(string device, IReadOnlyList<RadioInterface> radios)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(radios);
        string mixer = AlsaMixer.CardFor(device);
        string name = mixer.StartsWith("hw:", StringComparison.Ordinal) ? mixer[3..] : mixer;
        name = name.StartsWith("CARD=", StringComparison.Ordinal) ? name[5..] : name;
        bool numbered = int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int number);
        RadioInterface? found = radios.FirstOrDefault(r => r.Card is { } card && (numbered ? card.Number == number : card.Id == name));
        return found is { Card: { } at } ? $"{at.Id} {found.Key}" : device;
    }

    /// <summary>The machine's own cards; none where they cannot be read.</summary>
    public static IReadOnlyList<RadioInterface> Discover()
    {
        if (!OperatingSystem.IsLinux())
        {
            return [];
        }

        try
        {
            return RadioInterfaces.Discover();
        }
        catch (Exception)
        {
            // The device string does instead.
            return [];
        }
    }
}

/// <summary>Where a <see cref="SavedLevelStore.Write"/> ended up.</summary>
public enum SavedWhere
{
    /// <summary>The machine's directory: every user of the sound card, and the service, reads it.</summary>
    Machine,

    /// <summary>This user's own directory, the machine's being absent or closed to them.</summary>
    User,

    /// <summary>Nowhere that would be read.</summary>
    Nowhere,
}

/// <summary>
/// Saved levels, one small file for each sound card: in the machine's directory, which the packages create for the <c>audio</c> group, and failing that in the user's own.
/// </summary>
/// <param name="machineDirectory">The machine's directory (<see cref="DefaultMachineDirectory"/>).</param>
/// <param name="userDirectory">The user's (<see cref="DefaultUserDirectory"/>), or null when there is none.</param>
public sealed class SavedLevelStore(string machineDirectory, string? userDirectory)
{
    /// <summary>The machine's directory as the packages create it: root:audio, mode 2775.</summary>
    public const string DefaultMachineDirectory = "/var/lib/pdn-levels";

    // Everyone who may use the card may replace the level: the group writes it, anyone reads it.
    private const UnixFileMode Shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary><c>${XDG_STATE_HOME:-$HOME/.local/state}/pdn-ofdm</c>, or null when there is no home.</summary>
    /// <param name="environment">Reads an environment variable.</param>
    public static string? DefaultUserDirectory(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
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

    /// <summary>This machine's store for the process's own user.</summary>
    public static SavedLevelStore Default() => new(DefaultMachineDirectory, DefaultUserDirectory(Environment.GetEnvironmentVariable));

    /// <summary>The file name for a card.</summary>
    /// <param name="card">As <see cref="CardKey.For"/> names it.</param>
    public static string FileName(string card)
    {
        ArgumentNullException.ThrowIfNull(card);
        string safe = string.Concat(card.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_'));
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(card)).AsSpan(0, 4)).ToLowerInvariant();
        return $"level-{(safe.Length > 60 ? safe[..60] : safe)}-{hash}.json";
    }

    /// <summary>The saved level, the machine's before the user's; null with no <paramref name="problem"/> when none has been saved. Never throws.</summary>
    /// <param name="card">As <see cref="CardKey.For"/> names it.</param>
    /// <param name="problem">Why a file that is there was not used, or null.</param>
    public SavedLevel? Read(string card, out string? problem)
    {
        problem = null;
        foreach (string path in Paths(card))
        {
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                SavedLevel? saved = JsonSerializer.Deserialize<SavedLevel>(File.ReadAllText(path), Json);
                if (saved is not null && saved.Card == card && (saved.Control is null) == (saved.CardDb is null)
                    && double.IsFinite(saved.TotalDb) && (saved.CardDb is null || double.IsFinite(saved.CardDb.Value))
                    && saved.OwnDb >= SavedLevel.MinOwnDb && saved.OwnDb <= SavedLevel.MaxOwnDb)
                {
                    problem = null;
                    return saved;
                }

                problem ??= $"{path} is not a level saved for this card";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                problem ??= $"cannot read {path}";
            }
        }

        return null;
    }

    /// <summary>
    /// Saves through a temporary file and a rename, so a reader never sees half a file. Never throws. A level that would be hidden behind an older one in the machine's directory is not saved at all.
    /// </summary>
    /// <param name="level">The level.</param>
    /// <param name="why">Why it went nowhere, or empty.</param>
    public SavedWhere Write(SavedLevel level, out string why)
    {
        ArgumentNullException.ThrowIfNull(level);
        string file = FileName(level.Card);
        if (Directory.Exists(machineDirectory) && TryWrite(Path.Combine(machineDirectory, file), level, shared: true, out why))
        {
            return SavedWhere.Machine;
        }

        if (File.Exists(Path.Combine(machineDirectory, file)))
        {
            why = "add this user to group audio";
            return SavedWhere.Nowhere;
        }

        if (userDirectory is null)
        {
            why = "no home directory to keep it in";
            return SavedWhere.Nowhere;
        }

        return TryWrite(Path.Combine(userDirectory, file), level, shared: false, out why) ? SavedWhere.User : SavedWhere.Nowhere;
    }

    private IEnumerable<string> Paths(string card)
    {
        string file = FileName(card);
        yield return Path.Combine(machineDirectory, file);
        if (userDirectory is not null)
        {
            yield return Path.Combine(userDirectory, file);
        }
    }

    private static bool TryWrite(string path, SavedLevel level, bool shared, out string why)
    {
        why = "";
        string temp = $"{path}.{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(level, Json) + "\n");
            if (shared && !OperatingSystem.IsWindows())
            {
                // Whatever the writer's umask.
                File.SetUnixFileMode(temp, Shared);
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            why = e.Message;
            try
            {
                File.Delete(temp);
            }
            catch (Exception)
            {
                // Nothing more to say.
            }

            return false;
        }
    }
}

/// <summary>
/// Putting a saved level back. A program that hosts an OFDM-FM station on a sound card calls <see cref="ApplySaved"/> before it opens the audio, and gives the station the result as its burst level.
/// </summary>
public static class TransmitLevel
{
    // Half the card's unit: the step saved, and no neighbour of it.
    private const double Same = 0.005;

    /// <summary>
    /// For a host: puts the saved level for <paramref name="playbackDevice"/>'s card on the card, and gives the digital part, in dB, for <c>OfdmFmStationHostOptions.BurstLevelDb</c>. 0 with nothing saved or
    /// nothing usable. All the mixer work is done and the mixer closed before this returns; call it before the audio is opened.
    /// </summary>
    /// <param name="playbackDevice">The ALSA device the station transmits through.</param>
    /// <param name="say">Where the one line about what was done goes.</param>
    public static double ApplySaved(string playbackDevice, Action<string> say)
    {
        ArgumentNullException.ThrowIfNull(say);
        AlsaMixer? mixer = null;
        try
        {
            SavedLevel? saved = Apply(
                SavedLevelStore.Default(), CardKey.For(playbackDevice, CardKey.Discover()),
                () => AlsaMixer.TryOpen(AlsaMixer.CardFor(playbackDevice), out mixer, out _) ? mixer : null, say);
            if (saved is null)
            {
                return 0;
            }

            say(string.Create(CultureInfo.InvariantCulture, $"Transmit level {saved.TotalDb:0.0} dB, set by pdn-ofdm tone."));
            return saved.OwnDb;
        }
        finally
        {
            mixer?.Dispose();
        }
    }

    /// <summary>
    /// Reads the saved level for a card and puts its card step on the card. Null, with the card as it was, when nothing is saved or what is saved cannot be used (which is said).
    /// </summary>
    /// <param name="store">Where levels are saved.</param>
    /// <param name="card">As <see cref="CardKey.For"/> names it.</param>
    /// <param name="openMixer">The card's playback mixer, or null when it has none; asked only for a level that needs it. The caller disposes it.</param>
    /// <param name="say">Where the line about something unusable goes.</param>
    public static SavedLevel? Apply(SavedLevelStore store, string card, Func<IAlsaMixer?> openMixer, Action<string> say)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(openMixer);
        ArgumentNullException.ThrowIfNull(say);
        SavedLevel? saved = store.Read(card, out string? problem);
        if (problem is not null)
        {
            say($"Saved level ignored: {problem}");
        }

        return saved is null || Restore(saved, openMixer, say) ? saved : null;
    }

    /// <summary>Puts a saved level's card step on the card. False, and said, when the card no longer has it.</summary>
    /// <param name="saved">The level.</param>
    /// <param name="openMixer">The card's playback mixer, or null when it has none; asked only for a level that needs it.</param>
    /// <param name="say">Where the line goes.</param>
    public static bool Restore(SavedLevel saved, Func<IAlsaMixer?> openMixer, Action<string> say)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(openMixer);
        ArgumentNullException.ThrowIfNull(say);
        if (saved is not { Control: { } control, CardDb: { } cardDb } || TryRestore(openMixer(), control, cardDb))
        {
            return true;
        }

        say("Saved level not used: this card's mixer no longer offers it.");
        return false;
    }

    private static bool TryRestore(IAlsaMixer? mixer, string control, double decibels)
    {
        if (mixer is null)
        {
            return false;
        }

        try
        {
            if (MixerSetup.Find(mixer, [control]) is not string found || !mixer.HasVolume(found, MixerDirection.Playback)
                || mixer.ReadDbRange(found, MixerDirection.Playback) is not { } range
                || decibels < range.MinDb - Same || decibels > range.MaxDb + Same)
            {
                return false;
            }

            mixer.Refresh();
            int steps = mixer.StepsTo(found, MixerDirection.Playback, decibels);
            if (steps != 0)
            {
                mixer.TryStepVolume(found, MixerDirection.Playback, steps);
            }

            mixer.Refresh();
            if (mixer.TryReadVolume(found, MixerDirection.Playback, out _, out double? now) && now is double at && Math.Abs(at - decibels) < Same)
            {
                return true;
            }

            if (steps != 0)
            {
                mixer.TryStepVolume(found, MixerDirection.Playback, -steps);
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
