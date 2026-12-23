using System.Globalization;
using M0LTE.OfdmFm;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Waterfall;
using OfdmStation = M0LTE.OfdmFm.Station;

namespace Packet.SoundModem.Daemon;

/// <summary>
/// The adaptive OFDM-FM station as a mode in the daemon: it hosts an
/// <see cref="OfdmFmStationHost"/> on the channel, puts its AX.25 frame port on the configured
/// sub-channel, and keeps the journal and the station page told what it hears and how fast.
/// </summary>
/// <remarks>
/// <para>The station is not an <c>IModem</c>: it owns its own channel access and decides when a
/// burst goes, so the daemon builds it the way <c>pdn-ofdm</c> does, from the receive tap, the
/// keyed-block skip, a transmitter that owns the channel's timing and the host's operations. The
/// frame port is what makes it look like any other modem to KISS, the frame log and the links
/// pane.</para>
/// <para>Nothing transmits until a host gives the station a callsign. Until then it listens and
/// delivers what it hears, which is what the design asks of a station with no identity.</para>
/// </remarks>
internal sealed class OfdmFmStationService : IDisposable
{
    private readonly OfdmFmStationHost _host;
    private readonly OfdmFmFramePort _port;
    private readonly int _subChannel;
    private readonly StationJournal _journal;
    private readonly WaterfallWebServer? _page;
    private readonly TimeProvider _time;
    private readonly Lock _peersGate = new();
    private readonly Dictionary<string, OfdmPeerState> _peers = [];
    private volatile string? _callsign;
    private bool _disposed;

    /// <summary>
    /// Builds the station on <paramref name="channel"/> and attaches its frame port. The caller
    /// has already checked the channel's rate (the station needs 48000 Hz).
    /// </summary>
    /// <param name="channel">The channel the station listens to and keys.</param>
    /// <param name="config">The modem entry: its sub-channel and occupied-bandwidth cap.</param>
    /// <param name="journal">Where the station's lines go.</param>
    /// <param name="page">The station page, or null when there is none.</param>
    /// <param name="time">The clock the host reads identification times from, or null for the system's. A test supplies a fake.</param>
    /// <param name="options">Test settings, or null for the daemon's.</param>
    /// <param name="identificationNotePath">Where to keep the time of the last identification, as pdn-ofdm does, or null for no record.</param>
    internal OfdmFmStationService(
        SoundModemChannel channel,
        ModemConfig config,
        StationJournal journal,
        WaterfallWebServer? page,
        TimeProvider? time = null,
        OfdmFmStationHostOptions? options = null,
        string? identificationNotePath = null)
        : this(
            channel, config, journal, page, time, identificationNotePath,
            BuildHost(channel, config, journal, time, options, identificationNotePath),
            WorkerCountFor(options))
    {
    }

    /// <summary>
    /// Wraps a host the caller already built, as the test rig does. The caller owns the channel
    /// and the transmitter; this attaches the frame port and the reporting.
    /// </summary>
    internal OfdmFmStationService(
        SoundModemChannel channel,
        ModemConfig config,
        StationJournal journal,
        WaterfallWebServer? page,
        OfdmFmStationHost host,
        TimeProvider? time = null,
        string? identificationNotePath = null)
        : this(channel, config, journal, page, time, identificationNotePath, host, workers: null)
    {
    }

    private OfdmFmStationService(
        SoundModemChannel channel,
        ModemConfig config,
        StationJournal journal,
        WaterfallWebServer? page,
        TimeProvider? time,
        string? identificationNotePath,
        OfdmFmStationHost host,
        int? workers)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(host);

        _subChannel = config.SubChannel;
        _journal = journal;
        _page = page;
        _time = time ?? TimeProvider.System;
        _host = host;
        IdentificationNote? note = identificationNotePath is null
            ? null
            : new IdentificationNote(identificationNotePath, _time, _journal.WriteError);

        _host.Notice += line => _journal.Write($"ofdm-fm: {line}");
        _host.Identified += e => _journal.Write($"ofdm-fm: heard {e.Callsign} identify");
        _host.LinkState += OnLinkState;
        _host.IdentificationStarted += when =>
        {
            _journal.Write("ofdm-fm: identified");
            if (note is not null)
            {
                _ = Task.Run(() => note.Write(when));
            }
        };
        _host.MorseIdentSent += text =>
        {
            _journal.Write($"ofdm-fm: identified in Morse as {text}");
            if (note is not null)
            {
                DateTimeOffset when = _time.GetUtcNow();
                _ = Task.Run(() => note.WriteMorse(when));
            }
        };
        _host.ModemSent += e =>
        {
            if (e.Kind == ModemSentKind.Clash)
            {
                _journal.Write("ofdm-fm: station number clash, moving to another number");
            }
        };
        _host.BurstNotDecoded += e =>
            _journal.Write($"ofdm-fm: {Name(e.Address)} heard a burst from us and could not decode it");

        _port = OfdmFmFramePort.Attach(channel, _subChannel, _host);
        _port.IgnoredKissSettingNoted += (setting, count) =>
        {
            if (count == 1)
            {
                _journal.Write($"ofdm-fm: {setting} ignored, set by the modem");
                PublishPeers();
            }
        };
        _port.HardwareIdentityRead += (callsign, result) =>
        {
            if (result == IdentityResult.Accepted && !string.Equals(_callsign, callsign, StringComparison.Ordinal))
            {
                _callsign = callsign;
                PublishPeers();
            }
        };
        _port.IdentityFrameRead += (callsign, result) =>
        {
            if (result == IdentityResult.Accepted && !string.Equals(_callsign, callsign, StringComparison.Ordinal))
            {
                _callsign = callsign;
                _journal.Write($"ofdm-fm: transmitting as {callsign}");
                PublishPeers();
            }
            else if (result != IdentityResult.Accepted)
            {
                _journal.Write(result == IdentityResult.Invalid
                    ? $"ofdm-fm: refused callsign \"{callsign}\" from a KISS frame; use 1 to 16 of A-Z, 0-9, / and -"
                    : $"ofdm-fm: refused callsign \"{callsign}\" from a KISS frame; this station already transmits as {_callsign}");
            }
        };

        string band = config.OccupiedBandwidthKhz is double cap
            ? $"{cap.ToString("0.#", CultureInfo.InvariantCulture)} kHz cap"
            : "no bandwidth cap";
        _journal.Write(workers switch
        {
            > 0 => $"ofdm-fm: modem {_subChannel}, {workers} decode threads, {band}",
            0 => $"ofdm-fm: modem {_subChannel}, decoding inline, {band}",
            _ => $"ofdm-fm: modem {_subChannel}, {band}",
        });
        _journal.Write(
            "ofdm-fm: no callsign yet, listening only; a host must give one before anything transmits");

        if (channel.ReceiveOnlyReason is { } receiveOnly)
        {
            _journal.Write($"ofdm-fm: this station receives only ({receiveOnly}); it will not transmit");
        }

        PublishPeers();
    }

    private static int? WorkerCountFor(OfdmFmStationHostOptions? options)
    {
        options ??= new OfdmFmStationHostOptions();
        return options.RunJobsInline
            ? 0
            : options.WorkerCount > 0 ? options.WorkerCount : Math.Clamp(Environment.ProcessorCount - 1, 2, 3);
    }

    private static OfdmFmStationHost BuildHost(
        SoundModemChannel channel,
        ModemConfig config,
        StationJournal journal,
        TimeProvider? time,
        OfdmFmStationHostOptions? options,
        string? identificationNotePath)
    {
        options ??= new OfdmFmStationHostOptions();
        TimeProvider clock = time ?? options.TimeProvider ?? TimeProvider.System;
        IdentificationNote? note = identificationNotePath is null
            ? null
            : new IdentificationNote(identificationNotePath, clock, journal.WriteError);
        return new OfdmFmStationHost(channel, new Random(), new OfdmFmStationHostOptions
        {
            RunJobsInline = options.RunJobsInline,
            WorkerCount = options.WorkerCount,
            SubChannel = config.SubChannel,
            LeadInMilliseconds = options.LeadInMilliseconds,
            MorseToneHz = options.MorseToneHz,
            MorseWordsPerMinute = options.MorseWordsPerMinute,
            MorseAmplitude = options.MorseAmplitude,
            BurstLevelDb = options.BurstLevelDb,
            LastIdentification = note?.Read() ?? options.LastIdentification,
            LastMorseIdentification = note?.ReadMorse() ?? options.LastMorseIdentification,
            IdentificationInterval = options.IdentificationInterval,
            MorseIdentificationInterval = options.MorseIdentificationInterval,
            TimeProvider = time ?? options.TimeProvider,
            OccupiedBandwidthKhz = config.OccupiedBandwidthKhz,
        });
    }

    /// <summary>
    /// Once the device is open and before any audio flows: the station sets its receive level at start, where there is a sound card. A capture level from the config file or the page (the state file)
    /// is the operator's, and is never changed.
    /// </summary>
    /// <param name="soundCard">Whether the audio comes from a sound card, with or without a mixer.</param>
    /// <param name="mixer">The capture card's mixer, or null when it has none.</param>
    /// <param name="runtime">Where the operator's levels are known, or null.</param>
    /// <param name="sampleRate">The channel's sample rate.</param>
    /// <param name="captureControls">The config file's names for the capture control, or null for the usual ones.</param>
    internal void SetReceiveLevel(bool soundCard, IAlsaMixer? mixer, MixerRuntime? runtime, int sampleRate, IReadOnlyList<string>? captureControls)
    {
        if (soundCard || mixer is not null)
        {
            _host.ReceiveLevel = new ReceiveLevelSetter(
                mixer, sampleRate, line => _journal.Write($"ofdm-fm: {line}"),
                () => runtime is not null && runtime.CaptureSource != MixerSource.None, captureControls);
        }
    }

    /// <summary>The station host, for the identity a host gives it and for tests.</summary>
    internal OfdmFmStationHost Host => _host;

    /// <summary>The callsign the station transmits as, or null when no host has given one.</summary>
    internal string? Callsign => _callsign;

    /// <summary>KISS settings a host sent that the station ignores, and how many times each.</summary>
    internal IReadOnlyDictionary<string, int> IgnoredKissSettings => _port.IgnoredKissSettings;

    /// <summary>
    /// Gives the station the callsign a host supplied. Returns the station's verdict: accepted,
    /// invalid, or different from the one already set.
    /// </summary>
    internal IdentityResult SetIdentity(string callsign)
    {
        IdentityResult result = _host.SetIdentity(callsign);
        switch (result)
        {
            case IdentityResult.Accepted when !string.Equals(_callsign, callsign, StringComparison.Ordinal):
                _callsign = callsign;
                _journal.Write($"ofdm-fm: transmitting as {callsign}");
                break;
            case IdentityResult.Accepted:
                break;
            case IdentityResult.Invalid:
                _journal.Write($"ofdm-fm: refused callsign \"{callsign}\"; use 1 to 16 of A-Z, 0-9, / and -");
                break;
            case IdentityResult.Different:
                _journal.Write(
                    $"ofdm-fm: refused callsign \"{callsign}\"; this station already transmits as {_callsign}");
                break;
        }

        PublishPeers();
        return result;
    }

    private void OnLinkState(LinkStateEvent e)
    {
        string address = Name(e.Address);
        if (e.Gone)
        {
            lock (_peersGate)
            {
                _peers.Remove(address);
            }

            _journal.Write($"ofdm-fm: {address} gone");
            PublishPeers();
            return;
        }

        OfdmPeerState peer = new(
            address,
            e.Located,
            e.Format,
            e.RateBitsPerSecond,
            e.RecommendedRateBitsPerSecond,
            e.DatagramRoom,
            e.Knowledge switch
            {
                LinkKnowledge.Report => "report",
                LinkKnowledge.OwnEstimate => "estimate",
                _ => "first contact",
            },
            e.AgeSeconds,
            Gone: false);
        lock (_peersGate)
        {
            _peers[address] = peer;
        }

        _journal.Write(Describe(peer));
        PublishPeers();
    }

    private static string Describe(OfdmPeerState peer) =>
        peer.RateBitsPerSecond is double rate
            ? $"ofdm-fm: {peer.Address} {Kbit(rate)} kbit/s out, "
                + (peer.RecommendedBitsPerSecond is double back ? $"{Kbit(back)} back, " : "no back rate yet, ")
                + $"{peer.DatagramRoom} bytes a burst ({peer.Knowledge}, {peer.AgeSeconds:0} s old)"
            : $"ofdm-fm: {peer.Address} heard, no rate yet ({peer.Knowledge})";

    private static string Kbit(double bitsPerSecond) =>
        (bitsPerSecond / 1000.0).ToString(bitsPerSecond < 1000 ? "0.00" : "0.0", CultureInfo.InvariantCulture);

    private static string Name(LinkAddress address) =>
        address.IsEveryone ? "everyone" : System.Text.Encoding.ASCII.GetString(address.Bytes);

    private void PublishPeers()
    {
        if (_page is null || _disposed)
        {
            return;
        }

        OfdmPeerState[] peers;
        lock (_peersGate)
        {
            peers = [.. _peers.Values.OrderBy(p => p.Address, StringComparer.OrdinalIgnoreCase)];
        }

        _page.SetOfdmState(_subChannel, _callsign, peers, _port.IgnoredKissSettings);
    }

    /// <summary>
    /// Where the daemon keeps the time of its last identification: the same state directory as
    /// <c>pdn-ofdm</c>, one file for this configuration on this device. Null when there is no
    /// configuration path or no home to keep it in.
    /// </summary>
    internal static string? NotePath(string? configPath, string device, Func<string, string?> environment)
    {
        if (string.IsNullOrEmpty(configPath))
        {
            return null;
        }

        string? state = environment("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(state) || !Path.IsPathRooted(state))
        {
            string? home = environment("HOME");
            if (string.IsNullOrEmpty(home) || !Path.IsPathRooted(home))
            {
                return null;
            }

            state = Path.Combine(home, ".local", "state");
        }

        return Path.Combine(
            state, "pdn-soundmodem",
            IdentificationNote.FileName("daemon", configPath + "\0" + device));
    }

    /// <summary>Stops the frame port, then the station. Safe to call twice.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _port.Dispose();
        _host.Dispose();
    }
}
