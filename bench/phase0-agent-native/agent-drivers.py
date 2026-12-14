#!/usr/bin/env python3
"""Agent drivers for the pair harness (#1651).

A *driver* starts one agent CLI non-interactively and reads what it did. The
harness (run-pair.sh, run-epoch.sh, run-arms-epoch.py) takes `--agent <name>`,
default `claude`. The Claude Code path in run-pair.sh is unchanged; this module
declares its contract and adds Codex, Gemini and Copilot.

Each driver declares (see DRIVERS and `describe`):

    command, versionArgs   the CLI and how its version reaches pins.json
    modelEnv               the environment variable that pins the model
    effortEnv              optional: the environment variable that pins the reasoning effort
    initAi                 `calor init --ai <initAi>` for the initialized Calor arm
    initFiles              files that init must write for this client
    mcp                    how the Calor arm's MCP server is registered for one run
    userConfig             how user-level MCP servers and instruction files are kept out
    writeBlocks            "hook" (the client enforces them) or "post-run" (the harness
                           checks the declared-done tree and invalidates the run)
    transcript             the CLI's output format; `normalize` turns it into the
                           Claude-compatible transcript.jsonl and agent.json envelope
                           the harness and the report scripts read
    reportsCost            whether the CLI reports a per-run cost
    budget                 a per-run budget flag, if the CLI has one
    invalidMarkers         strings that mark an invalid run (rate limit, quota, API error)
    billing                the subscription admission: no API key, and a status check
    isolation              the install and credential paths arm isolation must allow
    verifiedAgainst        the CLI version the driver was written against, and what was
                           not verified against a live run

Subcommands (JSON on stdout; a refusal is one line on stderr, exit 3):

    describe <agent>
    argv <agent> --prompt-file F [--model M] [--mcp-config F] [--usage-file F] [--budget N]
    environment <agent> <config-dir> [--workspace DIR]    the dedicated client directory (JSON env)
    admit <agent> [--env-json F]                           subscription admission
    normalize <agent> <raw.jsonl> <out-dir>                transcript.jsonl + agent.json
    sanitize <file> [--path P ...]                         strip session ids and local paths
    post-run-check <agent> <src-dir> [--pattern REGEX] [--exclude DIR ...]  write-block check
    version <agent>

Python 3.9 compatible; standard library only.
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

CLAUDE_ARGS = ["--print", "--verbose", "--output-format", "stream-json",
               "--forward-subagent-text", "--dangerously-skip-permissions"]
CLAUDE_MARKERS = ["hit your session limit", "rate limit", "overloaded", "api error"]

DRIVERS = {
    "claude": {
        "label": "Claude Code",
        "command": "claude",
        "versionArgs": ["--version"],
        "modelEnv": "CLAUDE_MODEL",
        "initAi": "claude",
        "initFiles": ["CLAUDE.md", ".claude/settings.json"],
        "mcp": "--mcp-config <file> --strict-mcp-config (exactly the calor server)",
        "userConfig": "--strict-mcp-config; isolated runs use a disposable HOME",
        "writeBlocks": "hook",
        "transcript": "claude-stream-json",
        "reportsCost": True,
        "budget": "--max-budget-usd (registered PP-W runs only)",
        "invalidMarkers": CLAUDE_MARKERS,
        "billing": {"apiKeyEnv": ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN"],
                    "route": "--oauth-token-file, then arm-isolation.py admit and billing-check"},
        "isolation": {"admitted": True, "install": ["the resolved claude executable"],
                      "credentials": ["the OAuth token file, passed on an inherited descriptor"]},
        "verifiedAgainst": {"version": "2.1.326", "unverified": []},
    },
    "codex": {
        "label": "Codex CLI",
        "command": "codex",
        "versionArgs": ["--version"],
        "modelEnv": "CODEX_MODEL",
        "effortEnv": "CODEX_REASONING_EFFORT",
        "initAi": "codex",
        "initFiles": ["AGENTS.md", ".codex/config.toml"],
        "mcp": "-c mcp_servers.calor.command=... -c mcp_servers.calor.args=[...], read from "
               "the .codex/config.toml init wrote; needs no project trust",
        "userConfig": "a dedicated CODEX_HOME (--agent-config-dir) the operator logged in once, "
                      "plus --ignore-user-config and --ephemeral; ~/.codex is never read",
        "writeBlocks": "post-run",
        "transcript": "codex-exec-json",
        "reportsCost": False,
        "budget": None,
        "invalidMarkers": ["usage limit", "rate limit", "quota", "stream error",
                           "unexpected status 5", "api error"],
        "billing": {"apiKeyEnv": ["OPENAI_API_KEY", "CODEX_API_KEY", "AZURE_OPENAI_API_KEY"],
                    "status": ["login", "status"], "statusMustContain": "ChatGPT",
                    "route": "ChatGPT subscription login in the dedicated CODEX_HOME"},
        "isolation": {"admitted": True,
                      "install": ["the resolved codex executable's install root (the cask's version "
                                  "directory: bin/ and codex-resources/), readable"],
                      "credentials": ["a dedicated CODEX_HOME (--agent-config-dir), readable and "
                                      "writable: it holds auth.json and the CLI's state; never ~/.codex"],
                      "configEnv": "CODEX_HOME",
                      "canary": [["--version", "codex-cli"], ["login", "status", "ChatGPT"]],
                      "notes": "Codex's own sandbox cannot nest inside Seatbelt, so an isolated run "
                               "passes --dangerously-bypass-approvals-and-sandbox; the arm boundary "
                               "is the harness's Seatbelt profile."},
        "verifiedAgainst": {
            "version": "0.172.0",
            "unverified": ["the exec --json event stream in a harness run (the sample is "
                           "hand-built from the documented format)",
                           "init's project hooks are not loaded: the project is not trusted, so "
                           "write blocks are checked after the run",
                           "subscription quota events (the markers are from the CLI's error text)"]},
    },
    "gemini": {
        "label": "Gemini CLI",
        "command": "gemini",
        "versionArgs": ["--version"],
        "modelEnv": "GEMINI_MODEL",
        "initAi": "gemini",
        "initFiles": ["GEMINI.md", ".gemini/settings.json"],
        "mcp": "the .gemini/settings.json init wrote; the disposable home trusts the workspace "
               "folder, without which Gemini disables a project stdio server",
        "userConfig": "a dedicated HOME (--agent-config-dir) whose .gemini holds the operator's "
                      "oauth-personal login and the folder trust",
        "writeBlocks": "post-run",
        "transcript": "gemini-stream-json",
        "reportsCost": False,
        "budget": None,
        "invalidMarkers": ["quota", "rate limit", "resource_exhausted", "429", "api error"],
        "billing": {"apiKeyEnv": ["GEMINI_API_KEY", "GOOGLE_API_KEY", "GOOGLE_GENAI_USE_VERTEXAI",
                                  "GOOGLE_APPLICATION_CREDENTIALS"],
                    "route": "oauth-personal login in the dedicated HOME"},
        "isolation": {"admitted": False, "install": ["the resolved gemini executable and its node package"],
                      "credentials": ["the dedicated HOME's .gemini"]},
        "verifiedAgainst": {
            "version": "0.73.0 (folder-trust behaviour only; the CLI is not installed on the "
                       "machine that wrote this driver)",
            "unverified": ["every flag and the stream-json event format (hand-built sample)",
                           "token and quota reporting"]},
    },
    "copilot": {
        "label": "GitHub Copilot CLI",
        "command": "copilot",
        "versionArgs": ["--version"],
        "modelEnv": "COPILOT_MODEL",
        "initAi": "github",
        "initFiles": [".github/copilot-instructions.md", ".vscode/mcp.json"],
        "mcp": "--additional-mcp-config @<file> built from the .vscode/mcp.json init wrote (the "
               "CLI reads .mcp.json or .github/mcp.json, not .vscode/mcp.json), with "
               "--allow-all-mcp-server-instructions and --disable-builtin-mcps",
        "userConfig": "a dedicated COPILOT_HOME (--agent-config-dir) the operator logged in once",
        "writeBlocks": "post-run",
        "transcript": "copilot-json",
        "reportsCost": False,
        "budget": "--max-ai-credits (per session); --usage-output-file records credits",
        "invalidMarkers": ["quota", "rate limit", "100% used", "additional usage", "api error"],
        "billing": {"apiKeyEnv": ["COPILOT_PROVIDER_API_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY"],
                    "route": "the Copilot subscription of the token's account; additional paid "
                             "usage must be off (maintainer-attested), --max-ai-credits caps a run"},
        "isolation": {"admitted": False, "install": ["the resolved copilot executable and its package cache"],
                      "credentials": ["the dedicated COPILOT_HOME"]},
        "verifiedAgainst": {
            "version": "1.0.124",
            "unverified": ["the --output-format json event stream (hand-built sample following "
                           "the session event names)",
                           "that .github/copilot-instructions.md is loaded in prompt mode"]},
    },
}


class Refusal(ValueError):
    pass


def driver(name):
    if name not in DRIVERS:
        raise Refusal("unknown agent %r (drivers: %s)" % (name, ", ".join(sorted(DRIVERS))))
    return dict(DRIVERS[name], name=name)


# ---------------------------------------------------------------------------
# Invocation
# ---------------------------------------------------------------------------
REASONING_EFFORTS = ("minimal", "low", "medium", "high", "xhigh")


def build_argv(name, prompt, model=None, mcp_config=None, usage_file=None, budget=None, isolated=False,
               effort=None):
    """The full argument list, executable first. The prompt is the last argument."""
    d = driver(name)
    if effort is not None and ("effortEnv" not in d or effort not in REASONING_EFFORTS):
        raise ValueError("%s takes no reasoning effort %r" % (name, effort))
    model = model if model and model != "default" else None
    servers = {}
    if mcp_config:
        doc = json.loads(Path(mcp_config).read_text(encoding="utf-8"))
        servers = doc.get("mcpServers") or doc.get("servers") or {}
    if name == "claude":
        argv = ["claude", *CLAUDE_ARGS]
        if model:
            argv += ["--model", model]
        if mcp_config:
            argv += ["--mcp-config", str(mcp_config), "--strict-mcp-config"]
        return argv + [prompt]
    if name == "codex":
        argv = ["codex", "exec", "--json", "--ephemeral", "--ignore-user-config",
                "--skip-git-repo-check", "--color", "never", "-c", 'cli_auth_credentials_store="file"']
        # Codex's own Seatbelt sandbox cannot nest inside the harness's.
        argv += ["--dangerously-bypass-approvals-and-sandbox"] if isolated else ["--sandbox", "workspace-write"]
        if model:
            argv += ["-m", model]
        if effort:
            argv += ["-c", 'model_reasoning_effort="%s"' % effort]
        # #709: run the generated, vetted project hooks without persisted trust.
        if os.environ.get("CODEX_TRUST_PROJECT_HOOKS") == "1":
            argv.append("--dangerously-bypass-hook-trust")
        for key, server in sorted(servers.items()):
            argv += ["-c", "mcp_servers.%s.command=%s" % (key, json.dumps(server["command"])),
                     "-c", "mcp_servers.%s.args=%s" % (key, json.dumps(server.get("args", [])))]
        return argv + ["--", prompt]
    if name == "gemini":
        argv = ["gemini", "--output-format", "stream-json", "--approval-mode", "yolo"]
        if model:
            argv += ["--model", model]
        return argv + ["--prompt", prompt]
    argv = ["copilot", "--output-format", "json", "--allow-all-tools", "--no-ask-user",
            "--disable-builtin-mcps", "--no-auto-update", "--disable-client-telemetry"]
    if model:
        argv += ["--model", model]
    if usage_file:
        argv += ["--usage-output-file", str(usage_file)]
    if budget:
        argv += ["--max-ai-credits", str(budget)]
    if mcp_config:
        argv += ["--additional-mcp-config", "@" + str(mcp_config), "--allow-all-mcp-server-instructions"]
    return argv + ["-p", prompt]


def install_root(name):
    """The directory arm isolation admits for the client's install (#1651)."""
    found = shutil.which(driver(name)["command"])
    if not found:
        return None
    executable = Path(found).resolve()
    return executable.parent.parent if executable.parent.name == "bin" else executable.parent


def isolation(name):
    d = driver(name)
    spec = d["isolation"]
    executable = shutil.which(d["command"])
    return {"admitted": spec["admitted"], "client": str(Path(executable).resolve()) if executable else None,
            "installRoot": str(install_root(name)) if executable else None,
            "configEnv": spec.get("configEnv"),
            "canary": [[str(Path(executable).resolve()) if executable else d["command"], *check[:-1], check[-1]]
                       for check in spec.get("canary", [])]}


def client_environment(name, config_dir, workspace=None):
    """Environment additions pointing the client at its dedicated, operator-logged-in
    directory. Nothing is copied: credentials never move out of the operator's login
    (a copied refresh token could rotate and break it), and ~/.codex, ~/.gemini and
    ~/.copilot are never read. The operator logs in once, for example
    `CODEX_HOME=$HOME/.calor-eval/codex-home codex login`."""
    driver(name)
    if name == "claude":
        return {}
    if not config_dir:
        raise Refusal("%s needs --agent-config-dir: a dedicated directory the operator logged in "
                      "once (see README, Agent drivers)" % driver(name)["label"])
    config = Path(config_dir).resolve()
    if not config.is_dir() or config == Path.home().resolve():
        raise Refusal("--agent-config-dir must be an existing dedicated directory, not $HOME")
    if name == "codex":
        return {"CODEX_HOME": str(config)}
    if name == "gemini":
        # A dedicated HOME whose .gemini holds the operator's oauth-personal login;
        # the workspace folder is trusted there, without which Gemini disables a
        # project stdio MCP server.
        gemini = config / ".gemini"
        gemini.mkdir(exist_ok=True)
        trusted_file = gemini / "trustedFolders.json"
        trusted = json.loads(trusted_file.read_text()) if trusted_file.is_file() else {}
        if workspace:
            trusted[str(Path(workspace).resolve())] = "TRUST_FOLDER"
        trusted_file.write_text(json.dumps(trusted, indent=2) + "\n", encoding="utf-8")
        return {"HOME": str(config), "GEMINI_CLI_NO_RELAUNCH": "true"}
    return {"COPILOT_HOME": str(config), "COPILOT_AUTO_UPDATE": "false",
            "COPILOT_DISABLE_LOGIN_SHELL_ENV": "1"}


def admit(name, env=None):
    """Subscription admission, fail closed. Returns the record pins.json keeps."""
    d = driver(name)
    env = dict(os.environ if env is None else env)
    keys = [k for k in d["billing"]["apiKeyEnv"] if env.get(k)]
    if keys:
        raise Refusal("%s: an API key or provider variable is set (%s); the subscription route "
                      "never falls back to API billing" % (d["label"], ", ".join(keys)))
    record = {"agent": name, "route": d["billing"]["route"], "apiKeyEnv": "absent"}
    status = d["billing"].get("status")
    if status:
        try:
            run = subprocess.run([d["command"], *status], capture_output=True, text=True,
                                 env=env, timeout=30)
        except (OSError, subprocess.SubprocessError) as exc:
            raise Refusal("%s: login status failed: %s" % (d["label"], exc))
        text = (run.stdout + run.stderr).strip()
        if run.returncode or d["billing"]["statusMustContain"] not in text:
            raise Refusal("%s: login status is not the subscription route: %r" % (d["label"], text[:200]))
        record["status"] = text.splitlines()[0][:200]
    return record


def version(name, env=None):
    d = driver(name)
    try:
        run = subprocess.run([d["command"], *d["versionArgs"]], capture_output=True, text=True,
                             env=env, timeout=30)
    except (OSError, subprocess.SubprocessError):
        return None
    text = (run.stdout or run.stderr).strip().splitlines()
    return text[0].strip() if run.returncode == 0 and text else None


# ---------------------------------------------------------------------------
# Normalisation: raw CLI output -> Claude-compatible transcript + envelope
# ---------------------------------------------------------------------------
def _read_jsonl(path):
    events = []
    for line in Path(path).read_text(encoding="utf-8", errors="replace").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            event = json.loads(line)
        except ValueError:
            continue
        if isinstance(event, dict):
            events.append(event)
    return events


class Transcript:
    """Builds the event list harness-capture.py reads (turns, builds) and the result envelope."""

    def __init__(self, agent):
        self.agent, self.events, self.turns, self.tool_calls = agent, [], 0, 0
        self.tokens = {"input": 0, "cachedInput": 0, "output": 0}
        self.model, self.cost, self.error = None, None, None
        self._open = None

    def turn(self):
        self.turns += 1
        self._open = "%s-turn-%d" % (self.agent, self.turns)
        return self._open

    def assistant(self, content, new_turn=True):
        mid = self.turn() if new_turn or self._open is None else self._open
        self.events.append({"type": "assistant", "parent_tool_use_id": None,
                            "message": {"id": mid, "role": "assistant", "content": content}})

    def tool(self, tool_id, name, tool_input, output, is_error, new_turn=True):
        self.tool_calls += 1
        self.assistant([{"type": "tool_use", "id": tool_id, "name": name, "input": tool_input}], new_turn)
        self.events.append({"type": "user", "parent_tool_use_id": None, "message": {
            "role": "user", "content": [{"type": "tool_result", "tool_use_id": tool_id,
                                         "content": output if isinstance(output, str) else json.dumps(output),
                                         "is_error": bool(is_error)}]}})

    def envelope(self, reports_cost):
        model = self.model or "unknown"
        usage = {"input_tokens": self.tokens["input"], "output_tokens": self.tokens["output"],
                 "cache_read_input_tokens": self.tokens["cachedInput"],
                 "cache_creation_input_tokens": 0}
        result = {"type": "result", "subtype": "error" if self.error else "success",
                  "is_error": bool(self.error), "num_turns": self.turns, "usage": usage,
                  "modelUsage": {model: {"inputTokens": self.tokens["input"],
                                         "outputTokens": self.tokens["output"],
                                         "cacheReadInputTokens": self.tokens["cachedInput"],
                                         "cacheCreationInputTokens": 0,
                                         "costUSD": self.cost if reports_cost else None}},
                  "total_cost_usd": self.cost if reports_cost else None,
                  "agentDriver": self.agent, "toolCalls": self.tool_calls, "model": self.model}
        if self.error:
            result["result"] = self.error
        return result


def _normalize_codex(events, t):
    for event in events:
        kind = event.get("type")
        if kind == "thread.started":
            continue
        if kind in ("turn.failed", "error"):
            err = event.get("error") if isinstance(event.get("error"), dict) else event
            t.error = str(err.get("message") or err)
        if kind == "turn.completed":
            usage = event.get("usage") or {}
            t.tokens["input"] += int(usage.get("input_tokens") or 0)
            t.tokens["cachedInput"] += int(usage.get("cached_input_tokens") or 0)
            t.tokens["output"] += int(usage.get("output_tokens") or 0)
        if kind != "item.completed":
            continue
        item = event.get("item") or {}
        itype, iid = item.get("type") or item.get("item_type"), item.get("id")
        if itype == "agent_message":
            t.assistant([{"type": "text", "text": item.get("text", "")}])
        elif itype == "command_execution":
            t.tool(iid, "Bash", {"command": item.get("command", "")},
                   (item.get("aggregated_output") or "") + "\nExit code: %s" % item.get("exit_code"),
                   item.get("exit_code") not in (0, None) or item.get("status") == "failed")
        elif itype == "mcp_tool_call":
            t.tool(iid, "mcp__%s__%s" % (item.get("server"), item.get("tool")),
                   item.get("arguments") or {}, item.get("result") or item.get("error") or "",
                   item.get("status") == "failed")
        elif itype == "file_change":
            t.tool(iid, "Edit", {"changes": item.get("changes", [])}, item.get("status", ""),
                   item.get("status") == "failed")


def _normalize_gemini(events, t):
    pending = True
    for event in events:
        kind = event.get("type")
        if kind == "init":
            t.model = event.get("model") or t.model
        elif kind == "message" and event.get("role") == "assistant":
            t.assistant([{"type": "text", "text": event.get("content", "")}], new_turn=pending)
            pending = False
        elif kind == "tool_use":
            name = event.get("tool_name", "")
            params = event.get("parameters") or {}
            shell = name in ("run_shell_command", "shell")
            t._pending_tool = (event.get("tool_id"), "Bash" if shell else name,
                               {"command": params.get("command", "")} if shell else params, pending)
            pending = False
        elif kind == "tool_result":
            tool_id, name, tool_input, new_turn = getattr(t, "_pending_tool", (event.get("tool_id"), "?", {}, True))
            t.tool(tool_id, name, tool_input, event.get("output", ""), event.get("status") != "success",
                   new_turn)
            pending = True
        elif kind == "error":
            t.error = str(event.get("message") or event)
        elif kind == "result":
            stats = event.get("stats") or {}
            t.tokens["input"] = int(stats.get("input_tokens") or 0)
            t.tokens["cachedInput"] = int(stats.get("cached") or stats.get("cached_tokens") or 0)
            t.tokens["output"] = int(stats.get("output_tokens") or 0)
            if event.get("status") not in (None, "success"):
                t.error = t.error or str(event.get("error") or event.get("status"))


def _normalize_copilot(events, t, usage=None):
    results = {}
    for event in events:
        if event.get("type") == "tool.execution_complete":
            data = event.get("data") or {}
            results[data.get("toolCallId")] = data
    for event in events:
        kind, data = event.get("type"), event.get("data") or {}
        if kind == "session.model_change" or (kind == "assistant.usage" and data.get("model")):
            t.model = data.get("newModel") or data.get("model") or t.model
        if kind == "assistant.message":
            content = []
            if data.get("content"):
                content.append({"type": "text", "text": data["content"]})
            t.assistant(content)
            for request in data.get("toolRequests") or []:
                rid, name = request.get("toolCallId"), request.get("name", "")
                arguments = request.get("arguments") or {}
                done = results.get(rid) or {}
                result = done.get("result") or {}
                output = result.get("content") if isinstance(result, dict) else result
                t.tool(rid, "Bash" if name in ("bash", "shell") else name,
                       {"command": arguments.get("command", "")} if name in ("bash", "shell") else arguments,
                       output or "", done.get("success") is False, new_turn=False)
        elif kind == "assistant.usage" and usage is None:
            t.tokens["input"] += int(data.get("inputTokens") or 0)
            t.tokens["cachedInput"] += int(data.get("cacheReadTokens") or 0)
            t.tokens["output"] += int(data.get("outputTokens") or 0)
        elif kind in ("session.error", "error"):
            t.error = str(data.get("message") or event)
    if usage:
        for model, metrics in (usage.get("modelMetrics") or {}).items():
            tokens = metrics.get("usage") if isinstance(metrics.get("usage"), dict) else metrics
            t.model = t.model or model
            t.tokens["input"] += int(tokens.get("inputTokens") or 0)
            t.tokens["cachedInput"] += int(tokens.get("cacheReadTokens") or 0)
            t.tokens["output"] += int(tokens.get("outputTokens") or 0)


PRIMER_URI = "calor://primer"


def primer_reads(journal):
    """Primer-read events from the `calor` wrapper's server-side journal (any agent).

    A read is `resources/read` of calor://primer, a `calor_help` tool call, or the CLI
    `calor primer` command. Returns {"read": bool|None, "first": ts|None, "count": n}."""
    path = Path(journal) if journal else None
    if path is None or not path.is_file():
        return {"read": None, "first": None, "count": 0, "source": "no-journal"}
    reads = []
    for event in _read_jsonl(path):
        if event.get("kind") == "start" and (event.get("argv") or [None])[0] == "primer":
            reads.append(event.get("time"))
        if event.get("kind") != "request":
            continue
        try:
            request = json.loads(event.get("line") or "")
        except ValueError:
            continue
        params = request.get("params") or {}
        if ((request.get("method") == "resources/read" and params.get("uri") == PRIMER_URI)
                or (request.get("method") == "tools/call" and params.get("name") == "calor_help")):
            reads.append(event.get("time"))
    return {"read": bool(reads), "first": reads[0] if reads else None, "count": len(reads),
            "source": "calor-wrapper-journal"}


def normalize(name, raw, out_dir, usage_file=None, journal=None):
    d = driver(name)
    out = Path(out_dir)
    events = _read_jsonl(raw)
    t = Transcript(name)
    if name == "codex":
        _normalize_codex(events, t)
    elif name == "gemini":
        _normalize_gemini(events, t)
    elif name == "copilot":
        usage = None
        if usage_file and Path(usage_file).is_file():
            usage = json.loads(Path(usage_file).read_text(encoding="utf-8"))
        _normalize_copilot(events, t, usage)
    else:
        raise Refusal("claude output is the transcript; it needs no normalisation")
    envelope = t.envelope(d["reportsCost"])
    envelope["primerRead"] = primer_reads(journal)
    with open(out / "transcript.jsonl", "w", encoding="utf-8") as fh:
        for event in t.events + [envelope]:
            fh.write(json.dumps(event, sort_keys=True) + "\n")
    (out / "agent.json").write_text(json.dumps(envelope, sort_keys=True) + "\n", encoding="utf-8")
    return {"turns": t.turns, "toolCalls": t.tool_calls, "tokens": t.tokens, "costUsd": envelope["total_cost_usd"],
            "model": t.model, "error": t.error, "primerRead": envelope["primerRead"]}


# ---------------------------------------------------------------------------
# Committing transcripts; write blocks without hooks
# ---------------------------------------------------------------------------
SESSION_KEYS = ("session_id", "sessionId", "thread_id", "threadId", "conversation_id", "uuid")
UUID_RE = re.compile(r"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", re.I)


def sanitize_text(text, paths=()):
    for path in sorted(set(paths) | {os.path.expanduser("~")}, key=len, reverse=True):
        if path and path != "/":
            text = text.replace(path, "<path>")
    text = UUID_RE.sub("<id>", text)
    for key in SESSION_KEYS:
        text = re.sub(r'("%s"\s*:\s*)"[^"]*"' % key, r'\1"<id>"', text)
    return text


def post_run_check(name, src, pattern=None, excludes=("obj", "bin")):
    """For clients without a write hook: the declared-done tree must not hold files the
    harness blocks (generated sources). Returns the invalid reason or None."""
    if driver(name)["writeBlocks"] == "hook" or not pattern:
        return None
    regex = re.compile(pattern)
    for path in sorted(Path(src).rglob("*")):
        rel = path.relative_to(src)
        if path.is_file() and not (set(excludes) & set(rel.parts)) and regex.search("/" + rel.as_posix()):
            return "write-block: %s wrote %s, which the harness blocks" % (driver(name)["label"], rel)
    return None


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    sub = parser.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("describe"); p.add_argument("agent")
    p = sub.add_parser("argv"); p.add_argument("agent"); p.add_argument("--prompt-file", required=True)
    p.add_argument("--model"); p.add_argument("--mcp-config"); p.add_argument("--usage-file")
    p.add_argument("--budget"); p.add_argument("--isolated", action="store_true"); p.add_argument("--effort")
    p = sub.add_parser("isolation"); p.add_argument("agent")
    p = sub.add_parser("environment"); p.add_argument("agent"); p.add_argument("config_dir")
    p.add_argument("--workspace")
    p = sub.add_parser("admit"); p.add_argument("agent"); p.add_argument("--env-json")
    p = sub.add_parser("normalize"); p.add_argument("agent"); p.add_argument("raw"); p.add_argument("out")
    p.add_argument("--usage-file"); p.add_argument("--journal")
    p = sub.add_parser("sanitize"); p.add_argument("file"); p.add_argument("--path", action="append", default=[])
    p = sub.add_parser("post-run-check"); p.add_argument("agent"); p.add_argument("src")
    p.add_argument("--pattern"); p.add_argument("--exclude", action="append")
    p = sub.add_parser("version"); p.add_argument("agent")
    p = sub.add_parser("names")
    args = parser.parse_args(argv)
    try:
        if args.cmd == "describe":
            result = driver(args.agent)
        elif args.cmd == "argv":
            result = build_argv(args.agent, Path(args.prompt_file).read_text(encoding="utf-8").rstrip("\n"),
                                args.model, args.mcp_config, args.usage_file, args.budget, args.isolated,
                                args.effort)
        elif args.cmd == "isolation":
            result = isolation(args.agent)
        elif args.cmd == "environment":
            result = client_environment(args.agent, args.config_dir, args.workspace)
        elif args.cmd == "admit":
            env = json.loads(Path(args.env_json).read_text()) if args.env_json else None
            result = admit(args.agent, env)
        elif args.cmd == "normalize":
            result = normalize(args.agent, args.raw, args.out, args.usage_file, args.journal)
        elif args.cmd == "sanitize":
            path = Path(args.file)
            path.write_text(sanitize_text(path.read_text(encoding="utf-8"), args.path), encoding="utf-8")
            result = {"sanitized": str(path)}
        elif args.cmd == "post-run-check":
            reason = post_run_check(args.agent, args.src, args.pattern, args.exclude or ("obj", "bin"))
            if reason:
                print(reason)
                return 1
            return 0
        elif args.cmd == "version":
            result = {"agent": args.agent, "version": version(args.agent)}
        else:
            result = sorted(DRIVERS)
    except (OSError, ValueError, KeyError) as exc:
        sys.stderr.write("agent driver refused: %s\n" % exc)
        return 3
    json.dump(result, sys.stdout, sort_keys=True)
    sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
