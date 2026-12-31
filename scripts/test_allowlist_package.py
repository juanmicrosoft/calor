"""Install a single internal allowlist tool package and exercise its installed bytes."""

import argparse
import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile


ROOT = Path(__file__).resolve().parents[1]
TOOL = "calor-allowlist-audit"


def check_package(package, work, expected_sha256):
    match = re.fullmatch(r"calor-allowlist-audit\.(0\.0\.0-pilot\.g[0-9a-f]{40})\.nupkg", package.name)
    if not match:
        raise ValueError(f"Expected a revision-stamped allowlist pilot package, got {package.name}")
    version = match.group(1)
    feed = work / "feed"
    feed.mkdir()
    candidate = feed / package.name
    shutil.copyfile(package, candidate)
    digest = hashlib.sha256(candidate.read_bytes()).hexdigest()
    if expected_sha256 is not None and digest != expected_sha256:
        raise ValueError(f"Package SHA-256 mismatch: expected {expected_sha256}, got {digest}")
    print(f"{candidate.name} sha256={digest}", flush=True)

    tools = work / "tools"
    subprocess.run(
        ["dotnet", "tool", "install", TOOL, "--version", version,
         "--source", str(feed), "--tool-path", str(tools)],
        cwd=ROOT, env={**os.environ, "NUGET_PACKAGES": str(work / "packages")},
        check=True, timeout=120,
    )
    installed = tools / ".store" / TOOL / version / TOOL / version / "tools/net10.0/any"
    with zipfile.ZipFile(candidate) as archive:
        for name in (f"{TOOL}.dll", "Calor.Runtime.dll", f"{TOOL}.deps.json", f"{TOOL}.runtimeconfig.json"):
            if (installed / name).read_bytes() != archive.read(f"tools/net10.0/any/{name}"):
                raise ValueError(f"Installed {name} differs from the package")

    command = tools / (f"{TOOL}.exe" if os.name == "nt" else TOOL)
    subprocess.run([command], cwd=ROOT, check=True, timeout=30)
    result = subprocess.run(
        [sys.executable, str(ROOT / "scripts/test_allowlist_audit.py")], cwd=ROOT,
        env={**os.environ, "ALLOWLIST_AUDIT_DLL": str(installed / f"{TOOL}.dll")},
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=120,
    )
    print(result.stdout, end="")
    result.check_returncode()
    if not re.search(r"\nRan 28 tests in [^\n]+\n\nOK\s*\Z", result.stdout):
        raise RuntimeError("Expected exactly 28 executed acceptance checks without skips")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("--sha256", help="Require the previously recorded package digest before installation")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="allowlist-") as directory:
        check_package(args.package, Path(directory), args.sha256)
