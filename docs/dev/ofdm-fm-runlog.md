# OFDM-FM run log

The `--runlog FILE` option of `pdn-ofdm` appends one JSON record per line, one per burst or attempt and one per occupancy report. `OfdmFmStationHost` writes it from its events, so the daemon can use the same schema later. Times are UTC in `utc`; the monotonic time is `mono` in seconds since the host was constructed. Null fields mean the host's events did not provide the figure.

| Field | Type | Meaning |
|---|---|---|
| `utc` | string | UTC time the record was written, `YYYY-MM-DDTHH:MM:SS.sssZ`. |
| `mono` | number | Monotonic seconds since the host was constructed. |
| `station` | string or null | This station's callsign, when it has one. |
| `address` | string or null | The other end's link address, or `everyone`; null for an identification or occupancy record. |
| `direction` | string | `rx`, `tx`, or `none` for occupancy. |
| `kind` | string | `decoded`, `failed`, `query`, `report`, `identification`, `transmitted`, `dropped`, or `occupancy`. |
| `format` | number or null | Standard format number of a transmitted burst, when known; null for a received burst, which the host's events do not give. |
| `low_hz` | number or null | Low edge of `format`, Hz. |
| `top_hz` | number or null | Top of `format`, Hz. |
| `rate_kbit_s` | number or null | Rate of `format` or of a transmitted burst in kbit/s. |
| `path_format` | number or null | Format the station's measured path is good for, from the station's Detail trace; not the received burst's format. |
| `airtime_s` | number or null | Burst airtime in seconds, when the event gives it. |
| `burst` | number or null | Burst number from a transmitted event. |
| `quality_db` | number or null | Mean received quality of a decoded or identification burst, dB. |
| `opening_quality_db` | number or null | A failed burst's opening quality, dB, when the station measured it. |
| `classification` | string or null | A failed burst's classification: `weaker-path`, `flutter`, `isolated-symbols`, `sudden`, `hit-at-start`, `too-ambitious`, or `unknown`. |
| `ptt` | boolean | True while the PTT is keyed at the event the record describes. |
| `tags` | array of numbers | Host tags carried by the burst or datagram. |
| `traffic_seqs` | array of numbers | 32-bit traffic sequence numbers the burst carried, when it carried traffic datagrams. |
| `callsign` | string | Identification record: the callsign sent or heard. |
| `reason` | string | Dropped record: `cancelled`, `link-closed`, `expired`, or `no-longer-fits`. |
| `recommended_format` | number or null | Record with a path report: the recommended format. |
| `report_failed` | boolean or null | Record with a path report: whether the far end reported a failed burst. |
| `at_s` | number | Occupancy record: the station's clock, seconds. |
| `busy`, `own`, `others`, `unreadable` | numbers | Occupancy record: shares of the last minute, 0 to 1. |
| `busy_10`, `own_10`, `others_10`, `unreadable_10` | numbers | Occupancy record: shares of the last ten minutes, 0 to 1. |
