using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Ident;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.Modems.OfdmFmStation;

/// <summary>
/// The identification on the station's own rule, over a real channel on a virtual clock: before the transmission that made it due, as one key-up of the identification burst and nothing else. There is no Morse tail;
/// audible Morse, when the host's licence policy asks for it, is a separate transmission after the burst, at most once an hour. The only time is the count of samples the test feeds: "fifteen minutes" is fifteen minutes of
/// fed audio (<see cref="StationRig.FeedToCountAsync"/>), never a wait. The test feeds no block while a keyup is running, so every outcome is decided by what the station and the channel do.
/// </summary>
public class OfdmFmStationHostIdentTests
{
    private const int Rate = 48000;
    private const long FifteenMinutes = 900L * Rate;
    private static readonly LinkAddress Me = LinkAddress.FromAscii("G4ABC-1");

    private static void Identify(StationRig rig) => rig.Host.SetIdentity("G4ABC").Should().Be(IdentityResult.Accepted);

    private static SendResult SendEveryone(StationRig rig, int tag) =>
        rig.Host.Send(Datagram(tag, 40), LinkAddress.Everyone, Me, LinkProtocol.NoLayer3, new HostTag(tag));

    private static byte[] Datagram(int seed, int length)
    {
        var d = new byte[length];
        new Random(seed).NextBytes(d);
        return d;
    }

    private static int IdentificationKeyups(StationRig rig) => rig.Air.Keyups.Count(k => StationRig.IsIdentification(k, rig));

    private static Keyup[] MorseKeyups(StationRig rig, string callsign = "G4ABC")
    {
        float[] tone = StationRig.ExpectedMorse(callsign);
        return [.. rig.Air.Keyups.Where(k => k.Audio.AsSpan().IndexOf(tone) >= 0)];
    }

    private static int IdentificationBursts(StationRig rig) => rig.ModemSent.Count(m => m.Kind == ModemSentKind.Identification);

    /// <summary>Everything the station's clock was told, in order.</summary>
    private sealed class RecordingClock(IStationClockInput inner) : IStationClockInput
    {
        private readonly Lock _gate = new();
        private readonly List<(long Id, long Index)> _starts = [];
        private readonly List<(long Id, long Index)> _ends = [];

        public (long Id, long Index)[] Starts { get { lock (_gate) { return [.. _starts]; } } }

        public (long Id, long Index)[] Ends { get { lock (_gate) { return [.. _ends]; } } }

        public void Push(ReadOnlySpan<float> samples) => inner.Push(samples);

        public void Skip(int count) => inner.Skip(count);

        public void TransmitStarted(long id, long sampleIndex)
        {
            lock (_gate)
            {
                _starts.Add((id, sampleIndex));
            }

            inner.TransmitStarted(id, sampleIndex);
        }

        public void TransmitEnded(long id, long sampleIndex)
        {
            lock (_gate)
            {
                _ends.Add((id, sampleIndex));
            }

            inner.TransmitEnded(id, sampleIndex);
        }
    }

    [Fact]
    public async Task From_cold_the_identification_is_the_burst_alone_and_the_morse_is_its_own_keyup()
    {
        await using var rig = new StationRig(cold: true, leadInMilliseconds: 100);
        Identify(rig);
        rig.StartTransmitter();
        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);

        await rig.PumpAsync(() => rig.Transmitted.Length >= 1 && rig.MorseSent.Length >= 1, "the identification, its Morse and the datagram to go");
        await rig.FeedAsync(100);
        await rig.IdleAsync();

        rig.Air.Keyups.Should().HaveCount(3, "the identification burst, the Morse as its own keyup, and the datagram");
        (long Id, float[] Samples)[] requests = rig.Requests;
        requests.Should().HaveCount(2);

        int lead = 100 * Rate / 1000;
        int txLead = 100 * Rate / 1000;
        int tail = 20 * Rate / 1000;
        float[] burst = requests[0].Samples;
        float[] morseTone = StationRig.ExpectedMorse();

        Keyup ident = rig.Air.Keyups.Single(k => StationRig.IsIdentification(k, rig));
        ident.Audio.Length.Should().Be(lead + burst.Length + tail, "the burst is the whole identification: no gap and no Morse after it");
        ident.Audio.AsSpan(0, lead).ToArray().Should().OnlyContain(x => x == 0f);
        ident.Audio.AsSpan(lead, burst.Length).ToArray().Should().Equal(burst);

        Keyup morse = MorseKeyups(rig).Should().ContainSingle().Subject;
        morse.Audio.Length.Should().Be(txLead + morseTone.Length + tail, "the channel's TXDELAY as silence, then the callsign, in a keyup of its own");
        morse.Audio.AsSpan(0, txLead).ToArray().Should().OnlyContain(x => x == 0f);
        morse.Audio.AsSpan(txLead, morseTone.Length).ToArray().Should().Equal(morseTone);

        Keyup data = rig.Air.Keyups.Single(k => !StationRig.IsIdentification(k, rig) && !k.Audio.AsSpan().SequenceEqual(morse.Audio));
        data.Audio.AsSpan(lead, requests[1].Samples.Length).ToArray().Should().Equal(requests[1].Samples);

        IdentificationBursts(rig).Should().Be(1);
        rig.MorseSent.Should().Equal(["G4ABC"]);
    }

    [Fact]
    public async Task The_morse_tone_speed_and_level_are_the_options_in_its_own_transmission()
    {
        await using var rig = new StationRig(morse: new OfdmFmStationHostOptions { MorseToneHz = 1000, MorseWordsPerMinute = 15, MorseAmplitude = 0.5 }, cold: true);
        Identify(rig);
        rig.StartTransmitter();
        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);

        await rig.PumpAsync(() => rig.MorseSent.Length >= 1, "the identification to go");
        await rig.IdleAsync();

        float[] tone = MorseGenerator.Real("G4ABC", 1000, 0.5, 15, Rate);
        Keyup morse = rig.Air.Keyups.Single(k => k.Audio.AsSpan().IndexOf(tone) >= 0);
        morse.Audio.AsSpan(morse.Audio.Length - 20 * Rate / 1000 - tone.Length, tone.Length).ToArray().Should().Equal(tone);
        tone.Length.Should().BeGreaterThan(StationRig.ExpectedMorse().Length, "slower than the default speed, so longer");
    }

    [Fact]
    public async Task A_tone_that_cannot_be_keyed_or_a_level_of_nothing_is_refused_when_the_host_is_made()
    {
        await using var rig = new StationRig();
        Action tooHigh = () => new OfdmFmStationHost(rig.Channel, new Random(1), new OfdmFmStationHostOptions { MorseToneHz = 24000 });
        tooHigh.Should().Throw<ArgumentOutOfRangeException>();
        Action silent = () => new OfdmFmStationHost(rig.Channel, new Random(1), new OfdmFmStationHostOptions { MorseAmplitude = 0 });
        silent.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(99)]
    [InlineData(8001)]
    public async Task A_morse_tone_outside_100_to_8000_Hz_is_refused_at_construction_in_one_line(double toneHz)
    {
        await using var rig = new StationRig();

        Action make = () => new OfdmFmStationHost(rig.Channel, new Random(1), new OfdmFmStationHostOptions { MorseToneHz = toneHz });

        Exception exception = make.Should().Throw<ArgumentOutOfRangeException>().Which;
        exception.Message.Should().Contain("The Morse tone must be 100 to 8000 Hz.").And.NotContain("\n");
    }

    [Theory]
    [InlineData(100)]
    [InlineData(8000)]
    public async Task A_morse_tone_at_the_bounds_is_accepted(double toneHz)
    {
        await using var rig = new StationRig();

        Action make = () => new OfdmFmStationHost(rig.Channel, new Random(1), new OfdmFmStationHostOptions { MorseToneHz = toneHz });

        make.Should().NotThrow();
    }

    [Fact]
    public async Task A_morse_longer_than_the_host_will_key_is_refused_when_the_identity_is_set()
    {
        await using var rig = new StationRig(morse: new OfdmFmStationHostOptions { MorseWordsPerMinute = 5 });

        Action set = () => rig.Host.SetIdentity("VK2/M0LTE/QRP-15");

        set.Should().Throw<InvalidOperationException>().WithMessage("*faster speed*");
    }

    [Fact]
    public void The_default_morse_ceiling_is_one_hour_and_zero_switches_it_off()
    {
        new OfdmFmStationHostOptions().MorseIdentificationInterval.Should().Be(TimeSpan.FromHours(1));
        new OfdmFmStationHostOptions().IdentificationInterval.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public async Task An_idle_station_is_never_identified_however_long_the_audio_runs_and_its_first_keyup_is_then_the_identification()
    {
        await using var rig = new StationRig(cold: true);
        Identify(rig);
        rig.StartTransmitter();

        await rig.FeedToCountAsync(FifteenMinutes + (60L * Rate));

        rig.Air.KeyAttempts.Should().Be(0, "nothing was ever sent, so nothing is owed");
        rig.MorseSent.Should().BeEmpty();
        rig.Channel.TransmitQueued.Should().BeFalse();

        // Absence is shown by what happens next: the first keyup after all that audio is the identification, ahead of the datagram.
        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the datagram to go");
        StationRig.IsIdentification(rig.Air.Keyups[0], rig).Should().BeTrue();
    }

    [Fact]
    public async Task With_no_identity_nothing_is_keyed_and_a_send_is_refused()
    {
        await using var rig = new StationRig(cold: true);
        rig.StartTransmitter();

        SendEveryone(rig, 1).Should().Be(SendResult.NoIdentity);
        await rig.FeedAsync(300);

        rig.Air.KeyAttempts.Should().Be(0);
        rig.Channel.TransmitQueued.Should().BeFalse();
        rig.MorseSent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_transmission_inside_fifteen_minutes_brings_no_second_identification_and_one_after_fifteen_minutes_does()
    {
        await using var rig = new StationRig(cold: true);
        Identify(rig);
        rig.StartTransmitter();
        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the first datagram to go");
        await rig.FeedAsync(50);
        await rig.IdleAsync();
        long identStart = rig.Air.Keyups.First(k => StationRig.IsIdentification(k, rig)).StartCount;
        IdentificationKeyups(rig).Should().Be(1);
        rig.MorseSent.Should().HaveCount(1);

        // Inside the fifteen minutes: another datagram goes and nothing else does.
        await rig.FeedToCountAsync(identStart + (5 * 60L * Rate));
        int keyupsBefore = rig.Air.Keyups.Count;
        SendEveryone(rig, 2).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 2, "the second datagram to go");
        await rig.FeedAsync(100);
        await rig.IdleAsync();
        rig.Air.Keyups.Count.Should().Be(keyupsBefore + 1, "only the datagram's own keyup: it is covered by the identification of five minutes ago");
        IdentificationKeyups(rig).Should().Be(1);
        rig.MorseSent.Should().HaveCount(1);

        // After fifteen minutes since the identification burst started: the next transmission is preceded by a second identification, and the Morse is not
        // due again until an hour has passed.
        await rig.FeedToCountAsync(identStart + FifteenMinutes + Rate);
        int before = rig.Air.Keyups.Count;
        SendEveryone(rig, 3).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 3, "the third datagram to go");
        await rig.FeedAsync(50);
        await rig.IdleAsync();
        IdentificationKeyups(rig).Should().Be(2);
        StationRig.IsIdentification(rig.Air.Keyups[before], rig).Should().BeTrue("the identification goes first");
        rig.MorseSent.Should().HaveCount(1, "the second identification is inside the hour");
    }

    [Fact]
    public async Task Morse_is_sent_at_most_once_per_its_interval_however_often_the_station_identifies()
    {
        // The rule on the sample clock: an identification every ten seconds, and a Morse ceiling of fifteen.
        await using var rig = new StationRig(cold: true, identificationInterval: TimeSpan.FromSeconds(10), morseInterval: TimeSpan.FromSeconds(15));
        Identify(rig);
        rig.StartTransmitter();

        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1 && rig.MorseSent.Length >= 1, "the first identification and its Morse");
        await rig.IdleAsync();

        // The host records the Morse when it next applies its mailbox, which is a fed block, so the sample the interval runs
        // from is anywhere between the Morse going out and this count. The second point below is inside the interval from the
        // earliest it can be, and the third is sixteen seconds past the latest, which is this count.
        long afterFirst = rig.Host.SampleCount;
        rig.MorseSent.Should().HaveCount(1);

        // Inside the interval, and past the identification interval: a second identification, no Morse.
        await rig.FeedToCountAsync(20L * Rate);
        SendEveryone(rig, 2).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 2, "the second datagram to go");
        await rig.IdleAsync();

        IdentificationKeyups(rig).Should().Be(2);

        // Counted on the air, not on the host's note: the note of a Morse is applied on the next fed block, so after an idle wait a wrongful second Morse would still read as one.
        MorseKeyups(rig).Should().HaveCount(1, "the second identification is inside the Morse interval");

        // Past fifteen seconds since the first Morse for any count it was recorded at: the next identification carries one
        // again. The wait is that Morse's own event with blocks fed: the note is applied on a fed block, so it is not there
        // the moment the rig goes idle.
        await rig.FeedToCountAsync(Math.Max(afterFirst + (16L * Rate), 31L * Rate));
        SendEveryone(rig, 3).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 3, "the third datagram");
        await rig.PumpAsync(() => rig.MorseSent.Length >= 2, "the third identification's Morse");
        await rig.IdleAsync();
        rig.MorseSent.Should().HaveCount(2);
        MorseKeyups(rig).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_morse_whose_end_signal_has_not_posted_is_owed_so_the_rig_is_not_idle()
    {
        // The channel's completion for the Morse reaches the host through a continuation on the signal scheduler. Held here, so the window is as wide as the test
        // wants it: the keyup is over, the channel is idle with nothing queued, and the host must still say a signal is owed.
        var gate = new HoldingScheduler(hold: 2);
        await using var rig = new StationRig(cold: true, signalScheduler: gate);
        int keyupsEnded = 0;
        var secondKeyupEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Channel.KeyupEnded += () =>
        {
            if (Interlocked.Increment(ref keyupsEnded) == 2)
            {
                secondKeyupEnded.TrySetResult();
            }
        };

        // The second continuation queued is the Morse's. Each is queued on the transmitter's thread as its transmission completes, so the order is the order of the keyups:
        // the identification burst, then the Morse, then the datagram. Counting does not depend on when the pool runs the first one; arming the hold from the burst's
        // own end signal did, and lost the Morse's continuation whenever that thread was late (#1092). A held continuation that were not the Morse's would show below,
        // as the Morse's note applied before the release.
        Identify(rig);
        rig.StartTransmitter();
        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);

        // Blocks are fed until the Morse's continuation is held; the rig is not waited for, as it is owed a signal.
        await rig.FeedUntilAsync(gate.Held, "the Morse's completion to reach the signal scheduler");
        await Eventually.SignalAsync(secondKeyupEnded.Task, "the Morse's keyup to end");

        rig.Channel.TransmitQueued.Should().BeFalse();
        rig.Channel.ChannelBusy.Should().BeFalse();
        MorseKeyups(rig).Should().HaveCount(1, "the held continuation is the Morse's: its keyup has ended");
        rig.MorseSent.Should().BeEmpty("the Morse's end signal is the held one, so the host has no note of it");
        rig.Host.SignalsOwed.Should().BeTrue("the Morse's end signal has not been posted");
        Task idleNow = rig.IdleAsync();
        idleNow.IsCompleted.Should().BeFalse("the rig is not at rest while the Morse's end signal is owed");

        gate.Release();
        await Eventually.SignalAsync(idleNow, "the rig to be at rest once the signal posts");
        rig.Host.SignalsOwed.Should().BeFalse();

        // The next fed block applies the Morse's note: it was the Morse's signal that was held.
        await rig.PumpAsync(() => rig.MorseSent.Length >= 1, "the Morse's note");
        rig.MorseSent.Should().Equal(["G4ABC"]);
    }

    /// <summary>Runs every task at once, except the one queued <paramref name="hold"/>th (counting from 1), which waits for <see cref="Release"/>.</summary>
    private sealed class HoldingScheduler(int hold) : TaskScheduler
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _task;
        private int _queued;

        public Task Held => _held.Task;

        public void Release()
        {
            Task task = _task ?? throw new InvalidOperationException("nothing is held");
            ThreadPool.UnsafeQueueUserWorkItem(_ => TryExecuteTask(task), null);
        }

        protected override void QueueTask(Task task)
        {
            if (Interlocked.Increment(ref _queued) == hold)
            {
                _task = task;
                _held.TrySetResult();
                return;
            }

            ThreadPool.UnsafeQueueUserWorkItem(_ => TryExecuteTask(task), null);
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }

    [Fact]
    public async Task A_note_saying_the_morse_went_five_minutes_ago_holds_it_back_on_the_first_identification()
    {
        await using var rig = new StationRig(cold: true, morseAgo: TimeSpan.FromMinutes(5));
        Identify(rig);
        rig.StartTransmitter();

        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the datagram to go");
        await rig.FeedAsync(50);
        await rig.IdleAsync();

        IdentificationKeyups(rig).Should().Be(1);
        rig.MorseSent.Should().BeEmpty("the Morse went five minutes ago, inside the hour");
    }

    [Fact]
    public async Task A_note_saying_the_morse_went_over_an_hour_ago_allows_it()
    {
        await using var rig = new StationRig(cold: true, morseAgo: TimeSpan.FromMinutes(61));
        Identify(rig);
        rig.StartTransmitter();

        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.MorseSent.Length >= 1, "the identification and its Morse");
        rig.MorseSent.Should().Equal(["G4ABC"]);
    }

    [Fact]
    public async Task An_identification_the_channel_refuses_is_offered_again_by_the_station_and_carries_its_morse_once_it_goes()
    {
        await using var rig = new StationRig(cold: true);
        Identify(rig);
        rig.StartTransmitter();

        // The first key-up asked for is the identification: it is refused, the station offers it again, then the datagram and the Morse go.
        rig.Air.FailKeyAttempt(1);
        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1 && rig.MorseSent.Length >= 1, "the datagram to go after the identification was offered again");
        await rig.FeedAsync(50);
        await rig.IdleAsync();

        rig.Air.Keyups.Count(k => StationRig.IsIdentification(k, rig)).Should().Be(1);
        rig.MorseSent.Should().Equal(["G4ABC"]);
    }

    [Fact]
    public async Task A_lease_held_by_the_hosts_own_sub_channel_lets_the_identification_through()
    {
        await using var rig = new StationRig(subChannel: 5, cold: true);
        Identify(rig);
        rig.StartTransmitter();
        rig.Channel.TransmitLease.Take(5, TimeSpan.FromMinutes(30)).Granted.Should().BeTrue();
        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);

        await rig.PumpAsync(() => rig.MorseSent.Length >= 1, "the identification to go under the host's own lease");
        IdentificationKeyups(rig).Should().Be(1);
    }

    [Fact]
    public async Task A_host_with_an_identity_and_nothing_to_send_allocates_nothing_per_block_with_the_audio_carrier_guess()
    {
        await using var rig = new StationRig(audioFallback: true);
        rig.Channel.BusySource.Should()
            .BeOfType<Packet.SoundModem.CarrierSense.FmShapeBusyDetector>("the channel fell back to the guess");
        Identify(rig);
        await rig.FeedAsync(50);
        float[] quiet = new float[StationAir.Block];

        long allocated = AllocationMeasure.Smallest(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                rig.Channel.ProcessReceive(quiet);
            }
        });

        allocated.Should().Be(0);
    }

    [Fact]
    public async Task A_host_told_it_identified_three_minutes_ago_does_not_identify_on_its_first_transmission_and_does_once_fifteen_minutes_have_passed_since()
    {
        await using var rig = new StationRig(identifiedAgo: TimeSpan.FromMinutes(3));
        Identify(rig);
        rig.StartTransmitter();

        // Six minutes of the station's own clock remain of the fifteen: a transmission at six is covered.
        await rig.FeedToCountAsync(6 * 60L * Rate);
        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the first datagram to go");
        await rig.FeedAsync(50);
        await rig.IdleAsync();
        rig.Air.Keyups.Should().ContainSingle("the datagram alone");
        rig.MorseSent.Should().BeEmpty();
        IdentificationBursts(rig).Should().Be(0);

        // Past twelve minutes of the station's clock the fifteen minutes since that identification have run out.
        await rig.FeedToCountAsync((12 * 60L * Rate) + Rate);
        SendEveryone(rig, 2).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 2, "the second datagram to go");
        await rig.FeedAsync(50);
        await rig.IdleAsync();
        IdentificationKeyups(rig).Should().Be(1);
        StationRig.IsIdentification(rig.Air.Keyups[1], rig).Should().BeTrue("the identification goes ahead of the second datagram");
        rig.MorseSent.Should().Equal(["G4ABC"]);
    }

    [Theory]
    [InlineData(16 * 60)]
    [InlineData(-5 * 60)]
    public async Task A_host_told_a_time_more_than_fifteen_minutes_ago_or_in_the_future_identifies_first(int agoSeconds)
    {
        await using var rig = new StationRig(identifiedAgo: TimeSpan.FromSeconds(agoSeconds));
        Identify(rig);
        rig.StartTransmitter();

        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the datagram to go");
        await rig.FeedAsync(50);
        await rig.IdleAsync();

        rig.Air.Keyups.Should().HaveCount(3, "the identification, its Morse and the datagram");
        StationRig.IsIdentification(rig.Air.Keyups[0], rig).Should().BeTrue();
    }

    [Fact]
    public async Task A_host_with_no_record_identifies_first()
    {
        await using var rig = new StationRig(cold: true);
        Identify(rig);
        rig.StartTransmitter();

        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the datagram to go");
        await rig.FeedAsync(50);
        await rig.IdleAsync();

        StationRig.IsIdentification(rig.Air.Keyups[0], rig).Should().BeTrue();
    }

    [Fact]
    public async Task The_host_says_when_an_identification_starts_on_its_own_clock()
    {
        await using var rig = new StationRig(cold: true);
        var starts = new List<DateTimeOffset>();
        rig.Host.IdentificationStarted += starts.Add;
        Identify(rig);
        rig.StartTransmitter();
        DateTimeOffset before = rig.Clock.GetUtcNow();

        SendEveryone(rig, 1).Should().Be(SendResult.Accepted);
        await rig.PumpAsync(() => rig.Transmitted.Length >= 1, "the datagram to go");
        await rig.IdleAsync();

        DateTimeOffset when = starts.Should().ContainSingle().Subject;
        when.Should().BeOnOrAfter(before).And.BeOnOrBefore(rig.Clock.GetUtcNow());
    }

    [Fact]
    public async Task No_request_carries_the_morse_and_only_the_flagged_one_is_the_identification()
    {
        await using var rig = new StationRig(cold: true);
        Identify(rig);
        float[] report = new float[4000];
        float[] burst = new float[30000];
        Array.Fill(report, 0.25f);
        Array.Fill(burst, 0.5f);
        int lead = 100 * Rate / 1000;

        float[] reported = rig.Host.RenderRequestForTests(new TransmitRequestEvent(101, report, 0) { Identification = false }, 100);
        float[] identified = rig.Host.RenderRequestForTests(new TransmitRequestEvent(102, burst, 0) { Identification = true }, 100);

        reported.Length.Should().Be(lead + report.Length, "the report is the report and nothing more");
        reported.AsSpan(lead).ToArray().Should().Equal(report);
        identified.Length.Should().Be(lead + burst.Length, "the identification request is the burst and nothing more: there is no Morse tail");
        identified.AsSpan(lead).ToArray().Should().Equal(burst);

        float[] morse = rig.Host.RenderMorseForTests(100);
        morse.Length.Should().Be(lead + StationRig.ExpectedMorse().Length);
        morse.AsSpan(lead).ToArray().Should().Equal(StationRig.ExpectedMorse());
    }
}
