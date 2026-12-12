#!/usr/bin/env bash
# ============================================================================
# Phase 0 epoch orchestrator: all pairs x both arms x N runs, with pins.
#
# Usage:
#   ./run-epoch.sh --epoch dry-run-001 --runs 3 [--null-agent] [--pairs "W3-001 N1-002"]
#                  [--arms "csharp calor"] [--syntax 0.30] [--edit-mechanism raw]
#   ./run-epoch.sh --epoch <id> --arm-list <arms.json> [--runs N] [--null-agent] [--pairs ...]
#                  [--stage1-cost-guards]
#                  [--oauth-token-file /private/dedicated/token]
#   ... [--agent claude|codex|gemini|copilot]
#
# --agent (#1651) selects the agent driver (agent-drivers.py); default claude,
# whose runs are unchanged. pins.json records the agent, its CLI version and the
# model from the driver's model variable. Stage-1 guards are claude-only.
#
# --syntax 0.30 passes `run-pair.sh --syntax 0.30` to every run (#1766): the
# Calor arm takes its starter, null-agent reference and arm canary from the
# 0.30 inputs, and both arms receive the same specification (its 0.30 copy
# where one exists). Pairs without 0.30 inputs are refused before any run.
#
# --arm-list <file> (#1766) replaces --arms with a JSON array of entries, each a
# label plus the run-pair.sh options of that arm:
#   [{"label": "B", "arm": "calor", "syntax": "0.30", "exemplar": "primer.md",
#     "armLabel": "calor-B", "armRepoRoot": "/src/calor", "calorDll": "...",
#     "agentConfigDir": "/dedicated/client-config", "initializedWorkspace": false}, ...]
# Only `label` (unique, [A-Za-z0-9._+-]) and `arm` (calor|csharp) are required;
# unknown keys are refused, and the syntax is per entry (--syntax and --arms are
# refused with a list). For every pair and every run k it runs each entry once,
# in list order (interleaved), with `--runs 1 --run-offset k-1` into a new
# directory epochs/<id>/arms/<label>/<pair>/run-<k>/. pins.json names every
# entry (with the SHA-256 of any exemplar or calor DLL it selects); it is
# staged as pins.pending.json and promoted after the last run, because
# run-pair.sh refuses an initialized workspace inside a pinned epoch. The
# rollup groups by entry label. The epoch directory must not exist yet.
#
# With --stage1-cost-guards the list must name exactly the registered Stage-1
# arms, in any order: labels A, B-prime, B (arm calor) and csharp (arm csharp),
# displayed as A, B′, B and C#. --pairs must also select exactly the registered
# pairs (registrations/eval-0.30.json design.pairs), in any order:
#   --pairs "N1-003 W3-003 W1-002 W2-003 W2-004"
# Omitting --pairs selects every pair and is refused. Any other arm or pair set
# exits 2 before the epoch exists; epoch-cost-guard.py init repeats both checks
# (exit 4).
#
# CALOR_P0_RUN_PAIR and CALOR_P0_EPOCHS_DIR replace the run-pair.sh path and
# the epochs/ root; both exist for product-free tests and are recorded in
# pins.json when set.
#
# An epoch is one gate's complete paired run (gates doc §0.1). pins.json
# records model IDs, agent-tool version, compiler commit, and suite state.
# Live (non-null) epochs may consume provider quota or incur charges — get
# explicit authorization before running one.
# ============================================================================
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd -P)"

EPOCH=""; RUNS=1; NULL_FLAG=""; PAIR_FILTER=""; EDIT_MECHANISM="raw"; ARMS="csharp calor"
ARMS_SET=0; SYNTAX=""; ARM_LIST=""
STAGE1_COST_GUARDS=0
OAUTH_TOKEN_FILE=""
AGENT="claude"
RUN_PAIR="${CALOR_P0_RUN_PAIR:-$SCRIPT_DIR/run-pair.sh}"
EPOCHS_DIR="${CALOR_P0_EPOCHS_DIR:-$SCRIPT_DIR/epochs}"
while [[ $# -gt 0 ]]; do
    case "$1" in
        --epoch) EPOCH="$2"; shift 2 ;;
        --runs) RUNS="$2"; shift 2 ;;
        --null-agent) NULL_FLAG="--null-agent"; shift ;;
        --stage1-cost-guards) STAGE1_COST_GUARDS=1; shift ;;
        --oauth-token-file)
            [[ -z "$OAUTH_TOKEN_FILE" && -n "${2:-}" ]] || { echo "Missing or duplicate --oauth-token-file" >&2; exit 2; }
            OAUTH_TOKEN_FILE="$2"; shift 2 ;;
        --pairs) PAIR_FILTER="$2"; shift 2 ;;
        --agent) AGENT="$2"; shift 2 ;;
        --edit-mechanism) EDIT_MECHANISM="$2"; shift 2 ;;
        --arms) ARMS="$2"; ARMS_SET=1; shift 2 ;;
        --syntax)
            [[ -z "$SYNTAX" && -n "${2:-}" ]] || { echo "Missing or duplicate --syntax" >&2; exit 2; }
            SYNTAX="$2"; shift 2 ;;
        --arm-list)
            [[ -z "$ARM_LIST" && -n "${2:-}" ]] || { echo "Missing or duplicate --arm-list" >&2; exit 2; }
            ARM_LIST="$2"; shift 2 ;;
        *) echo "Unknown arg: $1" >&2; exit 2 ;;
    esac
done
[[ -n "$EPOCH" ]] || { echo "--epoch <id> required" >&2; exit 2; }
AGENT_JSON="$(python3 "$SCRIPT_DIR/agent-drivers.py" describe "$AGENT" 2>&1)" \
    || { echo "--agent $AGENT: $AGENT_JSON" >&2; exit 2; }
AGENT_MODEL_ENV="$(jq -r .modelEnv <<<"$AGENT_JSON")"
AGENT_ARGS=()
[[ "$AGENT" == "claude" ]] || AGENT_ARGS=(--agent "$AGENT")
if [[ "$AGENT" != "claude" && ( $STAGE1_COST_GUARDS -eq 1 || -n "$OAUTH_TOKEN_FILE" ) ]]; then
    echo "--agent $AGENT: Stage-1 cost guards and OAuth token files belong to the claude driver" >&2
    exit 2
fi
case "$EDIT_MECHANISM" in raw|mcp-file|mcp-node) ;; *) echo "--edit-mechanism must be raw|mcp-file|mcp-node" >&2; exit 2 ;; esac
[[ -z "$SYNTAX" || "$SYNTAX" == "0.30" ]] || { echo "--syntax accepts only 0.30 (got '$SYNTAX')" >&2; exit 2; }
[[ "$RUNS" =~ ^[1-9][0-9]*$ ]] || { echo "--runs must be a positive integer" >&2; exit 2; }
if [[ $STAGE1_COST_GUARDS -eq 1 && ( -z "$ARM_LIST" || $RUNS -lt 2 ) ]]; then
    echo "--stage1-cost-guards requires --arm-list and at least two runs per cell" >&2
    exit 2
fi
if [[ $STAGE1_COST_GUARDS -eq 1 && -z "$NULL_FLAG" ]]; then
    [[ -n "$OAUTH_TOKEN_FILE" && "${CLAUDE_MODEL:-}" == "claude-opus-5-5" ]] \
        || { echo "Stage-1 live admission requires --oauth-token-file and exact CLAUDE_MODEL=claude-opus-5-5." >&2; exit 3; }
elif [[ -n "$OAUTH_TOKEN_FILE" ]]; then
    echo "--oauth-token-file requires guarded non-null Stage-1 execution." >&2
    exit 3
fi

OUT="$EPOCHS_DIR/$EPOCH"
# Measured before this epoch writes anything, so its own output is not counted.
SUITE_DIRTY="$(git -C "$REPO_ROOT" status --porcelain "$SCRIPT_DIR" | wc -l | tr -d ' ')"
OVERRIDES_JSON="$(jq -n --arg rp "${CALOR_P0_RUN_PAIR:-}" --arg ed "${CALOR_P0_EPOCHS_DIR:-}" \
    '{} + (if $rp != "" then {runPairOverride: $rp} else {} end)
        + (if $ed != "" then {epochsDirOverride: $ed} else {} end)')"

# Pins (gates doc §1)
CALOR_P0_EPOCH_SDK="$(dotnet --version)" && [[ -n "$CALOR_P0_EPOCH_SDK" ]] \
    || { echo "INVALID: cannot resolve the scoring SDK in $PWD" >&2; exit 3; }
export CALOR_P0_EPOCH_SDK
write_pins() {
local agent_version
if [[ $STAGE1_COST_GUARDS -eq 1 && -z "$NULL_FLAG" ]]; then
    agent_version="pending-in-sandbox-admission"
else
    agent_version="$(python3 "$SCRIPT_DIR/agent-drivers.py" version "$AGENT" | jq -r '.version // "unavailable"')"
fi
jq -n \
    --arg compiler_commit "$(git -C "$REPO_ROOT" rev-parse HEAD)" \
    --arg suite_dirty "$SUITE_DIRTY" \
    --arg agent_version "$agent_version" \
    --arg sdk "$CALOR_P0_EPOCH_SDK" \
    --arg model "${!AGENT_MODEL_ENV:-default}" \
    --arg agent "$AGENT" \
    --arg date "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
    --arg null "${NULL_FLAG:-live}" \
    --arg mech "$EDIT_MECHANISM" \
    '{compilerCommit:$compiler_commit, suiteDirtyFiles:($suite_dirty|tonumber),
      sdkVersion:$sdk, agentVersion:$agent_version, modelPin:$model, startedAt:$date, mode:$null,
      editMechanism:$mech, telemetrySchema:"loop-telemetry/4"}
     | if $agent == "claude" then . else . + {agent:$agent} end'
}

selected_pairs() {
    local pair_json pair_dir
    for pair_json in "$SCRIPT_DIR"/pairs/*/pair.json; do
        pair_dir="$(dirname "$pair_json")"
        if [[ -n "$PAIR_FILTER" ]] && ! grep -q "$(basename "$pair_dir" | cut -d- -f1-2)" <<< "$PAIR_FILTER"; then
            continue
        fi
        printf '%s\n' "$pair_dir"
    done
}

# Refuse before the first run when a selected pair has no 0.30 inputs for an arm
# that asks for them (e.g. the PP-W W-00x pairs have no active-syntax mirror).
SYNTAX_REFUSALS=""
preflight_syntax() {
    local pair_dir="$1" arm="$2" syntax="$3" err
    if ! err="$(python3 "$SCRIPT_DIR/harness-capture.py" active-syntax "$pair_dir" "$arm" "$arm" "$syntax" 2>&1 >/dev/null)"; then
        SYNTAX_REFUSALS+="  $(basename "$pair_dir") arm $arm: ${err:-refused}"$'\n'
    fi
}
refuse_syntax_failures() {
    [[ -z "$SYNTAX_REFUSALS" ]] && return 0
    printf 'INVALID: --syntax inputs were refused before any run:\n%s' "$SYNTAX_REFUSALS" >&2
    exit 3
}

if [[ -n "$ARM_LIST" ]]; then
    [[ $ARMS_SET -eq 0 && -z "$SYNTAX" ]] \
        || { echo "--arm-list replaces --arms and --syntax: set arm and syntax per entry" >&2; exit 2; }
    [[ -f "$ARM_LIST" ]] || { echo "--arm-list file not found: $ARM_LIST" >&2; exit 2; }
    problems="$(jq -sr '
        def keys_ok: ["label","arm","armLabel","exemplar","armRepoRoot","calorDll","syntax","initializedWorkspace","agentConfigDir"];
        if length != 1 then error("the arm list must contain exactly one JSON array") else .[0] end |
        if type != "array" or length == 0 then "the arm list must be a non-empty JSON array"
        else
          (to_entries[] | .key as $i | .value |
            if type != "object" then "entry \($i) is not an object"
            else
              ((keys - keys_ok)[] | "entry \($i): unknown key \(.)"),
              (if (.label | type) != "string" or (.label | test("^[A-Za-z0-9][A-Za-z0-9._+-]*$") | not)
               then "entry \($i): label must match [A-Za-z0-9][A-Za-z0-9._+-]*" else empty end),
              (if .arm != "calor" and .arm != "csharp" then "entry \($i): arm must be calor or csharp" else empty end),
              ((["armLabel","exemplar","armRepoRoot","calorDll","syntax","agentConfigDir"][]) as $k
                | select(has($k) and ((.[$k] | type) != "string" or .[$k] == ""))
                | "entry \($i): \($k) must be a non-empty string"),
              (if has("syntax") and .syntax != "0.30" then "entry \($i): syntax accepts only 0.30" else empty end),
              (if has("initializedWorkspace") and (.initializedWorkspace | type) != "boolean"
               then "entry \($i): initializedWorkspace must be a boolean" else empty end),
              (if .initializedWorkspace == true and (.arm != "calor" or has("armLabel"))
               then "entry \($i): initializedWorkspace requires arm calor and no armLabel" else empty end)
            end),
          (map(.label?) | group_by(.)[] | select(length > 1) | "duplicate label: \(.[0])")
        end' "$ARM_LIST" 2>&1)" || { echo "--arm-list is not valid JSON: $problems" >&2; exit 2; }
    [[ -z "$problems" ]] || { printf 'Invalid --arm-list:\n%s\n' "$problems" >&2; exit 2; }
    if [[ $STAGE1_COST_GUARDS -eq 1 ]]; then
        # Exactly the registered Stage-1 arms; epoch-cost-guard.py init repeats this check.
        problems="$(jq -r '{"A": "calor", "B-prime": "calor", "B": "calor", "csharp": "csharp"} as $required
            | . as $list
            | (($required | keys_unsorted[]) as $label
                | ([$list[] | select(.label == $label)] | length) as $count
                | select($count != 1)
                | "label \($label) must appear exactly once (found \($count))"),
              ($list[] | .label as $label | .arm as $arm
                | if ($required | has($label) | not) then "unexpected label \($label)"
                  elif $required[$label] != $arm then "label \($label) must use arm \($required[$label]), not \($arm)"
                  else empty end)' "$ARM_LIST")"
        [[ -z "$problems" ]] || {
            printf 'Invalid Stage-1 --arm-list: --stage1-cost-guards requires exactly the labels A, B-prime, B and csharp, with csharp on arm csharp and A, B-prime and B on arm calor:\n%s\n' "$problems" >&2
            exit 2
        }
    fi
    [[ ! -e "$OUT" && ! -L "$OUT" ]] || { echo "--arm-list requires a new epoch directory: $OUT exists" >&2; exit 2; }
    n_entries="$(jq length "$ARM_LIST")"
    # Collected first: run-pair.sh must not inherit (and drain) the pair list on stdin.
    pair_dirs=()
    while IFS= read -r pair_dir; do pair_dirs+=("$pair_dir"); done < <(selected_pairs)
    if [[ $STAGE1_COST_GUARDS -eq 1 ]]; then
        # Exactly the registered Stage-1 pairs; epoch-cost-guard.py init repeats this check.
        selected_ids="$(for pair_dir in ${pair_dirs[@]+"${pair_dirs[@]}"}; do jq -r .id "$pair_dir/pair.json"; done)"
        problems="$(jq -rn --arg selected "$selected_ids" '
            ["N1-003-csv-row", "W3-003-kv-journal", "W1-002-usage-billing",
             "W2-003-window-stats", "W2-004-interval-clip"] as $required
            | ($selected | split("\n") | map(select(. != ""))) as $ids
            | ($required[] | . as $pair | select($ids | index($pair) | not) | "missing pair \($pair)"),
              ($ids[] | . as $pair | select($required | index($pair) | not) | "unexpected pair \($pair)"),
              ($ids | group_by(.)[] | select(length > 1) | "duplicate pair \(.[0])")')"
        [[ -z "$problems" ]] || {
            printf 'Invalid Stage-1 pair set: --stage1-cost-guards requires --pairs to select exactly N1-003-csv-row, W3-003-kv-journal, W1-002-usage-billing, W2-003-window-stats and W2-004-interval-clip:\n%s\n' "$problems" >&2
            exit 2
        }
    fi
    for (( i=0; i<n_entries; i++ )); do
        entry_syntax="$(jq -r --argjson i "$i" '.[$i].syntax // ""' "$ARM_LIST")"
        [[ -n "$entry_syntax" ]] || continue
        entry_arm="$(jq -r --argjson i "$i" '.[$i].arm' "$ARM_LIST")"
        for pair_dir in ${pair_dirs[@]+"${pair_dirs[@]}"}; do
            preflight_syntax "$pair_dir" "$entry_arm" "$entry_syntax"
        done
    done
    refuse_syntax_failures

    # Name every entry, with the SHA-256 of each selected file.
    entries_json="[]"
    for (( i=0; i<n_entries; i++ )); do
        entry="$(jq -c --argjson i "$i" '.[$i]' "$ARM_LIST")"
        config="$(jq -r '.agentConfigDir // ""' <<<"$entry")"
        [[ -z "$OAUTH_TOKEN_FILE" || -z "$config" ]] \
            || { echo "Stage-1 OAuth admission requires a fresh client home, not agentConfigDir." >&2; exit 3; }
        [[ -z "$config" || -d "$config" ]] \
            || { echo "--arm-list entry $i: agentConfigDir must name an existing directory" >&2; exit 2; }
        hashes="{}"
        for key in exemplar calorDll; do
            file="$(jq -r --arg k "$key" '.[$k] // ""' <<<"$entry")"
            [[ -n "$file" ]] || continue
            [[ -f "$file" ]] || { echo "--arm-list entry $i: $key not found: $file" >&2; exit 2; }
            sha="$(shasum -a 256 "$file" | cut -d' ' -f1)"
            hashes="$(jq -c --arg k "${key}Sha256" --arg v "$sha" '. + {($k): $v}' <<<"$hashes")"
        done
        entries_json="$(jq -c --argjson e "$entry" --argjson h "$hashes" '. + [$e + $h]' <<<"$entries_json")"
    done

    if [[ -n "$OAUTH_TOKEN_FILE" ]]; then
        token_roots=("$REPO_ROOT" "$EPOCHS_DIR")
        while IFS= read -r -d '' root; do token_roots+=("$root"); done < <(
            jq -j '.[] | select(has("armRepoRoot")) | .armRepoRoot + "\u0000"' "$ARM_LIST")
        python3 "$SCRIPT_DIR/arm-isolation.py" token-file "$OAUTH_TOKEN_FILE" "${token_roots[@]}"
    fi

    mkdir -p "$OUT/arms"
    write_pins | jq --argjson entries "$entries_json" --argjson o "$OVERRIDES_JSON" \
        --argjson guarded "$STAGE1_COST_GUARDS" \
        '. + {armList: $entries} + $o
         | if $guarded == 1 then . + {costGuards:"stage1-api-price-equivalent",
             executionOrder:"round-pair-arm", invalidRetries:0} else . end' > "$OUT/pins.pending.json"

    if [[ $STAGE1_COST_GUARDS -eq 1 ]]; then
        pair_ids=()
        for pair_dir in ${pair_dirs[@]+"${pair_dirs[@]}"}; do
            pair_ids+=("$(jq -r .id "$pair_dir/pair.json")")
        done
        python3 "$SCRIPT_DIR/epoch-cost-guard.py" init "$OUT/cost-guard.json" \
            "$OUT/pins.pending.json" "$RUNS" ${pair_ids[@]+"${pair_ids[@]}"}
    fi

    run_entry() {
        local pair_dir="$1" k="$2" i="$3" pair_id label arm entry_args=() rc=0 slot
        pair_id="$(jq -r .id "$pair_dir/pair.json")"
        label="$(jq -r --argjson i "$i" '.[$i].label' "$ARM_LIST")"
        arm="$(jq -r --argjson i "$i" '.[$i].arm' "$ARM_LIST")"
        while IFS= read -r -d '' a; do entry_args+=("$a"); done < <(jq -j --argjson i "$i" '
            .[$i] | [
              (if has("armLabel") then "--arm-label", .armLabel else empty end),
              (if has("exemplar") then "--exemplar", .exemplar else empty end),
              (if has("armRepoRoot") then "--arm-repo-root", .armRepoRoot else empty end),
              (if has("calorDll") then "--calor-dll", .calorDll else empty end),
              (if has("agentConfigDir") then "--agent-config-dir", .agentConfigDir else empty end),
              (if has("syntax") then "--syntax", .syntax else empty end),
              (if .initializedWorkspace == true then "--initialized-workspace" else empty end)
            ] | map(. + "\u0000") | join("")' "$ARM_LIST")
        [[ $STAGE1_COST_GUARDS -eq 0 ]] || entry_args+=(--no-invalid-retries)
        [[ -z "$OAUTH_TOKEN_FILE" ]] || entry_args+=(--oauth-token-file "$OAUTH_TOKEN_FILE")
        echo "=== $pair_id / $label / run $k ==="
        slot="$OUT/arms/$label/$pair_id/run-$k"
        "$RUN_PAIR" --pair "$pair_dir" --arm "$arm" --runs 1 --run-offset "$((k - 1))" \
            --edit-mechanism "$EDIT_MECHANISM" \
            ${AGENT_ARGS[@]+"${AGENT_ARGS[@]}"} \
            ${entry_args[@]+"${entry_args[@]}"} \
            $NULL_FLAG --out "$slot" \
            | jq -c --unbuffered --arg label "$label" \
                '{label: $label, pair, arm, run, taskSuccess, escapedBugs, iterationsToGreen, censored}' || rc=$?
        if [[ $STAGE1_COST_GUARDS -eq 1 ]]; then
            if [[ -n "$OAUTH_TOKEN_FILE" ]]; then
                [[ $rc -ne 3 ]] || return 3
                python3 "$SCRIPT_DIR/arm-isolation.py" billing-check "$slot" "$CLAUDE_MODEL" \
                    --pins "$OUT/pins.pending.json"
            fi
            python3 "$SCRIPT_DIR/epoch-cost-guard.py" record "$OUT/cost-guard.json" \
                "$slot" "$pair_id" "$label" "$k" "$rc"
        fi
        return "$rc"
    }

    if [[ $STAGE1_COST_GUARDS -eq 1 ]]; then
        for (( k=1; k<=RUNS; k++ )); do
            for pair_dir in ${pair_dirs[@]+"${pair_dirs[@]}"}; do
                for (( i=0; i<n_entries; i++ )); do run_entry "$pair_dir" "$k" "$i"; done
            done
        done
    else
        for pair_dir in ${pair_dirs[@]+"${pair_dirs[@]}"}; do
            for (( k=1; k<=RUNS; k++ )); do
                for (( i=0; i<n_entries; i++ )); do run_entry "$pair_dir" "$k" "$i"; done
            done
        done
    fi

    mv "$OUT/pins.pending.json" "$OUT/pins.json"
    results=()
    while IFS= read -r -d '' f; do results+=("$f"); done < <(find "$OUT/arms" -name result.json -print0 | sort -z)
    if [[ ${#results[@]} -eq 0 ]]; then
        echo "[]" > "$OUT/rollup.json"
    else
        jq -n '[inputs | . + {label: (input_filename | capture("/arms/(?<l>[^/]+)/").l)}]
            | group_by(.label) | map({label: .[0].label, arm: .[0].arm,
                runs: length,
                successRate: ((map(select(.taskSuccess)) | length) / length),
                meanEscaped: (map(.escapedBugs) | add / length),
                censoredFraction: ((map(select(.censored)) | length) / length)})' \
            "${results[@]}" > "$OUT/rollup.json"
    fi
    echo "--- rollup ---"; cat "$OUT/rollup.json"
    exit 0
fi

if [[ -n "$SYNTAX" ]]; then
    while IFS= read -r pair_dir; do
        for arm in $ARMS; do preflight_syntax "$pair_dir" "$arm" "$SYNTAX"; done
    done < <(selected_pairs)
    refuse_syntax_failures
fi

mkdir -p "$OUT"
SYNTAX_ARGS=()
[[ -z "$SYNTAX" ]] || SYNTAX_ARGS=(--syntax "$SYNTAX")
write_pins | jq --arg syntax "$SYNTAX" --argjson o "$OVERRIDES_JSON" \
    '. + (if $syntax != "" then {syntax: $syntax} else {} end) + $o' > "$OUT/pins.json"

for pair_json in "$SCRIPT_DIR"/pairs/*/pair.json; do
    pair_dir="$(dirname "$pair_json")"
    pair_id="$(jq -r .id "$pair_json")"
    if [[ -n "$PAIR_FILTER" ]] && ! grep -q "$(basename "$pair_dir" | cut -d- -f1-2)" <<< "$PAIR_FILTER"; then
        continue
    fi
    # --arms restricts the arm set (e.g. "calor" for a single-arm variance
    # epoch like the D4.5 feasibility dry-run — a variance estimate, not a
    # comparison; default remains both arms for paired epochs)
    for arm in $ARMS; do
        echo "=== $pair_id / $arm ==="
        # --unbuffered: when the driver's stdout is a log file, block
        # buffering otherwise holds per-run result lines inside jq for the
        # whole epoch (ws2-exit-e2e-001 debugging: stderr INVALID lines
        # appeared while every result line sat invisible in the buffer).
        "$RUN_PAIR" --pair "$pair_dir" --arm "$arm" --runs "$RUNS" \
            --edit-mechanism "$EDIT_MECHANISM" \
            ${AGENT_ARGS[@]+"${AGENT_ARGS[@]}"} \
            ${SYNTAX_ARGS[@]+"${SYNTAX_ARGS[@]}"} \
            $NULL_FLAG --out "$OUT" | jq -c --unbuffered '{pair,arm,run,taskSuccess,escapedBugs,iterationsToGreen,censored}'
    done
done

# Roll-up
# (division fully parenthesized: jq 1.7 rejects `(A) / B` as an object value)
find "$OUT" -name result.json -exec cat {} + | jq -s \
    'group_by(.arm) | map({arm: .[0].arm,
        runs: length,
        successRate: ((map(select(.taskSuccess)) | length) / length),
        meanEscaped: (map(.escapedBugs) | add / length),
        censoredFraction: ((map(select(.censored)) | length) / length)})' \
    > "$OUT/rollup.json"
echo "--- rollup ---"; cat "$OUT/rollup.json"
