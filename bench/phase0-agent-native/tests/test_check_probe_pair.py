"""check-probe-pair.sh extra arm keys (#1815 part 2): refusals before any build."""
import json
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

BENCH = Path(__file__).resolve().parents[1]
SCRIPT = BENCH / "check-probe-pair.sh"
FIXTURE = BENCH / "tests/fixtures/arm-definitions"
PAIR = BENCH / "pairs/W5B-001-shipping-quote"


def check(*args):
    return subprocess.run(["bash", str(SCRIPT), *map(str, args)], capture_output=True, text=True, timeout=60)


class ExtraArmAdmissionTests(unittest.TestCase):
    def test_unknown_key_is_refused(self):
        run = check("--syntax", "0.30", "--arm", "csharp-missing", "--arm-definitions", FIXTURE, PAIR)
        self.assertEqual(run.returncode, 3, run.stderr)
        self.assertIn("no arm definition", run.stderr)

    def test_definition_outside_the_pair_needs_the_source_selection_option(self):
        run = check("--arm", "csharp-alt", "--arm-definitions", FIXTURE, PAIR)
        self.assertEqual(run.returncode, 3, run.stderr)
        self.assertIn("only under --syntax 0.30", run.stderr)

    def test_a_pair_without_an_overlay_is_refused(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp) / "definitions"
            shutil.copytree(FIXTURE, root)
            (root / "csharp-alt/pairs" / PAIR.name / "overlay.json").unlink()
            run = check("--syntax", "0.30", "--arm", "csharp-alt", "--arm-definitions", root, PAIR)
        self.assertEqual(run.returncode, 3, run.stderr)
        self.assertIn("no overlay.json", run.stderr)

    def test_definitions_root_without_an_arm_is_a_usage_error(self):
        run = check("--arm-definitions", FIXTURE, PAIR)
        self.assertEqual(run.returncode, 2, run.stderr)


if __name__ == "__main__":
    unittest.main()
