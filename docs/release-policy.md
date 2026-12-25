---
layout: default
title: Release Safety Policy
nav_order: 12
---

# Release Safety Policy

## Immutable candidate promotion

`publish-nuget.yml` uses one `main` dispatch per candidate. Release-specific validation runs
once, packages and the built site are sealed into a v4 immutable artifact, and `publish` waits
for explicit approval in `nuget-release`. Do not dispatch a diagnostic dry run and then a
second real run. `dry_run=true` remains diagnostic-only, not a promotable candidate.

The dispatch SHA fixes the candidate, including on failed-job reruns after `main` advances.
Validation retains every release test project, RID consumer, package inspection, site check,
quality ratchet and expensive corpus/flake check. Required PR checks stay unchanged; passing
PR CI does not establish that its head equals a squash-merged release candidate.

### Trust and approval boundary

Before requesting approval, `scripts/release_promotion.py` reads authenticated GitHub API
responses and checks the repository, workflow path/ID, original run ID/event/main ref/SHA and
active status. Required job conclusions come from GitHub's `needs` context, not artifact
contents: all six prerequisites must succeed. It checks the candidate checkout's version,
CHANGELOG and tag, main's protection, and the approval environment's live settings.

`nuget-release` must require reviewers, prevent self-review, disable administrator bypass,
and use exactly one deployment branch policy: branch `main`, not a tag or wildcard.
GitHub enforces approval when admitting the publish job; scripts cannot manufacture an
approval. No workflow creates or configures this environment. A missing setting or denied API
read blocks promotion. Reviewers must be trusted release maintainers; the maintainer owns that
reviewer selection and the nuget.org Trusted Publishing policy.

Independent review and preventing self-review are this implementation's policy choice, stronger
than requiring explicit human approval alone. They remain fail-closed pending maintainer
selection of the approval policy; no live environment setting change is authorized by this
implementation.

The boundary uses the package job's immutable artifact **ID and SHA-256**, not its mutable
display name alone. API metadata must bind that ID to the same run and candidate, be unexpired
and report the expected digest. The downloaded ZIP must hash to that digest. Before extraction,
duplicate, traversal, unexpected and symlink ZIP entries are refused. `SHA256SUMS` must hash to
the package job's output and cover every file, with no extras: exactly two versioned packages,
candidate metadata, rendered notes and the built site. No artifact can replace checked-out
scripts; downloads live outside the checkout.

The protected publish job repeats these checks before attestation or push. Only that job can
obtain a NuGet OIDC key, after GitHub environment approval. The existing pinned login and
empty-key guard remain fail-closed. Validation has no `id-token` permission, NuGet secret,
publishing environment or write token. The separate `website-deploy` job uses Pages OIDC in
`github-pages`; that environment/workflow job does not match the NuGet publishing policy.

Later jobs download by artifact ID and check the same trusted inventory hash. Publication
retains package attestations, blocking existing-version entry comparisons, served-package
verification, installed-tool verification on three platforms, and tag/release/metadata
identity checks. The site job checks tag identity and protected-main ancestry, then deploys
the validated site's bytes without rebuilding. Its Pages deployment is part of the same
workflow, so deployment failure no longer hides behind a successful dispatch step. Manual
historical deployments through `nextjs-gh-pages.yml` remain separate and unchanged.

### Retries and limits

After partial publication, rerun **failed jobs of the same run**, never all jobs or a new
dispatch. Fresh real dispatches check registry presence before building and refuse if either
package is already served; unknown HTTP responses fail closed. This presence check is not a
substitute for the content comparisons after packaging and around the push.
Successful prerequisite outputs retain the original artifact ID and digests.
Identical existing packages are accepted, pushes skip duplicates, existing releases must
match, and metadata assets are compared rather than overwritten. Retried package-report
artifacts have attempt-specific names; they cannot replace the sealed release artifact.
No retry rebuilds packages or the site once packaging succeeded.

A changed candidate requires new validation. A missing, expired or tampered artifact always
blocks publication; there is no silent rebuild fallback for a partially published version.
An operator must use a separately reviewed recovery procedure or a new version. Artifact
retention is 90 days, but GitHub's approval and rerun windows are shorter (currently 30 days);
this design deliberately does not support promoting arbitrary old runs or importing another
run's artifact. A failed gate never reaches the approval job. A rejected approval publishes
nothing. Benchmark publication remains a separate explicit dispatch.

### Intentional duplicate checks

- Required PR checks and candidate release checks both run: the merged SHA may differ, and
  release validation adds all-RID packaging, quality and expensive coverage.
- RID consumer jobs build local SDK test packages; the package job builds the final distributable
  once. Cross-platform consumer behavior and final package inspection prove different properties.
- Existing-version comparison runs during packaging and immediately before push to cover
  approval-time registry changes. Served-package comparison detects registry races/signatures.
- Artifact identity and inventory checks repeat across trust boundaries and retries. They are
  cheap integrity checks, not rebuilds or reruns of expensive validation.
- Installed-tool checks remain post-publication because local tests cannot prove what a user
  installs from nuget.org. Tag/release/asset checks remain immediately before their writes.
- Font and wording checks repeat on extracted deployment bytes. They do not reinstall npm
  dependencies or rebuild the site.

### Timing evidence and estimate

<!-- drift:ignore -->
The v0.29.0 baseline is historical GitHub API evidence, read on 2026-10-30:

| Existing run | Elapsed minutes | Sum of job-minutes |
|---|---:|---:|
| [Dry validation 40965664099](https://github.com/juanmicrosoft/calor/actions/runs/40965664099) | 36.62 | 122.22 |
| [Real publication 40970444248](https://github.com/juanmicrosoft/calor/actions/runs/40970444248) | 49.73 | 134.15 |
| Sequential total, excluding human gap | 86.35 | 256.37 |

Elapsed is `updated_at - run_started_at` for these completed runs. Job-minutes sum
`completed_at - started_at` across non-skipped jobs from each run's paginated `/jobs` API.
These are runner occupancy minutes, not billable minutes: no OS multipliers or idle/queue
cost model is applied. The old detached website workflow is outside these totals.

**Estimate, not a new measured result:** removing the preliminary dry dispatch avoids its
36.62 elapsed minutes and 122.22 job-minutes in this baseline. Using the real run as a proxy
suggests roughly 50 elapsed minutes plus approval wait and roughly 135 job-minutes, before
new identity checks/downloads and the now-included Pages deployment. Runner/image variability,
NuGet indexing lag and approval latency can dominate. No new release was dispatched to time
this implementation, and no performance improvement is claimed as a hosted measurement.

### Activation constraints

On 2026-10-30, read-only API inspection found `main` protected and `nuget-release` main-only,
with admin bypass disabled, **but no required reviewers**. Promotion intentionally refuses
that configuration. A maintainer must add appropriate reviewers and prevent self-review before
using this path; this implementation changes no live settings. Acceptance of an actual
environment approval, API reads using the workflow token, artifact download digest behavior,
OIDC exchange, publication, retry and Pages deployment still requires an explicitly authorized
hosted run. Offline positive/negative boundary tests are not evidence that these live actions
have executed.

<!-- drift:ignore -->
### Hosted evidence: v0.30.0 (2026-11-21/22, #1728)

<!-- drift:ignore -->
v0.30.0 was the first release through this path. It also ran the preliminary dry dispatch this
policy forbids, which measures what that dispatch costs. Read from the GitHub API on
2026-11-23 with the method above (job-minutes across every attempt, skipped jobs excluded):

| Run | Attempts | Job-minutes | Notes |
|---|---:|---:|---|
| [Dry dispatch 44935998950](https://github.com/juanmicrosoft/calor/actions/runs/44935998950) | 2 | 362 | Attempt 1 failed on a formatter replay flake (#1749); 18:31-20:40 UTC before the real run could start |
| [Release 44947647159](https://github.com/juanmicrosoft/calor/actions/runs/44947647159) | 2 | 310 | Validation, approval, publish and install check |

The dry dispatch added 362 job-minutes (more than the release itself) and 2 h 9 min of elapsed
time, and validated nothing the release run did not validate again. Skip it.

What the release run exercised on hosted runners, which the offline tests could not:

- `promotion-check` passed against live settings: two required reviewers, self-review
  prevented, admin bypass off, main-only branch policy.
- The environment approval admitted `publish` only after a reviewer other than the dispatcher
  approved it.
- A failed-job rerun (attempt 2, after a lost runner in `test (compiler)`) kept the candidate
  and the same bundle.
- The OIDC exchange returned a key. The push and the served-package comparison passed for both
  packages.

One gap surfaced. `install-check` failed on a stale `Proven: 14` pin after #1618 changed the
sample, after the push, so the GitHub release and the site were finished by hand from that
run's verified `release-bundle`. `preflight --require-unpublished` correctly refused a second
dispatch of a published version. PR #1750 fixed the pin and added
`ReleaseWorkflowTests.InstallCheckProvenPin_MatchesTheSample`, so the pin and the sample can no
longer drift apart unnoticed.

## Soundness sweep gate

**Adopted 2026-12-01** ([maintainer decision on #1783](https://github.com/juanmicrosoft/calor/issues/1783#issuecomment-7323638624); [options and rationale](plans/0.31-toolchain-and-sweep-record.md#green-sweep-run-counts)). The thresholds below are requirements, not run results. No day counts before the [successor freeze (#1778)](https://github.com/juanmicrosoft/calor/issues/1778) merges; no run of the retired packet qualifies.

| Use | Consecutive green UTC days on `main` |
|---|---:|
| Release 0.31 | 3 |
| The initial 0.35 release (patch zero), including proof claims in its notes | No minimum; scheduled release-commit sweep required |
| Enter the 0.36 component integration | No minimum; healthy scheduled sweep and candidate readiness required |
| Claim a proof in any other release's notes | 14 |

**0.36 agent-operated scope amendment, 2026-12-25.** The
[roadmap amendment](plans/roadmap-0.31-0.39.md#036), effective on maintainer
merge, replaces external recruitment/consent for the agent-operated component
exercise with separate fresh-context integration and recovery agents. It
does not assert external consent or independent adoption. The healthy scheduled
sweep, fresh immutable-candidate readiness, artifact identity, compatibility
and failure controls below still apply. Human-governed obligations, acceptance
and budget revisions still require actual owner authorization. Recovery means
the original implementation agent is unavailable, not all coding agents.
The December 24 calendar exception carries over unchanged. Release publication,
proof-claim rules and the milestone close-out checklist are unchanged; this
scope amendment authorizes no Calor NuGet/GitHub release.

**0.36 pilot-entry amendment, 2026-12-24.** Recorded by the agent from the
maintainer's explicit direction in the 0.36 execution session: remove the
14-day observation block so intermediate milestones can advance without a
calendar wait. Pilot entry requires neither a consecutive-day minimum nor
a waiting period after a freeze. This supersedes the pilot-entry count in
#1783, the roadmap and #1697; it does not change the separate release
proof-claim rule.

The scheduled `main` sweep must still demonstrate a healthy instrument for
the compiler and registered packet the pilot uses. Check the actual checkout,
retained results and controls, not just a green workflow conclusion. #1704
still requires fresh, valid evidence for the immutable pilot candidate.
Findings, failed controls, invalid or missing evidence and unresolved
soundness issues remain blockers; no result is rebaselined or relabeled.
External consent, independently controlled obligations and acceptance,
edition compatibility, artifact identity and recovery requirements remain.
Keep reporting actual observation dates, resets and findings without treating
them as a completed 14-day window. This amendment authorizes no release,
outreach, spend or repository-settings change.

**Initial 0.35 release (patch zero) only, 2026-12-21.** Recorded by the agent at the maintainer's
direction in the 0.35 execution session. This supersedes both calendar
requirements retained on December 17 and in #1662: 14 consecutive qualifying
green UTC days and 14 days after the last freeze that changed an existing
sweep verdict. Neither wait applies to that release, including proof-status counts
in its release notes.

The scheduled `soundness-sweep.yml` run on `main` must still pass its `sweep`
job on the **exact release commit**. Verify the checkout, not just the event
SHA. A PR, local run, manual dispatch or green run on another commit cannot
substitute. Same-day replacements below apply to streak accounting only.
Report the actual streak, last qualifying UTC completion date and run link
in release health. Keep all resets and findings in the history; the exception
earns no days. Registration, controls, runtime guards and all other
non-calendar gates remain in force.

**0.36 engineering/pilot split, 2026-12-20.** The [roadmap](plans/roadmap-0.31-0.39.md#036)
allows pilot-independent evidence checks (#1703) and readiness controls
(#1704) during 0.35 observation. Building these checks does not satisfy
pilot entry or exit, earn observation days or change any release or restart rule.

**0.35 development/release split, 2026-12-17.** Recorded by the agent from
the maintainer's explicit approval in the execution session. The 14-day window
does not block 0.35 development. Before development, record the immutable
baseline compiler commit and the current soundness history on #1662; the
replication consequence and #1702 handoff still apply. Complete the required
corpus and kernel before measurements, including body coverage and actual
guard observations from that unchanged compiler, before merging any
proof-affecting change. Missing baseline observations block those merges.

The December 17 split retained the later of the two release boundaries
superseded above. Development kickoff did not start a new clock.
Count days by the actual `sweep` job's UTC completion date, at most once per
day; never backfill. All restart, finding, control, same-day replacement and
runtime-guard requirements remain unchanged. This amendment changes no packet,
expected verdict, oracle or gate implementation.

A release claims a proof if its notes describe a contract or obligation in user code as proven, verified or discharged. Publishing a count by status with a `proven` column also qualifies. Give the count, the date of the last run and its link in the release-health notes.

**Count days, not runs.** Count the scheduled `soundness-sweep.yml` run on `main` only if its `sweep` job passes. PRs never count. Count at most once per UTC day. A finding, failed verifier control or non-timeout verdict change caused by the compiler or packet breaks the streak even if a rerun passes. For a missed or invalid run, one that never reached the gate, or differences involving only timeouts, a passing same-day rerun or `main` dispatch can stand in for the schedule. Without that pass, the day breaks the streak; a later run cannot fill it retroactively.

**Restart from registration.** Begin at the first scheduled run after the successor freeze merges. Restart after any change to an existing case's `calorSha256`, `primeSha256` or `oracleSha256` in `cases-index.json`, or its expected verdict in `expected-verdicts.json`. This includes a case changed by the 0.32 rewrite and a timeout rebaseline. Removing a case, changing the independent oracle (`IndependentOracle.cs`), changing what the gate fails on, or changing how the harness reads an existing claim, guard marker or replay also restarts the count.

An addition preserves the streak only if all existing case IDs, hashes and expected verdicts remain intact and the PR's sweep passes. A harness path used only by new IDs must also name the existing claim sites it leaves untouched. A frozen-whitelist extension needs new controls; removing or rewording an existing member restarts the count. Run the [decision 7 comparison](plans/0.31-toolchain-and-sweep-record.md#decision-7-append-only-retirement) from the repository root with `BASE` set to the last frozen commit. `ADDITIVE` is a packet check, not a check of the oracle, gate or harness. `RESPELLING-ONLY` does not waive a restart for changed case hashes.

List candidate runs, then inspect each `sweep` job, attempt, report and tested commit. The workflow checks out `main` at execution time; the event's `headSha` is not proof of what ran.

```bash
gh run list --workflow soundness-sweep.yml --branch main --event schedule --limit 30 --json conclusion,createdAt,headSha,url
gh run list --workflow soundness-sweep.yml --branch main --event workflow_dispatch --limit 30 --json conclusion,createdAt,headSha,url
```

## Formatter write-path gate

`calor format --write`, `calor lint --fix`, and LSP formatting may ship enabled
only while the issue #760 gates remain green:

- lossless preservation of comments, documentation comments, blank-line intent,
  strings, raw C#, user identifiers, types, and member targets;
- exact semantic-token equivalence and formatter idempotence across every
  checked-in parseable `.calr` fixture;
- byte-identical generated C#, Roslyn-clean compilation, and identical public
  API for supported inputs;
- original encoding/BOM and per-line newline preservation;
- same-directory temporary write, revalidation, flush, and atomic replacement;
- failure injection proving the original remains byte-identical;
- an applied LSP formatting edit that recompiles.

No formatter may use a generic regex to infer or rewrite identifiers. Lexical
identifiers are source-level names and must be preserved verbatim; formatting
must not migrate or compact them.

If any gate regresses, CLI and LSP writes must fail closed. Parseable inputs that
already have semantic or generated-C# errors may use the documented conservative
fallback: report unsupported, change no bytes, and return non-zero.

## Breaking changes

A change is breaking when it does one of these:

- removes or changes an accepted spelling;
- changes what a compiling program does at run time;
- reserves a word;
- adds a hard error that is on by default.

A breaking change adds a rule, with before and after fixtures, to the batch-migration mode of
[`calor fix --migrate`](cli/fix.md) (#1806). In the same change it runs that mode over this
repository. A change that cannot be migrated mechanically adds a report-only rule, which lists
each site and edits nothing.

Once an edition is declared (#1805), a breaking change is also a new edition.

A soundness fix admitted under the exemption of the compatibility promise, if one is adopted,
follows the terms written there and adds at least a report-only rule.

## Milestone close-out

After publishing the release that completes a milestone, and before closing its tracker milestone, post the completed checklist on the release pull request.

1. Update the [capability scorecard](plans/roadmap-0.31-0.39.md#3-capability-scorecard) for the released version. For an unmeasured row, say since which version it has not been measured.
2. Add every result published or adjudicated in the milestone to the [evidence ledger](benchmarking/evidence-ledger.md), with all its columns.
3. Update the displacement ledger for every issue moved out of the milestone. Name the new issue that claimed its capacity, at most once, or mark it unclaimed.
4. Refresh the #1786 sizing and budget log for #1708/#1712 using the newest published run-to-run variability. The first refresh is due at the first close-out after #1605 stage 1 is published.
5. Close each remaining issue in the milestone or move it with a one-line reason, including “may slip” rows. Re-run the milestone, title-prefix and label checks of #1759.
6. For every criterion and dependency in the plan of record that enters the next milestone, record **met** with a link, or **not met**. Do not start a milestone with an unmet entry condition.
7. Publish the release-commit values that the exit criteria of the milestone being closed require. The plan of record lists them.
