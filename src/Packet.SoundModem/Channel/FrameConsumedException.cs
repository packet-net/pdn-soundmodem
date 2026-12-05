namespace Packet.SoundModem.Channel;

/// <summary>
/// A port took a frame out of the channel's hands without transmitting it: the frame was for the
/// port itself, such as the reserved identity frame of the adaptive station. The channel raises
/// nothing for it, so it is not announced as transmitted, written to the frame log or answered by
/// ACKMODE; the task faults with this type so a caller that was waiting knows it will not go on air.
/// </summary>
internal sealed class FrameConsumedException(string message) : InvalidOperationException(message);
