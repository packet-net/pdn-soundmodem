using M0LTE.Radio.Audio;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>
/// Scales every block written to an audio output by a fixed gain, before the device sees it. The tool puts this between the
/// channel and the sound card for <c>--level</c>: the modem's own level is the reference, and the device still receives the
/// lead-in, the burst and the Morse as one stream at the level asked for.
/// </summary>
internal sealed class LeveledAudioOutput : IAudioOutput
{
    private readonly IAudioOutput _inner;
    private readonly float _gain;
    private float[] _scaled = [];

    /// <param name="inner">The device's output.</param>
    /// <param name="levelDb">The gain in decibels, relative to what the inner output would be given.</param>
    public LeveledAudioOutput(IAudioOutput inner, double levelDb)
    {
        _inner = inner;
        _gain = (float)Math.Pow(10, levelDb / 20);
    }

    public int SampleRate => _inner.SampleRate;

    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        if (_scaled.Length < samples.Length)
        {
            _scaled = new float[samples.Length];
        }

        Span<float> scaled = _scaled.AsSpan(0, samples.Length);
        for (int i = 0; i < samples.Length; i++)
        {
            scaled[i] = samples[i] * _gain;
        }

        _inner.Write(scaled);
    }

    public void Drain() => _inner.Drain();
}
