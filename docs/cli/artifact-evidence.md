---
layout: default
title: Artifact evidence
parent: CLI Reference
---

# Artifact-linked release evidence

`scripts/artifact_evidence.py` binds one declared build scope to its final
assembly/package/deployment bytes. It runs the existing #1853 inventory and
`calor review-packet`, retaining their original stdout, stderr and process exits.
It does not introduce another proof counter, approval mechanism or evidence
platform. Build-state observations and the existing reproducible-build checks
remain separate: a cache hit is not a test result, and a matching digest is not
a proof that the compiler translated the specification correctly.

**Pilot inventory repeat: not run: no pilot component.** The
[#1833 checkpoint](https://github.com/juanmicrosoft/calor/blob/52f85d776bd369076c4e40d9795b5f26031637e6/docs/plans/0.33-adopter-checkpoint.md)
still holds pilot-specific work. Engineering controls do not supply pilot
counts, satisfy 0.36 exit, or authorize release. #1703 stays open.

## Capture the actual final build

Use a trusted compiler, unchanged inventory host and controlled build runner.
Build and publish/pack first. Select the **final** files that will be installed,
not an intermediate assembly before trimming, signing, packaging or rewriting.
Record the executed build/publish/pack commands and effective settings in
`buildOptions`; include their project/import/response files in `build` inputs.
Declare runtime, architecture and target-framework assumptions in `target`.
Capture resolved dependency bytes as well as lock/resolution files, including
references used by verification. Copy external toolchain/reference inputs into
the controlled staging root when needed; symlinks are refused.

An example capture configuration follows. All paths are relative to `--root`,
which is a Git checkout at `sourceRevision`. Source, spec, build and acceptance
inputs must match that commit's bytes. `baselineRef` is the independently chosen
full base commit for the existing classifier/review packet, not an author-selected
shortcut around obligation governance.

Use the inventory host's single colocated build output for the compiler,
counter, `Calor.Runtime.dll` and solver binaries, not mixed installations.

```json
{
  "schemaVersion": 1,
  "sourceRevision": "<full lowercase Git commit>",
  "baselineRef": "<full independently chosen base commit>",
  "compiler": "toolchain/calor.dll",
  "counter": "toolchain/Calor.ProofInventory.dll",
  "buildOptions": {
    "commands": ["dotnet build Component.csproj -c Release", "dotnet publish Component.csproj -c Release"],
    "configuration": "Release",
    "contractMode": "debug",
    "verification": "contracts and refinements"
  },
  "target": {"tfm": "net10.0", "rid": "osx-arm64", "runtime": "<actual runtime identity>"},
  "assumptions": [
    "Trusted compiler, .NET runtime, dependencies and controlled build runner",
    "Checked integer and UTF-16 string models; library model boundaries remain in inventory"
  ],
  "inputs": [
    {"role": "source", "path": "lib/component.calr"},
    {"role": "spec", "path": "requirements"},
    {"role": "spec", "path": "spec-support"},
    {"role": "spec", "path": ".calor"},
    {"role": "validation-input", "path": "acceptance"},
    {"role": "build", "path": "Component.csproj"},
    {"role": "dependency", "path": "obj/project.assets.json"},
    {"role": "dependency", "path": "resolved-references"},
    {"role": "toolchain", "path": "toolchain"},
    {"role": "generated", "path": "obj/calor/component.g.cs"},
    {"role": "build-state", "path": "obj/calor/.calor-build-state.json"},
    {"role": "artifact", "path": "publish"}
  ],
  "outputs": [{
    "source": "lib/component.calr",
    "generated": "obj/calor/component.g.cs",
    "state": "obj/calor/.calor-build-state.json",
    "key": "lib/component.calr"
  }]
}
```

Select every applicable input, including sidecars, manifests, transitive spec
helpers, SDK/compiler/runtime binaries, lockfiles, build imports and validation
oracles. A directory selection detects added/deleted files; a single-file
selection covers only that file. For committed roles, each selected directory's
file membership must also exactly match `sourceRevision`, so a file deleted
before capture cannot silently leave the evidence scope. Capture every final
deployment file, including package/archive bytes when that is what is installed. For multiple outputs,
list one source/generated/state-key link per source. `key` is the exact key
already written by the CLI/MSBuild cache, not necessarily root-relative.

The checker supports build-state format 4.1. Warning-bearing outputs can use
its `validatedOutputs` observation; their source identity comes independently
from the committed source snapshot and inventory. No reusable cache entry or
green validation result is invented. CLI `--cache` writes state only for its
default alongside-input output layout; use the MSBuild task's existing state
when generated outputs live under `obj`.

Optional `project` and `framework` configuration fields are passed to the existing
inventory host for its project context. The script does not add unsupported
counter flags. Its generated-C# digest must exactly match the actual build's
output; differing line directives, references, compiler options or verification
policies fail closed rather than being normalized away. The reviewer packet
remains its existing per-change, contract-focused view, not a replacement for
the inventory's two verification channels.

```bash
python3 scripts/artifact_evidence.py capture \
  --root /staging/candidate --config /protected/capture.json \
  --output /retained/candidate-1
```

The output directory must be new. A generation failure keeps partial reports
and process exits but produces no successful `record.json`. Capture checks
inputs before and after generation. A changed artifact needs a new capture,
not reuse of an old green source verdict.

## Record, status reading and retention

`record.json` stores schema `calor/artifact-evidence/1`, the configuration,
role/path/SHA-256 file inventory and all raw report digests. Its `candidate`
is SHA-256 over canonical descriptor JSON: sorted keys, compact separators,
ASCII escapes and UTF-8 bytes. `inventory.json` is **unchanged #1853 JSON**,
including all eight statuses, per-obligation guards, counts, header, reasons,
diagnostics/counterexamples and `trustRoots`. No second stored status or
substitute count is defined.

Read its statuses once as follows: proved means `proven`, excluding entry
`RefinementSatisfiability` and vacuous sites; tested requires actually passed
contract-derived inputs, which this record does not count or infer from ordinary
tests; assumed means `assumed` with its named assumptions; unknown means
`unknown`, `timeout`, `unsupported` or `unavailable`; unchecked means guard
`none`. Non-proven obligations with guard `emitted`, and `runtime-only` sites,
are runtime-checked, not proved. Raw `refuted` and unavailable outcomes,
unobserved channels, unchecked/vacuous elision, preserved C# and violated trust
roots refuse release evidence. Unknown/refusal with an observed runtime guard
can be recorded without changing its status. Effect containment is reported
only for unchanged `trustRoots.state: "locked"`.

Retain the complete directory, not only `record.json`, in the existing
release-candidate artifact store alongside raw build logs, readiness plans/runs
and reproducible-build outputs. Index it by the externally retained candidate
digest and final artifact digests. The release owner supplies retention and
access policy; for this repository's release bundles the existing 90-day
retention applies. Keep failed attempts separately. Retrieval needs only the
record, declared files at the same relative paths, Git objects for the recorded
revision/base, and retained raw readiness evidence.

## Check at promotion or deployment

```bash
python3 scripts/artifact_evidence.py check \
  --root /staging/candidate --record /retained/candidate-1 \
  --candidate <independently-pinned-candidate-sha256> \
  --plan /protected/readiness-plan.json \
  --output /retained/release-check-1.json
```

The candidate digest must come from the independently controlled handoff,
not be read from an untrusted replacement record. The release owner governs
the readiness plan and exact acceptance/control suite outside implementation
write authority. Check the actual installed/promoted bytes before release use;
copying a checked staging artifact to a different target is a controlled-runner
responsibility, not an attestation supplied by this offline script.

The check rehashes the inputs, generated C#, final artifacts and original
reports, then calls #1704's `validate_readiness` again. It cross-checks the
plan's source/compiler with this record, retains the complete readiness verdict
and raw-input digests, and rechecks artifact identity afterwards. Missing
#1704 code, missing/stale/failed/skipped evidence or reporting failure blocks
release. A post-validation failure keeps the unchanged `readiness` response,
including classified failures, attempts and original raw-input digests. The
wrapper adds its own error under `failures` and returns `ready: false`; it never
replaces that response with a generic error. Readiness is excluded from the
candidate descriptor to avoid a
circular identity; the separately governed plan binds to that candidate.
Its `runtimeSha256`, `managedZ3Sha256` and `nativeZ3Sha256` must also match
the captured Calor runtime and the inventory's actual managed/native solver
identities; a matching compiler alone is insufficient.
Require exit 0 and `ready: true`; exit 1 is refusal and usage errors exit 2.
Never replace a failed attempt with a successful retry.

The separately owned #1704 check retains its macOS ARM64 sweep limitation;
it does not certify every deployment architecture. Neither checker authorizes
obligation/spec/acceptance/budget changes, signs an approval, configures hosting
protections or publishes a release. A trusted runner can still be wrong or
malicious: hashes provide identity, not proof of causal build provenance,
complete dependency discovery or formally verified compilation. An independent
owner must review scope and actual artifact execution before pilot use.

Offline controls: `python3 scripts/test_artifact_evidence.py`.
After building `tools/Calor.ProofInventory` in Release, run
`python3 scripts/test_artifact_evidence_integration.py`. This builds and executes
an actual synthetic assembly, covers checked overflow and UTF-16 library
behavior, invokes the unchanged inventory/packet, and rejects swapped final
bytes. These are engineering regressions, not a pilot run or compiler proof.
