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
            // The machine's directory, as a package would have made it.
            Directory.CreateDirectory(Path.Combine(state, "machine"));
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
    public void The_machines_directory_is_written_and_read_first_and_is_open_to_the_group()
    {
        using var places = new Places(machine: true);
        var level = new SavedLevel("Device usb:0d8c:0012@1-1.2", "Speaker", -12.6, -12, -0.6, DateTimeOffset.UnixEpoch);
        new SavedLevelStore(places.Missing, places.User).Write(level with { TotalDb = -1 }, out _).Should().Be(SavedWhere.User);

        places.Store.Write(level, out _).Should().Be(SavedWhere.Machine);

        places.Store.Read(level.Card, out string? problem).Should().Be(level, "the machine's comes before the user's");
        problem.Should().BeNull();
        string file = Path.Combine(places.Machine, SavedLevelStore.FileName(level.Card));
        Directory.GetFiles(places.Machine).Should().Equal([file], "no temporary file is left");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(file).Should().Be(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead);
        }

        places.Store.Read("another card", out problem).Should().BeNull();
        problem.Should().BeNull("nothing saved is not a fault");
        SavedLevelStore.FileName("Device usb:0d8c:0012@1-1.3").Should().NotBe(SavedLevelStore.FileName(level.Card));
        SavedLevelStore.DefaultUserDirectory(_ => null).Should().BeNull();
    }

    [Fact]
    public void Without_the_machines_directory_or_the_right_to_write_it_the_level_is_the_users_own()
    {
        using var places = new Places(machine: false);
        var level = new SavedLevel("card", null, -4, null, -4);

        places.Store.Write(level, out _).Should().Be(SavedWhere.User);
        places.Store.Read("card", out _).Should().Be(level);

        // Root may write anywhere, so there is no refusing it.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        const UnixFileMode Closed = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        const UnixFileMode Open = Closed | UnixFileMode.UserWrite;
        Directory.CreateDirectory(places.Machine);
        try
        {
            File.SetUnixFileMode(places.Machine, Closed);
            places.Store.Write(level with { TotalDb = -5 }, out _).Should().Be(SavedWhere.User);

            // With an older level in the machine's directory, one of the user's own would never be read.
            File.SetUnixFileMode(places.Machine, Open);
            places.Store.Write(level, out _).Should().Be(SavedWhere.Machine);
            File.SetUnixFileMode(places.Machine, Closed);
            places.Store.Write(level with { TotalDb = -6 }, out string why).Should().Be(SavedWhere.Nowhere);
            why.Should().Be("add this user to group audio");
        }
        finally
        {
            File.SetUnixFileMode(places.Machine, Open);
        }
    }

    [Fact]
    public async Task Tone_says_when_the_level_is_for_this_user_only()
    {
        string state = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-level-{Guid.NewGuid():N}");
        try
        {
            var keys = new FakeTerminal();
            await using var rig = new Rig("--channel 12.5 --seconds 2", blockKeyup: 2, terminal: keys, state: state);
            await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
            await keys.ShownAsync("Level 0.0 dB, 2 s left");
            keys.Press(ToneKey.Down);
            await keys.ShownAsync("Level -1.0 dB, 2 s left");
            rig.Output.LetGo();

            (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

            rig.Lines[^1].Should().EndWith("Level -1.0 dB, saved for this user only.");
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

    /// <summary>A machine's directory and a user's, in a place of their own.</summary>
    private sealed class Places : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"pdn-levels-{Guid.NewGuid():N}");

        public Places(bool machine)
        {
            Directory.CreateDirectory(_root);
            if (machine)
            {
                Directory.CreateDirectory(Machine);
            }
        }

        public string Machine => Path.Combine(_root, "machine");

        public string Missing => Path.Combine(_root, "missing");

        public string User => Path.Combine(_root, "user");

        public SavedLevelStore Store => new(Machine, User);

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    /// <summary>A state directory holding one saved level, or whatever text stands in its place.</summary>
    private sealed class SavedState : IAsyncDisposable
    {
        public SavedState(SavedLevel level)
            : this("") => new SavedLevelStore(Path.Combine(State, "none"), Path.Combine(State, "pdn-ofdm")).Write(level, out _).Should().Be(SavedWhere.User);

        public SavedState(string content)
        {
            string user = Path.Combine(State, "pdn-ofdm");
            Directory.CreateDirectory(user);
            File.WriteAllText(Path.Combine(user, SavedLevelStore.FileName(Device)), content);
        }

        public string State { get; } = Path.Combine(Path.GetTempPath(), $"pdn-ofdm-level-{Guid.NewGuid():N}");

        public SavedLevel? Read() => new SavedLevelStore(Path.Combine(State, "none"), Path.Combine(State, "pdn-ofdm")).Read(Device, out _);

        public ValueTask DisposeAsync()
        {
            Directory.Delete(State, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
