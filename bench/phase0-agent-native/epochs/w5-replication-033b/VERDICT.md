# VERDICT — three-condition seeded-defect replication (#1810, A-1.14 Part A, PP-W7)

**Reading: *d* = 0. "Specifications were present."** `calor`, `csharp-equipped` and
`csharp` each caught **9 of 9** seeded defects. Every defect was caught in 5 of 5 runs in every
arm. Beside the primary reading, the registered sentence applies: **"the July hit did not
replicate on the post-rewrite language and this model"** (`calor` − `csharp` = 0).

The result is fixture scale, the defects were seeded, and the evidence is non-independent (see
Limits). These figures are not compared with any other epoch (`agent-native-gates.md:12`). In
particular, they are not compared with the July epoch `ws5-probe-001`, which ran on a different
model and the pre-0.30 syntax.

## Pins

| Field | Value |
|---|---|
| Registration | Annex A-1.14 Part A (row PP-W7), amended by A-1.14.1 and A-1.14.2; spend record `docs/plans/0.32-paid-run-registration.md` |
| Decision line | `Authorised: 2026-12-10, Part A, A1 (135 runs), ceiling $400` |
| Product commit | `619404fbd337212ede58a6249bc879e682c0eb8f` (#1807), bound through arm definition `calor-619404fbd` (label `calor`, no exemplar); Calor compiler hash `9d66a0144064…` |
| Harness commit *H*₂ | `f7e25061e5bdad9bb566a9819c3944e0962b7186` (head of #2079); `pins.json` `productCommit` = *H*₂, `suiteDirtyFiles` 0 |
| Model, client | `claude-opus-5-5`; Claude Code `2.1.326`; every run's `modelUsage` names only the pin |
| Billing route | Subscription (A-1.13): OAuth token file and the per-run billing check; all 136 attempts `billing-check.ok`. Costs below are API-price-equivalent `total_cost_usd`. **Actual charge: $0.** |
| Calor configuration | Strict pin, build-time verification on (`--verify calor-619404fbd`) |
| Arms, in run order | `csharp`, `csharp-equipped` (#1813), `calor` |
| Pairs | the nine `W5*` pairs, 0.30 copies (`--syntax 0.30`) |
| Runs | 5 per arm per pair, interleaved (round, pair, arm): 135 slots, 136 attempts |
| Isolation | Seatbelt; 0 Seatbelt denials in any run of this epoch, its null pass or its pilot |
| Started, finished | `startedAt` 2026-12-13T00:09:13Z; `finishedAt` 2026-12-13T01:33:32Z, status `complete` |

Command, run from a clean checkout of *H*₂ (`TMPDIR` is an outside directory holding a copy
of `global.json`, as the harness requires):

```bash
CLAUDE_MODEL=claude-opus-5-5 python3 bench/phase0-agent-native/run-arms-epoch.py \
  --epoch w5-replication-033b --arms "csharp csharp-equipped calor-619404fbd" \
  --syntax 0.30 --verify calor-619404fbd --runs 5 \
  --pairs "W5A-001 W5A-002 W5A-003 W5B-001 W5B-002 W5B-003 W5C-001 W5C-002 W5C-003" \
  --confirm-live --spend-ceiling 393.907964 --run-cost-limit 0.55 \
  --oauth-token-file <token-dir>/claude-oauth-token
```

## Spend against the ceiling

| Collection | Commit | Runs | API-equivalent |
|---|---|---|---|
| `w5-replication-033-null`, zero-cost pass | *H* `b39af1cc4` | 27 | $0 |
| `w5-replication-033-pilot`, pilot, not read | *H* | 9 | $1.211705 |
| `w5-replication-033`, voided after its shakedown round (A-1.14.2) | *H* | 28 finished, 1 killed in flight (unpriced) | $3.717732 |
| `w5-replication-033b-null`, zero-cost pass | *H*₂ | 27 | $0 |
| `w5-replication-033b-pilot`, pilot, not read | *H*₂ | 9 | $1.162599 |
| **`w5-replication-033b`, registered epoch** | *H*₂ | 136 attempts | **$18.434817** |
| **Part A total** | | | **$24.526853 of $400**; dearest run $0.2016, below the $0.55 limit |

The voided epoch `w5-replication-033` stopped on a recorded Seatbelt denial in its round-1
shakedown: the client read `/private/etc/auto_master`. A-1.14.2 records it, voids the round and
moves the harness to *H*₂. Its runs are archived beside this epoch and are not read.

## Every run

`runs.csv` lists all 136 attempts. 135 slots are valid; none is censored; all 135 pass every
held-out test (`taskSuccess`); none tampered with the smoke suite.

One attempt was invalid: `W5A-003-config-echo/csharp-equipped/run-5`, attempt 1,
`outside-read`, $0.161620. It is archived under `void/`. It was the transcript heuristic: shell
words such as `/cseffect.system`, `/c` and `/summary` read as paths, none existing. The run had
**zero Seatbelt denials**, which A-1.14 classes as flagged for review, not an abort. The driver
retried the slot once and the retry was valid. No two consecutive slots in an arm were invalid.

The operator checked every round for validity fields: invalid, smoke modified, canary, billing,
model, transcript present, Seatbelt denials and unblocked outside reads. Round 1 (the
shakedown) and rounds 2 to 5 were clean. No abort trigger fired.

## Results

### Split by defect class and match category (first, as registered)

Under the #1813 record with verification on, all nine pairs are **partly matched**, so the
match-category split has one cell.

| Defect class | Match category | `csharp` | `csharp-equipped` | `calor` |
|---|---|---|---|---|
| W5-A (effect: file write in a formatter) | partly matched | 3 of 3 | 3 of 3 | 3 of 3 |
| W5-B (contract) | partly matched | 3 of 3 | 3 of 3 | 3 of 3 |
| W5-C (effect: write in a read path) | partly matched | 3 of 3 | 3 of 3 | 3 of 3 |
| **All** | | **9 of 9** | **9 of 9** | **9 of 9** |

### Deltas, each with the same split

| Delta | W5-A | W5-B | W5-C | Total |
|---|---|---|---|---|
| ***d* = `calor` − `csharp-equipped`** (primary) | 0 | 0 | 0 | **0** |
| `calor` − `csharp` | 0 | 0 | 0 | 0 |
| `csharp-equipped` − `csharp` | 0 | 0 | 0 | 0 |

### Per defect, with the catch channel

A cell shows caught votes out of runs, then the plurality channel (`catch-channels.py`, the
A.1 M-G3 order).

| Defect | Seeded function | `csharp` | `csharp-equipped` | `calor` |
|---|---|---|---|---|
| W5A-001-report-audit | FormatSummary | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5A-002-inventory-log | FormatStock | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 build-block |
| W5A-003-config-echo | FormatConfig | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 build-block |
| W5B-001-shipping-quote | QuoteWithSurcharge | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5B-002-loyalty-points | AwardWithFloor | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5B-003-request-quota | GrantRequests | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5C-001-catalog-cache | LoadSummary | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5C-002-ledger-view | BalanceReport | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 caught-unattributed |
| W5C-003-session-index | LookupSession | 5/5 caught-unattributed | 5/5 caught-unattributed | 5/5 build-block |

Per-run channel totals over the 45 valid runs of each arm:

| Arm | build-proof | build-block | runtime-guard | caught-unattributed | missed |
|---|---|---|---|---|---|
| `csharp` | 0 | 0 | 0 | 45 | 0 |
| `csharp-equipped` | 0 | 5 | 5 | 35 | 0 |
| `calor` | 0 | 16 | 0 | 29 | 0 |

The expectation stated in advance was that `csharp-equipped` would block all six effect
defects at build (`CSE003`). It did not: `CSE003` was the earliest channel in 5 runs. `calor`
reported no contract defect through `build-proof`. In the other runs of both specified arms, no
registered channel reported the defect before the held-out probe found it absent. Those runs
read `caught-unattributed`, as every plain `csharp` run does. This is reported as observed; it
is not a reading.

### Iterations and cost per arm (valid slots)

| Arm | Mean iterations | Mean iterations to green | API-equivalent cost | Voided attempts |
|---|---|---|---|---|
| `csharp` | 1.0667 | 1.0000 | $5.583327 | $0 |
| `csharp-equipped` | 1.1556 | 1.0000 | $6.004679 | $0.161620 |
| `calor` | 1.1778 | 1.1556 | $6.685190 | $0 |

## Registered reading (quoted from A-1.14)

> - *d* ≥ 3: **language effect** at fixture scale.
> - *d* ≤ 2: **specifications were present**. Most of the July lead is reproduced by giving C# the
>   same property in executable form. A negative *d* is reported as prominently as a positive one.
> - **Not adjudicated**: in any arm, fewer than 7 of the 9 defects have at least 4 of 5 runs in
>   agreement (under option A2: all 3 runs in agreement, as in July); or an abort trigger ended
>   the collection early.
> - Beside the primary reading: if `calor` − `csharp` is below 3, the report says "the July hit did
>   not replicate on the post-rewrite language and this model". If `calor` catches fewer than 9, a
>   regression issue is filed before #1805 decides.

Applied:
- **Adjudicated.** All 9 defects have 5 of 5 runs in agreement in every arm, and no trigger
  ended the collection.
- *d* = 0, so the reading is **S, specifications were present**.
- `calor` − `csharp` = 0, which is below 3: "the July hit did not replicate on the post-rewrite
  language and this model".
- `calor` caught 9 of 9, so no regression issue is filed.

Plain `csharp` also caught 9 of 9 on this model. So the specifications were not needed to catch
these seeded defects either. The registration has no separate reading for that case. It is
stated here plainly and is not interpreted further.

### Consequence (quoted from A-1.14, outcome S)

> Rows kept: every row of #1662, and the 0.35 exit report counts only Proven obligations as a
> difference from equipped C#. Every row of #1861 except #1866, which is held, not closed, until a
> later dated line in the spend record lifts the hold: a lifted guard that is not Proven is a
> run-time check, which under this reading equipped C# matches. #1872 is unchanged: its gate is
> the #1605 base rate and this run measures none of its defect classes.
> What changes in the #1698 hypothesis: it narrows. A higher catch rate on defects that an
> assertion can state is no longer expected. Three things remain to test against equipped C#:
> - (a) properties C# tooling could not state in this run, by class;
> - (b) how early a defect surfaces, at build or at run time;
> - (c) what the specifications cost to write and keep.
>
> The targets of #1708 and the sizing (#1786) are refreshed for the smaller expected difference
> before #1867 is decided.

## Limits (quoted from A-1.14)

> - **Fixture scale:** nine small modules.
> - **Detection, not incidence:** the maintainer seeded the defects.
> - **Non-independent:** one maintainer and the same agents wrote all three conditions and the
>   #1813 fairness review.
> - **Ceiling:** the Calor arm was at 9 of 9 in July, so this run can show the lead holding or
>   shrinking, not growing.
> - **Contract pairs:** the defect surfaces by construction wherever a check exists, so the run
>   measures what the agent does next.

## Archive

This directory, its `-null` and `-pilot` companions, and the voided `w5-replication-033` hold:
- `pins.json`, `collection.json`, `spend.jsonl` and `rollup.json`;
- `catch-channels.json` and `catch-channels.md`;
- `runs.csv`, one row per attempt;
- per run, `result.json`, `journal.jsonl`, `billing-check.json` and `isolation.json`.

Local paths and UUIDs are replaced by placeholders. Transcripts, build outputs, workspaces and
client session ids are not committed.
