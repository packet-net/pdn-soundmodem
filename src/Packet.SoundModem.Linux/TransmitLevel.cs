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
public sealed record SavedLevel(string Card, string? Control, double TotalDb, double? CardDb, double OwnDb)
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
    /// What identifies the hardware behind the card (<see cref="RadioInterface.Key"/>): for a USB card its vendor, product and serial number, or the port without one, and not its ALSA id, which follows
    /// the order cards are found in. Where two attached devices share vendor, product and serial number, each has its USB port added. A card not on USB is its id, and one that cannot be found the device
    /// string.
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
        if (found is null)
        {
            return device;
        }

        bool twin = found.UsbDevice is not null && radios.Any(r => r.Key == found.Key && r.UsbDevice != found.UsbDevice);
        return twin ? $"{found.Key}@{Path.GetFileName(found.UsbDevice)}" : found.Key;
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

    // Far more than a level takes; anything bigger is not one.
    private const int MostBytes = 4096;

    /// <summary>
    /// The saved level: the machine's, or failing there being one the user's. Null with no <paramref name="problem"/> when none has been saved. A file that is there and cannot be used is a problem, and
    /// no other is looked for behind it. Never throws, and never waits on what is there.
    /// </summary>
    /// <param name="card">As <see cref="CardKey.For"/> names it.</param>
    /// <param name="problem">Why the file that is there cannot be used, or null.</param>
    public SavedLevel? Read(string card, out string? problem)
    {
        problem = null;
        foreach (string path in Paths(card))
        {
            if (!Present(path))
            {
                continue;
            }

            try
            {
                SavedLevel? saved = ReadSmallFile(path) is { } text ? JsonSerializer.Deserialize<SavedLevel>(text, Json) : null;
                if (saved is not null && saved.Card == card && (saved.Control is null) == (saved.CardDb is null)
                    && double.IsFinite(saved.TotalDb) && (saved.CardDb is null || double.IsFinite(saved.CardDb.Value))
                    && saved.OwnDb >= SavedLevel.MinOwnDb && saved.OwnDb <= SavedLevel.MaxOwnDb)
                {
                    return saved;
                }

                problem = $"{path} is not a level saved for this card";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or DecoderFallbackException)
            {
                problem = $"cannot read {path}";
            }

            return null;
        }

        return null;
    }

    /// <summary>Whether any card has a saved level: what tells a new machine from one whose card has moved.</summary>
    public bool AnySaved()
    {
        foreach (string? directory in new[] { machineDirectory, userDirectory })
        {
            try
            {
                if (directory is not null && Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory, "level-*.json").Any())
                {
                    return true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return false;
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

        if (Present(Path.Combine(machineDirectory, file)))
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

    // Anything at all under the name, a link to nowhere included.
    private static bool Present(string path) => Path.Exists(path) || new FileInfo(path).LinkTarget is not null;

    /// <summary>
    /// The text of a small regular file, or null. A link is refused, and the open does not wait: a FIFO under the name, which anyone in the group could make, would otherwise hold the service's start-up
    /// for ever.
    /// </summary>
    private static string? ReadSmallFile(string path)
    {
        if (new FileInfo(path).LinkTarget is not null || Directory.Exists(path))
        {
            return null;
        }

        byte[] buffer = new byte[MostBytes + 1];
        if (OperatingSystem.IsWindows())
        {
            using FileStream stream = File.OpenRead(path);
            int got = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return got > MostBytes ? null : Encoding.UTF8.GetString(buffer, 0, got);
        }

        int descriptor = LinuxNative.Open(path, LinuxNative.ReadOnlyNoWait);
        if (descriptor < 0)
        {
            throw new IOException($"cannot open {path}");
        }

        try
        {
            // A pipe or a socket has no end to seek to.
            nint length = LinuxNative.Seek(descriptor, 0, LinuxNative.SeekEnd);
            if (length < 0 || length > MostBytes || LinuxNative.Seek(descriptor, 0, LinuxNative.SeekSet) != 0)
            {
                return null;
            }

            nint read = LinuxNative.ReadBytes(descriptor, buffer, (nuint)buffer.Length);
            return read < 0 || read > MostBytes ? null : Encoding.UTF8.GetString(buffer, 0, (int)read);
        }
        finally
        {
            _ = LinuxNative.Close(descriptor);
        }
    }

    private static bool TryWrite(string path, SavedLevel level, bool shared, out string why)
    {
        why = "";

        // A name nobody can guess, created only if nothing is there: a link planted under it is not followed.
        string temp = $"{path}.{Path.GetRandomFileName()}.tmp";
        bool made = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (shared && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = Shared;
            }

            using (var stream = new FileStream(temp, options))
            {
                made = true;
                if (shared && !OperatingSystem.IsWindows())
                {
                    // Whatever the writer's umask took off at creation.
                    File.SetUnixFileMode(stream.SafeFileHandle, Shared);
                }

                stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(level, Json) + "\n"));
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            why = e.Message;
            try
            {
                if (made)
                {
                    File.Delete(temp);
                }
            }
            catch (Exception)
            {
                // Nothing more to say.
            }

            return false;
        }
    }
}

/// <summary>What a saved level came to on a card.</summary>
/// <param name="Level">The level read, or null when there is none or its file cannot be read.</param>
/// <param name="Problem">Why a saved level cannot be used, or null. With neither, nothing is saved.</param>
public sealed record SavedLevelResult(SavedLevel? Level, string? Problem)
{
    /// <summary>The digital part for a program that carries on regardless: the saved one, or where the level cannot be used, only as much of it as turns down.</summary>
    public double OwnDb => Level is null ? 0 : Problem is null ? Level.OwnDb : Math.Min(Level.OwnDb, 0);
}

/// <summary>
/// Putting a saved level back. A program that hosts an OFDM-FM station on a sound card calls <see cref="ApplySaved"/> before it opens the audio, and gives the station the result as its burst level.
/// </summary>
public static class TransmitLevel
{
    // Half the card's unit: the step saved, and no neighbour of it.
    private const double Same = 0.005;

    /// <summary>
    /// For a host: puts the saved level for <paramref name="playbackDevice"/>'s card on the card, and gives the digital part, in dB, for <c>OfdmFmStationHostOptions.BurstLevelDb</c>. 0 with nothing saved. A
    /// saved level that cannot be used is said, and only as much of its digital part as turns down is given. All the mixer work is done and the mixer closed before this returns; call it before the audio is
    /// opened.
    /// </summary>
    /// <param name="playbackDevice">The ALSA device the station transmits through.</param>
    /// <param name="say">Where the one line about what was done goes.</param>
    public static double ApplySaved(string playbackDevice, Action<string> say)
    {
        ArgumentNullException.ThrowIfNull(say);
        AlsaMixer? mixer = null;
        try
        {
            SavedLevelStore store = SavedLevelStore.Default();
            string card = CardKey.For(playbackDevice, CardKey.Discover());
            SavedLevelResult result = Apply(store, card, () => AlsaMixer.TryOpen(AlsaMixer.CardFor(playbackDevice), out mixer, out _) ? mixer : null);
            if (result.Problem is not null)
            {
                say($"Saved level unusable: {result.Problem}; run pdn-ofdm tone.");
            }
            else if (result.Level is { } saved)
            {
                say(string.Create(CultureInfo.InvariantCulture, $"Transmit level {saved.TotalDb:0.0} dB, set by pdn-ofdm tone."));
            }
            else if (store.AnySaved())
            {
                say("Saved levels exist, none for this sound card.");
            }

            return result.OwnDb;
        }
        finally
        {
            mixer?.Dispose();
        }
    }

    /// <summary>Reads the saved level for a card and puts its card step on the card. Says nothing: the result does.</summary>
    /// <param name="store">Where levels are saved.</param>
    /// <param name="card">As <see cref="CardKey.For"/> names it.</param>
    /// <param name="openMixer">The card's playback mixer, or null when it has none; asked only for a level that needs it. The caller disposes it.</param>
    public static SavedLevelResult Apply(SavedLevelStore store, string card, Func<IAlsaMixer?> openMixer)
    {
        ArgumentNullException.ThrowIfNull(store);
        SavedLevel? saved = store.Read(card, out string? problem);
        return saved is null ? new SavedLevelResult(null, problem) : new SavedLevelResult(saved, Restore(saved, openMixer));
    }

    /// <summary>Puts a saved level's card step on every channel of its control. Null when done, or why it could not be, with the card as it was.</summary>
    /// <param name="saved">The level.</param>
    /// <param name="openMixer">The card's playback mixer, or null when it has none; asked only for a level that needs it.</param>
    public static string? Restore(SavedLevel saved, Func<IAlsaMixer?> openMixer)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(openMixer);
        return saved is not { Control: { } control, CardDb: { } cardDb } || TryRestore(openMixer(), control, cardDb)
            ? null
            : "this card's mixer no longer offers it";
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

            // Looked at before anything is written: a step that has gone leaves the card alone.
            if (mixer.ReadStepDb(found, MixerDirection.Playback, steps) is not double there || Math.Abs(there - decibels) >= Same
                || !mixer.TrySetStep(found, MixerDirection.Playback, steps))
            {
                return false;
            }

            mixer.Refresh();
            return mixer.TryReadVolume(found, MixerDirection.Playback, out _, out double? now) && now is double at && Math.Abs(at - decibels) < Same;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
