#!/usr/bin/env python3
"""Test the current-checkout report without invoking either benchmark arm."""

from pathlib import Path
import subprocess
import tempfile
import unittest


RUNNER = Path(__file__).with_name("run-refactoring-benchmark.sh").resolve()


class RefactoringReportTests(unittest.TestCase):
    def test_observed_counts_only(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp, "comparison.md")
            # --help is inert even if an old runner invokes main while being sourced.
            subprocess.run(["bash", "-c", '''
                source "$1" --help
                REPORT_FILE=$2
                parse_results $'Passed:  2\\nFailed:  1' calor
                parse_results $'Passed:  0\\nFailed:  3' csharp
                generate_report
            ''', "bash", RUNNER, path], check=True, capture_output=True)
            text = path.read_text()
            self.assertIn("After-only", text.splitlines()[0])
            self.assertIn("excluded from claims", text)
            self.assertEqual(["| Tasks Passed | 2 | 0 |", "| Tasks Failed | 1 | 3 |"],
                             [line for line in text.splitlines() if line.startswith("| Tasks")])
            for claim in ("advantage", "key differentiators", "outperformed"):
                self.assertNotIn(claim, text.lower())

    def test_missing_or_ambiguous_totals_are_not_scores(self):
        for output in ("agent failed to start", "Passed:  1", "Passed:  1\nPassed:  2\nFailed:  0"):
            with self.subTest(output=output):
                result = subprocess.run(["bash", "-c", 'source "$1" --help; parse_results "$2" calor',
                                         "bash", RUNNER, output], capture_output=True, text=True)
                self.assertNotEqual(0, result.returncode)
                self.assertIn("expected exactly one", result.stderr)


if __name__ == "__main__":
    unittest.main()
