# M-L1 run ml1-004 — warm edit-to-diagnostic latency on 0.30 syntax, three paths (#1818)

**Date:** 2026-12-12 · **Commit:** `5ac1db33ad282e73e6e639c78ccd463e71d6d78f` (branch
`juanmicrosoft-build-latency-0-33`, the #1818 measurement tooling on top of the 0.32.0 release
commit `e699f7397`) · **CI run:** [performance.yml dispatch 48936745350](https://github.com/juanmicrosoft/calor/actions/runs/48936745350),
job `latency` · **.NET SDK:** 10.0.405 (MSBuild 18.9.25) · **Runner:** GitHub-hosted
`ubuntu-latest`, Linux x64 (image ubuntu26 20261129.15.1), 4 cores, 16 GB (`environment.txt`).
Agentless and model-free; no paid run.

The three paths share no cache and are reported separately. Every figure below is from that one
dispatch; full rows are in `result.json`.

## Budgets

The 1 s budgets of #1818 item 4 were adopted by the agent driving 0.33 on the recommended
default, under the user's delegation, in
[a comment on #1818](https://github.com/juanmicrosoft/calor/issues/1818#issuecomment-7645406207)
at 05:28 UTC. That comment predates the dispatch (created 05:32 UTC, figures read after 06:45
UTC). **No maintainer comment sets the budgets.** The MCP rows are read against PP-L1
(Annex A.2, P50 ≤ 300 ms, P99 ≤ 1 s) and do not edit it. Each quantity's registration is in
`eng/latency-budgets.json`; the job's `Check latency budgets` step passed with these figures.

## Fixture lineage

The 0.30 active-syntax mirror of the D3.3 fixture (seed 6089, the `ml1-003` lineage), not a
regeneration: `tests/TestData/ActiveSyntax/bench/phase0-agent-native/latency/fixture-10k/src`,
106 files, unchanged. Added for this record, as 0.30 text kept as literals in the scripts:
one unrelated module (`unrelated.calr`, edit (a)) and one base and one derived class file
(`base.calr`, `derived.calr`, edit (c)), in `measure-build.py`; the one-test projects of
`measure-check.py`; and `edits/edit-script-030.jsonl` (below).

## 1. MCP write path — `calor_file_write`, warm session

`measure-ml1.py --fixture active`: the 200 safe edits of `edits/edit-script.jsonl` unchanged,
and its 30 breaking renames re-spelled for the 0.30 header (`func NAME public (` →
`func NAMEx public (`; the legacy edits matched retired `:NAME:pub}` header text).

| Metric (tool's own `mcp-write/2` `latencyMs`, 230 writes) | Value | PP-L1 | Status |
|---|---|---|---|
| P50 | **30 ms** | ≤ 300 ms | within |
| P90 | 54.1 ms | — | — |
| P99 | **125.24 ms** | ≤ 1 000 ms | within |
| max | 1 418 ms (seq 1, the first write; its check took 1 410 ms) | — | — |
| session open (106 files) | 328 ms | — | — |

**Verdict mismatch, reported and not hidden.** All 30 breaking renames were **applied with
verdict `safe`**; on the legacy fixture (`ml1-003`) all 30 were rejected. Cause: the write
tool's cross-file reference check reads only top-level functions and compares bare names, and
every 0.30 fixture function sits in a nested `module X public` container called by qualified
name. Filed as #2029; not fixed here (measurement only). The run used
`--record-verdict-mismatch`, which lists the 30 writes in `result.json`; the latency figures
include them (30 breaking writes: median 30.5 ms, max 83 ms). Because those renames were
applied, later writes ran on a tree whose callers no longer resolve; each write is still
checked per file, as before.

## 2. Watch surface — not measured

The driver's integrity check (every rebuild compiles exactly one file) failed at the first
rebuild: **71 compiled, 35 skipped**, 54.7 s (`watch-rebuilds.jsonl`). The check was not
weakened; `--allow-unmeasured-watch` records the surface as not measured with that cause. This is
the cause the #1818 baseline predicted from the code: an edit recompiled every file whose
output names another module (every L1 and L2 file and `main.calr`). Whether the older
cause in `ml1-003` (warnings keep a file out of the CLI cache) also applies to some of those 71
files was not checked; the 35 skipped L3 files were cached, so they compiled without warnings.

## 3. `dotnet build` — `CompileCalor` against a locally packed `Calor.Sdk` 0.32.0

`measure-build.py`, default properties, `dotnet build --no-restore -p:CalorVerbose=true
-clp:PerformanceSummary`. Medians of five runs; each edit reverted (and the revert built,
untimed) before the next. "Name nothing" = compiled files, other than the edited one, whose
source does not name the edited module (for (c): does not extend `Base`).

| Project | Build | Wall | `CompileCalor` | Compiled / skipped | Name nothing | Budget | Status |
|---|---|---|---|---|---|---|---|
| P1 (107) | all compile | 6 845 ms | 5 877 ms | 107 / 0 | — | — | — |
| P1 | no edit | 651 ms | 432 ms | 0 / 107 | — | — | validity held |
| P1 | (a) unrelated module body | 19 551 ms | **19 030 ms** | 72 / 35 | 71 of 71 | 1 s | **over** |
| P1 | (b) callee body (`l3m01_fn02`) | 19 341 ms | **18 846 ms** | 72 / 35 | 60 of 71 | 1 s | **over** |
| P2 (109) | all compile | 5 430 ms | 4 896 ms | 109 / 0 | — | — | — |
| P2 | no edit | 685 ms | 489 ms | 0 / 109 | — | — | validity held |
| P2 | (a) | 6 255 ms | 5 739 ms | 109 / 0 | 108 of 108 | unbudgeted | — |
| P2 | (b) | 6 425 ms | 5 873 ms | 109 / 0 | 97 of 108 | unbudgeted | — |
| P2 | (c) base-class method body | 6 393 ms | **5 912 ms** | 109 / 0 | 107 of 108 | 1 s | **over** |

Validity rule 1 held: every no-edit build compiled zero Calor files in P1 and P2.

Two readings the files-compiled counts alone do not give. On P1 an edit costs about three times
a cold build (19 s against 5.9 s) while compiling fewer files: the independence proof parses
every companion again for every file it checks, so its cost grows with the square of the project
size. On P2 the proof gives up at the first instance class, so it is cheap, and every file
compiles. Every row compiled exactly the set the code predicted (#1818 Baseline).

## 4. `calor check` — the in-process segment and the two child processes

`measure-check.py`: one cold run, then five runs each after a one-file body edit (two spellings
alternating). Segments are the new `durationMs` of the `compile`, `build` and `test` stages;
`compile` includes contract verification.

| Subject | Wall | compile (+ verify) | `dotnet build` | `dotnet test` | Exit codes | Budget | Status |
|---|---|---|---|---|---|---|---|
| pair (1 module, 1 test), cold | 5 696 ms | 1 083 ms | 2 079 ms | 2 154 ms | 0 | — | — |
| pair, median of 5 | 4 235 ms | 1 079 ms | 881 ms | 1 898 ms | 0 0 0 0 0 | unbudgeted | — |
| 106-file project + 1 test, cold | 70 371 ms | 66 579 ms | 1 151 ms | 1 867 ms | 0 | — | — |
| 106-file project, median of 5 | 68 670 ms | **64 971 ms** | 1 103 ms | 1 841 ms | 0 0 0 0 0 | 1 s | **over** |

Validity rule 2 held: all ten timed runs reported `compile` as `passed` and exited 0
(1 988 contracts checked per fixture run, 1 test run).

## Summary of budgeted quantities

| Quantity | Figure | Budget | Status | Owner |
|---|---|---|---|---|
| MCP write P50 | 30 ms | 300 ms | within | — |
| MCP write P99 | 125.24 ms | 1 000 ms | within | — |
| (a) `CompileCalor`, P1 | 19 030 ms | 1 000 ms | over | #1836 |
| (b) `CompileCalor`, P1 | 18 846 ms | 1 000 ms | over | #1836 |
| (c) `CompileCalor`, P2 | 5 912 ms | 1 000 ms | over | #1836 |
| (d) `calor check` compile segment, 106 files | 64 971 ms | 1 000 ms | over | #1836 |

## Provenance

- Scripts: `measure-ml1.py`, `measure-build.py`, `measure-check.py` and
  `scripts/check_latency_budgets.py` at the commit above; the driver's dirty-tree refusal passed
  on the runner.
- Files here: `result.json` (all three results, MCP rows included), `mcp-writes.jsonl` (230
  `mcp-write/2` records), `watch-rebuilds.jsonl` (the initial compile and the failing rebuild),
  `environment.txt`. The job's full artifact is `latency-report` on the run above.
- Shared-runner noise applies (`eng/performance-baselines.json`, `noisePolicy`); hence medians of
  five, a nightly job and no per-pull-request gate.
