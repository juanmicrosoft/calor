---
layout: default
title: classify-change
parent: CLI Reference
permalink: /cli/classify-change/
---

# calor classify-change

Run a **trusted build** of Calor in a trusted local Git repository containing
both commits. Supply the protected base and the exact proposed head, not a
base chosen by the author. No checkout of the proposal is needed.

```bash
calor classify-change <base> <head> [--approval /outside/repo/approval.json]
```

The command resolves refs once, reads committed trees and blobs, and prints
one JSON object. It does not fetch, invoke the hosting API, evaluate MSBuild,
run proposed code or tests, or update identities. Uncommitted edits do not
count. The caller must require a successful exit **and** a valid report for
the requested pair; missing output, a timeout or an invocation failure is
not a pass.

| Exit | `classification` | Meaning |
|---|---|---|
| 0 | `implementation-only` | No protected difference found. |
| 0 | `obligation-changing` | The independent signature verified for this pair. |
| 1 | `obligation-changing` | Approval absent, stale or invalid. An invalid supplied signature also fails an implementation-only comparison. |
| 2 | `indeterminate` | Bad input, unavailable objects, unsupported policy, invalid source or unresolved identities. Approval cannot clear this. |

For a decided comparison, `base` and `head` are full commit IDs. `findings`
lists paths and reasons, with persisted declaration IDs and before/after
SHA-256 digests for declaration differences. `approved` reports signature
verification, **not** implementation correctness. Review the identified
declarations and protected file diffs separately from implementation evidence.

## Base policy

Commit `.calor/obligations.json` at the Git root **before** accepting proposals.
For example, this policy permits classification but no signed exceptions until
the owner adds an `approvalPublicKey`:

```json
{
  "protectedPaths": [
    "requirements/", "spec-support/", "acceptance/", "budgets.json",
    "eng/checker/", "eng/acceptance-runner/", "eng/baseline/",
    "eng/build/", ".github/", ".calor/config.json"
  ],
  "trustRoots": "unlocked"
}
```

`protectedPaths` is a nonempty list of literal repository-relative file or
directory paths (slash separators, case-insensitive, no globs). Include all
transitive specification helpers, custom build imports and scripts, tool
pins, bypass configuration, test inputs and expected outputs. Protect an
entire file if a claim depends on its implementation. The command does not
infer those dependencies. The **base** policy governs even a proposed policy
or key rotation. Missing policy fails closed.

The policy itself, `.github/CODEOWNERS`, `.github/workflows/`, identity
sidecars, `*.calor-effects.json`, `.cs` files, symlinks and submodules are
always protected. Changes to `*proj`, `.props`, `.targets`, `.tasks` and
`.rsp` files require approval as a whole: changing a condition or import can
alter `CalorEnforceEffects` or `CalorPermissiveEffects` indirectly.

For each changed `.calr` file, commit the matching [identity sidecar](../ids/)
in each revision. The nearest enclosing `.calor/ids.json` must match the
parsed declarations. The comparison never invents IDs or pairs by line
number. It compares callable headers (including parameter refinements),
postconditions, module invariants and effect rows, including class members.
Token hashes ignore whitespace and comments but preserve literal spelling
and token boundaries. Postconditions and invariants are sorted as multisets;
the checker does not try to prove arbitrary logical equivalence. Strengthening,
removal, signature edits and identity changes also require review. Files with
preserved C#, assumptions or proof statements are protected as a whole.
Private contracts receive the same review; require applicable verification
and check for new assumptions or demotions separately, even after approval.

This is **change-only** (`trustRoots: "unlocked"`). It does not certify
existing manifests, enforcement settings, `extern` declarations or C# in
the head. `locked` is unsupported and fails closed, not a request to fall
back to change-only. The roadmap's separate locked-state gate remains open.

## Independent approval

The policy owner pins `approvalPublicKey` as base64 DER SubjectPublicKeyInfo
for an independent reviewer's ECDSA key (use P-256). Only the reviewer holds
the private key. After reviewing the exact pair, the reviewer signs the
following UTF-8 bytes with ECDSA/SHA-256, using LF including the final LF:

```text
calor-obligations-v1
<full lowercase base commit ID>
<full lowercase head commit ID>
```

Supply the record from a trusted location outside the worktree. The signature
is base64 of the ASN.1 DER sequence of the two ECDSA integers.

```json
{"base":"<base ID>","head":"<head ID>","signature":"<base64 DER>"}
```

Never place signing credentials in the checker, CI job or agent workspace.
A proposed key, an approval file in the tree or a passing test cannot grant
approval. Any new commit or changed base requires a new signature.

For example, deleting `System.Array.Sort(items)`, weakening the ordering
postcondition to `true` and reversing the expected output produces both a
`postcondition` and a `protected-path` finding. A body-only optimization can
pass this gate, but must still pass independent acceptance tests. Reproduce
these cases offline with `dotnet test tests/Calor.Compiler.Tests/ --no-restore
--filter FullyQualifiedName~ClassifyChangeCliTests` after building locally.

## Hosting boundary

Use a trusted runner and Git configuration outside the proposal. Pin the
checker and acceptance runner independently of the head. Map protected paths
to independent owners in CODEOWNERS and require the check and fresh reviews
on the actual merge candidate. Verify effective rulesets, actor permissions,
bypass lists and who can change the runner or baseline; CODEOWNERS alone
does not enforce this. If controls cannot be verified, require a manual gate
and report that limitation. Administrators able to replace policy, keys,
checks or branch rules retain that authority. This command neither inspects
nor enables hosting controls.
