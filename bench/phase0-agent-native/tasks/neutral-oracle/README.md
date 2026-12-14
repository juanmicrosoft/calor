# Neutral-oracle tasks (#1830)

Two tasks graded through a process boundary instead of an xUnit project on
`Src.dll`, so any arm type can be graded by the same held-out suite. The
protocol, value encoding and file formats are in
[`../../oracle/WIRE.md`](../../oracle/WIRE.md); the runner is
[`../../oracle/oracle.py`](../../oracle/oracle.py).

| Task | Derived from | Cases | Headroom |
|---|---|---:|---|
| `OR-001-csv-row` | `pairs/N1-003-csv-row` | 20 | measured: Calor 2.50 vs C# 1.00 iterations to green, 30 runs per arm (`epochs/e1a-attribution/VERDICT.md:15`) |
| `OR-002-kv-journal` | `pairs/W3-003-kv-journal` | 17 | measured: Calor 2.27 vs C# 1.00, 30 runs per arm (`epochs/e1a-attribution/VERDICT.md:16`) |

Those readings are from July 2026, on pre-0.30 syntax, with model pin
`default`. No other task is in this set.

## Layout of a task

```
pair.json            manifest: tests.runner "process-oracle", arms, parity (copied from the source pair)
spec.md              the source pair's spec, with an arm-neutral public surface and a per-arm signature table
vectors.json         the held-out cases (oracle-vectors/1); one per source xUnit test, transcribed one for one
mapping.json         source test method -> case id (oracle-mapping/1)
csharp/, calor/      starters (C# from the source pair, Calor from its 0.30 mirror, byte for byte)
rust/                Rust starter (#1828): a std-only crate written from spec.md, pinned toolchain, committed Cargo.lock
reference/<arm>/     references (same sources)
adapters/<arm>/      the fixed, harness-owned adapter for each arm type (adapter.json + Adapter.cs or main.rs)
controls/csharp-wrong/  a C# variant that builds but is wrong (oracle equivalence control)
```

Everything except the starter is harness-only. A run must keep the agent from
reading `vectors.json`, `mapping.json`, `adapters/`, `controls/` and
`reference/`, exactly as it keeps it from `heldout/` and `reference/` today.

## Grading

```bash
python3 oracle/oracle.py grade --task tasks/neutral-oracle/OR-001-csv-row --arm csharp \
  --src <workspace>/src --work <harness-only dir> --out oracle.json
```

`--src` must hold the harness's own fresh build (`bin/Debug/net10.0/Src.dll`
for the .NET arms). The runner builds the adapter against it, runs each case
in a fresh process and temporary directory, and writes `oracle-result/1`.
`run-pair.sh` calls this as the `process-oracle` grader of the `csharp` and
`calor` arm types: the manifest's `tests.runner` selects it. The manifests are
version 2 (`task-spec-schema-v2.json`); `arms.calor.activeSyntaxSource: "pair"`
makes `--syntax 0.30` read the Calor starter and reference from the task
directory. The determinism log is
`epochs/authoring-validation-neutral-oracle/determinism-log.txt`.

## Controls

`tests/test_oracle.py` holds them. The stub-adapter and mapping tests need no
.NET and run in CI. The product controls run locally when a Release compiler
and `Calor.Tasks` are built: each reference passes every case in both arms,
each unmodified starter fails, and the wrong C# variant fails the same cases
under the oracle as the source xUnit suite fails, through `mapping.json`.

The `rust` arm (#1828) uses the same vectors through `adapters/rust/`, a crate
that depends on the workspace crate by path and is built in the harness-only
work directory. Its zero-cost log is
`epochs/authoring-validation-rust-null/determinism-log.txt`.
