# pdn-ofdm

A small command-line tool that drives the adaptive OFDM-FM modem directly: one sound device, one PTT, one channel. No KISS, no daemon, no config file. The raw commands carry no AX.25; `answer` and `call` run packet.net's AX.25 stack over it, in the same process. It is for bench and field trials: listen, send a datagram, and time a ping to another station running the same tool.

```
pdn-ofdm listen --device SPEC [--ptt SPEC] --call CALL [--txdelay MS] [--level DB] [--occupied-bandwidth-khz KHZ] [--detail] [--live] [--log FILE] [--record FILE.wav] [--runlog FILE]
pdn-ofdm send   --device SPEC  --ptt SPEC  --call CALL --to ADDRESS [...] TEXT...
pdn-ofdm ping   --device SPEC  --ptt SPEC  --call CALL --to ADDRESS [--count N] [--size BYTES] [...]
pdn-ofdm traffic --device SPEC --ptt SPEC --call CALL --to ADDRESS [--duration SECONDS] [--size BYTES] [...]
pdn-ofdm answer --device SPEC  --ptt SPEC  --call CALL [--once] [...]
pdn-ofdm call   --device SPEC  --ptt SPEC  --call CALL --to CALLSIGN [--get BYTES] [...]
pdn-ofdm tone   --device SPEC  --ptt SPEC  --call CALL (--channel 12.5|25 | --deviation KHZ) [--seconds N] [--level DB] [--carrier SPEC] [--log FILE]
pdn-ofdm formats [--size BYTES]
pdn-ofdm --version
```

`--device` and `--ptt` are the daemon's own: an ALSA name or `pipe:IN,OUT[,RATE]`, and `serial:DEVICE[:rts|:dtr]` or `cm108:HIDRAW[:GPIO]`. `--call` is this station's callsign and the link address it sends from and answers to; `--to` is the other station's link address. Both are typed as written and upper-cased.

## Installing

`pdn-ofdm` comes from the packet-net apt repository, for amd64 and arm64 on Debian 11 (bullseye), Ubuntu 22.04 or newer, and 64-bit Raspberry Pi OS. Add the repository once:

```sh
curl -fsSL https://packet-net.github.io/apt/pubkey.asc | sudo gpg --dearmor -o /usr/share/keyrings/packet-net.gpg
echo "deb [signed-by=/usr/share/keyrings/packet-net.gpg] https://packet-net.github.io/apt ./" | sudo tee /etc/apt/sources.list.d/packet-net.list
sudo apt update
sudo apt install pdn-ofdm
```

The package is self-contained: it carries its own .NET runtime, so there is no runtime to install. It puts the program in `/usr/lib/pdn-ofdm/` and `/usr/bin/pdn-ofdm` is a symlink into it. There is no service, no config file and no system user; the tool is run by hand.

To update it with everything else:

```sh
sudo apt update && sudo apt upgrade
```

or this package alone:

```sh
sudo apt install --only-upgrade pdn-ofdm
```

`pdn-ofdm --version` prints the tool version and the modem library it was built with, and so does the first line of every run. `/usr/lib/pdn-ofdm/BUILD.txt` names the source commit and the library version as well.

### Permissions

The user that runs `pdn-ofdm` needs the `audio` group for the sound card and a CM108 or AIOC PTT, and the `dialout` group for a serial PTT. `id` shows the groups you are in. To add them:

```sh
sudo usermod -aG audio,dialout $USER
```

Then log out and in. The package installs a udev rule that gives the `audio` group the hidraw device of a C-Media CM108 family interface or an AIOC. Another make of interface needs [a rule of its own](https://github.com/packet-net/pdn-soundmodem/blob/main/docs/02-first-station.md#choose-the-ptt-line).

## Commands

- `listen` prints the modem's trace and every datagram received. With `--ptt` it answers pings, and tells a station sending to its callsign where it is, so that `send` and `traffic` to it get faster than the first-contact rate. Give each station a `--call` of its own: two with the same one answer together and collide. Without `--ptt` the station is receive-only and cannot key.
  `pdn-ofdm listen --device plughw:CARD=Device,DEV=0 --ptt cm108:/dev/hidraw0 --call M0XYZ-1`
- `send` sends the text as one datagram, says whether it was transmitted or dropped, and exits. A text too big for one datagram is refused.
  `pdn-ofdm send --device plughw:CARD=Device,DEV=0 --ptt cm108:/dev/hidraw0 --call G4ABC-1 --to M0XYZ-1 hello`
- `ping` sends `--count` datagrams (default 5) of `--size` bytes (default 32), one at a time, each asking for a report. For each it prints the round trip, from handing the datagram to the modem to the echo arriving, and the rate in each direction. The first ping from cold includes both stations identifying. The summary gives the rate the link supports both ways: the lower of the two. An echo not back in 60 s is counted as no answer.
  `pdn-ofdm ping --device plughw:CARD=Device,DEV=0 --ptt cm108:/dev/hidraw0 --call G4ABC-1 --to M0XYZ-1 --count 10`
- `traffic` sends datagrams to `--to` back to back for `--duration` seconds (default 300), each `--size` bytes (default: the largest datagram the station takes for the address when the run starts), as fast as the station will take them: the next is queued when the previous is transmitted or dropped. The far end can run `traffic` at the same time towards us (two-way) or `listen` (one-way). Received traffic datagrams are counted per sender: received, lost by sequence gap, duplicates, bytes and throughput. At the end, and on Ctrl-C after the PTT is released, it prints the sent summary and one receive summary per sender, with throughput each way in kbit/s and the station's bursts decoded and failed. `listen` prints the receive summary when it stops. The datagram layout is under "The traffic datagram".
  `pdn-ofdm traffic --device plughw:CARD=Device,DEV=0 --ptt cm108:/dev/hidraw0 --call G4ABC-1 --to M0XYZ-1 --duration 60`
- `tone` sets the transmit deviation by carrier null. It sends the callsign in Morse (unless one has gone from this callsign and device in the last 15 minutes), then one steady tone for `--seconds` seconds (default 60, 1 to 60; a radio whose time-out timer is shorter ends the tone early: run it again). Watch the carrier on an SDR waterfall or through a narrow CW filter, and raise the radio or sound card level from low until the carrier first vanishes: the modem's bursts then peak at 2.5 kHz deviation (`--channel 12.5`), 5.0 kHz (`--channel 25`) or what `--deviation` asks for. The tone's frequency is worked out for you: it peaks at 0.8 of full scale, the bursts at 0.95, and `--level` scales the tone, the bursts and the Morse alike. It does not listen before transmitting unless `--carrier` gives it the radio's carrier indication. A radio reports nothing until its first carrier change, so a channel already busy when the command starts may not be noticed. This assumes flat transmit audio: with pre-emphasis, a null at one tone does not calibrate the higher frequencies, so use the radio's data port or treat the result as approximate. A low `--deviation` gives a low tone, which many radios filter. At a terminal, the arrows change the level while the tone plays: Up and Down 1 dB, Left and Right 0.1 dB. This is where the transmit level is set: the level you end on is saved for that sound card, and every later command that transmits uses it, as does the `pdn-soundmodem` service on an OFDM-FM station. `--level` on a command scales what it sends on top and is not saved. The service's station page moves the card's part of the saved level; a `playbackDb` in its config wins over it. If the saved level can no longer be used (a different card, or its mixer has changed), the tool will not transmit until `tone`, run at a terminal, has set it again. The level is kept in `/var/lib/pdn-levels` for every user in group `audio`; a user outside that group keeps their own, which the service does not see.
  `pdn-ofdm tone --device plughw:CARD=Device,DEV=0 --ptt cm108:/dev/hidraw0 --call G4ABC-1 --channel 12.5`
- `formats` prints every standard format in ladder order, slowest first, with its low edge and top in kHz, rate and the airtime a datagram of `--size` bytes (default 32) takes, and how many formats fit a 2 kHz and a 3 kHz band and the widest top among them. It opens no device and keys nothing.
  `pdn-ofdm formats --size 64`

`--format N` sends the datagram in standard format N whatever the link knows, for a one-way rate ladder; a number outside 0 to 2047 is refused, and a format wider than `--occupied-bandwidth-khz` is refused with the modem's one-line reason and exit code 1.

`--level DB` scales everything the tool sends by DB relative to the modem's own level. The renderer puts a burst at -12.8 dBFS rms (6 dB above that for the most robust formats) and holds its peak at 0.95 of full scale, so the peak has +0.4 dB before full scale and that is the most the option takes; negative values down to -30 dB reduce it, and anything outside that range is refused. The Morse identification follows the level and peaks at 0.8 of full scale before it, 1.5 dB under the most the bursts can reach. The start-up lines print the level that is in force.

`--occupied-bandwidth-khz KHZ` caps the 99 percent power bandwidth of the station's radio signal, as ITU Radio Regulations 1.153 defines it. It is an emission limit, not a channel spacing: a 12.5 kHz channel normally carries an 11 kHz emission (11K0) and a 25 kHz channel a 16 kHz one (16K0), so set 11 or 16, not the spacing. The station holds every burst to the cap, chooses only bands that fit, judges every format at the drive the cap leaves it, tells its neighbours the per-band limits, so they recommend formats it will use, and holds the Morse identification to the cap too. There is no cap by default, as before. Until a neighbour's calibration measures the transmitter, the cap's limits assume the library's documented 5.85 kHz peak deviation at full scale and the trace says the cap is unverified; when a calibration arrives the station works the limits out again from measured kHz, re-announces them, and the trace says what the figure is.

`--carrier tait:DEVICE` takes the radio's own carrier indication from a Tait's control port (28800 baud, carrier detect only): it asks the radio to report carrier changes and sends nothing else. The `Carrier detect:` line, at start and when the modem reports a change, says what the station goes by: `radio (Tait)`, `hiss` with the audio band it listens to, or `none, decoding only`, where it knows of another station only by decoding it. After it, `(radio: no report yet)` is normal on a quiet channel, as the radio reports only when a carrier comes or goes; `(radio lost)` and `(radio: no link)` mean check the cable and port. The modem does not report every loss of a hiss band below 10 kHz, so that line can be out of date. `--detail` raises the trace to detail level. `--live` (`listen`, `ping`, `traffic`, `answer` and `call`, at a terminal) shows a status display in place of the scrolling log, which `--log` still records in full: the state in green, amber or red, TX and RX, the carrier detect in use, the receive level, five minutes of rates with `x` for a burst not decoded, and the last few events; `Can hear` is the rate the other station has been told it can send at. `--log FILE` appends every line to a file. `--runlog FILE` appends an append-only JSON Lines record for every burst or attempt and every occupancy report; `docs/dev/ofdm-fm-runlog.md` lists the fields. `--record FILE.wav` writes the received audio, 48 kHz mono. Ctrl-C or SIGTERM stops cleanly (a call sends its disconnect first) and releases the PTT; a second Ctrl-C stops at once. On the first Ctrl-C, `send`, `ping`, `listen`, `traffic` and `tone` release the PTT before printing anything; `call` and `answer` still send their disconnect first. A hang-up (SIGHUP, such as a dropped ssh session) or Ctrl-Z releases the PTT at once and stops. A key-up that lasts over 30 s (for a long `tone`, its length and 5 s), which only a stalled sound card or pipe can cause, releases the PTT and ends the run.

- `answer` accepts AX.25 connections to `--call`. It sends a one-line banner, echoes each line, sends `n` bytes of a printable pattern on `SEND n`, reports its frame counts on `STATS` and disconnects on `BYE`. With `--once` it releases everything and exits 0 after the first session has ended, however it ended.
- `call` connects to a callsign and is interactive: each line typed is sent and printed as `> text` when it goes, and each line received is printed. The end of the input (Ctrl-D, or the end of a file) disconnects once every line has been acknowledged. With `--get BYTES` it asks for that many bytes, times them from the request to the last byte, prints the throughput and how many frames the other side sent again, and disconnects.
  The link is modulo 128 (SABME; the stack falls back for a peer that cannot), 256 bytes a frame. Its window and acknowledgement timer follow what the modem says about the link: one frame and 30 s until the peer is located and a rate is known each way, then the frames one burst's room carries (at most 32) and a timer covering the modem's upper reply wait for the burst that just went, a full reply burst at the rate back, our decode of it and the channel wait until the link layer can suspend T1 on the busy signal (story 2.4). The reply wait assumes the peer's stack acknowledges within about 1 s (packet.net's T2); a longer T2, such as the Linux kernel AX.25's 3 s, waits for story 2.2's measured turn-round. Delay 1 s, idle poll 120 s, 10 retries. `--get` also prints the modem's rate each way.

## Receive level

The receive level sets itself. At start the station is given no audio for the first few seconds, up to about 20, while the level is set. Start with the squelch open and the channel clear: the tool listens to the receiver's hiss and sets the sound card's capture control so the hiss is at -24 dBFS, give or take 3 dB. After that it only turns the level down if the audio clips, by 3 dB at most. A carrier that lasts the whole of the listening can be taken for hiss. `tone` receives nothing and sets nothing, and neither does a `pipe:` device.

To set the radio's volume, run `pdn-ofdm listen --live` on a clear channel with the squelch open, and turn the volume until the `RX level` bar ends between its two marks and the word is `good`. The bar runs from -60 to 0 dBFS, the marks are at -27 and -21, and it shows the last reading, `held`, while a signal is on the channel or the station sends. The start sets the capture control first, so the bar is only outside the marks when the card had not enough range or the volume has been changed since.

`pdn-ofdm` sets the level on every run, replacing anything set with `alsamixer`, and the card stays at the new level afterwards. The daemon's `ofdm-fm` station does the same unless a level is set in its config or on the station page.

| Line | Meaning |
| --- | --- |
| `Receive level set: capture 14 dB (hiss at -24 dBFS)` | Set. |
| `Receive level good: capture 14 dB (hiss at -23 dBFS)` | It was already right. |
| `No receiver noise heard: open the squelch, or check the audio lead` | Nothing to set from. The level is as it was. Fix either and run it again. |
| `Receive level not set: the audio is not steady noise` or `the channel is not idle` | Something else was on the air or in the lead. The level is as it was. Run it again on a clear channel. |
| `Receive level: hiss is too quiet at -54 dBFS, more than capture can make up; left at 8 dB` | Turn up the radio's receive audio, or check the channel is clear. |
| `Receive level: hiss is too quiet at -32 dBFS with capture at its maximum, 23 dB` | Turn up the radio's receive audio. `too loud` and `minimum`: turn it down. |
| `Receive level: hiss is still too quiet at -34 dBFS, capture left at 0 dB` | The card did not act on the changes. Check it with `alsamixer`. |
| `Receive level: hiss is too loud at -12 dBFS and there is no capture control to set` | Set the level at the radio. |
| `Receive level: hiss is too quiet at -40 dBFS and the capture control would not move` | The card refused the change. |
| `Receive audio clipping: capture turned down to 11 dB` | A strong signal clipped. |
| `Receive audio still clipping: restart to set the level again` | Already turned down as far as allowed. Run it again on a clear channel; if it still clips, turn down the radio's receive audio. |
| `Receive audio clipping: turn the radio's receive audio down` | The card's control cannot take a small enough step, or has none left. |
| `Receive audio clipping: turn the radio's volume down` | There is no capture control to turn. |
| `Receive level low (hiss at -41 dBFS): turn the radio's volume up` | The hiss has been outside the window for 5 s. `high` and `down` likewise. |
| `Receive level good (hiss at -23 dBFS)` | It is back in the window. |

## Output

The OFDM-FM host adds no silence of its own before a burst: the renderer already begins every burst with 88 ms of it, more than the bench radios needed. `--txdelay MS` asks for that much silence before the burst's own lead-in, for a bench run that wants it; the protocol holds it to 300 ms so a peer can find the start of the transmission during its reserved reply turn, and a higher value is capped to that and reported once.

Every command's first line names the tool and the modem library, as `pdn-ofdm <version>, M0LTE.OfdmFm <version>`; `--help` ends with the same line, and `--version` prints it on its own. Every other line starts with UTC time, then the modem's own words. This is a simulated run from two cold stations, so the clock starts at zero:

```
00:00:05.80  Sent identification as G4ABC-1, 1.36 s on air
00:00:13.25  Identified in Morse as G4ABC-1
00:00:13.39  Sent 1 datagram to everyone for M0XYZ-1 at 0.25 kbit/s, 2.24 s on air
00:00:24.98  Heard M0XYZ-1: 1 datagram, signal 87 dB
00:00:24.98  ping 1 of 5: 32 bytes, 24.98 s round trip, out 70.4 kbit/s, back not known yet
00:00:27.90  ping 2 of 5: 32 bytes, 2.92 s round trip, out 70.4 kbit/s, back 70.4 kbit/s
00:00:35.86  5 sent, 5 answered, 70.4 kbit/s both ways
```

The first ping includes both stations identifying; the rest take what the radio takes.

Every run also says how busy the channel was: a line at each whole minute the station has run, and one at the end for the whole run. Each splits the time into busy, this station's own transmissions, other stations' bursts that were read, and the rest (a signal that could not be read).

Every 10 s in `listen`, `ping` and `traffic` (not `call` or `answer`) there is one status line per known neighbour: what the station has learned of it, with the out and back rates in kbit/s and format numbers, the latest signal quality in dB, the key-up lead in ms (the neighbour's median measured lead), any hold the station reported on the rate (read from the Detail trace, so shown only with `--detail` or `--runlog`), and how many of its bursts were decoded and failed in the last 10 s. There is no option for the interval. A neighbour nothing has been heard from gets no line.

At exit it gives each sender's key-up leads, as its receiver saw them: the carrier's edge to the burst's first training symbol, with the middle and the range. A lead the station could not time (the carrier was already up when it started listening, or the edge was another station's) is counted as not measured. `--carrier` or an open receiver gives the edge; without either every burst is not measured.

The station identifies before it first transmits: its identification burst, then the data. There is no Morse tail; when an hour has passed since the last audible Morse, the callsign in Morse follows as a transmission of its own, never more than once an hour. The time of the in-band identification and of the last Morse is kept in `${XDG_STATE_HOME:-$HOME/.local/state}/pdn-ofdm/`, one file for each callsign and device, so that running the tool again within fifteen minutes does not identify again and within an hour does not send the Morse again.

## The echo

The ping is this tool's own convention, not part of the modem: a datagram under protocol byte `0xC1` whose payload is a kind byte (1 request, 2 reply), a two-byte sequence number and filler to the size asked for. A request also carries the sender's address after those three bytes, when the size has room, so a listener can name a station it has only heard a ping from; the listener's own lines use it, while the modem's trace lines keep the library's names. The listener answers a request by sending the same bytes back with kind 2. A tool that predates the address still answers, because it reads only the first three bytes.

## The traffic datagram

Traffic is this tool's own convention too, under protocol byte `0xC2`. A datagram's payload starts with a 16-byte fixed header: bytes 0 to 3 are the ASCII magic `PDNT`; bytes 4 to 7 are the sequence number as a 32-bit unsigned integer, most significant byte first, starting at 1 for each run; bytes 8 to 15 are the send time as UTC Unix milliseconds in a 64-bit unsigned integer, most significant byte first. The rest of the datagram is a printable ASCII pattern cycling through bytes 0x20 to 0x7E from the start of the payload after the header.

A received traffic datagram is counted against its sender's sequence numbers: received includes duplicates, lost counts gaps in the sequence numbers, duplicates counts a sequence seen before, and bytes counts the whole payload. The summary lines are:

```
Traffic sent to M0XYZ-1: 12 sent, 12 transmitted, 0 dropped, 3.2 kbit/s out
Traffic from M0XYZ-1: 11 received, 1 lost, 0 duplicates, 1408 bytes, 2.9 kbit/s in, 11 bursts decoded, 0 failed
```

Throughput is payload over the run's elapsed time from the handover of the first datagram (or from the start of `listen`) to the end of the command, not including shutdown. In `listen` only the received lines are printed, one per sender that sent traffic.

## Building from source

On Debian 13 arm64, `dotnet publish tools/Packet.SoundModem.OfdmFmTool -c Release -r linux-arm64 --self-contained` gives a `pdn-ofdm` binary to copy over. The package is built from this tree by `packaging/build-ofdm-deb.sh <version> [amd64|arm64]`, which is what the release workflow runs.
