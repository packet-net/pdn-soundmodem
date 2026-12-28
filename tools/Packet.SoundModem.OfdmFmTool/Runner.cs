using System.Globalization;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Audio;
using Packet.SoundModem.CarrierSense;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.FlexRadio;
using Packet.SoundModem.Linux;
using Packet.SoundModem.Rig;
using DaemonStation = Packet.SoundModem.Daemon.Station;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.OfdmFmTool.Ax25;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// Runs one command against a real device: opens the audio and the PTT through the daemon's own device kinds, builds the channel and the station host, and closes everything on every way out.
/// This is the only class that touches hardware; the commands themselves are <see cref="ToolSession"/>'s.
/// </summary>
/// <remarks>
/// <para><b>The longest key-up.</b> The tool keys only through the channel's transmitter, from what the station asks for. The station's bursts end at 2.5 s of audio
/// (<c>Station.BurstCeilingSamples</c> in M0LTE.OfdmFm, 120000 samples at 48 kHz), and a datagram too big for one burst is refused before anything is queued. The host adds its lead-in
/// (none unless <c>--txdelay</c> asks for it, and at most 300 ms) and the channel its tail (20 ms unless set). The station's identification burst is at most 1.5 s, and the Morse identification is a callsign of at most 16 characters. <c>tone</c> keys that Morse and then one tone of at most
/// <see cref="ToneCommand.MaxSeconds"/> s, each on its own, the tone under a limit of its own (<see cref="Transmitter.LimitForTone"/>). No command asks for anything else.</para>
/// <para><b>Release.</b> The PTT is wrapped so that, once released, nothing keys it again (<see cref="Transmitter"/>). It is released first thing when the command ends, however it ends, before anything else is closed; when a key-up runs past
/// its limit (<see cref="Transmitter.KeyUpLimit"/>, more for a long tone); at once on SIGHUP, SIGQUIT or a second Ctrl-C or SIGTERM (<see cref="Stopping"/>); when the process exits for any reason; and on an unhandled exception.</para>
/// <para><b>Stopping.</b> The command and the transmitter stop on different tokens: when asked to stop, a command still has frames to send (a call its DISC, an answer its reply to one), so the transmitter
/// and the receiver run until the command has returned.</para>
/// </remarks>
internal static class Runner
{
    private const int Rate = 48000;

    public static async Task<int> RunAsync(ToolOptions options, TimeProvider time, Stopping stopping, Action<string> console, Func<string, DeviceSettings, StationDevice>? deviceFactory = null, Func<string, string?>? environment = null, Func<IChannelBusySource>? carrierOpener = null, Action<Transmitter>? afterIdentification = null, IAlsaMixer? testMixer = null, IToneTerminal? terminal = null, Func<IReadOnlyList<RadioInterface>>? cards = null, string? levelDirectory = null, TimeSpan? settle = null, LiveScreen? live = null)
    {
        FileStream? logFile = null;
        StreamWriter? fileWriter = null;
        try
        {
            if (options.LogFile is not null)
            {
                logFile = new FileStream(options.LogFile, FileMode.Append, FileAccess.Write, FileShare.Read);
                fileWriter = new StreamWriter(logFile) { AutoFlush = true };
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            console(StampedLog.Format(time, $"cannot open the log file: {e.Message}"));
            return 2;
        }

        Action<string>[] sinks = fileWriter is null ? [console] : [console, fileWriter.WriteLine];
        await using var log = new StampedLog(time, sinks) { Routine = live is null ? null : live.RoutineLine };
        log.Write(Versions.Line());
        try
        {
            return await RunOpenAsync(options, time, stopping, log, deviceFactory, environment ?? Environment.GetEnvironmentVariable, carrierOpener, afterIdentification, testMixer, terminal, cards ?? CardKey.Discover, levelDirectory ?? SavedLevelStore.DefaultMachineDirectory, settle ?? ToneLevel.Settle, live);
        }
        finally
        {
            await log.DisposeAsync();
            fileWriter?.Dispose();
            logFile?.Dispose();
        }
    }

    /// <summary>
    /// Opens the radio's carrier source through the daemon's own code, which asks the radio once to report carrier changes and sends nothing else (no RSSI polling is set up). What it prints goes through the log.
    /// </summary>
    private static IDisposable? OpenCarrier(string? spec, StampedLog log, CarrierMethod method, ref IChannelBusySource? carrier, ref bool audioFallback)
    {
        if (spec is null || CarrierSpec.Parse(spec, out string port) is not null)
        {
            return null;
        }

        var said = new StringWriter();
        TextWriter outWas = Console.Out;
        TextWriter errWas = Console.Error;
        Console.SetOut(said);
        Console.SetError(said);
        IChannelBusySource? source;
        IDisposable? owned;
        try
        {
            source = StationCarrierSense.Open(new CarrierSenseConfig { Radio = "tait", Port = port }, text => log.Write(text), out owned, out audioFallback);
        }
        finally
        {
            Console.SetOut(outWas);
            Console.SetError(errWas);
        }

        foreach (string line in said.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // The one line about where the indication comes from is the tool's own, below.
            if (!line.StartsWith("carrier sense: from the radio on", StringComparison.Ordinal))
            {
                log.Write(line);
            }
        }

        if (source is not null)
        {
            log.Write($"Carrier indication from the radio on {port}, carrier detect only");
            carrier = new LoggedCarrier(source, $"the radio on {port}", log.Write, method, source is TaitCarrierSense tait ? () => tait.LinkDown : null);
        }

        return owned;
    }

    private static async Task<int> RunOpenAsync(ToolOptions options, TimeProvider time, Stopping stopping, StampedLog log, Func<string, DeviceSettings, StationDevice>? deviceFactory, Func<string, string?> environment, Func<IChannelBusySource>? carrierOpener, Action<Transmitter>? afterIdentification, IAlsaMixer? testMixer, IToneTerminal? terminal, Func<IReadOnlyList<RadioInterface>> cards, string levelDirectory, TimeSpan settle, LiveScreen? live)
    {
        bool canTransmit = options.Ptt is not null;
        PttConfig? pttConfig = null;
        if (options.Ptt is not null)
        {
            pttConfig = PttSpec.TryParse(options.Ptt, out string pttProblem);
            if (pttConfig is null)
            {
                log.Write(pttProblem);
                return 2;
            }
        }

        StationDevice device;
        try
        {
            var settings = new DeviceSettings(null, HasWaterfall: false);
            device = deviceFactory is not null ? deviceFactory(options.Device, settings) : DeviceKinds.Resolve(options.Device, null, settings);
        }
        catch (InvalidDataException malformed)
        {
            log.Write(malformed.Message);
            return 2;
        }

        // A device with no dial of its own has to be told where to tune, and the tool has no setting for it.
        if (device.NoReceiveDialRefusal is not null)
        {
            log.Write($"--device {device.Kind.Name}: is not supported; use an ALSA name or pipe:IN,OUT[,RATE]");
            return 2;
        }

        if (pttConfig is not null && device.PttRefusal is string pttRefusal)
        {
            log.Write(pttRefusal);
            return 2;
        }

        // The level tone was left on for this card, put on it now: every mixer call before the audio is opened.
        LevelMemory? memory = null;
        double levelGiven = options.TransmitLevelDb;
        if (canTransmit && device.ReceiveOnlyReason is null)
        {
            string card = CardKey.For(options.Device, cards());
            memory = new LevelMemory(new SavedLevelStore(levelDirectory, SavedLevelStore.DefaultUserDirectory(environment)), card);
            AlsaMixer? own = null;
            ToolOptions? applied = memory.Apply(
                options, () => testMixer ?? (AlsaMixer.TryOpen(AlsaMixer.CardFor(options.Device), out own, out _) ? own : null),
                !options.Device.StartsWith("pipe:", StringComparison.Ordinal), terminal is not null, log.Write);
            own?.Dispose();
            if (applied is null)
            {
                return 2;
            }

            options = applied;
        }

        // The command's stop: asked for, or a fault. The device, the receiver and the transmitter run on their own until the command has returned.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        using var running = new CancellationTokenSource();
        // A test stands in for the radio's carrier indication; the tool opens the one --carrier names.
        IChannelBusySource? carrier = options.Carrier is null ? null : carrierOpener?.Invoke();
        bool audioFallback = true;
        var method = new CarrierMethod(options.Carrier is not null);
        using IDisposable? carrierLifetime = carrierOpener is null ? OpenCarrier(options.Carrier, log, method, ref carrier, ref audioFallback) : null;
        var channel = new SoundModemChannel(Rate, time, channelBusySource: carrier, audioFallback: audioFallback);
        if (!canTransmit)
        {
            ListenOnly.Apply(channel);
        }
        else if (device.ReceiveOnlyReason is string deviceReason)
        {
            channel.ReceiveOnlyReason = deviceReason;
            canTransmit = false;
        }

        // Whatever the device prints while it opens is part of the run: it goes through the log, stamped.
        DeviceOpening opened;
        var said = new StringWriter();
        TextWriter outWas = Console.Out;
        TextWriter errWas = Console.Error;
        Console.SetOut(said);
        Console.SetError(said);
        try
        {
            opened = await device.OpenAsync(new DeviceOpenContext
            {
                DspRate = Rate,
                ConfigPath = null,
                Journal = new StationJournal("", log.Write, log.Write),
                Channel = channel,
                Waterfall = null,
                RadioLost = () => cancellation.Cancel(),
                Cancellation = running.Token,
                Sideband = "usb",
                ReceiveDialHz = null,
                FlexPacketBuffer = 3,
                FlexTuning = new FlexTuning(),
                TransmitBands = [],
                CaptureRate = Rate,
                CaptureDeviceKey = null,
                PlaybackDeviceKey = null,
                Alsa = null,
                Ptt = pttConfig,
                Rig = null,
                // The tool has no station page, so nothing in the working directory is its own.
                IgnoreMixerState = true,
            });
        }
        finally
        {
            Console.SetOut(outWas);
            Console.SetError(errWas);
        }

        string[] openLines = said.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (opened.ExitCode is int refused)
        {
            foreach (string line in OpenFailure.Lines(openLines))
            {
                log.Write(line);
            }

            return refused;
        }

        foreach (string line in MixerLines.Collapse(openLines, opened.Mixer, opened.MixerRuntime?.StartUpReport))
        {
            log.Write(line);
        }

        // One figure for the level: not for tone at a terminal, which shows its own, nor where a saved level has just been named.
        if (canTransmit && !(options.Verb == Verb.Tone && terminal is not null) && memory?.InForce is null)
        {
            string applies = options.Verb == Verb.Tone ? "scales the tone and the Morse" : "the modem's bursts are -12.8 dBFS rms and at most 0.95 peak at 0 dB; the Morse identification follows";
            log.Write($"Transmit level {options.TransmitLevelDb.ToString("0.0", CultureInfo.InvariantCulture)} dB ({applies})");
        }

        if (options.OccupiedBandwidthKhz is double occupiedBandwidthKhz)
        {
            log.Write(CapLine.Describe(occupiedBandwidthKhz));
        }

        bool faulted = false;
        var transmitter = new Transmitter(opened.Ptt, time, stalled =>
        {
            log.Write(stalled);
            live?.View.Fault("AUDIO FAULT");
            faulted = true;
            ShutdownDeadline.CancelRun(cancellation);
        }, log.Write)
        {
            KeyedChanged = live is null ? null : live.View.Keyed,
        };
        stopping.Arm(() => transmitter.Release(), log.Write, releaseBeforeSay: options.Verb is not (Verb.Answer or Verb.Call), () => transmitter.ReleaseConfirmed);
        EventHandler exitRelease = (_, _) => transmitter.Release();
        UnhandledExceptionEventHandler crashRelease = (_, _) => transmitter.Release();
        AppDomain.CurrentDomain.ProcessExit += exitRelease;
        AppDomain.CurrentDomain.UnhandledException += crashRelease;
        // After the releases, which run first: the terminal is given back on the way out of any exit or crash.
        EventHandler exitScreen = (_, _) => live?.Close();
        UnhandledExceptionEventHandler crashScreen = (_, _) => live?.Close();
        AppDomain.CurrentDomain.ProcessExit += exitScreen;
        AppDomain.CurrentDomain.UnhandledException += crashScreen;
        Thread? listening = null;
        AudioRecorder? recorder = null;
        OfdmFmStationHost? host = null;
        ToolSession? session = null;
        Ax25Link? ax25 = null;
        DaemonStation? station = null;
        try
        {
            if (options.RecordFile is not null)
            {
                try
                {
                    recorder = new AudioRecorder(options.RecordFile, Rate);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.Write($"cannot open the recording file: {e.Message}");
                    return 2;
                }

                channel.AddReceiveTap(recorder.Tap);
                channel.KeyedReceiveBlock += recorder.Keyed;
            }

            // tone prints one line for a PTT that will not unkey, which is the transmitter's, and none for a keyup refused because a stop had released it.
            channel.PttFailed += failure =>
            {
                live?.View.Fault("PTT FAULT");
                if (options.Verb != Verb.Tone || !(transmitter.UnkeyFailed || failure.Message == ReleasablePtt.Refusal))
                {
                    log.Write($"ptt: {failure.Message}");
                }
            };
            // tone at a terminal: the arrows move one level, held by the card's playback control and a scale of the tool's own on the way to the card.
            ToneAdjuster? adjuster = null;
            IAudioOutput playback = opened.Playback;
            if (options.Verb == Verb.Tone && terminal is not null && canTransmit && memory is not null)
            {
                var level = new ToneLevel(
                    PlaybackControl.TryOpen(testMixer ?? opened.PlaybackMixer ?? opened.Mixer), playback, memory.InForce?.OwnDb ?? 0, levelGiven, time, settle);
                playback = level.Output;
                adjuster = new ToneAdjuster(terminal, level, memory, time);
            }

            if (canTransmit)
            {
                transmitter.Start(channel, playback);
                _ = transmitter.Loop.ContinueWith(
                    failed =>
                    {
                        // tone says this itself, once the PTT is released.
                        if (options.Verb != Verb.Tone)
                        {
                            log.Write($"transmit: the audio output failed: {failed.Exception!.GetBaseException().Message}");
                        }

                        live?.View.Fault("AUDIO FAULT");
                        faulted = true;
                        cancellation.Cancel();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }

            IdentificationNote? note = canTransmit && StateFiles.NotePath(options.Call, options.Device, environment) is { } notePath
                ? new IdentificationNote(notePath, time, log.Write)
                : null;
            if (options.Verb == Verb.Tone)
            {
                // Before the station host exists, so nothing but the command itself can transmit; nothing is received either.
                if (channel.ReceiveOnlyReason is string cannot)
                {
                    log.Write(cannot);
                    return 2;
                }

                int toned = await ToneCommand.RunAsync(options, channel, transmitter, carrier, note, log, time, cancellation.Token, afterIdentification, adjuster);
                return faulted ? 1 : toned;
            }

            try
            {
                host = new OfdmFmStationHost(channel, new Random(), new OfdmFmStationHostOptions
                {
                    LastIdentification = note?.Read(),
                    LastMorseIdentification = note?.ReadMorse(),
                    TimeProvider = time,
                    LeadInMilliseconds = options.LeadInMilliseconds,
                    BurstLevelDb = options.TransmitLevelDb,
                    OccupiedBandwidthKhz = options.OccupiedBandwidthKhz,
                    RunLogFile = options.RunLogFile,
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Write($"cannot open the run log file: {e.Message}");
                return 2;
            }

            // A sound card's receive level is set from the receiver's hiss before the station is given any audio. A pipe has none to set.
            IAlsaMixer? captureMixer = testMixer ?? opened.Mixer;
            ReceiveLevelSetter? receiveLevel = opened.AlsaIn is null && captureMixer is null ? null : new ReceiveLevelSetter(captureMixer, Rate, log.Write);
            host.ReceiveLevel = receiveLevel;

            session = new ToolSession(host, options.Call, options.To, options.Detail, canTransmit, log, time, note) { Ax25Mode = options.Verb is Verb.Answer or Verb.Call, Live = live?.View, Carrier = method };
            live?.View.Attach(host, countDatagrams: !session.Ax25Mode, method);
            if (session.Start() is string notReady)
            {
                log.Write(notReady);
                return 2;
            }

            station = new DaemonStation(
                new StationOptions
                {
                    Channel = channel,
                    Input = opened.Input,
                    DspRate = Rate,
                    Journal = new StationJournal("", log.Write, log.Write),
                    DeviceKind = device.DeadFeedKind,
                    SessionLive = opened.SessionLive,
                    XrunCounters = opened.AlsaIn is null && opened.AlsaOut is null ? null : () => (opened.AlsaIn?.Xruns ?? 0, opened.AlsaOut?.Xruns ?? 0),
                    InputLossCount = opened.AlsaIn is { } alsaIn ? () => alsaIn.Xruns : opened.InputLossCount,
                    StarvationMessage = opened.StarvationMessage,
                    TimeProvider = time,
                },
                running.Token);
            station.Faulted += fault =>
            {
                log.Write(fault.Reason);
                live?.View.Fault("AUDIO FAULT");
                faulted = true;
                ShutdownDeadline.CancelRun(cancellation);
            };
            if (receiveLevel is not null)
            {
                var level = new ReceiveLevelMeter(receiveLevel, Rate, log.Write);
                level.Attach(host);
                channel.AddReceiveTap(level.Process);
                channel.KeyedReceiveBlock += _ => level.Keyed();
                live?.View.LevelFrom(level);
            }

            live?.View.Starting(receiveLevel is not null);
            live?.Open();
            listening = new Thread(station.Run) { IsBackground = true, Name = "receive" };
            listening.Start();

            if (receiveLevel is not null)
            {
                try
                {
                    // An input that gives no samples never completes it; the receive loop's starvation watch ends the run and says so.
                    await receiveLevel.Completed.WaitAsync(cancellation.Token);
                    live?.View.Starting(false);
                }
                catch (OperationCanceledException)
                {
                    return !faulted && transmitter.Release() && options.Verb == Verb.Listen ? 0 : 1;
                }
            }

            int code = 0;
            switch (options.Verb)
            {
                case Verb.Answer or Verb.Call:
                    ax25 = new Ax25Link(host, options.Call, time, log) { Live = live?.View };
                    await ax25.StartAsync();
                    live?.View.Expect(options.Verb == Verb.Call);
                    code = options.Verb == Verb.Answer
                        ? await ax25.AnswerAsync(cancellation.Token, options.Once, stopping.AtOnce)
                        : await ax25.CallAsync(options.To!, options.Get, options.Get is null ? live?.Input(Console.In) ?? Console.In : null, cancellation.Token, stopping.AtOnce);
                    break;
                case Verb.Listen:
                    await session.ListenAsync(cancellation.Token);
                    break;
                case Verb.Send:
                    code = await session.SendTextAsync(System.Text.Encoding.UTF8.GetBytes(options.Text), options.Format, cancellation.Token) ? 0 : 1;
                    break;
                case Verb.Traffic:
                    TrafficSummary traffic = await session.TrafficAsync(options.SizeGiven ? options.Size : null, TimeSpan.FromSeconds(options.DurationSeconds), cancellation.Token);
                    code = traffic.Sent?.Transmitted > 0 ? 0 : 1;
                    break;
                default:
                    PingSummary summary = await session.PingAsync(options.Count, options.Size, cancellation.Token);
                    code = summary.Answered > 0 ? 0 : 1;
                    break;
            }

            // Released here as well as in the finally, so that the exit code can say the PTT would not unkey.
            bool released = transmitter.Release();
            return faulted || !released ? 1 : code;
        }
        finally
        {
            // The order matters: release the PTT before anything else (the transmitter waits for its loop for a bounded time after), then stop the receiver and close the devices the loops were using.
            await transmitter.DisposeAsync();
            live?.Close();
            await cancellation.CancelAsync();
            await running.CancelAsync();
            listening?.Join(TimeSpan.FromSeconds(5));
            if (ax25 is not null)
            {
                await ax25.DisposeAsync();
            }

            // The receive thread has stopped, so the station's clock now covers the whole run.
            session?.EndOfRun();
            host?.Dispose();
            station?.Dispose();
            if (session is not null)
            {
                await session.DisposeAsync();
            }

            if (!device.ClosesItsOwnStreams)
            {
                (opened.Ptt as IDisposable)?.Dispose();
                (opened.Playback as IDisposable)?.Dispose();
                (opened.Input as IDisposable)?.Dispose();
            }

            opened.Mixer?.Dispose();
            opened.PlaybackMixer?.Dispose();
            if (recorder is not null)
            {
                channel.KeyedReceiveBlock -= recorder.Keyed;
                await recorder.DisposeAsync();
            }

            AppDomain.CurrentDomain.ProcessExit -= exitRelease;
            AppDomain.CurrentDomain.UnhandledException -= crashRelease;
            AppDomain.CurrentDomain.ProcessExit -= exitScreen;
            AppDomain.CurrentDomain.UnhandledException -= crashScreen;
            stopping.Dispose();
        }
    }
}
