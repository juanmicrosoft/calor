#!/usr/bin/env python3
"""Six existing OOP entry points; native disposable controls, never agents."""

import importlib.util
from concurrent.futures import ThreadPoolExecutor
from functools import cache
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import time
import unittest
from threading import Lock
from unittest.mock import Mock, patch

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASKS = {"Person": "01_class_definition", "IRepository": "02_interface_definition",
         "Calculator": "03_method_in_class", "Product": "04_property",
         "Counter": "05_field_declaration", "Point": "06_constructor"}
specification = importlib.util.spec_from_file_location("oop_process", HERE / "lib/verify-logic.py")
PROCESS = importlib.util.module_from_spec(specification)
specification.loader.exec_module(PROCESS)

# Keep the effects/async finite-admission boundary local to this test unit.
INFRASTRUCTURE = re.compile(
    r"\b(?:EOF|EOFError|cleanup|OSError|FileNotFoundError|PermissionError|TimeoutError|Traceback|errno"
    r"|DllNotFoundException|BadImageFormatException|Win32Exception|Z3Exception)\b"
    r"|inherited (?:pipe|stdout|stderr)|broken pipe|cannot terminate|process[ -]group"
    r"|permission denied|no such file|(?:failed|unable) to (?:launch|start)|could not (?:launch|start)"
    r"|launch failure|OS error|operating.system error|supervision (?:failure|failed)"
    r"|process (?:failure|failed|exited|terminated)"
    r"|segmentation fault|core dumped|\baborted\b|\bsignal\s+-?\d+"
    r"|\b(?-i:UNKNOWN)\b|solver[^\n]*(?:unknown|timeout|timed out)|(?:unknown|timeout)[^\n]*solver",
    re.IGNORECASE,
)
TIMEOUT = re.compile(r"timeout|timed out|deadline", re.IGNORECASE)
ORDINARY_TIMEOUT = re.compile(
    r"Verifier timeout after ((?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)s: \S+(?=\n|\Z)"
)


def control_failure(error, *, allow_timeout=False):
    output = str(error)
    wrappers = list(re.finditer(r"verifier\s+command\s+exited", output, re.IGNORECASE))
    timeouts = list(ORDINARY_TIMEOUT.finditer(output))
    if (INFRASTRUCTURE.search(output)
        or re.search(r"Selected compiler dependency missing:|CALOR_COMPILER_(?:ROOT|CONFIGURATION) must", output)
        or any(not output[wrapper.start():].startswith("Verifier command exited 1:\n") for wrapper in wrappers)
        or re.search(r"verification\s+passed\s*:", output, re.IGNORECASE)):
        raise error
    if TIMEOUT.search(output) and not (
        allow_timeout and timeouts and all(0 < float(timeout[1]) <= 120 for timeout in timeouts)
        and not TIMEOUT.search(ORDINARY_TIMEOUT.sub("", output))
    ):
        raise error
    if not output.startswith("Verifier command exited 1:\n"):
        if not (allow_timeout and ORDINARY_TIMEOUT.fullmatch(output)):
            raise error
    elif "Verification failed:" not in output:
        raise error
    return output


def assert_compiler_identity(output, environment):
    root = Path(environment["CALOR_COMPILER_ROOT"]).resolve()
    configuration = environment.get("CALOR_COMPILER_CONFIGURATION", "Debug")
    expected = f"Selected compiler: {root / 'src/Calor.Compiler/bin' / configuration / 'net10.0/calor.dll'}"
    identities = [line for line in output.splitlines()
                  if re.search(r"selected\s+compiler\s*:", line, re.IGNORECASE)]
    if identities != [expected]:
        raise AssertionError(f"Wrong selected compiler identity:\n{output}")


def assert_positive_output(output, environment):
    if (INFRASTRUCTURE.search(output) or TIMEOUT.search(output)
        or re.search(r"verifier\s+command\s+exited|verification\s+failed\s*:", output, re.IGNORECASE)
        or len(re.findall(r"verification\s+passed\s*:", output, re.IGNORECASE)) != 1):
        raise AssertionError(f"Infrastructure-shaped positive output:\n{output}")
    assert_compiler_identity(output, environment)


HEADER = "module Domain\n"


def source(name):
    bodies = {
        "Person": "  class Person\n",
        "IRepository": """  class Entity
  class Option<T>
  interface IRepository
    func GetById (int:id) → Option<Entity>
      !
""",
        "Calculator": """  class Calculator
    func Add (int:a, int:b) → int
      !
      return a + b
""",
        "Product": """  class Product
    property int:Price
      get
      set
""",
        "Counter": """  class Counter
    field int:_count private
""",
        "Point": """  class Point
    field int:_x private
    field int:_y private
    ctor (int:x, int:y)
      set _x x
      set _y y
"""
    }
    return HEADER + bodies[name]


@cache
def opaque_decoy(name):
    spec = importlib.util.spec_from_file_location("oop_opaque", HERE / "test-generic-verifiers.py")
    generic = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(generic)
    _, member = generic.opaque_class(f"public class {name} {{").split("\n", 1)
    return member


def cases(name):
    text = source(name)
    qualified = re.sub(r"\bint\b", "System.Int32", text.replace(HEADER, "module Domain Example.Models\n"))
    result = [(text, True, None)]
    if name != "IRepository":
        header = f"  class {name}\n"
        result += [
            (text.replace(header, f"  class {name} internal\n", 1), False, "wrong public reflected CLR identity"),
            (text.replace(header, "  class Other\n", 1), False, "missing reflected CLR type"),
            (text.replace(header, f"  class {name}<T>\n", 1), False, "missing reflected CLR type"),
        ]
    else:
        result += [
            (text.replace("interface IRepository", "interface Other"), False, "missing reflected CLR type"),
            (text.replace("interface IRepository", "interface IRepository<T>"), False, "missing reflected CLR type"),
            (qualified, True, None),
            (text.replace("int:id", "int:key"), False, "native GetById signature"),
            (text.replace("int:id", "long:id"), False, "native GetById signature"),
            (text.replace("→ Option<Entity>", "→ Entity?"), False, "exact Option<Entity>"),
            (text.replace("→ Option<Entity>", "→ Entity"), False, "exact Option<Entity>"),
            (text.replace("→ Option<Entity>", "→ Option<int>"), False, "exact Option<Entity>"),
            (text.replace("func GetById", "func Other"), False, "native GetById signature"),
            # Interface members are signature-only; v0.29 also rejected this body with Calor0100.
            (text + "      return null\n", False, "Calor0100"),
            (text.replace("int:id", "int:id | (id > 0)"), False, "exclude prompt inputs"),
            (text.replace("int:id", "int:id | (id == id)"), True, None),
            (text.replace("  class Entity\n", ""), False, "CS0246"),
            (text.replace("int:id", "int:id | (# > 0)"), False, "exclude prompt inputs"),
            (text.replace("int:id", "int:id | (# >= -2147483648)"), True, None),
            (text + "    func GetById (string:key) → Option<Entity>\n      !\n", True, None),
        ]
    if name == "Person":
        result += [
            (text.replace("class Person", "class Person sealed"), True, None),
            (text + "    field int:unrelated private\n", False, "no source members"),
            (text + "    ctor ()\n", False, "no source members"),
            (text + "    func Other () → int\n      !\n      return 0\n", False, "no source members"),
            (text + "    property int:Other\n      get\n", False, "no source members"),
            (text + "    class Nested\n", False, "no source members"),
        ]
    elif name == "Calculator":
        result += [
            (qualified, True, None),
            (text.replace("      return a + b", "      let int:sum = a + b\n      return sum"), True, None),
            (text.replace("func Add (", "func Add static ("), True, None),
            # Private bodies infer their effects and reject an own row.
            (text.replace("func Add (", "func Add private (").replace("      !\n", ""), False,
             "wrong native public Add signature"),
            (text.replace("func Add (", "func Other ("), False, "wrong native public Add signature"),
            (text.replace("int:a", "int:x").replace("a + b", "x + b"), False, "wrong native public Add signature"),
            (text.replace("int:b", "long:b").replace("return a + b", "return 0"), False,
             "wrong native public Add signature"),
            (text.replace("→ int", "→ long"), False, "wrong native public Add signature"),
            (text.replace("return a + b", "return 0"), False, "expected"),
            (text.replace("return a + b", "return a - b"), False, "OverflowException"),
            (text.replace("int:a", "int:a | (a >= 0)"), False, "exclude prompt inputs"),
            (text.replace("int:a", "int:a | (a == a)"), True, None),
            (text.replace("      !\n", "      !\n      => false\n"), False, "Postcondition failed"),
            (text.replace("    func", "    ctor private (int:seed)\n    func"), True, None),
            (text.replace("    func", "    ctor (string:seed)\n    func"), False, "Unsupported finite constructor"),
            (text.replace(HEADER, "module Domain overflow checked\n"), True, None),
            (text.replace(HEADER, "module Domain overflow unchecked\n"), True, None),
            (text.replace("int:a", "int:a | (# > 0)"), False, "exclude prompt inputs"),
            (text.replace("int:a", "int:a | (# >= -2147483648)"), True, None),
            (text.replace("int:a", "int:a | (Math.Abs(a) == a)"), False, "ExpressionCallNode"),
            (text + "    func Add (int:a) → int\n      !\n      return a\n", True, None),
        ]
    elif name == "Product":
        result += [
            (qualified, True, None),
            (text.replace("      get\n      set\n", "      get\n"), True, None),
            (text.replace("      set\n", "      init\n"), True, None),
            (text.replace("      set\n", "      set private\n"), True, None),
            (text.replace("property int:Price", "property int:Price static"), True, None),
            (text.replace("property int:Price", "property int:Price = -7"), True, None),
            (text.replace("property int:Price", "property int:Price private"), False, "auto-property"),
            (text.replace("property int:Price", "property long:Price"), False, "auto-property"),
            (text.replace("property int:Price", "property int:Other"), False, "exactly one native Price property"),
            (text.replace("    property int:Price\n      get\n      set\n",
                "    field int:stored private\n    property int:Price\n      get\n        return stored\n"
                "      set\n        set stored value\n"), False, "auto-property"),
            (text.replace("    property int:Price\n      get\n      set\n",
                "    property int:Price\n      get\n        return 0\n"), False, "auto-property"),
            (text.replace("    property", "    ctor private (int:seed)\n    property"), True, None),
            (text.replace("    property", "    ctor (string:seed)\n    property"), False, "Unsupported finite constructor"),
        ]
    elif name == "Counter":
        result += [
            (qualified, True, None),
            (text.replace("_count private", "_count private static"), True, None),
            (text.replace("_count private", "_count private readonly"), True, None),
            (text.replace("_count private", "_count private const = -7"), True, None),
            (text.replace("_count private", "_count private = -7"), True, None),
            (text.replace("_count private", "_count"), False, "private integer field _count"),
            (text.replace("_count", "_other"), False, "private integer field _count"),
            (text.replace("int:_count", "long:_count"), False, "private integer field _count"),
            (text.replace("    field int:_count private\n", "    property int:_count\n      get\n      set\n"), False,
             "private integer field _count"),
            (text.replace("    field", "    ctor private (string:seed)\n    field"), True, None),
        ]
    elif name == "Point":
        result += [
            (qualified, True, None),
            (text.replace("_x private", "_x private readonly").replace("_y private", "_y private readonly"), True, None),
            (text.replace("_x private", "_x private static").replace("_y private", "_y private static"), True, None),
            (text.replace("_x private", "_x"), False, "private integer field _x"),
            (text.replace("_y private", "_y"), False, "private integer field _y"),
            (text.replace("_x", "_other"), False, "private integer field _x"),
            (text.replace("int:_y", "long:_y"), False, "private integer field _y"),
            (text.replace("ctor (", "ctor private ("), False, "exactly one native public Point(x, y) constructor"),
            (text.replace("int:x", "int:a").replace("set _x x", "set _x a"), False,
             "exactly one native public Point(x, y) constructor"),
            (text.replace("int:y", "long:y").replace("set _y y", "set _y 0"), False,
             "exactly one native public Point(x, y) constructor"),
            (text.replace("set _x x", "set _x y").replace("set _y y", "set _y x"), False, "expected"),
            (text.replace("set _x x", "set _x 0").replace("set _y y", "set _y 0"), False, "expected"),
            (text.replace("      set _y y\n", ""), False, "expected"),
            (text.replace("int:x", "int:x | (x >= 0)"), False, "exclude prompt inputs"),
            (text.replace("int:x", "int:x | (x == x)"), True, None),
            (text.replace("    ctor", "    field int:decoy private\n    ctor")
                 .replace("set _x x", "set decoy x"), False, "expected"),
            (text.replace("int:x", "int:x | (# > 0)"), False, "exclude prompt inputs"),
            (text.replace("int:x", "int:x | (# >= -2147483648)"), True, None),
        ]
    return result


class OopVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    counter_lock = Lock()

    @classmethod
    def tearDownClass(cls):
        if cls.entry_points_executed != 160:
            raise RuntimeError(f"Expected exactly 160 actual OOP controls, observed {cls.entry_points_executed}.")
        print(f"Executed {cls.entry_points_executed} actual OOP verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, allow_timeout=False, deadline=None):
        if allow_timeout and (expected or detail != "timeout"):
            raise ValueError("Only an explicitly negative timeout control may opt in.")
        with tempfile.TemporaryDirectory(prefix="calor-oop-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Domain.calr").write_text(text, encoding="utf-8")
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            environment.update(env or {})
            entry_deadline = time.monotonic() + min(120, float(environment.get("CALOR_LOGIC_TIMEOUT_SECONDS", "120")))
            if deadline is not None:
                entry_deadline = min(entry_deadline, deadline)
            try:
                output = PROCESS.run(
                    [str(HERE / "tasks/oop-features" / TASKS[name] / "verify.sh"), str(workspace)],
                    HERE, entry_deadline, env=environment)
                success = True
            except RuntimeError as error:
                output = control_failure(error, allow_timeout=allow_timeout)
                success = False
            if success:
                assert_positive_output(output, environment)
            self.assertEqual(success, expected, output)
            if success:
                self.assertIn(f"Verification passed: {name}; native/reflected OOP identity;", output)
                self.assertRegex(output, r"; [0-9]+ finite runtime cases\.")
                if text == source(name):
                    count = {"Calculator": 133, "Product": 13, "Point": 338}.get(name, 0)
                    self.assertIn(f"; {count} finite runtime cases.", output)
            if detail:
                self.assertIn(detail, output)
            with type(self).counter_lock:
                type(self).entry_points_executed += 1
            return output

    def test_native_identity_state_and_signed_boundaries(self):
        for name in TASKS:
            for index, (text, expected, detail) in enumerate(cases(name)):
                with self.subTest(name=name, index=index):
                    self.verify(name, text, expected, detail=detail)

    def test_missing_comments_interop_and_unrelated_members(self):
        for name in TASKS:
            text = source(name)
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, "invalid", False, detail="Calor compilation failed")
            self.verify(name, "// " + text.replace("\n", " ") + "\n" + HEADER, False)
            self.verify(name, text + text.split("\n", 1)[1], False)
            self.verify(name, HEADER + opaque_decoy(name), False, detail="Raw interop")
            self.verify(name, text + opaque_decoy("Unrelated"), False,
                        detail="Raw interop")
            if name != "IRepository":
                # A nested named module is a static container, not the requested class.
                self.verify(name, text.replace(f"  class {name}\n", f"  module {name}\n"), False)
            if name not in ("Person", "IRepository"):
                self.verify(name, text.replace(f"  class {name}\n", f"  class {name}\n  class Unrelated\n"), False)

    def test_selected_compiler_and_bounded_processes(self):
        for configuration in ("", "..", "../Debug"):
            self.verify_prerequisite_refusal(
                {"CALOR_COMPILER_CONFIGURATION": configuration},
                "CALOR_COMPILER_CONFIGURATION must be a nonempty directory name within the selected compiler root.")
        self.verify_prerequisite_refusal(
            {"CALOR_COMPILER_ROOT": ""},
            "CALOR_COMPILER_ROOT must name a compiler checkout, not an empty path.")
        with tempfile.TemporaryDirectory(prefix="calor-oop-selected-") as temporary:
            arm = Path(temporary).resolve()
            relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
            missing = arm / relative / "calor.dll"
            self.verify_prerequisite_refusal(
                {"CALOR_COMPILER_ROOT": str(arm)},
                f"Selected compiler dependency missing: {missing}; build the selected root first.", missing=missing)
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            self.verify("Person", source("Person"), env={"CALOR_COMPILER_ROOT": str(arm)})
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            image = arm / relative / native
            image.write_bytes(b"not a native Z3 library")
            self.verify_corrupt_native_refusal(arm, image)
            (arm / relative / native).unlink()
            self.verify_prerequisite_refusal(
                {"CALOR_COMPILER_ROOT": str(arm)},
                f"Selected compiler dependency missing: {image}; build the selected root first.", missing=image)
        self.verify("Calculator", source("Calculator").replace("      !\n      return a + b",
                    '      ! throw\n      throw "oop failure"'), False, detail="oop failure")
        self.verify("Calculator", source("Calculator").replace("      return a + b",
                    "      while true\n        continue\n      return a + b"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="timeout", allow_timeout=True)

    def verify_prerequisite_refusal(self, environment, diagnostic, *, missing=None):
        before = type(self).entry_points_executed
        if missing is not None:
            self.assertFalse(missing.exists())
        with self.assertRaises(RuntimeError) as refused:
            self.verify("Person", source("Person"), False, env=environment)
        self.assertEqual(str(refused.exception), f"Verifier command exited 1:\nVerification failed: {diagnostic}\n")
        if missing is not None:
            self.assertFalse(missing.exists())
        self.assertEqual(type(self).entry_points_executed, before)
        type(self).entry_points_executed += 1

    def verify_corrupt_native_refusal(self, arm, image):
        before = type(self).entry_points_executed
        self.assertEqual(image.read_bytes(), b"not a native Z3 library")
        with self.assertRaises(RuntimeError) as refused:
            self.verify("Person", source("Person"), False, env={"CALOR_COMPILER_ROOT": str(arm)})
        output = str(refused.exception)
        self.assertEqual(re.findall(r"Verifier command exited ([^\s:]+)", output), ["1", "1"], output)
        self.assertTrue(output.startswith("Verifier command exited 1:\n"), output)
        for wrapper in re.finditer(r"verifier\s+command\s+exited", output, re.IGNORECASE):
            self.assertTrue(output[wrapper.start():].startswith("Verifier command exited 1:\n"), output)
        self.assertIn("System.DllNotFoundException", output)
        self.assertIn("Microsoft.Z3", output)
        self.assertRegex(output, r"slice is not valid mach-o|invalid ELF header|file too short|not a valid Win32")
        contamination = output.replace("System.DllNotFoundException", "")
        # Native loaders enumerate missing alternative probes even when the
        # owned library's actual refusal is the invalid-image diagnostic above.
        loader_probe = re.compile(
            r"dlopen\([^,\n]*(?:liblibz3|libz3)(?:\.dylib)?, 0x[0-9a-f]+\): tried: "
            r"'[^'\n]*(?:liblibz3|libz3)(?:\.dylib)?' "
            r"\((?:no such file(?:, not in dyld cache)?|slice is not valid mach-o file)\)"
            r"(?:, '[^'\n]*(?:liblibz3|libz3)(?:\.dylib)?' "
            r"\((?:no such file(?:, not in dyld cache)?|slice is not valid mach-o file)\))*"
            r"|[^:\n]*(?:liblibz3|libz3)(?:\.so)?: cannot open shared object file: No such file or directory"
        )
        contamination = "\n".join(
            re.sub(r"(?i)no such file(?: or directory)?", "", line) if loader_probe.fullmatch(line) else line
            for line in contamination.splitlines()
        )
        self.assertIsNone(INFRASTRUCTURE.search(contamination), output)
        self.assertIsNone(TIMEOUT.search(output), output)
        self.assertNotRegex(output, r"(?i)verification\s+passed\s*:")
        assert_compiler_identity(output, dict(os.environ, CALOR_COMPILER_ROOT=str(arm)))
        self.assertEqual(image.read_bytes(), b"not a native Z3 library")
        self.assertEqual(type(self).entry_points_executed, before)
        # This validated native prerequisite refusal is not finite behavior.
        type(self).entry_points_executed += 1


class OopAdmissionTests(unittest.TestCase):
    def test_actual_prerequisite_refusals_are_separate_and_uncontaminated(self):
        test = OopVerifierTests()
        before = OopVerifierTests.entry_points_executed
        diagnostic = "CALOR_COMPILER_ROOT must name a compiler checkout, not an empty path."
        output = f"Verifier command exited 1:\nVerification failed: {diagnostic}\n"
        try:
            for error in (output + "UNKNOWN\n", output.replace("exited 1:", "exited 139:"),
                          output + "Verifier command exited 2:\n",
                          output + "Verification passed: Person\n"):
                with self.subTest(root_refusal=error), patch.object(PROCESS, "run", side_effect=RuntimeError(error)):
                    with self.assertRaises(AssertionError):
                        test.verify_prerequisite_refusal({"CALOR_COMPILER_ROOT": ""}, diagnostic)
                    self.assertEqual(OopVerifierTests.entry_points_executed, before)
            with patch.object(PROCESS, "run", side_effect=RuntimeError(output)):
                test.verify_prerequisite_refusal({"CALOR_COMPILER_ROOT": ""}, diagnostic)
            with tempfile.TemporaryDirectory(prefix="calor-oop-mock-native-") as temporary:
                arm = Path(temporary).resolve()
                configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
                selected = arm / "src/Calor.Compiler/bin" / configuration / "net10.0/calor.dll"
                image = arm / "libz3.dylib"
                image.write_bytes(b"not a native Z3 library")
                native = ("Verifier command exited 1:\n"
                          f"Selected compiler: {selected}\n"
                          "Verification failed: Verifier command exited 1:\n"
                          "Verification failed: System.DllNotFoundException: Microsoft.Z3; "
                          "slice is not valid mach-o\n"
                          "dlopen(libz3.dylib, 0x0001): tried: 'libz3.dylib' (no such file)\n")
                for error in (native + "UNKNOWN\n", native + "cleanup failure\n",
                              native + "no such file or directory\n",
                              native + "dlopen(libz3.dylib, 0x0001): no such file\n",
                              native.replace("(no such file)", "(no such file) EOF failure"),
                              native + "Verification passed: Person\n",
                              native.replace("exited 1:", "exited 137:", 1),
                              native.replace("Verification failed: Verifier command exited 1:",
                                             "Verification failed: Verifier command exited 2:"),
                              native.replace("slice is not valid mach-o", "unrelated loader failure"),
                              native.replace(str(selected), str(selected) + ".other")):
                    with self.subTest(native_refusal=error), patch.object(
                        PROCESS, "run", side_effect=RuntimeError(error)
                    ):
                        with self.assertRaises(AssertionError):
                            test.verify_corrupt_native_refusal(arm, image)
                        self.assertEqual(OopVerifierTests.entry_points_executed, before + 1)
                with patch.object(PROCESS, "run", side_effect=RuntimeError(native)):
                    test.verify_corrupt_native_refusal(arm, image)
            self.assertEqual(OopVerifierTests.entry_points_executed, before + 2)
        finally:
            OopVerifierTests.entry_points_executed = before

    def test_actual_verify_finite_failure_and_identity_guards(self):
        test = OopVerifierTests()
        before = OopVerifierTests.entry_points_executed
        outer = "Verifier command exited 1:\n"
        diagnostic = "Verification failed: Wrong result: expected 7"
        infrastructure = [
            "UNKNOWN", "solver returned unknown", "solver timed out", "solver timeout",
            "EOF failure", "EOFError: pipe closed", "cleanup failure", "inherited stdout pipe",
            "inherited stderr pipe", "broken pipe", "Cannot terminate verifier process group 123",
            "OSError: launch failure", "FileNotFoundError: missing executable",
            "PermissionError: denied", "TimeoutError: process start", "errno 8",
            "permission denied", "no such file", "unable to launch dotnet", "could not start process",
            "OS error: denied", "operating-system error", "process failure", "Traceback",
            "supervision failure",
            "process exited 139", "process terminated by signal 6", "Segmentation fault", "Aborted (core dumped)",
            "System.DllNotFoundException", "System.BadImageFormatException",
            "System.Win32Exception", "Microsoft.Z3.Z3Exception",
            "global deadline expired", "Verifier timeout: overall deadline expired.",
            "Verifier timeout after 2s: dotnet", "Verification passed: Person",
        ]
        errors = [error + "\n" + diagnostic for error in infrastructure]
        errors += [outer + diagnostic + "\n" + error for error in infrastructure]
        for status in ("0", "2", "-6", "137", "139", "1garbage", "+1", "01", ""):
            errors += [f"Verifier command exited {status}:\n" + diagnostic,
                       outer + f"Verification failed: Verifier command exited {status}:\n" + diagnostic]
        errors += [
            "unclassified failure\n" + diagnostic,
            "Verifier command exited 1\n" + diagnostic,
            outer + "Verifier command exited 1: " + diagnostic,
            outer + "Verifier command exited 1:\r\n" + diagnostic,
            outer + "verifier command exited 1:\n" + diagnostic,
            outer + "Verifier command exited1:\n" + diagnostic,
            outer + diagnostic + "\nVerifier timeout after 2s: dotnet trailing garbage",
            outer + diagnostic + "\nVerifier timeout after 1e999s: dotnet",
            outer + diagnostic + "\nVerifier timeout after 0s: dotnet",
            outer + diagnostic + "\nVerifier timeout after 121s: dotnet",
        ]
        try:
            for output in errors:
                with self.subTest(output=output), patch.object(PROCESS, "run", side_effect=RuntimeError(output)):
                    with self.assertRaises(RuntimeError):
                        test.verify("Calculator", source("Calculator"), False, detail="expected")
                    self.assertEqual(OopVerifierTests.entry_points_executed, before)
            for error in infrastructure:
                output = outer + diagnostic + "\nVerifier timeout after 2s: dotnet\n" + error
                if error == "Verifier timeout after 2s: dotnet":
                    continue
                with self.subTest(timeout_contamination=error), patch.object(
                    PROCESS, "run", side_effect=RuntimeError(output)
                ):
                    with self.assertRaises(RuntimeError):
                        test.verify("Calculator", source("Calculator"), False, detail="timeout", allow_timeout=True)
                    self.assertEqual(OopVerifierTests.entry_points_executed, before)
            for output in errors:
                with self.subTest(timeout_opt_in=output), patch.object(
                    PROCESS, "run", side_effect=RuntimeError(output)
                ):
                    if output.endswith("\nVerifier timeout after 2s: dotnet"):
                        continue
                    with self.assertRaises(RuntimeError):
                        test.verify("Calculator", source("Calculator"), False, detail="timeout", allow_timeout=True)
                    self.assertEqual(OopVerifierTests.entry_points_executed, before)
            for error in (OSError("launch failed"), EOFError("pipe closed"), TimeoutError("expired")):
                with patch.object(PROCESS, "run", side_effect=error), self.assertRaises(type(error)):
                    test.verify("Calculator", source("Calculator"), False, detail="expected")
                self.assertEqual(OopVerifierTests.entry_points_executed, before)

            configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
            selected = COMPILER_ROOT / "src/Calor.Compiler/bin" / configuration / "net10.0/calor.dll"
            identity = f"Selected compiler: {selected}\n"
            success = identity + "Verification passed: Calculator; native/reflected OOP identity; 133 finite runtime cases.\n"
            invalid = [
                success.replace(str(selected), str(selected) + ".other"),
                success.replace(str(selected), str(selected.parent.parent / "wrong/net10.0/calor.dll")),
                success.replace(str(selected), str(selected.parent / "other.dll")),
                success.replace(str(COMPILER_ROOT), str(COMPILER_ROOT) + "-other"),
                success.replace("/net10.0/", "/net9.0/"),
                success.replace(identity, ""), identity + success, "  " + success,
                success + "  Selected compiler: wrong\n", success + "warning: Selected compiler: wrong\n",
                success.replace("Selected compiler:", "selected compiler:"),
            ] + [success + error + "\n" for error in infrastructure + [diagnostic, outer]]
            for output in invalid:
                with self.subTest(positive=output), patch.object(PROCESS, "run", return_value=output):
                    with self.assertRaises(AssertionError):
                        test.verify("Calculator", source("Calculator"))
                    self.assertEqual(OopVerifierTests.entry_points_executed, before)
            for output in (outer + diagnostic, outer + "Verification failed: " + outer + diagnostic):
                with patch.object(PROCESS, "run", side_effect=RuntimeError(output)):
                    test.verify("Calculator", source("Calculator"), False, detail="expected")
            for output in ("Verifier timeout after 2s: dotnet",
                           outer + "Verification failed: Verifier timeout after 2s: dotnet"):
                with patch.object(PROCESS, "run", side_effect=RuntimeError(output)):
                    test.verify("Calculator", source("Calculator"), False, detail="timeout", allow_timeout=True)
            with self.assertRaises(ValueError):
                test.verify("Calculator", source("Calculator"), False, allow_timeout=True)
            with patch.object(PROCESS, "run", return_value=success):
                test.verify("Calculator", source("Calculator"))
            self.assertEqual(OopVerifierTests.entry_points_executed, before + 5)
        finally:
            OopVerifierTests.entry_points_executed = before

    def test_compatibility_workers_preserve_counts_and_propagate_failures(self):
        before = OopVerifierTests.entry_points_executed
        old, current = ROOT / "synthetic-old", ROOT / "synthetic-current"
        deadline = time.monotonic() + 600
        calls = []
        calls_lock = Lock()
        archived = [(name, category, "old input" if text is not None else None, ok, reason)
                    for name, category, text, ok, reason in native_representatives()]
        final = "original incompatible input"

        def admitted(instance, name, text, expected=True, *, env=None, detail=None, deadline=None):
            self.assertIsNotNone(deadline)
            self.assertGreater(deadline, time.monotonic())
            self.assertGreater(float(env["CALOR_LOGIC_TIMEOUT_SECONDS"]), 0)
            self.assertLessEqual(float(env["CALOR_LOGIC_TIMEOUT_SECONDS"]), 120)
            if env["CALOR_COMPILER_ROOT"] == str(old):
                self.assertIn(text, (None, "old input"))
            else:
                self.assertNotEqual(text, "old input")
            with calls_lock:
                calls.append((env["CALOR_COMPILER_ROOT"], name, expected))
            with OopVerifierTests.counter_lock:
                OopVerifierTests.entry_points_executed += 1
            return "Calor0006 Legacy section marker" if text == final else ""

        try:
            OopVerifierTests.entry_points_executed = 0
            workers = Mock(wraps=ThreadPoolExecutor)
            with patch.object(OopVerifierTests, "verify", admitted), \
                    patch.dict(globals(), {"ThreadPoolExecutor": workers}), patch("builtins.print"):
                run_compatibility(old, current, deadline, archived, final)
            self.assertEqual(workers.call_count, 2)
            self.assertEqual([call.kwargs for call in workers.call_args_list], [{"max_workers": 2}] * 2)
            self.assertEqual(len(calls), 107)
            self.assertEqual(sum(root == str(old) for root, _, _ in calls), 53)
            self.assertEqual(sum(root == str(current) for root, _, _ in calls), 54)
            self.assertTrue(all(root == str(old) for root, _, _ in calls[:53]))
            self.assertTrue(all(root == str(current) for root, _, _ in calls[53:]))
            for failure in (RuntimeError("Verifier command exited 139:\n"),
                            RuntimeError("UNKNOWN"), OSError("launch failed"),
                            EOFError("inherited pipe"), TimeoutError("deadline")):
                OopVerifierTests.entry_points_executed = 0
                with self.subTest(failure=failure), patch.object(
                        OopVerifierTests, "verify", side_effect=failure):
                    with self.assertRaises(type(failure)) as refused:
                        run_compatibility(old, current, deadline, archived, final)
                    self.assertIs(refused.exception, failure)
                    self.assertEqual(OopVerifierTests.entry_points_executed, 0)
        finally:
            OopVerifierTests.entry_points_executed = before


def representatives(generate, interop, adversarial):
    # The full current suite retains all omitted permutations.
    selected = {
        "Person": {
            "empty-sealed": 4, "private-class": 1,
            "source-field": 5, "source-constructor": 6,
        },
        "IRepository": {
            "integer-alias": 3, "parameter-name": 4, "parameter-width": 5,
            "nullable-not-option": 6, "closed-generic-argument": 8,
            "implementation": 10, "excluding-refinement": 14,
            "admitting-refinement": 15,
        },
        "Calculator": {
            "checked-signed-sums": 19, "unchecked-signed-sums": 20,
            "private-method": 7, "parameter-name": 9, "parameter-width": 10,
            "constant-stub": 12, "excluding-precondition": 14,
            "failing-output-contract": 16, "real-nonpublic-constructor": 17,
            "unmodeled-precondition": 23,
        },
        "Product": {
            "get-only": 5, "init": 6, "private-setter": 7, "static-get-set": 8,
            "private-property": 10, "property-width": 11,
            "behaviorally-equivalent-manual-property": 13,
            "unsupported-constructor": 16,
        },
        "Counter": {
            "integer-alias": 4, "readonly": 6, "constant": 7,
            "public-field": 9, "field-name": 10,
        },
        "Point": {
            "integer-alias-and-instance-state": 4, "readonly-state": 5, "static-state": 6,
            "public-field": 7, "private-constructor": 11, "parameter-width": 13,
            "swapped-state": 14, "missing-assignment": 16,
        },
    }
    result = []
    for name in TASKS:
        cases_for_name = generate(name)
        result.extend((name, category, *cases_for_name[index]) for category, index in selected[name].items())
        result.append((name, "recursive-interop", interop(name), False, "Raw interop"))
    result.extend(("Calculator", category, text, False, None) for category, text in adversarial.items())
    return result


def native_representatives():
    text = source("Calculator")
    return representatives(cases, lambda name: source(name) + opaque_decoy("Unrelated"), {
        "missing-input": None,
        "comment-only-native-decoy": "// " + text.replace("\n", " ") + "\n" + HEADER,
        "named-module-not-class": text.replace("  class Calculator\n", "  module Calculator\n"),
        "unrelated-owner": text.replace("  class Calculator\n", "  class Calculator\n  class Unrelated\n"),
    })


def run_compatibility(old, current, deadline, archived, final_text):
    test = OopVerifierTests()
    native = native_representatives()
    if len(archived) != len(native) or any(
        (name, category, ok) != (n, c, passed) or reason is not None and reason != detail
        for (name, category, _, ok, reason), (n, c, _, passed, detail) in zip(archived, native)
    ):
        raise RuntimeError("OOP replay changed an original category, verdict or required refusal.")

    def execute(item):
        name, category, text, expected, detail = item
        remaining = min(120, deadline - time.monotonic())
        if remaining <= 0:
            raise RuntimeError("OOP compatibility exceeded its 600-second deadline.")
        test.verify(name, text, expected,
                    env={"CALOR_COMPILER_ROOT": str(root),
                         "CALOR_LOGIC_TIMEOUT_SECONDS": str(remaining)}, detail=detail, deadline=deadline)
        return f"{arm} {name} {category}: {'passed' if expected else 'rejected'}"

    for arm, root, batch in (("v0.29", old, archived), ("current", current, native)):
        if len(batch) != 53:
            raise RuntimeError("Expected exactly 53 independent OOP controls per genuine arm.")
        # Each worker owns its entrypoint, temporary source and fresh helper build.
        # Complete one arm before starting the other; share the original absolute deadline.
        with ThreadPoolExecutor(max_workers=2) as workers:
            for verdict in workers.map(execute, batch):
                print(verdict, flush=True)
    output = test.verify("Person", final_text, False,
                env={"CALOR_COMPILER_ROOT": str(current),
                     "CALOR_LOGIC_TIMEOUT_SECONDS": str(min(120, deadline - time.monotonic()))},
                detail="Calor compilation failed", deadline=deadline)
    test.assertIn("Calor0006 Legacy section marker", output)
    expected_count = len(archived) + len(native) + 1
    if expected_count != 107 or OopVerifierTests.entry_points_executed != expected_count:
        raise RuntimeError(f"Expected {expected_count} actual OOP compatibility controls.")
    print(f"Compatibility passed: {expected_count} actual old/current OOP entry-point controls.")


if __name__ == "__main__":
    unittest.main()
