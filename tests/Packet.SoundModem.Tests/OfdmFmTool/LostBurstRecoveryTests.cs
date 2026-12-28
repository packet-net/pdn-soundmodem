using AwesomeAssertions;
using Packet.Ax25;
using Packet.Ax25.Session;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>What a connected link does when the peer says it could not decode a burst (M0LTE.OfdmFm#214). Two whole stations on the bench's clocks; a spoilt burst is one whose header is heard and whose end is not.</summary>
public class LostBurstRecoveryTests
{
    private const string Data = "data not decoded, sending it again";
    private const string Acknowledgement = "acknowledgement not decoded, sending it again";
    private const string Enquiry = "enquiry not decoded, sending it again";

    private static bool HasData(IReadOnlyList<Ax25Frame> frames) => frames.Any(f => f.FrameType == Ax25FrameType.I);

    private static int Lines(Ax25Bench.Side side, string what) => side.Link.Said.Count(l => l.EndsWith(what, StringComparison.Ordinal));

    private static Ax25Session SessionOf(Ax25Bench.Side side) => side.Link.Sessions.Should().ContainSingle().Subject;

    /// <summary>Harms the first <paramref name="count"/> data bursts that hold more than one I frame: those of the transfer, not the banner.</summary>
    private static Func<IReadOnlyList<Ax25Frame>, Harm> FirstDataBursts(int count, Harm harm = Harm.Spoil) =>
        frames => frames.Count(f => f.FrameType == Ax25FrameType.I) > 1 && count-- > 0 ? harm : Harm.None;

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Data_the_peer_could_not_decode_goes_again_at_once_without_T1_and_without_counting_as_a_retry(int lost)
    {
        await using var bench = new Ax25Bench();
        bench.HarmBursts(bench.Answerer, FirstDataBursts(lost));
        int mostRetries = 0;
        bench.Answerer.Link.FrameObserved += (_, _) => mostRetries = Math.Max(mostRetries, bench.Answerer.Link.Sessions.Select(s => s.Context.RC).DefaultIfEmpty().Max());
        await bench.StartAsync();

        TransferResult run = await bench.TransferAsync(6000);

        run.Completed.Should().BeTrue();
        bench.Answerer.Spoilt.Should().HaveCount(lost);
        Lines(bench.Answerer, Data).Should().Be(lost);
        run.T1Expiries.Should().Be(0, "nothing waits for the acknowledgement timer");
        mostRetries.Should().Be(0, "the peer is there and said so");
        run.Retransmissions.Should().Be(bench.Answerer.Spoilt.Sum(b => b.Count(f => f.FrameType == Ax25FrameType.I)), "each lost frame goes once more for each time it was lost");
        run.UnnecessaryRetransmissions.Should().Be(0);
    }

    [Fact]
    public async Task An_acknowledgement_the_peer_could_not_decode_goes_again_at_once()
    {
        await using var bench = new Ax25Bench();
        bool spoilt = false;
        bench.HarmBursts(bench.Caller, frames =>
        {
            bool now = !spoilt && !HasData(frames) && frames.Any(f => f.FrameType == Ax25FrameType.Rr) && bench.Caller.Received.Count(f => f.Type == Ax25FrameType.I) > 3;
            spoilt |= now;
            return now ? Harm.Spoil : Harm.None;
        });
        await bench.StartAsync();

        TransferResult run = await bench.TransferAsync(20000);

        run.Completed.Should().BeTrue();
        bench.Caller.Spoilt.Should().ContainSingle();
        Lines(bench.Caller, Acknowledgement).Should().Be(1);
        run.T1Expiries.Should().Be(0, "the data sender does not wait out its timer for the acknowledgement");
        run.Retransmissions.Should().Be(0, "the data had arrived");
        bench.Answerer.Link.Said.Should().NotContain(l => l.StartsWith("Link error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task When_T1_runs_out_as_the_news_arrives_the_data_goes_again_once()
    {
        await using var bench = new Ax25Bench();
        bench.HarmBursts(bench.Answerer, FirstDataBursts(1));
        bool told = false;
        bench.Answerer.Rig.Host.BurstNotDecoded += _ => told = true;

        // The transport says it is no longer busy just before it says the burst is finished: the stack's T1, held until then, can run out in between.
        bench.Answerer.Link.Transport.BusyChanged += () =>
        {
            if (told && !bench.Answerer.Link.Transport.Busy)
            {
                told = false;
                SessionOf(bench.Answerer).PostEvent(new T1Expiry());
            }
        };
        await bench.StartAsync();

        TransferResult run = await bench.TransferAsync(6000);

        run.Completed.Should().BeTrue();
        bench.Answerer.T1Expiries.Should().Be(1);
        Lines(bench.Answerer, Data).Should().Be(0, "the enquiry T1 sent is already on its way");
        run.Retransmissions.Should().Be(bench.Answerer.Spoilt.Single().Count(f => f.FrameType == Ax25FrameType.I));
        run.UnnecessaryRetransmissions.Should().Be(0);
        bench.Caller.DecodedFrames.Count(f => f.IsCommand && f.PollFinal && f.Type == Ax25FrameType.Rr).Should().Be(1, "one enquiry went on air");
    }

    [Fact]
    public async Task An_enquiry_the_peer_could_not_decode_goes_again_at_once()
    {
        // The first data burst is never heard at all, so T1 runs out and the stack asks; it is the asking that the peer cannot decode.
        await using var bench = new Ax25Bench();
        bool asked = false;
        Func<IReadOnlyList<Ax25Frame>, Harm> first = FirstDataBursts(1, Harm.Erase);
        bench.HarmBursts(bench.Answerer, frames =>
        {
            bool now = !asked && !HasData(frames) && frames.Any(f => f.IsCommand && f.PollFinal && f.FrameType == Ax25FrameType.Rr);
            asked |= now;
            return now ? Harm.Spoil : first(frames);
        });
        await bench.StartAsync();

        TransferResult run = await bench.TransferAsync(6000);

        run.Completed.Should().BeTrue();
        bench.Answerer.Spoilt.Should().ContainSingle();
        Lines(bench.Answerer, Enquiry).Should().Be(1);
        bench.Answerer.T1Expiries.Should().Be(1, "only the one for the burst that was never heard");
        run.UnnecessaryRetransmissions.Should().Be(0);
    }

    [Fact]
    public async Task The_answer_to_a_call_goes_again_when_the_caller_could_not_decode_it()
    {
        await using var bench = new Ax25Bench();
        bool first = true;
        bench.HarmBursts(bench.Answerer, _ =>
        {
            // The first data burst of the station called holds the UA and the banner.
            Harm harm = first ? Harm.Spoil : Harm.None;
            first = false;
            return harm;
        });
        await bench.StartAsync();

        TransferResult run = await bench.TransferAsync(6000);

        run.Completed.Should().BeTrue();
        bench.Answerer.Spoilt.Should().ContainSingle();
        Lines(bench.Answerer, "answer to the call not decoded, sending it again").Should().Be(1);
        bench.Caller.Sent.Count(f => f.Type is Ax25FrameType.Sabme or Ax25FrameType.Sabm).Should().Be(1, "the caller does not have to call again");
    }

    [Fact]
    public async Task A_peer_that_never_decodes_the_data_is_given_up_on_by_the_stacks_own_retries()
    {
        await using var bench = new Ax25Bench();
        bench.HarmBursts(bench.Answerer, FirstDataBursts(int.MaxValue));
        await bench.StartAsync();
        using var stop = new CancellationTokenSource();
        Task<int> answering = bench.Answerer.Link.AnswerAsync(stop.Token, once: true);
        Task<int> calling = bench.Caller.Link.CallAsync(bench.Answerer.Call, 6000, null, stop.Token);

        await bench.PumpToEndAsync(bench.Caller, calling, "the link to be given up");
        await bench.PumpToEndAsync(bench.Answerer, answering, "the link to be given up");

        Lines(bench.Answerer, Data).Should().Be(SessionOf(bench.Answerer).Context.N2, "after as many repeats as the link has retries the rest is the stack's");
        bench.Answerer.T1Expiries.Should().BeGreaterThan(0);
        (await calling).Should().Be(1);
    }
}
