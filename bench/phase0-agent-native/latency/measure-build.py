#!/usr/bin/env python3
"""#1818 item 2: `dotnet build` edit-to-diagnostic latency on the 0.30 fixture mirror.

Builds SDK projects from the 106 files of the 0.30 latency-fixture mirror
against a locally packed Calor.Sdk (the method of .github/scripts/test-sdk-package.sh),
with default properties, and times `dotnet build --no-restore`:

  all-compile  every Calor file compiles (the task's output/cache directory is deleted first)
  no-edit      warm build, nothing changed (validity: must compile 0 Calor files)
  a            body-only edit to a module no other file names, and that names no other module
  b            body-only edit to a function another file calls (an L3 module)
  c            body-only edit to a base-class method that a class in another file extends

P1 = fixture + the unrelated module of (a); (a) and (b) are budgeted there.
P2 = P1 + the base and derived class files; (c) is budgeted there and (a), (b) are
reported unbudgeted, because one instance class stops the reuse proof for every file.

Each edit is reverted after its timed build and the revert is built untimed, so
every timed edit starts from the same warm cache. Every row is the median of
--runs runs (default 5) of: wall time, CompileCalor task time (MSBuild's task
performance summary) and Calor files compiled and skipped (from -p:CalorVerbose=true).

The Calor sources added for (a) and (c) are 0.30 text, kept as literals below.

Usage:
  measure-build.py --feed <dir with Calor.Sdk.<version>.nupkg> --out result.json [--runs 5]
"""
import argparse
import json
import os
import re
import shutil
import statistics
import subprocess
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
MIRROR = (REPO / "tests" / "TestData" / "ActiveSyntax" / "bench" / "phase0-agent-native"
          / "latency" / "fixture-10k" / "src")

UNRELATED = """module Unrelated Unrelated block
  module UnrelatedModule public
    func Answer public (int:x) → int
      !
      return (x + 42)
"""

BASE = """module Shapes Shapes block
  class Base
    func Area virtual (int:x) → int
      !
      return (x * 2)
"""

DERIVED = """module Shapes Shapes block
  class Derived
    extends Base

    func Area override (int:x) → int
      !
      return (x * 4)
"""

# Edit id -> (file, find, replace, marker). A compiled file other than the
# edited one that does not contain `marker` names nothing in the edited module.
EDITS = {
    "a": ("unrelated.calr", "(x + 42)", "(x + 43)", "Unrelated."),
    "b": ("l3m01.calr", "return (@base + 84)", "return (@base + 85)", "L3M01."),
    "c": ("base.calr", "return (x * 2)", "return (x * 3)", "extends Base"),
}

CSPROJ = """<Project Sdk="Microsoft.NET.Sdk;Calor.Sdk/{version}">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
"""

NUGET_CONFIG = """<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="calor-local" value="{feed}" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="calor-local"><package pattern="Calor.Sdk" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"""

TASK_TIME = re.compile(r"^\s*(\d+) ms\s+CompileCalor\s+(\d+) calls", re.M)
COMPILED = re.compile(r"Compiling Calor: (\S+?\.calr) ->")
SKIPPED = re.compile(r"Calor: skipping \(up-to-date\): (\S+?\.calr)")


def version():
    text = (REPO / "Directory.Build.props").read_text(encoding="utf-8")
    return re.search(r"<Version>(.*?)</Version>", text).group(1)


def run(cmd, cwd, env, check=True):
    proc = subprocess.run(cmd, cwd=cwd, env=env, capture_output=True, text=True)
    if check and proc.returncode != 0:
        raise RuntimeError(f"{' '.join(cmd)} exited {proc.returncode}\n{proc.stdout[-4000:]}\n{proc.stderr[-2000:]}")
    return proc


def build(project, env):
    t0 = time.monotonic()
    proc = run(["dotnet", "build", "--no-restore", "-nologo", "-v:n", "-clp:PerformanceSummary",
                "-p:CalorVerbose=true"], project, env, check=False)
    wall = round((time.monotonic() - t0) * 1000)
    out = proc.stdout
    task = TASK_TIME.findall(out)
    compiled = sorted({Path(p).name for p in COMPILED.findall(out)})
    skipped = sorted({Path(p).name for p in SKIPPED.findall(out)})
    return {
        "exitCode": proc.returncode,
        "wallMs": wall,
        "taskMs": int(task[0][0]) if task else None,
        "compiled": compiled,
        "skipped": skipped,
        "errors": sorted(set(re.findall(r"error \w+\d+: [^\r\n]*", out)))[:20],
        "warnings": len(set(re.findall(r"warning (Calor\d+)", out))),
    }


def median_row(runs, project_files, marker=None, edited=None):
    ok = all(r["exitCode"] == 0 and r["taskMs"] is not None for r in runs)
    row = {
        "runs": len(runs),
        "exitCodes": [r["exitCode"] for r in runs],
        "wallMs": statistics.median(r["wallMs"] for r in runs),
        "taskMs": statistics.median(r["taskMs"] for r in runs) if ok else None,
        "taskMsRuns": [r["taskMs"] for r in runs],
        "wallMsRuns": [r["wallMs"] for r in runs],
        "compiled": statistics.median(len(r["compiled"]) for r in runs),
        "skipped": statistics.median(len(r["skipped"]) for r in runs),
        "compiledCountsRuns": [len(r["compiled"]) for r in runs],
        "calorFiles": len(project_files),
        "measurable": ok,
    }
    if not ok:
        row["cause"] = "; ".join(sorted({e for r in runs for e in r["errors"]})) or "build failed"
    if marker is not None:
        first = runs[0]["compiled"]
        unrelated = [f for f in first if f != edited and marker not in project_files[f]]
        row["compiledFiles"] = first
        row["compiledNamingNothingInEditedModule"] = len(unrelated)
    return row


def make_project(root, name, feed, ver, extra):
    project = root / name
    project.mkdir(parents=True)
    for source in sorted(MIRROR.glob("*.calr")):
        shutil.copy2(source, project / source.name)
    for file, text in extra.items():
        (project / file).write_text(text, encoding="utf-8")
    (project / f"{name}.csproj").write_text(CSPROJ.format(version=ver), encoding="utf-8")
    (project / "nuget.config").write_text(NUGET_CONFIG.format(feed=feed), encoding="utf-8")
    return project


def calor_output_dir(project):
    return project / "obj" / "Debug" / "net10.0" / "calor"


def measure_project(project, env, runs, edits):
    files = {p.name: p.read_text(encoding="utf-8") for p in project.glob("*.calr")}
    run(["dotnet", "restore", "-nologo", "-v:q"], project, env)
    result = {"calorFiles": len(files)}

    cold = []
    for _ in range(runs):
        shutil.rmtree(calor_output_dir(project), ignore_errors=True)
        cold.append(build(project, env))
    result["all-compile"] = median_row(cold, files)
    if result["all-compile"]["measurable"] and result["all-compile"]["compiled"] != len(files):
        result["all-compile"]["measurable"] = False
        result["all-compile"]["cause"] = "a cold build did not compile every Calor file"

    warm = [build(project, env) for _ in range(runs)]
    result["no-edit"] = row = median_row(warm, files)
    # Validity rule 1: without a warm cache the edit rows would time a cold compile.
    cache_valid = row["measurable"] and all(len(r["compiled"]) == 0 for r in warm)
    row["validity"] = "held" if cache_valid else "failed"
    if not cache_valid:
        row["cause"] = row.get("cause") or f"warm builds compiled {row['compiledCountsRuns']} Calor files"

    for edit_id in edits:
        file, find, replace, marker = EDITS[edit_id]
        path = project / file
        original = path.read_text(encoding="utf-8")
        if original.count(find) != 1:
            raise RuntimeError(f"edit {edit_id}: {find!r} occurs {original.count(find)} times in {file}")
        timed = []
        for _ in range(runs):
            path.write_text(original.replace(find, replace), encoding="utf-8")
            timed.append(build(project, env))
            path.write_text(original, encoding="utf-8")
            build(project, env)
        row = median_row(timed, files, marker, file)
        if not cache_valid:
            row["measurable"] = False
            row["cause"] = "not measurable: the no-edit validity rule failed (" + result["no-edit"]["cause"] + ")"
        result[edit_id] = row
    return result


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--feed", type=Path, required=True, help="folder holding Calor.Sdk.<version>.nupkg")
    ap.add_argument("--out", type=Path, required=True)
    ap.add_argument("--runs", type=int, default=5)
    ap.add_argument("--keep", action="store_true", help="keep the work directory")
    args = ap.parse_args()
    ver = version()
    feed = args.feed.resolve()
    if not (feed / f"Calor.Sdk.{ver}.nupkg").exists():
        raise SystemExit(f"missing {feed}/Calor.Sdk.{ver}.nupkg")

    work = Path(tempfile.mkdtemp(prefix="ml1-build-"))
    env = dict(os.environ, NUGET_PACKAGES=str(work / "packages"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_NOLOGO="1")
    try:
        p1 = make_project(work, "P1", feed, ver, {"unrelated.calr": UNRELATED})
        p2 = make_project(work, "P2", feed, ver,
                          {"unrelated.calr": UNRELATED, "base.calr": BASE, "derived.calr": DERIVED})
        commit = subprocess.run(["git", "rev-parse", "HEAD"], capture_output=True, text=True,
                                cwd=REPO).stdout.strip()
        result = {
            "schema": "ml1-build/1",
            "commit": commit,
            "dotnetSdk": subprocess.run(["dotnet", "--version"], capture_output=True, text=True).stdout.strip(),
            "calorSdk": ver,
            "fixture": str(MIRROR.relative_to(REPO)),
            "runsPerRow": args.runs,
            "properties": "default (no Calor properties set); -p:CalorVerbose=true for file counts",
            "P1": measure_project(p1, env, args.runs, ["a", "b"]),
            "P2": measure_project(p2, env, args.runs, ["a", "b", "c"]),
        }
    finally:
        if args.keep:
            print(f"kept {work}")
        else:
            shutil.rmtree(work, ignore_errors=True)

    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    for project in ("P1", "P2"):
        for name, row in result[project].items():
            if isinstance(row, dict):
                print(f"{project} {name:11} wall {row['wallMs']:>7} ms  task {row['taskMs']} ms  "
                      f"compiled {row['compiled']}/{row['calorFiles']}  skipped {row['skipped']}"
                      + ("" if row["measurable"] else f"  NOT MEASURABLE: {row.get('cause')}"))
    print(f"wrote {args.out}")


if __name__ == "__main__":
    sys.exit(main())
