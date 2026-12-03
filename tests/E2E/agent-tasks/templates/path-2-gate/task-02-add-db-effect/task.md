# task-02: Add `db` effect to function and 2 transitive callers

## Prompt to the agent

The function `LoadUserSettings` in `setup/Db.calr` stands in for a database
read. Its stub returns a string but does not declare the `db` effect. Its caller
`PrepareDashboard` (in `setup/Service.calr`) calls
`LoadUserSettings` and is itself called by `RenderHome` (in
`setup/Web.calr`).

Add the `db` effect to all three functions so the effect propagates
correctly through the call chain. Do not change the function bodies
or signatures otherwise.

## Acceptance

Use `calor://primer` or `calor_help` for the current effect row syntax.
All three functions must declare the database effect. Leave their bodies
and other declarations unchanged. The check compiles all three files,
checks their declared rows, and exercises the chain without a database.

## Why this stresses the ID system

Cross-file symbol references: in Phase 2, callers reference compact
IDs of `LoadUserSettings` and `PrepareDashboard`. Editing the effect
declaration on three different functions in three files exercises
multi-file edit patterns.

## Multi-edit qualifier

3 files × 1 edit per file = 3 files, 3 sites. Meets the "≥3 files OR
≥5 sites" criterion via the ≥3 files branch.
