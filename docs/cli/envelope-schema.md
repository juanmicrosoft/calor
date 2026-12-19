---
layout: default
title: Envelope Schema
parent: CLI Reference
nav_order: 16
permalink: /cli/envelope-schema/
---

# Diagnostic Envelope Schema v2.0 (loop plan D1.1; guarantees plan D-G2.4)

This document is the normative definition of the **one envelope** every Calor
surface emits for machine consumers, and the **enumerated denominator** of
surfaces that must emit it. It exists so that an agent that learns to parse
`calor compile --format json` has learned to parse every other command and MCP
tool too. The conformance test
(`tests/Calor.Compiler.Tests/EnvelopeConformanceTests.cs`, loop plan D1.4) is
the enforcement mechanism: it round-trips each adopted surface's output through
the schema and fails CI on drift. This table — not a grep — is the denominator
for the M-E1 envelope-coverage metric.

See [Structured Output](/calor/cli/structured-output/) for the stdout/stderr
contract, NDJSON streaming, SARIF mapping, and exit codes.

## Document shape

```json
{
  "version": "2.0",
  "command": "verify",
  "diagnostics": [ /* diagnostic entries, possibly empty */ ],
  "summary": { "total": 1, "errors": 0, "warnings": 1, "info": 0 },
  "data": { /* command-specific payload, optional */ }
}
```

- `version` — envelope schema version, currently `"2.0"`. Consumers must
  tolerate unknown additive fields within a major version.
- `command` — the producing surface (optional; emitted by data-carrying
  commands so a stream of documents is self-describing).
- `diagnostics[]` — always present, possibly empty. Entry shape below.
- `summary` — counts over `diagnostics[]`; `total` equals the array length.
- `data` — command-specific payload for data-carrying commands (scores,
  benchmark numbers, manifests). Its shape is owned by the command's own doc;
  the envelope guarantees only that diagnostics never hide inside it.

Null fields are omitted everywhere (`camelCase`, `WhenWritingNull`).

## Diagnostic entry

Implemented once in `src/Calor.Compiler/Diagnostics/DiagnosticEnvelope.cs`
(`EnvelopeDiagnostic`); CLI commands serialize it via `JsonDiagnosticFormatter`,
MCP tools embed the same objects in their result DTOs.

```json
{
  "code": "Calor0712",
  "message": "Postcondition may be violated in function 'BadDiv'. Counterexample: x=1, result=10",
  "severity": "warning",
  "location": { "file": "/abs/path/demo.calr", "line": 4, "column": 5, "length": 16 },
  "declarationId": "f001",
  "verification": {
    "status": "refuted",
    "counterexample": {
      "rendered": "Counterexample: x=1, result=10",
      "bindings": [ { "name": "x", "value": "1" }, { "name": "result", "value": "10" } ]
    }
  },
  "suggestion": "…",
  "fix": { "description": "…", "edits": [ { "filePath": "…", "startLine": 4, "startColumn": 7, "endLine": 4, "endColumn": 12, "newText": "…" } ] }
}
```

- `code` — stable `CalorNNNN` code (band table in
  [Structured Output](/calor/cli/structured-output/)).
- `severity` — `"error" | "warning" | "info"`.
- `location` — 1-based line/column; `file` may be null; `length` in characters.
- `declarationId` — ID of the nearest enclosing declaration (`f001`, `m001`,
  class/method/property IDs), resolved by byte-offset containment over
  `IdScanner` spans (`Ids/DeclarationIdResolver.cs`). **Null when IDs are
  absent** — IDs stay optional per language policy — or when the position falls
  outside every ID-bearing declaration (e.g. lexer errors before any AST
  exists).
- `verification` — present only on contract diagnostics (`Calor0710`–`Calor0725`
  band). `status` is the **closed seven-status vocabulary**; see below.
- `suggestion` / `fix` — machine-applicable fix hint when one exists;
  `fix.edits[]` are 1-based, end-exclusive UTF-16 text edits.
  `fix.isSafeToApply` is additive metadata: `true` marks a deterministic safe
  patch; `false` marks a suggestion requiring review. An absent flag from an
  older producer must not be interpreted as permission to auto-apply a patch.
  Full messages, severities, verification status and counterexamples are unchanged.

## Verification payload and the seven-status vocabulary

`verification.status` is one of exactly:

| Status | Meaning | Payload guarantees |
|:-------|:--------|:-------------------|
| `proven` | The obligation holds; runtime check may be elided **unless `vacuous` is true** | optional `vacuous: true` — the precondition set is unsatisfiable, the proof says nothing about the body, and the runtime check is kept (`Calor0719`) |
| `refuted` | Proven violable | `counterexample` present whenever the solver produced a model (model-less refutations, e.g. an unsatisfiable precondition, carry `reason` instead) |
| `assumed` | Holds **conditionally** on a named assumption set the solver did not discharge (exceptional-path totality, callee summaries). Never aggregates into `proven`; never elides runtime checks | `assumptions` — non-empty, sorted list of the named assumptions the proof is conditional on |
| `unknown` | Inconclusive, **not** a timeout (too complex, incomplete theory, solver error) | `reason` carries the solver's own explanation when available |
| `timeout` | The solver hit its time budget | `reason` carries the solver's unknown-reason string |
| `unsupported` | Not translatable to the solver (unsupported type/construct) | `reason` carries the translation diagnosis |
| `unavailable` | No solver was available to attempt the obligation (Z3 missing or disabled) — split from `unknown`: "no solver" and "solver gave up" are different facts with different remedies | `reason` states why |

Every solver-evidence status is assigned at a single choke point —
`ProofOutcome.Assign` in `src/Calor.Compiler/Verification/ProofOutcome.cs`
(loop plan D1.2). The type's constructor is private and the conformance suite
verifies no construction site exists outside that file, which is what makes
"no silent cliffs" a stable property rather than an enumeration of known
fallback sites. **Stated precisely**: two other in-file methods also mint
statuses — `Rehydrate` (cache/telemetry deserialization) and
`FromLegacyContractStatus` (pre-outcome cache entries) — both restore a status
that was originally assigned by `Assign`, carry no solver evidence of their
own, and are confined to the same reviewed file; the guarantee is
"single file, three documented entry points", not "the type system makes
bypass impossible". Non-proven outcomes are surfaced as diagnostics:
refuted as warnings (`Calor0711`/`Calor0712`), vacuous proofs as warnings
(`Calor0719`), assumed as info (`Calor0720`), timeout / unknown / unsupported
as info (`Calor0717` / `Calor0716` / `Calor0718`). `unavailable` currently
surfaces per-module as `Calor0710` plus per-contract envelope payloads;
`Calor0721` is reserved for a per-contract producer (see the code's doc
comment).

Written `while` refutations use `Calor0722` (entry), `Calor0723`
(preservation) and `Calor0724` (exit postcondition). `Calor0725` reports
a proven entry or preservation condition. The CLI and MCP contract types
are `loop-entry`, `loop-preservation` and `postcondition`, respectively.
For preservation, `pre.` and `post.` bindings describe a counterexample
to induction, not necessarily a reachable execution.

## The denominator

Every CLI command (`src/Calor.Compiler/Commands/` plus the root compile
command) and every MCP tool (`src/Calor.Compiler/Mcp/Tools/`), by name.
Classes:

- **E (envelope)** — must emit this document (CLI) or embed
  `EnvelopeDiagnostic[]` for all source-anchored diagnostics (MCP tools).
- **D (data-carrying)** — no source-anchored diagnostics; must still emit the
  top-level envelope with `diagnostics: []` and its payload under `data`.
- **X (exempt)** — output format owned by an external protocol or is not
  machine-consumed; rationale given. Exemptions are deliberate and reviewed,
  not defaults.

### CLI commands

| Command | Class | Envelope adopted? | Notes |
|:--------|:------|:------------------|:------|
| compile (root) | E | **Yes** (`--format json\|sarif`) | declarationId + verification live |
| `lint` | E | **Yes** (`--format json\|sarif`) | |
| `watch` | E | **Yes** (NDJSON, `--format json`) | one document per rebuild |
| `self-check` | E | **Yes** (`--format json\|sarif`) | docs-drift findings |
| `verify` | E | **Yes** (`--format json`) | envelope wrapper with `command: "verify"`; default per-contract seven-status (+`legacyStatus`), counts and counterexamples under `data`; [opt-in dual-channel report](verify.md) under `data.obligations` |
| `assess` | E | **Yes** (`--format json\|sarif`) | JSON wraps the assessment under `data`; SARIF shared |
| `convert` | E | **Yes** (`--format json`) | conversion issues as `Calor1343` envelope diagnostics; direction/features/benchmark under `data` |
| `format` | E | **Yes** (`--format json`) | real parser diagnostics + `Calor1340`-band; per-file statuses under `data` |
| `ids` | E | **Yes** (`check --format json`) | `Calor0800`-band findings as envelope diagnostics with `declarationId`; `index` artifact (`calor.ids.json`) unchanged |
| `effects` | D | **Yes** (`--json`) | resolve/list/suggest stdout wrapped under `data`; manifest file stays raw. `suggest` adds `data.untypedReceivers` (count of calls whose receiver has no resolved type) on both its paths and reports each such call as a `Calor1360` warning in `diagnostics` |
| `benchmark` | D | **Yes** (`--format json`) | quick/project/full payloads under `data`; string-interpolated JSON replaced with real serialization |
| `coverage` | D | **Yes** | `CoverageResult` under `data` |
| `feature-check` | D | **Yes** | payloads under `data` |
| `analyze-convertibility` | D | **Yes** | file/directory payloads under `data` |
| `fix` | D | **Yes** (`--format json`) | operation summary under `data`; `migration.log.json` unchanged |
| `migrate` | D | **Yes** (`--report *.json`) | report file envelope-wrapped; conversion issues as `Calor1343` diagnostics |
| `evaluation` | X | — | internal A/B harness registry; consumed only by the epoch tooling, schema owned by `bench/` |
| `hook` | X | — | agent-gate responses whose dialect is dictated by the host agent (`--format gemini` etc.) |
| `init` | X | — | scaffolding; human-oriented status only |
| `run` / `test` | X | — | exec passthrough; program output is the program's |
| `self-test` | X | — | golden-diff harness, human-oriented |
| `lsp` | X | — | LSP protocol (JSON-RPC) owned by the LSP spec |
| `mcp` | — | — | server; its tools are the surfaces, enumerated below |

### MCP tools

| Tool | Class | Envelope adopted? | Notes |
|:-----|:------|:------------------|:------|
| `calor_compile` | E | **Yes** | `diagnostics[]` are envelope entries with `declarationId` |
| `calor_check` | E | **Yes** | envelope entries; `commonMistake` hints moved to a sibling `hints[]` array |
| `calor_verify` | E | **Yes** | seven-status per contract (+`legacyStatus`), structured counterexamples, `proofStatusCounts` (seven columns) |
| `calor_refine` | E | **Yes** | `proof_status` + `counterexample_bindings` added (snake_case retained) |
| `calor_analyze` | E | **Yes** | issue groups are envelope entries with `declarationId` |
| `calor_edit_preview` | E | **Yes** | `compilationResult.errors` are envelope entries; verdict payload unchanged |
| `calor_convert` | E | **Yes** | issues as `Calor1343` envelope entries; validate-mode diagnostics carry `declarationId` |
| `calor_batch` | E | **Yes** | per-file envelope entries (real compiler diagnostics in compile mode) |
| `calor_migrate` | E | **Yes** | per-file envelope entries in all phases; `errorCategories` keyed by code |
| `calor_navigate` | E | **Yes** | parse errors as envelope entries |
| `calor_structure` | E | **Yes** | parse errors as envelope entries |
| `calor_query` | D | **Yes** | v0.16 E7: `format=json` returns the exact `calor query … --json` envelope (`command: "query"`, answer record under `data`, `diagnostics[]` empty); `format=text` returns the CLI's text; refusals (missing/stale index, unknown or ambiguous symbol, unparsable row, a path outside the server root) are `isError` results carrying the CLI's own message |

**`calor query --json` / `calor_query` payloads (v0.16 E7).** Every facet's `data` carries `facet` (`callers`, `callees`, `impact`, `impact-effects`, `effects`) — the envelope's `command` is `"query"` for all of them, so `facet` is the discriminator — plus `partial`, and `residual` **only when `partial` is true**. Both are additive: no field was removed, renamed or retyped, so a consumer reading the v0.15 `effects` fields keeps working. Byte order did change — `facet` is serialized first — so a consumer comparing whole-document snapshots must re-record them. `impact --effects` entries omit `declaredRow` exactly when the index holds no row for that caller: the case the text answer renders as `(no row recorded)` and the verdict reports as `cannot-tell`. One asymmetry is inherited from the CLI: asking `effects` about a declaration with no recorded row exits 1 in text mode (and `calor_query` marks that result `isError`) but exits 0 in `--json` mode, where the empty `rows` array plus `unavailable` carries the same fact. |
| `calor_format` | E | **Yes** | parser + `Calor0800`-band diagnostics as envelope entries with `declarationId` |
| `calor_fix` | D | **Yes** (by audit) | applied-fix records only; verified no diagnostic-shaped data hides in the payload |
| `calor_session_open` | E | **Yes** | per-file parse errors as envelope entries under `diagnostics[]`, with `declarationId` attributed via tolerant-parse partial ASTs (loop plan WS2 D2.1/D2.5) |
| `calor_session_close` | X | — | session lifecycle only; no source-anchored diagnostics |
| `calor_file_write` | E | **Yes** | check-set errors as envelope entries (`compilationResult.errors`, same shape as `calor_edit_preview`), with `declarationId` on parse errors via tolerant-parse partial ASTs; apply verdict + heal payload alongside (loop plan WS2 D2.4/D2.5) |
| `calor_help` | X | — | documentation lookup; no source-anchored diagnostics |
| `calor_self_test` | X | — | golden-diff scenarios |

**M-E1 (envelope coverage)** = adopted E+D surfaces / all E+D surfaces =
**32/32 = 100 %** (29 at the final D1.3 sweep, +`calor_session_open` and
`calor_file_write` from loop plan M3/WS2) — the WS1 exit criterion is met.
Any new command or MCP tool must be added to this table (with an envelope
adoption or a reviewed exemption) before it ships; the conformance suite and
this table are the drift guards.

## Versioning rules

- Additive fields bump the minor version (`1.0` → `1.1`); consumers must not
  reject unknown fields.
- Removing or renaming a field, or changing a field's type, bumps the major
  version and requires a migration note in `CHANGELOG.md`.
- The status vocabulary is **closed**: adding a status is a major bump. (This
  is why 1.1 → 2.0: the vocabulary grew from five to seven statuses.)

## Change log

- **2.0** (guarantees plan D-G2.4) — verification status vocabulary grew to
  seven: `assumed` (conditional proof with a named `assumptions` list) and
  `unavailable` (no solver present, split from `unknown`). `verification`
  payload gains optional `vacuous` (on proven) and `assumptions` (on assumed).
  Major bump because the status vocabulary is closed — consumers switching
  exhaustively on the five 1.x statuses must add the two new arms (a 1.x
  consumer that treated unrecognized statuses as "inconclusive, check kept"
  remains correct by accident, but the contract is now seven). Migration note
  in `CHANGELOG.md`.
- **1.1** — added `declarationId`, `verification` (five-status choke-point
  payload), optional top-level `command` and `data`. First version governed by
  this document.
- **1.0** — pre-envelope shared JSON schema (compile/lint/watch/self-check).
