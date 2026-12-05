using M0LTE.OfdmFm;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>What the modem says about the link to a peer, as <see cref="LinkStateEvent"/> gives it, in the terms the tuner needs.</summary>
/// <param name="Located">The station knows where the peer's address lives. Until it does, the link is at first contact.</param>
/// <param name="OutBitsPerSecond">The rate the station sends to the peer at, or null if not known.</param>
/// <param name="BackBitsPerSecond">The rate the station has told the peer it can send back at, or null if not told yet.</param>
/// <param name="BurstRoom">The bytes one burst to the peer carries within the station's airtime ceiling, at the format in use.</param>
/// <param name="ReplyWaitTypicalSeconds">The typical reply wait for the path, or null when the peer is not located.</param>
/// <param name="ReplyWaitUpperSeconds">The upper reply wait for the path, or null when the peer is not located.</param>
public readonly record struct LinkView(
    bool Located,
    double? OutBitsPerSecond,
    double? BackBitsPerSecond,
    int BurstRoom,
    double? ReplyWaitTypicalSeconds,
    double? ReplyWaitUpperSeconds)
{
    /// <summary>The view a <see cref="LinkStateEvent"/> gives.</summary>
    public static LinkView From(LinkStateEvent link)
    {
        return new LinkView(
            link.Located,
            link.RateBitsPerSecond,
            link.RecommendedRateBitsPerSecond,
            link.BurstRoom,
            link.ReplyWaitTypicalSeconds,
            link.ReplyWaitUpperSeconds);
    }
}

/// <summary>The window and the acknowledgement timer to give a link.</summary>
/// <param name="K">Frames in flight, at least 1 and at most <see cref="LinkTuner.MostFrames"/>.</param>
/// <param name="T1V">The acknowledgement timer.</param>
public readonly record struct Tuning(int K, TimeSpan T1V);

/// <summary>
/// Sets the AX.25 window (K) and the acknowledgement timer (T1V) of a link from what the modem says about it. Pure: the numbers and nothing else.
/// </summary>
/// <remarks>
/// <para><b>K.</b> As many frames as one burst to the peer carries: the modem's <see cref="LinkStateEvent.BurstRoom"/>, which is the bytes a burst packs after its prelude and items, divided by a frame
/// (<see cref="FrameBytes"/>) and the two-byte datagram length the room already leaves for. At least 1, at most <see cref="MostFrames"/>. At first contact the room carries one frame; at the top rate it is the cap.</para>
/// <para><b>T1V.</b> With the stack starting T1 when our burst has left, T1 has to cover the upper reply wait and the acknowledgement's own airtime at the rate back. The upper wait is the library's bound
/// from <see cref="TransmittedEvent.TimeOutSeconds"/> to the first sample of a reply: the answer turn, the notice time without a carrier indication, the lead-in and detector frame, the ordinary access wait if the
/// reply misses the first slot, and the neighbour's decode of the burst itself. The acknowledgement is then <see cref="AcknowledgementBytes"/> at the back rate. There is no margin on top: the upper wait is already
/// the upper figure, and a margin would be the guess this replaces. The reply wait assumes the peer's stack acknowledges within about 1 s (packet.net's T2); a longer T2, such as the Linux kernel AX.25's 3 s, waits for
/// story 2.2's measured turn-round. Until the link is located and a rate is known each way it is <see cref="FirstContactT1"/>: a cold exchange holds two identifications with Morse. A
/// peer that is slower than this costs one poll and no more: the stack asks with a poll when T1 runs out.</para>
/// </remarks>
public static class LinkTuner
{
    /// <summary>The most frames a window may hold.</summary>
    public const int MostFrames = 32;

    /// <summary>The information field the link is held to, the same as <c>LinkSettings.Paclen</c> in the tool.</summary>
    public const int Paclen = 256;

    /// <summary>A frame in a burst: the paclen and the longest AX.25 header (two addresses, a two-byte extended control field and a PID). The datagram's two-byte length is separate.</summary>
    public const int FrameBytes = Paclen + 17;

    /// <summary>An acknowledgement in a burst: an RR (two addresses, a control field, no PID), its two-byte datagram length and the burst's From run.</summary>
    public const int AcknowledgementBytes = 15 + 2 + 9;

    /// <summary>The timer before the link is located and both rates are known.</summary>
    public static readonly TimeSpan FirstContactT1 = TimeSpan.FromSeconds(30);

    /// <summary>The tuning for a <see cref="LinkStateEvent"/>.</summary>
    public static Tuning Compute(LinkStateEvent link) => Compute(LinkView.From(link));

    /// <summary>The tuning for what the modem says about a link.</summary>
    public static Tuning Compute(LinkView link)
    {
        if (!link.Located
            || link.OutBitsPerSecond is not { } outRate
            || link.BackBitsPerSecond is not { } backRate
            || outRate <= 0
            || backRate <= 0
            || link.ReplyWaitUpperSeconds is not { } replyWait
            || replyWait <= 0)
        {
            return new Tuning(1, FirstContactT1);
        }

        int k = Math.Clamp(link.BurstRoom / (FrameBytes + 2), 1, MostFrames);
        return new Tuning(k, Timer(replyWait, backRate));
    }

    /// <summary>The timer for a burst that has just gone: its upper reply wait plus the acknowledgement's airtime at the rate back.</summary>
    /// <param name="replyWaitUpperSeconds">The burst's <see cref="TransmittedEvent.ReplyWaitUpperSeconds"/>, which already includes the neighbour's decode of it.</param>
    /// <param name="backBitsPerSecond">The rate the neighbour sends back at, or null when not known.</param>
    public static TimeSpan Timer(double replyWaitUpperSeconds, double? backBitsPerSecond)
    {
        double acknowledgement = backBitsPerSecond is > 0 ? AcknowledgementBytes * 8 / backBitsPerSecond.Value : 0;
        return TimeSpan.FromSeconds(Math.Max(0, replyWaitUpperSeconds) + acknowledgement);
    }
}
