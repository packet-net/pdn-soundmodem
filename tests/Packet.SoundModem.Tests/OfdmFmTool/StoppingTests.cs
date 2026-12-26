using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>
/// Issue #999: what Ctrl-C, SIGTERM, SIGHUP, SIGQUIT and SIGTSTP do to a run. The signal handlers in the tool's Program call exactly these methods; the deadline runs on a fake clock.
/// </summary>
public class StoppingTests
{
    private sealed class Run
    {
        public FakeTimeProvider Clock { get; } = new();

        public List<string> Said { get; } = [];

        public List<int> Exits { get; } = [];

        public int Releases;

        public Stopping Stopping { get; }

        public Run()
        {
            Stopping = new Stopping(Clock, line => { lock (Said) { Said.Add(line); } }, code => { lock (Exits) { Exits.Add(code); } });
            Stopping.Arm(() => Interlocked.Increment(ref Releases), line => { lock (Said) { Said.Add(line); } });
        }
    }

    [Fact]
    public void The_first_ctrl_c_asks_the_command_to_wind_up_and_leaves_the_transmitter_to_send_its_disconnect()
    {
        var run = new Run();

        run.Stopping.Interrupt(keyboard: true).Should().BeTrue("the signal is handled: the run winds up");

        run.Stopping.Token.IsCancellationRequested.Should().BeTrue();
        run.Stopping.AtOnce.IsCancellationRequested.Should().BeFalse();
        run.Releases.Should().Be(0, "a call still has its DISC to send");
        run.Said.Should().Equal("Stopping; Ctrl-C again to stop at once");
    }

    [Fact]
    public void A_second_ctrl_c_releases_the_ptt_and_lets_the_signal_end_the_process()
    {
        var run = new Run();
        run.Stopping.Interrupt(keyboard: true);

        run.Stopping.Interrupt(keyboard: true).Should().BeFalse("the signal's default action ends the process");

        run.Releases.Should().Be(1);
        run.Stopping.AtOnce.IsCancellationRequested.Should().BeTrue();
        run.Said.Should().EndWith("Stopping at once; PTT released");
    }

    [Fact]
    public void A_second_sigterm_does_the_same()
    {
        var run = new Run();
        run.Stopping.Interrupt(keyboard: false).Should().BeTrue();
        run.Releases.Should().Be(0);

        run.Stopping.Interrupt(keyboard: false).Should().BeFalse();

        run.Releases.Should().Be(1);
        run.Said.Should().Equal("Stopping", "Stopping at once; PTT released");
    }

    [Fact]
    public void A_hang_up_releases_the_ptt_at_once_and_stops_without_winding_up()
    {
        var run = new Run();

        run.Stopping.HangUp();

        run.Releases.Should().Be(1, "an ssh session that drops must not leave the radio keyed");
        run.Stopping.Token.IsCancellationRequested.Should().BeTrue();
        run.Stopping.AtOnce.IsCancellationRequested.Should().BeTrue("there is no time to wind up: nothing more can be sent");
    }

    [Fact]
    public void Ctrl_z_releases_the_ptt_and_stops_rather_than_leave_it_keyed_in_a_suspended_process()
    {
        var run = new Run();

        run.Stopping.Suspend();

        run.Releases.Should().Be(1);
        run.Stopping.Token.IsCancellationRequested.Should().BeTrue();
        run.Stopping.AtOnce.IsCancellationRequested.Should().BeTrue();
        run.Said.Should().Equal("Ctrl-Z; PTT released, stopping");
    }

    [Fact]
    public void A_run_that_has_not_stopped_by_the_deadline_has_its_ptt_released_and_the_process_ended()
    {
        var run = new Run();
        run.Stopping.Interrupt(keyboard: true);

        run.Clock.Advance(Stopping.Limit - TimeSpan.FromMilliseconds(1));
        run.Exits.Should().BeEmpty();
        run.Releases.Should().Be(0);

        run.Clock.Advance(TimeSpan.FromMilliseconds(1));
        run.Releases.Should().Be(1);
        run.Exits.Should().Equal(1);
        run.Said.Should().EndWith("Not stopped 20 s after it was asked to; PTT released, exiting");
    }

    [Fact]
    public void A_run_that_ends_in_time_is_not_ended_by_the_deadline()
    {
        var run = new Run();
        run.Stopping.Interrupt(keyboard: true);

        run.Stopping.Dispose();
        run.Clock.Advance(Stopping.Limit * 2);

        run.Exits.Should().BeEmpty();
        run.Releases.Should().Be(0);
    }
}
