# Loop telemetry schema (v2, v3 and v4)

Per-iteration JSONL records for the agent edit–feedback loop, extending the
existing `journal.jsonl` stream that the `dotnet` PATH shim in `run-pair.sh`
emits. One record per harness-observed `build|test|run` invocation. The v1
record (`{ts, cmd, exit, edited, heldout_pass, heldout_fail}`) is a strict
subset; consumers key on `schema` to distinguish.

Machine-validatable schema: `loop-telemetry.schema.json` (same directory).
Conventions follow `docs/plans/agent-native-gates.md` §2: an **iteration** is a
build-or-test invocation following ≥1 workspace edit; iterations-to-green
censors at budget+1; censored fractions are reported per arm.

The ordinary producer writes `/4`; the reader also accepts archived `/2` and `/3`.
The separate paused PP-W gateway observer still writes `/2`. Read the record's
discriminator, not today's producer version, when interpreting an archive.

## Record fields

| Field | Type | Notes |
|:------|:-----|:------|
| `schema` | `"loop-telemetry/2"`, `"loop-telemetry/3"` or `"loop-telemetry/4"` | discriminator; absent on v1 records |
| `ts` | string (ISO-8601 UTC) | invocation start |
| `pair` | string | pair/task id (`pair.json` `id`) |
| `arm` | string | full arm label incl. variants (e.g. `calor`, `calor+exemplar`, `calor+mcp-file`) |
| `run` | int | run ordinal within the epoch |
| `iteration` | int \| null | 1-based ordinal **among edited invocations**; null when `edited` is false (unedited rebuilds are observations, not iterations, per gates §2) |
| `cmd` | string | `build` \| `test` \| `run` \| `check` (a `calor check` in an initialized workspace, journalled by the `calor` wrapper, #1651) |
| `exit` | int | agent-visible exit code of the invocation |
| `edited` | bool | src-tree hash changed since previous invocation |
| `feedback_latency_ms` | int | wall time from invocation start to agent-visible completion (the loop's edit→feedback latency; M-L1's agent-run analogue) |
| `heldout_pass` / `heldout_fail` | int | silent held-out suite result (never surfaced to the agent) |
| `src_tree_hash` | string | content hash of the src tree at this invocation; doubles as the **snapshot reference** — when snapshotting is enabled the tree is archived under `snapshots/<hash>/` for reject-replay (D4.6) |
| `edit_mechanism` | `"raw"` \| `"mcp-file"` \| `"mcp-node"` \| `"unknown"` | how the edit since the last invocation was made. In the baseline harness (no MCP loop) all edits are `raw`; populated from the arm constraint when one is active, else `unknown` if attribution is impossible |
| `edit_target_ids` | string[] | declaration IDs whose content changed since the previous invocation (raw-file node attribution: per-file `calor ids index` diff + changed-file mapping). Empty when no `.calr` changed or IDs absent |
| `diagnostics` | array of compiler diagnostics | From the Calor `--format json` envelope. Each entry carries `code` and optionally `declarationId`. In `/3` the array is required; each entry also requires `severity` (`error`, `warning`, `info`), `hasFix` (the entry has a `fix` object) and `isSafeToApply` (the fix's flag; false without a fix; null when the fix object has no flag). v0.29.0's envelope fix has only `description` and `edits` (`DiagnosticEnvelope.cs` at `d82f3ae95`), so every arm-A fix records `hasFix: true, isSafeToApply: null`: safety is unknown, not unsafe. Only `true` implies `hasFix`. Absence of the ID does not imply absence of a diagnostic or fix. In `/4` each entry also requires the location fields below. |
| `diagnostics_truncated` | bool | The envelope had more than 50 entries; at most 50 appear in `diagnostics`. |
| `build_diagnostics` | array of `{code, severity, generated, originKind}` | Required in `/3` on both arms. Distinct non-Calor diagnostics from the silent MSBuild rebuild, in log order, capped at 50. `severity` is `error` or `warning`; `generated` means the diagnostic's source file ends in `.g.cs`, not that its message mentions such a file. `originKind` classifies that reported file: `calr`, `g.cs`, other `cs`, or `other` (a project file, `CSC`, or no file). On the Calor arm, use `originKind: calr` rather than `generated` to count C# errors in generated code (see below). |
| `build_diagnostics_truncated` | bool | Required in `/3`; true when more distinct build diagnostics existed than were kept. |
| `diagnostics[].file`, `.line`, `.function` and the same on `build_diagnostics[]` | string \| null, integer ≥ 1 \| null, string \| null | Required in `/4`, refused in `/2` and `/3` (#1815). `file` is the diagnostic's file relative to the compiled source root (the bare file name when it lies outside); `line` is its 1-based line. `function` is the name of the Calor `func` or C# method that encloses that line, resolved when the record is written from the exact source copy that was compiled: the observer's `.envelope-src/` copy for `diagnostics`, the workspace `src/` for `build_diagnostics`. Each is null when the diagnostic has no location (or line 0) or the line lies outside every function. C# methods are found by a declaration-shaped line at a smaller indent, so an unusual layout can give null. A `declarationId` is not this: in 0.30 sources it is minted per copy and never equals the `f003`/`f005` of `defect.json`. |
| `envelope_valid` | bool \| null | whether the build's JSON output validated against envelope schema v1.1; null when the arm doesn't produce envelopes (C# arm) |
| `apply_verdict` | string \| null | reserved for the WS2 transactional apply path (`applied` \| `rejected`); null in the baseline harness, which has no apply/reject mechanism |
| `rejected_edit` | object \| null | reserved (D4.6 replay): `{snapshotRef, payloadPath}` for a rejected edit archived under `rejects/`; null in the baseline harness |

`python3 observer-diagnostics.py envelope <file>` reads the saved Calor JSON;
`build-log <file>` reads the saved silent rebuild. `--source-root <dir>` names
the compiled sources for the location fields. They do not invoke a compiler
or write to a workspace. A malformed envelope or fix reports `envelope_valid:
false`, not an observed zero fix rate. A fix whose `isSafeToApply` is present
but not a boolean (including an explicit `null`) is malformed; an absent flag is
not. In the build log, repeating a diagnostic
in MSBuild's summary does not count it twice. Two distinct source locations with
the same code, severity, generated flag and origin kind still count as two
observations.

**Generated code reports `.calr` paths.** Both compiler versions write `#line N
"<file>.calr"` before each mapped statement and `#line default` after it
(0.30: `Program.cs:1290-1293`, `CSharpEmitter.cs:1646-1663`; v0.29.0:
`Program.cs:1085-1088`). `EmitLineDirectives` defaults to true in both
(`Program.cs:1647`; v0.29.0 `Program.cs:1427`), and `CompileCalor` passes the
item path without overriding it. `CompileCalor` also compiles the generated C#
with Roslyn before csc runs (0.30 `CompileCalor.cs:983`; v0.29.0
`CompileCalor.cs:936`). It reports each Roslyn error as `Calor1002` ("Generated
C# failed compilation (CSxxxx)") at the mapped `.calr` location
(`Program.AddGeneratedOutputDiagnostics`). Those errors therefore appear in
the envelope and Calor build output, not in `build_diagnostics`. Raw CS
diagnostics from csc, such as warnings in mapped code, still report the `.calr`
path, so they have `generated: false` and `originKind: calr`. Only unmapped
lines, such as emitter scaffolding after `#line default`, report the `.g.cs`
path. A local 0.30 build confirmed both cases: a type error became
`Calor1002 (CS1503)` at `Probe.calr(4,29)`, and an unused local became
`Probe.calr(4,13): warning CS0219`.

For each distinct `src_tree_hash`, `build-logs/<hash>.txt` retains the first
silent rebuild on both arms; repeated rebuilds still supply diagnostics from
their own invocation. On Calor, `envelopes/<hash>.json` retains the first raw
compiler stdout for that state, including malformed output (empty when there
were no inputs). Consecutive unchanged builds reuse the latest envelope. A
revisited state is recompiled: deleting and reintroducing a declaration can
change its identity even when its source bytes match. Receipts keyed by hash
are evidence for the **first** observation only; the journal carries each
observation's own fields. C# has no compiler envelope. The full arm
label stays on the record, but language, not label, selects these observations.

**Source snapshots (item-9 habit attribution).** On Calor, without source
assembly, the observer also archives the exact `.calr` bytes behind each first
envelope. `sources/<sha256>` holds each file's bytes. `source-snapshots/<hash>.json`
is the write-once manifest `{schema: "source-snapshot/1", root, realRoot,
envelopeSha256, compilerSha256, compilerOptions, files: {relative path:
sha256}}`. `root` is the observer work directory whose absolute paths appear in
envelope `location.file`, and `envelopeSha256` binds the manifest to
`envelopes/<hash>.json`. `compilerSha256` is the sha256 of the observing
`calor.dll` bytes and `compilerOptions` its option list without inputs or
output format; `eval-report.py --habit-compiler` uses both to recompile item-9
var repairs. At seeding, `source-snapshots/baseline.json` records the starter
`.calr` files with null `root`, envelope and compiler fields. A manifest without
the compiler fields still attributes every form except var, which stays
unknown. The journal row is unchanged; no schema bump is
needed because a reader joins by `src_tree_hash`. `eval_habit.py` treats a
missing, partial or mismatched manifest, an assembled-source run, and archives
from before this change as **unattributable**: habit events are unknown, never
zero.

**Declaration IDs on 0.30.** The observer compiles and indexes the same
observer-owned source paths, retaining their identity store across edits.
Neither operation is run on the agent's source files. A copy that *starts* without a sidecar does not
necessarily produce a diagnostic without an ID. On `59bbb9a38`, compiling
`active-syntax-canary.calr.txt` as `Canary.calr` with `--format json` created
`.calor/ids.json` beside the copy. Its `Calor0410` carried the `Run` ID in
that sidecar. A second fresh directory produced a different `Run` ID for
identical bytes. All six `Calor0410` entries in the `active-syntax-030-null`
journals had an ID. Preserve an ID the compiler reports; do not infer one
when absent or join IDs from separately initialized copies as if they were
the same declaration. Such a join needs a shared, retained observer-side
identity store, not a write to the agent's source directory.

## Field semantics that matter for the metrics

- **M-L3 (diagnostic actionability)** joins `diagnostics[].declarationId` of
  iteration *n* against `edit_target_ids` of iteration *n+1*. Raw-file edits
  are attributed via `edit_target_ids`, so the denominator does not narrow to
  MCP-mediated edits (plan review m5).
- **M-L2 (first-apply validity)** splits on `edit_mechanism`.
- **Latency**: `feedback_latency_ms` is stamped the moment the agent-visible
  `dotnet` invocation returns — **before** the silent held-out build/test and
  before all telemetry bookkeeping. This is deliberate (review of #758 item
  2): the held-out cost is arm-asymmetric (the calor arm's build drives the
  full Calor.Tasks pipeline while the C# arm runs plain csc), so including it
  would bias any cross-arm latency comparison. The recorded value is exactly
  the loop latency the agent experiences from its own command. The agent's
  total wall time between prompts still includes the harness's silent
  observation; that cost is not part of this metric by definition.
- `apply_verdict` / `rejected_edit` being reserved-null in the baseline is
  intentional and honest: the baseline (WS1-only build, tag
  `loop-baseline-ws1`) has no apply path, and the schema must be frozen
  **before** the treatment build exists so both arms emit identical shapes.

## Companion stream: `mcp-writes.jsonl` (mcp-write/2)

Live `mcp-file` arms register the calor MCP server (M3 PR 4), and
`calor_file_write` journals **one record per write attempt** into
`mcp-writes.jsonl` in the run's out dir (env `CALOR_MCP_WRITE_LOG`, set in the
server registration). This is M-L2's per-attempt stream for the mcp-file
mechanism — the journal's per-iteration `apply_verdict` remains reserved-null;
per-attempt granularity lives here instead, because one iteration can contain
several write attempts and the shim cannot observe MCP traffic.

| Field | Type | Notes |
|:------|:-----|:------|
| `schema` | `"mcp-write/2"` | discriminator; archived M3-era records are `"mcp-write/1"` (identical minus the four latency fields) |
| `ts` | string (ISO-8601 UTC) | attempt time |
| `path` | string | canonical target path |
| `verdict` | `"safe"` \| `"safe_with_warnings"` \| `"breaking"` | check-set verdict |
| `applied` | bool | whether the atomic apply ran (`verdict != "breaking"`) |
| `healApplied` | bool | auto-heal changed the content before checking (D2.5) |
| `created` | bool | the write created the file |
| `rejectPayload` | string \| null | path of the archived rejected-edit payload (`rejects/`, env `CALOR_MCP_REJECT_DIR`) — D4.6 replay input for M-L4. **Absent when null** — the MCP serializer drops null fields |
| `latencyMs` | int | **M-L1's adjudicating measurement** (WS3 D3.2): wall time from tool-call receipt (tool handler entry, after protocol parse) to the verdict being journaled — covers session refresh, per-path gate wait, heal, parse, check set, and atomic apply. **Outside the clock, stated once here as the normative boundary:** protocol-layer request parsing, result-envelope serialization after the verdict, and reject-payload archiving. All excluded segments are microsecond-to-low-ms scale against a 300 ms P50 gate |
| `refreshMs` | int | phase: session stat-on-access refresh (0 without a session) |
| `checkMs` | int | phase: read + heal + parse + check set through verdict |
| `applyMs` | int | phase: revalidate + atomic write (0 on reject) |

Machine-validatable schema: `mcp-write.schema.json` (accepts both `/1` and
`/2`; the four latency fields are **required** on `/2` and forbidden on
`/1`, so a writer regression that stops emitting the adjudicating number
fails validation instead of sailing through).

Notes: revalidation races (file changed on disk mid-check → retry error) are
not journaled — they carry no verdict information. Reject payload archiving
caps at 200 per server process (records keep flowing past the cap with
`rejectPayload: null`; Annex A adjudicates M-L4 at ≥20). `extract_metrics`
aggregates the stream into `result.json` as
`mcpWrites: {attempts, applied, appliedUnhealed, rejected, healed}` (null
when the stream is absent). **M-L2(mcp-file)** = `applied / attempts`, which
is first-apply-**after-autoheal** validity because the tool heals before
checking; `appliedUnhealed / attempts` is the strict form — report both in
cross-mechanism comparisons (Annex A A-1.1). **M-L4** consumes the
`rejectPayload` archives; below 20 rejects per epoch it stays reported-only
(Annex A).

## Companion stream: watch rebuilds (watch-rebuild/1)

`calor watch` appends **one record per rebuild** to the file named by env
`CALOR_WATCH_REBUILD_LOG` (WS3 D3.2). This is the reported-not-adjudicating
latency surface for PP-L1 (the M4 kickoff decision: M-L1 adjudicates on the
MCP write path, the loop mechanism the harness constrains arms to).

| Field | Type | Notes |
|:------|:-----|:------|
| `schema` | `"watch-rebuild/1"` | discriminator |
| `ts` | string (ISO-8601 UTC) | rebuild completion time |
| `rebuild` | int | 1-based monotonic rebuild counter. **Logged ordinals may have gaps**: a rebuild that finds no sources consumes an ordinal but writes no record, so the first record is not guaranteed to be `rebuild: 1` |
| `initial` | bool | initial compile vs change-triggered rebuild |
| `compiled` | int | files compiled this rebuild |
| `skipped` | int | files served from the incremental cache |
| `anyErrors` | bool | rebuild had errors |
| `latencyMs` | int | rebuild start → NDJSON envelope written under `--format json`. Under `--format text` no envelope exists and the boundary is rebuild start → compile end — M-L1 measurement runs use `--format json`. **Excludes the debounce window by definition** — debounce is a configured delay, not feedback cost |
| `debounceMs` | int | the configured debounce, recorded alongside so reported numbers carry their config |

A rebuild that finds no sources emits no envelope and no record. Machine
schema: `watch-rebuild.schema.json`.

## Compatibility

`extract_metrics` in `run-pair.sh` computes `iterations`, `iterationsToGreen`,
`censored`, and `escapedBugs` from the same fields as v1 (`edited`,
`heldout_fail`) — v2 is additive. Epoch `pins.json` gains
`telemetrySchema: "loop-telemetry/2"` so mixed-schema epochs are detectable
(`/4` since #1815). The `/3 → /4` bump only adds location fields; readers that
need fix flags or build diagnostics treat `/3` and `/4` alike.
The `mcp-write/1 → /2` bump is likewise additive: `extract_metrics` does not
filter on the discriminator, so its `mcpWrites` aggregation is unaffected.
`validate-telemetry.sh` dispatches every record on its `schema` field to the
matching schema file and rejects unknown discriminators.
Use `bash validate-telemetry.sh --expect loop-telemetry/4 journal.jsonl` for a
stream that must contain only `/4`. Omitting `--expect` also accepts archived
`/2` and `/3`; it rejects `/3`-only fields on a `/2` record and location fields
on a `/2` or `/3` record. An archived record without a location placed no
diagnostic on a function; it is not evidence that none was there. An archived run without
build diagnostics or fix flags did not observe them. It is not a run with
zero build diagnostics or zero fixes.
