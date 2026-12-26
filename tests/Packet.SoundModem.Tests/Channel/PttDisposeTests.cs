using AwesomeAssertions;
using Packet.SoundModem.Channel;

namespace Packet.SoundModem.Tests.Channel;

/// <summary>A PTT device that has gone: the release fails where it is made, and the close says nothing more.</summary>
public class PttDisposeTests
{
    [Fact]
    public void A_cm108_that_has_gone_fails_its_unkey_and_closes_without_throwing()
    {
        var device = new DeadStream();
        var ptt = new Cm108Ptt(device);
        device.Dead = true;

        ptt.Invoking(p => p.Unkey()).Should().Throw<IOException>();
        ptt.Invoking(p => p.Dispose()).Should().NotThrow();
        device.Closed.Should().BeTrue();
    }

    [Fact]
    public void A_close_is_tried_whatever_the_release_threw_and_neither_gets_out()
    {
        bool closed = false;

        Action close = () => PttClose.Quietly(
            () => throw new InvalidOperationException("the port is not open"),
            () =>
            {
                closed = true;
                throw new IOException("Broken pipe");
            });

        close.Should().NotThrow();
        closed.Should().BeTrue();
    }

    /// <summary>Throws on write, flush and close once <see cref="Dead"/>.</summary>
    private sealed class DeadStream : MemoryStream
    {
        public bool Dead { get; set; }

        public bool Closed { get; private set; }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check();
            base.Write(buffer);
        }

        public override void Flush() => Check();

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
            Check();
        }

        private void Check()
        {
            if (Dead)
            {
                throw new IOException("Broken pipe");
            }
        }
    }
}
