"""Provider-free subscription admission controls; no real client or credential."""
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

BENCH = Path(__file__).resolve().parents[1]
REPO = BENCH.parents[1]
SPEC = importlib.util.spec_from_file_location("subscription_isolation", BENCH / "arm-isolation.py")
isolation = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(isolation)
DUMMY = "local-dummy-token-not-a-credential"
VERSION = "2.1.326 (local fake client)"


class IsolatedClientEnvironmentTests(unittest.TestCase):
    def test_claude_scratch_directory_stays_inside_workspace(self):
        with tempfile.TemporaryDirectory() as temporary:
            workspace = Path(temporary) / "workspace"
            shim = workspace / ".shim"
            shim.mkdir(parents=True)

            environment = isolation.clean_environment(workspace, shim)
            scratch = workspace / ".agent-home" / "tmp"

            self.assertEqual(environment["TMPDIR"], str(scratch))
            self.assertEqual(environment["CLAUDE_CODE_TMPDIR"], str(scratch))
            self.assertTrue(scratch.is_dir())


class TokenFileTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.token = self.root / "private-token"
        self.token.write_text(DUMMY + "\n")
        self.token.chmod(0o600)
        self.context = {
            "workspace": str(self.root / "workspace"), "trees": [str(self.root / "readable")],
            "files": [str(self.root / "literal")], "forbidden": [str(self.root / "output")],
            "isolated": True,
        }

    def test_only_a_private_single_line_regular_file_is_accepted(self):
        value, metadata = isolation.read_oauth_token(self.token, self.context)
        self.assertEqual(value, DUMMY.encode())
        self.assertEqual(metadata, {"path": str(self.token), "mode": "0600"})
        for contents in ("", "\n", " \n", DUMMY + "\nextra", DUMMY + "\n\n",
                         "a" * 4097, "a" * 4096 + "\nignored"):
            with self.subTest(contentsLength=len(contents)):
                self.token.write_text(contents)
                with self.assertRaises(ValueError):
                    isolation.read_oauth_token(self.token, self.context)
        self.token.write_text(DUMMY)
        for mode in (0o644, 0o400, 0o700, 0o1600):
            with self.subTest(mode=mode):
                self.token.chmod(mode)
                with self.assertRaises(ValueError):
                    isolation.read_oauth_token(self.token, self.context)
        self.token.chmod(0o600)
        with patch.object(isolation.os, "getuid", return_value=os.getuid() + 1):
            with self.assertRaises(ValueError):
                isolation.read_oauth_token(self.token, self.context)

    def test_links_checkout_output_and_all_readable_locations_are_rejected(self):
        link = self.root / "link"
        link.symlink_to(self.token)
        with self.assertRaises(ValueError):
            isolation.read_oauth_token(link, self.context)
        link.unlink()
        os.link(self.token, link)
        with self.assertRaises(ValueError):
            isolation.read_oauth_token(self.token, self.context)
        for location in ("workspace/token", "output/token", "readable/token", "literal", "other-repo/token"):
            path = self.root / location
            path.parent.mkdir(exist_ok=True)
            path.write_text(DUMMY)
            path.chmod(0o600)
            if location.startswith("other-repo"):
                (path.parent / ".git").write_text("disposable checkout marker")
            with self.subTest(location=location), self.assertRaises(ValueError):
                isolation.read_oauth_token(path, self.context)
        fifo = self.root / "fifo"
        os.mkfifo(fifo, 0o600)
        with self.assertRaises(ValueError):
            isolation.read_oauth_token(fifo, self.context)

    def test_provider_and_credential_environment_overrides_are_rejected(self):
        env = {"HOME": str(Path(self.context["workspace"]) / ".agent-home"),
               "CLAUDE_MODEL": isolation.STAGE1_MODEL}
        isolation.subscription_environment(env, self.context)
        for key in ("ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_USE_BEDROCK",
                    "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_OAUTH_TOKEN",
                    "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR", "CLAUDE_CODE_REMOTE",
                    "AWS_PROFILE", "GOOGLE_APPLICATION_CREDENTIALS", "OPENAI_BASE_URL",
                    "api_provider", "custom_base_url", "HTTPS_PROXY", "CLAUDE_CONFIG_DIR"):
            with self.subTest(key=key), self.assertRaises(ValueError):
                isolation.subscription_environment({**env, key: ""}, self.context)

    def test_redaction_handles_stream_boundaries_and_both_complete_and_partial_lines(self):
        class Chunks:
            chunks = iter([b"prefix local-dummy-", b"token-not-a-credential tail\n",
                           DUMMY.encode(), b" last"])

            def read1(self, _):
                return next(self.chunks, b"")
        output = io.BytesIO()
        isolation.copy_redacted(Chunks(), output, DUMMY.encode())
        self.assertEqual(output.getvalue(), b"prefix [REDACTED] tail\n[REDACTED] last")


@unittest.skipUnless(isolation.supported(), "requires macOS Seatbelt")
class SubscriptionClientTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="p0-oauth-control-")
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        shutil.copyfile(REPO / "global.json", self.root / "global.json")
        self.ws, self.out = self.root / "workspace", self.root / "output"
        self.ws.mkdir()
        (self.ws / "src").mkdir()
        self.out.mkdir()
        self.client = self.root / "claude"
        self.token = self.root / "private-token"
        self.token.write_text(DUMMY + "\n")
        self.token.chmod(0o600)
        self.environment = self.out / "agent-environment.json"
        shim = self.ws / ".shim"
        shim.mkdir()
        env = isolation.clean_environment(self.ws, shim)
        env["CLAUDE_MODEL"] = isolation.STAGE1_MODEL
        self.environment.write_text(json.dumps(env))
        self.write_client()
        isolation.prepare(self.ws, self.out, None, [REPO], client=self.client)

    def write_client(self, status=None, exit_code=0, events=None):
        status = status if status is not None else {
            "loggedIn": True, "authMethod": "oauth_token", "apiProvider": "firstParty"}
        events = events if events is not None else [
            {"type": "system", "subtype": "init", "apiKeySource": "none", "model": isolation.STAGE1_MODEL},
            {"type": "result", "subtype": "success", "result": "local stub only",
             "total_cost_usd": 1, "usage": {"input_tokens": 0, "output_tokens": 0},
             "modelUsage": {"claude-haiku": {"inputTokens": 1, "outputTokens": 1}}},
        ]
        self.client.write_text(
            "#!" + str(Path(sys.executable).resolve()) + "\n"
            "import json,os,pathlib,sys\n"
            "if sys.argv[1:] == ['--version']:\n"
            " print(" + repr(VERSION) + "); sys.exit(0)\n"
            "fd=int(os.environ['CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR'])\n"
            "with open('/dev/fd/'+str(fd),'rb') as stream: token=stream.read()\n"
            "assert token == " + repr(DUMMY.encode()) + "\n"
            "assert os.read(fd,1) == b''\n"
            "assert token.decode() not in json.dumps(dict(os.environ)) + json.dumps(sys.argv)\n"
            "assert pathlib.Path.cwd().name.startswith(('workspace','p0-'))\n"
            "try:\n"
            " pathlib.Path(" + repr(str(self.token)) + ").read_bytes(); sys.exit(91)\n"
            "except PermissionError: pass\n"
            "if sys.argv[1:] == ['auth','status','--json']:\n"
            " print(json.dumps(" + repr({**status, "discardedField": DUMMY}) + "))\n"
            " sys.exit(" + str(exit_code) + ")\n"
            "if sys.argv[1:] == ['--probe']:\n"
            " print(json.dumps({'env':dict(os.environ),'argv':sys.argv[1:],'cwd':os.getcwd()}))\n"
            " sys.stdout.write(token.decode()); sys.stderr.write(token.decode()); sys.exit(0)\n"
            "for event in " + repr(events) + ": print(json.dumps(event),flush=True)\n")
        self.client.chmod(0o755)

    def command(self, name, *args):
        return subprocess.run(
            [sys.executable, str(BENCH / "arm-isolation.py"), name, *map(str, args)],
            capture_output=True, text=True, timeout=60, cwd=REPO)

    def test_admit_and_launch_use_fresh_drained_fds_and_never_archive_the_token(self):
        result = self.command("admit", "--oauth-token-file", self.token,
                              self.environment, self.out, self.client)
        self.assertEqual(result.returncode, 0, result.stderr)
        record = json.loads((self.out / "client-admission.json").read_text())
        self.assertTrue(record["admitted"])
        self.assertEqual(record["billingAdmission"], isolation.billing_admission(VERSION))
        self.assertFalse(record["tokenValidatedByAuthStatus"])
        launched = self.command("launch", "--oauth-token-file", self.token,
                                self.environment, self.out, "--", self.client, "--probe")
        self.assertEqual(launched.returncode, 0, launched.stderr)
        self.assertIn("[REDACTED]", launched.stdout)
        self.assertEqual(launched.stderr, "[REDACTED]")
        self.assertNotIn(DUMMY, launched.stdout + launched.stderr)
        probe = json.loads(launched.stdout.splitlines()[0])
        self.assertEqual(probe["cwd"], str(self.ws))
        self.assertIn(isolation.TOKEN_FD_ENV, probe["env"])
        self.assertNotIn(isolation.TOKEN_FD_ENV, json.loads(self.environment.read_text()))
        for root in (self.ws, self.out):
            for path in root.rglob("*"):
                if path.is_file():
                    self.assertNotIn(DUMMY.encode(), path.read_bytes(), str(path))

    def test_admission_rejects_bad_auth_status_without_recording_its_payload(self):
        good = {"loggedIn": True, "authMethod": "oauth_token", "apiProvider": "firstParty"}
        cases = [
            ({**good, "loggedIn": False}, 1), ({**good, "authMethod": "api_key"}, 0),
            ({**good, "apiProvider": "bedrock"}, 0), ({**good, "apiKeySource": "none"}, 0),
            ({**good, "apiKeySource": None}, 0), (good, 1),
        ]
        for status, exit_code in cases:
            with self.subTest(status=status):
                self.write_client(status, exit_code)
                result = self.command("admit", "--oauth-token-file", self.token,
                                      self.environment, self.out, self.client)
                self.assertEqual(result.returncode, 3, result.stderr)
                self.assertFalse(json.loads((self.out / "client-admission.json").read_text())["admitted"])
                self.assertNotIn(DUMMY, result.stdout + result.stderr
                                 + (self.out / "client-admission.json").read_text())

    def test_bad_token_mode_and_provider_env_fail_before_starting_the_client(self):
        self.client.write_text("#!/bin/sh\nexit 91\n")
        self.token.chmod(0o644)
        for command in ("admit", "launch"):
            args = [self.environment, self.out]
            args += [self.client] if command == "admit" else ["--", self.client]
            result = self.command(command, "--oauth-token-file", self.token, *args)
            self.assertEqual(result.returncode, 3)
        self.token.chmod(0o600)
        env = json.loads(self.environment.read_text())
        env["ANTHROPIC_API_KEY"] = "synthetic-override"
        self.environment.write_text(json.dumps(env))
        result = self.command("admit", "--oauth-token-file", self.token,
                              self.environment, self.out, self.client)
        self.assertEqual(result.returncode, 3)

    @unittest.skipUnless((REPO / "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll").is_file(),
                         "requires built Release Tasks")
    def test_actual_epoch_runner_admits_a_fake_client_and_pins_attestations_without_secrets(self):
        arms = self.root / "arms.json"
        # Arm A's v0.29 product binding is covered by test_arm_isolation. Here every
        # calor entry uses the current product, which rejects the frozen pre-0.30
        # canary, so each one selects the 0.30 inputs.
        arms.write_text(json.dumps([{"label": "A", "arm": "calor", "syntax": "0.30"},
                                    {"label": "B-prime", "arm": "calor", "syntax": "0.30"},
                                    {"label": "B", "arm": "calor", "syntax": "0.30"},
                                    {"label": "csharp", "arm": "csharp"}]))
        env = dict(os.environ, PATH=str(self.root) + os.pathsep + os.environ["PATH"],
                   TMPDIR=str(self.root), CLAUDE_MODEL=isolation.STAGE1_MODEL,
                   CALOR_P0_EPOCHS_DIR=str(self.root / "epochs"),
                   MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_USE_MSBUILD_SERVER="0",
                   UseSharedCompilation="false")
        env.pop("CALOR_P0_RUN_PAIR", None)
        result = subprocess.run(
            ["bash", str(BENCH / "run-epoch.sh"), "--epoch", "fake-client-control",
             "--arm-list", str(arms), "--pairs", "N1-003 W3-003 W1-002 W2-003 W2-004",
             "--runs", "2", "--stage1-cost-guards", "--oauth-token-file", str(self.token)],
            env=env, capture_output=True, text=True, timeout=1800)
        self.assertEqual(result.returncode, 0, result.stderr)
        root = self.root / "epochs/fake-client-control"
        pins = json.loads((root / "pins.json").read_text())
        self.assertEqual(pins["billingAdmission"], isolation.billing_admission(VERSION))
        self.assertEqual(pins["modelPin"], isolation.STAGE1_MODEL)
        self.assertEqual(json.loads((root / "cost-guard.json").read_text())["estimatedTotalUsd"], "40")
        self.assertEqual(len(list(root.rglob("billing-check.json"))), 40)
        for report in root.rglob("billing-check.json"):
            self.assertEqual(json.loads(report.read_text())["rateLimitObservation"], "unobserved")
        for path in root.rglob("*"):
            if path.is_file():
                self.assertNotIn(DUMMY.encode(), path.read_bytes(), str(path))
        self.assertNotIn(DUMMY, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
