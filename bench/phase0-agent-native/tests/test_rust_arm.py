#!/usr/bin/env python3
"""The rust arm type for the #1830 tasks (#1828).

No Rust toolchain needed (runs in CI):
  * the arm type validates; the task manifests list it with parity counts
    within 30% of C#; every rust-toolchain.toml pins the same version; the
    crates have no dependencies and a committed Cargo.lock;
  * isolation checks run a toolchain proxy by the name found on PATH;
  * with cargo absent from PATH, run-pair.sh --arm rust exits 3 before it
    creates a run directory;
  * with a stub cargo and a stub agent, cargo check, clippy, build, test and
    run are each journaled once after an edit, and the journal validates.

Needs the pinned toolchain (skipped otherwise):
  * the oracle grades the Rust reference 20/20 and 17/17, and the starters
    fail every case.

Run:  python3 -m unittest discover -s bench/phase0-agent-native/tests
"""
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
BENCH = HERE.parent
REPO = BENCH.parents[1]
RUN_PAIR = BENCH / "run-pair.sh"
ORACLE = BENCH / "oracle" / "oracle.py"
TYPE_DIR = BENCH / "active-syntax" / "arms" / "rust"
TASKS = BENCH / "tasks" / "neutral-oracle"
TASK_IDS = ("OR-001-csv-row", "OR-002-kv-journal")
TOOLS = all(shutil.which(t) for t in ("bash", "jq", "shasum"))

sys.path.insert(0, str(HERE))
from schema_subset import validate  # noqa: E402

spec = importlib.util.spec_from_file_location("arm_definitions", BENCH / "arm-definitions.py")
arms = importlib.util.module_from_spec(spec)
spec.loader.exec_module(arms)
spec = importlib.util.spec_from_file_location("agent_drivers", BENCH / "agent-drivers.py")
drivers = importlib.util.module_from_spec(spec)
spec.loader.exec_module(drivers)


def pin(path):
    return re.search(r'(?m)^channel\s*=\s*"([^"]+)"', path.read_text(encoding="utf-8")).group(1)


PIN = pin(TASKS / TASK_IDS[0] / "rust" / "rust-toolchain.toml")


def toolchain_matches():
    if not shutil.which("cargo"):
        return False
    run = subprocess.run(["rustc", "--version"], cwd=TASKS / TASK_IDS[0] / "rust",
                         capture_output=True, text=True)
    return run.returncode == 0 and run.stdout.startswith("rustc %s " % PIN)


class DefinitionTests(unittest.TestCase):
    def test_arm_type_validates_and_loads(self):
        doc = json.loads((TYPE_DIR / "arm-type.json").read_text(encoding="utf-8"))
        schema = json.loads((BENCH / "arm-type.schema.json").read_text(encoding="utf-8"))
        self.assertEqual(validate(doc, schema), [])
        loaded = arms.load_arm_type("rust")
        self.assertEqual(loaded["toolchain"], "command")
        self.assertEqual(doc["shim"]["count"],
                         {"build": ["build", "check", "clippy"], "test": ["test"], "run": ["run"]})
        self.assertEqual(doc["build"]["command"], ["cargo", "build", "--offline"])
        self.assertEqual((doc["sourceGlobs"], doc["excludeDirs"]), (["*.rs"], ["target"]))
        self.assertEqual(set(doc["graders"]), {"process-oracle"})
        # Isolation admits narrow fixed trees only.
        paths = [t["path"] for t in doc["isolation"]["readTrees"] if "path" in t]
        self.assertEqual(paths, ["/private/etc/ssl", "/private/var/select"])
        # The staged launcher refers to nothing in the checkout.
        self.assertNotIn("phase0-agent-native", (TYPE_DIR / "cargo").read_text(encoding="utf-8"))

    def test_manifests_list_rust_with_parity_within_30_percent(self):
        schema = json.loads((BENCH / "task-spec-schema-v2.json").read_text(encoding="utf-8"))
        for task in TASK_IDS:
            with self.subTest(task=task):
                manifest = json.loads((TASKS / task / "pair.json").read_text(encoding="utf-8"))
                self.assertEqual(validate(manifest, schema), [])
                self.assertEqual(manifest["arms"]["rust"], {"fixture": "rust"})
                counts = manifest["parity"]["counts"]
                for field in ("declCount", "complexity"):
                    ratio = counts["rust"][field] / counts["csharp"][field]
                    self.assertLessEqual(abs(ratio - 1), 0.30, (field, counts))
                self.assertIn("| rust |", (TASKS / task / "spec.md").read_text(encoding="utf-8"))

    def test_crates_pin_one_toolchain_and_build_offline(self):
        toolchains = sorted(TASKS.rglob("rust-toolchain.toml"))
        self.assertEqual(len(toolchains), 6)  # starter, reference and adapter per task
        self.assertEqual({pin(p) for p in toolchains}, {PIN})
        self.assertRegex(PIN, r"^\d+\.\d+\.\d+$")
        for task in TASK_IDS:
            for crate in ("rust", "reference/rust"):
                with self.subTest(task=task, crate=crate):
                    root = TASKS / task / crate
                    manifest = (root / "Cargo.toml").read_text(encoding="utf-8")
                    self.assertTrue(manifest.rstrip().endswith("[dependencies]"))
                    lock = (root / "Cargo.lock").read_text(encoding="utf-8")
                    self.assertEqual(lock.count("[[package]]"), 1)
                    self.assertFalse((root / "target").exists())


class IsolationResolutionTests(unittest.TestCase):
    def test_checks_run_the_proxy_by_its_path_name(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            real = root / "multiplexer"
            real.write_text("#!/bin/sh\necho \"$(basename \"$0\") 1.0\"\n")
            real.chmod(0o755)
            bin_dir = root / "bin"
            bin_dir.mkdir()
            for name in ("cargo", "rustc"):
                (bin_dir / name).symlink_to(real)
            types = root / "types"
            shutil.copytree(TYPE_DIR, types / "rust")
            doc = json.loads((types / "rust" / "arm-type.json").read_text())
            doc["isolation"]["readTrees"] = [{"path": str(root)}]
            (types / "rust" / "arm-type.json").write_text(json.dumps(doc))
            old = os.environ["PATH"]
            os.environ["PATH"] = str(bin_dir) + os.pathsep + old
            try:
                resolved = arms.resolve_isolation("rust", types)
            finally:
                os.environ["PATH"] = old
            self.assertEqual([c[0] for c in resolved["checks"]], [str(bin_dir / "cargo"), str(bin_dir / "rustc")])
            self.assertIn(str(real), resolved["executables"])
            self.assertIn(str(bin_dir / "cargo"), resolved["executables"])
            self.assertEqual(resolved["trees"], [str(root)])


class LauncherRecursionTests(unittest.TestCase):
    """The launcher never reaches itself or a shim again: it fails closed (#1828)."""

    def launch(self, path, home):
        env = {k: v for k, v in os.environ.items() if k not in ("CARGO_HOME", "RUST_ARM_CARGO_LAUNCHER")}
        env.update(PATH=path, HOME=str(home))
        return subprocess.run([str(TYPE_DIR / "cargo"), "--version"], capture_output=True, text=True,
                              timeout=30, env=env)

    def test_a_path_entry_that_is_the_launcher_itself_fails_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            loop = root / "loop"
            loop.mkdir()
            (loop / "cargo").symlink_to(TYPE_DIR / "cargo")
            run = self.launch(os.pathsep.join([str(loop), str(TYPE_DIR), "/usr/bin", "/bin"]), root)
            self.assertEqual(run.returncode, 127, run.stderr)
            self.assertIn("no real Rust toolchain", run.stderr)

    def test_a_wrapper_that_calls_cargo_again_stops_at_one_level(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            wrapper = root / "wrap"
            wrapper.mkdir()
            # An unmarked wrapper named cargo that re-enters PATH lookup.
            (wrapper / "cargo").write_text("#!/bin/sh\nexec %s \"$@\"\n" % (TYPE_DIR / "cargo"))
            (wrapper / "cargo").chmod(0o755)
            run = self.launch(os.pathsep.join([str(wrapper), "/usr/bin", "/bin"]), root)
            self.assertEqual(run.returncode, 126, run.stderr)
            self.assertIn("refusing to run nested", run.stderr)

    def test_generated_shims_are_skipped(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for marker in ("CALOR_P0_SHIM_OFF", "benchmark observation failed"):
                shim = root / marker.split()[0]
                shim.mkdir()
                (shim / "cargo").write_text("#!/bin/sh\n# %s\nexit 99\n" % marker)
                (shim / "cargo").chmod(0o755)
            real = root / "home" / ".cargo" / "bin"
            real.mkdir(parents=True)
            (real / "cargo").write_text("#!/bin/sh\necho real-cargo\n")
            (real / "cargo").chmod(0o755)
            run = self.launch(os.pathsep.join([str(root / "CALOR_P0_SHIM_OFF"), str(root / "benchmark"),
                                               "/usr/bin", "/bin"]), root / "home")
            self.assertEqual((run.returncode, run.stdout.strip()), (0, "real-cargo"), run.stderr)


STUB_AGENT = r'''#!PYTHON
import json, os, shutil, subprocess, sys
args = sys.argv[1:]
if args[:1] in (["--version"], ["-V"]):
    print("2.1.326 (Claude Code)"); sys.exit(0)
shutil.copytree(os.environ["STUB_REFERENCE"], ".", dirs_exist_ok=True)
for command in os.environ["STUB_COMMANDS"].split(";;"):
    subprocess.run(command, shell=True, check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
print(json.dumps({"type": "result", "subtype": "success", "num_turns": 1, "total_cost_usd": 0.0,
                  "usage": {"input_tokens": 1, "output_tokens": 1}}))
'''

STUB_CARGO = '''#!/bin/sh
# Stub toolchain: reports the pinned version and succeeds for every subcommand.
case "$1" in
  --version) echo "$(basename "$0") PIN (stub)" ;;
esac
exit 0
'''


@unittest.skipUnless(TOOLS, "bash, jq and shasum are required")
class RunPairTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="p0-rust-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        # Only the tools run-pair.sh needs; no cargo, rustc or dotnet.
        self.bin = self.root / "bin"
        self.bin.mkdir()
        for tool in ("bash", "jq", "shasum", "git", "perl"):
            found = shutil.which(tool)
            if found:
                (self.bin / tool).symlink_to(found)
        (self.bin / "python3").symlink_to(sys.executable)
        self.base_path = os.pathsep.join([str(self.bin), "/usr/bin", "/bin"])

    def env(self, **extra):
        env = {k: v for k, v in os.environ.items() if k not in drivers.__dict__.get("API_KEYS", ())}
        env.update(TMPDIR=str(self.root), PATH=self.base_path, HOME=str(self.root))
        env.pop("CARGO_HOME", None)
        env.pop("RUSTUP_HOME", None)
        env.update(extra)
        return env

    def run_pair(self, *args, env):
        return subprocess.run(["bash", str(RUN_PAIR), *map(str, args)], capture_output=True, text=True,
                              timeout=600, env=env, cwd=self.root)

    def test_missing_cargo_exits_3_before_any_run_directory(self):
        self.assertIsNone(shutil.which("cargo", path=self.base_path), "the test PATH must not hold cargo")
        out = self.root / "out"
        run = self.run_pair("--pair", TASKS / TASK_IDS[0], "--arm", "rust", "--null-agent",
                            "--no-isolation", "--out", out, env=self.env())
        self.assertEqual(run.returncode, 3, run.stdout + run.stderr)
        self.assertIn("cargo is not on PATH", run.stderr)
        self.assertFalse((out / TASK_IDS[0] / "rust" / "run-1").exists())

    def test_cargo_subcommands_are_journaled_once_each_after_an_edit(self):
        stubs = self.root / "stubs"
        stubs.mkdir()
        for name in ("cargo", "rustc"):
            (stubs / name).write_text(STUB_CARGO.replace("PIN", PIN))
            (stubs / name).chmod(0o755)
        (stubs / "claude").write_text(STUB_AGENT.replace("PYTHON", sys.executable, 1))
        (stubs / "claude").chmod(0o755)
        task = TASKS / TASK_IDS[0]
        out = self.root / "out"
        env = self.env(PATH=str(stubs) + os.pathsep + self.base_path,
                       STUB_REFERENCE=str(task / "reference" / "rust"),
                       STUB_COMMANDS=";;".join("cargo %s --offline" % c
                                               for c in ("check", "clippy", "build", "test", "run")),
                       CALOR_P0_TIMEOUT_OVERRIDE="120",
                       **{drivers.DRIVERS["claude"]["modelEnv"]: "pinned-model"})
        run = self.run_pair("--pair", task, "--arm", "rust", "--no-isolation", "--out", out, env=env)
        self.assertEqual(run.returncode, 0, run.stdout[-3000:] + run.stderr[-3000:])
        run_dir = out / task.name / "rust" / "run-1"
        journal = [json.loads(line) for line in (run_dir / "journal.jsonl").read_text().splitlines()]
        self.assertEqual([(r["cmd"], r["edited"]) for r in journal],
                         [("build", True), ("build", False), ("build", False), ("test", False), ("run", False)])
        check = subprocess.run(["bash", str(BENCH / "validate-telemetry.sh"), str(run_dir / "journal.jsonl")],
                               capture_output=True, text=True)
        self.assertEqual(check.returncode, 0, check.stdout + check.stderr)
        result = json.loads((run_dir / "result.json").read_text())
        self.assertEqual(result["preflight"]["pin"], PIN)
        self.assertEqual(result["heldoutRunner"], "process-oracle")


@unittest.skipUnless(toolchain_matches(), "the pinned Rust toolchain is required")
class ToolchainOracleTests(unittest.TestCase):
    def test_reference_passes_and_starter_fails(self):
        for task, total in zip(TASK_IDS, (20, 17)):
            for crate, passed in (("reference/rust", total), ("rust", 0)):
                with self.subTest(task=task, crate=crate), tempfile.TemporaryDirectory() as tmp:
                    src = Path(tmp) / "src"
                    shutil.copytree(TASKS / task / crate, src)
                    build = subprocess.run(["cargo", "build", "--offline", "--quiet"], cwd=src,
                                           capture_output=True, text=True, env=dict(os.environ, CARGO_NET_OFFLINE="true"))
                    self.assertEqual(build.returncode, 0, build.stderr)
                    out = Path(tmp) / "r.json"
                    r = subprocess.run([sys.executable, str(ORACLE), "grade", "--task", str(TASKS / task), "--arm",
                                        "rust", "--src", str(src), "--work", str(Path(tmp) / "work"), "--out", str(out)],
                                       capture_output=True, text=True)
                    self.assertEqual(r.returncode, 0, r.stderr)
                    result = json.loads(out.read_text())
                    self.assertEqual((result["total"], result["passed"]), (total, passed))


if __name__ == "__main__":
    unittest.main()
