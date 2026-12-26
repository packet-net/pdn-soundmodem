using AwesomeAssertions;
using Packet.SoundModem.Linux;
using Packet.SoundModem.OfdmFmTool;
using Packet.SoundModem.Tests.Audio;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>The level <c>pdn-ofdm tone</c> was left on: saved for the card, and put back by every command that transmits.</summary>
public partial class ToneTests
{
    // The rig's device is "d", which is no card of the machine's, so the device string is its key.
    private const string Device = "d";

    [Fact]
    public async Task What_tone_ends_on_is_on_the_card_before_the_next_run_opens_the_audio()
    {
        string state = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-level-{Guid.NewGuid():N}");
        try
        {
            var keys = new FakeTerminal();
            await using (var first = new Rig("--channel 12.5 --seconds 2", blockKeyup: 2, terminal: keys, mixer: FakeMixer.Cm108(), state: state))
            {
                await first.Output.Blocked.Task.WaitAsync(Rig.Patience);
                await keys.ShownAsync("Level -20.0 dB, 2 s left");
                keys.Press(ToneKey.Up);
                await keys.ShownAsync("Level -19.0 dB, 2 s left");
                keys.Press(ToneKey.Left);
                await keys.ShownAsync("Level -19.1 dB, 2 s left");
                first.Output.LetGo();
                (await first.Run.WaitAsync(Rig.Patience)).Should().Be(0);
                first.Lines[^1].Should().EndWith("Level -19.1 dB, saved for this card.");
            }

            // A card somebody has moved since, and no terminal.
            FakeMixer card = FakeMixer.Cm108();
            await using var next = new Rig("--channel 12.5 --seconds 1", mixer: card, state: state);
            (await next.Run.WaitAsync(Rig.Patience)).Should().Be(0);

            next.RawAtOpen.Should().Be(18, "-19 dB, set before the device is opened");
            card.PlaybackDb("Speaker").Should().Be(-19);
            next.Lines.Should().ContainSingle(line => line.EndsWith("Transmit level -19.1 dB, set by pdn-ofdm tone.", StringComparison.Ordinal));
            next.Lines.Should().NotContain(line => line.Contains("scales the tone", StringComparison.Ordinal) || line.Contains("saved for this card", StringComparison.Ordinal));
            ((double)next.Output.Keyups[^1].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -0.1 / 20), 0.0005);
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public async Task Level_on_a_later_command_goes_on_top_of_the_saved_one()
    {
        await using var saved = new SavedState(new SavedLevel(Device, "Speaker", -19.1, -19, -0.1));
        FakeMixer card = FakeMixer.Cm108();
        await using var rig = new Rig("--channel 12.5 --seconds 1 --level -6", mixer: card, state: saved.State);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        card.PlaybackDb("Speaker").Should().Be(-19);
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Transmit level -25.1 dB, set by pdn-ofdm tone.", StringComparison.Ordinal));
        ((double)rig.Output.Keyups[^1].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -6.1 / 20), 0.0005);
    }

    [Fact]
    public async Task A_saved_level_in_force_is_named_at_the_end_when_no_key_is_pressed()
    {
        await using var saved = new SavedState(new SavedLevel(Device, "Speaker", -19.1, -19, -0.1));
        await using var rig = new Rig("--channel 12.5 --seconds 1", terminal: new FakeTerminal(), mixer: FakeMixer.Cm108(), state: saved.State);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Lines[^1].Should().EndWith("Level -19.1 dB, saved for this card.");
        saved.Read().Should().Be(new SavedLevel(Device, "Speaker", -19.1, -19, -0.1));
    }

    [Theory]
    [InlineData("PCM", -19.0)]
    [InlineData("Speaker", -19.5)]
    [InlineData("Speaker", 6.0)]
    public async Task A_control_or_step_that_is_not_there_is_said_once_and_the_card_is_left_alone(string control, double cardDb)
    {
        await using var saved = new SavedState(new SavedLevel(Device, control, cardDb, cardDb, 0));
        FakeMixer card = FakeMixer.Cm108();
        await using var rig = new Rig("--channel 12.5 --seconds 1", mixer: card, state: saved.State);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Saved level not used: this card's mixer no longer offers it.", StringComparison.Ordinal));
        rig.Lines.Should().Contain(line => line.Contains("Transmit level 0.0 dB", StringComparison.Ordinal), "the run carries on as it would have");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{\"Card\":\"another\",\"Control\":null,\"TotalDb\":0,\"CardDb\":null,\"OwnDb\":0}")]
    [InlineData("{\"Card\":\"d\",\"Control\":null,\"TotalDb\":0,\"CardDb\":null,\"OwnDb\":9}")]
    public async Task A_file_that_cannot_be_used_is_one_line_and_the_run_carries_on(string content)
    {
        await using var saved = new SavedState(content);
        FakeMixer card = FakeMixer.Cm108();
        await using var rig = new Rig("--channel 12.5 --seconds 1", mixer: card, state: saved.State);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
        rig.Lines.Should().ContainSingle(line => line.Contains("Saved level ignored: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_saved_level_without_a_card_control_is_the_tools_own_alone()
    {
        await using var saved = new SavedState(new SavedLevel(Device, null, -4, null, -4));
        await using var rig = new Rig("--channel 12.5 --seconds 1", state: saved.State);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Lines.Should().ContainSingle(line => line.EndsWith("Transmit level -4.0 dB, set by pdn-ofdm tone.", StringComparison.Ordinal));
        ((double)rig.Output.Keyups[^1].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -4.0 / 20), 0.0005);
    }

    [Fact]
    public void A_saved_level_comes_back_as_it_went_and_only_for_its_own_card()
    {
        string state = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-level-{Guid.NewGuid():N}");
        try
        {
            string one = StateFiles.LevelPath("Device usb:0d8c:0012@1-1.2", name => name == "XDG_STATE_HOME" ? state : null)!;
            string other = StateFiles.LevelPath("Device usb:0d8c:0012@1-1.3", name => name == "XDG_STATE_HOME" ? state : null)!;
            one.Should().NotBe(other);
            one.Should().StartWith(Path.Combine(state, "pdn-ofdm", "level-"));
            var level = new SavedLevel("Device usb:0d8c:0012@1-1.2", "Speaker", -12.6, -12, -0.6);

            new LevelMemory(one, level.Card).Write(level, out _).Should().BeTrue();

            new LevelMemory(one, level.Card).Read(out string? problem).Should().Be(level);
            problem.Should().BeNull();
            new LevelMemory(other, "Device usb:0d8c:0012@1-1.3").Read(out problem).Should().BeNull();
            problem.Should().BeNull("nothing saved is not a fault");
            Directory.GetFiles(Path.Combine(state, "pdn-ofdm")).Should().Equal([one], "no temporary file is left");
            StateFiles.LevelPath("x", _ => null).Should().BeNull();
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Theory]
    [InlineData("plughw:CARD=Device,DEV=0", "Device usb:0d8c:0012@1-1.2")]
    [InlineData("hw:2", "Device_1 usb:0d8c:0012:ABC123")]
    [InlineData("plughw:2,0", "Device_1 usb:0d8c:0012:ABC123")]
    [InlineData("plughw:CARD=Gone,DEV=0", "plughw:CARD=Gone,DEV=0")]
    [InlineData("default", "default")]
    public void The_card_key_is_its_id_and_its_hardware_or_else_the_device(string device, string key)
    {
        static RadioInterface Card(int number, string id, string hardware) =>
            new(id, RadioInterfaceKind.Cm108, new AlsaCard(number, id, 0, 0), null, null, hardware, null, null, null);

        CardKey.For(device, [Card(1, "Device", "usb:0d8c:0012@1-1.2"), Card(2, "Device_1", "usb:0d8c:0012:ABC123")]).Should().Be(key);
    }

    /// <summary>A state directory holding one saved level, or whatever text stands in its place.</summary>
    private sealed class SavedState : IAsyncDisposable
    {
        private readonly string _path;

        public SavedState(SavedLevel level)
            : this("") => new LevelMemory(_path, level.Card).Write(level, out _).Should().BeTrue();

        public SavedState(string content)
        {
            _path = StateFiles.LevelPath(Device, name => name == "XDG_STATE_HOME" ? State : null)!;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, content);
        }

        public string State { get; } = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-level-{Guid.NewGuid():N}");

        public SavedLevel? Read() => new LevelMemory(_path, Device).Read(out _);

        public ValueTask DisposeAsync()
        {
            Directory.Delete(State, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
