#!/usr/bin/env python3
"""Summarise an OFDM-FM run log (JSON Lines) into per-burst and per-minute CSV files.

    ofdm-run-log.py run.jsonl [--gpx track.gpx] [--tolerance SECONDS] [--out PREFIX]

Writes PREFIX-bursts.csv and PREFIX-minutes.csv. With --gpx, each burst row gets the
latitude and longitude of the nearest track point by UTC, if one is within the tolerance.
"""
import argparse
import bisect
import csv
import json
import sys
import xml.etree.ElementTree as ET
from datetime import datetime, timezone

BURST_KINDS = {"transmitted", "decoded", "failed", "modem_sent", "path_report", "peer_failed"}


def parse_utc(text):
    return datetime.strptime(text, "%Y-%m-%dT%H:%M:%S.%fZ").replace(tzinfo=timezone.utc)


def read_log(path):
    records = []
    with open(path, encoding="ascii") as f:
        for number, line in enumerate(f, 1):
            line = line.strip()
            if not line:
                continue
            try:
                records.append(json.loads(line))
            except json.JSONDecodeError:
                print(f"{path}:{number}: skipped a line that is not JSON", file=sys.stderr)
    return records


def read_gpx(path):
    points = []
    for element in ET.parse(path).getroot().iter():
        if element.tag.endswith("}trkpt") or element.tag == "trkpt":
            when = None
            for child in element:
                if child.tag.endswith("time"):
                    when = child.text.strip()
            if when is None:
                continue
            when = when.replace("Z", "+00:00")
            stamp = datetime.fromisoformat(when)
            if stamp.tzinfo is None:
                stamp = stamp.replace(tzinfo=timezone.utc)
            points.append((stamp.timestamp(), float(element.get("lat")), float(element.get("lon"))))
    points.sort()
    return points


def nearest(points, stamps, when, tolerance):
    if not points:
        return None
    i = bisect.bisect_left(stamps, when)
    best = None
    for j in (i - 1, i):
        if 0 <= j < len(points):
            gap = abs(points[j][0] - when)
            if best is None or gap < best[0]:
                best = (gap, points[j])
    if best is None or best[0] > tolerance:
        return None
    return best[0], best[1][1], best[1][2]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("log")
    ap.add_argument("--gpx")
    ap.add_argument("--tolerance", type=float, default=5.0, help="seconds, default 5")
    ap.add_argument("--out", default="run", help="output prefix, default run")
    args = ap.parse_args()

    records = read_log(args.log)
    points = read_gpx(args.gpx) if args.gpx else []
    stamps = [p[0] for p in points]

    fields = ["utc", "t", "kind", "dir", "peer", "format", "band", "rate_bps", "airtime_s", "quality_db",
              "datagrams", "bytes", "failed", "gap_s", "lat", "lon"]
    minutes = {}
    with open(f"{args.out}-bursts.csv", "w", newline="", encoding="ascii") as out:
        w = csv.DictWriter(out, fieldnames=fields)
        w.writeheader()
        for r in records:
            kind = r.get("kind")
            when = parse_utc(r["utc"])
            minute = when.strftime("%Y-%m-%dT%H:%MZ")
            m = minutes.setdefault(minute, {"tx": 0, "decoded": 0, "no_payload": 0, "failed": 0, "quality": [], "busy": []})
            if kind == "transmitted":
                m["tx"] += 1
            elif kind == "decoded" and r.get("datagrams", 0) == 0:
                m["no_payload"] += 1
            elif kind == "decoded":
                m["decoded"] += 1
                if "quality_db" in r:
                    m["quality"].append(r["quality_db"])
            elif kind == "failed":
                m["failed"] += 1
            elif kind == "occupancy":
                m["busy"].append(r.get("minute", {}).get("busy", 0))
            if kind not in BURST_KINDS:
                continue
            row = {
                "utc": r["utc"], "t": r.get("t", ""), "kind": kind, "dir": r.get("dir", ""),
                "peer": r.get("from") or r.get("to") or "",
                "format": r.get("format", r.get("recommended_format", "")),
                "band": r.get("band", r.get("recommended_band", "")),
                "rate_bps": r.get("rate_bps", ""), "airtime_s": r.get("airtime_s", ""),
                "quality_db": r.get("quality_db", ""), "datagrams": r.get("datagrams", ""),
                "bytes": r.get("bytes", ""), "failed": r.get("failed", ""),
            }
            hit = nearest(points, stamps, when.timestamp(), args.tolerance) if points else None
            if hit:
                row["gap_s"], row["lat"], row["lon"] = round(hit[0], 3), hit[1], hit[2]
            w.writerow(row)

    with open(f"{args.out}-minutes.csv", "w", newline="", encoding="ascii") as out:
        w = csv.writer(out)
        w.writerow(["minute_utc", "transmitted", "decoded", "no_payload", "failed", "mean_quality_db", "mean_busy"])
        for minute in sorted(minutes):
            m = minutes[minute]
            q = round(sum(m["quality"]) / len(m["quality"]), 2) if m["quality"] else ""
            b = round(sum(m["busy"]) / len(m["busy"]), 3) if m["busy"] else ""
            w.writerow([minute, m["tx"], m["decoded"], m["no_payload"], m["failed"], q, b])
    return 0


if __name__ == "__main__":
    sys.exit(main())
