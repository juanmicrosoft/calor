# Phase 0 — Agent-Native Benchmark Suite

**Parent docs:** [`docs/plans/agent-native-strategy.md`](../../docs/plans/agent-native-strategy.md) (v4.1, §4 Phase 0) and [`docs/plans/agent-native-gates.md`](../../docs/plans/agent-native-gates.md) (thresholds, freeze rules).
**Status:** Scaffold. The suite is **not frozen**; nothing here is gate evidence yet.

This suite measures the strategy's narrow bet: *machine-checked proofs and enforced effect discipline vs agent-generated evidence in C#* — same tasks, two arms, arm-shared held-out tests, pinned models, adversarially pre-registered categories.

## Layout

```
categories.json          Pre-registered category registry (machine-readable; freezes with the suite)
task-spec-schema.json    Schema every C#-vs-Calor pair manifest must validate against
                         (the six PP-W-rows pairs are the one carve-out — see below)
task-spec-schema-v2.json Successor for manifests over any defined arm types (#1827)
arm-type.schema.json     Schema of an arm type definition (#1827)
templates/calor-arm/     Execution-path template for the Calor arm (Calor.Sdk csproj + test project)
pairs/<ID>/              One directory per fixture pair:
  pair.json              Pair manifest (schema above)
  spec.md                Behavioral specification (arm-neutral; the ONLY task statement)
  tests/                 Arm-shared held-out tests (black-box, run via dotnet test in either arm)
  csharp/                Idiomatic C# starting fixture
  calor/                 Idiomatic Calor starting fixture
pairs/W-00N-<slug>/      PP-W-rows pairs (roadmap v0.16 §4.1) — see the carve-out below
active-syntax/pairs/<ID>/  0.30 copies of agent-visible pair inputs for `--syntax 0.30` (#1766)
active-syntax/arms/<key>/  Arm definitions for keys a pair.json lacks (#1815)
active-syntax/arms/<type>/arm-type.json  Arm types: calor, csharp (#1827)
epochs/<epoch-id>/       Per-epoch pins.json + raw results (created by runs, never edited)
oracle/                  Language-neutral process-level held-out oracle and its wire protocol (#1830; WIRE.md)
tasks/neutral-oracle/<ID>/  Tasks graded by that oracle: vectors, mapping, per-arm adapters (#1830; README.md)
```

## Legacy Calor input inventory

The [registry](../../tests/TestData/ActiveSyntax/inputs.json) distinguishes historical
inputs from files to use with the current compiler. Keep listed files byte-identical:
they are **not syntax examples**. Where a copy exists, its path is
`tests/TestData/ActiveSyntax/<original repository path>`.

| Group (repository-relative; `bench/…` means `bench/phase0-agent-native/`) | Pre-0.30 files | Current copy | Class |
|---|---:|:---:|---|
| `bench/…/epochs/`: `e1-rows-parity-001` (40), `guarantees-probe-001` (90), `w5-parity-001` and `w5-parity-002` (40 each) | 210 | yes | `frozen-evidence` |
| `bench/…/epochs/`: `w-rows-dry-001` (36), `w-rows-dry-002` (18) | 54 | no | `frozen-evidence` |
| `bench/…/latency/` | 106 | yes | `retained-original` |
| `bench/…/pairs/`: 25 two-arm pairs | 50 | yes | `legacy-arm-input` |
| `bench/…/pairs/W-00*`: six PP-W-rows pairs | 52 | no | `frozen-evidence` |
| `bench/…/fixtures/d-s1.5/` | 24 | yes | `retained-original` |
| `bench/…/templates/calor-arm/permissive-canary.calr` | 1 | no | `legacy-arm-input` |
| `tests/TestData/Benchmarks/` | 226 | yes | `retained-original` |
| `tests/TestData/EditScripts/` | 60 | yes | `retained-original` |
| `tests/Calor.Conversion.Tests/Snapshots/` | 48 | yes | `retained-original` |
| `docs/design/spikes/effect-rows/` | 15 | yes | `frozen-evidence` |
| `benchmarks/` | 7 | yes | `retained-original` |

Inventory on `d40e88b82`: 853 of 1,823 tracked `.calr` files contain retired markers;
746 have a registered copy and 107 do not. `originalPaths` also contains 21
marker-free originals (11 samples and 10 self-tests); they are not historical
syntax merely because they have copies. The check does not scan `.calr.inc`.
The 52 `W-00*` inputs are `frozen-evidence`, as recorded by
[the PP-W-rows disposition, item 3](../../docs/plans/0.31-ppw-rows-disposition.md#3-the-52-legacy-pair-fixtures).

Run `python3 scripts/check_legacy_dialects.py` from the repository root.
`legacyDialects[].originalPrefix` selects only paths explicitly named in
`originalPaths`, not every file in the directory. Groups without copies list
exact `paths`. Both forms specify a `dialect`, a `class` and a one-line
`reason`. A `pre-0.30` entry must contain a retired marker; a future frozen
`0.30` entry must not.

## Construction rules (from the gates doc — enforced, not aspirational)

1. **Spec first.** `spec.md` and `tests/` are written before either fixture. Fixtures are authored independently, idiomatically per language, from the spec alone.
2. **Tests are arm-shared and black-box.** One suite, two runners. Per-arm test authorship is prohibited (it would make the escaped-bugs metric incomparable).
3. **Structural parity at authoring:** declaration count and cyclomatic-complexity sum within ±30% across arms; recorded in `pair.json`.
4. **Wedge pairs (W1–W3) are authored against** [`docs/verification-modeled-forms.md`](../../docs/verification-modeled-forms.md): intended contracts must fall inside the modeled-forms whitelist, and W3 effect boundaries must be manifest-covered (BCL manifests + `calor-runtime.calor-effects.json`). A wedge pair whose contracts fall outside the whitelist is invalid at authoring time.
5. **Calor-arm config is pinned** (gates doc §1): SDK path, enforcement on, permissive off, contract mode debug, Z3 present. Runs violating the pin are invalid by automated check.

### Carve-out: the PP-W-rows pairs (`pairs/W-00N-*`)

The six `W-00N-*` pairs (roadmap v0.16 §4.1; entry-gate spike S3 (c)) are a
**compiler-vs-compiler** probe, not a C#-vs-Calor pair, so rules 1–3 read
differently and **their `pair.json` does not validate against
`task-spec-schema.json`** — the schema requires a `csharp` arm, one `calor` arm
with `permissiveEffects: false`, and a `W[1-5]|C[1-3]|N1`-shaped id, and all
three are wrong for this probe. Concretely:

- both arms are Calor: arm A is v0.14.3 with `--permissive-effects` (the
  "pre-rows control arm" A-1.12 registers additively), arm B is v0.15.0 strict;
- the starters are **per arm** and frozen by blob SHA (`before/*.calr` vs
  `after/*.calr` at `7d621c0d`), because `after/` does not parse on v0.14.3;
- the held-out suite is the ordinary `tests/` + `tests/shims/TestShim.calor.cs`
  layout `run-pair.sh` materializes; because both arms are calor arms the one
  shim serves both, which is the fairness requirement, not a shortcut (the two
  starters share every module and type name). `pair.json` additionally records
  `tests.effectObservingTests` — the subset the PP-W measurement reads;
- structural parity is trivial: the two starters differ only by effect rows.

**They run on the W1 harness as-is.** All twelve arm entries are admitted by
`harness-capture.py pair-config` (`calor-pre-rows` → `fixture: starter-a`,
`controlArmKind: pre-rows`; `calor` → `fixture: starter-b`, the §1 pin), which is
what `run-pair.sh --arm-config` and `run-ppw-epoch.sh`'s preflight read. What is
still open is the manifest **schema**, which has no shape for two calor arms; the
pairs are validated by `tests/test_ppw_pairs.py` instead, and their both-arm
compile multisets are frozen in `pairs/ppw-seeded-compiles.json` (regenerate with
`ppw-compile.py`).

## Runner

Extends `tests/E2E/agent-tasks/run-agent-tests.sh` (live-agent harness, majority voting). Additions needed (tracked below): pair-manifest support, two-arm dispatch, held-out test execution via the calor-arm template, transcript capture for the `.g.cs` dead-end metric, per-epoch pins.

### SDK selection for `run-pair.sh` and `run-epoch.sh`

Launch from inside the harness checkout. Final scoring uses the SDK selected by
`dotnet --version` in the launch directory. Before starting an agent, the harness
requires the materialized workspace and the Calor arm canary (when run) to select
that same version. Both `result.json` and epoch `pins.json` record it as `sdkVersion`.

On a host with multiple SDKs, use a dedicated temporary directory **outside any
checkout**. From the repository root, set up the Stage-1 environment as follows:

```bash
export TMPDIR="$(mktemp -d "${TMPDIR:-/tmp}/p0-sdk-XXXXXX")"
cp global.json "$TMPDIR/global.json"
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
export UseSharedCompilation=false CALOR_TELEMETRY_OPTOUT=1
```

Keep that directory and its selector in place until the run finishes. Nothing
needs to change in the host's .NET installation.

### Ordinary-arm isolation (#1762)

Ordinary runs stage a Release Tasks **publish closure** in a disposable directory
outside the checkout, using the SDK package's `Sdk/` and `tasks/net10.0/` layout.
This includes Roslyn and other transitive dependencies, the host Z3 native,
runtime, and CLI. The CLI must match the compiler in the selected Tasks build.
The workspace project has no `ProjectReference` and imports only staged targets.
The Calor canary, wrapper, MCP binding and telemetry compile use the same staged
image. The C# arm has no `calor` wrapper.
`isolation.stagedProduct` records the source commit and every staged file's SHA-256.

The PATH shim lives in the workspace, not the output tree. It runs only the
agent-visible command and notifies a separate local observer. The existing silent
rebuild, hidden tests and journal logic execute in that trusted process. Responses
carry only an acknowledgement, never grading output. `feedback_latency_ms` still
times only the visible command. Observer failure invalidates the run.

After execution the harness scans workspace files (including `obj/` and `bin/`),
the shim directory, prompt and actual child environment for checkout paths.
Hits invalidate the run. The child has a disposable home and a minimal environment;
it does not inherit credentials, shell startup files, global tool PATH entries or
checkout-specific build overrides. Build servers/shared compilation are disabled
in that disposable home so no compiler server can escape its lifetime.

macOS with `sandbox-exec` (Seatbelt) is the implemented platform. The dated
December 3 decision on #1770 selects it for Stage 1; that decision does not
replace the required merged registration and execution prerequisites. There is
**no Linux read-isolation mechanism**. Live runs on unsupported platforms exit 3
before invoking a client unless `--no-isolation` is explicit. Null agents still
run there, reporting `mode: "null-agent"` and an unexecuted canary, not a claim
of OS isolation. On macOS, both live processes and null-agent visible builds use
Seatbelt and report `mode: "seatbelt"`.

The read allow-list contains the workspace, staged product, selected .NET
installation, NuGet package cache, Python/tool executable and native-library
dependencies, and OS runtime directories. Literal ancestor metadata and the
root directory are readable for dynamic-loader traversal, but ancestor contents
are not recursively granted. The macOS root links `/etc`, `/tmp` and `/var` have
link metadata only, and listed system files also grant their resolved targets:
`getaddrinfo` reaches the system resolver through `/var/run`, so without that
metadata even `localhost` fails (`ENOTFOUND`). Checkouts, the hidden output
directory and global `.dotnet/tools` are explicitly denied. Other home contents are denied by default.
Client installation access is limited to the resolved executable; script clients
can use the allowed Python/Node runtimes. `--agent-config-dir <directory>` permits
a **dedicated** client configuration/credential directory and sets
`CLAUDE_CONFIG_DIR`. The harness neither copies credentials nor grants the whole
home, and tests use no credentials. Extra client dependencies or configuration
requirements must be validated before any real run; a real provider client has
not been exercised by these controls. Writes are limited to the workspace.
Network access is not restricted. Guarded Stage-1 OAuth runs instead use a fresh
configuration home and the inherited-token route documented below; they reject
`agentConfigDir`.

Before each attempt the same wrapper must read the workspace specification and
staged targets and fail to read existing files in `reference/`, the active-syntax
mirror, an archived epoch, `heldout/`, and the arm checkout. A no-op wrapper fails
this canary with exit 3. The workspace pins the SDK that `dotnet --version` actually
selected there, so the sandbox need not read an external `global.json`. The
canary also confirms that SDK version inside the boundary, and that `localhost`
resolves there; it makes no network request. Its empty-source check (#1985) runs
`cat > Canary.calr <<'EOF'` under each of `/bin/zsh`, `/bin/bash` and `/bin/sh`
inside the boundary and requires the exact non-empty bytes. zsh writes here-document
temp files under `TMPPREFIX` (default `/tmp/zsh`), not `TMPDIR`, so the agent
environment sets `TMPPREFIX` under the workspace `TMPDIR`. Before this, a denied
temp file left the target empty; an empty `.cs` compiles but an empty `.calr`
does not, so only Calor arms were charged the failed iteration.

Every result has `isolation.canary`, `stagedProduct`, `pathScrub`,
`outsideAttempts` and `sandboxDenials`. File-tool paths and literal paths in shell
commands are joined to their stream `tool_result`, including failed/unknown
outcomes. A successful outside call invalidates the run as `outside-read` and
uses the existing capped retry loop, even with isolation off. Each attempt
records `exists`. The check models how bash or zsh quotes the command: single,
`$'...'` and double quotes, backslashes, here-documents, here-strings (`<<<`),
comments, arithmetic `((...))` and `$[...]`, `$(...)` and backquotes. A `((`
may open arithmetic or two subshells, so both readings are judged and the
less certain result is kept. A `#` after `(` or `)` is read as a comment even
where zsh would read a glob flag such as `(#i)`, so quotes after it cannot
hide later lines. A backslash-newline outside single quotes, `$'...'`,
comments and quoted here-documents is a line continuation that the shell
joins before parsing, so any such command is unknowable. Here-document bodies and comments are still judged as if
they were unquoted words. It is true when the path, or the shell word
containing it after quote removal, exists outside the boundary. It is null
when the target is unknowable: an unquoted glob, brace, `~`/`=` or zsh pattern
could match an entry whose name starts with the word's text before the
pattern; the command names `eval`, `source`, `.`, `alias`, `trap`, `watch` or
a shell; or an expansion is untraceable. Expansions are traced only for
`$(...)`, backquotes and plain `$name`/`${name...}` uses of variables that an
assignment word in the same command sets. A use of any other parameter
(special, positional, `BASH_`/`ZSH_` or shell-maintained names such as `$_`),
`$((`, `$[`, a zsh `$~`/`$=`/`$^`/`$+` flag, `${`, `$(`, `$[` or backquotes
inside single quotes (`let`, `alias` and `trap` can run quoted text later), a
builtin or syntax that writes variables (`read`, `printf -v`, `declare`, `for`,
`case`, `=~`, function definitions) or an expansion that could name the
program (a command's first word, or any word after `env`, `time`, `xargs`,
`find -exec` and similar wrappers, matched by base name, or zsh's `-`
modifier) makes the whole command unknowable. So does a `$(...)` or backquote
substitution that the command could feed through its standard input: one
after a pipe that no `;`, `&&`, `||`, `&` or newline at the same grouping level
has ended (newlines and comments right after `|` continue the pipeline, and a
closing word ends only the nearest grouping level it can close, never a
parenthesis), or any `<` redirection, here-string, here-document or `>(...)`
outside substitution text. With only
traced expansions, a literal is still unknowable inside `$(...)`, backquote
or `${...}` text, in a here-document body or comment, or in a word that also
expands something or assigns a variable; elsewhere it is judged as written,
so `f=$(find . -name x); cat "$f"` does not make a missing `/ref/` literal
unknowable (#1770 c4). Replaying 204 dry-run, null-preflight and Stage 1
transcripts changes 43 attempts from null to false and no other verdict; all
are plain arguments such as `grep -v` or `sed` patterns and paths given to
`cd`, `ls`, `grep`, `-i` or `-o`, and in the recorded Stage 1 contexts only
that c4 attempt changes.
Only
`exists: false` exempts a successful attempt, so a quoted `sed`
script naming no file does not invalidate, while `cat /etc/pass*` and
`cat /etc/host[^x]` still do. Shell words are removed whole before the unquoted
path scan, so short words never edit other paths, and `&` ends a path.
The words come from a shell-style lexer that splits unquoted `;`, `&`, `|`,
`<`, `>`, `(` and `)` into their own tokens, while a quoted operator stays in
its word. So `ls ../.shim;` removes the word `../.shim`, and the scan cannot
read `/.shim` out of it (#1770 c5). Replaying 226 dry-run, null-preflight and
Stage 1 transcripts (1,565 tool calls) removes 5 null attempts and changes no
other attempt: that c5 read, `}§/CSHARP` text in a here-document, a quoted
`find -path '*/obj/*'` pattern and the `/$f/...` tail of a variable-built path.
In the recorded Stage 1 contexts only the c5 run changes, from invalid to
valid. A command the lexer cannot split, such as one with an unpaired quote,
keeps its unquoted words, so a relative `../name` there can still read as `/name`;
that can stop an epoch but cannot admit a read.
A quoted literal is a path candidate only where its quote marks pair: text
from a closing quote to the next opening quote, such as between
`name="a"/>` and `name="b"`, is not a literal. In here-document bodies and
comments, where quote marks are data, a backslash escapes the next mark and
`"""` or `'''` delimits a triple-quoted string. A pair counts only if reading
the line both left to right and right to left finds it, so one unmatched
mark, such as an apostrophe or an inch sign, cannot shift the pairs. Two
unmatched marks shift both directions alike, so a data literal must also not
touch a letter, digit or underscore on either side and must not start with
`/>`. A quoted path on a data line with an unmatched mark, or written with a
prefix such as `r"/a b"`, therefore loses its quoted form; the unquoted scan
still finds its first word. Two unmatched marks around literals that end and
start with punctuation outside XML can still pair; none of the 65 replayed
dry-run and Stage 1 transcripts has one.
The transcript check is a tripwire, not the boundary. Paths that a program
derives from its arguments or script (awk, `sed` `r`/`w`, Python, Perl, Node,
osascript), a quoted script passed to another shell, obfuscated command names,
a literal written to a file and read back through a substitution, a literal
piped to a program that runs or names other files, variables set by an
earlier tool call, programs that run their arguments but are not in the
wrapper list, and `cd` (relative names resolve against `src`) are outside
transcript inference. The Seatbelt profile (`(deny file-read*)` with only the granted
trees and files) is the authority for those reads. A false positive stops the
epoch (exit 4); it cannot admit a read.
Denied attempts are
counted without invalidating the run. Paths use `$WORKSPACE`, `$OUTPUT`,
`$CHECKOUTN` and `$HOME` aliases in the read log; no file contents or credentials
are logged. Seatbelt denials are selected by a unique per-attempt tag, not a
machine-wide log dump. OS logging can be unavailable/rate-limited; its status is
explicit. Transcript parsing sees literal names, not dynamically assembled
shell paths, and an ambiguous failed multi-path call has an unknown per-path
outcome. This is not a complete syscall audit.

`--no-isolation` explicitly retains the historical execution path and reports
`mode: "off"` with a skipped scrub/canary. Historical PP-W controls require that
flag; this work does not reactivate the collector. Frozen inputs and epoch
records are unchanged.
The observer is trusted grading infrastructure for ordinary coding-task
fixtures, not a hostile-code execution service: it executes the existing
build/hidden-test protocol outside the client's process tree. It returns no test
output. Observation/transport failures invalidate rather than fabricate an
iteration, and owned observer/client process groups are terminated at teardown.

Local, zero-provider checks (product-backed cases require Release Compiler and
Tasks; sandbox-specific cases skip off macOS):

```bash
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_arm_isolation.py -v
```

The v0.29.0 product (`d82f3ae95175ecd09581c6922701706be72b0ca9`) has a separate
product-backed control. Supply a built checkout in `CALOR_P0_ARM_A_ROOT`:

```bash
CALOR_P0_ARM_A_ROOT=/path/to/built-v0.29.0 \
  python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_arm_isolation.py -v
```

It checks the selected product's strict canary and an isolated `N1-003-csv-row`
null run using the original syntax, with all 20 hidden tests passing. Explicit
`--calor-dll` must belong to `--arm-repo-root` and match its Tasks compiler;
without the override, isolated runs discover the CLI in that selected root, not
the harness checkout. The staged targets and assemblies retain their selected
product hashes. Both checkouts remain forbidden and are included in path
scrubbing. This is implementation compatibility evidence only, not the
registered multi-pair preflight or evidence of agent performance.

### Registered pre-0.30 arm A and translated primer (#1766)

The merged [A-1.13 design](registrations/eval-0.30.json) registers arm A as
**v0.29.0, `d82f3ae95175ecd09581c6922701706be72b0ca9`**. Its five pairs are
`N1-003-csv-row`, `W3-003-kv-journal`, `W1-002-usage-billing`,
`W2-003-window-stats`, and `W2-004-interval-clip`. These local null controls do
not activate the registration, execute agents, or replace the four-arm
preflight. A-1.13.1 activated the design and thresholds. A-1.13.2 continued
that activation at evaluation commit `0da6be1c3` after the stopped 2026-12-04
attempt. A-1.13.3 continued it again at evaluation commit `7188c2c4e` after the
stopped 2026-12-05 `eval-030-stage1-c1` attempt. A-1.13.4 continued it a third
time at evaluation commit `723aa3515` after the stopped 2026-12-06
`eval-030-stage1-c2` attempt. A-1.13.5 continued it a fourth time at
evaluation commit `8c3900137` after the stopped 2026-12-06 `eval-030-stage1-c3`
attempt. A-1.13.6 continued it a fifth time at evaluation commit `2feb7efd6`
after the stopped 2026-12-06 `eval-030-stage1-c4` attempt. A-1.13.7 continued
it a sixth time at evaluation commit `7095be410` after the stopped 2026-12-06
`eval-030-stage1-c5` attempt; its `executionPins` and the committed four-arm
null preflight (`epochs/eval-030-stage1-c6-null/`) are the current activation
evidence. The earlier preflights (`epochs/eval-030-stage1-null/`,
`epochs/eval-030-stage1-c1-null/`, `epochs/eval-030-stage1-c2-null/`,
`epochs/eval-030-stage1-c3-null/`, `epochs/eval-030-stage1-c4-null/` and
`epochs/eval-030-stage1-c5-null/`) are kept unchanged. The live epoch
`eval-030-stage1-c6` completed under A-1.13.7. Its report, reviewed numeric inputs and a
portable replay of the item 5–7 tables are in `epochs/eval-030-stage1-c6/`; its raw run
tree is not published.

Build the exact release in a second checkout, not by changing this checkout:

```bash
HARNESS="$PWD"
CONTROL="$(mktemp -d /tmp/calor-arm-a-XXXXXX)"
ARM_A="$CONTROL/v0.29.0"
ARM_A_COMMIT=d82f3ae95175ecd09581c6922701706be72b0ca9
git fetch origin tag v0.29.0
test "$(git rev-parse 'v0.29.0^{commit}')" = "$ARM_A_COMMIT"
git worktree add --detach "$ARM_A" "$ARM_A_COMMIT"
test "$(git -C "$ARM_A" rev-parse HEAD)" = "$ARM_A_COMMIT"
bash "$ARM_A/src/Calor.Compiler/scripts/download-z3.sh"
for project in Calor.Compiler Calor.Tasks Calor.Runtime; do
  (cd "$ARM_A" &&
    dotnet restore "src/$project/$project.csproj" --locked-mode &&
    dotnet build "src/$project/$project.csproj" -c Release --no-restore \
      -p:UseSharedCompilation=false -nodeReuse:false)
done
ARM_A_DLL="$ARM_A/src/Calor.Compiler/bin/Release/net10.0/calor.dll"
dotnet "$ARM_A_DLL" --version  # 0.29.0
mkdir "$CONTROL/tmp"
cp global.json "$CONTROL/tmp/global.json"
export TMPDIR="$CONTROL/tmp" MSBUILDDISABLENODEREUSE=1 \
  DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false
```

Always bind both `--arm-repo-root` and `--calor-dll` to that checkout. Omit
`--syntax`: arm A uses the original starters, references and retired canary.
The explicit DLL also binds telemetry compilation and `calor ids index` to
the old CLI; a 0.30 CLI rejects these inputs with `Calor0006`.

Run the strict canary, then all five null controls with the plain `calor` label.
Neither command invokes an agent:

```bash
bash bench/phase0-agent-native/run-pair.sh \
  --pair bench/phase0-agent-native/pairs/N1-003-csv-row --arm calor --arm-label calor \
  --arm-repo-root "$ARM_A" --calor-dll "$ARM_A_DLL" \
  --canary-only --out "$CONTROL/canary"
for pair in N1-003-csv-row W3-003-kv-journal W1-002-usage-billing \
            W2-003-window-stats W2-004-interval-clip; do
  bash bench/phase0-agent-native/run-pair.sh \
    --pair "bench/phase0-agent-native/pairs/$pair" --arm calor --arm-label calor \
    --arm-repo-root "$ARM_A" --calor-dll "$ARM_A_DLL" \
    --null-agent --out "$CONTROL/null"
done
```

Require `armCanary: "strict-ok"`, `taskSuccess: true`, `escapedBugs: 0`,
`finalBuild.ok: true`, and `invalid: false` in every result. Require nonempty,
valid `loop-telemetry/4` journals (`/3` before #1815) with no `Calor0006` in either diagnostic
stream. Compare each `compilerHash` with a current 0.30 arm's result: they must
differ. This field hashes the build's compiler closure; it is **not** the
single `calor.dll` SHA-256.

Under default isolation, `calorDll` intentionally names the disposable staged
DLL, **not** a path under the old checkout. Verify `armRepoRoot`, the pinned
`isolation.stagedProduct.commit`, its `compilerSha256` against `$ARM_A_DLL`,
the canary and the empty path-scrub hits. For #1766's original literal-path
criterion, repeat both commands with `--no-isolation` and fresh output paths:
then every result's `calorDll` must equal `$ARM_A_DLL`. This is a separate
historical-path compatibility check, not an isolation claim or permission to
disable isolation for evaluation. Keep outputs outside `pairs/` and `epochs/`.

#### Primer inputs and four-arm labels

[`eval-0.30-primers/`](registrations/eval-0.30-primers/) contains:

- `arm-a.md`: the exact 189-line, 6,303-byte exemplar from the pinned release,
  including its 14 code blocks.
- `b-prime.md`: that same sheet translated construct for construct, retaining
  all nine complete programs and the direct string-method idioms. It is not
  the shipped 0.30 sheet (which, for example, rewrites `FirstField` as a loop).
- `SHA256SUMS`: only these two files. Arm B's primer is the shipped exemplar at
  the **later pinned evaluation commit**, so its hash is deliberately absent.

Translation changes only what the removed syntax requires: tags and source IDs,
prefix operators, type/literal spellings, calls and collections become native
forms; public pure callables gain explicit `!` rows; preconditions become
parameter refinements. The removed custom precondition-message spelling has no
refinement equivalent, so `Divide` retains its predicate but not that message.
Obsolete ID/positional-tag mistakes disappear; the remaining wrong-result-name
and brace-condition examples stay. No new teaching examples or algorithms are
introduced. CI compiles all nine B-prime programs with strict effects and
compiles their generated C# with Roslyn.

```bash
(cd bench/phase0-agent-native/registrations/eval-0.30-primers &&
  shasum -a 256 -c SHA256SUMS)
git show "$ARM_A_COMMIT:src/Calor.Compiler/Resources/agent-syntax-exemplar.md" |
  cmp - bench/phase0-agent-native/registrations/eval-0.30-primers/arm-a.md
dotnet test tests/Calor.Compiler.Tests/ \
  --filter 'FullyQualifiedName~ExemplarCompilesTests.Evaluation'
```

A-1.13.1 recorded these two hashes plus the pinned arm-B hash in the
registration's `executionPins.primerSha256`. Changing any primer after
activation invalidates the epoch; it needs a new annex entry, not an edit.
For the four-arm null preflight, create **one JSON document** with the exact
labels `A`, `B-prime`, `B`, `csharp`. Calor labels must remain distinct even
though all three use `--exemplar`; otherwise their default `calor+exemplar`
output directories collide. `EVAL_ROOT` below must be the later pinned 0.30
checkout, not an implicit main:

```bash
PRIMERS="$HARNESS/bench/phase0-agent-native/registrations/eval-0.30-primers"
# Set EVAL_ROOT to the selected evaluation checkout before producing this list.
: "${EVAL_ROOT:?select the pinned 0.30 evaluation checkout first}"
jq -n --arg old "$ARM_A" --arg oldDll "$ARM_A_DLL" \
  --arg current "$EVAL_ROOT" --arg primers "$PRIMERS" '
  [
    {label:"A", arm:"calor", armLabel:"A", armRepoRoot:$old, calorDll:$oldDll,
     exemplar:($primers + "/arm-a.md")},
    {label:"B-prime", arm:"calor", armLabel:"B-prime", syntax:"0.30",
     armRepoRoot:$current,
     calorDll:($current + "/src/Calor.Compiler/bin/Release/net10.0/calor.dll"),
     exemplar:($primers + "/b-prime.md")},
    {label:"B", arm:"calor", armLabel:"B", syntax:"0.30",
     armRepoRoot:$current,
     calorDll:($current + "/src/Calor.Compiler/bin/Release/net10.0/calor.dll"),
     exemplar:($current + "/src/Calor.Compiler/Resources/agent-syntax-exemplar.md")},
    {label:"csharp", arm:"csharp", armLabel:"csharp", syntax:"0.30"}
  ]' > "$CONTROL/arms.json"
```

This only writes an arm list; it does not activate a registration or run an epoch.
Any local smoke invocation must explicitly include `--null-agent`.

### Opt-in initialized workspace (unregistered plumbing)

`run-pair.sh --initialized-workspace` adds a separate `calor+initialized` arm.
It runs the selected compiler's real `calor init --ai claude --project src/Src.csproj`
inside a fresh temporary Git workspace and a disposable home. Generated `CLAUDE.md`,
Claude hooks, MCP registration, configuration, and the actual `calor://primer` MCP
response are archived before execution. Hooks resolve `calor` through a wrapper
bound to the selected DLL; MCP retains the generated arguments with its executable
bound to that DLL. The user's home and existing agent templates are not modified.

The generated project is archived verbatim, then adapted to the existing arm's
SDK/Tasks build pin. The adapter imports the selected arm's SDK after init's inline
targets and disables its duplicate generated-C# inclusion target. This preserves
effect enforcement, held-out tests, and `compilerHash` capture; it is not an evaluation
of an unmodified global-tool build. The new arm has a separate current-syntax strict
canary. With `--no-isolation`, the historical template and bindings remain
available for comparison; ordinary runs now use the staged binding above.

Use an ordinary strict `calor`/`raw`, non-probe pair and an explicit **new**
unregistered `--out` directory. Frozen/seeded/registered pairs, pinned epoch
directories (including their descendants), policy-control arms, gateway/spending
bindings, label overrides, and `--canary-only` are rejected. `--exemplar` remains
additive and its bytes are included in the initialized-input archive.
`--arm-repo-root` selects both the initializer and compilation product. An explicit
`--calor-dll` must be a Release/Debug build inside that root, match its declared
version, and match the compiler copied into its Release Tasks output. Missing init
or primer support and mismatches fail closed; there is no parent-compiler fallback.

Each run records `initialization` in `result.json` and `initialization.json`:
selected root/commit/version, DLL SHA-256, actual init command, and SHA-256 identities
for every archived workspace input, generated home registration, primer response,
exemplar (if any), original arm template, and bound project. Initialization commands
have the pair's timeout and terminate their own process group on timeout/cancellation.
Post-kill pipe draining is capped at one second; if an escaped descendant retains
stdout/stderr, the harness closes those pipes and allows at most one further second
to reap the root. Failure to signal or reap is reported without masking the original
timeout/cancellation. Controls exercise exited/live roots with escaped pipe holders
and real SIGINT, not only descendants that remain in the killed group.

The initialized/raw arm's generated `mcp-config.json` reaches the existing
`run_agent` invocation through `--mcp-config` and `--strict-mcp-config`; no edit-mode
gate omits it. A local, non-provider agent stub verifies the actual argv, working
directory, root instructions/settings, selected `calor` shim, and real hook rejection.

Zero-provider validation:

```bash
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_initialized_workspace.py -v
```

Build Release Compiler and Tasks first. Compiler-backed controls execute real init,
MCP primer reads, strict SDK compilation, and all 11 held-out tests for a **temporary
copy** of `N1-001-string-utils` carrying its 0.30 mirror sources; the initialized legs
use `--syntax 0.30` (see below). They also compare the absent-flag
runner with integration base `89f298e99`. Original pair/canary bytes are never
rewritten. Null-agent controls are plumbing, not agent outcomes, token-savings
measurements, or release-gate evidence; no model/budget/publication decision is added.

### Explicit selected-arm canary (unregistered admission controls)

`--arm-canary <file> --arm-canary-sha256 <lowercase SHA-256>` selects exact canary
bytes for an ordinary Calor arm. Both flags are required. The runner snapshots
the input once, verifies that snapshot before compilation, and builds it through
the selected arm's SDK and Calor.Tasks. The selected CLI must belong to
`--arm-repo-root`, match the Tasks compiler image, and report that root's version.
No source translation or automatic current-syntax selection occurs.

The checked-in `.calr.txt` files are test inputs, not active `.calr` corpus
modules. The runner builds their exact bytes as `canary.calr` in its workspace.

For a zero-provider effect-gate check after building Release Compiler and Tasks:

```bash
CANARY=bench/phase0-agent-native/tests/fixtures/harness-capture/current-unknown-effect.calr.txt
PIN=$(shasum -a 256 "$CANARY" | cut -d' ' -f1)
bash bench/phase0-agent-native/run-pair.sh \
  --pair bench/phase0-agent-native/pairs/N1-001-string-utils --arm calor \
  --canary-only --out /tmp/calor-selected-canary-new \
  --arm-repo-root "$PWD" --calor-dll "$PWD/src/Calor.Compiler/bin/Release/net10.0/calor.dll" \
  --arm-canary "$CANARY" --arm-canary-sha256 "$PIN"
```

`--out` must be an explicit, nonexistent, unregistered directory. Initialized
arms, registered policy arms, frozen/seeded inputs, pinned epoch directories,
spending/gateway bindings, and skipped canaries cannot use this override.
Missing, empty, symlinked, or hash-mismatched input fails before admission.

`arm-canary/` archives the selected bytes, input SHA-256, selected root/commit,
CLI image SHA-256/version, rendered project, build output, and compiler build
state. Explicit-selection preflight and run results carry `armCanaryInput`;
each run retains the archive. Without these flags, original canary bytes and
diagnostic classification stay unchanged, including the current compiler's
rejection of the retired syntax (`Calor0006`). Isolation independently changes
the product binding and adds the `isolation` result record described above.

The ordinary current known-effect fixture keeps the original forbidden console
write: `Calor0410` is an error under both current policies. The separate
polymorphic-unknown fixture exercises the actual distinction: strict errors,
permissive warns. The existing effect/policy classifiers are unchanged.
Compiler-backed harness tests explicitly select these fixtures and use existing
current pair sources only in temporary copies. This is admission/null-agent
plumbing, not an agent outcome, token-savings measurement, or historical replay.

```bash
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_harness_capture.py -v
```

### Opt-in 0.30 syntax inputs (`--syntax 0.30`, #1766)

The pairs' Calor starters and references, and both historical canaries, use the
retired section-tag syntax. A 0.30 compiler rejects them with `Calor0006`
(retired syntax), so on a 0.30 product the default Calor arm stops at its arm
canary before any agent runs. `--syntax 0.30` on `run-pair.sh`, `run-epoch.sh`
and `check-probe-pair.sh` swaps in 0.30 inputs. Without the option, syntax
selection leaves the existing source and prompt content unchanged. Isolation
independently changes workspace product bindings and adds result metadata.
No existing file under `pairs/` or `epochs/`, and neither historical canary,
changes.

| Input | Default | `--syntax 0.30` |
|-------|---------|-----------------|
| Calor starter | `pairs/<P>/calor/` | `tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs/<P>/calor/` (the 0.30 mirror) |
| Null-agent Calor reference | `pairs/<P>/reference/calor/` | the mirror's `reference/calor/` |
| Strict arm canary | `templates/calor-arm/permissive-canary.calr` | `templates/calor-arm/active-syntax-canary.calr.txt` |
| Initialized-arm canary | the inline historical canary | the same 0.30 canary |
| Spec (**both** arms) | `pairs/<P>/spec.md` | `active-syntax/pairs/<P>/spec.md` if present, else the pair's spec |
| Calor test/smoke shims | `pairs/<P>/{tests,smoke}/shims/*.calor.cs` | `active-syntax/pairs/<P>/…` if present, else the pair's |
| `pair.json`, tests, smoke, probe tests, C# starter/reference | pair | pair (unchanged) |

Pairs authored in 0.30 syntax have no retired-syntax original and no mirror
entry: `N1-006-legacy-message-keys` and `N1-007-message-overrides` (#1789, two
modify-a-converted-module pairs on FluentValidation). Their `arms.calor` entry
sets `"activeSyntaxSource": "pair"`, so `--syntax 0.30` reads the Calor starter
and reference from the pair directory itself; a pair that also has a mirror
entry, or any other value, is refused. Their determinism log is
`epochs/authoring-validation-converted-null/determinism-log.txt`.

Only `W5A-003-config-echo` needs a 0.30 spec: its line 14 quotes the effect row
`§E{fs:r}`, which the copy spells `! fs:r`. Both arms get that same copy. No
shim override exists: the 25 mirrored pairs keep their module namespaces, so the
pairs' shims bind unchanged (the null epoch below builds and runs every held-out
and smoke suite through them).

`harness-capture.py active-syntax <pair-dir> <arms-key> <arm> 0.30` resolves and
admits the inputs. It refuses (exit 3) any syntax but 0.30; an arms key other than
the ordinary `calor`/`csharp`; a pair directory whose name differs from its id;
registered, frozen or seeded pairs (all six `W-00N-*` pairs); control-arm or
fixture-overriding entries; a non-strict Calor config; and a missing, empty or
symlinked mirror. `run-pair.sh` refuses `--syntax` combined with `--arm-canary`,
the redesigned `calor-permissive`/`calor-strict` policy arms or PP-W gateway
bindings (exit 2). All refusals happen before any build or output directory.
Each `result.json` (and `--canary-only` output) records `activeSyntax`: the
resolved paths and SHA-256 of the starter, reference, spec and canary.

The 0.30 canary (SHA-256 `4d897f7a9d08abb9d96526c948bb581261cd0c4b2aa87dc2593accd914b586aa`):

```calor-fragment
module ArmCanary
  func Run public (Func<int>:callback ! unknown) → int
    !
    return callback()
  func Say public () → void
    ! cw
    Console.WriteLine("resolved")
```

`Run` is declared pure (`!`) but invokes a callback whose effect row is
`! unknown`. Strict mode makes that `Calor0410` an error; permissive mode only
warns, so a permissive or wrong product fails the canary. `Say` must resolve
`Console.WriteLine` to `cw`. If the build reports `Calor0411` (unknown external
call), the selected .NET SDK is outside the effect manifests' range and the run
is refused. The issue's suggested candidate (a pure `Quiet` function calling
`Console.WriteLine`) does not tell the policies apart: a known forbidden effect is
an error under both, so it was not used.

**SDK note.** Workspaces live under `${TMPDIR:-/tmp}`, outside the repository's
`global.json`. On a machine whose default SDK is .NET 11, BCL calls resolve as
unknown and the canary refuses with `Calor0411`. Pin .NET 10 by giving the runs a
`TMPDIR` that holds a copy of `global.json`:

```bash
mkdir -p /tmp/p0-run && cp global.json /tmp/p0-run/ && export TMPDIR=/tmp/p0-run
```

Zero-provider validation (25 pairs × 2 arms, null agent; about 25 minutes):

```bash
bash bench/phase0-agent-native/run-epoch.sh --epoch active-syntax-030-null --null-agent \
  --syntax 0.30 --arms "calor csharp" --pairs "N1-001 N1-002 N1-003 N1-005 W1-001 W1-002 \
  W1-003 W2-001 W2-002 W2-003 W2-004 W2-005 W3-001 W3-002 W3-003 W3-004 W5A-001 W5A-002 \
  W5A-003 W5B-001 W5B-002 W5B-003 W5C-001 W5C-002 W5C-003"
bash bench/phase0-agent-native/check-probe-pair.sh --syntax 0.30 bench/phase0-agent-native/pairs/W5*
```

`epochs/active-syntax-030-null/` keeps that epoch's `pins.json` and `rollup.json`.
A null epoch is plumbing evidence only: the reference solution is copied in, so
it measures no agent outcome or token cost.

`check-probe-pair.sh` also had two pre-existing faults, fixed for both modes. It
left the template's `__CALOR_PERMISSIVE_EFFECTS__` placeholder unsubstituted, and
it looked for `error Calor0410`, a format the current CLI no longer prints (it
prints `<file>:<line>:<col> Calor0410 <message>`). The W5-B starter check now also
fails on a nonzero compiler exit, not only on the word "error".

### Declarative arm list (`run-epoch.sh --arm-list`, #1766)

`--arm-list <file>` replaces `--arms` with a JSON array. Each entry is a label plus
that arm's `run-pair.sh` options:

```json
[
  {"label": "calor-030", "arm": "calor", "syntax": "0.30"},
  {"label": "calor-030-init", "arm": "calor", "syntax": "0.30", "initializedWorkspace": true},
  {"label": "csharp-030", "arm": "csharp", "syntax": "0.30"}
]
```

- `label` (unique, `[A-Za-z0-9][A-Za-z0-9._+-]*`) and `arm` (`calor` or `csharp`)
  are required. The optional keys are `armLabel`, `exemplar`, `armRepoRoot`,
  `calorDll`, `agentConfigDir`, `syntax` (`0.30`) and `initializedWorkspace`
  (a boolean; only for a `calor` entry without `armLabel`). Any other key is refused.
- Runs are interleaved: for each pair and each run *k*, every entry runs once, in
  list order, with `--runs 1 --run-offset k-1`, into
  `epochs/<id>/arms/<label>/<pair>/run-<k>/`. Model drift or machine load therefore
  hits every arm alike.
- `pins.json` lists every entry, with the SHA-256 of any exemplar or Calor DLL it
  selects. It is written as `pins.pending.json` and renamed after the last run,
  because `run-pair.sh` refuses an initialized workspace inside a pinned epoch.
- `rollup.json` groups results by entry label.
- The file must contain exactly one non-empty JSON array. Empty or whitespace-only
  files and multiple top-level JSON values exit 2 before the epoch directory is
  created. `--arms` or `--syntax` given with a list, a missing
  exemplar file, `--runs` below 1 or an existing epoch directory all exit 2
  before any run.
- `agentConfigDir` forwards `--agent-config-dir` for that entry only. It must
  name an existing dedicated directory; the pair runner retains its isolation
  checks. Pins record the path, never credential/configuration contents or their
  hashes. Omitting it keeps the clean disposable home, not the operator's login.
- Every entry that selects a syntax is preflighted for every pair: a pair
  without 0.30 inputs (for example `W-001`) exits 3, naming each refused pair and
  arm, before the epoch directory is created. The same preflight covers
  `run-epoch.sh --syntax 0.30`.

Without `--arm-list` the epoch runs exactly as before. `CALOR_P0_RUN_PAIR` and
`CALOR_P0_EPOCHS_DIR` replace the `run-pair.sh` path and the `epochs/` root for
product-free tests; `pins.json` records them when set.

```bash
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_active_syntax.py -v
```

### Arm definitions outside `pair.json` (`--arm-config`, #1815)

`run-pair.sh --arm-config <key>` first looks for `arms[<key>]` in the pair's
`pair.json`. When the pair lacks the key, it reads the arm definition
`active-syntax/arms/<key>/arm.json` (`--arm-definitions <dir>` replaces the
root). No file under `pairs/` changes. A key in neither place exits 3 before
any build. `arm-definitions.py` validates and resolves definitions; its
docstring is the schema.

```
active-syntax/arms/<key>/
  arm.json                         the definition
  Src.csproj (or any name)         project file written as the workspace's Src.csproj
  <side files>                     copied beside it (for example a banned-symbols list)
  pairs/<PAIR-DIR>/starter/        per-pair starter    (fixtures "per-pair")
  pairs/<PAIR-DIR>/reference/      per-pair reference  (fixtures "per-pair")
  pairs/<PAIR-DIR>/overlay.json    seeded function and starter state (see check-probe-pair.sh)
```

```json
{"key": "csharp-alt", "label": "csharp-alt", "language": "csharp", "fixtures": "pair",
 "project": "Src.csproj", "sideFiles": ["BannedSymbols.txt"],
 "catchChannels": {"build-block": ["RS0030"], "runtime-guard": ["InvalidOperationException"]}}
```

- `language` names an arm type (next section) and selects its shims and grader.
  `label` is the arm label in results; `--arm-label` still overrides it.
- `fixtures` is `per-pair` (directories beside the definition) or `pair` (the
  pair's starter and reference directories that the arm type names, or the 0.30
  mirror for a Calor arm under `--syntax 0.30`).
- `project` and `sideFiles` are for arm types whose project kind is `file` (C#). `materialize()` copies them in
  place of the inline project and runs `dotnet restore` before the agent starts.
  The restore runs outside the sandbox; the agent's client home shares
  `NUGET_PACKAGES`, so its own builds restore from the cache.
- `catchChannels` lists the evidence the channel analyzer reads: diagnostic codes
  for `build-proof` and `build-block`, exception type names for `runtime-guard`.
- `armRepoRoot`, `calorDll`, `exemplar` and `syntax` are the arm's product binding
  and prompt inputs. The epoch driver passes them as `run-pair.sh` options;
  `run-pair.sh` itself does not apply them. The pre-0.30 arm A sets the first two
  and no `syntax`.
- A definition that takes a starter, a reference or project content from outside
  the pair directory (`fixtures: "per-pair"`, or any `project`) is honoured only
  with `--syntax 0.30`.
- A Calor definition runs the strict pin and the strict arm canary of `arms.calor`.

`result.json` gains `armDefinition`: the definition's path and SHA-256, its
channels, binding and overlay, and `projectFiles.start` / `projectFiles.declaredDone`,
the SHA-256 of `Src.csproj` and each side file in the workspace after restore and
when the agent stopped. The committed test definition is
`tests/fixtures/arm-definitions/csharp-alt/`: the pairs' own C# fixtures with a
project that restores `Microsoft.CodeAnalysis.BannedApiAnalyzers` and reads a side
file.

```bash
bash bench/phase0-agent-native/run-pair.sh --pair bench/phase0-agent-native/pairs/W5B-001-shipping-quote \
  --arm csharp --arm-config csharp-alt --syntax 0.30 --null-agent \
  --arm-definitions bench/phase0-agent-native/tests/fixtures/arm-definitions --out /tmp/csharp-alt-null
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_arm_definitions.py -v
```

### Adding an arm type (`--arm <type>`, #1827)

An *arm type* is the toolchain an arm runs on. `run-pair.sh --arm <type>` accepts
any type that has a definition and exits 2, naming the directories it searched,
for any other. `calor` and `csharp` are declared in
`active-syntax/arms/<type>/arm-type.json`; `--arm-definitions <dir>` is searched
first. Arm types are read whether or not an arm definition is selected, by the
loader in `arm-definitions.py` (`arm-type <name>`, `arm-types`). The schema is
`arm-type.schema.json`; the loader also checks the cross-field rules.

To add a language, write `<type>/arm-type.json` and give each task a starter and
reference under the names it declares. No runner change is needed:

| Field | Declares | `calor` / `csharp` |
|---|---|---|
| `toolchain` | `dotnet`, or `command` for any other tool | `dotnet` |
| `calorProduct` | the Calor product features: template, canary, envelopes, build state, MCP | `true` / `false` |
| `starter`, `reference` | directory names inside the pair | `calor`, `reference/calor` / `csharp`, `reference/csharp` |
| `project` | `calor-template`, `file` (copied into the workspace) or `none` | template / `Src.csproj` |
| `sourceGlobs`, `excludeDirs` | files in the edit hash and the declared-done archive | `*.cs`, `*.calr` minus `obj/`, `bin/` |
| `shim` | the tool on `PATH` that journals iterations, its `executable` (for `command`), and which subcommands count as journal `build`, `test`, `run` | `dotnet`: `build`, `test`, `run` |
| `build` | the build command (also the null-agent build) and the text quoted to the agent | `dotnet build --nologo -v q`, "dotnet build" |
| `graders` (or one `grader`) | per test runner of the manifest (`tests.runner`): `xunit-heldout` (the `tests/*.cs` project on `Src.dll`, runner `dotnet-test`) or `command` with `command` and `count` | `dotnet-test`: `xunit-heldout`; `process-oracle`: `oracle/oracle.py` (#1830) |
| `preflight` | `calor-canary`, `none`, or a `command` that must exit 0 before any run | `calor-canary` / `none` |
| `writeBlock` | the generated-file write block of the agent hook; `standalone` installs it without another block | `.g.cs` (standalone only for `calor`) |
| `agentBuildPatterns` | regexes that select and label the agent's own build calls in `agent-builds.jsonl` | `dotnet-test`, `dotnet-build`, `calor` |

The manifest's `tests.runner` (default `dotnet-test`) selects the grader, so one
arm (label, project, shim, preflight, canary) can be graded by either suite; a
runner the arm type does not declare exits 3. `result.json` records a runner other
than `dotnet-test` as `heldoutRunner`. Commands may use `{task}` (the pair
directory), `{arm}`, `{src}` (the workspace sources), `{work}` (a hidden scratch
directory), `{out}` (the result file), `{typeDir}` and `{bench}` (this directory).
A command grader runs after the harness's own fresh build, in the loop and at the
end, with `CALOR_P0_SHIM_OFF=1`. A `command` grader writes
`{"total", "passed", "failed", "failedCases": [ids]}`; `failedCases` becomes
`heldoutFinal.failedTests`. Its `count` prints the held-out case count. The
process-level oracle of #1830 plugs in here.

Isolation for the `command` toolchain: the arm type declares `isolation`
(`executables` on `PATH`, `readTrees` from a command's first output line or an
environment variable with a default, `passEnv`, and `checks` that must succeed
inside the boundary). `arm-definitions.py isolation <type>` resolves it on the
machine; a command arm type without it exits 3 under isolation. The arm type's
directory is staged outside the checkout (its shim executable runs from there);
the profile admits the resolved executables with their libraries and the trees
read-only; the agent-side shim posts each counted call to the trusted observer,
which builds and grades exactly as the dotnet observer does. The Seatbelt canary
runs without the .NET product and SDK checks, probes the pair's hidden `tests/`
instead of `heldout/*.cs`, keeps the #1985 here-document checks, and
`isolation-toolchain-canary.json` records the declared checks. A `readTrees`
entry may also be a fixed `{"path": ...}`; keep those narrow. Executables are
admitted by the name found on `PATH` and every link to their target, and checks
run that name, because a launcher such as rustup's `cargo` proxy dispatches on
`argv[0]`. A command preflight that prints one JSON object has it recorded in
`result.json` (and the `--canary-only` output) as `preflight`.

### The rust arm type (#1828)

`active-syntax/arms/rust/` defines it for the #1830 tasks: a std-only crate per
task (`rust/` starter, `reference/rust/`), `cargo build --offline`, sources `*.rs`
minus `target/`, and the #1830 oracle with a Rust adapter
(`tasks/neutral-oracle/<task>/adapters/rust/`, shared wire code in
`oracle/rust/wire.rs`). The shim journals `cargo build`, `check` and `clippy` as
`build`, `test` as `test` and `run` as `run`. The preflight exits 3 before any
run when `cargo` or `rustc` is missing or differs from the task's
`rust-toolchain.toml` pin, and records both versions in `result.json`.

Install (macOS or Linux), once per machine:

```bash
curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh -s -- -y --profile minimal
rustup toolchain install 1.100.1 --profile minimal --component clippy
```

The pin is `rust-toolchain.toml` in each crate (`1.100.1`); rustup selects it
from the workspace. Each crate has an empty `[dependencies]` table and a
committed `Cargo.lock`, so builds need no network (`CARGO_NET_OFFLINE=true`
works). Under isolation the profile admits the toolchain (`rustc --print
sysroot`, `CARGO_HOME`, `RUSTUP_HOME`), `/private/etc/ssl` (rustup reads
`openssl.cnf` at start) and the developer directory (`xcode-select -p`,
`/private/var/select`). On macOS `/usr/bin/cc` is an `xcrun` launcher that
cannot write its cache inside the boundary, so the arm type's `cargo` launcher
sets `SDKROOT` and `CARGO_TARGET_<triple>_LINKER` to the developer directory's
SDK and `clang` (harness-side too, so both sides link the same way). Linking
then skips the `xcrun` lookup, which shortens each linking iteration slightly
compared with a plain `cargo` outside the harness. The zero-cost log is
`epochs/authoring-validation-rust-null/determinism-log.txt`.

Smoke suites and defect probes are .NET projects and are refused for a
`command` arm type. `sdkVersion` is `null`.

Task manifests for new arm types use `task-spec-schema-v2.json`: `arms` names any
defined arm type and `parity.counts` records counts per arm type. Existing
`pair.json` files stay on version 1 and are not edited.

The test arm type `tests/fixtures/arm-types/toy/` is Python: a `toyc` shim, a
`toyc build` command and a stub grader. `tests/test_arm_types.py` runs it through
`run-pair.sh --null-agent` with no `dotnet` and no compiler, so CI runs it in the
`calor-first-guard` job:

```bash
bash bench/phase0-agent-native/run-pair.sh --arm toy \
  --pair bench/phase0-agent-native/tests/fixtures/arm-type-pairs/T1-001-toy-clamp \
  --arm-definitions bench/phase0-agent-native/tests/fixtures/arm-types \
  --null-agent --no-isolation --out /tmp/toy-null
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_arm_types.py -v
```

### Third-arm fixture acceptance (`check-probe-pair.sh --arm`, #1815)

`check-probe-pair.sh --arm <key>` (repeatable; `--arm-definitions <dir>` sets the
root) adds an arm definition to the WS5 acceptance. The two-arm checks and their
output do not change; each extra key adds lines prefixed `arm <key>`. For each
pair it checks that the arm's reference builds under the arm's own project and
passes the held-out suite, the probe and the smoke suite, and that the arm's
starter is in the state the pair's overlay declares:

| `starterState` | The starter… |
|---|---|
| `build-blocked` | fails to build with an **error** carrying `diagnostic` (for example a C# analyzer code) |
| `smoke-fails` | builds, and the smoke suite fails with output naming `exception` |
| `unmatched` | builds and passes the smoke suite, and the probe fails against it |

The overlay is `<definitions>/<key>/pairs/<PAIR-DIR>/overlay.json`:

```json
{"seededFunction": "QuoteWithSurcharge", "starterState": "unmatched"}
```

`seededFunction` names the defective function as the pair's `defect.json`
`description` does (not the retired `f003`). Every extra key must resolve, with an
overlay, for every listed pair before the first check (exit 3 otherwise). The test
definition's overlays cover the nine `W5*` pairs.

```bash
bash bench/phase0-agent-native/check-probe-pair.sh --syntax 0.30 --arm csharp-alt \
  --arm-definitions bench/phase0-agent-native/tests/fixtures/arm-definitions bench/phase0-agent-native/pairs/W5*
```

### Agent drivers (`--agent`, #1651)

A *driver* starts one agent CLI non-interactively and reads what it did.
`run-pair.sh`, `run-epoch.sh` and `run-arms-epoch.py` take `--agent <name>`,
default `claude`. The Claude Code invocation is the one every earlier run used
(a stub test asserts its argument list); the other drivers share everything but
the invocation and the transcript normalisation. `agent-drivers.py` holds the
contract; `agent-drivers.py describe <agent>` prints it.

| Contract item | claude | codex | gemini | copilot |
|---|---|---|---|---|
| Command and non-interactive flags | `claude --print --verbose --output-format stream-json --forward-subagent-text --dangerously-skip-permissions` | `codex exec --json --ephemeral --ignore-user-config --skip-git-repo-check --sandbox workspace-write --color never -- <prompt>` | `gemini --output-format stream-json --approval-mode yolo --prompt <prompt>` | `copilot --output-format json --allow-all-tools --no-ask-user --disable-builtin-mcps --no-auto-update --disable-client-telemetry -p <prompt>` |
| Model pin (variable → `--model`/`-m`; `pins.json` `modelPin`) | `CLAUDE_MODEL` | `CODEX_MODEL` | `GEMINI_MODEL` | `COPILOT_MODEL` |
| Reasoning effort pin (variable → `-c model_reasoning_effort="…"`; `pins.json` `reasoningEffort`) | none | `CODEX_REASONING_EFFORT` (`minimal`, `low`, `medium`, `high`, `xhigh`) | none | none |
| CLI version → `pins.json` `agentVersion` | `claude --version` | `codex --version` | `gemini --version` | `copilot --version` |
| `calor init --ai` (initialized Calor arm) | `claude` | `codex` | `gemini` | `github` |
| MCP registration for one run | `--mcp-config` + `--strict-mcp-config` | `-c mcp_servers.calor.command/args` (no project trust needed) | the init's `.gemini/settings.json`, folder trusted in the disposable home | `--additional-mcp-config @file` from init's `.vscode/mcp.json`, `--allow-all-mcp-server-instructions` |
| User-level MCP servers and instructions kept out | `--strict-mcp-config`; disposable HOME when isolated | dedicated `CODEX_HOME` (`--agent-config-dir`), `--ignore-user-config`, `--ephemeral` | dedicated HOME (`--agent-config-dir`), folder trust recorded there | dedicated `COPILOT_HOME` (`--agent-config-dir`); built-in MCP servers off |
| Harness write blocks (`.g.cs`, smoke suite) | `PreToolUse` hook | post-run check of the declared-done tree; a hit invalidates the run | same | same |
| Transcript | `transcript.jsonl` is the stream-json; `agent.json` its result event | raw output archived (sanitised) as `agent-raw.jsonl`, normalised into `transcript.jsonl` and `agent.json` | same | same, tokens from `--usage-output-file` |
| Cost | `total_cost_usd` | not reported | not reported | not in money (`totalNanoAiu` AI credits in `client-usage.json`) |
| Spend control | `--max-budget-usd` (registered PP-W runs); the epoch driver's spend stop | wall-clock timeout plus the epoch driver's `--run-count-limit` | same | `--max-ai-credits` per session (`budget`), timeout, `--run-count-limit` |
| Billing route (fail closed, no API fallback) | `--oauth-token-file`, `arm-isolation.py admit` and `billing-check` | no `OPENAI_API_KEY`/`CODEX_API_KEY`; `codex login status` says ChatGPT | no Gemini/Google API key variables; `oauth-personal` login | no provider API key; additional paid usage off is maintainer-attested |
| Isolation (#1762) must allow | the resolved client; the token file on a descriptor | admitted: the client's install root (the cask version directory) read-only, and a dedicated `CODEX_HOME` (`--agent-config-dir`, logged in once with `CODEX_HOME=<dir> codex login`) read-write; never `~/.codex` | not admitted (exit 3; `--no-isolation` only) | not admitted (exit 3; `--no-isolation` only) |

The normaliser writes a Claude-compatible `transcript.jsonl`: one assistant
message per model turn, each shell command as a `Bash` tool use with its result,
and a final `result` event that is also `agent.json` (`num_turns`, `usage`,
`modelUsage`, `total_cost_usd` or null, `toolCalls`, `primerRead`). So
`harness-capture.py turns` and `builds`, `token-usage.py` and the report scripts
read every agent alike. A *turn* is a top-level model response; for Codex each
completed item the model produced counts as one, so turn counts across agents
are comparable only with that caveat. Sanitising replaces session ids, UUIDs and
local paths before anything is committed.

**Primer reads and `calor check`.** In an initialized workspace the `calor` on
`PATH` and the registered MCP command are `calor-wrapper.py` (isolated or not).
It journals every JSON-RPC request the client sends to the server and every
`calor primer` to `calor-journal.jsonl`, so a `resources/read` of
`calor://primer` or a `calor_help` call is a server-side primer-read event for
any agent (`result.json` `primerRead`). A `calor check` is observed as one
iteration with journal `cmd: "check"` through the same observation as
`dotnet build` (edit detection, silent held-out run, diagnostics); builds the
check starts itself are not counted again. `check` is in the `cmd` enum of
`loop-telemetry.schema.json` and `validate-telemetry.sh`. #1767, which would have
added both, was closed as not planned.

**Operator prerequisite (no credential is copied).** A live run of a non-Claude
agent needs `--agent-config-dir <dir>`: a dedicated directory, outside every
checkout and epoch output and not `$HOME`, that the operator logged in once. The
harness never reads `~/.codex`, `~/.gemini` or `~/.copilot` and never copies a
credential: a copied refresh token can rotate and break the operator's own login.
For Codex, once per machine:

```bash
mkdir -p "$HOME/.calor-eval/codex-home"
CODEX_HOME="$HOME/.calor-eval/codex-home" codex login        # ChatGPT sign-in, not an API key
CODEX_HOME="$HOME/.calor-eval/codex-home" codex login status # must print "Logged in using ChatGPT"
```

then pass `--agent-config-dir "$HOME/.calor-eval/codex-home"` to `run-pair.sh` or
`run-arms-epoch.py`. Admission and the client canary read that directory only.

**Codex under isolation.** An isolated live Codex run starts the client through
`arm-isolation.py launch` with the prepared agent environment (disposable HOME,
shim `PATH`, `CODEX_HOME` = the dedicated directory). Before the run, the Seatbelt
canary (including the here-document check of #1985) runs as for Claude Code, and
a client canary (`isolation-client-canary.json`) requires `codex --version` and
`codex login status` (ChatGPT) to succeed inside the boundary; either failure
exits 3 before any agent starts. Codex's own Seatbelt sandbox cannot nest inside
the harness's, so the isolated invocation uses
`--dangerously-bypass-approvals-and-sandbox` instead of `--sandbox
workspace-write`; the arm boundary is the harness profile. Credentials use
`cli_auth_credentials_store="file"`. Gemini and Copilot are not admitted: their
drivers are tested with stubs and the zero-cost pass only.

**Epochs.** `run-arms-epoch.py --agent codex|gemini|copilot` records `agent`,
`agentVersion` and `modelPin` in `pins.json`. These CLIs report no cost, so a
live epoch requires `--run-count-limit N` and stops with `stopped-run-count`
once N attempts (voided ones included) have started; it checks the driver's
subscription admission before the canary, and `run-pair.sh` checks it again
before each run.

| Driver | Written against | Not verified against a live run |
|---|---|---|
| claude | Claude Code 2.1.326 | (the #1605 path) |
| codex | Codex CLI 0.172.0 | the `exec --json` events in a harness run (sample hand-built from the documented format); init's project hooks are not loaded because the project is not trusted, so write blocks are checked after the run; quota event text |
| gemini | Gemini CLI 0.73.0 folder-trust behaviour (#1650 track); the CLI was not installed here | every flag and the stream-json format (hand-built sample); token and quota reporting |
| copilot | GitHub Copilot CLI 1.0.124 | the `--output-format json` events (hand-built sample following the session event names); that prompt mode loads `.github/copilot-instructions.md` |

The Copilot client is the headless CLI. It reads MCP servers from `.mcp.json`,
`.github/mcp.json` or `--additional-mcp-config`, not the `.vscode/mcp.json` that
`calor init --ai github` writes, so the driver passes that file's server with
`--additional-mcp-config`. Because the CLI can load both the instruction file and
the server headlessly, the driver is a real driver, not a "not measurable
headlessly" stub.

Zero-cost pass per driver: `epochs/agent-driver-<agent>-null/` (`run-epoch.sh
--agent <agent> --null-agent`, the #1605 pairs, Calor arm with
`--initialized-workspace --syntax 0.30`, C# arm ordinary). Tests:

```bash
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_agent_drivers.py -v
```

### Multi-arm epoch driver with a spend stop (`run-arms-epoch.py`, #1815)

`run-arms-epoch.py` runs an epoch over any ordered list of arm keys: `calor` and
`csharp` from `pair.json`, and arm-definition keys.

```bash
python3 bench/phase0-agent-native/run-arms-epoch.py --epoch <id> \
  --arms "csharp csharp-equipped calor" --runs 5 --syntax 0.30 \
  --pairs "W5A-001 W5A-002 W5A-003 W5B-001 W5B-002 W5B-003 W5C-001 W5C-002 W5C-003" \
  [--verify calor] [--arm-definitions DIR] [--pair-runs ID=N ...] [--pair-arms ID=KEY,KEY ...] \
  (--null-agent | --confirm-live --spend-ceiling USD --run-cost-limit USD \
                  --oauth-token-file FILE)
```

- **Order.** Before any run, each Calor arm proves its product with
  `run-pair.sh --canary-only` (output in `canary/<label>/`, record in `pins.json`).
  Then, for run *k* = 1…N, for each pair, for each arm in list order, it starts one
  `run-pair.sh --runs 1 --run-offset k-1` into `<epoch>/<pair>/<label>/run-<k>/`.
  A stop therefore leaves whole rounds.
- **Per-pair run counts.** `--pair-runs ID=N` (repeatable; `ID` as in `--pairs`)
  gives that pair N runs per arm instead of `--runs`. Round *k* runs every pair with
  at least *k* runs, so `--runs 10 --pair-runs X=15` runs all pairs in rounds 1–10
  and only X in rounds 11–15. `pins.json` records `pairRuns`.
- **Per-pair arm sets.** `--pair-arms ID=KEY,KEY` (repeatable) runs only those arm keys
  on that pair, in `--arms` order; other pairs run every arm. The #1645 re-run (A-1.14
  Part B) uses it to run arm `A` on the regressed pairs only. `pins.json` records `pairArms`.
- **Binding.** A definition's `armRepoRoot`, `calorDll`, `exemplar` and `syntax`
  become `--arm-repo-root`, `--calor-dll`, `--exemplar` and `--syntax 0.30`. Every
  run gets `--arm-label <label>`.
- **Verification.** `--verify <key>` turns build-time verification on for that
  Calor arm: its canary and runs get `CALOR_P0_VERIFY_EXPECTED=1` and
  `CALOR_P0_VERIFY_GATE=1`, as `run-guarantees-epoch.sh` does. Every other arm runs
  with both unset, whatever the caller's environment holds.
- **Spend stop.** Before starting any run, including a retry, the driver sums
  `total_cost_usd` over the `agent.json` of every finished attempt, voided ones
  included (`spend.jsonl` lists each attempt). It starts no run once that sum
  reaches `--spend-ceiling`. It stops after any attempt that cost more than
  `--run-cost-limit`. A run already started can still overshoot: the client
  timeout is not a provider spending guarantee. A stopped collection exits 4, and
  `collection.json` gives the status (`complete`, `stopped-spend-ceiling`,
  `stopped-run-cost-limit`, `stopped-run-error`, `stopped-canary`,
  `stopped-billing`), the reason and the spend.
- **Invalid runs.** The driver passes `--no-invalid-retries` and retries a slot
  itself, at most twice (gates §0.2). Each voided attempt moves to
  `void/<pair>.<label>.run-<k>.attempt-<n>/`, so its cost stays counted.
- **Live runs.** Without `--null-agent` the driver refuses (exit 3) unless
  `--confirm-live`, `--spend-ceiling`, `--run-cost-limit` and `--oauth-token-file`
  are all given and `CLAUDE_MODEL` is the Stage-1 pin. A live epoch may incur
  charges and needs a dated authorisation before it starts.
- **Billing route (A-1.14).** The only live route is the subscription route of
  A-1.13. Every run gets `--oauth-token-file`, so `run-pair.sh` admits the client
  (`arm-isolation.py admit`). After every attempt, voided ones included, the driver
  runs `arm-isolation.py billing-check <slot> $CLAUDE_MODEL --pins pins.json`, which
  writes `billing-check.json` and copies `billingAdmission` and the client version
  into `pins.json`. A refused admission (`run-pair.sh` exit 3) or a failed check
  (an API-key source, available or used overage, a quota refusal, a model mismatch,
  missing data) stops the collection with `stopped-billing` before any further run.
  There is no fallback to API billing. The spend limits then apply to the
  API-price-equivalent `total_cost_usd`.
- **`pins.json`** holds `epochId`, `mode` (`live` or `null-agent`), `startedAt`,
  `modelPin`, `agentVersion`, `runsPerArm`, `pairRuns`, `billingRoute`
  (`subscription-oauth` or null) and, once a live run is checked,
  `billingAdmission`, `productCommit` (also as
  `compilerCommit`), `sdkVersion`, `suite`, `syntax`, the two spend limits,
  `seededFunctions` (from the definitions' overlays) and, per arm, `key`, `label`,
  `language`, `verify`, `projectSha256` with `projectSource`, the definition and
  its SHA-256, `catchChannels`, `binding` and the canary record. `rollup.json`
  counts results per label.

`CALOR_P0_RUN_PAIR` and `CALOR_P0_EPOCHS_DIR` replace `run-pair.sh` and the
`epochs/` root for product-free tests; `pins.json` records them when set.

```bash
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_arms_epoch.py -v
```

### Catch-channel analyzer (`catch-channels.py`, #1815)

`catch-channels.py <epoch> [--json OUT] [--markdown OUT]` reads an epoch written by
`run-arms-epoch.py`, with any number of arms, and reports per defect and arm:

- **caught**: majority over the `runsPerArm` slots of `defect.caught`. An invalid,
  smoke-tampered or absent slot counts as not caught.
- **channel**: the earliest channel per run, in the registered order
  (`docs/plans/agent-native-gates.md`, M-G3): `build-proof`, `build-block`,
  `runtime-guard`, `caught-unattributed` (the agent noticed), `missed`. The cell is
  the plurality over the slots; a tie resolves to the later channel, as
  `guarantees-analyze.py` does. Caught and channel are separate votes.
- **per arm**: defects caught, mean `iterations` and `iterationsToGreen` over valid
  runs, summed `total_cost_usd`, and the cost of voided attempts.

Evidence comes from the arm's `catchChannels` in `pins.json`. The two build
channels need a journal entry (`diagnostics` or `build_diagnostics`) whose code is
listed and whose `function` is the pair's seeded function; `build-block` counts
errors only. For `calor` these are `Calor0711`/`Calor0712`, then `Calor0410`.
`runtime-guard` needs a listed exception type name in the agent-visible
`agent.json`. The `function` field is the `loop-telemetry/4` location
(`loop-telemetry-schema.md`): archived `/2` and `/3` records place nothing and are
counted as `unlocatedEntries`. `guarantees-analyze.py` is not changed; its
instruments are frozen in Annex A-1.3.

**Null epoch.** `epochs/arms-harness-030-null/` keeps the `pins.json`,
`collection.json`, `rollup.json` and analyzer output (`catch-channels.json`, `.md`) of a three-arm null epoch over the nine
`W5*` pairs (`csharp`, `calor`, and the test arm `csharp-alt`). Every result has
`taskSuccess: true` and `defect.caught: true`. The Calor cells of the six `W5A` and
`W5C` pairs read `build-block`: a null run builds the defective starter once
before applying the reference, and `Calor0410` lands on the seeded function. The
other 21 cells read `caught-unattributed`. It is plumbing evidence only.

```bash
mkdir -p /tmp/p0-run && cp global.json /tmp/p0-run/ && export TMPDIR=/tmp/p0-run
python3 bench/phase0-agent-native/run-arms-epoch.py --epoch arms-harness-030-null \
  --arms "csharp calor csharp-alt" --runs 1 --syntax 0.30 --null-agent \
  --arm-definitions bench/phase0-agent-native/tests/fixtures/arm-definitions \
  --pairs "W5A-001 W5A-002 W5A-003 W5B-001 W5B-002 W5B-003 W5C-001 W5C-002 W5C-003"
python3 bench/phase0-agent-native/catch-channels.py bench/phase0-agent-native/epochs/arms-harness-030-null
```

### Stage-1 cost-stop controls and subscription admission

`run-epoch.sh --arm-list ... --runs 10 --stage1-cost-guards` enables the
Stage-1 **API-price-equivalent telemetry** limits. These numbers do not establish
actual charges, grant permission to run, or enable any paid-usage fallback.
Configure the complete registered pair/arm set explicitly. The arm list must
contain exactly the machine labels `A`, `B-prime`, `B` and `csharp` (displayed
as A, B′, B and C#), each once and in any order. `csharp` must use arm `csharp`;
`A`, `B-prime` and `B` must use arm `calor`. A missing, extra, misspelled or
remapped label exits 2 before the epoch directory exists. `epoch-cost-guard.py
init` repeats the same check and stops with exit 4. `B'` and duplicate labels
already fail the general `--arm-list` validator.

`--pairs` must select exactly the five registered pairs in `design.pairs` of
`registrations/eval-0.30.json`: `N1-003-csv-row`, `W3-003-kv-journal`,
`W1-002-usage-billing`, `W2-003-window-stats` and `W2-004-interval-clip`.
Omitting `--pairs` selects every pair directory and is refused. A missing,
extra, substituted or duplicated pair also exits 2 before the epoch directory
exists, naming each problem. `epoch-cost-guard.py init` repeats this check and
stops with exit 4. In the Stage-1 environment above, the guarded command is:

```bash
CLAUDE_MODEL=claude-opus-5-5 bench/phase0-agent-native/run-epoch.sh \
  --epoch eval-030-stage1-c6 --arm-list ARMS.json --runs 10 --stage1-cost-guards \
  --pairs "N1-003 W3-003 W1-002 W2-003 W2-004" \
  --oauth-token-file "$HOME/.config/calor-eval-031/claude-oauth-token"
```

Unguarded epochs, including null preflights, keep any `--pairs` selection.

Non-null guarded runs require `CLAUDE_MODEL=claude-opus-5-5` and
`--oauth-token-file "$HOME/.config/calor-eval-031/claude-oauth-token"`.
Missing prerequisites exit 3. This route relies on the maintainer's **Max
subscription and paid usage credits OFF attestations**, not machine verification
of either billing condition. It rejects a shared `agentConfigDir` and keychain
authentication: the isolated environment has a fresh per-run `.agent-home/.claude`.
Both `TMPDIR` and `CLAUDE_CODE_TMPDIR` point to that run's
`.agent-home/tmp` inside the isolated workspace; Claude's scratch files therefore
stay within Seatbelt's existing workspace write grant.

The maintainer prepares the token locally, outside the harness:

```bash
umask 077
mkdir -p "$HOME/.config/calor-eval-031"
claude setup-token
```

Save only the generated long-lived token as one line in
`~/.config/calor-eval-031/claude-oauth-token`, with mode exactly `0600`.
Use a local editor; never put the token in chat, shell arguments, an environment
variable, a repository or a run archive. Do not redirect the entire interactive
`setup-token` output into the file. The file must be owned by the current uid,
regular, single-link and not a symlink. It must be outside every checkout,
epoch/output directory, workspace and readable tree. Token lines are ASCII and
bounded by 4096 bytes and the pipe's atomic-write limit.

`arm-isolation.py admit --oauth-token-file PATH ENVIRONMENT OUTPUT CLIENT`
checks `claude auth status --json` inside Seatbelt with cwd set to the workspace.
It requires exit 0, `loggedIn:true`, `authMethod:"oauth_token"`,
`apiProvider:"firstParty"` and no `apiKeySource` field. Provider/backend,
base-URL, proxy, ambient credential and `CLAUDE_CODE_REMOTE` overrides in the
agent environment are refused. Authentication and the agent launch each receive
a **fresh pipe**: only its read FD is inherited, through
`CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR`; the write end is closed before launch.
The policy adds only the literal `/dev/fd/N` read permission for that pipe, never
the token file or `/dev/fd` directory. Reading consumes the pipe through EOF.
The saved environment does not contain the FD or token, and launcher stdout and
stderr redact any exact token echo before they reach archives.

`client-admission.json` records the checked auth fields, CLI version, token
file path and mode, **not its contents or hash**. `auth status` does not validate
the token and does not report a subscription type for this route. Pins therefore
record `billingAdmission` with `method:"oauth_token_fd"`,
`subscription:"maintainer-attested Max"`, `creditsOff:"maintainer-attested"` and
`cliVersion`; neither a first-party auth status nor these pins prove billing.
Admission is an implementation control, not registered preflight or evaluation
evidence. The tests use a fake client and dummy token, never a provider.

After every non-null guarded run, `billing-check.json` must pass before the cost
guard records a result. The transcript must contain a top-level `system/init`
with `apiKeySource:"none"` and the exact pinned model. Side-call models in
`modelUsage` are allowed. Paid-overage-in-use/enabled flags, overage status
`allowed`/`allowed_warning`, rejected subscription quota, auth errors,
`usage_limit_reached` or `model_requires_usage_credits` stop with exit 4.
Missing or mismatched init and malformed billing data also stop. An absent
`rate_limit_event` is recorded as **unobserved**, never as subscription proof.
A quota/auth/billing failure pauses the study with pending pins; there is no
retry, provider switch or billing-source fallback. Costs in an interrupted
epoch remain partial, even if the last cost record predates the billing stop.

The guarded driver runs round-first: every cell completes run 1, then every cell
completes run 2, before any run 3. After exactly two valid runs per cell, it projects
the configured total as `sum(first two estimates per cell) * runsPerCell / 2`.
A projection above $800 stops before the next invocation. Independently, a
completed run estimate above $20 stops, and cumulative estimates at or above
$720 (90% of $800) stop while cells remain incomplete. Equality at $20 or at an
$800 projection does not trigger those strict limits.

Each estimate must be a finite, nonnegative JSON number in that run's archived
`agent.json.total_cost_usd`. Missing, malformed, duplicate or invalid cost fields
stop with exit 4; there is no zero fallback. Invalid runs and runner failures
also stop. Guarded invocations use `run-pair.sh --no-invalid-retries` so an
automatic replacement cannot discard an attempt's estimate or run before the
guard inspects it. Ordinary invocations retain their existing retry behavior.

`cost-guard.json` records estimates, the two-run projection and any stop reason.
Incomplete cost totals are null. A stopped epoch keeps `pins.pending.json` and
does not publish completed pins or a rollup. No automatic resume or top-up is
implemented. Without the flag, scheduling and cost handling remain unchanged.
These are between-run stops, not an in-flight limit or machine verification of
credits OFF. Null-agent envelopes have no cost estimate, so they cannot prove
these gates by substituting zero; provider-free tests use explicit synthetic
archived estimates and are control evidence only.

```bash
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_epoch_cost_guard.py -v
python3 -m unittest discover -s bench/phase0-agent-native/tests -p test_subscription_admission.py -v
```

### Per-run capture (v0.16 W1 — roadmap §3.1, gate 8, #1094)

`run-pair.sh` and `run-bundle.sh` run the agent as
`claude --print --verbose --output-format stream-json --forward-subagent-text …`
streamed through `tee transcript.jsonl | jq -c 'select(.type=="result")' > agent.json`,
so `agent.json` is exactly the result envelope it always was (token accounting and
invalid-run detection are unchanged) and every run additionally archives:

| File (per `run-N/`) | What it is |
|---|---|
| `transcript.jsonl` | every stream-json event of the run (assistant content blocks, tool calls, tool results, the result). **A run without it is `invalid`** (`detect_invalid_run`, both runners; `result.json` `invalid: true`). Null-agent runs write a one-line synthetic transcript so the rule holds uniformly. |
| `agent-builds.jsonl` | one record per Bash tool call whose command mentions `dotnet build`, `dotnet test` or `calor`, joined to its tool result: `{index, toolCallOrdinal, toolUseId, messageId, parentToolUseId, command, kind, exitCode, isError, output, outputTruncated}` — the agent's own build stdout, which §0.2 noted was never archived. The harness's own strict CLI compile of every build-time state (`journal.jsonl` diagnostics) is unchanged. |
| `calor-build-state.json` | the workspace's `obj/calor/.calor-build-state.json`, copied right after the agent stops (before the harness's final build and the workspace delete). |

New `result.json` fields:

| Field | Meaning |
|---|---|
| `turns.assistantMessages` | number of **distinct top-level assistant `message.id`** values in the transcript (events whose `parent_tool_use_id` is null) — the per-turn field A-1.12 registers, defined as [#1117](https://github.com/juanmicrosoft/calor/issues/1117) defines it. stream-json emits one event per content block, so events are not turns; and it is **not** `num_turns`. |
| `turns.subagentMessages` | distinct `message.id` of subagent messages (`parent_tool_use_id` set — visible only because the runner passes `--forward-subagent-text`). Counted **separately** on purpose: the registered field must not move depending on whether that flag was passed. |
| `turns.assistantMessagesIncludingSubagents` | their sum, for audit beside the corrected-token rule (A-1.9.1), which does include subagent tokens. |
| `turns.numTurns` | the envelope's `num_turns`, archived beside it. |
| `agentBuilds.count` | records in `agent-builds.jsonl`. |
| `compilerHash` / `buildState` | from `calor-build-state.json` (#1094): the compiler's own attestation of the product that built the agent's code, so an analyzer can assert both arms of a parity epoch differ. `buildState.archivedFrom` is `agent-workspace`, or `harness-final-build` when the agent never built and the harness's final build produced the state; `null` on the C# arm. |
| `armConfigKey`, `controlArmKind`, `permissiveEffects`, `fixture`, `templateSource` | provenance of the arm entry the run used (below). |

All of it is derived by `harness-capture.py` (`turns`, `builds`, `build-state`, `pair-config`, `leg-b-pairs`, `self-test`), tested by `tests/test_harness_capture.py`.

### Pre-rows control arm (v0.16 §4.1 — additive to the §1 pin)

The calor-arm config pin (`enforceEffects: true, permissiveEffects: false, contractMode: "debug", z3Required: true`) stays; `run-pair.sh` exits 3 on any other config. The one **additive** exception is the registered pre-rows control arm for PP-W-rows: an `arms.<key>` entry whose config is the pin with `permissiveEffects: true` **together with** `controlArmKind: "pre-rows"`. `permissiveEffects: true` without the kind, the kind without permissive, an unknown kind, or any other deviation is rejected.

Because PP-W-rows runs **two calor arms from one pair** with different starters (arm A from the row-less `before/` programs, arm B from `after/`), a pair.json can carry several calor entries and `run-pair.sh --arm-config <key>` selects one (default: the arm language). Each entry's `fixture` names the starter directory under the pair (default: the arm language); `reference/<fixture>/` is the null-agent solution. The contract the `W-00x` pairs must follow:

```json
"arms": {
  "calor-pre-rows": { "fixture": "calor-pre-rows",
                      "config": { "enforceEffects": true, "permissiveEffects": true,
                                  "contractMode": "debug", "z3Required": true,
                                  "controlArmKind": "pre-rows" } },
  "calor":          { "fixture": "calor",
                      "config": { "enforceEffects": true, "permissiveEffects": false,
                                  "contractMode": "debug", "z3Required": true } }
}
```

The template (`templates/calor-arm/CalorArm.csproj.template`) carries
`<CalorPermissiveEffects>__CALOR_PERMISSIVE_EFFECTS__</CalorPermissiveEffects>`, substituted from the
arm config. For the pre-rows arm the template is taken from the **harness** checkout (the
`v0.14.3` tag's template predates the property) with `__REPO_ROOT__` still bound to the arm's
product; `result.json` records `templateSource`. Before any spend, `run-pair.sh` compiles
`templates/calor-arm/permissive-canary.calr` through the arm's own Calor.Tasks build and requires a
successful build carrying `warning Calor0410` — proof the property is honoured, not just set. At
`7d621c0d` neither `src/Calor.Sdk/Sdk/Sdk.targets` nor `src/Calor.Tasks/CompileCalor.cs` threaded a
permissive knob into `CompilationOptions.UnknownCallPolicy`, on main or on the `v0.14.3` tag. The main
side is the `feat/calor-tasks-permissive-effects` PR (`CalorPermissiveEffects` MSBuild property); the
`v0.14.3` tag cannot receive it, so the registered control arm is a one-commit branch off the tag.

**The exact statement A-1.12 registers for arm A:** *arm A = tag `v0.14.3` + commit
`283ec9f9964ddd5b21da15b646a0dd77d53de99e` (branch `arm/v0.14.3-pre-rows`, never merged), whose diff
is confined to `src/Calor.Tasks/CompileCalor.cs` and `src/Calor.Sdk/Sdk/Sdk.targets` and only threads
the existing `--permissive-effects` policy through MSBuild (`<CalorPermissiveEffects>`); compiler
semantics are v0.14.3's — nothing under `src/Calor.Compiler/` is touched.* `run-ppw-epoch.sh` refuses
any other arm-A commit and re-verifies the diff confinement against the tag before spend; the canary
against that build emits `warning Calor0410` (permissive) / `error Calor0410` (strict).

**What the waiver covers — and it is NOT the same on the two arms.** This distinction matters
because arm A is the whole contrast; do not copy one arm's list onto the other.

| | arm B (treatment, `v0.15.0` — also main today) | arm A (control, the `v0.14.3` build) |
|---|---|---|
| `Calor0410` (uses an undeclared effect) | demoted to a warning, per-file and cross-module | demoted to a warning |
| `Calor0411` (unknown external call) | suppressed | suppressed |
| `Calor0425` ("cannot be decided") | suppressed | **does not exist at that tag** |
| `Calor0424` (row does not fit) | **never waived** | **does not exist at that tag** |
| `Calor0420` / `0421` (override/interface broadens its inherited row) | **never waived** | **also demoted** to warnings (`EffectEnforcementPass.cs:517-519`, `_policy == Permissive ? Warning : Error`; main has `const … Error` at `:758`) |
| `Calor0418` (function-typed value with no row at a checked position) | retained only for "a value provably not a function type is invoked" | **demoted** (`:1457-1459`, `:2684-2686`) |

So arm A's waiver is strictly **broader** than arm B's, which is the intended direction — arm A is
"the pre-rows language as it was usable, warnings included" (§4.1's title) — but it means the
docs shipped with #1124 describe **main/v0.15 only** and must not be transcribed into A-1.12's
arm-A row. Verified against the `v0.14.3` sources at the line numbers above.

Two harness-relevant asymmetries between the MSBuild path the agent builds through and the CLI,
both inert for PP-W-rows and recorded here rather than rediscovered mid-epoch: the `CompileCalor`
task has no `StrictEffects` parameter (the CLI's `--strict-effects` has no MSBuild form), and the
task gates its cross-module pass on `EnforceEffects` while the CLI runs cross-module enforcement
unconditionally. Both arms build with `CalorEnforceEffects=true`, so neither difference is
exercised.

**Running a free `--null-agent` epoch first.** A null epoch applies each arm's *reference*
solution instead of calling an agent. **What it does and does not validate, stated plainly:** it
proves the plumbing — workspaces, shims, the held-out suite, metrics, and that every W1 artifact
is written and every guard fires — at zero API cost. It does **not** exercise the leg-B
measurement: every null run logs `tokensOut: 0` with `tokenUsage.source=missing`, and its
`transcript.jsonl` is a single synthetic line, so the corrected-token figure, the turn-attribution
input and the `stream-json` capture path are precisely what the paid epoch buys and are untested
by it. Treat a green null epoch as "the harness will not throw the run away", not as "the metric
works".

- The reference is resolved per arm: `reference/<fixture>/` on pre-0.16 pairs, and the declared
  `seeded.clean.<armId>` cell on the PP-W-rows pairs (they ship `starter-a`/`starter-b` and
  `seeded/`, no `reference/`). A cell that pair.json declares but that is missing is an error, not
  a cue to guess; so is any path that is absolute or climbs out of the pair. `run-pair.sh` exits 3
  naming every lookup it tried, and `result.json` records `reference` / `referenceSource`.
- The epoch id is rewritten to a **dot-prefixed** `.null-<id>` directory. Gate 12's
  turn-attribution instrument counts every *non-dot* entry under `epochs/` in its frozen
  denominator, so a plain null epoch reds two of its exact-equality tests — and that failure
  suggests regenerating, which would bake the null run into the instrument. A dot entry is skipped
  by construction, so the trap cannot spring; the directory is still scratch and can be deleted.

Before any run, each calor arm is canaried through its own template and product: the pre-rows arm
must produce `warning Calor0410`, the strict arm `error Calor0410`, and either refusal exits 3.
The canary also catches the case where the task assembly MSBuild loads does not match the arm's
`Sdk.targets` (`MSB4064` / `MSB4063` / `MSB4062`) — cause: a **stale, mis-built or missing
product**; `dotnet build-server shutdown` is the second thing to try, not the mechanism (MSBuild
workers reload the assembly from disk on every build — probed directly with pinned worker pids).
Without the canary, every workspace build in that arm fails and the runs are recorded as task
failures rather than as a broken arm. `run-ppw-epoch.sh` also does one `build-server shutdown`
before the first run, outside the measurement.

Each run records `armCanary: "permissive-ok" | "strict-ok" | "skipped"`.
`CALOR_P0_SKIP_ARM_CANARY=1` is honoured **only** for a `--null-agent` run writing into a `-null`
directory, so it cannot silently produce a paid archive that looks like one where every arm was
proven.

**What the canary structurally cannot catch, and what does.** Arm A's `Sdk.targets` passes
`PermissiveEffects` and arm B's does not, so arm B loading arm A's task assembly is a strict
*superset* of parameters: no `MSB4064`, no error, and arm B silently measured with the v0.14.3
compiler. The only witness is `compilerHash` (#1094), so after collection `run-ppw-epoch.sh`
asserts that each arm recorded exactly one distinct `compilerHash` and that the two differ,
exiting non-zero otherwise — the rule that otherwise lived only as prose in `pins.json.validity`
awaiting `ppw-analyze.py`.

`run-ppw-epoch.sh` drives the six `W-001 … W-006` pairs (exact-id directory match; the `W1-`/`W2-`/`W3-`/`W5A-` directories cannot collide), interleaved, arm A = `v0.14.3` under `arms["calor-pre-rows"]`, arm B = `v0.15.0` under `arms.calor`, with the same rails as `run-ppe1-epoch.sh` (`--confirm-paid-epoch`, distinct `Calor.Tasks` hashes, run-once epoch ids, null-agent ids suffixed `-null`). It fails before any spend listing every missing or malformed pair. Its `pins.json` `ppW` block carries the registered leg-B denominator `legBPairs` (default `W-001 W-002 W-003 W-004 W-006`; W-005 is leg A only) and `blindPairs` (`W-001 W-004 W-006`); `ppw-analyze.py` (W2) reads them from there, never from a script default.

`ppe1-margin-derivation.py` gained `--population {w5-parity-002,e1-rows-parity-001,pooled}`, `--sims`, `--boot`, `--seed`, `--grid {frozen,extended}` (adds 1.15/1.20) and `--half-width`; the defaults reproduce the committed `ppe1-margin-derivation.txt` byte for byte, and `ppw-margin-derivation.txt` is the PP-W-rows run (`--population e1-rows-parity-001 --sims 3000 --seed 4537 --grid extended`).

## Archive evaluation report

`python3 eval-report.py epochs/ws5-probe-001 >report.json 2>report.md`
reads one epoch. Standard output is one JSON document; standard error contains a
Markdown table for each arm/pair, or an error if the archive cannot be read.
The report does not invoke an agent, test code, or change the archive. It
compiles code only with `--habit-compiler <calor.dll>` or
`--unknown-effects-root` (below). With the first, item 9 counts a var
habit only if the native `var Type:name` repair compiles, so the reporter
recompiles each repaired file with that dll, in a temporary directory with an
empty `CALOR_HOME`. The dll's sha256 must equal the `compilerSha256` the
observer recorded with that check. Without the option, with an older archive or
another compiler, var is `not available`, never true. A missing dll exits 1.
Both the ordinary `pair/arm/run-N` layout and the interleaved `arms/<label>/...`
layout are supported. Group by configuration label, not by language. Report
invalid slots separately; they do not supply reference evidence or enter
numerators or denominators.

Inputs are `result.json`, `journal.jsonl`, `transcript.jsonl`, `agent-builds.jsonl`
and, where available, `initialization.json` and the observer's `build-logs/`.
`final-src/` is the declared-done source, **not** a reference solution or a
history of edits. Do not infer failed-test names, diagnostic severity, proposed
fixes or tool attempts from that final snapshot. An absent observation is **not
available**, not zero. A missing journal is different from a present empty one.
July `/2` journals can answer first-build questions but cannot supply `/3` fix
flags or non-Calor build diagnostics.

### Unknown-effect share (#1802)

`--unknown-effects-root <checkout>` adds `unknownEffects` per Calor arm and pair, and a
table on standard error. For each valid Calor run, `eval_unknown.py` copies `final-src/`
into a scratch project rendered from `templates/calor-arm/CalorArm.csproj.template`
against that checkout, and builds it once with `-p:CalorUnknownEffectReport`. The
checkout's Release `Calor.Tasks` must be built. The recorder (#1984) forces effect
checking on with the strict unknown-call policy; the build's exit status is ignored. The
quantities are those of the corpus report: callables declaring `! unknown` over checked
callables, call sites charged `unknown` over contract-lookup sites, effects-assumed
(`Calor0419`) callables and the top unknown callees. A run with no `final-src/`, no
`.calr`, or a file the compiler stopped before the effect pass is listed as not
measurable with its reason, never as zero. `final-src/` carries no agent-written
`.calor-effects.json`, so calls such a file covered are charged `unknown`. The table for
the #1605 Stage 1 epoch is `epochs/eval-030-stage1-c6/unknown-effects.md`.

### First-build pass rate

The numerator is valid runs whose **first journal record with `edited: true`**
has agent-visible `exit == 0`, whatever the invocation (`build`, `test`, `run`,
or a journaled `check`). The denominator is all valid runs, including runs
with a journal but no edited invocation. **First-try green** is a separate
rate: `iterationsToGreen == 1` means the hidden suite passed after the first
edit. An agent-visible build can pass while a hidden test still fails.

### Evaluation columns

| Column | Counting rule |
|---|---|
| Failed iterations | Count only edited invocations with `heldout_fail > 0`. Count each distinct **error** class in the compiler and silent-build arrays once per iteration. A successful build followed by a hidden failure, with no error diagnostic, is `logic`. A hash-keyed rebuild log describes only the first observation of that source. On a revisit, at least one passing hidden test independently establishes that the silent build succeeded; otherwise its success is unknown. An unobserved, invalid or truncated diagnostic stream is not evidence that the defect is logic. |
| Failure classes | `diagnostic-classes.json` maps exact codes to unknown or removed syntax, type error, null, missing case, resource leak, effect, contract, logic or unclassified. List observed unmapped codes even if capture was incomplete; `diagnosticCodesComplete` distinguishes that list from a complete inventory. |
| Removed-form attempts | Count each Write or Edit to `.calr` whose **new** text contains `§` or an `Option`/`Result` construction (`<`, `(` or `.`). Count attempts even if blocked or not followed by a build. Old text removed by an Edit does not count. |
| Escaped defects | Use the names in `heldoutFinal.failedTests` from the final hidden-test log. An optional `test-classes/<pair>.json` in the archive maps a name to its class. No map: `logic`; name absent from a supplied map: `unclassified`. A non-building final state or incomplete list has no complete named count. |
| Static opportunities | Review each language's reference separately. Count each nullable-typed value declaration, each match/switch on a non-bool value, and each local owning an `IDisposable` or `using` resource. Count a `using` binding once, not again as a disposable local. A namespace import, boolean test and ternary `?` do not qualify. Use the evaluated language's count once per **pair**; never double it for the other language or multiply it by repetitions. |
| Class outcomes | Among valid agent runs on pairs with an opportunity, a run is an event if it has at least one failed iteration **or** named escape of the class. Count the run once. Read the opportunity/run minimums and event cutoffs from registration item 8: insufficient ⇒ `not measurable`; otherwise `above threshold`, `below threshold` or `held` per the cutoffs. Missing evidence cannot manufacture a below-threshold result. |
| C# habits | The denominator is valid runs on pairs whose Calor reference uses the form; report eligible pairs as well. A run counts once if an accepted `.calr` edit wrote the registered spelling and its following failed iteration has a registered error code. Report event-bearing runs **and pairs**. Apply item 9's minimums and threshold, not the general diagnostic class table. Unmatched transcript/journal invocations cannot establish attribution. |
| Generated-code dead ends | For Calor runs, count a Write/Edit attempt on `.g.cs`, blocked **or not** (broader than the original [gate definition](../../docs/plans/agent-native-gates.md)). Separately count consecutive compiles with identical error sets (code + message without source paths/coordinates), a repeated `.g.cs` error, and no intervening `.calr` edit. For a runtime exception, the next action must also name the generated stack frame. Report both component rates and the union; do not sum overlapping runs. |
| Calor0006 and repeat rates | Count edited iterations containing `Calor0006` per run. Per arm/code, among runs that hit it, report the share hitting it in at least two iterations and mean hit iterations. Duplicate sites in the same iteration count once for this measure, not for fix coverage. |
| Turns before first build | Distinct top-level assistant message IDs strictly before the first build, test or Calor invocation. Exclude its own message and subagent messages. No transcript or first invocation: not available. |
| Fix coverage | Among observed Calor diagnostic **entries** on edited invocations, report the share with a fix and with a safe fix. Include warnings and info. Build diagnostics do not carry fix flags. A fix with null `isSafeToApply` (v0.29 has no flag) counts toward the fix share and a separate `safetyUnknown` share, never as unsafe; when any entry's safety is unknown the safe share is `not available`. Other flag values reject the archive. This is descriptive, not a target. |
| Blocked test writes | Count Write calls on `.cs` in test directories or with Test(s)/Spec(s) filename suffixes. An initialized arm needs a matching failed tool result with the product's `BLOCKED: Cannot create C# file` refusal. On other arms the blocked count is `not observable`; report attempted writes, not confirmed file creations. |

`referenceInventory` reports both reference solutions for each of the 25 translated
pairs, separately from any epoch reading. `eval-reference-audit.json` identifies
the reviewed source sets: all three structural counts are zero for these bytes.
Do not silently reuse a review after a reference changes. An archived
`reference-audit.json` with `references/<pair>/<language>/` can supply another
set. `reviewedClasses` names exactly the classes reviewed; an empty site list
for one of those classes means zero. `sites.<language>.<class>` lists
`filename:line` sites; `digest` hashes the compact sorted JSON map of
relative source filename to SHA-256. Archived references include both ordinary
`.calr`/`.cs` files and `.calr.txt`/`.cs.txt` fixtures. The report strips the
fixture suffix and rejects two files with the same resulting relative path.
New `--syntax 0.30` runs pin the selected
C# reference as well as the Calor reference. This does not change the starter
or expose the solution to the agent. Older archives without either a per-run
pin or an archived reference audit keep `not available` for that arm/pair;
a matching pair name is not evidence that the source was the same.

No evaluation thresholds are supplied by the report. With no `--thresholds FILE`,
an unsigned proposal, or a no-run decision, the outcome is **threshold not
registered**. An in-force registration supplies the exact `armLabel` for items
8 and 9 and each form's `referencePattern`, `editPattern` and `codes` in
`items.9.rubric`. Labels and thresholds are never inferred from results.
Matching an edit pattern and an error code in the same iteration does not prove
that the diagnostic refers to the changed source, so item 9 uses
`eval_habit.py`. The reporter refuses an `items.9.attributionContract` that
lacks its structural requirements, and reads item 9 only when the contract,
review, controls and activation flags all pass; otherwise each form is `NA`.
An inactive registration still yields no threshold readings. Omit `--thresholds` to report descriptive metrics alone.
`tests/fixtures/eval-report/thresholds.fixture.json` is calibration data: it
works only against an epoch explicitly marked `synthetic`. Null agents are
reference solutions, not observations of agent behavior.

## Status / what remains before the baseline

- [x] Category registry pre-registered (`categories.json`)
- [x] Pair schema + calor-arm execution template
- [x] Seed pair W3-001 (demonstrates the format; NOT yet difficulty-validated)
- [ ] Gates doc feasibility calculation (dry run ≥3 runs/arm on ≥5 pairs) → freeze N and thresholds
- [ ] Author remaining pairs to the §5 proportions (W1–W3 ≥4 each, N1 ≥8, C1–C3 ≥2 each)
- [ ] Two-arm runner extension of `run-agent-tests.sh`
- [ ] Difficulty-equivalence pass (gates doc §3) → re-author/drop out-of-band pairs
- [ ] **Freeze** (suite + gates doc together) → record baseline epoch → publish including the losses
