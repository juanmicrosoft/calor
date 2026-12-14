# REPORT — the Rust cost reading (#1831, 0.33 Part B, option B1)

**Statement fixed in advance:** "This reading measures cost distance only: how far apart C#, Calor and Rust are in tokens and dollars per accepted task on two green-field tasks, with one agent and one model. It is not a benefit test. It is reported, not adjudicated, and no issue waits on its value."

## Readings

| Comparison | `OR-001-csv-row` | `OR-002-kv-journal` | Across tasks |
|---|---|---|---|
| Rust against C# (gating comparator) | Rust costs less than C# here. | Rust costs more than C# here. | **mixed** |
| Calor against Rust (a distance) | Calor costs more than Rust here. | Calor costs more than Rust here. | more on both tasks |

The Rust-to-C# reading is **mixed**: the two tasks disagree, so there is no pooled figure.
On the token ratio, the Rust-to-C# interval includes 1 on both tasks. Calor against Rust: the cost ratio is about 2 and the token ratio about 2.5 on both tasks.
Part B registers no Calor-against-C# reading. The analyser's Calor/C# ratios appear in the table
below as descriptive figures only.

Following Part B, none of these readings is a safety benefit or deficit of any language. They
are reported, not adjudicated, and no issue waits on them. No figure is compared with #1605 or
any other epoch.

**Client deviation.** Part B registers Claude Code `2.1.326`. The operator's Homebrew client had
auto-updated, so every Part B run used **`2.1.332 (Claude Code)`**: the profile pilot, the null
pass, the pilot and the epoch. The model and billing are unchanged: every run reports only
`claude-opus-5-5`, and every per-run billing check passed. No trigger covers the client version.
The deviation was found after the outcomes had been read. The epoch is therefore published as
collected and not re-collected. These readings are **conditional on that patch-version
deviation**. The record's pin line states the deviation, and A-1.15.1 now asks future
registrations to pin the client by install path.

## Ratios (90% bootstrap interval)

The method: 10,000 resamples of runs within each arm, seed 1831, percentile
interval (type 7). Tokens are the sum of input, cache-creation, cache-read and output
tokens.

Rows for calor / csharp are descriptive; Part B registers no reading for them.

| Task | Ratio | Measure | Value | 90% interval | Interval |
|---|---|---|---|---|---|
| `OR-001-csv-row` | rust / csharp | cost per accepted task | 0.946 | [0.905, 0.990] | wholly below 1 |
| `OR-001-csv-row` | rust / csharp | tokens per accepted task | 0.913 | [0.828, 1.010] | includes 1 |
| `OR-001-csv-row` | calor (initialized) / rust | cost per accepted task | 2.103 | [1.962, 2.265] | wholly above 1 |
| `OR-001-csv-row` | calor (initialized) / rust | tokens per accepted task | 2.492 | [2.242, 2.803] | wholly above 1 |
| `OR-001-csv-row` | calor (initialized) / csharp | cost per accepted task | 1.990 | [1.861, 2.137] | wholly above 1 |
| `OR-001-csv-row` | calor (initialized) / csharp | tokens per accepted task | 2.275 | [2.025, 2.577] | wholly above 1 |
| `OR-002-kv-journal` | rust / csharp | cost per accepted task | 1.080 | [1.046, 1.117] | wholly above 1 |
| `OR-002-kv-journal` | rust / csharp | tokens per accepted task | 1.005 | [0.911, 1.121] | includes 1 |
| `OR-002-kv-journal` | calor (initialized) / rust | cost per accepted task | 1.926 | [1.851, 2.004] | wholly above 1 |
| `OR-002-kv-journal` | calor (initialized) / rust | tokens per accepted task | 2.529 | [2.383, 2.684] | wholly above 1 |
| `OR-002-kv-journal` | calor (initialized) / csharp | cost per accepted task | 2.080 | [1.981, 2.182] | wholly above 1 |
| `OR-002-kv-journal` | calor (initialized) / csharp | tokens per accepted task | 2.542 | [2.257, 2.873] | wholly above 1 |

## Cells

An accepted task passes the #1830 process-level oracle. "Iterations to green" and the #1760
first-build pass rate are descriptive.

| Task | Arm | Slots | Valid | Accepted | Cost per accepted task | Tokens per accepted task | Iterations to green | First-build pass rate | Arm cost |
|---|---|---|---|---|---|---|---|---|---|
| `OR-001-csv-row` | calor (initialized) | 10 | 10 | 10 | $0.2496 | 199,677 | 1.00 | 1.00 | $2.495518 |
| `OR-001-csv-row` | csharp | 10 | 10 | 10 | $0.1254 | 87,766 | 1.00 | 1.00 | $1.254214 |
| `OR-001-csv-row` | rust | 10 | 10 | 10 | $0.1187 | 80,114 | 1.00 | 1.00 | $1.186709 |
| `OR-002-kv-journal` | calor (initialized) | 10 | 10 | 10 | $0.2527 | 204,403 | 1.00 | 1.00 | $2.526532 |
| `OR-002-kv-journal` | csharp | 10 | 10 | 10 | $0.1215 | 80,417 | 1.00 | 1.00 | $1.214530 |
| `OR-002-kv-journal` | rust | 10 | 10 | 10 | $0.1312 | 80,825 | 1.00 | 1.00 | $1.311780 |

Every cell is measurable: 10 of 10 runs were valid, against the 80% floor. Every arm accepted
every run on the first build, so iterations and first-build rates do not separate the arms.

## Pins

| Field | Value |
|---|---|
| Harness and product | `b79971693ce53ac30d2788e656fe29a64a805a66` (main after #2102), the Part B pin in the record |
| Client | **`2.1.332 (Claude Code)`**; registered `2.1.326` (see the deviation above) |
| Model | `claude-opus-5-5`, in `CLAUDE_MODEL` and `pins.json`; confirmed by every per-run billing check |
| Route | A-1.13 subscription route: OAuth token by file descriptor, Max subscription, usage credits off (maintainer-attested) |
| Arms | `csharp`; `calor-init` (`calor` in the workspace `calor init` writes, syntax 0.30); `rust` (#1828), Rust 1.100.1 with clippy |
| Tasks | `OR-001-csv-row` and `OR-002-kv-journal` (`tasks/neutral-oracle`, #1830) |
| Order | One epoch, interleaved round by round, pair by pair, arm by arm |
| .NET SDK | `10.0.405` |
| Limits | spend ceiling: what remained of $250 after the pilots; $0.55 per run; `--heuristic-outside-read flag`, `--stop-on-denial`, `--stop-consecutive-invalid` |

The harness's dirty-suite count was 1 at the pilot and 2 at the epoch. Both were the harness's
own untracked output directories for the null pass and the pilot, not source changes.

## Collections

| Collection | Kind | Attempts | Valid | Seatbelt denials | API-equivalent cost |
|---|---|---|---|---|---|
| [`b1-profile-pilot-1`](../b1-profile-pilot-1/) | unregistered profile pilot at `ef24ea7bb`, counted against the ceiling | 8 | 5 (3 invalidated by the transcript heuristic before flag mode was registered for Part B) | 0 | $1.313118 |
| [`rust-b1-033-null`](../rust-b1-033-null/) | zero-cost pass: no model call; the starter-only control fails every case on every arm | 6 | — | 0 | $0 |
| [`rust-b1-033-pilot`](../rust-b1-033-pilot/) | registered 3-run pilot (one per arm on `OR-001-csv-row`) | 3 | 3 | 0 | $0.526101 |
| `rust-b1-033` (this directory) | registered epoch | 60 | 60 | 0 | $9.989284 |

The epoch completed (`collection.json`: `status` `complete`, 60 attempts, 60 results, no unpriced
attempt). No abort trigger fired: no run went above $0.55, no denial was recorded, no slot was
invalid and no model other than the pin appeared.

**Spend.** Part B realised **$11.828503 API-price-equivalent of the $250 ceiling**
($1.313118 + $0.526101 + $9.989284). The actual charge was $0.

## Files

- `runs.csv`: one row per run with arm, task, validity, acceptance, iterations, cost, model,
  token counts, turns and denials.
- `readings.json`: the output of `bench/phase0-agent-native/rust-cost-analyze.py` on this
  epoch (#2099, committed and tested before any paid run).
- Per run: `result.json`, `journal.jsonl`, `billing-check.json`, `isolation.json`.
- `pins.json`, `collection.json`, `spend.jsonl`, `rollup.json`.

Local paths are replaced by placeholders and session identifiers by `<uuid>`. Transcripts are not
published.

## Limits

This covers two small green-field tasks, one agent, one model and 10 runs per cell. The interval
is a bootstrap over runs; it does not cover task sampling. Agent-results-by-language figures from
outside sources are collected in the external anchor
([`external-anchor-agent-results-by-language.md`](../../../../docs/plans/external-anchor-agent-results-by-language.md),
#1829). They are context only and are not compared with these figures.
