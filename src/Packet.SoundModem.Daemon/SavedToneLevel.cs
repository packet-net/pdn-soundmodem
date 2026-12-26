using System.Globalization;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Linux;

namespace Packet.SoundModem.Daemon;

/// <summary>
/// The level <c>pdn-ofdm tone</c> saved, on an OFDM-FM station. Where there is one it is the level, for the tool and the service alike; only a <c>playbackDb</c> in the config wins over it. A level set
/// on the station page moves the card's part and is saved, the digital part kept.
/// </summary>
internal sealed class SavedToneLevel
{
    // What a card's mute step reads as is far below this.
    private const double MutedBelowDb = -10000;

    private readonly SavedLevelStore _store;
    private readonly IAlsaMixer? _mixer;
    private readonly Action<string> _say;
    private SavedLevel? _follow;

    private SavedToneLevel(SavedLevelStore store, IAlsaMixer? mixer, Action<string> say, double ownDb, SavedLevel? follow)
    {
        _store = store;
        _mixer = mixer;
        _say = say;
        OwnDb = ownDb;
        _follow = follow;
    }

    /// <summary>The gain, in dB, on everything sent.</summary>
    public double OwnDb { get; }

    /// <summary>
    /// Puts the saved level's card step on the playback card and gives what is to be done with the rest, or null when the config wins or nothing is saved. Says which in one line, and nothing at all on a
    /// machine with no saved level. Call after the start-up mixer pass and before the audio is opened.
    /// </summary>
    /// <param name="store">Where the tool saves.</param>
    /// <param name="card">The playback card's key.</param>
    /// <param name="mixer">The playback card's mixer, or null when it has none.</param>
    /// <param name="config">The config's <c>alsa.mixer</c> section, or null.</param>
    /// <param name="otherCard">The config's <c>alsa.mixer.card</c> names a card that is not the one transmitted through.</param>
    public static SavedToneLevel? Apply(SavedLevelStore store, string card, IAlsaMixer? mixer, AlsaMixerConfig? config, bool otherCard, Action<string> journal)
    {
        void Say(string line) => journal($"ofdm-fm: {line}");

        SavedLevel? saved = store.Read(card, out string? problem);
        if (saved is null && problem is null)
        {
            if (store.AnySaved())
            {
                Say("saved levels exist, none for this sound card");
            }

            return null;
        }

        if (config?.PlaybackDb is not null)
        {
            Say($"{MixerSetup.PlaybackKey} is set in the config, saved tone level not used");
            return null;
        }

        if (saved is null)
        {
            Say($"warning: saved tone level unusable: {problem}; run pdn-ofdm tone");
            return null;
        }

        double quieter = Math.Min(saved.OwnDb, 0);
        string kept = string.Create(CultureInfo.InvariantCulture, $"digital part {quieter:0.0} dB kept");
        bool otherControl = saved.Control is not null && config?.PlaybackControls is { Count: > 0 } named && mixer is not null
            && !string.Equals(MixerSetup.Find(mixer, named), saved.Control, StringComparison.OrdinalIgnoreCase);
        if (saved.Control is not null && (otherCard || otherControl))
        {
            Say($"the config names another mixer {(otherCard ? "card" : "control")}, saved card step not used; {kept}");
            return new SavedToneLevel(store, mixer, Say, quieter, null);
        }

        if (TransmitLevel.Restore(saved, () => mixer) is { } why)
        {
            Say($"warning: saved tone level unusable: {why}; {kept}; run pdn-ofdm tone");
            return new SavedToneLevel(store, mixer, Say, quieter, null);
        }

        Say(string.Create(CultureInfo.InvariantCulture, $"transmit level {saved.TotalDb:0.0} dB, from pdn-ofdm tone"));
        return new SavedToneLevel(store, mixer, Say, saved.OwnDb, saved);
    }

    /// <summary>The station page or API has set the transmit level: the card's part is saved as the card has it now, so that the tool and the next start agree with it.</summary>
    public void PageChanged()
    {
        if (_follow is not { Control: { } control } || _mixer is null)
        {
            return;
        }

        _mixer.Refresh();
        if (!_mixer.TryReadVolume(control, MixerDirection.Playback, out _, out double? read) || read is not double card || card < MutedBelowDb || card == _follow.CardDb)
        {
            return;
        }

        SavedLevel now = _follow with { CardDb = card, TotalDb = Math.Round(card + _follow.OwnDb, 4) };
        SavedWhere where = _store.Write(now, out string why);
        if (where == SavedWhere.Nowhere)
        {
            _say($"saved tone level not updated: {why}");
            return;
        }

        _follow = now;
        _say(string.Create(CultureInfo.InvariantCulture, $"transmit level {now.TotalDb:0.0} dB, saved"));
    }
}
