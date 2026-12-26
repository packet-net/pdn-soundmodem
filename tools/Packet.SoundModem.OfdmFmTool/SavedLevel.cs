using System.Globalization;
using System.Text.Json;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Linux;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The level <c>pdn-ofdm tone</c> was left on, for one sound card.</summary>
/// <param name="Card">The card, as <see cref="CardKey.For"/> names it.</param>
/// <param name="Control">The playback control, or null when the card has none in dB.</param>
/// <param name="TotalDb">The figure shown: the control's level and the tool's own.</param>
/// <param name="CardDb">The control's level, or null without one.</param>
/// <param name="OwnDb">The tool's own part, as <c>--level</c> counts it.</param>
internal sealed record SavedLevel(string Card, string? Control, double TotalDb, double? CardDb, double OwnDb);

/// <summary>What tells one sound card from another, so that a level does not pass from one to the next.</summary>
internal static class CardKey
{
    /// <summary>
    /// The card's ALSA id and what identifies the hardware behind it (<see cref="RadioInterface.Key"/>: USB vendor, product and serial number, or the port without one), or the device string when the
    /// card cannot be found.
    /// </summary>
    public static string For(string device, IReadOnlyList<RadioInterface> radios)
    {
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

/// <summary>The saved level for one card: a small file under the tool's state directory (<see cref="StateFiles.LevelPath"/>).</summary>
/// <param name="path">The file, or null when there is nowhere to keep it.</param>
/// <param name="card">The card.</param>
internal sealed class LevelMemory(string? path, string card)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string Card => card;

    /// <summary>The saved level this run is using, or null.</summary>
    public SavedLevel? InForce { get; private set; }

    /// <summary>The saved level, or null with no <paramref name="problem"/> when none has been saved. Never throws.</summary>
    public SavedLevel? Read(out string? problem)
    {
        problem = null;
        try
        {
            if (path is null || !File.Exists(path))
            {
                return null;
            }

            SavedLevel? saved = JsonSerializer.Deserialize<SavedLevel>(File.ReadAllText(path), Json);
            if (saved is null || saved.Card != card || (saved.Control is null) != (saved.CardDb is null)
                || !double.IsFinite(saved.TotalDb) || !(saved.CardDb is null || double.IsFinite(saved.CardDb.Value))
                || !(saved.OwnDb >= ToolOptions.MinLevelDb && saved.OwnDb <= ToolOptions.MaxLevelDb))
            {
                problem = $"{path} is not a level saved for this card";
                return null;
            }

            return saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            problem = $"cannot read {path}";
            return null;
        }
    }

    /// <summary>Saves through a temporary file and a rename, so a reader never sees half a file. Never throws.</summary>
    public bool Write(SavedLevel level, out string why)
    {
        why = "";
        if (path is null)
        {
            why = "no home directory to keep it in";
            return false;
        }

        string temp = $"{path}.{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(level, Json) + "\n");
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

    /// <summary>
    /// Puts the saved level on the card and gives the options to run with: <c>--level</c> becomes the saved part plus any given. With nothing saved, or a level the card can no longer take, the
    /// options are unchanged and the card is left as it is. Every mixer call is made here, before the audio is opened.
    /// </summary>
    /// <param name="openMixer">Opens the card's mixer, or null when it has none; asked only for a level that needs it.</param>
    public ToolOptions Apply(ToolOptions options, Func<IAlsaMixer?> openMixer, Action<string> say)
    {
        SavedLevel? saved = Read(out string? problem);
        if (problem is not null)
        {
            say($"Saved level ignored: {problem}");
        }

        if (saved is null)
        {
            return options;
        }

        if (saved is { Control: { } control, CardDb: { } cardDb } && !PlaybackControl.Restore(openMixer(), control, cardDb))
        {
            say("Saved level not used: this card's mixer no longer offers it.");
            return options;
        }

        InForce = saved;
        double own = LevelSplit.Kept(saved.OwnDb + options.TransmitLevelDb);
        say($"Transmit level {ToneLevel.Figure((saved.CardDb ?? 0) + own)} dB, set by pdn-ofdm tone.");
        return options with { TransmitLevelDb = own };
    }
}
