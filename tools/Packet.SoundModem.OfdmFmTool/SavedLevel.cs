using Packet.SoundModem.Audio;
using Packet.SoundModem.Linux;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The tool's saved level for one card, over the library's store.</summary>
internal sealed class LevelMemory(SavedLevelStore store, string card, TimeProvider time)
{
    public string Card => card;

    /// <summary>The saved level this run is using, or null.</summary>
    public SavedLevel? InForce { get; private set; }

    /// <summary>Saves, stamped with the time.</summary>
    public SavedWhere Write(SavedLevel level, out string why) => store.Write(level with { SavedAt = time.GetUtcNow() }, out why);

    /// <summary>
    /// Puts the saved level on the card and gives the options to run with: <c>--level</c> becomes the saved part plus any given. With nothing saved, or a level the card can no longer take, the
    /// options are unchanged and the card is left as it is. Every mixer call is made here, before the audio is opened.
    /// </summary>
    /// <param name="openMixer">Opens the card's mixer, or null when it has none; asked only for a level that needs it.</param>
    public ToolOptions Apply(ToolOptions options, Func<IAlsaMixer?> openMixer, Action<string> say)
    {
        if (TransmitLevel.Apply(store, card, openMixer, say) is not { } saved)
        {
            return options;
        }

        InForce = saved;
        double own = LevelSplit.Kept(saved.OwnDb + options.TransmitLevelDb);
        say($"Transmit level {ToneLevel.Figure((saved.CardDb ?? 0) + own)} dB, set by pdn-ofdm tone.");
        return options with { TransmitLevelDb = own };
    }
}
