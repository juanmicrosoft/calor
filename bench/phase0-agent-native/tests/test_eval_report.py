"""Reporting is offline. The synthetic thresholds below are not an evaluation registration."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


BENCH = Path(__file__).resolve().parents[1]
FIXTURE = Path(__file__).parent / "fixtures/eval-report"
NA = "not available"


def invoke(epoch, *args):
    return subprocess.run([sys.executable, str(BENCH / "eval-report.py"), str(epoch), *map(str, args)],
                          capture_output=True, text=True, timeout=30)


class ArchiveReportTests(unittest.TestCase):
    def report(self, epoch, *args):
        run = invoke(epoch, *args)
        self.assertEqual(0, run.returncode, run.stderr)
        return json.loads(run.stdout), run.stderr

    def test_synthetic_columns_and_explicit_registration(self):
        report, md = self.report(FIXTURE / "epoch", "--thresholds", FIXTURE / "thresholds.fixture.json")
        arm = report["arms"]["B"]
        self.assertIn("### B / Alpha", md)
        self.assertIn("### B / Beta", md)
        summary = arm["summary"]
        self.assertEqual({"numerator": 1, "denominator": 2, "share": 0.5}, summary["firstBuildPassRate"])
        self.assertEqual(0, summary["firstTryGreenRate"]["numerator"])
        self.assertEqual({"numerator": 1, "denominator": 2, "share": 0.5, "meanIterations": 1.5},
                         summary["repeatRate"]["CS0029"])
        self.assertEqual(["CS9999"], summary["unclassifiedCodes"])
        self.assertEqual((2/3, 1/3), tuple(summary["fixCoverage"][k]["share"] for k in ("hasFix", "safe")))
        alpha, beta = [arm["pairs"][p]["runs"][0] for p in ("Alpha", "Beta")]
        self.assertEqual((2, 1), (alpha["turnsBeforeFirstBuild"], beta["turnsBeforeFirstBuild"]))
        self.assertEqual((1, 0), (alpha["removedFormAttempts"], beta["removedFormAttempts"]))
        self.assertEqual((1, 0), (alpha["calor0006Hits"], beta["calor0006Hits"]))
        self.assertEqual((1, 1), (alpha["attemptedTestWrites"], alpha["blockedTestWrites"]))
        self.assertEqual("not observable", beta["blockedTestWrites"])
        self.assertEqual((1, False), (alpha["generatedWriteAttempts"], alpha["wastedGenerated"]))
        self.assertEqual((0, True), (beta["generatedWriteAttempts"], beta["wastedGenerated"]))
        self.assertEqual(1, summary["generatedDeadEndRate"]["share"])
        self.assertEqual(["effect", "type error", "unclassified", "unknown or removed syntax"],
                         alpha["failedIterations"][0]["classes"])
        self.assertEqual(["logic"], beta["failedIterations"][0]["classes"])
        self.assertEqual(["null", "logic"], [r["escapedDefects"][0]["class"] for r in (alpha, beta)])
        self.assertEqual({"null": "above threshold", "missing case": "below threshold", "resource leak": "not measurable",
                          "effect": "held"}, {k: v["outcome"] for k, v in arm["classOutcomes"].items() if isinstance(v, dict)})
        self.assertEqual(0, arm["classOutcomes"]["resource leak"]["eligibleRuns"])
        self.assertEqual({"outcome": "admissible", "eligibleRuns": 2, "eligiblePairs": 2, "eventRuns": 1, "eventPairs": 1},
                         arm["habitOutcomes"]["var"])
        self.assertEqual("not admissible", arm["habitOutcomes"]["each"]["outcome"])
        self.assertEqual(2, arm["classOutcomes"]["null"]["eventRuns"])

    def test_example_uses_count_bank_programs_and_starter_reads_not_lists(self):
        report, md = self.report(FIXTURE / "epoch")
        arm = report["arms"]["B"]
        alpha, beta = [arm["pairs"][p]["runs"][0] for p in ("Alpha", "Beta")]
        # Alpha: one calor_help lookup returning a bank program; its list=true call carries no program.
        # Beta: one Read of the starter file calor init writes.
        self.assertEqual((1, 1), (alpha["exampleUses"], beta["exampleUses"]))
        self.assertEqual(1.0, arm["summary"]["exampleUsesPerRun"])
        self.assertIn("| example uses per run | 1.0 |", md)
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            (epoch / "Beta/B/run-1/transcript.jsonl").write_text(
                json.dumps({"type": "assistant", "message": {"id": "a", "content": [{"type": "text", "text": "No tools."}]}}) + "\n")
            report, md = self.report(epoch)
            arm = report["arms"]["B"]
            self.assertEqual(NA, arm["pairs"]["Beta"]["runs"][0]["exampleUses"])
            self.assertEqual(NA, arm["summary"]["exampleUsesPerRun"])
            self.assertIn("| example uses per run | \"not available\" |", md)

    def test_class_table_uniquely_covers_observed_codes_except_deliberate_miss(self):
        def reject_duplicates(pairs):
            self.assertEqual(len(pairs), len(dict(pairs)))
            return dict(pairs)
        table = json.loads((BENCH / "diagnostic-classes.json").read_text(), object_pairs_hook=reject_duplicates)
        self.assertLessEqual(set(table.values()), {"unknown or removed syntax", "type error", "null", "missing case",
                                                   "resource leak", "effect", "contract", "logic", "unclassified"})
        codes = set()
        for path in (FIXTURE / "epoch").rglob("journal.jsonl"):
            for line in path.read_text().splitlines():
                r = json.loads(line)
                codes.update(d["code"] for d in r["diagnostics"] + r["build_diagnostics"])
        self.assertEqual({"CS9999"}, codes - table.keys())

    def test_historical_epoch_and_unsigned_or_absent_registration(self):
        old = BENCH / "epochs/ws5-probe-001"
        report, md = self.report(old)
        self.assertEqual(54, sum(a["summary"]["validRuns"] for a in report["arms"].values()))
        inventory = report["referenceInventory"]
        self.assertEqual(27, len(inventory))
        # #1789 converted-module pairs: Calor references read from the pair (activeSyntaxSource "pair").
        converted = {"N1-006-legacy-message-keys": {"calor": (13, 6, 0), "csharp": (0, 6, 0)},
                     "N1-007-message-overrides": {"calor": (23, 5, 5), "csharp": (10, 5, 5)}}
        for name, pair in inventory.items():
            self.assertEqual({"calor", "csharp"}, set(pair))
            for language, counts in pair.items():
                expected = converted.get(name, {}).get(language, (0, 0, 0))
                self.assertEqual(dict(zip(("null", "missing case", "resource leak"), expected)), counts)
        self.assertIn(NA, md)
        for arm in report["arms"].values():
            self.assertEqual({"threshold not registered"}, set(arm["classOutcomes"].values()))
            self.assertEqual("threshold not registered", arm["habitOutcomes"])
            self.assertNotEqual(NA, arm["summary"]["firstBuildPassRate"])
            self.assertEqual(NA, arm["summary"]["fixCoverage"])
            for pair in arm["pairs"].values():
                self.assertEqual(NA, pair["opportunities"])  # no 0.30 reference pin on a July run
                for run in pair["runs"]:
                    self.assertEqual((NA, NA, NA), (run["turnsBeforeFirstBuild"], run["escapedDefects"], run["removedFormAttempts"]))
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "registration.json"
            path.write_text(json.dumps({"schema": "calor-eval-registration/1", "decision": {"inForce": False}}))
            draft, _ = self.report(old, "--thresholds", path)
            self.assertEqual(report, draft)
        disallowed = invoke(old, "--thresholds", FIXTURE / "thresholds.fixture.json")
        self.assertNotEqual(0, disallowed.returncode)
        self.assertIn("only be used on synthetic archives", disallowed.stderr)

    def test_contextual_attribution_contract_is_not_scored_as_code_coincidence(self):
        registration = json.loads((FIXTURE / "thresholds.fixture.json").read_text())
        registration.update(schema="calor-eval-registration/1", governingEntry={"entry": "test"},
                            decision={"inForce": False, "maintainerSignature": "fixture", "selectedOption": "B"})
        registration["items"]["9"]["attributionContract"] = {
            "candidatePatternsAreSufficient": False,
            "requirements": ["Attribute the diagnostic to the changed source span."],
        }
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "registration.json"
            path.write_text(json.dumps(registration))
            draft, _ = self.report(FIXTURE / "epoch", "--thresholds", path)
            self.assertEqual("threshold not registered", draft["arms"]["B"]["habitOutcomes"])

            registration["decision"]["inForce"] = True
            path.write_text(json.dumps(registration))
            active = invoke(FIXTURE / "epoch", "--thresholds", path)
            self.assertNotEqual(0, active.returncode)
            self.assertIn("unsupported item 9 attributionContract", active.stderr)
            self.assertEqual("", active.stdout)

    def test_runtime_requires_next_action_on_repeated_generated_frame(self):
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            path = epoch / "Beta/B/run-1/transcript.jsonl"
            events = [json.loads(l) for l in path.read_text().splitlines()]
            for event in events:
                block = event["message"]["content"][0]
                if block.get("tool_use_id") in ("b2", "b3"):
                    block["content"] = "Unhandled exception. System.ArgumentException: Bad input\n   at App.Main() in /tmp/App.g.cs:line 12"
            for ref, expected in (("App.calr", False), ("NotApp.g.cs", False), ("src/App.g.cs:12", True)):
                next_action = {"type": "assistant", "message": {"id": "next", "content": [
                    {"type": "tool_use", "name": "Read", "id": "read", "input": {"file_path": ref}}]}}
                path.write_text("\n".join(map(json.dumps, [*events, next_action])))
                report, _ = self.report(epoch)
                self.assertIs(expected, report["arms"]["B"]["pairs"]["Beta"]["runs"][0]["wastedGenerated"])

    def test_partial_diagnostics_preserve_observed_events_but_do_not_establish_absence(self):
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            path = epoch / "Alpha/B/run-1/journal.jsonl"
            rows = [json.loads(line) for line in path.read_text().splitlines()]
            rows[0]["build_diagnostics_truncated"] = True
            path.write_text("\n".join(map(json.dumps, rows)))
            report, _ = self.report(epoch, "--thresholds", FIXTURE / "thresholds.fixture.json")
            arm = report["arms"]["B"]
            self.assertEqual(["CS9999"], arm["summary"]["unclassifiedCodes"])
            self.assertFalse(arm["summary"]["diagnosticCodesComplete"])
            self.assertEqual(NA, arm["summary"]["repeatRate"])
            self.assertEqual("held", arm["classOutcomes"]["effect"]["outcome"])
            self.assertEqual(NA, arm["classOutcomes"]["missing case"]["outcome"])

    def test_missing_observations_and_unedited_invocations(self):
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            beta = epoch / "Beta/B/run-1"
            journal = beta / "journal.jsonl"
            initial = json.loads(journal.read_text().splitlines()[0])
            initial.update(edited=False, iteration=None)
            journal.write_text(json.dumps(initial))
            (beta / "transcript.jsonl").unlink()
            report, _ = self.report(epoch)
            arm = report["arms"]["B"]
            self.assertEqual({"numerator": 0, "denominator": 2, "share": 0.0}, arm["summary"]["firstBuildPassRate"])
            self.assertEqual(NA, arm["summary"]["generatedDeadEndRate"])
            journal.unlink()
            report, _ = self.report(epoch)
            self.assertEqual(NA, report["arms"]["B"]["summary"]["firstBuildPassRate"])

    def test_v029_fix_without_safety_flag_is_unknown_not_unsafe(self):
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            path = epoch / "Alpha/B/run-1/journal.jsonl"
            rows = [json.loads(line) for line in path.read_text().splitlines()]
            rows[0]["diagnostics"][1]["isSafeToApply"] = None  # arm-A (v0.29) projection
            path.write_text("\n".join(map(json.dumps, rows)))
            report, _ = self.report(epoch)
            coverage = report["arms"]["B"]["summary"]["fixCoverage"]
            self.assertEqual({"numerator": 2, "denominator": 3, "share": 2/3}, coverage["hasFix"])
            self.assertEqual({"numerator": 1, "denominator": 3, "share": 1/3}, coverage["safetyUnknown"])
            self.assertEqual(NA, coverage["safe"])
            run = report["arms"]["B"]["pairs"]["Alpha"]["runs"][0]
            self.assertEqual({"total": 2, "hasFix": 2, "safe": 1, "safetyUnknown": 1}, run["fixEntries"])
            for has_fix, safe in ((False, None), (False, True), (True, "true"), (True, 1), (1, False)):
                rows[0]["diagnostics"][1].update(hasFix=has_fix, isSafeToApply=safe)
                path.write_text("\n".join(map(json.dumps, rows)))
                run = invoke(epoch)
                self.assertEqual(1, run.returncode, (has_fix, safe))
                self.assertIn("invalid hasFix/isSafeToApply", run.stderr)

    def test_return_to_starter_does_not_reuse_its_successful_build_log(self):
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            run = epoch / "Beta/B/run-1"
            journal = run / "journal.jsonl"
            starter, edited, _ = map(json.loads, journal.read_text().splitlines())
            repeated = {**starter, "iteration": 2, "exit": 1}
            starter.update(edited=False, iteration=None)
            edited["iteration"] = 1
            journal.write_text("\n".join(map(json.dumps, [starter, edited, repeated])))
            (run / "build-logs").mkdir()
            (run / "build-logs" / (starter["src_tree_hash"] + ".txt")).write_text("Build succeeded.\n")
            report, _ = self.report(epoch)
            failures = report["arms"]["B"]["pairs"]["Beta"]["runs"][0]["failedIterations"]
            self.assertEqual(NA, failures[1]["classes"])

    def test_labelled_layout_and_invalid_slot_are_not_a_second_language_or_measurement(self):
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            run = epoch / "Beta/B/run-1"
            inner = epoch / "arms/shipped/Beta/run-1/Beta/calor+exemplar/run-1"
            inner.parent.mkdir(parents=True)
            run.rename(inner)
            path = inner / "result.json"
            result = json.loads(path.read_text())
            result["arm"] = "calor+exemplar"
            path.write_text(json.dumps(result))
            path = inner / "journal.jsonl"
            path.write_text(path.read_text().replace('"arm":"B"', '"arm":"calor+exemplar"'))
            (epoch / "pins.json").write_text(json.dumps({"mode": "synthetic", "armList": [{"label": "shipped", "arm": "calor"}]}))
            invalid = epoch / "Alpha/B/run-2"
            invalid.mkdir()
            (invalid / "result.json").write_text(json.dumps({"pair":"Alpha","arm":"B","run":2,"invalid":True,"armConfigKey":"calor"}))
            report, _ = self.report(epoch)
            self.assertEqual("calor", report["arms"]["shipped"]["language"])
            self.assertEqual(1, report["arms"]["B"]["summary"]["validRuns"])
            self.assertEqual([{"pair":"Alpha","arm":"B","run":2}], report["invalidRuns"])

    def test_reference_drift_fails_instead_of_reporting_zero(self):
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            (epoch / "references/Alpha/csharp/Probe.cs.txt").write_text("different reference")
            run = invoke(epoch)
            self.assertNotEqual(0, run.returncode)
            self.assertIn("reference differs from reviewed bytes", run.stderr)

    def test_archived_reference_checks_every_logical_source_in_mixed_layout(self):
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp) / "epoch"
            shutil.copytree(FIXTURE / "epoch", epoch)
            directory = epoch / "references/Alpha/csharp"
            original = directory / "Probe.cs.txt"
            extra = directory / "Nested/Probe.cs"
            extra.parent.mkdir()
            extra.write_text("class Other { string? Name; }\n")
            run = invoke(epoch)
            self.assertNotEqual(0, run.returncode)
            self.assertIn("reference differs from reviewed bytes", run.stderr)

            audit = epoch / "reference-audit.json"
            reviewed = json.loads(audit.read_text())
            hashes = {name: hashlib.sha256(path.read_bytes()).hexdigest()
                      for name, path in (("Probe.cs", original), ("Nested/Probe.cs", extra))}
            entry = reviewed["pairs"]["Alpha"]
            entry["digest"]["csharp"] = hashlib.sha256(
                json.dumps(hashes, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
            entry["sites"]["csharp"]["null"].append("Nested/Probe.cs:1")
            audit.write_text(json.dumps(reviewed))
            report, _ = self.report(epoch)
            self.assertEqual(2, report["referenceInventory"]["Alpha"]["csharp"]["null"])

            shutil.copyfile(original, directory / "Probe.cs")
            run = invoke(epoch)
            self.assertNotEqual(0, run.returncode)
            self.assertIn("duplicate archived reference source: Probe.cs", run.stderr)

    def test_invalid_slots_cannot_change_a_valid_pairs_reference_opportunities(self):
        pair = "N1-001-string-utils"
        ref = BENCH / "pairs" / pair / "reference/csharp/TextUtils.cs"
        hashes = {ref.name: hashlib.sha256(ref.read_bytes()).hexdigest()}
        with tempfile.TemporaryDirectory() as temp:
            epoch = Path(temp)

            def slot(name, number, invalid, **extra):
                path = epoch / name / "csharp" / f"run-{number}" / "result.json"
                path.parent.mkdir(parents=True)
                path.write_text(json.dumps(dict(pair=name, arm="csharp", run=number, invalid=invalid, **extra)))
                return path

            valid = slot(pair, 1, False, activeSyntax={"arm": "csharp", "referenceSha256": hashes})
            before, _ = self.report(epoch)
            self.assertEqual({"null": 0, "missing case": 0, "resource leak": 0},
                             before["arms"]["csharp"]["pairs"][pair]["opportunities"])
            slot(pair, 2, True)
            slot("unmeasured-pair", 1, True)
            after, md = self.report(epoch)
            self.assertEqual(before["arms"], after["arms"])
            self.assertEqual([pair, "unmeasured-pair"], [r["pair"] for r in after["invalidRuns"]])
            self.assertIn("unmeasured-pair", md)

            result = json.loads(valid.read_text())
            result["activeSyntax"]["referenceSha256"] = {ref.name: "wrong"}
            valid.write_text(json.dumps(result))
            self.assertIn("archived reference hash mismatch", invoke(epoch).stderr)


if __name__ == "__main__":
    unittest.main()
