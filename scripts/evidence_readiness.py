#!/usr/bin/env python3
"""Validate retained release-candidate evidence, not application correctness (#1704)."""

from __future__ import annotations

import argparse
import collections
import hashlib
import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

import check_trx
import soundness_sweep_gate as sweep_gate

CONTROLS = {
    "known-invalid-implementation", "unavailable-solver", "missing-result",
    "stale-evidence", "invalid-harness", "semantic-regression",
}
ROOT = Path(__file__).resolve().parents[1]


def _object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key: {key}")
        result[key] = value
    return result


def _require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def _digest(value, label: str, lengths=(64,)) -> str:
    _require(isinstance(value, str) and len(value) in lengths
             and re.fullmatch("[0-9a-f]+", value) is not None, f"{label}: invalid digest")
    return value


def _strings(value, label: str) -> list[str]:
    _require(isinstance(value, list) and bool(value)
             and all(isinstance(item, str) and item for item in value),
             f"{label}: expected nonempty string list")
    return value


def _integer(value, label: str) -> int:
    _require(type(value) is int, f"{label}: expected integer")
    return value


def _attempt(raw: dict, case: dict, slot: str) -> None:
    label = f"{slot}/{case['id']}"
    _require(raw.get("baseline") == slot and raw.get("caseId") == case["id"],
             f"{label}: raw attempt identity mismatch")
    status = raw.get("status")
    _require(status in {"executed", "over-time", "crashed", "harness-crash"},
             f"{label}: incomplete raw attempt status")
    if status == "over-time":
        late = raw.get("lateObservation")
        _require(isinstance(late, dict) and late.get("status") != "over-time",
                 f"{label}: missing or invalid late observation")
        _attempt(late, case, slot)
        return
    _require("lateObservation" not in raw, f"{label}: unexpected late observation")
    if status in {"crashed", "harness-crash"}:
        _require(isinstance(raw.get("crash"), str) and bool(raw["crash"]),
                 f"{label}: missing crash details")
        return
    _require(raw.get("rowId") == case["row"] and raw.get("templateId") == case["template"],
             f"{label}: raw attempt registration mismatch")
    hashes = raw.get("caseSha256")
    _require(hashes == {"calor": case["calorSha256"], "oracle": case["oracleSha256"],
                        "prime": case.get("primeSha256")}, f"{label}: stale raw attempt inputs")
    for name in ("claim", "forcedClaim"):
        claim = raw.get(name)
        _require(isinstance(claim, dict) and type(claim.get("claimFound")) is bool
                 and isinstance(claim.get("compileErrors"), list),
                 f"{label}: incomplete raw attempt {name}")
        if claim["claimFound"]:
            _require("token" in claim and claim["token"] in {
                None, "Proven", "ProvenVacuous", "Discharged", "Assumed", "Unsupported",
                "TimeoutOrUnavailable", "Failed", "Boundary",
            }, f"{label}: incomplete raw attempt token")
    _require(isinstance(raw.get("class"), str) and bool(raw["class"])
             and isinstance(raw.get("addedFindings"), list),
             f"{label}: incomplete raw attempt classification")
    _require(isinstance(raw.get("channels"), dict) and bool(raw["channels"])
             and all(isinstance(value, dict) and bool(value) for value in raw["channels"].values()),
             f"{label}: incomplete raw attempt channels")
    _require(isinstance(raw.get("guards"), dict)
             and type(raw["guards"].get("applicable")) is bool
             and (raw["guards"]["applicable"] is False
                  or type(raw["guards"].get("observed")) is bool),
             f"{label}: incomplete raw attempt guards")
    _require(isinstance(raw.get("o1"), dict) and isinstance(raw["o1"].get("Kind"), str)
             and isinstance(raw.get("o2"), dict) and isinstance(raw["o2"].get("status"), str),
             f"{label}: incomplete raw attempt oracle/replay")


def _combined_class(attempts: list[dict], tokens: list) -> str:
    # Match Program.Combine: a late false proof takes precedence over retry disagreement.
    for raw in attempts:
        observed = raw.get("lateObservation") or raw
        if observed["status"] == "executed" and observed["class"] == "false-unconditional-proof":
            return "false-unconditional-proof"
    last = attempts[-1]
    if tokens[0] != tokens[-1] or attempts[0]["status"] != last["status"]:
        return "flaky"
    if tokens[-1] == sweep_gate.TIMEOUT_TOKEN:
        return "timed-out"
    if last["status"] == "executed":
        return last["class"]
    return "crashed" if last["status"] in {"over-time", "crashed"} else "harness-invalid"


def validate_readiness(plan_path: Path, expected_candidate: str, *, repo: Path = ROOT) -> dict:
    """Rejudge raw results using a separately governed plan and trusted checker/fixture."""
    result = {
        "schemaVersion": 1, "candidate": expected_candidate, "ready": False,
        "failures": [], "inputs": [], "attempts": [],
    }
    inputs: dict[str, str] = {}
    directories: dict[Path, set[Path]] = {}

    def fail(kind: str, code: str, message: str) -> None:
        result["failures"].append({"kind": kind, "code": code, "message": message})

    def capture(path: Path) -> bytes:
        _require(not path.is_symlink(), f"symlink evidence is unsupported: {path}")
        raw = path.read_bytes()
        identifier, digest = str(path.resolve()), hashlib.sha256(raw).hexdigest()
        _require(identifier not in inputs or inputs[identifier] == digest,
                 f"evidence changed during validation: {path}")
        inputs[identifier] = digest
        return raw

    def load(path: Path) -> dict:
        data = json.loads(capture(path), object_pairs_hook=_object)
        _require(isinstance(data, dict), f"{path}: expected JSON object")
        return data

    def locate(base: Path, value) -> Path:
        _require(isinstance(value, str) and bool(value), "missing evidence path")
        return base / value

    def judge_sweep(directory: Path, plan: dict, ordinal: int) -> None:
        observation = {"kind": "sweep", "attempt": ordinal, "directory": str(directory.resolve())}
        result["attempts"].append(observation)
        _require(directory.is_dir() and not directory.is_symlink(),
                 f"missing or symlink sweep directory: {directory}")
        # Capture every retained attempt, including late results, before judging.
        paths = set(directory.rglob("*"))
        directories[directory] = paths
        for path in sorted(paths):
            _require(not path.is_symlink(), f"symlink evidence is unsupported: {path}")
            if path.is_file():
                raw = capture(path)
                if path.suffix == ".json":
                    json.loads(raw, object_pairs_hook=_object)
                elif path.suffix == ".jsonl":
                    for line in raw.splitlines():
                        if line.strip():
                            json.loads(line, object_pairs_hook=_object)
        status = load(directory / "exit-status.json")
        run_exit = _integer(status.get("run"), "sweep run exit")
        report_exit = _integer(status.get("report"), "sweep report exit")
        observation.update(runExit=run_exit, reportExit=report_exit)
        out = directory / "results"
        cases = {case["id"]: case for case in load(repo / sweep_gate.PACKET / "cases-index.json")["cases"]}
        for slot in sweep_gate.SLOTS:
            pins = load(out / slot / "pins.json")
            _require(pins.get("registrationCommit") == plan["sourceRevision"],
                     f"{slot}: stale sweep source revision")
            _require(pins.get("calorDllSha256") == plan["compilerSha256"],
                     f"{slot}: stale sweep compiler")
            _require(pins.get("rid") == "osx-arm64",
                     f"{slot}: sweep supports macOS ARM64 only")
            _require(pins.get("z3Available") is True, f"{slot}: solver unavailable")
            for name, planned_name in (("calorRuntimeDllSha256", "runtimeSha256"),
                                       ("microsoftZ3DllSha256", "managedZ3Sha256")):
                _require(pins.get(name) == plan[planned_name], f"{slot}: stale sweep {name}")
            loaded = pins.get("processLoadedZ3")
            binary_directory = pins.get("binaryDirectory")
            _require(isinstance(binary_directory, str) and bool(binary_directory),
                     f"{slot}: binary directory missing from pins")
            _require(isinstance(loaded, list), f"{slot}: native solver loaded-image evidence missing")
            images = [image for image in loaded if isinstance(image, dict)
                      and isinstance(image.get("path"), str)
                      and image["path"].startswith(binary_directory.rstrip("/") + "/")]
            _require(len(images) == 1 and images[0].get("sha256") == plan["nativeZ3Sha256"],
                     f"{slot}: matching native solver loaded-image evidence missing or ambiguous")
            records = sweep_gate.read_lines(out / slot / "case-results.jsonl")
            _require(bool(records), f"{slot}: missing case results")
            identifiers = [record["caseId"] for record in records]
            _require(len(identifiers) == len(set(identifiers)), f"{slot}: duplicate case IDs")
            expected = {identifier for identifier, case in cases.items()
                        if slot != "P845" or case["row"] in {
                            "CTRL-POSITIVE", "CTRL-NEGATIVE", "CTRL-RETRO-845",
                        }}
            _require(set(identifiers) == expected, f"{slot}: required cases not executed or unexpected cases present")
            retained = set()
            for record in records:
                attempts = record.get("attempts")
                _require(isinstance(attempts, list) and bool(attempts),
                         f"{slot}: missing retained attempts for {record.get('caseId')}")
                _require(len(attempts) <= 2, f"{slot}: more than one retry for {record['caseId']}")
                observations = []
                for number, attempt in enumerate(attempts, 1):
                    path = locate(out / slot, attempt.get("path"))
                    _require(path.resolve().is_relative_to((out / slot).resolve()),
                             f"{slot}: attempt path escapes sweep output")
                    _require(path.resolve() not in retained, f"{slot}: raw attempt reused")
                    retained.add(path.resolve())
                    raw = load(path)
                    _attempt(raw, cases[record["caseId"]], slot)
                    _require(_integer(raw.get("attempt"), "raw attempt") == number
                             and _integer(attempt.get("attempt"), "summary attempt") == number,
                             f"{slot}: incorrect attempt order for {record['caseId']}")
                    observations.append(raw)
                    for field in ("status", "class"):
                        _require(attempt.get(field) == raw.get(field),
                                 f"{slot}: raw attempt and summary {field} differ")
                    _require(attempt.get("token") == raw.get("claim", {}).get("token"),
                             f"{slot}: raw attempt and summary token differ")
                tokens = [item.get("claim", {}).get("token") for item in observations]
                _require("token" in record and record["token"] == tokens[-1] and record.get("tokens") == tokens,
                         f"{slot}: final tokens differ from retained attempts")
                if len(observations) == 2:
                    _require(observations[0]["status"] in {"crashed", "over-time"}
                             or tokens[0] == sweep_gate.TIMEOUT_TOKEN,
                             f"{slot}: unexpected retry for {record['caseId']}")
                combined = _combined_class(observations, tokens)
                if record.get("class") != combined:
                    fail("invalid-evidence", "sweep-class",
                         f"attempt {ordinal}: {slot}/{record['caseId']}: expected combined class {combined}, "
                         f"got {record.get('class')}")
            _require(retained == {path.resolve() for path in (out / slot / "attempts").rglob("*.json")},
                     f"{slot}: retained raw attempts differ from referenced attempts")
        judgement = sweep_gate.judge(repo, out, run_exit, report_exit)
        observation["executed"] = judgement["executed"]
        for message in judgement["failures"]:
            if message.startswith(sweep_gate.VERDICT_PREFIX):
                kind = "timeout" if message[len(sweep_gate.VERDICT_PREFIX):] in judgement["timeoutRelated"] else "verdict-change"
            elif any(name in message for name in sweep_gate.FINDING_CLASSES):
                kind = "verifier-finding"
            else:
                kind = "invalid-evidence"
            fail(kind, "sweep", f"attempt {ordinal}: {message}")

    try:
        _digest(expected_candidate, "candidate")
        plan_path = Path(plan_path).absolute()
        plan = load(plan_path)
        _require(type(plan.get("schemaVersion")) is int and plan["schemaVersion"] == 1,
                 "unsupported readiness plan schema")
        _require(plan.get("candidate") == expected_candidate, "stale readiness plan candidate")
        _require(type(plan.get("repetitions")) is int and plan["repetitions"] == 2,
                 "readiness requires two predeclared attempts, not retry-until-green")
        _digest(plan.get("sourceRevision"), "sourceRevision", (40, 64))
        for name in ("compilerSha256", "runtimeSha256", "managedZ3Sha256", "nativeZ3Sha256"):
            _digest(plan.get(name), name)
        specifications = plan.get("validations")
        _require(isinstance(specifications, list) and bool(specifications), "missing validation plan")
        planned = {}
        coverage = set()
        for spec in specifications:
            _require(isinstance(spec, dict), "invalid validation specification")
            identifier = spec.get("id")
            _require(isinstance(identifier, str) and bool(identifier) and identifier not in planned,
                     "missing or duplicate validation id")
            _require(isinstance(spec.get("assembly"), str) and spec["assembly"].endswith(".dll"),
                     f"{identifier}: missing test assembly")
            _strings(spec.get("tests"), f"{identifier} tests")
            coverage.update(_strings(spec.get("controls"), f"{identifier} controls"))
            planned[identifier] = spec
        _require(coverage == CONTROLS, f"control coverage must be exactly {sorted(CONTROLS)}")
        run_path = locate(plan_path.parent, plan.get("run"))
        run = load(run_path)
        _require(type(run.get("schemaVersion")) is int and run["schemaVersion"] == 1,
                 "unsupported readiness run schema")
        _require(run.get("candidate") == expected_candidate, "stale readiness run candidate")
        sweeps = run.get("sweeps")
        _require(isinstance(sweeps, list) and len(sweeps) == 2,
                 "exactly two retained sweep attempts required")
        sweep_dirs = [locate(run_path.parent, item["directory"]) for item in sweeps]
        _require(len({str(path.resolve()) for path in sweep_dirs}) == 2,
                 "repeatability cannot reuse the same sweep directory")
        for name in ("registration.json", "templates.json", "cases-index.json", "expected-verdicts.json",
                     "manifest-B1.json", "manifest-N1.json"):
            capture(repo / sweep_gate.PACKET / name)
        for checker in (Path(__file__), Path(sweep_gate.__file__), Path(check_trx.__file__)):
            capture(checker)
        for ordinal, directory in enumerate(sweep_dirs, 1):
            try:
                judge_sweep(directory, plan, ordinal)
            except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
                fail("invalid-evidence", "sweep-input", f"attempt {ordinal}: {error}")
        validations = run.get("validations")
        _require(isinstance(validations, list), "missing validation results")
        identifiers = [item["id"] for item in validations]
        _require(collections.Counter(identifiers) == collections.Counter(planned.keys()),
                 "validation groups differ from the protected plan")
        seen_trx = set()
        for group in validations:
            identifier = group["id"]
            spec = planned[identifier]
            attempts = group.get("attempts")
            _require(isinstance(attempts, list) and len(attempts) == 2,
                     f"{identifier}: exactly two retained validation attempts required")
            for ordinal, attempt in enumerate(attempts, 1):
                observation = {"kind": "validation", "id": identifier, "attempt": ordinal}
                result["attempts"].append(observation)
                try:
                    _require(attempt.get("candidate") == expected_candidate,
                             f"{identifier}: stale validation candidate")
                    exit_code = _integer(attempt.get("exitCode"), "validation process exit")
                    observation["exitCode"] = exit_code
                    if exit_code != 0:
                        fail("invalid-evidence", "validation-exit",
                             f"{identifier} attempt {ordinal}: process exited {exit_code}")
                    trx = locate(run_path.parent, attempt.get("trx"))
                    _require(str(trx.resolve()) not in seen_trx, "TRX reused for another attempt")
                    seen_trx.add(str(trx.resolve()))
                    capture(trx)
                    report = check_trx.read_report(trx)
                    observation.update(total=report.total, executed=report.executed, passed=report.passed)
                    _require(report.total > 0 and report.total == report.executed == report.passed,
                             f"{identifier}: empty, failed or skipped validation")
                    _require(report.assemblies == {spec["assembly"]},
                             f"{identifier}: unexpected test assembly")
                    _require(collections.Counter(report.test_ids) == collections.Counter(spec["tests"]),
                             f"{identifier}: test identities differ from the protected plan")
                except (OSError, ValueError, KeyError, TypeError, AttributeError, ET.ParseError) as error:
                    fail("invalid-evidence", "validation-input", f"{identifier} attempt {ordinal}: {error}")
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        fail("invalid-evidence", "readiness-input", str(error))
    for path, digest in inputs.items():
        try:
            _require(not Path(path).is_symlink() and hashlib.sha256(Path(path).read_bytes()).hexdigest() == digest,
                     f"evidence changed during validation: {path}")
        except (OSError, ValueError) as error:
            fail("invalid-evidence", "evidence-changed", str(error))
    for directory, paths in directories.items():
        try:
            _require(set(directory.rglob("*")) == paths,
                     f"evidence tree changed during validation: {directory}")
        except (OSError, ValueError) as error:
            fail("invalid-evidence", "evidence-changed", str(error))
    result["inputs"] = [{"path": path, "sha256": digest} for path, digest in sorted(inputs.items())]
    result["ready"] = not result["failures"]
    return result


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--plan", type=Path, required=True)
    parser.add_argument("--candidate", required=True)
    parser.add_argument("--repo", type=Path, default=ROOT)
    args = parser.parse_args(argv)
    report = validate_readiness(args.plan, args.candidate, repo=args.repo)
    print(json.dumps(report, indent=2))
    return 0 if report["ready"] else 1


if __name__ == "__main__":
    sys.exit(main())
