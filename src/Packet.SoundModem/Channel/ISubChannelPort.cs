namespace Packet.SoundModem.Channel;

/// <summary>
/// A mode on a KISS sub-channel that is not an <see cref="Modems.IModem"/>: it takes whole frames
/// and decides for itself when they go on air. Added with <see cref="SoundModemChannel.AddPort"/>;
/// what it receives it hands up with <see cref="SoundModemChannel.DeliverReceived"/>.
/// </summary>
/// <remarks>
/// KISS servers, ACKMODE, the frame log, the journal and the in-process transport reach it through
/// <see cref="SoundModemChannel.EnqueueTransmit(int, byte[])"/> and the channel's receive events, exactly as
/// they reach a modem. A port may also implement <see cref="Modems.IHardwareControllable"/> to
/// take SETHW. The channel's CSMA loop, transmit lease and sample feed never see a port.
/// </remarks>
public interface ISubChannelPort
{
    /// <summary>The mode's name, as shown wherever a modem's would be.</summary>
    string Mode { get; }

    /// <summary>
    /// True when the modem itself decides when, how fast and with what lead-in a frame goes out,
    /// so the KISS link and channel-access settings a host sends (TXDELAY, persistence, slot time,
    /// TXTAIL and the link timers) do not apply to it. The KISS server warns once per setting and
    /// counts the rest instead of changing them. False for an ordinary port, and for every
    /// <see cref="Modems.IModem"/>.
    /// </summary>
    bool ModemDriven => false;

    /// <summary>Sends one frame. The task completes when the frame has gone on air and faults
    /// when it was refused or dropped; the channel announces the frame accordingly.</summary>
    Task Transmit(byte[] frame);

    /// <summary>
    /// The UI frame a host should be sent when its frame could not go on air because the modem has
    /// no callsign yet: a made-up frame addressed back to the frame's sender, saying what to do. Null
    /// (the default) when this port has nothing to say, or when the frame does not name a sender.
    /// </summary>
    byte[]? UnidentifiedAdvisory(byte[] frame) => null;

    /// <summary>
    /// A KISS link or channel-access setting was sent for this port and is ignored because
    /// <see cref="ModemDriven"/> is true. The port counts it; the KISS server calls this once per
    /// command received, however many hosts send it. An ordinary port is never called.
    /// </summary>
    /// <param name="setting">The setting's name in KISS's own spelling, lower case: <c>txdelay</c>, <c>persistence</c>, <c>slottime</c> or <c>txtail</c>.</param>
    void NoteIgnoredKissSetting(string setting)
    {
    }
}
