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
        rig.Lines.Should().ContainSingle(line => line.EndsWith("Transmit level -19.1 dB, set by pdn-ofdm tone; --level -6.0.", StringComparison.Ordinal));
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
    [InlineData("PCM", -19.0, "this card's mixer no longer offers it")]
    [InlineData("Speaker", -19.5, "this card's mixer no longer offers it")]
    [InlineData("Speaker", 6.0, "this card's mixer no longer offers it")]
    public async Task A_level_that_cannot_be_applied_stops_a_transmitting_command(string control, double cardDb, string why)
    {
        await using var saved = new SavedState(new SavedLevel(Device, control, cardDb, cardDb, 0));
        await Refused(saved, why);
    }

    [Theory]
    [InlineData("not json", "cannot read ")]
    [InlineData("null", " is not a level saved for this card")]
    [InlineData("{\"Card\":\"another\",\"Control\":null,\"TotalDb\":0,\"CardDb\":null,\"OwnDb\":0}", " is not a level saved for this card")]
    [InlineData("{\"Card\":\"d\",\"Control\":null,\"TotalDb\":0,\"CardDb\":null,\"OwnDb\":9}", " is not a level saved for this card")]
    public async Task A_file_that_cannot_be_used_stops_a_transmitting_command(string content, string why)
    {
        await using var saved = new SavedState(content);
        await Refused(saved, why);
    }

    private static async Task Refused(SavedState saved, string why)
    {
        FakeMixer card = FakeMixer.Cm108();
        var send = new ToolOptions { Verb = Verb.Send, Device = Device, Ptt = "serial:/dev/fake", Call = "G4ABC-1", To = "M0XYZ-1", Text = "hello" };
        await using var rig = new Rig(send, mixer: card, state: saved.State);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(2);

        rig.Events.Should().BeEmpty("nothing is keyed at some other level");
        card.Find("Speaker")!.Playback!.Raw.Should().Be(17);
        rig.Lines.Should().ContainSingle(line => line.Contains("Saved level unusable (", StringComparison.Ordinal) && line.Contains(why, StringComparison.Ordinal)
            && line.EndsWith("); run pdn-ofdm tone.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tone_carries_on_past_a_level_it_cannot_use_and_replaces_it()
    {
        await using var saved = new SavedState("not json");
        var keys = new FakeTerminal();
        await using var rig = new Rig("--channel 12.5 --seconds 2", blockKeyup: 2, terminal: keys, mixer: FakeMixer.Cm108(), state: saved.State);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Level -20.0 dB, 2 s left");
        keys.Press(ToneKey.Up);
        await keys.ShownAsync("Level -19.0 dB, 2 s left");
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Lines.Should().ContainSingle(line => line.EndsWith("); this tone replaces it.", StringComparison.Ordinal));
        saved.Read().Should().Be(new SavedLevel(Device, "Speaker", -19, -19, 0));
    }

    [Fact]
    public async Task Tone_replaces_a_level_it_could_not_use_with_no_arrow_pressed_and_every_channel_alike()
    {
        await using var saved = new SavedState("not json");
        var card = new FakeMixer("hw:1", new FakeControl { Name = "Speaker", Playback = new FakeLevel { Max = 10, Raw = 5, Right = 2, MinDb = -10, MaxDb = 0 } });
        await using var rig = new Rig("--channel 12.5 --seconds 1 --level -3", terminal: new FakeTerminal(), mixer: card, state: saved.State);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Lines[^1].Should().EndWith("Level -5.0 dB, saved for this user only.");
        saved.Read().Should().Be(new SavedLevel(Device, "Speaker", -5, -5, 0), "--level is not saved");
        card.Find("Speaker")!.Playback!.Right.Should().Be(5);
    }

    [Fact]
    public async Task Without_a_terminal_tone_promises_no_replacement_and_saves_nothing()
    {
        await using var saved = new SavedState("not json");
        await using var rig = new Rig("--channel 12.5 --seconds 1", mixer: FakeMixer.Cm108(), state: saved.State);

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Lines.Should().ContainSingle(line => line.EndsWith("); run pdn-ofdm tone at a terminal.", StringComparison.Ordinal));
        rig.Lines.Should().NotContain(line => line.Contains("replaces", StringComparison.Ordinal) || line.Contains("saved for", StringComparison.Ordinal));
        saved.Read().Should().BeNull();
    }

    [Theory]
    [InlineData("plughw:CARD=Device,DEV=0", "usb:1209:7388:1@1-1.2")]
    [InlineData("plughw:CARD=Device_1,DEV=0", "usb:1209:7388:1@1-1.3")]
    [InlineData("plughw:CARD=Other,DEV=0", "usb:1209:7388:2")]
    public void Two_devices_alike_down_to_the_serial_number_are_told_apart_by_port(string device, string key)
    {
        static RadioInterface Card(int number, string id, string hardware, string port) =>
            new(id, RadioInterfaceKind.Aioc, new AlsaCard(number, id, 0, 0), null, null, hardware, $"/sys/devices/usb1/{port}", null, null);

        CardKey.For(device, [Card(1, "Device", "usb:1209:7388:1", "1-1.2"), Card(2, "Device_1", "usb:1209:7388:1", "1-1.3"), Card(3, "Other", "usb:1209:7388:2", "1-1.4")])
            .Should().Be(key);
    }

    [Fact]
    public async Task Level_on_a_tone_run_is_sent_but_not_saved()
    {
        await using var saved = new SavedState(new SavedLevel(Device, "Speaker", -19.1, -19, -0.1));
        var keys = new FakeTerminal();
        await using var rig = new Rig("--channel 12.5 --seconds 2 --level -3", blockKeyup: 2, terminal: keys, mixer: FakeMixer.Cm108(), state: saved.State);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);
        await keys.ShownAsync("Level -19.1 dB, 2 s left");
        keys.Press(ToneKey.Left);
        await keys.ShownAsync("Level -19.2 dB, 2 s left");
        rig.Output.LetGo();

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Lines.Should().ContainSingle(line => line.EndsWith("Transmit level -19.1 dB, set by pdn-ofdm tone; --level -3.0.", StringComparison.Ordinal));
        saved.Read().Should().Be(new SavedLevel(Device, "Speaker", -19.2, -19, -0.2));
        ((double)rig.Output.Keyups[1][^Rate..].Max(MathF.Abs)).Should().BeApproximately(0.8 * Math.Pow(10, -3.2 / 20), 0.0005);
    }

    [Fact]
    public async Task The_tool_reads_no_mixer_state_file()
    {
        await using var rig = new Rig("--channel 12.5 --seconds 1");

        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(0);

        rig.Context!.IgnoreMixerState.Should().BeTrue();
    }

    [Fact]
    public async Task The_long_key_up_limit_is_the_tones_alone()
    {
        await using var rig = new Rig("--channel 12.5", blockKeyup: 1);
        await rig.Output.Blocked.Task.WaitAsync(Rig.Patience);

        rig.Clock.Advance(Transmitter.KeyUpLimit);

        rig.Events[^1].Should().Be("unkey", "the Morse has the ordinary limit");
        rig.Output.LetGo();
        (await rig.Run.WaitAsync(Rig.Patience)).Should().Be(1);
        rig.Lines.Should().ContainSingle(line => line.EndsWith("transmit: keyed for 30 s and the audio output is not taking samples; PTT released", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Levels_saved_for_other_cards_only_are_said()
    {
        await using var saved = new SavedState(new SavedLevel(Device, null, -4, null, -4));
        var store = new SavedLevelStore(Path.Combine(saved.State, "none"), Path.Combine(saved.State, "pdn-ofdm"));
        var memory = new LevelMemory(store, "usb:0d8c:0012@1-9");
        var said = new List<string>();
        var options = new ToolOptions { Verb = Verb.Send, Device = "plughw:1,0", Call = "G4ABC-1" };

        memory.Apply(options, () => null, soundCard: true, terminal: true, said.Add).Should().BeSameAs(options);

        said.Should().Equal("Saved levels exist, none for this sound card.");
    }

    [Fact]
    public void Restoring_sets_every_channel_to_the_saved_step()
    {
        var card = new FakeMixer("hw:1", new FakeControl { Name = "Speaker", Playback = new FakeLevel { Max = 10, Raw = 8, Right = 2, MinDb = -10, MaxDb = 0 } });

        TransmitLevel.Restore(new SavedLevel("card", "Speaker", -5, -5, 0), () => card).Should().BeNull();

        card.Find("Speaker")!.Playback!.Raw.Should().Be(5);
        card.Find("Speaker")!.Playback!.Right.Should().Be(5);
    }

    [Fact]
    public void Where_a_level_cannot_be_used_only_the_part_that_turns_down_is_kept()
    {
        new SavedLevelResult(new SavedLevel("c", "Speaker", -1, -1.4, 0.4), "gone").OwnDb.Should().Be(0);
        new SavedLevelResult(new SavedLevel("c", "Speaker", -2, -1, -1), "gone").OwnDb.Should().Be(-1);
        new SavedLevelResult(new SavedLevel("c", "Speaker", -1, -1.4, 0.4), null).OwnDb.Should().Be(0.4);
        new SavedLevelResult(null, "gone").OwnDb.Should().Be(0);
    }

    [Theory]
    [InlineData("fifo")]
    [InlineData("large")]
    [InlineData("directory")]
    [InlineData("link")]
    public void What_is_not_a_small_regular_file_is_refused_without_waiting_on_it(string what)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var places = new Places(machine: true);
        var level = new SavedLevel("card", null, -4, null, -4);
        new SavedLevelStore(places.Missing, places.User).Write(level, out _);
        string file = Path.Combine(places.Machine, SavedLevelStore.FileName("card"));
        switch (what)
        {
            case "fifo":
                using (var made = System.Diagnostics.Process.Start("mkfifo", file))
                {
                    made.WaitForExit();
                }

                break;
            case "large":
                File.WriteAllText(file, new string(' ', 5000));
                break;
            case "directory":
                Directory.CreateDirectory(file);
                break;
            default:
                File.CreateSymbolicLink(file, Path.Combine(places.User, SavedLevelStore.FileName("card")));
                break;
        }

        places.Store.Read("card", out string? problem).Should().BeNull("an older level of the user's own does not stand in");
        problem.Should().NotBeNull();
    }

    [Fact]
    public void Writing_replaces_a_planted_link_and_leaves_what_it_points_at()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var places = new Places(machine: true);
        string elsewhere = Path.Combine(places.Missing + "-target");
        Directory.CreateDirectory(places.User);
        elsewhere = Path.Combine(places.User, "keep");
        File.WriteAllText(elsewhere, "kept");
        string file = Path.Combine(places.Machine, SavedLevelStore.FileName("card"));
        File.CreateSymbolicLink(file, elsewhere);

        places.Store.Write(new SavedLevel("card", null, -4, null, -4), out _).Should().Be(SavedWhere.Machine);

        File.ReadAllText(elsewhere).Should().Be("kept");
        new FileInfo(file).LinkTarget.Should().BeNull();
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
        var level = new SavedLevel("Device usb:0d8c:0012@1-1.2", "Speaker", -12.6, -12, -0.6);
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
    [InlineData("plughw:CARD=Device,DEV=0", "usb:0d8c:0012@1-1.2")]
    [InlineData("hw:2", "usb:0d8c:0012:ABC123")]
    [InlineData("plughw:2,0", "usb:0d8c:0012:ABC123")]
    [InlineData("hw:CARD=PCH", "card:PCH")]
    [InlineData("plughw:CARD=Gone,DEV=0", "plughw:CARD=Gone,DEV=0")]
    [InlineData("default", "default")]
    public void The_card_key_is_the_hardware_and_not_the_alsa_id(string device, string key)
    {
        static RadioInterface Card(int number, string id, string hardware) =>
            new(id, RadioInterfaceKind.Cm108, new AlsaCard(number, id, 0, 0), null, null, hardware, null, null, null);

        CardKey.For(device, [Card(1, "Device", "usb:0d8c:0012@1-1.2"), Card(2, "Device_1", "usb:0d8c:0012:ABC123"), Card(0, "PCH", "card:PCH")]).Should().Be(key);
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
