"""Summarize Test-WP0.ps1 captures without pooling frames across repetitions."""

import argparse
from bisect import bisect_left
from fractions import Fraction
import hashlib
import json
import math
import statistics
from pathlib import Path


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def align_clock(data):
    offset, frequency = data["SharedClockOffset"], data["Frequency"]

    def seconds(tick):
        return Fraction(tick + offset, frequency)

    data["Started"] = seconds(data["Started"])
    for rows in ("Marks", "Frames"):
        for row in data[rows]:
            row["Tick"] = seconds(row["Tick"])
    for row in data["Segments"]:
        row["Start"], row["End"] = seconds(row["Start"]), seconds(row["End"])


def distribution(values):
    if not values:
        return None
    ordered = sorted(values)
    return {
        "N": len(ordered),
        "Min": ordered[0],
        "P50": ordered[math.ceil(.50 * len(ordered)) - 1],
        "P95": ordered[math.ceil(.95 * len(ordered)) - 1],
        "P99": ordered[math.ceil(.99 * len(ordered)) - 1],
        "Max": ordered[-1],
        "Median": statistics.median(ordered),
        "SampleStdDev": statistics.stdev(ordered) if len(ordered) > 1 else None,
    }


def window(data, start, end, before_tick, before, after):
    frequency = data["Frequency"]
    all_frames = data["Frames"]
    first = bisect_left(all_frames, start, key=lambda row: row["Tick"])
    last = bisect_left(all_frames, end, key=lambda row: row["Tick"])
    frames = [row for row in all_frames[first:last + 1] if row["Wall"] > 0]
    wall = [row["Wall"] * 1000 / frequency for row in frames]
    allocation = [row["AllocatedBytes"] for row in frames if row["AllocatedBytes"] >= 0]
    seconds = sum(wall) / 1000
    traffic = None
    if after is not None:
        before = before or [0] * len(after)
        traffic_seconds = float(end - before_tick)
        traffic = {
            "Seconds": traffic_seconds,
            "StartsBeforeOperationMs": float(start - before_tick) * 1000,
            "Channels": [
                {"Delivery": "Unreliable" if i == 0 else "ReliableOrdered",
                 "Channel": max(0, i - 1), "SendBytesPerSecond": (after[2 * i] - before[2 * i]) / traffic_seconds,
                 "ReceiveBytesPerSecond": (after[2 * i + 1] - before[2 * i + 1]) / traffic_seconds}
                for i in range(len(after) // 2)
            ]
        }

    return {
        "LocalReadyMs": float(end - start) * 1000,
        "WallFrameMs": distribution(wall),
        "UnityFrameMs": distribution([row["UnityMs"] for row in frames]),
        "FramesOver16_7Ms": sum(ms > 16.7 for ms in wall),
        "FramesOver33Ms": sum(ms > 33 for ms in wall),
        "MainThreadAllocatedBytesPerSecond": sum(allocation) / seconds if len(allocation) == len(frames) and seconds else None,
        "GcCollectionsByGeneration": [sum(row[f"Gc{gen}"] for row in frames) for gen in range(3)],
        "ResidentBytes": distribution([row["ResidentBytes"] for row in frames]),
        "Entities": distribution([row["Entities"] for row in frames]),
        "ReplicaCreateMsPerFrame": distribution([row["ReplicaCreateMs"] for row in frames]),
        "ReplicaDestroySchedulingMsPerFrame": distribution([row["ReplicaDestroy"] * 1000 / frequency for row in frames]),
        "ReliableBacklogPeak": max((row["ReliableBacklog"] for row in frames), default=None),
        "Traffic": traffic,
        "Segments": [
            {"Name": row["Name"], "Frame": row["Frame"], "Ms": float(row["End"] - row["Start"]) * 1000}
            for row in data["Segments"] if start <= row["Start"] and row["End"] <= end and not row["Name"].startswith("Replica.")
        ],
    }


def elevator(data, origin, anchor):
    frequency = data["Frequency"]
    frames = [{"Offset": row["Number"] - origin,
               **{key + "Ms": row[key] * 1000 / frequency for key in ("Wall", "Update", "LateUpdate", "ResourceUpdate", "ResourceCallbacks")},
               **{key: row[key] for key in ("ResourceCallbackCalls", "Gc0", "Gc1", "Gc2")}}
              for row in data["Frames"] if abs(row["Number"] - origin) <= 60]
    return {
        "Anchor": anchor,
        "AnchorFrame": origin,
        "WindowComplete": [row["Offset"] for row in frames] == list(range(-60, 61)),
        "Frames": frames,
        "Callbacks": [{"Name": row["Name"], "Offset": row["Frame"] - origin, "Ms": float(row["End"] - row["Start"]) * 1000}
                      for row in data["Segments"] if abs(row["Frame"] - origin) <= 60 and not row["Name"].startswith("Replica.")],
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("test_dll", type=Path)
    parser.add_argument("--startup-source", type=Path)
    args = parser.parse_args()
    mod = sha256(args.test_dll)
    scenarios = ["room", "camp", "boss-in", "boss-out", "retry", "pause-settings", "leave", "dense-boss",
                 *[f"{direction}-{i}" for i in range(1, 11) for direction in ("equipment", "compass")]]
    records, attempts, elevator_runs = [], [], []
    inputs = [(args.source, (("expedition", scenarios), ("settlement", ["settlement"])))]
    if args.startup_source:
        inputs.append((args.startup_source, (("startup-cold", []), ("startup-warm", []))))
    for folder, flows in [(folder, flows) for source, flows in inputs for folder in sorted(source.glob("round-*"))]:
        for name, expected in flows:
            report = folder / f"{name}.json"
            if not report.exists():
                continue
            roles = read(report)
            attempt = {
                "Round": int(folder.name.removeprefix("round-")), "Flow": name, "TestModSha256": mod,
                "FormalSavesUnchanged": all(role["FormalSavesUnchanged"] for role in roles),
                "Passed": all(role["Passed"] for role in roles),
                "Roles": {role["Role"]: {key: role[key] for key in ("ExitCode", "Timeout", "MissingMarkers", "BattleErrors")} for role in roles},
            }
            attempts.append(attempt)
            for role in roles:
                installed = Path(role["GameRoot"]) / "BepInEx/plugins/THOIFNet/THOIFNet.dll"
                if sha256(installed) != mod:
                    raise ValueError(f"Installed test DLL mismatch: {installed}")
                guard = Path(role["FormalSaveGuard"])
                for when in ("before", "after"):
                    attempt["FormalSaves" + when.title()] = {f["Name"]: f["Sha256"].lower() for f in read(guard / f"{when}.json")}
            if any(not role["LatestRun"] for role in roles):
                continue
            raw = [Path(role["LatestRun"]) / "wp0.json" for role in roles]
            if not all(path.is_file() for path in raw):
                continue
            data = {role["Role"]: read(path) for role, path in zip(roles, raw)}
            if any(run["TestModSha256"].lower() != mod or run["Scenario"] != name for run in data.values()):
                raise ValueError(f"Capture provenance mismatch: {report}")
            attempt["RawCaptureSha256"] = {role["Role"]: sha256(path) for role, path in zip(roles, raw)}
            for run in data.values():
                align_clock(run)
            marks = {role: {mark["Name"]: mark["Tick"] for mark in run["Marks"]} for role, run in data.items()}
            traffic = {role: {mark["Name"]: mark["Traffic"] for mark in run["Traffic"]} for role, run in data.items()}
            for scenario in [*expected, "startup"]:
                start_name, end_name = scenario + ".start", scenario + ".ready"
                if any(end_name not in role for role in marks.values()):
                    continue
                if scenario == "startup":
                    starts = {role: data[role]["Started"] for role in data}
                else:
                    starts = {role: role_marks[start_name] for role, role_marks in marks.items() if start_name in role_marks}
                if not starts:
                    continue
                shared = max(starts.values()) if scenario == "camp" else min(starts.values())
                ends = {role: role_marks[end_name] for role, role_marks in marks.items()}
                pair_ms = float(max(ends.values()) - shared) * 1000
                record = {"Round": attempt["Round"], "TestModSha256": mod, "Scenario": scenario,
                          "GameRunPassed": attempt["Passed"], "BothReadyMs": pair_ms, "Roles": {}}
                if scenario == "startup":
                    record["Scenario"] = {"expedition": "startup-first-deployment", "settlement": "startup-immediate-relaunch"}.get(name, name)
                for role, run in data.items():
                    if start_name in traffic[role]:
                        before = traffic[role][start_name]
                        before_tick = starts[role]
                    else:
                        candidates = [(tick, key) for key, tick in marks[role].items() if tick <= shared and traffic[role][key] is not None]
                        before_tick, before_key = max(candidates) if candidates else (shared, None)
                        before = traffic[role][before_key] if before_key else None
                    after = traffic[role][end_name]
                    record["Roles"][role] = window(run, shared, ends[role], before_tick, before, after)
                records.append(record)
            if all("elevator.ready" in role for role in marks.values()):
                host = data["host"]
                playable = {role: next(mark for mark in run["Marks"] if mark["Name"] == "elevator.ready")
                            for role, run in data.items()}
                departure = marks["host"]["elevator.start"]
                callback = next((s for s in host["Segments"] if s["Name"] == "离场演出结束"
                                 and departure <= s["Start"] <= playable["host"]["Tick"]), None)
                run_windows = {"Round": attempt["Round"], "TestModSha256": mod, "GameRunPassed": attempt["Passed"],
                               "FirstPlayable": {role: elevator(run, playable[role]["Frame"], "FirstPlayableFrame")
                                                 for role, run in data.items()}, "ExitAnimation": None}
                if callback:
                    guest_at_anchor = min(data["client"]["Frames"], key=lambda row: abs(row["Tick"] - callback["Start"]))
                    run_windows["ExitAnimation"] = {
                        "host": elevator(host, callback["Frame"], "HeroModePerformance.离场演出结束"),
                        "client": elevator(data["client"], guest_at_anchor["Number"], "HostAnchorSameClock"),
                    }
                elevator_runs.append(run_windows)
            attempt["Environment"] = {role: run["Environment"] for role, run in data.items()}
    dispersion = {}
    for scenario in sorted({record["Scenario"] for record in records if record["GameRunPassed"]}):
        matching = [record for record in records if record["Scenario"] == scenario and record["GameRunPassed"]]
        dispersion[scenario] = {"BothReadyMs": distribution([record["BothReadyMs"] for record in matching])}
        for role in ("host", "client"):
            rows = [record["Roles"][role] for record in matching]
            metrics = {
                field: distribution([row[field] for row in rows if row[field] is not None])
                for field in ("LocalReadyMs", "FramesOver16_7Ms", "FramesOver33Ms",
                              "MainThreadAllocatedBytesPerSecond", "ReliableBacklogPeak")
            }
            for field in ("WallFrameMs", "UnityFrameMs", "ResidentBytes", "Entities", "ReplicaCreateMsPerFrame",
                          "ReplicaDestroySchedulingMsPerFrame"):
                metrics[field] = {key: distribution([row[field][key] for row in rows if row[field]])
                                  for key in ("P50", "P95", "P99", "Max")}
            metrics["GcCollectionsByGeneration"] = [distribution([row["GcCollectionsByGeneration"][gen] for row in rows])
                                                   for gen in range(3)]
            net = [row["Traffic"]["Channels"] for row in rows if row["Traffic"]]
            if net:
                metrics["Traffic"] = [
                    {"Channel": channel["Channel"], "Delivery": channel["Delivery"],
                     **{key: distribution([channels[i][key] for channels in net])
                        for key in ("SendBytesPerSecond", "ReceiveBytesPerSecond")}}
                    for i, channel in enumerate(net[0])
                ]
            dispersion[scenario][role] = metrics
    round_trips = [sum(record["BothReadyMs"] for record in records if record["Round"] == attempt["Round"] and
                      record["Scenario"].startswith(("equipment-", "compass-")))
                   for attempt in attempts if attempt["Passed"] and attempt["Flow"] == "expedition" and
                   sum(record["Round"] == attempt["Round"] and record["Scenario"].startswith(("equipment-", "compass-"))
                       for record in records) == 20]
    dispersion["compass-equipment-10-round-trips"] = {"SumOf20OperationToBothReadyMs": distribution(round_trips)}
    args.output.mkdir(parents=True, exist_ok=True)
    for filename, payload in (
        ("baseline.json", {"TestModSha256": mod, "Runs": records, "Dispersion": dispersion}),
        ("elevator-frames.json", {"TestModSha256": mod, "Runs": elevator_runs}),
        ("attempts.json", {"TestModSha256": mod, "Runs": attempts}),
    ):
        (args.output / filename).write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
