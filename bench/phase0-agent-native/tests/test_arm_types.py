"""Arm types (#1827): declared toolchains, product-free.

The toy arm type under fixtures/arm-types/ is not .NET: its shim, build command and
grader are python3, so these tests need only bash, python3, jq and shasum and run in
the calor-first-guard CI job, which builds no compiler.
"""
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from schema_subset import validate  # noqa: E402

BENCH = Path(__file__).resolve().parents[1]
RUN_PAIR = BENCH / "run-pair.sh"
TYPES = BENCH / "tests/fixtures/arm-types"
TOY_PAIR = BENCH / "tests/fixtures/arm-type-pairs/T1-001-toy-clamp"
spec = importlib.util.spec_from_file_location("arm_definitions", BENCH / "arm-definitions.py")
arms = importlib.util.module_from_spec(spec)
spec.loader.exec_module(arms)
TOOLS = all(shutil.which(t) for t in ("bash", "jq", "shasum"))


def run_pair(*args, env=None):
    return subprocess.run(["bash", str(RUN_PAIR), *map(str, args)], capture_output=True, text=True,
                          timeout=300, env=env)


class DefinitionTests(unittest.TestCase):
    def test_every_arm_type_and_the_fixture_manifest_validate_against_the_schemas(self):
        type_schema = json.loads((BENCH / "arm-type.schema.json").read_text())
        manifest_schema = json.loads((BENCH / "task-spec-schema-v2.json").read_text())
        files = sorted((BENCH / "active-syntax/arms").glob("*/arm-type.json")) + sorted(TYPES.glob("*/arm-type.json"))
        self.assertEqual({p.parent.name for p in files}, {"calor", "csharp", "rust", "toy"})
        for path in files:
            with self.subTest(path=path.parent.name):
                self.assertEqual(validate(json.loads(path.read_text()), type_schema), [])
                arms.load_arm_type(path.parent.name, path.parents[1])
        manifest = json.loads((TOY_PAIR / "pair.json").read_text())
        self.assertEqual(validate(manifest, manifest_schema), [])
        self.assertLessEqual(set(manifest["arms"]), set(arms.arm_type_names(TYPES)))
        self.assertEqual(set(manifest["parity"]["counts"]), set(manifest["arms"]))
        bad = dict(manifest, parity={"counts": {"toy": {"declCount": 0, "complexity": 1}}})
        self.assertTrue(validate(bad, manifest_schema))
        self.assertTrue(validate(dict(json.loads(files[0].read_text()), toolchain="jvm"), type_schema))

    def test_types_resolve_from_the_selected_root_first_then_the_default(self):
        self.assertEqual(arms.arm_type_names(), ["calor", "csharp", "rust"])
        self.assertEqual(arms.arm_type_names(TYPES), ["calor", "csharp", "rust", "toy"])
        self.assertEqual(Path(arms.load_arm_type("toy", TYPES)["definitionDir"]), (TYPES / "toy").resolve())
        with self.assertRaisesRegex(ValueError, "no arm type definition for 'toy'"):
            arms.load_arm_type("toy")

    def test_invalid_arm_types_are_refused(self):
        good = json.loads((TYPES / "toy/arm-type.json").read_text())
        cases = {
            "calor-on-command": ({"calorProduct": True}, "calorProduct"),
            "xunit-on-command": ({"grader": {"kind": "xunit-heldout"}}, "xunit-heldout"),
            "build-not-shim": ({"build": {"command": ["make"], "prompt": "make"}}, "shim tool"),
            "placeholder": ({"preflight": {"kind": "command", "command": ["x", "{home}"]}}, "placeholder"),
            "journal": ({"shim": dict(good["shim"], count={"lint": ["lint"]})}, "journal commands"),
            "escape": ({"starter": "../other"}, "relative directory"),
        }
        for name, (fields, message) in cases.items():
            with self.subTest(name=name), tempfile.TemporaryDirectory() as tmp:
                base = Path(tmp) / name
                shutil.copytree(TYPES / "toy", base)
                (base / "arm-type.json").write_text(json.dumps(dict(good, name=name, **fields)))
                with self.assertRaisesRegex(ValueError, message):
                    arms.load_arm_type(name, tmp)

    def test_definitions_name_an_arm_type_as_their_language(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp) / "toy-alt"
            base.mkdir()
            (base / "arm.json").write_text(json.dumps(
                {"key": "toy-alt", "label": "toy-alt", "language": "toy", "fixtures": "pair"}))
            shutil.copytree(TYPES / "toy", Path(tmp) / "toy")
            resolved = arms.resolve(TOY_PAIR, "toy-alt", tmp)
            self.assertEqual(resolved["referenceRel"], "reference/toy")
            (base / "arm.json").write_text(json.dumps(
                {"key": "toy-alt", "label": "toy-alt", "language": "cobol", "fixtures": "pair"}))
            with self.assertRaisesRegex(ValueError, "language must name an arm type"):
                arms.load_definition("toy-alt", tmp)


@unittest.skipUnless(TOOLS, "bash, jq and shasum are required")
class RunnerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="p0-arm-type-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        guard = self.root / "guard"
        guard.mkdir()
        self.marker = self.root / "provider-called"
        for client in ("claude", "dotnet"):
            (guard / client).write_text("#!/bin/sh\nprintf %s >> '%s'\nexit 99\n" % (client, self.marker))
            (guard / client).chmod(0o755)
        self.env = dict(os.environ, TMPDIR=str(self.root),
                        PATH=str(guard) + os.pathsep + os.environ["PATH"])

    def test_toy_arm_type_null_run_needs_no_dotnet_and_validates(self):
        out = self.root / "toy-null"
        run = run_pair("--pair", TOY_PAIR, "--arm", "toy", "--arm-definitions", TYPES,
                       "--null-agent", "--no-isolation", "--out", out, env=self.env)
        self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
        self.assertFalse(self.marker.exists(), "an agent or dotnet was invoked")
        run_dir = out / TOY_PAIR.name / "toy" / "run-1"
        result = json.loads((run_dir / "result.json").read_text())
        grader_log = run_dir / ".grader.log"
        self.assertTrue(result["taskSuccess"], (result, grader_log.read_text() if grader_log.exists() else None))
        self.assertEqual((result["heldoutPassed"], result["escapedBugs"]), (4, 0))
        self.assertEqual(result["heldoutFinal"]["source"], "grader")
        self.assertIsNone(result["sdkVersion"])
        self.assertEqual(result["reference"], "reference/toy")
        journal = [json.loads(line) for line in (run_dir / "journal.jsonl").read_text().splitlines()]
        self.assertEqual([(r["cmd"], r["edited"], r["heldout_fail"]) for r in journal],
                         [("build", False, 3), ("build", True, 0)])
        check = subprocess.run(["bash", str(BENCH / "validate-telemetry.sh"), str(run_dir / "journal.jsonl")],
                               capture_output=True, text=True)
        self.assertEqual(check.returncode, 0, check.stdout + check.stderr)
        self.assertEqual(sorted(p.name for p in (run_dir / "final-src").iterdir()), ["calc.py"])
        self.assertIn("toyc build", (run_dir / "prompt.txt").read_text())

    def test_unknown_arm_type_exits_2_naming_the_definitions_directory(self):
        run = run_pair("--pair", TOY_PAIR, "--arm", "cobol", "--null-agent", "--no-isolation",
                       "--out", self.root / "x", env=self.env)
        self.assertEqual(run.returncode, 2, run.stderr)
        self.assertIn(str(BENCH / "active-syntax/arms"), run.stderr)
        self.assertNotIn("--arm must be calor|csharp", RUN_PAIR.read_text())

    def test_command_toolchain_without_isolation_spec_cannot_run_isolated(self):
        with tempfile.TemporaryDirectory() as tmp:
            types = Path(tmp) / "types"
            shutil.copytree(TYPES, types)
            doc = json.loads((types / "toy/arm-type.json").read_text())
            del doc["isolation"]
            (types / "toy/arm-type.json").write_text(json.dumps(doc))
            run = run_pair("--pair", TOY_PAIR, "--arm", "toy", "--arm-definitions", types,
                           "--null-agent", "--out", self.root / "iso", env=self.env)
            self.assertEqual(run.returncode, 3, run.stderr)
            self.assertIn("declares no isolation", run.stderr)

    @unittest.skipUnless(sys.platform == "darwin" and Path("/usr/bin/sandbox-exec").is_file(), "macOS Seatbelt")
    def test_toy_arm_type_runs_inside_the_seatbelt_boundary(self):
        out = self.root / "toy-isolated-null"
        run = run_pair("--pair", TOY_PAIR, "--arm", "toy", "--arm-definitions", TYPES,
                       "--null-agent", "--out", out, env=self.env)
        self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
        self.assertFalse(self.marker.exists(), "an agent or dotnet was invoked")
        run_dir = out / TOY_PAIR.name / "toy/run-1"
        result = json.loads((run_dir / "result.json").read_text())
        self.assertEqual((result["taskSuccess"], result["isolation"]["mode"]), (True, "seatbelt"))
        checks = {c["name"]: c["ok"] for c in result["isolation"]["canary"]["checks"]}
        self.assertTrue(all(checks.values()), checks)
        self.assertIn("heldout", checks)
        self.assertNotIn("sdk-selection", checks)
        self.assertTrue(json.loads((run_dir / "isolation-toolchain-canary.json").read_text())["ok"])
        journal = [json.loads(line) for line in (run_dir / "journal.jsonl").read_text().splitlines()]
        self.assertEqual([(r["cmd"], r["edited"]) for r in journal], [("build", False), ("build", True)])
        self.assertEqual(result["isolation"]["stagedProduct"]["armType"], "toy")

    def test_canary_probes_the_hidden_suite_a_command_grader_keeps_in_the_pair(self):
        spec = importlib.util.spec_from_file_location("arm_isolation", BENCH / "arm-isolation.py")
        isolation = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(isolation)
        out, pair = self.root / "out", self.root / "pair"
        (out / "heldout").mkdir(parents=True)
        (pair / "tests").mkdir(parents=True)
        (pair / "tests/cases.json").write_text("[]")
        self.assertEqual(isolation.hidden_suite(out, pair), pair / "tests/cases.json")
        (pair / "vectors.json").write_text("[]")
        self.assertEqual(isolation.hidden_suite(out, pair), pair / "vectors.json")
        (out / "heldout/HeldOut.cs").write_text("class T {}")
        self.assertEqual(isolation.hidden_suite(out, pair), out / "heldout/HeldOut.cs")

    def test_pair_config_takes_arm_choices_from_the_definitions(self):
        helper = [sys.executable, str(BENCH / "harness-capture.py"), "pair-config", str(TOY_PAIR / "pair.json")]
        admitted = subprocess.run(helper + ["toy", "--arm", "toy", "--definitions", str(TYPES)],
                                  capture_output=True, text=True)
        self.assertEqual(admitted.returncode, 0, admitted.stderr)
        self.assertEqual(json.loads(admitted.stdout)["reference"], "reference/toy")
        unknown = subprocess.run(helper + ["toy", "--arm", "toy"], capture_output=True, text=True)
        self.assertEqual(unknown.returncode, 2)
        undeclared = subprocess.run(helper + ["mystery"], capture_output=True, text=True)
        self.assertNotEqual(undeclared.returncode, 0)
        self.assertIn("names no arm type", json.loads(undeclared.stdout)["reason"])


def _sdk():
    try:
        return subprocess.run(["dotnet", "--version"], cwd=BENCH, capture_output=True, text=True,
                              timeout=60).returncode == 0
    except (OSError, subprocess.SubprocessError):
        return False


STUB_ORACLE = """import argparse, json, sys
from pathlib import Path
p = argparse.ArgumentParser(); p.add_argument("cmd")
for name in ("--task", "--arm", "--src", "--work", "--out"):
    p.add_argument(name)
a = p.parse_args()
if a.cmd == "count":
    print(3); sys.exit(0)
built = (Path(a.src) / "bin/Debug/net10.0/Src.dll").is_file()
Path(a.out).write_text(json.dumps({"schema": "oracle-result/1", "total": 3, "passed": 3 if built else 0,
    "failed": 0 if built else 3, "failedCases": [] if built else ["c1", "c2", "c3"]}))
"""


class GraderSelectionTests(unittest.TestCase):
    def test_calor_and_csharp_declare_a_grader_per_runner(self):
        for name in ("calor", "csharp"):
            graders = arms.load_arm_type(name)["graders"]
            self.assertEqual(graders["dotnet-test"], {"kind": "xunit-heldout"})
            self.assertIn("{bench}/oracle/oracle.py", graders["process-oracle"]["command"])
        self.assertEqual(set(arms.load_arm_type("toy", TYPES)["graders"]), {"command"})

    @unittest.skipUnless(TOOLS, "bash, jq and shasum are required")
    def test_a_runner_the_arm_type_cannot_grade_is_refused(self):
        with tempfile.TemporaryDirectory() as tmp:
            pair = Path(tmp) / TOY_PAIR.name
            shutil.copytree(TOY_PAIR, pair)
            manifest = json.loads((pair / "pair.json").read_text())
            manifest["tests"]["runner"] = "process-oracle"
            (pair / "pair.json").write_text(json.dumps(manifest))
            run = run_pair("--pair", pair, "--arm", "toy", "--arm-definitions", TYPES, "--null-agent",
                           "--no-isolation", "--out", Path(tmp) / "out")
            self.assertEqual(run.returncode, 3, run.stderr)
            self.assertIn("no grader for tests.runner process-oracle", run.stderr)

    @unittest.skipUnless(TOOLS and _sdk(), "the pinned .NET SDK is required")
    def test_process_oracle_runner_grades_the_csharp_arm_in_loop_and_at_the_end(self):
        with tempfile.TemporaryDirectory(prefix="p0-oracle-runner-") as tmp:
            root = Path(tmp).resolve()
            shutil.copyfile(BENCH.parents[1] / "global.json", root / "global.json")
            types = root / "types"
            shutil.copytree(BENCH / "active-syntax/arms/csharp", types / "csharp")
            doc = json.loads((types / "csharp/arm-type.json").read_text())
            (types / "csharp/oracle.py").write_text(STUB_ORACLE)
            oracle = doc["graders"]["process-oracle"]
            for field in ("command", "count"):
                oracle[field] = [w.replace("{bench}/oracle", "{typeDir}") for w in oracle[field]]
            (types / "csharp/arm-type.json").write_text(json.dumps(doc))
            pair = root / "N1-001-string-utils"
            shutil.copytree(BENCH / "pairs/N1-001-string-utils", pair)
            manifest = json.loads((pair / "pair.json").read_text())
            manifest["tests"]["runner"] = "process-oracle"
            (pair / "pair.json").write_text(json.dumps(manifest))
            out = root / "out"
            run = run_pair("--pair", pair, "--arm", "csharp", "--arm-definitions", types, "--null-agent",
                           "--no-isolation", "--out", out, env=dict(os.environ, TMPDIR=str(root)))
            self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
            run_dir = out / pair.name / "csharp/run-1"
            result = json.loads((run_dir / "result.json").read_text())
            self.assertEqual((result["taskSuccess"], result["heldoutPassed"], result["heldoutRunner"]),
                             (True, 3, "process-oracle"))
            self.assertEqual(result["heldoutFinal"]["source"], "grader")
            self.assertFalse((run_dir / "heldout/HeldOut.csproj").exists())
            journal = [json.loads(line) for line in (run_dir / "journal.jsonl").read_text().splitlines()]
            self.assertEqual([r["heldout_pass"] for r in journal], [3, 3])


if __name__ == "__main__":
    unittest.main()
