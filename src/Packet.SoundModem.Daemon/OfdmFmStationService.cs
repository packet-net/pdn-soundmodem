using System.Globalization;
using M0LTE.OfdmFm;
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
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(journal);

        _subChannel = config.SubChannel;
        _journal = journal;
        _page = page;
        _time = time ?? TimeProvider.System;
        IdentificationNote? note = identificationNotePath is null
            ? null
            : new IdentificationNote(identificationNotePath, _time, _journal.WriteError);

        options ??= new OfdmFmStationHostOptions();
        int workers = options.RunJobsInline
            ? 0
            : options.WorkerCount > 0 ? options.WorkerCount : Math.Clamp(Environment.ProcessorCount - 1, 2, 3);
        _host = new OfdmFmStationHost(channel, new Random(), new OfdmFmStationHostOptions
        {
            RunJobsInline = options.RunJobsInline,
            WorkerCount = options.WorkerCount,
            SubChannel = _subChannel,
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

        string band = config.OccupiedBandwidthKhz is double cap
            ? $"{cap.ToString("0.#", CultureInfo.InvariantCulture)} kHz cap"
            : "no bandwidth cap";
        _journal.Write(workers > 0
            ? $"ofdm-fm: modem {_subChannel}, {workers} decode threads, {band}"
            : $"ofdm-fm: modem {_subChannel}, decoding inline, {band}");
        _journal.Write(
            "ofdm-fm: no callsign yet, listening only; a host must give one before anything transmits");
        if (channel.ReceiveOnlyReason is { } receiveOnly)
        {
            _journal.Write($"ofdm-fm: this station receives only ({receiveOnly}); it will not transmit");
        }

        PublishPeers();
    }

    /// <summary>The station host, for tests.</summary>
    internal OfdmFmStationHost Host => _host;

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

        _page.SetOfdmState(_subChannel, null, peers);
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
