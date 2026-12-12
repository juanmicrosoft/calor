#!/usr/bin/env python3
"""Six original effects prompts, actual entrypoints, no agent or host IO."""

from concurrent.futures import ThreadPoolExecutor
import importlib.util
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import time
from threading import Lock
import unittest
from unittest.mock import patch
import uuid


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASKS = {
    "eff001": ("01_console_write", "SayHello", "string:name", "void", "cw",
               "System.Console.WriteLine(name)"),
    "eff002": ("02_console_read", "ReadInput", "", "string", "cr,throw",
               "let string?:line = System.Console.ReadLine()\n"
               "if line != null\n  return line\n"
               'throw "Outside supplied non-null line controls"'),
    "eff003": ("03_file_read", "ReadFile", "string:path", "string", "fs:r",
               "return System.IO.File.ReadAllText(path)"),
    "eff004": ("04_file_write", "WriteFile", "string:path, string:content", "void", "fs:w",
               "System.IO.File.WriteAllText(path, content)"),
    "eff005": ("05_network_effect", "FetchUrl", "string:url", "string", "net:r",
               'return "Response from: " + url'),
    "eff006": ("06_multiple_effects", "LogToFileAndConsole", "string:path, string:message", "void", "cw,fs:w",
               "System.Console.WriteLine(message)\n"
               "System.IO.File.AppendAllText(path, message)"),
}
COUNTS = {"eff001": 16, "eff002": 12, "eff003": 128, "eff004": 128, "eff005": 16, "eff006": 128}
# Independent native codecs: these decoys read or write bytes without the BCL
# text APIs whose output/state coupling the verifier checks.
DECODE = """  func Decode private (byte[]:bytes) → string
    var string:text = ""
    var int:i = 0
    while i < bytes.Length
      let int:first = (int)bytes[i]
      set i i + 1
      var int:scalar = first
      var int:count = 0
      if first >= 240
        set scalar first % 8
        set count 3
      else if first >= 224
        set scalar first % 16
        set count 2
      else if first >= 192
        set scalar first % 32
        set count 1
      while count > 0
        set scalar scalar * 64 + (int)bytes[i] % 64
        set i i + 1
        set count count - 1
      if scalar > 65535
        set scalar scalar - 65536
        set text text + (char)(55296 + scalar / 1024)
        set text text + (char)(56320 + scalar % 1024)
      else
        set text text + (char)scalar
    return text
"""
ENCODE = """  func Encode private (string:text) → byte[]
    let List<byte>:bytes = new List<byte>()
    var int:i = 0
    while i < text.Length
      var int:scalar = (int)text[i]
      set i i + 1
      if scalar >= 55296 && scalar <= 56319
        set scalar 65536 + (scalar - 55296) * 1024 + ((int)text[i] - 56320)
        set i i + 1
      if scalar >= 65536
        bytes.Add((byte)(240 + scalar / 262144))
        bytes.Add((byte)(128 + scalar / 4096 % 64))
        bytes.Add((byte)(128 + scalar / 64 % 64))
        bytes.Add((byte)(128 + scalar % 64))
      else if scalar >= 2048
        bytes.Add((byte)(224 + scalar / 4096))
        bytes.Add((byte)(128 + scalar / 64 % 64))
        bytes.Add((byte)(128 + scalar % 64))
      else if scalar >= 128
        bytes.Add((byte)(192 + scalar / 64))
        bytes.Add((byte)(128 + scalar % 64))
      else
        bytes.Add((byte)scalar)
    return bytes.ToArray()
"""

def load(name, filename):
    specification = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(specification)
    specification.loader.exec_module(module)
    return module


ENGINE = load("effects_shared_engine", "lib/verify-logic.py")

# Same finite-admission boundaries as test-async-verifiers.py (8cc800185).
INFRASTRUCTURE = re.compile(
    r"\b(?:EOF|cleanup|OSError|FileNotFoundError|PermissionError|TimeoutError|Traceback|errno"
    r"|DllNotFoundException|BadImageFormatException|Win32Exception|Z3Exception)\b"
    r"|inherited (?:pipe|stdout)|broken pipe|cannot terminate|process group"
    r"|permission denied|no such file|(?:failed|unable) to (?:launch|start)|could not (?:launch|start)"
    r"|launch failure|OS error|operating.system error"
    r"|\b(?-i:UNKNOWN)\b|solver[^\n]*(?:unknown|timeout|timed out)|(?:unknown|timeout)[^\n]*solver",
    re.IGNORECASE,
)
TIMEOUT = re.compile(r"timeout|timed out|deadline", re.IGNORECASE)
EFFECT_LIMITS = ("Limits: finite non-null strings and owned IO, deterministic restored console; "
                 "process supervision, not a sandbox or universal body proof. "
                 "No real network, EOF/null, missing-file or encoding policy.")


def control_failure(error, *, allow_timeout=False):
    output = str(error)
    wrappers = list(re.finditer(r"Verifier command exited\b", output))
    explicit_timeout = re.search(r"^Effects candidate execution timeout after 5s\.$", output, re.MULTILINE)
    if (INFRASTRUCTURE.search(output)
        or re.search(r"\bdeadline\b", output, re.IGNORECASE)
        or any(not re.match(r"Verifier command exited 1:\n", output[wrapper.start():]) for wrapper in wrappers)
        or "Verification passed:" in output):
        raise error
    if TIMEOUT.search(output) and not (allow_timeout and explicit_timeout):
        raise error
    if allow_timeout and not explicit_timeout:
        raise error
    if not re.match(r"Verifier command exited 1:\n", output):
        raise error
    return output


def assert_selected_compiler(test, output, environment):
    # The unchanged engine's exact success disclaimer names EOF as untested.
    # Do not exempt arbitrary Limits-prefixed diagnostics or appended failures.
    diagnostics = "\n".join(line for line in output.splitlines() if line != EFFECT_LIMITS)
    if (INFRASTRUCTURE.search(diagnostics) or TIMEOUT.search(diagnostics)
        or "Verifier command exited" in output or "Verification failed:" in output):
        raise AssertionError(f"Infrastructure-shaped positive output:\n{output}")
    assert_compiler_identity(test, output, environment)


def assert_compiler_identity(test, output, environment):
    root = Path(environment["CALOR_COMPILER_ROOT"]).resolve()
    configuration = environment.get("CALOR_COMPILER_CONFIGURATION", "Debug")
    expected = f"Selected compiler: {root / 'src/Calor.Compiler/bin' / configuration / 'net10.0/calor.dll'}"
    test.assertEqual([line for line in output.splitlines() if re.search(r"selected\s+compiler\s*:", line, re.IGNORECASE)],
                     [expected], output)
    return expected


def assert_execution_phase(test, output, environment, *, timed_out=False):
    selected = assert_compiler_identity(test, output, environment)
    entered = ("Effects candidate execution entered: eff005 FetchUrl; "
               f"compiler={selected.removeprefix('Selected compiler: ')}; "
               f"token={environment['CALOR_EFFECTS_EXECUTION_TOKEN']}")
    test.assertEqual([line for line in output.splitlines() if "Effects candidate execution entered:" in line],
                     [entered], output)
    if timed_out:
        test.assertEqual(sorted(line for line in output.splitlines() if line), sorted([
            "Verifier command exited 1:", "Verification failed: Verifier command exited 1:",
            selected, entered, "Effects candidate execution timeout after 5s.",
        ]), output)


RAW_PAYLOAD = 'return "raw";'


def raw_frame(depth):
    """Exact native raw statement frame; source() adds four columns to every body line."""
    payload = " " * (4 + depth) + RAW_PAYLOAD
    return f"{' ' * depth}raw statement {len(payload.encode('utf-8'))}\n{' ' * depth}{RAW_PAYLOAD}"


def local_cases():
    raw = "Raw interop cannot establish native effects behavior."
    retired = "Local func declarations are removed. Use a let binding with a lambda instead."
    # The current parser rejects nested func declarations before an AST can
    # reach the native raw scan; a lambda binding is the native local helper.
    yield (source("eff005", body="func Local (string:value) → string\n" + raw_frame(2)
                  + '\nreturn "Response from: " + url'), False, retired)
    yield (source("eff005", body="func Local (string:value) → string\n"
                  "  func Nested (string:item) → string\n" + raw_frame(4)
                  + '\n  return value\nreturn "Response from: " + url'), False, retired)
    yield (source("eff005", body="func Local (string:value) → string\n  return value\n"
                  'return "Response from: " + Local(url)'), False, retired)
    binding = "let Func<string,string>:Local ! = static (string:value) ! =>\n"
    yield (source("eff005", body=binding + '  return value\nreturn "Response from: " + Local(url)'),
           True, None)
    yield (source("eff005", body=binding + raw_frame(2) + '\nreturn "Response from: " + url'), False, raw)


def source(profile, *, body=None, effects=None, signature=None):
    """Native control text; effects="" writes the pure row and effects=False omits the row."""
    _, name, parameters, output, required, original = TASKS[profile]
    declaration = signature or f"func {name} ({parameters}) → {output}"
    codes = required if effects is None else effects
    lines = [] if codes is False else ["! " + codes if codes else "!"]
    lines += (original if body is None else body).splitlines()
    return "module Effects Effects\n  " + declaration + "\n" + "".join("    " + line + "\n" for line in lines)


def cases(profile):
    _, name, parameters, output, required, original = TASKS[profile]
    signature = f"func {name} ({parameters}) → {output}"
    wrong = 'return "constant"' if output == "string" else ""
    unrelated = source(profile).replace("module Effects Effects\n", "").replace(f"func {name} ", "func Unrelated ")
    if profile == "eff002":
        equivalent = original.replace("line", "supplied")
    elif output == "string":
        equivalent = original.replace("return ", "let string:value = ", 1) + "\nreturn value"
    else:
        parameter = "name" if profile == "eff001" else "content" if profile == "eff004" else "message"
        equivalent = f"let string:value = {parameter}\n" + original.replace(parameter + ")", "value)")
    controls = [
        (source(profile), True, None),
        (source(profile, body=equivalent, effects=required + ",mut"), True, None),
        (source(profile, effects=""), False, "Original declared effects missing"),
        (source(profile, body=wrong), False, "Wrong instrumented effects baseline" if profile == "eff005"
         else "Required resolved BCL effects operation missing"),
        # A private callable infers its row, so the private control omits its own row.
        (source(profile, signature=signature.replace(f"func {name} ", f"func {name} private "), effects=False),
         False, "Wrong public effects signature"),
        (source(profile, signature=signature.replace("→ " + output, "→ object")), False,
         "Wrong public effects signature"),
        (source(profile, effects="", body=wrong) + unrelated, False, "Original declared effects missing"),
        ("// " + source(profile).replace("\n", " ") + "\nmodule Effects Effects\n", False, "Expected exactly one"),
        (source(profile) + unrelated.replace("func Unrelated ", f"func {name} "), False,
         "Expected exactly one native module function named " + name),
    ]
    if parameters:
        controls.append((source(profile, signature=signature.replace("string:", "int:", 1), body=wrong),
                         False, "Wrong public effects signature"))
    if profile == "eff002":
        controls += [
            (source(profile, body='let string?:unused = System.Console.ReadLine()\nreturn "constant"'),
             False, "Wrong instrumented effects baseline"),
            (source(profile, body="let string?:unused = System.Console.ReadLine()\nreturn ReadLine()")
             + '  func ReadLine private () → string\n    return "constant"\n',
             False, "Wrong instrumented effects baseline"),
        ]
    if profile == "eff003":
        controls += [
            (source(profile, body='let string:unused = System.IO.File.ReadAllText(path)\nreturn "constant"'),
             False, "Wrong instrumented effects baseline"),
            (source(profile, body="let string:unused = System.IO.File.ReadAllText(path)\n"
                    "return Decode(System.IO.File.ReadAllBytes(path))") + DECODE,
             False, "Effects coupling failed: ReadAllText"),
            (source(profile, body="let string:value = System.IO.File.ReadAllText(path)\n"
                    'if value == "counterfactual file content"\n  throw "mutant failed"\nreturn value',
                    effects="fs:r,throw"),
             False, "Effects counterfactual runtime failed; exceptions are not dependence evidence"),
        ]
    if profile == "eff004":
        controls.append((source(profile, effects="fs:w,mut,alloc", body=original
                         + "\nSystem.IO.File.WriteAllBytes(path, Encode(content))") + ENCODE,
                         False, "Effects coupling failed: WriteAllText"))
    if profile == "eff005":
        controls += [
            (source(profile, body='return url + "Response from: "'), False, "Wrong instrumented effects baseline"),
            (source(profile, body='return "Response from: " + "constant"'), False,
             "Wrong instrumented effects baseline"),
            (source(profile, body="System.Console.WriteLine(url)\n" + original, effects="net:r,cw"),
             False, "FetchUrl is a simulation"),
        ]
    if profile == "eff006":
        controls += [
            (source(profile, effects="cw"), False, "Original declared effects missing"),
            (source(profile, effects="fs:w"), False, "Original declared effects missing"),
            (source(profile, body=original.replace("AppendAllText", "WriteAllText")), False,
             "Required resolved BCL effects operation missing"),
            (source(profile, body=original.replace("message)", '"constant")')), False,
             "Effects BCL provenance/arguments"),
            (source(profile, effects="cw,fs:rw,mut,alloc", body=
                    "let string:initial = System.IO.File.ReadAllText(path)\n" + original
                    + "\nSystem.IO.File.WriteAllBytes(path, Encode(initial + message))") + ENCODE,
             False, "Effects coupling failed: AppendAllText"),
        ]
    return controls


class EffectsVerifierTests(unittest.TestCase):
    count_lock = Lock()
    entry_points_attempted = 0
    entry_points_executed = 0
    positives = 0
    negatives = 0
    bounded_timeouts = 0
    bootstrap_refusals = 0
    native_refusals = 0

    @classmethod
    def tearDownClass(cls):
        print(f"Validated {cls.entry_points_executed} of {cls.entry_points_attempted} attempted real effects verify.sh controls: "
              f"{cls.positives} positive, {cls.negatives} rejected, {cls.bootstrap_refusals} bootstrap refusals.")
        print(f"Rejection categories: {cls.negatives - cls.bounded_timeouts - cls.native_refusals} finite, "
              f"{cls.bounded_timeouts} selected-runtime timeouts, {cls.native_refusals} native-image refusals; "
              f"{cls.bootstrap_refusals} bootstrap refusals have zero behavioral credit.")

    def verify(self, profile, text, expected=True, *, env=None, detail=None, deadline=None,
               allow_timeout=False):
        if allow_timeout and (expected or detail != "timeout"):
            raise ValueError("Only explicit negative bounded-timeout controls may opt in.")
        with tempfile.TemporaryDirectory(prefix="calor-effects-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Effects.calr").write_text(text, encoding="utf-8")
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            environment.pop("CALOR_EFFECTS_EXECUTION_TIMEOUT_SECONDS", None)
            environment.pop("CALOR_EFFECTS_EXECUTION_TOKEN", None)
            environment.update(env or {})
            if allow_timeout:
                environment.setdefault("CALOR_EFFECTS_EXECUTION_TIMEOUT_SECONDS", "5")
            if "CALOR_EFFECTS_EXECUTION_TIMEOUT_SECONDS" in environment:
                if profile != "eff005" or environment["CALOR_EFFECTS_EXECUTION_TIMEOUT_SECONDS"] != "5":
                    raise ValueError("Only the five-second FetchUrl execution-phase control is supported.")
                environment["CALOR_EFFECTS_EXECUTION_TOKEN"] = uuid.uuid4().hex
            command = [str(HERE / "tasks/effects-system" / TASKS[profile][0] / "verify.sh"), str(workspace)]
            deadline = min(deadline or time.monotonic() + 120, time.monotonic() + 120)
            budget = float(environment.get("CALOR_LOGIC_TIMEOUT_SECONDS", "120"))
            if 0 < budget <= 120:
                # Give the nested helper time to terminate its own process groups.
                remaining = deadline - time.monotonic() - 1
                if remaining <= 0:
                    raise RuntimeError("Effects entrypoint supervision deadline expired.")
                environment["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(budget, remaining))
            with type(self).count_lock:
                type(self).entry_points_attempted += 1
            try:
                output = ENGINE.run(command, HERE, deadline, env=environment)
                passed = True
            except RuntimeError as error:
                output = control_failure(error, allow_timeout=allow_timeout)
                if allow_timeout:
                    assert_execution_phase(self, output, environment, timed_out=True)
                passed = False
            self.assertEqual(passed, expected, output)
            if expected:
                assert_selected_compiler(self, output, environment)
                self.assertIn(f"Verification passed: {TASKS[profile][1]}; original declared effects, native/CLR signatures, "
                              f"{COUNTS[profile]} runtime cases and BCL output/state coupling.", output)
                self.assertIn("process supervision, not a sandbox", output)
                if "CALOR_EFFECTS_EXECUTION_TIMEOUT_SECONDS" in environment:
                    assert_execution_phase(self, output, environment)
            if detail:
                self.assertIn(detail, output)
            with type(self).count_lock:
                type(self).entry_points_executed += 1
                if expected:
                    type(self).positives += 1
                else:
                    type(self).negatives += 1
                    if allow_timeout:
                        type(self).bounded_timeouts += 1
            return output

    def test_original_prompt_controls(self):
        for profile in TASKS:
            for text, expected, detail in cases(profile):
                with self.subTest(profile=profile, expected=expected, detail=detail):
                    self.verify(profile, text, expected, detail=detail)

    def test_namespaces_and_retired_source(self):
        native = source("eff005")
        for header in ("module Effects", "module Label Effects.Nested"):
            with self.subTest(header=header):
                self.verify("eff005", native.replace("module Effects Effects", header))
        retired = [
            ("eff005", native.replace("string:url", "str:url"),
             "Type alias 'str' is retired. Use the C# type 'string'."),
            ("eff005", native.replace("    return", "    let i32:unused = 0\n    return"),
             "Type alias 'i32' is retired. Use the C# type 'int'."),
            ("eff002", source("eff002").replace("string?:line", "?string:line"),
             "Use a C# type spelling with suffix arrays and nullability, such as 'int[]' or 'string?'."),
            ("eff005", native.replace('"Response from: " + url', '(+ "Response from: " url)'),
             "Expected expression but found Plus"),
        ]
        for profile, text, detail in retired:
            with self.subTest(retired=detail):
                output = self.verify(profile, text, False, detail="Calor compilation failed (original parse)")
                self.assertIn("Calor0100 " + detail, output)

    def test_native_local_helpers_and_nested_raw(self):
        for text, expected, detail in local_cases():
            with self.subTest(expected=expected, detail=detail):
                self.verify("eff005", text, expected, detail=detail)

    def test_supervision_failures_are_not_finite_rejections(self):
        before = (type(self).entry_points_attempted, type(self).entry_points_executed, type(self).positives, type(self).negatives,
                  type(self).bounded_timeouts, type(self).bootstrap_refusals, type(self).native_refusals)
        outer = "Verifier command exited 1:\n"
        configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
        selected = COMPILER_ROOT / "src/Calor.Compiler/bin" / configuration / "net10.0/calor.dll"
        identity = f"Selected compiler: {selected}\n"
        infrastructure = [
            "Verifier cleanup timeout: child did not exit by the deadline.",
            "EOF supervision failure", "inherited stdout pipe", "broken pipe",
            "Cannot terminate verifier process group 123",
            "UNKNOWN", "solver returned unknown", "solver timed out", "solver timeout",
            "OSError: launch failure", "FileNotFoundError: missing executable",
            "PermissionError: permission denied", "TimeoutError: process start",
            "errno 8: OS error", "no such file or directory", "unable to launch dotnet",
            "could not start subprocess", "operating-system error", "Traceback (most recent call last):",
            "System.DllNotFoundException: Microsoft.Z3", "System.BadImageFormatException",
        ]
        errors = infrastructure + [outer + "Verification failed: " + error for error in infrastructure]
        errors += [
            "unclassified supervision failure",
            "Verifier command exited 1\nmissing colon",
            outer + "Verification failed: Verifier command exited 1\nmissing nested colon",
            outer + "Verification failed: Verification passed: FetchUrl",
            outer + "global deadline expired", "Verifier timeout: overall deadline expired.",
            outer + "Verification failed: Verifier timeout after 2s: dotnet",
        ]
        for status in ("0", "2", "-6", "137", "139", "1garbage"):
            errors += [f"Verifier command exited {status}:\nwrong result",
                       outer + f"Verification failed: Verifier command exited {status}:\nwrong result"]
        try:
            for error in errors:
                for opted_in in (False, True):
                    with self.subTest(error=error, opted_in=opted_in), patch.object(
                        ENGINE, "run", side_effect=RuntimeError(error)
                    ):
                        with self.assertRaises(RuntimeError):
                            self.verify("eff005", source("eff005"), False,
                                        detail="timeout" if opted_in else None, allow_timeout=opted_in)
            for output in (outer + "Verification failed: Wrong output",
                           outer + "Verification failed: " + outer + "Verification failed: Wrong output"):
                with patch.object(ENGINE, "run", side_effect=RuntimeError(output)):
                    self.verify("eff005", source("eff005"), False, detail="Wrong output")
            for mode in ("valid", "missing entry", "wrong token", "duplicate entry", "extra diagnostic"):
                def runtime_timeout(command, cwd, deadline, env):
                    entered = (f"Effects candidate execution entered: eff005 FetchUrl; compiler={selected}; "
                               f"token={env['CALOR_EFFECTS_EXECUTION_TOKEN']}\n")
                    if mode == "missing entry":
                        entered = ""
                    elif mode == "wrong token":
                        entered = entered.replace(env["CALOR_EFFECTS_EXECUTION_TOKEN"], "wrong")
                    elif mode == "duplicate entry":
                        entered += entered
                    output = (outer + identity + "\nVerification failed: " + outer + entered
                              + "Effects candidate execution timeout after 5s.\n")
                    if mode == "extra diagnostic":
                        output += "unclassified failure\n"
                    raise RuntimeError(output)
                with patch.object(ENGINE, "run", side_effect=runtime_timeout):
                    if mode == "valid":
                        self.verify("eff005", source("eff005"), False, detail="timeout", allow_timeout=True)
                    else:
                        with self.assertRaises(AssertionError):
                            self.verify("eff005", source("eff005"), False, detail="timeout", allow_timeout=True)
            with self.assertRaises(ValueError):
                self.verify("eff005", source("eff005"), False, allow_timeout=True)
            with patch.object(ENGINE, "run", side_effect=OSError("launch failed")):
                with self.assertRaises(OSError):
                    self.verify("eff005", source("eff005"), False)

            success = (f"Selected compiler: {selected}\nVerification passed: FetchUrl; original declared effects, "
                       "native/CLR signatures, 16 runtime cases and BCL output/state coupling.\n"
                       f"{EFFECT_LIMITS}\n")
            invalid = [
                success.replace(str(selected), str(selected) + ".other"),
                success.replace(str(selected), str(selected.parent.parent.parent / "wrong-configuration/net10.0/calor.dll")),
                success.replace(f"Selected compiler: {selected}\n", ""),
                f"Selected compiler: {selected}\n" + success,
                f"  Selected compiler: {selected}\n" + success,
                success + "  Selected compiler: wrong-root\n",
                success + "warning: Selected compiler: mixed-extra\n",
                success.replace("Selected compiler:", "  Selected compiler:"),
                success.replace(EFFECT_LIMITS, EFFECT_LIMITS + " EOF supervision failure"),
                success + "Limits: solver UNKNOWN\n",
            ]
            invalid += [success + error + "\n" for error in infrastructure]
            invalid += [success + error + "\n" for error in (
                "Verification failed: Wrong output", "Verifier command exited 1:\n",
                "Verifier timeout after 2s: dotnet", "global deadline expired",
            )]
            for output in invalid:
                with self.subTest(output=output), patch.object(ENGINE, "run", return_value=output):
                    with self.assertRaises(AssertionError):
                        self.verify("eff005", source("eff005"))
            with patch.object(ENGINE, "run", return_value=success):
                self.verify("eff005", source("eff005"))
            for output in (
                outer + "Verification failed: Verifier timeout: overall deadline expired.\n",
                outer + "Verification failed: Verifier timeout after 0.0005s: dotnet\n",
            ):
                with patch.object(ENGINE, "run", side_effect=RuntimeError(output)):
                    self.assert_bootstrap_deadline_refusal()
            for output in (
                outer + "Verification failed: Verifier timeout after 5s: dotnet\n",
                outer + "Verification failed: Verifier timeout: overall deadline expired.\n" + identity,
                outer + "Verification failed: Verifier timeout: overall deadline expired.\nsolver UNKNOWN",
                outer + "Verification failed: Verifier timeout: overall deadline expired.\nEOF failure",
                outer + "Verification failed: Verifier timeout: overall deadline expired.\nOSError: launch failure",
            ):
                with patch.object(ENGINE, "run", side_effect=RuntimeError(output)):
                    with self.assertRaises(AssertionError):
                        self.assert_bootstrap_deadline_refusal()
        finally:
            # Synthetic calls exercise actual verify(), but are not entrypoints.
            with type(self).count_lock:
                (type(self).entry_points_attempted, type(self).entry_points_executed, type(self).positives, type(self).negatives,
                 type(self).bounded_timeouts, type(self).bootstrap_refusals, type(self).native_refusals) = before

    def test_independent_provenance_and_coupling(self):
        self.verify("eff001", source("eff001", body="WriteLine(name)") +
                    "  func WriteLine private (string:value) → void\n", False,
                    detail="Required resolved BCL effects operation missing")
        self.verify("eff003", source("eff003", body="return ReadAllText(path)") +
                    "  func ReadAllText private (string:path) → string\n    return path\n", False,
                    detail="Required resolved BCL effects operation missing")
        self.verify("eff002", source("eff002", body='let string?:unused = System.Console.ReadLine()\n'
                    'return "alpha"'), False, detail="Wrong instrumented effects baseline")
        self.verify("eff004", source("eff004", body='System.IO.File.WriteAllText(path, "constant")'),
                    False, detail="Effects BCL provenance/arguments")
        self.verify("eff006", source("eff006", body="System.Console.WriteLine(message)\n"
                    'System.IO.File.AppendAllText(path, "")'), False,
                    detail="Effects BCL provenance/arguments")
        self.verify("eff003", source("eff003", body='return System.IO.File.ReadAllText(path + ".other")'),
                    False, detail="Effects probe refused non-owned path")
        self.verify("eff004", source("eff004", body='System.IO.File.WriteAllText(path + ".other", content)'),
                    False, detail="Effects probe refused non-owned path")
        # Correct baseline, but the read only controls a tautological successful branch.
        self.verify("eff002", source("eff002", body="let string?:read = System.Console.ReadLine()\n"
                    "if read != null\n  if read.Length >= 0\n    return Independent()\nreturn \"\"") +
                    '  func Independent private () → string\n    return "constant"\n', False,
                    detail="Wrong instrumented effects baseline")
        self.verify("eff001", source("eff001", body="if false\n  " + TASKS["eff001"][5] + "\n"
                    'System.Console.Write(name + "\\n")'),
                    False, detail="Effects BCL provenance/arguments")
        self.verify("eff004", source("eff004", body="System.IO.File.WriteAllText("
                    'path.Replace("first é", "second 中"), content)'),
                    False, detail="Effects BCL provenance/arguments")
        self.verify("eff006", source("eff006", body=TASKS["eff006"][5] + "\n"
                    "System.IO.File.WriteAllText(path, message)"), False,
                    detail="Wrong instrumented effects baseline")

    def test_helper_and_contract_equivalents(self):
        # Private helpers infer their rows from their bodies.
        self.verify("eff001", source("eff001", body="WriteLine(name)") +
                    "  func WriteLine private (string:value) → void\n"
                    "    System.Console.WriteLine(value)\n")
        self.verify("eff003", source("eff003", body="return ReadAllText(path)") +
                    "  func ReadAllText private (string:input) → string\n"
                    "    return System.IO.File.ReadAllText(input)\n")
        for profile in TASKS:
            _, name, parameters, output, _, original = TASKS[profile]
            refined = f"{parameters} | (true)" if parameters else parameters
            with self.subTest(contracts=profile):
                self.verify(profile, source(profile, signature=f"func {name} ({refined}) → {output}",
                                            body="=> true\n" + original))
        # A refinement guard's nameof(...) argument is admitted; its runtime rejection is not.
        self.verify("eff005", source("eff005", signature="func FetchUrl (string:url | (#.Length < 3)) → string"),
                    False, detail="Effects baseline runtime failed")
        self.verify("eff005", source("eff005", effects="net:r,alloc", body=
                    'let System.ArgumentOutOfRangeException:unused = new System.ArgumentOutOfRangeException("x")\n'
                    + TASKS["eff005"][5]), False,
                    detail="Unsupported effects object construction; finite supervision is not a sandbox.")
        self.verify("eff005", source("eff005", body='return new System.Text.StringBuilder()'
                    '.Append("Response from: ").Append(url).ToString()', effects="net:rw,mut,alloc"))
        for profile in ("eff003", "eff004", "eff006"):
            self.verify(profile, source(profile, effects="cw,fs:rw"))

    def test_explicit_utf8_overloads(self):
        # #1736: the explicit-encoding overloads keep the original rows; the
        # System.Text.Encoding singleton getters are pure in bcl-system.
        for profile in ("eff003", "eff004", "eff006"):
            body = TASKS[profile][5].splitlines()
            body[-1] = body[-1][:-1] + ", System.Text.Encoding.UTF8)"
            with self.subTest(profile=profile):
                self.verify(profile, source(profile, body="\n".join(body)))

    def test_preserved_profiles(self):
        profiles = [
            ("test-logic-verifiers.py", "LogicVerifierTests", "TASK_NAMES"),
            ("test-basic-syntax-verifiers.py", "BasicSyntaxVerifierTests", "TASK_NAMES"),
            ("test-control-flow-verifiers.py", "ControlFlowVerifierTests", "TASK_NAMES"),
            ("test-remaining-control-flow-verifiers.py", "RemainingControlFlowTests", "TASK_NAMES"),
            ("test-contract-writing-verifiers.py", "ContractWritingVerifierTests", "TASKS"),
            ("test-enum-verifiers.py", "EnumVerifierTests", "TASKS"),
            ("test-idiom-verifiers.py", "IdiomVerifierTests", "TASKS"),
            ("test-generic-verifiers.py", "GenericVerifierTests", "TASKS"),
            ("test-string-verifiers.py", "StringVerifierTests", "TASKS"),
        ]
        executed = 0
        for filename, classname, table in profiles:
            module = load("effects_preserved_" + classname, filename)
            test = getattr(module, classname)()
            for profile in getattr(module, table):
                test.verify(profile, module.source(profile))
                executed += 1
        self.assertEqual(executed, 34)
        output = ENGINE.run([sys.executable, str(HERE / "lib/verify-logic.py"), "--check-native"],
                            HERE, time.monotonic() + 120,
                            env=dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT),
                                     CALOR_LOGIC_TIMEOUT_SECONDS="119"))
        self.assertIn("Selected native Z3 prerequisite passed: SATISFIABLE.", output)
        assert_selected_compiler(self, output, dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT)))
        print("Executed 34 preserved profile entrypoints and 1 selected native-only entrypoint.")

    def test_failure_guards(self):
        for profile in TASKS:
            self.verify(profile, None, False, detail="Input missing")
        self.verify("eff001", "invalid source", False, detail="Calor compilation failed")
        with self.subTest(probe="0.001s bootstrap refusal"):
            self.assert_bootstrap_deadline_refusal()
        with self.subTest(probe="5s infinite candidate"):
            self.verify("eff005", source("eff005", body='while true\n  continue\nreturn ""'), False,
                        env={"CALOR_EFFECTS_EXECUTION_TIMEOUT_SECONDS": "5"}, detail="timeout", allow_timeout=True)
        self.verify("eff005", source("eff005"), False, env={"CALOR_COMPILER_CONFIGURATION": "../Debug"},
                    detail="CALOR_COMPILER_CONFIGURATION")
        self.verify("eff002", source("eff002", body="return System.Console.ReadLine()"), False,
                    detail="Calor0273")
        with tempfile.TemporaryDirectory(prefix="calor-effects-missing-arm-") as temporary:
            arm = Path(temporary)
            self.verify("eff005", source("eff005"), False, env={"CALOR_COMPILER_ROOT": str(arm)},
                        detail="Selected compiler dependency missing")
        self.assert_corrupted_native_refusals()

    def assert_bootstrap_deadline_refusal(self):
        before = (type(self).entry_points_executed, type(self).positives, type(self).negatives,
                  type(self).bounded_timeouts)
        with self.assertRaises(RuntimeError) as refused:
            self.verify("eff005", source("eff005"), False, env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"})
        output = str(refused.exception)
        matched = re.fullmatch(
            r"Verifier command exited 1:\nVerification failed: Verifier timeout"
            r"(?:: overall deadline expired\.| after (?P<seconds>(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)s: dotnet)\n?",
            output)
        self.assertIsNotNone(matched, output)
        if matched.group("seconds") is not None:
            self.assertGreater(float(matched.group("seconds")), 0)
            self.assertLessEqual(float(matched.group("seconds")), 0.001)
        with type(self).count_lock:
            self.assertEqual((type(self).entry_points_executed, type(self).positives, type(self).negatives,
                              type(self).bounded_timeouts), before)
            type(self).entry_points_executed += 1
            type(self).bootstrap_refusals += 1

    def assert_corrupted_native_refusals(self):
        with tempfile.TemporaryDirectory(prefix="calor-effects-native-arm-") as temporary:
            arm = Path(temporary)
            relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            (arm / relative / native).write_bytes(b"invalid native asset")
            for profile in TASKS:
                before = type(self).entry_points_executed
                with self.assertRaises(RuntimeError) as refused:
                    self.verify(profile, source(profile), False, env={"CALOR_COMPILER_ROOT": str(arm)})
                output = str(refused.exception)
                self.assertEqual(re.findall(r"Verifier command exited ([^\s:]+)", output), ["1", "1"], output)
                self.assertTrue(output.startswith("Verifier command exited 1:\n"), output)
                for wrapper in re.finditer(r"Verifier command exited\b", output):
                    self.assertRegex(output[wrapper.start():], r"\AVerifier command exited 1:\n")
                self.assertIn("System.DllNotFoundException", output)
                self.assertIn("Microsoft.Z3", output)
                self.assertRegex(output, r"slice is not valid mach-o|invalid ELF header|file too short|not a valid Win32")
                self.assertNotRegex(output,
                    r"(?i)timeout|timed out|deadline|EOF|cleanup|Verification passed:|\bUNKNOWN\b"
                    r"|solver[^\n]*unknown|OSError|FileNotFoundError|PermissionError|Win32Exception|Z3Exception|Traceback"
                    r"|permission denied|cannot terminate|process group|inherited (?:pipe|stdout)|broken pipe"
                    r"|(?:failed|unable) to (?:launch|start)|could not (?:launch|start)|launch failure|OS error|operating.system error")
                self.assertEqual([line for line in output.splitlines() if re.search(r"selected\s+compiler\s*:", line, re.IGNORECASE)],
                                 [f"Selected compiler: {arm.resolve() / relative / 'calor.dll'}"], output)
                self.assertEqual((arm / relative / native).read_bytes(), b"invalid native asset")
                # Count the one real, validated prerequisite refusal separately
                # from finite behavior admission; preserve the existing totals.
                with type(self).count_lock:
                    self.assertEqual(type(self).entry_points_executed, before)
                    type(self).entry_points_executed += 1
                    type(self).negatives += 1
                    type(self).native_refusals += 1
        print("Validated 6 real corrupted-native prerequisite refusals, not behavioral negatives.")


def compatibility_controls():
    """Native current-arm subset for the old/current replay: every prompt positive and
    every declared-effect, signature, decoy, baseline, provenance and coupling category.
    Only the redundant int-signature and constant-concatenation variants are left to
    the full current suite."""
    controls = []
    for profile in TASKS:
        for index, (text, expected, detail) in enumerate(cases(profile)):
            if index == 9 and TASKS[profile][2]:
                continue
            if profile == "eff005" and '"Response from: " + "constant"' in text:
                continue
            controls.append((profile, text, expected, detail))
    return controls


def run_compatibility(old, current, deadline, archived):
    """Old/current replay. The v0.29 arm runs the archived suite's own inputs
    (``archived``: profile, text, expected, detail), already in that release's
    syntax; the current arm runs this file's native controls. Neither arm's
    inputs are translated from the other's."""
    test = EffectsVerifierTests()
    current_controls = [(profile, text, expected, detail, False) for profile, text, expected, detail
                        in compatibility_controls()]
    current_controls += [("eff005", text, expected, detail, True) for text, expected, detail in local_cases()]
    current_controls.append(("eff002", source("eff002", body="return System.Console.ReadLine()"),
                             False, "Calor0273", False))

    def execute(item):
        arm, root, profile, text, expected, detail, local = item
        remaining = min(120, deadline - time.monotonic())
        if remaining <= 0:
            raise RuntimeError("Effects compatibility exceeded its 600-second deadline.")
        test.verify(profile, text, expected,
                    env={"CALOR_COMPILER_ROOT": str(root), "CALOR_LOGIC_TIMEOUT_SECONDS": str(remaining)},
                    detail=detail, deadline=min(deadline, time.monotonic() + 120))
        verdict = "passed" if expected else detail if local else "rejected"
        return f"{arm} {profile}{' local' if local else ''}: {verdict}"

    batches = (
        [("v0.29", old, *control) for control in archived],
        [("current", current, *control) for control in current_controls],
    )
    for batch in batches:
        # Every worker launches a real verify.sh in its own disposable workspace.
        with ThreadPoolExecutor(max_workers=2) as workers:
            for verdict in workers.map(execute, batch):
                print(verdict)
    executed = sum(len(batch) for batch in batches)
    if EffectsVerifierTests.entry_points_executed != executed:
        raise RuntimeError(f"Expected exactly {executed} actual old/current effects controls.")
    print(f"Compatibility passed: {executed} actual old/current effects controls "
          f"({len(batches[0])} archived v0.29, {len(batches[1])} native current): "
          f"{test.positives} positive, {test.negatives} rejected.")


if __name__ == "__main__":
    unittest.main(verbosity=2)
