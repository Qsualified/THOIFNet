"""Exercise actual game instances through a seeded, bidirectional UDP relay."""
import argparse
from contextlib import ExitStack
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
    parser.add_argument("--width", type=int, help="16:9 game width, e.g. 1280 for 720p")
    parser.add_argument("--timeout-seconds", type=int, help="Override the Test-Game.ps1 scenario timeout")
    parser.add_argument("--relay-reconnect", action="store_true",
                        help="Impair the swapped-host reconnect on a separate UDP relay")
    parser.add_argument("--timeout-cut", action="store_true",
                        help="Drop all original-session packets after both 6g-cut peers are ready, then require two timeouts")
    parser.add_argument("--camp-stop", choices=("TwoBattles", "CampCut", "RewardCut", "Trade", "EndBattleCut", "EndWin", "Experience", "Playtest", "Expedition", "Stability"),
                        help="Omit for HeroCamp Phase 6 with THOIFNET_PHASE6_OBS=1 and THOIFNET_PHASE6_SCENARIO set")
    parser.add_argument("--profile", choices=PROFILES, default="legacy",
                        help="balanced-100ms uses 50 ms each way; asymmetric names are uplink-downlink")
    parser.add_argument("--seed", type=int, default=20261110)
    for field in Link.__dataclass_fields__:
        flag = field.replace("_", "-")
        parser.add_argument("--" + flag, type=float)
        for direction in DIRECTIONS:
            parser.add_argument(f"--{direction}-{flag}", type=float)
    args = parser.parse_args(argv)
    if args.width is not None and (args.width <= 0 or args.width % 16):
        parser.error("--width must be a positive multiple of 16 for an integer 16:9 height")
    if args.timeout_seconds is not None and args.timeout_seconds <= 0:
        parser.error("--timeout-seconds must be positive")
    if args.camp_stop and args.mode != "HeroCamp":
        parser.error("--camp-stop requires --mode HeroCamp")
    if args.timeout_cut and not args.relay_reconnect:
        parser.error("--timeout-cut requires --relay-reconnect")
    if args.relay_reconnect:
        scenario = "6g-cut" if args.timeout_cut else "6g-effects"
        if (args.mode != "HeroCamp" or os.environ.get("THOIFNET_PHASE6_OBS") != "1" or
                os.environ.get("THOIFNET_PHASE6_SCENARIO") != scenario or os.environ.get("THOIFNET_PARITY") == "camp"):
            parser.error(f"--relay-reconnect requires HeroCamp Phase 6 scenario {scenario} without camp parity")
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
        self.cut = False
        self.cut_dropped = 0
        self.reorder_injected = self.reordered = self.last_forwarded = 0
        self.max_queue_ms = self.delay_total_ms = self.wire_free = 0.0
        self.max_relay_delay_ms = self.relay_delay_total_ms = 0.0

    def drop_if_cut(self):
        if not self.cut:
            return False
        self.dropped += 1
        self.cut_dropped += 1
        return True

    def schedule(self, now, elapsed, size):
        self.received += 1
        if self.drop_if_cut():
            return None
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
                "random_dropped": self.dropped - self.burst_dropped - self.cut_dropped, "forwarded": self.forwarded,
                "bytes": self.bytes, "reorder_injected": self.reorder_injected, "reordered": self.reordered,
                "max_queue_ms": self.max_queue_ms, "max_relay_delay_ms": self.max_relay_delay_ms,
                "mean_relay_delay_ms": self.relay_delay_total_ms / self.forwarded if self.forwarded else None,
                "mean_injected_delay_ms": self.delay_total_ms / self.forwarded if self.forwarded else None}


def compare_movement(samples):
    # The first room runs without peer poses. Compare both runs against local P1.
    if any(len(samples.get(role, ())) != 2 for role in ("host", "client")):
        raise ValueError("Expected one local and one linked movement sample per role")
    baseline = samples["host"][0]["transitions"]
    if not baseline:
        raise ValueError("Missing local movement baseline")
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


def movement_passed(comparison):
    expected = ["Jump", "Jump", "Jump", "Sprint", "Fly"]
    for role in ("host", "client"):
        side = comparison.get(role)
        if not side or len(side["Runs"]) != 2 or not all(run["SameTransitions"] for run in side["Runs"]):
            return False
        actions = side["PeerActions"]
        if [action["Action"] for action in actions] != expected or any(action["VisibleSteps"] <= 0 for action in actions):
            return False
    return True


class RelaySession:
    def __init__(self, host_port, relay_port, links, profile, seed):
        self.host = ("127.0.0.1", host_port)
        self.relay_port = relay_port
        self.client = None
        self.icmp_resets = 0
        self.seed = seed
        rng = random.Random(seed)
        self.directions = {name: Impairment(link, rng if profile == "legacy" else random.Random(seed + i))
                           for i, (name, link) in enumerate(links.items())}

    def stats(self):
        return {name: direction.report() for name, direction in self.directions.items()}


def timeout_cut_roles(data):
    """Count only timeouts observed after arming the cut, never a voluntary leave."""
    roles = []
    for side in data or []:
        markers = side["Markers"]
        armed = next((i for i, line in enumerate(markers) if '"name":"timeoutCut"' in line), None)
        if (armed is not None and not any('"name":"guestLeave"' in line for line in markers) and
                any(line.rstrip().endswith("Peer disconnected: Timeout") for line in markers[armed + 1:])):
            roles.append(side["Role"])
    return roles


def main():
    args, links = parse_args()
    root = Path(__file__).resolve().parent.parent
    report_dir = root / ".cache" / ("impaired-" + args.mode.lower() + "-" + time.strftime("%Y%m%d-%H%M%S"))
    report_dir.mkdir()
    initial = RelaySession(17777, 17778, links, args.profile, args.seed)
    sessions = [initial]
    queue = []
    serial = 0
    game_report = report_dir / "game-report.json"
    relay_error = None
    env = dict(os.environ, THOIFNET_TEST_REMOTE_PORT=str(initial.relay_port))
    env.pop("THOIFNET_TEST_RECONNECT_HOST_PORT", None)
    env.pop("THOIFNET_TEST_RECONNECT_RELAY_PORT", None)
    env.pop("THOIFNET_TEST_TIMEOUT_CUT_MARKER", None)
    cut_marker = report_dir / "timeout-cut.ready"
    cut_at = None
    if args.timeout_cut:
        env["THOIFNET_TEST_TIMEOUT_CUT_MARKER"] = str(cut_marker)
    if args.relay_reconnect:
        reconnect = RelaySession(17779, 17780, links, args.profile, args.seed + 2)
        sessions.append(reconnect)
        env["THOIFNET_TEST_RECONNECT_HOST_PORT"] = str(reconnect.host[1])
        env["THOIFNET_TEST_RECONNECT_RELAY_PORT"] = str(reconnect.relay_port)
    movement = args.mode == "Network" and env.get("THOIFNET_MOVEMENT_PILOT") == "1"
    width = args.width
    if movement and width is None:
        width = 1280
    timeout_seconds = args.timeout_seconds
    if timeout_seconds is None:
        timeout_seconds = 900 if args.mode in ("Equipment", "Input") or args.camp_stop else 250
        if movement:
            timeout_seconds = 110
    command = ["pwsh", "-NoProfile", "-File", str(root / "scripts" / "Test-Game.ps1"),
               "-GamePath", args.game_path, "-Mode", args.mode, "-TimeoutSeconds", str(timeout_seconds),
               "-ReportPath", str(game_report), "-RunRoot", str(report_dir / "instances")]
    if width is not None:
        command.extend(("-Width", str(width)))
    if args.camp_stop:
        command.extend(("-CampStop", args.camp_stop))
    if args.published_plugin:
        command.extend(("-PublishedPlugin", str(Path(args.published_plugin).resolve(strict=True))))
    with ExitStack() as sockets, selectors.DefaultSelector() as selector, (report_dir / "game.log").open("w", encoding="utf-8") as log:
        for session in sessions:
            relay = sockets.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
            relay.bind(("127.0.0.1", session.relay_port))
            relay.setblocking(False)
            selector.register(relay, selectors.EVENT_READ, session)
        process = subprocess.Popen(command, env=env, stdout=log, stderr=subprocess.STDOUT,
                                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        started = time.monotonic()
        try:
            while process.poll() is None or queue:
                now = time.monotonic()
                if args.timeout_cut and cut_at is None and cut_marker.is_file():
                    cut_at = now
                    for direction in initial.directions.values():
                        direction.cut = True
                while queue and queue[0][0] <= now:
                    due, sequence, payload, target, sender, direction, received_at = heapq.heappop(queue)
                    # Packets already delayed by the relay must not revive the original connection.
                    if direction.drop_if_cut():
                        continue
                    sender.sendto(payload, target)
                    direction.record_forward(sequence, (due - received_at) * 1000,
                                             (time.monotonic() - received_at) * 1000, len(payload))
                timeout = max(0, min(.01, queue[0][0] - now)) if queue else .01
                for key, _ in selector.select(timeout):
                    relay = key.fileobj
                    session = key.data
                    while True:
                        try:
                            payload, source = relay.recvfrom(65535)
                        except BlockingIOError:
                            break
                        except ConnectionResetError as error:
                            if getattr(error, "winerror", None) != 10054:
                                raise
                            session.icmp_resets += 1
                            break
                        if source == session.host:
                            target = session.client
                            direction = session.directions["host_to_client"]
                        else:
                            session.client = source
                            target = session.host
                            direction = session.directions["client_to_host"]
                        if target is None:
                            continue
                        now = time.monotonic()
                        due = direction.schedule(now, now - started, len(payload))
                        if due is not None:
                            serial += 1
                            # Preserve the originating socket even if both sessions have packets in flight.
                            heapq.heappush(queue, (due, serial, payload, target, relay, direction, now))
        except OSError as error:
            relay_error = error
        finally:
            # The game harness owns the save locks. Let its cleanup run even if the relay fails.
            process.wait()
    stats = initial.stats()
    data = json.loads(game_report.read_text(encoding="utf-8-sig")) if game_report.exists() else None
    report = {"GamePassed": (process.returncode == 0 and bool(data) and relay_error is None and
                             all(direction["forwarded"] > 0 for direction in stats.values())),
              "Mode": args.mode, "ClosedEndpointIcmp": initial.icmp_resets,
              "RelayError": str(relay_error) if relay_error else None,
              "Profile": args.profile, "Parameters": {key: asdict(link) for key, link in links.items()},
              "Seed": args.seed, "Directions": stats, "Game": data}
    if args.mode == "HeroCamp" and env.get("THOIFNET_PHASE6_OBS") == "1":
        report["Phase6Scenario"] = env.get("THOIFNET_PHASE6_SCENARIO")
        report["GamePassed"] = (report["GamePassed"] and
                                sorted(side["Role"] for side in data) == ["client", "host"] and
                                all(side["Passed"] and any("HERO CAMP PASS Phase6Obs" in line
                                                          for line in side["Markers"]) for side in data))
    if args.relay_reconnect:
        swapped = reconnect.stats()
        report.update(HostPort=initial.host[1], RelayPort=initial.relay_port)
        report["Reconnect"] = {"HostPort": reconnect.host[1], "RelayPort": reconnect.relay_port,
                               "Seed": reconnect.seed, "ClosedEndpointIcmp": reconnect.icmp_resets,
                               "Directions": swapped}
        report["GamePassed"] = (report["GamePassed"] and
                                all(direction["forwarded"] > 0 for direction in swapped.values()) and
                                all(any("swapped host adopted same terminal without second payout" in line
                                        for line in side["Markers"]) for side in data))
    if args.timeout_cut:
        for name, direction in initial.directions.items():
            stats[name]["cut_dropped"] = direction.cut_dropped
        timeout_roles = timeout_cut_roles(data)
        report["TimeoutCut"] = {"Marker": cut_marker.name, "Applied": cut_at is not None,
                                "AfterSeconds": cut_at - started if cut_at is not None else None,
                                "TimeoutRoles": timeout_roles}
        report["GamePassed"] = (report["GamePassed"] and cut_at is not None and
                                all(direction["cut_dropped"] > 0 for direction in stats.values()) and
                                sorted(timeout_roles) == ["client", "host"])
    if report["GamePassed"] and movement and env.get("THOIFNET_MOVEMENT_CASE") == "compare":
        samples = {}
        for role in ("host", "client"):
            with (report_dir / "instances" / role / "unity.log").open(encoding="utf-8", errors="replace") as log:
                samples[role] = [json.loads(line.split("PILOT comparison ", 1)[1])
                                 for line in log if "PILOT comparison " in line]
        comparison = compare_movement(samples)
        report["MovementComparison"] = comparison
        report["GamePassed"] = movement_passed(comparison)
    if links["client_to_host"] == links["host_to_client"]:
        link = links["client_to_host"]
        report.update(OneWayDelayMs=link.delay_ms, JitterMs=link.jitter_ms, LossPercent=link.loss_percent,
                      BandwidthMbitPerDirection=link.bandwidth_mbps, BurstEverySeconds=link.burst_every,
                      BurstDurationMs=link.burst_ms)
    (report_dir / "report.json").write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print("Impaired network report: " + str(report_dir / "report.json"), flush=True)
    summary = {"GamePassed": report["GamePassed"], "Directions": stats}
    if args.relay_reconnect:
        summary["Reconnect"] = report["Reconnect"]
    if args.timeout_cut:
        summary["TimeoutCut"] = report["TimeoutCut"]
    print(json.dumps(summary), flush=True)
    if relay_error:
        raise relay_error
    return process.returncode or int(not report["GamePassed"])


if __name__ == "__main__":
    raise SystemExit(main())
