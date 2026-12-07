using M0LTE.OfdmFm;

namespace Packet.SoundModem.Modems.OfdmFmStation;

/// <summary>What the modem says about the link to a peer, as <see cref="LinkStateEvent"/> gives it, in the terms the tuner needs.</summary>
/// <param name="Located">The station knows where the peer's address lives. Until it does, the link is at first contact.</param>
/// <param name="OutBitsPerSecond">The rate the station sends to the peer at, or null if not known.</param>
/// <param name="BackBitsPerSecond">The rate the station has told the peer it can send back at, or null if not told yet.</param>
/// <param name="BurstRoomBytes">The bytes one burst to the peer carries within the station's airtime ceiling, at the format in use.</param>
/// <param name="ReplyWaitUpperSeconds">The upper reply wait for a full burst at the format in use, or null when the peer is not located.</param>
public readonly record struct LinkView(
    bool Located,
    double? OutBitsPerSecond,
    double? BackBitsPerSecond,
    int BurstRoomBytes,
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
/// (<see cref="FrameBytes"/>) and the two-byte datagram length the room already leaves for. At least 1, at most <see cref="MostFrames"/>, and the stack clamps it again to modulus - 1 (127 for the mod-128
/// links this tool uses). At first contact the room carries one frame; at the top rate it is the cap.</para>
/// <para><b>T1V.</b> The timer starts when our burst has left and has to reach the start of the peer's reply: the upper reply wait for its first sample, plus <see cref="NoticeAllowance"/> to notice it. It does not cover
/// the reply burst, our decode of it or the peer's channel occupancy: the stack holds T1 while the transport says the channel is busy or a burst is being decoded (<see cref="OfdmFmAx25Transport"/>, <c>ILinkAdvisor</c>),
/// so a reply that has begun cannot be cut short by the timer. A lost acknowledgement then costs the reply wait and 1.5 s, not the reply wait and a full reply burst and its decode. The reply wait assumes the peer's stack acknowledges within about 1 s (packet.net's T2); a longer T2, such as the Linux kernel AX.25's
/// 3 s, waits for story 2.2's measured turn-round. Until the link is located and a rate is known each way it is <see cref="FirstContactT1"/>: a cold exchange holds two identifications with Morse.</para>
/// </remarks>
public static class LinkTuner
{
    /// <summary>The most frames a window may hold. The stack's modulus clamp is higher (127 for mod 128).</summary>
    public const int MostFrames = 32;

    /// <summary>The information field the link is held to, the same as <c>LinkSettings.Paclen</c> in the tool.</summary>
    public const int Paclen = 256;

    /// <summary>A frame in a burst: the paclen and the longest AX.25 header (two addresses, a two-byte extended control field and a PID). The datagram's two-byte length is separate.</summary>
    public const int FrameBytes = Paclen + 17;

    /// <summary>What T1 allows beyond the upper reply wait: the time to notice that the reply has begun. The library's notice time without a carrier indication is 1.203 s; the rest is margin. A reply that has begun holds T1 (the stack
    /// holds it while the transport is busy), so the timer need not cover the reply burst or our decode of it. Fixed, like the transport's decode limit.</summary>
    public static readonly TimeSpan NoticeAllowance = TimeSpan.FromSeconds(1.5);

    /// <summary>The timer before the link is located and both rates are known.</summary>
    public static readonly TimeSpan FirstContactT1 = TimeSpan.FromSeconds(30);

    /// <summary>The tuning for a <see cref="LinkStateEvent"/>.</summary>
    public static Tuning Compute(LinkStateEvent link) => Compute(LinkView.From(link));

    /// <summary>The tuning for what the modem says about a link.</summary>
    public static Tuning Compute(LinkView link) => Compute(link, null);

    /// <summary>The tuning for what the modem says about a link, with the timer from <paramref name="timer"/> (upper reply wait, rate back) instead of <see cref="Timer"/>. A test's seam, to put two timer rules through the same bench.</summary>
    internal static Tuning Compute(LinkView link, Func<double, double, TimeSpan>? timer)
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

        int k = Math.Clamp(link.BurstRoomBytes / (FrameBytes + 2), 1, MostFrames);
        return new Tuning(k, timer is null ? Timer(replyWait) : timer(replyWait, backRate));
    }

    /// <summary>The timer for a burst that has just gone: its upper reply wait plus <see cref="NoticeAllowance"/>.</summary>
    /// <param name="replyWaitUpperSeconds">The burst's <see cref="TransmittedEvent.ReplyWaitUpperSeconds"/>, which already includes the neighbour's decode of it.</param>
    public static TimeSpan Timer(double replyWaitUpperSeconds) => TimeSpan.FromSeconds(Math.Max(0, replyWaitUpperSeconds) + NoticeAllowance.TotalSeconds);
}
