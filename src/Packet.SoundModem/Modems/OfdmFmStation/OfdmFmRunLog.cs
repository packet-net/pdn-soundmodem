using System.Globalization;
using System.Text;
using System.Text.Json;
using M0LTE.OfdmFm;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>
/// The append-only JSON Lines run log of one <see cref="OfdmFmStationHost"/>: one record per burst or attempt, plus one per occupancy report.
/// The schema is in docs/dev/ofdm-fm-runlog.md. The host feeds it from its events and, at Detail trace level, the station's classification and opening quality.
/// </summary>
internal sealed class OfdmFmRunLog : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly Lock _gate = new();
    private readonly StreamWriter _writer;
    private readonly TimeProvider _time;
    private readonly long _start;
    private readonly Func<string?> _station;
    private readonly Queue<PendingReceive> _receives = new();
    private PendingTransmit? _transmit;
    private PendingReportTrace? _reportTrace;
    private string? _identCallsign;
    private double? _identAirtime;
    private bool _disposed;

    public OfdmFmRunLog(string path, TimeProvider time, Func<string?> station)
    {
        _time = time;
        _start = time.GetTimestamp();
        _station = station;
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { NewLine = "\n", AutoFlush = true };
    }

    public void OpenReceive(string? address)
    {
        lock (_gate)
        {
            _receives.Enqueue(new PendingReceive { Address = address });
        }
    }

    public void TraceObserved(TraceEvent e)
    {
        lock (_gate)
        {
            string text = e.Text;
            if (!HandleReceiveTrace(text))
            {
                HandleTransmitTrace(text);
            }
        }
    }

    public void ReceivedDatagram(ReceivedEvent e, uint? trafficSequence)
    {
        lock (_gate)
        {
            if (_receives.Count == 0)
            {
                return;
            }

            PendingReceive pending = _receives.Peek();
            pending.DatagramCount++;
            if (e.QualityDb is double quality)
            {
                pending.QualityDb = quality;
            }

            if (trafficSequence is uint sequence)
            {
                pending.TrafficSeqs.Add(sequence);
            }
        }
    }

    public void Identified(IdentifiedEvent e)
    {
        lock (_gate)
        {
            if (_receives.Count == 0)
            {
                return;
            }

            PendingReceive pending = _receives.Peek();
            pending.Kind = "identification";
            pending.Callsign = e.Callsign;
        }
    }

    public void PathReport(PathReportEvent e, string? address)
    {
        lock (_gate)
        {
            if (_receives.Count == 0)
            {
                return;
            }

            PendingReceive pending = _receives.Peek();
            pending.HasPathReport = true;
            pending.RecommendedFormat = e.RecommendedFormat;
            pending.ReportFailed = e.Failed;
            pending.Address = address ?? pending.Address;
            if (pending.DatagramCount == 0 && pending.Kind is null)
            {
                pending.Kind = "report";
            }
        }
    }

    public void BurstFinished(BurstFinishedEvent e, bool ptt, string? address)
    {
        lock (_gate)
        {
            PendingReceive pending = _receives.Count > 0 ? _receives.Dequeue() : new PendingReceive();
            string kind;
            if (pending.Kind == "identification")
            {
                kind = "identification";
            }
            else if (!e.Decoded)
            {
                kind = "failed";
            }
            else if (pending.DatagramCount == 0 && (pending.Kind == "report" || pending.HasPathReport))
            {
                kind = "report";
            }
            else
            {
                kind = "decoded";
            }

            Dictionary<string, object?> record = Record(pending.Address ?? address, "rx", kind, ptt);
            record["path_format"] = pending.PathFormat;
            if (kind is "decoded" or "identification")
            {
                double? quality = pending.QualityDb ?? pending.SignalDb;
                record["quality_db"] = Num(quality);
            }
            else if (kind == "failed")
            {
                record["opening_quality_db"] = Num(pending.OpeningQualityDb);
                record["classification"] = pending.Classification ?? "unknown";
            }

            if (pending.Callsign is not null)
            {
                record["callsign"] = pending.Callsign;
            }

            if (pending.TrafficSeqs.Count > 0)
            {
                record["traffic_seqs"] = pending.TrafficSeqs.ToArray();
            }

            if (pending.HasPathReport)
            {
                record["recommended_format"] = pending.RecommendedFormat;
                record["report_failed"] = pending.ReportFailed;
            }

            Write(record);
        }
    }

    public void Transmitted(TransmittedEvent e, string? address, uint? trafficSequence, bool ptt)
    {
        lock (_gate)
        {
            if (_transmit is not null && (_transmit.Burst != e.Burst || _transmit.Format != e.Format || Math.Abs(_transmit.AirtimeSeconds - e.AirtimeSeconds) > 1e-9))
            {
                FlushTransmitLocked();
            }

            _transmit ??= new PendingTransmit
            {
                Address = address,
                Format = e.Format,
                RateKbitPerSecond = e.RateBitsPerSecond / 1000.0,
                AirtimeSeconds = e.AirtimeSeconds,
                Burst = e.Burst,
                Ptt = ptt,
            };
            _transmit.Tags.Add(e.Tag.Value);
            if (trafficSequence is uint sequence)
            {
                _transmit.TrafficSeqs.Add(sequence);
            }
        }
    }

    public void FlushTransmits()
    {
        lock (_gate)
        {
            FlushTransmitLocked();
        }
    }

    private void FlushTransmitLocked()
    {
        if (_transmit is not { } pending)
        {
            return;
        }

        _transmit = null;
        Dictionary<string, object?> record = Record(pending.Address, "tx", "transmitted", pending.Ptt);
        record["format"] = pending.Format;
        record["low_hz"] = LowHzOf(pending.Format);
        record["top_hz"] = TopHzOf(pending.Format);
        record["rate_kbit_s"] = Num(pending.RateKbitPerSecond);
        record["airtime_s"] = Num(pending.AirtimeSeconds);
        record["burst"] = pending.Burst;
        record["tags"] = pending.Tags.ToArray();
        if (pending.TrafficSeqs.Count > 0)
        {
            record["traffic_seqs"] = pending.TrafficSeqs.ToArray();
        }

        Write(record);
    }

    public void Dropped(DroppedEvent e, string? address, uint? trafficSequence, bool ptt)
    {
        lock (_gate)
        {
            Dictionary<string, object?> record = Record(address, "tx", "dropped", ptt);
            record["reason"] = DropReasonText(e.Reason);
            record["tags"] = new[] { e.Tag.Value };
            if (trafficSequence is uint sequence)
            {
                record["traffic_seqs"] = new[] { sequence };
            }

            Write(record);
        }
    }

    public void ModemSent(ModemSentEvent e, bool ptt)
    {
        lock (_gate)
        {
            string kind;
            string? address = null;
            string? callsign = null;
            double? airtime = null;
            switch (e.Kind)
            {
                case ModemSentKind.Identification:
                    kind = "identification";
                    callsign = _identCallsign;
                    airtime = _identAirtime;
                    _identCallsign = null;
                    _identAirtime = null;
                    break;
                case ModemSentKind.Report:
                    kind = _reportTrace?.IsQuery == true ? "query" : "report";
                    address = _reportTrace?.Target;
                    _reportTrace = null;
                    break;
                case ModemSentKind.Announcement:
                    kind = "report";
                    address = _reportTrace?.Target;
                    _reportTrace = null;
                    break;
                case ModemSentKind.Clash:
                    kind = "identification";
                    break;
                default:
                    kind = "transmitted";
                    break;
            }

            Dictionary<string, object?> record = Record(address, "tx", kind, ptt);
            record["format"] = e.Format;
            record["low_hz"] = LowHzOf(e.Format);
            record["top_hz"] = TopHzOf(e.Format);
            record["rate_kbit_s"] = RateOf(e.Format);
            record["airtime_s"] = Num(airtime);
            if (callsign is not null)
            {
                record["callsign"] = callsign;
            }

            Write(record);
        }
    }

    public void Occupancy(ChannelOccupancyEvent e, bool ptt)
    {
        lock (_gate)
        {
            Dictionary<string, object?> record = Record(null, "none", "occupancy", ptt);
            record["at_s"] = Num(e.TimeSeconds);
            record["busy"] = Num(e.LastMinute.Busy);
            record["own"] = Num(e.LastMinute.Own);
            record["others"] = Num(e.LastMinute.OthersRead);
            record["unreadable"] = Num(e.LastMinute.Unreadable);
            record["busy_10"] = Num(e.LastTenMinutes.Busy);
            record["own_10"] = Num(e.LastTenMinutes.Own);
            record["others_10"] = Num(e.LastTenMinutes.OthersRead);
            record["unreadable_10"] = Num(e.LastTenMinutes.Unreadable);
            Write(record);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            FlushTransmitLocked();
            _disposed = true;
            _writer.Dispose();
        }
    }

    private bool HandleReceiveTrace(string text)
    {
        if (text.StartsWith("Put the failed burst from ", StringComparison.Ordinal))
        {
            if (_receives.Count == 0)
            {
                return true;
            }

            PendingReceive pending = _receives.Peek();
            pending.Classification = text switch
            {
                _ when text.Contains(" down to a weaker path", StringComparison.Ordinal) => "weaker-path",
                _ when text.Contains(" down to flutter", StringComparison.Ordinal) => "flutter",
                _ when text.Contains(" down to isolated symbols", StringComparison.Ordinal) => "isolated-symbols",
                _ when text.Contains(" down to sudden", StringComparison.Ordinal) => "sudden",
                _ when text.Contains(" down to a hit at the start", StringComparison.Ordinal) => "hit-at-start",
                _ when text.Contains(" down to too ambitious", StringComparison.Ordinal) => "too-ambitious",
                _ => "unknown",
            };
            return true;
        }

        if (text.StartsWith("Measured ", StringComparison.Ordinal))
        {
            int colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0 || _receives.Count == 0)
            {
                return true;
            }

            PendingReceive pending = _receives.Peek();
            bool openingOnly = text.AsSpan(0, colon).Contains(" from the opening only", StringComparison.Ordinal);
            int signalAt = text.IndexOf("signal ", colon, StringComparison.Ordinal);
            int dbAt = signalAt >= 0 ? text.IndexOf(" dB", signalAt, StringComparison.Ordinal) : -1;
            if (signalAt >= 0 && dbAt > signalAt + 7
                && double.TryParse(text.AsSpan(signalAt + 7, dbAt - (signalAt + 7)), NumberStyles.Float, CultureInfo.InvariantCulture, out double signal))
            {
                pending.SignalDb = signal;
                if (openingOnly)
                {
                    pending.OpeningQualityDb = signal;
                }
                else
                {
                    pending.QualityDb ??= signal;
                }
            }

            int formatAt = text.IndexOf("[format ", StringComparison.Ordinal);
            if (formatAt >= 0)
            {
                int from = formatAt + 8;
                int end = from;
                while (end < text.Length && char.IsAsciiDigit(text[end]))
                {
                    end++;
                }

                if (int.TryParse(text.AsSpan(from, end - from), NumberStyles.None, CultureInfo.InvariantCulture, out int format) && format is >= 0 and < StandardFormats.Count)
                {
                    pending.PathFormat = format;
                }
            }

            return true;
        }

        if (text.StartsWith("Heard ", StringComparison.Ordinal) && text.Contains(": identified as ", StringComparison.Ordinal))
        {
            int signalAt = text.LastIndexOf(", signal ", StringComparison.Ordinal);
            int dbAt = signalAt >= 0 ? text.IndexOf(" dB", signalAt + 9, StringComparison.Ordinal) : -1;
            if (signalAt >= 0 && dbAt > signalAt + 9 && _receives.Count > 0
                && double.TryParse(text.AsSpan(signalAt + 9, dbAt - (signalAt + 9)), NumberStyles.Float, CultureInfo.InvariantCulture, out double signal))
            {
                _receives.Peek().QualityDb ??= signal;
            }

            return true;
        }

        return false;
    }

    private void HandleTransmitTrace(string text)
    {
        if (text.StartsWith("Sent identification as ", StringComparison.Ordinal))
        {
            int comma = text.IndexOf(", ", 24, StringComparison.Ordinal);
            if (comma > 24)
            {
                _identCallsign = text[24..comma];
                int air = text.IndexOf(" s on air", comma, StringComparison.Ordinal);
                if (air > comma + 2
                    && double.TryParse(text.AsSpan(comma + 2, air - (comma + 2)), NumberStyles.Float, CultureInfo.InvariantCulture, out double airtime))
                {
                    _identAirtime = airtime;
                }
            }

            return;
        }

        if (text.StartsWith("Sent ", StringComparison.Ordinal))
        {
            const string Query = " a query: asking for a report";
            int queryAt = text.IndexOf(Query, StringComparison.Ordinal);
            if (queryAt > 5)
            {
                _reportTrace = new PendingReportTrace { Target = text[5..queryAt], IsQuery = true };
            }

            return;
        }

        if (!text.StartsWith("Told ", StringComparison.Ordinal) || text.StartsWith("Told by ", StringComparison.Ordinal))
        {
            return;
        }

        const string CanSend = " it can send at ";
        const string NotDecoded = " its burst was not decoded";
        const string IsHere = " that ";
        int notDecodedAt = text.IndexOf(NotDecoded, StringComparison.Ordinal);
        int canSendAt = text.IndexOf(CanSend, StringComparison.Ordinal);
        int cut = -1;
        if (notDecodedAt > 5 && (canSendAt < 0 || notDecodedAt < canSendAt))
        {
            cut = notDecodedAt;
        }
        else if (canSendAt > 5)
        {
            cut = canSendAt;
        }

        if (cut > 5)
        {
            _reportTrace = new PendingReportTrace { Target = text[5..cut] };
            return;
        }

        if (text.EndsWith(" is here", StringComparison.Ordinal))
        {
            int at = text.IndexOf(IsHere, StringComparison.Ordinal);
            if (at > 5)
            {
                _reportTrace = new PendingReportTrace { Target = text[5..at] };
            }
        }
    }

    private Dictionary<string, object?> Record(string? address, string? direction, string kind, bool ptt)
    {
        DateTimeOffset now = _time.GetUtcNow();
        string utc = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        double mono = _time.GetElapsedTime(_start, _time.GetTimestamp()).TotalSeconds;
        return new Dictionary<string, object?>
        {
            ["utc"] = utc,
            ["mono"] = Math.Round(mono, 3),
            ["station"] = _station(),
            ["address"] = address,
            ["direction"] = direction,
            ["kind"] = kind,
            ["format"] = null,
            ["low_hz"] = null,
            ["top_hz"] = null,
            ["rate_kbit_s"] = null,
            ["path_format"] = null,
            ["airtime_s"] = null,
            ["burst"] = null,
            ["quality_db"] = null,
            ["opening_quality_db"] = null,
            ["classification"] = null,
            ["ptt"] = ptt,
            ["tags"] = Array.Empty<long>(),
            ["traffic_seqs"] = Array.Empty<uint>(),
        };
    }

    private void Write(Dictionary<string, object?> record)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _writer.WriteLine(JsonSerializer.Serialize(record, Json));
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static double? LowHzOf(int? format) =>
        format is int f && (uint)f < StandardFormats.Count ? StandardFormats.Describe(f).LowHz : null;

    private static double? TopHzOf(int? format) =>
        format is int f && (uint)f < StandardFormats.Count ? StandardFormats.Describe(f).TopHz : null;

    private static double? RateOf(int? format) =>
        format is int f && (uint)f < StandardFormats.Count ? Num(StandardFormats.Rate(f)) : null;

    private static double? Num(double? value) => value is double v && double.IsFinite(v) ? Math.Round(v, 3) : null;

    private static string DropReasonText(DropReason reason) => reason switch
    {
        DropReason.Cancelled => "cancelled",
        DropReason.LinkClosed => "link-closed",
        DropReason.Expired => "expired",
        DropReason.NoLongerFits => "no-longer-fits",
        _ => "dropped",
    };

    private sealed class PendingReceive
    {
        public string? Address { get; set; }

        public string? Kind { get; set; }

        public string? Callsign { get; set; }

        public int DatagramCount { get; set; }

        public double? QualityDb { get; set; }

        public double? SignalDb { get; set; }

        public double? OpeningQualityDb { get; set; }

        public string? Classification { get; set; }

        public int? PathFormat { get; set; }

        public int? RecommendedFormat { get; set; }

        public bool? ReportFailed { get; set; }

        public bool HasPathReport { get; set; }

        public List<uint> TrafficSeqs { get; } = [];
    }

    private sealed class PendingReportTrace
    {
        public string? Target { get; init; }

        public bool IsQuery { get; init; }
    }

    private sealed class PendingTransmit
    {
        public string? Address { get; init; }

        public int? Format { get; init; }

        public double RateKbitPerSecond { get; init; }

        public double AirtimeSeconds { get; init; }

        public int Burst { get; init; }

        public bool Ptt { get; init; }

        public List<long> Tags { get; } = [];

        public List<uint> TrafficSeqs { get; } = [];
    }
}
