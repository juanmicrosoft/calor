#!/usr/bin/env python3
"""Offline tests for the #1799 tokenizer-set counters.

Run: python3 scripts/test_tokenizer_counters.py
With CALOR_O200K_COUNTER set to a built calor-o200k-count.dll, the real counter
also runs twice inside a network-isolated sandbox and must match
tests/TestData/Tokenizers/o200k-expectations.json, the file ProxyTokenizer is
checked against.
"""

import contextlib
import io
import json
import os
from pathlib import Path
import platform
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
from urllib.error import HTTPError

sys.path.insert(0, str(Path(__file__).resolve().parent))

import count_tokens as base  # noqa: E402
import count_tokens_gemini as gemini  # noqa: E402
import count_tokens_o200k as o200k  # noqa: E402
import merge_token_counts as merge  # noqa: E402


REPOSITORY = Path(__file__).resolve().parent.parent
MODEL = "gemini-test-001"
METADATA = {"name": f"models/{MODEL}", "displayName": "Gemini Test", "version": "001",
            "supportedGenerationMethods": ["generateContent", "countTokens"]}

# Prints one count per listed file: its UTF-8 byte length, so counts are predictable.
FAKE_COUNTER = """
import sys
paths = [line for line in open(sys.argv[2], encoding="utf-8").read().splitlines() if line]
print("encoding\\to200k_base")
for path in paths:
    print(f"{len(open(path, 'rb').read())}\\t{path}")
"""


def response(value):
    return io.BytesIO(json.dumps(value).encode("utf-8"))


def run(main, *argv):
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = main(list(argv))
    return code, out.getvalue(), err.getvalue()


class Fixture(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        (self.root / "before.txt").write_bytes(b"before\r\n")
        (self.root / "after.txt").write_bytes("§ after\n".encode("utf-8"))
        self.path = self.root / "manifest.json"
        self.output = self.root / "result.json"
        self.manifest = {
            "schema_version": 1, "source_commit": "a" * 40,
            "target_model": "Claude Opus 5.5", "baseline": "current",
            "population": {"primer": 1, "converted": 20, "agent": 20},
            "samples": [
                {"id": f"{group}-{index}", "population": group, "source": f"repo/{group}-{index}",
                 "variants": {"current": "before.txt", "infix": "after.txt"}}
                for group, count in (("primer", 1), ("converted", 20), ("agent", 20))
                for index in range(count)
            ],
        }
        self.save()

    def save(self):
        self.path.write_text(json.dumps(self.manifest), encoding="utf-8")

    def digest(self):
        return base.load_manifest(self.path)[0]["inputs_sha256"]


class O200kTests(Fixture):
    def setUp(self):
        super().setUp()
        self.tool = self.root / "fake-counter.py"
        self.tool.write_text(FAKE_COUNTER, encoding="utf-8")
        command = patch.object(o200k, "counter_command",
                               lambda tool: [sys.executable, str(tool)])
        command.start()
        self.addCleanup(command.stop)

    def count(self, *extra):
        return run(o200k.main, str(self.path), "--tool", str(self.tool), *extra)

    def test_two_runs_write_identical_output_without_network(self):
        def refuse(*_args, **_kwargs):
            raise AssertionError("network access attempted")
        second = self.root / "second.json"
        with patch.object(socket, "socket", refuse), \
                patch.object(socket, "create_connection", refuse):
            self.assertEqual(0, self.count("--output", str(self.output))[0])
            self.assertEqual(0, self.count("--output", str(second))[0])
        self.assertEqual(self.output.read_bytes(), second.read_bytes())
        report = json.loads(self.output.read_text())
        self.assertIsNone(report["measured_at"])
        self.assertEqual(0, report["http_attempts"])
        self.assertEqual(8, report["samples"][0]["variants"]["current"]["input_tokens"])
        self.assertEqual(1, report["samples"][0]["variants"]["infix"]["delta_tokens"])

    def test_results_have_the_count_tokens_shape(self):
        self.assertEqual(0, self.count("--output", str(self.output))[0])
        report = json.loads(self.output.read_text())
        manifest, samples = base.load_manifest(self.path)
        client = Mock()
        client.resolve_model.return_value = {"id": "x", "display_name": "x"}
        client.count.return_value = 1
        anthropic = base.measure(client, manifest, samples)
        self.assertTrue(set(anthropic) <= set(report))
        self.assertEqual(anthropic["inputs_sha256"], report["inputs_sha256"])
        self.assertEqual("o200k_base", report["tokenizer"]["encoding"])
        self.assertTrue(report["tokenizer"]["offline"])
        self.assertNotIn('"text"', self.output.read_text())

    def test_missing_counter_writes_nothing(self):
        self.tool.unlink()
        code, _, err = self.count("--output", str(self.output))
        self.assertEqual(2, code)
        self.assertIn("not built", err)
        self.assertFalse(self.output.exists())

    def test_failed_or_malformed_counter_keeps_previous_results(self):
        self.output.write_text("previous run")
        for script in ("import sys; sys.exit(1)", "print('encoding\\to200k_base')",
                       "print('encoding\\tcl100k_base')"):
            with self.subTest(script=script):
                self.tool.write_text(script, encoding="utf-8")
                code, out, _ = self.count("--output", str(self.output))
                self.assertEqual(2, code)
                self.assertEqual("previous run", self.output.read_text())
                self.assertNotIn("Counted", out)

    def test_digest_mismatch_and_other_encodings_write_nothing(self):
        code, _, err = self.count("--output", str(self.output), "--expect-inputs-sha256", "0" * 64)
        self.assertEqual(2, code)
        self.assertIn("Inputs digest mismatch", err)
        code, _, err = self.count("--output", str(self.output), "--encoding", "cl100k_base")
        self.assertEqual(2, code)
        self.assertFalse(self.output.exists())
        self.assertEqual(0, self.count("--output", str(self.output),
                                       "--expect-inputs-sha256", self.digest())[0])

    def test_validation_matches_count_tokens_digest(self):
        code, out, _ = self.count("--validate-only")
        self.assertEqual(0, code)
        self.assertIn(f"inputs_sha256={self.digest()}", out)
        self.assertIn("NOT MEASURED", out)


def isolation_prefix() -> list[str]:
    if platform.system() == "Darwin" and shutil.which("sandbox-exec"):
        return ["sandbox-exec", "-p", "(version 1)(allow default)(deny network*)"]
    if platform.system() == "Linux" and shutil.which("unshare"):
        return ["unshare", "--user", "--map-root-user", "--net", "--"]
    raise AssertionError("no network sandbox available (sandbox-exec or unshare)")


PROBE = ("import socket, sys\n"
         "try:\n    socket.create_connection(('1.1.1.1', 53), timeout=3)\n"
         "except OSError:\n    sys.exit(0)\nsys.exit(1)\n")


@unittest.skipUnless(os.environ.get("CALOR_O200K_COUNTER"), "CALOR_O200K_COUNTER not set")
class RealO200kCounterTests(Fixture):
    """The built Calor counter, inside a sandbox that denies every network connection."""

    def setUp(self):
        super().setUp()
        self.tool = Path(os.environ["CALOR_O200K_COUNTER"]).resolve()
        prefix = isolation_prefix()
        probe = subprocess.run(prefix + [sys.executable, "-c", PROBE], capture_output=True)
        self.assertEqual(0, probe.returncode, "the sandbox did not deny a network connection: "
                         + probe.stderr.decode(errors="replace"))
        dotnet = shutil.which("dotnet")
        self.assertIsNotNone(dotnet)
        command = patch.object(o200k, "counter_command", lambda tool: prefix + [dotnet, str(tool)])
        command.start()
        self.addCleanup(command.stop)

    def test_isolated_counter_is_deterministic_and_matches_proxy_tokenizer(self):
        fixtures = REPOSITORY / "tests/TestData/Tokenizers"
        expected = json.loads((fixtures / "o200k-expectations.json").read_text())["files"]
        for name in expected:
            shutil.copyfile(fixtures / name, self.root / name)
        self.manifest["probes"] = [{"id": "fixtures", "population": "proxy", "source": "fixtures",
                                    "variants": {"current": list(expected)[0],
                                                 "other": list(expected)[1]}}]
        self.save()
        second = self.root / "second.json"
        for output in (self.output, second):
            code, _, err = run(o200k.main, str(self.path), "--tool", str(self.tool),
                               "--output", str(output))
            self.assertEqual(0, code, err)
        self.assertEqual(self.output.read_bytes(), second.read_bytes())
        report = json.loads(self.output.read_text())
        probe = next(sample for sample in report["samples"] if sample["id"] == "fixtures")
        self.assertEqual(expected, {value["path"]: value["input_tokens"]
                                    for value in probe["variants"].values()})


class GeminiTests(Fixture):
    def client(self, *effects, budget=None):
        client = gemini.Gemini("test-secret", budget)
        client.opener = Mock()
        client.opener.open.side_effect = list(effects)
        client.sleep = Mock()
        return client

    def test_only_model_lookup_and_count_endpoints(self):
        client = self.client(response(METADATA), response({"totalTokens": 9}))
        self.assertEqual(MODEL, client.resolve_model(MODEL)["id"])
        self.assertEqual(9, client.count(MODEL, "§R x\r\n"))
        lookup, count = [call.args[0] for call in client.opener.open.call_args_list]
        self.assertEqual(f"{gemini.API_ROOT}/v1beta/models/{MODEL}", lookup.full_url)
        self.assertEqual("GET", lookup.get_method())
        self.assertEqual(f"{gemini.API_ROOT}/v1beta/models/{MODEL}:countTokens", count.full_url)
        self.assertEqual({"contents": [{"role": "user", "parts": [{"text": "§R x\r\n"}]}]},
                         json.loads(count.data))
        self.assertEqual("test-secret", count.get_header("X-goog-api-key"))

    def test_no_alias_or_substitute_model(self):
        for model in ("gemini-pro-latest", "Gemini-Pro", "", "models/x", "a/b"):
            with self.subTest(model=model), self.assertRaises(base.MeasurementError):
                gemini.check_model_code(model)
        for metadata in ({**METADATA, "name": "models/gemini-other"},
                         {**METADATA, "supportedGenerationMethods": ["generateContent"]}, {}):
            with self.subTest(metadata=metadata), self.assertRaises(base.MeasurementError):
                self.client(response(metadata)).resolve_model(MODEL)

    def test_count_must_be_nonnegative_integer(self):
        for value in (True, -1, "9", 1.5, None):
            with self.subTest(value=value), self.assertRaises(base.MeasurementError):
                self.client(response({"totalTokens": value})).count(MODEL, "text")

    def test_errors_are_bounded_and_never_leak_credentials(self):
        denied = HTTPError(gemini.API_ROOT, 403, "test-secret", {}, io.BytesIO(b"test-secret"))
        with self.assertRaises(base.MeasurementError) as found:
            self.client(denied).count(MODEL, "text")
        self.assertNotIn("test-secret", str(found.exception))
        limited = HTTPError(gemini.API_ROOT, 429, "limited", {}, None)
        client = self.client(limited, limited, response({"totalTokens": 3}), budget=2)
        with self.assertRaises(base.MeasurementError) as found:
            client.count(MODEL, "text")
        self.assertIn("exhausted", str(found.exception))
        self.assertEqual(2, client.opener.open.call_count)
        with self.assertRaises(base.MeasurementError):
            gemini.NoRedirects().redirect_request(None, None, 307, "", {}, "https://example.com")

    def test_missing_key_writes_nothing(self):
        with patch.dict(os.environ, {}, clear=True), patch.object(gemini, "Gemini") as client:
            code, _, err = run(gemini.main, str(self.path), "--model", MODEL,
                               "--output", str(self.output))
        self.assertEqual(2, code)
        self.assertIn("GEMINI_API_KEY is absent", err)
        client.assert_not_called()
        self.assertFalse(self.output.exists())

    def test_failed_request_and_digest_mismatch_keep_previous_results(self):
        self.output.write_text("previous run")
        opener = Mock()
        opener.open.side_effect = [response(METADATA), response({"totalTokens": 4}),
                                   HTTPError(gemini.API_ROOT, 400, "bad", {}, None)]
        with patch.dict(os.environ, {"GEMINI_API_KEY": "test-secret"}), \
                patch.object(gemini, "build_opener", return_value=opener):
            code, _, err = run(gemini.main, str(self.path), "--model", MODEL,
                               "--output", str(self.output))
            self.assertEqual(2, code)
            self.assertIn("HTTP 400", err)
            code, _, err = run(gemini.main, str(self.path), "--model", MODEL,
                               "--output", str(self.output), "--expect-inputs-sha256", "0" * 64)
        self.assertEqual(2, code)
        self.assertIn("Inputs digest mismatch", err)
        self.assertEqual("previous run", self.output.read_text())

    def test_complete_count_records_model_and_attestation(self):
        opener = Mock()
        opener.open.side_effect = [response(METADATA),
                                   *[response({"totalTokens": count}) for count in [10, 7] * 41]]
        with patch.dict(os.environ, {"GEMINI_API_KEY": "sk-test-credential"}), \
                patch.object(gemini, "build_opener", return_value=opener):
            code, out, err = run(gemini.main, str(self.path), "--model", MODEL,
                                 "--output", str(self.output), "--max-requests", "83",
                                 "--expect-inputs-sha256", self.digest(),
                                 "--attest-tool-commit", "b" * 40,
                                 "--attest-payload-commit", "c" * 40)
        self.assertEqual(0, code, err)
        report = json.loads(self.output.read_text())
        self.assertEqual(MODEL, report["target_model"])
        self.assertEqual("Claude Opus 5.5", report["experiment"]["target_model"])
        self.assertEqual(83, report["http_attempts"])
        self.assertEqual({"tool_commit": "b" * 40, "payload_commit": "c" * 40},
                         report["attestation"])
        self.assertEqual(-3, report["samples"][0]["variants"]["infix"]["delta_tokens"])
        for text in (self.output.read_text(), out, err):
            self.assertNotIn("sk-test-credential", text)


class MergeTests(Fixture):
    def report(self, label, counts, **changes):
        manifest, samples = base.load_manifest(self.path)
        client = Mock()
        client.resolve_model.return_value = {"id": label, "display_name": label}
        client.count.side_effect = counts * 41
        report = base.measure(client, manifest, samples)
        report.update(changes)
        return report

    def test_merge_tables_payload_by_tokenizer(self):
        offline = self.report("o200k_base", [8, 9], tokenizer={
            "member": "OpenAI o200k_base", "encoding": "o200k_base"})
        merged = merge.merge([self.report("claude", [10, 7]), offline])
        row = next(row for row in merged["rows"] if row["id"] == "agent-0" and row["variant"] == "infix")
        self.assertEqual({"Anthropic count_tokens (claude)": {"input_tokens": 7, "delta_tokens": -3},
                          "OpenAI o200k_base (o200k_base)": {"input_tokens": 9, "delta_tokens": 1}},
                         row["tokenizers"])
        table = merge.markdown(merged)
        self.assertIn("| population | agent | agent-0 | infix | 7 (-3) | 9 (+1) |", table)
        self.assertEqual(82, len(merged["rows"]))

    def test_merge_refuses_mismatched_or_duplicate_results(self):
        first = self.report("claude", [10, 7])
        for other in (self.report("other", [1, 1], inputs_sha256="0" * 64),
                      self.report("claude", [1, 1])):
            with self.subTest(other=other["resolved_model"]), self.assertRaises(base.MeasurementError):
                merge.merge([first, other])
        partial = self.report("other", [1, 1])
        partial["samples"] = partial["samples"][1:]
        with self.assertRaises(base.MeasurementError):
            merge.merge([first, partial])
        with self.assertRaises(base.MeasurementError):
            merge.merge([first])

    def test_cli_refuses_incomplete_results_file(self):
        incomplete = self.root / "incomplete.json"
        incomplete.write_text(json.dumps({"status": "failed"}))
        complete = self.root / "complete.json"
        complete.write_text(json.dumps(self.report("claude", [10, 7])))
        code, _, err = run(merge.main, str(complete), str(incomplete), "--output", str(self.output))
        self.assertEqual(2, code)
        self.assertIn("not a complete measured results file", err)
        self.assertFalse(self.output.exists())


class AnthropicCounterUnchangedTests(unittest.TestCase):
    def test_count_tokens_still_contacts_only_anthropic(self):
        self.assertEqual("https://api.anthropic.com", base.API_ROOT)
        text = (REPOSITORY / "scripts/count_tokens.py").read_text(encoding="utf-8")
        self.assertNotIn("googleapis", text)
        self.assertNotIn("openai", text.lower())


class GeminiWorkflowTests(unittest.TestCase):
    """Static invariants of the Gemini count-only workflow (no YAML dependency)."""

    path = REPOSITORY / ".github/workflows/syntax-token-count-gemini.yml"

    def setUp(self):
        self.text = self.path.read_text(encoding="utf-8")
        self.code = "\n".join(line for line in self.text.splitlines()
                              if not line.lstrip().startswith("#"))

    def job(self, name):
        match = re.search(rf"^  {name}:\n(.*?)(?=^  \S|\Z)", self.code, re.M | re.S)
        self.assertIsNotNone(match, name)
        return match.group(1)

    def test_manual_trigger_read_only_token_and_main_only(self):
        self.assertRegex(self.code, r"\non:\n  workflow_dispatch:\n")
        self.assertNotRegex(self.code, r"\n  (push|pull_request|pull_request_target|schedule|"
                                       r"workflow_run|repository_dispatch):")
        self.assertRegex(self.code, r"\npermissions:\n  contents: read\n\n")
        self.assertNotRegex(self.code, r": write\b")
        self.assertEqual(4, self.code.count("persist-credentials: false"))
        preflight = self.job("preflight")
        self.assertIn("refs/heads/main", preflight)
        self.assertIn('[[ "$CONFIRM" == count-tokens-only ]]', preflight)
        self.assertIn('[[ -n "$GEMINI_MODEL" ]]', preflight)

    def test_model_is_pinned_in_the_file_not_dispatched(self):
        self.assertRegex(self.code, r'\n  GEMINI_MODEL: "[a-z0-9.-]*"\n')
        self.assertNotIn("inputs.model", self.code)

    def test_secret_only_in_count_step_after_offline_preflight(self):
        self.assertEqual(["secrets.GEMINI_API_KEY"], re.findall(r"secrets\.[A-Za-z_]+", self.code))
        preflight, count = self.job("preflight"), self.job("count")
        self.assertNotIn("secrets.", preflight)
        self.assertIn("needs: preflight", count)
        self.assertIn("environment: google-count-tokens", count)
        self.assertIn("python3 scripts/test_tokenizer_counters.py", preflight)
        check = 'gh api "repos/$GITHUB_REPOSITORY/environments/google-count-tokens"'
        self.assertEqual(1, self.code.count(check))
        self.assertLess(preflight.index(check), preflight.index("uses: actions/checkout@"))

    def test_only_the_gemini_counter_measures_with_pinned_inputs(self):
        for banned in ("benchmark", "generateContent", "curl", "wget", "pip install",
                       "workflow_call", "continue-on-error", "if: always()"):
            self.assertNotIn(banned, self.code)
        self.assertEqual({"scripts/test_count_tokens.py", "scripts/test_tokenizer_counters.py",
                          "scripts/count_tokens_gemini.py"},
                         set(re.findall(r"python3 (\S+)", self.code)))
        for job in ("preflight", "count"):
            body = self.job(job)
            self.assertIn('--model "$GEMINI_MODEL"', body)
            self.assertIn('--expect-inputs-sha256 "$INPUTS_SHA256"', body)
            self.assertIn('--max-requests "$MAX_REQUESTS"', body)
            self.assertIn("--payload-root payload", body)
            self.assertLess(body.index("-type l"), body.index("scripts/count_tokens_gemini.py"))
        count = self.job("count")
        self.assertIn('--attest-payload-commit "$PAYLOAD_COMMIT"', count)
        self.assertIn('grep -rqF -- "$GEMINI_API_KEY"', count)
        self.assertIn("if-no-files-found: error", count)
        self.assertLess(count.index("Count tokens"), count.index("upload-artifact"))

    def test_dispatch_inputs_never_interpolated_into_scripts(self):
        for line in self.code.splitlines():
            if "${{ inputs." in line:
                self.assertRegex(line, r"^\s+([A-Z0-9_]+|ref): \$\{\{ inputs\.[a-z0-9_]+ \}\}$")


if __name__ == "__main__":
    unittest.main()
