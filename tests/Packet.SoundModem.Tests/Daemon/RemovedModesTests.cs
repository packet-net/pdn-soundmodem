using AwesomeAssertions;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Modems;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>
/// The eight fixed OFDM-FM modes are gone. A configuration or a <c>--modem</c> flag that still
/// names one is refused with one line saying what to write instead.
/// </summary>
public sealed class RemovedModesTests : IDisposable
{
    private readonly ScratchDirectory _dir = new("pdnsm-removed-modes");

    public void Dispose() => _dir.Dispose();

    public static TheoryData<string> Removed() =>
    [
        "ofdm-fm-narrow", "ofdm-fm-6k", "ofdm-fm-6k-fast", "ofdm-fm-8k", "ofdm-fm-8k-r56",
        "ofdm-fm-8k-r78", "ofdm-fm-8k-follow", "ofdm-fm-8k-adaptive",
    ];

    private static string Station(string mode) =>
        $$"""{"device":"null","modems":[{"subChannel":0,"mode":"{{mode}}"}]}""";

    private static string Line(string mode) =>
        $"modem 0: mode \"{mode}\" was removed in 0.124.0; use \"ofdm-fm\"";

    [Theory]
    [MemberData(nameof(Removed))]
    public void A_Config_File_Naming_A_Removed_Mode_Is_Refused(string mode)
    {
        string path = Path.Combine(_dir.FullName, "soundmodem.json");
        File.WriteAllText(path, Station(mode));

        DaemonConfig.TryLoad(path, out string error).Should().BeNull();

        error.Split('\n').Select(l => l.Trim()).Should().Contain(Line(mode));
        ModemCatalog.IsKnown(mode).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Removed))]
    public void The_Config_Api_Refuses_It_With_The_Same_Line(string mode)
    {
        string? error = ConfigApi.LoadProposed(Station(mode), null, out DaemonConfig? proposed);

        proposed.Should().BeNull();
        error.Should().NotBeNull();
        error!.Split('\n').Select(l => l.Trim()).Should().Contain(Line(mode));
    }

    [Theory]
    [MemberData(nameof(Removed))]
    public void The_Modem_Flag_Is_Refused_With_The_Same_Line(string mode)
    {
        var errors = new List<string>();
        var journal = new StationJournal("", _ => { }, errors.Add);

        StationFactory.TryResolveDspRate(
            [new ModemConfig { SubChannel = 0, Mode = mode }], journal, out _).Should().BeFalse();

        errors.Should().ContainSingle().Which.Should().EndWith(Line(mode));
    }

    [Fact]
    public void A_Monitor_Is_Told_To_Remove_The_Entry_Because_It_Cannot_Watch_The_Station()
    {
        string? error = ConfigApi.LoadProposed(
            """
            {
              "bind": "127.0.0.1",
              "waterfall": { "port": 8099, "title": "A site" },
              "monitor": {
                "directory": "http://127.0.0.1:1/instances",
                "modems": [ { "subChannel": 0, "mode": "ofdm-fm-8k", "rfFrequency": 144800000 } ]
              }
            }
            """,
            null,
            out _);

        error.Should().Contain(
            "monitor modem 0: mode \"ofdm-fm-8k\" was removed in 0.124.0; remove this modem");
    }

    [Fact]
    public void The_Adaptive_Station_Is_Not_One_Of_Them() =>
        RemovedModes.Refusal("ofdm-fm").Should().BeNull();
}
