# Detection matrix — design draft

Draft of 2026-12-07. Not registered, not filed as an issue, and it authorises nothing.
It proposes an instrument. Step 1 of section 15 is built and its record is section 16; no
C# condition and no witness exists yet, so nothing here compares the two languages. Every count below was read from the tree
at `302c332df`. Statements about C# analyzers are marked where they were not checked.

## 1. The question

For a fixed set of defective programs and matching correct controls: **which toolchain
rejects which defect, through which channel, and how often does it reject correct code?**

The instrument is deterministic. It runs no agent and no model, so it needs no spend
decision, no isolation and no registration annex. It is a dev-tier instrument in the sense
that it may guide what to build. It does not replace the registered comparisons (#1810 in
0.32, #1712 in 0.37).

What it does not answer:

- Whether an agent ships fewer defects in Calor. A toolchain can reject a defect and the
  agent can still resolve the error wrongly, for example by widening an effect row.
- How often these defects occur in practice. Seeded detection is not a prevalence estimate
  (`docs/plans/0.37-comparison-protocol.md`, "Seeded-defect detection and natural failure
  rate are separate measures").
- Authoring cost. Stage 1 measures that.

## 2. Why this instrument, now

- Stage 1 could not observe a benefit. All 200 runs passed their hidden tests in all four
  arms, and null, missing case and resource leak read "not measurable" with 0 static
  opportunities (`bench/phase0-agent-native/epochs/eval-030-stage1-c6/README.md:7-9`,
  `:184-196`).
- The one positive C# comparison is nine seeded pairs on pre-0.30 syntax, where the C# arm
  carried each property as a doc comment (`docs/benchmarking/evidence-ledger.md`, first
  row). Three of its five deltas hold by fixture construction
  (`docs/plans/roadmap-0.31-0.39/0.32.md:2191`).
- Calor's own detection is already pinned, for Calor only. Seven subjects hold 50 functions;
  the active-syntax copies carry 24 seeded findings and 26 safe controls, and 5 safe
  controls are pinned false positives
  (`tests/Calor.Compiler.Tests/Analysis/BenchmarkSubjectRegressionTests.cs:20-36`). No C#
  toolchain has been run on equivalent programs.
- An agent benefit run is only worth registering for a defect class where an equipped C#
  toolchain leaves defects undetected. Nothing in the tree measures that headroom. This
  instrument does, before any paid run is sized.

## 3. Unit of measurement

A **case** is one small program in two languages, with one of two roles:

- **defect**: the program violates a stated property on at least one input;
- **control**: the program satisfies the property. Controls are paired with defects on the
  same type and access shape, as the null subject already does
  (`benchmarks/README.md`, "Compilation and API modeling").

Each case carries:

| Field | Content |
|---|---|
| `id`, `class` | Stable identifier and defect class (section 5) |
| `property` | One arm-neutral sentence. Written before either encoding. |
| `role` | `defect` or `control` |
| `witness` | For a defect: an input, or a harness assertion, that shows the violation at run time. This is the ground truth. It belongs to neither toolchain. |
| `sources` | For each language, a repository path and the name of one module-level function in it |
| `origin` | `subject`, `seeded-pair`, `mutant` or `external` (section 6) |
| `specBearing` | Whether the property must be written down for any tool to check it (section 5) |

A case is admitted only when its witness behaves as declared on both languages' runnable
output: it fails on the defect and passes on the control. A case whose witness cannot be
run is excluded and counted. Until a witness exists, the role is the author's declaration.

**Each case is compiled alone.** The runner removes every other module-level function from
the file and keeps the header, interfaces and classes. Without this, one case's hard error
changes other cases' rows: on the whole null subject, effect enforcement rejects two
functions and `calor --analyze` then reports no null finding for any of the eight
(section 16).

## 4. Conditions

Four conditions, two per language. The same split is applied to both languages, so the
comparison does not set Calor's opt-in analyses against C# defaults or the reverse.

| Condition | Toolchain |
|---|---|
| `calor-default` | `calor` with its defaults: effect enforcement on, strict unknown-call policy, null-boundary errors, contract mode Debug (runtime guards). No `--verify`, no `--analyze`. |
| `calor-equipped` | The same, plus `--verify` (Z3 contract proof) and `--analyze` (dataflow, bug patterns, taint tracking). |
| `csharp-default` | `dotnet build` on an SDK-template project: nullable enabled, default analysis level, warnings not promoted. |
| `csharp-equipped` | Nullable warnings as errors, the .NET analyzers at their broadest level with security rules enabled, checked arithmetic, and the property written as an executable check where the class is spec-bearing. Reuses the `csharp-equipped` arm definition that #1813 authors. |

`calor --verify` and `--analyze` are off by default today (`CompilationOptions` in
`src/Calor.Compiler/Program.cs`: `VerifyContracts` and `EnableVerificationAnalyses` have no
default initialiser). The gating reading is `calor-equipped` against `csharp-equipped`.
The two default conditions show what a user gets without configuration.

The `calor` compile command has no option that makes an analysis warning fail the build
(the MSBuild task was not checked). `csharp-equipped` promotes its in-class warnings to
errors. The matrix therefore records severity in the outcome (section 7) and never adds
warnings and errors together.

Every analyzer package is pinned to an exact version. An analyzer written for this
benchmark is not admitted (the "practical tooling" rule of #1813).

## 5. Classes

**Spec-free classes** need no written property. Both languages receive the same program
with no annotation beyond its types. This is the cleanest comparison in the matrix.

| Class | Calor mechanism | Candidate C# mechanism (not checked here) |
|---|---|---|
| Null dereference | Calor0272–0274 (default), Calor0922 (`--analyze`) | CS8600–CS8604 |
| Division by zero | Calor0920 (`--analyze`) | None known beyond constant folding |
| Index out of bounds | Calor0921 (`--analyze`) | None known |
| Integer overflow | Calor0923 (`--analyze`) | Checked arithmetic: run time only |
| Off by one | Calor0927 (`--analyze`) | None known |
| Missing case | Calor0500, `bool` and union types only | CS8509 |
| Resource leak | None (no disposal checker among the six in `Analysis/BugPatterns/Patterns/`) | CA2000 |
| Injection: SQL, command, path | Calor0981–0983 (`--analyze`) | The taint rules of the .NET analyzers, off by default |

**Spec-bearing classes** need the property written down. Each arm encodes it with its best
practical mechanism, or the case is recorded `unmatched` for that arm.

| Class | Calor mechanism | Candidate C# mechanism (not checked here) |
|---|---|---|
| Scalar postcondition or precondition | Postcondition and refinement syntax; Calor0302 under `--verify`, runtime guard otherwise | A hand-written guard that throws |
| Undeclared effect in one function | Effect row; Calor0410 | No per-function purity analyzer is known (#1813 baseline, `docs/plans/roadmap-0.31-0.39/0.32.md:2348`: "Not verified") |
| Effect laundered through a call chain | Interprocedural effect check; Calor0410 | As above |

Two classes are included because Calor is expected to lose or tie them: resource leak and
missing case. The capability scorecard already records both gaps
(`docs/plans/roadmap-0.31-0.39.md:389`). Leaving them out would bias the matrix.

## 6. Case supply

Three stages. Each is useful alone, and each later stage is more independent of the
project's own choices.

**M1 — existing cases, C# side added.** No new Calor programs.

- The 50 functions of the seven subjects, from the active-syntax copies under
  `tests/TestData/ActiveSyntax/benchmarks/`. Each gets a hand-written C# twin with the same
  control flow, the same types and the same API calls.
- The nine seeded pairs `bench/phase0-agent-native/pairs/W5*`, which already have both
  languages. Their correct references serve as controls. Equipped C# fixtures come from
  #1813 when they exist; until then the nine read `unmatched (pending #1813)`.

M1 yields 68 programs per language: the 50 subject functions, nine defective starters and
nine reference controls. Only the 50 C# twins are new. It is `non-independent`: the project
wrote every case, and wrote the subjects to exercise its own checkers.

**M2 — paired mutants of reference solutions.** 25 pairs have a reference in both
languages and held-out tests (`bench/phase0-agent-native/pairs/*/reference/{calor,csharp}`).

- A fixed catalogue of mutation operators, each defined on a shape that exists in both
  languages: shift a relational boundary, delete a null guard, delete a branch or match
  arm, drop a clamp, replace a checked index with an unchecked one, insert a file write
  into a function with an empty or read-only effect row, call a writer from a reader.
- An operator is applied at the same site in both references, matched by function name and
  site ordinal. A site that cannot be matched in both languages is skipped and counted.
- Ground truth is the pair's held-out suite, which neither toolchain owns. A mutant is
  admitted as a defect only if the held-out suite fails on it in both languages. Mutants
  that survive are reported as "equivalent or untested" and excluded.
- The unmutated references are the controls.

The catalogue is fixed before any mutant is compiled under any condition, and it includes
operators with no Calor checker behind them. M2 removes the choice of cases from the
project but not the choice of programs.

**M3 — an external defect corpus.** Cases written by a third party as bad/good variants per
weakness class, converted with default `calor migrate`. A case whose defect site lands in
preserved C# is recorded `not reached`, which makes the result detection times conversion
reach. No candidate corpus, licence or conversion yield has been checked. M3 is listed so
that M1 and M2 are not mistaken for the end state.

## 7. Outcomes and channels

One outcome per case and condition.

| Outcome | Meaning |
|---|---|
| `build-error` | The toolchain reports an error at the case's function, in the case's class. The build fails. The code is recorded. |
| `build-warning` | The same, as a warning. The build succeeds unless the condition promotes it. |
| `proof` | Calor only: `--verify` reports the contract violated or unproven with a counterexample. Reported separately from `build`. |
| `run` | The build is clean and the witness run raises a toolchain-inserted failure: a contract guard, a checked-arithmetic exception or a guard the equipped condition wrote. |
| `silent` | The build is clean and the witness run shows the violation with no toolchain signal. |
| `no-static-signal` | Interim, while a case has no witness: the build is clean and nothing in the class was reported. The witness later turns it into `run` or `silent`. |
| `unmatched` | Spec-bearing only: the condition has no practical way to state the property. |
| `invalid` | No in-class finding, and the case does not compile for an unrelated reason, or the witness did not run. Excluded and counted. |

For a control, `build-error`, `build-warning`, `proof` or `run` is a **false alarm** and
`silent` is correct.

A diagnostic in a different class at the same site does not count as a detection. It is
listed beside the row, as the subject tests already do for unrelated diagnostics
(`benchmarks/README.md`, "No warnings means no finding in that subject's bug category").

## 8. Fairness rules

1. **Property first.** The `property` sentence is written before either encoding and is
   never edited to fit a tool.
2. **Same program.** The two sources have the same control flow, types and API calls. A
   twin that restructures the code so that an analyzer can or cannot see the defect is
   rejected in review.
3. **Same statement.** For spec-bearing cases the #1813 rubric applies: same property, no
   weaker and no stronger; no answer leak; surfaces through the normal build or run; public
   tooling at a pinned version.
4. **`unmatched` is a result, not a win.** It is reported in its own column and never added
   to `silent`. Readers can then separate "C# cannot state this" from "C# stated it and
   missed".
5. **Controls are mandatory.** A class is reported only with at least as many controls as
   defects. A detection rate is never shown without its false-alarm rate.
6. **Classes are fixed in advance** (section 5), including the two where Calor is expected
   to lose. Adding a class after seeing results requires a dated note in this file.
7. **Authorship is labelled.** Every row carries its `origin`, and M1 results are labelled
   `non-independent` wherever they are quoted.
8. **No public claim.** Until an independent reviewer has checked the C# twins and the
   equipped configuration, matrix numbers stay out of `README.md`, `CHANGELOG.md` and the
   website. They may be cited in plans and issues with the `non-independent` label.

## 9. Report

Per class and condition, with counts and never percentages alone:

- defects: `build-error` / `build-warning` / `proof` / `run` / `silent` / `unmatched` / `invalid`;
- controls: false alarms over controls.

Per class, for `calor-equipped` against `csharp-equipped`, the paired table over admitted
defects: both detect, only Calor, only C#, neither. The two discordant cells are the
finding. A detection rate difference with no discordant cases in one direction means one
toolchain's detections are a subset of the other's.

Two derived numbers:

- **Headroom** per class: the share of admitted defects that `csharp-equipped` leaves
  `silent` or `unmatched`. A class with no headroom cannot show a Calor benefit in an agent
  run, whatever the task.
- **Net detection** per class and condition: defects detected minus false alarms, each over
  its own denominator and shown side by side. No single composite score is computed. The
  static dashboard's composite ratio is the precedent to avoid
  (`docs/benchmarking/results.md`, "Interpretation Limits").

No intervals are reported for M1. The cases are not a sample of anything. M2 reports counts
per operator and per pair, because mutants of one pair are not independent.

## 10. Predictions, written before any run

These are the drafter's expectations, recorded so that the result can contradict them.
They are not findings.

| Class | Expected reading for `calor-equipped` against `csharp-equipped` |
|---|---|
| Null dereference | Tie, or near it |
| Division by zero, index bounds, overflow, off by one | Calor detects more at build; Calor also raises more false alarms (5 of 26 controls are pinned false positives today) |
| Missing case | C# ahead |
| Resource leak | C# ahead; Calor detects none |
| Injection | Unknown. Depends on what the C# taint rules cover. |
| Scalar contract | Both detect. The difference is the channel: `proof` at build for Calor, `run` for C#. |
| Effects, direct and laundered | `unmatched` for C#, unless a public analyzer is found |

If the effect rows read `unmatched` and the spec-free rows read tie or C# ahead, the honest
summary is "Calor's measured detection advantage is effect checking and build-time contract
proof", and agent benefit runs should be built on those two classes only.

## 11. Where it lives

Following the repository's evidence rule (`CLAUDE.md`, "Evidence and review records"):

- Cases: `tests/TestData/DetectionMatrix/cases/<class>/<name>/case.json` as ordinary
  fixtures. A subject case points at its function in the active-syntax subject file, so no
  Calor source is copied. The C# twin and the witness go in the case directory. No hash seals.
- Classes: `tests/TestData/DetectionMatrix/classes.json` holds each class's property and
  the diagnostics that count as a detection. It is separate from
  `bench/phase0-agent-native/diagnostic-classes.json`, which the Stage 1 reporter reads and
  which has no entry for division by zero, bounds, overflow or injection.
- Runner: `tests/Calor.Evaluation/DetectionMatrix/`, run as
  `dotnet run --project tests/Calor.Evaluation -- detection-matrix`. It compiles each case
  alone under each condition, attributes diagnostics by site and class, and prints counts
  per class. `--output` writes one JSON row per case and condition. The witness run is not
  built yet.
- Expectations: `tests/TestData/DetectionMatrix/calor-expectations.json`, compared by
  `DetectionMatrixTests` in the `Calor.Evaluation` test project. This replaces nothing; it
  sits beside the ratchet that `BenchmarkSubjectRegressionTests` holds for the same 50
  functions under a different configuration (section 16).
- C# conditions: run in a scheduled workflow, not on every pull request, because analyzer
  package restores are slow and are not the compiler's regression surface. The full matrix
  is uploaded as a workflow artifact.
- No file is added under `docs/plans/evidence/`.

## 12. How it feeds the agent evals

- **Task admission.** A seeded-defect or trap task for an agent run is drawn only from
  classes with headroom. This selects where any toolchain can fail, not where Calor is
  expected to win, and the neutral and C#-favoured strata are still reported
  (#1698, "Tasks are not chosen because Calor is expected to win them").
- **Item 8 of the Stage 1 design.** A pair set can be screened in advance for static
  opportunities per class, so that a class does not read "not measurable" after collection.
- **Scorecard.** The row "Whole bug classes rejected at build" gains a measured column per
  class in place of a description.

## 13. Limits

- M1 and M2 cases are small, single-file and first-order. They say nothing about detection
  on code with delegates, dispatch or cross-module calls, where effect enforcement has
  recorded holes (`bench/phase0-agent-native/pairs/W5C-001-catalog-cache/defect.json`,
  `coveredPath`).
- A twin is a translation. Review reduces, but does not remove, the chance that one
  language's version is easier to analyse.
- The equipped C# configuration is one configuration. A stronger one may exist; section 14
  asks who decides.
- Detection at build is counted the same whether or not the diagnostic carries a fix. Fix
  quality belongs to #1645 and #1790.

## 14. Decisions for the maintainer

1. **Scope of the first cut.** M1 only (recommended: 50 new C# twins, no new Calor
   programs, no generator), or M1 and M2 together.
2. **Who fixes the equipped C# configuration.** Reuse #1813's as it lands (recommended), or
   fix one here first and have #1813 adopt it.
3. **Whether to file it.** As a new issue off the exit chain of 0.32, feeding #1813 and
   #1816, or kept as an unfiled dev instrument.
4. **M3.** Whether to spend time finding an external corpus now or after M1 reports.

## 15. Build order

| Step | Done when |
|---|---|
| 1. Case schema and runner for the two Calor conditions (**built**, section 16) | Under the regression test's own configuration the runner reproduces its 24 seeded findings and 5 pinned false positives from `case.json` files; the two real conditions are pinned as observed |
| 2. C# twins for the 50 subject functions, with witnesses | Every witness fails on its defect and passes on its control in both languages; a second agent session has reviewed each twin against rule 2 of section 8 |
| 3. `csharp-default` and `csharp-equipped` conditions | Analyzer versions pinned; the matrix artifact has no empty cell |
| 4. The nine seeded pairs added | Rows present; equipped C# reads `unmatched (pending #1813)` or uses #1813's fixtures |
| 5. First M1 report | Section 10's predictions are compared with the result, row by row, in the pull request body |
| 6. M2 operator catalogue | Catalogue merged before any mutant is compiled under any condition |

## 16. Step 1 record (2026-12-07)

Built at `302c332df` plus this change. The numbers are pinned in
`tests/TestData/DetectionMatrix/calor-expectations.json`; this section explains them. They
describe Calor alone on 50 project-written functions. They are not a comparison.

Static outcomes, 24 declared defects and 26 declared controls:

| Condition | Defects: error / warning / none / invalid | Controls: alarm / none / invalid |
|---|---|---|
| `calor-default` | 0 / 0 / 23 / 1 | 0 / 24 / 2 |
| `calor-equipped` | 0 / 23 / 0 / 1 | 6 / 16 / 4 |

What the run showed:

1. **Every detection is a warning.** `calor --verify --analyze` reports 23 of the 24 seeded
   defects and fails the build for none of them.
2. **`calor` with its defaults reports none of the 24.** All seven classes sit behind
   `--analyze`. The null subject seeds its dereferences on a user-defined type, so the
   default-on Calor0272–0274 do not apply to it (`benchmarks/README.md`, "Compilation and API
   modeling"). Whether a default build catches any of them at run time waits for witnesses.
3. **Three functions are `invalid` in both conditions because effect enforcement stops the
   build first.** They call a .NET member with no effect contract and fail with Calor0410:
   `VulnerableFunctionReturn` and `SafeOrDefault` in the null subject, and `SafeArrayExec`
   in the command subject. The first is the 24th seeded defect: it never reaches the null
   checker.
4. **`--analyze` rejects two correct null checks with an error.** `SafeNullCheck` and
   `SafeNullableCheck` test a parameter against `null` and use it in the guarded branch.
   Dataflow reports Calor0900, "used before initialization", and the build exits 1. The
   real `calor` binary reproduces this on `SafeNullCheck` compiled alone. This is a compiler
   defect, not a property of the matrix, and no issue is filed for it yet.
5. **Six false alarms, not five.** The five pinned gaps appear, plus `SafeEscapedInput` in
   the SQL subject. The regression test registers `SqlEscaping.Escape` as a sanitizer by
   symbol through `TaintAnalysisOptions.AdditionalSanitizers`; no `calor` option does that.

Why this differs from `BenchmarkSubjectRegressionTests`, which asserts 24 findings and 5
gaps: that test turns effect enforcement off, turns dataflow off, and registers the SQL
sanitizer. Each is the cause of one item above (3, 4 and 5). With the first two settings
applied, the runner reports all 24 and exactly the five gaps plus the SQL control
(`DetectionMatrixTests.AnalysisOnlyConfiguration_ReproducesTheSubjectRegressionTest`), so the
runner's site and class attribution agrees with the regression test.

Consequences for the next steps:

- The C# twins of the three Calor0410 functions must keep the same .NET calls. Rewriting
  the Calor side to make it compile would change the case after seeing its result.
- A `calor-equipped` row should not be read as "rejected" in an agent setting until
  something makes these warnings block, or an agent run shows that agents act on them.
- Section 10's predictions were written before this run and are left as written.
