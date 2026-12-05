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
/// <para><b>T1V.</b> The timer starts when our burst has left and covers the whole turn: the upper reply wait for the first sample of the peer's reply, the airtime of a full reply burst at the rate back
/// (lead-in, opening and payload; at least the station's 2.5 s ceiling, or one long frame at a slow rate), our decode of that reply burst, and the peer's channel occupancy while T1 cannot yet be suspended on
/// the AX.25 busy signal (story 2.4), which the old tuner covered with 2 s. The reply wait assumes the peer's stack acknowledges within about 1 s (packet.net's T2); a longer T2, such as the Linux kernel AX.25's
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

    /// <summary>The most audio one burst carries: the station's 2.5 s ceiling, lead-in and opening included.</summary>
    public static readonly TimeSpan BurstCeiling = TimeSpan.FromSeconds(2.5);

    /// <summary>The lead-in and opening of a burst, from the library's figures: 88 ms of lead and the slowest opening.</summary>
    public static readonly TimeSpan BurstOverhead = TimeSpan.FromSeconds(0.5);

    /// <summary>The peer's channel occupancy a T1 cannot yet be suspended on, until story 2.4: the old tuner's 2 s.</summary>
    public static readonly TimeSpan PeerChannelWait = TimeSpan.FromSeconds(2);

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

        int k = Math.Clamp(link.BurstRoomBytes / (FrameBytes + 2), 1, MostFrames);
        return new Tuning(k, Timer(replyWait, backRate));
    }

    /// <summary>The timer for a burst that has just gone: its upper reply wait, a full reply burst at the rate back, our decode of it and the peer's channel occupancy.</summary>
    /// <param name="replyWaitUpperSeconds">The burst's <see cref="TransmittedEvent.ReplyWaitUpperSeconds"/>, which already includes the neighbour's decode of it.</param>
    /// <param name="backBitsPerSecond">The rate the neighbour sends back at. Refused when not known: a timer for an unknown back rate would cover the wrong burst.</param>
    public static TimeSpan Timer(double replyWaitUpperSeconds, double? backBitsPerSecond)
    {
        if (backBitsPerSecond is not > 0)
        {
            throw new ArgumentOutOfRangeException(nameof(backBitsPerSecond), "the rate back is not known, so the reply burst's airtime is not either");
        }

        double backRate = backBitsPerSecond.Value;

        // A full burst is the station's ceiling, or one long frame that goes whole at a slow rate; the lead-in and opening are the library's.
        double fullBurst = Math.Max(BurstCeiling.TotalSeconds, ((FrameBytes + 2) * 8 / backRate) + BurstOverhead.TotalSeconds);

        // Our own decode of the reply burst is the same measured Pi 4 figure the library's reply wait uses.
        double ourDecode = ReplyWait.PeerDecodeFactor * fullBurst;
        return TimeSpan.FromSeconds(Math.Max(0, replyWaitUpperSeconds) + fullBurst + ourDecode + PeerChannelWait.TotalSeconds);
    }
}
