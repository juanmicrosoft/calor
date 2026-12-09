# Roadmap amendment: a strict verified core

**Status:** Approved by the maintainer on 2026-12-07; §8 records the seven decisions. Every recommendation in the body was accepted, so where the body says "recommended", read "decided". Applied the same day: #1966 (VC-1) and #1967 (VC-3) are filed, and every text change in §6 is made. One reading in VC-4 was wrong and is corrected there.
**Date:** 2026-12-07
**Baseline:** `origin/main` at `8282b7d73` (version `0.30.0` in `Directory.Build.props`). Every code and document reference below was read at that commit. Nothing was built or run for this draft.
**Author:** Juan Rivera (with Claude Code)
**Amends:** [`roadmap-0.31-0.39.md`](roadmap-0.31-0.39.md) (one 0.35 exit criterion, one scorecard row), [`2026-11-30-verification-depth-loops-old-termination.md`](2026-11-30-verification-depth-loops-old-termination.md) (§4, §6 and §7 item 4), and the bodies of #1662, #1843, #1868, #1881, #1888, #1889 and #1890. Files #1966 and #1967.
**Prompted by:** a Copilot proposal of 2026-12-07 for an "enforceable verified subset", and the Stage 1 report published 2026-12-06 (`bench/phase0-agent-native/epochs/eval-030-stage1-c6/`).

---

## 0. The claim

> For a named set of pure functions, a strict run fails unless every contract a human froze is
> proven. Everything outside that set stays runtime-checked and is labelled as such.

The Copilot proposal asks for the same thing in wider terms: functional correctness, exception
safety and termination, composed across packages, with a trusted toolchain. Its code claims are
correct (§1). Most of its work items already exist as 0.35 issues (Appendix A). This amendment
adds only the three pieces the roadmap lacks:

1. a **strict mode** in which "not proven" is a failure, not a success (VC-2);
2. a **pilot set** of domain modules with frozen contracts and seeded mutants, so that
   "meaningful specification" is a count and not a judgement (VC-1);
3. an **admission rule** that says which code may enter the verified core (VC-3, decision only).

It does not propose a "verified build", the word "verified" in any public text, or any claim that
code is free of bugs. A proof here means: the body satisfies the stated contract, under the
modeled semantics, for a function inside the modeled surface.

## 1. Evidence

| Fact | Source |
|---|---|
| `calor verify` exits 1 only for a missing file, a compile error or a refuted contract. Unknown, timeout and unsupported exit 0. | `src/Calor.Compiler/Commands/VerifyCommand.cs:150-154`, `:247` |
| A body with a `var` binding is refused. The encoder's own summary lists loops, calls and effects as outside its surface. | `src/Calor.Compiler/Verification/Z3/Z3Verifier.cs:1320`, `:753-760` |
| A proof that touches a string, array or user-type term is reported `assumed`, and its runtime check is kept. | [`0.35.md`](roadmap-0.31-0.39/0.35.md), epic #1662 "Why"; `website/content/guides/verification-guarantees.mdx` §"Modeling boundaries" |
| The converter writes no contracts. | [`0.35.md`](roadmap-0.31-0.39/0.35.md), #1853 baseline |
| Obligation verification (index bounds, call-site refinements) has no CLI or build switch. | [`0.35.md`](roadmap-0.31-0.39/0.35.md), #1868 baseline |
| With `--verify`, a clean `proven` postcondition loses its runtime guard by default. | `src/Calor.Compiler/Program.cs:138-142`, `:306` |
| A weakening check between a frozen and a final file already exists. | `VerifyCommand.cs:78-83` (`--weakening-check`, gates doc Annex A-1.3) |
| Stage 1: 200 of 200 runs passed the hidden suites, with 0 escaped defects in every arm, C# included. | `eval-030-stage1-c6/README.md`, opening section |
| Stage 1, penalised pool (two pairs), shipped-primer Calor arm over C#: cost 1.567 [1.490, 1.649], iterations to green 1.101 [0.911, 1.343], 90% intervals. Close rule "not resolved". | `eval-030-stage1-c6/README.md`, "Item 6" |
| July 2026: zero escaped bugs from either arm across about 165 runs; the benefit gate was parked as unfalsifiable at fixture scale. | [`agent-native-strategy.md`](agent-native-strategy.md) §9 |
| The 0.32 replication expects *d* = 2, the "specifications were present" reading. Under it, "the 0.35 exit report counts only Proven obligations as a difference from equipped C#". | [`0.32.md`](roadmap-0.31-0.39/0.32.md), #1816 Part A, outcome S |
| The proof-claim count is 14 consecutive green UTC days, and it restarts when an existing sweep verdict changes. The first green scheduled run of the successor packet was recorded on 2026-12-06. | `docs/release-policy.md` §"Soundness sweep gate"; `docs/plans/0.31-toolchain-and-sweep-record.md` (#1952) |

Three readings follow.

- **A defect-rate advantage cannot be shown on these tasks.** Two instruments, five months apart,
  both read zero against zero. A plan justified by "agents write fewer bugs in Calor" has no
  instrument to confirm it.
- **Under the expected outcome of #1810, `proven` is the only difference left.** A runtime guard
  is what an assertion gives C#. So the question 0.35 has to answer is narrower than "more
  proofs": which defects does a build-time proof reject that an executable assertion and a test
  suite let through?
- **The binding constraints are the model demotions and the missing contracts, not loops alone.**
  A strict mode at this commit would admit only scalar functions made of `let`, `if` and
  `return`. The 0.35 order (inventory, then #875, #1851 and #1862, then loops) already reflects
  this. `List<T>` has no issue.

## 2. Terms

- **Clean proven.** Status `proven`, not vacuous, with an empty assumption set. This is the
  existing guard-elision rule (`verification-guarantees.mdx`, "The Seven Statuses").
- **Strict mode.** A run of `calor verify` that fails unless every obligation in scope is clean
  proven. Defined in VC-2.
- **Frozen contract.** A postcondition or parameter refinement committed before the
  implementation it constrains is written or changed. `--weakening-check` compares a frozen file
  with a final one.
- **Kernel.** A module of domain logic with an empty effect row on every function, taken from the
  benchmark pairs by the rule in VC-1.
- **Kill table.** For a set of seeded mutants of a kernel, the count caught by each channel:
  refuted at build, runtime guard, held-out test, survived.
- **Verified core.** The functions that pass the admission rule of VC-3. No code is in it today.

## 3. Items

The two new items were filed on 2026-12-07 as #1966 and #1967.

| Item | Action | Milestone | Size | Depends on | Displaces |
|---|---|---|---|---|---|
| VC-1 Kernel stratum, frozen contracts and kill table | new (#1966), extends #1843 | 0.35 | M | #1853, #1843 | see below |
| VC-2 Strict mode on `calor verify` | amend #1868 (option A gains a strict rule) | 0.35 | S | #1853, #1868 | decision-only; implementation is the issue #1868 already files |
| VC-3 Admission rule for the verified core | new decision record (#1967) | 0.35 | S | VC-1 before value | decision-only |
| VC-4 Clause keywords and the edition | amend #1784, or #1881, #1888 and #1890 | 0.32 | S | — | text-only |
| VC-5 Callee contracts inside bodies | named follow-up, not scheduled | after 0.35 | L | VC-1 after value, #1864 | none until scheduled |
| VC-6 Exception freedom as a separate label | named follow-up, not scheduled | after VC-5 | L | VC-5 | none until scheduled |

**Displacement for VC-1.** Stage 1 item 8 read "not measurable" for null, missing case and
resource leak, which holds the conditional rows of epic #1872 (#1869, #1871, #1870) under their
own rule. VC-1 claims the capacity of #1871 while it is held. If the #1645 re-run (#1816 Part B)
later reads a class above threshold and lifts the hold, VC-1's kill table is marked "may slip" and
its before and after yield stays. Without that hold, VC-1 is new capacity and should be refused
unless something else is named.

### VC-1 — Kernel stratum, frozen contracts and kill table

**Why a second set.** #1843 measures proof yield on converted MediatR, Serilog and
FluentValidation modules. Those are generic plumbing: delegates, dependency injection, user
types. They show what the verifier does on legacy code. They do not show what it does on the
code this amendment is about, which is new domain logic an agent writes under a contract.

**Selection rule, fixed here so the set is not chosen by its results.** Every pair in categories
W1 and W2 of `bench/phase0-agent-native/categories.json`, plus the three W5B pairs, that has a
0.30 reference under `tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs/<pair>/reference/calor/`.
At the baseline commit that is 11 modules:

| Kernel | Functions | Postconditions | `var` bindings | Loops |
|---|---:|---:|---:|---:|
| W1-001-temperature-converter | 5 | 9 | 0 | 0 |
| W1-002-usage-billing | 5 | 10 | 0 | 0 |
| W1-003-ledger-rules | 15 | 5 | 13 | 6 |
| W2-001-int-stats | 5 | 2 | 6 | 3 |
| W2-002-parity-encoder | 4 | 4 | 5 | 3 |
| W2-003-window-stats | 4 | 1 | 8 | 4 |
| W2-004-interval-clip | 4 | 3 | 9 | 4 |
| W2-005-scheduler | 13 | 6 | 11 | 8 |
| W5B-001-shipping-quote | 6 | 1 | 0 | 0 |
| W5B-002-loyalty-points | 6 | 1 | 0 | 0 |
| W5B-003-request-quota | 6 | 1 | 0 | 0 |
| **Total** | **73** | **43** | **52** | **28** |

Counts are line-pattern counts (`grep -cE` for `func `, `=> `, `var ` and `while|for|each ` at
line start after indentation) on the reference sources. They are approximate and the first run of
the #1853 counter replaces them. Five modules have no `var` and no loop; six have both. The set
therefore measures the scalar surface that exists today and the surface #1876 is meant to open.

Excluded by the rule: N1 (neutral tasks), W3, W5A and W5C (effect boundaries, not contracts), and
the six `W-00N` pairs. If fewer than six kernels compile on their own with default
`Program.Compile` options, the stratum reads "not measurable" and the corpus set alone carries
the 0.35 exit criterion.

**Work.**

1. Copy the references to `bench/proof-yield/kernels/<pair>/` with source path and commit. No file
   under `bench/phase0-agent-native/pairs/` changes; the frozen-originals rule of #1766 holds.
2. Add the stratum `kernel` to the manifest of #1843 (`bench/proof-yield/manifest.json`), with two
   layers. `as-authored` is the reference unchanged. `hand` follows #1843's coverage rule: every
   public function has at least one refinement or postcondition true of the code, or a manifest
   line saying why not. Both layers are frozen contracts from the commit that adds them.
3. Report proof yield per layer with the #1853 counter. No second counter.
4. **Mutants.** Apply a fixed operator list mechanically to every function body of the `hand`
   layer: comparison boundary (`<` and `<=`, `>` and `>=`), integer constant plus and minus one,
   arithmetic operator swap, operand swap on non-commutative operators, branch removal. Every
   mutant the tool can produce is kept; none is selected by hand. The three W5B seeded defects are
   added as a separate, labelled row.
5. **Kill table.** For each mutant, record the first channel that catches it, in this order:
   `build-refuted` (`Calor0711` or `Calor0712`, or a failed obligation), `runtime-guard` (a
   contract guard fires under the pair's held-out suite), `test` (a held-out test fails with no
   guard firing), `survived`. A survivor is hand-classified as equivalent or missed, and the
   classification is committed. The channel names follow the registered order in
   `docs/plans/agent-native-gates.md:252-263` where they overlap.
6. Run step 5 twice: at the 0.35 entry commit (#1843's *entry commit*) and at the release commit.

No agent runs. Steps 1 to 6 are deterministic tooling and cost nothing under rule 4.

**What the table can and cannot say.** `build-refuted` minus the mutants that `runtime-guard`
would also have caught is a proxy for what a build-time proof adds over an executable assertion
with the same tests. It is not a comparison with C#: no C# arm is mutated. The mutants are
mechanical and the contracts are written by the maintainer and AI agents, so the result is
detection at fixture scale, non-independent. Every publication says so.

**Done when.** The manifest names the kernels and skipped candidates; `before.json` carries the
kernel stratum; the kill table is committed for the entry commit with the survivor
classification; a test checks that the status counts and channel counts sum to their totals;
`eng/test-manifest.json` is updated.

### VC-2 — Strict mode on `calor verify`

Amends #1868. The decision is still the maintainer's; this adds a rule to option A and changes
nothing in options B and C.

Under option A, `calor verify` gains a strict option (spelling chosen with the decision) with
these rules:

1. **Scope.** Both channels: postconditions and parameter refinements, and every
   `ObligationTracker` obligation. A run that covers one channel is not strict.
2. **Pass.** Every obligation in scope is clean proven. A satisfiable parameter refinement is not
   a proof and never counts (#1843 baseline: `calor verify` adds it to `Proven Rate` today).
3. **Exit codes.** 0 for pass. 1 for a refuted contract, a failed obligation, a compile error or a
   missing file, as today (`docs/cli/verify.md:71-79`). 2 is left alone: `--weakening-check`
   already returns it for a usage error. A new code 3 means "nothing refuted, not everything proven": at least one
   `assumed`, `unknown`, `timeout`, `unsupported`, `unavailable` or vacuous result. An agent
   needs to tell "the code is wrong" from "the prover could not decide".
4. **Coverage.** A public function with no postcondition and no refinement is listed as
   `uncovered`. Whether `uncovered` alone makes the run exit 3 is part of the decision. The
   recommendation is yes, with a per-function exemption that is written in the source and
   counted in the output.
5. **Guards.** A strict run reports; it emits no C#. If option B is ever taken, a build that opts
   in to strict keeps every runtime guard, proven or not (§5, rule 1).
6. **Off means unchanged.** Default `calor verify` output, exit codes and emitted C# are
   byte-identical with the option off. This is the requirement #1868 already sets.

Under the definition #1800 records, "a check that runs only when asked for is not breaking", so
strict mode needs no edition carve-out. It also sits inside #1800 candidate 4 option (a).

**Release note constraint.** A release that prints a strict pass count publishes a `proven`
column, which is a proof claim under `docs/release-policy.md`. It needs the 14-day green count.

### VC-3 — Admission rule (decision record)

Record in `docs/plans/0.35-verified-core-admission.md` which functions may be called part of the
verified core. Recommended rule, each clause checkable by the compiler:

1. The function declares an empty effect row.
2. Every parameter and result type is in the modeled set of `docs/verification-modeled-forms.md`
   with a status that can reach clean proven at that release.
3. It calls only functions that pass this rule. A call to anything else puts the caller outside
   the core until VC-5 defines trusted, disclosed callee contracts.
4. It contains no raw C# and no preserved member.

The effect row is the reason this is enforceable in Calor and not in C#: a boundary between
checked and unchecked code needs something the compiler already tracks. The record is written
after VC-1's before value exists, so the rule is tested against 73 real functions before it is
fixed. It changes no compiler behaviour.

### VC-4 — Clause keywords and the edition

A conflict to resolve before the 0.32 cut-off, independent of the rest of this amendment.

- #1881 and #1888 add `invariant` and `decreases` as bare keywords with a lexer keyword entry.
  #1890 adds `old(...)`. All three are in 0.35.
- #1800 defines a breaking change to include "reserving a word that could be used as an
  identifier", and the edition is declared at the 0.32 exit (#1805).

Read from the issue bodies, none of the three says the word is contextual. Not verified: whether
the 0.30 parser can accept them contextually in clause position without reserving them.

| Option | Cost |
|---|---|
| (a) Contextual: recognised only as a clause line under a loop or function header, and `old` only inside a postcondition | Parser work in #1881, #1888 and #1890; a test that each word still works as an identifier elsewhere |
| (b) Reserve the three words inside the window | One row each in the #1784 record; the rewrite (#1803) migrates any identifier that uses them |
| (c) Leave as filed | The words are reserved after the edition is declared, against the promise |

Recommended: (a), with (b) as the fallback if the parser cannot do it. Either is a text change to
existing issues.

**Correction, 2026-12-07.** The first bullet above is wrong about `invariant`. It is already in
the 0.30 keyword table (`Parsing/Lexer.cs:76` at `8282b7d73`), where it introduces a type-level
invariant (`Parsing/Parser.cs:1039`), so #1881 reserves nothing. The conflict is real for
`decreases` and `old` only; neither is in the table. The decision (D4, contextual) is unchanged.
**Parser check, 2026-12-07** (`origin/main` at `069bd3ace`, Debug build, ten probes, no compiler
change; full table on #1784). The parser alone cannot make `decreases` contextual. In statement
position an identifier followed by `(` is a call, so `decreases (n - i)` already compiles when a
function of that name exists. Only the form without outer parentheses is free, and `CalorEmitter`
writes every binary expression with them (`Migration/CalorEmitter.cs:2308-2318`). `old(x)` needs
no parser change; inside `=>` it is a question of what the call means, and a declared function
named `old` compiles there today. Three options are on #1784.

**Decided 2026-12-07, revising D4 for `decreases` only.** `decreases` is reserved inside the 0.32
window, which is the fallback D4 named: one row in the window record, compiler support under
#1793, a rewriter rule under #1806, and the keyword-table entry at #1803. `old` is not reserved.
Inside `=>`, `old(e)` is the entry value unless `old` binds to a declared callable, and one
narrow 0.32 row makes an unbound call to `old` inside `=>` an error from #1803, so that no
compiling program changes meaning in 0.35. Both rows are on #1784 and have to be in the window
record at the cut-off. Not checked: whether #1793 has room for them.

### VC-5 and VC-6 — Named follow-ups, not scheduled

- **VC-5, callee contracts inside bodies.** By the encoder's own summary
  (`Z3Verifier.cs:753-760`; read, not run), a body that calls another function is outside the
  encodable surface. If so, any postcondition on `QuoteTotal` in W5B-001, whose body only calls
  three other functions, would be `unsupported`. Modular reasoning (check the callee's
  precondition at the call, assume its postcondition after it) is what turns proved functions
  into a proved module. VC-1's entry-commit run confirms or corrects this reading.
  It needs termination for any function called from a contract (#1889) and a disclosed-assumption
  form for callees outside the core. #1864 covers call-site preconditions for class members; no
  issue covers assuming a callee's postcondition in a caller's proof.
- **VC-6, exception freedom.** Native Calor traps on overflow, so "no unexpected exception" means
  an obligation on every arithmetic operation, division and index. It is a second label, reported
  apart from contract proofs, and never implied by them.

Neither gets a milestone here. Under the adopter fallback 0.36 is held and 0.37 to 0.39 are
gated, so their placement is a maintainer decision (§8, D5).

**Out of scope, with no follow-up:** heap frames beyond what the strategy's Phase 2b scopes,
`List<T>` and other user-type sorts, aliasing beyond the pairwise rule, `async`, concurrency, and
proof certificates. Code of that kind stays outside the core, tested and runtime-checked.

## 4. Gates and readings, fixed before any number exists

**Entry.** VC-1 and VC-2 start with #1662: sweep green for the proof-claim count, and the #1816
consequence applied. The outcomes of #1810 map as follows.

| #1810 outcome | Effect on this amendment |
|---|---|
| L, language effect | Proceeds as written. |
| S, specifications were present | Proceeds, and VC-1's kill table becomes the main 0.35 evidence for the one difference outcome S leaves: `proven`. |
| N, not adjudicated, or D, declined | Proceeds as measurement only. No release text cites the kill table as a benefit. |

**Readings at the 0.35 release commit**, on the `hand` layer of the kernel stratum. The maintainer
confirmed these thresholds on 2026-12-07 (§8, D7), before the entry-commit run. None changes
after that run.

| Reading | Rule | Consequence |
|---|---|---|
| **Core viable** | At least half of the frozen contracts are clean proven, and `build-refuted` catches at least one mutant class that `runtime-guard` and `test` both miss on the same suite | VC-5 may be scheduled; the admission rule (VC-3) may be cited in documentation |
| **Core narrow** | The first condition holds only for the five modules without `var` or loops | VC-5 held; the documentation scopes the claim to loop-free scalar code |
| **No increment** | No mutant is caught by `build-refuted` that `runtime-guard` or `test` would miss | VC-5 and VC-6 are not scheduled; strict mode stays a report; #1698's hypothesis narrows as outcome S already describes |
| **Not measurable** | Fewer than six kernels qualify, or the survivor classification is incomplete | No reading; nothing is scheduled or dropped on it |

Expected at the entry commit, as an inference from the code and not a measurement: the five
loop-free modules prove most of their scalar postconditions, the six others are almost entirely
`unsupported`, and every postcondition over a function that calls another function is
`unsupported`.

**Agent cost is not measured by this amendment.** Iterations to green under strict mode need a
paid run with its own Annex A registration, pinned model, ceiling and null pass. Until one is
authorised (§8, D6), the row reads "not measured". An unmeasured item is not a zero.

## 5. Soundness rules added to the depth plan's §4

1. **Strict never elides.** Any build that opts in to strict keeps all runtime guards. A proven
   guard that fires is then a verifier defect found at run time, not a silent wrong answer. The
   history of false proofs deleting failing checks (D3, D12, D14) is the reason. Guard elision
   stays available outside strict mode, under its existing rule and the one-milestone hold of the
   depth plan's §4.3.
2. **`assumed` fails strict.** A named assumption is a disclosed gap, not a proof.
3. **Frozen contracts are compared, not trusted.** A strict run on a kernel also runs
   `--weakening-check` against the frozen layer and fails on a weakened `requires` or `=>`
   conjunction.
4. **Every new form needs a killed mutant.** This extends the depth plan's fixture rule (§4.4) and
   #1886: a contract form enters `ModeledForms` only with a fixture in which a seeded bug is
   `refuted`.

## 6. Text changed (approved and applied 2026-12-07)

- **`roadmap-0.31-0.39.md`, 0.35 exit criteria, first bullet.** Append: "The same report carries
  the kernel stratum (#1966) with its kill table at the entry and release commits, or 'not
  measurable' under that issue's rule. The kill table may slip without holding the release; the
  before and after yield on the kernel stratum may not."
- **`roadmap-0.31-0.39.md`, §3 scorecard, new row.** Capability: "A run that fails unless
  contracts are proven". At 0.30: "None. `calor verify` exits 0 on unknown, timeout and
  unsupported (`Commands/VerifyCommand.cs:150-154`); obligation verification has no CLI
  surface." Addressed by: "#1868 (0.35)".
- **Depth plan §4.** Add the four rules of §5 above.
- **Depth plan §6, coverage.** Add the kernel stratum beside the corpus and `samples/`.
- **#1868.** Add the strict rule of VC-2 to option A's row and to "What the record contains".
- **#1843.** Add the stratum `kernel` to step 1 and to `before.json`; link #1966.
- **#1881, #1888, #1889 and #1890.** The outcome of VC-4 as revised: `decreases` reserved in the 0.32 window, `old` contextual, with both rows recorded on #1784. The depth plan's §7 item 4 carries the same note.
- **#1662.** Two rows in the work table, for #1966 and #1967.

No Annex A entry changes. No exit criterion is removed.

## 7. What this amendment does not do

- It authorises no paid run and changes no registration.
- It adds no default-on check, no hard error and no change to emitted C#.
- As drafted it filed no issue and edited no issue body. After §8 was answered, #1966 and #1967 were filed and the bodies of #1662, #1843, #1868, #1881, #1888, #1889 and #1890 were amended.
- It does not claim that Calor code is verified, proven or bug-free in any public text. If a
  public sentence is ever written, the form is: "N of M frozen contracts in the named modules are
  proven at commit X; the rest are checked at run time."
- It does not reopen #1800, the edition promise, the adopter fallback or the F1/F2 choice.

## 8. Maintainer decisions (2026-12-07)

The maintainer answered all seven on 2026-12-07 and took the recommended option each time.

| # | Decision | Options | Decided |
|---|---|---|---|
| D1 | Adopt the claim in §0 as the framing for 0.35 proof work | adopt; adopt as measurement only; decline | **Adopt as measurement only** until the §4 reading exists. No public text claims a verified core before then. |
| D2 | Kernel stratum (VC-1) and its displacement | add, claiming #1871's held capacity; add as "may slip"; decline | **Add, claiming #1871's held capacity.** |
| D3 | Strict rule in #1868 option A (VC-2), including whether `uncovered` exits 3 | add with `uncovered` failing; add with `uncovered` reported only; decline | **Add with `uncovered` failing** (exit 3), with the counted per-function exemption of VC-2. |
| D4 | Clause keywords (VC-4) | contextual; reserve in the window; leave as filed | **Contextual**, then revised the same day after the parser check in VC-4: `decreases` is reserved inside the 0.32 window (option (b), for that word only); `old` stays contextual, by a resolution rule inside `=>`; `invariant` is already a 0.30 keyword. The spelling decided in the depth plan's §7 item 4 stands. |
| D5 | Where VC-5 and VC-6 go if the reading is "core viable" | a new milestone after 0.35; inside held 0.36 capacity under the fallback; decide at the 0.35 close | **Decide at the 0.35 close.** Neither is scheduled now. Input added 2026-12-08 (strategy review §12.4, decision S11): the by-cause table of non-proven obligations in the #1966 close-out. |
| D6 | A paid run for agent cost under strict mode | register with #1816 Part B; register separately later; none | **None** until the entry-commit kill table exists. Agent cost reads "not measured". |
| D7 | Thresholds in §4 | confirm; replace | **Confirmed** as written in §4. |

---

## Appendix A — The Copilot proposal against the tracker

| Proposal section | Already covered by | New in this amendment |
|---|---|---|
| 1. Define what "verified" requires; an opt-in profile that rejects unresolved obligations and empty verification | #1868 (opt-in surface), #1800 candidate 4, the seven statuses and the elision rule | VC-2: strict exit rule, exit code 3, `uncovered` |
| 2. Mutable locals, assignments, loop invariants, termination, `old` | #1876 (#1878 to #1883), #1877 (#1888 to #1891), #1661 | VC-4: keyword and edition conflict |
| 3. Compose across functions and packages; aliasing; external code | #1861 (#1864, #1863), strategy Phase 2b item 1, depth plan §8 on the `.calor-contracts.json` sidecar | VC-3 admission rule; VC-5 as a named follow-up |
| 4. Stop agents weakening the specification; impossible preconditions, trivial postconditions, known-buggy implementations | `--weakening-check`, `Calor0719`, #1885, #1886, #1801 | VC-1: frozen layers and the kill table; §5 rules 3 and 4 |
| 5. Trust in the toolchain; differential and mutation testing; proof artifacts | the soundness sweep (#1783, #1778, #1694), `docs/verification-runtime-differential.md`, depth plan §4; certificates declined in depth plan §8 | §5 rule 1: strict never elides |

Where the proposal and the roadmap differ:

- The proposal treats termination as required for a stronger profile. The depth plan keeps it a
  separate verdict that gates only contract-callable functions. This amendment keeps the depth
  plan's position.
- The proposal names mutable locals as the largest gap. The roadmap's evidence puts the model
  demotions and the absence of contracts first.
- The proposal asks for "independently reviewed acceptance contracts". The project has one human
  reviewer. This amendment replaces independence with a frozen layer, a mechanical weakening
  check and a kill table, and labels every result non-independent.

## Appendix B — One contract to watch

`TotalCovered` in `W2-004-interval-clip` sums `ends[i] - starts[i]` over two arrays and declares
`=> (result >= 0)`. Read from the source and not run: nothing in the signature requires
`ends[i] >= starts[i]`, so the postcondition may not hold for every input the refinements admit.
Today the body has `var` bindings and a loop, so the verdict is `unsupported` and only the
runtime guard decides. If that reading is right, this is a contract that passes its tests, sits
in a pure function, and would be refuted once #1878 and #1882 land. Whether it is refuted, proved
under an invariant, or shown to be a misreading here is a useful first result for VC-1 either way.
