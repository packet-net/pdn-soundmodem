using System.Globalization;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// The tool's transmitter: the channel's transmit loop on a cancellation of its own, and the PTT behind a release that nothing keys after.
/// </summary>
/// <remarks>
/// <para><b>Release first.</b> <see cref="DisposeAsync"/> releases the PTT before anything else, then stops the loop and waits for it for at most <see cref="StopWait"/>. A write to the device that never returns
/// (a pipe whose reader has stopped, a driver that stalls instead of failing) therefore cannot hold the radio keyed, and cannot hold up the rest of the shutdown for longer than that.</para>
/// <para><b>Key-up limit.</b> No transmission but a long <c>tone</c> is keyed for anything like <see cref="KeyUpLimit"/> (see <see cref="Runner"/>), and a tone's limit is just above its length
/// (<see cref="LimitForTone"/>). A key-up still running after its limit is a device that has stopped taking audio, so the PTT is released for good, whatever the loop is doing, and the owner is told.</para>
/// <para><b>Its own cancellation.</b> The loop is not stopped by the command's stop: a call that is asked to stop still has a DISC to send, and an answer still has its reply to one.</para>
/// </remarks>
internal sealed class Transmitter : IAsyncDisposable
{
    /// <summary>The longest a key-up may run before the PTT is released regardless: well over the longest transmission the tool makes, and under a typical radio's own time-out timer.</summary>
    internal static readonly TimeSpan KeyUpLimit = TimeSpan.FromSeconds(30);

    /// <summary>The limit for <c>tone</c>: its length and 5 s for TXDELAY, tail and the card's buffer, and never under <see cref="KeyUpLimit"/>.</summary>
    internal static TimeSpan LimitForTone(int seconds) => TimeSpan.FromSeconds(Math.Max(KeyUpLimit.TotalSeconds, seconds + 5));

    /// <summary>How long stopping waits for the loop once the PTT is released. A loop stuck in a write is left behind.</summary>
    internal static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    private readonly ReleasablePtt _releasable;
    private readonly TimeProvider _time;
    private TimeSpan _keyUpLimit = KeyUpLimit;
    private readonly Action<string> _stalled;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private ITimer? _limit;
    private readonly Action<string>? _releaseFailed;
    private long _keyups;
    private Task _loop = Task.CompletedTask;
    private volatile bool _keyFailed;
    private volatile bool _unkeyFailed;
    private volatile bool _releaseConfirmed;
    private volatile Exception? _audioFailure;

    /// <param name="ptt">The device's PTT.</param>
    /// <param name="time">The clock the key-up limit and the stop wait are measured on.</param>
    /// <param name="stalled">Called once, with a line to print, when a key-up ran past its limit and the PTT was released.</param>
    /// <param name="releaseFailed">Called once, with a line to print, the first time the PTT would not unkey.</param>
    public Transmitter(IPttControl ptt, TimeProvider time, Action<string> stalled, Action<string>? releaseFailed = null)
    {
        _releasable = new ReleasablePtt(new CheckedPtt(this, ptt));
        _time = time;
        _stalled = stalled;
        _releaseFailed = releaseFailed;
    }

    /// <summary>Told when the PTT is keyed (true) or released (false), after it has been. It must return promptly.</summary>
    public Action<bool>? KeyedChanged { get; init; }

    /// <summary>What is printed when the PTT would not unkey.</summary>
    internal const string ReleaseFailedLine = "PTT release failed: check the radio";

    /// <summary>Whether the PTT has thrown on a keyup or an unkey.</summary>
    public bool PttFailed => _keyFailed || _unkeyFailed;

    /// <summary>Whether the PTT or the audio output has thrown.</summary>
    public bool Failed => PttFailed || _audioFailure is not null;

    /// <summary>Whether the PTT has thrown on an unkey.</summary>
    public bool UnkeyFailed => _unkeyFailed;

    /// <summary>Whether a <see cref="Release"/> has unkeyed without error.</summary>
    public bool ReleaseConfirmed => _releaseConfirmed;

    /// <summary>What the audio output threw, or null.</summary>
    public Exception? AudioFailure => _audioFailure;

    /// <summary>The transmit loop; complete until <see cref="Start"/>.</summary>
    public Task Loop => _loop;

    /// <summary>Whether the PTT has been released for good.</summary>
    public bool Released => _releasable.Released;

    /// <summary>Starts the channel's transmit loop on <paramref name="output"/>, on a thread of its own (a keyup writes synchronously, and a write may block), keying through this transmitter's PTT.</summary>
    public void Start(SoundModemChannel channel, IAudioOutput output) =>
        _loop = Task.Run(() => channel.RunTransmitterAsync(new CheckedOutput(this, output), new WatchedPtt(this), _stop.Token));

    /// <summary>The limit for the key-ups from now on: <c>tone</c> raises it for its tone alone, after the identification.</summary>
    public void AllowKeyUp(TimeSpan limit)
    {
        lock (_gate)
        {
            _keyUpLimit = limit;
        }
    }

    /// <summary>Releases the PTT: unkeys it once any keyup in progress has finished, and refuses every keyup after. Safe from any thread, any number of times. Never throws.</summary>
    /// <returns>False when the PTT would not unkey.</returns>
    public bool Release()
    {
        try
        {
            _releasable.Release();
        }
        catch (Exception)
        {
            // CheckedPtt has noted it and said so.
            _releaseConfirmed = false;
            return false;
        }

        _releaseConfirmed = true;
        KeyedChanged?.Invoke(false);
        return true;
    }

    /// <summary>Releases the PTT, then stops the loop and waits for it for at most <see cref="StopWait"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        Release();
        lock (_gate)
        {
            _keyups++;
            _limit?.Dispose();
            _limit = null;
        }

        // Cancelled inline, so the wait below is on the clock before this method first yields.
        _stop.Cancel();
        try
        {
            await _loop.WaitAsync(StopWait, _time).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ended by the cancellation, already said, or still stuck in the device: the PTT is released either way.
        }
    }

    private void Keyed()
    {
        _releasable.Key();
        lock (_gate)
        {
            long keyup = ++_keyups;
            _limit?.Dispose();
            TimeSpan allowed = _keyUpLimit;
            _limit = _time.CreateTimer(_ => Expire(keyup, allowed), null, allowed, Timeout.InfiniteTimeSpan);
        }

        KeyedChanged?.Invoke(true);
    }

    private void Unkeyed()
    {
        lock (_gate)
        {
            _keyups++;
            _limit?.Dispose();
            _limit = null;
        }

        _releasable.Unkey();
        KeyedChanged?.Invoke(false);
    }

    private void Expire(long keyup, TimeSpan allowed)
    {
        lock (_gate)
        {
            if (keyup != _keyups)
            {
                return;
            }

            _limit = null;
        }

        string outcome = Release() ? "; PTT released" : "";
        _stalled($"transmit: keyed for {allowed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s and the audio output is not taking samples{outcome}");
    }

    /// <summary>The device's PTT, noting what it throws.</summary>
    private sealed class CheckedPtt(Transmitter owner, IPttControl inner) : IPttControl
    {
        public void Key()
        {
            try
            {
                inner.Key();
            }
            catch (Exception)
            {
                owner._keyFailed = true;
                throw;
            }
        }

        public void Unkey()
        {
            try
            {
                inner.Unkey();
            }
            catch (Exception)
            {
                bool first = !owner._unkeyFailed;
                owner._unkeyFailed = true;
                if (first)
                {
                    owner._releaseFailed?.Invoke(ReleaseFailedLine);
                }

                throw;
            }
        }
    }

    /// <summary>The device's audio output, noting what it throws.</summary>
    private sealed class CheckedOutput(Transmitter owner, IAudioOutput inner) : IAudioOutput
    {
        public int SampleRate => inner.SampleRate;

        public void Write(ReadOnlySpan<float> samples)
        {
            try
            {
                inner.Write(samples);
            }
            catch (Exception e)
            {
                owner._audioFailure = e;
                throw;
            }
        }

        public void Drain()
        {
            try
            {
                inner.Drain();
            }
            catch (Exception e)
            {
                owner._audioFailure = e;
                throw;
            }
        }
    }

    private sealed class WatchedPtt(Transmitter owner) : IPttControl
    {
        public void Key() => owner.Keyed();

        public void Unkey() => owner.Unkeyed();
    }
}
