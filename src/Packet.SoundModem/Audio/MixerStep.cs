namespace Packet.SoundModem.Audio;

/// <summary>The arithmetic of <see cref="IAlsaMixer.TryStepVolume"/> and <see cref="IAlsaMixer.StepsFor"/>, apart from the card so that it can be tested.</summary>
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

    /// <summary>More raw steps than any card puts in the few decibels asked for; a bound on a card that answers nonsense.</summary>
    private const int MostSteps = 4096;

    /// <summary>The number of raw steps from <paramref name="from"/> whose change in level is closest to <paramref name="decibels"/>, never fewer than one.</summary>
    /// <param name="from">Where the card is.</param>
    /// <param name="min">The lowest raw step.</param>
    /// <param name="max">The highest.</param>
    /// <param name="decibels">The change wanted; negative for quieter.</param>
    /// <param name="levelAt">The level of a raw step in dB, or null for the card's mute.</param>
    /// <returns>The steps, signed as <paramref name="decibels"/> is.</returns>
    public static int Nearest(long from, long min, long max, double decibels, Func<long, double?> levelAt)
    {
        int sign = Math.Sign(decibels);
        if (levelAt(from) is not double start)
        {
            return sign;
        }

        double wanted = Math.Abs(decibels);
        int best = 1;
        double error = double.MaxValue;
        for (int count = 1; count <= MostSteps; count++)
        {
            long raw = from + (sign * count);
            if (raw < min || raw > max || levelAt(raw) is not double level)
            {
                break;
            }

            double moved = Math.Abs(level - start);
            if (Math.Abs(moved - wanted) < error - 1e-9)
            {
                best = count;
                error = Math.Abs(moved - wanted);
            }

            if (moved >= wanted)
            {
                break;
            }
        }

        return sign * best;
    }
}
