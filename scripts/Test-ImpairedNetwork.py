"""Exercise actual game instances through a seeded, bidirectional UDP relay."""
import argparse
from dataclasses import asdict, dataclass, replace
import heapq
import json
import math
import os
from pathlib import Path
import random
import selectors
import socket
import subprocess
import time


@dataclass(frozen=True)
class Link:
    delay_ms: float = 50
    jitter_ms: float = 20
    loss_percent: float = 1
    reorder_percent: float = 0
    reorder_ms: float = 50
    burst_every: float = 17
    burst_ms: float = 120
    bandwidth_mbps: float = 10


CLEAN = Link(jitter_ms=0, loss_percent=0, burst_every=0, burst_ms=0, bandwidth_mbps=0)
ASYM = (replace(CLEAN, delay_ms=20), replace(CLEAN, delay_ms=100))
PROFILES = {
    "legacy": (Link(), Link()),
    "balanced-100ms": (CLEAN, CLEAN),
    "asym-20-100": ASYM,
    "asym-100-20": ASYM[::-1],
    "jitter-30ms": (replace(CLEAN, jitter_ms=30),) * 2,
    **{f"stall-{ms}ms": (replace(CLEAN, burst_every=17, burst_ms=ms),) * 2 for ms in (300, 1000, 2500)},
    "bw-1mbps": (replace(CLEAN, delay_ms=0, bandwidth_mbps=1),) * 2,
}
DIRECTIONS = {"uplink": "client_to_host", "downlink": "host_to_client"}


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game-path", required=True)
    parser.add_argument("--mode", choices=("Network", "Flow", "Response", "MotionShadow", "FireStartup", "Equipment", "Input", "HeroCamp"), default="Flow")
    parser.add_argument("--published-plugin")
    parser.add_argument("--camp-stop", choices=("TwoBattles", "CampCut", "RewardCut", "Trade", "EndBattleCut", "EndWin", "Experience", "Playtest", "Expedition", "Stability"))
    parser.add_argument("--profile", choices=PROFILES, default="legacy",
                        help="balanced-100ms uses 50 ms each way; asymmetric names are uplink-downlink")
    parser.add_argument("--seed", type=int, default=20261110)
    for field in Link.__dataclass_fields__:
        flag = field.replace("_", "-")
        parser.add_argument("--" + flag, type=float)
        for direction in DIRECTIONS:
            parser.add_argument(f"--{direction}-{flag}", type=float)
    args = parser.parse_args(argv)
    if args.camp_stop and args.mode != "HeroCamp":
        parser.error("--camp-stop requires --mode HeroCamp")
    for field in Link.__dataclass_fields__:
        for prefix in ("", "uplink_", "downlink_"):
            value = getattr(args, prefix + field)
            if value is not None and (not math.isfinite(value) or value < 0 or
                                      field.endswith("_percent") and value > 100):
                parser.error(f"invalid {prefix}{field}: {value}")
    links = {}
    for (direction, key), preset in zip(DIRECTIONS.items(), PROFILES[args.profile]):
        values = asdict(preset)
        for field in values:
            for prefix in ("", direction + "_"):
                override = getattr(args, prefix + field)
                if override is not None:
                    values[field] = override
        if values["burst_every"] and values["burst_ms"] > values["burst_every"] * 1000:
            parser.error(f"{direction} burst duration exceeds its period")
        links[key] = Link(**values)
    return args, links


class Impairment:
    def __init__(self, link, rng):
        self.link = link
        self.rng = rng
        self.received = self.dropped = self.burst_dropped = self.forwarded = self.bytes = 0
        self.reorder_injected = self.reordered = self.last_forwarded = 0
        self.max_queue_ms = self.delay_total_ms = self.wire_free = 0.0
        self.max_relay_delay_ms = self.relay_delay_total_ms = 0.0

    def schedule(self, now, elapsed, size):
        self.received += 1
        link = self.link
        burst = link.burst_every > 0 and elapsed > link.burst_every and elapsed % link.burst_every < link.burst_ms / 1000
        if burst or self.rng.random() < link.loss_percent / 100:
            self.dropped += 1
            self.burst_dropped += int(burst)
            return None
        self.wire_free = (max(now, self.wire_free) + (size + 28) * 8 / (link.bandwidth_mbps * 1_000_000)
                          if link.bandwidth_mbps else now)
        propagation = max(0, link.delay_ms + self.rng.uniform(-link.jitter_ms, link.jitter_ms))
        extra = 0
        if link.reorder_percent and self.rng.random() < link.reorder_percent / 100:
            extra = link.reorder_ms
            self.reorder_injected += 1
        self.max_queue_ms = max(self.max_queue_ms, (self.wire_free - now) * 1000 + extra)
        return self.wire_free + (propagation + extra) / 1000

    def record_forward(self, serial, delay_ms, relay_delay_ms, size):
        self.forwarded += 1
        self.bytes += size
        self.reordered += int(serial < self.last_forwarded)
        self.last_forwarded = max(serial, self.last_forwarded)
        self.delay_total_ms += delay_ms
        self.relay_delay_total_ms += relay_delay_ms
        self.max_relay_delay_ms = max(self.max_relay_delay_ms, relay_delay_ms)

    def report(self):
        return {"received": self.received, "dropped": self.dropped, "burst_dropped": self.burst_dropped,
                "random_dropped": self.dropped - self.burst_dropped, "forwarded": self.forwarded,
                "bytes": self.bytes, "reorder_injected": self.reorder_injected, "reordered": self.reordered,
                "max_queue_ms": self.max_queue_ms, "max_relay_delay_ms": self.max_relay_delay_ms,
                "mean_relay_delay_ms": self.relay_delay_total_ms / self.forwarded if self.forwarded else None,
                "mean_injected_delay_ms": self.delay_total_ms / self.forwarded if self.forwarded else None}


def compare_movement(samples):
    # The first room runs without peer poses. Compare both runs against local P1.
    baseline = samples["host"][0]["transitions"]
    result = {}
    for role, peer in (("host", "client"), ("client", "host")):
        local, linked = samples[role]
        if not local["LocalControl"] or linked["LocalControl"]:
            raise ValueError("Expected local control followed by linked practice")
        runs = []
        for sample in (local, linked):
            changes = sample["transitions"]
            same = len(changes) == len(baseline) and all(
                all(a[key] == b[key] for key in ("state", "air", "tookOff"))
                for a, b in zip(changes, baseline))
            delta = {key: max(abs(a[key] - b[key]) for a, b in zip(changes, baseline))
                     for key in ("steps", "Energy", "SprintCD")} if same else None
            if same:
                # PlayerNormal allows sprint once SprintCD <= 0. The native timer keeps decreasing.
                delta["RemainingCooldown"] = max(abs(max(0, a["SprintCD"]) - max(0, b["SprintCD"]))
                                                 for a, b in zip(changes, baseline))
            runs.append({"SameTransitions": same, "MaxAbsoluteDelta": delta})

        # Source steps are distinct sampled animations, not rendered frame counts.
        visible = set(linked["visibleSteps"])
        changes = samples[peer][1]["transitions"]
        actions = []
        for i, start in enumerate(changes):
            state = start["state"]
            if start["tookOff"]:
                name = "Jump"
                end = next((t for t in changes[i+1:] if not t["air"]), None)
            elif state in ("Sprint", "Fly") and (not i or changes[i-1]["state"] != state):
                name = state
                end = next((t for t in changes[i+1:] if t["state"] != state), None)
            else:
                continue
            if end is None:
                break
            steps = range(start["steps"], end["steps"])
            shown = (set(linked["visibleFlight"]) if name == "Fly" else visible).intersection(steps)
            actions.append({"Action": name, "Start": steps.start, "EndExclusive": steps.stop,
                            "VisibleSteps": len(shown), "FirstVisibleStep": min(shown, default=None)})
            if name == "Fly":
                received = set(linked["receivedFlight"]).intersection(steps)
                actions[-1].update(ReceivedSteps=len(received), FirstReceivedStep=min(received, default=None),
                                   ReceivedNotShown=sorted(received - shown))
        result[role] = {"Runs": runs, "PeerActions": actions}
    return result


def main():
    args, links = parse_args()
    root = Path(__file__).resolve().parent.parent
    report_dir = root / ".cache" / ("impaired-" + args.mode.lower() + "-" + time.strftime("%Y%m%d-%H%M%S"))
    report_dir.mkdir()
    rng = random.Random(args.seed)
    directions = {key: Impairment(link, rng if args.profile == "legacy" else random.Random(args.seed + i))
                  for i, (key, link) in enumerate(links.items())}
    queue = []
    client = None
    host = ("127.0.0.1", 17777)
    serial = icmp_resets = 0
    game_report = report_dir / "game-report.json"
    relay_error = None
    env = dict(os.environ, THOIFNET_TEST_REMOTE_PORT="17778")
    timeout_seconds = "900" if args.mode in ("Equipment", "Input") or args.camp_stop else "250"
    movement = args.mode == "Network" and env.get("THOIFNET_MOVEMENT_PILOT") == "1"
    if movement:
        timeout_seconds = "110"
    command = ["pwsh", "-NoProfile", "-File", str(root / "scripts" / "Test-Game.ps1"),
               "-GamePath", args.game_path, "-Mode", args.mode, "-TimeoutSeconds", timeout_seconds,
               "-ReportPath", str(game_report), "-RunRoot", str(report_dir / "instances")]
    if movement:
        command.extend(("-Width", "1280"))
    if args.camp_stop:
        command.extend(("-CampStop", args.camp_stop))
    if args.published_plugin:
        command.extend(("-PublishedPlugin", str(Path(args.published_plugin).resolve(strict=True))))
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as relay, selectors.DefaultSelector() as selector, (report_dir / "game.log").open("w", encoding="utf-8") as log:
        relay.bind(("127.0.0.1", 17778))
        relay.setblocking(False)
        selector.register(relay, selectors.EVENT_READ)
        process = subprocess.Popen(command, env=env, stdout=log, stderr=subprocess.STDOUT,
                                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        started = time.monotonic()
        try:
            while process.poll() is None or queue:
                now = time.monotonic()
                while queue and queue[0][0] <= now:
                    due, sequence, payload, target, direction, received_at = heapq.heappop(queue)
                    relay.sendto(payload, target)
                    directions[direction].record_forward(sequence, (due - received_at) * 1000,
                                                         (time.monotonic() - received_at) * 1000, len(payload))
                timeout = max(0, min(.01, queue[0][0] - now)) if queue else .01
                for _ in selector.select(timeout):
                    while True:
                        try:
                            payload, source = relay.recvfrom(65535)
                        except BlockingIOError:
                            break
                        except ConnectionResetError as error:
                            if getattr(error, "winerror", None) != 10054:
                                raise
                            icmp_resets += 1
                            break
                        if source == host:
                            target, direction = client, "host_to_client"
                        else:
                            client = source
                            target, direction = host, "client_to_host"
                        if target is None:
                            continue
                        now = time.monotonic()
                        due = directions[direction].schedule(now, now - started, len(payload))
                        if due is not None:
                            serial += 1
                            heapq.heappush(queue, (due, serial, payload, target, direction, now))
        except OSError as error:
            relay_error = error
        finally:
            # The game harness owns the save locks. Let its cleanup run even if the relay fails.
            process.wait()
    stats = {key: value.report() for key, value in directions.items()}
    data = json.loads(game_report.read_text(encoding="utf-8-sig")) if game_report.exists() else None
    report = {"GamePassed": process.returncode == 0 and data is not None and relay_error is None,
              "Mode": args.mode, "ClosedEndpointIcmp": icmp_resets,
              "RelayError": str(relay_error) if relay_error else None,
              "Profile": args.profile, "Parameters": {key: asdict(link) for key, link in links.items()},
              "Seed": args.seed, "Directions": stats, "Game": data}
    if report["GamePassed"] and movement and env.get("THOIFNET_MOVEMENT_CASE") == "compare":
        samples = {}
        for role in ("host", "client"):
            with (report_dir / "instances" / role / "unity.log").open(encoding="utf-8", errors="replace") as log:
                samples[role] = [json.loads(line.split("PILOT comparison ", 1)[1])
                                 for line in log if "PILOT comparison " in line]
        comparison = compare_movement(samples)
        report["MovementComparison"] = comparison
        report["GamePassed"] = all(
            all(run["SameTransitions"] for run in side["Runs"]) and
            len(side["PeerActions"]) == 5 and all(action["VisibleSteps"] for action in side["PeerActions"])
            for side in comparison.values())
    if links["client_to_host"] == links["host_to_client"]:
        link = links["client_to_host"]
        report.update(OneWayDelayMs=link.delay_ms, JitterMs=link.jitter_ms, LossPercent=link.loss_percent,
                      BandwidthMbitPerDirection=link.bandwidth_mbps, BurstEverySeconds=link.burst_every,
                      BurstDurationMs=link.burst_ms)
    (report_dir / "report.json").write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print("Impaired network report: " + str(report_dir / "report.json"), flush=True)
    print(json.dumps({"GamePassed": report["GamePassed"], "Directions": stats}), flush=True)
    if relay_error:
        raise relay_error
    return process.returncode or int(not report["GamePassed"])


if __name__ == "__main__":
    raise SystemExit(main())
