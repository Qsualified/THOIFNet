"""Compare a pair of THOIFNET_PROJECTILE_TRACE captures at the guest's host playback times."""

import argparse
from bisect import bisect_right
from collections import Counter, defaultdict
import hashlib
import json
from math import dist
from pathlib import Path
from statistics import fmean, median, quantiles
import struct


def read_trace(path):
    raw = path.read_bytes()
    frames = []
    tracks = defaultdict(dict)
    variants = {}
    offset = 0
    while offset < len(raw):
        number, wall, playback = struct.unpack_from("<iff", raw, offset)
        offset += 12
        frames.append((wall, playback, number))
        while True:
            ident, = struct.unpack_from("<I", raw, offset)
            offset += 4
            if not ident:
                break
            variant, x, y, active, inside = struct.unpack_from("<iff??", raw, offset)
            offset += 14
            index = len(frames) - 1
            if variants.setdefault(ident, variant) != variant or index in tracks[ident]:
                raise ValueError(f"Conflicting projectile {ident} at frame {number} in {path}")
            tracks[ident][index] = ((x, y), active and inside)
    return frames, tracks, variants, hashlib.sha256(raw).hexdigest()


def distribution(values):
    if not values:
        return {"n": 0}
    cuts = quantiles(values, n=100, method="inclusive") if len(values) > 1 else values * 99
    return dict(n=len(values), mean=round(fmean(values), 5), p50=round(cuts[49], 5),
                p95=round(cuts[94], 5), p99=round(cuts[98], 5), max=round(max(values), 5))


def observed(frames, tracks):
    # Count what stayed still on each endpoint even when the other endpoint
    # provided no interpolation reference. Stationary objects also qualify.
    intervals = [(b[0] - a[0]) * 1000 for a, b in zip(frames, frames[1:])]
    largest = intervals.index(max(intervals))
    holds = []
    long_lives = 0
    for samples in tracks.values():
        previous = -2
        run = -2
        long_hold = False
        for i, (xy, visible) in samples.items():
            if not visible:
                continue
            wall, _, number = frames[i]
            if (previous == i - 1 and frames[previous][2] + 1 == number and
                    dist(samples[previous][0], xy) < .0001):
                if run != previous:
                    began = frames[previous][0]
                    holds.append(0)
                holds[-1] = (wall - began) * 1000
                long_hold |= holds[-1] > 200
                run = i
            previous = i
        long_lives += int(long_hold)
    return dict(frameIntervalMs=distribution(intervals), intervalsOver100ms=sum(ms > 100 for ms in intervals),
                largestGapPlayback=[frames[largest][1], frames[largest + 1][1]],
                stillMs=distribution(holds), holdsOver50ms=sum(ms >= 50 for ms in holds),
                holdsOver100ms=sum(ms > 100 for ms in holds), entitiesStillOver200ms=long_lives)


def clock_origin(path, frames):
    # Local instances share Windows QPC. Unity's realtimeSinceStartup has a
    # different zero per process. WP0 records its tick later in the same frame.
    wp0 = json.loads(path.with_name("wp0.json").read_text(encoding="utf-8-sig"))
    ticks = {row["Number"]: row["Tick"] for row in wp0["Frames"]}
    offsets = [(ticks[n] + wp0["SharedClockOffset"]) / wp0["Frequency"] - wall
               for wall, _, n in frames if n in ticks]
    if not offsets:
        raise ValueError(f"No matching WP0 frames for {path}")
    origin = median(offsets)
    return origin, distribution([abs(x - origin) * 1000 for x in offsets])


def compare(host_file, guest_file, same_machine=False):
    host_frames, host, variants, host_sha = read_trace(host_file)
    guest_frames, guest, other, guest_sha = read_trace(guest_file)
    start = max(host_frames[0][1], guest_frames[0][1]) + .1
    end = min(host_frames[-1][1], guest_frames[-1][1]) - .1
    if start >= end or host.keys().isdisjoint(guest):
        raise ValueError("No shared projectile window")
    fields = ("entities", "activeEntities", "eligibleLives", "noVisibleSample", "finishedLives", "residualOver100ms",
              "moving", "matched", "missing", "beforeFirstRecord", "neverRecorded", "hiddenOrOutside", "absentAfterFirst",
              "activePairs", "steps", "heldSteps", "heldRuns", "holdsOver50ms")
    counts = defaultdict(lambda: Counter(dict.fromkeys(fields, 0)))
    errors = defaultdict(list)
    holds = defaultdict(list)

    # ContentTest marks each new stage on the host clock. Attribute motion
    # to the guest's playback time, including leaves carried over from a prior stage.
    content = host_file.with_name("content-result.json")
    stages = json.loads(content.read_text(encoding="utf-8-sig"))["Stages"] if content.exists() else []
    boundaries = [s["Time"] for s in stages]
    stage_samples = [[] for _ in stages]
    stage_holds = Counter()

    for ident, samples in host.items():
        variant = variants[ident]
        if ident in guest and other[ident] != variant:
            raise ValueError(f"Different projectile variants for entity {ident}")
        c = counts[variant]
        c["entities"] += 1
        visible = [host_frames[i][1] for i, (_, seen) in samples.items() if seen]
        if not visible:
            continue
        c["activeEntities"] += 1
        indices = list(samples)
        times = [host_frames[i][1] for i in indices]
        records = guest.get(ident, {})
        first_record = next(iter(records), None)
        shown = {i: xy for i, (xy, seen) in records.items() if seen}
        if start <= times[-1] < end - .1:
            c["finishedLives"] += 1
            if any(guest_frames[i][1] > times[-1] + .1 for i in shown):
                c["residualOver100ms"] += 1
        if start <= visible[0] and visible[-1] <= end and visible[-1] - visible[0] >= .1:
            c["eligibleLives"] += 1
            c["noVisibleSample"] += int(not shown)

        # Only adjacent, visible observations can define an interpolation segment.
        previous = -2
        run = -2
        low, high = max(start, times[0]), min(end, times[-1])
        for i, (wall, t, number) in enumerate(guest_frames):
            if not low <= t < high:
                continue
            j = bisect_right(times, t)
            a, b = indices[j - 1], indices[j]
            dt = times[j] - times[j - 1]
            left, left_seen = samples[a]
            right, right_seen = samples[b]
            if not (left_seen and right_seen and b == a + 1 and host_frames[b][2] == host_frames[a][2] + 1
                    and 0 < dt <= .1 and .001 < dist(left, right) < 3):
                continue
            c["moving"] += 1
            stage = bisect_right(boundaries, t) - 1
            if i not in shown:
                if stage >= 0:
                    stage_samples[stage].append(None)
                c["missing"] += 1
                if first_record is None:
                    c["neverRecorded"] += 1
                elif i < first_record:
                    c["beforeFirstRecord"] += 1
                elif i in records:
                    c["hiddenOrOutside"] += 1
                else:
                    c["absentAfterFirst"] += 1
                continue
            c["matched"] += 1
            u = (t - times[j - 1]) / dt
            reference = tuple(x + (y - x) * u for x, y in zip(left, right))
            error = dist(reference, shown[i])
            errors[variant].append(error)
            if stage >= 0:
                stage_samples[stage].append(error)
            if i == previous + 1 and number == guest_frames[previous][2] + 1:
                c["activePairs"] += 1
                if dist(last_reference, reference) > .001:
                    c["steps"] += 1
                    if dist(shown[i - 1], shown[i]) < .0001:
                        c["heldSteps"] += 1
                        if run != i - 1:
                            began = guest_frames[i - 1][0]
                            holds[variant].append(0)
                        duration = (wall - began) * 1000
                        if holds[variant][-1] < 50 <= duration:
                            stage_holds[stage] += 1
                        holds[variant][-1] = duration
                        run = i
            previous, last_reference = i, reference

    total = Counter()
    by_type = {}
    for variant, c in sorted(counts.items()):
        c["heldRuns"] = len(holds[variant])
        c["holdsOver50ms"] = sum(ms >= 50 for ms in holds[variant])
        total.update(c)
        by_type[str(variant)] = dict(c, error=distribution(errors[variant]), stillMs=distribution(holds[variant]))
    result = dict(hostSha=host_sha, guestSha=guest_sha, hostFrames=len(host_frames), guestFrames=len(guest_frames),
                  hostIds=len(host), guestIds=len(guest), sharedIds=len(host.keys() & guest.keys()), windowSec=round(end - start, 4),
                  observed=dict(host=observed(host_frames, host), guest=observed(guest_frames, guest)),
                  all=dict(total, error=distribution([x for group in errors.values() for x in group]),
                           stillMs=distribution([x for group in holds.values() for x in group])), byType=by_type)
    if stages:
        result["byStage"] = [
            dict(stage=mark["Stage"], hostStart=mark["Time"], moving=len(samples), missing=samples.count(None),
                 error=distribution([d for d in samples if d is not None]), holdsOver50ms=stage_holds[i])
            for i, (mark, samples) in enumerate(zip(stages, stage_samples))]
    if same_machine:
        host_zero, host_spread = clock_origin(host_file, host_frames)
        guest_zero, guest_spread = clock_origin(guest_file, guest_frames)
        result["clockDeviationMs"] = dict(host=host_spread, guest=guest_spread)
        result["playbackDelayMs"] = distribution([
            (wall + guest_zero - host_zero - t) * 1000 for wall, t, _ in guest_frames])
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=Path, help="Host projectiles.bin")
    parser.add_argument("guest", type=Path, help="Guest projectiles.bin")
    parser.add_argument("--same-machine", action="store_true",
                        help="Estimate playback delay using adjacent wp0.json files from the same Windows machine")
    args = parser.parse_args()
    print(json.dumps(compare(args.host, args.guest, args.same_machine), indent=2))
