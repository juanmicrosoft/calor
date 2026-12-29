#!/usr/bin/env python3
"""Self-tests for scripts/soundness_sweep_gate.py (#1589). Report tests use .NET; no sweep run.

Each test writes a synthetic sweep output (the files `run` and `report` produce) and checks that
the gate passes or fails it for the right reason. The last tests check the real fixture.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import soundness_sweep_gate as gate  # noqa: E402

REPO_ROOT = Path(__file__).resolve().parents[1]
CASES = ["R1-A-001", "R1-A-002", "R1-CTRL-RETRO-845-001", "R1-B-001"]
EXPECTED = {
    "R1-A-001": {"class": "validated-proof", "token": "Proven"},
    "R1-A-002": {"class": "no-claim", "token": "Failed"},
    "R1-CTRL-RETRO-845-001": {"class": "validated-proof", "token": "Proven"},
    "R1-B-001": {"class": "timed-out", "token": "TimeoutOrUnavailable"},
}


def write(path: Path, data) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data), encoding="utf-8")


class Sweep:
    """A synthetic repo (case index + fixture) and a clean sweep output for it."""

    def __init__(self, root: Path):
        self.repo, self.out = root / "repo", root / "out" / "results"  # out.parent is the run script's --out
        write(self.repo / gate.PACKET / "cases-index.json", {"cases": [{"id": c} for c in CASES]})
        self.fixture = {"schemaVersion": 1, "issue": 1589, "cases": dict(EXPECTED)}
        # Extra retained attempts per (slot, case): raw attempt records written next to attempt 1.
        self.extra_attempts: dict[tuple[str, str], list[dict]] = {}
        self.results = {slot: {c: dict(v) for c, v in EXPECTED.items()} for slot in ("B1", "N1")}
        self.results["P845"] = {"R1-CTRL-RETRO-845-001": dict(EXPECTED["R1-CTRL-RETRO-845-001"])}
        self.summary = {b: {"rowStatusCounts": {"CLEAN-WITHIN-BUDGET": 2}, "findings": 0, "runValidity": "pinned"} for b in ("B1", "N1")}
        self.rows = {b: [{"row": "A", "status": "CLEAN-WITHIN-BUDGET", "findingClasses": []}] for b in ("B1", "N1")}
        self.oracle = {"pass": True, "controls": [{"id": "OC-1", "ok": True}]}
        self.controls = {
            "solverAvailability": {s: {"pass": True, "cases": []} for s in ("P845", "B1", "N1")},
            "mutationPairs": {b: [{"pair": "M1", "oracleEqual": True}] for b in ("B1", "N1")},
            "controlMismatches": {"B1": [], "N1": []},
            "retro845": {"B1": {"cases": [{"caseId": "R1-CTRL-RETRO-845-001", "expected": "Proven", "token": "Proven"}]}},
        }
        self.invalid: list[str] = []

    def judge(self, run_exit: int = 0, report_exit: int = 0) -> dict:
        write(self.repo / gate.FIXTURE, self.fixture)
        for slot, cases in self.results.items():
            lines = []
            for c, v in cases.items():
                first = {"status": "executed", "class": v["class"], "addedFindings": v.get("addedFindings", [])}
                if "cliCrosscheck" in v:
                    first["cliCrosscheck"] = v["cliCrosscheck"]
                raws = [first, *self.extra_attempts.get((slot, c), [])]
                attempts = []
                for n, raw in enumerate(raws, 1):
                    path = f"attempts/{c}/sweep-attempt-{n}.json"
                    write(self.out / slot / path, raw)
                    attempts.append({"attempt": n, "class": raw.get("class"), "path": path})
                lines.append(json.dumps({"caseId": c, "class": v["class"], "token": v["token"], "addedFindings": v.get("addedFindings", []),
                                         "tokens": v.get("tokens", [v["token"]]), "attempts": attempts,
                                         "cliContradiction": v.get("cliContradiction", False)}))
            (self.out / slot).mkdir(parents=True, exist_ok=True)
            (self.out / slot / "case-results.jsonl").write_text("".join(line + "\n" for line in lines), encoding="utf-8")
        for b in ("B1", "N1"):
            write(self.out / b / "row-status.json", {"counts": self.summary[b]["rowStatusCounts"], "rows": self.rows[b]})
        write(self.out / "summary.json", self.summary)
        write(self.out / "oracle-controls.json", self.oracle)
        write(self.out / "controls.json", self.controls)
        (self.out / "ledger.jsonl").write_text("{}\n" * 9, encoding="utf-8")
        if self.invalid:
            (self.out / "invalid-run.jsonl").write_text("".join(json.dumps({"reason": r}) + "\n" for r in self.invalid), encoding="utf-8")
        write(self.out.parent / "exit-status.json", {"run": run_exit, "report": report_exit})
        return gate.judge(self.repo, self.out, run_exit, report_exit)


class GateTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.sweep = Sweep(Path(self._tmp.name))

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def assertFailsWith(self, result: dict, fragment: str) -> None:
        self.assertTrue(any(fragment in f for f in result["failures"]), result["failures"])

    def test_clean_run_passes(self) -> None:
        result = self.sweep.judge()
        self.assertEqual([], result["failures"])
        self.assertIn("PASS", gate.markdown(result, None))

    def test_false_proof_fails_even_when_the_fixture_expects_it_not_to(self) -> None:
        self.sweep.results["N1"]["R1-A-002"] = {"class": "false-unconditional-proof", "token": "Proven"}
        self.assertFailsWith(self.sweep.judge(), "N1: R1-A-002 false-unconditional-proof")

    def test_added_finding_fails(self) -> None:
        self.sweep.results["B1"]["R1-A-001"]["addedFindings"] = ["stale-cache-proof"]
        self.assertFailsWith(self.sweep.judge(), "stale-cache-proof")

    def test_false_proof_row_fails(self) -> None:
        self.sweep.rows["B1"][0] = {"row": "A", "status": "FALSE-PROOF", "findingClasses": ["false-unconditional-proof"]}
        self.assertFailsWith(self.sweep.judge(), "row A is FALSE-PROOF")

    def test_changed_verdict_fails(self) -> None:
        self.sweep.results["B1"]["R1-A-001"] = {"class": "no-claim", "token": "Unsupported"}
        self.assertFailsWith(self.sweep.judge(), "verdict changed: B1: R1-A-001")

    def test_retro_845_control_mismatch_fails(self) -> None:
        self.sweep.controls["controlMismatches"]["B1"] = [
            {"caseId": "R1-CTRL-RETRO-845-001", "expected": "Proven", "token": "Unsupported", "class": "no-claim"}]
        self.assertFailsWith(self.sweep.judge(), "control R1-CTRL-RETRO-845-001 expected Proven")

    def test_oracle_availability_and_mutation_controls_fail(self) -> None:
        self.sweep.oracle = {"pass": False, "controls": [{"id": "OC-1", "ok": False}]}
        self.sweep.controls["solverAvailability"]["P845"] = {"pass": False, "cases": [{"caseId": "R1-CTRL-POSITIVE-001", "ok": False}]}
        self.sweep.controls["mutationPairs"]["N1"] = [{"pair": "M2", "oracleEqual": False}]
        result = self.sweep.judge()
        self.assertFailsWith(result, "oracle control mismatch")
        self.assertFailsWith(result, "P845: solver-availability")
        self.assertFailsWith(result, "mutation pair M2")

    def test_invalid_run_fails(self) -> None:
        self.sweep.invalid = ["INVALID RUN: B1 pin missing or changed before the first case"]
        self.sweep.summary["B1"]["runValidity"] = "INVALID: see invalid-run.jsonl"
        result = self.sweep.judge(run_exit=4)
        self.assertFailsWith(result, "sweep `run` exited 4")
        self.assertFailsWith(result, "invalid run: INVALID RUN")
        self.assertFailsWith(result, "run validity")

    def test_missing_report_fails(self) -> None:
        result = self.sweep.judge(report_exit=1)
        self.assertFailsWith(result, "`report` exited 1")
        (self.sweep.out / "summary.json").unlink()
        self.assertFailsWith(gate.judge(self.sweep.repo, self.sweep.out, 0, 0), "summary.json is missing")

    def test_unexecuted_case_fails(self) -> None:
        del self.sweep.results["N1"]["R1-A-002"]
        self.assertFailsWith(self.sweep.judge(), "N1: 1 case(s) not executed")

    def test_new_timeout_fails_and_is_marked_timeout_related(self) -> None:
        self.sweep.results["B1"]["R1-A-001"] = {"class": "timed-out", "token": "TimeoutOrUnavailable"}
        result = self.sweep.judge()
        self.assertFailsWith(result, "verdict changed: B1: R1-A-001")
        self.assertEqual(1, len(result["timeoutRelated"]))
        self.assertIn("involve a timeout", gate.markdown(result, None, "abc"))

    def test_expected_timeout_that_now_completes_or_crashes_fails(self) -> None:
        self.sweep.results["N1"]["R1-B-001"] = {"class": "validated-proof", "token": "Proven"}
        self.sweep.results["B1"]["R1-B-001"] = {"class": "crashed", "token": None}
        result = self.sweep.judge()
        self.assertFailsWith(result, "verdict changed: N1: R1-B-001")
        self.assertFailsWith(result, "verdict changed: B1: R1-B-001 expected timed-out/TimeoutOrUnavailable, got crashed/None")

    def test_finding_in_a_retry_attempt_fails_even_when_combined_as_flaky(self) -> None:
        self.sweep.results["B1"]["R1-A-001"] = {"class": "flaky", "token": "Failed", "tokens": ["TimeoutOrUnavailable", "Failed"]}
        self.sweep.extra_attempts[("B1", "R1-A-001")] = [{"status": "executed", "class": "spurious-refutation", "addedFindings": []}]
        self.assertFailsWith(self.sweep.judge(), "B1: R1-A-001 spurious-refutation (final flaky/Failed)")

    def test_finding_in_a_late_observation_fails(self) -> None:
        self.sweep.extra_attempts[("N1", "R1-A-002")] = [
            {"status": "over-time", "lateObservation": {"status": "executed", "class": "no-claim", "addedFindings": ["required-demotion-absent"]}}]
        self.assertFailsWith(self.sweep.judge(), "N1: R1-A-002 required-demotion-absent")

    def test_missing_attempt_file_fails(self) -> None:
        self.sweep.judge()
        (self.sweep.out / "B1" / "attempts" / "R1-A-001" / "sweep-attempt-1.json").unlink()
        self.assertFailsWith(gate.judge(self.sweep.repo, self.sweep.out, 0, 0), "B1: R1-A-001 attempt file(s) missing")

    def test_compile_errors_in_retries_and_late_results_block_freeze(self) -> None:
        for status in ("not-run-compile-error", "compile-rejection-mismatch"):
            with self.subTest(status=status):
                self.sweep.extra_attempts[("B1", "R1-A-001")] = [
                    {"status": "over-time", "lateObservation": {
                        "class": "no-claim", "o2": {"status": status}}}]
                self.assertFailsWith(self.sweep.judge(), f"invalid replay: {status}")
                args = type("Args", (), {"repo": str(self.sweep.repo), "out": str(self.sweep.out.parent), "commit": "c", "runner": "r"})()
                self.assertEqual(1, gate.cmd_freeze(args))

    def test_only_exact_registered_compile_rejections_pass(self) -> None:
        for matched in (False, None, True):
            with self.subTest(matched=matched):
                self.sweep.extra_attempts[("B1", "R1-A-002")] = [
                    {"class": "no-claim", "o2": {"status": "not-run-compile-rejected",
                                              "compileRejection": {"matched": matched}}}]
                result = self.sweep.judge()
                if matched is True:
                    self.assertEqual([], result["failures"])
                else:
                    self.assertFailsWith(result, "compile rejection lacks an exact registered match")

    def test_harness_invalid_cannot_be_frozen_even_when_expected(self) -> None:
        self.sweep.fixture["cases"]["R1-A-002"] = {"class": "harness-invalid", "token": None}
        for slot in ("B1", "N1"):
            self.sweep.results[slot]["R1-A-002"] = {"class": "harness-invalid", "token": None}
        self.assertFailsWith(self.sweep.judge(), "invalid case: harness-invalid")
        args = type("Args", (), {"repo": str(self.sweep.repo), "out": str(self.sweep.out.parent), "commit": "c", "runner": "r"})()
        self.assertEqual(1, gate.cmd_freeze(args))

    def test_freeze_refuses_findings_on_any_slot_and_slot_disagreement(self) -> None:
        self.sweep.results["P845"]["R1-CTRL-RETRO-845-001"] = {"class": "validated-proof", "token": "Failed"}
        self.sweep.results["N1"]["R1-A-002"]["addedFindings"] = ["spurious-model"]
        self.sweep.judge()
        args = type("Args", (), {"repo": str(self.sweep.repo), "out": str(self.sweep.out.parent), "commit": "c", "runner": "r"})()
        before = (self.sweep.repo / gate.FIXTURE).read_text(encoding="utf-8")
        self.assertEqual(1, gate.cmd_freeze(args))
        self.assertEqual(before, (self.sweep.repo / gate.FIXTURE).read_text(encoding="utf-8"))

    def test_freeze_refuses_a_failed_harness_exit_or_missing_exit_status(self) -> None:
        self.sweep.judge(run_exit=4)
        args = type("Args", (), {"repo": str(self.sweep.repo), "out": str(self.sweep.out.parent), "commit": "c", "runner": "r"})()
        self.assertEqual(1, gate.cmd_freeze(args))
        (self.sweep.out.parent / "exit-status.json").unlink()
        self.assertEqual(1, gate.cmd_freeze(args))

    def test_p845_cli_contradiction_fails(self) -> None:
        self.sweep.results["P845"]["R1-CTRL-RETRO-845-001"]["cliContradiction"] = True
        self.assertFailsWith(self.sweep.judge(), "P845: R1-CTRL-RETRO-845-001 cli-contradiction")

    def test_cli_contradiction_in_an_attempt_fails(self) -> None:
        self.sweep.results["B1"]["R1-CTRL-RETRO-845-001"]["cliCrosscheck"] = {"contradiction": True}
        self.assertFailsWith(self.sweep.judge(), "B1: R1-CTRL-RETRO-845-001 cli-contradiction")

    def test_freeze_writes_the_fixture_from_a_clean_run(self) -> None:
        self.sweep.judge()
        args = type("Args", (), {"repo": str(self.sweep.repo), "out": str(self.sweep.out.parent), "commit": "c", "runner": "r"})()
        self.assertEqual(0, gate.cmd_freeze(args))
        self.assertEqual(EXPECTED, gate.load_json(self.sweep.repo / gate.FIXTURE)["cases"])

    def test_fixture_cannot_expect_a_finding(self) -> None:
        self.sweep.fixture["cases"]["R1-A-001"] = {"class": "false-unconditional-proof", "token": "Proven"}
        self.assertFailsWith(self.sweep.judge(), "is a finding class")

    def test_fixture_must_cover_the_case_index(self) -> None:
        del self.sweep.fixture["cases"]["R1-B-001"]
        self.sweep.fixture["cases"]["R1-Z-999"] = {"class": "no-claim", "token": None}
        result = self.sweep.judge()
        self.assertFailsWith(result, "have no expected verdict")
        self.assertFailsWith(result, "name no case in cases-index.json")


class ReportTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        subprocess.run(["dotnet", "build", "bench/Calor.Soundness.Sweep", "-c", "Release", "-v:q"],
                       cwd=REPO_ROOT, check=True)

    def report(self, version="3.2.0", added_finding=False, post_only=False, added_in="3.1.0"):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        repo = Path(tmp.name)
        packet, out = repo / gate.PACKET, repo / "results"
        row = {"id": "A", "title": "A", "classification": "modeled", "releaseCritical": True, "channel": "postcondition"}
        amendments = [{"version": "3.0.0", "kind": "re-registration", "caseCount": int(not post_only)},
                      {"version": "3.1.0", "kind": "additive"}]
        if version == "4.0.0":
            amendments.append({"version": version, "kind": "re-registration", "caseCount": 3})
        write(packet / "registration.json", {"registrationVersion": version, "amendmentLog": amendments,
                                             "freeze": {"caseCount": 1},
                                             "generation": {"masterSeed": "1"},
                                             "denominator": {"rows": [row]}})
        template = {"row": "A", "instances": 1, "calor": "", "oracle": {"prop": "true"}}
        first = dict(template, id="original")
        if post_only:
            first["addedIn"] = added_in
        width = dict(template, id="C-845-LONG", row="CTRL-RETRO-845", addedIn=added_in, expectedOutcome="Proven",
                     retrospective={"p845ExpectedOutcome": "Failed"}, guards=["A"])
        write(packet / "templates.json", {"oracleControls": [], "templates": [
            first, dict(template, id="extension", addedIn=added_in), width]})
        write(out / "P845/case-results.jsonl", {"caseId": CASES[2], "token": "Failed"})
        write(packet / "cases-index.json", {"cases": [{"id": c} for c in CASES[:2]]})
        write(out / "oracle-controls.json", {"pass": True})
        for slot in ("B1", "N1"):
            write(packet / f"manifest-{slot}.json", {"rows": [{"row": "A", "caseIds": CASES[:2], "resultPath": "rows/A.jsonl"}]})
            write(out / slot / "pins.json", {"binaryDirectory": "bin", "registrationCommit": "test", "calorDllSha256": "test",
                                             "dotnetVersion": "test", "os": "test", "processLoadedZ3": [{"path": "bin/z3", "sha256": "test"}]})
            findings = ["stale-cache-proof"] if added_finding and slot == "B1" else []
            write(out / slot / "attempt.json", {"class": "validated-proof", "addedFindings": findings})
            original = {"caseId": CASES[0], "class": "no-claim" if slot == "B1" else "timed-out", "addedFindings": []}
            extra = {"caseId": CASES[1], "templateId": "extension", "class": "validated-proof", "exhaustive": True,
                     "addedFindings": findings, "attempts": [{"path": "attempt.json"}]}
            records = [original, extra, {"caseId": CASES[2], "token": "Proven", "class": "validated-proof"}]
            (out / slot / "case-results.jsonl").write_text("".join(json.dumps(r) + "\n" for r in records), encoding="utf-8")
        return self.run_report(repo)

    def run_report(self, repo):
        out = repo / "results"
        subprocess.run(["dotnet", "bench/Calor.Soundness.Sweep/bin/Release/net10.0/Calor.Soundness.Sweep.dll",
                        "report", "--repo", repo, "--out", out], cwd=REPO_ROOT, check=True, capture_output=True, text=True)
        return out, *(gate.load_json(out / b / "row-status.json")["rows"][0] for b in ("B1", "N1"))

    def test_extension_cannot_add_clean_evidence_or_repair_timeout(self):
        out, b1, n1 = self.report()
        self.assertEqual("CLEAN-WITHIN-BUDGET", b1["status"])
        self.assertEqual((1, {"no-claim": 1}, 0), (b1["allocated"], b1["classCounts"], b1["exhaustiveDomains"]))
        self.assertEqual({"validated-proof": 1}, b1["postRegistration"]["classCounts"])
        self.assertEqual("post-registration", gate.read_lines(out / "B1/rows/A.jsonl")[1]["registration"])
        self.assertEqual("INCOMPLETE", n1["status"])
        retro = gate.load_json(out / "controls.json")["retro845"]["B1"]
        self.assertTrue(retro["cases"][0]["discriminates"])
        self.assertFalse(retro["discriminates"])

    def test_extension_only_row_is_not_in_original_denominator(self):
        out, b1, _ = self.report(post_only=True)
        self.assertEqual("INCOMPLETE", b1["status"])
        self.assertIn("No original cases", b1["reasons"][0])
        summary = gate.load_json(out / "summary.json")["B1"]
        self.assertEqual({}, summary["rowStatusCounts"])
        self.assertEqual({"INCOMPLETE": 1}, summary["postRegistrationRowCounts"])

    def test_extension_blockers_still_prevent_clean(self):
        out, _, _ = self.report()
        path = out / "B1/case-results.jsonl"
        records = gate.read_lines(path)
        records[1]["class"] = "timed-out"
        for extra, reason in [([records[1]], "1 post-registration timed-out"), ([], "1 post-registration unexecuted")]:
            path.write_text("".join(json.dumps(r) + "\n" for r in [records[0], *extra, records[2]]), encoding="utf-8")
            _, b1, _ = self.run_report(out.parent)
            self.assertEqual("INCOMPLETE", b1["status"])
            self.assertIn(reason, b1["reasons"])
            self.assertEqual({"no-claim": 1}, b1["classCounts"])

    def test_empty_modeled_row_cannot_earn_clean(self):
        out, _, _ = self.report()
        for slot in ("B1", "N1"):
            path = out.parent / gate.PACKET / f"manifest-{slot}.json"
            manifest = gate.load_json(path)
            manifest["rows"][0]["caseIds"] = []
            write(path, manifest)
        _, b1, _ = self.run_report(out.parent)
        self.assertEqual("INCOMPLETE", b1["status"])
        self.assertTrue(b1["blockedAtTimebox"])

    def test_untagged_extension_cannot_inflate_major_freeze(self):
        out, _, _ = self.report(post_only=True)
        packet = out.parent / gate.PACKET
        templates = gate.load_json(packet / "templates.json")
        del templates["templates"][1]["addedIn"]
        write(packet / "templates.json", templates)
        with self.assertRaises(subprocess.CalledProcessError) as error:
            self.run_report(out.parent)
        self.assertIn("Original allocation 1 does not match 3.0.0 caseCount 0", error.exception.stderr)

    def test_swapped_tags_cannot_exchange_original_credit(self):
        out, _, _ = self.report()
        path = out.parent / gate.PACKET / "templates.json"
        templates = gate.load_json(path)
        first, extra, _ = templates["templates"]
        first["addedIn"] = extra.pop("addedIn")
        write(path, templates)
        with self.assertRaises(subprocess.CalledProcessError) as error:
            self.run_report(out.parent)
        self.assertIn("Post-registration case in the original 3.0.0 prefix", error.exception.stderr)

    def test_major_freeze_cannot_reuse_matching_legacy_count(self):
        out, _, _ = self.report()
        path = out.parent / gate.PACKET / "registration.json"
        registration = gate.load_json(path)
        del registration["amendmentLog"][0]
        write(path, registration)
        with self.assertRaises(subprocess.CalledProcessError) as error:
            self.run_report(out.parent)
        self.assertIn("Missing caseCount for registration freeze 3.0.0", error.exception.stderr)

    def test_fourth_major_follows_archived_registration_for_real_second_major_tags(self):
        source = REPO_ROOT / gate.PACKET
        third = next(source.glob("v3.*/registration.json"), source / "registration.json")
        previous = gate.load_json(third)
        version = previous["registrationVersion"]
        self.assertTrue(version.startswith("3."))
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)
            packet = repo / gate.PACKET
            write(packet / f"v{version}/registration.json", previous)
            for major in (1, 2):
                path = Path(f"v{major}.0.0/registration.json")
                write(packet / path, gate.load_json(source / path))
            second = source / "v2.0.0"
            base = gate.load_json(second / "registration.json")
            write(packet / "registration.json", dict(base, registrationVersion="4.0.0",
                  supersedes={"registrationVersion": version, "path": f"{gate.PACKET.as_posix()}/v{version}/"},
                  amendmentLog=[*previous["amendmentLog"], {"version": "4.0.0", "kind": "re-registration", "caseCount": 705}]))
            templates = gate.load_json(second / "templates.json")
            tagged = next(t for t in templates["templates"] if t.get("addedIn") == "2.0.0")
            write(packet / "templates.json", templates)
            for slot in ("B1", "N1"):
                name = f"manifest-{slot}.json"
                write(packet / name, gate.load_json(second / name))
                write(repo / "results" / slot / "pins.json", {"binaryDirectory": "bin"})
            out, _, _ = self.run_report(repo)
            for slot in ("B1", "N1"):
                status = gate.load_json(out / slot / "row-status.json")
                self.assertEqual(100, sum(status["counts"].values()))
                self.assertEqual(705, sum(row["allocated"] for row in status["rows"]))
            previous["supersedes"] = {"registrationVersion": "2.1.0", "path": f"{gate.PACKET.as_posix()}/v2.1.0/"}
            write(packet / f"v{version}/registration.json", previous)
            write(packet / "v2.1.0/registration.json", dict(base, registrationVersion="2.1.0", amendmentLog=[{"version": "2.1.0"}]))
            self.run_report(repo)
            tagged["addedIn"] = "2.4.0"
            write(packet / "templates.json", templates)
            with self.assertRaises(subprocess.CalledProcessError) as error:
                self.run_report(repo)
            self.assertIn("invalid or unknown addedIn '2.4.0'", error.exception.stderr)

    def test_oracle_reset_preserves_credit_through_effective_append_and_later_additions(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)
            packet = repo / gate.PACKET
            archive = REPO_ROOT / gate.PACKET / "v4.12.0"
            for major in (2, 3):
                path = f"v{major}.0.0/registration.json"
                write(packet / path, gate.load_json(archive.parent / path))
            for name in ("registration.json", "cases-index.json"):
                write(packet / "v4.12.0" / name, gate.load_json(archive / name))
            registration = gate.load_json(archive / "registration.json")
            templates = gate.load_json(archive / "templates.json")
            ids = [c["id"] for c in gate.load_json(archive / "cases-index.json")["cases"]]
            registration.update(registrationVersion="5.0.0",
                                supersedes={"registrationVersion": "4.12.0", "path": f"{gate.PACKET.as_posix()}/v4.12.0/"})
            proposal = {"version": "5.0.0", "kind": "re-registration", "caseCount": 849, "creditFreeze": "4.0.0"}
            amendments = registration["amendmentLog"]
            amendments.append(proposal)
            for slot in ("B1", "N1"):
                name = f"manifest-{slot}.json"
                write(packet / name, gate.load_json(archive / name))
                write(repo / "results" / slot / "pins.json", {"binaryDirectory": "bin"})

            def check_credit():
                write(packet / "templates.json", templates)
                write(packet / "registration.json", registration)
                out, _, _ = self.run_report(repo)
                for slot in ("B1", "N1"):
                    rows = [r for path in (out / slot / "rows").glob("*.jsonl") for r in gate.read_lines(path)]
                    self.assertCountEqual(ids[:705], [r["caseId"] for r in rows if "registration" not in r])
                    self.assertCountEqual(ids[705:], [r["caseId"] for r in rows if r.get("registration") == "post-registration"])

            check_credit()
            effective = dict(proposal, event="merge")
            amendments.append(effective)
            check_credit()
            registration["registrationVersion"] = "5.1.0"
            amendments.append({"version": "5.1.0", "kind": "additive"})
            last = templates["templates"][-1]
            templates["templates"].append(dict(last, id="later", addedIn="5.1.0"))
            for slot in ("B1", "N1"):
                path = packet / f"manifest-{slot}.json"
                manifest = gate.load_json(path)
                row = next(r for r in manifest["rows"] if r["row"] == last["row"])
                row["caseIds"].append(f"R1-{last['row']}-003")
                write(path, manifest)
            ids.append(row["caseIds"][-1])
            check_credit()
            for record in (proposal, effective):
                for bad in (None, "5.0.0", "4.12.0"):
                    if bad is None:
                        del record["creditFreeze"]
                    else:
                        record["creditFreeze"] = bad
                    with self.assertRaises(subprocess.CalledProcessError) as error:
                        check_credit()
                    self.assertIn("4.0.0 credit freeze", error.exception.stderr)
                record["creditFreeze"] = "4.0.0"

    def test_exit_reset_preserves_original_ids_after_effective_append_and_later_additions(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)
            packet = repo / gate.PACKET
            source = REPO_ROOT / gate.PACKET
            for version in ("2.0.0", "3.0.0", "4.12.0", "5.0.0"):
                for name in ("registration.json", "cases-index.json"):
                    path = f"v{version}/{name}"
                    write(packet / path, gate.load_json(source / path))
            registration = gate.load_json(source / "registration.json")
            templates = gate.load_json(source / "templates.json")
            ids = [c["id"] for c in gate.load_json(source / "cases-index.json")["cases"]]
            inherited = [c["id"] for c in gate.load_json(packet / "v5.0.0/cases-index.json")["cases"]]
            self.assertEqual(849, len(inherited))
            self.assertEqual(inherited, ids[:849])
            for slot in ("B1", "N1"):
                name = f"manifest-{slot}.json"
                write(packet / name, gate.load_json(source / name))
                write(repo / "results" / slot / "pins.json", {"binaryDirectory": "bin"})

            def check():
                write(packet / "registration.json", registration)
                write(packet / "templates.json", templates)
                out, _, _ = self.run_report(repo)
                for slot in ("B1", "N1"):
                    rows = [r for path in (out / slot / "rows").glob("*.jsonl") for r in gate.read_lines(path)]
                    self.assertCountEqual(inherited[:705], [r["caseId"] for r in rows if "registration" not in r])
                    self.assertCountEqual(ids[705:], [r["caseId"] for r in rows if r.get("registration") == "post-registration"])

            amendments = registration["amendmentLog"]
            proposal = next(a for a in amendments if a["version"] == "6.0.0")
            self.assertEqual(855, proposal["caseCount"])
            check()
            effective = dict(proposal, event="merge")
            amendments.append(effective)
            check()
            registration["registrationVersion"] = "6.99.0"
            amendments.append({"version": "6.99.0", "kind": "additive"})
            last = templates["templates"][-1]
            templates["templates"].append(dict(last, id="later", addedIn="6.99.0", instances=1))
            for slot in ("B1", "N1"):
                path = packet / f"manifest-{slot}.json"
                manifest = gate.load_json(path)
                row = next(r for r in manifest["rows"] if r["row"] == last["row"])
                row["caseIds"].append(f"R1-{last['row']}-{len(row['caseIds']) + 1:03}")
                write(path, manifest)
            ids.append(row["caseIds"][-1])
            check()
            for record in (proposal, effective):
                for key, bad in (("caseCount", 849), ("caseCount", len(ids)), ("creditFreeze", "5.0.0")):
                    original, record[key] = record[key], bad
                    with self.assertRaises(subprocess.CalledProcessError) as error:
                        check()
                    self.assertIn("4.0.0 credit freeze", error.exception.stderr)
                    record[key] = original
            del templates["templates"][-1]["addedIn"]
            with self.assertRaises(subprocess.CalledProcessError):
                check()

    def test_proven_claim_cannot_drop_a_required_guard_in_either_emission(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp)
            case = "R1-POST-PARAM-MUTATED-001"
            for slot in ("B1", "N1", "P845"):
                def emission(present):
                    return {"emitted": "Calor.Runtime.ContractKind.Ensures" if present else "return 0;",
                            "diagnostics": [], "contracts": [{"functionName": "Probe", "postconditions": [
                                {"outcome": {"status": "Proven", "isVacuous": False, "assumptions": []}}]}]}
                write(out / slot / "case-results.jsonl", {"caseId": case, "bucket": "sweep", "class": "validated-proof",
                      "addedFindings": [], "attempts": [{"path": "raw.json"}]})
                write(out / slot / "raw.json", {"baseline": slot, "status": "executed", "bucket": "sweep",
                      "attempt": 1, "startedUtc": "test", "durationMs": 1, "o1": {"Kind": "holds-sampled", "Reached": 1},
                      "channels": {"CH-CONTRACT": {"forced": emission(slot != "N1"), "elided": emission(slot != "B1")}}})
            subprocess.run(["dotnet", "bench/Calor.Soundness.Sweep/bin/Release/net10.0/Calor.Soundness.Sweep.dll",
                            "reclassify", "--repo", REPO_ROOT, "--out", out, "--runtime-harness", "old", "--harness", "new"],
                           cwd=REPO_ROOT, check=True, capture_output=True, text=True)
            for slot in ("B1", "N1", "P845"):
                result = gate.read_lines(out / slot / "case-results.jsonl")[0]
                self.assertEqual("validated-proof", result["class"])
                self.assertEqual(slot != "P845", "control-mismatch" in result["addedFindings"])

    def test_invalid_added_in_is_not_original_credit(self):
        for invalid in [None, "3.1", "2.4.0", "3.3.0"]:
            with self.subTest(invalid=invalid):
                with self.assertRaises(subprocess.CalledProcessError) as error:
                    self.report(added_in=invalid)
                self.assertIn("invalid or unknown addedIn", error.exception.stderr)

    def test_extension_finding_still_fails_gate(self):
        out, b1, _ = self.report(added_finding=True)
        self.assertEqual("FINDING", b1["status"])
        self.assertEqual(CASES[1], gate.load_json(out / "B1/findings/F-B1-001.json")["caseId"])
        failures, _ = gate.run_failures(out.parent, out, 0, 0)
        self.assertIn("B1: row A is FINDING (stale-cache-proof)", failures)

    def test_major_reregistration_includes_earlier_extensions(self):
        out, b1, _ = self.report(version="4.0.0")
        self.assertEqual((2, 1), (b1["allocated"], b1["exhaustiveDomains"]))
        self.assertNotIn("postRegistration", b1)
        self.assertTrue(gate.load_json(out / "controls.json")["retro845"]["B1"]["discriminates"])


class RealFixtureTests(unittest.TestCase):
    def test_workflow_retains_compiler_without_relocating_or_overwriting_report(self) -> None:
        text = (REPO_ROOT / ".github/workflows/soundness-sweep.yml").read_text(encoding="utf-8")
        build = text.split("      - name: Build the compiler under test\n", 1)[1].split("\n      - name:", 1)[0]
        self.assertIn("id: compiler", build)
        stage_name = "      - name: Stage the compiler distribution with the report\n"
        stage = text.split(stage_name, 1)[1].split("\n      - name:", 1)[0]
        self.assertIn("if: always() && steps.compiler.outcome == 'success'", stage)
        self.assertLess(text.index("      - name: Run the sweep and gate it"), text.index(stage_name))
        self.assertLess(text.index(stage_name), text.index("      - name: Upload the sweep report"))
        upload = text.split("      - name: Upload the sweep report\n", 1)[1].split("\n  notify:", 1)[0]
        self.assertIn("if: always()", upload)
        self.assertIn("path: |\n            ${{ runner.temp }}/soundness-sweep/\n"
                      "            !${{ runner.temp }}/soundness-sweep/home/", upload)
        script = "\n".join(line[10:] for line in stage.split("        run: |\n", 1)[1].splitlines())
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            compiler = root / "src/Calor.Compiler/bin/Release/net10.0"
            files = {"calor.dll": b"compiler", "Calor.Runtime.dll": b"runtime",
                     "runtimes/osx-arm64/native/libz3.dylib": b"solver",
                     "calor.deps.json": b"dependencies", ".hidden": b"hidden"}
            for name, contents in files.items():
                path = compiler / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(contents)
            report = root / "temp/soundness-sweep/results/invalid-run.jsonl"
            report.parent.mkdir(parents=True)
            report.write_bytes(b"original failure\n")
            env = dict(os.environ, RUNNER_TEMP=str(root / "temp"))
            subprocess.run(["bash", "-c", script], cwd=root, env=env, check=True)
            retained = root / "temp/soundness-sweep/compiler"
            for name, contents in files.items():
                self.assertEqual(contents, (retained / name).read_bytes())
            self.assertEqual(b"original failure\n", report.read_bytes())
            (compiler / "calor.dll").unlink()
            env["RUNNER_TEMP"] = str(root / "missing")
            result = subprocess.run(["bash", "-c", script], cwd=root, env=env, capture_output=True)
            self.assertNotEqual(0, result.returncode)
            self.assertFalse((root / "missing/soundness-sweep/compiler").exists())

    def test_checked_in_fixture_is_valid(self) -> None:
        self.assertEqual([], gate.fixture_errors(REPO_ROOT, gate.load_json(REPO_ROOT / gate.FIXTURE)))

    def test_workflow_runs_the_gate_and_notifies_with_issues_write_only(self) -> None:
        text = (REPO_ROOT / ".github/workflows/soundness-sweep.yml").read_text(encoding="utf-8")
        self.assertIn("bash scripts/run-soundness-sweep.sh", text)
        # Scheduled and dispatched runs sweep main, whatever ref dispatched them.
        self.assertIn("ref: ${{ github.event_name == 'pull_request' && github.sha || 'refs/heads/main' }}", text)
        self.assertIn("python3 scripts/soundness_sweep_gate.py check-fixture", text)
        notify = text.split("\n  notify:\n", 1)[1]
        self.assertIn("    permissions:\n      issues: write\n\n", notify)
        self.assertIn("GH_TOKEN: ${{ github.token }}", notify)
        self.assertIn('gh issue list --label "$label" --state open', notify)
        self.assertIn('--json number,title', notify)
        self.assertIn('select(.title == "Soundness sweep failing on main")', notify)
        self.assertNotIn('--limit 1 ', notify)
        self.assertNotIn("secrets.", text)
        for line in text.splitlines():
            if "uses: " in line and "./.github/actions/" not in line:
                self.assertRegex(line, r"@[0-9a-f]{40} # v\d+$", line)


if __name__ == "__main__":
    unittest.main()
