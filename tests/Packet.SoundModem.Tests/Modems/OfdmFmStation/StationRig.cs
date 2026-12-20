using M0LTE.OfdmFm;
using M0LTE.Radio.Audio;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Channel;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

/// <summary>A radio carrier source a test drives. Null: does not know.</summary>
internal sealed class FakeRadio : IChannelBusySource
{
    private volatile int _state = -1;

    public bool? Busy => _state switch { 0 => false, 1 => true, _ => null };

    public void Set(bool? busy) => _state = busy is null ? -1 : busy.Value ? 1 : 0;
}

/// <summary>Something besides a rig that a pump waits for: it is at rest or it is not, and its signal says when that may have changed (taken before the look).</summary>
internal sealed record RestSource(Func<bool> AtRest, Func<Task> Changed);

/// <summary>One keyup as the sound card and the PTT saw it, and the receive count at each edge.</summary>
internal sealed record Keyup(long StartCount, long EndCount, float[] Audio);

/// <summary>
/// A sound card and PTT whose every sample written is also, at once and on the same thread, a keyed receive block on its own channel, as the capture loop would deliver them while the radio is keyed,
/// and the audio the far end hears. So the receive side advances exactly as the transmitter plays, with no clock and no waiting: the test feeds quiet blocks, and while a keyup is running it feeds none.
/// </summary>
internal sealed class StationAir(SoundModemChannel channel, VirtualAir.Clock clock, Func<long> count) : IAudioOutput, IPttControl
{
    public const int Block = 960;

    private static readonly float[] Silence = new float[Block];

    /// <summary>How many radios are keyed on each timeline.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Lock, System.Runtime.CompilerServices.StrongBox<int>> KeyedOn = new();

    private readonly Lock _gate = new();
    private readonly List<Keyup> _keyups = [];
    private List<float> _audio = [];
    private long _startCount;
    private int _keys;
    private int _failKeys;
    private int _failAttempt;
    private volatile bool _keyed;
    private volatile bool _overlapped;
    private volatile bool _collided;
    private int _overlaps;
    private long _keyedSamples;
    private long _lastKeyupSamples;

    /// <summary>Where a block of what this radio radiates goes (the far station's receiver). Null: nowhere. Set before the first keyup.</summary>
    public Action<ReadOnlySpan<float>>? Radiated { get; set; }

    /// <summary>Held for the whole of every write, so that two radios in one test cannot play at once: there is one timeline.</summary>
    public Lock Timeline { get; set; } = new();

    /// <summary>True: the capture loop delivers a keyed block as soon as the PTT is down, before any audio is written (as it does on a real card, where blocks are never late).</summary>
    public bool BlockAtKey { get; set; }

    /// <summary>Called on the transmitter's thread when the PTT goes down, before anything else.</summary>
    public Action? OnKey { get; set; }

    /// <summary>Called on the transmitter's thread when the PTT goes up, before the keyup is recorded.</summary>
    public Action? OnUnkey { get; set; }

    public int SampleRate => channel.SampleRate;

    /// <summary>True from key to unkey.</summary>
    public bool Keyed => _keyed;

    /// <summary>
    /// True once this radio keyed while another on its timeline was keyed. The two transmitters' writes then take turns on <see cref="Timeline"/> in whatever order the threads reach it, so the audio
    /// each channel hears is the thread scheduler's choice and the run cannot be reproduced. <see cref="StationRig.PumpAsync(Func{bool}, string, StationRig[])"/> fails on it rather than carry on.
    /// </summary>
    public bool Overlapped => _overlapped;

    /// <summary>
    /// True: a key-up that starts while another radio is keyed is counted in <see cref="Overlaps"/> and does not set <see cref="Overlapped"/>, so a pump does not fail on it. Whoever sets it models what the overlap does
    /// (<see cref="Collided"/> is theirs to set from <see cref="OnKeyed"/>).
    /// </summary>
    public bool AllowOverlap { get; set; }

    /// <summary>Set by whoever models collisions, from <see cref="OnKeyed"/>: the burst now being sent overlapped another and is lost to every receiver. Cleared at each key-up.</summary>
    public bool Collided { get => _collided; set => _collided = value; }

    /// <summary>Called on the transmitter's thread once the PTT is down, after the overlap with another radio has been noted and <see cref="OnKey"/> has run.</summary>
    public Action? OnKeyed { get; set; }

    /// <summary>How many times this radio keyed while another on its timeline was keyed: the collisions it caused.</summary>
    public int Overlaps => Volatile.Read(ref _overlaps);

    /// <summary>
    /// The length in samples of the burst this radio is sending, or of the last it sent once it has unkeyed. A far receiver decodes a burst at the end of its audio, which can be the block after the keyup ended.
    /// Read without the host's lock, so a receiver may ask it from inside its own.
    /// </summary>
    public long KeyedSamples => _keyed ? Volatile.Read(ref _keyedSamples) : Volatile.Read(ref _lastKeyupSamples);

    /// <summary>How many times the PTT was taken down, counting the ones that threw.</summary>
    public int KeyAttempts => Volatile.Read(ref _keys);

    /// <summary>Makes the next <paramref name="times"/> key-ups throw.</summary>
    public void FailNextKeys(int times) => Volatile.Write(ref _failKeys, times);

    /// <summary>Makes the key-up with this number (1 is the first the radio is asked for, counting the ones that threw) throw. Deterministic where the order of keyups is.</summary>
    public void FailKeyAttempt(int attempt) => Volatile.Write(ref _failAttempt, attempt);

    /// <summary>Every completed keyup, in order.</summary>
    public IReadOnlyList<Keyup> Keyups
    {
        get
        {
            lock (_gate)
            {
                return [.. _keyups];
            }
        }
    }

    public void Key()
    {
        int attempt = Interlocked.Increment(ref _keys);
        if (attempt == Volatile.Read(ref _failAttempt))
        {
            throw new InvalidOperationException("the PTT did not key");
        }

        if (Volatile.Read(ref _failKeys) > 0)
        {
            Interlocked.Decrement(ref _failKeys);
            throw new InvalidOperationException("the PTT did not key");
        }

        _startCount = count();
        _audio = [];
        Volatile.Write(ref _keyedSamples, 0);
        _collided = false;
        _keyed = true;
        if (Interlocked.Increment(ref KeyedOn.GetValue(Timeline, _ => new()).Value) > 1)
        {
            _overlapped |= !AllowOverlap;
            Interlocked.Increment(ref _overlaps);
        }

        OnKey?.Invoke();
        OnKeyed?.Invoke();
        if (BlockAtKey)
        {
            channel.ProcessReceive(Silence);
            Radiated?.Invoke(Silence);
        }
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        lock (Timeline)
        {
            _audio.AddRange(samples.ToArray());
            Volatile.Write(ref _keyedSamples, _audio.Count);
            clock.Elapse(TimeSpan.FromTicks(samples.Length * TimeSpan.TicksPerSecond / SampleRate));
            for (int at = 0; at < samples.Length; at += Block)
            {
                ReadOnlySpan<float> chunk = samples.Slice(at, Math.Min(Block, samples.Length - at));
                channel.ProcessReceive(Silence.AsSpan(0, chunk.Length));
                Radiated?.Invoke(chunk);
            }
        }
    }

    public void Drain()
    {
    }

    public void Unkey()
    {
        OnUnkey?.Invoke();
        lock (_gate)
        {
            _keyups.Add(new Keyup(_startCount, count(), [.. _audio]));
        }

        Interlocked.Decrement(ref KeyedOn.GetValue(Timeline, _ => new()).Value);
        Volatile.Write(ref _lastKeyupSamples, Volatile.Read(ref _keyedSamples));
        _keyed = false;
    }
}

/// <summary>
/// One station on a real <see cref="SoundModemChannel"/> with a virtual clock, its transmitter, a <see cref="StationAir"/> for a sound card and everything the host raised, recorded.
/// The test is the capture loop: it feeds quiet blocks with <see cref="Pump"/> and waits for the keyup that is running (a keyup is the transmitter's thread feeding the keyed blocks, and two threads must not feed one channel).
/// </summary>
internal sealed class StationRig : IAsyncDisposable
{
    private static readonly float[] Quiet = new float[StationAir.Block];
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Task? _transmitter;
    private TaskCompletionSource _keyupEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="cold">True: the station has no record of ever identifying, so its first transmission is preceded by its identification. False (the default): it identified at the start of the run, so the tests that are about something else are not preceded by one.</param>
    /// <param name="startAt">How far into its life the rig's clock starts, so that a second run can begin after a first.</param>
    /// <param name="identifiedAt">The time of its last identification, as a program would have read it from its note. Overrides the other two.</param>
    /// <param name="identifiedAgo">When it last identified, before the start of the run (negative: in the future). Overrides <paramref name="cold"/>.</param>
    public StationRig(
        bool blockAtKey = false, Packet.SoundModem.CarrierSense.IChannelBusySource? radio = null, bool audioFallback = false, int subChannel = 0, int seed = 1, int txDelayMilliseconds = 100, int txTailMilliseconds = 20,
        int leadInMilliseconds = 0,
        Action<bool?>? afterExternalBusy = null, Func<IStationClockInput, IStationClockInput>? clockInput = null, OfdmFmStationHostOptions? morse = null,
        TaskScheduler? signalScheduler = null, bool cold = false, TimeSpan? identifiedAgo = null, TimeSpan? startAt = null, DateTimeOffset? identifiedAt = null,
        double burstLevelDb = 0, double? occupiedBandwidthKhz = null, TimeSpan? identificationInterval = null, TimeSpan? morseInterval = null, TimeSpan? morseAgo = null,
        double? maxKeyUpSeconds = null, int decodeDelaySamples = 0, Func<int>? decodeDelaySource = null, Action<ReceivedEvent>? decoded = null, int channelSeed = 3,
        string? runLogFile = null)
    {
        Clock = new VirtualAir.Clock();
        if (startAt is { } later)
        {
            Clock.Elapse(later);
        }

        Channel = new SoundModemChannel(48000, Clock, randomSeed: channelSeed, channelBusySource: radio, audioFallback: audioFallback);
        Channel.Csma.Persistence = 255;
        Channel.Csma.TxDelayMilliseconds = txDelayMilliseconds;
        Channel.Csma.TxTailMilliseconds = txTailMilliseconds;
        Host = new OfdmFmStationHost(Channel, new Random(seed), new OfdmFmStationHostOptions { RunJobsInline = true, SubChannel = subChannel, LeadInMilliseconds = leadInMilliseconds, AfterExternalBusy = afterExternalBusy, ClockInputWrapper = clockInput, MorseToneHz = morse?.MorseToneHz ?? 1500, MorseWordsPerMinute = morse?.MorseWordsPerMinute ?? 20, MorseAmplitude = morse?.MorseAmplitude ?? 0.8, BurstLevelDb = burstLevelDb, SignalScheduler = signalScheduler, TimeProvider = Clock, LastIdentification = identifiedAt ?? (identifiedAgo is { } ago ? Clock.GetUtcNow() - ago : cold ? null : Clock.GetUtcNow()), OccupiedBandwidthKhz = occupiedBandwidthKhz, IdentificationInterval = identificationInterval ?? OfdmFmStationHostOptions.DefaultIdentificationInterval, MorseIdentificationInterval = morseInterval ?? OfdmFmStationHostOptions.DefaultMorseIdentificationInterval, LastMorseIdentification = morseAgo is { } m ? Clock.GetUtcNow() - m : null, MaxKeyUpSecondsOverride = maxKeyUpSeconds, DecodeDelaySamples = decodeDelaySamples, DecodeDelaySource = decodeDelaySource, Decoded = decoded, RunLogFile = runLogFile });
        Air = new StationAir(Channel, Clock, () => Host.SampleCount) { BlockAtKey = blockAtKey };
        Channel.KeyupEnded += KeyupEnded;
        Channel.TransmitRejected += (_, _, _) => KeyupEnded();
        Host.SignalPosted += KeyupEnded;
        Host.StationForTests.TransmitRequest += e =>
        {
            lock (_gate)
            {
                _requests.Add((e.Id, e.Samples.ToArray()));
                if (e.Identification)
                {
                    _identificationRequests.Add(e.Samples.ToArray());
                }
            }
        };
        Host.StationForTests.WithdrawRequest += e =>
        {
            lock (_gate)
            {
                _withdrawn.Add(e.Id);
            }
        };
        Host.Transmitted += e =>
        {
            lock (_gate)
            {
                _transmitted.Add(e);
            }
        };
        Host.Received += e =>
        {
            lock (_gate)
            {
                _received.Add((e.Datagram.ToArray(), e.From?.Key ?? 0, e.Addressing));
            }
        };
        Host.ChannelBusy += e => Volatile.Write(ref _busy, e.Busy ? 1 : 0);
        Host.Receiving += e =>
        {
            Interlocked.Increment(ref _openBrackets);
            lock (_gate)
            {
                _receiving.Add(e);
            }
        };
        Host.BurstFinished += e =>
        {
            Interlocked.Decrement(ref _openBrackets);
            lock (_gate)
            {
                _finished.Add(e);
            }
        };
        Host.ModemSent += e =>
        {
            lock (_gate)
            {
                _modemSent.Add(e);
            }
        };
        Host.Identified += e =>
        {
            lock (_gate)
            {
                _identified.Add(e);
            }
        };
        Host.MorseIdentSent += text =>
        {
            lock (_gate)
            {
                _morseSent.Add(text);
            }
        };
        Host.Notice += line =>
        {
            lock (_gate)
            {
                _notices.Add(line);
            }
        };
    }

    private readonly List<(long Id, float[] Samples)> _requests = [];
    private readonly List<float[]> _identificationRequests = [];
    private readonly List<long> _withdrawn = [];
    private readonly List<TransmittedEvent> _transmitted = [];
    private readonly List<(byte[] Datagram, uint FromKey, Addressing Addressing)> _received = [];
    private readonly List<ReceivingEvent> _receiving = [];
    private readonly List<BurstFinishedEvent> _finished = [];
    private int _openBrackets;
    private int _busy;
    private readonly List<string> _notices = [];
    private readonly List<ModemSentEvent> _modemSent = [];
    private readonly List<IdentifiedEvent> _identified = [];
    private readonly List<string> _morseSent = [];

    /// <summary>The Morse of a callsign at the default tone, speed and level, as the host renders it.</summary>
    public static float[] ExpectedMorse(string callsign = "G4ABC") => Packet.SoundModem.Ident.MorseGenerator.Real(callsign, 1500, 0.8, 20, 48000);

    /// <summary>
    /// True if the keyup carries a burst the station flagged as its identification. There is no Morse in it: an audible Morse is a separate keyup, and the signature of that is read where the test cares.
    /// </summary>
    public static bool IsIdentification(Keyup keyup, StationRig rig) =>
        rig.IdentificationRequests.Any(burst => keyup.Audio.AsSpan().IndexOf(burst) >= 0);

    /// <summary>The bursts the station flagged as its identification, in the order it asked for them.</summary>
    public float[][] IdentificationRequests { get { lock (_gate) { return [.. _identificationRequests]; } } }

    public VirtualAir.Clock Clock { get; }

    public SoundModemChannel Channel { get; }

    public OfdmFmStationHost Host { get; }

    public StationAir Air { get; }

    /// <summary>False: do not wait for the transmitter between blocks (it is not running, or the channel reads busy for another reason).</summary>
    public bool WaitForTransmitter { get; set; } = true;

    public (long Id, float[] Samples)[] Requests { get { lock (_gate) { return [.. _requests]; } } }

    public long[] Withdrawn { get { lock (_gate) { return [.. _withdrawn]; } } }

    public TransmittedEvent[] Transmitted { get { lock (_gate) { return [.. _transmitted]; } } }

    public (byte[] Datagram, uint FromKey, Addressing Addressing)[] Received { get { lock (_gate) { return [.. _received]; } } }

    /// <summary>True while a burst from another station has been read and not yet finished (or its modelled decode not yet handed up).</summary>
    public bool BracketOpen => Volatile.Read(ref _openBrackets) > 0;

    /// <summary>The station's channel-busy state, as the host last raised it.</summary>
    public bool Busy => Volatile.Read(ref _busy) != 0;

    /// <summary>The headers read, in order.</summary>
    public ReceivingEvent[] Receiving { get { lock (_gate) { return [.. _receiving]; } } }

    /// <summary>The brackets closed, in order.</summary>
    public BurstFinishedEvent[] BurstFinished { get { lock (_gate) { return [.. _finished]; } } }

    public ModemSentEvent[] ModemSent { get { lock (_gate) { return [.. _modemSent]; } } }

    public IdentifiedEvent[] Identified { get { lock (_gate) { return [.. _identified]; } } }

    public string[] MorseSent { get { lock (_gate) { return [.. _morseSent]; } } }

    public string[] Notices { get { lock (_gate) { return [.. _notices]; } } }

    /// <summary>Starts the channel's transmitter on a thread of its own.</summary>
    public void StartTransmitter() => _transmitter = Task.Run(() => Channel.RunTransmitterAsync(Air, Air, _stop.Token));

    /// <summary>Stops the transmitter, as a program does when its command returns: nothing queued after this goes on air, and the rig no longer waits for it. Safe from any thread.</summary>
    public void StopTransmitter()
    {
        WaitForTransmitter = false;
        _stop.Cancel();
    }

    /// <summary>
    /// Completes the signal the next <see cref="IdleAsync"/> look is waiting on: a keyup has ended, a queued frame has been turned away, or the host has posted the signal that one of its transmissions is over,
    /// which are the ways the queue, the keyed state and the host's owed signals change without the test doing it.
    /// </summary>
    private void KeyupEnded()
    {
        TaskCompletionSource ended;
        lock (_gate)
        {
            ended = _keyupEnded;
            _keyupEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        ended.TrySetResult();
    }

    /// <summary>A test whose radio source changed outside the rig's own keyups (a carrier indication driven by another rig) wakes the pump's wait after changing it.</summary>
    internal void NoteRadioChanged() => KeyupEnded();

    /// <summary>
    /// Waits until the station is at rest: no keyup is queued or running, and the host has every signal its transmissions owe it. A keyup is the transmitter's thread feeding this channel; the caller
    /// must not feed it meanwhile. A finished transmission's signal is posted from a thread-pool continuation after the keyup has ended, and it decides what the host does at the next block (its Morse
    /// ident waits for it, and its identification burst for the Morse ident's), so a block fed before it lands puts that decision wherever the pool happened to be, which is not a reproducible run.
    /// Woken by the channel's own end-of-keyup signal (<see cref="SoundModemChannel.KeyupEnded"/>, raised after receive has reopened) and the host's <see cref="OfdmFmStationHost.SignalPosted"/>, never by looking again after a pause.
    /// </summary>
    public async Task IdleAsync()
    {
        while (WaitForTransmitter)
        {
            Task changed = Changed();
            if (AtRest)
            {
                return;
            }

            await Eventually.SignalAsync(changed, "the keyup to finish and the host to have its signals");
        }
    }

    /// <summary>The signal for the next change. Taken before the state is read, so a change in between is not lost: it completes this one.</summary>
    private Task Changed()
    {
        lock (_gate)
        {
            return _keyupEnded.Task;
        }
    }

    /// <summary>Nothing queued, nothing keyed, nothing owed by the host. Read after <see cref="Changed"/>.</summary>
    private bool AtRest => !WaitForTransmitter || (!Channel.TransmitQueued && !Channel.ChannelBusy && !Host.SignalsOwed);

    /// <summary>
    /// Waits until every rig is at rest at once. One pass waiting on each in turn is not enough: while it waits out one rig's keyup, that keyup radiates into the others, and one of those can queue a keyup
    /// of its own after it was looked at. So a rig found busy is waited for and the look starts again from the first, and the wait ends only on a pass that found every rig at rest.
    /// </summary>
    private static async Task AllAtRestAsync(StationRig[] rigs, IReadOnlyList<RestSource>? others = null)
    {
        others ??= [];
        while (true)
        {
            // Every signal is taken before any state is looked at, so a change between the two is not lost.
            Task[] changed = [.. rigs.Select(r => r.Changed()), .. others.Select(o => o.Changed())];
            int busy = Array.FindIndex(rigs, r => !r.AtRest);
            if (busy < 0)
            {
                busy = rigs.Length + others.ToList().FindIndex(o => !o.AtRest());
                if (busy < rigs.Length)
                {
                    return;
                }
            }

            await Eventually.SignalAsync(changed[busy], "every rig's keyup to finish, its host to have its signals and everything else to be at rest");
        }
    }

    /// <summary>
    /// The pump with something more than the rigs to wait for: before <paramref name="until"/> is looked at and after each block fed, every rig and every <paramref name="others"/> is at rest at once.
    /// <paramref name="until"/> is where a test moves a clock of its own: it runs only when nothing is in hand anywhere.
    /// </summary>
    public static async Task PumpAsync(IReadOnlyList<RestSource> others, Func<bool> until, string because, params StationRig[] rigs)
    {
        const int GiveUpBlocks = 10 * 60 * 50;
        for (int i = 0; i < GiveUpBlocks; i++)
        {
            await AllAtRestAsync(rigs, others);
            if (until())
            {
                return;
            }

            foreach (StationRig rig in rigs)
            {
                rig.Channel.ProcessReceive(Quiet);
                await AllAtRestAsync(rigs, others);
                if (rigs.Any(r => r.Air.Overlapped))
                {
                    throw new InvalidOperationException(
                        "two radios on one timeline were keyed at once: the order of their writes is the thread scheduler's, so this run is not reproducible");
                }
            }
        }

        throw new TimeoutException($"ten minutes of audio were fed and this never happened: {because}");
    }

    /// <summary>Feeds <paramref name="blocks"/> quiet blocks, waiting out any keyup in between. For a rig on its own: where rigs radiate into each other use <see cref="PumpAsync(Func{bool}, string, StationRig[])"/>.</summary>
    public async Task FeedAsync(int blocks)
    {
        for (int i = 0; i < blocks; i++)
        {
            await IdleAsync();
            Channel.ProcessReceive(Quiet);
        }
    }

    /// <summary>
    /// Feeds quiet blocks while nothing is queued or keyed, until <paramref name="until"/> completes, and does not wait for the host's owed signals as <see cref="IdleAsync"/> does. For a test that holds
    /// a signal back on purpose. A keyup in progress is waited out by the channel's own end-of-keyup signal.
    /// </summary>
    public async Task FeedUntilAsync(Task until, string because)
    {
        const int GiveUpBlocks = 10 * 60 * 50;
        for (int i = 0; i < GiveUpBlocks && !until.IsCompleted; i++)
        {
            Task changed = Changed();
            if (Channel.TransmitQueued || Channel.ChannelBusy)
            {
                await Eventually.SignalAsync(Task.WhenAny(changed, until), because);
                continue;
            }

            Channel.ProcessReceive(Quiet);
        }

        await Eventually.SignalAsync(until, because);
    }

    /// <summary>Feeds quiet blocks, waiting out any keyup in between, until the station's own count reaches <paramref name="count"/>. It ends because every block moves the count; no outcome depends on how long it took.</summary>
    public async Task FeedToCountAsync(long count)
    {
        while (Host.SampleCount < count)
        {
            await IdleAsync();
            Channel.ProcessReceive(Quiet);
        }
    }

    /// <summary>
    /// Feeds quiet blocks to every rig in turn until <paramref name="until"/> holds. With more than one rig, after each block fed to any of them the pump waits until every rig is at rest at once: a block can make a station queue a keyup,
    /// whose thread then radiates into the other rigs' channels, and feeding one of those meanwhile would put two threads in one channel's receive path (<c>StationRigPumpTests</c> builds that case and the case of a host signal still to land).
    /// With one rig the keyup is waited out before each block instead, so a test can stop on a keyup being queued. The block count is a limit that turns "never" into a failure, ten minutes of audio; no outcome depends on it.
    /// </summary>
    public static async Task PumpAsync(Func<bool> until, string because, params StationRig[] rigs)
    {
        const int GiveUpBlocks = 10 * 60 * 50;
        for (int i = 0; i < GiveUpBlocks && !until(); i++)
        {
            if (rigs.Length == 1)
            {
                await rigs[0].IdleAsync();
                rigs[0].Channel.ProcessReceive(Quiet);
                continue;
            }

            foreach (StationRig rig in rigs)
            {
                rig.Channel.ProcessReceive(Quiet);
                await AllAtRestAsync(rigs);
                if (rigs.Any(r => r.Air.Overlapped))
                {
                    throw new InvalidOperationException(
                        "two radios on one timeline were keyed at once: the order of their writes is the thread scheduler's, so this run is not reproducible");
                }
            }
        }

        if (!until())
        {
            throw new TimeoutException($"ten minutes of audio were fed and this never happened: {because}");
        }
    }

    public Task PumpAsync(Func<bool> until, string because) => PumpAsync(until, because, this);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await (_transmitter ?? Task.CompletedTask);
        }
        catch (OperationCanceledException)
        {
        }

        Host.Dispose();
        _stop.Dispose();
    }
}
