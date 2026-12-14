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
| 1 | Either decided classification | `trustRoots: "violated"` blocks acceptance regardless of approval. |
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

## Locked trust roots

Omit `trustRoots` or use `"unlocked"` for **change-only** checking. To
check the proposed state too, use a base policy like this:

```json
{
  "protectedPaths": ["acceptance/", "requirements/", "eng/"],
  "trustRoots": "locked",
  "lockedPaths": ["src/Kernel/"],
  "manifestDigests": {
    "git:src/Kernel/.calor-effects.json": "<lowercase SHA-256>",
    "git:.calor-effects/local.calor-effects.json": "<lowercase SHA-256>",
    "user:site.calor-effects.json": "<lowercase SHA-256>"
  },
  "generatedOutputs": {
    "src/Kernel/Model.g.cs": "<lowercase SHA-256 of verified generated output>"
  }
}
```

`lockedPaths` uses the same literal path syntax as `protectedPaths`, but
names kernel sources rather than freezing their entire implementation.
Each entry must include at least one `.calr` or `.cs` file in the head.
The two digest maps are optional. A pin is SHA-256 of the **exact file
bytes**, not a Git object ID or a hash of normalized JSON.

Use a trusted, absolute `CALOR_HOME` outside the worktree, with an existing
`manifests` directory. For an explicitly empty user layer, provision an empty
directory there. Run the gate and the independent build with the same
immutable inputs, compiler, SDK, environment and home:

```bash
CALOR_HOME=/trusted/calor-home calor classify-change <base> <head>
```

The lock inspects **unchanged files too**. A base that already contains
an override fails even when compared with itself. The JSON `classification`
still describes the diff; require `trustRoots: "locked"` as well as exit 0.
A violation reports `"violated"` and a `reason` per finding. A valid
signature may set `approved` to true but cannot clear a violation. Fix the
head or change the trusted policy separately; a proposed unlock cannot
govern its own review.

| Scope | Reasons and limits |
|---|---|
| All tracked `*.calor-effects.json` files, including project and solution layers, plus top-level user manifests | `builtin-override` rejects replacement of a normalized built-in type (the resolver replaces the entire type) or overlap with a built-in namespace default, even when pinned. `manifest-not-pinned` rejects other files without a matching pin. Malformed, unsupported or unavailable inputs fail as `manifest-indeterminate` or `user-manifests-indeterminate`. |
| Repository build inputs and environment | `permissive-effects` and `enforcement-disabled` reject unsafe values anywhere, even if a later assignment would reverse them. The trusted Calor defaults are enforcement on and permissive mode off. `build-indeterminate` rejects response files, conditional or computed settings, imports, custom targets and other unsupported MSBuild forms. |
| Locked sources | `extern` denies the declaration form, **not** an inference about whether a caller is charged its effects. `preserved-csharp` rejects raw frames. `unverified-csharp` rejects `.cs` without an exact, path-specific base attestation. `source-indeterminate`, `csharp-indeterminate` and `locked-path-missing` reject invalid or unavailable inputs. |
| Whole tree | Symlinks and submodules fail as `indirect-input-indeterminate`; other unresolved checks fail as `lock-indeterminate`. |

The static build subset is intentionally small: literal `Project` and
`PropertyGroup` elements, optional `Microsoft.NET.Sdk` or `Calor.Sdk`,
the two enforcement flags and simple `TargetFramework`, `OutputType`,
`Nullable` and `ImplicitUsings` properties. There is no MSBuild evaluation.
Supply a controlled runner with no additional flags, untracked imports,
external overrides or ambient build files. Repository-wide scanning can
reject unrelated projects. Do not infer the state of an arbitrary build
from a passing result.

Only pin a generated output after independently reproducing it with a
trusted generator. A filename, comment or head assertion is not evidence.
The gate checks the attested bytes, not generator provenance; it rejects
conditional C# it cannot inspect completely. The lock is not a sandbox or
a runtime guarantee. Whoever can write the effective policy or CI
configuration can remove it. Protect both at the host.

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
