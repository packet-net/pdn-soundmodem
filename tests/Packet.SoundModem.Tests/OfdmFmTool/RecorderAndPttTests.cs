using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.OfdmFmTool;

public class RecorderAndPttTests
{
    [Fact]
    public async Task The_recording_includes_the_stations_own_transmit_time()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-{Guid.NewGuid():N}.wav");
        try
        {
            await using var rig = new StationRig(cold: true);
            await using var recorder = new AudioRecorder(path, 48000);
            rig.Channel.AddReceiveTap(recorder.Tap);
            rig.Channel.KeyedReceiveBlock += recorder.Keyed;
            rig.Host.SetIdentity("G4ABC");

            // A recognizable heard span, so the recording's start can be checked against what the station was given.
            var mark = new float[960];
            Array.Fill(mark, 0.25f);
            for (int i = 0; i < 100; i++)
            {
                rig.Channel.ProcessReceive(mark);
            }

            rig.StartTransmitter();
            rig.Host.Send(new byte[] { 1, 2, 3 }, LinkAddress.FromAscii("PEER"), LinkAddress.FromAscii("G4ABC"), 0, new HostTag(1));
            await rig.PumpAsync(() => rig.MorseSent.Length > 0, "the cold station's identification and its Morse to go");
            await rig.FeedAsync(20);
            await rig.IdleAsync();
            long count = rig.Host.SampleCount;
            rig.Channel.KeyedReceiveBlock -= recorder.Keyed;
            await recorder.DisposeAsync();

            (float[] samples, int rate) = WavFile.ReadMono(path);
            rate.Should().Be(48000);
            rig.Air.Keyups.Count.Should().BeGreaterThan(0, "the station transmitted its identification");
            samples.Should().HaveCount((int)count, "the recording is the audio the station was given, heard and keyed together, sample for sample");
            samples[0].Should().BeApproximately(0.25f, 0.001f);
            samples[95999].Should().BeApproximately(0.25f, 0.001f);
            count.Should().BeGreaterThan(96000 + 48000, "the identification's Morse is over a second of keyed time the recording must carry");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task The_recording_is_the_audio_the_modem_was_given_as_48_kHz_mono()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-{Guid.NewGuid():N}.wav");
        try
        {
            await using (var recorder = new AudioRecorder(path, 48000))
            {
                recorder.Tap(new float[] { 0.5f, -0.5f, 0.25f });
                recorder.Tap(new float[480]);
            }

            (float[] samples, int rate) = WavFile.ReadMono(path);
            rate.Should().Be(48000);
            samples.Should().HaveCount(483);
            samples[0].Should().BeApproximately(0.5f, 0.001f);
            samples[1].Should().BeApproximately(-0.5f, 0.001f);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_serial_ptt_spec_is_read_with_its_line()
    {
        PttConfig config = PttSpec.TryParse("serial:/dev/ttyUSB0:dtr", out string problem)!;

        problem.Should().BeEmpty();
        (config.Type, config.Device, config.Line, config.Gpio).Should().Be(("serial", "/dev/ttyUSB0", "dtr", null));
    }

    [Fact]
    public void A_cm108_ptt_spec_is_read_with_its_gpio()
    {
        PttConfig config = PttSpec.TryParse("cm108:/dev/hidraw0:2", out _)!;

        (config.Type, config.Device, config.Gpio).Should().Be(("cm108", "/dev/hidraw0", 2));
    }

    [Theory]
    [InlineData("serial")]
    [InlineData("cm108:/dev/hidraw0:x")]
    public void A_malformed_ptt_spec_is_refused_in_the_daemons_words(string spec)
    {
        PttSpec.TryParse(spec, out string problem).Should().BeNull();
        problem.Should().Be(PttSpec.Expected);
    }
}
