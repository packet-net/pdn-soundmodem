using AwesomeAssertions;
using M0LTE.Radio.Audio;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>The tool's level on the way to the sound card: every block scaled by one gain, and the device's own rate and drain passed through.</summary>
public class LeveledAudioOutputTests
{
    [Fact]
    public void Every_block_is_scaled_by_the_level_before_the_device_sees_it()
    {
        var inner = new CapturingOutput();
        var output = new LeveledAudioOutput(inner, -6);
        float gain = (float)Math.Pow(10, -6 / 20.0);

        output.Write([0.5f, -0.25f, 0f, 1f]);
        output.Write([0.1f]);

        inner.SampleRate.Should().Be(48000);
        inner.Written.Should().HaveCount(2);
        inner.Written[0].Should().Equal(0.5f * gain, -0.25f * gain, 0f, gain);
        inner.Written[1].Should().Equal(0.1f * gain);
    }

    [Fact]
    public void Drain_reaches_the_device()
    {
        var inner = new CapturingOutput();
        var output = new LeveledAudioOutput(inner, 0);

        output.Drain();

        inner.Drained.Should().BeTrue();
    }

    private sealed class CapturingOutput : IAudioOutput
    {
        public int SampleRate => 48000;

        public List<float[]> Written { get; } = [];

        public bool Drained { get; private set; }

        public void Write(ReadOnlySpan<float> samples) => Written.Add(samples.ToArray());

        public void Drain() => Drained = true;
    }
}
