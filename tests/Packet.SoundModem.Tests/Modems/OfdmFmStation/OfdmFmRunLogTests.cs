using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Channel;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

public partial class OfdmFmRunLogTests
{
    private static readonly OfdmFmRunInfo Info = new("test", "1.0", "G4ABC", "loop", [new("mode", "bench")]);

    [GeneratedRegex("\"library\":\"[^\"]*\"")]
    private static partial Regex LibraryField();

    private static List<JsonElement> Parse(byte[] bytes)
    {
        string text = Encoding.ASCII.GetString(bytes);
        text.Should().EndWith("\n");
        return [.. text.TrimEnd('\n').Split('\n').Select(l => JsonDocument.Parse(l).RootElement.Clone())];
    }

    private static int Count(List<JsonElement> records, string kind) => records.Count(r => r.GetProperty("kind").GetString() == kind);

    [Fact]
    public async Task A_run_through_two_stations_gives_records_that_match_what_the_stations_saw()
    {
        await using var a = new StationRig(seed: 11);
        await using var b = new StationRig(seed: 12);
        var timeline = new Lock();
        a.Air.Timeline = timeline;
        b.Air.Timeline = timeline;
        a.Air.Radiated = chunk => b.Channel.ProcessReceive(chunk);
        b.Air.Radiated = chunk => a.Channel.ProcessReceive(chunk);
        var sinkA = new MemoryStream();
        var sinkB = new MemoryStream();
        var logA = new OfdmFmRunLog(sinkA, a.Clock, leaveOpen: true);
        var logB = new OfdmFmRunLog(sinkB, b.Clock, leaveOpen: true);
        logA.Attach(a.Host, Info);
        logB.Attach(b.Host, Info);
        a.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        b.Host.SetIdentity("M0XYZ").Should().Be(IdentityResult.Accepted);
        a.StartTransmitter();
        b.StartTransmitter();

        LinkAddress addressA = LinkAddress.FromAscii("G4ABC-1");
        LinkAddress addressB = LinkAddress.FromAscii("M0XYZ-1");
        a.Host.Send(new byte[48], LinkAddress.Everyone, addressA, LinkProtocol.NoLayer3, new HostTag(1), reportWanted: true).Should().Be(SendResult.Accepted);
        await StationRig.PumpAsync(() => b.Received.Length >= 1 && a.Transmitted.Length >= 1, "the datagram to reach the other station", a, b);
        b.Host.Send(new byte[36], LinkAddress.FromKey(addressA.Key), addressB, LinkProtocol.NoLayer3, new HostTag(2)).Should().Be(SendResult.Accepted);
        await StationRig.PumpAsync(() => a.Received.Length >= 1 && b.Transmitted.Length >= 1 && !a.BracketOpen && !b.BracketOpen, "the reply to reach the first station", a, b);

        logA.Dispose();
        logB.Dispose();
        List<JsonElement> recordsA = Parse(sinkA.ToArray());
        List<JsonElement> recordsB = Parse(sinkB.ToArray());

        recordsA[0].GetProperty("kind").GetString().Should().Be("start");
        recordsA[0].GetProperty("callsign").GetString().Should().Be("G4ABC");
        recordsA[0].GetProperty("settings").GetProperty("mode").GetString().Should().Be("bench");
        recordsA[^1].GetProperty("kind").GetString().Should().Be("end");
        Count(recordsA, "transmitted").Should().Be(a.Transmitted.Length);
        Count(recordsB, "transmitted").Should().Be(b.Transmitted.Length);
        Count(recordsA, "decoded").Should().Be(a.BurstFinished.Count(f => f.Decoded));
        Count(recordsB, "decoded").Should().Be(b.BurstFinished.Count(f => f.Decoded));
        Count(recordsA, "failed").Should().Be(a.BurstFinished.Count(f => !f.Decoded));
        Count(recordsB, "failed").Should().Be(b.BurstFinished.Count(f => !f.Decoded));
        Count(recordsA, "queued").Should().Be(1);
        recordsA.First(r => r.GetProperty("kind").GetString() == "queued").GetProperty("report_wanted").GetBoolean().Should().BeTrue();
        JsonElement counts = recordsA[^1].GetProperty("counts");
        counts.GetProperty("transmitted").GetInt32().Should().Be(a.Transmitted.Length);

        JsonElement sent = recordsA.First(r => r.GetProperty("kind").GetString() == "transmitted");
        sent.GetProperty("burst").GetInt32().Should().Be(a.Transmitted[0].Burst);
        sent.GetProperty("airtime_s").GetDouble().Should().BeApproximately(a.Transmitted[0].AirtimeSeconds, 0.001);
        JsonElement heard = recordsB.First(r => r.GetProperty("kind").GetString() == "decoded" && r.GetProperty("datagrams").GetInt32() == 1);
        heard.GetProperty("bytes").GetInt32().Should().Be(48);
        heard.GetProperty("dir").GetString().Should().Be("rx");
        heard.TryGetProperty("quality_db", out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_burst_that_does_not_decode_is_a_failed_record()
    {
        await using var a = new StationRig(seed: 11);
        await using var b = new StationRig(seed: 12);
        var timeline = new Lock();
        a.Air.Timeline = timeline;
        b.Air.Timeline = timeline;
        int chunks = 0;
        var damage = new Random(5);
        a.Air.Radiated = chunk =>
        {
            // The burst's opening arrives intact and the rest of its audio is replaced by noise.
            if (Interlocked.Increment(ref chunks) > 30)
            {
                var noise = new float[chunk.Length];
                for (int i = 0; i < noise.Length; i++)
                {
                    noise[i] = (float)(damage.NextDouble() - 0.5) * 0.6f;
                }

                b.Channel.ProcessReceive(noise);
                return;
            }

            b.Channel.ProcessReceive(chunk);
        };
        b.Air.Radiated = chunk => a.Channel.ProcessReceive(chunk);
        var sink = new MemoryStream();
        var log = new OfdmFmRunLog(sink, b.Clock, leaveOpen: true);
        log.Attach(b.Host, Info);
        a.Host.SetIdentity("G4ABC");
        b.Host.SetIdentity("M0XYZ");
        a.StartTransmitter();
        b.StartTransmitter();

        a.Host.Send(new byte[200], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(1));
        await StationRig.PumpAsync(() => a.Transmitted.Length >= 1 && !b.BracketOpen && b.BurstFinished.Length >= 1, "the damaged burst to finish", a, b);

        log.Dispose();
        List<JsonElement> records = Parse(sink.ToArray());
        ReceivingEvent damaged = b.Receiving.Should().ContainSingle("the damaged burst's header was read").Subject;
        b.BurstFinished.Should().ContainSingle().Which.Decoded.Should().BeFalse();
        Count(records, "decoded").Should().Be(0);
        JsonElement failed = records.Should().ContainSingle(r => r.GetProperty("kind").GetString() == "failed").Subject;
        failed.GetProperty("dir").GetString().Should().Be("rx");
        failed.GetProperty("expected_end_s").GetDouble().Should().BeApproximately(damaged.ExpectedEndSeconds, 0.001, "the record is for the damaged burst");
    }

    [Fact]
    public async Task The_start_and_a_queued_record_have_a_stable_shape()
    {
        await using var rig = new StationRig();
        var sink = new MemoryStream();
        var log = new OfdmFmRunLog(sink, rig.Clock, leaveOpen: true);
        log.Attach(rig.Host, Info);
        rig.Host.Send(new byte[10], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(7), reportWanted: true).Should().Be(SendResult.NoIdentity);
        rig.Host.SetIdentity("G4ABC");
        rig.Host.Send(new byte[10], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(7), reportWanted: true).Should().Be(SendResult.Accepted);
        log.Dispose();

        string[] lines = Encoding.ASCII.GetString(sink.ToArray()).TrimEnd('\n').Split('\n');
        LibraryField().Replace(lines[0], "\"library\":\"L\"").Should().Be(
            "{\"kind\":\"start\",\"utc\":\"2000-01-01T00:00:00.000Z\",\"t\":0,\"schema\":1,\"program\":\"test\",\"version\":\"1.0\",\"library\":\"L\",\"callsign\":\"G4ABC\",\"device\":\"loop\",\"settings\":{\"mode\":\"bench\"}}");
        lines[1].Should().Be(
            "{\"kind\":\"queued\",\"utc\":\"2000-01-01T00:00:00.000Z\",\"t\":0,\"dir\":\"tx\",\"tag\":7,\"to\":\"*\",\"protocol\":PROTOCOL,\"bytes\":10,\"report_wanted\":true,\"priority\":\"ordinary\"}"
                .Replace("PROTOCOL", LinkProtocol.NoLayer3.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        lines[2].Should().StartWith("{\"kind\":\"end\"");
    }

    [Fact]
    public async Task Dispose_writes_what_is_queued_and_flushes_the_sink()
    {
        await using var rig = new StationRig();
        var sink = new FlushCountingStream();
        var log = new OfdmFmRunLog(sink, rig.Clock, leaveOpen: true);
        log.Attach(rig.Host, Info);
        rig.Host.SetIdentity("G4ABC");
        for (int i = 0; i < 20; i++)
        {
            rig.Host.Send(new byte[10], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(i)).Should().Be(SendResult.Accepted);
        }

        log.Dispose();

        List<JsonElement> records = Parse(sink.ToArray());
        Count(records, "queued").Should().Be(20);
        records[^1].GetProperty("kind").GetString().Should().Be("end");
        sink.Flushes.Should().BeGreaterThan(0);
        sink.Disposed.Should().BeFalse("the caller kept the stream");
        log.Stopped.Should().BeFalse();
    }

    [Fact]
    public async Task A_sink_that_fails_is_reported_once_and_never_disturbs_the_modem()
    {
        await using var rig = new StationRig();
        var reported = new List<string>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new OfdmFmRunLog(new ThrowingStream(), rig.Clock, leaveOpen: true, onFailure: line =>
        {
            lock (reported)
            {
                reported.Add(line);
            }

            first.TrySetResult();
        });
        log.Attach(rig.Host, Info);
        await Eventually.SignalAsync(first.Task, "the first write to fail");

        rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);
        for (int i = 0; i < 5; i++)
        {
            rig.Host.Send(new byte[10], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(i)).Should().Be(SendResult.Accepted);
        }

        Action dispose = log.Dispose;
        dispose.Should().NotThrow();
        log.Stopped.Should().BeTrue();
        lock (reported)
        {
            reported.Should().ContainSingle().Which.Should().StartWith("run log stopped: ");
        }
    }

    private static ReceivedEvent Datagram(LinkAddress from, double quality) =>
        new(new byte[10], from, LinkProtocol.NoLayer3, Addressing.ToThisStation, null, quality);

    [Fact]
    public async Task Bursts_that_close_out_of_header_order_are_matched_by_sender()
    {
        await using var rig = new StationRig();
        var sink = new MemoryStream();
        var log = new OfdmFmRunLog(sink, rig.Clock, leaveOpen: true);
        log.Attach(rig.Host, Info);
        LinkAddress a = LinkAddress.FromAscii("G4ABC");
        LinkAddress b = LinkAddress.FromAscii("M0XYZ");

        // A's header is read first, then B's; B's burst, with two datagrams, finishes first, then A's, which fails.
        log.OnReceiving(new ReceivingEvent(a, 10.0));
        log.OnReceiving(new ReceivingEvent(b, 10.5));
        log.OnReceived(Datagram(b, 20));
        log.OnReceived(Datagram(b, 12));
        log.OnBurstFinished(new BurstFinishedEvent(b, true));
        log.OnBurstFinished(new BurstFinishedEvent(a, false));
        log.Dispose();

        List<JsonElement> records = Parse(sink.ToArray());
        JsonElement decoded = records.Should().ContainSingle(r => r.GetProperty("kind").GetString() == "decoded").Subject;
        decoded.GetProperty("from").GetString().Should().Be("M0XYZ");
        decoded.GetProperty("datagrams").GetInt32().Should().Be(2);
        decoded.GetProperty("bytes").GetInt32().Should().Be(20);
        decoded.GetProperty("quality_db").GetDouble().Should().Be(12, "the lowest of the burst's datagrams");
        decoded.GetProperty("expected_end_s").GetDouble().Should().Be(10.5);
        JsonElement failed = records.Should().ContainSingle(r => r.GetProperty("kind").GetString() == "failed").Subject;
        failed.GetProperty("from").GetString().Should().Be("G4ABC");
        failed.GetProperty("expected_end_s").GetDouble().Should().Be(10);
        failed.TryGetProperty("datagrams", out _).Should().BeFalse("the failed burst took nothing from the other's datagrams");
        failed.TryGetProperty("audio_lost", out _).Should().BeTrue("the writer adds the loss counters to a failed burst");
    }

    [Fact]
    public async Task Two_bursts_from_one_sender_close_in_the_order_they_opened()
    {
        await using var rig = new StationRig();
        var sink = new MemoryStream();
        var log = new OfdmFmRunLog(sink, rig.Clock, leaveOpen: true);
        log.Attach(rig.Host, Info);
        LinkAddress a = LinkAddress.FromAscii("G4ABC");

        log.OnReceiving(new ReceivingEvent(a, 1.0));
        log.OnReceiving(new ReceivingEvent(a, 2.0));
        log.OnReceived(Datagram(a, 9));
        log.OnBurstFinished(new BurstFinishedEvent(a, true));
        log.OnBurstFinished(new BurstFinishedEvent(a, false));
        log.Dispose();

        List<JsonElement> records = Parse(sink.ToArray());
        records.First(r => r.GetProperty("kind").GetString() == "decoded").GetProperty("expected_end_s").GetDouble().Should().Be(1);
        records.First(r => r.GetProperty("kind").GetString() == "failed").GetProperty("expected_end_s").GetDouble().Should().Be(2);
    }

    [Fact]
    public async Task Dispose_unsubscribes_from_every_host_event()
    {
        await using var rig = new StationRig();
        string[] events = ["SendAccepted", "Transmitted", "Dropped", "ModemSent", "Receiving", "Received", "BurstFinished", "BurstNotDecoded", "PathReport", "LinkState", "Identified", "IdentificationStarted", "MorseIdentSent", "ChannelBusy", "ChannelOccupancyReported", "Congestion", "Notice"];
        int Subscribers(string name) =>
            ((Delegate?)typeof(OfdmFmStationHost).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(rig.Host))?.GetInvocationList().Length ?? 0;
        int[] before = [.. events.Select(Subscribers)];
        var log = new OfdmFmRunLog(new MemoryStream(), rig.Clock);
        log.Attach(rig.Host, Info);
        events.Select(Subscribers).Zip(before).All(p => p.First == p.Second + 1).Should().BeTrue("the log added one handler to each event");

        log.Dispose();

        events.Select(Subscribers).Should().Equal(before, "the log removed every handler it added");
    }

    [Fact]
    public async Task The_host_disposed_first_then_the_log_keeps_the_final_drops_and_the_end_record()
    {
        await using var rig = new StationRig();
        var sink = new MemoryStream();
        var log = new OfdmFmRunLog(sink, rig.Clock, leaveOpen: true);
        log.Attach(rig.Host, Info);
        rig.Host.SetIdentity("G4ABC");
        for (int i = 0; i < 3; i++)
        {
            rig.Host.Send(new byte[10], LinkAddress.Everyone, LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(i)).Should().Be(SendResult.Accepted);
        }

        rig.Host.Dispose();
        log.Dispose();

        List<JsonElement> records = Parse(sink.ToArray());
        List<JsonElement> drops = [.. records.Where(r => r.GetProperty("kind").GetString() == "dropped")];
        drops.Should().HaveCount(3);
        drops.Should().OnlyContain(d => d.GetProperty("reason").GetString() == "LinkClosed");
        records[^1].GetProperty("kind").GetString().Should().Be("end");
        records[^1].GetProperty("counts").GetProperty("dropped").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task A_second_attach_is_refused()
    {
        await using var rig = new StationRig();
        using var log = new OfdmFmRunLog(new MemoryStream(), rig.Clock);
        log.Attach(rig.Host, Info);

        Action again = () => log.Attach(rig.Host, Info);

        again.Should().Throw<InvalidOperationException>();
    }

    private sealed class FlushCountingStream : MemoryStream
    {
        public int Flushes { get; private set; }

        public bool Disposed { get; private set; }

        public override void Flush()
        {
            Flushes++;
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => throw new IOException("disk full");

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("disk full");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("disk full");
    }
}
