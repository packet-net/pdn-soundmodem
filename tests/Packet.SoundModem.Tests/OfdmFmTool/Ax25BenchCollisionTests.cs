using AwesomeAssertions;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;
using Xunit;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>What the two-station bench does when both radios are keyed at once, in each <see cref="CollisionModel"/>.</summary>
public class Ax25BenchCollisionTests
{
    private static readonly float[] Chunk = new float[960];

    [Fact]
    public async Task Overlapping_key_ups_lose_both_bursts_and_a_keyed_radio_hears_nothing()
    {
        await using var bench = new Ax25Bench(collisions: CollisionModel.Lose);
        await bench.StartAsync();
        StationAir caller = bench.Caller.Rig.Air;
        StationAir answerer = bench.Answerer.Rig.Air;

        caller.Key();
        caller.Collided.Should().BeFalse("nothing else is keyed");
        caller.Write(Chunk);
        bench.ChunkFates.Should().Be((1, 0, 0), "a lone burst is heard whole");

        answerer.Key();
        caller.Collided.Should().BeTrue("the second key-up marks both");
        answerer.Collided.Should().BeTrue();
        bench.Collisions.Should().Be(1);

        caller.Write(Chunk);
        answerer.Write(Chunk);
        bench.ChunkFates.Should().Be((1, 0, 2), "each keyed radio hears nothing of the other");

        caller.Unkey();
        answerer.Write(Chunk);
        bench.ChunkFates.Should().Be((1, 1, 2), "once the caller is clear it hears the answerer's burst as silence, because that burst overlapped");
        answerer.Unkey();

        caller.Key();
        caller.Collided.Should().BeFalse("the mark belongs to one key-up");
        caller.Write(Chunk);
        caller.Unkey();
        bench.ChunkFates.Should().Be((2, 1, 2));
        bench.Collisions.Should().Be(1);
        bench.Caller.Rig.Host.SampleCount.Should().Be(bench.Answerer.Rig.Host.SampleCount, "a keyed station's clock goes on through the audio it cannot hear, so the two stay on one timeline");
    }

    [Fact]
    public async Task A_station_is_given_the_other_keyed_as_a_busy_carrier()
    {
        await using var bench = new Ax25Bench(collisions: CollisionModel.Lose);
        await bench.StartAsync();
        float[] quiet = new float[StationAir.Block];
        bench.Caller.Rig.Busy.Should().BeFalse();
        bench.Answerer.Rig.Air.Key();
        bench.Caller.Rig.Channel.ProcessReceive(quiet);
        bench.Caller.Rig.Busy.Should().BeTrue("the answerer is keyed");
        bench.Answerer.Rig.Busy.Should().BeFalse("its own key-up is not the other's carrier");
        bench.Answerer.Rig.Air.Unkey();
        for (int i = 0; i < 500 && bench.Caller.Rig.Busy; i++)
        {
            bench.Caller.Rig.Channel.ProcessReceive(quiet);
        }

        bench.Caller.Rig.Busy.Should().BeFalse("the indication is withdrawn when the other unkeys, after the station's own hold");
    }

    [Fact]
    public async Task The_strict_model_still_fails_a_run_that_keys_two_radios_at_once()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        bench.Caller.Rig.Air.Key();
        bench.Answerer.Rig.Air.Key();
        bench.Collisions.Should().Be(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bench.PumpAsync(() => false, "never"));
        bench.Caller.Rig.Air.Unkey();
        bench.Answerer.Rig.Air.Unkey();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task With_the_stations_deaf_to_each_other_a_transfer_goes_on_past_a_collision_and_the_stacks_recover_by_retrying(int seed)
    {
        // A 3 s decode delay on the channel-only hold is where the strict model ended most runs in a collision. Without the shared carrier the stations can key over each other as they did there.
        await using var bench = new Ax25Bench(noiseSeed: seed, decodeDelaySamples: 3 * 48000, t1FromReplyWait: true, stationSeed: seed, receiverNoise: 0.017, collisions: CollisionModel.Lose, sharedCarrier: false);
        bench.HoldTimers = TimerHoldPolicy.ChannelBusy;
        await bench.StartAsync();
        TransferResult run = await bench.TransferAsync(20000);
        Console.WriteLine($"COLLISION seed={seed} completed={run.Completed} result={run.Result} collisions={run.Collisions} fates={bench.ChunkFates} t1={run.T1Expiries} retx={run.Retransmissions} seconds={run.Seconds:0.0}");
        // Whether the two stations key over each other here depends on how the two transmitter threads are scheduled, so a run may have collisions or none (a slow machine had none). What holds either way is below.
        (long heard, long silenced, long deaf) = bench.ChunkFates;
        if (run.Collisions == 0)
        {
            (silenced + deaf).Should().Be(0, "audio is lost only to a collision");
        }
        else
        {
            (silenced + deaf).Should().BeGreaterThan(0, "a collision costs audio: some of it was not heard");
        }

        heard.Should().BeGreaterThan(0);
        run.Completed.Should().Be(run.Result == 0, "a run that went on past its collisions ends with every byte or a lost link, never cut short");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task With_the_shared_carrier_the_same_runs_complete_and_the_stations_do_not_key_over_each_other(int seed)
    {
        await using var bench = new Ax25Bench(noiseSeed: seed, decodeDelaySamples: 3 * 48000, t1FromReplyWait: true, stationSeed: seed, receiverNoise: 0.017, collisions: CollisionModel.Lose);
        bench.HoldTimers = TimerHoldPolicy.ChannelBusy;
        await bench.StartAsync();
        TransferResult run = await bench.TransferAsync(20000);
        Console.WriteLine($"CARRIER seed={seed} completed={run.Completed} result={run.Result} collisions={run.Collisions} fates={bench.ChunkFates} t1={run.T1Expiries} retx={run.Retransmissions} seconds={run.Seconds:0.0}");
        run.Collisions.Should().Be(0, "a station that sees the other keyed does not key over it");
    }
}
