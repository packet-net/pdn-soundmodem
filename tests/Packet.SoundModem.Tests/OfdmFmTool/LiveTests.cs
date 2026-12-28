using AwesomeAssertions;
using M0LTE.OfdmFm;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary><c>--live</c>: the view from the station's events, and the screen that draws it, on a clock the test moves and a terminal that is a list.</summary>
public class LiveTests
{
    private const int Width = 100;

    private static readonly LinkAddress Peer = LinkAddress.FromAscii("M0XYZ-1");

    private readonly FakeTimeProvider _clock = new();
    private readonly LiveView _view;
    private int _burst;

    public LiveTests() => _view = new LiveView("G4ABC-1", "M0XYZ-1", _clock);

    private string[] Screen => _view.Render(Width, colour: false);

    private string State => Screen[0][..15].Trim();

    private void Pass(double seconds) => _clock.Advance(TimeSpan.FromSeconds(seconds));

    private void Send(double kbit, int bytes)
    {
        _view.Keyed(true);
        Pass(0.8);
        _view.Keyed(false);
        _view.Transmitted(new TransmittedEvent(new HostTag(1), Peer, ++_burst, 5, kbit * 1000, 0.8, 0, 1, 2));
        _view.DataSent(bytes);
    }

    private void Hear(bool decoded = true, double signal = 24, int bytes = 0)
    {
        _view.Receiving(new ReceivingEvent(Peer, 0));
        Pass(0.4);
        if (bytes > 0)
        {
            _view.Received(new ReceivedEvent(new byte[bytes], Peer, 0xF0, Addressing.ToThisStation, null, signal), countDatagram: true);
        }

        _view.BurstFinished(new BurstFinishedEvent(Peer, decoded));
    }

    private void Link(double back, LinkPathState path = LinkPathState.Up) =>
        _view.LinkState(new LinkStateEvent(Peer, true, 5, 12500, back * 1000, 300, default, 0, false, 300, 1, 2, path));

    private static void Show(string moment, string[] screen) => Console.WriteLine($"== {moment}\n{string.Join('\n', screen)}");

    [Fact]
    public void An_idle_station_is_clear_with_nothing_keyed_and_empty_graphs()
    {
        _view.Occupancy(new ChannelOccupancyShare(0.02, 0, 0, 0.02));
        _view.Line("12:00:00.00  Listening as G4ABC-1, answering pings");
        Pass(75);

        string[] screen = Screen;
        Show("idle", screen);
        State.Should().Be("CLEAR");
        screen.Should().HaveCount(16);
        screen[0].Should().EndWith("G4ABC-1 and M0XYZ-1, 1:15");
        screen[1].Should().StartWith("[ -- ] [ -- ]").And.Contain("Channel 2% busy in the last minute, 0% own");
        screen[3].Should().StartWith("Send     -").And.EndWith("|" + new string(' ', 60));
        screen[9].Should().Be("Bursts  0 sent, 0 not decoded; 0 received, 0 not decoded; 0 retries");
        screen[12].Should().EndWith("answering pings");
    }

    [Fact]
    public void A_transfer_and_then_a_failed_burst()
    {
        for (int i = 0; i < 40; i++)
        {
            double rate = i < 10 ? 5.34 : i < 20 ? 12.5 : 23.1;
            Link(rate / 2);
            Send(rate, 200 * (int)rate);
            Pass(0.5);
            Hear(bytes: 20);
            Pass(4);
        }

        _view.Occupancy(new ChannelOccupancyShare(0.31, 0.2, 0.11, 0));
        _view.Line("12:00:01.00  Connected to M0XYZ-1");
        _view.Keyed(true);
        string[] sending = Screen;
        Show("mid-transfer", sending);
        State.Should().Be("SENDING");
        sending[1].Should().StartWith("[ TX ] [ -- ]");
        sending[3].Should().StartWith("Send     23.1 kbit/s").And.Contain("#");
        sending[4].Should().StartWith("         peak 23.1");
        sending[6].Should().StartWith("Can hear 11.6 kbit/s");
        sending[8].Should().StartWith("         signal 24 dB");
        sending[9].Should().Be("Bursts  40 sent, 0 not decoded; 40 received, 0 not decoded; 0 retries");
        sending[10].Should().Be("Data    sent 126000 bytes at 4.5 kbit/s; received 800 bytes at 0.03 kbit/s");

        _view.Keyed(false);
        Hear(decoded: false);
        _view.Retry();
        _view.Line("12:03:50.00  Link to M0XYZ-1: T1 expiry, retry 1 of 10, path up");
        string[] failed = Screen;
        Show("after a failed burst", failed);
        State.Should().Be("RETRY");
        failed[8].Should().EndWith("x");
        failed[9].Should().Be("Bursts  40 sent, 0 not decoded; 40 received, 1 not decoded; 1 retry");
    }

    [Fact]
    public void The_carrier_row_is_always_there_and_amber_when_there_is_none_or_the_radio_is_lost()
    {
        var method = new CarrierMethod(radioAsked: true);
        _view.CarrierFrom(method);
        string Row() => _view.Render(Width, colour: true)[2];

        Row().Should().Be("Carrier finding (radio: no report yet)", "a quiet channel is no fault");
        method.Link(true);
        Row().Should().Be("Carrier \e[33mfinding (radio: no link)\e[0m");
        method.Link(false);
        method.Radio(true);
        Row().Should().Be("Carrier radio (Tait)");
        method.Trace("Hiss floor -33 dBFS at the top of the band");
        method.Radio(false);
        Row().Should().Be("Carrier \e[33mhiss 10-16 kHz (radio lost)\e[0m");

        var audio = new CarrierMethod(radioAsked: false);
        _view.CarrierFrom(audio);
        Row().Should().Be("Carrier finding");
        audio.Trace("Hiss floor -67 dBFS between 4 and 5 kHz");
        Row().Should().Be("Carrier hiss 4-5 kHz");
        audio.Trace("No hiss floor: the top of the band is too quiet");
        Row().Should().Be("Carrier \e[33mnone\e[0m");
        Screen.Should().HaveCount(16);
    }

    [Fact]
    public void A_failure_is_red_for_five_seconds_and_until_something_is_heard_or_thirty_seconds_pass()
    {
        _view.SentNotDecoded();
        Hear();
        State.Should().Be("NOT DECODED", "the report that said so is itself a good burst");
        Pass(5);
        State.Should().Be("CLEAR");

        _view.Retry();
        Pass(29);
        State.Should().Be("RETRY");
        Pass(1);
        State.Should().Be("CLEAR");
    }

    [Fact]
    public void Waiting_and_a_busy_channel_are_amber_and_a_fault_stays()
    {
        _view.ChannelBusy(true);
        State.Should().Be("BUSY");
        _view.Expect(true);
        State.Should().Be("WAITING");
        _view.Receiving(new ReceivingEvent(Peer, 0));
        State.Should().Be("RECEIVING");
        _view.BurstFinished(new BurstFinishedEvent(Peer, true));
        _view.ChannelBusy(false);
        State.Should().Be("CLEAR", "what was heard is the answer");

        Link(10, LinkPathState.BeingQueried);
        State.Should().Be("WAITING");
        Link(10, LinkPathState.Gone);
        State.Should().Be("NO ANSWER");
        Pass(30);
        Link(10, LinkPathState.Gone);
        State.Should().Be("CLEAR", "the same news again is not a new failure");

        _view.Starting(true);
        State.Should().Be("SETTING LEVEL");
        _view.Fault("PTT FAULT");
        Hear();
        Pass(600);
        State.Should().Be("PTT FAULT");
    }

    [Fact]
    public void The_graph_moves_left_with_time_and_keeps_a_failure_as_an_x()
    {
        Send(10, 10);
        _view.SentNotDecoded();
        Pass(5);
        Send(20, 10);
        string row = Screen[5];
        row[^2..].Should().Be("x#");
        Pass(10);
        Screen[5][^4..].Should().Be("x#  ");
        Pass(5 * LiveView.Columns);
        Screen[5][24..].Should().BeEquivalentTo(new string(' ', LiveView.Columns));
    }

    [Fact]
    public void The_receive_rate_comes_from_the_trace_when_the_station_has_no_link_to_the_sender()
    {
        var view = new LiveView("G4ABC-1", null, _clock);
        view.Render(Width, false)[0].Should().Contain("G4ABC-1 and nobody yet");
        view.BurstFinished(new BurstFinishedEvent(Peer, true));
        view.PathTrace("Path from M0XYZ-1 is good for 70.4 kbit/s (was 54.9)");
        view.Render(Width, false)[0].Should().Contain("G4ABC-1 and M0XYZ-1");
        view.Render(Width, false)[6].Should().StartWith("Can hear 70.4 kbit/s").And.EndWith("#");
    }

    [Fact]
    public void A_third_stations_figures_are_never_shown_for_the_peer()
    {
        LinkAddress third = LinkAddress.FromAscii("G0OTH-1");
        _view.BurstFinished(new BurstFinishedEvent(third, true));
        _view.PathTrace("Path from G0OTH-1 is good for 70.4 kbit/s");
        _view.Received(new ReceivedEvent(new byte[5], third, 0xF0, Addressing.ToThisStation, null, 40), countDatagram: true);

        Screen[6].Should().StartWith("Can hear -");
        Screen[7].Should().NotContain("peak");
        Screen[8].Should().NotContain("signal").And.EndWith(".", "the burst itself is marked");

        _view.PathTrace("Path from M0XYZ-1 is good for 12.5 kbit/s");
        Screen[6].Should().StartWith("Can hear 12.5 kbit/s");
    }

    [Fact]
    public async Task A_terminal_that_has_stopped_taking_output_does_not_hold_up_the_close()
    {
        var letGo = new ManualResetEventSlim();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stalled = false;
        void Write(string text)
        {
            if (Volatile.Read(ref stalled))
            {
                stuck.TrySetResult();
                letGo.Wait();
            }
        }

        var screen = new LiveScreen(_view, Write, () => (80, 24), colour: false, typing: false, _clock, closeWait: TimeSpan.Zero);
        screen.Open();
        Volatile.Write(ref stalled, true);
        screen.Close();

        // Only reached because the close came back: nothing lets the write go before this.
        await stuck.Task;
        letGo.Set();
    }

    [Fact]
    public void Lines_are_cut_at_the_width_and_colours_take_no_room()
    {
        Send(20, 10);
        Hear(decoded: false);
        _view.Line(new string('a', 300));
        foreach (int width in new[] { 1, 10, 24, 40, 79, 200 })
        {
            string[] plain = _view.Render(width, colour: false);
            plain.Should().OnlyContain(line => line.Length <= width && line.All(c => c >= ' ' && c <= '~'));
            _view.Render(width, colour: true).Select(line => System.Text.RegularExpressions.Regex.Replace(line, "\e\\[[0-9;]*m", ""))
                .Should().Equal(plain);
        }
    }

    [Fact]
    public void The_screen_prints_lines_until_it_opens_draws_what_changed_and_gives_the_terminal_back()
    {
        var written = new List<string>();
        (int, int) size = (80, 24);
        var screen = new LiveScreen(_view, written.Add, () => size, colour: false, typing: false, _clock, Timeout.InfiniteTimeSpan);
        screen.Line("before");
        screen.RoutineLine("routine before");
        written.Should().Equal("before\n", "routine before\n");

        written.Clear();
        screen.Open();
        written[0].Should().Be("\e[?1049h\e[?25l");
        written[1].Should().StartWith("\e[2J\e[1;1H");

        written.Clear();
        _view.Keyed(true);
        screen.RoutineLine("not shown");
        screen.Line("shown");
        _clock.Advance(LiveScreen.Refresh);
        written.Should().ContainSingle().Which.Should().Contain("[ TX ]").And.Contain("shown").And.NotContain("not shown").And.NotContain("\e[2J");
        _clock.Advance(LiveScreen.Refresh);
        written.Should().ContainSingle("nothing changed");

        size = (40, 8);
        _clock.Advance(LiveScreen.Refresh);
        written[^1].Should().StartWith("\e[2J").And.Contain("\e[8;1H").And.NotContain("\e[9;1H");

        written.Clear();
        screen.Close();
        written.Should().ContainSingle().Which.Should().StartWith("\e[0m\e[?25h\e[?1049l").And.Contain("shown\n");
        screen.Close();
        screen.Open();
        screen.Line("after");
        _clock.Advance(TimeSpan.FromSeconds(10));
        written.Should().HaveCount(2, "a closed screen stays closed");
        written[^1].Should().Be("after\n");
    }

    [Fact]
    public async Task What_is_typed_keeps_its_place_and_the_row_is_clear_after_enter()
    {
        var written = new List<string>();
        var screen = new LiveScreen(_view, written.Add, () => (80, 24), colour: false, typing: true, _clock, Timeout.InfiniteTimeSpan);
        TextReader input = screen.Input(new StringReader("hello\n"));
        screen.Open();
        written[0].Should().Be("\e[?1049h", "the cursor shows where the typing goes");
        written[1].Should().EndWith("\e[17;1H> ");

        _view.Keyed(true);
        _clock.Advance(LiveScreen.Refresh);
        written[^1].Should().StartWith("\e7").And.EndWith("\e8");
        (await input.ReadLineAsync(CancellationToken.None)).Should().Be("hello");
        written[^1].Should().StartWith("\e[2J").And.Contain("  > hello", "what was sent stays in sight").And.EndWith("\e[17;1H> ");
        screen.Close();
    }

    [Fact]
    public void Only_the_trace_of_good_bursts_is_routine()
    {
        static bool Routine(string text, TraceLevel level = TraceLevel.Flow) => ToolSession.IsRoutine(new TraceEvent(0, level, text));
        Routine("Sent 3 datagrams to M0XYZ-1 at 70.4 kbit/s, 0.35 s on air").Should().BeTrue();
        Routine("Heard M0XYZ-1: 2 datagrams, signal 31 dB").Should().BeTrue();
        Routine("Queued a 30 byte datagram for M0XYZ-1: 2 waiting", TraceLevel.Detail).Should().BeTrue();
        Routine("Heard station 9 but could not decode it").Should().BeFalse();
        Routine("Told by M0XYZ-1: our burst was not decoded, we can send at 12.5 kbit/s").Should().BeFalse();
        Routine("No answer from M0XYZ-1 to the query: asking again, 2").Should().BeFalse();
    }

    [Fact]
    public void The_option_is_for_the_commands_that_run_a_station_for_a_while()
    {
        string[] rest = ["--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--live"];
        string[] to = ["--to", "M0XYZ"];
        CommandLine.Parse(["listen", .. rest]).Options!.Live.Should().BeTrue();
        CommandLine.Parse(["answer", .. rest]).Options!.Live.Should().BeTrue();
        foreach (string verb in new[] { "ping", "traffic", "call" })
        {
            CommandLine.Parse([verb, .. rest, .. to]).Options!.Live.Should().BeTrue();
        }

        CommandLine.Parse(["send", .. rest, .. to, "hello"]).Error.Should().Be("--live does not apply to send: see pdn-ofdm --help");
        CommandLine.Parse(["tone", .. rest, "--channel", "12.5"]).Error.Should().Be("--live does not apply to tone: see pdn-ofdm --help");
        CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC"]).Options!.Live.Should().BeFalse();
        Usage.Text.Should().Contain("--live");
    }
}
