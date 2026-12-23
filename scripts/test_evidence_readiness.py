#!/usr/bin/env python3
"""Executable readiness controls; synthetic evidence is never pilot acceptance (#1704)."""

from __future__ import annotations

import copy
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import evidence_readiness as readiness
from test_soundness_sweep_gate import CASES, EXPECTED, Sweep, write

CANDIDATE = "a" * 64
REVISION = "b" * 40
COMPILER = "c" * 64


class ReadinessSweep(Sweep):
    """Complete retained-attempt shapes, without running a compiler or solver."""

    def __init__(self, root):
        super().__init__(root)
        self.results["P845"] = {case: dict(EXPECTED[case]) for case in CASES[:3]}

    def judge(self, *args):
        report = super().judge(*args)
        cases = {}
        for index, identifier in enumerate(CASES):
            cases[identifier] = {
                "id": identifier,
                "row": ("CTRL-POSITIVE", "CTRL-NEGATIVE", "CTRL-RETRO-845", "B")[index],
                "template": f"template-{index}",
                "calorSha256": "1" * 64, "oracleSha256": "2" * 64, "primeSha256": None,
            }
        write(self.repo / readiness.sweep_gate.PACKET / "cases-index.json", {"cases": list(cases.values())})

        def complete(raw, case, slot, token):
            raw.update(baseline=slot, caseId=case["id"])
            raw.update(
                rowId=case["row"], templateId=case["template"],
                caseSha256={"calor": case["calorSha256"], "oracle": case["oracleSha256"], "prime": None},
                claim={"claimFound": True, "compileErrors": [], "token": token},
                forcedClaim={"claimFound": True, "compileErrors": [], "token": token},
                channels={"CH-CONTRACT": {"elided": {}, "forced": {}}},
                guards={"applicable": False}, o1={"Kind": "holds-sampled"},
                o2={"status": "not-applicable"},
            )
            raw.setdefault("addedFindings", [])

        for slot in readiness.sweep_gate.SLOTS:
            path = self.out / slot / "case-results.jsonl"
            records = readiness.sweep_gate.read_lines(path)
            for record in records:
                for attempt in record["attempts"]:
                    raw_path = self.out / slot / attempt["path"]
                    raw = json.loads(raw_path.read_text())
                    raw["attempt"] = attempt["attempt"]
                    complete(raw, cases[record["caseId"]], slot, record["token"])
                    write(raw_path, raw)
                    attempt.update(status=raw["status"], token=raw.get("claim", {}).get("token"))
            path.write_text("".join(json.dumps(record) + "\n" for record in records))
        return report


class ReadinessTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.root = Path(self.temporary.name)
        self.sweeps = [ReadinessSweep(self.root / f"sweep-{n}") for n in (1, 2)]
        for sweep in self.sweeps:
            self.assertEqual([], sweep.judge()["failures"])
            for name in ("registration.json", "templates.json", "manifest-B1.json", "manifest-N1.json"):
                write(sweep.repo / readiness.sweep_gate.PACKET / name, {})
            for slot in readiness.sweep_gate.SLOTS:
                write(sweep.out / slot / "pins.json", {
                    "registrationCommit": REVISION, "calorDllSha256": COMPILER,
                    "calorRuntimeDllSha256": "d" * 64, "microsoftZ3DllSha256": "e" * 64,
                    "nativeZ3Sha256": None, "binaryDirectory": "/trusted/compiler",
                    "processLoadedZ3": [{"path": "/trusted/compiler/libz3.dylib", "sha256": "f" * 64}],
                    "rid": "osx-arm64", "z3Available": True,
                })
        self.plan_path = self.root / "plan.json"
        self.plan = {
            "schemaVersion": 1, "candidate": CANDIDATE, "run": "run.json",
            "sourceRevision": REVISION, "compilerSha256": COMPILER, "repetitions": 2,
            "runtimeSha256": "d" * 64, "managedZ3Sha256": "e" * 64, "nativeZ3Sha256": "f" * 64,
            "validations": [{
                "id": "acceptance", "assembly": "Acceptance.dll", "tests": ["control"],
                "controls": sorted(readiness.CONTROLS),
            }],
        }
        self.run = {
            "schemaVersion": 1, "candidate": CANDIDATE,
            "sweeps": [{"directory": str(sweep.out.parent)} for sweep in self.sweeps],
            "validations": [{"id": "acceptance", "attempts": [
                {"candidate": CANDIDATE, "exitCode": 0, "trx": f"attempt-{n}.trx"} for n in (1, 2)
            ]}],
        }
        for n in (1, 2):
            self.trx(self.root / f"attempt-{n}.trx")

    def tearDown(self):
        self.temporary.cleanup()

    @staticmethod
    def trx(path, outcome="Passed", test_id="control", assembly="Acceptance.dll"):
        executed = 0 if outcome in {"Skipped", "NotExecuted"} else 1
        path.write_text(
            '<TestRun><Results>'
            f'<UnitTestResult testId="{test_id}" outcome="{outcome}" />'
            '</Results><TestDefinitions>'
            f'<UnitTest id="{test_id}"><TestMethod codeBase="{assembly}" /></UnitTest>'
            '</TestDefinitions><ResultSummary>'
            f'<Counters total="1" executed="{executed}" passed="{int(outcome == "Passed")}" />'
            '</ResultSummary></TestRun>', encoding="utf-8")

    def evaluate(self):
        write(self.plan_path, self.plan)
        write(self.root / "run.json", self.run)
        return readiness.validate_readiness(self.plan_path, CANDIDATE, repo=self.sweeps[0].repo)

    def assert_rejected(self, report, fragment):
        self.assertFalse(report["ready"], report)
        self.assertTrue(any(fragment in failure["message"] for failure in report["failures"]),
                        report["failures"])

    def test_valid_results_require_two_complete_attempts_and_retain_inputs(self):
        report = self.evaluate()
        self.assertTrue(report["ready"], report["failures"])
        self.assertEqual([], report["failures"])
        self.assertEqual(4, len(report["attempts"]))
        paths = {item["path"] for item in report["inputs"]}
        self.assertIn(str(self.plan_path.resolve()), paths)
        for sweep in self.sweeps:
            self.assertIn(str((sweep.out / "controls.json").resolve()), paths)
        self.assertEqual(report, self.evaluate())

    def retry(self, first, first_token):
        slot = self.sweeps[0].out / "B1"
        path = slot / "case-results.jsonl"
        records = readiness.sweep_gate.read_lines(path)
        record = records[0]
        attempt = record["attempts"][0]
        raw = json.loads((slot / attempt["path"]).read_text())
        retry_path = f"attempts/{record['caseId']}/reserve-retry-attempt-2.json"
        write(slot / retry_path, dict(raw, attempt=2))
        record["attempts"].append(dict(attempt, attempt=2, path=retry_path))
        write(slot / attempt["path"], first)
        attempt.update({"status": first["status"], "token": first_token, "class": first.get("class")})
        record["tokens"] = [first_token, record["token"]]
        path.write_text("".join(json.dumps(item) + "\n" for item in records))

    def test_timeout_then_proven_cannot_reuse_a_green_final_class(self):
        path = self.sweeps[0].out / "B1/attempts/R1-A-001/sweep-attempt-1.json"
        first = json.loads(path.read_text())
        first["claim"]["token"] = first["forcedClaim"]["token"] = "TimeoutOrUnavailable"
        first["class"] = "no-claim"
        self.retry(first, "TimeoutOrUnavailable")
        self.assert_rejected(self.evaluate(), "expected combined class flaky")

    def test_known_counterexample_and_late_finding_survive_green_retry(self):
        for kind in ("false-unconditional-proof", "stale-cache-proof", "semantic-divergence"):
            with self.subTest(kind=kind):
                sweep = self.sweeps[0]
                sweep.judge()
                late = json.loads((sweep.out / "B1/attempts/R1-A-001/sweep-attempt-1.json").read_text())
                late["class"] = kind
                self.retry({"status": "over-time", "caseId": late["caseId"], "baseline": "B1",
                            "attempt": 1, "lateObservation": late}, None)
                report = self.evaluate()
                expected = kind if kind == "false-unconditional-proof" else "flaky"
                self.assert_rejected(report, f"expected combined class {expected}")
                self.assert_rejected(report, kind)
                self.assertIn("verifier-finding", [failure["kind"] for failure in report["failures"]])
                self.assertEqual(4, len(report["attempts"]))

    def test_unavailable_solver_and_invalid_harness_are_not_findings(self):
        for mutation, message in (
            (lambda sweep: sweep.controls["solverAvailability"].pop("B1"), "solver-availability"),
            (lambda sweep: sweep.invalid.append("injected crash"), "invalid run"),
            (lambda sweep: sweep.results["N1"].pop("R1-A-002"), "not executed"),
        ):
            with self.subTest(message=message):
                sweep = self.sweeps[0]
                controls, results = copy.deepcopy(sweep.controls), copy.deepcopy(sweep.results)
                mutation(sweep)
                sweep.judge()
                report = self.evaluate()
                self.assert_rejected(report, message)
                self.assertNotIn("verifier-finding", [failure["kind"] for failure in report["failures"]])
                sweep.controls, sweep.results, sweep.invalid = controls, results, []
                (sweep.out / "invalid-run.jsonl").unlink(missing_ok=True)
                sweep.judge()

    def test_changed_verdict_and_timeout_are_separate(self):
        sweep = self.sweeps[0]
        for verdict, expected_kind in (
            ({"class": "no-claim", "token": "Unsupported"}, "verdict-change"),
            ({"class": "timed-out", "token": "TimeoutOrUnavailable"}, "timeout"),
        ):
            with self.subTest(kind=expected_kind):
                sweep.results["B1"]["R1-A-001"] = verdict
                sweep.judge()
                report = self.evaluate()
                self.assert_rejected(report, "verdict changed")
                self.assertIn(expected_kind, [failure["kind"] for failure in report["failures"]])

    def test_failed_or_skipped_validation_cannot_be_a_green_report(self):
        for outcome in ("Failed", "Skipped", "NotExecuted"):
            with self.subTest(outcome=outcome):
                self.trx(self.root / "attempt-1.trx", outcome=outcome)
                self.assert_rejected(self.evaluate(), "empty, failed or skipped")
        self.trx(self.root / "attempt-1.trx")
        self.run["validations"][0]["attempts"][0]["exitCode"] = 1
        self.assert_rejected(self.evaluate(), "process exited 1")

    def test_missing_and_malformed_results_fail_explicitly(self):
        self.evaluate()
        for path in (self.root / "attempt-1.trx", self.sweeps[0].out / "controls.json",
                     self.sweeps[0].out.parent / "exit-status.json"):
            with self.subTest(path=path):
                original = path.read_bytes()
                path.unlink()
                self.assert_rejected(self.evaluate(), path.name)
                path.write_bytes(original)
        (self.root / "attempt-1.trx").write_text("<invalid", encoding="utf-8")
        self.assertFalse(self.evaluate()["ready"])

    def test_stale_candidate_revision_compiler_and_test_identity_fail(self):
        self.plan["candidate"] = "0" * 64
        self.assert_rejected(self.evaluate(), "stale readiness plan")
        self.plan["candidate"] = CANDIDATE
        self.run["candidate"] = "0" * 64
        self.assert_rejected(self.evaluate(), "stale readiness run")
        self.run["candidate"] = CANDIDATE
        attempt = self.run["validations"][0]["attempts"][0]
        attempt["candidate"] = "0" * 64
        self.assert_rejected(self.evaluate(), "stale validation")
        attempt["candidate"] = CANDIDATE
        for field in ("registrationCommit", "calorDllSha256"):
            with self.subTest(field=field):
                pin_path = self.sweeps[0].out / "B1" / "pins.json"
                pins = json.loads(pin_path.read_text())
                original = pins[field]
                pins[field] = "0" * len(original)
                write(pin_path, pins)
                self.assert_rejected(self.evaluate(), "stale sweep")
                pins[field] = original
                write(pin_path, pins)
        self.trx(self.root / "attempt-1.trx", test_id="different")
        self.assert_rejected(self.evaluate(), "test identities differ")
        self.trx(self.root / "attempt-1.trx", assembly="Different.dll")
        self.assert_rejected(self.evaluate(), "unexpected test assembly")

    def test_missing_control_missing_attempt_and_reused_output_fail(self):
        self.plan["validations"][0]["controls"].pop()
        self.assert_rejected(self.evaluate(), "control coverage")
        self.plan["validations"][0]["controls"] = sorted(readiness.CONTROLS)
        self.run["sweeps"].pop()
        self.assert_rejected(self.evaluate(), "two retained sweep attempts")
        self.run["sweeps"] *= 2
        self.assert_rejected(self.evaluate(), "same sweep directory")
        self.run["sweeps"] = [{"directory": str(sweep.out.parent)} for sweep in self.sweeps]
        attempts = self.run["validations"][0]["attempts"]
        attempts[1]["trx"] = attempts[0]["trx"]
        self.assert_rejected(self.evaluate(), "TRX reused")

    def test_escaped_attempt_and_symlink_are_refused(self):
        sweep = self.sweeps[0]
        finals = sweep.out / "B1" / "case-results.jsonl"
        records = [json.loads(line) for line in finals.read_text().splitlines()]
        records[0]["attempts"][0]["path"] = "../../outside.json"
        finals.write_text("".join(json.dumps(record) + "\n" for record in records))
        self.assert_rejected(self.evaluate(), "escapes sweep output")
        (sweep.out / "link").symlink_to(self.root / "attempt-1.trx")
        self.assert_rejected(self.evaluate(), "symlink evidence")

    def test_cli_emits_failure_json_and_nonzero_for_absent_plan(self):
        process = subprocess.run([
            sys.executable, str(Path(readiness.__file__)), "--plan", str(self.plan_path),
            "--candidate", CANDIDATE,
        ], capture_output=True, text=True, check=False)
        self.assertEqual(1, process.returncode)
        report = json.loads(process.stdout)
        self.assert_rejected(report, "plan.json")

    def test_duplicate_keys_bool_exits_and_invalid_digests_fail_closed(self):
        self.run["validations"][0]["attempts"][0]["exitCode"] = False
        self.assert_rejected(self.evaluate(), "expected integer")
        self.plan["compilerSha256"] = "not-a-hash"
        self.assert_rejected(self.evaluate(), "invalid digest")
        self.plan_path.write_text('{"schemaVersion":1,"schemaVersion":1}')
        self.assert_rejected(readiness.validate_readiness(self.plan_path, CANDIDATE), "duplicate JSON key")

    def test_missing_raw_attempts_and_missing_p845_results_fail(self):
        sweep = self.sweeps[0]
        path = sweep.out / "P845" / "case-results.jsonl"
        records = [json.loads(line) for line in path.read_text().splitlines()]
        records[0]["attempts"] = []
        path.write_text("".join(json.dumps(record) + "\n" for record in records))
        self.assert_rejected(self.evaluate(), "missing retained attempts")
        path.unlink()
        self.assert_rejected(self.evaluate(), "missing case results")

    def test_evidence_mutation_during_judgement_cannot_reuse_captured_digest(self):
        original = readiness.sweep_gate.judge

        def mutate(*args):
            report = original(*args)
            (self.root / "plan.json").write_text("{}")
            return report

        with mock.patch.object(readiness.sweep_gate, "judge", side_effect=mutate):
            self.assert_rejected(self.evaluate(), "evidence changed during validation")

    def test_solver_and_runtime_images_must_match_protected_plan(self):
        for field in ("runtimeSha256", "managedZ3Sha256", "nativeZ3Sha256"):
            with self.subTest(field=field):
                original = self.plan[field]
                self.plan[field] = "0" * 64
                self.assertFalse(self.evaluate()["ready"])
                self.plan[field] = original
        path = self.sweeps[0].out / "B1" / "pins.json"
        pins = json.loads(path.read_text())
        pins["processLoadedZ3"][0]["path"] = "/outside/libz3.dylib"
        write(path, pins)
        self.assert_rejected(self.evaluate(), "loaded-image evidence missing")

    def test_ambiguous_or_malformed_raw_sweep_reports_fail(self):
        path = self.sweeps[0].out / "oracle-controls.json"
        path.write_text('{"pass":false,"pass":true,"controls":[]}')
        self.assert_rejected(self.evaluate(), "duplicate JSON key")
        path.write_text("{incomplete")
        self.assertFalse(self.evaluate()["ready"])

    def test_partial_p845_results_and_duplicate_finals_fail(self):
        sweep = self.sweeps[0]
        path = sweep.out / "P845" / "case-results.jsonl"
        lines = path.read_text().splitlines()
        for omitted in range(len(lines)):
            with self.subTest(omitted=omitted):
                path.write_text("\n".join(line for index, line in enumerate(lines) if index != omitted) + "\n")
                self.assert_rejected(self.evaluate(), "required cases not executed")
        for slot in readiness.sweep_gate.SLOTS:
            path = sweep.out / slot / "case-results.jsonl"
            sweep.judge()
            original = path.read_text()
            prior = json.loads(original.splitlines()[0])
            prior["class"] = "false-unconditional-proof"
            path.write_text(json.dumps(prior) + "\n" + original)
            self.assert_rejected(self.evaluate(), "duplicate case IDs")

    def test_incomplete_or_stale_raw_attempt_payloads_fail(self):
        sweep = self.sweeps[0]
        path = sweep.out / "B1" / "attempts" / "R1-A-001" / "sweep-attempt-1.json"
        original = json.loads(path.read_text())
        write(path, {})
        self.assert_rejected(self.evaluate(), "raw attempt identity mismatch")
        for field in ("status", "class", "claim", "forcedClaim", "guards", "channels", "o1", "o2"):
            with self.subTest(field=field):
                raw = copy.deepcopy(original)
                del raw[field]
                write(path, raw)
                self.assert_rejected(self.evaluate(), "incomplete raw attempt")
        raw = copy.deepcopy(original)
        raw["caseSha256"]["calor"] = "0" * 64
        write(path, raw)
        self.assert_rejected(self.evaluate(), "stale raw attempt inputs")
        raw = copy.deepcopy(original)
        raw["claim"]["token"] = "Unsupported"
        write(path, raw)
        self.assert_rejected(self.evaluate(), "raw attempt and summary token differ")

    def test_unreferenced_retained_finding_cannot_be_hidden(self):
        sweep = self.sweeps[0]
        path = sweep.out / "B1" / "attempts" / "R1-A-001" / "unreferenced.json"
        write(path, {"class": "false-unconditional-proof"})
        self.assert_rejected(self.evaluate(), "retained raw attempts differ")


if __name__ == "__main__":
    unittest.main()
