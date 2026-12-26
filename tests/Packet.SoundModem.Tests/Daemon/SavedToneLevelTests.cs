using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Linux;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>Which wins on an OFDM-FM station: the config's level, the station page's, or the one <c>pdn-ofdm tone</c> saved.</summary>
public sealed class SavedToneLevelTests : IDisposable
{
    private static readonly DateTimeOffset Saved = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"pdn-levels-{Guid.NewGuid():N}");
    private readonly List<string> _said = [];
    private readonly FakeMixer _card = FakeMixer.Cm108();

    public SavedToneLevelTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private SavedLevelStore Store => new(_directory, null);

    private double? Apply(double? config = null, MixerState? state = null, SavedLevel? level = null)
    {
        Store.Write(level ?? new SavedLevel("card", "Speaker", -12.6, -12, -0.6, Saved), out _).Should().Be(SavedWhere.Machine);
        return SavedToneLevel.Apply(Store, "card", () => _card, config, state, _said.Add);
    }

    [Fact]
    public void The_saved_level_is_put_on_the_card_and_its_digital_part_returned()
    {
        Apply().Should().Be(-0.6);

        _card.PlaybackDb("Speaker").Should().Be(-12);
        _said.Should().Equal("ofdm-fm: transmit level -12.6 dB, from pdn-ofdm tone");
    }

    [Fact]
    public void A_playback_level_in_the_config_wins()
    {
        Apply(config: -8).Should().BeNull();

        _card.Find("Speaker")!.Playback!.Raw.Should().Be(17, "the card is left to the start-up pass");
        _said.Should().Equal("ofdm-fm: playbackDb is set in the config, saved tone level not used");
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(-1, true)]
    public void The_later_of_the_page_and_the_tone_wins(int pageMinutesLater, bool toneUsed)
    {
        var state = new MixerState { PlaybackDb = -20, PlaybackWrittenAt = Saved.AddMinutes(pageMinutesLater) };

        (Apply(state: state) is not null).Should().Be(toneUsed);

        _said.Should().ContainSingle().Which.Should().Be(
            toneUsed ? "ofdm-fm: transmit level -12.6 dB, from pdn-ofdm tone" : "ofdm-fm: page level is newer, saved tone level not used");
    }

    [Fact]
    public void A_capture_change_on_the_page_does_not_make_its_playback_level_newer()
    {
        var clock = new FakeTimeProvider(Saved.AddMinutes(-5));
        MixerState state = new MixerState().With(new MixerChange { PlaybackDb = -20 }, "d", clock.GetUtcNow());
        clock.Advance(TimeSpan.FromMinutes(10));
        state = state.With(new MixerChange { CaptureGainDb = 3 }, "d", clock.GetUtcNow());

        Apply(state: state).Should().Be(-0.6);
        state.PlaybackWrittenAt.Should().Be(Saved.AddMinutes(-5));
    }

    [Fact]
    public void A_state_file_from_before_the_playback_time_goes_by_when_it_was_written()
    {
        Apply(state: new MixerState { PlaybackDb = -20, WrittenAt = Saved.AddMinutes(1) }).Should().BeNull();
    }

    [Fact]
    public void A_capture_level_alone_on_the_page_does_not_stand_in_the_way()
    {
        Apply(state: new MixerState { CaptureGainDb = 3, WrittenAt = Saved.AddMinutes(1) }).Should().Be(-0.6);
    }

    [Fact]
    public void Nothing_saved_says_and_changes_nothing()
    {
        SavedToneLevel.Apply(Store, "card", () => _card, null, null, _said.Add).Should().BeNull();

        _said.Should().BeEmpty();
        _card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
    }

    [Fact]
    public void A_control_that_has_gone_is_one_line()
    {
        Apply(level: new SavedLevel("card", "PCM", -12, -12, 0, Saved)).Should().BeNull();

        _said.Should().Equal("ofdm-fm: Saved level not used: this card's mixer no longer offers it.");
    }
}
