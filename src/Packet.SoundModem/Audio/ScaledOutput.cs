using M0LTE.Radio.Audio;

namespace Packet.SoundModem.Audio;

/// <summary>An output with a gain that may change while a transmission is being written.</summary>
/// <param name="inner">The output written to.</param>
public sealed class ScaledOutput(IAudioOutput inner) : IAudioOutput, IDisposable
{
    private volatile float _gain = 1;
    private float[] _scaled = [];

    /// <summary>What every sample is multiplied by.</summary>
    public float Gain
    {
        get => _gain;
        set => _gain = value;
    }

    /// <inheritdoc />
    public int SampleRate => inner.SampleRate;

    /// <inheritdoc />
    public void Write(ReadOnlySpan<float> samples)
    {
        float gain = _gain;
        if (gain == 1)
        {
            inner.Write(samples);
            return;
        }

        if (_scaled.Length < samples.Length)
        {
            _scaled = new float[samples.Length];
        }

        for (int i = 0; i < samples.Length; i++)
        {
            _scaled[i] = samples[i] * gain;
        }

        inner.Write(_scaled.AsSpan(0, samples.Length));
    }

    /// <inheritdoc />
    public void Drain() => inner.Drain();

    /// <summary>Disposes the output written to, where it can be.</summary>
    public void Dispose() => (inner as IDisposable)?.Dispose();
}
