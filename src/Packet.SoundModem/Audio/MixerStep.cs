namespace Packet.SoundModem.Audio;

/// <summary>The arithmetic of <see cref="IAlsaMixer.TryStepVolume"/> and <see cref="IAlsaMixer.StepsTo"/>, apart from the card so that it can be tested.</summary>
internal static class MixerStep
{
    /// <summary>
    /// Moves each channel by <paramref name="steps"/> raw steps from where that channel is, so that a balance set on the card is kept. A channel stops at the end of the range, and a move down
    /// stops at the last step that is a level rather than the card's mute.
    /// </summary>
    /// <param name="channels">The raw value of each channel, changed in place.</param>
    /// <param name="min">The lowest raw step.</param>
    /// <param name="max">The highest.</param>
    /// <param name="steps">Positive for louder.</param>
    /// <param name="isMute">Whether a raw step is the card's mute rather than a level.</param>
    /// <returns>True when any channel moved.</returns>
    public static bool Move(Span<long> channels, long min, long max, int steps, Func<long, bool> isMute)
    {
        bool moved = false;
        for (int i = 0; i < channels.Length; i++)
        {
            long target = Math.Clamp(channels[i] + steps, min, max);
            while (steps < 0 && target < channels[i] && isMute(target))
            {
                target++;
            }

            if (target != channels[i])
            {
                channels[i] = target;
                moved = true;
            }
        }

        return moved;
    }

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
