"""Download and verify the pinned BepInEx runtime ZIP."""
import argparse
import hashlib
import importlib.util
import io
import json
import os
import pathlib
import urllib.request
import zipfile


def download_direct(version: str, archive_name: str) -> bytes:
    url = f"https://github.com/BepInEx/BepInEx/releases/download/v{version}/{archive_name}"
    headers = {"User-Agent": "THOIFNet-Bootstrap"}
    token = os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN")
    if token:
        headers["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(url, headers=headers)
    with urllib.request.urlopen(req, timeout=60) as response:
        return response.read()


def download_via_ghc(version: str, archive_name: str) -> bytes:
    ghc_path = pathlib.Path.home() / ".github-connect" / "bin" / "ghc.py"
    if not ghc_path.is_file():
        raise FileNotFoundError(f"ghc not found at {ghc_path}; run without --use-ghc for direct download")
    spec = importlib.util.spec_from_file_location("ghc", ghc_path)
    ghc = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(ghc)
    config = ghc.load_config()
    release = ghc.api(config, "GET", f"/repos/BepInEx/BepInEx/releases/tags/v{version}")
    asset = next(item for item in release["assets"] if item["name"] == archive_name)
    original_request = ghc.urllib.request.Request

    def release_request(url, *args, **kwargs):
        if "/releases/assets/" in url:
            kwargs["headers"] = {**kwargs.get("headers", {}), "Accept": "application/octet-stream"}
        return original_request(url, *args, **kwargs)

    ghc.urllib.request.Request = release_request
    return ghc.api(config, "GET", asset["url"], raw=True)


def main() -> None:
    parser = argparse.ArgumentParser(description="Download and verify pinned BepInEx runtime.")
    parser.add_argument("--use-ghc", action="store_true", help="Use local ~/.github-connect/bin/ghc.py transport.")
    args = parser.parse_args()

    root = pathlib.Path(__file__).resolve().parent.parent
    runtime = json.loads((root / "scripts/third-party-manifest.json").read_text(encoding="utf-8"))["BepInEx"]
    destination = root / ".cache" / "bepinex"
    if (destination / "BepInEx" / "core" / "BepInEx.dll").exists():
        print("Pinned BepInEx runtime is present")
        return

    version = runtime["version"]
    archive_name = runtime["archive"]
    payload = download_via_ghc(version, archive_name) if args.use_ghc else download_direct(version, archive_name)
    actual = hashlib.sha256(payload).hexdigest()
    if actual != runtime["archive_sha256"]:
        raise ValueError(f"BepInEx ZIP SHA256 mismatch: expected {runtime['archive_sha256']}, got {actual}")

    archive = root / ".cache" / archive_name
    archive.parent.mkdir(parents=True, exist_ok=True)
    archive.write_bytes(payload)
    destination.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(io.BytesIO(payload)) as package:
        for item in package.infolist():
            if not (destination / item.filename).resolve().is_relative_to(destination.resolve()):
                raise ValueError("Unexpected release archive path")
        package.extractall(destination)
    via = "ghc" if args.use_ghc else "GitHub Releases"
    print(f"BepInEx {version} downloaded via {via} and verified")


if __name__ == "__main__":
    main()
