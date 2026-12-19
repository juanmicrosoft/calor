# Kernel runtime channel (D06, #1966)

This is an entry-compiler instrument, not a kill table or a proof counter.
Run from the repository root on a trusted POSIX host with Python 3.10+,
.NET 10 and access to the pinned Z3 and NuGet downloads. Use a fresh private
directory outside any checkout. These commands run **only synthetic controls**:

```sh
stage=$(mktemp -d)
bash tools/Calor.KernelRuntime/build.sh "$stage/runtime"
python3 -B tools/Calor.KernelRuntime/controls.py "$stage/runtime"
```

Discard the stage afterwards. `build.sh` archives only build inputs from E
(`c42bbabf174c2dc0b81693da4cb17ed3fdf31740`) and publishes them separately.
The observer references that publication, never a checkout project, saved
adapter A or counter C. `observe.py` checks the observer's adjacent `calor.dll`
against the frozen E hash. A release compiler needs its own reviewed binding
and guard-shape validation; do not substitute one here.

## Trusted runner interface

After review and merge, `observe.py STAGE SOURCE TESTS EXPECTED` takes one
materialized `.calr` input, the pair's unchanged private `tests` directory
from E, and the independently established positive case count for that suite.
The caller owns pair selection, suite provenance, mutation ID and hash checks.
Use the same suite for the unmutated control and every executable row,
including build-refuted rows. Do not expose the stage, runner, outputs or
feedback to authors. This runs trusted code, not a sandbox.

Each invocation builds a fresh Debug `Src.dll` and uses the `run-pair.sh`
xUnit package versions, top-level test files and Calor shim. Console output
is discarded. Only aggregate TRX counters and run outcome are used; transient
sources and TRX are private to the invocation and removed on normal exit.
The test process group has a 60-second deadline; preparation commands have
120 seconds each. An interrupted host may require discarding the stage.

E runs with both verification channels off, Debug contracts and no elision.
The observer rewrites only the disposable C# copy. It matches E's direct
postcondition throws by contract kind and source offset, and inline parameter
guards by `nameof` and exact violation text. It checks written postcondition
offset coverage and parameter guard count, not the number of return paths.
This is specific to the frozen two clause kinds, not a general exception
classifier. A zero loop step also throws `ArgumentOutOfRangeException` but
is not a refinement. The probe records assembly initialization and the first
guard exception after construction, before the throw, even if caught.

Exit 0 means a complete observation, **not** a passing suite. `passed` and
`failed` are guarded-suite totals. `runtimeGuard=true` censors `testAlone`
(`null`) even on a passing suite. Otherwise `testAlone` reports any failure.
Exit 2 marks an incomplete observation; preserve its status, including a
positive guard signal on timeout. Missing rows or abnormal exits are also
unavailable, never misses. No status assigns a formal refutation, equivalence
or exclusive benefit. Apply the [registered slip rule](../../bench/proof-yield/README.md#prospective-mutation-design)
if counterfactuals or classification are incomplete.
