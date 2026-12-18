# Ordinary corpus contract authoring

Author the independent `agent` contract layer for the eight corpus files listed
in `../corpus-authoring-inputs.json`. This is ordinary coding-session authoring,
not a benchmark or paid experiment. No iteration, cost or success metric is
collected from the authoring session.

The milestone user's requirement includes: "Freeze the immutable entry compiler
and collect the complete required before measurement before merging any
proof-affecting changes." This task does not merge anything or measure proofs.
The user accepted the #1843 two-layer authoring protocol. Its relevant rule is:
"the same starting files given to one coding agent with
`docs/syntax-reference/current-language.md` and a prompt committed beside the
manifest. Record the model id. Contracts that do not compile are removed and
counted. There is no floor: an empty layer is recorded and the issue still
closes."

## Inputs and permitted writes

Session files root:
`<files-root>/`.
The original and agent copies are under
`proof-yield-preparation/corpus/<project>/{original,agent}/<output>.txt`.
Read `corpus-authoring-inputs.json` for the eight exact paths and raw hashes.
Those are native converted files from the #1853 workflow record candidate
`cfe5ac774c0603732c6eb12ec6cb7bdec7f78803`, run 50173321939. Its archived source
bytes were compared with immutable entry compiler E's output and matched.
The final counter merge C and whole measurement freeze are still pending.

Read the current syntax reference in the repository. Read only the original
and agent corpus copies, not the independent hand layer or the parent's
kernel specifications. Do not edit the repository, originals, hand files,
toolchain or helper source. Write only the eight `agent` files and
`proof-yield-preparation/agent-authoring-result.json`.

## Contract task

Add useful, true parameter refinements or postconditions to relevant declared
public members with int, string, array or List<T> parameters/results, including
declared-public members inside internal types. You may add useful contracts to
other relevant members too. Record an explicit per-member omission when the
language or unchanged implementation gives no defensible contract. Properties,
constructors and interface-like boundaries are not silently omitted. An empty
layer is legitimate.

Preserve every original body, effect row, declaration name, modifier, constant,
import, raw directive and existing contract. Do not lift throw guards with a
tool, invent model support, rewrite a body to fit a contract or add tautologies
to fill coverage. Do not impose an arbitrary narrower input domain simply to
make verification easy. A necessary intended-domain restriction must be
explained explicitly. Do not assume a constructor supports a postcondition,
or that an auto-property can enforce one, without checking unchanged E.
Distinguish normal-return truth from exception freedom. Consider null inputs
even where a C# spelling is nonnullable, aliases, overflow and nullable results.

Do not invoke proof verification, the proof inventory, Z3, a benchmark harness
or a model API. Do not inspect solver results or optimize for Provable output.
Authoring-time default compilation and ordinary CLR truth checks are allowed.

## Compilation

Unchanged E is published in `entry-compiler-E/`, commit
`c42bbabf174c2dc0b81693da4cb17ed3fdf31740`; calor.dll SHA-256 is
`8b8dc9ac00cdd7e25bb999dc72b412d1e8c5e696aa6fe04bfa2c2f3e70637a8b`.
The already-built read-only helper is `selection-probe/`; passing explicit
source files calls `Program.Compile` with default options only:

```
dotnet run --no-build --project <files-root>/selection-probe -- <agent-file> ...
```

Do not rebuild or modify that shared helper. If your added contracts cause
default compilation errors, remove them and count the removed source clauses,
retaining exact diagnostic codes/reasons. Original files already passed this
default compilation condition. Do not treat compilation as proof.

## Result and stop

Write your actual runtime model ID, all authored clauses by member and source,
per-member omissions/reasons, any domain restrictions, and the number and
reasons/codes for removed noncompiling contracts. Identify unchanged files.
Preserve source hashes and report only actual checks. Do not claim this is
frozen, hand-authored by a human, proof yield, mutation evidence or release
completion. Stop after the eight files compile and the authoring result is
saved. Do not create a commit or PR.
