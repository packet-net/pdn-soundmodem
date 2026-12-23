using AwesomeAssertions;
using Packet.SoundModem.Audio;

namespace Packet.SoundModem.Tests.Audio;

/// <summary>The receive level set at start from the receiver's hiss, on a fake card and fake audio.</summary>
public class ReceiveLevelSetterTests
{
    private readonly List<string> _said = [];

    // The bench CM108: capture -12 to 23 dB in 1 dB steps, left at 8 dB.
    private readonly FakeMixer _card = FakeMixer.Cm108();

    private ReceiveLevelSetter Setter(IAlsaMixer? mixer, Func<bool>? operatorSet = null) => new(mixer, 48000, _said.Add, operatorSet);

    private (ReceiveLevelSetter Setter, HissSource Air) Start(double atZeroDb, Func<bool>? operatorSet = null) =>
        (Setter(_card, operatorSet), new HissSource(_card) { AtZeroDb = atZeroDb });

    private double Capture => _card.CaptureDb("Mic")!.Value;

    [Fact]
    public void Hiss_too_quiet_is_brought_up_to_the_target()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-44);

        air.Feed(setter, 6);

        setter.Ready.Should().BeTrue();
        Capture.Should().Be(20);
        _said.Should().Equal("Receive level set: capture 20 dB (hiss at -24 dBFS)");
    }

    [Fact]
    public void Hiss_too_loud_is_brought_down_to_the_target()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-15);

        air.Feed(setter, 6);

        Capture.Should().Be(-9);
        _said.Should().Equal("Receive level set: capture -9 dB (hiss at -24 dBFS)");
    }

    [Fact]
    public void Hiss_so_loud_that_it_clips_is_still_brought_to_the_target()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-14);
        _card.TrySetDb("Mic", MixerDirection.Capture, 23);

        air.Feed(setter, 10);

        setter.Ready.Should().BeTrue();
        (air.AtZeroDb + Capture).Should().BeInRange(-27, -21);
        _said.Should().ContainSingle().Which.Should().StartWith("Receive level set: capture ");
    }

    [Theory]
    [InlineData(-34)]
    [InlineData(-30)]
    public void Hiss_within_3_dB_of_the_target_is_left_alone(double atZeroDb)
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(atZeroDb);

        air.Feed(setter, 6);

        Capture.Should().Be(8);
        _said.Should().Equal($"Receive level good: capture 8 dB (hiss at {atZeroDb + 8} dBFS)");
    }

    [Theory]
    [InlineData(-200.0)]
    [InlineData(-80.0)]
    public void Silence_or_a_closed_squelch_is_said_once_and_the_level_left(double atZeroDb)
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(atZeroDb);

        air.Feed(setter, 3.9);
        setter.Ready.Should().BeFalse("the listening is 4 s after 0.2 s of settling");
        air.Feed(setter, 8);

        setter.Ready.Should().BeTrue();
        Capture.Should().Be(8);
        _said.Should().Equal("No receiver noise heard: open the squelch, or check the audio lead");
    }

    [Fact]
    public void A_tone_is_not_taken_for_hiss()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-18);

        for (int i = 0; i < 101; i++)
        {
            setter.Process(air.Tone(0.1));
        }

        setter.Ready.Should().BeFalse("it waits for hiss, 10 s after settling");
        setter.Process(air.Tone(0.1));
        setter.Ready.Should().BeTrue();
        Capture.Should().Be(8);
        _said.Should().Equal("Receive level not set: the audio is not steady noise");
    }

    [Fact]
    public void Noise_that_will_not_hold_still_is_not_set_from()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(0);

        for (int i = 0; i < 110; i++)
        {
            air.AtZeroDb = i % 2 == 0 ? -45 : -35;
            setter.Process(air.Noise(0.1));
        }

        Capture.Should().Be(8);
        _said.Should().Equal("Receive level not set: the audio is not steady noise");
    }

    [Fact]
    public void A_carrier_at_start_that_quiets_the_receiver_is_passed_over_for_the_hiss_after_it()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-70 + 20);
        air.Feed(setter, 2.5);
        air.AtZeroDb = -32;

        air.Feed(setter, 3);

        Capture.Should().Be(8);
        _said.Should().Equal("Receive level good: capture 8 dB (hiss at -24 dBFS)");
    }

    [Fact]
    public void A_loud_tone_burst_at_start_is_passed_over_for_the_hiss_after_it()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-12);
        for (int i = 0; i < 25; i++)
        {
            setter.Process(air.Tone(0.1));
        }

        air.AtZeroDb = -32;
        air.Feed(setter, 3);
        setter.Ready.Should().BeFalse("the tone is still within the last four seconds");
        air.Feed(setter, 2);

        Capture.Should().Be(8);
        _said.Should().Equal("Receive level good: capture 8 dB (hiss at -24 dBFS)");
    }

    [Fact]
    public void A_card_with_no_capture_control_is_said_to_be_too_quiet()
    {
        var mixer = new FakeMixer("hw:1", new FakeControl { Name = "Auto Gain Control", On = false });
        ReceiveLevelSetter setter = Setter(mixer);

        new HissSource(null) { AtZeroDb = -40 }.Feed(setter, 6);

        setter.Ready.Should().BeTrue();
        _said.Should().Equal("Receive level: hiss is too quiet at -40 dBFS and there is no capture control to set");
    }

    [Fact]
    public void A_card_with_no_mixer_is_said_to_be_too_loud()
    {
        ReceiveLevelSetter setter = Setter(null);

        new HissSource(null) { AtZeroDb = -12 }.Feed(setter, 6);

        _said.Should().Equal("Receive level: hiss is too loud at -12 dBFS and there is no capture control to set");
    }

    [Fact]
    public void A_control_at_its_maximum_is_said_so()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-55);

        air.Feed(setter, 8);

        setter.Ready.Should().BeTrue();
        Capture.Should().Be(23);
        _said.Should().Equal("Receive level: hiss is too quiet at -32 dBFS with capture at its maximum, 23 dB");
    }

    [Fact]
    public void A_control_at_its_minimum_is_said_so()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(0);
        _card.TrySetDb("Mic", MixerDirection.Capture, -12);

        air.Feed(setter, 6);

        Capture.Should().Be(-12);
        _said.Should().Equal("Receive level: hiss is too loud at -12 dBFS with capture at its minimum, -12 dB");
    }

    [Fact]
    public void A_control_that_will_not_be_written_is_said_so()
    {
        var mixer = new FakeMixer("hw:1", new FakeControl
        {
            Name = "Mic",
            Capture = new FakeLevel { Min = 0, Max = 35, Raw = 20, MinDb = -12, MaxDb = 23 },
            RefusesWrites = true,
        });
        ReceiveLevelSetter setter = Setter(mixer);

        new HissSource(null) { AtZeroDb = -40 }.Feed(setter, 6);

        _said.Should().Equal("Receive level: hiss is too quiet at -40 dBFS and the capture control would not move");
    }

    [Fact]
    public void An_operator_set_level_is_left_alone()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-40, operatorSet: () => true);

        air.Feed(setter, 6);

        setter.Ready.Should().BeTrue();
        Capture.Should().Be(8);
        _said.Should().Equal("Receive level left as set: capture 8 dB (hiss at -32 dBFS)");

        for (int i = 0; i < 6; i++)
        {
            Clip(setter, air);
        }

        Capture.Should().Be(8, "not turned down either");
        _said.Skip(1).Should().Equal("Receive audio clipping: turn the receive level down");
    }

    // One second with 20 samples at full scale in it.
    private static void Clip(ReceiveLevelSetter setter, HissSource air)
    {
        float[] second = air.Noise(1);
        for (int i = 0; i < 20; i++)
        {
            second[i * 100] = i % 2 == 0 ? 32767f / 32768 : -1f;
        }

        setter.Process(second);
    }

    private (ReceiveLevelSetter Setter, HissSource Air) Settled()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-32);
        air.Feed(setter, 4.2);
        setter.Ready.Should().BeTrue();
        _said.Clear();
        return (setter, air);
    }

    [Fact]
    public void Clipping_turns_down_one_step_only_after_three_clipped_seconds()
    {
        (ReceiveLevelSetter setter, HissSource air) = Settled();

        Clip(setter, air);
        air.Feed(setter, 1);
        Clip(setter, air);
        Capture.Should().Be(8);
        _said.Should().BeEmpty();

        Clip(setter, air);

        Capture.Should().Be(5);
        _said.Should().Equal("Receive audio clipping: capture turned down to 5 dB");

        // The seconds straight after a step are not counted.
        for (int i = 0; i < 5; i++)
        {
            Clip(setter, air);
        }

        Clip(setter, air);
        Clip(setter, air);
        Capture.Should().Be(5);
    }

    [Fact]
    public void Clipped_seconds_far_apart_change_nothing()
    {
        (ReceiveLevelSetter setter, HissSource air) = Settled();

        for (int i = 0; i < 8; i++)
        {
            Clip(setter, air);
            air.Feed(setter, 30);
        }

        Capture.Should().Be(8);
        _said.Should().BeEmpty();
    }

    [Fact]
    public void A_few_samples_at_full_scale_are_not_clipping()
    {
        (ReceiveLevelSetter setter, HissSource air) = Settled();

        for (int i = 0; i < 20; i++)
        {
            float[] second = air.Noise(1);
            second.AsSpan(0, 9).Fill(-1f);
            setter.Process(second);
        }

        Capture.Should().Be(8);
    }

    [Fact]
    public void Turning_down_stops_at_3_dB_and_nothing_is_ever_turned_up()
    {
        (ReceiveLevelSetter setter, HissSource air) = Settled();

        for (int i = 0; i < 40; i++)
        {
            Clip(setter, air);
        }

        Capture.Should().Be(5);
        _said.Should().Equal(
            "Receive audio clipping: capture turned down to 5 dB",
            "Receive audio still clipping: restart to set the level again");

        air.AtZeroDb = -60;
        air.Feed(setter, 60);
        air.AtZeroDb = -200;
        air.Feed(setter, 60);
        Capture.Should().Be(5);
        _said.Should().HaveCount(2);
    }

    // Speech on the channel: 1.5 s of uneven audio, then a 1.2 s pause in which the receiver is quiet, over and over.
    private void Speech(ReceiveLevelSetter setter, HissSource air, double pauseDbfs)
    {
        for (int i = 0; i < 270; i++)
        {
            air.AtZeroDb = (i % 27 < 15 ? (i % 2 == 0 ? -30 : -38) : pauseDbfs) - Capture;
            setter.Process(air.Noise(0.1));
        }
    }

    [Theory]
    [InlineData(-50)]
    [InlineData(-46)]
    public void The_pauses_in_speech_are_not_taken_for_hiss(double pauseDbfs)
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(0);

        Speech(setter, air, pauseDbfs);

        setter.Ready.Should().BeTrue();
        Capture.Should().Be(8);
        _said.Should().Equal("Receive level not set: the channel is not idle");
    }

    [Fact]
    public void A_carrier_residual_too_quiet_to_be_made_usable_leaves_the_level()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-62);

        air.Feed(setter, 6);

        Capture.Should().Be(8);
        _said.Should().Equal("Receive level: hiss is too quiet at -54 dBFS, more than capture can make up; left at 8 dB");
    }

    [Fact]
    public void One_raise_is_12_dB_and_a_carrier_that_then_goes_is_followed_back_down()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-54);
        air.Feed(setter, 4.2);
        Capture.Should().Be(20, "one raise is at most 12 dB");
        setter.Ready.Should().BeFalse();

        air.AtZeroDb = -32;
        air.Feed(setter, 6);

        Capture.Should().Be(8);
        _said.Should().Equal("Receive level set: capture 8 dB (hiss at -24 dBFS)");
    }

    [Fact]
    public void A_further_raise_needs_hiss_where_the_first_should_have_put_it()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-54);
        air.Feed(setter, 4.2);
        Capture.Should().Be(20);

        air.AtZeroDb = -64;
        air.Feed(setter, 6);

        Capture.Should().Be(8, "back to the level as found");
        _said.Should().Equal("Receive level not set: the channel is not idle; left at 8 dB");
    }

    [Fact]
    public void Audio_that_turns_unsteady_after_a_change_puts_the_level_back_and_prints_no_unmeasured_level()
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(-44);
        air.Feed(setter, 4.2);
        Capture.Should().Be(20);

        for (int i = 0; i < 60; i++)
        {
            air.AtZeroDb = i % 2 == 0 ? -45 : -35;
            setter.Process(air.Noise(0.1));
        }

        Capture.Should().Be(8);
        _said.Should().Equal("Receive level not set: the audio is not steady noise; left at 8 dB");
    }

    [Fact]
    public void A_card_that_takes_writes_and_does_not_act_is_said_to_be_still_too_quiet()
    {
        var mixer = new FakeMixer("hw:1", new FakeControl
        {
            Name = "Mic",
            Capture = new FakeLevel { Min = 0, Max = 35, Raw = 12, MinDb = -12, MaxDb = 23 },
            IgnoresWrites = true,
        });
        ReceiveLevelSetter setter = Setter(mixer);

        new HissSource(null) { AtZeroDb = -34 }.Feed(setter, 12);

        _said.Should().Equal("Receive level: hiss is still too quiet at -34 dBFS, capture left at 0 dB");
    }

    [Theory]
    [InlineData(-53, "Receive level left as set: capture 8 dB (hiss at -45 dBFS), too quiet: carrier detection may not work")]
    [InlineData(-18, "Receive level left as set: capture 8 dB (hiss at -10 dBFS), too loud: strong signals may clip")]
    public void An_operator_level_outside_the_working_range_is_said_so(double atZeroDb, string line)
    {
        (ReceiveLevelSetter setter, HissSource air) = Start(atZeroDb, operatorSet: () => true);

        air.Feed(setter, 6);

        Capture.Should().Be(8);
        _said.Should().Equal(line);
    }

    [Fact]
    public void Thumps_in_the_half_second_after_a_transmission_are_not_clipping()
    {
        (ReceiveLevelSetter setter, HissSource air) = Settled();

        for (int i = 0; i < 6; i++)
        {
            setter.NoteTransmission();
            Clip(setter, air);
        }

        Capture.Should().Be(8);

        // The same samples with no transmission before them do count.
        for (int i = 0; i < 3; i++)
        {
            Clip(setter, air);
        }

        Capture.Should().Be(5);
    }

    [Theory]
    [InlineData(8.0)]
    [InlineData(23.0)]
    public void A_card_whose_steps_are_too_coarse_to_stay_within_the_bound_is_not_turned_down(double maxDb)
    {
        // Five steps from -12 dB: 4 dB each (3 dB rounds to one of them, past the bound) or 7 dB each (3 dB rounds to none).
        var mixer = new FakeMixer("hw:1", new FakeControl
        {
            Name = "Mic",
            Capture = new FakeLevel { Min = 0, Max = 5, Raw = 5, MinDb = -12, MaxDb = maxDb },
        });
        ReceiveLevelSetter setter = Setter(mixer);
        var air = new HissSource(null) { AtZeroDb = -24 };
        air.Feed(setter, 4.2);
        _said.Clear();

        for (int i = 0; i < 6; i++)
        {
            Clip(setter, air);
        }

        mixer.CaptureDb("Mic").Should().Be(maxDb);
        _said.Should().Equal("Receive audio clipping: turn the radio's receive audio down");
    }
}
