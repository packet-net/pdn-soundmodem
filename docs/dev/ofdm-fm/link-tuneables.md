# The modem drives the link layer's tuneables: a design

For packet-net/pdn-soundmodem#1002 (design goal 28). Revised twice on 4 December 2026 after Tom's answers. A design only: nothing here is built.

Where the code is now (2026-12-16): the AX.25 transport (`ModemAx25Transport`) and the frame port (`ModemFramePort`) are in packet.net, `Packet.Ax25.ModemHost`; the link tuning (`OfdmFmLinkTuning`) is in `Packet.Ax25.OfdmFm`. `LinkTuner` is in M0LTE.OfdmFm, `M0LTE.OfdmFm.Hosting`. The host interface is `Packet.ModemHost` (packet-net/modem-host, `docs/contract.md`). Of the AX.25 side, pdn-soundmodem keeps only the KISS wrapper. The slices below are the original plan and name the old places.

The modem already owns everything KISS sets (TXDELAY, persistence, slot time, tail), so those stop being settings at all. For the link layer, the modem publishes a small set of protocol-neutral facts per neighbour (rate each way, bytes per burst, how long a reply should take, loss, backlog) and four timing signals (burst left, channel busy, a burst from a neighbour arriving, that burst finished). An AX.25 stack turns those into FRACK, MAXFRAME and the moment to acknowledge with simple arithmetic and without bending the specification; an IP stack reads the same facts as MTU, retransmit timeout and push-back; the modem never acknowledges or resends anything. The first slice is small because the bench tool already does half of it: feed its LinkTuner real figures from the library and move it into the host. The network form is CBOR (decided; the worked examples are in section 6), and every decision in section 7 is now settled.

## 0. What the first version got wrong

Checked again against Tom's answers, the AX.25 text and the open tickets. Stated plainly:

1. **I dropped the "Receiving" signal in the first revision, and that was wrong too. It is back, with a narrower job.** My reason for dropping it was that AX.25 already suspends its timers on a busy channel ("PH-BUSY Indication. This primitive is used by the Link Multiplexer State Machine to suspend all AX.25 data-link timers", the same words in 2.2 and the 2.3 draft; packet.net does not implement it today). That is true and still the right thing for AX.25, but it is an AX.25 answer to a protocol-neutral question, and it leaves a hole even for AX.25. Section 2 has the reasoning.
2. **RESPTIME was worded as a replacement for T2. It is not one.** Section 3 has the exact comparison. T2 keeps its meaning and its value.
3. **Tying T3 to the modem's memory was wrong.** T3 exists to find a dead link. Polling to keep the modem's learning warm spends airtime on a shared channel for something one exchange relearns. T3 stays at the stack's default and the modem has nothing to say about it.
4. **Halving the window under loss was wrong.** Persistent path loss already lowers the rate, which lowers the bytes per burst, which lowers the window. A second mechanism would fight the first. Removed.
5. **Reply wait had a redundant number.** "Seconds per reply byte" is the back rate, already in the advice. Two numbers remain.
6. **"Use it in the node" in slice 1 assumed something that does not exist.** The node does not run this modem yet (#962 is open). Slice 1 is proven in the tool; the node picks it up through #962.
7. **JSON on RHPv2 framing cannot carry the modem's largest datagram.** The library accepts datagrams to 65535 bytes; an RHPv2 frame is at most 65535 bytes of JSON, and binary payload roughly doubles in it. That alone rules out my first recommendation.
8. **The duplicate rule needed two limits.** Never applied to UI frames (a host may mean to send the same UI twice), and the ACKMODE answer for a dropped duplicate is still given when the original goes.
9. **"Unanswered" is not always knowable.** The modem can count a burst as unanswered only when it asked for a report. Loss counts say how many bursts asked.
10. **I duplicated plans that exist.** #920 already plans the KISS adapter in slices (B1 to B4, including coalescing repeated frames, D11) and #963 already lists what the stack must change. The stories below point at those and add only what is new.

One caution that stands: a measured turn-round sees only replies that came. It can only replace the fixed allowances upward-safe if its upper figure is never allowed below their sum.

## 1. Every tuneable, and who owns it

"Advice" is the per-neighbour record in section 2. BPQ names are from memory, not checked against its documentation.

| Tuneable | Owner | What the modem knows | How it is set |
|---|---|---|---|
| TXDELAY | Modem | The lead each neighbour's receiver saw (#826, #890) | Measured lead plus margin; conservative at first contact. |
| PERSIST, SLOTTIME, DCD | Modem | Its own time to notice a carrier | The access rules already built. |
| TXTAIL | Modem | The waveform ends cleanly | Zero. |
| FULLDUP | Operator (hardware fact) | Nothing | Half duplex only for now. |
| FRACK / T1 | Link layer, from advice | When the burst left; the back rate; the neighbour's turn-round | Started at Transmitted. Value: reply wait (upper) plus a full reply burst at the back rate (at least the 2.5 s ceiling, since the acknowledgement can ride behind the neighbour's own data) plus our decode of that burst at 1.339 per second of its airtime (measured from the burst's end, so detection is in it). The 2 s the host's LinkTuner once added for the neighbour's occupancy is gone: the stack holds the timer while the transport says busy (the channel, or a burst still being decoded or handed up; `ILinkAdvisor` on `ModemAx25Transport`, now in packet.net). |
| RESPTIME / T2 | Link layer, unchanged | When a neighbour's burst has finished | T2 as the specification has it; the modem's signal ends the wait early (section 3). |
| T3 | Link layer | Nothing | The stack's default. |
| MAXFRAME / window | Link layer, from advice | Bytes one burst to this neighbour packs now | Frames per burst, at least 1, within the stack's modulus rules. Never more than one burst (decided). |
| PACLEN / N1 | Link layer | Datagram room at the slowest format (about 330 bytes) | Fixed at 256 (decided). |
| RETRIES / N2 | Link layer | Path state: up, being queried, gone | Fixed 10. Path state is logged against retries first (#1009). |
| Modulo, SREJ | Link layer | Bursts carry up to 32 frames | Prefer extended, as the tool does. |
| IDLETIME, USERS, VALIDCALLS, DIGIFLAG, MAXDIGIS, L3ONLY, PORTCALL, beacons | Operator | Nothing | Policy. Untouched. |
| QUALITY, MINQUAL, SPEED | Router | Rate each way, occupancy, loss, backlog | Out of scope; a router reads the same advice (#910). |
| INTERLOCK, occupied bandwidth, callsign | Operator | Nothing | Site and licence knowledge. Identification itself is the modem's, as built. |

**No overrides (decided).** On an OFDM-FM port every link and KISS value an operator or a KISS host supplies is ignored. Each ignored setting is logged as a warning once per port per program start: configured values at port start, one line each; a KISS parameter command the first time that command arrives, however many clients send it or how often they reconnect. After that it is only counted, and the count is in the port's status. The line names the setting and nothing more, for example `ofdm-fm vhf: frack ignored, set by the modem`.

## 2. The signals

All are per link address, protocol-neutral, raised by the library, with no sequence numbers. Times are on the modem's sample clock.

**Timing signals**

- **Transmitted** (exists): the burst carrying this tag has left. The start of any retry timer. Carries airtime and rate.
- **ChannelBusy** (exists): the channel became busy or clear, whoever holds it. A link layer that has the idea (AX.25 does: PH-BUSY) suspends its timers while busy.
- **Receiving(from, expected end)** (new): the header of a burst has been read; it is from that neighbour and its audio ends at that time, which the header states exactly. The sender is given when the modem knows it, and left empty when it does not.
- **BurstFinished(from, decoded)** (new): everything that burst carried has been handed up, or it failed to decode. Every Receiving is closed by exactly one BurstFinished. The moment a host knows no more is coming.
- **BurstNotDecoded** (exists): heard, not decoded. A hint, logged first, as already decided.

**Advice(address)**, raised on change with a dead band so it does not chatter. It extends today's LinkState.

- Rate out and rate back, bit/s (exists).
- Datagram room (exists) and **burst room**: bytes one burst to this neighbour packs within the airtime ceiling. LinkTuner guesses this today; the library knows it.
- **Reply wait**, typical and upper: seconds from Transmitted until the first sample of a reply, not counting time the channel is busy. It starts as the sum of known constants (answer turn, time to notice, lead-in, decode) and becomes a measurement per neighbour, the gap from the end of our burst to the start of its reply over recent turns, which captures the far end's own response delay whatever stack it runs. The upper figure is never below the constants' sum.
- **Loss**: of the recent bursts to this neighbour that asked for a report, how many were reported not decoded and how many met silence, split into path and collision where the classification knows. Counts, so small samples are obvious.
- **Confidence**: where the figures came from and their age (exists), plus path state: up, being queried, gone.
- **Backlog**: seconds of airtime queued to this address, beside the existing Congestion flag.

**Why Receiving is in the neutral set.** Asked plainly: do other protocols have AX.25's busy-channel rule, and are they worse off without "a reply from this neighbour is arriving"?

- **IP has no equivalent, and Receiving does not help it either.** TCP's retransmit timer runs end to end, often on another machine, and nothing at this interface can pause it; it copes by measuring round trips, busy time included. Neighbour discovery timers belong to the operating system. An IP host on this modem is a datagram forwarder with no timers of its own. What helps IP is the advice (MTU, a first retransmit timeout, backlog), not any timing signal.
- **Other link layers with a retry timer are worse off without it.** A generic ARQ, a NET/ROM-like layer run straight over the modem, or the layer-2-agnostic stack the host interface was already checked against has no PH-BUSY in its design. For those, ChannelBusy alone is a poor fit: it does not say whose burst it is, so the only safe rule is "freeze everything while anything is on the channel", including interference nobody can read; and it does not cover what happens after the channel clears.
- **That last point is a hole for AX.25 too.** A burst's datagrams are handed up after the channel has gone quiet, once the decode has run, and the decode is work the host schedules: on a busy Pi it can lag. Between "channel clear" and "frames handed up" a resumed T1 can expire on a reply that has already arrived. My first revision covered that with a fixed half-second allowance, which is a guess. The Receiving to BurstFinished bracket covers it exactly.

So the neutral rule is one any host can follow without knowing AX.25: **a retry timer for a neighbour does not expire between Receiving from it and its BurstFinished.** The expected end is not there for prediction; it bounds the hold (the end plus a decode limit) so a missed BurstFinished cannot freeze a timer for ever, and across a network it lets a client tell a late event from a lost one. An AX.25 stack needs no second mechanism: its transport reports "busy" from ChannelBusy turning on until the channel is clear and no bracket is open, and the specification's suspension does the rest. Receiving is never earlier than ChannelBusy (the header has to be read first), so it replaces nothing; it adds who and until when.

AX.25 reads these as T1, window and the moment to acknowledge. IP reads them as MTU (datagram room), an initial retransmit timeout and queue push-back. The modem does no ARQ for either: every figure describes the path or the channel, never a frame's delivery.

## 3. RESPTIME against the specification

**The definition.** AX.25 2.2 (rev 4, October 2025) and the 2.3 draft have the same text at 6.7.1.2: "T2, the Response Delay Timer, may optionally be implemented by the TNC to specify a maximum amount of delay to be introduced between the time an I frame is received and the time the resulting response frame is sent. This delay is being introduced to allow a receiving TNC to wait a short period of time to determine if more than one frame is being sent to it. ... The use of timer T2 is not required; it is simply recommended to improve channel efficiency." The 2.3 draft adds only a placeholder in the Appendix C4.3 timer summary ("T2 [need to fix this]") recording that 2.2 never defined T2 in the state machines. In the figures the acknowledgement is not timed at all: an I frame sets "acknowledge pending" and asks for the channel, and the response goes when the seize is confirmed.

**What changes.** Nothing in the definition. T2 is a maximum, and its stated purpose is to find out whether more frames are coming. The modem can answer that question directly: BurstFinished says none are. So the proposal is a **modem-driven trigger**, not a new meaning for T2 or RESPTIME:

- When the transport reports BurstFinished from a peer and an acknowledgement to that peer is pending, the stack responds now and stops T2.
- With no such signal (any other transport, a KISS host), T2 runs exactly as today, with its value untouched.

**Compliance.** An implementation that follows the specification stays compliant with the trigger and without it: T2 is optional, it is a maximum, and responding before it runs out is inside both. In packet.net the fit is close to exact: T2's expiry posts the seize confirmation that releases the acknowledgement (`Ax25Listener`, the `LmSeizeConfirm` posted from the T2 timer), so the trigger is the physical layer confirming the seize early, which is the figure's own model. Nothing changes on the air except that the acknowledgement arrives sooner, inside the turn the modem reserves for it. #963 item 5 already asks this question from the bench: T2's one second before each window's acknowledgement is what now holds throughput.

**Worth offering to the working group later**, not now and never without Tom: one sentence under 6.7.1.2 that a physical layer able to tell the end of a transmission may release the response at once.

## 4. The interface

**In process (NuGet).** Three layers, each a package boundary someone else can use:

1. M0LTE.OfdmFm raises the signals above. No AX.25 knowledge.
2. The AX.25 mapping is `LinkTuner`: pure, documented arithmetic, so another sound modem can reproduce it. It started in the bench tool, then in the Packet.SoundModem host, and now lives in M0LTE.OfdmFm (`M0LTE.OfdmFm.Hosting`). The code that applies it to a session, `OfdmFmLinkTuning`, is in packet.net (`Packet.Ax25.OfdmFm`) (#1010).
3. packet.net consumes it. Slice 1 needs no packet.net change: `Ax25SessionContext.K`, `T1V` and `Srt` are settable on a live session and `RestartT1OnTxComplete` exists, which is how the tool works today. Slice 2 needs a new optional transport facet beside `ITxCompletionTransport` (proposed `ILinkAdvisor`: advice per peer, burst finished, and busy, which the host holds on until no burst is still being decoded), which is also where the mapping lands when it moves.

**Out of process.** Not RHP: RHPv2 is the application socket above the link layer (connect and send by callsign), and this interface sits below it. Not a KISS extension: KISS has no addresses, tags or events. One small protocol whose messages are the in-process operations and events one for one. Its encoding is section 6. Events carry the modem's clock; the client starts timers on arrival and adds its own measured socket round trip.

**KISS fallback.** The adapter is one more client of the same interface, already planned in #920 (B1 to B4). Right with no host help: channel access, TXDELAY, addressing and expedited acknowledgements, from the frame header as `OfdmFmFramePort` does now. Right with ACKMODE: the echo is sent at Transmitted, so FRACK starts at the true moment. Opt-in: a metadata frame carrying advice, like the existing RxQuality frame. Out of the modem's reach: a KISS host's window, RESPTIME and FRACK value; for those, a documented port section per stack sized for the slow end. Decided: the adapter drops a frame byte-identical to one still waiting in its queue, except UI frames, and answers the dropped frame's ACKMODE id when the original goes.

## 5. Build plan in outline

Every stage is judged on the tool's simulated AX.25 transfers, on the sample clock with no real waits: eight fixed seeds before and after as the gate, then hundreds of seeds over a grid (path quality, asymmetry, a rate step mid-transfer, a third station) for the statistics, with no seed chosen and every seed reported. Measures: delivered bytes per second for a sustained transfer, round-trip time for a short message, timer expiries that were wrong (a reply was arriving or arrived later), and bytes sent twice. Then a real-radio check on the Tait pair with the step attenuator.

- **Slice 1: real figures.** Burst room and reply-wait constants from the library; LinkTuner in the host using them; ignored-settings warnings; path state logged against retries.
- **Slice 2: timer ends.** Receiving, BurstFinished and the acknowledge trigger; timers suspended while busy; measured turn-round; the facet; the mapping moves up.
- **Slice 3: loss.** Loss counts and backlog in advice; the stack acts on BurstNotDecoded once the logs show the hint is right; the #1009 decision made on data.
- **Then** the socket protocol, and the KISS adapter last, as decided on 26 November.

## 6. The network protocol: three encodings, the same exchange

One exchange, written out in each. M0LTE-1's host sends a 22-byte AX.25 I frame ("hello") to GB7RDG; the modem says it has gone; the channel turns busy as GB7RDG answers; the header of its burst is read; a 15-byte RR is handed up; the burst finishes; the advice for GB7RDG changes. The figures are illustrative. Times are milliseconds on the modem's clock. A received datagram names its sender by the 32-bit key the in-process event already uses.

**A. JSON on RHPv2 framing.** Two-byte big-endian length, then type-first JSON. Binary goes in a string, one character per byte, as RHPv2 does. Shown with bytes outside ASCII escaped; on the wire RHPv2 writes those as two UTF-8 bytes, and the sizes count that.

```
0071 {"type":"send","tag":41,"to":"GB7RDG","from":"M0LTE-1","proto":0,"data":"\u008e\u0084n\u00a4\u0088\u008e`\u009a`\u0098\u00a8\u008a@c\u0000\u00f0hello\r"}
0058 {"type":"transmitted","tag":41,"t":1234567,"air":412,"rate":30000,"burst":7,"format":24}
0027 {"type":"busy","busy":true,"t":1235010}
0034 {"type":"receiving","from":1513918946,"end":1235190}
0061 {"type":"received","from":1513918946,"proto":0,"to":0,"q":185,"data":"\u009a`\u0098\u00a8\u008a@b\u008e\u0084n\u00a4\u0088\u008e\u00e1!"}
0031 {"type":"finished","from":1513918946,"t":1235204}
00c8 {"type":"advice","addr":"GB7RDG","located":true,"state":0,"know":1,"age":12,"out":30000,"back":23000,"room":40980,"burst":8060,"reply":1400,"replyMax":3200,"failed":1,"silent":0,"of":40,"backlog":800}
```

**B. CBOR.** Three-byte big-endian length, then one CBOR map with small integer keys; key 0 is the message type. Payloads and addresses are byte strings. A reader skips keys it does not know. Each message is shown in CBOR's own text notation, then as the bytes sent.

```
send         {0:1, 1:41, 2:'GB7RDG', 3:'M0LTE-1', 4:0, 7:h'8e846ea4888e609a6098a88a406300f068656c6c6f0d'}
  00 00 31 a6 00 01 01 18 29 02 46 47 42 37 52 44 47 03 47 4d 30 4c 54 45 2d 31 04 00 07 56
  8e 84 6e a4 88 8e 60 9a 60 98 a8 8a 40 63 00 f0 68 65 6c 6c 6f 0d
transmitted  {0:2, 1:41, 2:1234567, 3:412, 4:30000, 5:7, 6:24}
  00 00 19 a7 00 02 01 18 29 02 1a 00 12 d6 87 03 19 01 9c 04 19 75 30 05 07 06 18 18
busy         {0:3, 1:true, 2:1235010}
  00 00 0b a3 00 03 01 f5 02 1a 00 12 d8 42
receiving    {0:7, 1:1513918946, 2:1235190}
  00 00 0f a3 00 07 01 1a 5a 3c 91 e2 02 1a 00 12 d8 f6
received     {0:4, 1:1513918946, 2:0, 3:0, 4:185, 7:h'9a6098a88a40628e846ea4888ee121'}
  00 00 21 a6 00 04 01 1a 5a 3c 91 e2 02 00 03 00 04 18 b9 07 4f
  9a 60 98 a8 8a 40 62 8e 84 6e a4 88 8e e1 21
finished     {0:5, 1:1513918946, 2:1235204}
  00 00 0f a3 00 05 01 1a 5a 3c 91 e2 02 1a 00 12 d9 04
advice       {0:6, 1:'GB7RDG', 2:true, 3:0, 4:1, 5:12, 6:30000, 7:23000, 8:40980, 9:8060, 10:1400, 11:3200, 12:1, 13:0, 14:40, 15:800}
  00 00 36 b0 00 06 01 46 47 42 37 52 44 47 02 f5 03 00 04 01 05 0c 06 19 75 30 07 19 59 d8
  08 19 a0 14 09 19 1f 7c 0a 19 05 78 0b 19 0c 80 0c 01 0d 00 0e 18 28 0f 19 03 20
```

**C. Packed binary.** One type byte, three-byte big-endian length, then fixed fields in a fixed order, big-endian; addresses carry a length byte; a payload is the rest of the frame.

```
send         type 01 | tag u32 | flags u8 | proto u8 | to | from | data
  01 00 00 2b 00 00 00 29 00 00 06 47 42 37 52 44 47 07 4d 30 4c 54 45 2d 31
  8e 84 6e a4 88 8e 60 9a 60 98 a8 8a 40 63 00 f0 68 65 6c 6c 6f 0d
transmitted  type 81 | tag u32 | time u32 | airtime u16 | rate u32 | burst u16 | format u8
  81 00 00 11 00 00 00 29 00 12 d6 87 01 9c 00 00 75 30 00 07 18
busy         type 82 | busy u8 | time u32
  82 00 00 05 01 00 12 d8 42
receiving    type 86 | from key u32 | expected end u32
  86 00 00 08 5a 3c 91 e2 00 12 d8 f6
received     type 83 | from key u32 | proto u8 | addressing u8 | quality i16 (0.1 dB) | data
  83 00 00 17 5a 3c 91 e2 00 00 00 b9 9a 60 98 a8 8a 40 62 8e 84 6e a4 88 8e e1 21
finished     type 84 | from key u32 | time u32
  84 00 00 08 5a 3c 91 e2 00 12 d9 04
advice       type 85 | flags u8 | state u8 | knowledge u8 | address | out u32 | back u32 | room u16 | burst room u32 | reply u16 | reply upper u16 | failed u8 | silent u8 | of u8 | age u16 | backlog u16
  85 00 00 23 01 00 01 06 47 42 37 52 44 47 00 00 75 30 00 00 59 d8 a0 14 00 00 1f 7c
  05 78 0c 80 01 00 28 00 0c 03 20
```

**Sizes, bytes on the socket**

| Message | A: JSON | B: CBOR | C: packed |
|---|---|---|---|
| send (22-byte frame) | 115 | 52 | 47 |
| transmitted | 90 | 28 | 21 |
| busy | 41 | 14 | 9 |
| receiving | 54 | 18 | 12 |
| received (15-byte frame) | 99 | 36 | 27 |
| finished | 51 | 18 | 12 |
| advice | 202 | 57 | 39 |
| The seven together | 652 | 223 | 167 |
| send, a 272-byte frame of text | 364 | 304 | 297 |
| send, a 272-byte frame of binary | 648 | 304 | 297 |

**Decided (Tom, 4 December 2026): B, CBOR.** The reasoning that led there:

- Size is not what decides it. A burst produces a handful of messages; even JSON's 650 bytes for this exchange is nothing on a LAN. What JSON costs is elsewhere: binary payload more than doubles, a frame cannot hold the largest datagram, and every message is parsed text on a Pi's receive path.
- Packed binary is the smallest by 25 percent on this exchange and by 7 bytes in 300 on a real frame. It pays for that on every change: a new advice field needs a version rule, and each implementer writes and tests a codec by hand. This design has already added and removed fields twice in one day.
- CBOR sits within a few bytes of packed binary where the bytes are (payloads), carries binary as binary, lets an older reader skip a key it does not know, which is the same compatibility habit the on-air format uses, has a library in every language likely to implement this (in .NET, System.Formats.Cbor), and has a standard text notation, shown above, that the daemon can log so a capture reads as easily as JSON.
- Against it: one more dependency in the host, and a hex dump is not readable without a tool. The daemon logging the text notation at trace level answers the second.

## 7. Decisions

All decided by Tom on 4 December 2026, in two rounds:

1. The AX.25 mapping lives in pdn-soundmodem's host for now and must move up into packet.net later (#1010).
2. The network encoding is CBOR, as in section 6.
3. RESPTIME is not redefined. The modem-driven acknowledge trigger of section 3 is agreed, by Tom as packet.net's owner.
4. The KISS adapter drops exact duplicates still queued.
5. N2 stays fixed; path state is logged against retries first (#1009).
6. No overrides on an OFDM-FM port; a warning once per setting per port per start.
7. The window never exceeds one burst.
8. N1 fixed at 256.
9. The acceptance targets in the stories are agreed as proposed: 99 percent of replies start inside the upper reply-wait figure; 95 percent of acknowledgements make the first slot; 99 percent of not-decoded hints are followed by a real loss before the stack acts on them.

Settled in this revision, in answer to Tom's question: **Receiving is part of the protocol-neutral signal set** (section 2). It costs nothing on the air and one event per burst.

**packet.net changes needed (Tom's), all in slice 2 or later:** the advice facet; the acknowledge trigger; suspending data-link timers while the transport reports busy (the host folds Receiving into that, so the stack needs nothing more), with T1 not running while a frame is still held (#963 item 1); a refused send reaching the session (#963 item 2); acting on BurstNotDecoded; ignoring link and KISS settings on a modem-driven port with the once-per-start warning; taking the mapping (#1010).

## 8. Stories, in order

Each is independently buildable and testable. The targets in them are agreed (decision 9). "Seeds" means the eight fixed seeds before and after, every seed reported, none chosen; "grid" means the wider seeded run of section 5. All tests run on the sample clock or a fake clock, with no real waits. Repositories: library = M0LTE/M0LTE.OfdmFm; soundmodem = packet-net/pdn-soundmodem; packet.net = packet-net/packet.net.

### Slice 1: real figures

**1.1 Burst room in the link state.** Library. LinkState gains the bytes one burst to that address packs within the airtime ceiling. Tests: by construction at every standard format, a burst filled with frames carries exactly the number the figure predicts; seeds show no change on the air. Depends on: nothing. packet.net: no.

**1.2 Reply-wait constants in the link state.** Library. LinkState gains reply wait, typical and upper, built from the constants the library already holds (answer turn, notice time with and without a carrier indication, lead-in, decode). Tests: by construction, a first-slot reply starts inside the typical figure with and without an indication; grid: at least 99 percent of replies that came start inside the upper figure (the agreed target), reported per seed. Depends on: nothing. packet.net: no.

**1.3 Path state in the link state.** Library. LinkState says up, being queried or gone. Tests: by construction for each transition, using the existing query tests' cases. Depends on: nothing. packet.net: no.

**1.4 LinkTuner moves to the host and uses real figures.** Soundmodem. `LinkTuner` becomes public beside `OfdmFmFramePort`, takes burst room and reply wait from 1.1 and 1.2 in place of its guessed ceiling, overhead and allowances, and the tool uses it from there. Tests: the tool's simulated transfers on seeds, before and after: no wrong T1 expiry, delivered bytes per second no worse on any seed, window equal to frames per burst at every rate; grid for the statistics. Radio: Tait pair, a transfer at three attenuations and one step mid-transfer, against fixed FRACK 7 and MAXFRAME 4 on the same path. Depends on: 1.1, 1.2. packet.net: no.

**1.5 Path state logged against retries.** Soundmodem (tool). Each T1 expiry and retry count is logged with the path state at that moment, for #1009. Tests: a simulated cut path shows "being queried" beside the retries; a collision shows "up". Depends on: 1.3. packet.net: no.

**1.6 Ignored settings warn once.** Soundmodem (daemon). On an OFDM-FM port, configured link and KISS values and KISS parameter commands are ignored, warned once per setting per port per start, then counted. Tests: unit tests on a captured log: one line for a value set twice and a command sent a hundred times over three connections; the count is right. Depends on: nothing. packet.net: no (the node's own config is 2.7).

### Slice 2: timer ends

**2.1 Receiving and BurstFinished.** Library. Receiving is raised when a burst's header is read, with the sender where known and the time its audio ends; BurstFinished after its last datagram is handed up, or when it failed to decode or was dropped from the decode queue. Tests: by construction: the stated end is within one symbol of the real end at every format; every Receiving is closed by exactly one BurstFinished, in each of the cases decoded, failed and dropped; none for noise; an unknown sender is given as empty. Depends on: nothing. packet.net: no.

**2.1a The bracket earns its place.** Soundmodem (tool). The simulated transfers run with the decode deliberately delayed on the sample clock (0, 1 and 3 seconds), once holding timers on ChannelBusy alone and once through the bracket. Tests: seeds then grid: wrong T1 expiries with the bracket are zero at every delay, and the count without it is reported beside them. If the two do not differ at any delay a Pi can show, say so; the signal then stays for other link layers only. Result: the bracket does not bring wrong expiries to zero; it may lower them and the collisions seen, not clearly beyond the bench's own variation, and at a Pi's delay leaves throughput unchanged (host-interface.md, amendment 21). Depends on: 2.1. packet.net: no.

**2.2 Measured turn-round.** Library. Reply wait becomes the measured gap per neighbour, median and high over recent turns, never below the constants of 1.2; busy time is not counted. Tests: by construction with a peer that answers after a known delay; grid: 99 percent of replies inside the upper figure against peers with response delays of 0, 1 and 3 seconds; a late-answering peer never drives the figure down. Radio: turn-round distribution on the Tait pair against the simulated one. Depends on: 1.2. packet.net: no.

**2.3 The advice facet.** packet.net. An optional transport interface beside `ITxCompletionTransport`: advice per peer, burst finished, busy. Receiving is not in it: the stack sees it as busy. No behaviour yet. Tests: fake transport, fake clock. Depends on: Tom's agreement to the shape. packet.net: yes.

**2.4 Data-link timers suspend while the channel is busy.** packet.net. As the specification's PH-BUSY, driven by the facet; and T1 does not run while the transport still holds the frame (#963 item 1). Tests: fake clock: T1 keeps its remaining time across a busy period, including one the transport extends after the channel clears; simulated transfer with a third station holding the channel: no wrong T1 expiry on any seed, grid for the rate of wrong expiries. Depends on: 2.3. packet.net: yes.

**2.5 Acknowledge when the burst has finished.** packet.net. The trigger of section 3: burst finished with an acknowledgement pending releases it and stops T2. Tests: fake clock: with the signal the response goes at once, without it T2 runs as before; simulated transfer: share of acknowledgements that make the first slot (agreed target 95 percent), sustained bytes per second and short-message round trip, seeds then grid, short and sustained judged separately. Radio: Tait pair, the same two measures. Depends on: 2.1, 2.3. packet.net: yes.

**2.6 The host implements the facet.** Soundmodem. `OfdmFmFramePort`'s transport supplies advice, burst finished and busy from the library's events; busy stays on until the channel is clear and no Receiving is open, bounded by the expected end plus a decode limit. Tests: two-station loopback on the fake clock: every library event appears once through the facet, in order; busy outlasts the channel by exactly the decode; a BurstFinished withheld by the test releases busy at the bound. Depends on: 2.1, 2.3. packet.net: no.

**2.7 The node ignores link and KISS settings on an OFDM-FM port.** packet.net. The node-side half of 1.6, same once-per-start rule. Tests: config unit tests. Depends on: #962 (the node runs the modem). packet.net: yes.

**2.8 The mapping moves up (#1010).** packet.net, then soundmodem. The listener applies advice to K, T1V and Srt itself; `LinkTuner` leaves the host. Tests: the 1.4 measures unchanged on every seed, before and after. Depends on: 2.3, 1.4. packet.net: yes.

### Slice 3: loss

**3.1 Loss counts in the link state.** Library. Not decoded, silent, out of how many that asked, split by classification. Tests: by construction for each row of the existing classification; grid: counts match the simulator's ground truth. Depends on: nothing. packet.net: no.

**3.2 Backlog in the link state.** Library. Seconds of airtime queued per address. Tests: by construction at three rates. Depends on: nothing. packet.net: no.

**3.3 The hint's record.** Soundmodem (tool). Every BurstNotDecoded is logged with what AX.25 then did, so the hint can be scored. Tests: grid and one bench session: the share of hints followed by a real loss; the agreed bar to act on it is 99 percent. Depends on: nothing. packet.net: no.

**3.4 Act on BurstNotDecoded.** packet.net. The hint is treated as T1 running out early for the tagged frames. Tests: simulated 10 dB step and hidden-station collision: recovery time against T1 alone, seeds then grid; no extra bytes sent twice. Radio: an attenuator step on the Tait pair. Depends on: 3.3 passing its bar, 2.3. packet.net: yes.

**3.5 Decide #1009.** No code. With the 1.5 logs from the grid and the bench: does "being queried" coincide with retries that N2 should not have counted? A recommendation to Tom. Depends on: 1.5.

### The socket protocol

**4.1 The protocol document and vectors.** Soundmodem (docs). Every operation and event of the host interface in the chosen encoding, with test vectors including the seven of section 6. Tests: the vectors are generated and checked by a script in the repository. Depends on: Tom's choice of encoding. packet.net: no.

**4.2 The codec package.** Soundmodem, as its own NuGet package. Encode and decode, no sockets. Tests: every vector both ways; unknown keys skipped; a 65535-byte datagram round-trips. Depends on: 4.1. packet.net: no.

**4.3 The daemon serves it.** Soundmodem. Several clients on one station, the callsign rule of the host interface (the same accepted, a different one refused), push-back through Congestion. Tests: loopback clients on a fake clock; a slow client does not stall the modem. Depends on: 4.2. packet.net: no.

**4.4 A client transport.** Soundmodem package, used by packet.net. The same facets as in process, over the socket, adding its measured round trip to timers. Tests: the 1.4 and 2.5 transfers through a loopback socket with 0, 50 and 200 ms of injected delay: no wrong expiries, delivered bytes within a stated margin of in process. Radio: one Tait-pair transfer with the stack on another machine. Depends on: 4.3, 2.6. packet.net: yes, for the node to offer it as a port type.

### The KISS adapter (after #920's B1 and B2)

**5.1 Duplicates still queued are dropped.** Soundmodem. #920's B3 with the limits in section 4. Tests: a simulated KISS host with FRACK 4 s on a slow link: backlog stays bounded and delivered bytes per second beat the same run without the rule, seeds then grid; UI frames sent twice both go; both ACKMODE ids are answered. Depends on: #920 B1. packet.net: no.

**5.2 Advice as an opt-in KISS frame.** Soundmodem. Tests: a client that opted in sees one frame per advice change; one that did not sees none. Depends on: #920 B1, 1.1, 1.2. packet.net: no.

**5.3 Port sections for other stacks, proven in practice.** Soundmodem (docs). BPQ, XRouter and Linux values for the slow end. Tests: each run for real against the released packages before it is published, over the simulated network and once on the Tait pair with LinBPQ on KISS. Depends on: 5.1. packet.net: no.
