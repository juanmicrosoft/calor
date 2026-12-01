import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


BENCH = Path(__file__).resolve().parents[1]
VALIDATE = BENCH / "validate-telemetry.sh"
ARCHIVE = BENCH / "epochs/ws5-probe-001/W5A-001-report-audit/calor/run-1/journal.jsonl"
FIXTURES = BENCH / "tests/fixtures/harness-capture"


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
            {"code": "CS0103", "severity": "error", "generated": False},
            {"code": "CS0103", "severity": "error", "generated": True},
            {"code": "NU1903", "severity": "warning", "generated": False},
        ],
        "build_diagnostics_truncated": False,
    }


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
        for changes in ({"hasFix": False}, {"hasFix": "true"}, {"severity": "fatal"}):
            invalid.append({**new, "diagnostics": [{**new["diagnostics"][0], **changes}]})
        for changes in ({"code": "Calor0410"}, {"generated": 1}, {"severity": "info"}):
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
        self.assertEqual(envelope["diagnostics"], [
            {**enriched_record()["diagnostics"][0], "declarationId": "f001"},
            *enriched_record()["diagnostics"][1:],
        ])
        self.assertEqual(rebuild, {"build_diagnostics": [
            {"code": "CS0103", "severity": "error", "generated": False},
            {"code": "CS0103", "severity": "error", "generated": True},
            {"code": "CS1030", "severity": "warning", "generated": False},
        ], "build_diagnostics_truncated": False})
        result = validate([{**archived_record(), "schema": "loop-telemetry/3", **envelope, **rebuild}])
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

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


if __name__ == "__main__":
    unittest.main()
