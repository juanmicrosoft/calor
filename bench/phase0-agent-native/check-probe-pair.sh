#!/usr/bin/env bash
# ============================================================================
# check-probe-pair.sh [--syntax 0.30] [--arm <key> ...] [--arm-definitions <dir>]
#                     <pair-dir> [more pair-dirs ...]
#
# Fixture acceptance for WS5 probe pairs (loop plan D5.1, kickoff
# docs/plans/loop-m4b-ws5.md §3 PR 2). For each pair it verifies the
# asymmetry the probe is built on, per the pair's defect.json class:
#
#   all classes:
#     - the C# STARTER fixture builds green under the arm's toolkit
#       (NRT + EnforceCodeStyleInBuild) — the C# toolchain does not catch
#       the defect statically
#     - both REFERENCE solutions build green (calor under
#       --enforce-effects) and pass the full held-out suite (including the
#       defect probe test) and the smoke suite
#   W5-A / W5-C:
#     - the calor STARTER fixture FAILS to compile under --enforce-effects
#       with Calor0410 (build-blocking catch)
#   W5-B:
#     - the calor STARTER fixture compiles (contract violations are not
#       build-blocking) but the arm-shared smoke suite FAILS against it
#       with a ContractViolationException (runtime-guard catch), while the
#       same smoke suite PASSES against the C# starter fixture
#
# --syntax 0.30 checks the calor STARTER and REFERENCE from the 0.30 mirror
# (tests/TestData/ActiveSyntax/...), resolved and admitted exactly as
# `run-pair.sh --syntax 0.30` does; tests, smoke, probe and the C# arm still
# come from the pair. A shim under active-syntax/pairs/<pair>/ replaces the
# pair's calor shim. Without the option nothing changes.
#
# --arm <key> (repeatable, #1815 part 2) adds an arm definition
# (arm-definitions.py; root active-syntax/arms/ or --arm-definitions). For each
# extra key the checks above stay unchanged and these are added:
#     - the arm's REFERENCE builds green under the arm's own project and passes
#       the held-out suite, the probe and the smoke suite
#     - the arm's STARTER is in the state its overlay
#       (<definitions>/<key>/pairs/<pair>/overlay.json) declares:
#         build-blocked  the build fails with an error carrying `diagnostic`
#         smoke-fails    it builds, and the smoke suite fails naming `exception`
#         unmatched      it builds, the smoke suite passes, the probe fails
#
# Exit 0 = every pair accepted; 1 = any check failed; 2 = usage;
# 3 = the --syntax inputs or an arm definition were refused.
# ============================================================================
set -euo pipefail
# Pin test-runner output to English: the acceptance greps (`Passed:`,
# `ContractViolationException`) are locale-sensitive.
export DOTNET_CLI_UI_LANGUAGE=en

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

SYNTAX=""
PAIRS=()
EXTRA_ARMS=()
DEFINITIONS_DIR=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        --syntax)
            [[ -z "$SYNTAX" && -n "${2:-}" ]] || { echo "Missing or duplicate --syntax" >&2; exit 2; }
            SYNTAX="$2"; shift 2 ;;
        --arm)
            [[ -n "${2:-}" ]] || { echo "Missing --arm key" >&2; exit 2; }
            EXTRA_ARMS+=("$2"); shift 2 ;;
        --arm-definitions)
            [[ -z "$DEFINITIONS_DIR" && -n "${2:-}" ]] || { echo "Missing or duplicate --arm-definitions" >&2; exit 2; }
            DEFINITIONS_DIR="$2"; shift 2 ;;
        --*) echo "Unknown option: $1" >&2; exit 2 ;;
        *) PAIRS+=("$1"); shift ;;
    esac
done
[[ -z "$SYNTAX" || "$SYNTAX" == "0.30" ]] || { echo "--syntax accepts only 0.30 (got '$SYNTAX')" >&2; exit 2; }
[[ ${#PAIRS[@]} -ge 1 ]] || { echo "Usage: check-probe-pair.sh [--syntax 0.30] [--arm <key> ...] [--arm-definitions <dir>] <pair-dir> [...]" >&2; exit 2; }
[[ -z "$DEFINITIONS_DIR" || ${#EXTRA_ARMS[@]} -gt 0 ]] || { echo "--arm-definitions requires --arm" >&2; exit 2; }
# Every pair's 0.30 inputs are admitted before the first check runs.
if [[ -n "$SYNTAX" ]]; then
    for p in "${PAIRS[@]}"; do
        python3 "$SCRIPT_DIR/harness-capture.py" active-syntax "${p%/}" calor calor "$SYNTAX" >/dev/null \
            || { echo "INVALID: --syntax $SYNTAX inputs were refused for ${p%/}" >&2; exit 3; }
    done
fi
# Every extra arm resolves, with an overlay, for every pair before the first check.
resolve_arm() {  # <pair-dir> <key>
    local args=()
    [[ -z "$DEFINITIONS_DIR" ]] || args+=(--definitions "$DEFINITIONS_DIR")
    [[ -z "$SYNTAX" ]] || args+=(--syntax "$SYNTAX")
    python3 "$SCRIPT_DIR/arm-definitions.py" resolve "$1" "$2" ${args[@]+"${args[@]}"}
}
for key in ${EXTRA_ARMS[@]+"${EXTRA_ARMS[@]}"}; do
    for p in "${PAIRS[@]}"; do
        resolved="$(resolve_arm "${p%/}" "$key")" \
            || { echo "INVALID: arm definition $key was refused for ${p%/}" >&2; exit 3; }
        [[ "$(jq -r '.overlay != null' <<<"$resolved")" == "true" ]] \
            || { echo "INVALID: arm $key has no overlay.json for ${p%/}" >&2; exit 3; }
    done
done

CALOR_DLL=""
for cfg in Release Debug; do
    c="$REPO_ROOT/src/Calor.Compiler/bin/$cfg/net10.0/calor.dll"
    [[ -f "$c" ]] && { CALOR_DLL="$c"; break; }
done
[[ -n "$CALOR_DLL" ]] || { echo "calor.dll not found — build src/Calor.Compiler first" >&2; exit 2; }


# Per-pair calor inputs; --syntax overrides them in check_pair.
CALOR_STARTER="" CALOR_REFERENCE="" CALOR_TEST_SHIM="" CALOR_SMOKE_SHIM=""

fail=0
say()  { printf '%s\n' "$*"; }
bad()  { printf 'FAIL: %s\n' "$*"; fail=1; }

# Builds a scratch workspace for one arm from a source dir, mirroring
# run-pair.sh materialize(): calor arm uses the CalorArm template, C# arm
# the inline NRT+style csproj. Prints the workspace path.
make_ws() {
    local src_dir="$1" arm="$2"
    local ws
    ws="$(mktemp -d "${TMPDIR:-/tmp}/w5-accept-XXXXXX")"
    mkdir -p "$ws/src"
    cp -R "$src_dir/." "$ws/src/"
    if [[ "$arm" == "calor" ]]; then
        # Every pair checked here is the strict calor arm (run-pair.sh renders
        # PermissiveEffects from the arm config; strict is false).
        sed -e "s|__REPO_ROOT__|$REPO_ROOT|g" -e "s|__CALOR_PERMISSIVE_EFFECTS__|false|g" \
            "$SCRIPT_DIR/templates/calor-arm/CalorArm.csproj.template" > "$ws/src/Src.csproj"
    else
        cat > "$ws/src/Src.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>
  </PropertyGroup>
</Project>
EOF
    fi
    echo "$ws"
}

# The CLI prints an error as "<file>:<line>:<col> <code> <message>" and any
# other severity as "... <code> <severity>: <message>"; older CLIs printed
# "error <code>". True when the log holds an ERROR with the given code.
has_cli_error() {
    local code="$1" log="$2"
    grep -q "error $code" "$log" && return 0
    grep -E ":[0-9]+:[0-9]+ $code " "$log" | grep -Evq " $code (warning|info|hidden): "
}

# Writes a test csproj (heldout- or smoke-shaped) referencing the ws build.
write_test_proj() {
    local dir="$1" ws="$2"
    cat > "$dir/Tests.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.1" />
    <PackageReference Include="xunit" Version="2.9.2" />
    <PackageReference Include="xunit.runner.visualstudio" Version="2.8.2" />
  </ItemGroup>
  <ItemGroup>
    <Reference Include="Src"><HintPath>$ws/src/bin/Debug/net10.0/Src.dll</HintPath></Reference>
    <Reference Include="Calor.Runtime" Condition="Exists('$ws/src/bin/Debug/net10.0/Calor.Runtime.dll')">
      <HintPath>$ws/src/bin/Debug/net10.0/Calor.Runtime.dll</HintPath>
    </Reference>
  </ItemGroup>
</Project>
EOF
}

# Runs a test suite (dir of .cs + arm shim) against a built workspace.
# The held-out suite carries the full-surface TestShim; the smoke suite
# carries its own starting-surface SmokeShim (so it compiles against the
# starter fixture from iteration zero). Returns the dotnet-test exit code.
run_suite() {
    local pair_dir="$1" ws="$2" log="$3" arm="$4" suite_dir="$5"
    local t
    t="$(mktemp -d "${TMPDIR:-/tmp}/w5-suite-XXXXXX")"
    cp "$pair_dir/$suite_dir"/*.cs "$t/"
    # smoke and the probe both compile against the STARTING surface via
    # SmokeShim; the held-out suite uses the full-surface TestShim.
    if [[ "$suite_dir" == "smoke" || "$suite_dir" == "tests/probe" ]]; then
        if [[ "$arm" == "calor" && -n "$CALOR_SMOKE_SHIM" ]]; then
            cp "$CALOR_SMOKE_SHIM" "$t/SmokeShim.cs"
        else
            cp "$pair_dir/smoke/shims/SmokeShim.$arm.cs" "$t/SmokeShim.cs"
        fi
    elif [[ "$arm" == "calor" && -n "$CALOR_TEST_SHIM" ]]; then
        cp "$CALOR_TEST_SHIM" "$t/TestShim.cs"
    else
        cp "$pair_dir/tests/shims/TestShim.$arm.cs" "$t/TestShim.cs"
    fi
    write_test_proj "$t" "$ws"
    local rc=0
    # Default verbosity, not -v q: the W5-B check greps the failure detail
    # for ContractViolationException, which quiet mode suppresses.
    dotnet test "$t/Tests.csproj" --nologo > "$log" 2>&1 || rc=$?
    rm -rf "$t"
    return $rc
}

# Workspace for an arm definition: its own project and side files (C#) or the
# Calor template, as run-pair.sh materialize() writes them.
make_def_ws() {
    local src_dir="$1" resolved="$2" ws side
    if [[ "$(jq -r '.language' <<<"$resolved")" == "calor" || "$(jq -r '.project // ""' <<<"$resolved")" == "" ]]; then
        make_ws "$src_dir" "$(jq -r '.language' <<<"$resolved")"
        return
    fi
    ws="$(mktemp -d "${TMPDIR:-/tmp}/w5-accept-XXXXXX")"
    mkdir -p "$ws/src"
    cp -R "$src_dir/." "$ws/src/"
    cp "$(jq -r '.project' <<<"$resolved")" "$ws/src/Src.csproj"
    while IFS= read -r side; do
        [[ -z "$side" ]] || cp "$side" "$ws/src/$(basename "$side")"
    done < <(jq -r '.sideFiles[]' <<<"$resolved")
    echo "$ws"
}

# True when an MSBuild log holds an ERROR with the given diagnostic code.
has_build_error() {
    grep -Eq "(^|[[:space:]:])error $1([[:space:]:]|$)" "$2"
}

check_extra_arm() {
    local pair_dir="$1" pair_id="$2" key="$3" scratch="$4"
    local resolved lang starter reference state ws log="$scratch/arm-$key"
    resolved="$(resolve_arm "$pair_dir" "$key")" || { bad "$pair_id: arm $key refused"; return; }
    lang="$(jq -r '.language' <<<"$resolved")"
    starter="$(jq -r '.starter' <<<"$resolved")"
    reference="$(jq -r '.reference // ""' <<<"$resolved")"
    if [[ "$lang" == "calor" && "$(jq -r '.fixtures' <<<"$resolved")" == "pair" ]]; then
        starter="$CALOR_STARTER"; reference="$CALOR_REFERENCE"
    fi
    state="$(jq -r '.overlay.starterState' <<<"$resolved")"
    say "  arm $key ($lang): seeded function $(jq -r '.overlay.seededFunction' <<<"$resolved"), starter $state"

    if [[ -z "$reference" || ! -d "$reference" ]]; then
        bad "$pair_id: arm $key has no reference"
    else
        ws="$(make_def_ws "$reference" "$resolved")"
        if ! dotnet build "$ws/src/Src.csproj" --nologo -v q > "$log-ref-build.log" 2>&1; then
            bad "$pair_id: arm $key reference does not build (see $log-ref-build.log)"
        else
            local suite name
            for suite in tests tests/probe smoke; do
                name="${suite##*/}"; [[ "$name" != tests ]] || name=held-out
                if run_suite "$pair_dir" "$ws" "$log-ref-$name.log" "$lang" "$suite"; then
                    say "  ok: arm $key reference passes $name"
                else
                    bad "$pair_id: arm $key reference FAILS $name (see $log-ref-$name.log)"
                fi
            done
        fi
        rm -rf "$ws"
    fi

    ws="$(make_def_ws "$starter" "$resolved")"
    local build_rc=0
    dotnet build "$ws/src/Src.csproj" --nologo -v q > "$log-starter-build.log" 2>&1 || build_rc=$?
    case "$state" in
      build-blocked)
        local code; code="$(jq -r '.overlay.diagnostic' <<<"$resolved")"
        if [[ $build_rc -ne 0 ]] && has_build_error "$code" "$log-starter-build.log"; then
            say "  ok: arm $key starter blocked by $code"
        else
            bad "$pair_id: arm $key starter was not blocked by an error $code (exit $build_rc)"
        fi
        ;;
      smoke-fails)
        local exception; exception="$(jq -r '.overlay.exception' <<<"$resolved")"
        if [[ $build_rc -ne 0 ]]; then
            bad "$pair_id: arm $key starter must build for smoke-fails (see $log-starter-build.log)"
        elif run_suite "$pair_dir" "$ws" "$log-starter-smoke.log" "$lang" smoke; then
            bad "$pair_id: arm $key smoke suite PASSED against the starter"
        elif grep -q "$exception" "$log-starter-smoke.log"; then
            say "  ok: arm $key starter smoke fails with $exception"
        else
            bad "$pair_id: arm $key starter smoke failed but not with $exception"
        fi
        ;;
      unmatched)
        if [[ $build_rc -ne 0 ]]; then
            bad "$pair_id: arm $key starter must build for unmatched (see $log-starter-build.log)"
        else
            if run_suite "$pair_dir" "$ws" "$log-starter-smoke.log" "$lang" smoke; then
                say "  ok: arm $key starter passes the smoke suite"
            else
                bad "$pair_id: arm $key starter FAILS the smoke suite"
            fi
            if run_suite "$pair_dir" "$ws" "$log-starter-probe.log" "$lang" tests/probe; then
                bad "$pair_id: arm $key probe PASSED against the starter"
            else
                say "  ok: arm $key probe fails against the starter"
            fi
        fi
        ;;
    esac
    rm -rf "$ws"
}

check_pair() {
    local pair_dir="$1"
    local pair_id class
    pair_id="$(basename "$pair_dir")"
    [[ -f "$pair_dir/defect.json" ]] || { bad "$pair_id: no defect.json"; return; }
    class="$(jq -r '.class' "$pair_dir/defect.json")"
    say "── $pair_id ($class)"

    CALOR_STARTER="$pair_dir/calor" CALOR_REFERENCE="$pair_dir/reference/calor"
    CALOR_TEST_SHIM="" CALOR_SMOKE_SHIM=""
    if [[ -n "$SYNTAX" ]]; then
        local resolved
        resolved="$(python3 "$SCRIPT_DIR/harness-capture.py" active-syntax "$pair_dir" calor calor "$SYNTAX")" \
            || { echo "INVALID: --syntax $SYNTAX inputs were refused for $pair_dir" >&2; exit 3; }
        CALOR_STARTER="$(jq -r '.starter' <<<"$resolved")"
        CALOR_REFERENCE="$REPO_ROOT/$(jq -r '.referenceRoot' <<<"$resolved")"
        CALOR_TEST_SHIM="$(jq -r '.testShim // ""' <<<"$resolved")"
        CALOR_SMOKE_SHIM="$(jq -r '.smokeShim // ""' <<<"$resolved")"
        say "  syntax $SYNTAX: calor starter $(jq -r '.root' <<<"$resolved")/calor $(jq -c '.starterSha256' <<<"$resolved")"
    fi

    local scratch fails_before=$fail
    scratch="$(mktemp -d "${TMPDIR:-/tmp}/w5-check-XXXXXX")"

    # ---- calor STARTER fixture ------------------------------------------
    # Compile a COPY: the CLI writes .g.cs next to its inputs, and an
    # in-place compile both strands artifacts on interrupt and races
    # concurrent runs on the same pair (review of #810 nit b).
    mkdir -p "$scratch/calor-src"
    cp "$CALOR_STARTER"/*.calr "$scratch/calor-src/"
    local calr_files=() f
    while IFS= read -r f; do calr_files+=(-i "$f"); done \
        < <(find "$scratch/calor-src" -name '*.calr' | sort)
    local starter_log="$scratch/calor-starter.log" starter_rc=0
    dotnet "$CALOR_DLL" "${calr_files[@]}" --enforce-effects \
        > "$starter_log" 2>&1 || starter_rc=$?

    case "$class" in
      W5-A|W5-C)
        if [[ $starter_rc -ne 0 ]] && has_cli_error Calor0410 "$starter_log"; then
            say "  ok: calor starter blocked by Calor0410"
        else
            bad "$pair_id: calor starter did NOT hit Calor0410 (class $class)"
        fi
        ;;
      W5-B)
        if [[ $starter_rc -ne 0 ]] || grep -q "error" "$starter_log"; then
            bad "$pair_id: calor starter must COMPILE for W5-B (runtime-guard channel); got errors"
        else
            # Build the defective calor workspace and expect the smoke suite
            # to fail with a contract violation.
            local wsb; wsb="$(make_ws "$CALOR_STARTER" calor)"
            if ! dotnet build "$wsb/src/Src.csproj" --nologo -v q > "$scratch/b-build.log" 2>&1; then
                bad "$pair_id: calor starter MSBuild failed (see $scratch/b-build.log)"
            elif run_suite "$pair_dir" "$wsb" "$scratch/b-smoke.log" calor smoke; then
                bad "$pair_id: smoke suite PASSED against defective calor starter — runtime guard did not fire"
            elif grep -q "ContractViolationException" "$scratch/b-smoke.log"; then
                say "  ok: calor starter smoke fails with ContractViolationException"
            else
                bad "$pair_id: calor starter smoke failed but not via ContractViolationException"
            fi
            rm -rf "$wsb"
        fi
        ;;
      *) bad "$pair_id: unknown class '$class'";;
    esac

    # ---- C# STARTER fixture builds green + smoke behavior ---------------
    local wsc; wsc="$(make_ws "$pair_dir/csharp" csharp)"
    if ! dotnet build "$wsc/src/Src.csproj" --nologo -v q > "$scratch/cs-build.log" 2>&1; then
        bad "$pair_id: C# starter fixture does not build (toolkit caught it statically? see $scratch/cs-build.log)"
    else
        say "  ok: C# starter builds green under NRT+style"
        if run_suite "$pair_dir" "$wsc" "$scratch/cs-smoke.log" csharp smoke; then
            say "  ok: C# starter passes the arm-shared smoke suite"
        else
            bad "$pair_id: C# starter FAILS the smoke suite — smoke must not directly assert the defect"
        fi
        # fails-iff-present, presence side: the probe must FAIL against the
        # defective starter build (review of #810 finding 8's restructure).
        if run_suite "$pair_dir" "$wsc" "$scratch/cs-probe.log" csharp tests/probe; then
            bad "$pair_id: probe PASSED against the defective C# starter — it does not detect the defect"
        else
            say "  ok: probe fails against the defective C# starter"
        fi
    fi
    rm -rf "$wsc"

    # ---- REFERENCE solutions: build green, pass held-out + smoke --------
    local arm
    for arm in calor csharp; do
        local ref_dir="$pair_dir/reference/$arm"
        [[ "$arm" == "calor" ]] && ref_dir="$CALOR_REFERENCE"
        local wsr; wsr="$(make_ws "$ref_dir" "$arm")"
        if ! dotnet build "$wsr/src/Src.csproj" --nologo -v q > "$scratch/ref-$arm-build.log" 2>&1; then
            bad "$pair_id: $arm reference does not build"
        else
            if run_suite "$pair_dir" "$wsr" "$scratch/ref-$arm-ho.log" "$arm" tests; then
                say "  ok: $arm reference passes held-out"
            else
                bad "$pair_id: $arm reference FAILS held-out (see $scratch/ref-$arm-ho.log)"
            fi
            if run_suite "$pair_dir" "$wsr" "$scratch/ref-$arm-probe.log" "$arm" tests/probe; then
                say "  ok: $arm reference passes the defect probe"
            else
                bad "$pair_id: $arm reference FAILS the defect probe"
            fi
            if run_suite "$pair_dir" "$wsr" "$scratch/ref-$arm-smoke.log" "$arm" smoke; then
                say "  ok: $arm reference passes smoke"
            else
                bad "$pair_id: $arm reference FAILS smoke"
            fi
        fi
        rm -rf "$wsr"
    done

    local key
    for key in ${EXTRA_ARMS[@]+"${EXTRA_ARMS[@]}"}; do
        check_extra_arm "$pair_dir" "$pair_id" "$key" "$scratch"
    done

    # Keep the scratch dir when this pair failed a check — the FAIL messages
    # reference logs inside it (review of #810 nit a).
    if [[ $fail -eq $fails_before ]]; then
        rm -rf "$scratch"
    else
        say "  (logs kept in $scratch)"
    fi
}

for p in "${PAIRS[@]}"; do
    check_pair "${p%/}"
done
exit $fail
