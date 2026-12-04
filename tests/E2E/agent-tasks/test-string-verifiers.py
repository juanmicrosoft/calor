#!/usr/bin/env python3
"""Original str-001..005 prompts: real entrypoints, disposable native 0.30 source strings."""

from concurrent.futures import ThreadPoolExecutor
import importlib.util
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import threading
import time
import unittest


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
spec = importlib.util.spec_from_file_location("string_process", HERE / "lib/verify-logic.py")
ENGINE = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ENGINE)
BUILDER = "System.Text.StringBuilder"
GREETING = (f"let {BUILDER}:builder = new {BUILDER}()\nbuilder.Append(\"Hello, \")\n"
            "builder.Append(name)\nbuilder.Append(\"!\")\nreturn builder.ToString()")
REGEX = "System.Text.RegularExpressions.Regex.IsMatch"
TASKS = {
    "str001": ("01_length_upper_lower", "StringLength", "string:s", "int", "return s.Length"),
    "str002": ("02_contains_starts_ends", "StringContains", "string:s, string:sub", "bool", "return s.Contains(sub)"),
    "str003": ("03_char_operations", "GetFirstChar", "string:s", "char", "return s[0]"),
    "str004": ("04_regex_operations", "IsValidEmail", "string:email", "bool", f'return {REGEX}(email, "@")'),
    "str005": ("05_stringbuilder_operations", "BuildGreeting", "string:name", "string", GREETING),
}
COUNTS = {"str001": 23, "str002": 529, "str003": 22, "str004": 23, "str005": 23}
ROWS = {"str005": "! alloc, mut"}
REQUIRED = "#.Length > 0"
ALTERNATIVES = {
    "str001": "let int:size = s.Length\nreturn size",
    "str002": "let bool:found = s.Contains(sub)\nreturn found",
    "str003": "let char:first = s[0]\nreturn first",
    "str004": f'let string:pattern = "@"\nreturn {REGEX}(email, pattern)',
    "str005": (f"let {BUILDER}:builder = new {BUILDER}()\nlet {BUILDER}:first = builder.Append(\"Hello, \")\n"
               f"let {BUILDER}:second = first.Append(name)\nlet {BUILDER}:last = second.Append(\"!\")\n"
               "return last.ToString()"),
}
WRONG = {"str001": "return 0", "str002": "return false", "str003": "return 'x'",
         "str004": "return false", "str005": 'return "Hello, !"'}
DECOYS = {
    "str001": "let int:unused = s.Length\nreturn System.Linq.Enumerable.Count(s)",
    "str002": "let bool:unused = s.Contains(sub)\nreturn s.IndexOf(sub, System.StringComparison.Ordinal) >= 0",
    "str003": "let char:unused = s[0]\nreturn System.Linq.Enumerable.First(s)",
    "str004": f'let bool:unused = {REGEX}(email, "@")\nreturn email.Contains("@")',
    "str005": (f'let {BUILDER}:unused = new {BUILDER}().Append("Hello, ").Append(name).Append("!")\n'
               'return "Hello, " + name + "!"'),
}
DECISIONS = {
    "str002": (
        "if s.Contains(sub)\n  return true\nreturn false",
        "return !s.Contains(sub) ? false : true",
        "let bool:found = s.Contains(sub)\nif found\n  return true\nreturn false",
    ),
    "str004": (
        f'if {REGEX}(email, "@")\n  return true\nreturn false',
        f'return !{REGEX}(email, "@") ? false : true',
        f'let bool:found = {REGEX}(email, "@")\nif found\n  return true\nreturn false',
    ),
}
TAUTOLOGICAL_BRANCH = "if s.Length >= 0\n  return System.Linq.Enumerable.Count(s)\nreturn 0"
DEFAULT = object()


def source(profile, *, body=None, contracts="", refinement=DEFAULT, effects=None, module="Calculator", clr_types=False):
    """Native module text; refinement constrains the first parameter and contracts follow the row."""
    _, name, parameters, output, original = TASKS[profile]
    if clr_types:
        parameters = parameters.replace("string:", "System.String:")
        output = {"int": "System.Int32", "bool": "System.Boolean", "char": "System.Char", "string": "System.String"}[output]
    if refinement is DEFAULT:
        refinement = REQUIRED if profile == "str003" else None
    if refinement is not None:
        first, separator, rest = parameters.partition(",")
        parameters = f"{first} | ({refinement}){separator}{rest}"
    row = ROWS.get(profile, "!") if effects is None else effects
    lines = ([row] if row else []) + contracts.splitlines() + (original if body is None else body).splitlines()
    return (f"module {module}\n  func {name} ({parameters}) → {output}\n"
            + "".join("    " + line + "\n" for line in lines))


def cases(profile):
    _, name, _, output, _ = TASKS[profile]
    text = source(profile)
    function = text[text.index("  func "):]
    unrelated = function.replace(f"func {name} (", "func Decoy (")
    equivalent = "!(#.Length <= 0)" if profile == "str003" else "true"
    controls = [
        (text, True, None),
        (source(profile, body=ALTERNATIVES[profile], refinement=equivalent), True, None),
        (source(profile, module="Label Text.Samples", clr_types=True), True, None),
        (text.replace(f"func {name} (", f"func {name} private (").replace(f"    {ROWS.get(profile, '!')}\n", ""),
         False, "Wrong public string signature"),
        (source(profile, body=WRONG[profile], refinement=None).replace("string:", "int:", 1),
         False, "Wrong public string signature"),
        (source(profile, body=WRONG[profile]), False, f"Wrong string behavior for {name}("),
        (source(profile, refinement="false"), False, "Missing/wrong string preconditions"),
        (source(profile, body=WRONG[profile]) + unrelated, False, f"Wrong string behavior for {name}("),
        ("// " + text.replace("\n", " ") + "\nmodule Calculator\n", False, "Expected exactly one"),
        (text + function, False, "Duplicate signature"),
        (source(profile, body=DECOYS[profile]), False,
         "Required native string operation" if profile == "str005" else "String coupling failed"),
        (source(profile, refinement="#.Length >= 0") if profile == "str003"
         else source(profile, refinement="true", contracts="=> false"),
         False, "Missing/wrong string preconditions" if profile == "str003" else "String postconditions"),
    ]
    if profile == "str003":
        controls.append((source(profile, refinement="0 != #.Length"), True, None))
    for body in DECISIONS.get(profile, ()):
        controls.append((source(profile, body=body), True, None))
    if profile == "str001":
        controls.append((source(profile, body=TAUTOLOGICAL_BRANCH), False, "String coupling failed"))
    return controls


class StringVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    lock = threading.Lock()

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real string verify.sh controls.")

    def verify(self, profile, text, expected=True, *, env=None, detail=None, deadline=None, prerequisite=False):
        with tempfile.TemporaryDirectory(prefix="calor-string-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Calculator.calr").write_text(text, encoding="utf-8")
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            environment.update(env or {})
            end = time.monotonic() + 135
            if deadline is not None:
                end = min(deadline, time.monotonic() + 120)
                environment["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(end - time.monotonic())
            command = [str(HERE / "tasks/string-operations" / TASKS[profile][0] / "verify.sh"), str(workspace)]
            try:
                output = ENGINE.run(command, HERE, end, env=environment)
                passed = True
            except RuntimeError as error:
                output = str(error)
                if (not output.startswith("Verifier command exited 1:\n")
                        or any(code != "1" for code in re.findall(r"Verifier command exited (-?\d+)", output))
                        or not prerequisite and ENGINE.ADVANCED_INFRASTRUCTURE.search(output)):
                    raise
                passed = False
            self.assertEqual(passed, expected, output)
            compiler = (Path(environment["CALOR_COMPILER_ROOT"]).resolve() / "src/Calor.Compiler/bin"
                        / environment.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll")
            identity = f"Selected compiler: {compiler}"
            if not prerequisite and text is not None:
                self.assertEqual([line for line in output.splitlines() if re.search(r"Selected\s+compiler\b", line, re.I)],
                                 [identity], output)
            if expected:
                ENGINE.check_advanced_success(output, identity)
                self.assertIn(f"Verification passed: {TASKS[profile][1]}; exact native/CLR signatures, "
                              f"{COUNTS[profile]} runtime cases and native return coupling.", output)
                self.assertIn("finite non-null CLR UTF-16 cases, not a universal body proof", output)
            if detail:
                self.assertIn(detail, output)
            with self.lock:
                type(self).entry_points_executed += 1
            return output

    def test_shared_original_prompt_controls(self):
        for profile in TASKS:
            for text, expected, detail in cases(profile):
                with self.subTest(profile=profile, expected=expected, detail=detail):
                    self.verify(profile, text, expected, detail=detail)

    def test_native_coupling_and_decoys(self):
        for profile in TASKS:
            self.verify(profile, None, False, detail="Input missing")
            self.verify(profile, source(profile, body=""), False, detail="CS0161")
        self.verify("str002", source("str002", body=DECOYS["str002"]), False, detail="String coupling failed")
        self.verify("str004", source("str004", body=DECOYS["str004"]), False, detail="String coupling failed")
        self.verify("str005", source("str005", body=DECOYS["str005"]), False,
                    detail="Required native string operation ToString missing.")
        self.verify("str001", source("str001", body=DECOYS["str001"]),
                    False, detail="String coupling failed")
        self.verify("str003", source("str003", body=DECOYS["str003"]), False, detail="String coupling failed")
        self.verify("str003", source("str003", body="let char:unused = s[0]\nreturn 'x'"), False,
                    detail="Wrong string behavior for GetFirstChar(")
        self.verify("str004", source("str004", body=f'return {REGEX}(email, "^.+@.+\\\\..+$")'), False,
                    detail="Wrong string behavior for IsValidEmail(")
        self.verify("str004", source("str004", body=f'return {REGEX}(email, "[@]")'),
                    False, detail="Required native string operation")
        self.verify("str003", source("str003", body="return s[1]"), False, detail="IndexOutOfRangeException")
        self.verify("str005", source("str005", body=GREETING.replace('"Hello, "', '"Hi, "')), False,
                    detail="Wrong string behavior for BuildGreeting(")
        self.verify("str005", source("str005", body=GREETING.replace(
            'builder.Append(name)\nbuilder.Append("!")', 'builder.Append("!")\nbuilder.Append(name)')), False,
            detail="Wrong string behavior for BuildGreeting(")
        self.verify("str005", source("str005", body=f'let {BUILDER}:builder = new {BUILDER}("Hello, ")\n'
                    'return builder.Append(name).Append("!").ToString()'), False, detail="StringBuilder coupling failed")
        self.verify("str005", source("str005", body=f'let {BUILDER}:dead = new {BUILDER}().Append("Hello, ")\n'
                    f'let {BUILDER}:builder = new {BUILDER}("Hello, ")\nlet {BUILDER}:a = builder.Append(name)\n'
                    f'let {BUILDER}:b = builder.Append("!")\nreturn builder.ToString()'), False,
                    detail="StringBuilder coupling failed")
        self.verify("str001", source("str001", body="return s.Length + (s.Length - s.Length)"),
                    False, detail="Ambiguous native string expression mapping")
        self.verify("str001", source("str001", body="let int:l = s.Length\nlet int:square = l * l\n"
                    "if l == 0\n  return 0\nreturn square / s.Length"), False, detail="counterfactual runtime failed")
        self.verify("str001", source("str001", body=TAUTOLOGICAL_BRANCH),
                    False, detail="String coupling failed")

    def test_equivalent_native_and_bcl_forms(self):
        self.verify("str001", source("str001", body="let System.String:input = s\nreturn input.Length"))
        self.verify("str002", source("str002", body="return s.Contains(sub, System.StringComparison.Ordinal)"))
        self.verify("str004", source("str004", body=f'let string:pattern = "@"\nreturn {REGEX}(email, pattern)',
                                     module="Label Text.Samples block"))
        self.verify("str005", source("str005", body=f"let {BUILDER}:b = new {BUILDER}(64)\n"
                    'b.Append("Hello, ")\nb.Append(name)\nb.Append("!")\nreturn b.ToString()'))
        self.verify("str003", source("str003", refinement="#.Length >= 1 && true", contracts="=> true"))
        self.verify("str001", source("str001", body="if s.Length == 0\n  return 0\nreturn s.Length"))
        self.verify("str001", source("str001", body="let string:value = s\nlet string:alias = value\nreturn alias.Length"))
        self.verify("str005", source("str005", body=f'let {BUILDER}:scratch = new {BUILDER}().Append("unrelated")\n'
                    + GREETING))

    def test_exact_native_and_clr_types(self):
        for profile, (_, _, parameters, output, original) in TASKS.items():
            self.verify(profile, source(profile).replace(f") → {output}\n", ") → object\n"),
                        False, detail="Wrong public string signature")
            # A null guard keeps the nullable parameter from failing nullability analysis before the signature check.
            first = parameters.split(":")[1].split(",")[0]
            refinement = "# != null && #.Length > 0" if profile == "str003" else None
            nullable = source(profile, body=f"if {first} == null\n  {WRONG[profile]}\n{original}", refinement=refinement)
            self.verify(profile, nullable.replace("string:", "string?:", 1), False, detail="Wrong public string signature")

    def test_contract_domain_and_fail_closed_unmodeled_predicates(self):
        domain, unmodeled = "Missing/wrong string preconditions", "Unmodeled string contract operand"
        for refinement, contracts, detail in ((None, "", domain), ("#.Length >= 0", "", domain),
                                              ("#.Length > 1", "", domain),
                                              ("#.Length > 0 && #.Length < 100", "", domain), ("false", "", domain),
                                              (REQUIRED, "=> false", "String postconditions"),
                                              (REQUIRED, "=> result == s[0]", unmodeled),
                                              ("#.Length + 1 > 1", "", unmodeled)):
            self.verify("str003", source("str003", refinement=refinement, contracts=contracts), False, detail=detail)
        self.verify("str003", source("str003", refinement="0 < #.Length"))
        for profile in ("str001", "str002", "str004", "str005"):
            self.verify(profile, source(profile, refinement=REQUIRED), False, detail=domain)
        self.verify("str001", source("str001", refinement="# != null"), False, detail=unmodeled)

    def test_native_selection_and_deadlines(self):
        self.verify("str001", source("str001"), False, env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"},
                    detail="Verifier timeout", prerequisite=True)
        self.verify("str001", source("str001", body="while true\n  continue\nreturn s.Length"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="Verifier timeout", prerequisite=True)
        self.verify("str002", source("str002"), False, env={"CALOR_COMPILER_CONFIGURATION": "../Debug"},
                    detail="CALOR_COMPILER_CONFIGURATION", prerequisite=True)
        with tempfile.TemporaryDirectory(prefix="calor-string-native-arm-") as temporary:
            arm = Path(temporary)
            self.verify("str001", source("str001"), False, env={"CALOR_COMPILER_ROOT": str(arm)},
                        detail="Selected compiler dependency missing", prerequisite=True)
            configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
            relative = Path("src/Calor.Compiler/bin") / configuration / "net10.0"
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            (arm / relative / native).write_bytes(b"invalid native asset")
            for profile in TASKS:
                output = self.verify(profile, source(profile), False, env={"CALOR_COMPILER_ROOT": str(arm)}, prerequisite=True)
                self.assertRegex(output, r"System\.(?:DllNotFound|BadImageFormat)Exception:")


def run_compatibility(old, current, deadline, archived):
    test = StringVerifierTests()
    before = test.entry_points_executed
    native = [(profile, text, ok, reason) for profile in TASKS for text, ok, reason in cases(profile)]
    if (len(native) != 68 or [(p, ok) for p, _, ok, _ in native] != [(p, ok) for p, _, ok, _ in archived]):
        raise RuntimeError("Native string controls changed the original profile/verdict sequence.")
    for label, root, controls in (("v0.29", old, archived), ("current", current, native)):
        def execute(control):
            profile, text, ok, reason = control
            test.verify(profile, text, ok, env={"CALOR_COMPILER_ROOT": str(root)}, detail=reason, deadline=deadline)
            return f"{label} {profile}: {'passed' if ok else 'rejected'}"
        with ThreadPoolExecutor(max_workers=2) as workers:
            for verdict in workers.map(execute, controls):
                print(verdict, flush=True)
    original = next(text for profile, text, ok, _ in archived if profile == "str003" and ok)
    test.verify("str003", original, False, env={"CALOR_COMPILER_ROOT": str(current)},
                detail="Calor0006 Legacy section marker", deadline=deadline)
    if test.entry_points_executed - before != 137:
        raise RuntimeError("Expected exactly 137 actual old/current string entrypoint controls.")
    print("Compatibility passed: 137 actual old/current string entry-point controls.")


if __name__ == "__main__":
    result = unittest.main(exit=False).result
    if not result.wasSuccessful():
        sys.exit(1)
    if sys.argv[1:] in ([], ["-v"]) and StringVerifierTests.entry_points_executed != 135:
        raise SystemExit("Expected exactly 135 actual current string entrypoint controls.")
