"""Summarize one or more Test-Gate8.ps1 run directories."""

import argparse
import hashlib
import json
import math
from pathlib import Path


def read(path):
    return json.loads(path.read_bytes())


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def summarize(path):
    case = read(path)
    case["Case"] = path.parent.name
    if not case["Accepted"]:
        return case
    report = path.with_name("report.json")
    roles = read(report)
    if {role["Role"] for role in roles} != {"host", "client"} or not all(
        role["Passed"] and role["FormalSavesUnchanged"] for role in roles
    ):
        raise ValueError(f"Invalid accepted run: {report}")
    case["ReportSha256"] = sha256(report)
    case["Roles"] = {}
    for role in roles:
        installed = Path(role["GameRoot"]) / "BepInEx/plugins/THOIFNet"
        for file, expected in case["DllSha256"].items():
            if sha256(installed / file) != expected:
                raise ValueError(f"Installed DLL mismatch: {installed / file}")
        raw = Path(role["LatestRun"]) / "wp0.json"
        capture = read(raw)
        if capture["TestModSha256"] != case["DllSha256"]["THOIFNet.dll"]:
            raise ValueError(f"Capture DLL mismatch: {raw}")
        switches = {name: capture.get(name, False) for name in ("B11aOff", "B11bOff")}
        if switches != {"B11aOff": case["Variant"] == "b11a-off", "B11bOff": case["Variant"] == "b11b-off"}:
            raise ValueError(f"Unexpected B11 switches: {raw}")
        marks = {mark["Name"]: mark["Tick"] for mark in capture["Marks"]}
        label = "dense-hero" if case["Scene"] == "hero" else "dense-boss"
        start, end = (marks[f"{label}.{boundary}"] for boundary in ("start", "ready"))
        frames = [f for f in capture["Frames"] if start <= f["Tick"] - f["Wall"] and f["Tick"] < end and f["Wall"] > 0]
        scale = 1000 / capture["Frequency"]
        peak = max(frames, key=lambda row: row["Wall"])

        def stats(values):
            ordered = sorted(values)
            return {key: round(ordered[math.ceil(len(ordered) * percentile) - 1], 4)
                    for key, percentile in (("P95", .95), ("P99", .99), ("Max", 1))}

        events = [{**event, "FromWindowStartMs": round((event["Start"] - start) * scale, 4),
                   "SharedQpcTick": event["Start"] + capture["SharedClockOffset"],
                   "DurationMs": round((event["End"] - event["Start"]) * scale, 4)}
                  for event in capture["Segments"] if event["Name"].startswith(("Capture.", "B11a."))]
        collision = {}
        if capture.get("B11Audit"):
            keys = ("CollisionQueries", "CollisionCacheHits", "CollisionBindings", "CollisionLifetimes")
            collision = {key: sum(f[key] for f in frames) for key in keys}
            allocations = [f["CollisionAllocationBytes"] for f in frames]
            collision["CollisionAllocationBytes"] = sum(allocations) if min(allocations) >= 0 else None
        guard = Path(role["FormalSaveGuard"])
        before, after = (read(guard / f"{when}.json") for when in ("before", "after"))
        if before != after:
            raise ValueError(f"Formal save fingerprints disagree: {guard}")
        case["Roles"][role["Role"]] = {
            "RawCapture": str(raw),
            "RawCaptureSha256": sha256(raw),
            "UnityLogSha256": sha256(Path(role["Directory"]) / "unity.log"),
            "FormalSaves": {row["Name"]: row["Sha256"].lower() for row in before},
            "Environment": capture["Environment"],
            "Frequency": capture["Frequency"],
            "B11Switches": switches,
            "Frames": len(frames),
            "WindowMs": round((end - start) * scale, 4),
            "WallFrameMs": stats(f["Wall"] * scale for f in frames),
            "Entities": stats(f["Entities"] for f in frames),
            "GcCollections": [sum(f[f"Gc{generation}"] for f in frames) for generation in range(3)],
            "Peak": {**peak, "FromWindowStartMs": round((peak["Tick"] - start) * scale, 4),
                     "SharedQpcTick": peak["Tick"] + capture["SharedClockOffset"],
                     "WallMs": round(peak["Wall"] * scale, 4)},
            "Events": events,
            "CollisionAudit": collision,
        }
    return case


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("runs", nargs="+", type=Path)
    args = parser.parse_args()
    result = {root.name: [summarize(path) for path in sorted(root.glob("*/case.json"))] for root in args.runs}
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
