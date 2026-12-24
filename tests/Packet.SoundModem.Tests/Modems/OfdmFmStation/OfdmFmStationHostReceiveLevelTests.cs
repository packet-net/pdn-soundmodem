using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Audio;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

/// <summary>The host and the receive level: the station hears nothing until the level is set, takes its hiss floor at that level, and keeps carrier sense through the largest turn-down.</summary>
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

    // The library itself, on its own sample clock: ten minutes of hiss, a turn-down, a transmission of its own (a Skip), then a carrier.
    private static bool CarrierSeenAfter(double turnDownDb, double hissAfterSeconds)
    {
        var station = new M0LTE.OfdmFm.Station(new Random(1), true);
        var trace = new List<string>();
        station.TraceLevel = TraceLevel.Detail;
        station.Trace += e => trace.Add(e.Text);
        var air = new HissSource(null) { AtZeroDb = -24 };
        void Push(double seconds)
        {
            for (int i = 0; i < (int)Math.Round(seconds * 10); i++)
            {
                station.Push(air.Noise(0.1));
            }
        }

        Push(600);
        trace.Should().Contain(t => t.StartsWith("Hiss floor ", StringComparison.Ordinal));
        air.AtZeroDb -= turnDownDb;
        station.Skip(48000);
        trace.Clear();
        Push(hissAfterSeconds);
        trace.Should().NotContain(t => t.Contains("a carrier is present", StringComparison.Ordinal), "hiss turned down is still hiss");

        air.AtZeroDb -= 30;
        Push(0.1);
        return trace.Any(t => t.Contains("a carrier is present", StringComparison.Ordinal));
    }

    [Fact]
    public void The_largest_turn_down_leaves_carrier_sense_working_after_a_transmission() =>
        CarrierSeenAfter(ReceiveLevelSetter.MaxTurnDownDb, hissAfterSeconds: 1).Should().BeTrue();

    [Fact]
    public void Six_dB_comes_back_because_the_library_floor_follows_the_turn_down() =>
        CarrierSeenAfter(6, hissAfterSeconds: 30).Should().BeTrue();

    private sealed class KeyedAir(SoundModemChannel channel, HissSource air) : IAudioOutput
    {
        public int SampleRate => 48000;

        // What the card hears while the channel is keyed: the channel hands it on as a keyed block.
        public void Write(ReadOnlySpan<float> samples) => channel.ProcessReceive(air.Noise(0.1));

        public void Drain()
        {
        }
    }

    private async Task TransmitAsync(HissSource air)
    {
        using var stop = new CancellationTokenSource();
        int keyed = 0;
        _channel.KeyedReceiveBlock += _ => keyed++;
        Task loop = _channel.RunTransmitterAsync(new KeyedAir(_channel, air), new NullPtt(), stop.Token);
        await _channel.EnqueueTransmit(_ => new float[4800], ownsChannelTiming: true).WaitAsync(TimeSpan.FromSeconds(60));
        await stop.CancelAsync();
        await loop.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        keyed.Should().BeGreaterThan(0, "the test keyed the channel");
    }

    [Fact]
    public async Task A_keyed_block_while_the_level_is_being_set_gives_the_station_nothing()
    {
        using var host = new OfdmFmStationHost(_channel, new Random(1), new OfdmFmStationHostOptions { RunJobsInline = true });
        var setter = new ReceiveLevelSetter(_card, 48000, _ => { });
        host.ReceiveLevel = setter;

        await TransmitAsync(new HissSource(_card) { AtZeroDb = -32 });

        setter.Ready.Should().BeFalse();
        host.StationForTests.SampleCount.Should().Be(0);
    }

    [Fact]
    public async Task The_host_tells_the_setter_of_its_transmissions_so_a_thump_after_one_is_not_clipping()
    {
        using var host = new OfdmFmStationHost(_channel, new Random(1), new OfdmFmStationHostOptions { RunJobsInline = true });
        var said = new List<string>();
        host.ReceiveLevel = new ReceiveLevelSetter(_card, 48000, said.Add);
        var air = new HissSource(_card) { AtZeroDb = -32 };
        Feed(air, 5);

        for (int i = 0; i < 4; i++)
        {
            await TransmitAsync(air);
            float[] second = air.Noise(1);
            second.AsSpan(0, 20).Fill(-1f);
            _channel.ProcessReceive(second);
        }

        _card.CaptureDb("Mic").Should().Be(8);
        said.Should().ContainSingle();
    }
}
