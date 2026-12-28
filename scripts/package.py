import base64
import hashlib
import io
import json
import pathlib
import re
import textwrap
import xml.etree.ElementTree as ET
import zipfile

root = pathlib.Path(__file__).resolve().parent.parent
version = ET.parse(root / "Directory.Build.props").find(".//Version").text
# Each release keeps its own folder so an older installer stays available for rollback.
output = root / "artifacts" / version
build = root / "src" / "THOIFNet" / "bin" / "Release" / "netstandard2.1"
protocol = int(re.search(r"const int Version=(\d+)", (root / "src/THOIFNet/Protocol.cs").read_text(encoding="utf-8")).group(1))
package = output / f"THOIFNet-{version}-win64.zip"
sources = output / f"THOIFNet-{version}-source.zip"
installer = output / "Install-THOIFNet.cmd"

# User playtests may remain pending; recorded developer evidence must match the final DLL.
progress = root / "docs/PROGRESS.md"
progress_text = progress.read_text(encoding="utf-8")
headers = (
    "| 版本 | 协议 | 更新时间（香港） | 迭代状态 | 开发侧检查 | 用户本机试玩 | 用户远程试玩 | DLL SHA256 | 交付与验证记录 |",
    "| 问题编号 | 发现版本 | 目标版本 | 问题与通过标准 | 状态 | 修复摘要 | 验证证据 | 遗留限制 |",
)
for header in headers:
    if progress_text.splitlines().count(header) != 1:
        raise ValueError("PROGRESS.md fixed table header is missing or changed")
version_rows = [line for line in progress_text.splitlines() if line.startswith(f"| {version} |")]
if len(version_rows) != 1:
    raise ValueError("PROGRESS.md needs exactly one current-version record")
cells = [cell.strip() for cell in version_rows[0].split("|")[1:-1]]
dll_hash = hashlib.sha256((build / "THOIFNet.dll").read_bytes()).hexdigest()
if len(cells) != 9 or cells[1] != str(protocol) or cells[7] != dll_hash:
    raise ValueError("PROGRESS.md version/protocol/final DLL hash does not match the build")
links = re.findall(r"\[[^\]]+\]\(([^)]+)\)", cells[8])
if not links:
    raise ValueError("Current release has no linked verification evidence")
for target in links:
    if not (progress.parent / target).is_file():
        raise ValueError("Missing progress evidence: " + target)
evidence = json.loads((root / f"docs/test-results/{version}/build.json").read_text(encoding="utf-8-sig"))
if evidence["Version"] != version or evidence["Protocol"] != protocol or evidence["ModSha256"] != dll_hash:
    raise ValueError("Verification evidence does not identify the final DLL")
production_builds = [entry for entry in evidence["Build"] if entry["Mode"] == "default"]
if len(production_builds) != 1:
    raise ValueError("Verification evidence needs exactly one default build")
production = production_builds[0]
if production["THOIFNET_TEST"] is not False or production["ModSha256"] != dll_hash:
    raise ValueError("Default build must identify the production plugin")
litenetlib_hash = hashlib.sha256((build / "LiteNetLib.dll").read_bytes()).hexdigest()
if production["LiteNetLibSha256"] != litenetlib_hash:
    raise ValueError("LiteNetLib.dll SHA256 does not match the verified default build")
for name, expected in evidence["Sources"].items():
    if hashlib.sha256((root / name).read_bytes()).hexdigest() != expected:
        raise ValueError("Source differs from the verified DLL build: " + name)
for name, expected in evidence["VerificationAndPackagingInputs"].items():
    if hashlib.sha256((root / name).read_bytes()).hexdigest() != expected:
        raise ValueError("Verification or packaging input changed: " + name)
statuses = {"待复现", "修复中", "待验证", "已通过", "复测失败"}
issues = [line.split("|")[1:-1] for line in progress_text.splitlines() if line.startswith("| ")]
issues = [[cell.strip() for cell in row] for row in issues if len(row) == 8 and row[2].strip() == version]
if not issues or any(row[4] not in statuses for row in issues):
    raise ValueError("Current issue records are missing or use nonstandard statuses")
for row in issues:
    if row[4] == "已通过":
        proof = re.findall(r"\[[^\]]+\]\(([^)]+)\)", row[6])
        if not proof or any(not (progress.parent / target).is_file() for target in proof):
            raise ValueError("A passed issue lacks accessible evidence: " + row[0])

runtime = root / ".cache" / "bepinex"
doorstop_root = root / "vendor" / "UnityDoorstop"
dependencies = json.loads((root / "scripts/third-party-manifest.json").read_text(encoding="utf-8"))


def verify_tree(directory, expected, exclude_git=False):
    paths = {file.relative_to(directory).as_posix(): file for file in directory.rglob("*")
             if (not exclude_git or ".git" not in file.relative_to(directory).parts) and file.is_file()}
    missing = sorted(expected.keys() - paths.keys())
    extra = sorted(paths.keys() - expected.keys())
    if missing or extra:
        raise ValueError(f"Dependency file list mismatch in {directory}: missing={missing}, extra={extra}")
    verified = {}
    for name, file in sorted(paths.items()):
        data = file.read_bytes()
        actual = hashlib.sha256(data).hexdigest()
        if actual != expected[name]:
            raise ValueError(f"Dependency SHA256 mismatch for {file}: expected {expected[name]}, got {actual}")
        verified[name] = data
    return verified


runtime_files = verify_tree(runtime, dependencies["BepInEx"]["files"])
verify_tree(root / "src/LiteNetLib.Unity/Overrides", dependencies["LiteNetLibOverrides"]["files"])
doorstop_info = dependencies["UnityDoorstop"]
doorstop_files = verify_tree(doorstop_root, doorstop_info["files"], exclude_git=True)
doorstop_name = "UnityDoorstop-" + doorstop_info["version"]

doorstop = io.BytesIO()
with zipfile.ZipFile(doorstop, "w", zipfile.ZIP_DEFLATED) as archive:
    for name, data in doorstop_files.items():
        archive.writestr(zipfile.ZipInfo.from_file(doorstop_root / name, f"{doorstop_name}/{name}"), data, zipfile.ZIP_DEFLATED)

# The binary package ships a player-facing guide instead of the repository README; the source ZIP
# still gets the unchanged repository README.
guide = (root / "scripts" / "Package-README.md").read_text(encoding="utf-8").replace("__VERSION__", version).replace("__PROTOCOL__", str(protocol))

output.mkdir(parents=True, exist_ok=True)
with zipfile.ZipFile(package, "w", zipfile.ZIP_DEFLATED) as archive:
    for name, data in runtime_files.items():
        archive.writestr(zipfile.ZipInfo.from_file(runtime / name, f"runtime/{name}"), data, zipfile.ZIP_DEFLATED)
    for name in ("THOIFNet.dll", "LiteNetLib.dll"):
        archive.write(build / name, "plugin/" + name)
    for name in ("Install.ps1", "Uninstall.ps1"):
        archive.write(root / "scripts" / name, "scripts/" + name)
    for name in ("THIRD_PARTY.md", "LICENSE"):
        archive.write(root / name, name)
    archive.writestr(zipfile.ZipInfo("README.md"), guide, compress_type=zipfile.ZIP_DEFLATED)
    for name in ("CHANGELOG.md", "docs/NETWORK.md"):
        archive.write(root / name, name)
    for file in sorted((root / "licenses").rglob("*")):
        if file.is_file():
            archive.write(file, file.relative_to(root).as_posix())
    archive.writestr(zipfile.ZipInfo(f"third-party/{doorstop_name}-source.zip"), doorstop.getvalue(),
                     compress_type=zipfile.ZIP_DEFLATED)

with zipfile.ZipFile(sources, "w", zipfile.ZIP_DEFLATED) as archive:
    for name in ("README.md", "CHANGELOG.md", "THIRD_PARTY.md", "LICENSE", ".gitignore", "Directory.Build.props",
                 ".gitmodules", ".github/workflows/ci.yml"):
        archive.write(root / name, name)
    for directory in ("src", "tests", "scripts", "licenses", "tools/ValidationDriver", "vendor/LiteNetLib"):
        for file in sorted((root / directory).rglob("*")):
            relative = file.relative_to(root)
            if file.is_file() and file.name not in {"config-map.json", "native-ui-texts.json", "native-warning-config.json"} and not any(part in {".git", "bin", "obj", "bin-test", "obj-test", "__pycache__"} for part in relative.parts):
                archive.write(file, relative.as_posix())
    for name, data in doorstop_files.items():
        archive.writestr(zipfile.ZipInfo.from_file(doorstop_root / name, f"vendor/UnityDoorstop/{name}"), data, zipfile.ZIP_DEFLATED)
    # Docs are selected one by one: only the current reference reports and the current build
    # evidence travel with the source archive; historical test-results, raw logs, zips and
    # screenshots stay in the repository.
    for name in (
        "docs/README.md",
        "docs/DESIGN.md",
        "docs/NETWORK.md",
        "docs/EQUIPMENT.md",
        "docs/PROGRESS.md",
        "docs/VALIDATION.md",
        "docs/FIX-NET-LIFE-001.md",
        "docs/NATIVE-REUSE-0.5.3.md",
        "docs/NATIVE-REUSE-1.1.0.md",
        "docs/STABILITY-ROUND.md",
        "docs/THOIFNet-Hero-Coop-Migration-Plan.md",
        "docs/test-results/net-life-001-master/summary.json",
        "docs/test-results/stability-round/summary.json",
        "docs/test-results/stability-round/pr4-follow-up.json",
    ):
        archive.write(root / name, name)
    for prefix in ("PLAN", "COMPATIBILITY"):
        document = root / f"docs/{prefix}-{version}.md"
        if document.is_file():
            archive.write(document, document.relative_to(root).as_posix())
    for file in sorted((root / f"docs/test-results/{version}").glob("*.json")):
        archive.write(file, file.relative_to(root).as_posix())

for path in (package, sources):
    with zipfile.ZipFile(path) as archive:
        names = archive.namelist()
        if len(names) != len(set(names)):
            raise ValueError(f"Duplicate member names in {path.name}")

template = (root / "scripts" / "Setup.cmd.in").read_text(encoding="utf-8")
payload = "\n".join(textwrap.wrap(base64.b64encode(package.read_bytes()).decode("ascii"), 120))
setup = template.replace("__VERSION__", version).replace("__PACKAGE_SHA256__", hashlib.sha256(package.read_bytes()).hexdigest()).replace("__PAYLOAD__", payload)
installer.write_text(setup, encoding="utf-8", newline="\r\n")

manifest = {
    "version": version,
    "protocol": protocol,
    "game_assembly_sha256": "80cb9821baea5df435ad1708d90372dfc0254af451ffb7a4006d2cc6f2e1974b",
    "files": [
        {"name": file.name, "bytes": file.stat().st_size, "sha256": hashlib.sha256(file.read_bytes()).hexdigest()}
        for file in (installer, package, sources, build / "THOIFNet.dll", build / "LiteNetLib.dll")
    ],
}
manifest_path = output / "manifest.json"
manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
with (output / "SHA256SUMS.txt").open("w", encoding="ascii", newline="\n") as sums:
    for file in (installer, package, sources, manifest_path):
        sums.write(f"{hashlib.sha256(file.read_bytes()).hexdigest()}  {file.name}\n")
for file in (installer, package, sources):
    print(str(file) + " (" + str(file.stat().st_size) + " bytes)")
