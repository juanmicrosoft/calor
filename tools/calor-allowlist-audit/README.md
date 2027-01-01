# calor-allowlist-audit

The **dogfood utility** (roadmap-v0.13-v0.15 §2.2): a real in-repo tool whose
only source is Calor.

## What it does

Audits `.calor-csharp-allowlist` against the rules that file states in prose but
nothing enforced. The Calor-first guard (`scripts/check-calor-first-diff.sh`)
*reads* the allowlist; it never validates it. So a deleted or renamed C# file
leaves a permanent, silent permission behind — the guard keeps honouring an
entry for a path nothing occupies.

Findings, one per defect:

| check | why it matters |
|---|---|
| entry does not exist on disk | a stale entry keeps permission alive for a path nothing occupies |
| entry listed more than once | duplicates hide which justification comment governs the path |
| entry contains a wildcard | the allowlist's own rule is "keep entries specific; no directory wildcards" |
| entry is not a `.cs` path | the guard only inspects `*.cs`, so the entry can never match |
| entry is under a structurally exempt tree | `tests/`, `bench/`, and `tools/Calor.RoundTrip.Harness/` are already exempt, so the entry grants nothing and misleads a reader into thinking permission was needed |

Existence is only reported for an otherwise well-formed path — a wildcard or
non-`.cs` entry gets one finding, not two about the same defect.

## Pending entries

The Calor-first guard requires an allowlist entry to land **before** the PR that
adds the C# file. Taken together with the staleness check above, that deadlocks:
the guard demands the entry first, and this audit fails it for not existing yet.
The deadlock was real — it blocked the first new `src/` file after this utility
became blocking.

A `# pending` comment on the line immediately above an entry marks it as
pre-registered:

```
# pending: lands with the S1 index PR
src/Calor.Compiler/Indexing/ProjectIndex.cs
```

The guard is unaffected (it skips comments, and the entry still grants
permission). This audit reports the entry informationally instead of failing.

**Pending is a temporary state and clears itself:** once the file exists, a
still-marked entry is a *finding* — remove the marker. Otherwise the entry would
keep its exemption from the staleness check forever, reopening the very hole
this audit exists to close. The marker applies to exactly one entry; a blank
line or any other comment clears it.

Exit code is `0` when clean, `1` on findings, `2` if the allowlist is missing.
Run it from the repository root.

```
dotnet build tools/calor-allowlist-audit/CalorAllowlistAudit.csproj -c Release
dotnet tools/calor-allowlist-audit/bin/Release/net10.0/calor-allowlist-audit.dll
```

## Internal .NET tool pilot (0.37A)

CI still runs the built DLL and the emergency guard. It also packs the same
Calor project, installs the tool from a temporary local-only NuGet feed with
an empty package cache, and runs the installed command on the real repository.
The package check compares the installed assemblies and runtime configuration
with the archive, then runs all 28 acceptance cases against the installed DLL.
It does not update a global tool, push a package or deploy to production.
Packing is off unless `AllowlistPilotRevision` is supplied.

From a clean checkout with the .NET 10 SDK, Python 3 and the
[verified Z3 assets](../../AGENTS.md#run-tests-locally), run in PowerShell:

```powershell
$revision = git rev-parse HEAD
$project = 'tools\calor-allowlist-audit\CalorAllowlistAudit.csproj'
$feed = Join-Path ([IO.Path]::GetTempPath()) "allowlist-$revision"
dotnet pack $project -c Release -p:RestoreLockedMode=true -p:AllowlistPilotRevision=$revision -o $feed
if ($LASTEXITCODE) { throw 'Packing failed' }
$package = Join-Path $feed "calor-allowlist-audit.0.0.0-pilot.g$revision.nupkg"
python scripts\test_allowlist_package.py $package
```

Record the printed package SHA-256 with the revision and outcome. A version
label is not an attestation. For a recovery rehearsal, use the retained
last-known-good package and the digest from its trusted acceptance record:
`python scripts\test_allowlist_package.py <package> --sha256 <digest>`.
A mismatch stops before installation. Each invocation uses a new disposable
installation; it does not overwrite or promote the candidate.

**Maintenance boundary.** Start with a reproducible failure of this tool.
A stale allowlist entry is a finding for the repository owner, not a reason
to weaken the auditor. Only implementation changes to `allowlist-audit.calr`
are eligible for routine repair. Use a branch and PR. Before running a
proposal, use the [trusted classifier](../../docs/cli/classify-change.md)
from outside the candidate, and require exit 0, the exact current protected
base and proposed head, `implementation-only` and no findings. Recheck after
either commit changes. Keep the tests, project, workflow, sidecar, effects
and acceptance authority outside the repair agent's control. Stop on missing
evidence or an active emergency fork. This package smoke test is not a
protected approval or permission to merge. See the ownership limits below.

## 0.36 maintained-component scope

The project owner approved this component and the following acceptance package
in the 0.36 execution session on 2026-12-27. The exercise tests transfer to a
fresh-context coding agent, not external adoption or recovery without any agent.
The host application is this repository's CI; the public boundary is process
exit status and standard output. There is no library API or whole-application
migration.

The approved improvement is a 1-based allowlist line number on every defect
and informational pending-entry diagnostic:
`.calor-csharp-allowlist:<line>: <entry> — <problem>`.
Keep the existing header, summary, checks, finding counts and exit codes.
Comments and blank lines still count toward physical line numbers. Multiple
defects on an entry share its line number. No speedup is required or claimed.

Acceptance covers clean and missing-file inputs, stale, duplicate, wildcard,
non-C# and structurally exempt entries; pending absent/existing entries;
blank/comment clearing of a marker; and its single-entry scope. Representative
inputs are the real repository allowlist. Fixed synthetic inputs isolate each
rule; they are not external workloads or proof of application correctness.
The acceptance author and implementation author are separate agents. This
does not make the checks independently human-authored or immune to a privileged
agent or administrator.

### Ownership and compatibility

`allowlist-audit.calr` and `.calor/ids.json` are maintained source. The nearest
sidecar identifies declarations; generated C# under `obj/calor/` is build output,
not competing source. The unmarked source uses edition `2026`. Its compatibility
promise is [Calor Editions](../../docs/semantics/editions.md#compatibility-promise)
at commit `072c2f2b3109021eb4a99ba3b1bf59f787a31d72`, including all nine numbered
points and the soundness-fix and tool-layout exceptions. Generated C# and
diagnostic wording are not promised stable by the language edition.

The initial exercised target is macOS ARM64, .NET 10. Baseline SDK: `10.0.405`.
No Linux, Windows, Native AOT, browser or runtime-free deployment is claimed by
this exercise. Existing compiler CI runs on other platforms are not installed
component acceptance there.

Baseline source commit: `072c2f2b3109021eb4a99ba3b1bf59f787a31d72`.
Source SHA-256: `8473553a04f13cee2f77eaccb07564638f0725ad781678492a50a7ae07b65375`.
A clean Release build executed successfully; the real allowlist returned
`41 entries, 0 finding(s)`, exit 0. This is a baseline observation, not final
artifact readiness. The scope contains filesystem reads, console output,
string operations and a mutable `List<string>`; library/runtime behavior is
trusted. It has no authored refinements or postconditions. Do not infer proof
counts or effect containment from a successful build.

### Acceptance and change authority

The project owner controls the requirements above, acceptance inputs, budgets
and approval records. Agents may propose changes but cannot approve their own
governed revisions. Use ordinary Copilot sessions and existing local/CI capacity
only; no new paid experiments, services or infrastructure. Record actual
attempts, elapsed time and available usage; make no comparative cost claim.

The root `.calor/obligations.json` protects the acceptance runner, build and
compiler inputs, CI, budgets and compatibility documents. Run a trusted
`calor classify-change <base> <head>` against a fixed base containing that policy,
before executing the proposal. Missing or indeterminate classification fails;
body-only classification does not establish correctness. The policy has no
approval key, so the classifier permits no signed exceptions. A governed change
needs actual owner review of its exact revision and a separately approved new
baseline; an implementation agent cannot move the baseline itself.

This repository uses custom build imports and ancestor properties outside the
classifier's small locked-head subset. The policy deliberately reports
`trustRoots: unlocked`: it protects differences, not effective MSBuild or effect
manifest state, and supplies no effect-containment claim. Review build settings,
resolved references and actual installed bytes separately. Keep the approved
acceptance revision and checker outside the implementation checkout when running
acceptance. A copied test file or a separate agent is not an access boundary.
If runner or approval protection is unavailable, record that blocker and do not
declare final acceptance. Never give signing credentials to an agent.

The fresh-context integration and recovery exercises, final proof inventory,
candidate-specific readiness and release acceptance remain to be executed.
This scope record is not an exit record or permission to close #1701 to #1707.

### Local installation and frozen acceptance (macOS ARM64)

Run from the repository root in Bash with Git, Python 3, the .NET 10 SDK
(`10.0.405` here) and .NET 10 runtime (`10.0.16` here). Use a new directory
outside the checkout. Stop on any unexpected failure. This procedure used an
existing toolchain and NuGet cache, not a clean machine.

```bash
set -eo pipefail
D=$(mktemp -d)
base=4179b03ded52b160f5ec3811836a0b5e3f25e025
mkdir "$D/scripts"
runner="$D/scripts/test_allowlist_audit.py"
git show "$base:scripts/test_allowlist_audit.py" > "$runner"
printf '%s  %s\n' 101e731a5988072978f4b3a9e2955d314510a43cbfca8540172edea4575d2c61 "$runner" | shasum -a 256 -c -
```

Use the trusted classification procedure above before running a proposal.
For the source-only change, the bootstrap and verifier matched the approved
base. Z3 is a build prerequisite, not part of this installed application.

```bash
src/Calor.Compiler/scripts/download-z3.sh
python3 scripts/verify-z3-assets.py
P=tools/calor-allowlist-audit/CalorAllowlistAudit.csproj
dotnet restore "$P" --locked-mode -p:Configuration=Release
dotnet build "$P" -c Release
dotnet publish "$P" -c Release --no-restore --self-contained false -o "$D/publish"
installDir="$D/installed-osx-arm64-net10"
cp -R "$D/publish" "$installDir"
diff -r "$D/publish" "$installDir"
A="$installDir/calor-allowlist-audit.dll"
dotnet "$A"
ALLOWLIST_AUDIT_DLL="$A" python3 "$runner"
```

Require 28 executed passes, no skips. Keep the entire publish directory,
including `Calor.Runtime.dll`, runtime configuration, dependency manifest and
PDBs. Compare hashes within one checkout: generated `#line` directives include
absolute paths. This is not a cross-checkout reproducibility check.

### Diagnostic limits

These two probes deliberately fail. Use the same shell, a non-root account
and disposable files only. At the line-diagnostics revision, breaking the
call on line 50 produced `Calor0100` at the next token (51:7), not at the
missing argument. An unreadable allowlist caused an unhandled
`UnauthorizedAccessException` in `Main` at `allowlist-audit.calr:50`, not
an ordinary audit finding. This mapping does not establish full debugging
support. There are no authored contract failures to demonstrate.

```bash
mkdir "$D/broken" "$D/unreadable"
sed '50s/ReadAllLines(file)/ReadAllLines( /' tools/calor-allowlist-audit/allowlist-audit.calr > "$D/broken/allowlist-audit.calr"
if dotnet src/Calor.Compiler/bin/Release/net10.0/calor.dll \
  -i "$D/broken/allowlist-audit.calr" -o "$D/broken/out.cs"; then
  echo "Unexpected compile success" >&2; exit 1
else
  test "$?" -eq 1
fi
cp .calor-csharp-allowlist "$D/unreadable/"
chmod 000 "$D/unreadable/.calor-csharp-allowlist"
status=0
(cd "$D/unreadable" && ulimit -c 0 && dotnet "$A") || status=$?
chmod 600 "$D/unreadable/.calor-csharp-allowlist"
test "$status" -eq 134  # SIGABRT as reported by Bash
```

To uninstall only this local copy after inspection:

```bash
rm "$installDir"/calor-allowlist-audit{,.dll,.pdb,.deps.json,.runtimeconfig.json} "$installDir"/Calor.Runtime.{dll,pdb}
rmdir "$installDir"
```

## Emergency C# authority and reconciliation

The normal source of truth is Calor. A generated file is not automatically an
independently buildable or deployable application. Use the following procedure
only for an explicit, recorded emergency handoff:

1. Retain the installed directory, its hashes, source revision, build instructions
   and artifact evidence. Record the incident reproducer and name the temporary
   C# authority, owner and deployment directory. Do not edit the installed binary
   or overwrite the normal `obj/calor/` file in place.
2. Before patching, create `.calor/emergency-csharp.json` inside this utility's
   directory. Record the incident, source revision, original artifact digest and
   fork path in it. Its presence stops this project's `CompileCalorFiles` and
   `CleanCalorFiles` targets, including normal build/publish/clean routes through
   them. Missing or malformed JSON does not grant permission: the guard checks
   presence, not a permissive parsed flag. Direct compiler invocation, marker
   deletion and changed project files remain privileged bypasses controlled by
   the owner, not prevented by this target.
3. Copy the retained generated C# to a **separate directory outside the Calor
   project**. Remove the misleading generated/do-not-edit header from the fork
   and identify its temporary authority. Create a conventional .NET 10 console
   project there with no Calor SDK import or Calor source items. Include all
   actually required runtime/reference dependencies. Build and install it to a
   separate, explicitly selected deployment directory. Prove that the incident
   is fixed and acceptance still passes against those actual installed bytes.
4. Attempt normal Calor generation and clean while the marker exists. Require
   the explicit `Emergency C# authority is active` failure and unchanged fork
   source and installed hashes. Run `python3 scripts/test_allowlist_recovery.py`
   for the automated MSBuild guard control. It deliberately removes unrelated
   compilation dependencies in its disposable project; it tests this guard,
   not a full application rebuild or a production recovery.
5. Treat every previous artifact/proof record as belonging to its old bytes.
   The emergency C# fork has no continuing Calor verification claim. Record its
   new source/build/artifact identities, executed tests, owner handoff and
   limitations separately. Never relabel the old evidence as evidence for it.
6. To return authority, port the repair to `.calr`, review obligation changes
   separately, and retain the fork and incident. With owner authorization,
   remove the marker and regenerate into the normal build directory, not the
   fork. Re-run the incident and fixed acceptance against a freshly installed
   Calor build; regenerate the artifact inventory/readiness. Compare behavior,
   not byte identity between hand-edited and generated C#. Switch deployment
   authority only after those checks pass.

Permanent export follows the same separate-project and evidence-loss rules,
but does not resume normal Calor generation or imply continuing verification.
Document the authority change explicitly. A successful automated guard test
alone is not the observed fresh-context recovery exercise required by #1707.

## Why it is dogfood, mechanically

- The only source is `allowlist-audit.calr`. There is no `.cs` in this
  directory and there never may be.
- Generated C# lands in `obj/calor/` and is gitignored explicitly, not merely by
  the global rule.
- `scripts/check-dogfood-utility.sh` fails CI if any `.cs` or any build output
  becomes tracked here, or if the `.calr` source disappears. Both faults were
  verified to fail the guard.
- The project is in `Calor.sln` and CI **builds and runs** it, so a Calor
  regression that breaks this program breaks the build — the repo genuinely
  depends on a Calor program.

In 0.14 this utility becomes the first migration subject of the 2.0.0 migrator
(§3.3).

## Known language friction

Written down because dogfooding exists to surface it:

- **#929** — the module prose belongs in `§CT`, but a module-level `§CT`
  currently breaks the dedent that closes a later `§IF`, and this program is
  full of `§IF`. The prose sits in a leading `//` comment instead.
- Integer-to-string has no dedicated form; the report line relies on `+`
  concatenation with a string on the left at each step.
- There is no `continue`, so per-entry checks nest under a single
  `§IF{...} (! skip)` rather than skipping early.
