---
layout: default
title: Public Calor
parent: Contributing
nav_order: 2
---

# Public Calor

This page states which Calor source the project publishes. It is a proposal (#1839): the
maintainer accepts or changes it by approving the pull request that adds it.

## 1. Scope

*Public Calor* is any `.calr` file or fenced Calor program that the project shows as an
example or ships:

- `samples/`;
- fenced Calor in `docs/` and in `website/content/`;
- the teaching programs (`src/Calor.Compiler/Resources/Teaching/reference.json`) and the
  example bank (`src/Calor.Compiler/Resources/Teaching/example-bank.json`, #1835);
- files written by `calor init` (today only the `--starter` file, `Branching.calr`, and the
  primer programs that `--primer inline` copies into the agent file);
- anything published outside the repository as a corpus or dataset.

Test fixtures, benchmark pairs, archived run outputs and the paths on the legacy-dialect
allowlist (`tests/TestData/ActiveSyntax/inputs.json`, #1763) are not public Calor.

## 2. Admission

A program is admitted only when all four conditions hold.

| Condition | Meaning |
|:----------|:--------|
| Original | Written for the project, not produced by `calor convert` or `calor migrate` from third-party source, and contributed under the project licence (Apache-2.0). |
| Formatted | `calor format --check` exits 0 on it. |
| Lint-clean | `calor lint --check` exits 0 on it. This covers the canonical-usage findings `Calor1305` and `Calor1306`. |
| Run in CI | A CI check compiles it. When it has a recorded *expectation*, the check also executes it and compares the result. An expectation is a call with its arguments and the expected return value, exception type or console output, as #1745 defines it for the teaching programs. |

## 3. Converted open-source code is not published

The round-trip corpus is three open-source C# projects under `bench/corpus/`: MediatR,
Serilog and FluentValidation, each recorded as Apache-2.0. CI runs convert them to Calor.
That output is neither committed nor published, for two reasons:

- **Notices.** Apache-2.0 lets you redistribute a modified file only with a copy of the
  licence, a notice that the file was changed, the original copyright notices and the NOTICE
  text. The converter keeps XML documentation comments and no other comments, so a licence
  header in a source file is dropped.
- **Quality.** Converted code is not canonical Calor. The converter writes no
  postconditions and hoists sub-expressions into temporaries (#1742), and the canonical-usage
  lint has been run on the output of one corpus project only (#1747).

Publishing converted code is a maintainer decision. Two things must exist before it is taken:

1. a manifest with one row per published file: source project, tag and commit, licence,
   copyright notice, NOTICE text, and a statement that conversion changed the file;
2. a converter test showing that a source file's header comment survives conversion.

## 4. Hygiene

Every public `.calr` file outside the legacy-dialect allowlist is in the current syntax and
in canonical form. Canonical form means the formatted and lint-clean conditions of item 2.

## 5. Training prior

Public Calor may one day give models a prior for the language. The roadmap treats that as a
by-product: rule 5 of the plan of record (`docs/plans/roadmap-0.31-0.39.md`) lets no
acceptance criterion depend on models having learned Calor.

## 6. Enforcement

Each cell names the check that enforces a condition today, or says "not enforced". "The
docs check" is `calor self-check docs`, run by the "self-check docs" step of
`.github/workflows/test.yml`.

| Surface | Original | Formatted | Lint-clean | Run in CI |
|:--------|:---------|:----------|:-----------|:----------|
| `samples/` | Not enforced (review only). | Not enforced. No workflow runs `calor format` on `samples/`. | Not enforced. No workflow runs `calor lint` on `samples/`. | Compiled, not executed: `Sample_CompilesWithoutErrorsOrTypeWarnings` (`tests/Calor.Compiler.Tests/BenchCorpusCompilesTests.cs:129`) and the "Run Tier 1 (samples/ corpus)" step of `test.yml`. No sample has a recorded expectation. |
| Fenced Calor in `docs/` | Not enforced. | Not enforced. | Not enforced. | Part. Check 6 of the docs check parses, but does not compile, the complete programs in `CLAUDE.md`, `docs/syntax-reference/*.md`, `docs/cli/*.md` and undated `docs/semantics/*.md`. `docs/syntax-reference/current-language.md` is generated from the teaching programs and is covered by their row. Programs in other files under `docs/` are not checked. |
| Fenced Calor in `website/content/` | Not enforced. | Not enforced. | Not enforced. | Part. Check 12 of the docs check compiles complete programs in `website/content/**/*.mdx` (historical changelog excluded). `PublicNativeReference_CompilesPositiveAndExactNegativeExamples` (`tests/Calor.Compiler.Tests/DocDriftCheckerTests.cs:260`) also executes the programs of two pages, `semantics/normal-form.mdx` and `structure-tags.mdx`, and compares results. Programs on other pages are compiled, not executed. |
| Teaching programs and example bank | Not enforced by a check. The 16 whole-task bank programs were written for the bank (#1835). | `ExampleBankTests.EveryProgram_IsFormattedAndLintClean`. | `ExampleBankTests.EveryProgram_IsFormattedAndLintClean`. | Check 11 of the docs check and `ExampleBankTests.Program_CompilesToValidCSharp` compile every program. `TeachingReferenceExecutionTests` and `ExampleBankTests.BankProgram_ExecutesEveryExpectation` execute every program that has an expectation; the rest carry a one-line "cannot run" reason. |
| Files written by `calor init` | Inherited: each file is a teaching program. | Inherited from the bank row: `ExampleBankTests.InitStarter_IsByteIdenticalToTheNamedBankProgram` checks that the starter equals bank program `primer_branching`. The inline primer's programs are teaching programs. | Inherited, as for Formatted. | Inherited, as for Formatted. |

## 7. Audit

Run on commit `a350d316e565610f86bb8d34f6962681e0b9ec98` with the compiler built from that commit. Each command ran
from the directory that holds the files, with every file of the surface as arguments.
The bank's programs were written out of the packaged bank, one `<id>.calr` file each.

| Surface | Files | `calor format --check` exit | `calor lint --check` exit | Failing files |
|:--------|------:|:---------------------------:|:-------------------------:|:--------------|
| `samples/` | 11 | 0 | 0 | None. |
| Example bank | 103 | 0 | 1 | `complete_invariant`: a module-level `invariant` is emitted only as a C# comment, which the lint reports. |

Follow-up for the failing file: #2044 (filed 2026-12-12).

Rerun on commit `cc0d9be16` (main after #2047 fixed `complete_invariant`, #2044), same method:
`samples/` 11 files, exits 0 and 0. Example bank 104 files: `calor format --check` exits 1 and
`calor lint --check` exits 0. The one failing file is `complete_unit_test`, the xUnit test example
#1825 added: it calls `MathUtil.Add` from another file, and the formatter cannot validate files
that use `Xunit`. The #1825 owner is making test files pass `calor format --check` and the example
self-contained.

Rerun on commit `974beaae2` (main after #2094), same method: `samples/` 11 files and the example
bank 104 files; `calor format --check` and `calor lint --check` exit 0 on both. No file fails.
