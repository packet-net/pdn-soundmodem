using System.Text.Json;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Channel;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// The commands on two stations joined by the test air, on the rig's virtual clock: no real waits, nothing keyed on hardware.
/// </summary>
public class ToolSessionTests
{
    private sealed class Side : IAsyncDisposable
    {
        private readonly List<string> _lines = [];

        public Side(string call, string? to, int seed, VirtualAir.Clock clock, bool canTransmit = true, bool detail = false, IdentificationNote? note = null, StationRig? rig = null, Action? beforeAct = null, LiveView? live = null)
        {
            Rig = rig ?? new StationRig(seed: seed, cold: true);
            Log = new StampedLog(clock, line => { lock (_lines) { _lines.Add(line); } });
            Session = new ToolSession(Rig.Host, call, to, detail, canTransmit, Log, clock, note) { BeforeAct = beforeAct, Live = live };
            live?.Attach(Rig.Host, countDatagrams: true, Session.Carrier);
            if (!canTransmit)
            {
                ListenOnly.Apply(Rig.Channel);
            }
        }

        public StationRig Rig { get; }

        public StampedLog Log { get; }

        public ToolSession Session { get; }

        public void Begin()
        {
            Session.Start().Should().BeNull();
            Rig.StartTransmitter();
        }

        /// <summary>Everything written so far, once the writer has caught up.</summary>
        public async Task<string[]> LinesAsync()
        {
            await Log.DisposeAsync();
            lock (_lines)
            {
                return [.. _lines];
            }
        }

        /// <summary>What has been written so far, without stopping the log.</summary>
        public string[] Lines()
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            await Log.DisposeAsync();
            await Rig.DisposeAsync();
        }
    }

    /// <summary>The audio time the rigs have radiated that the tool's clock has not yet been moved by. It is added to from the transmitters' threads and taken, whole, by the pump when everything is at rest.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VirtualAir.Clock, long[]> Radiated = [];

    private static long[] Pending(VirtualAir.Clock clock) => Radiated.GetValue(clock, _ => new long[1]);

    /// <summary>
    /// The pump, with the tool's clock moved by the audio and only when nothing is in hand. There are two kinds of clock here. The channel clock of each rig is moved by that rig's own sound card as it plays, on the
    /// transmitter's thread, and is nobody else's concern. The tool's clock (<paramref name="clock"/>, the one every session reads, stamps lines with and times its waits on) is moved here and nowhere else: by 20 ms for each
    /// block fed, and by the length of everything the rigs radiated since the last move, all at once. It moves only when every rig is at rest (nothing queued, nothing keyed, no end signal owed) and every session is at rest
    /// (<see cref="ToolSession.AtRest"/>: no echo queued or being sent, no command woken and not yet carried on), so a timer that fires on it, and the wake it causes, is carried through before the next block is fed.
    /// </summary>
    private static Task PumpAsync(VirtualAir.Clock clock, Func<bool> until, string because, params Side[] sides) =>
        StationRig.PumpAsync(
            [.. sides.Select(s => new RestSource(() => s.Session.AtRest, s.Session.Changed))],
            () =>
            {
                if (until())
                {
                    return true;
                }

                long radiated = Interlocked.Exchange(ref Pending(clock)[0], 0);
                clock.Elapse(TimeSpan.FromMilliseconds(20) + TimeSpan.FromTicks(radiated * TimeSpan.TicksPerSecond / 48000));
                return false;
            },
            because,
            [.. sides.Select(s => s.Rig)]);

    /// <summary>Joins two rigs by the air, and counts whatever either radiates towards the tool's clock, which the pump moves. With one rig, only the count.</summary>
    private static void JoinAir(VirtualAir.Clock clock, StationRig a, StationRig? b = null)
    {
        var timeline = new Lock();
        a.Air.Timeline = timeline;
        a.Air.Radiated = chunk =>
        {
            b?.Channel.ProcessReceive(chunk);
            Interlocked.Add(ref Pending(clock)[0], chunk.Length);
        };
        if (b is not null)
        {
            b.Air.Timeline = timeline;
            b.Air.Radiated = chunk =>
            {
                a.Channel.ProcessReceive(chunk);
                Interlocked.Add(ref Pending(clock)[0], chunk.Length);
            };
        }
    }

    [Fact]
    public async Task Pings_between_two_cold_stations_are_all_answered_and_the_rate_is_reported_both_ways()
    {
        var clock = new VirtualAir.Clock();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();

        Task<PingSummary> ping = pinger.Session.PingAsync(5, 32, CancellationToken.None);
        await PumpAsync(clock, () => ping.IsCompleted, "the ping run to finish", pinger, listener);

        PingSummary summary = await ping;
        summary.Sent.Should().Be(5);
        summary.Answered.Should().Be(5, "each station identifies before it first transmits, so the answer comes back into a quiet channel");
        summary.OutBitsPerSecond.Should().NotBeNull("the modem reported the rate to the other station");
        summary.BackBitsPerSecond.Should().NotBeNull("the modem reported the rate back");
        summary.BothWayBitsPerSecond.Should().BeGreaterThan(0);

        // The run is the rig's own check that no two radios were keyed at once: it throws if they were.
        string[] lines = await pinger.LinesAsync();
        lines.Should().OnlyContain(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\d\d:\d\d:\d\d\.\d\d  \S"), "every line starts with the time");
        lines.Count(l => l.Contains(": 32 bytes, ") && l.Contains(" round trip, out ") && l.Contains(", back ")).Should().Be(5);
        lines.Should().Contain(l => l.EndsWith(summary.ToString(), StringComparison.Ordinal));
        lines.Should().Contain(l => l.Contains("Sent 1 datagram to"), "the modem's own trace is printed unchanged");
        Console.WriteLine(string.Join(Environment.NewLine, lines));

        string[] heard = await listener.LinesAsync();
        heard.Count(l => l.Contains("answering")).Should().Be(5);
        StationRig.IsIdentification(pinger.Rig.Air.Keyups[0], pinger.Rig).Should().BeTrue("the pinger's first transmission is its identification");
        StationRig.IsIdentification(listener.Rig.Air.Keyups[0], listener.Rig).Should().BeTrue("and the listener's");
    }

    [Fact]
    public async Task The_live_view_follows_a_ping_run_from_the_stations_own_events()
    {
        var clock = new VirtualAir.Clock();
        var view = new LiveView("G4ABC-1", "M0XYZ-1", clock);
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, live: view);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();

        Task<PingSummary> ping = pinger.Session.PingAsync(5, 32, CancellationToken.None);
        await PumpAsync(clock, () => ping.IsCompleted, "the ping run to finish", pinger, listener);
        PingSummary summary = await ping;

        string[] screen = view.Render(100, colour: false);
        Console.WriteLine(string.Join(Environment.NewLine, screen));
        summary.Answered.Should().Be(5);
        screen[4].Should().StartWith($"Send     {PingSummary.Rate(summary.OutBitsPerSecond!.Value)} kbit/s");
        screen[7].Should().StartWith($"Can hear {PingSummary.Rate(summary.BackBitsPerSecond!.Value)} kbit/s");
        screen[9].Should().Contain("signal ");
        screen[10].Should().Contain(", 0 not decoded; ").And.EndWith("; 0 retries");
        screen[11].Should().StartWith("Data    sent 160 bytes at ").And.Contain("; received 160 bytes at ");
    }

    [Fact]
    public async Task The_session_prints_a_line_for_each_whole_minute_and_one_for_the_whole_run()
    {
        var clock = new VirtualAir.Clock();
        await using var side = new Side("G4ABC-1", null, seed: 11, clock, canTransmit: false);
        side.Session.Start().Should().BeNull("the session is ready");

        await side.Rig.FeedToCountAsync((61 * 48000) + 100);
        side.Session.EndOfRun();

        string[] lines = await side.LinesAsync();
        lines.Should().Contain(l => l.EndsWith("  Channel in the last minute: 0% busy, 0% own, 0% others, 0% unreadable", StringComparison.Ordinal),
            "the station reported the minute at 60 s");
        lines.Should().Contain(l => l.EndsWith("  Channel over 1 min 1 s: 0% busy, 0% own, 0% others, 0% unreadable", StringComparison.Ordinal),
            "and the run is the whole of it");
    }

    [Fact]
    public async Task The_session_prints_each_senders_key_up_leads_at_exit()
    {
        // The listener's radio reports a carrier for each of the pinger's keyups, from its PTT, so the pinger's 88 ms lead-in is what the listener measures.
        var clock = new VirtualAir.Clock();
        var radio = new FakeRadio();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, rig: new StationRig(seed: 12, radio: radio, cold: true));
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Rig.Air.OnKey = () => radio.Set(true);
        pinger.Rig.Air.OnUnkey = () => radio.Set(false);
        pinger.Begin();
        listener.Begin();

        Task<PingSummary> ping = pinger.Session.PingAsync(1, 32, CancellationToken.None);
        await PumpAsync(clock, () => ping.IsCompleted, "the ping to be answered", pinger, listener);
        (await ping).Answered.Should().Be(1);
        listener.Session.EndOfRun();

        string[] lines = await listener.LinesAsync();
        lines.Should().Contain(
            l => l.Contains("  Key-up leads from G4ABC-1: ", StringComparison.Ordinal) && l.Contains(" measured, 88 ms median, 88 to 88 ms", StringComparison.Ordinal),
            "every carrier the listener saw was the pinger's PTT, a station's own 88 ms lead-in before the first training symbol");
    }

    [Fact]
    public async Task A_listener_names_the_pinger_from_the_address_its_echo_request_carries()
    {
        var clock = new VirtualAir.Clock();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();

        Task<PingSummary> ping = pinger.Session.PingAsync(1, 32, CancellationToken.None);
        await PumpAsync(clock, () => ping.IsCompleted, "the ping to be answered", pinger, listener);

        (await ping).Answered.Should().Be(1);
        string[] heard = await listener.LinesAsync();
        heard.Should().Contain(l => l.Contains("Ping 1 from G4ABC-1, 32 bytes: answering", StringComparison.Ordinal));
        heard.Should().NotContain(l => l.Contains("from address ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_request_from_a_tool_that_carries_no_address_is_still_answered_and_named_by_its_address()
    {
        var clock = new VirtualAir.Clock();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();

        // Exactly the payload the tool sent before the address was added: kind, sequence, then filler.
        byte[] request = Echo.MakeRequest(1, 32);
        pinger.Rig.Host.Send(
            request,
            LinkAddress.FromAscii("M0XYZ-1"),
            LinkAddress.FromAscii("G4ABC-1"),
            Echo.Protocol,
            new HostTag(1)).Should().Be(SendResult.Accepted);
        await PumpAsync(clock, () => listener.Rig.Transmitted.Length >= 1, "the listener to answer the request", pinger, listener);

        string[] heard = await listener.LinesAsync();
        heard.Should().Contain(l => l.Contains("Ping 1 from address ", StringComparison.Ordinal) && l.Contains(": answering", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_air_from_cold_each_station_sends_its_identification_and_Morse_before_its_data_and_the_next_transmission_waits_for_the_other_stations_Morse()
    {
        var clock = new VirtualAir.Clock();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();

        Task<PingSummary> ping = pinger.Session.PingAsync(2, 32, CancellationToken.None);
        await PumpAsync(clock, () => ping.IsCompleted, "the two pings to finish", pinger, listener);
        (await ping).Answered.Should().Be(2);

        // The rig's record of every keyup of both radios, in the order they began. Both stations count the same audio, so the counts are on one timeline.
        (string Who, Keyup Keyup)[] air = [.. pinger.Rig.Air.Keyups.Select(k => ("A", k)).Concat(listener.Rig.Air.Keyups.Select(k => ("B", k))).OrderBy(x => x.k.StartCount)];
        bool IsMorse(Keyup keyup, string callsign) => keyup.Audio.AsSpan().IndexOf(StationRig.ExpectedMorse(callsign)) >= 0;
        string Describe((string Who, Keyup Keyup) x) =>
            x.Who + (StationRig.IsIdentification(x.Keyup, x.Who == "A" ? pinger.Rig : listener.Rig) ? " identification"
                : IsMorse(x.Keyup, x.Who == "A" ? "G4ABC-1" : "M0XYZ-1") ? " morse" : " data");
        string[] order = [.. air.Select(Describe)];
        Console.WriteLine(string.Join(Environment.NewLine, air.Select(x => $"{Describe(x)}: {x.Keyup.StartCount / 48000.0:0.00} s to {x.Keyup.EndCount / 48000.0:0.00} s")));

        // The listener's first burst after its Morse says where its address is (its identification and Morse outlast the wait in which the reply could have said so); its reply to the ping follows.
        order.Should().Equal("A identification", "A morse", "A data", "B identification", "B morse", "B data", "B data", "A data", "B data");
        listener.Rig.ModemSent.Should().ContainSingle(e => e.Kind == ModemSentKind.Announcement);

        // Nothing overlaps, and the first station's second ping starts only after the other station's Morse has ended.
        for (int i = 1; i < air.Length; i++)
        {
            air[i].Keyup.StartCount.Should().BeGreaterThanOrEqualTo(air[i - 1].Keyup.EndCount, $"keyup {i} began after keyup {i - 1} ended");
        }

        air[4].Keyup.StartCount.Should().BeGreaterThanOrEqualTo(air[2].Keyup.EndCount);
    }

    [Fact]
    public async Task A_second_run_from_the_state_the_first_left_does_not_identify_again_inside_ten_minutes()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-{Guid.NewGuid():N}");
        string file = Path.Combine(dir, IdentificationNote.FileName("G4ABC-1", "pipe:a,b"));
        try
        {
            // The first run, from nothing: one identification, and the time it started goes to the file.
            var clock = new VirtualAir.Clock();
            await using (var first = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, note: new IdentificationNote(file, clock, _ => { })))
            await using (var listener = new Side("M0XYZ-1", null, seed: 12, clock))
            {
                JoinAir(clock, first.Rig, listener.Rig);
                first.Begin();
                listener.Begin();
                Task<PingSummary> ping = first.Session.PingAsync(2, 32, CancellationToken.None);
                await PumpAsync(clock, () => ping.IsCompleted, "the first run to finish", first, listener);
                (await ping).Answered.Should().Be(2);
                first.Rig.Air.Keyups.Count(k => StationRig.IsIdentification(k, first.Rig)).Should().Be(1);
                await first.Session.DisposeAsync();
            }

            File.Exists(file).Should().BeTrue("the time of the identification was written");

            // Three minutes later by the clock the tool reads it against, a second run is built from that file.
            var later = new VirtualAir.Clock();
            DateTimeOffset epoch = later.GetUtcNow();
            var farOn = new VirtualAir.Clock();
            farOn.Elapse(TimeSpan.FromDays(1));
            DateTimeOffset written = new IdentificationNote(file, farOn, _ => { }).Read() ?? throw new InvalidOperationException("the first run left no time");
            later.Elapse(written - epoch + TimeSpan.FromMinutes(3));
            DateTimeOffset? read = new IdentificationNote(file, later, _ => { }).Read();
            read.Should().Be(written);

            var clock2 = new VirtualAir.Clock();
            var rig2 = new StationRig(seed: 11, startAt: later.GetUtcNow() - epoch, identifiedAt: read);
            await using var second = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock2, rig: rig2);
            await using var listener2 = new Side("M0XYZ-1", null, seed: 12, clock2);
            JoinAir(clock2, second.Rig, listener2.Rig);
            second.Begin();
            listener2.Begin();
            Task<PingSummary> again = second.Session.PingAsync(2, 32, CancellationToken.None);
            await PumpAsync(clock2, () => again.IsCompleted, "the second run to finish", second, listener2);

            (await again).Answered.Should().Be(2);
            second.Rig.Air.Keyups.Should().NotBeEmpty();
            second.Rig.Air.Keyups.Count(k => StationRig.IsIdentification(k, second.Rig)).Should().Be(0, "it identified three minutes ago");
            second.Rig.MorseSent.Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    /// <summary>A gate the session's thread waits at, where it would act on something the host reported. The test says when it is reached and when it may go on.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _open = new(false);

        public Task Reached => _reached.Task;

        public void Hold()
        {
            _reached.TrySetResult();
            _open.Wait();
        }

        public void Open() => _open.Set();
    }

    [Fact]
    public async Task A_pump_that_does_not_wait_for_the_session_loses_the_reply_it_is_holding_to_the_ping_timeout()
    {
        // The hole this closes: the listener's reply is held at the point where the session would send it, as a slow pool would hold it. A pump that looks only at the rigs goes on feeding audio and moving the tool's
        // clock, so the pinger's 60 s run out in virtual time with the reply still unsent. Built here with the old pump, to show it.
        var clock = new VirtualAir.Clock();
        var gate = new Gate();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, beforeAct: gate.Hold);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();
        try
        {
            Task<PingSummary> ping = pinger.Session.PingAsync(1, 32, CancellationToken.None);
            await StationRig.PumpAsync(
                () =>
                {
                    long radiated = Interlocked.Exchange(ref Pending(clock)[0], 0);
                    clock.Elapse(TimeSpan.FromMilliseconds(20) + TimeSpan.FromTicks(radiated * TimeSpan.TicksPerSecond / 48000));
                    return ping.IsCompleted;
                },
                "the ping to give up",
                pinger.Rig,
                listener.Rig);

            (await ping).Answered.Should().Be(0, "the reply was still held when the wait ran out");
            gate.Reached.IsCompleted.Should().BeTrue();
        }
        finally
        {
            gate.Open();
        }
    }

    [Fact]
    public async Task A_reply_the_session_is_holding_holds_the_pump_and_the_ping_is_answered()
    {
        var clock = new VirtualAir.Clock();
        var gate = new Gate();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, beforeAct: gate.Hold);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();
        try
        {
            Task<PingSummary> ping = pinger.Session.PingAsync(1, 32, CancellationToken.None);
            Task pump = PumpAsync(clock, () => ping.IsCompleted, "the ping to be answered", pinger, listener);

            await Eventually.SignalAsync(gate.Reached, "the listener's session to reach its reply");
            listener.Session.AtRest.Should().BeFalse("the reply is queued and not yet sent");
            pump.IsCompleted.Should().BeFalse("nothing moves while the session has a reply in hand");
            gate.Open();
            await pump;

            PingSummary summary = await ping;
            summary.Answered.Should().Be(1);
            (await pinger.LinesAsync()).Should().NotContain(l => l.Contains("no answer"));
        }
        finally
        {
            gate.Open();
        }
    }

    [Fact]
    public async Task A_command_the_session_has_woken_and_not_yet_carried_on_holds_the_pump_too()
    {
        var clock = new VirtualAir.Clock();
        var gate = new Gate();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, beforeAct: gate.Hold);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();
        try
        {
            Task<PingSummary> ping = pinger.Session.PingAsync(2, 32, CancellationToken.None);
            Task pump = PumpAsync(clock, () => ping.IsCompleted, "both pings to be answered", pinger, listener);

            await Eventually.SignalAsync(gate.Reached, "the pinger to be woken by the first echo");
            pinger.Session.AtRest.Should().BeFalse("the first echo has woken the ping and it has not carried on to the next");
            pump.IsCompleted.Should().BeFalse();
            gate.Open();
            await pump;

            (await ping).Answered.Should().Be(2);
        }
        finally
        {
            gate.Open();
        }
    }

    [Fact]
    public async Task A_text_datagram_is_sent_and_the_listener_prints_who_from_how_long_and_the_text()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock);
        JoinAir(clock, sender.Rig, listener.Rig);
        sender.Begin();
        listener.Begin();

        Task<bool> sent = sender.Session.SendTextAsync("hello there"u8.ToArray(), null, CancellationToken.None);
        await PumpAsync(clock, () => sent.IsCompleted && listener.Rig.Received.Length >= 1, "the text to go and be heard", sender, listener);

        (await sent).Should().BeTrue();
        (await sender.LinesAsync()).Should().Contain(l => l.EndsWith("Transmitted 11 bytes to M0XYZ-1", StringComparison.Ordinal));
        (await listener.LinesAsync()).Should().Contain(l => l.Contains("Received 11 bytes from address ") && l.EndsWith(": \"hello there\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_send_with_a_named_format_uses_it_and_says_so()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        sender.Begin();
        var formats = new List<int>();
        sender.Rig.Host.Transmitted += e =>
        {
            lock (formats)
            {
                formats.Add(e.Format!.Value);
            }
        };

        Task<bool> sent = sender.Session.SendTextAsync("hi"u8.ToArray(), 100, CancellationToken.None);
        await PumpAsync(clock, () => sent.IsCompleted, "the text to go", sender);

        (await sent).Should().BeTrue();
        formats.Should().Equal(100);
        (await sender.LinesAsync()).Should().Contain(l => l.EndsWith("Transmitted 2 bytes to M0XYZ-1 at format 100", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_named_format_wider_than_the_bandwidth_cap_prints_the_modems_line_and_exits_without_keying()
    {
        var clock = new VirtualAir.Clock();
        var capped = new StationRig(seed: 11, cold: true, occupiedBandwidthKhz: 11);
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: capped);
        sender.Begin();

        bool sent = await sender.Session.SendTextAsync("hi"u8.ToArray(), 512, CancellationToken.None);

        sent.Should().BeFalse();
        string[] lines = await sender.LinesAsync();
        lines.Should().Contain(l => l.EndsWith("Format 512 (8 kHz) does not fit the 11 kHz cap: name one of 3 kHz or less, or none.", StringComparison.Ordinal));
        capped.Air.KeyAttempts.Should().Be(0, "a refused format keys nothing");
    }

    [Fact]
    public async Task A_text_too_big_for_one_datagram_is_refused_plainly_and_nothing_is_keyed()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        sender.Begin();

        bool sent = await sender.Session.SendTextAsync(new byte[5000], null, CancellationToken.None);

        sent.Should().BeFalse();
        (await sender.LinesAsync()).Should().Contain(l => l.Contains("refused: 5000 bytes does not fit one datagram"));
        sender.Rig.Air.KeyAttempts.Should().Be(0);
    }

    [Fact]
    public async Task A_listener_with_no_ptt_cannot_key_even_when_a_ping_arrives_that_it_would_answer()
    {
        var clock = new VirtualAir.Clock();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);

        // The adversarial case: the channel's transmitter is running on the listener, as it would be if the tool ever started it. The refusal has to come from the channel and the tool's own rule.
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, canTransmit: false);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();

        Task<PingSummary> ping = pinger.Session.PingAsync(1, 32, CancellationToken.None);
        await PumpAsync(clock, () => ping.IsCompleted, "the ping to time out", pinger, listener);
        PingSummary summary = await ping;

        summary.Answered.Should().Be(0);
        listener.Rig.Air.KeyAttempts.Should().Be(0, "the receive-only channel keyed nothing");
        listener.Rig.Air.Keyups.Should().BeEmpty();
        listener.Rig.Transmitted.Should().BeEmpty();
        (await listener.LinesAsync()).Should().Contain(l => l.Contains("not answered, receive only"));
        (await pinger.LinesAsync()).Should().Contain(l => l.Contains("no answer in 60 s"));
    }

    [Fact]
    public async Task A_ping_nobody_hears_is_counted_as_no_answer_when_the_wait_runs_out()
    {
        var clock = new VirtualAir.Clock();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock);
        JoinAir(clock, pinger.Rig);
        pinger.Begin();

        Task<PingSummary> ping = pinger.Session.PingAsync(2, 32, CancellationToken.None);
        await PumpAsync(clock, () => ping.IsCompleted, "both pings to time out", pinger);

        (await ping).Should().Be(new PingSummary(2, 0, null, null));
        string[] lines = await pinger.LinesAsync();
        lines.Count(l => l.Contains("no answer in 60 s")).Should().Be(2);
        lines.Should().Contain(l => l.EndsWith("2 sent, 0 answered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_detail_level_gives_more_trace_lines_than_the_flow_level()
    {
        int flow = await TraceLinesOfOneSendAsync(detail: false);
        int detail = await TraceLinesOfOneSendAsync(detail: true);

        detail.Should().BeGreaterThan(flow);
    }

    private static async Task<int> TraceLinesOfOneSendAsync(bool detail)
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, detail: detail);
        JoinAir(clock, sender.Rig);
        sender.Begin();
        Task<bool> sent = sender.Session.SendTextAsync("hi"u8.ToArray(), null, CancellationToken.None);
        await PumpAsync(clock, () => sent.IsCompleted, "the text to go", sender);
        return (await sender.LinesAsync()).Length;
    }

    [Fact]
    public async Task The_longest_datagram_the_modem_takes_keys_for_under_twelve_seconds()
    {
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, new VirtualAir.Clock());
        sender.Begin();

        // The largest datagram the station accepts for an address it has not located: scan down from far too big.
        int accepted = 0;
        for (int size = 1000; size > 0 && accepted == 0; size--)
        {
            if (sender.Rig.Host.Send(new byte[size], LinkAddress.FromAscii("M0XYZ-1"), LinkAddress.FromAscii("G4ABC-1"), LinkProtocol.NoLayer3, new HostTag(size)) == SendResult.Accepted)
            {
                accepted = size;
            }
        }

        accepted.Should().BeGreaterThan(100);
        await StationRig.PumpAsync(() => sender.Rig.Transmitted.Length >= 1 && sender.Rig.MorseSent.Length >= 1 && sender.Rig.ModemSent.Any(m => m.Kind == ModemSentKind.Identification), "the datagram and the identification to go", sender.Rig);

        // One datagram too big for a 2.5 s burst goes alone and whole, and the biggest the modem accepts at the slowest rate takes about 10.6 s on air.
        sender.Rig.Air.Keyups.Should().NotBeEmpty();
        foreach (Keyup keyup in sender.Rig.Air.Keyups.Where(k => !StationRig.IsIdentification(k, sender.Rig)))
        {
            Console.WriteLine($"data keyup {keyup.Audio.Length / 48000.0:0.000} s");
            (keyup.Audio.Length / 48000.0).Should().BeLessThanOrEqualTo(12.0);
        }
    }

    [Fact]
    public async Task The_identification_of_the_longest_callsign_and_its_separate_morse_are_each_bounded()
    {
        await using var sender = new Side("VK2/M0LTE/QRP-15", "M0XYZ-1", seed: 11, new VirtualAir.Clock());
        sender.Begin();
        sender.Rig.Host.Send(new byte[10], LinkAddress.FromAscii("M0XYZ-1"), LinkAddress.FromAscii("VK2/M0LTE/QRP-15"), LinkProtocol.NoLayer3, new HostTag(1)).Should().Be(SendResult.Accepted);

        await StationRig.PumpAsync(() => sender.Rig.Transmitted.Length >= 1 && sender.Rig.MorseSent.Length >= 1, "the datagram and the Morse to go after the identification", sender.Rig);

        Keyup ident = sender.Rig.Air.Keyups[0];
        StationRig.IsIdentification(ident, sender.Rig).Should().BeTrue();
        Console.WriteLine($"identification keyup of the longest callsign {ident.Audio.Length / 48000.0:0.000} s");
        (ident.Audio.Length / 48000.0).Should().BeLessThan(2.0, "the burst is the whole identification: no Morse after it");

        Keyup morse = sender.Rig.Air.Keyups.First(k => k.Audio.AsSpan().IndexOf(StationRig.ExpectedMorse("VK2/M0LTE/QRP-15")) >= 0);
        Console.WriteLine($"its separate Morse keyup {morse.Audio.Length / 48000.0:0.000} s");
        (morse.Audio.Length / 48000.0).Should().BeLessThan(20);
    }

    [Fact]
    public async Task Traffic_one_way_sends_back_to_back_and_the_listener_counts_and_summarises_it()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, canTransmit: false, rig: new StationRig(seed: 12, cold: false));
        JoinAir(clock, sender.Rig, listener.Rig);
        sender.Begin();
        listener.Begin();

        Task<TrafficSummary> traffic = sender.Session.TrafficAsync(64, TimeSpan.FromSeconds(24), CancellationToken.None);
        await PumpAsync(clock, () => traffic.IsCompleted, "the traffic run to finish", sender, listener);
        TrafficSummary summary = await traffic;
        summary.Sent!.Sent.Should().BeGreaterThan(0);
        summary.Sent.Transmitted.Should().Be(summary.Sent.Sent);
        summary.Sent.Dropped.Should().Be(0);
        summary.Sent.Bytes.Should().Be(64L * summary.Sent.Transmitted);

        await PumpAsync(
            clock,
            () => listener.Rig.Received.Length >= summary.Sent.Transmitted
                && listener.Rig.BurstFinished.Length == listener.Rig.Receiving.Length
                && listener.Session.AtRest,
            "the listener to receive every transmitted datagram",
            sender,
            listener);
        sender.Session.EndOfRun();
        listener.Session.EndOfRun();

        string[] sentLines = await sender.LinesAsync();
        string sentRate = PingSummary.Rate(summary.Sent.KbitPerSecond * 1000.0);
        sentLines.Should().Contain(l => l.Contains("Traffic sent to M0XYZ-1: ", StringComparison.Ordinal)
            && l.Contains($"{summary.Sent.Sent} sent, {summary.Sent.Transmitted} transmitted, 0 dropped", StringComparison.Ordinal)
            && l.Contains($"{sentRate} kbit/s out", StringComparison.Ordinal), "the summary keeps the command's own end time, not shutdown time");

        string[] heard = await listener.LinesAsync();
        string fromLine = heard.Should().ContainSingle(l => l.Contains("Traffic from ", StringComparison.Ordinal)).Subject;
        fromLine.Should().Contain($"{summary.Sent.Transmitted} received, 0 lost, 0 duplicates, {summary.Sent.Transmitted * 64} bytes, ");
        fromLine.Should().Contain(" kbit/s in, ");
        fromLine.Should().Contain(" bursts decoded, ");
    }

    [Fact]
    public async Task Traffic_without_a_size_uses_the_largest_datagram_the_station_takes_at_the_start()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, canTransmit: false, rig: new StationRig(seed: 12, cold: false));
        JoinAir(clock, sender.Rig, listener.Rig);
        sender.Begin();
        listener.Begin();

        Task<TrafficSummary> traffic = sender.Session.TrafficAsync(null, TimeSpan.FromSeconds(16), CancellationToken.None);
        await PumpAsync(clock, () => traffic.IsCompleted, "the traffic run to finish", sender, listener);
        TrafficSummary summary = await traffic;
        summary.Sent!.Sent.Should().BeGreaterThan(0);
        await PumpAsync(
            clock,
            () => listener.Rig.Received.Length >= summary.Sent.Transmitted
                && listener.Rig.BurstFinished.Length == listener.Rig.Receiving.Length
                && listener.Session.AtRest,
            "the listener to receive every transmitted datagram",
            sender,
            listener);
        (byte[] Datagram, uint FromKey, Addressing Addressing)[] got = listener.Rig.Received;
        got.Should().NotBeEmpty();
        int size = got[0].Datagram.Length;
        int room = PayloadCodec.Capacity(StandardFormats.FirstContact, StandardFormats.MaxSymbols)
            - 2 - PayloadCodec.AddressBlockSize(1, true);
        size.Should().Be(room, "the fresh station's first-contact limit for an unlocated address");
        got.Should().OnlyContain(r => r.Datagram.Length == size);
        summary.Sent.Bytes.Should().Be((long)size * summary.Sent.Transmitted);
    }

    [Fact]
    public async Task Traffic_two_way_each_station_counts_what_it_receives_and_prints_both_summaries()
    {
        var clock = new VirtualAir.Clock();
        var aRadio = new FakeRadio();
        var bRadio = new FakeRadio();
        var aRig = new StationRig(seed: 11, radio: aRadio, cold: false);
        var bRig = new StationRig(seed: 12, radio: bRadio, cold: false);
        await using var a = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: aRig);
        await using var b = new Side("M0XYZ-1", "G4ABC-1", seed: 12, clock, rig: bRig);
        aRig.Air.OnKey = () => { bRadio.Set(true); bRig.NoteRadioChanged(); };
        aRig.Air.OnUnkey = () => { bRadio.Set(false); bRig.NoteRadioChanged(); };
        bRig.Air.OnKey = () => { aRadio.Set(true); aRig.NoteRadioChanged(); };
        bRig.Air.OnUnkey = () => { aRadio.Set(false); aRig.NoteRadioChanged(); };
        JoinAir(clock, a.Rig, b.Rig);
        a.Begin();
        b.Begin();

        Task<TrafficSummary> aTraffic = a.Session.TrafficAsync(48, TimeSpan.FromSeconds(30), CancellationToken.None);
        await PumpAsync(clock, () => a.Rig.Transmitted.Length >= 1, "the first station to send a datagram", a, b);
        Task<TrafficSummary> bTraffic = b.Session.TrafficAsync(48, TimeSpan.FromSeconds(24), CancellationToken.None);
        await PumpAsync(clock, () => aTraffic.IsCompleted && bTraffic.IsCompleted, "both traffic runs to finish", a, b);
        TrafficSummary aSummary = await aTraffic;
        TrafficSummary bSummary = await bTraffic;
        aSummary.Sent!.Transmitted.Should().BeGreaterThan(0);
        bSummary.Sent!.Transmitted.Should().BeGreaterThan(0);

        await PumpAsync(
            clock,
            () => a.Rig.Received.Length >= bSummary.Sent.Transmitted
                && b.Rig.Received.Length >= aSummary.Sent.Transmitted
                && a.Rig.BurstFinished.Length == a.Rig.Receiving.Length
                && b.Rig.BurstFinished.Length == b.Rig.Receiving.Length
                && a.Session.AtRest
                && b.Session.AtRest,
            "each station to receive the other's datagrams",
            a,
            b);
        a.Session.EndOfRun();
        b.Session.EndOfRun();

        string[] aLines = await a.LinesAsync();
        string[] bLines = await b.LinesAsync();
        aLines.Should().Contain(l => l.Contains("Traffic sent to M0XYZ-1: ", StringComparison.Ordinal));
        aLines.Should().Contain(l => l.Contains("Traffic from M0XYZ-1: ", StringComparison.Ordinal) && l.Contains($"{bSummary.Sent.Transmitted} received", StringComparison.Ordinal));
        bLines.Should().Contain(l => l.Contains("Traffic sent to G4ABC-1: ", StringComparison.Ordinal));
        bLines.Should().Contain(l => l.Contains("Traffic from G4ABC-1: ", StringComparison.Ordinal) && l.Contains($"{aSummary.Sent.Transmitted} received", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Traffic_sequence_gaps_and_duplicates_are_counted_in_the_receive_summary()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, canTransmit: false, rig: new StationRig(seed: 12, cold: false));
        JoinAir(clock, sender.Rig, listener.Rig);
        sender.Begin();
        listener.Begin();

        DateTimeOffset time = clock.GetUtcNow();
        foreach (uint sequence in new uint[] { 1, 2, 4, 4 })
        {
            sender.Rig.Host.Send(
                Traffic.Make(sequence, time, 40),
                LinkAddress.FromAscii("M0XYZ-1"),
                LinkAddress.FromAscii("G4ABC-1"),
                Traffic.Protocol,
                new HostTag(sequence)).Should().Be(SendResult.Accepted);
        }

        await PumpAsync(
            clock,
            () => listener.Rig.Received.Length >= 4
                && listener.Rig.BurstFinished.Length == listener.Rig.Receiving.Length
                && listener.Session.AtRest,
            "the four traffic datagrams to arrive",
            sender,
            listener);
        listener.Session.EndOfRun();

        string[] heard = await listener.LinesAsync();
        string fromLine = heard.Should().ContainSingle(l => l.Contains("Traffic from ", StringComparison.Ordinal)).Subject;
        fromLine.Should().Contain("4 received, 1 lost, 1 duplicate, 160 bytes, ");
        fromLine.Should().Contain(" kbit/s in, ");
    }

    [Fact]
    public async Task A_traffic_restart_prints_the_earlier_run_figures_and_starts_fresh()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        await using var listener = new Side("M0XYZ-1", "G4ABC-1", seed: 12, clock, canTransmit: false, rig: new StationRig(seed: 12, cold: false));
        JoinAir(clock, sender.Rig, listener.Rig);
        sender.Begin();
        listener.Begin();
        DateTimeOffset time = clock.GetUtcNow();
        var sent = new (uint Sequence, DateTimeOffset Time)[]
        {
            (1, time),
            (2, time.AddSeconds(1)),
            (4, time.AddSeconds(2)),
            (1, time.AddSeconds(10)),
            (2, time.AddSeconds(11)),
        };
        foreach ((uint sequence, DateTimeOffset when) in sent)
        {
            sender.Rig.Host.Send(
                Traffic.Make(sequence, when, 24),
                LinkAddress.FromAscii("M0XYZ-1"),
                LinkAddress.FromAscii("G4ABC-1"),
                Traffic.Protocol,
                new HostTag(sequence + (uint)(when.Second * 100))).Should().Be(SendResult.Accepted);
        }

        await PumpAsync(
            clock,
            () => listener.Rig.Received.Length >= sent.Length
                && listener.Rig.BurstFinished.Length == listener.Rig.Receiving.Length
                && listener.Session.AtRest,
            "the five traffic datagrams to arrive",
            sender,
            listener);
        listener.Session.EndOfRun();

        string[] lines = await listener.LinesAsync();
        lines.Should().Contain(l => l.Contains("Traffic restart from G4ABC-1: 3 received, 1 lost, 0 duplicates, 72 bytes", StringComparison.Ordinal));
        string fromLine = lines.Should().ContainSingle(l => l.Contains("Traffic from ", StringComparison.Ordinal)).Subject;
        fromLine.Should().Contain("2 received, 0 lost, 0 duplicates, 48 bytes, ");
    }

    [Fact]
    public async Task A_cancelled_traffic_run_prints_its_summary_only_at_the_end_of_the_run()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, canTransmit: false, rig: new StationRig(seed: 12, cold: false));
        JoinAir(clock, sender.Rig, listener.Rig);
        sender.Begin();
        listener.Begin();
        using var stop = new CancellationTokenSource();

        Task<TrafficSummary> traffic = sender.Session.TrafficAsync(64, TimeSpan.FromMinutes(5), stop.Token);
        await PumpAsync(clock, () => sender.Rig.Transmitted.Length >= 1, "the first datagram to go", sender, listener);
        stop.Cancel();
        await PumpAsync(clock, () => traffic.IsCompleted && sender.Session.AtRest, "the traffic run to stop", sender, listener);
        await traffic;

        string[] before = sender.Lines();
        before.Should().NotContain(l => l.Contains("Traffic sent to ", StringComparison.Ordinal), "the command returns before the summary, so the caller can release the PTT first");
        sender.Session.EndOfRun();
        await PumpAsync(clock, () => sender.Session.AtRest, "the session to have nothing in hand", sender, listener);
        string[] after = await sender.LinesAsync();
        after.Should().Contain(l => l.Contains("Traffic sent to M0XYZ-1: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pending_traffic_datagram_is_cancelled_when_its_wait_passes_the_remaining_duration_and_ten_seconds()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        sender.Session.Start().Should().BeNull("no transmitter is started, so the datagram stays pending");
        Task<TrafficSummary> traffic = sender.Session.TrafficAsync(64, TimeSpan.FromSeconds(5), CancellationToken.None);

        clock.Elapse(TimeSpan.FromSeconds(14.9));
        traffic.IsCompleted.Should().BeFalse("the wait is the remaining duration plus 10 s");
        clock.Elapse(TimeSpan.FromMilliseconds(200));
        await Eventually.CompletesAsync(traffic, "the pending datagram wait to time out");
        TrafficSummary summary = await traffic;

        summary.Sent!.Sent.Should().Be(1);
        summary.Sent.Transmitted.Should().Be(0);
        string[] lines = await sender.LinesAsync();
        lines.Should().Contain(l => l.Contains("Cancelled the pending datagram; its fate is unknown", StringComparison.Ordinal));
        lines.Should().NotContain(l => l.Contains("Stopped before it was sent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Listen_throughput_excludes_time_after_it_stops()
    {
        var clock = new VirtualAir.Clock();
        await using var sender = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, canTransmit: false, rig: new StationRig(seed: 12, cold: false));
        JoinAir(clock, sender.Rig, listener.Rig);
        sender.Begin();
        listener.Begin();
        using var stop = new CancellationTokenSource();
        Task listening = listener.Session.ListenAsync(stop.Token);
        sender.Rig.Host.Send(
            Traffic.Make(1, clock.GetUtcNow(), 64),
            LinkAddress.FromAscii("M0XYZ-1"),
            LinkAddress.FromAscii("G4ABC-1"),
            Traffic.Protocol,
            new HostTag(1)).Should().Be(SendResult.Accepted);

        await PumpAsync(
            clock,
            () => listener.Rig.Received.Length >= 1
                && listener.Rig.BurstFinished.Length == listener.Rig.Receiving.Length
                && listener.Session.AtRest,
            "the traffic datagram to arrive",
            sender,
            listener);
        stop.Cancel();
        await PumpAsync(clock, () => listening.IsCompleted, "the listener to stop", sender, listener);
        clock.Elapse(TimeSpan.FromMinutes(5));
        listener.Session.EndOfRun();

        string[] lines = await listener.LinesAsync();
        string fromLine = lines.Should().ContainSingle(l => l.Contains("Traffic from ", StringComparison.Ordinal)).Subject;
        fromLine.Should().NotContain("0.00 kbit/s in", "shutdown time is not part of the throughput");
    }

    [Fact]
    public async Task The_session_traces_at_detail_to_read_the_carrier_method_with_a_runlog_or_without()
    {
        var clock = new VirtualAir.Clock();
        await using var plain = new Side("G4ABC-1", null, seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        plain.Session.Start().Should().BeNull();
        plain.Rig.Host.TraceLevel.Should().Be(TraceLevel.Detail, "the hiss in use is only said at Detail; what is printed is chosen by the session");

        string path = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-runlog-{Guid.NewGuid():N}.jsonl");
        try
        {
            var logRig = new StationRig(seed: 12, cold: false, runLogFile: path);
            await using var withLog = new Side("M0XYZ-1", null, seed: 12, clock, rig: logRig);
            withLog.Session.Start().Should().BeNull();
            withLog.Rig.Host.RunLogEnabled.Should().BeTrue();
            withLog.Rig.Host.TraceLevel.Should().Be(TraceLevel.Detail, "a runlog already traces at Detail, so the hold can be read");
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
    public async Task A_status_line_names_a_known_neighbour_and_an_unknown_one_gets_nothing()
    {
        var clock = new VirtualAir.Clock();
        var radio = new FakeRadio();
        await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
        await using var listener = new Side("M0XYZ-1", null, seed: 12, clock, rig: new StationRig(seed: 12, radio: radio, cold: false));
        pinger.Rig.Air.OnKey = () => radio.Set(true);
        pinger.Rig.Air.OnUnkey = () => radio.Set(false);
        JoinAir(clock, pinger.Rig, listener.Rig);
        pinger.Begin();
        listener.Begin();

        Task<PingSummary> ping = pinger.Session.PingAsync(2, 32, CancellationToken.None);
        await PumpAsync(clock, () => ping.IsCompleted, "both pings to be answered", pinger, listener);
        (await ping).Answered.Should().Be(2);
        await PumpAsync(
            clock,
            () => pinger.Rig.Host.SampleCount >= 10 * 48000 && pinger.Session.AtRest && listener.Session.AtRest,
            "the 10 s status tick",
            pinger,
            listener);

        string[] pingerLines = await pinger.LinesAsync();
        string[] lines = await listener.LinesAsync();
        string status = lines.Should().ContainSingle(l => l.Contains("Neighbour G4ABC-1: ", StringComparison.Ordinal)).Subject;
        status.Should().Contain("signal ");
        status.Should().Contain(" dB");
        status.Should().Contain("key-up lead 88 ms");
        status.Should().Contain("decoded, ");
        status.Should().Contain("failed in the last 10 s");
        LinkStateEvent link = pinger.Rig.Host.Snapshot().Should().ContainSingle(s => s.Address.Key == LinkAddress.FromAscii("M0XYZ-1").Key).Subject;
        link.RecommendedRateBitsPerSecond.Should().NotBeNull();
        int? backFormat = StatusLines.BackFormat(link);
        backFormat.Should().NotBeNull();
        string pingerStatus = pingerLines.Should().ContainSingle(l => l.Contains("Neighbour M0XYZ-1: ", StringComparison.Ordinal)).Subject;
        link.Format.Should().NotBeNull();
        pingerStatus.Should().Contain($"out {PingSummary.Rate(link.RateBitsPerSecond!.Value)} kbit/s (format {link.Format})");
        pingerStatus.Should().Contain($"back {PingSummary.Rate(link.RecommendedRateBitsPerSecond!.Value)} kbit/s (format {backFormat})");

        var quietClock = new VirtualAir.Clock();
        await using var quiet = new Side("M0XYZ-1", null, seed: 13, quietClock, canTransmit: false, rig: new StationRig(seed: 13, cold: false));
        quiet.Begin();
        await PumpAsync(quietClock, () => quiet.Rig.Host.SampleCount >= 10 * 48000, "the 10 s status tick with no neighbour", quiet);
        string[] none = await quiet.LinesAsync();
        none.Should().NotContain(l => l.Contains("Neighbour ", StringComparison.Ordinal), "an unknown neighbour gets no line");
    }

    [Fact]
    public async Task The_runlog_is_valid_json_lines_one_per_burst_and_counts_match_the_station()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-runlog-{Guid.NewGuid():N}.jsonl");
        try
        {
            var clock = new VirtualAir.Clock();
            await using var pinger = new Side("G4ABC-1", "M0XYZ-1", seed: 11, clock, rig: new StationRig(seed: 11, cold: false));
            var listenerRig = new StationRig(seed: 12, cold: false, runLogFile: path);
            var listener = new Side("M0XYZ-1", null, seed: 12, clock, rig: listenerRig);
            var receivedQualities = new List<double?>();
            listenerRig.Host.Received += e => receivedQualities.Add(e.QualityDb);
            TransmittedEvent[] transmittedEvents;
            BurstFinishedEvent[] finishedEvents;
            ModemSentEvent[] modemSentEvents;
            int receiving;
            try
            {
                JoinAir(clock, pinger.Rig, listener.Rig);
                pinger.Begin();
                listener.Begin();
                Task<PingSummary> ping = pinger.Session.PingAsync(2, 32, CancellationToken.None);
                await PumpAsync(clock, () => ping.IsCompleted, "both pings to be answered", pinger, listener);
                (await ping).Answered.Should().Be(2);
                await PumpAsync(
                    clock,
                    () => listener.Rig.BurstFinished.Length == listener.Rig.Receiving.Length && listener.Session.AtRest,
                    "the listener's bursts to close",
                    pinger,
                    listener);
                receiving = listenerRig.Receiving.Length;
                transmittedEvents = [.. listenerRig.Transmitted];
                finishedEvents = [.. listenerRig.BurstFinished];
                modemSentEvents = [.. listenerRig.ModemSent];
                await listener.LinesAsync();
            }
            finally
            {
                await listener.DisposeAsync();
            }

            string[] lines = File.ReadAllLines(path);
            lines.Should().NotBeEmpty();
            var records = new List<JsonElement>();
            foreach (string line in lines)
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                doc.RootElement.ValueKind.Should().Be(JsonValueKind.Object);
                doc.RootElement.TryGetProperty("utc", out _).Should().BeTrue();
                doc.RootElement.TryGetProperty("mono", out _).Should().BeTrue();
                doc.RootElement.TryGetProperty("kind", out _).Should().BeTrue();
                records.Add(doc.RootElement.Clone());
            }

            double lastMono = -1;
            foreach (JsonElement record in records)
            {
                double mono = record.GetProperty("mono").GetDouble();
                mono.Should().BeGreaterThanOrEqualTo(lastMono);
                lastMono = mono;
            }

            JsonElement[] rx = [.. records.Where(r => r.GetProperty("direction").GetString() == "rx")];
            JsonElement[] txTransmitted = [.. records.Where(r => r.GetProperty("kind").GetString() == "transmitted")];
            JsonElement[] txModem = [.. records.Where(r => r.GetProperty("direction").GetString() == "tx" && r.GetProperty("kind").GetString() != "transmitted" && r.GetProperty("kind").GetString() != "dropped")];
            rx.Should().HaveCount(receiving, "one record per received burst bracket");
            txTransmitted.Should().HaveCount(transmittedEvents.Length, "one transmitted record per transmitted burst");
            txModem.Should().HaveCount(modemSentEvents.Length, "one record for each burst the station sent on its own");

            for (int i = 0; i < rx.Length; i++)
            {
                JsonElement record = rx[i];
                BurstFinishedEvent finished = finishedEvents[i];
                string kind = record.GetProperty("kind").GetString()!;
                if (finished.Decoded)
                {
                    kind.Should().BeOneOf("decoded", "report", "identification");
                }
                else
                {
                    kind.Should().Be("failed");
                }

                record.GetProperty("format").ValueKind.Should().Be(JsonValueKind.Null, "received burst format is not available from the host's events");
                record.GetProperty("low_hz").ValueKind.Should().Be(JsonValueKind.Null);
                record.GetProperty("top_hz").ValueKind.Should().Be(JsonValueKind.Null);
                record.GetProperty("rate_kbit_s").ValueKind.Should().Be(JsonValueKind.Null);
                record.GetProperty("station").GetString().Should().Be("M0XYZ-1");
                record.GetProperty("ptt").ValueKind.Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
            }

            foreach (TransmittedEvent transmittedEvent in transmittedEvents)
            {
                JsonElement record = txTransmitted.Should().ContainSingle(r =>
                    r.GetProperty("burst").GetInt32() == transmittedEvent.Burst
                    && r.GetProperty("tags").EnumerateArray().Any(t => t.GetInt64() == transmittedEvent.Tag.Value)).Subject;
                record.GetProperty("direction").GetString().Should().Be("tx");
                record.GetProperty("station").GetString().Should().Be("M0XYZ-1");
                record.GetProperty("format").GetInt32().Should().Be(transmittedEvent.Format!.Value);
                record.GetProperty("low_hz").GetDouble().Should().BeApproximately(StandardFormats.Describe(transmittedEvent.Format!.Value).LowHz, 0.001);
                record.GetProperty("top_hz").GetDouble().Should().BeApproximately(StandardFormats.Describe(transmittedEvent.Format!.Value).TopHz, 0.001);
                record.GetProperty("rate_kbit_s").GetDouble().Should().BeApproximately(transmittedEvent.RateBitsPerSecond / 1000.0, 1e-3);
                record.GetProperty("airtime_s").GetDouble().Should().BeApproximately(transmittedEvent.AirtimeSeconds, 1e-3);
            }

            foreach (double? quality in receivedQualities)
            {
                quality.Should().NotBeNull();
                rx.Where(r => r.GetProperty("kind").GetString() == "decoded")
                    .Should().Contain(r => Math.Abs(r.GetProperty("quality_db").GetDouble() - quality!.Value) <= 0.001,
                        "each decoded record carries the quality of its datagram");
            }

            foreach (ModemSentEvent sent in modemSentEvents)
            {
                txModem.Should().Contain(r => r.GetProperty("format").GetInt32() == sent.Format);
            }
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
