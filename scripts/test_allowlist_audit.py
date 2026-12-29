"""Approved acceptance preparation for the real Calor allowlist-audit CLI.

Build the Release utility first, or set ALLOWLIST_AUDIT_DLL to its built DLL.
These tests are agent-authored acceptance preparation, not independently
human-authored tests or tests secured by isolation.
"""

import os
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
ALLOWLIST = ".calor-csharp-allowlist"
HEADER = f"allowlist-audit: checking {ALLOWLIST}"
STALE = (
    "does not exist; a stale entry keeps permission alive for a path nothing occupies"
)
DUPLICATE = "is listed more than once"
WILDCARD = "contains a wildcard; the allowlist requires specific paths"
NON_CS = "is not a .cs path, so the guard can never match it"
EXEMPT = (
    "is under a structurally exempt tree, so the entry grants nothing and misleads"
)
PENDING = "pending: pre-registered, file not merged yet"
NOW_EXISTS = "is marked pending but now exists; remove the pending marker"


class AuditFixture(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        configured = os.environ.get("ALLOWLIST_AUDIT_DLL")
        cls.dll = (
            Path(configured).resolve()
            if configured is not None
            else ROOT
            / "tools/calor-allowlist-audit/bin/Release/net10.0/calor-allowlist-audit.dll"
        )
        if not cls.dll.is_file():
            raise FileNotFoundError(
                f"Build the real allowlist-audit DLL or set ALLOWLIST_AUDIT_DLL: {cls.dll}"
            )

    def setUp(self):
        # Keep disposable fixture files inside the workspace, never system /tmp.
        fixture = tempfile.TemporaryDirectory(prefix=".allowlist-audit-test-", dir=ROOT)
        self.addCleanup(fixture.cleanup)
        self.root = Path(fixture.name)

    def run_audit(self, contents, existing=()):
        if contents is not None:
            (self.root / ALLOWLIST).write_text(contents, encoding="utf-8")
        for entry in existing:
            path = self.root / entry
            self.assertEqual(path.suffix, ".cs")
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("// Existing audit fixture.\n", encoding="utf-8")
        result = subprocess.run(
            ["dotnet", str(self.dll)],
            cwd=self.root,
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=30,
            check=False,
        )
        self.assertEqual(result.stderr, "")
        return result

    def check_audit(self, contents, existing, entries, findings, diagnostics):
        result = self.run_audit(contents, existing)
        self.assertEqual(result.returncode, 1 if findings else 0, result.stdout)
        output = result.stdout.splitlines()
        self.assertGreaterEqual(len(output), 2, result.stdout)
        self.assertEqual(output[0], HEADER)
        self.assertEqual(
            output[-1], f"allowlist-audit: {entries} entries, {findings} finding(s)"
        )
        self.assertEqual(len(output[1:-1]), len(diagnostics), result.stdout)
        self.check_diagnostics(output[1:-1], diagnostics)


class DiagnosticScenarios:
    def test_stale(self):
        self.check_audit(
            "# justification\n\n  src/Gone.cs  \n", (), 1, 1,
            [(3, "src/Gone.cs", STALE)],
        )

    def test_duplicate(self):
        self.check_audit(
            "src/Existing.cs\n# another justification\n\n  src/Existing.cs \n",
            ("src/Existing.cs",), 2, 1,
            [(4, "src/Existing.cs", DUPLICATE)],
        )

    def test_wildcard(self):
        self.check_audit(
            "# specific paths required\nsrc/*.cs\n", (), 1, 1,
            [(2, "src/*.cs", WILDCARD)],
        )

    def test_non_cs(self):
        self.check_audit(
            "\n# ignored comments\nsrc/Notes.txt\n", (), 1, 1,
            [(3, "src/Notes.txt", NON_CS)],
        )

    def test_structurally_exempt(self):
        paths = (
            "tests/Existing.cs",
            "bench/Existing.cs",
            "tools/Calor.RoundTrip.Harness/Existing.cs",
        )
        self.check_audit(
            "# already exempt\n" + "\n".join(paths) + "\n",
            paths, 3, 3,
            [(index, entry, EXEMPT) for index, entry in enumerate(paths, 2)],
        )

    def test_pending_missing_is_informational(self):
        self.check_audit(
            "\n  # pending: next PR\n  src/Future.cs  \n", (), 1, 0,
            [(3, "src/Future.cs", PENDING)],
        )

    def test_pending_now_exists(self):
        self.check_audit(
            "# explanation\n# pending: landed already\nsrc/Existing.cs\n",
            ("src/Existing.cs",), 1, 1,
            [(3, "src/Existing.cs", NOW_EXISTS)],
        )

    def test_blank_line_clears_pending(self):
        self.check_audit(
            "# pending: next PR\n  \n" + "src/Future.cs\n", (), 1, 1,
            [(3, "src/Future.cs", STALE)],
        )

    def test_comment_clears_pending(self):
        self.check_audit(
            "# pending: next PR\n# ordinary justification\nsrc/Future.cs\n",
            (), 1, 1, [(3, "src/Future.cs", STALE)],
        )

    def test_pending_applies_exactly_once(self):
        self.check_audit(
            "# pending: first only\nsrc/First.cs\nsrc/Second.cs\n", (), 2, 1,
            [(2, "src/First.cs", PENDING), (3, "src/Second.cs", STALE)],
        )

    def test_same_entry_multiple_findings(self):
        self.check_audit(
            "# both paths are missing and exempt\n"
            "tests/Gone.cs\n\n# repeated justification\n  tests/Gone.cs \n",
            (), 2, 5,
            [
                (2, "tests/Gone.cs", EXEMPT),
                (2, "tests/Gone.cs", STALE),
                (5, "tests/Gone.cs", DUPLICATE),
                (5, "tests/Gone.cs", EXEMPT),
                (5, "tests/Gone.cs", STALE),
            ],
        )

    def test_mixed_entries_counts_and_diagnostic_order(self):
        self.check_audit(
            "# mixed fixture\n"                    # 1
            "\n"                                   # 2
            "  src/Existing.cs  \n"                 # 3
            "# pending: missing is informational\n" # 4
            "src/Future.cs\n"                       # 5
            "# pending: existing is a finding\n"    # 6
            "src/Existing.cs\n"                     # 7
            "tests/*.txt\n"                         # 8
            "# pending: must be consumed here\n"    # 9
            "src/*.cs\n"                            # 10
            "src/Gone.cs\n"                         # 11
            "# pending: cleared below\n"            # 12
            "# ordinary comment\n"                  # 13
            "src/AfterComment.cs\n",                # 14
            ("src/Existing.cs",), 7, 8,
            [
                (5, "src/Future.cs", PENDING),
                (7, "src/Existing.cs", DUPLICATE),
                (7, "src/Existing.cs", NOW_EXISTS),
                (8, "tests/*.txt", WILDCARD),
                (8, "tests/*.txt", NON_CS),
                (8, "tests/*.txt", EXEMPT),
                (10, "src/*.cs", WILDCARD),
                (11, "src/Gone.cs", STALE),
                (14, "src/AfterComment.cs", STALE),
            ],
        )


class RegressionBehaviorTests(DiagnosticScenarios, AuditFixture):
    def check_diagnostics(self, actual, expected):
        # Only the prefix is allowed to change; preserve entry, reason and order.
        for text, (_, entry, problem) in zip(actual, expected):
            self.assertTrue(text.endswith(f"{entry} — {problem}"), text)

    def test_clean_comments_blank_lines_and_trimmed_paths(self):
        paths = (
            "src/Existing.cs",
            "tests-extra/Existing.cs",
            "benchmarks/Existing.cs",
            "tools/Calor.RoundTrip.HarnessExtra/Existing.cs",
        )
        self.check_audit(
            "  # explanation\n\n  " + "  \n".join(paths) + "  \n# trailing\n",
            paths, 4, 0, [],
        )

    def test_empty_allowlist(self):
        self.check_audit("", (), 0, 0, [])

    def test_missing_allowlist(self):
        result = self.run_audit(None)
        self.assertEqual(result.returncode, 2)
        self.assertEqual(
            result.stdout,
            "allowlist-audit: .calor-csharp-allowlist not found "
            "(run from the repository root).\n",
        )

    def test_pending_marker_prefix_and_case_are_preserved(self):
        self.check_audit(
            "# pendingLater\nsrc/First.cs\n# Pending: not a marker\nsrc/Second.cs\n",
            (), 2, 1,
            [(2, "src/First.cs", PENDING), (4, "src/Second.cs", STALE)],
        )


class LineDiagnosticTests(DiagnosticScenarios, AuditFixture):
    def check_diagnostics(self, actual, expected):
        self.assertEqual(
            actual,
            [
                f"{ALLOWLIST}:{line}: {entry} — {problem}"
                for line, entry, problem in expected
            ],
        )


if __name__ == "__main__":
    unittest.main(verbosity=2)
