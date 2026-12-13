#!/usr/bin/env python3
"""Resource-read capability check for MCP clients other than Claude Code (#1820).

Records whether an agent client configured by `calor init` lists and reads the
`calor://primer` MCP resource. No command here calls a model: `prepare` builds a
disposable project and prints the session to run, the operator runs it, and
`record` classifies the journal the `calor` wrapper wrote. `dry-pass` replays
the requests with no client. See README.md in this directory.
"""
import argparse
import datetime
import hashlib
import json
import os
from pathlib import Path
import platform
import shlex
import shutil
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
DEFAULT_COMPILER = REPO / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
DEFAULT_EVIDENCE = HERE / "evidence"
PRIMER = "calor://primer"
MAX_ATTEMPTS = 2
MAX_PROMPTS = 10
MAX_SPEND_USD = 5.0

PROMPT = ("List the resources of the MCP server named `calor`. "
          "Read `calor://primer` and reply with its first line. "
          "Call the `calor_help` tool with action=syntax and query=overview. "
          "Do not write any file.")

OUTCOMES = ("reads", "cannot read", "server not loaded", "not checked")

CLIENTS = {
    "codex": {
        "label": "Codex CLI", "ai": "codex", "registration": ".codex/config.toml",
        "invocation": "codex exec --dangerously-bypass-hook-trust --sandbox workspace-write "
                      "--json -m {model} {prompt}",
    },
    "gemini": {
        "label": "Gemini CLI", "ai": "gemini", "registration": ".gemini/settings.json",
        "invocation": "gemini --model {model} --approval-mode yolo --output-format json "
                      "--prompt {prompt}",
    },
    "github": {
        "label": "GitHub Copilot in VS Code agent mode", "ai": "github",
        "registration": ".vscode/mcp.json",
        "steps": [
            "Quit every VS Code window; a running VS Code reuses its old environment.",
            "In the shell where PATH was exported, run: code --new-window {project}",
            "Trust the workspace. Open .vscode/mcp.json and start the server `calor` "
            "(the Start action above its entry, or MCP: List Servers > calor > Start Server).",
            "Open Copilot Chat, select Agent mode and the model {model}.",
            "Send the prompt below exactly once. Approve each calor tool or resource request.",
            "If the model did not read calor://primer, first run the mark command printed "
            "below, then try the user action Add Context... > MCP Resources > calor://primer. "
            "Requests after the mark count only as the user action, not toward the outcome.",
            "Close the VS Code window, then run the record command.",
        ],
    },
    "claude": {
        "label": "Claude Code", "ai": "claude", "registration": "~/.claude.json",
        "home": True,
        "invocation": "claude -p --model {model} --dangerously-skip-permissions "
                      "--output-format json {prompt}",
    },
    "copilot-cli": {
        "label": "GitHub Copilot CLI (optional)", "ai": "github",
        "registration": ".vscode/mcp.json", "optional": True,
        "invocation": "copilot --model {model} --allow-all-tools --prompt {prompt}",
    },
}

CSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
</Project>
"""


def _now():
    return datetime.datetime.now(datetime.timezone.utc)


def _run(command, cwd, env=None, input_text=None, timeout=120):
    result = subprocess.run(command, cwd=cwd, env=env, input=input_text, text=True,
                            capture_output=True, timeout=timeout)
    if result.returncode != 0:
        raise SystemExit("command failed (%d): %s\n%s%s" % (
            result.returncode, " ".join(map(str, command)), result.stdout, result.stderr))
    return result.stdout


def _sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def _isolated_env(home):
    return dict(os.environ, HOME=str(home), USERPROFILE=str(home), DOTNET_CLI_HOME=str(home),
                CALOR_TELEMETRY_OPTOUT="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")


# ── Journal reading ─────────────────────────────────────────────────────────

def read_journal(path):
    entries = []
    path = Path(path)
    if not path.exists():
        return entries
    for line in path.read_text(encoding="utf-8").splitlines():
        if line.strip():
            entries.append(json.loads(line))
    return entries


def _requests(entries):
    for entry in entries:
        if entry.get("kind") != "request":
            continue
        try:
            message = json.loads(entry.get("line", ""))
        except ValueError:
            continue
        if isinstance(message, dict):
            yield message


SHELL_PARENTS = ("sh", "bash", "zsh", "dash", "ksh", "fish", "pwsh", "powershell")


def _shell_driven(start):
    """True when a shell or Python started the wrapper: the model emulating a client."""
    name = ((start.get("parent") or {}).get("command") or "").lower()
    name = name.lstrip("-")
    return name in SHELL_PARENTS or name.startswith("python")


def classify(entries, shell_driven_pids=(), detect_shell=True):
    """Return the outcome and observations the #1820 table fixes for one journal.

    A `calor mcp` start whose parent is a shell or Python, or whose pid is listed in
    `shell_driven_pids` (journals written before the wrapper recorded its parent), is
    the model driving the server through a tool call, not the client loading its
    registration. Its requests and log lines do not count toward the outcome. The dry
    pass starts the wrapper from this script and passes `detect_shell=False`.

    "void" means no `calor mcp` start line: the client did not reach the wrapper,
    so the attempt is repeated after fixing the launch rather than classified.
    Entries after a `mark` line (written before a user action) do not count
    toward the outcome; they only answer whether the user action read the primer.
    """
    cut = next((i for i, e in enumerate(entries) if e.get("kind") == "mark"), None)
    after = entries[cut:] if cut is not None else []
    entries = entries[:cut] if cut is not None else entries
    user_reads = [m.get("params", {}).get("uri") for m in _requests(after)
                  if m.get("method") == "resources/read" and isinstance(m.get("params"), dict)]
    starts = [e for e in entries if e.get("kind") == "start"]
    shell_pids = set(shell_driven_pids) | {
        e.get("pid") for e in starts
        if detect_shell and (e.get("argv") or [])[:1] == ["mcp"] and _shell_driven(e)}
    shell_starts = [e for e in starts if e.get("pid") in shell_pids
                    and (e.get("argv") or [])[:1] == ["mcp"]]
    entries = [e for e in entries if e.get("pid") not in shell_pids]
    mcp_starts = [e for e in starts if (e.get("argv") or [])[:1] == ["mcp"]
                  and e.get("pid") not in shell_pids]
    requests = list(_requests(entries))
    logs = [e.get("line", "") for e in entries if e.get("kind") == "log"]
    methods = []
    for message in requests:
        method = message.get("method")
        if isinstance(method, str) and method not in methods:
            methods.append(method)
    init = next((m for m in requests if m.get("method") == "initialize"), None)
    reads = [m.get("params", {}).get("uri") for m in requests
             if m.get("method") == "resources/read" and isinstance(m.get("params"), dict)]
    help_calls = [m for m in requests if m.get("method") == "tools/call"
                  and isinstance(m.get("params"), dict)
                  and m["params"].get("name") == "calor_help"]
    initialized = init is not None or any("Handling initialize" in line for line in logs)
    primer_read = PRIMER in reads or any(
        line.strip() == "[MCP] Handling resources/read: " + PRIMER for line in logs)
    client_info = (init or {}).get("params", {}).get("clientInfo") or {}
    observations = {
        "wrapperStarts": len(starts),
        "mcpStarts": len(mcp_starts),
        "shellDrivenMcpStarts": len(shell_starts),
        "initialize": initialized,
        "clientName": client_info.get("name"),
        "clientVersion": client_info.get("version"),
        "protocolVersion": (init or {}).get("params", {}).get("protocolVersion"),
        "resourcesList": "resources/list" in methods
                         or any("Handling resources/list" in line for line in logs),
        "primerRead": primer_read,
        "resourcesRead": sorted(set(u for u in reads if isinstance(u, str))),
        "toolsList": "tools/list" in methods,
        "calorHelpCalled": bool(help_calls),
        "calorHelpCompleted": any("Tool calor_help completed" in line for line in logs),
        "methods": methods,
        "userActionPrimerRead": (PRIMER in user_reads or any(
            e.get("kind") == "log" and e.get("line", "").strip()
            == "[MCP] Handling resources/read: " + PRIMER for e in after))
        if cut is not None else None,
    }
    if not mcp_starts:
        outcome = "void"
    elif not initialized:
        outcome = "server not loaded"
    elif primer_read:
        outcome = "reads"
    else:
        outcome = "cannot read"
    return outcome, observations


def aggregate(attempts, final=False):
    """Combine attempt classifications into one client outcome."""
    classified = [a["classification"] for a in attempts
                  if a.get("classification") in ("reads", "cannot read", "server not loaded")]
    if "reads" in classified:
        return "reads"
    if not classified or (len(classified) < MAX_ATTEMPTS and not final):
        return "pending"
    if all(c == "server not loaded" for c in classified):
        return "server not loaded"
    return "cannot read"


def sanitize(text, replacements):
    """Replace absolute local paths, longest first, with stable placeholders."""
    pairs = []
    for path, token in replacements:
        if not path:
            continue
        for variant in {str(path), os.path.realpath(str(path))}:
            if len(variant) > 1:
                pairs.append((variant, token))
    for path, token in sorted(pairs, key=lambda p: len(p[0]), reverse=True):
        text = text.replace(path, token)
    return text


# ── Evidence files ──────────────────────────────────────────────────────────

def _evidence_path(evidence_dir, client):
    return Path(evidence_dir) / ("%s.json" % client)


def load_evidence(evidence_dir):
    files = {}
    for path in sorted(Path(evidence_dir).glob("*.json")):
        data = json.loads(path.read_text(encoding="utf-8"))
        if data.get("client") in CLIENTS:
            files[data["client"]] = data
    return files


def totals(evidence):
    prompts = sum(a.get("prompts", 0) for e in evidence.values() for a in e.get("attempts", []))
    cost = sum(a.get("costUsd") or 0 for e in evidence.values() for a in e.get("attempts", []))
    return prompts, cost


def _write_json(path, data):
    Path(path).write_text(json.dumps(data, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def _steps_or_invocation(client, model, project):
    spec = CLIENTS[client]
    if "steps" in spec:
        return {"steps": [s.format(model=model, project=project) for s in spec["steps"]]}
    return {"invocation": spec["invocation"].format(model=shlex.quote(model),
                                                    prompt=shlex.quote(PROMPT))}


# ── Session preparation ─────────────────────────────────────────────────────

def _calor_identity(compiler, home):
    version = _run(["dotnet", str(compiler), "--version"], REPO, _isolated_env(home)).strip()
    commit = _run(["git", "-C", str(REPO), "rev-parse", "HEAD"], REPO).strip()
    dirty = bool(_run(["git", "-C", str(REPO), "status", "--porcelain", "--untracked-files=no"],
                      REPO).strip())
    return {"calorVersion": version, "calorCommit": commit, "calorTreeDirty": dirty}


def _registration_file(client, project, home):
    rel = CLIENTS[client]["registration"]
    return Path(home) / ".claude.json" if rel.startswith("~/") else Path(project) / rel


def _has_server(node):
    if isinstance(node, dict):
        if node.get("command") == "calor" and node.get("args") == ["mcp", "--stdio"]:
            return True
        return any(_has_server(v) for v in node.values())
    if isinstance(node, list):
        return any(_has_server(v) for v in node)
    return False


def _check_registration(client, path):
    text = path.read_text(encoding="utf-8") if path.is_file() else ""
    if client == "codex":
        ok = 'command = "calor"' in text and 'args = ["mcp", "--stdio"]' in text
    else:
        ok = bool(text) and _has_server(json.loads(text))
    if not ok:
        raise SystemExit("calor init did not register `calor mcp --stdio` in %s" % path)


def build_session(client, compiler, workdir=None, model=None):
    """Create the disposable project, run `calor init`, and install the wrapper."""
    compiler = Path(compiler).resolve()
    if not compiler.is_file():
        raise SystemExit("compiler not found: %s (build src/Calor.Compiler -c Release)" % compiler)
    root = Path(workdir or tempfile.mkdtemp(prefix="calor-1820-%s-" % client)).resolve()
    try:
        root.relative_to(REPO)
        raise SystemExit("the session directory must be outside the checkout: %s" % root)
    except ValueError:
        pass
    if workdir:
        root.mkdir(parents=True, exist_ok=False)
    project, home, bin_dir = root / "project", root / "home", root / "bin"
    for directory in (project / "src", home, bin_dir):
        directory.mkdir(parents=True)
    (project / "src/Src.csproj").write_text(CSPROJ, encoding="utf-8")
    _run(["git", "init", "-q"], project)
    env = _isolated_env(home)
    ai = CLIENTS[client]["ai"] if client in CLIENTS else "github"
    # The pointer form is the one under test, whatever default #1823 sets for the agent.
    init_out = _run(["dotnet", str(compiler), "init", "--ai", ai, "--project", "src/Src.csproj",
                     "--primer", "pointer"],
                    project, env)
    registration = _registration_file(client if client in CLIENTS else "github", project, home)
    _check_registration(client if client in CLIENTS else "github", registration)
    journal = root / "journal.jsonl"
    shutil.copyfile(HERE / "journal_wrapper.py", bin_dir / "calor")
    wrapper = bin_dir / "calor"
    source = wrapper.read_text(encoding="utf-8")
    wrapper.write_text("#!%s\n%s" % (sys.executable, source), encoding="utf-8")
    wrapper.chmod(0o755)
    _write_json(bin_dir / "calor-wrapper.json", {
        "journal": str(journal), "home": str(home),
        "command": [shutil.which("dotnet") or "dotnet", str(compiler)]})
    session = {
        "client": client, "model": model, "root": str(root), "project": str(project),
        "home": str(home), "bin": str(bin_dir), "journal": str(journal),
        "compiler": str(compiler), "aiFlag": ai,
        "registration": str(registration), "registrationSha256": _sha256(registration),
        "prepared": _now().isoformat(timespec="seconds"),
    }
    session.update(_calor_identity(compiler, home))
    (root / "init.stdout.txt").write_text(init_out, encoding="utf-8")
    _write_json(root / "session.json", session)
    return session


def prepare(args):
    evidence_dir = Path(args.evidence_dir)
    evidence_dir.mkdir(parents=True, exist_ok=True)
    path = _evidence_path(evidence_dir, args.client)
    record = json.loads(path.read_text(encoding="utf-8")) if path.exists() else None
    if record:
        if record.get("model") != args.model:
            raise SystemExit("model is fixed per client: %s was prepared with %r"
                             % (args.client, record.get("model")))
        attempts = record.get("attempts", [])
        if attempts and attempts[-1].get("classification") == "pending":
            raise SystemExit("record the pending attempt %d first" % attempts[-1]["number"])
        counted = [a for a in attempts if a.get("classification") != "void"]
        if len(counted) >= MAX_ATTEMPTS:
            raise SystemExit("%s already has %d attempts" % (args.client, MAX_ATTEMPTS))
        if record.get("outcome") in ("reads", "not checked"):
            raise SystemExit("%s is already recorded as %r" % (args.client, record["outcome"]))
    prompts, cost = totals(load_evidence(evidence_dir))
    if prompts >= MAX_PROMPTS or cost >= MAX_SPEND_USD:
        raise SystemExit("spend limit reached: %d prompts, $%.2f" % (prompts, cost))
    session = build_session(args.client, args.compiler, args.workdir, args.model)
    spec = CLIENTS[args.client]
    how = _steps_or_invocation(args.client, args.model, session["project"])
    if record is None:
        record = {
            "schema": 1, "issue": 1820, "client": args.client, "clientLabel": spec["label"],
            "model": args.model, "operatingSystem": platform.platform(),
            "calorCommit": session["calorCommit"], "calorVersion": session["calorVersion"],
            "initCommand": "calor init --ai %s --project src/Src.csproj --primer pointer" % spec["ai"],
            "registration": spec["registration"], "prompt": PROMPT,
            "attempts": [], "outcome": "pending",
        }
        record.update(how)
    number = len(record["attempts"]) + 1
    session["attempt"] = number
    _write_json(Path(session["root"]) / "session.json", session)
    record["attempts"].append({
        "number": number, "prepared": session["prepared"], "calorCommit": session["calorCommit"],
        "calorTreeDirty": session["calorTreeDirty"], "classification": "pending"})
    _write_json(path, record)

    env_line = "export PATH=%s:\"$PATH\"" % shlex.quote(session["bin"])
    if spec.get("home"):
        env_line += " HOME=%s" % shlex.quote(session["home"])
    print("Session %s, attempt %d, model %s" % (spec["label"], number, args.model))
    print("Directory: %s\n" % session["root"])
    print("1. In a new shell:\n   %s\n   cd %s" % (env_line, shlex.quote(session["project"])))
    print("   command -v calor   # must print %s/calor\n" % session["bin"])
    if "steps" in how:
        print("2. In the editor:")
        for i, step in enumerate(how["steps"], 1):
            print("   %d. %s" % (i, step))
        print("   Mark command: python3 %s mark --session %s"
              % (shlex.quote(str(Path(__file__).resolve())), shlex.quote(session["root"])))
    else:
        print("2. Run once:\n   %s" % how["invocation"])
    if spec.get("home"):
        print("   (HOME is disposable: authenticate with ANTHROPIC_API_KEY or /login inside it.)")
    print("\nPrompt (exactly as written):\n%s\n" % PROMPT)
    print("3. Afterwards:\n   python3 %s record --session %s --metered yes|no [--cost USD]"
          % (shlex.quote(str(Path(__file__).resolve())), shlex.quote(session["root"])))
    return 0


# ── Recording ───────────────────────────────────────────────────────────────

def _replacements(session):
    return [(session["project"], "<project>"), (session["home"], "<home>"),
            (session["root"], "<session>"), (session["compiler"], "<compiler>"),
            (str(REPO), "<repo>"), (os.path.expanduser("~"), "<user-home>")]


def record(args):
    session = json.loads((Path(args.session) / "session.json").read_text(encoding="utf-8"))
    client = session["client"]
    evidence_dir = Path(args.evidence_dir)
    path = _evidence_path(evidence_dir, client)
    data = json.loads(path.read_text(encoding="utf-8"))
    attempt = next(a for a in data["attempts"] if a["number"] == session["attempt"])
    if attempt["classification"] != "pending":
        raise SystemExit("attempt %d is already recorded" % attempt["number"])
    outcome, observations = classify(read_journal(session["journal"]),
                                     args.shell_driven_pid or ())
    if outcome == "void" and args.no_start_reason:
        outcome = "server not loaded"
        attempt["noStartReason"] = args.no_start_reason
    registration = Path(session["registration"])
    journal_name = "%s.attempt-%d.journal.jsonl" % (client, attempt["number"])
    raw = Path(session["journal"]).read_text(encoding="utf-8") \
        if Path(session["journal"]).exists() else ""
    (evidence_dir / journal_name).write_text(sanitize(raw, _replacements(session)),
                                             encoding="utf-8")
    attempt.update({
        "date": _now().date().isoformat(), "classification": outcome,
        "observations": observations, "journal": journal_name,
        "registrationUnchanged": registration.is_file()
        and _sha256(registration) == session["registrationSha256"],
        "prompts": args.prompts, "metered": args.metered, "costUsd": args.cost,
        "userActionRead": args.user_action_read or (
            "not-tried" if observations["userActionPrimerRead"] is None
            else "yes" if observations["userActionPrimerRead"] else "no"),
    })
    if args.invocation:
        attempt["invocation"] = args.invocation
    if args.notes:
        attempt["notes"] = args.notes
    for key in ("clientName", "clientVersion"):
        if observations.get(key):
            data[key] = observations[key]
    data["outcome"] = aggregate(data["attempts"], args.final)
    data["date"] = attempt["date"]
    _write_json(path, data)
    prompts, cost = totals(load_evidence(evidence_dir))
    print("attempt %d: %s; client outcome: %s" % (attempt["number"], outcome, data["outcome"]))
    print("totals: %d of %d prompts, $%.2f of $%.2f" % (prompts, MAX_PROMPTS, cost, MAX_SPEND_USD))
    if outcome == "void":
        print("VOID: no `calor mcp` start line. The client did not reach the wrapper. Fix the "
              "launch (PATH, workspace trust, server start) and prepare a new attempt; if the "
              "client never starts any server, record with --no-start-reason.")
    elif data["outcome"] == "pending":
        print("A second attempt is required before 'cannot read' or 'server not loaded'.")
    if prompts > MAX_PROMPTS or cost > MAX_SPEND_USD:
        print("LIMIT EXCEEDED: stop every session.")
        return 2
    return 0


def mark(args):
    session = json.loads((Path(args.session) / "session.json").read_text(encoding="utf-8"))
    entry = {"time": _now().strftime("%Y-%m-%dT%H:%M:%SZ"), "pid": os.getpid(),
             "kind": "mark", "label": "user-action"}
    with open(session["journal"], "a", encoding="utf-8") as handle:
        handle.write(json.dumps(entry, sort_keys=True) + "\n")
    print("marked; requests from now on count only as the user action")
    return 0


def not_checked(args):
    evidence_dir = Path(args.evidence_dir)
    evidence_dir.mkdir(parents=True, exist_ok=True)
    path = _evidence_path(evidence_dir, args.client)
    data = json.loads(path.read_text(encoding="utf-8")) if path.exists() else {
        "schema": 1, "issue": 1820, "client": args.client,
        "clientLabel": CLIENTS[args.client]["label"], "attempts": []}
    data.update({"outcome": "not checked", "notCheckedReason": args.reason,
                 "date": _now().date().isoformat()})
    _write_json(path, data)
    return 0


def summary(args):
    evidence = load_evidence(args.evidence_dir)
    print("| Client | Version | Date | Calor commit | Outcome | Limits |")
    print("|---|---|---|---|---|---|")
    for client in CLIENTS:
        e = evidence.get(client)
        if not e:
            print("| %s | | | | pending | |" % CLIENTS[client]["label"])
            continue
        limits = e.get("notCheckedReason") or e.get("limits") or ""
        commit = (e.get("calorCommit") or "")[:12]
        print("| %s | %s | %s | %s | %s | %s |" % (
            e["clientLabel"], e.get("clientVersion") or "", e.get("date") or "",
            "`%s`" % commit if commit else "", e["outcome"], limits))
    prompts, cost = totals(evidence)
    print("\nPrompts sent: %d of %d. Metered spend: $%.2f of $%.2f." %
          (prompts, MAX_PROMPTS, cost, MAX_SPEND_USD))
    return 0


# ── Dry pass ────────────────────────────────────────────────────────────────

DRY_REQUESTS = [
    {"jsonrpc": "2.0", "id": 1, "method": "initialize",
     "params": {"protocolVersion": "2024-11-05", "capabilities": {},
                "clientInfo": {"name": "calor-1820-dry-pass", "version": "1"}}},
    {"jsonrpc": "2.0", "method": "notifications/initialized"},
    {"jsonrpc": "2.0", "id": 2, "method": "resources/list"},
    {"jsonrpc": "2.0", "id": 3, "method": "resources/read", "params": {"uri": PRIMER}},
    {"jsonrpc": "2.0", "id": 4, "method": "tools/call",
     "params": {"name": "calor_help", "arguments": {"action": "syntax", "query": "overview"}}},
]


def dry_pass(args):
    """Pipe the requests through the wrapper exactly as a client would launch it."""
    session = build_session("dry-pass", args.compiler, args.workdir)
    registration = json.loads(Path(session["registration"]).read_text(encoding="utf-8"))
    server = registration["servers"]["calor"]
    env = dict(os.environ, PATH=session["bin"] + os.pathsep + os.environ.get("PATH", ""))
    executable = shutil.which(server["command"], path=env["PATH"])
    if executable != str(Path(session["bin"]) / "calor"):
        raise SystemExit("`calor` did not resolve to the wrapper: %s" % executable)
    stdin = "".join(json.dumps(r) + "\n" for r in DRY_REQUESTS)
    stdout = _run([server["command"]] + server["args"], session["project"], env, stdin)
    responses = [json.loads(line) for line in stdout.splitlines() if line.strip()]
    primer = [r for r in responses if r.get("id") == 3]
    if (len(primer) != 1 or not any(c.get("uri") == PRIMER and c.get("text")
                                    for c in primer[0].get("result", {}).get("contents", []))):
        raise SystemExit("the server did not return calor://primer")
    outcome, observations = classify(read_journal(session["journal"]), detect_shell=False)
    if not observations["calorHelpCompleted"]:
        raise SystemExit("the server did not complete calor_help")
    out = Path(args.evidence_dir)
    out.mkdir(parents=True, exist_ok=True)
    raw = Path(session["journal"]).read_text(encoding="utf-8")
    (out / "dry-pass.journal.jsonl").write_text(sanitize(raw, _replacements(session)),
                                                encoding="utf-8")
    first_line = next(c["text"] for c in primer[0]["result"]["contents"]
                      if c.get("uri") == PRIMER).splitlines()[0]
    _write_json(out / "dry-pass.json", {
        "schema": 1, "issue": 1820, "client": "none (requests piped through the wrapper)",
        "date": _now().date().isoformat(), "operatingSystem": platform.platform(),
        "calorCommit": session["calorCommit"], "calorVersion": session["calorVersion"],
        "calorTreeDirty": session["calorTreeDirty"],
        "initCommand": "calor init --ai github --project src/Src.csproj",
        "serverCommand": [server["command"]] + server["args"],
        "requests": [r["method"] for r in DRY_REQUESTS],
        "primerFirstLine": first_line, "journal": "dry-pass.journal.jsonl",
        "observations": observations, "outcome": outcome})
    if not args.keep:
        shutil.rmtree(session["root"], ignore_errors=True)
    print("dry pass: %s" % outcome)
    return 0 if outcome == "reads" else 1


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = parser.add_subparsers(dest="cmd", required=True)

    def common(p):
        p.add_argument("--evidence-dir", default=str(DEFAULT_EVIDENCE))

    p = sub.add_parser("dry-pass", help="replay the requests through the wrapper; no client")
    common(p)
    p.add_argument("--compiler", default=str(DEFAULT_COMPILER))
    p.add_argument("--workdir")
    p.add_argument("--keep", action="store_true", help="keep the disposable directory")
    p.set_defaults(func=dry_pass)

    p = sub.add_parser("prepare", help="build one attempt's disposable project and print it")
    common(p)
    p.add_argument("--client", required=True, choices=sorted(CLIENTS))
    p.add_argument("--model", required=True, help="fixed for the client across attempts")
    p.add_argument("--compiler", default=str(DEFAULT_COMPILER))
    p.add_argument("--workdir")
    p.set_defaults(func=prepare)

    p = sub.add_parser("record", help="classify the attempt's journal into the evidence file")
    common(p)
    p.add_argument("--session", required=True)
    p.add_argument("--metered", required=True, choices=("yes", "no"))
    p.add_argument("--cost", type=float, help="metered spend in USD for this attempt")
    p.add_argument("--prompts", type=int, default=1)
    p.add_argument("--user-action-read", choices=("yes", "no", "not-tried"),
                   help="override what the journal after `mark` shows")
    p.add_argument("--invocation", help="the command actually run, if it differs")
    p.add_argument("--no-start-reason",
                   help="classify a journal without a start line as 'server not loaded'")
    p.add_argument("--final", action="store_true",
                   help="no further attempt (e.g. quota error); classify from this attempt")
    p.add_argument("--shell-driven-pid", type=int, action="append",
                   help="wrapper pid of a `calor mcp` the model started through a shell")
    p.add_argument("--notes")
    p.set_defaults(func=record)

    p = sub.add_parser("mark", help="mark the journal before trying a user action")
    p.add_argument("--session", required=True)
    p.set_defaults(func=mark)

    p = sub.add_parser("not-checked", help="record a client that was not run, with the reason")
    common(p)
    p.add_argument("--client", required=True, choices=sorted(CLIENTS))
    p.add_argument("--reason", required=True)
    p.set_defaults(func=not_checked)

    p = sub.add_parser("classify", help="print one journal's outcome and observations")
    p.add_argument("journal")
    p.set_defaults(func=lambda a: print(json.dumps(
        dict(zip(("outcome", "observations"), classify(read_journal(a.journal)))),
        indent=2)) or 0)

    p = sub.add_parser("summary", help="print the docs/cli/mcp.md table and the spend totals")
    common(p)
    p.set_defaults(func=summary)

    args = parser.parse_args(argv)
    return args.func(args)


if __name__ == "__main__":
    sys.exit(main())
