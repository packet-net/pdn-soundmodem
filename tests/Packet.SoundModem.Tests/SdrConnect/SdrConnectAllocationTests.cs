using System.Buffers.Binary;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.SdrConnect;

namespace Packet.SoundModem.Tests.SdrConnect;

/// <summary>
/// The SDRconnect IQ path in steady state allocates nothing per message. The receive loop runs on
/// a pool thread, where a counter on the test's thread cannot see it and a process-wide one also
/// sees every other thread, so the two steps the loop runs for a message, the text filter and the
/// binary delivery, are driven here on the test's own thread; a reader thread drains the source.
/// A per-message allocation is then charged to the thread being measured, and nothing else can
/// add to the reading. The WebSocket receive itself is framework code, measured at nothing over a
/// steady stream; what can regress is the station's own handling, which is what is measured here.
/// </summary>
public sealed class SdrConnectAllocationTests
{
    [Fact]
    public Task A_Steady_Iq_Stream_Allocates_Nothing_Per_Message() => MeasureAsync(push: null);

    /// <summary>
    /// SDRconnect may push measurements it keeps changing (signal_power, signal_snr) as often as it
    /// likes; the document does not say how often. Those the station does not use cost nothing.
    /// </summary>
    [Fact]
    public Task Pushes_Of_Properties_The_Station_Does_Not_Use_Allocate_Nothing() =>
        MeasureAsync(push: Encoding.UTF8.GetBytes(
            "{\"event_type\":\"property_changed\",\"property\":\"signal_power\",\"device\":\"primary\",\"value\":\"-71.5\"}"));

    private static async Task MeasureAsync(byte[]? push)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero));
        using var host = new FakeSdrConnectHost();
        using var source = new SdrConnectIqSource(FakeSdrConnectHost.Endpoint, new SdrConnectOptions
        {
            CentreFrequencyHz = 7_075_000,
            SampleRate = 2_000_000,
            RetuneSettle = TimeSpan.Zero,
            WatchRate = true,
            TimeProvider = clock,
        }, host.ConnectAsync);
        Task opening = source.OpenAsync(TestContext.Current.CancellationToken);
        FakeSdrConnect fake = await host.NextAsync();
        await Eventually.SignalAsync(opening, "the source to open");
        await Eventually.SignalAsync(fake.Streaming.Task, "fake.Streaming.Task to complete");

        // One message of 4096 pairs, built once and delivered over and over.
        var message = new byte[2 + (4 * 4096)];
        BinaryPrimitives.WriteUInt16LittleEndian(message, SdrConnectProtocol.PrimaryIq);
        new Random(3).NextBytes(message.AsSpan(2));

        using var reading = new CancellationTokenSource();
        long read = 0;
        var reader = new Thread(() =>
        {
            var buffer = new float[16384];
            while (!reading.IsCancellationRequested)
            {
                int n = source.Read(buffer);
                if (n == 0)
                {
                    return;
                }

                Interlocked.Add(ref read, n);
            }
        });
        reader.Start();

        // Each message is delivered only once the reader has had the last, so the reader is parked
        // when the next one arrives and the wake-up is part of what is measured. The clock does not
        // move: the rate watch is enabled and called for every message, but never closes a window,
        // so nothing here is timed.
        long readBase = 0;
        int sent = 0;
        Action feed = () =>
        {
            if (push is not null)
            {
                source.Client.OnText(push, end: true);
            }

            source.Client.OnBinary(message, end: true);
        };
        Action pace = () =>
        {
            long target = readBase + ((long)sent * 2 * 4096);
            while (Interlocked.Read(ref read) < target)
            {
                Thread.Yield();
            }
        };

        // Sends this many messages, each once the reader has had the one before.
        void Send(int count)
        {
            readBase = Interlocked.Read(ref read);
            for (sent = 0; sent < count; sent++)
            {
                feed();
                pace();
            }
        }

        Send(500); // warm-up: buffers sized, code jitted, pools filled
        GC.Collect();
        GC.WaitForPendingFinalizers();

        // 2000 messages in one reading. A per-message allocation on the path is 48 bytes or more,
        // which is 96 KB over the batch; the smallest of the attempts discards only what the
        // runtime charges a thread once, never a rise that happens every time.
        const int messages = 2000;
        long allocated = AllocationMeasure.Smallest(
            () =>
            {
                for (sent = 0; sent < messages; sent++)
                {
                    feed();
                    pace();
                }
            },
            () => readBase = Interlocked.Read(ref read));
        reading.Cancel();
        source.Dispose();
        reader.Join(TimeSpan.FromSeconds(5));

        long perMessage = allocated / messages;
        TestContext.Current.SendDiagnosticMessage($"sdrconnect: {allocated} bytes over {messages} messages, {perMessage} a message");
        Console.WriteLine($"sdrconnect allocation: {allocated} bytes over {messages} messages, {perMessage} a message");
        source.Overflows.Should().Be(0);
        // Measured: nothing over the batch. One small allocation a message on the path would be
        // 48 bytes or more a message, so this bound fails it.
        perMessage.Should().BeLessThan(16, "a steady stream, rate watch and all, allocates nothing a message on the receive path");
    }
}
