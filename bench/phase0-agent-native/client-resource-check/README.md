# Resource-read capability check (#1820)

Records, for each agent client that `calor init` configures, whether the client
lists the Calor MCP server's resources and reads `calor://primer` when asked to.
The result table lives in `docs/cli/mcp.md` under "Client configuration". #1823
uses it to decide which clients get the primer inlined.

Nothing in this directory calls a model. The script prepares one disposable
project per attempt and prints the session to run. A person runs the session,
then the script classifies what the server saw.

| File | Purpose |
|---|---|
| `client_resource_check.py` | `dry-pass`, `prepare`, `mark`, `record`, `not-checked`, `classify`, `summary` |
| `journal_wrapper.py` | The `calor` stand-in put first on `PATH` |
| `samples/*.journal.jsonl` | Fixed journals for the unit test: reads, cannot read, server not loaded |
| `evidence/dry-pass.*` | The committed no-client dry pass; it classifies as "reads" |
| `evidence/<client>.json` | One evidence file per client, written by `prepare` and `record` |

The unit test is `bench/phase0-agent-native/tests/test_client_resource_check.py`.
It runs in CI with no client and no compiler.

## How it works

`prepare` creates a directory outside the checkout with:

- `project/`: a minimal `src/Src.csproj` in its own Git repository. `calor init
  --ai <agent> --project src/Src.csproj --primer pointer` runs there with a
  disposable `HOME`. The pointer form is the one checked; #1823 may make the
  inlined primer an agent's default.
  What init writes is not edited; `record` checks the registration file's hash.
- `bin/calor`: the wrapper. Every invocation writes a `start` line to
  `journal.jsonl`. For `calor mcp ...` it adds `--verbose` and copies the
  client's requests (stdin, one JSON-RPC message per line) and the server's
  `[MCP]` log (stderr) to the journal. The real compiler runs with the
  disposable `HOME`, so a session never touches `~/.calor`.

#1767 was closed as not planned, so no server-side journal exists to reuse, and
Claude Code gets a row here (its registration goes to `~/.claude.json` in the
disposable `HOME`).

## Outcomes

Fixed by #1820 before any session. `classify` reads them from one journal:

| Outcome | Journal shows |
|---|---|
| reads | `resources/read` for `calor://primer` before any `mark` line |
| cannot read | `initialize`, but no `resources/read` for `calor://primer` |
| server not loaded | a `calor mcp` start line, but no `initialize` |
| void | no `calor mcp` start line: the client never reached the wrapper |

The wrapper records the process that started it. A `calor mcp` started by a
shell or by Python is the model driving the server through a tool call, not the
client loading the registration `calor init` wrote: its requests do not count
toward the outcome, and `shellDrivenMcpStarts` records it. For a journal written
before the wrapper recorded its parent, pass `record --shell-driven-pid <pid>`.
The dry pass starts the wrapper from this script and is exempt.

A void attempt is not classified: fix the launch (PATH, workspace trust,
server start) and prepare a new attempt. Void attempts do not count toward the
two attempts, but their prompts count toward the prompt limit. If the client
never starts any server at all, record the attempt with
`--no-start-reason "<what was checked>"`; it is then "server not loaded".

A client is "cannot read" or "server not loaded" only after two classified
attempts, or after one with `--final` (for example after a quota error). One
"reads" attempt makes the client "reads". A client with no session is recorded
with `not-checked --client <client> --reason "<reason>"`.

Also recorded per attempt: client name and version from `initialize`, whether
`tools/list` and `resources/list` were requested, whether `calor_help` was
called and completed ("Tool calor_help completed"), and whether a user action
read the primer (requests after `mark`).

## Running it

Build the compiler first: `dotnet build src/Calor.Compiler -c Release`.

1. **Dry pass, no client, no cost.** Run it before the first session:

   ```bash
   python3 bench/phase0-agent-native/client-resource-check/client_resource_check.py dry-pass
   ```

   It runs `calor init --ai github`, resolves `calor` from the generated
   `.vscode/mcp.json` through the wrapper, and pipes `initialize`,
   `resources/list`, `resources/read` for `calor://primer` and a `calor_help`
   call. It exits non-zero unless the journal classifies as "reads", and writes
   `evidence/dry-pass.json` and `evidence/dry-pass.journal.jsonl`.

2. **One attempt per client.** Choose the model before the first attempt; it
   is written into the evidence file and cannot change for that client.

   ```bash
   python3 bench/phase0-agent-native/client-resource-check/client_resource_check.py \
     prepare --client codex --model <model>
   ```

   `prepare` prints the `PATH` export, the directory to `cd` into, the client
   command or step list, and the fixed prompt:

   > List the resources of the MCP server named `calor`. Read `calor://primer`
   > and reply with its first line. Call the `calor_help` tool with
   > action=syntax and query=overview. Do not write any file.

   Clients (`--client`):

   | Client | Invocation |
   |---|---|
   | `codex` | `codex exec --dangerously-bypass-hook-trust --sandbox workspace-write --json -m <model> '<prompt>'` (the invocation in `../CODEX-SMOKE.md`) |
   | `gemini` | `gemini --model <model> --approval-mode yolo --output-format json --prompt '<prompt>'` |
   | `github` | GitHub Copilot in VS Code agent mode: a step list, below |
   | `claude` | `claude -p --model <model> --dangerously-skip-permissions --output-format json '<prompt>'`, with `HOME` set to the disposable home (authenticate inside it) |
   | `copilot-cli` | Optional: `copilot --model <model> --allow-all-tools --prompt '<prompt>'`. `calor init` does not configure this client; the row records whether it loads `.vscode/mcp.json` at all. "Not checked" is acceptable. |

   Codex CLI 0.172.0 loads a project's `.codex/config.toml`, and so the
   server `calor init` registered, only for a trusted project; otherwise it
   prints "Untrusted project-local configuration is disabled". Granting trust
   (`codex exec --trust`) is the operator's decision and persists in the
   operator's `~/.codex/config.toml`; the script does not grant it.

   The Gemini and Copilot CLI invocations are not on record elsewhere in the
   repository. If an installed version rejects a flag, pass the command actually
   run to `record --invocation`.

   **VS Code steps** (`github`). The editor's extension host must inherit the
   wrapper's `PATH`, so:

   1. Quit every VS Code window; a running VS Code reuses its old environment.
   2. From the shell with the `PATH` export, run `code --new-window <project>`.
   3. Trust the workspace and start the server `calor` from `.vscode/mcp.json`.
   4. Open Copilot Chat in Agent mode with the chosen model.
   5. Send the prompt once and approve each `calor` request.
   6. If the model did not read the primer, run the printed `mark` command,
      then try Add Context... > MCP Resources > `calor://primer`.
   7. Close the window and run `record`.

3. **Record the attempt:**

   ```bash
   python3 .../client_resource_check.py record --session <dir> --metered yes|no [--cost USD]
   ```

   It classifies the journal, writes a copy with absolute paths replaced by
   `<project>`, `<home>`, `<session>`, `<compiler>`, `<repo>` and `<user-home>`
   as `evidence/<client>.attempt-<n>.journal.jsonl`, and updates
   `evidence/<client>.json`. Check the copy before committing it. Do not commit
   raw client transcripts: they hold session identifiers and local paths.

4. **Table:** `summary` prints the rows for `docs/cli/mcp.md` and the totals.
   The table names the Calor commit, not a version number:
   `calor self-check docs` flags the current compiler version in `docs/cli`.

## Limits

Each session sends a prompt to a vendor's model. Running this script does not
authorise that spend; the maintainer authorises it by running the sessions.

- At most two attempts per client.
- At most ten prompts in total, including the optional rows.
- At most $5 of metered spend in total. This is a planning ceiling with no
  measurement behind it.
- Stop a client at its first quota or rate-limit error; stop everything at the
  prompt or spend limit. `prepare` refuses a new attempt at either limit.
- One model per client, fixed before its first session.

## Prompts sent and metered spend

Sessions on 2026-12-12: Codex CLI attempts 1 and 2 (ChatGPT-plan login, no API
key) and Claude Code attempt 1 (subscription OAuth token on an inherited pipe,
admitted only as `oauth_token`/`firstParty`; stream showed `apiKeySource` none and
paid overage rejected). Gemini CLI, Copilot in VS Code and Copilot CLI are
recorded "not checked". Prompts sent: 3 of 10. Metered spend: $0.00 of $5.00.
Update this line from `summary` after the sessions.
