# Trial OFDM-FM

OFDM-FM is fast data over an ordinary FM radio. The station picks its rate burst by burst from what the other end can hear, from 0.25 kbit/s on a weak path to over 30 kbit/s on a good one. This page sets up two stations running it, attaches your KISS software, and says what to send back once you have tried it. It is a trial: expect rough edges, and tell us about them.

If your node is the [PDN node](https://github.com/packet-net/packet.net), stop here. It has its own built-in `ofdm-fm` port and needs none of this; set it up in the node.

## Before you start

- Two stations, each a Linux machine with a radio. OFDM-FM talks only to another OFDM-FM station.
- A radio and interface for each (below).
- A KISS host on each machine: LinBPQ, Linux kernel AX.25 through `kissattach`, or any KISS client.
- A clear channel you are allowed to use for data, and someone at the other end.

## Install

Add the packet-net apt repository as in [01-install.md](01-install.md#add-the-repository), then install both packages:

```sh
sudo apt update
sudo apt install pdn-soundmodem pdn-ofdm
```

`pdn-soundmodem` is the modem service your KISS host attaches to. `pdn-ofdm` is a small tool that runs the same modem by itself, with no AX.25 and no config file, for checking a link quickly.

## Choose a radio and interface

Flat audio is best: the radio's discriminator out and modulator in, with no de-emphasis, pre-emphasis or voice filtering. A data port (often a 6-pin mini-DIN marked DATA or 9600) usually gives you that. A CM108-style interface works, such as an AIOC, a URI50 or a Tait with a [tait-cm108 board](hardware/tait-tm8100-cm108.md). Through the mic and speaker the station still works, but at the narrow, slow end.

Wire it and choose the PTT line as in [03-radios-and-interfaces.md](03-radios-and-interfaces.md).

Set the radio's own transmit timeout timer, to a minute or so. The modem never keys for more than 30 seconds, except the `tone` command, which runs for up to 60 (the radio's timer may end it early; run it again). But if the machine crashes mid-burst some interfaces hold PTT on (an AIOC's keying latches), and the radio's timer is then the only thing that lets go.

Open the squelch fully, or set it as low as it goes. The modem decides for itself what is a signal, and a squelch that opens late cuts off the start of every burst.

## Set the levels

Set them as in [04-levels.md](04-levels.md), with two differences.

- **Receive.** Leave the squelch open. The level sets itself: at start the station is given no audio for the first few seconds, up to about 20, while it listens to the receiver's hiss and sets the sound card's capture control so the hiss is at -24 dBFS (give or take 3 dB). Later it only turns the level down if the audio clips, by 3 dB at most. Start on a clear channel: a carrier that lasts the whole of the listening can be taken for hiss. To set the radio's volume by eye, run `pdn-ofdm listen --live` on a clear channel and turn the volume until the `RX level` bar ends between its two marks. If the level drifts out later, `pdn-ofdm` says once in its log which way to turn the volume. `pdn-ofdm` sets the level on every run, replacing anything set with `alsamixer`, and the card stays there afterwards; the daemon does the same unless a level is set with `"captureGainDb"` in the config or the RX gain slider on the page. To hand it back, remove the config key and `mixer-state.json` and restart. The lines, in the journal with `ofdm-fm:` in front and in `pdn-ofdm` with the time:
  - `Receive level set: capture 14 dB (hiss at -24 dBFS)`, or `good` in place of `set` when it was already right.
  - `No receiver noise heard: open the squelch, or check the audio lead`. The level is as it was. Fix either and restart.
  - `Receive level left as set: capture 14 dB (hiss at -30 dBFS)`: your own setting. It adds `too quiet` or `too loud` when that setting is outside the working range.
  - Anything else starting `Receive` says what could not be done; [the pdn-ofdm README](../tools/Packet.SoundModem.OfdmFmTool/README.md#receive-level) lists them.
- **Transmit.** Aim for 2.5 kHz peak deviation on a 12.5 kHz channel, 5.0 kHz on a 25 kHz one. The quickest way is `pdn-ofdm tone --channel 12.5` (or `25`), which picks the tone and says what to do:

  ```sh
  sudo systemctl stop pdn-soundmodem
  pdn-ofdm tone --device plughw:CARD=Device,DEV=0 --ptt cm108:/dev/hidraw0 --call G4ABC-1 --channel 12.5
  ```

  Stop the service first: the tool needs the card. It identifies, then sends one tone. Watch the carrier on an SDR waterfall or a narrow CW filter and raise the level from low until the carrier first vanishes; the arrows change it while the tone plays (Up and Down 1 dB, Left and Right 0.1 dB). That is where the transmit level is set: what you end on is saved for the card, and `pdn-ofdm` and the service both use it from then on. The tone lasts 60 seconds; the radio's time-out timer may end it early, so run it again. [Its README](../tools/Packet.SoundModem.OfdmFmTool/README.md#commands) has the rest.

  Or use the station page's single-tone test: null an 875 Hz tone for 2.5 kHz, or a 1751 Hz tone for 5.0 kHz, typed into the One tone entry. The test tone peaks at 0.8 of full scale and the modem's bursts at 0.95, so these put the bursts on target.

## Write the config

Stop the service, then write `/etc/pdn-soundmodem/soundmodem.json`:

```json
{
  "device": "plughw:CARD=Device,DEV=0",
  "ptt": { "type": "cm108", "device": "/dev/hidraw0" },
  "modems": [ { "subChannel": 0, "mode": "ofdm-fm", "occupiedBandwidthKhz": 11 } ],
  "waterfall": { "port": 8107 }
}
```

`occupiedBandwidthKhz` is the widest signal the station may put out. Set `11` on a 12.5 kHz channel and `16` on a 25 kHz one. Leave it out and there is no limit. The cap relies on the deviation being set as above: until the other station has measured your transmitter, it assumes 5.85 kHz peak deviation at full scale, and a radio driven harder than that can exceed it.

The station runs alone on its radio: no other modems in the list, and no `ardop`, `paging`, `s5066` or `polyglot` sections. There is no callsign in the file either; that comes from your KISS host.

```sh
sudo systemctl restart pdn-soundmodem
journalctl -u pdn-soundmodem -f
```

You should see:

```
pdn-soundmodem 0.122.0, commit d581b23ef47836665c2a172e5112359da0d0cb5f
ofdm-fm: modem 0, 3 decode threads, 11 kHz cap
ofdm-fm: no callsign yet, listening only; a host must give one before anything transmits
kiss tcp: 127.0.0.1:8105 (all modems, by sub-channel nibble, frames to 8192 bytes)
ptt: cm108 /dev/hidraw0 (gpio 3)
audio: plughw:CARD=Device,DEV=0 capture 48000 Hz -> 48000 Hz
```

If the service refuses the file instead, the journal says which key to remove; [12-troubleshooting.md](12-troubleshooting.md#exit-2-the-configuration-was-refused) has the rest.

## Attach your KISS host

KISS is on port 8105, as for any other mode ([06-connect-your-software.md](06-connect-your-software.md#kiss-over-tcp)). Three things are different here.

**Your host gives the station its callsign.** Until it does, the station listens and passes on what it hears, but sends nothing. There are two ways:

- KISS SETHW (command 6) with the callsign as ASCII text, such as `G4ABC-1`.
- A UI frame direct to `PDNID`, with no digipeaters and the callsign as its text. The station keeps that frame and never transmits it.

The journal then says `modem 0: SETHW -> transmitting as G4ABC-1` after SETHW, or `ofdm-fm: transmitting as G4ABC-1` after the `PDNID` frame. The station does not remember it: after a restart the host has to give it again. The same callsign again is fine; a different one is refused until the service restarts.

A frame sent before then is dropped, and the host gets a UI frame back from `PDNID` saying what to do (at most once a minute):

```
tx[0] DROPPED G4ABC-1>M0XYZ-1 31 bytes: no callsign set, not sent
```

```
PDNID>G4ABC-1: no transmitter callsign: send SETHW or a UI frame to PDNID
```

**The station runs the channel itself.** TXDELAY, persistence, slot time and TXTAIL are ignored. The journal says so once for each (`ofdm-fm: txdelay ignored, set by the modem`), which is expected. The station also sends its own identification, in the burst and now and then in Morse, so your host does not need to.

**A frame can take several seconds.** The first frames to a new station go at the slowest rate, after an identification, and can take 10 to 20 seconds to arrive. Once the two stations have heard each other, a few seconds is normal. These timers are starting values from one tested LinBPQ pair, not tuned. A first connection may time out and retry once or twice before the stations have learned each other:

| Setting | Start with | Why |
|---|---|---|
| T1 (FRACK) | 15 s | covers a burst and its reply once the link is up |
| T2 (RESPTIME) | 1 s | answer promptly, inside the reply turn |
| Window (MAXFRAME) | 4 | up to four frames can share a burst |
| Frame size (PACLEN) | 236 to 256 | every frame always fits one burst |
| Retries | 10 | a first contact may need a few |

If your host supports KISS ACKMODE, turn it on. The acknowledgement comes back when the burst carrying the frame has gone, so the host's T1 starts at the right moment.

### LinBPQ

A `PORT` block that worked between two stations:

```
PORT
 PORTNUM=1
 ID=OFDM-FM
 TYPE=ASYNC
 PROTOCOL=KISS
 IPADDR=127.0.0.1
 TCPPORT=8105
 CHANNEL=A
 KISSOPTIONS=ACKMODE
 UNPROTO=PDNID
 FRACK=15000
 RESPTIME=1000
 MAXFRAME=4
 PACLEN=236
 RETRIES=10
ENDPORT
```

LinBPQ gives the callsign through its beacon: `UNPROTO=PDNID` sends the beacon to `PDNID`, and the beacon text is the callsign. Put these at the top of `bpq32.cfg`, with your own call:

```
BTINTERVAL=1
BTEXT:
G4ABC-1
***
```

The beacon goes every minute, so the station has its callsign within a minute or two of either program starting, and gets it back after a restart. The beacon itself is never transmitted.

### Other KISS hosts

Send SETHW or the `PDNID` frame once you are connected, and again whenever you reconnect, then set the timers above. With Linux kernel AX.25 (not yet tried with this mode), attach the KISS port through a pseudo-terminal, for example with `socat`, send the callsign with `beacon -s -d PDNID ax0 G4ABC-1`, and set the timers under `/proc/sys/net/ax25/ax0/`.

## A first test between two stations

Do this before you bring AX.25 into it. Stop the service at both ends, because `pdn-ofdm` needs the sound card to itself:

```sh
sudo systemctl stop pdn-soundmodem
```

At one end, listen. This end answers pings, and keys once or twice when a station first sends to it. Each end needs a `--call` of its own:

```sh
pdn-ofdm listen --device plughw:CARD=Device,DEV=0 --ptt cm108:/dev/hidraw0 --call M0XYZ-1 --occupied-bandwidth-khz 11
```

At the other, ping it:

```sh
pdn-ofdm ping --device plughw:CARD=Device,DEV=0 --ptt cm108:/dev/hidraw0 --call G4ABC-1 --to M0XYZ-1 --count 3 --occupied-bandwidth-khz 11
```

```
Sent identification as G4ABC-1, 1.36 s on air
Sent 1 datagram to everyone for M0XYZ-1 at 0.25 kbit/s, 2.24 s on air
Found M0XYZ-1
ping 2 of 3: 32 bytes, 8.03 s round trip, out 26.1 kbit/s, back 7.4 kbit/s
ping 3 of 3: 32 bytes, 1.50 s round trip, out 33.5 kbit/s, back 7.4 kbit/s
3 sent, 2 answered, 7.4 kbit/s both ways
```

The first ping can take 20 to 30 seconds, or be lost, while both stations identify and learn each other. After that each takes a second or two. The rates are what the station chose each way; "both ways" is the lower of the two. Ctrl-C stops either end and releases PTT.

When pings come back, start the service again at both ends, attach your KISS hosts and send each other a few UI frames, then try a connection.

## What to look at

**The station page** (`http://localhost:8107/` on the station itself; to reach it from elsewhere see [who can reach these ports](06-connect-your-software.md#who-can-reach-these-ports)) has an OFDM-FM panel under the spectrum. It shows the station's callsign, or `listening, no callsign` in amber until the host has given one. Below that is one line per station it has heard: the rate out and back, how many bytes one burst can carry, and where that came from (`report` from the other end, its own `estimate`, or `first contact`) with its age. A count of each ignored KISS setting is there too.

**The journal** has a line for each frame (`tx[0]`, `rx[0]`) and a line each time a rate changes:

```
ofdm-fm: heard M0XYZ-1 identify
ofdm-fm: M0XYZ-1 33.5 kbit/s out, 6.8 back, 46379 bytes a burst (report, 0 s old)
rx[0] ofdm-fm M0XYZ-1>G4ABC-1 252 bytes  crc ok
```

Lines worth knowing:

| Line | What it means |
|---|---|
| `ofdm-fm: M0XYZ-1 heard a burst from us and could not decode it` | The other end heard you and could not read the burst. Now and then is normal. Often means your transmit level, deviation or path. |
| `ofdm-fm: M0XYZ-1 gone` | Nothing heard from it for ten minutes. |
| `ofdm-fm: station number clash, moving to another number` | Two stations picked the same short number on air. It sorts itself out. |
| `ofdm-fm: refused callsign "..."` | A `PDNID` frame carried a callsign that is not valid, or a second, different one. |
| `modem 0: SETHW ignored - refused ...` | The same, for a callsign sent by SETHW. |
| `cannot write the identification time to /nonexistent/...` | Harmless in this release ([#1105](https://github.com/packet-net/pdn-soundmodem/issues/1105)). |

## What to send back

Everything helps, including a test that did not work. Please send:

- **When and where:** the date and UTC time of each test, both stations' locations, the frequency and channel spacing, and the power.
- **The kit:** radio, interface, how it is wired (data port or mic and speaker) and the machine.
- **The journal** for the test, from both stations: `journalctl --utc -u pdn-soundmodem --since "2026-12-22 19:00" --until "2026-12-22 20:00" > journal.txt` (with `--utc` the times are UTC).
- **pdn-ofdm runs**, with a log and a run log from both ends. Add `--log ping.txt --runlog ping.jsonl` to the command. The run log is one line for every burst, and is what we analyse.
- **Recordings**, if you can spare the space: `--record rx.wav` writes what the modem heard, 48 kHz mono, about 6 MB a minute.
- **The version line** that starts the journal and each `pdn-ofdm` run.

## Known limits

- Point to point: it works best between two stations.
- A frame for everyone (a UI frame with no digipeater) goes at the slowest rate, so beacons and UI traffic are slow. Connected traffic to one station gets the fast rates.
- This is a trial. Rates, timings and journal wording may change between releases.

## Related

- [05-modes.md](05-modes.md#ardop-pocsag-and-ofdm-fm) has the mode's place among the others.
- [reference/ports-and-endpoints.md](reference/ports-and-endpoints.md#sethw-on-ms110d) has SETHW and ACKMODE in full.
- [reference/config.md](reference/config.md#modems) lists every key of a `modems` entry.
- `pdn-ofdm --help` lists every option of the tool.
