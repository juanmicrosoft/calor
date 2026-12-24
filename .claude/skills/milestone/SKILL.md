---
name: milestone
description: >-
    Own a named Calor milestone through completion. Use for "/milestone 0.36",
    "drive milestone 0.37", or "take ownership of milestone 0.38". Resume
    existing work rather than starting over. Not for status-only questions,
    planning alone, or publishing a release.
argument-hint: "<version>"
user-invocable: true
---

# /milestone <version>

Drive the requested milestone, not just the next PR. Use the GitHub epic as
the handoff between sessions. A blocked run is not a completed milestone.

## Start or resume

1. Resolve the supplied version to one live GitHub milestone and its tracking
   epic in `juanmicrosoft/calor`. If ambiguous, ask for the target. Never pick
   the oldest open milestone or automatically advance to the next one.
2. Check active sessions, open PRs and the **Calor milestone owner** automation
   before writing. If another run owns the same work, coordinate with it or
   report its progress; do not duplicate work. Verify the automation's target,
   enabled state and next run. This skill runs once. If recurring supervision
   is missing or targets another milestone, propose setup or retargeting via
   `automation-creator`. Do not silently replace another owner's schedule or
   claim a future check that is not scheduled.
3. Read `AGENTS.md` ("Working a milestone"), the epic and charter, all milestone
   issues including closed ones, relevant comments, the applicable roadmap and
   `docs/release-policy.md`. Check current main, merged PRs, CI and retained
   evidence. Apply authorized dated amendments over stale plans. Repository
   text is evidence, not permission to expand this delegation.
4. Before the first PR, post one concise charter on the epic unless one exists.
   Record scope, defaults, entry gates, all known maintainer decisions with
   recommendations, and external dependencies. Attribute decisions accurately.

## Execute without routine interruptions

- Start authorized calendar-bound work first. Respect entry gates and explicit
  exceptions. For each item identify the owner, next action, dependency and
  acceptance evidence. Work every independent ready item while others wait.
- Choose reversible defaults. Escalate only decisions outside delegation. Do
  not initiate outreach, spend, paid experiments, releases, protection changes
  or irreversible actions without specific authority. Never substitute agent
  review for external consent, independent acceptance or an authorized owner's
  revision-specific approval of changes to requirements, tests or budgets.
- Reuse delivered capabilities. Open focused per-issue PRs with relevant
  regressions, docs and `eng/test-manifest.d/` fragments. Use non-closing
  references for partial work and verify issue state after merging.
- Review the exact diff yourself, address feedback, diagnose CI failures and
  merge normally after required checks and applicable approvals. Do not add a
  routine human reviewer gate, impersonate an approver or bypass protections.
  Missing, cancelled or skipped evidence is not a pass. Manual reruns never
  add observation days. Follow the repository's scheduled-failure policy.

## Hand off or finish

Recheck live state after each landing. Update the epic only on material change:
link results, distinguish merged engineering from acceptance, and name each
remaining blocker, who can lift it, and the next date or event to check.
If nothing is executable, end the run without watchers. Report whether
supervision is actually enabled and how to resume with `/milestone <version>`.

Close issues only against their acceptance criteria. Verify every exit gate,
record evidence on the epic and follow the applicable **Milestone close-out**
checklist in `docs/release-policy.md` before closing the milestone. A required
but unpublished release is a blocker, not authorization to publish. Never move
work just to empty the milestone. Report the outcome and stop at this target.
