using System.Globalization;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// What the tool does when it is asked to stop: Ctrl-C, SIGTERM, SIGHUP, SIGQUIT and SIGTSTP all come here.
/// </summary>
/// <remarks>
/// <para><b>Ctrl-C or SIGTERM, the first time.</b> The command winds up: a call sends its DISC and waits a few seconds for the answer, an answer stops answering. The transmitter keeps running for that, and
/// the PTT is released first thing when the command has ended. A command armed with <see cref="Arm"/>'s release-before-say releases its PTT before this line is printed. A deadline of <see cref="Limit"/> starts at the same moment; if the run has not ended by then, the PTT is released and the process exits with code 1.</para>
/// <para><b>Ctrl-C or SIGTERM again.</b> The PTT is released at once and the signal's default action ends the process.</para>
/// <para><b>SIGHUP or SIGQUIT.</b> The terminal or the session has gone (an ssh connection that dropped): the PTT is released at once, and the command stops without winding up. Without a handler the kernel
/// ends the process on SIGHUP with nothing run at all, and a CM108's GPIO stays latched with the radio keyed.</para>
/// <para><b>SIGTSTP.</b> Ctrl-Z would freeze the process with the radio keyed, so it is not suspended: it is treated as SIGHUP is.</para>
/// <para>Every release here runs on a thread of its own and is waited for at most <see cref="ReleaseWait"/>, so a PTT that blocks cannot keep the process alive.</para>
/// </remarks>
internal sealed class Stopping : IDisposable
{
    /// <summary>How long a run has, from the first request to stop, before the process is ended regardless.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>How long a release from here is waited for.</summary>
    internal static readonly TimeSpan ReleaseWait = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _windUp = new();
    private readonly CancellationTokenSource _atOnce = new();
    private readonly TimeProvider _time;
    private readonly Action<int> _exit;
    private readonly Lock _gate = new();
    private Action<string> _say;
    private Action? _release;
    private bool _releaseBeforeSay;
    private Func<bool>? _confirmed;
    private ITimer? _deadline;
    private int _requests;
    private bool _finished;

    /// <param name="time">The clock the deadline runs on.</param>
    /// <param name="say">Where the lines go until <see cref="Arm"/> gives the run's own log.</param>
    /// <param name="exit">Ends the process with a code: <see cref="Environment.Exit"/> in the tool.</param>
    public Stopping(TimeProvider time, Action<string> say, Action<int> exit)
    {
        _time = time;
        _say = say;
        _exit = exit;
    }

    /// <summary>Cancelled at the first request to stop: the command winds up.</summary>
    public CancellationToken Token => _windUp.Token;

    /// <summary>Cancelled when there is no time to wind up: the PTT has been released, so nothing more can be sent.</summary>
    public CancellationToken AtOnce => _atOnce.Token;

    /// <summary>Gives the release for the PTT now open, and the run's log. With <paramref name="releaseBeforeSay"/> the first Ctrl-C or SIGTERM releases the PTT before it prints its line. <paramref name="confirmed"/> says whether the release unkeyed without error: "PTT released" is printed only then.</summary>
    public void Arm(Action release, Action<string> say, bool releaseBeforeSay = false, Func<bool>? confirmed = null)
    {
        lock (_gate)
        {
            _release = release;
            _say = say;
            _releaseBeforeSay = releaseBeforeSay;
            _confirmed = confirmed;
        }
    }

    /// <summary>Ctrl-C (<paramref name="keyboard"/>) or SIGTERM. True: handled, the run winds up. False: the second request; the PTT has been released and the signal's default action should end the process.</summary>
    public bool Interrupt(bool keyboard)
    {
        if (Interlocked.Increment(ref _requests) == 1)
        {
            bool releaseFirst;
            lock (_gate)
            {
                releaseFirst = _releaseBeforeSay;
            }

            if (releaseFirst)
            {
                ReleaseNow();
            }

            Say(keyboard ? "Stopping; Ctrl-C again to stop at once" : "Stopping");
            Begin();
            _windUp.Cancel();
            return true;
        }

        ReleaseNow();
        Say($"Stopping at once; {Released()}");
        _atOnce.Cancel();
        return false;
    }

    /// <summary>SIGHUP or SIGQUIT: the PTT is released at once and the command stops without winding up.</summary>
    public void HangUp() => AtOnceFor("Hung up");

    /// <summary>SIGTSTP (Ctrl-Z): as <see cref="HangUp"/>. A suspended process would leave the radio keyed, so it ends instead.</summary>
    public void Suspend() => AtOnceFor("Ctrl-Z");

    private void AtOnceFor(string why)
    {
        Interlocked.Increment(ref _requests);
        ReleaseNow();
        Say($"{why}; {Released()}, stopping");
        Begin();
        _atOnce.Cancel();
        _windUp.Cancel();
    }

    /// <summary>The run has ended: the deadline no longer applies.</summary>
    public void Dispose()
    {
        ITimer? deadline;
        lock (_gate)
        {
            _finished = true;
            _release = null;
            deadline = _deadline;
            _deadline = null;
        }

        deadline?.Dispose();
    }

    private void Begin()
    {
        lock (_gate)
        {
            if (_finished || _deadline is not null)
            {
                return;
            }

            _deadline = _time.CreateTimer(_ => Expire(), null, Limit, Timeout.InfiniteTimeSpan);
        }
    }

    private void Expire()
    {
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }
        }

        ReleaseNow();
        Say($"Not stopped {Limit.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s after it was asked to; {Released()}, exiting");
        _exit(1);
    }

    private string Released()
    {
        Func<bool>? confirmed;
        lock (_gate)
        {
            confirmed = _confirmed;
        }

        return confirmed is null || confirmed() ? "PTT released" : Transmitter.ReleaseFailedLine;
    }

    private void Say(string line)
    {
        Action<string> say;
        lock (_gate)
        {
            say = _say;
        }

        try
        {
            say(line);
        }
        catch (Exception)
        {
            // A terminal that has gone cannot be written to; stopping goes ahead.
        }
    }

    private void ReleaseNow()
    {
        Action? release;
        lock (_gate)
        {
            release = _release;
        }

        if (release is null)
        {
            return;
        }

        var releasing = new Thread(() =>
        {
            try
            {
                release();
            }
            catch (Exception)
            {
                // Best effort: whatever the PTT says, the process goes on stopping.
            }
        })
        {
            IsBackground = true,
            Name = "ptt-release",
        };
        releasing.Start();
        releasing.Join(ReleaseWait);
    }
}
