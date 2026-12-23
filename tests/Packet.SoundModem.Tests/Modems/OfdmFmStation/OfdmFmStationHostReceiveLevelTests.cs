using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

/// <summary>The host and the receive level: the station hears nothing until the level is set, takes its hiss floor at that level, and keeps it through the largest turn-down.</summary>
public class OfdmFmStationHostReceiveLevelTests
{
    private readonly FakeMixer _card = FakeMixer.Cm108();
    private readonly SoundModemChannel _channel = new(48000);
    private readonly List<string> _trace = [];

    private void Feed(HissSource air, double seconds)
    {
        for (int i = 0; i < (int)Math.Round(seconds * 10); i++)
        {
            _channel.ProcessReceive(air.Noise(0.1));
        }
    }

    [Fact]
    public void The_station_is_given_no_audio_until_the_level_is_set_and_takes_its_floor_there()
    {
        using var host = new OfdmFmStationHost(_channel, new Random(1), new OfdmFmStationHostOptions { RunJobsInline = true });
        var said = new List<string>();
        var setter = new ReceiveLevelSetter(_card, 48000, said.Add);
        host.ReceiveLevel = setter;
        host.TraceLevel = TraceLevel.Detail;
        host.Trace += e => _trace.Add(e.Text);
        var air = new HissSource(_card) { AtZeroDb = -45 };

        Feed(air, 4);
        setter.Ready.Should().BeFalse();
        host.StationForTests.SampleCount.Should().Be(0);

        Feed(air, 2);
        setter.Ready.Should().BeTrue();
        host.StationForTests.SampleCount.Should().BeGreaterThan(0);
        Feed(air, 8);

        // The top of white noise at -24 dBFS, 10 to 16 kHz of 24, is at -30; at the level as found it would be -43.
        _trace.Should().ContainSingle(t => t.StartsWith("Hiss floor ", StringComparison.Ordinal))
            .Which.Should().MatchRegex("^Hiss floor -(29|30|31)(\\.\\d+)? dBFS");
    }

    [Fact]
    public void Carrier_sense_still_works_on_the_old_floor_after_the_largest_turn_down()
    {
        using var host = new OfdmFmStationHost(_channel, new Random(1), new OfdmFmStationHostOptions { RunJobsInline = true });
        host.TraceLevel = TraceLevel.Detail;
        host.Trace += e => _trace.Add(e.Text);
        int Carriers() => _trace.Count(t => t.Contains("a carrier is present", StringComparison.Ordinal));
        var air = new HissSource(null) { AtZeroDb = -24 };
        Feed(air, 10);
        _trace.Should().Contain(t => t.StartsWith("Hiss floor ", StringComparison.Ordinal));

        air.AtZeroDb -= ReceiveLevelSetter.MaxTurnDownDb;
        Feed(air, 3);
        Carriers().Should().Be(0, "hiss 6 dB down is still hiss");

        air.AtZeroDb -= 30;
        Feed(air, 0.3);
        Carriers().Should().BeGreaterThan(0, "a carrier is still seen");
        _trace.Clear();

        air.AtZeroDb += 30;
        Feed(air, 0.3);
        _trace.Should().Contain(t => t.StartsWith("Channel clear", StringComparison.Ordinal), "and seen to go");
    }
}
