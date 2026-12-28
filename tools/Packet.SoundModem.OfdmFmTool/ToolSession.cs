using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>What happened to a datagram handed to the modem.</summary>
/// <param name="Sent">True: its burst left. False: it was dropped.</param>
/// <param name="Reason">Why it was dropped, else null.</param>
/// <param name="Burst">The burst that carried it, when it left.</param>
internal sealed record Fate(bool Sent, string? Reason, TransmittedEvent? Burst);

/// <summary>What the tool does with a station host, apart from the device I/O around it: the identity, the commands and every line they print. Time comes from the injected clock.</summary>
/// <remarks>
/// The host's events run on the receive thread inside the host's lock and must not call the host. The handlers here only log (a queue write), complete tasks and queue an echo to answer;
/// a task of this class's own sends the echoes. The commands run on the caller's thread and may call the host.
/// </remarks>
internal sealed class ToolSession : IAsyncDisposable
{
    /// <summary>How long a ping waits for its echo.</summary>
    internal static readonly TimeSpan PingWait = TimeSpan.FromSeconds(60);

    private const long ReplyTagBase = 1L << 40;

    private readonly OfdmFmStationHost _host;
    private readonly StampedLog _log;
    private readonly TimeProvider _time;
    private readonly bool _canTransmit;
    private readonly bool _detail;
    private readonly string _call;
    private readonly LinkAddress _from;
    private readonly LinkAddress? _to;
    private readonly ConcurrentDictionary<uint, string> _names = [];
    private readonly ConcurrentDictionary<long, Action<Fate>> _fates = [];
    private readonly ConcurrentDictionary<ushort, Action<long>> _answers = [];
    private readonly OccupancyLines _occupancy = new();
    private readonly Lock _stateGate = new();
    private readonly Dictionary<uint, TrafficCounts> _trafficCounts = [];
    private readonly Dictionary<uint, (int Decoded, int Failed)> _windowBursts = [];
    private readonly Dictionary<uint, (int Decoded, int Failed)> _totalBursts = [];
    private readonly Dictionary<uint, double> _signals = [];
    private readonly Dictionary<string, int> _holds = [];
    private readonly HashSet<uint> _knownKeys = [];
    private readonly Lock _restGate = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _repliesOwed;
    private int _wakesOwed;
    private int _notesOwed;
    private int _statusOwed;
    private readonly Channel<(byte[] Reply, uint ToKey, ushort Sequence)> _replies = System.Threading.Channels.Channel.CreateUnbounded<(byte[], uint, ushort)>();
    private readonly System.Threading.Channels.Channel<(bool Morse, DateTimeOffset When)> _identifications = System.Threading.Channels.Channel.CreateUnbounded<(bool, DateTimeOffset)>();
    private readonly Channel<StatusTick> _statusTicks = System.Threading.Channels.Channel.CreateUnbounded<StatusTick>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IdentificationNote? _note;
    private Task _replier = Task.CompletedTask;
    private Task _noteWriter = Task.CompletedTask;
    private Task _statusRunner = Task.CompletedTask;
    private TrafficSentTracker? _trafficSent;
    private long _startedTimestamp;
    private long _trafficStart;
    private long? _trafficEnd;
    private long _replyTag;
    private bool _started;

    private sealed record StatusTick(
        double TimeSeconds,
        Dictionary<uint, (int Decoded, int Failed)> Window,
        HashSet<uint> KnownKeys,
        Dictionary<uint, double> Signals,
        Dictionary<string, int> Holds);

    /// <param name="host">The station host.</param>
    /// <param name="call">This station's callsign, and the link address it sends from and answers to.</param>
    /// <param name="to">The other station's link address, or null for none.</param>
    /// <param name="detail">True: trace at the Detail level.</param>
    /// <param name="canTransmit">False: the station only listens, and never sends an echo.</param>
    /// <param name="log">Where every line goes.</param>
    /// <param name="time">The clock the lines and the round trips are read from.</param>
    /// <param name="note">Where the time of each identification is written, or null for nowhere.</param>
    public ToolSession(OfdmFmStationHost host, string call, string? to, bool detail, bool canTransmit, StampedLog log, TimeProvider time, IdentificationNote? note = null)
    {
        _note = note;
        _host = host;
        _call = call;
        _detail = detail;
        _canTransmit = canTransmit;
        _log = log;
        _time = time;
        _from = LinkAddress.FromAscii(call);
        _names[_from.Key] = call;
        if (to is not null)
        {
            _to = LinkAddress.FromAscii(to);
            _names[_to.Value.Key] = to;
        }
    }

    /// <summary>A test's hook: called on whichever thread is about to act on something the host reported (send an echo, or carry on with a command that was waiting), before it does. A test holds it to make the session slow.</summary>
    internal Action? BeforeAct { get; init; }

    /// <summary>
    /// True when the session has nothing in hand: no echo is queued or being sent, no command has been woken and not yet carried on to its next wait or its end, and no identification time is waiting to be written.
    /// The session acts on the host's reports from tasks of its own, so a bench that moves a clock or feeds audio must wait for this, with <see cref="Changed"/> taken before the look.
    /// </summary>
    public bool AtRest
    {
        get
        {
            lock (_restGate)
            {
                return _repliesOwed == 0 && _wakesOwed == 0 && _notesOwed == 0 && _statusOwed == 0;
            }
        }
    }

    /// <summary>The signal for the next change of <see cref="AtRest"/>'s inputs. Take it before looking, never after.</summary>
    public Task Changed()
    {
        lock (_restGate)
        {
            return _changed.Task;
        }
    }

    private void Owe(ref int counter, int delta)
    {
        TaskCompletionSource old;
        lock (_restGate)
        {
            counter += delta;
            old = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        old.TrySetResult();
    }

    /// <summary>
    /// Completes what a command waits on and counts the command as woken until it has carried on. The count goes up before the task completes: the continuation runs on another thread, and a look
    /// between the completion and the count would find the session at rest with its next move still to make.
    /// </summary>
    private bool Wake<T>(TaskCompletionSource<T> source, T value)
    {
        Owe(ref _wakesOwed, 1);
        if (source.TrySetResult(value))
        {
            return true;
        }

        Owe(ref _wakesOwed, -1);
        return false;
    }

    private void Carried() => Owe(ref _wakesOwed, -1);

    /// <summary>True when the AX.25 stack uses the host: the datagram, echo and send handlers stay off, and only the trace, the identity and the identification note are kept.</summary>
    public bool Ax25Mode { get; init; }

    /// <summary>What the station goes by for carrier detect. The session feeds it the trace and logs what it says.</summary>
    public CarrierMethod Carrier { get; init; } = new(radioAsked: false);

    /// <summary>The status display to tell of what only the commands know, or null for none.</summary>
    public LiveView? Live { get; init; }

    /// <summary>True for a trace line that comes with every good burst, or is detail: a status display shows it in its own way.</summary>
    internal static bool IsRoutine(TraceEvent e) =>
        e.Level == TraceLevel.Detail
        || (!e.Text.Contains("not decode", StringComparison.Ordinal)
            && !e.Text.Contains("could not", StringComparison.Ordinal)
            && !e.Text.Contains("query", StringComparison.Ordinal)
            && (e.Text.StartsWith("Sent ", StringComparison.Ordinal)
                || e.Text.StartsWith("Told ", StringComparison.Ordinal)
                || e.Text.StartsWith("Heard ", StringComparison.Ordinal)
                || e.Text.StartsWith("Path from ", StringComparison.Ordinal)));

    /// <summary>
    /// Gives the station its callsign and starts listening to what it reports. Call it once, before the first command.
    /// </summary>
    /// <returns>Null when it is ready, else one line saying why not.</returns>
    public string? Start()
    {
        bool readDetail = !Ax25Mode && (_detail || _host.RunLogEnabled);
        _host.Trace += e =>
        {
            if (_detail || e.Level == TraceLevel.Flow)
            {
                if (IsRoutine(e))
                {
                    _log.WriteRoutine(e.Text);
                }
                else
                {
                    _log.Write(e.Text);
                }
            }

            if (e.Level == TraceLevel.Detail)
            {
                Carrier.Trace(e.Text);
                if (readDetail)
                {
                    ObserveDetailTrace(e.Text);
                }
            }
        };

        // Always at Detail: the hiss the station listens to is only said there. What is printed is chosen above.
        _host.TraceLevel = TraceLevel.Detail;
        Carrier.Follow(_log.Write);
        _host.Notice += _log.Write;

        // Raised inside the host's lock on the receive thread: the line is queued, never printed here. EndOfRun reads the figures after that thread has stopped.
        _host.ChannelOccupancyReported += e =>
        {
            Carrier.At(e.TimeSeconds);
            StatusTick? tick = Ax25Mode ? null : CaptureStatusTick(e.TimeSeconds);
            if (_occupancy.Add(e.TimeSeconds, e.LastMinute) is string line)
            {
                _log.WriteRoutine(line);
            }

            if (tick is not null)
            {
                Owe(ref _statusOwed, 1);
                if (!_statusTicks.Writer.TryWrite(tick))
                {
                    Owe(ref _statusOwed, -1);
                }
            }
        };
        if (!Ax25Mode)
        {
            _host.Received += OnReceived;
            _host.Receiving += OnReceiving;
            _host.BurstFinished += OnBurstFinished;
            _host.LinkState += OnLinkState;
            _host.PathReport += OnPathReport;
            _host.Transmitted += e => Settle(e.Tag, new Fate(true, null, e));
            _host.Dropped += e => Settle(e.Tag, new Fate(false, DropText(e.Reason), null));
        }

        _host.MorseIdentSent += text =>
        {
            _log.Write($"Identified in Morse as {text}");
            Owe(ref _notesOwed, 1);
            if (!_identifications.Writer.TryWrite((true, _time.GetUtcNow())))
            {
                Owe(ref _notesOwed, -1);
            }
        };

        // The host raises this inside its lock on the audio thread: the file is written from a task of the tool's own.
        _host.IdentificationStarted += when =>
        {
            Owe(ref _notesOwed, 1);
            if (!_identifications.Writer.TryWrite((false, when)))
            {
                Owe(ref _notesOwed, -1);
            }
        };

        IdentityResult accepted = _host.SetIdentity(_call);
        if (accepted != IdentityResult.Accepted)
        {
            return $"the modem refused the callsign {_call}";
        }

        if (_canTransmit && !Ax25Mode)
        {
            // The callsign is this program's address. Without this, a station sending to one that only listens never finds it and stays at the slowest rate. AX.25 always replies, so there it would only be a burst in the way of the reply.
            _host.AddOwnAddress(_from);
        }

        _startedTimestamp = _time.GetTimestamp();
        _trafficStart = _startedTimestamp;
        _replier = Ax25Mode ? Task.CompletedTask : Task.Run(AnswerEchoesAsync);
        _noteWriter = Task.Run(WriteNotesAsync);
        _statusRunner = Ax25Mode ? Task.CompletedTask : Task.Run(RunStatusAsync);
        _started = true;
        return null;
    }

    /// <summary>Listens until <paramref name="stop"/> is cancelled. Everything is printed as it happens.</summary>
    public async Task ListenAsync(CancellationToken stop)
    {
        _log.Write(_canTransmit ? $"Listening as {_call}, answering pings" : $"Listening as {_call}, receive only");
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stop);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _trafficEnd ??= _time.GetTimestamp();
        }
    }

    /// <summary>Sends one datagram of text to the other station and waits until it has been transmitted or dropped.</summary>
    /// <param name="format">The standard format this datagram's burst must use, or null for the station's own choice.</param>
    /// <returns>True when it was transmitted.</returns>
    public async Task<bool> SendTextAsync(byte[] text, int? format, CancellationToken stop)
    {
        LinkAddress to = _to ?? throw new InvalidOperationException("no address to send to");
        var tag = new HostTag(1);
        var fate = new TaskCompletionSource<Fate>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fates[tag.Value] = f => Wake(fate, f);
        SendResult result;
        try
        {
            result = _host.Send(text, to, _from, LinkProtocol.NoLayer3, tag, format: format);
        }
        catch (ArgumentException e)
        {
            _fates.TryRemove(tag.Value, out _);
            string message = e.Message;
            if (e.ParamName is not null)
            {
                string suffix = $" (Parameter '{e.ParamName}')";
                if (message.EndsWith(suffix, StringComparison.Ordinal))
                {
                    message = message[..^suffix.Length];
                }
            }

            _log.Write(message);
            return false;
        }

        if (result != SendResult.Accepted)
        {
            _fates.TryRemove(tag.Value, out _);
            _log.Write(Refusal(result, text.Length, to));
            return false;
        }

        try
        {
            Fate outcome;
            try
            {
                outcome = await fate.Task.WaitAsync(stop);
            }
            catch (OperationCanceledException)
            {
                _log.Write("Stopped before it was sent");
                return false;
            }

            BeforeAct?.Invoke();
            string at = format is int named ? $" at format {named}" : "";
            _log.Write(outcome.Sent
                ? $"Transmitted {Bytes(text.Length)} to {_names[to.Key]}{at}"
                : $"Dropped {Bytes(text.Length)} to {_names[to.Key]}: {outcome.Reason}");
            return outcome.Sent;
        }
        finally
        {
            if (fate.Task.IsCompletedSuccessfully)
            {
                Carried();
            }
        }
    }

    /// <summary>
    /// Sends traffic datagrams to the other station back to back for <paramref name="duration"/>, one at a time: the next is queued when the previous has been transmitted or dropped.
    /// <paramref name="requestedSize"/> null asks for the largest datagram the station takes for the address now; each datagram's sequence number starts at 1.
    /// </summary>
    public async Task<TrafficSummary> TrafficAsync(int? requestedSize, TimeSpan duration, CancellationToken stop)
    {
        LinkAddress to = _to ?? throw new InvalidOperationException("no address to send traffic to");
        var sent = new TrafficSentTracker(to, to.Key, Name(to.Key));
        _trafficSent = sent;
        _trafficStart = _time.GetTimestamp();
        _trafficEnd = null;
        long start = _trafficStart;
        uint sequence = 1;
        int size = requestedSize ?? CurrentRoom(to);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                TimeSpan elapsed = _time.GetElapsedTime(start, _time.GetTimestamp());
                if (elapsed >= duration)
                {
                    break;
                }

                byte[] datagram = Traffic.Make(sequence, _time.GetUtcNow(), size);
                var tag = new HostTag(sequence);
                var wait = new TaskCompletionSource<TrafficWake>(TaskCreationOptions.RunContinuationsAsynchronously);
                _fates[tag.Value] = f => Wake(wait, new TrafficWake(f, false));
                SendResult result = _host.Send(datagram, to, _from, Traffic.Protocol, tag, reportWanted: false);
                if (result != SendResult.Accepted)
                {
                    _fates.TryRemove(tag.Value, out _);
                    _log.Write(Refusal(result, size, to));
                    break;
                }

                sent.Sent++;
                sequence++;
                TimeSpan waitLimit = duration - elapsed + TimeSpan.FromSeconds(10);
                if (waitLimit < TimeSpan.Zero)
                {
                    waitLimit = TimeSpan.Zero;
                }

                using ITimer timer = _time.CreateTimer(_ => Wake(wait, new TrafficWake(null, true)), null, waitLimit, Timeout.InfiniteTimeSpan);
                try
                {
                    TrafficWake woken;
                    try
                    {
                        woken = await wait.Task.WaitAsync(stop);
                    }
                    catch (OperationCanceledException)
                    {
                        StopPendingDatagram(tag);
                        break;
                    }

                    if (woken.TimedOut)
                    {
                        StopPendingDatagram(tag);
                        break;
                    }

                    BeforeAct?.Invoke();
                    Fate outcome = woken.Fate!;
                    if (outcome.Sent)
                    {
                        sent.Transmitted++;
                        sent.Bytes += size;
                        Live?.DataSent(size);
                    }
                    else
                    {
                        sent.Dropped++;
                    }
                }
                finally
                {
                    _fates.TryRemove(tag.Value, out _);
                    if (wait.Task.IsCompletedSuccessfully)
                    {
                        Carried();
                    }
                }
            }
        }
        finally
        {
            _trafficEnd = _time.GetTimestamp();
        }

        return SnapshotTrafficSummary();
    }

    private void StopPendingDatagram(HostTag tag)
    {
        _fates.TryRemove(tag.Value, out _);
        _host.Cancel(tag);
        _log.Write("Cancelled the pending datagram; its fate is unknown");
    }

    private readonly record struct TrafficWake(Fate? Fate, bool TimedOut);

    private int CurrentRoom(LinkAddress to)
    {
        LinkStateEvent? link = LinkTo(to);
        if (link is { } known)
        {
            return known.DatagramRoom;
        }

        return Math.Max(0, PayloadCodec.Capacity(StandardFormats.FirstContact, StandardFormats.MaxSymbols) - 2 - PayloadCodec.AddressBlockSize(1, true));
    }

    /// <summary>Sends <paramref name="count"/> echo requests one at a time and prints what came back. Ends early when <paramref name="stop"/> is cancelled.</summary>
    public async Task<PingSummary> PingAsync(int count, int size, CancellationToken stop)
    {
        LinkAddress to = _to ?? throw new InvalidOperationException("no address to ping");
        int sent = 0;
        int answered = 0;
        double? outRate = null;
        double? backRate = null;
        bool unsettled = false;
        try
        {
            for (int number = 1; number <= count && !stop.IsCancellationRequested; number++)
            {
                ushort sequence = (ushort)number;
                byte[] request = Echo.MakeRequest(sequence, size, _call);
                var tag = new HostTag(number);

                // One outcome for the ping, whichever comes first: the echo, the datagram dropped, or the wait running out on the session's clock. Each is completed by Wake, which counts it until this loop has carried on.
                var outcome = new TaskCompletionSource<PingWake>(TaskCreationOptions.RunContinuationsAsynchronously);
                _fates[tag.Value] = fate =>
                {
                    if (fate.Sent)
                    {
                        Live?.DataSent(request.Length);
                    }
                    else
                    {
                        Wake(outcome, new PingWake(PingWakeKind.Dropped, fate.Reason, 0));
                    }
                };
                _answers[sequence] = timestamp => Wake(outcome, new PingWake(PingWakeKind.Answered, null, timestamp));
                string label = $"ping {number} of {count}";
                long start = _time.GetTimestamp();
                using ITimer timer = _time.CreateTimer(_ => Wake(outcome, new PingWake(PingWakeKind.TimedOut, null, 0)), null, PingWait, Timeout.InfiniteTimeSpan);
                SendResult result = _host.Send(request, to, _from, Echo.Protocol, tag, reportWanted: true);
                if (result != SendResult.Accepted)
                {
                    _fates.TryRemove(tag.Value, out _);
                    _answers.TryRemove(sequence, out _);
                    _log.Write($"{label}: {Refusal(result, request.Length, to)}");
                    break;
                }

                sent++;
                Live?.Expect(true);

                // The previous wake has been carried on from, up to this wait.
                if (unsettled)
                {
                    unsettled = false;
                    Carried();
                }

                PingWake woken;
                try
                {
                    woken = await outcome.Task.WaitAsync(stop);
                }
                catch (OperationCanceledException)
                {
                    unsettled = outcome.Task.IsCompletedSuccessfully;
                    _fates.TryRemove(tag.Value, out _);
                    _answers.TryRemove(sequence, out _);
                    _log.Write($"{label}: stopped");
                    break;
                }

                unsettled = true;
                BeforeAct?.Invoke();
                _fates.TryRemove(tag.Value, out _);
                _answers.TryRemove(sequence, out _);
                switch (woken.Kind)
                {
                    case PingWakeKind.Answered:
                        TimeSpan trip = _time.GetElapsedTime(start, woken.Timestamp);
                        answered++;
                        LinkStateEvent? link = LinkTo(to);
                        outRate = link?.RateBitsPerSecond ?? outRate;
                        backRate = link?.RecommendedRateBitsPerSecond ?? backRate;
                        _log.Write($"{label}: {Bytes(request.Length)}, {Seconds(trip)} round trip, out {PingSummary.RateOrUnknown(outRate)}, back {PingSummary.RateOrUnknown(backRate)}");
                        break;
                    case PingWakeKind.Dropped:
                        Live?.Expect(false);
                        _log.Write($"{label}: dropped, {woken.Reason}");
                        break;
                    default:
                        Live?.NoAnswer();
                        _log.Write($"{label}: no answer in {PingWait.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s");
                        break;
                }
            }

            var summary = new PingSummary(sent, answered, outRate, backRate);
            _log.Write(summary.ToString());
            return summary;
        }
        finally
        {
            if (unsettled)
            {
                Carried();
            }
        }
    }

    private enum PingWakeKind
    {
        Answered,
        Dropped,
        TimedOut,
    }

    private readonly record struct PingWake(PingWakeKind Kind, string? Reason, long Timestamp);

    /// <summary>
    /// Prints how busy the channel was over the whole run. Call it once, when nothing more will be heard and before the host is disposed: the station's clock then holds the run's whole length.
    /// </summary>
    public void EndOfRun()
    {
        if (!_started)
        {
            return;
        }

        ChannelOccupancySnapshot end = _host.ChannelOccupancy;
        if (_occupancy.Run(end.TimeSeconds, end.LastMinute) is string line)
        {
            _log.Write(line);
        }

        foreach (SenderKeyUp lead in _host.KeyUpLeads)
        {
            _log.Write(KeyUpLines.Summary(lead, lead.FromKey == 0 ? "a station not yet named" : Name(lead.FromKey)));
        }

        if (!Ax25Mode)
        {
            foreach (string summary in SnapshotTrafficSummary().Lines())
            {
                _log.Write(summary);
            }
        }
    }

    /// <summary>Stops answering and waits for the queue of lines to be written.</summary>
    public async ValueTask DisposeAsync()
    {
        _replies.Writer.TryComplete();
        _identifications.Writer.TryComplete();
        _statusTicks.Writer.TryComplete();
        await _replier;
        await _noteWriter;
        await _statusRunner;
    }

    /// <summary>The time on the clock, hundredths of a second, as a number of seconds: 4.21 s.</summary>
    private static string Seconds(TimeSpan span) => span.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s";

    private static string Bytes(int count) => count == 1 ? "1 byte" : $"{count} bytes";

    private static string DropText(DropReason reason) => reason switch
    {
        DropReason.Cancelled => "cancelled",
        DropReason.LinkClosed => "link closed",
        DropReason.Expired => "waited too long",
        DropReason.NoLongerFits => "no longer fits one burst at the new rate",
        _ => "dropped",
    };

    private string Refusal(SendResult result, int length, LinkAddress to)
    {
        switch (result)
        {
            case SendResult.TooLarge:
                LinkStateEvent? link = LinkTo(to);
                return link is { } known
                    ? $"refused: {Bytes(length)} does not fit one datagram, the room is {known.DatagramRoom}"
                    : $"refused: {Bytes(length)} does not fit one datagram";
            case SendResult.QueueFull:
                return "refused: too much waiting to go";
            default:
                return "refused: no callsign set";
        }
    }

    /// <summary>What the station knows of the link to an address it has been asked to send to, or null.</summary>
    private LinkStateEvent? LinkTo(LinkAddress address)
    {
        foreach (LinkStateEvent state in _host.Snapshot())
        {
            if (state.Address.Key == address.Key)
            {
                return state;
            }
        }

        return null;
    }

    private void Settle(HostTag tag, Fate fate)
    {
        if (_fates.TryRemove(tag.Value, out Action<Fate>? waiting))
        {
            waiting(fate);
        }
    }

    private async Task WriteNotesAsync()
    {
        await foreach ((bool morse, DateTimeOffset when) in _identifications.Reader.ReadAllAsync())
        {
            try
            {
                if (morse)
                {
                    _note?.WriteMorse(when);
                }
                else
                {
                    _note?.Write(when);
                }
            }
            finally
            {
                Owe(ref _notesOwed, -1);
            }
        }
    }

    private void OnReceived(ReceivedEvent e)
    {
        ReadOnlySpan<byte> datagram = e.Datagram.Span;
        uint senderKey = e.From?.Key ?? 0;
        lock (_stateGate)
        {
            RememberAddressLocked(e.From);
            if (senderKey != 0)
            {
                _knownKeys.Add(senderKey);
            }

            if (e.QualityDb is double quality)
            {
                _signals[senderKey] = quality;
            }
        }

        if (e.Protocol == Traffic.Protocol)
        {
            if (Traffic.TryRead(datagram, out uint trafficSequence, out DateTimeOffset sentUtc))
            {
                TrafficRestart? restart;
                lock (_stateGate)
                {
                    if (!_trafficCounts.TryGetValue(senderKey, out TrafficCounts? counts))
                    {
                        counts = new TrafficCounts();
                        _trafficCounts[senderKey] = counts;
                    }

                    restart = counts.Add(trafficSequence, sentUtc, datagram.Length);
                }

                if (restart is { } earlier)
                {
                    string duplicates = earlier.Duplicates == 1 ? "1 duplicate" : $"{earlier.Duplicates} duplicates";
                    _log.Write($"Traffic restart from {Name(senderKey)}: {earlier.Received} received, {earlier.Lost} lost, {duplicates}, {earlier.Bytes} bytes");
                }
            }

            return;
        }

        if (e.Protocol == Echo.Protocol && Echo.TryRead(datagram, out byte kind, out ushort sequence, out string? sender))
        {
            // A request carries the sender's own address, so the listener can name a station it has only heard a ping from. The library's trace lines still use the library's own names.
            if (sender is not null)
            {
                _names[senderKey] = sender;
                Live?.Named(senderKey, sender);
            }

            string who = Name(senderKey);
            if (kind == Echo.Reply)
            {
                if (_to is { } to && e.From?.Key == to.Key && _answers.TryRemove(sequence, out Action<long>? deliver))
                {
                    deliver(_time.GetTimestamp());
                }

                return;
            }

            bool forUs = e.Addressing == Addressing.ToThisStation || (e.Addressing == Addressing.ForAddressNotYetLocated && e.For?.Key == _from.Key);
            if (!forUs)
            {
                _log.Write($"Ping {sequence} from {who}: not for this station");
            }
            else if (!_canTransmit)
            {
                _log.Write($"Ping {sequence} from {who}, {Bytes(datagram.Length)}: not answered, receive only");
            }
            else
            {
                _log.Write($"Ping {sequence} from {who}, {Bytes(datagram.Length)}: answering");
                Owe(ref _repliesOwed, 1);
                if (!_replies.Writer.TryWrite((Echo.MakeReply(datagram), e.From?.Key ?? 0, sequence)))
                {
                    Owe(ref _repliesOwed, -1);
                }
            }

            return;
        }

        _log.Write($"Received {Bytes(datagram.Length)} from {Name(senderKey)}{PrintableText(datagram)}");
    }

    private void OnReceiving(ReceivingEvent e)
    {
        lock (_stateGate)
        {
            RememberAddressLocked(e.From);
            if (e.From is { } from && !from.IsEmpty && !from.IsEveryone)
            {
                _knownKeys.Add(from.Key);
            }
        }
    }

    private void OnBurstFinished(BurstFinishedEvent e)
    {
        lock (_stateGate)
        {
            RememberAddressLocked(e.From);
            if (e.From is { } from && !from.IsEmpty && !from.IsEveryone)
            {
                _knownKeys.Add(from.Key);
                IncrementBurst(_windowBursts, from.Key, e.Decoded);
                IncrementBurst(_totalBursts, from.Key, e.Decoded);
            }
        }
    }

    private void OnLinkState(LinkStateEvent e)
    {
        lock (_stateGate)
        {
            RememberAddressLocked(e.Address);
            if (!e.Address.IsEmpty && !e.Address.IsEveryone && (e.Located || e.Gone))
            {
                _knownKeys.Add(e.Address.Key);
            }
        }
    }

    private void OnPathReport(PathReportEvent e)
    {
        lock (_stateGate)
        {
            RememberAddressLocked(e.Address);
            if (!e.Address.IsEmpty && !e.Address.IsEveryone)
            {
                _knownKeys.Add(e.Address.Key);
            }
        }
    }

    private void ObserveDetailTrace(string text)
    {
        lock (_stateGate)
        {
            StatusLines.ApplyMeasuredHold(_holds, text);
        }
    }

    private static void IncrementBurst(Dictionary<uint, (int Decoded, int Failed)> table, uint key, bool decoded)
    {
        table.TryGetValue(key, out (int Decoded, int Failed) count);
        table[key] = decoded ? (count.Decoded + 1, count.Failed) : (count.Decoded, count.Failed + 1);
    }

    private void RememberAddressLocked(LinkAddress? address)
    {
        if (address is not { } value || value.IsEmpty || value.IsEveryone || value.IsKeyOnly || value.Bytes.Length == 0)
        {
            return;
        }

        _names[value.Key] = Encoding.ASCII.GetString(value.Bytes);
    }

    private StatusTick CaptureStatusTick(double timeSeconds)
    {
        lock (_stateGate)
        {
            var window = new Dictionary<uint, (int Decoded, int Failed)>(_windowBursts);
            _windowBursts.Clear();
            return new StatusTick(
                timeSeconds,
                window,
                [.. _knownKeys],
                new Dictionary<uint, double>(_signals),
                new Dictionary<string, int>(_holds));
        }
    }

    private async Task RunStatusAsync()
    {
        await foreach (StatusTick tick in _statusTicks.Reader.ReadAllAsync())
        {
            try
            {
                foreach (string line in BuildStatusLines(tick))
                {
                    _log.WriteRoutine(line);
                }
            }
            finally
            {
                Owe(ref _statusOwed, -1);
            }
        }
    }

    private List<string> BuildStatusLines(StatusTick tick)
    {
        var lines = new List<string>();
        IReadOnlyList<LinkStateEvent> snapshot = _host.Snapshot();
        var links = new Dictionary<uint, LinkStateEvent>();
        foreach (LinkStateEvent state in snapshot)
        {
            if (state.Address.IsEmpty || state.Address.IsEveryone)
            {
                continue;
            }

            links[state.Address.Key] = state;
            if (!state.Address.IsKeyOnly && state.Address.Bytes.Length > 0)
            {
                _names[state.Address.Key] = Encoding.ASCII.GetString(state.Address.Bytes);
            }
        }

        IReadOnlyList<SenderKeyUp> leads = _host.KeyUpLeads;
        var keys = new HashSet<uint>(tick.KnownKeys);
        foreach (LinkStateEvent state in links.Values)
        {
            if (state.Located)
            {
                keys.Add(state.Address.Key);
            }
        }

        keys.Remove(0);
        foreach (uint key in keys.OrderBy(k => Name(k), StringComparer.OrdinalIgnoreCase))
        {
            LinkStateEvent? link = links.GetValueOrDefault(key);
            if (link is { Located: false } && !tick.KnownKeys.Contains(key))
            {
                continue;
            }

            double? signal = tick.Signals.TryGetValue(key, out double s) ? s : null;
            double? leadIn = null;
            foreach (SenderKeyUp lead in leads)
            {
                if (lead.FromKey == key && lead.Measured > 0)
                {
                    leadIn = lead.MedianMilliseconds;
                    break;
                }
            }

            (int decoded, int failed) = tick.Window.TryGetValue(key, out (int Decoded, int Failed) window) ? window : (0, 0);
            string neighbour = Name(key);
            int? held = tick.Holds.TryGetValue(neighbour, out int heldFormat)
                || tick.Holds.TryGetValue($"address {key.ToString("x8", CultureInfo.InvariantCulture)}", out heldFormat)
                ? heldFormat
                : null;
            lines.Add(StatusLines.Format(neighbour, link, signal, leadIn, held, decoded, failed));
        }

        return lines;
    }

    private TrafficSummary SnapshotTrafficSummary()
    {
        double elapsed;
        TrafficSentSummary? sentSummary = null;
        lock (_stateGate)
        {
            elapsed = _time.GetElapsedTime(_trafficStart, _trafficEnd ?? _time.GetTimestamp()).TotalSeconds;
            if (_trafficSent is { } sent)
            {
                double rate = elapsed > 0 ? sent.Bytes * 8.0 / elapsed / 1000.0 : 0;
                sentSummary = new TrafficSentSummary(sent.ToKey, sent.Name, sent.Sent, sent.Transmitted, sent.Dropped, sent.Bytes, rate);
            }

            var received = new List<TrafficReceivedSummary>();
            var keys = new HashSet<uint>(_trafficCounts.Keys);
            if (sentSummary is not null)
            {
                keys.Add(sentSummary.ToKey);
            }

            foreach (uint key in keys.OrderBy(k => Name(k), StringComparer.OrdinalIgnoreCase))
            {
                _trafficCounts.TryGetValue(key, out TrafficCounts? counts);
                _totalBursts.TryGetValue(key, out (int Decoded, int Failed) bursts);
                long bytes = counts?.Bytes ?? 0;
                double rate = elapsed > 0 ? bytes * 8.0 / elapsed / 1000.0 : 0;
                received.Add(new TrafficReceivedSummary(
                    key,
                    Name(key),
                    counts?.Received ?? 0,
                    counts?.Lost ?? 0,
                    counts?.Duplicates ?? 0,
                    bytes,
                    rate,
                    bursts.Decoded,
                    bursts.Failed));
            }

            return new TrafficSummary(sentSummary, received);
        }
    }

    private string Name(uint key) => _names.TryGetValue(key, out string? name) ? name : $"address {key.ToString("x8", CultureInfo.InvariantCulture)}";

    private static string PrintableText(ReadOnlySpan<byte> datagram)
    {
        if (datagram.IsEmpty)
        {
            return "";
        }

        foreach (byte b in datagram)
        {
            if (b is < 0x20 or > 0x7E)
            {
                return "";
            }
        }

        const int Longest = 60;
        string text = System.Text.Encoding.ASCII.GetString(datagram[..Math.Min(datagram.Length, Longest)]);
        return $": \"{text}\"" + (datagram.Length > Longest ? "..." : "");
    }

    private async Task AnswerEchoesAsync()
    {
        await foreach ((byte[] reply, uint toKey, ushort sequence) in _replies.Reader.ReadAllAsync())
        {
            try
            {
                BeforeAct?.Invoke();
                var tag = new HostTag(ReplyTagBase + Interlocked.Increment(ref _replyTag));
                if (Live is { } live)
                {
                    _fates[tag.Value] = fate =>
                    {
                        if (fate.Sent)
                        {
                            live.DataSent(reply.Length);
                        }
                    };
                }

                SendResult result = _host.Send(reply, LinkAddress.FromKey(toKey), _from, Echo.Protocol, tag, reportWanted: false, SendPriority.Expedited);
                if (result != SendResult.Accepted)
                {
                    _fates.TryRemove(tag.Value, out _);
                    _log.Write($"Ping {sequence} from {Name(toKey)}: not answered, {Refusal(result, reply.Length, LinkAddress.FromKey(toKey))}");
                }
            }
            finally
            {
                Owe(ref _repliesOwed, -1);
            }
        }
    }
}
