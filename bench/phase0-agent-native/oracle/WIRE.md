# oracle-wire/1

The process-level held-out oracle (#1830, `oracle.py`) talks to a task's
adapter over this protocol. It is the one versioned definition of the wire
format. Any language can parse it with its standard library alone: every
message is ASCII header lines, and every string is length-prefixed raw bytes,
so quotes, commas, CR, LF and tabs in a value round-trip unchanged.

## Roles

- **Runner** (`oracle.py`, harness-owned). Reads the arm-neutral
  `vectors.json`, starts the adapter once per case in a fresh process whose
  working directory is a fresh, empty temporary directory, sends calls, and
  makes every comparison: return values, and the files the case names.
- **Adapter** (one per task per arm type, harness-owned, under
  `tasks/<set>/<task>/adapters/<arm>/`). Maps each call onto the task's pinned
  public surface and reports what it returned. It holds no expected value and
  never sits in the agent's workspace.

## Values

Each value is one header line, plus raw bytes for strings. `\n` is byte 0x0A.

| Header | Meaning |
|---|---|
| `s <n>\n` then `n` bytes then `\n` | string; the bytes are UTF-8, `n` counts bytes |
| `i <decimal>\n` | integer (optional leading `-`) |
| `b 1\n` / `b 0\n` | boolean |
| `n\n` | null |
| `l <count>\n` then `count` string values | list of strings |
| `v\n` | no value (a void operation); replies only |

## Conversation

Runner to adapter, on the adapter's stdin:

```
oracle-wire/1\n
call <Operation> <argc>\n   followed by argc values
...                          (one call per step, in order)
end\n
```

The runner sends a call only after it has read the reply to the previous one,
then checks that step's files, so a file check sees the state right after its
step. After `end` the adapter exits with status 0.

Adapter to runner, on stdout, one record per call:

```
\x1eoracle-wire/1 ok\n      followed by one value
\x1eoracle-wire/1 err <n>\n followed by n bytes (UTF-8 message) and \n
```

Every record starts with the ASCII record separator (0x1E) and the protocol
name. The runner discards stdout bytes before a record, so output the code
under test prints does not corrupt the protocol. `err` reports an exception or
panic raised by the operation; the runner fails the case. The .NET adapters
also send `Console.Out` to stderr; the runner discards stderr.

## Case outcomes

| Status | Cause |
|---|---|
| `pass` | every step returned its expected value and every file check held |
| `fail` | a wrong value or type, an `err` record, a failed file check, or a failed adapter build |
| `crash` | the adapter exited, or closed stdout, before the conversation ended, or exited non-zero after `end` |
| `timeout` | the case exceeded its time limit (default 10 s for the whole case) |
| `malformed` | a record or value the runner cannot parse |

Every status except `pass` counts as a failed case.

## vectors.json (`oracle-vectors/1`)

```json
{"schema": "oracle-vectors/1", "task": "OR-002-kv-journal", "cases": [
  {"id": "Compact_IsIdempotent", "steps": [
    {"op": "Set", "args": [{"s": "journal.log"}, {"s": "x"}, {"s": "1"}], "expect": {"void": true}},
    {"op": "Compact", "args": [{"s": "journal.log"}], "expect": {"void": true},
     "files": [{"path": "journal.log", "snapshot": "once"}]},
    {"op": "Compact", "args": [{"s": "journal.log"}], "expect": {"void": true},
     "files": [{"path": "journal.log", "equalsSnapshot": "once"}]}]}]}
```

- A value is `{"s": text}`, `{"i": n}`, `{"b": bool}`, `{"null": true}`,
  `{"l": [text, ...]}` or `{"void": true}`.
- `expect` is optional; without it any successful reply passes.
- `capture: name` keeps a step's returned value; a later argument
  `{"var": name}` sends it back. The runner, not the adapter, does the
  chaining (for example `SplitRow(JoinRow(fields))`).
- `files` checks run after the step: `content` (exact UTF-8 bytes),
  `exists` (true or false), `snapshot` (record the bytes) and
  `equalsSnapshot` (compare with an earlier snapshot of the same case). Paths
  are relative to the case directory.

## mapping.json (`oracle-mapping/1`)

Maps each test method of the xUnit suite the vectors transcribe
(`Class.Method`) to its case id, one to one.

## oracle-result/1

`oracle.py grade` writes `total`, `passed`, `failed`, `failedCases` (case
ids), per-case `status` and `detail`, and `adapterBuild` (`ok`, `exit`,
`log`). This fills the grader slot of an arm type definition (#1827).
