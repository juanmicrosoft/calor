# Calor Editions

An **edition** is a named set of accepted spellings and default-on hard errors.
The **edition marker** is the optional module-body line by which a `.calr` module
states which edition it is written in. Design record:
`docs/design/0.32-edition-marker.md`.

## Current state

**The first edition is `2026`.** It is declared by `docs/plans/0.33-edition-reaffirmation.md`
(#1846) and is the language of the 0.33 release. The compatibility promise below applies to
every module, with or without a marker: a module without a marker is read as the first
edition, permanently.

The compiler accepts `edition 2026` once `2026` is added to `Editions.Declared` in
`src/Calor.Compiler/SemanticsVersion.cs`, in a follow-up to the declaration. Until then the
marker is rejected with `Calor0706`, so omit it. No opt-in name exists, so every opt-in is
`Calor0709`.

## Compatibility promise

1. A module that compiles under the edition keeps compiling, with the same meaning, under
   every later compiler that supports the edition. No accepted spelling is removed or given a
   new meaning.
2. Additive syntax is allowed when no module that compiled before stops compiling or changes
   meaning. Reserving a word that could be used as an identifier is not additive.
3. A new default-on hard error on a module that compiles under the edition is a breaking
   change. New checks arrive as warnings, through a per-module opt-in on the marker line, or in
   a new edition.
4. Any later breaking change is a new edition. It ships with a `calor fix` rule that migrates
   fixtures, benchmark pairs and documentation in the same change.
5. **Older editions.** Once a newer edition exists, a compiler keeps accepting an older
   edition's modules for at least one full minor release. Removal needs that notice and a
   shipped rewriter.
6. **Soundness fixes.** A fix that withdraws an unsound acceptance may reject a program inside
   the edition. Examples are a false proof, an unsound built-in effect contract or namespace
   default, or an effect the compiler failed to charge. The fix ships with a release note, a
   suggested fix for affected programs, and at least a report-only `calor fix --migrate` rule.
   The exemption does not tighten an assumption listed under "Built-in Contracts That Are
   Assumptions" in the effects reference. Tightening one needs a per-module opt-in or a new
   edition.
7. **Tool layout.** A change to how the tools treat files or what a command writes, with no
   change to the language, is not covered. Such a change is listed in the release notes. The
   first is #1825: top-level `tests/*.calr` files are test sources for `calor test`,
   `calor check` and `calor_check`.
8. **Additive spellings to expect.** The converter learns more C# constructs in 0.34, and new
   spellings for them are expected. They are additive under point 2 and are chosen under the
   fewest-tokens rule as #1785 amends it.
9. **Not promised:** the text of generated C#, diagnostic wording, warnings, and
   `calor convert` output. A module-level `invariant` is accepted and not enforced.
   Enforcement may arrive only through a per-module opt-in or in a new edition. A warning on
   its use (`Calor0303`) is allowed inside the edition.

## Syntax

```calor-fragment
  edition 2026
  func Total public () → int
```

The marker is indented as a module-body line, directly under `module Orders`.

```
edition-line := "edition" edition-name opt-in*      (one source line)
edition-name := integer literal                      (the declared year)
opt-in       := lowercase identifier
```

- The marker is a module-body line placed before the module's first member
  declaration. It may follow or precede `semver`, `using` and `namespace using`
  lines.
- At most one marker per module.
- The edition name is a plain decimal integer: no sign, leading zero, suffix,
  separator or quotes.
- Opt-in names follow the edition name on the same line, separated by spaces.
  Each is a lowercase name (`a`-`z`, then letters or digits).
- `edition` is **not** a reserved word. It is recognised only as the first token
  of a module-body line, so a function, parameter, local or member named
  `edition` still compiles.

## What the marker changes

- **Under the first edition: nothing.** A module carrying the first edition's
  marker generates the same C# as the same module without it.
- **Opt-ins** turn one rejecting check on for that module only. The first issue
  that ships an opt-in check adds the name table and its name; that issue owns the
  name, its diagnostic, any `calor fix` rule, and tests for the module with and
  without the name. A name keeps its meaning for the whole edition.
- **Not gated:** evaluation semantics (that is `semver`, see
  [versioning.md](versioning.md)), effect enforcement flags, and anything a
  project or command-line option already controls.

The converter never writes a marker: a converted module is the first edition.

## Diagnostics

The parser reports these, as it reports `semver`, so compilation, the language
server, `calor self-check` and MCP compilation share one verdict.

| Code | Severity | Condition |
|:-----|:---------|:----------|
| Calor0706 | Error | Unknown edition: a well-formed name this compiler does not know. No C# is generated |
| Calor0707 | Error | Malformed marker: no name, a name that is not a plain integer, an opt-in that is not a lowercase name, or a marker after the first member declaration |
| Calor0708 | Error | A second marker in the same module |
| Calor0709 | Error | An unknown or repeated opt-in name |

<!-- drift:ignore -->
Calor0703 to Calor0705 stay unused: they meant verification results before those
were renumbered to Calor0713 to Calor0715.

## Representation

- `ModuleNode.DeclaredEdition` holds the first well-formed marker as a
  `ModuleEditionDeclaration` (edition, opt-in names, and whether it preceded the
  `semver` line).
- `CalorEmitter` writes the marker back in its order relative to `semver`.
- `calor format` leaves the line unchanged.
