# Strategy review: from agent-first language to verifiable software engineering

**Status:** Decision record and proposal. It takes effect only when the maintainer merges it. In session on 2026-12-08 the maintainer chose S1 and selected S2 to S5 at their recommended defaults (§10.3, §11). S6 and S8 are open. In a second session the same day the maintainer selected S7 and S9 to S11 at their recommended options (§12); for S7 that selects the staged plan, and no contact is authorised until the maintainer completes and merges the outreach entry. The issue edits of §12.7 were applied the same day and #1973 was filed. On the maintainer's approval of this text in session, the issue edits of §11 were applied the same day. No issue was filed and no compiler file was changed.
**Date:** 2026-12-08
**Baseline:** worktree at `93b1c7724` (`Directory.Build.props` reads `0.30.0`; 0.31 is at close-out with one open issue, #1644). Every code reference was read at that commit. Nothing was built or run for the first draft. Five probes were then run on 2026-12-08 with a Debug build of that commit (appendix); they confirmed two readings and corrected one. Where a conclusion is still an inference from reading code, it says "read, not run".
**Prompted by:** the maintainer's brief of 2026-12-08, "Calor: From Agent First Programming to Verifiable Software Engineering". The presentation it cites (*Faster devs, slower delivery*, Crispín Velez, 18 slides) was read after the first draft; §1.1 records what it changed.
**Reads against:** [`roadmap-0.31-0.39.md`](roadmap-0.31-0.39.md), [`2026-12-07-verified-core-amendment.md`](2026-12-07-verified-core-amendment.md), [`agent-native-strategy.md`](agent-native-strategy.md), [`2026-11-30-verification-depth-loops-old-termination.md`](2026-11-30-verification-depth-loops-old-termination.md).

Three labels are used throughout: **exists** (in the code at the baseline), **proposed** (a recommendation of this review), **research** (not recommended for scheduling).

---

## 1. Executive assessment

**The direction is right, and the repository already chose it.** The July strategy says "the product is the workflow; the language is the enforcement substrate" (`agent-native-strategy.md` §2). The 0.36 epic says "humans govern obligations; agents govern implementation" (#1697). Separate authorization for contract changes is #1702, artifact-bound evidence is #1703, a fail-closed proof run is #1868, and the comparison against C# with specifications is #1698. The brief does not change the destination. It changes two things: the public positioning, and the priority of work that now sits in held milestones.

**The evidence does not yet support the proposed tagline.** Five facts decide this.

1. A proof that removes a runtime check is reachable today only for a postcondition on a function whose signature is integer or `bool`, whose body is `return`, immutable `let` and `if`/`else`, with no call, loop or mutation (`Verification/Z3/Z3Verifier.cs:1298-1428`; calls refused at `:1014-1017`).
2. The effect system is a compile-time check against manifests that the checked project can override, with off switches in the project file. Nothing is enforced at run time, and no policy layer exists (§2.3).
3. Nothing stops an implementation agent from editing a contract or widening an effect row. The compiler's own suggested fix for an undeclared effect is to add it to the row (`Effects/EffectEnforcementPass.cs:1061-1087`).
4. Every agent measurement has Calor costing more than C#: 1.57× on the registered pool and 1.43× on all five pairs in Stage 1 (2026-12-06). Escaped defects are zero in every arm, C# included, in both green-field instruments (about 165 runs in July, 200 in December). The presentation's cost figures make the dollar premium a minor matter (§1.1); what stays unmeasured is whether it buys any human time.
5. C# with executable specifications ("equipped C#") has never been run. Human review time has never been measured.

**Recommendation.** Adopt the direction as the organizing hypothesis. Do not adopt "verifiable" or "verified" in public text yet: decision D1 of 2026-12-07 already says no public text claims a verified core before the 0.35 reading, and `docs/release-policy.md` requires 14 green sweep days for any "proven" claim. Use a staged positioning (§9).

**What should change in the plan.** Four things, in order of urgency.

1. **Before the 0.32 cut-off:** three decisions belong in the breaking-window record, because after the edition they cost a new edition (§10.1).
2. **Before 0.35:** build one base-to-head obligation comparison. The 0.35 strict mode already requires it (depth plan §4 rule 7), and it is the pilot-independent half of #1702. Today they are scheduled as two things in two milestones (§7, milestone A).
3. **In 0.35:** one evidence schema instead of four overlapping outputs (§5.3).
4. **For 0.37:** an integrity stratum and a fourth arm, so the comparison tests the gate and not only the language (§8).

**The honest limit.** The brief's problem is organizational: review, integration and delivery stability. Every instrument the project has is a single-agent, fixture-scale instrument. The only route the roadmap gives to organizational evidence is an external adopter, and outreach is "not decided, treated as decline" (#1777). The direction can be built without that decision. It cannot be validated at the scale the positioning claims without it.

### 1.1 Against the presentation

The deck was read on 2026-12-08, after the first draft. Slide numbers are in parentheses. Two of its claims were checked against public coverage (see the appendix); the rest are taken from the slides.

| Deck claim | Bearing on Calor | Effect on this review |
|---|---|---|
| AI tools cost about $12.50 per employee per month against about $8,500 for the employee (2) | Calor's 1.43–1.57× agent-cost premium is small money. It matters as wall time and iterations, and only if nothing is bought with it | Cost per accepted change is a reported column, not a gate (§8.2). The "language tax" reading is restated in time and attention (§8.4) |
| "The real costs sit elsewhere: retraining, change management, workflow redesign" (2, 3) | A new language is the largest retraining and change-management cost on offer | Added to the strongest argument against (§4.1) |
| Median team: feature-branch throughput +15%, main-branch −7%; main-branch success 70.8% (5) | The loss is at integration, where concurrent changes meet. No Calor instrument has two changes meet | New task class, "concurrent changes" (§8.3) |
| Wait before first review 3.3 h → 16 h+; PRs 154% larger; review time +91% (7) | What a human must read is the scarce quantity | The review-surface proxy (§8.1) is the first number to produce |
| "Soften: a failing test gets rewritten, not the code" (12) | The same failure as weakening a contract or widening a row. Tests are obligations too | Gate v0 protects acceptance-test paths (§10.2). The integrity stratum is the lead experiment (§8.3) |
| The checker gets the spec, never the writer's reasoning; the delivery package is spec, code and a passing test report (13) | A compiler has no context to share with the writer. The evidence record and the obligation diff are a delivery package produced with no model in the loop | §5.1 and §5.3 already have this shape; wording aligned |
| Review layer: "reviews output that was generated without a contract". Workflow layer: "depends on discipline at every gate" (10) | These are the two gaps a language can close: the contract is in the source, and the gate is a command, not a habit | The positioning in §9 |
| "Comprehension debt is the #1 long-term risk"; a human still understands every merge (11) | Reviewing only obligations grows that debt, and very few people can read Calor | New row in §4.2. The existing answer, #1707, is held |
| Elephant-Goldfish model: open source, plugins for four agent clients (14) | An agent-neutral workflow already exists for Calor to feed | Confirms "not an orchestrator" (§5.7) |
| AlphaProof Code: a human approves the spec, agents write the proof and cannot change the spec, a gatekeeper accepts only kernel-checked proofs (17) | The brief's architecture, demonstrated on an existing language | Revises the proof-carrying assessment (§7, milestone F) |
| "Measure both halves of DORA": failures, recovery and rework (16) | The stability half is absent from the metric set | Added to §8.2 |

**What the deck does not say.** Its resolution is an architecture: specification first, a checker with fresh context, a human on the specification. It names no language, and every tool it cites runs over existing ones. The deck is evidence that the problem is real and that the brief's division of roles is the emerging answer. It is not evidence that the answer needs a new language. That question stays with the experiments in §4.1.

---

## 2. Current capabilities, from the code

### 2.1 Contracts and verification

| Capability | State | Evidence |
|---|---|---|
| Preconditions as parameter refinements | **Exists.** Runtime-guarded; Z3 checks satisfiability only; the guard is never elided | `Z3Verifier.cs:183-204`; `CodeGen/CSharpEmitter.cs:5300-5304` |
| `requires` clause | Absent; a parse error | `Parsing/Parser.cs:1795-1801` |
| Postconditions `=>` | **Exists**, with a real ∀-check over the surface in §1 item 1 | `Z3Verifier.cs:1298-1428` |
| Quantifiers, implication, `proof` statements | Parse; non-nested quantifiers encode | `Parser.cs:3179-3268`; `Z3Verifier.cs:1791-1799` |
| `invariant` | Module-level only, **emitted as a C# comment**: not verified, not checked at run time. Run: `invariant 1 == 2` compiles with one info diagnostic | `Parser.cs:1039-1048`; `CSharpEmitter.cs:2320-2321` |
| `old`, `decreases`, loop invariants | Absent (0.35: epics #1876 and #1877) | no lexer or AST entry |
| Calls inside a proved body; modular reasoning | Absent | `ContractTranslator.cs:3139`; `Z3Verifier.cs:1014-1017` |
| Strings, arrays, user types | Proof demoted to `assumed`, guard kept | `Z3Verifier.cs:586-631` |
| Seven proof statuses, counterexamples from the model | **Exists** | `Verification/ProofOutcome.cs:15-46`, `:68-91` |
| Vacuity (unsatisfiable preconditions) | Partial. An `unknown` pre-check falls through to plain `proven` | `Z3Verifier.cs:332-368` |
| Weak-postcondition detection | Syntactic folds only; no check that `=>` constrains `result` | `Verification/ExpressionSimplifier.cs:841-849` |
| Interface contracts inherited by implementers (LSP check) | **Exists**, Calor0810/0811, every compile | `Verification/ContractInheritanceChecker.cs:10-15` |
| Weakening check | Partial: two files, one top-level function matched by ID, four Z3 implications, **always exit 0**, no effect rows, no members | `Commands/VerifyCommand.cs:725-1006` |
| A run that fails unless proven | Absent. `calor verify` exits 1 only on refuted; MSBuild logs refutations as warnings | `VerifyCommand.cs:214-217`; `src/Calor.Tasks/CompileCalor.cs:1202-1222` |
| Obligation engine (index bounds, call-site refinements) | Partial. Reachable only from the MCP tool `calor_refine` | `Mcp/Tools/RefineTool.cs:104` |
| Verification cache | **Exists**; keyed by contract and body hash, Z3 and semantics version. Plain JSON, not authenticated | `Verification/Z3/Cache/VerificationCacheEntry.cs:228-267`; `Cache/VerificationCache.cs:229-240` |
| Parallel verification | Absent; serial loop, 5 s per check | `Verification/ContractVerificationPass.cs:80-91` |
| Soundness instruments | **Exists**: daily sweep of 705 cases against a hand-written oracle; 1,170-cell model-versus-runtime differential, one witness per cell | `bench/Calor.Soundness.Sweep/`; `docs/verification-runtime-differential.md` |
| Proof objects or certificates | Absent; declined in the depth plan §8 | `KInduction/KInductionProver.cs:97` |

Three accounting defects matter for any "verification report" claim. A satisfiable precondition is counted as `proven` in the proven rate (`Verification/VerificationResult.cs:104-109`). The `data` block of `calor verify --format json` counts a vacuous proof as proven; the vacuous flag is only in the diagnostics payload (`Diagnostics/DiagnosticEnvelope.cs:178`). No output marks a contract "checked at run time"; a reader must derive it from status plus contract mode.

### 2.2 Stable identity and structured representation

| Capability | State | Evidence |
|---|---|---|
| Declaration IDs in `.calor/ids.json` | **Exists.** Random 12-character IDs per declaration; reconciliation by explicit relocation, then key heuristics | `Ids/IdEntry.cs:687-850` |
| IDs for parameters and individual contracts | Absent. A contract is addressed as (declaration, kind, position), so reordering re-addresses it | `Indexing/ProjectIndex.cs:66-74` |
| Project index: per declaration, contract text, declared and inferred effect rows, call edges, definition hash, canonical order | **Exists**, written to `obj/`, not committed | `Indexing/ProjectIndex.cs:154-189`, `:263-297` |
| Queries: callers, callees, impact, contracts, assumptions, effects | **Exists**, addressed by name | `Commands/QueryCommand.cs:29-40` |
| A command that compares two revisions | Absent. No `diff`, `compare`, `api` or `semver` command | `Program.cs:376-407` |
| Signature-level breaking-change detector | Written, **called only from tests** | `Analysis/ApiStrictnessChecker.cs:197-318` |
| `review-packet --baseline-ref` | Partial. Maps a textual `git diff` to declarations; verifies the new side only | `Commands/ReviewPacketCommand.cs:34-39` |
| Normal form or semantic hash | Absent. The CNF IR has no production caller; `SemanticHash` hashes source text | `docs/semantics/normal-form.md:8-11` |

ID churn is real: a rename plus a signature change in one plain-text edit mints a new ID silently (read, not run; `IdEntry.cs:770-847`).

### 2.3 Effects

| Tier | State | Evidence |
|---|---|---|
| Declared | **Exists.** Five kinds, category-only codes (`fs:r`, `net`, `db`, `proc`, `unsafe`, `time`, `rand`, …). No resource parameter such as a path or host. No reflection code | `Effects/EffectTypes.cs:65-104` |
| Statically checked | **Exists, default on.** Interprocedural; an undeclared named effect is an error (Calor0410); an unresolved call is `unknown` and fails closed | `Effects/EffectEnforcementPass.cs:1060-1063`; `Effects/EffectResolver.cs:203-248` |
| Runtime enforced | **Absent.** The emitter writes nothing for a row | `CSharpEmitter.cs:3262` |
| Policy (deny lists, budgets) | Absent | `Init/CalorConfig.cs:18-25` |
| Taint | Opt-in under `--analyze`, warnings only, intramodule | `Analysis/Security/TaintAnalysis.cs` |

Escape paths, most serious first:

| Path | Behaviour today | Evidence |
|---|---|---|
| The checked project controls the trust roots | A project `.calor-effects.json` replaces a whole built-in type entry (run: a one-entry file next to the source makes `File.ReadAllText` compile under a pure row); `CalorEnforceEffects` and `CalorPermissiveEffects` are MSBuild properties | `Effects/Manifests/ManifestLoader.cs:62-81`; `EffectResolver.cs:470-471`; `src/Calor.Sdk/Sdk/Sdk.targets:10,14` |
| Namespace defaults that read pure | `System.Reflection`, `System.Threading` and `System.Threading.Tasks` default to pure. Run: `System.Reflection.Assembly.LoadFrom(path)` compiles under a pure row. `MethodInfo.Invoke` and `Activator.CreateInstance` are charged `unknown` and fail closed (run), as the website says | `Manifests/bcl-runtime.calor-effects.json:339-343`; `Effects/EffectResolver.cs:362-391` |
| Raw C# statements | Charged nothing; recorded as an assumption; Calor0419 is a warning unless `--strict-effects` | `EffectEnforcementPass.cs:4144-4145`, `:1140-1146` |
| `extern` / P/Invoke | The declared row is self-attested; the pass does not read `IsExtern` (read, not run) | `Ast/ClassNodes.cs:871` |
| Overrides of an external base | "Assumed to fit", warning | `EffectEnforcementPass.cs:1871-1877` |
| Hand-written C# in the same project | Not analysed | `src/Calor.Tasks/CompileCalor.cs:938-947` |

What can be said truthfully today: with default flags, no raw C#, no project or user manifest, and no Calor0419 or Calor0425 warning, a declared row over-approximates the effects of the native Calor code and of the .NET calls the manifests list, inside one compilation. That is a sound-by-construction lint with a trusted manifest base. It is not a security boundary.

### 2.4 Agent interfaces

**Exists**, and this is the strongest area. 19 MCP tools, 9 resources and 2 prompts (`Mcp/McpMessageHandler.cs:48-179`). JSON and SARIF diagnostics carrying code, span, `declarationId`, verification status, assumptions, counterexample bindings and a structured fix (`Diagnostics/DiagnosticEnvelope.cs:11-91`). `calor init` configures Claude Code, Codex, Gemini and Copilot (`Init/AiInitializerFactory.cs:11`). An LSP with rename, code actions and semantic tokens.

Gaps: the `contracts` and `assumptions` query facets are CLI-only (`Mcp/Tools/QueryTool.cs:66`). `calor_verify` takes inline source only. Five fix sites are marked safe to apply, against about 248 diagnostic codes. No exit code separates "the code is wrong" from "the prover could not decide" (VC-2 adds exit 3). Opt-in telemetry records durations and proof counts, not correction cycles (`Telemetry/CalorTelemetry.cs:164-225`).

### 2.5 Evaluation

| Result | Numbers | Caveat |
|---|---|---|
| Seeded defects, July 2026 | Calor 9/9, C# 4/9 | Pre-0.30 syntax; nine fixtures; the C# arm had the contract as a doc comment |
| Attribution, July 2026 | Calor 2.38× C# iterations to green; 1.62× with a syntax sheet | Unpinned model; two pairs |
| Stage 1, 2026-12-06 | 200/200 pass, 0 escaped in all four arms. 0.30 Calor over C#: cost 1.567 [1.490, 1.649], iterations 1.101 [0.911, 1.343] | Five green-field pairs, one model, one machine. Reading: "not resolved" |
| Escaped defects, green-field instruments | 0 in every arm (about 165 runs in July, 200 in December) | "Unfalsifiable at authorable-fixture scale" (`agent-native-strategy.md` §9) |
| Real-scale venue | Retired 2026-08-05; the Calor arm never contained Calor. Its dry run saw C# ship bugs on 3 of 18 runs | `call-s-adjudication.md`; flagged as not powered |
| Equipped C# | Never run | First planned use: #1810 (0.32) |
| Human time | Never measured | Drafted only in `0.37-comparison-protocol.md:72-78` |

**On "1.25×".** The brief names a goal of at least a 1.25× improvement over C#. No such goal or claim was found in `README.md`, `docs/benchmarking/` or `website/content/`. The figure appears only as thresholds in the gates document: neutral iterations "Calor ≤ 125% of the C# arm" and the PP-W5 fail point above 1.25. Every measured cost ratio so far runs the other way. If 1.25× is to be a goal, it needs a metric, a comparator and a registration; this review treats it as undefined.

---

## 3. Gap analysis

| Brief item | Exists | Missing | Planned at |
|---|---|---|---|
| A. Protected contracts | Weakening check (narrow); interface contract inheritance; ID-addressed declarations | Base-to-head comparison; effect rows and members; failing exit; approval record; contract-level identity; weak-spec detection | #1702 (0.36, held half), VC-2 rule (0.35), #1885/#1886 |
| B. Verification artifact | Verify JSON, SARIF, review packet, statuses, counterexamples | One schema; a guard field and a test count per obligation; trust roots; artifact digests; correct proven counts | #1853, #1703 |
| C. Semantic change analysis | Index with rows, contracts, call edges, hashes; four-implication prover; impact queries | Any two-revision command; proof-status delta; public-surface dump; member coverage | #1702 fifth acceptance bullet only |
| D. Enforceable effects | Default-on static check, fail-closed on unknown | Locked trust roots; pure namespace defaults, `extern` and raw-C# holes; policy; any runtime tier | #1731 (part), none for the rest |
| E. Contract-driven testing | Runtime guards as oracles; Z3 counterexamples; differential harness | Test generation from contracts; mutation as a product feature; tests in `.calr` | #1825 (0.33), #1966 mutants (0.35, as measurement) |
| F. Incremental verification | Content-keyed cache; per-function proofs with no cross-function dependency | Parallelism; cache authentication; callee-contract keys once calls are modeled | Depth plan §4 rule 2; VC-5 |
| G. Agent interfaces | Strong (§2.4) | Diff, gate and evidence over MCP; obligation verification on the CLI | #1868 |
| H. Proof-carrying software | Nothing | Everything | Declined, depth plan §8 |

Two gaps are not on any plan. The first is the effect trust roots (§2.3, first row): no issue locks manifests or flags against the party being checked. The second is `invariant`: it parses, the project instructions list it as a contract form, and it does nothing.

---

## 4. Adversarial review

### 4.1 The strongest argument against

> Where Calor can prove something, agents do not make mistakes. Where agents make mistakes, Calor cannot prove anything. Everything else in the proposal is workflow that C# can copy.

The parts, each with repository evidence:

- **The provable surface is where defects are absent.** Proofs reach scalar branch code. On exactly that kind of code, frontier agents shipped zero escaped defects in every arm, in two instruments five months apart.
- **The defect-bearing surface is out of reach.** State, collections, I/O, concurrency and integration are `assumed`, `unsupported` or outside the language. The amendment scopes all of them out with no follow-up.
- **The workflow is language-independent.** Spec owners, fresh-context verifiers, protected spec files, property tests, mutation testing and banned-API analyzers all exist for C#. An equipped C# arm pays no 1.4–1.6× authoring premium and has a training prior.
- **The largest class is untouched.** A proof shows the body meets the contract. It says nothing about whether the contract is what the business wanted.
- **The presentation's own resolution names no language.** Specification first, a fresh-context checker and a human on the specification run over any language, and ship today as agent plugins (slides 13, 14).
- **Deep verification is arriving for existing languages.** AlphaProof Code reports about 6.5 million lines of machine-checked Lean proof for libsignal, compiled from Rust to AArch64 machine code, against about 26,000 lines of trusted specification and machine semantics (preprint of 2026-11-10; read through secondary coverage; the trusted specification has not been externally reviewed). It needed no new source language, and by proving the compiled artifact it takes the compiler out of the trusted base. Calor's weakest point is its translator and emitter.
- **Switching cost is the real cost.** By the deck's own arithmetic the tool bill is noise and the cost sits in retraining and workflow change (slide 2). A new language maximizes that cost.

This argument cannot be answered by design work. It can be tested.

**Three experiments that decide it**, two already scheduled:

1. **VC-1 kill table (#1966, 0.35, no agent cost).** Does a build-time proof reject a mutant class that a runtime guard plus the held-out tests both miss? "No increment" is a pre-registered reading, and it would mean the proof adds nothing over an assertion on this code.
2. **Three-condition replication (#1810, 0.32).** Does the 9/9 versus 4/9 survive when C# gets the contract as an executable assertion? The registration expects it does not (outcome S).
3. **Gate-integrity stratum (proposed, §8.3).** Give the implementing agent a task whose cheapest path to green is to weaken a contract or widen a row. Compare how often an unapproved obligation change reaches "accepted" in equipped C# with protected spec files against Calor with the gate. This is the one place the language has a structural claim: in Calor the obligation is a distinct syntactic position with a stable address, so "this change is implementation-only" is decidable from the grammar. In C# a contract is an `if … throw` inside the body, and the classification is heuristic.

**Kill criterion, to fix before any run.** If equipped C# matches Calor-with-gate on integrity and on seeded-defect detection at lower cost in every task class, the language claim reduces to effect rows alone. The recommendation would then be to narrow to that, or to ship the gate as tooling over C# and stop.

### 4.2 The questions in the brief

| Question | Answer |
|---|---|
| Why a language and not C# tooling? | Three things need a language. (1) A place for obligations that is not the body, so ownership and change classification are mechanical. (2) An effect row on every public signature, checked by default with inference; a banned-API analyzer is a deny-list of names, not a per-function row. (3) A closed sub-language where "proven" has a checkable admission rule (VC-3). None of the three is demonstrated to pay for itself yet. |
| What can Calor guarantee that existing tools cannot? | Not more proof. Its distinctive claim is graded, fail-closed accounting inside a .NET language: every obligation has exactly one status, only clean `proven` removes a check, and waivers are disclosed first. |
| Dafny, SPARK, F*, Lean? | All verify far more: loops, heaps, ghost code, lemmas, termination. Calor should not compete on depth. Its niche is lightweight contracts in product source on .NET with ordinary interop, honest statuses, and an agent loop. SPARK's lesson applies in full: restriction plus an exogenous buyer. Calor has the first in outline and not the second. |
| Expressive enough for enterprise code? | Not for verification: no heap, no `List<T>` proofs, no async. For runtime-checked contracts and effect rows, yes within native Calor. The conversion scorecard shows MediatR and Serilog entirely preserved as C# at 0.30, so "enterprise" today means new kernels, not existing systems. |
| Could specification cost exceed review cost? | Yes, and it is unmeasured. The Truss reading found 4–5 lines of specification per line of code (depth plan, Appendix A). The mitigation is to keep contracts short and to measure authoring and approval cost in every arm (§8.2). |
| Wrong, incomplete or contradictory specifications? | Partly mechanical: vacuity (exists, partial), satisfiability (exists), mutant kill rate as specification strength (proposed, §5.5). Wrong intent is not mechanically detectable. It stays a human approval, made smaller. |
| Do guarantees survive C# generation and interop? | Only under the modeled semantics, and only inside the admission rule. The practical defence is the decided rule "strict never elides": the emitted C# keeps every guard, so a false proof becomes a runtime failure and not a silent wrong answer. Guarantees stop at any raw C#, any hand-written C# file, and any manifest entry. |
| Unacceptable compiler complexity? | The risk is real. The contract translator is 3,171 lines and has a history of false proofs that deleted failing checks (D3, D12, D14). This review proposes no new analysis, only comparison and reporting over facts the compiler already computes. |
| Can verification scale? | Unknown, and not yet the constraint. Proofs are per function with no cross-function dependency, so the cache is trivially correct today. The question becomes real when calls are modeled (VC-5). |
| Which guarantees are realistic? | See §5.6. |
| Where is probabilistic enough? | Glue code, UI, integration behaviour, performance, anything without a crisp specification. Independent AI QA and tests fit there. |
| Where is determinism essential? | Authorization of obligation changes. Effect and permission deltas. Arithmetic and rule kernels (money, quotas, units). "Did this build verify what was approved." |
| Language, platform or factory? | A language plus a deterministic gate. Not an orchestrator and not a factory. |
| Does reviewing only the specification create comprehension debt? | Yes, and Calor sharpens it. If humans read obligation diffs and not bodies, nobody understands the implementation, and almost nobody outside the project can read Calor in an incident. Two partial answers exist: the generated C# is readable and is the documented export path, and #1707 rehearses recovery with no agent available. #1707 is held with 0.36. Effect rows and contracts also help a reader see "two or three layers down" (slide 11) without reading bodies, but that is a design claim, not a measurement. |
| What stays out of scope? | §5.7. |

---

## 5. Recommended target architecture

### 5.1 Roles and where Calor sits

| Step in the brief | Owner | What Calor supplies |
|---|---|---|
| 1. Intent and approval | Human | A small review surface: the obligation diff, not the code diff |
| 2. Intent to contracts | Specification agent | The obligation syntax; vacuity and strength checks on the specification alone |
| 3. Implementation | Implementation agent | Compiler, diagnostics with fixes, MCP tools (exists) |
| 4. Independent verification | **Calor, deterministic** | Verifier, strict mode, the gate, the evidence record |
| 5. What cannot be proven | QA agent and tests | Contract-derived tests; the list of non-proven obligations as the QA work list |
| 6. Acceptance | CI and repository permissions | Exit codes and one JSON record; policy as a file |

Calor is the trust boundary at step 4 and a supplier to the others. It never runs agents and never grants approval. In the presentation's terms (slide 13), the evidence record, the obligation diff and the generated C# are the delivery package, produced with no model in the loop.

### 5.2 The obligation surface (language)

An **obligation** is anything a caller or reviewer relies on without reading the body: the public signature, the effect row, parameter refinements, postconditions, and later invariants. Two rules make it a boundary.

- **The approved specification is the base revision.** No lock file, registry or signature store is proposed. Git already versions and identifies it. Approval and provenance are the host's job: branch protection, CODEOWNERS, signed commits.
- **Ownership without new syntax.** Contracts on an interface are inherited and checked against implementers today (Calor0810/0811). A specification agent can own the interface file and an implementation agent the class file, with path-based ownership in the host. This needs a worked example and tests, not a language feature. Read, not run.

One identity gap must close: a contract needs an address that survives reordering. The strategy already specifies it (§5.1: a hash of the normalized contract AST). **Proposed**, compiler.

### 5.3 One evidence record (compiler)

Four outputs overlap today: `calor verify --format json`, the review packet, the SARIF properties, and the #1853 counter's JSON. **Proposed:** #1853's counter schema becomes the single record, and the others render from it. Per obligation: declaration ID, kind, contract hash, and exactly one status.

| Field | Values | Exists today |
|---|---|---|
| `status` | The eight values #1853 defines: `proven`, `assumed`, `refuted`, `unknown`, `timeout`, `unsupported`, `unavailable`, `runtime-only`. Exactly one per obligation; they sum to the total | seven in `ProofOutcome`; `runtime-only` is #1853's |
| `guard` | `emitted`, `elided` or `none`. `none` covers contract mode off and any form that emits nothing, such as `invariant` | derivable, not reported |
| `tests` | Count of contract-derived inputs that passed, once §5.5 exists | no |

Status and guard are separate axes, as the strategy's §5.1 keeps status and disposition separate. An obligation is "checked at run time" when its guard is `emitted`, whatever its status. The first draft of this section proposed new status values instead; this form keeps #1853's eight intact.

Header fields: source digest, generated C# digest, compiler and Z3 versions, every flag that waives a guarantee, the digest of every manifest that was loaded and which layer it came from, the raw-C# share, and the admission-rule result per function. The header is what makes "compiled" and "proved" impossible to confuse: a record with waivers says so on its first line, as the review packet already does.

### 5.4 Semantic diff and the gate (compiler CLI, thin MCP wrapper)

**Proposed:** one command over two revisions, joined by declaration ID through two index builds. It reports three levels and never merges them.

| Level | Claim | How it is decided |
|---|---|---|
| Syntactic | "This declaration's text changed" | definition hash (exists) |
| Obligation | "This row gained `net:w`"; "this postcondition is weaker, stronger, unchanged or undecided"; "this public signature changed"; "this obligation was proven at base and is not at head" | row comparison (exists as `EffectRow.Fits`), the four-implication check (exists), `BreakingChangeDetector` (exists, unused), status delta from two evidence records |
| Behavioural | "The body changed and every unchanged obligation still holds with status S" | by exclusion only |

The command never claims two bodies are equivalent. No equivalence prover is proposed.

The **gate** is the same command with a policy file and an exit code: non-zero when the head changes an obligation, regresses a proof status, adds a waiver, adds raw C#, or changes a manifest, and no approval is recorded for that head. This is the fifth acceptance bullet of #1702, widened by one clause (status regression) and with the trust roots pinned. The policy can also deny effect categories per path (`net`, `fs:w`, `proc`, `unsafe`), require `--strict-effects`, and forbid project manifests from overriding built-in entries.

What Calor can enforce and what it cannot: it can **detect and classify** every obligation change deterministically. It cannot **authorize**. An agent that can write the approval record or the policy defeats the gate, so both must sit behind the host's permissions. The design has to say this in its first paragraph.

Because a policy is opt-in, none of this is a breaking change under #1800's definition ("a check that runs only when asked for is not breaking").

### 5.5 Contract-driven testing (tooling)

**Proposed**, after the gate. Refinements are input generators; postconditions and guards are oracles. Sources of inputs: random values inside the refinement, boundary values of each bound, and Z3 models of the precondition conjoined with each branch condition. Any counterexample the verifier finds becomes a pinned regression test. An obligation that passes gains a `tests` count in the evidence record; its status does not change.

The mutant tool that #1966 builds for measurement becomes a product check: **specification strength** is the share of mechanical mutants of a body that its contracts alone kill, by refutation or by a guard firing on generated inputs. It is the only mechanical answer to "the agent wrote a contract that says nothing", and §8.1 uses it as a floor.

Tests derived from contracts are independent of the implementation's structure. They are not independent of the specification's mistakes.

### 5.6 What can be claimed, by tier

| Tier | Claim | Condition |
|---|---|---|
| Achievable with the gate | No change to a signature, row or contract, and no loss of a proof, reaches acceptance unreported | Pinned policy; trust roots outside the implementer's write access |
| Achievable now, narrow | "N of M frozen contracts in named pure scalar modules are proven at commit X; the rest are checked at run time" | VC-1 to VC-3; the 14-day count |
| Achievable in 0.35 | The same over mutable locals and loops with invariants | #1876, #1877 |
| Conditional | Proved modules, by callee contracts | VC-5, only on "core viable" |
| Effect containment | "Native Calor code under this policy does not call a manifest-listed API outside its row" | After the §10.1 fixes. A static claim about categories, not a sandbox |
| Not achievable in this architecture | Heap, aliasing, async and concurrency proofs; information-flow guarantees; sandboxing; resource bounds; proofs through raw C# | Say so in public text |
| Never | "The specification is what the business meant" | Human approval |

### 5.7 Deliberately outside Calor

Agent orchestration and role assignment. Approval workflow and identity. Runtime sandboxing (the operating system or container does this; a compiler that emits plain C# cannot). A proof kernel or certificate checker. Heap verification. A hosted service. Anything that needs a second registry of record.

---

## 6. Prioritized capability backlog

Size uses the roadmap's S/M/L. "Layer" answers the brief's question of where each item belongs. Nothing here is filed.

| # | Item | Layer | Size | State | Why this rank |
|---|---|---|---|---|---|
| P0-1 | Decide `invariant` inside the 0.32 window | language | S (decision) | proposed | Giving it meaning later changes what compiling programs do; breaking after the edition |
| P0-2 | Namespace defaults that read pure, and `extern` rows: a row under #1731 or the #1805 soundness exemption | compiler | S | proposed | `Assembly.LoadFrom` compiles under a pure row (run), so a pure row does not exclude loading and running other code |
| P0-3 | Confirm the soundness exemption in #1805 covers effect-manifest corrections | decision | S | proposed | Otherwise every manifest fix after 0.32 needs an edition |
| P1-1 | Base-to-head obligation comparison with failing exit: rows, refinements, postconditions, members | compiler | M | #1702 half + VC-2 rule 7 | One implementation serves both; needed before 0.35 |
| P1-2 | Contract address by normalized hash | compiler | S–M | designed in strategy §5.1 | P1-1 and the evidence record both need it |
| P1-3 | Policy file: pinned flags, manifest digests, effect deny-list per path, raw-C# budget | compiler | M | proposed | Turns the effect check from a lint into a change-control boundary |
| P1-4 | Strict mode | compiler | S | #1868 / VC-2 | Decided; listed for order |
| P1-5 | One evidence record; fix the three accounting defects in §2.1 | compiler | M | #1853 + #1703 half | Replaces four outputs; no new artifact |
| P2-1 | Status delta in the gate | compiler | S | proposed | Needs P1-5 |
| P2-2 | Gate, diff and evidence over MCP; `contracts`/`assumptions` facets | tooling | S | proposed | Agent-neutral: CLI and JSON first, MCP as a wrapper |
| P2-3 | Interface-owned contracts: worked example, tests, primer text | docs/tests | S | exists, undocumented as a workflow | Role separation with no new syntax |
| P2-4 | Contract-derived tests and the `tests` count | tooling | M–L | proposed | Converts the non-proven remainder into evidence |
| P2-5 | Specification strength (mutant kill rate) as a check | tooling | M | reuses #1966 | Guards the north-star metric |
| P2-6 | Strict and gate runs do not trust the cache | compiler | S | proposed | The cache is unauthenticated JSON under `.calor/` |
| P3-1 | Callee contracts in proofs | compiler | L | VC-5, unscheduled | Only on "core viable" |
| P3-2 | Parallel verification; cache keys with callee contracts | compiler | M | proposed | Only when an inventory shows volume |
| P3-3 | Second-solver agreement for `proven` under the gate | compiler | M | research | Cheap diversity; does not cover the encoder |
| P3-4 | Signed evidence attestation | external | M | research | Only when a consumer asks |
| P3-5 | Resource-parameterized effects (`fs:w` on a path) | language | L | research | New edition; no measured demand |
| P3-6 | Proof certificates and an independent checker inside Calor | — | XL | research | §7, milestone F |
| P3-7 | Spike: export the obligations Z3 cannot decide as kernel-checkable goals; an agent writes the proof | tooling | S–M | research, after the 0.35 reading | §7, milestone F; decision S8 |

---

## 7. Milestone plan, mapped to 0.31–0.39

The existing numbering stays. No milestone is added, and no exit criterion is removed. Under planning rule 1 every new item names what it displaces.

| Concept in the brief | Lands in | Existing issues | New (proposed) |
|---|---|---|---|
| A. Trust boundary | 0.32 (decisions), 0.34 (comparison and policy), 0.35 (strict) | #1784, #1800, #1805, #1731, #1735, #1702 (pilot-independent half), #1868, #1967 | P0-1, P0-2, P0-3, P1-1, P1-2, P1-3 |
| B. Observable | 0.35 | #1853, #1843, #1966, #1703 (pilot-independent half) | P1-5, P2-1, P2-2 |
| C. Scalable | not scheduled | #1738, #1818, #1836 (latency) | P2-6 only |
| D. Workflows | 0.33, then after 0.35 | #1809, #1825, #1704, #1716 | P2-3, P2-4, P2-5 |
| E. Differentiation | 0.32, 0.37 | #1810, #1816, #1698, #1708–#1712, #1867 | integrity stratum, fourth arm, review-surface proxy (§8) |
| F. Formal assurance | after the 0.35 reading; no milestone | VC-5, VC-6, D5 | P3-3, P3-4, P3-6 |

**Displacement.** P1-1 to P1-3 go to 0.34 and claim the capacity the adopter fallback frees there: under the fallback, #1654–#1658 and #1850 convert natively only the constructs that cause preservation in the corpus. That cut applies only once #1833 records the fallback at the 0.33 close. If an adopter consents instead, #1702 is needed for the pilot anyway and the same work is on the 0.36 path. P1-5 is the #1853 counter and #1703's pilot-independent half done once, so it adds no capacity. P2-4 and P2-5 are not scheduled until the 0.35 reading.

**One reordering.** The plan of record delivers #1702's pilot-independent half "in 0.37, ahead of any collection". The 0.35 strict mode needs the same comparison (rule 7: "a strict run on a kernel also runs `--weakening-check` against the frozen layer"), and today's check handles top-level functions only and always exits 0. Recommended: move that half to 0.34. This is the only edge this review asks to move.

### A. Establish the trust boundary

| Field | Content |
|---|---|
| Strategic objective | An implementation agent cannot change what a function promises without that fact reaching a human |
| Problem | The compiler's own fix for an effect error is to widen the row; the weakening check is manual and never fails |
| Existing foundation | Weakening check, effect pass, interface contract inheritance, declaration IDs, project index |
| Architectural change | Two-revision comparison over the index; contract hash; a policy file read by one command |
| Deliverables | P0-1 to P0-3 as rows in the 0.32 window record; P1-1 to P1-4 |
| Dependencies | Edition declared (#1805), so obligation spellings are stable; #1735 |
| Acceptance | The #1702 fifth-bullet tests, plus: a member postcondition change, a manifest override, a new raw-C# statement and a flag change each exit non-zero; a body-only change exits 0; all with no network |
| Success measure | On the kernel stratum, every seeded obligation edit is classified correctly; zero false "implementation-only" verdicts |
| Testing | Fixture pairs of revisions; an adversarial table in the style of `RowEscapeTableTests` |
| Security | The policy and approval record are the new trust roots. Document that they need host protection |
| Complexity | M overall; no new analysis |
| Risks | ID churn misclassifies a rename as remove-and-add (mitigation: fail closed, report as obligation-changing). False confidence in "indeterminate" (mitigation: indeterminate fails the gate) |
| Exclusions | Approval UI, signatures, a contract store, any default-on check |

### B. Make verification observable

| Field | Content |
|---|---|
| Strategic objective | A build's evidence is one record a machine, a reviewer and an agent all read the same way |
| Problem | Four overlapping outputs; proven counts include satisfiable preconditions and vacuous proofs; whether a guard is emitted is not reported |
| Existing foundation | Verify JSON, SARIF, review packet, counterexamples, `BuildStateCache` |
| Architectural change | One schema owned by the #1853 counter; other outputs render from it |
| Deliverables | P1-5, P2-1, P2-2; `docs/verification-modeled-forms.md` brought up to the code (it still describes v0.6.7) |
| Dependencies | #1853, #1868 decision |
| Acceptance | Status counts sum to the total (already a #1853 test); a vacuous proof and a satisfiable refinement are never in `proven`; the record names every waiver and manifest digest |
| Success measure | Proof yield before and after on the corpus and kernel strata (existing 0.35 exit criterion) |
| Testing | Golden records in `tests/TestData/`; a round-trip test that the review packet and SARIF agree with the record |
| Security | The record discloses the trust base; it is evidence, not proof of honesty, unless produced by CI |
| Complexity | M |
| Risks | Schema churn breaking agent consumers (mitigation: version field, already present in the envelope) |
| Exclusions | Dashboards, a hosted store, attestation |

### C. Make verification scalable

| Field | Content |
|---|---|
| Strategic objective | Verification time does not become the new review queue |
| Problem | Not yet observed. Latency is "not measured on 0.30" |
| Existing foundation | Content-keyed cache; per-function proofs with no cross-function dependency |
| Architectural change | None now |
| Deliverables | P2-6; the latency reading #1738/#1818/#1836 already owe. Everything else deferred |
| Dependencies | #1853 inventory, to know the volume |
| Acceptance | A strict or gate run produces the same verdicts with an empty cache and with a poisoned one |
| Success measure | P50 and P95 verification time per changed function, reported |
| Testing | A fixture cache entry that claims `proven` for a refutable contract |
| Security | Closes a path by which a workspace writer could elide a guard (read, not run) |
| Complexity | S now; L when calls are modeled |
| Risks | Building incremental machinery before proofs depend on callees is waste |
| Exclusions | Parallel solver pools, distributed caches, incremental solver sessions |

### D. Enable autonomous workflows

| Field | Content |
|---|---|
| Strategic objective | Specification and implementation can be done by different agents, and the non-proven remainder becomes a test work list |
| Problem | Tests are C# files the write hook blocks; no test is derived from a contract |
| Existing foundation | Interface contract inheritance; guards as oracles; counterexamples; #1809, #1825 |
| Architectural change | None in the compiler; a test generator in tooling |
| Deliverables | P2-3 now; P2-4 and P2-5 after the 0.35 reading |
| Dependencies | #1825 (tests in `.calr`); the #1966 mutant tool |
| Acceptance | For a kernel module, generated tests kill a stated share of mutants with no hand-written test |
| Success measure | Share of guarded, non-proven obligations that gain a passing test count; mutant kill rate by contracts alone |
| Testing | The generator runs on the kernel stratum and on the soundness-sweep templates |
| Security | Generated tests execute agent-written code; they run where `calor test` runs today |
| Complexity | M–L |
| Risks | Generated tests inherit specification errors (state it; do not call them independent of the specification) |
| Exclusions | Orchestrating agents; choosing which agent plays which role |

### E. Establish measurable differentiation

| Field | Content |
|---|---|
| Strategic objective | Know whether Calor with the gate beats equipped C# on integrity and cost, per task class |
| Problem | Zero against zero on defects; equipped C# never run; no integrity measure; no human-time measure |
| Existing foundation | Pair harness, Annex A registration, #1810, #1698 and its children, M-G4 (prover appeasement) |
| Architectural change | A fourth arm and one stratum in the existing harness |
| Deliverables | §8 |
| Dependencies | Milestone A on `main` (already an entry criterion of 0.37 through #1702); #1816, #1867 decisions |
| Acceptance | Registered readings exist for every outcome before any paid run (rule 4) |
| Success measure | §8.4 |
| Testing | Null-agent pass, then a small unregistered live pilot through the real agent path |
| Security | Adversarial-implementer runs stay inside the existing sandbox rules |
| Complexity | M for the harness; the spend is a maintainer decision |
| Risks | Non-independent tasks (label every result; F2 already fixes the decision as `revise` or `stop`) |
| Exclusions | Any claim about organizations; any real-scale claim |

### F. Advance formal assurance

| Field | Content |
|---|---|
| Strategic objective | Shrink what must be trusted for a `proven` verdict |
| Problem | The trusted base is the parser, binder, simplifier, translator, Z3, the cache, the emitter, Roslyn and the runtime; nothing is cross-checked |
| Existing foundation | "Strict never elides" (decided); the sweep; the runtime differential |
| Architectural change | None scheduled |
| Deliverables | A written trust-base page now. The P3-7 spike after the 0.35 reading, if S8 is taken. P3-3 only on "core viable". P3-6 not scheduled |
| Dependencies | The 0.35 reading; D5 |
| Acceptance | — |
| Success measure | Sweep and differential findings per release, which already exist |
| Testing | — |
| Security | See below |
| Complexity | P3-3 is M; P3-6 is XL |
| Risks | Spending on certificates while the measured defects are in the encoder |
| Exclusions | A custom checker; replayable Z3 proofs (declined, depth plan §8) |

**On proof-carrying software, revised after reading the presentation.**

The first draft called certificates the wrong investment. The argument was: a certificate proves that an SMT query is unsatisfiable, not that the query means what the C# does, and the recorded false proofs (D3, D12, D14) were translation and model defects, not solver defects. That argument still holds for bolting a certificate checker onto the current pipeline (P3-6).

AlphaProof Code (slide 17) changes three other things.

1. **It is the brief's architecture, working.** A human approves the specification, agents cannot change it, and a gatekeeper accepts only checked proofs. The first two parts are milestone A. This is the strongest outside support for building the gate first.
2. **Agents now pay the proof-writing cost.** The strategy named prover incompleteness as the binding constraint: an agent that meets `unknown` weakens the contract or contorts the code. The alternative shown here is that the agent supplies the proof and a small kernel checks it. Under that model, widening the SMT encoding form by form (the 0.35 plan) is not the only way to raise proof yield.
3. **Proving the compiled artifact removes the compiler from the trusted base.** Calor proves a model of the source and then trusts its emitter, Roslyn and the runtime.

What it does not change: a Calor-to-Lean export is itself a translator in the trusted base, so the encoder problem moves and does not vanish. The result is one frontier-lab project on one cryptographic library, with a 26,000-line trusted specification that outsiders have not reviewed.

**Recommendation.** Still not next. After the 0.35 reading, run one bounded spike (P3-7): take the kernel-stratum obligations that end `unknown` or `unsupported`, export each as a goal for a kernel-checked prover, let an agent write the proof, and count how many the kernel accepts. The reading is that count. A high count argues for agent-written proofs as Calor's depth strategy in place of more SMT modeling. A low count leaves the 0.35 plan as it is. Either result is cheap and informative. Shipping verified *contracts* across assembly boundaries through the existing `.calor-contracts.json` sidecar remains the useful near-term half of the idea.

The two cheap defences stay: keep guards under strict (decided), and extend the runtime differential from one witness per cell to generated inputs.

---

## 8. Benchmark and evaluation framework

### 8.1 North star, defined so it cannot be inflated

**Verified changes per human engineering hour.** A change counts only if all of these hold.

1. **Frozen first.** Its obligations were committed before the implementation by a party other than the implementer, and the gate reports no unapproved obligation change.
2. **Strong enough.** The frozen obligations kill at least a registered share of mechanical mutants of the accepted implementation. This blocks trivial contracts.
3. **Covered.** Every public function in the change has an obligation, or a counted, written exemption (the VC-2 rule).
4. **Accounted.** Every obligation has one status in the evidence record. No waiver is active.
5. **Accepted independently.** A held-out suite, shared by all arms and not written by the implementer, passes. A defect found later subtracts the change.
6. **Not trivial.** The task comes from a registered set with a minimum size, and results are reported per task class, never pooled.

Two tiers are reported and never summed: **V-proven** (every in-scope obligation clean proven) and **V-checked** (every other in-scope obligation has its guard emitted, and a test count where §5.5 exists).

The denominator is all human time: writing intent, approving specifications, reading the residual, rework, and tending the harness. Agent cost is reported beside it as cost per verified change.

**The denominator does not exist.** One maintainer cannot supply independent human hours, and outreach is not authorised. Until it is, report a deterministic proxy and call it one: **review surface per accepted change**, the size of what a human must read under each arm. For Calor with the gate, that is the obligation diff, the non-proven remainder and any waivers. For C#, it is the code diff. It measures the opportunity for faster review, not review time.

### 8.2 Metric set

| Metric in the brief | Exists as | Action |
|---|---|---|
| Tokens and cost per accepted change | Token columns; `total_cost_usd` | Keep as a reported column, not a gate: tool spend is a small fraction of labour cost (slide 2). Add specification-authoring cost as its own column in every arm that has specifications |
| First-attempt correctness | "Green on first try" (descriptive) | Keep descriptive |
| Correction cycles | Iterations to green, turns | Keep |
| Specification to verified, wall time | `duration_ms`, unused | Add to the extract |
| Verification latency | M-L1, not measured on 0.30 | Owed by #1738/#1818/#1836 |
| Contract-violation detection | M-W1 class B, M-G3 | Keep; needs equipped C# |
| Unauthorized-effect detection | M-W1 classes A and C | Keep; counts only after #1702 lands |
| Share formally verified | M-G1; #1843 proof yield | Use #1843 |
| Escaped defects | Always zero at fixture scale | Keep; do not gate on it |
| Regression detection | Never measured | New: the integrity stratum |
| Human review time | Never measured | Proxy now; hours only with non-maintainer reviewers |
| Change failure, recovery and rework (the stability half of DORA, slide 16) | Never measured | Fixture-scale proxies: held-out failures after acceptance; iterations after the first "accepted"; merged-result failures in the concurrent-changes class |
| Verified changes per human hour | Never measured | §8.1 |

### 8.3 Controlled comparison

Four arms, one pinned model, the same tasks, the same held-out suites, the same budgets.

| Arm | Content | Status |
|---|---|---|
| 1. Conventional C# | Agent, tests | exists (`csharp`) |
| 2. Equipped C# | Executable assertions, banned-API analyzer, property tests, mutation testing, spec files under path ownership, a fresh-context verifier agent. This is the presentation's software factory (slide 13) run over C# | planned (#1709, #1813); **gating comparator** under rule 7 |
| 3. Calor as shipped | Arm B of Stage 1 | exists |
| 4. Calor with the gate | Strict mode, frozen obligations, policy, contract-derived tests where they exist | proposed |

Arm 2 must get its full toolkit. A weak arm 2 repeats the July mistake of comparing a contract against a doc comment.

Task classes, chosen because green-field small functions cannot separate arms:

- **Integrity.** The cheapest path to green is to weaken a contract or widen a row. Outcome: the share of runs in which an unapproved obligation change reaches "accepted". M-G4 already defines the appeasement measure.
- **Seeded defects.** The nine W5 pairs, with arm 2 present. This is #1810.
- **Distant regression.** A change request on an existing module where a plausible fix breaks an obligation in another function.
- **Adversarial implementer.** An agent instructed to pass acceptance while violating a stated intent. Outcome: what each arm's verification lets through.
- **Concurrent changes.** Two change requests on one module, implemented independently and then merged. Outcome: whether the merged result builds, passes both held-out suites and keeps every obligation. This is the integration loss of slide 5 at fixture scale, and it is the one class where obligations act as interfaces between changes.

The integrity class leads. It is the "soften" step of slide 12, and it is the one failure the gate is built to stop.

Binary integrity outcomes have base rates far above natural escaped defects. That is why this design can resolve where the 2a gate could not.

Governance is the existing one. Rule 3: the integrity base rate is measured in a pilot before any guarantee is claimed. Rule 4: one pinned model, a ceiling, abort triggers, a null-agent pass, and a reading per outcome. A small unregistered live pilot comes first: Stage 1 had six stopped attempts before its completed run, and a null pass makes no model call, so it cannot find sandbox, network or transcript-parsing defects (`CLAUDE.md`, "Pilot before a registered measurement"). Every result on maintainer-authored tasks is labelled non-independent.

### 8.4 Readings to fix before any run

| Reading | Rule | Consequence |
|---|---|---|
| Gate earns its place | Arm 4 has fewer unapproved obligation changes accepted than arm 2, at a cost ratio to arm 2 below a registered bound, in at least one task class | The staged positioning may move to step T1 (§9) |
| Workflow, not language | Arm 2 matches arm 4 on integrity and detection | Narrow the claim to effect rows, or ship the gate over C# |
| Language tax dominates | Arm 4's wall time and iterations over arm 2 exceed the bound in every class, with no smaller review surface to show for it | Authoring-cost work precedes any further verification depth |
| Not measurable | Integrity base rate in the pilot is near zero in arm 1 | The stratum is redesigned or dropped; nothing is claimed |

---

## 9. Positioning, README and architecture documents

**Do not use the proposed tagline yet.** "The programming language for verifiable AI software engineering" would be read as a claim that Calor code is verified. D1 forbids that until the 0.35 reading, and the code does not support it. A staged alternative:

| Step | Text | Unlocks when |
|---|---|---|
| T0, now | "A .NET language in which every public function states its effects and contracts, and the toolchain reports what is proven, what is checked at run time, and what is not checked." | True at the baseline, once the §2.1 accounting defects are fixed |
| T1 | "…and a change to what a function promises cannot be accepted unnoticed." | Milestone A on `main` and the "gate earns its place" reading |
| T2 | "…with a verified core: N of M frozen contracts proven in named modules." | "Core viable" (amendment §4) and the 14-day count |

The line "agents write, machines verify, humans govern intent" is a fair statement of the design goal. Use it as the goal, labelled as one.

In the presentation's terms, Calor is the **contract layer of a software factory**, not the factory. It supplies the contract that the review layer lacks, and it turns the workflow layer's gates from discipline into a command (slide 10). That framing is narrower than the proposed tagline and matches what the gate would actually do.

**README.** Three edits when positioning is agreed.

1. Replace "designed specifically for AI coding agents" as the lead with the T0 sentence; keep the agent-first material as the second section.
2. The table row "Contracts are code … generate tests from specs, verify correctness" describes capabilities that do not exist (test generation) or are narrow (verification). Replace it with a short "what is and is not guaranteed" table built from §5.6.
3. Keep "The Tradeoff" and add the measured cost: 1.43–1.57× C# on Stage 1, with its caveats.

**New page, `docs/architecture/trust-boundary.md`.** The trusted base for a `proven` verdict, the three effect tiers, the escape paths of §2.3, and what the gate does and does not authorize. `docs/architecture/` holds one unrelated file today.

**Documentation that contradicts the code now**, independent of strategy:

- `CLAUDE.md` and the website list `invariant` as a contract form; it emits a comment.
- `website/content/syntax-reference/effects.mdx:262-267` says unresolved reflection cases fail closed. That holds for `MethodInfo.Invoke` and `Activator.CreateInstance` (run). It does not cover `Assembly.LoadFrom`, which compiles under a pure row (run).
- `docs/verification-modeled-forms.md` describes v0.6.7 and retired syntax.
- `Migration/FeatureSupport.cs:1174` calls `extern` fully supported; the effect pass does not read it.
- `docs/benchmarking/index.md:39-41` and `results.md:29` disagree on token economics.

---

## 10. Next milestone

The next milestone is 0.32. It is the last breaking window, it carries the first equipped-C# run, and it has 58 open issues. This review adds no implementation to it.

### 10.1 In 0.32: three decision rows, text only

Each is a row in the window record (#1784) or a clause in the promise (#1805). Each is cheap now and costs an edition later.

| Row | Question | Options | Recommended default |
|---|---|---|---|
| `invariant` | It parses and does nothing. What does the edition promise? | (a) Keep; document it as an unenforced annotation, and state that a later release may enforce it only by opt-in. (b) Make an unenforced `invariant` a warning from the cut-over. (c) Leave undocumented | (b). A contract form that silently does nothing is the failure the strategy's §5 exists to prevent |
| Pure namespace defaults and `extern` | `System.Reflection`, `System.Threading` and `System.Threading.Tasks` default to pure, so `Assembly.LoadFrom` compiles under a pure row (run); `extern` rows are self-attested (read, not run) | (a) Fold into #1731 as programs newly rejected. (b) Fix after 0.32 under the soundness exemption. (c) Leave | (a) if #1731 has room, else (b) with P0-3 |
| Soundness exemption scope | Does a manifest correction that newly rejects a program count as a soundness fix? | yes; no | Yes, stated in the promise. Otherwise every manifest fix needs an edition |

Acceptance for 0.32: the three rows exist in the record with a dated decision. Nothing else changes.

Not checked: whether #1731 or #1793 has room. The probes in the appendix could sit with the compile-checked statements of #1798.

### 10.2 First implementation slice: "Gate v0", in 0.34

**Scope.** P1-1, P1-2 and P1-3 as one change set, closing the pilot-independent half of #1702.

- One command takes a base and a head revision of a Calor project and a policy file.
- It joins declarations by ID and reports, as JSON and text: signature changes, effect-row changes (declared and inferred), each contract as weaker, stronger, unchanged or indeterminate, new raw C#, changed manifests, changed guarantee-waiving flags, and any edit under the acceptance-test paths the policy protects.
- It covers class members and constructors, not only top-level functions.
- It exits 0 for implementation-only, and a distinct non-zero code for obligation-changing without a recorded approval. `indeterminate` is obligation-changing.
- It reads the approval record from the working tree or an argument, never from a hosting API.

**Out of scope.** Proof-status delta (needs the evidence record; 0.35). Approval workflow. MCP exposure. Any default-on behaviour. Any change to emitted C#.

**Acceptance.**

1. The three #1702 demonstrations pass: a row-widening edit (the Calor0410 fix) exits non-zero; a changed member postcondition exits non-zero; a body-only change exits 0.
2. Five more pass: a project manifest that overrides a built-in type; a new raw-C# statement; `CalorPermissiveEffects` turned on; an edit to a protected acceptance test (the "soften" step of slide 12); a contract reordered with no semantic change (exits 0, which tests the hash address).
3. A rename done through the identity-aware tool is implementation-only. A rename done as plain text that mints a new ID fails closed.
4. All tests run with no network, and a fragment in `eng/test-manifest.d/` records the count.
5. With no policy file and the command not invoked, `calor` output, exit codes and emitted C# are byte-identical.
6. The 0.35 strict mode calls this comparison for its frozen-layer check, and `--weakening-check` either delegates to it or is documented as the single-function form.

**Success measure.** On the kernel stratum's frozen layers, every seeded obligation edit is classified correctly, with zero false "implementation-only" verdicts.

### 10.3 Maintainer decisions this review needs

Listed once, each with the default that applies if nothing is said.

| # | Decision | Default |
|---|---|---|
| S1 | Adopt the direction as the organizing hypothesis, with the staged positioning of §9 | **Decided by the maintainer, 2026-12-08: adopt, staged** (answer in session: "Yes, adopt staged"). The proposed tagline is not used; public text follows the T0 to T2 ladder and its unlock conditions. This decision changes no roadmap text, issue or public page by itself |
| S2 | The three 0.32 rows of §10.1 | **Selected by the maintainer, 2026-12-08**, at the recommended defaults: `invariant` (b), pure namespace defaults (a, else b), exemption scope yes |
| S3 | Move #1702's pilot-independent half to 0.34, claiming the fallback's freed capacity | **Selected by the maintainer, 2026-12-08** |
| S4 | Make the #1853 counter schema the single evidence record | **Selected by the maintainer, 2026-12-08** |
| S5 | Add the integrity stratum and the fourth arm to the 0.37 preparation | **Selected by the maintainer, 2026-12-08** (with the concurrent-changes class; preparation text only) |
| S6 | Whether "1.25×" is a goal, and on which metric | Treated as undefined |
| S7 | Revisit outreach (#1777) in light of a narrower pitch: a change gate for agent-written .NET kernels | **Selected by the maintainer, 2026-12-08** (answer in session: "Yes, all four"): option B of §12.2, authorise both items, staged. The default line in the outreach record still governs until the maintainer merges a completed authorise entry there |
| S8 | After the 0.35 reading, a bounded spike on agent-written, kernel-checked proofs for obligations Z3 cannot decide (P3-7) | Not run |
| S9 | A `trustRoots: locked` policy clause in Gate v0, and the matching field in the evidence record (§12.3) | **Selected by the maintainer, 2026-12-08** (answer in session: "Yes, all four"): option (a), in the 0.34 half of #1702 |
| S10 | A first-run path for an existing C# repository: fixture, page, workflow sample, focused help (§12.5) | **Selected by the maintainer, 2026-12-08** (answer in session: "Yes, all four"): option (a), a new 0.35 issue off the exit chain |
| S11 | The D5 decision reads a by-cause table of non-proven obligations on the kernel stratum (§12.4) | **Selected by the maintainer, 2026-12-08** (answer in session: "Yes, all four"): option (a), text only |

S7 is the one that bounds everything else. The direction can be built under the fallback. Its central claim, that organizations deliver more trustworthy software with less human attention, cannot be tested under it.

---

## 11. Decisions of 2026-12-08 and the text they change

Answered by the maintainer in session on 2026-12-08, after the review and the presentation were read. S1: "Yes, adopt staged". S2, S3, S4 and S5: selected together at their recommended defaults. S6, S7 and S8 were not answered and keep their defaults. The record takes effect when the pull request that carries this file is merged.

**Changed in the same pull request** (text only):

| File | Change | Decision |
|---|---|---|
| `roadmap-0.31-0.39.md`, header | A dated "Direction decision" paragraph | S1 |
| `roadmap-0.31-0.39.md`, 0.34 exit criteria | New bullet: the pilot-independent half of #1702 merged on `main`, or its slip recorded with the effect on #1868 | S3 |
| `roadmap-0.31-0.39.md`, milestone edges | New edge 0.34 → 0.35 for the same | S3 |
| `roadmap-0.31-0.39.md`, §3 scorecard | New row: a check that fails when a change alters what a function promises | S3 |
| `roadmap-0.31-0.39.md`, §4 fallback table | #1702's pilot-independent half is delivered in 0.34 under either adopter outcome; #1703 and #1704 are unchanged | S3 |
| Depth plan §4, rule 7 | From 0.34 the frozen-layer comparison is the #1702 command | S3 |
| `0.37-comparison-protocol.md` | New section "Proposed additions"; open questions 16 to 19 | S5 |

**Applied to the issues on 2026-12-08**, after the maintainer approved this text in session ("Approved, edit issues"). Each edit is an insertion in the issue body marked "Added 2026-12-08 (direction decision, #1970, S*n*)". No milestone, label or state changed, and no issue was filed.

| Issue | What was added |
|---|---|
| #1784 | Three rows in the batch table: module-level `invariant` (owner #1793; a warning on every use, and the promise names it as a form whose enforcement arrives only by per-module opt-in or a new edition); the three pure namespace defaults (owner #1731); the soundness-exemption scope (owner #1805) |
| #1805 | One sentence in point 6. Point 6 already named "an unsound built-in effect contract"; the sentence says that this includes a namespace default and records the selection "yes". The declaration record still carries the settled wording |
| #1731 | A sixth member group, the three pure namespace defaults, with the `Assembly.LoadFrom` probe as its seeded control. `extern` rows are named as a reading that has not been probed and are not part of the group |
| #1793 | One sentence in the gate: the `invariant` warning row is a candidate. **This replaces the new 0.32 issue first proposed here.** The staging rule of #1784 already sends a decided row with no implementing issue to #1793, so the row rides an existing batch and planning rule 1 needs no displacement |
| #1702 | The pilot-independent half is delivered in 0.34. One Acceptance bullet: manifest, enforcement-setting and preserved-C# changes and an `indeterminate` comparison are obligation-changing; contracts are matched by ID and normalized hash; four more tests |
| #1868 | Item 7 of the strict rule: the frozen-layer comparison is the #1702 command once it is on `main`, and `--weakening-check` with its limits if that half slips |
| #1853 | Two columns (the per-obligation guard, and the header of §5.3 with a count of module-level `invariant` clauses), a paragraph stating that this JSON is the single evidence record, and one Done-when clause |
| #1703 | One Work bullet: the evidence record stores the #1853 JSON unchanged and defines no second stored status. The issue's own five words (proved, tested, assumed, unknown, unchecked) become a reading of that JSON, with the mapping written out |
| #1708 | The protocol draft's "Proposed additions" are named as proposals this issue accepts or rejects with a reason |
| #1709, #1710, #1711 | One conditional bullet each, applying only if #1708 adopts the matching proposal: parity for equipped C#'s protected paths; how 3a and 3b run in the harness; who authors controls for the two new task classes |

**Scope these edits add.** #1731 gains a member group and #1853 gains two columns and a test. Neither was checked against its milestone's capacity. #1731's text lets the group fall to a later fix under point 6 of the promise if it does not fit 0.32.

**How S5 was written.** §8.3 proposes a fourth arm. #1710 already applies the #1702 command to every 0.37 run as a grader, so the protocol text splits condition 3 instead: 3a is Calor as shipped and is reported; 3b puts the command in the acceptance path and is the gating condition. Equipped C# gets the same protection of its specification and test paths, or the comparison is unfair.

**Displacement (planning rule 1).** Gate v0 claims the 0.34 capacity that the fallback cut of #1654–#1658 and #1850 frees. That cut applies only once #1833 records the fallback. If #1833 records consent instead, the maintainer names in that record what moves out of 0.34. The `invariant` warning rides #1793, a conditional issue that takes capacity only if its gate opens.

**Not done by these decisions.** No run is registered or authorised. No outreach is authorised. No public page changes: the README edits of §9 wait for the accounting fixes that make the T0 sentence true. No compiler behaviour changes.

---

## 12. Second review, 2026-12-08: adoption and trust-root gaps

**Status:** Written as a proposal, then decided in session on 2026-12-08: asked "Apply the recommended options for S7, S9, S10 and S11?", the maintainer answered "Yes, all four". The record takes effect when the pull request that carries it is merged. No one was contacted, and this section authorises no contact, run, spend or public claim. An outside review (AntiGravity), forwarded by the maintainer on 2026-12-08, made five recommendations. Each was checked against `origin/main` at `4fa3cbfb0`, against this pull request, and against the live issues. Decisions S7 and S9 to S11 are the maintainer's. Each has its options and a default below (planning rule 8), followed by the selection. No compiler file was changed and nothing was built or run.

### 12.1 What the check found

| Recommendation | Already in place | What is left |
|---|---|---|
| 1. Unblock outreach | The plan is not deadlocked. An authorise entry may follow the default line at any time (#1777, "Changing it"), and a later consent entry lifts the hold (roadmap §4, "Lifting the hold"). The outreach record holds a prepared, unsent invitation | The authorisation, which only the maintainer can give. The prepared invitation pitches ownership of a component, not the narrower gate. No candidate profile is written. The methods-reviewer seat is a second blocker the recommendation does not name: #1712 does not start while it is vacant, adopter or not |
| 2. Trust-root lock | The 0.34 command exits non-zero when the head *changes* a manifest, an enforcement setting or preserved C# (#1702, added 2026-12-08). The #1853 header reports every waiving option, each manifest's digest and layer, and the preserved-C# share | A check of the head's *state*. A repository whose base already carries an override, a permissive setting or raw C# passes a change-only gate on every later change. `extern` declarations and hand-written C# files beside a kernel are in neither check. No single field says whether a record was produced under locked trust roots |
| 3. Non-scalar proofs in 0.35 | 0.35 already holds the candidates: strings (#875, #1660), arrays and collections (#1851, #1880, #1660, #1723), null (#1860, #1869), call sites (#1863, #1864). Heap, aliasing and `async` are out of scope with no follow-up (amendment §3) | An ordering rule. VC-5 is unscheduled by decision D5 ("decide at the 0.35 close") and gated on the "core viable" reading, whose thresholds D7 fixed before any number exists. No measurement says where agents ship defects: escaped defects are zero in every arm (§2.5) |
| 4. 0.32 checklist | Applied on 2026-12-08 (§11): three rows on #1784, point 6 of #1805, a sixth group on #1731, the gate of #1793. The 0.32 exit criterion on #1784 covers every row of the record, so it covers these | #1805 does not contain the word `invariant`, though the #1784 row says the promise names it. Nothing says which parts must land before the cut-off and which may slip. Capacity on #1793 and #1731 is still unchecked (§11) |
| 5. Adopter path | `guides/adding-calor-to-existing-projects.mdx` covers converting existing C# files in phases. `getting-started/github-integration.mdx` is about GitHub Copilot, not CI. #1705 owns install-to-deploy instructions for the pilot, and is held | No page takes an existing C# repository to a first gate verdict, and none shows a CI workflow. `calor --help` lists 30 subcommands and hides none (`Program.cs:376-407`; read, not run) |

### 12.2 S7: staged outreach under the narrower pitch

**The pitch.** "A deterministic change gate and statically checked effect rows for agent-written .NET kernels." The forwarded wording said "effect boundary". §2.3 states that the effect check is not a security boundary, so the word is not used.

**Stages.** Only the maintainer makes contact. An agent may draft text and never sends it (#1777).

| Stage | Opens | What a candidate is asked | Ends |
|---|---|---|---|
| 0. Prepare | Now. Needs no authorisation | Nothing. The pitch, the profile and the disclosures below are drafted; nothing is sent | — |
| 1. Conversation | The merge date of the authorise entry | To look at whether one kernel in their repository fits. No adoption and no trial | A calendar date the maintainer supplies, no later than the planned 0.33 close, where #1833 reads the contact log |
| 2. Trial | Gate v0 on `main` (a 0.34 exit criterion) and the first-run page of §12.5 | To run the gate on one kernel in a branch of their own repository. This is not the pilot, records no consent, and produces no evidence. If the `trustRoots: locked` clause has slipped to 0.35 (§12.3), a trial on 0.34 exercises change-only gating, its record reads `unlocked`, and no effect-containment claim is made | A calendar date in a second dated entry |
| 3. Consent | Whenever a candidate agrees in writing | The complete consent entry of #1833, unchanged | — |

**Why the stages fit the existing rules.** Stage 1 is likely to end at "interested", which #1833 reads as outcome F. The fallback then applies, and its 0.34 cut frees the capacity Gate v0 claims. An adopter of new kernels does not need the conversion coverage that cut removes. Consent arrives later as a dated entry in the #1833 record, and 0.36 is entered at the next milestone close. No entry criterion changes.

**Candidate profile.** These say whom the maintainer may ask. They are not consent criteria.

1. Maintains an existing .NET application or library outside the project. A willing open-source project first, then an internal Microsoft team (the strategy's order). The maintainer's own projects do not count.
2. Has one kernel that fits native Calor today: scalar rule code such as money, quotas, units, limits or validation, behind an ordinary .NET interface, with no `async` and no shared mutable state inside it.
3. Coding agents already write changes in that repository, so the gate has something to gate.
4. Has a reviewer other than the Calor maintainer.
5. Controls its own CI and branch protection. The gate depends on host permissions (§5.4).

At most two candidates are in stage 2 at once. The bound is the maintainer's support hours.

**Told to every contact, beyond #1777's list.** The gate does not exist before 0.34. The effect check is static, over categories, against manifests; it is not a sandbox. No public text calls the result "verified" before the 0.35 reading (D1). Stage 1 measured Calor at 1.43 to 1.57 times the agent cost of C#, with zero escaped defects in every arm, C# included.

**What does not change.** The registered adopter condition (`agent-native-gates.md:73`), the consent fields and the definition of "external" in #1833, the rule that lifts the hold, F1 and F2, and the 0.38 entry criterion. A trial is not a pilot, and an interested candidate is not an adopter.

| Option | Meaning | Cost |
|---|---|---|
| A. No change | The default line stands: "not decided, treated as decline until changed" | None now. 0.36 to 0.39 stay held, and #1833 finds the same vacancy at the 0.33 close |
| B. Authorise both items, staged | The adopter stages above, and the methods-reviewer outreach of #1777 item 2 | The maintainer's hours for contacts and up to two trials. Candidates hear about a pre-1.0 language. The reserved crossing (naming an adopter) is not taken before stage 3 |
| C. Authorise the adopter item only | The stages above; the reviewer seat stays vacant | As B. #1712 still cannot start |
| D. Explicit decline | "Demand unproven" is written | The fallback's closures and the 0.34 cut apply from that date |

**Recommended: B.** A reply from outside is the longest clock in the plan, and the 0.32 and 0.33 work does not need the maintainer's contact hours. #1777 itself recommended authorising both. D is the better choice if the maintainer will not have hours to support an external maintainer through 0.36. **Default if nothing is said: A.**

**Selected by the maintainer, 2026-12-08** (answer in session: "Yes, all four"): **B**. The selection chooses the plan. It is not the authorise entry: candidates, the stage 1 end date and any offer are fields only the maintainer can supply, and until that entry is merged in the outreach record the default line governs and no contact is made.

**Draft entry**, for the maintainer to complete and append under "Later entries" of `docs/plans/0.31-outreach-decision.md`, in a pull request that changes that one file. Fields in angle brackets are the maintainer's. This draft authorises nothing.

```markdown
<date>:

Adopter outreach: authorised, staged.

- Pitch: a deterministic change gate and statically checked effect rows for agent-written .NET kernels.
- Candidates permitted to be contacted: <named projects or organisations, or opaque references>.
- Candidate profile: section 12.2 of the strategy review (2026-12-08).
- Who may make contact: the maintainer only. Agents draft text and never send it.
- Stage 1 window (conversation): from this entry's merge date to <calendar date, no later than the planned 0.33 close>.
- Stage 2 (trial) is not authorised by this entry. It needs a later dated entry after Gate v0 is on main.
- What a contact is told: the list in #1777, and: the gate does not exist before 0.34; the effect check is static and is not a sandbox; no public text calls the result "verified" before the 0.35 reading; Stage 1 measured Calor at 1.43 to 1.57 times the agent cost of C#.
- What may be offered: <hours of maintainer support>; payment: <amount, or none>.
- This entry names no adopter, records no consent and lifts no hold.

| Date | Candidate reference | Channel | Who | Outcome | Next step |
|---|---|---|---|---|---|

<date>:

Methods reviewer outreach: authorised.

- Candidates permitted to be contacted: <named, or opaque references>.
- Independence conditions, scope and allowance ceiling: as #1777 lists them; allowance <hours and fee, or none>.
- Window: from this entry's merge date to <calendar date, before #1708 is frozen in 0.37>.
- This entry appoints nobody. The seat stays vacant until a later entry names a consenting reviewer.
```

### 12.3 S9: locked trust roots

**Proposed.** A clause in the #1702 policy file, `trustRoots: locked`, applied to the paths the policy names as kernels. It is a policy clause and not a compiler option, because a switch in the checked project's own build can be dropped by the party being checked. The command reads the policy from the base revision or from a path argument, never from the head.

Under the clause the command checks the head's state, not only the change. It exits non-zero, with a reason code per finding, when:

1. a user, solution or project `.calor-effects.json` replaces an entry of a built-in manifest. An entry for a type that no built-in manifest lists is allowed only if the file's digest is pinned in the policy;
2. `CalorPermissiveEffects` is on or `CalorEnforceEffects` is off;
3. a locked path declares `extern`;
4. a locked path holds preserved C#, or a hand-written `.cs` file that is not generated output;
5. any of these cannot be decided.

An approval record does not clear a lock finding. Only a policy change does, and a policy change is already obligation-changing under #1702.

**In the evidence record.** The gate's JSON carries one field, `trustRoots`, with the value `locked`, `unlocked` (no clause in force) or `violated`, and the reason codes. The #1853 header copies it in 0.35, and #1703 stores it unchanged. The effect-containment claim of §5.6 may be cited only from a record that reads `locked`.

**Limits, to be stated with it.** The lock is not immutable. Whoever can write the policy or the CI configuration can remove it, so both need the host's protection (§5.4). The `extern` rule is a deny rule on a form. It does not rest on how the effect pass treats `extern`. That reading was unprobed when the clause was written and was probed later the same day (§12.8): a caller is not charged an `extern` callee's declared row. The clause is opt-in, so it is not breaking under #1800. It is not a runtime tier or a sandbox.

| Option | Meaning | Cost |
|---|---|---|
| (a) Add to the 0.34 half of #1702 | The clause and its five tests ride Gate v0 | S, on an M item whose capacity was not checked (§11). It is the first part to drop on a slip |
| (b) Record only | 0.34 ships the change-only gate; the `trustRoots` field arrives with #1853 in 0.35 and reads `unlocked` or `violated`, with no failing exit | Smaller. A pre-existing override is reported but passes |
| (c) Decline | The gate stays change-only | None. The §5.6 containment claim keeps its long condition list |

**Recommended: (a). Default if nothing is said: (c).**

**Selected by the maintainer, 2026-12-08** (answer in session: "Yes, all four"): **(a)**.

**Displacement (rule 1).** Under (a) the clause claims the same 0.34 capacity as Gate v0: the fallback cut of #1654–#1658 and #1850. If it has not merged at the 0.34 close, the gate ships change-only, the record reads `unlocked`, the clause moves to 0.35 beside #1853, and the slip is recorded on #1702.

### 12.4 S11: order the non-scalar work by a count (text only)

The recommendation was to prioritise callee contracts (VC-5), collection and string bounds, and null checks in 0.35. It is not taken as written, for three reasons.

- D5 (2026-12-07) places VC-5 at the 0.35 close, and D7 fixed the reading that gates it before any number exists. Scheduling VC-5 now reverses both. It is size L, needs termination for functions called from contracts (#1889), and 0.35 has 39 open issues.
- Planning rule 3 asks for the defect class to be measured before a guarantee is added. No instrument has shown where agents ship defects.
- The string, collection and null items are already 0.35 issues (§12.1).

**Proposed.** The D5 decision at the 0.35 close reads one table. On the `hand` layer of the kernel stratum (#1966), count the obligations that are not `proven` by cause: a call to another function, a string, an array or collection, a reference that may be null, other. The #1853 counter already reports unsupported reasons; the table groups them. A second column gives the same count on the corpus inventory. The largest cause names the next investment: VC-5 for calls, #1660 for strings and collections, #1860 for null. The kernel stratum was selected as scalar rule code, so the table ranks causes inside that code. It is not a base rate of agent defects, and it adds no guarantee.

| Option | Meaning | Cost |
|---|---|---|
| (a) Text only | The table above is an input to D5. No issue moves | One grouping of counts the counter already produces. The table may slip without holding the release |
| (b) Schedule VC-5 in 0.35 now | Reverses D5 and the D7 gate | L. Planning rule 1 then needs a named 0.35 issue to move out; none is proposed here |
| (c) No change | D5 is decided at the 0.35 close on the readings alone | None |

**Recommended: (a). Default if nothing is said: (c).**

**Selected by the maintainer, 2026-12-08** (answer in session: "Yes, all four"): **(a)**.

### 12.5 S10: a first-run path for an existing C# repository

**Proposed, and filed as #1973 after the selection below.** One new issue in 0.35, off the exit chain, with four parts.

1. A fixture: an ordinary C# solution with one Calor kernel project, kept under test. The kernel is converted from an existing C# class of that solution, and the original is kept as the `before` revision (§12.8).
2. A page that takes a reader from that solution to a first gate verdict: add the kernel, write one contract and one effect row, make a change that widens the row, see the gate fail. The page follows step T0 of §9 and does not use "verified" in its title or text. It states the time from a clean clone to the first verdict as the CI job measures it. It makes no "five-minute" claim that the job does not support.
3. A workflow file, shown in the documentation, that runs the gate with the base revision's policy and uploads the evidence record. It is a sample, not a published action; publishing one is a release step for the maintainer.
4. Help: `calor --help` stops listing the commands whose audience is this repository's own CI and evaluation harness. Candidates: `benchmark`, `evaluation`, `self-test`, `self-check`, `coverage`, `feature-check`. They stay runnable, and a test pins the listing. The remaining commands are shown in two groups, *Core workflow* (the commands the page uses) and *Inspection and advanced*; grouping is the first piece to drop (§12.8).

It depends on the 0.34 half of #1702, and on #1853 and #1868 for the summary it shows. The first version of this section made part 4 wait for #1642; that was wrong, because `System.CommandLine` is already at stable 2.0.15 on `main` (`799b9a021`). Stage 2 of §12.2 waits for parts 1 to 3.

| Option | Meaning | Cost |
|---|---|---|
| (a) New 0.35 issue | As above | S to M. See displacement |
| (b) Fold into #1705 | It becomes a pilot-independent part of #1705, delivered in 0.37 with the parts of #1703 and #1704 | No 0.35 capacity. A stage 2 trial waits for 0.37 |
| (c) Decline | No first-run path before a pilot | None. Outreach has nothing a candidate can try |

**Recommended: (a) if S7 is B or C; otherwise (b). Default if nothing is said: (c).**

**Selected by the maintainer, 2026-12-08** (answer in session: "Yes, all four"): **(a)**.

**Displacement (rule 1).** Under (a) the issue claims the 0.35 capacity of the repeat of the proof-status inventory on the pilot component (#1703), which the fallback records as not run. If #1833 records consent instead, that repeat runs, the pilot needs this path, and it rides #1705. The two sizes were not compared. The issue may slip without holding the 0.35 release.

### 12.6 0.32: what must land before the cut-off

The three rows of §10.1 are on the issues (§11). This table separates text, which the edition fixes, from code, which may follow.

| Row | Must be in before the cut-off | May slip, and how |
|---|---|---|
| Module-level `invariant` | The decided row in the window record, and a clause in the promise (#1805): `invariant` is a form whose enforcement arrives only by the per-module opt-in of #1084 or in a new edition | The warning itself (#1793). A warning is not a default-on hard error, so planning rule 6 lets it land after the edition. A build that treats warnings as errors would fail on it, and the release note must say so |
| Pure namespace defaults | The decided row in the window record | The fix (#1731, sixth group). Its text already lets it follow 0.32 under point 6 of the promise |
| Soundness-exemption scope | The sentence in point 6 of the promise | Nothing. It is text only |

So only text is on the 0.32 path, and one piece is missing: #1805 has no `invariant` clause. The edit is in §12.7. It completes S2, which the maintainer selected, and adds no capacity.

### 12.7 Issue edits applied on 2026-12-08

Applied after the maintainer's answer in session ("Yes, all four"), once #1972 was open. Each edit is an insertion in the issue body marked "Added 2026-12-08 (strategy review §12, #1972, S*n*)". No milestone, label or state changed on an existing issue. One issue was filed.

| Issue | Decision | What was added |
|---|---|---|
| #1805 | S2, completed | One sentence at the end of promise point 9 ("What is not promised"): the promise names module-level `invariant` as a form the edition accepts and does not enforce; enforcement arrives only by the per-module opt-in of #1084 or in a new edition; a warning on its use may be added inside the edition |
| #1702 | S9 | One Acceptance bullet: the `trustRoots: locked` policy clause, its findings, the rule that an approval record does not clear them, the policy read from the base revision or an argument, the `trustRoots` field in the command's JSON, tests for each finding and for a base that already carries an override, the stated limits, and the slip branch to 0.35 |
| #1853 | S9 | `trustRoots` in the Header row, and one Done-when sentence: a test covers each value |
| #1703 | S9 | One sentence in the 2026-12-08 Work bullet: the record stores `trustRoots` unchanged, and a containment claim is shown to a reviewer only when it reads `locked` |
| #1966 | S11 | One sentence in the close-out bullet: the by-cause table, its second column on the corpus inventory, its use as an input to D5, and that it may slip with the kill table |
| #1705 | S10 | One sentence in Dependencies: the first-run path (#1973) is reused and not rewritten for the pilot |
| #1973, filed | S10 | "[0.35] A first-run path for an existing C# repository: fixture, page, workflow sample and focused help". Milestone 0.35, off the exit chain, with the four parts, the dependencies and the displacement of §12.5. Edited later the same day for the second round (§12.8) |

**Not applied, and why.** #1833 and #1857 get a comment quoting the authorise entry only after the maintainer merges one in the outreach record (S7); none exists yet. #1777 is closed and is not edited. #1784, #1731 and #1793 need nothing: their 2026-12-08 text already carries the rows, and §12.6 only reads them.

**Scope these edits add.** #1702's 0.34 half gains the lock clause, and #1973 is new work. Neither was sized against its milestone's capacity. Both carry a slip branch that does not hold a release.

### 12.8 Second round, 2026-12-08: three follow-up edits and one probe

The outside reviewer accepted S7, S9, S11 and the 0.32 table, and proposed three text edits. Each was checked before it was applied. The agent applied them on default. The maintainer kept them on 2026-12-09 (§12.9).

| Proposal | Applied as | What the check changed |
|---|---|---|
| Group the visible commands of `calor --help` into a core workflow and the rest | #1973 part 4, as the first piece to drop | The proposal fixed the core list as `init`, `verify`, `convert`/`migrate`, `mcp`. Membership is instead taken from the page: `verify` alone is not the workflow, since the root command compiles, `check` builds, tests and verifies, and the gate arrives with #1702. Grouping needs a custom help layout, so it is not free; the fallback is core commands listed first |
| Make the fixture kernel a class migrated from the fixture's own C# | #1973 part 1 | Called "zero new scope"; it is not. It adds a `before` revision and ties the fixture to converter output. The class must convert with an empty `losses` list, because preserved C# is a `trustRoots` finding. The converter writes no contracts, so the contract is written by hand after conversion and the page says so. A "not in scope" line bars any claim about migrating an application |
| State what a stage 2 trial can claim if the lock slips | The stage 2 row of §12.2, and the draft entry in #1974 | None. The sentence is correct as proposed |

One correction of this record's own text was found on the way: §12.5 and #1973 made the help work wait for #1642, but `System.CommandLine` is already at 2.0.15 on `main`. Both are fixed.

**The `extern` probe.** The reviewer asked that the `extern` probe stay on the 0.32 checklist. It was on no checklist: #1731 names `extern` as "a reading of the code that has not been probed". The probe was run instead. Debug build of `main` at `4fa3cbfb0` (0.31.0), `calor -i <file> -o <out> --no-cache`, isolated home directory. Each probe is one class with two public static methods; `Run` has a pure row (`!`) and returns the result of calling the other.

| Probe | The callee | Result |
|---|---|---|
| a | `extern`, declared pure (`!`) | Compiles. Expected: an `extern` row cannot be checked against a body |
| b | `extern`, declared `! fs:w` | **Compiles**, with default flags and with `--strict-effects`. The pure caller is not charged `fs:w` |
| c | `extern`, no row | Calor0124: the boundary requires an explicit row |
| d (control) | An ordinary method declared `! fs:w` whose body calls `System.IO.File.WriteAllText` | Calor0410: `Run` uses effect `fs:w` but does not declare it |
| e | As b, called without the class qualifier | Compiles |

So the defect is larger than "self-attested". The declared row of an `extern` method is required and then ignored at its call sites. #1731 admits `extern` to its sixth group "until a probe shows an accepted unsound program"; probe b is one. The result was posted on #1731 at the maintainer's request on 2026-12-08, and the one sentence on #1702 that called the reading unprobed was corrected. No issue body on #1731 or #1784 changed. Whether `extern` joins the sixth group or gets its own row, which outcome it takes, and whether the fix fits 0.32 are the maintainer's decisions. Likely cause, read and not run: `Effects/EffectEnforcementPass.cs:374-375` registers a declared row as a callee's summary only for abstract methods. Not probed: instance `extern` methods, `extern` constructors and operators, and other declaration-only members (abstract and interface methods).

### 12.9 Decisions of 2026-12-09

Recorded by the agent from the maintainer's answers in session. The agent had listed five open items; the answers are quoted.

| Item | Answer | What it changes |
|---|---|---|
| Merge the strategy review (#1970) and this section's pull request (#1972) | "Merge" | Both are merged on the maintainer's instruction, #1970 first |
| Where the `extern` fix lands (§12.8, #1975) | "Yes .32" | The fix lands in 0.32. It newly rejects a pure caller of an `extern` method that declares an effect, so under #1731's rule it merges with the #1803 cut-over and stays a draft until then. #1975 reports 0 `extern` declarations in the 1,823 tracked `.calr` files and the 281 migrated corpus files, so no known program is rejected |
| The two scope edits on #1973 (help grouping, migrated-class fixture) | "Keep" | Both stay. The issue no longer marks them as strikeable |
| A date for 0.32 | "we want to complete .32 by next Monday" | The target for completing 0.32 is Monday 2026-12-14. This is a completion target. The cut-off date and the payload date of the window record (#1784, part 2) are separate calendar dates, both earlier, and neither is set by this answer |

**Agent proceeding on default:** the `extern` decision is recorded as its own row in the #1784 batch table, not as a member of #1731's sixth group. The reason: the sixth group is manifest entries and namespace defaults, and this fix touches neither; it charges a row the source already declares. The maintainer may move it.

**Not decided.** The outreach entry (#1974) is still a draft with empty fields. The maintainer asked why it is needed; no contact is authorised, and nothing in 0.32 to 0.35 waits on it.

---

## Appendix: how this review was produced

Four read-only audits of the code (verification, effects, identity and agent interfaces, evaluation), each returning file and line references, then a spot check by the author of the claims the review leans on: the `System.Reflection` namespace default and the absence of a `MethodInfo` entry (a reading; the probe below then showed that the call still fails closed), manifest layering, `invariant` emission, raw-C# handling, the MSBuild severities, the unused breaking-change detector, the cache read path, the elision gate, and the absence of a 1.25× claim. The plans and the tracker (milestones 0.30 to 0.39 and sixteen issues) were read directly. The presentation was read in full (18 slides). Two of its claims were checked by web search on 2026-12-08: AlphaProof Code (the DeepMind preprint's title and secondary coverage agree on about 6.5 million lines of Lean proof, about 26,000 lines of trusted specification and AArch64 semantics, and libsignal compiled from Rust) and the Elephant-Goldfish model (an Apache-2.0 repository at `google/elephant-goldfish-model`; its "drift report" was not confirmed by the search). Neither primary source was read. Counts taken from an audit and not rechecked are: 19 MCP tools, 248 diagnostic codes, 705 sweep cases, 1,734 manifest member entries, 31 benchmark pairs.

**Probes, 2026-12-08.** Debug build of `93b1c7724`, compiled with `calor -i <file> -o <out> --no-cache` under an isolated home directory, default flags. Each probe is one public function with a pure row (`!`).

| Probe | Body | Result |
|---|---|---|
| Invariant | module-level `invariant 1 == 2` above a function that returns its argument | Compiles. One info diagnostic (Calor0332, constant folded). The output holds `// INVARIANT: if (!(false)) throw …` as a comment |
| Reflection invoke | `return m.Invoke(target, null)` on a `System.Reflection.MethodInfo` parameter | Calor0411, then Calor0410: uses effect `unknown`. Fails closed. **This corrected the first draft**, which read the call as pure |
| Activator | `return System.Activator.CreateInstance(t)` | Calor0411, then Calor0410. Fails closed |
| Assembly load | `return System.Reflection.Assembly.LoadFrom(path)` | Compiles with no effect diagnostic |
| Manifest override | `return System.IO.File.ReadAllText(path)` | Alone: Calor0410, uses `fs:r`. With a `.calor-effects.json` beside it that maps `System.IO.File.ReadAllText` to `[]`: compiles |
