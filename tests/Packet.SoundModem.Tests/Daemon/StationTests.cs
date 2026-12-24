using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Modems;

// The daemon's Station type and the library's Packet.SoundModem.Station NAMESPACE (the
// frequency-matching policy and friends) share a name, and from inside Packet.SoundModem.Tests
// the enclosing Packet.SoundModem is searched before this file's using directives are - so the
// bare name would find the namespace. The alias says which of the two is meant, once.
using DaemonStation = Packet.SoundModem.Daemon.Station;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>
/// One station: an audio input, the channel its samples feed, the watches that decide the feed
/// has died, and the loop that turns between them. Carved out of the daemon's top-level
/// statements so a process can hold more than one of it. What is pinned here is what the live
/// stations depend on staying exactly as it was, plus the one thing that did change: a station
/// reports a fault and never ends the process itself.
/// </summary>
public class StationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pdnsm-station").FullName;
    private readonly List<string> _out = [];
    private readonly SignalledList<string> _errors = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>An input the test drives: it hands out the reads the test feeds it, each one a
    /// block of one level or nothing at all, and counts how many it has served. When it has none
    /// left <c>Read</c> blocks, as a real input with nothing to say does, until the test feeds
    /// more or closes it, so no thread runs hot and no read happens that the test did not ask for.
    /// </summary>
    private sealed class TestInput(int sampleRate, float level, bool deliver = true) : IAudioInput
    {
        private readonly SemaphoreSlim _feed = new(0);
        private volatile bool _closed;
        private readonly SignalledCounter _reads = new();

        public int SampleRate { get; } = sampleRate;

        public int Reads => (int)_reads.Value;

        /// <summary>Waits, without polling, until the loop has been served this many reads.</summary>
        public Task WhenReadsAsync(int count, string what) => _reads.WhenAsync(r => r >= count, what);

        /// <summary>The USB-card-unplugged family: <c>Read</c> throws instead of returning.</summary>
        public Exception? Death { get; set; }

        /// <summary>Lets the loop make this many more reads.</summary>
        public void Feed(int reads) => _feed.Release(reads);

        /// <summary>Lets a blocked read go and makes every later one return at once with nothing,
        /// for the loop to leave on: call it after cancelling the station.</summary>
        public void Close()
        {
            _closed = true;
            _feed.Release(int.MaxValue / 2);
        }

        public int Read(Span<float> buffer)
        {
            _feed.Wait();
            if (_closed)
            {
                return 0;
            }

            _reads.Increment();
            if (Death is Exception death)
            {
                throw death;
            }

            if (!deliver)
            {
                return 0;
            }

            buffer.Fill(level);
            return buffer.Length;
        }
    }

    /// <summary>The ALSA stall: a card that stops producing period interrupts leaves
    /// <c>Read</c> blocked for ever, so cancellation never reaches the loop and the orderly
    /// shutdown cannot run. The one case a station is entitled to call itself stalled.</summary>
    private sealed class WedgedInput(int sampleRate) : IAudioInput, IDisposable
    {
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly ManualResetEventSlim _release = new(false);

        public int SampleRate { get; } = sampleRate;

        public void WaitUntilWedged() =>
            _entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the loop should be in Read");

        public void Release() => _release.Set();

        public int Read(Span<float> buffer)
        {
            _entered.Set();
            _release.Wait();
            return 0;
        }

        public void Dispose()
        {
            _release.Set();
            _entered.Dispose();
            _release.Dispose();
        }
    }

    /// <summary>An input that plays one recording out at the loop's block size and then waits,
    /// as a real input with nothing more to say does, until it is closed, so a station can be
    /// driven with real modulated audio.</summary>
    private sealed class RecordingInput(int sampleRate, float[] audio) : IAudioInput
    {
        private readonly ManualResetEventSlim _closed = new();
        private int _position;

        public int SampleRate { get; } = sampleRate;

        /// <summary>Lets a blocked read go; call it after cancelling the station.</summary>
        public void Close() => _closed.Set();

        public int Read(Span<float> buffer)
        {
            if (_position >= audio.Length)
            {
                _closed.Wait();
                return 0;
            }

            buffer.Clear();
            int taken = Math.Min(buffer.Length, audio.Length - _position);
            audio.AsSpan(_position, taken).CopyTo(buffer);
            _position += taken;
            return buffer.Length;
        }
    }

    // Written by the loop thread and read by the test thread, so both ends take the list's lock.
    private StationJournal Journal(string tag = "") => new(
        tag,
        line => { lock (_out) { _out.Add(line); } },
        _errors.Add);

    private List<string> Errors() => [.. _errors];

    /// <summary>The CT 146 shape: a receive-only UberSDR station at 12 kHz, dead-feed thresholds
    /// left at the device family's own defaults, which is how the live one runs.</summary>
    private StationOptions UberSdrOptions(
        IAudioInput input, StationJournal journal, TimeProvider? clock = null) => new()
        {
            Channel = new SoundModemChannel(12000),
            Input = input,
            DspRate = 12000,
            Journal = journal,
            DeviceKind = DeadFeedDevice.UberSdr,
            TimeProvider = clock ?? TimeProvider.System,
        };

    /// <summary>Runs the station on a thread of its own, as a host with more than one would.</summary>
    private static Task RunAsync(DaemonStation station)
        => Task.Factory.StartNew(
            station.Run,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    [Fact]
    public async Task A_Station_Runs_Its_Receive_Loop_Until_Its_Token_Is_Cancelled()
    {
        var input = new TestInput(12000, level: 0.1f);
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(UberSdrOptions(input, Journal()), stopping.Token);

        Task running = RunAsync(station);

        // The loop is turning: it asks the input for audio as often as it is given some.
        input.Feed(5);
        await input.WhenReadsAsync(5, "the loop keeps asking the input for audio");
        running.IsCompleted.Should().BeFalse("nothing has asked the station to stop");

        await stopping.CancelAsync();
        input.Close();
        await Eventually.SignalAsync(running, "running to complete");

        Errors().Should().BeEmpty("a station stopped by its host has nothing to report");
        _out.Should().BeEmpty("a receive loop that is working says nothing at all");
    }

    [Fact]
    public async Task A_Starved_Station_Faults_Instead_Of_Exiting_The_Process()
    {
        var clock = new FakeTimeProvider();
        // An input that never delivers: the hung-WebSocket case, where Read returns 0 forever
        // and the silence watch has nothing to look at.
        var input = new TestInput(12000, level: 0, deliver: false);
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(UberSdrOptions(input, Journal(), clock), stopping.Token);
        var faults = new List<StationFault>();
        station.Faulted += faults.Add;

        Task running = RunAsync(station);
        input.Feed(2);
        await input.WhenReadsAsync(2, "the loop is turning");

        clock.Advance(TimeSpan.FromSeconds(30));

        faults.Should().ContainSingle().Which.Should().Be(new StationFault(
            "receive feed starved: an open session delivered no audio for 30 s - a hung stream "
            + "- restarting to reconnect afresh",
            Stalled: false));

        // The station stopped itself, without the host having to ask - and without ending the
        // process, which is what this whole extraction exists to make possible. The read it is
        // blocked in returns, as a hung stream's does when it is torn down.
        input.Close();
        await Eventually.SignalAsync(running, "running to complete");
    }

    [Fact]
    public void A_Starvation_Fault_Survives_The_Station_Being_Disposed_Under_It()
    {
        // Issue #1110: the host answers the fault by shutting down, and the thread doing that can
        // dispose the station before the timer's thread is out of the fault. Disposing in the
        // handler is that interleaving, every time. An exception here is one on a timer thread in
        // the daemon, which ends the process.
        var clock = new FakeTimeProvider();
        var input = new TestInput(12000, level: 0, deliver: false);
        var station = new DaemonStation(UberSdrOptions(input, Journal(), clock));
        var faults = new List<StationFault>();
        station.Faulted += fault =>
        {
            faults.Add(fault);
            station.Dispose();
        };

        Action starve = () => clock.Advance(TimeSpan.FromSeconds(30));

        starve.Should().NotThrow();
        faults.Should().ContainSingle();

        // Nothing is left behind to fire: neither the watch nor a grace timer.
        clock.Advance(TimeSpan.FromMinutes(5));
        faults.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Station_That_Stopped_Tidily_Does_Not_Report_A_Stalled_Shutdown()
    {
        // The grace timer exists for a loop that CANNOT be brought down. This one came down on
        // its own the moment Read returned, so the grace period passing means nothing, and a
        // host told otherwise would end a whole process because one receiver went quiet.
        var clock = new FakeTimeProvider();
        var input = new TestInput(12000, level: 0, deliver: false);
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(UberSdrOptions(input, Journal(), clock), stopping.Token);
        var faults = new List<StationFault>();
        station.Faulted += faults.Add;

        Task running = RunAsync(station);
        input.Feed(2);
        await input.WhenReadsAsync(2, "the loop is turning");

        clock.Advance(TimeSpan.FromSeconds(30));
        input.Close();
        await Eventually.SignalAsync(running, "running to complete");

        clock.Advance(TimeSpan.FromMinutes(5));

        faults.Should().ContainSingle("the starvation is the only thing that happened");
        faults[0].Stalled.Should().BeFalse();
    }

    [Fact]
    public async Task A_Station_Wedged_Inside_Read_Reports_A_Stalled_Shutdown()
    {
        // The ALSA stall, and the only case that earns the second fault: cancellation cannot
        // reach a loop sitting inside a Read that never returns, so after the grace period the
        // station says so and the host decides what that costs. The station still does not exit.
        var clock = new FakeTimeProvider();
        using var input = new WedgedInput(12000);
        using var stopping = new CancellationTokenSource();
        StationOptions options = UberSdrOptions(input, Journal(), clock) with
        {
            DeviceKind = DeadFeedDevice.Alsa,
        };
        using var station = new DaemonStation(options, stopping.Token);
        var faults = new List<StationFault>();
        station.Faulted += faults.Add;

        Task running = RunAsync(station);
        input.WaitUntilWedged();

        clock.Advance(TimeSpan.FromSeconds(30));
        faults.Should().ContainSingle().Which.Stalled.Should().BeFalse("the shutdown has only just been asked for");
        running.IsCompleted.Should().BeFalse("Read has not returned, so the loop cannot get out");

        clock.Advance(TimeSpan.FromSeconds(15));
        faults.Should().HaveCount(2);
        faults[1].Should().Be(new StationFault(
            "receive feed starved: the orderly shutdown stalled (the input's Read is blocked) - "
            + "exiting hard so the service restarts",
            Stalled: true));

        input.Release();
        await Eventually.SignalAsync(running, "running to complete");
    }

    [Fact]
    public async Task A_Dead_Feed_Faults_The_Station_And_Says_Which_One()
    {
        // Exact zeros at full rate: an UberSDR whose own SDR feed has died while it goes on
        // streaming. One second of them is a dead feed for the purposes of this test.
        var input = new TestInput(12000, level: 0);
        StationJournal journal = Journal("m9psy-1");
        StationOptions options = UberSdrOptions(input, journal) with
        {
            DeadFeed = new DeadFeedConfig { SilenceSeconds = 1, StarvationSeconds = 0 },
        };
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(options, stopping.Token);

        // Journalling a fault is the host's, which is what puts the station's tag on it - and
        // is how fifty stations in one journal stay readable.
        station.Faulted += fault => journal.WriteError(fault.Reason);

        // A second of silence is a fixed number of samples, however they are read, so the feed
        // is as many reads as that takes and then some; the station ends the run itself.
        input.Feed(100_000);
        await Eventually.SignalAsync(RunAsync(station), "RunAsync(station) to complete");

        Errors().Should().ContainSingle().Which.Should().Be(
            "m9psy-1: receive feed dead: 1 s of unbroken digital silence from the receiver's IQ "
            + "stream - its SDR feed has likely died - restarting to reconnect afresh");
    }

    [Fact]
    public async Task A_Stations_Journal_Lines_Carry_Its_Tag_When_It_Has_One()
    {
        const string Excuse = "receive feed silent because this station stood down from a "
            + "contested slice, which is deliberate - not restarting.";

        // Silence the station itself asked for: journalled, and the loop keeps turning. Run
        // twice, once for a station with a tag and once for the only station in the process,
        // which is the case every live node station is in.
        foreach (string tag in new[] { "m9psy-1", "" })
        {
            _errors.Clear();

            var input = new TestInput(12000, level: 0);
            StationOptions options = UberSdrOptions(input, Journal(tag)) with
            {
                DeadFeed = new DeadFeedConfig { SilenceSeconds = 1, StarvationSeconds = 0 },
                SilenceExcuse = () => Excuse,
            };
            using var stopping = new CancellationTokenSource();
            using var station = new DaemonStation(options, stopping.Token);
            station.Faulted += fault => throw new InvalidOperationException(
                $"an excused silence is not a fault: {fault.Reason}");

            Task running = RunAsync(station);
            input.Feed(100_000);
            await _errors.WhenCountAsync(1, "the excused silence is journalled");

            await stopping.CancelAsync();
            input.Close();
            await Eventually.SignalAsync(running, "running to complete");

            Errors()[0].Should().Be(tag.Length == 0 ? Excuse : $"m9psy-1: {Excuse}");
        }
    }

    [Fact]
    public async Task The_Health_Poll_Reports_Lost_Audio_And_Unwritten_Rows()
    {
        // Every ten seconds while audio is flowing, and in this order: what the sound device
        // lost, then whatever else the host has hung on the poll (the frame log's and the
        // survey's dropped-write counters, which were dead counters until this read them).
        var clock = new FakeTimeProvider();
        var input = new TestInput(12000, level: 0.1f);
        int captureXruns = 0;
        int playbackXruns = 0;
        string? logDrops = null;
        var checks = new SignalledCounter();
        StationOptions options = UberSdrOptions(input, Journal("m9psy-1"), clock) with
        {
            XrunCounters = () => (captureXruns, playbackXruns),
            HealthChecks =
            [
                () =>
                {
                    string? drops = logDrops;
                    checks.Increment();
                    return drops;
                },
            ],
        };
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(options, stopping.Token);

        Task running = RunAsync(station);
        input.Feed(2);
        await input.WhenReadsAsync(2, "the loop is turning");

        // The loop notices the clock on its next turn, not at once, so moving it does not mean the
        // poll has happened: after each move it is given the reads for a turn or two. The host's
        // check is the last thing a poll reads, and it takes its logDrops snapshot before
        // signalling: once it has run, that poll has read every counter it is going to, and the
        // next one needs the clock moved again. Changing the counters before then lets a poll that
        // is half way through read the audio counters before the change and the host's check after
        // it, which reports the two the wrong way round (and the audio at the poll after).
        clock.Advance(TimeSpan.FromSeconds(10));
        input.Feed(2);
        await checks.WhenAsync(c => c >= 1, "the first poll has run to its end");
        Errors().Should().BeEmpty("a healthy station's poll is silent");

        captureXruns = 3;
        playbackXruns = 1;
        logDrops = "frame log: 2 frames dropped unwritten (2 total) - the disk cannot keep up, "
            + "is full, or is unwritable";

        // Safe to move: the receive loop does no timed work of its own, it reads the clock once
        // a turn, and the only poll this can start is the one that finds both conditions set.
        clock.Advance(TimeSpan.FromSeconds(10));
        input.Feed(2);
        await _errors.WhenCountAsync(2, "both probes have something to say");

        await stopping.CancelAsync();
        input.Close();
        await Eventually.SignalAsync(running, "running to complete");

        List<string> errors = Errors();
        errors[0].Should().StartWith(
            "m9psy-1: audio: 3 capture overruns, 1 playback underrun (4 since start)");
        errors[1].Should().Be($"m9psy-1: {logDrops}");
        errors.Should().HaveCount(2, "an xrun is reported once, as a delta, not every poll");
    }

    [Fact]
    public async Task A_Poll_Caught_Half_Way_Through_A_Change_Reports_What_It_Read_When_It_Read_It()
    {
        // The interleaving that made the test above fail on a busy box, held still: the poll has
        // read the audio counters (nothing lost yet) and is parked before the host's checks while
        // the audio counters and the check's text both change. Each line then comes at the poll
        // that saw it, so the host's line precedes the audio line. A poll reads its sources in
        // turn and promises nothing across a change, which is why the test above waits for a poll
        // to end before it changes anything.
        var clock = new FakeTimeProvider();
        var input = new TestInput(12000, level: 0.1f);
        int captureXruns = 0;
        string? logDrops = null;
        var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new ManualResetEventSlim();
        int reads = 0;
        StationOptions options = UberSdrOptions(input, Journal("m9psy-1"), clock) with
        {
            XrunCounters = () =>
            {
                int seen = captureXruns;
                if (Interlocked.Increment(ref reads) == 1)
                {
                    counted.TrySetResult();

                    // Only stops a broken test waiting for ever.
                    resume.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue("the test lets the poll go");
                }

                return (seen, 0);
            },
            HealthChecks = [() => logDrops],
        };
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(options, stopping.Token);

        Task running = RunAsync(station);
        input.Feed(2);
        await input.WhenReadsAsync(2, "the loop is turning");

        clock.Advance(TimeSpan.FromSeconds(10));
        input.Feed(2);
        await Eventually.SignalAsync(counted.Task, "counted.Task to complete");
        captureXruns = 3;
        logDrops = "frame log: 2 frames dropped unwritten (2 total) - the disk cannot keep up, "
            + "is full, or is unwritable";
        resume.Set();
        await _errors.WhenCountAsync(1, "the first poll reports what it saw last");

        // Safe to move: the first poll has reported, so the next one starts only from this.
        clock.Advance(TimeSpan.FromSeconds(10));
        input.Feed(2);
        await _errors.WhenCountAsync(2, "the next poll reports the audio");

        await stopping.CancelAsync();
        input.Close();
        await Eventually.SignalAsync(running, "running to complete");

        List<string> errors = Errors();
        errors[0].Should().Be($"m9psy-1: {logDrops}");
        errors[1].Should().StartWith("m9psy-1: audio: 3 capture overruns (3 since start)");
    }

    [Fact]
    public async Task An_On_Demand_Station_With_No_Session_Is_Not_Starved()
    {
        // The 40 m monitor's whole idea: with nobody watching there is no session, so there is
        // nothing to be starved of. Without the stand-down the 30 s starvation default would
        // restart an idle daemon every half minute and hammer somebody else's receiver.
        var clock = new FakeTimeProvider();
        var input = new TestInput(12000, level: 0, deliver: false);
        StationOptions options = UberSdrOptions(input, Journal(), clock) with
        {
            SessionLive = () => false,
        };
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(options, stopping.Token);
        var faults = new List<StationFault>();
        station.Faulted += faults.Add;

        Task running = RunAsync(station);
        input.Feed(2);
        await input.WhenReadsAsync(2, "the loop is turning");

        clock.Advance(TimeSpan.FromMinutes(10));
        input.Feed(2);
        faults.Should().BeEmpty("quiet with nobody watching is the arrangement, not a fault");

        await stopping.CancelAsync();
        input.Close();
        await Eventually.SignalAsync(running, "running to complete");
    }

    [Fact]
    public async Task A_Single_Station_Writes_The_Same_Lines_As_Before()
    {
        // The CT 146 configuration's shape - "device": "ubersdr:...", one station in the
        // process, dead-feed thresholds at the UberSDR family's 30 s defaults - and every
        // sentence it can write. Byte for byte what Program.cs printed before there was a
        // Station type, and with no tag, because the operator reading this journal has learned
        // what these lines look like and the tests that pin them are the proof they have not
        // moved.
        var clock = new FakeTimeProvider();

        // A feed that stops delivering at all, and then a shutdown that cannot get out of the
        // blocked Read it is sitting in.
        using var wedged = new WedgedInput(12000);
        await RunUntilStoppedAsync(
            UberSdrOptions(wedged, Journal(), clock),
            running: async () =>
            {
                wedged.WaitUntilWedged();
                clock.Advance(TimeSpan.FromSeconds(30));
                clock.Advance(TimeSpan.FromSeconds(15));
                await _errors.WhenCountAsync(2, "starved, then stalled");
                wedged.Release();
            });

        // A feed that keeps delivering exact zeros.
        var silent = new TestInput(12000, level: 0);
        silent.Feed(1_000_000);
        await RunUntilStoppedAsync(UberSdrOptions(silent, Journal(), clock));

        // And the input dying under the loop.
        var dead = new TestInput(12000, level: 0.1f)
        {
            Death = new InvalidOperationException("snd_pcm_readi: No such device"),
        };
        dead.Feed(1);
        await RunUntilStoppedAsync(UberSdrOptions(dead, Journal(), clock));

        Errors().Should().Equal(
        [
            "receive feed starved: an open session delivered no audio for 30 s - a hung stream "
                + "- restarting to reconnect afresh",
            "receive feed starved: the orderly shutdown stalled (the input's Read is blocked) - "
                + "exiting hard so the service restarts",
            "receive feed dead: 30 s of unbroken digital silence from the receiver's IQ stream "
                + "- its SDR feed has likely died - restarting to reconnect afresh",
            "receive feed dead: the input device failed (snd_pcm_readi: No such device) - "
                + "restarting to reopen it",
        ]);
        _out.Should().BeEmpty("none of this belongs on stdout");
    }

    /// <summary>Runs one station to its fault, journalling it the way the daemon's host does.</summary>
    private async Task RunUntilStoppedAsync(StationOptions options, Func<Task>? running = null)
    {
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(options, stopping.Token);
        station.Faulted += fault => options.Journal.WriteError(fault.Reason);

        Task loop = RunAsync(station);
        if (running is not null)
        {
            await running();
        }

        await Eventually.SignalAsync(loop, "loop to complete");
    }

    [Fact]
    public async Task Two_Stations_In_One_Process_Keep_Separate_Frame_Logs()
    {
        // Flavour B writes frames-<slug>.db per station under one directory. Two stations run
        // here at once, each with its own channel, its own modem, its own recording and its own
        // log, wired the way the daemon wires them - and what one hears must not turn up in the
        // other's file.
        string firstPath = System.IO.Path.Combine(_dir, "frames-m9psy-1.db");
        string secondPath = System.IO.Path.Combine(_dir, "frames-g4eyr.db");
        FrameLog first = FrameLog.Open(firstPath);
        FrameLog second = FrameLog.Open(secondPath);

        using var stoppingOne = new CancellationTokenSource();
        using var stoppingTwo = new CancellationTokenSource();
        StationOptions optionsOne = Listening(Modulate("M0LTE"), Journal("m9psy-1"));
        StationOptions optionsTwo = Listening(Modulate("G4EYR"), Journal("g4eyr"));
        using var stationOne = new DaemonStation(optionsOne, stoppingOne.Token);
        using var stationTwo = new DaemonStation(optionsTwo, stoppingTwo.Token);
        stationOne.Channel.Should().NotBeSameAs(stationTwo.Channel);

        // Exactly the daemon's wiring: every frame this station's channel decodes goes to this
        // station's own log, and to no other's.
        stationOne.Channel.FrameReceivedWithQuality += (sub, frame, quality) =>
            first.Record(sub, frame, quality, audioHz: 1700, rfHz: 7_050_300);
        stationTwo.Channel.FrameReceivedWithQuality += (sub, frame, quality) =>
            second.Record(sub, frame, quality, audioHz: 1700, rfHz: 7_051_600);

        Task runningOne = RunAsync(stationOne);
        Task runningTwo = RunAsync(stationTwo);
        var logged = new ChangeSignal();
        void Pulse() => logged.Pulse();
        first.Written += Pulse;
        second.Written += Pulse;
        try
        {
            await logged.WhenAsync(
                () => first.Recent(10).Count > 0 && second.Recent(10).Count > 0,
                "each station decoded its own recording into its own log",
                () => $"{first.Recent(10).Count} frame(s) in the first log, {second.Recent(10).Count} in the second");
        }
        finally
        {
            first.Written -= Pulse;
            second.Written -= Pulse;
        }

        await stoppingOne.CancelAsync();
        await stoppingTwo.CancelAsync();
        ((RecordingInput)optionsOne.Input).Close();
        ((RecordingInput)optionsTwo.Input).Close();
        await Eventually.SignalAsync(Task.WhenAll(runningOne, runningTwo), "Task.WhenAll(runningOne, runningTwo) to complete");

        // One station closing must not reach across and shut every other station's connection
        // pools, which is what a process-wide ClearAllPools did - and there are two pools per
        // log, because the backlog reads above opened a read-only one.
        await first.DisposeAsync();

        second.Record(0, Frame("M0LTE-2"), Quality(), audioHz: 1700, rfHz: 7_051_600);
        await second.DisposeAsync();

        ReadSources(firstPath).Should().Equal(["M0LTE"]);
        ReadSources(secondPath).Should().Equal(["G4EYR", "M0LTE-2"]);
    }

    /// <summary>A station listening to one recording on an AFSK1200 modem, with the dead-feed
    /// watches off: the recording runs out and the silence afterwards is the test's doing.</summary>
    private StationOptions Listening(float[] audio, StationJournal journal)
    {
        StationOptions options = UberSdrOptions(new RecordingInput(12000, audio), journal) with
        {
            DeadFeed = new DeadFeedConfig { SilenceSeconds = 0, StarvationSeconds = 0 },
        };
        options.Channel.AddModem(0, sink => new Afsk1200Modem(12000, sink));
        return options;
    }

    /// <summary>One AX.25 UI frame as audio, through the same modem that will hear it.</summary>
    private static float[] Modulate(string from)
    {
        var modulator = new Afsk1200Modem(12000, _ => { });
        return modulator.Modulate(Frame(from), txDelayMilliseconds: 100);
    }

    /// <summary>An input that follows a script, one entry per <c>Read</c>: deliver a block whose
    /// samples all carry the read's number, or deliver nothing; and a loss counter the test
    /// moves, as a sound card's overrun count or a radio's lost-packet count moves.</summary>
    private sealed class ScriptedInput(int sampleRate, bool[] delivers) : IAudioInput
    {
        private readonly SignalledCounter _reads = new();
        private long _lost;

        public int SampleRate { get; } = sampleRate;

        public int Reads => (int)_reads.Value;

        /// <summary>Waits, without polling, until this many reads have been served.</summary>
        public Task WhenReadsAsync(int count, string what) => _reads.WhenAsync(r => r >= count, what);

        public long Lost => Volatile.Read(ref _lost);

        /// <summary>The read on which the loss counter moves, or -1 for never.</summary>
        public int LoseOnRead { get; init; } = -1;

        private readonly ManualResetEventSlim _closed = new();

        /// <summary>Lets a blocked read go; call it after cancelling the station.</summary>
        public void Close() => _closed.Set();

        public int Read(Span<float> buffer)
        {
            int read = (int)_reads.Increment() - 1;
            if (read >= delivers.Length)
            {
                // The script is over: wait, as an input with nothing more to say does, to be closed.
                _reads.Add(-1);
                _closed.Wait();
                return 0;
            }

            if (read == LoseOnRead)
            {
                Interlocked.Increment(ref _lost);
            }

            if (read >= delivers.Length || !delivers[read])
            {
                return 0;
            }

            buffer.Fill(read + 1);
            return buffer.Length;
        }
    }

    /// <summary>Runs a scripted input through a station and returns what the channel saw, in
    /// order: "lost" for each loss it was told of, and the read number of each block.</summary>
    private async Task<List<string>> ChannelSequenceAsync(ScriptedInput input, int reads)
    {
        var channel = new SoundModemChannel(12000);
        var seen = new List<string>();
        channel.ReceiveAudioLost += () => { lock (seen) { seen.Add("lost"); } };
        channel.AddReceiveTap(samples => { lock (seen) { seen.Add(((int)samples[0]).ToString(System.Globalization.CultureInfo.InvariantCulture)); } });
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(
            UberSdrOptions(input, Journal()) with
            {
                Channel = channel,
                InputLossCount = () => input.Lost,
            },
            stopping.Token);

        Task running = RunAsync(station);
        await input.WhenReadsAsync(reads, "the loop has read the whole script");
        await stopping.CancelAsync();
        input.Close();
        await Eventually.SignalAsync(running, "running to complete");
        lock (seen)
        {
            return [.. seen];
        }
    }

    [Fact]
    public async Task Audio_The_Input_Says_It_Lost_Is_Told_To_The_Channel_Before_The_Next_Block()
    {
        var input = new ScriptedInput(12000, [true, true, true, true]) { LoseOnRead = 2 };

        List<string> seen = await ChannelSequenceAsync(input, 4);

        seen.Should().StartWith(["1", "2", "lost", "3", "4"],
            "the overrun happened during the third read, so the third block follows the hole");
        seen.Count(s => s == "lost").Should().Be(1);
    }

    [Fact]
    public async Task Reads_That_Return_Nothing_And_Then_Deliver_Mark_No_Gap()
    {
        // Two reads with nothing, then audio: an UberSDR, OpenWebRX or Flex input whose source
        // was late. Each of them buffers what arrives, so the next block is the audio that was
        // late, whole, and nothing was lost. Marking a gap here was the 2026-10-11 bug: dozens
        // of false gaps a slot on ubersdr:, each one resetting a reader's MS110D modem.
        var input = new ScriptedInput(12000, [true, false, false, true, true]);

        List<string> seen = await ChannelSequenceAsync(input, 5);

        seen.Should().StartWith(["1", "4", "5"], "a late block follows nothing that was lost");
        seen.Should().NotContain("lost", "only the input's own loss counter says audio went missing");
    }

    [Fact]
    public async Task A_Loss_After_Empty_Reads_Marks_Exactly_The_Block_That_Follows_It()
    {
        // Empty reads first, then the counter moves on a read that delivers: one mark, on that
        // block, and none for the empty reads before it.
        var input = new ScriptedInput(12000, [true, false, false, true, true, true]) { LoseOnRead = 4 };

        List<string> seen = await ChannelSequenceAsync(input, 6);

        seen.Should().StartWith(["1", "4", "lost", "5", "6"],
            "the counter moved during the fifth read, so its block, and only its block, follows a hole");
        seen.Count(s => s == "lost").Should().Be(1);
    }

    [Fact]
    public async Task A_Loss_Counter_That_Was_Already_Running_At_Start_Up_Is_Not_A_Loss()
    {
        var input = new ScriptedInput(12000, [true, true, true]);
        const long already = 7;
        var channel = new SoundModemChannel(12000);
        int losses = 0;
        channel.ReceiveAudioLost += () => Interlocked.Increment(ref losses);
        using var stopping = new CancellationTokenSource();
        using var station = new DaemonStation(
            UberSdrOptions(input, Journal()) with { Channel = channel, InputLossCount = () => already },
            stopping.Token);

        Task running = RunAsync(station);
        await input.WhenReadsAsync(3, "the loop has read the script");
        await stopping.CancelAsync();
        input.Close();
        await Eventually.SignalAsync(running, "running to complete");

        Volatile.Read(ref losses).Should().Be(0, "overruns from before the station started are not this stream's");
    }

    /// <summary>An AX.25 UI frame, so the log has a real callsign to file the row under.</summary>
    private static byte[] Frame(string from) =>
        Packet.SoundModem.Waterfall.Ax25UiFrame.Build(from, "GB7RDG", new byte[8]);

    private static FrameQuality Quality() =>
        new("bpsk300-il2pc", FrameBytes: 32, CorrectedBytes: 0, CrcValid: true,
            FrequencyOffsetHz: null, EmphasisDb: null);

    private static List<string> ReadSources(string path)
    {
        var sources = new List<string>();
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using SqliteCommand read = connection.CreateCommand();
            read.CommandText = "SELECT source FROM frames ORDER BY id";
            using SqliteDataReader reader = read.ExecuteReader();
            while (reader.Read())
            {
                sources.Add(reader.GetString(0));
            }

            SqliteConnection.ClearPool(connection);
        }

        return sources;
    }
}
