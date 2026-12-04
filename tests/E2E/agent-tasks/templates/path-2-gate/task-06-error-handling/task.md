# task-06: Add try/catch around an effectful call chain

## Prompt to the agent

The function `FetchAndStore` in `setup/Pipeline.calr` calls
`FetchRemote` (which may throw `NetworkError`) followed by
`WriteRecord` (which may throw `IoError`). Wrap the entire call
chain in a single `try` block that catches `NetworkError` and
`IoError` separately and returns an error code:

- Catch `NetworkError`: return `-1`.
- Catch `IoError`: return `-2`.
- Add a `finally` block that always sets `closed` to `true`.

The binding `closed` already exists (initialized to `false` at the
top of the function). Do not change the signatures of `FetchRemote`
or `WriteRecord` in `setup/Remote.calr`.

## Acceptance

Use `calor://primer` or `calor_help` for current exception syntax.
The check compiles the project, observes the successful call chain and
injects each named exception in the corresponding stub. An unrelated
exception must propagate. `closed` must be true on every exit. Leave
`Remote.calr` unchanged.

## Why this stresses the ID system

New structural blocks added; Phase 1 stresses positional vs. ID-based
block identification. The try-block wraps multiple existing call
sites, exercising the rewrite-around-existing-code pattern.

## Multi-edit qualifier

1 new try-catch-finally block wrapping 2 calls in 1 file, plus
verifying 1 other file unchanged = 4 sites, 2 files.
