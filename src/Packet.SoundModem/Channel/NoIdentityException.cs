namespace Packet.SoundModem.Channel;

/// <summary>
/// A frame could not go on air because no host has given the station a callsign. A KISS server
/// recognises it to send the host the advisory frame rather than leave it guessing.
/// </summary>
internal sealed class NoIdentityException(string message) : InvalidOperationException(message);
