using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems;

namespace Packet.SoundModem.Kiss;

/// <summary>
/// Multi-client KISS-over-TCP server bound to one <see cref="SoundModemChannel"/>: the
/// KISS port nibble addresses the channel's logical modems. Received frames broadcast to
/// every client; data frames from any client queue for transmission; ACKMODE frames get
/// their two-byte id echoed back to the originating client once the frame's audio has been
/// handed to the device, at most one card buffer ahead of the air (true TX-complete, not a
/// timer guess; see <see cref="SoundModemChannel.RunTransmitterAsync"/>). KISS parameter commands
/// (TXDELAY, P, SLOTTIME, TXTAIL) update the channel's CSMA settings - unlike
/// QtSoundModem, which silently ignores them.
/// </summary>
/// <remarks>
/// Constructed with a <c>subChannel</c> the server is instead <b>dedicated</b> to one modem:
/// it surfaces only that modem's frames, rewritten to nibble 0, and transmits everything it is
/// given on that modem whatever nibble the client used. That exists for the large amount of
/// host software which hardcodes KISS channel 0 and offers no way to set the nibble - on the
/// multiplexed port such a host can only ever reach sub-channel 0, however many modems are
/// configured. Several servers can share one channel, so a daemon can offer the multiplexed
/// port and per-modem ports at the same time.
/// <para>Constructed with a <see cref="PolyglotRouter"/> the server is <b>polyglot</b>: several
/// modems overlaid on one channel behind one nibble-0 port. It surfaces every member modem's
/// frames and transmits each frame on the member its next hop was last heard on, so the host
/// reaches every peer in that peer's own mode without choosing one (#450).</para>
/// </remarks>
public sealed class KissTcpServer : IAsyncDisposable
{
    /// <summary>
    /// Bytes a client may have queued and unread before its session is dropped. Bytes, not a
    /// frame count: a burst of tiny acks answered faster than one socket write is normal, a
    /// megabyte of frames nobody is reading is not - the queue only holds bytes once the
    /// socket's kernel buffers are full, which means the host has stopped reading.
    /// </summary>
    private const int MaxQueuedBytes = 1 << 20;

    /// <summary>Pause after a failed accept, so a persistent fault (fd exhaustion) does not
    /// turn the accept loop into a busy spin.</summary>
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromSeconds(1);

    private readonly TcpListener _listener;
    private readonly SoundModemChannel _channel;
    private readonly int? _dedicatedSubChannel;
    private readonly PolyglotRouter? _polyglot;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, ClientSession> _clients = [];
    private readonly CancellationTokenSource _stopping = new();
    private Task? _acceptLoop;

    // Why this server takes no more work, once StopTakingWork has said so; null until then.
    private volatile string? _refusing;

    /// <summary>Creates a server for <paramref name="channel"/> on
    /// <paramref name="port"/> (0 = ephemeral, see <see cref="LocalPort"/>).</summary>
    /// <param name="channel">The modem channel to serve.</param>
    /// <param name="port">TCP port to listen on; 0 binds an ephemeral one.</param>
    /// <param name="bind">Address to bind; loopback when null.</param>
    /// <param name="subChannel">
    /// When set, the server is dedicated to that one modem: only its frames are surfaced (as
    /// nibble 0) and all transmits go to it regardless of the nibble received. When null the
    /// server is multiplexed and the nibble selects the modem, as QtSoundModem does.
    /// </param>
    /// <param name="time">Wall clock; the system's when null.</param>
    /// <param name="maxFrameBytes">The most bytes one KISS frame from a host may carry; see
    /// <see cref="KissDecoder.DefaultMaxFrame"/> for why the default is what it is. A frame
    /// that reaches it is dropped and <see cref="FrameOversize"/> is raised.</param>
    public KissTcpServer(
        SoundModemChannel channel, int port = 8105, IPAddress? bind = null, int? subChannel = null,
        TimeProvider? time = null, int maxFrameBytes = KissDecoder.DefaultMaxFrame)
        : this(channel, port, bind, subChannel, polyglot: null, time, maxFrameBytes)
    {
    }

    /// <summary>Creates a polyglot server: <paramref name="polyglot"/>'s modems behind one
    /// nibble-0 port, each frame sent in the mode its next hop was last heard in.</summary>
    /// <param name="channel">The modem channel to serve.</param>
    /// <param name="polyglot">Which modems, the default, and what has been heard on each.</param>
    /// <param name="port">TCP port to listen on; 0 binds an ephemeral one.</param>
    /// <param name="bind">Address to bind; loopback when null.</param>
    /// <param name="time">Wall clock; the system's when null.</param>
    /// <param name="maxFrameBytes">As on the other constructor.</param>
    public KissTcpServer(
        SoundModemChannel channel, PolyglotRouter polyglot, int port, IPAddress? bind = null,
        TimeProvider? time = null, int maxFrameBytes = KissDecoder.DefaultMaxFrame)
        : this(channel, port, bind, subChannel: null, polyglot ?? throw new ArgumentNullException(nameof(polyglot)),
            time, maxFrameBytes)
    {
    }

    private KissTcpServer(
        SoundModemChannel channel, int port, IPAddress? bind, int? subChannel, PolyglotRouter? polyglot,
        TimeProvider? time, int maxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFrameBytes, 1);
        _channel = channel;
        _dedicatedSubChannel = subChannel;
        _polyglot = polyglot;
        MaxFrameBytes = maxFrameBytes;
        _time = time ?? TimeProvider.System;
        _listener = new TcpListener(bind ?? IPAddress.Loopback, port);
        _channel.FrameReceived += OnFrameReceived;
        _channel.FrameReceivedWithQuality += OnFrameQuality;
    }

    /// <summary>The modem this server is dedicated to, or null when it is multiplexed or polyglot.</summary>
    public int? DedicatedSubChannel => _dedicatedSubChannel;

    /// <summary>The routing of a polyglot server, or null when it is not one.</summary>
    public PolyglotRouter? Polyglot => _polyglot;

    /// <summary>Whether this server speaks only nibble 0 to its hosts: dedicated and polyglot
    /// ports do, the multiplexed port speaks each modem's own.</summary>
    private bool SpeaksNibbleZero => _dedicatedSubChannel is not null || _polyglot is not null;

    /// <summary>How many hosts hold a session on this port right now.</summary>
    /// <remarks>
    /// The same number <see cref="KissClientEvent.Clients"/> carries, askable without waiting for
    /// an event: a display coming up after the sessions did needs the current state, not the next
    /// change to it.
    /// </remarks>
    public int ClientCount => _clients.Count;

    /// <summary>A host opened a KISS session on this port.</summary>
    /// <remarks>
    /// Who is attached is operational information a station keeps no other record of: a node that
    /// stops passing traffic because its host quietly dropped the TCP session looks identical, from
    /// the modem's side, to a band that went quiet. Raised on the accept, before the client has
    /// sent anything.
    /// </remarks>
    public event Action<KissClientEvent>? ClientConnected;

    /// <summary>A host's KISS session ended, cleanly or otherwise.</summary>
    public event Action<KissClientEvent>? ClientDisconnected;

    /// <summary>The most bytes one KISS frame from a host may carry on this port.</summary>
    public int MaxFrameBytes { get; }

    /// <summary>
    /// A host sent a frame longer than <see cref="MaxFrameBytes"/>; it was dropped. Raised so
    /// the operator's journal can say so, because to the host the frame simply never went out,
    /// which is indistinguishable from a bad link.
    /// </summary>
    public event Action<KissOversizeEvent>? FrameOversize;

    /// <summary>An accept failed and the listener is carrying on (with the failure's
    /// message). Raised so the journal can say why a host's connect attempt went nowhere;
    /// existing sessions are unaffected.</summary>
    public event Action<string>? AcceptFailed;

    /// <summary>A SETHW frame was applied to a modem, or refused - either way with a
    /// printable description, so the operator's journal records what a host changed (there
    /// is no other record: SETHW state is RAM-only and gone at restart).</summary>
    public event Action<KissHardwareEvent>? HardwareCommand;

    /// <summary>
    /// When true, each received data frame is followed by a <see cref="KissCommand.RxQuality"/>
    /// frame on the same port nibble carrying its decode diagnostics as UTF-8 JSON, e.g.
    /// <c>{"mode":"qpsk2400-il2pc","len":56,"corrected":2,"crc":true}</c>. OFF by default:
    /// only hosts that know the extension should ever see it.
    /// </summary>
    public bool EmitQualityFrames { get; set; }

    /// <summary>The bound port (useful when constructed with port 0).</summary>
    public int LocalPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Starts accepting clients.</summary>
    public void Start()
    {
        _listener.Start();
        _acceptLoop = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return; // the listener was stopped under us: shutdown, not a fault
            }
            catch (SocketException) when (_refusing is not null)
            {
                return; // StopTakingWork closed the listener: on purpose, not a fault
            }
            catch (SocketException e)
            {
                // One failed accept (a client that reset mid-handshake, the process briefly out
                // of fds) must not kill the listener for the rest of the process's life - which
                // is what a fault escaping this loop used to do, silently: existing sessions
                // kept working and no new host could ever connect again.
                AcceptFailed?.Invoke(e.Message);
                try
                {
                    await Task.Delay(AcceptRetryDelay, _time, _stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            if (_refusing is not null)
            {
                // Accepted in the instant before the listener closed: no session for it either.
                client.Dispose();
                return;
            }

            client.NoDelay = true;
            var id = Guid.NewGuid();
            var session = new ClientSession(client);
            _clients[id] = session;
            // Read the endpoint now: after the socket is disposed there is nothing to ask, and
            // the disconnect line is the half an operator most wants to attribute.
            EndPoint? remote = client.Client.RemoteEndPoint;
            ClientConnected?.Invoke(new KissClientEvent(remote, _clients.Count));
            _ = WriteLoopAsync(session);
            _ = ServeClientAsync(id, session, remote);
        }
    }

    private async Task ServeClientAsync(Guid id, ClientSession session, EndPoint? remote)
    {
        string? reason = null;
        TcpClient client = session.Client;
        var decoder = new KissDecoder(
            frame => OnClientFrame(session, frame),
            MaxFrameBytes,
            cap => FrameOversize?.Invoke(new KissOversizeEvent(remote, cap)));
        var buffer = new byte[4096];
        try
        {
            NetworkStream stream = client.GetStream();
            while (!_stopping.IsCancellationRequested)
            {
                int got = await stream.ReadAsync(buffer, _stopping.Token).ConfigureAwait(false);
                if (got == 0)
                {
                    break;
                }

                decoder.Push(buffer.AsSpan(0, got));
            }
        }
        catch (Exception e)
        {
            // Client errors only ever cost that client its connection - but say which and why,
            // because "the host vanished" and "the host closed" are different problems. A
            // session dropped for not reading records that, not the socket teardown it causes.
            //
            // Unless the server is stopping: then whatever surfaced is the teardown, not the
            // host. Decided by the server's state, never by the exception's type, because which
            // one surfaces depends on where this loop was when DisposeAsync disposed the socket:
            // a cancelled read, or, for a session accepted just before, the ObjectDisposedException
            // from GetStream on a client already disposed. A reason StopTakingWork gave stands.
            reason = _stopping.IsCancellationRequested ? null : session.Fault ?? e.Message;
        }
        finally
        {
            _clients.TryRemove(id, out _);
            session.SendQueue.Writer.TryComplete();
            client.Dispose();
            ClientDisconnected?.Invoke(new KissClientEvent(remote, _clients.Count, reason ?? session.Fault));
        }
    }

    /// <summary>Drains one client's send queue onto its socket - the only writer, so frames
    /// cannot interleave mid-frame however many threads queued them.</summary>
    private async Task WriteLoopAsync(ClientSession session)
    {
        try
        {
            NetworkStream stream = session.Client.GetStream();
            await foreach (byte[] data in session.SendQueue.Reader.ReadAllAsync(_stopping.Token)
                               .ConfigureAwait(false))
            {
                await stream.WriteAsync(data, _stopping.Token).ConfigureAwait(false);
                Interlocked.Add(ref session.QueuedBytes, -data.Length);
            }
        }
        catch (Exception)
        {
            // Broken pipe or shutdown: the client's read loop cleans the session up.
        }
    }

    private void OnClientFrame(ClientSession origin, KissFrame frame)
    {
        switch (frame.Command)
        {
            case KissCommand.Data:
                // Fire-and-forget by KISS's nature, but the task's fault still has to be read:
                // the channel announces every rejection on TransmitRejected (including a frame
                // for a sub-channel with no modem), and this keeps the same fault from
                // resurfacing later as an UnobservedTaskException.
                {
                    int port = TransmitSubChannel(frame.Port, frame.Payload);
                    Observe(origin, port, frame.Payload, _channel.EnqueueTransmit(port, frame.Payload));
                }

                break;

            case KissCommand.AckModeData when frame.Payload.Length >= 2:
            {
                byte[] ackId = frame.Payload[..2];
                int port = TransmitSubChannel(frame.Port, frame.Payload.AsSpan(2));

                // The ack goes back under the nibble this server SPEAKS, which on a dedicated
                // or polyglot port is 0 - the same relabelling every received frame gets.
                // Encoding the real sub-channel here made a dedicated port answer with a nibble
                // its host never uses (and, per BPQ's convention, would mis-file).
                int ackNibble = SpeaksNibbleZero ? 0 : port;
                byte[] ack = KissCodec.Encode(new KissFrame(ackNibble, KissCommand.AckModeData, ackId));

                if (frame.Payload.Length == 2)
                {
                    // An id with no data: nothing to transmit, so transmission is trivially
                    // complete. Acking now beats dropping it - the host is owed its id back.
                    Send(origin, ack);
                    break;
                }

                Task sent = _channel.EnqueueTransmit(port, frame.Payload[2..]);
                _ = sent.ContinueWith(
                    t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            Send(origin, ack);
                        }
                        else
                        {
                            // No ack for a frame that never went out; the DROPPED line came
                            // from TransmitRejected. Reading the fault here keeps it from
                            // surfacing as an UnobservedTaskException. A frame refused for a
                            // missing callsign also gets the advisory frame.
                            _ = t.Exception;
                            Advisory(origin, port, frame.Payload[2..], t);
                        }
                    },
                    TaskScheduler.Default);
                break;
            }

            // A modem-driven port owns the channel access itself, so the KISS parameters that
            // describe it are ignored there rather than changing a value the port never reads.
            case KissCommand.TxDelay when frame.Payload.Length >= 1:
                if (ModemDrivenPort(TransmitSubChannel(frame.Port, [])) is { } txDelayPort)
                {
                    txDelayPort.NoteIgnoredKissSetting("txdelay");
                }
                else
                {
                    _channel.Csma.TxDelayMilliseconds = frame.Payload[0] * 10;
                }

                break;
            case KissCommand.Persistence when frame.Payload.Length >= 1:
                if (ModemDrivenPort(TransmitSubChannel(frame.Port, [])) is { } persistencePort)
                {
                    persistencePort.NoteIgnoredKissSetting("persistence");
                }
                else
                {
                    _channel.Csma.Persistence = frame.Payload[0];
                }

                break;
            case KissCommand.SlotTime when frame.Payload.Length >= 1:
                if (ModemDrivenPort(TransmitSubChannel(frame.Port, [])) is { } slotPort)
                {
                    slotPort.NoteIgnoredKissSetting("slottime");
                }
                else
                {
                    _channel.Csma.SlotTimeMilliseconds = frame.Payload[0] * 10;
                }

                break;
            case KissCommand.TxTail when frame.Payload.Length >= 1:
                if (ModemDrivenPort(TransmitSubChannel(frame.Port, [])) is { } tailPort)
                {
                    tailPort.NoteIgnoredKissSetting("txtail");
                }
                else
                {
                    _channel.Csma.TxTailMilliseconds = frame.Payload[0] * 10;
                }

                break;

            case KissCommand.SetHardware when frame.Payload.Length >= 1 && _refusing is string refusing:
                // Settled already: a modem changed now would never send anything in its new mode.
                HardwareCommand?.Invoke(new KissHardwareEvent(
                    _polyglot?.DefaultSubChannel ?? TransmitSubChannel(frame.Port, []), refusing, false));
                break;

            case KissCommand.SetHardware when frame.Payload.Length >= 1:
            {
                // Hardware-specific by definition: the payload's meaning belongs to the modem
                // on this port (Ms110dModem: waveform number + optional interleaver). Applied
                // frames are echoed back to the sender as the confirmation KISS itself never
                // defined; refused ones are journalled and NOT echoed - KISS has no error
                // channel, and a NinoTNC-style host expects fire-and-forget to stay silent.
                // A polyglot port has no frame to route by, so SETHW goes to its default modem.
                int port = _polyglot?.DefaultSubChannel ?? TransmitSubChannel(frame.Port, []);
                if ((_channel.Modems.TryGetValue(port, out IModem? modem)
                        ? modem as IHardwareControllable
                        : _channel.Ports.GetValueOrDefault(port) as IHardwareControllable) is { } hw)
                {
                    bool applied = hw.TrySetHardware(frame.Payload, out string outcome);
                    if (applied)
                    {
                        int nibble = SpeaksNibbleZero ? 0 : port;
                        Send(origin, KissCodec.Encode(
                            new KissFrame(nibble, KissCommand.SetHardware, frame.Payload)));
                    }

                    HardwareCommand?.Invoke(new KissHardwareEvent(port, outcome, applied));
                }
                else
                {
                    HardwareCommand?.Invoke(new KissHardwareEvent(
                        port, $"the modem on port {port} has no hardware settings", false));
                }

                break;
            }

            case KissCommand.FullDuplex:
            case KissCommand.SetHardware:
                break; // accepted no-ops (half duplex only; an empty SETHW says nothing)

            default:
                break;
        }
    }

    /// <summary>The port on the sub-channel when it decides its own channel access; null otherwise.</summary>
    private ISubChannelPort? ModemDrivenPort(int subChannel) =>
        _channel.Ports.TryGetValue(subChannel, out ISubChannelPort? port) && port.ModemDriven ? port : null;

    /// <summary>
    /// Where a client's frame is transmitted. A dedicated server ignores the client's nibble
    /// entirely - the whole point is to serve a host that can only ever send 0 - and a polyglot
    /// one ignores it too, choosing by the frame's next hop instead.
    /// </summary>
    private int TransmitSubChannel(int requested, ReadOnlySpan<byte> frame) =>
        _polyglot?.Route(frame) ?? _dedicatedSubChannel ?? requested;

    /// <summary>Reads a fire-and-forget transmission's fault so it cannot surface as an
    /// UnobservedTaskException. The rejection itself is the channel's to announce.</summary>
    private void Observe(ClientSession origin, int port, byte[] frame, Task task) =>
        _ = task.ContinueWith(
            t =>
            {
                _ = t.Exception;
                Advisory(origin, port, frame, t);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>
    /// A frame a host sent could not go out because the modem has no callsign: say so in the
    /// frame the port makes up, at most once a minute per client, in place of an ACKMODE answer.
    /// </summary>
    private void Advisory(ClientSession origin, int port, byte[] frame, Task task)
    {
        if (task.Exception?.GetBaseException() is not NoIdentityException
            || _channel.Ports.GetValueOrDefault(port) is not { } modemPort
            || modemPort.UnidentifiedAdvisory(frame) is not { } reply)
        {
            return;
        }

        long now = _time.GetTimestamp();
        long last = Volatile.Read(ref origin.LastAdvisoryAt);
        if (last != 0 && _time.GetElapsedTime(last, now) < TimeSpan.FromMinutes(1))
        {
            return;
        }

        Interlocked.Exchange(ref origin.LastAdvisoryAt, now);

        int nibble = SpeaksNibbleZero ? 0 : port;
        Send(origin, KissCodec.Encode(new KissFrame(nibble, KissCommand.Data, reply)));
    }

    /// <summary>
    /// The nibble a frame is published under, or null to withhold it from this server's
    /// clients. A dedicated server publishes only its own modem, relabelled 0; a polyglot one
    /// publishes its members' frames, relabelled 0, and withholds a second copy of one burst.
    /// </summary>
    /// <param name="subChannel">The modem that decoded it.</param>
    /// <param name="frame">The frame.</param>
    /// <param name="arriving">True for the data frame itself, which a polyglot server learns
    /// from; false for the extras that follow it, which go wherever the data frame went.</param>
    private int? PublishNibble(int subChannel, byte[] frame, bool arriving)
    {
        if (_polyglot is { } polyglot)
        {
            bool deliver = arriving
                ? polyglot.Heard(subChannel, frame)
                : polyglot.WasDelivered(subChannel, frame);
            return deliver ? 0 : null;
        }

        return _dedicatedSubChannel switch
        {
            null => subChannel,
            int dedicated when dedicated == subChannel => 0,
            _ => null,
        };
    }

    private void OnFrameReceived(int subChannel, byte[] frame)
    {
        if (PublishNibble(subChannel, frame, arriving: true) is not int nibble)
        {
            return;
        }

        byte[] encoded = KissCodec.Encode(new KissFrame(nibble, KissCommand.Data, frame));
        foreach (ClientSession session in _clients.Values)
        {
            Send(session, encoded);
        }
    }

    private void OnFrameQuality(int subChannel, byte[] frame, Modems.FrameQuality quality)
    {
        // A frame the station read and did not pass on has no data frame here for this to
        // describe, so describing it would be a report of something the client never received.
        // Asked of the quality itself rather than inferred from whether OnFrameReceived fired:
        // the two events arrive from the same synchronous decode, so ordering looks like a usable
        // signal right up to the frame where one of them simply does not come.
        if (!EmitQualityFrames || quality.MonitorOnly
            || PublishNibble(subChannel, frame, arriving: false) is not int nibble)
        {
            return;
        }

        // Compact JSON, absent-means-null. Sent after the data frame it describes (the
        // channel raises quality from the same synchronous decode, so ordering holds).
        var json = new System.Text.StringBuilder(96);
        json.Append("{\"mode\":\"").Append(quality.Mode).Append("\",\"len\":").Append(quality.FrameBytes);
        if (quality.CorrectedBytes is { } corrected)
        {
            json.Append(",\"corrected\":").Append(corrected);
        }

        if (quality.CrcValid is { } crc)
        {
            json.Append(",\"crc\":").Append(crc ? "true" : "false");
        }

        if (quality.FrequencyOffsetHz is { } off)
        {
            json.Append(",\"offsetHz\":").Append(off.ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
        }

        // Band-tracker convention, the same figure the frame log and journal carry - see
        // FrameQuality.SnrDb for what it is measured against (not the sim ladder's 3 kHz).
        if (quality.SnrDb is { } snr)
        {
            json.Append(",\"snrDb\":").Append(snr.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (quality.EmphasisDb is { } emph)
        {
            json.Append(",\"emphasisDb\":").Append(emph);
        }

        json.Append('}');
        byte[] encoded = KissCodec.Encode(new KissFrame(
            nibble, KissCommand.RxQuality, System.Text.Encoding.UTF8.GetBytes(json.ToString())));
        foreach (ClientSession session in _clients.Values)
        {
            Send(session, encoded);
        }
    }

    private static void Send(ClientSession session, byte[] data)
    {
        // Queued, never written here: this runs on the audio receive thread (broadcasts) and
        // on ACKMODE continuations, and a synchronous socket write from either can block for
        // as long as the host cares to stop reading - which for the receive path means every
        // modem, tap and other client on the channel goes deaf with it. The per-client write
        // loop serialises frames, so they cannot interleave mid-frame either.
        if (Interlocked.Add(ref session.QueuedBytes, data.Length) <= MaxQueuedBytes)
        {
            // A queue that will not take it has been completed: the session is closing, for
            // whatever reason it is closing, and that is not this host failing to read.
            session.SendQueue.Writer.TryWrite(data);
            return;
        }

        // The budget only fills once the socket's kernel buffers are full: the host has
        // stopped reading. Dropping the session - with the reason on the disconnect line -
        // beats silently discarding frames for a host that believes it is still attached.
        session.Fault ??= "the host stopped reading (over 1 MiB of frames queued unread)";
        session.SendQueue.Writer.TryComplete();
        session.Client.Dispose();
    }

    /// <summary>One connected host: its socket and the queue its frames (broadcasts, acks,
    /// echoes) leave through, in order, without ever blocking the sender.</summary>
    private sealed class ClientSession(TcpClient client)
    {
        public TcpClient Client { get; } = client;

        public System.Threading.Channels.Channel<byte[]> SendQueue { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<byte[]>(
                new System.Threading.Channels.UnboundedChannelOptions
                {
                    SingleReader = true,
                });

        /// <summary>Bytes queued and not yet written - the budget
        /// <see cref="MaxQueuedBytes"/> bounds. Interlocked: writers race the write loop.</summary>
        public int QueuedBytes;

        /// <summary>Why the server dropped this session, when it did (the read loop's
        /// teardown exception would otherwise bury it).</summary>
        public string? Fault { get; set; }

        /// <summary>When the "no callsign" advisory last went to this client, on the server's clock; 0 for never.</summary>
        public long LastAdvisoryAt;
    }

    /// <summary>
    /// The station is stopping: take no more work. New connections are refused at the socket (the
    /// listener closes), and every attached host is let go with <paramref name="reason"/> as its
    /// disconnect reason, so frames and SETHW that could never reach the air are not accepted.
    /// Idempotent, cheap and safe from any thread; <see cref="DisposeAsync"/> still does the rest.
    /// </summary>
    /// <param name="reason">Why, for the journal's disconnect line and any SETHW refused.</param>
    public void StopTakingWork(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (Interlocked.CompareExchange(ref _refusing, reason, null) is not null)
        {
            return;
        }

        _listener.Stop();
        foreach (ClientSession session in _clients.Values)
        {
            session.Fault ??= reason;
            session.SendQueue.Writer.TryComplete();
            session.Client.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _channel.FrameReceived -= OnFrameReceived;
        // Was never unsubscribed: harmless with one server for the process lifetime, a leak
        // once a channel carries several (the per-modem listeners) or any are disposed early.
        _channel.FrameReceivedWithQuality -= OnFrameQuality;
        await _stopping.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        foreach (ClientSession session in _clients.Values)
        {
            session.SendQueue.Writer.TryComplete();
            session.Client.Dispose();
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _stopping.Dispose();
    }
}

/// <summary>A SETHW frame's outcome: what a host changed on a modem, or why it was refused.</summary>
/// <param name="SubChannel">The modem the frame addressed (after dedicated-port routing).</param>
/// <param name="Description">Printable one-liner: what was applied, or the refusal reason.</param>
/// <param name="Applied">Whether anything changed.</param>
public readonly record struct KissHardwareEvent(int SubChannel, string Description, bool Applied);

/// <summary>A host attaching to, or leaving, a KISS-over-TCP port.</summary>
/// <param name="Remote">The host's address, or null if the socket was already gone.</param>
/// <param name="Clients">How many clients hold a session on that port afterwards.</param>
/// <param name="Reason">
/// Why the session ended, when it did not end cleanly; null for a clean close and on connect.
/// </param>
public readonly record struct KissClientEvent(
    System.Net.EndPoint? Remote, int Clients, string? Reason = null);

/// <summary>A host sent a KISS frame longer than the port allows, and it was dropped.</summary>
/// <param name="Remote">The host's address, or null if the socket was already gone.</param>
/// <param name="MaxFrameBytes">The cap the frame hit; how long it really was is unknown,
/// because nothing past the cap is kept.</param>
public readonly record struct KissOversizeEvent(System.Net.EndPoint? Remote, int MaxFrameBytes);
