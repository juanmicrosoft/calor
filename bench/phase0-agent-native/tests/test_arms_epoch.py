"""Three-condition epoch driver with a spend stop (#1815 part 3), product-free."""
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

BENCH = Path(__file__).resolve().parents[1]
DRIVER = BENCH / "run-arms-epoch.py"
FIXTURE = BENCH / "tests/fixtures/arm-definitions"
MODEL = "claude-opus-5-5"

STUB = r'''#!PYTHON
import json, os, sys
from pathlib import Path
args = sys.argv[1:]
config = json.loads(Path(os.environ["STUB_CONFIG"]).read_text())
def opt(name, default=None):
    return args[args.index(name) + 1] if name in args else default
with open(config["log"], "a") as log:
    log.write(json.dumps({"argv": args, "verify": [os.environ.get("CALOR_P0_VERIFY_EXPECTED"),
                                                     os.environ.get("CALOR_P0_VERIFY_GATE")]}) + "\n")
label = opt("--arm-label")
if "--canary-only" in args:
    print("canary build log line")
    print(json.dumps({"armConfigKey": opt("--arm-config"), "arm": label, "armCanary": "strict-ok"}, indent=2))
    sys.exit(0)
pair = json.loads((Path(opt("--pair")) / "pair.json").read_text())["id"]
run = int(opt("--run-offset")) + 1
slot = Path(opt("--out")) / pair / label / ("run-%d" % run)
slot.mkdir(parents=True, exist_ok=True)
billing = config.get("billing", {}).get(label, "subscription")
if "--oauth-token-file" in args:
    if billing == "admission-refused":
        sys.exit(3)
    version = "2.1.326 (stub client)"
    (slot / "client-admission.json").write_text(json.dumps({
        "admitted": True, "authStatus": {"loggedIn": True, "authMethod": "oauth_token", "apiProvider": "firstParty"},
        "billingAdmission": {"method": "oauth_token_fd", "subscription": "maintainer-attested Max",
                             "creditsOff": "maintainer-attested", "cliVersion": version}}))
    events = [{"type": "system", "subtype": "init", "parent_tool_use_id": None,
               "apiKeySource": "ANTHROPIC_API_KEY" if billing == "api-key" else "none",
               "model": os.environ.get("CLAUDE_MODEL")}]
    if billing == "overage":
        events.append({"type": "rate_limit_event", "rate_limit_info": {"status": "allowed", "isUsingOverage": True}})
    (slot / "transcript.jsonl").write_text("".join(json.dumps(e) + "\n" for e in events))
state = Path(config["log"] + ".invalid")
seen = json.loads(state.read_text()) if state.exists() else {}
key = "%s/%s/%d" % (pair, label, run)
invalid = seen.get(key, 0) < config.get("invalidAttempts", {}).get(label, 0)
denied = label in config.get("denied", [])
invalid = invalid or denied
if denied:
    (slot / "isolation.json").write_text(json.dumps({"invalidReason": "sandbox-denial",
        "sandboxDenials": {"entries": [{"operation": "file-read-data", "path": "/outside"}]}}))
seen[key] = seen.get(key, 0) + 1
state.write_text(json.dumps(seen))
cost = config["costs"].get(label)
(slot / "agent.json").write_text(json.dumps({"null_agent": True} if cost is None else {"total_cost_usd": cost}))
(slot / "result.json").write_text(json.dumps({"pair": pair, "arm": label, "run": run, "invalid": invalid,
                                              "taskSuccess": not invalid,
                                              "defect": {"caught": not invalid, "smokeTampered": False}}))
print(json.dumps({"pair": pair, "arm": label}))
'''


class DriverTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.stub = self.root / "run-pair-stub"
        self.stub.write_text(STUB.replace("PYTHON", sys.executable, 1))
        self.stub.chmod(0o755)
        self.log = self.root / "calls.jsonl"
        self.epochs = self.root / "epochs"
        self.definitions = self.root / "definitions"
        shutil.copytree(FIXTURE, self.definitions)
        dll, exemplar = self.root / "calor.dll", self.root / "primer.md"
        dll.write_text("not a real dll")
        exemplar.write_text("primer")
        arm_a = self.definitions / "arm-a"
        arm_a.mkdir()
        (arm_a / "arm.json").write_text(json.dumps({
            "key": "arm-a", "label": "calor-A", "language": "calor", "fixtures": "pair",
            "armRepoRoot": str(self.root), "calorDll": str(dll), "exemplar": str(exemplar)}))
        self.dll, self.exemplar = dll, exemplar

    def drive(self, *args, costs=None, invalid=None, billing=None, model=None, path=None, denied=None):
        config = self.root / "stub.json"
        config.write_text(json.dumps({"log": str(self.log), "costs": costs or {},
                                      "invalidAttempts": invalid or {}, "billing": billing or {},
                                      "denied": denied or []}))
        env = dict(os.environ, CALOR_P0_RUN_PAIR=str(self.stub), CALOR_P0_EPOCHS_DIR=str(self.epochs),
                   STUB_CONFIG=str(config), CALOR_P0_VERIFY_EXPECTED="1", CALOR_P0_VERIFY_GATE="1")
        env.pop("CLAUDE_MODEL", None)
        if model:
            env["CLAUDE_MODEL"] = model
        if path:
            env["PATH"] = path
        for key in ("OPENAI_API_KEY", "CODEX_API_KEY", "AZURE_OPENAI_API_KEY"):
            env.pop(key, None)
        return subprocess.run([sys.executable, str(DRIVER), "--arm-definitions", str(self.definitions),
                               *map(str, args)], capture_output=True, text=True, env=env, timeout=120)

    def calls(self):
        if not self.log.exists():
            return []
        return [json.loads(line) for line in self.log.read_text().splitlines()]

    def runs(self):
        return [c for c in self.calls() if "--canary-only" not in c["argv"]]

    @staticmethod
    def opt(call, name):
        argv = call["argv"]
        return argv[argv.index(name) + 1] if name in argv else None

    def token(self):
        path = self.root / "private" / "token"
        path.parent.mkdir(exist_ok=True)
        path.write_text("stub-token-not-a-credential\n")
        return path

    def live(self, *extra, **kw):
        kw.setdefault("model", MODEL)
        return self.drive("--epoch", "e", "--arms", "csharp calor csharp-alt", "--pairs", "W5A-001 W5B-001",
                          "--runs", "2", "--syntax", "0.30", "--confirm-live",
                          "--oauth-token-file", self.token(), *extra, **kw)

    def test_null_epoch_interleaves_and_writes_pins(self):
        run = self.drive("--epoch", "n", "--arms", "csharp calor csharp-alt", "--pairs", "W5A-001 W5B-001",
                         "--runs", "2", "--syntax", "0.30", "--null-agent", "--verify", "calor")
        self.assertEqual(run.returncode, 0, run.stderr + run.stdout)
        calls = self.calls()
        self.assertIn("--canary-only", calls[0]["argv"])
        self.assertEqual(self.opt(calls[0], "--arm-config"), "calor")
        order = [(self.opt(c, "--pair").rsplit("/", 1)[1][:7], self.opt(c, "--arm-label"),
                  self.opt(c, "--run-offset")) for c in self.runs()]
        expected = [(p, a, str(k)) for k in range(2) for p in ("W5A-001", "W5B-001")
                    for a in ("csharp", "calor", "csharp-alt")]
        self.assertEqual(order, expected)
        for call in self.runs():
            self.assertIn("--null-agent", call["argv"])
            self.assertIn("--no-invalid-retries", call["argv"])
            self.assertEqual(self.opt(call, "--syntax"), "0.30")
            definitions = str(self.definitions) if self.opt(call, "--arm-label") == "csharp-alt" else None
            self.assertEqual(self.opt(call, "--arm-definitions"), definitions)
            verify = self.opt(call, "--arm-label") == "calor"
            self.assertEqual(call["verify"], ["1", "1"] if verify else [None, None])
        self.assertEqual(calls[0]["verify"], ["1", "1"])
        pins = json.loads((self.epochs / "n/pins.json").read_text())
        for field in ("epochId", "mode", "startedAt", "modelPin", "agentVersion", "runsPerArm", "productCommit"):
            self.assertIn(field, pins)
        self.assertEqual((pins["epochId"], pins["mode"], pins["runsPerArm"], pins["modelPin"]),
                         ("n", "null-agent", 2, "default"))
        self.assertEqual([(a["key"], a["label"], a["verify"]) for a in pins["arms"]],
                         [("csharp", "csharp", False), ("calor", "calor", True), ("csharp-alt", "csharp-alt", False)])
        alt = pins["arms"][2]
        self.assertEqual(alt["projectSha256"], json.loads(subprocess.run(
            [sys.executable, str(BENCH / "arm-definitions.py"), "describe", "csharp-alt",
             "--definitions", str(FIXTURE)], capture_output=True, text=True).stdout)["projectSha256"])
        self.assertEqual(pins["arms"][1]["canary"]["armCanary"], "strict-ok")
        self.assertEqual(pins["seededFunctions"], {"W5A-001-report-audit": "FormatSummary",
                                                   "W5B-001-shipping-quote": "QuoteWithSurcharge"})
        collection = json.loads((self.epochs / "n/collection.json").read_text())
        self.assertEqual((collection["status"], collection["results"]), ("complete", 12))

    def test_definition_binding_is_passed_as_run_pair_options(self):
        run = self.drive("--epoch", "b", "--arms", "arm-a", "--pairs", "W5A-001", "--null-agent")
        self.assertEqual(run.returncode, 0, run.stderr)
        for call in self.calls():
            self.assertEqual(self.opt(call, "--arm-repo-root"), str(self.root))
            self.assertEqual(self.opt(call, "--calor-dll"), str(self.dll))
            self.assertEqual(self.opt(call, "--exemplar"), str(self.exemplar))
            self.assertEqual(self.opt(call, "--arm"), "calor")
            self.assertEqual(self.opt(call, "--arm-config"), "arm-a")
            self.assertEqual(self.opt(call, "--arm-label"), "calor-A")
            self.assertEqual(self.opt(call, "--arm-definitions"), str(self.definitions))
            self.assertNotIn("--syntax", call["argv"])
        self.assertEqual(len(self.runs()), 1)

    def test_no_run_starts_after_the_spend_ceiling(self):
        run = self.live("--spend-ceiling", "2.5", "--run-cost-limit", "4",
                        costs={"csharp": 1.0, "calor": 1.0, "csharp-alt": 1.0})
        self.assertEqual(run.returncode, 4, run.stderr + run.stdout)
        self.assertEqual(len(self.runs()), 3)
        collection = json.loads((self.epochs / "e/collection.json").read_text())
        self.assertEqual((collection["status"], collection["spentUsd"]), ("stopped-spend-ceiling", 3.0))

    def test_stops_after_a_run_above_the_per_run_limit(self):
        run = self.live("--spend-ceiling", "400", "--run-cost-limit", "4",
                        costs={"csharp": 0.25, "calor": 4.5, "csharp-alt": 0.25})
        self.assertEqual(run.returncode, 4, run.stderr)
        self.assertEqual([self.opt(c, "--arm-label") for c in self.runs()], ["csharp", "calor"])
        collection = json.loads((self.epochs / "e/collection.json").read_text())
        self.assertEqual(collection["status"], "stopped-run-cost-limit")
        self.assertEqual(json.loads((self.epochs / "e/pins.json").read_text())["mode"], "live")

    def test_live_run_is_refused_without_confirmation_limits_or_subscription_route(self):
        base = ("--epoch", "r", "--arms", "csharp", "--pairs", "W5A-001")
        limits = ("--spend-ceiling", "1", "--run-cost-limit", "1")
        token = ("--oauth-token-file", self.token())
        for extra, model in (((), MODEL), (limits, MODEL), (("--confirm-live",), MODEL),
                             (("--confirm-live", "--spend-ceiling", "1"), MODEL),
                             (("--confirm-live", *limits), MODEL),
                             (("--confirm-live", *limits, "--oauth-token-file", self.root / "absent"), MODEL),
                             (("--confirm-live", *limits, *token), None),
                             (("--confirm-live", *limits, *token), "claude-other")):
            run = self.drive(*base, *extra, costs={"csharp": 0.1}, model=model)
            self.assertEqual(run.returncode, 3, (extra, run.stderr))
        run = self.drive(*base, "--null-agent", *token)
        self.assertEqual(run.returncode, 2, run.stderr)
        self.assertEqual(self.calls(), [])
        self.assertFalse((self.epochs / "r").exists())

    def test_subscription_route_passes_the_token_and_checks_billing_after_every_run(self):
        run = self.live("--spend-ceiling", "400", "--run-cost-limit", "4",
                        costs={"csharp": 0.25, "calor": 0.25, "csharp-alt": 0.25})
        self.assertEqual(run.returncode, 0, run.stderr + run.stdout)
        token = str(self.root / "private" / "token")
        for call in self.calls():
            canary = "--canary-only" in call["argv"]
            self.assertEqual(self.opt(call, "--oauth-token-file"), None if canary else token)
        checks = sorted((self.epochs / "e").rglob("billing-check.json"))
        self.assertEqual(len(checks), 12)
        self.assertTrue(all(json.loads(c.read_text())["ok"] for c in checks))
        pins = json.loads((self.epochs / "e/pins.json").read_text())
        self.assertEqual(pins["billingRoute"], "subscription-oauth")
        self.assertEqual(pins["billingAdmission"]["method"], "oauth_token_fd")
        self.assertEqual(pins["agentVersion"], "2.1.326 (stub client)")

    def test_billing_failures_stop_the_collection_before_the_next_run(self):
        for billing, reason in (("overage", "paid-overage-enabled-or-in-use"),
                                ("api-key", "init-api-key-source-not-none"),
                                ("admission-refused", "exited 3")):
            shutil.rmtree(self.epochs, ignore_errors=True)
            self.log.unlink(missing_ok=True)
            run = self.live("--spend-ceiling", "400", "--run-cost-limit", "4",
                            costs={"csharp": 0.25, "calor": 0.25, "csharp-alt": 0.25},
                            billing={"calor": billing})
            self.assertEqual(run.returncode, 4, (billing, run.stderr))
            self.assertEqual([self.opt(c, "--arm-label") for c in self.runs()], ["csharp", "calor"], billing)
            collection = json.loads((self.epochs / "e/collection.json").read_text())
            self.assertEqual(collection["status"], "stopped-billing", billing)
            self.assertIn(reason, collection["reason"], billing)

    def test_a_cli_that_reports_no_cost_stops_on_a_run_count(self):
        stubs = self.root / "agent-bin"
        stubs.mkdir()
        (stubs / "codex").write_text("#!/bin/sh\n[ \"$1\" = --version ] && echo 'codex-cli 0.172.0' && exit 0\n"
                                     "echo 'Logged in using ChatGPT'\n")
        (stubs / "codex").chmod(0o755)
        path = str(stubs) + os.pathsep + os.environ["PATH"]
        base = ("--epoch", "c", "--arms", "csharp calor", "--pairs", "W5A-001 W5B-001", "--runs", "2",
                "--syntax", "0.30", "--agent", "codex")
        refused = self.drive(*base, "--confirm-live", path=path)
        self.assertEqual(refused.returncode, 3, refused.stderr)
        self.assertIn("--run-count-limit", refused.stderr)
        config = self.root / "codex-home"
        config.mkdir()
        run = self.drive(*base, "--confirm-live", "--run-count-limit", "3", "--agent-config-dir", config, path=path)
        self.assertEqual(run.returncode, 4, run.stderr + run.stdout)
        self.assertEqual(len(self.runs()), 3)
        self.assertTrue(all(self.opt(c, "--agent") == "codex" and "--oauth-token-file" not in c["argv"]
                            and self.opt(c, "--agent-config-dir") == str(config) for c in self.runs()))
        collection = json.loads((self.epochs / "c/collection.json").read_text())
        self.assertEqual((collection["status"], collection["unpricedAttempts"]), ("stopped-run-count", 3))
        pins = json.loads((self.epochs / "c/pins.json").read_text())
        self.assertEqual((pins["agent"], pins["agentVersion"], pins["runCountLimit"]),
                         ("codex", "codex-cli 0.172.0", 3))

    def test_pair_runs_extend_some_pairs_in_interleaved_rounds(self):
        run = self.drive("--epoch", "p", "--arms", "csharp calor", "--pairs", "W5A-001 W5B-001",
                         "--runs", "2", "--pair-runs", "W5B-001=4", "--null-agent")
        self.assertEqual(run.returncode, 0, run.stderr)
        order = [(self.opt(c, "--pair").rsplit("/", 1)[1][:7], self.opt(c, "--arm-label"),
                  self.opt(c, "--run-offset")) for c in self.runs()]
        expected = [(p, a, str(k)) for k in range(4) for p in ("W5A-001", "W5B-001")
                    for a in ("csharp", "calor") if k < 2 or p == "W5B-001"]
        self.assertEqual(order, expected)
        pins = json.loads((self.epochs / "p/pins.json").read_text())
        self.assertEqual(pins["pairRuns"], {"W5A-001-report-audit": 2, "W5B-001-shipping-quote": 4})
        self.assertIsNone(pins["billingRoute"])
        for bad in ("W5B-001=0", "W5B-001", "W5C-001=3", "=3"):
            run = self.drive("--epoch", "q", "--arms", "csharp", "--pairs", "W5A-001 W5B-001",
                             "--pair-runs", bad, "--null-agent")
            self.assertEqual(run.returncode, 2, (bad, run.stderr))
        run = self.drive("--epoch", "q", "--arms", "csharp", "--pairs", "W5A-001 W5B-001",
                         "--pair-runs", "W5A-001=2", "--pair-runs", "W5A-001=3", "--null-agent")
        self.assertEqual(run.returncode, 2, run.stderr)
        self.assertFalse((self.epochs / "q").exists())

    def test_pair_arms_run_a_subset_of_arms_on_named_pairs(self):
        run = self.drive("--epoch", "pa", "--arms", "csharp calor", "--pairs", "W5A-001 W5B-001",
                         "--runs", "2", "--pair-runs", "W5B-001=3", "--pair-arms", "W5B-001=calor",
                         "--null-agent")
        self.assertEqual(run.returncode, 0, run.stderr)
        order = [(self.opt(c, "--pair").rsplit("/", 1)[1][:7], self.opt(c, "--arm-label"),
                  self.opt(c, "--run-offset")) for c in self.runs()]
        expected = [(p, a, str(k)) for k in range(3) for p in ("W5A-001", "W5B-001")
                    for a in ("csharp", "calor")
                    if (k < 2 or p == "W5B-001") and (p == "W5A-001" or a == "calor")]
        self.assertEqual(order, expected)
        pins = json.loads((self.epochs / "pa/pins.json").read_text())
        self.assertEqual(pins["pairArms"], {"W5A-001-report-audit": ["csharp", "calor"],
                                            "W5B-001-shipping-quote": ["calor"]})
        for bad in (["W5B-001=rust"], ["W5B-001="], ["W5C-001=calor"], ["W5B-001=calor,calor"],
                    ["W5B-001=calor", "W5B-001=csharp"]):
            argv = ["--epoch", "pb", "--arms", "csharp calor", "--pairs", "W5A-001 W5B-001", "--null-agent"]
            for spec in bad:
                argv += ["--pair-arms", spec]
            run = self.drive(*argv)
            self.assertEqual(run.returncode, 2, (bad, run.stderr))
        self.assertFalse((self.epochs / "pb").exists())

    def test_heuristic_outside_read_mode_is_passed_and_pinned(self):
        run = self.drive("--epoch", "h", "--arms", "csharp", "--pairs", "W5A-001", "--null-agent",
                         "--heuristic-outside-read", "flag")
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertTrue(all(self.opt(c, "--heuristic-outside-read") == "flag" for c in self.runs()))
        self.assertEqual(json.loads((self.epochs / "h/pins.json").read_text())["heuristicOutsideRead"], "flag")
        run = self.drive("--epoch", "h2", "--arms", "csharp", "--pairs", "W5A-001", "--null-agent")
        self.assertTrue(all("--heuristic-outside-read" not in c["argv"] for c in self.runs()
                            if "/h2" in self.opt(c, "--out")))
        self.assertEqual(json.loads((self.epochs / "h2/pins.json").read_text())["heuristicOutsideRead"], "invalidate")

    def test_a_seatbelt_denial_stops_the_collection_without_a_retry(self):
        run = self.drive("--epoch", "d", "--arms", "csharp calor", "--pairs", "W5A-001 W5B-001", "--runs", "2",
                         "--null-agent", "--heuristic-outside-read", "flag", denied=["calor"])
        self.assertEqual(run.returncode, 4, run.stderr + run.stdout)
        self.assertEqual([self.opt(c, "--arm-label") for c in self.runs()], ["csharp", "calor"])
        collection = json.loads((self.epochs / "d/collection.json").read_text())
        self.assertEqual(collection["status"], "stopped-isolation")

    def test_prompt_preamble_is_passed_and_pinned(self):
        preamble = self.root / "preamble.md"
        preamble.write_text("probe first")
        run = self.drive("--epoch", "pp", "--arms", "csharp", "--pairs", "W5A-001", "--null-agent",
                         "--prompt-preamble", str(preamble))
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertTrue(all(self.opt(c, "--prompt-preamble") == str(preamble) for c in self.runs()))
        pins = json.loads((self.epochs / "pp/pins.json").read_text())
        self.assertEqual(pins["promptPreambleSha256"], hashlib.sha256(b"probe first").hexdigest())

    def test_two_consecutive_invalid_slots_stop_the_collection(self):
        run = self.drive("--epoch", "ci", "--arms", "csharp calor", "--pairs", "W5A-001 W5B-001", "--runs", "2",
                         "--null-agent", "--stop-consecutive-invalid", invalid={"calor": 99})
        self.assertEqual(run.returncode, 4, run.stderr + run.stdout)
        collection = json.loads((self.epochs / "ci/collection.json").read_text())
        self.assertEqual(collection["status"], "stopped-consecutive-invalid")
        # Slot 1 of calor (3 attempts), then slot 2 of calor (3 attempts) is the second invalid one.
        self.assertEqual([self.opt(c, "--arm-label") for c in self.runs()].count("calor"), 6)
        run = self.drive("--epoch", "ci2", "--arms", "csharp calor", "--pairs", "W5A-001 W5B-001", "--runs", "1",
                         "--null-agent", invalid={"calor": 99})
        self.assertEqual(json.loads((self.epochs / "ci2/collection.json").read_text())["status"], "complete")

    def test_stop_on_denial_applies_in_invalidate_mode(self):
        run = self.drive("--epoch", "sd", "--arms", "csharp calor", "--pairs", "W5A-001", "--null-agent",
                         "--stop-on-denial", denied=["csharp"])
        self.assertEqual(run.returncode, 4, run.stderr + run.stdout)
        self.assertEqual(json.loads((self.epochs / "sd/collection.json").read_text())["status"], "stopped-isolation")

    def test_pair_root_selects_neutral_oracle_tasks_and_rust_is_builtin(self):
        run = self.drive("--epoch", "pr", "--arms", "csharp rust", "--pair-root", "tasks/neutral-oracle",
                         "--pairs", "OR-001 OR-002", "--null-agent")
        self.assertEqual(run.returncode, 0, run.stderr)
        pairs = sorted({self.opt(c, "--pair").rsplit("/", 2)[-2] + "/" + self.opt(c, "--pair").rsplit("/", 1)[1]
                        for c in self.runs()})
        self.assertEqual(pairs, ["neutral-oracle/OR-001-csv-row", "neutral-oracle/OR-002-kv-journal"])
        self.assertIn("rust", [self.opt(c, "--arm") for c in self.runs()])
        pins = json.loads((self.epochs / "pr/pins.json").read_text())
        self.assertEqual(pins["pairRoot"], "tasks/neutral-oracle")
        self.assertEqual(self.drive("--epoch", "pr2", "--arms", "csharp", "--pair-root", "nowhere",
                                    "--null-agent").returncode, 2)

    def test_voided_attempts_count_against_the_ceiling(self):
        run = self.drive("--epoch", "v", "--arms", "csharp", "--pairs", "W5A-001", "--confirm-live",
                         "--spend-ceiling", "10", "--run-cost-limit", "4",
                         "--oauth-token-file", self.token(), model=MODEL,
                         costs={"csharp": 1.0}, invalid={"csharp": 2})
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(len(self.runs()), 3)
        epoch = self.epochs / "v"
        self.assertEqual(len(list((epoch / "void").iterdir())), 2)
        self.assertFalse(json.loads((epoch / "W5A-001-report-audit/csharp/run-1/result.json").read_text())["invalid"])
        self.assertEqual(json.loads((epoch / "collection.json").read_text())["spentUsd"], 3.0)

    def test_unknown_arm_and_bad_verify_are_refused_before_the_epoch_exists(self):
        for arms, extra, code in (("csharp nope", (), 3), ("csharp", ("--verify", "csharp"), 2),
                                  ("csharp csharp", (), 2)):
            run = self.drive("--epoch", "u", "--arms", arms, "--pairs", "W5A-001", "--null-agent", *extra)
            self.assertEqual(run.returncode, code, run.stderr)
            self.assertFalse((self.epochs / "u").exists())


if __name__ == "__main__":
    unittest.main()
