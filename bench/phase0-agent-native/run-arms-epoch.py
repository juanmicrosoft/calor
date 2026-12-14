#!/usr/bin/env python3
"""Three-condition epoch driver with a spend stop (#1815 part 3).

    run-arms-epoch.py --epoch <id> --arms "csharp csharp-alt calor" --runs N
        [--pairs "W5A-001 W5B-001 ..."] [--null-agent] [--syntax 0.30]
        [--arm-definitions DIR] [--verify <calor arm key> ...]
        [--pair-runs ID=N ...] [--pair-arms ID=KEY,KEY ...]
        [--spend-ceiling USD] [--run-cost-limit USD]
        [--confirm-live --oauth-token-file FILE]
        [--agent claude|codex|gemini|copilot] [--run-count-limit N]

Arm keys are `calor` and `csharp` (the pair.json arms) or keys of arm
definitions (arm-definitions.py). For every run k, every pair and every arm,
in that order, the driver starts one `run-pair.sh --runs 1 --run-offset k-1`
into epochs/<id>/<pair>/<label>/run-k/. Before the first run it proves each
Calor arm with `run-pair.sh --canary-only`.

`--pair-runs ID=N` (repeatable; ID as in --pairs) gives one pair N runs per
arm instead of --runs. Rounds stay interleaved: round k runs every pair that
has at least k runs, so with `--runs 10 --pair-runs X=15` rounds 11-15 run X
only.

`--pair-arms ID=KEY,KEY` (repeatable) runs only those arm keys on that pair,
in --arms order; every other pair runs every arm. A design whose arms differ by
pair (#1645 re-run: arm A only on the regressed pairs) stays one interleaved
epoch.

`--verify <key>` turns build-time verification on for that Calor arm: its
canary and runs get CALOR_P0_VERIFY_EXPECTED=1 and CALOR_P0_VERIFY_GATE=1;
every other arm runs with both unset.

Spend stop. Between runs the driver sums `total_cost_usd` over every finished
attempt's agent.json, voided retries included. It starts no run once the sum
reaches --spend-ceiling, and stops after any attempt that cost more than
--run-cost-limit. A stopped collection exits 4 with `collection.json` naming
the reason. A run's own client timeout is not a provider spending guarantee,
so a run in flight can still overshoot: the ceiling bounds when the next run
starts.

Invalid attempts: run-pair.sh runs with --no-invalid-retries and the driver
retries a slot itself, at most twice, moving each voided attempt to
void/<pair>.<label>.run-<k>.attempt-<n>/ so its cost stays counted.

A live epoch (no --null-agent) is refused unless --confirm-live,
--spend-ceiling, --run-cost-limit and --oauth-token-file are all given. It may
incur charges; it needs a dated authorisation before it is started.

Agents (#1651). --agent selects the agent driver (agent-drivers.py), default
claude; run-pair.sh gets --agent for any other. A CLI that reports no cost
(codex, gemini, copilot) cannot be stopped by a spend sum, so a live epoch with
it requires --run-count-limit N and --agent-config-dir (the dedicated client
directory the operator logged in once): no attempt starts once N attempts (voided ones
included) have started, and the collection stops with `stopped-run-count`. The
same limit may be set for claude or a null epoch. Its billing route is the
driver's subscription admission (`agent-drivers.py admit`), checked before the
canary and by run-pair.sh before every run; a refusal stops the collection with
`stopped-billing`. It takes no OAuth token file.

Billing route. The only live route is the subscription route of A-1.13: the
OAuth token file is passed to every run-pair.sh run (which admits the client
with `arm-isolation.py admit`), and after every attempt the driver runs
`arm-isolation.py billing-check` on the slot with --pins pins.json. A refused
admission (run-pair.sh exit 3) or a failed billing check stops the collection
(exit 4, status `stopped-billing`) before any further run; there is no API-key
fallback. CLAUDE_MODEL must be the Stage-1 pin. The spend ceiling and per-run
limit then apply to the API-price-equivalent `total_cost_usd`.

pins.json: epochId, mode ("live" or "null-agent"), startedAt, modelPin,
agentVersion, runsPerArm, pairRuns, billingRoute, billingAdmission (live),
productCommit (and compilerCommit), sdkVersion,
suite, syntax, spend limits, seededFunctions (from the arm overlays) and per
arm: key, label, language, verify, projectSha256, definition and its
SHA-256, catchChannels, binding and the canary record.

CALOR_P0_RUN_PAIR and CALOR_P0_EPOCHS_DIR replace run-pair.sh and the
epochs/ root (product-free tests); pins.json records them when set.
"""
import argparse
import datetime
import hashlib
import importlib.util
import json
import math
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parents[1]
RUN_PAIR = os.environ.get("CALOR_P0_RUN_PAIR") or str(SCRIPT_DIR / "run-pair.sh")
ARM_ISOLATION = SCRIPT_DIR / "arm-isolation.py"
SUBSCRIPTION_MODEL = "claude-opus-5-5"  # arm-isolation.py STAGE1_MODEL; billing-check enforces it
AGENT_DRIVERS = SCRIPT_DIR / "agent-drivers.py"
EPOCHS_DIR = Path(os.environ.get("CALOR_P0_EPOCHS_DIR") or SCRIPT_DIR / "epochs")
TELEMETRY_SCHEMA = "loop-telemetry/4"
MAX_INVALID_RETRIES = 2
EXIT_STOPPED = 4
BUILTIN_CHANNELS = {
    "calor": {"build-proof": ["Calor0711", "Calor0712"], "build-block": ["Calor0410"],
              "runtime-guard": ["ContractViolationException"]},
    "csharp": {"build-proof": [], "build-block": [], "runtime-guard": []},
    "rust": {"build-proof": [], "build-block": [], "runtime-guard": []},
}
VERIFY_ENV = ("CALOR_P0_VERIFY_EXPECTED", "CALOR_P0_VERIFY_GATE")

_spec = importlib.util.spec_from_file_location("arm_definitions", SCRIPT_DIR / "arm-definitions.py")
arm_definitions = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(arm_definitions)


class Refusal(Exception):
    def __init__(self, message, code=2):
        super().__init__(message)
        self.code = code


def now():
    return datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def sha256_file(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def money(text, name):
    try:
        value = float(text)
    except (TypeError, ValueError):
        raise Refusal("%s must be a number of US dollars" % name)
    if not math.isfinite(value) or value <= 0:
        raise Refusal("%s must be positive" % name)
    return value


def select_pairs(spec, root=None):
    root = Path(root) if root else SCRIPT_DIR / "pairs"
    if not root.is_absolute():
        root = SCRIPT_DIR / root
    if not root.is_dir():
        raise Refusal("--pair-root is not a directory: %s" % root)
    pairs = sorted(p for p in root.iterdir() if (p / "pair.json").is_file())
    if not spec:
        return pairs
    wanted = spec.split()
    chosen = []
    for token in wanted:
        hits = [p for p in pairs if p.name == token or p.name.startswith(token + "-")]
        if len(hits) != 1:
            raise Refusal("--pairs entry %r matches %d pairs" % (token, len(hits)))
        if hits[0] in chosen:
            raise Refusal("--pairs names %s twice" % hits[0].name)
        chosen.append(hits[0])
    return chosen


def describe_agent(name):
    run = subprocess.run([sys.executable, str(AGENT_DRIVERS), "describe", name], capture_output=True, text=True)
    if run.returncode:
        raise Refusal("--agent: %s" % run.stderr.strip())
    return json.loads(run.stdout)


def agent_version(name):
    run = subprocess.run([sys.executable, str(AGENT_DRIVERS), "version", name], capture_output=True, text=True)
    try:
        return json.loads(run.stdout).get("version")
    except ValueError:
        return None


def pair_runs(specs, pairs, default):
    """Per-pair run counts from repeated ID=N options; every other pair gets --runs."""
    counts = {p.name: default for p in pairs}
    named = set()
    for spec in specs:
        token, _, value = spec.partition("=")
        if not token or not re.match(r"^[1-9][0-9]*$", value):
            raise Refusal("--pair-runs takes ID=N with N a positive integer: %r" % spec)
        hits = [p.name for p in pairs if p.name == token or p.name.startswith(token + "-")]
        if len(hits) != 1:
            raise Refusal("--pair-runs entry %r matches %d selected pairs" % (token, len(hits)))
        if hits[0] in named:
            raise Refusal("--pair-runs names %s twice" % hits[0])
        named.add(hits[0])
        counts[hits[0]] = int(value)
    return counts


def pair_arms(specs, pairs, keys):
    """Per-pair arm keys from repeated ID=KEY,KEY options; every other pair runs every arm."""
    chosen = {p.name: list(keys) for p in pairs}
    named = set()
    for spec in specs:
        token, _, value = spec.partition("=")
        wanted = value.split(",") if value else []
        if not token or not wanted or len(set(wanted)) != len(wanted):
            raise Refusal("--pair-arms takes ID=KEY,KEY with distinct keys: %r" % spec)
        unknown = [k for k in wanted if k not in keys]
        if unknown:
            raise Refusal("--pair-arms %r names keys not in --arms: %s" % (spec, ", ".join(unknown)))
        hits = [p.name for p in pairs if p.name == token or p.name.startswith(token + "-")]
        if len(hits) != 1:
            raise Refusal("--pair-arms entry %r matches %d selected pairs" % (token, len(hits)))
        if hits[0] in named:
            raise Refusal("--pair-arms names %s twice" % hits[0])
        named.add(hits[0])
        chosen[hits[0]] = [k for k in keys if k in wanted]
    return chosen


def command_output(argv, cwd=None):
    try:
        return subprocess.run(argv, cwd=cwd, capture_output=True, text=True,
                              check=True, timeout=60).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        return None


def describe_arms(keys, definitions_root, verify, syntax, pairs):
    """Resolve every arm for every pair before the epoch directory exists."""
    if not keys:
        raise Refusal("--arms needs at least one arm key")
    if len(set(keys)) != len(keys):
        raise Refusal("--arms names a key twice")
    arms = []
    for key in keys:
        if key in BUILTIN_CHANNELS:
            template = SCRIPT_DIR / "templates/calor-arm/CalorArm.Staged.csproj.template"
            arm = {"key": key, "label": key, "language": key, "definition": None,
                   "definitionSha256": None, "binding": {},
                   "catchChannels": BUILTIN_CHANNELS[key],
                   "projectSource": {"calor": "calor-template", "rust": "arm-type"}.get(key, "inline"),
                   "projectSha256": sha256_file(template) if key == "calor" else None}
        else:
            try:
                definition = arm_definitions.load_definition(key, definitions_root)
            except ValueError as exc:
                raise Refusal("arm %s: %s" % (key, exc), 3)
            arm = {k: definition[k] for k in ("key", "label", "language", "definition",
                                              "definitionSha256", "binding", "catchChannels",
                                              "projectSha256", "sideFilesSha256")}
            arm["projectSource"] = "arm-definition" if definition["project"] else (
                "calor-template" if definition["language"] == "calor" else "inline")
        arm["verify"] = key in verify
        arm["syntax"] = syntax or arm["binding"].get("syntax")
        arms.append(arm)
    for arm in arms:
        if arm["binding"].get("initializedWorkspace") and arm["label"] != INITIALIZED_LABEL:
            raise Refusal("arm %s: an initialized-workspace arm must be labelled %s, the label "
                          "run-pair.sh writes" % (arm["key"], INITIALIZED_LABEL), 3)
    labels = [a["label"] for a in arms]
    if len(set(labels)) != len(labels):
        raise Refusal("arm labels must be unique: %s" % labels)
    for key in verify:
        match = [a for a in arms if a["key"] == key]
        if not match:
            raise Refusal("--verify %s names no arm in --arms" % key)
        if match[0]["language"] != "calor":
            raise Refusal("--verify %s: build-time verification is a Calor arm setting" % key)
    seeded = {}
    for arm in arms:
        if arm["definition"] is None:
            continue
        for pair in pairs:
            try:
                resolved = arm_definitions.resolve(pair, arm["key"], definitions_root,
                                                   arm["syntax"], arm["language"])
            except (OSError, ValueError) as exc:
                raise Refusal("arm %s, pair %s: %s" % (arm["key"], pair.name, exc), 3)
            overlay = resolved.get("overlay")
            if overlay:
                name = overlay["seededFunction"]
                if seeded.setdefault(pair.name, name) != name:
                    raise Refusal("overlays disagree on the seeded function of %s" % pair.name, 3)
    for arm in arms:
        binding = arm["binding"]
        for name in ("exemplar", "calorDll"):
            if name in binding:
                if not Path(binding[name]).is_file():
                    raise Refusal("arm %s: %s not found: %s" % (arm["key"], name, binding[name]))
                binding[name + "Sha256"] = sha256_file(binding[name])
    return arms, seeded


INITIALIZED_LABEL = "calor+initialized"


def run_pair_args(arm, pair, syntax_all, definitions_root=None, canary=False):
    """run-pair.sh options for one arm. An initialized-workspace arm (#1811) is run-pair.sh's
    own ordinary calor arm with --initialized-workspace, whose guards admit no arm config, label
    override or canary-only call; its canary proves the same product as an ordinary calor arm."""
    if arm["binding"].get("initializedWorkspace"):
        args = ["--pair", str(pair), "--arm", "calor", "--arm-config", "calor"]
        if syntax_all or arm["binding"].get("syntax"):
            args += ["--syntax", "0.30"]
        return args if canary else args + ["--initialized-workspace"]
    args = ["--pair", str(pair), "--arm", arm["language"], "--arm-config", arm["key"],
            "--arm-label", arm["label"]]
    if arm["definition"] is not None and definitions_root:
        args += ["--arm-definitions", str(Path(definitions_root).resolve())]
    binding = arm["binding"]
    for name, flag in (("armRepoRoot", "--arm-repo-root"), ("calorDll", "--calor-dll"),
                       ("exemplar", "--exemplar")):
        if name in binding:
            args += [flag, binding[name]]
    if syntax_all or binding.get("syntax"):
        args += ["--syntax", "0.30"]
    return args


def arm_env(arm):
    env = dict(os.environ)
    for name in VERIFY_ENV:
        env.pop(name, None)
    if arm["verify"]:
        env.update({name: "1" for name in VERIFY_ENV})
    return env


def attempt_cost(run_dir):
    """total_cost_usd of one attempt; None when the agent reported none."""
    path = Path(run_dir) / "agent.json"
    try:
        report = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    value = report.get("total_cost_usd") if isinstance(report, dict) else None
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
        return None
    return float(value)


class Ledger:
    def __init__(self, path):
        self.path = path
        self.attempts = []

    @property
    def spent(self):
        return round(sum(a["costUsd"] or 0.0 for a in self.attempts), 6)

    def record(self, **attempt):
        self.attempts.append(attempt)
        with open(self.path, "a", encoding="utf-8") as fh:
            fh.write(json.dumps(attempt, sort_keys=True) + "\n")


def parse(argv):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--epoch", required=True)
    parser.add_argument("--arms", required=True, help="ordered arm keys")
    parser.add_argument("--runs", type=int, default=1)
    parser.add_argument("--pairs", default="")
    parser.add_argument("--null-agent", action="store_true")
    parser.add_argument("--syntax", choices=("0.30",))
    parser.add_argument("--arm-definitions")
    parser.add_argument("--verify", action="append", default=[])
    parser.add_argument("--spend-ceiling")
    parser.add_argument("--run-cost-limit")
    parser.add_argument("--confirm-live", action="store_true")
    parser.add_argument("--pair-runs", action="append", default=[], metavar="ID=N")
    parser.add_argument("--pair-arms", action="append", default=[], metavar="ID=KEY,KEY")
    parser.add_argument("--heuristic-outside-read", choices=("invalidate", "flag"), default="invalidate")
    parser.add_argument("--prompt-preamble", help="file prepended to every run's prompt (#709 smoke run)")
    parser.add_argument("--pair-root", help="directory of pair or task directories (default pairs/)")
    parser.add_argument("--stop-on-denial", action="store_true",
                        help="stop the collection on any recorded Seatbelt denial (registered isolation trigger)")
    parser.add_argument("--stop-consecutive-invalid", action="store_true",
                        help="stop when two consecutive slots of one arm stay invalid after retries")
    parser.add_argument("--oauth-token-file")
    parser.add_argument("--agent", default="claude")
    parser.add_argument("--run-count-limit", type=int)
    parser.add_argument("--agent-config-dir")
    return parser.parse_args(argv)


def drive(args):
    if not re.match(r"^[A-Za-z0-9][A-Za-z0-9._-]*$", args.epoch):
        raise Refusal("--epoch must match [A-Za-z0-9][A-Za-z0-9._-]*")
    if args.runs < 1:
        raise Refusal("--runs must be at least 1")
    ceiling = money(args.spend_ceiling, "--spend-ceiling") if args.spend_ceiling else None
    run_limit = money(args.run_cost_limit, "--run-cost-limit") if args.run_cost_limit else None
    agent = describe_agent(args.agent)
    if args.run_count_limit is not None and args.run_count_limit < 1:
        raise Refusal("--run-count-limit must be at least 1")
    if not args.null_agent and args.agent != "claude":
        if not args.confirm_live:
            raise Refusal("REFUSING a live epoch: it may incur charges. Pass --confirm-live only "
                          "under a dated authorisation, or --null-agent.", 3)
        if args.oauth_token_file:
            raise Refusal("--oauth-token-file belongs to the claude driver", 2)
        if args.run_count_limit is None:
            raise Refusal("%s reports no cost; a live epoch requires --run-count-limit"
                          % agent["label"], 3)
        if not args.agent_config_dir:
            raise Refusal("%s needs --agent-config-dir: the dedicated directory the operator logged "
                          "in once" % agent["label"], 2)
        env = subprocess.run([sys.executable, str(AGENT_DRIVERS), "environment", args.agent,
                              args.agent_config_dir], capture_output=True, text=True)
        if env.returncode:
            raise Refusal(env.stderr.strip(), 2)
        admission = subprocess.run([sys.executable, str(AGENT_DRIVERS), "admit", args.agent],
                                   capture_output=True, text=True,
                                   env=dict(os.environ, **json.loads(env.stdout)))
        if admission.returncode:
            raise Refusal("subscription admission refused: %s" % admission.stderr.strip(), 3)
    elif not args.null_agent:
        if not args.confirm_live:
            raise Refusal("REFUSING a live epoch: it may incur charges. Pass --confirm-live only "
                          "under a dated spend authorisation, or --null-agent for zero spend.", 3)
        if ceiling is None or run_limit is None:
            raise Refusal("a live epoch requires --spend-ceiling and --run-cost-limit", 3)
        if not args.oauth_token_file:
            raise Refusal("a live epoch requires --oauth-token-file: the subscription route is the "
                          "only billing route; there is no API-key fallback", 3)
        if not Path(args.oauth_token_file).is_file():
            raise Refusal("--oauth-token-file is not a regular file", 3)
        if os.environ.get("CLAUDE_MODEL") != SUBSCRIPTION_MODEL:
            raise Refusal("the subscription route requires CLAUDE_MODEL=%s" % SUBSCRIPTION_MODEL, 3)
    elif args.confirm_live:
        raise Refusal("--confirm-live applies to live epochs only")
    elif args.oauth_token_file:
        raise Refusal("--oauth-token-file applies to live epochs only")
    out = EPOCHS_DIR / args.epoch
    if out.exists() or out.is_symlink():
        raise Refusal("epoch directory exists: %s (a re-run is a new epoch id)" % out)
    pairs = select_pairs(args.pairs, args.pair_root)
    runs_by_pair = pair_runs(args.pair_runs, pairs, args.runs)
    arms_by_pair = pair_arms(args.pair_arms, pairs, args.arms.split())
    definitions_root = args.arm_definitions
    arms, seeded = describe_arms(args.arms.split(), definitions_root, set(args.verify),
                                 args.syntax, pairs)

    out.mkdir(parents=True)
    mode = "null-agent" if args.null_agent else "live"
    sdk = command_output(["dotnet", "--version"])
    if sdk:
        os.environ["CALOR_P0_EPOCH_SDK"] = sdk
    commit = command_output(["git", "-C", str(REPO_ROOT), "rev-parse", "HEAD"])
    pins = {
        "epochId": args.epoch, "kind": "arms-epoch", "mode": mode, "startedAt": now(),
        "agent": args.agent,
        "modelPin": os.environ.get(agent["modelEnv"]) or "default",
        "reasoningEffort": os.environ.get(agent["effortEnv"]) if agent.get("effortEnv") else None,
        "agentVersion": agent_version(args.agent) or "unavailable",
        "runCountLimit": args.run_count_limit,
        "runsPerArm": args.runs, "pairRuns": runs_by_pair, "pairArms": arms_by_pair,
        "heuristicOutsideRead": args.heuristic_outside_read,
        "promptPreambleSha256": sha256_file(args.prompt_preamble) if args.prompt_preamble else None,
        "trustProjectHooks": os.environ.get("CODEX_TRUST_PROJECT_HOOKS") == "1",
        "pairRoot": str(Path(args.pair_root)) if args.pair_root else "pairs",
        "stopOnDenial": args.stop_on_denial, "stopConsecutiveInvalid": args.stop_consecutive_invalid,
        "billingRoute": ("subscription-oauth" if args.oauth_token_file else
                         "subscription-admission" if not args.null_agent else None),
        "productCommit": commit, "compilerCommit": commit,
        "sdkVersion": sdk, "suite": [p.name for p in pairs], "syntax": args.syntax,
        "suiteDirtyFiles": len((command_output(
            ["git", "-C", str(REPO_ROOT), "status", "--porcelain", str(SCRIPT_DIR)]) or "").splitlines()),
        "spendCeilingUsd": ceiling, "runCostLimitUsd": run_limit,
        "executionOrder": "round-pair-arm", "invalidRetries": MAX_INVALID_RETRIES,
        "armDefinitions": str(Path(definitions_root).resolve()) if definitions_root else None,
        "seededFunctions": seeded, "telemetrySchema": TELEMETRY_SCHEMA, "arms": arms,
    }
    for name, key in (("CALOR_P0_RUN_PAIR", "runPairOverride"), ("CALOR_P0_EPOCHS_DIR", "epochsDirOverride")):
        if os.environ.get(name):
            pins[key] = os.environ[name]
    write_json(out / "pins.json", pins)

    # Canary first: every Calor arm proves its product before any run.
    for arm in arms:
        if arm["language"] != "calor":
            continue
        print("=== canary / %s ===" % arm["label"], flush=True)
        canary = subprocess.run([RUN_PAIR, "--canary-only", *run_pair_args(arm, pairs[0], args.syntax, args.arm_definitions,
                                                                          canary=True),
                                 "--out", str(out / "canary" / arm["label"])],
                                env=arm_env(arm), capture_output=True, text=True)
        sys.stderr.write(canary.stderr)
        if canary.returncode != 0:
            finish(out, "stopped-canary", None, "canary failed for arm %s (exit %d)"
                   % (arm["key"], canary.returncode), [])
            return 3
        arm["canary"] = canary_record(canary.stdout)
    write_json(out / "pins.json", pins)

    ledger = Ledger(out / "spend.jsonl")
    last_invalid = {}
    for k in range(1, max(runs_by_pair.values()) + 1):
        for pair in pairs:
            if k > runs_by_pair[pair.name]:
                continue
            for arm in arms:
                if arm["key"] not in arms_by_pair[pair.name]:
                    continue
                stop = run_slot(out, arm, pair, k, args, ledger, ceiling, run_limit)
                if not stop and args.stop_consecutive_invalid:
                    pair_id = json.loads((pair / "pair.json").read_text(encoding="utf-8"))["id"]
                    final = out / pair_id / arm["label"] / ("run-%d" % k) / "result.json"
                    try:
                        invalid = bool(json.loads(final.read_text(encoding="utf-8")).get("invalid"))
                    except (OSError, ValueError):
                        invalid = True
                    if invalid and last_invalid.get(arm["label"]):
                        stop = ("stopped-consecutive-invalid",
                                "%s/run-%d: a second consecutive slot of arm %s stayed invalid after retries"
                                % (pair_id, k, arm["label"]))
                    last_invalid[arm["label"]] = invalid
                if stop:
                    finish(out, stop[0], ledger, stop[1], arms)
                    return EXIT_STOPPED
    finish(out, "complete", ledger, None, arms)
    return 0


def canary_record(stdout):
    """The last JSON object run-pair.sh --canary-only printed (it may span several lines)."""
    lines = stdout.splitlines(keepends=True)
    for i in range(len(lines) - 1, -1, -1):
        if lines[i].startswith("{"):
            try:
                record = json.loads("".join(lines[i:]))
            except ValueError:
                continue
            if isinstance(record, dict):
                return record
    return {"raw": stdout[-2000:]}


def run_slot(out, arm, pair, k, args, ledger, ceiling, run_limit):
    pair_id = json.loads((pair / "pair.json").read_text(encoding="utf-8"))["id"]
    slot = out / pair_id / arm["label"] / ("run-%d" % k)
    for attempt in range(1, MAX_INVALID_RETRIES + 2):
        if args.run_count_limit is not None and len(ledger.attempts) >= args.run_count_limit:
            return ("stopped-run-count",
                    "%d attempts reached the run-count limit before %s/%s/run-%d"
                    % (len(ledger.attempts), pair_id, arm["label"], k))
        if ceiling is not None and ledger.spent >= ceiling:
            return ("stopped-spend-ceiling",
                    "spent %.4f USD reached the ceiling %.4f USD before %s/%s/run-%d"
                    % (ledger.spent, ceiling, pair_id, arm["label"], k))
        print("=== %s / %s / run %d (attempt %d) ===" % (pair_id, arm["label"], k, attempt), flush=True)
        initialized = bool(arm["binding"].get("initializedWorkspace"))
        # Initialized mode needs a new --out; the attempt is staged, then moved into its slot.
        staging = out / ".staging" / ("%s.%s.run-%d.attempt-%d" % (pair_id, arm["label"], k, attempt))
        argv = [RUN_PAIR, *run_pair_args(arm, pair, args.syntax, args.arm_definitions), "--runs", "1",
                "--run-offset", str(k - 1), "--no-invalid-retries",
                "--out", str(staging if initialized else out)]
        if args.null_agent:
            argv.append("--null-agent")
        if args.heuristic_outside_read != "invalidate":
            argv += ["--heuristic-outside-read", args.heuristic_outside_read]
        if args.prompt_preamble:
            argv += ["--prompt-preamble", str(Path(args.prompt_preamble).resolve())]
        if args.agent != "claude":
            argv += ["--agent", args.agent]
            if args.agent_config_dir and not args.null_agent:
                argv += ["--agent-config-dir", args.agent_config_dir]
        if args.oauth_token_file:
            argv += ["--oauth-token-file", args.oauth_token_file]
        env = arm_env(arm)
        if initialized:
            env["CALOR_P0_ARMS_EPOCH_DIR"] = str(out)
        proc = subprocess.run(argv, env=env, stdout=subprocess.PIPE, text=True)
        if initialized:
            staged = staging / pair_id / arm["label"] / ("run-%d" % k)
            if staged.is_dir():
                slot.parent.mkdir(parents=True, exist_ok=True)
                shutil.move(str(staged), str(slot))
            shutil.rmtree(staging, ignore_errors=True)
        billing = billing_stop(out, slot, proc.returncode) if args.oauth_token_file else None
        if not billing and not args.null_agent and args.agent != "claude" and proc.returncode == 3:
            billing = "run-pair.sh exited 3 (subscription admission or isolation refused)"
        cost = attempt_cost(slot)
        try:
            result = json.loads((slot / "result.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            result = None
        invalid = True if result is None else bool(result.get("invalid"))
        ledger.record(pair=pair_id, label=arm["label"], run=k, attempt=attempt,
                      exitCode=proc.returncode, invalid=invalid, costUsd=cost, at=now())
        line = {"pair": pair_id, "label": arm["label"], "run": k, "attempt": attempt,
                "exit": proc.returncode, "invalid": invalid, "costUsd": cost, "spentUsd": ledger.spent}
        print(json.dumps(line, sort_keys=True), flush=True)
        try:
            isolation_reason = json.loads((slot / "isolation.json").read_text(encoding="utf-8")).get("invalidReason")
        except (OSError, ValueError):
            isolation_reason = None
        try:
            denied = bool(json.loads((slot / "isolation.json").read_text(encoding="utf-8"))
                          .get("sandboxDenials", {}).get("entries"))
        except (OSError, ValueError, AttributeError):
            denied = False
        if isolation_reason == "sandbox-denial" or (args.stop_on_denial and denied):
            return ("stopped-isolation", "%s/%s/run-%d attempt %d: a Seatbelt denial was recorded (abort trigger)"
                    % (pair_id, arm["label"], k, attempt))
        if billing:
            return ("stopped-billing", "%s/%s/run-%d attempt %d: %s"
                    % (pair_id, arm["label"], k, attempt, billing))
        if run_limit is not None and cost is not None and cost > run_limit:
            return ("stopped-run-cost-limit",
                    "%s/%s/run-%d attempt %d cost %.4f USD, above the per-run limit %.4f USD"
                    % (pair_id, arm["label"], k, attempt, cost, run_limit))
        if result is None:
            return ("stopped-run-error", "run-pair.sh exited %d for %s/%s/run-%d without a result"
                    % (proc.returncode, pair_id, arm["label"], k))
        if not invalid or attempt > MAX_INVALID_RETRIES:
            return None
        void = out / "void" / ("%s.%s.run-%d.attempt-%d" % (pair_id, arm["label"], k, attempt))
        void.parent.mkdir(exist_ok=True)
        shutil.move(str(slot), str(void))
    return None


def billing_stop(out, slot, exit_code):
    """None when the subscription billing check passed; otherwise the stop reason (fail closed)."""
    if exit_code == 3:
        return "run-pair.sh exited 3 (client admission or isolation refused)"
    check = subprocess.run([sys.executable, str(ARM_ISOLATION), "billing-check", str(slot),
                            os.environ.get("CLAUDE_MODEL", ""), "--pins", str(out / "pins.json")],
                           capture_output=True, text=True)
    if check.returncode == 0:
        return None
    try:
        reason = json.loads((Path(slot) / "billing-check.json").read_text(encoding="utf-8"))["reason"]
    except (OSError, ValueError, KeyError, TypeError):
        reason = None
    return "billing check failed: %s" % (reason or check.stderr.strip() or "exit %d" % check.returncode)


def finish(out, status, ledger, reason, arms):
    results = sorted(out.glob("*/*/run-*/result.json"))
    rollup = {}
    for path in results:
        try:
            result = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        entry = rollup.setdefault(path.parent.parent.name, {"label": path.parent.parent.name, "runs": 0,
                                                             "taskSuccess": 0, "defectCaught": 0,
                                                             "invalid": 0})
        entry["runs"] += 1
        entry["taskSuccess"] += bool(result.get("taskSuccess"))
        entry["defectCaught"] += bool((result.get("defect") or {}).get("caught"))
        entry["invalid"] += bool(result.get("invalid"))
    write_json(out / "rollup.json", sorted(rollup.values(), key=lambda e: e["label"]))
    write_json(out / "collection.json", {
        "status": status, "reason": reason, "finishedAt": now(),
        "spentUsd": ledger.spent if ledger else 0.0,
        "attempts": len(ledger.attempts) if ledger else 0,
        "unpricedAttempts": sum(a["costUsd"] is None for a in ledger.attempts) if ledger else 0,
        "results": len(results)})
    print("--- %s%s ---" % (status, ": " + reason if reason else ""), flush=True)


def write_json(path, doc):
    partial = Path(str(path) + ".tmp")
    partial.write_text(json.dumps(doc, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    partial.replace(path)


def main(argv=None):
    args = parse(argv)
    try:
        return drive(args)
    except Refusal as exc:
        sys.stderr.write("run-arms-epoch: %s\n" % exc)
        return exc.code


if __name__ == "__main__":
    sys.exit(main())
