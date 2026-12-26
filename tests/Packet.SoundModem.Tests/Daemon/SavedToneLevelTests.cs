using AwesomeAssertions;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Linux;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>The level <c>pdn-ofdm tone</c> saved on an OFDM-FM station: the config's wins over it, and the station page moves its card part.</summary>
public sealed class SavedToneLevelTests : IDisposable
{
    private static readonly SavedLevel Tone = new("card", "Speaker", -12.6, -12, -0.6);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"pdn-levels-{Guid.NewGuid():N}");
    private readonly List<string> _said = [];
    private readonly FakeMixer _card = FakeMixer.Cm108();

    public SavedToneLevelTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private SavedLevelStore Store => new(_directory, null);

    private SavedToneLevel? Apply(AlsaMixerConfig? config = null, bool otherCard = false, SavedLevel? level = null)
    {
        Store.Write(level ?? Tone, out _).Should().Be(SavedWhere.Machine);
        return SavedToneLevel.Apply(Store, "card", _card, config, otherCard, _said.Add);
    }

    [Fact]
    public void The_saved_level_is_put_on_the_card_and_its_digital_part_given()
    {
        Apply()!.OwnDb.Should().Be(-0.6);

        _card.PlaybackDb("Speaker").Should().Be(-12);
        _said.Should().Equal("ofdm-fm: transmit level -12.6 dB, from pdn-ofdm tone");
    }

    [Fact]
    public void A_playback_level_in_the_config_wins()
    {
        Apply(new AlsaMixerConfig { PlaybackDb = -8 }).Should().BeNull();

        _card.Find("Speaker")!.Playback!.Raw.Should().Be(17, "the card is left to the start-up pass");
        _said.Should().Equal("ofdm-fm: playbackDb is set in the config, saved tone level not used");
    }

    [Fact]
    public void Nothing_saved_says_and_changes_nothing()
    {
        SavedToneLevel.Apply(Store, "card", _card, null, false, _said.Add).Should().BeNull();

        _said.Should().BeEmpty();
        _card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
    }

    [Fact]
    public void Levels_for_other_cards_only_are_said()
    {
        Store.Write(Tone, out _);

        SavedToneLevel.Apply(Store, "another", _card, null, false, _said.Add).Should().BeNull();

        _said.Should().Equal("ofdm-fm: saved levels exist, none for this sound card");
    }

    [Theory]
    [InlineData("PCM", -0.6, -0.6)]
    [InlineData("PCM", 0.4, 0)]
    public void A_control_that_has_gone_keeps_only_what_turns_down(string control, double own, double kept)
    {
        Apply(level: Tone with { Control = control, OwnDb = own })!.OwnDb.Should().Be(kept);

        _card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
        _said.Should().ContainSingle().Which.Should().StartWith("ofdm-fm: warning: saved tone level unusable: this card's mixer no longer offers it");
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_a_warning()
    {
        File.WriteAllText(Path.Combine(_directory, SavedLevelStore.FileName("card")), "not json");

        SavedToneLevel.Apply(Store, "card", _card, null, false, _said.Add).Should().BeNull();

        _said.Should().ContainSingle().Which.Should().StartWith("ofdm-fm: warning: saved tone level unusable: cannot read ");
    }

    [Fact]
    public void A_config_naming_another_card_or_control_leaves_the_card_alone()
    {
        Apply(otherCard: true)!.OwnDb.Should().Be(-0.6);
        Apply(new AlsaMixerConfig { PlaybackControls = ["PCM"] })!.OwnDb.Should().Be(-0.6);

        _card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
        _said.Should().Equal(
            "ofdm-fm: the config names another mixer card, saved card step not used; digital part -0.6 dB kept",
            "ofdm-fm: the config names another mixer control, saved card step not used; digital part -0.6 dB kept");
    }

    [Fact]
    public void A_level_set_on_the_page_moves_the_card_part_and_is_saved_with_the_digital_part_kept()
    {
        SavedToneLevel tone = Apply()!;
        var runtime = MixerRuntime.Start(_card, null, Path.Combine(_directory, "soundmodem.json"), "d", _ => { }, out _)!;
        runtime.PlaybackSet = tone.PageChanged;

        runtime.Apply(new MixerChange { PlaybackDb = -20 }, persist: false);
        runtime.Apply(new MixerChange { CaptureGainDb = 3 }, persist: true);
        Store.Read("card", out _).Should().Be(Tone, "a one-run try and the capture gain save nothing");

        runtime.Apply(new MixerChange { PlaybackDb = -18 }, persist: true);

        Store.Read("card", out _).Should().Be(Tone with { CardDb = -18, TotalDb = -18.6 });
        tone.OwnDb.Should().Be(-0.6);
        _said[^1].Should().Be("ofdm-fm: transmit level -18.6 dB, saved");
    }

    [Fact]
    public void Without_a_state_file_one_in_the_way_is_not_read()
    {
        string config = Path.Combine(_directory, "soundmodem.json");
        File.WriteAllText(Path.Combine(_directory, MixerStateFile.DefaultName), "{\"device\":\"d\",\"playbackDb\":-30}");

        MixerRuntime.Start(_card, _card, null, config, "d", _said.Add, out _, useStateFile: false);

        _card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
    }
}
