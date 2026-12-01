"""Disposable, zero-provider checks for the ordinary benchmark boundary."""
import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

BENCH = Path(__file__).resolve().parents[1]
REPO = BENCH.parents[1]
SPEC = importlib.util.spec_from_file_location("arm_isolation", BENCH / "arm-isolation.py")
isolation = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(isolation)
DLL = REPO / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
HAVE_PRODUCT = DLL.is_file() and (REPO / "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll").is_file()


class PathScrubTests(unittest.TestCase):
    def test_scans_build_outputs_prompt_environment_shim_and_symlinks(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ws, shim = root / "workspace", root / "shim"
            ws.mkdir()
            shim.mkdir()
            prompt, env = root / "prompt", root / "environment"
            prompt.write_text("ordinary task")
            env.write_text("{}")
            forbidden = root / "checkout"
            forbidden.mkdir()
            self.assertEqual(isolation.scrub(ws, shim, prompt, env, [forbidden])["hits"], [])
            for name in ("obj/cache.bin", "bin/assembly.dll"):
                path = ws / name
                path.parent.mkdir(exist_ok=True)
                path.write_bytes(b"\0" + str(forbidden).encode() + b"\0")
            (shim / "dotnet").write_text(str(forbidden))
            prompt.write_text(str(forbidden))
            env.write_text(json.dumps({"LEAK": str(forbidden)}))
            (ws / "link").symlink_to(forbidden, target_is_directory=True)
            hits = isolation.scrub(ws, shim, prompt, env, [forbidden])["hits"]
            for expected in ("workspace/obj/cache.bin", "workspace/bin/assembly.dll",
                             "shim/dotnet", "prompt", "environment",
                             "workspace/link:external-symlink"):
                self.assertIn(expected, hits)

    def test_packaged_template_has_no_checkout_or_project_reference(self):
        text = (BENCH / "templates/calor-arm/CalorArm.Staged.csproj.template").read_text()
        self.assertNotIn("ProjectReference", text)
        self.assertNotIn("__REPO_ROOT__", text)
        self.assertIn("__STAGED_PRODUCT__/Sdk/Sdk.targets", text)


@unittest.skipUnless(HAVE_PRODUCT and shutil.which("dotnet") and shutil.which("jq"),
                     "build Release Compiler and Tasks first")
class PackagedProductTests(unittest.TestCase):
    def test_staged_null_run_preserves_off_metrics(self):
        with tempfile.TemporaryDirectory(prefix="p0-stage-test-") as tmp:
            root = Path(tmp).resolve()
            # Pin only this disposable test tree, never the operator's SDK config.
            sdk = subprocess.check_output(["dotnet", "--version"], cwd=REPO, text=True).strip()
            (root / "global.json").write_text(json.dumps({"sdk": {"version": sdk, "rollForward": "disable"}}))
            env = dict(os.environ, TMPDIR=str(root), CALOR_TELEMETRY_OPTOUT="1")
            outputs = []
            for mode in ("off", "staged"):
                output = root / mode
                command = ["bash", str(BENCH / "run-pair.sh"), "--pair",
                           str(BENCH / "pairs/N1-001-string-utils"), "--arm", "calor",
                           "--syntax", "0.30", "--null-agent", "--out", str(output)]
                if mode == "off":
                    command.append("--no-isolation")
                run = subprocess.run(command, env=env, capture_output=True, text=True, timeout=240)
                self.assertEqual(run.returncode, 0, run.stderr + run.stdout)
                folder = output / "N1-001-string-utils/calor/run-1"
                result = json.loads((folder / "result.json").read_text())
                journal = [json.loads(line) for line in (folder / "journal.jsonl").read_text().splitlines()]
                self.assertFalse(result["invalid"], (result, (folder / "isolation.json").read_text()))
                self.assertTrue(result["taskSuccess"])
                self.assertTrue(result["finalBuild"]["ok"])
                self.assertEqual(result["compilerHash"], result["productCompilerHash"])
                outputs.append((result, journal))
            off, staged = outputs
            for key in ("iterations", "iterationsToGreen", "heldoutPassed", "escapedBugs"):
                self.assertEqual(off[0][key], staged[0][key], key)
            for key in ("heldout_pass", "heldout_fail", "edited", "iteration"):
                self.assertEqual([x[key] for x in off[1]], [x[key] for x in staged[1]], key)
            record = staged[0]["isolation"]
            self.assertEqual(record["pathScrub"]["hits"], [])
            self.assertEqual(record["stagedProduct"]["commit"],
                             subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip())
            self.assertIn("Sdk/Sdk.targets", record["stagedProduct"]["files"])
            self.assertIn("tasks/net10.0/Microsoft.CodeAnalysis.CSharp.dll", record["stagedProduct"]["files"])
            self.assertIn("tasks/net10.0/libz3.dylib" if os.uname().sysname == "Darwin"
                          else "tasks/net10.0/libz3.so", record["stagedProduct"]["files"])


if __name__ == "__main__":
    unittest.main()
