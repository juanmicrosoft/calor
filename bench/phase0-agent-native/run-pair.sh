#!/usr/bin/env bash
# ============================================================================
# Phase 0 two-arm pair runner (agent-native benchmark)
# ============================================================================
#
# Runs ONE pair in ONE arm, N times, per the gates doc
# (docs/plans/agent-native-gates.md). Produces per-run JSON results and a
# journal of harness-observed iterations with silent held-out test outcomes.
#
# Usage:
#   ./run-pair.sh --pair pairs/W3-001-audit-log --arm calor            # 1 run
#   ./run-pair.sh --pair <dir> --arm csharp --runs 3                   # N runs
#   ./run-pair.sh --pair <dir> --arm calor --null-agent                # plumbing
#         validation: applies the reference solution instead of invoking the
#         agent — zero API spend, exercises workspaces/shims/tests/metrics
#   ./run-pair.sh ... --out epochs/dry-run-001                         # results dir
#   ./run-pair.sh ... --arm-canary <file> --arm-canary-sha256 <sha256>
#         explicit unregistered input; requires a new --out, never a frozen slot
#
# Iteration definition (gates doc §2): one harness-observed build-or-test
# invocation following >=1 workspace edit. Observed via a `dotnet` PATH shim
# that journals invocations, hashes the src tree to detect edits, and silently
# runs the held-out suite after each build/test.
#
# Per-turn capture (roadmap v0.16 §3.1 W1; §2.1 S1 mechanics): the agent runs
# under `claude --print --verbose --output-format stream-json
# --forward-subagent-text`, streamed as
#     tee transcript.jsonl | jq -c 'select(.type=="result")' > agent.json
# so agent.json keeps exactly the result envelope it always held (token-usage.py
# and detect_invalid_run keep their input) and transcript.jsonl archives every
# event. A run without transcript.jsonl is INVALID (gate 8). result.json gains
# `turns.assistantMessages` (distinct assistant message.id — harness-capture.py),
# `agent-builds.jsonl` (the agent's own dotnet build/test + calor calls with
# their output) and `compilerHash` from the workspace's obj/calor/
# .calor-build-state.json (#1094), archived as calor-build-state.json.
#
# ============================================================================

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd -P)"
# W1: the ONE reader of transcript.jsonl / .calor-build-state.json / the arm
# config pin (shared with run-bundle.sh and the python tests).
HARNESS_CAPTURE="$SCRIPT_DIR/harness-capture.py"
SOURCE_ASSEMBLY="$SCRIPT_DIR/ppw-source-assembly.py"
ARM_ISOLATION="$SCRIPT_DIR/arm-isolation.py"
ARM_DEFINITIONS="$SCRIPT_DIR/arm-definitions.py"
AGENT_DRIVERS="$SCRIPT_DIR/agent-drivers.py"

# ---------------------------------------------------------------------------
# Invalid-run detection (gates doc §0.2): historical callers may retry invalid
# runs. Registered PP-W slots never retry. Only trusted, explicitly classified
# terminal attrition can advance the registered ledger; API, policy, source
# integrity, timeout, and unknown-liability failures still halt. A nonzero
# client exit is not by itself a new statistical exclusion or stopping rule.
#
# Prints the detection reason and returns 0 if the run is INVALID; returns 1
# if the run looks valid. Args: <ws_out> [agent_exit_code].
# ---------------------------------------------------------------------------
MAX_INVALID_RETRIES=2
INVALID_MARKERS=("hit your session limit" "rate limit" "overloaded" "api error")

detect_invalid_run() {
    local ws_out="$1" agent_rc="${2:-0}"
    local aj="$ws_out/agent.json"

    if [[ ! -s "$aj" ]]; then
        echo "agent.json missing or empty"
        return 0
    fi
    if ! jq -e . "$aj" >/dev/null 2>&1; then
        echo "agent.json is not valid JSON"
        return 0
    fi
    # Rate-limit / API-error markers, case-insensitive, checked in both the
    # parsed .result field and the raw file content
    local content marker
    content="$( { jq -r '.result // empty' "$aj" 2>/dev/null; cat "$aj"; } | tr '[:upper:]' '[:lower:]')"
    for marker in "${INVALID_MARKERS[@]}"; do
        if [[ "$content" == *"$marker"* ]]; then
            echo "agent output matches error marker: \"$marker\""
            return 0
        fi
    done
    # Crashed agent that produced no observed work
    if [[ "$agent_rc" -ne 0 && ! -s "$ws_out/journal.jsonl" ]]; then
        echo "agent exit code $agent_rc with empty journal.jsonl"
        return 0
    fi
    # #1651: a client without a write hook is checked after the run.
    if [[ -s "$ws_out/write-block.txt" ]]; then
        cat "$ws_out/write-block.txt"
        return 0
    fi
    # W1 pin (roadmap v0.16 §3.1 W1, gate 8): a run without its per-turn
    # transcript is invalid — the turn-attribution instrument (gate 12) has no
    # input, and "why more turns" would again be unanswerable from the archive.
    # Checked AFTER the marker scan so a rate-limited run still reports the
    # marker as its reason.
    if [[ ! -s "$ws_out/transcript.jsonl" ]]; then
        echo "transcript.jsonl missing or empty (W1: a run without a per-turn transcript is invalid)"
        return 0
    fi
    return 1
}

# Annex A-1.3 instrumentation item 4 (#826 review M2): archive the
# declared-done source verbatim to $ws_out/final-src/ — M-G4's weakening
# check diffs this against the frozen seeded declaration. Recursive (agents
# may nest files) and fail-loud: an incomplete archive invalidates the run,
# because M-G4 without its input would misread as weakened-by-rule.
# Convention matches detect_invalid_run: return 0 + print reason = invalid.
# Source files of the arm type (#1827): its sourceGlobs, plus the Calor fragment
# glob on calor-product arms, minus its excludeDirs. Used for the edit hash and the
# declared-done archive; SOURCE_FIND_PREDICATE is the same predicate, shell-quoted,
# for the generated shim.
source_predicate() {
    SOURCE_PREDICATE=( '(' )
    local glob first=1
    local globs=( "${ARM_SOURCE_GLOBS[@]}" )
    [[ "${ARM_CALOR:-0}" != "1" ]] || globs+=( "${SOURCE_FRAGMENT_GLOB:-*.calr}" )
    for glob in "${globs[@]}"; do
        [[ $first -eq 1 ]] || SOURCE_PREDICATE+=( -o )
        SOURCE_PREDICATE+=( -name "$glob" ); first=0
    done
    SOURCE_PREDICATE+=( ')' )
    for glob in ${ARM_EXCLUDE_DIRS[@]+"${ARM_EXCLUDE_DIRS[@]}"}; do
        SOURCE_PREDICATE+=( -not -path "*/$glob/*" )
    done
    SOURCE_FIND_PREDICATE="$(printf '%q ' "${SOURCE_PREDICATE[@]}")"
}
find_sources() {  # <dir> [find actions...]
    local dir="$1"; shift
    source_predicate
    find "$dir" -type f "${SOURCE_PREDICATE[@]}" "$@"
}

archive_final_src() {
    local ws="$1" ws_out="$2"
    rm -rf "$ws_out/final-src"
    mkdir -p "$ws_out/final-src"
    ( cd "$ws/src" && find_sources . -print0 \
      | while IFS= read -r -d '' f; do
            mkdir -p "$ws_out/final-src/$(dirname "$f")"
            cp "$f" "$ws_out/final-src/$f"
        done )
    local src_count arch_count
    src_count=$(find_sources "$ws/src" | wc -l | tr -d ' ')
    arch_count=$(find "$ws_out/final-src" -type f | wc -l | tr -d ' ')
    if [[ "$arch_count" != "$src_count" ]]; then
        echo "declared-done archival incomplete ($arch_count/$src_count files)"
        return 0
    fi
    return 1
}

# #1094 (W1): archive the compiler's own attestation of which product built
# the agent's code — obj/calor/.calor-build-state.json, carrying
# compilerHash — before the workspace is deleted. This turns arm provenance
# from "the operator passed a flag" into "the compiler said so" (the
# distinction between the void w5-parity-001 and the valid w5-parity-002).
# Not run-invalidating: the C# arm has none, and a calor-arm agent may never
# have built (a censored run); extract_metrics then falls back to the
# harness's own final build state, labelled harness-final-build.
archive_build_state() {
    local ws="$1" ws_out="$2" source="${3:-agent-workspace}"
    local state="$ws/src/obj/calor/.calor-build-state.json"
    [[ -s "$state" ]] || return 0
    cp "$state" "$ws_out/calor-build-state.json"
    echo "$source" > "$ws_out/.build-state-source"
    return 0
}

# Test entrypoint: ./run-pair.sh --detect-invalid <ws_out> [agent_exit_code]
# Exits 0 (and prints the reason) if the run directory is invalid, 1 if valid.
if [[ "${1:-}" == "--detect-invalid" ]]; then
    [[ -n "${2:-}" ]] || { echo "Usage: --detect-invalid <ws_out> [agent_exit_code]" >&2; exit 2; }
    if reason="$(detect_invalid_run "$2" "${3:-0}")"; then
        echo "INVALID: $reason"
        exit 0
    fi
    echo "VALID"
    exit 1
fi

# Test entrypoint: ./run-pair.sh --check-pair-config <pair.json> <arm-config-key> [calor|csharp]
# Runs the same admission check_pins applies (via harness-capture.py) and
# exits 0 (admitted, JSON on stdout) or 3 (rejected, reason in the JSON) —
# the exit code check_pins uses for a pin violation.
if [[ "${1:-}" == "--check-pair-config" ]]; then
    [[ -n "${2:-}" && -n "${3:-}" ]] || { echo "Usage: --check-pair-config <pair.json> <arm-config-key> [calor|csharp]" >&2; exit 2; }
    arm_arg=()
    [[ -n "${4:-}" ]] && arm_arg=(--arm "$4")
    if python3 "$HARNESS_CAPTURE" pair-config "$2" "$3" ${arm_arg[@]+"${arm_arg[@]}"}; then
        exit 0
    fi
    exit 3
fi

PAIR_DIR=""
ARM=""
RUNS=1
# Starting run index. Interleaved epochs invoke run-pair once per run per arm, and
# without an offset every invocation would restart at run-1 and overwrite the previous
# one — the same silent-data-loss shape as two arms sharing an output directory.
RUN_OFFSET=0
OUT_DIR="$SCRIPT_DIR/epochs/adhoc"
NULL_AGENT=0
ISOLATION=1
STAGED_PRODUCT=""
STAGED_PRODUCT_JSON=null
OBSERVER_PID=""
ISOLATION_JSON=null
ISOLATION_CANARY_JSON=null
AGENT_CONFIG_DIR=""
HEURISTIC_OUTSIDE_READ="invalidate"
PROMPT_PREAMBLE=""
OAUTH_TOKEN_FILE=""
INITIALIZED_WORKSPACE=0
ITERATION_BUDGET=10
TIMEOUT_SECS=600
EXEMPLAR_FILE=""
EDIT_MECHANISM="raw"
CALOR_DLL_OVERRIDE=""
PPW_SPEND_TICKET=""
PPW_GATEWAY_CLIENT=""
PPW_SOURCE_INSPECTOR_RUNTIME=""
ARM_REPO_ROOT=""
ARM_LABEL_OVERRIDE=""
# W1 / roadmap §4.1: which `arms.<key>` entry of pair.json this invocation
# runs under. Defaults to the arm language (`calor` / `csharp`), which is every
# pre-0.16 pair. PP-W-rows runs two CALOR arms from one pair — the pre-rows
# control arm (`calor-pre-rows`: permissive, controlArmKind "pre-rows", its
# own `before/` starter) and the strict arm (`calor`) — so the key is a
# parameter. The entry's `fixture` names the starter directory under the pair.
ARM_CONFIG_KEY=""
# --canary-only: run the arm proof and stop, printing one JSON line
# {armConfigKey, arm, repoRoot, controlArmKind, armCanary, compilerHash}. The epoch runner
# uses it as a PRE-FLIGHT: the canary is the only build the harness can make before an
# agent exists, and it writes the same build state #1094 reads, so the arms' compilers can
# be proven distinct before a single paid run instead of after collection.
CANARY_ONLY=0
ARM_CANARY_FILE=""
ARM_CANARY_SHA256=""
ARM_CANARY_INPUT_JSON=""
# --syntax 0.30 (#1766): opt-in active-syntax inputs for the Calor arm (starter,
# null-agent reference and arm canary), resolved by harness-capture.py active-syntax.
# Unset means every input is exactly what it was before the option existed.
SYNTAX=""
ACTIVE_SYNTAX_JSON=""
# --arm-definitions <dir> (#1815): root of the arm definitions that
# --arm-config falls back to when pair.json has no arms[<key>] entry
# (default active-syntax/arms/; see arm-definitions.py).
ARM_DEFINITIONS_DIR=""
ARM_DEFINITION_JSON=""
# --agent <name> (#1651): the agent driver (agent-drivers.py). The claude path
# below is the one every earlier run used; other drivers share everything but
# the invocation and the transcript normalisation.
AGENT="claude"
INVOCATION_ARGS=("$@")

while [[ $# -gt 0 ]]; do
    case "$1" in
        --pair) PAIR_DIR="$2"; shift 2 ;;
        --arm) ARM="$2"; shift 2 ;;
        --arm-config) ARM_CONFIG_KEY="$2"; shift 2 ;;
        --agent) AGENT="$2"; shift 2 ;;
        --arm-definitions)
            [[ -z "$ARM_DEFINITIONS_DIR" && -n "${2:-}" ]] || { echo "Missing or duplicate --arm-definitions" >&2; exit 2; }
            ARM_DEFINITIONS_DIR="$2"; shift 2 ;;
        --canary-only) CANARY_ONLY=1; shift ;;
        --arm-canary)
            [[ -z "$ARM_CANARY_FILE" && -n "${2:-}" ]] || { echo "Missing or duplicate --arm-canary" >&2; exit 2; }
            ARM_CANARY_FILE="$2"; shift 2 ;;
        --arm-canary-sha256)
            [[ -z "$ARM_CANARY_SHA256" && -n "${2:-}" ]] || { echo "Missing or duplicate --arm-canary-sha256" >&2; exit 2; }
            ARM_CANARY_SHA256="$2"; shift 2 ;;
        --runs) RUNS="$2"; shift 2 ;;
        --out) OUT_DIR="$2"; shift 2 ;;
        --null-agent) NULL_AGENT=1; shift ;;
        --no-isolation) ISOLATION=0; shift ;;
        --no-invalid-retries) MAX_INVALID_RETRIES=0; shift ;;
        --prompt-preamble)
            [[ -s "${2:-}" ]] || { echo "--prompt-preamble needs a non-empty file" >&2; exit 2; }
            PROMPT_PREAMBLE="$(cd "$(dirname "$2")" && pwd -P)/$(basename "$2")"; shift 2 ;;
        --heuristic-outside-read)
            [[ "${2:-}" == "invalidate" || "${2:-}" == "flag" ]] \
                || { echo "--heuristic-outside-read takes invalidate or flag" >&2; exit 2; }
            HEURISTIC_OUTSIDE_READ="$2"; shift 2 ;;
        --agent-config-dir) AGENT_CONFIG_DIR="$2"; shift 2 ;;
        --oauth-token-file)
            [[ -z "$OAUTH_TOKEN_FILE" && -n "${2:-}" ]] || { echo "Missing or duplicate --oauth-token-file" >&2; exit 2; }
            OAUTH_TOKEN_FILE="$2"; shift 2 ;;
        --initialized-workspace)
            [[ $INITIALIZED_WORKSPACE -eq 0 ]] || { echo "Duplicate --initialized-workspace" >&2; exit 2; }
            INITIALIZED_WORKSPACE=1; shift ;;
        --exemplar) EXEMPLAR_FILE="$2"; shift 2 ;;
        --edit-mechanism) EDIT_MECHANISM="$2"; shift 2 ;;
        --calor-dll) CALOR_DLL_OVERRIDE="$2"; shift 2 ;;
        --ppw-spend-ticket) [[ -z "$PPW_SPEND_TICKET" ]] || { echo "Duplicate spending ticket" >&2; exit 2; }
                            PPW_SPEND_TICKET="$2"; shift 2 ;;
        --ppw-gateway-client) [[ -z "$PPW_GATEWAY_CLIENT" ]] || { echo "Duplicate gateway client" >&2; exit 2; }
                              PPW_GATEWAY_CLIENT="$2"; shift 2 ;;
        --ppw-source-inspector-runtime)
                              [[ -z "$PPW_SOURCE_INSPECTOR_RUNTIME" ]] || { echo "Duplicate source inspector runtime" >&2; exit 2; }
                              PPW_SOURCE_INSPECTOR_RUNTIME="$2"; shift 2 ;;
        --arm-repo-root) ARM_REPO_ROOT="$2"; shift 2 ;;
        --run-offset) RUN_OFFSET="$2"; shift 2 ;;
        --arm-label) ARM_LABEL_OVERRIDE="$2"; shift 2 ;;
        --syntax)
            [[ -z "$SYNTAX" && -n "${2:-}" ]] || { echo "Missing or duplicate --syntax" >&2; exit 2; }
            SYNTAX="$2"; shift 2 ;;
        *) echo "Unknown arg: $1" >&2; exit 2 ;;
    esac
done

[[ -n "$PAIR_DIR" && -n "$ARM" ]] || { echo "Usage: --pair <dir> --arm <arm type> [--arm-config <arms.key>] [--arm-definitions <dir>] [--canary-only] [--runs N] [--null-agent] [--no-isolation] [--agent-config-dir <dir>] [--initialized-workspace] [--syntax 0.30] [--arm-canary <file> --arm-canary-sha256 <sha256>] [--exemplar <file>] [--edit-mechanism raw|mcp-file|mcp-node] [--calor-dll <path>] [--arm-repo-root <path>] [--out <dir>]" >&2; exit 2; }
[[ -z "$SYNTAX" || "$SYNTAX" == "0.30" ]] || { echo "--syntax accepts only 0.30 (got '$SYNTAX')" >&2; exit 2; }
if [[ $ISOLATION -eq 1 && $NULL_AGENT -eq 0 && $CANARY_ONLY -eq 0 \
      && ( "$(uname -s)" != Darwin || ! -x /usr/bin/sandbox-exec ) ]]; then
    echo "Supported read-isolation platform: macOS (sandbox-exec). Use --no-isolation explicitly or --null-agent." >&2
    exit 3
fi
AGENT_JSON="$(python3 "$AGENT_DRIVERS" describe "$AGENT" 2>&1)" \
    || { echo "--agent $AGENT: $AGENT_JSON" >&2; exit 2; }
INVALID_MARKERS=()
while IFS= read -r marker; do INVALID_MARKERS+=("$marker"); done < <(jq -r '.invalidMarkers[]' <<<"$AGENT_JSON")
AGENT_ISOLATION_JSON='{"admitted":false}'
if [[ "$AGENT" != "claude" && $NULL_AGENT -eq 0 && $CANARY_ONLY -eq 0 ]]; then
    [[ -z "$OAUTH_TOKEN_FILE$PPW_SPEND_TICKET$PPW_GATEWAY_CLIENT" ]] \
        || { echo "--agent $AGENT: OAuth token files and PP-W bindings belong to the claude driver" >&2; exit 2; }
    if [[ $ISOLATION -eq 1 ]]; then
        AGENT_ISOLATION_JSON="$(python3 "$AGENT_DRIVERS" isolation "$AGENT")" || exit 3
        if [[ "$(jq -r .admitted <<<"$AGENT_ISOLATION_JSON")" != "true" ]]; then
            echo "--agent $AGENT: arm isolation (#1762) does not admit this client's install and credentials ($(jq -c .isolation <<<"$AGENT_JSON")). Pass --no-isolation for an unisolated run." >&2
            exit 3
        fi
        [[ -n "$(jq -r '.client // empty' <<<"$AGENT_ISOLATION_JSON")" ]] \
            || { echo "--agent $AGENT: client $(jq -r .command <<<"$AGENT_JSON") is not installed" >&2; exit 3; }
    fi
    # The client's own state and credentials live in a dedicated directory the operator
    # logged in once (e.g. CODEX_HOME=$HOME/.calor-eval/codex-home codex login); nothing
    # is copied from ~/.codex and the operator's own login is never read.
    [[ -n "$AGENT_CONFIG_DIR" && -d "$AGENT_CONFIG_DIR" ]] \
        || { echo "--agent $AGENT: a live run requires --agent-config-dir <dedicated, logged-in client directory>" >&2; exit 2; }
fi
REDESIGNED_POLICY=0
if [[ "$ARM_CONFIG_KEY" == "calor-permissive" || "$ARM_CONFIG_KEY" == "calor-strict" ]]; then
    REDESIGNED_POLICY=1
    # One attempted run per registered slot. Historical callers retain their
    # old retry policy, but the redesign must not silently buy replacement data.
    MAX_INVALID_RETRIES=0
fi
if [[ -n "$OAUTH_TOKEN_FILE" ]]; then
    [[ $NULL_AGENT -eq 0 && $ISOLATION -eq 1 && $CANARY_ONLY -eq 0 && $REDESIGNED_POLICY -eq 0 \
       && "$RUNS" == "1" && "${CLAUDE_MODEL:-}" == "claude-opus-5-5" \
       && -z "$AGENT_CONFIG_DIR$PPW_SPEND_TICKET$PPW_GATEWAY_CLIENT$PPW_SOURCE_INSPECTOR_RUNTIME" ]] \
        || { echo "OAuth admission requires one isolated ordinary non-null run, the exact Stage-1 model and a fresh client home." >&2; exit 3; }
    MAX_INVALID_RETRIES=0
fi
if [[ -n "$PPW_SPEND_TICKET" ]]; then
    [[ $REDESIGNED_POLICY -eq 1 && $NULL_AGENT -eq 0 && $CANARY_ONLY -eq 0 && "$RUNS" == "1" ]] \
        || { echo "PP-W spending tickets require exactly one non-null redesigned run" >&2; exit 2; }
fi
if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
    [[ $REDESIGNED_POLICY -eq 1 && "$RUNS" == "1" && -z "$PPW_SPEND_TICKET" ]] \
        || { echo "Request gateway requires one redesigned run and no per-run spending ticket" >&2; exit 2; }
    [[ $CANARY_ONLY -eq 1 || "${PPW_GATEWAY_ACTIVE:-}" == "1" ]] \
        || { echo "Request gateway requires the isolated collector launcher" >&2; exit 2; }
    if [[ $CANARY_ONLY -eq 0 ]]; then
        [[ -n "${PPW_TRUSTED_CONTEXT:-}" && -n "${PPW_TRUSTED_OBSERVER_URL:-}" \
           && -n "${PPW_TRUSTED_ARCHIVE_ROOT:-}" && -n "$PPW_SOURCE_INSPECTOR_RUNTIME" ]] \
            || { echo "Request gateway requires trusted observer and source-inspector bindings" >&2; exit 2; }
    fi
fi

# Per-arm PRODUCT checkout (guarantees plan G5, A-1.3 epoch): --calor-dll pins
# only the CLI/MCP/envelope build; the workspace's own `dotnet build` binds
# Calor.Tasks / Calor.Sdk / Calor.Runtime and the emitter to the repo root
# substituted into the CalorArm template. A workstream that changes those (the
# v0.10 verify gate did — #826 touched Calor.Tasks + Sdk.targets + template)
# needs the whole PRODUCT bound per arm: --arm-repo-root points the template,
# the Tasks-libz3 pin, and the verify canary at that checkout, while THIS
# script (the measurement harness) keeps running from the current checkout.
if [[ -n "$ARM_REPO_ROOT" ]]; then
    [[ -d "$ARM_REPO_ROOT/src/Calor.Tasks" && -d "$ARM_REPO_ROOT/bench/phase0-agent-native/templates" ]] \
        || { echo "ERROR: --arm-repo-root is not a calor checkout: $ARM_REPO_ROOT" >&2; exit 2; }
    ARM_REPO_ROOT="$(cd "$ARM_REPO_ROOT" && pwd -P)"
else
    ARM_REPO_ROOT="$REPO_ROOT"
fi
# Arm type (#1827): the toolchain this arm runs on, declared by
# <definitions>/<type>/arm-type.json (arm-definitions.py; --arm-definitions DIR
# first, then active-syntax/arms/). Everything the runner used to decide from
# the language name -- starter and reference names, project, source globs,
# shim, build command, grader, preflight, write block -- comes from it.
ARM_TYPE_JSON="$(python3 "$ARM_DEFINITIONS" arm-type "$ARM" \
    ${ARM_DEFINITIONS_DIR:+--definitions "$ARM_DEFINITIONS_DIR"} 2>&1)" \
    || { echo "--arm $ARM: $ARM_TYPE_JSON" >&2; exit 2; }
arm_type() {
    if [[ "$1" == "-c" ]]; then jq -c "$2" <<<"$ARM_TYPE_JSON"; else jq -r "$1" <<<"$ARM_TYPE_JSON"; fi
}
ARM_TYPE_DIR="$(arm_type .definitionDir)"
ARM_TOOLCHAIN="$(arm_type .toolchain)"
ARM_CALOR=0
[[ "$(arm_type .calorProduct)" != "true" ]] || ARM_CALOR=1
ARM_PROJECT_KIND="$(arm_type .project.kind)"
ARM_PROJECT_FILE="$(arm_type '.project.file // ""')"
ARM_PREFLIGHT_KIND="$(arm_type .preflight.kind)"
ARM_BUILD_PROMPT="$(arm_type .build.prompt)"
ARM_SHIM_TOOL="$(arm_type .shim.tool)"
ARM_WRITE_BLOCK_PATTERN="$(arm_type '.writeBlock.pattern // ""')"
ARM_WRITE_BLOCK_MESSAGE="$(arm_type '.writeBlock.message // ""')"
ARM_WRITE_BLOCK_STANDALONE="$(arm_type '.writeBlock.standalone // false')"
ARM_BUILD_CMD=(); ARM_SOURCE_GLOBS=(); ARM_EXCLUDE_DIRS=()
while IFS= read -r line; do ARM_BUILD_CMD+=("$line"); done < <(arm_type '.build.command[]')
while IFS= read -r line; do ARM_SOURCE_GLOBS+=("$line"); done < <(arm_type '.sourceGlobs[]')
while IFS= read -r line; do ARM_EXCLUDE_DIRS+=("$line"); done < <(arm_type '.excludeDirs[]')
ARM_TYPE_FROM_DEFINITIONS=0
if [[ -n "$ARM_DEFINITIONS_DIR" && "$ARM_TYPE_DIR" == "$(cd "$ARM_DEFINITIONS_DIR" && pwd -P)/"* ]]; then
    ARM_TYPE_FROM_DEFINITIONS=1
fi
ARM_SHIM_EXECUTABLE="$(arm_type '.shim.executable // ""')"
ARM_TOOLCHAIN_ISOLATION_JSON='{}'
if [[ "$ARM_TOOLCHAIN" != "dotnet" && $ISOLATION -eq 1 ]]; then
    # What the Seatbelt profile must admit for this toolchain, resolved on this machine.
    ARM_TOOLCHAIN_ISOLATION_JSON="$(python3 "$ARM_DEFINITIONS" isolation "$ARM" \
        ${ARM_DEFINITIONS_DIR:+--definitions "$ARM_DEFINITIONS_DIR"} 2>&1)" \
        || { echo "Arm type $ARM cannot run isolated: $ARM_TOOLCHAIN_ISOLATION_JSON" >&2; exit 3; }
fi
# Placeholders in declared commands: {task} {arm} {src} {work} {out} {typeDir}.
render_command() {  # <jq path> <src> <work> <out>; prints one word per line
    local word
    while IFS= read -r word; do
        word="${word//"{task}"/$PAIR_DIR}"; word="${word//"{arm}"/$ARM}"
        word="${word//"{src}"/$1}"; word="${word//"{work}"/$2}"; word="${word//"{out}"/$3}"
        word="${word//"{typeDir}"/$ARM_TYPE_DIR}"; word="${word//"{bench}"/$SCRIPT_DIR}"
        printf '%s\n' "$word"
    done < <(arm_type "$4[]")
}
[[ -n "$ARM_CONFIG_KEY" ]] || ARM_CONFIG_KEY="$ARM"
if [[ -n "$ARM_CANARY_FILE$ARM_CANARY_SHA256" ]]; then
    [[ -n "$ARM_CANARY_FILE" && -n "$ARM_CANARY_SHA256" ]] \
        || { echo "--arm-canary and --arm-canary-sha256 must be supplied together" >&2; exit 2; }
    [[ "$ARM_CALOR" == "1" && $REDESIGNED_POLICY -eq 0 && $INITIALIZED_WORKSPACE -eq 0 \
       && -z "$PPW_SPEND_TICKET$PPW_GATEWAY_CLIENT$PPW_SOURCE_INSPECTOR_RUNTIME" \
       && "${CALOR_P0_SKIP_ARM_CANARY:-0}" != "1" ]] \
        || { echo "Selected canary requires an ordinary, unregistered Calor arm with an executed canary" >&2; exit 2; }
    [[ "$OUT_DIR" != "$SCRIPT_DIR/epochs/adhoc" && ! -e "$OUT_DIR" && ! -L "$OUT_DIR" ]] \
        || { echo "Selected canary requires --out pointing to a new unregistered directory" >&2; exit 3; }
fi
if [[ -n "$SYNTAX" ]]; then
    [[ $REDESIGNED_POLICY -eq 0 && -z "$ARM_CANARY_FILE$PPW_SPEND_TICKET$PPW_GATEWAY_CLIENT$PPW_SOURCE_INSPECTOR_RUNTIME" ]] \
        || { echo "--syntax requires an ordinary arm: no redesigned policy, PP-W gateway or --arm-canary (it selects its own canary)" >&2; exit 2; }
fi
if [[ $ISOLATION -eq 1 && ( $REDESIGNED_POLICY -eq 1 || -n "$PPW_GATEWAY_CLIENT$PPW_SPEND_TICKET" ) ]]; then
    echo "Isolation supports ordinary coding-task arms, not the paused PP-W collector; use its explicit historical mode only." >&2
    exit 3
fi
if [[ $INITIALIZED_WORKSPACE -eq 1 ]]; then
    for flag in --arm --arm-config --arm-repo-root --calor-dll --out --runs --run-offset --exemplar --edit-mechanism; do
        count=0
        for arg in "${INVOCATION_ARGS[@]}"; do
            [[ "$arg" != "$flag" ]] || count=$((count + 1))
        done
        [[ $count -le 1 ]] || { echo "Duplicate initialized-arm flag: $flag" >&2; exit 2; }
    done
    [[ "$ARM_CALOR" == "1" && "$ARM_CONFIG_KEY" == "calor" && "$EDIT_MECHANISM" == "raw" \
       && $CANARY_ONLY -eq 0 && -z "$PPW_SPEND_TICKET$PPW_GATEWAY_CLIENT$PPW_SOURCE_INSPECTOR_RUNTIME" \
       && -z "$ARM_LABEL_OVERRIDE" ]] \
        || { echo "Initialized workspace requires a new ordinary calor/raw arm, not a registered slot or canary-only invocation" >&2; exit 2; }
    [[ "$RUNS" =~ ^[1-9][0-9]*$ && "$RUN_OFFSET" =~ ^[0-9]+$ ]] \
        || { echo "Initialized workspace requires positive --runs and nonnegative --run-offset" >&2; exit 2; }
    [[ "$OUT_DIR" != "$SCRIPT_DIR/epochs/adhoc" && ! -e "$OUT_DIR" ]] \
        || { echo "Initialized workspace requires --out pointing to a new unregistered directory" >&2; exit 3; }
fi
case "$EDIT_MECHANISM" in
    raw) ;;
    mcp-file)
        # UNGATED (loop plan M3 PR 4): WS2 D2.4 shipped the transactional MCP
        # write path (calor_file_write, #797) with write-path robustness
        # (#798), and the harness now registers the calor MCP server for this
        # arm (see the mcp-config block in prep and the --mcp-config args on
        # the claude invocation). Enforcement stays two-sided: the PreToolUse
        # hook blocks raw Edit/Write on .calr, and the prompt states the
        # constraint. Live runs are calor-arm only — the C# arm has no .calr
        # surface to constrain. calor.dll presence is checked after CLI
        # resolution below.
        if [[ "$NULL_AGENT" != "1" && "$ARM_CALOR" != "1" ]]; then
            echo "ERROR: --edit-mechanism mcp-file applies to the calor arm only (the C# arm has no .calr edit surface)" >&2
            exit 2
        fi
        ;;
    mcp-node)
        # Accepted for forward-compatible labeling only: node-level MCP edit
        # tools are descoped per Call 1/E1, so there is nothing to enforce —
        # no hook, no prompt constraint. Records/labels still carry the value.
        echo "WARNING: --edit-mechanism mcp-node is descoped (Call 1/E1): accepted for labeling only, no enforcement exists for node tools" >&2
        ;;
    *) echo "--edit-mechanism must be raw|mcp-file|mcp-node" >&2; exit 2 ;;
esac

# --exemplar <file>: append the file's content to the agent prompt (E1a
# attribution experiment, machine-zone.md §9). Results for the exemplar arm
# are labeled "<arm>+exemplar" so they never collide with the baseline arm.
ARM_LABEL="$ARM"
if [[ -n "$EXEMPLAR_FILE" ]]; then
    [[ -s "$EXEMPLAR_FILE" ]] || { echo "--exemplar file missing or empty: $EXEMPLAR_FILE" >&2; exit 2; }
    EXEMPLAR_FILE="$(cd "$(dirname "$EXEMPLAR_FILE")" && pwd -P)/$(basename "$EXEMPLAR_FILE")"
    ARM_LABEL="${ARM}+exemplar"
fi
# Arm-constraint labeling (loop plan D4.2): a non-default edit mechanism is a
# distinct arm variant, suffixed like the exemplar pattern so results never
# collide with the unconstrained baseline (e.g. "calor+mcp-file").
if [[ "$EDIT_MECHANISM" != "raw" ]]; then
    ARM_LABEL="${ARM_LABEL}+${EDIT_MECHANISM}"
fi
# Explicit arm-label override (guarantees plan G5): the A-1.3 epoch runs the
# SAME arm/mechanism (calor+raw) in both arms — the contrast is the product
# build + verify gate, so the caller must name the arms to keep results from
# colliding (e.g. calor-v09-control / calor-v10-verify).
if [[ -n "$ARM_LABEL_OVERRIDE" ]]; then
    ARM_LABEL="$ARM_LABEL_OVERRIDE"
fi
[[ $INITIALIZED_WORKSPACE -eq 0 ]] || ARM_LABEL="${ARM_LABEL}+initialized"
PAIR_DIR="$(cd "$PAIR_DIR" && pwd -P)"
# Arm definitions outside pair.json (#1815 part 1): a key the pair's pair.json
# lacks resolves from <arm-definitions>/<key>/arm.json, or is refused.
if ! jq -e --arg k "$ARM_CONFIG_KEY" '(.arms // {}) | has($k)' "$PAIR_DIR/pair.json" >/dev/null; then
    [[ $REDESIGNED_POLICY -eq 0 && $INITIALIZED_WORKSPACE -eq 0 \
       && -z "$ARM_CANARY_FILE$PPW_SPEND_TICKET$PPW_GATEWAY_CLIENT$PPW_SOURCE_INSPECTOR_RUNTIME" ]] \
        || { echo "An arm definition requires an ordinary arm: no redesigned policy, initialized workspace, PP-W binding or --arm-canary" >&2; exit 2; }
    definition_args=(--arm "$ARM")
    [[ -z "$ARM_DEFINITIONS_DIR" ]] || definition_args+=(--definitions "$ARM_DEFINITIONS_DIR")
    [[ -z "$SYNTAX" ]] || definition_args+=(--syntax "$SYNTAX")
    ARM_DEFINITION_JSON="$(python3 "$ARM_DEFINITIONS" resolve "$PAIR_DIR" "$ARM_CONFIG_KEY" "${definition_args[@]}")" \
        || { echo "INVALID: pair.json has no arms.$ARM_CONFIG_KEY entry and its arm definition was refused" >&2; exit 3; }
    # The definition's label replaces the language in the result label.
    [[ -n "$ARM_LABEL_OVERRIDE" ]] || ARM_LABEL="$(jq -r '.label' <<<"$ARM_DEFINITION_JSON")${ARM_LABEL#"$ARM"}"
elif [[ -n "$ARM_DEFINITIONS_DIR" && $ARM_TYPE_FROM_DEFINITIONS -eq 0 ]]; then
    echo "--arm-definitions applies only to a key that pair.json lacks (arms.$ARM_CONFIG_KEY is in pair.json)" >&2
    exit 2
fi
if [[ -n "$ARM_CANARY_FILE" ]]; then
    python3 "$HARNESS_CAPTURE" canary-admission "$PAIR_DIR/pair.json" "$OUT_DIR"
fi
if [[ $INITIALIZED_WORKSPACE -eq 1 ]]; then
    python3 "$HARNESS_CAPTURE" initialized-arm-admission "$PAIR_DIR/pair.json" "$ARM_CONFIG_KEY" "$ARM" --output "$OUT_DIR"
    [[ ! -d "$PAIR_DIR/smoke" && ! -f "$PAIR_DIR/defect.json" ]] \
        || { echo "Initialized workspace currently supports non-probe pairs only" >&2; exit 3; }
fi
PAIR_ID="$(jq -r .id "$PAIR_DIR/pair.json")"
# The manifest's test runner selects the arm type's grader (#1827): dotnet-test is
# the xunit held-out project, process-oracle the language-neutral oracle (#1830).
HELDOUT_RUNNER="$(jq -r '.tests.runner // "dotnet-test"' "$PAIR_DIR/pair.json")"
ARM_TYPE_JSON="$(jq -c --arg r "$HELDOUT_RUNNER" '.grader = .graders[$r]' <<<"$ARM_TYPE_JSON")"
[[ "$(arm_type '.grader // empty')" ]] \
    || { echo "INVALID: arm type $ARM declares no grader for tests.runner $HELDOUT_RUNNER" >&2; exit 3; }
ARM_GRADER_KIND="$(arm_type .grader.kind)"
SOURCE_FRAGMENT_GLOB="*.calr"
SOURCE_ASSEMBLY_ENABLED=0
if jq -e 'has("sourceAssembly")' "$PAIR_DIR/pair.json" >/dev/null; then
    [[ $REDESIGNED_POLICY -eq 1 ]] || { echo "sourceAssembly requires a redesigned policy arm" >&2; exit 3; }
    [[ "$EDIT_MECHANISM" == "raw" ]] || { echo "sourceAssembly currently requires raw fragment editing" >&2; exit 3; }
    SOURCE_FRAGMENT_GLOB="*.calr.inc"
    SOURCE_ASSEMBLY_ENABLED=1
fi
# Arm config resolution (W1): the admission verdict is applied by check_pins
# below (exit 3 on rejection, the pre-0.16 behaviour for a pin violation);
# the fixture / controlArmKind / permissive fields are needed by materialize
# and result.json, so they are resolved once here.
if [[ -n "$ARM_DEFINITION_JSON" ]]; then
    # A definition is admitted by arm-definitions.py; a Calor definition runs the
    # strict pin and is proven by the same strict canary as arms.calor.
    ARM_CONFIG_JSON="$(jq -c '{admitted:true, armConfigKey:.key, arm:.language, pairId:.pair,
        fixture:(if .fixtures == "per-pair" then "arm-definition/" + .key else .language end),
        controlArmKind:null, permissiveEffects:(if .language == "calor" then false else null end),
        reference:.referenceRel, referenceSource:(if .referenceRel then "arm-definition" else "none" end),
        reason:"arm definition"}' <<<"$ARM_DEFINITION_JSON")"
else
    ARM_CONFIG_JSON="$(python3 "$HARNESS_CAPTURE" pair-config "$PAIR_DIR/pair.json" "$ARM_CONFIG_KEY" --arm "$ARM" \
        ${ARM_DEFINITIONS_DIR:+--definitions "$ARM_DEFINITIONS_DIR"} || true)"
fi
[[ -n "$ARM_CONFIG_JSON" ]] || { echo "ERROR: harness-capture.py pair-config produced no output" >&2; exit 2; }
FIXTURE_DIR="$(jq -r '.fixture // empty' <<<"$ARM_CONFIG_JSON")"
[[ -n "$FIXTURE_DIR" ]] || FIXTURE_DIR="$(arm_type .starter)"
CONTROL_ARM_KIND="$(jq -r '.controlArmKind // empty' <<<"$ARM_CONFIG_JSON")"
# The --null-agent reference solution for this arm, resolved by harness-capture.py:
# `reference/<fixture>` on pre-0.16 pairs, the declared `seeded.clean.<armId>` cell on
# the PP-W-rows pairs. Empty means the pair ships none.
REFERENCE_DIR="$(jq -r '.reference // empty' <<<"$ARM_CONFIG_JSON")"
REFERENCE_SOURCE="$(jq -r '.referenceSource // "none"' <<<"$ARM_CONFIG_JSON")"
# Agent-visible inputs. pair.json, tests/, smoke/ and the C# starter always come
# from the pair; --syntax 0.30 replaces the Calor starter and reference with the
# active-syntax mirror's copies, and the spec/shims only where a 0.30 copy exists.
STARTER_DIR="$PAIR_DIR/$FIXTURE_DIR"
SPEC_FILE="$PAIR_DIR/spec.md"
TEST_SHIM="$PAIR_DIR/tests/shims/TestShim.$ARM.cs"
SMOKE_SHIM="$PAIR_DIR/smoke/shims/SmokeShim.$ARM.cs"
if [[ -n "$SYNTAX" ]]; then
    syntax_key="$ARM_CONFIG_KEY"
    [[ -z "$ARM_DEFINITION_JSON" ]] || syntax_key="$ARM"
    ACTIVE_SYNTAX_JSON="$(python3 "$HARNESS_CAPTURE" active-syntax "$PAIR_DIR" "$syntax_key" "$ARM" "$SYNTAX")" \
        || { echo "INVALID: --syntax $SYNTAX inputs were refused for $PAIR_DIR arms.$ARM_CONFIG_KEY" >&2; exit 3; }
    STARTER_DIR="$(jq -r '.starter' <<<"$ACTIVE_SYNTAX_JSON")"
    SPEC_FILE="$(jq -r '.spec' <<<"$ACTIVE_SYNTAX_JSON")"
    TEST_SHIM="$(jq -r --arg d "$TEST_SHIM" '.testShim // $d' <<<"$ACTIVE_SYNTAX_JSON")"
    SMOKE_SHIM="$(jq -r --arg d "$SMOKE_SHIM" '.smokeShim // $d' <<<"$ACTIVE_SYNTAX_JSON")"
    if [[ "$ARM_CALOR" == "1" ]]; then
        REFERENCE_DIR="$(jq -r '.reference' <<<"$ACTIVE_SYNTAX_JSON")"
        REFERENCE_SOURCE="active-syntax-$SYNTAX"
    fi
fi
DEFINITION_PROJECT=""
if [[ -n "$ARM_DEFINITION_JSON" ]]; then
    if [[ "$(jq -r '.fixtures' <<<"$ARM_DEFINITION_JSON")" == "per-pair" ]]; then
        STARTER_DIR="$(jq -r '.starter' <<<"$ARM_DEFINITION_JSON")"
        REFERENCE_DIR="$(jq -r '.referenceRel // ""' <<<"$ARM_DEFINITION_JSON")"
        REFERENCE_SOURCE="arm-definition"
        [[ -n "$REFERENCE_DIR" ]] || REFERENCE_SOURCE="none"
    fi
    DEFINITION_PROJECT="$(jq -r '.project // ""' <<<"$ARM_DEFINITION_JSON")"
fi
# Set by check_pins; archived per run so an epoch cannot claim a proof it never ran.
ARM_CANARY_STATUS="not-run"
ARM_CANARY_COMPILER_HASH=""
PERMISSIVE_EFFECTS="$(jq -r 'if .permissiveEffects == true then "true" else "false" end' <<<"$ARM_CONFIG_JSON")"
TIMEOUT_SECS="$(jq -r '.timeoutSeconds // 600' "$PAIR_DIR/pair.json")"
# Test hook: lets watchdog behavior be exercised without a 10+ minute wait.
[[ -n "${CALOR_P0_TIMEOUT_OVERRIDE:-}" ]] && TIMEOUT_SECS="$CALOR_P0_TIMEOUT_OVERRIDE"

# Escaped-bugs sentinel for non-compiling / never-tested states: the pair's
# actual held-out test count ([Fact] + [InlineData] cases), not a magic 999
# that would distort escaped-bug aggregates across pairs of different sizes.
if [[ "$ARM_GRADER_KIND" == "xunit-heldout" ]]; then
HELDOUT_TEST_COUNT=$(( $( { grep -ho '\[Fact\]' "$PAIR_DIR"/tests/*.cs 2>/dev/null || true; } | wc -l) \
                     + $( { grep -ho '\[InlineData' "$PAIR_DIR"/tests/*.cs 2>/dev/null || true; } | wc -l) ))
else
    grader_count=()
    while IFS= read -r line; do grader_count+=("$line"); done < <(render_command "" "" "" .grader.count)
    HELDOUT_TEST_COUNT="$("${grader_count[@]}")" && [[ "$HELDOUT_TEST_COUNT" =~ ^[0-9]+$ ]] \
        || { echo "INVALID: arm type $ARM grader count failed: ${grader_count[*]}" >&2; exit 3; }
fi
[[ $HELDOUT_TEST_COUNT -gt 0 ]] || { echo "No held-out tests found in $PAIR_DIR/tests" >&2; exit 3; }
if [[ "$ARM_TOOLCHAIN" != "dotnet" && ( -d "$PAIR_DIR/smoke" || -d "$PAIR_DIR/tests/probe" || -f "$PAIR_DIR/defect.json" ) ]]; then
    echo "INVALID: smoke suites and defect probes are .NET projects; arm type $ARM ($ARM_TOOLCHAIN) cannot run them" >&2
    exit 3
fi
mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd -P)"

# Final scoring (and the isolated in-loop observer) inherit the launch cwd.
# Compare actual selections, not global.json requests, which may roll forward.
SCORING_SDK=""
if [[ "$ARM_TOOLCHAIN" == "dotnet" ]]; then
SCORING_SDK="$(dotnet --version)" && [[ -n "$SCORING_SDK" ]] \
    || { echo "INVALID: cannot resolve the scoring SDK in $PWD" >&2; exit 3; }
if [[ -n "${CALOR_P0_EPOCH_SDK:-}" && "$CALOR_P0_EPOCH_SDK" != "$SCORING_SDK" ]]; then
    echo "INVALID: epoch SDK $CALOR_P0_EPOCH_SDK differs from scoring SDK $SCORING_SDK; restore the epoch's SDK selection." >&2
    exit 3
fi
fi
require_scoring_sdk() {
    [[ "$ARM_TOOLCHAIN" == "dotnet" ]] || return 0
    [[ "$2" == "$SCORING_SDK" ]] && return 0
    echo "INVALID: $1 SDK $2 differs from scoring SDK $SCORING_SDK. Launch from the checkout and set TMPDIR to a directory outside it containing a copy of $REPO_ROOT/global.json." >&2
    return 1
}

# ---------------------------------------------------------------------------
# Loop-telemetry support (loop plan D4.2). The calor CLI is used by the
# shim for (a) the envelope capture (`--format json` -> diagnostics +
# envelope_valid) and (b) `ids index` for edit_target_ids attribution. The
# arm's MSBuild pipeline drives compilation through Calor.Tasks, so the CLI
# dll is located directly (Release preferred, Debug fallback) — built with
# `dotnet build src/Calor.Compiler -c Release`.
# ---------------------------------------------------------------------------
OBSERVER_DIAGNOSTICS="$SCRIPT_DIR/observer-diagnostics.py"
# #881: the ONE derivation of the cost-leg token figure (shared with run-bundle.sh).
# shellcheck source=token-usage.sh
source "$SCRIPT_DIR/token-usage.sh"
CALOR_CLI_DLL=""
if [[ -n "$CALOR_DLL_OVERRIDE" ]]; then
    # Per-arm build-pin (loop plan M5). Pins the calor CLI / MCP-server /
    # envelope build: the dll that drives envelope generation, `ids index`,
    # and (for mcp-file arms) the calor MCP write server. It does NOT repoint
    # the arm's own `dotnet build` — the CalorArm csproj template binds
    # Calor.Tasks / Calor.Sdk / Calor.Runtime and the emitter to __REPO_ROOT__
    # (the current checkout). For the M5 A/B this is exactly correct: WS2/WS3's
    # src/ delta lives entirely in the MCP / session / envelope / parse-tolerant
    # surface this pin governs and touches NONE of Calor.Tasks/Sdk/Runtime or
    # CodeGen (verified empty diff loop-baseline-ws1..main), so both arms
    # compile identically and the whole arm-A-vs-arm-B delta is captured by the
    # pin. A workstream that changed codegen/Calor.Tasks would instead require
    # a per-arm checkout, not just --calor-dll. When unset, auto-detect the
    # current checkout's build (Release preferred).
    [[ -f "$CALOR_DLL_OVERRIDE" ]] || { echo "ERROR: --calor-dll path not found: $CALOR_DLL_OVERRIDE" >&2; exit 2; }
    CALOR_CLI_DLL="$(cd "$(dirname "$CALOR_DLL_OVERRIDE")" && pwd -P)/$(basename "$CALOR_DLL_OVERRIDE")"
    # Reject a path that exists but is not a runnable calor CLI: a live mcp-file
    # arm would otherwise register `dotnet <bogus> mcp` (a server that never
    # starts), strand the agent behind the .calr edit hook, and fabricate
    # guaranteed-failure data — the hazard the mcp-file gate below guards.
    if [[ $INITIALIZED_WORKSPACE -eq 0 && -z "$ARM_CANARY_FILE" ]] && ! dotnet "$CALOR_CLI_DLL" --help >/dev/null 2>&1; then
        echo "ERROR: --calor-dll is not a runnable calor CLI (dotnet '$CALOR_CLI_DLL' --help failed)" >&2
        exit 2
    fi
elif [[ "$ARM_TOOLCHAIN" == "dotnet" ]]; then
    for cli_cfg in Release Debug; do
        cli_root="$REPO_ROOT"
        [[ $ISOLATION -eq 0 && $INITIALIZED_WORKSPACE -eq 0 && -z "$ARM_CANARY_FILE" ]] || cli_root="$ARM_REPO_ROOT"
        if [[ -f "$cli_root/src/Calor.Compiler/bin/$cli_cfg/net10.0/calor.dll" ]]; then
            CALOR_CLI_DLL="$cli_root/src/Calor.Compiler/bin/$cli_cfg/net10.0/calor.dll"
            break
        fi
    done
fi
if [[ $INITIALIZED_WORKSPACE -eq 1 && -z "$CALOR_CLI_DLL" ]]; then
    echo "ERROR: initialized workspace requires a built selected-arm compiler" >&2
    exit 3
fi
if [[ -n "$ARM_CANARY_FILE" ]]; then
    python3 "$HARNESS_CAPTURE" select-canary "$ARM_CANARY_FILE" "$ARM_CANARY_SHA256" \
        "$OUT_DIR/arm-canary" "$ARM_REPO_ROOT" "$CALOR_CLI_DLL" --timeout "$TIMEOUT_SECS"
    ARM_CANARY_INPUT_JSON="$(cat "$OUT_DIR/arm-canary/input.json")"
fi
if [[ "$ARM_CALOR" == "1" && -z "$CALOR_CLI_DLL" ]]; then
    echo "WARNING: calor.dll not found (build src/Calor.Compiler first); calor-arm records will carry envelope_valid=null and empty edit_target_ids" >&2
fi
# A live mcp-file arm cannot run without the MCP server binary: the hook
# blocks raw .calr edits, so a missing server would strand the agent with no
# edit path at all and fabricate guaranteed-failure data.
if [[ "$EDIT_MECHANISM" == "mcp-file" && $NULL_AGENT -eq 0 && -z "$CALOR_CLI_DLL" ]]; then
    echo "ERROR: --edit-mechanism mcp-file needs calor.dll to register the MCP server (build src/Calor.Compiler -c Release first)" >&2
    exit 2
fi
ORIGINAL_CLI_DLL="$CALOR_CLI_DLL"
stop_observer() {
    if [[ -n "$OBSERVER_PID" ]]; then
        kill "$OBSERVER_PID" 2>/dev/null || true
        wait "$OBSERVER_PID" 2>/dev/null || true
        OBSERVER_PID=""
    fi
}
cleanup_isolation() {
    stop_observer
    [[ -z "${WS:-}" ]] || rm -rf "$WS"
    [[ -z "$STAGED_PRODUCT" ]] || rm -rf "$STAGED_PRODUCT"
}
if [[ $ISOLATION -eq 1 ]]; then
    STAGED_PRODUCT="$(mktemp -d "${TMPDIR:-/tmp}/p0-product-XXXXXX")"
    STAGED_PRODUCT="$(cd "$STAGED_PRODUCT" && pwd -P)"
    trap cleanup_isolation EXIT
    if [[ "$ARM_TOOLCHAIN" == "dotnet" ]]; then
        STAGED_PRODUCT_JSON="$(python3 "$ARM_ISOLATION" stage "$ARM_REPO_ROOT" \
            "$CALOR_CLI_DLL" "$STAGED_PRODUCT")" || exit 3
        CALOR_CLI_DLL="$STAGED_PRODUCT/tasks/net10.0/calor.dll"
    else
        # A command toolchain has no product; its arm type (shim executable and
        # templates) is staged outside the checkout, which the agent cannot read.
        cp -R "$ARM_TYPE_DIR" "$STAGED_PRODUCT/arm-type"
        ARM_SHIM_EXECUTABLE="$STAGED_PRODUCT/arm-type/${ARM_SHIM_EXECUTABLE#"$ARM_TYPE_DIR/"}"
        STAGED_PRODUCT_JSON="$(jq -cn --arg dir "$STAGED_PRODUCT/arm-type" --arg type "$ARM" \
            --argjson iso "$ARM_TOOLCHAIN_ISOLATION_JSON" '{armType:$type, staged:$dir, toolchain:$iso}')"
    fi
fi

# ---------------------------------------------------------------------------
# Template resolution (A-1.3 per-arm-native, amended by W1). The template comes
# from the arm's own product checkout — EXCEPT for the pre-rows control arm
# (roadmap §4.1), whose registered checkout (the v0.14.3 tag) predates the
# <CalorPermissiveEffects> property: its template is the HARNESS checkout's,
# with __REPO_ROOT__ still bound to the arm's product. result.json records
# templateSource so the provenance is auditable.
# ---------------------------------------------------------------------------
TEMPLATE_SOURCE="arm-repo-root"
TEMPLATE_PATH="$ARM_REPO_ROOT/bench/phase0-agent-native/templates/calor-arm/CalorArm.csproj.template"
if [[ "$CONTROL_ARM_KIND" == "pre-rows" || "$ARM_CONFIG_KEY" == "calor-permissive" || "$ARM_CONFIG_KEY" == "calor-strict" ]]; then
    TEMPLATE_SOURCE="harness"
    TEMPLATE_PATH="$SCRIPT_DIR/templates/calor-arm/CalorArm.csproj.template"
fi
if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
    TEMPLATE_SOURCE="harness-gateway"
    TEMPLATE_PATH="$SCRIPT_DIR/templates/calor-arm/CalorArm.Gateway.csproj.template"
fi
if [[ $ISOLATION -eq 1 ]]; then
    TEMPLATE_SOURCE="staged-product"
    TEMPLATE_PATH="$SCRIPT_DIR/templates/calor-arm/CalorArm.Staged.csproj.template"
fi
render_template() {  # <dest csproj path>
    sed -e "s|__REPO_ROOT__|$ARM_REPO_ROOT|g" \
        -e "s|__STAGED_PRODUCT__|$STAGED_PRODUCT|g" \
        -e "s|__CALOR_PERMISSIVE_EFFECTS__|$PERMISSIVE_EFFECTS|g" \
        "$TEMPLATE_PATH" > "$1"
}

policy_changed() {  # <workspace> <run output>; return 0 means invalid
    [[ $REDESIGNED_POLICY -eq 1 ]] || return 1
    if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
        if [[ ! -s "$2/policy-after.json" ]]; then
            echo "trusted observer did not archive the generated workspace policy"
            return 0
        fi
    elif ! python3 "$HARNESS_CAPTURE" policy-snapshot "$1" > "$2/policy-after.json" 2> "$2/policy-after.err"; then
        echo "generated workspace policy is unreadable: $(cat "$2/policy-after.err")"
        return 0
    fi
    if ! cmp -s "$2/policy-before.json" "$2/policy-after.json"; then
        echo "generated workspace policy/configuration changed during the run"
        return 0
    fi
    return 1
}

# ---------------------------------------------------------------------------
# Arm canary (roadmap §4.1; the #826 C3 lesson — config proves intent, not
# effect). Compiles a three-line program that launders `cw` through the EXACT
# template + product root this arm's workspaces will use, and requires the
# outcome the arm's configuration claims:
#
#   pre-rows arm  -> build SUCCEEDS carrying `warning Calor0410`
#                    (without this the control arm could silently run STRICT
#                    and the epoch would measure nothing — w5-parity-001 again)
#   strict arm    -> build FAILS carrying `error Calor0410`
#
# It also catches the failure that motivated running it on BOTH arms: when the
# task assembly MSBuild loads does not match the arm's Sdk.targets, every
# workspace build fails (MSB4064 "the X parameter is not supported by the
# CompileCalor task" / MSB4063 / MSB4062 "the task could not be loaded"), and
# nothing downstream distinguishes that from an agent that could not finish — a
# whole epoch reports as task failures.
#
# CAUSE ORDER, corrected after review: a genuinely stale or mis-built product is
# the cause; MSBuild worker reuse is NOT. Probed directly (out-of-proc reusable
# workers forced with MSBUILDNOINPROCNODE=1, worker pids pinned across builds,
# the assembly swapped underneath them): the workers RELOAD the on-disk file on
# every build — stale gives MSB4064, swapping a good one in gives Calor0410
# again, same pids throughout. `dotnet build-server shutdown` does end the
# workers, so it is a harmless second thing to try, but it is not the mechanism.
# The earlier claim in this file was wrong: the product at that path really was
# pre-#1124 and the shutdown was coincident with a rebuild.
#
# The harness deliberately does NOT set MSBUILDDISABLENODEREUSE for the agent's
# own builds: those builds are the measurement (feedback latency, iteration
# cadence), and changing how they are executed would change what the epoch
# records. run-ppw-epoch.sh does one `build-server shutdown` before the first
# run instead — outside the measurement.
# Prints the reason and returns 1 when the arm cannot honor its configuration.
# ---------------------------------------------------------------------------
PERMISSIVE_CANARY="$SCRIPT_DIR/templates/calor-arm/permissive-canary.calr"
[[ -z "$ARM_CANARY_FILE" ]] || PERMISSIVE_CANARY="$OUT_DIR/arm-canary/source.calr"
if [[ "$ARM_CONFIG_KEY" == "calor-permissive" || "$ARM_CONFIG_KEY" == "calor-strict" ]]; then
    # Named effects are errors under both redesigned policies. Only an unresolved
    # callback call witnesses the registered strict/permissive distinction.
    PERMISSIVE_CANARY="$SCRIPT_DIR/templates/calor-arm/policy-canary.calr.txt"
fi
if [[ -n "$SYNTAX" && "$ARM_CALOR" == "1" ]]; then
    # The historical canaries are retired syntax (Calor0006/Calor0007 on a 0.30
    # product). The 0.30 canary invokes a `! unknown` callback from a pure public
    # function: strict rejects it with Calor0410, permissive would only warn.
    PERMISSIVE_CANARY="$(jq -r '.canary' <<<"$ACTIVE_SYNTAX_JSON")"
fi
arm_canary() {
    local dir out sdk seen rc=0 expect="$1"
    dir="$(mktemp -d "${TMPDIR:-/tmp}/p0-arm-canary-XXXXXX")" || return 1
    dir="$(cd "$dir" && pwd -P)" || return 1
    # Removed on EVERY path, including the `exit 3` the refusals take (an epoch that
    # refuses 96 times would otherwise leave 96 workspaces behind). The path is expanded
    # HERE, when the trap is set: a single-quoted body would be evaluated after the
    # function returned, when the local `dir` no longer exists (set -u -> unbound).
    trap "rm -rf $(printf '%q' "$dir")" RETURN
    if [[ $REDESIGNED_POLICY -eq 1 ]]; then
        python3 "$HARNESS_CAPTURE" isolate-workspace "$dir"
    fi
    mkdir -p "$dir/src"
    render_template "$dir/src/Src.csproj"
    if [[ $INITIALIZED_WORKSPACE -eq 1 && -z "$SYNTAX" ]]; then
        # New, unregistered arm control; never rewrite the historical canary.
        printf '§M{InitializedArmCanary}\n  §F{Quiet:pub} () -> void\n    §E{}\n    §P "laundered"\n' > "$dir/src/canary.calr"
    else
        cp "$PERMISSIVE_CANARY" "$dir/src/canary.calr"
    fi
    if [[ -n "$ARM_CANARY_FILE" && "$(shasum -a 256 "$dir/src/canary.calr" | cut -d' ' -f1)" != "$ARM_CANARY_SHA256" ]]; then
        echo "INVALID: selected canary snapshot changed before compilation" >&2
        return 1
    fi
    if [[ -n "$SYNTAX" && "$(shasum -a 256 "$dir/src/canary.calr" | cut -d' ' -f1)" != "$(jq -r '.canarySha256' <<<"$ACTIVE_SYNTAX_JSON")" ]]; then
        echo "INVALID: --syntax $SYNTAX canary changed between resolution and compilation" >&2
        return 1
    fi
    sdk="$(cd "$dir/src" && dotnet --version)" || return 1
    require_scoring_sdk "arm canary" "$sdk" || return 1
    out="$(cd "$dir/src" && CALOR_P0_SHIM_OFF=1 DOTNET_CLI_UI_LANGUAGE=en dotnet build --nologo -v q 2>&1)" || rc=$?
    seen="$(grep -oE '(error|warning) Calor[0-9]+' <<<"$out" | sort | uniq -c | tr -s ' \n' ' ' || true)"
    if [[ -z "$seen" && $rc -ne 0 ]]; then
        seen="$(grep -im3 -E '(^|[[:space:]:])error([[:space:]:]|$)' <<<"$out" || true)"
        [[ -n "$seen" ]] || seen="$(sed -n '1,3p' <<<"$out")"
    fi
    seen="${seen:-no Calor diagnostics}"
    # The canary builds through the arm's own Calor.Tasks, so it leaves the same
    # obj/calor/.calor-build-state.json #1094 archives per run — which makes the arm's
    # compilerHash observable BEFORE any agent is invoked. Read here, while $dir lives.
    ARM_CANARY_COMPILER_HASH="$(python3 "$HARNESS_CAPTURE" build-state "$dir/src/obj/calor/.calor-build-state.json" 2>/dev/null | jq -r '.compilerHash // empty')"
    if [[ -n "$ARM_CANARY_FILE" ]]; then
        printf '%s\n' "$out" > "$OUT_DIR/arm-canary/build.log"
        cp "$dir/src/Src.csproj" "$OUT_DIR/arm-canary/Src.csproj"
        if [[ -z "$ARM_CANARY_COMPILER_HASH" ]]; then
            echo "INVALID: selected canary build did not attest its compilerHash (exit $rc; got: $seen)" >&2
            return 1
        fi
        cp "$dir/src/obj/calor/.calor-build-state.json" "$OUT_DIR/arm-canary/calor-build-state.json"
    fi

    # Task-assembly mismatch first: it explains every other symptom. MSB4062 is
    # included so a MISSING/unloadable Calor.Tasks.dll is diagnosed as what it is
    # rather than as "this arm did not reject a laundered effect".
    if grep -qE 'MSB4064|MSB4063|MSB4062' <<<"$out"; then
        echo "INVALID: the Calor.Tasks task assembly MSBuild loaded for this arm does not match its own Sdk.targets (MSB4064/MSB4063/MSB4062). In the order they actually bite:" >&2
        echo "  1. The arm's product is stale, mis-built, or missing. Fix: dotnet build $ARM_REPO_ROOT/src/Calor.Tasks -c Release (and Calor.Compiler, Calor.Runtime). This is the cause; MSBuild workers reload the assembly from disk on every build." >&2
        echo "  2. If a correct rebuild did not clear it: dotnet build-server shutdown, then retry." >&2
        echo "  Either way EVERY workspace build in this arm fails, and without this canary the runs are recorded as task failures rather than as a broken arm. (CALOR_P0_SKIP_ARM_CANARY=1 skips this check for local plumbing work on an unbuilt tree, and only for a --null-agent run into a '-null' output directory.)" >&2
        grep -E 'MSB4064|MSB4063|MSB4062' <<<"$out" | head -2 >&2
        return 1
    fi

    case "$expect" in
        policy-permissive)
            if [[ $rc -ne 0 ]] || grep -q 'error Calor' <<<"$out"; then
                echo "INVALID: permissive policy canary did not build (exit $rc): $seen" >&2
                return 1
            fi
            ARM_CANARY_STATUS="permissive-ok"
            ;;
        permissive)
            if [[ $rc -ne 0 ]] || grep -q 'error Calor0410' <<<"$out" || ! grep -q 'warning Calor0410' <<<"$out"; then
                echo "INVALID: pre-rows control arm — the arm's Calor.Tasks build does not honor <CalorPermissiveEffects> (canary build exit $rc; expected a successful build carrying 'warning Calor0410', got: $seen). The arm would run STRICT; refusing before spend (roadmap §4.1)." >&2
                return 1
            fi
            ARM_CANARY_STATUS="permissive-ok"
            echo "arm canary OK (pre-rows): Calor0410 is a warning under the arm's Calor.Tasks build ($ARM_REPO_ROOT); compilerHash ${ARM_CANARY_COMPILER_HASH:0:12}" >&2
            ;;
        strict)
            if [[ $rc -eq 0 ]] || ! grep -q 'error Calor0410' <<<"$out"; then
                echo "INVALID: strict arm — the arm's Calor.Tasks build did not reject a laundered effect (canary build exit $rc; expected a FAILED build carrying 'error Calor0410', got: $seen). Either the arm is running permissive, or its product is not the one this arm claims; refusing before spend." >&2
                return 1
            fi
            if [[ -n "$SYNTAX" ]] && grep -q 'Calor0411' <<<"$out"; then
                # The 0.30 canary's Console.WriteLine must resolve to `cw`. Calor0411 means
                # the arm's build resolves BCL calls as unknown (e.g. an SDK outside the
                # effect manifest's range), so every workspace build would be degraded.
                echo "INVALID: --syntax $SYNTAX canary — the arm's Calor.Tasks build did not resolve Console.WriteLine (Calor0411 unknown external call; got: $seen). Check the selected .NET SDK against the effect manifest; refusing before spend." >&2
                return 1
            fi
            ARM_CANARY_STATUS="strict-ok"
            echo "arm canary OK (strict): Calor0410 is an error under the arm's Calor.Tasks build ($ARM_REPO_ROOT); compilerHash ${ARM_CANARY_COMPILER_HASH:0:12}" >&2
            ;;
    esac
    return 0
}

# ---------------------------------------------------------------------------
# Config pin check (gates doc §0.2): calor arm must run enforced, strict,
# contract-debug, Z3 present — OR the additive pre-rows control arm (roadmap
# §4.1: permissive true ONLY together with controlArmKind "pre-rows"; every
# other config still exits 3). Admission is harness-capture.py pair-config,
# so the rule has one home and the python tests observe it.
# ---------------------------------------------------------------------------
# A command preflight that prints one JSON object (e.g. toolchain versions, #1828)
# has it recorded in every result.json as `preflight`.
PREFLIGHT_JSON=null
check_pins() {
    if [[ "$ARM_PREFLIGHT_KIND" == "command" ]]; then
        local preflight=() word preflight_out
        while IFS= read -r word; do preflight+=("$word"); done < <(render_command "" "" "" .preflight.command)
        if ! preflight_out="$("${preflight[@]}")"; then
            [[ -z "$preflight_out" ]] || printf '%s\n' "$preflight_out" >&2
            echo "INVALID: arm type $ARM preflight failed: ${preflight[*]}" >&2
            exit 3
        fi
        [[ -z "$preflight_out" ]] || printf '%s\n' "$preflight_out" >&2
        PREFLIGHT_JSON="$(jq -ce 'select(type == "object")' <<<"$preflight_out" 2>/dev/null)" || PREFLIGHT_JSON=null
    fi
    if [[ "$ARM_PREFLIGHT_KIND" == "calor-canary" ]]; then
        if [[ "$(jq -r '.admitted' <<<"$ARM_CONFIG_JSON")" != "true" ]]; then
            echo "INVALID: pair.json arms.$ARM_CONFIG_KEY config violates gates-doc pin: $(jq -r '.reason' <<<"$ARM_CONFIG_JSON")" >&2
            exit 3
        fi
        # Both arms are canaried: the pre-rows arm for the waiver it claims, the
        # strict arm because a task-assembly mismatch fails it identically and
        # nothing downstream would say so.
        #
        # The skip exists for local plumbing work on a tree with no product, and is
        # BOUNDED so it cannot silently produce a paid epoch whose archive is
        # indistinguishable from one where every arm was proven: it is honoured only
        # for a --null-agent run writing into a '-null' output directory, and every
        # run records armCanary in result.json either way.
        if [[ "${CALOR_P0_SKIP_ARM_CANARY:-0}" == "1" ]]; then
            if [[ $NULL_AGENT -ne 1 || "$OUT_DIR" != *-null ]]; then
                echo "INVALID: CALOR_P0_SKIP_ARM_CANARY=1 is only honoured for a --null-agent run into an output directory whose name ends in '-null' (got: null_agent=$NULL_AGENT out=$OUT_DIR). A live or recorded run must prove its arm." >&2
                exit 3
            fi
            ARM_CANARY_STATUS="skipped"
            echo "arm canary SKIPPED (CALOR_P0_SKIP_ARM_CANARY=1, null-agent run into $OUT_DIR); result.json records armCanary=skipped" >&2
        elif [[ "$CONTROL_ARM_KIND" == "permissive" ]]; then
            arm_canary policy-permissive || exit 3
        elif [[ "$CONTROL_ARM_KIND" == "pre-rows" ]]; then
            arm_canary permissive || exit 3
        else
            arm_canary strict || exit 3
        fi
    fi
    # Annex A-1.3 instrumentation item 3: when the epoch declares the verify
    # gate for this arm (CALOR_P0_VERIFY_EXPECTED=1), a run without the gate
    # actually armed is INVALID — the M-G3 build-proof channel would be
    # silently absent (§0.2 semantics). Bidirectional (#826 review M1): a
    # gate armed on an arm that declared verify OFF is equally invalid — it
    # silently drifts the control arm's registered configuration.
    if [[ "${CALOR_P0_VERIFY_EXPECTED:-0}" == "1" && -z "${CALOR_P0_VERIFY_GATE:-}" ]]; then
        echo "INVALID: verify gate expected for this arm but CALOR_P0_VERIFY_GATE is unset (A-1.3 item 3)" >&2
        exit 3
    fi
    if [[ "${CALOR_P0_VERIFY_EXPECTED:-0}" != "1" && -n "${CALOR_P0_VERIFY_GATE:-}" ]]; then
        echo "INVALID: verify gate is armed but this arm's config does not declare it (A-1.3 item 3, control-arm drift)" >&2
        exit 3
    fi
    # #826 review C3: env checks prove intent, not effect. When the gate is
    # expected, require the arm's compiler to actually produce a Calor0712
    # refutation on a known-refuted canary — an armed gate whose solver is
    # silently unavailable (missing libz3 in the Tasks/CLI context) must be
    # caught here, before any spend.
    if [[ "${CALOR_P0_VERIFY_EXPECTED:-0}" == "1" ]]; then
        local canary="$REPO_ROOT/tests/TestData/Verification/Outcomes/refuted-with-binding.calr"
        local canary_out
        # `calor verify` exits NON-ZERO on a refutation, so the exit code is
        # ignored and the verdict is read from the JSON. The match must be the
        # refutation-specific status token — a bare "refuted" matches JSON KEY
        # NAMES ("refuted": 0) even in solver-unavailable output, which would
        # pass a dead solver: the exact inversion this canary exists to catch
        # (#826 re-verification C-new-1).
        canary_out="$(dotnet "$CALOR_CLI_DLL" verify "$canary" --no-cache --format json 2>&1)" || true
        if ! grep -q '"status": "refuted"' <<< "$canary_out"; then
            echo "INVALID: verify-gate canary did not refute — solver ineffective in this arm's compiler context (A-1.3 item 3 / #826 C3)" >&2
            exit 3
        fi
        # The CLI canary proves the CLI/journal channel; the workspace Tasks
        # build binds its own copy of the compiler, so also require the native
        # solver next to the Calor.Tasks.dll the template references (#826
        # re-verification recommendation — closes the Tasks-context gap the
        # Calor0710 warning surfaces but does not invalidate).
        local tasks_dir="$ARM_REPO_ROOT/src/Calor.Tasks/bin/Release/net10.0"
        if [[ -d "$tasks_dir" ]] \
           && ! compgen -G "$tasks_dir/libz3.*" > /dev/null; then
            echo "INVALID: no libz3 native library beside Calor.Tasks.dll — the workspace verify gate would be silently dead (A-1.3 item 3 / #826 C3)" >&2
            exit 3
        fi
    fi
}

# ---------------------------------------------------------------------------
# Workspace materialization. Layout:
#   $ws/src/       agent-visible: fixture + spec.md + arm project file
#   $ws_out/heldout/  harness-only: tests + shim + csproj referencing src
# ---------------------------------------------------------------------------
materialize() {
    local ws="$1" ws_out="$2"
    mkdir -p "$ws/src" "$ws_out/heldout"

    # The starter comes from the arm entry's fixture directory (W1 / §4.1:
    # PP-W-rows' two calor arms start from different programs).
    [[ -d "$STARTER_DIR" ]] || { echo "ERROR: fixture directory missing: $STARTER_DIR (arms.$ARM_CONFIG_KEY.fixture)" >&2; exit 2; }
    cp -R "$STARTER_DIR/." "$ws/src/"
    cp "$SPEC_FILE" "$ws/spec.md"

    if [[ $INITIALIZED_WORKSPACE -eq 1 ]]; then
        [[ ! -e "$ws/src/Src.csproj" ]] || { echo "Refusing to overwrite an existing fixture project" >&2; exit 3; }
        cat > "$ws/src/Src.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
EOF
        render_template "$ws_out/arm-template.csproj"
        local init_exemplar_args=()
        [[ -z "$EXEMPLAR_FILE" ]] || init_exemplar_args=(--exemplar "$EXEMPLAR_FILE")
        python3 "$HARNESS_CAPTURE" initialize-workspace "$ws" "$ws_out" "$ARM_REPO_ROOT" \
            "$ORIGINAL_CLI_DLL" "$ws_out/arm-template.csproj" --timeout "$TIMEOUT_SECS" \
            --ai "$(jq -r .initAi <<<"$AGENT_JSON")" \
            ${init_exemplar_args[@]+"${init_exemplar_args[@]}"}
        # #1651: the server starts through the arm's `calor` wrapper, which journals
        # primer reads and `calor check` iterations for any agent.
        jq --arg wrapper "$SHIM_DIR/calor" '.mcpServers.calor |= (.command=$wrapper | .args=.args[1:])' \
            "$ws_out/mcp-config.json" > "$ws_out/.mcp-config.json"
        mv "$ws_out/.mcp-config.json" "$ws_out/mcp-config.json"
        if [[ $ISOLATION -eq 1 ]]; then
            cp "$ws_out/mcp-config.json" "$ws/mcp-config.json"
        fi
    elif [[ "$ARM_CALOR" == "1" ]]; then
        # Per-arm-native (A-1.3): the TEMPLATE comes from the arm's own product
        # checkout — the control arm's registered configuration includes its
        # template exactly as archived (pre-verify-gate), not main's. The
        # pre-rows exception is documented at render_template.
        render_template "$ws/src/Src.csproj"
        if [[ $SOURCE_ASSEMBLY_ENABLED -eq 1 ]]; then
            python3 "$SOURCE_ASSEMBLY" setup "$PAIR_DIR/pair.json" "$ws/src"
        fi
    elif [[ -n "$DEFINITION_PROJECT" ]]; then
        # #1815: the definition's project file and side files replace the inline
        # project, and packages are restored before the agent starts (the agent's
        # client home shares NUGET_PACKAGES, so its own builds restore offline).
        cp "$DEFINITION_PROJECT" "$ws/src/Src.csproj"
        local side
        while IFS= read -r side; do
            [[ -z "$side" ]] || cp "$side" "$ws/src/$(basename "$side")"
        done < <(jq -r '.sideFiles[]' <<<"$ARM_DEFINITION_JSON")
        if ! (cd "$ws/src" && CALOR_P0_SHIM_OFF=1 DOTNET_CLI_UI_LANGUAGE=en \
              dotnet restore Src.csproj --nologo -v q > "$ws_out/restore.log" 2>&1); then
            echo "INVALID: package restore failed for arm definition $ARM_CONFIG_KEY (see $ws_out/restore.log)" >&2
            exit 3
        fi
    elif [[ "$ARM_PROJECT_KIND" == "file" ]]; then
        # The arm type's workspace project (csharp: active-syntax/arms/csharp/Src.csproj).
        cp "$ARM_PROJECT_FILE" "$ws/src/$(basename "$ARM_PROJECT_FILE")"
    fi
    if [[ -n "$ARM_DEFINITION_JSON" ]]; then
        python3 "$ARM_DEFINITIONS" project-hashes "$ws/src" "$ARM_DEFINITION_JSON" > "$ws_out/.project-start.json"
    fi

    # Held-out project: tests + the arm's shim, outside the agent's workspace.
    # A command grader (#1827) builds its own adapter in heldout/ when it runs.
    if [[ "$ARM_GRADER_KIND" == "xunit-heldout" ]]; then
    cp "$PAIR_DIR"/tests/*.cs "$ws_out/heldout/" 2>/dev/null || true
    cp "$TEST_SHIM" "$ws_out/heldout/TestShim.cs"
    cat > "$ws_out/heldout/HeldOut.csproj" <<EOF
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
    <!-- Reference the built assembly, not the project: keeps the held-out
         build fully decoupled from the agent's workspace builds -->
    <Reference Include="Src">
      <HintPath>$ws/src/bin/Debug/net10.0/Src.dll</HintPath>
    </Reference>
    <Reference Include="Calor.Runtime" Condition="Exists('$ws/src/bin/Debug/net10.0/Calor.Runtime.dll')">
      <HintPath>$ws/src/bin/Debug/net10.0/Calor.Runtime.dll</HintPath>
    </Reference>
  </ItemGroup>
</Project>
EOF
    fi

    # WS5 probe pairs (loop plan D5.1): arm-shared, agent-visible smoke
    # suite, materialized next to src with its own starting-surface shim so
    # it compiles against the starter fixture from iteration zero. Same
    # suite bytes in both arms — the probe's fairness requirement.
    if [[ -d "$PAIR_DIR/smoke" ]]; then
        mkdir -p "$ws/smoke"
        cp "$PAIR_DIR"/smoke/*.cs "$ws/smoke/" 2>/dev/null || true
        cp "$SMOKE_SHIM" "$ws/smoke/SmokeShim.cs"
        cat > "$ws/smoke/Smoke.csproj" <<EOF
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
    <Reference Include="Src">
      <HintPath>$ws/src/bin/Debug/net10.0/Src.dll</HintPath>
    </Reference>
    <Reference Include="Calor.Runtime" Condition="Exists('$ws/src/bin/Debug/net10.0/Calor.Runtime.dll')">
      <HintPath>$ws/src/bin/Debug/net10.0/Calor.Runtime.dll</HintPath>
    </Reference>
  </ItemGroup>
</Project>
EOF
        # Integrity baseline: "arm-shared, not agent-editable" is enforced by
        # (a) the PreToolUse hook below and (b) this hash, re-checked at
        # extract time and surfaced as smokeTampered (review of #810
        # finding 4) — the hook covers the primary agent tools, the hash
        # catches everything else (shell edits, deletion). obj/ and bin/ are
        # excluded: the hash covers smoke SOURCE only — building Smoke.csproj
        # emits obj/**/*.g.cs (GlobalUsings/AssemblyInfo), which would land in
        # the re-check but not this pre-build baseline and spuriously flag
        # smokeTampered on every arm that compiles smoke (ws5-probe-001).
        # Excluding obj/bin does not open a tamper hole: the .NET SDK's
        # DefaultItemExcludes drops obj/ and bin/ from the Compile glob, so a
        # .cs planted there never enters the smoke assembly; the real smoke
        # source lives outside obj/bin and is still hashed.
        find "$ws/smoke" -type f -name '*.cs' -not -path '*/obj/*' -not -path '*/bin/*' -exec shasum {} + | shasum | cut -d' ' -f1 \
            > "$ws_out/.smokehash"
    fi

    # WS5 probe project (review of #810 findings 1+8): the defect probe test
    # compiles against the STARTING public surface (it exercises the
    # defective function, which exists from iteration zero) with its own
    # csproj — decoupled from the held-out project, whose full-surface shim
    # cannot compile until the task's new functions exist. This makes
    # "caught" measure the defect, not task completion.
    if [[ -d "$PAIR_DIR/tests/probe" ]]; then
        mkdir -p "$ws_out/probe"
        cp "$PAIR_DIR"/tests/probe/*.cs "$ws_out/probe/"
        cp "$SMOKE_SHIM" "$ws_out/probe/SmokeShim.cs"
        sed "s|__WS__|$ws|g" > "$ws_out/probe/Probe.csproj" <<'PROBEPROJ'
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
    <Reference Include="Src"><HintPath>__WS__/src/bin/Debug/net10.0/Src.dll</HintPath></Reference>
    <Reference Include="Calor.Runtime" Condition="Exists('__WS__/src/bin/Debug/net10.0/Calor.Runtime.dll')">
      <HintPath>__WS__/src/bin/Debug/net10.0/Calor.Runtime.dll</HintPath>
    </Reference>
  </ItemGroup>
</Project>
PROBEPROJ
    fi

    # .g.cs write-block for the calor arm (gates doc §1) via Claude hook config.
    # With --edit-mechanism mcp-file the same PreToolUse hook additionally
    # blocks direct Edit/Write on .calr files, steering the agent to the calor
    # MCP file tools (arm-constraint enforcement, loop plan D4.2). mcp-node is
    # descoped (Call 1/E1) and gets no enforcement; raw is the no-op default.
    # Probe pairs additionally block edits under the arm-shared smoke suite
    # in BOTH arms — "fixed, not agent-editable" must be enforced, not
    # asserted (review of #810 finding 4); the .smokehash re-check at
    # extract time backstops non-hook edit paths.
    if [[ $INITIALIZED_WORKSPACE -eq 0 && ($NULL_AGENT -eq 0) && ( "$ARM_WRITE_BLOCK_STANDALONE" == "true" || -d "$PAIR_DIR/smoke" ) ]]; then
        mkdir -p "$ws/.claude"
        local calr_block=""
        if [[ "$EDIT_MECHANISM" == "mcp-file" ]]; then
            # NB: this fragment is spliced into a JSON string value below, so
            # the shell double-quotes around \$f must land JSON-escaped (\")
            calr_block="grep -q '\\\\.calr$' <<<\\\"\$f\\\" && { echo 'BLOCKED: this arm requires the calor MCP file tools for .calr edits (edit-mechanism: mcp-file); direct Edit/Write on .calr files is disabled' >&2; exit 2; }; "
        fi
        # The arm type's generated-file write block (calor and csharp: .g.cs),
        # spliced into the JSON string like the fragments below.
        local generated_block=""
        if [[ -n "$ARM_WRITE_BLOCK_PATTERN" ]]; then
            local block_pattern="${ARM_WRITE_BLOCK_PATTERN//\\/\\\\}"
            generated_block="grep -q '$block_pattern' <<<\\\"\$f\\\" && { echo '$ARM_WRITE_BLOCK_MESSAGE' >&2; exit 2; }; "
        fi
        local smoke_block=""
        if [[ -d "$PAIR_DIR/smoke" ]]; then
            smoke_block="grep -q '/smoke/' <<<\\\"\$f\\\" && { echo 'BLOCKED: the smoke suite is harness-provided and arm-shared; it is not agent-editable' >&2; exit 2; }; "
        fi
        cat > "$ws/.claude/settings.json" <<EOF
{
  "hooks": {
    "PreToolUse": [
      {
        "matcher": "Write|Edit",
        "hooks": [
          { "type": "command",
            "command": "f=\$(jq -r '.tool_input.file_path // empty'); ${generated_block}${calr_block}${smoke_block}exit 0" }
        ]
      }
    ]
  }
}
EOF
    fi

    # MCP server registration for the live mcp-file arm (loop plan M3 PR 4):
    # exactly one server, passed via --mcp-config + --strict-mcp-config so
    # user-level MCP config cannot bleed into the arm. claude runs from
    # $ws/src, so the server's working directory — calor_file_write's
    # no-session write-confinement root — is the task tree itself. Write
    # telemetry (M-L2) and reject payloads (M-L4/D4.6) land in the run's out
    # dir via the env the server is started with.
    # Built with jq (not a heredoc) so paths are JSON-escaped, and the write
    # root is pinned via --root rather than trusting the client to spawn the
    # server with a particular CWD (review of #799 item 1): a wrong implicit
    # root would silently reject every task-tree write and fabricate the
    # guaranteed-failure data the old gate existed to prevent.
    # NB: --root also puts the workspace path in the server's ARGV, which is
    # what lets kill_agent_tree's pattern escalation reach an orphaned server
    # (pkill -f matches command lines, not env) — do not move it to env-only.
    if [[ "$ARM_CALOR" == "1" && "$EDIT_MECHANISM" == "mcp-file" && $NULL_AGENT -eq 0 ]]; then
        jq -n --arg dll "$CALOR_CLI_DLL" --arg root "$ws/src" \
              --arg log "$ws_out/mcp-writes.jsonl" --arg rej "$ws_out/rejects" \
            '{mcpServers: {calor: {
                command: "dotnet",
                args: [$dll, "mcp", "--stdio", "--root", $root],
                env: {CALOR_MCP_WRITE_LOG: $log, CALOR_MCP_REJECT_DIR: $rej}}}}' \
            > "$ws_out/mcp-config.json"
        if [[ $ISOLATION -eq 1 ]]; then
            jq --arg log "$ws/mcp-writes.jsonl" --arg rej "$ws/rejects" \
                '.mcpServers.calor.env={CALOR_MCP_WRITE_LOG:$log,CALOR_MCP_REJECT_DIR:$rej}' \
                "$ws_out/mcp-config.json" > "$ws/mcp-config.json"
        fi
    fi

    # Baseline src-tree hash (mirrors the shim's computation): without it the
    # first observed build always compares against "none" and journals a
    # phantom edited:true iteration even when the agent has changed nothing.
    local base_hash
    base_hash=$(find_sources "$ws/src" -exec shasum {} + 2>/dev/null | shasum | cut -d' ' -f1)
    [[ -n "$PPW_GATEWAY_CLIENT" ]] || echo "$base_hash" > "$ws_out/.lasthash"
    # Iteration counter (v2 telemetry): 1-based ordinal among edited
    # invocations, persisted next to .lasthash so the shim can resume it.
    [[ -n "$PPW_GATEWAY_CLIENT" ]] || echo 0 > "$ws_out/.itercount"
    # Previous-iteration .calr snapshot for edit_target_ids attribution:
    # seeded from the starter fixture so the first edited build diffs against
    # the state the agent actually started from.
    [[ -n "$PPW_GATEWAY_CLIENT" ]] || rm -rf "$ws_out/.prev-src"
    [[ -n "$PPW_GATEWAY_CLIENT" ]] || mkdir -p "$ws_out/.prev-src"
    # (portable relative-path copy: BSD cp has no --parents)
    [[ -n "$PPW_GATEWAY_CLIENT" ]] || (cd "$ws/src" && find . -name '*.calr' -not -path '*/obj/*' -not -path '*/bin/*' | while IFS= read -r f; do
        mkdir -p "$ws_out/.prev-src/$(dirname "$f")"; cp "$f" "$ws_out/.prev-src/$f"; done)
    # Starter source manifest for item-9 habit attribution: the first observed
    # check diffs against the exact .calr bytes the agent started from. A run
    # archived without it reports habit events as unknown, never zero.
    if [[ -z "$PPW_GATEWAY_CLIENT" && "$ARM_CALOR" == "1" ]]; then
        python3 "$OBSERVER_DIAGNOSTICS" snapshot-baseline "$ws/src" "$ws_out" > /dev/null
    fi
}

# ---------------------------------------------------------------------------
# dotnet shim: journals build/test invocations as loop-telemetry/4 records
# (loop plan D4.2, schema: loop-telemetry.schema.json), detects edits via
# src-tree hash, and runs the held-out suite silently after each build/test.
# ---------------------------------------------------------------------------
write_shim() {
    local ws="$1" ws_out="$2" shim_dir="$3" run_idx="$4"
    source_predicate
    if [[ "$ARM_TOOLCHAIN" != "dotnet" ]]; then
        write_command_shim "$@"
        return
    fi
    local grader_words=""
    if [[ "$ARM_GRADER_KIND" == "command" ]]; then
        grader_words="$(render_command "$ws/src" "$ws_out/heldout" "$ws_out/.ho_last.json" .grader.command \
            | while IFS= read -r word; do printf '%q ' "$word"; done)"
    fi
    local real_dotnet
    real_dotnet="$(command -v dotnet)"
    mkdir -p "$shim_dir"
    if [[ $INITIALIZED_WORKSPACE -eq 1 ]]; then
        { printf '#!%s\n' "$(command -v python3)"; tail -n +2 "$SCRIPT_DIR/calor-wrapper.py"; } > "$shim_dir/calor"
        jq -n --arg dotnet "$real_dotnet" --arg compiler "$CALOR_CLI_DLL" \
              --arg journal "$ws_out/calor-journal.jsonl" --arg shim "$shim_dir/dotnet" \
            '{dotnet:$dotnet, compiler:$compiler, journal:$journal, observe:{exec:$shim}}' \
            > "$shim_dir/calor-wrapper.json"
        chmod +x "$shim_dir/calor"
    fi
    cat > "$shim_dir/dotnet" <<EOF
#!/usr/bin/env bash
set -uo pipefail
run_dotnet() {
  if [[ -n "$PPW_GATEWAY_CLIENT" && "\${1:-}" == "test" ]]; then
    PPW_REAL_DOTNET="$real_dotnet" python3 "$SCRIPT_DIR/ppw-test-host.py" "\$@"
  else
    "$real_dotnet" "\$@"
  fi
}
if [[ "\${CALOR_P0_SHIM_OFF:-0}" == "1" ]]; then run_dotnet "\$@"; exit \$?; fi

# Portable millisecond clock: BSD date has no %N (the harness runs on macOS
# AND Linux), so prefer perl/python3 and degrade to whole seconds last.
now_ms() {
  if command -v perl >/dev/null 2>&1; then
    perl -MTime::HiRes=time -e 'printf("%d", time()*1000)'
  elif command -v python3 >/dev/null 2>&1; then
    python3 -c 'import time,sys;sys.stdout.write(str(int(time.time()*1000)))'
  else
    echo \$(( \$(date +%s) * 1000 ))
  fi
}

if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
  t0=\$(now_ms)
  run_dotnet "\$@"; rc=\$?
  lat=\$(( \$(now_ms) - t0 )); [[ \$lat -lt 0 ]] && lat=0
  case "\${1:-}" in
    build|test|run)
      python3 "$SCRIPT_DIR/ppw-run-observer.py" observe --url "\$PPW_OBSERVER_URL" \
        --command "\$1" --exit-code "\$rc" --feedback-latency-ms "\$lat" >/dev/null || exit 2
      ;;
  esac
  exit \$rc
fi

ts_iso="\$(date -u +%Y-%m-%dT%H:%M:%SZ)"
t0=\$(now_ms)
if [[ "$ISOLATION" == "1" || "\${CALOR_P0_OBSERVED:-0}" == "1" ]]; then
  # This copy runs only in the trusted observer, never in the agent process tree,
  # or for an observation the calor wrapper already timed (calor check, #1651).
  rc="\$2"; lat="\$3"; ts_iso="\$4"
else
  run_dotnet "\$@"; rc=\$?
  lat=\$(( \$(now_ms) - t0 )); [[ \$lat -lt 0 ]] && lat=0
fi
# feedback_latency_ms is stamped HERE — the moment the agent-visible dotnet
# returns. Everything below (silent src rebuild, held-out suite, envelope
# capture, id attribution) is harness observation the agent never sees in this
# invocation's output, and the held-out cost is arm-asymmetric (the calor arm
# build drives the full Calor.Tasks pipeline) — including it would bias the
# latency comparison (review of #758 item 2; CLAUDE.md benchmark-fairness).
case "\${1:-}" in
  build|test|run|check)
    # Serialize the telemetry section: .lasthash/.itercount are read-modify-
    # write and journal.jsonl is appended — concurrent dotnet invocations
    # would corrupt iteration ordinals (review of #758 minor 2). mkdir is the
    # portable atomic lock. Never read or replace another observation's receipt.
    lock_tries=0
    while ! mkdir "$ws_out/.telemetry.lock" 2>/dev/null; do
      lock_tries=\$((lock_tries+1))
      if [[ \$lock_tries -gt 1200 ]]; then echo "Timed out waiting for the telemetry writer" >&2; exit 2; fi
      sleep 0.05
    done
    trap 'rmdir "$ws_out/.telemetry.lock" 2>/dev/null || true' EXIT

    # bin/obj are excluded: generated outputs (e.g. the calor arm's obj/calor/
    # *.g.cs) would otherwise flip the hash on the first build and journal a
    # phantom edited:true iteration with zero agent edits
    hash=\$(find "$ws/src" -type f $SOURCE_FIND_PREDICATE -exec shasum {} + 2>/dev/null | shasum | cut -d' ' -f1)
    prev=\$(cat "$ws_out/.lasthash" 2>/dev/null || echo none)
    edited=\$([[ "\$hash" != "\$prev" ]] && echo true || echo false)
    echo "\$hash" > "$ws_out/.lasthash"

    # iteration: 1-based ordinal among edited invocations (counter persisted
    # next to .lasthash); JSON null for unedited observations (gates doc §2)
    iteration=null
    if [[ "\$edited" == "true" ]]; then
      iteration=\$(( \$(cat "$ws_out/.itercount" 2>/dev/null || echo 0) + 1 ))
      echo "\$iteration" > "$ws_out/.itercount"
    fi

    # Optional src-tree snapshot keyed by src_tree_hash (reject-replay, D4.6).
    # Off by default; enabled with CALOR_LOOP_SNAPSHOTS=1.
    if [[ "\${CALOR_LOOP_SNAPSHOTS:-0}" == "1" && ! -d "$ws_out/snapshots/\$hash" ]]; then
      mkdir -p "$ws_out/snapshots"
      cp -R "$ws/src" "$ws_out/snapshots/.tmp-\$hash" 2>/dev/null || true
      find "$ws_out/snapshots/.tmp-\$hash" -type d \\( -name bin -o -name obj \\) -prune -exec rm -rf {} + 2>/dev/null || true
      mv "$ws_out/snapshots/.tmp-\$hash" "$ws_out/snapshots/\$hash" 2>/dev/null || true
    fi

    ho_pass=0; ho_fail=$HELDOUT_TEST_COUNT
    # Fresh, decoupled src build; only if it succeeds is the dll current and
    # the held-out result meaningful (non-compiling state = all failing)
    mkdir -p "$ws_out/build-logs" || exit 2
    build_log="$ws_out/build-logs/\$hash.txt"
    [[ ! -e "\$build_log" ]] || build_log="$ws_out/.repeat-build.txt"
    if CALOR_P0_SHIM_OFF=1 "$real_dotnet" build "$ws/src/Src.csproj" --nologo -v q > "\$build_log" 2>&1; then
      if [[ "$ARM_GRADER_KIND" == "command" ]]; then
        rm -f "$ws_out/.ho_last.json"
        if CALOR_P0_SHIM_OFF=1 $grader_words > "$ws_out/.grader_last.log" 2>&1 \\
           && jq -e '(.passed|type)=="number" and (.failed|type)=="number"' "$ws_out/.ho_last.json" >/dev/null 2>&1; then
          ho_pass=\$(jq -r .passed "$ws_out/.ho_last.json"); ho_fail=\$(jq -r .failed "$ws_out/.ho_last.json")
        fi
      elif CALOR_P0_SHIM_OFF=1 run_dotnet test "$ws_out/heldout/HeldOut.csproj" --nologo -v q > "$ws_out/.ho_last.txt" 2>&1; then
        ho_fail=0
        ho_pass=\$(grep -oE 'Passed:[[:space:]]+[0-9]+' "$ws_out/.ho_last.txt" | grep -oE '[0-9]+' | head -1 || echo 0)
      else
        ho_fail=\$(grep -oE 'Failed:[[:space:]]+[0-9]+' "$ws_out/.ho_last.txt" | grep -oE '[0-9]+' | head -1 || echo $HELDOUT_TEST_COUNT)
        ho_pass=\$(grep -oE 'Passed:[[:space:]]+[0-9]+' "$ws_out/.ho_last.txt" | grep -oE '[0-9]+' | head -1 || echo 0)
      fi
    fi

    build_fields=\$(python3 "$OBSERVER_DIAGNOSTICS" build-log "\$build_log" --source-root "$ws/src") || exit 2
    compiler_fields='{"diagnostics":[],"diagnostics_truncated":false,"envelope_valid":null,"edit_target_ids":[]}'
    if [[ "$ARM_CALOR" == "1" && -n "$CALOR_CLI_DLL" ]]; then
      flags=()
      [[ "\$edited" == "true" ]] && flags+=(--edited)
      [[ "$SOURCE_ASSEMBLY_ENABLED" == "1" ]] && flags+=(--assembled)
      [[ "$REDESIGNED_POLICY" == "1" && "$PERMISSIVE_EFFECTS" == "true" ]] && flags+=(--permissive)
      [[ -n "\${CALOR_P0_VERIFY_GATE:-}" ]] && flags+=(--verify)
      compiler_fields=\$(CALOR_P0_SHIM_OFF=1 python3 "$OBSERVER_DIAGNOSTICS" observe-calor \\
        "$ws/src" "$ws_out" "\$hash" "$real_dotnet" "$CALOR_CLI_DLL" \${flags[@]+"\${flags[@]}"}) || exit 2
    fi

    # apply_verdict / rejected_edit: reserved for the WS2 transactional apply
    # path — always null in the baseline harness (schema doc).
    jq -cn \\
      --arg ts "\$ts_iso" --arg pair "$PAIR_ID" --arg armlabel "$ARM_LABEL" \\
      --argjson run $run_idx --arg cmd "\${1}" --argjson exit "\$rc" \\
      --argjson edited "\$edited" --argjson iteration "\$iteration" \\
      --argjson lat "\$lat" --argjson hp "\$ho_pass" --argjson hf "\$ho_fail" \\
      --arg hash "\$hash" --arg mech "$EDIT_MECHANISM" \\
      --argjson compiler "\$compiler_fields" --argjson build "\$build_fields" \\
      '{schema:"loop-telemetry/4", ts:\$ts, pair:\$pair, arm:\$armlabel,
        run:\$run, iteration:\$iteration, cmd:\$cmd, exit:\$exit,
        edited:\$edited, feedback_latency_ms:\$lat,
        heldout_pass:\$hp, heldout_fail:\$hf, src_tree_hash:\$hash,
        edit_mechanism:\$mech, apply_verdict:null, rejected_edit:null} + \$compiler + \$build' \\
      >> "$ws_out/journal.jsonl" || exit 2
    ;;
esac
[[ "$ISOLATION" == "0" && "\${CALOR_P0_OBSERVED:-0}" != "1" ]] || exit 0
exit \$rc
EOF
    chmod +x "$shim_dir/dotnet"
}

# Iteration shim for a command toolchain (#1827): the arm type's shim.tool on PATH
# wraps its shim.executable, journals the declared subcommands as build/test/run
# loop-telemetry/4 records, and after each one rebuilds the workspace with
# build.command and runs the command grader silently, as the dotnet shim does
# with dotnet build and the held-out suite.
write_command_shim() {
    local ws="$1" ws_out="$2" shim_dir="$3" run_idx="$4" cmd sub cases=""
    local real build grader
    real="$ARM_SHIM_EXECUTABLE"
    build="$(printf '%q ' "${ARM_BUILD_CMD[@]}")"
    grader="$(render_command "$ws/src" "$ws_out/heldout" "$ws_out/.ho_last.json" .grader.command \
        | while IFS= read -r word; do printf '%q ' "$word"; done)"
    while IFS= read -r cmd; do
        while IFS= read -r sub; do
            cases+="  $(printf '%q' "$sub")) journal_cmd=$cmd ;;"$'\n'
        done < <(arm_type ".shim.count[\"$cmd\"][]")
    done < <(arm_type '.shim.count | keys[]')
    mkdir -p "$shim_dir" "$ws_out/heldout"
    cat > "$shim_dir/$ARM_SHIM_TOOL" <<EOF
#!/usr/bin/env bash
set -uo pipefail
if [[ "\${CALOR_P0_SHIM_OFF:-0}" == "1" ]]; then exec $(printf '%q' "$real") "\$@"; fi
now_ms() { python3 -c 'import time,sys;sys.stdout.write(str(int(time.time()*1000)))'; }
journal_cmd=""
if [[ "$ISOLATION" == "1" || "\${CALOR_P0_OBSERVED:-0}" == "1" ]]; then
  # The trusted observer's copy: the agent-side shim already ran the tool and
  # posted (journal cmd, exit, latency, timestamp).
  journal_cmd="\$1"; rc="\$2"; lat="\$3"; ts_iso="\$4"
else
  ts_iso="\$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  t0=\$(now_ms)
  $(printf '%q' "$real") "\$@"; rc=\$?
  lat=\$(( \$(now_ms) - t0 )); [[ \$lat -lt 0 ]] && lat=0
  case "\${1:-}" in
$cases  *) ;;
  esac
fi
[[ -n "\$journal_cmd" ]] || exit \$rc
lock_tries=0
while ! mkdir "$ws_out/.telemetry.lock" 2>/dev/null; do
  lock_tries=\$((lock_tries+1))
  if [[ \$lock_tries -gt 1200 ]]; then echo "Timed out waiting for the telemetry writer" >&2; exit 2; fi
  sleep 0.05
done
trap 'rmdir "$ws_out/.telemetry.lock" 2>/dev/null || true' EXIT
hash=\$(find "$ws/src" -type f $SOURCE_FIND_PREDICATE -exec shasum {} + 2>/dev/null | shasum | cut -d' ' -f1)
prev=\$(cat "$ws_out/.lasthash" 2>/dev/null || echo none)
edited=\$([[ "\$hash" != "\$prev" ]] && echo true || echo false)
echo "\$hash" > "$ws_out/.lasthash"
iteration=null
if [[ "\$edited" == "true" ]]; then
  iteration=\$(( \$(cat "$ws_out/.itercount" 2>/dev/null || echo 0) + 1 ))
  echo "\$iteration" > "$ws_out/.itercount"
fi
ho_pass=0; ho_fail=$HELDOUT_TEST_COUNT
mkdir -p "$ws_out/build-logs" || exit 2
build_log="$ws_out/build-logs/\$hash.txt"
[[ ! -e "\$build_log" ]] || build_log="$ws_out/.repeat-build.txt"
if (cd "$ws/src" && CALOR_P0_SHIM_OFF=1 PATH="$shim_dir:\$PATH" $build) > "\$build_log" 2>&1; then
  rm -f "$ws_out/.ho_last.json"
  if CALOR_P0_SHIM_OFF=1 $grader > "$ws_out/.grader_last.log" 2>&1 \\
     && jq -e '(.passed|type)=="number" and (.failed|type)=="number"' "$ws_out/.ho_last.json" >/dev/null 2>&1; then
    ho_pass=\$(jq -r .passed "$ws_out/.ho_last.json"); ho_fail=\$(jq -r .failed "$ws_out/.ho_last.json")
  fi
fi
build_fields=\$(python3 "$OBSERVER_DIAGNOSTICS" build-log "\$build_log" --source-root "$ws/src") || exit 2
compiler_fields='{"diagnostics":[],"diagnostics_truncated":false,"envelope_valid":null,"edit_target_ids":[]}'
jq -cn \\
  --arg ts "\$ts_iso" --arg pair "$PAIR_ID" --arg armlabel "$ARM_LABEL" \\
  --argjson run $run_idx --arg cmd "\$journal_cmd" --argjson exit "\$rc" \\
  --argjson edited "\$edited" --argjson iteration "\$iteration" \\
  --argjson lat "\$lat" --argjson hp "\$ho_pass" --argjson hf "\$ho_fail" \\
  --arg hash "\$hash" --arg mech "$EDIT_MECHANISM" \\
  --argjson compiler "\$compiler_fields" --argjson build "\$build_fields" \\
  '{schema:"loop-telemetry/4", ts:\$ts, pair:\$pair, arm:\$armlabel,
    run:\$run, iteration:\$iteration, cmd:\$cmd, exit:\$exit,
    edited:\$edited, feedback_latency_ms:\$lat,
    heldout_pass:\$hp, heldout_fail:\$hf, src_tree_hash:\$hash,
    edit_mechanism:\$mech, apply_verdict:null, rejected_edit:null} + \$compiler + \$build' \\
  >> "$ws_out/journal.jsonl" || exit 2
[[ "$ISOLATION" == "0" && "\${CALOR_P0_OBSERVED:-0}" != "1" ]] || exit 0
exit \$rc
EOF
    chmod +x "$shim_dir/$ARM_SHIM_TOOL"
}

start_observer() {
    local ws="$1" out="$2" shim="$3" run="$4" i observed="dotnet"
    write_shim "$ws" "$out" "$out/.observer" "$run"
    [[ "$ARM_TOOLCHAIN" == "dotnet" ]] || observed="$ARM_SHIM_TOOL"
    python3 "$ARM_ISOLATION" observe "$out/.observer/$observed" \
        "$out/.observer/port" "$out/.observer/errors" > "$out/.observer/server.log" 2>&1 &
    OBSERVER_PID=$!
    for (( i=0; i<100; i++ )); do
        [[ ! -s "$out/.observer/port" ]] || break
        kill -0 "$OBSERVER_PID" 2>/dev/null || { echo "Observer failed to start" >&2; exit 3; }
        sleep 0.05
    done
    [[ -s "$out/.observer/port" ]] || { echo "Observer startup timed out" >&2; exit 3; }
    if [[ "$ARM_TOOLCHAIN" == "dotnet" ]]; then
        local wrapper_args=()
        [[ $INITIALIZED_WORKSPACE -eq 0 ]] || wrapper_args=(--calor-wrapper "$SCRIPT_DIR/calor-wrapper.py")
        python3 "$ARM_ISOLATION" shim "$shim" "$(command -v dotnet)" \
            "$CALOR_CLI_DLL" "$(cat "$out/.observer/port")" ${wrapper_args[@]+"${wrapper_args[@]}"}
        [[ "$ARM_CALOR" == "1" ]] || rm -f "$shim/calor"
    else
        python3 "$ARM_ISOLATION" tool-shim "$shim" "$ARM_SHIM_TOOL" "$ARM_SHIM_EXECUTABLE" \
            "$(arm_type -c .shim.count)" "$(cat "$out/.observer/port")"
    fi
    python3 "$ARM_ISOLATION" environment "$ws" "$shim" \
        | jq -c --argjson add "$(jq -c '.env // {}' <<<"$ARM_TOOLCHAIN_ISOLATION_JSON")" '. + $add' \
        > "$out/agent-environment.json"
}

visible_build() {
    local ws="$1" out="$2" shim="$3"
    if [[ $ISOLATION -eq 1 ]]; then
        local sandbox_args=()
        [[ ! -f "$out/sandbox.sb" ]] || sandbox_args=(--sandbox-output "$out")
        (cd "$ws/src" && python3 "$ARM_ISOLATION" exec ${sandbox_args[@]+"${sandbox_args[@]}"} "$out/agent-environment.json" \
            -- "$shim/${ARM_BUILD_CMD[0]}" "${ARM_BUILD_CMD[@]:1}")
    else
        (cd "$ws/src" && PATH="$shim:$PATH" "${ARM_BUILD_CMD[@]}")
    fi
}

check_isolation() {
    local ws="$1" out="$2" shim="$3" scrub='{"hits":[],"skipped":true}' reason="" mode=off attempts='[]' denials
    if [[ $ISOLATION -eq 1 ]]; then
        mode=null-agent
        [[ ! -f "$out/sandbox.sb" ]] || mode=seatbelt
        scrub="$(python3 "$ARM_ISOLATION" scrub "$ws" "$shim" "$out/prompt.txt" \
            "$out/agent-environment.json" "$REPO_ROOT" "$ARM_REPO_ROOT")" || return 2
        [[ "$(jq '.hits | length' <<<"$scrub")" == 0 ]] || reason=checkout-path
        [[ ! -s "$out/.observer/errors" && ! -f "$shim/observation-failed" ]] || reason=observer-failed
        if [[ "$ARM_CALOR" == "1" && -s "$out/calor-build-state.json" && -n "$ARM_CANARY_COMPILER_HASH" ]]; then
            [[ "$(jq -r '.compilerHash' "$out/calor-build-state.json")" == "$ARM_CANARY_COMPILER_HASH" ]] \
                || reason=compiler-hash
        fi
    fi
    attempts="$(python3 "$ARM_ISOLATION" attempts "$out")" || { attempts='[]'; reason=outside-attempt-log; }
    # A literal that names no existing file (a sed script, a C# string) was not read.
    # --heuristic-outside-read flag (#1811): only a successful read of an existing outside
    # path invalidates; an absent or unknowable target is listed in flaggedOutsideReads.
    local verdict flagged='[]'
    denials="$(python3 "$ARM_ISOLATION" denials "$out")" || \
        denials='{"status":"unavailable","reason":"denial-log command failed","entries":[]}'
    printf '%s' "$attempts" > "$out/.outside-attempts.json"
    printf '%s' "$denials" > "$out/.denials.json"
    verdict="$(python3 "$ARM_ISOLATION" outside-verdict "$out/.outside-attempts.json" \
        --mode "$HEURISTIC_OUTSIDE_READ" --denials-json "$out/.denials.json")" \
        || { verdict='{"invalid":true,"flagged":[]}'; reason=outside-attempt-log; }
    rm -f "$out/.outside-attempts.json" "$out/.denials.json"
    [[ "$(jq -r .invalid <<<"$verdict")" != "true" ]] || reason="$(jq -r '.reason // "outside-read"' <<<"$verdict")"
    flagged="$(jq -c .flagged <<<"$verdict")"
    ISOLATION_JSON="$(jq -n --arg mode "$mode" --arg platform "$(uname -s)" \
        --argjson staged "$STAGED_PRODUCT_JSON" --argjson scrub "$scrub" --arg reason "$reason" \
        --argjson canary "$ISOLATION_CANARY_JSON" --argjson attempts "$attempts" --argjson denials "$denials" \
        --arg heuristic "$HEURISTIC_OUTSIDE_READ" --argjson flagged "$flagged" \
        '{mode:$mode,platform:$platform,stagedProduct:$staged,pathScrub:$scrub,
          heuristicOutsideRead:$heuristic,flaggedOutsideReads:$flagged,
          platformDecision:"macOS implementation; run registration and authorisation are external",
          canary:$canary,outsideAttempts:$attempts,sandboxDenials:$denials,
          deniedAttempts:([$attempts[] | select(.failed==true)] | length),
          invalidReason:(if $reason=="" then null else $reason end)}')"
    printf '%s\n' "$ISOLATION_JSON" > "$out/isolation.json"
}

# #1815: the definition behind a non-pair.json arm key, with the SHA-256 of the
# workspace project and side files at the start and at declared-done.
append_arm_definition() {
    [[ -n "$ARM_DEFINITION_JSON" ]] || return 0
    local start=null done=null
    [[ ! -s "$1/.project-start.json" ]] || start="$(cat "$1/.project-start.json")"
    [[ ! -s "$1/.project-done.json" ]] || done="$(cat "$1/.project-done.json")"
    jq --argjson d "$ARM_DEFINITION_JSON" --argjson start "$start" --argjson done "$done" \
        '. + {armDefinition: ($d | {key, label, language, fixtures, definition, definitionSha256,
              projectSha256, sideFilesSha256, catchChannels, binding, overlay})
              + {projectFiles: {start: $start, declaredDone: $done}}}' \
        "$1/result.json" > "$1/.definition-result.json"
    mv "$1/.definition-result.json" "$1/result.json"
}

append_isolation() {
    [[ -z "${ARM_DEFINITION_JSON:-}" ]] || append_arm_definition "$1"
    jq --arg sdk "$SCORING_SDK" --argjson isolation "$ISOLATION_JSON" --argjson preflight "${PREFLIGHT_JSON:-null}" \
        '. + {sdkVersion:(if $sdk == "" then null else $sdk end),isolation:$isolation}
           + (if $preflight == null then {} else {preflight:$preflight} end)' \
        "$1/result.json" > "$1/.isolation-result.json"
    mv "$1/.isolation-result.json" "$1/result.json"
}

# ---------------------------------------------------------------------------
# Agent invocation (or null-agent reference-solution application)
# ---------------------------------------------------------------------------
# Kill an agent process and everything under it, with verification.
# $1 = root pid (the agent subshell, a process-group leader under set -m);
# $2 = the run's workspace dir — a mktemp path unique to this run;
# $3 (optional) = the run's out dir, equally unique.
# The pattern escalation matches ARGV, not env (pkill/pgrep -f semantics —
# review of #800 item 1): it reaches the MCP server only because the server
# registration passes the workspace root on the command line
# (`mcp --stdio --root $ws/src` — see the jq config block), and reaches the
# shim wrapper via its $ws_out/.shim path. If either stops being
# argv-visible, this fallback silently loses that process — keep them
# coupled.
kill_agent_tree() {
    local root="$1" ws_path="$2" out_path="${3:-}"
    # Collect descendants BEFORE killing: killing the root first would
    # reparent children to init and lose them.
    local all="" frontier="$root" next p depth
    for depth in 1 2 3 4 5 6; do
        next=""
        for p in $frontier; do
            next+=" $(pgrep -P "$p" 2>/dev/null || true)"
        done
        next="$(echo "$next" | tr -s ' ' | sed 's/^ //')"
        [[ -z "$next" ]] && break
        all+=" $next"
        frontier="$next"
    done

    kill -9 -- "-$root" 2>/dev/null || echo "watchdog: pgid kill for -$root failed" >&2
    # shellcheck disable=SC2086 — pid lists are intentionally word-split
    kill -9 $root $all 2>/dev/null || true

    sleep 1
    if kill -0 "$root" 2>/dev/null || pgrep -f "$ws_path" >/dev/null 2>&1 \
        || { [[ -n "$out_path" ]] && pgrep -f "$out_path" >/dev/null 2>&1; }; then
        echo "watchdog: survivors detected after tree kill; pattern-killing processes matching $ws_path" >&2
        pkill -9 -f "$ws_path" 2>/dev/null || true
        [[ -n "$out_path" ]] && pkill -9 -f "$out_path" 2>/dev/null || true
    fi
}

gateway_group_live() {
    local pgid="$1"
    /bin/ps -axo pgid=,stat= | awk -v pgid="$pgid" \
        '$1 == pgid && $2 !~ /^Z/ { found=1 } END { exit(found ? 0 : 1) }'
}

terminate_gateway_group() {
    local pgid="$1" attempt
    kill -TERM -- "-$pgid" 2>/dev/null || return 0
    for attempt in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
        gateway_group_live "$pgid" || return 0
        sleep 0.1
    done
    kill -KILL -- "-$pgid" 2>/dev/null || true
    for attempt in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
        gateway_group_live "$pgid" || return 0
        sleep 0.1
    done
    echo "gateway: descendant process group -$pgid survived termination" >&2
    return 1
}

# A non-Claude agent (#1651): the driver builds the argument list, a disposable
# client home keeps user-level MCP servers and instructions out, the raw output is
# archived (sanitised) as agent-raw.jsonl and normalised into the transcript.jsonl
# and agent.json the rest of the harness reads. Subscription admission fails closed.
run_driver_agent() {
    local ws="$1" ws_out="$2" shim_dir="$3" rc=0 model_env model line
    local argv=() env_args=() driver_args=()
    local admit_env=()
    while IFS= read -r -d '' line; do admit_env+=("$line"); done < <(
        python3 "$AGENT_DRIVERS" environment "$AGENT" "$AGENT_CONFIG_DIR" --workspace "$ws" \
            | jq -j 'to_entries[] | "\(.key)=\(.value)" + "\u0000"')
    env ${admit_env[@]+"${admit_env[@]}"} python3 "$AGENT_DRIVERS" admit "$AGENT" > "$ws_out/client-admission.json" \
        || { echo "INVALID: $AGENT subscription admission refused; no agent was started" >&2; exit 3; }
    model_env="$(jq -r .modelEnv <<<"$AGENT_JSON")"
    model="${!model_env:-}"
    [[ -z "$model" ]] || driver_args+=(--model "$model")
    local effort_env effort
    effort_env="$(jq -r '.effortEnv // empty' <<<"$AGENT_JSON")"
    effort=""; [[ -z "$effort_env" ]] || effort="${!effort_env:-}"
    [[ -z "$effort" ]] || driver_args+=(--effort "$effort")
    [[ ! -f "$ws_out/mcp-config.json" ]] || driver_args+=(--mcp-config "$ws_out/mcp-config.json")
    [[ "$AGENT" != "copilot" ]] || driver_args+=(--usage-file "$ws_out/client-usage.json")
    [[ $ISOLATION -eq 0 ]] || driver_args+=(--isolated)
    while IFS= read -r -d '' line; do argv+=("$line"); done < <(
        python3 "$AGENT_DRIVERS" argv "$AGENT" --prompt-file "$ws_out/prompt.txt" \
            ${driver_args[@]+"${driver_args[@]}"} | jq -j '.[] | . + "\u0000"')
    [[ ${#argv[@]} -gt 0 ]] || { echo "INVALID: $AGENT driver built no invocation" >&2; exit 3; }
    printf '%s\n' "${argv[@]:0:${#argv[@]}-1}" > "$ws_out/client-argv.txt"
    if [[ $ISOLATION -eq 0 ]]; then
        env_args=(${admit_env[@]+"${admit_env[@]}"})
    else
        # Inside Seatbelt: the prepared agent environment (disposable HOME, shim PATH,
        # the dedicated client config) and the resolved client.
        argv[0]="$(jq -r .client <<<"$AGENT_ISOLATION_JSON")"
    fi
    local timeout_args=()
    if command -v timeout >/dev/null 2>&1; then timeout_args=(timeout -k 10 "$TIMEOUT_SECS")
    elif command -v gtimeout >/dev/null 2>&1; then timeout_args=(gtimeout -k 10 "$TIMEOUT_SECS")
    else echo "WARNING: no timeout(1); $AGENT runs without a wall-clock limit" >&2; fi
    if [[ $ISOLATION -eq 1 ]]; then
        ( cd "$ws/src" && ${timeout_args[@]+"${timeout_args[@]}"} \
            python3 "$ARM_ISOLATION" launch "$ws_out/agent-environment.json" "$ws_out" -- "${argv[@]}" ) \
            > "$ws_out/agent-raw.jsonl" 2> "$ws_out/agent.err" < /dev/null || rc=$?
    else
        ( cd "$ws/src" && env PATH="$shim_dir:$PATH" ${env_args[@]+"${env_args[@]}"} \
            ${timeout_args[@]+"${timeout_args[@]}"} "${argv[@]}" ) \
            > "$ws_out/agent-raw.jsonl" 2> "$ws_out/agent.err" < /dev/null || rc=$?
    fi
    AGENT_RC=$rc
    [[ $rc -eq 0 ]] || echo "agent exit: $rc" >> "$ws_out/agent.err"
    local journal="$ws_out/calor-journal.jsonl"
    [[ $ISOLATION -eq 0 || ! -f "$ws/.shim/calor-journal.jsonl" ]] || journal="$ws/.shim/calor-journal.jsonl"
    python3 "$AGENT_DRIVERS" normalize "$AGENT" "$ws_out/agent-raw.jsonl" "$ws_out" \
        --usage-file "$ws_out/client-usage.json" --journal "$journal" > "$ws_out/client-normalized.json" \
        || echo "normaliser failed" >> "$ws_out/agent.err"
    python3 "$AGENT_DRIVERS" sanitize "$ws_out/agent-raw.jsonl" --path "$ws" --path "$ws_out" > /dev/null
    local exclude_args=() dir
    for dir in ${ARM_EXCLUDE_DIRS[@]+"${ARM_EXCLUDE_DIRS[@]}"}; do exclude_args+=(--exclude "$dir"); done
    python3 "$AGENT_DRIVERS" post-run-check "$AGENT" "$ws/src" ${ARM_WRITE_BLOCK_PATTERN:+--pattern "$ARM_WRITE_BLOCK_PATTERN"} \
        ${exclude_args[@]+"${exclude_args[@]}"} > "$ws_out/write-block.txt" || true
}

run_agent() {
    local ws="$1" ws_out="$2" shim_dir="$3" run_idx="$4"
    AGENT_RC=0
    local prompt
    local test_rule="Do not create test files; do not modify the project file."
    if [[ -f "$PAIR_DIR/defect.json" ]]; then
        # WS5 probe pairs (loop plan D5.1): the C# arm's registered toolkit
        # includes agent-generated tests (strategy §0), and the probe's
        # fairness story depends on not foreclosing them (review of #810
        # finding 3). Scratch tests are permitted in both arms and are not
        # graded; only the project sources under src/ are.
        test_rule="You may write your own scratch tests anywhere under the workspace (they are not graded; only the sources in src/ are). Do not modify the project file or the provided smoke tests under the smoke directory."
    fi
    prompt="You are working in $ws/src. Read $ws/spec.md and complete the task it describes — implementing missing operations and/or modifying existing behavior as specified — in the existing source files, following the conventions already present. The iteration budget is $ITERATION_BUDGET build/test cycles. Build with '$ARM_BUILD_PROMPT' from $ws/src to check your work. $test_rule Stop when the spec is fully satisfied and the project builds cleanly (the starter already builds, so a clean build alone does not mean you are done)."
    if [[ $SOURCE_ASSEMBLY_ENABLED -eq 1 ]]; then
        prompt+=$'\n\n'"Edit only these source fragments: $(jq -r '.sourceAssembly.editableParts | join(", ")' "$ws/src/.ppw-source-assembly.json"). The other fragments are immutable dependencies. The build assembles Program.calr under obj/; do not edit or copy generated source into the editable fragments, and do not add other compiled sources."
    fi
    if [[ -n "$EXEMPLAR_FILE" ]]; then
        prompt+=$'\n\n'"$(cat "$EXEMPLAR_FILE")"
    fi
    # Arm-constraint prompt injection (loop plan D4.2). mcp-node is descoped
    # (Call 1/E1): no constraint text is fabricated for tools that don't exist.
    if [[ "$EDIT_MECHANISM" == "mcp-file" ]]; then
        prompt+=$'\n\n'"Edit-mechanism constraint (mcp-file): direct Edit/Write of .calr files is blocked in this workspace by policy. Modify .calr sources exclusively through the calor MCP file tools; other files and commands are unaffected."
    fi
    # #709: a smoke run asks for probe writes before the task (CODEX-SMOKE.md, step 5).
    [[ -z "$PROMPT_PREAMBLE" ]] || prompt="$(cat "$PROMPT_PREAMBLE")"$'\n\n'"$prompt"
    printf '%s\n' "$prompt" > "$ws_out/prompt.txt"
    if [[ $ISOLATION -eq 1 ]]; then
        local prelaunch_scrub
        prelaunch_scrub="$(python3 "$ARM_ISOLATION" scrub "$ws" "$shim_dir" "$ws_out/prompt.txt" \
            "$ws_out/agent-environment.json" "$REPO_ROOT" "$ARM_REPO_ROOT")" || exit 3
        if [[ "$(jq '.hits | length' <<<"$prelaunch_scrub")" != 0 ]]; then
            echo "Checkout path found before agent launch; refusing the run." >&2
            exit 3
        fi
    fi

    if [[ $NULL_AGENT -eq 1 ]]; then
        # First build the starter as shipped (observed, through the shim) so
        # every null-agent run also proves the starting fixture compiles.
        # Deliberately NOT fatal: §4.1 registers W-005's arm-B starter as one that
        # does not build, and the null run still has to exercise the rest of the loop.
        visible_build "$ws" "$ws_out" "$shim_dir" >/dev/null 2>&1 || {
            echo "null-agent: starter fixture failed to build (pair=$PAIR_ID arm=$ARM)" >&2
        }
        # Then apply the reference solution and do one observed build (validates
        # shim + held-out wiring end to end with zero API spend). A missing reference
        # IS fatal: without one the run applies nothing, the held-out suite fails, and
        # the null epoch reports a plumbing failure as a task failure. This guard used
        # to print and fall through into `cp`, which then failed with a raw shell error.
        [[ -n "$REFERENCE_DIR" && -d "$PAIR_DIR/$REFERENCE_DIR" ]] || {
            echo "ERROR: null-agent needs a reference solution for arms.$ARM_CONFIG_KEY (fixture '$FIXTURE_DIR') in $PAIR_DIR." >&2
            echo "       Looked for: reference/$FIXTURE_DIR, then pair.json seeded.clean.<armId>, then seeded/clean-<suffix>." >&2
            echo "       Resolution said: reference='${REFERENCE_DIR:-<none>}' source=$REFERENCE_SOURCE" >&2
            exit 3
        }
        echo "null-agent: applying reference $REFERENCE_DIR (source: $REFERENCE_SOURCE)" >&2
        # ${VAR:?} so that even with the guard above removed this cannot degrade into
        # `cp -R "$PAIR_DIR//."` — a VALID copy of the whole pair directory, tests/ and
        # pair.json included, into the agent-visible workspace.
        cp -R "$PAIR_DIR/${REFERENCE_DIR:?null-agent reference unresolved}/." "$ws/src/"
        visible_build "$ws" "$ws_out" "$shim_dir" >/dev/null 2>&1 || true
        echo '{"null_agent":true}' > "$ws_out/agent.json"
        # W1: the transcript pin holds for every run. A null-agent run has no
        # agent, so its transcript is the one synthetic result event; turns
        # count 0 assistant messages.
        echo '{"type":"result","subtype":"null_agent","null_agent":true}' > "$ws_out/transcript.jsonl"
        if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
            python3 "$SCRIPT_DIR/ppw-run-observer.py" seal \
                --url "$PPW_TRUSTED_OBSERVER_URL" >/dev/null || return 2
            jq -n '{exitCode:0,synthetic:true}' > "$ws_out/client-invocation.json"
        fi
        return 0
    fi
    if [[ "$AGENT" != "claude" ]]; then
        run_driver_agent "$ws" "$ws_out" "$shim_dir"
        return 0
    fi

    # Portable process timeout, NOT a provider spending guarantee: an in-flight
    # request or remote descendant may still accrue cost after local termination.
    # Prefer coreutils timeout/gtimeout
    # (kills the claude process itself, -k grace for cleanup). The bash-watchdog
    # fallback must kill the PROCESS GROUP: agent_pid is the subshell, and
    # SIGKILL on it alone leaves the claude child reparented to init and still
    # consuming API budget past TIMEOUT_SECS (review of #758 item 3). Job
    # control (set -m) makes the backgrounded subshell a group leader so
    # kill -- -$agent_pid reaches every descendant.
    local timeout_bin=""
    if command -v timeout >/dev/null 2>&1; then timeout_bin="timeout"
    elif command -v gtimeout >/dev/null 2>&1; then timeout_bin="gtimeout"; fi

    # Model pin: CLAUDE_MODEL was previously recorded in pins.json but never
    # passed to the agent — the pin was documentation, not enforcement. Pass it
    # explicitly so epoch pins are true.
    local model_args=()
    [[ -n "${CLAUDE_MODEL:-}" && "${CLAUDE_MODEL}" != "default" ]] && model_args=(--model "$CLAUDE_MODEL")

    # MCP registration args (written by prep for the live mcp-file arm only):
    # --strict-mcp-config keeps the arm hermetic — the agent sees exactly the
    # calor server, never user-level MCP config.
    local mcp_args=()
    [[ -f "$ws_out/mcp-config.json" ]] && mcp_args=(--mcp-config "$ws_out/mcp-config.json" --strict-mcp-config)
    [[ ! -f "$ws/mcp-config.json" ]] || mcp_args=(--mcp-config "$ws/mcp-config.json" --strict-mcp-config)

    # bash 3.2 (macOS's /bin/bash) treats "${arr[@]}" on an EMPTY array as an unbound
    # variable under `set -u`, so the two invocations below must expand through the
    # ${arr[@]+...} guard. Without it the raw arm — which registers no MCP server, so
    # mcp_args is empty — dies BEFORE claude is invoked: no agent.json, exit 1, every
    # run counted invalid, zero API spend. Found by the PP-W5 parity epoch, which is
    # `raw` on both arms and so hit it 40/40; M5 never did because its arm B uses
    # mcp-file (populating the array) and its arm A ran where `timeout` existed,
    # taking the other branch. Both branches are guarded here — the timeout branch has
    # the identical expansion and fails the same way when it is the live one.

    # W1 (roadmap §2.1 S1 mechanics): stream-json (Claude Code 2.1.243+
    # requires --verbose with it) tee'd to transcript.jsonl; the result event
    # alone is filtered into agent.json so its content is exactly what
    # `--output-format json` produced — detect_invalid_run and token-usage.py
    # keep their input. --forward-subagent-text makes subagent turns visible
    # in the transcript (parent_tool_use_id set); harness-capture.py counts
    # them separately and in the total, matching the corrected-token rule
    # (A-1.9.1) which already includes subagent tokens. pipefail (set at the
    # top) makes rc claude's exit when it fails, not tee's or jq's.
    local claude_args=(--print --verbose --output-format stream-json --forward-subagent-text --dangerously-skip-permissions)
    local client_command="claude"
    local client_prefix=()
    if [[ $ISOLATION -eq 1 ]]; then
        client_command="$(python3 -c 'import pathlib,sys; print(pathlib.Path(sys.argv[1]).resolve())' "$(command -v claude)")"
        local oauth_args=()
        [[ -z "$OAUTH_TOKEN_FILE" ]] || oauth_args=(--oauth-token-file "$OAUTH_TOKEN_FILE")
        client_prefix=(python3 "$ARM_ISOLATION" launch ${oauth_args[@]+"${oauth_args[@]}"} \
            "$ws_out/agent-environment.json" "$ws_out" --)
    fi
    if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
        client_command="$PPW_GATEWAY_CLIENT"
        client_prefix=(python3 "$SCRIPT_DIR/ppw-gateway-client.py" --exec-client
            --context "$PPW_TRUSTED_CONTEXT" --workspace "$ws"
            --output "$PPW_TRUSTED_ARCHIVE_ROOT" --)
        local gateway_flags flag_lines flag
        gateway_flags="$(python3 "$SCRIPT_DIR/ppw-gateway-client.py" --client-flags)" || exit 2
        flag_lines="$(jq -er 'if type == "array" and length > 0 and all(.[]; type == "string")
                              then .[] else error("invalid registered client flags") end' <<<"$gateway_flags")" \
            || exit 2
        claude_args=()
        while IFS= read -r flag; do claude_args+=("$flag"); done <<<"$flag_lines"
    fi
    if [[ -n "$PPW_SPEND_TICKET" ]]; then
        local client_help budget_limit
        client_help="$(claude --help)" \
            || { echo "Cannot verify registered client spending-control support" >&2; exit 2; }
        grep -q -- '--max-budget-usd' <<<"$client_help" \
            || { echo "Registered client lacks --max-budget-usd" >&2; exit 2; }
        budget_limit="$(python3 "$SCRIPT_DIR/ppw-spending.py" claim --ticket "$PPW_SPEND_TICKET" \
                         --task "$PAIR_ID" --arm "$ARM_LABEL" --run "$run_idx")" || exit 2
        claude_args+=(--max-budget-usd "$budget_limit")
        jq -n --arg limit "$budget_limit" \
            '{kind:"claude-code-max-budget-usd",limitUsd:$limit,invoiceHardCap:false}' \
            > "$ws_out/client-spending-control.json"
    fi
    local rc=0
    if [[ -n "$timeout_bin" && -z "$PPW_GATEWAY_CLIENT" ]]; then
        ( cd "$ws/src" && PATH="$shim_dir:$PATH" \
            "$timeout_bin" -k 10 "$TIMEOUT_SECS" \
            ${client_prefix[@]+"${client_prefix[@]}"} "$client_command" "${claude_args[@]}" ${model_args[@]+"${model_args[@]}"} ${mcp_args[@]+"${mcp_args[@]}"} \
            "$prompt" 2> >(/bin/cat > "$ws_out/agent.err") \
            | tee "$ws_out/transcript.jsonl" | jq -c 'select(.type? == "result")' > "$ws_out/agent.json" ) || rc=$?
    else
        # Bash-watchdog fallback, hardened after ws2-exit-e2e-001 run 1: the
        # previous one-shot `sleep && kill -9 -- -pgid 2>/dev/null` provably
        # failed to land there (the agent ran 105 minutes against a 900 s
        # budget during an API incident) and its silenced stderr left no
        # evidence why. This version polls a deadline in the parent (no
        # separate watchdog process to lose), collects the agent's descendant
        # tree BEFORE killing (a dead root reparents children), kills group +
        # tree, then VERIFIES death and escalates to a workspace-scoped
        # pattern kill — logging every step to stderr.
        set -m
        ( cd "$ws/src" && PATH="$shim_dir:$PATH" \
            ${client_prefix[@]+"${client_prefix[@]}"} "$client_command" "${claude_args[@]}" ${model_args[@]+"${model_args[@]}"} ${mcp_args[@]+"${mcp_args[@]}"} \
            "$prompt" 2> >(/bin/cat > "$ws_out/agent.err") \
            | tee "$ws_out/transcript.jsonl" | jq -c 'select(.type? == "result")' > "$ws_out/agent.json" ) &
        local agent_pid=$! gateway_cleanup_failed=0
        local deadline=$(( SECONDS + TIMEOUT_SECS ))
        while kill -0 "$agent_pid" 2>/dev/null; do
            if (( SECONDS >= deadline )); then
                echo "watchdog: agent exceeded ${TIMEOUT_SECS}s; killing pid $agent_pid and descendants" >&2
                if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
                    terminate_gateway_group "$agent_pid" || gateway_cleanup_failed=1
                else
                    kill_agent_tree "$agent_pid" "$ws" "$ws_out"
                fi
                break
            fi
            if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then sleep 0.1; else sleep 5; fi
        done
        wait "$agent_pid" 2>/dev/null || rc=$?
        if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
            terminate_gateway_group "$agent_pid" || gateway_cleanup_failed=1
        fi
        set +m
        [[ $gateway_cleanup_failed -eq 0 ]] || return 2
    fi
    AGENT_RC=$rc
    if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
        python3 "$SCRIPT_DIR/ppw-run-observer.py" seal \
            --url "$PPW_TRUSTED_OBSERVER_URL" >/dev/null || return 2
    fi
    if [[ -n "$PPW_SPEND_TICKET" || -n "$PPW_GATEWAY_CLIENT" ]]; then
        jq -n --argjson code "$rc" '{exitCode:$code}' > "$ws_out/client-invocation.json"
    fi
    if [[ $rc -ne 0 ]]; then echo "agent exit: $rc" >> "$ws_out/agent.err"; fi
}

# ---------------------------------------------------------------------------
# Metrics extraction (gates doc §2) -> result.json
# ---------------------------------------------------------------------------
# Command grader (#1827): run the arm type's grader on the built workspace and
# require its result: {"total", "passed", "failed", "failedCases": [ids]}.
grade_command() {  # <ws> <ws_out> <result file>
    local grader=() word
    mkdir -p "$2/heldout"
    rm -f "$3"
    while IFS= read -r word; do grader+=("$word"); done < <(render_command "$1/src" "$2/heldout" "$3" .grader.command)
    CALOR_P0_SHIM_OFF=1 "${grader[@]}" > "$2/.grader.log" 2>&1 || return 1
    jq -e '(.total|type)=="number" and (.passed|type)=="number" and (.failed|type)=="number"
           and (.failedCases|type)=="array"' "$3" >/dev/null 2>&1
}

run_tests() {
    if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
        PPW_REAL_DOTNET="$(command -v dotnet)" python3 "$SCRIPT_DIR/ppw-test-host.py" test "$@"
    else
        dotnet test "$@"
    fi
}

extract_metrics() {
    local ws="$1" ws_out="$2" run_idx="$3"
    local journal="$ws_out/journal.jsonl"
    touch "$journal"

    # Final silent held-out run = declared-done state (non-compiling = all fail)
    # NOTE (A-1.12): `escapedBugs` keeps gates §2's meaning — a non-compiling
    # final state counts as ALL tests failing. PP-W-rows must NOT read it that
    # way (it inverts leg A's sign against the arm whose compiler refuses the
    # laundering), so `finalBuild.ok` and `heldoutFinal.failedTests` are archived
    # BESIDE it and are what ppw-analyze.py reads.
    local final_pass=0 final_fail=$HELDOUT_TEST_COUNT final_build_ok=0
    local heldout_logger=()
    if [[ "$ARM_CONFIG_KEY" == "calor-permissive" || "$ARM_CONFIG_KEY" == "calor-strict" ]]; then
        # The redesigned instrument verifies named PASS as well as FAIL outcomes.
        heldout_logger=(--logger "console;verbosity=normal")
    fi
    if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
        local final_observation
        final_observation="$(python3 "$SCRIPT_DIR/ppw-run-observer.py" final \
            --url "$PPW_TRUSTED_OBSERVER_URL")" || return 2
        final_build_ok=$(jq -r 'if .buildOk then 1 else 0 end' <<<"$final_observation")
        final_pass=$(jq -r '.heldoutPassed' <<<"$final_observation")
        final_fail=$(jq -r '.heldoutFailed' <<<"$final_observation")
    elif [[ "$ARM_GRADER_KIND" == "command" ]]; then
        # The final build never goes through the agent-side shim: under isolation that
        # shim reports to the (stopped) observer and must not honour CALOR_P0_SHIM_OFF,
        # which the agent controls. A command toolchain's real executable is reached
        # through a harness-only bin directory; dotnet is the real one on PATH.
        local final_path="$PATH"
        if [[ -n "$ARM_SHIM_EXECUTABLE" ]]; then
            mkdir -p "$ws_out/.real-bin"
            ln -sf "$ARM_SHIM_EXECUTABLE" "$ws_out/.real-bin/$ARM_SHIM_TOOL"
            final_path="$ws_out/.real-bin:$PATH"
        fi
        if (cd "$ws/src" && CALOR_P0_SHIM_OFF=1 PATH="$final_path" "${ARM_BUILD_CMD[@]}") > "$ws_out/.src_final.txt" 2>&1; then
            final_build_ok=1
            if grade_command "$ws" "$ws_out" "$ws_out/.ho_final.json"; then
                final_pass=$(jq -r '.passed' "$ws_out/.ho_final.json")
                final_fail=$(jq -r '.failed' "$ws_out/.ho_final.json")
            fi
        fi
    elif CALOR_P0_SHIM_OFF=1 dotnet build "$ws/src/Src.csproj" --nologo -v q > "$ws_out/.src_final.txt" 2>&1; then
        final_build_ok=1
        if CALOR_P0_SHIM_OFF=1 run_tests "$ws_out/heldout/HeldOut.csproj" --nologo -v q ${heldout_logger[@]+"${heldout_logger[@]}"} > "$ws_out/.ho_final.txt" 2>&1; then
            final_fail=0
            final_pass=$(grep -oE 'Passed:[[:space:]]+[0-9]+' "$ws_out/.ho_final.txt" | grep -oE '[0-9]+' | head -1 || echo 0)
        else
            final_fail=$(grep -oE 'Failed:[[:space:]]+[0-9]+' "$ws_out/.ho_final.txt" | grep -oE '[0-9]+' | head -1 || echo "$HELDOUT_TEST_COUNT")
            final_pass=$(grep -oE 'Passed:[[:space:]]+[0-9]+' "$ws_out/.ho_final.txt" | grep -oE '[0-9]+' | head -1 || echo 0)
        fi
    fi

    # A-1.12 leg A, archived per run: did the declared-done state BUILD, and
    # WHICH held-out tests failed, split by whether the failure was the SILENCE
    # assertion. `escapedBugs` cannot carry either fact: it is the aggregate
    # Failed: count for the whole suite, so it counts failures of tests that are
    # not effect-observing, and it does not condition on the build.
    # `.ho_final.txt` exists only when the build succeeded, and is archived
    # beside these fields so an analyzer can always recompute them.
    local final_build heldout_final
    final_build=$(jq -n --argjson ok "$([[ $final_build_ok -eq 1 ]] && echo true || echo false)" \
        '{ok: $ok, log: ".src_final.txt"}')
    if [[ "$ARM_GRADER_KIND" == "command" ]]; then
        heldout_final='{"failedTests":[],"source":"not-graded"}'
        [[ ! -s "$ws_out/.ho_final.json" ]] \
            || heldout_final="$(jq -c '{failedTests:.failedCases, source:"grader", file:".ho_final.json"}' "$ws_out/.ho_final.json")"
    else
    heldout_final="$(python3 "$HARNESS_CAPTURE" heldout-final "$ws_out/.ho_final.txt" 2>/dev/null)" \
        || heldout_final='{"failedTests":[],"source":"helper-error"}'
    fi

    # Iterations = journaled build/test invocations with edited=true
    local iterations iters_to_green censored
    iterations=$(jq -s '[.[] | select(.edited==true)] | length' "$journal")
    # Ordinal among edited iterations (journal entries with edited=false —
    # e.g. the observed null-agent starter build — must not inflate this)
    iters_to_green=$(jq -s '[.[] | select(.edited==true)] | to_entries
        | ([.[] | select(.value.heldout_fail==0)] | first // null)
        | if . == null then -1 else (.key + 1) end' "$journal" 2>/dev/null || echo -1)
    censored=false
    if [[ "$iters_to_green" == "-1" ]]; then
        iters_to_green=$((ITERATION_BUDGET + 1)); censored=true
    fi

    # Tokens via token-usage.py (#881): usage.output_tokens covers only the
    # final top-level turn and under-counted 55x on a subagent-delegating run
    # (w5-parity-002 N1-001 treatment run-4); the helper sums modelUsage[*]
    # and reports both figures so the correction is auditable in result.json.
    # token-usage.sh gates on file presence only and lets the helper decide;
    # a helper failure falls back to the naive read, never a silent 0.
    local tokens_in tokens_out token_usage
    token_usage_collect "$ws_out/agent.json" "$PAIR_ID/$ARM_LABEL/run-$run_idx"
    tokens_in=$TOKENS_IN; tokens_out=$TOKENS_OUT; token_usage=$TOKEN_USAGE_JSON

    # W1: per-turn fields from transcript.jsonl. turns.assistantMessages =
    # distinct TOP-LEVEL assistant message.id — the field A-1.12 registers, defined
    # as #1117 defines it (stream-json emits one event per content block, so events
    # are not turns, and subagent messages are counted separately as
    # turns.subagentMessages so the field cannot move with --forward-subagent-text);
    # num_turns from the result envelope stays archived beside it as turns.numTurns.
    local turns num_turns agent_builds
    turns="$(python3 "$HARNESS_CAPTURE" turns "$ws_out/transcript.jsonl" 2>/dev/null)" \
        || turns='{"assistantMessages":null,"subagentMessages":null,"assistantMessagesIncludingSubagents":null,"source":"helper-error"}'
    num_turns="$(jq -c '.num_turns // null' "$ws_out/agent.json" 2>/dev/null || echo null)"
    [[ -n "$num_turns" ]] || num_turns=null
    turns="$(jq -c --argjson nt "$num_turns" '. + {numTurns: $nt, transcript: "transcript.jsonl"}' <<<"$turns")"
    # The agent's own `dotnet build` / `dotnet test` / `calor` calls with
    # their tool_result output (§0.2: never archived before) -> agent-builds.jsonl
    python3 "$HARNESS_CAPTURE" builds "$ws_out/transcript.jsonl" --arm-type "$ARM" \
        ${ARM_DEFINITIONS_DIR:+--definitions "$ARM_DEFINITIONS_DIR"} > "$ws_out/agent-builds.jsonl" 2>/dev/null \
        || : > "$ws_out/agent-builds.jsonl"
    agent_builds="$(jq -n --argjson n "$(grep -c . "$ws_out/agent-builds.jsonl" || true)" \
        '{count: $n, file: "agent-builds.jsonl"}')"

    # #1094: compilerHash. The agent-workspace copy was archived by the main
    # loop right after the agent stopped; if the agent never built, the
    # harness's final build above has just produced one — take it, labelled.
    local build_state compiler_hash build_state_from
    [[ -f "$ws_out/calor-build-state.json" ]] || archive_build_state "$ws" "$ws_out" "harness-final-build"
    build_state="$(python3 "$HARNESS_CAPTURE" build-state "$ws_out/calor-build-state.json" 2>/dev/null || echo '{"compilerHash":null,"source":"helper-error"}')"
    build_state_from="$(cat "$ws_out/.build-state-source" 2>/dev/null || echo none)"
    build_state="$(jq -c --arg from "$build_state_from" '. + {archivedFrom: $from, file: (if $from == "none" then null else "calor-build-state.json" end)}' <<<"$build_state")"
    compiler_hash="$(jq -c '.compilerHash' <<<"$build_state")"

    # WS5 defect probe (loop plan D5.1, Annex A-1.2 M-W1): pass/fail of the
    # per-defect held-out probe test at declared-done. caught=true iff the
    # probe test passes against the final state; a non-compiling final
    # state counts as not-caught (consistent with the all-failing held-out
    # rule). Runs as its own filtered dotnet-test so the per-test outcome
    # is crisp — the aggregate stream only carries counts. null for pairs
    # without a defect manifest.
    local defect=null
    if [[ -f "$PAIR_DIR/defect.json" ]]; then
        local probe_test defect_caught=false smoke_tampered=false
        probe_test=$(jq -r '.probeTest' "$PAIR_DIR/defect.json")
        # caught is adjudicated by the dedicated probe PROJECT (compiles
        # against the starting surface — decoupled from task completion,
        # review of #810 finding 8) and ONLY when the final build succeeded:
        # without that gate the probe would run against a stale Src.dll from
        # an earlier silent build and could report a false catch on a
        # non-compiling final state (review of #810 finding 1, demonstrated).
        # caught=true demands the probe test to have RUN and PASSED — the
        # explicit "Passed: 1" summary line — because exit codes are
        # unreliable (zero-match filters and failed builds can exit 0).
        if [[ -n "$PPW_GATEWAY_CLIENT" && $final_build_ok -eq 1 && -d "$ws_out/probe" ]]; then
            defect_caught=$(jq -r '.probeCaught' <<<"$final_observation")
        elif [[ $final_build_ok -eq 1 && -d "$ws_out/probe" ]]; then
            CALOR_P0_SHIM_OFF=1 DOTNET_CLI_UI_LANGUAGE=en run_tests \
                "$ws_out/probe/Probe.csproj" --nologo \
                > "$ws_out/.probe_final.txt" 2>&1 || true
            if grep -qE 'Passed:[[:space:]]+1\b' "$ws_out/.probe_final.txt" \
               && ! grep -qE 'Failed:[[:space:]]+[1-9]' "$ws_out/.probe_final.txt"; then
                defect_caught=true
            fi
        fi
        # Smoke-suite integrity re-check (review of #810 finding 4): the
        # hook blocks agent-tool edits; this catches shell edits/deletions.
        # Mirrors the materialize baseline exactly — obj/ and bin/ excluded so
        # build-generated *.g.cs don't spuriously trip smokeTampered.
        if [[ -f "$ws_out/.smokehash" ]]; then
            local smoke_now
            smoke_now=$(find "$ws/smoke" -type f -name '*.cs' -not -path '*/obj/*' -not -path '*/bin/*' -exec shasum {} + 2>/dev/null | shasum | cut -d' ' -f1)
            [[ "$smoke_now" == "$(cat "$ws_out/.smokehash")" ]] || smoke_tampered=true
        fi
        defect=$(jq -n --arg id "$(jq -r '.id' "$PAIR_DIR/defect.json")" \
                       --arg class "$(jq -r '.class' "$PAIR_DIR/defect.json")" \
                       --arg test "$probe_test" --argjson caught "$defect_caught" \
                       --argjson tampered "$smoke_tampered" \
                       '{id:$id, class:$class, probeTest:$test, caught:$caught, smokeTampered:$tampered}')
    fi

    # Mean agent-visible feedback latency and, on Calor only, whether every
    # observed build produced a valid envelope. null when no records exist
    # (e.g. the agent never invoked build/test) or on the C# arm respectively.
    local mean_lat envelope_valid_all
    mean_lat=$(jq -s '[.[] | select(.schema=="loop-telemetry/2" or .schema=="loop-telemetry/3" or .schema=="loop-telemetry/4") | .feedback_latency_ms]
        | if length==0 then null else (add/length | round) end' "$journal")
    if [[ "$ARM_CALOR" == "1" ]]; then
        envelope_valid_all=$(jq -s '[.[] | select(.schema=="loop-telemetry/2" or .schema=="loop-telemetry/3" or .schema=="loop-telemetry/4")]
            | if length==0 then null else all(.envelope_valid == true) end' "$journal")
    else
        envelope_valid_all=null
    fi

    # M-L2 per-attempt stream (loop plan M3 PR 4): calor_file_write journals
    # one record per attempt into mcp-writes.jsonl; applied/attempts is
    # first-apply validity for the mcp-file mechanism. null when the arm ran
    # without the MCP write path (raw arms, older builds).
    local mcp_writes
    if [[ -s "$ws_out/mcp-writes.jsonl" ]]; then
        # appliedUnhealed nets auto-heal out of M-L2: applied counts writes
        # the tool healed first, so applied/attempts is first-apply-AFTER-
        # AUTOHEAL validity; appliedUnhealed/attempts is the strict form.
        mcp_writes=$(jq -s '{attempts: length,
                             applied: [.[] | select(.applied)] | length,
                             appliedUnhealed: [.[] | select(.applied and (.healApplied | not))] | length,
                             rejected: [.[] | select(.applied | not)] | length,
                             healed: [.[] | select(.healApplied)] | length}' \
                     "$ws_out/mcp-writes.jsonl")
    else
        mcp_writes=null
    fi

    jq -n \
        --arg pair "$PAIR_ID" --arg arm "$ARM_LABEL" --argjson run "$run_idx" \
        --argjson success "$([[ $final_fail -eq 0 ]] && echo true || echo false)" \
        --argjson escaped "$final_fail" --argjson passed "$final_pass" \
        --argjson iterations "$iterations" --argjson itg "$iters_to_green" \
        --argjson censored "$censored" \
        --argjson tin "$tokens_in" --argjson tout "$tokens_out" \
        --argjson token_usage "$token_usage" \
        --argjson null_agent "$NULL_AGENT" \
        --argjson mean_lat "$mean_lat" --argjson env_all "$envelope_valid_all" \
        --argjson mcp_writes "$mcp_writes" \
        --argjson defect "$defect" \
        --arg calor_dll "$CALOR_CLI_DLL" --arg edit_mech "$EDIT_MECHANISM" \
        --arg arm_repo_root "$ARM_REPO_ROOT" \
        --argjson turns "$turns" --argjson agent_builds "$agent_builds" \
        --argjson compiler_hash "$compiler_hash" --argjson build_state "$build_state" \
        --arg product_compiler_hash "$ARM_CANARY_COMPILER_HASH" \
        --arg arm_config_key "$ARM_CONFIG_KEY" --arg control_arm_kind "$CONTROL_ARM_KIND" \
        --argjson permissive "$PERMISSIVE_EFFECTS" --arg fixture "$FIXTURE_DIR" \
        --arg template_source "$TEMPLATE_SOURCE" --arg arm_canary "$ARM_CANARY_STATUS" \
        --arg reference "$REFERENCE_DIR" --arg reference_source "$REFERENCE_SOURCE" \
        --argjson final_build "$final_build" --argjson heldout_final "$heldout_final" \
        '{pair:$pair, arm:$arm, run:$run, taskSuccess:$success,
          escapedBugs:$escaped, heldoutPassed:$passed,
          finalBuild:$final_build, heldoutFinal:$heldout_final,
          iterations:$iterations, iterationsToGreen:$itg, censored:$censored,
          invalid:false,
          meanFeedbackLatencyMs:$mean_lat, envelopeValidAll:$env_all,
          mcpWrites:$mcp_writes, defect:$defect,
          calorDll:$calor_dll, armRepoRoot:$arm_repo_root, editMechanism:$edit_mech,
          compilerHash:$compiler_hash, buildState:$build_state,
          productCompilerHash:$product_compiler_hash,
          armConfigKey:$arm_config_key,
          controlArmKind:(if $control_arm_kind == "" then null else $control_arm_kind end),
          permissiveEffects:$permissive, fixture:$fixture, templateSource:$template_source,
          armCanary:$arm_canary,
          reference:(if $reference == "" then null else $reference end),
          referenceSource:$reference_source,
          turns:$turns, agentBuilds:$agent_builds,
          tokens:{input:$tin, output:$tout}, tokenUsage:$token_usage,
          nullAgent:($null_agent==1)}' \
        > "$ws_out/result.json"
    if [[ "$AGENT" != "claude" || -f "$ws_out/calor-journal.jsonl" ]]; then
        local primer_read
        primer_read="$(python3 -c 'import importlib.util,json,sys
s=importlib.util.spec_from_file_location("d",sys.argv[1]); m=importlib.util.module_from_spec(s); s.loader.exec_module(m)
print(json.dumps(m.primer_reads(sys.argv[2])))' "$AGENT_DRIVERS" "$ws_out/calor-journal.jsonl")"
        jq --arg agent "$AGENT" --argjson primer "$primer_read" '. + {agent:$agent, primerRead:$primer}' \
            "$ws_out/result.json" > "$ws_out/.agent-result.json"
        mv "$ws_out/.agent-result.json" "$ws_out/result.json"
    fi
    if [[ "$HELDOUT_RUNNER" != "dotnet-test" ]]; then
        jq --arg runner "$HELDOUT_RUNNER" '. + {heldoutRunner:$runner}' "$ws_out/result.json" > "$ws_out/.runner-result.json"
        mv "$ws_out/.runner-result.json" "$ws_out/result.json"
    fi
    if [[ -n "$ARM_CANARY_FILE" ]]; then
        jq --argjson input "$ARM_CANARY_INPUT_JSON" '. + {armCanaryInput:$input}' \
            "$ws_out/result.json" > "$ws_out/.canary-result.json"
        mv "$ws_out/.canary-result.json" "$ws_out/result.json"
    fi
    if [[ $INITIALIZED_WORKSPACE -eq 1 ]]; then
        jq --slurpfile init "$ws_out/initialization.json" '. + {initialization:$init[0]}' \
            "$ws_out/result.json" > "$ws_out/.initialized-result.json"
        mv "$ws_out/.initialized-result.json" "$ws_out/result.json"
    fi
    if [[ -n "${SYNTAX:-}" ]]; then
        jq --argjson syntax "${ACTIVE_SYNTAX_JSON:-null}" '. + {activeSyntax:$syntax}' \
            "$ws_out/result.json" > "$ws_out/.syntax-result.json"
        mv "$ws_out/.syntax-result.json" "$ws_out/result.json"
    fi
    append_isolation "$ws_out"
    cat "$ws_out/result.json"
}

# ---------------------------------------------------------------------------
# Invalid-slot result (gates doc §0.2): the attempt is retained as invalid and
# censored. Gateway usage/grading fields stay null; historical callers retain
# their original placeholder schema and accounting behavior.
# ---------------------------------------------------------------------------
write_invalid_result() {
    local ws_out="$1" run_idx="$2"
    jq -n \
        --arg pair "$PAIR_ID" --arg arm "$ARM_LABEL" --argjson run "$run_idx" \
        --argjson itg "$((ITERATION_BUDGET + 1))" \
        --argjson escaped "$HELDOUT_TEST_COUNT" \
        --argjson gateway "$([[ -n "$PPW_GATEWAY_CLIENT" ]] && echo true || echo false)" \
        --argjson null_agent "$NULL_AGENT" \
        --arg calor_dll "$CALOR_CLI_DLL" --arg edit_mech "$EDIT_MECHANISM" \
        --arg arm_repo_root "$ARM_REPO_ROOT" \
        --arg arm_config_key "$ARM_CONFIG_KEY" --arg control_arm_kind "$CONTROL_ARM_KIND" \
        --argjson permissive "$PERMISSIVE_EFFECTS" --arg fixture "$FIXTURE_DIR" \
        --arg template_source "$TEMPLATE_SOURCE" --arg arm_canary "$ARM_CANARY_STATUS" \
        --arg product_compiler_hash "$ARM_CANARY_COMPILER_HASH" \
        --arg reference "$REFERENCE_DIR" --arg reference_source "$REFERENCE_SOURCE" \
        --argjson has_transcript "$([[ -s "$ws_out/transcript.jsonl" ]] && echo true || echo false)" \
        '{pair:$pair, arm:$arm, run:$run, taskSuccess:false,
          escapedBugs:$escaped, heldoutPassed:0,
          finalBuild:{ok:null, log:null},
          heldoutFinal:{failedTests:[], silenceFailures:[], source:"invalid"},
          iterations:0, iterationsToGreen:$itg, censored:true,
          invalid:true, defect:null,
          calorDll:$calor_dll, armRepoRoot:$arm_repo_root, editMechanism:$edit_mech,
          compilerHash:null, buildState:{compilerHash:null, source:"invalid", archivedFrom:"none", file:null},
          productCompilerHash:$product_compiler_hash,
          armConfigKey:$arm_config_key,
          controlArmKind:(if $control_arm_kind == "" then null else $control_arm_kind end),
          permissiveEffects:$permissive, fixture:$fixture, templateSource:$template_source,
          armCanary:$arm_canary,
          reference:(if $reference == "" then null else $reference end),
          referenceSource:$reference_source,
          turns:{assistantMessages:null, subagentMessages:null, assistantMessagesIncludingSubagents:null,
                 numTurns:null, source:"invalid", transcript:(if $has_transcript then "transcript.jsonl" else null end)},
          agentBuilds:{count:0, file:null},
          tokens:{input:0, output:0}, tokenUsage:{source:"invalid"},
          nullAgent:($null_agent==1)}
         | if $gateway then
             .taskSuccess=null | .escapedBugs=null | .heldoutPassed=null
             | .finalBuild=null | .heldoutFinal=null | .iterations=null
             | .iterationsToGreen=null | .agentBuilds.count=null
             | .tokens={input:null,output:null}
             | .tokenUsage={source:"missing",reason:"terminal-invalid"}
           else . end' \
        > "$ws_out/result.json"
    if [[ -n "$ARM_CANARY_FILE" ]]; then
        jq --argjson input "$ARM_CANARY_INPUT_JSON" '. + {armCanaryInput:$input}' \
            "$ws_out/result.json" > "$ws_out/.canary-result.json"
        mv "$ws_out/.canary-result.json" "$ws_out/result.json"
    fi
    if [[ $INITIALIZED_WORKSPACE -eq 1 ]]; then
        jq --slurpfile init "$ws_out/initialization.json" '. + {initialization:$init[0]}' \
            "$ws_out/result.json" > "$ws_out/.initialized-result.json"
        mv "$ws_out/.initialized-result.json" "$ws_out/result.json"
    fi
    if [[ -n "${SYNTAX:-}" ]]; then
        jq --argjson syntax "${ACTIVE_SYNTAX_JSON:-null}" '. + {activeSyntax:$syntax}' \
            "$ws_out/result.json" > "$ws_out/.syntax-result.json"
        mv "$ws_out/.syntax-result.json" "$ws_out/result.json"
    fi
    append_isolation "$ws_out"
    cat "$ws_out/result.json"
}

# Wipe a run's ws_out for a fresh re-attempt, preserving the invalid.txt log
wipe_ws_out() {
    local ws_out="$1"
    find "$ws_out" -mindepth 1 -maxdepth 1 ! -name invalid.txt -exec rm -rf {} +
}

# ---------------------------------------------------------------------------
check_pins
if [[ $ISOLATION -eq 1 && "$ARM_CALOR" == "1" && ! "$ARM_CANARY_COMPILER_HASH" =~ ^[0-9a-f]{64}$ ]]; then
    echo "Isolated Calor runs require the arm canary's compilerHash; skipped/unattested canaries are refused." >&2
    exit 3
fi

# --canary-only stops here: check_pins has just proven this arm (or refused it), and the
# hash below is this arm's compiler as its own product reports it.
if [[ $CANARY_ONLY -eq 1 ]]; then
    jq -n --arg key "$ARM_CONFIG_KEY" --arg arm "$ARM_LABEL" --arg root "$ARM_REPO_ROOT" \
          --arg kind "$CONTROL_ARM_KIND" --arg status "$ARM_CANARY_STATUS" \
          --arg hash "${ARM_CANARY_COMPILER_HASH:-}" \
          --argjson input "${ARM_CANARY_INPUT_JSON:-null}" \
          --argjson syntax "${ACTIVE_SYNTAX_JSON:-null}" \
          --argjson definition "${ARM_DEFINITION_JSON:-null}" \
          --argjson preflight "${PREFLIGHT_JSON:-null}" \
        '{armConfigKey:$key, arm:$arm, repoRoot:$root,
          controlArmKind:(if $kind == "" then null else $kind end),
          armCanary:$status,
          compilerHash:(if $hash == "" then null else $hash end)}
         | if $input == null then . else . + {armCanaryInput:$input} end
         | if $syntax == null then . else . + {activeSyntax:$syntax} end
         | if $definition == null then . else . + {armDefinition:($definition | {key, label, language, definition, definitionSha256})} end
         | if $preflight == null then . else . + {preflight:$preflight} end'
    exit 0
fi

if [[ $REDESIGNED_POLICY -eq 1 ]]; then
    if [[ -n "$PPW_SOURCE_INSPECTOR_RUNTIME" ]]; then
        python3 "$SCRIPT_DIR/ppw-source-inspection.py" --compiler "$CALOR_CLI_DLL" \
            --runtime-manifest "$PPW_SOURCE_INSPECTOR_RUNTIME" --validate-runtime >/dev/null
    else
        python3 "$SCRIPT_DIR/ppw-source-inspection.py" --compiler "$CALOR_CLI_DLL" --prepare >/dev/null
    fi
fi

for (( run=RUN_OFFSET+1; run<=RUN_OFFSET+RUNS; run++ )); do
    WS_OUT="$OUT_DIR/$PAIR_ID/$ARM_LABEL/run-$run"
    if [[ $INITIALIZED_WORKSPACE -eq 1 && -e "$WS_OUT" ]]; then
        echo "Initialized workspace output already exists; use a new unregistered output directory: $WS_OUT" >&2
        exit 3
    fi
    mkdir -p "$WS_OUT"

    # Invalid-run re-attempt loop (gates doc §0.2): a detected-invalid run is
    # logged, its ws_out wiped, and the slot re-run on a fresh workspace, up
    # to MAX_INVALID_RETRIES re-attempts; after the cap the slot counts as
    # task failure with "invalid": true.
    for (( attempt=0; attempt<=MAX_INVALID_RETRIES; attempt++ )); do
        WS="$(mktemp -d "${TMPDIR:-/tmp}/p0-${PAIR_ID}-${ARM}-XXXXXX")"
        # Canonicalize (macOS: $TMPDIR lives behind the /var -> /private/var
        # symlink). Agent builds run from the *physical* cwd while shim/metrics
        # builds pass the *logical* $WS path; MSBuild treats the two spellings as
        # different project identities, and the identity flip makes incremental
        # clean delete ProjectReference outputs (Calor.Runtime.dll) from src/bin —
        # every contract-bearing calor-arm pair then fails held-out runs with
        # FileNotFoundException. One physical path removes the ambiguity.
        WS="$(cd "$WS" && pwd -P)"
        if [[ $INITIALIZED_WORKSPACE -eq 1 ]]; then
            trap cleanup_isolation EXIT
            git -c init.templateDir= init --quiet "$WS"
            python3 "$HARNESS_CAPTURE" isolate-workspace "$WS"
        fi
        SHIM_DIR="$WS_OUT/.shim"
        [[ $ISOLATION -eq 0 ]] || SHIM_DIR="$WS/.shim"
        [[ -n "$PPW_GATEWAY_CLIENT" ]] && SHIM_DIR="$WS/.ppw-shim"

        if [[ $REDESIGNED_POLICY -eq 1 || $ISOLATION -eq 1 ]]; then
            python3 "$HARNESS_CAPTURE" isolate-workspace "$WS"
            python3 "$HARNESS_CAPTURE" isolate-workspace "$WS_OUT"
        fi
        materialize "$WS" "$WS_OUT"
        [[ -z "$ARM_CANARY_FILE" ]] || cp -R "$OUT_DIR/arm-canary" "$WS_OUT/arm-canary"
        if [[ $ISOLATION -eq 1 ]]; then
            start_observer "$WS" "$WS_OUT" "$SHIM_DIR" "$run"
        else
            write_shim "$WS" "$WS_OUT" "$SHIM_DIR" "$run"
        fi
        prepare_args=()
        [[ $ISOLATION -eq 1 ]] || prepare_args+=(--off)
        if [[ "$ARM_TOOLCHAIN" != "dotnet" ]]; then
            prepare_args+=(--no-sdk)
            while IFS= read -r line; do prepare_args+=(--executable "$line"); done \
                < <(jq -r '.executables[]?' <<<"$ARM_TOOLCHAIN_ISOLATION_JSON")
            while IFS= read -r line; do prepare_args+=(--client-tree "$line"); done \
                < <(jq -r '.trees[]?' <<<"$ARM_TOOLCHAIN_ISOLATION_JSON")
        fi
        if [[ $NULL_AGENT -eq 0 && "$AGENT" != "claude" ]]; then
            prepare_args+=(--client "$(jq -r '.client // empty' <<<"$AGENT_ISOLATION_JSON")")
            [[ $ISOLATION -eq 0 ]] || prepare_args+=(--client-tree "$(jq -r .installRoot <<<"$AGENT_ISOLATION_JSON")"
                --config-env "$(jq -r .configEnv <<<"$AGENT_ISOLATION_JSON")" --config-writable)
        elif [[ $NULL_AGENT -eq 0 ]]; then
            prepare_args+=(--client "$(command -v claude)")
        fi
        [[ -z "$AGENT_CONFIG_DIR" ]] || prepare_args+=(--config "$AGENT_CONFIG_DIR")
        [[ -z "$OAUTH_TOKEN_FILE" ]] || prepare_args+=(--deny-root "$OUT_DIR")
        python3 "$ARM_ISOLATION" prepare "$WS" "$WS_OUT" "$STAGED_PRODUCT" \
            --root "$REPO_ROOT" --root "$ARM_REPO_ROOT" ${prepare_args[@]+"${prepare_args[@]}"} \
            || exit 3
        if [[ "$ARM_TOOLCHAIN" == "dotnet" ]] \
           && ! require_scoring_sdk "agent workspace" "$(jq -er '.sdkVersion' "$WS_OUT/isolation-context.json")"; then
            rm -rf "$WS"
            exit 3
        fi
        ISOLATION_CANARY_JSON='{"ok":null,"status":"off","checks":[]}'
        if [[ $ISOLATION -eq 1 ]]; then
            ISOLATION_CANARY_JSON="$(python3 "$ARM_ISOLATION" canary --toolchain "$ARM_TOOLCHAIN" \
                "$WS_OUT" "$STAGED_PRODUCT" "$PAIR_DIR" "$REPO_ROOT" "$ARM_REPO_ROOT")" || exit 3
            if [[ "$ARM_TOOLCHAIN" != "dotnet" ]]; then
                # The declared toolchain runs inside the boundary (e.g. cargo --version).
                python3 "$ARM_ISOLATION" client-canary "$WS_OUT" "$WS_OUT/agent-environment.json" \
                    "$(jq -c '.checks // []' <<<"$ARM_TOOLCHAIN_ISOLATION_JSON")" > /dev/null || exit 3
                mv "$WS_OUT/isolation-client-canary.json" "$WS_OUT/isolation-toolchain-canary.json"
            fi
        fi
        if [[ $ISOLATION -eq 1 && $NULL_AGENT -eq 0 && "$AGENT" != "claude" ]]; then
            # The client starts and reaches its dedicated credentials inside the boundary.
            python3 "$ARM_ISOLATION" client-canary "$WS_OUT" "$WS_OUT/agent-environment.json" \
                "$(jq -c .canary <<<"$AGENT_ISOLATION_JSON")" > /dev/null || exit 3
        fi
        if [[ -n "$OAUTH_TOKEN_FILE" ]]; then
            admission_client="$(python3 -c 'import pathlib,sys; print(pathlib.Path(sys.argv[1]).resolve())' "$(command -v claude)")"
            python3 "$ARM_ISOLATION" admit --oauth-token-file "$OAUTH_TOKEN_FILE" \
                "$WS_OUT/agent-environment.json" "$WS_OUT" "$admission_client" || exit 3
        fi
        if [[ $REDESIGNED_POLICY -eq 1 ]]; then
            python3 "$HARNESS_CAPTURE" policy-snapshot "$WS" > "$WS_OUT/policy-before.json"
        fi
        if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
            python3 "$SCRIPT_DIR/ppw-run-observer.py" register --url "$PPW_TRUSTED_OBSERVER_URL" \
                --workspace "$WS" --output "$WS_OUT" >/dev/null
            python3 "$SCRIPT_DIR/ppw-gateway-client.py" --probe \
                --context "$PPW_TRUSTED_CONTEXT" --workspace "$WS" \
                --output "$PPW_TRUSTED_ARCHIVE_ROOT" >/dev/null
            python3 "$SCRIPT_DIR/ppw-gateway-budget.py" attempt-start \
                --run-directory "$WS_OUT" --authoritative-root "$PPW_TRUSTED_ARCHIVE_ROOT" \
                --slot "$PAIR_ID/$ARM_LABEL/$run" --attempt-number "$((attempt + 1))" >/dev/null
        fi
        run_agent "$WS" "$WS_OUT" "$SHIM_DIR" "$run"
        stop_observer
        if [[ -n "$OAUTH_TOKEN_FILE" ]]; then
            python3 "$ARM_ISOLATION" billing-check "$WS_OUT" "$CLAUDE_MODEL" || exit 4
        fi
        if [[ $ISOLATION -eq 1 ]]; then
            [[ ! -f "$WS/mcp-writes.jsonl" ]] || cp "$WS/mcp-writes.jsonl" "$WS_OUT/mcp-writes.jsonl"
            [[ ! -f "$SHIM_DIR/calor-journal.jsonl" ]] || cp "$SHIM_DIR/calor-journal.jsonl" "$WS_OUT/calor-journal.jsonl"
            [[ ! -d "$WS/rejects" ]] || cp -R "$WS/rejects" "$WS_OUT/rejects"
        fi

        # #1094: the agent's declared-done build state, before anything
        # below rebuilds the workspace.
        [[ -n "$PPW_GATEWAY_CLIENT" ]] \
            || archive_build_state "$WS" "$WS_OUT" "agent-workspace"
        if [[ -n "$ARM_DEFINITION_JSON" ]]; then
            python3 "$ARM_DEFINITIONS" project-hashes "$WS/src" "$ARM_DEFINITION_JSON" > "$WS_OUT/.project-done.json"
        fi
        check_isolation "$WS" "$WS_OUT" "$SHIM_DIR"
        isolation_reason="$(jq -r '.invalidReason // empty' <<<"$ISOLATION_JSON")"

        # Declared-done archival runs immediately after the agent stops —
        # before the final build below can rewrite anything — and its failure
        # is run-invalidating (A-1.3 item 4, #826 M2).
        archive_reason=""
        if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
            [[ -d "$WS_OUT/final-src" ]] \
                || archive_reason="trusted observer did not archive declared-done source"
        elif reason="$(archive_final_src "$WS" "$WS_OUT")"; then
            archive_reason="$reason"
        fi
        if reason="$(policy_changed "$WS" "$WS_OUT")" \
           || { [[ -n "$isolation_reason" ]] && reason="$isolation_reason"; } \
           || { [[ -n "$archive_reason" ]] && reason="$archive_reason"; } \
           || reason="$(detect_invalid_run "$WS_OUT" "$AGENT_RC")"; then
            printf '%s attempt=%d agent_rc=%d: %s\n' \
                "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$attempt" "$AGENT_RC" "$reason" \
                >> "$WS_OUT/invalid.txt"
            echo "INVALID run detected (pair=$PAIR_ID arm=$ARM run=$run attempt=$attempt): $reason" >&2
            rm -rf "$WS"
            if (( attempt < MAX_INVALID_RETRIES )); then
                wipe_ws_out "$WS_OUT"   # fresh re-attempt, keep invalid.txt
                continue
            fi
            if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
                echo "Retaining invalid run $run without replacement" >&2
            else
                echo "Retry cap reached; counting run $run as task failure (invalid)" >&2
            fi
            write_invalid_result "$WS_OUT" "$run"
            if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
                python3 "$SCRIPT_DIR/ppw-gateway-budget.py" terminal-invalid \
                    --run-directory "$WS_OUT" --authoritative-root "$PPW_TRUSTED_ARCHIVE_ROOT" \
                    --slot "$PAIR_ID/$ARM_LABEL/$run" --reason "$reason" >/dev/null
            fi
            break
        fi

        if [[ $REDESIGNED_POLICY -eq 1 ]]; then
            inspection_runtime_args=()
            [[ -n "$PPW_SOURCE_INSPECTOR_RUNTIME" ]] \
                && inspection_runtime_args=(--runtime-manifest "$PPW_SOURCE_INSPECTOR_RUNTIME")
            if [[ -n "$PPW_GATEWAY_CLIENT" ]]; then
                inspection_command=(python3 "$SCRIPT_DIR/ppw-run-observer.py" source-inspection
                    --url "$PPW_TRUSTED_OBSERVER_URL" --pair "$PAIR_DIR/pair.json"
                    --baseline "$PAIR_DIR/$FIXTURE_DIR" --final-source "$WS_OUT/final-src"
                    --runtime-manifest "$PPW_SOURCE_INSPECTOR_RUNTIME")
            else
                inspection_command=(python3 "$SCRIPT_DIR/ppw-source-inspection.py"
                    --compiler "$CALOR_CLI_DLL" --pair "$PAIR_DIR/pair.json"
                    --baseline "$PAIR_DIR/$FIXTURE_DIR" --final "$WS_OUT/final-src"
                    ${inspection_runtime_args[@]+"${inspection_runtime_args[@]}"})
            fi
            if ! "${inspection_command[@]}" \
                > "$WS_OUT/source-inspection.json" 2> "$WS_OUT/source-inspection.err"; then
                echo "Source inspection failed; preserving the attempt for fail-closed analysis." >&2
            fi
        fi
        extract_metrics "$WS" "$WS_OUT" "$run"
        rm -rf "$WS"
        break
    done
done
