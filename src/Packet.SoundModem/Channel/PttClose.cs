namespace Packet.SoundModem.Channel;

/// <summary>Closing a PTT line. A device that has gone fails the release and then the close, and neither may throw out of a <c>Dispose</c>: the failed release has been said by whoever made it.</summary>
internal static class PttClose
{
    /// <summary>Releases, then closes whatever happened. Never throws what a device that has gone throws.</summary>
    public static void Quietly(Action release, Action close)
    {
        Try(release);
        Try(close);
    }

    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
        }
    }
}
