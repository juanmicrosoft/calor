import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


BENCH = Path(__file__).resolve().parents[1]
VALIDATE = BENCH / "validate-telemetry.sh"
ARCHIVE = BENCH / "epochs/ws5-probe-001/W5A-001-report-audit/calor/run-1/journal.jsonl"
FIXTURES = BENCH / "tests/fixtures/harness-capture"
REPO = BENCH.parents[1]
PAIR = BENCH / "pairs/N1-001-string-utils"
CLI = REPO / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
TASKS = REPO / "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll"
PRODUCT = CLI.is_file() and TASKS.is_file()
ISOLATED_PRODUCT = PRODUCT and sys.platform == "darwin" and os.access("/usr/bin/sandbox-exec", os.X_OK)


def archived_record():
    with ARCHIVE.open(encoding="utf-8") as journal:
        return json.loads(journal.readline())


def enriched_record():
    return {
        **archived_record(),
        "schema": "loop-telemetry/3",
        "diagnostics": [
            {"code": "Calor0006", "severity": "error", "hasFix": True, "isSafeToApply": True},
            {"code": "Calor0410", "severity": "warning", "hasFix": True, "isSafeToApply": False},
            {"code": "Calor0332", "severity": "info", "hasFix": False, "isSafeToApply": False},
        ],
        "build_diagnostics": [
            {"code": "CS0103", "severity": "error", "generated": False, "originKind": "calr"},
            {"code": "CS0103", "severity": "error", "generated": True, "originKind": "g.cs"},
            {"code": "NU1903", "severity": "warning", "generated": False, "originKind": "other"},
        ],
        "build_diagnostics_truncated": False,
    }


def located(entries, *sites):
    """Entries as loop-telemetry/4 projects them: each gains (file, line, function)."""
    return [{**entry, "file": file, "line": line, "function": function}
            for entry, (file, line, function) in zip(entries, sites)]


def validate(records, *options):
    with tempfile.TemporaryDirectory() as temp:
        journal = Path(temp) / "journal.jsonl"
        journal.write_text("".join(json.dumps(record) + "\n" for record in records), encoding="utf-8")
        return subprocess.run(["bash", str(VALIDATE), *options, str(journal)], capture_output=True,
                              text=True, timeout=30)


def encode(kind, path):
    process = subprocess.run([sys.executable, str(BENCH / "observer-diagnostics.py"), kind, str(path)],
                             check=True, capture_output=True, text=True, timeout=30)
    return json.loads(process.stdout)


class LoopTelemetryReaderTests(unittest.TestCase):
    def test_reads_both_versions_without_treating_missing_fields_as_zero(self):
        old, new = archived_record(), enriched_record()
        old["diagnostics"] = [{"code": "CS1002", "declarationId": "f001"}]
        result = validate([old, new])
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        pure = validate([old, new], "--expect", "loop-telemetry/3")
        self.assertEqual(pure.returncode, 1, pure.stdout + pure.stderr)
        self.assertIn("journal.jsonl:1: stream purity", pure.stdout)
        self.assertNotIn("journal.jsonl:2:", pure.stdout)

    def test_rejects_missing_or_inconsistent_v3_observations(self):
        new = enriched_record()
        invalid = []
        for field in ("diagnostics", "build_diagnostics", "build_diagnostics_truncated"):
            invalid.append({k: v for k, v in new.items() if k != field})
        for field in ("severity", "hasFix", "isSafeToApply"):
            diagnostic = dict(new["diagnostics"][0])
            del diagnostic[field]
            invalid.append({**new, "diagnostics": [diagnostic]})
        for changes in ({"hasFix": False}, {"hasFix": "true"}, {"severity": "fatal"}, {"isSafeToApply": "false"}):
            invalid.append({**new, "diagnostics": [{**new["diagnostics"][0], **changes}]})
        build = dict(new["build_diagnostics"][0])
        del build["originKind"]
        invalid.append({**new, "build_diagnostics": [build]})
        for changes in ({"code": "Calor0410"}, {"generated": 1}, {"severity": "info"}, {"originKind": "calor"}):
            invalid.append({**new, "build_diagnostics": [{**new["build_diagnostics"][0], **changes}]})
        invalid.append({**new, "build_diagnostics_truncated": 1})
        invalid.append({**new, "build_diagnostics": new["build_diagnostics"] * 17})
        invalid.append({**new, "schema": "loop-telemetry/2"})
        invalid.append({**archived_record(), "diagnostics": new["diagnostics"]})
        result = validate(invalid)
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        for line in range(1, len(invalid) + 1):
            self.assertIn(f"journal.jsonl:{line}:", result.stdout)
        self.assertIn(f"0 valid, {len(invalid)} invalid", result.stdout)


class ObserverDiagnosticTests(unittest.TestCase):
    def test_distinct_rebuild_sites_and_per_instance_fix_flags(self):
        envelope = encode("envelope", FIXTURES / "fix-flags.envelope.json")
        rebuild = encode("build-log", FIXTURES / "observer-msbuild.txt")
        self.assertTrue(envelope["envelope_valid"])
        self.assertFalse(envelope["diagnostics_truncated"])
        self.assertEqual(envelope["diagnostics"], located([
            {**enriched_record()["diagnostics"][0], "declarationId": "f001"},
            *enriched_record()["diagnostics"][1:],
        ], (None, 2, None), (None, 4, None), (None, 8, None)))
        self.assertEqual(rebuild, {"build_diagnostics": located([
            {"code": "CS0103", "severity": "error", "generated": False, "originKind": "cs"},
            {"code": "CS0103", "severity": "error", "generated": True, "originKind": "g.cs"},
            # #line maps generated C# back to the .calr source, so it is not marked generated.
            {"code": "CS0103", "severity": "error", "generated": False, "originKind": "calr"},
            {"code": "CS1030", "severity": "warning", "generated": False, "originKind": "cs"},
            {"code": "NU1903", "severity": "warning", "generated": False, "originKind": "other"},
        ], ("Hand written.cs", 7, None), ("Generated.g.cs", 14, None), ("Program.calr", 4, None),
           ("Hand written.cs", 3, None), ("Src.csproj", None, None)),
            "build_diagnostics_truncated": False})
        result = validate([{**archived_record(), "schema": "loop-telemetry/4", **envelope, **rebuild}])
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_v029_fix_without_safety_flag_is_recorded_as_unknown(self):
        # Exact arm-A v0.29.0 envelope shape: EnvelopeFix has only description and edits.
        source = json.loads((FIXTURES / "fix-v029.envelope.json").read_text(encoding="utf-8"))
        self.assertNotIn("isSafeToApply", source["diagnostics"][0]["fix"])
        projected = encode("envelope", FIXTURES / "fix-v029.envelope.json")
        self.assertEqual(projected, {"envelope_valid": True, "diagnostics_truncated": False, "diagnostics": [
            {"code": "Calor0410", "severity": "error", "hasFix": True, "isSafeToApply": None,
             "declarationId": "f001", "file": "Leaf.calr", "line": 3, "function": None}]})
        result = validate([{**enriched_record(), "schema": "loop-telemetry/4", **projected,
                            "build_diagnostics": []}], "--expect", "loop-telemetry/4")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "envelope.json"
            source["diagnostics"][0]["fix"]["isSafeToApply"] = None
            path.write_text(json.dumps(source), encoding="utf-8")
            self.assertEqual(encode("envelope", path),
                             {"envelope_valid": False, "diagnostics": [], "diagnostics_truncated": False})

    def test_repeated_build_summaries_do_not_trigger_truncation(self):
        # All entries project to the same three values; only complete sites deduplicate.
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "build.txt"
            lines = [f"Some.g.cs({n},1): warning CS0168: unused\n" for n in range(1, 51)]
            path.write_text("".join(lines + lines), encoding="utf-8")
            full = encode("build-log", path)
            self.assertEqual(len(full["build_diagnostics"]), 50)
            self.assertFalse(full["build_diagnostics_truncated"])
            with path.open("a", encoding="utf-8") as log:
                log.write("CSC : error CS2008: No source files specified.\n")
            overflow = encode("build-log", path)
            self.assertEqual(overflow["build_diagnostics"], full["build_diagnostics"])
            self.assertTrue(overflow["build_diagnostics_truncated"])

    def test_bad_fix_is_not_reclassified_as_no_fix(self):
        source = json.loads((FIXTURES / "fix-flags.envelope.json").read_text(encoding="utf-8"))
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "envelope.json"
            source["diagnostics"] = source["diagnostics"] * 17
            path.write_text(json.dumps(source), encoding="utf-8")
            capped = encode("envelope", path)
            self.assertTrue(capped["envelope_valid"] and capped["diagnostics_truncated"])
            self.assertEqual(len(capped["diagnostics"]), 50)
            source["diagnostics"][0]["fix"]["isSafeToApply"] = "false"
            path.write_text(json.dumps(source), encoding="utf-8")
            self.assertEqual(encode("envelope", path),
                             {"envelope_valid": False, "diagnostics": [], "diagnostics_truncated": False})


ARM_A_ROOT = os.environ.get("CALOR_P0_ARM_A_ROOT")
ARM_A_CLI = Path(ARM_A_ROOT or ".") / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"


@unittest.skipUnless(ARM_A_ROOT and ARM_A_CLI.is_file() and shutil.which("dotnet"),
                     "CALOR_P0_ARM_A_ROOT with a Release v0.29 compiler required")
class ArmAEnvelopeIntegrationTests(unittest.TestCase):
    def test_fixable_calor0410_is_recorded(self):
        with tempfile.TemporaryDirectory() as temp:
            source, output = Path(temp) / "src", Path(temp) / "out"
            source.mkdir()
            output.mkdir()
            (source / "Leaf.calr").write_text(
                "§M{m001:M}\n§F{f001:Leaf:pub} () -> void\n  §E{}\n"
                "  §C{Console.WriteLine} §A \"leaf\" §/C\n", encoding="utf-8")
            run = subprocess.run([sys.executable, str(BENCH / "observer-diagnostics.py"), "observe-calor",
                                  str(source), str(output), "0" * 40, shutil.which("dotnet"), str(ARM_A_CLI)],
                                 capture_output=True, text=True, timeout=180)
            self.assertEqual(run.returncode, 0, run.stderr)
            fields = json.loads(run.stdout)
            raw = json.loads((output / ".last-envelope.json").read_text(encoding="utf-8-sig"))
            fixes = [d["fix"] for d in raw["diagnostics"] if d["code"] == "Calor0410"]
            self.assertTrue(fixes and all("isSafeToApply" not in fix for fix in fixes), raw)
            self.assertIs(fields["envelope_valid"], True)
            unlocated = [{k: v for k, v in d.items() if k not in ("file", "line", "function")}
                         for d in fields["diagnostics"]]
            self.assertIn({"code": "Calor0410", "severity": "error", "hasFix": True, "isSafeToApply": None,
                           "declarationId": "f001"}, unlocated)


@unittest.skipUnless(shutil.which("dotnet") and shutil.which("jq"), ".NET SDK and jq required")
class ObserverIntegrationTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        shutil.copyfile(REPO / "global.json", self.root / "global.json")
        self.stub = self.root / "claude"
        self.stub.write_text("#!/bin/sh\n[ \"$1\" = --version ] || exit 99\necho offline-control\n")
        self.stub.chmod(0o755)
        self.env = dict(os.environ, PATH=str(self.root) + os.pathsep + os.environ["PATH"],
                        TMPDIR=str(self.root), CALOR_TELEMETRY_OPTOUT="1", CALOR_P0_SKIP_ARM_CANARY="0",
                        CALOR_P0_EPOCHS_DIR=str(self.root / "epochs"))
        self.assertEqual(shutil.which("claude", path=self.env["PATH"]), str(self.stub))
        self.env.pop("CALOR_P0_RUN_PAIR", None)

    def invoke(self, script, *args):
        run = subprocess.run(["bash", str(BENCH / script), *map(str, args)], cwd=REPO, env=self.env,
                             capture_output=True, text=True, timeout=360)
        self.assertEqual(run.returncode, 0, run.stderr + run.stdout)

    def read_run(self, directory, language):
        result, = directory.rglob("result.json")
        run = result.parent
        meta = json.loads(result.read_text())
        self.assertFalse(meta["invalid"], meta.get("isolation"))
        self.assertTrue(meta["taskSuccess"])
        if ISOLATED_PRODUCT:
            self.assertEqual(meta["isolation"]["mode"], "seatbelt")
            self.assertIs(meta["isolation"]["canary"]["ok"], True)
        rows = [json.loads(line) for line in (run / "journal.jsonl").read_text().splitlines()]
        self.assertTrue(rows)
        self.assertTrue(all(row["schema"] == "loop-telemetry/4" for row in rows))
        validated = validate(rows, "--expect", "loop-telemetry/4")
        self.assertEqual(validated.returncode, 0, validated.stdout + validated.stderr)
        hashes = {row["src_tree_hash"] for row in rows}
        self.assertEqual({f"{h}.txt" for h in hashes}, {p.name for p in (run / "build-logs").iterdir()})
        if language == "calor":
            self.assertEqual({f"{h}.json" for h in hashes}, {p.name for p in (run / "envelopes").iterdir()})
            self.assertTrue(all(row["envelope_valid"] is True for row in rows))
            self.assertIs(meta["envelopeValidAll"], True)
        else:
            self.assertFalse((run / "envelopes").exists())
            self.assertTrue(all(row["envelope_valid"] is None and not row["diagnostics"] for row in rows))
            self.assertIsNone(meta["envelopeValidAll"])
        self.assertIsInstance(meta["meanFeedbackLatencyMs"], int)
        return run, rows

    @unittest.skipUnless(PRODUCT, "Release compiler and Tasks required")
    def test_labelled_null_epoch_uses_v4_and_retains_each_source_receipt(self):
        arms = self.root / "arms.json"
        arms.write_text(json.dumps([{"arm": "calor", "label": "primer", "syntax": "0.30",
                                     "exemplar": str(REPO / "src/Calor.Compiler/Resources/agent-syntax-exemplar.md")}]))
        self.invoke("run-epoch.sh", "--null-agent", "--arm-list", arms, "--pairs", "N1-001", "--epoch", "local-null")
        epoch = self.root / "epochs/local-null"
        self.assertEqual(json.loads((epoch / "pins.json").read_text())["telemetrySchema"], "loop-telemetry/4")
        _, rows = self.read_run(epoch, "calor")
        self.assertEqual([row["arm"] for row in rows], ["calor+exemplar"] * 2)
        self.assertEqual([row["edited"] for row in rows], [False, True])
        self.assertTrue(rows[1]["edit_target_ids"])

    def stub_run(self, language, filename, reference, first_edit):
        self.stub.write_text(
            "#!" + str(Path(sys.executable).resolve()) + "\n"
            "import json,pathlib,subprocess,sys\n"
            "if sys.argv[1:] == ['--version']: print('offline-control'); sys.exit(0)\n"
            "root=pathlib.Path.cwd(); file=root/" + repr(filename) + "\n"
            "def sidecars(): return sorted(p.relative_to(root).as_posix() for p in root.rglob('.calor'))\n"
            "before=sidecars()\n"
            "def build(): return subprocess.run(['dotnet','build','--nologo','-v','q'],"
            "stdout=subprocess.DEVNULL,stderr=subprocess.STDOUT).returncode\n"
            + first_edit + "\n"
            "file.write_text(" + repr(reference.read_text()) + ")\n"
            "if build(): sys.exit(22)\n"
            "print(json.dumps({'type':'result','subtype':'success','localControl':True,"
            "'before':before,'after':sidecars(),'usage':{'input_tokens':0,'output_tokens':0}}))\n")
        out = self.root / "control"
        mode = [] if ISOLATED_PRODUCT else ["--no-isolation"]
        self.invoke("run-pair.sh", *mode, "--syntax", "0.30", "--arm", language,
                    "--pair", PAIR, "--out", out)
        return self.read_run(out, language)

    def test_csharp_fail_fix_observes_only_the_failing_build_diagnostic(self):
        run, rows = self.stub_run("csharp", "TextUtils.cs", PAIR / "reference/csharp/TextUtils.cs",
                                  "file.write_text('#error OfflineControl\\n')\nif build()==0: sys.exit(21)")
        self.assertTrue(json.loads((run / "agent.json").read_text())["localControl"])
        self.assertEqual([row["iteration"] for row in rows], [1, 2])
        self.assertNotEqual(rows[0]["exit"], 0)
        self.assertEqual(rows[0]["build_diagnostics"],
                         [{"code": "CS1029", "severity": "error", "generated": False, "originKind": "cs",
                           "file": "TextUtils.cs", "line": 1, "function": None}])
        self.assertEqual((rows[1]["exit"], rows[1]["build_diagnostics"]), (0, []))

    @unittest.skipUnless(PRODUCT, "Release compiler and Tasks required")
    def test_attributed_calor_edit_leaves_live_workspace_without_an_identity_sidecar(self):
        reference = REPO / "tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs" / PAIR.name / "reference/calor"
        run, rows = self.stub_run("calor", "TextUtils.calr", reference / "TextUtils.calr", "")
        self.assertTrue(rows[0]["edit_target_ids"])
        live = json.loads((run / "agent.json").read_text())
        self.assertTrue(live["localControl"])
        self.assertEqual((live["before"], live["after"]), ([], []))


if __name__ == "__main__":
    unittest.main()
