# Verification depth: mutable state, loop invariants, termination and `old()`

**Status:** Scheduled into milestone 0.35 as epics #1876 and #1877. Decisions recorded 2026-11-30 (§7).
**Date:** 2026-11-30
**Baseline:** `origin/main` at `109d74f1c` (version `0.30.0` in `Directory.Build.props`)
**Author:** Juan Rivera (with Claude Code)
**Parent:** [`agent-native-strategy.md`](agent-native-strategy.md) §4 Phase 2b, items 1–3.
**Supersedes the default in:** [`guarantees-plan-v0.10.md`](guarantees-plan-v0.10.md) D-G3.3 ("frames/`old()` default not-run").
**Prompted by:** a review of Truss (`github.com/finiteloop/truss`, commit `c27fce4`, 2026-11-29), summarized in Appendix A.

---

## 0. The claim

> Calor's verifier stops at the first `var`, `set` or loop. Most real functions have one of those.
> Calor needs to verify them before agents can treat a `proven` verdict as normal.

Truss is a prototype language with a much weaker prover than Z3: linear integer arithmetic
only, no bit-level reasoning, and only bounded quantifiers. Even so, it verifies loops with
invariants and termination measures, and its postconditions can mention `old()`. Calor uses Z3
with bitvectors, arrays and strings, yet it refuses any postcondition over a body with a mutable
binding. The gap is in the **encoding and the specification surface, not the solver**. This plan
closes that gap in dependency order. It does not copy Truss's own architecture: no
proof certificates, no custom checker, no ownership system (§8).

## 1. Current state (verified on `109d74f1c`)

| Fact | Evidence |
|---|---|
| Body encoding covers only immutable `let`, `if` and value-carrying `return`. | `Z3Verifier.cs` `FunctionBodyEncoder.EncodeSequence` (from ~L1278); `var` is refused at ~L1319: "the body contains a mutable (var) binding, which is outside the encodable surface". |
| A postcondition that doesn't mention `result` is refused when the body mutates entry state. | `Z3Verifier.cs:378` — "exit-state mutation is not modeled. Runtime check kept." |
| No `old` expression exists; the docs tell authors not to invent one. | `docs/syntax-reference/contracts.md` §"State preservation": "There is no native `old` expression … Choose explicit state representation … rather than inventing an old-value syntax." |
| No loop invariants written by users, and no termination measure (`decreases`). | No such AST node or token; the `DEC` prefix only matches `§DECISION` (`Parsing/Token.cs`). |
| k-induction invariant synthesis exists (~2,000 lines) but nothing in the pipeline calls it. | `Verification/Z3/KInduction/*`. Outside its folder it is only mentioned in `Z3ContextFactory.cs` solver-option comments and exercised by `KInductionTests`. |
| Body-level `proof` statements are separate obligations, solved with collected path facts. When the path isn't fully modeled the result is marked inexact. | `Obligations/ObligationGenerator.cs:288–303`; `Obligations/ObligationSolver.cs:~364` ("an enclosing guard, loop, try, or earlier exit is not asserted"). |
| The proof outcomes, the guard-elision rule and the assumption sets are already designed to stay honest. | `ProofOutcome.cs`; `contracts.md` §"Runtime modes and verification"; assumption constants at the top of `Z3Verifier.cs`. |

So the honesty machinery is mature, and the modeled surface is narrow. This plan widens the
surface and keeps every existing guardrail.

## 2. Scope

**In scope, in dependency order:**

- **W0** Encoding mutable locals (SSA)
- **W1** Loop invariants and loop encoding
- **W2** Termination measures
- **W3** `old()` with array/parameter frames
- **W4** Contract-strength checks
- **W5** Agent-loop diagnostics

**Out of scope:**

- Heap-object field frames beyond `this` scalars. W3 phase B only covers what the strategy doc's
  pairwise aliasing rule supports.
- Ghost state, lemmas, quantifier triggers, `async`.
- Ownership/borrowing, proof certificates, custom checkers (§8).
- Termination as a condition for guard elision. Postconditions stay partial-correctness
  (see W2).

## 3. Work items

### W0 — Encode mutable locals and assignments (foundation)

Every later item depends on this one.

The bounded implementation of #1878 models mutable `int` and `bool` locals
with fresh typed solver constants. Branch continuations receive their actual
exit versions; memoization never reuses a pre-write state. Branch-local names
do not escape. Encoding refuses after 1,024 statement steps rather than
expanding an unbounded set of distinct branch states. Cold/warm cache keys
include each assignment target and value, and distinguish confirmed value
parameters from declarations whose passing modes are unavailable or by-reference.
The same encoder also evaluates postconditions against each normal exit's actual
state, including void returns and fallthrough, for unrefined by-value `int`/`bool`
parameters. Entry predicates and immutable snapshots are never rebound to exit
versions. Checked body and postcondition arithmetic still retain their assumptions.
Proofs carry the `scalar-ssa` dependency and retain runtime guards under #1879.
With inline entry predicates and parameter writes, the whole parameter list
must consist of by-value `int` or `bool` parameters. An `int` or `bool` return
claim can read reassigned parameters with or without their own refinements,
alone or alongside `result`. A `void` claim reads reassigned parameters at
early returns and fallthrough. A write to an unrefined peer creates a new
value without rechecking any other parameter or transferring entry facts.
The postcondition reads the last committed version on that path. Entry facts
stay on the input. At each `set`,
the target's inline refinement reads `#` from the candidate and named parameters
from the state before the write. Only the taken branch's successful rechecks
reach the postcondition. The solver must establish a feasible normal return;
an always-throwing assignment is not a proof. Assignment and postcondition
guards remain in place. Cache keys distinguish the original predicates and
their owners even when entry projection makes them identical.

This does not complete W0: division and remainder in exit-state queries still
fail closed, as do widening declarations, by-reference/heap writes
and loops. A top-level explicit `proof` can also read mutable `int` and `bool`
locals after a loop-free scalar prefix, including `if` joins. The encoder stops
at the proof, not the function exit. Earlier exits, other proof guards, calls,
division, parameter writes, by-reference parameters and refinements are outside
this bounded path. The immutable-local path is unchanged.

- **SSA over `var`/`set` in loop-free code.** Each `set x e` mints a fresh solver constant `x#k`.
  An `if` merges with `ite` at the join, reusing the existing branch continuation structure in
  `EncodeSequence`.
- **Array element writes** become Z3 `store` on the array's current version. The length stays
  linked, so the `result$length` gap noted at `Z3Verifier.cs:~418` closes for local arrays.
- **Parameter reassignment** (allowed today; the refinement is re-checked on each `set`)
  becomes an SSA version of the parameter. This also unblocks the
  `PreservesEntryState` refusal: the exit state is now modeled, not assumed equal to entry.
- **Keep every width and soundness rule** already in the encoder. That includes the
  width-neutral binding rule (#824 C1), `CheckedArithmeticAssumption`, the divisor side
  conditions and the reference/string model assumptions. A typed `var` with a widening
  annotation still refuses.
- **Loops are still refused** in W0. The win is functions with accumulators and branches but no
  loops, which are common in the corpus.

*Exit gate:* the runtime differential gate (`docs/verification-runtime-differential.md`) is
extended to mutable-local fixtures, with zero false `Proven` results. Separately, a
mutation-score check confirms that new `Proven` verdicts kill seeded mutants in the bodies
they claim to cover.

### W1 — Loop invariants

**Syntax.** Clause lines directly under the loop header, before the first body statement. This
mirrors how `=>` lines sit before a function body. It applies to `while`, `for` (both forms),
`do … while` and `each` over arrays.

```text
func CountUp (int:n | (# >= 0)) → int
  !
  => result == n
  var int:i = 0
  while i < n
    invariant 0 <= i && i <= n
    decreases n - i
    set i i + 1
  return i
```

**Encoding** (the standard havoc rule):

1. The invariant holds on entry, under the path condition.
2. Havoc the loop's *modified set*. That is the variables and arrays assigned syntactically in
   the body, computed conservatively, plus any array passed to a callee with a write effect.
3. Assume the invariant and the guard, encode one iteration, and check the invariant again.
   This step handles `break`/`continue` as extra exits.
4. After the loop, assume the invariant and the negated guard, plus the state at any `break`
   exits.

Each of the three checks is its own obligation with its own verdict. The point is that an agent
learns *which* part failed. Truss does the same with `proof.loop-invariant-entry` and `-back`.
That is the one thing in its diagnostics worth copying.

**No invariant written.**

- **Phase A (default):** the existing k-induction synthesizer gets a bounded attempt. A
  synthesized invariant that discharges the obligation is reported as `assumed`, with the
  invariant text in the assumption set. It is never `proven` until an author writes it into
  the source. This keeps proofs reproducible from source and keeps the synthesizer out of the
  trusted path.
- **Phase B (after measurement):** decide whether a synthesized invariant may count as `proven`
  when it is re-checked deterministically. That is a separate decision with its own gate.

**Runtime lowering.** `--contract-mode debug` checks invariants at loop entry and at the end of
each iteration. `release` checks them at entry only. `off` drops them. Guard elision applies
only to a clean `proven` verdict, as today.

### W2 — Termination measures

- **`decreases e` on loops.** This adds two obligations: `e >= 0` whenever the guard holds, and
  `e` strictly decreases across one iteration. Integer expressions only at first;
  lexicographic tuples come later if fixtures need them.
- **`decreases e` on functions** for direct and mutual recursion. The call-graph SCCs come from
  the effects pass, as `agent-native-strategy.md` §4 2b item 3 already anticipates.
- **Separate verdict.** Termination is reported as its own verdict kind. It does **not** gate
  guard elision, which stays partial-correctness. It **is** required for a function to be
  callable from a contract, which is that strategy's item 3 and the reason termination matters
  for soundness at all.
- **No measure given.** Report "termination not established" as an informational verdict. Do not
  fail the build. Synthesizing measures is out of scope. The k-induction code finds invariants,
  not measures.

### W3 — `old()`

- **Phase A — scalars and parameters.** `old(x)` denotes the entry value. Once W0 lands this is
  cheap: it is the SSA version 0 of `x`. It is useful for `set`-reassigned parameters and for
  `this` scalar fields in methods.
- **Phase B — arrays, under a frame.** `old(a)` is the entry array constant, and `old(a[i])`
  reads it. This needs the strategy doc's pairwise aliasing rule: no two mutable reference
  parameters alias. It is checked at Calor call sites, enforced with `ReferenceEquals` entry
  checks at exported boundaries, and surfaced as a named assumption (`assumed`) for
  reachability aliasing. A function's array write-set is inferred from W0's store sites; there
  is no new syntax yet.
- **Runtime semantics.** At entry, snapshot the value of each `old(...)` subexpression: a value
  copy for scalars, and an element copy only for arrays the postcondition indexes through
  `old`. No deep copies. The snapshot cost appears in `debug`/`release` only.
- **Docs reversal.** This contradicts the current `contracts.md` guidance (§1). That paragraph
  must be rewritten in the same PR that ships `old`, and the change needs a CHANGELOG entry.

### W4 — Contract-strength checks (the lesson from Truss's library)

Truss's own library shows how headline claims drift from contracts. Its CRC-32 contract is
`else { true }` for non-empty input. Calor already rejects vacuous *preconditions* (Calor0719).
Add the matching checks for postconditions:

- **Trivial postconditions.** A `=>` that Z3 proves valid with no body and no preconditions
  (`result == result`, `x >= 0 || x < 0`) gets an informational lint. It says nothing about
  the code.
- **Expected-refutation fixtures.** Truss lets a package test declare a case that must *fail*
  with a specific proof error. Add a test helper that takes a known-buggy body and asserts
  `refuted` with a counterexample. Use it in this plan's own fixtures, so each new contract
  form is shown to reject something.

The shared helper is `ExpectedRefutation.Verify` in
`tests/Calor.Verification.Tests/ExpectedRefutation.cs`. It compiles with both
verification channels, cache disabled and runtime guards retained. By default
it requires a refuted postcondition diagnostic with a structured counterexample;
pass the specific diagnostic code when testing another behavioral goal.
Precondition satisfiability is not a body refutation. Its control executes the
returned counterexample against generated C# using the existing differential
runtime. Each newly delivered form must add its own use and runtime oracle;
the helper's existence alone does not complete #1886.

### W5 — Agent-loop diagnostics

The agent loop is where Calor can clearly beat Truss, which has no counterexamples:

- **Failing invariant preservation.** Report a *counterexample to induction*: the concrete
  pre-iteration state (satisfying invariant ∧ guard) and the post-iteration state that breaks
  it. Emit both through the existing `Counterexample` type.
- **Missing or failed invariants.** Include the k-induction candidate, when one exists, as a
  machine-readable `suggestedInvariant` on the diagnostic. This is a suggestion, never an
  automatic insertion.
- **Stable codes.** Allocate codes in the contract-verification range, one for each of: entry,
  preservation, measure-negative, measure-not-decreasing, `old` unsupported form. Exact numbers
  are assigned at implementation time against `Diagnostics/Diagnostic.cs`.
- **MCP surface.** Expose these through the existing MCP verification surface, such as the
  `verify-and-fix` prompt in `Mcp/McpMessageHandler.cs`. Do not add a new tool.

## 4. Soundness guardrails (apply to every item)

1. **Gate new forms through the whitelist.** Each new form enters `ModeledForms` explicitly.
   Anything outside the gate stays `unsupported` with a runtime check kept.
2. **Bump the semantics version.** Each item bumps `ContractTranslator.SemanticsVersion`, which
   invalidates the verification cache through `VerificationCacheEntry.IsValidFor`. The
   postcondition cache key must also hash the invariant and measure clauses (`ContractHasher.cs`).
3. **Delay elision for new forms.** A new form's `proven` stays ineligible for guard elision
   until its differential gate is green for one milestone. Until then it reports as
   `proven (elision held)`. The default is conservative because false-`Proven` elisions are
   the failure the D3/D12/D14 history keeps finding.
   The registry and per-proof model dependencies live beside `ProofOutcome`.
   An elapsed milestone is necessary but not sufficient: the registry also
   requires explicit approval after the full-milestone differential gate.
   Cache entries persist form identities and resolve their hold again against
   the live registry. CLI diagnostics show the held disposition; the shared
   JSON/MCP envelope retains canonical `status: proven` and adds `displayStatus`,
   `elisionHeld` and `modelDependencies`. Unknown form identities keep guards.
   Both postconditions and explicit scalar proofs now produce the `scalar-ssa`
   dependency. Explicit proofs are solved afresh even on a contract cache hit.
4. **Write the fixtures adversarially.** Each item ships with three kinds of fixture: a
   true-positive (proven), a seeded-bug (refuted with a counterexample), and an
   out-of-surface case (unsupported, guard kept).

Rules 5 to 8 were added on 2026-12-07 by the
[verified-core amendment](2026-12-07-verified-core-amendment.md) (§5). They apply to the strict
form of `calor verify` (#1868, option A) and to the kernel stratum (#1966).

5. **Strict never elides.** Any build that opts in to strict keeps all runtime guards. A proven
   guard that fires is then a verifier defect found at run time, not a silent wrong answer.
   Guard elision stays available outside strict mode, under its existing rule and the hold of
   rule 3.
6. **`assumed` fails strict.** A named assumption is a disclosed gap, not a proof.
7. **Frozen contracts are compared, not trusted.** A strict run on a kernel also runs
   `--weakening-check` against the frozen layer and fails on a weakened `requires` or `=>`
   conjunction.
   Direction decision, 2026-12-08: once the pilot-independent half of #1702 is on `main`
   (a 0.34 exit criterion), that comparison is the #1702 command, which also covers effect
   rows and members and exits non-zero. If it slips, this rule stands as written.
8. **Every new form needs a killed mutant.** This extends rule 4 and #1886: a contract form
   enters `ModeledForms` only with a fixture in which a seeded bug is `refuted`.

## 5. Sequencing and sizing

| Item | Depends on | Relative size | Unblocks |
|---|---|---|---|
| W0 SSA locals + array stores | — | L | everything |
| W4a trivial-postcondition lint | — | S | can ship anytime |
| W1 invariants (phase A) | W0 | L | most real loops |
| W5 counterexample to induction + suggestions | W1 | M | the agent loop |
| W2 termination | W1 (loops), effects SCC (recursion) | M | calls in contracts |
| W3a `old` scalars | W0 | S | — |
| W3b `old` arrays + frames | W0, aliasing rule | L | mutating APIs |
| W4b expected-refutation fixtures | — | S | runs alongside each item |

### Tracking (milestone 0.35)

All of this is scheduled in 0.35, next to epic #1662 (verification depth) and #1661 (k-induction
in the pipeline). 0.35 is the existing "verification depth" milestone. Milestones 0.36–0.39
rule out syntax additions unless a pilot shows they are needed, so they don't fit. #1891 may
move to the next milestone if the aliasing rule is not settled during 0.35.

| Plan item | Issue | Epic |
|---|---|---|
| W0 SSA locals | #1878 | #1876 |
| W0 array stores | #1880 | #1876 |
| §4.3 elision hold | #1879 | #1876 |
| W1 `invariant` syntax | #1881 | #1876 |
| W1 loop encoding | #1882 | #1876 |
| W1 synthesized invariants (`assumed`) | #1883 | #1876 |
| W5 diagnostics | #1884 | #1876 |
| W4a trivial-postcondition lint | #1885 | #1876 |
| W4b expected-refutation fixtures | #1886 | #1876 |
| §6 coverage metric | #1887 | #1876 |
| W2 loop `decreases` | #1888 | #1877 |
| W2 recursive `decreases` | #1889 | #1877 |
| W3a `old()` scalars + docs reversal | #1890 | #1877 |
| W3b `old()` arrays + aliasing | #1891 | #1877 |

## 6. How we know it worked

Pre-register these before W0 starts:

- **Coverage.** In the round-trip corpus and `samples/`, the share of functions with at least
  one `=>` whose verdict is `unsupported` *because of* `var`/`set`/loops. Measure it at
  baseline, then after each issue in #1876 lands (#1887). Target: halve it by the time #1876
  closes. Report the actual number whatever it is. The kernel stratum (#1966, added
  2026-12-07) is measured beside the corpus and `samples/`: 11 benchmark modules with frozen
  contracts, reported as proof yield and as a mutant kill table at the 0.35 entry and release
  commits. It has no target; its readings are fixed in §4 of the
  [verified-core amendment](2026-12-07-verified-core-amendment.md).
- **Soundness.** Zero false `Proven` results in the differential gate, measured per
  milestone, not averaged.
- **Agent cost.** On a fixed set of loop-bearing tasks, the iterations needed to reach green
  with and without W5's suggestions. This is the bounded-cost metric from the strategy's
  §6 allowance.

### Entry body baseline (#1887, 2026-12-18)

Immutable entry E is `c42bbabf174c2dc0b81693da4cb17ed3fdf31740`; report-only
counter C is `cf1ff6545ed12a0ba153accb4dffe4c6db617777`. The calibrated, read-only
entry adapter measured E after input freeze
`bea609417d236c6d6f1b11494271b750616ac358`. Full source censuses, callable/site
joins, options, raw-report hashes and named exclusions are in
[`body-coverage-before.json`](../../bench/proof-yield/body-coverage-before.json).
This is E's baseline, not the current-C inventory substituted for E.

| Scope | Offered files | Census callables | Bodies with written postconditions | Body-unsupported bodies | Share |
|---|---:|---:|---:|---:|---|
| MediatR native/partly preserved | 32 | 125 | 0 | 0 | undefined |
| Serilog native/partly preserved | 97 | 469 | 0 | 0 | undefined |
| FluentValidation native/partly preserved | 138 | 65 | 0 | 0 | undefined |
| All eleven E samples | 11 | 33 | 12 | 0 | 0/12 |

Every offered file reached both channels without missing source censuses or
observation errors. Whole-file preserved and unwritten inputs are named
exclusions, not inferred zero-contract bodies. The corpus has no written
postconditions. The sample denominator is twelve callable bodies, not its
fourteen postcondition clauses. Those clauses have ten Proven, one Assumed
and three Refuted results. No sample postcondition is Unsupported; the three
Unsupported IndexBounds observations are a different kind and do not enter
this numerator.

The registered halving target remains unchanged. A relative improvement from
this zero baseline is undefined; do not claim a halving or broaden the scope
after observing it. Record the after reading after each delivered #1876 child
and at release, even if it stays zero. These observations do not establish
improved support for mutable bodies. The separately frozen kernel/authoring
strata in [`before.json`](../../bench/proof-yield/before.json) retain their own
source-clause and goal denominators; they do not replace this scope.

### Body coverage after entry (#1887, through 0.35.0)

Every checkpoint matched E on this measure. The 267 offered corpus files
(659 callables) had no written postconditions, so the share was **undefined**.
The 11 samples had 33 declarations and 12 bodies with 14 written postconditions
(10 Proven, 1 Assumed, 3 Refuted). The body-unsupported share stayed **0/12**.

| Reading | Checkpoints |
|---|---|
| [Exact merges, measured retrospectively](https://github.com/juanmicrosoft/calor/issues/1887#issuecomment-7869225775) | #1885 lint `53ba03be1`, #1886 helper `8e67bb168`, #1879 guard hold `0333e74ce` |
| Exact merges | #1878 SSA `a2c30fe58`, #1881 invariant syntax `c9014d425`, #2189 array stores `9074af4ed`, #2193 written loops `4ff642073`, #2198 throwing guards `1999050f5` |
| Measured product, not a merge rerun | #2211 `005e2aaed` (merge `7fb3381f7`) |
| [Product equivalence through #2213](https://github.com/juanmicrosoft/calor/issues/1887#issuecomment-7871654279) | #2214 product `64bc3a6c5` matched the prior-base #2213 reading. The #2213 merge `bb54712fc` changed no compiler, inventory tool or build inputs relative to that product. |
| [#2217 SSA obligations](https://github.com/juanmicrosoft/calor/issues/1887#issuecomment-7874124220) | Measured `bf1a18db3`; merge `ad6599a47`. |
| [#2226 parameter rechecks](https://github.com/juanmicrosoft/calor/issues/1887#issuecomment-7889152500) | Measured `da6427715`; merge `a0cca7738`. Product equivalence held through #2228 (`c3dce48a2`). |
| [#2232 refined scalar exit reads](https://github.com/juanmicrosoft/calor/issues/1887#issuecomment-7893682935) | Measured `9810ee27e`; merge `d20ae2a43`. |
| [#2235 peer writes and void exits](https://github.com/juanmicrosoft/calor/issues/1887#issuecomment-7897645666) | Measured `04517c8aa`; merge `ad49fecb7`. |

The last four readings are product-equivalent, not reruns at the merge commits.
Each measured commit matched its merge on the compiler, inventory tool, build
inputs and frozen proof-yield inputs. Neither scope supports a relative halving
claim. These counts say nothing about other obligation kinds.

The [serial release rerun](https://github.com/juanmicrosoft/calor/issues/1843#issuecomment-7929532559)
at `8f992a6179ba8e25f33307f9c940fc461d0d87c6` matched all records in
their original contexts. The 267 corpus files still have no written
postconditions (undefined share). The 11 samples still have 0 of 12
postcondition-bearing bodies unsupported for these reasons. A zero baseline
does not establish a relative reduction.

## 7. Decisions (maintainer, 2026-11-30)

The maintainer accepted all four proposals on 2026-11-30.

1. **Reverse the "no `old`" docs stance** (§W3). **Decided:** yes. The rewrite of
   `contracts.md` §"State preservation" ships in the same PR as W3a.
2. **Status of synthesized invariants** (§W1 phase B). **Decided:** they stay `assumed` until
   measured. Promoting them to `proven` after a re-check needs its own gate and a later decision.
3. **Elision hold for one milestone** on new forms (§4.3). **Decided:** yes.
4. **Clause spelling.** **Decided:** bare `invariant` and `decreases` keywords, written as clause
   lines directly under the loop or function header. They read naturally in the native syntax
   and match what agents already know from Dafny, Verus and Truss.
   **Amended 2026-12-07** (verified-core amendment, D4 as revised): the spelling stands. #1800
   counts a newly reserved word as breaking once the edition is declared at the 0.32 exit, so
   each word is settled before then. `invariant` is already a 0.30 keyword
   (`Parsing/Lexer.cs:76` at `8282b7d73`), so the loop clause reserves nothing. `decreases` is
   reserved inside the 0.32 window, because `decreases (n - i)` is already a valid call
   statement and the parser alone cannot tell the clause from it. `old` is not reserved:
   inside `=>`, `old(e)` is the entry value unless `old` binds to a declared callable. The
   two 0.32 rows this needs are recorded on #1784.

## 8. What we are deliberately not taking from Truss

- **Proof certificates in packages.** In practice Truss ships cached linear-arithmetic
  certificates: 8,771 of them in its library, with exactly one general-logic witness.
  Consumers still regenerate the proof obligations from source. For Calor, shipping *verified
  contracts* across assembly boundaries is the useful half. That is a follow-up built on the
  existing `.calor-contracts.json` sidecar. Replayable Z3 proofs are not.
- **A custom checker.** Truss pays for a trusted base of two front ends, about 40 hand-coded
  predicate checkers and a host model, and its prover still can't do nonlinear or bit-level
  reasoning. Z3 plus Calor's assumption-set discipline is the better trade for a C# target.
- **Ownership/borrowing and per-borrow effects.** These stay post-1.0 per the strategy doc.
  W3b's inferred array write-sets are the narrow slice needed now.

## Appendix A — Truss evidence used here

All findings are from reading the source at `c27fce4`; nothing was built or run.

- **Prover:** symbolic execution plus Fourier–Motzkin elimination over integers. Failure is
  "inconclusive" (`bootstrap/src/linear.rs:9`). A product of two variables errors with "proof
  multiplication requires a constant factor" (`bootstrap/src/proof.rs:1991`).
- **Specification surface:** `requires`/`ensures` with `old()`, loop `invariant`, `decreases`,
  `terminates`, bounded `forall`, `model lemma`/`predicate`, and
  `effects { read(x), write(y) }`.
- **Diagnostics:** JSON with stable codes (`proof.loop-invariant-entry`, `-back`,
  `proof.loop-measure-*`) and the text of the failed goal. No counterexamples.
- **Annotation burden:** about 4–5 lines of spec and proof per line of code in representative
  library functions. The sort provider's `package.proof` is 45,384 lines (1.5 MB) for about
  3.5k source lines.
- **Contract strength varies:**
  - CRC-32's `ensures` is `if input.len == 0 { result == previous } else { true }`.
  - Sort does not promise stability ("Equal keys need not keep their original order").
  - 36 package READMEs list open obligations.
- **Lean audits** have no `sorry`/`axiom`. They cover abstract replay models, and
  `PortableLogic.lean:251` says that linking them to the implementation "remains an
  implementation correspondence task."
