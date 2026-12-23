# OFDM-FM notes

Status: current as of 2026-12-22. Describes the notes on the adaptive OFDM-FM station, `"mode": "ofdm-fm"`. The modem is the M0LTE.OfdmFm package; this repository keeps the station host, `src/Packet.SoundModem/Modems/OfdmFmStation/`, the daemon's wrapper and the `pdn-ofdm` tool. The user guide is at https://m0lte.github.io/M0LTE.OfdmFm/.

| | |
|---|---|
| [adaptation-protocol.md](adaptation-protocol.md) | A pointer: the protocol moved with the modem to M0LTE.OfdmFm. |
| [host-interface.md](host-interface.md) | The design history of the interface the modem offers its host (#822, #841). |
| [link-tuneables.md](link-tuneables.md) | A design for the modem driving the link layer's tuneables (#1002). |
| [ofdm-fm.station.json](ofdm-fm.station.json) | An example station file for carrier sense from the radio; [carrier-sense.md](../carrier-sense.md) has the background. |
| [../ofdm-fm-runlog.md](../ofdm-fm-runlog.md) | The fields of the per-burst run log. |

The records of the eight fixed `ofdm-fm-*` modes, removed in 0.124.0, are in [archive/ofdm-fm-fixed-modes](../archive/ofdm-fm-fixed-modes/README.md).
