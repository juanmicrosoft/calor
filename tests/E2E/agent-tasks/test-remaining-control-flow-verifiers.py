#!/usr/bin/env python3
"""Real cf-005..008 controls. Finite behavior checks are not universal proofs."""

from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import runpy
import shutil
import sys
import tempfile
from threading import Lock
import time
import unittest


HERE = Path(__file__).resolve().parent
run_control = runpy.run_path(str(HERE / "test-control-flow-verifiers.py"))["run_control"]
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASK_NAMES = {
    "Max": "05_if_arrow", "GradeToLetter": "06_nested_conditionals",
    "PrintEvenNumbers": "07_loop_with_conditional", "PrintDictionary": "08_foreach_dictionary",
}
FILES = {"Max": "Calculator.calr", "GradeToLetter": "Calculator.calr",
         "PrintEvenNumbers": "Effects.calr", "PrintDictionary": "Collections.calr"}
GRADE_DOMAIN = "# >= 0 && # <= 100"
SIGNATURES = {
    "Max": "func Max (int:a, int:b) → int",
    "GradeToLetter": f"func GradeToLetter (int:grade | ({GRADE_DOMAIN})) → int",
    "PrintEvenNumbers": "func PrintEvenNumbers () → void",
    "PrintDictionary": "func PrintDictionary (Dictionary<string,int>:items) → void",
}
GRADE_EXPRESSION = "grade >= 90 ? 4 : (grade >= 80 ? 3 : (grade >= 70 ? 2 : (grade >= 60 ? 1 : 0)))"
GRADE_INDEPENDENT = "return Math.Clamp(grade / 10 - 5, 0, 4)"
EVEN_CONSTANTS = "".join(f"Console.WriteLine({value})\n" for value in (2, 4, 6, 8, 10)).rstrip()
GENERATED_CSHARP_FAILURE = "let int:failure = 1 / 0"
# An else body holding only an if is not native, so nesting lives in each then branch.
BODIES = {
    "Max": "if a >= b\n  return a\nelse\n  return b",
    "GradeToLetter": (
        "if grade < 90\n  if grade < 80\n    if grade < 70\n      if grade < 60\n        return 0\n"
        "      else\n        return 1\n    else\n      return 2\n  else\n    return 3\nelse\n  return 4"
    ),
    "PrintEvenNumbers": "for number from 1 to 10 step 1\n  if number % 2 == 0\n    Console.WriteLine(number)",
    "PrintDictionary": "each key, value in items\n  Console.WriteLine(key)\n  Console.WriteLine(value)",
}
PRINT_ACTUAL = (
    "  func PrintActual (Dictionary<string,int>:dictionary) → void\n"
    "    ! cw\n    each k, v in dictionary\n      Console.WriteLine(k)\n      Console.WriteLine(v)\n"
)


def grade_signature(predicate):
    """GradeToLetter with a refinement predicate on grade, or no refinement for None."""
    refinement = "" if predicate is None else f" | ({predicate})"
    return f"func GradeToLetter (int:grade{refinement}) → int"


def indent(body):
    return "  " + body.replace("\n", "\n  ")


def source(name, body=None, signature=None, contracts=None, effect=None):
    """effect=None keeps the task row (`! cw`, or pure `!`); False omits it. contracts are header lines."""
    if effect is None:
        effect = "cw" if name.startswith("Print") else ""
    lines = [] if effect is False else ["!" + (f" {effect}" if effect else "")]
    lines.extend((contracts or "").splitlines())
    lines.extend((BODIES[name] if body is None else body).splitlines())
    module = FILES[name].removesuffix(".calr")
    return f"module {module}\n  {signature or SIGNATURES[name]}\n" + "".join(
        "    " + line + "\n" for line in lines
    )


class RemainingControlFlowTests(unittest.TestCase):
    entry_points_executed = 0
    count_lock = Lock()

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real cf-005..008 verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, deadline=None, prerequisite=False):
        with tempfile.TemporaryDirectory(prefix="calor-remaining-cf-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / FILES[name]).write_text(text, encoding="utf-8")
            configuration = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            configuration.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            configuration.update(env or {})
            output = run_control(
                [str(HERE / "tasks/control-flow" / TASK_NAMES[name] / "verify.sh"), str(workspace)],
                configuration, expected, has_input=text is not None, deadline=deadline, detail=detail, prerequisite=prerequisite)
            if expected:
                self.assertIn(f"Verification passed: {name};", output)
                self.assertIn({"Max": "121 runtime cases.", "GradeToLetter": "101 runtime cases.",
                               "PrintEvenNumbers": "exact stdout.", "PrintDictionary": "5 dictionary cases."}[name], output)
            with self.count_lock:
                type(self).entry_points_executed += 1
            return output

    def test_equivalent_native_implementations_and_signatures(self):
        for name in TASK_NAMES:
            self.verify(name, source(name))
            self.verify(name, "// harmless formatting\n" + source(name).replace(f"func {name} ", f"func {name} public "))
        self.verify("Max", source("Max", body="return a > b ? a : b"))
        self.verify("Max", source("Max", body="return Math.Max(a, b)"))
        self.verify("Max", source("Max", contracts="=> result >= a\n=> result >= b"))
        self.verify("GradeToLetter", source("GradeToLetter", body=f"return {GRADE_EXPRESSION}"))
        self.verify("GradeToLetter", source("GradeToLetter", body=f"let int:category = {GRADE_EXPRESSION}\nreturn category"))
        self.verify("GradeToLetter", source("GradeToLetter", body=(
            "var int:category = 0\nif grade >= 60\n  if grade >= 90\n    set category 4\n"
            "  else if grade >= 80\n    set category 3\n  else if grade >= 70\n    set category 2\n"
            "  else\n    set category 1\nreturn category")))
        self.verify("GradeToLetter", source("GradeToLetter", body=(
            "if grade >= 90\n  return 4\nelse\n  if grade >= 80\n    return 3\n"
            "  return grade >= 70 ? 2 : (grade >= 60 ? 1 : 0)")))
        self.verify("PrintEvenNumbers", source("PrintEvenNumbers", effect="cw,cr").replace(
            "Console.WriteLine(number)", "System.Console.WriteLine(number)"))
        self.verify("PrintEvenNumbers", source("PrintEvenNumbers", body=(
            "for number from 1 to 10 step 1\n  if !(number % 2 == 0)\n    continue\n  Console.WriteLine(number)")))
        self.verify("PrintEvenNumbers", source("PrintEvenNumbers", body=(
            "for number from 1 to 10 step 1\n  if number % 2 == 1\n    let int:unused = number\n"
            "  else\n    Console.WriteLine(number)")))
        self.verify("PrintDictionary", source("PrintDictionary").replace("items", "lookup"))
        self.verify("PrintDictionary", source("PrintDictionary", signature=SIGNATURES["PrintDictionary"].replace(
            "Dictionary<string,int>", "System.Collections.Generic.Dictionary<string,int>")))
        self.verify("PrintDictionary", source("PrintDictionary", body='each k, v in items\n  Console.WriteLine(k + ": " + v)'))
        self.verify("PrintDictionary", source("PrintDictionary", body='each k, v in items\n  Console.WriteLine(v + " = " + k)'))
        self.verify("PrintDictionary", source("PrintDictionary", body=(
            'each k, v in items\n  Console.WriteLine("Key: " + k + ", Value: " + v)')))
        self.verify("PrintDictionary", source("PrintDictionary", body=(
            'each k, v in Enumerable.Reverse(items)\n  Console.WriteLine(k + ", " + v)')))

    def test_missing_private_comment_only_wrong_signatures(self):
        for name in TASK_NAMES:
            self.verify(name, source(name).replace(f"func {name} ", "func Unrelated "), False,
                        detail="Expected exactly one")
            self.verify(name, "// " + " ".join(source(name).splitlines()) + "\nmodule Empty\n", False,
                        detail="Expected exactly one")
            self.verify(name, source(name, signature=SIGNATURES[name].replace(f"func {name} ", f"func {name} private "),
                                     effect=False), False, detail="Wrong public signature")
            self.verify(name, source(name, signature=SIGNATURES[name].replace("→ int", "→ long")
                                     if name in ("Max", "GradeToLetter") else SIGNATURES[name].replace("→ void", "→ int"),
                                     body="return 0"), False, detail="Wrong public signature")
        self.verify("Max", source("Max", signature=SIGNATURES["Max"].replace("int:a", "long:a")), False,
                    detail="Calor0202")
        self.verify("Max", source("Max").replace("int:a", "int:x").replace("a >= b", "x >= b").replace(
            "return a\n", "return x\n"), False, detail="Wrong public signature")
        self.verify("GradeToLetter", source("GradeToLetter").replace("grade", "mark"), False,
                    detail="Wrong public signature")
        self.verify("PrintEvenNumbers", source("PrintEvenNumbers", signature="func PrintEvenNumbers (int:x) → void"), False,
                    detail="Wrong public signature")
        for generic in ("Dictionary<string,long>", "Dictionary<int,int>", "List<int>"):
            # A list has no key/value pairs, so its variant iterates single items to reach the signature check.
            self.verify("PrintDictionary", source("PrintDictionary", signature=SIGNATURES["PrintDictionary"].replace(
                "Dictionary<string,int>", generic), body="each item in items\n  Console.WriteLine(item)"
                if generic.startswith("List") else None), False, detail="Wrong public signature")

    def test_grade_domain_refinements_and_all_boundaries(self):
        for predicate in (None, "# >= 0", "# <= 100", "true", "false", "# > 0 && # <= 100", "# >= 0 && # < 100",
                          "# >= -1 && # <= 101", GRADE_DOMAIN + " && # != 37"):
            self.verify("GradeToLetter", source("GradeToLetter", signature=grade_signature(predicate)), False,
                        detail="Missing/wrong preconditions")
        self.verify("GradeToLetter", source("GradeToLetter", contracts="=> false"), False,
                    detail="Postconditions exclude a required output")
        for threshold in (60, 70, 80, 90):
            self.verify("GradeToLetter", source("GradeToLetter", body=BODIES["GradeToLetter"].replace(
                f"grade < {threshold}", f"grade <= {threshold}")), False, detail="expected")
        for grade in (0, 59, 60, 69, 70, 79, 80, 89, 90, 100):
            self.verify("GradeToLetter", source("GradeToLetter", body=(
                f"if grade == {grade}\n  return 99\n" + BODIES["GradeToLetter"])), False, detail="expected")

    def test_max_signed_boundaries_and_distinct_logic_profile(self):
        for body in ("return a", "return b", "return 0 - a", "return 0"):
            # Negating int.MinValue overflows before a wrong result can be compared.
            self.verify("Max", source("Max", body=body), False,
                        detail="TargetInvocationException" if body == "return 0 - a" else "expected")
        # Control-flow Max admits no parameter refinement, so a narrowing precondition changes its public signature.
        for signature, contracts, detail in (
                ("func Max (int:a, int:b | (a > #)) → int", None, "Wrong public signature"),
                ("func Max (int:a | (false), int:b) → int", None, "Wrong public signature"),
                (None, "=> false", "Postconditions exclude a required output")):
            self.verify("Max", source("Max", signature=signature, contracts=contracts), False, detail=detail)
        for value in (-2147483648, -1, 0, 1, 2147483647):
            self.verify("Max", source("Max", body=f"if a == {value}\n  return 42\n" + BODIES["Max"]),
                        False, detail="expected")
        with tempfile.TemporaryDirectory(prefix="calor-distinct-max-") as temporary:
            (Path(temporary) / "Calculator.calr").write_text(source("Max"), encoding="utf-8")
            run_control([str(HERE / "tasks/logic-implementation/04_max/verify.sh"), temporary],
                        dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT)), False,
                        has_input=True, detail="Missing/weakened postconditions")

    def test_equivalent_grade_refinements(self):
        for predicate in ("0 <= # && # <= 100", "# <= 100 && # >= 0", "!(# < 0 || # > 100)"):
            self.verify("GradeToLetter", source("GradeToLetter", signature=grade_signature(predicate)))

    def test_native_constructs_effects_and_coupling(self):
        for name in ("GradeToLetter", "PrintEvenNumbers", "PrintDictionary"):
            independent = GRADE_INDEPENDENT if name == "GradeToLetter" else (
                EVEN_CONSTANTS if name == "PrintEvenNumbers" else 'Console.Write("")')
            unrelated = source(name).splitlines()[1:]
            unrelated[0] = unrelated[0].replace(f"func {name} ", "func Other ")
            self.verify(name, source(name, body=independent) + "\n".join(unrelated) + "\n", False,
                        detail="Required native control flow")
            self.verify(name, source(name, body="// " + " ".join(BODIES[name].splitlines()) + "\n" + independent),
                        False, detail="Required native control flow")
            if name.startswith("Print"):
                self.verify(name, source(name, effect=False), False, detail="Calor compilation failed")
                # The compiler's effect check (Calor0410) rejects these console writes before the verifier.
                for effect in ("", "cr"):
                    self.verify(name, source(name, effect=effect), False,
                                detail=f"Calor0410 Function '{name}' uses effect 'cw' but does not declare it")
        self.verify("GradeToLetter", source("GradeToLetter", body=GRADE_INDEPENDENT), False,
                    detail="Required native control flow")
        for body in (
            "if false\n" + indent(BODIES["GradeToLetter"]) + "\n" + GRADE_INDEPENDENT,
            "if true\n  if false\n    return 0\n" + GRADE_INDEPENDENT,
            "if true\n  if grade >= 60\n    let int:unused = 1\n" + GRADE_INDEPENDENT,
            f"let int:unused = {GRADE_EXPRESSION}\n" + GRADE_INDEPENDENT,
            GRADE_INDEPENDENT.replace("return ", "let int:actual = ", 1) + f"\nreturn true ? actual : ({GRADE_EXPRESSION})",
        ):
            self.verify("GradeToLetter", source("GradeToLetter", body=body), False,
                        detail="Control-flow coupling failed")
        for body in (
            "if false\n" + indent(BODIES["PrintEvenNumbers"]) + "\n" + EVEN_CONSTANTS,
            BODIES["PrintEvenNumbers"].replace("Console.WriteLine(number)", "let int:unused = number") + "\n" + EVEN_CONSTANTS,
            "for number from 1 to 10 step 1\n  if false\n    Console.WriteLine(number)\n  if number % 2 == 0\n"
            '    let int:unused = number\n  Console.Write(number % 2 == 0 ? number + "\\n" : "")',
            "for number from 2 to 10 step 2\n  if true\n    Console.WriteLine(number)",
            "for number from 1 to 10 step 1\n  if number == 2\n    Console.WriteLine(number)\n"
            '  Console.Write(number % 2 == 0 && !(number == 2) ? number + "\\n" : "")',
        ):
            self.verify("PrintEvenNumbers", source("PrintEvenNumbers", body=body), False,
                        detail="Control-flow coupling failed")
        self.verify("PrintEvenNumbers", source("PrintEvenNumbers", body=BODIES["PrintEvenNumbers"].replace(
            "for number from 1 to 10 step 1", "var int:number = 1\nwhile number <= 10") + "\n  set number number + 1"),
                    False, detail="Required native control flow")
        self.verify("PrintDictionary", source("PrintDictionary", body="if false\n" + indent(BODIES["PrintDictionary"])),
                    False, detail="Wrong dictionary output")
        for body in (
            "each k, v in items\n  let int:unused = v\nConsole.WriteLine(items)",
            "each k, v in items\n  if false\n    Console.WriteLine(k)\n    Console.WriteLine(v)",
        ):
            self.verify("PrintDictionary", source("PrintDictionary", body=body), False, detail="Wrong dictionary output")
        self.verify("PrintDictionary", source("PrintDictionary", body=(
            "each k, v in items\n  let int:unused = v\nPrintActual(items)")) + PRINT_ACTUAL, False,
                    detail="Control-flow coupling failed")
        self.verify("PrintDictionary", source("PrintDictionary", body=(
            "each k, v in Enumerable.Take(items, 1)\n  PrintActual(items)")) + PRINT_ACTUAL, False,
                    detail="Control-flow coupling failed")
        self.verify("PrintDictionary", source("PrintDictionary", effect="cw,mut", body=(
            "items.Clear()\n" + BODIES["PrintDictionary"])), False, detail="Wrong dictionary output")

    def test_exact_even_output_and_dictionary_pairing(self):
        for body in (
            BODIES["PrintEvenNumbers"].replace("from 1 to 10", "from 1 to 8"),
            BODIES["PrintEvenNumbers"].replace("from 1 to 10", "from 0 to 10"),
            BODIES["PrintEvenNumbers"].replace("number % 2 == 0", "number % 2 == 1"),
            BODIES["PrintEvenNumbers"].replace("Console.WriteLine(number)", "Console.WriteLine(2)"),
            BODIES["PrintEvenNumbers"] + '\nConsole.WriteLine("extra")',
        ):
            self.verify("PrintEvenNumbers", source("PrintEvenNumbers", body=body), False, detail="Wrong stdout")
        for body in (
            "each k, v in items\n  Console.WriteLine(k)",
            "each k, v in items\n  Console.WriteLine(v)",
            "each k, v in items\n  Console.WriteLine(k)\n  Console.WriteLine(0)",
            "each k, v in items\n  Console.WriteLine(k)\n  Console.WriteLine(v)\n  Console.WriteLine(k)\n"
            "  Console.WriteLine(v)",
            'each k, v in items\n  Console.WriteLine(k)\n  Console.WriteLine(v)\nConsole.WriteLine("extra")',
            "each k, v in items\n  if !(v == -2147483648)\n    Console.WriteLine(k)\n    Console.WriteLine(v)",
            "each k, v in items\n  Console.WriteLine(k)\n  Console.WriteLine(0 - v)",
            'each k, v in items\n  Console.WriteLine(k + "solo")\n  Console.WriteLine(v)',
        ):
            self.verify("PrintDictionary", source("PrintDictionary", body=body), False, detail="Wrong dictionary output")

    def test_invalid_inputs_compilation_runtime_and_timeout(self):
        for name in TASK_NAMES:
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, "", False, detail="Calor compilation failed")
            self.verify(name, "invalid source", False, detail="Calor compilation failed")
            self.verify(name, source(name, body="while true\n  continue\n" + BODIES[name]), False,
                        env={"CALOR_LOGIC_TIMEOUT_SECONDS": "8"}, detail="Verifier timeout", prerequisite=True)
        self.verify("PrintEvenNumbers", source("PrintEvenNumbers", body=BODIES["PrintEvenNumbers"]
                                              + "\n" + GENERATED_CSHARP_FAILURE), False,
                    detail="Generated C# failed compilation")
        self.verify("PrintEvenNumbers", source("PrintEvenNumbers", effect="cw,throw",
                                              body=BODIES["PrintEvenNumbers"] + '\nthrow "runtime failure"'),
                    False, detail="runtime failure")
        self.verify("PrintDictionary", source("PrintDictionary", body="each k, v in items\n  while true\n    Console.WriteLine(k)"),
                    False, detail="Excessive stdout")

    def test_selected_root_configuration_no_fallback(self):
        with tempfile.TemporaryDirectory(prefix="calor-remaining-selected-") as temporary:
            root = Path(temporary)
            relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
            for name in TASK_NAMES:
                self.verify(name, source(name), False, env={"CALOR_COMPILER_ROOT": str(root)},
                            detail="Selected compiler dependency missing", prerequisite=True)
            shutil.copytree(COMPILER_ROOT / relative, root / relative)
            self.verify("PrintDictionary", source("PrintDictionary"), env={"CALOR_COMPILER_ROOT": str(root)})
            self.verify("Max", source("Max"), False, env={"CALOR_COMPILER_ROOT": ""},
                        detail="not an empty path", prerequisite=True)
            for configuration in ("", "../Debug", "Debug/../../other"):
                self.verify("PrintDictionary", source("PrintDictionary"), False, env={
                    "CALOR_COMPILER_ROOT": str(root), "CALOR_COMPILER_CONFIGURATION": configuration,
                }, detail="within the selected compiler root", prerequisite=True)
            self.verify("Max", source("Max"), False, env={"CALOR_COMPILER_ROOT": str(root),
                                                        "CALOR_COMPILER_CONFIGURATION": "Absent"},
                        detail="Selected compiler dependency missing", prerequisite=True)
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            (root / relative / native).unlink()
            self.verify("PrintDictionary", source("PrintDictionary"), False, env={"CALOR_COMPILER_ROOT": str(root)},
                        detail="Selected compiler dependency missing", prerequisite=True)
            (root / relative / native).write_bytes(b"invalid native asset")
            output = self.verify("PrintDictionary", source("PrintDictionary"), False, env={"CALOR_COMPILER_ROOT": str(root)},
                                 detail="Exception:", prerequisite=True)
            self.assertRegex(output, r"System\.(?:DllNotFound|BadImageFormat)Exception:")
            (root / relative / "calor.dll").write_bytes(b"invalid assembly")
            self.verify("GradeToLetter", source("GradeToLetter"), False, env={"CALOR_COMPILER_ROOT": str(root)},
                        detail="MSB3246", prerequisite=True)


def compatibility_cases():
    """Native counterparts of the archived v0.29 compatibility inputs, in execution order.

    Each entry is (name, text, expected, detail, timeout). The timeout caps the verifier for the three
    PrintEvenNumbers failure controls and is None for every other entry.
    """
    spelled = {
        "Max": "func Max (System.Int32:a, System.Int32:b) → System.Int32",
        "GradeToLetter": f"func GradeToLetter (System.Int32:grade | ({GRADE_DOMAIN})) → System.Int32",
        "PrintEvenNumbers": SIGNATURES["PrintEvenNumbers"],
        "PrintDictionary": SIGNATURES["PrintDictionary"].replace(
            "Dictionary<string,int>", "System.Collections.Generic.Dictionary<string,int>"),
    }
    wrong = {
        "Max": SIGNATURES["Max"].replace("int:a", "long:a"),
        "GradeToLetter": SIGNATURES["GradeToLetter"].replace("int:grade", "long:grade"),
        "PrintEvenNumbers": "func PrintEvenNumbers (int:extra) → void",
        "PrintDictionary": SIGNATURES["PrintDictionary"].replace("Dictionary<string,int>", "Dictionary<string,long>"),
    }
    extras = {
        "Max": [
            (source("Max", body="return a > b ? a : b"), True, None),
            (source("Max", signature="func Max (int:a, int:b | (a > #)) → int"), False, "Wrong public signature"),
        ],
        "GradeToLetter": [
            (source("GradeToLetter", signature=grade_signature("0 <= # && # <= 100")), True, None),
            (source("GradeToLetter", signature=grade_signature("# > 0 && # <= 100")), False,
             "Missing/wrong preconditions"),
            (source("GradeToLetter", body="if true\n  if false\n    return 0\n" + GRADE_INDEPENDENT), False,
             "Control-flow coupling failed"),
            (source("GradeToLetter", body=f"return {GRADE_EXPRESSION}"), True, None),
            (source("GradeToLetter", body=BODIES["GradeToLetter"].replace("grade < 90", "grade <= 90")), False,
             "expected"),
            (source("GradeToLetter", signature=grade_signature(GRADE_DOMAIN)), True, None),
            (source("GradeToLetter", signature=grade_signature("# > 0 && # <= 100")), False,
             "Missing/wrong preconditions"),
            (source("GradeToLetter", signature=grade_signature("# >= 0 && # <= 101")), False,
             "Missing/wrong preconditions"),
        ] + [(source("GradeToLetter", signature=grade_signature(predicate)), False, "Missing/wrong preconditions")
             for predicate in (None, "false", "# >= 0", GRADE_DOMAIN + " && # != 37")],
        "PrintEvenNumbers": [
            (source("PrintEvenNumbers", effect=False), False, "Calor compilation failed"),
            (source("PrintEvenNumbers", body="for number from 2 to 10 step 2\n  if true\n    Console.WriteLine(number)"),
             False, "Control-flow coupling failed"),
            (source("PrintEvenNumbers", body=BODIES["PrintEvenNumbers"] + "\nConsole.WriteLine(12)"), False,
             "Wrong stdout"),
            (source("PrintEvenNumbers", body=(
                "for number from 1 to 10 step 1\n  if number % 2 == 1\n    continue\n  Console.WriteLine(number)")),
             True, None),
            (source("PrintEvenNumbers", body=BODIES["PrintEvenNumbers"].replace(
                "Console.WriteLine(number)", "let int:unused = number") + "\n" + EVEN_CONSTANTS), False,
             "Control-flow coupling failed"),
            (source("PrintEvenNumbers", body=(
                "for number from 1 to 10 step 1\n  if number == 2\n    Console.WriteLine(number)\n"
                '  Console.Write(number % 2 == 0 && !(number == 2) ? number + "\\n" : "")')), False,
             "Control-flow coupling failed"),
        ],
        "PrintDictionary": [
            (source("PrintDictionary").replace("items", "lookup"), True, None),
            (source("PrintDictionary", body='each k, v in items\n  Console.WriteLine(k + ": " + v)'), True, None),
            (source("PrintDictionary", body=(
                'each k, v in items\n  Console.WriteLine("Key: " + k + ", Value: " + v)')), True, None),
            (source("PrintDictionary", effect=False), False, "Calor compilation failed"),
            (source("PrintDictionary", body="each k, v in items\n  Console.WriteLine(k)\n  Console.WriteLine(0)"),
             False, "Wrong dictionary output"),
            (source("PrintDictionary", effect="cw,mut", body="items.Clear()\n" + BODIES["PrintDictionary"]), False,
             "Wrong dictionary output"),
            (source("PrintDictionary", body="each k, v in items\n  let int:unused = v\nPrintActual(items)")
             + PRINT_ACTUAL, False, "Control-flow coupling failed"),
        ],
    }
    cases = []
    for name in TASK_NAMES:
        common = [
            (source(name), True, None),
            (source(name, signature=spelled[name]), True, None),
            (source(name, signature=SIGNATURES[name].replace(f"func {name} ", f"func {name} private "), effect=False),
             False, "Wrong public signature"),
            (source(name, body="return 0" if name in ("Max", "GradeToLetter") else ""), False, None),
            (None, False, "Input missing"),
            ("", False, "Calor compilation failed"),
            (source(name, signature=wrong[name]), False, None),
        ]
        cases += [(name, text, expected, detail, None) for text, expected, detail in common + extras[name]]
    cases += [("PrintEvenNumbers", source("PrintEvenNumbers", body=body, effect=effect), False, detail, timeout)
              for body, effect, timeout, detail in (
                  ("while true\n  continue\n" + BODIES["PrintEvenNumbers"], "cw", "8", "timeout"),
                  (BODIES["PrintEvenNumbers"] + '\nthrow "runtime failure"', "cw,throw", "120", "runtime failure"),
                  (BODIES["PrintEvenNumbers"] + "\n" + GENERATED_CSHARP_FAILURE, "cw", "120",
                   "Generated C# failed compilation"))]
    return cases


def run_arm(test, arm, root, cases, deadline):
    def execute(case):
        name, text, expected, detail, timeout = case
        env = {"CALOR_COMPILER_ROOT": str(root)}
        if timeout is not None:
            env["CALOR_LOGIC_TIMEOUT_SECONDS"] = timeout
        test.verify(name, text, expected, env=env, detail="Verifier timeout" if detail == "timeout" else detail,
                    deadline=deadline, prerequisite=detail == "timeout")
        return None if timeout is not None else f"{arm} {name}: {'accepted' if expected else 'rejected'}"

    # Two controls at a time keep all 117 inside the shared 600-second deadline; output stays in order.
    with ThreadPoolExecutor(max_workers=2) as workers:
        for offset in range(0, len(cases), 2):
            for verdict in workers.map(execute, cases[offset:offset + 2]):
                if verdict:
                    print(verdict)


def run_compatibility(old, current, deadline, old_cases):
    """Run archived v0.29 inputs on `old` and their native counterparts on `current`; 117 controls."""
    test = RemainingControlFlowTests()
    before = RemainingControlFlowTests.entry_points_executed
    current_cases = compatibility_cases()
    test.assertEqual([(name, expected, timeout) for name, _, expected, _, timeout in old_cases],
                     [(name, expected, timeout) for name, _, expected, _, timeout in current_cases])
    run_arm(test, "v0.29", old, old_cases, deadline)
    run_arm(test, "current", current, current_cases, deadline)
    archived = next(text for name, text, *_ in old_cases if name == "PrintDictionary")
    test.verify("PrintDictionary", archived, False, env={"CALOR_COMPILER_ROOT": str(current)},
                detail="Calor0006 Legacy section marker", deadline=deadline)
    count = RemainingControlFlowTests.entry_points_executed - before
    if count != 117:
        raise RuntimeError(f"Expected 117 remaining control-flow compatibility entries, executed {count}.")
    print(f"Compatibility passed: {count} actual old/current cf-005..008 entry-point controls.")


if __name__ == "__main__":
    result = unittest.main(exit=False).result
    if not result.wasSuccessful():
        sys.exit(1)
    if sys.argv[1:] in ([], ["-v"]) and RemainingControlFlowTests.entry_points_executed != 161:
        raise SystemExit("Expected exactly 161 current remaining-control-flow entrypoints.")
