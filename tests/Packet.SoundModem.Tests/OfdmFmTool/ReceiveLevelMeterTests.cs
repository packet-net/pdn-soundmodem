using AwesomeAssertions;
using Packet.SoundModem.Audio;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>The receive level bar and the log's hints on it. Time is the audio given, so there is no clock.</summary>
public class ReceiveLevelMeterTests
{
    private readonly List<string> _said = [];
    private readonly HissSource _air = new(null) { AtZeroDb = -24 };
    private readonly ReceiveLevelSetter _setter = new(null, 48000, _ => { });
    private readonly ReceiveLevelMeter _meter;

    public ReceiveLevelMeterTests() => _meter = new ReceiveLevelMeter(_setter, 48000, _said.Add);

    private string Row => LiveView.LevelRow(_meter.Reading, 100, colour: false);

    private void Hiss(double seconds) => Feed(_air.Noise(seconds));

    // The audio comes in blocks of 20 ms.
    private void Feed(float[] audio)
    {
        foreach (float[] block in audio.Chunk(960))
        {
            _setter.Process(block);
            _meter.Process(block);
        }
    }

    // What a carrier leaves: quieter, and with the high audio gone.
    private void Signal(double seconds, double dbfs)
    {
        double level = _air.AtZeroDb;
        _air.AtZeroDb = dbfs + 10;
        float[] audio = _air.Noise(seconds);
        _air.AtZeroDb = level;
        float last = 0;
        for (int i = 0; i < audio.Length; i++)
        {
            audio[i] = last += 0.2f * (audio[i] - last);
        }

        Feed(audio);
    }

    private void Start()
    {
        Hiss(6);
        _setter.Ready.Should().BeTrue();
        Hiss(3);
        _meter.Reading.Level.Should().Be(HissLevel.Good);
        _said.Should().BeEmpty("the start has already said the level is good");
    }

    [Fact]
    public void The_window_is_the_one_the_level_is_set_to_at_the_start()
    {
        ReceiveLevelMeter.LowDbfs.Should().Be(-27);
        ReceiveLevelMeter.HighDbfs.Should().Be(-21);
    }

    [Fact]
    public void Nothing_is_measured_before_the_level_is_set()
    {
        _meter.Process(_air.Noise(5));

        _meter.Reading.Should().Be(new LevelReading(null, HissLevel.Finding, false, false));
    }

    [Theory]
    [InlineData(-41, "low", "Receive level low (hiss at -41 dBFS): turn the radio's volume up")]
    [InlineData(-14, "high", "Receive level high (hiss at -14 dBFS): turn the radio's volume down")]
    public void A_turn_of_the_volume_shows_within_a_second_and_is_said_once(double to, string word, string line)
    {
        Start();
        Console.WriteLine(Row);

        _air.AtZeroDb = to;
        Hiss(0.8);
        Row.Should().Contain($" {word}");
        _meter.Reading.HissDbfs.Should().BeApproximately(to, 2.5);
        _said.Should().BeEmpty("it has not lasted");

        Hiss(30);
        Console.WriteLine(Row);
        _said.Should().Equal(line);

        _air.AtZeroDb = -23;
        Hiss(30);
        _said.Should().Equal(line, "Receive level good (hiss at -23 dBFS)");
    }

    [Fact]
    public void A_turn_down_the_station_takes_for_a_carrier_is_still_followed()
    {
        Start();

        _air.AtZeroDb = -40;
        Hiss(0.1);
        _meter.Busy(true);
        Hiss(1.2);

        _meter.Reading.Held.Should().BeFalse();
        _meter.Reading.HissDbfs.Should().BeApproximately(-40, 1.5);
    }

    [Fact]
    public void The_reading_is_held_over_signals()
    {
        Start();
        double before = _meter.Reading.HissDbfs!.Value;

        // A carrier the station has not made anything of yet, then a burst it reads.
        Signal(0.3, -34);
        _meter.Busy(true);
        Signal(1, -34);
        _meter.Receiving(true);
        Hiss(6);

        _meter.Reading.Held.Should().BeTrue();
        _meter.Reading.HissDbfs.Should().BeApproximately(before, 0.5);
        Row.Should().Contain("good, held");
        _said.Should().BeEmpty();

        _meter.Receiving(false);
        _meter.Busy(false);
        Hiss(0.5);
        _meter.Reading.Held.Should().BeFalse();
    }

    [Fact]
    public void The_reading_is_held_while_sending_and_the_thump_after_it_is_not_heard()
    {
        Start();

        _meter.Keyed();
        _meter.Reading.Held.Should().BeTrue();
        Feed([.. Enumerable.Repeat(1f, 9600)]);

        _meter.Reading.Clipping.Should().BeFalse();
        _meter.Reading.Held.Should().BeTrue();
        Hiss(1);
        _meter.Reading.Held.Should().BeFalse();
        _meter.Reading.Level.Should().Be(HissLevel.Good);
    }

    [Fact]
    public void A_level_at_the_edge_does_not_flap()
    {
        Start();

        for (int i = 0; i < 6; i++)
        {
            _air.AtZeroDb = i % 2 == 0 ? -27.5 : -26.5;
            Hiss(10);
        }

        _said.Should().BeEmpty("a good level stays good until it is 1 dB outside");

        _air.AtZeroDb = -29;
        Hiss(10);
        for (int i = 0; i < 6; i++)
        {
            _air.AtZeroDb = i % 2 == 0 ? -27.5 : -28.5;
            Hiss(10);
        }

        _said.Should().ContainSingle().Which.Should().StartWith("Receive level low");
    }

    [Fact]
    public void Clipping_shows_on_a_signal_too_and_clears()
    {
        Start();
        _meter.Receiving(true);
        float[] audio = _air.Noise(0.1);
        Array.Fill(audio, 1f, 100, 5);
        Feed(audio);

        Console.WriteLine(Row);
        Row.Should().Contain("clipping");
        LiveView.LevelRow(_meter.Reading, 100, colour: true).Should().Contain("\e[31mclipping");

        Hiss(2.5);
        Row.Should().NotContain("clipping");
    }

    [Fact]
    public void A_carrier_that_silences_the_receiver_is_not_a_closed_squelch()
    {
        Start();

        _meter.Busy(true);
        _air.AtZeroDb = -64;
        Hiss(20);
        _meter.Busy(false);
        _meter.Receiving(true);
        Hiss(20);
        _meter.Receiving(false);
        _air.AtZeroDb = -24;
        Hiss(1);

        _said.Should().BeEmpty();
        _meter.Reading.Should().Match<LevelReading>(r => r.Level == HissLevel.Good && !r.Held);
    }

    [Theory]
    [InlineData(-6)]
    [InlineData(-3)]
    [InlineData(3)]
    [InlineData(20)]
    public void A_volume_so_high_that_the_hiss_clips_reads_high(double to)
    {
        Start();

        _air.AtZeroDb = to;
        Hiss(1);
        _meter.Reading.Should().Match<LevelReading>(r => r.Level == HissLevel.High && r.Clipping && !r.Held);
        _meter.Reading.HissDbfs.Should().BeGreaterThan(-8);

        Hiss(20);
        _said.Should().ContainSingle().Which.Should().StartWith("Receive level high (hiss at -").And.EndWith("turn the radio's volume down");

        _air.AtZeroDb = -24;
        Hiss(1);
        _meter.Reading.Should().Match<LevelReading>(r => r.Level == HissLevel.Good && !r.Held);
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(20)]
    public void A_volume_that_clips_from_the_start_is_followed_down(double from)
    {
        _air.AtZeroDb = from;
        Hiss(26);
        _setter.Ready.Should().BeTrue();
        _meter.Reading.Level.Should().Be(HissLevel.High);
        _said.Should().ContainSingle().Which.Should().StartWith("Receive level high");

        _air.AtZeroDb = -24;
        Hiss(2);
        _meter.Reading.Should().Match<LevelReading>(r => r.Level == HissLevel.Good && !r.Held);

        Hiss(6);
        _meter.Reading.HissDbfs.Should().BeApproximately(-24, 0.5);
        _said.Skip(1).Should().Equal("Receive level good (hiss at -24 dBFS)");
    }

    [Fact]
    public void A_carrier_the_station_no_longer_calls_busy_is_not_learned_as_hiss()
    {
        Start();

        _meter.Busy(true);
        Signal(60, -34);
        _meter.Busy(false);
        Signal(60, -34);

        _meter.Reading.Held.Should().BeTrue();
        _meter.Reading.HissDbfs.Should().BeApproximately(-24, 0.5);
        Hiss(0.5);
        _meter.Reading.Held.Should().BeFalse();
        _said.Should().BeEmpty();
    }

    [Fact]
    public void Hiss_is_found_again_within_two_seconds_when_a_carrier_was_learned_first()
    {
        Hiss(6);
        _setter.Ready.Should().BeTrue();
        _meter.Reading.HissDbfs.Should().NotBeNull();

        // A meter that has heard nothing but the carrier.
        var meter = new ReceiveLevelMeter(_setter, 48000, _said.Add);
        float last = 0;
        _air.AtZeroDb = -24;
        meter.Process([.. _air.Noise(2).Select(x => last += 0.2f * (x - last))]);
        meter.Reading.HissDbfs.Should().BeLessThan(-30);

        meter.Process(_air.Noise(2));

        meter.Reading.Held.Should().BeFalse();
        meter.Reading.Level.Should().Be(HissLevel.Good);
        _said.Should().BeEmpty();
    }

    [Fact]
    public void A_squelch_that_closes_is_said_once_and_so_is_its_opening()
    {
        Start();

        Feed(new float[48000 * 20]);
        Row.Should().Contain("no hiss").And.NotContain("#");
        _said.Should().Equal(ReceiveLevelSetter.NoNoiseLine);

        Hiss(10);
        _said.Should().Equal(ReceiveLevelSetter.NoNoiseLine, "Receive level good (hiss at -24 dBFS)");
    }

    [Fact]
    public void A_squelch_closed_from_the_start_is_not_said_twice()
    {
        Feed(new float[48000 * 40]);

        _setter.HeardSilence.Should().BeTrue();
        _meter.Reading.Level.Should().Be(HissLevel.None);
        _said.Should().BeEmpty();
    }

    [Fact]
    public void The_bar_ends_between_its_marks_when_the_level_is_good()
    {
        static string Bar(double db, HissLevel level) => LiveView.LevelRow(new LevelReading(db, level, false, false), 100, false).Split('[')[1];

        Bar(-24, HissLevel.Good).Should().Be("######################|##..|..............]");
        Bar(-41, HissLevel.Low).Should().Be("#############.........|....|..............]");
        Bar(-9, HissLevel.High).Should().Be("######################|####|########......]");
        LiveView.LevelRow(null, 100, false).Should().Be("RX level not measured");
        LiveView.LevelRow(new LevelReading(-24, HissLevel.Good, false, false), 80, false).Should().HaveLength(73);
    }
}
