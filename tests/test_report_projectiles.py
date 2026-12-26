"""Regression for a guest holding visible leaves across an unsampled host interval."""

import json
from pathlib import Path
import runpy
import struct
import tempfile
import unittest


compare = runpy.run_path(str(Path(__file__).parents[1] / "scripts/report-projectiles.py"))["compare"]


class ProjectileReportTest(unittest.TestCase):
    def test_guest_process_starts_later_than_host(self):
        with tempfile.TemporaryDirectory() as folder:
            host = Path(folder) / "host" / "projectiles.bin"
            guest = Path(folder) / "guest" / "projectiles.bin"
            for path, origin, delay in ((host, 1000, 0), (guest, 1400, 100)):
                path.parent.mkdir()
                rows = []
                with path.open("wb") as trace:
                    for i in range(25):
                        wall = 2 + i / 20
                        playback = wall + (origin - 1000 - delay) / 1000
                        trace.write(struct.pack("<iffIiff??I", i, wall, playback, 1, 60003, playback, 0, True, True, 0))
                        rows.append(dict(Number=i, Tick=round(wall * 1000)))
                wp0 = dict(Frames=rows, SharedClockOffset=origin, Frequency=1000)
                path.with_name("wp0.json").write_text(json.dumps(wp0), encoding="utf-8")
            report = compare(host, guest, same_machine=True)
        self.assertAlmostEqual(report["playbackDelayMs"]["p95"], 100, places=3)
        self.assertLess(report["all"]["error"]["max"], .001)

    def test_missing_samples_separate_birth_from_visibility(self):
        with tempfile.TemporaryDirectory() as folder:
            host = Path(folder) / "host.bin"
            guest = Path(folder) / "guest.bin"
            with host.open("wb") as source, guest.open("wb") as view:
                for i in range(25):
                    time = i / 20
                    for file in (source, view):
                        file.write(struct.pack("<iff", i, time, time))
                        for ident in (1, 2):
                            if file is view and (ident == 2 or i < 8 or i == 15):
                                continue
                            inside = file is source or i != 12
                            file.write(struct.pack("<Iiff??", ident, 60003, time, 0, True, inside))
                        file.write(struct.pack("<I", 0))
            host.with_name("content-result.json").write_text(json.dumps({
                "Stages": [{"Stage": 0, "Time": 0}, {"Stage": 1, "Time": .5}]}))
            report = compare(host, guest)
            counts = report["all"]
        early, late = report["byStage"]
        self.assertEqual(early["moving"], 16)
        self.assertEqual(early["missing"], 14)
        self.assertEqual(early["error"]["n"], 2)
        self.assertEqual(late["missing"], late["moving"] // 2 + 2)
        self.assertEqual(counts["beforeFirstRecord"], 6)
        self.assertEqual(counts["hiddenOrOutside"], 1)
        self.assertEqual(counts["absentAfterFirst"], 1)
        self.assertEqual(counts["neverRecorded"], counts["moving"] // 2)
        self.assertEqual(counts["missing"], counts["neverRecorded"] + 8)

    def test_host_gap_does_not_hide_guest_hold(self):
        with tempfile.TemporaryDirectory() as folder:
            host = Path(folder) / "host.bin"
            guest = Path(folder) / "guest.bin"
            with host.open("wb") as source, guest.open("wb") as view:
                for i in range(25):
                    time = i / 20
                    # Host skips half a second. Guest keeps drawing the last sample.
                    gap = 5 < i < 16
                    if not gap:
                        source.write(struct.pack("<iffIiff??I", i, time, time, 1, 60003, time, 0, True, True, 0))
                    x = .25 if gap else time
                    view.write(struct.pack("<iffIiff??I", i, time, time, 1, 60003, x, 0, True, True, 0))
            report = compare(host, guest)
        self.assertGreater(report["all"]["matched"], 0)
        self.assertEqual(report["all"]["heldSteps"], 0)
        self.assertEqual(report["observed"]["host"]["intervalsOver100ms"], 1)
        self.assertAlmostEqual(report["observed"]["guest"]["stillMs"]["max"], 500)
        self.assertEqual(report["observed"]["guest"]["entitiesStillOver200ms"], 1)
