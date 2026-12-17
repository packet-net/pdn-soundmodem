using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using M0LTE.OfdmFm;
using OfdmStation = M0LTE.OfdmFm.Station;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>What a run log's first record says about the run. Everything is optional; a null is left out of the record.</summary>
/// <param name="Program">The program writing the log, such as <c>pdn-ofdm</c> or <c>pdn-soundmodem</c>.</param>
/// <param name="Version">That program's version.</param>
/// <param name="Callsign">The station's callsign.</param>
/// <param name="Device">The audio device and PTT, as the program names them.</param>
/// <param name="Settings">The settings the run used, name to value, in the order they are to be written.</param>
public sealed record OfdmFmRunInfo(
    string Program,
    string? Version = null,
    string? Callsign = null,
    string? Device = null,
    IReadOnlyList<KeyValuePair<string, string>>? Settings = null);

/// <summary>
/// An append-only JSON Lines record of a run of an <see cref="OfdmFmStationHost"/>: one record for the start of the run, then one for each burst heard or sent and for each change of state the host reports,
/// then one for the end. The schema is in docs/17-ofdm-fm-run-log.md; the field names are fixed, so a record never changes shape and a reader can rely on them.
/// <para>
/// <b>Threads.</b> The handlers run on the modem's thread inside its lock. They copy what they need into a line of text, queue it and return; a thread of the log's own writes it. A write
/// that fails is reported once through the failure callback and the log then stops writing, discarding what follows; the modem is never told.
/// </para>
/// <para>
/// <b>Times.</b> Every record carries <c>utc</c> (the log's clock, millisecond resolution) and <c>t</c> (the station's own clock in seconds, which counts audio and does not jump), so a record can be joined to a
/// phone or gpsd track by <c>utc</c>.
/// </para>
/// </summary>
public sealed class OfdmFmRunLog : IDisposable
{
    /// <summary>The schema version written in the start record.</summary>
    public const int SchemaVersion = 1;

    private readonly Stream _sink;
    private readonly bool _leaveOpen;
    private readonly TimeProvider _time;
    private readonly Action<string>? _failure;
    private readonly BlockingCollection<Item> _queue = [];
    private readonly Thread _writer;
    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, long> _counts = new(StringComparer.Ordinal);
    private readonly List<OpenBurst> _open = [];
    private OfdmFmStationHost? _host;
    private volatile bool _disposed;
    private volatile bool _failed;
    private long _written;

    /// <summary>A line to write; <c>Counters</c> asks the writer thread to add the loss counters as it writes it.</summary>
    private readonly record struct Item(byte[] Line, bool Counters);

    private sealed class OpenBurst(ReceivingEvent header)
    {
        public ReceivingEvent Header { get; } = header;

        public int Datagrams { get; set; }

        public long Bytes { get; set; }

        public double? Quality { get; set; }

        public Addressing? Addressing { get; set; }

        public string? For { get; set; }
    }

    /// <summary>Makes a log that writes to <paramref name="sink"/>.</summary>
    /// <param name="sink">Where the lines go. Written on the log's own thread.</param>
    /// <param name="time">The clock the <c>utc</c> field reads. Null: the system's.</param>
    /// <param name="leaveOpen">True: <see cref="Dispose"/> flushes the sink but does not close it.</param>
    /// <param name="onFailure">Called once, on the log's thread, with a line to show the operator, when a write fails and the log stops.</param>
    public OfdmFmRunLog(Stream sink, TimeProvider? time = null, bool leaveOpen = false, Action<string>? onFailure = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _leaveOpen = leaveOpen;
        _time = time ?? TimeProvider.System;
        _failure = onFailure;
        _writer = new Thread(Run) { IsBackground = true, Name = "ofdm-fm-run-log" };
        _writer.Start();
    }

    /// <summary>Opens <paramref name="path"/> for appending (made if it is not there) and makes a log that writes to it, closing it when disposed.</summary>
    /// <exception cref="IOException">The file cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be opened.</exception>
    public static OfdmFmRunLog OpenFile(string path, TimeProvider? time = null, Action<string>? onFailure = null) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), time, leaveOpen: false, onFailure);

    /// <summary>How many records have been handed to the log, whether or not they have been written yet.</summary>
    public long Records => Interlocked.Read(ref _written);

    /// <summary>True once a write failed and the log stopped.</summary>
    public bool Stopped => _failed;

    /// <summary>
    /// Writes the start record and subscribes to the host's events. Call it once, from outside the host's events, before the host is given audio. The log stops listening when it is disposed.
    /// </summary>
    public void Attach(OfdmFmStationHost host, OfdmFmRunInfo info)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(info);
        if (Interlocked.CompareExchange(ref _host, host, null) is not null)
        {
            throw new InvalidOperationException("The run log is already attached to a host.");
        }

        Emit(Start(info, host.NowSeconds));
        host.SendAccepted += OnSendAccepted;
        host.Transmitted += OnTransmitted;
        host.Dropped += OnDropped;
        host.ModemSent += OnModemSent;
        host.Receiving += OnReceiving;
        host.Received += OnReceived;
        host.BurstFinished += OnBurstFinished;
        host.BurstNotDecoded += OnBurstNotDecoded;
        host.PathReport += OnPathReport;
        host.LinkState += OnLinkState;
        host.Identified += OnIdentified;
        host.IdentificationStarted += OnIdentificationStarted;
        host.MorseIdentSent += OnMorseIdentSent;
        host.ChannelBusy += OnChannelBusy;
        host.ChannelOccupancyReported += OnOccupancy;
        host.Congestion += OnCongestion;
        host.Notice += OnNotice;
    }

    /// <summary>Stops listening, writes the end record, writes everything queued and flushes the sink. Takes the host's lock for the end record's key-up figures: call it from outside the host's events. Safe to call twice.</summary>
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

        OfdmFmStationHost? host = _host;
        if (host is not null)
        {
            host.SendAccepted -= OnSendAccepted;
            host.Transmitted -= OnTransmitted;
            host.Dropped -= OnDropped;
            host.ModemSent -= OnModemSent;
            host.Receiving -= OnReceiving;
            host.Received -= OnReceived;
            host.BurstFinished -= OnBurstFinished;
            host.BurstNotDecoded -= OnBurstNotDecoded;
            host.PathReport -= OnPathReport;
            host.LinkState -= OnLinkState;
            host.Identified -= OnIdentified;
            host.IdentificationStarted -= OnIdentificationStarted;
            host.MorseIdentSent -= OnMorseIdentSent;
            host.ChannelBusy -= OnChannelBusy;
            host.ChannelOccupancyReported -= OnOccupancy;
            host.Congestion -= OnCongestion;
            host.Notice -= OnNotice;
        }

        byte[]? end = null;
        try
        {
            end = End(host);
        }
        catch (Exception)
        {
            // The end record is a courtesy: a host that is already gone has nothing to add.
        }

        if (end is not null)
        {
            TryAdd(end);
        }

        _queue.CompleteAdding();
        _writer.Join();
        _queue.Dispose();
        try
        {
            _sink.Flush();
        }
        catch (Exception e)
        {
            Fail(e);
        }

        if (!_leaveOpen)
        {
            try
            {
                _sink.Dispose();
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }
    }

    // ---- the writer thread ----

    private void Run()
    {
        foreach (Item item in _queue.GetConsumingEnumerable())
        {
            if (_failed)
            {
                continue;
            }

            try
            {
                _sink.Write(item.Counters ? WithCounters(item.Line) : item.Line);
                if (_queue.Count == 0)
                {
                    _sink.Flush();
                }
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }
    }

    // The loss counters are read here, on the writer thread, never in a handler: the handler contract allows only NowSeconds. Both are lock-free reads (an Interlocked read of the
    // host's count of lost audio and a Volatile read of the station's count of dropped bursts), so they take no lock and are safe from any thread. They are the values when the line is written.
    private byte[] WithCounters(byte[] line)
    {
        OfdmFmStationHost? host = _host;
        if (host is null)
        {
            return line;
        }

        byte[] extra = Encoding.ASCII.GetBytes($",\"audio_lost\":{host.AudioLostCount.ToString(CultureInfo.InvariantCulture)},\"bursts_dropped\":{host.BurstsDropped.ToString(CultureInfo.InvariantCulture)}}}\n");
        var joined = new byte[line.Length - 2 + extra.Length];
        line.AsSpan(0, line.Length - 2).CopyTo(joined);
        extra.CopyTo(joined, line.Length - 2);
        return joined;
    }

    private void Fail(Exception e)
    {
        if (_failed)
        {
            return;
        }

        _failed = true;
        try
        {
            _failure?.Invoke($"run log stopped: {Ascii(e.Message)}");
        }
        catch (Exception)
        {
            // A failure callback that throws must not take the writer thread with it.
        }
    }

    private static string Ascii(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            sb.Append(c is >= ' ' and <= '~' ? c : ' ');
        }

        return sb.ToString();
    }

    private void Emit(Rec record, bool counters = false)
    {
        byte[] line = record.Finish();
        lock (_gate)
        {
            _counts[record.Kind] = _counts.GetValueOrDefault(record.Kind) + 1;
        }

        TryAdd(line, counters);
    }

    private void TryAdd(byte[] line, bool counters = false)
    {
        try
        {
            if (_queue.TryAdd(new Item(line, counters)))
            {
                Interlocked.Increment(ref _written);
            }
        }
        catch (InvalidOperationException)
        {
            // Completed by Dispose while a handler was running: the record is dropped.
        }
    }

    // ---- records ----

    private Rec Begin(string kind, double? t) => new(kind, _time.GetUtcNow(), t);

    private Rec Begin(string kind) => Begin(kind, _host?.NowSeconds);

    private Rec Start(OfdmFmRunInfo info, double t)
    {
        Rec r = Begin("start", t);
        r.Int("schema", SchemaVersion);
        r.Str("program", info.Program);
        r.Str("version", info.Version);
        r.Str("library", $"M0LTE.OfdmFm {ProgramVersion(typeof(OfdmStation).Assembly)}");
        r.Str("callsign", info.Callsign);
        r.Str("device", info.Device);
        if (info.Settings is { Count: > 0 })
        {
            r.Object("settings", info.Settings);
        }

        return r;
    }

    private byte[] End(OfdmFmStationHost? host)
    {
        Rec r;
        if (host is null)
        {
            r = Begin("end", null);
        }
        else
        {
            r = Begin("end", host.NowSeconds);
            r.Int("audio_lost", host.AudioLostCount);
            r.Int("bursts_dropped", host.BurstsDropped);
            r.Array("key_up_leads", host.KeyUpLeads, (w, k) =>
            {
                w.WriteStartObject();
                w.WriteNumber("from_key", k.FromKey);
                w.WriteNumber("measured", k.Measured);
                w.WriteNumber("unmeasured", k.Unmeasured);
                Rec.Number(w, "min_ms", k.MinimumMilliseconds);
                Rec.Number(w, "median_ms", k.MedianMilliseconds);
                Rec.Number(w, "max_ms", k.MaximumMilliseconds);
                w.WriteEndObject();
            });
        }

        KeyValuePair<string, long>[] counts;
        lock (_gate)
        {
            counts = [.. _counts];
        }

        r.Counts("counts", counts);
        return r.Finish();
    }

    /// <summary>An assembly's informational version without the build metadata after a plus, else its assembly version: the version a program names itself by.</summary>
    public static string ProgramVersion(System.Reflection.Assembly assembly)
    {
        string? informational = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        string version = informational ?? assembly.GetName().Version?.ToString() ?? "unknown";
        int plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }

    // ---- the host's events ----

    internal void OnSendAccepted(SendAcceptedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("queued");
        r.Str("dir", "tx");
        r.Int("tag", e.Tag.Value);
        r.Str("to", Address(e.To));
        r.Int("protocol", e.Protocol);
        r.Int("bytes", e.Bytes);
        r.Bool("report_wanted", e.ReportWanted);
        r.Str("priority", e.Priority == SendPriority.Expedited ? "expedited" : "ordinary");
        r.Int("format", e.Format);
        r.Int("band", BandOf(e.Format));
        Emit(r);
    }

    internal void OnTransmitted(TransmittedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("transmitted");
        r.Str("dir", "tx");
        r.Int("tag", e.Tag.Value);
        r.Str("to", Address(e.Address));
        r.Int("burst", e.Burst);
        r.Int("format", e.Format);
        r.Int("band", BandOf(e.Format));
        r.Num("rate_bps", e.RateBitsPerSecond);
        r.Num("airtime_s", e.AirtimeSeconds);
        r.Num("out_s", e.TimeOutSeconds);
        r.Num("reply_wait_typical_s", e.ReplyWaitTypicalSeconds);
        r.Num("reply_wait_upper_s", e.ReplyWaitUpperSeconds);
        Emit(r);
    }

    internal void OnDropped(DroppedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("dropped");
        r.Str("dir", "tx");
        r.Int("tag", e.Tag.Value);
        r.Str("reason", e.Reason.ToString());
        Emit(r);
    }

    internal void OnModemSent(ModemSentEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("modem_sent");
        r.Str("dir", "tx");
        r.Str("what", e.Kind.ToString());
        r.Int("format", e.Format);
        r.Int("band", BandOf(e.Format));
        Emit(r);
    }

    // What the contract promises is that a burst's BurstFinished carries the same From as its Receiving, not that brackets close in the order they opened: the station keeps overlapping bursts sorted
    // by start sample, so two senders' bursts can close out of header order. A burst is therefore closed, and a datagram attributed, by sender: to the oldest open burst with the same From, else (a datagram
    // whose sender was learned from the burst) the oldest open burst with no sender known, else the oldest open one.
    internal void OnReceiving(ReceivingEvent e)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            _open.Add(new OpenBurst(e));
        }
    }

    internal void OnReceived(ReceivedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        int length = e.Datagram.Length;
        string? forAddress = e.For is { } f ? Address(f) : null;
        OpenBurst? burst;
        lock (_gate)
        {
            burst = e.From is { } from
                ? _open.Find(o => SameSender(o.Header.From, from)) ?? _open.Find(o => o.Header.From.IsEmpty) ?? (_open.Count > 0 ? _open[0] : null)
                : _open.Count > 0 ? _open[0] : null;
        }

        if (burst is null)
        {
            // A modem that does not bracket its bursts: the datagram is the burst.
            Rec r = Begin("decoded");
            r.Str("dir", "rx");
            r.Str("from", e.From is { } from ? Address(from) : null);
            r.Int("datagrams", 1);
            r.Int("bytes", length);
            r.Num("quality_db", e.QualityDb);
            r.Str("addressing", e.Addressing.ToString());
            r.Str("for", forAddress);
            Emit(r);
            return;
        }

        burst.Datagrams++;
        burst.Bytes += length;
        if (e.QualityDb is double quality && double.IsFinite(quality))
        {
            burst.Quality = burst.Quality is double lowest ? Math.Min(lowest, quality) : quality;
        }

        burst.Addressing ??= e.Addressing;
        burst.For ??= forAddress;
    }

    private static bool SameSender(LinkAddress a, LinkAddress b) =>
        a.IsEmpty ? b.IsEmpty : !b.IsEmpty && a.Key == b.Key;

    internal void OnBurstFinished(BurstFinishedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        OpenBurst? burst;
        lock (_gate)
        {
            burst = _open.Find(o => SameSender(o.Header.From, e.From)) ?? (_open.Count > 0 ? _open[0] : null);
            if (burst is not null)
            {
                _open.Remove(burst);
            }
        }

        Rec r = Begin(e.Decoded ? "decoded" : "failed");
        r.Str("dir", "rx");
        r.Str("from", Address(e.From));
        if (burst is not null)
        {
            r.Num("expected_end_s", burst.Header.ExpectedEndSeconds);
            if (e.Decoded)
            {
                r.Int("datagrams", burst.Datagrams);
                r.Int("bytes", burst.Bytes);
                r.Num("quality_db", burst.Quality);
                r.Str("addressing", burst.Addressing?.ToString());
                r.Str("for", burst.For);
            }
        }

        Emit(r, counters: !e.Decoded);
    }

    internal void OnBurstNotDecoded(BurstNotDecodedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("peer_failed");
        r.Str("dir", "tx");
        r.Str("to", Address(e.Address));
        r.Array("tags", e.Tags, (w, tag) => w.WriteNumberValue(tag.Value));
        Emit(r);
    }

    internal void OnPathReport(PathReportEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("path_report");
        r.Str("dir", "rx");
        r.Str("from", Address(e.Address));
        r.Int("recommended_format", e.RecommendedFormat);
        r.Int("recommended_band", BandOf(e.RecommendedFormat));
        r.Bool("failed", e.Failed);
        Emit(r);
    }

    internal void OnLinkState(LinkStateEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("link_state");
        r.Str("address", Address(e.Address));
        r.Bool("located", e.Located);
        r.Int("format", e.Format);
        r.Int("band", BandOf(e.Format));
        r.Num("rate_bps", e.RateBitsPerSecond);
        r.Num("recommended_rate_bps", e.RecommendedRateBitsPerSecond);
        r.Int("datagram_room", e.DatagramRoom);
        r.Int("burst_room", e.BurstRoom);
        r.Str("knowledge", e.Knowledge.ToString());
        r.Num("age_s", e.AgeSeconds);
        r.Bool("gone", e.Gone);
        r.Str("path_state", e.PathState?.ToString());
        r.Num("reply_wait_typical_s", e.ReplyWaitTypicalSeconds);
        r.Num("reply_wait_upper_s", e.ReplyWaitUpperSeconds);
        Emit(r);
    }

    internal void OnIdentified(IdentifiedEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("identification");
        r.Str("dir", "rx");
        r.Str("callsign", e.Callsign);
        r.Int("capability", e.Capability);
        Emit(r);
    }

    internal void OnIdentificationStarted(DateTimeOffset when)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("identification_sent");
        r.Str("dir", "tx");
        Emit(r);
    }

    internal void OnMorseIdentSent(string text)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("morse_sent");
        r.Str("dir", "tx");
        r.Str("text", text);
        Emit(r);
    }

    internal void OnChannelBusy(ChannelBusyEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("channel_busy");
        r.Bool("busy", e.Busy);
        Emit(r);
    }

    internal void OnOccupancy(ChannelOccupancyEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("occupancy");
        r.Share("minute", e.LastMinute);
        r.Share("ten_minutes", e.LastTenMinutes);
        Emit(r, counters: true);
    }

    internal void OnCongestion(CongestionEvent e)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("congestion");
        r.Str("address", Address(e.Address));
        r.Bool("writable", e.Writable);
        Emit(r);
    }

    internal void OnNotice(string line)
    {
        if (_disposed)
        {
            return;
        }

        Rec r = Begin("notice");
        r.Str("text", line);
        Emit(r);
    }

    // ---- helpers ----

    private static int? BandOf(int? format) =>
        format is int f && f is >= 0 and < StandardFormats.Count ? StandardFormats.Describe(f).Band : null;

    /// <summary>A link address as text: its ASCII when it is printable, else <c>0x</c> and hex, <c>key:</c> and the key in hex when only the key is known, <c>*</c> for everyone, null for none.</summary>
    internal static string? Address(LinkAddress address)
    {
        if (address.IsEveryone)
        {
            return "*";
        }

        if (address.IsKeyOnly)
        {
            return "key:" + address.Key.ToString("x8", CultureInfo.InvariantCulture);
        }

        if (address.IsEmpty)
        {
            return null;
        }

        ReadOnlySpan<byte> bytes = address.Bytes;
        foreach (byte b in bytes)
        {
            if (b is < 0x21 or > 0x7E)
            {
                return "0x" + Convert.ToHexString(bytes).ToLowerInvariant();
            }
        }

        return Encoding.ASCII.GetString(bytes);
    }

    /// <summary>One record under construction. The common fields come first, in a fixed order, then the kind's own.</summary>
    private sealed class Rec
    {
        private readonly ArrayBufferWriter<byte> _buffer = new(256);
        private readonly Utf8JsonWriter _json;

        public Rec(string kind, DateTimeOffset utc, double? t)
        {
            Kind = kind;
            _json = new Utf8JsonWriter(_buffer);
            _json.WriteStartObject();
            _json.WriteString("kind", kind);
            _json.WriteString("utc", utc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            Num("t", t);
        }

        public string Kind { get; }

        public void Str(string name, string? value)
        {
            if (value is not null)
            {
                _json.WriteString(name, value);
            }
        }

        public void Int(string name, long? value)
        {
            if (value is long v)
            {
                _json.WriteNumber(name, v);
            }
        }

        public void Bool(string name, bool value) => _json.WriteBoolean(name, value);

        public void Num(string name, double? value) => Number(_json, name, value);

        public static void Number(Utf8JsonWriter w, string name, double? value)
        {
            if (value is double v && double.IsFinite(v))
            {
                w.WriteNumber(name, Math.Round(v, 3));
            }
        }

        public void Object(string name, IReadOnlyList<KeyValuePair<string, string>> values)
        {
            _json.WriteStartObject(name);
            foreach (KeyValuePair<string, string> pair in values)
            {
                _json.WriteString(pair.Key, pair.Value);
            }

            _json.WriteEndObject();
        }

        public void Counts(string name, IReadOnlyList<KeyValuePair<string, long>> values)
        {
            _json.WriteStartObject(name);
            foreach (KeyValuePair<string, long> pair in values)
            {
                _json.WriteNumber(pair.Key, pair.Value);
            }

            _json.WriteEndObject();
        }

        public void Array<T>(string name, IEnumerable<T> items, Action<Utf8JsonWriter, T> write)
        {
            _json.WriteStartArray(name);
            foreach (T item in items)
            {
                write(_json, item);
            }

            _json.WriteEndArray();
        }

        public void Share(string name, ChannelOccupancyShare share)
        {
            _json.WriteStartObject(name);
            Number(_json, "busy", share.Busy);
            Number(_json, "own", share.Own);
            Number(_json, "others_read", share.OthersRead);
            Number(_json, "unreadable", share.Unreadable);
            _json.WriteEndObject();
        }

        public byte[] Finish()
        {
            _json.WriteEndObject();
            _json.Flush();
            _json.Dispose();
            var line = new byte[_buffer.WrittenCount + 1];
            _buffer.WrittenSpan.CopyTo(line);
            line[^1] = (byte)'\n';
            return line;
        }
    }
}
