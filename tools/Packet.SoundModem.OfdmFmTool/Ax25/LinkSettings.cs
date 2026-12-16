using Packet.Ax25.Session;
using Packet.Core;
using Packet.SoundModem.Modems.OfdmFmStation;
using LinkTuner = M0LTE.OfdmFm.Hosting.LinkTuner;
using OfdmFmLinkTuning = Packet.Ax25.OfdmFm.OfdmFmLinkTuning;

namespace Packet.SoundModem.OfdmFmTool.Ax25;

/// <summary>
/// The AX.25 link's starting timers and window. The first exchange from cold holds two identifications with Morse (about 25 s), so the acknowledgement timer starts high, and the window at one frame: both are then set from
/// what the modem says about the link (<see cref="LinkTuner"/>). The timer is started from <c>Transmitted</c>, not from the moment a frame was handed to the modem. Numbering is modulo 128 (SABME), which the stack
/// falls back from for a peer that cannot; frames are 256 bytes, which the modem carries at any rate it has.
/// </summary>
internal static class LinkSettings
{
    public static readonly TimeSpan T1 = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan T2 = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan T3 = TimeSpan.FromSeconds(120);

    public const int Retries = 10;

    public const int FirstContactWindow = 1;

    /// <summary>The largest information field the stack is held to, and so the most one I frame carries. It stays well inside the 331 bytes one burst carries at the slowest rate.</summary>
    public const int Paclen = OfdmFmLinkTuning.Paclen;

    public static Ax25ListenerOptions Options(Callsign call, Action<Ax25Session> configure) => new()
    {
        MyCall = call,
        PortName = "ofdm-fm",
        T1V = LinkTuner.FirstContactT1,
        T2 = T2,
        T3 = T3,
        N2 = Retries,
        K = FirstContactWindow,
        PreferExtendedConnect = true,
        PreConnectXidNegotiatesSrej = false,
        RestartT1OnTxComplete = true,
        ConfigureSession = configure,
    };
}
