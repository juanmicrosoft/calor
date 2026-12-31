# Calor roadmap: 0.31 through 0.39

Proposed 2026-11-30 against `d40e88b82`, the commit that landed the [filed roadmap bundle](roadmap-0.31-0.39/). The bundle is the filing snapshot; amend criteria here by pull request rather than rewriting the snapshot. This plan links to [the agent-native strategy](agent-native-strategy.md) and supersedes nothing in it.

The fallback below is **proposed for maintainer approval**, not an outreach, spending, or release decision. A new task, a proposed registration, or an unanswered question does not satisfy an entry criterion.

**Evaluation decision, 2026-12-03:** the maintainer selected **option B** in [#1770](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7384817334), superseding the [2026-12-01 option-D/no-run decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7323638484). It authorises **#1605 Stage 1 only**: four arms (A, B′, B, C#), five registered pairs, 10 valid runs per cell, 200 valid runs in total, on `claude-opus-5-5` under macOS Seatbelt isolation, on subscription quota only. Stage 2 is not run and stays unmeasured. The decision is an authorisation only. The design, registration and spend record are not executable, and no run counts as evidence, until a later dated activation entry is merged with every prerequisite listed in [Evaluation status in 0.31](#evaluation-status-in-031). The first 0.31 exit criterion is met only after that activation and after the registered run has completed. An incomplete or aborted run does not meet it. Option B does not approve the adopter fallback or satisfy the other milestone criteria.

**Direction decision, 2026-12-08:** recorded by the agent from the maintainer's answers in session, and in force only once the maintainer merges this paragraph. The maintainer adopted the direction of the [strategy review](2026-12-08-verifiable-engineering-strategy-review.md) as the organising hypothesis, with the staged positioning of its §9 ("Yes, adopt staged"), and selected its decisions S2 to S5 at their recommended defaults. This plan changes in four places: a 0.34 exit criterion and a 0.34 → 0.35 edge for the pilot-independent half of #1702, one scorecard row, and the #1702 line of the fallback table. The 0.37 additions are proposals in the [protocol draft](0.37-comparison-protocol.md). The decision authorises no run, no spend, no outreach and no public claim; amendment D1 still bars a public "verified" claim before the 0.35 reading. The issue edits listed in §11 of the review were applied on 2026-12-08, after the maintainer approved this text in session.

**Adoption and trust-root decisions, 2026-12-08:** recorded by the agent from the maintainer's answer in session ("Yes, all four"), and in force only once the maintainer merges this paragraph. After an outside review the maintainer forwarded, the maintainer selected decisions S7 and S9 to S11 of [§12 of the strategy review](2026-12-08-verifiable-engineering-strategy-review.md#12-second-review-2026-12-08-adoption-and-trust-root-gaps) at their recommended options. This plan changes in five places, each tagged with its decision: the 0.34 and 0.35 exit criteria, the 0.35 row and one rule of the fallback, and an untagged 0.32 sentence that restates decision S2 and changes no criterion. S7 selects a staged outreach plan. It is not an authorise entry: the default line in `docs/plans/0.31-outreach-decision.md` governs until the maintainer merges a completed entry there, and no contact is made before that. Nothing here authorises a run, spend or a public claim. The issue edits listed in §12.7 of the review were applied on 2026-12-08, and #1973 was filed.

**#1647 decision, 2026-12-10:** recorded by the agent from the maintainer's answer in session ("for each decision go with your recommendation"; [record](https://github.com/juanmicrosoft/calor/issues/1787#issuecomment-7586523837), row 2). The maintainer selected option (c) of day-one item 5: the criterion "#1647 closed" moves from the 0.32 exit to the 0.33 exit, and the edge to 0.34 starts at 0.33. The reason: the migrated MediatR and Serilog libraries build with effects off, but at default enforcement they still fail on effect errors, and the FluentValidation lossy floor reached 84 of 139 files, not the 96 the issue asks for ([status](https://github.com/juanmicrosoft/calor/issues/1647#issuecomment-7568305173)). The 0.34 entry criterion is unchanged in substance and still binds. The tables below, generated from the filed registry, are not regenerated.

## 1. Planning rules

1. Name the issue a new item displaces, or state that the change is text-only.
2. Before adding or tightening a hard error, report the conversion scorecard's native file count, Calor:C# token density, and the number of files newly preserved whole as C#. Neither native count nor density may regress.
3. Before adding a guarantee, measure the defect class in agent output. Specify the hold branch for a zero or unmeasurable base rate.
4. Before a paid agent run, register one pinned model, a spend ceiling, abort triggers, a zero-cost `--null-agent` pass, and the reading for each possible outcome.
5. No acceptance criterion assumes that models have learned Calor. Which Calor the project publishes, and why converted open-source code is not part of it, is in [Public Calor](../contributing/public-calor.md) (#1839).
6. After the edition declaration (#1805), do not remove or reinterpret accepted syntax, change a compiling program's meaning, or add a default-on hard error. #1805 decides whether soundness corrections are exempt. Additive syntax is allowed. A later breaking edition ships a rewriter and migrates fixtures, pairs, and documentation in that change.
7. Through 0.37 the gating comparators are conventional C# and equipped C# (executable specifications and analyzers). Rust may be reported; it does not decide a gate.
8. File outreach, spend and edition choices as maintainer decisions, with their options written down.

**Registration.** Register design, thresholds, and outcome interpretations before collecting data. The registry of record is Annex A of [the agent-native gates](agent-native-gates.md): #1770, #1816, #1832, #1867, and the protocols of #1708 and #1713. A supporting JSON file is not a second registry. The `annex-freeze` job runs [`check-annex-freeze.py`](../../scripts/check-annex-freeze.py): append without rewriting existing rows and add an `A-1.N` revision entry for each change.

**Displacement ledger.** Source: [filed 0.31 plan](roadmap-0.31-0.39/0.31.md). An unclaimed row is not a second allocation of capacity.

| Moved out of 0.36 | Capacity claimed by |
|---|---|
| #1866 to 0.38 (guard lift: census not measurable, option (b) not now, outcome S) | Unclaimed |

| Moved out of 0.35 | Capacity claimed by |
|---|---|
| #1703 pilot-component inventory repeat (not run under fallback; engineering stays in 0.36) | [#1973](https://github.com/juanmicrosoft/calor/issues/1973) first-run path |
| #1858 to 0.36 (taint precision and safe controls) | Unclaimed |
| #1861 and #1866 to 0.36 (guard lift held for a dated maintainer entry) | Unclaimed |
| #1870 to 0.38 (disposal: no eligible locals) | Unclaimed |
| #1871 to 0.38 (enum: 29 of 30 required runs) | [#1966](https://github.com/juanmicrosoft/calor/issues/1966) while held. Both 0.38 checks depend on an eligible, authorized #1717 comparison. |
| #851 (venue retired), #1643 (.NET 11 fixture hosts), #1836 (warm check over budget), unscheduled | Unclaimed |
| #875 and #1851 (reference assumptions), #1869 (null-gap record approval), unscheduled | Unclaimed |
| #1878 (remaining SSA forms), #1882 and #1884 (wider loops and diagnostics), unscheduled | Unclaimed |
| #1661 and #1883 (synthesis), #1877, #1888, #1889, #1890 and #1891 (termination and `old()`), unscheduled | Unclaimed |
| #1966 (mutant tables) and #1967 (admission decision), unscheduled | Unclaimed |
| #1662 and #1843 (the [exact-revision comparison](0.35-close-out.md#entry-and-release-comparison) is in the close-out, not the release notes), unscheduled | Unclaimed |

| Moved out of 0.31 | Capacity claimed by |
|---|---|
| #1642 | #1766 |
| #1641 | #1762 |
| #1744 | #1764 |
| #1733 | #1767 |
| #1747 | #1760 |
| #1741 | #1763 |
| #1742 | #1773 |
| #1748 | #1771 |
| #1643 | #1781 |
| #1640 | #1778 |
| #1746 | #1782 |
| #1734 | #1779 |
| #1743 | Unclaimed |
| #1735 | Unclaimed |

| Moved out of 0.33 | Capacity claimed by |
|---|---|
| #1836 (to 0.34, 2026-12-14; `calor check` compile segment 3,776 ms against its 1 s budget, still over after #2064 and #2091; 2,887 ms at the 0.33.0 release commit) | Unclaimed. Agent proceeding on default: the move came after the other 0.33 work had merged, so no issue took its place. |
| #1833 (to 0.34 at the 0.33 close; stays open until the maintainer merges outcome P or F) | Unclaimed. The default line in the [checkpoint log](#checkpoint-log) meets the 0.33 exit criterion; the record itself is a decision, not scheduled work. |

| Moved out of 0.34 | Capacity claimed by |
|---|---|
| #1854 (to 0.35, 2026-12-13) | Stages 0 and 1 of the [optimization pilot](0.34-optimization-pilot-registration.md), a maintainer exception to the 0.38 hold. The hold itself is unchanged. #851 and #1859 depend on #1854 and wait for it. |
| #851, #1177 and #1859 (to 0.35 behind #1854) | Unclaimed. The venue remains retired pending the feasibility decision. |
| #1836 (to 0.35; warm check still over 1 s) | Unclaimed. No replacement work at close. |
| #1643 (to 0.35; native conversion needs .NET 11 fixture hosts) | Unclaimed. Source support shipped in #2155; the two promotions did not. |
| #1702 locked trust roots (S9 only, to 0.35 beside #1853) | Unclaimed. The change-only classifier shipped in #2128. |

## 2. Milestone criteria and dependencies

### 0.31

**Entry criteria**

- v0.30 released (done, 2026-11-21).

**Exit criteria**

- #1605 stage 1 published on 0.30 with a concurrent C# arm on the same pinned model; or, if only the full design is declined, the reduced design registered in #1770 published; or "no paid run authorised" recorded, with the rows that then read "not measured" listed in the spend record of #1770 and in the plan of record (#1765). **Selected: the first form, as option B (Stage 1 only), by the 2026-12-03 maintainer decision on #1770, which supersedes the 2026-12-01 option-D/no-run selection.** That means four arms (A, B′, B, C#) on five registered pairs, 10 valid runs per cell, 200 valid runs in total, on `claude-opus-5-5` under macOS Seatbelt isolation, on subscription quota only (zero API-billed runs). The 2026-12-03 decision is an authorisation only. The criterion is met only when the later dated activation entry and the other prerequisites listed in [Evaluation status in 0.31](#evaluation-status-in-031) are merged **and** the registered run has completed every cell and published. An incomplete or aborted run does not meet it. The other two forms apply only if a later dated maintainer decision on #1770 selects them. Stage 2 (delivery variants) is not run and unmeasured, and the end-to-end leg is not authorised; neither holds the release. Stage 2 must be recorded on #1605 as not run before #1823 is decided. This plan does not perform that issue action.
- Soundness sweep green on a registered 0.30-syntax packet for the 0.31 run count stated in #1783.
- Evidence ledger published and the README benchmark paragraph corrected (#1774).
- With the released packages (built by the .NET 10 SDK), on a machine with only the .NET 11 SDK, calor init, calor check and dotnet build of a Calor.Sdk consumer succeed (#1639; may ship earlier as a 0.30.x point release).
- Adopter-outreach decision recorded (#1777), or "not decided, treated as decline until changed".
- Release CI flakes are fixed, or the reruns of the 0.31 release are recorded (#1749 is a release-process prerequisite, not a gate).

### 0.32

**Entry criteria**

- The first 0.31 exit criterion is met as option B defines it: the later dated activation entry and its prerequisites are merged, and the registered #1605 Stage 1 run has completed every cell and published. An incomplete or aborted run does not meet it.
- Soundness sweep green on the 0.30 packet for the 0.31 run count.
- The #1782 baseline is recorded, and the corpus report job (#1779) is running before #1802, #1784 and #1800 start.

**Exit criteria**

- The breaking-window decision record (#1784) is closed: every listed decision was decided or deferred to a future edition by the cut-off date, every row decided "land" has merged, and the rewrite has landed or the inventory records that none was needed. The three rows added on 2026-12-08 (direction decision, S2) put only text on this path: the decided rows, and two clauses of the promise (#1805), namely that module-level `invariant` is accepted and not enforced, with enforcement arriving only by the per-module opt-in of #1084 or a new edition, and that the soundness exemption covers a built-in effect manifest entry or namespace default. The `invariant` warning (#1793) and the namespace-default fix (#1731) hold this criterion only if their rows are decided "land"; a row decided "after 0.32 under point 6 of the promise" does not.
- One repository rewrite: .calr files migrated by the shipped rewriter; embedded Calor text (test literals, sweep templates, documentation fences) listed with how each was migrated; instruments re-registered (#1807). Or the inventory records that no rewrite was needed because no decision changed source.
- The edition is declared with a per-module marker and a written compatibility promise, or the decision to defer is recorded with its effect on 0.33 (#1805).
- Seeded-defect replication with three conditions published on the post-rewrite commit, or the maintainer's decline recorded; if a collection is authorised but unpublished at release, the edition declaration is deferred (#1805) and this criterion is recorded as carried to 0.33.
- Agents may create test files through the sanctioned path: the write-hook exemption, and the rule text in whichever of the agent file and the MCP server instructions the #1823 record leaves carrying the rules (#1809).
- Unknown-effect share reported per corpus project (the corpus part of #1802; its agent-run table may follow).
- calor init delivery default decided (#1823), after #1605 Stage 2 is recorded as not run (#1823 then takes its not-run branch).

### 0.33

**Entry criteria**

- Edition declared, or its deferral recorded (#1805).
- calor init delivery default decided (#1823).

**Exit criteria**

- Per-agent results for Codex, Gemini and Copilot published on one harness (#1811), or the maintainer's decline of that spend recorded.
- Rust cost reference reported, or the decision not to run it recorded with the reason.
- Adopter checkpoint recorded (#1833), or "not decided, treated as the fallback outcome until changed".
- Edition re-affirmed after #1650 and the per-agent results report, or declared here after a 0.32 deferral, or a second deferral recorded with its effect on 0.36 entry (#1846).
- calor test and calor check discover tests written in .calr (#1825).
- If #1846 records that a spelling changes, or #1825 is held because the promise covers tool layout, the record states what the release does; the criterion is then met by that record.
- #1647 closed (moved from the 0.32 exit on 2026-12-10).

### 0.34

**Entry criteria**

- #1647 closed (0.33 exit; moved from the 0.32 exit on 2026-12-10).
- Adopter checkpoint recorded; scope is cut per the fallback table if it applies.

**Exit criteria**

- Every row of the coverage record docs/plans/0.34-native-coverage.md (the unsupported registry entries at 0.34 entry: 58 at 0.30 plus the C# 15 entries #1638 adds; checked-block, which is labelled Full but preserved by default conversion; and the family shapes preserved under an entry already labelled Full, such as record struct) is native or preserved with a recorded reason. "Native" means a registry promotion with a green D-S1.5 fixture (checked-block is demoted first, then promoted); for a family shape it means its preservation test is replaced and a runtime test added. A C# 15 entry whose output needs .NET 11 types may close as preserved with the reason kind not-reached, cause "needs .NET 11 hosts", linking #1643, while the fixture hosts stay on .NET 10.
- Native file fraction per project (written files with an empty losses list over all files, under default project-mode calor migrate) reported by the corpus report job (#1779).
- Guard-precondition decision recorded (#1847).
- Epic #1852 (.NET 11 remainder) is off the exit chain except for its coverage rows; its done-when is a green .NET 11-only consumer leg on all five RIDs and a recorded release-SDK decision (#1855).
- The pilot-independent half of #1702 is merged on `main` and linked from a comment on #1702 (direction decision, 2026-12-08): the policy, the checker, and a command that classifies a base-to-head change, with their demonstrations. The command exits non-zero when a change weakens or removes a contract, widens an effect row, or changes an effect manifest, an enforcement flag or preserved C#, and when it cannot decide. If it has not merged at 0.34 close, the slip is recorded on #1702 with its effect on #1868, and 0.34 closes without it. Its capacity is what the fallback cut of #1654–#1658 and #1850 frees; if #1833 records consent instead, that record names what moves out of 0.34. Decision S9 (2026-12-08): the policy may set `trustRoots: locked`, under which the command also fails on the head's state: a built-in manifest entry replaced, a permissive or disabled enforcement setting, or `extern`, preserved C# or a hand-written `.cs` file in a locked path. It claims the same capacity and is the first part to drop: on a slip the gate ships change-only, its record reads `unlocked`, and the clause moves to 0.35 beside #1853.

### 0.35

**Entry criteria**

- Record the immutable baseline compiler commit and actual soundness history on #1662. Development does not wait for the 14-day soundness window.
- Seeded-defect replication published or declined; its registered consequence for 0.35 applied (#1816).

**Development/release amendment, 2026-12-17**

Recorded by the agent from the maintainer's approval in the 0.35 execution
session. The maintainer approved starting development while the release
observation window runs. This supersedes the older work-start restriction in
the filed bundle and on #1662; it does not declare the existing 3/14-day streak
complete. That amendment retained both calendar requirements for release.

The entry commit is the immutable baseline compiler **E**, recorded before
product changes. First deliver the report-only counter **C**, then collect both
the corpus and kernel before strata and #1887's body-coverage baseline with E.
Validate an isolated, read-only E-specific observation adapter against E's
existing API; a later compiler projection is not available in E. Required
coverage and actual guard observations must be recovered, not inferred from
status. Missing observations block baseline acceptance; neither an observer
patch nor moving E is authorized.

No proof-affecting change, including contract-consumer changes, may merge until
that complete baseline is committed. This replaces the filed consumer epic's
older statement that its rows need not wait for the before value. Keep the
fixed selections and source-contract denominators. Fewer than six qualifying
corpus modules or kernels takes the existing not-measurable branch, without
relaxing selection after observing yield. Preserve original frozen-error results.

The maintainer also accepted the preparation's focused scope and D01-D20
choices. The operative limits are:

- Deliver one report-only, opt-in CLI surface for both proof channels and
  strict reporting; no MSBuild property or changed default compilation.
  Strict means conditional normal-return correctness. Keep every semantic
  role visible: consistent and defined entry domains, retained/reported
  boundary enforcement, and clean proof of every actual behavior, safety,
  call-site and asserted-measure goal. SAT and Boundary never count as Proven;
  body index checks are safety goals even if currently classified Boundary.
  Empty, all-exempt or no-behavioral-proof scopes exit 3; exemptions cannot
  suppress goals. Usage exit 2 stays; real failures exit 1 before incomplete 3.
- Deliver selected contract consumers, guard/cache/provenance controls,
  loop-free SSA and a useful exact written-loop path. Explicitly defer broad
  synthesis, loop/recursive termination, old/aliasing, unsupported loop forms
  and speculative BCL breadth. A partial feature does not complete an
  all-forms issue. Retain runtime guards for all newly modeled forms and
  adversarial refutation, CLR differential and cache-invalidation controls.
- Keep reference-null option A and reject dereference-based establishment.
  Rank exact BCL models by frozen refusal evidence. Every synthesized
  dependency remains Assumed in every consumer. Core admission is contingent
  on actual counts and strict results: computed Pure, exact models and
  qualified callable closure, with no raw/preserved escape or exemption as
  proof. Neither VC-5 nor VC-6 is scheduled.
- Preserve the literal kernel denominator and thresholds. Report independent
  mutant guard/test observations as well as the first-catch table; invalid
  mutants are not proof kills. Use the existing kill-table slip if incomplete,
  without slipping kernel yield or claiming exclusive proof benefit.
  Unclassified readings get no positive conclusion; negative, narrow and
  not-measurable readings do not waive mandatory exit criteria.
- Keep independent guard-lift, null-gap, enum and disposal gates/holds.
  Use per-gap null option A; validate purported safe controls before sanitizer
  precision. Keep the real-scale venue retired, overlay deferred, its operator
  moved and filtering held. No paid experiments, E7 or outreach is authorized.
- Own slipped S9 locked-head work explicitly; do not describe change-only as
  locked. Prioritize the bounded existing-C# first-run path off the exit chain,
  retain the host stop, and bound performance work to like-for-like Linux
  profiling plus at most one focused fix package before a truthful disposition.
- Use at most two implementation lanes/two product PRs awaiting full CI, one
  central verifier owner and one packet editor. Scope issue/PR/merge actions
  remain delegated after required CI/review, not repository settings changes
  or invented approvals. Use recommended in-scope defaults without routine
  questions. Prepare the release-ready handoff; workflow dispatch and
  independent environment approval remain with the maintainer.

**0.35.0 release amendment, 2026-12-21**

Recorded by the agent at the maintainer's direction in the 0.35 execution
session. For 0.35.0 only, including proof counts in its release notes, the
[release policy](../release-policy.md#soundness-sweep-gate) supersedes both
waits in #1662 and the December 17 amendment: 14 consecutive qualifying
green UTC days and 14 days after the last freeze that changed an existing
sweep verdict. Keep the actual history, resets and findings. All non-calendar
gates remain. Other proof-claim releases still require 14 consecutive
qualifying days. The later December 24 pilot-entry amendment below removes
that wait for the 0.36 external pilot only.

**Exit criteria**

- Proof yield (Proven, Assumed, Unsupported) reported before and after on a named set of native modules; or, if fewer than six corpus modules qualify under the selection rule of #1843, the outcome the maintainer recorded on #1662 (a relaxed rule fixed before measuring, or "not measurable on the corpus" with the yield reported under that caveat). The same report carries the kernel stratum (#1966) with its kill table at the entry and release commits, or "not measurable" under that issue's rule. The kill table may slip without holding the release; the before and after yield on the kernel stratum may not. Decision S9 (2026-12-08): the report states the `trustRoots` value of the run that produced it. Decision S11 (2026-12-08): the close-out groups the non-proven obligations of the kernel stratum by cause (call, string, array or collection, possibly-null reference, other) as the input to decision D5 on VC-5; that table may slip with the kill table.
- Every new verifier step has seeded unsound controls and safe controls in the registered instrument for that analysis (the sweep for the contract and obligation engines; BenchmarkSubjectRegressionTests and BugPatternRuntimeOracleTests for the bug-pattern and taint analyses), and that instrument is green.
- The scheduled `main` soundness sweep passes on the exact release commit. PR, local and manual runs cannot substitute. Release health reports the actual qualifying streak, last UTC completion date and run link.

### 0.36

**Engineering entry (2026-12-20 amendment).** At the maintainer's direction,
bring the pilot-independent parts of #1703 and #1704 forward from 0.37.
They may proceed in parallel with the 0.35 observation window, without
waiting for release, external consent or the full sweep count:

- #1704: build readiness controls that reject invalid or missing evidence,
  using the #1694 dispositions. Keep failed attempts visible.
- #1703: bind property-level evidence to the exact build artifact and check
  it at release. Reuse #1853; release use requires #1704 readiness. Without
  a pilot, record the component inventory as **not run**, not as a fixture result.

This text-only amendment displaces no issue. It changes only the scheduling
of those two parts under the
[adopter checkpoint](0.33-adopter-checkpoint.md). It does not authorize
outreach, paid collection or pilot work, or change the 0.35 release gates.

**Second engineering entry (2026-12-24 amendment).** At the maintainer's
direction ([decision lines](2026-12-23-next-wave-proposal.md#01-answers-needed-once)),
0.36 engineering also hosts the
[change-verification wave](2026-12-23-next-wave-proposal.md): build an
experimental comparison of two revisions of a function against a declared
region, and test on public repository history whether it rejects wrong
patches that equipped C# accepts. Its start condition, the pilot-independent
parts of #1703 and #1704 on `main` (#2244, #2246), is met. Its steps are
#2252 to #2258.

- **Displacement (rule 1).** No issue is moved. The entry claims the held
  pilot capacity of #1705, #1706 and #1707. Those issues stay open and held
  in 0.36, and no work is scheduled on them.
- **Exception to F1 (2026-12-24).** F1 is "no new run". Step 4 of the wave
  collects new Calor-against-equipped-C# data, so it runs as a dated
  maintainer exception: one comparison of deterministic checkers on public
  repositories, labelled "AI-adjudicated, public proxy, non-independent",
  registered in Annex A before collection. It enters no verdict. F1 stays
  the selected 0.37 option.
- **No guarantee is added (rule 3).** The defect class cannot be measured
  in agent output without an agent run, so rule 3's hold branch applies from
  the start: the comparison is an experimental flag, off by default, that
  gates nothing and is not added to the proof-claim packet, whatever the
  wave finds. Leaving experimental status needs a later registered
  measurement and a maintainer decision.
- **Not authorised.** A measured agent arm, spend, outreach, pilot work, a
  release, or a comparative claim on the public surface. The pilot hold,
  the 0.38 and 0.39 holds and the 0.36 exit criteria are unchanged.
  Engineering still cannot close 0.36.

**Pilot-entry observation amendment (2026-12-24).** At the maintainer's
explicit direction in the 0.36 execution session, remove the 14-day
observation block. There is no minimum consecutive-day count or post-freeze
waiting period for pilot entry. The
[release policy](../release-policy.md#soundness-sweep-gate) retains healthy
scheduled evidence for the pilot's compiler/packet and fresh immutable
candidate readiness under #1704. Findings, failed controls and invalid or
missing evidence still block entry. This changes only the calendar gate:
external consent, independent obligation/acceptance ownership, compatibility,
deployment and recovery remain required. It does not change release
proof-claim requirements, authorize a release or lift another milestone's
prerequisites. No issue is moved or displaced.

**Agent-operated integration amendment (2026-12-25).** Agent-prepared from
the maintainer's direction in the 0.36 execution session: "please adjust plan
to allow an agent to complete the work", following the agreed framing of
agent-operated integration under human-governed acceptance. This is a change
of scope, not a finding that the original external-pilot criteria were met.
It takes effect on maintainer merge of this amendment. It supersedes the
external recruitment and consent prerequisites for #1697 and #1701 to #1707,
and the held-capacity restriction in the second engineering entry above.
External adoption validation is deferred; outcome F/F1, contact counts and
the original external-pilot record remain unchanged.

**Outcome.** A separate coding agent can integrate, build, modify, diagnose,
deploy and recover a useful Calor component inside an existing application
without the original implementation agent's private context. Report this as
**agent-to-agent maintainability evidence, non-independent**, not external
adoption, human-independent operation or a measured language advantage.

**Roles and authority.** The coordinating agent may select a component,
prepare the baseline and execute reversible engineering under the defaults
below. A fresh-context integration agent uses the published instructions,
source and recorded handoff, not the implementation agent's conversation.
The project owner retains authority over public obligations, acceptance tests,
budgets and approval records. Another agent can prepare or review those inputs
but cannot supply human approval. Existing owner-approved inputs may be reused;
new or changed governed inputs require the actual owner's revision-specific
approval under #1702. Candidate discovery and baseline work do not wait for
that approval; provisional results cannot be called accepted. This delegation
does not authorize access to another repository, production deployment,
spend, signing credentials or repository-setting changes.

**Execution defaults and issue acceptance.** These changes replace only the
external-participant and author-unavailability requirements in the child
issues; their technical evidence and dependencies remain required.

| Issue | Agent-executable scope and evidence needed to close |
|---|---|
| #1701 | Select one real component in an existing application within an already authorized checkout, including an existing developer tool if it has a genuine use. Do not create a toy solely to obtain proofs. Record the API, bounded useful improvement, maintained-source ownership, compatibility promise and pinned edition, supported forms and gaps, representative inputs, target matrix, current costs, and an executed clean baseline with exact source/toolchain/artifact identities. Record who controls acceptance inputs and their approval status; keep held-out checks outside the implementation agent's write authority. Replace recruitment/consent with the agent role and access/handoff record. Close only when the selection package and required owner sign-off exist. |
| #1702 | Apply the delivered classifier and locked-head controls to the selected component. Keep obligation, acceptance and budget changes separate from implementation, with actual owner authorization for each governed revision. A second agent's review is not a signature or an owner approval. |
| #1703 | Run the delivered inventory and artifact-evidence capture on the actual component and final installed bytes. Keep the exact proven/tested/assumed/unknown/unchecked scope, dependencies, build settings and retained failures. Engineering fixtures are not the component inventory. |
| #1704 | Run the existing readiness controls against that immutable candidate using protected plans, tests and runner. Require the planned executions and rejection controls, no missing/skipped results, and retained failed attempts. Agent role separation alone does not secure these inputs. |
| #1705 | A fresh-context integration agent installs, builds, invokes, tests and deploys the component from published instructions. Use an existing authorized local target by default; run actual installation/invocation rather than only `publish`. Claim only targets actually exercised. Preserve clean/incremental identity checks and compile/runtime diagnostic demonstrations. |
| #1706 | An implementation agent delivers the selected useful improvement under #1702. Run protected representative and held-out checks, equivalent baseline/result configurations, artifact-linked readiness, and measured costs and interventions. The actual owner accepts the result against the approved criteria; failure or a relaxed target is not completion. Performance is required only when selected as the improvement, not as an assumed advantage. |
| #1707 | A fresh-context recovery agent handles a realistic incident without contacting the original implementation agent. A separate scenario preparer supplies the incident/reproducer and records assistance. Exercise Calor repair, the guarded emergency C# fork and reconciliation, with accurate replacement-artifact evidence, transcript and timing. Label this authoring-agent-unavailable recovery, not recovery with all coding agents unavailable. Human-only recovery and external recovery are deferred. |

Select and document the component before adding component-specific tooling.
Reuse #1702 to #1704, Calor.Sdk/Calor.Tasks and the existing first-run path.
Start #1705 development after #1701 selection; final acceptance still needs
approved scope and #1703/#1704 evidence. Publish a small reproducible handoff
with exact commands and permitted assistance, log every author intervention,
and repair onboarding gaps before repeating the fresh-context exercise.
No outside participant or invented deployment target is needed to start.
Missing protected control or an unavailable owner approval remains an explicit
acceptance blocker, not permission for the implementation agent to self-approve.

**Integration entry criteria** (all required before acceptance)

- #1701 records the selected real component, executed baseline, role/access handoff and required owner-approved scope. External recruitment and a #1833 consent entry are not prerequisites for this agent-operated scope.
- #1694 closed with a disposition for every failure, no open issue carries the soundness-sweep label, and healthy scheduled sweep evidence covers the component's compiler and registered packet, with fresh candidate readiness under #1704. No consecutive-day minimum or post-freeze waiting period applies.
- Edition in force with the written compatibility promise: declared (#1805, or #1846 after a 0.32 deferral), re-affirmed (#1846), and the #1084 marker in the compiler release the component pins.

**Exit criteria**

- The agent-operated integration, accepted useful improvement and authoring-agent-unavailable recovery meet #1697 and #1701 to #1707 under the amendment above. Post the exact component/artifact identities, inventory, acceptance results, commands, handoff, interventions, costs, recovery transcript and limitations on the epic and in the existing evidence ledger. Engineering alone cannot close #1697 or satisfy this product exit.
- Explicitly record external adoption and human-only recovery as deferred, not satisfied. This exit supplies no independent tasks or positive demand verdict for 0.37 to 0.39. #1866 and its existing gates remain unchanged. Milestone closure still follows the release-policy close-out requirements; this amendment authorizes no Calor NuGet/GitHub release or waiver of an earlier milestone's prerequisites.

### 0.37

**Entry criteria**

- #1697 closed on its exit record (0.36 pilot acceptance), or the fallback scope from the plan of record.
- #1702 landed, or no task is counted as effect-boundary evidence.
- Seeded-defect replication result recorded as an input.

**Exit criteria**

- The language investment verdict published, or the #1867 decline recorded, or the fallback disposition recorded, as #1698 defines.

### 0.38

**Entry criteria**

- 0.37 verdict published and positive for the task class in question.

**Exit criteria**

- One of the three exit records #1699 defines is posted (decision published; stop or redirect; budget declined). A milestone that was never entered has no exit record and stays held.

### 0.39

**Entry criteria**

- 0.37 verdict positive; pilot continuing.

**Exit criteria**

- The selected capability delivered, or an investment decision or stop recorded, as #1700 defines.

### Milestone edges

- 0.31 → 0.32: the first 0.31 exit criterion met as option B defines it: #1605 Stage 1 published on 0.30 against a concurrent C# arm on the same pinned model, `claude-opus-5-5` (an arm is one side of a comparison: the same tasks done in one language under one setup), with all 20 cells (four arms on five pairs) at 10 valid runs. An incomplete or aborted run does not satisfy this edge, and results and registration count as evidence only once the later dated activation entry and the other prerequisites in [Evaluation status in 0.31](#evaluation-status-in-031) are merged. Soundness sweep green on the registered 0.30 packet for the 0.31 run count (#1783). The #1782 baseline recorded, and the corpus report job (#1779) running before #1802, #1784 and #1800 start.
- #1605 Stage 2 → #1823 (the `calor init` delivery default): Stage 2 is not run under option B, so it must be recorded on #1605 as not run before #1823 is decided; #1823 then takes its not-run branch ("not measured, default unchanged"). Stage 2 and the end-to-end leg do not hold the 0.31 release.
- 0.32 → 0.33: edition declared or its deferral recorded (#1805); #1823 decided.
- 0.33 → 0.34: #1647 closed (the 0.32 → 0.34 edge until 2026-12-10).
- 0.33 → 0.34 and 0.36: adopter checkpoint recorded (#1833, which follows #1777), or its default line "not decided, treated as the fallback outcome until changed". 0.34 runs at the scope section 4 gives if the fallback applies. The December 25 amendment permits 0.36 agent-operated selection and baseline work without external consent; the original external pilot still requires it.
- 0.31 and 0.32 → 0.35: immutable baseline compiler and actual soundness history recorded on #1662; seeded-defect replication published or declined (#1810), with its registered consequence for 0.35 applied (#1816). The complete immutable before measurement still precedes every proof-affecting merge. The December 21 exception removes only the two calendar waits for 0.35.0, not the scheduled release-commit sweep.
- 0.34 → 0.35: the pilot-independent half of #1702 merged on `main`, or its slip recorded on #1702. On a slip, the strict rule of #1868 compares frozen contracts with `--weakening-check` as rule 7 of the depth plan's §4 wrote it, and the 0.35 reading states that limit: one top-level function per call, no effect rows, no members.
- 0.36 pilot entry also needs #1694 closed with a disposition for every failure, no open issue carrying the `soundness-sweep` label, healthy scheduled sweep evidence for the pilot's compiler and registered packet with fresh candidate readiness under #1704 (no calendar minimum under the December 24 amendment), and the edition in force as #1697 criterion 3 defines it (declared by #1805 or #1846, re-affirmed by #1846, and the #1084 marker in the compiler release the pilot pins).
- 0.36 → 0.37: #1697 closed on its exit record, or the fallback scope of section 4; #1702 landed (defined in section 4), or no task counted as effect-boundary evidence; the replication result recorded as an input (#1810).
- 0.37 → 0.38: a published positive verdict for the task class from the full comparison, with a `proceed` or `narrow` decision (#1699).
- 0.37 → 0.39: a published positive verdict for a task class from the full comparison, and the pilot continuing (#1700). 0.39 does not wait for 0.38.

### Cross-milestone issue dependencies

One line per cross-milestone `depends_on` reference in the [filed registry](roadmap-0.31-0.39/issues.json). The left-hand issue is the prerequisite, not its dependent.

| Prerequisite | Dependent |
|---|---|
| #1605 (0.31) | #1645 (0.32) |
| #1782 (0.31) | #1647 (0.32) |
| #1779 (0.31) | #1647 (0.32) |
| #1605 (0.31) | #1790 (0.32) |
| #1605 (0.31) | #1788 (0.32) |
| #1782 (0.31) | #1789 (0.32) |
| #1766 (0.31) | #1789 (0.32) |
| #1779 (0.31) | #1746 (0.32) |
| #1779 (0.31) | #1784 (0.32) |
| #1770 (0.31) | #1785 (0.32) |
| #1605 (0.31) | #1800 (0.32) |
| #1779 (0.31) | #1800 (0.32) |
| #1763 (0.31) | #1803 (0.32) |
| #1778 (0.31) | #1807 (0.32) |
| #1766 (0.31) | #1807 (0.32) |
| #1736 (0.31) | #1807 (0.32) |
| #1779 (0.31) | #1802 (0.32) |
| #1772 (0.31) | #1798 (0.32) |
| #1745 (0.31) | #1798 (0.32) |
| #1766 (0.31) | #1815 (0.32) |
| #1764 (0.31) | #1815 (0.32) |
| #1605 (0.31) | #1816 (0.32) |
| #1605 (0.31) | #1823 (0.32) |
| #1773 (0.31) | #1823 (0.32) |
| #1605 (0.31) | #1824 (0.32) |
| #1745 (0.31) | #1734 (0.32) |
| #1823 (0.32) | #1650 (0.33) |
| #1809 (0.32) | #1650 (0.33) |
| #1799 (0.32) | #1650 (0.33) |
| #1773 (0.31) | #1650 (0.33) |
| #1605 (0.31) | #1651 (0.33) |
| #1815 (0.32) | #1651 (0.33) |
| #1820 (0.32) | #1651 (0.33) |
| #1760 (0.31) | #1811 (0.33) |
| #1802 (0.32) | #1811 (0.33) |
| #1820 (0.32) | #1652 (0.33) |
| #1815 (0.32) | #1827 (0.33) |
| #1605 (0.31) | #1832 (0.33) |
| #1809 (0.32) | #1825 (0.33) |
| #1818 (0.32) | #1836 (0.33) |
| #1802 (0.32) | #1841 (0.33) |
| #1731 (0.32) | #1841 (0.33) |
| #1798 (0.32) | #1841 (0.33) |
| #1745 (0.31) | #1835 (0.33) |
| #1760 (0.31) | #1835 (0.33) |
| #1773 (0.31) | #1835 (0.33) |
| #1823 (0.32) | #1835 (0.33) |
| #1765 (0.31) | #1839 (0.33) |
| #1763 (0.31) | #1839 (0.33) |
| #1777 (0.31) | #1833 (0.33) |
| #1765 (0.31) | #1833 (0.33) |
| #1805 (0.32) | #1846 (0.33) |
| #1779 (0.31) | #1659 (0.34) |
| #1647 (0.32) | #1844 (0.34) |
| #1746 (0.32) | #1844 (0.34) |
| #1779 (0.31) | #1848 (0.34) |
| #1647 (0.32) | #1848 (0.34) |
| #1779 (0.31) | #1834 (0.34) |
| #1647 (0.32) | #1854 (0.34) |
| #1647 (0.32) | #1859 (0.34) |
| #1638 (0.31) | #1643 (0.34) |
| #1797 (0.32) | #1643 (0.34) |
| #1639 (0.31) | #1640 (0.34) |
| #1749 (0.31) | #1641 (0.34) |
| #1639 (0.31) | #1641 (0.34) |
| #1605 (0.31) | #1642 (0.34) |
| #1810 (0.32) | #1642 (0.34) |
| #1645 (0.32) | #1642 (0.34) |
| #1831 (0.33) | #1642 (0.34) |
| #1811 (0.33) | #1642 (0.34) |
| #1835 (0.33) | #1642 (0.34) |
| #1639 (0.31) | #1855 (0.34) |
| #1638 (0.31) | #1856 (0.34) |
| #1783 (0.31) | #1662 (0.35) |
| #1778 (0.31) | #1662 (0.35) |
| #1807 (0.32) | #1662 (0.35) |
| #1816 (0.32) | #1662 (0.35) |
| #1779 (0.31) | #1853 (0.35) |
| #1800 (0.32) | #1868 (0.35) |
| #1800 (0.32) | #1864 (0.35) |
| #1847 (0.34) | #1849 (0.35) |
| #1848 (0.34) | #1860 (0.35) |
| #1847 (0.34) | #1866 (0.35) |
| #1848 (0.34) | #1866 (0.35) |
| #1735 (0.32) | #1866 (0.35) |
| #1647 (0.32) | #1866 (0.35) |
| #1816 (0.32) | #1866 (0.35) |
| #1795 (0.32) | #1866 (0.35) |
| #1800 (0.32) | #1869 (0.35) |
| #1816 (0.32) | #1869 (0.35) |
| #1800 (0.32) | #1871 (0.35) |
| #1816 (0.32) | #1871 (0.35) |
| #1842 (0.34) | #1870 (0.35) |
| #1816 (0.32) | #1870 (0.35) |
| #1833 (0.33) | #1697 (0.36) |
| #1694 (0.31) | #1697 (0.36) |
| #1805 (0.32) | #1697 (0.36) |
| #1783 (0.31) | #1697 (0.36) |
| #1846 (0.33) | #1697 (0.36) |
| #1084 (0.32) | #1697 (0.36) |
| #1791 (0.31) | #1701 (0.36) |
| #1833 (0.33) | #1701 (0.36) |
| #1805 (0.32) | #1701 (0.36) |
| #1853 (0.35) | #1703 (0.36) |
| #1694 (0.31) | #1704 (0.36) |
| #1639 (0.31) | #1705 (0.36) |
| #1640 (0.34) | #1705 (0.36) |
| #1641 (0.34) | #1705 (0.36) |
| #1650 (0.33) | #1705 (0.36) |
| #1651 (0.33) | #1705 (0.36) |
| #1652 (0.33) | #1705 (0.36) |
| #1855 (0.34) | #1705 (0.36) |
| #1697 (0.36) | #1698 (0.37) |
| #1833 (0.33) | #1698 (0.37) |
| #1702 (0.36) | #1698 (0.37) |
| #1810 (0.32) | #1698 (0.37) |
| #1648 (0.31) | #1708 (0.37) |
| #1791 (0.31) | #1708 (0.37) |
| #1802 (0.32) | #1708 (0.37) |
| #1701 (0.36) | #1708 (0.37) |
| #1706 (0.36) | #1708 (0.37) |
| #1707 (0.36) | #1708 (0.37) |
| #1651 (0.33) | #1709 (0.37) |
| #1703 (0.36) | #1709 (0.37) |
| #1813 (0.32) | #1709 (0.37) |
| #1830 (0.33) | #1709 (0.37) |
| #1827 (0.33) | #1710 (0.37) |
| #1830 (0.33) | #1710 (0.37) |
| #1651 (0.33) | #1710 (0.37) |
| #1815 (0.32) | #1710 (0.37) |
| #1648 (0.31) | #1711 (0.37) |
| #1731 (0.32) | #1711 (0.37) |
| #1702 (0.36) | #1711 (0.37) |
| #1697 (0.36) | #1712 (0.37) |
| #1786 (0.31) | #1865 (0.37) |
| #1777 (0.31) | #1857 (0.37) |
| #1786 (0.31) | #1867 (0.37) |
| #1698 (0.37) | #1699 (0.38) |
| #1712 (0.37) | #1699 (0.38) |
| #1833 (0.33) | #1699 (0.38) |
| #1867 (0.37) | #1699 (0.38) |
| #1712 (0.37) | #1713 (0.38) |
| #1702 (0.36) | #1713 (0.38) |
| #1708 (0.37) | #1713 (0.38) |
| #1709 (0.37) | #1713 (0.38) |
| #1710 (0.37) | #1713 (0.38) |
| #1711 (0.37) | #1713 (0.38) |
| #1710 (0.37) | #1714 (0.38) |
| #1702 (0.36) | #1715 (0.38) |
| #1703 (0.36) | #1715 (0.38) |
| #1704 (0.36) | #1715 (0.38) |
| #1711 (0.37) | #1716 (0.38) |
| #1707 (0.36) | #1716 (0.38) |
| #1712 (0.37) | #1717 (0.38) |
| #1698 (0.37) | #1700 (0.39) |
| #1712 (0.37) | #1700 (0.39) |
| #1697 (0.36) | #1700 (0.39) |
| #1833 (0.33) | #1700 (0.39) |
| #1867 (0.37) | #1700 (0.39) |
| #1712 (0.37) | #1718 (0.39) |
| #1697 (0.36) | #1718 (0.39) |

Under the fallback, edges from #1702, #1703 and #1704 into 0.37 require their pilot-independent parts on `main`. For #1697, #1701, #1706 and #1707 the fallback scope replaces pilot findings; a held issue need not close.

### Evaluation status in 0.31

On 2026-12-03 the maintainer [selected option B for #1770](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7384817334), superseding the [2026-12-01 option-D/no-run decision](https://github.com/juanmicrosoft/calor/issues/1770#issuecomment-7323638484). Option D no longer applies, and no row below reads "no paid run authorised". The spend record and registration, owned by [#1905](https://github.com/juanmicrosoft/calor/pull/1905), must carry these readings; where any record differs, the dated #1770 comment governs.

- **Authorised.** #1605 Stage 1 only: four arms (A, B′, B, C#), five registered pairs, 10 valid runs per cell (20 cells, 200 valid runs). One pinned model, `claude-opus-5-5`. macOS with Seatbelt isolation. Subscription quota only: zero API-billed runs, and usage credits are never enabled or used, not even as a fallback.
- **Not authorised.** Stage 2 (the delivery variants and the MCP comparison), the end-to-end leg, the #1645 re-run (#1816 Part B), any API-billed run, and any run beyond the 200 valid runs. Stage 2 is not run and stays unmeasured.
- **Ceiling.** The $800 Stage 1 ceiling is API-price-equivalent telemetry (each run's `total_cost_usd`). It is not actual spend and not permission to incur $800 in charges.
- **Stops.** Stop when realised telemetry reaches 90% of the ceiling ($720) with cells still incomplete; when the registered two-run cost projection (the first two valid runs of every cell, extrapolated to 10) exceeds the ceiling; or when any individual run's estimate exceeds $20. Pause on an authentication failure or a subscription usage limit, and do not enable paid usage credits. Continuing after a stop needs a new dated maintainer entry.
- **Authorisation only; not executable or evidence yet.** The 2026-12-03 choice authorises a run. It does not make the design or registration executable. Until a later dated activation entry is merged (#1905 plans it as `A-1.13.1`; the number follows whatever merges), the revised Annex A design, the registration and the spend record are not executable, and no Opus 5.5 run is evaluation evidence. That entry comes only after all of these are done: the rubric is complete; the harness and billing guards are merged; the exact execution pins are merged; the full no-provider null preflight passes; and the mandatory harness and telemetry changes are merged. #1770 also requires that no live epoch has a `pins.json` `startedAt` earlier than the design-entry merge or the spend-record date. The registration is not effective evidence until the registered run has completed.
- **Incomplete or aborted runs.** A run that hits a stop trigger, is paused and not finished, or ends with any cell under 10 valid runs does not satisfy the first 0.31 exit criterion. Incomplete runs do not satisfy the gate, and the rows below that wait for Stage 1 then stay unmeasured.

An unmeasured item has no result: it is not a zero, a null or negative result, a pass, evidence of equivalence, or a reason to change a default.

This plan does not dispatch a run, change Annex A (the revised design entry is a separate append-only change with its own `A-1.N`), adopt the separate adopter fallback below, or mark #1766 skipped. Under option B, #1770 closes #1767 and #1824 as not planned with the record linked, and Stage 2 is recorded as not run on #1605. Those are issue actions that require separate maintainer action.

*Waits for Stage 1* means the reading is taken only from the completed, published Stage 1 run, once the activation entry and the other prerequisites above are merged. Until then, and if the run is incomplete or aborted, the row reads "not measured" and the branch its body gives for a missing #1605 result applies.

| Row | Reading under option B |
|---|---|
| #1605 | Stage 1 authorised, not yet run. Stage 2 and the end-to-end leg not run. |
| #1645 steps 1, 4 and 5 | Waits for Stage 1 |
| #1790 | Waits for Stage 1 |
| #1788 | Waits for Stage 1 (agent-hit input) |
| #1785, its #1605 input (C#-habit count, item 9) | Waits for Stage 1 |
| #1800, its #1605 input (base rates, item 8) | Waits for Stage 1. The hold branch is expected: #1770 item 8 reads all three classes "not measurable" on five pairs. |
| #1802 part 2 | Waits for Stage 1 |
| #1816 and #1832, cost recomputation | Waits for Stage 1. Figures are API-price-equivalent telemetry, not spend. |
| #1651, #1832 (other agents) | Waits for Stage 1. A Claude Code result on 0.30 exists only after a completed run. |
| Scorecard: "Cost per accepted task" | Waits for Stage 1. Until then, not measured on 0.30; pre-0.30 figures stand, labelled as such. |
| #1766, the arm-A part | Runs under option B, because arm A is in Stage 1. |
| #1816 Part B (the #1645 re-run) | Not authorised by the 2026-12-03 decision |
| #1823 (delivery rule, item 10) | Stage 2, not run: "not measured, default unchanged". Recorded not run before #1823 is decided. |
| #1824 (MCP rule, item 11) | Stage 2, not run: "not measured, default unchanged" |
| Scorecard: "A reference the agent already knows" | Stage 2, not run: delivery variants not measured |
| #1767 | Stage 2 only, not exercised. Closing it as not planned is an issue action, not done here. |

## 3. Capability scorecard

Baseline: the filed 0.30 snapshot `bc80daeb`, not pending 0.31 PRs. Compiler paths below are relative to `src/Calor.Compiler/`. These are capabilities and evidence gaps, not a Calor-versus-Rust benchmark.

| Capability | Calor at the 0.30 release | Addressed by |
|---|---|---|
| Whole bug classes rejected at build | Null at three boundaries (binding, return, argument), for `string` values by the diagnostics' own documentation (Calor0272–0274, `Diagnostics/Diagnostic.cs:367-411`); effects; refinements. `match` exhaustiveness is checked for `bool` and union types only (`Analysis/PatternChecker.cs:258-263`), and no 0.30 source form declares a union (`Migration/CalorEmitter.cs:2837-2839`). No disposal check (none among the six checkers in `Analysis/BugPatterns/Patterns/`). | #1800 (0.32), #1643 (0.34), epic #1872 (0.35) |
| Diagnostics that carry a fix | 5 sites build a fix marked safe to apply (`Formatting/CalorFormatter.cs:441`, `:481`; `Parsing/Parser.cs:621`; `Parsing/Lexer.cs:398`, `:407`, the two lexer sites conditionally) against 248 diagnostic codes (`grep -c '= "Calor[0-9]' Diagnostics/Diagnostic.cs`) | #1645, #1790 (0.32) |
| Tests written in the language | None. `calor test` and `calor check` run `tests/*.cs` xUnit files (`Commands/TestCommand.cs:19-21`), and the write hook that `calor init` installs blocks every `.cs` file except `*.g.cs` and files under `obj/` (`Commands/HookCommand.cs:283-312`) | #1809 (0.32), #1825 (0.33) |
| One command that builds, tests and checks | `calor check` (`Commands/TestCommand.cs:65`). Measured in `bench/phase0-agent-native/latency/ml1-004/`: on the 106-file fixture a run after a one-file edit takes 68.7 s, 65.0 s of it in-process compile and verification (budget 1 s, over) | #1818 (0.32), #1836 (0.33) |
| Fast warm feedback | Measured on 0.30 syntax in `bench/phase0-agent-native/latency/ml1-004/` (#1818): MCP write P50 30 ms, P99 125 ms (within PP-L1); `dotnet build` task time after a one-file body edit 5.9–19.0 s (budget 1 s, over); `calor watch` not measurable (71 files per rebuild). Budgets in `eng/latency-budgets.json`. The index build is about 8–15x its 0.29 cost (`eng/performance-baselines.json`, `performance-suite-seconds.noisePolicy`) | #1738 (0.31), #1818 (0.32), #1836 (0.33) |
| A run that fails unless contracts are proven | None. `calor verify` exits 0 on unknown, timeout and unsupported (`Commands/VerifyCommand.cs:150-154`); obligation verification has no CLI surface. | #1868 (0.35) |
| A check that fails when a change alters what a function promises | None. `calor verify --weakening-check` compares two files, one top-level function per call, and returns 0 whatever it finds (`Commands/VerifyCommand.cs:725-1006`). The fix offered with an undeclared-effect error adds the effect to the row (`Effects/EffectEnforcementPass.cs:1068-1094`). No command compares two revisions. | #1702, pilot-independent half (0.34) |
| A stable language | None. 0.30 was a no-compatibility rewrite with no rewriter (`CHANGELOG.md:35-37`) | #1805 (0.32) |
| A reference the agent already knows | No training prior. The primer is an MCP resource, `calor://primer` (`Mcp/McpMessageHandler.cs:126`). Stage 2 delivery variants are not run and not measured; default unchanged (option B, 2026-12-03). 0.33: the example bank (#1835) serves 104 compiler-checked programs through `calor_help`, 16 of them whole-task programs; its effect on agents is not measured. | #1605 stage 2 (0.31), #1823 (0.32), #1835 (0.33) |
| Cost per accepted task | Not measured on 0.30 until the registered Stage 1 run completes (option B, 2026-12-03); until then pre-0.30 figures stand, labelled as such. Stage 1 cost is API-price-equivalent telemetry, not spend. Rust (#1831, 0.33): one cost-distance reading on two green-field tasks with one agent and one model. Rust against C# is mixed; Calor costs more than Rust on both tasks ([report](../../bench/phase0-agent-native/epochs/rust-b1-033/REPORT.md)). It is not a benefit test. | #1605 (0.31), #1831 (0.33) |

### Scorecard at 0.36.0

Release commit `92b1add72ffa61485d346a8a7cfe8d38366038f4`. Latency was measured at `f6f322a91`, which has the
same compiler source except for the version. [Component exit and release health](0.36-close-out.md) give the limits.

| Capability | At 0.36.0 | Last measured |
|---|---|---|
| Whole bug classes rejected at build | No new default check. Taint warnings gained precision and three wrong-output defects were fixed (#1858, #2262, #2266, #2270). | Base rates in agent output not measured since 0.30. |
| Diagnostics that carry a fix | No new synthesized repair. | Release code reading. Agent use of fixes not measured since 0.30. |
| Tests written in the language | Unchanged: `calor test` and `calor check` run Calor and C# tests. | Available since 0.33; agent uptake not measured since introduction. |
| One command that builds, tests and checks | Warm `calor check` compile segment: 3,808 ms, over the 1,000 ms budget (#1836). | [Scheduled latency run](https://github.com/juanmicrosoft/calor/actions/runs/52548619057), not the release commit. |
| Fast warm feedback | `CompileCalor` edits a/b/c: 779/825/799 ms. MCP write P50/P99: 38/114.71 ms. | Same run. Watch rebuilt 71 files after one edit; no one-file result since the 0.30 baseline. |
| A run that fails unless contracts are proven | Unchanged: `calor verify --obligations --strict`. | Strict admission not remeasured since 0.35: 0/22 complete kernel inputs. |
| A check that fails when a change alters what a function promises | [Base-policy checks](../cli/classify-change.md) were used on one component. Verifying that a change preserves behaviour is not built. | [Component record](0.36-close-out.md#component-exit-record-1697), no locked effect policy. External deployment not measured since introduction in 0.34. |
| A stable language | Edition 2026 and its [compatibility promise](../semantics/editions.md) remain in force. | Declared in 0.33; release code reading. |
| A reference the agent already knows | Generated reference and example bank; no measured training prior. | Delivery variants unmeasured since 0.31; bank effect unmeasured since 0.33. |
| Cost per accepted task | No new agent comparison. Component billing was not measured. | Not remeasured since 0.33 on 0.30 syntax; [sizing refresh](0.37-sizing-and-budget-request.md#7-refresh-log). |

### Scorecard at 0.35.0

At `8f992a6179ba8e25f33307f9c940fc461d0d87c6`, [proof yield and release health](0.35-close-out.md)
show no corpus proof gain. [0.36 pilot entry](0.35-close-out.md#036-entry) is not met.

| Capability | At 0.35.0 | Last measured |
|---|---|---|
| Whole bug classes rejected at build | No new default null, enum or disposal check. [Four null gaps](0.35-null-gap-decision.md) lack a measurable base rate. | Archive review in 0.35; no new eligible agent sample since the 0.30 runs. |
| Diagnostics that carry a fix | Written-loop diagnostics distinguish entry from preservation; no synthesized repair. | Release code reading. Agent use of fixes not measured since 0.30. |
| Tests written in the language | `calor test` and `calor check` run Calor and C# tests. | Available since 0.33; agent uptake not measured since introduction. |
| One command that builds, tests and checks | Warm `calor check` compile segment: 3,875 ms, over the 1,000 ms budget (#1836). | [Release-commit latency job](https://github.com/juanmicrosoft/calor/actions/runs/51078768930/job/157718071401) |
| Fast warm feedback | `CompileCalor` edits a/b/c: 818/777/706 ms. MCP write P50/P99: 39/122.97 ms. | Same release job. Watch did not produce a one-file rebuild; no comparable result since the 0.30 baseline. |
| A run that fails unless contracts are proven | `calor verify --obligations --strict` requires complete normal-return evidence, not termination. | [0.35 release](0.35-verified-core-admission.md): 0/22 complete kernel inputs. |
| A check that fails when a change alters what a function promises | [Base-policy checks](../cli/classify-change.md) support locked inputs. The yield run used no policy. | #2163 demonstrations in 0.35; pilot deployment not measured since introduction in 0.34. |
| A stable language | Edition 2026 and its [compatibility promise](../semantics/editions.md) remain in force. | Declared in 0.33; release code reading. |
| A reference the agent already knows | Generated reference and example bank; no measured training prior. | Delivery variants unmeasured since 0.31; bank effect unmeasured since 0.33. |
| Cost per accepted task | No new agent comparison. Static proof counts are not task costs. | Not remeasured since 0.33 on 0.30 syntax; [sizing refresh](0.37-sizing-and-budget-request.md#7-refresh-log). |

### Scorecard at 0.33.0

Release commit `2ce70771dedde565128198e1b0c9dbbd8e1515d8` (#2111). Code readings are at that commit. "Last measured" names the newest published measurement and its commit; a row that no run measures says since which version.

| Capability | At 0.33.0 | Last measured |
|---|---|---|
| Whole bug classes rejected at build | Unchanged from 0.30: null at three boundaries for `string` values, effects, refinements; `match` exhaustiveness for `bool` and union types only; no disposal check (the six files in `Analysis/BugPatterns/Patterns/`). The 0.32 window decided every #1800 row as opt-in, a warning or not landed (`docs/design/0.32-breaking-window.md:90-93`). The union spelling is decided (#1797) but not implemented (#1643, 0.34). | Defect-class base rates in agent output: not measured since 0.30. Not measurable in Stage 1 (0 opportunities) or the #1645 re-run (29 valid Calor runs, floor 30). |
| Diagnostics that carry a fix | 8 sites build a fix marked safe to apply (`Formatting/CalorFormatter.cs:445`, `:485`; `Parsing/Parser.cs:447`, `:463`, `:531`, `:740`; `Parsing/Lexer.cs:406`, `:415`), five of them conditionally, against 257 diagnostic codes. #1790 added fixes for the diagnostics agents hit. | Code reading at the release commit. Fix use by agents: not measured since 0.30. |
| Tests written in the language | `calor test` and `calor check` run `tests/*.calr` xUnit tests as well as `tests/*.cs` (#1825, #2094; `Commands/TestCommand.cs:35-47`). The write hook allows `.calr` files and C# files under `tests/` (`Commands/HookCommand.cs:280-306`). | CI tests of #2094; 0.33 exit criterion met. |
| One command that builds, tests and checks | `calor check`. On the 106-file fixture after a one-file edit, its in-process compile segment takes 2,887 ms (median of five) (budget 1 s, over; owner #1836, moved to 0.34). | `performance.yml` [run 49302899097](https://github.com/juanmicrosoft/calor/actions/runs/49302899097) at the release commit. |
| Fast warm feedback | MCP write P50 22.0 ms, P99 99.0 ms (within PP-L1). `CompileCalor` task time after a one-file body edit 873, 748 and 754 ms for edits (a), (b) and (c) (budget 1 s, within since #2064). `calor watch` not measurable (71 files per rebuild). | `performance.yml` [run 49302899097](https://github.com/juanmicrosoft/calor/actions/runs/49302899097) at the release commit. |
| A run that fails unless contracts are proven | Unchanged: none. `calor verify` exits 0 on unknown, timeout and unsupported (`Commands/VerifyCommand.cs:150-154`). | Code reading; #1868 (0.35). |
| A check that fails when a change alters what a function promises | Unchanged: none. `calor verify --weakening-check` compares two files and exits 0. | Code reading; #1702 pilot-independent half due in 0.34. |
| A stable language | First edition `2026` declared on the agent's default in the #1846 record (`docs/plans/0.33-edition-reaffirmation.md`, #2105). The promise is in `docs/semantics/editions.md`; the compiler accepts `edition 2026` (`SemanticsVersion.cs:242`), and an unmarked module is the first edition. In force from 0.33.0. | Record of 2026-12-14. |
| A reference the agent already knows | No training prior. The example bank (#1835) serves 104 compiler-checked programs through `calor_help`. `calor init` writes per-agent files from one reference (#1650). | Effect of the bank on agents: not measured since it shipped in 0.33. Delivery variants: not measured since 0.31 (Stage 2 not run). |
| Cost per accepted task | Stage 1 on 0.30: Calor's API-price-equivalent cost ratio to C# has its whole 90% interval above 1 on the registered pool. #1645 re-run: Calor/C# 1.510 [1.468, 1.557] on the green-field pool; every regressed pair recovered against v0.29. Rust (#1831): Calor costs about twice Rust on both tasks. Codex not measured (#1811). | `rerun-1645-033` at `7ab96421d` and `rust-b1-033` at `b79971693` (0.33 epochs, `claude-opus-5-5`); not at the release commit. |

### Scorecard at 0.34.0

Release [`d839bb2ce`](https://github.com/juanmicrosoft/calor/releases/tag/v0.34.0) (#2158), 2026-12-17.
The [final project-mode report](https://github.com/juanmicrosoft/calor/actions/runs/49989397986)
measured `df436f725`, the release parent. The release changed only version metadata,
notes and website files. This is not a second measurement at the tag.
Native files: MediatR 23/33, Serilog 68/110, FluentValidation 62/140. Six files
moved from partial to native since 0.33; none newly required whole-file preservation.
The [coverage record](0.34-native-coverage.md) has 7 native rows and 67 preserved with reasons.

| Capability | At 0.34.0 | Last measured |
|---|---|---|
| Whole bug classes rejected at build | Adds missing-case diagnostics for declared unions (#2155). Native conversion of C# unions and closed hierarchies still needs .NET 11 hosts. No disposal checker. | Agent defect-class base rates not measured since 0.30; [disposal sample](../design/disposal-check-spike.md) had no eligible runs. |
| Diagnostics that carry a fix | `Calor1013` warns about stale preserved `using` declarations; rerun migration on the original source. It does not apply a patch. | Code reading at release. Agent use of fixes not measured since 0.30. |
| Tests written in the language | `calor test` and `calor check` still run Calor and C# tests. | Shipped in 0.33 (#2094); no new agent measurement in 0.34. |
| One command that builds, tests and checks | Warm `calor check` compile segment: 3,309 ms on 106 files, over the unchanged 1 s budget (#1836). | [Hosted run at `381e936e7`](https://github.com/juanmicrosoft/calor/actions/runs/49857685665/job/153633741945), not the tag. |
| Fast warm feedback | `CompileCalor` edits (a), (b), (c): 709, 743, 756 ms, each within 1 s. | Same hosted run. No new release-commit MCP or watch measurement since 0.33. |
| A run that fails unless contracts are proven | Still absent: `calor verify` permits unknown results. | Release code reading; #1868 remains open. |
| A check that fails when a change alters what a function promises | [Change-only classifier](../cli/classify-change.md) shipped. It reports `trustRoots: unlocked`; it does not certify the entire head. | #2128 demonstrations. No pilot deployment. |
| A stable language | Edition 2026 continues. The [release notes](../../CHANGELOG.md#0340---2026-12-17) list corrected .NET effects and the migration command. | Edition declared in 0.33; compatibility notes at release. |
| A reference the agent already knows | The example bank and generated reference remain available. | Bank effect not measured since 0.33; delivery variants not measured since 0.31. |
| Cost per accepted task | No new agent collection. The 0.33 readings above remain the latest; conversion token counts do not measure task cost. | Not remeasured since 0.33, which used 0.30 syntax. |

**0.35 entry at close:** [replication and registered consequence](https://github.com/juanmicrosoft/calor/issues/1662#issuecomment-7663781991)
met. The [14-day sweep requirement](../release-policy.md#soundness-sweep-gate) is **not met**:
even counting every UTC day from the first qualifying day (December 6) through December 17
gives at most 12 days, before any restart or missed day. This is an upper bound, not a streak.

## 4. Adopter fallback

**Trigger:** no named external maintainer has consented in writing. The [adopter record](safe-delegation-m0/v0.23/r2a-adopter-unavailable.md) reports zero contacts and no authorised window. [Call W](call-w-adjudication.md) does not fund new adoption depth ahead of demand; [Call S](call-s-adjudication.md) reserves naming an adopter to the maintainer. #1777 records outreach, #1833 the checkpoint. Neither this proposal nor a pending decision applies the fallback.

| Scope | Under the fallback |
|---|---|
| 0.34, epic #1659 (native conversion coverage) | Stay: #1659 with its restated baseline, #1733, #1747, #1742, #1844. #1654–#1658 and #1850 convert natively only the constructs that cause preservation in at least one file of the three corpus projects (MediatR, Serilog, FluentValidation) under default `calor migrate`, read from the per-file `losses` lists of the migrate reports the corpus report job (#1779) produces; where a loss does not name the registry entry, the per-entry corpus counts of the coverage record (#1659) are used. Every other registry entry is recorded as preserved with the reason kind `no-demand`, which is valid only under the fallback and satisfies the 0.34 exit criterion. |
| 0.34, epic #1845 (decisions on converted code) | All rows stay. #1854 (can the real-scale venue reopen) becomes the only route to real-scale evidence. |
| 0.34, epic #1852 (.NET 11 and C# 15) | All rows stay. Only the reuse by #1705 lapses. |
| 0.35, epic #1662 (verification depth) | All rows stay. The repeat of the proof-status inventory on the pilot component (#1703) is recorded as not run. Decision S10 (2026-12-08): a first-run path for an existing C# repository (#1973: fixture, page, workflow sample, focused `calor --help`) claims that capacity, off the 0.35 exit chain; under consent it rides #1705 instead. |
| 0.35, epics #1861 and #1872 | Unchanged. Their conditional rows already carry gates and hold branches. |
| 0.36: #1697, #1701, #1705, #1706, #1707 | Original external-pilot scope held; agent-operated scope proceeds under the December 25 amendment in [0.36](#036). No recruitment or external consent is required for that scope. All issues stay open until their revised acceptance is demonstrated; this is not external validation or creator self-evaluation reported as adoption. |
| 0.36: #1702, #1703, #1704 | Under F1 and F2 the pilot-independent work still runs. The #1702 policy, checker, classification command and demonstrations remain in 0.34 (2026-12-08 decision, including its slip branch). Deliver the #1703 evidence record and release check and #1704 readiness controls in [0.36 engineering](#036), before any 0.37 collection. Apply the delivered controls to the selected agent-operated component under the December 25 amendment; original external-pilot work remains held. All three issues stay open until actual component acceptance. "#1702 landed" means its pilot-independent part is merged on `main` and linked from a comment on #1702, not that the issue is closed. |
| 0.37: #1698, #1708–#1712, #1865 to #1867 | One of the two options below. |
| 0.38, 0.39 | Held. #1699, #1700 and their children stay open with entry criteria unmet and no work scheduled. They are closed as not planned only if the maintainer records that the epic will not be pursued. |

Options for 0.37, a maintainer decision recorded by #1833 in `docs/plans/0.33-adopter-checkpoint.md`:

- **F1, no new run.** #1698 closes on the results already published (#1605, the three-condition replication #1810, and the per-agent results #1811 where they ran) and records the fallback disposition with the verdict "not collected: no independent tasks". #1708–#1712 and #1865 to #1867 are closed as not planned with that record linked. Cost: none. The claim stays at fixture scale, seeded, detection only and non-independent.
- **F2, a fixture-scale extension labelled non-independent.** What it adds to the 0.32 replication: tasks other than the nine seeded-defect pairs (benchmark tasks with one defect injected on purpose), authored by the maintainer and screened by the #1648 admission rule, and the specification-defect and boundary-defect controls of #1711 written by someone other than the implementation agent. #1708 drops pilot-rooted tasks and independent ownership and keeps stratification, the admission rule and sizing; #1865 counts the maintainer-authored candidates per stratum against the sizing minimum; #1709 is unchanged; #1710 reduces to the three-condition harness (#1815), cost accounting and the #1702 classification command applied to every run; #1712 runs only with a cleared review (#1857) and an authorised budget (#1867), publishes its verdict as "non-independent, fixture scale", and neither `proceed` nor `narrow` is available to it: its decision for 0.38 is fixed in advance as `revise` or `stop`, and 0.38 stays held. With no pilot component for #1703 to inventory, any proof claim is bounded by the corpus inventory (#1853) and the proof yield on named modules (#1843). Cost: task and control authoring plus one paid collection under rule 4.
- **Recommended rule.** F2 only if the 0.32 replication published a Calor advantage over equipped C# under its registered reading (#1816); otherwise F1. F2 reverts to F1 if #1857 records no cleared review or #1867 records a decline; issues already closed on their own record stay closed as completed, the rest are closed as not planned, and merged assets are kept. Reason: without an effect that survived equipped C#, an extension at the same scale can only repeat a null.

Rules that hold under either option:

- *Verdict not collected* means #1712 did not run: #1867 recorded a decline or F1 applies, #1712 is closed as not planned, and #1698 records "not collected". *Verdict not positive* means #1712 published a verdict that names no task class in which Calor added value beyond equipped C#; 0.38 and 0.39 then stay held. Separately, 0.38 is held when the decision #1712 records for 0.38 is `revise` or `stop`, even beside a supported task class; that decision is not read by the 0.39 entry criterion (#1700). When the verdict is not collected, 0.38 and 0.39 stay held.
- Nothing published under a fallback-scope 0.37 opens 0.38. The 0.38 entry criterion needs the full comparison on independent tasks.
- Early application: if #1777 records a decline in 0.31, the table applies from that date, held issues link the #1777 record until the #1833 record exists, and the choice between F1 and F2 waits for the replication. If #1777 carries only its default line ("not decided, treated as decline until changed"), no outreach happens and the issues this table holds are held from that date, but "demand unproven" is not written and nothing is closed, narrowed or re-scoped (the 0.34 cut and F1/F2 included) until an explicit decline or #1833.
- Lifting the original external-pilot hold: only a later dated maintainer entry in the #1833 record that names a consenting external maintainer lifts it. Creator self-evaluation, AI review and the maintainer's own projects do not constitute that consent. The separate December 25 amendment permits 0.36 agent-operated integration without lifting this external-validation hold or the 0.37 to 0.39 gates.
- Decision S7 (2026-12-08), outreach after the default line: a later dated authorise entry in `docs/plans/0.31-outreach-decision.md` may open staged outreach at any time (conversation first; a trial only after the 0.34 half of #1702 is on `main`). It changes nothing in this table. Held issues stay held, an interested candidate is outcome F at #1833, a trial is not the pilot, and only the consent entry above lifts the hold.

The proposed 0.34 coverage cut, the two 0.37 options and their selection rule require recorded maintainer approval. The 2026-12-20 engineering amendment supersedes the #1703 and #1704 delivery dates in the checkpoint, not its F1 selection or pilot hold. Delivery of the #1702 part in 0.34 rests on the direction decision of 2026-12-08. Approval of this plan does not itself decline outreach or select F1/F2. Stage 1 rests only on the dated 2026-12-03 decision on #1770, and approval of this plan authorises no other paid run.

### Checkpoint log

<!-- #1833 appends dated entries here without editing the table. -->

- Checkpoint 2026-12-14: not decided, treated as the fallback outcome until changed.
- Checkpoint 2026-12-14: Outcome: demand unproven; the adopter fallback applies from 2026-12-14; see docs/plans/0.33-adopter-checkpoint.md.

## 5. Milestone close-out

After publication and before closing the tracker milestone, follow the [seven-step checklist in the release policy](../release-policy.md#milestone-close-out) and post the completed record on the release PR. The first milestone-specific release value is the #1843 proof-yield **after** table at the release commit for its milestone.

## 6. Restated assessment

- **Benefit.** The [July 2026 verdict](../../bench/phase0-agent-native/epochs/ws5-probe-001/VERDICT.md) records 9/9 versus 4/9 seeded fixture defects detected on **pre-0.30 syntax**. The C# arm had documentation, not executable specifications. This is not a result against equipped C#, on independent tasks, on natural defects, or on 0.30. The [real-scale venue](call-s-adjudication.md) was retired on 2026-08-05; it supplies no valid real-scale comparison.
- **Authoring cost.** With the [client-default model](../../bench/phase0-agent-native/epochs/e1a-attribution/pins.json), not a pinned model version, the [pre-0.30 attribution run](../../bench/phase0-agent-native/epochs/e1a-attribution/VERDICT.md) measured 2.38 times the C# iterations to green on two pairs, 30 runs per arm per pair; a syntax sheet reduced that to 1.62 times, removing 0.55 of the excess. No agent measurement of 0.30 was published as of this proposal. See the [evidence ledger](../benchmarking/evidence-ledger.md) for what each comparison measured.
- **Migration density.** [The hand measurement in #1746](https://github.com/juanmicrosoft/calor/issues/1746), 2026-11-20 at `606dae6f2`, used the o200k proxy tokenizer and default project-mode conversion. On 0.30 syntax it found 1.016 times C# tokens overall and 0.859 on the native subset. MediatR and Serilog were entirely preserved because of CS8669; the subset is not the overall result.
- **Retired syntax.** At the filed baseline `bc80daeb`, `git ls-tree -r --name-only bc80daeb` lists 1,823 `.calr` files and `git grep -l -I '§' bc80daeb -- '*.calr'` finds 853. This counts tracked text including historical fixtures, not runnable active-syntax programs.
- **Decisive comparison.** The [0.37 comparison](roadmap-0.31-0.39/0.37.md) depends on the [0.36 pilot](roadmap-0.31-0.39/0.36.md); there is no secured independent maintainer in the cited adopter record. A fallback collection cannot open 0.38.
- **Rust.** Rust is the maintainer's reference bar. Better agent performance in Rust is a hypothesis, not a result here. The [pair harness](../../bench/phase0-agent-native/run-pair.sh) admits Calor and C#, and since 0.33 a Rust arm (#1828). #1829 reviews the available evidence in [published per-language agent results](external-anchor-agent-results-by-language.md) and #1831 takes a cost reading; neither makes Rust a gating comparator.
