#!/usr/bin/env python3
"""No-agent acceptance controls for the six registered path-2 templates."""

import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parent
CONTROLS = {
    "01": ("Math.calr", "return total", "return val * 2 + prior", "Calculate: expected '73'"),
    "02": ("Db.calr", "! db", "!", "Wrong declared effect row on LoadUserSettings"),
    "03": ("Invoice.calr", "return (price + t)", "return price + price / 10", "InvoiceLine: expected '43'"),
    "04": ("Score.calr", "result <= max", "result <= result", "Wrong or unverified contract on ClampScore"),
    "05": ("Grid.calr", "SumPlane(x, size)", "SumPlane(0, size)", "SumGrid: expected"),
    "06": ("Pipeline.calr", "set closed true", "set closed false", "observed call sequence"),
}
UNEDITED = {
    "01": "Unexpected or missing gate function",
    "02": "Wrong declared effect row",
    "03": "Unexpected or missing gate function",
    "04": "Wrong or unverified contract",
    "05": "Unexpected or missing gate function",
    "06": "FetchAndStore needs one try block",
}


class PathGateTests(unittest.TestCase):
    def check_gate(self, template, workspace, *, error=None):
        run = subprocess.run(["bash", str(template / "acceptance.sh"), str(workspace)],
                             capture_output=True, text=True, timeout=130)
        output = run.stdout + run.stderr
        if error is None:
            self.assertEqual(run.returncode, 0, output)
            self.assertEqual(run.stdout.splitlines()[-1], f"Gate {template.name[5:7]} passed.", output)
        else:
            self.assertEqual(run.returncode, 1, output)
            reasons = [line for line in output.splitlines() if line.startswith("Gate rejected: ")]
            self.assertEqual(len(reasons), 1, output)
            self.assertTrue(reasons[0].startswith(f"Gate rejected: {error}"), output)

    def test_registered_expected_setup_and_wrong_edits(self):
        entries = [line.removeprefix("template:") for line in (ROOT / "phase-2-gate-tasks.txt").read_text().splitlines()
                   if line.startswith("template:")]
        self.assertCountEqual([name[5:7] for name in entries], CONTROLS)
        for name in entries:
            number = name[5:7]
            template = ROOT / "templates/path-2-gate" / name
            with self.subTest(template=name, case="expected"):
                self.check_gate(template, template / "expected")
            with self.subTest(template=name, case="setup"):
                self.check_gate(template, template / "setup", error=UNEDITED[number])
            with self.subTest(template=name, case="incorrect edit"), tempfile.TemporaryDirectory() as temporary:
                work = Path(temporary)
                shutil.copytree(template / "expected", work, dirs_exist_ok=True)
                filename, old, new, diagnostic = CONTROLS[number]
                target = work / filename
                contents = target.read_text()
                self.assertEqual(contents.count(old), 1)
                target.write_text(contents.replace(old, new))
                self.check_gate(template, work, error=diagnostic)

    def test_equivalent_postcondition_is_accepted(self):
        template, = (ROOT / "templates/path-2-gate").glob("task-04-*")
        with tempfile.TemporaryDirectory() as temporary:
            work = Path(temporary)
            shutil.copytree(template / "expected", work, dirs_exist_ok=True)
            score = work / "Score.calr"
            original = score.read_text()
            self.assertIn("result <= max", original)
            score.write_text(original.replace("result <= max", "max >= result"))
            self.check_gate(template, work)

    def test_equal_results_do_not_substitute_for_the_requested_edits(self):
        controls = [
            ("03", "Invoice.calr", "ComputeTax(price)", "InvoiceFooter(price)", "InvoiceLine direct tax calls"),
            ("05", "Grid.calr",
             "for y from 0 to size step 1\n      for z from 0 to size step 1\n        var sum = (sum + (x + (y + z)))",
             "if size >= 0\n      set sum ((size + 1) * (size + 1) * (x + size))",
             "SumPlane must contain the two nested plane loops"),
            ("06", "Pipeline.calr", "return -2", "return -1", "FetchAndStore: expected '-2'"),
            ("06", "Pipeline.calr", "var closed = false", "var closed = true", "observed call sequence"),
        ]
        for number, filename, old, new, diagnostic in controls:
            with self.subTest(number=number, edit=old), tempfile.TemporaryDirectory() as temporary:
                template, = (ROOT / "templates/path-2-gate").glob(f"task-{number}-*")
                work = Path(temporary)
                shutil.copytree(template / "expected", work, dirs_exist_ok=True)
                target = work / filename
                contents = target.read_text()
                self.assertEqual(contents.count(old), 1)
                target.write_text(contents.replace(old, new))
                self.check_gate(template, work, error=diagnostic)


if __name__ == "__main__":
    unittest.main()
