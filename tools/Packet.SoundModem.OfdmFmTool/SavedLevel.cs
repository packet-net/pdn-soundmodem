using Packet.SoundModem.Audio;
using Packet.SoundModem.Linux;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The tool's saved level for one card, over the library's store.</summary>
internal sealed class LevelMemory(SavedLevelStore store, string card)
{
    public string Card => card;

    /// <summary>The saved level this run is using, or null.</summary>
    public SavedLevel? InForce { get; private set; }

    /// <summary>The saved level could not be used, and this run of <c>tone</c>, at a terminal, is to replace it.</summary>
    public bool Replacing { get; private set; }

    public SavedWhere Write(SavedLevel level, out string why) => store.Write(level, out why);

    /// <summary>
    /// Puts the saved level on the card and gives the options to run with: <c>--level</c> becomes the saved part plus any given. Every mixer call is made here, before the audio is opened. Null when
    /// there is a saved level that cannot be used and this command is not the one that sets it: it must not transmit at some other level.
    /// </summary>
    /// <param name="openMixer">Opens the card's mixer, or null when it has none; asked only for a level that needs it.</param>
    /// <param name="soundCard">Whether the audio goes to a sound card, where a level could have been saved.</param>
    /// <param name="terminal">Whether the run has arrow keys, without which <c>tone</c> saves nothing.</param>
    public ToolOptions? Apply(ToolOptions options, Func<IAlsaMixer?> openMixer, bool soundCard, bool terminal, Action<string> say)
    {
        SavedLevelResult result = TransmitLevel.Apply(store, card, openMixer);
        if (result.Problem is { } problem)
        {
            if (options.Verb != Verb.Tone)
            {
                say($"Saved level unusable ({problem}); run pdn-ofdm tone.");
                return null;
            }

            Replacing = terminal;
            say($"Saved level unusable ({problem}); " + (terminal ? "this tone replaces it." : "run pdn-ofdm tone at a terminal."));
            return options;
        }

        if (result.Level is not { } saved)
        {
            if (soundCard && store.AnySaved())
            {
                say("Saved levels exist, none for this sound card.");
            }

            return options;
        }

        InForce = saved;
        double given = options.TransmitLevelDb;
        string scaled = given == 0 ? "." : $"; --level {ToneLevel.Figure(given)}.";
        say($"Transmit level {ToneLevel.Figure((saved.CardDb ?? 0) + saved.OwnDb)} dB, set by pdn-ofdm tone{scaled}");
        return options with { TransmitLevelDb = LevelSplit.Kept(saved.OwnDb + given) };
    }
}
