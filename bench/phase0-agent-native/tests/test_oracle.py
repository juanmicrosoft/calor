#!/usr/bin/env python3
"""Language-neutral process-level oracle (#1830).

Runs without .NET (CI job calor-first-guard):
  * the runner against a stub adapter: a pass, a wrong value, an adapter
    error, a crash, a timeout, malformed output, stray stdout, file checks,
    captured values, a failed adapter build, and the CLI exit codes;
  * the vectors and mappings of the two tasks: every test method of the two
    source xUnit suites maps to exactly one case (20 and 17), and the source
    pairs are untouched.

Needs a built product (skipped otherwise, like test_harness_capture.py):
  * the starter-only control: each arm's unmodified starter fails;
  * the wrong-variant control: for one C# variant per task that builds but is
    wrong, the oracle's failed cases equal the xUnit suite's failed tests
    through the mapping.

Run:  python3 -m unittest discover -s bench/phase0-agent-native/tests
"""

import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parent))
from schema_subset import validate  # noqa: E402

HERE = Path(__file__).resolve().parent
BENCH = HERE.parent
REPO = BENCH.parents[1]
ORACLE = BENCH / "oracle" / "oracle.py"
STUB = HERE / "fixtures" / "oracle" / "stub_adapter.py"
TASKS = BENCH / "tasks" / "neutral-oracle"
TASK_SOURCES = {"OR-001-csv-row": ("N1-003-csv-row", 20), "OR-002-kv-journal": ("W3-003-kv-journal", 17)}

RELEASE_CLI = REPO / "src" / "Calor.Compiler" / "bin" / "Release" / "net10.0" / "calor.dll"
RELEASE_TASKS = REPO / "src" / "Calor.Tasks" / "bin" / "Release" / "net10.0" / "Calor.Tasks.dll"
HAVE_DOTNET = shutil.which("dotnet") is not None
HAVE_PRODUCT = HAVE_DOTNET and RELEASE_CLI.is_file() and RELEASE_TASKS.is_file()


def oracle(*args):
    return subprocess.run([sys.executable, str(ORACLE), *args], capture_output=True, text=True)


def S(text):
    return {"s": text}


class StubTask:
    """A task directory whose only arm is the python stub adapter."""

    def __init__(self, root, cases, build=None):
        self.dir = Path(root) / "task"
        adapter = self.dir / "adapters" / "stub"
        adapter.mkdir(parents=True)
        spec = {"run": [sys.executable, str(STUB)]}
        if build is not None:
            spec["build"] = build
        (adapter / "adapter.json").write_text(json.dumps(spec), encoding="utf-8")
        (self.dir / "vectors.json").write_text(json.dumps(
            {"schema": "oracle-vectors/1", "task": "STUB", "cases": cases}), encoding="utf-8")
        self.root = Path(root)

    def grade(self, timeout="2"):
        out = self.root / "result.json"
        r = oracle("grade", "--task", str(self.dir), "--arm", "stub", "--src", str(self.root),
                   "--work", str(self.root / "work"), "--out", str(out), "--case-timeout", timeout)
        if r.returncode != 0:
            raise AssertionError(r.stdout + r.stderr)
        return json.loads(out.read_text(encoding="utf-8"))


class RunnerStubAdapterTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="oracle-test-")

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def grade(self, cases, **kw):
        result = StubTask(self.tmp, cases).grade(**kw)
        return {c["id"]: c for c in result["cases"]}, result

    def test_pass_wrong_error_crash_timeout_malformed(self):
        cases, result = self.grade([
            {"id": "pass", "steps": [{"op": "Echo", "args": [S("a,\"b\"\r\n")], "expect": S("a,\"b\"\r\n")},
                                     {"op": "Echo", "args": [{"l": ["", "x\ny"]}], "expect": {"l": ["", "x\ny"]}},
                                     {"op": "Echo", "args": [{"i": -3}], "expect": {"i": -3}},
                                     {"op": "Echo", "args": [{"b": True}], "expect": {"b": True}},
                                     {"op": "Echo", "args": [{"null": True}], "expect": {"null": True}}]},
            {"id": "wrong", "steps": [{"op": "Wrong", "args": [S("x")], "expect": S("x")}]},
            {"id": "wrong-type", "steps": [{"op": "Echo", "args": [S("1")], "expect": {"i": 1}}]},
            {"id": "raises", "steps": [{"op": "Throw", "expect": {"void": True}}]},
            {"id": "crash", "steps": [{"op": "Crash", "expect": {"void": True}}]},
            {"id": "timeout", "steps": [{"op": "Hang", "expect": {"void": True}}]},
            {"id": "malformed", "steps": [{"op": "Garbage", "expect": {"void": True}}]},
        ])
        self.assertEqual({k: v["status"] for k, v in cases.items()}, {
            "pass": "pass", "wrong": "fail", "wrong-type": "fail", "raises": "fail",
            "crash": "crash", "timeout": "timeout", "malformed": "malformed"})
        self.assertIn('returned {"s": "x!"}, expected {"s": "x"}', cases["wrong"]["detail"])
        self.assertIn("raised: boom", cases["raises"]["detail"])
        self.assertEqual((result["total"], result["passed"], result["failed"]), (7, 1, 6))
        self.assertEqual(result["failedCases"], ["wrong", "wrong-type", "raises", "crash", "timeout", "malformed"])
        self.assertEqual(result["schema"], "oracle-result/1")

    def test_stray_stdout_is_skipped_and_steps_run_in_order(self):
        cases, _ = self.grade([
            {"id": "noise", "steps": [{"op": "Noise", "args": [S("v")], "expect": S("v")},
                                      {"op": "Noise", "args": [S("w")], "expect": S("w")}]},
            {"id": "second-step-wrong", "steps": [{"op": "Echo", "args": [S("a")], "expect": S("a")},
                                                  {"op": "Wrong", "args": [S("b")], "expect": S("b")}]},
        ])
        self.assertEqual(cases["noise"]["status"], "pass")
        self.assertEqual(cases["second-step-wrong"]["status"], "fail")
        self.assertIn("step 2 Wrong", cases["second-step-wrong"]["detail"])

    def test_files_snapshots_and_captures(self):
        cases, _ = self.grade([
            {"id": "content", "steps": [
                {"op": "Write", "args": [S("f.txt"), S("a\r\nb\n")], "expect": {"void": True},
                 "files": [{"path": "f.txt", "content": "a\r\nb\n"}]},
                {"op": "Echo", "args": [S("x")], "files": [{"path": "g.txt", "exists": False}]}]},
            {"id": "content-wrong", "steps": [
                {"op": "Write", "args": [S("f.txt"), S("a")], "files": [{"path": "f.txt", "content": "b"}]}]},
            {"id": "missing-file", "steps": [
                {"op": "Echo", "args": [S("x")], "files": [{"path": "f.txt", "exists": True}]}]},
            {"id": "snapshot", "steps": [
                {"op": "Write", "args": [S("f"), S("1")], "files": [{"path": "f", "snapshot": "one"}]},
                {"op": "Write", "args": [S("f"), S("2")], "files": [{"path": "f", "equalsSnapshot": "one"}]}]},
            {"id": "capture", "steps": [
                {"op": "Concat", "args": [S("a"), S("b")], "capture": "ab"},
                {"op": "Concat", "args": [{"var": "ab"}, S("c")], "expect": S("abc")}]},
            {"id": "fresh-dir", "steps": [
                {"op": "Echo", "args": [S("x")], "files": [{"path": "f.txt", "exists": False}]}]},
        ])
        self.assertEqual({k: v["status"] for k, v in cases.items()}, {
            "content": "pass", "content-wrong": "fail", "missing-file": "fail",
            "snapshot": "fail", "capture": "pass", "fresh-dir": "pass"})
        self.assertIn("differs from snapshot one", cases["snapshot"]["detail"])

    def test_failed_adapter_build_fails_every_case(self):
        task = StubTask(self.tmp, [{"id": "a", "steps": [{"op": "Echo", "args": [S("x")], "expect": S("x")}]},
                                   {"id": "b", "steps": [{"op": "Echo", "args": [S("y")], "expect": S("y")}]}],
                        build=[sys.executable, "-c", "import sys; sys.exit(1)"])
        result = task.grade()
        self.assertFalse(result["adapterBuild"]["ok"])
        self.assertEqual(result["failedCases"], ["a", "b"])

    def test_cli_count_and_invalid_tasks(self):
        task = StubTask(self.tmp, [{"id": "a", "steps": [{"op": "Echo", "args": [S("x")]}]}])
        r = oracle("count", "--task", str(task.dir))
        self.assertEqual((r.returncode, r.stdout.strip()), (0, "1"))
        bad = {
            "duplicate id": [{"id": "a", "steps": [{"op": "E"}]}, {"id": "a", "steps": [{"op": "E"}]}],
            "no steps": [{"id": "a", "steps": []}],
            "bad value": [{"id": "a", "steps": [{"op": "E", "args": [{"s": 1}]}]}],
            "unknown var": [{"id": "a", "steps": [{"op": "E", "args": [{"var": "x"}]}]}],
            "escaping path": [{"id": "a", "steps": [{"op": "E", "files": [{"path": "../x", "exists": True}]}]}],
            "late snapshot": [{"id": "a", "steps": [{"op": "E", "files": [{"path": "x", "equalsSnapshot": "s"}]}]}],
        }
        for label, cases in bad.items():
            with self.subTest(case=label):
                (task.dir / "vectors.json").write_text(json.dumps(
                    {"schema": "oracle-vectors/1", "cases": cases}), encoding="utf-8")
                r = oracle("grade", "--task", str(task.dir), "--arm", "stub", "--src", self.tmp,
                           "--work", os.path.join(self.tmp, "w"), "--out", os.path.join(self.tmp, "r.json"))
                self.assertEqual(r.returncode, 3, r.stderr)
        r = oracle("count", "--task", str(task.dir.parent / "missing"))
        self.assertEqual(r.returncode, 3)


def fact_methods(test_file):
    text = test_file.read_text(encoding="utf-8")
    cls = re.search(r"public sealed class (\w+)", text).group(1)
    methods = re.findall(r"\[Fact\]\s*public void (\w+)\(", text)
    return cls, methods


class TaskVectorsTests(unittest.TestCase):
    def test_every_source_test_method_maps_to_one_case(self):
        self.assertEqual(sorted(p.name for p in TASKS.iterdir() if p.is_dir()), sorted(TASK_SOURCES))
        for task, (pair, expected) in TASK_SOURCES.items():
            with self.subTest(task=task):
                r = oracle("validate", "--task", str(TASKS / task))
                self.assertEqual((r.returncode, r.stdout.strip()), (0, str(expected)), r.stderr)
                mapping = json.loads((TASKS / task / "mapping.json").read_text(encoding="utf-8"))
                source = REPO / mapping["source"]
                self.assertEqual(source.parent, BENCH / "pairs" / pair / "tests")
                cls, methods = fact_methods(source)
                self.assertEqual(len(methods), expected)
                self.assertEqual(mapping["class"], cls)
                self.assertEqual(sorted(mapping["tests"]), sorted(cls + "." + m for m in methods))

    def test_manifests_are_version_2_and_select_the_process_oracle(self):
        schema = json.loads((BENCH / "task-spec-schema-v2.json").read_text(encoding="utf-8"))
        for task in TASK_SOURCES:
            with self.subTest(task=task):
                manifest = json.loads((TASKS / task / "pair.json").read_text(encoding="utf-8"))
                self.assertEqual(validate(manifest, schema), [])
                self.assertEqual(manifest["id"], task)
                self.assertEqual(manifest["tests"]["runner"], "process-oracle")
                self.assertEqual(set(manifest["arms"]), set(manifest["parity"]["counts"]))
                self.assertEqual(manifest["arms"]["calor"]["activeSyntaxSource"], "pair")

    def test_tasks_have_both_dotnet_arms_and_the_calor_sources_come_from_the_mirror(self):
        mirror = REPO / "tests" / "TestData" / "ActiveSyntax" / "bench" / "phase0-agent-native" / "pairs"
        for task, (pair, _) in TASK_SOURCES.items():
            with self.subTest(task=task):
                root = TASKS / task
                for arm in ("csharp", "calor"):
                    self.assertTrue((root / "adapters" / arm / "adapter.json").is_file())
                    self.assertTrue(any((root / arm).iterdir()))
                    self.assertTrue(any((root / "reference" / arm).iterdir()))
                for sub in ("calor", "reference/calor"):
                    for f in (root / sub).iterdir():
                        self.assertEqual(f.read_bytes(), (mirror / pair / sub / f.name).read_bytes())
                for sub in ("csharp", "reference/csharp"):
                    for f in (root / sub).iterdir():
                        self.assertEqual(f.read_bytes(), (BENCH / "pairs" / pair / sub / f.name).read_bytes())
                # Adapters hold no expected value: no vector string literal appears in them.
                vectors = json.loads((root / "vectors.json").read_text(encoding="utf-8"))
                expected = {s["expect"]["s"] for c in vectors["cases"] for s in c["steps"]
                            if "s" in s.get("expect", {}) and len(s["expect"]["s"]) > 2}
                for arm in ("csharp", "calor"):
                    text = (root / "adapters" / arm / "Adapter.cs").read_text(encoding="utf-8")
                    self.assertFalse([e for e in expected if json.dumps(e) in text])


SRC_CSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
"""

HELDOUT_CSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.1" />
    <PackageReference Include="xunit" Version="2.9.2" />
    <PackageReference Include="xunit.runner.visualstudio" Version="2.8.2" />
  </ItemGroup>
  <ItemGroup>
    <Reference Include="Src"><HintPath>{src}/bin/Debug/net10.0/Src.dll</HintPath></Reference>
  </ItemGroup>
</Project>
"""

DOTNET = ["-nodeReuse:false", "-p:UseSharedCompilation=false"]


@unittest.skipUnless(HAVE_PRODUCT, "needs dotnet and a Release compiler + Calor.Tasks build")
class ProductControlTests(unittest.TestCase):
    """Local only; the pull request pastes this output."""

    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="oracle-controls-"))

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def workspace(self, name, sources, arm):
        src = self.tmp / name / "src"
        shutil.copytree(sources, src)
        if arm == "calor":
            template = (BENCH / "templates" / "calor-arm" / "CalorArm.csproj.template").read_text(encoding="utf-8")
            project = template.replace("__REPO_ROOT__", str(REPO)).replace("__CALOR_PERMISSIVE_EFFECTS__", "false")
        else:
            project = SRC_CSPROJ
        (src / "Src.csproj").write_text(project, encoding="utf-8")
        build = subprocess.run(["dotnet", "build", "Src.csproj", "--nologo", "-v", "q", *DOTNET],
                               cwd=src, capture_output=True, text=True)
        return src, build.returncode == 0

    def grade(self, task, arm, src):
        out = src.parent / "oracle.json"
        r = oracle("grade", "--task", str(TASKS / task), "--arm", arm, "--src", str(src),
                   "--work", str(src.parent / "heldout"), "--out", str(out))
        self.assertEqual(r.returncode, 0, r.stderr)
        return json.loads(out.read_text(encoding="utf-8"))

    def xunit_failures(self, pair, src, namespace_class):
        heldout = src.parent / "xunit"
        heldout.mkdir()
        for test in (BENCH / "pairs" / pair / "tests").glob("*.cs"):
            shutil.copy(test, heldout)
        shutil.copy(BENCH / "pairs" / pair / "tests" / "shims" / "TestShim.csharp.cs", heldout / "TestShim.cs")
        (heldout / "HeldOut.csproj").write_text(HELDOUT_CSPROJ.format(src=src), encoding="utf-8")
        subprocess.run(["dotnet", "test", "HeldOut.csproj", "--nologo", "-v", "q", "--logger", "trx;LogFileName=r.trx",
                        "--results-directory", str(heldout / "results"), *DOTNET],
                       cwd=heldout, capture_output=True, text=True)
        trx = ET.parse(heldout / "results" / "r.trx").getroot()
        ns = {"t": trx.tag.split("}")[0].strip("{")}
        results = trx.findall(".//t:UnitTestResult", ns)
        self.assertTrue(results)
        return sorted(r.get("testName").split(namespace_class + ".")[-1] for r in results
                      if r.get("outcome") != "Passed")

    def test_reference_passes_and_starter_fails_for_both_arms(self):
        mirror = REPO / "tests" / "TestData" / "ActiveSyntax" / "bench" / "phase0-agent-native" / "pairs"
        for task in TASK_SOURCES:
            for arm in ("csharp", "calor"):
                with self.subTest(task=task, arm=arm):
                    src, built = self.workspace(task + "-" + arm + "-ref", TASKS / task / "reference" / arm, arm)
                    self.assertTrue(built)
                    result = self.grade(task, arm, src)
                    self.assertEqual(result["failedCases"], [], result)
                    src, _ = self.workspace(task + "-" + arm + "-starter", TASKS / task / arm, arm)
                    result = self.grade(task, arm, src)
                    print("\n%s/%s starter: %d of %d cases fail" % (task, arm, result["failed"], result["total"]))
                    self.assertGreater(result["failed"], 0)
        self.assertTrue(mirror.is_dir())

    def test_wrong_variant_fails_the_same_cases_as_the_xunit_suite(self):
        for task, (pair, _) in TASK_SOURCES.items():
            with self.subTest(task=task):
                src, built = self.workspace(task + "-wrong", TASKS / task / "controls" / "csharp-wrong", "csharp")
                self.assertTrue(built)
                mapping = json.loads((TASKS / task / "mapping.json").read_text(encoding="utf-8"))
                xunit = self.xunit_failures(pair, src, mapping["class"])
                through_mapping = sorted(mapping["tests"][mapping["class"] + "." + m] for m in xunit)
                oracle_failed = sorted(self.grade(task, "csharp", src)["failedCases"])
                print("\n%s wrong variant: xUnit failed %s; oracle failed %s" % (task, xunit, oracle_failed))
                self.assertTrue(oracle_failed)
                self.assertEqual(oracle_failed, through_mapping)


if __name__ == "__main__":
    unittest.main()
