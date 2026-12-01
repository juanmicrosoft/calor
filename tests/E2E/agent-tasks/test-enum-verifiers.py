#!/usr/bin/env python3
"""Bounded real enum verify.sh controls, with disposable selected-parser inputs."""

from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from threading import Lock
import time
import unittest


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASKS = {"Status": "01_enum_definition", "Color": "02_enum_explicit_values",
         "Priority": "03_enum_extension"}
MEMBERS = {"Status": ["Pending", "InProgress", "Completed"],
           "Color": ["Red = 1", "Green = 2", "Blue = 4"],
           "Priority": ["Low", "Medium", "High", "Critical"]}
BODY = "return self == Priority.High || self == Priority.Critical"
ALTERNATIVE = "if self == Priority.High\n  return true\nif self == Priority.Critical\n  return true\nreturn false"


def source(name, *, members=None, visibility="public", underlying=None, body=None,
           signature=None, refinement=None, post=None, row="!", container="PriorityExtensions", extra=""):
    header = f"enum {name} {visibility}" + (f" {underlying}" if underlying else "")
    text = "module Enums Enums block\n  " + header + "\n" + "".join(
        "    " + member + "\n" for member in (MEMBERS[name] if members is None else members))
    if name == "Priority" and body is not False:
        receiver = "this Priority:self" + (f" | ({refinement})" if refinement else "")
        text += f"  module {container}\n    " + (signature or f"func IsUrgent public ({receiver}) → bool") + "\n"
        lines = ([row] if row else []) + ([f"=> {post}"] if post else [])
        text += "".join("      " + line + "\n" for line in lines + (BODY if body is None else body).splitlines())
    return text + extra


def cases(name):
    """Keep the original 63 case outcomes in order; old inputs come from their own revision."""
    first = MEMBERS[name][0].split()[0]
    result = [(source(name), True, None),
              (source(name, visibility="private", body=False), False, "(CS1527)"),
              (source(name, body=False).replace(f"enum {name} ", "enum Other "), False,
               f"Expected exactly one native module enum named {name}."),
              ("// " + source(name).replace("\n", " ") + "\nmodule Enums\n", False,
               "Expected exactly one native module enum"),
              (source(name, members=[], body=False), False, f"Expected exactly one native {name}.{first} member.")]
    for index, member in enumerate(MEMBERS[name]):
        result.append((source(name, members=MEMBERS[name][:index] + MEMBERS[name][index + 1:], body=False),
                       False, f"Expected exactly one native {name}.{member.split()[0]} member."))
    if name == "Status":
        result += [
            (source(name, members=["Completed = 19", "Pending = -2", "InProgress = 7", "Other = 80"]), True, None),
            (source(name, underlying="byte"), True, None),
        ]
    elif name == "Color":
        result += [(source(name, members=["Red = 0x1", "Green = 2", "Blue = 1 << 2"],
                          underlying="byte"), True, None)]
        for index, member in enumerate(MEMBERS[name]):
            omitted = MEMBERS[name].copy()
            omitted[index] = member.split(" = ")[0]
            result.append((source(name, members=omitted), False, "requires an explicit integer assignment"))
            wrong = MEMBERS[name].copy()
            wrong[index] = member.split(" = ")[0] + " = 3"
            result.append((source(name, members=wrong), False, "Wrong explicit CLR value"))
        result += [(source(name, members=["Red", "Green", "Blue"],
                           extra="  enum Decoy public\n    Red = 1\n    Green = 2\n    Blue = 4\n"),
                    False, "requires an explicit integer assignment"),
                   (source(name, members=["Red", "Green", "Blue"]) + "// Red = 1 Green = 2 Blue = 4\n",
                    False, "requires an explicit integer assignment")]
    else:
        result += [
            (source(name, body=ALTERNATIVE, refinement="true", post="true"), True, None),
            (source(name, members=["Critical = 12", "Low = 9", "Medium = 18", "High = 2", "Other = 90"],
                    underlying="byte"), True, None),
            (source(name, signature="func IsUrgent public (this Priority:value) → bool",
                    body=BODY.replace("self", "value")), True, None),
            (source(name, refinement=" || ".join(f"# == Priority.{member}" for member in MEMBERS[name])), True, None),
            (source(name, refinement="# == #"), True, None),
            (source(name, body=False), False, "Expected exactly one native Priority enum extension"),
            (source(name, body=False) + "  module PriorityExtensions\n", False, "Expected exactly one native IsUrgent"),
            (source(name).replace("func IsUrgent", "func Other"), False, "Expected exactly one native IsUrgent"),
            (source(name, signature="func IsUrgent private (this Priority:self) → bool", row=""), False, "Wrong native public bool"),
            (source(name, signature="func IsUrgent public (this Priority:self) → int", body="return 1"), False, "Wrong native public bool"),
            (source(name, signature="func IsUrgent public (this Priority:self, int:x) → bool"), False, "Wrong native public bool"),
            (source(name, signature="func IsUrgent public (this int:self) → bool", body="return true"), False, "Wrong native public bool"),
            (source(name, container="OtherExtensions", signature="func IsUrgent public (this Other:self) → bool",
                    body="return true", extra="  enum Other public\n    One\n"), False, "Expected exactly one native Priority enum extension"),
            (source(name, body=False) + "  func IsUrgent public (Priority:self) → bool\n    !\n    " + BODY + "\n",
             False, "Expected exactly one native Priority enum extension"),
            (source(name, body=""), False, "(CS0161)"),
            (source(name, body="return true"), False, "IsUrgent(Priority.Low) returned True; expected False."),
            (source(name, body="return false"), False, "IsUrgent(Priority.High) returned False; expected True."),
            (source(name, body="return self == Priority.High"), False, "IsUrgent(Priority.Critical) returned False; expected True."),
            (source(name, body="return self == Priority.Critical"), False, "IsUrgent(Priority.High) returned False; expected True."),
            (source(name, body="return self == Priority.Medium || self == Priority.High"), False, "IsUrgent(Priority.Medium) returned True; expected False."),
            (source(name, refinement="false"), False, "Violation of inline refinement for parameter 'self'"),
            (source(name, post="false"), False, "Postcondition failed: false"),
            (source(name, refinement="# != Priority.Low"), False, "Violation of inline refinement for parameter 'self'"),
        ]
        for member in ("Low", "Medium", "High", "Critical"):
            result.append((source(name, refinement=f"# != Priority.{member}"), False, "Violation of inline refinement for parameter 'self'"))
    return result


class EnumVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    count_lock = Lock()

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real enum verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, deadline=None):
        with tempfile.TemporaryDirectory(prefix="calor-enum-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Enums.calr").write_bytes(text.encode("utf-8"))
            configuration = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            configuration.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            configuration.update(env or {})
            timeout = 135
            if deadline is not None:
                timeout = min(timeout, deadline - time.monotonic())
                if timeout <= 0:
                    raise RuntimeError("Enum compatibility exceeded its overall deadline.")
                configuration["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(120, timeout))
            result = subprocess.run(
                [str(HERE / "tasks/enums" / TASKS[name] / "verify.sh"), str(workspace)],
                env=configuration, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)
            with self.count_lock:
                type(self).entry_points_executed += 1
            self.assertEqual(result.returncode == 0, expected, result.stdout)
            if expected:
                self.assertIn(f"Verification passed: {name}; native public enum and {len(MEMBERS[name])} reflected CLR members", result.stdout)
                if name == "Priority":
                    self.assertIn("native/reflected extension and 4 named-value runtime cases.", result.stdout)
            if detail:
                self.assertIn(detail, result.stdout)
            return result.stdout

    def test_native_members_values_and_extension_behavior(self):
        for name in TASKS:
            for index, (text, expected, detail) in enumerate(cases(name)):
                with self.subTest(name=name, index=index):
                    self.verify(name, text, expected, detail=detail)

    def test_interop_decoys_and_ambiguity(self):
        def converted(csharp):
            with tempfile.TemporaryDirectory(prefix="calor-enum-conversion-") as directory:
                work = Path(directory)
                (work / "Enums.cs").write_text(csharp, encoding="utf-8")
                configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
                cli = COMPILER_ROOT / "src/Calor.Compiler/bin" / configuration / "net10.0/calor.dll"
                subprocess.run(["dotnet", str(cli), "convert", "Enums.cs", "-o", "Enums.calr", "--validate"],
                               cwd=work, check=True, timeout=120, stdout=subprocess.PIPE)
                return (work / "Enums.calr").read_bytes().decode("utf-8")

        for name in TASKS:
            members = ", ".join(MEMBERS[name])
            self.verify(name, converted(f"public enum {name} {{ {members}\n#if EXTRA\n, Optional\n#endif\n}}\n"),
                        False, detail="Expected exactly one native module enum")
            enum = source(name, body=False)
            self.verify(name, enum + enum.split("\n", 1)[1], False, detail="(CS0101)")
        header = "public enum Priority { Low, Medium, High, Critical }\npublic static class PriorityExtensions {\n"
        method = "public static bool IsUrgent(this Priority p) => p == Priority.High || p == Priority.Critical"
        self.verify("Priority", converted(header + method + ";\n#if EXTRA\n}\npublic static class Other {\n#endif\n}\n"),
                    False, detail="Expected exactly one native Priority enum extension")
        self.verify("Priority", converted(header + method + "\n#if EXTRA\n || p == Priority.Low\n#endif\n;\n}\n"),
                    False, detail="Expected exactly one native IsUrgent")
        second = "  module OtherExtensions\n    func IsUrgent public (this Priority:p) → bool\n      !\n      return true\n"
        self.verify("Priority", source("Priority") + second, False, detail="Expected exactly one native Priority enum extension")

    def test_explicit_receiver_and_clr_namespace(self):
        self.verify("Priority", source("Priority").replace("module Enums Enums block", "module FileLabel"))
        self.verify("Priority", source("Priority", container="Urgency"))
        self.verify("Status", source("Status", visibility="internal"), False, detail="Native enum Status must be public.")
        self.verify("Priority", source("Priority").replace("this Priority:self", "Priority:self"),
                    False, detail="Wrong native public bool")

    def test_input_runtime_and_selected_prerequisite_failures(self):
        for name in TASKS:
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, "invalid source", False, detail="Calor compilation failed")
        self.verify("Priority", source("Priority", row="! throw", body='throw "enum runtime failure"'),
                    False, detail="System.Exception: enum runtime failure")
        self.verify("Priority", source("Priority", body="while true\n  continue\nreturn true"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="timeout")
        self.verify("Status", source("Status"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, detail="timeout")
        for configuration in ("", "..", "../Debug"):
            self.verify("Status", source("Status"), False,
                        env={"CALOR_COMPILER_CONFIGURATION": configuration}, detail="CALOR_COMPILER_CONFIGURATION")
        self.verify("Status", source("Status"), False,
                    env={"CALOR_COMPILER_ROOT": ""}, detail="CALOR_COMPILER_ROOT")
        with tempfile.TemporaryDirectory(prefix="calor-enum-selected-") as temporary:
            arm = Path(temporary)
            self.verify("Status", source("Status"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected compiler dependency missing")
            relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            output = self.verify("Status", source("Status"), env={"CALOR_COMPILER_ROOT": str(arm)})
            self.assertIn(str(arm / relative / "calor.dll"), output)
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[os.sys.platform]
            (arm / relative / native).write_bytes(b"not a native Z3 library")
            self.verify("Status", source("Status"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Verifier command exited")
            (arm / relative / native).unlink()
            self.verify("Status", source("Status"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected compiler dependency missing")


def run_compatibility(old, current, deadline, archived):
    test = EnumVerifierTests()
    before = test.entry_points_executed
    old_cases = {name: [(archived.historical_syntax(text), expected, detail)
                        for text, expected, detail in archived.cases(name)] for name in TASKS}
    for name in TASKS:
        test.assertEqual([ok for _, ok, _ in cases(name)], [ok for _, ok, _ in old_cases[name]])
    for arm, root, historical in (("v0.29", old, True), ("current", current, False)):
        batch = [(name, index, case) for name in TASKS
                 for index, case in enumerate(old_cases[name] if historical else cases(name))]
        configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
        image = root.resolve() / "src/Calor.Compiler/bin" / configuration / "net10.0/calor.dll"

        def execute(item):
            name, index, (text, expected, detail) = item
            output = test.verify(name, text, expected, env={"CALOR_COMPILER_ROOT": str(root)},
                                 detail=detail, deadline=deadline)
            if [line for line in output.splitlines() if line.startswith("Selected compiler:")] != [f"Selected compiler: {image}"]:
                raise RuntimeError("Enum compatibility did not report its selected compiler arm:\n" + output)
            return f"{arm} {name} {index}: {'passed' if expected else 'rejected'}"

        with ThreadPoolExecutor(max_workers=2) as workers:
            for offset in range(0, len(batch), 2):
                for verdict in workers.map(execute, batch[offset:offset + 2]):
                    print(verdict)
    test.verify("Status", old_cases["Status"][0][0], False,
                env={"CALOR_COMPILER_ROOT": str(current)}, detail="Calor0006 Legacy section marker", deadline=deadline)
    expected_count = 2 * sum(len(cases(name)) for name in TASKS) + 1
    count = test.entry_points_executed - before
    if expected_count != 127 or count != expected_count:
        raise RuntimeError(f"Expected exactly 127 actual old/current enum controls, got {count}.")
    print("Compatibility passed: 127 actual old/current enum entry-point controls.")


if __name__ == "__main__":
    unittest.main()
