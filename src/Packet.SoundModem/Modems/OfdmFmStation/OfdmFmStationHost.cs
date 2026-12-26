using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using M0LTE.OfdmFm;
using Packet.SoundModem.Channel;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Ident;
using OfdmStation = M0LTE.OfdmFm.Station;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>Settings of an <see cref="OfdmFmStationHost"/> that only tests need.</summary>
public sealed class OfdmFmStationHostOptions
{
    /// <summary>The default in-band identification interval: fifteen minutes.</summary>
    public static readonly TimeSpan DefaultIdentificationInterval = TimeSpan.FromMinutes(15);

    /// <summary>The default Morse ceiling: one hour.</summary>
    public static readonly TimeSpan DefaultMorseIdentificationInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// True: the station runs every decode job itself, on the receive thread, inside the call that pushes the audio. No worker threads are made.
    /// For tests; on a slow computer it holds the receive thread for a good part of a burst's airtime.
    /// </summary>
    public bool RunJobsInline { get; init; }

    /// <summary>Decode worker threads. Zero or less: <c>Math.Clamp(Environment.ProcessorCount - 1, 2, 3)</c>. Ignored when <see cref="RunJobsInline"/> is set.</summary>
    public int WorkerCount { get; init; }

    /// <summary>
    /// The sub-channel the host's transmissions belong to for the transmit lease: while another sub-channel holds the lease, the host does not transmit. Not a modem setting.
    /// </summary>
    public int SubChannel { get; init; }

    /// <summary>
    /// The silence the host puts in front of each burst's rendered samples, in milliseconds: the time from keying to the first sample of the station's own 88 ms lead-in. Zero (the default) puts none, because that
    /// lead-in is already longer than the 66 ms the bench radios needed. This is not the channel's TXDELAY, which belongs to the other modes. Held to <c>MaxLeadMilliseconds</c>, the protocol's bound.
    /// </summary>
    public int LeadInMilliseconds { get; init; }

    /// <summary>The audio frequency of the Morse identification, in Hz, 100 to 8000: where it sits in the passband, which the hosting program may need to place. Default 1500.</summary>
    public double MorseToneHz { get; init; } = 1500;

    /// <summary>The Morse identification's speed in words a minute. Default 20.</summary>
    public double MorseWordsPerMinute { get; init; } = 20;

    /// <summary>The Morse identification's key-down peak amplitude, before <see cref="BurstLevelDb"/>. Default 0.8, what the existing identification and the modulators use; the bursts peak at 0.95 at most.</summary>
    public double MorseAmplitude { get; init; } = 0.8;

    /// <summary>
    /// A gain on everything the station sends, in decibels relative to the level the modem renders its bursts at. Zero (the default) leaves them as rendered. The Morse identification is scaled by it too, from
    /// <see cref="MorseAmplitude"/>: at a fixed level it would deviate further than the bursts on a station whose deviation was set with this gain (issue #1116).
    /// </summary>
    public double BurstLevelDb { get; init; }

    /// <summary>
    /// When the station last identified in band, as the host program kept it (see <see cref="IdentificationNote"/>), or null for no record. Told to the station at construction, so a program started again within
    /// <see cref="IdentificationInterval"/> does not identify again on its first transmission. A time in the future, or older than the interval, is ignored: the station identifies.
    /// </summary>
    public DateTimeOffset? LastIdentification { get; init; }

    /// <summary>
    /// When the host last sent audible Morse, or null for no record. A program started again within <see cref="MorseIdentificationInterval"/> does not send it again on the first identification, so the
    /// hourly ceiling holds across restarts. Ignored when the Morse is switched off.
    /// </summary>
    public DateTimeOffset? LastMorseIdentification { get; init; }

    /// <summary>
    /// The interval between in-band identification bursts, counted from when the last one started. The default is fifteen minutes, the design's "about once per 15 minutes of active operation"; a host
    /// whose licence requires another interval supplies it here. This is identification policy, not a tuning knob, and the tool does not expose it as a setting.
    /// </summary>
    public TimeSpan IdentificationInterval { get; init; } = DefaultIdentificationInterval;

    /// <summary>
    /// The longest interval between audible Morse transmissions. The default is one hour, the design's ceiling. A host whose licence needs audible Morse more often than the in-band identification
    /// still sends it at most this often, as its own transmission after an identification; <see cref="TimeSpan.Zero"/> switches the Morse off.
    /// </summary>
    public TimeSpan MorseIdentificationInterval { get; init; } = DefaultMorseIdentificationInterval;

    /// <summary>The clock the host reads the time of an identification from, and the age of <see cref="LastIdentification"/> against. Null: the system's.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>
    /// The occupied bandwidth the station's radio signal may not exceed, kHz: the ITU 99 percent power bandwidth, not a channel spacing. Null (the default) is no cap. The
    /// station holds every burst to it and announces the per-band limits it leaves to neighbours, which then recommend only formats it will use (M0LTE.OfdmFm 0.4.2,
    /// packet-net/pdn-soundmodem#887). Until a neighbour's calibration measures the transmitter, the limits assume the library's documented figure and the trace says the
    /// cap is unverified; when a calibration arrives the station works the limits out again from measured kHz, announces them, and the trace says what the figure is.
    /// </summary>
    public double? OccupiedBandwidthKhz { get; init; }

    /// <summary>
    /// An append-only JSON Lines run log to write, one record per burst or attempt and per occupancy report, or null (the default) for none.
    /// The schema is in docs/dev/ofdm-fm-runlog.md. The host opens the file for appending in its constructor and closes it on <see cref="OfdmFmStationHost.Dispose"/>.
    /// </summary>
    public string? RunLogFile { get; init; }

    /// <summary>A test's hook, called on a worker thread when a job is waiting and before it runs it, so that a test can hold a job in flight.</summary>
    internal Action? BeforeJob { get; init; }

    /// <summary>
    /// A test's hook: how many of the station's samples to delay the hand-up of a burst's datagrams and its <see cref="OfdmFmStationHost.BurstFinished"/>, modelling a host whose decode is slower than the
    /// station's own clock. The header's <see cref="OfdmFmStationHost.Receiving"/> is not delayed. Zero (the default) is no delay.
    /// </summary>
    internal int DecodeDelaySamples { get; init; }

    /// <summary>A test's hook: asked for the delay, in samples, of each burst's hand-up when it is raised, so that the delay can follow the burst's airtime. When set it replaces <see cref="DecodeDelaySamples"/>.</summary>
    internal Func<int>? DecodeDelaySource { get; init; }

    /// <summary>A test's hook: called with each datagram as soon as the station has decoded it, before any modelled decode delay. Called inside the host's lock: return promptly and do not call the host.</summary>
    internal Action<ReceivedEvent>? Decoded { get; init; }

    /// <summary>A test's hook: wraps what the host gives the station's clock, so that a test can see every push, skip and transmit start and end the station was told.</summary>
    internal Func<IStationClockInput, IStationClockInput>? ClockInputWrapper { get; init; }

    /// <summary>A test's hook, called on the receive thread after each time the host gave the station a carrier indication, with what it gave.</summary>
    internal Action<bool?>? AfterExternalBusy { get; init; }

    /// <summary>A test's hook: where the continuation that posts a finished transmission's signal runs, so that a test can choose when it runs. Null: the thread pool.</summary>
    internal TaskScheduler? SignalScheduler { get; init; }

    /// <summary>A test's hook: the longest key-up, seconds. Null: 30, the daemon's bound.</summary>
    internal double? MaxKeyUpSecondsOverride { get; init; }
}

/// <summary>
/// The adaptive OFDM-FM station's host: it gives a <see cref="SoundModemChannel"/>'s audio to a <c>M0LTE.OfdmFm</c> station, keys what the station asks to send, identifies in Morse, and re-raises what the station reports.
/// A program builds the channel itself and constructs the host around it; the daemon does not use it yet.
/// <para>
/// <b>The count.</b> The station's only clock is the number of samples it has been given. The host registers a receive tap and the channel's keyed-block event, and hands every block
/// to the station exactly once, in order, on the channel's receive thread: an unkeyed block as <c>Push</c>, a keyed block of n samples as <c>Skip(n)</c> (<see cref="TransmitBook"/> does the arithmetic).
/// </para>
/// <para>
/// <b>Threads, the rule for callers.</b> One lock covers every call into the station from the host. The operations (<see cref="SetIdentity"/>, <see cref="Send"/>, <see cref="Cancel(HostTag)"/>, <see cref="Cancel(LinkAddress)"/>, <see cref="Snapshot"/>)
/// may be called from any thread except from inside one of the host's event handlers: the lock is held there, on the channel's receive thread, and the station refuses calls from inside its own events
/// (<see cref="InvalidOperationException"/>). A program that wants to act on an event queues the work and returns. Every event is raised on the receive thread inside the lock, so a handler must return promptly
/// and must not block on another thread that calls the host. A tool's command loop or a network handler calls an operation from its own thread and gets the station's result directly. Decode runs on worker threads the host owns (not the thread pool),
/// each woken by the station's <c>WorkAvailable</c> and calling <c>RunOne</c> until it has no more; workers never raise an event.
/// </para>
/// <para>
/// <b>Transmitting.</b> The station has no identity until the host gives it one (<see cref="SetIdentity"/>), and transmits nothing without one. It decides when to transmit and asks for it with a request:
/// the host hands the request, once the station's count has reached its earliest sample, to the channel as a transmission that owns its own timing (the station has already waited its turn; the channel's CSMA must not run),
/// queued under the host as its own keyup identity, and the host puts the configured lead-in (none by default) as silence in front of a copy of the station's samples. The lead-in is the host's own setting, not the channel's TXDELAY, which is for the other modes; the tail is still the channel's (<c>Csma</c>), and persistence and slot time have no effect.
/// The run of keyed blocks IS the keyup: <see cref="TransmitBook"/> reports its first block to the station as the start and the first unkeyed block after it as the end.
/// Everything the transmitter says from its own thread (on air, finished, refused) is queued and applied on the receive thread, under the lock, at the start of the next block.
/// </para>
/// <para>
/// <b>Refusals.</b> A request the channel will not key (receive-only, a transmit lease held by another sub-channel, a PTT or device failure) is reported to the station as refused, and the station offers it again by its own access rules.
/// The host has no retry timer. A request is also refused to the station, without troubling the channel, while the lease excludes this host; a lease that is taken after hand-over is the channel's refusal.
/// A channel that is receive-only says so once, through <see cref="Notice"/>.
/// </para>
/// <para>
/// <b>Identification and the Morse.</b> The one rule for when is the station's: before a transmission of its own accord, when it has never identified or fifteen minutes of its own clock have passed since its last
/// identification burst started (an idle station never identifies), the station asks to transmit its identification first, and the transmission that made it due follows. The interval is the design's default and a host
/// whose licence requires another supplies it (<see cref="OfdmFmStationHostOptions.IdentificationInterval"/>). The host keys the station's request with the host's lead-in as silence and the burst, and nothing else:
/// there is no Morse tail. If the host's policy asks for audible Morse (<see cref="OfdmFmStationHostOptions.MorseIdentificationInterval"/>, one hour by default, zero to switch it off), it sends the callsign in Morse as
/// a separate transmission of its own after the burst, at most once an interval, queued on the channel like any other transmission and never announced as a length for others to wait out. <see cref="MorseIdentSent"/> is
/// raised when that transmission has gone, and <see cref="IdentificationStarted"/>, with the time on the host's clock, as the burst goes on air: that is the moment for a program to write down (<see cref="IdentificationNote"/>).
/// The longest station key-up is the host's lead-in, the station's own 88 ms and the identification burst, about 1.6 s; the Morse key-up is its own and has no tail.
/// A refusal by the channel is the station's to answer, as for any request.
/// </para>
/// <para>
/// <b>Carrier.</b> If the channel has a radio-derived carrier source (not the audio guess), the host reads it once per heard block and tells the station when the answer changes, including when the source stops knowing.
/// Nothing else is given to the station as carrier: not other modems' detectors, not this radio's own keying (the source is not read while keyed), not the audio guess.
/// The station's first indication switches it from slow to short slots for as long as it has one.
/// </para>
/// </summary>
public sealed class OfdmFmStationHost : IDisposable, IPacketModem
{
    private readonly Lock _gate = new();
    private readonly SoundModemChannel _channel;
    private readonly OfdmStation _station;
    private readonly TransmitBook _book;
    private readonly ReceiveTap _tap;
    private readonly Action<int> _keyed;
    private readonly Action _lost;
    private readonly SemaphoreSlim _work = new(0);
    private readonly Thread[] _workers;
    private readonly Action? _beforeJob;
    private Audio.ReceiveLevelSetter? _receiveLevel;
    private readonly int _decodeDelaySamples;
    private readonly Func<int>? _decodeDelaySource;
    private readonly Action<ReceivedEvent>? _decoded;
    private readonly Queue<DelayedEvent> _delayed = new();
    private readonly Action<bool?>? _afterExternalBusy;
    private readonly IChannelBusySource? _radio;
    private readonly ConcurrentQueue<Signal> _inbox = new();
    private readonly TaskScheduler _signalScheduler;
    private int _signalsOwed;
    private readonly Dictionary<long, Outstanding> _requests = [];
    // Accepted datagrams the station has not yet reported as Transmitted or Dropped, counted per tag; several datagrams may share one.
    private readonly Dictionary<HostTag, int> _outstanding = [];
    private Action<TraceEvent>? _trace;
    private TraceLevel _traceLevel = TraceLevel.Flow;
    private readonly OfdmFmRunLog? _runLog;
    private readonly Dictionary<long, Queue<OutgoingInfo>> _sentInfo = [];
    private readonly Dictionary<uint, string> _addressNames = [];
    private bool _pttDown;
    private bool? _indicated;
    private bool _noticed;
    private volatile bool _stopping;
    private volatile bool _disposed;
    private bool _closing;
    private long _audioLost;
    private readonly double _maxKeyUpSeconds;
    private bool _keyUpRefusing;

    private readonly record struct OutgoingInfo(LinkAddress Address, byte Protocol, uint? TrafficSequence);

    // The identification's Morse: its own transmission, after an identification, at most once an hour. Touched under the lock.
    private const int MaxLeadMilliseconds = 300;

    /// <summary>The longest Morse key-up the host will send, seconds: under the tool's 30 s stuck-keyup guard, so a slow speed is refused rather than keying a header the transmitter treats as stalled.</summary>
    private const double MaxMorseSeconds = 25.5;

    /// <summary>
    /// No single key-up may last longer than this, seconds. The station's longest burst is 11.5 s and the Morse is under 25.5 s, so this only ever catches a fault;
    /// it is the audio layer's bound on a runaway transmission, beside the radio's own time-out timer.
    /// </summary>
    private const double MaxKeyupSeconds = 30.0;

    private readonly int _leadInMilliseconds;
    private readonly TimeSpan _identificationInterval;
    private readonly TimeSpan _morseInterval;
    private long _lastMorseSample = long.MinValue;
    private int _morseDue;
    private int _morsePending;
    private int _morseAhead;
    private readonly double _morseTone;
    private readonly double _morseSpeed;
    private readonly double _morseAmplitude;
    private readonly float _burstGain;
    private readonly TimeProvider _time;
    private float[] _morse = [];
    private string _morseText = "";

    /// <summary>Makes the host and starts listening.</summary>
    /// <param name="channel">The channel to listen on. It must run at 48000 Hz.</param>
    /// <param name="random">The station's source of random choices. The caller seeds it.</param>
    /// <param name="options">Test settings; null for the defaults.</param>
    /// <exception cref="ArgumentException">The channel does not run at 48000 Hz.</exception>
    public OfdmFmStationHost(SoundModemChannel channel, Random random, OfdmFmStationHostOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(random);
        if (channel.SampleRate != OfdmStation.SampleRate)
        {
            throw new ArgumentException($"The adaptive OFDM-FM station needs a {OfdmStation.SampleRate} Hz channel; this one runs at {channel.SampleRate} Hz.");
        }

        options ??= new OfdmFmStationHostOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.LeadInMilliseconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MorseWordsPerMinute);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MorseAmplitude);
        if (!(options.MorseToneHz is >= 100 and <= 8000))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The Morse tone must be 100 to 8000 Hz.");
        }

        if (options.IdentificationInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.IdentificationInterval, "The identification interval must be a positive time.");
        }

        if (options.MorseIdentificationInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MorseIdentificationInterval, "The Morse interval must be zero (off) or a positive time.");
        }

        _leadInMilliseconds = options.LeadInMilliseconds;
        _maxKeyUpSeconds = options.MaxKeyUpSecondsOverride ?? MaxKeyupSeconds;

        _identificationInterval = options.IdentificationInterval;
        _morseInterval = options.MorseIdentificationInterval;
        _morseTone = options.MorseToneHz;
        _morseSpeed = options.MorseWordsPerMinute;
        _morseAmplitude = options.MorseAmplitude;
        if (!double.IsFinite(options.BurstLevelDb))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.BurstLevelDb, "The burst level must be a finite number of decibels.");
        }

        _burstGain = (float)Math.Pow(10, options.BurstLevelDb / 20);
        _channel = channel;
        _beforeJob = options.BeforeJob;
        _decodeDelaySamples = options.DecodeDelaySamples;
        _decodeDelaySource = options.DecodeDelaySource;
        _decoded = options.Decoded;
        _afterExternalBusy = options.AfterExternalBusy;
        _signalScheduler = options.SignalScheduler ?? TaskScheduler.Default;
        _time = options.TimeProvider ?? TimeProvider.System;
        _station = new OfdmStation(random, options.RunJobsInline);
        _station.IdentificationIntervalSeconds = options.IdentificationInterval.TotalSeconds;
        if (options.OccupiedBandwidthKhz is double occupiedBandwidthKhz)
        {
            _station.OccupiedBandwidthKhz = occupiedBandwidthKhz;
        }

        if (options.RunLogFile is string runLogFile)
        {
            _runLog = new OfdmFmRunLog(runLogFile, _time, () => _station.Callsign);
            _station.Trace += OnTrace;
            _station.TraceLevel = TraceLevel.Detail;
        }

        IStationClockInput clock = new StationInput(_station);
        _book = new TransmitBook(options.ClockInputWrapper?.Invoke(clock) ?? clock);

        // Only a source that reads the radio: the audio guess would put the station on short slots on a shaky basis, and it is not given other modems' detectors either.
        _radio = channel.BusySource is FmShapeBusyDetector ? null : channel.BusySource;
        channel.TransmitLease.Attribute(this, options.SubChannel);

        _station.TransmitRequest += OnTransmitRequest;
        _station.WithdrawRequest += OnWithdrawRequest;
        _station.Transmitted += e =>
        {
            NoteOutcome(e.Tag);
            OutgoingInfo? info = PopOutgoing(e.Tag);
            _runLog?.Transmitted(e, AddressText(e.Address) ?? AddressText(info?.Address), info?.TrafficSequence, _pttDown);
            if (!_disposed)
            {
                Transmitted?.Invoke(e);
            }
        };
        _station.Dropped += e =>
        {
            NoteOutcome(e.Tag);
            OutgoingInfo? info = PopOutgoing(e.Tag);
            if (_closing)
            {
                var closed = new DroppedEvent(e.Tag, DropReason.LinkClosed);
                _runLog?.Dropped(closed, AddressText(info?.Address), info?.TrafficSequence, _pttDown);
                Dropped?.Invoke(closed);
            }
            else
            {
                _runLog?.Dropped(e, AddressText(info?.Address), info?.TrafficSequence, _pttDown);
                if (!_disposed)
                {
                    Dropped?.Invoke(e);
                }
            }
        };
        _station.ModemSent += OnModemSent;

        // Raised inside the lock, on the receive thread. The flag stops the rest of a call that was disposing the host from inside a handler.
        _station.Received += OnReceived;
        _station.Receiving += e =>
        {
            if (!_disposed)
            {
                _runLog?.OpenReceive(AddressText(e.From));
                Receiving?.Invoke(e);
            }
        };
        _station.BurstFinished += OnBurstFinished;
        _station.LinkState += e =>
        {
            if (_disposed)
            {
                return;
            }

            RememberAddress(e.Address);
            LinkState?.Invoke(e);
        };
        _station.PathReport += e =>
        {
            if (!_disposed)
            {
                RememberAddress(e.Address);
                _runLog?.PathReport(e, AddressText(e.Address));
                PathReport?.Invoke(e);
            }
        };
        _station.Identified += e =>
        {
            if (!_disposed)
            {
                _runLog?.Identified(e);
                Identified?.Invoke(e);
            }
        };
        _station.ChannelBusy += e => { if (!_disposed) { ChannelBusy?.Invoke(e); } };
        _station.ChannelOccupancyReported += e =>
        {
            if (!_disposed)
            {
                _runLog?.Occupancy(e, _pttDown);
                ChannelOccupancyReported?.Invoke(e);
            }
        };
        _station.BurstNotDecoded += e => { if (!_disposed) { BurstNotDecoded?.Invoke(e); } };
        _station.Congestion += e => { if (!_disposed) { Congestion?.Invoke(e); } };

        DateTimeOffset now = _time.GetUtcNow();
        if (options.LastIdentification is { } last)
        {
            TimeSpan age = now - last;
            if (age >= TimeSpan.Zero && age <= options.IdentificationInterval)
            {
                _station.SetLastIdentification(age.TotalSeconds);
            }
        }

        if (options.MorseIdentificationInterval > TimeSpan.Zero && options.LastMorseIdentification is { } lastMorse)
        {
            TimeSpan age = now - lastMorse;
            if (age >= TimeSpan.Zero && age <= options.MorseIdentificationInterval)
            {
                _lastMorseSample = _station.SampleCount - (long)Math.Round(age.TotalSeconds * OfdmStation.SampleRate);
            }
        }

        int workers = options.RunJobsInline ? 0 : options.WorkerCount > 0 ? options.WorkerCount : Math.Clamp(Environment.ProcessorCount - 1, 2, 3);
        if (workers > 0)
        {
            // The station bounds how many bursts it streams at once, and the receivers it keeps, by the threads that run its work.
            _station.WorkerCount = workers;
        }

        _workers = new Thread[workers];
        if (workers > 0)
        {
            // The handler only signals: it runs on the receive thread, inside the lock.
            _station.WorkAvailable += () => _work.Release();
            for (int i = 0; i < workers; i++)
            {
                _workers[i] = new Thread(RunWorker) { IsBackground = true, Name = $"ofdm-fm-decode-{i + 1}" };
                _workers[i].Start();
            }
        }

        _tap = OnReceiveBlock;
        _keyed = OnKeyedBlock;
        _lost = OnReceiveAudioLost;
        channel.AddReceiveTap(_tap);
        channel.KeyedReceiveBlock += _keyed;
        channel.ReceiveAudioLost += _lost;
        channel.KeyupEnded += OnKeyupEnded;
    }

    /// <summary>A datagram arrived. Raised on the receive thread inside the host's lock: return promptly and do not call the host. The datagram's memory is valid only during the call.</summary>
    public event Action<ReceivedEvent>? Received;

    /// <summary>
    /// The header of a burst from another station has been read, with the sender as a link address (empty when none is known) and the end of its audio on the station's clock. Same rules as <see cref="Received"/>.
    /// Every one is closed by exactly one <see cref="BurstFinished"/>.
    /// </summary>
    public event Action<ReceivingEvent>? Receiving;

    /// <summary>
    /// Everything a burst carried has been handed up, or it can carry nothing (failed, dropped or lost). Same rules as <see cref="Received"/>. With the test hook <c>DecodeDelaySamples</c> set, this is delayed with the
    /// datagrams, so the bracket outlasts the modelled decode.
    /// </summary>
    public event Action<BurstFinishedEvent>? BurstFinished;

    /// <summary>The state of the link to a station changed. Same rules as <see cref="Received"/>.</summary>
    public event Action<LinkStateEvent>? LinkState;

    /// <summary>A report came back about the path to a station. Same rules as <see cref="Received"/>.</summary>
    public event Action<PathReportEvent>? PathReport;

    /// <summary>A station was heard identifying itself. Same rules as <see cref="Received"/>.</summary>
    public event Action<IdentifiedEvent>? Identified;

    /// <summary>The channel became busy or clear. Same rules as <see cref="Received"/>.</summary>
    public event Action<ChannelBusyEvent>? ChannelBusy;

    /// <summary>How busy the channel has been over the last minute and ten minutes, raised every ten seconds of the station's clock. Same rules as <see cref="Received"/>.</summary>
    public event Action<ChannelOccupancyEvent>? ChannelOccupancyReported;

    /// <summary>A datagram's burst has left the audio device. Same rules as <see cref="Received"/>.</summary>
    public event Action<TransmittedEvent>? Transmitted;

    /// <summary>A datagram will not go out. Same rules as <see cref="Received"/>.</summary>
    public event Action<DroppedEvent>? Dropped;

    /// <summary>The station sent a burst of its own (not a host's datagram). Same rules as <see cref="Received"/>.</summary>
    public event Action<ModemSentEvent>? ModemSent;

    /// <summary>A burst addressed to this station was heard and not decoded. Same rules as <see cref="Received"/>.</summary>
    public event Action<BurstNotDecodedEvent>? BurstNotDecoded;

    /// <summary>The queue to a station became full or has drained enough to take datagrams again. Same rules as <see cref="Received"/>.</summary>
    public event Action<CongestionEvent>? Congestion;

    /// <summary>The identification's Morse has gone (the text is the callsign). Raised on the receive thread at the next block, inside the host's lock; same rules as <see cref="Received"/>.</summary>
    public event Action<string>? MorseIdentSent;

    /// <summary>
    /// An identification burst has gone on air, at this time on the host's clock (<see cref="OfdmFmStationHostOptions.TimeProvider"/>). Raised on the receive thread inside the host's lock; same rules as <see cref="Received"/>: queue
    /// anything slow, such as writing the time to disk.
    /// </summary>
    public event Action<DateTimeOffset>? IdentificationStarted;

    /// <summary>
    /// A line for the operator, raised once per cause: the channel cannot transmit and every request will be refused, or the transmitter duty limit has
    /// refused a burst. Same rules as <see cref="Received"/>.
    /// </summary>
    public event Action<string>? Notice;

    /// <summary>
    /// One line of the station's readable trace (docs/trace.md in the M0LTE.OfdmFm package): what it heard, decided and sent, and why.
    /// Raised inside the host's lock like every other event, so a handler must return promptly and must not call the host: queue the line and print it from another thread.
    /// It comes on the receive thread for what the station notices with the audio, and on the calling thread, inside the same lock, for a line about a host call (<see cref="Send"/>, <see cref="Cancel(HostTag)"/>, <see cref="SetIdentity"/>).
    /// Decode workers never raise it. Subscribe before the first <see cref="Send"/>: an address sent from earlier is shown by its key. The station builds no text while nobody is subscribed, except that a run log (<see cref="OfdmFmStationHostOptions.RunLogFile"/>) listens at detail level and this event is filtered to <see cref="TraceLevel"/>.
    /// </summary>
    public event Action<TraceEvent>? Trace
    {
        add
        {
            lock (_gate)
            {
                if (_trace is null && _runLog is null)
                {
                    _station.Trace += OnTrace;
                }

                _trace += value;
            }
        }

        remove
        {
            lock (_gate)
            {
                _trace -= value;
                if (_trace is null && _runLog is null)
                {
                    _station.Trace -= OnTrace;
                }
            }
        }
    }

    /// <summary>
    /// Sets the sound card's receive level at start (see <see cref="Audio.ReceiveLevelSetter"/>), or null (the default) where there is no card to set. Set it before the channel is given any audio.
    /// The host gives it every block it hears, and gives the station nothing, and keys nothing, until it is <see cref="Audio.ReceiveLevelSetter.Ready"/>: the station takes its hiss floor at the level the card is left at.
    /// </summary>
    public Audio.ReceiveLevelSetter? ReceiveLevel
    {
        get
        {
            lock (_gate)
            {
                return _receiveLevel;
            }
        }

        set
        {
            lock (_gate)
            {
                _receiveLevel = value;
            }
        }
    }

    /// <summary>The level of trace lines <see cref="Trace"/> is given: <see cref="TraceLevel.Flow"/> until set. Takes the host's lock; call it from outside the host's events.</summary>
    public TraceLevel TraceLevel
    {
        get
        {
            lock (_gate)
            {
                return _traceLevel;
            }
        }

        set
        {
            lock (_gate)
            {
                _traceLevel = value;
                _station.TraceLevel = _runLog is not null ? TraceLevel.Detail : value;
            }
        }
    }

    private void OnTrace(TraceEvent line)
    {
        if (!_disposed)
        {
            _runLog?.TraceObserved(line);
            if (_trace is not null && line.Level <= _traceLevel)
            {
                _trace.Invoke(line);
            }
        }
    }

    /// <summary>True when a run log is open (<see cref="OfdmFmStationHostOptions.RunLogFile"/>), so the station is tracing at detail level.</summary>
    public bool RunLogEnabled => _runLog is not null;

    /// <summary>What the host can do as an <see cref="IPacketModem"/>: <see cref="ModemCapabilities.AdaptiveModem"/>, every field true.</summary>
    public ModemCapabilities Capabilities => ModemCapabilities.AdaptiveModem;

    /// <summary>
    /// The station's clock in seconds: <see cref="SampleCount"/> over 48000. Safe to call from inside a handler, which reads it under the host's reentrant lock.
    /// </summary>
    public double NowSeconds
    {
        get
        {
            lock (_gate)
            {
                return _station.Seconds;
            }
        }
    }

    /// <summary>
    /// Gives the station the callsign it transmits as. Until it is accepted the station only listens. Takes the host's lock; call it from outside the host's events.
    /// </summary>
    public IdentityResult SetIdentity(string callsign)
    {
        lock (_gate)
        {
            IdentityResult result = _station.SetIdentity(callsign);
            if (result == IdentityResult.Accepted && _station.Callsign is { } own && _morseText.Length == 0)
            {
                if (_leadInMilliseconds > MaxLeadMilliseconds)
                {
                    Notice?.Invoke($"OFDM-FM TXDELAY capped at {MaxLeadMilliseconds} ms");
                }

                _morseText = MorseGenerator.IdText(own, null);
                float[] tone = MorseGenerator.Real(_morseText, _morseTone, _morseAmplitude * _burstGain, _morseSpeed, _channel.SampleRate);
                double seconds = tone.Length / (double)_channel.SampleRate;
                if (seconds > MaxMorseSeconds)
                {
                    throw new InvalidOperationException($"The Morse of {_morseText} at {_morseSpeed} words a minute lasts {seconds:0.0} s, more than the {MaxMorseSeconds:0.0} s the host will key: use a faster speed.");
                }

                _morse = tone;
            }

            return result;
        }
    }

    /// <summary>
    /// Tells the station that a link address is this host's own, so that others can find it before anything has been sent from it. The address must be this host's alone: two stations that answer for the same one collide.
    /// An address sent from needs no telling. Takes the host's lock; call it from outside the host's events.
    /// </summary>
    public void AddOwnAddress(LinkAddress address)
    {
        lock (_gate)
        {
            _station.AddOwnAddress(address);
            RememberAddress(address);
        }
    }

    /// <summary>
    /// Queues a datagram for a link address. The station's own rules decide when it goes. Takes the host's lock; call it from outside the host's events.
    /// <paramref name="format"/> names the standard format the datagram's burst is sent at, whatever the rules would choose, or is null for the rules.
    /// </summary>
    public SendResult Send(ReadOnlyMemory<byte> datagram, LinkAddress to, LinkAddress from, byte protocol, HostTag tag, bool reportWanted = false, SendPriority priority = SendPriority.Ordinary, int? format = null)
    {
        lock (_gate)
        {
            SendResult result = _station.Send(datagram, to, from, protocol, tag, reportWanted, priority, format);
            if (result == SendResult.Accepted)
            {
                RememberAddress(to);
                RememberAddress(from);
                _outstanding[tag] = _outstanding.TryGetValue(tag, out int count) ? count + 1 : 1;
                if (_runLog is not null)
                {
                    uint? sequence = protocol == TrafficDatagram.Protocol && TrafficDatagram.TryRead(datagram.Span, out uint seq, out _) ? seq : null;
                    if (!_sentInfo.TryGetValue(tag.Value, out Queue<OutgoingInfo>? queue))
                    {
                        queue = new Queue<OutgoingInfo>();
                        _sentInfo[tag.Value] = queue;
                    }

                    queue.Enqueue(new OutgoingInfo(to, protocol, sequence));
                }
            }

            return result;
        }
    }

    private void NoteOutcome(HostTag tag)
    {
        if (_outstanding.TryGetValue(tag, out int count))
        {
            if (count == 1)
            {
                _outstanding.Remove(tag);
            }
            else
            {
                _outstanding[tag] = count - 1;
            }
        }
    }

    private OutgoingInfo? PopOutgoing(HostTag tag)
    {
        if (!_sentInfo.TryGetValue(tag.Value, out Queue<OutgoingInfo>? queue))
        {
            return null;
        }

        OutgoingInfo? info = queue.Count > 0 ? queue.Dequeue() : null;
        if (queue.Count == 0)
        {
            _sentInfo.Remove(tag.Value);
        }

        return info;
    }

    private void RememberAddress(LinkAddress address)
    {
        if (address.IsEmpty || address.IsEveryone || address.IsKeyOnly || address.Bytes.Length == 0)
        {
            return;
        }

        _addressNames[address.Key] = System.Text.Encoding.ASCII.GetString(address.Bytes);
    }

    private string? AddressText(LinkAddress? address)
    {
        if (address is not { } value || value.IsEmpty)
        {
            return null;
        }

        if (value.IsEveryone)
        {
            return "everyone";
        }

        if (!value.IsKeyOnly && value.Bytes.Length > 0)
        {
            return System.Text.Encoding.ASCII.GetString(value.Bytes);
        }

        return _addressNames.TryGetValue(value.Key, out string? name)
            ? name
            : $"address {value.Key.ToString("x8", System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary>The interface's <see cref="IPacketModem.Send"/>: <see cref="Send"/> with no format forced.</summary>
    SendResult IPacketModem.Send(ReadOnlyMemory<byte> datagram, LinkAddress to, LinkAddress from, byte protocol, HostTag tag, bool reportWanted, SendPriority priority) =>
        Send(datagram, to, from, protocol, tag, reportWanted, priority, format: null);

    /// <summary>
    /// Drops every queued datagram with this tag (each raises <see cref="Dropped"/>) and returns how many. Takes the host's lock; call it from outside the host's events.
    /// </summary>
    public int Cancel(HostTag tag)
    {
        lock (_gate)
        {
            return _station.Cancel(tag);
        }
    }

    /// <summary>
    /// Drops every datagram queued for a link address and returns how many. Takes the host's lock; call it from outside the host's events.
    /// </summary>
    public int Cancel(LinkAddress address)
    {
        lock (_gate)
        {
            return _station.Cancel(address);
        }
    }

    /// <summary>What the station knows of every link address it has sent to. Takes the host's lock; call it from outside the host's events.</summary>
    public IReadOnlyList<LinkStateEvent> Snapshot()
    {
        lock (_gate)
        {
            return _station.Snapshot();
        }
    }

    /// <summary>
    /// True while a transmission handed to the channel has not yet posted the signal that says it is over. Its task completes on the transmitter's thread and the signal is posted from a continuation
    /// the thread pool runs, so once the channel is idle this is the one thing still to happen. For a test that feeds the channel by hand: the next block must not go in before the signal has.
    /// </summary>
    internal bool SignalsOwed => Volatile.Read(ref _signalsOwed) > 0;

    /// <summary>Raised, on whatever thread ran it, once a transmission's end signal has been dealt with: posted to the host, or, for a Morse that never went on air, simply released. For the same tests as <see cref="SignalsOwed"/>.</summary>
    internal event Action? SignalPosted;

    /// <summary>For a test: takes a request as if the station had raised it, and says what the host would key for it (the key-up delay as silence, the samples, and the Morse for an identification), without keying anything.</summary>
    internal float[] RenderRequestForTests(TransmitRequestEvent request, int txDelayMilliseconds)
    {
        lock (_gate)
        {
            OnTransmitRequest(request);
            Outstanding taken = _requests[request.Id];
            _requests.Remove(request.Id);
            return taken.Render(txDelayMilliseconds, _channel.SampleRate, _burstGain);
        }
    }

    /// <summary>The Morse key-up a test would hear, with the channel's TXDELAY as silence in front of it, at the burst level.</summary>
    internal float[] RenderMorseForTests(int txDelayMilliseconds)
    {
        lock (_gate)
        {
            return RenderMorse(_morse, txDelayMilliseconds, MorseCapScaleLocked());
        }
    }

    /// <summary>Renders the Morse at the current cap when the channel hands the samples to the audio output.</summary>
    private float[] RenderMorseAtOutput(float[] tone, int txDelayMilliseconds)
    {
        float scale;
        lock (_gate)
        {
            scale = MorseCapScaleLocked();
        }

        return RenderMorse(tone, txDelayMilliseconds, scale);
    }

    /// <summary>The factor for the current occupied-bandwidth cap on the cached Morse: 1 when the uncapped level fits, else the share of it the cap allows.</summary>
    private float MorseCapScaleLocked()
    {
        if (_station.OccupiedBandwidthKhz is null)
        {
            return 1f;
        }

        double allowed = Math.Pow(10.0, _station.LoudestToneDbfs(_morseTone) / 20.0);
        return allowed < _morseAmplitude ? (float)(allowed / _morseAmplitude) : 1f;
    }

    private float[] RenderMorse(float[] tone, int txDelayMilliseconds, float scale = 1f)
    {
        int lead = (int)Math.Round(Math.Max(0, txDelayMilliseconds) / 1000.0 * _channel.SampleRate);
        var audio = new float[lead + tone.Length];
        if (scale == 1f)
        {
            tone.CopyTo(audio, lead);
        }
        else
        {
            Span<float> output = audio.AsSpan(lead, tone.Length);
            for (int i = 0; i < tone.Length; i++)
            {
                output[i] = tone[i] * scale;
            }
        }

        return audio;
    }

    /// <summary>The station, for tests that look at what it was asked.</summary>
    internal OfdmStation StationForTests => _station;

    /// <summary>
    /// How many times the input reported lost audio. Each time, the station's clock has slipped by an unknown amount (the report carries no sample count),
    /// so its timers run late by that much. Nothing corrects it.
    /// </summary>
    public long AudioLostCount => Interlocked.Read(ref _audioLost);

    /// <summary>
    /// Bursts dropped from the decode queue since the host was made: decoding is behind the audio and the computer is too slow. Rising means loss.
    /// </summary>
    public long BurstsDropped => _station.BurstsDropped;

    /// <summary>
    /// How long each sender's carrier was up before the first training symbol of its bursts, as this station's receiver saw it, one entry per sender in the order each was first heard: the station's own
    /// <c>Station.KeyUpLeads</c>, taken now. Each entry gives the address the sender is known by (0 when none is), how many of its bursts were measured and not, and the smallest, middle and largest lead in milliseconds.
    /// Takes the host's lock; call it from outside the host's events, and not while the station is still being given audio if a consistent list is wanted.
    /// </summary>
    public IReadOnlyList<SenderKeyUp> KeyUpLeads
    {
        get
        {
            lock (_gate)
            {
                return _station.KeyUpLeads;
            }
        }
    }

    /// <summary>How busy the channel has been over the last minute and ten minutes, at the station's clock now: the same figures as <see cref="ChannelOccupancyReported"/>, for a caller sampling rather than waiting.</summary>
    public ChannelOccupancySnapshot ChannelOccupancy
    {
        get
        {
            lock (_gate)
            {
                return _station.ChannelOccupancy;
            }
        }
    }

    /// <summary>The station's own clock: the samples it has been given so far, heard and skipped together.</summary>
    public long SampleCount
    {
        get
        {
            lock (_gate)
            {
                return _station.SampleCount;
            }
        }
    }

    /// <summary>
    /// Drops every accepted datagram the station has not yet reported with <see cref="DropReason.LinkClosed"/>, stops listening and ends the decode workers, waiting for each to finish the job it is on.
    /// Safe to call twice. No event is raised once it has returned.
    /// </summary>
    public void Dispose()
    {
        CancellationTokenSource[] handedOver;
        ExceptionDispatchInfo? fault = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Volatile.Write(ref _morseDue, 0);
            Volatile.Write(ref _morseAhead, 0);
            try
            {
                IReadOnlyList<LinkStateEvent>? links = null;
                try
                {
                    links = _station.Snapshot();
                }
                catch (InvalidOperationException)
                {
                    // Called from inside a station handler, where the station refuses calls; its queues cannot be reached from here.
                }
                catch (Exception failure)
                {
                    fault ??= ExceptionDispatchInfo.Capture(failure);
                }

                if (links is not null)
                {
                    _closing = true;
                    try
                    {
                        foreach (LinkStateEvent link in links)
                        {
                            try
                            {
                                _station.Cancel(link.Address);
                            }
                            catch (Exception failure)
                            {
                                fault ??= ExceptionDispatchInfo.Capture(failure);
                            }
                        }

                        try
                        {
                            _station.Cancel(LinkAddress.Everyone);
                        }
                        catch (Exception failure)
                        {
                            fault ??= ExceptionDispatchInfo.Capture(failure);
                        }
                    }
                    finally
                    {
                        _closing = false;
                    }
                }

                // Cancel does not recall a datagram already in a built burst (handed to audio, on air, or taken back and waiting to be handed over again) and, from inside a handler, cannot run at all.
                // Everything the station has not reported is still in _outstanding, so each tag gets its one LinkClosed drop here; a tag the Cancel loop dropped was removed by the Dropped handler before its
                // subscriber ran. A throwing subscriber must not leave the rest of Dispose undone: the first fault is rethrown after the teardown below.
                KeyValuePair<HostTag, int>[] outstanding = [.. _outstanding];
                _outstanding.Clear();
                foreach ((HostTag tag, int count) in outstanding)
                {
                    for (int n = 0; n < count; n++)
                    {
                        try
                        {
                            var closed = new DroppedEvent(tag, DropReason.LinkClosed);
                            OutgoingInfo? info = PopOutgoing(tag);
                            _runLog?.Dropped(closed, AddressText(info?.Address), info?.TrafficSequence, _pttDown);
                            Dropped?.Invoke(closed);
                        }
                        catch (Exception failure)
                        {
                            fault ??= ExceptionDispatchInfo.Capture(failure);
                        }
                    }
                }
            }
            finally
            {
                _outstanding.Clear();
                _stopping = true;
                handedOver = [.. _requests.Values.Select(r => r.Cancellation).OfType<CancellationTokenSource>()];
            }
        }

        // A request still waiting in the channel must not key the radio after its host has gone. One the transmitter has taken goes on regardless.
        foreach (CancellationTokenSource cancellation in handedOver)
        {
            cancellation.Cancel();
        }

        // The channel has no way to remove a tap: the tap stays and answers nothing once disposed.
        _channel.KeyedReceiveBlock -= _keyed;
        _channel.ReceiveAudioLost -= _lost;
        _channel.KeyupEnded -= OnKeyupEnded;
        if (_workers.Length > 0)
        {
            _work.Release(_workers.Length);
        }

        foreach (Thread worker in _workers)
        {
            if (worker != Thread.CurrentThread)
            {
                worker.Join();
            }
        }

        _runLog?.FlushTransmits();
        _runLog?.Dispose();
        fault?.Throw();
    }

    private void OnModemSent(ModemSentEvent e)
    {
        if (_disposed)
        {
            return;
        }

        _runLog?.ModemSent(e, _pttDown);
        if (e.Kind == ModemSentKind.Identification)
        {
            IdentificationStarted?.Invoke(_time.GetUtcNow());
            QueueMorse();
        }

        ModemSent?.Invoke(e);
    }

    /// <summary>
    /// Notes that an identification has just gone on air and that the callsign in Morse is due as a transmission of its own, at most once per
    /// <see cref="OfdmFmStationHostOptions.MorseIdentificationInterval"/>. It is not queued while the channel is keyed: the channel keeps the transmitter keyed until the queue is
    /// empty, so a Morse queued now would ride in the identification's own keyup. It is sent on the key-up-ended event or, if that was missed, on the next unkeyed block.
    /// Runs under the lock, on the receive thread.
    /// </summary>
    private void QueueMorse()
    {
        if (_morse.Length == 0 || _morseInterval <= TimeSpan.Zero)
        {
            return;
        }

        long interval = (long)Math.Round(_morseInterval.TotalSeconds * OfdmStation.SampleRate);
        long last = Interlocked.Read(ref _lastMorseSample);
        if (last != long.MinValue && _station.SampleCount - last < interval)
        {
            return;
        }

        // The Morse is keyed time like any burst: checked here, under the lock, against the same
        // key-up bound, and its lead-in and tail count.
        if (!KeyUpAllowed(_morse.Length + KeyupOverheadSamples))
        {
            return;
        }

        Volatile.Write(ref _morseDue, 1);
        Volatile.Write(ref _morseAhead, 1);
        if (!_pttDown)
        {
            StartMorseIfDue();
        }
    }

    /// <summary>The channel has unkeyed. An identification's Morse, if one is due, goes now as a keyup of its own, by the ordinary channel access rules.</summary>
    private void OnKeyupEnded()
    {
        if (_disposed)
        {
            ReleaseMorseHold();
            return;
        }

        if (Volatile.Read(ref _morseDue) != 0)
        {
            StartMorseIfDue();
        }
    }

    /// <summary>Queues a due Morse as a keyup of its own, once. Called when the channel unkeys and on every unkeyed block, so a missed key-up-ended event cannot leave it due.</summary>
    private void StartMorseIfDue()
    {
        if (Volatile.Read(ref _morseDue) == 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _morsePending, 1, 0) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _morseDue, 0) == 0)
        {
            Volatile.Write(ref _morsePending, 0);
            return;
        }

        float[] tone;
        string text;
        lock (_gate)
        {
            tone = _morse;
            text = _morseText;
        }

        int onAir = 0;

        // Owed from here, before the channel can see the keyup, as Enqueue does for a data burst: the continuation below runs on the thread pool after the keyup has ended, and until it
        // has run the channel is idle with nothing queued, so counting from inside it would leave a window where nothing says the end signal is still to come. Every path out of the
        // continuation releases it once: Post when the Morse went on air, the plain decrement when it never did (rejected, withdrawn, or faulted before keying).
        Interlocked.Increment(ref _signalsOwed);
        Task sent = _channel.EnqueueTransmit(
            txDelay => RenderMorseAtOutput(tone, txDelay),
            rejected: _ =>
            {
                Volatile.Write(ref _morsePending, 0);
                ReleaseMorseHold();
            },
            source: this,
            started: _ =>
            {
                Volatile.Write(ref onAir, 1);
            });
        _ = sent.ContinueWith(
            finished =>
            {
                _ = finished.Exception;
                if (Volatile.Read(ref onAir) == 0)
                {
                    Volatile.Write(ref _morsePending, 0);
                    ReleaseMorseHold();
                    Interlocked.Decrement(ref _signalsOwed);
                    SignalPosted?.Invoke();
                    return;
                }

                Post(new Signal(SignalKind.MorseFinished, 0, text));
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            _signalScheduler);
    }

    private void ReleaseMorseHold() => Volatile.Write(ref _morseAhead, 0);

    private void OnReceiveBlock(ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_receiveLevel is { } level)
            {
                level.Process(samples);

                // Not skipped, withheld: the station's clock starts when the level has settled. A Skip before it has a hiss floor would keep it from ever taking one.
                if (!level.Ready)
                {
                    return;
                }
            }

            _pttDown = false;
            ApplyInbox();
            if (Volatile.Read(ref _morseDue) != 0)
            {
                StartMorseIfDue();
            }

            PollCarrier();
            _book.Heard(samples);
            HandOver();
            ReleaseDelayed();
            _runLog?.FlushTransmits();
        }
    }

    private void OnKeyedBlock(int count)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_receiveLevel is { } level)
            {
                level.NoteTransmission();
                if (!level.Ready)
                {
                    return;
                }
            }

            _pttDown = true;
            ApplyInbox();
            _book.Keyed(count);
            HandOver();
            ReleaseDelayed();
            _runLog?.FlushTransmits();
        }
    }

    // ---- the transmit handshake. Handlers run on the receive thread inside the lock, and must not call the station. ----

    private void OnTransmitRequest(TransmitRequestEvent e)
    {
        if (_disposed)
        {
            return;
        }

        _requests[e.Id] = new Outstanding(e.Samples, e.EarliestSample);
        _book.Requested(e.Id, e.EarliestSample);
    }

    private void OnWithdrawRequest(WithdrawRequestEvent e)
    {
        if (_disposed)
        {
            return;
        }

        _book.Withdrawn(e.Id);
        if (_requests.TryGetValue(e.Id, out Outstanding? request))
        {

            if (request.Cancellation is { } cancellation)
            {
                // Silent if the transmitter has the request already: it goes on air, and the station is told it started.
                cancellation.Cancel();
            }
            else
            {
                _requests.Remove(e.Id);
            }
        }
    }

    /// <summary>Hands the outstanding request to the channel once the count has reached its earliest sample, or refuses it to the station while the transmit lease excludes this host.</summary>
    private void HandOver()
    {
        // The Morse is due before anything the station asks for after the identification: holding the requests until its keyup ends keeps the two from sharing a keyup.
        if (Volatile.Read(ref _morseAhead) != 0)
        {
            return;
        }

        while (_book.DueNow(out long id))
        {
            if (!_requests.TryGetValue(id, out Outstanding? request))
            {
                _book.TakeDue(out _);
                continue;
            }

            // The duty limit is the audio layer's (design goals 24 and the plan's open note): a burst that would take this station over half of the last ten
            // minutes, or one longer than the key-up bound, is refused back to the station the way the transmit lease is, so it re-offers by its own rules. Nothing
            // is left parked in the channel.
            int keyUp = request.SamplesLength + KeyupOverheadSamples;
            if (!KeyUpAllowed(keyUp))
            {
                _book.TakeDue(out id);
                _requests.Remove(id);
                _station.TransmitRefused(id);
                continue;
            }

            _book.TakeDue(out id);

            if (!_channel.TransmitLease.Admits(this))
            {
                // Refused here, so the station keeps offering by its own rules and no queue builds up in the channel; the lease is nobody's news.
                _requests.Remove(id);
                _station.TransmitRefused(id);
                continue;
            }

            Enqueue(id, request);
        }
    }

    private int LeadInSamples => (int)Math.Round(Math.Clamp(_leadInMilliseconds, 0, MaxLeadMilliseconds) / 1000.0 * _channel.SampleRate);

    /// <summary>The lead-in and the channel's tail, samples: both are keyed time and count towards the key-up bound and the duty.</summary>
    private int KeyupOverheadSamples =>
        LeadInSamples + (int)Math.Round(_channel.Csma.TxTailMilliseconds / 1000.0 * _channel.SampleRate);

    /// <summary>
    /// Whether a key-up may start now: it must fit the key-up bound, which includes the host's
    /// lead-in and the channel's tail. One line when the bound refuses, one when sending resumes.
    /// </summary>
    private bool KeyUpAllowed(int samples)
    {
        if (samples > _maxKeyUpSeconds * _channel.SampleRate)
        {
            if (!_keyUpRefusing)
            {
                _keyUpRefusing = true;
                Notice?.Invoke(
                    $"transmit duty limit: burst refused, over the {_maxKeyUpSeconds:0.##} s key-up bound");
            }

            return false;
        }

        if (_keyUpRefusing)
        {
            _keyUpRefusing = false;
            Notice?.Invoke("transmit duty limit: clear, sending again");
        }

        return true;
    }

    // Apart from HandOver so that the closures are made only when a request really goes: a closure over a variable of the loop's scope is allocated each time the scope is entered, and this runs on every block.
    private void Enqueue(long id, Outstanding request)
    {
        request.Cancellation = new CancellationTokenSource();
        Interlocked.Increment(ref _signalsOwed);
        Task sent = _channel.EnqueueTransmit(
            _ => request.Render(_leadInMilliseconds, _channel.SampleRate, _burstGain),
            rejected: _ => _inbox.Enqueue(new Signal(SignalKind.Refused, id)),
            ownsChannelTiming: true,
            source: this,
            withdraw: request.Cancellation.Token,
            started: _ => _inbox.Enqueue(new Signal(SignalKind.OnAir, id)));
        _ = sent.ContinueWith(
            finished =>
            {
                _ = finished.Exception;
                Post(new Signal(SignalKind.Finished, id));
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            _signalScheduler);
    }

    /// <summary>Posts the signal that a transmission handed to the channel is over: its last word, so it is no longer owed.</summary>
    private void Post(Signal signal)
    {
        _inbox.Enqueue(signal);
        Interlocked.Decrement(ref _signalsOwed);
        SignalPosted?.Invoke();
    }

    /// <summary>What the transmitter's thread left since the last block, in the order it happened.</summary>
    private void ApplyInbox()
    {
        while (_inbox.TryDequeue(out Signal signal))
        {
            switch (signal.Kind)
            {
                case SignalKind.OnAir:
                    if (_requests.TryGetValue(signal.Id, out Outstanding? onAir))
                    {
                        onAir.OnAir = true;
                    }

                    _book.OnAir(signal.Id, onAir?.Earliest ?? 0);
                    break;
                case SignalKind.Refused:
                    if (_book.Refused(signal.Id))
                    {
                        if (_channel.ReceiveOnlyReason is { } reason && !_noticed)
                        {
                            _noticed = true;
                            Notice?.Invoke(reason);
                        }

                        _station.TransmitRefused(signal.Id);
                    }

                    break;
                case SignalKind.MorseFinished:
                    Volatile.Write(ref _morsePending, 0);
                    ReleaseMorseHold();
                    Interlocked.Exchange(ref _lastMorseSample, _station.SampleCount);
                    MorseIdentSent?.Invoke(signal.Text);
                    break;
                default:
                    _book.Finished(signal.Id);
                    if (_requests.Remove(signal.Id, out Outstanding? done))
                    {
                        done.Cancellation?.Dispose();
                    }

                    break;
            }
        }
    }

    /// <summary>Tells the station what the radio's own carrier indication says, when it changes. Never for anything but a source that reads the radio.</summary>
    private void PollCarrier()
    {
        if (_radio is null)
        {
            return;
        }

        bool? now = _radio.Busy;
        if (now == _indicated)
        {
            return;
        }

        _indicated = now;
        _station.SetExternalBusy(now);
        _afterExternalBusy?.Invoke(now);
    }

    /// <summary>A test's hook: gives the station a carrier indication from outside the audio and the radio, as a second station keyed on the same channel would (<see cref="PollCarrier"/> does the same for a radio).</summary>
    internal void IndicateCarrierForTests(bool? busy)
    {
        lock (_gate)
        {
            if (_disposed || busy == _indicated)
            {
                return;
            }

            _indicated = busy;
            _station.SetExternalBusy(busy);
            _afterExternalBusy?.Invoke(busy);
        }
    }

    private enum SignalKind
    {
        OnAir,
        Refused,
        Finished,
        MorseFinished,
    }

    private readonly record struct Signal(SignalKind Kind, long Id, string Text = "");

    private sealed class Outstanding(ReadOnlyMemory<float> samples, long earliest)
    {
        public long Earliest { get; } = earliest;

        /// <summary>The station's rendered samples, before the host's lead-in.</summary>
        public int SamplesLength { get; } = samples.Length;

        /// <summary>Set when the request is handed to the channel.</summary>
        public CancellationTokenSource? Cancellation { get; set; }

        /// <summary>True once the transmitter has started it.</summary>
        public bool OnAir { get; set; }

        /// <summary>
        /// The host's lead-in as silence, then a copy of the station's samples scaled by <paramref name="burstGain"/>. The identification is the whole transmission: its Morse, if licence policy
        /// asks for one, is a separate key-up.
        /// Runs on the transmitter's thread; the station keeps the samples until it is told the transmission ended.
        /// </summary>
        public float[] Render(int leadInMilliseconds, int sampleRate, float burstGain)
        {
            int lead = (int)Math.Round(Math.Clamp(leadInMilliseconds, 0, MaxLeadMilliseconds) / 1000.0 * sampleRate);
            var audio = new float[lead + samples.Length];
            Span<float> burst = audio.AsSpan(lead, samples.Length);
            samples.Span.CopyTo(burst);
            if (burstGain != 1f)
            {
                for (int i = 0; i < burst.Length; i++)
                {
                    burst[i] *= burstGain;
                }
            }

            return audio;
        }
    }

    private void OnReceiveAudioLost() => Interlocked.Increment(ref _audioLost);

    private void OnReceived(ReceivedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        _decoded?.Invoke(e);
        int delay = _decodeDelaySource?.Invoke() ?? _decodeDelaySamples;
        if (delay <= 0)
        {
            RaiseReceived(e);
            return;
        }

        _delayed.Enqueue(new DelayedEvent(_station.SampleCount + delay, e with { Datagram = e.Datagram.ToArray() }, null));
    }

    private void RaiseReceived(ReceivedEvent e)
    {
        if (_runLog is not null)
        {
            uint? sequence = e.Protocol == TrafficDatagram.Protocol && TrafficDatagram.TryRead(e.Datagram.Span, out uint value, out _) ? value : null;
            _runLog.ReceivedDatagram(e, sequence);
        }

        Received?.Invoke(e);
    }

    private void OnBurstFinished(BurstFinishedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        int delay = _decodeDelaySource?.Invoke() ?? _decodeDelaySamples;
        if (delay <= 0)
        {
            RaiseBurstFinished(e);
            return;
        }

        _delayed.Enqueue(new DelayedEvent(_station.SampleCount + delay, null, e));
    }

    private void RaiseBurstFinished(BurstFinishedEvent e)
    {
        _runLog?.BurstFinished(e, _pttDown, AddressText(e.From));
        BurstFinished?.Invoke(e);
    }

    /// <summary>Raises the datagrams and closes whose modelled decode has finished, in the order they were queued.</summary>
    private void ReleaseDelayed()
    {
        while (_delayed.Count > 0 && _delayed.Peek().Due <= _station.SampleCount)
        {
            DelayedEvent e = _delayed.Dequeue();
            if (e.Received is { } received)
            {
                RaiseReceived(received);
            }
            else if (e.Finished is { } finished)
            {
                RaiseBurstFinished(finished);
            }
        }
    }

    private readonly record struct DelayedEvent(long Due, ReceivedEvent? Received, BurstFinishedEvent? Finished);

    private void RunWorker()
    {
        while (true)
        {
            _work.Wait();
            while (!_stopping && _station.HasWork)
            {
                _beforeJob?.Invoke();
                if (!_station.RunOne())
                {
                    break;
                }
            }

            if (_stopping)
            {
                return;
            }
        }
    }

    private sealed class StationInput(OfdmStation station) : IStationClockInput
    {
        public void Push(ReadOnlySpan<float> samples) => station.Push(samples);

        public void Skip(int count) => station.Skip(count);

        public void TransmitStarted(long id, long sampleIndex) => station.TransmitStarted(id, sampleIndex);

        public void TransmitEnded(long id, long sampleIndex) => station.TransmitEnded(id, sampleIndex);
    }
}
