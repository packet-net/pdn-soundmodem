# Ports and endpoints

Every TCP listener pdn-soundmodem opens, what each one speaks, and what the journal says about it. The listeners are started in `src/Packet.SoundModem.Daemon/Program.cs`; the config keys they read are in the [configuration reference](config.md), and the flags in the [command-line reference](command-line.md).

## Every listener

| Listener | What it carries | Default port | Set by | Protocol |
|---|---|---|---|---|
| Shared KISS port | every packet modem, addressed by sub-channel | `8105` | `kissPort`, `--kiss` | KISS over TCP |
| Per-modem KISS port | one modem, presented as sub-channel 0 | none | `modems[].port` on a packet modem | KISS over TCP |
| Polyglot KISS port | several overlaid modems, presented as sub-channel 0 | none | `polyglot[].port` | KISS over TCP |
| ARDOP command port | the ardopcf host interface | `8515` | `modems[].port` on an `ardop` entry, `ardop.port`, `--ardop` | CR-terminated ASCII |
| ARDOP data port | the ardopcf data socket | command port + 1 | always the next port up | length-prefixed blocks |
| Paging port | POCSAG pages in, pages heard out | `8106` | `paging.port`, `--paging PORT[:BAUD]` | one text line per command |
| Page port | the station page, its WebSocket, the channel audio stream, the receive window, survey captures, `/metrics`, `/api` | `8107` | `waterfall.port`, `--waterfall` | HTTP and WebSocket |
| Monitor site | the picker, one page per receiver, `/uplink`, and with an `api.key` the settings page at `/config` | none; must be stated | `waterfall.port` with a `monitor` section | HTTP and WebSocket |

Every listener binds to the top-level `bind` (`--bind`), which is `127.0.0.1` by default. `"*"` or `"0.0.0.0"` binds every interface. A `bind` that is not an IP address stops the modem with exit 2. There is no per-listener bind; the `waterfall` section has no `bind` key.

Two services asking for the same TCP port is refused at start-up with both settings named, and the ARDOP data port counts as a claim on command port + 1. The one gap is a top-level `ardop` section, which takes `kissPort` out of the check (see [`ardop`](config.md#ardop)); a clash there fails when the KISS listener binds.

A `--two-tone` or `--tone` run opens no listener at all. A station with only an `ardop` modem opens no KISS port. A monitor opens only the page port.

Beyond loopback the journal warns at start-up, because none of these listeners has any authentication except the API's key and the uplink's token:

```
kiss: WARNING - listening beyond loopback, no authentication: anyone who can reach these ports can transmit on your licence
waterfall: WARNING - listening beyond loopback, no authentication: anyone who can reach this port can key your transmitter
```

The page line shown is the operator page's. A `public` page ends `anything that can reach this port can watch this station.` instead, and with `enableAudioControls` a sentence saying the mixer is open with no key is appended.

Each listener says where it is when it starts:

```
kiss tcp: 127.0.0.1:8105 (all modems, by sub-channel nibble)
kiss tcp: 127.0.0.1:8110 (modem 1 bpsk300 only, as nibble 0)
ardop host tcp: 127.0.0.1:8515 (data 8516, modem 2, ARQBW 500MAX, centre 950 Hz, busy watch 661-1239 Hz)
paging tcp: 127.0.0.1:8106 (pocsag1200, DAPNET/POCSAG-compatible)
waterfall: http://127.0.0.1:8107/
metrics: http://127.0.0.1:8107/metrics (prometheus) and http://127.0.0.1:8107/metrics/frames (one point per frame, influx line protocol). No authentication.
api: configuration page at http://127.0.0.1:8107/config and http://127.0.0.1:8107/api/config (key required). POST replaces it for one run; add ?persist=true to write /etc/pdn-soundmodem/soundmodem.json.
```

## KISS over TCP

The framing is standard KISS: `FEND` (`0xC0`) delimited frames with `FESC` transparency, a command nibble and a port nibble in the first byte. The port nibble is the sub-channel.

### Addressing

| Port | Received frames | Frames from the host |
|---|---|---|
| Shared (`kissPort`) | every modem's frames, each under its own sub-channel | transmitted on the modem the sub-channel names |
| Per-modem (`modems[].port`) | that modem's frames only, relabelled sub-channel 0 | transmitted on that modem whatever sub-channel the host wrote |
| Polyglot (`polyglot[].port`) | its modems' frames, relabelled sub-channel 0, a burst two of them decode delivered once | transmitted on the modem the frame's next hop was last heard on, or the `default` |

All three kinds run at once on one channel, and any number of hosts may attach to any port; every host on a port receives every frame that port publishes. A frame for a sub-channel with no modem is refused and journalled as `tx[N] DROPPED ...: no modem on sub-channel N`, at most once a minute per reason, with the number held back appended to the next line as `(and N more like it in the last minute)`. On a station that receives only, every frame from a host is refused the same way, with the reason, and the journal says so once at start-up. An `ardop` modem entry's `port` is never a KISS port.

A host that stops reading is dropped once more than 1 MiB of frames is queued for it unread, with that reason on its disconnect line.

### Commands

| Command | Name | Direction | What the modem does |
|---|---|---|---|
| `0` | data | both | from a host: queued for transmission on the addressed modem; to hosts: every frame a modem decodes and passes on |
| `1` | TXDELAY | host to modem | one byte, times 10 ms; applied to the channel at once |
| `2` | P | host to modem | one byte, persistence 0 to 255; applied at once |
| `3` | SLOTTIME | host to modem | one byte, times 10 ms; applied at once |
| `4` | TXTAIL | host to modem | one byte, times 10 ms; applied at once |
| `5` | full duplex | host to modem | accepted, changes nothing; the channel is half duplex |
| `6` | SETHW | both | modem-specific: the waveform on `ms110d-*`, the callsign on `ofdm-fm`, see [SETHW on ms110d](#sethw-on-ms110d) |
| `7` | RX quality | modem to host | one JSON frame after each data frame, only with `--quality-frames` |
| `12` | ACKMODE data | both | data with a two-byte id that comes back once the frame has been transmitted, see [ACKMODE](#ackmode) |
| any other | | | ignored |

A known command with too short a payload is ignored the same way: TXDELAY, P, SLOTTIME, TXTAIL or SETHW with no byte, ACKMODE with fewer than two.

TXDELAY, P, SLOTTIME and TXTAIL set the channel's CSMA parameters, which every modem in the process shares, so a value sent by any host on any port applies to all of them. The values live in memory: a restart returns to the configured `txDelay` and the channel's defaults.

On an `ofdm-fm` port the station decides its own channel access, so TXDELAY, P, SLOTTIME and TXTAIL are ignored there rather than changing the channel. The first time each is sent the journal says so once, and every later one is counted; the count is on the station page.

```
ofdm-fm: txdelay ignored, set by the modem
```

### SETHW on ms110d

On a port whose modem is `ms110d-*`, a SETHW frame switches the transmit waveform from the next burst on. Receive is unchanged; the demodulator reads every Phase A waveform whatever the transmit setting.

| Payload byte | Meaning |
|---|---|
| `0` | waveform number: 0 to 8 or 13 |
| `1` (optional) | interleaver: `0` short, `1` long; absent keeps the current one |

An applied SETHW is echoed back to the sending host as a SETHW frame with the same payload, under the port's own sub-channel (0 on a per-modem or polyglot port). On a polyglot port SETHW acts on its `default` modem. A refused one is journalled and nothing is sent back, because KISS has no error channel. The setting is not written anywhere; a restart returns to the configured `mode`. On any other mode's port SETHW is journalled as ignored. An empty SETHW is ignored silently.

On an `ofdm-fm` port SETHW is how a KISS host gives the station its callsign, as ASCII text in the payload: `M0LTE`, or `M0LTE-1` if it transmits as an SSID. The same callsign again is accepted and a different one refused, as the host interface requires. A station with no callsign listens and never transmits. A host that cannot send SETHW may send a UI frame to `PDNID` with the callsign as its information field instead; the frame is consumed and never transmitted. Until a host gives a callsign, a frame it sends gets one UI frame back, at most once a minute per client: `no transmitter callsign: send SETHW or a UI frame to PDNID`.

```
modem 3: SETHW -> ms110d-wn2, short interleaver
modem 3: SETHW ignored - interleaver byte 2 is not 0 (short) or 1 (long)
modem 0: SETHW ignored - the modem on port 0 has no hardware settings
```

### ACKMODE

An ACKMODE frame's payload is `id_lo id_hi data...`. The data is transmitted as a data frame would be, and once its audio has been handed to the sound card (at most one card buffer, 120 ms, before it has finished playing; the keyup is still holding the channel) the two id bytes come back to the host that sent them, alone, in a command `12` frame under the port's own sub-channel (0 on a per-modem or polyglot port). An id with no data is acknowledged at once. A frame the channel refuses gets no acknowledgement; the journal carries the `DROPPED` line.

On a modem with [`maxBurstSeconds`](config.md#modems) set, frames sent together share one burst. Each is still acknowledged on its own, but the acknowledgements for one burst all arrive together, once the whole burst has been handed to the card, which can be up to `maxBurstSeconds` after the first frame starts. A host that wants its frames packed should write a burst's worth at a time; the modem waits `burstGatherSeconds` after the first for the rest to arrive. Packing is for runs of UI frames such as pdn-mailcast's. Don't put connected-mode (AX.25 I-frame) traffic on a packing port: its timers expect each frame to go out and be answered on its own.

### Quality frames

With `--quality-frames` on the command line (there is no config key), every data frame delivered to a port is followed by a command `7` frame on the same sub-channel carrying UTF-8 JSON. Keys are present only when the modem measured them. A frame the station decoded and held back from hosts gets no quality frame.

```
{"mode":"qpsk2400-il2pc","len":56,"corrected":2,"crc":true,"offsetHz":-5,"snrDb":12.3,"emphasisDb":3}
```

| Key | Type | Meaning |
|---|---|---|
| `mode` | string | the catalogue mode that decoded the frame |
| `len` | integer | frame bytes |
| `corrected` | integer | bytes the FEC repaired |
| `crc` | boolean | whether the frame's own check sequence verified |
| `offsetHz` | integer | measured carrier offset from the modem's centre |
| `snrDb` | number, one decimal | signal to noise as the modem measures it |
| `emphasisDb` | number | pre-emphasis the modem detected, on diversity banks |

The start-up line when it is on is `rx-quality frames: on (KISS command 0x07, JSON payload)`.

### Journal

Every attach and every loss is one line naming the port, the host, the number of hosts left on that port afterwards, and which modems the port reaches. A loss that was not a clean close carries its reason.

```
kiss[8105] 192.168.1.50:54312 connected - 2 clients (all modems)
kiss[8110] 127.0.0.1:40000 disconnected - 0 clients (modem 1 only)
kiss[8105] 192.168.1.50:54312 disconnected: the host stopped reading (over 1 MiB of frames queued unread) - 1 client (all modems)
kiss[8105] accept failed: Too many open files - listening continues
```

## ARDOP host interface

An `ardop` modem entry, the top-level `ardop` section or `--ardop PORT` starts an ARDOP 1 virtual TNC from the M0LTE.Ardop package with ardopcf's TCP host interface on two ports: commands on `port` and data on `port + 1`, `8515` and `8516` by default. Configuring an `ardop` modem entry and the top-level section or flag together stops the modem with exit 2; `--ardop` wins over `ardop.port`.

| Socket | Carries |
|---|---|
| Command, `port` | CR-terminated ASCII commands from the host, replies, and asynchronous notifications from the TNC |
| Data, `port + 1` | blocks of a 2-byte big-endian length followed by the payload; TNC-to-host payloads start with a 3-character type tag (`ARQ`, `FEC`, `ERR`, `IDF`) inside the length |

One host per socket, as in ardopcf: a new connection replaces the previous one. Pat, Winlink Express, ARIM, gARIM and hamChat connect unmodified; point them at the command port. `PROTOCOLMODE` `ARQ`, `FEC` and `RXO` are all served. The command set is ardopcf's own, documented at <https://github.com/pflarue/ardop>; this page lists only where this TNC differs.

| Divergence from ardopcf | What happens here |
|---|---|
| busy detection | off unless the modem entry sets `"busyDetect": true`; unset, `BUSY TRUE`/`BUSY FALSE` is never sent and `BUSYBLOCK` has nothing to act on, exactly as before it existed |
| `BUSYDET` 1-10 | accepted and answered as ardopcf answers them, but not honoured: they parameterise the thresholds of ardopcf's rank-order spectral detector, and this station's detector is a band-limited energy meter over the ARDOP slot. `BUSYDET 0` disables detection exactly as ardopcf does, and `BUSY TRUE`/`BUSY FALSE` and `BUSYBLOCK` behave as ardopcf's |
| `CWID` | accepted and answered as ardopcf answers it; no CW identification is transmitted |
| `LOGLEVEL`, `CONSOLELOG`, `DEBUGLOG`, `CMDTRACE` | accepted and answered as ardopcf answers them; nothing changes, the modem's journal is its only log |
| `TXFRAME` | not implemented; answered `FAULT CMD TXFRAME not recoginized`, ardopcf's own spelling for an unknown command |
| `VERSION` | reports `pdn-soundmodem_` followed by the M0LTE.Ardop package version (`pdn-soundmodem_0.4.0` at this release), not the modem's own version |
| The channel | shared with the packet modems. The TNC's audio is moved from its native 1500 Hz to the entry's `frequency`, and to the channel rate when a 48 kHz mode has set it there. While an ARQ session is connected or connecting, packet frames are held in the queue and refused after 30 s |
| Receive-only station | the host ports are still served and every frame the demodulator recovers is listed, but no session can complete; the journal warns at start-up |

The host TNC lives in the M0LTE.Ardop package, at the version `Directory.Packages.props` pins (0.4.0 at this release); the divergences above are read from that package's source, not from this repository. The transcript conformance test in `tests/Packet.SoundModem.Tests/Ardop/ArdopHostLiveTests.cs` compares this TNC's replies with a live ardopcf command by command, excluding `VERSION`.

## POCSAG paging

The `paging` section or `--paging PORT[:BAUD]` opens a line-based service: UTF-8, one command per line, `\n` terminated with a trailing `\r` stripped, empty lines ignored. A line over 4096 characters gets `ERR line too long` and the connection is closed. Replies go to the client that sent the command; `HEARD` lines go to every client. A client that stops reading is dropped once 1 MiB of lines is queued for it.

| Line from the client | Reply |
|---|---|
| `PAGE <ric> <function> ALPHA <text>` | `OK <id>` or `ERR <reason>` |
| `PAGE <ric> <function> NUMERIC <text>` | `OK <id>` or `ERR <reason>` |
| `PAGE <ric> <function> TONE` | `OK <id>` or `ERR <reason>` |
| `PAGE <ric> <function> <other word> ...` | `ERR type must be ALPHA, NUMERIC or TONE` |
| a first word other than `PAGE` | `ERR unknown command (expected PAGE)` |

| Field | Rule |
|---|---|
| `PAGE`, `ALPHA`, `NUMERIC`, `TONE` | case-insensitive |
| `<ric>` | 0 to 2097151, or `ERR ric must be 0..2097151` |
| `<function>` | 0 to 3, or `ERR function must be 0..3` |
| `<text>` | everything after the type to the end of the line, at most 240 characters, or `ERR text too long (max 240 characters)`; ALPHA is 7-bit ASCII and NUMERIC the POCSAG numeric set, with the encoder's own message after `ERR` for anything outside them |
| fewer than four fields | `ERR usage: PAGE <ric> <function> ALPHA\|NUMERIC\|TONE [text]` |

`OK <id>` means the page is queued, not that it is on air; `<id>` counts up from 1 for the life of the process. A page the channel refuses at once, on a station with no transmitter, gets `ERR <reason>` instead. A page that was answered `OK` and then could not be sent has no client to tell and goes to the journal as `page[<id>] to <ric> DROPPED: <reason>`. Pages share the channel's CSMA and PTT with the packet modems; the spec preamble is stretched to cover a longer configured `txDelay`.

| Line to every client | When |
|---|---|
| `HEARD <ric> <function> ALPHA <text>` | a page decoded off air with function 1, 2 or 3 |
| `HEARD <ric> <function> NUMERIC <text>` | a page decoded off air with function 0 |
| `HEARD <ric> <function> TONE` | a page decoded off air with no content |

Control characters in decoded text are replaced with spaces so a page cannot fake a line break.

The encoder supports `512`, `1200` (the default, DAPNET's) and `2400` for `paging.baud`; nothing checks the number. It names the mode label `pocsag<baud>` in the start-up line. `paging.invertPolarity` inverts the transmitted baseband; the decoder detects polarity on its own.

## HTTP on the page port

The `waterfall` section (or `--waterfall PORT`) serves these routes on `waterfall.port`. Requests are matched on `GET`; there is no `HEAD` handling, and anything unmatched is a 404. No route on a station page carries CORS headers, and there is no `/robots.txt` on a station page.

### Routes

| Route | Serves |
|---|---|
| `/`, `/index.html` | the station page, with `Cache-Control: no-cache, must-revalidate` |
| `/links` | the same page, opening on the links pane alone |
| `/channel-audio` with a WebSocket upgrade | the local channel audio stream (see below); loopback only, no key |
| `GET`/`POST /rig-window` | the receive window (see below); loopback only, no key |
| any other path with a WebSocket upgrade | the live stream; the page itself opens `ws` |
| `/survey/<file>` | one survey capture from `survey.path`, `audio/wav` or `application/json`; only with a `survey` section |
| `/metrics`, `/metrics/frames` | see [Metrics](#metrics); only with a `metrics` section |
| `/config` | the [configuration page](../07-station-page.md#the-configuration-page); no key needed to load it, the page asks for one when `/api/config` does. Served whenever the station runs from a `--config` file and has a page |
| `/api/config`, `/api/config/schema`, `/api/config/plan`, `/api/config/discover`, `/api/config/history`, `/api/report`, `/api/proposals`, `/api/txtest`, `/api/txlease`, `/api/keepaudio`, `/api/mixer`, `/api/rig`, `/api/rig/tune` | see [The API](#the-api-under-api); without an `api.key`, `/api/config`, `/api/config/plan`, `/api/config/discover`, `/api/config/history`, `/api/report` and `/api/config/schema` are open, `/api/mixer` follows `enableAudioControls`, and the rest are 404 |

A capture name is served only when it is 1 to 128 characters of lower-case letters, digits, hyphens and dots, contains no `..`, ends in `.wav` or `.json`, and names a file inside the survey directory. Anything else is a 404.

### The WebSocket

The socket carries what the page draws: the station's configuration on connect, decoded frames and their history, link cards, host-port attachment, input level, the radio's status sentence, survey counts and captures, transmissions, and binary spectrum and audio blocks. The station sends `{"type":"ping"}` and drops a page that has said nothing for 60 s; the page answers `{"type":"pong"}`. The page also sends `{"type":"audio","on":true}` to start its audio and `{"type":"spectrum","on":false}` to stop its waterfall lines, each with `on` true or false, and on an operator's page `txtest`, which starts or stops the transmitter test.

A `txtest` from a browser is acted on only when the request's `Origin` header names the host, or the host and port, the request arrived on; a request with no `Origin` header (a script) is allowed. A refused one is journalled at most once a minute. A public page and a page relayed through a monitor carry no transmit control at all.

### The channel audio stream

`/channel-audio` is a second, separate WebSocket, for a program on the same machine rather than a browser. pdn-mailcast-receiver is the first one (see the one-receiver plan, packet-net/pdn-mailcast#75). It carries none of the page's own protocol above; it is nothing but the channel's receive audio, plus the one small identify message a connection can send it.

No config and no key: nothing changes for anyone who does not use it, and a connection to it needs none. Instead it is restricted by where it comes from:

- Refused unless the request's remote address is loopback (`127.0.0.1` or `::1`), whatever the station's own `bind` is.
- Refused if the request carries an `Origin` header at all. A browser sets `Origin` itself and page script cannot remove it, so a WebSocket upgrade with no `Origin` header is exactly the one request a browser can never produce; this closes the DNS-rebinding route a key alone would not (see issue #423).
- Refused if the request carries `X-Forwarded-For`, `Forwarded` or `X-Real-IP`. A reverse proxy on the same machine (see [the station page](../07-station-page.md)) makes everything it relays arrive from `127.0.0.1` with no `Origin`; a proxy that adds any of these headers, as the usual ones do, is refused. A proxy that adds none of them cannot be told from a local program, so do not point one at `/channel-audio`.

A refused upgrade gets a plain `403` with a one-line reason, and the journal says why (`channel-audio: refused ...`). An accepted connection is sent one text message first, before any audio, `{"type":"hello","rateHz":N,"dialHz":N}`: the channel's own sample rate (mono float32 at the channel's DSP rate, 12000 or 48000 depending on what modems the station runs, never resampled for this stream) and, when the station knows one (a `rig` section or a Flex slice), the dial frequency; `dialHz` is `null` otherwise. A connection may then send a text message naming itself, any time, more than once:

```json
{"name": "pdn-mailcast-receiver", "pagePort": 18135, "band": {"lowHz": 300, "highHz": 3000}}
```

All three fields are optional. `name` and `pagePort` put the program on the operator's station page: it is listed by name beside the radio status, linked to `http://` its page port on the host the browser used, or unlinked when it gave no port (issue #586). A name is kept to printable ASCII and cut to 64 characters; a connection that gives no name is not listed. A public page is never told. `band` is the stretch of the channel's audio this connection needs to hear, in absolute audio Hz from 0 to half the channel's rate (the same audio frequencies a modem's centre is given in); values outside that are clamped to it. Sending `"band": null` (or never sending a band) withdraws it. A message that is not a JSON object, a field of the wrong type, a band whose low edge is not below its high edge, or a message longer than 4096 bytes is ignored; the connection carries on.

Audio flows as soon as the hello has gone, with no need to send anything first, as binary messages:

```
byte 0       kind, always 1
byte 1       flags: bit 0 transmitted, bit 1 gap
bytes 2-3    reserved, always 0
bytes 4-11   sample index of this block's first sample, u64 little-endian
bytes 12-15  sample count in this block, i32 little-endian
bytes 16...  that many float32 samples, little-endian, mono
```

Blocks are 100 ms of audio (1200 samples at 12 kHz, 4800 at 48 kHz), whatever size the station itself reads in. A block is shorter only just before the transmitted flag changes, or just before a gap: each block is all heard audio or all keyed silence, and a gap always starts a new block.

- **The sample index** is the channel's own count of samples since the station started, not this connection's, so a reader that connects later sees its first block start at a non-zero index. It counts every sample the channel was given, plus the keyed silence, and nothing else.
- **`transmitted`** marks silence standing in for audio the channel never heard because the station was keyed (half duplex: see `SoundModemChannel.ProcessReceive`). It is the same length the skipped audio was, so the sample index runs straight through a keyup.
- **`gap`** marks the first block after audio was lost, from either of two places. If this reader fell behind, its own queue (6.4 seconds) dropped the oldest whole blocks; the index jumps by exactly the samples dropped, and other readers lose nothing. If the input lost audio (a sound card's capture overrun, a DAX packet the radio never delivered, a web receiver's session that ended and was picked up again, audio a web receiver had to drop because the station fell behind, a stretch an IQ front end missed, or, on a monitor's relayed station, audio its jitter buffer had no room for, the station reconnecting, or the station starting to send again after nobody was watching), the index does not jump: none of those inputs says how much it lost, so the index keeps counting what was actually delivered and the flag alone says the two sides are not one signal. A retune is marked the same way, on the first block after it, although nothing was lost: on an IQ front end, or on an `openwebrx:` device when the station moves the demodulator or the receiver reports a new band, profile or SDR (the mark there can come a fraction of a second before the new dial's audio, because the server does not say when it applied the change). Audio that only arrives late is not a gap: a web receiver or a radio that delivers nothing for a moment and then catches up has lost nothing, and the blocks either side of the pause are one signal. Either way, a stream-mode decoder should reset on it, as on a transmitted block.

On a headless Flex (`flex:` with no `@station`), a slice left on its own data filter hears nothing much above about 3 kHz, whatever band a connection asks for: the same problem the old built-in mailcast receiver had at bring-up, solved here live rather than once. While at least one connection has a `band`, the slice's receive filter is widened to cover the union of every connected band (with 200 Hz to spare each side, in 50 Hz steps) as well as whatever bring-up set; the moment the last such connection goes, however it goes, the filter goes back to exactly what bring-up set. Nothing is sent to the radio, and nothing is journalled, when the filter already covers what is asked for. A connection with no `band` never touches the filter. A station with no Flex, or a Flex in attach mode, where the slice is SmartSDR's, ignores `band` entirely.

For example, on a slice bring-up left on 300-2700 Hz, a connection asking for 500-3000 Hz:

```
flex: widening the slice receive filter to 300-3200 Hz for the channel audio stream
flex: putting the slice receive filter back to 300-2700 Hz, no channel audio stream connection is asking for a band any more
```

### The receive window

`/rig-window` (issue #585, step 2 of the one-receiver plan, packet-net/pdn-mailcast#75) is a plain HTTP endpoint, not a WebSocket, for a program on the same machine to retune this station's rig and hold all transmitting for a while, then put everything back. It is built on the same tuning window and transmit hold as the keyed `POST /api/rig/tune` (see [rig tuning windows](#rig-tuning-windows)), generalised for any local program rather than the operator. Only with a [`rig`](config.md#rig) section; without one it 404s, the same answer `/api/rig` gives, and a Flex station (which is never given a `rig` section - `DaemonConfig.ValidateRig` refuses one on a `flex:` device) never has this to serve.

No config and no key, restricted the same way as the channel audio stream above:

- Refused unless the request's remote address is loopback (`127.0.0.1` or `::1`), whatever the station's own `bind` is.
- Refused if the request carries an `Origin` header at all.
- Refused if the request carries `X-Forwarded-For`, `Forwarded` or `X-Real-IP`, for the same reason as the stream: a reverse proxy on the same machine makes what it relays arrive from `127.0.0.1`. Do not point a proxy at `/rig-window`.

A refused request gets a plain `403` with a one-line reason.

| Endpoint | Method | Request | Response |
|---|---|---|---|
| `/rig-window` | `POST` | `{"dialHz": 7052000, "seconds": 60}`, optionally with `"widthHz"` (the band in Hz this caller needs to hear, 3000 by default, up to 20000) - at most 300 s at a time, renewable with another POST before it ends; `{"release": true}` to put the rig back now | 200 with the rig's state plus `"renewed"`, `"seconds"` and `"capped"` for a tune, or `"released"` for a release; 409 while the transmitter is keyed, while something else holds a window, or while a transmit lease is held; 400 for a missing or fractional `dialHz`, `seconds` of 0 or less, or `widthHz` outside 1 to 20000; 413 for a body over 4096 bytes |
| `/rig-window` | `GET` | none | the rig's state: `{"connected", "dialHz", "mode", "passbandHz", "transmitHeld", "window": null or {"owner", "dialHz", "mode", "passbandHz", "expires"}, "problem"}` |
| any other method | | | 405 with a one-line hint |

There is nothing to tell two local callers apart, so they share the one window a station offers: the mode is never named by the caller, only the dial and the band it needs - this station asks for its own band plan's USB-family data mode (PKTUSB and the like) if it has one, else plain USB, the same choice the built-in mailcast receiver's retuner makes. A caller that goes quiet simply stops renewing, and the window runs out and puts the rig back on its own within 5 minutes - the same cap `/api/rig/tune` has, and the same restore-file guarantee across a crash (see [rig tuning windows](#rig-tuning-windows)).

A window here is refused while a [transmit lease](#the-transmit-lease) is held, and a lease is refused while this window is open or still being opened, so a listener's receive window and a head end's broadcast can never both be granted.

### The API under /api

The API is on the page port of every station that runs from a `--config` file. An `api` section with a `key` needs a `waterfall` section and a `--config` file; without either the modem stops with exit 2. Without a key, and on a page that is not `public`, `/api/config`, `/api/config/plan`, `/api/config/discover`, `/api/config/history`, `/api/report` and `/api/config/schema` answer with no key: all but the schema only to a request for the machine's address, `localhost` or its own host name, bare or ending `.local`, `.lan`, `.home`, `.home.arpa`, `.localdomain` or the machine's own domain, otherwise 403, and a configuration `POST` from a browser still has to come from this station's own page, as below; `waterfall.enableAudioControls` true on a page that is not `public` serves `/api/mixer` with no key, and every other `/api/` path is a 404.

The key is presented as `Authorization: Bearer KEY` or `X-API-Key: KEY`; `X-API-Key` is read first. The comparison is fixed-time. A wrong or missing key is a 401 with a plain-text reason and no `WWW-Authenticate` challenge.

| Endpoint | Method | Key | Request | Response |
|---|---|---|---|---|
| `/api/config` | `GET` | required, or none without a key | none | `{"source": "file" or "ephemeral", "configPath": "...", "running": {...}}`, `running` as JSON without the file's comments; `api.key`, `publish.token`, `ubersdr.password`, `mailcast.bbs.password` and the `args` of each `mailcast.hooks` command read `(set, not shown)` when set |
| `/api/config` | `POST` | required, or none without a key | a complete configuration document, the shape of `soundmodem.json`; comments allowed. A value of exactly `(set, not shown)` keeps the value the running configuration has at that place, and is a 400 where it has none, or where `publish.url` (for `publish.token`) or `device` (for `ubersdr.password`) has changed | 400 with the same message the journal would carry, station untouched; or 200 `{"applied": true, "persisted": false, "restarting": true, "note": "..."}` and the process exits 1 for systemd to restart it |
| `/api/config?persist=true` | `POST` | as above | as above | as above with `"persisted": true`, written to the config file; 500 if the file cannot be written |
| `/api/config?check=true` | `POST` | as above | as above | 200 `{"valid": true, "applied": false, ...}` or the 400 above; nothing is written and nothing restarts |
| `/api/config/schema` | `GET` | none | none | every key of the configuration file, read from the config classes: `{"root", "hidden", "areas", "deviceKinds", "modes", "types": {Class: {"keys": [{"name", "kind", "nullable", "default", "ref", "items", "choices", "secret", "aliasOf", "help", "docType", "docDefault", "label", "unit", "area", "advanced", "when", "item"}]}}}`. What the configuration page draws its form from |
| `/api/config/plan` | `POST` | as `/api/config` | a complete configuration document, as for `POST /api/config` (a `(set, not shown)` placeholder is filled the same way, and `restoreFrom` works) | where the station would put the modems, worked out by the band planning start-up uses; nothing is written or restarted. 200 `{"ok", "radio", "axis", "dialHz", "hasDial", "problem", "notes", "passband": {"audioLowHz", "audioHighHz", "rfLowHz", "rfHighHz"} or null, "modems": [{"subChannel", "mode", "widthHz", "tunable", "audioCentreHz", "audioLowHz", "audioHighHz", "rfHz", "rfLowHz", "rfHighHz"}], "warnings": [{"subChannel", "kind", "text"}]}`. `radio` is `usb`, `lsb` or `fm`; `axis` is `rf` where there is a dial and `audio` where there is not; the RF fields are null without a dial, and `passband` is null on FM. `kind` is `outside` (the modem is past the edge of what the radio hears) or `overlap`. A document the loader accepts but the planner refuses still gets a 200 with `ok` false and the reason in `problem`; one the loader refuses is the 400 above. The configuration page draws its band strip from this |
| `/api/config/discover` | `GET` | as `/api/config` | none; `?fresh=1` skips the 30 second memory of the Flex and UberSDR lookups | what this machine has, read only: no sound card is opened for audio, nothing is keyed or written. 200 `{"checkedAt", "soundCards", "hidDevices", "serialPorts", "rigctld", "flexRadios", "uberSdr"}`. Each list section is `{"problem", "items"}`, and `problem` is a plain sentence when that one lookup failed or timed out (the others still answer); a machine with none of it gets empty lists and no problem. A sound card is `{"id", "number", "name", "device", "capture", "playback", "kind", "cm108", "hidraw", "captureControls", "playbackControls", "mixerProblem"}` where `device` is the `plughw:CARD=...` string to use and `kind` is `cm108`, `aioc` or `soundcard`; a HID node `{"path", "name", "cm108", "canOpen", "soundCard"}`; a serial port `{"path", "node", "name", "usb", "canOpen", "soundCard"}` with `path` the stable `/dev/serial/by-id` name where there is one; `rigctld` is `{"address", "answering", "problem"}` from one short connect to `localhost:4532`; a Flex `{"name", "model", "serial", "ip", "device"}` heard on the LAN for about 2.5 seconds; an UberSDR `{"host", "device", "name", "location", "free"}` from the public directory. `flexRadios` and `uberSdr` carry `ageSeconds`. Sound cards, HID and serial are only looked for on Linux; elsewhere those sections say so. The configuration page's "Found on this machine" choices come from this |
| `/api/config/history` | `GET` | as `/api/config` | none | the last 20 configurations the station was applied on and the original it started from, newest first: `{"versions": [{"id", "time", "kind", "inUse", "secretsChanged"}]}`, `kind` being `"saved"` (written to the config file), `"one-run"` or `"original"`, `inUse` true on the newest one that is what the station is running now (never one whose secrets differ), and `secretsChanged` the paths, never the values, of the secrets that differ from the running ones (`api.key`, `publish.token`, `ubersdr.password`). Kept in the state directory, in `config-history` |
| `/api/config/history/ID` | `GET` | as `/api/config` | none | one of them: `{"id", "time", "kind", "config": {...}}`, with the secrets blanked as `GET /api/config` blanks them; 404 for an id that is not in the list. Posting a `config` back to `/api/config` goes back to it; add `restoreFrom=ID` to the query (with `check=true` or on its own) and a `(set, not shown)` placeholder is filled from that version, not from the running configuration |
| `/api/report` | `GET` | as `/api/config` | none | read only: what the page's Report a problem dialog gathers. 200 `{"version", "commit", "release", "deviceKind", "uptimeSeconds", "config": {...}, "logLines": [...], "logLimit": 400}`. `config` is `running` as `GET /api/config` serves it, every secret blanked; `deviceKind` is the kind of the `device` setting (`alsa`, `pipe`, `flex`, ...); `logLines` are the last 400 lines the daemon wrote to its console (stdout and stderr), each cut at 400 characters and stamped `HH:mm:ss UTC`, from a ring buffer in memory (at most 400 lines and 100,000 characters) that a restart empties. Anything shaped like a credential (`password=`, `token=`, `secret_key=`, `Bearer ...`, `Authorization: Basic ...`, a quoted value, `user:pass@` or `token@` in a URL) and the value of every secret in the configuration is replaced by `(hidden)`, and network addresses are masked to their last part (`x.x.x.123`) except loopback and the addresses this station listens on |
| `/api/proposals` | `GET` | required | none | `{"proposing": false, "why": "...", "proposals": []}` without `survey.propose`; otherwise `{"proposing": true, "examined": N, "readable": N, "skippedForBacklog": N, "proposals": [...]}`, each proposal carrying a `config` to POST to `/api/config` |
| `/api/txtest` | `POST` | required | `{"twoTone": true, "seconds": 5}`, `{"twoTone": false, "toneHz": 999, "seconds": 5}` or `{"stop": true}`, each optionally with `"subChannel": N` (needed while a lease is held; 400 if no modem is on it) and a tone optionally with `"probe": {"kind": "zc255", "gapSeconds": 1.5, "audioHz": 1800}` (see [the channel probe](config.md#the-channel-probe); 400 for an unknown or missing `kind`, a negative `gapSeconds`, an `audioHz` outside the channel, any other field in `probe`, or a `probe` that is not an object); a single tone optionally with `"marker": "cw-e"` to send Morse E in place of the steady tone (see [the CW marker](config.md#the-cw-marker); 400 for any other marker, `"twoTone": true` with one, or a marker that is not a string); a `"stop": true` wins whatever else the body carries | `{"transmitted": bool, "sent": ..., "refused": ..., "failed": ..., "probe": ..., "probeComplete": ...}` with the unused keys null, `probe` the id of the probe when all of it went out and `probeComplete` false when a stop cut it, plus `"marker": "cw-e"` only when the marker went out, answered once the test is over: 200 when it went out, 409 when the station would not run it, 500 when it broke; `{"stopped": true, "note": "..."}` for a stop; 404 with no transmitter or `txTest.enabled` false |
| `/api/txlease` | `POST` | required | `{"subChannel": N, "seconds": 60}` to take or renew, optionally with `"maxCarrierWaitSeconds": 30` and `"tune": true`, which a transmit-only-under-lease modem requires (see [tuning the rig](#tuning-the-rig-for-the-lease)); `{"release": true, "subChannel": N}` to give it back; `"dropQueued": true` with a release, or alone while holding, to drop the holder's unsent frames | 200 with the lease's state (below) plus `"renewed"`, `"seconds"` and `"capped"` for a take, `"released"` for a release and `"dropped"` (a count) for a drop; 409 with `refused` when another sub-channel holds it, when a lease is closing, when a release or drop names a sub-channel that does not hold it, or for a drop with no lease; with `"tune": true` also 409 when the rig is busy, keyed or not connected, 500 when the rig refuses, and 400 when the modem has no `rfFrequency`, each with `"tuneFailed": true` (also a lease-only modem's take without `tune`); 400 for a missing `subChannel`, one with no modem, `seconds` of 0 or less, or `maxCarrierWaitSeconds` outside 1 to 300 |
| `/api/txlease` | `GET` | required | none | the lease's state: `{"held": bool, "subChannel": N or null, "expires": ... or null, "closing": bool, "maxCarrierWaitSeconds": S or null, "channelBusy": bool, "carrierDetect": bool, "tuned": bool}` (plus `audioCentreHz`, where the holder's modem sits in the audio, whenever a holder is named and its modem has an audio centre, tuned or not; `dialHz`, `mode` and `passbandHz` while the lease holds a rig tuning; and `reference` with a [`gpsdo`](config.md#gpsdo) section, below). `channelBusy` is the holder's carrier sense, or the whole station's when nobody holds a lease, and is true while this station transmits; `carrierDetect` is true while any modem hears a packet signal |
| `/api/keepaudio` | `POST` | required | `{"from": "2026-10-22T15:58:00Z", "to": "2026-10-22T16:01:30Z", "label": "slot 1600"}`, UTC times (one with no offset is taken as UTC) | 200 `{"id", "label", "from", "to", "clamped", "note", "readyAfter", "directory"}`, the times rounded outwards to whole seconds, `clamped` true with a `note` when the station has not been listening since `from` and the window starts later; 400 with `refused` for a missing or unreadable field, an unknown field, a label with no letter or digit or over 64 characters, `to` not after `from`, a window over 10 minutes, `from` more than 5 minutes ago or `to` more than 15 minutes ahead; 409 while 16 windows are already waiting. See [keeping receive audio](#keeping-receive-audio) |
| `/api/keepaudio` | `GET` | required | none | `{"heldFrom", "heldTo", "sampleRate", "directory", "retentionDays", "pending": [{"id", "from", "to", "readyAfter"}], "kept": [directory names]}` |
| `/api/mixer` | `GET` | required, or none with `enableAudioControls` | none | `available` true, `card`, `controls` (every control name), `playbackCard` and `playbackControls` (the transmit card and its controls, the same as `card` and `controls` unless [`playbackDevice`](config.md#two-cards-capturedevice-and-playbackdevice) puts transmit on another card), `capture` and `playback` (each null when the card has no such control, else `control`, `decibels`, `dbRange` as `min`, `max` and `mutesBelowMin` or null on a card with no dB scale, `percent`, and `source` as `config`, `state` or `none`), `agc` and `micBoost` (each null or `control`, `on` and `forcedOff`, always true), `summary` and `journal` (the start-up lines); `{"available": false, "why": "..."}` on a station with no sound card |
| `/api/mixer` | `POST` | required, or none with `enableAudioControls` | `{"captureGainDb": 6, "playbackDb": -8}`, either or both | 200 with the read-back plus `applied`, `persisted`, `warn`, `stateFile` and `note`; 400 for a level outside the card's range or a removed key; 409 on a station with no mixer |
| `/api/mixer?persist=false` | `POST` | as above | as above | the card is set for this run and nothing is written |
| `/api/rig` | `GET` | required | none | the rig's state: `{"rigctld": "host:port", "connected": bool, "dialHz", "mode", "passbandHz" (as last read, null before the first), "keyed": bool, "pttThroughRig": bool, "transmitHeld": bool, "unkeyOwed": bool, "window": null or {"owner", "dialHz", "mode", "passbandHz", "expires", "restoreTo": {"dialHz", "mode", "passbandHz"}}, "restoreOwed": null or the same shape as restoreTo, "problem": the last error or null}`; 404 without a [`rig`](config.md#rig) section |
| `/api/rig/tune` | `POST` | required | `{"dialHz": 7052000, "mode": "USB", "seconds": 60}`, optionally with `"passbandHz"` (default 0, the rig's normal width); `{"release": true}` to put the rig back now | 200 with the rig's state plus `"renewed"`, `"seconds"` and `"capped"`, or `"released"` for a release; 409 with `refused` while the transmitter is keyed or an unkey is not yet confirmed, while rigctld is not connected, or while something inside the station holds a window; 400 for a missing or fractional `dialHz`, a missing `mode` or one this station does not know (the Hamlib names: `USB`, `PKTUSB`, `LSB`, `FM`, `AM`, `CW` and the like), or `seconds` of 0 or less; 500 with `failed` when the rig refuses the tuning or rigctld goes away part way |
| `/api/rig/tune` | `GET` | required | none | the same as `GET /api/rig` |
| any other method | | | | 405 with a one-line hint |

A keyless `POST /api/mixer`, or a `POST /api/config` on a station with no key, from a browser is refused with 403 unless its `Origin` header names the host the request arrived on; a request with no `Origin`, or one presenting the key, is allowed.

What a change does to the running station:

| Endpoint | Effect |
|---|---|
| `POST /api/config` | validated first through the same code as start-up; then written to `pending-config.json` in the state directory (`$STATE_DIRECTORY`, else beside the config file), and the process exits 1. The next start-up reads that file once, deletes it, and runs on it; any later restart returns to the config file. The journal says `api: this station is running a ONE-RUN configuration applied over the API` on every start-up it applies to |
| `POST /api/config?persist=true` | written over the config file instead, then the same restart |
| every applied `POST /api/config`, either way | a copy of the document as applied is kept in `config-history` beside `pending-config.json`, 20 at most and the original, mode 0600, for `/api/config/history`; a copy that cannot be written is a journal warning and never fails the apply |
| `POST /api/mixer` | applied to the card at once with no restart, and written to the mixer state file so the next start-up sets it again. The config file is never written; a level it pins wins at the next start-up (see [`alsa`](config.md#alsa)), and the answer says so with `"warn": true` |
| `POST /api/txtest` | keys the transmitter for the test and answers when it is over |
| `POST /api/txlease` | holds the transmitter for one sub-channel until the expiry; see below |
| `POST /api/rig/tune` | retunes the rig and holds the transmitter until the window ends and the rig is put back; see [rig tuning windows](#rig-tuning-windows) |

Run outside systemd, an applied configuration stops the modem rather than restarting it; the journal warns at start-up when no `INVOCATION_ID` is present.

### The transmit lease

A lease gives one sub-channel the radio's transmitter for a while, so a scheduled transmission can run on a station that also serves ordinary packet traffic. pdn-mailcast's head end uses it for its daily slot: it takes a 60 s lease for its own modem, renews it every 30 s, and releases it at the end, naming its sub-channel so a late release can never free somebody else's lease.

- One lease at a time. `seconds` defaults to 60 and is capped at 300; ask again before it runs out to renew it.
- While it is held, frames for every other sub-channel are refused the moment they arrive, never queued, so nothing stale goes out afterwards and AX.25 simply retries. Frames other modems had already queued are refused when the lease is taken. Refusals reach the journal as the usual rate-limited `DROPPED` line, `sub-channel N holds the transmit lease, so other transmissions are refused until it ends`; an ACKMODE frame refused this way is not acknowledged.
- Other modems' Morse idents wait until the lease ends, and paging is refused. ARDOP replies are not sent; the journal says `ardop: reply not sent - sub-channel N holds the transmit lease` once, then at most once a minute with a count. The holder's own frames and its own Morse ident go out normally, with the usual carrier sense.
- `POST /api/txtest` runs only when it names the holder's `"subChannel"`; anything else is refused with 409. That is how the head end sends its calibration tone without anyone else's test getting on the air.
- Receiving carries on as normal on every modem, and every KISS connection stays up.
- A keyup already on the air when the lease is taken finishes first.
- If the holder stops renewing, the lease runs out by itself and normal service resumes. Frames the holder still had queued, or had in hand and not yet keyed, are dropped with it, and anything it queues while the lease closes is refused, so a head end that died part way can never leak a burst into normal service. The length is timed on the system's monotonic clock, so a wall-clock step does not change it.
- When the lease is released or runs out, the holder's modem sends its closing Morse ident first, if it has an `identify` and has transmitted since it last identified. If that modem's periodic ident is already queued, it is the closing ident; none is added. Until it has gone (or 60 s have passed), the lease is still held, `closing` reads true and nobody can take a lease, the holder included: a renewal then gets a 409 saying the lease is closing.
- `"dropQueued": true` drops the holder's frames that have not keyed yet, for an aborted slot. Each is refused with the usual `DROPPED` line, so an ACKMODE host gets no ack for it, the same as any refused frame. A burst already on the air finishes. A release without it keeps the queue.
- `"maxCarrierWaitSeconds"` bounds how long the holder's transmissions wait for a clear channel; after that they go anyway and the journal says so. Without it, carrier sense is as usual and a busy channel can hold the slot back indefinitely. A renewal that leaves it out keeps the value the lease already had.
- A lease is refused while the [receive window](#the-receive-window) holds the rig, and the receive window is refused while a lease is held, so the two can never both be granted.

The journal says when a lease starts, ends and runs out, and every five minutes while it is renewed:

```
tx lease: sub-channel 3 (ms110d-wn4) holds the transmitter until 2026-10-04T12:01:00Z; transmissions from other sub-channels are refused until it ends
tx lease: sub-channel 3 (ms110d-wn4) still holds the transmitter after 5m00s (10 renewals), now until 2026-10-04T12:06:00Z; 4 transmissions from others refused so far
tx lease: sub-channel 3 (ms110d-wn4) released the transmitter after 15m02s; 7 transmissions from others refused; normal service resumes
tx lease: sub-channel 3 (ms110d-wn4) stopped renewing and its lease ran out at 2026-10-04T12:16:00Z, after 15m30s; its unsent frames were dropped; 7 transmissions from others refused; normal service resumes
tx lease: sub-channel 3 (ms110d-wn4) transmitted after 30s without a clear channel (maxCarrierWaitSeconds)
```


#### Tuning the rig for the lease

With a `rig` section, a take for a modem with [`transmitOnlyUnderLease`](config.md#modems) must add `"tune": true`; any other modem asking to tune is told `"tuned": false` with a note that it is already on its everyday dial, and is never refused for it. The flagged modem is planned alone, as if it were the only modem: the planner centres it in the passband (1500 Hz for a modem of ordinary width on a 2.4 kHz passband), so a modem at 7053.8 MHz gets a dial of 7052.3 MHz while the packet modems keep their 7049.x dial. The rig is asked for the rig's data mode and a passband of the wider of that window and the modem's own width plus margin. The tuning happens after the lease is granted; a keyed rig is waited for a few seconds, and if the rig still cannot be tuned the lease is given back and the take is refused with `"tuneFailed": true` and a reason (409 busy, keyed or not connected, 500 rig refused). Other refusals never carry `tuneFailed`, and a failed retune on a lease already held keeps the lease and says so.

A successful take answers `"tuned": true` with `dialHz`, `mode`, `passbandHz` and `audioCentreHz` (where the holder's tone belongs, on the tuned dial); GET shows the same while the lease holds a tuning. Every answer that names a holder carries `audioCentreHz` too, tuned or not (a Flex, a station with no CAT, a modem already on its everyday dial), so a head end can put its tone at the centre of its data. It always belongs to the `subChannel` in the same answer, which in a 409 is the other holder, not the one asking. A tuned lease is capped at 240 s a take so the tuning outlives the closing ident; renewals keep the tuning without retuning it, even mid-transmission. Everything of the flagged sub-channel's (its frames, its idents, a test tone or probe) is refused with one `DROPPED` line, `only transmits while it holds a tuned transmit lease`, unless the lease is held and tuned, and every transmission is refused while the tuning is open and nobody holds the lease, so no modem keys on the wrong dial at either end. Its idents are worked out against the tuned dial. Decodes from the flagged modem still reach KISS, but outside the lease it hears the wrong dial, so only its carrier sense is ignored; do not rely on it to receive. On release (after the closing ident), expiry or stop the rig is put back exactly as for a receive window, with the same journal lines. Without a `rig` section (a Flex, or no CAT) `tune` is accepted and ignored, and the answer says `"tuned": false` with a `note`. A lease tuning and a receive window stay mutually exclusive.

### The reference on the lease

With a [`gpsdo`](config.md#gpsdo) section, every lease answer (the `GET`, a take, a release, a 409 that describes the lease) also carries the 10 MHz reference, which the mailcast head end reads before each slot:

```json
"reference": { "state": "unreliable", "detail": "GPS LOST", "since": "2026-11-08T12:02:00Z" }
```

- `state` is `ok`, `holdover`, `unreliable` or `unknown`. A short GPS spell (`GPS LOST`, `NO PPS`) with the GPSDO still locked is `ok` for its first 60 s. `holdover` (from pdn-soundmodem#807) is a GPSDO that has lost its PPS or its lock but still shows a good 10 MHz, seen to start from a good report and within `holdoverHours` of it: fine to transmit on, and said apart from `ok` so a client can note it. Anything else bad is `unreliable`; see [`gpsdo`](config.md#gpsdo). A client that does not know `holdover` should treat it as it treats `unknown` (the mailcast head end before it learnt the word did: it sent the slot, marked), never as `unreliable`.
- `detail` is the display's state text (`LOCKED`, `GPS LOST`), a held spell (`GPS LOST for 12 s, GPSDO still locked, holding`, `NO PPS for 12 s, holding`), one that ran out (`GPS LOST for over 60 s`), a holdover (`UNLOCKED, relocking 1124/1500 s, TIE -33 ns`) or one past its limit (`UNLOCKED, in holdover for over 6h00m`), or why the state is unknown: `no message yet`, `display offline`, `waiting for a fresh report`, `last report 47 s old`, `MQTT broker unreachable`.
- `since` is when `state` last changed, in UTC.
- `oscillator`, on a Flex only, is what the radio says it is running on: `tcxo`, `ocxo`, `gpsdo` (the radio's own internal GPSDO, the 6600/6700 option, not the one the display watches) or `external` (REF IN). It is JSON `null`, not left out, before the radio has said and for a word it does not recognise, so a client must accept `null`. On its own oscillator (`tcxo`, `ocxo` or `gpsdo`), locked, `state` is `ok` whatever the watched GPSDO says, with `detail` like "Flex on its own TCXO (GPSDO not in use)"; on `external`, locked, it is the GPSDO's verdict; not locked or not said, it is `unknown` (`detail` says why) unless the GPSDO says `unreliable`, or is in holdover, which is then `unreliable`. See [`gpsdo`](config.md#gpsdo). Other devices leave the key out.
- Without a `gpsdo` section the key is absent, so a caller can tell "no feed" from "unknown".

### Keeping receive audio

`POST /api/keepaudio` asks the station to keep what it heard between two times, so you can look afterwards at what the channel really sounded like. pdn-mailcast's head end uses it to keep the run-up to each slot, but it is not tied to mailcast: any client with the key can ask, for any reason, and the label is just a name for the directory.

The station always keeps the last 12 minutes of receive audio in memory, at 8 kHz, and looks at its carrier sense ten times a second. That is how a window can start in the past. It costs nothing on disk until somebody asks, and it does not need `rawCapture`.

Once the window's end has passed (2 s later, to let the last audio arrive), it is written to its own directory under the state directory, `kept-audio/<start>-<label>/`, for example `kept-audio/20261022T155800Z-slot-1600/`:

- `audio.wav`: the receive audio, 16-bit mono at 8 kHz. Silence where the station was transmitting, since it does not hear itself.
- `detector.csv`: one row a second, `utc,busy,busy_fraction,transmitting,lease_subchannel,decided_by,level_db,threshold_db,radio_dbm,detectors`. `busy` is 1 if any look in that second said busy, and `busy_fraction` how many did. The answer is the one the transmit lease gives, in the lease holder's view while a lease is held, so it includes this station's own transmissions; `transmitting` says which seconds those were. `decided_by` says what made it busy: `own transmission`, `radio`, `fm-shape`, `dcd subN` (a modem hearing a packet signal) or `energy subN` (a modem's energy detector), joined with `+`. `level_db` and `threshold_db` are that detector's reading and the level it fires at, or on a clear second the reading nearest to firing; each detector has its own scale. An energy detector can still say busy with its reading below its threshold: once it fires it holds busy for a moment, and only lets go when the reading falls below a lower release level. `radio_dbm` is the radio's own signal reading where it gives one (a Tait with `busyAboveDbm`), and empty otherwise. `detectors` lists every detector and what it said.
- `waterfall.png`: a waterfall of the window, 0 to 4 kHz bottom to top and four columns a second, with a strip along the top: red where the station said busy, blue where it was transmitting, dark green where it said clear. Ticks along the bottom mark every 10 s, taller every minute.
- `window.json`: the label, times and `busySeconds`, the seconds something other than this station's own transmission made the channel busy. It is written last, and the directory only appears under its real name once everything is there.

Kept windows are deleted after 30 days. Several windows can overlap; each gets its own directory. The journal says when a window is asked for and when it is written:

```
keep audio: keeping 2026-10-22T15:58:00Z to 2026-10-22T16:01:30Z as 20261022T155800Z-slot-1600
keep audio: wrote /var/lib/pdn-soundmodem/kept-audio/20261022T155800Z-slot-1600 (210 s, busy in 312 of 2100 looks)
```

### Rig tuning windows

With a [`rig`](config.md#rig) section, `POST /api/rig/tune` tunes the rig somewhere else for a while and then puts it back. It is for hearing something outside the station's own passband, such as pdn-mailcast's bulletins on 7.0538 MHz (USB dial 7.052 MHz) on a station that works packet elsewhere on 40 m.

- `seconds` defaults to 60 and is capped at 300. POST again before it ends to renew it, with the same or a new `dialHz` and `mode`; the rig still goes back to where it was before the first request.
- The rig is put back when the window ends, when it is released, and when the station stops. If rigctld is not there at that moment, or goes away part way through the tune, the restore is owed and done as soon as it answers. Where the rig goes back to is written to `rig-restore-HOST-PORT.json` in the state directory before it is moved, so a station killed mid-window puts the rig back at its next start-up, before it sends anything.
- The rig is never retuned while the transmitter is keyed: a request then is a 409, so ask again a moment later.
- While the rig is retuned, and until it is put back, the station does not transmit, because its modems would land on the wrong frequency. Frames wait, as they do behind an ARDOP session, and are dropped if they wait more than 30 s; anything that does not wait (an ARDOP burst) is refused at the PTT with a `ptt:` line. Receiving carries on, on the new frequency.
- One window at a time. The API's own requests share one window; a window opened by a feature inside the station is refused with a 409 rather than taken over.

The journal says when the rig is retuned and put back:

```
rig: tuned to 7.052000 MHz USB (normal passband) for the API until 2026-10-05T18:48:41Z; transmissions are held until it is put back to 7.050100 MHz USB (2400 Hz passband)
rig: the window on 7.052000 MHz USB (normal passband) for the API has ended (its time ran out)
rig: put back to 7.050100 MHz USB (2400 Hz passband); transmissions resume
```

## Metrics

A `metrics` section serves what the station has heard on the page port, with no authentication. With no `waterfall` section there is nothing to serve them on and the journal warns. `metrics.enabled` false turns them off.

| Route | Format | Content type |
|---|---|---|
| `/metrics` | Prometheus text exposition: totals and sums per station and mode | `text/plain; version=0.0.4; charset=utf-8` |
| `/metrics/frames` | InfluxDB line protocol: one point per frame heard in the last `frameWindowSeconds` | `text/plain; charset=utf-8` |

A frame counts only when the frame's own check sequence verified (a CRC that passed, or an HDLC or FX.25 frame whose FCS passed), the station passed it to hosts rather than holding it back, and its AX.25 source address parsed. Every other decode adds one to `pdn_frames_uncounted_total`. Series are keyed by base callsign and mode; SSIDs are folded into the callsign and kept as a field on the per-frame feed.

| Series | Type | Labels | Meaning |
|---|---|---|---|
| `pdn_station_info` | gauge | `station`, `mode`, `sub_channel` | 1 per station and mode, with the sub-channel it was last heard on |
| `pdn_station_frames_total` | counter | `station`, `mode` | frames whose check sequence verified |
| `pdn_station_bytes_total` | counter | `station`, `mode` | bytes in those frames |
| `pdn_station_snr_db_sum` | counter | `station`, `mode` | sum of per-frame SNR |
| `pdn_station_frames_with_snr_total` | counter | `station`, `mode` | frames with an SNR; the divisor for the sum |
| `pdn_station_frequency_offset_above_hz_sum` | counter | `station`, `mode` | sum of offsets above centre, counting only those frames |
| `pdn_station_frequency_offset_below_hz_sum` | counter | `station`, `mode` | sum of offsets below centre, as a positive number |
| `pdn_station_frames_with_offset_total` | counter | `station`, `mode` | frames with a measured offset; the divisor for both sums |
| `pdn_station_corrected_bytes_total` | counter | `station`, `mode` | bytes the FEC repaired |
| `pdn_station_snr_db_last` | gauge | `station`, `mode` | SNR of the most recent frame; holds between transmissions |
| `pdn_station_frequency_offset_hz_last` | gauge | `station`, `mode` | offset of the most recent frame, positive above centre |
| `pdn_frames_uncounted_total` | counter | none | decodes attributed to no station |
| `pdn_stations` | gauge | none | stations currently held |
| `pdn_receive_samples_total` | counter | none | samples the audio input delivered to the receive loop |
| `pdn_receive_seconds_total` | counter | none | wall time measured, leaving out spans while keyed or deliberately idle; `rate(samples) / rate(seconds)` over the sample rate is the share of real time reaching the modems |
| `pdn_receive_busy_seconds_total` | counter | none | of that time, how long the loop spent processing rather than waiting for audio |
| `pdn_receive_realtime_ratio` | gauge | none | share of real time reaching the modems over the last minute; absent until the first minute has been measured |
| `pdn_receive_behind` | gauge | none | 1 while the station is reported behind real time, else 0 |
| `pdn_receive_input_losses_total` | counter | none | times the input counted audio as lost: a sound card's capture overruns, a Flex's missing DAX packets, a break in an IQ or web receiver's stream; absent for a device that cannot say |
| `pdn_transmit_stalls_total` | counter | none | Flex only: times the DAX transmit audio fell more than 10 ms behind the radio mid-keyup once its lead was used up, each a likely gap on the air |
| `pdn_transmit_stall_seconds_total` | counter | none | Flex only: the sum of the stalls' sizes, each about the length of its gap, to within one packet (5 ms) |

The `pdn_receive_*` series are the station's own receive path rather than anything it heard. A loop that falls below 95% of real time over a minute also says so in the journal (`receive: BEHIND real time`), with whether the loop itself is the bottleneck or the audio went missing on the way in, and says `receive: caught up` when it is back above 99%. Bench inputs (`wav-loop`, `flex:mock`) are not measured.

A station leaves `/metrics` after `stationIdleHours` (default 6) without a frame. When `maxStations` (default 256) is reached, the least recently heard station is dropped to make room. Frames leave `/metrics/frames` after `frameWindowSeconds` (default 300); a window is served, so reading it consumes nothing.

Each line-protocol point is measurement `pdn_frame` with tags `station`, `mode` and `sub_channel`, fields `bytes` (integer), `ssid` (string, when the frame had one), `snr_db`, `offset_hz` and `corrected_bytes` (integer), each present only when measured, and a nanosecond timestamp of when the frame was heard.

```
pdn_frame,station=GB7BPQ,mode=afsk300-il2pc,sub_channel=0 bytes=61i,ssid="1",snr_db=15.2,offset_hz=-4 1757500000000000000
```

A Grafana dashboard that reads both feeds is at [grafana/pdn-soundmodem.json](grafana/pdn-soundmodem.json).

## Uplink and monitor

### /uplink

A station with a `publish` section dials out to `publish.url`, a `ws` or `wss` URL ending in `/uplink` on a monitor site, and holds one WebSocket open. The monitor accepts it only from a station listed in its `monitor.uplinks`, matched on the token.

| Item | Rule |
|---|---|
| Authentication | `Authorization: Bearer <token>` on the upgrade. [`--uplink-token`](command-line.md#one-shot-flags) mints one; the site stores the hash as `monitor.uplinks[].tokenSha256` and the station keeps the token as `publish.token` |
| 404 | the site has no `monitor.uplinks`; the path does not exist |
| 400 | not a WebSocket upgrade |
| 401 | no bearer token; or a token not in the table, after a fixed delay and a counted journal line |
| 429 | this token is refused for a while after breaking the protocol, or already has a socket waiting to say hello |
| Up, station to site | `hello` once and first (protocol version, daemon version, callsign, operator, location, radio, site, audio rate, block length, dial, sideband, frames policy, modems); binary audio blocks while somebody is watching; `frame` for every decoded frame, or only while watched with `publish.frames` `"watched"`; `radio` when the status sentence changes; `bye` before a planned close |
| Down, site to station | `welcome` once (slug, path, page URL); `demand` with the viewer count, on every change and at least every 20 s; `refused` in place of a `welcome`, with the reason, followed by a close |
| Refused after the hello | a protocol version other than 1; a callsign that is not the one the token was issued to; an audio rate outside 6000 to 48000 Hz or one the site cannot draw a whole number of lines from; a block length outside its cap; an over-long string; a band the site cannot place |
| Keepalive | the station pings every 20 s and drops a socket with no application message for 45 s; the site's `demand` is the heartbeat, and the site closes a socket that has not said hello within 10 s |

Nothing sent down this socket can transmit, retune or reconfigure the station; a message of any other type is counted and dropped. The wire format is in [docs/dev/uplink-wire-format.md](../dev/uplink-wire-format.md). A second connection on the same token supersedes the first once its hello is accepted, and the first is told why.

The station journals `publish: live at https://<site>/r/<slug>/` when the `welcome` carries a URL, which it does when the site has set `monitor.publicUrl`, and `publish: live as <slug>` otherwise.

### The monitor site's routes

A `monitor` section turns the process into a site on `waterfall.port`, which must be stated. It opens no KISS, ARDOP or paging port and serves none of the station's `/api/` endpoints bar the six that edit the configuration and report on it (below), and no `/metrics` or `/survey/` route; `waterfall.public` is forced true.

| Route | Method | Serves |
|---|---|---|
| `/`, `/index.html` | `GET`, `HEAD` | the picker |
| `/api/instances` | `GET`, `HEAD` | JSON: `page`, `title`, `about`, `listFrom`, `staleSince`, `problem`, and `receivers`, one row per listed receiver plus every relayed station |
| `/robots.txt` | `GET`, `HEAD` | `User-agent: *`, `Disallow: /r/`, `Disallow: /api/` |
| `/r/<slug>` | `GET`, `HEAD` | a redirect to `/r/<slug>/` with the query string kept |
| `/r/<slug>/`, `/r/<slug>/links`, `/r/<slug>/ws` | as the station page | that receiver's station page, links pane and WebSocket, built on the first request |
| `/uplink` | WebSocket | above |
| `/config` | `GET`, `HEAD` | the settings page, only when the file has an `api.key` |
| `/api/config`, `/api/config/schema`, `/api/config/plan`, `/api/config/history`, `/api/config/history/ID`, `/api/report` | as on a station | the same configuration API a station has, only when the file has an `api.key`, and then every request but the page and `schema` must present it. The site's root only, never under `/r/<slug>/` |
| anything else | | 404 |

A site has no open configuration: with no `api.key` the six paths above are a 404 whatever `bind` is. `/api/config/discover` (which looks at this machine's hardware), the rig, the transmitter and the mixer are not served on a site at all, key or not. A change POSTed to `/api/config` is checked with the checks start-up makes, including that every modem has an `rfFrequency`, and applied by exiting 1 for systemd to restart, as on a station. The check covers what the file loader and the band plan refuse, that every modem can be built, that the frame log directory (or its nearest existing parent) can be written, and, when `bind` or `waterfall.port` changed, that the address exists and the port can be opened. It cannot see a receiver or a directory that is down, and it will not turn a site into a station: a document without a `monitor` section is declined. If a one-run change still fails to start, the daemon exits 1 and systemd restarts it on the saved file. After two wrong keys in a row from one address, further keys from it are answered 429 (with Retry-After) without being compared until a window runs out, 1 s doubling to 30 s.

A slug is the `monitor.uplinks[].slug` of a relayed station, or the directory's slug for a listed web receiver. A slug the site does not offer is a 404.

Related: [the guide](../README.md), [configuration reference](config.md), [command-line reference](command-line.md), [files and directories](files.md).
