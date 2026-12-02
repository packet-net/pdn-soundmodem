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
/// <para><b>Key-up limit.</b> No transmission the tool makes is keyed for more than about 17.3 s (an identification with a 16-character callsign in Morse; see <see cref="Runner"/>). A key-up still running after
/// <see cref="KeyUpLimit"/> is a device that has stopped taking audio, so the PTT is released for good, whatever the loop is doing, and the owner is told.</para>
/// <para><b>Its own cancellation.</b> The loop is not stopped by the command's stop: a call that is asked to stop still has a DISC to send, and an answer still has its reply to one.</para>
/// </remarks>
internal sealed class Transmitter : IAsyncDisposable
{
    /// <summary>The longest a key-up may run before the PTT is released regardless: well over the longest transmission the tool makes, and under a typical radio's own time-out timer.</summary>
    internal static readonly TimeSpan KeyUpLimit = TimeSpan.FromSeconds(30);

    /// <summary>How long stopping waits for the loop once the PTT is released. A loop stuck in a write is left behind.</summary>
    internal static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    private readonly ReleasablePtt _releasable;
    private readonly TimeProvider _time;
    private readonly Action<string> _stalled;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private ITimer? _limit;
    private long _keyups;
    private Task _loop = Task.CompletedTask;

    /// <param name="ptt">The device's PTT.</param>
    /// <param name="time">The clock the key-up limit and the stop wait are measured on.</param>
    /// <param name="stalled">Called once, with a line to print, when a key-up ran past <see cref="KeyUpLimit"/> and the PTT was released.</param>
    public Transmitter(IPttControl ptt, TimeProvider time, Action<string> stalled)
    {
        _releasable = new ReleasablePtt(ptt);
        _time = time;
        _stalled = stalled;
    }

    /// <summary>The transmit loop; complete until <see cref="Start"/>.</summary>
    public Task Loop => _loop;

    /// <summary>Whether the PTT has been released for good.</summary>
    public bool Released => _releasable.Released;

    /// <summary>Starts the channel's transmit loop on <paramref name="output"/>, on a thread of its own (a keyup writes synchronously, and a write may block), keying through this transmitter's PTT.</summary>
    public void Start(SoundModemChannel channel, IAudioOutput output) =>
        _loop = Task.Run(() => channel.RunTransmitterAsync(output, new WatchedPtt(this), _stop.Token));

    /// <summary>Releases the PTT: unkeys it once any keyup in progress has finished, and refuses every keyup after. Safe from any thread, any number of times.</summary>
    public void Release() => _releasable.Release();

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
            _limit = _time.CreateTimer(_ => Expire(keyup), null, KeyUpLimit, Timeout.InfiniteTimeSpan);
        }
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
    }

    private void Expire(long keyup)
    {
        lock (_gate)
        {
            if (keyup != _keyups)
            {
                return;
            }

            _limit = null;
        }

        Release();
        _stalled($"transmit: keyed for {KeyUpLimit.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s and the audio output is not taking samples; PTT released");
    }

    private sealed class WatchedPtt(Transmitter owner) : IPttControl
    {
        public void Key() => owner.Keyed();

        public void Unkey() => owner.Unkeyed();
    }
}
