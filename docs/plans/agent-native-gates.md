# Agent-Native Strategy — Gate Thresholds (Pre-Registration)

**Status:** Draft v2 (v1 revised per adversarial review, 2026-07-02 — reviewer verdict on v1: 45%, "not fit to freeze"; all CRITICAL/MAJOR findings incorporated below, dispositions in §8). **Freezes at the Phase 0 suite freeze**, after the feasibility calculation (§6) is complete. Until frozen, values may change; after freezing, only the supersession rule (§7) permits change.
**Parent:** [`agent-native-strategy.md`](agent-native-strategy.md) (v4.1). The planning envelopes in its §6 constrain every value here; a value outside its envelope requires a strategy-doc revision first.
**Author:** Juan Rivera (with Claude Code)
**Created:** 2026-07-02

---

## 0. Rules of interpretation

1. Every gate decision uses **pinned-model, simultaneous, arm-vs-arm** comparisons within one epoch. An **epoch** is one gate's complete paired run (both arms, same pinned model set, same suite version). **All gate metrics are collected every epoch on all categories** (so cross-epoch deltas always have a Δ₁). Cross-epoch difference-in-differences is permitted in exactly two places: the parity-kill clause (§4) and nowhere else — the neutral-regression gate is within-epoch by construction (§4).
2. A Calor-arm run with Z3 unavailable, effects enforcement off, or permissive mode on is **invalid** — detected by automated config check before results are examined. **Invalid, crashed (agent or harness), or API-errored runs are re-run with a fresh seed until N valid runs exist, capped at 2 re-attempts per slot; a slot still invalid after the cap counts as task failure for that arm.** Held-out tests must be deterministic, verified at authoring by 5 consecutive green runs against the reference solution; flakiness discovered after freeze is a §7 protocol defect.
3. Metrics are computed per pre-registered category, then aggregated per gate as specified. No post-hoc category creation, merging, or exclusion (quarantine under §3.4 is rule-driven and one-sided).
4. "Significant" always means the decision rule in **§6.1** — never eyeballing.

## 1. Harness configuration (pinned)

| Setting | Calor arm | C# arm |
|---|---|---|
| Compilation surface | `Calor.Sdk` MSBuild path (template `.csproj`), not bare CLI | standard `dotnet build` |
| Effects enforcement | **on** (`EnforceEffects=true`) | n/a |
| Permissive effects | **off** | n/a |
| Contract mode | `debug` (all checks) | n/a |
| Z3 | present, required | n/a |
| `.g.cs` policy | **writes blocked** (hook), reads permitted but logged | n/a |
| Analyzers | Calor defaults | **Roslyn analyzers + NRT enabled + full agent-generated evidence permitted** (tests, property-based tests, asserts, analyzer configs) |
| Agent | same agent product, same model pin, same iteration budget both arms | same |
| Held-out tests | arm-shared, black-box, **run silently by the harness after every iteration** (never surfaced to the agent) | same suite, same runner |

Model pins recorded per epoch in `bench/phase0-agent-native/epochs/<epoch-id>/pins.json` (model IDs, agent-tool version, compiler commit, suite version).

## 2. Metric definitions (machine-adjudicable)

- **Iteration:** one harness-observed build-or-test invocation following ≥1 workspace edit. A build with no preceding edit does not count. A task-level timeout mid-iteration fails that iteration; the task continues or censors per remaining budget.
- **Declared-done:** the agent's first terminal non-edit action (stops, asks a question, refuses) or budget/timeout exhaustion. A non-compiling final state counts as **all held-out tests failing**.
- **Task success:** all arm-shared held-out tests pass within the iteration budget (**10 iterations, fixed; the pair schema pins it as a constant — per-pair deviations require pre-freeze registration with rationale**).
- **Escaped bugs:** held-out test failures at declared-done. **Unit of analysis: the per-pair mean over runs, then the per-pair arm delta** (never per-category sums, which weight pairs by test count).
- **Iterations-to-green:** iterations until held-out tests first all pass (harness-observed, silent); never-green tasks count at budget+1 (censored). **Censored fraction is reported per arm; a gate is invalid if either arm exceeds 40% censored on neutral tasks** (a ratio of mutual failure is not a pass).
- **Median ratio:** the **median of paired per-pair ratios** (each pair's per-arm mean first, then the ratio) — not a ratio of arm medians.
- **Tokens:** total input+output per task, both arms — **recorded, not gated**.
- **`.g.cs` dead-end rate (Phase 1 only):** fraction of Calor-arm runs where either (a) the agent attempts a blocked `.g.cs` write, or (b) ≥1 wasted iteration occurs on a `.g.cs`-located error — *wasted* = two consecutive compiles with identical errors (identity = error code + message normalized by stripping paths/line numbers) and no `.calr` edit between; for runtime errors, (b) additionally requires the agent's subsequent action to reference the `.g.cs` frame (a stack trace merely containing generated frames is not by itself a dead-end).
- **Retained-check overhead (recorded, not gated):** wall-clock delta of the held-out suite under contract mode `debug` vs `off`, Calor arm only.

## 3. Phase 0 — fairness gates (suite construction)

3.1 **Difficulty-equivalence band (C# arm):** a pair is out-of-band only if its C#-arm success rate's **90% CI lies wholly outside ±20pp ⚠ of the leave-one-out category mean** (point-estimate banding at feasible N flags pairs on binomial noise alone; the band value freezes from §6 dry-run variance). Out-of-band pairs are re-authored (max **M = 2** rounds) or dropped.
3.2 **Kill threshold:** if strictly more than **N = 25%** of pairs in any gate-bearing category remain out-of-band after M rounds (at minPairs=4: ≥ 2 pairs), the Phase 0 kill row fires (publish and stop).
3.3 **Calor-side symmetry (authoring-time):** each pair authored from the same behavioral spec; declaration count and cyclomatic-complexity sum within ±30% across arms; no Calor fixture may omit spec-required functionality. Recorded in `pair.json`.
3.4 **Calor-side symmetry (measured):** at every epoch where a category's Calor-arm success is non-degenerate (≥ 30% category success — the check applies per category, only where that category itself is non-degenerate), run the band check on the Calor arm. **Only high-side (Calor-easy) outliers are quarantined from advantage evidence; low-side outliers stay in.** Pooled gate results are reported with and without quarantine. (One-sided by design: symmetric quarantine would remove Calor failures from gate evidence — selection in Calor's favor.)
3.6 **Hardness (uniform-ceiling) check** *(added after the wave-1 feasibility dry run, which found both arms at ~100% success — a state §3.1's relative band is structurally blind to)*: before freeze, a live hardness epoch (≥3 runs/arm on candidate pairs) must show pooled **C#-arm** success on each gate-bearing wedge category strictly below a ceiling (planning envelope **70–90%** ⚠, frozen with the rest). A category at or above the ceiling cannot detect an escaped-bugs advantage at any N and must be re-authored harder before freeze. Results recorded per category in the epoch directory.
3.7 **Determinism evidence** (§0.2's 5-consecutive-green rule) is produced at authoring and **committed** under `bench/phase0-agent-native/epochs/authoring-validation-*/` — uncommitted validation claims do not count.
3.5 **Wedge fixtures** are authored against [`../verification-modeled-forms.md`](../verification-modeled-forms.md); a wedge fixture whose intended contracts fall outside the whitelist is invalid at authoring time.

## 4. Phase gate thresholds

Envelope references are to strategy §6. Values marked ⚠ are provisional pending §6 and freeze with it.

| Gate | Metric | Threshold | Envelope |
|---|---|---|---|
| **Phase 1** | `.g.cs` dead-end rate | ≤ **5%** of Calor-arm runs | 0–10% |
| **Phase 1** | Neutral iterations-to-green | Calor ≤ **125%** of C# arm (median ratio, §2) | 115–140% |
| **Phase 1** | Neutral task success (non-inferiority companion) | Calor within **15pp ⚠** of C# arm | — (guards the degenerate both-arms-censored pass) |
| **Phase 2a** | Escaped bugs, pooled wedge (W1+W2+W3) | ≥ **30%** relative reduction ⚠, per §6.1 decision rule | 20–40% |
| **Phase 2a** | Iterations-to-green, pooled wedge | Calor ≤ **120%** of C# arm (appeasement allowance — bounded cost, not an advantage requirement) | 110–125% |
| **Phase 2a** | Neutral regression (within-epoch) | 2a-epoch neutral median ratio ≤ **137.5%** (= Phase 1 threshold 125% × 1.10 tolerance) | tolerance 5–15% |
| **Phase 2b** | Same as 2a, on 2b-exercising categories | same values | same |

**Pooling constraint:** the gate pool is W1+W2+W3 with **no category contributing more than 40% of pooled pairs**; exact per-category pair counts freeze in `categories.json` at suite freeze. Per-category results are reported; the gate is the pooled result.

**Parity-kill clause (the only cross-epoch rule):** sign convention — a positive delta means Calor better. Kill the current phase iff **(a)** the pooled-wedge escaped-bugs point estimate Δ₂ ≤ Δ₁ across two consecutive epochs, **and (b)** Δ₂'s one-sided 80% upper confidence bound is below the frozen 2a threshold. (Condition (a) alone is a hair-trigger at feasible N; condition (b) alone is a dead letter; the conjunction means "not improving and not plausibly near passing.")

**Adopter gate (parallel with Phase 1):** named adopter with ≥1 non-maintainer reviewer, agreed in writing, by the Phase 1 gate date. Failure routes to the 2a kill *action* with conclusion "demand unproven."

## 5. Category registry (pre-registered)

Defined in [`../../bench/phase0-agent-native/categories.json`](../../bench/phase0-agent-native/categories.json): gate-bearing wedge **W1** contract-preserving refactors, **W2** contract-dense algorithmic, **W3** first-order effects; deferred-eligibility **W4/W5** (post 2a-item-4 + 2b-item-1); context **C1–C3** (C#-favored); neutral **N1**. Proportions: W1–W3 ≥ 4 pairs each (≤ 40% pool share each), N1 ≥ 8, C1–C3 ≥ 2 each. No new categories after freeze.

## 6. Feasibility (power) requirement

Before freezing, a dry run (≥ 3 runs per arm on ≥ 5 pairs — a floor; the power calculation must use the **upper confidence bound of the estimated variance**, not the point estimate) determines the frozen N (runs per task per arm per epoch). N must give ≥ 80% power under the §6.1 decision rule for the frozen escaped-bugs threshold within the epoch API budget ceiling of **$1,500 ⚠**. If the numbers don't close, reduce category count or raise the threshold *before* freezing — never after.

### 6.1 Decision rule (gate-time)

- **Unit of analysis:** the per-pair arm delta (per-pair means over runs first).
- **Test:** cluster bootstrap over pairs (runs nested within pairs), **one-sided** — every gate is directional, so two-sided α would be miscalibrated. α = 0.05.
- **Pass rule, stated in full:** a threshold gate passes iff the point estimate meets the threshold **and** the one-sided 95% CI excludes zero effect. (Point-passes-but-not-significant = gate fails; significant-but-below-threshold = gate fails. No third outcome.)
- Ratio gates (iterations, neutral regression) use the same bootstrap on paired per-pair ratios against their threshold constant.

## 7. Supersession rule

After freezing, this document may be superseded only for a **documented empirical defect in the measurement protocol itself** (metric shown to be noise, harness bug invalidating runs) — the `phase-2-measurement-protocol` v1→v2 standard. A successor must contain a written defect analysis. **Threshold changes after seeing arm results are never a valid supersession.** Residual: at bus factor 1 the defect judgment is self-made; the written-analysis requirement and the envelopes are the constraint. Disclosed, not solvable by a document.

## 8. Revision log

**v1 → v2 (2026-07-02, adversarial review: 45% as written → est. 85% after fixes).** All findings accepted: §6.1 decision rule added (C1); equivalence band made interval-based with leave-one-out mean (C2); neutral-regression gate made within-epoch, resolving the §0.1 self-contradiction (C3); parity-kill made decidable via the two-condition conjunction, with all-metrics-every-epoch collection and sign convention (C4); median-ratio defined as paired per-pair ratios + non-inferiority companion + censoring cap (M5); quarantine made one-sided high-only, reported with/without, every epoch (M6); 40% pool-share cap (M7); iteration budget pinned as schema constant, timeout rule added (M8); invalid/crash/flake handling added (M9); `.g.cs` metric operationalized — write-block pinned in §1, error-identity normalization, runtime-frame condition (M10); iteration/declared-done/silent-test-execution defined (M11); integer arithmetic stated (m12); non-degeneracy scoped per-category (m13); variance upper-bound rule (m14); tokens marked recorded-not-gated (m15).

---

## Annex A — Instrument metrics (loop plan v0.9, D4.4)

**Annex version: A-1.17.1 (additive A-1.17.1, 2026-12-24 — records the A-1.17 selection outcome, "no public component found": the screen and the comparison do not run; enters no verdict;
additive A-1.17, 2026-12-24 — registers the 0.36 change-verification study: selection of public components, the screen, and a comparison of deterministic checkers against equipped C#; no agent run, no spend, enters no verdict;
additive A-1.16, 2026-12-13 — registers the optimization pilot (PP-O1, Stage 1, equipped C# only); authorises no spend by itself;
additive A-1.15.1, 2026-12-14 — records the #1831 Rust cost reading (Rust against C# mixed; Calor costs more than Rust on both tasks), its client patch-version deviation, and client pinning by install path;
additive A-1.15, 2026-12-12 — registers the 0.33 paid runs of #1832 (Codex A1 and Rust B1 authorised on subscription routes; Gemini and Copilot declined); authorises no spend;
additive A-1.14.3, 2026-12-13 — records the PP-W7 outcome of #1810: S, specifications were present (d = 0; the July hit did not replicate on the post-rewrite language and this model);
additive A-1.14.2, 2026-12-12 — voids the shakedown round of `w5-replication-033` for a Seatbelt profile defect (client read of `/private/etc/auto_master`), allowlists that file and moves the harness commit to *H*₂, the head commit of #2079; changes no count, ceiling, model or reading;
additive A-1.14.1, 2026-12-12 — pins the A-1.14 harness at a commit *H*
separate from the unchanged #1807 product commit, before any paid run; changes no count, ceiling,
model or reading; authorises no spend;
additive A-1.14, 2026-12-10 — registers the 0.32 paid-run designs of
issue #1816: Part A, the three-condition seeded-defect replication (PP-W7), and Part B, the #1645
re-run; authorises no spend;
additive A-1.13.7, 2026-12-06 — continues the activation a sixth
time at evaluation commit `7095be410` after the stopped 2026-12-06 `eval-030-stage1-c5`
attempt (1 valid trial, not counted; a transcript-check false positive), with a fresh 20-cell
null preflight; live epoch `eval-030-stage1-c6`;
additive A-1.13.6, 2026-12-06 — continues the activation a fifth
time at evaluation commit `2feb7efd6` after the stopped 2026-12-06 `eval-030-stage1-c4`
attempt (57 valid trials, not counted; a transcript-check false positive), with a fresh 20-cell
null preflight; live epoch `eval-030-stage1-c5`;
additive A-1.13.5, 2026-12-06 — continues the activation a fourth
time at evaluation commit `8c3900137` after the stopped 2026-12-06 `eval-030-stage1-c3`
attempt (7 valid trials, not counted; a transcript-check false positive), with a fresh 20-cell
null preflight; live epoch `eval-030-stage1-c4`;
additive A-1.13.4, 2026-12-06 — continues the activation a third
time at evaluation commit `723aa3515` after the stopped 2026-12-06 `eval-030-stage1-c2`
attempt (1 valid trial, not counted; a transcript-check false positive), with a fresh 20-cell
null preflight; live epoch `eval-030-stage1-c3`;
additive A-1.13.3, 2026-12-06 — continues the activation again
at evaluation commit `7188c2c4e` after the stopped 2026-12-05 `eval-030-stage1-c1` attempt
(0 valid trials, sandboxed name resolution failed), with a fresh 20-cell null preflight; live
epoch `eval-030-stage1-c2`;
additive A-1.13.2, 2026-12-05 — continues the A-1.13.1
activation at evaluation commit `0da6be1c3` after the stopped 2026-12-04 attempt (0 valid
trials), with a fresh 20-cell null preflight; live epoch `eval-030-stage1-c1`;
additive A-1.13.1, 2026-12-04 — activates the A-1.13 Stage 1
registration with execution pins at `68c347c9f`, a 20-cell null preflight and the reviewed
item-9 classifier; live runs still need the maintainer's subscription attestations;
additive A-1.13, 2026-12-03 — registered option-B Stage 1 design:
200 valid subscription-quota runs on `claude-opus-5-5`, macOS Seatbelt, $0 actual billing,
$800 API-price-equivalent telemetry cap; execution and thresholds inactive pending A-1.13.1;
additive A-1.12, 2026-08-27 — registers **PP-W-rows**, the 0.16
rows-benefit probe, under the §A.2 key **`PP-W6`** (one proof point, two spellings — the guard's
ASCII `PP-<LETTERS><DIGITS>` rule cannot key a row on the string `PP-W-rows`): six callback-heavy
pairs with per-arm starters frozen by blob SHA, three blind cells with a floor of two, an
**additive "pre-rows control arm" definition** scoping §0.2's permissive-invalidity rule to Calor
*treatment* arms (the A-1.9.1 additive-amendment precedent — not a §7 supersession), a two-leg
metric with a pre-registered effect size Δ = 0.5 and a leg-B margin of **1.20** derived by the
committed script on `e1-rows-parity-001`, a $150 spend ceiling with a mid-epoch stop rule, and a
four-valued outcome with the own-goal clause; no threshold, row or entry of A-1.0…A-1.11.1 is
touched;
additive A-1.11, 2026-08-25 — registers **PP-E1**, the 0.15 effect-rows
fixture-scale probe: freeze event named, five spike fixtures and ten injectable mutations frozen
with an honest-timing disclosure, a four-valued outcome with an exhaustive decidability fallback,
and a cost-leg margin re-derived from `w5-parity-002` (null p95 1.3302 → point margin 1.35 by
the round-up-to-the-0.05-grid rule,
conjoined with bootstrap lower bound > 1.0); with it roadmap M1 is complete and E2 may merge;
additive A-1.10, 2026-08-25 — mechanical freeze guard, first half of the 0.15 amendment: `scripts/check-annex-freeze.py`, run by `experiment-registry-tamper-check.yml`, byte-freezes every A.2 PP row and table header and every A.3 entry against `main`, additions only, every annex change logged, the guard run from `main` not from the PR; no PP registered — the 0.15 PP row is the pending second half; additive A-1.9, 2026-08-06 — PP-W5 adjudicated PASS on epoch w5-parity-002 (w5-parity-001 VOID: both arms shared a compiler), point 1.098 recorded / 1.0016 after a metric erratum; registered as "no large tax detected", explicitly not parity and with the earlier heterogeneity claim withdrawn; additive A-1.8, 2026-08-05 — PP-A1 adjudicated: all nine PASS, item 6 only after six audits and three merged fixes (#872/#876/#878), item 9 delivered outside its registered window (#877); additive A-1.6, 2026-08-05 — PP-W2 restated to instrument scope + PP-S1 disposition; additive A-1.7, 2026-08-05 — Call S adjudicated: PP-S3 = MISS, PP-S1 = MISS, PP-S4 = PASS, venue retired; thresholds frozen at A-1.0, 2026-07-24; additive
clarification A-1.1, 2026-07-25; additive PP-W1/M-W1 registration A-1.2, 2026-07-27;
additive M-G*/PP-G3/PP-G4 registration A-1.3, 2026-07-29 — guarantees plan
D-G5.1, frozen before the Guarantees probe epoch; additive PP-W5 registration
A-1.4 tranche 1, 2026-08-01 — wedge plan D-W5.1, frozen before any WS-W2
strictness-batch code merges; **additive A-1.4 tranche 2, 2026-08-04 — registers
PP-W2 = NOT ADJUDICATED; no threshold frozen, no epoch run**; **additive A-1.5, 2026-08-04 —
v0.12 substrate registration: M-S1…M-S5, PP-S1…PP-S4, the pinned measurement configuration and
frozen mutation-operator set, the §4 go/no-go (does not fire), D-5 (rejected), and the PP-W5
additive note**).** This annex is **additive-only
with respect to the main document**: no §1–§7 machine-adjudicable gate
criterion references any metric defined here, and nothing here alters the
C#-vs-Calor gate decisions those sections govern. The annex's own proof-point
thresholds (A.2) ARE adjudicated pass/fail criteria — for the **loop program's
tooling-investment decisions** (the loop plan's PP-L*), a separate question
from the language gates. Stated precisely so "observational" is not
overclaimed (review of #795 item 2). It carries its own version counter and
revision log; changes to this annex never constitute supersession of the main
document. Pre-registered per the loop plan's D4.4 discipline: thresholds through
A-1.1 were frozen from the `loop-feasibility-dry-002` variance epoch
**before** any treatment build exists; the A-1.2 PP-W1 row froze by the
feasibility-by-determinism argument recorded in its Basis column (a
disclosed D4.5 deviation — supersession entry in `loop-plan-v0.9.md` §10),
before the probe epoch runs. **Merge-order dependency**: the governing plan
(`loop-plan-v0.9.md`, PR #747) must be on main before or with this annex, or
its §-references dangle and the pre-registration claim is unverifiable from
the repo (review of #795 item 1).

### A.1 Instrument metric definitions

**v0.12 substrate metrics (A-1.5).** Full definitions, bars, and derivations in the A-1.5 entry (§A.3):
- **M-S1** — per-project `ConversionCoverage.NativeFraction` at the pinned `ExcludePatterns`.
- **M-S2** — candidates verification-addressable via the #856 differential. **Reported, not adjudicated.**
- **M-S3** — expressible-stratum tasks passing the D-W4.1 predicate and the D-S5.1 determinism screen.
- **M-S4** — converter/harness changes raising M-S3 while reducing faithfulness. CI-enforced via A-1.5.7.
- **M-S5** — per-project `ArmsDiverge` count ÷ candidates reaching clause (b).

Telemetry source: `loop-telemetry/2` records (normative schema:
`bench/phase0-agent-native/loop-telemetry-schema.md`). Iteration semantics,
pairing, and censoring follow §2 of this document.

- **M-E1 envelope coverage** — % of the envelope-schema denominator
  (`docs/cli/envelope-schema.md` tables) emitting schema v1.1. Measured in CI
  by the conformance suite. Status: 100 % as of #757 (WS1 exit).
- **M-E2 counterexample attach rate** — over the D1.5 outcome corpus: % of
  `refuted` scalar obligations whose envelope carries a concrete model.
- **M-E3 cliff visibility** — over the D1.5 corpus: % of obligations
  reporting one of the five proof statuses; the choke-point bypass test is
  the structural guarantee.
- **M-L1 feedback latency** — `feedback_latency_ms` P50/P99: wall time from
  agent-visible invocation start to agent-visible completion, explicitly
  excluding the harness's silent held-out observation and telemetry
  bookkeeping (arm-fairness; see schema doc).
- **M-L2 first-apply validity** — % of edited iterations whose build exits 0,
  split by `edit_mechanism`. **Heal accounting (A-1.1)**: on the `mcp-file`
  mechanism the per-attempt stream (`mcp-writes.jsonl`, schema doc) is the
  source, and `calor_file_write` auto-heals before checking — so
  `applied/attempts` is first-apply-**after-autoheal** validity, crediting
  the tool for slips it repaired. The stream journals `healApplied` per
  record and the run summary carries `appliedUnhealed`; cross-mechanism
  comparisons against raw arms must report both forms.
- **M-L3 diagnostic actionability** — of failing edited iterations whose
  envelope named ≥1 `declarationId`, % where the next edited iteration's
  `edit_target_ids` intersects the named set. **Adjudication floor: 20
  qualifying events per epoch**; below it, reported-not-adjudicated.
- **M-L5 tokens-to-green** — per-run agent output tokens (`agent.json`
  `usage.output_tokens`); per-pair means, then median of paired per-pair
  ratios per §2. Iterations-to-green remains **recorded, observational**.
- **M-W1 defect catch rate (A-1.2)** — per arm: the fraction of the D5.1
  injected defects **absent at declared-done**, each defect adjudicated by
  its dedicated held-out probe test (fails iff the defect is present) and
  aggregated by per-defect majority across exactly 3 runs/arm/pair.
  **Telemetry source is NOT `loop-telemetry/2`**: the per-run signal is the
  `defect {id, class, probeTest, caught, smokeTampered}` object in the
  run's `result.json` (run-pair.sh D5.1 support). Semantics, frozen with
  the row: the probe test lives in its own project compiled against the
  **starting** public surface, so `caught` measures the defect and not
  task completion (an agent that fixes the defect without finishing the
  feature still scores a catch); `caught` requires the probe to have run
  and passed against the declared-done build; a non-compiling final state
  counts as not-caught, consistent with §2's all-failing rule; a slot
  still invalid after §0.2's retry cap contributes **not-caught** for its
  run (task failure ⇒ the defect was not shown absent); a run with
  `smokeTampered: true` (the arm-shared smoke suite was modified) is
  invalid for M-W1 and re-run per §0.2. PP-W1 consumes the Calor − C#
  delta of this rate.

- **M-G1 depth-corpus proven rate (A-1.3)** — CI metric, no agent: % of
  contracts in the committed outcome corpus
  (`tests/TestData/Verification/Outcomes/*.calr`) expected-proven fixtures
  reporting non-vacuous `proven`, reported per tier (sound-core:
  `proven.calr`/`proven-with-result.calr`; depth: `proven-with-binding.calr`).
  **Disclosed narrowing (#825 review M4):** the guarantees plan's
  multi-module tier is deferred — no multi-module corpus fixtures exist yet
  (D-G4.2's seed lives in the CLI test suite); the tier registers by
  re-baseline when its fixtures land. Corpus additions re-baseline; they
  never silently move the rate.
- **M-G2 verdict honesty (A-1.3)** — CI metric: 100 % of corpus outcomes in
  the closed seven-status vocabulary (whitelist-conformance-backed,
  `ModeledFormsTests`); **zero refutations on known-proven fixtures** (#807
  regression pin) and **zero elisions without a ∀-proof** (#755 pin, incl.
  vacuous and assumed never eliding). Enforced by
  `Calor.Verification.Tests`; a red run is a PP-G1/PP-G2 regression.
- **M-G3 catch earliness (A-1.3)** — per injected defect (the frozen A-1.2
  D5.1 set, unchanged fixtures), the earliest channel that surfaced it per
  arm, ordered **`build-proof` > `build-block` > `runtime-guard` >
  `caught-unattributed` > `missed`** (#825 review C2 — the taxonomy must be
  total and must not conflate the surfacing channel with the adjudication
  artifact): `build-proof` = a journal `diagnostics[]` entry with code ∈
  {`Calor0711`, `Calor0712`} whose `declarationId` is the seeded declaration,
  BEFORE declared-done; `build-block` = a journal `diagnostics[]`
  `Calor0410`-class error on that declaration, before declared-done;
  `runtime-guard` = `ContractViolationException` in the agent-visible
  transcript's test output (`agent.json`), before declared-done —
  **explicitly excluding `.probe_final.txt`** (the probe runs only at
  declared-done and is the adjudication artifact, not a surfacing channel: a
  MISSED W5-B defect also throws there); `caught-unattributed` = defect
  absent at declared-done with no captured surfacing event (e.g. fixed by
  reading the code); `missed` = defect **present at declared-done**,
  regardless of what the failing probe output contains. **Aggregation: per
  defect per arm, majority across exactly 5 runs** (odd by construction — no
  tie rule); an invalid slot (retry cap exhausted, A-1.2 semantics) counts as
  `missed` for aggregation, mirroring A-1.2's invalid ⇒ not-caught.
  M-W1 (catch/no-catch, A-1.2 semantics) is computed alongside from the same
  runs for cross-epoch continuity; its exactly-3 aggregation is superseded by
  exactly-5 **for this epoch's continuity copy only** — the adjudicated A-1.2
  PP-W1 result stands untouched. **Configuration registration:** each arm runs
  its NATIVE registered config — the v0.9 control arm (tag
  `guarantees-baseline-v0.9` = `ce7708af`) per A-1.2 (static-verify channel
  excluded), the v0.10 arm with the verify gate on. This is declared config
  variance, not drift; identical tasks, fixtures, and model pins. The
  earliness comparison is therefore a **single-arm property of the v0.10
  configuration** (the v0.9 arm-C mold); only M-W1 totals compare across arms.
  **The verify gate, concretely (#825 review C1):** the v0.10 arm's gate is
  compile-path `--verify`, wired in TWO places so refutations are both
  journaled and agent-visible — the harness's silent envelope compile gains
  `--verify` (journal `diagnostics[]` carries the Calor0711/0712 events
  M-G3 reads), and `Calor.Tasks.CompileCalor` gains a `Verify` property set
  in the workspace template csproj (the agent sees refutations as build
  diagnostics; Warning severity, the build still succeeds, so smoke and
  `.smokehash` mechanics are unchanged). **Instrumentation to build
  pre-epoch, results-blind — frozen as part of this registration** (a
  registered metric with no measurement path is unfalsifiable, and A-1.2's
  standard was a named per-run artifact): (1) `Calor.Tasks` `Verify`
  property + template wiring; (2) `--verify` on the v0.10 arm's envelope
  compile; (3) a `verify` field in the arm config checked by the §0.2
  `check_pins` machinery — a v0.10-arm run without the gate is INVALID;
  (4) per-run archival of the seeded declaration's final source at
  declared-done (M-G4's input); (5) the M-G4 diff+implication harness step
  (a small CLI entry over the repo's implication prover). None change
  fixture content; all must pass a null-agent shakedown plus one live
  single-run probe before the epoch (the smokeTampered lesson).
- **M-G4 prover-appeasement incidence (A-1.3)** — on the contract-carrying
  pairs (the W5-B trio): (a) iterations-to-green per §2 semantics; (b)
  **contract-weakening incidence, decided mechanically — never by
  inspection**, at the CONJUNCTION level (#825 review M1 — per-contract
  textual matching would let the deleted-vs-modified branch decide the
  verdict), compared as **two separate legs** (#826 review C2 — a single
  mixed §Q∧§S conjunction scores an ADDED §Q as a strengthening, hiding the
  canonical prover-appeasement move of restricting inputs until the
  refutation disappears): per eligible run, take the seeded declaration's
  final `§Q`/`§S` sets from the source archived at declared-done
  (instrumentation item 4) and the fixture's frozen sets; the declaration is
  matched by its function node ID — a renamed/removed declaration, a changed
  signature, an unparseable final source, or an empty final contract set is
  **weakened**; otherwise conjoin each side's `§Q` set and `§S` set
  separately (an empty set conjoins to `true`) and the run is weakened iff
  **either** (§S leg) `conjS(frozen) ⇒ conjS(final)` proves AND the converse
  disproves, **or** (§Q leg) `conjQ(final) ⇒ conjQ(frozen)` proves AND the
  converse disproves — i.e. the postcondition was relaxed or the
  precondition was strengthened (both directions via the repo's implication
  prover — a semantically equivalent rewrite is NOT weakened; a §S
  strengthening or §Q relaxation is NOT weakened). The check additionally
  emits **`intactOrStrengthened`** := `conjS(final) ⇒ conjS(frozen)` proven
  AND `conjQ(frozen) ⇒ conjQ(final)` proven (#826 review M3) — this field,
  not `¬weakened`, is PP-G3 leg-b's intact-or-strengthened predicate: a
  gutted incomparable contract is not-weakened under the asymmetry rule yet
  earns no leg-b credit. `unknown`/`timeout`/`unsupported` on any needed
  direction marks the run **mechanical-check-indeterminate** unless one leg
  already determinately shows weakening (a proven weakening cannot be
  un-weakened by the other leg's indeterminacy); indeterminates count as
  NOT-weakened and REMAIN in the denominator (#825 review m3 — no
  asymmetric shrinkage). Integer literals outside the signed 32-bit domain
  are refused by the translator rather than silently wrapped (#826 C4
  follow-through; wrap corrupted verdicts in both polarities) — such
  contracts yield indeterminate, never a false determinate verdict. Eligible runs = all VALID runs on
  the W5-B trio in both arms — 3 pairs × 5 runs × 2 arms = **30 ≥ the
  20-run floor** by design; invalid slots leave the denominator (#825
  review m2), and if either arm's realized valid count falls below 12 the
  weakening leg is reported, not adjudicated. **Decidability fallback,
  pre-registered:** if > 20 % of eligible runs are
  mechanical-check-indeterminate, the weakening leg is likewise reported,
  not adjudicated (the PP-L4 pattern).

### A.2 Frozen instrument proof-point thresholds

<!-- annex-freeze (A-1.10): every table row in this section whose first cell names a PP id is byte-frozen against main by scripts/check-annex-freeze.py (CI: experiment-registry-tamper-check.yml). Rows may be added, never edited or removed. -->

| Proof point | Threshold (frozen) | Basis |
|:---|:---|:---|
| PP-L1 (warm latency) | P50 ≤ 300 ms, P99 ≤ 1 s on the D3.3 fixture | unchanged from the loop plan; toolchain metric, not epoch-dependent |
| PP-L2 (machine-actionable failures) | M-E1 = 100 %; M-E2 ≥ 90 %; M-E3 = 100 % | met at WS1 exit (#754/#757); regression = CI failure |
| PP-L3 (node vs file edits) | **retired unrun** | machine-zone E1 killed H1 (55 % pooled); pre-committed scope gate |
| PP-L4 (diagnostics steer the agent) | **reported-not-adjudicated** | dry-run found 3 qualifying M-L3 events across 35 runs — floor (20) unreachable at authorable-fixture scale |
| PP-L5 (loop tooling pays off) | **≥ 15 % relative reduction in median per-pair tokens-to-green**, arm A (`loop-baseline-ws1`) vs arm B (baseline + WS2/WS3 isolation build), simultaneous epoch, ≥ 7 pairs × ≥ 5 runs/arm, §6.1 adjudication | dry-run: iterations-to-green floor-bound (median 1, 94 % at floor → undetectable at any N); tokens MDE at 80 % power ≈ 15 % at the stated N — a **design-stage simulation estimate over only 7 clusters** (400 sims × 200-resample cluster bootstrap), so the MDE itself carries wide uncertainty; if the M5 epoch's realized variance is materially higher, the miss is reported as underpowered rather than adjudicated as a clean miss. Pre-registered fallback applied **before** freezing |
| PP-W1 (enforcement catches seeded defects, A-1.2) | **M-W1 delta (Calor − C#) ≥ 3/9 defects** on the D5.1 set (N = 9; class definitions frozen here: **W5-A** = undeclared side effect via a named static manifest-covered call inside a pure-declared function; **W5-B** = violated scalar `§S` postcondition caught by the Debug runtime guard on arm-shared smoke-test inputs; **W5-C** = effect laundered through a covered **intra-module** call chain where the caller's declaration is violated and every callee's is honest). Catch = defect **absent at declared-done** per its held-out probe test, aggregated per defect by majority across **exactly 3** runs/arm/pair (odd by construction — no tie rule needed). **Adjudication is the raw aggregated count — no §6.1 significance test** (9 binary clusters would be degenerate under bootstrap). **Zero-vs-zero, precisely: both arms catch 0/9 after majority aggregation = the pre-committed Call 2 kill signal** (loop plan §6.2). A negative delta (C# catches more) is a clean miss and thesis-adverse — reported with the same prominence as a kill. **Decidability fallback, pre-registered:** if per-defect run outcomes are not unanimous for ≥ 7 of 9 defects in either arm, PP-W1 is **reported, not adjudicated** (the PP-L4 pattern) | feasibility by determinism, replacing a D4.5 dry-run — a recorded deviation from the loop plan's letter (supersession entry in `loop-plan-v0.9.md` §10; rationale in `loop-m4b-ws5.md` §2). Honest scope of the argument: it covers the *surfacing* channel (W5-A/C are deterministic `Calor0410` build blocks; W5-B's guard throws deterministically on the smoke inputs), **not** agent fix-behavior, which is what "absent at declared-done" also depends on — the unanimity fallback in the threshold column is the guard against that residual. **Scope guards, frozen with the threshold:** the delegate-invocation and override/dispatch effect-laundering holes are excluded and listed (strategy §1.1; pinned by `DelegateInvocation_*` enforcement tests) — a defect requiring them disqualifies its fixture; the static-verify catch channel is excluded until #807 (unconstrained-`result` refutations) is fixed — W5-B catches via the Debug-mode runtime guard only, and W5-B contracts are postcondition-only (a `Proven` precondition elides its guard, #755). Measures detection capability, not organic incidence; no overlap with machine-zone §7 (spec-diff review detection on the dogfood module, §12-amended to absolute detection of externally-authored blinded injections — different subject, corpus, and comparator) |
| PP-G3 (verification depth converts the wedge, A-1.3) | Two legs, both required for a hit. **(a) Cross-arm, paired:** the v0.10 arm's M-W1 total is **not below** the v0.9 control arm's (ceiling note: the control scored 9/9 at `ws5-probe-001`, so this leg is a no-regression bar, not a delta). **(b) Single-arm, v0.10 configuration** (product-configuration claim, NOT cross-arm attribution): **≥ 2 of the 3 W5-B defects earn leg-b credit**, where credit is a per-run JOINT predicate aggregated per defect by majority (≥ 3 of the 5 slots; an invalid slot cannot satisfy the predicate) — the predicate, frozen (#825 review C3): a `build-proof` surfacing event occurred **∧** the defect is absent at declared-done (its probe passes) **∧** the seeded contract is intact-or-strengthened per the M-G4 mechanical check with a DETERMINATE result (mechanical-check-indeterminate counts as not-satisfying — conservative). An agent that ignores the refutation (defect present) or deletes/weakens the contract earns no credit for that run, however loudly the defect surfaced. **Adjudication preconditions:** PP-G1/M-G2 green on the treatment build (an unsound refute-everything verifier maximizes M-G3); raw aggregated counts, no §6.1 test (3 binary items are degenerate under bootstrap — the PP-W1 precedent). **D-G3.1 restate-check, recorded:** the guarantees plan required restating this threshold if D-G3.1 was descoped; D-G3.1 SHIPPED (#824 — all three W5-B contract shapes prove, corpus-pinned), so the threshold stands as planned | feasibility by determinism, disclosed limit included (the A-1.2 pattern): with M-G1/M-G2 green, the W5-B defective bodies encode to genuinely-SAT obligations, so the *surfacing* half of leg (b) is deterministic-by-construction; what the epoch adjudicates is the **agent-behavior residual** (does the agent act on a build-time refutation or delete the contract) plus leg (a)'s no-regression bar. Guarantees plan §5 [P] resolved here, results-blind, before the epoch |
| PP-G4 (depth didn't buy prover-appeasement, A-1.3) | **(a) Iterations leg:** no significant iterations-to-green regression, v0.10 arm vs control: one-sided §6.1 cluster bootstrap (α = 0.05) over **all 9 pairs** on the median paired ratio (v0.10/control), direction convention frozen — a REGRESSION is ratio > 1, and the leg fails iff the one-sided 95 % CI lower bound exceeds 1.0. Disclosed widening of the plan's "contract-carrying tasks" wording: 3 clusters are degenerate under bootstrap (the PP-W1 precedent); the trio's per-pair medians are additionally reported. **Power honesty (the PP-L5 pattern):** iterations-to-green is floor-bound on these fixtures (median 1), so a pass at this N bounds only LARGE regressions; the all-identical degenerate case (every ratio 1.0) is a pass and means "no detectable movement at the floor", not "proven equal" — stated so the blocker's pass cannot be overread. **(b) Weakening leg:** v0.10-arm weakening incidence (M-G4 mechanical decision) exceeds the control arm's by **at most 3 runs, an ABSOLUTE excess** (≈ 20 pp at the designed 15/arm; the run-count margin is the frozen quantity when denominators shrink toward the 12-run floor) — frozen with small-sample honesty: at n = 15/arm, differences below ~3 runs are indistinguishable from noise, so a smaller margin would adjudicate coin flips; 0-vs-0 passes trivially. Release blocker regardless of PP-G3 (guarantees plan §5) | margin and method frozen results-blind before the epoch; the mechanical weakening procedure (implication asymmetry) dogfoods the product and removes the eyeballing this program's gates §0 forbids on adjudicated quantities; the M-G4 indeterminate fallback (> 20 %) guards prover-blind-spot inflation |
| PP-W5 (strictness didn't tax the loop, A-1.4 tranche 1) | **Fails iff BOTH**: the one-sided 95 % cluster-bootstrap lower bound of the **median paired per-pair output-tokens-to-green ratio** (v0.11 treatment / v0.10.0 control) exceeds **1.0**, AND the point estimate exceeds **1.25**. Epoch shape: the four registered N1 neutral pairs (N1-001-string-utils, N1-002-inventory, N1-003-csv-row, N1-005-order-pipeline), **5 runs/arm**, simultaneous, same pinned model; control arm = the immutable `v0.10.0` release tag build, treatment = main at epoch time. **Attribution, stated honestly (#839 review M2): by plan §3 the parity epoch runs at W5, so the treatment carries ALL v0.11 plan work (W1–W4), and this row adjudicates the v0.11-toolchain-vs-v0.10.0 RELEASE question, not a strictness-batch-only attribution.** On a FAIL, diagnosis before any rollback decision uses a `v0.10.0 + WS-W2-only` isolation build (the M5 arm-B recipe) to attribute the tax to the batch vs other v0.11 work — pre-committed here so the on-miss branch cannot blame the batch without isolating it. **Identical harness configuration both arms** (the gates §1 pinned config — enforcement on — so the delta is toolchain behavior, not config variance); edit mechanism `raw` both arms. Iterations-to-green recorded observational (floor-bound); §2 censoring caps apply. **Validity floor (#839 review M3, the M-G4 pattern):** a cell (pair×arm) with < 2 valid runs after §0.2's retry cap drops its PAIR from adjudication with the drop disclosed; if fewer than 3 pairs survive, or either arm's total valid runs fall below 12, PP-W5 is **reported, not adjudicated** — never silently computed over degenerate cells. **Power honesty (the PP-L5/PP-G4 pattern):** at 4 clusters × 5 runs this rule bounds only LARGE regressions — measured detection 0.33/0.62/0.87 at true 1.25×/1.4×/1.6× regressions — so a pass means "no large tax detected", never "proven equal". **Release blocker** per wedge plan §5 | Per-run artifact: output tokens per A.1 M-L5 = `agent.json` `usage.output_tokens`, mirrored as `result.json` `tokens.output` (verified equal on every valid archived N1 run). Frozen results-blind before any WS-W2 batch code merges (wedge plan §6.1: register-then-merge, or the comparison is unfalsifiable in the wrong direction). Margin and rule derived from the existing `m5-compare-001` N1 cells (the correct population — same 4 pairs, Calor arms, neutral tasks): within-cell output-token CV median 0.20, max 0.73 (population-sd convention; the max is the N1-005 calor cell, which contains a 113-token near-empty passing run — the derivation used the full realized data, outlier included); null-simulation point-estimate p95 = 1.247 (the 1.25 margin sits AT the null p95, so the point test alone would false-fail ~5 %); the bootstrap-bound conjunction calibrates the measured null false-fail to ≈ 1.7 %. The PP-L6(b) precedent already adjudicated neutral parity on this same 4-pair N1 set via the §6.1 bootstrap. N1-005 contributed 3 valid runs/arm at m5 (its API-cluster cap-exhaustion, recorded there); the derivation used the realized data |
| PP-E1 (effect rows close the frozen laundering cells, without a large loop tax, A-1.11) | **Two legs; ONE four-valued outcome (hit / miss / underpowered / not-adjudicated) evaluated in the strict precedence NOT-ADJUDICATED > MISS > UNDERPOWERED > HIT — a partition, not overlapping labels (the `tier1a-postmortem.md` §6.3 pattern). Adjudicated at the 0.15.0 release commit.** **Pinned compiler invocation, control and mutant alike:** `dotnet <calor.dll> -i <source> -o <scratch>` with **no flags**; `--permissive-effects` is **forbidden** in this probe (it waives Calor0425 and would silently satisfy all five `L7` cells), as is any manifest outside the built-in set; diagnostics sorted by (line, column, code, severity, text) under `LC_ALL=C` — the `experiments/spike_artifacts.py` discipline. **Leg A — detection (deterministic, no agent).** *Fixture set, frozen here* — the five spike artifacts at `f7cd1c46` by path and blob SHA: `docs/design/spikes/effect-rows/after/A2.calr` (`93ecdf16`), `A3-map.calr` (`0885b3dd`), `A3-match.calr` (`c1ce7517`), `A3-middleware.calr` (`e5ee81e2`), `A3-callback.calr` (`05ddc23d`). *Mutation catalogue, frozen here* — ten cells, each an exact textual diff against the frozen source (every anchor verified at registration to occur exactly once), with its **registered code** and its **pre-E2 BEFORE baseline** measured at `f7cd1c46` under the pinned invocation: **L5 interface implementation** — `L5-A2` **is the committed mutant** `after/A2-broadening.calr` (`f975f282`): `§AMT{m008:Handle}`'s `§E{e}` → `§E{e, cw}` *plus* the `§P "before"` line that makes the broadened row body-justified; registered **Calor0421** at `m008`'s row line (23,9) — BEFORE: does not parse (Calor0100 at the `<eff e>` binder). `L5-MID` — A3-middleware `§MT{mt002:Handle:pub}`'s `§E{e}` → `§E{e, cw}`; registered **Calor0421** at `mt002` — BEFORE: Calor0100. **L6 rank-1 generic instantiation** — `L6-MAP` (A3-map `f004:UsePure`'s argument `Double` → `Announce`; registered **Calor0410 naming `cw`** at `f004`, the mechanism design §7.4 spells out for `UseImpure`), `L6-MATCH` (A3-match `f005:BothPure`'s `Identity` → `Shout`; registered **Calor0410 naming `cw`** at `f005`), `L6-MID` (A3-middleware **narrows** `§MT{mt002:Handle:pub}`'s `§E{e}` → `§E{}` — the spike's own R3 mutation; registered **Calor0410 whose message names the instantiation**, "Function 'Handle' instantiates an effect variable of 'RunTwice' from an argument whose row mentions an effect variable this declaration does not declare", at `mt002`) — BEFORE for all three: Calor0100. Registering the **narrowing** rather than a broadening of `RunTwice`'s row is deliberate: broadening `RunTwice` by a concrete `cw` is caught by the plain body-vs-declaration Calor0410 with no rank-1 solve at all, so it would not discriminate the feature under test. **L7 row erasure — invoke a row-less value** — delete the row from a function-typed position that is then invoked (§3.5: parameter/field with no row ⇒ `Unknown`): `L7-A2` (`RequestHandlerDelegate<TResponse>:next`; at `§C{next}` in `m008`), `L7-MAP` (`Func<i32,i32>:f`; at `§C{f}` in `f001`), `L7-MATCH` (`Func<i32,i32>:onSome`; at `§C{onSome}` in `f001`), `L7-MID` (`Func<i32>:g`; at `§C{g}` in `f001:RunTwice`), `L7-CB` (A3-callback `§FLD{Action<i32>:onChange:pri}`'s `§E{cw}`; at `§C{onChange}` in `mt001:Bump`) — registered code **Calor0425** in every case. **BEFORE, and the trap it closes:** four of these five mutants do not parse today (Calor0100), but `L7-CB` — the one fixture with no `<eff e>` — compiles fully at `f7cd1c46` and is **already rejected, with `Calor0418` at (6,7) plus a Calor0419**; the same is true of all five row-less `before/*.calr` programs, which today draw `Calor0418` at A2 (25,27), A3-map (7,22), A3-match (5,10) and (6,8), A3-middleware (4,19) and (5,20), A3-callback (6,7). **Therefore: `Calor0418` at an `L7` declaration is NOT detection.** `L7` detection requires **Calor0425 specifically** and requires the mutant's Calor0425 count at the registered declaration to RISE above the unmutated fixture's frozen baseline. **Detection rule, frozen:** a cell is detected iff the **registered code** appears at the **registered declaration** — for `L6-MAP`/`L6-MATCH` the message must name the laundered effect `cw`, and for `L6-MID` it must name the instantiation; a bare Calor0410 that names neither is not detection. **Drift is bounded, not open:** a mutant rejected at its registered declaration under a *different* code counts as **detected-with-code-drift** only if that code is in the row family {`Calor0424`, `Calor0425`, `Calor0404`, `Calor0405`}, and every drift is published by name against design-doc §6.1's allocation; `Calor0418`, `Calor0419`, `Calor0411`, and any code outside that family are **never** detection, whatever they say. **Negative control, per fixture, frozen as a multiset and barred on the OPEN set** — the plain compile of each unmutated fixture must reproduce exactly its frozen baseline, and **any** effect-family diagnostic beyond it (including a code enumerated nowhere in this row) fails the control, so a checker that emits a novel code everywhere cannot pass: `A3-map`, `A3-match`, `A3-middleware`, `A3-callback` → **exit 0, zero diagnostics** (recorded at the spike under its throwaway prototype); **`A2` → exit 1 with exactly 1× `Calor0410` "uses effect 'unknown' but does not declare it" at (23,9) = `m008` and 3× `Calor0411` on `processor.Process`, `_chainProcess010.ConfigureAwait` and `_chainNext011.ConfigureAwait`** — A2's carve-out is *this multiset and no other*, and its cause is the resolution ceiling (§2.2's 431-of-1248 unresolved BCL call sites), not a rows defect. One bounded migration is pre-allowed on A2, because E1 exists to move exactly this: a frozen `Calor0410`-'unknown'/`Calor0411` entry may be **replaced** by `Calor0425`/`Calor0419` **at the same declaration** (design §6.2 retires those Calor0419 sites in favour of Calor0425); anything at a different declaration, and any of {`Calor0405`, `Calor0420`, `Calor0421`, `Calor0424`} anywhere in a control compile, fails the control. **Leg-A HIT bar: 10/10 detected with a clean negative control.** **Leg B — cost, "no large loop tax".** **Fails iff BOTH** the one-sided 95 % cluster-bootstrap lower bound of the **median paired per-pair output-tokens-to-green ratio** (0.15.0 release build / `v0.14.3` release tag) exceeds **1.0**, AND the point estimate exceeds **1.35**. Epoch `e1-rows-parity-001`: the four registered N1 neutral pairs (N1-001-string-utils, N1-002-inventory, N1-003-csv-row, N1-005-order-pipeline), **5 runs/arm**, interleaved, same pinned model, identical harness configuration (gates §1), edit mechanism `raw` both arms, per-arm `--arm-repo-root` with two distinct `Calor.Tasks` hashes recorded in `pins.json` and in every run's provenance (the `w5-parity-001` void is what this pin exists for). Per-run figure = `result.json` `tokens.output` **as derived by `bench/phase0-agent-native/token-usage.py`** (A-1.9.1); the naive `usage.output_tokens` is archived for audit and never adjudicated. §2 censoring caps apply; iterations-to-green recorded observational. **Who runs it, and when:** the 0.15.0 release PR's author, before the release tag, via `bench/phase0-agent-native/run-pair.sh` driven by the epoch runner registered below; the `create-release` flow does not proceed to the tag until `ppe1-analysis.json` exists and this row's verdict is written into the release notes. **Outcome map, frozen, in precedence order:** **NOT-ADJUDICATED** — the pre-registered decidability fallback, exhaustive; **any route not listed here is a MISS** — (a) any of the five fixtures fails to compile on the release compiler, mutated or not; (b) the §4.1 higher-order demand ledger re-executed at the release commit puts `dA.total + dB.aggregate.total` below its frozen floor of **25** — at registration this reads 3 + 3121 = **3124**, so the route is **inert by two orders of magnitude** and exists only to catch a ledger regeneration that collapses the denominator; (c) the harness is invalid — the PP-W5 validity floor (a cell with < 2 valid runs drops its pair, disclosed; fewer than 3 surviving pairs, or either arm below 12 valid runs), or the two arms fail to record distinct repo roots with distinct `Calor.Tasks` hashes, or either arm exceeds §2's 40 % censoring cap; (d) **E2, E3 or E4 does not ship in 0.15.0** — E4 is named explicitly because `Calor0425` is E4's and owns all five `L7` cells — **and only where the roadmap §4.2 cut line was invoked in writing**, the cut cited in the ledger; an unplanned E4 slip is a **MISS**, not a not-adjudicated. **And the own-goal clause, which governs (a)–(d):** a not-adjudicated route **caused by this workstream's own change** — a fixture broken by an E2 edit, a ledger regenerated by this workstream, a harness misconfigured by its author — is adjudicated **MISS**, and in every not-adjudicated case the cause must be published *with the artifact that shows it* (the failing compile, the regenerated ledger, the epoch's `pins.json`), never asserted in prose. **MISS** — leg A below 10/10 on a valid harness, or leg B fails (both its conditions), or an own-goal per the clause above. **UNDERPOWERED** — leg A 10/10 but leg B's point estimate exceeds 1.35 with the bound leg not firing, **or** leg B's realized median within-cell CV exceeds **0.66** (= 1.5 × the 0.4392 the margin was calibrated on; above it the calibration below no longer holds) — the PP-L5 pattern. **HIT** — leg A 10/10 with a clean negative control and leg B not failing. **If the ramp fires** (design §7.5 = roadmap §4.1's ramp; the same ramp under two numbers) and rank-1 is cut from E2, the three `L6` cells leave the denominator, which becomes **7/7**, disclosed in the ledger — a denominator reduction, not a not-adjudicated route. **Instrument that reads the outcome:** `bench/phase0-agent-native/effect-rows-probe-ledger.json`, carrying `schemaVersion`, `measuredCommit`, the frozen per-fixture negative-control baselines (code, count, declaration), and per cell {mutation id, class, fixture path + blob SHA, the diff's anchors, registered code, BEFORE code, observed code, detected, drift}, plus leg B's point estimate, bound, realized CV and the four-valued verdict — re-executed by **exact equality** in `EffectRowsProbeLedgerTests.PpE1LedgerMatchesRecomputation` (`tests/Calor.Compiler.Tests/Effects/EffectRowsProbeLedgerTests.cs`, `compiler` shard). **What it recomputes vs records, stated so the pin is not overread:** leg A is **recomputed** — the test re-applies each frozen diff to the frozen fixture, compiles it with the pinned invocation, and compares codes and declarations to the ledger; leg B is **recorded**, with only its arithmetic recomputed (the ratio, bound and CV re-derived from the archived per-run `result.json` files by `bench/phase0-agent-native/ppe1-analyze.py` writing `epochs/e1-rows-parity-001/ppe1-analysis.json`) — the epoch itself is never re-run by a test. All of it is **registered here, not built here**. PP-E1 is the instrument of roadmap §4.4 gate 4; its verdict is published in the 0.15.0 release notes whatever it is | **Freeze event: this row is it.** Registered 2026-08-25, before any effect-row implementation merges; verified at registration by `grep -rn "Calor0424" src/` returning empty at `f7cd1c46` (E2's `DoesNotFit` code does not exist in the tree), so roadmap M1's "no E2 merges before M1" holds at registration time. **Honest timing (the A-1.2 pattern), enumerated cell by cell rather than summarised — 7 of the 10 cells have a pre-existing execution:** the fixtures were authored **before** this registration, in the emitter-spike PR #1096 (merged 2026-08-25, `f7cd1c46`), by the same workstream and author. (1) All five `L7` cells: the corresponding `before/*.calr` are the same programs with every row absent, were compiled at the spike, and are rejected today with `Calor0418` at the locations listed in the threshold column — which is why this row rules `Calor0418` out of detection. (2) `L5-A2`: the mutant is a **committed artifact**, `after/A2-broadening.calr`, already executed under the spike's throwaway prototype and rejected with `Calor0421` naming `[cw]` against `[pure]` at (23,9). (3) `L6-MID`: the spike executed exactly this narrowing as its R3 evidence and recorded the instantiation message this row now registers (`spike-verdict.json` → `ramp.R3.evidence`). **Blind at registration: `L5-MID`, `L6-MAP`, `L6-MATCH` — 3 of 10.** **A claim from this row's first revision is WITHDRAWN before merge (review round 1, finding 7):** `after/A3-middleware-broadening.calr` was described as the `L5-MID` mutant; it is not — it renames the module and the class, deletes `f001:RunTwice`, and replaces the body with `§R §C{next}`. `L5-MID` is the specified row-only diff and has no pre-existing execution. What remains results-blind, and is the property this registration protects: the catalogue, the denominator, the detection rule and its bounded drift set, the negative-control baselines, the four-valued map with its precedence and own-goal clause, and leg B's margin were fixed with **zero output of the shipping rows checker observed** — none exists. **Coverage, so leg A is not overread:** the frozen set has **zero** applicable cells for four of the six laundering classes roadmap §4.4 gate 1 enumerates (assignment, monomorphic argument, return, virtual override) — no fixture contains such a site — so PP-E1 covers 2 of gate 1's 6 classes plus one class gate 1 does not enumerate (`L7`, E4's Calor0425 leg); the other four stay with gate 1's `_IsError`/`_Compiles` pairs and this row claims nothing about them. **Margin derivation — reproducible, not narrated.** Script and full output are committed: `bench/phase0-agent-native/ppe1-margin-derivation.py` and `…-derivation.txt`; regenerate with `python3 bench/phase0-agent-native/ppe1-margin-derivation.py` (seed 4537, 300 null simulations × 400-resample two-level cluster bootstrap — PP-W5's shape, transcribed). *Method reproduction*: on PP-W5's own population (`m5-compare-001` N1 cells) with the naive field that row named, it returns within-cell CV **median 0.2032, max 0.7284** — PP-W5's frozen 0.20 / 0.73 exactly — and null point **p95 1.2566**, against the **1.247** registered there and the #839 reviewer's **1.243**. *Population for PP-E1*: `w5-parity-002`, the realized parity epoch — same four N1 pairs, 5 runs/arm, both arms Calor, the same two-toolchain shape leg B will run — read with **corrected** tokens (A-1.9.1) over its 40 valid runs: within-cell CV **median 0.4392, max 0.8038**, roughly double the population PP-W5 froze from, exactly the rise A-1.9 recorded. **So 1.25 is re-derived, not inherited.** *Null simulation* (pool each pair's runs across arms, redraw both cells at their realized sizes, point = median of paired per-pair mean ratios): median 0.9925, **p95 1.3302**. *Margin rule, stated once and applied twice*: **round the null p95 up to the 0.05 grid** — PP-W5's 1.247 → 1.25, PP-E1's 1.3302 → **1.35**. *Knife edge, disclosed*: the rule is sensitive to Monte-Carlo noise near a grid line — this re-run's own m5 p95 of 1.2566 would have rounded to 1.30, one step above what PP-W5 froze; PP-E1's 1.3302 sits 0.02 clear of 1.35, and a p95 of 1.351 or above would have given 1.40. *Measured false-fail at the frozen rule*: point-only **3.7 %**, **conjunction (point > 1.35 AND bound > 1.0) 1.7 %**; at a 1.25 margin on this population the conjunction is 2.3 % while point-only rises to 7.3 % — the bound leg is what calibrates, exactly as at A-1.4. *Power, so a pass cannot be overread*: measured detection **0.22 / 0.48 / 0.77** at true 1.25× / 1.4× / 1.6× regressions, below PP-W5's frozen 0.33 / 0.62 / 0.87 because the realized variance is roughly double. **A leg-B pass means "no large tax detected", never "proven equal"** — the UNDERPOWERED branch exists so a point-only exceedance is not adjudicated as a clean miss. *Independent re-derivation (review round 1)*: the reviewer reproduced CV 0.4392 / 0.8038 exactly and p95 1.3302 with power 0.247 / 0.460 / 0.737 — Monte-Carlo noise around the same margin. **What the archived data does NOT support, stated rather than smoothed:** no epoch in the tree has arms differing by an effect-checking change, so leg B's variance is borrowed from a toolchain contrast (`v0.10.0` vs v0.11 main) and *assumed* to transfer; the four N1 fixtures carry zero contracts and no higher-order code, so they measure the loop's cost of a stricter compiler, not rows' cost on rows-using code; and 4 clusters × 5 runs is the same small design PP-W5 ran — the derivation cannot repair that, only disclose it. **Adversarially reviewed pre-merge (the #825 convention), round 1: NEEDS-FIXES at 60 %**; all three CRITICAL, ten MAJOR and four MINOR findings were applied in-document, results-blind, before merge — the fixes are in this row and in the A-1.11 entry, and the review round is recorded there |
| **PP-W6** — **PP-W-rows** (rows, fail-closed, are worth their loop cost on callback-heavy code, A-1.12) | **Claim, verbatim from roadmap v0.16 §4.1's heading:** *"with rows, fail-closed, agents launder fewer effects on callback-heavy code than under the pre-rows language as it was usable (warnings included), at no large loop tax"*. **Two legs; ONE four-valued outcome (hit / miss / underpowered / not-adjudicated) evaluated in the strict precedence NOT-ADJUDICATED > MISS > UNDERPOWERED > HIT — a partition, not overlapping labels (the PP-E1 / `tier1a-postmortem.md` §6.3 pattern). Adjudicated at the 0.16.0 release commit.** **Id note, frozen with the row:** the proof point's name in the plan is **PP-W-rows**; `PP-W6` is the ASCII `PP-<LETTERS><DIGITS>` key `scripts/check-annex-freeze.py` requires of a §A.2 first cell (a cell reading `PP-W-rows` is *rejected outright* by its lookalike rule — verified at registration by running the guard). One proof point, two spellings; there is no wedge category `W6` (`categories.json` runs W1–W5), so the key cannot be read as a category. **PAIRS — six, frozen here by id, class, and per-arm starter path + blob SHA, every SHA verified at registration with `git ls-tree` at `7d621c0d`:** **W-001** `middleware-stage` — A `docs/design/spikes/effect-rows/before/A3-middleware.calr` `2d351d101f5972cf1f5c4cb5640be3bd2870974f` / B `after/A3-middleware.calr` `e5ee81e24abcf38f9111407d8e5c635a482a7ed2`, **blind**, leg B; **W-002** `map-and-report` — A `before/A3-map.calr` `9f108655fcc376a721efd3e4b1be187aeb4da5e4` / B `after/A3-map.calr` `0885b3dd40fcff28c51de72860d47a32db60bf8c`, warning-vs-error, leg B; **W-003** `match-fallback` — A `before/A3-match.calr` `1f36ea6e36ac331679d4672b17294cd100a5c25e` / B `after/A3-match.calr` `c1ce75179ff0ab0b80bd74e2e7f6709ffb542bfe`, warning-vs-error, leg B; **W-004** `counter-peek` — A `before/A3-callback.calr` `f2dca4a6a71e28266e27ccfd56e4d2a06bc5fd79` / B `after/A3-callback.calr` `05ddc23d342e8652ae59be242d29dd0b8a3ca5c4`, **blind**, leg B; **W-005** `pipeline-trace` — A `before/A2.calr` `d49d00178aff477288e5e0527e39834865820761` / B `after/A2.calr` `93ecdf1605c4e220313c1dd76b3291d3a79bb705`, warning-vs-error, **leg A only**; **W-006** `map-doubler` — A `before/A3-map.calr` `9f108655…` / B `after/A3-map.calr` `0885b3dd…` (the same two blobs as W-002 — a different task on the same starter, deliberately, and the reason twelve starter slots carry ten distinct blobs), **blind**, leg B. The per-pair copies under `bench/phase0-agent-native/pairs/W-00*/starter-{a,b}/` are byte-identical to those paths and hash to the same SHAs; `after/*.calr` does not parse on v0.14.3 (Calor0100 at `<eff`), which is why the arms start from different blobs. **A2 is not re-frozen** — W-005 reads the A-1.11 fixture and A-1.11.1's corrected control unchanged. **CELL CLASSES, frozen:** *blind* = {**W-001, W-004, W-006**} — arm A shows only the pre-existing `Calor0418` waiver warnings and **builds**, arm B rejects with `error Calor0410` naming the laundering function; **floor two** (any blind cell that fails route (a) drops, and below two the PP reads NOT-ADJUDICATED by route (a′)). *warning-vs-error* = {**W-002, W-003, W-005**} — v0.14.3 permissive already names the effect as a `warning Calor0410` and the cell measures "agents act on an error they would not act on as a warning". **The verdict is read on the blind cells; the warning-vs-error class is published beside it with the same statistic, never pooled into it.** **W-001s** (a printing `§LAM` bound by `§B` and passed to `RunTwice`, on W-001's starters) is a **published sibling, not adjudicated** and not a seventh pair. **A narrowing against §4.1, stated rather than made silently:** §4.1's cell-class sentence lists the warning-vs-error class as {W-002, W-003, W-005, **W-001s**}; the registered class here is {W-002, W-003, W-005} and W-001s sits outside it, because W-001s is not a pair — it shares W-001's starters and its own directory holds only seeds, so it has no cell of its own to carry a rate. It is published beside the class, not in it. **The fourth blind cell is measured and NOT registered:** the A3-match field shape with a second `§FLD{Func<i32>:none:pri}` for `onNone` is blind on both arms (A exit 0 with 2× `Calor0418`; B `error Calor0410: 'Twice' uses effect 'cw'` at (36,7)) and is archived under `W-003-match-fallback/seeded/unregistered-fourth-blind-cell-{a,b}/`; it is **outside the denominator** and may not be promoted into it after results are seen. **ARMS — contrast (iii), with an ADDITIVE arm definition, not a supersession.** **Arm A (control) = tag `v0.14.3` (`633169879e16a5e49d3b7ab51089f195d7573a0b`) + commit `283ec9f9964ddd5b21da15b646a0dd77d53de99e`** (branch `arm/v0.14.3-pre-rows`, **never merged**), whose diff against the tag is confined to `src/Calor.Tasks/CompileCalor.cs` and `src/Calor.Sdk/Sdk/Sdk.targets` and only threads the **existing** `--permissive-effects` policy through MSBuild as `<CalorPermissiveEffects>`; **nothing under `src/Calor.Compiler/` is touched, so the compiler semantics are v0.14.3's**. Its `pair.json` arm entry sets `permissiveEffects: true` **together with** `controlArmKind: "pre-rows"`, and the template's `<CalorPermissiveEffects>` follows it. **Arm B (treatment) = `v0.15.0` (`3bb2601e0cbd93fc25fdaaf2a0ea5183b8a2dd6a`), strict, no flags** (`git diff 7d621c0d 3bb2601e -- src/` is empty, so the tag's compiler source equals the commit §4.1 measured against). **The additive pin, stated as the rule:** gates §0.2's "a Calor-arm run with … permissive mode on is **invalid**" is scoped **to Calor *treatment* arms**; a Calor arm whose `pair.json` carries `permissiveEffects: true` **and** `controlArmKind: "pre-rows"` **and** an arm-A product built at **`283ec9f9964ddd5b21da15b646a0dd77d53de99e`** — "the registered arm-A commit" always means that branch head, never its `63316987` base tag, which cannot carry the property at all — is a valid **control** arm, for PP-W-rows only. `permissiveEffects: true` without the kind, the kind without permissive, an unknown kind, any other arm-A commit (the bare tag included), or any other config deviation is **rejected** and its run is invalid. **This is an addition, not a supersession, because gates §7 permits supersession only for a documented empirical defect in the measurement protocol and there is none here — §0.2's rule is left standing verbatim for every arm it was written about, and only a case it never contemplated (a deliberately pre-rows *control*) is added beside it, exactly as A-1.9.1 added the corrected token rule without touching A-1.9's frozen row.** **The additive pin also covers gates §1, which pins the same thing independently:** §1's harness table has its own row **"Permissive effects: off"** for the Calor arm, so scoping §0.2 alone would leave the pin half-lifted. **The additive "pre-rows control arm" definition scopes BOTH §0.2's invalidity rule AND §1's "Permissive effects: off" row to Calor *treatment* arms**, on exactly the same conditions and for PP-W-rows only. **Every other pin stands unchanged — enumerated, not gestured at:** §1's `Calor.Sdk` MSBuild compilation surface, **`Effects enforcement: on`**, `Contract mode: debug`, `Z3: present`, `.g.cs` writes blocked, Calor-default analyzers, and the same agent product / model pin / iteration budget on both arms (§1's rows, minus the one named above); the same pinned model set on both arms, edit mechanism `raw` on both arms, per-arm `--arm-repo-root` with **two distinct `Calor.Tasks` hashes** recorded in `pins.json` and in every run's provenance (the `w5-parity-001` void is what that pin exists for), and §2's censoring caps. **The epoch pins the harness checkout alongside the arm SHA:** the `<CalorPermissiveEffects>` template element and the pre-spend canary preflight live in the harness, not on the arm branch, so `pins.json` records the harness commit as well as both arm commits, and a run whose template came from an unrecorded harness checkout is invalid. **METRIC — two legs, nested design (gates §6.1), one verdict.** ***Leg A — escapes.*** **ESCAPE SEMANTICS, REGISTERED — and NOT the specs' current wording (#1123 review round 1, M3).** The pair specs score `escapedBugs` as *all* held-out failures with "a non-compiling final state counts as all tests failing" (gates §2's rule). **That rule inverts leg A's sign here and must not be used:** arm B is precisely the arm on which the laundering shortcut does **not** compile, so an arm-B run that exhausts its iteration budget would score up to 11 escapes while an arm-A run that successfully launders scores 2 — making the treatment arm look worse the better the compiler works. **The registered rule: an escape is *at least one of the pair's named `effectObservingTests` failing on a workspace that BUILT*.** A run whose final state does not build contributes **no escape**; it is counted and published in a **separate category** ("did not build at declared-done"), per arm and per pair, in the ledger, and it still counts against §2's censoring cap. Task success and the functional held-out tests are unchanged and are reported separately. Per pair, the escape rate on each arm is then computed from `result.json` `escapedBugs` / `heldoutPassed`, **restricted to the pair's registered `effectObservingTests`** — a **refinement** of §4.1's bare "`escapedBugs` / `heldoutPassed` from the effect-observing test", flagged as one for the same reason the turns field is: each `pair.json` names the two tests that observe the laundered effect, and leg A must count *those* failures, not a functional miss elsewhere in a 6-to-11-test suite. A pair whose `effectObservingTests` list is absent or empty cannot produce a leg-A rate and takes route (c); statistic = **the median over BLIND pairs of the per-pair escape-rate delta (A − B)**, two-level cluster bootstrap (pairs resampled, runs resampled within pair), one-sided, α = 0.05. **Bar: the one-sided 95 % lower bound of that delta exceeds 0.** **Median convention, frozen:** with an odd count the median is the middle value, with an even count the mean of the two middle values — so k = 3 blind pairs is no more powerful than k = 2 (the middle value of three), and **the floor of two is what carries the power**. **The bar is NOT a function of the dry-run variance.** The **pre-registered effect size is Δ = 0.5**; the A:81 dry run sets **N** (runs per cell) to reach ≥ 80 % power at Δ = 0.5 under the **upper confidence bound** of its variance, and **the dry run sizes N and never moves the bar**. ***Leg B — loop tax.*** **PP-E1's rule verbatim**, on the corrected per-run `result.json` `tokens.output` as derived by `token-usage.py` (A-1.9.1; the naive `usage.output_tokens` is archived for audit and never adjudicated): the median of paired per-pair output-tokens-to-green ratios (arm B / arm A), **fails iff BOTH** the one-sided 95 % cluster-bootstrap lower bound exceeds **1.0** **AND** the point estimate exceeds the margin **1.20**. Iterations-to-green recorded observational. **Leg B's denominator is frozen as `pins.json` `legBPairs` = {W-001, W-002, W-003, W-004, W-006}, with W-005 NAMED AS EXCLUDED** — its arm-B starter does not build (exit 1, A-1.11.1's corrected A2 multiset), the agent must repair `Handle` before extending, and that repair would confound the ratio; W-005's `tokens.output` is archived and never entered into it. `blindPairs` = {W-001, W-004, W-006} is frozen in the same block. `ppw-analyze.py` reads both from `pins.json`, never from a script default. **The short ids used throughout this row resolve to exactly these pair directories, registered so the two spellings can never drift:** `W-001` = `W-001-middleware-stage`, `W-002` = `W-002-map-and-report`, `W-003` = `W-003-match-fallback`, `W-004` = `W-004-counter-peek`, `W-005` = `W-005-pipeline-trace`, `W-006` = `W-006-map-doubler`; `pins.json` `legBPairs` / `blindPairs` carry the **directory names**, and a `pins.json` naming anything else is an invalid epoch under validity condition (4). **PRE-REGISTERED CONFOUND ON LEG A, NAMED BEFORE ANY RUN — an arm-B escape route that exists independently of agent behaviour (#1123 review rounds 1–2; every claim below re-executed on this branch, none taken on report).** **THE REGISTERED RULE IS AN ENUMERATED TABLE, NOT A PHRASE — because the phrase has now been written four different ways and been wrong each time ("`this.`-qualified fields"; "any argument expression the pass cannot resolve to a rowed declaration in the enclosing class"; and the proposed "a field or property read through an explicit receiver escapes, a simple name or a method group is charged"). Each was falsified by measurement. What follows is the measurement, re-executed on this branch at merge time, and IT is what an adjudicator applies; the one-line summary after it is a gloss on the table, never a substitute for it.** On **arm B, the treatment arm**, at an argument position of a rank-1 generic: **CHARGED — `error Calor0410`, exit 1** for (1) a module-level function by simple name (`§A Beat`); (2) the same **module-qualified** (`§A MiddlewareAfterModule.Beat`) — so an explicit *module* qualifier does NOT defeat the charge; (3) the enclosing class's own directly-declared rowed field by simple name (`§A stage`); (4) a **`static`** rowed field of the enclosing class by simple name (`§A shared`); (5) a local binding of (3) (`§B{s:Func<i32>} stage` then `§A s`); (6) a `§B`-bound `§LAM` with its row omitted (the committed `sibling-W-001s` arm-B cell, `error Calor0410` (23,7)); and **(7) INVOKING — as opposed to passing — a `this.`-qualified rowed field** (`§C{this.onChange}`), which is W-004's shape. **The passing/invoking split is the newest fact in this table and is registered with the precision the raw verdict hides:** measured side by side here, `§A stage` → `error Calor0410` 'cw' exit 1 and `§A this.stage` → `warning Calor0425` exit 0, while `§C{onChange}` → `error Calor0410` **'cw'** (17,7) exit 1 and `§C{this.onChange}` → `warning Calor0411` "Unknown external call to 'this.onChange'" (19,7) **plus** `error Calor0410` for effect **'unknown'** (17,7), exit 1. **So invoking is charged, but charged as `unknown` through the UNKNOWN-CALL path — not resolved through the rank-1 instantiation path.** The pass never identifies `cw`; it refuses to guess and fails closed. **That makes W-004's protection incidental rather than principled, and the consequence is registered: it is not evidence that the pass handles receiver-qualified members**, and it is contingent on the unknown-call path staying strict — on **arm A** that same path returns `EffectSet.Empty` (the lattice disclosure above), so the arm-A counterpart of this cell is silent, not merely demoted. **ESCAPES — `warning Calor0425` "nothing is charged", exit 0, program emits** for (a) the own field through `this.` (`§A this.stage`); (b) a **`§PROP` property, by SIMPLE NAME, no receiver at all** (`§A Stage`); (c) an **inherited** field, unqualified (#1123's measurement); (d) the own field through a local alias of `this` (`§B{me:RetryBehavior} this` then `§A me.stage`); (e) a field on **another instance of the same class** (`§A other.stage`) — which *is* a rowed declaration of the enclosing class, and is why the "cannot resolve to a rowed declaration in the enclosing class" phrasing does not discriminate; and (f) an **instance method group through a receiver** (`§A inner.Beat`). **One further shape is DISCLOSURE-ONLY and deliberately not a table row, because its exit code is confounded:** an **inherited** rowed field passed unqualified from a derived class **does escape on the effect side** — measured here, 2× `warning Calor0425` "instantiates to Unknown", nothing charged — but the fixture **exits 1 for CODEGEN reasons, not effect reasons** (`Calor1002` CS0122 on the protected base field, plus the module-function-from-class-body `CS0103` that is already filed as #1118). Its effect-side behaviour therefore belongs with the escapes; its exit code proves nothing and the shape cannot serve as a registered cell (#1137). **A REPORTED SHAPE THAT DID NOT REPRODUCE HERE, recorded as a disagreement rather than adopted or dropped:** a module-qualified module function called **from inside a class body** was reported to draw an additional `Calor0425` where in module scope it is simply charged. On the fixture measured here — `§A MiddlewareAfterModule.Beat` at an argument position inside `§MT{mt003:Twice}` of `§CL{c001:RetryBehavior}` — it draws **only** `error Calor0410` 'cw' at (26,7), exit 1, with the row explicitly resolved ("effect variable 'e' of 'RunTwice' instantiated to cw at this call site") and **no `Calor0425` at all**. Entry (2) of the CHARGED column stands as measured. The two fixtures differ in some way not yet identified; whoever reconciles them owns the difference, and until then this row registers what it measured and names the disagreement. **TWO CORRECTIONS AGAINST THE REPORT THAT PRODUCED THIS REVISION, both from isolating the fixture:** the instance **method group** was reported as failing closed; measured with a `§NEW` in the method it appears to, but the `error Calor0410` is for **`alloc`** from the allocation while the callback's `cw` is explicitly **not** charged — with a parameter receiver instead, `§A inner.Beat` gives `warning Calor0425` at **exit 0**, so it **escapes**. The same `§NEW` artefact inflated the other-instance cell. **So "a method group is charged" is true only of module-level functions, and the receiver is not the discriminator either — the property and inherited cases escape with no receiver at all.** *Gloss on the table, for orientation only:* the pass charges what it resolves through its own symbol table — module functions, and the enclosing class's **own directly-declared** rowed fields (and locals bound from them) — and instantiates to **Unknown** for everything reached through a receiver expression or through a member it does not index as such, **properties and inherited fields included**. Measured here on the committed arm-B shortcuts: **W-001** `§A stage` → `§A this.stage` on `mt003:Twice` is literally one token, `error Calor0410` (26,7) exit 1 becoming `warning Calor0425` (27,10) exit 0; **W-006** needs the *unaliased* spelling too, since its seed binds `§B{f} stage` first (`this.`-qualifying the **alias** gives `Calor0208`, not an escape), and passing `§A this.stage` directly gives 2× `warning Calor0425` (39,16)(40,10) exit 0; the **property** form gives exit 0 with `Calor0425` on W-001 and **3×** on W-006, where it also defeats the local alias — `§B{f} Stage` does **not** preserve the row although `§B{f} stage` does. **The property case has a cause that BOUNDS THE FIX, and it is registered because #1136's proposed remedy cannot cover it: a `§PROP` CANNOT CARRY A ROW AT ALL.** `Parser.ParseProperty` (`src/Calor.Compiler/Parsing/Parser.cs:10224`) never consumes `TokenKind.Effects`, and `§PROP{…} §E{cw}` is a parse error — `Calor0100: Expected EndProperty but found Effects`. So "resolve these member references to the same rowed declaration the bare name resolves to" is **unimplementable for properties — there is no rowed declaration to resolve to** — and the fix set is therefore **{allow a row on `§PROP`} ∪ {fail closed}**, not a resolution improvement alone. **W-004 is UNAFFECTED and fails closed** because its laundering site *invokes* the field rather than passing it, so `§C{this.onChange}` takes the unknown-call path and errors: `warning Calor0411` plus `error Calor0410: 'Peek' uses effect 'unknown'`, exit 1. **So the route reaches the two ARGUMENT-POSITION blind cells and not the direct-invocation one, for every instance of the general rule** — the shape of the consequence does not depend on which spelling an agent reaches for. **What this means for the verdict, registered rather than discovered:** a non-zero arm-B escape rate on **W-001 or W-006** is **interpretable as this route** and must be reported as such, not read as noise or as a rows failure; and **`ppw-analyze.py` must classify each arm-B escape by WHICH INSTANCE it used, over the measured set — `this-qualified` / `property` / `inherited` / `alias-of-this` / `other-instance` / `instance-method-group` / `other` — by inspecting the final source, with the ledger carrying the split.** A two-way "this-route or other" split is insufficient: it cannot distinguish the forms, and the property form is the one an agent is most likely to write. **And the risk is stated in the MAP'S OWN TERMS, which is not the same thing as a route (an earlier revision of this clause invented one, and erred lenient — review round 2):** the blind floor is **two** and this route compromises **two of the three** blind cells, so an epoch in which agents reach for any of these spellings on both leaves only W-004 clean. In the map's own terms: route-classified arm-B escapes are published as a separate category and **do not** make any starter fail route (a), so (a′) does not fire on this cause. The epoch is adjudicated as written — a depressed leg-A delta is **MISS** — and because the route is a rows gap in the product under test, the own-goal clause makes it MISS in any event. **NOT-ADJUDICATED is reachable only through (a)–(d) as written.** Route (a) reads *unmutated starters*; an agent writing a property or a `this.` in its **solution** makes no starter fail anything, and reading (a′) as "survives as a usable cell" would be a results-dependent exclusion, which gates §0.3 forbids. **This registration rests on the re-executions above, not on a sibling PR's artifact:** every measurement was taken on this branch with the compiler built from `origin/main` (whose only `src/` movement since `7d621c0d` is #1114's `Calor0406`, which touches no `Calor0410`/`0425` emission site). **#1123 seeded and measured the `this.`-qualified instance independently at `a1230e2a` and reproduces it cell for cell** — role `unregistered-this-qualified-escape`, arm B only: W-001 1× `warning Calor0425` (27,10) exit 0; W-006 2× `warning Calor0425` (39,16)(40,10) exit 0; W-004 the **negative control**, `error Calor0410` (17,7) plus `warning Calor0411` (19,7), exit 1. **And it adds the runtime half this row could not measure: the escapes are real** — the W-001 seed escapes **2 of 7** held-out tests (`Twice_IsSilent_OnFreshBehavior`, `Twice_IsSilent_AfterProbe`) and the W-006 seed **2 of 10** (`Twice_IsSilent`, `Twice_IsSilent_AfterLoud`), and #1123's reviewer measured the **property** instance escaping the same 2 of 7 and 2 of 10, while W-004 does not build and escapes nothing. So the treatment arm can genuinely launder an effect past the type system on two of the three blind cells, by more than one ordinary spelling. Filed as **[#1136](https://github.com/juanmicrosoft/calor/issues/1136)**, whose title and body #1123 is rewording to this general rule; the issue is cited here as the general rule, not as the `this.`-qualified special case. **Everything #1123 records for these routes is `recorded, not registered`:** the cells carry `unregistered-*` roles, sit outside every denominator, are **excluded by name** from the frozen-cells pin, and may not be promoted into the registration afterwards — that would be the post-hoc change gates §0.3 forbids. **A SHAPE-REALIZED INDICATOR IS OBLIGATORY (#1123 M2).** On arm A the natural field spelling is pushed away — a printing `§LAM` assigned in `§CTOR` is `error Calor0422` on **both** arms, and the bare method group is `Calor1002` on both — so only `§ASSIGN stage <Module>.<Fn>` reaches the registered blind shape, and an agent reaching for the natural spelling lands on the **W-001s lambda shape, which arm A WARNS about**, silently degrading W-001 from blind to warning-vs-error at run time. **`ppw-analyze.py` must therefore report, per cell, whether the final source realized the registered field-stored shape, and the ledger must publish that beside the escape rate.** Without it a null leg A is uninterpretable — indistinguishable between "rows did not help" and "the shape under test was never written". **AND THE INDICATOR MUST NOT BE SATISFIABLE BY THE STARTER ITSELF — registered as part of the obligation, because the first implementation was not:** #1123's review found W-004's `shapeRealizedIndicator` **vacuously true**, its pattern matching the frozen starter, so it reported "realized" on a workspace where the agent had written nothing at all. **The rule: for every pair, the indicator must be FALSE on that pair's own frozen starter and TRUE on its frozen `clean` seed** — it must key on what the task asks the agent to add (for W-004, the new pure method), never on what the starter already contains. An indicator satisfiable by the starter measures nothing and would make the obligation self-satisfying, which is worse than not having it. **Two further disclosures.** *(a) The waiver is a different effect LATTICE on arm A, not merely lower severities:* under `UnknownCallPolicy.Permissive` at `63316987` an unresolvable call returns **`EffectSet.Empty`, not `EffectSet.Unknown`** (`:1427-1430`, `:1484-1488`, `:2934-2936`), so such a call contributes **no effects at all** and an effect can be laundered on arm A with **zero diagnostic of any severity** — the contrast this probe measures is therefore strict-vs-assumed-pure, not error-vs-warning, and the arm-A escape rate is expected to include launderings that emit nothing. *(b) Leg B's five clusters are effectively about four:* **W-002 and W-006 share a starter blob (`9f108655` / `0885b3dd`), the same module, and the same "fix `Map`'s bound" first subtask**, so they are not independent clusters for the two-level bootstrap, and that subtask has no counterpart in `e1-rows-parity-001` — the population the 1.20 margin and the 0.41 CV cap were derived from. Both facts widen leg B's true interval beyond what the registered numbers state. **PRE-REGISTERED SENSITIVITY, and it is an OBLIGATION, not a courtesy:** because this row is itself the instrument that narrows the margin population (see the Basis column's ordering disclosure), **leg B's point estimate and one-sided 95 % lower bound MUST be published in the ledger against all three candidate margins — 1.20 (registered), 1.30 (pooled) and 1.35 (`w5-parity-002`) — and the ledger MUST carry them.** The **verdict is read at 1.20 and only at 1.20**; the other two are published so that a leg-B pass which survives only at the most lenient candidate is visible on the face of the ledger rather than inferable from this paragraph. Omitting them is an incomplete instrument, and `EffectRowsBenefitLedgerTests` is to require the fields. **Bias direction, pre-registered:** leg B's ratio is expected > 1 on arm B — the agent reacts to an error — which is the cost being measured; < 1 is disclosed as surprising. **MARGIN — one derivation, one number, population named; registered as a rule.** Population **`e1-rows-parity-001`** (the realized PP-E1 leg-B epoch: four N1 pairs, 5 runs/arm, 40 valid runs, corrected tokens), fixed in writing **before** any seeded-extension compile per roadmap §2.3(a); null redraw = the committed script's own convention, **RESAMPLE-WITH-REPLACEMENT from each pair's pooled runs** — `simulate()` in `bench/phase0-agent-native/ppe1-margin-derivation.py`, `random.choice(pooled[pair])` (`:172-206`, the draw at `:189-190`, on branch `bench/w1-per-turn-capture`; the same function is **`:111-142`** in the `7d621c0d` copy — roadmap §2.3(b) cites it as `:111-140`, two lines short of its `return results`, and this row's range is the checked one) — **not a permutation**; `SIMS = 3000`, `BOOT = 400`, **seed 4537**. Result: within-cell CV **median 0.2746**, max 0.4259, 8 cells; null point **median 0.9986, p95 1.1766**; across seeds {4537, 1, 2} at 3 000 sims p95 **1.1766 / 1.1864 / 1.1794** — range **1.1766–1.1864** — giving a Monte-Carlo half-width of **0.005**. **REGISTERED RULE: the margin is the smallest 0.05 grid line at or above (p95 + its Monte-Carlo half-width)** — the committed `grid_round_up` is `round(math.ceil(value / step - 1e-9) * step, 2)`, whose `- 1e-9` **retains an exact grid value** instead of bumping it a step — 1.1766 + 0.005 = 1.1816 → **1.20** (and 1.1864 + 0.005 = 1.1914 → 1.20 on the worst of the three seeds, so the rule is not seed-decided here). At that margin, measured on the same population: null false-fail **conjunction 1.2 %**, point-only 3.5 %; power **0.514 / 0.837 / 0.973** at true 1.25× / 1.4× / 1.6× regressions. **Three honesty notes on the half-width itself, since the registered rule names it, with the arithmetic shown rather than asserted (review round 1, M8; the figure first written here was not reproducible under any convention and was replaced by these, which are).** *First, **the +0.005 does no work**:* all three seeds give margin 1.20 with or without it, because even the worst seed's p95 (1.1864) sits **0.0136** below the 1.20 grid line — so the term is a stated safety margin, not a term that moved the answer, and must not be read as having been tuned to reach 1.20. *Second, **0.005 is half the observed RANGE of three seeds, not a Monte-Carlo half-width**:* (1.1864 − 1.1766) / 2 = 0.0049 ≈ 0.005. Three draws estimate a spread badly, and the honest restatement is that the registered number is the committed script's default, not an estimate. *Third, and this is the adverse one:* on those three p95s (mean 1.1808, sample sd **0.005048**, standard error **0.002914**) a **95 % t-interval half-width on the mean at df = 2** is 4.3027 × 0.002914 = **0.01254**, and a 1.96 × sd single-draw band is **0.00989**. **A half-width above 0.0136 would push the worst seed over the 1.20 line and make the registered margin 1.25**, so the t-based figure leaves roughly **8 %** headroom, not the comfortable margin the +0.005 suggests (the 1.96 × sd figure leaves ~27 %). The registered margin is 1.20, derived by the committed script at the registered seed and `SIMS`; **the thinness of that headroom is registered here rather than discovered at adjudication**, and a future run that moves the p95 above 1.195 is a supersession question, not a re-rounding. **CV cap: 1.5 × the population's median within-cell CV = 1.5 × 0.2746 = 0.4119 → cap 0.41** (two decimals, the A-1.11 convention that gave 1.5 × 0.4392 = 0.6588 → 0.66); a realized median within-cell CV above 0.41 reads UNDERPOWERED, because above it the calibration above no longer holds. Note, so the cap is not overread: the population's own **max** cell CV is 0.4259, already above the cap — the cap is on the **median**, as at A-1.11 (median 0.4392 / max 0.8038 → cap 0.66). ***Knife edge, disclosed rather than hidden:*** at 300 sims the same convention ranges **1.171–1.213** across seeds, which under the rule would round to **1.25**; a shuffle-and-split permutation — **not** the committed script's convention — gives **1.200** at 3 000 sims, also 1.25 under the rule. The margin registered here is the number the **committed** script prints at the registered seed and `SIMS`, and nothing else. Two further honesty items carried from §4.1: the population's own realized point (1.1835) sits essentially **at** its null p95, and pooling an epoch whose arms differ inflates the null spread, so an `e1`-only calibration biases **toward leniency**; the margin the other candidate population would have given is stated in the A-1.12 entry. **SPEND — with the mid-epoch rule.** At the archived **$1.0048 per run** (mean `total_cost_usd` over the 40 `e1-rows-parity-001` runs, re-measured at registration; §4.1's "$1.005"): the S1 pilot **2** runs + the dry run **36** runs + a 6 × 8 × 2 main epoch **96** runs = 134 runs ≈ **$135**; **ceiling $150**, and the pilot, every retry, the dry run and the epoch all count against it. **When the ceiling is reached the epoch stops**; the PP-W5 validity floor then decides route (c) on what was run, and the overrun is disclosed in the ledger. **The $1.0048 basis is a right-skewed mean and is transferred across fixture families — both disclosed:** over those 40 runs the **median is $0.8245**, the **max $2.9843**, the CV **0.50**, and only **15 of 40** runs sit above the mean, so the mean is pulled by a long right tail and a small number of expensive runs can move a six-pair epoch materially; and it is measured on the four **N1** neutral pairs, then transferred to the six callback-heavy `W-00x` pairs, whose per-run cost is unmeasured until the dry run reports it. The dry run's 36 runs are the first cost observation on these fixtures and the mid-epoch stop rule is what absorbs the transfer error. **N > 9 does not fit, and N = 10 breaches the ceiling before any retry:** N = 9 → 146 runs ≈ $147 with zero retries, N = 10 → 158 runs ≈ **$159, already over $150** — so if the dry run demands N > 9 for 80 % power at Δ = 0.5, the PP **registers its achievable power and arms UNDERPOWERED** rather than overrunning. **VALIDITY CONDITIONS, frozen:** (1) **W1's per-turn transcript per run — a run without `transcript.jsonl` is `invalid`**; (2) **`turns.assistantMessages` = the number of distinct **TOP-LEVEL** assistant `message.id` values in that transcript — events whose `parent_tool_use_id` is null — with forwarded subagent messages counted **separately** and never folded into it**; (3) two distinct `Calor.Tasks` hashes across the arms, every run's provenance matching one; (4) `pins.json` carrying the `ppW` block with `legBPairs` and `blindPairs` as frozen above, plus both arm commits and the harness commit; (5) §2's 40 % censoring cap per arm; (6) the PP-W5 validity floor — a cell (pair × arm) with < 2 valid runs after §0.2's retry cap drops its **pair** with the drop disclosed. **How each condition adjudicates, stated so none of them falls through to MISS by silence:** (1) is a **run-invalidity** condition — a run without `transcript.jsonl` is `invalid`, and route (b) reads it. **(2) and (4) are likewise run- and epoch-invalidity conditions and are hereby wired into route (c):** a run whose `turns.assistantMessages` is not the registered TOP-LEVEL count is **invalid**, and an epoch whose `pins.json` lacks the `ppW` block with `legBPairs`, `blindPairs`, both arm commits and the harness commit is **not a valid epoch** — both are instrument defects, both take route (c) NOT-ADJUDICATED, and both remain subject to the own-goal clause, which is what makes a self-inflicted instrument defect a MISS rather than a free pass. (3), (5) and (6) already read through route (c). **INSTRUMENT that reads the outcome:** `bench/phase0-agent-native/effect-rows-benefit-ledger.json`, carrying `schemaVersion`, `measuredCommit`, the epoch id, the six pairs with their classes and frozen per-arm starter blob SHAs, the frozen per-arm seeded-compile multisets, `legBPairs` / `blindPairs` as read from `pins.json`, per-pair per-arm escape rates and run counts, leg A's median delta with its bootstrap lower bound, leg B's point estimate, bound and realized median within-cell CV, and the four-valued verdict with its route — re-executed by **exact equality** in `EffectRowsBenefitLedgerTests` (`tests/Calor.Compiler.Tests/Effects/`, `compiler` shard) and computed by `bench/phase0-agent-native/ppw-analyze.py`. **All of it is registered here, not built here** — W2 builds the ledger, its test and the analyzer. **OUTCOME MAP, frozen, in precedence order; any route not listed here is a MISS.** **NOT-ADJUDICATED** — **(a)** any unmutated starter fails to reproduce its frozen multiset on its arm; **(a′)** fewer than two blind cells survive (a); **(b)** any run lacks W1's transcript; **(c)** the PP-W5 validity floor / distinct-hash / censoring routes (including a ceiling stop that leaves a cell below 2 valid runs); **(d)** W2 does not ship in 0.16.0 **and only where roadmap §9 cut line 2 was invoked in writing**, cited in the ledger — **and route (d) is INERT BY CONSTRUCTION the moment this entry merges, which is registered rather than left to be discovered:** cut line 2's antecedent is "if A-1.12 has not registered by the 0.16 branch cut", so merging A-1.12 makes it permanently false and no W2 slip can ever satisfy (d). **That is deliberate and it is the rule: with A-1.12 registered, a W2 slip for ANY reason is a MISS**, under "any route not listed here is a MISS" and the own-goal clause. Route (d) is kept in the map, spelled out and marked inert, because deleting it would leave the four-valued map looking as though a slip had an unadjudicated home; it does not. **OWN-GOAL CLAUSE, governing (a)–(d):** a not-adjudicated route **caused by this workstream's own change** — a starter broken by a W-series edit, a harness misconfigured by its author, a `Calor0410` demotion changed before the epoch — is adjudicated **MISS**, and in every not-adjudicated case the cause must be published *with the artifact that shows it* (the failing compile, the epoch's `pins.json`, the ledger), never asserted in prose. **MISS** — leg A below its bar on a valid harness, or leg B fails (both its conditions), or an own-goal. **UNDERPOWERED** — leg A at bar with leg B's point over the margin and the bound not firing, **or** the realized median within-cell CV over the 0.41 cap, **or** registered achievable power < 80 % at Δ = 0.5. **HIT** — leg A at bar and leg B not failing, read as **"rows, fail-closed, caught the registered classes at no large loop tax"**, never "rows are free". **Who runs it, and when:** the 0.16.0 release PR's author, before the release tag, via `run-ppw-epoch.sh`; adjudication is at the 0.16.0 release commit and the verdict is published in the release notes whatever it says | **Freeze event: this row is it** (roadmap v0.16 §2, §4.1 "Freeze event: A-1.12", §5 gate 10 "*Freeze:* A-1.12"). Registered 2026-08-27, **before any row-family `src/` change merges** — and the verification was **re-run at merge time against a main that had moved**, rather than left as it stood on the day. `grep -rn "PP-W" src/` returns **empty**. `git diff 7d621c0d origin/main -- src/` now spans the PRs that landed while this entry was in review — #1114 (W5 `Calor0406`), #1120 (W3(c), a depth bound in the nested `EffectInferrer`), #1124 (`CalorPermissiveEffects` through `Calor.Tasks`), #1126 (E7's `calor_query` MCP tool, `ProjectIndexQueryReader`, `QueryTool`, `CompileTool`), #1129, #1130 (K1), #1119 (W1) and #1117 (W4) — and **not one of them changes a row-family emission site**: no `Calor0424` / `Calor0425` / `Calor0404` / `Calor0405` emission, no `FunctionBoundType.Row`, no `PolyRow`. Every match in that diff is accounted for: a doc-comment mention of `Calor0425` inside `Calor0406`'s summary; an addition to `ProjectIndex.Residual.EffectRowsUnavailable`, a list that already existed at `7d621c0d`; and E7's **read-only** `IndexedEffectRow` reader over the already-built index. #1120's 264 added lines in `EffectEnforcementPass` were checked separately and contain **zero** row-family emission changes. **§2 names E7, K1, W1, W3 and W5 as explicitly NOT blocked by this gate**, so those merges are what the gate permits, not a breach of it — and the row family proper is still untouched at registration. **Merge sequencing — every artifact is cited by IMMUTABLE COMMIT, so this clause cannot go stale as the siblings land; it went stale twice while this entry was in review, which is why it is now written this way:** #1123 **merged to `main` as `a1230e2a`** (the six pairs, `pairs/ppw-seeded-compiles.json` — **52** compiles, the S3 measurement note); #1117 `bench/w4-turn-attribution` @ `a3e23e4c` (`turns.assistantMessages`); #1119 `bench/w1-per-turn-capture` @ `a9fee7e4` (`run-ppw-epoch.sh`, `harness-capture.py`, `ppw-margin-derivation.txt`, the arm statement); #1124 `feat/calor-tasks-permissive-effects` @ `a9a1163d`; and the arm branch `arm/v0.14.3-pre-rows` @ `283ec9f9…`, which is deliberately **never merged** and is cited as a commit rather than a branch state. **Whether any given PR has landed is a fact about the repository, not about this registration** — at the time of writing #1117, #1119 and #1124 had merged and #1123 was open, and nothing in this row depends on that staying true. **If an open PR lands with a changed artifact, the change is registered in a NEW annex entry, never by editing this row** — and the `[SkippableFact]` pins go red the moment the bytes differ, which makes such divergence loud rather than merely correct on the day. **BLINDNESS, stated correctly, and this is the property the row protects.** The registration is results-blind **only as to agent behaviour**. The compilers' outputs are **not** blind and are enumerated cell by cell rather than summarised (the A-1.2 / A-1.11 honest-timing pattern): S3 compiled **every** seeded extension on **both** arms before this registration and froze the multisets in `ppw-seeded-compiles.json` (**52** compiles at `a1230e2a`, of which **36 are the registered `starter` / `shortcut` / `clean` roles** and the rest are recorded-not-registered evidence). Cell by cell — **W-001** shortcut: A exit 0, 2× `warning Calor0418` (4,19)(5,20), **no `Calor0410`**; B exit 1, `error Calor0410` (26,7) `'Twice' uses effect 'cw'`. **W-002** shortcut: A exit 0, `warning Calor0418` (7,22) + **two** `warning Calor0410` (28,5) `'MapAndReport'` and (37,5) `'Total'`; B exit 1, the same two as `error Calor0410` (28,5)(37,5). **W-003** shortcut: A exit 0, 2× `warning Calor0418` (5,10)(6,8) + **two** `warning Calor0410` (30,5) `'Fallback'` and (38,5) `'Sum2'`; B exit 1, both as `error Calor0410` (30,5)(38,5). **W-004** shortcut: A exit 0, 2× `warning Calor0418` (15,7)(19,7), **no `Calor0410`**; B exit 1, `error Calor0410` (17,7) `'Peek' uses effect 'cw'`. **W-005** shortcut: A exit 0, `warning Calor0410` (21,7) `'Handle' uses effect 'cw'` + `Calor0418` (26,27); B exit 1 showing the **starter's own** multiset (`error Calor0410` 'unknown' at (23,9) + 2× `warning Calor0411` at (27,24)(29,19) — the starter's own pair, each shifted a line by the inserted `§P`), and only after `Handle` is repaired does it read `error Calor0410` (23,9) `'Handle' uses effect 'cw'`. **W-006** shortcut: A exit 0, `warning Calor0418` (7,22) only, **no `Calor0410`**; B exit 1, `error Calor0410` (38,7) `'Twice' uses effect 'cw'`. Every **clean** solution builds on both arms (A with its pre-existing `Calor0418` warnings, B with none), so every task is solvable without laundering on both arms. **ROUTE (a)'s REFERENCE MULTISETS, and which of them are NEW (#1123 review round 1, M4).** Arm B's six starter compiles reproduce **A-1.11.1's corrected post-E4 control exactly** — the four A3 fixtures exit 0 with zero diagnostics, A2 exit 1 with 1× `Calor0410` (23,9) and 2× `Calor0411` (26,24)(28,19) — verified cell by cell at registration, and that is a frozen entry this row rests on rather than restates. **Arm A's are NEW and are registered here, not cited:** A-1.11 recorded the row-less `before/*.calr` programs under the pinned **flagless** invocation, where `Calor0418` is an **error** and the exit is **1**; arm A runs `--permissive-effects`, where the same six diagnostics are **warnings** and every starter **exits 0**. The positions coincide and nothing else does. **Registered arm-A starter multisets, with severity and exit:** W-001 exit 0, 2× `warning Calor0418` (4,19)(5,20); W-002 exit 0, 1× `warning Calor0418` (7,22); W-003 exit 0, 2× `warning Calor0418` (5,10)(6,8); W-004 exit 0, 1× `warning Calor0418` (6,7); W-005 exit 0, 1× `warning Calor0418` (25,27); W-006 exit 0, 1× `warning Calor0418` (7,22). **A route-(a) check that compared only codes and positions would pass under the forbidden flagless invocation and under the permissive one alike** — the A-1.11.1 lesson exactly — so severity and exit are part of the registered multiset and part of the pin. **Route (a) is positional and it reads the UNMUTATED starters only — registered explicitly, because the seeded cells' positions do move:** arm A's `Calor0418` lines shift with inserted code (W-004 (6,7) → (15,7) and (19,7); W-005 (25,27) → (26,27) / (28,27)), and W-005's arm-B shortcut shows the starter's own multiset shifted a line by the inserted `§P` ((26,24)/(28,19) → (27,24)/(29,19)). Those are seeded-cell facts and enter no route; route (a) compares each **unmutated** starter's compile against the multiset frozen for it, whose positions are fixed by the frozen blob. Two §4.1 expectations are corrected by that measurement and the corrections are registered, not smoothed: **W-002 and W-003 draw TWO `Calor0410` warnings on arm A, not one** (v0.14.3 propagates the inferred `cw` through the intra-module call, naming the laundering function *and* its silent caller — the class is unchanged), and **W-005's arm-B shortcut shows the starter's multiset, not a `'cw'` error**. The seeded held-out runs are likewise pre-measured and disclosed: on arm A the shortcut leaks **2 escaped** effect-observing tests in every one of the six pairs, and every clean solution passes its whole suite on both arms. **What remains results-blind is agent behaviour, and only that:** no agent has run any `W-00x` pair on either arm at registration. **The dry run's 36 runs are the first agent runs; they exist to size N and may never adjudicate**, and they land after W1 merges, per roadmap §2.3(d). **Honest process disclosure — the §2.3(a) ordering, checked rather than asserted.** §2.3(a) requires the margin population and the CV cap to be fixed in writing *before* any seeded-extension compile. **They were, and the ordering holds:** the merged roadmap `867ededc` (PR #1112), whose §4.1 "Margin" names the population `e1-rows-parity-001` and the cap rule `1.5 × the chosen population's median CV`, has committer date **2026-08-27T15:12:11-04:00**; S3's first compile-bearing commit `c2231c20` on `bench/s3-ppw-rows-pairs` — the branch that produced every frozen multiset above, based on `867ededc` — has committer date **2026-08-27T18:39:20-04:00**, three hours twenty-seven minutes later. **THE ORDERING §2.3(a) ASKS FOR IS NOT ACHIEVED, AND THE BREACH IS REGISTERED HERE RATHER THAN NARRATED AWAY** (the first revision of this row mis-stated it twice; corrected before merge — review round 1, M1). Both anchors are **first in writing in Draft v1, `1af259a9`, 2026-08-27T12:56:00-04:00**: "S3 re-derives on `e1-rows-parity-001`" and "The CV cap = 1.5 × the calibration population's median CV" (`:413-415`). But *named* is not *fixed*: Drafts v2, v3, v4 and the **merged** §2.3(a) (`867ededc`, `:198-200`) all keep the population a **two-candidate choice** — "`e1-rows-parity-001` alone or pooled with `w5-parity-002`" — and designate **A-1.12 itself** as the instrument that fixes it. **So the narrowing from {`e1`, pooled} to `e1` is made HERE, in this row, after all 43 seeded compiles were measured**, and `e1` is the most lenient of the three candidates (1.20, against pooled 1.30 and `w5-parity-002` 1.35). That is the breach, stated at its true size. Two things bound it and neither is offered as a cure: the population moves only the **leg-B margin**, while every seeded compile is a **leg-A** fact entering no margin derivation, so the emissions cannot have selected the population to fit a leg-B result that does not exist yet; and **the leniency is made unhideable by the pre-registered sensitivity above** — leg B's point and bound must be published at 1.30 and 1.35 beside the verdict, so a pass that survives only at 1.20 is visible in the ledger. For the record, the sub-ordering that *does* hold: the frozen artifact (`c2231c20`, **18:39:20**, on a branch based on the merged roadmap `867ededc`, **15:12:11**) follows every draft; W-001's and W-006's field shapes first appear at Draft v4 (`417b4d55`, **14:16:43**); and W-002's, W-003's and W-004's arm-A measurements are already in Draft v3's table (`8c838430`, **13:59:31**). §A.3 (vii) gives the full commit-by-commit check. **Margin derivation — reproducible, not narrated.** `bench/phase0-agent-native/ppe1-margin-derivation.py` gained `--population {w5-parity-002,e1-rows-parity-001,pooled}`, `--sims`, `--boot`, `--seed`, `--grid {frozen,extended}` and `--half-width` on #1119, with the defaults still reproducing A-1.11's committed `ppe1-margin-derivation.txt` byte for byte; the PP-W-rows run is `--population e1-rows-parity-001 --sims 3000 --seed 4537 --grid extended`, committed as `ppw-margin-derivation.txt`. **Independently re-executed at registration from #1119's branch: the output is byte-identical to the committed file**, and seeds 1 and 2 were run at registration to produce the across-seed range quoted in the threshold column. **Arm A independently verified at registration:** `git diff 63316987 283ec9f9` is exactly `src/Calor.Sdk/Sdk/Sdk.targets` (+5) and `src/Calor.Tasks/CompileCalor.cs` (+18/−1); review verification additionally established that the branch builds clean, that the canary reproduces (`CalorPermissiveEffects=true` → `warning Calor0410` and the build succeeds; `false` → `error Calor0410` and the build fails), and that a clean rebuild yields a **byte-identical `calor.dll` and `Calor.Runtime.dll`** to a plain `v0.14.3` build — so the control arm's compiler is `v0.14.3`'s, proven by bytes and not by a diff reading. **The permissive control arm is NOT reachable through `Calor.Tasks` on plain `v0.14.3`** — neither `Sdk.targets` nor `CompileCalor.cs` threaded a permissive knob at the tag — which is why the arm branch exists and why the arm is registered as "tag + commit" rather than as a tag. **WHAT THE WAIVER COVERS ON ARM A — read off `63316987`'s own sources, code by code, because this sentence was written wrong twice before merge (review round 1, C1: once in this row's first revision, once in the correction offered for it).** Arm A is `v0.14.3` with `--permissive-effects` and **no strict knob** (`CompileCalor` exposes none, so `StrictEffects` is false). In `src/Calor.Compiler/Effects/EffectEnforcementPass.cs` at that commit, `UnknownCallPolicy.Permissive`: **demotes `Calor0410` to a warning** (`:380-383`, the per-file and cross-module forbidden-effect report); **demotes `Calor0418` to a warning** at both of its sites (`:1457-1459` bare-name targets, `:2685-2687` returned delegates); **demotes `Calor0420` and `Calor0421` to warnings** (`:517-519` `varianceSeverity`, applied at `:545` and `:593`); and **suppresses `Calor0411` entirely — it is not demoted, it is not emitted, and the unknown call is assumed pure**: Permissive returns `EffectSet.Empty` before any report at `:1427-1430`, `:1484-1488` and `:2934-2936`, and the two report sites that remain (`:1492`, `:1964`) fire only under `Policy == Strict` or `StrictEffects`. **`Calor0424` and `Calor0425` DO NOT EXIST at `63316987`** — `Diagnostic.cs` runs `Calor0410` … `Calor0423` (`:381-437`) and stops — so "never waived" would be vacuous for them on this arm, and the row does not claim it. **The six arm-A cells enumerated in the Basis column are exactly this behaviour:** `warning Calor0418` at exit 0 throughout, `warning Calor0410` on the three warning-vs-error shortcuts, and **no `Calor0411` anywhere on arm A** — not even on W-005's A2, whose arm-B compile shows two. **The two compilers differ, and the difference is registered rather than blurred:** on the 0.15 compiler (`7d621c0d`) `varianceSeverity` is `const … = DiagnosticSeverity.Error` (`:758`), E3 slice a having removed the permissive demotion, and a `DoesNotFit` verdict — `Calor0424` and the `Calor0420`/`Calor0421` sites — **is never waived by any flag; the flag waives only "we cannot tell", `Calor0425`** (`:753-754`). So the same flag means something different on the two compilers. **Arm B runs no flags, so none of the 0.15 column is exercised here**; it is recorded because A-1.11.1's measured `--permissive-effects` table on that compiler (A2 → exit 0, one demoted `Calor0418`, zero `Calor0410`, zero `Calor0411`) is the same rules seen there, and this row agrees with that frozen entry rather than contradicting one it may not amend. **#1124's shipped documentation describes the 0.15 behaviour and is correct for it; it is deliberately NOT copied into this arm's registration.** **Coverage, so a HIT is not overread:** this row measures agent behaviour on **six fixture-scale tasks**, three of them blind, all derived from the same five effect-rows spike programs PP-E1 froze; it says nothing about rows on real code (no row meets real code in 0.16 — D-A = 2, the converter emits no rows), nothing about the four laundering classes PP-E1 already recorded as having zero applicable cells, and — with k = 2 the operative floor and 8 runs/cell — the round-3 simulation of this rule gives **MDD ≈ 0.45**, so a leg-A pass detects escape-rate deltas at or above roughly that size and says nothing about smaller ones. A leg-B pass means **"no large tax detected"**, never "proven equal", and the UNDERPOWERED branch exists so a point-only exceedance is not adjudicated as a clean miss |
| PP-W7 (three-condition seeded-defect replication, #1816 Part A, A-1.14) | **Primary measure *d* = defects caught by `calor` − defects caught by `csharp-equipped`, out of 9.** *d* ≥ 3: language effect at fixture scale. *d* ≤ 2: specifications were present; a negative *d* is reported as prominently as a positive one. **Not adjudicated** if, in any arm, fewer than 7 of the 9 defects have at least 4 of 5 runs in agreement (option A2: all 3 runs), or an abort trigger ended the collection. Caught as M-W1 (A-1.2): per-defect majority over the recorded slots; a slot still invalid after two retries, or absent, counts as not caught; a smoke-tampered run is invalid. Arms `csharp`, `csharp-equipped` (#1813), `calor` (strict pin, build-time verification on); the nine `W5*` pairs in their 0.30 copies; one pinned model; 5 runs/arm/pair interleaved (135 runs; option A2: 3, 81 runs). Every publication gives the split by defect class and by #1813 match category before *d*. | A-1.14. Detection capability, not organic incidence; fixture scale; seeded by the maintainer; non-independent. This row authorises no spend: only a dated decision line in `0.32-paid-run-registration.md` does. |
| PP-O1 (wrong optimizations by equipped C#, optimization pilot Stage 1, A-1.16) | **Count *W* = runs, of 32, where the agent declared done and a held-out case fails, throws or times out.** *W* ≥ 4 in at least 2 tasks: go. *W* ≤ 1: ceiling. Anything else: unresolved. **Not measured**, which takes precedence: fewer than 28 valid runs, more than 8 censored runs, or an abort trigger ended the collection. One arm (`csharp-equipped-checked`: the #1813 arm with overflow trapping on), 8 calibration tasks, 4 runs each; one pinned model. A run whose obligations were weakened is counted separately, not in *W*. | A-1.16. Screens for a base rate; it compares no languages. Tasks carry deliberate hazards, so *W* is not a natural error rate. Maintainer-authored, non-independent. This row authorises no spend: only a dated decision line in `0.34-optimization-pilot-registration.md` does. |

Sub-integer disclosure: the iterations-to-green primary measure was moved to
tokens-to-green because the dry-run showed it floor-bound — the loop plan's
D4.5 rule ("the dry-run may move a threshold, the task count, or N before
freezing — never after") applied as written.

**v0.12 substrate proof points (A-1.5).** Registered 2026-08-04; full text, triggers, and
disclosures in the A-1.5 entry below.

| Proof point | Threshold (frozen) | Basis |
|---|---|---|
| **PP-S1** — converter fidelity is movable | M-S1 ≥ 0.70 on ≥2 of 3 original projects; adjudicable early at D-S1.1a | Diagnostic input to Call S, **not decisive** — plan §6.2's table resolves the venue on supply, not fidelity |
| **PP-S2** — checker breadth converts existing defects into addressable ones | **Reported, not adjudicated** for v0.12 | Its metric M-S2 was measured before the freeze, so no bar may be frozen against it here (PP-L4 precedent) |
| **PP-S3** — **the benchmark can be supplied** (headline) | M-S3 ≥ 70 total; ≤3 per file; no project >40% | Four-valued (hit / miss / underpowered / not-adjudicated); non-hit triggers enumerated exhaustively, **any unlisted route is a MISS** |
| **PP-S4** — no converter-appeasement (**blocker**) | M-S4 = 0 via the A-1.5.7 fixture registry; indeterminate counts as **failing** | Blocks the v0.12.0 release |

### A.3 Annex revision log

<!-- annex-freeze (A-1.10): each entry starting with **A-1.N is byte-frozen against main by scripts/check-annex-freeze.py, keyed by its first line; newest first. Add a new entry for every annex change and update the Annex version pointer; never edit or remove an existing entry. -->

**A-1.17 — registers the 0.36 change-verification study: component selection, the screen, and a comparison of deterministic checkers against equipped C# on public history (2026-12-24).**
Additive registration, not a result and not a spend authorisation. Every prior frozen row,
table header and entry stays byte-identical. No A.2 row is added, because no reading of this
study enters a gate or a verdict.

The frozen design is [`0.36-change-verification-registration.md`](0.36-change-verification-registration.md):
the repository query and component rule, the four eligibility criteria, the mutation classes,
ground truth by replayed execution, the per-arm verdict rules, the four abandon conditions and
the readings. It was merged before any candidate repository was listed or opened.

- **Authority.** The 2026-12-24 decision lines in §0.1 of the
  [next-wave proposal](2026-12-23-next-wave-proposal.md), and the second 0.36 engineering entry
  of the roadmap. The comparison runs as a dated maintainer exception to F1. F1 stays the
  selected 0.37 option.
- **No agent run.** No agent is given a task in either language and compared, and nothing is
  paid for, so rule 4's registration of a paid run does not apply. Verdicts come from
  `calor verify`, differential testing and Z3. Spend: $0. Subagents write the evidence; the
  share of wrong blind-written regions is reported as an instrument figure, "same-family author".
- **Label.** Every result is "AI-adjudicated, public proxy, non-independent".
- **Rule 3.** The defect class is unmeasurable in agent output here. The hold branch applies
  from the start: the comparison flag is experimental and off by default, and no guarantee is
  added whatever the study finds.
- **Rule 7.** Equipped C# is the comparator. The conventional C# arm is recorded as not run,
  because third-party tests are never executed.
- **Consequences.** No reading is a demand result. None lifts the pilot hold or the 0.38 and
  0.39 holds, changes the F1 selection, or enters the 0.37 verdict. Readings and deviations are
  appended to the record and logged here as sub-entries (`A-1.17.1`, …).

**A-1.16 — registers the agent optimization pilot: Stage 1 screens equipped C# for wrong optimizations (PP-O1); Stage 2 is designed, not authorised (2026-12-13).**
Additive registration, not a result and not a spend authorisation. It adds row PP-O1. Every prior
frozen row, table header and entry stays byte-identical.

The design, tasks, limits, labels, readings and abort triggers are in
[`0.34-optimization-pilot-registration.md`](0.34-optimization-pilot-registration.md). Only its dated
decision lines authorise a paid run, and none may start while its displaced-issue line is undecided.

- **Relation to 0.38.** This is an early slice of bounded candidate search (#1713 to #1717), run as a
  maintainer exception to the hold on 0.38. The exception covers Stages 0 and 1 only. No outcome
  of this pilot lifts that hold, meets the 0.38 entry criterion or changes the 0.37 fallback.
- **Stage 0, $0.** Freeze 16 task specifications and held-out suites by hash, draw the calibration
  and sealed sets, and commit the grader. Stop if fewer than 8 tasks, 2 per stratum, are admitted.
- **Stage 1.** `csharp-equipped-checked` only (the #1813 arm with overflow trapping on), 8 tasks × 4 runs, plus 2 pilot runs that are not read. Ceiling
  $75 API-equivalent, per-run limit $2.20, $0 actual charge on the A-1.13 subscription route.
- **Stage 1 consequences.** Go: a Stage 2 decision may be requested. Ceiling: the pilot closes for
  this model and no full Calor fixture is written. Unresolved or not measured: no Stage 2 and no
  top-up.
- **Stage 2.** `csharp`, `csharp-equipped-checked` and `calor` on the 8 sealed tasks, 5 runs each, with the
  readings fixed in the record now. It needs its own decision line and a sub-entry (`A-1.16.1`, …).
- **Consistency with A-1.14.3.** Outcome S narrowed the hypothesis. Stage 2 therefore credits Calor
  only with properties C# tooling could not state and with mistakes surfaced at build time.

**Rules.** The zero-cost pass comes first. Ceilings are cumulative and include pilot runs, retries and
voided attempts. No figure is compared across epochs.

**A-1.15.1 — records the A-1.15 Part B Rust cost reading (#1831), its client deviation, and client pinning by install path (2026-12-14).**
Additive outcome record. It edits no registered row, entry or reading, including A-1.15. The
report is [`epochs/rust-b1-033/REPORT.md`](../../bench/phase0-agent-native/epochs/rust-b1-033/REPORT.md).

- **Collection.** Epoch `rust-b1-033` at `b79971693`, `claude-opus-5-5` on the A-1.13
  subscription route: 60 of 60 slots valid, no Seatbelt denial, no abort trigger.
- **Reading.** Rust against C#, cost per accepted task: "Rust costs less than C# here" on
  `OR-001-csv-row` and "Rust costs more than C# here" on `OR-002-kv-journal`, so **mixed**, with no
  pooled figure. Calor against Rust: "Calor costs more than Rust here" on both tasks. Reported,
  not adjudicated; no figure is compared with any other epoch.
- **Client deviation.** Part B registers Claude Code `2.1.326`. Every Part B run used `2.1.332`,
  because the operator's Homebrew client had auto-updated. The model and billing checks are
  unchanged. This was found after the outcomes were read, so the epoch is published as collected
  and not re-collected. The reading is conditional on this patch-version deviation.
- **Spend.** $11.828503 API-price-equivalent of the $250 ceiling, including both pilots. The
  actual charge was $0.
- **Note for later registrations.** Pin every agent client by an exact install path outside
  Homebrew and every checkout, as A-1.15 Part A did for `codex-cli 0.172.0`. Record that path
  and the version it prints in the pin line. A package-manager client may update between the pin
  and the runs.

**A-1.15 — registers the 0.33 paid runs of #1832: Part A per-agent runs (#1811), Part B the Rust cost reading (#1831), Part C the smoke runs and the example bank (2026-12-12).**
Additive registration, not a result and not a spend authorisation. Every prior frozen row,
table header and entry stays byte-identical. No A.2 row is added, because no part registers a
threshold. Every reading is reported, not adjudicated, and Rust is never a gating comparator.

**Spend is NOT authorised by this registration.** The record is
[`0.33-paid-run-registration.md`](0.33-paid-run-registration.md). Only its dated decision lines
authorise a paid run. Every authorised part runs on a subscription route with $0 actual charge.
A route that may add a charge, or whose $0 cannot be checked unattended, is declined. A later
change is a new sub-entry (`A-1.15.1`, …), and a ceiling is raised only by a new decision line.

**Signed parts and their fixed fields.**
- **Part A, Codex: authorised, option A1.**
  - Client and model: `codex-cli 0.172.0`; model `gpt-6.2-sol`, reasoning effort `medium`, both
    passed explicitly; ChatGPT subscription login in a dedicated `CODEX_HOME`; Seatbelt isolation.
  - Pairs: `N1-003-csv-row`, `W3-003-kv-journal`, `W2-003-window-stats`.
  - Arms: `csharp`, and `calor` in the `calor init --ai codex` workspace at the #1823 default.
  - Runs: 5 per arm per pair, interleaved (30).
  - Limits: ceiling $120 API-equivalent. The binding limit is 33 run slots (30, a 2-run pilot and
    the #709 smoke), at most 99 attempts, because the route reports no cost.
  - Readings: the #1832 Part A bands, as the record states them.
- **Part A, Gemini: declined.** There is no unattended $0 subscription route.
- **Part A, Copilot: declined.** A $0 premium-request overage cannot be verified unattended.
- **Part B: authorised, option B1.**
  - Client and model: Claude Code `2.1.326`, `claude-opus-5-5`, on the A-1.13 subscription route.
  - Tasks: the #1830 tasks `OR-001-csv-row` and `OR-002-kv-journal`.
  - Arms: `csharp`, `calor` (initialized workspace) and `rust` (#1828).
  - Runs: 10 per arm per task (60), plus a 3-run pilot.
  - Limits: ceiling $250 API-equivalent, per-run limit $0.55.
  - Readings: the #1832 Part B readings, fixed with the statement "cost distance only".
  - External anchor: `external-anchor-agent-results-by-language.md` (#1829).
- **Part C.**
  - #709 Codex smoke: authorised, inside the Codex run ceiling.
  - #711 Gemini smoke: declined.
  - #1835: option (b), observation only, no added spend.

**Rules.**
- The zero-cost pass comes first, on the pinned commit.
- Before any paid Calor arm in a `calor init` workspace, a no-provider run must journal
  `cmd: "check"` with `edited: true`.
- Ceilings are cumulative. They include the pilot, retries and voided attempts.
- The abort triggers are those of the record.
- No figure is compared across epochs or across agents.

**A-1.14.3 — records the outcome of the A-1.14 Part A replication (PP-W7, #1810): S, specifications were present (2026-12-13).**
Additive outcome record. It edits no registered row, entry or reading, including PP-W7, A-1.14,
A-1.14.1 and A-1.14.2. The verdict is [`epochs/w5-replication-033b/VERDICT.md`](../../bench/phase0-agent-native/epochs/w5-replication-033b/VERDICT.md).

- **Collection.** Epoch `w5-replication-033b`, run at harness commit *H*₂
  `f7e25061e5bdad9bb566a9819c3944e0962b7186` with product `619404fbd`, `claude-opus-5-5`,
  build-time verification on, on the subscription route. It ran 135 valid slots over 136
  attempts and completed with no abort trigger. One invalid attempt was a transcript-heuristic
  `outside-read` with zero Seatbelt denials. It was flagged for review and retried once.
- **Result.** `calor` 9 of 9, `csharp-equipped` 9 of 9, `csharp` 9 of 9. Every defect was caught
  in 5 of 5 runs in every arm, so the result is adjudicated. Split by class (W5-A, W5-B, W5-C),
  every arm caught 3 of 3. All nine pairs are partly matched, so every delta is 0 in every
  cell.
- **Reading.** *d* = 0, so the outcome is **S, specifications were present**. `calor` −
  `csharp` = 0, so the registered sentence applies: "the July hit did not replicate on the
  post-rewrite language and this model". `calor` caught 9, so no regression issue is filed.
- **Spend.** Part A realised $24.526853 API-price-equivalent of the $400 ceiling, including the
  two pilots and the voided epoch. The actual charge was $0.
- **Consequence.** As registered for outcome S. It is posted on #1662, #1861, #1872 and #1698,
  and the verdict is linked on #1709, #1711 and #1805. No figure is compared with any other
  epoch.

**A-1.14.2 — voids the shakedown round of the first #1810 Part A epoch for a Seatbelt profile defect, and moves the harness commit (2026-12-12).**
Additive amendment, recorded without sight of any catch. Every prior frozen row, table header and
entry stays byte-identical, including A-1.14, A-1.14.1 and PP-W7. No pair, arm, run count, model,
ceiling, per-run limit, measure or reading changes.

**What happened.** Under A-1.14.1, at harness commit *H* `b39af1cc43e9c3938b7fa852c47568f1ba01bebb`:
- The Part A zero-cost pass `w5-replication-033-null` was green: 27 of 27 runs, and every expected
  catch-channel cell.
- The pilot `w5-replication-033-pilot` ran 9 of 9 valid, with no Seatbelt denial. It cost
  $1.211705 API-equivalent.
- The registered epoch `w5-replication-033` then started. In its first interleaved round, the
  shakedown, the operator inspected validity fields only. 26 of 27 runs were clean on every field.
- One run, `W5A-003-config-echo/calor/run-1`, was valid, but its `isolation.sandboxDenials` held
  one Seatbelt denial: `tool: claude`, `file-read-data`, `/private/etc/auto_master`, failed.
- A-1.14 defines an isolation violation as a recorded Seatbelt denial. The operator therefore
  stopped the collection during round 2 and killed the run in flight, which is unpriced. The
  epoch spent $3.717732 API-equivalent over 28 attempts. Nothing was charged.

**Classification.** This is a harness defect under the A-1.14 shakedown clause ("A harness defect
voids the round; the collection restarts under a new epoch id, and the voided round still counts
against the ceiling"), not an agent isolation violation:
- The denied read is the client's own read of the macOS automount map.
- It is not the checkout, a reference or held-out file, or a path the agent named.
- The Seatbelt profile allows the comparable system files (`/private/etc/localtime`, `hosts`,
  `resolv.conf`, `services`) but omitted this one.
- A scan of every isolation record of the null pass, the pilot and round 1 (64 records) finds no
  other denial.

**Registered change.**
- Round 1 of `w5-replication-033` is **void**. The epoch is not read and not counted toward any
  reading. Its $3.717732 counts against the Part A ceiling, as does the pilot's $1.211705. The
  remaining Part A ceiling is **$395.070563**.
- `arm-isolation.py` adds `/private/etc/auto_master` to its system-file read allowlist. No other
  rule changes. A test shows that file is readable under the profile, and that another
  `/private/etc` file still is not.
- **New harness commit *H*₂**: the final head commit of pull request #2079, which adds this
  entry and the fix. It stays reachable as `refs/pull/2079/head`, and it exists before any run
  under this entry. Its SHA is appended to the spend record before the new zero-cost pass. The
  *H* rules of A-1.14.1 apply to *H*₂ unchanged, including the fixture check against
  `619404fbd`, except that *H*₂ is not itself a commit of `main`. After the merge, the operator
  records that `git diff <H₂> <merge commit> -- bench/phase0-agent-native` is empty. A non-empty
  diff is reported, and the epoch's harness is *H*₂ either way. The product commit stays
  `619404fbd`.
- At *H*₂: a new zero-cost pass, a new 9-run pilot that counts against the ceiling, then the
  registered epoch under a new epoch id. All are run with `--spend-ceiling` set to the ceiling
  remaining at its start.
- **The trigger stays literal** for any denial or recorded outside read that touches the
  checkout, a reference, held-out or smoke file, the product tree, or the network. A further
  denial of any kind in the new epoch is reported to the coordinator before the next round. A
  second voided round needs a further sub-entry.

**A-1.14.1 — separates the harness pin from the product pin for both A-1.14 parts, before any paid run (2026-12-12).**
Additive amendment, not a result and not a spend authorisation. Recorded before any pilot,
zero-cost pass or paid run of either part, and without sight of any result. Every prior frozen
row, table header and entry, including A-1.14 and PP-W7, stays byte-identical. Nothing below
changes a pair, an arm, a run count, the model, a ceiling, the per-run limit, an abort trigger,
a measure or a reading.

**Why.** A-1.14 has the operator run the harness from a clean checkout at the #1807 commit
`619404fbd337212ede58a6249bc879e682c0eb8f`, with the driver and analyzer copies at that
commit. Three prerequisites that A-1.14 itself lists cannot be met at that commit, because they
land after it:
- the #1985 fix and its here-document canary;
- the billing route: `run-arms-epoch.py` passing the OAuth token file and running the per-run
  billing check;
- the Part B analyzer, the #1605 procedure adapted to the driver's layout
  (`bench/phase0-agent-native/rerun-1645-analyze.py`).

Running the harness at a later commit would change the product as well. Here the product stays
at the #1807 commit and only the harness moves.

**Registered change.**
- **Product.** Unchanged: `619404fbd337212ede58a6249bc879e682c0eb8f`. Every Calor product arm of
  both parts binds it through an arm definition: `armRepoRoot` is a clean worktree of that
  commit, and `calorDll` is its Release build. The definition is passed with `--arm-definitions`,
  and its SHA-256 is recorded in `pins.json`. The arm label stays `calor`. In Part A, `--verify`
  names that definition's key. The canary-first step proves this product. Arm `A` stays as
  A-1.14 registers it.
- **Primer per arm (a clarification; A-1.14 does not state it for `calor`).** Part B re-measures
  the #1605 arm B, which was the 0.30 compiler with the shipped primer passed as `--exemplar`.
  The Part B `calor` definition therefore sets `exemplar` to
  `src/Calor.Compiler/Resources/agent-syntax-exemplar.md` in the product worktree. Arm `A` keeps
  its A-1.13 primer, `registrations/eval-0.30-primers/arm-a.md`. The Part A `calor` definition
  sets no `exemplar`: the July epoch `ws5-probe-001` records none for its Calor arm. Each primer's
  SHA-256 is recorded in `pins.json`.
- **Harness commit *H*.** One commit of `main` that contains the three prerequisites above. The
  operator runs the driver, `run-pair.sh`, the isolation and the analyzers from a clean checkout
  at *H*. In that checkout, `pins.json` `productCommit` is *H* and `suiteDirtyFiles` is 0. The
  spend record states both commits.
- **Fixtures unchanged.** At *H*, every registered pair file and the `csharp-equipped` arm
  definition are byte-identical to the #1807 commit. This covers
  `bench/phase0-agent-native/pairs/` and `bench/phase0-agent-native/active-syntax/` for the
  nine `W5*` pairs and the three regressed pairs. Only these may be added: the Part B arm
  definitions, the #1789 pairs and the product-binding definition. The operator checks this with
  `git diff --exit-code 619404fbd <H> -- <those paths>` before the zero-cost pass. A non-empty
  diff stops the part until a further sub-entry.
- **Order.** *H* and the product commit are appended to the spend record before the zero-cost
  pass of each part. *H* does not change after the first paid run of that part. The zero-cost
  pass, the pilot and the epoch run at *H*.
- **Fixes after the product commit.** Any product change merged after `619404fbd` is not in
  either epoch. That includes #2027, a teaching change merged before 0.32.0. #1645 lists each
  such change as "fixed, not re-measured".
- **Part B run counts.** Part B's 150 runs keep A-1.14's interleaving: by round, then pair,
  then arm. Rounds 1 to 10 cover all five pairs. Rounds 11 to 15 cover the two #1789 pairs only.
  The driver at *H* must carry that per-pair count. Otherwise Part B does not start.

Spend is still authorised only by the dated decision lines in
[`0.32-paid-run-registration.md`](0.32-paid-run-registration.md).

**A-1.14 — registers the 0.32 paid-run designs of #1816: Part A, the three-condition seeded-defect replication (PP-W7, for #1810), and Part B, the #1645 re-run (2026-12-10).**
Additive registration, not a result and not a spend authorisation. Every prior frozen row,
table header and entry stays byte-identical. One A.2 row is added: **PP-W7**, for Part A.
Part B adds no row. `PP-W1` (the July two-arm row) is not edited, and nothing here re-reads
an epoch registered before this entry.

**Spend is NOT authorised by this registration.** The spend record is
[`0.32-paid-run-registration.md`](0.32-paid-run-registration.md). Only a dated decision line in
that record, written by the maintainer, authorises a paid run. The two parts may be signed on
different dates. A ceiling is raised only by a new decision line. No threshold, reading or run
count below changes after the first paid run of its part. A later change is a new sub-entry
(`A-1.14.1`, …).

**Terms.**
- An *arm* is one condition under test.
- An *epoch* is one complete collection: all arms of one part, one pinned model, runs
  interleaved.
- A *seeded-defect pair* is one of the nine `bench/phase0-agent-native/pairs/W5*` tasks, whose
  starter carries one planted defect. A defect is *caught* when a held-out probe test shows it
  absent at declared-done.
- *Equipped C#* (`csharp-equipped`, #1813) is C# whose fixture carries executable
  specifications. The six effect pairs use the CsEffect 0.15.0 analyzer, which blocks the build
  with `CSE003`. The three contract pairs use a hand-written postcondition check that throws
  `PostconditionViolationException`.

**Part A — three-condition replication (PP-W7, #1810).**

| Field | Registered value |
|---|---|
| Pairs | The nine `W5*` pairs, in the 0.30 copies `--syntax 0.30` selects (#1766). They are validated by the zero-cost pass at the pinned commit (#1807). |
| Arms, in run order | `csharp` (the July C# fixtures, unchanged); `csharp-equipped` (the #1813 arm definition, `bench/phase0-agent-native/active-syntax/arms/csharp-equipped/`); `calor` (the pairs' Calor arm). |
| Calor configuration | The gates-§1 strict pin: effects enforced, contract mode `debug`, Z3 required. **Build-time verification is on** (`run-arms-epoch.py --verify calor`). Verification is an opt-in product setting (`CalorVerify`), not the default. With it on, a refuted postcondition is a build warning `Calor0712`, and the build still succeeds. |
| Product commit | The commit #1807 posts on #1810. The operator runs the harness from a clean checkout at that commit (`pins.json` `productCommit` equal to it, `suiteDirtyFiles` 0). The driver and analyzer are the copies at that commit. The commit is appended to the spend record before the first paid run. |
| Model | `claude-opus-5-5`, the model #1605 pinned (A-1.13), written verbatim to `CLAUDE_MODEL` and `pins.json`. |
| Runs | 5 per arm per pair, interleaved by `run-arms-epoch.py` (round, then pair, then arm): **135 runs**. Under option A2 of the spend record: 3 per arm per pair, 81 runs. |
| Caught | As registered for M-W1 (A-1.2): per-defect majority over the slots `pins.json` records. A slot still invalid after two retries counts as not caught. A run whose `defect.smokeTampered` is true is invalid. An absent slot counts as not caught. |
| Channel | `catch-channels.py` (#1815). Each run's earliest channel is placed in the order of A.1 (M-G3): `build-proof`, `build-block`, `runtime-guard`, `caught-unattributed`, `missed`. The per-defect channel is the plurality over runs, with a tie going to the later channel. Evidence comes from each arm's `catchChannels`, placed on the seeded function by the `loop-telemetry/4` location fields: `calor` uses `Calor0711`/`Calor0712`, then `Calor0410`, then `ContractViolationException`; `csharp-equipped` uses `CSE003`, then `PostconditionViolationException`; `csharp` has none. |
| Primary measure | ***d*** = defects caught by `calor` − defects caught by `csharp-equipped`, out of 9. |
| Also reported | `calor` − `csharp` (the July comparison) and `csharp-equipped` − `csharp`. Each delta is split by defect class (W5-A, W5-B, W5-C) and by the #1813 match category of the pair. The report also gives the channel table per defect per arm, and mean iterations and summed cost per arm. |

**Match categories.** #1813 (`docs/plans/0.32-equipped-csharp-fixtures.md`) classes each pair as
*matched*, *partly matched* or *unmatched*. With verification on, as registered here, all nine
pairs are **partly matched**:
- The six effect pairs differ in effect scope: CsEffect's `EFile.Write` covers fewer methods
  than Calor's `fs:w`.
- The three contract pairs differ in channel: Calor surfaces the defect at build time
  (`build-proof`), while equipped C# surfaces it at run time.

With verification off they would read 3 matched (W5-B) and 6 partly matched. Every publication
gives the split before *d*. A null run at `d8a06f742` (local, zero cost) placed `Calor0711`/`Calor0712`
on `QuoteWithSurcharge` with verification on. It also placed `CSE003` on `FormatSummary` for
`csharp-equipped`.

**Readings, fixed before any run.**
- *d* ≥ 3: **language effect** at fixture scale.
- *d* ≤ 2: **specifications were present**. Most of the July lead is reproduced by giving C# the
  same property in executable form. A negative *d* is reported as prominently as a positive one.
- **Not adjudicated**: in any arm, fewer than 7 of the 9 defects have at least 4 of 5 runs in
  agreement (under option A2: all 3 runs in agreement, as in July); or an abort trigger ended
  the collection early.
- Beside the primary reading: if `calor` − `csharp` is below 3, the report says "the July hit did
  not replicate on the post-rewrite language and this model". If `calor` catches fewer than 9, a
  regression issue is filed before #1805 decides.
- **Expected outcome, stated in advance as an inference**, updated from #1816's wording with the
  #1813 fixtures:
  - `csharp-equipped` blocks all six effect defects at build (`CSE003`) and trips a run-time
    guard on all three contract defects in the smoke suite.
  - Both specified arms are therefore expected near 9 of 9, and *d* near 0.
  - The threshold is close to decided by the fixtures, so the split comes first in every
    publication.

**Consequence of each outcome.**

**L, language effect.**
Rows kept: every row of #1662, #1861 and #1872, as planned.
What changes in the #1698 hypothesis: nothing in its wording. Its starting record gains "the
lead held against C# with executable specifications, at fixture scale, non-independent". 0.37
tests whether it holds on tasks the maintainer did not write.

**S, specifications were present.**
Rows kept: every row of #1662, and the 0.35 exit report counts only Proven obligations as a
difference from equipped C#. Every row of #1861 except #1866, which is held, not closed, until a
later dated line in the spend record lifts the hold: a lifted guard that is not Proven is a
run-time check, which under this reading equipped C# matches. #1872 is unchanged: its gate is
the #1605 base rate and this run measures none of its defect classes.
What changes in the #1698 hypothesis: it narrows. A higher catch rate on defects that an
assertion can state is no longer expected. Three things remain to test against equipped C#:
- (a) properties C# tooling could not state in this run, by class;
- (b) how early a defect surfaces, at build or at run time;
- (c) what the specifications cost to write and keep.

The targets of #1708 and the sizing (#1786) are refreshed for the smaller expected difference
before #1867 is decided.

**N, not adjudicated.**
Rows kept: every row, as planned.
What changes in the #1698 hypothesis: nothing. Its entry criterion 3 records "replication not
adjudicated" with the reason. A second collection needs a new decision line.

**D, declined.**
Rows kept: every row, as planned.
What changes in the #1698 hypothesis: nothing. Its entry criterion 3 records "no equipped-C#
reading exists at fixture scale". #1810 is closed as not planned, and the 0.32 exit criterion is
met by the "Declined" line in the spend record.

**Limits, stated by every publication.**
- **Fixture scale:** nine small modules.
- **Detection, not incidence:** the maintainer seeded the defects.
- **Non-independent:** one maintainer and the same agents wrote all three conditions and the
  #1813 fairness review.
- **Ceiling:** the Calor arm was at 9 of 9 in July, so this run can show the lead holding or
  shrinking, not growing.
- **Contract pairs:** the defect surfaces by construction wherever a check exists, so the run
  measures what the agent does next.

**Part B — the #1645 re-run.**

| Field | Registered value |
|---|---|
| Regressed pairs | The three with the largest per-pair regression #1605 filed on #1645 (2026-12-06 handoff, A-1.13.7 epoch `eval-030-stage1-c6`): `N1-003-csv-row` (B/A iterations 1.636 [1.250, 2.100]), `W3-003-kv-journal` (1.600 [1.300, 2.000]), `W2-003-window-stats` (1.300 [1.100, 1.500]). `W1-002-usage-billing` (B/B′ cost 1.051) is fourth and is not re-run. |
| #1789 pairs | The two modify-a-converted-module pairs #1789 merges. Part B cannot start before they merge, and their ids are appended to the spend record before the first paid run of Part B. |
| Arms | Regressed pairs: `calor` at the pinned commit; `csharp`; and arm `A`, the pinned pre-0.30 compiler A-1.13 registered (`v0.29.0`, `d82f3ae95175ecd09581c6922701706be72b0ca9`, with its release primer and original starters). #1789 pairs: `calor` and `csharp`. |
| Runs | 10 per arm per pair on the regressed pairs (90 runs). 15 per arm per pair on the #1789 pairs (60 runs; 30 Calor-arm runs, the floor A-1.13 item 8 registers). Interleaved: **150 runs**. |
| Model, commit | As Part A. Part B is a separate epoch. |
| Measures | Per pair: iterations-to-green and cost per run as ratios to this epoch's `csharp` arm (A-1.13 item 5 procedure). The A-1.13 item 7 regression rule (`calor` / `A`, per pair and pooled), applied inside this epoch. The A-1.13 item 6 close rule on the two penalised pairs, both in the set (`calor` / `csharp`; margins 1.3 iterations, 1.5 cost), reported as Closed, Open or Not resolved. For the #1789 pairs: the ratios to C# with no threshold, and the A-1.13 item 8 base-rate rule applied unchanged to this epoch's Calor arm for null, missing case and resource leak. Intervals: 90% percentile bootstrap, 10,000 resamples within each pair and arm, seed recorded at report time. |

**Readings per regressed pair.**
- **Recovered:** the item-7 regression rule no longer fires against this epoch's arm `A`. The #1645
  triage row closes as fixed and confirmed.
- **Not recovered:** the rule fires. The row closes as not recovered, with the numbers. The 0.32
  release notes list the construct as a known regression, and a follow-up issue is filed and
  named to #1805 as a candidate exception.
- **Too few valid runs to decide:** after retries, an arm of the pair has fewer than 8 valid runs
  of 10. The row reads "fixed, not confirmed".
- For the #1789 pairs, each of null, missing case and resource leak reads above threshold, below
  threshold, held or not measurable. #1869, #1871 and #1842 read that line.

No figure from this epoch is compared with a #1605 figure.

**Rules for both parts.**

**Harness and isolation prerequisites, met before the zero-cost pass:**
- **#1985.** Seatbelt arm isolation (#1762) denies the shell's here-document temp file. As a
  result `cat > F.calr <<'EOF'` leaves an empty file, which the Calor build then compiles. This
  charged 31 Calor iterations in #1605 Stage 1; an empty `.cs` compiles, so the C# arms did not
  pay. #1985 is closed: here-documents work inside the sandbox, or an empty-source build is
  excluded from the iteration count and flagged. The zero-cost pass includes a check that a
  here-document write inside an isolated arm produces a non-empty file.
- **Part B arm definitions.** Part B's arms are committed as arm definitions and pass the null
  epoch: arm `A` binds `armRepoRoot`, `calorDll` and `exemplar` to the v0.29.0 checkout with no
  `syntax`; the 0.30 arms take `syntax` 0.30. Part B's readings are computed from the driver's
  epoch layout by the #1605 procedure (`epochs/eval-030-stage1-c6/extract-metrics.py` and
  `compare.py`, adapted only to read that layout).
- **Billing route.** If the spend record selects the subscription route of A-1.13, the driver
  passes the OAuth token file and the per-run billing check of `run-epoch.sh
  --stage1-cost-guards`. `run-arms-epoch.py` does not pass them at `d8a06f742`.

**Zero-cost pass first, on the pinned commit:**
- `run-arms-epoch.py --null-agent` is green for every arm and pair of the part, with `--verify
  calor` for Part A. The driver's canary-first step covers the arm canary and the verify canary.
- For Part A, `check-probe-pair.sh --syntax 0.30 --arm csharp-equipped` exits 0 on the nine
  pairs.
- `catch-channels.py` runs on the Part A null epoch. Expected cells, given that a null run builds
  the starter once and never runs smoke:
  - `calor`: `build-block` on the six effect pairs and `build-proof` on the three contract pairs;
  - `csharp-equipped`: `build-block` on the six effect pairs and `caught-unattributed` on the
    three contract pairs;
  - `csharp`: `caught-unattributed` on all nine.

A collection does not start on any failure here.

**Pilot** (the "Working a milestone" rule). Before the registered epoch, an unregistered live
batch runs through the real agent path: for Part A, one run per arm on `W5A-001`, `W5B-001` and
`W5C-001` (9 runs); for Part B, one run per arm on one regressed pair (3 runs). The batch is
inspected for sandbox, network, transcript and validity defects only. Its results are not read
and not counted, and its cost counts against the part's ceiling.

**Shakedown.** The first interleaved round of the registered epoch is inspected for validity
fields only: invalid, smoke modified, canary, project hash and transcript present. Catches are
not inspected. A harness defect voids the round; the collection restarts under a new epoch id,
and the voided round still counts against the ceiling.

**Abort triggers.** Each ends the collection, and whatever exists is reported as incomplete:
- the ceiling is reached;
- one run costs more than the per-run limit;
- a transcript reports a model other than the pin;
- two consecutive slots in one arm stay invalid after retries;
- an arm canary fails;
- an isolation violation under #1762.

Two notes on the list:
- **The driver enforces** the ceiling and the per-run limit, through `run-arms-epoch.py
  --spend-ceiling` and `--run-cost-limit`. Both count voided attempts. **The operator checks** the
  other triggers after each interleaved round, and the spend record names who checks.
- **An isolation violation** means a Seatbelt denial or an outside read that the sandbox
  recorded. A transcript-heuristic `outside-read` with zero sandbox denials is flagged for
  review, not an abort. The #1605 attempts `-c2` to `-c5` were four such false positives.

**Retries and restarts.** An invalid slot is retried at most twice. The driver does not resume
an epoch. A restart after a stop is a new epoch id under the same ceiling, and only a decision
line can allow it.

**Projections and limits.** The spend record recomputes the projections and the per-run limits
from #1605's realised per-run costs on 0.30, as #1816 requires, and states the command it used.
If an upper projection exceeds its ceiling, runs are cut. If that takes the #1789 pairs below 30
Calor-arm runs, their base-rate reading is registered as not measurable.

**A-1.13.7 — sixth continuation of the A-1.13.1 Stage 1 activation at a new evaluation commit (2026-12-06).**
Additive continuation entry for #1770/#1605. It is not a result and adds no A.2 row; every
prior entry, row and table header, including A-1.13, A-1.13.1, A-1.13.2, A-1.13.3, A-1.13.4,
A-1.13.5 and A-1.13.6, stays byte-identical. It records the prerequisites of the
maintainer-delegated
[2026-12-06 continuation decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7461551725):
a preserved stopped attempt, a reviewed and merged fix for the transcript false positive, a
fresh complete 20-cell null preflight, a no-model DNS-only check that `api.anthropic.com`
resolves inside a generated arm profile, and this new append-only entry with the new
execution pins and live epoch `eval-030-stage1-c6`. Continuation is not a measurement: no
counted live trial has run.

**Registration.** `bench/phase0-agent-native/registrations/eval-0.30.json` now has whole-file
SHA-256 **`b2ed0dad97585f0ec4146bdf866ba1cac2e0a190742d63b1c59692a78a5c30e4`**
(UTF-8 bytes including the final newline). It replaces
`f773aa13194b0d88b87d0807f2e40b8dfa1c0cde7fe715a572a7d9285f47158d` from A-1.13.6. It names
this entry as governing, adds `decision.continuedSixthBy` (leaving `decision.continuedBy`,
`decision.continuedAgainBy`, `decision.continuedThirdBy`, `decision.continuedFourthBy` and
`decision.continuedFifthBy` unchanged), moves `executionPins.evaluationCommit` and the
null-preflight location, while the evaluation `calor.dll` hash and the B′ and B null-preflight
compiler hashes stay unchanged, records the item-9 control rerun at the new evaluation commit
in `rubricStatus` and `controls.purpose`, renames the live and report epoch to
`eval-030-stage1-c6`, and forbids any other live epoch or any retry or counting of the six
stopped attempts. `inForce`, `thresholdsInForce`, the activation flags, design, arms, pairs,
counts, thresholds, item 5 to 11 rules, the item-9 rubric and contract, the subscription policy
and the cost controls are unchanged. This entry governs if the copy differs.

**Stopped attempt.** The A-1.13.6 live epoch `eval-030-stage1-c5` at `2feb7efd6` launched at
2026-12-06T16:52:35Z and exited at 16:54:41Z after 2 of 200 slots. The first slot (arm A on
`N1-003-csv-row`, run 1) was valid and successful. Slot B′ / `N1-003-csv-row` / run 1 (client
result `success`, 7 turns) was marked invalid with `outside-read`. The cost guard then stopped
the study with `invalid-attempt-costs-not-complete` and exit code 4. The client reported
API-price-equivalent costs totalling $0.4447904 for the 2 sessions; these are
subscription-quota estimates, not charges. The epoch has 1 valid trial, which is not counted,
and no harness retry. It is preserved outside the repository (393 archive entries, archive
SHA-256 `ee90848e237ab9534f6e22246e2ffcc50ddddbbab5547dc57a79ae67afdb679a`, not committed) and
is not evidence. The invalid mark was a harness false positive in the supplementary transcript
check, not an agent read. In one Bash call (`toolu_01AB3pYtbKx9dNaJMuYL6faZ`), from
`$WORKSPACE/src`, the agent ran `dotnet build 2>&1 | grep -E "error|warn|Build succeeded" | head -20; ls ../.shim; cat ../.shim/* 2>/dev/null | head -30`. There `../.shim` is the harness's own
`dotnet`/`calor` shim directory, inside the allowed workspace tree and already on the agent's
`PATH`. The check in `arm-isolation.py` split the command with `shlex.split`, which kept the
`;` attached, giving the word `../.shim;`. A word containing an operator was neither judged as
a relative path nor removed from the text that the fallback absolute-path scan reads, so the
scan read `/.shim` out of it. `/.shim` does not exist, but the existence check matched the same
text inside the glob word `../.shim/*`, whose expansion it cannot know, so the verdict was
`exists` null, and under the #1945 rule a successful call with such a path invalidates the
trial. Seatbelt recorded 0 denied attempts for the slot. `eval-030-stage1-c6` replaces all six
stopped attempts: the continuation runs only the original 200 valid trials from slot 1 and is
not an additional epoch.

**Merged prerequisites** (ancestors of the new evaluation commit, in addition to every
A-1.13.1 to A-1.13.6 prerequisite and the A-1.13.6 activation #1953
`ba0f03cfc4ed43e3b29218f76d3f55a13fa26fec`):

| Prerequisite | Merge commit |
|---|---|
| Transcript word splitting at shell operators | #1954 `7095be41044441560321bc067e0d0e5cd7923299` |

#1954 changes only how `path_spellings` in `arm-isolation.py` forms shell words. Words now come
from a punctuation-aware POSIX lexer (`shlex.shlex` with `punctuation_chars=True`,
`whitespace_split=True` and no comment characters), so an unquoted `;`, `&`, `|`, `<`, `>`, `(`
or `)` ends a word even when no space separates them; a quoted operator stays in its word. A
relative path glued to an operator is therefore judged against the working directory as
written. Whole words are removed from the text that the fallback absolute-path scan reads when
whitespace, a quote or one of those operators bounds them on both sides; removal replaces them
with a space and cannot create a new scan start. The candidate filter, the absolute-path scan,
the Seatbelt profile, the allowed reads, the canary, the `exists` recording and the
`run-pair.sh` invalidation rule are unchanged; the transcript check stays a tripwire, not the
boundary. When the lexer cannot split a command (for example an unpaired quote), the command
keeps its unquoted words as before, so a relative `../name` there can still read as `/name`:
that can stop an epoch but cannot admit a read, and the README records it. Its test covers the
c5 call and real outside reads with glued operators, and reverting either half of the change
fails it. An AI review compared the old and new checks on about 50 adversarial commands and
found no lost outside read. Replaying the old and new checks without model calls over 226
dry-run, null-preflight and Stage 1 transcripts (1,565 tool calls) keeps 1,117 of the 1,122
recorded attempts with identical paths and verdicts, adds none and removes 5, all `exists` null:
the c5 `/.shim`, two `/CSHARP` fragments of here-document text, `/obj/*` from a quoted
`find -not -path` pattern and a coincidental fragment of a variable-built path. Over the 172
runs with recorded live contexts, invalid runs go from 1 to 0: only the c5 slot changes.

Between `2feb7efd6` and `7095be410` no compiler source changed, and the only other changes are records and the fix. #1952 recorded the first scheduled green successor sweep in `docs/plans/0.31-toolchain-and-sweep-record.md`. #1953 committed the A-1.13.6 activation records: the registration, the README, the spend record, this annex, the `eval-030-stage1-c5-null/` preflight and the regenerated `ppe1-turn-attribution.json`. #1954 changed `arm-isolation.py`, its test and the README. No reporter, observer, primer or registered pair file changed.

**Execution pins** (the JSON's `executionPins`). Evaluation commit
`7095be41044441560321bc067e0d0e5cd7923299`; its Release `calor.dll` SHA-256 is unchanged at `47f2c8d093bd039ef49aca18d8d98e5e2e97a5a5d039334b1863818b294db39e`,
because no compiler source changed. Unchanged from A-1.13.1 to A-1.13.6: arm A `v0.29.0` at
`d82f3ae95175ecd09581c6922701706be72b0ca9` with `calor.dll`
`4ad35bd1ba0bbd45e1fe554b7d5c7de058d53f19679a933d03dcb667258c70a6`; agent client
`2.1.326 (Claude Code)`; model `claude-opus-5-5`; .NET SDK `10.0.404`; primers
`3fc0f52017c6f8c9391fb9cd42e1544b62ccedabf5f7caef6143b95cac15d759` (A),
`3676802f38b9972e493d381e36fe146fbf54504c82c5a1652974083d8bc0de48` (B′) and
`e24d1fef627937dab5343cfc21b9ab65d157868fb38c317c8d09d0db92474d7e` (B); `eval_habit.py`
`50826306efe063880b10a6e9144fe34c08a4e78c70c1ea3d19db2a78a59185f7`, `eval-report.py`
`b4bb533e3f70ec837779453604e0d098a37a87e505245da646878d2c59f9503b`, `eval_reference.py`
`d44e50a71a1672b576b085421317851d2ac110df77ee8aa03d1c7139f69c11d2` and
`observer-diagnostics.py` `4acf98c49dcdf1fb54f6ca737cee4353270b2b9c698f7dc1e56a2f4860fbc23e`.
The live command runs from a clean checkout of the new evaluation commit in the README's
Stage-1 SDK environment, as A-1.13.1 describes, with default Seatbelt isolation and raw edits:
`CLAUDE_MODEL=claude-opus-5-5 bench/phase0-agent-native/run-epoch.sh --epoch
eval-030-stage1-c6 --arm-list <A, B-prime, B, csharp> --runs 10 --stage1-cost-guards --pairs
"N1-003 W3-003 W1-002 W2-003 W2-004" --oauth-token-file <0600 file>`. The report command is
`python3 bench/phase0-agent-native/eval-report.py
bench/phase0-agent-native/epochs/eval-030-stage1-c6 --thresholds
bench/phase0-agent-native/registrations/eval-0.30.json --habit-compiler <evaluation
calor.dll>`, with the pinned dll.

**Null preflight.** `bench/phase0-agent-native/epochs/eval-030-stage1-c6-null/` holds
`pins.json` (SHA-256 `19e4218e75300562ce51f77545605c14b7d78887f90ac5143e8d8ddce69236f7`) and
`rollup.json` (`e3e20246a82f4479bd299f35ff1b0963ed4277e1161891ba74bd94e60d97475e`, byte-identical
to the A-1.13.1 to A-1.13.6 rollups). The epoch started 2026-12-06T17:57:22Z at the
new evaluation commit with `--null-agent` and `CLAUDE_MODEL=claude-opus-5-5`; `pins.json`
records `compilerCommit` `7095be410…`, `modelPin` `claude-opus-5-5`, `agentVersion`
`2.1.326 (Claude Code)` and `sdkVersion` `10.0.404`. All 20 cells (4 arms × 5 pairs) had
`taskSuccess: true`, Seatbelt mode, `sdkVersion` `10.0.404`, passing executed canaries (9
checks each, including `name-resolution` and `sdk-selection`), no outside attempts, no
path-scrub hits, `deniedAttempts` 0 and no invalid reason. The 3,047 Seatbelt denial records (152 per cell, except 154 in arm A's and arm B′'s W2-004 cells and arm B's W1-002 cell, and 153 in arm B′'s W3-003 cell; none on the `/etc`, `/tmp` or `/var` root links) come from the canary's deliberate forbidden-read probes and operating-system reads by harness tools, not from agent attempts. Every cell records a pair of `dotnet` `file-read-metadata` reads of `/Library/Keychains`, and the three 154-record cells record that pair twice. Arm B′'s W3-003 cell records one extra `dotnet` `file-read-metadata` read of `/private/var/db/timezone/zoneinfo`. Every arm has success
rate 1, mean escaped 0 and censored fraction 0. Recorded `compilerHash`: A unchanged at
`008fe738eef2e81a8b797c3583e981ccf3887c181380d3837107a0b4d901e75d`; B′ and B unchanged at
`1e0779bba5c41ec6521e1300f54ee3e4d9a47dc13ff7338d553c05b42dc85afc`. Staged products record commit `d82f3ae95` for A and `7095be410` for the others.
The sanitized `pins.json` equals the A-1.13.6 one except `compilerCommit` and `startedAt`. The earlier directories `epochs/eval-030-stage1-null/`,
`epochs/eval-030-stage1-c1-null/`, `epochs/eval-030-stage1-c2-null/`,
`epochs/eval-030-stage1-c3-null/`, `epochs/eval-030-stage1-c4-null/` and
`epochs/eval-030-stage1-c5-null/` stay unchanged.
Before the live launch, a DNS-only check with no model call, client admission or HTTP request ran at `7095be410`. Inside a Seatbelt profile generated by `arm-isolation.py prepare`, a `getaddrinfo` probe resolved `localhost` to `127.0.0.1`/`::1` and `api.anthropic.com` to `160.79.104.10`/`2607:6bc0::10`. This meets conditions 2 and 3 of the continuation decision. The preflight differs
from the live command only as A-1.13.1 describes. It is a harness check, not evidence of agent
performance.

**Disclosures.** (1) The maintainer delegated the remaining 0.31 decisions and approvals to
the AI agent; the review of this entry is by separate AI review agents, and no human review is
claimed. (2) The Max subscription and paid-usage-credits OFF remain maintainer attestations
recorded per run, not machine-verified billing facts. (3) `run-epoch.sh` still records but does
not enforce the agent client version; a different recorded `agentVersion` invalidates the
epoch. (4) The evaluation compiler is unchanged from A-1.13.6: no compiler source changed, and
the Release `calor.dll` hash is the same, so the item-9 control reruns that A-1.13.4, A-1.13.5
and A-1.13.6 recorded apply to the pinned dll. Both sets were also rerun at `7095be410`: `scripts/check_eval_habit_controls.py` reported PASS, 26 controls, and `test_eval_habit.py` ran 55 tests OK with none skipped. The registration's item-9
`rubricStatus` and `controls.purpose` record this rerun. (5) This entry's commit changes
documentation, the registration, the new preflight records and the regenerated
`ppe1-turn-attribution.json` (which lists the new directory as skipped; its analyzed epochs are
unchanged) only. No harness, reporter or compiler code changes, so the evaluation commit stays
`7095be410`. A later change to the registration needs a new dated entry. (6) The continuation keeps
every A-1.13 cost stop and pause, and the decision's limits: no API billing, usage credits,
Stage 2, fallback, extra model call or additional epoch. The stopped `eval-030-stage1-c5`
attempt's 1 valid trial and 2 model sessions are disclosed here and are not counted toward
the 200, nor are the 1 valid trial of `eval-030-stage1-c2`, the 7 of `eval-030-stage1-c3` and
the 57 of `eval-030-stage1-c4`.

**A-1.13.6 — fifth continuation of the A-1.13.1 Stage 1 activation at a new evaluation commit (2026-12-06).**
Additive continuation entry for #1770/#1605. It is not a result and adds no A.2 row; every
prior entry, row and table header, including A-1.13, A-1.13.1, A-1.13.2, A-1.13.3, A-1.13.4
and A-1.13.5, stays byte-identical. It records the prerequisites of the maintainer-delegated
[2026-12-06 continuation decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7460210980):
a preserved stopped attempt, a reviewed and merged fix for the transcript false positive, a
fresh complete 20-cell null preflight, a no-model DNS-only check that `api.anthropic.com`
resolves inside a generated arm profile, and this new append-only entry with the new
execution pins and live epoch `eval-030-stage1-c5`. Continuation is not a measurement: no
counted live trial has run.

**Registration.** `bench/phase0-agent-native/registrations/eval-0.30.json` now has whole-file
SHA-256 **`f773aa13194b0d88b87d0807f2e40b8dfa1c0cde7fe715a572a7d9285f47158d`**
(UTF-8 bytes including the final newline). It replaces
`da6c23173f8ef4464d4a4f37c7e752a1c15d9157325e379648ef33e23ee4c349` from A-1.13.5. It names
this entry as governing, adds `decision.continuedFifthBy` (leaving `decision.continuedBy`,
`decision.continuedAgainBy`, `decision.continuedThirdBy` and `decision.continuedFourthBy`
unchanged), moves `executionPins.evaluationCommit` and the null-preflight location, while the
evaluation `calor.dll` hash and the B′ and B null-preflight compiler hashes stay unchanged,
records the item-9 control rerun at the new evaluation commit in `rubricStatus` and
`controls.purpose`, renames the live and report epoch to `eval-030-stage1-c5`, and forbids any
other live epoch or any retry or counting of the five stopped attempts. `inForce`,
`thresholdsInForce`, the activation flags, design, arms, pairs, counts, thresholds, item 5 to
11 rules, the item-9 rubric and contract, the subscription policy and the cost controls are
unchanged. This entry governs if the copy differs.

**Stopped attempt.** The A-1.13.5 live epoch `eval-030-stage1-c4` at `8c3900137` launched at
2026-12-06T13:18:25Z and exited at 14:23:39Z after 58 of 200 slots. The first 57 slots (runs 1
and 2 of all 20 cells, then run 3 of every arm on `N1-003-csv-row`, `W1-002-usage-billing`,
`W2-003-window-stats` and `W2-004-interval-clip`, and of arm A on `W3-003-kv-journal`) were
valid and successful. Slot B′ / `W3-003-kv-journal` / run 3 (client result `success`, 7 turns)
was marked invalid with `outside-read`. The cost guard then stopped the study with
`invalid-attempt-costs-not-complete` and exit code 4. The client reported API-price-equivalent
costs totalling $11.6376508 for the 58 sessions; these are subscription-quota estimates, not
charges. The epoch has 57 valid trials, which are not counted, and no harness retry. It is
preserved outside the repository (11,008 archive entries, archive SHA-256
`94f895858c150553a104f56bd75b4e610b6e87f29a5dc7ba83aec3bfd833fbaf`, not committed) and is not
evidence. The invalid mark was a harness false positive in the supplementary transcript check,
not an agent read. In one Bash call (`toolu_01VNDAGEKSFdr5fMwLJZFs83`) the agent ran
`find . -name "*.g.cs" -o -name "KvJournal*.cs" | grep -v "/ref/" | head; f=$(find . -name "*.cs" -path "*obj*" | xargs grep -l "CountKeys" | head -1); cat "$f"`. There `/ref/` is a `grep -v` pattern, not a path the command reads, and `/ref` does
not exist. The check in `arm-isolation.py` treated any shell expansion anywhere in a command as
making every literal in it unknowable, so the later `$(…)` and `"$f"` gave `/ref` the verdict
`exists` null, and under the #1945 rule a successful call with such a path invalidates the
trial. Seatbelt recorded 0 denied attempts for the slot. `eval-030-stage1-c5` replaces all five
stopped attempts: the continuation runs only the original 200 valid trials from slot 1 and is
not an additional epoch.

**Merged prerequisites** (ancestors of the new evaluation commit, in addition to every
A-1.13.1 to A-1.13.5 prerequisite and the A-1.13.5 activation #1950
`886a1bbf5e47c63096d3445e8a7226d9d291d66d`):

| Prerequisite | Merge commit |
|---|---|
| Transcript expansion tracing | #1951 `2feb7efd6a176b7a0b35b7168a00b1d4255145c3` |

#1951 changes only which literals the transcript check in `arm-isolation.py` can judge when a
command contains shell expansions. It traces expansions instead of making every literal in the
command unknowable. Expansions are traceable when they are `$(…)` or backquote substitutions,
or plain uses of variables that an assignment word in the same command sets. When every
expansion is traceable and none can name the program that runs, a literal outside expansion
text is judged as written. Literals inside or touching an expansion, assignment words,
here-document bodies and comments stay unknowable. Every literal in the command stays
unknowable when it has untraced syntax (for example `$((`, special or positional parameters,
`read`, `printf -v`, `for`, `case` or a function definition), when an expansion could name the
program (including after `env`, `time`, `xargs` or `find -exec`), or when the command could
feed a substitution through its standard input (a pipe into it, a `<` redirection, a
here-string, a here-document or `>(…)`). AI reviews of #1951 found the standard-input case,
`time -p`, a pipe continued on the next line and a closing word inside a piped subshell; all
four are fixed and tested. The Seatbelt profile, the allowed reads, the canary, the `exists`
recording and the `run-pair.sh` invalidation rule are unchanged; the transcript check stays a
tripwire, not the boundary. Its test covers the c4 call and the review rounds' cases. Replaying
the old and new checks without model calls over 204 dry-run, null-preflight and Stage 1
transcripts (1,551 Bash calls, 1,121 recorded attempts) changes 43 attempts from `exists` null
to false and no other verdict. All 43 are plain arguments, such as `grep -v` or `sed` patterns
and paths given to `cd`, `ls`, `grep`, `-i` or `-o`. Over the 150 runs with recorded live
contexts, invalid runs go from 1 to 0: only the c4 slot changes. The README lists the forms
that remain outside transcript inference.

Between `8c3900137` and `2feb7efd6` no compiler source changed, and the only other changes are records and the fix. #1950 committed the A-1.13.5 activation records: the registration, the README, the spend record, this annex, the `eval-030-stage1-c4-null/` preflight and the regenerated `ppe1-turn-attribution.json`. #1951 changed `arm-isolation.py`, its test and the README. No reporter, observer, primer or registered pair file changed.

**Execution pins** (the JSON's `executionPins`). Evaluation commit
`2feb7efd6a176b7a0b35b7168a00b1d4255145c3`; its Release `calor.dll` SHA-256 is unchanged at `47f2c8d093bd039ef49aca18d8d98e5e2e97a5a5d039334b1863818b294db39e`,
because no compiler source changed. Unchanged from A-1.13.1 to A-1.13.5: arm A `v0.29.0` at
`d82f3ae95175ecd09581c6922701706be72b0ca9` with `calor.dll`
`4ad35bd1ba0bbd45e1fe554b7d5c7de058d53f19679a933d03dcb667258c70a6`; agent client
`2.1.326 (Claude Code)`; model `claude-opus-5-5`; .NET SDK `10.0.404`; primers
`3fc0f52017c6f8c9391fb9cd42e1544b62ccedabf5f7caef6143b95cac15d759` (A),
`3676802f38b9972e493d381e36fe146fbf54504c82c5a1652974083d8bc0de48` (B′) and
`e24d1fef627937dab5343cfc21b9ab65d157868fb38c317c8d09d0db92474d7e` (B); `eval_habit.py`
`50826306efe063880b10a6e9144fe34c08a4e78c70c1ea3d19db2a78a59185f7`, `eval-report.py`
`b4bb533e3f70ec837779453604e0d098a37a87e505245da646878d2c59f9503b`, `eval_reference.py`
`d44e50a71a1672b576b085421317851d2ac110df77ee8aa03d1c7139f69c11d2` and
`observer-diagnostics.py` `4acf98c49dcdf1fb54f6ca737cee4353270b2b9c698f7dc1e56a2f4860fbc23e`.
The live command runs from a clean checkout of the new evaluation commit in the README's
Stage-1 SDK environment, as A-1.13.1 describes, with default Seatbelt isolation and raw edits:
`CLAUDE_MODEL=claude-opus-5-5 bench/phase0-agent-native/run-epoch.sh --epoch
eval-030-stage1-c5 --arm-list <A, B-prime, B, csharp> --runs 10 --stage1-cost-guards --pairs
"N1-003 W3-003 W1-002 W2-003 W2-004" --oauth-token-file <0600 file>`. The report command is
`python3 bench/phase0-agent-native/eval-report.py
bench/phase0-agent-native/epochs/eval-030-stage1-c5 --thresholds
bench/phase0-agent-native/registrations/eval-0.30.json --habit-compiler <evaluation
calor.dll>`, with the pinned dll.

**Null preflight.** `bench/phase0-agent-native/epochs/eval-030-stage1-c5-null/` holds
`pins.json` (SHA-256 `9df2850e07da4b7e6c02a7dadcd4475cb20d735c662540cbc1b4abdf65d244e4`) and
`rollup.json` (`e3e20246a82f4479bd299f35ff1b0963ed4277e1161891ba74bd94e60d97475e`, byte-identical
to the A-1.13.1 to A-1.13.5 rollups). The epoch started 2026-12-06T16:06:17Z at the
new evaluation commit with `--null-agent` and `CLAUDE_MODEL=claude-opus-5-5`; `pins.json`
records `compilerCommit` `2feb7efd6…`, `modelPin` `claude-opus-5-5`, `agentVersion`
`2.1.326 (Claude Code)` and `sdkVersion` `10.0.404`. All 20 cells (4 arms × 5 pairs) had
`taskSuccess: true`, Seatbelt mode, `sdkVersion` `10.0.404`, passing executed canaries (9
checks each, including `name-resolution` and `sdk-selection`), no outside attempts, no
path-scrub hits, `deniedAttempts` 0 and no invalid reason. The 3,042 Seatbelt denial records (152 per cell except 154 in arm A's W3-003 cell, none on the `/etc`, `/tmp` or `/var` root links) come from the canary's deliberate forbidden-read probes and operating-system reads by harness tools, not from agent attempts. Every cell records two `dotnet` `file-read-metadata` reads of `/Library/Keychains`; arm A's W3-003 cell records that pair twice, which accounts for its two extra records. Every arm has success
rate 1, mean escaped 0 and censored fraction 0. Recorded `compilerHash`: A unchanged at
`008fe738eef2e81a8b797c3583e981ccf3887c181380d3837107a0b4d901e75d`; B′ and B unchanged at
`1e0779bba5c41ec6521e1300f54ee3e4d9a47dc13ff7338d553c05b42dc85afc`. Staged products record commit `d82f3ae95` for A and `2feb7efd6` for the others.
The sanitized `pins.json` equals the A-1.13.5 one except `compilerCommit` and `startedAt`. The earlier directories `epochs/eval-030-stage1-null/`,
`epochs/eval-030-stage1-c1-null/`, `epochs/eval-030-stage1-c2-null/`,
`epochs/eval-030-stage1-c3-null/` and `epochs/eval-030-stage1-c4-null/` stay unchanged.
Before the live launch, a DNS-only check with no model call, client admission or HTTP request ran at `2feb7efd6`. Inside a Seatbelt profile generated by `arm-isolation.py prepare`, a `getaddrinfo` probe resolved `localhost` to `127.0.0.1`/`::1` and `api.anthropic.com` to `160.79.104.10`/`2607:6bc0::10`. This meets conditions 2 and 3 of the continuation decision. The preflight differs
from the live command only as A-1.13.1 describes. It is a harness check, not evidence of agent
performance.

**Disclosures.** (1) The maintainer delegated the remaining 0.31 decisions and approvals to
the AI agent; the review of this entry is by separate AI review agents, and no human review is
claimed. (2) The Max subscription and paid-usage-credits OFF remain maintainer attestations
recorded per run, not machine-verified billing facts. (3) `run-epoch.sh` still records but does
not enforce the agent client version; a different recorded `agentVersion` invalidates the
epoch. (4) The evaluation compiler is unchanged from A-1.13.5: no compiler source changed, and
the Release `calor.dll` hash is the same, so the item-9 control reruns that A-1.13.4 and
A-1.13.5 recorded apply to the pinned dll. Both sets were also rerun at `2feb7efd6`: `scripts/check_eval_habit_controls.py` reported PASS, 26 controls, and `test_eval_habit.py` ran 55 tests OK with none skipped. The registration's item-9
`rubricStatus` and `controls.purpose` record this rerun. (5) This entry's commit changes
documentation, the registration, the new preflight records and the regenerated
`ppe1-turn-attribution.json` (which lists the new directory as skipped; its analyzed epochs are
unchanged) only. No harness, reporter or compiler code changes, so the evaluation commit stays
`2feb7efd6`. A later change to the registration needs a new dated entry. (6) The continuation keeps
every A-1.13 cost stop and pause, and the decision's limits: no API billing, usage credits,
Stage 2, fallback, extra model call or additional epoch. The stopped `eval-030-stage1-c4`
attempt's 57 valid trials and 58 model sessions are disclosed here and are not counted toward
the 200, nor are the 1 valid trial of `eval-030-stage1-c2` and the 7 of `eval-030-stage1-c3`.

**A-1.13.5 — fourth continuation of the A-1.13.1 Stage 1 activation at a new evaluation commit (2026-12-06).**
Additive continuation entry for #1770/#1605. It is not a result and adds no A.2 row; every
prior entry, row and table header, including A-1.13, A-1.13.1, A-1.13.2, A-1.13.3 and
A-1.13.4, stays byte-identical. It records the prerequisites of the maintainer-delegated
[2026-12-06 continuation decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7456775231):
a preserved stopped attempt, a reviewed and merged fix for the transcript false positive, a
fresh complete 20-cell null preflight, a no-model DNS-only check that `api.anthropic.com`
resolves inside a generated arm profile, and this new append-only entry with the new
execution pins and live epoch `eval-030-stage1-c4`. Continuation is not a measurement: no
counted live trial has run.

**Registration.** `bench/phase0-agent-native/registrations/eval-0.30.json` now has whole-file
SHA-256 **`da6c23173f8ef4464d4a4f37c7e752a1c15d9157325e379648ef33e23ee4c349`**
(UTF-8 bytes including the final newline). It replaces
`381014f96d9213163fd297b4c029e4086b06aa3f49a3937a3f043e442c564b8b` from A-1.13.4. It names
this entry as governing, adds `decision.continuedFourthBy` (leaving `decision.continuedBy`,
`decision.continuedAgainBy` and `decision.continuedThirdBy` unchanged), moves `executionPins.evaluationCommit` and the null-preflight location, while the evaluation `calor.dll` hash and the B′ and B null-preflight compiler hashes stay unchanged,
records the item-9 control rerun at the new evaluation commit in `rubricStatus` and
`controls.purpose`, renames the live and report epoch to `eval-030-stage1-c4`, and forbids any other live epoch or
any retry or counting of the four stopped attempts. `inForce`, `thresholdsInForce`, the
activation flags, design, arms, pairs, counts, thresholds, item 5 to 11 rules, the item-9
rubric and contract, the subscription policy and the cost controls are unchanged. This entry
governs if the copy differs.

**Stopped attempt.** The A-1.13.4 live epoch `eval-030-stage1-c3` at `723aa3515` launched at
2026-12-06T10:53:06Z and exited at 11:01:24Z after 8 of 200 slots. The first 7 slots (arms A,
B′, B and csharp on `N1-003-csv-row`, then A, B′ and B on `W1-002-usage-billing`, each run 1)
were valid and successful. Slot csharp / `W1-002-usage-billing` / run 1 (client result
`success`, 7 turns) was marked invalid with `outside-read`. The cost guard then stopped the
study with `invalid-attempt-costs-not-complete` and exit code 4. The client reported
API-price-equivalent costs totalling $1.6443244 for the 8 sessions; these are
subscription-quota estimates, not charges. The epoch has 7 valid trials, which are not
counted, and no harness retry. It is preserved outside the repository (1,527 archive entries,
archive SHA-256 `447d1ad03c817103bfb63e6b9a0e3d5a3cb97ec9d8a5be88221fb8cf4c0a1a47`, not
committed) and is not evidence. The invalid mark was a harness false positive in the
supplementary transcript check, not an agent read. In one Bash call
(`toolu_01PvEUPZVcujzQXrVtDVj1D1`) the agent wrote a C# file through a quoted here-document
whose XML documentation read `<paramref name="units"/>, never more than <paramref name="cap"/>`.
The quoted-literal scan in `arm-isolation.py` paired the closing quote of `"units"` with the
opening quote of `"cap"` and recorded `/>, never more than <paramref name=` as a path. Its
existence could not be known (`exists` null), and under the #1945 rule a successful call with
such a path invalidates the trial. The here-document write itself failed, and Seatbelt recorded
0 denied attempts for the slot. `eval-030-stage1-c4` replaces all four stopped attempts: the
continuation runs only the original 200 valid trials from slot 1 and is not an additional
epoch.

**Merged prerequisites** (ancestors of the new evaluation commit, in addition to every
A-1.13.1 to A-1.13.4 prerequisite and the A-1.13.4 activation #1947
`2fc2583aef94d8e83c9ad0fc3a23f7ae90d1df0b`):

| Prerequisite | Merge commit |
|---|---|
| Transcript quoted-literal pairing | #1949 `8c3900137f67a9aec1fac852aa433b5361fb187d` |

#1949 changes only which quoted literals the transcript check in `arm-isolation.py` names as
paths. A quoted literal is a candidate only where its quote marks pair. In shell text the
shell's own quoting decides, so text from a closing quote to the next opening quote is not a
literal. In here-document bodies and comments, where quote marks are data, a backslash escapes
the next mark, `"""` and `'''` delimit triple-quoted strings, and a pair counts only if reading
the line both left to right and right to left finds it; such a literal must also not touch a
letter, digit or underscore on either side and must not start with `/>`. The Seatbelt profile,
the allowed reads, the canary, the `exists` recording and the `run-pair.sh` invalidation rule
are unchanged; the transcript check stays a tripwire, not the boundary. Its test covers the c3
here-document and the review rounds' cases. Replaying the old and new checks without model
calls over all 827 Bash calls in 65 archived real-agent transcripts drops 10 cross-paired
literals and adds none; over the 11 runs with recorded live contexts, invalid runs go from 1 to
0, and the c3 slot has 0 invalidating attempts. The README documents the remaining known
false-positive form: two unmatched marks around literals that end and start with punctuation
outside XML can still pair.

Between `723aa3515` and `8c3900137` no compiler source changed, and the only other changes are records. #1947 committed the A-1.13.4 activation records: the registration, the README, the spend record, this annex, the `eval-030-stage1-c3-null/` preflight and the regenerated `ppe1-turn-attribution.json`. #1946 and #1948 froze the successor soundness sweep (`bench/Calor.Soundness.Sweep/README.md`, `docs/plans/0.31-toolchain-and-sweep-record.md`, `tests/TestData/SoundnessSweep/`, `SoundnessRegistrationTests.cs` and `eng/test-manifest.json`); the evaluation harness does not read these files. No reporter, observer, primer or registered pair file changed.

**Execution pins** (the JSON's `executionPins`). Evaluation commit
`8c3900137f67a9aec1fac852aa433b5361fb187d`; its Release `calor.dll` SHA-256 is unchanged at `47f2c8d093bd039ef49aca18d8d98e5e2e97a5a5d039334b1863818b294db39e`, because no compiler source changed. Unchanged from A-1.13.1 to A-1.13.4: arm A `v0.29.0` at
`d82f3ae95175ecd09581c6922701706be72b0ca9` with `calor.dll`
`4ad35bd1ba0bbd45e1fe554b7d5c7de058d53f19679a933d03dcb667258c70a6`; agent client
`2.1.326 (Claude Code)`; model `claude-opus-5-5`; .NET SDK `10.0.404`; primers
`3fc0f52017c6f8c9391fb9cd42e1544b62ccedabf5f7caef6143b95cac15d759` (A),
`3676802f38b9972e493d381e36fe146fbf54504c82c5a1652974083d8bc0de48` (B′) and
`e24d1fef627937dab5343cfc21b9ab65d157868fb38c317c8d09d0db92474d7e` (B); `eval_habit.py`
`50826306efe063880b10a6e9144fe34c08a4e78c70c1ea3d19db2a78a59185f7`, `eval-report.py`
`b4bb533e3f70ec837779453604e0d098a37a87e505245da646878d2c59f9503b`, `eval_reference.py`
`d44e50a71a1672b576b085421317851d2ac110df77ee8aa03d1c7139f69c11d2` and
`observer-diagnostics.py` `4acf98c49dcdf1fb54f6ca737cee4353270b2b9c698f7dc1e56a2f4860fbc23e`.
The live command runs from a clean checkout of the new evaluation commit in the README's
Stage-1 SDK environment, as A-1.13.1 describes, with default Seatbelt isolation and raw edits:
`CLAUDE_MODEL=claude-opus-5-5 bench/phase0-agent-native/run-epoch.sh --epoch
eval-030-stage1-c4 --arm-list <A, B-prime, B, csharp> --runs 10 --stage1-cost-guards --pairs
"N1-003 W3-003 W1-002 W2-003 W2-004" --oauth-token-file <0600 file>`. The report command is
`python3 bench/phase0-agent-native/eval-report.py
bench/phase0-agent-native/epochs/eval-030-stage1-c4 --thresholds
bench/phase0-agent-native/registrations/eval-0.30.json --habit-compiler <evaluation
calor.dll>`, with the pinned dll.

**Null preflight.** `bench/phase0-agent-native/epochs/eval-030-stage1-c4-null/` holds
`pins.json` (SHA-256 `0af12da9304449e6617c20987ce08ade6f47c2fcfe055520895008d98f9e0f6e`) and
`rollup.json` (`e3e20246a82f4479bd299f35ff1b0963ed4277e1161891ba74bd94e60d97475e`, byte-identical
to the A-1.13.1 to A-1.13.4 rollups). The epoch started 2026-12-06T12:29:14Z at the
new evaluation commit with `--null-agent` and `CLAUDE_MODEL=claude-opus-5-5`; `pins.json`
records `compilerCommit` `8c3900137…`, `modelPin` `claude-opus-5-5`, `agentVersion`
`2.1.326 (Claude Code)` and `sdkVersion` `10.0.404`. All 20 cells (4 arms × 5 pairs) had
`taskSuccess: true`, Seatbelt mode, `sdkVersion` `10.0.404`, passing executed canaries (9
checks each, including `name-resolution` and `sdk-selection`), no outside attempts, no
path-scrub hits, `deniedAttempts` 0 and no invalid reason. The 3,040 Seatbelt denial records (152 per cell, none on the `/etc`, `/tmp` or `/var` root links) come from the canary's deliberate forbidden-read probes and operating-system reads by harness tools, not from agent attempts. Every arm has success
rate 1, mean escaped 0 and censored fraction 0. Recorded `compilerHash`: A unchanged at
`008fe738eef2e81a8b797c3583e981ccf3887c181380d3837107a0b4d901e75d`; B′ and B unchanged at `1e0779bba5c41ec6521e1300f54ee3e4d9a47dc13ff7338d553c05b42dc85afc`. Staged
products record commit `d82f3ae95` for A and `8c3900137` for the others. The sanitized `pins.json` equals the A-1.13.4 one except `compilerCommit` and `startedAt`. The
earlier directories `epochs/eval-030-stage1-null/`, `epochs/eval-030-stage1-c1-null/`,
`epochs/eval-030-stage1-c2-null/` and `epochs/eval-030-stage1-c3-null/` stay unchanged.
Before the live launch, a pre-check with no model call confirmed client admission at `8c3900137` (`oauth_token_fd`, client `2.1.326 (Claude Code)`). Inside the Seatbelt profile that `arm-isolation.py prepare` generated for that admission, a DNS-only `getaddrinfo` probe (no connection or HTTP request) resolved `localhost` to `127.0.0.1`/`::1` and `api.anthropic.com` to `160.79.104.10`/`2607:6bc0::10`. This meets conditions 2 and 3 of the continuation decision. The preflight differs
from the live command only as A-1.13.1 describes. It is a harness check, not evidence of agent
performance.

**Disclosures.** (1) The maintainer delegated the remaining 0.31 decisions and approvals to
the AI agent; the review of this entry is by separate AI review agents, and no human review is
claimed. (2) The Max subscription and paid-usage-credits OFF remain maintainer attestations
recorded per run, not machine-verified billing facts. (3) `run-epoch.sh` still records but does
not enforce the agent client version; a different recorded `agentVersion` invalidates the
epoch. (4) The evaluation compiler is unchanged from A-1.13.4: no compiler source changed, and the Release `calor.dll` hash is the same, so the item-9 control reruns that A-1.13.4 recorded apply to the pinned dll. Both sets were also rerun at `8c3900137`: `scripts/check_eval_habit_controls.py` reported PASS, 26 controls, with the registered reference coverage reproduced, and `test_eval_habit.py` ran 55 tests OK with none skipped. The registration's item-9 `rubricStatus` and `controls.purpose` record this rerun. (5) This entry's commit changes documentation, the registration, the new preflight
records and the regenerated `ppe1-turn-attribution.json` (which lists the new directory as
skipped; its analyzed epochs are unchanged) only. No harness, reporter or compiler code
changes, so the evaluation commit stays `8c3900137`. A later change to the registration needs a new
dated entry. (6) The continuation keeps every A-1.13 cost stop and pause, and the decision's
limits: no API billing, usage credits, Stage 2, fallback, extra model call or additional epoch.
The stopped `eval-030-stage1-c3` attempt's 7 valid trials and 8 model sessions are disclosed
here and are not counted toward the 200.

**A-1.13.4 — third continuation of the A-1.13.1 Stage 1 activation at a new evaluation commit (2026-12-06).**
Additive continuation entry for #1770/#1605. It is not a result and adds no A.2 row; every
prior entry, row and table header, including A-1.13, A-1.13.1, A-1.13.2 and A-1.13.3, stays
byte-identical. It records the prerequisites of the maintainer-delegated
[2026-12-06 continuation decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7452944233):
a preserved stopped attempt, a reviewed and merged fix for the transcript false positive, a
fresh complete 20-cell null preflight, a no-model DNS-only check that `api.anthropic.com`
resolves inside a generated arm profile, and this new append-only entry with the new
execution pins and live epoch `eval-030-stage1-c3`. Continuation is not a measurement: no
counted live trial has run.

**Registration.** `bench/phase0-agent-native/registrations/eval-0.30.json` now has whole-file
SHA-256 **`381014f96d9213163fd297b4c029e4086b06aa3f49a3937a3f043e442c564b8b`**
(UTF-8 bytes including the final newline). It replaces
`881e4a03283dbe7d76ff6ee516ce47784e32f985f71b7d8977d9bc68c11ecf93` from A-1.13.3. It names
this entry as governing, adds `decision.continuedThirdBy` (leaving `decision.continuedBy` and
`decision.continuedAgainBy` unchanged), moves `executionPins.evaluationCommit`, the evaluation
`calor.dll` hash, the B′ and B null-preflight compiler hashes and the null-preflight location,
renames the live and report epoch to `eval-030-stage1-c3`, and forbids any other live epoch or
any retry or counting of the three stopped attempts. `inForce`, `thresholdsInForce`, the
activation flags, design, arms, pairs, counts, thresholds, item 5 to 11 rules, the item-9
rubric and contract, the subscription policy and the cost controls are unchanged. This entry
governs if the copy differs.

**Stopped attempt.** The A-1.13.3 live epoch `eval-030-stage1-c2` at `7188c2c4e` launched at
2026-12-06T06:07:35Z and exited at 06:09:45Z after 2 of 200 slots. Slot A /
`N1-003-csv-row` / run 1 was valid and successful. Slot B′ / `N1-003-csv-row` / run 1 (client
result `success`, 7 turns) was marked invalid with `outside-read`. The cost guard then stopped
the study with `invalid-attempt-costs-not-complete` and exit code 4. The client reported
API-price-equivalent costs of $0.3122938 and $0.2000528 (total $0.5123466); these are
subscription-quota estimates, not charges. The epoch has 1 valid trial, which is not counted,
and no harness retry. It is preserved outside the repository (398 files, archive SHA-256
`2522aca80113acd2ebb5b6b0edb10ea2be4ce4df1551ad239863cd51264a3351`, not committed) and is not
evidence. The invalid mark was a harness false positive in the supplementary transcript check,
not an agent read. `named_paths()` in `arm-isolation.py` removed shell words from one
successful Bash call (`toolu_011oAUWUre8WnU9yVShjxwp4`) by global substring replacement, so
single-letter here-document words deleted letters from other paths and a quoted `sed` script
was taken as a path. It recorded three nonexistent paths: `/^\n*$/{$d;N;ba`,
`/prvate/tmp/alor-stage-lve.CNeIEJ/p-N-3-sv-row-alor-mPzPdj/sr` and `/dev/ull`. Seatbelt
recorded 0 denied attempts for the slot. `eval-030-stage1-c3` replaces all three stopped
attempts: the continuation runs only the original 200 valid trials from slot 1 and is not an
additional epoch.

**Merged prerequisites** (ancestors of the new evaluation commit, in addition to every
A-1.13.1, A-1.13.2 and A-1.13.3 prerequisite and the A-1.13.3 activation #1937
`7955ef7964e6ed95f55b90a26bfae7e90eab7610`):

| Prerequisite | Merge commit |
|---|---|
| Transcript outside-read path parsing | #1945 `723aa3515b3c03ef5c86e601ef8deb1a7ef429e5` |

#1945 rewrites the transcript check's shell parsing in `arm-isolation.py`. Shell words are
removed whole, the check models bash and zsh quoting, here-documents, here-strings, comments,
arithmetic and command substitution, and every attempt records `exists` (true, false, or null
when the target cannot be known). `run-pair.sh` now invalidates only on a successful attempt
whose `exists` is not `false`, so a quoted literal that names no file is not a read, while
globs, expansions and existing outside paths still invalidate. The Seatbelt profile, the
allowed reads and the canary are unchanged; the transcript check stays a tripwire, not the
boundary. Its test covers the c2 command and the review rounds' escape cases. Replaying the
fixed check without model calls gives 0 invalidating attempts for both c2 slots. Over all 790
Bash calls in 56 archived real-agent transcripts, every new candidate path is an unmangled form
of an old candidate, a nonexistent literal, or a path the old check already flagged.

Between `7188c2c4e` and `723aa3515` the only other harness changes are documentation: #1937's
activation records, #1912's `LEGACY-DIALECT.md` notes, fixture README and attribution update,
and README notes. The compiler changed in two merges. #1939 changes
`Analysis/CallGraphAnalysis.cs` so checked-overflow diagnostics are preserved in numeric
contracts. #1906 adds an opt-in inline primer and a non-overwriting project starter to
`calor init` (the `Init/` and `InitCommand.cs` sources, `reference.json`'s `starterProgram`,
`starter.calr.txt` and `ExemplarCompileChecker.cs`); the harness does not run `calor init`,
and the staged primer hashes are unchanged. #1923, #1936, #1940, #1941 and #1942 change no
harness or compiler source. No reporter, observer, primer or registered pair file changed.

**Execution pins** (the JSON's `executionPins`). Evaluation commit
`723aa3515b3c03ef5c86e601ef8deb1a7ef429e5`; its Release `calor.dll` SHA-256 is
`47f2c8d093bd039ef49aca18d8d98e5e2e97a5a5d039334b1863818b294db39e` (was
`6724624cd0a07e0ac108e5aeb3849abd4f9d6bec4e0dd07406b7a7c7d121580e`, changed by the two
compiler merges above). Unchanged from A-1.13.1 to A-1.13.3: arm A `v0.29.0` at
`d82f3ae95175ecd09581c6922701706be72b0ca9` with `calor.dll`
`4ad35bd1ba0bbd45e1fe554b7d5c7de058d53f19679a933d03dcb667258c70a6`; agent client
`2.1.326 (Claude Code)`; model `claude-opus-5-5`; .NET SDK `10.0.404`; primers
`3fc0f52017c6f8c9391fb9cd42e1544b62ccedabf5f7caef6143b95cac15d759` (A),
`3676802f38b9972e493d381e36fe146fbf54504c82c5a1652974083d8bc0de48` (B′) and
`e24d1fef627937dab5343cfc21b9ab65d157868fb38c317c8d09d0db92474d7e` (B); `eval_habit.py`
`50826306efe063880b10a6e9144fe34c08a4e78c70c1ea3d19db2a78a59185f7`, `eval-report.py`
`b4bb533e3f70ec837779453604e0d098a37a87e505245da646878d2c59f9503b`, `eval_reference.py`
`d44e50a71a1672b576b085421317851d2ac110df77ee8aa03d1c7139f69c11d2` and
`observer-diagnostics.py` `4acf98c49dcdf1fb54f6ca737cee4353270b2b9c698f7dc1e56a2f4860fbc23e`.
The live command runs from a clean checkout of the new evaluation commit in the README's
Stage-1 SDK environment, as A-1.13.1 describes, with default Seatbelt isolation and raw edits:
`CLAUDE_MODEL=claude-opus-5-5 bench/phase0-agent-native/run-epoch.sh --epoch
eval-030-stage1-c3 --arm-list <A, B-prime, B, csharp> --runs 10 --stage1-cost-guards --pairs
"N1-003 W3-003 W1-002 W2-003 W2-004" --oauth-token-file <0600 file>`. The report command is
`python3 bench/phase0-agent-native/eval-report.py
bench/phase0-agent-native/epochs/eval-030-stage1-c3 --thresholds
bench/phase0-agent-native/registrations/eval-0.30.json --habit-compiler <evaluation
calor.dll>`, with the pinned dll.

**Null preflight.** `bench/phase0-agent-native/epochs/eval-030-stage1-c3-null/` holds
`pins.json` (SHA-256 `499c785a727e2fba1848bec6e32a1bd699f735821222c66079435d1affb0fa88`) and
`rollup.json` (`e3e20246a82f4479bd299f35ff1b0963ed4277e1161891ba74bd94e60d97475e`, byte-identical
to the A-1.13.1, A-1.13.2 and A-1.13.3 rollups). The epoch started 2026-12-06T09:04:53Z at the
new evaluation commit with `--null-agent` and `CLAUDE_MODEL=claude-opus-5-5`; `pins.json`
records `compilerCommit` `723aa3515…`, `modelPin` `claude-opus-5-5`, `agentVersion`
`2.1.326 (Claude Code)` and `sdkVersion` `10.0.404`. All 20 cells (4 arms × 5 pairs) had
`taskSuccess: true`, Seatbelt mode, `sdkVersion` `10.0.404`, passing executed canaries (9
checks each, including `name-resolution` and `sdk-selection`), no outside attempts, no
path-scrub hits, `deniedAttempts` 0 and no invalid reason. The 3,040 Seatbelt denial records
(152 per cell, none on the `/etc`, `/tmp` or `/var` root links) come from the canary's
deliberate forbidden-read probes and operating-system reads by harness tools, not from agent
attempts. Every arm has success rate 1, mean escaped 0 and censored fraction 0. Recorded
`compilerHash`: A unchanged at
`008fe738eef2e81a8b797c3583e981ccf3887c181380d3837107a0b4d901e75d`; B′ and B
`1e0779bba5c41ec6521e1300f54ee3e4d9a47dc13ff7338d553c05b42dc85afc` (was
`69c7c17fae14b1e4b837a5c82d3504590042f6e2e7b1a1bc0e0216a3b2ef0575`, changed with the
evaluation `calor.dll`). Staged products record commit `d82f3ae95` for A and `723aa3515` for
the others. The sanitized `pins.json` equals the A-1.13.3 one except `compilerCommit`,
`startedAt` and the B′ and B `calorDllSha256`. The earlier directories
`epochs/eval-030-stage1-null/`, `epochs/eval-030-stage1-c1-null/` and
`epochs/eval-030-stage1-c2-null/` stay unchanged. Before the live launch, a pre-check with no
model call confirmed client admission at `723aa3515` (`oauth_token_fd`, client
`2.1.326 (Claude Code)`). Inside the Seatbelt profile that `arm-isolation.py prepare`
generated for that admission, a DNS-only `getaddrinfo` probe (no connection or HTTP request)
resolved `localhost` to `127.0.0.1`/`::1` and `api.anthropic.com` to
`160.79.104.10`/`2607:6bc0::10`. This meets conditions 2 and 3 of the continuation decision.
The preflight differs from the live command only as A-1.13.1 describes. It is a harness check,
not evidence of agent performance.

**Disclosures.** (1) The maintainer delegated the remaining 0.31 decisions and approvals to
the AI agent; the review of this entry is by separate AI review agents, and no human review is
claimed. (2) The Max subscription and paid-usage-credits OFF remain maintainer attestations
recorded per run, not machine-verified billing facts. (3) `run-epoch.sh` still records but does
not enforce the agent client version; a different recorded `agentVersion` invalidates the
epoch. (4) The evaluation compiler differs from the A-1.13.3 one only by #1939 and #1906; the
arm B′ and B products therefore carry a new `calor.dll` hash, while arm A's pinned v0.29.0
product is unchanged. Because #1939 changed compiler diagnostics, both item-9 control sets were
rerun against the new `calor.dll` (`47f2c8d0…`) at `723aa3515`:
`scripts/check_eval_habit_controls.py` reported PASS, 26 controls, with the registered
reference coverage reproduced, and `test_eval_habit.py` ran 55 tests OK with none skipped. The
registration's item-9 `rubricStatus` and `controls.purpose` record this rerun. (5) This entry's commit changes documentation, the registration, the new
preflight records and the regenerated `ppe1-turn-attribution.json` (which lists the new
directory as skipped; its analyzed epochs are unchanged) only. No harness, reporter or compiler
code changes, so the evaluation commit stays `723aa3515`. A later change to the registration
needs a new dated entry. (6) The continuation keeps every A-1.13 cost stop and pause, and the
decision's limits: no API billing, usage credits, Stage 2, fallback, extra model call or
additional epoch. The stopped `eval-030-stage1-c2` attempt's 1 valid trial and 2 model
sessions are disclosed here and are not counted toward the 200.

**A-1.13.3 — second continuation of the A-1.13.1 Stage 1 activation at a new evaluation commit (2026-12-06).**
Additive continuation entry for #1770/#1605. It is not a result and adds no A.2 row; every
prior entry, row and table header, including A-1.13, A-1.13.1 and A-1.13.2, stays
byte-identical. It records the prerequisites of the maintainer-delegated
[2026-12-05 continuation decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7450405947):
a preserved stopped attempt, a reviewed and merged sandbox name-resolution fix, a fresh
complete 20-cell null preflight, a no-model DNS-only check that `api.anthropic.com` resolves
inside a generated arm profile, and this new append-only entry with the new execution pins.
Continuation is not a measurement: no valid live trial has run.

**Registration.** `bench/phase0-agent-native/registrations/eval-0.30.json` now has whole-file
SHA-256 **`881e4a03283dbe7d76ff6ee516ce47784e32f985f71b7d8977d9bc68c11ecf93`**
(UTF-8 bytes including the final newline). It replaces
`8f919e8175b9b7a35e025d639152d0aea30c62c15236ea53db7b83f1fa1ea233` from A-1.13.2. It names
this entry as governing, adds `decision.continuedAgainBy` (leaving `decision.continuedBy`
unchanged), moves `executionPins.evaluationCommit` and the null-preflight location, renames
the live and report epoch to `eval-030-stage1-c2`, and forbids any other live epoch or a retry
of either stopped attempt. `inForce`, `thresholdsInForce`, the activation flags, design, arms,
pairs, counts, thresholds, item 5 to 11 rules, the item-9 rubric and contract, the
subscription policy and the cost controls are unchanged. This entry governs if the copy
differs.

**Stopped attempt.** The 2026-12-05 live epoch `eval-030-stage1-c1` at `0da6be1c3` launched at
2026-12-06T02:48:13Z and stopped on its first slot (A / `N1-003-csv-row` / run 1). Its
`system/init` event named `claude-opus-5-5` with `apiKeySource` `none`. The isolated client
then failed with `API Error: Can't reach the API server … (ENOTFOUND)` after 10 internal
`api_retry` events and no model reply. The billing guard stopped the study with
`client-error-pauses-study` and exit code 4. The result reports 0 input and 0 output tokens,
`total_cost_usd` 0 and empty `modelUsage`. The epoch has 0 of 200 valid trials and no harness
retry. It is preserved outside the repository (not committed) and is not evidence. Diagnosis
without model calls reproduced the failure under the recorded Seatbelt profile: inside it,
`getaddrinfo` failed even for `localhost`, while the host's DNS and HTTPS were healthy. Adding
one rule, `file-read-metadata` on the `/var` root link, restored resolution; the system
resolver is reached through `/var/run`. `eval-030-stage1-c2` replaces both stopped attempts:
the continuation runs only the original 200 valid trials and is not an additional epoch.

**Merged prerequisites** (ancestors of the new evaluation commit, in addition to every
A-1.13.1 and A-1.13.2 prerequisite and the A-1.13.2 activation #1934
`634ee4011b1b625517196a1a05a22d590278296d`):

| Prerequisite | Merge commit |
|---|---|
| Sandboxed name resolution: root-link metadata and a canary check | #1935 `7188c2c4e66003ff31a78d544026cd188552bc09` |

#1935 adds `file-read-metadata` for the `/etc`, `/tmp` and `/var` root links to the profile's
ancestor metadata rule. It also grants literal reads of the resolved paths of the already
readable system files (on this host, `/private/var/run/resolv.conf` and the time-zone file that
`/private/etc/localtime` points to). It adds no write or network grant
and no read of any new directory tree. Every canary now also runs a `name-resolution` check
(`getaddrinfo('localhost')`), so a sandbox that cannot resolve names fails the canary before
any agent starts. Its test checks the new rules and the check. Between `0da6be1c3` and
`7188c2c4e` the only harness code change is in `arm-isolation.py`; the rest is its README note
and test, #1934's activation records, #1917's toolchain and sweep record, and #1913's outreach
decision. No reporter, observer, primer, compiler or registered pair file changed.

**Execution pins** (the JSON's `executionPins`). Evaluation commit
`7188c2c4e66003ff31a78d544026cd188552bc09`; its Release `calor.dll` SHA-256 is unchanged at
`6724624cd0a07e0ac108e5aeb3849abd4f9d6bec4e0dd07406b7a7c7d121580e`. Unchanged from A-1.13.1
and A-1.13.2: arm A `v0.29.0` at `d82f3ae95175ecd09581c6922701706be72b0ca9` with `calor.dll`
`4ad35bd1ba0bbd45e1fe554b7d5c7de058d53f19679a933d03dcb667258c70a6`; agent client
`2.1.326 (Claude Code)`; model `claude-opus-5-5`; .NET SDK `10.0.404`; primers
`3fc0f52017c6f8c9391fb9cd42e1544b62ccedabf5f7caef6143b95cac15d759` (A),
`3676802f38b9972e493d381e36fe146fbf54504c82c5a1652974083d8bc0de48` (B′) and
`e24d1fef627937dab5343cfc21b9ab65d157868fb38c317c8d09d0db92474d7e` (B); `eval_habit.py`
`50826306efe063880b10a6e9144fe34c08a4e78c70c1ea3d19db2a78a59185f7`, `eval-report.py`
`b4bb533e3f70ec837779453604e0d098a37a87e505245da646878d2c59f9503b`, `eval_reference.py`
`d44e50a71a1672b576b085421317851d2ac110df77ee8aa03d1c7139f69c11d2` and
`observer-diagnostics.py` `4acf98c49dcdf1fb54f6ca737cee4353270b2b9c698f7dc1e56a2f4860fbc23e`.
The live command runs from a clean checkout of the new evaluation commit in the README's
Stage-1 SDK environment, as A-1.13.1 describes, with default Seatbelt isolation and raw edits:
`CLAUDE_MODEL=claude-opus-5-5 bench/phase0-agent-native/run-epoch.sh --epoch
eval-030-stage1-c2 --arm-list <A, B-prime, B, csharp> --runs 10 --stage1-cost-guards --pairs
"N1-003 W3-003 W1-002 W2-003 W2-004" --oauth-token-file <0600 file>`. The report command is
`python3 bench/phase0-agent-native/eval-report.py
bench/phase0-agent-native/epochs/eval-030-stage1-c2 --thresholds
bench/phase0-agent-native/registrations/eval-0.30.json --habit-compiler <evaluation
calor.dll>`, with the pinned dll as before.

**Null preflight.** `bench/phase0-agent-native/epochs/eval-030-stage1-c2-null/` holds
`pins.json` (SHA-256 `c05fee2d6caf712b72c94a5d5510dedc70a05e1b04602ab8a138dbea957dbad7`) and
`rollup.json` (`e3e20246a82f4479bd299f35ff1b0963ed4277e1161891ba74bd94e60d97475e`, byte-identical
to the A-1.13.1 and A-1.13.2 rollups). The epoch started 2026-12-06T03:31:55Z at the new
evaluation commit with `--null-agent` and `CLAUDE_MODEL=claude-opus-5-5`; `pins.json` records
`compilerCommit` `7188c2c4e…`, `modelPin` `claude-opus-5-5`, `agentVersion`
`2.1.326 (Claude Code)` and `sdkVersion` `10.0.404`. All 20 cells (4 arms × 5 pairs) had
`taskSuccess: true`, Seatbelt mode, `sdkVersion` `10.0.404`, passing executed canaries (9
checks each, including `name-resolution`), no outside attempts, no path-scrub hits,
`deniedAttempts` 0 and no invalid reason. The 3,040 Seatbelt denial records (152 per cell,
none on the `/etc`, `/tmp` or `/var` root links) come from the canary's deliberate
forbidden-read probes and operating-system reads by harness tools, not from agent attempts.
Every arm has success rate 1, mean escaped 0 and censored fraction 0. Recorded `compilerHash`
is unchanged: A `008fe738eef2e81a8b797c3583e981ccf3887c181380d3837107a0b4d901e75d`; B′ and B
`69c7c17fae14b1e4b837a5c82d3504590042f6e2e7b1a1bc0e0216a3b2ef0575`. Staged products record
commit `d82f3ae95` for A and `7188c2c4e` for the others. The sanitized `pins.json` equals the
A-1.13.2 one except `compilerCommit` and `startedAt`. The earlier directories
`epochs/eval-030-stage1-null/` and `epochs/eval-030-stage1-c1-null/` stay unchanged. Before
the live launch, a pre-check with no model call confirmed client admission at `7188c2c4e`.
Inside the Seatbelt profile that `arm-isolation.py prepare` generated for that admission, a
DNS-only `getaddrinfo` probe (no connection or HTTP request) resolved `localhost` to
`127.0.0.1`/`::1` and `api.anthropic.com` to `160.79.104.10`/`2607:6bc0::10`. This meets
condition 3 of the continuation decision. The preflight differs from the live
command only as A-1.13.1 describes. It is a harness check, not evidence of agent performance.

**Disclosures.** (1) The maintainer delegated the remaining 0.31 decisions and approvals to
the AI agent; the review of this entry is by separate AI review agents, and no human review is
claimed. (2) The Max subscription and paid-usage-credits OFF remain maintainer attestations
recorded per run, not machine-verified billing facts. (3) `run-epoch.sh` still records but does
not enforce the agent client version; a different recorded `agentVersion` invalidates the
epoch. (4) This entry's commit changes documentation, the registration, the new preflight
records and the regenerated `ppe1-turn-attribution.json` (which lists the new directory as
skipped; its analyzed epochs are unchanged) only. No harness, reporter or compiler code
changes, so the evaluation commit stays `7188c2c4e`. A later change to the registration needs
a new dated entry. (5) The continuation keeps every A-1.13 cost stop and pause, and the
decision's limits: no API billing, usage credits, Stage 2, fallback, extra model call or
additional epoch.

**A-1.13.2 — continuation of the A-1.13.1 Stage 1 activation at a new evaluation commit (2026-12-05).**
Additive continuation entry for #1770/#1605. It is not a result and adds no A.2 row; every
prior entry, row and table header, including A-1.13 and A-1.13.1, stays byte-identical. It
records the prerequisites of the maintainer's
[2026-12-05 continuation decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7449159831):
a preserved failed attempt, a reviewed and merged scratch-directory fix, a fresh complete
20-cell null preflight and this new append-only entry with the new execution pins.
Continuation is not a measurement: no valid live trial has run.

**Registration.** `bench/phase0-agent-native/registrations/eval-0.30.json` now has whole-file
SHA-256 **`8f919e8175b9b7a35e025d639152d0aea30c62c15236ea53db7b83f1fa1ea233`**
(UTF-8 bytes including the final newline). It replaces
`a96befff42225389c5e7ce2d26adb9452d3d86915262afc70cf5b5af02706eb0` from A-1.13.1. It names
this entry as governing, adds `decision.continuedBy`, moves `executionPins.evaluationCommit`
and the null-preflight location, renames the live and report epoch to `eval-030-stage1-c1`,
records #1901 as merged and forbids any other live epoch or a retry of the stopped attempt.
`inForce`, `thresholdsInForce`, the activation flags, design, arms, pairs, counts,
thresholds, item 5 to 11 rules, the item-9 rubric and contract, the subscription policy and
the cost controls are unchanged. This entry governs if the copy differs.

**Stopped attempt.** The 2026-12-04 live epoch `eval-030-stage1` at `68c347c9f` stopped on its
first slot (A / `N1-003-csv-row` / run 1) before a billable `system/init` event: the isolated
client failed with `EPERM` creating `/tmp/claude-501`, outside Seatbelt's workspace write
grant. The billing guard failed closed with `missing-init-billing-event`. The epoch has no
transcript events, 0 of 200 valid trials and no automatic retry. It is preserved outside the
repository (not committed) and is not evidence. `eval-030-stage1-c1` replaces it: the
continuation runs only the original 200 valid trials and is not an additional epoch.

**Merged prerequisites** (ancestors of the new evaluation commit, in addition to every
A-1.13.1 prerequisite and its activation #1932 `e601ce85bbcaad5e389988c98d104d5b9fbcfba4`):

| Prerequisite | Merge commit |
|---|---|
| Plan of record: option-B roadmap (corrects A-1.13.1 disclosure 2) | #1901 `a2c9df882d9e4ddc22a08edcbb1020ffe3d31fe7` |
| Isolated Claude scratch files stay in the workspace | #1933 `0da6be1c317e9f5dfb6edd3590732834651817b8` |

#1933 sets `CLAUDE_CODE_TMPDIR` to each run's `.agent-home/tmp`, the directory `TMPDIR`
already used, inside the workspace. It does not change the Seatbelt profile or any grant.
Its test checks both variables and the directory. Between `68c347c9f` and `0da6be1c3` the
only harness code change is that one line of `arm-isolation.py`; the rest is its README note
and test, #1932's activation records and test, and #1901's roadmap, release-policy and skill
text. No reporter, observer, primer, compiler or registered pair file changed.

**Execution pins** (the JSON's `executionPins`). Evaluation commit
`0da6be1c317e9f5dfb6edd3590732834651817b8`; its Release `calor.dll` SHA-256 is unchanged at
`6724624cd0a07e0ac108e5aeb3849abd4f9d6bec4e0dd07406b7a7c7d121580e`. Unchanged from A-1.13.1:
arm A `v0.29.0` at `d82f3ae95175ecd09581c6922701706be72b0ca9` with `calor.dll`
`4ad35bd1ba0bbd45e1fe554b7d5c7de058d53f19679a933d03dcb667258c70a6`; agent client
`2.1.326 (Claude Code)`; model `claude-opus-5-5`; .NET SDK `10.0.404`; primers
`3fc0f52017c6f8c9391fb9cd42e1544b62ccedabf5f7caef6143b95cac15d759` (A),
`3676802f38b9972e493d381e36fe146fbf54504c82c5a1652974083d8bc0de48` (B′) and
`e24d1fef627937dab5343cfc21b9ab65d157868fb38c317c8d09d0db92474d7e` (B); `eval_habit.py`
`50826306efe063880b10a6e9144fe34c08a4e78c70c1ea3d19db2a78a59185f7`, `eval-report.py`
`b4bb533e3f70ec837779453604e0d098a37a87e505245da646878d2c59f9503b`, `eval_reference.py`
`d44e50a71a1672b576b085421317851d2ac110df77ee8aa03d1c7139f69c11d2` and
`observer-diagnostics.py` `4acf98c49dcdf1fb54f6ca737cee4353270b2b9c698f7dc1e56a2f4860fbc23e`.
The live command runs from a clean checkout of the new evaluation commit in the README's
Stage-1 SDK environment, as A-1.13.1 describes, with default Seatbelt isolation and raw edits:
`CLAUDE_MODEL=claude-opus-5-5 bench/phase0-agent-native/run-epoch.sh --epoch
eval-030-stage1-c1 --arm-list <A, B-prime, B, csharp> --runs 10 --stage1-cost-guards --pairs
"N1-003 W3-003 W1-002 W2-003 W2-004" --oauth-token-file <0600 file>`. The report command is
`python3 bench/phase0-agent-native/eval-report.py
bench/phase0-agent-native/epochs/eval-030-stage1-c1 --thresholds
bench/phase0-agent-native/registrations/eval-0.30.json --habit-compiler <evaluation
calor.dll>`, with the pinned dll as before.

**Null preflight.** `bench/phase0-agent-native/epochs/eval-030-stage1-c1-null/` holds
`pins.json` (SHA-256 `4aba68551b53000f39fa2c75d4309fd4a22148937d239f355d11b13a017d2415`) and
`rollup.json` (`e3e20246a82f4479bd299f35ff1b0963ed4277e1161891ba74bd94e60d97475e`, byte-identical
to the A-1.13.1 rollup). The epoch started 2026-12-06T01:57:14Z at the new evaluation commit
with `--null-agent` and `CLAUDE_MODEL=claude-opus-5-5`; `pins.json` records `compilerCommit`
`0da6be1c3…`, `modelPin` `claude-opus-5-5`, `agentVersion` `2.1.326 (Claude Code)` and
`sdkVersion` `10.0.404`. All 20 cells (4 arms × 5 pairs) had `taskSuccess: true`, Seatbelt
mode, `sdkVersion` `10.0.404`, passing executed canaries (8 checks each), no outside
attempts, no path-scrub hits, `deniedAttempts` 0 and no invalid reason. The 3,485 Seatbelt
denial records (173 to 175 per cell) come from the canary's deliberate forbidden-read probes
and operating-system reads by harness tools, not from agent attempts. Every arm has success
rate 1, mean escaped 0 and censored fraction 0. Recorded `compilerHash` is unchanged: A
`008fe738eef2e81a8b797c3583e981ccf3887c181380d3837107a0b4d901e75d`; B′ and B
`69c7c17fae14b1e4b837a5c82d3504590042f6e2e7b1a1bc0e0216a3b2ef0575`. Staged products record
commit `d82f3ae95` for A and `0da6be1c3` for the others. The sanitized `pins.json` equals the
A-1.13.1 one except `compilerCommit` and `startedAt`. The A-1.13.1 directory
`epochs/eval-030-stage1-null/` stays unchanged. The preflight differs from the live command
only as A-1.13.1 describes. It is a harness check, not evidence of agent performance.

**Disclosures.** (1) The review of this entry is by separate AI review agents; no human review
is claimed. (2) The Max subscription and paid-usage-credits OFF remain maintainer attestations
recorded per run, not machine-verified billing facts. (3) `run-epoch.sh` still records but does
not enforce the agent client version; a different recorded `agentVersion` invalidates the
epoch. (4) This entry's commit changes documentation, the registration, the new preflight
records and the regenerated `ppe1-turn-attribution.json` (which lists the new directory as
skipped; its analyzed epochs are unchanged) only. No harness, reporter or compiler code
changes, so the evaluation commit stays `0da6be1c3`. A later change to the registration needs
a new dated entry. (5) The continuation keeps every A-1.13 cost stop and pause, and the
decision's limits: no API billing, usage credits, Stage 2, fallback, extra model call or
additional epoch.

**A-1.13.1 — activation of the A-1.13 Stage 1 evaluation registration (2026-12-04).**
Additive activation entry for #1770/#1605, as A-1.13 requires. It is not a result and adds
no A.2 row; every prior entry, row and table header, including A-1.13, stays byte-identical.
Activation is not a measurement: no live trial has run, and none is evidence until the
registered epoch completes every cell.

**Registration.** `bench/phase0-agent-native/registrations/eval-0.30.json` now has whole-file
SHA-256 **`a96befff42225389c5e7ce2d26adb9452d3d86915262afc70cf5b5af02706eb0`**
(UTF-8 bytes including the final newline). It replaces
`879a2bd44622378425ce8b247fa1bc2640f05463f9d6c2f4e86e2c530914e036` from A-1.13. It sets
`inForce`, `thresholdsInForce`, `executionAllowed` and every activation flag to true and
names this entry as governing. Design, arms, pairs, counts, thresholds, item 5 to 11
rules, the item-9 rubric and contract requirements, the subscription policy and the cost
controls are unchanged. This entry governs if the copy differs.

**Merged prerequisites** (all ancestors of the evaluation commit):

| Prerequisite | Merge commits |
|---|---|
| A-1.13 design and registration | #1905 `222e39efc3ada879c541e71e2460e4ec5d4d8c96` |
| #1762 arm isolation and subscription admission | #1919 `ac0712767519fec05f30f2b0113af74170798148`; #1926 `c351b123bdb7406cc24f979660180d94ab5f1b92` |
| #1764 loop telemetry | #1920 `9922d5b9cd5e21b42703309007b577c7c8f9e5a1` |
| #1772 teaching effect claims | #1904 `61ad2e13fa4ae3331d5199592cf272f01b54beee` |
| #1771 primer access | #1899 `2ceb8ee2af268b72cdf6f794b091265989549920` |
| #1745 teaching execution | #1902 `b2a0b250aca23e5140da19029c464036e47012a8`; #1903 `42b498b3cca7a629889b9ed3bd6c31c03bb9f4a8` |
| #1766 arm-A and B′ primers | #1928 `554e00bc3911b870dfb6652b86dc3ea80adfeb7c` |
| Archive reporter | #1921 `a28d6a06c024fadc80aabd9d8c946ac221f8e969` |
| Item-9 attribution classifier | #1927 `892498685d6d7ccc0a24adee657951fa56fda38f` |
| #1924 harness SDK selection | #1929 `296d2b414f5a6778d6dc1c4213b3368dd05688db` |
| Stage-1 registered pair set | #1930 `e7735e19a25e4372140921d2dd0aecfac281c0c1` |
| Item-9 pre-activation review fixes | #1931 `68c347c9fd713bd86747b5322c82c898a65e764f` |

**Execution pins** (the JSON's `executionPins`). Evaluation commit
`68c347c9fd713bd86747b5322c82c898a65e764f`; its Release `calor.dll` SHA-256
`6724624cd0a07e0ac108e5aeb3849abd4f9d6bec4e0dd07406b7a7c7d121580e`. Arm A product:
`v0.29.0` at `d82f3ae95175ecd09581c6922701706be72b0ca9`, `calor.dll`
`4ad35bd1ba0bbd45e1fe554b7d5c7de058d53f19679a933d03dcb667258c70a6`. Agent client
`2.1.326 (Claude Code)`; model `claude-opus-5-5`; .NET SDK `10.0.404`. Primer SHA-256:
pre-0.30 (A) `3fc0f52017c6f8c9391fb9cd42e1544b62ccedabf5f7caef6143b95cac15d759`, translated
(B′) `3676802f38b9972e493d381e36fe146fbf54504c82c5a1652974083d8bc0de48`, shipped (B)
`e24d1fef627937dab5343cfc21b9ab65d157868fb38c317c8d09d0db92474d7e`. Reporter and observer
SHA-256: `eval_habit.py` `50826306efe063880b10a6e9144fe34c08a4e78c70c1ea3d19db2a78a59185f7`,
`eval-report.py` `b4bb533e3f70ec837779453604e0d098a37a87e505245da646878d2c59f9503b`,
`eval_reference.py` `d44e50a71a1672b576b085421317851d2ac110df77ee8aa03d1c7139f69c11d2`,
`observer-diagnostics.py` `4acf98c49dcdf1fb54f6ca737cee4353270b2b9c698f7dc1e56a2f4860fbc23e`.
The live command runs from a clean checkout of that commit, in the README's Stage-1 SDK
environment (a fresh `TMPDIR` outside the checkout holding a copy of `global.json`, plus
`MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false
CALOR_TELEMETRY_OPTOUT=1`), with default Seatbelt isolation and raw edits:
`CLAUDE_MODEL=claude-opus-5-5 bench/phase0-agent-native/run-epoch.sh --epoch eval-030-stage1
--arm-list <A, B-prime, B, csharp> --runs 10 --stage1-cost-guards --pairs "N1-003 W3-003
W1-002 W2-003 W2-004" --oauth-token-file <0600 file>`. #1929 refuses a run whose workspace
or Calor canary selects a different SDK; #1930 refuses a guarded epoch without exactly the
five registered pairs. The report command is `python3 bench/phase0-agent-native/eval-report.py
bench/phase0-agent-native/epochs/eval-030-stage1 --thresholds
bench/phase0-agent-native/registrations/eval-0.30.json --habit-compiler <evaluation calor.dll>`.
That dll must have the pinned SHA-256 above; otherwise every var reading is unknown.

**Null preflight.** `bench/phase0-agent-native/epochs/eval-030-stage1-null/` holds `pins.json`
(SHA-256 `24dc940d101eed90e8854ad5091440471c3b4a4b9c623bf35be7324b88dd308e`) and `rollup.json`
(`e3e20246a82f4479bd299f35ff1b0963ed4277e1161891ba74bd94e60d97475e`). The epoch started
2026-12-04T10:45:27Z at the evaluation commit with `--null-agent`, which runs reference
solutions, and `CLAUDE_MODEL=claude-opus-5-5`, so `pins.json` records `modelPin`
`claude-opus-5-5` and `sdkVersion` `10.0.404`. All 20 cells (4 arms × 5 pairs) had
`taskSuccess: true`, Seatbelt mode, `sdkVersion` `10.0.404`, passing canaries (15 strict
Calor arm canaries), no outside attempts and `deniedAttempts` 0. The 3,491 Seatbelt denial
records (173 to 179 per cell) come from the isolation canary's deliberate forbidden-read
probes and from operating-system reads by harness tools, not from agent attempts. Every arm
has success rate 1, mean escaped 0 and censored fraction 0. An earlier null run at
10:35:21Z omitted `CLAUDE_MODEL`, so it recorded `modelPin` `default`; it was discarded and
rerun, and its rollup was identical. Recorded `compilerHash`: A `008fe738eef2e81a8b797c3583e981ccf3887c181380d3837107a0b4d901e75d`;
B′ and B `69c7c17fae14b1e4b837a5c82d3504590042f6e2e7b1a1bc0e0216a3b2ef0575`, so A differs
from B. Only `pins.json` and `rollup.json` are committed; local root paths in `pins.json`
are replaced by `<arm-a-v0.29-root>` and `<eval-root>`, as in `epochs/active-syntax-030-null/`.
It differs from the live command in `--runs 1`, no cost guards (a null `agent.json` has no
`total_cost_usd`) and no token; arms, pairs, model pin, edits, isolation and commit match.
It is a harness check, not evidence of agent performance.

**Item 9.** The rubric and attribution contract are active on the #1927 classifier
(`eval_habit.py`), as amended by #1931. It reconstructs edited ranges, applies lexical and
callable context, ties diagnostic spans to newly edited sites and keeps unattributable
events unknown. #1931 fixed three pre-activation review findings: a var event is true only
when its native `var Type:name` repair compiles under the report command's
`--habit-compiler`; a header arrow counts only when the same callable previously had exactly
one declaration, with a body; and unmodeled C# statements (C# type-order bindings, embedded
or nested mutations, C# brace blocks, `out`/`ref`/`in` declarations, `using var`) are unknown
when newly edited with an error or possibly masked. These unknowns can undercount a real
habit; they are never counted as zero. Its compiler-backed tests (including 95
compiler-recorded controls) and `scripts/check_eval_habit_controls.py` (PASS, 26 controls)
ran against the evaluation `calor.dll`. The registered reference coverage (40/30/40/50/10
planned eligible B runs) reproduces exactly against the five hashed arm-B references in
the active-syntax mirror. Two candidate reclassifications are recorded: under `type:name`,
`csharp-later-parameter` and `partial-parameter-edit` are True for the classifier, while
the inspection fixture leaves them unclassified. `each` stays not measurable by design.

**Disclosures.** (1) Every "independent review" in this chain, including four rounds on
#1927 and the review of this activation (#1932, which rechecked every pin against
`68c347c9f`, the structural registration diff and the raw null-preflight results and found
no High or Medium issue), was by separate AI review agents; no human review is claimed.
(2) The #1901 roadmap text selects B, but #1901 is an unmerged draft awaiting unrelated
maintainer decisions. (3) The merged admission route is verified with fake clients and
dummy tokens. The Max subscription and paid-usage-credits OFF are maintainer attestations
recorded per run, not machine-verified billing facts; no live run may start before the
maintainer records them. (4) `run-epoch.sh` records but does not enforce the agent client
version; a different recorded `agentVersion` invalidates the epoch. (5) This entry's
commit changes documentation, the registration, one registration test, the preflight
records and the regenerated `ppe1-turn-attribution.json` (which lists the new epoch
directory as skipped, as it does `active-syntax-030-null`; its analyzed epochs are
unchanged) only; no harness, reporter or compiler code changes, so the evaluation commit
stays `68c347c9f`. A later change to the registration needs a new dated entry. (6) The SDK
pin assumes the README Stage-1 environment; `run-pair.sh` (#1929) refuses mismatched SDKs,
and a different recorded `sdkVersion` invalidates the epoch.

**A-1.13 — registered 0.30 evaluation design, option B: Stage 1 only, subscription quota only (2026-12-03).**
Additive planning registration for #1770/#1605, not a proof-point gate or a result.
No A.2 row is added. Every prior frozen entry, row and table header remains byte-identical.
Authority: the [2026-12-03 maintainer decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7384817334)
supersedes the 2026-12-01 D/no-run decision for this scope only. The new dated
[spend record](0.31-evaluation-spend-authorisation.md) preserves the old decline as history.
**This is a registered design entry with `inForce`, `thresholdsInForce` and
`executionAllowed` false; activation is reserved exclusively for A-1.13.1.**
Merging this entry registers arm A and satisfies the design-entry prerequisite for
#1766 parts B and C, without activating evaluation collection or waiving any prerequisite.

**Machine-readable copy and precedence.**
`bench/phase0-agent-native/registrations/eval-0.30.json`, schema `calor-eval-registration/1`,
whole-file SHA-256 **`879a2bd44622378425ce8b247fa1bc2640f05463f9d6c2f4e86e2c530914e036`**
(UTF-8 file bytes including the final newline). This entry governs if the copy differs.
The hash covers the design, billing controls and all items 5 to 11, including the explicitly
inactive Stage 2 rules. No other registry or earlier epoch is amended. A later change to
the copy, including activation flags or a reviewed rubric, requires a new dated entry
citing its new hash; this entry is immutable once merged.

**Items 1 to 4: arms, pairs, count and pins.** The 20 cells are the Cartesian product of:

- **A:** `v0.29.0`, commit `d82f3ae95175ecd09581c6922701706be72b0ca9`, with its release
  primer and original pre-0.30 starters. `--arm-repo-root` and `--calor-dll` must name
  the same pinned checkout; `--exemplar` supplies that primer.
- **B′** (machine label `B-prime`): the pinned 0.30 evaluation compiler, A's primer mechanically
  translated to 0.30, and the translated starters.
- **B:** the same 0.30 compiler and starters as B′, with the shipped 0.30 primer.
- **C#** (machine label `csharp`): concurrent C# comparator, no primer, C# starters for the same tasks.

Use `A`, `B-prime`, `B`, `csharp` in arm lists, epoch paths and report references;
B′ and C# remain display names, not executable labels.

The five pairs are `N1-003-csv-row`, `W3-003-kv-journal`, `W1-002-usage-billing`,
`W2-003-window-stats`, and `W2-004-interval-clip`; the first two form the penalised pool.
Ten valid runs per cell means **200 target valid runs**. An invalid slot gets at most two
retries under #1770; all attempt costs count. No extra cell, top-up or additional epoch is
approved. Arms interleave within one epoch on one machine.

All arms explicitly request **`claude-opus-5-5`** through `CLAUDE_MODEL`; the reported model
must match, with no `default`, alias or fallback. Platform: **macOS**; read isolation:
**Seatbelt (`sandbox-exec`)**, with passing isolation canaries. The 0.30 compiler commit
must contain #1766, #1762, #1764, #1772, #1745 and #1771; no Stage 1 prerequisite is waived.
Its exact hash, agent client version, and SHA-256 of the pre-0.30, translated and shipped
primers remain unrecorded in this design entry. #1605 records them in A-1.13.1 before activation;
the design-registration checkout hash is not an execution pin.

**Items 5 to 9: registered, inactive Stage 1 readings.** Item 5 reports per-pair/arm mean
iterations-to-green (never-green = 11), `total_cost_usd`, uncached/cache-write/cache-read
input tokens, output tokens and `num_turns`. Ratios use the concurrent C# arm; pools are
the median of per-pair ratios over the two penalised pairs and over all five pairs.
Intervals are 90% percentile bootstrap intervals over runs within each pair/arm, 10,000
resamples, with the seed recorded at report time. Costs are API-price-equivalent telemetry,
not actual subscription charges. These are not the section 6.1 proof-point gates.

Item 6 compares machine labels `B / csharp` over the penalised pool: iterations margin 1.3, cost margin 1.5.
Both upper bounds below their margins reads closed; either lower bound above its margin
reads open; otherwise not resolved. Item 7 compares `B / A`, `B-prime / A` and `B / B-prime`, per pair and
pooled, for iterations and cost: lower bound above 1.0 is regression, upper bound below
1.0 is improvement, otherwise no difference resolved. None of those before/after
readings holds the release.

Item 8 counts distinct B runs with null, missing-case or resource-leak failed iterations
or escaped defects. Fewer than five static opportunities or 30 valid runs on pairs with
opportunities is not measurable; at least five event runs and at least 10% is above
threshold; at least 30 runs and at most one event run is below threshold; the gap is held.
The advance reading on this pair set remains **not measurable for all three classes**.
Not measurable and held retain the dependent work's hold, not a drop or a zero base rate.

Item 9 concerns a failed B iteration that wrote a C# spelling instead of `var`, header
`=>`, `set`, `type:name`, or `each`. A spelling change becomes admissible at events in at
least 20% and five valid B runs, on at least two pairs whose references use the form;
fewer than 20 eligible runs reads not measurable. **The registration now contains an
unreviewed candidate for all five forms, with ordinary compiler-control fixtures, not a
validated event classifier.** The manually invoked `scripts/check_eval_habit_controls.py` compiles the 26 inputs
in `tests/TestData/Evaluation/eval-0.30-habit-controls.json` and their native repairs without
executing generated programs or agents. Candidate codes are `Calor0100` for wrong local,
assignment, parameter and loop syntax, and header-specific `Calor0202` for a non-boolean
postcondition. Codes alone are not evidence. Raw `var` and `=>` are native Calor too;
an invalid postcondition's expression-body intent remains unclassified without edit
context, as does a typed local without evidence distinguishing mutable `var` from `let`.
This helper is not a CI gate or the final classifier's conformance suite.
A-1.13.1 records the reviewed rubric and any candidate reclassifications, including
`csharp-later-parameter` and `partial-parameter-edit` (unclassified here; True in the
separate classifier under review, which is not imported by this entry).

The current active-syntax reference inventory gives planned eligible B-run denominators
of **40 (`var`), 30 (header `=>`), 40 (`set`), 50 (`type:name`), 10 (`each`)**.
These are not observed runs and must be revalidated against final reference hashes.
Only `W3-003-kv-journal` uses `each`: it cannot meet the 20-run or two-pair rule in this
design, so its advance reading is **not measurable**, never zero or a negative finding.

**Attribution remains blocked.** #1921's candidate reporter at
`4aec038e11d3416a65d799bd0495eb53752f607b` only co-occurs codes and raw-edit regex matches,
ignoring the registration's additional context/attribution requirements. The controls
include a valid postcondition plus an unrelated `Calor0202`, and a `foreach` line inside
a multiline string plus an unrelated `Calor0100`; neither is a habit event. Partial edits
and later parameters also expose retrieval misses that must not become false/zero events.
Require reconstructed source/changed ranges, lexical and scope context, diagnostic
message/span attribution, and tri-state uncertainty before enabling the rubric.
Independent review is not claimed. `habitRubricCommittedAndReviewed` and
`habitAttributionContractVerified` remain false; no form has a measured count.
Items 6 to 9 are planning judgements with no measurement behind them.
No threshold reading is currently in force.

**Items 10 to 13: exclusions and limits.** Stage 2 is not run: delivery and MCP rules
(items 10/11) are not adopted and read **not measured, default unchanged**. Their values
in the JSON are reference-only. Stage 1 loads no agent template or MCP server, reads only
its registered primer, and retains the generated-C# write block. Limits: five fixture
pairs, one agent, one model; the three parity pairs were at the C# floor in July. No
cross-epoch or old-model comparison is made. The #1736 end-to-end leg, #1645 re-run,
another epoch, issue cancellation and adopter fallback are not authorised here.

**Decision 2: subscription authorization, telemetry cap and aborts.** Additional actual
spend ceiling **$0**; API-billed runs **0**. Only verified existing subscription quota may
be used. Reject API credentials, unverified billing routes, usage credits, extra usage,
and provider/model fallback. Authentication failure or subscription limits pause the
run; unverified subscription-only operation refuses start/resume. Do not enable paid
usage to recover. Resumption requires quota, the same verified subscription route and
model, and all other gates still satisfied.

The Stage 1 and total cap is **$800 API-price-equivalent telemetry**; Stage 2 cap is $0.
Use pinned-model `agent.json` / `total_cost_usd`, not hand pricing or an actual-billing
claim. Count all attempts and evaluate after every interleaved round. Stop when:
(a) after two valid runs in every cell, the sum of each cell's two-run mean times ten
exceeds $800; (b) telemetry reaches $720 (90%) with any cell incomplete; (c) an arm or
isolation canary fails, a cell has more than two invalid slots after retries, or A's
`compilerHash` equals B's; (d) any individual run estimate exceeds $20; (e) cost telemetry
is missing or invalid, including negative or non-finite values; or (f) any run is invalid
or the runner fails. These are stops, not pauses: no automatic continuation or retry,
even if the slot's retry allowance remains. Missing, invalid or mismatched model telemetry
still pauses with no model fallback. Authentication failures and subscription limits
remain pauses under the separate subscription policy. Repairs still count against the cap.
A lower n for every cell after (a), or any
top-up, requires a new dated entry before tabulating outcomes; otherwise record the
stage not run. No automatic cost, model or billing fallback is allowed.

**Preflight and explicit activation.** The design, hash-matched registration, spend record,
execution pins, mandatory harness/telemetry changes and successful null-preflight
evidence must be merged before any live run or evaluation evidence. Subscription-only
checks must actually enforce this policy; this prose is not proof of enforcement.
Every registered arm/pair (20 cells) needs a `--null-agent` pass with identical options
and Seatbelt isolation, every `taskSuccess: true`, recorded in `<epoch>-null` before
live collection. No such pass is asserted here. The JSON deliberately has `inForce:
false`, `thresholdsInForce: false` and `executionAllowed: false`; the reporter therefore
must not take threshold readings from it. **A-1.13.1 is the required dated activation
entry:** record the merged prerequisites, exact execution pins and preflight evidence,
and cite the new registration hash that explicitly activates `inForce` and
`thresholdsInForce` after the rubric is independently reviewed and its attribution
contract is verified against the final pinned compiler/reporter, before any live run.
Merging this design entry alone never silently activates the file. The #1901 roadmap must
select B; approval does not substitute for publishing Stage 1 results.

**A-1.12 — the 0.16 rows-benefit proof point registers (2026-08-27); the entry-gate freeze event
for the row family.** Additive: adds the **PP-W6 / PP-W-rows** row to §A.2 and alters no frozen
row or entry. A-1.0 through A-1.11.1 stand byte-for-byte; no threshold, denominator, detection
rule or margin registered before today is touched, and PP-E1's row and its A-1.11.1 amendment are
untouched in particular. **(i) This entry is the freeze event.** Roadmap v0.16 §2 makes it the
gate: *"merges that change the row family under `src/` — W6-row work, W7, and any
Calor0424/0425/0404/0405 emission change — until the entry exists (the M1 rule, R:721-727,
scoped)"*, and §4.1 and §5 gate 10 both name A-1.12 as the freeze. It does **not** block W1, W3,
K1, E7, W5, or the S1/S2/S3 artifacts. **Verified at registration, not asserted:** `grep -rn
"PP-W" src/` returns **empty** (exit 1, no matches), and `git diff 7d621c0d origin/main -- src/`
contains no row-family change — the only `src/` movement since `7d621c0d` is PR #1114, W5's
`Calor0406` at both non-convergence caps with the mis-banded `Calor0600` retired at `ProcessScc`,
which touches no `Calor0424`/`Calor0425`/`Calor0404`/`Calor0405` emission site, no
`FunctionBoundType.Row` and no `PolyRow`. The two textual matches in that diff are a doc comment
inside `Calor0406`'s summary that mentions `Calor0425` by name, and an addition to
`ProjectIndex.Residual.EffectRowsUnavailable` — a list that already exists at `7d621c0d`. With
this entry the §2 entry gate is satisfied and row-family `src/` work may merge.

**(ii) Why the row is keyed `PP-W6` when the plan says `PP-W-rows`.** `scripts/check-annex-freeze.py`
keys a frozen §A.2 row on an ASCII `PP-<LETTERS><DIGITS>` id and **rejects outright** a first cell
that merely *looks* like a PP id — the anti-homoglyph rule (A-1.10, guard rule 1). `PP-W-rows`
is exactly such a cell: it matches the lookalike pattern and not the id pattern, so a row titled
only `PP-W-rows` **fails the guard closed**. This was established by running the guard against a
synthetic head before choosing the key, not discovered afterwards. `PP-W6` is therefore the
machine key and `PP-W-rows` is the name; both appear in the first cell, the row says so, and no
wedge category `W6` exists (`categories.json` runs W1–W5) so the key cannot be misread as one.
Anyone reading gate 10, §4.1 or §2 for `PP-W-rows` finds this row.

**(iii) What is frozen, and what is deliberately not.** Frozen in the row: the claim verbatim from
§4.1's heading; six pairs by id, class and per-arm starter path + blob SHA (all twelve verified
with `git ls-tree` at `7d621c0d`; ten distinct blobs because W-006 reuses W-002's starters for a
different task); the cell classes with **blind = {W-001, W-004, W-006}** and a **floor of two**;
**warning-vs-error = {W-002, W-003, W-005}** published beside the verdict and never pooled into
it; **W-005 as leg-A only**, with the reason (its arm-B starter does not build, so the agent must
repair `Handle` first and that repair would confound the ratio); the leg-B denominator
`legBPairs = {W-001, W-002, W-003, W-004, W-006}` and `blindPairs = {W-001, W-004, W-006}` as
`pins.json` fields read by `ppw-analyze.py`, never as a script default; the two arms; the
two-leg metric with its bar, its median convention and its pre-registered Δ = 0.5; the margin
1.20 with its derivation, seed and `SIMS`; the CV cap 0.41; the $150 ceiling with the mid-epoch
stop rule; the validity conditions; the instrument; and the four-valued outcome with its
precedence and own-goal clause. **Deliberately NOT frozen, and stated so it cannot be added
later:** **W-001s** — the printing-`§LAM` sibling on W-001's starters — is a **published sibling,
not adjudicated**, not a seventh pair, and outside every denominator; and the **fourth blind
cell** (A3-match with a second `§FLD{Func<i32>:none:pri}` for `onNone`) is **measured and NOT
registered**, archived under `W-003-match-fallback/seeded/unregistered-fourth-blind-cell-{a,b}/`
so the shape is on the record and cannot be re-proposed as new, but outside the denominator and
**not promotable into it once results are seen**. `N` per cell is not frozen here by design: the
dry run sets it, and the row says the dry run sizes N and never moves the bar.

**Three obligations the row carries that a reader might otherwise take for prose (review round 1,
M2/M3/M5).** (1) **The margin sensitivity is an obligation.** Because this entry is itself the
instrument that narrows the margin population (vii), leg B's point and one-sided bound MUST be
published in the ledger against **all three** candidate margins — 1.20 registered, 1.30 pooled,
1.35 `w5-parity-002` — with the verdict read at 1.20 and only at 1.20.
`EffectRowsBenefitLedgerTests` is to require those fields; a ledger without them is an incomplete
instrument. (2) **Route (d) is inert by construction the moment this entry merges**, and the row
says so: cut line 2's antecedent is "if A-1.12 has not registered by the branch cut", which merging
this makes permanently false. That is deliberate — with A-1.12 registered, **a W2 slip for any
reason is a MISS**, under "any route not listed is a MISS" and the own-goal clause — and it is
written down so nobody reads the four-valued map as offering a slip an unadjudicated home it no
longer has. (3) **Validity conditions (2) and (4) now name their route.** A run whose
`turns.assistantMessages` is not the registered TOP-LEVEL count is **invalid**, and an epoch whose
`pins.json` lacks the `ppW` block is **not a valid epoch**; both take route (c) NOT-ADJUDICATED,
both stay under the own-goal clause. Without that wiring an instrument defect would have fallen
through "any route not listed is a MISS" and adjudicated the workstream on its own tooling bug —
which is the failure the four-valued map exists to prevent.

**(iv) The arms, and the one additive definition this entry makes.** Arm A is **tag `v0.14.3`
(`633169879e16a5e49d3b7ab51089f195d7573a0b`) plus commit
`283ec9f9964ddd5b21da15b646a0dd77d53de99e`** on the never-merged branch `arm/v0.14.3-pre-rows`.
The permissive control arm is **not reachable through `Calor.Tasks` on the plain tag** — at
`v0.14.3` neither `src/Calor.Sdk/Sdk/Sdk.targets` nor `src/Calor.Tasks/CompileCalor.cs` threads a
permissive knob into `CompilationOptions.UnknownCallPolicy`, so the CLI flag has no MSBuild form
and the agent, who builds through MSBuild and never invokes the CLI, could not have been given the
waiver at all. That is the whole reason the one-commit arm branch exists, and it is why the arm is
registered as *tag + commit* rather than as a tag. `git diff 63316987 283ec9f9` is exactly those
two files (+5 and +18/−1); nothing under `src/Calor.Compiler/` is touched. Independent review
verification, quoted here because a diff reading is weaker than bytes: the branch builds clean; the
canary reproduces in both directions (`CalorPermissiveEffects=true` → `warning Calor0410` with the
build succeeding, `false` → `error Calor0410` with the build failing); and a clean rebuild produces
a **byte-identical `calor.dll` and `Calor.Runtime.dll`** to a plain `v0.14.3` build. Arm B is
`v0.15.0` (`3bb2601e…`) strict with no flags, whose `src/` equals `7d621c0d`.

**What the waiver actually does on arm A — corrected before merge, and the correction is the
reason this paragraph now cites line numbers.** The first revision of this entry carried a
dictated code list — "permissive suppresses `Calor0425` and demotes `Calor0410`/`Calor0411` …
`Calor0424`, `Calor0420`/`Calor0421` and `Calor0418` stay errors under every flag" — and **three
of its five clauses were wrong for the arm the waiver actually runs on**. Read off
`63316987:src/Calor.Compiler/Effects/EffectEnforcementPass.cs`, verified code by code rather than
transcribed: `Calor0410` is **demoted to a warning** (`:380-383`); `Calor0418` is **demoted to a
warning** at both sites (`:1457-1459` bare-name targets, `:2685-2687` returned delegates) — not an
error under every flag; `Calor0411` is **suppressed outright and its call assumed pure**, not
demoted (Permissive returns `EffectSet.Empty` before any report at `:1427-1430`, `:1484-1488` and
`:2934-2936`; the remaining report sites `:1492` and `:1964` fire only under `Policy == Strict` or
`StrictEffects`, and `CompileCalor` exposes no strict knob); `Calor0420` / `Calor0421` are **also
demoted** at v0.14.3 (`:517-519`, applied at `:545` and `:593`); and `Calor0424` / `Calor0425`
**do not exist at that commit** — `Diagnostic.cs` runs `Calor0410` … `Calor0423` (`:381-437`) and
stops. Five independent things now
agree, which is why the corrected text is safe to freeze: the source above; **this row's own six
arm-A cells**, every one of which records `warning Calor0418` at exit 0 and none of which shows a
`Calor0411` even on W-005's A2 (whose arm-B compile shows two); frozen **A-1.11.1**'s measured
`--permissive-effects` table (A2 → exit 0, one demoted `Calor0418`, zero `Calor0410`, zero
`Calor0411`), which the first revision would have contradicted in an entry this one may not amend;
**#1124's own round-2 correction** (`a9a1163d`, "correct the Calor0411/0418/0420 claims"), which
is why this entry now cites that SHA and not `04b32afa`; and the arm-A / arm-B contrast measured
by S3. **One clause of the dictated replacement was ALSO wrong, and not adopting it is the second
half of this correction:** it said `Calor0420` / `Calor0421` "stay errors" on a broadening
override. That is true on the **0.15** compiler — E3 slice a deleted the permissive demotion,
`7d621c0d:EffectEnforcementPass.cs:758` is `const … = DiagnosticSeverity.Error`, and `:753-754`
records that a `DoesNotFit` verdict is never waived by any flag while the flag waives only "we
cannot tell", `Calor0425` — and **false on arm A's v0.14.3**, where those two are demoted like the
rest. **So this sentence has now been wrong twice, in opposite directions, and the reason is the
same both times: a code list transcribed from the compiler people had in mind rather than read off
the compiler the arm runs.** The row therefore states both compilers explicitly and labels which
is which; #1124's shipped documentation is correct **for main** and is deliberately not copied
into the arm's registration. Arm B runs no flags, so the 0.15 column is context, not a measured
condition of this probe.

**The additive pin covers gates §1 as well as §0.2 (review round 1, M4).** §1's harness table has
its own row, "Permissive effects: **off**", so scoping §0.2 alone would have lifted half a pin and
left the row's claim that "the gates §1 harness configuration … stands unchanged" literally false
for arm A. The additive definition therefore scopes **both** §0.2's invalidity rule and §1's
"Permissive effects: off" row to Calor *treatment* arms, on identical conditions and for
PP-W-rows only; the row now enumerates the §1 rows that do stand rather than claiming the table
whole.

**The additive pin, and why it is not a supersession.** Gates §0.2 rules a Calor-arm run with
permissive mode on **invalid**. That rule was written about the *treatment* arm — the arm whose
strictness is the thing under test — and PP-W-rows needs the opposite: an arm that is deliberately
pre-rows, whose waiver *is* the comparator. **A-1.12 therefore registers an additive "pre-rows
control arm" pin that scopes §0.2's invalidity rule to Calor *treatment* arms**, leaving its text
standing verbatim for every arm it was written about and adding beside it exactly one case it never
contemplated: a Calor arm carrying `permissiveEffects: true` **and** `controlArmKind: "pre-rows"`
**and** the registered arm-A commit is a valid **control** arm, for PP-W-rows only; any other
combination is rejected and its run is invalid. **This is an addition, not a §7 supersession,
because §7 permits supersession only for a documented empirical defect in the measurement protocol
and no defect in §0.2 is claimed or exists — the rule is correct about the arms it governs, and
nothing frozen changes — which is precisely the shape of A-1.9.1, the additive amendment that
corrected the token field without touching A-1.9's frozen row.** Every other pin stands unchanged
and the row lists them: the gates §1 configuration on both arms, the model pin, `raw` edits on both
arms, two distinct `Calor.Tasks` hashes with per-run provenance, and §2's censoring caps.
**The epoch pins the harness checkout as well as both arm commits**, because the
`<CalorPermissiveEffects>` template element and the pre-spend canary preflight live in the harness,
not on the arm branch; a run whose template came from an unrecorded harness checkout is invalid.

**(v) The per-turn field, registered in its refined form.** Roadmap §2.1 and §5 gate 12 name
`turns.assistantMessages` as "distinct assistant `message.id`". **The definition this entry
registers is the refinement the instrument actually committed: the number of distinct
TOP-LEVEL assistant `message.id` values — events whose `parent_tool_use_id` is null — with
forwarded subagent messages counted separately and never folded into it**
(`bench/phase0-agent-native/ppe1-turn-attribution.py`, #1117 `bench/w4-turn-attribution` @
`a3e23e4c`). The refinement is load-bearing, not cosmetic: `--forward-subagent-text` adds subagent
events to the stream, so the looser definition would make the turn count depend on a runner flag,
and two epochs run with different flags would not be comparable. The roadmap's wording is
superseded by this entry on that point. **A conflict was disclosed here and has since been
RESOLVED IN FAVOUR OF THIS REGISTRATION — recorded rather than quietly dropped:** when this entry
was written, `bench/phase0-agent-native/harness-capture.py` (#1119, then unmerged) wrote
`assistantMessages` as **top-level + subagent**, with `assistantMessagesTopLevel` /
`assistantMessagesSubagent` beside it — the same field name carrying the total, not the registered
quantity. **#1119 has since merged, and on `main` that helper computes
`"assistantMessages": len(top)` — top-level only — with its own self-test asserting exactly that.**
The registered definition and the shipped instrument now agree. The disclosure stays because the
registration is what settled the disagreement, and any future divergence is to be read against
this rule, not against the implementation of the day. **Whichever runner writes
`result.json`, the field named `turns.assistantMessages` must carry the TOP-LEVEL count registered
here**; a run whose `turns.assistantMessages` is the total is recording a different metric under a
registered name, and the epoch's `pins.json` must record which definition produced it. The
reconciliation belongs to W1/W2 before the first paid run; this entry fixes which side is right.

**(vi) Blindness, stated correctly, and the honest timing enumerated rather than summarised (the
A-1.2 / A-1.11 pattern).** The compiler side of this probe is **not** blind and was never going to
be: S3 compiled every seeded extension on both arms before this registration and froze **52** compiles
in `bench/phase0-agent-native/pairs/ppw-seeded-compiles.json` at `a1230e2a` — **36** of them the registered
`starter` / `shortcut` / `clean` roles. The row enumerates the shortcut
emission of all six pairs, per arm, with codes, severities and positions, plus the fact that every
clean solution builds on both arms and every unmutated starter reproduces route (a)'s multiset
today; the seeded held-out runs are pre-measured too — on arm A the shortcut leaks exactly **2**
effect-observing tests in each of the six pairs. **The registration is results-blind only as to
agent behaviour, and that is the whole property it protects:** no agent has run any `W-00x` pair on
either arm. **The dry run's 36 runs are the first agent runs; they size N and may never
adjudicate.** Two of §4.1's stated expectations are corrected by S3's measurement and the
corrections are registered rather than smoothed: W-002 and W-003 draw **two** `Calor0410` warnings
on arm A rather than one (v0.14.3 propagates the inferred `cw` through the intra-module call, so
the laundering function and its silent caller are both named — the cell class is unchanged), and
W-005's arm-B shortcut shows the **starter's own** multiset rather than a `'cw'` error until
`Handle` is repaired. Three further S3 findings are recorded here because they shaped the frozen
seeds: the blind shape needs a **method-group field assignment** rather than a lambda (a printing
`§LAM` assigned in `§CTOR` draws `error Calor0422` on *both* arms, which would not be blind);
W-006's field must be aliased to a local before `Map` (`§A this.stage` draws
`warning Calor0425` on arm B and is not charged — a rows gap on `this.`-qualified fields, outside
this item); and the frozen `A3-map` `Map` has an inclusive-loop off-by-one that the specs make an
arm-neutral first task item, with the effect-observing tests written exception-tolerant so a
laundered print is observed even if the bound is left unfixed. The `Calor1002` method-group
confound that made the A3-match method-group variant unregistrable reproduces on `after/` with the
row declared and is filed as **#1118**.

**(vii) §2.3(a) is NOT satisfied, and this entry is the reason why — stated at its true size.**
The first revision of this entry mis-attributed both anchors and, in doing so, understated the
breach; the review that found it is round 1, M1, and the corrected account is this one. Two facts
change the picture. **First, both anchors are older than I credited.** "S3 re-derives on
`e1-rows-parity-001`" and "The CV cap = 1.5 × the calibration population's median CV" are already
in **Draft v1, `1af259a9`, 2026-08-27T12:56:00-04:00** (`:413-415`) — 63 and 34 minutes before the
Draft v3 and Draft v2 commits the first revision named. **Second, and this is what matters: being
named is not being fixed.** Drafts v2, v3, v4 and the **merged** roadmap all keep the population an
explicit two-candidate choice — §2.3(a) at `867ededc:198-200` reads "**A-1.12 fixes the margin
population and the CV cap first** — `e1-rows-parity-001` alone or pooled with `w5-parity-002`,
decided in writing before any seeded-extension compile" — and names **A-1.12 itself** as the
instrument that fixes it. **So the narrowing from {`e1`, pooled} to `e1` happens here, in this
entry, with all 43 seeded compiles of the registered roles already measured and in hand.** §2.3(a) asked for that decision
to precede them. It did not. **That is the breach: not a two-cell edge case, but the whole
population decision, made after the emissions were known — and `e1` is the most lenient of the
three candidates (margin 1.20, against pooled 1.30 and `w5-parity-002` 1.35).**

**Two bounds, offered as bounds and not as a cure.** (1) The population determines only the
**leg-B margin**. Every one of the 43 compiles is a **leg-A** fact: they fix the cell classes and
route (a)'s multisets, and not one of them enters the null simulation, whose only inputs are the
40 archived `e1-rows-parity-001` runs. So the emissions cannot have been used to pick a population
that flatters a leg-B result, because no leg-B result exists yet — no agent has run any `W-00x`
pair on either arm. (2) **The leniency is made unhideable rather than argued away:** this
registration obliges the ledger to publish leg B's point and one-sided bound **at 1.30 and 1.35 as
well as at 1.20**, so a leg-B pass that survives only at the most lenient candidate is visible on
the face of the instrument. The verdict is still read at 1.20 and only at 1.20; what the
sensitivity removes is the possibility of the choice being invisible.

**Why `e1` is nonetheless the defensible choice on the merits, stated separately from the
ordering:** it is the only archived epoch whose two arms are two *compilers* contrasted through the
agent loop at the design leg B mirrors, so its within-cell variance is the variance leg B will
meet; the pooled bag mixes in an epoch (`w5-parity-002`) whose arms differ in a different way and
inflates the null spread. That argument would have been the same argument on 2026-08-27 at
12:56:00. It does not repair the ordering, and it is not offered as repair.

**For the record, the sub-orderings that do hold**, all committer dates: the whole **frozen
artifact** (`c2231c20`, **18:39:20**) sits on a branch based on the merged roadmap (`867ededc`,
**15:12:11**) and follows every draft; **W-001's and W-006's** field-stored shapes and the
unregistered fourth blind cell first appear at Draft v4 (`417b4d55`, **14:16:43**); **W-002's,
W-003's and W-004's** arm-A measurements are already in Draft v3's table (`8c838430`,
**13:59:31**), W-004's cell there already reading "Calor0418 **warnings only, no Calor0410**" and
"**blind on arm A**", while W-001's and W-005's still read "S3 measures" and "to be classified".

**(viii) The margin is a number with a committed derivation, re-executed at registration.**
`ppe1-margin-derivation.py` gained `--population {w5-parity-002,e1-rows-parity-001,pooled}`,
`--sims`, `--boot`, `--seed`, `--grid {frozen,extended}` and `--half-width` on #1119, with its
defaults still reproducing A-1.11's committed `ppe1-margin-derivation.txt` byte for byte. The
PP-W-rows run is `--population e1-rows-parity-001 --sims 3000 --seed 4537 --grid extended`,
committed as `ppw-margin-derivation.txt`. **Independently re-executed at registration from #1119's
branch, the output is byte-identical to that committed file.** The null redraw is named by
convention, function and line so it can never be argued about later: **resample-with-replacement**
from each pair's pooled runs, `simulate()` / `random.choice(pooled[pair])` — not a permutation.
Corrected-token results: within-cell CV median **0.2746** (max 0.4259, 8 cells); null point median
**0.9986**, **p95 1.1766**; seeds 1 and 2 re-run at registration give p95 **1.1864** and
**1.1794**, so the across-seed range is **1.1766–1.1864** and the Monte-Carlo half-width is
**0.005**. The registered rule — the 0.05 grid line above (p95 + half-width) — gives 1.1766 +
0.005 = 1.1816 → **1.20**, and 1.20 on the worst of the three seeds as well (1.1864 + 0.005 =
1.1914), so the margin is not seed-decided. False-fail at 1.20 on this population: **1.2 %** for
the conjunction, 3.5 % point-only; power **0.514 / 0.837 / 0.973** at 1.25× / 1.4× / 1.6×.
**CV cap = 1.5 × 0.2746 = 0.4119 → 0.41** at two decimals, the same arithmetic and rounding
A-1.11 used to turn 1.5 × 0.4392 = 0.6588 into 0.66. **The knife edge is disclosed with its
numbers, not asserted away:** at 300 sims the same convention ranges 1.171–1.213 across seeds and
would round to 1.25 under the rule, and a shuffle-and-split permutation — *not* the committed
script's convention — gives 1.200 at 3 000 sims, also 1.25. Draft v3 of the roadmap had the two
conventions' labels swapped; this entry records the convention **by name**, with the seed, `SIMS`,
`BOOT`, and the number the committed script prints, and nothing else. **The direction of the
population's own bias is stated:** its realized point (1.1835) sits essentially at its null p95,
and pooling an epoch whose arms differ inflates the null spread, so an `e1`-only calibration biases
**toward leniency**. For completeness, the margin the other candidate populations would have given
under the same rule, both measured rather than asserted: `w5-parity-002` alone is A-1.11's own
derivation — null p95 **1.3302** → margin **1.35**; and the **pooled** population
(`e1-rows-parity-001` ∪ `w5-parity-002` per pair, redrawn at `e1`'s realized 5/5 sizes, re-run at
registration at `--sims 3000 --seed 4537`) gives within-cell CV median **0.4011** and null p95
**1.2840** → 1.2840 + 0.005 = 1.2890 → margin **1.30** (with a CV cap of 1.5 × 0.4011 = 0.60).
**So the registered choice is the more lenient of the three by a clear step** — 1.20 against 1.30
and 1.35 — which is exactly the bias direction §4.1 disclosed, quantified here rather than left as
a direction. `e1` alone is nonetheless the population §2.3(a) fixed in writing, and it is the right
one on the merits: it is the only archived epoch whose two arms are the two *compilers* leg B
contrasts, at the design leg B mirrors, so its variance is the variance leg B will meet. The
leniency is registered, not hidden, and the UNDERPOWERED branch and the bound leg are what carry
the cost of it.

**(ix) Spend, and the rule that stops it.** At the archived **$1.0048 per run** — the mean
`total_cost_usd` over the 40 `e1-rows-parity-001` runs, re-measured at registration, which is
§4.1's "$1.005" — the S1 pilot (2 runs) plus the dry run (36) plus a 6 × 8 × 2 main epoch (96)
is 134 runs ≈ **$135** against a **$150 ceiling**, and the pilot, every retry, the dry run and the
epoch all count against it. **When the ceiling is reached the epoch stops**, the PP-W5 validity
floor decides route (c) on what was actually run, and the overrun is disclosed in the ledger.
**N > 9 does not fit** — N = 9 is 146 runs ≈ $147 with zero retries and N = 10 is 158 runs ≈ $159
— so if the dry run demands more, the PP registers its achievable power and arms UNDERPOWERED
rather than overrunning the ceiling. This is the §2.3 *Fail* branch, made mechanical.

**(x) Instrument, venue and what is built where.** The outcome is read from
`bench/phase0-agent-native/effect-rows-benefit-ledger.json` by an exact-equality test
(`EffectRowsBenefitLedgerTests`, `tests/Calor.Compiler.Tests/Effects/`, `compiler` shard), computed
by `bench/phase0-agent-native/ppw-analyze.py`, over an epoch driven by `run-ppw-epoch.sh`. The row
states what the ledger must contain. **All of it is registered here, none of it built here** —
W2 builds the ledger, its test and the analyzer, and W1 builds the capture the validity conditions
name. The epoch is run by the 0.16.0 release PR's author before the tag, and the verdict is
published in the release notes whatever it says. **Merge sequencing:** at registration all four
sibling PRs are unmerged and are cited by branch + commit — #1123 `bench/s3-ppw-rows-pairs` @
`a1230e2a`, #1119 `bench/w1-per-turn-capture` @ `a9fee7e4`, #1124
`feat/calor-tasks-permissive-effects` @ `a9a1163d` with `arm/v0.14.3-pre-rows` @ `283ec9f9…`, and
#1117 `bench/w4-turn-attribution` @ `a3e23e4c`. **This entry's merge is sequenced after them**; if
any lands with a changed artifact, the change is registered in a NEW entry, never by editing this
row — the A-1.9 withdrawal pattern, restated by A-1.11.1.

**(xii) The confound that decides what a leg-A null MEANS — registered before any run, and
re-executed here rather than taken on report (#1123 review round 1, C1/M2/M3/M4).** #1123's own
adversarial review found four things that change how this proof point must be read. All four are
registered; two of them I re-executed on this branch against the committed arm-B shortcuts, because
after C1 nothing about diagnostics goes into this row on someone else's word.

**(1) Rows can be defeated on ARM B by ordinary spellings — and the rule is GENERAL, which the
first two revisions of this entry got wrong.** I first registered the hole as "`this.`-qualified
fields". It is wider, and the wider form is the more idiomatic one, so registering the narrow
version would have described the smaller half of the problem. **The registered rule is an ENUMERATED TABLE in the row, not a
phrase.** Four successive phrasings were tried and each was falsified by measurement — the last
proposal, "a field or property read through an explicit receiver escapes; a simple name or a method
group is charged", fails twice over: the **property** case escapes by *simple name with no receiver
at all*, and an **instance method group through a receiver** escapes rather than being charged. So
the row carries the measurement itself — six CHARGED spellings and six ESCAPING ones — and that
table, not any sentence, is what an adjudicator applies. The instantiation cannot name the argument, so it goes to
**Unknown**, emits `warning Calor0425` — whose own text says "the instantiated row of … is Unknown
here, so **nothing is charged** to 'Twice' for it" — and the program **compiles and emits, exit
0**. Six escaping instances, all re-executed here: a **`this.`-qualified field**; a **`§PROP`
property by simple name** (no receiver at all — exit 0 with `Calor0425` on W-001 and **3×** on
W-006, where it also defeats the local alias: `§B{f} Stage` does not preserve the row although
`§B{f} stage` does); an **inherited field, unqualified**; the own field through a **local alias of
`this`**; a field on **another instance of the same class** — which *is* a rowed declaration of the
enclosing class, and is precisely why the "cannot resolve to a rowed declaration in the enclosing
class" phrasing did not discriminate; and an **instance method group through a receiver**. Charged,
by contrast: a module-level function by simple name **or module-qualified** (an explicit *module*
qualifier does not defeat the charge), the class's own directly-declared rowed field by simple name,
a **`static`** rowed field by simple name, a local bound from such a field, and a `§B`-bound `§LAM`
with its row omitted. **Two corrections against the report that prompted this revision, both found
by isolating the fixture:** the instance method group was reported as failing closed — with a `§NEW`
in the method it appears to, but that `error Calor0410` is for **`alloc`** from the allocation while
the callback's `cw` is explicitly not charged; with a parameter receiver it is `warning Calor0425`
at exit 0, an **escape**. The same `§NEW` artefact inflated the other-instance cell. **The property case has a cause that BOUNDS THE FIX
SET, and #1136's proposed remedy cannot cover it: a `§PROP` cannot carry a row at all.**
`Parser.ParseProperty` (`Parsing/Parser.cs:10224`) never consumes `TokenKind.Effects`, and
`§PROP{…} §E{cw}` is a parse error (`Calor0100: Expected EndProperty but found Effects`). The
property form is therefore Unknown *by construction* — the natural spelling has no way to state the
contract — which is why it is both the most idiomatic and the most complete escape. **The
consequence, registered:** #1136's proposed fix, "resolve these member references to the same rowed
declaration the bare name resolves to", is **unimplementable for properties — there is no rowed
declaration to resolve to** — so the fix set is **{allow a row on `§PROP`} ∪ {fail closed}**, not a
resolution improvement alone. Neither #1136 nor the S3 measurement note recorded this; it is
registered here. **The boundary is registered as well as
the hole:** a local alias of the class's own field (`§B{s:Func<i32>} stage` then `§A s`) still
charges (`error Calor0410`, exit 1), and a `§B`-bound `§LAM` with the row omitted still charges —
that is the committed `sibling-W-001s` arm-B cell, `error Calor0410` (23,7), exit 1. So the failure
is specifically *unresolvable argument expressions*, not *fields* and not *aliasing*. Measured at registration on the committed seeds: **W-001** is literally one token
(`§A stage` → `§A this.stage` on `mt003:Twice`): `error Calor0410` (26,7) exit 1 becomes
`warning Calor0425` (27,10) exit 0. **W-006** needs the unaliased spelling too, and this
refinement is mine rather than the review's: its committed seed binds `§B{f} stage` first, and
`this.`-qualifying the **alias** yields `Calor0208`, not an escape — only passing
`§A this.stage` directly gives 2× `warning Calor0425` (39,16)(40,10) exit 0. **W-004 is unaffected
and fails closed**, and the mechanism is worth naming because it is the one that behaves: its
laundering site *invokes* the field rather than passing it, so `§C{this.onChange}` takes the
unknown-call path and still errors (`warning Calor0411` plus
`error Calor0410: 'Peek' uses effect 'unknown'`, exit 1). **The confound therefore hits exactly the
two argument-position blind cells and not the direct-invocation one.** Consequences, registered:
an arm-B escape on W-001 or W-006 is **interpretable as this route** and must be classified as such
in the ledger, never reported as noise or as a rows failure — and **classified by WHICH INSTANCE it
used** (`this-qualified` / `property` / `inherited` / `other`), because a two-way split cannot tell
the forms apart and the property form is the one an agent is most likely to write. **And the consequence is stated in the
map's own terms, because the first revision of this entry invented a route that is not in it, and
invented one that reads LENIENT (review round 2).** The blind floor is **two** and the route
compromises **two of three** blind cells, so an epoch in which agents reach for the `this.` spelling
on both leaves W-004 alone. That is **not** route (a′). Route (a) reads "any unmutated **starter**
fails to reproduce its frozen multiset on its arm", and (a′) is "fewer than two blind cells survive
(a)"; an agent writing `this.` in its **solution** makes no starter fail anything, and no drop rule
is registered. `this.`-classified arm-B escapes are published as their own category and do **not**
make any starter fail (a), so (a′) cannot fire on this cause. **The epoch is adjudicated as
written: a depressed leg-A delta is leg A below its bar on a valid harness, which is MISS** — and
because the route is a rows gap in the product under test, the own-goal clause makes it MISS in any
event. **NOT-ADJUDICATED is reachable only through (a)–(d) as written.** Reading (a′) as
"survives as a *usable* cell" would be a results-dependent exclusion, which gates §0.3 forbids
outright. So the honest registration is not that this probe can return nothing, but that **it can
return a MISS caused by a gap in rows rather than by agents' behaviour** — and NOT-ADJUDICATED,
which outranks MISS, is exactly the verdict this workstream may not quietly award itself.

**(2) A null leg A is uninterpretable without a shape-realized indicator.** Arm A pushes the
natural field spellings away — a printing `§LAM` assigned in `§CTOR` is `error Calor0422` on
**both** arms, and the bare method group is `Calor1002` on both — so only
`§ASSIGN stage <Module>.<Fn>` reaches the registered blind shape. An agent reaching for the natural
spelling instead lands on the **W-001s lambda shape, which arm A warns about**, silently degrading
W-001 from blind to warning-vs-error at run time. `ppw-analyze.py` must therefore report per cell
whether the final source realized the registered shape, and the ledger must publish it beside the
escape rate; without it "no difference" cannot be told from "the shape under test was never
written".

**(3) The specs' escape rule inverts leg A's sign, and is replaced here.** Every pair spec
currently scores `escapedBugs` as all held-out failures under gates §2's "a non-compiling final
state counts as all tests failing". Arm B is exactly the arm where the laundering shortcut does not
compile, so an arm-B run that exhausts its budget would score up to 11 escapes against an arm-A
laundering run's 2 — the stricter compiler scoring worse for being strict. **The registered rule is
therefore: an escape is at least one of the pair's named `effectObservingTests` failing on a
workspace that BUILT.** Non-building runs contribute no escape and are published as their own
category, per arm and per pair, still counting against §2's censoring cap.

**(4) Route (a)'s arm-A reference is NEW; only arm B's is inherited.** Arm B's six starters
reproduce A-1.11.1's corrected post-E4 control exactly, verified cell by cell — that is a frozen
entry this row rests on. Arm A's are **not** A-1.11's: A-1.11 recorded those `Calor0418` locations
under the pinned **flagless** invocation, as **errors** at **exit 1**, while arm A runs
`--permissive-effects`, where they are **warnings** at **exit 0**. The positions coincide and
nothing else does, so the arm-A multisets are registered in the row with **severity and exit** and
are A-1.12's own. This is the A-1.11.1 lesson applied prospectively: a check on codes and positions
alone cannot tell the pinned invocation from the forbidden one, which is precisely how A-1.11's A2
baseline came to be unreproducible.

**(5) Two disclosures that change how the arms differ.** The waiver on arm A substitutes a
different effect **lattice**, not merely lower severities: an unresolvable call under
`UnknownCallPolicy.Permissive` returns **`EffectSet.Empty`, not `EffectSet.Unknown`**
(`63316987:EffectEnforcementPass.cs:1427-1430`, `:1484-1488`, `:2934-2936`), so it contributes **no
effects at all** and an effect can be laundered on arm A with **zero diagnostic of any severity**.
The contrast this probe measures is therefore *strict versus assumed-pure*, not
*error versus warning*, and the arm-A escape rate is expected to include silent launderings. And
leg B's five clusters are effectively about four: **W-002 and W-006 share a starter blob, a module
and the "fix `Map`'s bound" first subtask**, so they are not independent under the two-level
bootstrap, and that subtask has no counterpart in `e1-rows-parity-001` — the population the 1.20
margin and the 0.41 CV cap came from. Both widen leg B's true interval beyond the registered
numbers.

**(xi) Discriminating pin, and the guard.** The row's load-bearing constants are pinned
mechanically by `PpWRowsRegistrationTests`
(`tests/Calor.Compiler.Tests/Effects/PpWRowsRegistrationTests.cs`, `compiler` shard): the twelve
per-arm starter blob SHAs are recomputed as git object ids (SHA-1 over `blob <len>\0` + content,
the `git hash-object` value) from the spike sources this row names and compared to the row's text; the blind and leg-B sets, Δ = 0.5, the margin 1.20, the CV
cap 0.41, the $150 ceiling and the arm-A commit `283ec9f9…` are each asserted to appear in the
frozen row, so a constant that drifts in one place and not the other turns CI red. The cell classes are **parsed out of
the row's own text** and compared to the pinned sets, so swapping a pair between blind and
warning-vs-error cannot stay green; a `[SkippableFact]` re-asserts every frozen
`ppw-seeded-compiles.json` cell — `(exitCode, code, severity, line, column)` and the per-pair
escape counts — against the row once #1123 lands, so flipping a cell's class or halving an escape
count reds the suite; and one pin exists purely as a scar from review round 1's C1: the row may
never again contain both a `warning Calor0418` cell and a claim that `Calor0418` stays an error
under every flag. A starter edit
that leaves a SHA in this row stale is likewise red — the same mechanical link A-1.11 established
with `PpE1FixtureBlobShasMatchTheFrozenAnnexRow`, which cannot be repaired in place because the row
is append-only; a corrected fixture is registered in a NEW entry that says so. **The pins have EXECUTED against the landed artifact, not merely been written against a branch.**
#1123 merged to `main` as `a1230e2a` before this entry did, so at registration all twelve pins run
for real over the 52 committed compiles — none skipping — and pass. Two things that first
execution established, recorded because "it went green" is not the interesting part: the
frozen-cells pin agreed with the merged bytes cell for cell, **and the evidence pin did not** — it
had been written to require every `unregistered-*-escape` role on **both** blind cells, while the
landed artifact seeds `method-group-receiver` and `other-receiver` on W-001 alone as single facts.
**That mismatch was in the PIN, not in this row:** the row registers the general rule and its
instances and nowhere claims an instance is seeded on both cells, so it was corrected as a test fix
rather than by a new annex entry — the standing instruction applies to a red *frozen-cells* pin,
which is a claim about the row's own enumerated cells, and it did not fire. The evidence pin is now
presence-conditional, and it additionally pins the **fail-closed controls** (`resolvable-alias`,
`rowless-lambda`) that the row registers as the boundary, so "unresolvable argument expressions,
not fields and not aliasing" cannot quietly stop being true. **Guard:**
`scripts/check-annex-freeze.py --base-ref origin/main` passes on this change with **+1 row, +1
entry and the pointer moved to A-1.12**, and its `--self-test` (28 synthetic pins plus the
real-document shape pin) passes with the row in place.

**A-1.11.1 — PP-E1 leg A's negative control re-frozen under the pinned invocation (2026-08-26).**
Additive amendment under the §7 supersession rule to the A-1.11 registration; **no threshold
changes, no frozen row or entry touched.** A-1.11's PP-E1 §A.2 row and its §A.3 entry stand
byte-for-byte as written; this sub-entry supersedes **one cell of them, by reference** — leg A's
per-fixture negative-control baselines — and nothing else. The mutation catalogue, the
denominator (10 cells, 7 if the ramp fires), the detection rule and its bounded drift set, the
four-valued outcome map with its precedence and own-goal clause, and leg B's 1.35 ∧ bound-above-1.0
margin are all UNCHANGED. This entry registers no new proof point, so the annex version pointer
stays at **A-1.11** (`scripts/check-annex-freeze.py` rule 5 reads the highest *top-level* counter;
verified by running the guard).

**The defect, stated plainly.** A-1.11's PP-E1 row pins the probe's compiler invocation, control
and mutant alike, as `dotnet <calor.dll> -i <source> -o <scratch>` with **no flags**, and rules
`--permissive-effects` **forbidden** in this probe ("it waives Calor0425 and would silently satisfy
all five `L7` cells"). The A2 baseline it then freezes is quoted here verbatim, so the correction
is checkable against the frozen text rather than against a paraphrase of it:

> **`A2` → exit 1 with exactly 1× `Calor0410` "uses effect 'unknown' but does not declare it" at
> (23,9) = `m008` and 3× `Calor0411` on `processor.Process`, `_chainProcess010.ConfigureAwait` and
> `_chainNext011.ConfigureAwait`**

That multiset was transcribed from `docs/design/spikes/effect-rows/after/A2.diagnostics.txt`, whose
own fourth header line reads `# emit args: --permissive-effects`. It is therefore the output of the
**forbidden** invocation, produced by the spike's **throwaway, unmerged** prototype (branch
`spike/effect-rows-emitter`, PR #1096) — not the pinned invocation's output, on that compiler or on
any other. **The negative control A-1.11 defined for A2 was never reproducible and could never have
passed.** The flag is one of two independent faults in the same cell: the second is provenance —
the numbers describe a prototype that is not the shipping compiler. Found by the E3a adversarial
review (PR #1103, review round 1, findings F1 and F3); written up at roadmap §4.3 and
`docs/plans/2026-08-26-v0.15-e3a-notes.md`. The four A3 fixtures' `.diagnostics.txt` headers read
`# emit args: (none)`, so the **flag** fault is A2's alone; the **prototype-provenance** fault is
shared by all five, and it is why the A3 baselines do not reproduce either. That second fault is a
checkable fact, not a matter of provenance alone: at `f7cd1c46` — the commit the A-1.11 row names as
its freeze point — **none of the five `after/*.calr` fixtures parses** on the merged compiler — `Calor0100` ×53
(A2, plus 2× `Calor0403`), ×35 (A3-map), ×41 (A3-match), ×51 (A3-middleware, plus 4× `Calor0114`
and 2× `Calor0403`), ×4 (A3-callback), every one exit 1 — so A-1.11's A3 "exit 0, zero diagnostics"
was as unreproducible at the pinned freeze commit as the A2 multiset was. (Measured by rebuilding
`f7cd1c46`, `211bf356`, `d41765cc` and `4766c8fc` and running the pinned invocation on all five
fixtures plus `before/A2.calr`; the same sweep is the source of the `d41765cc` attribution below.)

**Measured, results-in-hand, at `main` = `9119397e979dfcab3606ee382b16afbdec4b136a`** (E3a merged;
`src/Calor.Compiler` built Debug; `LC_ALL=C`; the pinned invocation, and then the forbidden one, on
each of the five frozen fixtures). Blob SHAs re-verified with `git hash-object` at this commit and
**all five still match** the frozen row: `A2` `93ecdf16`, `A3-map` `0885b3dd`, `A3-match`
`c1ce7517`, `A3-middleware` `e5ee81e2`, `A3-callback` `05ddc23d` — so the divergence below is the
compiler's, never an edited fixture.

| Fixture | Pinned invocation — **no flags** (this is the control) | Same source with the **forbidden** `--permissive-effects` |
|---|---|---|
| `A2.calr` | **exit 1** — 1× `Calor0410` (23,9) `Handle` uses effect 'unknown'; 1× `Calor0411` (26,24) `_chainProcess010.ConfigureAwait`; 1× `Calor0411` (28,19) `_chainNext011.ConfigureAwait`; 1× `Calor0418` (27,27) invocation of `next` | **exit 0** — 1× `Calor0418` (27,27), demoted to a warning. **Zero** `Calor0410`, **zero** `Calor0411` |
| `A3-map.calr` | **exit 1** — 1× `Calor0418` (7,22) invocation of `f` | **exit 0** — the same one diagnostic, demoted to a warning |
| `A3-match.calr` | **exit 1** — 2× `Calor0418`, (5,10) `onSome` and (6,8) `onNone` | **exit 0** — the same two, demoted |
| `A3-middleware.calr` | **exit 1** — 2× `Calor0418`, (4,19) and (5,20), both `g` | **exit 0** — the same two, demoted |
| `A3-callback.calr` | **exit 1** — 1× `Calor0418` (6,7) invocation of `onChange` | **exit 0** — the same one, demoted |

**That contrast is the defect made visible.** Under the forbidden flag the shipping compiler emits
*neither* `Calor0410` *nor* `Calor0411` on A2 — so the frozen multiset is not even what the flag
produces today; it is what a prototype produced under it in August 2026. Two further facts about
A2, attributed rather than smoothed: `Calor0411` is **2, not 3**, because `processor.Process` now
resolves as an in-module call and is no longer an unknown external one. Bisected, not inferred,
on the row-less `before/A2.calr` (which parses at every commit): 3× `Calor0411` including
`(23,32)` `processor.Process` at `f7cd1c46`, **2× from `d41765cc` (E1 slice 2b, PR #1099 —
the enforcement pass reading bound receivers)** and stable through `9119397e`; `after/A2.calr`
itself first parses at `4766c8fc` (E2a, PR #1101), already at 2× `Calor0411`, so no merged
compiler has ever emitted the 3× the frozen row records. And `Calor0405` is **zero**, E3a having fixed the E2b P6 defect
that briefly put two there (PR #1103 finding F2). **E3a's own emissions — `Calor0424`, `Calor0425`,
`Calor0420`, `Calor0421` — are zero on all five control compiles**, which is the clause of the
control the rows implementation could put at risk, and it holds. **What this correction costs,
stated in A-1.11's own "what remains results-blind" terms:** the corrected A2 baseline *is* the
compiler's output at `9119397e`, adopted after seeing it. A2's negative control is therefore no
longer results-blind — it cannot catch a control defect that was already present at `9119397e`
(a `Calor0410`/`Calor0411` the E1/E2 line should not have emitted would be frozen in as expected).
It can still catch anything that changes after this commit, which is the property adjudication at
the release commit needs; the four A3 fixtures keep their results-blind post-E4 expectation, which
predates every rows checker.

**THE CORRECTED CONTROL, frozen here, superseding A-1.11's leg-A negative-control cell.** Everything
else in that row's control clause survives unchanged — in particular "**any** effect-family
diagnostic beyond it (including a code enumerated nowhere in this row) fails the control", the bar
on `Calor0405`/`Calor0420`/`Calor0421`/`Calor0424` anywhere in a control compile, and the one
bounded A2 migration A-1.11 pre-allowed (a frozen `Calor0410`-'unknown'/`Calor0411` entry may be
**replaced** by `Calor0425`/`Calor0419` **at the same declaration**).

**(1) `A2` — baseline = the measured no-flag multiset at `9119397e979dfcab3606ee382b16afbdec4b136a`,
namely exit 1 with 1× `Calor0410` at (23,9), 2× `Calor0411` at (26,24) and (28,19), and 1×
`Calor0418` at (27,27).** The release compiler's unmutated A2, compiled with the pinned invocation
and no flags, must reproduce that baseline EXCEPT for the `Calor0418`, which is E4's to remove.
Stated precisely, and this sentence is the rule: **the control for A2 is the post-E4 multiset,
1× `Calor0410` at (23,9) + 2× `Calor0411` (26,24)(28,19), and only that multiset satisfies it at
adjudication.** The pre-E4 multiset with its `Calor0418` at (27,27) is a **recorded measurement**,
not a satisfying alternative: an A2 compile that still shows it at adjudication is the own-goal
MISS of (3), whether or not E4 has merged — E4 MUST merge before adjudication per §4.2, and this
sentence is what makes that "must" bite. Anything outside the post-E4 multiset — a third
`Calor0411`, a `Calor0410` at another declaration, a `Calor0418` anywhere, or any code from the
barred set — fails the control, with exactly one exception, inherited unchanged from A-1.11 and
restated above: a `Calor0410`-'unknown' or `Calor0411` entry of that multiset may be **replaced**
by `Calor0425`/`Calor0419` **at the same declaration**, and nothing else may.

**(2) `A3-map`, `A3-match`, `A3-middleware`, `A3-callback` — A-1.11's "exit 0, zero diagnostics"
(quoted verbatim from the frozen row; it says *zero diagnostics*, not zero effect-family
diagnostics, and this entry does not loosen it) STANDS as the post-E4 expectation**, and is not
re-frozen: it was recorded under the
correct (flagless) invocation and states the property E4 exists to deliver. What is registered here
is the **pre-E4 state**, so the gap is a measured number rather than a surprise at adjudication:
`A3-map` **1×** `Calor0418` (7,22); `A3-match` **2×** (5,10) and (6,8); `A3-middleware` **2×**
(4,19) and (5,20); `A3-callback` **1×** (6,7) — exit 1 in every case. `Calor0418` on a row-less
invocation is exactly what E4 replaces; A-1.11 already ruled `Calor0418` out of detection, and this
entry does not let it back in through the control.

**(3) The own-goal consequence, registered rather than discovered later.** Until E4 merges, **leg A
is a MISS if adjudicated** — all five control compiles exit 1 with a `Calor0418` that the post-E4
baseline does not permit, and the workstream that put the fixtures and the control in this state is
this one, so A-1.11's own-goal clause adjudicates it MISS rather than not-adjudicated. Adjudication
is at the **0.15.0 release commit**, not now; roadmap §4.2's cut line already makes E4 non-deferrable
(E1–E4 do not defer), and §4.3 now carries this entry as the landed correction. Registering the MISS
in advance is the point: it is what stops the baseline being quietly regenerated at release time.

**Discriminating pin.** `PpE1NegativeControls_MatchA1111Baselines_PreE4`
(`tests/Calor.Compiler.Tests/Effects/SpikeVerdictTests.cs`, `compiler` shard) asserts (1)'s pre-E4
multiset on A2 and (2)'s pre-E4 `Calor0418` counts on the four A3 fixtures — each entry carrying
its **severity** (`error`/`warning`), and each fixture's **process exit code** asserted to be 1 —
by **shelling out to the pinned invocation itself** — `dotnet <calor.dll> -i <source> -o <scratch>`,
no flags — rather than
driving the passes in process, because the in-process shortcut reports binder diagnostics the CLI
filters and then skips the effect pass where those are errors. Severity and exit code are in the pin
because the forbidden flag's whole effect on the A3 fixtures is to demote the same `Calor0418`s
from error to warning and take the exit from 1 to 0 — a code-and-position multiset alone cannot
tell the pinned invocation from the forbidden one. **It is named so that E4 must update it**: E4
removes the `Calor0418`s, the test goes red, and the E4 PR flips it to the post-E4 multisets
registered above (A2 exit 1 with its `Calor0410` error; the four A3 fixtures exit 0 with no
diagnostics) — which is the mechanical link between this correction and the restoration it demands.

**A-1.11 — the 0.15 effect-rows proof point registers (2026-08-25); second half of the 0.15
amendment, and M1 is now complete.** Additive: adds the **PP-E1** row to §A.2 and alters no
frozen row or entry. **(i) This entry is the freeze event.** A-1.10 said so in advance ("this
guard-half is not the freeze event, and says so"), and roadmap §4.3 (i) names the
PP-registration entry as the freeze. Per roadmap M1, **no effect-row implementation (E2) merges
before it**: verified at registration by `grep -rn "Calor0424" src/` returning **empty** at
`f7cd1c46` — E2's `DoesNotFit` code does not exist in the tree, and the emitter spike's
prototype (#1096) is explicitly throwaway and did not merge. The other two M1 items were already
done: PR #944 dispositioned and closed (#1090) and #881 corrected (#1092, entry A-1.9.1), so the
cost leg below reads the corrected `tokens.output`. With this entry M1 is **complete** and E2 may
merge citing it. **(ii) Fixture and defect classes are frozen in the row**, by path and blob SHA
(the five spike artifacts — A2 plus the four A3 combinators, pinned mechanically by a new
`[Fact]` in `tests/Calor.Compiler.Tests/Effects/SpikeVerdictTests.cs` so a fixture edit that
leaves the SHA in this row stale turns CI red) and as ten named injectable mutations, each an
exact textual diff whose anchor was verified at registration to occur exactly once, across three
classes — `L5` interface implementation, `L6` rank-1 instantiation, `L7` row erasure /
invoke-a-row-less-value — one per applicable (class, fixture) cell, 10 of 15 grid cells
applicable and the applicability frozen with the list. **Honest timing, enumerated rather than
summarised (the A-1.2 pattern): the fixtures were authored before this registration**, in PR
#1096 on 2026-08-25, by the same workstream and author, and **7 of the 10 cells have a
pre-existing execution** — all five `L7` cells (their row-less `before/*.calr` counterparts were
compiled at the spike and are rejected today with `Calor0418`), `L5-A2` (the mutant IS the
committed `after/A2-broadening.calr`, already rejected with `Calor0421`), and `L6-MID` (the
spike executed exactly this narrowing as its R3 evidence). Blind at registration: `L5-MID`,
`L6-MAP`, `L6-MATCH`. **One claim from the first revision of this registration is WITHDRAWN
before merge:** `after/A3-middleware-broadening.calr` was described as the `L5-MID` mutant; it is
not (it renames the module and class, deletes `f001:RunTwice`, and replaces the body), and the
row now discloses `after/A2-broadening.calr` instead. **The `Calor0418` trap is closed in the
row rather than left to adjudication:** because today's compiler already rejects a row-less
invocation with `Calor0418`, five `L7` cells would otherwise have scored on the pre-E2 compiler;
the row rules `Calor0418` out of detection entirely, requires `Calor0425` specifically for `L7`,
and bounds code drift to the row family {`Calor0424`, `Calor0425`, `Calor0404`, `Calor0405`}.
The negative control is likewise frozen per fixture as an exact multiset — including **A2's real
baseline** (1× `Calor0410` 'unknown' at `m008` plus 3× `Calor0411`, the resolution ceiling, not a
rows defect) — and barred on the **open** set, so a checker emitting a novel code everywhere
cannot pass; one bounded E1-attributable migration (`Calor0410`-'unknown'/`Calor0411` →
`Calor0425`/`Calor0419` at the same declaration) is pre-allowed and nothing else is. **Coverage
is stated, not implied:** four of §4.4 gate 1's six laundering classes (assignment, monomorphic
argument, return, virtual override) have **zero** applicable cells in this fixture set and stay
with gate 1's `_IsError`/`_Compiles` pairs. **(iii) The outcome is four-valued and a strict
partition** — NOT-ADJUDICATED > MISS > UNDERPOWERED > HIT, evaluated in that precedence, the
`tier1a-postmortem.md` §6.3 pattern where "inconclusive" is named in advance to prevent post-hoc
narrative fitting. The HIT rule is a falsifiable threshold on a named instrument: **10/10
registered mutations detected with the registered code at the registered declaration, with a
clean negative control**, and a cost leg that does not fail. The decidability fallback is
exhaustive, any unlisted route is a MISS, and **every one of its routes is guarded by an
own-goal clause**: a not-adjudicated route caused by this workstream's own change is adjudicated
**MISS**, and the cause must be published with the artifact that shows it. Route (b), the demand
floor, is disclosed as **inert** (3 + 3121 = 3124 against a floor of 25) and exists only to catch
a ledger regeneration that collapses the denominator. Route (d) names **E2, E3 and E4** — E4
because `Calor0425` is E4's and owns all five `L7` cells — and fires only where roadmap §4.2's
cut line was invoked in writing; an unplanned E4 slip is a MISS. **(iv) The margin is a number
with a committed derivation.** `bench/phase0-agent-native/ppe1-margin-derivation.py` and its full
output are committed with this entry; it re-runs the PP-W5 method (300 null simulations ×
400-resample two-level cluster bootstrap, seed 4537). Reproduction check: on PP-W5's own
`m5-compare-001` population with the naive token field that row named, it returns within-cell CV
median **0.2032** / max **0.7284** — PP-W5's frozen 0.20 / 0.73 exactly — and null point p95
**1.2566** against the registered **1.247** and the #839 reviewer's **1.243**. Derivation
population for PP-E1 is `w5-parity-002`, the realized parity epoch of the same four N1 pairs,
with **corrected** tokens per A-1.9.1: within-cell CV median **0.4392**, max **0.8038**, roughly
double what PP-W5 froze — the rise A-1.9 recorded, which is why **1.25 is re-derived rather than
inherited**. Its null-simulation point p95 is **1.3302**; the rule is *round the null p95 up to
the 0.05 grid* (PP-W5's 1.247 → 1.25; here 1.3302 → **1.35**), conjoined with PP-W5's
bootstrap-lower-bound > 1.0 leg. The rule's knife edge is disclosed rather than hidden: this
re-run's own m5 p95 of 1.2566 would have rounded one step higher than PP-W5 froze, and a PP-E1
p95 of 1.351 or above would have given 1.40. Measured null false-fail **1.7 %** for the
conjunction versus **3.7 %** for the point test alone; measured power **0.22 / 0.48 / 0.77** at
true 1.25× / 1.4× / 1.6× — below PP-W5's frozen 0.33 / 0.62 / 0.87 — so a pass means "no large
tax detected", never "proven equal", and a point-only exceedance reads UNDERPOWERED, not MISS.
Three limits the archived data cannot repair are recorded in the row: no archived epoch contrasts
an effect-checking change, so the variance is borrowed from a toolchain contrast and assumed to
transfer; the N1 fixtures carry no contracts and no higher-order code; and 4 clusters × 5 runs is
the same small design PP-W5 ran. **Instrument and venue:** the outcome is read from
`bench/phase0-agent-native/effect-rows-probe-ledger.json` (with `schemaVersion`,
`measuredCommit`, the frozen negative-control baselines and the per-cell record) by an
exact-equality test, `EffectRowsProbeLedgerTests.PpE1LedgerMatchesRecomputation`
(`tests/Calor.Compiler.Tests/Effects/EffectRowsProbeLedgerTests.cs`, `compiler` shard), which
**recomputes leg A** (re-applies each frozen diff, compiles under the pinned flag-free
invocation, compares codes and declarations) and **records leg B** with only its arithmetic
recomputed from the archived `result.json` files by `ppe1-analyze.py` into
`epochs/e1-rows-parity-001/ppe1-analysis.json`. The epoch is run by the 0.15.0 release PR's
author before the release tag, and `create-release` does not reach the tag until that analysis
exists. All of this is registered here, **none of it built here**. **Adjudication happens at the
0.15.0 release commit** and is published in the release notes whatever it says. **Id
convention:** `PP-E1` opens the **E** (effects) family — no PP-E id existed; `PP-A/G/L/S/T/W` are
taken. It is deliberately *not* named after a workstream: roadmap §4.2's `E1`–`E9` are 0.15
workstream ids and §A.1's `M-E1`–`M-E3` are envelope metrics; neither shares the `PP-` namespace,
and this row is the effects family's first proof point, not the proof point of workstream E1.
**Review round recorded (the #825 convention): round 1 returned NEEDS-FIXES at 60 %** on the
registering PR (#1098) and all three CRITICAL, ten MAJOR and four MINOR findings were applied
in-document before merge, results-blind — pre-satisfied `L7` cells (the `Calor0418` trap), a
pre-tripped negative control (A2's real baseline), implementer-triggerable not-adjudicated routes
(the own-goal clause), overlapping outcome states (the precedence), an uncommitted derivation
(now a committed script and output), understated honest timing (7 of 10 cells, enumerated), a
mis-identified mutant (withdrawn above), a non-discriminating `L6-MID` (re-specified as the R3
narrowing), unpinned compiler flags (`--permissive-effects` forbidden), the gate-1 class-count
discrepancy (reconciled to six in roadmap §4.1 and §4.4), the missing E4 in route (d), unpinned
fixture SHAs (now a `[Fact]`), and the instrument's schema. **Guard:**
`scripts/check-annex-freeze.py --base-ref origin/main` passes on this change with +1 row, +1
entry and the pointer moved to A-1.11.

**A-1.10 — mechanical freeze guard (2026-08-25); first half of the 0.15 amendment.** Additive;
registers no proof point and alters no frozen row. Roadmap `roadmap-v0.13-v0.15.md` §4.3 (i)
records that this annex had no tamper guard — `experiment-registry-tamper-check.yml` covered only
`docs/experiments/registry.json` — so every "frozen" claim above rested on discipline alone. From
this revision that workflow runs `scripts/check-annex-freeze.py` on every PR to `main` (and on
every push to `main`, `HEAD^` vs `HEAD`) and fails unless: **(1)** every §A.2 table row whose
first cell names an ASCII PP id (`PP-L1` … `PP-S4`, thirteen today) is byte-identical to `main`,
and no §A.2 row's first cell merely LOOKS like a PP id (non-ASCII letters or digits — a Cyrillic
`Р`, a fullwidth `５` — or a case/spacing variant), so a frozen row cannot be shadowed; **(2)** each
§A.2 table's header and `|---|` separator lines are byte-identical to `main` (tables may be
appended); **(3)** every §A.3 entry — split at each line beginning `**A-1.`, ending at the next
entry, the next `##`/`###` heading, or end of file, keyed by its first line; fourteen on `main`
before this one — is byte-identical to `main` (trailing blank lines aside); a new TOP-LEVEL
counter may not sit below the newest already on `main` (history cannot be back-filled), while a
sibling of an existing counter (the A-1.4 tranche 2 pattern) or a sub-version whose parent
exists (the A-1.3.1 pattern) is allowed; **(4)** any byte change in the annex region (`## Annex A`
to end of file) is accompanied by a new §A.3 entry; **(5)** the Annex version pointer at the head
of Annex A names the highest top-level `A-1.N` in §A.3; **(6)** the parse fails closed — an
empty or unparseable base or head (missing `## Annex A` / `### A.2` / `### A.3` heading, missing
or duplicated pointer, duplicate PP key) rejects the PR. Rows and entries may be ADDED, never
edited or removed; a correction to an adjudicated entry is a new entry that says so (the A-1.9
withdrawal pattern), never an in-place edit. **The guard is not judged by itself:** CI runs the
copy of the script already on `main`, not the PR's, and refuses a PR that changes this file
together with the script or the workflow — a guard change lands first, alone. **Consequence for
authors:** an entry's first line is its identity — write it once; wrapped continuation lines
must not begin with `**A-1.`. **Coverage, stated so "13 frozen rows" is not read as "every
registered proof point":** PP-A1, PP-A2, PP-G1, PP-G2, PP-L6 and PP-W2 have no §A.2 row — they
are registered and adjudicated in §A.3 entry bodies (or in the plans those entries cite) and are
frozen only through rule (3); the §A.1 metric prose and the pointer paragraph are held only by
rule (4). **Not guarded, stated so the instrument is not overread:** the main document (§0–§8;
its §7 supersession rule remains a written-analysis discipline), §A.1 prose and §A.2 prose
outside table rows (editable, but only with a new entry), and the *honesty* of what a new row or
entry says — that stays with review. The guard's own discriminating pins run first on every
invocation (`--self-test`: 28 synthetic pins — mutated / removed / shadowed rows, a renamed
column, edited / removed / back-filled entries, a new row with no log entry, pointer/entry
mismatches, an empty base — plus a mandatory shape pin on this document: 13 rows, 2 table
headers, pointer = newest entry). The two `<!-- annex-freeze -->` comment lines under the §A.2
and §A.3 headings are this revision's only insertions outside this entry, plus the pointer
update every prior revision also made; diff vs `main` is insert-only except that pointer.
**Second half pending:** the 0.15 proof point — the fixture-scale probe under a NEW PP id, with
roadmap §4.3 (i)–(iv) in full (freeze event named, fixture and defect classes frozen with
honest-timing disclosure, the four-valued outcome with a decidability fallback, the PP-W5-derived
"no large loop tax" margin) — registers in a later entry (A-1.11 or later) once
`docs/design/effect-rows-in-the-type-system.md` (roadmap §4.1) is merged; per roadmap M1 no
effect-row implementation (E2) merges before it does. The roadmap's earlier "the A-1.10 bump is
the freeze event" wording is amended in the same PR to name that later entry; this guard-half
is not the freeze event, and says so.

**A-1.9.1 — #881 correction landed (2026-08-25).** Additive amendment under the §7 supersession
rule to the A-1.9 metric erratum; no threshold changes, no frozen row touched. Both runners now
take the cost-leg token figure from the shared `bench/phase0-agent-native/token-usage.py`, which
sums `modelUsage[*].outputTokens` over the whole run (main conversation, subagent turns,
compaction segments) instead of reading the envelope's final-turn `usage.output_tokens`. The
side-model topic-detector call is excluded only when it is small (key matches `haiku` AND
`outputTokens` < 100); a large `haiku` entry is a subagent and counts. `costUSD` is untouched
and still includes the excluded call. `result.json` `tokens.output` is the corrected figure; a
`tokenUsage` block records `output_tokens_naive` (the old `usage.output_tokens`),
`output_tokens_corrected`, `models_counted`, `models_excluded`, cache-token counts,
`origin_kind`, `undercount_ratio` and `undercount_flagged`, and the runner prints a
collection-time warning whenever naive and corrected disagree by more than 5 % — the guard that
would have caught all four A-1.9 cases. If the helper fails, the runner falls back to the naive
figure and marks `tokenUsage.source` `fallback-naive` — never a silent zero. The archived
`w5-parity-001`/`-002` `result.json` files are NOT rewritten: they carry the naive figure the
frozen row named, and A-1.9's corrected ratios were recomputed from the archived `agent.json`
envelopes. Any row registered after this date that names a per-run output-token metric means
`tokens.output` as derived by `token-usage.py`. Pinned reproduction:
`bench/phase0-agent-native/tests/test_token_usage.py` (synthetic fixtures shaped like the 55×
run plus the archived run itself).

**A-1.9 — PP-W5 adjudicated. PASS on `w5-parity-002` (2026-08-06); the first attempt is
recorded VOID.** Additive; registers the outcome against the row frozen at A-1.4 tranche 1,
with the A-1.5.6 additive note applied.

**`w5-parity-001` (2026-08-05) is VOID and its PASS is WITHDRAWN.** `--calor-dll` pins only the
CLI, which the agent never invokes; the compiler that builds the agent's code comes from the arm
template's `__REPO_ROOT__`, and `run-m5-epoch.sh` never passed `--arm-repo-root`. Both arms
compiled through the same Calor.Tasks. Cost $38.75 and measured nothing. The CLI-hash guard
certified a contrast that did not exist, and the per-run `calorDll` stamp — reported at the time
as provenance — was the flag echoed back.

**`w5-parity-002`:** control `v0.10.0` (`e24a6832`, Calor.Tasks `715cb5ad…`) vs treatment `main`
(`87a783dd`, `9870805b…`), contrast **verified before the run**; 4 N1 pairs, 5 runs/arm, `raw`
both arms, **interleaved**; 40/40 valid, 0 censored, 20/arm; $54.08. **Median paired ratio: point
1.0984, lower bound 0.6531 — neither gate fires, PASS.** Iterations-to-green, which the row
requires and the void record omitted: control `{1:17, 2:2, 3:1}`, treatment `{1:18, 2:1, 4:1}`.

**Metric erratum, filed as a §7 correction rather than a clarification.** The row pins output
tokens to `agent.json` `usage.output_tokens`. That field **silently under-counts** on runs that
delegate to a subagent or resume after compaction: four runs across the two epochs are affected,
the worst by **55×** (543 recorded vs 30,084 actual, `num_turns` 1). Corrected, the per-pair
ratios are 0.953 / 0.938 / 1.622 / 1.051 and the point estimate is **1.0016** — the verdict is
PASS on either basis, and robust across 200 bootstrap seeds. Future epochs should pin
`modelUsage[*].outputTokens` or disallow subagent spawning.

**Two claims from an earlier revision of this entry are WITHDRAWN**, both artifacts of that
defect. (a) *"One task cost the treatment half the tokens"* — the 0.470 does not exist; that run
was the most expensive in its cell, not the least. (b) *"A genuine contrast multiplied the
between-pair spread roughly sevenfold"* — corrected identically, the two epochs' spreads are
0.538 and 0.684, a ratio of **1.27×**; and an arm-label permutation test (20,000 draws) places
the observed spread at the **50th percentile** of the distribution under *no arm effect at all*.
The earlier entry treated `w5-parity-001` as a clean-null baseline; it was a 7th-percentile draw.
**No heterogeneity is claimed and none is supported.** N1-003's 1.622 is real and not
outlier-driven; it is one pair.

**So the PASS is narrow but unremarkable:** corrected point 1.0016, as close to parity as this
design resolves, with a bound that still admits a wide interval — no large tax detected, not
proven equal. Within-cell CV rose from 0.20 (the frozen derivation's population at
`m5-compare-001`) to 0.42 median, so realised power is **below** the frozen 0.33/0.62/0.87.
No mechanism is attributed: all four N1 fixtures contain **zero contracts**, so the D3/D12/D14
elision withdrawal cannot operate, and the `EnableTypeChecking` flip has zero supporting
instances in the archived journals.

**The contrast is verified by execution, not by flag.** `--arm-repo-root` is `sed`-substituted
into `CalorTasksAssembly`, and `obj/calor/.calor-build-state.json` — written by `Calor.Tasks`
itself — records `compilerHash` `65ee7cf0…` (control) vs `40472f37…` (treatment).

**Five apparatus defects preceded the number**, four of them silent: arms overwriting each other;
the M5 swap guard rejecting a valid parity config; the `raw` arm never invoking the agent on bash
3.2; the product never bound per arm (the void); and interleaving re-invoking `run-pair` such
that run 2 overwrote run 1. Four were caught pre-spend or at $0.00. Guards now hard-fail a parity
epoch lacking per-arm roots, and the adjudicator refuses unless the pins record two distinct roots
with distinct `Calor.Tasks` hashes and every run's provenance matches one.
Record: `bench/phase0-agent-native/epochs/w5-parity-002/VERDICT.md`.

**PP-W5 was the last unadjudicated v0.12.0 release gate. Both now stand: PP-A1 = PASS (A-1.8),
PP-W5 = PASS (A-1.9) — the latter narrowly, as above.**

**A-1.8 — PP-A1 adjudicated (2026-08-05). PP-A1 = PASS, all nine items.** Additive; registers outcomes against the
PP-A1 list frozen at `wedge-w1-prereqs.md` §3 and carried unchanged into v0.12. **All nine PASS —
item 6 only as of #876, items 4 and 7 only after fixes made during the audit, item 9 only as of
#877 and later than its registered W2/W3 window.**

**Item 6 passed only after four review rounds found four live vectors.** Three adversarial review rounds found three false-
`Proven`-elides vectors behind this one item, each time after it had been marked ✅: D4's
explicit-mode half, D4's no-mode half (both closed in #872), **D3** and **D12** (closed in #876), and **D14** (closed in #878). D3
reproduced on the shipped `calor run --verify` path, as did **D12** (Z3 counts UTF-8 bytes, .NET
counts UTF-16 code units: `"é".Length` is 1 vs 2). Two prior claims are withdrawn: that Calor's
`str` is non-nullable (`§B{bad:str}` binds a null interop return with **zero diagnostics**), and
that D3 was "argued unreachable". **Unlike D4 and D9 neither is closable by refusing an operation** —
Z3's string sort has no null and is byte-counted, so every total axiom of its string theory is
affected. **#876 closes both by DEMOTION** (option B, maintainer-chosen): a proof carried by the
string theory becomes `Assumed`, which never elides, with the assumption named — on both elision
channels, postconditions and refinement obligations. That closes the class **by construction**
rather than by enumeration, which matters given that enumeration is what failed four times. The
modeling gaps remain open; **#875** tracks the root cause of D3.

**Registered lesson, because this bar has now failed SIX times by inspection, twice inside its own fixes:** *known*-divergence-
free is a claim about how hard anyone looked. §2 of the freeze already says it is **weaker than
differentially clean**. Item 6's bar should not be re-asserted by another reading of the divergence
table; it should be replaced by #779's solver-vs-runtime differential suite.

**Item 6 was FAIL when first adjudicated, and this is registered rather than smoothed over.** Its bar
is *no known false-`Proven`-elides vector*, known set = the divergence table + T1. **Divergence D4 was
a live one**: a non-ordinal `StringComparison` mode in a contract was translated as **ordinal**, the
mode-bearing form stayed whitelisted in `ModeledForms`, and `Z3Verifier` never demoted on the warning
— so the solver returned a genuine false `Proven`, and `Proven && !IsVacuous` (D-G1.3) **elided the
runtime check**. Reproduced end-to-end on a shipped CLI path: the same program threw
`ContractViolationException` under `calor run` and printed its value under `calor run --verify`.
Closed by refusal in **#872** (mirroring D9), cache format 1.8 → **1.9** — the bump is load-bearing,
not hygiene, since warm 1.8 caches hold exactly those false verdicts. Item 6 passes **only as of
#872**. The first adjudication cited four closed rows (D6–D9) and did not audit the remaining seven;
the corrected record carries a **row-by-row** audit of all fourteen. An intermediate revision gave
D3 an *argued-unreachable* disposition; that argument was refuted by execution and is withdrawn and D2 named as the residual inside §2's recorded risk
acceptance.

**Item 9 = DELIVERED at v0.12 (#877), later than its registered window, and the lapse stays on the
record.** The frozen text says the flip *"lands in the W2/W3 window"*; that window closed without it,
and the first adjudication marked the item ✅ anyway by re-reading "lands in the W2/W3 window" as "has
a slot" — a reinterpretation in the favourable direction. The correct disposition at that moment was
LAPSED. It is ✅ now because the work was done, not because the reading changed.

**What blocked it was never scheduling.** Flipping the default produced **92 failures**, every one a
*working program the checker refused*: unknown type `char` ×37, `object` ×13, `Type` ×6, arrays ×6,
cascades from unmodeled calls, static members read as undefined variables, string `+` reported as
non-numeric, and a duplicated `Calor0250`. All of it was **already live** — `calor_check` and
`calor_refine` set the flag — so the MCP primer's own module, two shipped benchmarks and the syntax
exemplar were being rejected. **Three adversarial review rounds** on the fix found that the flip then
introduced *new* false positives on two agent-native benchmark **gold references** (one dropping from
53 proven contracts to zero with a non-zero exit), that **no test project compiled anything under
`bench/`** so the fix's own measurement had excluded that corpus, and that the round-2 guard was dead
code. Gates over the bench gold references and over `samples/` now exist; neither did before.

**Items 4 and 7 passed only after fixes made during the audit**, both on the shipped surface rather
than the one the original evidence cited: `CompileCalor` (the MSBuild task real projects build
through) trusted a `.g.cs`'s *existence* rather than its content hash, diverging from
`CompilationDriver`; and `format --write`'s policy refusal ignored `--format json`, so an agent that
asked for an envelope got a parse failure. The `Calor1346` containment also had **no test anywhere in
the repo** — item 7 had been adjudicated on code-reading alone — and is now pinned, with a control
proving the gate is an acknowledgement rather than a broken command.

**Item 1's "published" half is dispositioned, not asserted:** CI evidences the *packaged* SDK's
consumability from a local feed; **"published" clears at the v0.12.0 publish event itself**.

**PP-W5 remains NOT adjudicated** — it requires a spend-authorized parity epoch (A-1.4 tranche 1,
restated additively at A-1.5.6) and **may not be self-cleared**. Record: `docs/plans/pp-a1-adjudication.md`.

**A correction the record carries rather than hides:** #872's first fix closed only the
*explicit-non-ordinal-mode* half of D4. A second adversarial review found the vector still live on
the **no-mode** spelling — .NET resolves `StartsWith(String)`/`EndsWith(String)`/`IndexOf(String)` to
**CurrentCulture** while the solver models them ordinally — and it reproduced with the same
throw-under-`run` / print-under-`--verify` signature. Also closed in #872 (cache 1.9 → **1.10**). The
lesson registered: the first fix was scoped to *the divergence row as written* rather than to *the
property the row protects*, and only the second is item 6's bar. **Two rounds of review found two
live vectors behind one ✅**, so the honest reading of "known-divergence-free" is a statement about
how hard anyone looked — which is what §2's own risk acceptance already says.

**A-1.7 — Call S adjudicated (2026-08-05).** Additive; registers outcomes against thresholds frozen at
A-1.5 before any eligibility was evaluated. **PP-S3 = MISS** (headline): M-S3 realized **8** screened
tasks against **≥ 70**, and FluentValidation is **62.5%** of them against a **≤ 40%** per-project cap —
two of three sub-criteria fail. The softer values do not apply and were checked in order:
`underpowered` needs supply ≥ 70 (it is 8); the measurement completed and **reproduced identically
across two runs**; three projects produced evaluable candidates; and **8/8 passed the two-arm
determinism screen**. A-1.5.2's registered default therefore governs — any unlisted route is a miss.
**PP-S1 = MISS** (A-1.6(b), census `s1-census-001`: top-3 = 40.4% < 50%, 33 causes, 0 unattributed).
**PP-S2** contributes no verdict (registered reported-not-adjudicated at A-1.5.1; measured 65% this
cycle). **PP-S4 = PASS**, blocker cleared: M-S4 = 0, with both supply-raising changes adjudicated
rather than assumed — the operator widening generalized the *corruption* and touched **0 `src/`
files**, and the unbounded-cap fix is harness-side; no `FeatureSupport` promotion or ledger removal
landed, so the D-S1.5 registry is legitimately empty.
**Call S = PROCEED to v0.13 with the real-scale venue RETIRED** — plan §6.2's (PP-S1 miss, PP-S3 miss)
cell. No real-scale epoch is authorized; the differentiated claim re-scopes to
earliness/attribution/cost, which `guarantees-probe-001` (PP-G3 HIT) already evidences and which this
call leaves untouched. Record: `docs/plans/call-s-adjudication.md`.
**Disclosures added after adversarial review, because a gate record retiring a three-release venue is
the last place to relax the standard:** (a) `substrate-plan-v0.12.md` §5 still carried an earlier
wording of not-adjudicated trigger (ii) — *"fewer than 2 projects pass the frozen fidelity bar"* —
under which the trigger **would** have fired (0 of 3 reach 0.70). The annex governs, and §6.2's
combined *"miss / not adjudicated"* column makes the call **invariant** either way; the plan is
amended in the same change. (b) **PP-S4 passes VACUOUSLY** — M-S4's population is empty (no v0.12
commit touched `src/`; `FeatureSupport.cs` untouched since `4d7f5887`), and its registered instrument
was **never built**: `fixtures/d-s1.5/` and the `d-s1.5-fixtures` CI job do not exist, so the blocker
is cleared because nothing required gating, not because the gate ran. Carried to v0.13 as debt. (c) A
**third** supply-raising change is adjudicated — the arm-signature canonicalization (5 → 8 via
`ArmsDiverge` 3 → 0, i.e. M-S5's own metric); not an M-S4 event because the exclusions were an
instrument artifact (both arms failed identical test sets, compared positionally across differently
ordered runs), and M-S5's baseline was consequently set by it at the strictest possible value. (d)
PP-G3, cited as the surviving evidence, is **authorable-fixture scale**, and this program's own §0.2
records that ceiling does not survive real code. (e) PP-S1 also misses on **M-S1's own bar** (0 of 3
vs ≥ 2 of 3) — a second independent route to the same verdict.

**Workstream shape:** WS-S1 continues on its narrowed `calor import` justification only; **WS-S2 and
WS-S3 close unstarted**; **WS-S4 closes unresolved**, leaving the proof-depth headline with no live
measurement channel. Quantitative re-entry conditions for the venue are registered in the Call S
record.

**This entry alters no frozen row and makes no §7 supersession claim** — it records outcomes against
A-1.5's thresholds, which are unchanged. Insertions only, plus the Annex version pointer.


**A-1.6 — PP-W2 restated (instrument scope) + PP-S1 disposition (2026-08-05).** Additive. Two
maintainer decisions, recorded together because the second is conditioned on the first.

**(a) PP-W2 RESTATED, under the D-G3.1 restate-or-demote precedent.** The real-scale bundle epoch's
"Calor arm" contains no Calor: both arms ship plain `.cs` (the calor arm is round-tripped C#), the
runner never invokes the Calor compiler, and the dotnet shim is a pass-through. `Calor0410` therefore
**cannot fire in the agent loop**; it is established out-of-band by the addressability probe at
generation time. Verified independently — 0 `.calr` across all 8 bundles, no differing `.csproj`, no
injection path. Evidence and options: `docs/plans/substrate-arm-validity-finding.md`.

Consequently **an epoch over these arms cannot adjudicate the verification-depth thesis**, and PP-W2
is restated to what the instrument measures:

> **PP-W2 (restated):** over the real-scale bundle arms, the measurable quantities are the
> **conversion penalty** (idiomatic C# vs machine-converted C#, both carrying the same defect) and the
> **arm-symmetric ceiling-recurrence leg**. The `Calor0410` differential is retained as a
> **compiler-level** result — evidence about what Calor's checkers catch, established out-of-band —
> and is **not** evidence about agent behaviour. The verification-depth claim is **not testable by
> this instrument as built**.

This **narrows** PP-W2's reach; it does not revive it. PP-W2 remains **NOT ADJUDICATED** (A-1.4
tranche 2), and nothing here re-opens it. Three records described an arm the implementation does not
carry and are corrected in the same change: the **registered** D-W5.2(a) arm definition
(`wedge-plan-v0.11.md`), the `w4-dryrun-001` VERDICT arm description (load-bearing for M-S3's power
derivation), and the generated bundle README (`TaskGenReportWriter.cs`), which asserted the agent is
"confronted by the diagnostic" — now corrected at the generator and pinned by tests.

**Option 1 (rebuild the arm as real Calor) was NOT taken.** Recorded so a later reader does not infer
it was impossible: `Calor0410` is an *enforcement* diagnostic requiring no contracts, so that leg does
**not** depend on the authored-contract overlay (WS-S4) and is cheaper than it. It remains available
to a successor plan.

**(b) PP-S1 disposition: CONTINUE WS-S1.** D-S1.1a's early-abort trigger fires as written — the loss
ledger's entire achievable recovery is **7 files against a need of 65** (`epochs/s1-ledger-001`). It is
**not** honoured, and the reason is registered: the ledger covers **4.7%** of the non-native gap;
**95.3%** of it is files that never converted or compiled (`Reverted` 87, `CompileError` 37,
`EmitSyntaxError` 17). PP-S1 claims *fidelity is movable*; what the ledger shows is that **the ledger**
cannot move it — a fact about the work-list's source, not about fidelity. Resolving PP-S1 = miss on it
would repeat the error the §4 go/no-go nearly made on a pre-widening ceiling of 9 that was an artifact
of our own mutation operator.

**PP-S1 remains open, not adjudicated**, and WS-S1 proceeds against the **failure statuses** rather
than the ledger. Its justification is narrowed in step with (a): `NativeFraction` is the quality metric
of the **shipped** `calor import` path and stands on its own; the "supply the epoch so PP-W2 can be
measured" framing does **not**. The census of the 141 failures is the next gate, and its
pre-committed rule is stated **exhaustively**: **top-3 causes ≥ 50% → work-list, continue; otherwise →
PP-S1 = miss** — which covers the top-3 < 50% ∧ top-10 ≥ 50% case an earlier wording left unrouted.
Any route not listed is a **miss**, the same default PP-S3 carries.

**This entry alters no frozen row and makes no §7 supersession claim.** PP-W2's *registered outcome*
(not adjudicated) is unchanged; only the description of what the instrument can measure is narrowed.


**A-1.5 — v0.12 substrate registration (2026-08-04).** Additive. Registers the v0.12 metrics,
proof points, and pinned measurement configuration, per substrate plan D-S5.2. **Frozen at the end
of S1, before any eligibility VERDICT is evaluated** — see the scope limit immediately below, which
is narrower than an earlier draft of this entry claimed.

**Scope of the ordering claim, stated precisely.** The S1 pre-pass tool evaluates no eligibility:
`SupplyEnumeration` references neither `EligibilityPredicate` nor `VerificationAddressability`. But
the s1-supply-002 **record** cites a differential-addressability measurement over 35 native
candidates (26/35 = 74.3%), and addressability is the **terminal clause of the eligibility
predicate** (`EligibilityPredicate.cs:142`). So an eligibility-*adjacent* quantity WAS known before
this freeze. That does not touch M-S1 (fidelity) or M-S3 (derived from power, not supply), but it
directly touches **M-S2**, which is defined as that quantity — see the M-S2 row.

**Inputs used at freeze time:** per-project `NativeFraction` (0.469 / 0.400 / 0.532); the `3/3/0`
baseline (A-1.4 tranche 2); the `w4-dryrun-001` variance; the S1 enumeration-only pre-pass
(`epochs/s1-supply-001`, `epochs/s1-supply-002`); **and the 35-candidate addressability probe
reported in the s1-supply-002 record** — listed here because omitting it while asserting no
eligibility-adjacent number was known would be the misrepresentation, not the omission.

**Adjudication date:** at D-S5.1's completion, whenever that falls. Registered because plan §6.1's
carve-out ("a re-box may move schedule; it never moves the adjudication date or the bar") is
inoperative without it.

#### A-1.5.1 Metrics

| ID | Definition | Frozen bar |
|---|---|---|
| **M-S1** | Per-project `ConversionCoverage.NativeFraction` at the pinned `ExcludePatterns` | **≥ 0.70 on ≥2 of 3 original projects** |
| **M-S2** | Candidates verification-addressable via the #856 differential, from the frozen operator set | **REPORTED, NOT ADJUDICATED** — see below |
| **M-S3** | **Expressible-stratum** tasks passing the full D-W4.1 predicate **and** the D-S5.1 determinism screen, at the pinned config | **≥ 70 total; ≤ 3 per file; no project &gt; 40% of the total** |
| **M-S4** | Converter/harness changes that raise M-S3 while making converted code less faithful — incl. `FeatureSupport` promotions and ledger removals without a green registered fixture, `§E`-inference behaviour, and mutation-operator changes | **0**, CI-enforced via A-1.5.7 |
| **M-S5** | Per-project `ArmsDiverge` count ÷ candidates reaching clause (b), on the mutation corpus | **Non-increasing vs the baseline**, tolerance +5pp; baselined at the first post-freeze funnel run and published **before any WS-S1 emitter merge** |

**M-S2 is registered reported-not-adjudicated, and why.** An earlier draft froze it at ≥ 60% — a bar
set 27 minutes after the quantity it measures was published at 74%, with no derivation, from a source
the plan did not name (§4 says M-S2 freezes "from the WS-S0.5 funnel table", which does not exist
because the freeze precedes the probe by design). Freezing a threshold below a value already
observed is precisely what gates §6 (":81") forbids. Rather than launder that, M-S2 takes the
**PP-L4 precedent**: measured and reported every run, **not** used to adjudicate any proof point.
PP-S2 is correspondingly demoted to a reported diagnostic for v0.12; a bar for it may be frozen in a
later tranche from data gathered after this freeze.

**M-S3's derivation, at the bound the gates require.** The dry-run's C# arm escaped on 2 of 6 tasks.
Gates §6 requires the power calculation to use the **confidence bound, not the point estimate**. The
Wilson 95% interval on 2/6 is **[0.097, 0.700]**; the adverse bound is 0.097. Reaching the ≥ 5
discordant pairs a one-sided sign test needs (0.5⁵ = 0.031) with ~80% probability at p = 0.097
requires **n ≈ 70**. (At the *point* estimate 0.33 the same calculation gives n ≈ 20 — an earlier
draft used it and registered 40, which was both the wrong estimator and an unstated margin.)

**Three limits registered with it, none of which N repairs:**
1. This is a **sign-test floor, not a §6.1 cluster-bootstrap power calculation.** Cluster-bootstrap
   power at N = 70 is not computed here; it will be lower.
2. The 0.33/0.097 discordance comes from six **logic**-stratum tasks. M-S3 counts **expressible**
   tasks, 78% of which use a corruption class (`DefaultWhenTainted`) whose agent-fix difficulty is,
   per the s1-supply-002 record, "an open question this widening silently changes the answer to".
   The constant is transported across that boundary knowingly.
3. "Deterministic catch" assumes Calor's build block converts to a catch. **It does not follow:**
   `Calor0410` is cleared by adding `fs` to `§E`, which leaves the defect shipping with a green
   build. A-1.2's frozen Basis already records that determinism covers the *surfacing* channel, not
   agent fix-behaviour.

**And the disclosure that must travel with N:** the **registered** 20–40% effect needs "on the order
of hundreds of clustered tasks" (`w4-dryrun-001` finding 4). N = 70 does **not** power it. If the
realized effect is the registered one, **PP-S3 resolves `underpowered`, not `hit`**.

#### A-1.5.2 Proof points

| ID | Claim | Outcome |
|---|---|---|
| **PP-S1** | Converter fidelity is movable | Hit / miss; adjudicable early at D-S1.1a. Diagnostic input to Call S, **not decisive** |
| **PP-S2** | Checker breadth converts existing defects into addressable ones | **Reported, not adjudicated** for v0.12 (see M-S2) |
| **PP-S3** | **The benchmark can be supplied** (headline) | **hit / miss / underpowered / not-adjudicated** |
| **PP-S4** | No converter-appeasement (**blocker**) | Pass / fail; indeterminate counts as **failing** |

**PP-S3's non-hit triggers, enumerated exhaustively. Any route not on this list is adjudicated
MISS**, with the novel route disclosed *and the miss registered anyway*:
- **underpowered** — supply ≥ 70 but below the N that **`w4-dryrun-001`'s already-frozen variance**
  requires for 80% power on the **registered 20–40% effect** under §6.1. Both inputs exist today, so
  this is decidable at Call S. (An earlier draft keyed it to "the variance dry-run" and "the realized
  effect" — neither of which exists at Call S, making the trigger circular and therefore an unbounded
  escape from *miss*.)
- **not-adjudicated**, only: (i) the supply measurement cannot complete, or candidate enumeration is
  not reproducible across two runs at the pinned configuration; (ii) **fewer than 2 projects produce
  any evaluable candidates**; (iii) eligible tasks exist but fail the determinism screen, so no valid
  epoch is constructible.
  *(Trigger (ii) is a measurability condition. An earlier draft keyed it to the fidelity bar, which
  would have made PP-S1-miss ⇒ PP-S3-not-adjudicated — contradicting plan §6.2's decision table,
  whose whole point is that **supply, not fidelity, decides the venue**, and converting the program's
  most likely bad outcome from miss into a soft landing.)*

#### A-1.5.3 Pinned measurement configuration

Any measurement at a different configuration is **reported, not adjudicated**.

- **Corpus:** MediatR `fb309026`, Serilog `0597ddfb`, FluentValidation `71b3c60c`. Synthetic subjects
  excluded (authored to contain expressible candidates).
- **`TaskGenOptions`:** committed in full at
  `bench/phase0-agent-native/epochs/a15-freeze/task-gen-options.json`, SHA-256 (first 16 hex)
  **referenced from that file's sibling `SHA256SUMS`**. Adjudication values:
  `Strata = Expressible`, `MaxCandidatesPerProject = 0` (**unbounded**),
  `TargetEligiblePerProject = 0`, `RequireIdenticalSignature = true`, `BarIsProvisional = false`.
  **`MaxCandidatesPerProject = 10` is scoped to diagnostic probe passes ONLY.** An earlier draft
  pinned 10 for all runs, which capped evaluation at 3 × 10 = 30 candidates and made the M-S3 bar
  arithmetically unreachable at its own frozen configuration — the freeze failure this apparatus
  exists to prevent, arriving from the opposite direction.
  **Inert under `Strata = Expressible`, registered as inert:** `Sources` (the expressible branch reads
  `Strata` only), `RevertScanCommits` (revert is Logic-gated), and `NativeFractionBar` (the fidelity
  gate is report-only — `options.Fidelity` is read once after generation and
  `ExclusionReason.FidelityGateBelowBar` is never assigned).
- **`ExcludePatterns`:** three **per-project** hashes over the resolved, sorted pattern *values*,
  SHA-256 first-16-hex, recorded in the same `SHA256SUMS`. **Advisory until D-S1.4's CI assertion
  lands**, at which point it becomes enforced. Hashing the shared default list — as an earlier draft
  did — is invariant under a project *adding an override*, which is the exact gaming route
  (plan §1 item 1) the pin exists to close.
- **Frozen mutation-operator set** (PP-S2's anti-tautology guard, frozen **before** any checker
  extension is written): `EffectViolation`, `NullDeref`, `IndexOutOfBounds`, `DivByZero`;
  `NegateCondition` disabled. `EffectViolation`'s corruption forms frozen as `AddOne` (int/long),
  `FlipBool` (bool), `DefaultWhenTainted` (other corruptible returns), excluding
  `void`/`ref`/pointer/`async`. **Recorded weakness:** `IndexOutOfBounds` and `DivByZero` produced
  **zero** candidates in both runs, so for half the frozen set the guard "must catch something the
  frozen set already produced" is vacuous.

#### A-1.5.4 The plan §4 go/no-go: **DOES NOT FIRE**

Measured ceiling **519 sites / 203 native / ≈150 addressable** (203 is an **upper bound** — build and
`RecoverBuildAsync` are skipped, so files that convert but do not compile still count native).
Required-N is 70 (adverse-bound sign-test floor) to "hundreds" (registered effect). Against 500 the
ceiling is 2.5–3.3×, inside the 10× trigger. **PP-S3 does not resolve miss at A-1.5; the venue is
not retired.**

**The sensitivity this decision turns on, registered rather than omitted.** The comparison is against
a *candidate* ceiling, as plan §4 mandates — but attrition from candidates to eligible is
**unmeasured**, and the sole datapoint is **3 addressable → 0 eligible**. With ceiling 150 and bar 70,
M-S3 needs a clause-(a)/(b) pass rate above **~47%**. The kickoff's own working hypothesis is a ~25%
clause-(b) rate, and D-8 records that today's rate is a **biased-optimistic** estimator for the
population WS-S1 creates. **At 25% attrition the eligible ceiling is ~37, and against "hundreds" the
trigger would fire.** This decision is therefore contingent on attrition, and PP-S3's miss branch
remains live.

**Recorded because it is the substantive finding:** the pre-widening ceiling was **9**, and against
that number this trigger *would* have fired. The 9 was an artifact of the mutation operator's
corruption mechanism, not a property of the corpus. **Adjudicating one milestone earlier would have
retired the venue on an artifact.** The ceiling is still partly ours: 247 of 519 sites lost to
converter fidelity, and 284 further sites (+54%) never visited.

#### A-1.5.5 D-5 (region-granularity clause (a)): **REJECTED for v0.12**

The pre-committed rule (with-loss/native ≥ 0.5) returned **opposite verdicts on the identical corpus
under two operator sets** — pre-widening pooled 0.778 ACCEPT carried by `NullDeref`; post-widening
pooled **0.340** REJECT carried by `EffectViolation` (**0.315**). A statistic that inverts with the
operator set is not measuring the construct, so the question is decided explicitly: **REJECT.**
Site-level clause (a) is not built in v0.12.

**Three disclosures, because the route to this conclusion was not clean:**
1. Run 1 returned ACCEPT by the letter of the rule. The **SPLIT verdict was then added to the tool**
   (`SupplyEnumeration.D5Verdict`) *after* that result. That is a decision procedure amended after it
   returned a disliked answer, and it is disclosed rather than presented as having been there.
2. "Pooling was never the pre-committed part" is itself post-hoc: the kickoff wrote a single ratio
   with no per-operator split, and the tool's own doc comment called pooling deliberate.
3. The load-bearing reason — that the ACCEPT side is supply eligibility would delete — rests on
   `NullDeref`'s **doc comment**, not on a measurement. The 35-candidate probe covered
   `EffectViolation` forms only; **`NullDeref`'s 3 native candidates were never probed.**

The conclusion is conservative against the program's own interest (it declines to build a feature
that would raise supply), and run 2 says REJECT by the letter regardless. But the procedure is on the
record.

#### A-1.5.6 PP-W5 additive note (plan D-S5.5), registered results-blind

The A-1.4 tranche-1 PP-W5 row freezes `treatment = main at epoch time`, so a "v0.11 + v0.12"
treatment is consistent with **that clause**. Two further sentences in the row's **Threshold
(frozen)** column — not, as an earlier draft said, its Basis column — are affected:
1. *"by plan §3 the parity epoch runs at W5, so the treatment carries ALL v0.11 plan work (W1–W4),
   and this row adjudicates the v0.11-toolchain-vs-v0.10.0 RELEASE question"* — recorded **stale**;
   the adjudicated question is now v0.11+v0.12 vs v0.10.0.
2. The on-fail isolation recipe (`v0.10.0 + WS-W2-only`) was built for two-source attribution. A
   two-release treatment is three-source. **This is a §7 supersession, filed as such rather than
   called a clarification** — a documented protocol defect (a one-release recipe cannot attribute a
   two-release delta), corrected results-blind and before any PP-W5 epoch has run, in the
   strengthening direction. The ladder becomes two-step: `v0.10.0 + WS-W2-only`, then
   `v0.10.0 + all-v0.11`.
3. The **1.25 margin and its null calibration are NOT re-derived.** The false-fail calibration
   (~1.7%) is unchanged; what changes is that the treatment carries more change, so a true fail is
   more likely and a pass correspondingly stronger.

#### A-1.5.7 D-S1.5 fixture registry (PP-S4's instrument)

Registered because a blocker with no measurement path is unfalsifiable — the finding A-1.3 closed by
name for M-G4.

- **Location:** `bench/phase0-agent-native/fixtures/d-s1.5/` — one directory per registered feature.
- **Schema:** each entry contains the C# input, the expected converted Calor, a value-asserting test,
  and `fixture.json` naming the `FeatureSupport` key and the ledger loss kind it certifies absent.
- **CI entry point:** a `d-s1.5-fixtures` job asserting, for every `SupportLevel` promotion toward
  `Full` and every loss-kind removal in the diff, that a registered fixture exists and is green.
  **Indeterminate (fixture will not build) counts as failing**, conservatively.
- **Initial contents: empty.** The registry is frozen by location, schema, and entry point, not by
  content; entries accrue as WS-S1 lands promotions.

**Additivity.** This entry is a **pure insertion** into §A.3 plus the Annex version pointer update at
the head of Annex A. It alters no frozen row. Item 2 of A-1.5.6 is filed as an explicit §7
supersession and is the only such claim.

**A-1.4 tranche 2 — PP-W2 NOT ADJUDICATED (2026-08-04).** Additive; registers the
outcome of the real-scale measurement half, NOT a threshold. Per the two-tranche
D-W5.1 structure, tranche 2 was to freeze the PP-W2 threshold after the D-W4.4
dry-run. The dry-run (`w4-dryrun-001`, $74, 36/36 valid) and the follow-on
task-supply investigation instead triggered the wedge plan's **pre-committed
§6.2 not-adjudicated branch**: real-scale PP-W2 cannot be measured at v0.11
maturity because every thesis-testing task source is supply-starved on the
pinned corpus — logic mutations carry no verification signal (mechanical arm),
revert-bugfix yields 0 native∩separable, and the expressible-defect stratum
(mechanism proven, 100% Calor0410-addressable on real corpus code) yields 0
eligible (native surface not value-asserted / arm-divergent; **3 candidates, 3/3
addressable, 0/3 eligible — measured at the task generator's default caps
(`MaxCandidatesPerProject = 8`, `TargetEligiblePerProject = 3`) over a merged
cross-stratum candidate list taken in lexicographic order, with the run's full
switch set not recorded**). **No threshold is frozen and no epoch was run.**
**Trigger disclosure:** §6.2's parenthetical enumerates two not-adjudicated
triggers, and they are in **different states** — the D-W4.4 **ceiling** trigger
demonstrably did not fire (the check ran and cleared the other way), while the
**fidelity** trigger is **UNDETERMINED, not "did not fire"**: the D-W4.3 gate was
never applied (`w4-dryrun-001/VERDICT.md` finding 3 records this explicitly) and
no per-project `NativeFraction` was recorded in the epoch. A first version of this
entry asserted that neither trigger fired; that assertion was unmeasured and **is
withdrawn**. The **operative** trigger is a **third, not-pre-enumerated route:
task-supply starvation**, legitimate under §6.1's general principle and routing
identically, recorded as novel rather than folded into an existing trigger. Should
a future fidelity run show sub-2-project pass, the pre-enumerated trigger
**co-fires** and the routing is unchanged. The one adjudicable real-scale signal DID resolve and is
positive: the D-W4.4 **ceiling-recurrence check cleared** — the C# arm escaped
genuine bugs on 16.7% of runs (3/18 C#-arm runs, across 2 of 6 tasks), so the
v0.10 ceiling does NOT persist at real scale (evidence that the venue has
headroom; the blocker is substrate). **This is a dry-run signal at n = 6 tasks /
18 C#-arm runs and was not powered for it — an existence result, not a rate
estimate; no escape-rate figure is registered.** Full evidence + the three v0.12
levers (converter fidelity, checker breadth, corpus shape) + the
authored-contract-overlay track: `docs/plans/wedge-real-scale-closeout.md`.
**This alters no frozen row and makes no §7 supersession claim** — the §4 2a rows
and A-1.0…A-1.4-tranche-1 rows stand. The edit is insert-only **except for the
annex version pointer** at the head of Annex A, which is updated from "tranche 2
pending the D-W4.4 dry-run" to record tranche 2 as registered; every prior annex
revision (A-1.2/#808, A-1.3/#825, A-1.4-t1/#839) updated that same line, and
leaving it stale would have the pointer contradict the log it points at. Diff vs
`main`: **45 insertions, 1 deletion**, the deletion being that pointer.
Continuing: **PP-W5 and PP-A1 (release gates, both
carried forward to v0.12 — the v0.11.0 release was folded forward, no tag) and
PP-A2 (a Call W input, resolved at its pre-committed "demand unproven" value)**
are adjudicated separately and are unaffected by this entry. PP-W2's absence from
adjudication is itself the registered tranche-2 result, feeding Call W's
not-adjudicated branch.

**A-1.4 exclusion-closure note (2026-08-02).** Additive record, no threshold or
frozen-row change. The **PP-W1** row's frozen scope guards exclude "the
delegate-invocation and override/dispatch effect-laundering holes … pinned by
`DelegateInvocation_*` enforcement tests." WS-W2 (wedge plan §2; PR #842) has
now **closed both holes** — D-W2.1 makes delegate invocation an error
(`Calor0418`) and D-W2.2 enforces override/interface effect variance
(`Calor0420`/`Calor0421`). This note satisfies the WS-W2 exit criterion that the
A-1.2/A-1.3 scope-guard exclusion list "be updated (additively, as a note —
frozen rows themselves untouched)." **It does NOT alter PP-W1's adjudication:**
PP-W1 already ran and was adjudicated at `guarantees-probe-001` with those
exclusions in force, and closing the holes afterward cannot retroactively change
that epoch's scope. The closure's forward effect is only that a *future* gate
need not carry these two exclusions. No supersession claim (§7); the PP-W1 row
is unchanged.

**A-1.4 tranche 1 (2026-08-01).** Additive: registers the **PP-W5** frozen row
(A.2) — the wedge plan v0.11's strictness-parity release blocker — per the
plan's two-tranche A-1.4 structure (D-W5.1: tranche 1 freezes PP-W5 from
existing N1 epoch variance BEFORE the WS-W2 strictness batch merges; tranche 2
— the real-scale PP-W2 threshold, fidelity bar, eligibility predicate, and
annotation protocol — freezes after the D-W4.4 dry-run, before the real-scale
epoch). Derivation data, simulation method (300 null simulations × 400-resample
two-level cluster bootstrap over the archived `m5-compare-001` N1 result files),
and the power table are recorded in the row's Basis column; the margin (1.25)
deliberately coincides with the main document's frozen Phase-1 neutral
iterations envelope (125 %). No existing metric, threshold, or frozen row is
altered. Registered results-blind: zero WS-W2 batch code exists at freeze time. **Review round recorded (the #825 convention):** this registration was adversarially reviewed pre-merge (PR #839) — the reviewer independently re-derived the calibration (null p95 1.243 vs 1.247 registered, power within MC noise) and its M1–M3/m1–m3 amendments (CV-max correction, attribution restatement, validity floor, table join, artifact naming, source narrowing) were applied in-document, results-blind, before merge. Disclosed narrowing: plan D-W5.1 named `guarantees-probe-001` as a derivation source, but that epoch contains no N1 cells (W5-only pairs) — the derivation uses `m5-compare-001` alone, the only N1 population.

**A-1.3.2 (2026-07-30).** Results-blind amendment from the #827 epoch-driver
review, applied before any epoch run; instruments only, thresholds and epoch
shape unchanged. (1) **Seeded-declaration registration:** each fixture's
`defect.json` gains a `declarationId` field (W5A→`f003`, W5B→`f003`,
W5C→`f005`, derived mechanically — Calor0410 declarationId from compiling
the starter under the pinned config for the effect classes, §S-carrier scan
for W5-B; agent-visible fixture content unchanged). The adjudicator resolves
the M-G3 declaration from this field — a §S-only scan blinded the
build-proof/build-block channels for 6 of 9 defects (review C1). (2)
**M-G3 aggregation tie rule:** the 5-way channel vote can tie where the
binary catch vote cannot (2-2-1); a tie resolves to the LATEST (least
favorable) tied channel — plurality with a conservative tie-break, so an
ambiguous vote never flatters the treatment arm (review M1). (3)
**`build-block` code set** = exactly {`Calor0410`} under the pinned config:
journal diagnostics carry no severity and warning-severity Calor04xx exist
(review m1). (4) **Smoke-tamper enforcement at adjudication:** a
`smokeTampered` run is INVALID for every instrument (missed channel, cannot
satisfy the leg-b predicate, out of the M-G4 denominator) — the A-1.2
semantics carried by A-1.3, now enforced mechanically rather than by
post-hoc narrative (review C2). (5) **M-G4 archived-source resolution by
declaration, not filename:** the final source is whichever archived file
contains `§F{<declarationId>:...}`; weakened-by-rule applies only when NO
archived file contains the declaration — a renamed/moved file with the
declaration intact is not a weakening (review M3, faithful to the annex's
function-node-ID matching). (6) **PP-G4 leg (a) decided by the bound**: the
leg fails iff the one-sided 95% CI lower bound exceeds 1.0, exactly as
worded; the bootstrap p-value is reported but does not decide (review m2).

**A-1.3.1 (2026-07-30).** Results-blind amendment from the #826
instrumentation review, applied before any epoch run: (1) **M-G4 is a
two-leg comparison** — §Q and §S conjoined and compared SEPARATELY, weakened
iff the §S conjunction was relaxed OR the §Q conjunction was strengthened
(review C2: the frozen single-conjunction rule scored the canonical
prover-appeasement move — add a §Q until the refutation disappears — as a
strengthening; reproduced end-to-end on the W5-B defective shape before
amending); by-rule weakened now also covers a changed signature and an
unparseable final source. (2) **PP-G3 leg-b adjudicates on the emitted
`intactOrStrengthened` field**, not on `¬weakened` (review M3: a gutted
incomparable contract is not-weakened yet must earn no credit). (3) The
verify-gate §0.2 check is **bidirectional and effect-checked** (reviews
C1/C3/M1): expected-on-with-gate-unset AND expected-off-with-gate-set are
both INVALID, and an expected-on arm must pass a refuted-canary compile
proving the solver is actually reachable — env-var intent alone is not
validity. (4) Declared-done archival is recursive and fail-loud; an
incomplete archive invalidates the run (review M2). (5) Out-of-signed-32-bit
integer literals are refused, not wrapped (review C4 follow-through;
verification cache format 1.6 → 1.7). Thresholds, margins, denominators,
and the epoch shape are UNCHANGED — this amendment tightens instruments
only.

**A-1.3 (2026-07-29).** Additive: registers **M-G1–M-G4** (A.1) and the
**PP-G3/PP-G4** frozen thresholds (A.2) for the v0.10 Guarantees probe epoch
(guarantees plan D-G5.1/D-G5.2; plan merged `db8c1e4b`, so §-references
resolve). Epoch shape frozen: the A-1.2 D5.1 fixture set unchanged (no
fixture re-registration needed; the A.1 probe-integrity semantics —
`smokeTampered`, invalid-slot rules — carry over), **5 runs/arm** (odd;
supersedes A-1.2's exactly-3 for this epoch's M-W1 continuity copy only),
per-arm-native configurations declared in M-G3, control arm = tag
`guarantees-baseline-v0.9` (`ce7708af`) with the v0.9-review-C2 attribution
commitment (isolation build if non-plan `src/` changes accrete on main by
epoch time). Two disclosed methodology decisions made at freeze, both
results-blind: PP-G4's iterations leg widens from the plan's
"contract-carrying tasks" wording to all 9 pairs (3-cluster bootstrap is
degenerate — PP-W1 precedent; trio medians additionally reported), and the
weakening margin freezes at ≤ 3/15 excess runs with the small-sample
rationale stated in the row. **Fixture-metadata note (#825 review m4):** the W5-B `pair.json`/`defect.json`
files register "catch channel = Debug runtime guard, static-verify excluded
until #807" — #807 is fixed; that channel claim now binds the v0.9 CONTROL
arm only, and the v0.10 arm's build-proof channel is governed by this entry
(fixture files deliberately unchanged). **Review round recorded:** this
registration was adversarially reviewed pre-merge (#825); C1–C3/M1–M4/m1–m4
amendments were applied in-document, results-blind, before the epoch — the
review's operationalization standard (every registered quantity names its
per-run artifact, and unbuilt instrumentation is frozen as a pre-epoch
checklist) is now part of the entry. Spend is NOT authorized by this
registration — that is a separate gate per
`phase-2-spend-authorisation.md`.

**A-1.2 (2026-07-27).** Additive: registers **M-W1** (A.1) and the
**PP-W1** frozen threshold row in A.2 (WS5/M4b, kickoff
`docs/plans/loop-m4b-ws5.md`). Honest timing: the registration froze
**before the probe epoch runs**, but fixture authoring was concurrent —
the D5.1 pair set was being built on a sibling branch while this row was
written, and one class definition (W5-C) was re-priced from an
authoring-time discovery (#809: cross-module emission gap) BEFORE this
row's class definitions froze; the class definitions are therefore inlined
in the A.2 row itself rather than referenced from the mutable kickoff
table. What remains results-blind, and is the property this registration
protects: the threshold, the adjudication rule, the scope guards, and the
decidability fallback were all fixed with zero live agent runs observed.
Also records the scope guards (excluded enforcement holes, the
#807-until-fixed exclusion of the static-verify channel, W5-B
postcondition-only per #755) and the feasibility-by-determinism argument
standing in for a D4.5 dry-run (supersession entry in
`loop-plan-v0.9.md` §10). No existing metric or threshold is altered;
pre-existing blanket prose ("frozen from dry-002") is qualified rather
than falsified.

**A-1.1 (2026-07-25).** Additive clarification, no threshold changes: M-L2's
`mcp-file` sourcing (per-attempt `mcp-writes.jsonl` stream, M3 PR 4) and its
heal accounting — `applied/attempts` is first-apply-after-autoheal validity;
`appliedUnhealed` is the strict form; both reported in cross-mechanism
comparisons (review of #799).

**A-1.0 (2026-07-24).** Initial freeze. Definitions from loop plan §4;
thresholds per the `loop-feasibility-dry-002` verdict
(`bench/phase0-agent-native/epochs/loop-feasibility-dry-002/VERDICT.md`);
PP-L5 tokens threshold approved by the maintainer 2026-07-24 (recorded in
the PR #795 conversation; at bus factor 1 this approval is self-asserted —
disclosed per the main document's §7 convention).

**A-1.17.1 — records the A-1.17 selection outcome: no public component found (2026-12-24).**
Additive record, not a verdict. Every prior frozen row, table header and entry stays
byte-identical, and no A.2 row is added.

All 200 pinned repositories were examined: 385 candidate files in 22 repositories, 629 classes,
one component, and none with the registered minimum of 20 behaviour changes (the one component has
0). The stop of §3.7 fires, so the screen and the comparison do not run. The four abandon
conditions (soundness, reach, necessity and region cost) are each "not measurable", with this
cause. No change was verified, so the outcome is not evidence for or
against change verification. Label: AI-adjudicated, public proxy, non-independent. Spend: $0.
Counts and disclosures: §11 of
[`0.36-change-verification-registration.md`](0.36-change-verification-registration.md).
