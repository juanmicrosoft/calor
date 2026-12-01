import json
import subprocess
import tempfile
import unittest
from pathlib import Path


BENCH = Path(__file__).resolve().parents[1]
VALIDATE = BENCH / "validate-telemetry.sh"
ARCHIVE = BENCH / "epochs/ws5-probe-001/W5A-001-report-audit/calor/run-1/journal.jsonl"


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


if __name__ == "__main__":
    unittest.main()
