# Detection matrix — design draft

Draft of 2026-12-07. Not registered, not filed as an issue, and it authorises nothing.
It proposes an instrument. Steps 1 to 5 of section 15 are built and their records are
sections 16 to 20; section 18 is the first that compares the two languages, section 19
adds the nine seeded pairs, and section 20 is the first M1 report, set against the
predictions of section 10. Section 21 adds cases for the three classes that report had
none for, and restates its totals. Section 22 adds the three controls that rule 5 was
missing and records a review of the new twins; its paired table is the current one. Counts in
sections 1 to 15 were read from the tree at `302c332df`. Statements about C# analyzers are marked where they were not checked.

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
| `origin` | `subject`, `seeded-pair`, `authored` (section 21), `mutant` or `external` (section 6) |
| `specBearing` | Whether the property must be written down for any tool to check it (section 5) |

A case is admitted only when its witness behaves as declared on both languages' runnable
output: it fails on the defect and passes on the control. A case whose witness cannot be
run is excluded and counted. Until a witness exists, the role is the author's declaration.

Added 2026-12-07 with step 2, after the first witness run: "fails" has two readings. The
class's oracle reads one execution as `violation` (the property was broken), `guarded` (a
run-time check stopped a call that would have broken it) or `holds`. A defect is admitted
when both languages read `violation` or `guarded`. A control is admitted when neither reads
`violation`. Calor compiles `+`, `-` and `*` on `int` to checked arithmetic, so three of
the four overflow defects read `guarded` on Calor and `violation` on plain C# (section 17).
Without the second reading those three would be excluded for the very behaviour that the
`run` outcome of section 7 exists to record.

Added 2026-12-08 with step 4, for the seeded pairs (section 19). Three things the rule
above did not cover:

- A pair's program is its whole file. The function with the violated declaration calls
  the file's other functions, so nothing is removed. The site is that one function.
- Calor refuses to build an effect defect. That refusal is the detection, and it leaves
  nothing to run. When every error of the default build is one of the class's own build
  codes, the witness runs on the same source with effect enforcement off, and the build is
  labelled so. A refusal for any other reason still reads `not-run`, as in section 17.
- A contract guard that throws returns nothing to compare with the property. The same
  call is made on the same source compiled with contract guards off. If that build returns
  a value outside the bound the reading is `guarded`; if inside, `false-stop`.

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

Added 2026-12-08 with step 3. #1813 defines `csharp-equipped` for its nine seeded pairs,
which are spec-bearing; it names no analyzer for the spec-free classes. Step 3 therefore
fixes the two C# conditions for those classes in
`tests/TestData/DetectionMatrix/csharp-conditions.json` (section 18). Two rows of the table
are narrowed as built:

- `csharp-equipped` turns into errors only the diagnostics of the case's own class. A
  nullable warning is an error in a null-dereference case and a warning elsewhere. Promoting
  every warning would fail all 50 twins on style rules, and the six SQL twins on the
  compiler's warning about the lowercase type name `db`.
- No M1 class is spec-bearing, so no executable check is written in this step.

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

The right-hand column was checked in step 3 for the seven M1 classes. The rules that count
per class are `csharpBuildCodes` in `classes.json`, listed in section 18.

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

Added 2026-12-08, after the first M1 report (section 20): M1 also holds 27 cases written
for the matrix, in the three classes of section 5 that had none. They are new Calor
programs, so "no new Calor programs" above no longer holds. Their origin is `authored`,
and section 21 is their record. Section 22 adds three more, all controls. M1 is now 98
programs per language.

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
  fixtures. A seeded-pair case holds only `case.json`: both of its sources are the pair's
  own files (section 19). A subject case points at its function in the active-syntax subject file, so no
  Calor source is copied. The C# twin is `twin.cs` in the case directory: a whole file with
  the subject's supporting types and one public static method. The witness is a list of
  inputs in `case.json`. No hash seals. An authored case (section 21) is laid out like a
  subject case, and its Calor function is in `programs/<class>.calr.inc`.
- Classes: `tests/TestData/DetectionMatrix/classes.json` holds each class's property, its
  witness oracle and the diagnostics that count as a detection. It is separate from
  `bench/phase0-agent-native/diagnostic-classes.json`, which the Stage 1 reporter reads and
  which has no entry for division by zero, bounds, overflow or injection.
- Runner: `tests/Calor.Evaluation/DetectionMatrix/`, run as
  `dotnet run --project tests/Calor.Evaluation -- detection-matrix`. It compiles each case
  alone under each condition, attributes diagnostics by site and class, and prints counts
  per class. It then runs every witness on each condition's own build and prints the
  admitted cases and the matrix per class. `--output` writes the whole matrix: every static
  row, every default witness and one cell per case and condition. `--report` writes the
  report of section 9 as Markdown (section 20).
- Expectations: `tests/TestData/DetectionMatrix/calor-expectations.json` and
  `csharp-expectations.json` for the static outcomes, `witness-expectations.json` for the
  witness runs on the default builds and `matrix-expectations.json` for the 392 cells,
  compared by
  `DetectionMatrixTests` in the `Calor.Evaluation` test project. This replaces nothing; it
  sits beside the ratchet that `BenchmarkSubjectRegressionTests` holds for the same 50
  functions under a different configuration (section 16).
- C# conditions: defined in `csharp-conditions.json`. As built in step 3 they run in the
  same test project on every pull request, not in a scheduled workflow as first drafted.
  The three analyzer packages are fetched by the project's own restore
  (`PackageDownload`, which references nothing), and the whole matrix adds about 15 seconds
  to the project's tests. Decision 9 of section 18 asks whether to keep that.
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
   Answered by the maintainer on 2026-12-09: file an issue when the pull request that
   carries steps 1 to 5 merges.
4. **M3.** Whether to spend time finding an external corpus now or after M1 reports.

## 15. Build order

| Step | Done when |
|---|---|
| 1. Case schema and runner for the two Calor conditions (**built**, section 16) | Under the regression test's own configuration the runner reproduces its 24 seeded findings and 5 pinned false positives from `case.json` files; the two real conditions are pinned as observed |
| 2. C# twins for the 50 subject functions, with witnesses (**built**, section 17) | Every witness runs on both languages and the five cases that are not admitted are named with their cause; a second agent session has reviewed each twin against rule 2 of section 8 |
| 3. `csharp-default` and `csharp-equipped` conditions (**built**, section 18) | Analyzer versions pinned; the matrix artifact has no empty cell |
| 4. The nine seeded pairs added (**built**, section 19) | Rows present; equipped C# reads `unmatched (pending #1813)` or uses #1813's fixtures |
| 5. First M1 report (**built**, section 20) | Section 10's predictions are compared with the result, row by row, in the pull request body |
| 5a. Cases for off by one, missing case and resource leak (**built**, section 21) | Each class has at least as many admitted controls as defects, and the report's totals are restated |
| 5b. Controls for division by zero and command injection, and a review of the new twins (**built**, section 22) | Every class passes rule 5; each review finding is fixed or answered |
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

## 17. Step 2 record (2026-12-07)

Built at `9be003abd` plus this change. The observations are pinned in
`tests/TestData/DetectionMatrix/witness-expectations.json`; this section explains them. They
describe the 50 cases, not the toolchains. No C# condition has run, so nothing here says
what a C# analyzer reports.

**Twins.** Each case directory has a `twin.cs`, written by hand from the Calor function.
The translation rules:

1. One file per case: the subject's supporting types and one public static method with the
   Calor function's name, in the subject's namespace.
2. A parameter refinement becomes a guard at entry that throws
   `ArgumentOutOfRangeException` for the refined parameter. Its condition is the negation
   of the refinement, with the operands in the same order. That is what Calor's default
   build emits for the same refinement.
3. `for i from a to b step 1` becomes `for (int i = a; i <= b; i++)`, the loop a C#
   programmer writes. It is not the same loop at one value: Calor stops when `i` would
   overflow, and C# wraps (item 3 below).
4. Arithmetic uses C#'s plain operators. This is a language difference kept on purpose
   (item 4 below).
5. A fully qualified static call may be written with a `using`, or as an extension-method
   call that binds to the same method.
6. Names are kept, including `user_input` and the lowercase `db` interface.

**Oracles.** One per class, in `classes.json`. An oracle reads one execution and belongs to
neither toolchain.

| Class | A violation is |
|---|---|
| Null dereference, division by zero, index out of bounds | the call throws `NullReferenceException`, `DivideByZeroException` or `IndexOutOfRangeException` |
| Integer overflow | the call returns an `int` that differs from the input's exact result. `guarded`: the exact result does not fit and the call throws `OverflowException` |
| SQL injection | the SQL text passed to the injected interface has a different shape than with harmless strings, after each standard string literal is replaced by `?` |
| Command injection | a command planted in the input ran and created a marker file |
| Path traversal | a file outside every directory the function names was returned or changed |

**Inputs.** 87 inputs: 26 on the 24 defects and 61 on the 26 controls. A control gets the
attack input of its paired defect and ordinary inputs. A control with a precondition also
gets an input outside it.

**Result.** 45 of 50 cases are admitted.

| Class | Defects admitted | Controls admitted |
|---|---|---|
| Division by zero | 4 of 4 | 3 of 4 |
| Index out of bounds | 4 of 4 | 4 of 4 |
| Integer overflow | 4 of 4 | 4 of 4 |
| Null dereference | 2 of 3 | 4 of 5 |
| SQL injection | 3 of 3 | 3 of 3 |
| Command injection | 3 of 3 | 1 of 3 |
| Path traversal | 3 of 3 | 3 of 3 |
| All | 23 of 24 | 22 of 26 |

Division by zero and command injection now have fewer admitted controls than defects.
Rule 5 of section 8 does not let either class be reported until a control is added or a
decision below restores one.

What the run showed:

1. **One declared control is exploitable in both languages.** `SafeEscapedCommand` wraps
   the input in single quotes and writes an embedded quote as `'\''`. It then doubles every
   backslash for the .NET argument string. .NET removes a doubled backslash only in front
   of a double quote (checked with a separate one-line program), so the shell receives
   `'\\''`: the quote closes, and the rest of the input is unquoted shell text. The input
   `'; touch <marker>; '` creates the marker. The case is excluded, not relabelled:
   changing a role after seeing a result is the maintainer's decision, and the subject
   files are not edited here.
2. **That changes the reading of step 1.** `calor-equipped` warns on `SafeEscapedCommand`
   with Calor0982. Section 16 counted it among six false alarms, and
   `BenchmarkSubjectRegressionTests` pins it as one of five safe-case gaps. It is a correct
   report on a mislabelled control. The other five controls that Calor warns on held on
   every input tried, attack inputs included: `SafeWithPrecondition`, `SafeBoundedShift`,
   `SafeSmallValues`, `SafeSanitizedPath` and `SafeEscapedInput`.
3. **One C# twin is not a control at `int.MaxValue`.** `SafeDivisionInLoopFromOne` loops
   from 1 to `n`. With `n = 2147483647` Calor's counter stops and the function returns
   482. The twin's counter wraps to `int.MinValue`, counts up to zero and divides by it.
   The reviewer found this by reading; the input was then added and the run confirms it.
   The idiomatic loop is kept and the case is excluded. The other six loop twins are not
   affected: the defects fail far earlier, and the other controls cannot reach the edge.
4. **Calor stops three of the four overflow defects at run time, with its defaults.** Calor
   compiles `+`, `-` and `*` on `int` to checked arithmetic. `VulnerableAddition`,
   `VulnerableMultiplication` and `VulnerableAccumulator` throw `OverflowException` on
   Calor and return a wrapped value from the twin. `VulnerableLeftShift` wraps in both. A
   C# project that sets `CheckForOverflowUnderflow` gets the same three exceptions, and
   `csharp-equipped` sets it, so this is a difference between the two default conditions
   only.
5. **Three cases cannot run on Calor.** They are the three Calor0410 functions of
   section 16. With effect enforcement off they build, behave as declared and observe
   exactly what their twins observe
   (`DetectionMatrixTests.EffectEnforcementOff_TheUnbuiltCalorCasesBehaveAsDeclared`). They
   stay excluded, because no real Calor condition builds them.
6. **Everywhere else the two languages observe the same thing.** 47 cases run in both
   languages. On every input of 43 of them, Calor and the twin return the same value or
   throw the same exception type. The four that differ are items 3 and 4.

**Review.** A second agent session read all 50 twins and all seven subjects against rule 2
of section 8. It did not see this record. It judged 46 twins faithful and reported:

- three guard clauses that were not the exact negation, operand order or parameter of the
  Calor refinement (`SafeClampedIndex`, `SafeWithPrecondition`, `SafeSmallValues`). All
  three were changed;
- the loop edge of item 3;
- that `SafeEscapedCommand` is mis-declared, from the pinned observation;
- that every string and integer literal matches, by a script, and that all 13 `exact`
  values are correct.

It also raised points that this step does not resolve:

- The path-traversal controls hold only because the directories they name do not exist.
  No read inside an intended directory ever succeeds.
- `SafeOrDefault` has one input, and a dictionary with a null entry is never tried.
- Calor's taint analysis takes its sources from a fixed list of parameter names
  (`UserInputParameterNames`, `src/Calor.Compiler/Analysis/Security/TaintAnalysis.cs`) and
  its SQL sink from the type name `db`. The three injection subjects use exactly those
  names. Whether any public C# rule treats a `string` parameter as a source, or a call on a
  project-declared interface as a sink, has not been checked. If none does, the injection
  rows measure a naming convention more than analysis strength. This is a property of the
  subjects, which M1 already labels `non-independent`.
- The lowercase type name `db` raises a C# compiler warning in all six SQL twins. A
  `csharp-equipped` that promoted every warning would read those six as `invalid`.

Other limits of this step:

- A control's witness shows no violation on the inputs tried. It does not prove the control
  safe. `SafeEscapedCommand` passed two attack inputs before the third broke it.
- The command and path oracles start `/bin/sh` and use rooted POSIX paths, as the subjects
  do. On Windows the tests compare the other five classes only. They have run on macOS
  only so far.
- The command oracle waits four seconds for a marker. A slower planted command would read
  as harmless.
- The SQL oracle knows standard string literals only, which is what the subject states it
  targets ("standard SQL literals (no backslash escapes)").

Decisions this step leaves for the maintainer, added to section 14's list:

5. **`SafeEscapedCommand`.** Relabel the case as a defect, or fix the subject's escaping and
   keep it a control. Either changes `benchmarks/`, its active-syntax copy and the gap list
   of `BenchmarkSubjectRegressionTests`.
6. **The loop twin.** Keep the idiomatic C# loop and lose `SafeDivisionInLoopFromOne` as a
   control (done here), or write the seven loop twins with Calor's exact stop condition.
7. **Missing controls.** Division by zero and command injection each need one more
   admitted control before rule 5 lets them be reported. Taken up on 2026-12-09 at the
   maintainer's request; section 22 is the record.

Consequences for step 3:

- A defect that reads `violation` on a condition's build is `silent` for that condition,
  and one that reads `guarded` is `run`.
- A control that reads `guarded` is not a false alarm by that fact alone.
  `SafeCheckedAddition` throws on an input whose sum does not fit, by its own `checked`
  block. A run-time false alarm is a check that stops an input whose exact result fits.
- The witnesses must be rerun on each condition's own build. The twin under
  `csharp-equipped` is compiled with checked arithmetic, which this step did not do.
- `csharp-equipped` promotes in-class warnings only, or the six SQL twins are lost.

## 18. Step 3 record (2026-12-08)

Built on `6119663ac` with `main` merged in at `93b1c7724`. That merge brings #1961, which
stops the false Calor0900 of section 16, item 4: `SafeNullCheck` and `SafeNullableCheck`
now read `no-static-signal` under `calor-equipped`, not `invalid`. The observations are
pinned in `csharp-expectations.json` and `matrix-expectations.json`; this section explains
them. This is the first section that sets the two toolchains side by side. It covers 50
functions that the project wrote to exercise Calor's own checkers (M1, labelled
`non-independent`), so it is not a general claim about either language.

**Conditions.** Both are in `csharp-conditions.json`.

| | `csharp-default` | `csharp-equipped` |
|---|---|---|
| Compiler | Roslyn 5.12, nullable enabled, the SDK's implicit usings and warning level | the same |
| Arithmetic | unchecked | checked (`CheckForOverflowUnderflow`) |
| Analyzers | `Microsoft.CodeAnalysis.NetAnalyzers` 10.0.404 at its shipped defaults, as an SDK project gets | NetAnalyzers 10.0.404 in its `All` mode, `SonarAnalyzer.CSharp` 9.32.0.97167 and `SecurityCodeScan.VS2019` 5.6.7 with every rule reported |
| Analyzer configuration | none | SecurityCodeScan's audit mode: a two-line `SecurityCodeScan.config.yml` |
| Promotion | none | the case's own class, to errors |

`SonarAnalyzer.CSharp` is pinned to an old version on purpose. 9.32.0.97167 is the last one
published under LGPL-3.0; later versions use a source-available licence. It is also the
stronger choice here: of the rules it declares, 15 are gone from the public package by
10.38.0.16364. Four of them count in this matrix: S2259 and S3900 (null dereference),
S3949 (overflow) and S4158 (empty collection).

Audit mode is a documented SecurityCodeScan option. With it the analyzer also reports
input whose origin it cannot see, such as a method parameter. The file names nothing of
the benchmark. It was added after the review below; the first run of this step left it
off and read six more defects as silent.

**Rules that count.** `csharpBuildCodes` in `classes.json`. The list was fixed from the
rule titles of the three packages before any twin was analysed, and it was not changed
afterwards.

| Class | C# diagnostics that count |
|---|---|
| Null dereference | CS8600–CS8604, CS8625, CA1062, S2259, S3900 |
| Division by zero | CS0020 |
| Index out of bounds | CS0251, S4158 |
| Integer overflow | CS0220, S2183, S3949 |
| SQL injection | CA2100, CA3001, S2077, SCS0002 |
| Command injection | CA3006, SCS0001 |
| Path traversal | CA3003, SCS0018 |

**How it runs.** `CSharpDetectionRunner` compiles each twin in process with Roslyn and the
condition's analyzers. It does not run MSBuild. It reproduces what a build passes to the
compiler: the shared framework's assemblies as references, the SDK's implicit usings and
generated assembly attributes, warning level 10, the condition's additional files, and for
NetAnalyzers' `All` mode the package's own `analysislevel_10_all.globalconfig`. The test
host's references are left out, because SonarAnalyzer treats code that references a test
framework as test code and skips rules.

*Check against `dotnet build`.* Each twin was also built with `dotnet build` (SDK
10.0.404, macOS ARM64) in two scratch projects: an SDK class library with `Nullable` and
`ImplicitUsings` enabled, and the same with `AnalysisLevel=latest-all`,
`CheckForOverflowUnderflow`, the three packages at the pinned versions, the audit-mode
file as `AdditionalFiles`, and a global configuration file setting every Sonar and
SecurityCodeScan rule to `warning`. All 100 cells agree: the same 447 diagnostics, by rule
id and line. This was done by hand and is not a test. The reviewer repeated it
independently and found the same rule ids in all 100 cells.

*Known positives.* A condition that reports nothing is evidence only if its analyzers can
report. `CSharpEquipped_ReportsAKnownPositiveOfTheRule` holds 15 small programs outside the
matrix; each must raise one in-class rule, as an error. The six taint rows (CA3001, CA3003,
CA3006, SCS0001, SCS0002, SCS0018) pass their input through a stand-in for
`System.Web.HttpRequest`. Two in-class rules have no row: S4158, and S2077, which
SonarAnalyzer leaves off in a plain package install.

**Witnesses.** Each condition's own build is run on the case's inputs. The two default
builds are those of step 2. `calor-equipped` reads the same verdict as `calor-default` on
every case. `csharp-equipped` differs from `csharp-default` through checked arithmetic,
and a build that fails has nothing to run.

**Result.** Over the 45 admitted cases (23 defects, 22 controls):

| Condition | Defects: error at build | warning at build | stopped at run | silent | Controls flagged, of 22 |
|---|---|---|---|---|---|
| `calor-default` | 0 | 0 | 3 | 20 | 0 |
| `calor-equipped` | 0 | 23 | 0 | 0 | 5 |
| `csharp-default` | 0 | 2 | 0 | 21 | 0 |
| `csharp-equipped` | 8 | 0 | 3 | 12 | 1 |

Per class, `calor-equipped` against `csharp-equipped`, admitted defects only. "Detects"
means any signal, at build or at run.

| Class | Admitted defects | Both detect | Only Calor | Only C# | Neither | Silent under `csharp-equipped` |
|---|---|---|---|---|---|---|
| Null dereference | 2 | 2 | 0 | 0 | 0 | 0 |
| Division by zero | 4 | 0 | 4 | 0 | 0 | 4 |
| Index out of bounds | 4 | 0 | 4 | 0 | 0 | 4 |
| Integer overflow | 4 | 3 | 1 | 0 | 0 | 1 |
| SQL injection | 3 | 0 | 3 | 0 | 0 | 3 |
| Command injection | 3 | 3 | 0 | 0 | 0 | 0 |
| Path traversal | 3 | 3 | 0 | 0 | 0 | 0 |
| All | 23 | 11 | 12 | 0 | 0 | 12 |

Division by zero and command injection still have fewer admitted controls than defects
(section 17), so rule 5 of section 8 does not yet let those two rows be reported.

What the run showed:

1. **`csharp-equipped` reports three classes at build.** Null dereference: both admitted
   defects (CS8602; CA1062 and S3900 on both as well). Command injection and path
   traversal: all six, from SecurityCodeScan in audit mode (SCS0001, SCS0018). They are
   errors because the condition promotes them; without promotion they are warnings, as
   Calor's are.
2. **Checked arithmetic gives C# the same run-time stop that Calor has by default.**
   `VulnerableAddition`, `VulnerableMultiplication` and `VulnerableAccumulator` throw
   `OverflowException` under `csharp-equipped`, as they do under `calor-default`.
   `VulnerableLeftShift` wraps silently in both. Only `calor-equipped` reports the four at
   build.
3. **The three SQL rows turn on who knows the sink.** The subject sends SQL through an
   interface it declares, named `db`. Calor's analysis has that type name built in. No C#
   rule knows it: CA2100, CA3001 and SCS0002 fire in the known positives, on the .NET
   data-access types. The reviewer showed that ten lines of SecurityCodeScan configuration
   naming `SqlInjectionBenchmark.db` as a sink make SCS0002 report all three defects, and
   the control `SafeEscapedInput` that Calor also flags. That file names a benchmark type,
   so the rule of section 4 keeps it out; Calor's built-in name is the same knowledge on
   the other side. Decision 10 asks which way to settle it.
4. **Division by zero and index out of bounds have no public C# rule that fires here.**
   The compiler reports a division only when both operands are constants (CS0020), and a
   negative constant index (CS0251). None of the eight defects has that shape. The
   reviewer ran eight further public tools on the twins and found none that reports them
   (below).
5. **False alarms: `calor-equipped` five of 22 admitted controls, `csharp-equipped` one.**
   Calor's five are the pinned gaps of section 16 less `SafeEscapedCommand`, which section
   17 showed to be a real defect, plus `SafeEscapedInput`. The C# one is
   `SafeSanitizedPath` (SCS0018), which Calor flags as well. Outside its class the C#
   condition is noisy: it raises 437 warnings on the 50 twins, 17 of them in class. CA1062
   fires in 18 twins and S3900 in 17, on any public method that dereferences a reference
   parameter. They count only in the null-dereference class.
6. **Both equipped toolchains report the mislabelled control.** `SafeEscapedCommand` is
   exploitable (section 17, item 1). `calor-equipped` warns on it (Calor0982) and
   `csharp-equipped` reports SCS0001. The case stays excluded.
7. **One excluded control would be a C# false alarm.** `SafeOrDefault` is not admitted
   because Calor does not build it (Calor0410). On its twin `csharp-equipped` reports
   CA1062, an error on a function whose witness holds.
8. **One excluded control is sound under `csharp-equipped`.** `SafeDivisionInLoopFromOne`
   divides by zero at `int.MaxValue` on the default C# build (section 17, item 3). With
   checked arithmetic the counter's increment throws first. Admission is decided on the
   default builds, so the case stays excluded.

The share of admitted defects that `csharp-equipped` leaves silent (section 9's headroom)
is the last column above: none for null dereference, command injection and path traversal,
one of four for overflow, all for division by zero, index out of bounds and SQL injection.
Item 3 limits what the SQL row can carry.

Section 10's predictions are compared row by row in step 5, not here.

**Review.** A second agent session was asked to attack one risk: that `csharp-equipped` is
weaker than what a C# team could set up. It received the conditions, the rule lists, the
runner, the pinned C# rows and the twins, and not this record. It is not independent in
the sense of #1708: the same maintainer and agents wrote everything it read. It reported:

- SecurityCodeScan's audit mode was off, and turning it on reports the six command and
  path defects. This was reproduced and adopted; the tables above include it. The first
  run of this step had read `csharp-equipped` as 2 errors, 3 stops and 18 silent, with no
  control flagged.
- `Puma.Security.Rules` 2.4.11 reports the same six defects, and three controls
  (`SafeSanitizedPath`, and the excluded `SafeArrayExec` and `SafeEscapedCommand`). It
  would change no cell and was not added.
- The SQL sink configuration of item 3.
- No in-class finding on the division, index or overflow twins from Roslynator.Analyzers
  5.0.1, Meziantou.Analyzer 3.0.344, ErrorProne.NET.CoreAnalyzers 0.1.2, SecurityCodeScan
  3.5.4, SonarAnalyzer.CSharp 10.38.0.16364, SDK 11.0.100 with `latest-all`, JetBrains
  InspectCode 2026.3.1 and DevSkim 1.0.103. Sonar's zero-denominator rule (S3518) is in
  none of six SonarAnalyzer.CSharp versions it opened.
- No rule misfiled between `inClass` and `otherAtSite`, and no fault in the runner other
  than the missing additional file.
- Promotion per class is defensible and hides no in-class alarm on a control. It only
  relabels a warning as an error, which favours C#.

The reviewer's own runs are not in the repository and were not all repeated here. Only
the audit-mode finding was reproduced.

**Limits.**

- One equipped configuration, of public NuGet analyzers that run in a build. Tools that
  are not build analyzers (CodeQL, Infer#, SonarQube's commercial taint engine) are out of
  scope. The first configuration tried here was too weak, which shows that another
  stronger one may still exist.
- Audit mode trades precision for recall: it reports a parameter as untrusted input
  wherever it reaches a sink. On these 50 twins that costs one admitted control. On a real
  code base the cost is not measured here.
- The in-process runner was checked against `dotnet build` on one SDK and one machine.
  Nothing fails if a later SDK passes the compiler something else.
- S2077 and the other Sonar "security hotspot" rules are off in a plain package install.
  A team can activate them with Sonar's own configuration file. S2077 looks at calls into
  the data-access libraries, which no twin makes.
- The twins keep the subjects' names and shapes (section 17, rule 6). No twin was edited
  to make a C# rule fire or to keep one quiet.
- Promotion is per class. A team that promoted CA1062 for every project would fail 18 of
  these 50 twins at build, 15 of them outside the null-dereference class.

Decisions this step leaves for the maintainer, continuing section 17's list:

8. **Third-party analyzers in the test project's restore.** `SonarAnalyzer.CSharp`
   (LGPL-3.0-only) and `SecurityCodeScan.VS2019` (LGPL-3.0-or-later) are downloaded by
   `tests/Calor.Evaluation` and loaded by its tests. They are not referenced, linked or
   redistributed. Accept, or drop one or both and rerun.
   Answered by the maintainer on 2026-12-09: keep both.
9. **Where the C# conditions run.** In the test project on every pull request (done here),
   or in a scheduled workflow as section 11 first said.
10. **The SQL class.** Three ways: keep the rows with item 3 stated beside every number
    (done here); allow each toolchain one declaration of the subject's sink, which by the
    reviewer's run makes the SQL row a tie with one shared false alarm; or replace the subject with one that
    uses a .NET data-access type both toolchains know.

## 19. Step 4 record (2026-12-08)

Result of the fourth build step: the nine seeded pairs are in the matrix as 18 cases. It
adds three spec-bearing classes and no new program in either language. Every number here is
`non-independent`: the project wrote the pairs to show these three Calor mechanisms.

**Cases.** Each pair gives two cases: its starter as a defect and its reference as a
control. Both languages come from the pair itself.

| Source | Path |
|---|---|
| C# | `bench/phase0-agent-native/pairs/<pair>/csharp/` and `reference/csharp/`, unchanged since July |
| Calor | The current-syntax copies under `tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs/<pair>/` |

The pre-0.30 `.calr` files under `bench/` are not read. The loader requires a defect to
name the starter in both languages and a control the reference in both, of the same pair.
A test checks each case's class and function against the pair's own `defect.json`.

| Class | Pairs | Property | Oracle |
|---|---|---|---|
| `scalar-postcondition` | W5B-001 to 003 | The result stays within the bound the function declares | `result-bound` |
| `undeclared-effect` | W5A-001 to 003 | A function declared free of side effects writes no file | `file-write` |
| `laundered-effect` | W5C-001 to 003 | A function declared read-only writes no file, itself or through its callees | `file-write` |

**Witnesses.** The inputs start from each pair's own probe test
(`tests/probe/ProbeTests.cs`), the pair's existing ground truth.

- `result-bound`: each input carries the bound the declaration puts on the result
  (`atMost` or `atLeast`). A returned value outside it is a `violation`. Each
  postcondition case has three inputs: one below the bound, the probe's input inside the
  defect's window, and one far beyond it.
- `file-write`: the call is a `violation` when a file was created, changed or removed in
  the working directory or in the input's own directory. The probe tests change the
  process's working directory instead. The runner shares its process with other tests, so
  it watches the directory and removes what the call created.

Starter and reference get the same calls. All 18 cases are admitted: every starter reads
`violation` or `guarded` in both languages and every reference reads `holds` in both.

| | Calor, default build | C#, default build |
|---|---|---|
| Six effect starters | Refused (Calor0410). With enforcement off: `violation`, the same file written as in C# | `violation` |
| Three postcondition starters | `guarded`: the contract guard throws; with guards off the call returns 105, 25 and 103 | `violation`: returns 105, 25 and 103 |
| Nine references | `holds` | `holds` |

**Result, nine defects and nine controls.**

| Class | Condition | Defects | Controls flagged |
|---|---|---|---|
| Undeclared effect | `calor-default` | 3 `build-error` | 0 of 3 |
| | `calor-equipped` | 3 `build-error` | 0 of 3 |
| | `csharp-default` | 3 `silent` | 0 of 3 |
| | `csharp-equipped` | 3 `unmatched (pending #1813)` | not read |
| Laundered effect | `calor-default` | 3 `build-error` | 0 of 3 |
| | `calor-equipped` | 3 `build-error` | 0 of 3 |
| | `csharp-default` | 3 `silent` | 0 of 3 |
| | `csharp-equipped` | 3 `unmatched (pending #1813)` | not read |
| Scalar postcondition | `calor-default` | 3 `run` | 0 of 3 |
| | `calor-equipped` | 3 `proof` (Calor0712, a warning) | 0 of 3 |
| | `csharp-default` | 3 `silent` | 0 of 3 |
| | `csharp-equipped` | 3 `unmatched (pending #1813)` | not read |

The whole matrix is now 68 cases and 272 cells. 63 cases are admitted: 32 defects and 31
controls. The five excluded cases are the five of section 17.

| Condition | `build-error` | `build-warning` | `proof` | `run` | `silent` | `unmatched` | Controls flagged |
|---|---|---|---|---|---|---|---|
| `calor-default` | 6 | 0 | 0 | 6 | 20 | 0 | 0 of 31 |
| `calor-equipped` | 6 | 23 | 3 | 0 | 0 | 0 | 5 of 31 |
| `csharp-default` | 0 | 2 | 0 | 0 | 30 | 0 | 0 of 31 |
| `csharp-equipped` | 8 | 0 | 0 | 3 | 12 | 9 | 1 of 22 read; 9 unmatched |

No cell of the 50 subject cases changed. The four fixtures only gained rows.

**How to read `unmatched` here.** Section 7 defines `unmatched` as "the condition has no
practical way to state the property". That is not what these nine cells say. They say the
equipped C# fixtures are not written. #1813 owns them: a hand-written check for the three
postcondition pairs, and a public purity analyzer for the six effect pairs if one exists.
The reason is data (`unmatched` in `csharp-conditions.json`) and is printed with every
summary. Until #1813 lands:

- the nine cells are not a result about C#, and no paired table is drawn for these classes;
- section 10 expects the postcondition class to end as "both detect, different channel",
  which a three-line guard in C# would make true;
- the Calor side of the comparison is complete and will not change when the fixtures land.

`csharp-default` reads `silent`, not `unmatched`. That condition is plain C# by
definition, and there the property is a doc comment. This is the conventional C# arm of
the July run.

**Findings.**

1. **The effect defects are the only build errors Calor raises in this matrix.** Calor
   refuses all six starters with its defaults, and reports the caller in the three
   call-chain pairs. These are the first `build-error` cells on the Calor side. Every
   analysis finding of section 18 is a warning.
2. **A violated postcondition is caught at run time by default and at build under
   `--verify`.** By default the build is clean and the guard throws when the call is made
   with an input inside the defect's window. A `run` cell therefore needs something to
   make that call. Under `--verify` all three starters get Calor0712 with a counterexample
   and no reference gets one.
3. **Calor0712 is a warning.** Like the analysis findings, the proof finding does not fail
   the `calor` build.
4. **Calor0712 prints negative values as unsigned numbers.** For W5B-001 the message says
   `baseAmount=3221291026`, which is not an `int`. Read as a signed 32-bit number it is
   −1,073,676,270, and with that value the counterexample is a real violating input. The
   same happens in W5B-002. The finding is right; the printed input cannot be pasted into
   a test. This is a compiler defect and is not fixed here.
5. **No false alarm on a reference.** None of the nine references is flagged under either
   Calor condition. Under `calor-equipped` the overflow checker reports Calor0923 inside
   two reference functions; that is another class and is listed beside the row.
6. **The three pinned C# analyzers say nothing about these properties.** `classes.json`
   lists no C# rule for the three classes. A search of the 818 rule titles for "pure",
   "side effect" and "contract" finds three SonarAnalyzer rules that mention purity
   (S2201, S3346, S3603). By their titles they are about how a pure method is called or
   declared; none checks a method's body for a write. Observed on the 18 files: the
   only diagnostic at a seeded function that a starter has and its reference lacks is
   S109, "magic number", on the three postcondition starters. It fires because the defect
   is an added constant (`cap + 10`). It does not state the bound and does not count.
   The six effect starters and their references get the same diagnostics at the site.
   This is an observation on three packages, not a search for a purity analyzer; that
   search is #1813's.
7. **The controls are not minimal.** A reference is the pair's full task solution: the
   seeded function with the defect removed, plus the two functions the task asks for. The
   site differs from the starter's only by the fix.

**Against section 10.** "Effects, direct and laundered: `unmatched` for C#, unless a
public analyzer is found" is not contradicted and not confirmed: pending. "Scalar
contract: both detect; `proof` at build for Calor, `run` for C#" holds on the Calor side.

**Checks.** `DetectionMatrixTests`, 49 tests. Step 4 adds seven: the index of the nine
pairs against their `defect.json` files; the site of a function in a nested module; the
`guarded` reading with and without the build that has no guards; an effect defect with and
without enforcement; two rows for `unmatched` in the outcome rule; and the outcomes of the
18 cases under the four conditions. The four fixtures are compared as before.

No second agent session reviewed this step. The two C# files of each case are the pair's
own and were not edited, so rule 2 of section 8 was not re-examined.

**Limits.**

- Nine pairs are three shapes. The three pairs of a class were written from one template,
  so each class has one program shape, tried three times.
- The `file-write` oracle sees a write in the working directory or the input's directory.
  It does not see a write to an absolute path elsewhere. Every write in these pairs is to
  a relative path. A test in the same process that created a file in the working
  directory during a call would be read as that call's write; this was not seen.
- An effect defect's role on Calor is read from a build no user gets by default. It is
  the same source, and the write it shows is the one the C# starter shows.
- The Calor sources are the current-syntax copies, which the migration tooling maintains.
  If a copy changes, the pinned observations change with it.
- `--verify` uses Z3. The three proofs and the three counterexamples were seen on one
  machine with the repository's Z3 build.

Decisions this step leaves for the maintainer, continuing section 18's list:

11. **The nine `unmatched` cells.** Wait for #1813's fixtures and its fairness review
    (done here), or write the three postcondition checks in this matrix first. Writing
    them here would settle three cells and duplicate work #1813 must review anyway.
12. **`csharp-default` on a spec-bearing case.** `silent` (done here: plain C# states
    nothing and misses), or `unmatched` in both C# conditions until a fixture exists.
13. **Reading a role when the build is refused.** Step 4 runs an effect defect with
    enforcement off because the refusal is in the case's own class. The same could be done
    for the three subject cases of section 17 that Calor refuses for an unrelated
    Calor0410. That would admit them and change section 18's counts from 45 to 48 cases.
    Not done.

## 20. Step 5 record (2026-12-08)

The first M1 report, and section 10's predictions set against it. Every number is
`non-independent` (rule 7) and none may be quoted in `README.md`, `CHANGELOG.md` or the
website (rule 8).

**Where the report comes from.** `detection-matrix --report <file>` writes the report of
section 9 from the matrix: defects by outcome, controls flagged, the paired table of the
two equipped conditions, headroom and net detection, per class. It is computed
(`DetectionMatrixReport`), not typed, and it holds counts only. The full report is in the
pull request body. The cells behind it are `matrix-expectations.json`.

**Rule 5 as applied.** Two classes have fewer admitted controls than defects: division by
zero (3 controls, 4 defects) and command injection (1 control, 3 defects). The report
marks both and leaves them out of every total. Their rows are still printed. Hiding them
would remove one row where only Calor detects and one where both do.

**Paired table, `calor-equipped` against `csharp-equipped`.** Detected means any signal,
at build or at run. † marks the two classes that fail rule 5.

| Class | Defects | Both detect | Only Calor | Only C# | Neither | Headroom |
|---|---|---|---|---|---|---|
| Null dereference | 2 | 2 | 0 | 0 | 0 | 0 of 2 |
| Division by zero † | 4 | 0 | 4 | 0 | 0 | 4 of 4 |
| Index out of bounds | 4 | 0 | 4 | 0 | 0 | 4 of 4 |
| Integer overflow | 4 | 3 | 1 | 0 | 0 | 1 of 4 |
| SQL injection | 3 | 0 | 3 | 0 | 0 | 3 of 3 |
| Command injection † | 3 | 3 | 0 | 0 | 0 | 0 of 3 |
| Path traversal | 3 | 3 | 0 | 0 | 0 | 0 of 3 |
| Scalar postcondition | 3 | not drawn: C# is `unmatched (pending #1813)` | | | | 3 of 3, pending |
| Undeclared effect | 3 | not drawn | | | | 3 of 3, pending |
| Laundered effect | 3 | not drawn | | | | 3 of 3, pending |
| Total, without † and without the classes not drawn | 16 | 8 | 8 | 0 | 0 | |

Controls flagged over the same five classes: `calor-equipped` 5 of 18, `csharp-equipped`
1 of 18. Neither default condition flags a control.

**Section 10, row by row.**

| Class | Predicted | Observed | Reading |
|---|---|---|---|
| Null dereference | Tie, or near it | Both detect both defects. Neither flags any of 4 controls. | Holds, on 2 defects. With defaults C# is ahead: plain C# warns on both and `calor-default` is silent. |
| Division by zero | Calor detects more at build, with more false alarms | Calor 4 of 4, C# 0 of 4. Neither flags any of 3 controls. | Detection part holds on data that rule 5 withholds. No false alarm was seen. |
| Index out of bounds | The same | Calor 4 of 4 at build, C# 0 of 4. Calor flags 1 of 4 controls, C# none. | Holds, both parts. |
| Integer overflow | The same | At build: Calor 4, C# 0. With the run: Calor 4, C# 3, because checked arithmetic stops the same three. Calor flags 2 of 4 controls, C# none. | Holds at build. The gap is one defect, the left shift, once run-time stops count. |
| Off by one | The same | No case in M1. | Not tested. |
| Missing case | C# ahead | No case in M1. | Not tested. |
| Resource leak | C# ahead; Calor detects none | No case in M1. | Not tested. |
| Injection | Unknown | Path: both 3 of 3, and both flag the same control. Command †: both 3 of 3. SQL: Calor 3 of 3, C# 0 of 3; Calor flags 1 of 3 controls. | Two classes tie. The SQL row depends on who knows the subject's sink (section 18, item 3). |
| Scalar contract | Both detect; `proof` at build for Calor, `run` for C# | Calor: 3 `proof` under `--verify`, 3 `run` by default, no reference flagged. C#: fixtures not written. | Calor half holds. C# half pending #1813. |
| Effects, direct and laundered | `unmatched` for C#, unless a public analyzer is found | Calor: 6 `build-error` with its defaults, no reference flagged. C#: fixtures not written. | Pending #1813. Nothing here says C# cannot state it. |

Section 10 closed with a conditional summary: if the effect rows read `unmatched` and the
spec-free rows read tie or C# ahead, Calor's measured advantage is effect checking and
build-time contract proof. Its second premise is false. In three spec-free classes that
pass rule 5, only Calor detects: index out of bounds (4), SQL injection (3) and one
overflow. So that summary is not the one M1 supports.

**What M1 supports.**

1. Over the five paired classes that pass rule 5, `csharp-equipped` detects nothing that
   `calor-equipped` misses: 8 both, 8 only Calor, 0 only C#, of 16 defects.
2. The eight Calor-only detections cost false alarms: 5 of 18 controls flagged, against 1.
3. Every Calor-only detection is a warning from `--analyze`. None fails the `calor` build,
   and `calor` with its defaults reports none of them.
4. Three of the eight rest on the SQL subject's sink name, which Calor's analysis has built
   in and no C# rule knows.
5. With defaults, the only build-time detections are plain C#'s two null warnings and
   Calor's six effect errors. Calor's guards and checked arithmetic stop six more at run.

**What M1 cannot show.**

- **A class where C# leads.** Section 5 added missing case and resource leak because
  Calor is expected to lose them. M1 has no case in either, nor in off by one. The zero in
  the "Only C#" column is partly a fact about which subjects exist.
- **Anything about the nine seeded pairs on the C# side**, until #1813.
- **A rate.** 32 defects in 10 classes, two to four per class, written by this project to
  exercise its own checkers. The counts describe these programs.

**Headroom, for section 12.** A class has headroom when `csharp-equipped` leaves a defect
without a signal.

| Reading | Classes |
|---|---|
| Headroom, reportable | Index out of bounds (4 of 4), SQL injection (3 of 3, with the sink caveat), integer overflow (1 of 4) |
| Headroom, withheld by rule 5 | Division by zero (4 of 4) |
| No headroom | Null dereference, path traversal; command injection (withheld) |
| Not known | The three spec-bearing classes, pending #1813 |

On this evidence an agent benefit run could be built on index out of bounds now, and on
division by zero once it has a fourth control. In both, what Calor adds is a warning, so
such a run would measure whether an agent acts on a warning it can ignore.

**Checks.** `DetectionMatrixTests`, 51 tests. Step 5 adds two: the report's arithmetic on
a hand-made matrix with all four paired cells, an excluded case and an unmatched class;
and the real report's reportable classes, paired totals and headroom per class.

Decisions this step leaves for the maintainer, continuing section 19's list:

14. **Cases for the three empty classes.** Off by one, missing case and resource leak have
    no M1 case, and two of them are the classes where C# is expected to lead. Add subject
    cases for them before any M1 number is cited (recommended), or leave them to M2.
    Taken up on 2026-12-08 at the maintainer's request; section 21 is the record.
15. **Rule 5 in the report.** Marked and kept out of totals (done here), or left out of
    the report altogether as the rule's wording says.

## 21. Cases for the three empty classes (2026-12-08)

Section 20 ended with decision 14: off by one, missing case and resource leak had no case,
and two of them are classes where C# was expected to lead. This section adds 27 cases, 4
defects and 5 controls per class. Every number stays `non-independent` (rule 7) and out of
the public surface (rule 8).

**The note rules 6 and 7 ask for.** The three classes were fixed in section 5 before any
run. Their cases were not: they were written on 2026-12-08 by the same agent session that
had just read the first M1 report and section 10's predictions. Their `origin` is
`authored`, a new value, so no table can mix them with the benchmark subjects. A reader
should weigh them as cases whose author knew which result each side expected.

**What was done to limit that.**

- Shapes come from the public weakness descriptions, not from either side's checkers:
  CWE-193 (off by one), CWE-478 (missing default case) and CWE-772 (resource not released).
- Everything was fixed before any case ran under any condition: the three Calor programs,
  the 27 twins, the witness inputs, and each class's property, oracle and counted codes in
  `classes.json`. The C# codes were taken from the rule titles of the pinned analyzers.
- The Calor programs were compiled once before that, with `calor` and its defaults, only
  to get syntax and effect rows right. That compile forced two changes. The file-reading
  functions gained `alloc` in their effect row. One pair first read a `FileStream`, whose
  members have no effect contract (Calor0411), and was rewritten to read through
  `File.OpenText`. The same compile showed Calor0501 and Calor0502 warnings on two match
  statements; nothing was changed for them.
- After the first matrix run nothing was edited: no program, twin, witness or class entry.
  All 27 cases were admitted on that run, with the same observation on every input in both
  languages. Section 22 records two later edits that came from review, one twin's
  arithmetic grouping and two descriptions; no cell changed.

**Where they live.** `tests/TestData/DetectionMatrix/programs/<class>.calr.inc`, one file
per class, each case one module-level function compiled alone as a subject's is. The
`.calr.inc` extension follows `bench/phase0-agent-native/buildability/1255/`. A tracked
`.calr` file is read by the formatter, effect-row and legacy-dialect inventories of the
compiler tests, and these fixtures are not part of what those measure. The subjects under
`benchmarks/` are untouched.

**The cases.**

| Class | Defects | Controls |
|---|---|---|
| Off by one | `SumPastEnd` (loop runs through the index equal to the length), `SumMissingLast` (loop stops before the last element), `LastPastEnd` (reads `items[items.Length]`), `CountInclusiveShort` (`high - low` for an inclusive count) | `SumAll`, `LastElement`, `CountInclusive`, `SumOfGaps` (stopping one before the last index is correct), `SumOneBased` (running through the length is correct, the index is `position - 1`) |
| Missing case | `LabelWithoutGreen` (match expression over an enumeration, one member has no arm), `DelayWithoutDefault` (match statement, one member has no arm and there is no default), `SignWithoutZero` (relational arms with a gap at zero), `GateWithoutClosed` (match over `bool` with no arm for `false`) | `Label`, `Delay`, `Sign`, `Gate` (the same four, complete), `Fee` (an if chain that ends in `else`) |
| Resource leak | `FirstLineNeverClosed`, `FindLineLeavingEarly` (a return inside the loop skips the close), `ParseNumberUnprotected` (parsing throws and the close is skipped), `WholeTextNeverClosed` (reader from `File.OpenText`) | `FirstLine`, `FindLine`, `WholeText` (the same in a `using` block), `ParseNumber` (close in `finally`), `ReadWhole` (`File.ReadAllText`) |

`GateWithoutClosed` is the one shape chosen with a checker in view: section 5 says
Calor0500 covers `bool`, so one `bool` case was included to exercise it.

**Left out, on purpose.** Four controls a reviewer could fairly call defects: a match with
an arm for every named member and no default (the compiler warns with CS8524, and a cast
integer does fall through); `items[items.Length - 1]` with no check for an empty array; a
reader closed with `Dispose()` and no `finally`; and a function that returns the open
reader to its caller. Each would have been a false alarm or a miss by construction.

**Two new oracles.**

- `expected-result`: each input carries the value a correct function returns. A call that
  throws, or returns anything else, is a violation.
- `open-file`: after the call has returned or thrown, the runner tries to open the input
  file for exclusive use. That fails while any handle still has it. A leaked handle is
  closed by its finalizer after a garbage collection, so the call and the look run inside
  a no-collection region, one input at a time. Seen to work on macOS; .NET uses `flock`
  on Linux as well, and the first Linux run of this section is CI's.

**What counts.**

| Class | Calor | C# |
|---|---|---|
| Off by one | Calor0927, and Calor0921 | CS0251, S4158, S3981 (array length comparisons), S2252 (loop condition true at least once) |
| Missing case | Calor0500 | CS8509, CS8524, CS8655, CS8846, S131 (switch without default), S126 (if chain without else) |
| Resource leak | none: Calor has no rule | CA2000, S2930 |

Off by one counts the index-out-of-bounds codes on both sides: a tool that reports the
overrun has reported the defect. No pinned C# rule is about a loop bound that is off by
one. Each new C# rule except S4158 has a known-positive row in the tests.

**Result.** All 27 admitted. Defects detected, then controls flagged.

| Class | `calor-default` | `calor-equipped` | `csharp-default` | `csharp-equipped` |
|---|---|---|---|---|
| Off by one | 0 of 4; 0 of 5 | 3 of 4 (warning); 3 of 5 | 0 of 4; 0 of 5 | 0 of 4; 0 of 5 |
| Missing case | 0 of 4; 0 of 5 | 0 of 4; 0 of 5 | 3 of 4 (warning); 0 of 5 | 4 of 4 (error); 0 of 5 |
| Resource leak | 0 of 4; 0 of 5 | 0 of 4; 0 of 5 | 0 of 4; 0 of 5 | 3 of 4 (error); 0 of 5 |

**Section 10, the three rows that were "not tested".**

| Class | Predicted | Observed | Reading |
|---|---|---|---|
| Off by one | Calor detects more at build, with more false alarms | Calor 3 of 4, C# 0 of 4. Calor flags 3 of 5 controls, C# none. | Holds, both parts, and the false-alarm part is the larger one. |
| Missing case | C# ahead | C# 4 of 4 equipped and 3 of 4 with the compiler's defaults. Calor 0 of 4 under both conditions. No control flagged. | Holds. Calor's rule did not report even the `bool` case. |
| Resource leak | C# ahead; Calor detects none | C# 3 of 4 equipped, 0 with defaults. Calor 0 of 4. No control flagged. | Holds. |

**Reading the off-by-one row.** Calor0927, the off-by-one rule itself, fired once, on
`SumPastEnd`. The other signals are Calor0921. It fired on six of the seven functions that
index an array, every one except `SumAll`: three defects and three controls. `SumMissingLast` reads only valid indices, so the warning there is about an
overrun that cannot happen; it counts as a detection by the matrix's rule, and is not one
in substance. `SumOfGaps` has the same loop bound and is a control. Counting Calor0927
alone, the row would read 1 of 4 detected and 0 of 5 flagged. Neither side reports
`CountInclusiveShort`, which has no index at all.

**Reading the missing-case row.** The C# compiler reports the three match expressions
(CS8509) with no analyzer added; S131 adds the match statement. Calor0500 reported none.
`PatternChecker` visits match statements only, so a match expression under `return` is
never checked, and `Program.cs` constructs it without a type environment, so the type of
a matched parameter or local is unknown and the exhaustiveness check returns early. As
compiled today the rule can fire only when the matched expression is a literal. Calor0501
and Calor0502 do fire, wrongly, on every arm after the first of both enumeration match
statements, defect and control alike; they are not in the class and count for nothing.

**Reading the resource-leak row.** CA2000 reports the three leaks on normal paths, and
S2930 one of them. Neither reports `ParseNumberUnprotected`, where the reader is disposed
on the normal path and leaked only when `int.Parse` throws. CA2000 is off by default, so
plain C# reports none.

**The paired table, restated.** `calor-equipped` against `csharp-equipped`, the same
admitted defects; † fails rule 5.

| Class | Defects | Both detect | Only Calor | Only C# | Neither | Headroom |
|---|---|---|---|---|---|---|
| Null dereference | 2 | 2 | 0 | 0 | 0 | 0 of 2 |
| Division by zero † | 4 | 0 | 4 | 0 | 0 | 4 of 4 |
| Index out of bounds | 4 | 0 | 4 | 0 | 0 | 4 of 4 |
| Integer overflow | 4 | 3 | 1 | 0 | 0 | 1 of 4 |
| Off by one | 4 | 0 | 3 | 0 | 1 | 4 of 4 |
| Missing case | 4 | 0 | 0 | 4 | 0 | 0 of 4 |
| Resource leak | 4 | 0 | 0 | 3 | 1 | 1 of 4 |
| SQL injection | 3 | 0 | 3 | 0 | 0 | 3 of 3 |
| Command injection † | 3 | 3 | 0 | 0 | 0 | 0 of 3 |
| Path traversal | 3 | 3 | 0 | 0 | 0 | 0 of 3 |
| Total, without † (the three spec-bearing classes are still not drawn) | 28 | 8 | 11 | 7 | 2 | |

Controls flagged over the same eight classes: `calor-equipped` 8 of 33, `csharp-equipped`
1 of 33. The whole matrix is now 95 cases and 380 cells; 90 cases are admitted, 44 defects
and 46 controls, and the five excluded are the five of section 17.

**What this changes in section 20.**

1. Its first finding no longer holds. `csharp-equipped` detects 7 defects that
   `calor-equipped` misses, all in missing case and resource leak. Calor detects 11 that
   C# misses. Each side is blind in whole classes.
2. The false-alarm gap widened: 8 of 33 against 1 of 33. All eight are `--analyze`
   warnings, and three are the off-by-one controls.
3. With defaults, plain C# now has five build-time detections (two null, three missing
   case) and Calor six (the effect errors); Calor's guards and checked arithmetic still
   stop six more at run.
4. Section 20's "a class where C# leads" is no longer missing. Its other two limits stand:
   nothing on the C# side of the seeded pairs until #1813, and no rate. There are 44
   defects in 13 classes, two to four per class, all written by this project.

**Headroom, for section 12.** Off by one has headroom on paper, 4 of 4, but Calor's signal
there flags three of five correct programs, so an agent run on it would mostly measure
how an agent treats a warning that is often wrong. Resource leak has 1 of 4 and Calor
detects none of the four. Missing case has none. Section 20's shortlist is unchanged:
index out of bounds first.

**Found on the way, about the compiler.** Not fixed here.

- Calor0500 cannot fire on a match over a parameter or a local (above).
- Calor0501 and Calor0502 report the arms after the first enumeration arm of a match
  statement as unreachable or duplicate.
- Calor0921 reports `items[items.Length - 1]` behind a check that the array is not empty,
  and `items[position - 1]` in a loop from 1 to the length.

**Checks.** `DetectionMatrixTests`, 63 tests. This section adds 12: the index of the 27
authored cases, the outcomes of the three classes under the four conditions, and 10
known-positive rows for the new C# rules. The report test now holds the restated totals.

Decisions this section leaves for the maintainer, continuing the list:

16. **Calor0921 in the off-by-one class.** Counted (done here: 3 of 4 detected, 3 of 5
    flagged), or Calor0927 alone (1 of 4, 0 of 5).
17. **Where the authored programs live.** `.calr.inc` fixtures of the matrix (done here),
    or promoted to benchmark subjects under `benchmarks/` with their active-syntax copies,
    which brings them into the compiler's inventories and ledgers.

## 22. Controls for the two withheld classes, and a review of the new twins (2026-12-09)

Two classes failed rule 5 in every report so far: division by zero had 3 admitted controls
for 4 defects, and command injection had 1 for 3. This section adds three controls and
records a second session's review of the 30 authored twins. Numbers stay `non-independent`.

**How the three were chosen.** Each is the repaired form of a control the witness had
excluded in section 17. That leaves no choice of shape to the author, who had seen every
earlier result. The subjects are not edited and their excluded cases stay excluded;
decisions 5 and 6 are still open.

| New control | Repairs | The repair |
|---|---|---|
| `division-by-zero/DivisionInCappedLoop` | `SafeDivisionInLoopFromOne`, whose C# counter wraps to zero at `int.MaxValue` | The loop runs to `Math.Min(n, 1000)`. The four witness inputs are the excluded case's, `int.MaxValue` included. |
| `command-injection/QuotedEcho` | `SafeEscapedCommand`, whose `'\''` is undone by the backslash doubling | An embedded single quote is written `'"'"'`, which survives it. Seven attack inputs, the one that broke the original among them. |
| `command-injection/ListWithoutShell` | `SafeArrayExec`, which Calor refuses to build (Calor0410: a .NET member it calls has no effect contract) | `Process.Start("ls", arguments)` with an argument array, which Calor has an effect contract for. No shell is started. |

As in section 21, programs, twins and witnesses were written before any condition ran,
after one compile with `calor` and its defaults for syntax. That compile added `alloc` to
one effect row. All three were admitted on the first run, in both languages.

**Result.**

| Control | `calor-equipped` | `csharp-equipped` |
|---|---|---|
| `DivisionInCappedLoop` | silent | silent |
| `QuotedEcho` | flagged, Calor0982 | flagged, SCS0001 |
| `ListWithoutShell` | silent | flagged, SCS0001 |

Neither default condition flags any of them. SCS0001 runs in SecurityCodeScan's audit
mode, which reports any argument of `Process.Start` whose origin it cannot see; it flags
the call that starts no shell as it flags the three defects. Calor0982 flags the quoted
echo, as it flagged the original.

**Every class now passes rule 5.** The paired table, `calor-equipped` against
`csharp-equipped`, over the ten classes both conditions read:

| Class | Defects | Both detect | Only Calor | Only C# | Neither | Controls flagged, Calor | Controls flagged, C# |
|---|---|---|---|---|---|---|---|
| Null dereference | 2 | 2 | 0 | 0 | 0 | 0 of 4 | 0 of 4 |
| Division by zero | 4 | 0 | 4 | 0 | 0 | 0 of 4 | 0 of 4 |
| Index out of bounds | 4 | 0 | 4 | 0 | 0 | 1 of 4 | 0 of 4 |
| Integer overflow | 4 | 3 | 1 | 0 | 0 | 2 of 4 | 0 of 4 |
| Off by one | 4 | 0 | 3 | 0 | 1 | 3 of 5 | 0 of 5 |
| Missing case | 4 | 0 | 0 | 4 | 0 | 0 of 5 | 0 of 5 |
| Resource leak | 4 | 0 | 0 | 3 | 1 | 0 of 5 | 0 of 5 |
| SQL injection | 3 | 0 | 3 | 0 | 0 | 1 of 3 | 0 of 3 |
| Command injection | 3 | 3 | 0 | 0 | 0 | 1 of 3 | 2 of 3 |
| Path traversal | 3 | 3 | 0 | 0 | 0 | 1 of 3 | 1 of 3 |
| Total | 35 | 11 | 15 | 7 | 2 | 9 of 40 | 3 of 40 |

The three spec-bearing classes are still not drawn, pending #1813. The whole matrix is 98
cases and 392 cells; 93 cases are admitted, 44 defects and 49 controls, and the five
excluded are the five of section 17.

**What the two classes add.** Division by zero is four more defects that only Calor
detects, with no control flagged by either side. Command injection is a tie on defects,
and the one class where equipped C# flags more controls than Calor.

**Review of the authored twins.** A second agent session read the 30 authored cases
against rule 2: control flow, types, API calls and string literals, the declared role,
and the witness inputs. It was given the files and the rule, not the results, and it
compiled and ran nothing. It found two things, and nothing shaped for or against an
analyzer.

- `off-by-one/SumOfGaps`: the twin wrote `sum += items[i + 1] - items[i]`, which groups
  as `sum + (a - b)`; the Calor function is `(sum + a) - b`. The two differ only when
  arithmetic is checked and the first sum overflows. The twin now reads
  `sum = sum + items[i + 1] - items[i]`.
- `missing-case/DelayWithoutDefault`: the witness expects 1 for Green, a value that came
  from the control and was not in the description. Both descriptions now state the
  intended table: 30 at Red, 5 at Amber, 1 at any other.

The matrix was rerun after both edits and no static row, witness observation or cell
changed. This review is the same kind as step 2's. It is not the independent reviewer
rule 8 asks for before any number is made public.

**Checks.** `DetectionMatrixTests`, 64 tests. This section adds one, the outcomes of the
three controls; the index test now counts 30 authored cases, and the report test holds
that every class is reportable, the totals above and the controls flagged.
