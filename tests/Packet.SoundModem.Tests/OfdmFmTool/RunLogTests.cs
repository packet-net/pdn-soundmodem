using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.ModemHost;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Channel;

namespace Packet.SoundModem.Tests.OfdmFmTool;

public class RunLogTests
{
    private const int Rate = 48000;
    private const int Block = 960;

    private static float[] Burst(byte[] datagram, bool failPayload = false)
    {
        const int format = 31;
        var from = new byte[PayloadCodec.RunBytes];
        PayloadCodec.WriteRun(0x01020304, 0, 1, from);
        ExtensionItem[] items = [new ExtensionItem(PayloadCodec.FromTag, from)];
        int symbols = PayloadCodec.SymbolsFor(format, 2 + datagram.Length, PayloadCodec.AddressBlockSize(1, false))
            ?? throw new InvalidOperationException("the datagram does not fit a burst");
        var payload = new byte[PayloadCodec.Capacity(format, symbols)];
        int length = PayloadCodec.Pack(null, items, [datagram], payload);
        length.Should().BeGreaterThan(0);

        var renderer = new BurstRenderer();
        var burst = new float[renderer.SamplesFor(format, symbols)];
        renderer.RenderData(BurstHeader.Data(5, 0, format, symbols, 0), payload.AsSpan(0, length), burst);
        if (failPayload)
        {
            // Add broadband noise over the opening and payload: the opening reads weaker than the clean burst, the payload fails from the start, and the failure is not sudden.
            var noise = new Random(4);
            for (int i = 2 * BurstRenderer.SymbolSamples; i < burst.Length; i++)
            {
                burst[i] += (((float)noise.NextDouble() * 2f) - 1f) * 0.15f;
            }
        }

        var all = new float[Rate + burst.Length + (2 * Rate)];
        burst.CopyTo(all, Rate);
        return all;
    }

    private static void Feed(SoundModemChannel channel, ReadOnlySpan<float> samples)
    {
        for (int at = 0; at < samples.Length; at += Block)
        {
            channel.ProcessReceive(samples.Slice(at, Math.Min(Block, samples.Length - at)));
        }
    }

    [Fact]
    public void A_failed_burst_in_the_runlog_carries_its_classification_and_opening_quality()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-failed-{Guid.NewGuid():N}.jsonl");
        try
        {
            var finished = new List<BurstFinishedEvent>();
            var trace = new List<string>();
            var clock = new VirtualAir.Clock();
            var channel = new SoundModemChannel(Rate, clock, randomSeed: 3);
            using (var host = new OfdmFmStationHost(channel, new Random(1), new OfdmFmStationHostOptions
            {
                RunJobsInline = true,
                RunLogFile = path,
                TimeProvider = clock,
            }))
            {
                host.TraceLevel = TraceLevel.Detail;
                host.BurstFinished += e => finished.Add(e);
                host.Trace += e => trace.Add(e.Text);
                byte[] datagram = new byte[60];
                new Random(3).NextBytes(datagram);
                Feed(channel, Burst(datagram));
                for (int i = 0; i < 20; i++)
                {
                    channel.ProcessReceive(new float[Block]);
                }

                Feed(channel, Burst(datagram, failPayload: true));
                for (int i = 0; i < 50; i++)
                {
                    channel.ProcessReceive(new float[Block]);
                }
            }

            finished.Should().Contain(e => e.Decoded, "the clean burst established the path");
            finished.Should().Contain(e => !e.Decoded, "the damaged burst failed to decode");
            string classificationLine = trace.Should().ContainSingle(l => l.StartsWith("Put the failed burst from ", StringComparison.Ordinal)).Subject;
            string expectedClassification = ClassificationOf(classificationLine);
            string openingLine = trace.Should().ContainSingle(l => l.StartsWith("Measured ", StringComparison.Ordinal) && l.Contains(" from the opening only: signal ", StringComparison.Ordinal)).Subject;
            double expectedOpening = SignalOf(openingLine);
            int expectedPathFormat = FormatOf(openingLine);

            string[] lines = File.ReadAllLines(path);
            lines.Should().NotBeEmpty();
            JsonElement? failed = null;
            foreach (string line in lines)
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                root.ValueKind.Should().Be(JsonValueKind.Object);
                if (root.GetProperty("kind").GetString() == "failed")
                {
                    failed = root.Clone();
                }
            }

            failed.Should().NotBeNull("the failed burst has a runlog record");
            failed!.Value.GetProperty("classification").GetString().Should().Be(expectedClassification);
            failed.Value.GetProperty("opening_quality_db").GetDouble().Should().Be(expectedOpening);
            failed.Value.GetProperty("format").ValueKind.Should().Be(JsonValueKind.Null, "the measured path's format is not the received burst's format");
            failed.Value.GetProperty("low_hz").ValueKind.Should().Be(JsonValueKind.Null);
            failed.Value.GetProperty("top_hz").ValueKind.Should().Be(JsonValueKind.Null);
            failed.Value.GetProperty("rate_kbit_s").ValueKind.Should().Be(JsonValueKind.Null);
            failed.Value.GetProperty("path_format").GetInt32().Should().Be(expectedPathFormat);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void A_report_whose_burst_was_not_decoded_logs_the_address_without_the_wording()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-runlog-{Guid.NewGuid():N}.jsonl");
        try
        {
            var clock = new VirtualAir.Clock();
            using (var log = new OfdmFmRunLog(path, clock, () => "G4ABC-1"))
            {
                log.TraceObserved(new TraceEvent(0, TraceLevel.Flow, "Told M0XYZ-1 its burst was not decoded: it can send at 12.5 kbit/s"));
                log.ModemSent(new ModemSentEvent(ModemSentKind.Report, 20), ptt: true);
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllLines(path).Should().ContainSingle().Subject);
            JsonElement record = document.RootElement;
            record.GetProperty("address").GetString().Should().Be("M0XYZ-1");
            record.GetProperty("kind").GetString().Should().Be("report");
            record.GetProperty("direction").GetString().Should().Be("tx");
            record.GetProperty("format").GetInt32().Should().Be(20);
            record.GetProperty("ptt").GetBoolean().Should().BeTrue();
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void A_burst_change_records_the_true_ptt_state_and_groups_one_record_per_burst()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-runlog-{Guid.NewGuid():N}.jsonl");
        try
        {
            var clock = new VirtualAir.Clock();
            var address = LinkAddress.FromAscii("M0XYZ-1");
            using (var log = new OfdmFmRunLog(path, clock, () => "G4ABC-1"))
            {
                var first = new TransmittedEvent(new HostTag(1), address, 3, 31, 70_400, 0.35, 1.0, 2.0, 3.0);
                var secondA = new TransmittedEvent(new HostTag(2), address, 4, 30, 54_900, 0.40, 2.0, 3.0, 4.0);
                var secondB = new TransmittedEvent(new HostTag(3), address, 4, 30, 54_900, 0.40, 2.0, 3.0, 4.0);
                log.Transmitted(first, "M0XYZ-1", 9, ptt: true);
                log.Transmitted(secondA, "M0XYZ-1", 10, ptt: false);
                log.Transmitted(secondB, "M0XYZ-1", 11, ptt: false);
                log.FlushTransmits();
            }

            string[] lines = File.ReadAllLines(path);
            lines.Should().HaveCount(2, "one record per burst");
            using JsonDocument firstDoc = JsonDocument.Parse(lines[0]);
            using JsonDocument secondDoc = JsonDocument.Parse(lines[1]);
            JsonElement one = firstDoc.RootElement;
            JsonElement two = secondDoc.RootElement;

            one.GetProperty("burst").GetInt32().Should().Be(3);
            one.GetProperty("format").GetInt32().Should().Be(31);
            one.GetProperty("low_hz").GetDouble().Should().BeApproximately(StandardFormats.Describe(31).LowHz, 0.001);
            one.GetProperty("top_hz").GetDouble().Should().BeApproximately(StandardFormats.Describe(31).TopHz, 0.001);
            one.GetProperty("ptt").GetBoolean().Should().BeTrue("the PTT state at the first burst was passed through");
            one.GetProperty("tags").EnumerateArray().Select(v => v.GetInt64()).Should().Equal(1);
            one.GetProperty("traffic_seqs").EnumerateArray().Select(v => v.GetUInt32()).Should().Equal(9u);

            two.GetProperty("burst").GetInt32().Should().Be(4);
            two.GetProperty("format").GetInt32().Should().Be(30);
            two.GetProperty("ptt").GetBoolean().Should().BeFalse();
            two.GetProperty("tags").EnumerateArray().Select(v => v.GetInt64()).Should().Equal(2, 3);
            two.GetProperty("traffic_seqs").EnumerateArray().Select(v => v.GetUInt32()).Should().Equal(10u, 11u);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static string ClassificationOf(string line) => line switch
    {
        _ when line.Contains(" down to a weaker path", StringComparison.Ordinal) => "weaker-path",
        _ when line.Contains(" down to flutter", StringComparison.Ordinal) => "flutter",
        _ when line.Contains(" down to isolated symbols", StringComparison.Ordinal) => "isolated-symbols",
        _ when line.Contains(" down to sudden", StringComparison.Ordinal) => "sudden",
        _ when line.Contains(" down to a hit at the start", StringComparison.Ordinal) => "hit-at-start",
        _ when line.Contains(" down to too ambitious", StringComparison.Ordinal) => "too-ambitious",
        _ => "unknown",
    };

    private static double SignalOf(string line)
    {
        int at = line.IndexOf("signal ", StringComparison.Ordinal);
        int db = line.IndexOf(" dB", at, StringComparison.Ordinal);
        return double.Parse(line.AsSpan(at + 7, db - (at + 7)), CultureInfo.InvariantCulture);
    }

    private static int FormatOf(string line)
    {
        int at = line.IndexOf("[format ", StringComparison.Ordinal);
        int start = at + 8;
        int end = start;
        while (end < line.Length && char.IsAsciiDigit(line[end]))
        {
            end++;
        }

        return int.Parse(line.AsSpan(start, end - start), CultureInfo.InvariantCulture);
    }
}
