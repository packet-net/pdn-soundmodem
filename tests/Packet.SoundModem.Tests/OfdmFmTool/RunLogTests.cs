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

    private static float[] Burst(byte[] datagram)
    {
        int format = 31;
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
    public void A_failed_burst_in_the_runlog_carries_its_classification()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-failed-{Guid.NewGuid():N}.jsonl");
        try
        {
            var finished = new List<BurstFinishedEvent>();
            var clock = new VirtualAir.Clock();
            var channel = new SoundModemChannel(Rate, clock, randomSeed: 3);
            using (var host = new OfdmFmStationHost(channel, new Random(1), new OfdmFmStationHostOptions
            {
                RunJobsInline = true,
                RunLogFile = path,
                TimeProvider = clock,
            }))
            {
                host.BurstFinished += e => finished.Add(e);
                byte[] datagram = new byte[60];
                new Random(3).NextBytes(datagram);
                float[] burst = Burst(datagram);
                int lead = Rate;
                int burstLength = burst.Length - (3 * Rate);
                int payloadStart = lead + (burstLength * 3 / 5);
                Array.Clear(burst, payloadStart, lead + burstLength - payloadStart);
                Feed(channel, burst);
                for (int i = 0; i < 50; i++)
                {
                    channel.ProcessReceive(new float[Block]);
                }
            }

            finished.Should().Contain(e => !e.Decoded, "the damaged burst failed to decode");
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
            string classification = failed!.Value.GetProperty("classification").GetString()!;
            classification.Should().BeOneOf("weaker-path", "flutter", "isolated-symbols", "sudden", "hit-at-start", "too-ambitious");
            failed.Value.TryGetProperty("opening_quality_db", out _).Should().BeTrue();
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
