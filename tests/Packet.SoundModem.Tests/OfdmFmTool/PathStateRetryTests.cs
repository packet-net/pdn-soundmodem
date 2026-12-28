using AwesomeAssertions;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// Path state logged against the AX.25 retries (packet-net/pdn-soundmodem#1016, for #1009): every T1 expiry carries the retry count and the modem's path state at that moment.
/// </summary>
public class PathStateRetryTests
{
    private static bool Expiry(string line, string path) =>
        line.StartsWith("Link to", StringComparison.Ordinal) && line.Contains("T1 expiry", StringComparison.Ordinal) && line.Contains($"path {path}", StringComparison.Ordinal);

    [Fact]
    public async Task A_cut_path_shows_being_queried_beside_the_retries()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 20000, null, stop.Token);
        await bench.PumpAsync(() => bench.Caller.Link.Said.Contains("Connected to M0XYZ-1"), "the connection");

        // The answering station goes off the air: nothing answers the caller now, and the modem asks whether the path is still there.
        bench.Answerer.Rig.StopTransmitter();
        await bench.PumpAsync(
            () => calling.IsCompleted || bench.Caller.Link.Said.Any(line => Expiry(line, "being queried")),
            "a T1 expiry while the path is being queried");

        bench.Caller.Link.Said.Should().Contain(
            line => Expiry(line, "being queried"),
            "a cut path is being queried beside the retries");
        stop.Cancel();
        await answering;
    }

    [Fact]
    public async Task A_collision_shows_up_beside_the_retries()
    {
        await using var bench = new Ax25Bench();
        await bench.StartAsync();

        // One answering burst is buried in noise: the caller hears a signal, cannot read it and retries, but the path itself is still there and stays up.
        bench.NoiseFor = (side, keyup) => ReferenceEquals(side, bench.Answerer) && keyup == 3 ? 100 : 0;
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token);
        Task<int> calling = bench.Caller.Link.CallAsync("M0XYZ-1", 20000, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the transfer");

        (await calling).Should().Be(0);
        bench.Caller.Link.Said.Should().Contain(
            line => Expiry(line, "up"),
            "a lost burst on a path that is still heard is a retry with the path up");
        stop.Cancel();
        await answering;
    }
}
