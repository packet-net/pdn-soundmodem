using System.Threading.Channels;
using ThreadingChannel = System.Threading.Channels.Channel;
using M0LTE.OfdmFm;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Kiss;
using Packet.SoundModem.Waterfall;
using SharedFramePort = Packet.Ax25.OfdmFm.OfdmFmFramePort;
using SharedNoIdentityException = Packet.Ax25.OfdmFm.OfdmFmNoIdentityException;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>
/// The AX.25 frame port of the adaptive OFDM-FM station: a whole AX.25 frame in, sent as a datagram of protocol 0x00 through an <see cref="OfdmFmStationHost"/>, and every received datagram
/// of that protocol handed up to the channel as a received frame. A program makes one with <see cref="Attach"/>. The frame-to-datagram work is the shared <see cref="SharedFramePort"/> in
/// Packet.Ax25.OfdmFm; this class is the KISS side of it: the identity frame, SETHW, the ignored KISS settings and the delivery thread to the channel.
/// </summary>
/// <remarks>
/// <para><b>Sending.</b> The reserved identity frame (<see cref="Ax25Header.IdentityDestination"/>) is consumed here and never reaches the shared port. Every other frame is handed to the shared
/// port: the link addresses come from its header through <see cref="Packet.Ax25.OfdmFm.Ax25Hops"/> (the packet.net library reads the frame; nothing here looks inside it): the datagram goes to the next hop,
/// as the station the frame is being transmitted as; a UI frame with no digipeater still to repeat it goes to everyone. Spelled as ASCII <c>CALL-SSID</c>, upper case, SSID 0 bare. An acknowledgement
/// or response (RR, RNR, REJ, SREJ, UA, DM) is expedited, the rest ordinary, except that one is sent as ordinary while an ordinary frame to the same station is still waiting: the link needs its frames in order. No report is asked for: AX.25 acknowledges for itself. One tag per frame, from a counter; the task completes when the host raises
/// <see cref="OfdmFmStationHost.Transmitted"/> for it and faults when it raises <see cref="OfdmFmStationHost.Dropped"/>. A frame the station refuses, or whose header does not read, faults the task and sends nothing.</para>
/// <para><b>Threads.</b> The host raises its events on the receive thread inside its lock. The shared port hands a received frame to this class on that thread; this class only queues
/// the frame and never calls the host. Received frames are handed to <see cref="SoundModemChannel.DeliverReceived"/> from a thread of this port's own, one at a time in arrival order, because the channel's
/// listeners (the in-process transport, a KISS server) may answer at once by sending, which calls the host, and the host refuses calls from inside its own events.</para>
/// </remarks>
public sealed class OfdmFmFramePort : ISubChannelPort, IHardwareControllable, IDisposable
{
    /// <summary>The mode's name, as shown wherever a modem's would be.</summary>
    public const string ModeName = "ofdm-fm";

    /// <summary>How many received frames may wait for the channel's listeners before more are counted and dropped.</summary>
    private const int ReceiveQueueLimit = 1024;

    private readonly OfdmFmStationHost _host;
    private readonly SoundModemChannel _channel;
    private readonly int _subChannel;
    private readonly Lock _gate = new();
    private readonly Channel<(byte[] Frame, FrameQuality Quality)> _received =
        ThreadingChannel.CreateBounded<(byte[], FrameQuality)>(new BoundedChannelOptions(ReceiveQueueLimit) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Thread _delivery;
    private readonly Action<byte[]> _onFrameReceived;
    private readonly Dictionary<string, int> _ignoredKiss = new(StringComparer.Ordinal);
    private SharedFramePort _shared = null!;
    private long _lostOnReceive;
    private long _deliveryFaults;
    private bool _disposed;

    private OfdmFmFramePort(OfdmFmStationHost host, SoundModemChannel channel, int subChannel)
    {
        _host = host;
        _channel = channel;
        _subChannel = subChannel;
        _onFrameReceived = OnFrameReceived;
        _delivery = new Thread(DeliverLoop) { IsBackground = true, Name = "ofdm-fm frame port delivery" };
    }

    /// <summary>
    /// Makes a port over <paramref name="host"/> and puts it on <paramref name="subChannel"/> of <paramref name="channel"/>. The host and the port should belong to the same channel.
    /// The caller disposes the port before the host.
    /// </summary>
    /// <exception cref="InvalidOperationException">The sub-channel already has a modem or a port.</exception>
    public static OfdmFmFramePort Attach(SoundModemChannel channel, int subChannel, OfdmFmStationHost host)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(host);
        var port = new OfdmFmFramePort(host, channel, subChannel);

        // The shared port exists before the port is published on the channel, so a KISS client or the status page never finds it half made.
        port._shared = SharedFramePort.Attach(host);
        port._shared.FrameReceived += port._onFrameReceived;
        port._shared.NonAx25Counted += port.OnSharedNonAx25Counted;
        try
        {
            channel.AddPort(subChannel, port);
        }
        catch
        {
            port._shared.Dispose();
            throw;
        }

        port._delivery.Start();
        return port;
    }

    /// <inheritdoc />
    public string Mode => ModeName;

    /// <inheritdoc />
    public bool ModemDriven => true;

    /// <summary>Datagrams heard whose protocol byte is not 0x00 (a whole AX.25 frame). They are not delivered as frames.</summary>
    public long NonAx25Datagrams => _shared.NonAx25Datagrams;

    /// <summary>Raised after <see cref="NonAx25Datagrams"/> has moved, on the thread that heard it. For tests, which wait on it instead of looking again after a pause.</summary>
    internal event Action? NonAx25Counted;

    /// <summary>Received frames dropped because more than 1024 were waiting for the channel's listeners.</summary>
    public long ReceivedFramesLost => Interlocked.Read(ref _lostOnReceive);

    /// <summary>Received frames that a listener on the channel threw on.</summary>
    public long DeliveryFaults => Interlocked.Read(ref _deliveryFaults);

    /// <summary>
    /// KISS settings this port ignored, by KISS's own name, and how many times each was sent
    /// since the program started. The station decides all of them itself.
    /// </summary>
    public IReadOnlyDictionary<string, int> IgnoredKissSettings
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, int>(_ignoredKiss, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Raised every time a setting is ignored, on the thread that sent it, with the running count: the journal warns on the first and the page keeps the count current.</summary>
    public event Action<string, int>? IgnoredKissSettingNoted;

    /// <inheritdoc />
    public void NoteIgnoredKissSetting(string setting)
    {
        int now;
        lock (_gate)
        {
            _ignoredKiss.TryGetValue(setting, out int count);
            now = count + 1;
            _ignoredKiss[setting] = now;
        }

        IgnoredKissSettingNoted?.Invoke(setting, now);
    }

    /// <summary>
    /// A reserved identity frame (<see cref="Ax25Header.IdentityDestination"/>) was consumed and
    /// its callsign offered to the station; this says what the station made of it. Raised on the
    /// thread that handed the frame in. SETHW does not raise it: the KISS server reports SETHW
    /// through its own hardware-command event.
    /// </summary>
    public event Action<string, IdentityResult>? IdentityFrameRead;

    /// <summary>
    /// SETHW was taken as a callsign and offered to the station; this says what it made of it.
    /// Raised on the KISS server's thread. The server journals the outcome itself; this is for a
    /// host that keeps the callsign for its page.
    /// </summary>
    public event Action<string, IdentityResult>? HardwareIdentityRead;

    /// <summary>How many frames accepted as ordinary, an acknowledgement held to the order of its station's frames among them, have not yet been reported transmitted or dropped.</summary>
    internal int OrdinaryWaiting => _shared.OrdinaryWaiting;

    /// <summary>How many frames have been accepted by the host and not yet reported transmitted or dropped.</summary>
    public int Outstanding => _shared.Outstanding;

    /// <summary>The choice of link addresses and urgency for a frame, or null when its header does not read. The first element is where the datagram goes, the second who it is from.</summary>
    internal static (LinkAddress To, LinkAddress From, SendPriority Priority)? Plan(byte[] frame) => SharedFramePort.Plan(frame);

    /// <inheritdoc />
    public Task Transmit(byte[] frame) => TransmitReporting(frame);

    /// <summary>As <see cref="Transmit"/>, and the tasks result is the hosts report of the transmission (its upper reply wait among it), or null when the frame was consumed without going on air. Kept for the old transport until it is removed; forwards to the shared port.</summary>
    internal Task<TransmittedEvent?> TransmitReporting(byte[] frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        // The reserved identity frame is for this station only and never reaches the shared
        // port: it must not be announced as transmitted, written down or answered by ACKMODE, and
        // a refused callsign faults the frame.
        if (Ax25Header.TryReadIdentityFrame(frame, out string callsign))
        {
            IdentityResult verdict = _host.SetIdentity(callsign);
            IdentityFrameRead?.Invoke(callsign, verdict);
            return Task.FromException<TransmittedEvent?>(new FrameConsumedException(verdict == IdentityResult.Accepted
                ? "identity frame consumed, nothing transmitted"
                : "identity frame refused, nothing transmitted"));
        }

        Task<TransmittedEvent?> sent = _shared.TransmitReporting(frame);
        if (sent.IsFaulted && sent.Exception?.GetBaseException() is SharedNoIdentityException noIdentity)
        {
            return Task.FromException<TransmittedEvent?>(new NoIdentityException(noIdentity.Message));
        }

        return sent;
    }

    /// <summary>
    /// SETHW as the identity form: the payload is the callsign in ASCII. Applied (the KISS server
    /// echoes it) when the station accepts it; refused with the reason otherwise. The same
    /// callsign again is accepted, and a different one is refused.
    /// </summary>
    public bool TrySetHardware(ReadOnlySpan<byte> payload, out string outcome)
    {
        string callsign = System.Text.Encoding.ASCII.GetString(payload).Trim('\0', ' ', '\r', '\n', '\t');
        if (callsign.Length == 0)
        {
            outcome = "SETHW is empty: send the callsign as ASCII text";
            return false;
        }

        IdentityResult result = _host.SetIdentity(callsign);
        HardwareIdentityRead?.Invoke(callsign, result);
        outcome = result switch
        {
            IdentityResult.Accepted => $"transmitting as {callsign}",
            IdentityResult.Invalid => $"refused {callsign}: a callsign is 1 to 16 of A-Z, 0-9, / and -",
            _ => $"refused {callsign}: this station already transmits as {_host.StationForTests.Callsign}",
        };
        return result == IdentityResult.Accepted;
    }

    /// <summary>
    /// The UI frame to tell a host that its frame could not go out because no host has given the
    /// station a callsign: addressed back to the frame's own sender, from PDNID, with one line of
    /// instructions. Null when the sender cannot be read.
    /// </summary>
    public byte[]? UnidentifiedAdvisory(byte[] frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_host.StationForTests.Callsign is not null || Ax25Header.HeardStation(frame) is not { } sender)
        {
            return null;
        }

        byte[] text = System.Text.Encoding.ASCII.GetBytes(
            "no transmitter callsign: send SETHW or a UI frame to " + Ax25Header.IdentityDestination);
        return Ax25UiFrame.Build(Ax25Header.IdentityDestination, sender, text);
    }

    // Shared port's NonAx25Counted is raised on the thread that heard the datagram.
    private void OnSharedNonAx25Counted() => NonAx25Counted?.Invoke();

    // Runs on the receive thread inside the host's lock, from the shared port's FrameReceived:
    // no host calls, no caller's code, only a queue write.
    private void OnFrameReceived(byte[] frame)
    {
        // CrcValid: the station delivers a datagram only after the burst's payload checks. Nothing else the modem reports maps onto a field here:
        // its quality figure is not an SNR on the 3 kHz reference, and there is no correction count, frequency offset or level for the frame.
        var quality = new FrameQuality(ModeName, frame.Length, CorrectedBytes: null, CrcValid: true);
        if (!_received.Writer.TryWrite((frame, quality)))
        {
            Interlocked.Increment(ref _lostOnReceive);
        }
    }

    private void DeliverLoop()
    {
        ChannelReader<(byte[] Frame, FrameQuality Quality)> reader = _received.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out (byte[] Frame, FrameQuality Quality) item))
            {
                try
                {
                    _channel.DeliverReceived(_subChannel, item.Frame, item.Quality);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _deliveryFaults);
                }
            }
        }
    }

    /// <summary>Stops listening to the host, ends the delivery thread once the frames already queued are handed up, and faults every frame still waiting to go. Safe to call twice.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _shared.FrameReceived -= _onFrameReceived;
        _shared.NonAx25Counted -= OnSharedNonAx25Counted;
        _shared.Dispose();
        _received.Writer.TryComplete();
        if (_delivery.ManagedThreadId != Environment.CurrentManagedThreadId && _delivery.IsAlive)
        {
            _delivery.Join();
        }
    }
}
