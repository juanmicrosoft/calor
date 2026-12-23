---
layout: default
title: Evidence readiness
parent: CLI Reference
---

# Release-candidate evidence readiness

`scripts/evidence_readiness.py` checks retained raw evidence for one exact
candidate. It reuses the registered soundness gate and the existing TRX parser.
It does not run code, publish packages, certify a compiler, count observation
days, or activate the external pilot. **No pilot component exists; the pilot
inventory and acceptance exercises remain not run.**

Run the checker from a trusted checkout, outside the implementation agent's
write authority:

```bash
python3 scripts/evidence_readiness.py \
  --plan /protected/acceptance/readiness-plan.json \
  --candidate <candidate-sha256> > /retained/readiness.json
```

Exit 0 means the supplied evidence met this plan, not that the application is
correct. Exit 1 emits a failure record; usage errors exit 2. Require the exit
code, valid JSON, the exact candidate identity, `ready: true`, and no failures.
Artifact evidence must call `validate_readiness(plan_path, expected_candidate)`
again at release use, rather than trusting an old `ready` field. Preserve its
`inputs` (absolute retrieval paths and byte digests), every attempt, and failed
invocations with the artifact-linked record. Do not overwrite a failed report
with a passing retry.

## Protected plan and runner

The candidate is the SHA-256 of #1703's complete immutable build/artifact
descriptor, excluding readiness to avoid a circular identity. A separately
governed plan binds that candidate to the compiler binary and source revision.
Its `run` path is relative to the plan file; output paths in the run manifest
are relative to that manifest. Absolute paths are also accepted.

```json
{
  "schemaVersion": 1,
  "candidate": "<64 lowercase hex characters>",
  "sourceRevision": "<full lowercase Git commit>",
  "compilerSha256": "<64 lowercase hex characters>",
  "runtimeSha256": "<Calor.Runtime.dll SHA-256>",
  "managedZ3Sha256": "<Microsoft.Z3.dll SHA-256>",
  "nativeZ3Sha256": "<loaded native Z3 image SHA-256>",
  "repetitions": 2,
  "run": "../retained/readiness-run.json",
  "validations": [{
    "id": "component-controls",
    "assembly": "Component.Acceptance.Tests.dll",
    "tests": ["<exact TRX test ID for each result, including theory multiplicity>"],
    "controls": [
      "known-invalid-implementation", "unavailable-solver", "missing-result",
      "stale-evidence", "invalid-harness", "semantic-regression"
    ]
  }]
}
```

Before final acceptance, the actual acceptance owner must define and protect
the test assembly, input selection, exact test-ID multiset and expected
behavior of these controls. A control test passes by demonstrating that the
invalid implementation or evidence is rejected, not by accepting its output.
The six names declare required coverage; **names alone do not prove that a
test exercises a control**. Review the independently controlled tests. Multiple
validation groups can partition this coverage; their union must be exactly
these six kinds. No omitted, additional or duplicated result group is accepted.

The controlled runner records actual process exits and writes the following
manifest. Each validation attempt must execute exactly the planned results,
all passing, with no skipped or empty runs and only the planned assembly.

```json
{
  "schemaVersion": 1,
  "candidate": "<same candidate digest>",
  "sweeps": [
    {"directory": "sweep-1"},
    {"directory": "sweep-2"}
  ],
  "validations": [{
    "id": "component-controls",
    "attempts": [
      {"candidate": "<same digest>", "exitCode": 0, "trx": "first.trx"},
      {"candidate": "<same digest>", "exitCode": 0, "trx": "second.trx"}
    ]
  }]
}
```

Two full attempts are the selected repeatability check: the same immutable
candidate and planned tests run twice, whether the first attempt passes or
fails. This detects a disagreeing second execution without retry-until-green
selection. A failed first attempt still fails readiness. Missing attempts,
the same sweep directory twice, or reuse of a TRX file are refused. This is
not evidence of long-term reliability or an additional observation day.

Protect the checker, plan, test definitions, runner, expected identities,
compiler and registered packet outside the implementation agent's write
authority. Verify the runner actually tests the candidate's installed/published
bytes. Receipts and digests are traceability, not attestation: a malicious runner
can forge results or copy them into different directories. This offline checker
does not authenticate a hosting service or prove that tests ran on the named
artifact. Unavailable independent control blocks pilot release; it is not
replaced by creator or agent self-approval. A future requirement change needs
its actual authorized owner's approval for the specific revision.

## Soundness scope and failure kinds

Each sweep directory is an unchanged output of
[`run-soundness-sweep.sh`](../../scripts/run-soundness-sweep.sh), including
`exit-status.json` and `results/`. Do not pass only its green summary. Pins in
all three slots must identify the planned source revision, compiler, runtime,
managed Z3 and actually loaded native Z3 image, available solver, and `osx-arm64`.
The native identity comes from `processLoadedZ3` under `binaryDirectory`,
not the optional `nativeZ3Path` lookup (which may be null on a healthy run).
The sweep is
**macOS ARM64 only**, not a deployment-platform matrix. The trusted checker's
current registered packet and expected verdicts govern rejudging.

The existing gate checks actual run/report exits, availability and mutation
controls, known counterexamples, retained attempts and late observations.
Readiness additionally requires every registered case in B1/N1 and every
positive, negative and retrospective control in P845. It refuses duplicate
case IDs, incomplete or stale raw-attempt payloads, unreferenced attempts,
and summaries that disagree with the raw observations. It recomputes the
combined class from the ordered attempts: a late false proof takes priority,
and a timeout followed by a proof is flaky, not a stable proof. The existing gate's
refusal and timeout semantics are unchanged. Readiness reports
`verifier-finding`, `invalid-evidence`, `verdict-change`, and timeout-related
differences separately; unknown/refusal never becomes a proof. Missing or
malformed files, stale candidate/compiler/source identity, unavailable solver
and failed/skipped validation all block readiness.

#1694 dispositioned the original receiver and porting failures through
#1936, #1939 and #1941; #1946 froze the successor packet. Its
[closing record](https://github.com/juanmicrosoft/calor/issues/1694#issuecomment-7453214011)
claims freeze fitness, not a green frozen packet. The
[December 21 scheduled sweep](https://github.com/juanmicrosoft/calor/actions/runs/50830598528/job/156876500126)
passed; its retained artifact is `soundness-sweep-50830598528-1`. This is a
historical health observation, not readiness for a future candidate or a
14-day streak claim. Future candidates must supply their own fresh results.
The scheduled sweep continuously checks its registered scope; independently
defined pilot controls and the two-attempt readiness check run per candidate.

Run the executable missing/invalid/stale/finding controls with
`python3 scripts/test_evidence_readiness.py`. Existing PR CI runs them in
`calor-first-guard`. They are synthetic engineering controls, not evidence that
an external maintainer completed an exercise. No sweep case, oracle, verdict,
registration, gate threshold, or release publication workflow is changed.
