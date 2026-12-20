using Packet.ModemHost;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>What one traffic run sent to the far end.</summary>
internal sealed record TrafficSentSummary(uint ToKey, string To, long Sent, long Transmitted, long Dropped, long Bytes, double KbitPerSecond);

/// <summary>What was received from one sender: traffic counters and the station's bursts from it.</summary>
internal sealed record TrafficReceivedSummary(uint Key, string From, long Received, long Lost, long Duplicates, long Bytes, double KbitPerSecond, int Decoded, int Failed);

/// <summary>The end of a traffic run, or what listen heard when it stopped.</summary>
internal sealed record TrafficSummary(TrafficSentSummary? Sent, IReadOnlyList<TrafficReceivedSummary> Received)
{
    /// <summary>One line each: the sent direction when there was one, then one line per sender heard.</summary>
    public IEnumerable<string> Lines()
    {
        if (Sent is { } sent)
        {
            string dropped = sent.Dropped == 1 ? "1 dropped" : $"{sent.Dropped} dropped";
            yield return $"Traffic sent to {sent.To}: {sent.Sent} sent, {sent.Transmitted} transmitted, {dropped}, {Rate(sent.KbitPerSecond)} kbit/s out";
        }

        foreach (TrafficReceivedSummary received in Received)
        {
            string duplicates = received.Duplicates == 1 ? "1 duplicate" : $"{received.Duplicates} duplicates";
            yield return $"Traffic from {received.From}: {received.Received} received, {received.Lost} lost, {duplicates}, {received.Bytes} bytes, {Rate(received.KbitPerSecond)} kbit/s in, {received.Decoded} bursts decoded, {received.Failed} failed";
        }
    }

    private static string Rate(double kbit) => PingSummary.Rate(kbit * 1000.0);
}

/// <summary>The previous run's figures when a sender restarts at sequence 1 with a newer send time.</summary>
internal readonly record struct TrafficRestart(long Received, long Lost, long Duplicates, long Bytes);

/// <summary>Counts one sender's traffic datagrams by sequence number: gaps, duplicates, reordering and a restarted far end included.</summary>
internal sealed class TrafficCounts
{
    private readonly HashSet<uint> _seen = [];
    private DateTimeOffset? _lastSentUtc;
    private DateTimeOffset? _firstOneSentUtc;

    public uint NextExpected { get; private set; }

    public long Received { get; private set; }

    public long Lost { get; private set; }

    public long Duplicates { get; private set; }

    public long Bytes { get; private set; }

    public TrafficRestart? Add(uint sequence, int bytes) => Add(sequence, DateTimeOffset.UnixEpoch, bytes);

    public TrafficRestart? Add(uint sequence, DateTimeOffset sentUtc, int bytes)
    {
        TrafficRestart? restart = null;
        if (sequence == 1 && _seen.Count > 0)
        {
            bool restartAtOne = _firstOneSentUtc is { } firstOne
                ? sentUtc != firstOne
                : _lastSentUtc is { } last && sentUtc > last;
            if (restartAtOne)
            {
                restart = new TrafficRestart(Received, Lost, Duplicates, Bytes);
                Reset();
            }
        }

        _lastSentUtc = sentUtc;
        if (sequence == 1)
        {
            _firstOneSentUtc ??= sentUtc;
        }

        Received++;
        Bytes += bytes;
        if (!_seen.Add(sequence))
        {
            Duplicates++;
            return restart;
        }

        if (_seen.Count == 1)
        {
            NextExpected = sequence + 1;
            return restart;
        }

        if (sequence > NextExpected)
        {
            Lost += sequence - NextExpected;
            NextExpected = sequence + 1;
        }
        else if (sequence == NextExpected)
        {
            NextExpected++;
        }
        else if (Lost > 0)
        {
            Lost--;
        }

        return restart;
    }

    private void Reset()
    {
        _seen.Clear();
        _lastSentUtc = null;
        _firstOneSentUtc = null;
        NextExpected = 0;
        Received = 0;
        Lost = 0;
        Duplicates = 0;
        Bytes = 0;
    }
}

/// <summary>Mutable counters of one sending run, built up by the traffic loop.</summary>
internal sealed class TrafficSentTracker(LinkAddress to, uint toKey, string name)
{
    public LinkAddress To { get; } = to;

    public uint ToKey { get; } = toKey;

    public string Name { get; } = name;

    public long Sent { get; set; }

    public long Transmitted { get; set; }

    public long Dropped { get; set; }

    public long Bytes { get; set; }
}
