using Packet.SoundModem.Audio;

namespace Packet.SoundModem.Tests.Audio;

/// <summary>Fake receive audio: seeded Gaussian noise or a tone, at a level the card's capture control adds to, clipped at full scale as a converter would.</summary>
internal sealed class HissSource(FakeMixer? mixer)
{
    private readonly Random _random = new(1);

    /// <summary>The level now, dBFS rms, at a capture setting of 0 dB (or always, with no mixer).</summary>
    public double AtZeroDb { get; set; }

    public double CaptureDb => mixer?.CaptureDb("Mic") ?? 0;

    public float[] Noise(double seconds) => Make(seconds, (rms, _) => rms * Math.Sqrt(-2 * Math.Log(1 - _random.NextDouble())) * Math.Cos(2 * Math.PI * _random.NextDouble()));

    public float[] Tone(double seconds) => Make(seconds, (rms, i) => rms * Math.Sqrt(2) * Math.Sin(2 * Math.PI * 1000 * i / 48000));

    private float[] Make(double seconds, Func<double, int, double> sample)
    {
        var block = new float[(int)Math.Round(seconds * 48000)];
        double rms = Math.Pow(10, (AtZeroDb + CaptureDb) / 20);
        for (int i = 0; i < block.Length; i++)
        {
            block[i] = (float)Math.Clamp(sample(rms, i), -1, 32767.0 / 32768);
        }

        return block;
    }

    /// <summary>Feeds noise in 100 ms blocks, each at the card's setting when it is made.</summary>
    public void Feed(ReceiveLevelSetter setter, double seconds)
    {
        for (int i = 0; i < (int)Math.Round(seconds * 10); i++)
        {
            setter.Process(Noise(0.1));
        }
    }
}
