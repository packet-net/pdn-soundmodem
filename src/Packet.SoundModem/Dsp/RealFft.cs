namespace Packet.SoundModem.Dsp;

/// <summary>Radix-2 complex FFT, for reading the spectrum of a block of real audio.</summary>
internal static class RealFft
{
    /// <summary>In-place forward transform.</summary>
    public static void Forward(double[] re, double[] im) => Transform(re, im, inverse: false);

    /// <summary>In-place inverse transform, 1/N scaled.</summary>
    public static void Inverse(double[] re, double[] im) => Transform(re, im, inverse: true);

    private static void Transform(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }

            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = 2 * Math.PI / len * (inverse ? 1 : -1);
            double wRe = Math.Cos(angle);
            double wIm = Math.Sin(angle);
            for (int i = 0; i < n; i += len)
            {
                double curRe = 1;
                double curIm = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k;
                    int b = a + (len / 2);
                    double vRe = (re[b] * curRe) - (im[b] * curIm);
                    double vIm = (re[b] * curIm) + (im[b] * curRe);
                    re[b] = re[a] - vRe;
                    im[b] = im[a] - vIm;
                    re[a] += vRe;
                    im[a] += vIm;
                    double nextRe = (curRe * wRe) - (curIm * wIm);
                    curIm = (curRe * wIm) + (curIm * wRe);
                    curRe = nextRe;
                }
            }
        }

        if (!inverse)
        {
            return;
        }

        for (int i = 0; i < n; i++)
        {
            re[i] /= n;
            im[i] /= n;
        }
    }
}
