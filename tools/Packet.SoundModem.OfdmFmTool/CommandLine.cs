using System.Globalization;

namespace Packet.SoundModem.OfdmFmTool;

/// <summary>The commands.</summary>
internal enum Verb
{
    Listen,
    Send,
    Ping,
    Traffic,
    Answer,
    Call,
    Formats,
    Tone,
}

/// <summary>What the command line asked for. Addresses are upper case, as they go on the air.</summary>
internal sealed record ToolOptions
{
    public required Verb Verb { get; init; }

    public required string Device { get; init; }

    public string? Ptt { get; init; }

    public required string Call { get; init; }

    public string? To { get; init; }

    public string Text { get; init; } = "";

    public int Count { get; init; } = DefaultCount;

    public int Size { get; init; } = DefaultSize;

    /// <summary>True when --size was given. For traffic, false means the largest datagram the station takes for the address now.</summary>
    public bool SizeGiven { get; init; }

    /// <summary>For traffic: how long to send for, seconds.</summary>
    public int DurationSeconds { get; init; } = DefaultDuration;

    /// <summary>For call: ask for this many bytes and time them, instead of an interactive session.</summary>
    public int? Get { get; init; }

    /// <summary>For tone: the peak deviation the modem's bursts are to reach, kHz, from --channel or --deviation.</summary>
    public double DeviationKhz { get; init; }

    /// <summary>For tone: how long the tone lasts, seconds.</summary>
    public int ToneSeconds { get; init; } = ToneCommand.DefaultSeconds;

    /// <summary>Where the radio's own carrier indication comes from (<c>tait:DEVICE</c>), or null for none.</summary>
    public string? Carrier { get; init; }

    /// <summary>For answer: stop after the first session has ended.</summary>
    public bool Once { get; init; }

    /// <summary>The silence the OFDM-FM host puts before each burst's own 88 ms lead-in, in milliseconds. Zero: none, which is the station's default. An explicit override for a bench run.</summary>
    public int LeadInMilliseconds { get; init; }

    /// <summary>For send: the standard format the burst must use, whatever the link knows, or null for the station's own choice.</summary>
    public int? Format { get; init; }

    /// <summary>The gain on everything sent, in decibels, relative to the modem's own level: the bursts, the Morse identification and <c>tone</c>'s tone. Zero: as rendered.</summary>
    public double TransmitLevelDb { get; init; }

    /// <summary>The occupied bandwidth the station may not exceed, kHz, or null for no cap. An occupied bandwidth, not a channel spacing: 11 for 12.5 kHz spacing, 16 for 25 kHz.</summary>
    public double? OccupiedBandwidthKhz { get; init; }

    /// <summary>The most <see cref="TransmitLevelDb"/> may be raised: the modem's bursts peak at 0.95 of full scale, leaving this much before it.</summary>
    public const double MaxLevelDb = Linux.SavedLevel.MaxOwnDb;

    /// <summary>The least <see cref="TransmitLevelDb"/> may be lowered. The Morse identification comes down with it, so it stops well short of silence.</summary>
    public const double MinLevelDb = Linux.SavedLevel.MinOwnDb;

    public bool Detail { get; init; }

    /// <summary>A status display on the terminal in place of the scrolling log.</summary>
    public bool Live { get; init; }

    public string? LogFile { get; init; }

    public string? RecordFile { get; init; }

    public string? RunLogFile { get; init; }

    public const int DefaultCount = 5;

    public const int DefaultSize = 32;

    public const int DefaultDuration = 300;
}

/// <summary>The outcome of reading the command line: the options, the help text wanted, the versions wanted, or one line saying what is wrong.</summary>
internal sealed record ParseResult(ToolOptions? Options, bool Help, bool Version, string? Error)
{
    public static ParseResult Ok(ToolOptions options) => new(options, false, false, null);

    public static ParseResult ShowHelp() => new(null, true, false, null);

    public static ParseResult ShowVersion() => new(null, false, true, null);

    public static ParseResult Fail(string error) => new(null, false, false, error);
}

/// <summary>Reads the command line. Pure: nothing is opened and nothing is printed.</summary>
internal static class CommandLine
{
    private const string SeeHelp = ": see pdn-ofdm --help";

    private static readonly string[] ValueOptions = ["--device", "--ptt", "--call", "--to", "--count", "--size", "--duration", "--get", "--carrier", "--txdelay", "--log", "--record", "--runlog", "--format", "--level", "--occupied-bandwidth-khz", "--channel", "--deviation", "--seconds"];

    public static ParseResult Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || args[0] is "--help" or "-h" or "help")
        {
            return ParseResult.ShowHelp();
        }

        if (args[0] == "--version")
        {
            return ParseResult.ShowVersion();
        }

        if (args[0] == "formats")
        {
            return ParseFormats(args);
        }

        Verb verb;
        switch (args[0])
        {
            case "listen":
                verb = Verb.Listen;
                break;
            case "send":
                verb = Verb.Send;
                break;
            case "ping":
                verb = Verb.Ping;
                break;
            case "traffic":
                verb = Verb.Traffic;
                break;
            case "answer":
                verb = Verb.Answer;
                break;
            case "call":
                verb = Verb.Call;
                break;
            case "tone":
                verb = Verb.Tone;
                break;
            default:
                return ParseResult.Fail($"unknown command {args[0]}{SeeHelp}");
        }

        var values = new Dictionary<string, string>();
        bool detail = false;
        bool once = false;
        bool live = false;
        var words = new List<string>();
        for (int i = 1; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg == "--")
            {
                words.AddRange(args.Skip(i + 1));
                break;
            }

            if (arg == "--help" || arg == "-h")
            {
                return ParseResult.ShowHelp();
            }

            if (arg == "--detail")
            {
                detail = true;
            }
            else if (arg == "--live")
            {
                live = true;
            }
            else if (arg == "--once")
            {
                once = true;
            }
            else if (ValueOptions.Contains(arg))
            {
                if (i + 1 >= args.Count)
                {
                    return ParseResult.Fail($"{arg} needs a value{SeeHelp}");
                }

                if (!values.TryAdd(arg, args[++i]))
                {
                    return ParseResult.Fail($"{arg} given twice");
                }
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                return ParseResult.Fail($"unknown option {arg}{SeeHelp}");
            }
            else if (verb == Verb.Send)
            {
                words.Add(arg);
            }
            else
            {
                return ParseResult.Fail($"unexpected argument {arg}{SeeHelp}");
            }
        }

        if (once && verb != Verb.Answer)
        {
            return ParseResult.Fail($"--once does not apply to {args[0]}{SeeHelp}");
        }

        if (live && verb is (Verb.Tone or Verb.Send))
        {
            return ParseResult.Fail($"--live does not apply to {args[0]}{SeeHelp}");
        }

        if (detail && verb == Verb.Tone)
        {
            return ParseResult.Fail($"--detail does not apply to tone{SeeHelp}");
        }

        foreach (string option in values.Keys)
        {
            bool applies = option switch
            {
                "--to" => verb is Verb.Send or Verb.Ping or Verb.Traffic or Verb.Call,
                "--count" => verb == Verb.Ping,
                "--size" => verb is Verb.Ping or Verb.Traffic,
                "--duration" => verb == Verb.Traffic,
                "--get" => verb == Verb.Call,
                "--format" => verb == Verb.Send,
                "--channel" or "--deviation" or "--seconds" => verb == Verb.Tone,
                "--device" or "--ptt" or "--call" or "--level" or "--log" or "--carrier" => true,
                _ => verb != Verb.Tone,
            };
            if (!applies)
            {
                return ParseResult.Fail($"{option} does not apply to {args[0]}{SeeHelp}");
            }
        }

        if (!values.TryGetValue("--device", out string? device))
        {
            return ParseResult.Fail($"--device is needed{SeeHelp}");
        }

        if (!values.TryGetValue("--call", out string? call))
        {
            return ParseResult.Fail($"--call is needed{SeeHelp}");
        }

        call = call.ToUpperInvariant();
        if (!ValidCall(call))
        {
            return ParseResult.Fail("--call must be 1 to 16 characters of A-Z, 0-9, / and -");
        }

        values.TryGetValue("--ptt", out string? ptt);
        if (verb is Verb.Answer or Verb.Call && !Packet.Core.Callsign.TryParse(call, out _))
        {
            return ParseResult.Fail("--call must be a callsign with an SSID of 0 to 15, such as G4ABC-1");
        }

        string? to = null;
        if (verb is Verb.Answer or Verb.Tone && ptt is null)
        {
            return ParseResult.Fail($"--ptt is needed{SeeHelp}");
        }

        if (verb is Verb.Send or Verb.Ping or Verb.Traffic or Verb.Call)
        {
            if (ptt is null)
            {
                return ParseResult.Fail($"--ptt is needed{SeeHelp}");
            }

            if (!values.TryGetValue("--to", out to))
            {
                return ParseResult.Fail($"--to is needed{SeeHelp}");
            }

            to = to.ToUpperInvariant();
            if (to.Length is < 1 or > 32 || to.Any(c => c is < '!' or > '~'))
            {
                return ParseResult.Fail("--to must be 1 to 32 printable characters, no spaces");
            }

            if (verb == Verb.Call && !Packet.Core.Callsign.TryParse(to, out _))
            {
                return ParseResult.Fail("--to must be a callsign with an SSID of 0 to 15, such as M0XYZ-1");
            }
        }

        string text = "";
        if (verb == Verb.Send)
        {
            text = string.Join(' ', words);
            if (text.Length == 0)
            {
                return ParseResult.Fail($"no text to send{SeeHelp}");
            }
        }

        double deviationKhz = 0;
        int toneSeconds = ToneCommand.DefaultSeconds;
        if (verb == Verb.Tone)
        {
            bool spaced = values.TryGetValue("--channel", out string? spacing);
            bool direct = values.TryGetValue("--deviation", out string? deviationText);
            if (spaced == direct)
            {
                return ParseResult.Fail("tone needs --channel 12.5|25 or --deviation KHZ" + (spaced ? ", not both" : ""));
            }

            if (spaced)
            {
                if (spacing is not ("12.5" or "25"))
                {
                    return ParseResult.Fail("--channel is 12.5 or 25; for another target use --deviation KHZ");
                }

                deviationKhz = spacing == "25" ? DeviationTone.Deviation25Khz : DeviationTone.Deviation12Khz5;
            }
            else if (!double.TryParse(deviationText, NumberStyles.Float, CultureInfo.InvariantCulture, out deviationKhz)
                || !(deviationKhz >= DeviationTone.MinDeviationKhz && deviationKhz <= DeviationTone.MaxDeviationKhz))
            {
                return ParseResult.Fail($"--deviation needs a number of kHz from {DeviationTone.MinDeviationKhz.ToString(CultureInfo.InvariantCulture)} to {DeviationTone.MaxDeviationKhz.ToString(CultureInfo.InvariantCulture)}");
            }

            if (values.TryGetValue("--seconds", out string? secondsText) && !TryWhole(secondsText, 1, ToneCommand.MaxSeconds, out toneSeconds))
            {
                return ParseResult.Fail($"--seconds needs a whole number from 1 to {ToneCommand.MaxSeconds}");
            }
        }

        int count = ToolOptions.DefaultCount;
        if (values.TryGetValue("--count", out string? countText) && !TryWhole(countText, 1, 1000, out count))
        {
            return ParseResult.Fail("--count needs a whole number from 1 to 1000");
        }

        int size = ToolOptions.DefaultSize;
        int leastSize = verb == Verb.Traffic ? Traffic.HeaderSize : Echo.HeaderSize;
        int mostSize = verb == Verb.Traffic ? 65535 : 4000;
        if (values.TryGetValue("--size", out string? sizeText) && !TryWhole(sizeText, leastSize, mostSize, out size))
        {
            return ParseResult.Fail($"--size needs a whole number from {leastSize} to {mostSize}");
        }

        int duration = ToolOptions.DefaultDuration;
        if (values.TryGetValue("--duration", out string? durationText) && !TryWhole(durationText, 1, 86400, out duration))
        {
            return ParseResult.Fail("--duration needs a whole number of seconds, 1 to 86400");
        }

        if (values.TryGetValue("--carrier", out string? carrier) && CarrierSpec.Parse(carrier, out _) is { } carrierProblem)
        {
            return ParseResult.Fail(carrierProblem);
        }

        int leadIn = 0;
        if (values.TryGetValue("--txdelay", out string? leadInText) && !TryWhole(leadInText, 0, 1_000_000, out leadIn))
        {
            return ParseResult.Fail("--txdelay needs a whole number of milliseconds, 0 or more");
        }

        int? get = null;
        if (values.TryGetValue("--get", out string? getText))
        {
            if (!TryWhole(getText, 1, 1_000_000, out int bytes))
            {
                return ParseResult.Fail("--get needs a whole number from 1 to 1000000");
            }

            get = bytes;
        }

        double levelDb = 0;
        if (values.TryGetValue("--level", out string? levelText))
        {
            if (!double.TryParse(levelText, NumberStyles.Float, CultureInfo.InvariantCulture, out levelDb) || !double.IsFinite(levelDb))
            {
                return ParseResult.Fail("--level needs a number of decibels");
            }

            if (levelDb > ToolOptions.MaxLevelDb)
            {
                return ParseResult.Fail($"refused: --level {levelDb.ToString("0.##", CultureInfo.InvariantCulture)} dB would take the modem's 0.95 peak over full scale; the most is +{ToolOptions.MaxLevelDb.ToString("0.0", CultureInfo.InvariantCulture)} dB");
            }

            if (levelDb < ToolOptions.MinLevelDb)
            {
                return ParseResult.Fail($"--level takes {ToolOptions.MinLevelDb.ToString("0", CultureInfo.InvariantCulture)} to +{ToolOptions.MaxLevelDb.ToString("0.0", CultureInfo.InvariantCulture)} dB");
            }
        }

        double? occupiedBandwidthKhz = null;
        if (values.TryGetValue("--occupied-bandwidth-khz", out string? occupiedText))
        {
            if (!double.TryParse(occupiedText, NumberStyles.Float, CultureInfo.InvariantCulture, out double khz) || !double.IsFinite(khz) || khz <= 0)
            {
                return ParseResult.Fail("--occupied-bandwidth-khz needs a positive number of kilohertz: 11 for a 12.5 kHz channel, 16 for a 25 kHz one");
            }

            double least = M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz;
            if (khz < least)
            {
                return ParseResult.Fail($"refused: --occupied-bandwidth-khz {khz.ToString("0.##", CultureInfo.InvariantCulture)} is narrower than the modem's narrowest burst, {least.ToString("0.0", CultureInfo.InvariantCulture)} kHz");
            }

            occupiedBandwidthKhz = khz;
        }

        int? format = null;
        if (values.TryGetValue("--format", out string? formatText))
        {
            if (!TryWhole(formatText, 0, M0LTE.OfdmFm.StandardFormats.Count - 1, out int number))
            {
                return ParseResult.Fail($"there is no format {formatText}: formats are 0 to {M0LTE.OfdmFm.StandardFormats.Count - 1}");
            }

            format = number;
        }

        return ParseResult.Ok(new ToolOptions
        {
            Verb = verb,
            Device = device,
            Ptt = ptt,
            Call = call,
            To = to,
            Text = text,
            Count = count,
            Size = size,
            SizeGiven = values.ContainsKey("--size"),
            DurationSeconds = duration,
            Get = get,
            DeviationKhz = deviationKhz,
            ToneSeconds = toneSeconds,
            Carrier = carrier,
            LeadInMilliseconds = leadIn,
            Format = format,
            TransmitLevelDb = levelDb,
            OccupiedBandwidthKhz = occupiedBandwidthKhz,
            Once = once,
            Detail = detail,
            Live = live,
            LogFile = values.GetValueOrDefault("--log"),
            RecordFile = values.GetValueOrDefault("--record"),
            RunLogFile = values.GetValueOrDefault("--runlog"),
        });
    }

    /// <summary>Reads <c>formats</c>: a payload size and nothing else. No device, no call, nothing keyed.</summary>
    private static ParseResult ParseFormats(IReadOnlyList<string> args)
    {
        int size = ToolOptions.DefaultSize;
        bool sized = false;
        for (int i = 1; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg is "--help" or "-h")
            {
                return ParseResult.ShowHelp();
            }

            if (arg == "--size")
            {
                if (sized)
                {
                    return ParseResult.Fail("--size given twice");
                }

                if (i + 1 >= args.Count)
                {
                    return ParseResult.Fail($"--size needs a value{SeeHelp}");
                }

                if (!TryWhole(args[++i], 1, FormatsList.MaxSize, out size))
                {
                    return ParseResult.Fail($"--size needs a whole number from 1 to {FormatsList.MaxSize}");
                }

                sized = true;
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                return ParseResult.Fail($"{arg} does not apply to formats{SeeHelp}");
            }
            else
            {
                return ParseResult.Fail($"unexpected argument {arg}{SeeHelp}");
            }
        }

        return ParseResult.Ok(new ToolOptions { Verb = Verb.Formats, Device = "", Call = "", Size = size });
    }

    private static bool ValidCall(string call) =>
        call.Length is >= 1 and <= 16 && call.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '/' or '-');

    private static bool TryWhole(string text, int low, int high, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= low && value <= high;
}
