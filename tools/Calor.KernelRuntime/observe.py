"""One disposable, aggregate-only D06 runtime observation (POSIX)."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import tempfile
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
ENTRY_SHA256 = "8b8dc9ac00cdd7e25bb999dc72b412d1e8c5e696aa6fe04bfa2c2f3e70637a8b"


def run(directory, *args, timeout=120):
    with subprocess.Popen(
        ["dotnet", *args], cwd=directory, start_new_session=True,
        env={**os.environ, "KERNEL_MARKER": str(directory / "signal"),
             "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "MSBUILDDISABLENODEREUSE": "1"},
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
    ) as process:
        try:
            return process.wait(timeout)
        except subprocess.TimeoutExpired:
            os.killpg(process.pid, signal.SIGKILL)
            raise


def summarize(directory, exit_code, expected):
    marker = directory / "signal"
    signals = marker.read_bytes() if marker.exists() else b""
    guard = True if b"G" in signals else None
    incomplete = {"runtimeGuard": guard, "testAlone": None}
    if exit_code is None:
        return dict(incomplete, status="timeout")
    try:
        summary = ET.parse(directory / "results/run.trx").find("./{*}ResultSummary")
        if summary is None or (counters := summary.find("{*}Counters")) is None:
            return dict(incomplete, status="missing-counters")
        total, executed, passed, failed = (
            int(counters.attrib[key]) for key in ("total", "executed", "passed", "failed"))
    except (OSError, ET.ParseError, KeyError, ValueError):
        return dict(incomplete, status="unavailable-results")
    if not (expected > 0 and expected == total == executed == passed + failed
            and min(passed, failed) >= 0 and summary.get("outcome") == ("Failed" if failed else "Completed")
            and all(value == "0" for key, value in counters.attrib.items()
                    if key not in {"total", "executed", "passed", "failed"})
            and exit_code == int(failed > 0) and signals.startswith(b"L")
            and not signals.strip(b"LG")):
        return dict(incomplete, status="incomplete-suite")
    return {"status": "complete", "runtimeGuard": bool(guard), "passed": passed,
            "failed": failed, "testAlone": None if guard else failed > 0}


def observe(stage, source, tests, expected):
    stage = stage.resolve()
    with tempfile.TemporaryDirectory(dir=stage) as temp:
        work = Path(temp)
        src = work / "src"
        suite = work / "suite"
        src.mkdir()
        suite.mkdir()
        shutil.copyfile(HERE / "Src.csproj.in", src / "Src.csproj")
        shutil.copyfile(HERE / "HeldOut.csproj.in", suite / "HeldOut.csproj")
        snapshot = work / source.name
        shutil.copyfile(source, snapshot)
        info = {"sourceSha256": hashlib.sha256(snapshot.read_bytes()).hexdigest(),
                "compilerSha256": hashlib.sha256((stage / "bin/calor.dll").read_bytes()).hexdigest(),
                "runtimeGuard": None, "testAlone": None}
        if info["compilerSha256"] != ENTRY_SHA256:
            return dict(info, status="compiler-mismatch")
        try:
            code = run(work, stage / "bin/Observer.dll", snapshot, src / "Kernel.cs", src / "Probe.cs")
            if code:
                return dict(info, status={2: "compiler-errors", 3: "unattributed-guards"}
                            .get(code, "observer-error"))
            if run(work, "build", "src", "--disable-build-servers"):
                return dict(info, status="source-build-failed")
            for path in tests.glob("*.cs"):
                shutil.copyfile(path, suite / path.name)
            shutil.copyfile(tests / "shims/TestShim.calor.cs", suite / "TestShim.cs")
            if run(work, "build", "suite", "--disable-build-servers"):
                return dict(info, status="suite-build-failed")
        except subprocess.TimeoutExpired:
            return dict(info, status="preparation-timeout")
        try:
            code = run(work, "test", "suite", "--no-build", "--results-directory", work / "results",
                       "--logger", "trx;LogFileName=run.trx", timeout=60)
        except subprocess.TimeoutExpired:
            code = None
        return info | summarize(work, code, expected)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("stage", type=Path)
    parser.add_argument("source", type=Path)
    parser.add_argument("tests", type=Path)
    parser.add_argument("expected", type=int)
    args = parser.parse_args()
    try:
        result = observe(args.stage, args.source, args.tests, args.expected)
    except OSError:
        result = {"status": "io-error", "runtimeGuard": None, "testAlone": None}
    print(json.dumps(result))
    raise SystemExit(0 if result["status"] == "complete" else 2)
