"""Offline checks for the #1820 resource-read capability script; no client, no compiler."""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import textwrap
import unittest

BENCH = Path(__file__).resolve().parents[1]
CHECK_DIR = BENCH / "client-resource-check"
SPEC = importlib.util.spec_from_file_location(
    "client_resource_check", CHECK_DIR / "client_resource_check.py")
crc = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(crc)


def _outcome(name):
    return crc.classify(crc.read_journal(CHECK_DIR / "samples" / name))


class ClassifyTests(unittest.TestCase):
    def test_sample_journals_classify_as_registered(self):
        outcome, observed = _outcome("reads.journal.jsonl")
        self.assertEqual("reads", outcome)
        self.assertEqual(("sample-client", "1.0.0"),
                         (observed["clientName"], observed["clientVersion"]))
        self.assertTrue(observed["resourcesList"] and observed["toolsList"])
        self.assertTrue(observed["calorHelpCompleted"])
        outcome, observed = _outcome("cannot-read.journal.jsonl")
        self.assertEqual("cannot read", outcome)
        self.assertFalse(observed["primerRead"])
        self.assertEqual("server not loaded", _outcome("server-not-loaded.journal.jsonl")[0])

    def test_committed_dry_pass_journal_reads(self):
        # The dry pass starts the wrapper from the script itself, as dry_pass() classifies it.
        outcome, observed = crc.classify(
            crc.read_journal(CHECK_DIR / "evidence" / "dry-pass.journal.jsonl"), detect_shell=False)
        self.assertEqual("reads", outcome)
        self.assertTrue(observed["calorHelpCompleted"])

    def test_missing_start_line_is_void_and_mark_separates_user_action(self):
        self.assertEqual("void", crc.classify([])[0])
        entries = crc.read_journal(CHECK_DIR / "samples" / "reads.journal.jsonl")
        primer = next(i for i, e in enumerate(entries) if "calor://primer" in e.get("line", ""))
        marked = entries[:primer] + [{"kind": "mark"}] + entries[primer:]
        outcome, observed = crc.classify(marked)
        self.assertEqual("cannot read", outcome)
        self.assertTrue(observed["userActionPrimerRead"])

    def test_shell_driven_server_is_not_the_client_loading_it(self):
        entries = crc.read_journal(CHECK_DIR / "samples" / "reads.journal.jsonl")
        by_parent = [dict(e, parent={"pid": 1, "command": "-zsh"}) if e.get("kind") == "start"
                     else e for e in entries]
        outcome, observed = crc.classify(by_parent)
        self.assertEqual("void", outcome)
        self.assertEqual((0, 1), (observed["mcpStarts"], observed["shellDrivenMcpStarts"]))
        self.assertFalse(observed["primerRead"])
        self.assertEqual("void", crc.classify(entries, shell_driven_pids=[4242])[0])
        self.assertEqual("reads", crc.classify(by_parent, detect_shell=False)[0])
        by_client = [dict(e, parent={"pid": 1, "command": "codex"}) if e.get("kind") == "start"
                     else e for e in entries]
        self.assertEqual("reads", crc.classify(by_client)[0])

    def test_aggregate_needs_two_attempts_unless_one_reads(self):
        attempt = lambda c: {"classification": c}
        self.assertEqual("pending", crc.aggregate([attempt("cannot read")]))
        self.assertEqual("cannot read", crc.aggregate([attempt("cannot read")], final=True))
        self.assertEqual("reads", crc.aggregate([attempt("cannot read"), attempt("reads")]))
        self.assertEqual("pending", crc.aggregate([attempt("void"), attempt("server not loaded")]))
        self.assertEqual("cannot read", crc.aggregate(
            [attempt("server not loaded"), attempt("cannot read")]))

    def test_sanitize_replaces_longest_path_first(self):
        text = crc.sanitize("/tmp/s/project/a and /tmp/s/home",
                            [("/tmp/s", "<session>"), ("/tmp/s/project", "<project>")])
        self.assertEqual("<project>/a and <session>/home", text)


class WrapperTests(unittest.TestCase):
    def test_wrapper_journals_requests_and_log_and_passes_stdout(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp = Path(tmp)
            server = tmp / "server.py"
            server.write_text(textwrap.dedent("""\
                import sys
                sys.stderr.write("[MCP] argv " + " ".join(sys.argv[1:]) + "\\n")
                for line in sys.stdin:
                    sys.stderr.write("[MCP] Received request\\n")
                    sys.stdout.write("echo " + line)
                """), encoding="utf-8")
            wrapper = tmp / "calor"
            wrapper.write_text((CHECK_DIR / "journal_wrapper.py").read_text(encoding="utf-8"),
                               encoding="utf-8")
            journal = tmp / "journal.jsonl"
            (tmp / "calor-wrapper.json").write_text(json.dumps({
                "journal": str(journal), "home": str(tmp),
                "command": [sys.executable, str(server)]}), encoding="utf-8")
            request = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize"})
            result = subprocess.run([sys.executable, str(wrapper), "mcp", "--stdio"],
                                    input=request + "\n", text=True, capture_output=True,
                                    timeout=60, env=dict(os.environ))
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual("echo " + request + "\n", result.stdout)
            entries = crc.read_journal(journal)
            self.assertEqual(["mcp", "--stdio", "--verbose"], entries[0]["effectiveArgv"])
            self.assertIn({"kind": "request", "line": request},
                          [{"kind": e["kind"], "line": e.get("line")} for e in entries])
            self.assertIn("[MCP] argv mcp --stdio --verbose",
                          [e.get("line") for e in entries if e["kind"] == "log"])
            self.assertEqual("exit", entries[-1]["kind"])


if __name__ == "__main__":
    unittest.main()
