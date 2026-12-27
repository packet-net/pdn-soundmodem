namespace Packet.SoundModem.OfdmFmTool;

/// <summary>What --help prints. It ends with the same versions line every command prints first.</summary>
internal static class Usage
{
    internal static readonly string Text = Body.TrimEnd() + "\n\n" + Versions.Line();

    private const string Body = """
        pdn-ofdm: drive the OFDM-FM modem directly

        Usage:
          pdn-ofdm listen --device SPEC [--ptt SPEC] --call CALL [OPTIONS]
          pdn-ofdm send   --device SPEC --ptt SPEC --call CALL --to ADDRESS [OPTIONS] TEXT...
          pdn-ofdm ping   --device SPEC --ptt SPEC --call CALL --to ADDRESS [--count N] [--size BYTES] [OPTIONS]
          pdn-ofdm traffic --device SPEC --ptt SPEC --call CALL --to ADDRESS [--duration SECONDS] [--size BYTES] [OPTIONS]
          pdn-ofdm answer --device SPEC --ptt SPEC --call CALL [--once] [OPTIONS]
          pdn-ofdm call   --device SPEC --ptt SPEC --call CALL --to CALLSIGN [--get BYTES] [OPTIONS]
          pdn-ofdm tone   --device SPEC --ptt SPEC --call CALL (--channel 12.5|25 | --deviation KHZ)
                          [--seconds N] [--level DB] [--carrier SPEC] [--log FILE]
          pdn-ofdm formats [--size BYTES]
          pdn-ofdm --version

        Options:
          --device SPEC    Audio device: an ALSA name such as plughw:CARD=Device,DEV=0,
                           or pipe:IN,OUT[,RATE].
          --ptt SPEC       serial:DEVICE[:rts|:dtr] or cm108:HIDRAW[:GPIO]. Without it
                           listen is receive-only.
          --call CALL      This station's callsign and link address.
          --to ADDRESS     The other station's link address (a callsign, for call).
          --count N        Pings to send (default 5).
          --size BYTES     Ping size (default 32); formats: the payload size (default 32).
                           traffic: datagram size (default: the largest the station takes).
          --duration SECONDS
                           traffic: how long to send (default 300).
          --get BYTES      call: ask for BYTES, time them and disconnect.
          --channel 12.5|25
                           tone: the channel spacing; bursts peak at 2.5 or 5.0 kHz.
          --deviation KHZ  tone: the peak deviation wanted of the bursts, 0.5 to 7.5.
          --seconds N      tone: how long to send it (default 60, 1 to 60).
          --once           answer: stop after the first session has ended.
          --carrier SPEC   The radio's own carrier indication: tait:DEVICE (its control port).
          --txdelay MS     Silence from keying to the station's own 88 ms lead-in
                           (default 0; held to 300).
          --format N       send: the standard format to use, 0 to 2047, whatever the
                           link knows.
          --level DB       Scale everything sent, the Morse included, by DB from
                           the modem's own level (default 0; -30 to +0.4, its
                           peak being 0.95). On top of a level saved by tone.
          --occupied-bandwidth-khz KHZ
                           The station's occupied bandwidth, ITU 99 percent power,
                           in kHz: an emission limit, not a channel spacing. 11 for
                           a 12.5 kHz channel (11K0), 16 for 25 kHz (16K0). Default:
                           no cap. Until calibration, the limits assume 5.85 kHz
                           peak deviation and the trace says the cap is unverified.
          --detail         Trace in detail.
          --live           A status display in place of the scrolling log: listen, ping,
                           traffic, answer, call.
          --log FILE       Append every line to FILE.
          --record FILE    Write the received audio to FILE, 48 kHz mono WAV.
          --runlog FILE    Append JSON Lines records, one per burst or attempt, to FILE.
          --version        Print the tool and modem library versions.
        """;
}
