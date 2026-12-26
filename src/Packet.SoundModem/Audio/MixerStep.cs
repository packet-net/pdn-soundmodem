namespace Packet.SoundModem.Audio;

/// <summary>The arithmetic of <see cref="IAlsaMixer.StepsTo"/>, apart from the card so that it can be tested.</summary>
internal static class MixerStep
{
    /// <summary>The quietest raw step that is a level of at least <paramref name="decibels"/>, or <paramref name="max"/> when none reaches it. Never the card's mute.</summary>
    /// <param name="min">The lowest raw step.</param>
    /// <param name="max">The highest.</param>
    /// <param name="decibels">The level wanted.</param>
    /// <param name="levelAt">The level of a raw step in dB, or null for the card's mute.</param>
    public static long LowestAtOrAbove(long min, long max, double decibels, Func<long, double?> levelAt)
    {
        for (long raw = min; raw < max; raw++)
        {
            // Hundredths of a dB is the card's unit; the allowance is only for the arithmetic that led here.
            if (levelAt(raw) is double level && level >= decibels - 1e-6)
            {
                return raw;
            }
        }

        return max;
    }
}
