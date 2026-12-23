# The fixed OFDM-FM modes

Status: a record, checked 2026-12-23. Describes the design notes and on-air records of the fixed OFDM-FM modes, which have left this repository.

Design notes and on-air records for the eight fixed `ofdm-fm-*` modes, removed in 0.124.0. Their code is in this repository's history: `src/Packet.SoundModem/Modems/OfdmFm/` and `tools/Packet.SoundModem.OfdmFmLab`. The adaptive station, `"mode": "ofdm-fm"`, is a different modem; see [docs/dev/ofdm-fm](../../ofdm-fm/README.md).

| | |
|---|---|
| [profile-set.md](profile-set.md) | The presets, and what each one measured. |
| [preset-design.md](preset-design.md) | How the 8 kHz preset was arrived at, on air. |
| [receiver-findings.md](receiver-findings.md) | What was tried on the receive path, the rate ladder, the margin measure and the decode cost. |
| [clock-tracking.md](clock-tracking.md) | The sample-clock losses between two sound cards, and the receive path that fixed them. |
| [on-air-plan.md](on-air-plan.md) | The pre-flight plan. |
| [on-air-campaign.md](on-air-campaign.md) | The bench, the stages as they ran and the rig faults. |
| [bandwidth-and-frame-length.md](bandwidth-and-frame-length.md) | Sizing a preset to the measured audio path. |
| [geometry-signalling.md](geometry-signalling.md) | The carrier layout in the burst header. |
| [missing-frames-under-load.md](missing-frames-under-load.md) | Frames logged as sent that were never heard. |
