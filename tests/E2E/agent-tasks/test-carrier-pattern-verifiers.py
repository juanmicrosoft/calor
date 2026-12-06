#!/usr/bin/env python3
"""Disposable original pm-004/005 native carrier matching controls."""

import importlib.util
from concurrent.futures import ThreadPoolExecutor
from functools import cache
import io
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import time
from threading import Barrier, Lock
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(HERE.parents[2]))).resolve()
TASKS = {"pm004": ("04_option_some_matching", "UnwrapOrDefault"),
         "pm005": ("05_result_ok_err_matching", "HandleResult")}
COUNTS = {"pm004": (210, 1050), "pm005": (90, 360)}
EXECUTED = {"accepted": 0, "rejected": 0}
COUNTER_LOCK = Lock()
REJECTIONS = {
    "missing": ("Input missing:",),
    "invalid-source": ("Calor compilation failed:",),
    "wrong-name": ("Expected exactly one native",),
    "private-function": ("Wrong native public carrier matching signature",),
    "wrong-payload-type": ("Wrong native public carrier matching signature",),
    "wrong-result-type": ("Wrong native public carrier matching signature",),
    "duplicate-function": ("Expected exactly one native", "Duplicate signature"),
    "raw-interop": ("Raw interop cannot establish",),
    "wrong-case-api": ("Missing authoritative typed carrier",),
    "private-case-api": ("Wrong carrier member shape/type:", "CS0122"),
    "contradictory-case": ("Contradictory carrier case observation:",),
    "contradictory-payload": ("Contradictory active carrier payload observation:",),
    "contradictory-error": ("Contradictory active carrier payload observation:",),
    "false-precondition": ("Violation of inline refinement for parameter",),
    "false-postcondition": ("Postcondition failed",),
    "no-switch": ("Required native carrier-input switch expression missing",),
    "dead-switch": ("Required native carrier case arms missing or do not supply the output",
                    "Carrier supplying-arm output counterfactual failed"),
    "original-payload-not-capture": ("Required native carrier case arms missing or do not supply the output",),
    "boolean-only-switch": ("Required native carrier-input switch expression missing",),
    "wrong-payload": ("Wrong carrier matching output",),
    "wrong-fallback": ("Wrong carrier matching output",),
    "wrong-tag-polarity": ("Wrong carrier matching output",),
    "single-arm-decoy": ("Required native carrier case arms missing or do not supply the output",),
    "comment-only": ("Expected exactly one native",),
}


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


PROCESS = load("carrier_pattern_process", HERE / "lib/verify-logic.py")


def source(profile, form="property", api=False):
    option = profile == "pm004"
    carrier = "Option" if option else "Result"
    generic = "T" if option else "T,E"
    closed = f"Calculator.{carrier}<int{'' if option else ',string'}>"
    tag = "IsSome" if option else "IsOk"
    opposite = "IsNone" if option else "IsErr"
    parameter = "opt" if option else "res"
    signature = f"({closed}:{parameter}{', int:defaultVal' if option else ''})"
    fallback = "defaultVal" if option else "-1"
    fields = f"  class {carrier}<{generic}>\n    field bool:{tag} public\n    field T?:Value public\n"
    if not option:
        fields += "    field E?:Error public\n"
    if api:
        fields += f"    property bool:{opposite} public\n      get\n        return !{tag}\n"
        fields += "    func Unwrap public () → T?\n      !\n      return Value\n"
        if not option:
            fields += "    func UnwrapErr public () → E?\n      !\n      return Error\n"
    if form == "property":
        arms = f"      case {closed} {{ {tag}: true }} v → v.Value\n"
    elif form in ("guard", "type"):
        pattern = "var v" if form == "guard" else f"{closed} v"
        arms = f"      case {pattern} when v.{tag} → v.Value\n"
    else:
        raise ValueError(f"Unknown carrier pattern form: {form}")
    arms += f"      case _ → {fallback}\n"
    return (f"module CarrierPatterns Calculator\n{fields}  func {TASKS[profile][1]} public {signature} → int\n"
            f"    !\n    return match {parameter}\n{arms}")


@cache
def converted_decoy():
    generic = load("pattern_opaque", HERE / "test-generic-verifiers.py")
    _, opaque = generic.opaque_class("public class Decoy {").split("\n", 1)
    return opaque


def controls(profile):
    # The property and typed-guard positives keep their required pattern
    # forms; every other category varies one aspect of the guard form.
    text = source(profile, "guard")
    option = profile == "pm004"
    parameter = "opt" if option else "res"
    tag, opposite = ("IsSome", "IsNone") if option else ("IsOk", "IsErr")
    name = TASKS[profile][1]
    last = "int:defaultVal" if option else "Calculator.Result<int,string>:res"
    yield "property", source(profile), True
    yield "guard", text, True
    yield "type-guard", source(profile, "type"), True
    yield "all-observations", source(profile, "guard", api=True), True
    yield "scalar-aliases", re.sub(r"\bstring\b", "System.String", re.sub(r"\bint\b", "System.Int32", text)), True
    yield "carrier-alias", text.replace(f"    return match {parameter}\n",
                                      f"    let alias = {parameter}\n    return match alias\n"), True
    yield "bound-result", text.replace(f"    return match {parameter}\n",
                                      f"    let int:answer = match {parameter}\n") + "    return answer\n", True
    yield "opposite-tag", text.replace(tag, opposite).replace(f"when v.{opposite}", f"when !v.{opposite}"), True
    yield "unrelated-flag", text.replace(f"    field bool:{tag} public\n",
                                       f"    field bool:{tag} public\n    field bool:IsSuccess public = true\n"), True
    yield "optional-contracts", text.replace(f"{last}) → int\n    !\n",
                                           f"{last} | (true)) → int\n    !\n    => true\n"), True
    closed = f"Calculator.{'Option<int>' if option else 'Result<int,string>'}"
    yield "qualified-factory-inferred-allocation", (text
        + f"  func MakeCarrier public () → {closed}\n    ! alloc\n"
          f"    let created = new {closed.removeprefix('Calculator.')}()\n    return created\n"), True
    yield "missing", None, False
    yield "invalid-source", "invalid", False
    yield "wrong-name", text.replace(name, "WrongTarget"), False
    yield "private-function", text.replace(f"{name} public", f"{name} private").replace(") → int\n    !\n", ") → int\n"), False
    yield "wrong-payload-type", text.replace("<int", "<long").replace("→ v.Value", "→ (int)v.Value"), False
    yield "wrong-result-type", text.replace(") → int\n", ") → long\n"), False
    yield "duplicate-function", text + text[text.index(f"  func {name} public "):], False
    yield "raw-interop", text + converted_decoy(), False
    yield "wrong-case-api", text.replace(tag, "IsSuccess"), False
    yield "private-case-api", text.replace(f"bool:{tag} public", f"bool:{tag} private"), False
    api = source(profile, "guard", api=True)
    yield "contradictory-case", api.replace(f"return !{tag}", f"return {tag}"), False
    yield "contradictory-payload", api.replace("return Value", "return default"), False
    if not option:
        yield "contradictory-error", api.replace("return Error", "return default"), False
    yield "false-precondition", text.replace(f"{last}) → int\n", f'{last} | ("x".Length == 0)) → int\n'), False
    yield "false-postcondition", text.replace("    !\n    return", '    !\n    => "x".Length == 0\n    return'), False
    fallback = "defaultVal" if option else "-1"
    independent = f"{parameter}.{tag} ? {parameter}.Value : {fallback}"
    dead = text.replace(f"    return match {parameter}\n", f"    let int:ignored = match {parameter}\n")
    switch = text[text.index("    return match"):]
    prefix = text[:text.index("    return match")]
    yield "dead-and-supplying-switch", dead + switch, True
    yield "no-switch", prefix + f"    return {independent}\n", False
    yield "dead-switch", dead + f"    return {independent}\n", False
    yield "original-payload-not-capture", text.replace("→ v.Value", f"→ {parameter}.Value"), False
    yield "boolean-only-switch", (prefix + f"    let bool:caseFlag = {parameter}.{tag}\n"
                                  "    return match caseFlag\n"
                                  f"      case true → {parameter}.Value\n      case _ → {fallback}\n"), False
    yield "wrong-payload", text.replace("→ v.Value\n", "→ 0\n"), False
    yield "wrong-fallback", text.replace(f"→ {fallback}\n", "→ 0\n"), False
    yield "wrong-tag-polarity", text.replace(f"when v.{tag}", f"when !v.{tag}"), False
    yield "single-arm-decoy", prefix + f"    return match {parameter}\n      case var v → {independent}\n", False
    yield "comment-only", "// " + text.replace("\n", " ") + "\nmodule CarrierPatterns Calculator\n", False


INFRASTRUCTURE = re.compile(
    r"\b(?:EOF|cleanup|OSError|EOFError|FileNotFoundError|PermissionError|TimeoutError|Traceback|errno"
    r"|DllNotFoundException|TypeInitializationException|FileNotFoundException|BadImageFormatException"
    r"|OutOfMemoryException|Win32Exception|Z3Exception|unmodeled|unclassified|supervision|infrastructure)\b"
    r"|inherited (?:pipe|stdout|stderr)|broken pipe|cannot terminate|process group"
    r"|permission denied|no such file|(?:failed|unable) to (?:launch|start)|could not (?:launch|start)"
    r"|launch failure|OS error|operating.system error"
    r"|selected compiler dependency|selected native manifest|selected compiler/native image"
    r"|image changed or was substituted|build failed"
    r"|\b(?-i:UNKNOWN)\b|solver[^\n]*(?:unknown|timeout|timed out)|(?:unknown|timeout)[^\n]*solver",
    re.IGNORECASE,
)
TIMEOUT = re.compile(r"timeout|timed out|deadline", re.IGNORECASE)
SUCCESS = re.compile(r"verification\s+passed\s*:", re.IGNORECASE)
FAILURE = re.compile(
    r"verification\s+failed\s*:|compilation failed|\b(?:[\w.]*Exception|[\w.]*Error|failure|failed)\s*:",
    re.IGNORECASE,
)
WRAPPER = re.compile(r"Verifi(?:er|cation)\s+command\s+exited", re.IGNORECASE)
EXPLICIT_TIMEOUT = re.compile(
    r"Verification failed: Verifier timeout after (?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?s: \S+"
)
BOOTSTRAP_REFUSAL = "Verification failed: Verifier timeout: overall deadline expired."


def failure_structure(error):
    output = str(error)
    if (not output.startswith("Verifier command exited 1:\n") or SUCCESS.search(output)
        or any(not re.match(r"Verifier command exited 1:\n", output[wrapper.start():])
               for wrapper in WRAPPER.finditer(output))):
        raise error
    return output


def control_failure(error):
    output = failure_structure(error)
    if INFRASTRUCTURE.search(output) or TIMEOUT.search(output):
        raise error
    return output


def reject_prerequisite(command, environment, refusal=None, *, explicit_timeout=False):
    if (refusal is None) != explicit_timeout:
        raise ValueError("Declare exactly one prerequisite refusal or ordinary timeout.")
    try:
        PROCESS.run(command, HERE, time.monotonic() + 120, environment)
    except RuntimeError as error:
        output = failure_structure(error)
        lines = output.splitlines()
        refusals = [line for line in lines if (
            EXPLICIT_TIMEOUT.fullmatch(line) if explicit_timeout else line == refusal)]
        if len(refusals) != 1:
            raise
        diagnostics = "\n".join(line for line in lines if line != refusals[0])
        if INFRASTRUCTURE.search(diagnostics) or TIMEOUT.search(diagnostics):
            raise
        if any(not re.fullmatch(r"(?:Verification failed: )?Verifier command exited 1:", line)
               for line in lines if line != refusals[0]):
            raise
        return output
    raise AssertionError("Prerequisite control unexpectedly succeeded.")


def assert_selected_compiler(output, environment):
    if (INFRASTRUCTURE.search(output) or TIMEOUT.search(output) or WRAPPER.search(output)
        or FAILURE.search(output)):
        raise AssertionError(f"Infrastructure/failure-shaped positive output:\n{output}")
    selected = Path(environment["CALOR_COMPILER_ROOT"]).resolve() / "src/Calor.Compiler/bin" \
        / environment.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll"
    identities = [line for line in output.splitlines()
                  if re.search(r"selected\s+compiler\s*:", line, re.IGNORECASE)]
    if identities != [f"Selected compiler: {selected}"]:
        raise AssertionError(f"Wrong selected compiler identity:\n{output}")


def record_outcome(expected):
    with COUNTER_LOCK:
        EXECUTED["accepted" if expected else "rejected"] += 1


def execution_counts():
    with COUNTER_LOCK:
        return dict(EXECUTED)


def execute(profile, text, expected, root=ROOT, deadline=None, environment=None, category=None, *, rejections=REJECTIONS):
    with tempfile.TemporaryDirectory(prefix="calor-carrier-pattern-control-") as temporary:
        workspace = Path(temporary)
        if text is not None:
            (workspace / "Calculator.calr").write_text(text, encoding="utf-8")
        env = dict(os.environ, CALOR_COMPILER_ROOT=str(root))
        env.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
        env.update(environment or {})
        deadline = min(time.monotonic() + 120, deadline or float("inf"))
        env["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(120, deadline - time.monotonic()))
        try:
            output = PROCESS.run(
                ["bash", str(HERE / "tasks/pattern-matching" / TASKS[profile][0] / "verify.sh"), str(workspace)],
                HERE, deadline, env)
        except RuntimeError as error:
            if expected:
                raise
            output = control_failure(error)
            # Only a real helper's exited, explicit behavioral failure is finite
            # rejection evidence; build/native/selection failures never count.
            behavioral = ("Input missing:", "Calor compilation failed:", "Verification failed: System.",
                          "Verification failed: Microsoft.")
            if not any(marker in output for marker in behavioral) or any(marker in output for marker in (
                "Selected compiler dependency", "Selected native manifest", "Selected compiler/native image",
                "Build FAILED", "DllNotFoundException", "TypeInitializationException", "FileNotFoundException",
                "BadImageFormatException", "OutOfMemoryException")):
                raise
            if category not in rejections or not any(marker in output for marker in rejections[category]):
                raise RuntimeError(f"Unknown/unmodeled {profile}/{category} rejection:\n{output}") from error
            record_outcome(False)
            return output
        if not expected:
            raise AssertionError(f"{profile}: unexpected acceptance:\n{output}")
        assert_selected_compiler(output, env)
        cases, counterfactuals = COUNTS[profile]
        required = (f"Verification passed: {TASKS[profile][1]}; native/reflected exact closed CLR input carrier; "
                    f"{cases} independent runtime cases; {counterfactuals} successful complete-case")
        if required not in output or "optional contracts execute." not in output:
            raise AssertionError(f"{profile}: missing complete native behavioral evidence:\n{output}")
        record_outcome(True)
        return output


def representatives(generate):
    rows = {profile: list(generate(profile)) for profile in TASKS}
    selected = [(profile, category, text, ok) for profile, cases in rows.items()
                for category, text, ok in cases if ok]
    refusals = {profile: {category: text for category, text, ok in cases if not ok}
                for profile, cases in rows.items()}
    seen = set()
    for profile, cases in refusals.items():
        for category in cases:
            if category in seen:
                continue
            target = list(TASKS)[len(seen) % len(TASKS)]
            if category not in refusals[target]:
                target = profile
            selected.append((target, category, refusals[target][category], False))
            seen.add(category)
    if len(selected) != 48 or seen != set(REJECTIONS):
        raise AssertionError("Incomplete representative carrier pattern categories.")
    return sorted(selected, key=lambda row: row[3])


def run_compatibility(old, current, deadline, archived, original_text, old_rejections):
    before = execution_counts()
    native = representatives(controls)
    def sequence(rows):
        return [(profile, category, ok) for profile, category, _, ok in rows]
    if sequence(archived) != sequence(native):
        raise AssertionError("Carrier pattern replay changed the original profile/category/verdict sequence.")

    def run_case(case):
        profile, category, text, ok = case
        if time.monotonic() >= deadline:
            raise RuntimeError("Carrier pattern compatibility exceeded its 600-second deadline.")
        try:
            output = execute(profile, text, ok, root, deadline, category=category, rejections=rejections)
            if not ok:
                identity = root.resolve() / "src/Calor.Compiler/bin" / os.environ.get(
                    "CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll"
                identities = [line for line in output.splitlines() if re.search(r"selected\s+compiler\s*:", line, re.I)]
                if identities != ([] if text is None else [f"Selected compiler: {identity}"]):
                    raise RuntimeError(f"Wrong selected compiler identity on refusal:\n{output}")
        except Exception as error:
            raise RuntimeError(f"{label}/{profile}/{category}: {error}") from error

    for label, root, cases, rejections in (("v0.29", old, archived, old_rejections),
                                           ("current", current, native, REJECTIONS)):
        with ThreadPoolExecutor(max_workers=2) as workers:
            for _ in workers.map(run_case, cases):
                pass
        print(f"{label}: all distinct native carrier pattern positive/adversarial categories executed.", flush=True)
    rejections = {"historical-ids": tuple(reason for reason in old_rejections["historical-ids"]
                                          if reason.startswith("Calor0006 "))}
    run_case(("pm004", "historical-ids", original_text, False))
    if execution_counts() != {"accepted": before["accepted"] + 48, "rejected": before["rejected"] + 49}:
        raise AssertionError("Incomplete actual old/current carrier pattern matrix.")
    print("Compatibility passed: 97 actual old/current carrier pattern entrypoints (48 accepted, 49 rejected).")


class CarrierPatternVerifierTests(unittest.TestCase):
    def test_required_pattern_inputs_are_distinct(self):
        for profile, closed, tag in (("pm004", "Calculator.Option<int>", "IsSome"),
                                     ("pm005", "Calculator.Result<int,string>", "IsOk")):
            positives = {category: text for category, text, ok in controls(profile) if ok}
            self.assertIn(f"case {closed} {{ {tag}: true }} v → v.Value", positives["property"])
            self.assertIn(f"case {closed} v when v.{tag} → v.Value", positives["type-guard"])
            self.assertIn(f"case var v when v.{tag} → v.Value", positives["guard"])
            with self.assertRaisesRegex(ValueError, "Unknown carrier pattern form"):
                source(profile, "unmodeled")

    def test_current_controls(self):
        before = dict(EXECUTED)
        for profile in TASKS:
            for category, text, expected in controls(profile):
                with self.subTest(profile=profile, category=category):
                    execute(profile, text, expected, category=category)
        self.assertEqual(EXECUTED, {"accepted": before["accepted"] + 24, "rejected": before["rejected"] + 47})

    def test_finite_rejections_reraise_supervision_and_infrastructure(self):
        failures = (
            "Verifier timeout after 120s: bash",
            "Verifier command exited 1:\nVerification failed: Verifier timeout after 120s: dotnet",
            "Verifier command exited 1:\nVerification failed: Verifier cleanup timeout: child did not exit",
            "Verifier command exited 1:\nCannot terminate verifier process group 1",
            "Verifier command exited 1:\nBuild FAILED",
            "Verifier command exited 1:\nVerification failed: System.DllNotFoundException: native",
            "Verifier command exited 1:\nUnknown failure",
        )
        for failure in failures:
            with self.subTest(failure=failure), patch.object(PROCESS, "run", side_effect=RuntimeError(failure)):
                with self.assertRaises(RuntimeError):
                    execute("pm004", source("pm004"), False)

    def test_actual_selected_guards_and_bootstrap_refusal(self):
        with tempfile.TemporaryDirectory(prefix="calor-carrier-pattern-selection-") as temporary:
            arm = Path(temporary).resolve()
            workspace = arm / "input"
            workspace.mkdir()
            (workspace / "Calculator.calr").write_text(source("pm004"), encoding="utf-8")
            command = ["bash", str(HERE / "tasks/pattern-matching" / TASKS["pm004"][0] / "verify.sh"), str(workspace)]

            def reject(changes, refusal=None, *, explicit_timeout=False):
                environment = dict(os.environ, CALOR_COMPILER_ROOT=str(ROOT))
                environment.update(changes)
                reject_prerequisite(command, environment, refusal, explicit_timeout=explicit_timeout)

            reject({"CALOR_COMPILER_ROOT": ""},
                   "Verification failed: CALOR_COMPILER_ROOT must name a compiler checkout, not an empty path.")
            reject({"CALOR_COMPILER_CONFIGURATION": "../Release"},
                   "Verification failed: CALOR_COMPILER_CONFIGURATION must be a nonempty directory name within the selected compiler root.")
            configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
            relative = Path("src/Calor.Compiler/bin") / configuration / "net10.0"
            reject({"CALOR_COMPILER_ROOT": str(arm)},
                   f"Verification failed: Selected compiler dependency missing: {arm / relative / 'calor.dll'}; build the selected root first.")
            shutil.copytree(ROOT / relative, arm / relative)
            (arm / ".github").mkdir()
            manifest = ".github/z3-binaries-4.15.7.sha256"
            shutil.copyfile(ROOT / manifest, arm / manifest)
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            for filename in (native, "Microsoft.Z3.dll"):
                image = arm / relative / filename
                original = image.read_bytes()
                image.write_bytes(b"corrupt native prerequisite")
                reject({"CALOR_COMPILER_ROOT": str(arm)},
                       f"Verification failed: Selected native manifest mismatch: {image}")
                image.write_bytes(original)
            (arm / manifest).unlink()
            reject({"CALOR_COMPILER_ROOT": str(arm)},
                   f"Verification failed: [Errno 2] No such file or directory: {str(arm / manifest)!r}")
            reject({"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, BOOTSTRAP_REFUSAL)
        print("Executed 6 actual selected-root/configuration/native infrastructure guards and "
              "1 exact 0.001-second global/bootstrap prerequisite refusal; zero behavioral or entry-timeout credit.")

    def test_actual_helper_image_substitution(self):
        native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
        for filename in ("calor.dll", native):
            with self.subTest(image=filename), tempfile.TemporaryDirectory(prefix="calor-carrier-pattern-image-") as temporary:
                arm = Path(temporary)
                relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
                shutil.copytree(ROOT / relative, arm / relative)
                (arm / ".github").mkdir()
                shutil.copyfile(ROOT / ".github/z3-binaries-4.15.7.sha256", arm / ".github/z3-binaries-4.15.7.sha256")
                (arm / "Calculator.calr").write_text(source("pm004"), encoding="utf-8")
                run = PROCESS.run

                def substitute(command, cwd, deadline, env=None):
                    output = run(command, cwd, deadline, env)
                    image = arm / relative / filename
                    image.write_bytes(image.read_bytes() + b"substitution")
                    return output

                with patch.dict(os.environ, {"CALOR_COMPILER_ROOT": str(arm)}), \
                        patch.object(sys, "argv", ["verify-logic.py", "pm004", str(arm)]), \
                        patch.object(PROCESS, "run", side_effect=substitute), \
                        self.assertRaisesRegex(RuntimeError, "image changed or was substituted"):
                    PROCESS.main()
        print("Executed 2 actual carrier-pattern helper-build image substitution controls.")


class CarrierPatternAdmissionTests(unittest.TestCase):
    infrastructure = (
        "UNKNOWN", "solver returned unknown", "solver timed out", "solver timeout",
        "EOF supervision failure", "inherited stdout pipe", "broken pipe",
        "Verifier cleanup timeout", "Cannot terminate verifier process group 123",
        "OSError: launch failure", "EOFError: missing EOF", "TimeoutError: process start",
        "FileNotFoundError: missing executable", "PermissionError: permission denied",
        "errno 8: OS error", "no such file or directory", "unable to launch dotnet",
        "could not start subprocess", "operating-system error", "Traceback (most recent call last):",
        "System.DllNotFoundException", "System.TypeInitializationException",
        "System.FileNotFoundException", "System.BadImageFormatException",
        "System.OutOfMemoryException", "System.Win32Exception", "Microsoft.Z3.Z3Exception",
        "Selected compiler dependency missing", "Selected native manifest mismatch",
        "Selected compiler/native image changed", "Build FAILED",
        "global deadline expired", "Verifier timeout after 2s: dotnet",
        "unclassified supervision failure",
    )

    def test_execute_finite_declared_diagnostics_never_mask_failures(self):
        outer = "Verifier command exited 1:\n"
        declared = "Verification failed: Calor compilation failed:\ninvalid source diagnostic\n"
        failures = [outer + declared + failure + "\n" for failure in self.infrastructure]
        failures += [outer + "Verification failed: " + outer + declared + failure + "\n"
                     for failure in self.infrastructure]
        for status in ("0", "2", "-6", "137", "139", "1garbage", "+1"):
            failures += [f"Verifier command exited {status}:\n" + declared,
                         outer + f"Verification failed: Verifier command exited {status}:\n" + declared]
        failures += [
            declared, "Verifier command exited 1\n" + declared,
            outer + "Verification failed: Verifier command exited 1\n" + declared,
            outer + "Verifier command exited1:\n" + declared,
            outer + "Verifier command exited 1: suffixed\n" + declared,
            outer + "verification command exited 1:\n" + declared,
            outer + "Verification passed: UnwrapOrDefault\n" + declared,
        ]
        with patch.dict(EXECUTED, {"accepted": 0, "rejected": 0}, clear=True):
            for output in failures:
                error = RuntimeError(output)
                with self.subTest(output=output), patch.object(PROCESS, "run", side_effect=error):
                    with self.assertRaises(RuntimeError) as raised:
                        execute("pm004", "invalid", False, category="invalid-source")
                    self.assertIs(raised.exception, error)
            for output in (outer + declared, outer + "Verification failed: " + outer + declared):
                with patch.object(PROCESS, "run", side_effect=RuntimeError(output)):
                    execute("pm004", "invalid", False, category="invalid-source")
            self.assertEqual(EXECUTED, {"accepted": 0, "rejected": 2})
        print(f"Checked {len(failures)} contaminated finite failures and 2 exact exited-1 controls; synthetic counters isolated.")

    def test_execute_propagates_actual_os_eof_timeout_exceptions(self):
        with patch.dict(EXECUTED, {"accepted": 0, "rejected": 0}, clear=True):
            for kind in (OSError, EOFError, TimeoutError):
                for expected in (False, True):
                    error = kind("Calor compilation failed: declared diagnostic with infrastructure failure")
                    with self.subTest(kind=kind, expected=expected), patch.object(PROCESS, "run", side_effect=error):
                        with self.assertRaises(kind) as raised:
                            execute("pm004", "invalid", expected, category="invalid-source")
                        self.assertIs(raised.exception, error)
            self.assertEqual(EXECUTED, {"accepted": 0, "rejected": 0})
        print("Checked 6 actual OSError/EOFError/TimeoutError propagation paths; synthetic counters isolated.")

    def test_native_unknown_visibility_does_not_mask_solver_unknown(self):
        output = ("Verifier command exited 1:\nVerification failed: Verifier command exited 1:\n"
                  "Verification failed: System.InvalidOperationException: Calor compilation failed:\n"
                  "Calculator.calr:5:24 Calor0122 Unknown visibility 'UnwrapOrDefault'.\n")
        unknown = source("pm004").replace("UnwrapOrDefault public", "UnwrapOrDefault pub")
        with patch.dict(EXECUTED, {"accepted": 0, "rejected": 0}, clear=True):
            with patch.object(PROCESS, "run", side_effect=RuntimeError(output)):
                execute("pm004", unknown, False, category="invalid-source")
            for contamination in ("UNKNOWN", "solver returned unknown", "unknown result from solver"):
                error = RuntimeError(output + contamination + "\n")
                with self.subTest(contamination=contamination), patch.object(PROCESS, "run", side_effect=error):
                    with self.assertRaises(RuntimeError) as raised:
                        execute("pm004", unknown, False, category="invalid-source")
                    self.assertIs(raised.exception, error)
            self.assertEqual(execution_counts(), {"accepted": 0, "rejected": 1})
        print("Checked native Calor0122 unknown visibility versus 3 UNKNOWN/solver-unknown contaminations; "
              "synthetic counters isolated.")

    def test_execute_positive_unique_complete_identity_and_clean_evidence(self):
        environment = {"CALOR_COMPILER_ROOT": str(ROOT) + "/../" + ROOT.name,
                       "CALOR_COMPILER_CONFIGURATION": "Release"}
        selected = ROOT / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
        identity = f"Selected compiler: {selected}\n"
        rejected = 0
        with patch.dict(EXECUTED, {"accepted": 0, "rejected": 0}, clear=True):
            for profile in TASKS:
                cases, counterfactuals = COUNTS[profile]
                evidence = (f"Verification passed: {TASKS[profile][1]}; native/reflected exact closed CLR input carrier; "
                            f"{cases} independent runtime cases; {counterfactuals} successful complete-case "
                            "arm/case/payload/default/input-output counterfactuals.\n"
                            "Limits: finite evidence; optional contracts execute.\n")
                success = identity + evidence
                failures = [
                    evidence, success.replace(str(selected), str(selected) + ".other"),
                    success.replace("/Release/net10.0/", "/Other/net10.0/"),
                    success.replace(str(ROOT), str(ROOT.parent / "other-root")),
                    identity + success, "  " + success,
                    success + "  Selected compiler: wrong-root\n",
                    success + "warning: Selected compiler: mixed-extra\n",
                    success + "  sElEcTeD CoMpIlEr : alternate\n",
                    success + identity.rstrip() + " suffixed\n",
                ]
                failures += [success + failure + "\n" for failure in self.infrastructure]
                failures += [success + failure + "\n" for failure in (
                    "Verification failed: Wrong output", "Calor compilation failed:",
                    "Verifier command exited 0:", "Verifier command exited 1:",
                    "System.InvalidOperationException: wrong output",
                    "System.NullReferenceException: unexpected failure", "error: wrong output",
                )]
                for output in failures:
                    with self.subTest(profile=profile, output=output), patch.object(PROCESS, "run", return_value=output):
                        with self.assertRaises(AssertionError):
                            execute(profile, source(profile), True, environment=environment)
                    rejected += 1
                with patch.object(PROCESS, "run", return_value=success):
                    execute(profile, source(profile), True, environment=environment)
            self.assertEqual(EXECUTED, {"accepted": 2, "rejected": 0})
        print(f"Checked {rejected} positive identity/failure adversaries and 2 clean controls; synthetic counters isolated.")

    def test_explicit_prerequisite_and_timeout_guards_do_not_mask_contamination(self):
        outer = "Verifier command exited 1:\n"
        refusal = "Verification failed: Selected native manifest mismatch: /selected/libz3.dylib"
        ordinary_timeout = "Verification failed: Verifier timeout after 0.001s: dotnet"
        missing_manifest = "Verification failed: [Errno 2] No such file or directory: '/selected/.github/z3-binaries-4.15.7.sha256'"
        rejected = 0
        for declared, options in ((refusal, {"refusal": refusal}),
                                  (missing_manifest, {"refusal": missing_manifest}),
                                  (ordinary_timeout, {"explicit_timeout": True}),
                                  (BOOTSTRAP_REFUSAL, {"refusal": BOOTSTRAP_REFUSAL})):
            valid = outer + declared + "\n"
            failures = [valid + failure + "\n" for failure in self.infrastructure]
            failures += [outer + f"Verification failed: Verifier command exited {status}:\n" + declared + "\n"
                         for status in ("0", "2", "-6", "137", "139", "1garbage")]
            failures += [valid + "Verification passed: UnwrapOrDefault\n", valid + declared + "\n",
                         valid + "unexpected unmodeled diagnostic\n"]
            for output in failures:
                error = RuntimeError(output)
                with self.subTest(options=options, output=output), patch.object(PROCESS, "run", side_effect=error):
                    with self.assertRaises(RuntimeError) as raised:
                        reject_prerequisite(["unused"], {}, **options)
                    self.assertIs(raised.exception, error)
                rejected += 1
            with patch.object(PROCESS, "run", side_effect=RuntimeError(valid)):
                self.assertEqual(reject_prerequisite(["unused"], {}, **options), valid)
        bootstrap_error = RuntimeError(outer + BOOTSTRAP_REFUSAL + "\n")
        with patch.object(PROCESS, "run", side_effect=bootstrap_error):
            with self.assertRaises(RuntimeError) as raised:
                reject_prerequisite(["unused"], {}, explicit_timeout=True)
            self.assertIs(raised.exception, bootstrap_error)
        with patch.dict(EXECUTED, {"accepted": 0, "rejected": 0}, clear=True), \
                patch.object(PROCESS, "run", side_effect=bootstrap_error):
            with self.assertRaises(RuntimeError) as raised:
                execute("pm004", "invalid", False, category="invalid-source")
            self.assertIs(raised.exception, bootstrap_error)
            self.assertEqual(EXECUTED, {"accepted": 0, "rejected": 0})
        for kind in (OSError, EOFError, TimeoutError):
            error = kind(ordinary_timeout)
            with patch.object(PROCESS, "run", side_effect=error):
                with self.assertRaises(kind) as raised:
                    reject_prerequisite(["unused"], {}, explicit_timeout=True)
                self.assertIs(raised.exception, error)
        with patch.object(PROCESS, "run", return_value=refusal):
            with self.assertRaises(AssertionError):
                reject_prerequisite(["unused"], {}, refusal)
        print(f"Checked {rejected} contaminated prerequisite/timeout refusals, 4 exact refusals, "
              "2 bootstrap non-admission paths, 3 direct exception paths and 1 success-shaped refusal.")


class CarrierPatternSchedulingTests(unittest.TestCase):
    def setUp(self):
        self.decoy = patch.dict(controls.__globals__, {"converted_decoy": lambda: "synthetic raw control"})
        self.decoy.start()
        self.addCleanup(self.decoy.stop)
        self.native = representatives(controls)
        self.archived = [(p, c, "old:" + text if text is not None else None, ok)
                         for p, c, text, ok in self.native]
        self.final = "untranslated original"
        self.old_rejections = {**REJECTIONS, "historical-ids": ("Calor0006 retired module",)}
        self.old, self.current = Path("/synthetic/old"), Path("/synthetic/current")

    def replay(self, deadline):
        run_compatibility(self.old, self.current, deadline, self.archived, self.final, self.old_rejections)

    def test_isolated_two_worker_arms_keep_all_cases_and_exact_counters(self):
        barrier, lock = Barrier(2), Lock()
        seen = []
        active = peak = 0
        total_deadline = time.monotonic() + 30

        def verify(profile, text, expected, root, deadline, category, rejections):
            nonlocal active, peak
            self.assertEqual(deadline, total_deadline)
            if category == "historical-ids":
                self.assertEqual((root, text, active, len(seen)), (self.current, self.final, 0, 96))
            else:
                selected = self.archived if root == self.old else self.native
                self.assertIn((profile, category, text, expected), selected)
                self.assertIs(rejections, self.old_rejections if root == self.old else REJECTIONS)
                with lock:
                    if root == self.current:
                        self.assertEqual(sum(r == self.old for r, _, _ in seen), 48)
                    active += 1
                    peak = max(peak, active)
                    self.assertLessEqual(active, 2)
                barrier.wait(timeout=5)
                with lock:
                    active -= 1
            with lock:
                seen.append((root, profile, category))
            record_outcome(expected)
            image = root.resolve() / "src/Calor.Compiler/bin" / os.environ.get(
                "CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll"
            return f"Selected compiler: {image}" if text is not None else "Input missing:"

        with patch.dict(EXECUTED, {"accepted": 7, "rejected": 9}, clear=True), \
                patch.dict(run_compatibility.__globals__, {"execute": verify}), patch("sys.stdout", new_callable=io.StringIO):
            self.replay(total_deadline)
            self.assertEqual(execution_counts(), {"accepted": 55, "rejected": 58})
        self.assertEqual(peak, 2)
        self.assertEqual(len(set(seen)), 97)

    def test_deadline_worker_failure_and_changed_sequence_never_complete(self):
        with patch.dict(EXECUTED, {"accepted": 0, "rejected": 0}, clear=True), \
                patch.dict(run_compatibility.__globals__, {"execute": unittest.mock.Mock()}) as namespace:
            with self.assertRaisesRegex(RuntimeError, "600-second deadline"):
                self.replay(time.monotonic() - 1)
            namespace["execute"].assert_not_called()
            error = EOFError("inherited stdout EOF supervision failure")
            namespace["execute"].side_effect = error
            with self.assertRaises(RuntimeError) as raised:
                self.replay(time.monotonic() + 30)
            self.assertIs(raised.exception.__cause__, error)
            self.archived.reverse()
            with self.assertRaisesRegex(AssertionError, "sequence"):
                self.replay(time.monotonic() + 30)
            self.assertEqual(execution_counts(), {"accepted": 0, "rejected": 0})


if __name__ == "__main__":
    result = unittest.main(verbosity=2, exit=False).result
    print(f"Executed {sum(EXECUTED.values())} actual carrier pattern entrypoints "
          f"({EXECUTED['accepted']} accepted, {EXECUTED['rejected']} rejected).")
    sys.exit(0 if result.wasSuccessful() else 1)
