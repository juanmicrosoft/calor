#!/usr/bin/env python3
"""Real bounded gen-001..003 entry points; disposable native inputs only."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from threading import Lock

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASKS = {"Identity": "01_generic_function", "Container": "02_generic_class",
         "Repository": "03_type_constraints"}


def source(name):
    if name == "Identity":
        return "module Generic\n  func Identity<T> public (T:value) → T\n    !\n    return value\n"
    if name == "Container":
        return """module Generic Components.Model
  class Container<T>
    field T:stored private
    func Get () → T
      !
      return stored
    func Set (T:value) → void
      ! mut
      set stored value
"""
    return """module Generic
  class Repository<T>
    where T : class
    field List<T>:items private = new List<T>()
    func Add (T:value) → void
      ! mut
      items.Add(value)
"""


def opaque_class(declaration):
    with tempfile.TemporaryDirectory(prefix="calor-generic-conversion-") as directory:
        work = Path(directory)
        # Both branches are valid C#; the conditional changes the class boundary.
        (work / "Generic.cs").write_text(declaration + "\n#if EXTRA\n}\npublic class Other {\n#endif\n}\n",
                                         encoding="utf-8")
        configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
        cli = COMPILER_ROOT / "src/Calor.Compiler/bin" / configuration / "net10.0/calor.dll"
        subprocess.run(["dotnet", str(cli), "convert", "Generic.cs", "-o", "Generic.calr", "--validate"],
                       cwd=work, check=True, timeout=120, stdout=subprocess.PIPE)
        return (work / "Generic.calr").read_bytes().decode("utf-8")


def cases(name):
    text = source(name)
    refinement = "Violation of inline refinement for parameter 'value'"
    header = text.splitlines()[1]
    # Internal declarations infer their effects, so their own rows are removed.
    internal = (text.replace(header, header.replace(" public", " internal"), 1).replace("    !\n", "")
                if name == "Identity" else text.replace(header, header + " internal", 1))
    result = [
        (text, True, None),
        (internal, False, "native"),
        (text.replace(header, header.replace(name, "Other"), 1), False, "Expected exactly one native"),
        ("// " + text.replace("\n", " ") + "\nmodule Generic Generic\n", False, "Expected exactly one native"),
        (text.replace("<T>", "<U>", 1).replace("T:", "U:").replace("→ T", "→ U")
             .replace(" T :", " U :").replace("List<T>", "List<U>"), False, "native"),
        (text.replace("<T>", "<T, U>", 1), False, "native"),
    ]
    if name == "Identity":
        result += [
            (text.replace("value", "input"), True, None),
            (text.replace("    return value", "    let T:copy = value\n    return copy"), True, None),
            (text.replace("T:value", "T:value | (false)"), False, refinement),
            (text.replace("    return value", "    => false\n    return value"), False, "Postcondition failed: false"),
            (text.replace("<T> public (T:value) → T", " public (int:value) → int"), False, "native"),
            (text.replace("→ T", "→ int").replace("return value", "return 0"), False, "native"),
            (text.replace("T:value", "int:value"), False, "(CS0029)"),
            (text.replace("return value", "return default"), False, "expected"),
            (text.replace("    return value\n", ""), False, "(CS0161)"),
            (text.replace("    !\n", "    where T : struct\n    !\n"), True, None),
            (text.replace("    !\n", "    where T : class\n    !\n").replace("T:value", "T:value | (# != null)"),
             False, refinement),
            (text.replace("    !\n", "    where T : class, new()\n    !\n"), True, None),
        ]
    elif name == "Container":
        extra = text.replace("    func Get", "    field T:cache private\n    func Get", 1)
        result += [
            (extra, True, None),
            (text.replace("    field T:stored", "    field T:cache private\n    field T:stored", 1), True, None),
            (extra.replace("set stored value", "set stored value\n      set cache value"), True, None),
            (extra.replace("return stored", "return cache"), False, "expected"),
            (extra.replace("set stored value", "set cache value"), False, "expected"),
            (text.replace("stored", "_other").replace("value", "input"), True, None),
            # Private methods infer their effects, so their own rows are removed.
            (text.replace("Get ()", "Get private ()").replace("Set (", "Set private (")
                 .replace("      !\n", "").replace("      ! mut\n", ""), True, None),
            (text.replace("    func Get", "    ctor private (T:initial)\n      set stored initial\n    func Get"), True, None),
            (text.replace("class Container<T>\n", "class Container<T>\n    where T : class\n"), True, None),
            (text.replace("T:stored private", "int:stored private").replace("return stored", "return default")
                 .replace("set stored value", "set stored 0"), False, "storage"),
            (text.replace("T:stored private", "T:stored public"), False, "storage"),
            (text.replace("return stored", "return default"), False, "expected"),
            (text.replace("set stored value", "set stored default"), False, "expected"),
            (text.replace("set stored value", "let T:ignored = value"), False, "expected"),
            (text.replace("Set (T:value)", "Set (T:value | (false))"), False, refinement),
            (text.replace("      return stored", "      => false\n      return stored"), False, "Postcondition failed: false"),
            (text.replace("func Set", "func Other"), False, "Expected exactly one native"),
            (text.replace("    func Get", "    ctor public (int:x, int:y)\n      !\n    func Get"), False,
             "Unsupported finite constructor"),
            (text.replace("→ void", "→ bool").replace("set stored value", "set stored value\n      return true"), True, None),
            (text.replace("    func Get", "    field T:decoy public\n    func Get").replace("return stored", "return decoy"),
             False, "expected"),
            (text.replace("class Container<T>\n", "class Container<T>\n    where T : class\n")
                 .replace("Set (T:value)", "Set (T:value | (# != null))"), False, refinement),
        ]
    else:
        extra = text.replace("    func Add", "    field List<T>:cache private = new List<T>()\n    func Add", 1)
        # A typed nullable local resolves List<T>.Add like the original null argument.
        missing = "let T?:missing = null\n      items.Add(missing)"
        result += [
            (extra, True, None),
            (text.replace("    field List<T>:items", "    field List<T>:cache private\n    field List<T>:items", 1), True, None),
            (extra.replace("items.Add(value)", "items.Add(value)\n      cache.Add(value)"), True, None),
            (extra.replace("items.Add(value)", missing), False, "expected"),
            (extra.replace("      items.Add", "      items.Clear()\n      items.Add"), False, "expected"),
            (text.replace("items", "_storage").replace("value", "input"), True, None),
            (text.replace("List<T>", "System.Collections.Generic.List<T>"), True, None),
            (text.replace(" = new List<T>()", "")
                 .replace("    func Add", "    ctor private (List<T>:initial)\n      set items initial\n    func Add"), True, None),
            (text.replace("    where T : class\n", ""), False, "constraint"),
            (text.replace("T : class", "T : struct"), False, "constraint"),
            (text.replace("T : class", "T : new()"), False, "constraint"),
            (text.replace("List<T>", "List<string>").replace("items.Add(value)", 'items.Add("wrong")'), False, "storage"),
            (text.replace("items private", "items public"), False, "storage"),
            # A private method infers its effects, so its own row is removed.
            (text.replace("Add (T:value)", "Add private (T:value)").replace("      ! mut\n", ""), False, "signature"),
            (text.replace("items.Add(value)", missing), False, "expected"),
            (text.replace("Add (T:value)", "Add (T:value | (false))"), False, refinement),
            (text.replace("items.Add(value)", "let T:ignored = value"), False, "expected"),
            (text.replace("    func Add", "    field List<T>:decoy public = new List<T>()\n    func Add")
                 .replace("items.Add", "decoy.Add"), False, "expected"),
            (text.replace("      items.Add", "      items.Clear()\n      items.Add"), False, "expected"),
            (text.replace("items.Add(value)", "items.Add(value)\n      items.Add(value)"), False, "expected"),
            (text.replace(" = new List<T>()", ""), False, "NullReferenceException"),
            (text.replace("→ void", "→ int") + "      return 1\n", True, None),
            (text.replace("      items.Add", "      if value == null\n        return\n      items.Add"), False, "expected"),
            (text.replace("T : class", "T : class, new()"), True, None),
            (text.replace("T : class", "T : class?"), True, None),
            (text.replace(" = new List<T>()", "").replace("! mut", "! mut,alloc").replace("      items.Add",
                "      if items == null\n        set items new List<T>()\n      items.Add"), True, None),
        ]
    return result


class GenericVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    count_lock = Lock()

    @classmethod
    def tearDownClass(cls):
        if cls.entry_points_executed != 103:
            raise RuntimeError(f"Expected exactly 103 actual generic controls, observed {cls.entry_points_executed}.")
        print(f"Executed {cls.entry_points_executed} actual generic verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, deadline=None):
        with tempfile.TemporaryDirectory(prefix="calor-generic-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Generic.calr").write_bytes(text.encode("utf-8"))
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            environment.update(env or {})
            timeout = 135
            if deadline is not None:
                timeout = min(120, deadline - time.monotonic())
                if timeout <= 0:
                    raise RuntimeError("Generic compatibility exceeded its 600-second deadline.")
                environment["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(timeout)
            result = subprocess.run([str(HERE / "tasks/generics" / TASKS[name] / "verify.sh"), str(workspace)],
                                    env=environment, text=True, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, timeout=timeout)
            self.assertEqual(result.returncode, 0 if expected else 1, result.stdout)
            if expected:
                self.assertIn(f"Verification passed: {name}; native/reflected generic identity", result.stdout)
                if name == "Identity":
                    self.assertNotIn("actual private storage", result.stdout)
                else:
                    self.assertIn("actual private storage", result.stdout)
                self.assertRegex(result.stdout, r"; [2-6] closed types, [1-9][0-9]* runtime cases\.")
                if text == source(name):
                    count = {"Identity": "6 closed types, 21", "Container": "6 closed types, 42",
                             "Repository": "3 closed types, 24"}[name]
                    self.assertIn(count + " runtime cases.", result.stdout)
            if detail:
                self.assertIn(detail, result.stdout)
            if expected or deadline is not None:
                selected = (Path(environment["CALOR_COMPILER_ROOT"]).resolve() / "src/Calor.Compiler/bin"
                            / environment.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll")
                self.assertEqual([line for line in result.stdout.splitlines() if "Selected compiler:" in line],
                                 [f"Selected compiler: {selected}"], result.stdout)
            with self.count_lock:
                type(self).entry_points_executed += 1
            return result.stdout

    def test_actual_native_signatures_and_behavior(self):
        for name in TASKS:
            for index, (text, expected, detail) in enumerate(cases(name)):
                with self.subTest(name=name, index=index):
                    self.verify(name, text, expected, detail=detail)

    def test_missing_invalid_interop_and_ambiguity(self):
        _, unrelated = opaque_class("public class Unrelated {").split("\n", 1)
        for name in TASKS:
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, "invalid", False, detail="Calor0100 Expected Module")
            self.verify(name, source(name) + source(name).split("\n", 1)[1], False, detail="Calor0206 Duplicate signature")
            declaration = ("public static class GenericModule { public static T Identity<T>(T value) => value;"
                           if name == "Identity" else f"public class {name}<T> {{")
            self.verify(name, opaque_class(declaration), False, detail="Raw interop cannot establish native generic behavior.")
            self.verify(name, source(name) + unrelated, False, detail="Raw interop cannot establish native generic behavior.")

    def test_runtime_and_profile_bounds(self):
        self.verify("Identity", source("Identity").replace("    !\n    return value",
                                                            '    ! throw\n    throw "generic failure"'),
                    False, detail="generic failure")
        self.verify("Identity", source("Identity").replace("    return value", "    while true\n      continue\n    return value"),
                    False, env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="timeout")
        self.verify("Container", source("Container"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, detail="timeout")

    def test_actual_selected_native_prerequisite(self):
        for configuration in ("", "..", "../Debug"):
            self.verify("Identity", source("Identity"), False,
                        env={"CALOR_COMPILER_CONFIGURATION": configuration},
                        detail="CALOR_COMPILER_CONFIGURATION")
        self.verify("Identity", source("Identity"), False,
                    env={"CALOR_COMPILER_ROOT": ""}, detail="CALOR_COMPILER_ROOT")
        with tempfile.TemporaryDirectory(prefix="calor-generic-selected-") as temporary:
            arm = Path(temporary)
            self.verify("Identity", source("Identity"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected compiler dependency missing")
            relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            output = self.verify("Identity", source("Identity"), env={"CALOR_COMPILER_ROOT": str(arm)})
            self.assertIn(str(arm / relative / "calor.dll"), output)
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[os.sys.platform]
            (arm / relative / native).write_bytes(b"not a native Z3 library")
            self.verify("Identity", source("Identity"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Verifier command exited")
            (arm / relative / native).unlink()
            self.verify("Identity", source("Identity"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected compiler dependency missing")


def run_compatibility(old, current, deadline, old_cases):
    test = GenericVerifierTests()
    before = test.entry_points_executed
    for name in TASKS:
        test.assertEqual([ok for _, ok, _ in old_cases[name]], [ok for _, ok, _ in cases(name)])
    for arm, root, matrix in (("v0.29", old, old_cases), ("current", current, {n: cases(n) for n in TASKS})):
        batch = [(name, index, case) for name, entries in matrix.items() for index, case in enumerate(entries)]
        test.assertEqual(len(batch), 77)

        def execute(entry):
            name, index, (text, expected, detail) = entry
            test.verify(name, text, expected, env={"CALOR_COMPILER_ROOT": str(root)}, detail=detail, deadline=deadline)
            return f"{arm} {name} {index}: {'passed' if expected else 'rejected'}"

        with ThreadPoolExecutor(max_workers=2) as workers:
            for verdict in workers.map(execute, batch):
                print(verdict)
    test.verify("Identity", old_cases["Identity"][0][0], False, env={"CALOR_COMPILER_ROOT": str(current)},
                detail="Calor0006 Legacy section marker", deadline=deadline)
    test.assertEqual(test.entry_points_executed - before, 155)
    print("Compatibility passed: 155 actual old/current generic entry-point controls.")


if __name__ == "__main__":
    unittest.main()
