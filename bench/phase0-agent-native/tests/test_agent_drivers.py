"""Agent drivers (#1651): claude, codex, gemini and copilot, with no agent CLI installed.

Every CLI here is a stub executable (as test_initialized_workspace.py stubs `claude`).
The normaliser samples under fixtures/agent-transcripts/ are hand-built from each CLI's
documented output format, not recorded from a run; README.md there names the source
of each. No test calls a model or needs an API key.
"""
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

BENCH = Path(__file__).resolve().parents[1]
REPO = BENCH.parents[1]
RUN_PAIR = BENCH / "run-pair.sh"
SAMPLES = BENCH / "tests/fixtures/agent-transcripts"
TYPES = BENCH / "tests/fixtures/arm-types"
TOY_PAIR = BENCH / "tests/fixtures/arm-type-pairs/T1-001-toy-clamp"
spec = importlib.util.spec_from_file_location("agent_drivers", BENCH / "agent-drivers.py")
drivers = importlib.util.module_from_spec(spec)
spec.loader.exec_module(drivers)
TOOLS = all(shutil.which(t) for t in ("bash", "jq", "shasum"))
DLL = REPO / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
TASKS = REPO / "src/Calor.Tasks/bin/Release/net10.0/calor.dll"
HAVE_PRODUCT = TOOLS and shutil.which("dotnet") and DLL.is_file() and TASKS.is_file()
API_KEYS = ("OPENAI_API_KEY", "CODEX_API_KEY", "AZURE_OPENAI_API_KEY", "GEMINI_API_KEY",
            "GOOGLE_API_KEY", "GOOGLE_GENAI_USE_VERTEXAI", "GOOGLE_APPLICATION_CREDENTIALS",
            "COPILOT_PROVIDER_API_KEY", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN")
CLAUDE_RESULT = {"type": "result", "subtype": "success", "num_turns": 1, "total_cost_usd": 0.0,
                 "usage": {"input_tokens": 1, "output_tokens": 1}}

STUB = r'''#!PYTHON
"""Stub agent CLI: records its argv, does the task and prints a sample transcript."""
import json, os, shutil, subprocess, sys
from pathlib import Path
name = Path(sys.argv[0]).name
args = sys.argv[1:]
if args[:1] in (["--version"], ["-V"]):
    print({"claude": "2.1.326 (Claude Code)", "codex": "codex-cli 0.172.0",
           "gemini": "0.73.0", "copilot": "GitHub Copilot CLI 1.0.124"}[name]); sys.exit(0)
if args[:2] == ["login", "status"]:
    print("Logged in using ChatGPT"); sys.exit(0)
with open(os.environ["STUB_LOG"], "a") as log:
    log.write(json.dumps({"name": name, "argv": args, "cwd": os.getcwd(),
                          "env": {k: os.environ.get(k) for k in ("HOME", "CODEX_HOME", "COPILOT_HOME",
                                                                 "PATH")}}) + "\n")
reference = os.environ.get("STUB_REFERENCE")
if reference:
    shutil.copytree(reference, ".", dirs_exist_ok=True)
for command in filter(None, os.environ.get("STUB_COMMANDS", "").split(";;")):
    subprocess.run(command, shell=True, check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
if name == "claude":
    print(json.dumps({"type": "assistant", "message": {"id": "m1", "role": "assistant", "content": []}}))
    print(json.dumps(RESULT))
else:
    sys.stdout.write(Path(os.environ["STUB_TRANSCRIPT"]).read_text())
    usage = os.environ.get("STUB_USAGE")
    if name == "copilot" and usage and "--usage-output-file" in args:
        shutil.copyfile(usage, args[args.index("--usage-output-file") + 1])
'''


def write_stubs(directory):
    directory.mkdir(parents=True, exist_ok=True)
    text = STUB.replace("PYTHON", sys.executable, 1).replace("RESULT", repr(CLAUDE_RESULT))
    for name in ("claude", "codex", "gemini", "copilot"):
        (directory / name).write_text(text)
        (directory / name).chmod(0o755)


class NormaliserTests(unittest.TestCase):
    """Committed samples -> turns, the token fields and the primer-read event."""

    def normalize(self, agent, sample, **kw):
        with tempfile.TemporaryDirectory() as tmp:
            summary = drivers.normalize(agent, SAMPLES / sample, tmp, journal=SAMPLES / "calor-journal.jsonl", **kw)
            envelope = json.loads((Path(tmp) / "agent.json").read_text())
            events = [json.loads(line) for line in (Path(tmp) / "transcript.jsonl").read_text().splitlines()]
        return summary, envelope, events

    def assert_primer(self, summary):
        self.assertEqual(summary["primerRead"], {"read": True, "first": "2026-12-12T00:00:02.500000Z",
                                                 "count": 2, "source": "calor-wrapper-journal"})

    def test_codex(self):
        summary, envelope, events = self.normalize("codex", "codex.jsonl")
        self.assertEqual((summary["turns"], summary["toolCalls"]), (5, 4))
        self.assertEqual(summary["tokens"], {"input": 24310, "cachedInput": 19200, "output": 1450})
        self.assertIsNone(envelope["total_cost_usd"])
        self.assertEqual(envelope["modelUsage"]["unknown"]["outputTokens"], 1450)
        self.assert_primer(summary)
        bash = [b["input"]["command"] for e in events if e["type"] == "assistant"
                for b in e["message"]["content"] if b.get("name") == "Bash"]
        self.assertEqual(bash, ["bash -lc 'cat ../spec.md'", "bash -lc 'dotnet build'"])

    def test_gemini(self):
        summary, envelope, _ = self.normalize("gemini", "gemini.jsonl")
        self.assertEqual((summary["turns"], summary["toolCalls"]), (4, 3))
        self.assertEqual(summary["tokens"], {"input": 20000, "cachedInput": 15000, "output": 900})
        self.assertEqual((summary["model"], envelope["num_turns"]), ("gemini-3-pro", 4))
        self.assert_primer(summary)

    def test_copilot_tokens_come_from_the_usage_file(self):
        summary, envelope, _ = self.normalize("copilot", "copilot.jsonl",
                                              usage_file=SAMPLES / "copilot-usage.json")
        self.assertEqual((summary["turns"], summary["toolCalls"]), (3, 3))
        self.assertEqual(summary["tokens"], {"input": 30000, "cachedInput": 22000, "output": 1200})
        self.assertEqual(summary["model"], "gpt-6.2-sol")
        self.assert_primer(summary)

    def test_turn_and_build_readers_accept_the_normalised_transcript(self):
        capture = importlib.util.spec_from_file_location("hc", BENCH / "harness-capture.py")
        hc = importlib.util.module_from_spec(capture)
        capture.loader.exec_module(hc)
        with tempfile.TemporaryDirectory() as tmp:
            drivers.normalize("codex", SAMPLES / "codex.jsonl", tmp)
            self.assertEqual(hc.count_turns(Path(tmp) / "transcript.jsonl")["assistantMessages"], 5)
            builds = hc.extract_builds(Path(tmp) / "transcript.jsonl")
            self.assertEqual([(b["kind"], b["exitCode"]) for b in builds], [("dotnet-build", 0)])

    def test_no_journal_means_unknown_primer_read(self):
        self.assertEqual(drivers.primer_reads(None)["read"], None)

    def test_sanitize_strips_session_ids_and_local_paths(self):
        text = '{"thread_id":"abc","x":"/Users/someone/ws/src","u":"0f8fad5b-d9cb-469f-a165-70867728950e"}'
        clean = drivers.sanitize_text(text, ["/Users/someone/ws"])
        self.assertEqual(clean, '{"thread_id":"<id>","x":"<path>/src","u":"<id>"}')


class ContractTests(unittest.TestCase):
    def test_every_driver_declares_the_contract(self):
        fields = {"command", "versionArgs", "modelEnv", "initAi", "initFiles", "mcp", "userConfig",
                  "writeBlocks", "transcript", "reportsCost", "budget", "invalidMarkers", "billing",
                  "isolation", "verifiedAgainst"}
        for name in drivers.DRIVERS:
            with self.subTest(name=name):
                self.assertLessEqual(fields, set(drivers.DRIVERS[name]))
        self.assertEqual(drivers.DRIVERS["claude"]["invalidMarkers"],
                         ["hit your session limit", "rate limit", "overloaded", "api error"])

    def test_argument_lists(self):
        with tempfile.TemporaryDirectory() as tmp:
            mcp = Path(tmp) / "mcp.json"
            mcp.write_text(json.dumps({"mcpServers": {"calor": {"command": "/w/calor", "args": ["mcp", "--stdio"]}}}))
            self.assertEqual(drivers.build_argv("claude", "P", "m1", mcp), [
                "claude", "--print", "--verbose", "--output-format", "stream-json", "--forward-subagent-text",
                "--dangerously-skip-permissions", "--model", "m1", "--mcp-config", str(mcp),
                "--strict-mcp-config", "P"])
            codex = drivers.build_argv("codex", "P", "gpt-x", mcp)
            self.assertEqual(codex[:2], ["codex", "exec"])
            for flag in ("--json", "--ephemeral", "--ignore-user-config"):
                self.assertIn(flag, codex)
            self.assertIn('mcp_servers.calor.command="/w/calor"', codex)
            self.assertIn('mcp_servers.calor.args=["mcp", "--stdio"]', codex)
            self.assertEqual(codex[-2:], ["--", "P"])
            self.assertNotIn('model_reasoning_effort="medium"', codex)
            self.assertNotIn("--dangerously-bypass-hook-trust", codex)
            with patch.dict(os.environ, {"CODEX_TRUST_PROJECT_HOOKS": "1"}):
                self.assertIn("--dangerously-bypass-hook-trust", drivers.build_argv("codex", "P", "gpt-x", mcp))
                self.assertNotIn("--dangerously-bypass-hook-trust", drivers.build_argv("claude", "P", "m1", mcp))
            effort = drivers.build_argv("codex", "P", "gpt-x", mcp, effort="medium")
            self.assertEqual(effort[effort.index("-m"):effort.index("-m") + 4],
                             ["-m", "gpt-x", "-c", 'model_reasoning_effort="medium"'])
            for name, value in (("codex", "extreme"), ("claude", "medium")):
                with self.assertRaises(ValueError):
                    drivers.build_argv(name, "P", "m", None, effort=value)
            gemini = drivers.build_argv("gemini", "P", "g", None)
            self.assertEqual(gemini, ["gemini", "--output-format", "stream-json", "--approval-mode", "yolo",
                                      "--model", "g", "--prompt", "P"])
            copilot = drivers.build_argv("copilot", "P", "c", mcp, "/u.json", 5)
            for flag in ("--disable-builtin-mcps", "--no-ask-user", "--allow-all-tools",
                         "--allow-all-mcp-server-instructions"):
                self.assertIn(flag, copilot)
            self.assertEqual(copilot[copilot.index("--additional-mcp-config") + 1], "@" + str(mcp))
            self.assertEqual(copilot[copilot.index("--max-ai-credits") + 1], "5")

    def test_admission_refuses_api_keys_and_non_subscription_logins(self):
        with self.assertRaisesRegex(drivers.Refusal, "never falls back to API billing"):
            drivers.admit("codex", {"OPENAI_API_KEY": "x", "PATH": os.environ["PATH"]})
        with tempfile.TemporaryDirectory() as tmp:
            stub = Path(tmp) / "codex"
            stub.write_text("#!/bin/sh\necho 'Logged in using an API key'\n")
            stub.chmod(0o755)
            with self.assertRaisesRegex(drivers.Refusal, "not the subscription route"):
                drivers.admit("codex", {"PATH": tmp})
            stub.write_text("#!/bin/sh\necho 'Logged in using ChatGPT'\n")
            self.assertEqual(drivers.admit("codex", {"PATH": tmp})["status"], "Logged in using ChatGPT")

    def test_clients_use_the_dedicated_directory_and_nothing_is_copied(self):
        with tempfile.TemporaryDirectory() as tmp:
            config = Path(tmp) / "codex-home"
            config.mkdir()
            self.assertEqual(drivers.client_environment("codex", config), {"CODEX_HOME": str(config.resolve())})
            self.assertEqual(list(config.iterdir()), [])
            with self.assertRaisesRegex(drivers.Refusal, "--agent-config-dir"):
                drivers.client_environment("codex", None)
            with self.assertRaisesRegex(drivers.Refusal, "not \\$HOME"):
                drivers.client_environment("copilot", Path.home())
            gemini = drivers.client_environment("gemini", config, workspace=tmp)
            self.assertEqual(gemini["HOME"], str(config.resolve()))
            trusted = json.loads((config / ".gemini/trustedFolders.json").read_text())
            self.assertEqual(trusted, {str(Path(tmp).resolve()): "TRUST_FOLDER"})

    def test_post_run_check_invalidates_blocked_writes(self):
        with tempfile.TemporaryDirectory() as tmp:
            (Path(tmp) / "obj").mkdir()
            (Path(tmp) / "obj/A.g.cs").write_text("generated")
            self.assertIsNone(drivers.post_run_check("codex", tmp, r"\.g\.cs$"))
            (Path(tmp) / "B.g.cs").write_text("hand-written")
            self.assertIn("B.g.cs", drivers.post_run_check("codex", tmp, r"\.g\.cs$"))
            self.assertIsNone(drivers.post_run_check("claude", tmp, r"\.g\.cs$"))


@unittest.skipUnless(TOOLS, "bash, jq and shasum are required")
class StubRunTests(unittest.TestCase):
    """Live-mode runs of the toy arm type with a stub CLI per driver (no dotnet)."""

    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="p0-drivers-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.bin = self.root / "bin"
        write_stubs(self.bin)
        self.log = self.root / "stub.jsonl"

    def env(self, agent, **extra):
        env = {k: v for k, v in os.environ.items() if k not in API_KEYS}
        env.update(TMPDIR=str(self.root), PATH=str(self.bin) + os.pathsep + os.environ["PATH"],
                   STUB_LOG=str(self.log), STUB_REFERENCE=str(TOY_PAIR / "reference/toy"),
                   STUB_COMMANDS="toyc build", CALOR_P0_TIMEOUT_OVERRIDE="120",
                   STUB_TRANSCRIPT=str(SAMPLES / ("%s.jsonl" % agent)) if agent != "claude" else "",
                   STUB_USAGE=str(SAMPLES / "copilot-usage.json"),
                   **{drivers.DRIVERS[agent]["modelEnv"]: "pinned-model"})
        env.update(extra)
        return env

    def run_toy(self, agent, out, **extra):
        args = ["bash", str(RUN_PAIR), "--pair", str(TOY_PAIR), "--arm", "toy", "--arm-definitions", str(TYPES),
                "--no-isolation", "--out", str(out)]
        if agent != "claude":
            config = self.root / ("%s-home" % agent)
            config.mkdir(exist_ok=True)
            args += ["--agent", agent, "--agent-config-dir", str(config)]
        return subprocess.run(args, capture_output=True, text=True, timeout=300, env=self.env(agent, **extra))

    def calls(self):
        return [json.loads(line) for line in self.log.read_text().splitlines()] if self.log.exists() else []

    def test_each_driver_builds_its_argument_list_and_normalises_the_run(self):
        expected_turns = {"codex": 5, "gemini": 4, "copilot": 3}
        for agent in ("codex", "gemini", "copilot"):
            with self.subTest(agent=agent):
                self.log.unlink(missing_ok=True)
                out = self.root / ("out-" + agent)
                run = self.run_toy(agent, out)
                self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
                (call,) = self.calls()
                prompt = call["argv"][-1]
                self.assertIn("toyc build", prompt)
                self.assertEqual([call["name"]] + call["argv"][:-1], drivers.build_argv(
                    agent, prompt, "pinned-model", None,
                    out / "T1-001-toy-clamp/toy/run-1/client-usage.json" if agent == "copilot" else None)[:-1])
                home = {"codex": "CODEX_HOME", "gemini": "HOME", "copilot": "COPILOT_HOME"}[agent]
                self.assertEqual(call["env"][home], str(self.root / ("%s-home" % agent)))
                run_dir = out / "T1-001-toy-clamp/toy/run-1"
                result = json.loads((run_dir / "result.json").read_text())
                self.assertEqual((result["agent"], result["taskSuccess"], result["invalid"]), (agent, True, False))
                self.assertEqual(result["turns"]["assistantMessages"], expected_turns[agent])
                self.assertGreater(result["tokens"]["output"], 0)
                self.assertEqual(result["iterations"], 1)
                self.assertTrue((run_dir / "agent-raw.jsonl").is_file())

    def test_claude_passes_the_same_arguments_as_before_the_driver_contract(self):
        out = self.root / "out-claude"
        run = self.run_toy("claude", out, CLAUDE_MODEL="claude-pinned")
        self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
        (call,) = self.calls()
        self.assertEqual(call["argv"][:-1], ["--print", "--verbose", "--output-format", "stream-json",
                                             "--forward-subagent-text", "--dangerously-skip-permissions",
                                             "--model", "claude-pinned"])
        result = json.loads((out / "T1-001-toy-clamp/toy/run-1/result.json").read_text())
        self.assertNotIn("agent", result)

    def test_an_api_key_refuses_the_run_before_the_cli_starts(self):
        run = self.run_toy("codex", self.root / "out-key", OPENAI_API_KEY="sk-test-not-a-key")
        self.assertEqual(run.returncode, 3, run.stderr)
        self.assertIn("subscription admission refused", run.stderr)
        self.assertEqual(self.calls(), [])

    @unittest.skipUnless(sys.platform == "darwin", "read isolation is macOS-only; elsewhere every live run exits 3")
    def test_isolation_admits_only_codex_and_needs_its_dedicated_home(self):
        for agent, code, message in (("gemini", 3, "does not admit"), ("copilot", 3, "does not admit"),
                                     ("codex", 2, "--agent-config-dir")):
            run = subprocess.run(["bash", str(RUN_PAIR), "--pair", str(TOY_PAIR), "--arm", "toy",
                                  "--arm-definitions", str(TYPES), "--agent", agent, "--out", str(self.root / "o")],
                                 capture_output=True, text=True, timeout=60, env=self.env(agent))
            self.assertEqual(run.returncode, code, (agent, run.stderr))
            self.assertIn(message, run.stderr)
        self.assertEqual(self.calls(), [])

    def test_epoch_pins_record_agent_version_and_model(self):
        stub_runner = self.root / "run-pair-stub"
        stub_runner.write_text("#!/bin/sh\nexit 0\n")
        stub_runner.chmod(0o755)
        versions = {"codex": "codex-cli 0.172.0", "gemini": "0.73.0", "copilot": "GitHub Copilot CLI 1.0.124"}
        for agent, version in versions.items():
            with self.subTest(agent=agent):
                env = self.env(agent, CALOR_P0_EPOCHS_DIR=str(self.root / "epochs"),
                               CALOR_P0_RUN_PAIR=str(stub_runner))
                run = subprocess.run([sys.executable, str(BENCH / "run-arms-epoch.py"), "--epoch", agent + "-pins",
                                      "--arms", "csharp", "--pairs", "W5A-001", "--null-agent", "--agent", agent,
                                      "--run-count-limit", "1"],
                                     capture_output=True, text=True, env=env, timeout=60)
                self.assertNotEqual(run.returncode, 2, run.stderr)
                pins = json.loads((self.root / "epochs" / (agent + "-pins") / "pins.json").read_text())
                self.assertEqual((pins["agent"], pins["agentVersion"], pins["modelPin"]),
                                 (agent, version, "pinned-model"))


@unittest.skipUnless(HAVE_PRODUCT, "build Release Compiler and Tasks first")
class InitializedCheckTests(unittest.TestCase):
    """`calor check` after an edit is one journal record with cmd "check", for every driver."""

    def test_calor_check_is_journalled_for_each_driver(self):
        pair = BENCH / "pairs/N1-001-string-utils"
        for agent in ("claude", "codex", "gemini", "copilot"):
            with self.subTest(agent=agent), tempfile.TemporaryDirectory(prefix="p0-check-") as tmp:
                root = Path(tmp).resolve()
                shutil.copyfile(REPO / "global.json", root / "global.json")
                stubs = root / "bin"
                write_stubs(stubs)
                log = root / "stub.jsonl"
                env = {k: v for k, v in os.environ.items() if k not in API_KEYS}
                env.update(TMPDIR=str(root), PATH=str(stubs) + os.pathsep + os.environ["PATH"],
                           STUB_LOG=str(log), STUB_COMMANDS="printf '\\n' >> $(ls *.calr | head -1);;calor check .",
                           STUB_TRANSCRIPT=str(SAMPLES / ("%s.jsonl" % agent)) if agent != "claude" else "",
                           CALOR_TELEMETRY_OPTOUT="1", MSBUILDDISABLENODEREUSE="1",
                           DOTNET_CLI_USE_MSBUILD_SERVER="0", UseSharedCompilation="false")
                out = root / "out"
                args = ["bash", str(RUN_PAIR), "--pair", str(pair), "--arm", "calor", "--no-isolation",
                        "--initialized-workspace", "--syntax", "0.30", "--out", str(out),
                        "--arm-repo-root", str(REPO), "--calor-dll", str(DLL)]
                if agent != "claude":
                    (root / "client-home").mkdir()
                    args += ["--agent", agent, "--agent-config-dir", str(root / "client-home")]
                run = subprocess.run(args, capture_output=True, text=True, timeout=900, env=env, cwd=root)
                self.assertEqual(run.returncode, 0, run.stdout[-3000:] + run.stderr[-3000:])
                run_dir = out / pair.name / "calor+initialized/run-1"
                journal = [json.loads(line) for line in (run_dir / "journal.jsonl").read_text().splitlines()]
                checks = [r for r in journal if r["cmd"] == "check"]
                self.assertEqual([(r["cmd"], r["edited"]) for r in checks], [("check", True)], journal)
                validate = subprocess.run(["bash", str(BENCH / "validate-telemetry.sh"), str(run_dir / "journal.jsonl")],
                                          capture_output=True, text=True)
                self.assertEqual(validate.returncode, 0, validate.stdout + validate.stderr)
                (call,) = [json.loads(line) for line in log.read_text().splitlines()]
                if agent == "codex":
                    self.assertTrue(any(a.startswith("mcp_servers.calor.command=") and a.endswith('/calor"')
                                        for a in call["argv"]), call["argv"])
                print("CHECK %s: journal cmd=check edited=true (%d records)" % (agent, len(journal)), flush=True)


if __name__ == "__main__":
    unittest.main()


ISOLATION = importlib.util.spec_from_file_location("arm_isolation", BENCH / "arm-isolation.py")
arm_isolation = importlib.util.module_from_spec(ISOLATION)
ISOLATION.loader.exec_module(arm_isolation)

CODEX_STUB = r'''#!PYTHON
"""Stub Codex in a cask layout, run inside the harness's Seatbelt profile."""
import json, os, subprocess, sys
from pathlib import Path
args = sys.argv[1:]
home = Path(os.environ["CODEX_HOME"])
if args[:1] == ["--version"]:
    print("codex-cli 0.172.0"); sys.exit(0)
if args[:2] == ["login", "status"]:
    print("Logged in using ChatGPT" if (home / "auth.json").is_file() else "Not logged in")
    sys.exit(0 if (home / "auth.json").is_file() else 1)
record = {"argv": args, "cwd": os.getcwd(), "home": os.environ.get("HOME"),
          "codexHome": str(home), "path": os.environ.get("PATH")}
for name, path in (("operatorHome", "ORIGINAL_HOME"), ("checkout", "CHECKOUT")):
    try:
        os.listdir(path); record[name] = "readable"
    except OSError:
        record[name] = "denied"
(home / "calls.jsonl").open("a").write(json.dumps(record) + "\n")
Path("TextUtils.cs").write_text(REFERENCE)
subprocess.run(["dotnet", "build", "--nologo", "-v", "q"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
sys.stdout.write(TRANSCRIPT)
'''


@unittest.skipUnless(HAVE_PRODUCT and arm_isolation.supported(), "macOS Seatbelt and a Release product")
class IsolatedCodexTests(unittest.TestCase):
    """A live-mode Codex run inside the #1762 boundary, with a stub CLI and no model call."""

    def test_isolated_codex_run_admits_the_client_and_nothing_else(self):
        pair = BENCH / "pairs/N1-001-string-utils"
        reference = (pair / "reference/csharp/TextUtils.cs").read_text()
        with tempfile.TemporaryDirectory(prefix="p0-codex-iso-") as tmp:
            root = Path(tmp).resolve()
            shutil.copyfile(REPO / "global.json", root / "global.json")
            cask = root / "cask/codex/0.172.0/bin"
            cask.mkdir(parents=True)
            (cask / "codex").write_text(CODEX_STUB.replace("PYTHON", str(Path(sys.executable).resolve()), 1)
                                        .replace("REFERENCE", repr(reference))
                                        .replace("TRANSCRIPT", repr((SAMPLES / "codex.jsonl").read_text()))
                                        .replace("ORIGINAL_HOME", str(Path.home()))
                                        .replace("CHECKOUT", str(REPO)))
            (cask / "codex").chmod(0o755)
            config = root / "codex-home"
            config.mkdir()
            (config / "auth.json").write_text('{"auth_mode": "chatgpt"}')
            env = {k: v for k, v in os.environ.items() if k not in API_KEYS}
            env.update(TMPDIR=str(root), PATH=str(cask) + os.pathsep + os.environ["PATH"],
                       MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_USE_MSBUILD_SERVER="0",
                       UseSharedCompilation="false", CODEX_MODEL="gpt-pinned")
            out = root / "out"
            run = subprocess.run(["bash", str(RUN_PAIR), "--pair", str(pair), "--arm", "csharp", "--agent", "codex",
                                  "--agent-config-dir", str(config), "--out", str(out),
                                  "--arm-repo-root", str(REPO), "--calor-dll", str(DLL)],
                                 capture_output=True, text=True, timeout=900, env=env, cwd=root)
            self.assertEqual(run.returncode, 0, run.stdout[-3000:] + run.stderr[-3000:])
            run_dir = out / pair.name / "csharp/run-1"
            (call,) = [json.loads(line) for line in (config / "calls.jsonl").read_text().splitlines()]
            self.assertIn("--dangerously-bypass-approvals-and-sandbox", call["argv"])
            self.assertNotIn("--sandbox", call["argv"])
            self.assertEqual(call["codexHome"], str(config))
            self.assertIn("/.agent-home", call["home"])
            self.assertEqual((call["checkout"], call["operatorHome"]), ("denied", "denied"))
            client_canary = json.loads((run_dir / "isolation-client-canary.json").read_text())
            self.assertTrue(client_canary["ok"], client_canary)
            result = json.loads((run_dir / "result.json").read_text())
            self.assertEqual((result["agent"], result["taskSuccess"], result["invalid"]), ("codex", True, False))
            self.assertEqual(result["isolation"]["mode"], "seatbelt")
            self.assertTrue(result["isolation"]["canary"]["ok"])
            self.assertIn("heredoc-zsh", [c["name"] for c in result["isolation"]["canary"]["checks"]])
            self.assertIsNone(result["isolation"]["invalidReason"])
            print("ISOLATED codex: client canary ok, checkout denied, taskSuccess=%s" % result["taskSuccess"],
                  flush=True)

    def test_client_canary_fails_without_credentials(self):
        with tempfile.TemporaryDirectory(prefix="p0-codex-canary-") as tmp:
            root = Path(tmp).resolve()
            ws, product, out = root / "workspace", root / "product", root / "output"
            (ws / "src").mkdir(parents=True)
            (ws / ".shim").mkdir()
            (product / "Sdk").mkdir(parents=True)
            out.mkdir()
            cask = root / "cask/codex/1/bin"
            cask.mkdir(parents=True)
            (cask / "codex").write_text(CODEX_STUB.replace("PYTHON", str(Path(sys.executable).resolve()), 1)
                                        .replace("REFERENCE", "''").replace("TRANSCRIPT", "''")
                                        .replace("ORIGINAL_HOME", "/nonexistent").replace("CHECKOUT", str(REPO)))
            (cask / "codex").chmod(0o755)
            config = root / "codex-home"
            config.mkdir()
            env = arm_isolation.clean_environment(ws, ws / ".shim")
            (out / "agent-environment.json").write_text(json.dumps(env))
            arm_isolation.prepare(ws, out, product, [root / "checkout"], client=cask / "codex",
                                  config=config, client_trees=[cask.parent], config_env="CODEX_HOME",
                                  config_writable=True)
            checks = [[str(cask / "codex"), "--version", "codex-cli"], [str(cask / "codex"), "login", "status", "ChatGPT"]]
            with self.assertRaisesRegex(ValueError, "client canary failed"):
                arm_isolation.client_canary(out, out / "agent-environment.json", checks)
            (config / "auth.json").write_text("{}")
            self.assertTrue(arm_isolation.client_canary(out, out / "agent-environment.json", checks)["ok"])
            policy = (out / "sandbox.sb").read_text()
            self.assertIn('(allow file-write* (subpath "%s"))' % config, policy)
