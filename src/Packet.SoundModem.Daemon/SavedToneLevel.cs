using Packet.SoundModem.Audio;
using Packet.SoundModem.Linux;

namespace Packet.SoundModem.Daemon;

/// <summary>
/// The level <c>pdn-ofdm tone</c> saved, on an OFDM-FM station. A <c>playbackDb</c> in the config wins over it; a level set on the station page wins when it was set later; otherwise it is used.
/// </summary>
internal static class SavedToneLevel
{
    /// <summary>
    /// Puts the saved level's card step on the playback card when it is the one to use, and gives its digital part in dB, or null when it is not used. Says which in one line, and nothing at all with
    /// nothing saved. Call after the start-up mixer pass and before the audio is opened.
    /// </summary>
    /// <param name="store">Where the tool saves.</param>
    /// <param name="card">The playback card's key.</param>
    /// <param name="openMixer">The playback card's mixer, or null when it has none.</param>
    /// <param name="configPlaybackDb">The config's <c>alsa.mixer.playbackDb</c>.</param>
    /// <param name="state">The page's remembered levels for this device, or null.</param>
    public static double? Apply(SavedLevelStore store, string card, Func<IAlsaMixer?> openMixer, double? configPlaybackDb, MixerState? state, Action<string> journal)
    {
        void Say(string line) => journal($"ofdm-fm: {line}");

        SavedLevel? saved = store.Read(card, out string? problem);
        if (problem is not null)
        {
            Say($"Saved level ignored: {problem}");
        }

        if (saved is null)
        {
            return null;
        }

        if (configPlaybackDb is not null)
        {
            Say($"{MixerSetup.PlaybackKey} is set in the config, saved tone level not used");
            return null;
        }

        // A file from before the page's level had a time of its own says only when it was last written.
        if (state?.PlaybackDb is not null && (state.PlaybackWrittenAt ?? state.WrittenAt) is { } page && !(saved.SavedAt > page))
        {
            Say("page level is newer, saved tone level not used");
            return null;
        }

        if (!TransmitLevel.Restore(saved, openMixer, Say))
        {
            return null;
        }

        Say(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"transmit level {saved.TotalDb:0.0} dB, from pdn-ofdm tone"));
        return saved.OwnDb;
    }
}
