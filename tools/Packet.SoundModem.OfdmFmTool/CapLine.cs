using System.Globalization;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// The one line the operator is given when a cap is set: the figure they asked for, whether its limits are verified, and the deviation those limits assume until a
/// neighbour's calibration measures the transmitter. The library's own trace says when the figure becomes measured, and what it is then.
/// </summary>
internal static class CapLine
{
    /// <summary>
    /// The full-scale peak deviation the library's occupied-bandwidth table uses until calibration: its documented assumed figure. It is not a setting and not the
    /// operator's to change; it is repeated here so that the startup line says what the cap's limits are actually based on.
    /// </summary>
    internal const double AssumedPeakDeviationKhz = 5.85;

    /// <summary>The line, plain ASCII.</summary>
    public static string Describe(double occupiedBandwidthKhz) =>
        $"Occupied bandwidth cap {occupiedBandwidthKhz.ToString("0.##", CultureInfo.InvariantCulture)} kHz, unverified: "
        + $"its limits assume {AssumedPeakDeviationKhz.ToString("0.##", CultureInfo.InvariantCulture)} kHz peak deviation at full scale until calibration measures the transmitter";
}
