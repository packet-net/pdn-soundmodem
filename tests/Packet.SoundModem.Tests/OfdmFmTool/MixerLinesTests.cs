using AwesomeAssertions;
using Packet.SoundModem.Audio;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>What the tool says about the daemon's start-up mixer pass, on cards built to order.</summary>
public class MixerLinesTests
{
    [Fact]
    public void Nothing_is_said_when_the_card_has_neither_control_the_pass_switches_off()
    {
        var mixer = new FakeMixer("hw:2", new FakeControl { Name = "Tone Control", On = true });

        MixerSetup.Apply(mixer, new MixerSettings { ForceAgcAndBoostOff = true });

        MixerLines.Line(mixer).Should().BeNull("the pass changed nothing");
    }

    [Fact]
    public void The_pass_is_one_line_naming_the_control_it_switched_off()
    {
        FakeMixer mixer = FakeMixer.Cm108("hw:3");

        MixerSetup.Apply(mixer, new MixerSettings { ForceAgcAndBoostOff = true });

        MixerLines.Line(mixer).Should().Be("Mixer on hw:3: AGC off");
    }

    [Fact]
    public void Both_controls_are_named_once()
    {
        var mixer = new FakeMixer(
            "hw:4",
            new FakeControl { Name = "Auto Gain Control", On = true },
            new FakeControl { Name = "Mic Boost", On = true });

        MixerSetup.Apply(mixer, new MixerSettings { ForceAgcAndBoostOff = true });

        MixerLines.Line(mixer).Should().Be("Mixer on hw:4: AGC off and mic boost off");
    }

    [Fact]
    public void A_card_that_will_not_switch_a_control_off_is_said_so_in_the_same_line()
    {
        var mixer = new FakeMixer(
            "hw:5",
            new FakeControl { Name = "Auto Gain Control", On = true, IgnoresWrites = true },
            new FakeControl { Name = "Mic Boost", On = true });

        MixerSetup.Apply(mixer, new MixerSettings { ForceAgcAndBoostOff = true });

        MixerLines.Line(mixer).Should().Be("Mixer on hw:5: AGC is still on and mic boost off");
    }

    [Fact]
    public void A_level_the_pass_set_is_part_of_what_it_set()
    {
        FakeMixer mixer = FakeMixer.Cm108("hw:3");
        MixerReport report = MixerSetup.Apply(
            mixer,
            new MixerSettings
            {
                ForceAgcAndBoostOff = true,
                CaptureGainDb = 6,
                PlaybackDb = -18,
                Sources = new MixerSources(MixerSource.StateFile, MixerSource.StateFile),
            });

        MixerLines.Line(mixer, report).Should().Be(
            $"Mixer on hw:3: AGC off, capture {MixerSetup.Db(report.Capture!.Decibels!.Value)} dB and playback {MixerSetup.Db(report.Playback!.Decibels!.Value)} dB");
    }

    [Fact]
    public void The_daemons_journal_lines_are_replaced_by_the_one_line_and_the_state_file_is_not_mentioned()
    {
        FakeMixer mixer = FakeMixer.Cm108("hw:3");
        MixerSetup.Apply(mixer, new MixerSettings { ForceAgcAndBoostOff = true });
        string[] daemon = [
            "ptt: serial /dev/ttyUSB0 (rts)",
            "alsa: mixer: page and API changes are remembered in ./mixer-state.json (nothing there yet)",
            "alsa: mixer: hw:3 has Mic, Auto Gain Control, Speaker",
            "alsa: mixer: AGC and mic boost are always off on this station: \"Auto Gain Control\" off; no mic boost control on hw:3",
            "alsa: mixer: Mic capture 5.33 dB of -12.00 to 23.00 dB (left as found), Auto Gain Control off, Speaker playback -17.84 dB of -37.00 to 0.00 dB (left as found)",
            "audio: 48000 Hz on hw:3",
        ];

        IReadOnlyList<string> kept = MixerLines.Collapse(daemon, mixer, report: null);

        kept.Should().Equal(
            "ptt: serial /dev/ttyUSB0 (rts)",
            "Mixer on hw:3: AGC off",
            "audio: 48000 Hz on hw:3");
        kept.Should().NotContain(line => line.Contains("mixer-state.json", StringComparison.Ordinal));
    }
}
