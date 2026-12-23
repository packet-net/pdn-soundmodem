namespace Packet.SoundModem.Daemon;

/// <summary>
/// The eight fixed OFDM-FM modes, removed in 0.124.0. Kept only so that a configuration or a
/// <c>--modem</c> flag that still names one is told what to write instead.
/// </summary>
internal static class RemovedModes
{
    private static readonly string[] Names =
    [
        "ofdm-fm-narrow", "ofdm-fm-6k", "ofdm-fm-6k-fast", "ofdm-fm-8k", "ofdm-fm-8k-r56",
        "ofdm-fm-8k-r78", "ofdm-fm-8k-follow", "ofdm-fm-8k-adaptive",
    ];

    /// <summary>The one line to refuse <paramref name="mode"/> with, or null if it was not
    /// removed.</summary>
    /// <param name="mode">The mode as written.</param>
    /// <param name="monitor">A monitor cannot watch <c>ofdm-fm</c>, so there the entry has to go.</param>
    internal static string? Refusal(string mode, bool monitor = false) =>
        Names.Contains(mode, StringComparer.Ordinal)
            ? $"mode \"{mode}\" was removed in 0.124.0; " + (monitor ? "remove this modem" : "use \"ofdm-fm\"")
            : null;
}
