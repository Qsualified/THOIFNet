import base64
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
        self.write("src/THOIFNet/bin-test/THOIFNet.dll", b"isolated test")
        template = PACKAGE_SCRIPT.with_name("Setup.cmd.in").read_bytes()
        self.write("scripts/Setup.cmd.in", template)
        self.write(EVIDENCE, json.dumps({
            "Version": VERSION, "Protocol": 21, "ModSha256": sha256(b"mod"),
            "Build": [{"Mode": "default", "THOIFNET_TEST": False, "ModSha256": sha256(b"mod"),
                       "LiteNetLibSha256": sha256(b"network")}],
            "Sources": {"src/THOIFNet/Protocol.cs": sha256(b"const int Version=21;")},
            "VerificationAndPackagingInputs": {"scripts/Setup.cmd.in": sha256(template)},
        }))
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
            "scripts/Install.ps1", "scripts/Uninstall.ps1", "scripts/Package-README.md",
            ".gitmodules", ".github/workflows/ci.yml",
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
            f"THOIFNet-{VERSION}-win64.zip", f"THOIFNet-{VERSION}-source.zip", "Install-THOIFNet.cmd", "manifest.json", "SHA256SUMS.txt",
        })
        installer = (self.output / "Install-THOIFNet.cmd").read_text(encoding="utf-8")
        header, payload = installer.split("\n# THOIFNET_PAYLOAD\n")
        archive = (self.output / f"THOIFNet-{VERSION}-win64.zip").read_bytes()
        self.assertEqual(base64.b64decode("".join(payload.splitlines()), validate=True), archive)
        self.assertIn(sha256(archive), header)
        assets = {file.name: file.read_bytes() for file in self.output.iterdir() if file.name != "SHA256SUMS.txt"}
        sums = (self.output / "SHA256SUMS.txt").read_text(encoding="ascii").splitlines()
        self.assertCountEqual(sums, [f"{sha256(data)}  {name}" for name, data in assets.items()])
        manifest = json.loads(assets.pop("manifest.json"))
        assets.update({"THOIFNet.dll": b"mod", "LiteNetLib.dll": b"network"})
        self.assertCountEqual(manifest["files"], [{"name": name, "bytes": len(data), "sha256": sha256(data)}
                                                  for name, data in assets.items()])
        with ZipFile(self.output / f"THOIFNet-{VERSION}-win64.zip") as binary:
            self.assertEqual({name: binary.read(name) for name in binary.namelist() if name.startswith("plugin/")},
                             {"plugin/THOIFNet.dll": b"mod", "plugin/LiteNetLib.dll": b"network"})
            self.assertEqual({name.removeprefix("runtime/"): binary.read(name) for name in binary.namelist()
                              if name.startswith("runtime/")}, DEPENDENCIES["BepInEx"][1])
            with ZipFile(io.BytesIO(binary.read("third-party/UnityDoorstop-4.6.0-source.zip"))) as doorstop:
                self.assertEqual({name.removeprefix("UnityDoorstop-4.6.0/"): doorstop.read(name)
                                  for name in doorstop.namelist()}, DEPENDENCIES["UnityDoorstop"][1])
        with ZipFile(self.output / f"THOIFNet-{VERSION}-source.zip") as source:
            self.assertFalse(any("bin-test/" in name for name in source.namelist()))
            self.assertIn(".github/workflows/ci.yml", source.namelist())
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

    def test_changed_inputs_are_rejected_before_output(self):
        # Keep the nine dependency failures, using one fixture and the same rollback for each mutation.
        evidence = json.loads((self.root / EVIDENCE).read_bytes())
        evidence["Build"][0]["THOIFNET_TEST"] = True
        cases = [
            (EVIDENCE, json.dumps(evidence), "production plugin"),
            (f"{BUILD}/THOIFNet.dll", b"isolated test", "does not match the build"),
            (f"{BUILD}/LiteNetLib.dll", b"changed", "LiteNetLib.dll SHA256"),
            ("src/THOIFNet/Protocol.cs", b"const int Version=21; // stale", "Source differs"),
            ("scripts/Setup.cmd.in", b"changed", "packaging input changed"),
        ]
        for directory, files in DEPENDENCIES.values():
            name, data = next(iter(files.items()))
            cases.extend([
                (f"{directory}/{name}", data + b"tampered", "Dependency SHA256 mismatch"),
                (f"{directory}/{name}", None, f"missing=['{name}']"),
                (f"{directory}/extra.dll", b"extra", "extra=['extra.dll']"),
            ])
        for name, content, message in cases:
            with self.subTest(file=name, reason=message):
                path = self.root / name
                original = path.read_bytes() if path.exists() else None
                try:
                    if content is None:
                        path.unlink()
                    else:
                        self.write(name, content)
                    self.assert_rejected(message)
                finally:
                    if original is None:
                        path.unlink(missing_ok=True)
                    else:
                        self.write(name, original)
