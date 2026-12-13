# REPORT — #1645 re-run (A-1.14 Part B)

**Readings, as registered.**
- **All three regressed pairs read *Recovered*** (`N1-003-csv-row`, `W3-003-kv-journal`,
  `W2-003-window-stats`). The A-1.13 item-7 regression rule no longer fires against this
  epoch's arm `A` on iterations-to-green or cost.
- **Green-field close rule (A-1.13 item 6), penalised pool: *Not resolved*.** `calor` /
  `csharp` iterations-to-green is 1.050 [1.000, 1.150], below its 1.3 margin. Cost is 1.510
  [1.468, 1.557], an interval that straddles its 1.5 margin.
- **Base rates on the #1789 pairs (A-1.13 item 8): *not measurable* for null, missing case and
  resource leak.** The Calor arm had 29 valid runs on pairs with opportunities, against a floor
  of 30 (14 for resource leak, which only `N1-007` has). No run had an event of any of the three
  classes.

Every figure is from this epoch alone. No figure is compared with #1605 or any other epoch
(`agent-native-gates.md:12`). Costs are API-price-equivalent `total_cost_usd`; the actual
charge was $0.

## Pins

| Field | Value |
|---|---|
| Registration | Annex A-1.14 Part B, with A-1.14.1; spend record `docs/plans/0.32-paid-run-registration.md` |
| Decision line | `Authorised: 2026-12-10, Part B, 150 runs, ceiling $600` (decisions 5 to 8: per-run limit $0.55, build-time verification on for the Calor arm, subscription route, `claude-opus-5-5`) |
| Product | `calor`: `619404fbd337212ede58a6249bc879e682c0eb8f` (#1807), definition `calor-619404fbd-primer`, `--exemplar` = that commit's shipped `agent-syntax-exemplar.md`, build-time verification **on** (decision 6). `A`: `v0.29.0` `d82f3ae95175ecd09581c6922701706be72b0ca9` with the A-1.13 primer `registrations/eval-0.30-primers/arm-a.md`, verification off. `csharp`: the 0.30 pair copies (`csharp-0.30`). |
| Harness commit *H*_B | `7ab96421dda35933006fd92c83194a13622cfb5d` (main), pinned in #2085 at 2026-12-13T06:22:46Z, before `startedAt` 2026-12-13T06:29:26Z; `suiteDirtyFiles` 0 |
| Model, client | `claude-opus-5-5`, Claude Code `2.1.326`; every run's `modelUsage` names only the pin; billing check `ok` on every attempt |
| Pairs and arms | Regressed pairs `N1-003-csv-row`, `W3-003-kv-journal`, `W2-003-window-stats`: `calor`, `csharp`, `A`, 10 runs each. #1789 pairs `N1-006-legacy-message-keys`, `N1-007-message-overrides` (#2057): `calor`, `csharp`, 15 runs each. Interleaved by round, then pair, then arm: rounds 1 to 10 cover all five pairs and rounds 11 to 15 the #1789 pairs. **150 slots, 172 attempts.** |
| Isolation | Seatbelt; 0 Seatbelt denials in any attempt of the epoch, its null pass or its pilot |

```bash
CLAUDE_MODEL=claude-opus-5-5 python3 bench/phase0-agent-native/run-arms-epoch.py \
  --epoch rerun-1645-033 --arms "calor-619404fbd-primer csharp-0.30 arm-a-v0.29.0" \
  --verify calor-619404fbd-primer --runs 10 \
  --pair-runs N1-006=15 --pair-runs N1-007=15 \
  --pair-arms N1-006=calor-619404fbd-primer,csharp-0.30 \
  --pair-arms N1-007=calor-619404fbd-primer,csharp-0.30 \
  --pairs "N1-003 W3-003 W2-003 N1-006 N1-007" \
  --confirm-live --spend-ceiling 599.526492 --run-cost-limit 0.55 \
  --oauth-token-file <token-dir>/claude-oauth-token
```

Analysis, written before the run (#2030, #2086):

```bash
python3 bench/phase0-agent-native/rerun-1645-analyze.py extract <epoch> analysis-runs.csv \
  --converted-pairs "N1-006-legacy-message-keys N1-007-message-overrides"
python3 bench/phase0-agent-native/rerun-1645-analyze.py compare analysis-runs.csv \
  --converted-pairs "N1-006-legacy-message-keys N1-007-message-overrides" > readings.json
python3 bench/phase0-agent-native/eval-report.py <epoch> --thresholds <eval-0.30.json, item 8 armLabel "calor">
```

Item 8 is registered in `registrations/eval-0.30.json` with `armLabel: "B"`, the #1605 label.
A-1.14 applies it "unchanged to this epoch's Calor arm", which is labelled `calor`. The
thresholds file passed to `eval-report.py` is that registration with only `armLabel` changed
to `calor`. Its static opportunities are the reviewed sites in `eval-reference-audit.json`
(#2086, copied from #2057): Calor null 36, missing case 11, resource leak 5.

## Spend against the ceiling

| Collection | Runs | API-equivalent |
|---|---|---|
| `rerun-1645-033-null`, zero-cost pass | 13 | $0 |
| `rerun-1645-033-pilot`, one run per arm on `N1-003-csv-row`, not read | 3 | $0.473508 |
| **`rerun-1645-033`, registered epoch** | 172 attempts | **$33.030871** |
| **Part B total** | | **$33.504379 of $600** |

The dearest attempt cost $0.3810, below the $0.55 per-run limit.

## Every run

`runs.csv` lists all 172 attempts, and `analysis-runs.csv` lists the 150 registered slots. No
abort trigger fired:
- **23 invalid attempts**, all `outside-read` from the transcript heuristic, all with **zero
  Seatbelt denials**: 13 on `N1-006-legacy-message-keys` and 10 on `N1-007-message-overrides`,
  none on the regressed pairs. They are shell words such as `/SetOverride/,$p`, `/exists` or
  `/Dutch.bak`, and failed writes under `/private/tmp`. A-1.14 classes these as flagged for
  review, not an abort. 22 were voided and retried; the voided attempts are under `void/`.
- **One slot stayed invalid after both retries**: `N1-007-message-overrides/calor/run-15`. No arm
  had two consecutive invalid slots.
- No run was censored. Every valid run passed its hidden tests.

The operator checked every round for validity fields: invalid, model, billing, canary,
transcript present, Seatbelt denials and unblocked outside reads. No round failed except the
final `N1-007` slot above.

## Results

### Per pair and arm (valid runs)

| Pair | Arm | Slots | Valid | Censored | Mean iterations to green | Mean cost |
|---|---|---|---|---|---|---|
| N1-003-csv-row | `A` | 10 | 10 | 0 | 1.100 | $0.1993 |
| N1-003-csv-row | `calor` | 10 | 10 | 0 | 1.100 | $0.1787 |
| N1-003-csv-row | `csharp` | 10 | 10 | 0 | 1.000 | $0.1165 |
| W3-003-kv-journal | `A` | 10 | 10 | 0 | 1.000 | $0.1817 |
| W3-003-kv-journal | `calor` | 10 | 10 | 0 | 1.000 | $0.1762 |
| W3-003-kv-journal | `csharp` | 10 | 10 | 0 | 1.000 | $0.1184 |
| W2-003-window-stats | `A` | 10 | 10 | 0 | 1.000 | $0.1698 |
| W2-003-window-stats | `calor` | 10 | 10 | 0 | 1.000 | $0.1590 |
| W2-003-window-stats | `csharp` | 10 | 10 | 0 | 1.000 | $0.1204 |
| N1-006-legacy-message-keys | `calor` | 15 | 15 | 0 | 1.667 | $0.2010 |
| N1-006-legacy-message-keys | `csharp` | 15 | 15 | 0 | 1.000 | $0.1647 |
| N1-007-message-overrides | `calor` | 15 | 14 | 0 | 2.357 | $0.3060 |
| N1-007-message-overrides | `csharp` | 15 | 15 | 0 | 1.000 | $0.2323 |

### Ratios to this epoch's `csharp` arm (item 5), 90% bootstrap intervals

Means within each pair; pools are the median of pair ratios. There are 10,000 resamples within
each pair and arm, seed 1645, with type-7 percentiles. Input tokens are uncached input.

| Pair or pool | Arm / `csharp` | Iterations to green | Cost | Input tokens | Output tokens | Turns |
|---|---|---|---|---|---|---|
| N1-003-csv-row | `calor` | 1.100 [1.000, 1.300] | 1.533 [1.472, 1.601] | 1.400 [1.250, 1.583] | 1.198 [1.130, 1.272] | 1.400 [1.250, 1.583] |
| N1-003-csv-row | `A` | 1.100 [1.000, 1.300] | 1.710 [1.642, 1.787] | 1.350 [1.200, 1.528] | 1.458 [1.379, 1.546] | 1.350 [1.200, 1.528] |
| W3-003-kv-journal | `calor` | 1.000 [1.000, 1.000] | 1.488 [1.432, 1.551] | 1.238 [1.130, 1.369] | 1.118 [1.063, 1.182] | 1.106 [1.000, 1.238] |
| W3-003-kv-journal | `A` | 1.000 [1.000, 1.000] | 1.535 [1.463, 1.606] | 1.071 [0.957, 1.200] | 1.183 [1.124, 1.248] | 0.957 [0.860, 1.075] |
| W2-003-window-stats | `calor` | 1.000 [1.000, 1.000] | 1.320 [1.265, 1.380] | 1.293 [1.190, 1.410] | 0.991 [0.929, 1.061] | 1.325 [1.238, 1.432] |
| W2-003-window-stats | `A` | 1.000 [1.000, 1.000] | 1.410 [1.326, 1.493] | 1.146 [1.024, 1.282] | 0.995 [0.914, 1.087] | 1.175 [1.068, 1.308] |
| Penalised pool (N1-003, W3-003) | `calor` | 1.050 [1.000, 1.150] | 1.510 [1.468, 1.557] | 1.319 [1.223, 1.435] | 1.158 [1.114, 1.206] | 1.253 [1.161, 1.370] |
| Penalised pool | `A` | 1.050 [1.000, 1.150] | 1.622 [1.573, 1.674] | 1.211 [1.119, 1.319] | 1.320 [1.270, 1.376] | 1.154 [1.064, 1.262] |
| All three regressed pairs | `calor` | 1.000 [1.000, 1.000] | 1.488 [1.432, 1.535] | 1.293 [1.214, 1.395] | 1.118 [1.063, 1.173] | 1.325 [1.220, 1.405] |
| All three regressed pairs | `A` | 1.000 [1.000, 1.000] | 1.535 [1.466, 1.606] | 1.146 [1.067, 1.275] | 1.183 [1.124, 1.248] | 1.175 [1.070, 1.289] |
| N1-006-legacy-message-keys | `calor` | 1.667 [1.467, 1.867] | 1.221 [1.141, 1.308] | 1.125 [1.022, 1.247] | 1.024 [0.911, 1.156] | 1.137 [1.024, 1.263] |
| N1-007-message-overrides | `calor` | 2.357 [1.929, 2.786] | 1.317 [1.244, 1.396] | 1.473 [1.330, 1.633] | 1.125 [1.047, 1.218] | 1.473 [1.330, 1.633] |

The #1789 rows carry no threshold, as registered.

### Item 7 regression rule (`calor` / `A`)

| Pair or pool | Measure | Ratio [90%] | Reading |
|---|---|---|---|
| N1-003-csv-row | iterations to green | 1.000 [0.833, 1.200] | no difference resolved |
| N1-003-csv-row | cost | 0.897 [0.860, 0.934] | improvement |
| W3-003-kv-journal | iterations to green | 1.000 [1.000, 1.000] | no difference resolved |
| W3-003-kv-journal | cost | 0.969 [0.934, 1.012] | no difference resolved |
| W2-003-window-stats | iterations to green | 1.000 [1.000, 1.000] | no difference resolved |
| W2-003-window-stats | cost | 0.936 [0.877, 1.004] | no difference resolved |
| Penalised pool | iterations to green | 1.000 [0.917, 1.100] | no difference resolved |
| Penalised pool | cost | 0.933 [0.907, 0.962] | improvement |
| All three regressed pairs | iterations to green | 1.000 [1.000, 1.000] | no difference resolved |
| All three regressed pairs | cost | 0.936 [0.892, 0.978] | improvement |

A regressed pair reads *Recovered* when no item-7 reading on it is a regression, *Not
recovered* when either measure is, and *Too few valid runs* when an arm has fewer than 8 of 10
valid. Every regressed cell has 10 of 10 valid.

The Calor arm here differs from arm `A` in more than the language version. It runs with
build-time verification on (spend record decision 6), and `A` does not. The ratios measure the
two configurations as registered.

### Item 6 close rule (penalised pool, `calor` / `csharp`)

| Measure | Ratio [90%] | Margin | Reading |
|---|---|---|---|
| Iterations to green | 1.050 [1.000, 1.150] | 1.3 | upper bound below the margin |
| Cost | 1.510 [1.468, 1.557] | 1.5 | interval straddles the margin |
| **Close rule** | | | **Not resolved** |

### Item 8 base rates (#1789 pairs, Calor arm)

| Class | Static opportunities | Valid runs on pairs with opportunities | Runs with an event | Reading |
|---|---|---|---|---|
| null | 36 | 29 | 0 | not measurable (fewer than 30 runs) |
| missing case | 11 | 29 | 0 | not measurable (fewer than 30 runs) |
| resource leak | 5 | 14 | 0 | not measurable (fewer than 30 runs) |

As registered, "not measurable" keeps the dependent work's hold (#1869, #1871, #1842); it is
not a zero base rate. Two things make the floor unreachable as designed:
- One `N1-007` Calor slot stayed invalid, leaving 29 runs.
- Resource-leak sites exist only in `N1-007`, which has 15 slots.

### Observed on the #1789 pairs (no reading)

| Pair | Calor first-build pass | C# first-build pass | Calor diagnostic codes (runs hitting) |
|---|---|---|---|
| N1-006-legacy-message-keys | 5 of 15 | 15 of 15 | Calor0125 (10) |
| N1-007-message-overrides | 10 of 14 | 15 of 15 | Calor0125 (4), Calor0100 (2), Calor0102 (1), Calor0410 (1) |

`Calor0125` (`NonPublicEffectRow`) is an own `!` row written on a non-public function. The
converted FluentValidation language classes are `internal`, so every helper the agent adds
there is non-public. #1645's triage row W3 is the same form. Its teaching fix (#1998) is in the
product commit, yet the form recurs on converted code. The diagnostic carries no fix
(`hasFix: false`). This goes to #1645 and #1846 as a finding; it is not a registered reading.

## Fixed after the product commit, not re-measured

- #2027 (teaching: a module `invariant` is a comment, not a check) merged after `619404fbd`.
- `W1-002-usage-billing` (fourth by regression size) was not re-run, as registered.

## Archive

This directory, `rerun-1645-033-null/` and `rerun-1645-033-pilot/` hold:
- `pins.json`, `collection.json`, `spend.jsonl` and `rollup.json`;
- `runs.csv` (every attempt) and `analysis-runs.csv` (the 150 registered slots);
- `readings.json` (items 5 to 7) and `eval-report.json` (item 8 and the report columns);
- per run, `result.json`, `journal.jsonl`, `billing-check.json` and `isolation.json`.

Local paths and UUIDs are replaced by placeholders. Transcripts, build outputs, workspaces and
client session ids are not committed.
