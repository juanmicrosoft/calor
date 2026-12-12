#!/usr/bin/env python3
"""#1818 item 3: `calor check` edit-to-result latency.

Times `calor check <dir> --format json` on two subjects:

  pair     one module and one xUnit test (the shape of the ValidationLoopTests fixture)
  fixture  the 106 files of the 0.30 latency-fixture mirror plus one xUnit test file

One cold run, then --runs runs (default 5), each after a one-file body-only
edit (two spellings alternate, so every run sees changed source). Reports the
total wall time and the three segments from the result's `durationMs`
(#1818 item 3): `compile` (in-process compile and contract verification),
`build` (the `dotnet build` child process) and `test` (the `dotnet test` child).

Validity rule 2: every timed run must report its `compile` stage as `passed`,
since a compile error skips build and test. A run that does not is recorded
with its exit code and cause, and the subject is marked not measurable.

Usage:
  measure-check.py --calor <path/to/calor.dll> --out result.json [--runs 5]
"""
import argparse
import json
import os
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

PAIR_SOURCE = """module MathUtil MathUtil block
  module MathUtilModule public
    func Add public (int:a, int:b) → int
      !
      return (a + b)
"""

PAIR_TEST = """using Xunit;
public sealed class MathTests
{
    [Fact]
    public void Sum() => Assert.Equal(5, MathUtil.MathUtilModule.Add(2, 3));
}
"""

FIXTURE_TEST = """using Xunit;
public sealed class FixtureTests
{
    [Fact]
    public void Clamp() => Assert.Equal(3, L3M01.L3M01Module.l3m01_fn01(1, 1));
}
"""

# Subject -> (edited file, spelling A, spelling B). Body-only; tests stay green.
EDITS = {
    "pair": ("math.calr", "return (a + b)", "return (b + a)"),
    "fixture": ("l3m01.calr", "return (@base + 84)", "return (@base + 85)"),
}


def make_subject(root, name):
    subject = root / name
    (subject / "tests").mkdir(parents=True)
    if name == "pair":
        (subject / "math.calr").write_text(PAIR_SOURCE, encoding="utf-8")
        (subject / "tests" / "MathTests.cs").write_text(PAIR_TEST, encoding="utf-8")
    else:
        for source in sorted(MIRROR.glob("*.calr")):
            shutil.copy2(source, subject / source.name)
        (subject / "tests" / "FixtureTests.cs").write_text(FIXTURE_TEST, encoding="utf-8")
    return subject


def check(calor, subject):
    t0 = time.monotonic()
    proc = subprocess.run(["dotnet", str(calor), "check", str(subject), "--format", "json"],
                          capture_output=True, text=True)
    wall = round((time.monotonic() - t0) * 1000)
    try:
        data = json.loads(proc.stdout)
    except json.JSONDecodeError:
        return {"exitCode": proc.returncode, "wallMs": wall, "compileStatus": None,
                "cause": (proc.stdout + proc.stderr)[-1500:]}
    stages = {s["name"]: s for s in data.get("stages", [])}
    run = {
        "exitCode": proc.returncode,
        "wallMs": wall,
        "compileStatus": stages.get("compile", {}).get("status"),
        "compileMs": stages.get("compile", {}).get("durationMs"),
        "buildMs": stages.get("build", {}).get("durationMs"),
        "testMs": stages.get("test", {}).get("durationMs"),
        "stages": {name: s.get("status") for name, s in stages.items()},
        "testsRun": data.get("testsRun"),
        "contractsChecked": data.get("contractsChecked"),
    }
    if proc.returncode != 0:
        run["cause"] = "; ".join(f"{f['stage']}: {f['message']}" for f in data.get("failures", []))[:1500]
    return run


def med(runs, key):
    values = [r[key] for r in runs if r.get(key) is not None]
    return statistics.median(values) if len(values) == len(runs) else None


def measure(calor, subject, name, runs):
    file, a, b = EDITS[name]
    path = subject / file
    original = path.read_text(encoding="utf-8")
    if original.count(a) != 1:
        raise RuntimeError(f"{name}: {a!r} occurs {original.count(a)} times in {file}")
    cold = check(calor, subject)
    timed = []
    text = original
    for i in range(runs):
        text = text.replace(a, b) if i % 2 == 0 else text.replace(b, a)
        path.write_text(text, encoding="utf-8")
        timed.append(check(calor, subject))
    path.write_text(original, encoding="utf-8")
    valid = all(r["compileStatus"] == "passed" for r in timed)
    row = {
        "calorFiles": len(list(subject.glob("*.calr"))),
        "cold": cold,
        "runs": timed,
        "exitCodes": [r["exitCode"] for r in timed],
        "wallMs": med(timed, "wallMs"),
        "compileMs": med(timed, "compileMs"),
        "buildMs": med(timed, "buildMs"),
        "testMs": med(timed, "testMs"),
        "validity": "held" if valid else "failed",
        "measurable": valid,
    }
    if not valid:
        row["cause"] = "; ".join(sorted({r.get("cause") or f"compile {r['compileStatus']}"
                                         for r in timed if r["compileStatus"] != "passed"}))
    return row


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--calor", type=Path, required=True, help="path to calor.dll")
    ap.add_argument("--out", type=Path, required=True)
    ap.add_argument("--runs", type=int, default=5)
    args = ap.parse_args()
    work = Path(tempfile.mkdtemp(prefix="ml1-check-"))
    try:
        commit = subprocess.run(["git", "rev-parse", "HEAD"], capture_output=True, text=True,
                                cwd=REPO).stdout.strip()
        result = {
            "schema": "ml1-check/1",
            "commit": commit,
            "dotnetSdk": subprocess.run(["dotnet", "--version"], capture_output=True, text=True).stdout.strip(),
            "fixture": str(MIRROR.relative_to(REPO)),
            "runsPerRow": args.runs,
        }
        for name in ("pair", "fixture"):
            result[name] = measure(args.calor.resolve(), make_subject(work, name), name, args.runs)
    finally:
        shutil.rmtree(work, ignore_errors=True)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    for name in ("pair", "fixture"):
        r = result[name]
        print(f"{name:8} wall {r['wallMs']} ms  compile {r['compileMs']} ms  build {r['buildMs']} ms  "
              f"test {r['testMs']} ms  exit {r['exitCodes']}"
              + ("" if r["measurable"] else f"  NOT MEASURABLE: {r['cause']}"))
    print(f"wrote {args.out}")


if __name__ == "__main__":
    sys.exit(main())
