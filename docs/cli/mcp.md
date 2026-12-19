---
layout: default
title: mcp
parent: CLI Reference
nav_order: 11
permalink: /cli/mcp/
---

# calor mcp

Start the Model Context Protocol server for coding agents.

```bash
calor mcp --stdio --root /absolute/project/path
```

The server communicates over stdio. Pin `--root` in harnesses and CI: it confines
project sessions, file writes and project-index queries. Without it, write
confinement falls back to the server's working directory. It does **not** sandbox
test execution.

## Options

| Option | Default | Description |
|:-------|:--------|:------------|
| `--stdio` | `true` | Communicate over standard input/output |
| `--verbose`, `-v` | `false` | Write debug logs to stderr |
| `--root` | Working directory | Root for project sessions, writes and index queries |

## Available tools

The server registers **19 tools**. Discover their current input schemas with
`tools/list`; the names below are registered tools, not historical aliases.

| Tool | Purpose and selectors |
|:-----|:----------------------|
| `calor_compile` | Compile Calor to C#; optional verification, analysis and safe diagnostic fixes |
| `calor_verify` | Verify contracts with Z3; preserve each reported proof status |
| `calor_check` | `action`: `diagnose`, `lint`, `typecheck`, `validate`, `loop` |
| `calor_analyze` | `action`: `security`, `assess`, `minimize` |
| `calor_convert` | `mode`: `convert`, `validate`, `roundtrip`, `assess` |
| `calor_batch` | `action`: `convert`, `analyze`, `compile`; conversion `mode`: `standard`, `interop` |
| `calor_help` | `action`: `syntax`, `features`, `error`, `example`, `primer` |
| `calor_navigate` | `action`: `definition`, `references`, `find`, `info`, `scope` |
| `calor_structure` | `action`: `outline`, `callgraph`, `impact` |
| `calor_query` | Project-index `facet`: `callers`, `callees`, `impact`, `effects` |
| `calor_edit_preview` | Preview an edit with compile, contract, effect and reference checks |
| `calor_format` | `action`: `format`, `ids`; `ids` returns project-aware identity guidance, not assignment |
| `calor_session_open` | Open a project session for cross-file checks |
| `calor_session_close` | Release a project session |
| `calor_file_write` | Confined, checked operations; `action`: `write`, `rename`, `move` |
| `calor_refine` | `action`: `obligations`, `bounds`, `diagnose`, `guards`, `fixes`, `types` |
| `calor_fix` | Return source repaired by compiler-authorized safe diagnostic patches; never writes |
| `calor_migrate` | Project pipeline; `phase`: `assess`, `convert`, `compile`, `fix`, `full`; can write files |
| `calor_self_test` | Run compiler self-tests against embedded golden files |

Older one-purpose tool names are not aliases. For example, use
`calor_check action=typecheck`, `calor_navigate action=definition`, or
`calor_help action=syntax`, not the former standalone tools.

## Compile, diagnose and repair

Compilation-backed tools default to the System-only project context, not the
full SDK namespace set. `calor_compile` accepts
`"options": {"implicitSystem": false}` for standalone validation.
`calor_convert`, `calor_check`, `calor_verify`, `calor_analyze`, `calor_refine`,
`calor_fix`, `calor_batch` and `calor_migrate` accept top-level
`"implicitSystem": false`. Conversion uses the same choice for original C#
binding and emitted C# validation. Parse-only navigation/preview operations do
not perform downstream C# validation.

This setting never rewrites preserved text or relaxes effect checks.
`CS0104` reports ambiguous short names; aliases and fully qualified names remain
escape hatches. A saved C# output needs the same context in its real project.
See [compilation-context imports](../semantics/dotnet-backend.md#compilation-context-imports)
for project, CLI, low-level API and LSP/editor policy.

Requests use current native Calor: lowercase declarations, ordinary constructor
calls, infix expressions and indentation. Declaration IDs belong in
`.calor/ids.json`, not source.

```json
{"name":"calor_compile","arguments":{"source":"module Calc\n  func Add (int:x, int:y) → int\n    !\n    return x + y\n"}}
```

```json
{"name":"calor_check","arguments":{"action":"diagnose","source":"module Calc\n  func Add (int:x, int:y) → int\n    !\n    return x + y\n","apply":true}}
```

`diagnose` returns `success`, counts, shared diagnostic entries and optional
common-mistake hints. With `apply: true`, it also returns `fixedSource` and
`fixesApplied`. All diagnostics and `isError` describe the freshly checked source.
`calor_compile options.autoFix` and `calor_fix` use the same safe-patch machinery.

```json
{"name":"calor_fix","arguments":{"source":"module Calc\n    func Add (int:x, int:y) → int\n        !\n        return x + y\n","errors":["safe_diagnostics"]}}
```

`calor_fix` returns `success`, `fixedSource`, `wasModified`, `fixCount`,
`diagnostics`, and, when patches were applied, `fixes` as diagnostic-description
strings. `fixCount` counts edits, not descriptions. Up to three patch batches
are applied, with a fresh compilation after each. `filePath` supplies diagnostic
source context or reads a file when `source` is absent; the tool never saves it.
If errors remain, `success` is false and `isError` is true even when no fix exists.

Only patches marked `isSafeToApply` by the compiler are applied. Invalid spans,
overlapping edits and cross-file patches fail explicitly. Guessed constructor
types, fuzzy names, effect-contract changes and ambiguous indentation are not
automatic repairs. Strings, comments and counted raw C# payloads are not searched
and rewritten as source syntax. Valid `new object()` calls remain unchanged.

The `new_object` rule is retired and rejected. The `id_conflicts` rule is also
rejected: these tools never rename declarations or call targets, or alter
sidecar identities. For persisted identities, use
`calor ids sync PROJECT --register FILE` and `calor ids check FILE`.
`calor_format action=ids` returns this guidance as an error, not a passed check.

Migration's standalone `fix` phase and the `full` pipeline use the same
compiler-authorized patches with their existing migration compilation policy.
They write only when the repaired file compiles. Unresolved errors are reported
as failures, including when no safe patch exists; failed candidates leave the
file unchanged and report zero persisted fixes. A successful per-file fix is
not a project-wide build or contract proof.

## Build, test and verify in one call

```json
{"name":"calor_check","arguments":{"action":"loop","path":"/absolute/source/directory","timeoutSeconds":600,"verificationTimeoutMs":5000}}
```

`loop` requires `path`, not `source`. It returns the same failure-only result as
[`calor check`](/calor/cli/#single-call-validation), without applying fixes.
Missing tests and non-proven contracts are not success.

**Use trusted inputs.** This action executes arbitrary tests with your
permissions and may restore NuGet packages. `calor_check` advertises neither
read-only nor idempotent behavior. Listing tools or inspecting schemas does not
execute tests. `--root` does not sandbox them.

## Analysis and migration

```json
{"name":"calor_analyze","arguments":{"action":"assess","source":"public class Counter { public int Next(int x) => x + 1; }"}}
```

`assess` scores C# migration potential; it does not prove a conversion is correct.
`security` analyzes Calor for bug patterns, dataflow and taint issues.
`minimize` accepts Calor `source` containing converter-owned C# frames, a
`filePath`, or raw `csharpCode`. It reports possible native constructs.
Its `calorEquivalent` values are current syntax templates from the shared teaching
reference, not literal replacement patches. Preserve modifiers, constructor
selection, effects and metadata; convert the original C# and check the result.
Unsupported shapes may still require exact converter-owned C# preservation.

`calor_convert` converts C# to Calor. Use `mode=validate` for conversion followed
by validation, `mode=roundtrip` for round-trip checking, or `mode=assess` for
convertibility scoring. `conversionMode` is a separate `standard`/`interop`
selector. These are not retired standalone tool names.

Conversion results distinguish `interop`, `rescue`, `passthrough`, `lossy` and
`dropped` paths. Read each path's outcome and diagnostics rather than treating
written output as a passed build. `calor_convert` does not rescue round-trip
failures by default; `passthroughOnError` opts into preservation.
`calor_batch` and `calor_migrate` do not rescue project round-trip failures.
See the [conversion reference](/calor/cli/convert/) for result fields and defaults.

## Proof and bounds limitations

Verification distinguishes `proven`, `refuted`, `assumed`, `unknown`, `timeout`,
`unsupported` and `unavailable`. Only `proven` is proof. Missing metadata or
source context must not be interpreted as purity or safety.

When a proof depends on a modeled form that still requires a runtime guard,
`calor_refine action=obligations` reports `elision_held: true` and
`display_status: proven (elision held)`. The obligation still counts as
`Discharged` and `proof_status` stays `proven`. These fields describe a
proof-model hold, not other reasons to keep guards such as `--keep-proven-guards`.
When present, `model_dependencies` lists the forms used by the proof, with
`form`, `introducedIn` (when known), and `elisionHeld`.

`calor_refine action=bounds` currently checks only its supported indexed sites.
Its `safe: true` field is **not** proof that every array access is safe: an empty
site set or failed compilation can still return that value. Check compilation,
site coverage and per-site outcomes separately. Unknown or unsupported cases
remain unproven.

## Examples-first help and resources

```json
{"name":"calor_help","arguments":{"query":"dictionary"}}
```

`syntax` is the default action; `feature` aliases `query`. The result contains
at most two closest complete programs from the canonical teaching reference,
with `programId`, exact `calor` source and C# context. `construct`, `calorSyntax`
and `description` retain syntax guidance and caveats. Lookup does not execute
code. The two-example bound is not a measured token budget.

Unknown topics and known topics without a canonical executable example return
`found: false` and an empty `examples` array. Use `action=features` for conversion
capabilities; preserved C# is not native authoring syntax.
`query=overview` and `query=reference` return prose in `sections`.
`{"action":"primer"}` needs no query and returns the same plain text as the
`calor://primer` resource and the standalone `calor primer` command.

| Resource | Content |
|:---------|:--------|
| `calor://reference` | Complete generated current-language reference |
| `calor://primer` | Fixed subset of complete examples and common mistakes |
| `calor://syntax-reference` | Syntax lookup and LSP hover metadata |
| `calor://tags` | Current construct syntax and delimiter guidance |
| `calor://type-mappings` | C# and Calor type mappings |
| `calor://effects` | Effect-code examples |
| `calor://id-prefixes` | Tooling-owned identity guidance; source ID prefixes are retired |
| `calor://workflows` | Agent editing workflows |

### Example bank

`{"action":"example","list":true}` lists every program in the example bank:
its `id`, `title`, `shape` and `constructs`, plus `starter`, the id of the
program `calor init --starter` writes. `{"action":"example","name":"bank_todo_file"}`
returns one program: its exact `calor` source and either its `expectations`
(a call with its arguments and the expected return value, exception type or
console output) or a one-line `cannotRun` reason. A `name` that is not an id
is matched word by word against ids, titles, lookup queries and shapes. One
match returns that program; several return a list.

The bank holds 104 programs. 88 are the teaching programs, including the test example that
the full reference does not render.
16 are whole-task programs of 20 to 60 lines, two for each task shape:
`file-journal`, `delimited-text`, `integer-rules`, `array-window`, `keyed-state`,
`class-state`, `async-io` and `match-enum`. A program that shows one construct
rather than a task has the shape `construct-only`. The whole-task programs are
served only on request. None of them is rendered into `calor://reference`.

Every program has a lookup query, a task phrased in words. `action=syntax` returns
a bank program first, with its `shape`, when the query is that program's lookup
query. It also does so when a query of three or more significant words shares at
least three of them, and at least half, with the program's lookup query and title.
Ties prefer programs that demonstrate the best-matching construct. A query that
names a construct or keyword, such as `dictionary`, keeps the construct lookup
described above. The response still holds at most two programs.

CI holds every bank program to four checks. It compiles to valid C#. It runs
against each recorded expectation, or carries a `cannotRun` reason. It passes
`calor format --check` and `calor lint --check` unchanged. It shares fewer than
two function names with any benchmark pair's reference solution, so no example
is the answer to an evaluation task. The ten code-generation scenarios that
`action=example` returned before 0.33 remain `calor self-test` fixtures.

`src/Calor.Compiler/Resources/Teaching/reference.json` authors the generated
teaching resources, and `src/Calor.Compiler/Resources/Teaching/example-bank.json`
authors the bank index and the bank-only programs.
`calor self-check docs --teaching-only --fix` regenerates both;
without `--fix`, it rejects stale output.
`CALOR_REFERENCE_FILE` overrides only explicit full-reference requests.
It cannot inject examples into normal topic lookup.

## Client configuration

Configure an MCP client to launch the tool over stdio. For example, a Claude
Desktop configuration can contain:

```json
{
  "mcpServers": {
    "calor": {
      "command": "calor",
      "args": ["mcp", "--stdio", "--root", "/absolute/project/path"]
    }
  }
}
```

For VS Code, use the same entry under `servers` in `.vscode/mcp.json`.

### What `calor init` registers, per client

Each row names the file `calor init --ai <agent>` writes and the recorded
`initialize` request that `McpClientCompatibilityTests` replays against a real
`calor mcp --stdio` process (#1652). A fixture's `source` field says whether it was
recorded from the client, built from the client's installed source, or built
from documentation.

| Client | `--ai` | Registration written | Handshake fixture | Known limits |
|---|---|---|---|---|
| Claude Code 2.1.326 | `claude` | `~/.claude.json`, under the project's entry | [recorded](https://github.com/juanmicrosoft/calor/blob/main/tests/TestData/Mcp/ClientHandshakes/claude-code.json) from `claude mcp list` (no model call); [#1820 session](https://github.com/juanmicrosoft/calor/blob/main/bench/phase0-agent-native/client-resource-check/evidence/claude.attempt-1.journal.jsonl) lists the tools and gets a `calor_help` result | Sends `server/discover` first and falls back to `initialize` on the error. Schema limits below. |
| Codex CLI 0.172.0 | `codex` | `.codex/config.toml` | [recorded](https://github.com/juanmicrosoft/calor/blob/main/tests/TestData/Mcp/ClientHandshakes/codex.json) from one `codex exec` session; [#1820 session](https://github.com/juanmicrosoft/calor/blob/main/bench/phase0-agent-native/client-resource-check/evidence/codex.attempt-2.journal.jsonl) lists the tools and gets a `calor_help` result | Ignores the project's `.codex/config.toml` until the project is trusted (`codex exec --trust`). |
| Gemini CLI 0.73.0 | `gemini` | `.gemini/settings.json` | [built from the client's installed source](https://github.com/juanmicrosoft/calor/blob/main/tests/TestData/Mcp/ClientHandshakes/gemini-cli.json) | Disables the stdio server of an untrusted folder. No session recorded. |
| GitHub Copilot in VS Code agent mode | `github` | `.vscode/mcp.json` | [built from documentation](https://github.com/juanmicrosoft/calor/blob/main/tests/TestData/Mcp/ClientHandshakes/vscode-copilot.json) | No session recorded. GitHub Copilot CLI reads `.mcp.json` or `.github/mcp.json`, not `.vscode/mcp.json`, and passes server instructions to the model only for allowlisted servers. |

### Tool schema limits by client

A lint checks every tool's `inputSchema` against each client's sourced rules:
the tool-name pattern of the client's model API, an `object` input schema
([MCP tools](https://modelcontextprotocol.io/specification/2025-06-18/server/tools)),
Gemini's parameter-name pattern, and the 128-tool limits of Gemini and VS Code.
These findings are the known limits:

| Client | Tool | Rule | Source |
|---|---|---|---|
| Claude Code | `calor_check` | `anthropic-top-level-combiner` | [Messages API rejection reported in opencode#38616](https://github.com/anomalyco/opencode/issues/38616) |
| Claude Code | `calor_file_write` | `anthropic-top-level-combiner` | [Messages API rejection reported in opencode#38616](https://github.com/anomalyco/opencode/issues/38616) |

`calor_check` has a top-level `anyOf` and `calor_file_write` a top-level `allOf`.
The Anthropic Messages API is reported to reject a tool `input_schema` with a
top-level `anyOf`, `oneOf` or `allOf`. Claude Code 2.1.326 lists both tools. Whether
it rewrites them before calling the API is not verified. A client that forwards
MCP schemas to the Messages API unchanged may fail on them. The server checks
these requirements itself, so the combiners only document them.

### Resource reads by client

Can each client that `calor init` configures list MCP resources and read
`calor://primer` when asked to? Each row is one short session per client, run
with the script in `bench/phase0-agent-native/client-resource-check/` (#1820).
The Copilot client checked is GitHub Copilot in VS Code agent mode, which reads
the `.vscode/mcp.json` that `calor init --ai github` writes. "Pending" means the
client has no outcome yet; the Limits column says why.

| Client | Version | Date | Calor commit | Outcome | Limits |
|---|---|---|---|---|---|
| Codex CLI | 0.172.0 | 2026-12-12 | `f2de281077d3` | reads | Codex ignores the `.codex/config.toml` that `calor init` writes until the project is trusted. Attempt 1 (untrusted) did not load the server; the model then started `calor mcp` from a shell, which the check does not count. Attempt 2 trusted only the disposable project (`codex exec --trust`); the entry was removed afterwards. |
| Gemini CLI | | 2026-12-12 | | not checked | No unattended subscription login on the checking host, and only $0 runs were allowed. Gemini CLI 0.73.0 also disables a project stdio server until the folder is trusted. |
| GitHub Copilot in VS Code agent mode | | 2026-12-12 | | not checked | VS Code is not installed on the checking host; the session needs an operator in the editor. |
| Claude Code | 2.1.326 | 2026-12-12 | `f2de281077d3` | reads | |
| GitHub Copilot CLI (optional) | 1.0.124 | 2026-12-12 | | not checked | Premium requests may bill, and only $0 runs were allowed. It reads `.mcp.json` or `.github/mcp.json`, not the `.vscode/mcp.json` that `calor init` writes. |

Outcomes: **reads** (the client read `calor://primer` after the prompt alone),
**cannot read** (the server initialized, but no read in two attempts),
**server not loaded** (the registration `calor init` wrote was not picked up),
**not checked** (no session, with the reason under Limits).

## Protocol

The server implements MCP `2025-03-26` over stdio with newline-delimited JSON
(one JSON-RPC message per line), not Content-Length headers.
It supports initialization, tool discovery/calls, resource discovery/reads,
prompt discovery/reads and ping. Tool calls use their registered input schemas;
diagnostic-producing results embed shared
[diagnostic envelope entries](/calor/cli/envelope-schema/) inside tool-specific
result objects. An MCP result is not automatically a CLI command envelope.
