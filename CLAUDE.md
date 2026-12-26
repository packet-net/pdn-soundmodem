# CLAUDE.md

Operating notes for Claude Code (and other agents) working in `packet-net/pdn-soundmodem`.

## What this repo is

A headless (no GUI) soundcard packet modem in C#/.NET 10, serving both the PDN node
(in-process transport with native DCD) and standalone use (KISS-TCP daemon). Read
[docs/dev/plan.md](docs/dev/plan.md) for the decisions and phases, and the founding research at
`packet.net/docs/research/headless-soundmodem.md` for the full design rationale. The plan's
amendment log is closed and lives in
[docs/dev/archive/plan-amendment-log.md](docs/dev/archive/plan-amendment-log.md); do not add to
it. [docs/dev/mode-validation.md](docs/dev/mode-validation.md) is the ledger.

## Where open work lives

Open work is tracked as GitHub issues and nowhere else; [docs/dev/README.md](docs/dev/README.md)
has the labels (`epic` with sub-issues, `needs-radio`, `parked`, `ruled-out`) and the standing
directives every piece of work follows. Do not add a list of open work to any file in this repo:
file an issue, and if the design needs room, a document under `docs/dev` that the issue links to.
A `#N` in a current document, comment or commit means GitHub issue or PR N. The old roadmap's own
item numbers, #4 to #19, were different (roadmap #11 was the Flex work; issue #11 is a qpsk600 bug); it is
frozen at [docs/dev/archive/roadmap-2026-10.md](docs/dev/archive/roadmap-2026-10.md) with a
table from each of its numbers to the issue it became. Before filing, search open and closed
issues, including `label:ruled-out`, so a settled question is not reopened by accident.

## Licence rules (hard)

- This repo is **AGPL-3.0-or-later** as a whole (COPYING). Files derived from third-party
  GPL code (Dire Wolf, QtSoundModem/UZ7HO, MMDVM-TNC, ka9q_ubersdr) stay
  **GPL-3.0-or-later** (one, the ka9q_ubersdr port, GPL-3.0-only); each carries an `SPDX-License-Identifier` header and is listed with its reason in
  [LICENSING.md](LICENSING.md). GPLv3 §13 / AGPLv3 §13 allow the combination; AGPL's
  network clause applies to the whole. Never relicense one of those files.
- **New code is AGPL-3.0-or-later** and needs no header, unless it is derived from a GPL
  source: then it gets that source's licence (GPL-3.0-or-later where the source allows "or
  later"), an SPDX header and a row in LICENSING.md. A contribution from someone other than
  Tom stays under the licence it was offered under until its author agrees otherwise; list it
  in LICENSING.md too.
- Never copy code from here into an MIT-licensed package, and never let an MIT-licensed
  package depend on `pdn-soundmodem`. The AGPL-3.0 packet.net node may depend on it.
- **Provenance discipline**: any algorithm ported from QtSoundModem or Dire Wolf gets a
  comment naming the source file/function. FEC/protocol layers are implemented from the
  published specs (IL2P v0.6, FX.25) with the spec's test vectors; reference C sources are
  used to pin constants the spec leaves in figures - say so in comments when you do.
- New dependencies must be AGPL-compatible (MIT/Apache-2.0/BSD/LGPL/GPL-3.0/AGPL-3.0 are
  fine). The `M0LTE.Flex` package (the extracted FlexRadio client) is one AGPL-3.0 dependency,
  Tom-approved.

## Interop ground truth

The live network this modem must serve is NinoTNC IL2P+CRC (300 BPSK / 2400 QPSK /
3600 QPSK / 9600 GFSK) - **spec + NinoTNC behaviour is ground truth**, QtSoundModem is a
cross-check. Known wire nuance: the spec v0.6 example packets leave the RESERVED (ex-FEC)
header bit clear; Dire Wolf sets it. We encode it clear and ignore it on receive.

## Mode validation ledger (keep it current)

[docs/dev/mode-validation.md](docs/dev/mode-validation.md) is the living record of every mode/submode's
validation status (simulation + on-air) and its provenance. **Standing rule: whenever you prove a
modem/mode works - especially one that was *not* working before - add a dated entry to the ledger**
naming the mode, the broken→working transition, and the commit/PR/issue that did it, and update its
row in the matrix. A fix isn't finished until the ledger records it.

## Conventions (mirror packet.net)

- net10.0, C# latest, nullable + warnings-as-errors, Central Package Management
  (`Directory.Packages.props` - no `Version=` on `PackageReference`).
- Tests: xunit + AwesomeAssertions (never FluentAssertions), test names
  `Snake_Case_Like_Sentences`, one test project per library. Wall-clock via `TimeProvider`
  only - never `DateTime.Now`/`Stopwatch` in library code (inject `TimeProvider`).
- DSP hot paths: zero steady-state allocation (preallocated buffers, `Span<T>`,
  `ArrayPool`), no LINQ in per-sample/per-block code.
- **No em dashes or en dashes, anywhere.** Not in code, comments, docs, commit messages or
  PR bodies. Use a hyphen, a comma, a semicolon or a full stop. This is Tom's house style and
  it is not negotiable: he has never typed one. Every one that was in this repo got there from
  an agent, starting with the scaffold commit. Frozen records (`docs/dev/archive/`, closed
  plans and evidence bundles) and verbatim transcriptions (`docs/dev/refs/`) are records, so they
  keep whatever they were written with.
- Printable strings are ASCII: `->` not an arrow, `,` not a middle dot. `journalctl`'s pager
  under a C locale renders anything above 0x7F as `<E2><80><94>`, and a station's console is
  not ours to configure. Maths notation (pi, sigma, plus-minus, section marks) is fine in
  comments, which are never printed. `SourceTextTests` enforces both rules.
- **ALSA: all mixer work finishes before the PCM is opened.** The rule stands; the mechanism is
  not what was written here first. A capture stream that has been started is losing audio from
  the moment its buffer is full, so anything between `snd_pcm_open` and the first steady reads is
  time the stream can overrun in, and the overrun surfaces as `snd_pcm_readi: Input/output error`
  once the recovery fails - which reads as a dead device, not as a late reader. That is what the
  mixer pass did when it sat in that window (10 dead runs out of 13 on the bench CM108, 10 of 10
  alive with it moved ahead of the open, 2026-09-06), and the same window then killed every
  qpsk3600 start-up on the same card with nothing in it but the modem's own first pass: straced,
  a 120 ms buffer, 150 ms between the first two reads, `-EPIPE`, and `-EIO` from the read 5 ms
  after the recovery's prepare. The real fix is in `AlsaPcm`: a 500 ms capture buffer, a start
  threshold of 1 so the stream starts on the first read rather than at open, and a recovery that
  prepares, starts, pauses and retries (`PcmTransfer`). The ordering rule stays anyway, because
  nothing in the mixer pass needs the PCM (`--mixer-show` reads a card on a running station) and
  a shorter gap is still worth having: keep the whole block above the
  `AlsaAudioOutput`/`AlsaAudioInput` construction in `AlsaStationDevice.Open`
  (`src/Packet.SoundModem.Daemon/Devices/AlsaStationDevice.cs`), and keep mixer work out of
  `Program.cs` once the device is open. `StartUpOrderTests` pins both;
  the measurements are above and in
  [docs/dev/archive/plan-amendment-log.md](docs/dev/archive/plan-amendment-log.md), and #632 is
  the start-up on a card other than the bench CM108 that has not been run yet.
  **Exception:** the OFDM-FM receive level setter reads and writes the capture control from the
  receive thread once audio is flowing, because it has to hear the card. It asks the mixer
  nothing when `Program.cs` builds it (`StartUpOrderTests` pins that), and a start on a real
  CM108 with it has not been run yet.
  **Second exception:** the arrow keys of `pdn-ofdm tone` read and set the playback control with
  the PCM open, while the tone plays. `tone` receives nothing, so there is no capture stream to
  overrun.
- CI: every job that builds, tests or packages MUST target `[self-hosted, Linux, X64]` - no
  GitHub-hosted runners (no minutes budget). Same rule as packet.net. **One carve-out, added
  2026-09-17**: a job that only moves files about may use `ubuntu-latest`, and `pages.yml`
  does. The rule's reason is metered minutes, which is a billing fact about private
  repositories; this one is public, where standard GitHub-hosted runners are free and
  unmetered. What the rule costs such a job is the queue - our runners take one job at a time,
  so a static-file deploy sat behind a 4 to 17 minute `ci.yml` for nothing. The test is
  whether the job needs something that makes our runners ours (a toolchain, the NuGet cache,
  a sound card); if it does, it stays self-hosted, and that is still everything that compiles.
  `release.yml`'s `publish-npm` was already hosted for a different reason that also survives
  the rule: npm refuses a provenance attestation built on a self-hosted runner. `release.yml`'s
  `deb-install-test` is hosted too: it compiles nothing, and arm64 has no self-hosted runner.
  So is its `publish` job (GitHub Release, apt, nuget.org): it only moves the release job's
  artifact, and hosted runners come with `gh`, which not every self-hosted runner has.
- PRs merge on locally-run green tests (`dotnet test`); fix forward.
- **Cross-repo iteration**: the co-developed packages swap to local checkouts with
  `-p:FecSourcePath=... -p:Il2pSourcePath=... -p:FlexSourcePath=...
  -p:RadioAudioSourcePath=... -p:DspSourcePath=... -p:Ms110dSourcePath=... -p:OfdmFmSourcePath=...` (see `Packet.SoundModem.csproj`) - no pack/publish round trip per change. Unset, CI and
  everyone else consume the published packages; version pins in
  `Directory.Packages.props` only move when a package actually ships.
- **Modem packages**: a waveform can move into its own `M0LTE.<Name>` package with its
  `IModem` wrapper staying in `Modems/`; [docs/dev/modem-packages.md](docs/dev/modem-packages.md)
  is the recipe. MS110D (`M0LTE.Ms110d`) and the Watterson HF channel (`M0LTE.HfChannel`) are
  packages since 2026-10-23, so the MS110D mask suite and `scripts/run-masks.sh` live there.
- **Watterson masks** (`WattersonMaskTests`, rx-roadmap workstream 0): each audio mode's
  measured performance floor is pinned - the smoke tier blocks CI, `SM_MASK_GATE=1` runs the
  full ladder. A PR touching a modem's receive path runs the affected mode's full ladder A/B
  and quotes it; a mask moves only with a mode-validation.md entry, in either direction.

## What lives where

```
src/Packet.SoundModem/       the core library (NuGet: pdn-soundmodem)
  Fec/                       CRC-16/X-25, Hamming(7,4), Reed-Solomon GF(2^8)
  Il2p/                      IL2P frame codec (spec draft v0.6, incl. IL2P+CRC)
tests/Packet.SoundModem.Tests/
tools/Packet.SoundModem.Decode/       sm-decode: one file, one mode you already know
tools/Packet.SoundModem.MultiDecode/  pdn-decode: sweep every mode over a file nobody labelled
tools/Packet.SoundModem.TncTest/      sm-tnctest: score a decoder against a recorded corpus
web/                         the same core compiled to WebAssembly, published to npm as
                             @packet-net/soundmodem - a sound card where a KISS TNC would be.
                             The browser station that drives it is packet-net/pdn-web, which
                             consumes the published package like anyone else would
docs/                        the user guide and reference; docs/README.md is its front page
docs/05-modes.md             the mode table, exact against the catalogue
docs/13-decode-a-recording.md  the sweep tool, and why its default set is the whole catalogue
docs/hardware/               the Tait TM8100 wiring guide, a user document
docs/dev/                    developer documents; nothing here is user documentation
docs/dev/roadmap.md          a pointer: open work is GitHub issues
docs/dev/plan.md             the plan record: decisions and phases; its amendment log is closed
docs/dev/mode-validation.md  the ledger
docs/dev/bench/tnc-test-cd.md  the WA8LMF corpus benchmark, its scoring rules and standing scores
docs/dev/archive/            frozen records: closed plans, campaign evidence, the amendment log
```

The architecture/design rationale lives in the founding research doc in packet.net
(`docs/research/headless-soundmodem.md`) - this repo's docs/dev/plan.md §Decisions is the binding summary.

## Releases and release notes

A release is a `v*` tag on `main`; `release.yml` tests, builds the NuGet package and the `.deb`s, and writes the GitHub Release notes with `scripts/release-notes.py` - one bullet per merged PR (or direct commit) since the previous tag, grouped by the conventional prefix, nothing else. So **a PR title is a release-note bullet**: write it as the plain, one-line, user-facing statement of what changed (what a station operator or a library consumer would want to read), with a `feat:`/`fix:`/`docs:`/`test:`/`chore:` prefix so it lands in the right section. The detail belongs in the PR body. Never hand-write release notes or re-add install text to them; `docs/01-install.md` is linked from every release.
