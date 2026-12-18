---
layout: default
title: Structured Output
parent: CLI Reference
nav_order: 15
permalink: /cli/structured-output/
---

# Structured Diagnostic Output (`--format json|sarif`)

The root compile command (`calor --input …`) and `calor lint` support a
`--format` option that switches diagnostic output from human-readable text to a
machine-readable document on **stdout**:

```bash
calor --input file.calr --format json     # unified JSON schema (below)
calor --input file.calr --format sarif    # SARIF 2.1.0
calor lint file.calr --format json        # lint findings in the same schema
```

| Value | Output |
|:------|:-------|
| `text` (default) | Human-readable diagnostics on **stderr**; nothing structured on stdout |
| `json` | Unified JSON diagnostic document on **stdout** |
| `sarif` | [SARIF 2.1.0](https://docs.oasis-open.org/sarif/sarif/v2.1.0/sarif-v2.1.0.html) log on **stdout** |

On the root command `--format` has the short alias `-f`. On `calor lint` there
is **no short alias** — `-f` means `--fix` there; spell out `--format`.

## Default text

Each diagnostic occupies one line: `file:line:col code short-message`.
Warnings and informational diagnostics prefix the message with `warning:` or
`info:`; errors have no extra prefix. A missing file is printed as `<input>`.
Embedded line breaks are escaped, not dropped. Unknown codes and unrecognized
message shapes retain their full message rather than being truncated.

Common verbose diagnostics have authored short summaries. Use MCP
`calor_help` with `{"action":"error","error":"Calor0425"}` for the explanation;
JSON and SARIF retain the original full message and structured verification
payload. A non-verbose clean compile prints one status line for the whole file
set, including cached files.

## Output-stream contract

In a structured format (`json` or `sarif`):

- **stdout carries exactly one parseable document** — nothing else. Verbose
  phase messages (`--verbose`), status lines ("Compilation successful: …"),
  and other human-oriented output are routed to **stderr**.
- **A document is always emitted**, including early-exit error paths that never
  reach the compiler pipeline: a missing `--input` file, an invalid argument
  combination, an unhandled crash, a `lint` target that doesn't exist or isn't
  a `.calr` file. These paths inject CLI-level diagnostics (`Calor1300`–`Calor1399`)
  into the document so `calor … --format json | jq .` never fails to parse.
- All severities are serialized, including `info`. Text mode prints the same
  set of diagnostics (to stderr), so text and structured output never disagree
  about what was reported.

### Streaming commands: NDJSON

Single-shot commands emit one (pretty-printed) document per process. Streaming
commands — currently [`calor watch`](/calor/cli/watch/) with `--format json` —
emit **one compact JSON document per line** on stdout (NDJSON), one line per
rebuild, using the same JSON schema below. Compact means no embedded newlines,
so consumers split the stream on `\n` and parse each line independently:

```bash
calor watch src/ --format json | jq -c .summary   # jq handles NDJSON natively
```

A line is emitted for every rebuild, including clean and crashed ones, so line
count always equals rebuild count. `watch` does not support `sarif` (SARIF has
no streaming form). Human-oriented status stays on stderr, as above.

## JSON schema

```json
{
  "version": "2.0",
  "diagnostics": [
    {
      "code": "Calor0250",
      "message": "Binding 'x' requires a type or an initializer",
      "severity": "error",
      "location": {
        "file": "/abs/path/broken.calr",
        "line": 3,
        "column": 5,
        "length": 4
      },
      "suggestion": "Change 'wrong' to 'right'",
      "fix": {
        "description": "Change 'wrong' to 'right'",
        "edits": [
          {
            "filePath": "/abs/path/broken.calr",
            "startLine": 4, "startColumn": 7,
            "endLine": 4, "endColumn": 12,
            "newText": "right"
          }
        ]
      }
    }
  ],
  "summary": { "total": 1, "errors": 1, "warnings": 0, "info": 0 }
}
```

Field notes:

- `version` — schema version of this document, currently `"1.1"`. The
  normative schema definition, the `declarationId` and `verification` fields
  added in 1.1, and the full command/tool denominator live in the
  [Envelope Schema](/calor/cli/envelope-schema/) document.
- `diagnostics[]` — one entry per diagnostic, aggregated across all input files.
  - `code` — stable `CalorNNNN` diagnostic code (see the band table below).
  - `severity` — `"error"`, `"warning"`, or `"info"`.
  - `location.file` — may be `null` for diagnostics without a file (e.g. some
    usage errors); `line`/`column` are 1-based; `length` is the span length in
    characters.
  - `declarationId` — nearest enclosing declaration ID (e.g. `f001`); null
    when IDs are absent or the position precedes any declaration.
  - `verification` — contract diagnostics only: choke-point proof outcome with
    the closed `proven|refuted|unknown|timeout|unsupported` status vocabulary
    and the structured counterexample model on `refuted`.
  - `suggestion` / `fix` — present only when the compiler attaches a suggested
    fix. `fix.edits[]` are machine-applicable text edits (1-based line/column,
    end-exclusive replace of the region with `newText`). `fix.isSafeToApply`
    identifies deterministic patches; `false` means a suggestion requiring
    review. CLI `calor fix --apply` and MCP `calor_check` with `apply: true`
    apply only safe patches, then report a fresh diagnosis.
- `summary` — counts over `diagnostics[]`; `total` always equals the array length.

Fields that are `null` are omitted from the serialized output.

## SARIF mapping

`--format sarif` emits a SARIF 2.1.0 log with a single run:

| Unified concept | SARIF location |
|:----------------|:---------------|
| Tool | `runs[0].tool.driver.name` = `"calor"` (`"calor-assess"` for `calor assess`) |
| Diagnostic code | `results[].ruleId`, with metadata in `tool.driver.rules[]` (`id`, `shortDescription`, `helpUri`) |
| Severity | `results[].level`: error → `"error"`, warning → `"warning"`, info → `"note"` |
| Message | `results[].message.text` |
| Location | `results[].locations[0].physicalLocation` — `artifactLocation.uri` (file), `region.startLine`/`startColumn`/`endColumn` |
| Fix | `results[].fixes[]` — `description.text` plus `artifactChanges[].replacements[]` (`deletedRegion` + `insertedContent.text`) |

Only rules for codes actually present in the results are enumerated in
`tool.driver.rules[]`.

## Exit codes

Exit codes are independent of `--format` — a structured document is emitted
*and* the process exits nonzero on failure:

| Command | Exit code | Meaning |
|:--------|:----------|:--------|
| `calor --input …` | 0 | compiled without errors (warnings/info allowed) |
| | 1 | compilation errors, missing input file, usage error, or crash |
| `calor lint` | 0 | all files clean or only informational findings |
| | 1 | lint issues found (and not `--fix`ing them) |
| | 2 | file-level errors: file not found, non-`.calr` input, parse failure, or a processing exception |

## CLI diagnostic codes (Calor1300–Calor1399)

Diagnostics raised by the CLI commands themselves (not the compilation
pipeline) so they can flow through the structured formats:

| Code | Meaning |
|:-----|:--------|
| `Calor1300` | Lint: line has trailing whitespace; includes a safe deletion patch. `calor fix --apply` and `calor_fix` apply it on cleanly compiling source. Comments and counted raw payloads are preserved |
| `Calor1301` | Reserved legacy lint code; not emitted. Formatting never normalizes or abbreviates IDs |
| `Calor1302` | Lint: input file not found |
| `Calor1303` | Lint: input file is not a `.calr` file |
| `Calor1304` | Lint: unexpected error while processing a file |
| `Calor1305` | Lint: a two-branch literal return can use a conditional expression. Both branches must return matching primitive literal types. The safe patch preserves the condition and literal source text; commented or multiline choices are left unchanged |
| `Calor1306` | Lint: an `if`/`else if` chain compares one parameter or local with `==` against 3 or more distinct constants of its integer, char, string or enum type; use `match`. Report-only: no patch, because a statement match lowers to a C# `switch` and a loop `break` would bind to it |
| `Calor1307` | Lint (info): Z3 proved a postcondition such as `result == result` for all values of the declared types, without the body or preconditions. No patch or exit-code change. Missing Z3 reports `Calor0710`. Unsupported, conditional or inconclusive checks produce no triviality finding. |
| `Calor1310` | Compile: `--input` file not found |
| `Calor1311` | Compile: invalid argument combination (e.g. `--output` with multiple inputs) |
| `Calor1312` | Compile: unhandled internal error |
| `Calor1320` | Docs drift (`calor self-check docs`): a documented keyword does not exist in the lexer |
| `Calor1321` | Docs drift: cited diagnostic code is not defined in the compiler |
| `Calor1322` | Docs drift: documented diagnostic band contains no implemented codes |
| `Calor1323` | Docs drift: documented effect code is unknown to the effect registry |
| `Calor1324` | Docs drift: implemented effect code missing from the effect-code docs |
| `Calor1325` | Docs drift: hardcoded compiler package version or stale normative semantics-version claim |
| `Calor1326` | Docs drift: a file or doc section the self-check needs is missing |
| `Calor1327` | Docs drift: CLI diagnostic code missing from this table |
| `Calor1328` | Docs drift: fenced ```` ```calor ```` example (complete program starting with `module`) no longer parses |
| `Calor1329` | Docs drift: a generated mirror doc (AGENTS.md) is out of sync with its single source (CLAUDE.md) |
| `Calor1330` | Docs drift: a complete `module` program in the agent syntax exemplar no longer compiles to C# (Roslyn-semantic-checked, so type errors are caught) |
| `Calor1331` | Docs drift: the exemplar binds an array-returning BCL call (e.g. `File.ReadAllLines`) to a generic collection type instead of `T[]` |
| `Calor1332` | Docs drift: a complete website example does not compile, or a negative example (`expect=`) reports a different set of codes |
| `Calor1333` | Docs drift: a website `output` fence does not match the example's actual diagnostics, or an output-shaped fence is labelled neither `output` nor `illustrative` |
| `Calor1334` | Docs drift: a malformed or misplaced website fence annotation, or a negative example whose code or location is not what its prose states |
| `Calor1335` | Docs drift: a teaching-text statement about a .NET member's effects does not hold, or has no effect claim or exemption |
| `Calor1340` | Format: input file not found |
| `Calor1341` | Format: input file is not a `.calr` file (skipped) |
| `Calor1342` | Format: unexpected error while processing a file |
| `Calor1343` | Convert: conversion issue (severity mirrors the issue; message prefixed with the feature name, e.g. `[local-functions] …`) |
| `Calor1344` | Convert: mandatory generated-output validation failed (error — the destination remains unchanged) |
| `Calor1345` | Convert: command-level failure — input not found, unknown file type, timeout, or crash |
| `Calor1346` | Reserved legacy diagnostic from the temporary #760 formatter containment; safe validated writes no longer emit it |
| `Calor1347` | Format/Lint fix: parseable input was conservatively left byte-identical because semantic or generated-C# validation was not green |
| `Calor1350` | Import: package or assembly not found (`.dll` path missing, or NuGet package id absent from the global packages folder at the requested version) |
| `Calor1351` | Import: unresolved public members (Tier C) — their effects are UNKNOWN and are NOT emitted into the manifest (an empty effect list would mean pure); each is listed in the report with a reason |
| `Calor1352` | Import: command-level failure — unreadable assembly, write failure, or crash |
| `Calor1353` | Import: contract facts synthesized from assembly metadata with `assumed` provenance — annotation-only; never consumed by verification as trusted, never `Proven`, never elides runtime checks |
| `Calor1355` | Review packet: command-level failure — input missing, compile failure, git diff failure, or crash |
| `Calor1356` | Review packet: refinement-type honesty note (#782) — refinement obligations are compile-time analysis only; no runtime guard is emitted for them |
| `Calor1357` | Review packet: produced under an explicit waiver (`--permissive-effects` or `--contract-mode off`) — disclosed on the packet's first line |
| `Calor1358` | Review packet: a `--changed` selector matched no declaration id or name in the given files (likely a typo) — its caller impact is absent from the packet |
| `Calor1360` | Effects suggest: a call's receiver has no resolved type (an inferred local the compiler could not type, a member chain, a function value, or a plain object) — the call is reported but not written into the suggested manifest; `data.untypedReceivers` carries the count |

## Notes on specific commands

- **`calor lint --fix --format json`** — the document lists the issues that
  were *found* in this run; when `--fix` succeeds those issues have been
  rewritten in place by the time the command exits (the "Fixed: file" status
  line goes to stderr). There is no per-diagnostic `fixed` marker yet.
- **`calor assess --format sarif`** uses the same shared SARIF serializer with
  tool name `calor-assess` and per-dimension rule IDs (`Calor-<Dimension>`).
- **`calor verify --format json`** emits the envelope
  (see [Envelope Schema](/calor/cli/envelope-schema/)): top-level
  `diagnostics[]`/`summary` aggregate the compiler diagnostics across all
  files (with `declarationId` and `verification` payloads), and the
  verify-specific report lives under `data` — per-file summaries carrying both
  the legacy enum counts and the five-status counts, and per-contract entries
  with `status` (five-status wire name), `legacyStatus` (old enum name, kept
  for one release), optional `reason`, and a structured `counterexample`.
  The legacy flat `errors`/`warnings` string arrays are gone.
- **`calor self-check docs --format json`** emits the unified schema on stdout
  with docs-drift findings (`Calor1320`–`Calor1335`) and exits 1 when drift is
  found (text mode reports the same findings on stderr).
- **`calor format --format json`** and **`calor convert --format json`** emit
  the full envelope document (`version`/`command`/`diagnostics`/`summary`/`data`)
  on stdout; see [calor format](/calor/cli/format/) and
  [calor convert](/calor/cli/convert/) for their `data` payloads. Neither has a
  `-f` short alias, consistent with `lint`.
