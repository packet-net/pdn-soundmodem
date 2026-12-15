using System.Collections;
using System.Reflection;
using System.Text;
using AwesomeAssertions;
using M0LTE.OfdmFm;
using Packet.SoundModem.Channel;
using Packet.SoundModem.Daemon;
using Packet.SoundModem.Kiss;
using Packet.SoundModem.Modems.OfdmFmStation;
using Packet.SoundModem.Tests.Kiss;
using Packet.SoundModem.Tests.Modems.OfdmFmStation;

namespace Packet.SoundModem.Tests.Daemon;

/// <summary>
/// The daemon's KISS path, pinned frame for frame before the frame port is split: two daemon
/// stations on a fake clock, each with its KISS server, A driven by one fixed script. Everything
/// asserted here is written out as literal bytes, tags, order and text.
/// </summary>
public class OfdmFmKissFramesTests
{
    private static readonly byte[] CallsignG4ABC = [0x47, 0x34, 0x41, 0x42, 0x43];

    private static readonly byte[] IdentityFrame =
    [
        0xA0, 0x88, 0x9C, 0x92, 0x88, 0x40, 0xE0, 0x8E, 0x68, 0x82, 0x84, 0x86, 0x40, 0x61,
        0x03, 0xF0, 0x47, 0x34, 0x41, 0x42, 0x43,
    ];

    private static readonly byte[] UiBeacon =
    [
        0x84, 0x8A, 0x82, 0x86, 0x9E, 0x9C, 0xE0, 0x8E, 0x68, 0x82, 0x84, 0x86, 0x40, 0x63,
        0x03, 0xF0, 0x62, 0x65, 0x61, 0x63, 0x6F, 0x6E,
    ];

    private static readonly byte[] UiDigipeaterPending =
    [
        0x84, 0x8A, 0x82, 0x86, 0x9E, 0x9C, 0xE0, 0x8E, 0x68, 0x82, 0x84, 0x86, 0x40, 0x62,
        0x88, 0x92, 0x8E, 0x92, 0x62, 0x40, 0x64, 0x88, 0x92, 0x8E, 0x92, 0x64, 0x40, 0x61,
        0x03, 0xF0, 0x64, 0x69, 0x67, 0x69,
    ];

    private static readonly byte[] UiDigipeatersRepeated =
    [
        0x84, 0x8A, 0x82, 0x86, 0x9E, 0x9C, 0xE0, 0x8E, 0x68, 0x82, 0x84, 0x86, 0x40, 0x62,
        0x88, 0x92, 0x8E, 0x92, 0x62, 0x40, 0xE4, 0x88, 0x92, 0x8E, 0x92, 0x64, 0x40, 0xE1,
        0x03, 0xF0, 0x64, 0x69, 0x67, 0x69,
    ];

    private static readonly byte[] InformationFrame =
    [
        0x9A, 0x60, 0xB0, 0xB2, 0xB4, 0x40, 0xE2, 0x8E, 0x68, 0x82, 0x84, 0x86, 0x40, 0x63,
        0x00, 0xF0, 0x49, 0x2D, 0x66, 0x72, 0x6F, 0x6D, 0x2D, 0x41,
    ];

    private static readonly byte[] RrToStationB =
    [
        0x9A, 0x60, 0xB0, 0xB2, 0xB4, 0x40, 0x62, 0x8E, 0x68, 0x82, 0x84, 0x86, 0x40, 0xE3, 0x61,
    ];

    private static readonly byte[] RrToOtherStation =
    [
        0x9A, 0x60, 0x82, 0x84, 0x86, 0x40, 0x62, 0x8E, 0x68, 0x82, 0x84, 0x86, 0x40, 0xE3, 0x61,
    ];

    private static readonly byte[] UnidentifiedPortFrame =
    [
        0x92, 0x88, 0x8A, 0x9C, 0xA8, 0x40, 0xE0, 0x8E, 0x68, 0xB0, 0xB2, 0xB4, 0x40, 0x61,
        0x03, 0xF0, 0x68, 0x69,
    ];

    private static readonly byte[] NoCallsignAdvisory =
    [
        0x8E, 0x68, 0xB0, 0xB2, 0xB4, 0x40, 0xE0, 0xA0, 0x88, 0x9C, 0x92, 0x88, 0x40, 0x61,
        0x03, 0xF0, 0x6E, 0x6F, 0x20, 0x74, 0x72, 0x61, 0x6E, 0x73, 0x6D, 0x69, 0x74, 0x74,
        0x65, 0x72, 0x20, 0x63, 0x61, 0x6C, 0x6C, 0x73, 0x69, 0x67, 0x6E, 0x3A, 0x20, 0x73,
        0x65, 0x6E, 0x64, 0x20, 0x53, 0x45, 0x54, 0x48, 0x57, 0x20, 0x6F, 0x72, 0x20, 0x61,
        0x20, 0x55, 0x49, 0x20, 0x66, 0x72, 0x61, 0x6D, 0x65, 0x20, 0x74, 0x6F, 0x20, 0x50,
        0x44, 0x4E, 0x49, 0x44,
    ];

    private static readonly byte[] OversizedFrame =
    [
        0x9A, 0x60, 0xB0, 0xB2, 0xB4, 0x40, 0xE2, 0x8E, 0x68, 0x82, 0x84, 0x86, 0x40, 0x63,
        0x00, 0xF0, .. Enumerable.Repeat((byte)0x41, 4000),
    ];

    private sealed record AcceptedDatagram(
        string To, uint FromKey, byte Protocol, SendPriority Urgency, long Tag);

    [Fact]
    public async Task The_Daemon_Kiss_Path_Accepts_Its_Script_Frames_And_Delivers_Every_Frame_To_Station_B()
    {
        await using var a = new StationRig(seed: 11);
        await using var b = new StationRig(seed: 12);
        await using var c = new StationRig(seed: 13);
        var timeline = new Lock();
        a.Air.Timeline = timeline;
        b.Air.Timeline = timeline;
        a.Air.Radiated = chunk => b.Channel.ProcessReceive(chunk);
        b.Air.Radiated = chunk => a.Channel.ProcessReceive(chunk);
        var journal = new StationJournal("", _ => { }, _ => { });
        var config = new ModemConfig { SubChannel = 0, Mode = "ofdm-fm" };
        using var serviceA = new OfdmFmStationService(a.Channel, config, journal, null, a.Host, time: a.Clock);
        using var serviceB = new OfdmFmStationService(b.Channel, config, journal, null, b.Host, time: b.Clock);
        using var serviceC = new OfdmFmStationService(c.Channel, config, journal, null, c.Host, time: c.Clock);
        a.StartTransmitter();
        b.StartTransmitter();
        await using var aServer = new KissTcpServer(a.Channel, port: 0, subChannel: 0, time: a.Clock);
        await using var bServer = new KissTcpServer(b.Channel, port: 0, subChannel: 0, time: b.Clock);
        await using var cServer = new KissTcpServer(c.Channel, port: 0, subChannel: 0, time: c.Clock);
        aServer.Start();
        bServer.Start();
        cServer.Start();
        using KissTestClient aClient = await KissTestClient.ConnectAsync(aServer);
        using KissTestClient bClient = await KissTestClient.ConnectAsync(bServer);
        using KissTestClient cClient = await KissTestClient.ConnectAsync(cServer);

        var rejectedA = new List<string>();
        var rejectedC = new List<string>();
        a.Channel.TransmitRejected += (_, _, reason) =>
        {
            lock (rejectedA)
            {
                rejectedA.Add(reason.Message);
            }
        };
        c.Channel.TransmitRejected += (_, _, reason) =>
        {
            lock (rejectedC)
            {
                rejectedC.Add(reason.Message);
            }
        };

        byte[] idIdentity = [0x01, 0xE1];
        byte[] idBeacon = [0x01, 0x01];
        byte[] idDigiPending = [0x01, 0x02];
        byte[] idRepeated = [0x01, 0x03];
        byte[] idInformation = [0x01, 0x04];
        byte[] idSecondRr = [0x01, 0x07];
        byte[] idOversized = [0x01, 0x08];
        byte[] idUnreadable = [0x01, 0x09];
        byte[] idUnidentified = [0x01, 0x0A];
        var accepted = new List<AcceptedDatagram>();

        void Remember(long tag)
        {
            AcceptedDatagram? found = FindPending(a.Host, tag);
            found.Should().NotBeNull($"the host accepted tag {tag} and it waits in the station's queue");
            accepted.Add(found!);
        }

        // SETHW gives A its callsign and is echoed; the PDNID identity frame is consumed, with
        // neither a datagram, an ACKMODE answer, nor a frame on air.
        await aClient.SendAsync(new KissFrame(0, KissCommand.SetHardware, CallsignG4ABC));
        await aClient.ReadUntilAsync(
            frames => frames.Any(f => f.Command == KissCommand.SetHardware
                && f.Payload.AsSpan().SequenceEqual(CallsignG4ABC)),
            "A's SETHW echo");
        serviceA.Callsign.Should().Be("G4ABC");

        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idIdentity, .. IdentityFrame]));
        await aClient.FenceAsync();
        FindPending(a.Host, 1).Should().BeNull("the identity frame never becomes a datagram");

        // The UI frames, each through A's KISS port and settled on air before the next.
        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idBeacon, .. UiBeacon]));
        await aClient.FenceAsync();
        Remember(1);
        await StationRig.PumpAsync(
            () => a.Transmitted.Any(e => e.Tag.Value == 1) && b.Received.Length >= 1,
            "the UI beacon to go on air and reach B", a, b);
        await WaitForAckAsync(aClient, idBeacon);

        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idDigiPending, .. UiDigipeaterPending]));
        await aClient.FenceAsync();
        Remember(2);
        await StationRig.PumpAsync(
            () => a.Transmitted.Any(e => e.Tag.Value == 2) && b.Received.Length >= 2,
            "the UI frame with a digipeater pending to go on air and reach B", a, b);
        await WaitForAckAsync(aClient, idDigiPending);

        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idRepeated, .. UiDigipeatersRepeated]));
        await aClient.FenceAsync();
        Remember(3);
        await StationRig.PumpAsync(
            () => a.Transmitted.Any(e => e.Tag.Value == 3) && b.Received.Length >= 3,
            "the UI frame whose digipeaters have all repeated to go on air and reach B", a, b);
        await WaitForAckAsync(aClient, idRepeated);

        // To B: an I frame, then an RR while the I frame is still queued. To another station: an
        // RR while the I frame is still queued. All three are taken before any block is fed.
        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idInformation, .. InformationFrame]));
        await aClient.SendAsync(new KissFrame(0, KissCommand.Data, RrToStationB));
        await aClient.SendAsync(new KissFrame(0, KissCommand.Data, RrToOtherStation));
        await aClient.FenceAsync();
        Remember(4);
        Remember(5);
        Remember(6);
        await StationRig.PumpAsync(
            () => new long[] { 4, 5, 6 }.All(tag => a.Transmitted.Any(e => e.Tag.Value == tag)) && b.Received.Length >= 6,
            "the I frame and both acknowledgements to go and reach B", a, b);
        await WaitForAckAsync(aClient, idInformation);

        // A second RR to B, after the I frame has gone.
        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idSecondRr, .. RrToStationB]));
        await aClient.FenceAsync();
        Remember(7);
        await StationRig.PumpAsync(
            () => a.Transmitted.Any(e => e.Tag.Value == 7) && b.Received.Length >= 7,
            "the second RR to go after the I frame has gone and reach B", a, b);
        await WaitForAckAsync(aClient, idSecondRr);

        // Refusals on A: too large for one burst, then a frame whose header does not read.
        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idOversized, .. OversizedFrame]));
        await aClient.FenceAsync();
        await aClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idUnreadable, .. new byte[] { 0x01, 0x02, 0x03, 0x04 }]));
        await aClient.FenceAsync();

        // The third, unidentified port: a valid frame before any callsign.
        await cClient.SendAsync(new KissFrame(0, KissCommand.AckModeData, [.. idUnidentified, .. UnidentifiedPortFrame]));
        await cClient.ReadUntilAsync(
            frames => frames.Any(f => f.Command == KissCommand.Data), "the no-callsign advisory");

        // The four KISS timing commands.
        await aClient.SendAsync(new KissFrame(0, KissCommand.TxDelay, [20]));
        await aClient.SendAsync(new KissFrame(0, KissCommand.Persistence, [40]));
        await aClient.SendAsync(new KissFrame(0, KissCommand.SlotTime, [25]));
        await aClient.SendAsync(new KissFrame(0, KissCommand.TxTail, [5]));
        await aClient.FenceAsync();

        await bClient.ReadUntilAsync(
            frames => frames.Count(f => f.Command == KissCommand.Data) >= 7, "every frame to reach B's KISS port");
        List<KissFrame> aFrames = await aClient.FenceAsync();
        List<KissFrame> bFrames = await bClient.FenceAsync();
        List<KissFrame> cFrames = await cClient.FenceAsync();

        accepted.Should().Equal(
            new AcceptedDatagram("everyone", LinkAddress.FromAscii("G4ABC-1").Key, 0x00, SendPriority.Ordinary, 1),
            new AcceptedDatagram("DIGI1-2", LinkAddress.FromAscii("G4ABC-1").Key, 0x00, SendPriority.Ordinary, 2),
            new AcceptedDatagram("everyone", LinkAddress.FromAscii("DIGI2").Key, 0x00, SendPriority.Ordinary, 3),
            new AcceptedDatagram("M0XYZ-1", LinkAddress.FromAscii("G4ABC-1").Key, 0x00, SendPriority.Ordinary, 4),
            new AcceptedDatagram("M0XYZ-1", LinkAddress.FromAscii("G4ABC-1").Key, 0x00, SendPriority.Ordinary, 5),
            new AcceptedDatagram("M0ABC-1", LinkAddress.FromAscii("G4ABC-1").Key, 0x00, SendPriority.Expedited, 6),
            new AcceptedDatagram("M0XYZ-1", LinkAddress.FromAscii("G4ABC-1").Key, 0x00, SendPriority.Expedited, 7));

        a.Transmitted.Select(e => e.Tag.Value).Should().Equal(
            [1L, 2L, 3L, 6L, 4L, 5L, 7L],
            "the other station's acknowledgement first, then the I frame before its acknowledgement, then the second acknowledgement");

        aFrames.Should().HaveCount(6);
        aFrames[0].Port.Should().Be(0);
        aFrames[0].Command.Should().Be(KissCommand.SetHardware);
        aFrames[0].Payload.Should().Equal(CallsignG4ABC);
        aFrames.Skip(1).Select(f => f.Port).Should().AllBeEquivalentTo(0);
        aFrames.Skip(1).Select(f => f.Command).Should().AllBeEquivalentTo(KissCommand.AckModeData);
        aFrames.Skip(1).Select(f => Convert.ToHexString(f.Payload)).Should().Equal(
            "0101", "0102", "0103", "0104", "0107");

        bFrames.Should().HaveCount(7);
        byte[][] framesAtB =
        [
            UiBeacon,
            UiDigipeaterPending,
            UiDigipeatersRepeated,
            RrToOtherStation,
            InformationFrame,
            RrToStationB,
            RrToStationB,
        ];
        for (int n = 0; n < framesAtB.Length; n++)
        {
            bFrames[n].Port.Should().Be(0);
            bFrames[n].Command.Should().Be(KissCommand.Data);
            bFrames[n].Payload.Should().Equal(framesAtB[n], $"frame {n} leaving B's KISS port");
        }

        cFrames.Should().ContainSingle();
        cFrames[0].Port.Should().Be(0);
        cFrames[0].Command.Should().Be(KissCommand.Data);
        cFrames[0].Payload.Should().Equal(NoCallsignAdvisory);

        rejectedA.Should().Equal(
            "frame too large for one burst to M0XYZ-1 now (331 bytes room), not sent",
            "frame addresses unreadable, not sent");
        rejectedC.Should().Equal("no callsign set, not sent");

        serviceA.IgnoredKissSettings.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["txdelay"] = 1,
            ["persistence"] = 1,
            ["slottime"] = 1,
            ["txtail"] = 1,
        });
        a.Channel.Csma.TxDelayMilliseconds.Should().Be(100);
        a.Channel.Csma.Persistence.Should().Be(255);
        a.Channel.Csma.SlotTimeMilliseconds.Should().Be(100);
        a.Channel.Csma.TxTailMilliseconds.Should().Be(20);
    }

    private static async Task WaitForAckAsync(KissTestClient client, byte[] id)
    {
        await client.ReadUntilAsync(
            frames => frames.Any(f => f.Command == KissCommand.AckModeData && f.Payload.AsSpan().SequenceEqual(id)),
            $"the ACKMODE answer {Convert.ToHexString(id)}");
    }

    /// <summary>
    /// The station's accepted datagram with this tag, read from the station's queue while it waits
    /// there for the next block. A test reflection: nothing else in the host or the station exposes
    /// what the frame port handed the station.
    /// </summary>
    private static AcceptedDatagram? FindPending(OfdmFmStationHost host, long tag)
    {
        object station = host.StationForTests;
        if (ReadField(station, "_queueList") is IEnumerable queues)
        {
            foreach (object queue in queues)
            {
                if (queue is not null && Pending(queue, ReadField(queue, "Address"), tag) is { } found)
                {
                    return found;
                }
            }
        }

        if (ReadField(station, "_burst") is { } burst
            && ReadField(burst, "Queue") is { } burstQueue
            && ReadField(burstQueue, "Address") is LinkAddress burstTo
            && ReadField(burst, "Items") is IEnumerable items)
        {
            string burstToText = burstTo.IsEveryone ? "everyone" : Encoding.ASCII.GetString(burstTo.Bytes);
            foreach (object entry in items)
            {
                if (Match(entry, burstToText, tag) is { } built)
                {
                    return built;
                }
            }
        }

        return null;
    }

    private static AcceptedDatagram? Pending(object queue, object? address, long tag)
    {
        if (address is not LinkAddress to)
        {
            return null;
        }

        string toText = to.IsEveryone ? "everyone" : Encoding.ASCII.GetString(to.Bytes);
        foreach (string list in new[] { "Ordinary", "Expedited" })
        {
            if (ReadField(queue, list) is IEnumerable entries)
            {
                foreach (object entry in entries)
                {
                    if (Match(entry, toText, tag) is { } found)
                    {
                        return found;
                    }
                }
            }
        }

        return null;
    }

    private static AcceptedDatagram? Match(object entry, string to, long tag)
    {
        if (ReadField(entry, "Tag") is not HostTag hostTag || hostTag.Value != tag)
        {
            return null;
        }

        uint from = (uint)ReadField(entry, "From")!;
        byte protocol = (byte)ReadField(entry, "Protocol")!;
        bool expedited = (bool)ReadField(entry, "Expedited")!;
        return new AcceptedDatagram(to, from, protocol, expedited ? SendPriority.Expedited : SendPriority.Ordinary, tag);
    }

    // Reads M0LTE.OfdmFm's Station internals (_queueList, _burst and the queue and entry fields). A missing field throws, so a library
    // rename fails this test loudly instead of letting FindPending return null and an assertion pass without checking anything.
    private static object? ReadField(object target, string name) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(target.GetType().FullName, name)).GetValue(target);
}
