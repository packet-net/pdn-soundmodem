using Packet.SoundModem.Daemon;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>
/// The virtual audio link two daemons use to hear each other: FIFOs carrying raw float samples.
/// </summary>
/// <remarks>
/// The end-to-end claim - two processes, one frame, no hardware - is made by
/// <c>scripts/two-station-pipe.py</c>, which needs two built daemons and so cannot live here.
/// These are the pieces that can be pinned in a unit test: the device string, and the property
/// that makes the whole thing work rather than deadlock.
/// </remarks>
public class PipeAudioTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pdnsm-pipe").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("pipe:/tmp/in,/tmp/out", "/tmp/in", "/tmp/out", 48000)]
    [InlineData("pipe:/tmp/in,/tmp/out,12000", "/tmp/in", "/tmp/out", 12000)]
    public void A_Pipe_Device_Names_Two_Fifos_And_A_Rate(
        string device, string expectedIn, string expectedOut, int expectedRate)
    {
        PipeAudio.IsPipe(device).Should().BeTrue();

        (string inPipe, string outPipe, int rate) = PipeAudio.Parse(device);

        inPipe.Should().Be(expectedIn);
        outPipe.Should().Be(expectedOut);
        rate.Should().Be(expectedRate);
    }

    [Theory]
    [InlineData("pipe:")]
    [InlineData("pipe:/tmp/only-one")]
    [InlineData("pipe:,/tmp/out")]
    [InlineData("pipe:/tmp/in,")]
    [InlineData("pipe:/a,/b,/c,/d")]
    public void A_Malformed_Pipe_Device_Says_What_It_Should_Look_Like(string device)
    {
        Action act = () => PipeAudio.Parse(device);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*pipe:<in>,<out>*");
    }

    [Theory]
    [InlineData("plughw:1,0")]
    [InlineData("null")]
    [InlineData("flex:radio")]
    [InlineData(null)]
    public void Nothing_Else_Is_A_Pipe_Device(string? device)
    {
        PipeAudio.IsPipe(device).Should().BeFalse();
    }

    [Fact]
    public void Either_Station_Can_Start_First()
    {
        // The property the whole arrangement rests on. A FIFO opened read-only blocks until
        // somebody opens the write end, and write-only blocks until somebody opens the read end -
        // so two daemons each opening their own side first would deadlock, and which one started
        // first would decide whether the station came up. Both ends are opened read-write, which
        // on a FIFO blocks for nobody and never reports end of file.
        string alone = Path.Combine(_dir, "nobody-at-the-far-end");

        Action openInputFirst = () =>
        {
            using var input = new PipeAudioInput(alone, 48000);
        };

        openInputFirst.Should().NotThrow("a station must come up before its neighbour exists");

        Action openOutputFirst = () =>
        {
            using var output = new PipeAudioOutput(Path.Combine(_dir, "also-alone"), 48000);
        };

        openOutputFirst.Should().NotThrow();
    }

    [Fact]
    public void What_One_Station_Writes_The_Other_Reads()
    {
        string air = Path.Combine(_dir, "air");
        using var output = new PipeAudioOutput(air, 48000);
        using var input = new PipeAudioInput(air, 48000, new VirtualPacer());

        float[] sent = [.. Enumerable.Range(0, 480).Select(n => (float)Math.Sin(n * 0.1))];
        output.Write(sent);
        output.Drain();

        var heard = new List<float>();
        var buffer = new float[4800];

        // The count ends it: every read hands back at least a sample, because it waits on the
        // pacer, which moves on by the wait, until the sample clock is owed some.
        while (heard.Count < sent.Length)
        {
            int read = input.Read(buffer);
            heard.AddRange(buffer.AsSpan(0, read).ToArray());
        }

        // The samples are in there, exactly as written, behind however much silence the pacing
        // decided to hand over first.
        float[] all = [.. heard];
        int at = Array.IndexOf(all, sent[0]);
        at.Should().BeGreaterThanOrEqualTo(0, "the written samples have to turn up");
        all.AsSpan(at, sent.Length).ToArray().Should().Equal(sent);
    }

    /// <summary>
    /// A regular file standing in for the capture FIFO, which is how a recording is fed through
    /// a station without a sound card. It is read at the pace its own sample clock sets, not all
    /// at once, and when the file runs out it goes on delivering silence, as a capture device
    /// does; the run ends when the operator stops it.
    /// </summary>
    /// <remarks>
    /// What is given to this input must be raw 32-bit float samples, not a WAV: the bytes of a WAV
    /// are not samples, and reading them as samples is what produced the NaN crash of 2026-12-02.
    /// The detector now declines such a block rather than throwing. This pins the file-reading
    /// side of the same path: paced, exact, and quiet at the end rather than a rewind or a fault.
    /// </remarks>
    [Fact]
    public void A_Regular_File_Is_Read_At_Its_Own_Pace_And_Then_Reads_As_Silence()
    {
        string path = Path.Combine(_dir, "recording.raw");
        float[] sent = [.. Enumerable.Range(0, 48000).Select(n => (float)Math.Sin(n * 0.05))];
        var bytes = new byte[sent.Length * sizeof(float)];
        Buffer.BlockCopy(sent, 0, bytes, 0, bytes.Length);
        File.WriteAllBytes(path, bytes);

        var pacer = new VirtualPacer();
        using var input = new PipeAudioInput(path, 48000, pacer);
        var buffer = new float[480];
        var heard = new List<float>();
        int reads = 0;
        while (heard.Count < sent.Length)
        {
            int read = input.Read(buffer);
            heard.AddRange(buffer.AsSpan(0, read).ToArray());
            reads++;
        }

        heard.Take(sent.Length).ToArray().Should().Equal(sent, "the file's samples arrive exactly as written");
        reads.Should().BeGreaterThan(50, "a second of audio takes a second of the pacer's clock, not one read");

        int after = input.Read(buffer);
        after.Should().BeGreaterThan(0, "the end of the file is not the end of the capture device");
        buffer.AsSpan(0, after).ToArray().Should().OnlyContain(s => s == 0f, "it is quiet after the recording, not a rewind");
    }

    /// <summary>
    /// A sample that is not a number or is infinite becomes silence as it is read, before the station, the recorder or any busy detector can see it. One such
    /// sample used to latch the station's recursive carrier-sense filter for the rest of the run, so the station never saw the channel go quiet again
    /// (packet-net/pdn-soundmodem#999 suspicion (d), host half).
    /// </summary>
    [Fact]
    public void A_Sample_That_Is_Not_A_Number_Or_Is_Infinite_Is_Read_As_Silence()
    {
        string path = Path.Combine(_dir, "broken");
        float[] sent = [float.NaN, float.PositiveInfinity, 0.5f, float.NegativeInfinity, -0.25f];
        var bytes = new byte[sent.Length * sizeof(float)];
        Buffer.BlockCopy(sent, 0, bytes, 0, bytes.Length);
        File.WriteAllBytes(path, bytes);

        using var input = new PipeAudioInput(path, 48000, new VirtualPacer());
        var buffer = new float[sent.Length];

        input.Read(buffer).Should().Be(sent.Length);

        buffer.Should().Equal(0f, 0f, 0.5f, 0f, -0.25f);
    }

    /// <summary>A WAV where raw samples belong is a mistake worth naming: its bytes read as floats are mostly not a number. A raw recording is still accepted.</summary>
    [Fact]
    public void A_WAV_File_Where_Raw_Samples_Belong_Is_Refused_With_A_Name_For_What_Is_Wrong()
    {
        string path = Path.Combine(_dir, "capture.wav");
        File.WriteAllBytes(path, [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WAVE"u8]);

        Action open = () => new PipeAudioInput(path, 48000, new VirtualPacer());

        open.Should().Throw<InvalidDataException>().WithMessage("*is a WAV file, not a pipe*");
    }

    [Fact]
    public void A_Quiet_Link_Delivers_Silence_Rather_Than_Blocking_Forever()
    {
        // A capture device that blocked between transmissions would stall the receive loop: the
        // DCD would freeze at whatever it last saw, and the dead-feed watch would eventually call
        // an input dead that is merely quiet. A sound card hands up silence, so this does too.
        using var input = new PipeAudioInput(Path.Combine(_dir, "quiet"), 48000, new VirtualPacer());
        var buffer = new float[480];

        int read = input.Read(buffer);

        read.Should().BeGreaterThan(0, "a quiet band still produces samples");
        buffer.AsSpan(0, read).ToArray().Should().OnlyContain(s => s == 0f);
    }
}
