#!/usr/bin/env python3
"""Real native scalar pattern controls; no agent/provider invocation."""

import importlib.util
import os
from pathlib import Path
import re
import sys
import tempfile
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from threading import Lock
from unittest.mock import Mock, patch

HERE = Path(__file__).resolve().parent
ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(HERE.parents[2]))).resolve()
spec = importlib.util.spec_from_file_location("pattern_process", HERE / "lib/verify-logic.py")
PROCESS = importlib.util.module_from_spec(spec)
spec.loader.exec_module(PROCESS)
TASKS = {
    "pm001": ("01_switch_literals", "DayName", "day", "int"),
    "pm002": ("02_relational_patterns", "ScoreCategory", "score", "int"),
    "pm003": ("03_variable_with_guard", "DescribeNumber", "n", "int"),
    "pm006": ("06_wildcard_default", "IsSingleDigit", "n", "bool"),
}
COUNT = 0
COUNT_LOCK = Lock()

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


def control_failure(error):
    output = str(error)
    wrappers = list(re.finditer(r"verifier\s+command\s+exited", output, re.IGNORECASE))
    if (INFRASTRUCTURE.search(output) or TIMEOUT.search(output)
        or any(not output[wrapper.start():].startswith("Verifier command exited 1:\n") for wrapper in wrappers)
        or re.search(r"verification\s+passed\s*:", output, re.IGNORECASE)
        or not output.startswith("Verifier command exited 1:\n")
        or "Verification failed:" not in output):
        raise error
    return output


def assert_positive_output(output, environment):
    if (INFRASTRUCTURE.search(output) or TIMEOUT.search(output)
        or re.search(r"verifier\s+command\s+exited|verification\s+failed\s*:", output, re.IGNORECASE)
        or len(re.findall(r"verification\s+passed\s*:", output, re.IGNORECASE)) != 1):
        raise AssertionError(f"Infrastructure-shaped positive output:\n{output}")
    root = Path(environment["CALOR_COMPILER_ROOT"]).resolve()
    configuration = environment.get("CALOR_COMPILER_CONFIGURATION", "Debug")
    expected = f"Selected compiler: {root / 'src/Calor.Compiler/bin' / configuration / 'net10.0/calor.dll'}"
    identities = [line for line in output.splitlines()
                  if re.search(r"selected\s+compiler\s*:", line, re.IGNORECASE)]
    if identities != [expected]:
        raise AssertionError(f"Wrong selected compiler identity:\n{output}")


def source(profile):
    _, name, parameter, result = TASKS[profile]
    if profile == "pm001":
        arms = [f"case {day} → {100 if day <= 5 else 200}" for day in range(1, 8)] + ["case _ → 0"]
    elif profile == "pm002":
        arms = ["case >= 90 → 3", "case >= 70 → 2", "case >= 50 → 1", "case _ → 0"]
    elif profile == "pm003":
        arms = ["case var v when v > 0 → 1", "case var v when v < 0 → -1", "case _ → 0"]
    else:
        arms = [f"case {digit} → true" for digit in range(10)] + ["case _ → false"]
    return (f"module Calculator\n  func {name} public (int:{parameter}) → {result}\n"
            f"    !\n    return match {parameter}\n" + "".join(f"      {arm}\n" for arm in arms))


def execute(profile, text, expected=True, root=ROOT, deadline=None, *, detail=None):
    global COUNT
    with tempfile.TemporaryDirectory(prefix="calor-pattern-control-") as temporary:
        workspace = Path(temporary)
        if text is not None:
            (workspace / "Calculator.calr").write_text(text, encoding="utf-8")
        environment = dict(os.environ, CALOR_COMPILER_ROOT=str(root))
        environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
        deadline = min(deadline, time.monotonic() + 120) if deadline is not None else time.monotonic() + 130
        environment["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(120, deadline - time.monotonic()))
        command = ["bash", str(HERE / "tasks/pattern-matching" / TASKS[profile][0] / "verify.sh"), str(workspace)]
        try:
            output = PROCESS.run(command, HERE, deadline, environment)
        except RuntimeError as error:
            output = control_failure(error)
            if expected:
                raise AssertionError(f"{profile}: {error}") from error
            if detail is not None and detail not in output:
                raise AssertionError(f"{profile}: missing behavioral diagnostic {detail!r}:\n{output}")
            with COUNT_LOCK:
                COUNT += 1
            return output
        assert_positive_output(output, environment)
        if not expected:
            raise AssertionError(f"{profile}: unexpected acceptance:\n{output}")
        if "actual native arms and successful input/output coupling." not in output:
            raise AssertionError(f"{profile}: missing native behavioral evidence:\n{output}")
        with COUNT_LOCK:
            COUNT += 1
        return output


def controls(profile):
    _, name, parameter, result = TASKS[profile]
    text = source(profile)
    target = f"match {parameter}"
    head, body = text.split("    return ", 1)
    param = f"int:{parameter}"
    uncoupled = "Required native scalar pattern constructs missing or do not supply the output."
    missing = "Required native input-dependent switch missing."
    # None means acceptance; every rejection names the gate it must actually reach.
    yield text, None
    yield (text.replace("module Calculator", "module FileLabel Calendar.Days")
           .replace("int:", "System.Int32:").replace("→ int", "→ System.Int32")), None
    yield text.replace(param, "int:inputValue").replace(target, "match inputValue"), None
    yield head + f"    let int:alias = {parameter}\n    return " + body.replace(target, "match alias"), None
    yield head.replace(param, param + " | (true)") + "    => true\n    return " + body, None
    yield text.replace("case _ →", "case _ when true →"), None
    yield head + f"    let {result}:answer = " + body + "    return answer\n", None
    dead = head + f"    let {result}:ignored = " + body
    yield dead + "    return " + body, None
    independent = {
        "pm001": "day >= 1 && day <= 5 ? 100 : (day == 6 || day == 7 ? 200 : 0)",
        "pm002": "score >= 90 ? 3 : (score >= 70 ? 2 : (score >= 50 ? 1 : 0))",
        "pm003": "n > 0 ? 1 : (n < 0 ? -1 : 0)",
        "pm006": "n >= 0 && n <= 9",
    }[profile]
    yield dead + f"    return {independent}\n", uncoupled
    yield None, "Input missing:"
    yield text.replace(name, "WrongTarget"), f"Expected exactly one native module function named {name}."
    yield text.replace(" public ", " private ").replace("    !\n", ""), f"Wrong native public scalar signature for {name}."
    yield text + text[text.index("  func"):], f"Calor0206 Duplicate signature '{name}(INT)'"
    yield text.replace(param, param + " | (# >= 0)"), "Basic preconditions exclude prompt inputs: SATISFIABLE"
    yield head + "    => false\n    return " + body, "Postcondition failed: false"
    yield text.replace(param, param + " | (false)"), "Basic preconditions exclude prompt inputs: SATISFIABLE"
    yield head + f"    return {'false' if result == 'bool' else '0'}\n", missing
    yield text.replace(target, "match 1"), missing
    if profile == "pm001":
        yield text.replace("case 6 → 200", "case 6 → 100"), "Wrong DayName output for 6."
    elif profile == "pm002":
        yield text.replace(">= 90", "> 90"), "Wrong ScoreCategory output for 90."
        yield (text.replace(">= 90 → 3", "< 50 → 0").replace(">= 70 → 2", "< 70 → 1")
               .replace(">= 50 → 1", "< 90 → 2").replace("case _ → 0", "case _ → 3")), None
    elif profile == "pm003":
        yield (head + "    match n\n      case var v when v > 0\n        return 1\n"
               "      case var v when v < 0\n        return -1\n      case _\n        return 0\n"), None
        yield text.replace("when v", "when n"), uncoupled
        yield text.replace("when v", "when v == v && n"), uncoupled
    else:
        yield text.replace("case 9 → true", "case 9 → false"), "Wrong IsSingleDigit output for 9."


def run_compatibility(old, current, deadline, old_cases):
    before = COUNT
    selected = {
        "pm001": [0, 1, 2, 3, 5, 6, 7, 8, 11, 13, 17, 18],
        "pm002": [0, 1, 2, 3, 5, 6, 7, 8, 13, 17, 18, 19],
        "pm003": [0, 2, 3, 5, 6, 7, 8, 13, 17, 18, 19, 20],
        "pm006": [0, 1, 2, 3, 5, 6, 7, 8, 11, 13, 17, 18],
    }
    by_profile = {profile: list(controls(profile)) for profile in TASKS}
    for profile, cases in by_profile.items():
        if [detail is None for _, detail in cases] != [ok for _, ok in old_cases[profile]]:
            raise AssertionError(f"Original scalar pattern control census changed for {profile}.")
    for label, root in (("v0.29", old), ("current", current)):
        batch = [(profile, index) for profile, indices in selected.items() for index in indices]
        if len(batch) != 48:
            raise AssertionError("Expected exactly 48 independent scalar controls per genuine arm.")

        def run_entry(control):
            profile, index = control
            text, detail = by_profile[profile][index]
            if label == "v0.29":
                text, _ = old_cases[profile][index]
            if time.monotonic() >= deadline:
                raise RuntimeError("Scalar compatibility exceeded its 600-second deadline.")
            execute(profile, text, detail is None, root, deadline, detail=detail)

        # Each entry owns its temporary input and fresh helper; arms remain sequential.
        with ThreadPoolExecutor(max_workers=2) as workers:
            for _ in workers.map(run_entry, batch):
                pass
        print(f"{label}: real scalar pattern controls passed.")
    execute("pm001", old_cases["pm001"][0][0], False, current, deadline, detail="Calor0006 Legacy section marker")
    if COUNT - before != 2 * sum(len(indices) for indices in selected.values()) + 1:
        raise AssertionError("Incomplete scalar old/current control execution.")
    print(f"Compatibility passed: {COUNT - before} actual old/current scalar pattern controls.")


class ScalarPatternVerifierTests(unittest.TestCase):
    def test_real_entrypoint_controls(self):
        for profile in TASKS:
            for index, (text, detail) in enumerate(controls(profile)):
                with self.subTest(profile=profile, index=index):
                    execute(profile, text, detail is None, detail=detail)


class ScalarAdmissionTests(unittest.TestCase):
    def test_compatibility_workers_preserve_counts_and_propagate_failures(self):
        global COUNT
        before = COUNT
        old, current = ROOT / "synthetic-old", ROOT / "synthetic-current"
        old_cases = {p: [(f"synthetic old {p} {i}", detail is None) for i, (_, detail) in enumerate(controls(p))]
                     for p in TASKS}
        calls = []

        def admitted(profile, text, expected=True, root=ROOT, deadline=None, *, detail=None):
            global COUNT
            self.assertIsNotNone(deadline)
            self.assertGreater(deadline, time.monotonic())
            with COUNT_LOCK:
                calls.append(root)
                COUNT += 1

        try:
            COUNT = 0
            workers = Mock(wraps=ThreadPoolExecutor)
            with patch.dict(globals(), {"execute": admitted, "ThreadPoolExecutor": workers}), \
                    patch("builtins.print"):
                run_compatibility(old, current, time.monotonic() + 600, old_cases)
                self.assertEqual(COUNT, 97)
            self.assertEqual([call.kwargs for call in workers.call_args_list], [{"max_workers": 2}] * 2)
            self.assertEqual(calls, [old] * 48 + [current] * 49)
            for failure in (RuntimeError("Verifier command exited 139:\n"), RuntimeError("UNKNOWN"),
                            OSError("launch failed"), EOFError("inherited pipe"), TimeoutError("deadline")):
                COUNT = 0
                with self.subTest(failure=failure), patch.dict(globals(), {"execute": Mock(side_effect=failure)}):
                    with self.assertRaises(type(failure)) as refused:
                        run_compatibility(old, current, time.monotonic() + 600, old_cases)
                    self.assertIs(refused.exception, failure)
                    self.assertEqual(COUNT, 0)
        finally:
            COUNT = before

    def test_actual_execute_finite_failure_and_identity_guards(self):
        global COUNT
        before = COUNT
        outer = "Verifier command exited 1:\n"
        diagnostic = "Verification failed: Wrong output: expected 100"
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
            "Verifier timeout after 2s: dotnet", "Verification passed: DayName",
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
        ]
        try:
            for output in errors:
                with self.subTest(output=output), patch.object(PROCESS, "run", side_effect=RuntimeError(output)):
                    with self.assertRaises(RuntimeError):
                        execute("pm001", source("pm001"), False, detail="expected")
                    self.assertEqual(COUNT, before)
            for error in (OSError("launch failed"), EOFError("pipe closed"), TimeoutError("expired")):
                with patch.object(PROCESS, "run", side_effect=error), self.assertRaises(type(error)):
                    execute("pm001", source("pm001"), False, detail="expected")
                self.assertEqual(COUNT, before)

            configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
            selected = ROOT / "src/Calor.Compiler/bin" / configuration / "net10.0/calor.dll"
            identity = f"Selected compiler: {selected}\n"
            success = identity + ("Verification passed: DayName; 1031 independent runtime cases, "
                                  "actual native arms and successful input/output coupling.\n")
            invalid = [
                success.replace(str(selected), str(selected) + ".other"),
                success.replace(str(selected), str(selected.parent.parent / "wrong/net10.0/calor.dll")),
                success.replace(str(selected), str(selected.parent / "other.dll")),
                success.replace(str(ROOT), str(ROOT) + "-other"),
                success.replace("/net10.0/", "/net9.0/"),
                success.replace(identity, ""), identity + success, "  " + success,
                success + "  Selected compiler: wrong\n", success + "warning: Selected compiler: wrong\n",
                success.replace("Selected compiler:", "selected compiler:"),
            ] + [success + error + "\n" for error in infrastructure + [diagnostic, outer]]
            for output in invalid:
                with self.subTest(positive=output), patch.object(PROCESS, "run", return_value=output):
                    with self.assertRaises(AssertionError):
                        execute("pm001", source("pm001"))
                    self.assertEqual(COUNT, before)
            for output in (outer + diagnostic, outer + "Verification failed: " + outer + diagnostic):
                with patch.object(PROCESS, "run", side_effect=RuntimeError(output)):
                    execute("pm001", source("pm001"), False, detail="expected")
            with patch.object(PROCESS, "run", return_value=success):
                execute("pm001", source("pm001"))
            self.assertEqual(COUNT, before + 3)
        finally:
            COUNT = before


if __name__ == "__main__":
    program = unittest.main(verbosity=2, exit=False)
    print(f"Executed {COUNT} real scalar pattern verify.sh controls.")
    sys.exit(0 if program.result.wasSuccessful() else 1)
