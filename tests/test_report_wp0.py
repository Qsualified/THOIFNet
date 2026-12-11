import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


class SharedClockTest(unittest.TestCase):
    def test_report_aligns_process_origins_and_frequencies(self):
        script = Path(__file__).resolve().parents[1] / "scripts" / "report-wp0.py"
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            folder = root / "round-1"
            folder.mkdir()
            dll = root / "THOIFNet.dll"
            dll.write_bytes(b"test build")
            digest = hashlib.sha256(dll.read_bytes()).hexdigest()
            roles = []
            for role, origin, offset, frequency, ready, number in (
                ("host", 100000, 900000, 1000, 20, 100),
                ("client", 10000, 1990000, 2000, 25, 200),
            ):
                game = folder / role
                installed = game / "BepInEx/plugins/THOIFNet/THOIFNet.dll"
                installed.parent.mkdir(parents=True)
                installed.write_bytes(dll.read_bytes())
                roles.append(dict(Role=role, GameRoot=str(game), LatestRun=str(game),
                                  FormalSaveGuard=str(game), FormalSavesUnchanged=True,
                                  Passed=True, ExitCode=0, Timeout=False, MissingMarkers=[], BattleErrors=[]))
                for when in ("before", "after"):
                    (game / f"{when}.json").write_text("[]")
                scale = frequency // 1000
                marks = [dict(Name=name, Tick=origin + ms * scale, Frame=number)
                         for name, ms in (("room.start", 0), ("room.ready", ready),
                                          ("startup.ready", ready), ("elevator.start", 0), ("elevator.ready", ready))]
                frames = [dict(Number=number + i, Tick=origin + ms * scale, Wall=5 * scale,
                               AllocatedBytes=0, UnityMs=5, Gc0=0, Gc1=0, Gc2=0, ResidentBytes=0,
                               Entities=0, ReplicaCreateMs=0, ReplicaDestroy=scale, ReliableBacklog=0,
                               Update=scale, LateUpdate=scale, ResourceUpdate=0, ResourceCallbacks=0,
                               ResourceCallbackCalls=0) for i, ms in enumerate((5, 10, 15, 20, 25))]
                segments = [dict(Name="离场演出结束", Start=origin + 10 * scale,
                                 End=origin + 12 * scale, Frame=number + 1)]
                capture = dict(TestModSha256=digest, Scenario="expedition", Started=origin, Frequency=frequency,
                               SharedClockOffset=offset, Marks=marks, Frames=frames, Segments=segments,
                               Traffic=[dict(Name=m["Name"], Traffic=None) for m in marks], Environment={})
                (game / "wp0.json").write_text(json.dumps(capture), encoding="utf-8")
            (folder / "expedition.json").write_text(json.dumps(roles), encoding="utf-8")
            output = root / "output"
            subprocess.run([sys.executable, script, root, output, dll], check=True)
            report = json.loads((output / "baseline.json").read_text(encoding="utf-8"))
            room, startup = report["Runs"]
            self.assertEqual((room["BothReadyMs"], startup["BothReadyMs"]), (25, 25))
            client = room["Roles"]["client"]
            self.assertEqual((client["LocalReadyMs"], client["WallFrameMs"]["Max"]), (25, 5))
            self.assertEqual((client["WallFrameMs"]["N"], client["Segments"][0]["Ms"]), (5, 2))
            elevator = json.loads((output / "elevator-frames.json").read_text(encoding="utf-8"))
            self.assertEqual(elevator["Runs"][0]["ExitAnimation"]["client"]["AnchorFrame"], 201)
