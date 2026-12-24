# Change-verification wave: close-out

**Outcome: "no public component found". The capability was not built and its necessity was not tested.** Selection (step 1) found no component to study, so steps 2 to 4 stopped as registered. Steps 5 and 6 finished as analysis.

Status: 2026-12-24. Label for every study result: AI-adjudicated, public proxy, non-independent. Plan: [next-wave proposal](2026-12-23-next-wave-proposal.md) §7. Registration: [0.36 change-verification registration](0.36-change-verification-registration.md), Annex A-1.17 and A-1.17.1. Spend: $0. No agent arm was run, nothing was released, and nobody was contacted.

## Items

| Step | Outcome | Record |
|---|---|---|
| 0. Housekeeping | Merged | #2259 |
| 1. Register and select (#2252) | Registered in #2264. Selection run; stop fired: "no public component found" | #2268, registration §11 |
| 2. Screen (#2253) | **Stopped, not run.** No component to screen | Annex A-1.17.1 |
| 3. `calor verify --against` and the C# harness (#2254) | **Stopped, not run.** Needs an advancing component | Annex A-1.17.1 |
| 4. Necessity comparison (#2255) | **Stopped, not run.** The exception to F1 was not used | Annex A-1.17.1 |
| 5. Loop modelling count (#2256) | Merged. Three of four numbers; the third is not measurable | #2261, [count](0.36-loop-modelling-scratch-count.md) |
| 6. Context bound and design note (#2257) | Merged | #2260, [note](0.36-context-bound-and-progressive-context.md) |
| 7. Close-out (#2258) | This document | |

## Registered readings

**Selection.** 200 repositories examined, 385 candidate files in 22 of them, 629 classes. One class met the component rule and it had 0 behaviour changes; the registered minimum is 20. The named group, counts only, gave 0 components in 5 repositories. No repository was left unexamined.

**The four abandon conditions.** None fired and none was cleared.

| # | Condition | Reading | Cause |
|---|---|---|---|
| 1 | Soundness | not measurable | Step 1's stop: no candidate was checked |
| 2 | Reach (screen reach, since step 4 did not run) | not measurable | Step 1's stop: no change was screened |
| 3 | Necessity | not measurable | Step 1's stop: neither arm ran |
| 4 | Region cost | not measurable | Step 1's stop: no region was written |

**The comparison.** "Not measurable". Cause: step 1's stop, so step 4 did not run.

**Not run or not collected.** The conventional C# arm (rule 7): not run. Human hours per accepted change: not collected, no human reviewers. Base rate of the defect class in agent output (rule 3): not measurable, because the wave has no agent run. The human proxy for it, step 2's count of later-fixed changes: not measurable, because step 2 did not run. Rule 3's hold applied from the start and still does.

## Analysis steps

**Loop modelling.** With the loop counter modelled, 9 of 57 blocked kernel obligations (hand layer) and 10 of 57 (as authored) moved to `Assumed`. None moved to `Proven`, and 0 of 25 moved in the project inventory. Most then stop at a second construct. Nothing is scheduled; #1878 and #1883 stay unscheduled.

**Context.** On the 6 tasks with a reference solution, reading signatures plus the edited bodies saves at most 4.9% of Calor tokens in total (677 to 644). The largest of those workspaces is 205 tokens, so the figure does not extrapolate to a project.

## Found along the way

The feasibility work led to false proofs in the shipped verifier. They are not part of the wave.

- A tuple assignment to a by-value parameter kept a stale fact (#2262). Fixed in #2263.
- A refinement was judged on a value before its conversion to the variable's type (#2266). Fix proposed in #2267.
- Division and remainder are modelled as total, though `x / 0`, `x % 0` and `MinValue / -1` throw. Known and not fixed; disclosed in #2267.

## What this does and does not say

- It does not show that change verification fails or works. No change was verified.
- It does show that the registered rule supplied no component from these 200 repositories, which were the most-starred under three licences and the registered query. Two named repositories outside the list were examined for counts only. Other repositories, file names and rules were not tested. The 16 relaxed classes in the 200 had 0 qualifying behaviour changes; four of them are stubs in one reference-assembly file.
- The feasibility spike's result is unchanged, including its limits: a 22-line hand-written Z3 encoding gave the same verdicts on the four shipping-rule cases it was tried on, and the encoder reached none of the 36 value-returning functions in the agent-task pairs.
- No hold is lifted. The pilot hold, the 0.38 and 0.39 holds and the F1 selection stand. 0.36 still needs its external maintainer.

## Deviations

- The compile test of registration §3.5 was not written. No component had the 20 changes that would have reached it.
- The selection tool failed partway through its first run and was fixed; every repository was then examined again with one version. No rule changed.
- The tool's C# source is not on the final tree, because the Calor-first guard rejects it. It is kept in history (registration §11).

## If the question is taken up again

This wave schedules nothing. A new attempt would need a new registration. Possible sources of changes: an adopter's component, which is what 0.36 is waiting for; a different public sample or rule; or constructed changes, which could test soundness but say nothing about reach in real code.
