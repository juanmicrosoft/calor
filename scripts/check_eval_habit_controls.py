#!/usr/bin/env python3
"""Manually inspect item-9 candidate controls without running programs or agents.

This is not a CI gate or the reviewed classifier's conformance suite.
"""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile


ROOT = Path(__file__).resolve().parents[1]
REGISTRATION = ROOT / "bench/phase0-agent-native/registrations/eval-0.30.json"
CONTROLS = ROOT / "tests/TestData/Evaluation/eval-0.30-habit-controls.json"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--compiler", type=Path, required=True, help="Built calor.dll to test")
    args = parser.parse_args()
    compiler = args.compiler.resolve(strict=True)
    controls = json.loads(CONTROLS.read_text(encoding="utf-8"))["controls"]
    registration = json.loads(REGISTRATION.read_text(encoding="utf-8"))
    rubric = registration["items"]["9"]["rubric"]
    if not isinstance(rubric, dict) or set(rubric) != set(registration["items"]["9"]["forms"]):
        raise ValueError("The candidate rubric must cover exactly the registered forms")
    control_ids = {control["id"] for control in controls}
    if len(control_ids) != len(controls):
        raise ValueError("Duplicate control IDs")
    if {identifier for rule in rubric.values() for identifier in rule["controls"]} != control_ids:
        raise ValueError("Rubric control references differ from the fixture")
    for form, rule in rubric.items():
        if not rule["codes"]:
            raise ValueError(f"{form}: missing diagnostic codes")
        for field in ("referencePattern", "editPattern"):
            re.compile(rule[field])
    failures = []
    results = {}
    with tempfile.TemporaryDirectory(prefix="calor-habit-controls-") as directory:
        root = Path(directory)
        environment = {**os.environ, "CALOR_HOME": str(root / "home")}
        for control in controls:
            path = root / (control["id"] + ".calr")
            path.write_text(control["source"], encoding="utf-8")
            completed = subprocess.run(
                ["dotnet", str(compiler), "--input", str(path), "--output",
                 str(path.with_suffix(".g.cs")), "--format", "json", "--no-telemetry"],
                text=True, encoding="utf-8", capture_output=True, timeout=60,
                env=environment, cwd=root,
            )
            try:
                envelope = json.loads(completed.stdout)
            except json.JSONDecodeError as error:
                raise RuntimeError(
                    f"{control['id']}: compiler did not return JSON (exit {completed.returncode})\n"
                    f"stdout: {completed.stdout}\nstderr: {completed.stderr}"
                ) from error
            errors = [d for d in envelope["diagnostics"] if d["severity"] == "error"]
            codes = sorted({d["code"] for d in errors})
            results[control["id"]] = codes
            print(f"{control['id']}: exit={completed.returncode} codes={codes}")
            for diagnostic in errors:
                location = diagnostic["location"]
                print(f"  {diagnostic['code']}:{location['line']}:{location['column']} {diagnostic['message']}")
            if codes != sorted(control["errorCodes"]) or completed.returncode != (1 if codes else 0):
                failures.append(f"{control['id']}: compiler outcome differs from fixture")
            if control.get("messageContains") and not any(
                control["messageContains"] in d["message"] for d in errors
            ):
                failures.append(f"{control['id']}: expected diagnostic detail missing")
            if anchor := control.get("diagnosticAt"):
                if not any(d["code"] == anchor["code"]
                           and d["location"]["line"] == anchor["line"]
                           and d["location"]["column"] == anchor["column"] for d in errors):
                    failures.append(f"{control['id']}: expected diagnostic source location missing")
            rule = rubric[control["form"]]
            coincidence = bool(set(codes).intersection(rule["codes"])) and bool(
                re.search(rule["editPattern"], control.get("editText", control["source"]))
            )
            expected_match = (
                control["disposition"] == "candidate-event"
                or control.get("candidateMatch", False)
                or control.get("coincidenceLimit", False)
            )
            if coincidence != expected_match:
                failures.append(f"{control['id']}: candidate pattern/code expectation differs")
            if control.get("coincidenceLimit"):
                print("  LIMIT: regex/code coincidence would count this negative control; attribution is required.")
            if control.get("retrievalMiss"):
                print("  LIMIT: raw-edit filter misses the wrong form; do not convert this to a false/zero event.")
        for control in controls:
            if control.get("repair") and results[control["repair"]]:
                failures.append(f"{control['id']}: native repair does not compile")
    mirror = ROOT / "tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs"
    for form, rule in rubric.items():
        pairs = []
        for pair in registration["design"]["pairs"]:
            sources = list((mirror / pair / "reference/calor").glob("*.calr"))
            if not sources:
                raise ValueError(f"{pair}: missing reference sources")
            if any(re.search(rule["referencePattern"], line) for path in sources
                   for line in path.read_text(encoding="utf-8").splitlines()):
                pairs.append(pair)
        expected = registration["items"]["9"]["referenceCoverage"][form]
        if pairs != expected["pairs"]:
            failures.append(f"{form}: reference eligibility differs: {pairs}")
        planned_runs = len(pairs) * registration["design"]["validRunsPerCell"]
        if planned_runs != expected["plannedEligibleRuns"]:
            failures.append(f"{form}: planned denominator differs")
        print(f"REFERENCE {form}: pairs={len(pairs)} plannedEligibleRuns={planned_runs} {pairs}")
    if failures:
        raise SystemExit("\n".join(failures))
    print(f"PASS: {len(controls)} compiler controls; no generated program or agent executed.")


if __name__ == "__main__":
    main()
