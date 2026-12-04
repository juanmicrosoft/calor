#!/usr/bin/env python3
"""Finite actual original ref-001..008 controls; no protected fixture edits."""

import importlib.util
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import time
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(HERE.parents[2]))).resolve()


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


ADMISSION = load("refactoring_admission", HERE / "test-carrier-pattern-verifiers.py")
PROCESS = ADMISSION.PROCESS
TASKS = {
    "ref001": ("01_extract_pure_function", "DoubleValue", "Impure.calr", "refactoring-impure"),
    "ref002": ("02_add_missing_effects", "ProcessAndLog", "Effects.calr", "effects-project"),
    "ref003": ("03_remove_unnecessary_effects", "JustCompute", "Impure.calr", "refactoring-impure"),
    "ref004": ("04_strengthen_postcondition", "AbsoluteValue", "Calculator.calr", "basic-calor-project"),
    "ref005": ("05_weaken_precondition", "SafeMultiply", "Calculator.calr", "basic-calor-project"),
    "ref006": ("06_fix_contract_violation", "Abs", "BuggyContracts.calr", "buggy-contracts"),
    "ref007": ("07_add_contracts_to_uncontracted", "NoContractAdd", "Impure.calr", "refactoring-impure"),
    "ref008": ("08_csharp_to_calor", "TryParseDigit", "Calculator.calr", "basic-calor-project"),
}
PLAIN = {"ref004": "int:x", "ref005": "int:a, int:b", "ref006": "int:x", "ref007": "int:x, int:y"}
BOUNDED = "(# >= -1000000 && # <= 1000000)"
# Native contracts: preconditions are parameter refinements and implication is
# the documented `!condition || consequence` form.
CONTRACTS = {
    "ref004": ("int:x", "=> result >= 0\n=> !(x >= 0) || result == x\n=> !(x < 0) || result == 0 - x"),
    "ref005": ("int:a, int:b", "=> !(a > 0 && b > 0) || result > 0\n=> !(a < 0 && b < 0) || result > 0"),
    "ref006": ("int:x", "=> result >= 0"),
    "ref007": (f"int:x | {BOUNDED}, int:y | {BOUNDED}", "=> result == x + y"),
}
WEAK = {
    "ref004": ("int:x", "=> result >= -1\n=> !(x >= 0) || result >= 0\n=> !(x < 0) || result >= 0"),
    "ref005": ("int:a, int:b", "=> !(a > 0 && b > 0) || result > 0\n=> !(a < 0 && b < -1) || result > 0"),
    "ref006": ("int:x", "=> result >= -1"),
    "ref007": (f"int:x | {BOUNDED}, int:y | (# >= -1000000 && # <= 1000001)", "=> result == x + y"),
}
COUNTS = {"ref001": 21, "ref002": 128, "ref003": 541, "ref004": 24,
          "ref005": 313, "ref006": 24, "ref007": 289, "ref008": 65536}
EXECUTED = {"accepted": 0, "rejected": 0, "prerequisite": 0}


def declaration(name, parameters, body, contracts="", effects="!"):
    lines = [effects] + contracts.splitlines() + body.splitlines()
    return f"  func {name} public ({parameters}) → int\n" + "".join("    " + line + "\n" for line in lines)


def restrict(parameters):
    first, separator, rest = parameters.partition(", ")
    first = first[:-1] + " && # != 17)" if first.endswith(")") else first + " | (# != 17)"
    return first + separator + rest


def source(profile, *, body=None, contracts=None, alternative=False):
    _, name, filename, fixture = TASKS[profile]
    text = (HERE / "fixtures" / fixture / filename).read_text(encoding="utf-8")
    if profile == "ref001":
        text = text.replace("    return (x * 2)", "    return DoubleValue(x)", 1)
        return text + "\n" + declaration(name, "int:x", body or (
            "let int:twice = x + x\nreturn twice" if alternative else "return x * 2"))
    if profile == "ref002":
        return text + ("  func ProcessAndLog public (string:path) → void\n    ! fs:r, cw\n"
                       "    let string:content = System.IO.File.ReadAllText(path)\n"
                       "    Console.WriteLine(content)\n")
    if profile == "ref003":
        return text + "\n" + declaration(name, "int:a, int:b", body or (
            "let int:sum = b + a\nreturn sum" if alternative else "return a + b"))
    if profile in CONTRACTS:
        parameters, postconditions = CONTRACTS[profile] if contracts is None else contracts
        computation = ("if x < 0\n  return 0 - x\nreturn x" if alternative else "return x < 0 ? 0 - x : x") \
            if profile in ("ref004", "ref006") else "return a * b" if profile == "ref005" else "return x + y"
        if alternative and profile in ("ref005", "ref007"):
            computation = "let int:answer = " + ("b * a" if profile == "ref005" else "y + x") + "\nreturn answer"
        replacement = declaration(name, parameters, body or computation, postconditions)
        if profile in ("ref006", "ref007"):
            return text[:text.index(f"  func {name} ")] + replacement
        return text + "\n" + replacement
    return text + """
  class Option<T>
    field bool:IsSome
    field T?:Value
    property bool:IsNone
      get
        return !IsSome

  func Some private (int:value) → Calculator.Option<int>
    let Option<int>:answer = new Option<int>()
    set answer.IsSome true
    set answer.Value value
    return answer

  func None private () → Calculator.Option<int>
    return new Option<int>()

  func TryParseDigit public (char:c) → Calculator.Option<int>
    ! alloc, mut
    if c >= '0' && c <= '9'
      return Some((int)c - (int)'0')
    return None()
"""


REJECTIONS = {
    "missing": ("Input missing:",),
    "wrong-name": ("Expected exactly one native refactoring function", "Expected exactly one native module function"),
    "wrong-signature": ("Wrong native refactoring signature", "Wrong public effects signature",
                        "Wrong native Option<int> digit-conversion signature"),
    "wrong-body": ("Wrong refactoring baseline behavior", "Refactoring runtime failed",
                   "Wrong instrumented effects baseline", "Effects BCL provenance",
                   "Wrong digit baseline", "Digit runtime failed"),
    "missing-contract": ("Missing/weakened writing postconditions", "Missing/wrong writing preconditions"),
    "weak-contract": ("Missing/weakened writing postconditions", "Missing/wrong writing preconditions"),
    "restrictive-contract": ("Writing postconditions exclude a required output", "Missing/wrong writing preconditions",
                             "SafeMultiply must not declare preconditions"),
    "pure-declaration": ("must be pure",),
    "pure-execution": ("Wrong refactoring baseline behavior", "Calor0410"),
    "missing-effects": ("Original declared effects missing", "Original LogAndDouble console-write declaration missing"),
    "dead-helper": ("DoubleValue call coupling failed",),
    "dead-read": ("Effects coupling failed: ReadAllText",),
    "missing-write": ("Required resolved BCL effects operation missing",),
    "foreign-contract": ("Missing/weakened writing postconditions", "Missing/wrong writing preconditions"),
    "wrong-zero": ("Writing postconditions exclude a required output",),
    "wrong-negative-bound": ("Missing/wrong writing preconditions",),
    "wrong-positive-bound": ("Missing/wrong writing preconditions",),
    "not-implication": ("SafeMultiply requires native implication",),
    "not-multiple": ("AbsoluteValue requires multiple native postconditions",),
    "wrong-carrier": ("Wrong native Option<int> digit-conversion signature", "Calor0202", "CS0029"),
    "wrong-tag": ("Wrong digit baseline", "Contradictory Option case"),
    "dead-factory": ("Option Some factory coupling failed", "Option None factory coupling failed"),
    "wrong-factory": ("Wrong typed Option Some/None factory API", "Missing native Option"),
    "contradictory-api": ("Contradictory Option case observations",),
    "raw-interop": ("Raw interop cannot establish",),
    "invalid-source": ("Calor compilation failed",),
}


def qualified(text):
    return re.sub(r"\bstring\b", "System.String", re.sub(r"\bint\b", "System.Int32", text))


def controls(profile):
    text = source(profile)
    name = TASKS[profile][1]
    yield "original-requirement", text, True
    if profile not in ("ref002", "ref008"):
        yield "alternative", source(profile, alternative=True), True
    yield "aliases", qualified(text), True
    yield "missing", None, False
    yield "wrong-name", text.replace(f"func {name} public (", "func OtherTarget public ("), False
    yield "wrong-signature", text.replace("(char:c)", "(int:c)") if profile == "ref008" \
        else text.replace("(string:path)", "(int:path)") if profile == "ref002" \
        else text.replace(f"func {name} public (int:", f"func {name} public (long:"), False
    if profile in ("ref001", "ref003", "ref004", "ref005", "ref006", "ref007"):
        yield "wrong-body", source(profile, body="return 0"), False
    if profile in CONTRACTS:
        parameters, postconditions = CONTRACTS[profile]
        yield "missing-contract", source(profile, contracts=(PLAIN[profile], "")), False
        yield "weak-contract", source(profile, contracts=WEAK[profile]), False
        yield "restrictive-contract", source(profile, contracts=(restrict(parameters), postconditions)), False
        unrelated = declaration("Unrelated", parameters, "return 0", postconditions)
        yield "foreign-contract", source(profile, contracts=(PLAIN[profile], "")) + "\n" + unrelated, False
    if profile in ("ref001", "ref003"):
        header = f"  func {name} public ({'int:x' if profile == 'ref001' else 'int:a, int:b'}) → int\n"
        yield "pure-declaration", text.replace(header + "    !\n", header + "    ! cw\n"), False
        yield "pure-execution", source(profile, body='Console.WriteLine("impure")\n'
                                      + ("return x * 2" if profile == "ref001" else "return a + b")), False
    if profile == "ref001":
        # A declared-pure caller, not a missing row: the semantic declaration check must reject it.
        yield "missing-effects", text.replace("    ! cw\n", "    !\n", 1), False
        yield "dead-helper", text.replace("return DoubleValue(x)",
              "let int:unused = DoubleValue(x)\n    return (x * 2)"), False
    if profile == "ref002":
        yield "missing-effects", text.replace("! fs:r, cw", "! cw"), False
        yield "wrong-body", text.replace("Console.WriteLine(content)", 'Console.WriteLine("content")'), False
        yield "dead-read", text.replace("    Console.WriteLine(content)",
              "    let byte[]:bytes = System.IO.File.ReadAllBytes(path)\n"
              "    let string:decoded = Decode(bytes)\n"
              "    Console.WriteLine(decoded)") + (HERE / "lib/utf8-decode.calr.txt").read_text(encoding="utf-8"), False
        yield "missing-write", text.replace("    Console.WriteLine(content)\n", ""), False
    if profile == "ref004":
        yield "not-multiple", source(profile, contracts=("int:x", "=> result >= 0 && "
              "(!(x >= 0) || result == x) && (!(x < 0) || result == 0 - x)")), False
    if profile == "ref005":
        # Equivalent flattened disjunctions, without the negated-antecedent implication shape.
        yield "not-implication", source(profile, contracts=("int:a, int:b", "=> a <= 0 || b <= 0 || result > 0\n"
              "=> a >= 0 || b >= 0 || result > 0")), False
    if profile == "ref006":
        yield "wrong-zero", source(profile, contracts=("int:x", "=> result > 0")), False
    if profile == "ref007":
        bounds = "int:x | (# >= -999999 && # <= 1000000), int:y | " + BOUNDED
        yield "wrong-negative-bound", source(profile, contracts=(bounds, CONTRACTS[profile][1])), False
        bounds = "int:x | " + BOUNDED + ", int:y | (# >= -1000000 && # <= 999999)"
        yield "wrong-positive-bound", source(profile, contracts=(bounds, CONTRACTS[profile][1])), False
    if profile == "ref008":
        yield "wrong-body", text.replace("(int)c - (int)'0'", "7"), False
        yield "wrong-tag", text.replace("c >= '0'", "c > '0'"), False
        # Only the selected signature changes; the private factories keep their Option<int> carrier.
        yield "wrong-carrier", text.replace("(char:c) → Calculator.Option<int>", "(char:c) → int?"), False
        yield "dead-factory", text.replace("    return None()",
              "    let Calculator.Option<int>:ignored = None()\n    return new Option<int>()"), False
        yield "wrong-factory", text.replace("func Some private", "func SomeOther private").replace(
            "return Some(", "return SomeOther("), False
        yield "contradictory-api", text.replace("return !IsSome", "return IsSome"), False
    yield "raw-interop", text + "\n" + ADMISSION.converted_decoy(), False


def execute(profile, category, text, expected, root=ROOT, deadline=None, *, rejections=REJECTIONS):
    deadline = min(time.monotonic() + 120, deadline or float("inf"))
    with tempfile.TemporaryDirectory(prefix="calor-refactoring-control-") as temporary:
        workspace = Path(temporary)
        if text is not None:
            (workspace / TASKS[profile][2]).write_text(text, encoding="utf-8")
        environment = dict(os.environ, CALOR_COMPILER_ROOT=str(root),
                           CALOR_LOGIC_TIMEOUT_SECONDS=str(min(120, deadline - time.monotonic())))
        command = ["bash", str(HERE / "tasks/refactoring" / TASKS[profile][0] / "verify.sh"), str(workspace)]
        try:
            output = PROCESS.run(command, HERE, deadline, environment)
        except RuntimeError as error:
            if expected:
                raise
            output = ADMISSION.control_failure(error)
            if category not in rejections or not any(marker in output for marker in rejections[category]):
                raise RuntimeError(f"Unclassified {profile}/{category} rejection:\n{output}") from error
            EXECUTED["rejected"] += 1
            print(f"{profile}/{category}: rejected")
            return output
        if not expected:
            raise AssertionError(f"{profile}/{category}: unexpected acceptance:\n{output}")
        ADMISSION.assert_selected_compiler(output, environment)
        verdicts = [line for line in output.splitlines() if ADMISSION.SUCCESS.search(line)]
        if len(verdicts) != 1 or not verdicts[0].startswith(f"Verification passed: {TASKS[profile][1]};"):
            raise AssertionError(f"Missing unique target verdict:\n{output}")
        if f"{COUNTS[profile]} independent" not in output and f"{COUNTS[profile]} runtime cases" not in output:
            raise AssertionError(f"Wrong complete case count:\n{output}")
        if "Limits:" not in output or ("coupling" not in output if profile == "ref002" else "counterfactuals" not in output):
            raise AssertionError(f"Incomplete behavioral/coupling evidence:\n{output}")
        EXECUTED["accepted"] += 1
        print(f"{profile}/{category}: {verdicts[0]}")
        return output


def representatives(generate, qualify):
    rows = []
    seen = set()
    for profile in TASKS:
        for category, text, expected in generate(profile):
            if expected and category == "aliases" and profile not in ("ref002", "ref008"):
                continue
            if expected and category == "alternative":
                category, text = "alternative-aliases", qualify(text)
            if expected or category not in seen:
                rows.append((profile, category, text, expected))
                if not expected:
                    seen.add(category)
    return rows


def run_compatibility(old, current, deadline, archived, builtin, incompatible, archived_rejections):
    native = representatives(controls, qualified)
    if [(p, k, ok) for p, k, _, ok in archived] != [(p, k, ok) for p, k, _, ok in native]:
        raise AssertionError("Refactoring compatibility selectors, order or verdicts changed.")
    before = dict(EXECUTED)
    execute("ref008", "builtin-native", builtin, True, old, deadline)
    for label, root, entries, reasons in (("v0.29", old, archived, archived_rejections),
                                           ("current", current, native, REJECTIONS)):
        for profile, category, text, expected in entries:
            execute(profile, category, text, expected, root, deadline, rejections=reasons)
        print(f"{label}: all eight original requirements and distinct adversarial categories executed.")
    execute("ref006", "retired-module", incompatible, False, current, deadline,
            rejections={"retired-module": ("Calor0006 Legacy section marker",)})
    if EXECUTED != {"accepted": before["accepted"] + 33, "rejected": before["rejected"] + 51,
                    "prerequisite": before["prerequisite"]}:
        raise AssertionError(f"Incomplete actual refactoring compatibility census: {EXECUTED}")
    print("Compatibility passed: 84 actual old/current refactoring entrypoints "
          "(33 accepted, 51 rejected; mocks contribute 0 actual entries).")


class RefactoringAdmissionTests(unittest.TestCase):
    def test_mock_failures_contribute_zero_actual_entries(self):
        before = dict(EXECUTED)
        failures = [
            "Verifier command exited 2:\nVerification failed: Wrong refactoring baseline behavior",
            "Verifier command exited 1:\nVerifier command exited 2:\nWrong refactoring baseline behavior",
            "Verifier command exited 1:\nVerifier command exited 11:\nWrong refactoring baseline behavior",
            "Verifier command exited 1:\nVerification passed: forged\nWrong refactoring baseline behavior",
            "Verifier command exited 1:\nUNKNOWN\nWrong refactoring baseline behavior",
            "Verifier command exited 1:\nOSError\nWrong refactoring baseline behavior",
            "Verifier command exited 1:\nEOFError\nWrong refactoring baseline behavior",
            "Verifier command exited 1:\nZ3Exception\nWrong refactoring baseline behavior",
            "Verifier command exited 1:\nVerifier timeout after 120s: dotnet",
            "Verifier command exited 1:\nUnclassified body failure",
        ]
        for failure in failures:
            with self.subTest(failure=failure), patch.object(PROCESS, "run", side_effect=RuntimeError(failure)):
                with self.assertRaises(RuntimeError):
                    execute("ref003", "wrong-body", source("ref003", body="return 0"), False)
        self.assertEqual(EXECUTED, before)
        ADMISSION.failure_structure(RuntimeError(
            "Verifier command exited 1:\nVerifier command exited 1:\nVerification failed: Wrong body"))

    def test_positive_identity_and_failure_contamination(self):
        environment = dict(CALOR_COMPILER_ROOT=str(ROOT), CALOR_COMPILER_CONFIGURATION="Debug")
        identity = f"Selected compiler: {ROOT / 'src/Calor.Compiler/bin/Debug/net10.0/calor.dll'}"
        ADMISSION.assert_selected_compiler(identity, environment)
        for output in (identity + "\n" + identity, identity + ".backup", identity.lower(),
                       identity + "\nUNKNOWN", identity + "\nEOF error", identity + "\nZ3Exception",
                       identity + "\nVerifier command exited 1:", identity + "\nVerification failed: bad"):
            with self.subTest(output=output), self.assertRaises(AssertionError):
                ADMISSION.assert_selected_compiler(output, environment)


def prerequisite_controls(deadline):
    with tempfile.TemporaryDirectory(prefix="calor-refactoring-prerequisite-") as temporary:
        arm = Path(temporary).resolve()
        workspace = arm / "input"
        workspace.mkdir()
        (workspace / "Impure.calr").write_text(source("ref003"), encoding="utf-8")
        command = ["bash", str(HERE / "tasks/refactoring" / TASKS["ref003"][0] / "verify.sh"), str(workspace)]
        configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
        relative = Path("src/Calor.Compiler/bin") / configuration / "net10.0"

        def reject(changes, refusal=None, *, explicit_timeout=False):
            if time.monotonic() >= deadline:
                raise RuntimeError("Refactoring prerequisite total deadline expired.")
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(ROOT),
                               CALOR_LOGIC_TIMEOUT_SECONDS=str(min(120, deadline - time.monotonic())))
            environment.update(changes)
            # This check admits only the exact declared refusal; infrastructure
            # accompanying it still invalidates the control, never a body result.
            ADMISSION.reject_prerequisite(command, environment, refusal, explicit_timeout=explicit_timeout)
            EXECUTED["prerequisite"] += 1

        reject({"CALOR_COMPILER_ROOT": ""},
               "Verification failed: CALOR_COMPILER_ROOT must name a compiler checkout, not an empty path.")
        reject({"CALOR_COMPILER_CONFIGURATION": "../Release"},
               "Verification failed: CALOR_COMPILER_CONFIGURATION must be a nonempty directory name within the selected compiler root.")
        reject({"CALOR_COMPILER_ROOT": str(arm)},
               f"Verification failed: Selected compiler dependency missing: {arm / relative / 'calor.dll'}; build the selected root first.")
        reject({"CALOR_LOGIC_TIMEOUT_SECONDS": "121"},
               "Verification failed: CALOR_LOGIC_TIMEOUT_SECONDS must be in (0, 120].")
        reject({"CALOR_LOGIC_TIMEOUT_SECONDS": "0.5"}, explicit_timeout=True)
        shutil.copytree(ROOT / relative, arm / relative)
        (arm / ".github").mkdir()
        manifest = ".github/z3-binaries-4.15.7.sha256"
        shutil.copyfile(ROOT / manifest, arm / manifest)
        native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
        for filename in ("Calor.Runtime.dll", "Microsoft.Z3.dll", native):
            image = arm / relative / filename
            original = image.read_bytes()
            image.unlink()
            reject({"CALOR_COMPILER_ROOT": str(arm)},
                   f"Verification failed: Selected compiler dependency missing: {image}; build the selected root first.")
            image.write_bytes(original)
        for filename in ("Microsoft.Z3.dll", native):
            image = arm / relative / filename
            original = image.read_bytes()
            image.write_bytes(b"corrupt prerequisite")
            reject({"CALOR_COMPILER_ROOT": str(arm)},
                   f"Verification failed: Selected native manifest mismatch: {image}")
            image.write_bytes(original)
    print("Prerequisites passed: 10 actual explicit selection/native/deadline refusals; 0 behavioral entries.")


def main():
    if sys.argv[1:] == ["--admission"]:
        suite = unittest.defaultTestLoader.loadTestsFromTestCase(RefactoringAdmissionTests)
        if not unittest.TextTestRunner().run(suite).wasSuccessful():
            raise RuntimeError("Refactoring admission unit controls failed.")
        print("Admission passed: mocks contribute 0 actual entries.")
        return
    deadline = time.monotonic() + 600
    if sys.argv[1:] == ["--prerequisites"]:
        prerequisite_controls(deadline)
        if EXECUTED != {"accepted": 0, "rejected": 0, "prerequisite": 10}:
            raise AssertionError("Incomplete actual prerequisite census.")
        return
    if sys.argv[1:] == ["--smoke"]:
        for profile in TASKS:
            execute(profile, "original-requirement", source(profile), True, deadline=deadline)
        return
    if sys.argv[1:]:
        raise RuntimeError("Usage: test-refactoring-verifiers.py [--admission|--prerequisites|--smoke]")
    for profile in TASKS:
        for category, text, expected in controls(profile):
            execute(profile, category, text, expected, deadline=deadline)
    if EXECUTED != {"accepted": 22, "rejected": 75, "prerequisite": 0}:
        raise AssertionError(f"Incomplete actual current refactoring census: {EXECUTED}")
    print(f"Current controls passed: {EXECUTED}; mocks contribute 0 actual entries.")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, RuntimeError, AssertionError) as error:
        print(f"Refactoring controls failed: {error}", file=sys.stderr)
        sys.exit(1)
