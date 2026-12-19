# Kernel mutation generator

Enumerate the [prospective D06 operators](../../bench/proof-yield/README.md#prospective-mutation-design)
from the repository root with .NET 10 and the normal verified Z3 build assets:

```sh
dotnet build tools/Calor.KernelMutations -c Release -p:RestoreLockedMode=true
dotnet tools/Calor.KernelMutations/bin/Release/net10.0/Calor.KernelMutations.dll > /tmp/kernel-mutations.json
python3 scripts/test_kernel_mutations.py
```

The default run checks the SHA-256 of each of the 11 `kernel` / `hand` inputs
against `bench/proof-yield/manifest.json`. It parses the originals and binds
addition types. It never rewrites inputs, builds mutants, invokes a verifier,
or runs a pair suite. `--source FILE` is for isolated syntax fixtures only:
it hashes the supplied bytes instead of checking a frozen hash and emits no seeds.

`files` lists original hashes and callable counts, including private helpers.
Each `generated` row is a single edit against the named original, **not** the
previous row. `callableStart`, `start` and exclusive `end` are zero-based UTF-8
byte offsets, including any BOM. Reconstruct a produced program in Python with
`original[:e["start"]] + e["replacement"].encode("utf-8") + original[e["end"]:]`,
where `e = row["edit"]`. Check `sourceSha256` before and `mutantSha256` after.
Keep the exact replacement, family, coordinates, logical path, original hash
and `variant` together: identical branch arms can have different ordinals.
Rows sort by path, declaration start, start, end, family and replacement
(ordinal strings), then variant to break ties. `duplicateOf` points to the
first matching generated row ID for that input. Duplicates remain in `produced`.

A branch is one AST `if` chain. Arm numbers start at 1 and include each
`else if` and explicit `else` in source order; `remove` drops the entire chain.
Arithmetic edits exchange only the operator token, including on string `+`.
Swaps move grouped operands intact and parenthesize ungrouped binary children.
Missing returns, type errors and out-of-range literals are still produced;
generation does not classify validity or catch channels.

Exit 2 means incomplete enumeration: retain rows with null replacement and
hash, and inspect `reason` (for example an unresolved addition type).
`produced + unproduced` counts only `generated`. Input errors such as a hash
mismatch fail the run rather than emit a partial table.

`seeded` has its own row IDs and no share of that denominator. Each W5B edit
translates only the original `f003` predicate to active syntax, preserving the
hand file's contracts and complete implementation. The row records the legacy
starter path, exact SHA-256, declaration ID and original predicate. The starters
are not independent samples and are never substituted for the hand files.
