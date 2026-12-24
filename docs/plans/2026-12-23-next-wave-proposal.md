# Next wave: verifying authorised changes, tested on public history

**Status:** Approved 2026-12-24 on the four defaults of §0.1 (decision lines there). Revision 5. Revision 2 followed an adversarial review (§9). Revision 3 adopted a bet from an external proposal (§1a). Revision 4 made the plan executable by a coding agent after one set of answers (§0). Revision 5 narrows the wave to one objective, verifying authorised changes, after a second round of external feedback and a feasibility spike ([report](2026-12-24-change-verification-feasibility.md)). It authorizes only what §0 lists, and never a release or a public claim.
**Date:** 2026-12-23
**Baseline:** `origin/main` at `d21f4312b` (0.35.0) for every measurement. The roadmap and issue state in §0 and §7 were read at `368196c1c` on 2026-12-24. The local checkout was at 0.24.0 and was not used as a source.
**Inputs:** agentlanguages.dev (75 catalogued languages; 19 detail pages read, listed in §10), the 0.35 close-out, the roadmap of record, and four run records already in the repo.

## 0. How an agent runs this

The wave is written so that a coding agent can carry it from approval to close-out with no further maintainer input.

**What this costs.** An agent cannot produce evidence of demand. There are three separate questions, and they need different evidence:

| Question | Evidence it needs | In this wave? |
|---|---|---|
| Is the technology feasible? | Controlled experiments | Answered for pure integer and Boolean functions (feasibility report) |
| Does it beat equipped C# on real changes? | Historical changes from real software | **Yes. This is the wave.** |
| Would anyone adopt it? | External pilots and users | No. Not reachable without people. |

No result of this wave may be read as answering the third.

### 0.1 Answers needed once

Approval is given by answering these four questions, once, in chat. The single word "defaults" accepts all four. The agent records the answers as dated maintainer decisions, as it did for the 2026-12-13 exception.

| # | Question | Default | Why it is the maintainer's |
|---|---|---|---|
| A1 | May public open-source .NET repositories stand in for an adopter's component? | Yes, selected by the frozen rule in §7 step 1. Every result carries the label "AI-adjudicated, public proxy, non-independent". | It narrows the claim. The 0.23 public-proxy amendment is the precedent. |
| A2 | Which milestone hosts the work, and what does it displace (rule 1)? | Host: a second dated 0.36 engineering entry. Its start condition, the pilot-independent parts of #1703 and #1704 on `main`, was met at `368196c1c` (#2244, #2246). Displaced: nothing is moved. The entry claims the held pilot capacity of #1705 to #1707, the option decision D5 already lists as "inside held 0.36 capacity under the fallback". | Rule 1. The 0.36 exit needs an external maintainer, so these issues sit in a milestone engineering cannot close. That is already true of #1703 and #1704. |
| A3 | An exception to F1 for one tool comparison? | Yes, for step 4 only: a non-independent comparison of deterministic checkers, registered as a new Annex A entry before collection, entering no verdict. | F1 is "no new run". Step 4 collects new Calor-against-equipped-C# data, so it needs a dated exception, as the optimization pilot did on 2026-12-13. |
| A4 | May the agent merge this wave's pull requests? | Yes: a merge commit, when CI is green and the review in §0.3 has no open blocking finding. | The standing delegation names earlier milestones only. |

**Decision lines.** Recorded by an agent. On 2026-12-24 the maintainer was asked in session: "Do you accept the four defaults in section 0.1 of revision 5?" The answer was "Defaults".

- A1: `Decided: 2026-12-24, public open-source .NET repositories stand in, selected by the frozen rule of §7 step 1; every result labelled "AI-adjudicated, public proxy, non-independent"`
- A2: `Decided: 2026-12-24, hosted by a second 0.36 engineering entry; no issue moved; claims the held pilot capacity of #1705 to #1707`
- A3: `Authorised: 2026-12-24, exception to F1 for step 4 only; registered in Annex A before collection; enters no verdict`
- A4: `Authorised: 2026-12-24, the agent merges this wave's pull requests with a merge commit, on green CI and no open blocking review finding`
- A measured agent arm, spend, outreach, a release: `Not authorised`

**No agent run is in this wave.** A registered run cannot be made agent-only: before the first live run the maintainer must record two billing attestations, supply a private token file, and confirm the pinned client version (`0.31-evaluation-spend-authorisation.md`).

### 0.2 One objective, and what it excludes

The objective is **verifiable change**: when an agent edits a function, the compiler states what changed, proves the rest did not, and names what it could not check. Everything in the wave has to serve that. The wave has no fallback into general compiler work: if the screen finds no usable history, the wave ends with that record.

| Capability | Role | In this wave |
|---|---|---|
| Comparison of two revisions against an authorised region | the objective | built (step 3) and tested (step 4) |
| A postcondition for the changed region | says what was requested | already exists |
| Effect-row comparison | no new capability may appear | built with step 3 |
| A counterexample a reviewer can act on | the evidence | built with step 3: inputs, old result, new result |
| Unchanged callees treated as opaque | widens reach | **not built.** Not sound as first described (§9); the screen counts how many changes it would reach |
| Loop modelling (#1878, #1883) | widens reach | **not built.** A scratch count only (step 5) |
| Signature-first context | lowers what an agent reads | **not built.** A static bound and a design note only (step 6) |
| Stable obligation IDs (V1) | follows evidence across edits | only for the new change findings |

Settled without an answer. Say otherwise at approval and the item changes.

| Earlier open item | Taken in this wave |
|---|---|
| "Signature is the read surface" as the public position | Rejected for now. A signature such as `=> result >= 0` says almost nothing about a discount policy; bodies stay readable. |
| Smallest counterexample, and a count of failing inputs (revision 4's R3) | Dropped. A reviewer needs one reproducible input, not the count; exact counting does not scale. |
| A new `change` construct in the language | Not in this wave. The region is given in a file beside the source (step 3). Syntax is considered only if step 4 supports the capability. |
| D5 (where VC-5 and VC-6 go) | Left undecided. Nothing here schedules them. |
| The `ai` effect; a `Bounded` status; the P3-7 spike | Out of the wave. |
| D2 (denser body forms) | Closed on §3.2. |
| V2 (over-declared effects warning) | Held on §3.3. |
| D3 (initialization payload diet) | Not started. #1824, which it would have extended, was closed as not planned on 2026-12-10. |
| The external proposal's third stage (human hours per accepted change) | Recorded as "not collected: no human reviewers". |

### 0.3 How the agent works

- **One branch and one pull request per item** in §7. Two items never edit the same files at the same time.
- **Review.** Each pull request gets a cross-family adversarial review (Codex, at most three rounds) and one verification-only pass on the last round's fixes. If Codex is unavailable, a fresh-context reviewer of the same model family is used and the pull request says so.
- **Registration before data.** Selection rules, eligibility criteria, budgets and outcome readings are merged before any repository or run is examined for outcomes. Registered rows are appended, never rewritten.
- **Isolation.** Every `calor` invocation in a harness runs with a temporary `HOME` and `CALOR_HOME`. Nothing under the real home directory is read for configuration, modified or deleted.
- **Third-party code.** Repositories are pinned by URL and commit in a manifest and cloned into a git-ignored directory at run time. Rules are re-authored natively in Calor, never produced by `calor convert`. The re-authored files are evidence fixtures. Each has a manifest row with the source repository, commit, licence, the licence's notice text and a statement of what was changed. They are not public Calor and do not go under `samples/` or `docs/`.
- **Untrusted code.** No third-party build script, test or package restore is ever run. Only extracted source files are compiled, in a scratch project that references the base class library alone, with no network and no credentials in the environment.

### 0.4 What the agent never does in this wave

- Publish to NuGet, create a tag, or create a GitHub release.
- Change repository settings, branch protection or CI secrets.
- Contact anyone: no issue, pull request or comment on a third-party repository, and no outreach. Outreach is not authorised (#1777).
- Lift, relabel or reinterpret a hold. The pilot hold, the 0.38 and 0.39 holds and the F1 selection are unchanged whatever this wave finds.
- Write a comparative or demand claim into `CHANGELOG.md`, `website/content/` or release notes. Shipped features get ordinary factual entries. Comparison results stay in `docs/plans/`.
- Run a measured agent arm, or spend on any run.
- Add a default-on hard error, or change the meaning of a compiling program (rule 6). Every new behaviour is an additive flag or field.

### 0.5 Stop rules are records, not questions

Each item in §7 has a stop rule. When one fires, the agent writes the outcome in the close-out, marks the item stopped, and moves to the next item. It does not wait for an answer.

One finding gets special handling. If Calor has a checker defect as step 4 defines it (it accepts a candidate and a replayed input contradicts what it claimed), the agent files it under the soundness-sweep label, fixes the path or disables it, re-runs the affected rows, and reports both the failed and the repeated attempt. A wrong candidate accepted because the written region or predicate was wrong is not a soundness finding.

Nothing halts the whole wave. If a fix would need a soundness exemption that rule 6 leaves to the maintainer, that item stops with its record and the others continue.

A stopped item stops the items that need it. Steps 2 to 4 form a chain: if step 1 selects nothing, steps 2 to 4 do not run; if no component advances at step 2, steps 3 and 4 do not run; if step 3 stops, step 4 does not run. Steps 5 to 7 always run. Any abandon condition, reading or count whose data was never collected is recorded in the close-out as "not measurable", with the stop that caused it. That includes step 5's third number when step 2 did not run.

### 0.6 Done

The wave is done when every item in §7 is merged or stopped with its record, the roadmap carries the A2 entry and the A3 decision line, and `docs/plans/next-wave-close-out.md` states each registered reading, each item's outcome, and a reading for each of the four abandon conditions in §7. No release is cut. What shipped goes out with whichever release the maintainer next dispatches.

## 1. Summary

**Where this started.** The request had two parts: push "no human reads the code" to its limit for token efficiency, and find what the verification-focused languages do that Calor should copy. An external proposal then asked a question the first drafts had not: who would adopt Calor, and what work would they stop doing? Its answer was evidence a reviewer can act on when an agent changes a rule.

**What two rounds of testing showed.**

- On the external proposal's own example, plain C# gave the same verdicts as Calor with a better report (§1a). Checking a function against a hand-written contract is not a reason for a new language.
- Calor's solver found a defect at one input pair that 100,000,000 random C# samples missed (§1a). Symbolic reasoning beats sampling; that is a property of solvers, and C# can use one too.
- Revision 3 called the remaining work "mostly a report format". That was wrong. Its example worked only because the old behaviour had been written out by hand as a postcondition, which is the expensive step.
- Calor 0.35 cannot check a change against the old code. A patch that leaked outside its scope passed `calor verify` with exit 0.
- A 128-line spike closed that gap for pure integer and Boolean functions. It encodes both revisions against the same inputs and asks the solver where they differ outside a declared region. It rejected scope leaks, a slipped boundary, an off-by-one, a no-op and an introduced overflow, with no description of the old behaviour ([feasibility report](2026-12-24-change-verification-feasibility.md)).
- The same spike showed the limits. A 22-line hand-written Z3 encoding does the same for C#. And the encoder reaches none of the 36 value-returning functions in the agent-task pairs.

**The bet, as it now stands.** Functions, contracts and effects describe a program. The open opportunity is to describe and check how a program is *allowed to change*. The wave builds the smallest real version of that and tests one question on public history:

> On real rule changes, does Calor reject wrong patches that equipped C# accepts, for less written evidence?

Equipped C# means differential testing against the old code plus a hand-written Z3 check. It is allowed to win, and a tie is the likeliest result on pure integer rules. Calor's candidate advantages are integration, not capability: the compiler produces the encoding, the effect row establishes purity, and refinements give the input domain.

**On density and proof yield.** Both are kept as findings, not as work.

- Reading signatures instead of bodies would cut what an agent reads by 56% to 73% per file, roughly ten times what any denser spelling saves (§3.2). It is the right direction and cannot be measured without an agent run, so this wave computes a bound and writes a design note.
- Loop counters are the most frequent proof blocker (§3.3). Frequency is not value: removing one blocker may expose the next. This wave counts what would become provable, in a scratch build, and builds nothing.

**What is proposed.** §7 gives the order and each step's stop rule.

| Step | Item | Size | Needs |
|---|---|---|---|
| 1 | Register the study; select public .NET components by a frozen rule | S | A1 |
| 2 | Screen 20 consecutive historical rule changes per component | S | step 1 |
| 3 | Build `calor verify --against <ref>` and the equipped-C# harness | S–M | step 2 advancing |
| 4 | Necessity comparison on the eligible changes, with mechanically mutated patches | M | step 3, A3 |
| 5 | Loop modelling: a scratch count of what it would unblock | S | nothing |
| 6 | Context: a static bound and a design note | S | nothing |
| 7 | Close-out, with a reading for each abandon condition | S | — |

Done before this revision: the C# check on the example (§1a), the static estimates (§3.2), the proof-blocker ranking and effects count (§3.3), and the feasibility spike.

Of Gemini's five suggestions: two are already built, one is worth a narrower version, one is a strategy call, and one should be rejected (§6).

## 1a. Where the bet came from: review evidence

Source: an external proposal, "Calor's next bet" (ChatGPT, 2026-12-23), supplied by the maintainer and not in the repo. Its figures were checked against `origin/main` and match: session cost 1.51×, 1.22× and 1.32× C#; 0 of 19 corpus goals proven; 13 of 267 converted files with any obligation. Its three links to other languages' repositories were not checked.

### What it proposes

Stop competing on tokens and on general verification. Build one narrow thing: for a supported rule change, tell the reviewer whether the requested behaviour was delivered and whether anything else changed, with a concrete failing input when not, and a plain statement of what was not checked. Stage it:

1. **Five days.** Screen the 20 most recent consecutive rule changes in one existing .NET component. Advance only if at least six are eligible, across two rules, including three edits to one rule.
2. **At most 15 more days.** Build the smallest comparison that emits the report, for both Calor and equipped C#, sharing the engine.
3. **A registered comparison** through the 0.37 protocol. The measure is total human hours per independently accepted change, with a proposed threshold of 25% fewer than equipped C#.

Each stage has a stop rule, and Calor is allowed to lose: if equipped C# gives the same evidence for equal or less work, the checker moves to shared .NET tooling.

This fits the direction adopted on 2026-12-08 (verifiable engineering), and the 0.37 protocol draft already makes equipped C# the gating comparator.

### The example already works in 0.35

The external proposal's example: raise the collaborator cap from 100 to 200 for premium plans and leave standard plans unchanged. Written with one postcondition for the new requirement and one for preservation:

```calor
module Entitlements
  func Grant (bool:premium, int:request | ((# >= 0) && (# <= 1000))) → int
    !
    => ((!premium) || (((request <= 200) && (result == request)) || ((request > 200) && (result == 200))))
    => (premium || (((request <= 100) && (result == request)) || ((request > 100) && (result == 100))))
    if premium
      if (request < 200)
        return request
      return 200
    if (request < 100)
      return request
    return 100
```

`calor verify` on 0.35.0, for the five candidate implementations the external proposal lists:

| Candidate | Result | Postcondition refuted | Counterexample reported |
|---|---|---|---|
| Premium to 200 (correct) | exit 0, no findings | — | — |
| Both caps to 200 | refuted | standard preservation | `request=613, premium=false, result=200` |
| Both left at 100 | refuted | premium requirement | `request=225, premium=true, result=100` |
| Premium grants zero | refuted | premium requirement | `request=489, premium=true, result=0` |
| Premium to 199 | refuted | premium requirement | `request=201, premium=true, result=199` |

Revision 3 concluded here that "the second stage is mostly a report format". **That conclusion was wrong**, and revision 5 withdraws it. The two postconditions above restate the old behaviour by hand. Someone had to read the old code and translate it, which is the work the product is meant to remove. The feasibility report shows the alternative: compare against the old code directly. Three things in the external proposal's sample report were listed as missing; revision 5 keeps only the third:

- the *smallest* failing input (Calor reports an arbitrary one: 613, where the first difference is at 101);
- the *number* of failing inputs;
- comparison against the previous revision where nobody has written a full specification.

A refuted postcondition is also a warning with exit code 1, not a build error. `calor classify-change` already covers a fourth requirement: it fails a change that alters contracts, effects or policy without a signed approval.

This is one hand-written example. It shows the mechanism exists. It says nothing about demand, about C#, or about rules with loops, state or calls, where §3.3 shows the prover stops.

### The C# check: C# ties on the example, and its report is better

Run 2026-12-23, unreviewed. The same five candidates in plain C#, with the two rules as predicates and a loop over all 2,002 inputs. No test framework, no library.

| Candidate | Standard preservation: failures (first) | Premium requirement: failures (first) |
|---|---|---|
| Premium to 200 (correct) | 0 | 0 |
| Both caps to 200 | 900 (request 101 → 101) | 0 |
| Both left at 100 | 0 | 900 (request 101 → 100) |
| Premium grants zero | 0 | 1,000 (request 1 → 0) |
| Premium to 199 | 0 | 801 (request 200 → 199) |

These counts equal the external proposal's table. The whole run took 6.7 ms. Checking the correct candidate over every 32-bit request, with no bound, took 5.1 s.

Compared with Calor on this example:

| | Calor 0.35 | Plain C# |
|---|---|---|
| Accepts the correct change | yes | yes |
| Rejects the four wrong ones | yes | yes |
| Names which rule failed | yes | yes |
| Smallest failing input | no (reports an arbitrary one) | yes |
| Number of failing inputs | no | yes |
| Preservation stated against the old code, with no written rule | no (needs a postcondition) | yes (calls the baseline) |
| Size of what is written, `o200k` tokens | 63 for the two postconditions | 294 for rules, baseline and checker, written once and reused |

**On the external proposal's own example, C# gives the same verdicts and a more useful report.** That is the result its author predicted ("Ordinary C# can compute this table cheaply").

**Where the tie breaks.** Exhaustive checking works here because the input space is tiny. A second probe used a rule over two integers (overage = `used - included`, or zero) with one planted wrong answer at a single input pair:

- Calor refuted it in about one second and reported the exact pair: `used=123456789, included=7, result=0`.
- C# random sampling found 0 failures in 100,000,000 samples.

So the solver earns its place when the input space is too large to enumerate and the defect is narrow. That is a different claim from the external proposal's, and a more defensible one: not "Calor reviews pure rules better", but "Calor finds what enumeration and sampling cannot reach". Two limits apply. A C# team can also use a solver-backed tool (the external proposal cites SymDiff), which this probe did not try. And the planted defect is artificial; whether real rule changes contain narrow defects of this kind is what steps 2 and 4 would have to show. Step 4 puts a hand-written Z3 check in the equipped arm.

**What this changed in the plan.** The screen records, for each historical change, whether its input space could be enumerated. Revision 4 also made the smallest counterexample and the failing-input count a target because C# gets them free; revision 5 drops both, since matching a toy example's by-products is not worth engineering time. If almost all can, the checker belongs in shared .NET tooling, as the external proposal says.

### Where the external proposal is weak

- **Its first stage needs a component the project does not have.** The adopter record shows zero contacts, and outreach is "not decided, treated as decline". The repo's corpora (MediatR, Serilog, FluentValidation) are libraries, not services with entitlement rules. By its own rule, with no accessible component the investigation stops. The plan substitutes public repositories (§7 step 1). That keeps the investigation alive and gives up the demand reading: a public repository's history shows what changes were made, not that its maintainers want a checker.
- **Its deciding measure needs human reviewers.** Randomised review assignments and human hours per accepted change cannot be collected by one maintainer and AI agents. The third stage is recorded as not collected (§0.2). Step 4 measures false assurances and false alarms per arm instead, which a machine can decide.
- **It picks the ground where a language adds least.** Pure integer rules have no effects and can be tested exhaustively in C#. It names this as its own strongest unresolved objection. The C# check below tests it on the example at no cost. A tie there is the expected result, and it would not settle the real hypothesis, which is about keeping a rule, its permitted changes and its evidence aligned across *repeated* edits.
- **The 25% threshold is a judgment**, as it says itself.

### The two proposals against the external proposal's six questions

| Question | External proposal | This proposal before revision 3 |
|---|---|---|
| Customer: who adopts, and what work stops? | Maintainers who repeatedly change entitlement rules in .NET services; they stop reconstructing a change's effect from a patch and scattered tests | Not answered |
| Necessity: what survives when equipped C# gets the same tooling? | Tested directly; Calor may lose | Not answered. D0 would add equipped C# as a comparator on cost only |
| Evidence: what real change would expose a false claim? | A historical change with a plausible wrong patch that passes visible tests | Not answered for correctness. For cost and yield, §3.1 to §3.3 are measured |
| Economics: whose time, and when does it pay back? | All human hours, setup charged once across a sequence of edits | Agent tokens only |
| Focus: what is deferred? | Denser dialect, new targets, `ai` effect, orchestration, proof caching | Body-form density (closed on §3.2), slot references, mandatory contracts, the effects warning (held on §3.3) |
| Exit: what result stops the work? | A stop rule at each of three stages | A kill rule per item; none for the wave |

The external proposal answers the first four and this one did not. This one supplies what the external proposal lacks: measurements already taken, and the three engineering items that make its checker reach further (D1, V1, and the loop-counter work in V3). That was the position at revision 3; revision 5 builds none of the three on its own (§0.2).

## 2. What the field is doing

The site sorts languages into three camps: **syntactic** (25 entries; change the representation), **verification** (36; make contracts checkable), and **orchestration** (9; coordinate agents). Calor is listed under verification. Seven patterns recur.

| # | Pattern | Who | What the site reports |
|---|---|---|---|
| 1 | Token-minimal text | ilo, Mog, qq, LLMLang, Sever | ilo: about 600 tokens saved per generation against Python, erased by context overhead in short sessions. Mog: whole spec budgeted at 3,200 tokens. No controlled results. |
| 2 | Non-human encodings | H0 (Hangul syllables), Goth (Unicode operators), B-IR | H0 notes a syllable is not guaranteed to be one token. No savings figure anywhere. |
| 3 | AST or JSON as the source | Edict, X07, Tacit | Edict concedes JSON is token-inefficient to read and accepts a compact form the compiler expands. X07 is archived; Tacit is inactive. |
| 4 | Name-free references | Vera (typed slots), Goth, Tacit, LLMLang (De Bruijn) | Goth: index errors under a tenth of failures, no named baseline. |
| 5 | The compiler channel as the product | Zero (typed repair plans), qq (byte-capped queries, atomic fixes), Edict (patch by node ID and re-check) | No controlled results. This is where the best-resourced entry (Zero, Vercel Labs) places its whole bet. |
| 6 | Graded assurance per obligation | Thermite (L0 to L4), Vera (tier 1 proved, tier 3 runtime) | No yield numbers. |
| 7 | Model and tool calls as typed effects | Vera (`<Inference>`), AILANG (`AI` capability), Lumen (grants), Edict (approval gates) | No measurements. |

### 2.1 There is no evidence either way on density

Of the 19 pages read, none reports a controlled measurement showing that denser or name-free syntax changes agent success or session cost. That is an absence of measurement, not a negative result.

- **ilo's** finding (savings erased by teaching context) is a fixed-cost effect on short sessions. Calor's data shows the same effect (§3.1). It says nothing about long sessions.
- **Goth** compared JSON AST against text on one model and 48 programs; text won 31 to 24. That is a result about JSON, not about dense text.
- **H0 and ilo** publish agent failures. Those may reflect young tooling.
- **Calor's E1a** (180 runs, pre-0.30 syntax) had three arms: C#, Calor, and Calor with a 60-line syntax exemplar. The exemplar removed 55% of the excess iterations. It shows that missing syntax knowledge was expensive then. It did not test density, and iterations are now about 1.0 in every arm.

One local fact does bear on encodings: in the 0.30 token decision, `if` cost 20 tokens where `§IF` cost 23. Tokenizers charge more for unfamiliar characters, so a dense form has to be built from familiar ones.

## 3. Where Calor stands

| Area | State at 0.35.0 |
|---|---|
| Source density | 0.801× C# on native files, 0.936× pooled. Both are `o200k` proxy counts on converter output, provisional and not publishable. |
| Session cost | 1.2× to 2.0× C# per accepted task across four run records (§3.1). |
| Teaching payload | Agent file plus MCP instructions 395 tokens; primer ≤1,600; `tools/list` 7,627 for 19 tools. All `o200k`; Claude counts run about 1.5× higher. |
| Contracts | Preconditions are parameter refinements, always runtime-checked. Postconditions and loop invariants are optional. `verify --obligations --strict` reports uncovered public callables (opt-in). |
| Obligation reporting | Seven statuses plus `runtime-only`, per site, in JSON, with counterexamples. IDs are per-run counters (`obl_{n}`). |
| Proof yield | Corpus: hand layer 0 of 9 proven, agent layer 0 of 10 (the same eight modules). Kernel as authored: 11 proven, 124 unsupported. Kernel hand layer: 16 proven. No kernel file passes strict. |
| Diagnostics and editing | JSON with code, span, enclosing declaration ID, and fix edits. `calor_file_write` already checks and applies in one call, and rejects with diagnostics otherwise. It takes whole files; there is no "replace this declaration" action. |
| Shadowing | A hard error (`Calor0255`), with `0256` to `0258` covering type-changing, iteration-variable, and duplicate rebinds. |
| Effects | 25 codes including `net`, `time`, `rand`. Enforced, fail closed. No model or tool effect and no AI SDK manifests. `Calor0401 UnusedEffectDeclaration` is declared and never reported. |
| Constraints | Edition 2026 forbids new default-on hard errors and reinterpreted syntax. 0.38 and 0.39 are held; in 0.36 the pilot issues and #1866 are held. Paid runs need registration. Tokens and cost are "a reported column, not a gate" under the adopted strategy. |

### 3.1 Where the extra session tokens go

Recomputed for this proposal from each epoch's `runs.csv` (valid, accepted runs; means per run). The cost ratio weights tokens by typical relative prices (cache write 1.25, cache read 0.1, output 5, against input 1). Those weights are assumed, not taken from the runs.

| Epoch, Calor arm against `csharp` | n | Cost | Turns | New context | Share of excess cost: new context / re-sent context / output |
|---|---:|---:|---:|---:|---|
| `rust-b1-033`, `calor+initialized` | 20 | 2.02× | 7.75 vs 4.35 | 21.6k vs 9.4k | 54 / 38 / 8 |
| `eval-030-stage1-c6`, arm A | 50 | 1.46× | 7.30 vs 6.12 | 16.9k vs 10.0k | 56 / 29 / 15 |
| `eval-030-stage1-c6`, arm B′ | 50 | 1.33× | 7.18 vs 6.12 | 15.7k vs 10.0k | 65 / 34 / 1 |
| `rerun-1645-033`, `calor` | 59 | 1.33× | 6.32 vs 4.92 | 16.4k vs 11.5k | 52 / 40 / 8 |
| `w5-replication-033b`, `calor` | 45 | 1.22× | 5.80 vs 4.58 | 11.6k vs 9.8k | 37 / 45 / 17 |

What this shows:

- **83% to 99% of the excess is context.** Output is 1% to 17%.
- **The new-context excess is 2k to 12k tokens per run.** That is the size of the teaching payload, and it is largest in the arm that runs `calor init`. Setup is the visible suspect.
- **Calor takes 1.2× to 1.8× the turns.** Each extra turn re-sends the whole context.

What it does not show:

- **Anything about real project sizes.** These are tasks of roughly a hundred lines. A fixed payload dominates them and shrinks toward nothing on a large codebase, where reading existing source dominates. The table cannot rank density against setup for real work.
- **Why the turns differ.** In `rust-b1-033`, iterations-to-green and first-build pass rate are 1.00 in every arm, so the extra turns are not repair. Each sampled initialized run records one primer read. Agents edited files directly (`editMechanism: raw`, `mcpWrites: null`); they did not write through MCP.
- **A registered comparison.** The reports say these Calor-to-C# figures are descriptive and are not to be compared across epochs.

### 3.2 Static estimates (run 2026-12-23, after revision 2)

These are the two no-cost estimates that D1 and D2 call for. They were run after the adversarial review and have not been reviewed themselves.

**Method.** Every `.calr` file on `origin/main` in current syntax (no `§` marker) under the agent-task pairs, `tests/TestData/ActiveSyntax`, `tests/E2E/agent-tasks`, and `samples`: 845 files, 674 after removing byte-identical copies, 3,222 callables, 213,448 tokens. Counts are `o200k_base`, offline. Lines were classified by indentation: a `func` or `ctor` line plus its effect row and `=>` lines is *signature*; the rest of that block is *body*.

**Signature against body.**

| Subset | Files | Tokens | Body share | File with bodies removed | Mean per callable: signature / body |
|---|---:|---:|---:|---:|---:|
| Agent-task pairs | 72 | 39,244 | 73.3% | 26.7% of file | 27.6 / 89.3 |
| Samples, docs, other | 265 | 142,913 | 56.0% | 43.9% | 26.7 / 38.2 |
| Test fixtures | 337 | 31,291 | 33.9% | 65.4% | 19.3 / 13.2 |
| All | 674 | 213,448 | 55.9% | 43.9% | 25.0 / 37.0 |

Reading a file as signatures only costs 27% to 44% of reading it whole, on the code that most resembles real work. The agent-task pairs are the closest thing in the repo to application code; the test fixtures are mostly one-line functions and understate the saving.

**Denser body forms.** Saving as a share of whole-file tokens:

| Probe | Agent-task pairs | All files | Needs |
|---|---:|---:|---|
| E1 drop binding types (`let int:x = e` → `let x = e`) | 2.19% | 1.88% | new syntax |
| E2 drop a bare `!` line (pure by default) | 0.96% | 2.57% | new edition; conflicts with `Calor0124` |
| E3 drop redundant outer parentheses on `return`, `if`, `while`, `set` | 0.94% | 1.05% | formatter only, if the bare form is already legal (both forms occur in the corpus) |
| E4 implicit return on the last body line | 0.65% | 1.39% | new edition |
| E1 to E4 combined | **4.75%** | **6.89%** | |
| W1 abbreviate keywords (`func`→`fn`, `return`→`ret`, 14 words) | 0.00% | −0.01% | |
| W2 one space per indent level | 0.23% | 0.42% | |
| W3 tab per indent level | −0.85% | −1.83% | |
| W4 remove blank lines | 0.11% | 0.20% | |

What this shows:

- **Abbreviating keywords saves nothing.** A common English keyword is already one token, so `fn` costs the same as `func`. This is the main lever of the token-minimal languages (ilo's short aliases), and on this tokenizer it is worth zero.
- **Everything the compiler could infer is worth 5% to 7%**, and most of it needs a new edition.
- **Hiding bodies is worth 56% to 73% per file read.** That is roughly ten times the largest body-form saving.

Limits: the classifier is a line heuristic, not the parser; it does not count private return types or accessor bodies. The tokenizer is the `o200k` proxy, not the Anthropic `count_tokens` reading the 0.30 rule requires. The corpus is fixtures and task pairs, not a real project. The table says what a signature-only read saves; it does not say how many reads in a session could be signature-only. That is still D0's question.

### 3.3 Proof blockers and over-declared effects (run 2026-12-23, after revision 2)

Both analyses used the 0.35.0 compiler, built from `origin/main` in a scratch directory with an isolated home. Neither has been reviewed.

**Proof blockers.** `calor verify --obligations --format json` on the 22 kernel files (11 hand, 11 as authored). The obligation tracker reports the same picture in both layers: 51 boundary checks and 93 unsupported obligations. This matches the close-out's 57 unknown locals, 17 call sites and 51 runtime-only entries exactly. The close-out's other 78 kernel-hand rows (body references, contract calls, incomplete models, loop refusals) come from the contract channel and were not re-derived here.

| Reported reason, kernel tracker | Count | Share |
|---|---:|---:|
| Unknown variable | 57 | 61% |
| Call site not modeled | 17 | 18% |
| Path not modeled (guard, loop, `try`, early exit) | 14 | 15% |
| Dropped entry refinement | 4 | 4% |
| Reads state the body may change | 1 | 1% |

The new fact is what the unknown variables are. **56 of the 57 are named `i`, declared with `var` and reassigned in the same file: loop counters.** The other is `idx`. And 76 of the 93 unsupported obligations are array index bounds. The project inventory shows the same thing in converted code: 28 of its 44 goals fail with `Unknown variable 'i'`, `'j'`, `'k'` or `'ti'`, and all 44 are index checks.

So one cause accounts for the largest class in both populations: an index into an array inside a `while` loop cannot be proven, because the loop counter is not in the solver's model. Counted against the close-out totals, that is 57 of 222 in the kernel and 28 of 44 in the project inventory. Callee contracts (VC-5) address 52 of 222 in the kernel and 0 of 44 in the inventory.

Limits: "loop counter" is inferred from the name and a `var` plus `set` pattern, not from the parser. The kernel was chosen as scalar rule code, so it over-represents loops over arrays. The count ranks obstacles; it is not a rate of agent defects.

**Over-declared effects.** `calor query effects` returns the declared row, the inferred row, and a verdict for one declaration. It was run on every callable in the 156 distinct directories of agent-written task modules under `tests/TestData/ActiveSyntax/bench` (2,146 callables).

| | Count |
|---|---:|
| Callables with a declared row and a concrete inferred row | 2,120 |
| Of those, non-empty declared rows | 249 |
| Declared row wider than the inferred row | **0** |
| Declared equals inferred | 2,113 |
| Declared narrower than inferred (under-declared; these are seeded-defect starters) | 7 |

That mirror was migrated from pre-0.30 syntax, so the rows were checked against the originals: all 3,003 rows that exist in both are identical. These are the rows the agents wrote.

Limits: the non-empty rows use only `fs:r`, `fs:w`, `fs:rw`, `mut`, `alloc` and `cw`. There is no network, database, time or random code in the sample. The tasks are small, and an agent can copy the required row out of the `Calor0410` message, which would explain the exact match.

## 4. Engineering underneath the bet

The items below are from revision 2 and are kept as the record of each idea. **None of them is built in this wave** except where §0.2 says so: D0 becomes a static bound, D1 a design note, V1 applies only to the new preservation obligations, and V3's loop modelling becomes a scratch count. Where §0 or §7 differs from the text here, §0 and §7 govern.

### Density track

**D0. Decompose the cost (first).** Split session cost into a fixed part (setup, teaching, tool list) and a part that scales with source read. Two inputs are needed:

1. Transcripts for the 0.33 epochs. They are not in the tree ("Transcripts are not published"). The agent looks in the repository and `.local/` only (§0.2); if they are there, it classifies the extra Calor turns from them at no cost.
2. One new measurement: a multi-file *modification* task on a codebase of a few thousand lines, recording tokens read by source (own file, other files, tool replies, setup). This is a paid run and needs registration under rule 4, with equipped C# as a comparator under rule 7.

*Decides:* D1 and D3. *Kill:* if (2) is not run, D1 proceeds on a static bound and says so. In this wave it is not run (§0.1).

**D1. Signature-first context.** This is the premise taken literally. A Calor signature states what a caller may rely on: refinements, postconditions, effects. So the default view of any declaration the agent is not editing should be its signature, and the body should enter context only on request. `calor_structure` and `calor_navigate` already return signatures; the change is to make that the default read path in the agent instructions and tools, and to give tool replies a size budget (qq caps replies with `-b 512`).
Sigil and the drafted `calor spec` command (`machine-zone.md` §3) are the same idea aimed at human reviewers. One renderer can serve both, and it settles the docs conflict: the signature is the surface humans and agents read; the body is machine-only.
*Static estimate (done, §3.2):* a signature-only read costs 27% of a whole-file read on the agent-task pairs and 44% across all files.
*Gate:* tokens read per accepted task on the D0 task. *Kill:* agents request the body anyway in more than half of reads, which would mean signatures are not yet sufficient to work from. That result would itself be worth knowing, because it measures how much of the contract is actually in the signature.

**D2. Static probes of denser body forms.** Two candidates, both counted over the native corpus with the 0.30 rule (Anthropic `count_tokens`, no worse on `o200k`), with no agent runs:

- *Elision.* Remove what the compiler already infers: binding types, private return types, redundant keywords.
- *Wire form.* A compact spelling the compiler expands to canonical source, as Edict does with its short keys. Stored and authored forms differ; the formatter owns the canonical one.

*Gate:* report the body-token saving for each. Whether a saving justifies a new edition is the maintainer's call and is kept out of the measurement.
*Result (done, §3.2):* elision saves 4.75% to 6.89% of file tokens in total; the wire form saves nothing, because short keywords cost the same tokens as long ones. *Recommendation:* close D2, with one exception. If the bare forms of `return`, `if`, `while` and `set` are already legal, have the formatter emit them: about 1%, with no language change. Confirm against the grammar and repeat the count with Anthropic `count_tokens` before acting.

**D3. Initialization payload diet.** `tools/list` alone is 7,627 proxy tokens, five times the primer. Issue #1824 proposed shortening, merging behind an `action` parameter, or lazy-loading; it was conditional on a Stage 2 run that did not happen, and was closed as not planned on 2026-12-10. Extend it to the whole `calor init` payload, with a `TokenBudgetTests` ceiling.
*Gate:* D0 must first confirm the payload is loaded in the measured arms and accounts for the new-context excess. *Kill:* if the extra turns turn out to be harness or primer turns, D3 reduces to "inline the primer".

### Verification track

**V1. Stable obligation IDs and a per-declaration headline.** Add, beside `obl_{n}`, a stable ID built from declaration ID, obligation kind, and ordinal, so `classify-change` and a reviewer can follow one obligation across edits. For the headline, adopt Thermite's rule at declaration grain: each public declaration reports its weakest obligation status, and a project reports the distribution. A project-wide minimum would read "runtime-only" for every project and carry no signal. Also adopt Thermite's other rule if it is not already enforced: a counterexample is `Refuted`, never a downgrade to a weaker status.
*Kill:* none needed; this is reporting. The stable ID is a new field, so no consumer of the JSON breaks.

**V2. Report over-declared effect rows.** Sigil requires declared effects to equal inferred effects. Calor reports only under-declaration; `Calor0401` exists for the other direction and is never emitted. An over-wide row on a public member weakens what the signature promises, which matters more once D1 makes the signature the thing agents read. Ship as a warning.
*Gate (rule 3):* count over-declared rows in existing agent-written modules first. *Kill:* a zero count.
*Result (done, §3.3):* 0 of 249 non-empty rows are over-declared. **Hold V2** under its own kill rule and rule 3. Reopen it only if a sample with network or database code shows a non-zero rate.

**V3. Rank proof blockers by cause.** The close-out's cause table for the kernel hand layer reads: other 163 (including 57 unknown locals, 51 runtime-only, 30 loop refusals), calls 52 (17 call sites, 29 body references, 6 contract calls), arrays 5. In the project inventory, calls are 0 of 44 and unknown locals are 25 by the close-out's count. The inventory's own rows sum to 28 (§3.3); the two figures are not reconciled, and step 5 recounts. So callee contracts (VC-5) would not move the corpus at all, and unknown locals are the larger class in both populations.
Under the recorded rule, VC-5 "may be scheduled" only on a "core viable" reading. The 0.35 reading did not reach it, so nothing here schedules VC-5. The proposal is to write the one table D5 asks for, ranked by goals unblocked per population, and let the maintainer decide. No compiler work is proposed until then.
*Result (done, §3.3):* the unknown locals are loop counters. Modelling a mutable counter under its loop guard is the single change that reaches the largest class in both populations (57 of 222 kernel goals, 28 of 44 inventory goals). *Recommendation for D5:* do not schedule VC-5; make loop-counter modelling the next proof investment. Checked against the issues on 2026-12-24: #1878 covers `var` and `set` in loop-free bodies and is the prerequisite; #1882 covers loops with written invariants; #1883 covers loops with none, reported as `Assumed`. The kernel's loops have no written invariants, so the path is #1878 then #1883. Reaching a goal is not proving it: each also needs the bound to follow from the guard and the parameter refinements, so the yield is at most those counts.

### Also out of this wave (§0.2)

**An `ai` effect.** One effect code for model inference, plus manifests for the common .NET AI client libraries. A reader then sees in the signature which functions can call a model. Vera, AILANG and Lumen all do this. It is additive, so the edition allows it. A base-rate gate would be circular: agent-written samples contain no model calls because no manifest exists. So this is a positioning decision. Budgets, grants, replay and approval gates are orchestration and stay out of scope under the 2026-12-08 direction.

**A `Bounded` status.** Thermite places bounded model checking between proof and runtime checks. For Calor it would sit between `Proven` and `runtime-only`. Three conditions would apply: the runtime guard stays; `Bounded` is never counted or published as `Proven`; and the gate is whether bounded checks catch seeded mutants that tests miss, not how many goals change label. It would not help unknown locals, which are a modelling gap. It is a second checking engine and competes for the same slot as the recorded P3-7 spike (agent-written, kernel-checked proofs; decision S8). Pick at most one.

## 5. Not proposed

Each row gives the merit argument. The edition constraint is noted separately because it is a cost, not a reason.

| Idea | Verdict on merit | Edition cost |
|---|---|---|
| Mandatory contracts by default | Not yet. With proof yield near zero, a mandatory postcondition is in practice a mandatory runtime assertion, and without callee contracts it helps only its own function. The W5 result (9/9 in all three arms) is a ceiling effect: it neither shows nor rules out value. Vera pairs its mandate with a working tier 1; Edict rejects the mandate outright. Revisit when a kernel file passes strict. | New edition, or a per-module opt-in |
| Typed slot references | No. Their purpose is to remove shadowing bugs, which Calor already rejects at compile time. No language reports a benefit, and none reports harm beyond Goth's small index-error share. Untested rather than disproven, but not worth an experiment slot with no defect class left to remove. | New edition |
| JSON or AST as source | No. Costs more tokens to read (Edict's own statement), and AST-only storage is a recorded non-goal. The useful part, a compact authored form the compiler expands, is D2. | — |
| Non-human character sets | No. Unfamiliar characters cost more tokens (`§IF` 23 against `if` 20). | — |
| Statement-level node IDs | Not now. Agents in the measured runs edited files directly and did not use the MCP write path at all, so finer addressing has no observed user. | — |
| Typed repair plans (Zero) | Already the direction: fix edits exist and #1790 added fixes for the codes agents hit. No repair turns appear in the latest runs. | — |
| Termination measures (Vera's `decreases`) | Worth having; already tracked as unscheduled 0.35 leftovers. Nothing new to propose. | — |
| Typed holes (Thermite, Tacit) | No evidence and no observed need: first-build pass rate is 1.00. | — |
| Grammar-constrained decoding (Axis) | Needs decoder access that hosted models do not offer. Watch. | — |
| Locale keyword packs (Faber) | Serves human readers. Faber's other idea, choosing keywords by model vote, is the method 0.30 already used. | — |
| Approval gates, grants, replay (Edict, Lumen) | Orchestration; out of scope under the adopted direction. | — |

## 6. Gemini's five suggestions

| Suggestion | Verdict |
|---|---|
| Mandatory contracts | Not yet (§5). Opt-in strict coverage exists. |
| Per-obligation assurance | Already built. Add stable IDs and the per-declaration headline (V1). |
| Node-keyed structured diagnostics over MCP | Partly built: JSON diagnostics carry the declaration ID. Node-level keys have no observed user (§5). |
| Typed slot references | Reject (§5). |
| First-class typed LLM and tool effects | One `ai` effect is a cheap, additive option. It is a positioning decision, put to the maintainer (§4). |

## 7. Work order

Steps 1 to 4 are the wave. Steps 5 and 6 are analysis only and may be done at any point. Sizes are estimates; for step 3 the encoder's entry points were read, the rest were not.

**Step 0. Housekeeping (one pull request).** Add this proposal, the feasibility report and a roadmap amendment: the second 0.36 engineering entry with its displacement line (A2) and the F1 exception (A3). File one issue per step below in 0.36. Filed 2026-12-24: steps 1 to 7 are #2252, #2253, #2254, #2255, #2256, #2257 and #2258.

**Step 1. Register, then select components.** The registration is a new revision entry in Annex A of the agent-native gates, the registry of record. It is merged before any candidate repository is opened, and it freezes everything in steps 1, 2 and 4.

- *Repositories.* `gh search repos` with language C#, licence MIT, Apache-2.0 or BSD-3-Clause, not archived, not a fork, sorted by stars. Take the first 200.
- *Component.* Within each repository, in order, search file names for the registered terms (pricing, discount, quota, entitlement, rate limit, fee, tax, shipping). A component is one class whose public methods take and return only integers, booleans or enums. The verifier does not model `decimal`; classes excluded only for it are counted.
- *A behaviour change* is a commit after which some method body of the component has a different Roslyn syntax tree, ignoring trivia. This is computed, not judged.
- *Inclusion.* At least 20 behaviour changes, and at each of them the class, with the same-repository types it names, compiles in a scratch project against the base class library alone (§0.3).
- *Take* the first three components that meet inclusion. No replacement once screening starts.
- *A second, labelled group.* The external reviewer named five applications: nopCommerce, Orchard Core, Jellyfin, Umbraco and QuantConnect LEAN. The same component and inclusion rules are applied to them, and up to two components are taken. Their results are reported separately as "named, not rule-selected", and do not count toward the readings in step 4.
- *Stop.* If the 200 repositories yield none, record "no public component found". Steps 2 to 4 are not run.

**Step 2. Screen.** For each component, take the 20 most recent consecutive behaviour changes. A change is eligible when all four hold:

1. *A stated request:* a linked issue, pull-request description or commit message that says what behaviour should change.
2. *Reproducible prior behaviour:* the parent commit's component compiles under the inclusion rule.
3. *An independent expected outcome:* concrete expected values in the issue text, or tests added by a different author or in a later commit. Tests added by the patch's author in the same commit are counted separately as *relaxed* eligibility.
4. *Supported scope,* decided from the C# alone: the changed method has no loop, no call, and no field read or write, uses only integers, booleans and enums, and is built from the statement forms the 0.35 encoder models (returns, local declarations, assignments to scalar locals, `if`/`else`, and a leading guard that throws). The registration lists the forms. An enum is carried as its underlying integer, limited to its declared members, in both arms. This is an approximation of what the encoder accepts. The screen reports **screen reach** from criterion 4 alone. Where step 4 runs, **final reach** removes every screened change that the flag reports as `not-checked` for any reason, and abandon condition 2 reads final reach; where step 4 does not run, it reads screen reach and says so. No Calor is written at this step.

Also recorded for every change: whether its input space can be enumerated (at most 2³² combinations), and whether a later commit fixed a defect this change introduced. Those later-fixed changes are the only real defects in the study.

- *Advance* a component with at least six eligible changes across two rules, including three edits to one rule (the external proposal's rule, unchanged).
- *Relaxed branch.* If a component advances only when relaxed changes are counted, steps 3 and 4 still run on it, and its reading is capped at "feasibility only".
- *Also counted:* changes that meet criteria 1 to 3 and fail criterion 4 for one reason only: a call, a loop, a field, or a type. **Screen reach** is the share of changes meeting criteria 1 to 3 that also meet criterion 4. It is read here, and it feeds abandon condition 2 (step 4).
- *Stop.* If no component advances, record the counts and the exclusion reasons. Steps 3 and 4 are not run, and the wave ends after steps 5 to 7.

**Step 3. Build the comparison, in both arms (S–M).**

*Calor: an experimental flag on `calor verify`,* in two forms: `--against <git-ref>`, which matches declarations by declaration ID, and `--against-file <old.calr>`, which matches by name and needs no ID index. Step 4 uses the second. It encodes both bodies against shared inputs and reports:

| Finding | Meaning |
|---|---|
| `unauthorised-difference` | an input outside the declared region where the two revisions' outcomes differ |
| `no-op` | no input inside the region behaves differently |
| `introduced-exception` | the new revision can throw where the old one returned |
| `domain-narrowed`, `domain-widened` | an input accepted before is rejected now, or the reverse |
| `effects-changed` | the declared effect rows of the two revisions differ |
| `not-checked` | the reason the encoder refused a body |

- *The change file,* passed with `--change <file>`, gives per declaration a region (a Boolean expression over the parameters) and, optionally, a permitted domain change. With no entry, nothing may change.
- *The requested behaviour* inside the region stays an ordinary postcondition on the new revision. Comparison cannot check it (feasibility report §4).
- *Each counterexample* gives the inputs, the old outcome and the new outcome. No minimisation and no counting.
- *Output.* A new additive array, `changeFindings[]`, in the JSON envelope, with a minor schema version bump. The closed seven-status vocabulary is not extended. Each finding carries a persistent ID built from the declaration ID and the finding kind.
- *Overflow policy.* Overflow checking is a per-module setting. The flag refuses a pair of revisions whose policies differ. In a checked module "outcomes differ" is as the spike has it. In an unchecked module `+`, `-` and `*` wrap and do not throw, so they are compared on wrapped values. Division and remainder still throw in both settings, on a zero divisor and on `int.MinValue / -1`, and stay in the exception comparison. The spike got the first part wrong: on an unchecked module it reported "old throws" for a product that in fact wraps.
- *Other guards.* The flag reuses the production guards the spike skipped: the modelled-forms whitelist, the vacuity check, demotion to `Assumed` for the string and nullable-reference models, and exit-state encoding.
- *Rule 3.* An absent `unauthorised-difference` would be a new guarantee. Its base rate in agent output cannot be measured in this wave, because the wave has no agent run. Rule 3's hold branch for an unmeasurable base rate therefore applies from the start and whatever the wave finds: no guarantee is added. The flag is experimental (diagnostics in the `Calor12xx` range), off by default, gates nothing, elides nothing, and is not added to the frozen proof-claim packet. Step 2's count of later-fixed changes is recorded as a proxy from human commits; it is not the rule 3 measurement and cannot lift the hold. Leaving experimental status needs a later registered measurement in agent output and a maintainer decision.

*Equipped C#: a harness under `tools/`,* with two checks that both take the same region and the same requested-behaviour predicate. Differential testing calls the old and the new method on boundary values and random inputs. The Z3 check encodes both revisions by hand against the `Microsoft.Z3` bindings the repository ships. Both emit the same findings.

- *Exit.* The feasibility report's twelve cases are rebuilt as fixtures. A CI test reproduces all twelve in the Calor arm and the eleven that have a C# counterpart (all but the effects case) in the C# arm, and replays every counterexample against compiled old and new code.
- *Stop.* If the production guards refuse some of the twelve, record which guard and continue with the rest. If they refuse more than half, stop the step; step 4 then does not run.

**Step 4. The necessity comparison (needs A3).** No agent arm is measured: no agent is given a task in either language and compared. Verdicts come from deterministic tools and candidates from mechanical mutation, and nothing is paid for, so rule 4's registration of a paid agent run does not apply. One model-written artifact is assessed, and it was part of the plan as approved: a subagent writes the region and predicate blind, both arms receive the same ones, and the share of wrong regions is reported (abandon condition 4). That figure describes the instrument and the difficulty of writing a region. It is not a comparison between the languages, it is labelled "same-family author", and it supports no claim about what agents do. The Annex A entry from step 1 is its registration.

- *Evidence first.* For each eligible change, a subagent is given only the parent commit's component and the stated request. It never sees the historical patch or any candidate. It writes: the old rule in Calor; the region and the postcondition for the requested behaviour; and, for the C# arm, the Z3 encoding and the same region and predicate. The reviewer checks the two arms for parity.
- *Overflow.* Each fixture is registered with the overflow policy of its C# source: unchecked unless the project or the method says otherwise. The Calor module uses the same policy.
- *The reference* for a change is the historical patch. Where step 2 found a later fix, the reference is the fixed version, and the original patch becomes a candidate of class "historical defect".
- *Candidates* are made in C# by mutation rules fixed in the registration:

| Class | How it is made |
|---|---|
| Reference | as above |
| Unchanged | the parent commit's body |
| Scope violation | the patch's edit applied to a sibling branch as well |
| Wrong result | each changed constant moved by one; each changed comparison flipped between strict and non-strict |
| Refactor | branch order swapped, or a condition negated with its arms exchanged |
| Historical defect | the defective patch, where there is one |
| Weakened specification | a wrong-result candidate together with an edited region or postcondition |

- *Ground truth is established by execution, not by class.* A candidate is **wrong** only if some concrete input, replayed on compiled code, gives a different outcome from the reference. Inputs are sought by boundary values, 10⁸ random samples, and both arms' solvers; a solver's witness counts only after replay confirms it. A candidate for which no such input is found is **equivalent or undetermined**: it is excluded from the wrong set and counted. The reference and any refactor with no differing input are **right**. So a mutation that happens to change nothing is never scored as a missed defect.
- *A checker defect is judged against what the checker claimed, not against the reference.* Each arm claims three things about a candidate it accepts: outside the region its outcome equals the parent's; inside the region it differs from the parent somewhere; inside the region it satisfies the predicate. The second claim is existential, so an arm that accepts must supply its own input inside the region on which the candidate differs from the parent, and that input is replayed. A **checker defect** is an accepted candidate where a replayed input contradicts the first or third claim, or where the arm's own input for the second fails replay. A wrong candidate accepted with no checker defect is a **specification miss** only when replay shows the cause: the reference itself differs from the parent outside the region, or the reference or the candidate satisfies the predicate on the input where they differ. Both are counted for both arms alike, and a specification miss is not a soundness finding. Anything else is **unresolved**, reported and counted in neither.
- *Translation.* A second subagent rewrites each C# candidate body in Calor. Each pair is checked by running both compiled forms on the boundary values and 10⁶ random inputs. A pair that disagrees is excluded and counted.
- *Verdict rules, registered per arm.* All three checks use the same region and requested-behaviour predicate.

| Check | Rejects a candidate when |
|---|---|
| Calor | `unauthorised-difference`; `no-op`; a refuted postcondition; `effects-changed`; or an `introduced-exception`, `domain-narrowed` or `domain-widened` finding that the permission rule below does not allow |
| C# differential testing | a sampled input outside the region gives a different outcome from the old method; or no sampled input inside the region does; or a sampled input inside the region violates the requested-behaviour predicate; or a sampled input that the permission rule below does not allow |
| C# Z3 | the same four, as solver queries |

An **outcome**, in every check and in ground truth, is the returned value or one of three exception classes: arithmetic overflow, division by zero, or guard rejection. Guard rejection is any exception raised by a `throw` statement in C#, whatever its type, and a failed precondition or refinement in Calor. A C# guard clause is re-authored in Calor as a precondition, because the 0.35 body encoder does not model a general `throw`; the two raise different CLR exception types, which is why outcomes are compared by class. Two throws of different classes are different outcomes. The flag is built to this rule; the spike treated any two throws as equal, and that is not carried over.

One permission rule holds for all three checks: an input where one revision returns and the other throws, or where the two throw different classes, is a rejection unless the change file permits a domain change that covers that input. Calor's `introduced-exception`, `domain-narrowed` and `domain-widened` findings are the three cases of this one rule. A thrown outcome inside the region violates the predicate. `effects-changed` has no C# counterpart for a method that criterion 4 admits (no call, no field), and a rejection on it alone is reported separately, not as a Calor-only catch.

Equipped C# rejects when either of its checks rejects. A `not-checked` result is its own outcome, neither accept nor reject. A weakened-specification candidate is rejected in both arms by the harness, which refuses a change file or predicate whose hash differs from the registered one; `calor verify --weakening-check` is also run on the postcondition and its result recorded, not scored.

- *Measured per arm:* false assurances (a wrong candidate accepted), split into checker defects, specification misses and unresolved; false alarms (a right candidate rejected); `not-checked` cases, size of the authored evidence in `o200k` tokens, and machine time.
- *Measured once:* **region errors**, the share of blind-written regions that do not contain every input on which the reference differs from the parent.
- *Not measured:* human hours (§0.2). *Not run:* a conventional C# arm (rule 7), because third-party tests are never executed; the close-out records it as not run.
- *Pooling.* Readings pool the rule-selected components that advanced under strict eligibility. Components that advanced only under relaxed eligibility, and the named group, are reported beside them and do not enter a reading.

**The four abandon conditions**, from the feasibility report. They are read in this order, and every one is reported even after an earlier one fires. The thresholds are judgments.

| # | Condition | Fires when | Then |
|---|---|---|---|
| 1 | Soundness | Calor has a checker defect (step 4): it accepts a candidate, and a replayed input contradicts what it claimed, such as a difference from the parent outside the region | File under the soundness-sweep label; fix, or refuse the form; re-run the affected rows; report both attempts. If only refusing the form closes it, the screen's reach is recomputed without that form. If neither closes it, the capability is withdrawn. |
| 2 | Reach | reach is below one half: final reach where step 4 ran, screen reach otherwise (step 2), after any form refused under condition 1 | Record "does not reach real rule code". Steps 3 and 4 still finish on the eligible changes; nothing further is proposed for the capability. |
| 3 | Necessity | Calor rejects at least one wrong candidate, and equipped C# rejects every wrong candidate Calor rejects | Record "useful, not language-specific: belongs in shared .NET tooling". Keep the harness; make no Calor claim. Whether differential testing alone would have sufficed is recorded beside it. |
| 4 | Region cost | more than one blind-written region in three is wrong | Record "the region is as hard to write as the specification it replaces". |

The reading is **"necessity supported on the public proxy"** only if all of these hold: no condition fired, including a soundness finding that was later fixed; Calor rejects a wrong candidate that equipped C# accepts, on a finding other than `effects-changed` alone, on at least three eligible changes across two rules; and Calor has no more false alarms than equipped C#. If Calor rejects no wrong candidate at all, the reading is "nothing to compare". Anything else is **"inconclusive"**: not equivalence, and not support.

No reading is a demand result. None lifts a hold, changes the F1 selection beyond the A3 exception, or enters the 0.37 verdict.

**Step 5. Loop modelling: a count, not a build (S).** In a scratch copy of the compiler, never merged: model a mutable counter under its loop guard just far enough to re-run the kernel and the project inventory, and report four numbers.

1. How many of the blocked obligations become provable.
2. How many then stop at a second unsupported construct, and which.
3. How many of the step 2 changes were excluded only for a loop, and how many only for a call. For calls, note what a sound opaque-callee treatment would need (§9).
4. The unknown-variable count in the project inventory, recounted, since the close-out says 25 and the inventory's rows sum to 28.

Nothing is scheduled on the result. #1878 and #1883 stay unscheduled.

**Step 6. Context: a bound and a design note (S).**

- *The bound.* From the modification tasks under `tests/E2E/agent-tasks`: tokens to read each task's files whole, against signatures plus the bodies the reference solution edits. It says what signature-first reading could save at most, not what agents do.
- *The design note.* A progressive context model, recorded for a later wave that has an agent run: level 1 is name, parameters and return type; level 2 adds contracts and effects; level 3 adds examples and dependencies; level 4 is the body; level 5 is the surrounding source. The measures would be cost per accepted change, correctness, and how often a body was read without need. Revision 3's kill rule ("more than half of reads request the body") is withdrawn as arbitrary: a few large avoided reads could pay for the feature.
- Nothing is built. Agent instructions and tools are unchanged.

**Step 7. Close-out.** As §0.6.

## 8. Decisions

None is left open beyond the four answers in §0.1.

| Earlier decision | Now |
|---|---|
| Is review evidence the bet, and is there a component? | The bet is verifiable change (§0.2), tested for necessity. The component is A1. |
| Pursue density, and in which form? | Context density is the right form; a bound and a design note only (step 6). |
| "Signature is the read surface" as the public position | Rejected for now (§0.2). |
| Transcripts, and a registered run | No run in this wave (§0.1). |
| D5 | Left undecided. |
| Host and displacement | A2. |
| The `ai` effect; `Bounded`; the P3-7 spike | Out of the wave (§0.2). |
| Loop modelling | A count only (step 5). |

## 9. Adversarial review record

Revision 1 of this document was reviewed by two independent agents: a fact-checker working only from `origin/main`, and a reviewer instructed to argue the maintainer's premise against the draft. Revision 1 argued that density was "aimed at the wrong target" and proposed thirteen items in three tracks. The findings below were verified before being accepted.

| # | Finding | Disposition |
|---|---|---|
| 1 | The "92% of excess is context" figure came from one arm on tiny tasks. The excess is mostly fixed setup, which says nothing about real project sizes. It does not refute density. | Accepted. §1 and §3.1 rewritten; the breakdown was recomputed on four epochs. Density is now the lead track, as context density. |
| 2 | The body-density probe was a strawman: output-side only, a 15% gate, and a pre-loaded edition veto. Signature-only views, a wire form, and compiler-written boilerplate were missing. | Accepted. Replaced by D1 and D2; the edition cost is kept out of the measurement. |
| 3 | The turn-gap story contradicted the data: no repair turns, direct file edits, no MCP writes. | Accepted. "Machine-applicable fixes" and "write-and-check" were dropped. |
| 4 | "Write, then check, then read: three turns" was wrong. `calor_file_write` already checks and applies in one call. | Accepted. §3 corrected. |
| 5 | The transcript analysis was called free. The 0.33 transcripts are not published. | Accepted. D0 now states the dependency. |
| 6 | Callee contracts were scheduled "in parallel", against recorded decision D5 and its gate. Calls are not the largest class, and they are 0 of 44 in the project inventory. | Accepted. Now V3: a ranking and a decision, no compiler work. |
| 7 | Proof-yield figures mixed the as-authored and hand layers. "0 of 19" pooled two layers of the same modules. | Accepted. §3 corrected. |
| 8 | A project-wide minimum headline would read "runtime-only" forever. | Accepted. V1 uses per-declaration minimum plus a distribution. |
| 9 | `Bounded` was under-specified, its gate measured relabelling, and it ignored the P3-7 spike. | Accepted. Moved to an open decision with three conditions. |
| 10 | Success targets (1.3× cost, one kernel file passing strict) had no derivation, and cost is not a gate under the adopted strategy. | Accepted. Targets removed. |
| 11 | Rule 1 was misread: unclaimed ledger rows are not capacity, and 0.36 is only partly held. | Accepted. §7 corrected. |
| 12 | Evidence from other languages was over-read as negative. | Accepted. §2.1 retitled and rewritten. |
| 13 | Rejections were argued from the edition rule, not on merit; several ideas had no verdict. | Accepted. §5 rewritten with a merit column and five added rows. |
| 14 | Tool-surface reduction is already issue #1824; over-declared effects already have code `Calor0401`. | Accepted. D3 and V2 now cite them. |
| 15 | The `var` rebind "hole" is documented design. | Accepted. Item dropped. |
| 16 | The `ai` effect's base-rate gate is circular. | Accepted. Now a positioning decision. |
| 17 | E1a was misdescribed as testing structured edits. | Accepted. §2.1 corrected. |
| 18 | The "8 fix sites across 257 codes" figure is a stale 0.33 scorecard row. | Accepted. Figure removed. |
| 19 | Thirteen items is too many for one maintainer; the density question was missing from the decisions. | Accepted. Seven items with sizes; decision 1 added. |

**Not resolved by review.** Revision 2 has not itself been re-reviewed, and neither have the §3.2 and §3.3 results added after it.

**Revision 3 (2026-12-23).** Added §1a and reordered the summary, sequencing and decisions around the review-evidence bet from the external proposal. That proposal reports its own adversarial review; it was a self-review by the same model, and this document did not repeat it. The comparison in §1a was written by the author of this proposal, who is not a neutral judge of the two. Revision 3 is unreviewed. D1's kill criterion ("more than half of reads") is a judgment, not a derived threshold. Sizes are estimates made without reading the implementation.

**Revision 4 (2026-12-24).** Added §0 and rewrote §7 and §8 so that an agent can run the wave after the five answers in §0.1. Three substitutions carry the change, and each weakens what the result can claim: public repositories for an adopter's component; machine-decided false assurances and false alarms for human hours; and defaults in place of seven open decisions. The R4 thresholds, the three-component cap, the 200-repository limit and the 2³² and 10⁸ budgets are judgments, not derived figures. Whether public repositories contain enough eligible rule changes is unknown; the screen may stop at step 1 or 2.

Revision 4 was then reviewed once by an independent agent asked to find every point where an executing agent would still need the maintainer. It reported eleven findings; the main ones were verified against `origin/main` and the issues, and all were accepted:

| # | Finding | Disposition |
|---|---|---|
| 1, 2 | The D0 agent run needs the maintainer in person (billing attestations, a token file, client version) and had no rule-4 registration or task codebase. | Run removed. D0 is a static bound; D1 reports "not measured"; D3 not started. |
| 3 | R4 is new comparison data under F1 ("no new run"), with no answer authorising it and no Annex A entry. | Answer A3 added; Annex A named as the registry; candidates made by mechanical mutation. |
| 4 | The readings did not cover mixed outcomes; the screen had the rule re-authored after the patch was seen; candidate classes were undefined per arm. | "Inconclusive" row added; scope is now judged from C# alone and Calor is written blind in step 4; class table added. |
| 5 | The selection rule could not be run as written (code search cannot sort by stars), and third-party builds were unsandboxed. | Repository search first, a computed definition of a behaviour change, and no third-party build ever run. |
| 6 | "Solver-backed C# tool" was undefined and could cap the headline reading. | Equipped C# always gets a hand-written Z3 check. |
| 7 | Loop work was mis-scoped: #1882 needs written invariants; #1883 and the #1879 elision hold were missing; D5 is about VC-5 and VC-6 only. | Path is #1878 then #1883, sized L, under the elision hold; A4 reworded as a new scheduling decision. |
| 8, 9 | Moving #1866 freed no capacity and conflicted with its own text. | #1866 untouched; the entry claims held 0.36 pilot capacity. |
| 10, 11 | #1824 is closed; licence handling was too thin. | Corrected; manifest row per fixture. |

The revised text has not been reviewed again. Codex availability was not checked.

**Revision 5 (2026-12-24).** The external reviewer (ChatGPT) read revision 3 and raised eight points. Two were already met by revision 4. A feasibility spike was then run on the central one; its report is a separate file. Dispositions:

| # | Point | Disposition |
|---|---|---|
| 1 | The solver-against-sampling result is the main finding; compare against C# with a solver. | Accepted. The equipped arm has a hand-written Z3 check (since revision 4), and the spike ran one: same verdicts. |
| 2 | Verification of authorised change is the opportunity; "mostly a report format" is wrong. | Accepted, and confirmed: 0.35 passes a scope-leaking patch with exit 0. §1a's sentence is withdrawn. Step 3 builds the comparison. |
| 3 | Smallest counterexample and failing-input counts are low value. | Accepted. Both dropped. |
| 4 | Use open-source history; no adopter limits claims, not discovery. | Accepted (since revision 4). Its five named applications are a second, labelled group. They do not replace the frozen rule, because a hand-picked list invites selection bias and the reviewer had not checked them. |
| 5 | The fallback continues general compiler work whatever the bet finds. | Accepted. The fallback is removed; stable IDs, loop modelling and context work are no longer built independently. |
| 6 | Signature-first yes, signature-only no; the 50% kill rule is arbitrary. | Accepted. Public position rejected for now; kill rule withdrawn; progressive levels recorded as a design note. |
| 7 | Loop modelling: frequency is shown, incremental value is not; 25 against 28 is inconsistent. | Accepted. Step 5 is a scratch count; the inconsistency is recorded as unreconciled. |
| 8 | Three programmes is too many; one hierarchy. | Accepted (§0.2). |

Not adopted from that feedback: a first-class `change` construct. The region is a file beside the source until step 4 supports the capability. Also not adopted: "persistent identity" for all obligations; only the new findings get it.

Revision 5 was then reviewed once by an independent agent, against `origin/main`. It reported twelve findings. The first was reproduced; the others were checked against the source where they made a factual claim. All were accepted:

| # | Finding | Disposition |
|---|---|---|
| 1 | Overflow checking is per module. The spike assumed it was always on, which can hide real differences in an unchecked module, and C# is unchecked by default. | Reproduced: the spike reports "old throws" for a product that wraps. Step 3 now builds the query from the module's policy and refuses a policy change; step 4 registers each fixture's policy. |
| 2 | Treating an unchanged callee as an opaque function is not sound as stated: effect rows do not cover exceptions, non-termination or reads of mutable state, and "byte-identical" must hold for everything the callee reaches. Moving a call ahead of a guard would be reported as preserved. | The extension is removed from the wave. A sound version needs the callee's whole call tree unchanged and a matching "callee returns" term on each path. |
| 3 | Mutation classes carried fixed expected verdicts, but a mutation can change nothing; a sound tool would then be charged with a soundness defect. A later-fixed patch was both "accept" and "reject". | Ground truth is now established by replayed execution against a reference; equivalent mutants are excluded and counted. |
| 4 | The necessity condition could not be decided: differential testing had no accept rule, findings had no mapping to a verdict, nobody translated candidates into Calor, and the condition fired when Calor rejected nothing. | Per-arm verdict rules, a translation step with a fidelity check, and a non-empty requirement. |
| 5 | Rule 3: "preserved" is a new guarantee with no base rate and no hold branch. | The flag is experimental, gates nothing, and has a registered hold branch. |
| 6 | Eligibility did not match the encoder (decimals, same-class calls), so reach was decided in advance. | Criterion 4 now matches the encoder; reach is one ratio, read at the screen. |
| 7, 8 | The status vocabulary is closed; `classify-change` does not read verify output; the weakening tools do not see the change file; fixtures have no ID index. | A new additive `changeFindings[]` array; a two-file form; the weakened-specification check is a hash check in both arms. |
| 9 to 12 | Case counts per arm; the #1879 hold does not apply; the abandon conditions could contradict one another; no conventional C# arm. | Corrected; conditions ordered; the conventional arm recorded as not run. |

The text as revised after that review has not been reviewed again. Its author also wrote the spike, the spike's test cases and the wrong candidates in them. The step 4 thresholds (one half, one in three, three changes across two rules) are judgments. The scheme is now elaborate enough that a small screen may leave every reading at "inconclusive" or "nothing to compare".

**After approval (2026-12-24): cross-family review of the step 0 pull request.** Codex reviewed the roadmap amendment, §0, §7 and the feasibility report against the source. Seven findings, all accepted.

| # | Finding | Disposition |
|---|---|---|
| 1 | Rule 3 asks for the defect class measured in agent output. Later-fixed public commits are not that, so the amendment added a guarantee without the measurement. | Accepted. The base rate is unmeasurable in this wave, so the hold branch applies from the start: no guarantee is added, and the flag stays experimental whatever the wave finds (step 3, roadmap entry). |
| 2 | Unchecked arithmetic still throws on a zero divisor and on `int.MinValue / -1`. Comparing wrapped values alone can miss an introduced exception. | Accepted. Division and remainder stay in the exception comparison in both settings (step 3). |
| 3 | A stopped step 3 left step 4 with no checker, and the close-out wanted readings that were never collected. | Accepted. The chain of dependent steps and the "not measurable" record are stated in §0.5. |
| 4 | Ground truth is against the reference, but Calor's claim is against the parent. A wrong blind-written region could be scored as a compiler soundness defect. | Accepted. A checker defect is an accepted candidate with a replayed input that contradicts the checker's own claim; the rest are specification misses, counted for both arms (step 4, condition 1). |
| 5 | Calor rejected on introduced exceptions and domain changes; the C# checks were not asked to. | Accepted. All three checks compare outcomes (value or exception type) and carry the same four tests. A rejection on `effects-changed` alone is reported separately and cannot support the necessity reading. |
| 6 | The screen's criterion 4 admits more than the encoder models; enums are uninterpreted sorts. | Accepted. Criterion 4 names the statement forms, enums are carried as integers in both arms, and a screened change the flag refuses is removed from reach. |
| 7 | The feasibility report said an empty effect row makes the return value the whole behaviour. | Accepted. Reworded: it rules out declared side effects, not exceptions, non-termination or mutable reads. |

**Round 2 (2026-12-24).** Codex confirmed three of the seven fixes and raised six further points, all accepted.

| # | Finding | Disposition |
|---|---|---|
| 3 | The "not measurable" rule covered abandon conditions only; step 5's third number also needs step 2. | Accepted. The rule covers every reading and count (§0.5). |
| 4 | §0.5 still filed any accepted wrong candidate as a soundness finding, and "differs somewhere inside the region" cannot be contradicted by one input. | Accepted. §0.5 uses the checker-defect definition; an accepting arm supplies its own inside-region input, which is replayed. |
| 5 | The spike treats two throws as equal while step 4 compared exception types, and the arms had different permission rules. | Accepted. Outcomes are a value or one of three exception classes, and one permission rule holds for all three checks. |
| 6 | The encoder models only a leading null guard, a precondition throws a different CLR type from a C# guard, and reach was frozen before the flag ran. | Accepted. Guards are re-authored as preconditions and compared by class; screen reach and final reach are separate. |
| 8 | "No model output is scored" contradicted the blind-written region and its error rate. | Accepted. The sentence is corrected: no agent arm is compared; the region error rate describes the instrument, as the approved plan had it. |
| 9 | A wrong candidate with no counterexample found was called a specification miss. | Accepted. A specification miss needs a replayed cause; the rest are "unresolved". |

**Round 3 (2026-12-24).** Codex confirmed five of the six and raised two points, both accepted: the verdict table now refers every row to the one permission rule, and `effects-changed` compares declared effect rows, which is what the twelfth fixture changes. A verification-only pass follows.

## 10. Sources and limits

- **agentlanguages.dev pages read in full:** Vera, Calor, Edict, Faber, ilo, H0, Thermite, Zero, Mog, X07, Tacit, AILANG, Aver, Lumen, Axis, Sigil, qq, Goth, LLMLang. The other 56 entries are known only from their one-line listing. All statements about other languages are the site's descriptions. No repository was inspected, so a feature may exist that the site does not mention.
- **Faber** was named in the request as token-efficient. Its page reports no token figures.
- **The site's page on Calor** still quotes "Calor deliberately trades token efficiency for semantic explicitness", from the README. That sentence no longer matches the 0.30 token rule and is worth correcting at the source.
- **The feasibility report** ([file](2026-12-24-change-verification-feasibility.md)) holds the spike's method, its twelve cases, the reach count and the C# comparison. The spike itself was built in a scratch copy of the compiler; its source is reproduced in that report's appendix.
- **The external proposal** is quoted and summarised in §1a from a file the maintainer supplied. The example in §1a was written and verified for this document; the five candidate files are not in the repo.
- **Calor facts** come from `origin/main` documents, `runs.csv` files, and one `result.json`. For §1a and §3.3 the 0.35.0 compiler was built from `origin/main` in a scratch directory with an isolated home; no tests were run and nothing in the checkout was built. The §3.1 table is new arithmetic on existing records, with assumed price weights.
