# task-01: Multi-function refactor

## Prompt to the agent

The file `setup/Math.calr` contains a single function `Calculate` that
performs three logically distinct operations: validate the input, scale
it, and compute a running total. Refactor it into three smaller
functions in the same module:

1. `ValidateInput(int:val) → int` — returns the validated input or
   throws if it is negative.
2. `ScaleInput(int:val) → int` — returns `val * 2`.
3. `RunningTotal(int:scaled, int:prior) → int` — returns
   `scaled + prior`.

Then replace `Calculate`'s body so it calls the three helpers in order.
The signature and contracts of `Calculate` MUST NOT change. All four
functions live in the same module `MathOps`.

## Acceptance

Use `calor://primer` or `calor_help` for the current syntax.
`acceptance.sh` compiles the result, checks the contracts, and calls the
helpers and `Calculate` on positive, zero and negative inputs. It also
substitutes distinct helper results to check call order and data flow.

## Why this stresses the ID system

Phase 1: the agent must locate function-end positionally (no structural
IDs). Phase 2: the three new function names need stable symbol IDs.
This is the classic refactor-extract case at module scope.

## Multi-edit qualifier

≥5 distinct edit locations: one body rewrite + three new function
declarations + module-boundary edits = ≥5 sites in one file.
