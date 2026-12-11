import hashlib
import io
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from zipfile import ZipFile


PACKAGE_SCRIPT = Path(__file__).resolve().parents[1] / "scripts/package.py"
VERSION = "9.8.7"
EVIDENCE = f"docs/test-results/{VERSION}/build.json"
BUILD = "src/THOIFNet/bin/Release/netstandard2.1"
DEPENDENCIES = {
    "BepInEx": (".cache/bepinex", {"BepInEx/core/BepInEx.dll": b"BepInEx", "winhttp.dll": b"runtime"}),
    "LiteNetLibOverrides": ("src/LiteNetLib.Unity/Overrides", {"ReliableChannel.cs": b"counts", "NetPeer.cs": b"peer"}),
    "UnityDoorstop": ("vendor/UnityDoorstop", {"src/main.c": b"source", "xmake.lua": b"build"}),
}


def sha256(data):
    return hashlib.sha256(data).hexdigest()


class PackageProvenanceTest(unittest.TestCase):
    def setUp(self):
        fixture = tempfile.TemporaryDirectory()
        self.addCleanup(fixture.cleanup)
        self.root = Path(fixture.name)
        self.output = self.root / "artifacts" / VERSION
        self.write("Directory.Build.props", f"<Project><PropertyGroup><Version>{VERSION}</Version></PropertyGroup></Project>")
        self.write("src/THOIFNet/Protocol.cs", "const int Version=21;")
        self.write(f"{BUILD}/THOIFNet.dll", b"mod")
        self.write(f"{BUILD}/LiteNetLib.dll", b"network")
        self.write(EVIDENCE, json.dumps({"Version": VERSION, "Protocol": 21, "ModSha256": sha256(b"mod"),
                                        "Build": [{"Mode": "default", "LiteNetLibSha256": sha256(b"network")}],
                                        "Sources": {"src/THOIFNet/Protocol.cs": sha256(b"const int Version=21;")}}))
        self.write("docs/PROGRESS.md", "\n".join((
            "| 版本 | 协议 | 更新时间（香港） | 迭代状态 | 开发侧检查 | 用户本机试玩 | 用户远程试玩 | DLL SHA256 | 交付与验证记录 |",
            f"| {VERSION} | 21 | 2026-11-24 | 候选 | 验证 | 待验证 | 待验证 | {sha256(b'mod')} | [证据](test-results/{VERSION}/build.json) |",
            "| 问题编号 | 发现版本 | 目标版本 | 问题与通过标准 | 状态 | 修复摘要 | 验证证据 | 遗留限制 |",
            f"| #13 | 1.0.0 | {VERSION} | 依赖验签 | 已通过 | 固定指纹 | [证据](test-results/{VERSION}/build.json) | 待试玩 |",
        )))
        manifest = {"BepInEx": {"version": "5.4.23.6", "archive": "upstream.zip", "archive_sha256": sha256(b"zip")},
                    "UnityDoorstop": {"version": "4.6.0"}, "LiteNetLibOverrides": {}}
        for dependency, (directory, files) in DEPENDENCIES.items():
            manifest[dependency]["files"] = {name: sha256(data) for name, data in files.items()}
            for name, data in files.items():
                self.write(f"{directory}/{name}", data)
        self.write("scripts/third-party-manifest.json", json.dumps(manifest))
        self.write("vendor/UnityDoorstop/.git/HEAD", "local metadata")
        for name in (
            "README.md", "CHANGELOG.md", "THIRD_PARTY.md", "LICENSE", ".gitignore",
            "scripts/Install.ps1", "scripts/Uninstall.ps1", "scripts/Package-README.md", "scripts/Setup.cmd.in",
            "docs/README.md", "docs/DESIGN.md", "docs/NETWORK.md", "docs/EQUIPMENT.md",
            "docs/VALIDATION.md", "docs/FIX-NET-LIFE-001.md", "docs/NATIVE-REUSE-0.5.3.md", "docs/STABILITY-ROUND.md",
            "docs/NATIVE-REUSE-1.1.0.md", "docs/THOIFNet-Hero-Coop-Migration-Plan.md", "docs/test-results/net-life-001-master/summary.json",
            "docs/test-results/stability-round/summary.json", "docs/test-results/stability-round/pr4-follow-up.json",
        ):
            self.write(name, "fixture")
        self.write(f"docs/PLAN-{VERSION}.md", "release plan")
        shutil.copyfile(PACKAGE_SCRIPT, self.root / "scripts/package.py")

    def write(self, name, data):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data.encode("utf-8") if isinstance(data, str) else data)

    def package(self):
        return subprocess.run([sys.executable, str(self.root / "scripts/package.py")],
                              cwd=self.root, capture_output=True, encoding="utf-8")

    def test_matching_trees_are_packaged(self):
        result = self.package()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({file.name for file in self.output.iterdir()}, {
            f"THOIFNet-{VERSION}-win64.zip", f"THOIFNet-{VERSION}-source.zip", "Install-THOIFNet.cmd", "manifest.json",
        })
        with ZipFile(self.output / f"THOIFNet-{VERSION}-win64.zip") as binary:
            self.assertEqual({name.removeprefix("runtime/"): binary.read(name) for name in binary.namelist()
                              if name.startswith("runtime/")}, DEPENDENCIES["BepInEx"][1])
            with ZipFile(io.BytesIO(binary.read("third-party/UnityDoorstop-4.6.0-source.zip"))) as doorstop:
                self.assertEqual({name.removeprefix("UnityDoorstop-4.6.0/"): doorstop.read(name)
                                  for name in doorstop.namelist()}, DEPENDENCIES["UnityDoorstop"][1])
        with ZipFile(self.output / f"THOIFNet-{VERSION}-source.zip") as source:
            self.assertIn("scripts/third-party-manifest.json", source.namelist())
            self.assertEqual(source.read(f"docs/PLAN-{VERSION}.md"), b"release plan")
            self.assertEqual(source.read("docs/NATIVE-REUSE-1.1.0.md"), b"fixture")
            self.assertEqual({name.removeprefix("vendor/UnityDoorstop/"): source.read(name) for name in source.namelist()
                              if name.startswith("vendor/UnityDoorstop/")}, DEPENDENCIES["UnityDoorstop"][1])

    def assert_rejected(self, message):
        result = self.package()
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertIn(message, result.stderr)
        self.assertFalse(self.output.parent.exists(), "packager created artifacts before verifying dependencies")

    def test_tampered_hash_is_rejected_before_output(self):
        for dependency, (directory, files) in DEPENDENCIES.items():
            with self.subTest(dependency=dependency):
                name, data = next(iter(files.items()))
                self.write(f"{directory}/{name}", data + b"tampered")
                self.assert_rejected("Dependency SHA256 mismatch")
                self.write(f"{directory}/{name}", data)

    def test_extra_file_is_rejected_before_output(self):
        for dependency, (directory, _) in DEPENDENCIES.items():
            with self.subTest(dependency=dependency):
                name = f"{directory}/extra.dll"
                self.write(name, b"extra")
                self.assert_rejected("extra=['extra.dll']")
                (self.root / name).unlink()

    def test_missing_file_is_rejected_before_output(self):
        for dependency, (directory, files) in DEPENDENCIES.items():
            with self.subTest(dependency=dependency):
                name, data = next(iter(files.items()))
                (self.root / directory / name).unlink()
                self.assert_rejected(f"missing=['{name}']")
                self.write(f"{directory}/{name}", data)
