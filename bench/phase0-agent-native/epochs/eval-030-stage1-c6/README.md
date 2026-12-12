# eval-030-stage1-c6: Stage 1 report (#1605)

**Collected and reported.** This is the Stage 1 live epoch of the 0.30-language evaluation
(#1605), run under the registration in #1770 as continued by Annex A-1.13.7
(`docs/plans/agent-native-gates.md:378-404`,
[continuation decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7461551725)).
All 20 cells (5 pairs × 4 arms) reached 10 valid runs: 200 valid runs and 200 distinct agent
sessions, with 0 invalid and 0 censored runs. Every run passed its pair's hidden test suite,
and no run left an escaped defect.

This directory holds the report, the reviewed numeric inputs and a portable replay of the
registered item 5–7 tables. The raw run tree (transcripts, workspaces, isolation records,
about 1 GiB) is kept intact outside the repository. It holds agent transcripts, prompts and
local paths, so it is not published. The replay limits are listed under [Replay](#replay).

Registered readings, in brief (numbers are in [`tables.md`](tables.md)):

- **Item 6, the close rule: not resolved.** Neither "closed" nor "open" applies on the
  penalised pool; see [Item 6](#item-6-close-rule).
- **Item 7, before/after:** 14 of 42 readings are regressions, 7 are improvements and 21 read
  "no difference resolved". None holds the release (`holdsRelease` is false). The 14
  regressions are filed on #1645, with the diagnostic codes of the failed iterations:
  <https://github.com/juanmicrosoft/calor/issues/1645#issuecomment-7466164236>.
- **Item 8:** null, missing case and resource leak read **not measurable** (0 static
  opportunities on this pair set). This is not a zero base rate.
- **Item 9:** four forms read **not available** (some eligible runs could not be classified)
  and `each` reads **not measurable** (10 eligible runs, below 20). These are not zero counts.

Stage 2 and the end-to-end leg (#1736) were not run. Their registered reading is "not
measured, default unchanged" (`docs/plans/agent-native-gates.md:1370-1376`).

## Design

Registered in `bench/phase0-agent-native/registrations/eval-0.30.json` (`design`, items 5–9).

| Arm | Compiler | Primer | Starters |
|---|---|---|---|
| A | v0.29.0 (`d82f3ae95175ecd09581c6922701706be72b0ca9`) | that release's primer | original pre-0.30 starters |
| B′ (`B-prime`) | 0.30 evaluation commit | arm A's primer, mechanically translated to 0.30 | translated 0.30 starters |
| B | 0.30 evaluation commit | shipped 0.30 primer | the same translated starters |
| C# (`csharp`) | none | none | C# starters for the same tasks |

A against B′ isolates the language change; B′ against B isolates the rewritten primer.
Pairs: `N1-003-csv-row`, `W3-003-kv-journal`, `W1-002-usage-billing`, `W2-003-window-stats`,
`W2-004-interval-clip`. The penalised pool is the first two. All arms ran interleaved in one
epoch on one macOS machine (`executionOrder` `round-pair-arm`) under Seatbelt read isolation
with raw edits. No agent template and no MCP server was loaded
(`design.agentTemplateLoaded` and `design.mcpServerLoaded` are false).

## Provenance

| Pin | Value |
|---|---|
| Evaluation commit | `7095be41044441560321bc067e0d0e5cd7923299` |
| Evaluation `calor.dll` SHA-256 (B′, B) | `47f2c8d093bd039ef49aca18d8d98e5e2e97a5a5d039334b1863818b294db39e` |
| Arm A `calor.dll` SHA-256 | `4ad35bd1ba0bbd45e1fe554b7d5c7de058d53f19679a933d03dcb667258c70a6` |
| Primer SHA-256 | A `3fc0f520…d759`, B′ `3676802f…de48`, B `e24d1fef…74d7e` (full values in `pins.json`) |
| Model | `claude-opus-5-5`, requested and reported in every run |
| Agent client | `2.1.326 (Claude Code)` |
| .NET SDK | `10.0.404` |
| Platform | macOS (Darwin) in all 200 runs; Seatbelt isolation in all 200 runs |
| Telemetry schema | `loop-telemetry/3` |
| Billing admission | `oauth_token_fd`; Max subscription and credits off are maintainer attestations |
| Invalid retries | 0 |
| Collection | `startedAt` 2026-12-06T18:57:24Z; the epoch runner exited 0 at 22:22:17Z |

Every value above matches the registration's `executionPins`. The four reporter files pinned
in `executionPins.reporterSha256`, the primer hashes and the registration file
(SHA-256 `b2ed0dad97585f0ec4146bdf866ba1cac2e0a190742d63b1c59692a78a5c30e4`) were
checked against this commit.

The collection and report commands are quoted verbatim in `executionPins.liveOptions` and
`executionPins.reportCommand`, and in
`docs/plans/0.31-evaluation-spend-authorisation.md`. `pins.json` is the epoch's pin file
with two local checkout roots replaced: `<arm-a-v0.29-root>` (the arm A checkout at
v0.29.0) and `<eval-root>` (the evaluation-commit checkout). The four-arm null preflight
for this commit is `../eval-030-stage1-c6-null/`.

## Files

| File | Contents | Source |
|---|---|---|
| `report.md`, `report.json` | Four-arm reporter output: per-pair runs, item 8 and 9 readings, descriptive diagnostics | `executionPins.reportCommand` on the private epoch |
| `runs.csv` | One row per valid run: iterations, iterations-to-green, cost, four token counts, turns | `extract-metrics.py` on the private epoch |
| `extract-metrics.py` | Allowlisted numeric extractor with validity assertions (below) | written at report time |
| `compare.py` | Items 5–7: means, ratios, pools, bootstrap intervals, readings, close rule | written at report time |
| `comparisons.json` | `compare.py` output: 20 cell means, 266 ratio rows, the close rule | `python3 compare.py runs.csv` |
| `render-tables.py`, `tables.md` | Readable item 5–7 tables; computes nothing new | `python3 render-tables.py …` |
| `cost-guard.json` | Per-run API-price-equivalent cost records, projection, stop state | epoch cost guard, unchanged |
| `rollup.json` | Per-arm run count, success rate, mean escaped defects, censored fraction | epoch rollup, unchanged |
| `pins.json` | Epoch pins with checkout roots replaced | epoch, sanitized |
| `token-budget.md` | `TokenBudgetTests` counts at the evaluation commit | console log, transcribed |
| `unknown-effects.md`, `unknown-effects.json` | Unknown-effect share of each Calor arm's final sources (#1802) | `eval-report.py --unknown-effects-root` on the private epoch, added after publication |

`bench/phase0-agent-native/tests/test_stage1_c6_archive.py` checks the file set, the replay,
the cost cross-check and the absence of local paths.

## Replay

Portable, from this directory with Python 3 and no third-party packages:

```bash
python3 compare.py runs.csv > comparisons.json
python3 render-tables.py runs.csv cost-guard.json comparisons.json > tables.md
```

On Python 3.12 or later, both reproduce the committed files byte for byte. Before 3.12, the
built-in `sum()` over floats is not compensated. On Python 3.11, 45 interval bounds in
`comparisons.json` then differ from the committed ones by at most 4.5e-16 relative. Every
mean, point ratio, reading and the close rule are identical, and `tables.md` still matches
byte for byte. The bootstrap seed is 1605 (the evaluation's issue number), recorded at report
time as the registration requires.

These steps need the private raw epoch and are not portable:

- `python3 extract-metrics.py <epoch> bench/phase0-agent-native/registrations/eval-0.30.json <new file>`
  reproduced `runs.csv` byte for byte at publication. Before writing a row, it asserts:
  - 200 cost-guard records match the registered design, and the guard is complete and not
    stopped;
  - every run is a valid live-agent run with a distinct session id;
  - billing passed with the single registered model;
  - the client reported no error;
  - Seatbelt isolation held: canary passed, no invalid reason, no path-scrub hits;
  - every outside-path attempt failed or named a nonexistent path;
  - the task succeeded, uncensored, with 0 escaped defects;
  - token counts are integers equal to the archived corrected counts;
  - turns agree across the client, the result and the token record;
  - each run's cost equals the client's `total_cost_usd` and is positive;
  - the 200 costs sum to the guard's `estimatedTotalUsd`.
- `report.md` and `report.json` were produced by `executionPins.reportCommand` with the
  evaluation-commit Release `calor.dll` as `--habit-compiler`. Re-running it needs the run
  directories and transcripts.

`compare.py`, `extract-metrics.py` and `render-tables.py` were written after collection.
They implement the registered rules but are not among the pinned reporters in
`executionPins.reporterSha256`.

## Items 5–7: method

Per pair and arm, `compare.py` takes the mean of each metric over the 10 valid runs.
Iterations-to-green counts a never-green run as 11; no run was never-green. Each Calor arm
is divided by C# per pair. A pool is the median of the per-pair ratios, over the penalised
pair pool and over all five pairs. Intervals are 90% percentile bootstrap intervals
(type 7 interpolation, 10,000 resamples) over runs within each pair and arm. Each replica
draws one resample per cell and reuses it across every metric and comparison. Cost is the
client's `total_cost_usd`: API-price-equivalent telemetry, not a charge. These readings are
not the section 6.1 proof-point gates (`docs/plans/agent-native-gates.md:1312-1319`).

`comparisons.json` has 266 rows: 4 arms × 8 metrics × 7 scopes against C# (224), plus
B/A, B′/A and B/B′ on iterations-to-green and cost over 7 scopes (42). The C# row of each
arm is its own control, so its ratio is 1.

### Item 6: close rule

B / C# over the penalised pool, with thresholds 1.3 (iterations-to-green) and 1.5 (cost).
"Closed" needs both upper bounds below their thresholds; "open" needs either lower bound
above its threshold; anything else is "not resolved"
(`docs/plans/agent-native-gates.md:1320-1326`).

| Metric | Threshold | Ratio [90% interval] |
|---|---|---|
| iterationsToGreen | 1.30 | 1.10084 [0.91111, 1.34287] |
| costUsd | 1.50 | 1.56674 [1.49003, 1.64897] |

Reading: **not resolved**. The iterations interval spans its threshold; the cost interval's
lower bound is below 1.50.

### Item 7: before/after

A lower bound above 1.0 is a regression, an upper bound below 1.0 an improvement, and
anything else "no difference resolved". These readings do not hold the release.

| Comparison | Metric | Regression | Improvement |
|---|---|---|---|
| B/A | iterationsToGreen | N1-003, W3-003, W2-003, penalised, allFive | — |
| B/A | costUsd | — | W2-004 |
| B′/A | iterationsToGreen | penalised | — |
| B′/A | costUsd | — | N1-003, W3-003, W1-002, W2-003, penalised, allFive |
| B/B′ | iterationsToGreen | W2-003, penalised, allFive | — |
| B/B′ | costUsd | W3-003, W1-002, W2-003, penalised, allFive | — |

The pooled rows overlap their pairs, so the 14 regressions are not 14 independent findings.
Ratios and intervals for all 42 rows are in `tables.md`.

## Item 8: defect classes (arm B)

| Class | Reading | Static opportunities | Eligible runs |
|---|---|---|---|
| null | not measurable | 0 | 0 |
| missing case | not measurable | 0 | 0 |
| resource leak | not measurable | 0 | 0 |

A class with fewer than 5 static opportunities or 30 eligible runs reads not measurable
(`docs/plans/agent-native-gates.md:1327-1332`). `report.json` `referenceInventory` shows 0
opportunities for all three classes on these pairs. Not measurable keeps the dependent work
held; it is not a zero base rate. The other diagnostic classes read "threshold not
registered".

## Item 9: C#-habit forms (arm B)

| Form | Reading | Eligible runs | Pairs | Classified true | Classified false | Unclassified |
|---|---|---|---|---|---|---|
| `var` | not available | 40 | 4 | 0 | 29 | 11 |
| header `=>` | not available | 30 | 3 | 0 | 18 | 12 |
| `set` | not available | 40 | 4 | 0 | 29 | 11 |
| `type:name` | not available | 50 | 5 | 0 | 31 | 19 |
| `each` | not measurable | 10 | 1 | 0 | 9 | 1 |

`eventRuns` and `eventPairs` read "not available" for every form. A form reads not available
when any eligible run is unclassified (`bench/phase0-agent-native/eval-report.py:375-384`).
The unclassified runs could hold enough events to change a reading, so none of these is a
zero count.

19 of B's 50 runs are unclassified for every form (N1-003: 6, W1-002: 8, W2-003: 3,
W2-004: 1, W3-003: 1). The reasons, from `arms.B.pairs.<pair>.runs[].habitAttribution`:

- 17 runs: "edit context unavailable: accepted edits do not reproduce the observed source".
  Two of these (W1-002 runs 6 and 9) also cite, for header `=>`, "the form's check on a
  newly edited uncertain region was masked by an earlier compiler phase".
- 2 runs (W1-002 runs 1 and 2): "transcript checks do not align with the loop journal".

The classifier is the registered, unreviewed candidate
(`docs/plans/agent-native-gates.md:1334-1345`); its 26 controls passed at the evaluation
commit (`docs/plans/agent-native-gates.md:504-521`).

## Descriptive diagnostics

From `report.json` `arms.<arm>.summary`. These are descriptive; no reading is registered.

| Arm | First build passed | Green on first try | Unclassified codes | Fix offered |
|---|---|---|---|---|
| A | 40/50 | 40/50 | Calor0100, Calor0102 | 1/28 |
| B′ | 36/50 | 35/50 | Calor0100, Calor0102, Calor0125 | 4/38 |
| B | 33/50 | 27/50 | Calor0100, Calor0102 | 0/111 |
| C# | 50/50 | 32/50 | none | not available |

`diagnosticCodesComplete` is true for every arm. For C#, fix coverage and the
generated-file rates read "not available". Repeat rates and per-pair detail are in
`report.md` (sections `## A`, `## B`, `## B-prime`, `## csharp`).

## Outside-path attempts

The isolation record lists 62 outside-workspace path observations in Bash commands, all
naming paths that do not exist. Of these, 37 were marked `failed: true` and 25 were not.
The `deniedAttempts` field sums failed observations, not proven operating-system denials
(`bench/phase0-agent-native/run-pair.sh:1327`).

| Arm | Failed | Not marked failed | Total | Runs |
|---|---|---|---|---|
| C# | 26 | 4 | 30 | 27 |
| B | 6 | 14 | 20 | 15 |
| B′ | 5 | 3 | 8 | 5 |
| A | 0 | 4 | 4 | 4 |

The registered `outside-read` invalidation requires `failed: false` and an `exists` value
other than false (`bench/phase0-agent-native/run-pair.sh:1315-1318`). A path that names no
existing file was not read. No observation met the rule, so no run was invalidated. This does
not mean the agents made no outside attempts. A failed tool attempt alone does not establish
a Seatbelt denial.

## Teaching-token counts

`token-budget.md` records the `TokenBudgetTests` counts at the evaluation commit (5 passed).
No arm loaded the template or the MCP server they measure.

## Spend

| | API-price-equivalent USD |
|---|---|
| This epoch, 200 runs | $39.3234814 |
| First-two-run projection (cost guard) | $39.853297 |
| Ceiling | $800 (stop at 90%; $20 single-run limit) |
| Six stopped attempts: reported telemetry (below) | $14.2391122 |
| All Stage 1 attempts: known telemetry | $53.5625936 |

The original stopped attempt has no cost report. These aggregate totals include only known
telemetry, not a complete total for every attempt.

Actual spend was $0: every run used the maintainer-attested Max subscription, with 0
API-billed runs and no usage credits. Each run's cost equals its cost-guard record, and the
200 records sum to `estimatedTotalUsd` exactly. The spend record is
`docs/plans/0.31-evaluation-spend-authorisation.md`.

## Stopped attempts

This epoch replaces six stopped attempts; it is not an additional epoch. None of their trials
is counted, and none was retried.

| Attempt | Evaluation commit | Slots | Valid trials | Reported cost | Stop | Annex lines |
|---|---|---|---|---|---|---|
| `eval-030-stage1` | `68c347c9f` | first slot | 0 | none | `EPERM` on `/tmp` before `system/init` | 1075-1081 |
| `eval-030-stage1-c1` | `0da6be1c3` | first slot | 0 | $0 | DNS `ENOTFOUND` | 961-973 |
| `eval-030-stage1-c2` | `7188c2c4e` | 2 | 1 | $0.5123466 | `outside-read` false positive | 815-832 |
| `eval-030-stage1-c3` | `723aa3515` | 8 | 7 | $1.6443244 | `outside-read` false positive | 688-708 |
| `eval-030-stage1-c4` | `8c3900137` | 58 | 57 | $11.6376508 | `outside-read` false positive | 549-568 |
| `eval-030-stage1-c5` | `2feb7efd6` | 2 | 1 | $0.4447904 | `outside-read` false positive on `../.shim;` | 405-426 |

Annex lines are in `docs/plans/agent-native-gates.md`. The stopped epochs are preserved
outside the repository and are not evidence.

## Disclosures

From A-1.13.7 (`docs/plans/agent-native-gates.md:504-521`):

1. The maintainer delegated the remaining 0.31 decisions and approvals to an AI agent.
   Review was by separate AI review agents; no human review is claimed.
2. The Max subscription and credits-off settings are attestations, not machine-verified.
3. The client version is recorded but not enforced. A different `agentVersion` would have
   invalidated the epoch; all 200 runs report `2.1.326 (Claude Code)`.
4. The item 9 controls were rerun at `7095be410`: 26 controls passed, and
   `test_eval_habit.py` ran 55 tests OK.
5. The A-1.13.7 commit changed documentation, the registration, the preflight and the
   attribution JSON only.
6. No API billing, credits, Stage 2, fallback, extra model call or extra epoch was used.

## Limits

- One agent client, one model, five green-field pairs, one machine and one epoch. The
  readings say nothing about other models, other tasks, or Calor as a language in general.
- The three parity pairs were already at the C# floor in July. No result here is compared
  with July or any other epoch (`docs/plans/agent-native-gates.md:1370-1376`).
- Calor and C# solutions pass the same hidden test suites. No equivalence of compile-time
  guarantees, contracts or proofs between the arms is measured or claimed.
- Cost is the client's API-price estimate, not money spent.
- Item 9 uses an unreviewed classifier candidate; 19 of 50 B runs are unclassified.
- Stage 2, the end-to-end leg (#1736), a #1645 re-run and another epoch are not authorised
  by this registration.
