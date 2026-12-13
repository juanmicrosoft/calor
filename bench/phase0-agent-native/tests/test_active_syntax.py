#!/usr/bin/env python3
"""Opt-in 0.30 harness inputs and the declarative arm list — #1766 part A.

Product-free pins (no calor.dll, dotnet build or agent):

  * `harness-capture.py active-syntax` admits exactly the 25 mirrored pairs,
    takes the Calor starter/reference from the active-syntax mirror, gives both
    arms the same specification, and refuses every other input       (steps 1, 3)
  * run-pair.sh / check-probe-pair.sh refuse malformed or inadmissible
    `--syntax` before any product step or output directory           (step 1)
  * check-probe's calor workspace substitutes every template placeholder and
    reads the CLI's `<file>:<line>:<col> <code>` error format         (step 4)
  * run-epoch.sh `--arm-list` runs entries interleaved per pair and run, names
    every entry in pins.json, stages the pins until the last run, rolls up by
    label, and refuses invalid lists; without a list nothing changes  (step 1)

Run:  python3 -m unittest discover -s bench/phase0-agent-native/tests
"""

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
BENCH = os.path.dirname(HERE)
REPO = os.path.dirname(os.path.dirname(BENCH))
HELPER = os.path.join(BENCH, "harness-capture.py")
RUN_PAIR = os.path.join(BENCH, "run-pair.sh")
RUN_EPOCH = os.path.join(BENCH, "run-epoch.sh")
CHECK_PROBE = os.path.join(BENCH, "check-probe-pair.sh")
PAIRS = os.path.join(BENCH, "pairs")
MIRROR = os.path.join(REPO, "tests", "TestData", "ActiveSyntax",
                      "bench", "phase0-agent-native", "pairs")
INPUTS = os.path.join(BENCH, "active-syntax", "pairs")
CANARY = os.path.join(BENCH, "templates", "calor-arm", "active-syntax-canary.calr.txt")
TEMPLATE = os.path.join(BENCH, "templates", "calor-arm", "CalorArm.csproj.template")
N1_001 = os.path.join(PAIRS, "N1-001-string-utils")
W5A_003 = os.path.join(PAIRS, "W5A-003-config-echo")

MIRRORED = ["N1-001", "N1-002", "N1-003", "N1-005", "W1-001", "W1-002", "W1-003",
            "W2-001", "W2-002", "W2-003", "W2-004", "W2-005", "W3-001", "W3-002",
            "W3-003", "W3-004", "W5A-001", "W5A-002", "W5A-003", "W5B-001",
            "W5B-002", "W5B-003", "W5C-001", "W5C-002", "W5C-003"]


def sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def resolve(pair_dir, key, arm, syntax="0.30", repo_root=None):
    cmd = ["python3", HELPER, "active-syntax", pair_dir, key, arm, syntax]
    if repo_root:
        cmd += ["--repo-root", repo_root]
    return subprocess.run(cmd, capture_output=True, text=True)


def pair_dirs():
    return sorted(os.path.join(PAIRS, d) for d in os.listdir(PAIRS)
                  if os.path.isfile(os.path.join(PAIRS, d, "pair.json")))


class ActiveSyntaxResolverTests(unittest.TestCase):
    def test_exactly_the_25_ordinary_pairs_are_mirrored(self):
        mirrored = [os.path.basename(d) for d in pair_dirs()
                    if os.path.isdir(os.path.join(MIRROR, os.path.basename(d)))]
        self.assertEqual(sorted("-".join(m.split("-")[:2]) for m in mirrored), sorted(MIRRORED))

    def test_mirrored_pairs_resolve_for_both_arms_with_one_spec(self):
        canary_sha = sha256(CANARY)
        for pair_dir in pair_dirs():
            name = os.path.basename(pair_dir)
            if not os.path.isdir(os.path.join(MIRROR, name)):
                continue
            with self.subTest(pair=name):
                calor = resolve(pair_dir, "calor", "calor")
                csharp = resolve(pair_dir, "csharp", "csharp")
                self.assertEqual(calor.returncode, 0, calor.stderr)
                self.assertEqual(csharp.returncode, 0, csharp.stderr)
                c, s = json.loads(calor.stdout), json.loads(csharp.stdout)
                mirror = os.path.join(MIRROR, name)
                self.assertEqual(os.path.realpath(c["starter"]),
                                 os.path.realpath(os.path.join(mirror, "calor")))
                self.assertEqual(os.path.realpath(os.path.join(pair_dir, c["reference"])),
                                 os.path.realpath(os.path.join(mirror, "reference", "calor")))
                self.assertEqual(c["root"], os.path.relpath(mirror, REPO))
                # The mirror is a syntax translation: the same .calr files as the pair.
                for sub in ("calor", os.path.join("reference", "calor")):
                    self.assertEqual(
                        sorted(f for f in os.listdir(os.path.join(pair_dir, sub)) if f.endswith(".calr")),
                        sorted(f for f in os.listdir(os.path.join(mirror, sub)) if f.endswith(".calr")))
                self.assertEqual(set(c["starterSha256"]),
                                 {f for f in os.listdir(os.path.join(mirror, "calor"))})
                self.assertEqual((c["canary"], c["canarySha256"]), (CANARY, canary_sha))
                self.assertEqual(os.path.realpath(s["starter"]),
                                 os.path.realpath(os.path.join(pair_dir, "csharp")))
                self.assertIsNone(s["reference"])
                reference = Path(pair_dir, "reference", "csharp")
                self.assertEqual(s["referenceSha256"], {
                    p.relative_to(reference).as_posix(): sha256(p) for p in reference.rglob("*.cs")
                })
                self.assertIsNone(s["canary"])
                self.assertEqual((c["spec"], c["specSha256"]), (s["spec"], s["specSha256"]))
                self.assertEqual(c["specSource"], "active-syntax" if name == "W5A-003-config-echo" else "pair")
                self.assertIsNone(c["testShim"])
                self.assertIsNone(c["smokeShim"])

    def test_native_pairs_read_their_own_calor_inputs(self):
        # #1789 step 9: converted-module pairs have no retired-syntax original and
        # no mirror entry; arms.calor.activeSyntaxSource "pair" selects the pair's
        # own calor/ and reference/calor/.
        native = [d for d in pair_dirs() if json.loads(Path(d, "pair.json").read_text(encoding="utf-8"))
                  ["arms"].get("calor", {}).get("activeSyntaxSource") == "pair"]
        self.assertEqual([os.path.basename(d) for d in native],
                         ["N1-006-legacy-message-keys", "N1-007-message-overrides"])
        for pair_dir in native:
            with self.subTest(pair=os.path.basename(pair_dir)):
                self.assertFalse(os.path.exists(os.path.join(MIRROR, os.path.basename(pair_dir))))
                r = resolve(pair_dir, "calor", "calor")
                self.assertEqual(r.returncode, 0, r.stderr)
                c = json.loads(r.stdout)
                self.assertEqual(os.path.realpath(c["starter"]), os.path.realpath(os.path.join(pair_dir, "calor")))
                self.assertEqual(c["reference"], os.path.join("reference", "calor"))
                self.assertEqual(c["root"], os.path.relpath(pair_dir, REPO))
                self.assertEqual(c["specSource"], "pair")
        with tempfile.TemporaryDirectory() as tmp:
            pair = os.path.join(tmp, os.path.basename(native[0]))
            shutil.copytree(native[0], pair)
            path = Path(pair, "pair.json")
            manifest = json.loads(path.read_text(encoding="utf-8"))
            manifest["arms"]["calor"]["activeSyntaxSource"] = "mirror"
            path.write_text(json.dumps(manifest), encoding="utf-8")
            r = resolve(pair, "calor", "calor")
            self.assertEqual(r.returncode, 3)
            self.assertIn("activeSyntaxSource accepts only", r.stderr)
            # A mirrored pair cannot also claim its own inputs.
            mirrored = os.path.join(tmp, "N1-001-string-utils")
            shutil.copytree(N1_001, mirrored)
            path = Path(mirrored, "pair.json")
            manifest = json.loads(path.read_text(encoding="utf-8"))
            manifest["arms"]["calor"]["activeSyntaxSource"] = "pair"
            path.write_text(json.dumps(manifest), encoding="utf-8")
            r = resolve(mirrored, "calor", "calor")
            self.assertEqual(r.returncode, 3)
            self.assertIn("has a tests/TestData/ActiveSyntax", r.stderr)

    def test_w5a003_spec_copy_changes_only_the_retired_effect_row(self):
        original = Path(W5A_003, "spec.md").read_text(encoding="utf-8").splitlines()
        copy = Path(INPUTS, "W5A-003-config-echo", "spec.md").read_text(encoding="utf-8").splitlines()
        changed = [(i + 1, a, b) for i, (a, b) in enumerate(zip(original, copy)) if a != b]
        self.assertEqual(len(original), len(copy))
        self.assertEqual(len(changed), 1)
        line, old, new = changed[0]
        self.assertEqual(line, 14)
        self.assertIn("§E{fs:r}", old)
        self.assertEqual(old.replace("§E{fs:r}", "! fs:r"), new)
        # W5A-003 is the only spec quoting retired syntax; every other pair keeps its own spec.
        self.assertEqual(sorted(os.listdir(INPUTS)), ["W5A-003-config-echo"])
        self.assertEqual(os.listdir(os.path.join(INPUTS, "W5A-003-config-echo")), ["spec.md"])

    def test_canary_is_native_syntax_with_an_unknown_callback(self):
        text = Path(CANARY).read_text(encoding="utf-8")
        self.assertNotIn("§", text)
        self.assertIn("! unknown", text)
        self.assertRegex(text, r"(?m)^\s+!\s*$")

    def test_refusals(self):
        w001 = [d for d in pair_dirs() if os.path.basename(d).startswith("W-001")][0]
        cases = {
            "syntax 0.31": (N1_001, "calor", "calor", "0.31"),
            "key differs from arm": (N1_001, "calor-strict", "calor", "0.30"),
            "unknown arm": (N1_001, "fsharp", "fsharp", "0.30"),
            "registered PP-W pair": (w001, "calor", "calor", "0.30"),
        }
        for label, (pair, key, arm, syntax) in cases.items():
            with self.subTest(case=label):
                r = resolve(pair, key, arm, syntax)
                self.assertEqual(r.returncode, 3, r.stdout + r.stderr)
                self.assertEqual(r.stdout, "")
        with tempfile.TemporaryDirectory() as tmp:
            renamed = os.path.join(tmp, "renamed")
            shutil.copytree(N1_001, renamed)
            r = resolve(renamed, "calor", "calor")
            self.assertEqual(r.returncode, 3)
            self.assertIn("directory name to equal its id", r.stderr)
            r = resolve(N1_001, "calor", "calor", repo_root=tmp)
            self.assertEqual(r.returncode, 3)
            self.assertIn("no 0.30 mirror", r.stderr)


class SyntheticRepoRootTests(unittest.TestCase):
    """Overrides and admission against a synthetic --repo-root."""

    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="p1766-as-")
        self.root = os.path.join(self.tmp, "repo")
        name = "N1-001-string-utils"
        self.pair = os.path.join(self.tmp, "pairs", name)
        shutil.copytree(N1_001, self.pair)
        self.mirror = os.path.join(self.root, "tests", "TestData", "ActiveSyntax",
                                   "bench", "phase0-agent-native", "pairs", name)
        for sub in ("calor", os.path.join("reference", "calor")):
            os.makedirs(os.path.join(self.mirror, sub))
            Path(self.mirror, sub, "Main.calr").write_text("module M\n", encoding="utf-8")
        canary = os.path.join(self.root, os.path.relpath(CANARY, REPO))
        os.makedirs(os.path.dirname(canary))
        Path(canary).write_text("canary\n", encoding="utf-8")
        self.inputs = os.path.join(self.root, "bench", "phase0-agent-native",
                                   "active-syntax", "pairs", name)

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def edit_pair(self, edit):
        path = Path(self.pair, "pair.json")
        pair = json.loads(path.read_text(encoding="utf-8"))
        edit(pair)
        path.write_text(json.dumps(pair), encoding="utf-8")

    def test_spec_and_calor_shims_override_only_when_present(self):
        r = resolve(self.pair, "calor", "calor", repo_root=self.root)
        self.assertEqual(r.returncode, 0, r.stderr)
        out = json.loads(r.stdout)
        self.assertEqual(out["specSource"], "pair")
        self.assertEqual(out["starterSha256"], {"Main.calr": hashlib.sha256(b"module M\n").hexdigest()})
        self.assertEqual(out["canarySha256"], hashlib.sha256(b"canary\n").hexdigest())
        os.makedirs(os.path.join(self.inputs, "tests", "shims"))
        os.makedirs(os.path.join(self.inputs, "smoke", "shims"))
        Path(self.inputs, "spec.md").write_text("spec 0.30\n", encoding="utf-8")
        Path(self.inputs, "tests", "shims", "TestShim.calor.cs").write_text("//t\n", encoding="utf-8")
        Path(self.inputs, "smoke", "shims", "SmokeShim.calor.cs").write_text("//s\n", encoding="utf-8")
        calor = json.loads(resolve(self.pair, "calor", "calor", repo_root=self.root).stdout)
        csharp = json.loads(resolve(self.pair, "csharp", "csharp", repo_root=self.root).stdout)
        for out in (calor, csharp):
            self.assertEqual(out["spec"], os.path.join(os.path.realpath(self.inputs), "spec.md"))
            self.assertEqual(out["specSource"], "active-syntax")
        self.assertTrue(calor["testShim"].endswith("tests/shims/TestShim.calor.cs"))
        self.assertTrue(calor["smokeShim"].endswith("smoke/shims/SmokeShim.calor.cs"))
        self.assertIsNone(csharp["testShim"])
        self.assertIsNone(csharp["smokeShim"])

    def test_inadmissible_pair_entries_and_inputs_are_refused(self):
        cases = {
            "frozen key": (lambda p: p.update({"frozenInputs": {"x": 1}}), "registered/frozen"),
            "seeded pair": (lambda p: p.update({"seeded": True}), "registered/frozen"),
            "control arm": (lambda p: p["arms"]["calor"].update({"controlArmKind": "pre-rows"}),
                            "control or fixture override"),
            "fixture override": (lambda p: p["arms"]["calor"].update({"fixture": "other"}),
                                 "control or fixture override"),
            "permissive config": (lambda p: p["arms"]["calor"].update({"config": {"permissiveEffects": True}}),
                                  "strict calor arm config"),
            "missing arm entry": (lambda p: p["arms"].pop("calor"), "no arms.calor entry"),
        }
        original = Path(self.pair, "pair.json").read_text(encoding="utf-8")
        for label, (edit, message) in cases.items():
            with self.subTest(case=label):
                Path(self.pair, "pair.json").write_text(original, encoding="utf-8")
                self.edit_pair(edit)
                r = resolve(self.pair, "calor", "calor", repo_root=self.root)
                self.assertEqual(r.returncode, 3, r.stdout)
                self.assertIn(message, r.stderr)
                self.assertEqual(r.stdout, "")
        Path(self.pair, "pair.json").write_text(original, encoding="utf-8")
        os.symlink(os.path.join(self.mirror, "calor", "Main.calr"),
                   os.path.join(self.mirror, "calor", "Link.calr"))
        r = resolve(self.pair, "calor", "calor", repo_root=self.root)
        self.assertEqual(r.returncode, 3)
        self.assertIn("must not contain links", r.stderr)
        os.remove(os.path.join(self.mirror, "calor", "Link.calr"))
        os.remove(os.path.join(self.mirror, "reference", "calor", "Main.calr"))
        r = resolve(self.pair, "calor", "calor", repo_root=self.root)
        self.assertEqual(r.returncode, 3)
        self.assertIn("is empty", r.stderr)


class SyntaxArgumentRefusalTests(unittest.TestCase):
    """Refused before any product step: no calor.dll, build or output dir is needed."""

    def run_script(self, script, *args):
        return subprocess.run(["bash", script, *args], capture_output=True, text=True,
                              stdin=subprocess.DEVNULL, timeout=120)

    def test_run_pair_refusals(self):
        with tempfile.TemporaryDirectory() as tmp:
            canary = os.path.join(tmp, "c.calr")
            Path(canary).write_text("x\n", encoding="utf-8")
            renamed = os.path.join(tmp, "renamed")
            shutil.copytree(N1_001, renamed)
            w001 = [d for d in pair_dirs() if os.path.basename(d).startswith("W-001")][0]
            out = os.path.join(tmp, "out")
            cases = [
                (["--pair", N1_001, "--arm", "calor", "--syntax", "0.30", "--syntax", "0.30"], 2, "duplicate --syntax"),
                (["--pair", N1_001, "--arm", "calor", "--syntax"], 2, "Missing or duplicate --syntax"),
                (["--pair", N1_001, "--arm", "calor", "--syntax", "0.31"], 2, "accepts only 0.30"),
                (["--pair", N1_001, "--arm", "calor", "--syntax", "0.30", "--arm-canary", canary,
                  "--arm-canary-sha256", sha256(canary), "--null-agent", "--out", out], 2, "selects its own canary"),
                (["--pair", w001, "--arm", "calor", "--arm-config", "calor-strict", "--syntax", "0.30",
                  "--null-agent", "--out", out], 2, "ordinary arm"),
                (["--pair", renamed, "--arm", "calor", "--syntax", "0.30", "--null-agent", "--out", out], 3,
                 "inputs were refused"),
                (["--pair", w001, "--arm", "calor", "--syntax", "0.30", "--null-agent", "--out", out], 3,
                 "registered/frozen"),
            ]
            for args, rc, message in cases:
                with self.subTest(args=args[2:]):
                    r = self.run_script(RUN_PAIR, *args)
                    self.assertEqual(r.returncode, rc, r.stderr)
                    self.assertIn(message, r.stderr)
                    self.assertFalse(os.path.exists(out))

    def test_check_probe_refusals(self):
        w5 = os.path.join(PAIRS, "W5A-001-report-audit")
        with tempfile.TemporaryDirectory() as tmp:
            renamed = os.path.join(tmp, "renamed")
            shutil.copytree(w5, renamed)
            cases = [
                ([], 2, "Usage:"),
                (["--syntax"], 2, "Missing or duplicate --syntax"),
                (["--syntax", "0.31", w5], 2, "accepts only 0.30"),
                (["--syntax", "0.30", "--syntax", "0.30", w5], 2, "duplicate --syntax"),
                (["--bogus", w5], 2, "Unknown option"),
                (["--syntax", "0.30", w5, renamed], 3, "inputs were refused for " + renamed),
            ]
            for args, rc, message in cases:
                with self.subTest(args=args):
                    r = self.run_script(CHECK_PROBE, *args)
                    self.assertEqual(r.returncode, rc, r.stdout + r.stderr)
                    self.assertIn(message, r.stderr)
                    self.assertNotIn("──", r.stdout)


class CheckProbeHarnessTests(unittest.TestCase):
    def test_calor_workspace_substitutes_every_template_placeholder(self):
        placeholders = set(re.findall(r"__[A-Z_]+__", Path(TEMPLATE).read_text(encoding="utf-8")))
        body = re.search(r"(?ms)^make_ws\(\) \{.*?^\}", Path(CHECK_PROBE).read_text(encoding="utf-8")).group(0)
        self.assertTrue(placeholders)
        for placeholder in sorted(placeholders):
            self.assertIn("s|%s|" % placeholder, body)

    def test_cli_error_detection_reads_the_current_and_historical_formats(self):
        func = re.search(r"(?ms)^has_cli_error\(\) \{.*?^\}", Path(CHECK_PROBE).read_text(encoding="utf-8")).group(0)
        logs = {
            "/w/src/Main.calr:4:5 Calor0410 Effect 'unknown' is not declared": True,
            "Main.calr(4,5): error Calor0410: Effect 'unknown' is not declared": True,
            "Calor0410 warning: Effect 'unknown' is not declared": False,
            "/w/src/Main.calr:4:5 Calor0411 Unknown external call": False,
            "Compilation successful: 1 compiled, 0 cached": False,
        }
        with tempfile.TemporaryDirectory() as tmp:
            for text, expected in logs.items():
                with self.subTest(log=text):
                    log = os.path.join(tmp, "log")
                    Path(log).write_text(text + "\n", encoding="utf-8")
                    r = subprocess.run(["bash", "-c", func + '\nhas_cli_error Calor0410 "$1"', "x", log])
                    self.assertEqual(r.returncode == 0, expected)


STUB = r"""#!/usr/bin/env bash
set -euo pipefail
printf '%s\0' "$@" >> "$STUB_LOG"; printf '\n' >> "$STUB_LOG"
pair=""; arm=""; out=""; off=0
while [[ $# -gt 0 ]]; do
    case "$1" in
        --pair) pair="$2"; shift 2 ;; --arm) arm="$2"; shift 2 ;;
        --out) out="$2"; shift 2 ;; --run-offset) off="$2"; shift 2 ;;
        --null-agent|--initialized-workspace|--no-invalid-retries) shift ;;
        *) shift 2 ;;
    esac
done
# The epoch must not look pinned while a run is in flight (initialized-mode guard).
epoch="$out"; pinned=0
while [[ "$epoch" != "/" ]]; do
    [[ -e "$epoch/pins.json" ]] && pinned=1
    epoch="$(dirname "$epoch")"
done
echo "$pinned" >> "$STUB_PINNED"
id="$(jq -r .id "$pair/pair.json")"; run=$((off + 1)); d="$out/$id/$arm/run-$run"; mkdir -p "$d"
success=true; [[ "${STUB_FAIL_LABEL:-}" != "" && "$out" == *"/arms/$STUB_FAIL_LABEL/"* ]] && success=false
jq -n --arg p "$id" --arg a "$arm" --argjson r "$run" --argjson s "$success" \
    '{pair:$p, arm:$a, run:$r, taskSuccess:$s, invalid:false, escapedBugs:0, iterationsToGreen:0, censored:false}' \
    | tee "$d/result.json"
if [[ -n "${STUB_COST_SEQUENCE:-}" ]]; then
    jq --argjson run "$off" '.[$run]' "$STUB_COST_SEQUENCE" > "$d/agent.json"
elif [[ -n "${STUB_COST_JSON:-}" ]]; then
    printf '%s\n' "$STUB_COST_JSON" > "$d/agent.json"
fi
if [[ -n "${STUB_BILLING_EVENTS:-}" ]]; then
    jq -c '.[]' "$STUB_BILLING_EVENTS" > "$d/transcript.jsonl"
    printf '%s\n' "$STUB_ADMISSION_JSON" > "$d/client-admission.json"
fi
exit "${STUB_RUN_EXIT:-0}"
"""


class RunEpochArmListTests(unittest.TestCase):
    # Machine labels of the registered Stage-1 arms (displayed as A, B′, B and C#).
    STAGE1 = [{"label": "A", "arm": "calor"}, {"label": "B-prime", "arm": "calor"},
              {"label": "B", "arm": "calor"}, {"label": "csharp", "arm": "csharp"}]
    # The registered Stage-1 pairs (registrations/eval-0.30.json design.pairs).
    REGISTERED_PAIRS = "N1-003 W3-003 W1-002 W2-003 W2-004"
    STAGE1_PAIR_MESSAGE = "--stage1-cost-guards requires --pairs to select exactly N1-003-csv-row"

    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="p1766-epoch-")
        self.stub = os.path.join(self.tmp, "stub.sh")
        Path(self.stub).write_text(STUB, encoding="utf-8")
        os.chmod(self.stub, 0o755)
        self.log = os.path.join(self.tmp, "log")
        self.pinned = os.path.join(self.tmp, "pinned")
        self.epochs = os.path.join(self.tmp, "epochs")
        self.exemplar = os.path.join(self.tmp, "primer.md")
        Path(self.exemplar).write_text("primer\n", encoding="utf-8")
        self.client_bin = Path(self.tmp, "client-bin")
        self.client_bin.mkdir()
        client = self.client_bin / "claude"
        client.write_text('#!/bin/sh\n[ "$1" = --version ] || exit 99\necho local-version-stub\n')
        client.chmod(0o755)
        dotnet = self.client_bin / "dotnet"
        dotnet.write_text('#!/bin/sh\n[ "$1" = --version ] || exit 99\necho 10.0.987\n')
        dotnet.chmod(0o755)

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def run_epoch(self, *args, env_extra=None):
        env = dict(os.environ, CALOR_P0_RUN_PAIR=self.stub, CALOR_P0_EPOCHS_DIR=self.epochs,
                   STUB_LOG=self.log, STUB_PINNED=self.pinned,
                   PATH=str(self.client_bin) + os.pathsep + os.environ["PATH"])
        env.update(env_extra or {})
        return subprocess.run(["bash", RUN_EPOCH, *args], capture_output=True, text=True,
                              env=env, stdin=subprocess.DEVNULL, timeout=300)

    def invocations(self):
        if not os.path.exists(self.log):
            return []
        calls = []
        for line in Path(self.log).read_text(encoding="utf-8").splitlines():
            calls.append([a for a in line.split("\0") if a])
        return calls

    def write_list(self, entries):
        path = os.path.join(self.tmp, "arms.json")
        Path(path).write_text(json.dumps(entries), encoding="utf-8")
        return path

    def test_three_entries_run_interleaved_with_every_entry_pinned(self):
        entries = [
            {"label": "A", "arm": "calor", "armLabel": "calor-A", "exemplar": self.exemplar},
            {"label": "B", "arm": "calor", "syntax": "0.30", "initializedWorkspace": True},
            {"label": "csharp-030", "arm": "csharp", "syntax": "0.30"},
        ]
        r = self.run_epoch("--epoch", "e1", "--arm-list", self.write_list(entries), "--runs", "2",
                           "--null-agent", "--pairs", "N1-001 W5A-003")
        self.assertEqual(r.returncode, 0, r.stderr)
        out = os.path.join(self.epochs, "e1")
        calls = self.invocations()
        order = [(os.path.basename(c[c.index("--pair") + 1]), c[c.index("--out") + 1].split("/arms/")[1])
                 for c in calls]
        expected = []
        for pair in ("N1-001-string-utils", "W5A-003-config-echo"):
            for k in (1, 2):
                for label in ("A", "B", "csharp-030"):
                    expected.append((pair, "%s/%s/run-%d" % (label, pair, k)))
        self.assertEqual(order, expected)
        for call in calls:
            self.assertEqual(call[call.index("--runs") + 1], "1")
            run = int(call[call.index("--out") + 1].rsplit("run-", 1)[1])
            self.assertEqual(call[call.index("--run-offset") + 1], str(run - 1))
            self.assertIn("--null-agent", call)
            label = call[call.index("--out") + 1].split("/arms/")[1].split("/")[0]
            tail = call[call.index("--edit-mechanism") + 2:call.index("--null-agent")]
            self.assertEqual(tail, {
                "A": ["--arm-label", "calor-A", "--exemplar", self.exemplar],
                "B": ["--syntax", "0.30", "--initialized-workspace"],
                "csharp-030": ["--syntax", "0.30"],
            }[label])
            self.assertEqual(call[call.index("--arm") + 1], entries[["A", "B", "csharp-030"].index(label)]["arm"])
        self.assertEqual(set(Path(self.pinned).read_text().split()), {"0"})
        self.assertFalse(os.path.exists(os.path.join(out, "pins.pending.json")))
        pins = json.loads(Path(out, "pins.json").read_text(encoding="utf-8"))
        self.assertEqual(pins["sdkVersion"], "10.0.987")
        self.assertEqual([e["label"] for e in pins["armList"]], ["A", "B", "csharp-030"])
        self.assertEqual(pins["armList"][0]["exemplarSha256"], sha256(self.exemplar))
        self.assertEqual(pins["armList"][1], entries[1])
        self.assertEqual(pins["mode"], "--null-agent")
        self.assertEqual(pins["runPairOverride"], self.stub)
        self.assertNotIn("syntax", pins)
        rollup = json.loads(Path(out, "rollup.json").read_text(encoding="utf-8"))
        self.assertEqual([(g["label"], g["arm"], g["runs"], g["successRate"]) for g in rollup],
                         [("A", "calor", 4, 1), ("B", "calor", 4, 1), ("csharp-030", "csharp", 4, 1)])

    def test_rollup_reports_each_label_separately(self):
        entries = [{"label": "ok", "arm": "calor"}, {"label": "bad", "arm": "calor"}]
        r = self.run_epoch("--epoch", "e2", "--arm-list", self.write_list(entries), "--null-agent",
                           "--pairs", "N1-001", env_extra={"STUB_FAIL_LABEL": "bad"})
        self.assertEqual(r.returncode, 0, r.stderr)
        rollup = json.loads(Path(self.epochs, "e2", "rollup.json").read_text(encoding="utf-8"))
        self.assertEqual({g["label"]: g["successRate"] for g in rollup}, {"ok": 1, "bad": 0})

    def test_dedicated_config_is_forwarded_per_entry_without_reading_its_contents(self):
        config = Path(self.tmp, "dedicated config")
        config.mkdir()
        (config / "local-fixture.txt").write_text("synthetic-content-must-not-be-archived")
        entries = [{"label": "configured", "arm": "calor", "agentConfigDir": str(config)},
                   {"label": "default", "arm": "csharp"}]
        result = self.run_epoch("--epoch", "config", "--arm-list", self.write_list(entries),
                                "--null-agent", "--pairs", "N1-001")
        self.assertEqual(result.returncode, 0, result.stderr)
        configured, default = self.invocations()
        self.assertEqual(configured[configured.index("--agent-config-dir") + 1], str(config))
        self.assertNotIn("--agent-config-dir", default)
        pins = Path(self.epochs, "config/pins.json").read_text()
        self.assertEqual(json.loads(pins)["armList"], entries)
        self.assertNotIn("synthetic-content-must-not-be-archived", pins)

    def test_cost_projection_stops_after_two_complete_rounds_before_any_third_run(self):
        result = self.run_epoch("--epoch", "projection", "--arm-list", self.write_list(self.STAGE1),
                                "--runs", "100", "--pairs", self.REGISTERED_PAIRS,
                                "--stage1-cost-guards", "--null-agent",
                                env_extra={"STUB_COST_JSON": '{"total_cost_usd":3}'})
        self.assertEqual(result.returncode, 4, result.stderr)
        self.assertIn("two-run-projection-exceeds-800", result.stderr)
        calls = self.invocations()
        self.assertEqual(len(calls), 40)
        self.assertEqual([call[call.index("--run-offset") + 1] for call in calls],
                         ["0"] * 20 + ["1"] * 20)
        for call in calls:
            self.assertIn("--no-invalid-retries", call)
        state = json.loads(Path(self.epochs, "projection/cost-guard.json").read_text())
        self.assertEqual(state["estimatedTotalUsd"], "120")
        self.assertEqual(state["projectionUsd"], "6000")
        self.assertFalse(Path(self.epochs, "projection/pins.json").exists())
        self.assertFalse(Path(self.epochs, "projection/rollup.json").exists())

    def test_cost_data_or_single_run_limit_stop_before_the_next_invocation(self):
        entries = self.STAGE1
        for epoch, report, reason in (
                ("missing", "", "missing-or-invalid-cost-data"),
                ("invalid", '{"total_cost_usd":false}', "missing-or-invalid-cost-data"),
                ("expensive", '{"total_cost_usd":20.01}', "single-run-estimate-exceeds-20")):
            with self.subTest(epoch=epoch):
                before = len(self.invocations())
                result = self.run_epoch("--epoch", epoch, "--arm-list", self.write_list(entries),
                                        "--runs", "10", "--pairs", self.REGISTERED_PAIRS,
                                        "--stage1-cost-guards", "--null-agent",
                                        env_extra={"STUB_COST_JSON": report})
                self.assertEqual(result.returncode, 4, result.stderr)
                self.assertIn(reason, result.stderr)
                self.assertEqual(len(self.invocations()), before + 1)

    def test_cost_90_percent_stop_keeps_pending_pins_and_never_runs_the_next_slot(self):
        reports = Path(self.tmp, "synthetic-estimates.json")
        # The stub reads one estimate per round (run offset), shared by all 20 cells.
        reports.write_text(json.dumps([{"total_cost_usd": cost} for cost in [0, 0, 20, 20]]))
        result = self.run_epoch("--epoch", "ninety", "--arm-list", self.write_list(self.STAGE1),
                                "--runs", "4", "--pairs", self.REGISTERED_PAIRS, "--stage1-cost-guards",
                                "--null-agent", env_extra={"STUB_COST_SEQUENCE": str(reports)})
        self.assertEqual(result.returncode, 4, result.stderr)
        self.assertIn("estimated-total-reached-90-percent", result.stderr)
        # Forty zero-cost slots in the first two rounds, then 36 slots of $20 reach
        # $720 with four of the 80 slots left.
        self.assertEqual(len(self.invocations()), 76)
        state = json.loads(Path(self.epochs, "ninety/cost-guard.json").read_text())
        self.assertEqual(state["estimatedTotalUsd"], "720")
        self.assertEqual(state["projectionUsd"], "0")
        self.assertTrue(Path(self.epochs, "ninety/pins.pending.json").exists())
        self.assertFalse(Path(self.epochs, "ninety/pins.json").exists())
        self.assertFalse(Path(self.epochs, "ninety/rollup.json").exists())

    def test_guarded_completion_promotes_pins_only_after_all_round_major_slots(self):
        result = self.run_epoch("--epoch", "complete", "--arm-list", self.write_list(self.STAGE1),
                                "--runs", "3", "--pairs", self.REGISTERED_PAIRS, "--stage1-cost-guards",
                                "--null-agent", env_extra={"STUB_COST_JSON": '{"total_cost_usd":1}'})
        self.assertEqual(result.returncode, 0, result.stderr)
        calls = self.invocations()
        self.assertEqual(len(calls), 60)
        self.assertEqual([call[call.index("--run-offset") + 1] for call in calls],
                         ["0"] * 20 + ["1"] * 20 + ["2"] * 20)
        self.assertEqual({os.path.basename(call[call.index("--pair") + 1]) for call in calls},
                         {"N1-003-csv-row", "W3-003-kv-journal", "W1-002-usage-billing",
                          "W2-003-window-stats", "W2-004-interval-clip"})
        root = Path(self.epochs, "complete")
        state = json.loads((root / "cost-guard.json").read_text())
        self.assertEqual(state["estimatedTotalUsd"], "60")
        self.assertEqual(state["projectionUsd"], "60")
        self.assertFalse(state["stopped"])
        self.assertEqual(set(Path(self.pinned).read_text().split()), {"0"})
        self.assertFalse((root / "pins.pending.json").exists())
        pins = json.loads((root / "pins.json").read_text())
        self.assertEqual(pins["executionOrder"], "round-pair-arm")
        self.assertEqual(pins["invalidRetries"], 0)
        self.assertEqual(pins["mode"], "--null-agent")
        self.assertEqual([item["runs"] for item in json.loads((root / "rollup.json").read_text())], [15, 15, 15, 15])

    def test_guarded_live_admission_requires_a_token_file_and_the_exact_model(self):
        entries = self.STAGE1
        for token_args, model in (([], "claude-opus-5-5"),
                                  (["--oauth-token-file", "/not-read"], "default")):
            result = self.run_epoch("--epoch", "live", "--arm-list", self.write_list(entries),
                                    "--runs", "10", "--pairs", self.REGISTERED_PAIRS, "--stage1-cost-guards",
                                    *token_args, env_extra={"CLAUDE_MODEL": model})
            self.assertEqual(result.returncode, 3, result.stderr)
            self.assertIn("requires --oauth-token-file and exact CLAUDE_MODEL", result.stderr)
        self.assertEqual(self.invocations(), [])
        self.assertFalse(Path(self.epochs).exists())

    def test_billing_refusals_stop_before_cost_recording_or_another_invocation(self):
        init = {"type": "system", "subtype": "init", "apiKeySource": "none", "model": "claude-opus-5-5"}
        cases = {
            "missing-init": [],
            "model-mismatch": [{**init, "model": "claude-haiku"}],
            "api-key": [{**init, "apiKeySource": "environment"}],
            "using-overage": [init, {"type": "rate_limit_event", "rate_limit_info": {"isUsingOverage": True}}],
            "overage-in-use": [init, {"type": "rate_limit_event", "rate_limit_info": {"overageInUse": True}}],
            "overage-enabled": [init, {"type": "rate_limit_event", "rate_limit_info": {"overageEnabled": True}}],
            "overage-allowed": [init, {"type": "rate_limit_event", "rate_limit_info": {"overageStatus": "allowed"}}],
            "overage-warning": [init, {"type": "rate_limit_event", "rate_limit_info": {"overageStatus": "allowed_warning"}}],
            "rejected": [init, {"type": "rate_limit_event", "rate_limit_info": {"status": "rejected"}}],
            "quota": [init, {"type": "assistant", "apiError": "usage_limit_reached"}],
            "credits-required": [init, {"type": "assistant", "apiError": "model_requires_usage_credits"}],
            "auth": [init, {"type": "assistant", "apiError": {"code": "authentication_error"}}],
        }
        token = Path(self.tmp, "dummy-token")
        token.write_text("synthetic-non-credential\n")
        token.chmod(0o600)
        events = Path(self.tmp, "events.json")
        admission = {
            "admitted": True,
            "authStatus": {"loggedIn": True, "authMethod": "oauth_token", "apiProvider": "firstParty"},
            "billingAdmission": {"method": "oauth_token_fd", "subscription": "maintainer-attested Max",
                                 "creditsOff": "maintainer-attested", "cliVersion": "2.1.326 (local stub)"},
        }
        entries = self.STAGE1
        for epoch, rows in cases.items():
            with self.subTest(epoch=epoch):
                events.write_text(json.dumps(rows))
                before = len(self.invocations())
                result = self.run_epoch(
                    "--epoch", epoch, "--arm-list", self.write_list(entries), "--runs", "10",
                    "--pairs", self.REGISTERED_PAIRS, "--stage1-cost-guards", "--oauth-token-file", str(token),
                    env_extra={"CLAUDE_MODEL": "claude-opus-5-5",
                               "STUB_BILLING_EVENTS": str(events), "STUB_ADMISSION_JSON": json.dumps(admission),
                               "STUB_COST_JSON": '{"total_cost_usd":1}'})
                self.assertEqual(result.returncode, 4, result.stderr)
                self.assertIn("billing STOP", result.stderr)
                self.assertEqual(len(self.invocations()), before + 1)
                call = self.invocations()[-1]
                self.assertEqual(call[call.index("--oauth-token-file") + 1], str(token))
                state = json.loads(Path(self.epochs, epoch, "cost-guard.json").read_text())
                self.assertEqual(state["records"], [])
                self.assertTrue(Path(self.epochs, epoch, "pins.pending.json").exists())
                self.assertFalse(Path(self.epochs, epoch, "pins.json").exists())
                self.assertFalse(Path(self.epochs, epoch, "rollup.json").exists())

    def test_oauth_admission_rejects_reused_config_and_preserves_exit_3(self):
        token = Path(self.tmp, "dummy-token")
        token.write_text("synthetic-non-credential\n")
        token.chmod(0o600)
        entries = [{**self.STAGE1[0], "agentConfigDir": self.tmp}, *self.STAGE1[1:]]
        arguments = ["--epoch", "auth", "--arm-list", self.write_list(entries),
                     "--runs", "10", "--pairs", self.REGISTERED_PAIRS, "--stage1-cost-guards",
                     "--oauth-token-file", str(token)]
        result = self.run_epoch(*arguments, env_extra={"CLAUDE_MODEL": "claude-opus-5-5"})
        self.assertEqual(result.returncode, 3)
        self.assertIn("fresh client home", result.stderr)
        self.assertEqual(self.invocations(), [])
        self.write_list(self.STAGE1)
        result = self.run_epoch(*arguments, env_extra={"CLAUDE_MODEL": "claude-opus-5-5", "STUB_RUN_EXIT": "3"})
        self.assertEqual(result.returncode, 3)
        self.assertEqual(len(self.invocations()), 1)
        self.assertEqual(json.loads(Path(self.epochs, "auth/cost-guard.json").read_text())["records"], [])

    def test_cost_guard_requires_a_full_two_run_arm_list_plan(self):
        entries = self.STAGE1
        for arguments in (["--runs", "10"],
                          ["--arm-list", self.write_list(entries), "--runs", "1"]):
            result = self.run_epoch("--epoch", "bad-cost", "--stage1-cost-guards", *arguments)
            self.assertEqual(result.returncode, 2, result.stderr)
        self.assertEqual(self.invocations(), [])

    def test_stage1_cost_guards_require_the_exact_registered_arm_set(self):
        a, prime, b, csharp = self.STAGE1
        stage1_message = "--stage1-cost-guards requires exactly the labels A, B-prime, B and csharp"
        cases = {
            "missing": ([a, prime, csharp], "label B must appear exactly once (found 0)"),
            "extra": ([*self.STAGE1, {"label": "C", "arm": "calor"}], "unexpected label C"),
            "B'": ([a, {"label": "B'", "arm": "calor"}, b, csharp], "label must match"),
            "duplicate": ([*self.STAGE1, {"label": "A", "arm": "csharp"}], "duplicate label"),
            "csharp on calor": ([a, prime, b, {"label": "csharp", "arm": "calor"}],
                                "label csharp must use arm csharp, not calor"),
            "A on csharp": ([{"label": "A", "arm": "csharp"}, prime, b, csharp],
                            "label A must use arm calor, not csharp"),
            "only calor arms": ([a, prime, b], "label csharp must appear exactly once (found 0)"),
        }
        for name, (entries, detail) in cases.items():
            with self.subTest(case=name):
                result = self.run_epoch("--epoch", "stage1-labels", "--arm-list", self.write_list(entries),
                                        "--runs", "2", "--pairs", self.REGISTERED_PAIRS,
                                        "--stage1-cost-guards", "--null-agent",
                                        env_extra={"STUB_COST_JSON": '{"total_cost_usd":1}'})
                self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                self.assertIn(detail, result.stderr)
                if name not in ("B'", "duplicate"):
                    self.assertIn(stage1_message, result.stderr)
                self.assertEqual(self.invocations(), [])
                self.assertFalse(Path(self.epochs, "stage1-labels").exists())
        result = self.run_epoch("--epoch", "stage1-reordered", "--arm-list",
                                self.write_list([csharp, b, prime, a]), "--runs", "2",
                                "--pairs", self.REGISTERED_PAIRS, "--stage1-cost-guards", "--null-agent",
                                env_extra={"STUB_COST_JSON": '{"total_cost_usd":1}'})
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual([call[call.index("--out") + 1].split("/arms/")[1].split("/")[0]
                          for call in self.invocations()[:4]], ["csharp", "B", "B-prime", "A"])

    def test_stage1_cost_guards_require_the_exact_registered_pair_set(self):
        cases = {
            "omitted": ([], "unexpected pair N1-001-string-utils"),
            "missing": (["--pairs", "N1-003 W3-003 W1-002 W2-003"], "missing pair W2-004-interval-clip"),
            "extra": (["--pairs", self.REGISTERED_PAIRS + " N1-001"], "unexpected pair N1-001-string-utils"),
            "substituted": (["--pairs", "N1-001 W3-003 W1-002 W2-003 W2-004"],
                            "missing pair N1-003-csv-row\nunexpected pair N1-001-string-utils"),
            "none selected": (["--pairs", "N9-999"], "missing pair N1-003-csv-row"),
        }
        for name, (pair_args, detail) in cases.items():
            with self.subTest(case=name):
                result = self.run_epoch("--epoch", "stage1-pairs", "--arm-list", self.write_list(self.STAGE1),
                                        "--runs", "2", *pair_args, "--stage1-cost-guards", "--null-agent",
                                        env_extra={"STUB_COST_JSON": '{"total_cost_usd":1}'})
                self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                self.assertIn(self.STAGE1_PAIR_MESSAGE, result.stderr)
                self.assertIn(detail, result.stderr)
                self.assertEqual(self.invocations(), [])
                self.assertFalse(Path(self.epochs, "stage1-pairs").exists())
        # Unguarded epochs keep any pair selection.
        result = self.run_epoch("--epoch", "unguarded-pairs", "--arm-list", self.write_list(self.STAGE1),
                                "--runs", "2", "--pairs", "N1-001", "--null-agent")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(len(self.invocations()), 8)

    def test_arm_list_requires_one_json_document_before_creating_the_epoch(self):
        valid_list = json.dumps(self.STAGE1)
        cases = {"empty-file": "", "whitespace": " \t\r\n",
                 "multiple-arrays": valid_list + "\n" + valid_list}
        arm_list = Path(self.tmp, "arms.json")
        for guarded in (False, True):
            for name, content in cases.items():
                with self.subTest(guarded=guarded, case=name):
                    arm_list.write_text(content, encoding="utf-8")
                    epoch = name + ("-guarded" if guarded else "-unguarded")
                    result = self.run_epoch(
                        "--epoch", epoch, "--arm-list", str(arm_list), "--runs", "2",
                        "--pairs", self.REGISTERED_PAIRS if guarded else "N1-001", "--null-agent",
                        *(["--stage1-cost-guards"] if guarded else []))
                    self.assertFalse(Path(self.epochs, epoch).exists(), result.stdout + result.stderr)
                    self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                    self.assertIn("exactly one JSON array", result.stderr)
                    self.assertEqual(self.invocations(), [])

    def test_invalid_lists_are_refused_before_any_run(self):
        good = [{"label": "A", "arm": "calor"}]
        cases = {
            "not an array": {"label": "A", "arm": "calor"},
            "empty": [],
            "unknown key": [{"label": "A", "arm": "calor", "arms": "calor"}],
            "missing label": [{"arm": "calor"}],
            "unsafe label": [{"label": "../A", "arm": "calor"}],
            "bad arm": [{"label": "A", "arm": "fsharp"}],
            "duplicate label": [{"label": "A", "arm": "calor"}, {"label": "A", "arm": "csharp"}],
            "syntax 0.31": [{"label": "A", "arm": "calor", "syntax": "0.31"}],
            "empty exemplar": [{"label": "A", "arm": "calor", "exemplar": ""}],
            "initialized flag not boolean": [{"label": "A", "arm": "calor", "initializedWorkspace": "yes"}],
            "initialized csharp": [{"label": "A", "arm": "csharp", "initializedWorkspace": True}],
            "initialized with armLabel": [{"label": "A", "arm": "calor", "armLabel": "x",
                                           "initializedWorkspace": True}],
            "missing exemplar file": [{"label": "A", "arm": "calor", "exemplar": "/nonexistent/primer.md"}],
            "empty config": [{"label": "A", "arm": "calor", "agentConfigDir": ""}],
            "non-string config": [{"label": "A", "arm": "calor", "agentConfigDir": False}],
            "missing config": [{"label": "A", "arm": "calor", "agentConfigDir": "/nonexistent/config"}],
            "config file": [{"label": "A", "arm": "calor", "agentConfigDir": self.exemplar}],
        }
        for label, entries in cases.items():
            with self.subTest(case=label):
                r = self.run_epoch("--epoch", "bad", "--arm-list", self.write_list(entries), "--null-agent",
                                   "--pairs", "N1-001")
                self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        Path(self.tmp, "broken.json").write_text("[{", encoding="utf-8")
        argument_cases = [
            ["--arm-list", os.path.join(self.tmp, "broken.json")],
            ["--arm-list", os.path.join(self.tmp, "absent.json")],
            ["--arm-list", self.write_list(good), "--arms", "calor"],
            ["--arm-list", self.write_list(good), "--syntax", "0.30"],
            ["--arm-list", self.write_list(good), "--arm-list", self.write_list(good)],
            ["--syntax", "0.31"],
            ["--runs", "0"],
        ]
        for args in argument_cases:
            with self.subTest(args=args):
                r = self.run_epoch("--epoch", "bad", *args, "--null-agent", "--pairs", "N1-001")
                self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertEqual(self.invocations(), [])
        self.assertFalse(os.path.exists(os.path.join(self.epochs, "bad")))
        os.makedirs(os.path.join(self.epochs, "exists"))
        r = self.run_epoch("--epoch", "exists", "--arm-list", self.write_list(good), "--null-agent",
                           "--pairs", "N1-001")
        self.assertEqual(r.returncode, 2)
        self.assertIn("requires a new epoch directory", r.stderr)
        self.assertEqual(self.invocations(), [])

    def test_suite_dirty_count_excludes_the_epochs_own_pins(self):
        self.epochs = os.path.join(HERE, ".p1766-epochs-" + uuid.uuid4().hex)
        os.mkdir(self.epochs)
        self.addCleanup(shutil.rmtree, self.epochs)

        def dirty():
            status = subprocess.run(["git", "-C", BENCH, "status", "--porcelain", BENCH],
                                    capture_output=True, text=True, check=True).stdout
            return len(status.splitlines())

        for name, args in (("list", ["--arm-list", self.write_list([{"label": "A", "arm": "calor"}])]),
                           ("plain", ["--arms", "calor"])):
            with self.subTest(name=name):
                before = dirty()
                r = self.run_epoch("--epoch", name, *args, "--null-agent", "--pairs", "N1-001")
                self.assertEqual(r.returncode, 0, r.stderr)
                pins = json.loads(Path(self.epochs, name, "pins.json").read_text(encoding="utf-8"))
                self.assertEqual(pins["suiteDirtyFiles"], before)

    def test_pairs_without_030_inputs_are_refused_before_any_run(self):
        entries = [{"label": "A", "arm": "calor"}, {"label": "B", "arm": "calor", "syntax": "0.30"}]
        for args in (["--arm-list", self.write_list(entries)], ["--syntax", "0.30"]):
            with self.subTest(args=args):
                r = self.run_epoch("--epoch", "pp", *args, "--null-agent", "--pairs", "N1-001 W-001")
                self.assertEqual(r.returncode, 3, r.stdout + r.stderr)
                self.assertIn("W-001-middleware-stage arm calor", r.stderr)
                self.assertNotIn("N1-001", r.stderr)
                self.assertEqual(self.invocations(), [])
                self.assertFalse(os.path.exists(os.path.join(self.epochs, "pp")))

    def test_without_a_list_the_arms_run_as_before(self):
        r = self.run_epoch("--epoch", "plain", "--null-agent", "--pairs", "N1-001")
        self.assertEqual(r.returncode, 0, r.stderr)
        out = os.path.join(self.epochs, "plain")
        self.assertEqual(self.invocations(), [
            ["--pair", N1_001, "--arm", arm, "--runs", "1", "--edit-mechanism", "raw", "--null-agent",
             "--out", out] for arm in ("csharp", "calor")])
        pins = json.loads(Path(out, "pins.json").read_text(encoding="utf-8"))
        self.assertFalse({"syntax", "armList"} & set(pins))
        r = self.run_epoch("--epoch", "syntax", "--null-agent", "--syntax", "0.30", "--runs", "3",
                           "--arms", "calor", "--pairs", "W5A-003")
        self.assertEqual(r.returncode, 0, r.stderr)
        out = os.path.join(self.epochs, "syntax")
        self.assertEqual(self.invocations()[-1], [
            "--pair", W5A_003, "--arm", "calor", "--runs", "3", "--edit-mechanism", "raw",
            "--syntax", "0.30", "--null-agent", "--out", out])
        self.assertEqual(json.loads(Path(out, "pins.json").read_text(encoding="utf-8"))["syntax"], "0.30")


if __name__ == "__main__":
    unittest.main()
