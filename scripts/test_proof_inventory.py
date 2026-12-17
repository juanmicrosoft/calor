"""Exercise the built console and optionally calibrate it against an isolated entry adapter."""

import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
HOST = ROOT / "tools/Calor.ProofInventory/bin/Release/net10.0/Calor.ProofInventory.dll"
ENTRY = None
SOURCE = """module Calibration
  func Positive public (int:x | (# > 0)) → int
    !
    => result > 0
    => result < 10
    return x
  func Impossible public (int:x | ((# < 0) && (# > 0))) → int
    !
    => result == 1
    return x
  func At public (int[]:a, int:i) → int
    !
    return a[i]
  func Claim public (int:x) → void
    !
    proof (x == x)
    proof (x < 1)
  func Caller public (int:n) → int
    !
    return Positive(n)
  func Untouched public () → int
    !
    return 0
  class Calc public
    func Count public (int[]:a) → int
      !
      => result >= 0
      return a.Length
"""


class InventoryTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.source = self.root / "control.calr"
        self.source.write_bytes(SOURCE.encode())

    def measure(self, host, *args, expected=0):
        run = subprocess.run(["dotnet", host, *args], cwd=self.root, text=True, capture_output=True, timeout=90)
        self.assertEqual(expected, run.returncode, run.stderr + run.stdout[-1500:])
        return json.loads(run.stdout) if run.stdout else None

    def test_directory_and_optional_entry_calibration(self):
        self.measure(HOST, "--project", "missing.csproj", self.source, expected=2)
        (self.root / "broken.calr").write_text("not a module")
        result = self.measure(HOST, ".")
        self.assertTrue(result["complete"])
        self.assertEqual(2, result["counts"]["given"])
        broken, good = result["files"]
        self.assertFalse(broken["contractsReached"] or broken["obligationsReached"])
        self.assertTrue(broken["firstError"])
        self.assertTrue(good["verified"])
        self.assertEqual(7, len(good["declarations"]))
        self.assertTrue(good["manifests"])
        sites = good["sites"]
        self.assertTrue(any(s["isVacuous"] and s["guard"] == "emitted" for s in sites))
        self.assertEqual({"satisfiable": 1, "unsatisfiable": 1, "undecided": 0},
                         result["counts"]["refinementSatisfiability"])
        for expected in [("Postcondition", "proven", "elided"), ("Postcondition", "refuted", "emitted"),
                         ("Postcondition", "assumed", "emitted"), ("RefinementEntry", "runtime-only", "emitted"),
                         ("IndexBounds", "refuted", "none"), ("ProofObligation", "proven", "elided"),
                         ("Subtype", "refuted", "none")]:
            self.assertIn(expected, [(s["kind"], s["status"], s["guard"]) for s in sites])
        self.assertEqual(1, result["counts"]["assumedByAssumption"]["reference-model"])
        if ENTRY:
            before = self.measure(ENTRY, ".")
            for key in ("compilerSha256", "adapterSha256"):
                self.assertNotEqual(result.pop(key), before.pop(key))
            self.assertEqual(result, before)

    def test_manifest_preserves_bytes_and_logical_identity(self):
        fixture = self.source.rename(self.root / "control.calr.txt")
        row = dict(path=fixture.name, logicalPath="control.calr", sha256=hashlib.sha256(fixture.read_bytes()).hexdigest(),
                   stratum="kernel", layer="as-authored", project="example")
        (self.root / "manifest.json").write_text(json.dumps(dict(schemaVersion=1, files=[row])))
        for host in filter(None, (HOST, ENTRY)):
            result = self.measure(host, "--manifest", "manifest.json")
            self.assertEqual("control.calr", result["files"][0]["input"]["logicalPath"])
            self.assertEqual(row["sha256"], result["files"][0]["input"]["sha256"])
            self.assertEqual(result["counts"], self.measure(host, fixture)["counts"])
        fixture.write_bytes(b"changed")
        self.measure(HOST, "--manifest", "manifest.json", expected=2)

    def test_same_signature_abstract_and_out_guard_sites(self):
        self.source.write_text("""module Guards
  class A public
    func Check public (int:x | (# > 0)) → int
      !
      return x
  class B public
    func Check public (int:x | (# > 0)) → int
      !
      return x
  class C abstract
    func Check public abstract (int:x | (# > 0)) → int
      !
  class D public
    func Check public (int:x | (# > 0)) → void
      !
  func Check public (int:x | (# > 0)) → void
    !
  func SetBad public (out int:value | (# > 0)) → void
    ! mut
    set value -1
""")
        for host in filter(None, (HOST, ENTRY)):
            report = self.measure(host, self.source)
            file = report["files"][0]
            self.assertTrue(file["verified"], file["diagnostics"])
            self.assertCountEqual(["emitted"] * 4 + ["none"],
                                  [s["guard"] for s in file["sites"] if s["kind"] == "RefinementEntry"])
            self.assertCountEqual(["none", "emitted"],
                                  [s["guard"] for s in file["sites"] if s["kind"] == "Subtype"])

    def test_policy_is_read_from_committed_base_and_invalid_policy_fails_closed(self):
        def git(*args):
            return subprocess.check_output(["git", "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid",
                                            "-c", "commit.gpgsign=false", *args], cwd=self.root, text=True).strip()

        git("init", "-q")
        policy = self.root / ".calor/obligations.json"
        policy.parent.mkdir()
        policy.write_text(json.dumps({"protectedPaths": ["src"]}))
        git("add", ".calor/obligations.json")
        trailer = "Co-authored-by: Copilot App <223556219+Copilot@users.noreply.github.com>"
        git("commit", "-qm", "Fixture policy", "-m", trailer)
        base = git("rev-parse", "HEAD")
        policy.write_text("invalid")
        git("commit", "-qam", "Invalid fixture policy", "-m", trailer)
        head = git("rev-parse", "HEAD")
        for host in filter(None, (HOST, ENTRY)):
            result = self.measure(host, "--policy", base, head, self.source)
            self.assertEqual("unlocked", result["trustRoots"]["state"])
            self.assertEqual("obligation-changing", result["trustRoots"]["classification"])
            failed = self.measure(host, "--policy", head, head, self.source, expected=1)
            self.assertEqual("violated", failed["trustRoots"]["state"])
            self.assertTrue(failed["trustRoots"]["reasonCodes"])

    def test_missing_solver_fails_even_on_empty_scope(self):
        for host in filter(None, (HOST, ENTRY)):
            missing = self.root / host.stem
            shutil.copytree(host.parent, missing, ignore=shutil.ignore_patterns("runtimes", "libz3.*"))
            self.source.write_text("module Empty\n")
            report = self.measure(missing / host.name, self.source, expected=1)
            self.assertFalse(report["complete"])
            self.assertTrue(report["errors"])
            self.source.write_bytes(SOURCE.encode())
            report = self.measure(missing / host.name, self.source, expected=1)
            if report["z3Version"] is None:
                self.assertGreater(report["counts"]["status"]["unavailable"], 0)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--entry", type=Path)
    ENTRY = parser.parse_args().entry
    unittest.main(argv=[__file__])
