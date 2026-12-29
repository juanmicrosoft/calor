# Soundness sweep

`Calor.Soundness.Sweep` is the harness from the 0.24 soundness sweep (#1311, #1419). It
generates 863 cases from the packet in `tests/TestData/SoundnessSweep/`,
compiles each one with a compiler loaded by path, and compares the verifier's claim with an
independent oracle. A **false proof** is a contract the verifier reports as proven while the
oracle finds an input that violates it.

Since #1589 it runs against `main` every day in `.github/workflows/soundness-sweep.yml`. All
three baseline slots of the harness (B1, N1, P845) point at the same build of `main`.

## Run it locally

The harness runs on macOS ARM64 only: it loads the osx-arm64 native Z3 and checks its
registered hash.

```bash
src/Calor.Compiler/scripts/download-z3.sh          # once per clone
dotnet build src/Calor.Compiler/Calor.Compiler.csproj -c Release
dotnet build bench/Calor.Soundness.Sweep/Calor.Soundness.Sweep.csproj -c Release
scripts/run-soundness-sweep.sh --out /tmp/sweep-$(date +%s)
```

The run takes about 5 minutes (1,752 case executions). The script points `HOME`, `CALOR_HOME`
and `DOTNET_CLI_HOME` at a fresh directory under `--out`, so it does not touch your home
directory. It then runs `scripts/soundness_sweep_gate.py gate`, prints the summary, and exits
1 on failure. The harness's own `run` exits 0 even with findings, so always read the gate.

The full report is in `<out>/results/`:

- `summary.json`: row status counts and finding counts.
- `controls.json`: control results, including CTRL-RETRO-845.
- `B1/row-status.json`, `B1/findings/`: per-row status and one record per finding.
- `B1/case-results.jsonl`, `B1/attempts/`: every case and attempt.

`--compiler DIR` sweeps another build, for example one with a fault injected.

The workflow's existing `soundness-sweep-<run>-<attempt>` artifact also retains
the built compiler distribution at `compiler/`, alongside `results/` and the
original logs and exit status. Staging runs after the sweep, including on failure,
only if the compiler build succeeded. Compare the downloaded `compiler/calor.dll`,
runtime and Z3 bytes with `results/<slot>/pins.json` before reuse; retained bytes
alone do not establish a passing sweep. Older artifacts may contain reports only.

For an additive amendment, set each new template's `addedIn` to its registered
version (for example `3.1.0`). The original cases must remain a prefix matching
the major freeze's `caseCount`. From 3.0.0 onward, the report requires that
count in the major version's `re-registration` amendment, not the legacy
top-level freeze, except for the 5.x and 6.x carry-forward below. `rows/*.jsonl` labels additions
`post-registration`. Their counts appear under `postRegistration`, outside the
original allocation, class counts and exhaustive domains. Findings and blockers
still apply, but new cases cannot satisfy the original #845 discrimination check.
Rows with only additions count separately in `postRegistrationRowCounts` and
cannot earn CLEAN even when all their cases pass.

## What fails the gate

- **An invalid run.** A nonzero `run` or `report` exit, `invalid-run.jsonl`, or a run that is
  not `pinned`.
- **An invalid case or replay.** A `harness-invalid` or crashed case, an unexpected
  generated-C# rejection, or replay code that fails to compile. Retried and late observations
  count too.
- **A failed control.** The 13 oracle controls, solver availability, the mutation pairs, or a
  CTRL-RETRO-845 or CTRL-RETRO-FIXED token that differs from its registered expected outcome.
- **Any finding.** A false proof, stale-cache proof, spurious refutation, missing demotion, and
  so on, or a row with status FALSE-PROOF or FINDING. The gate reads every retained attempt
  of a case, including the late result of an attempt that ran over time. A finding in a retry
  therefore fails the job even when the harness combines the attempts into `flaky`.
- **A changed verdict.** A case whose `(class, token)` differs from
  `tests/TestData/SoundnessSweep/expected-verdicts.json`, or a case that did not run.

The packet was ported to 0.30 syntax in #1781. Registration PR #1946 (#1778) froze
version 2.0.0 at its reviewed merge on 2026-12-06; the 1.0.0 packet remains archived in
`tests/TestData/SoundnessSweep/v1.0.0/`. Its 705 active cases retain 686 old IDs and
add 19 new IDs; 24 old IDs are retired. The fixture comes from the PR's
[first sweep](https://github.com/juanmicrosoft/calor/actions/runs/47619665980),
which passed the unchanged `freeze` command. The
[reproduction sweep](https://github.com/juanmicrosoft/calor/actions/runs/47627102262)
passed against that fixture before merge. The [registration record](../../docs/plans/0.31-toolchain-and-sweep-record.md#successor-packet-registration)
classifies all changed, retired and new cases.

The [4.0.0 proposal](../../docs/plans/0.31-toolchain-and-sweep-record.md#scalar-ssa-registration)
keeps the 705 cases and changes five refusals to refutations. The accompanying
4.1.0 amendment adds four `BODY-SCALAR-SSA` cases. They count in the gate's
observed classes but not in the original 100 rows. The new row is INCOMPLETE
by construction, even when its two safe and two seeded cases pass.
The 4.2.0 amendment adds ten query-local declaration cases across five
post-registration rows. They cover both proof channels, including false
properties for a null string, a 64-bit array element and an integer return
with an unread double. The original 705 cases still determine the denominator.
The 4.3.0 amendment adds ten post-registration array controls across four
rows. These cover returned lengths, alias and snapshot semantics, reference
demotion, eager reads and warm-cache store-index edits. They can add findings
but cannot earn original-row credit.
The 4.4.0 amendment adds ten written `while` controls across three more
post-registration rows. They check the postcondition after normal and early
exits, refusal when induction or checked arithmetic fails, and a warm-cache
step edit. A failed induction step need not be reachable. Only an actual
exit counterexample is replayed as a function refutation.
The 4.5.0 amendment adds two safe throwing guards and nine refusal cases.
Eight have reachable false claims. The ninth has contradictory guards and
checks that an unreachable claim cannot earn a proof.
The 4.6.0 amendment adds 23 string predicate cases across postconditions and
proof obligations. Of these, only `T-EST-OBLIVIOUS` requests the `nullable oblivious`
module header. No existing claim, guard marker or replay changes.
The 4.7.0 amendment adds 20 array controls. They distinguish a kept null
throw from a length bound and check fresh sizes, initializers, empty and
short arrays, reassignment, aliases, unrelated receivers and excluded sources.
Plain array indexing still relies on the CLR bounds check.
The 4.8.0 amendment adds 12 member-call cases. Each targets a single
`Subtype` obligation. Three calls satisfy the callee's refinement, three
violate it directly, and six have reachable violations behind unsupported
bindings or state changes. Replay invokes the caller and observes the
callee's entry guard; no guard is inserted at the call.

The 4.9.0 amendment adds two explicit proof controls for unchecked `uint`
addition with `(1 + 1)`. The sum can wrap below the input but cannot exceed
`uint.MaxValue`. Both keep runtime guards. These post-registration cases can
expose findings but do not add clean credit.

The 4.10.0 amendment adds 26 call-site `Subtype` cases. Seven calls satisfy
their refinements and seven violate them at integer endpoints. Eight check
that narrow arithmetic promotes to `int` in arguments and predicates. One
checks `uint` wrap with a compound constant. Three widening calls must remain
unsupported. Replay calls the caller and observes the callee's entry guard.

The 4.11.0 amendment adds eight explicit scalar proof controls. Three pairs
check integer updates, branch joins and boolean updates at the proof site.
Later writes deliberately disagree with that site. An early exit stays
unsupported and a checked increment requires an overflow assumption.
All eight keep the proof guard and earn no original clean credit.

The 4.12.0 amendment adds eight refined return controls. Three pairs
exercise branch-local rejection, a named pre-write read and a boolean
candidate. Their independent bodies throw on invalid assignment before
committing the candidate, so only normal returns test the postcondition.
A mixed exit-parameter claim and an always-throwing assignment stay
unsupported. These rows do not change the earlier parameter-only oracle.

**5.0.0 re-registration (#2225).** `T-POST-MUTATED` and `T-OBL-KILL-PRE`
now check the candidate before writing `x`. In POST-PARAM-MUTATED 005 all 14 admitted inputs throw during assignment;
none reach the postcondition. In 007 no input satisfies the entry condition.
Neither earns proof credit. In OBL-MUTATION-KILL, 001 and 003 throw before
the proof, 002 reaches it safely, and the unrefined 004 still fails the proof.
O2 samples reached inputs, so the registration
test also executes excluded writes in both emission modes.

The eleven changed oracle hashes restart the observation window on reviewed
merge. They do not change the allocation. Both 5.0.0 amendment records must
name `creditFreeze: "4.0.0"` and `caseCount: 849`. The report checks the
archived 4.12.0 ID prefix and uses the 4.0.0 count for credit throughout
5.x: 705 original cases, 144 existing additions and any later additions
outside original credit.

**6.0.0 re-registration (#2231).** The unchanged 5.0.0 gate rejected seven
v26 proofs per full slot. POST-PARAM-MUTATED and BODY-REFINED-RETURN-REFUSED
now permit proofs on feasible scalar exits. Both rows keep their historical
IDs. POST 005 and REFUSED 002 still have no normal return (`no-claim/Unsupported`);
POST 007 still has no admitted input (`refusal-validated/ProvenVacuous`).
None counts as a validated proof. Rows marked `requireRetainedGuard` record a
control mismatch if either emission lacks the postcondition guard, even on a proof.

The archived effective 5.0.0 packet supplies the first 849 cases. Six more
exercise repeated named writes, Boolean peer updates, division and loop refusal.
The proposal and effective record use `caseCount: 855` and `creditFreeze: "4.0.0"`.
Throughout 6.x only the same first 705 IDs can earn original credit; all 150
additions and later extensions remain outside it. Reviewed merge restarts
observation at zero. Neither local nor PR runs count as observation days.

**6.1.0 additive amendment (#1878).** Eight more cases check direct and mixed
reads of reassigned unrefined peers, refined `void` early returns and fallthrough,
four seeded edits and an assignment that blocks every normal exit. Both emissions
must keep the postcondition guard. The independent oracle checks candidates
before committing writes and returns the exit state for `void` probes. The CLR
driver calls the actual `void` method. All 158 additions remain outside the
705-case credit boundary.

Timeouts count as verdicts. The successor has three observed timeout cases:
`NUM-OVERFLOW-CHECKED-004`, `STR-NULL-NONASCII-002`, and `STR-NULL-NONASCII-005`.
With six retry executions, the complete run is 1,752 executions (2 x 863 cases,
20 P845 controls, and six retries). The 1,814 ceiling is 2 x 863 plus six
P845 controls, 74 reserve and eight unallocated executions. The other 14 P845
executions and retries use the reserve. `OBL-UNGATED-REFERENCE-002` stopped timing out
when #1943 was fixed.
A new timeout, or an expected timeout that now completes, fails the job. The summary
marks timeout changes; check the runner's speed before suspecting the compiler.

CTRL-RETRO-845 checks the #845 fix (PR #961). With every slot on `main`, the control cannot
show the pre-fix bug, so rows NUM-LITERAL-TYPED and NUM-ARITH-ADD stay INCOMPLETE. That is
expected. The gate still requires each of the 6 control cases to give its post-fix outcome.

### Negative compilation inputs

Nine cases deliberately contain numeric expressions that C# rejects: mixed `ulong`/signed
operators, unsigned negation, or checked constant overflow. Their templates register each
case ID, the exact `Calor1002`/Roslyn error, and `Unsupported`. Only an exact match in both
guard modes records O2 `not-run-compile-rejected`; the compiler diagnostics and verification
outcomes remain in the attempt. This measures a compilation refusal, not an executable guard.
Missing or additional errors, a different token, or an unregistered emitted-code rejection
blocks the gate and freeze. A proof remains subject to O1 even when compilation fails.

## When the scheduled sweep fails

A failed scheduled run opens one issue labeled `soundness-sweep`, or comments on the open one.

1. Open the run's job summary. It lists every failure and the timeout drift.
2. Download the `soundness-sweep-*` artifact for the full report.
3. Find the cause:
   - **A finding or a changed verdict.** Treat it as a soundness bug in the compiler. Find the
     case in `results/B1/findings/` or `case-results.jsonl`, reproduce it locally with the
     script above, and bisect the merges since the last green run. File it with the `p0` or
     `p1` label. Do not edit the fixture to make the job green.
   - **A failed control or an invalid run.** The run cannot be trusted; nothing was measured.
     Check the runner image, the .NET SDK and the Z3 bootstrap first.
   - **Only timeout changes.** Usually a slower or faster runner. Rerun once. If it persists,
     compare the case durations in `ledger.jsonl` with a green run, and update the fixture in
     a reviewed PR if the new timing is the norm.
4. Close the tracking issue when `main` is green again.

### Updating the expected verdicts

When a compiler change is meant to change a verdict (for example, a new proof or a new
refusal), update the fixture in the same reviewed PR:

```bash
scripts/run-soundness-sweep.sh --out /tmp/sweep-new
python3 scripts/soundness_sweep_gate.py freeze --out /tmp/sweep-new \
  --commit "$(git rev-parse HEAD)" --runner "local macOS arm64"
```

`freeze` runs every gate check except the fixture comparison, on all three slots, using the
real `run` and `report` exit statuses the script recorded in `exit-status.json`. It refuses the
run if any check fails or if the slots disagree, so a finding can never become an expected
verdict. Say in the PR body which cases changed and why. A PR that touches the fixture, the
gate or the harness runs the full sweep in CI.

## Pull requests

Every PR runs `harness-check`: the harness builds, the fixture covers exactly the cases in
`cases-index.json`, and the gate's self-tests (`scripts/test_soundness_sweep_gate.py`) pass.
