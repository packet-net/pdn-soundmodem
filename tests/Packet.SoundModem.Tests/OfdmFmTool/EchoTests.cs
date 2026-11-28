using AwesomeAssertions;
using Packet.SoundModem.OfdmFmTool;

namespace Packet.SoundModem.Tests.OfdmFmTool;

/// <summary>The ping's private payload: the three bytes it has always had, and the sender's address after them when there is room.</summary>
public class EchoTests
{
    [Fact]
    public void A_request_carries_the_senders_address_and_a_reply_keeps_it()
    {
        byte[] request = Echo.MakeRequest(7, 32, "G4ABC-1");

        Echo.TryRead(request, out byte kind, out ushort sequence, out string? name).Should().BeTrue();
        kind.Should().Be(Echo.Request);
        sequence.Should().Be(7);
        name.Should().Be("G4ABC-1");

        byte[] reply = Echo.MakeReply(request);
        Echo.TryRead(reply, out kind, out sequence, out name).Should().BeTrue();
        kind.Should().Be(Echo.Reply);
        sequence.Should().Be(7);
        name.Should().BeNull("the address names the request's sender, not the station replying");
    }

    [Fact]
    public void A_request_that_carries_an_address_is_still_a_request_to_a_tool_that_ignores_it()
    {
        byte[] request = Echo.MakeRequest(9, 32, "M0XYZ-1");

        Echo.TryRead(request, out byte kind, out ushort sequence).Should().BeTrue();
        kind.Should().Be(Echo.Request);
        sequence.Should().Be(9);

        byte[] reply = Echo.MakeReply(request);
        Echo.TryRead(reply, out kind, out sequence).Should().BeTrue();
        kind.Should().Be(Echo.Reply);
        sequence.Should().Be(9);
    }

    [Fact]
    public void Every_request_from_a_tool_that_does_not_carry_an_address_reads_as_having_none()
    {
        // The old filler is (i * 31) + sequence from byte 3 on. The address marker is two zero bytes there, which that formula cannot produce, so no sequence can be mistaken for one.
        for (int sequence = 0; sequence < 256; sequence++)
        {
            byte[] request = Echo.MakeRequest((ushort)sequence, 32);

            Echo.TryRead(request, out byte kind, out ushort read, out string? name).Should().BeTrue();
            kind.Should().Be(Echo.Request);
            read.Should().Be((ushort)sequence);
            name.Should().BeNull($"sequence {sequence} must not look like a carried address");
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(12)]
    public void A_size_with_no_room_for_the_address_is_a_plain_request(int size)
    {
        byte[] request = Echo.MakeRequest(1, size, "G4ABC-1");

        request.Length.Should().Be(size);
        Echo.TryRead(request, out byte kind, out ushort sequence, out string? name).Should().BeTrue();
        kind.Should().Be(Echo.Request);
        sequence.Should().Be(1);
        name.Should().BeNull();
    }

    [Fact]
    public void The_address_is_only_taken_when_it_is_one()
    {
        byte[] request = Echo.MakeRequest(1, 32, "G4ABC-1");
        request[6] = (byte)'$';

        Echo.TryRead(request, out _, out _, out string? name).Should().BeTrue();
        name.Should().BeNull();
    }
}
