using System.Globalization;
using System.Text;
using M0LTE.OfdmFm;
using Packet.SoundModem.Modems.OfdmFmStation;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// What <c>--live</c> shows: the station's events in, lines of text out. It opens nothing and writes nothing; <see cref="LiveScreen"/> draws it.
/// </summary>
/// <remarks>The station's events come on the receive thread inside the host's lock and the PTT's on the transmitter's, so everything here only takes a short lock of its own and never calls the host.</remarks>
internal sealed class LiveView
{
    /// <summary>The time one column of a graph covers.</summary>
    internal static readonly TimeSpan Column = TimeSpan.FromSeconds(5);

    /// <summary>The most columns a graph has: five minutes.</summary>
    internal const int Columns = 60;

    /// <summary>How many log lines are kept on the screen.</summary>
    internal const int LogLines = 4;

    /// <summary>A failure shows for at least this long, so that a good burst straight after it does not hide it.</summary>
    internal static readonly TimeSpan LeastTrouble = TimeSpan.FromSeconds(5);

    /// <summary>A failure shows for at most this long when nothing is heard after it.</summary>
    internal static readonly TimeSpan MostTrouble = TimeSpan.FromSeconds(30);

    /// <summary>A pause this long starts a new transfer: the bytes and the rate count from there.</summary>
    internal static readonly TimeSpan TransferGap = TimeSpan.FromSeconds(60);

    private const string Green = "\e[1;30;42m";
    private const string Amber = "\e[1;30;43m";
    private const string Red = "\e[1;37;41m";
    private const string Dim = "\e[2m";
    private const string AmberText = "\e[33m";
    private const string RedText = "\e[31m";
    private const string GreenText = "\e[32m";
    private const string Reset = "\e[0m";
    private const int LabelWidth = 24;
    private const int NameWidth = 9;

    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly long _start;
    private readonly string _call;
    private readonly string? _to;
    private readonly uint? _toKey;
    private readonly Dictionary<uint, string> _names = [];
    private readonly Dictionary<uint, LinkStateEvent> _links = [];
    private readonly Queue<string> _lines = new();
    private readonly Graph _sendGraph = new();
    private readonly Graph _receiveGraph = new();
    private Transfer _sent;
    private Transfer _received;
    private uint? _heardKey;
    private CarrierMethod? _carrier;
    private ReceiveLevelMeter? _level;
    private bool _starting;
    private bool _keyed;
    private int _receiving;
    private bool _busy;
    private bool _expecting;
    private string? _fault;
    private string? _trouble;
    private TimeSpan _troubleAt;
    private bool _heardSince;
    private double? _sendRate;
    private readonly Dictionary<string, double> _pathRates = [];
    private double? _lastPathRate;
    private double? _signalDb;
    private ChannelOccupancyShare? _occupancy;
    private int? _lastBurst;
    private int _burstsSent;
    private int _burstsRefused;
    private int _burstsHeard;
    private int _burstsFailed;
    private int _retries;

    /// <param name="call">This station's callsign.</param>
    /// <param name="to">The station the command talks to, or null: the last one heard is shown.</param>
    /// <param name="time">The clock everything is timed on.</param>
    public LiveView(string call, string? to, TimeProvider time)
    {
        _call = call;
        _to = to;
        _toKey = to is null ? null : LinkAddress.FromAscii(to).Key;
        _time = time;
        _start = time.GetTimestamp();
    }

    private TimeSpan Now => _time.GetElapsedTime(_start);

    /// <summary>Follows the station's events. Call it once, before the station is given any audio.</summary>
    /// <param name="host">The station.</param>
    /// <param name="countDatagrams">True when a datagram is the user's data. False under AX.25, where the link says what was delivered.</param>
    /// <param name="carrier">What the station goes by for carrier detect, shown at all times.</param>
    public void Attach(OfdmFmStationHost host, bool countDatagrams, CarrierMethod carrier)
    {
        CarrierFrom(carrier);
        host.Receiving += Receiving;
        host.BurstFinished += BurstFinished;
        host.Received += e => Received(e, countDatagrams);
        host.LinkState += LinkState;
        host.Transmitted += Transmitted;
        host.ModemSent += _ => ModemSent();
        host.BurstNotDecoded += _ => SentNotDecoded();
        host.ChannelBusy += e => ChannelBusy(e.Busy);
        host.ChannelOccupancyReported += e => Occupancy(e.LastMinute);
        host.Trace += e => PathTrace(e.Text);
    }

    /// <summary>Where the carrier detect row is read from.</summary>
    public void CarrierFrom(CarrierMethod carrier)
    {
        lock (_gate)
        {
            _carrier = carrier;
        }
    }

    /// <summary>Where the receive level row is read from. Without it there is no sound card to measure, and the row says so.</summary>
    public void LevelFrom(ReceiveLevelMeter level)
    {
        lock (_gate)
        {
            _level = level;
        }
    }

    /// <summary>The receive level is being set, so nothing is received yet.</summary>
    public void Starting(bool starting)
    {
        lock (_gate)
        {
            _starting = starting;
        }
    }

    /// <summary>The PTT was keyed or released.</summary>
    public void Keyed(bool keyed)
    {
        lock (_gate)
        {
            _keyed = keyed;
            if (keyed)
            {
                _sent.Begin(Now);
            }
        }
    }

    public void Receiving(ReceivingEvent e)
    {
        lock (_gate)
        {
            _receiving++;
            _received.Begin(Now);
        }
    }

    public void BurstFinished(BurstFinishedEvent e)
    {
        lock (_gate)
        {
            _receiving = Math.Max(0, _receiving - 1);
            Heard(e.From);
            if (e.Decoded)
            {
                _burstsHeard++;
                _heardSince = true;
                _expecting = false;
                bool peer = IsPeer(e.From);
                _receiveGraph.Add(Now, peer ? CanHear() : null, rated: peer);
            }
            else
            {
                _burstsFailed++;
                _receiveGraph.Fail(Now);
                Trouble("NOT DECODED");
            }
        }
    }

    public void Received(ReceivedEvent e, bool countDatagram)
    {
        lock (_gate)
        {
            Heard(e.From);
            if (IsPeer(e.From))
            {
                _signalDb = e.QualityDb ?? _signalDb;
            }

            if (countDatagram)
            {
                _received.Add(Now, e.Datagram.Length);
            }
        }
    }

    public void LinkState(LinkStateEvent e)
    {
        lock (_gate)
        {
            Name(e.Address);
            bool wasGone = _links.TryGetValue(e.Address.Key, out LinkStateEvent before) && before.PathState == LinkPathState.Gone;
            _links[e.Address.Key] = e;
            if (e.PathState == LinkPathState.Gone && !wasGone)
            {
                Trouble("NO ANSWER");
            }

            _receiveGraph.Settle(Now, CanHear());
        }
    }

    public void Transmitted(TransmittedEvent e)
    {
        lock (_gate)
        {
            _sendRate = e.RateBitsPerSecond / 1000.0;
            if (e.Burst != _lastBurst)
            {
                // One event for each datagram in the burst.
                _lastBurst = e.Burst;
                _burstsSent++;
                _sendGraph.Add(Now, _sendRate, rated: true);
            }
        }
    }

    /// <summary>The modem sent a burst of its own: a report, a query or an identification.</summary>
    public void ModemSent()
    {
        lock (_gate)
        {
            _burstsSent++;
        }
    }

    /// <summary>The other station said it could not decode a burst of ours.</summary>
    public void SentNotDecoded()
    {
        lock (_gate)
        {
            _burstsRefused++;
            _sendGraph.Fail(Now);
            Trouble("NOT DECODED");
        }
    }

    public void ChannelBusy(bool busy)
    {
        lock (_gate)
        {
            _busy = busy;
        }
    }

    public void Occupancy(ChannelOccupancyShare lastMinute)
    {
        lock (_gate)
        {
            _occupancy = lastMinute;
        }
    }

    /// <summary>What the path from a station is good for, from the trace: the one figure no event gives for a station we have never sent to.</summary>
    public void PathTrace(string text)
    {
        const string Good = " is good for ";
        int at = text.StartsWith("Path from ", StringComparison.Ordinal) ? text.IndexOf(Good, StringComparison.Ordinal) : -1;
        if (at < 0)
        {
            return;
        }

        string figure = text[(at + Good.Length)..].Split(' ')[0];
        if (double.TryParse(figure, NumberStyles.Float, CultureInfo.InvariantCulture, out double kbit))
        {
            lock (_gate)
            {
                _pathRates[text["Path from ".Length..at]] = kbit;
                _lastPathRate = kbit;
                _receiveGraph.Settle(Now, CanHear());
            }
        }
    }

    /// <summary>AX.25's acknowledgement timer ran out.</summary>
    public void Retry()
    {
        lock (_gate)
        {
            _retries++;
            Trouble("RETRY");
        }
    }

    /// <summary>The command waits for the other station, or has stopped waiting. Anything heard ends the wait.</summary>
    public void Expect(bool answer)
    {
        lock (_gate)
        {
            _expecting = answer;
        }
    }

    /// <summary>The command gave up waiting for an answer.</summary>
    public void NoAnswer()
    {
        lock (_gate)
        {
            _expecting = false;
            Trouble("NO ANSWER");
        }
    }

    /// <summary>The PTT or the audio failed. It stays on the screen.</summary>
    public void Fault(string what)
    {
        lock (_gate)
        {
            _fault ??= what;
        }
    }

    /// <summary>User data went out.</summary>
    public void DataSent(int bytes)
    {
        lock (_gate)
        {
            _sent.Add(Now, bytes);
        }
    }

    /// <summary>User data was delivered here.</summary>
    public void DataReceived(int bytes)
    {
        lock (_gate)
        {
            _received.Add(Now, bytes);
        }
    }

    /// <summary>The name of a station known until now by its key.</summary>
    public void Named(uint key, string name)
    {
        lock (_gate)
        {
            _names[key] = name;
        }
    }

    /// <summary>A line of the log worth showing.</summary>
    public void Line(string line)
    {
        lock (_gate)
        {
            _lines.Enqueue(line);
            if (_lines.Count > LogLines)
            {
                _lines.Dequeue();
            }
        }
    }

    /// <summary>The screen now: a fixed number of lines, none longer than <paramref name="width"/> without its colours.</summary>
    public string[] Render(int width, bool colour)
    {
        lock (_gate)
        {
            TimeSpan now = Now;
            (string state, string stateColour) = State(now);
            var rows = new List<string>();

            string peer = PeerKey() is { } key ? PeerName(key) : "nobody yet";
            rows.Add(new Row(width, colour)
                .Add($" {state} ".PadRight(15), stateColour)
                .Add($"  {_call} and {peer}, {Clock(now)}")
                .ToString());

            Row indicators = new Row(width, colour)
                .Add(_keyed ? "[ TX ]" : "[ -- ]", _keyed ? Red : Dim)
                .Add(" ")
                .Add(_receiving > 0 ? "[ RX ]" : "[ -- ]", _receiving > 0 ? Green : Dim);
            if (_occupancy is { } share)
            {
                indicators.Add($"    Channel {Percent(share.Busy)}% busy in the last minute, {Percent(share.Own)}% own");
            }

            rows.Add(indicators.ToString());
            (string method, bool warn) = _carrier?.Short ?? ("", false);
            rows.Add(new Row(width, colour).Add("Carrier ").Add(method, warn ? AmberText : "").ToString());
            rows.Add(LevelRow(_level?.Reading, width, colour));

            string signal = _signalDb is { } db && double.IsFinite(db) ? $"signal {db.ToString("0", CultureInfo.InvariantCulture)} dB" : "";
            AddGraph(rows, width, colour, now, _sendGraph, "Send", _sendRate, "");
            AddGraph(rows, width, colour, now, _receiveGraph, "Can hear", CanHear(), signal);

            string retries = _retries == 1 ? "1 retry" : $"{_retries} retries";
            rows.Add(new Row(width, colour).Add($"Bursts  {_burstsSent} sent, {_burstsRefused} not decoded; {_burstsHeard} received, {_burstsFailed} not decoded; {retries}").ToString());
            rows.Add(new Row(width, colour).Add($"Data    sent {_sent.Text()}; received {_received.Text()}").ToString());
            rows.AddRange(_lines.Select(line => new Row(width, colour).Add(line).ToString()));
            rows.AddRange(Enumerable.Repeat("", LogLines - _lines.Count));
            return [.. rows];
        }
    }

    /// <summary>The hiss as a bar from -60 to 0 dBFS that should end between its two marks, and how it stands in a word.</summary>
    internal static string LevelRow(LevelReading? reading, int width, bool colour)
    {
        Row row = new Row(width, colour).Add("RX level ");
        if (reading is not { } now)
        {
            return row.Add("not measured").ToString();
        }

        string word = now.Level switch
        {
            HissLevel.Finding => "finding",
            HissLevel.None => "no hiss",
            HissLevel.Low => "low",
            HissLevel.High => "high",
            _ => "good",
        };
        string style = now.Clipping ? RedText
            : now.Level is HissLevel.Low or HissLevel.High or HissLevel.None ? AmberText
            : now.Held ? Dim
            : now.Level == HissLevel.Good ? GreenText : "";
        if (now.Clipping)
        {
            word = "clipping";
        }
        else if (now.Held && now.HissDbfs is not null)
        {
            word += ", held";
        }

        const int Steps = 40;
        const double StepDb = 60.0 / Steps;
        int full = now.HissDbfs is { } level ? Math.Clamp((int)Math.Round((level + 60) / StepDb), 0, Steps) : 0;
        int low = (int)Math.Round((ReceiveLevelMeter.LowDbfs + 60) / StepDb);
        int high = (int)Math.Round((ReceiveLevelMeter.HighDbfs + 60) / StepDb);
        string fill = new string('#', full) + new string('.', Steps - full);
        string figure = now.HissDbfs is { } db ? $"{db.ToString("0", CultureInfo.InvariantCulture)} dBFS" : "";
        return row.Add($"{figure,-8} ").Add(word.PadRight(10), style)
            .Add(" [").Add(fill[..low], now.Held ? Dim : style).Add("|").Add(fill[low..high], now.Held ? Dim : style).Add("|").Add(fill[high..], now.Held ? Dim : style).Add("]")
            .ToString();
    }

    private (string Word, string Colour) State(TimeSpan now)
    {
        if (_fault is not null)
        {
            return (_fault, Red);
        }

        if (_trouble is not null)
        {
            TimeSpan age = now - _troubleAt;
            if (age < LeastTrouble || (!_heardSince && age < MostTrouble))
            {
                return (_trouble, Red);
            }
        }

        if (_starting)
        {
            return ("SETTING LEVEL", Amber);
        }

        if (_keyed)
        {
            return ("SENDING", Green);
        }

        if (_receiving > 0)
        {
            return ("RECEIVING", Green);
        }

        if (_expecting || (PeerKey() is { } key && _links.GetValueOrDefault(key).PathState == LinkPathState.BeingQueried))
        {
            return ("WAITING", Amber);
        }

        return _busy ? ("BUSY", Amber) : ("CLEAR", Green);
    }

    private static void AddGraph(List<string> rows, int width, bool colour, TimeSpan now, Graph graph, string label, double? rate, string note)
    {
        int columns = Math.Clamp(width - LabelWidth, 0, Columns);
        (string[] bars, double peak) = graph.Draw(now, columns);
        string[] labels =
        [
            label.PadRight(NameWidth) + (rate is { } known ? $"{Rate(known)} kbit/s" : "-"),
            peak > 0 ? $"{"",NameWidth}peak {Rate(peak)}" : "",
            note.Length > 0 ? $"{"",NameWidth}{note}" : "",
        ];
        for (int i = 0; i < bars.Length; i++)
        {
            Row row = new Row(width, colour).Add(labels[i].PadRight(LabelWidth - 1) + "|");
            foreach (char c in bars[i])
            {
                row.Add(c.ToString(), c == 'x' ? RedText : GreenText);
            }

            rows.Add(row.ToString());
        }
    }

    /// <summary>What the path from the peer is good for, kbit/s: the rate it has been told it can send here at, not the rate a burst came in at, which the modem's events do not give. Another station's figure is never given for the peer.</summary>
    private double? CanHear()
    {
        if (PeerKey() is not { } key)
        {
            return _lastPathRate;
        }

        return _links.GetValueOrDefault(key).RecommendedRateBitsPerSecond is { } back ? back / 1000.0
            : _pathRates.TryGetValue(PeerName(key), out double path) ? path
            : null;
    }

    private string PeerName(uint key) =>
        _toKey == key ? _to! : _names.GetValueOrDefault(key) ?? $"address {key.ToString("x8", CultureInfo.InvariantCulture)}";

    /// <summary>True for a burst from the station shown. With nobody known yet, any burst is.</summary>
    private bool IsPeer(LinkAddress? from) =>
        PeerKey() is not { } key || (from is { IsEmpty: false, IsEveryone: false } sender && sender.Key == key);

    private uint? PeerKey() => _toKey ?? _heardKey;

    private void Heard(LinkAddress? from)
    {
        if (from is { IsEmpty: false, IsEveryone: false } sender)
        {
            _heardKey = sender.Key;
            Name(sender);
        }
    }

    private void Name(LinkAddress address)
    {
        if (address is { IsEmpty: false, IsEveryone: false, IsKeyOnly: false })
        {
            // Kept to what a terminal can show: an address is any bytes at all.
            _names[address.Key] = string.Concat(Encoding.Latin1.GetString(address.Bytes).Select(c => c is >= ' ' and <= '~' ? c : '?'));
        }
    }

    private void Trouble(string what)
    {
        _trouble = what;
        _troubleAt = Now;
        _heardSince = false;
    }

    private static string Rate(double kbit) => PingSummary.Rate(kbit * 1000.0);

    private static string Percent(double share) => (share * 100).ToString("F0", CultureInfo.InvariantCulture);

    private static string Clock(TimeSpan span) => $"{(int)span.TotalMinutes}:{span.Seconds:00}";

    /// <summary>One line, cut at the width, with colours that take no room.</summary>
    private sealed class Row(int width, bool colour)
    {
        private readonly StringBuilder _text = new();
        private int _room = width;

        public Row Add(string text, string style = "")
        {
            string fits = text.Length > _room ? text[.._room] : text;
            _room -= fits.Length;
            bool styled = colour && style.Length > 0 && fits.Trim().Length > 0;
            _text.Append(styled ? style + fits + Reset : fits);
            return this;
        }

        public override string ToString() => _text.ToString();
    }

    /// <summary>The bytes of one direction since its last long pause.</summary>
    private struct Transfer
    {
        private TimeSpan? _from;
        private TimeSpan _active;
        private TimeSpan _delivered;
        private long _bytes;

        /// <summary>A transmission began: the transfer is timed from the first of them.</summary>
        public void Begin(TimeSpan now)
        {
            if (_from is null || now - _active > TransferGap)
            {
                _from = now;
                _bytes = 0;
            }

            _active = now;
        }

        public void Add(TimeSpan now, int bytes)
        {
            Begin(now);
            _bytes += bytes;
            _delivered = now;
        }

        public readonly string Text()
        {
            double seconds = _from is { } from ? (_delivered - from).TotalSeconds : 0;
            return _bytes > 0 && seconds > 0 ? $"{_bytes} bytes at {Rate(_bytes * 8 / seconds / 1000)} kbit/s" : $"{_bytes} bytes";
        }
    }

    /// <summary>The rate over time, one column for each <see cref="Column"/>.</summary>
    private sealed class Graph
    {
        private const int Height = 3;
        private const string Levels = " .:#";

        private readonly (long Index, bool Burst, bool Rated, bool Failed, double Rate)[] _columns = new (long, bool, bool, bool, double)[Columns];

        public void Add(TimeSpan now, double? rate, bool rated)
        {
            ref (long Index, bool Burst, bool Rated, bool Failed, double Rate) column = ref At(now);
            column.Burst = true;
            column.Rated |= rated;
            column.Rate = Math.Max(column.Rate, rate ?? 0);
        }

        public void Fail(TimeSpan now) => At(now).Failed = true;

        /// <summary>The rate became known just after its burst.</summary>
        public void Settle(TimeSpan now, double? rate)
        {
            if (At(now).Rated)
            {
                Add(now, rate, rated: true);
            }
        }

        public (string[] Rows, double Peak) Draw(TimeSpan now, int columns)
        {
            long newest = now.Ticks / Column.Ticks;
            var shown = new (long Index, bool Burst, bool Rated, bool Failed, double Rate)[columns];
            for (int i = 0; i < columns; i++)
            {
                long index = newest - columns + 1 + i;
                if (index >= 0 && _columns[index % Columns].Index == index)
                {
                    shown[i] = _columns[index % Columns];
                }
            }

            double peak = shown.Select(c => c.Rate).DefaultIfEmpty(0).Max();
            var rows = new string[Height];
            for (int row = 0; row < Height; row++)
            {
                int below = (Height - 1 - row) * (Levels.Length - 1);
                rows[row] = string.Concat(shown.Select(c =>
                {
                    if (c.Failed)
                    {
                        return row == Height - 1 ? 'x' : ' ';
                    }

                    // A burst is never less than one step, however slow.
                    int steps = !c.Burst ? 0 : peak > 0 ? Math.Max(1, (int)Math.Round(c.Rate / peak * Height * (Levels.Length - 1))) : 1;
                    return Levels[Math.Clamp(steps - below, 0, Levels.Length - 1)];
                }));
            }

            return (rows, peak);
        }

        private ref (long Index, bool Burst, bool Rated, bool Failed, double Rate) At(TimeSpan now)
        {
            long index = now.Ticks / Column.Ticks;
            ref (long Index, bool Burst, bool Rated, bool Failed, double Rate) column = ref _columns[index % Columns];
            if (column.Index != index)
            {
                column = (index, false, false, false, 0);
            }

            return ref column;
        }
    }
}
