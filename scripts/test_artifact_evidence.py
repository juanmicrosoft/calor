"""Offline boundary controls for #1703, not pilot measurements."""

import copy
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import types
import unittest
from unittest.mock import patch

import artifact_evidence as evidence


class ArtifactEvidenceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        for role in evidence.ROLES:
            path = self.root / role / "input"
            path.parent.mkdir()
            path.write_text(role)
        self.compiler = self.root / "toolchain/compiler.dll"
        self.compiler.write_bytes(b"compiler fixture")
        self.counter = self.root / "toolchain/counter.dll"
        self.counter.write_bytes(b"counter fixture")
        (self.root / "toolchain/Calor.Runtime.dll").write_bytes(b"runtime fixture")
        (self.root / "toolchain/z3-native").write_bytes(b"native fixture")
        (self.root / "toolchain/z3-managed").write_bytes(b"managed fixture")
        state = dict(formatVersion="4.1", compilerHash="compiler", optionsHash="options",
                     compilerSemanticsVersion="test", manifestHash="manifest",
                     files={"input": dict(contentHash=evidence.digest(b"source"),
                                          outputContentHash=evidence.digest(b"generated"))})
        (self.root / "build-state/input").write_text(json.dumps(state))
        self.git("init", "--quiet")
        self.git("add", ".")
        self.git("-c", "user.name=Control", "-c", "user.email=control@example.invalid",
                 "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "control")
        revision = self.git("rev-parse", "HEAD").decode().strip()
        self.config = dict(schemaVersion=1, sourceRevision=revision, baselineRef=revision,
                           inputs=[dict(role=role, path=role) for role in sorted(evidence.ROLES)],
                           compiler="toolchain/compiler.dll", counter="toolchain/counter.dll",
                           outputs=[dict(source="source/input", generated="generated/input",
                                         state="build-state/input", key="input")],
                           buildOptions={"checked": True}, target={"rid": "control"},
                           assumptions=["Controlled build host; no compiler correctness proof"])
        self.config_path = self.root / "config.json"
        self.config_path.write_text(json.dumps(self.config))
        self.output = self.root / "record"
        self.inventory = dict(schemaVersion=1, complete=True, errors=[], missingSourceCensuses=0,
                              z3Version="fixture", compilerSha256=evidence.digest(self.compiler.read_bytes()),
                              adapterSha256=evidence.digest(self.counter.read_bytes()),
                              options=dict(verifyContracts=True, verifyRefinements=True, cacheEnabled=False,
                                           z3NativeSha256=evidence.digest(b"native fixture"),
                                           z3ManagedSha256=evidence.digest(b"managed fixture")),
                              trustRoots=dict(state="unlocked", reasonCodes=["control"]),
                              files=[dict(input=dict(path="source/input", sha256=evidence.digest(b"source")),
                                          generatedSha256=evidence.digest(b"generated"),
                                          verified=True, contractsReached=True, obligationsReached=True,
                                          observationErrors=[], preservedBytes=0, sites=[])])
        self.packet = dict(command="review-packet", data=dict(waivers=[]), diagnostics=[])

    def git(self, *args):
        return subprocess.check_output(["git", "-C", str(self.root), *args], stderr=subprocess.PIPE)

    def generate(self, command, root, output, label):
        value = self.inventory if label == "inventory" else self.packet
        # Deliberate noncanonical bytes verify that the counter JSON is never rewritten.
        (output / f"{label}.json").write_text(json.dumps(value, indent=3) + "\n")
        (output / f"{label}.stderr").write_bytes(b"")
        (output / f"{label}.process.json").write_text(
            json.dumps(dict(command=command, exitCode=0, timedOut=False)))
        return value

    def capture(self):
        with patch.object(evidence, "run_existing", side_effect=self.generate):
            return evidence.capture(self.root, self.config_path, self.output)

    def check(self, record):
        return evidence.check_identity(self.root, self.output, record["candidate"])

    def readiness_plan(self):
        return dict(sourceRevision=self.config["sourceRevision"],
                    compilerSha256=self.inventory["compilerSha256"],
                    runtimeSha256=evidence.digest(b"runtime fixture"),
                    managedZ3Sha256=self.inventory["options"]["z3ManagedSha256"],
                    nativeZ3Sha256=self.inventory["options"]["z3NativeSha256"],
                    repetitions=2, validations=[dict(id="control")])

    def test_roundtrip_preserves_inventory_and_detects_final_assembly_change(self):
        raw = json.dumps(self.inventory, indent=3) + "\n"
        record = self.capture()
        self.assertEqual(self.inventory, self.check(record))
        self.assertEqual(raw, (self.output / "inventory.json").read_text())
        (self.root / "artifact/input").write_bytes(b"different deployed assembly")
        with self.assertRaisesRegex(ValueError, "Stale input"):
            self.check(record)

    def test_every_identity_role_detects_changed_and_missing_bytes(self):
        record = self.capture()
        for role in sorted(evidence.ROLES):
            with self.subTest(role=role):
                path = self.root / role / "input"
                raw = path.read_bytes()
                path.write_bytes(raw + b"changed")
                with self.assertRaises((ValueError, subprocess.CalledProcessError)):
                    self.check(record)
                path.unlink()
                with self.assertRaises((ValueError, subprocess.CalledProcessError)):
                    self.check(record)
                path.write_bytes(raw)
        self.check(record)

    def test_new_dependency_is_not_hidden_by_old_file_list(self):
        record = self.capture()
        (self.root / "dependency/new.dll").write_bytes(b"new")
        with self.assertRaisesRegex(ValueError, "Stale input"):
            self.check(record)

    def test_retained_absolute_inventory_paths_survive_retrieval_elsewhere(self):
        self.inventory["files"][0]["input"]["path"] = str(self.root / "source/input")
        record = self.capture()
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve() / "retrieved"
            shutil.copytree(self.root, root)
            self.assertEqual(self.inventory, evidence.check_identity(root, root / "record", record["candidate"]))

    def test_record_and_configuration_need_independent_candidate_pin(self):
        record = self.capture()
        altered = copy.deepcopy(record)
        altered["descriptor"]["configuration"]["buildOptions"]["checked"] = False
        altered["candidate"] = evidence.digest(evidence.canonical(altered["descriptor"]))
        (self.output / "record.json").write_text(json.dumps(altered))
        with self.assertRaisesRegex(ValueError, "expected candidate"):
            self.check(record)

    def test_inventory_must_cover_both_channels_and_exact_sources(self):
        mutations = [lambda r: r.update(complete=False), lambda r: r.update(z3Version=None),
                     lambda r: r["options"].update(verifyRefinements=False),
                     lambda r: r["files"][0].update(contractsReached=False),
                     lambda r: r["files"][0].update(observationErrors=["missing"]),
                     lambda r: r["files"][0]["input"].update(sha256="0" * 64),
                     lambda r: r["files"][0].update(generatedSha256="0" * 64),
                     lambda r: r.update(compilerSha256="0" * 64),
                     lambda r: r.update(files=[])]
        rows = evidence.snapshot(self.root, self.config)
        for mutation in mutations:
            report = copy.deepcopy(self.inventory)
            mutation(report)
            with self.subTest(report=report), self.assertRaises(ValueError):
                evidence.check_inventory(self.root, self.config, rows, report)

    def test_unknown_stays_unknown_with_runtime_guard_but_unchecked_refused(self):
        site = dict(id="goal", kind="Postcondition", status="unknown", guard="emitted", isVacuous=False)
        self.inventory["files"][0]["sites"] = [site]
        rows = evidence.snapshot(self.root, self.config)
        evidence.check_inventory(self.root, self.config, rows, self.inventory)
        self.assertEqual("unknown", site["status"])
        for status, guard, vacuous in [("unknown", "none", False), ("unsupported", "elided", False),
                                      ("proven", "elided", True), ("refuted", "emitted", False),
                                      ("unavailable", "emitted", False)]:
            site.update(status=status, guard=guard, isVacuous=vacuous)
            with self.subTest(status=status, guard=guard), self.assertRaises(ValueError):
                evidence.check_inventory(self.root, self.config, rows, self.inventory)
        site.update(kind="RefinementSatisfiability", status="proven", guard=None)
        evidence.check_inventory(self.root, self.config, rows, self.inventory)

    def test_unchecked_passthrough_and_violated_trust_are_not_accepted(self):
        rows = evidence.snapshot(self.root, self.config)
        self.inventory["files"][0]["preservedBytes"] = 1
        with self.assertRaisesRegex(ValueError, "preserved C#"):
            evidence.check_inventory(self.root, self.config, rows, self.inventory)
        self.inventory["files"][0]["preservedBytes"] = 0
        self.inventory["trustRoots"]["state"] = "violated"
        with self.assertRaisesRegex(ValueError, "trust-root"):
            evidence.check_inventory(self.root, self.config, rows, self.inventory)

    def test_build_cache_is_a_byte_link_not_a_green_validation(self):
        state = self.root / "build-state/input"
        value = json.loads(state.read_text())
        value["files"]["input"]["outputContentHash"] = "0" * 64
        state.write_text(json.dumps(value))
        with self.assertRaisesRegex(ValueError, "Stale source/generated"):
            self.capture()
        self.assertFalse(self.output.exists())

    def test_missing_failed_or_waived_packet_cannot_publish_record(self):
        for packet in [dict(command="review-packet", data=None),
                       dict(command="review-packet", data=dict(waivers=[]),
                            diagnostics=[dict(severity="error")]),
                       dict(command="review-packet", data=dict(waivers=["checks off"]), diagnostics=[])]:
            with self.subTest(packet=packet), self.assertRaises(ValueError):
                evidence.check_packet(packet)

    def test_missing_or_changed_generator_results_are_rejected(self):
        record = self.capture()
        result = self.output / "inventory.process.json"
        result.write_text('{"exitCode":1,"timedOut":false}')
        with self.assertRaisesRegex(ValueError, "Changed evidence report"):
            self.check(record)
        result.unlink()
        with self.assertRaises(OSError):
            self.check(record)

    def test_generation_failure_retains_original_output_and_no_success_record(self):
        out = self.root / "failed"
        out.mkdir()
        with self.assertRaisesRegex(ValueError, "exited 7"):
            evidence.run_existing([sys.executable, "-c",
                                   "import sys; print('partial'); sys.exit(7)"], self.root, out, "inventory")
        self.assertEqual("partial\n", (out / "inventory.json").read_text())
        self.assertEqual(7, json.loads((out / "inventory.process.json").read_text())["exitCode"])
        self.assertFalse((out / "record.json").exists())

    def test_symlinks_duplicate_roles_and_duplicate_json_are_refused(self):
        path = self.root / "dependency/link"
        path.symlink_to(self.compiler)
        with self.assertRaisesRegex(ValueError, "Symlink"):
            evidence.snapshot(self.root, self.config)
        path.unlink()
        self.config["inputs"].append(dict(role="source", path="source/input"))
        with self.assertRaisesRegex(ValueError, "Duplicate/overlapping"):
            evidence.snapshot(self.root, self.config)
        self.config_path.write_text('{"schemaVersion":1,"schemaVersion":2}')
        with self.assertRaisesRegex(ValueError, "duplicate JSON key"):
            evidence.read_json(self.config_path)

    def test_readiness_absence_fails_closed(self):
        record = self.capture()
        self.config_path.write_text(json.dumps(self.readiness_plan()))
        with patch.dict(sys.modules, {"evidence_readiness": None}):
            with self.assertRaisesRegex(ValueError, "readiness validator unavailable"):
                evidence.release_check(self.root, self.output, record["candidate"], self.config_path)

    def test_readiness_recomputed_and_raw_inputs_checked_without_effect_claim(self):
        record = self.capture()
        self.config_path.write_text(json.dumps(self.readiness_plan()))
        report = dict(schemaVersion=1, candidate=record["candidate"], ready=True, failures=[],
                      attempts=[dict(kind="sweep", attempt=n, directory=f"fixture-{n}", runExit=0,
                                     reportExit=0, executed=1) for n in (1, 2)] +
                               [dict(kind="validation", id="control", attempt=n, exitCode=0,
                                     total=1, executed=1, passed=1) for n in (1, 2)],
                      inputs=[dict(path=str(self.config_path),
                                   sha256=evidence.digest(self.config_path.read_bytes()))])
        module = types.ModuleType("evidence_readiness")
        module.validate_readiness = lambda *args: report
        with patch.dict(sys.modules, {"evidence_readiness": module}):
            result = evidence.release_check(self.root, self.output, record["candidate"], self.config_path)
            self.assertTrue(result["ready"])
            self.assertFalse(result["effectContainment"])
            attempts = report.pop("attempts")
            with self.assertRaisesRegex(ValueError, "Incomplete readiness"):
                evidence.release_check(self.root, self.output, record["candidate"], self.config_path)
            for value in ([], [dict(kind="sweep", attempt=1)], attempts[:2]):
                report["attempts"] = value
                with self.assertRaisesRegex(ValueError, "observations?"):
                    evidence.release_check(self.root, self.output, record["candidate"], self.config_path)
            report["attempts"] = attempts
            report.update(ready=False, failures=[dict(kind="invalid-harness", code="control", message="failed")])
            result = evidence.release_check(self.root, self.output, record["candidate"], self.config_path)
            self.assertFalse(result["ready"])
            self.assertEqual(report, result["readiness"])
            self.config_path.write_text(self.config_path.read_text() + " ")
            with self.assertRaisesRegex(ValueError, "plan is not"):
                evidence.release_check(self.root, self.output, record["candidate"], self.config_path)

    def test_readiness_cannot_pin_a_different_runtime_or_solver(self):
        record = self.capture()
        for field in ("runtimeSha256", "managedZ3Sha256", "nativeZ3Sha256"):
            plan = self.readiness_plan()
            plan[field] = "0" * 64
            self.config_path.write_text(json.dumps(plan))
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "runtime/solver differs"):
                evidence.release_check(self.root, self.output, record["candidate"], self.config_path)


if __name__ == "__main__":
    unittest.main()
