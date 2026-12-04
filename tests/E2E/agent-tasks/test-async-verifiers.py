#!/usr/bin/env python3
"""Four original async prompts; real entrypoints and disposable native controls."""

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
from threading import Lock
import unittest


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASKS = {
    "async001": ("01_async_function", "GetDataAsync", "AsyncOps.calr", 3),
    "async002": ("02_await_expression", "ProcessAsync", "AsyncOps.calr", 20),
    "async003": ("03_configure_await", "BackgroundProcessAsync", "AsyncOps.calr", 24),
    "async004": ("04_async_method_in_class", "LoadAsync", "Domain.calr", 6),
}


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def load_verifier():
    return load("async_shared_verifier", HERE / "lib/verify-logic.py")


def source(profile, *, body=None, effect=None):
    name = TASKS[profile][1]
    helper = "FetchDataAsync" if profile == "async002" else "SlowOperationAsync"
    default = {
        "async001": "return 42",
        "async002": "let int:value = await FetchDataAsync()\nreturn value * 2",
        "async003": "return await SlowOperationAsync().ConfigureAwait(false)",
        "async004": 'let client = new System.Net.Http.HttpClient()\n'
                    'let response = await client.GetAsync("https://invalid.example/test")\nreturn 100',
    }[profile]
    body = default if body is None else body
    # Public callable boundaries need an own row; `!` declares Pure.
    effect = ("!" if profile == "async001" else "! net,alloc" if profile == "async004" else "! net:r") if effect is None else effect
    header = f"func {name} async () → int"
    prefix = "module Domain\n  class DataService\n    " if profile == "async004" else "module AsyncOps\n  "
    indent = "      " if profile == "async004" else "    "
    text = prefix + header + "\n" + "".join(indent + line + "\n" for line in
                                            ([effect] if effect else []) + body.splitlines())
    if profile in ("async002", "async003"):
        text += f"  func {helper} private async () → int\n    return 17\n"
    return text


def without_row(text):
    """Private/internal bodies infer their rows and reject own annotations."""
    return re.sub(r"^ *!(?: [^\n]*)?\n", "", text, count=1, flags=re.MULTILINE)


@cache
def opaque_decoy():
    generic = load("async_opaque", HERE / "test-generic-verifiers.py")
    _, opaque = generic.opaque_class("public class Unrelated {").split("\n", 1)
    return opaque


def http_field_source(*, aliases=False, constructor=False):
    body = ('let client = _client\nlet string:address = "https://invalid.example/field"\n'
            'let task = client.GetAsync(address)\nlet response = await task\nreturn 100') if aliases else (
            'let response = await _client.GetAsync("https://invalid.example/field")\nreturn 100')
    text = source("async004", body=body, effect="! net")
    fields = "    field System.Net.Http.HttpClient:_client private readonly = new System.Net.Http.HttpClient()\n"
    if constructor:
        fields += "    ctor ()\n"
    return text.replace("  class DataService\n", "  class DataService\n" + fields)


def http_instance_cases():
    return [
        (http_field_source(), True, None),
        (http_field_source(aliases=True), True, None),
        (http_field_source(constructor=True), True, None),
        (http_field_source().replace(" private readonly =", " private ="), False, "Unmodeled HTTP field"),
        (http_field_source().replace("= new System.Net.Http.HttpClient()", "= null"), False, "Unmodeled HTTP field"),
        (http_field_source(constructor=True).replace("    ctor ()", "    ctor private ()"),
         False, "HTTP instance construction"),
        (http_field_source(constructor=True).replace("    ctor ()\n", "    ctor ()\n      let int:unused = 1\n"),
         False, "HTTP instance construction"),
        (http_field_source().replace("return 100", "let int:denominator = response == null ? 0 : 1\n"
                                    "      return 100 / denominator"),
         False, "Await-neutralized HTTP control"),
    ]


def cases(profile):
    name = TASKS[profile][1]
    equivalent = {
        "async001": "let int:answer = 40 + 2\nreturn answer",
        "async002": "let task = FetchDataAsync()\nlet alias = task\n"
                    "let int:value = await alias\nreturn value + value",
        "async003": "let task = SlowOperationAsync()\nlet alias = task\n"
                    "let int:value = await alias.ConfigureAwait(false)\nreturn value",
        "async004": 'let client = new System.Net.Http.HttpClient()\n'
                    'let task = client.GetAsync("https://invalid.example/other")\n'
                    'let alias = task\nlet response = await alias\nlet int:value = 90 + 10\nreturn value',
    }[profile]
    controls = [
        (source(profile), True, None),
        (source(profile, body=equivalent), True, None),
        (source(profile).replace("() → int", "() → System.Int32", 1)
         .replace("\n", " AsyncControls.Examples\n", 1), True, None),
        (without_row(source(profile)).replace(f"func {name} async", f"func {name} private async"),
         False, "Wrong native public async signature"),
        (source(profile).replace("() → int", "() → long", 1), False, "Wrong native public async signature"),
        (source(profile).replace(f"func {name} async ()", f"func {name} async (int:x)"), False,
         "Wrong native public async signature"),
        (source(profile, body="return 0"), False,
         "Wrong asynchronous" if profile == "async001" else "mapped required native async call"),
        ("// " + source(profile).replace("\n", " ") + "\nmodule AsyncOps\n", False, "Expected exactly one"),
        (source(profile).replace(f"func {name} ", "func Unrelated "), False, "Expected exactly one"),
        (source(profile).replace(f"func {name} async ", f"func {name} ", 1),
         False, "Wrong native public async signature"),
    ]
    if profile != "async001":
        controls += [
            (source(profile, effect="!"), False, "Declared native"),
            (source(profile, effect="! cw"), False, "Declared native"),
        ]
    controls.append((source(profile) + opaque_decoy(), False, "requires native Calor"))
    if profile == "async002":
        controls += [
            (source(profile, body="let unused = FetchDataAsync()\nreturn 34"), False, "same-task await"),
            (source(profile, body="let unused = await FetchDataAsync()\nreturn 34"),
             False, "Wrong controlled async result"),
            (source(profile, body="let value = await FetchDataAsync()\nreturn value + 2"),
             False, "Wrong controlled async result"),
            (source(profile, body="let value = await FetchDataAsync()\nreturn value * 3"),
             False, "Wrong controlled async result"),
        ]
    if profile == "async003":
        controls += [
            (source(profile).replace(".ConfigureAwait(false)", ""), False, "same-task await"),
            (source(profile).replace("ConfigureAwait(false)", "ConfigureAwait(true)"), False, "same-task await"),
            (source(profile, body="let unused = await SlowOperationAsync().ConfigureAwait(false)\nreturn 17"),
             False, "Wrong controlled async result"),
            (source(profile, body="let unused = await System.Threading.Tasks.Task.FromResult(0).ConfigureAwait(false)\n"
                                 "return await SlowOperationAsync()"), False, "same-task await"),
            (source(profile, body="let value = await SlowOperationAsync().ConfigureAwait(false)\nreturn value * 2"),
             False, "Wrong controlled async result"),
        ]
    if profile == "async004":
        controls += [
            (source(profile).replace("  class DataService\n", "  class DataService private\n"),
             False, "native public DataService"),
            (source(profile).replace("func LoadAsync async", "func LoadAsync static async"),
             False, "Wrong native public async signature"),
            (source(profile, body='let client = new System.Net.Http.HttpClient()\n'
                                 'let unused = client.GetAsync("https://invalid.example/test")\nreturn 100'),
             False, "same-task await"),
            (source(profile).replace("return 100", "return 101"), False, "Wrong controlled async result"),
        ]
    return controls


FAKE_HTTP_CLIENT = "  class HttpClient\n    func GetAsync async (string:url) → int\n      !\n      return 12\n"


def coupling_cases(profile):
    if profile in ("async002", "async003"):
        helper = "FetchDataAsync" if profile == "async002" else "SlowOperationAsync"
        controls = [
            (source(profile).replace("    return 17\n", "    return -999\n"), True, None),
            (source(profile).replace(f"  func {helper} private async () → int\n    return 17",
                                     f"  func {helper} private () → Task<int>\n"
                                     "    return System.Threading.Tasks.Task.FromResult(31)"), True, None),
            (source(profile).replace(f"{helper}()", "Unrelated()")
             + "  func Unrelated private async () → int\n    return 17\n", False, "mapped required native async call"),
            (source(profile).replace(f"func {helper} private", "func Unrelated private"), False,
             "Calor compilation failed"),
        ]
        if profile == "async002":
            controls += [
                (source(profile, body="let task = FetchDataAsync()\nlet value = task.Result\nreturn value * 2"),
                 False, "blocking Result"),
                (source(profile, body="let a = await FetchDataAsync()\n"
                                      "let b = await FetchDataAsync()\nreturn a + b"),
                 False, "mapped required native async call"),
                (source(profile, body="let v = await FetchDataAsync()\nreturn v * v / (v / 2)"),
                 False, "DivideByZeroException"),
            ]
        else:
            controls.append((source(profile, body="let task = SlowOperationAsync()\n"
                                                 "let unused = task.ConfigureAwait(false)\nreturn await task"),
                             False, "same-task await"))
        return controls
    if profile == "async004":
        fake = source(profile).replace("System.Net.Http.HttpClient", "HttpClient") + FAKE_HTTP_CLIENT
        return [
            (fake, False, "mapped required native async call"),
            (source(profile).replace("module Domain\n", "module Domain System.Net.Http\n")
             + FAKE_HTTP_CLIENT, False, "mapped required native async call"),
            (source(profile, body='let client = new System.Net.Http.HttpClient()\n'
                                  'let unused = await System.Threading.Tasks.Task.FromResult(0)\n'
                                  'let task = client.GetAsync("https://invalid.example/test")\nreturn 100'),
             False, "same-task await"),
            (source(profile).replace('let client = new System.Net.Http.HttpClient()',
                                     'let System.Net.Http.HttpClient?:client = null'),
             False, "HTTP receiver/input"),
            (source(profile).replace("https://invalid.example/test", "not-an-absolute-uri"),
             False, "HTTP receiver/input"),
            (source(profile, body='let client = new System.Net.Http.HttpClient()\nlet aliasClient = client\n'
                                  'let string:url = "https://invalid.example/alias"\n'
                                  'let response = await aliasClient.GetAsync(url)\nreturn 100'),
             True, None),
        ]
    return [(source(profile).replace("() → int", "() → Task<int>"), True, None)]


INFRASTRUCTURE = re.compile(
    r"\b(?:EOF|cleanup|OSError|FileNotFoundError|PermissionError|TimeoutError|Traceback|errno)\b"
    r"|inherited (?:pipe|stdout)|broken pipe|cannot terminate|process group"
    r"|permission denied|no such file|(?:failed|unable) to (?:launch|start)|could not (?:launch|start)"
    r"|launch failure|OS error|operating.system error"
    r"|\b(?-i:UNKNOWN)\b|solver[^\n]*(?:unknown|timeout|timed out)|(?:unknown|timeout)[^\n]*solver",
    re.IGNORECASE,
)
TIMEOUT = re.compile(r"timeout|timed out|deadline", re.IGNORECASE)


def control_failure(error, *, allow_timeout=False):
    output = str(error)
    infrastructure = INFRASTRUCTURE.search(output)
    statuses = re.findall(r"Verifier command exited ([^\s:]+)", output)
    timeout = TIMEOUT.search(output)
    explicit_timeout = re.search(r"Verifier timeout(?::| after )", output)
    if infrastructure or any(status != "1" for status in statuses) or "Verification passed:" in output:
        raise error
    if timeout and not (allow_timeout and explicit_timeout):
        raise error
    if not re.match(r"Verifier command exited 1:\n", output) and not (allow_timeout and explicit_timeout):
        raise error
    return output


def assert_selected_compiler(test, output, environment):
    if INFRASTRUCTURE.search(output) or TIMEOUT.search(output) or "Verifier command exited " in output:
        raise AssertionError(f"Infrastructure-shaped positive output:\n{output}")
    root = Path(environment["CALOR_COMPILER_ROOT"]).resolve()
    configuration = environment.get("CALOR_COMPILER_CONFIGURATION", "Debug")
    expected = f"Selected compiler: {root / 'src/Calor.Compiler/bin' / configuration / 'net10.0/calor.dll'}"
    test.assertEqual([line for line in output.splitlines() if line.lstrip().startswith("Selected compiler:")],
                     [expected], output)


class AsyncVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    counter_lock = Lock()

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real async verify.sh controls.")

    def verify(self, profile, text, expected=True, *, env=None, detail=None, deadline=None, allow_timeout=False):
        if allow_timeout and (expected or detail != "timeout"):
            raise ValueError("Only explicit negative bounded-timeout controls may opt in.")
        with tempfile.TemporaryDirectory(prefix="calor-async-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / TASKS[profile][2]).write_text(text, encoding="utf-8")
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            environment.update(env or {})
            command = [str(HERE / "tasks/async-functions" / TASKS[profile][0] / "verify.sh"), str(workspace)]
            try:
                entry_deadline = time.monotonic() + 120
                if deadline is not None:
                    entry_deadline = min(entry_deadline, deadline)
                remaining = entry_deadline - time.monotonic() - 2
                if remaining <= 0:
                    raise RuntimeError("Verifier timeout: no process/EOF cleanup budget remains.")
                requested = float(environment.get("CALOR_LOGIC_TIMEOUT_SECONDS", "120"))
                if 0 < requested <= 120:
                    # Let the nested supervisor clean its own process groups before
                    # the outer entry/global deadline can terminate that supervisor.
                    environment["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(requested, remaining))
                output = load_verifier().run(command, HERE, entry_deadline, env=environment)
                passed = True
            except RuntimeError as error:
                output = control_failure(error, allow_timeout=allow_timeout)
                passed = False
            with type(self).counter_lock:
                type(self).entry_points_executed += 1
            self.assertEqual(passed, expected, output)
            if expected:
                assert_selected_compiler(self, output, environment)
                self.assertIn(f"Verification passed: {TASKS[profile][1]}; exact native/CLR async signatures, "
                              f"{TASKS[profile][3]} controlled cases and same-task await coupling.", output)
                self.assertIn("No real network", output)
                if profile == "async004":
                    self.assertIn("Actual HTTP evidence: real zero-argument instance/field construction, BCL GetAsync", output)
            if detail:
                self.assertIn(detail, output)
            return output

    def test_original_prompt_controls(self):
        for profile in TASKS:
            for text, expected, detail in cases(profile):
                with self.subTest(profile=profile, expected=expected, detail=detail):
                    self.verify(profile, text, expected, detail=detail)

    def test_missing_input_and_native_selection(self):
        for profile in TASKS:
            self.verify(profile, None, False, detail="Input missing")
        self.verify("async001", source("async001"), False,
                    env={"CALOR_COMPILER_CONFIGURATION": "../Debug"}, detail="CALOR_COMPILER_CONFIGURATION")
        self.verify("async001", source("async001"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, detail="timeout", allow_timeout=True)
        with tempfile.TemporaryDirectory(prefix="calor-async-native-arm-") as temporary:
            arm = Path(temporary)
            self.verify("async001", source("async001"), False, env={"CALOR_COMPILER_ROOT": str(arm)},
                        detail="Selected compiler dependency missing")
            configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
            relative = Path("src/Calor.Compiler/bin") / configuration / "net10.0"
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            (arm / relative / native).write_bytes(b"invalid native asset")
            before = type(self).entry_points_executed
            with self.assertRaises(RuntimeError) as refused:
                self.verify("async001", source("async001"), False, env={"CALOR_COMPILER_ROOT": str(arm)})
            output = str(refused.exception)
            self.assertEqual(re.findall(r"Verifier command exited ([^\s:]+)", output), ["1", "1"], output)
            self.assertIn("System.DllNotFoundException", output)
            self.assertIn("Microsoft.Z3", output)
            self.assertRegex(output, r"slice is not valid mach-o|invalid ELF header|file too short|not a valid Win32")
            self.assertNotRegex(output, r"(?i)timeout|timed out|deadline|EOF|cleanup|Verification passed:")
            self.assertEqual((arm / relative / native).read_bytes(), b"invalid native asset")
            # This deliberate prerequisite failure is an infrastructure refusal,
            # not a finite behavior rejection; count its one actual invocation.
            with type(self).counter_lock:
                self.assertEqual(type(self).entry_points_executed, before)
                type(self).entry_points_executed += 1

    def test_native_call_identity_and_counterfactuals(self):
        for profile in TASKS:
            for text, expected, detail in coupling_cases(profile):
                with self.subTest(profile=profile, expected=expected, detail=detail):
                    self.verify(profile, text, expected, detail=detail)
        self.verify("async001", source("async001", body="while true\n  continue\nreturn 42"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="timeout", allow_timeout=True)

    def test_current_native_task_binding(self):
        self.verify("async002", source("async002", body="let Task<int>:task = FetchDataAsync()\n"
                    "let value = await task\nreturn value * 2"), True)

    def test_actual_http_default_instances(self):
        for text, expected, detail in http_instance_cases():
            with self.subTest(expected=expected, detail=detail):
                self.verify("async004", text, expected, detail=detail)

    def test_failure_admission_and_selected_identity(self):
        for message in ("Verifier timeout: overall deadline expired.",
                        "Verifier timeout after 120s: dotnet",
                        "Verifier cleanup timeout: child did not exit by the deadline.",
                        "Cannot terminate verifier process group 123: denied",
                        "unexpected process/EOF failure",
                        "Verifier command exited 1:\nVerification failed: Verifier timeout after 118s: dotnet",
                        "Verifier command exited 0:\nVerification passed: unexpected",
                        "Verifier command exited -9:\nWrong result",
                        "Verifier command exited 137:\nWrong result",
                        "Verifier command exited 1:\nVerifier command exited 139:\nWrong result",
                        "Verifier command exited 1:\nSolver returned UNKNOWN",
                        "Verifier command exited 1:\nsolver timed out",
                        "Verifier command exited 1:\nUNKNOWN",
                        "Verifier command exited 1:\nEOF failure",
                        "Verifier command exited 1:\nOSError: cannot launch",
                        "Verifier command exited 1:\nlaunch failure",
                        "Verifier command exited 1:\nOS error: denied",
                        "Verifier command exited 1:\nprocess deadline exceeded",
                        "Verifier command exited 1:\nVerification passed: success-shaped stdout"):
            with self.subTest(message=message), self.assertRaises(RuntimeError):
                control_failure(RuntimeError(message))
        for message in ("Verifier cleanup timeout: child did not exit by the deadline.",
                        "unexpected process/EOF failure",
                        "Verifier command exited 1:\nEOF after Verifier timeout: expired",
                        "Verifier command exited 1:\nsolver UNKNOWN after Verifier timeout: expired",
                        "Verifier command exited 1:\nOSError after Verifier timeout: expired",
                        "Verifier command exited 137:\nVerifier timeout: expired"):
            with self.subTest(message=message), self.assertRaises(RuntimeError):
                control_failure(RuntimeError(message), allow_timeout=True)
        self.assertIn("Verifier timeout", control_failure(
            RuntimeError("Verifier command exited 1:\nVerifier timeout after 10s: dotnet"), allow_timeout=True))
        self.assertEqual(control_failure(RuntimeError("Verifier command exited 1:\nWrong result")),
                         "Verifier command exited 1:\nWrong result")
        environment = {"CALOR_COMPILER_ROOT": str(COMPILER_ROOT), "CALOR_COMPILER_CONFIGURATION": "Debug"}
        identity = f"Selected compiler: {COMPILER_ROOT / 'src/Calor.Compiler/bin/Debug/net10.0/calor.dll'}"
        assert_selected_compiler(self, identity, environment)
        for output in ("", identity.replace("/Debug/", "/Release/"), identity.replace("calor.dll", "other.dll"),
                       identity + "\n" + identity, identity + "\n  " + identity,
                       identity + "\n\tSelected compiler: wrong",
                       identity + "\nSolver UNKNOWN", identity + "\nEOF failure",
                       identity + "\nlaunch failure", identity + "\nVerifier timed out"):
            with self.subTest(output=output), self.assertRaises(AssertionError):
                assert_selected_compiler(self, output, environment)


def compatibility_cases(profile):
    # Keep the old matrix within its existing 600-second source-build/run bound.
    # The full current suite retains all alias/signature and supervision controls.
    base_indices = {
        "async001": (0, 1, 2, 3, 4, 7, 9, 10),
        "async002": (0, 1, 2, 3, 4, 7, 9, 10, 12, 13, 14, 15),
        "async003": (0, 1, 2, 3, 4, 7, 9, 10, 12, 13, 14, 15, 16, 17),
        "async004": (0, 1, 2, 3, 4, 7, 9, 10, 12, 13, 14, 15, 16),
    }[profile]
    coupling_indices = {"async001": (0,), "async002": (0, 1, 4, 5),
                        "async003": (0, 1, 4), "async004": (0, 1, 2, 3, 4, 5)}[profile]
    base = cases(profile)
    coupling = coupling_cases(profile)
    selected = [base[index] for index in base_indices] + [coupling[index] for index in coupling_indices]
    return selected + http_instance_cases() if profile == "async004" else selected


def run_compatibility(old, current, deadline, original):
    test = AsyncVerifierTests()
    count = 0

    def execute(item):
        arm, root, historical, profile, text, expected, detail = item
        remaining = min(120, deadline - time.monotonic())
        if remaining <= 0:
            raise RuntimeError("Async compatibility exceeded its 600-second deadline.")
        old_result_blocker = historical and detail == "blocking Result"
        output = test.verify(profile, original.historical_syntax(text) if historical else text, expected,
                             env={"CALOR_COMPILER_ROOT": str(root), "CALOR_LOGIC_TIMEOUT_SECONDS": str(remaining)},
                             detail="Calor0410" if old_result_blocker else detail, deadline=deadline)
        if old_result_blocker:
            test.assertIn("?.get_Result", output)
            test.assertIn("effect 'unknown'", output)
            print("v0.29 native/API blocker: inferred task.Result has unknown getter effect (Calor0410); "
                  "this negative is not CLR behavioral evidence.")
        return f"{arm} {profile}: {'accepted' if expected else 'rejected'}"

    archived = [(profile, *case) for profile in TASKS for case in original.compatibility_cases(profile)]
    native = [(profile, *case) for profile in TASKS for case in compatibility_cases(profile)]
    if len(archived) != len(native) or any(
        (p, ok) != (np, nok) or detail is not None and detail != ndetail
        for (p, _, ok, detail), (np, _, nok, ndetail) in zip(archived, native)
    ):
        raise RuntimeError("Async replay changed an original profile, verdict or required refusal.")
    for arm, root, historical, cases_to_run in (("v0.29", old, True, archived), ("current", current, False, native)):
        batch = [(arm, root, historical, profile, text, expected, detail)
                 for profile, text, expected, detail in cases_to_run]
        if len(batch) != 69:
            raise RuntimeError("Expected exactly 69 independent controls per genuine async arm.")
        # Arms stay sequential. Each of the two workers runs an independent
        # real entrypoint/temp/helper build under the same absolute deadline.
        with ThreadPoolExecutor(max_workers=2) as workers:
            for verdict in workers.map(execute, batch):
                count += 1
                print(verdict)
    output = test.verify("async001", original.historical_syntax(original.source("async001")), False,
                env={"CALOR_COMPILER_ROOT": str(current),
                     "CALOR_LOGIC_TIMEOUT_SECONDS": str(min(120, deadline - time.monotonic()))},
                detail="Calor parsing failed", deadline=deadline)
    test.assertIn("Calor0006 Legacy section marker", output)
    count += 1
    expected_count = 139
    if count != expected_count or AsyncVerifierTests.entry_points_executed != expected_count:
        raise RuntimeError("Async compatibility skipped/empty/missing controls.")
    print(f"Compatibility passed: {count} actual old/current async entry-point controls.")


if __name__ == "__main__":
    unittest.main()
