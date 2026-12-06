# task-05: Restructure nested 3-level loop into a helper function

## Prompt to the agent

The function `SumGrid` in `setup/Grid.calr` contains a nested 3-level
loop computing the sum of all elements in a 3D virtual grid
`(x, y, z)` where each dimension is bounded by `size`. Extract the
innermost two loops (the `y`/`z` planes) into a helper function
`SumPlane(int:x, int:size) → int` and have `SumGrid` call that
helper inside its single remaining outer loop.

The result of `SumGrid(size)` must be unchanged.

## Acceptance

Use `calor://primer` or `calor_help` for current loop syntax.
`SumPlane` must contain the two nested loops, and `SumGrid` must call
it from its one remaining loop. The check
exercises both functions, including an empty grid, and changes the
helper's returned values to verify they supply the grid total.

## Why this stresses the ID system

Structural restructure: tests that without structural IDs, the agent
can still navigate by name and position. The agent must understand
where each loop body ends to extract it.

## Multi-edit qualifier

1 new function + 1 body rewrite + 2 loop deletions = 4 sites in 1
file. Meets the "≥5 distinct locations within a file" relaxation only
loosely; consider this borderline if PR-0c finds it too easy.
