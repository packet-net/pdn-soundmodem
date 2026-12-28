using AwesomeAssertions;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

public class CommandLineTests
{
    [Fact]
    public void Listen_without_a_ptt_is_receive_only_and_needs_no_address()
    {
        ParseResult result = CommandLine.Parse(["listen", "--device", "pipe:a,b,48000", "--call", "g4abc-1"]);

        result.Error.Should().BeNull();
        ToolOptions options = result.Options!;
        options.Verb.Should().Be(Verb.Listen);
        options.Ptt.Should().BeNull();
        options.Call.Should().Be("G4ABC-1", "the call is upper-cased as it goes on the air");
        options.To.Should().BeNull();
        options.Detail.Should().BeFalse();
    }

    [Fact]
    public void Send_joins_the_text_words_and_upper_cases_the_address()
    {
        ParseResult result = CommandLine.Parse(["send", "--device", "d", "--ptt", "serial:/dev/ttyUSB0", "--call", "G4ABC", "--to", "m0xyz-1", "--detail", "hello", "there", "--log", "x.log"]);

        result.Error.Should().BeNull();
        result.Options!.Text.Should().Be("hello there");
        result.Options.LogFile.Should().Be("x.log", "an option may come after the text words");
        result.Options.To.Should().Be("M0XYZ-1");
        result.Options.Detail.Should().BeTrue();
    }

    [Fact]
    public void Options_after_the_verb_and_before_the_text_are_read_as_options()
    {
        ParseResult result = CommandLine.Parse(["send", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--log", "x.log", "--to", "M0XYZ", "hi"]);

        result.Options!.LogFile.Should().Be("x.log");
        result.Options.Text.Should().Be("hi");
    }

    [Fact]
    public void Ping_takes_the_documented_defaults()
    {
        ParseResult result = CommandLine.Parse(["ping", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ"]);

        result.Options!.Count.Should().Be(5);
        result.Options.Size.Should().Be(32);
    }

    [Fact]
    public void Ping_reads_count_size_and_the_recording()
    {
        ParseResult result = CommandLine.Parse(["ping", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--count", "9", "--size", "100", "--record", "a.wav"]);

        result.Options!.Count.Should().Be(9);
        result.Options.Size.Should().Be(100);
        result.Options.RecordFile.Should().Be("a.wav");
    }

    [Fact]
    public void The_lead_in_is_none_unless_a_bench_run_asks_for_one()
    {
        CommandLine.Parse(["ping", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ"]).Options!.LeadInMilliseconds.Should().Be(0);
        CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC", "--txdelay", "150"]).Options!.LeadInMilliseconds.Should().Be(150);
    }

    [Fact]
    public void The_transmit_level_is_zero_unless_asked_for_and_is_held_to_what_the_peak_allows()
    {
        CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC"]).Options!.TransmitLevelDb.Should().Be(0);
        CommandLine.Parse(["listen", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--level", "-6"]).Options!.TransmitLevelDb.Should().Be(-6);
        CommandLine.Parse(["send", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--level", "+0.4", "hi"]).Options!.TransmitLevelDb.Should().Be(0.4);
        CommandLine.Parse(["ping", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--level", "-0.5"]).Options!.TransmitLevelDb.Should().Be(-0.5);
        CommandLine.Parse(["listen", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--level", "-30"]).Options!.TransmitLevelDb.Should().Be(-30);
    }

    [Fact]
    public void The_occupied_bandwidth_cap_is_none_unless_asked_for()
    {
        CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC"]).Options!.OccupiedBandwidthKhz.Should().BeNull();
        CommandLine.Parse(["listen", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--occupied-bandwidth-khz", "11"]).Options!.OccupiedBandwidthKhz.Should().Be(11);
        CommandLine.Parse(["send", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--occupied-bandwidth-khz", "16", "hi"]).Options!.OccupiedBandwidthKhz.Should().Be(16);
    }

    [Fact]
    public void Answer_reads_once_and_no_other_command_does()
    {
        CommandLine.Parse(["answer", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC-1", "--once"]).Options!.Once.Should().BeTrue();
        CommandLine.Parse(["answer", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC-1"]).Options!.Once.Should().BeFalse("without the option nothing changes");

        ParseResult elsewhere = CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC-1", "--once"]);
        elsewhere.Options.Should().BeNull();
        elsewhere.Error.Should().StartWith("--once does not apply to listen");
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("help")]
    public void Help_is_asked_for(string word) => CommandLine.Parse([word]).Help.Should().BeTrue();

    [Fact]
    public void No_arguments_shows_the_help() => CommandLine.Parse([]).Help.Should().BeTrue();

    [Theory]
    [InlineData("listen --call G4ABC", "--device is needed")]
    [InlineData("listen --device d", "--call is needed")]
    [InlineData("send --device d --call G4ABC --to M0XYZ hi", "--ptt is needed")]
    [InlineData("send --device d --ptt serial:x --call G4ABC hi", "--to is needed")]
    [InlineData("send --device d --ptt serial:x --call G4ABC --to M0XYZ", "no text to send")]
    [InlineData("ping --device d --ptt serial:x --call G4ABC", "--to is needed")]
    [InlineData("listen --device d --call G4ABC --to M0XYZ", "--to does not apply to listen")]
    [InlineData("listen --device d --call G4ABC --once", "--once does not apply to listen")]
    [InlineData("send --device d --ptt serial:x --call G4ABC --to M0XYZ --count 3 hi", "--count does not apply to send")]
    [InlineData("listen --device d --call G4ABC --frob", "unknown option --frob")]
    [InlineData("listen --device d --call G4ABC stray", "unexpected argument stray")]
    [InlineData("dance --device d", "unknown command dance")]
    [InlineData("listen --device", "--device needs a value")]
    [InlineData("listen --device d --device e --call G4ABC", "--device given twice")]
    [InlineData("listen --device d --call G4 ABC", "unexpected argument ABC")]
    [InlineData("listen --device d --call TOOLONGCALLSIGN-1234", "--call must be 1 to 16 characters")]
    [InlineData("listen --device d --call G4*BC", "--call must be 1 to 16 characters")]
    [InlineData("ping --device d --ptt serial:x --call G4ABC --to M0XYZ --count 0", "--count needs a whole number from 1 to 1000")]
    [InlineData("ping --device d --ptt serial:x --call G4ABC --to M0XYZ --size 2", "--size needs a whole number from 3 to 4000")]
    [InlineData("ping --device d --ptt serial:x --call G4ABC --to M0XYZ --size x", "--size needs a whole number")]
    [InlineData("listen --device d --call G4ABC --txdelay -1", "--txdelay needs a whole number of milliseconds, 0 or more")]
    [InlineData("listen --device d --call G4ABC --txdelay x", "--txdelay needs a whole number of milliseconds, 0 or more")]
    [InlineData("listen --device d --call G4ABC --txdelay", "--txdelay needs a value")]
    [InlineData("send --device d --ptt serial:x --call G4ABC --to M0XYZ --format 2048 hi", "there is no format 2048: formats are 0 to 2047")]
    [InlineData("send --device d --ptt serial:x --call G4ABC --to M0XYZ --format x hi", "there is no format x")]
    [InlineData("listen --device d --call G4ABC --format 100", "--format does not apply to listen")]
    [InlineData("send --device d --ptt serial:x --call G4ABC --to M0XYZ --level 1 hi", "refused: --level 1 dB would take the modem's 0.95 peak over full scale; the most is +0.4 dB")]
    [InlineData("listen --device d --call G4ABC --level -30.1", "--level takes -30 to +0.4 dB")]
    [InlineData("listen --device d --call G4ABC --level x", "--level needs a number of decibels")]
    [InlineData("listen --device d --call G4ABC --level", "--level needs a value")]
    [InlineData("listen --device d --call G4ABC --occupied-bandwidth-khz 0", "--occupied-bandwidth-khz needs a positive number of kilohertz")]
    [InlineData("listen --device d --call G4ABC --occupied-bandwidth-khz x", "--occupied-bandwidth-khz needs a positive number of kilohertz")]
    [InlineData("listen --device d --call G4ABC --occupied-bandwidth-khz 8", "refused: --occupied-bandwidth-khz 8 is narrower than the modem's narrowest burst")]
    [InlineData("listen --device d --call G4ABC --occupied-bandwidth-khz", "--occupied-bandwidth-khz needs a value")]
    [InlineData("formats --occupied-bandwidth-khz 11", "--occupied-bandwidth-khz does not apply to formats")]
    [InlineData("formats --level 0", "--level does not apply to formats")]
    [InlineData("formats --device d", "--device does not apply to formats")]
    [InlineData("formats --size 0", "--size needs a whole number from 1 to 4000")]
    public void A_mistake_is_one_line_saying_what_is_wrong(string line, string expectedStart)
    {
        ParseResult result = CommandLine.Parse(line.Split(' '));

        result.Options.Should().BeNull();
        result.Error.Should().StartWith(expectedStart);
        result.Error.Should().NotContain("\n");
        result.Error.Should().MatchRegex("^[\\x20-\\x7e]+$", "plain ASCII");
    }

    [Fact]
    public void Send_takes_a_named_format_and_formats_reads_only_its_size()
    {
        ParseResult send = CommandLine.Parse(["send", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--format", "100", "hi"]);
        send.Error.Should().BeNull();
        send.Options!.Format.Should().Be(100);
        send.Options.Text.Should().Be("hi");

        CommandLine.Parse(["send", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--format", "0", "hi"]).Options!.Format.Should().Be(0);
        CommandLine.Parse(["send", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--format", "2047", "hi"]).Options!.Format.Should().Be(2047);

        ParseResult list = CommandLine.Parse(["formats", "--size", "64"]);
        list.Error.Should().BeNull();
        list.Options!.Verb.Should().Be(Verb.Formats);
        list.Options.Size.Should().Be(64);
        CommandLine.Parse(["formats"]).Options!.Size.Should().Be(32);
    }

    [Fact]
    public void Traffic_takes_the_documented_defaults_and_its_options()
    {
        ParseResult defaults = CommandLine.Parse(["traffic", "--device", "d", "--ptt", "serial:x", "--call", "g4abc-1", "--to", "m0xyz-1"]);
        defaults.Error.Should().BeNull();
        ToolOptions options = defaults.Options!;
        options.Verb.Should().Be(Verb.Traffic);
        options.Call.Should().Be("G4ABC-1");
        options.To.Should().Be("M0XYZ-1");
        options.DurationSeconds.Should().Be(300);
        options.SizeGiven.Should().BeFalse("the default size comes from the station");
        options.RunLogFile.Should().BeNull();

        ParseResult given = CommandLine.Parse(["traffic", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC-1", "--to", "M0XYZ-1", "--duration", "30", "--size", "200", "--runlog", "run.jsonl"]);
        given.Error.Should().BeNull();
        given.Options!.DurationSeconds.Should().Be(30);
        given.Options.Size.Should().Be(200);
        given.Options.SizeGiven.Should().BeTrue();
        given.Options.RunLogFile.Should().Be("run.jsonl");
    }

    [Theory]
    [InlineData("traffic --device d --ptt serial:x --call G4ABC --to M0XYZ --duration 0", "--duration needs a whole number of seconds")]
    [InlineData("traffic --device d --ptt serial:x --call G4ABC --to M0XYZ --duration x", "--duration needs a whole number of seconds")]
    [InlineData("traffic --device d --ptt serial:x --call G4ABC --to M0XYZ --size 15", "--size needs a whole number from 16 to 65535")]
    [InlineData("traffic --device d --ptt serial:x --call G4ABC --to M0XYZ --size 65536", "--size needs a whole number from 16 to 65535")]
    [InlineData("traffic --device d --call G4ABC --to M0XYZ", "--ptt is needed")]
    [InlineData("traffic --device d --ptt serial:x --call G4ABC", "--to is needed")]
    [InlineData("listen --device d --call G4ABC --duration 30", "--duration does not apply to listen")]
    [InlineData("send --device d --ptt serial:x --call G4ABC --to M0XYZ --size 20 hi", "--size does not apply to send")]
    public void Traffic_mistakes_are_refused_plainly(string line, string expectedStart)
    {
        ParseResult result = CommandLine.Parse(line.Split(' '));

        result.Options.Should().BeNull();
        result.Error.Should().StartWith(expectedStart);
    }

    [Fact]
    public void The_runlog_option_is_read_for_any_command_that_opens_the_station()
    {
        CommandLine.Parse(["listen", "--device", "d", "--call", "G4ABC", "--runlog", "a.jsonl"]).Options!.RunLogFile.Should().Be("a.jsonl");
        CommandLine.Parse(["ping", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--runlog", "b.jsonl"]).Options!.RunLogFile.Should().Be("b.jsonl");
        CommandLine.Parse(["traffic", "--device", "d", "--ptt", "serial:x", "--call", "G4ABC", "--to", "M0XYZ", "--runlog", "c.jsonl"]).Options!.RunLogFile.Should().Be("c.jsonl");
    }

    [Fact]
    public void The_usage_text_is_plain_ascii_and_names_every_option()
    {
        Usage.Text.Should().MatchRegex("^[\\x20-\\x7e\\n]+$");
        foreach (string option in new[] { "--device", "--ptt", "--call", "--to", "--count", "--size", "--duration", "--once", "--detail", "--live", "--log", "--record", "--runlog", "--txdelay", "--format", "--version", "formats", "traffic", "tone", "--channel", "--deviation", "--seconds", "--level" })
        {
            Usage.Text.Should().Contain(option);
        }
    }
}
