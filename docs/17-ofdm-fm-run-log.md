# The OFDM-FM run log

A run log is a file with one line of JSON for every burst your OFDM-FM station sent or heard, and one for every change in how it sees a link. It is for working out afterwards how a drive or a bench run went: which bursts failed, at what quality, at which format, and how busy the channel was. It is off unless you ask for it.

## Turn it on

For `pdn-ofdm`, add `--run-log FILE.jsonl`. For the daemon, add `"runLog": "/var/lib/pdn-soundmodem/run.jsonl"` to the `ofdm-fm` modem entry. The file is appended to, never rewritten, so several runs can share one file; each starts with its own `start` record. If the file cannot be opened the daemon says so in the journal and carries on without it; `pdn-ofdm` stops.

Writing never slows or disturbs the modem. If a write fails the log says so once and stops; the station carries on.

## What you get

Every line is one JSON object. These fields are on every line:

| Field | Meaning |
|---|---|
| `kind` | What the line is; the table below. |
| `utc` | Wall-clock time, UTC, to the millisecond: `2026-12-17T10:15:30.123Z`. |
| `t` | The station's own clock in seconds. It counts audio, so it never jumps; use it for gaps and ordering. |

Times that go with a burst (`expected_end_s`, `out_s`) are on the `t` clock. Numbers are rounded to three decimals. A field with nothing to say is left out rather than written as null.

| `kind` | When | Fields |
|---|---|---|
| `start` | Once, first | `schema`, `program`, `version`, `library`, `callsign`, `device`, `settings` (an object of name to text) |
| `queued` | A datagram was accepted for sending | `dir` (`tx`), `tag`, `to`, `protocol`, `bytes`, `report_wanted`, `priority`, `format`, `band` |
| `transmitted` | A burst left the transmitter | `dir` (`tx`), `tag`, `to`, `burst`, `format`, `band`, `rate_bps`, `airtime_s`, `out_s`, `reply_wait_typical_s`, `reply_wait_upper_s` |
| `dropped` | A datagram will not go out | `dir` (`tx`), `tag`, `reason` |
| `modem_sent` | The station sent a burst of its own: a report, identification, announcement or clash | `dir` (`tx`), `what`, `format`, `band` |
| `peer_failed` | Another station heard a burst from us and could not decode it | `dir` (`tx`), `to`, `tags` |
| `decoded` | A burst from another station decoded | `dir` (`rx`), `from`, `expected_end_s`, `datagrams`, `bytes`, `quality_db`, `addressing`, `for` |
| `failed` | A burst from another station was heard and not decoded, or lost | `dir` (`rx`), `from`, `expected_end_s`, `audio_lost`, `bursts_dropped` |
| `path_report` | A report came back about our path to a station | `dir` (`rx`), `from`, `recommended_format`, `recommended_band`, `failed` |
| `link_state` | What the station knows of a link changed | `address`, `located`, `format`, `band`, `rate_bps`, `recommended_rate_bps`, `datagram_room`, `burst_room`, `knowledge`, `age_s`, `gone`, `path_state`, `reply_wait_typical_s`, `reply_wait_upper_s` |
| `identification` | A station was heard identifying | `dir` (`rx`), `callsign`, `capability` |
| `identification_sent` | Our identification burst went on air | `dir` (`tx`) |
| `morse_sent` | Our Morse identification went on air | `dir` (`tx`), `text` |
| `channel_busy` | The channel became busy or clear | `busy` |
| `occupancy` | Every ten seconds of the station's clock | `minute` and `ten_minutes` (each `busy`, `own`, `others_read`, `unreadable`, as fractions of 1), `audio_lost`, `bursts_dropped` |
| `congestion` | The send queue to a station filled or drained | `address`, `writable` |
| `notice` | A line the station gave the operator | `text` |
| `end` | Once, last, when the log is closed cleanly | `audio_lost`, `bursts_dropped`, `key_up_leads` (per sender: `from_key`, `measured`, `unmeasured`, `min_ms`, `median_ms`, `max_ms`), `counts` (records written, by kind) |

Addresses are text: the callsign when it is printable, `*` for everyone, `key:` and eight hex digits when only the station's number is known, and `0x` and hex otherwise. `format` is the station's format number and `band` is its band, 0 (widest) to 7. `audio_lost` and `bursts_dropped` are counts since the station started, read when the line is written, so a rise between two lines is a loss.

A `decoded` line with `datagrams` of 0 carried nothing for you: a report or an announcement, or a data burst for another station. `quality_db` is the lowest of its datagrams' receive quality. A `failed` line says only that the burst was heard and not decoded; the station does not say why.

A transmit report is asked for with `report_wanted` on the `queued` line, and the answer is the `path_report` line that follows. Join them by time and address. A `congestion` or `dropped` line can come before its `queued` line, so do not rely on the order of those three.

## Join it to a track

The log has no position of its own. Record a track on a phone or from gpsd as GPX, and join afterwards by `utc`:

```
python3 scripts/ofdm-run-log.py run.jsonl --gpx drive.gpx --tolerance 5 --out summary
```

That writes `summary-bursts.csv` (one row per burst line, with the nearest track point's latitude, longitude and its distance in seconds) and `summary-minutes.csv` (counts, mean receive quality and mean busy share per minute; `no_payload` counts decoded bursts that carried nothing for you). A burst with no track point within `--tolerance` seconds (5 by default) gets empty position fields. Without `--gpx` the two files are written with no position. The phone's and the station's clocks need to agree to within the tolerance: set both from NTP.
