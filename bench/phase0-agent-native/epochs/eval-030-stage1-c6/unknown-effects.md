# eval-030-stage1-c6: unknown-effect share of the final sources (#1802 part 2)

This table measures how much of each Calor arm's final code is outside effect checking because
of `unknown`. It covers the 150 valid Calor-arm runs of the Stage 1 epoch (#1605); the C# arm
has no effect rows. No agent was run and nothing was spent: the figures come from the archived
`final-src/` of each run.

**Method.** `eval-report.py --unknown-effects-root` copies each run's `final-src/` into a
scratch project rendered from `templates/calor-arm/CalorArm.csproj.template` and builds it once
with `-p:CalorUnknownEffectReport`. That switch is the compiler's own recorder (#1984): effect
checking on, the strict unknown-call policy, one record per `.calr` file. A share is the
unknown-declared callables over checked callables, and the unknown-charged call sites over
the call sites where the effect pass looked up a contract. Calls to Calor functions in the same
project are not call sites.

**Limits.**

- The measuring compiler is `e699f7397` (0.32.0), not the compiler each arm ran. Arms B and B′
  ran the 0.30 evaluation commit `7095be410`; their effect manifests have changed since, so a
  call charged here is charged under today's contracts.
- Arm A's sources are in v0.29 syntax. Only compilers after #1984 have the recorder, and they
  reject that syntax before the effect pass (`Calor0006`), so all 50 arm A runs are **not
  measurable**. This is not a zero.
- `final-src/` holds `.calr` and `.cs` files only (`run-pair.sh`). An agent-written
  `.calor-effects.json` is not archived; none of these 150 runs has one in `final-src/`, and a
  call such a file covered would be charged `unknown` here.
- The pairs' starters declare no `! unknown`, so on B and B′ the figure shows what agents add.
  Agents added none, and every looked-up call site resolved to a contract. W1-002 has no
  external call site in any run, so its site share has no denominator.
- The `eval-030-stage1-*-null` directories beside this one are null-agent preflights. They
  archive pins and a rollup only, no run and no agent-written source, so they are not
  measurable.

`unknown-effects.json` holds the per-arm and per-pair counts and the not-measurable runs.
`tests/test_stage1_c6_archive.py` checks that the table below is the one `eval_unknown.py`
renders from it.

## Unknown-effect share of final sources (#1802)
Computed by the compiler's unknown-effect recorder (#1984) from each valid run's `final-src/`. `final-src/` holds no agent-written `.calor-effects.json` (run-pair.sh archives .calr and .cs only), so calls such a file covered are charged unknown here.

| Arm | Pair | Runs measured | Callables declaring `! unknown` | Call sites charged `unknown` | Effects assumed (Calor0419) | Most frequent unknown callee |
|---|---|---:|---:|---:|---:|---|
| A | N1-003-csv-row | 0 of 10 | not measurable | not measurable | not measurable | not measurable |
| A | W1-002-usage-billing | 0 of 10 | not measurable | not measurable | not measurable | not measurable |
| A | W2-003-window-stats | 0 of 10 | not measurable | not measurable | not measurable | not measurable |
| A | W2-004-interval-clip | 0 of 10 | not measurable | not measurable | not measurable | not measurable |
| A | W3-003-kv-journal | 0 of 10 | not measurable | not measurable | not measurable | not measurable |
| A | all pairs | 0 of 50 | not measurable | not measurable | not measurable | not measurable |
| B | N1-003-csv-row | 10 of 10 | 0 / 40 (0.0%) | 0 / 143 (0.0%) | 0 | none |
| B | W1-002-usage-billing | 10 of 10 | 0 / 50 (0.0%) | 0 / 0 (n/a) | 0 | none |
| B | W2-003-window-stats | 10 of 10 | 0 / 40 (0.0%) | 0 / 60 (0.0%) | 0 | none |
| B | W2-004-interval-clip | 10 of 10 | 0 / 40 (0.0%) | 0 / 120 (0.0%) | 0 | none |
| B | W3-003-kv-journal | 10 of 10 | 0 / 40 (0.0%) | 0 / 252 (0.0%) | 0 | none |
| B | all pairs | 50 of 50 | 0 / 210 (0.0%) | 0 / 575 (0.0%) | 0 | none |
| B-prime | N1-003-csv-row | 10 of 10 | 0 / 40 (0.0%) | 0 / 134 (0.0%) | 0 | none |
| B-prime | W1-002-usage-billing | 10 of 10 | 0 / 50 (0.0%) | 0 / 0 (n/a) | 0 | none |
| B-prime | W2-003-window-stats | 10 of 10 | 0 / 40 (0.0%) | 0 / 53 (0.0%) | 0 | none |
| B-prime | W2-004-interval-clip | 10 of 10 | 0 / 40 (0.0%) | 0 / 120 (0.0%) | 0 | none |
| B-prime | W3-003-kv-journal | 10 of 10 | 0 / 40 (0.0%) | 0 / 245 (0.0%) | 0 | none |
| B-prime | all pairs | 50 of 50 | 0 / 210 (0.0%) | 0 / 552 (0.0%) | 0 | none |

| Arm | Runs not measurable | Reason |
|---|---:|---|
| A | 50 | compile stopped before the effect pass at Calor0006 |

