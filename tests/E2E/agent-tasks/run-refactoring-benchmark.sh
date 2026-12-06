#!/usr/bin/env bash
# ============================================================================
# Calor vs C# Refactoring Benchmark
# ============================================================================
#
# Reports observed refactoring task counts for the two current-checkout arms.
#
# Usage:
#   ./run-refactoring-benchmark.sh              # Full benchmark (40 tasks)
#   ./run-refactoring-benchmark.sh --quick      # Single run per task (faster)
#   ./run-refactoring-benchmark.sh --category extract  # Specific category
#   ./run-refactoring-benchmark.sh --verbose    # Debug output
#
# ============================================================================

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Source helper library
source "$SCRIPT_DIR/lib/helpers.sh"

# ============================================================================
# CONFIGURATION
# ============================================================================

# Note: SCRIPT_DIR is overwritten by helpers.sh, so we save it here
BENCHMARK_SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RESULTS_DIR="$BENCHMARK_SCRIPT_DIR/benchmark-results"
TIMESTAMP=$(date +%Y%m%d_%H%M%S)
CALOR_RESULTS="$RESULTS_DIR/calor-$TIMESTAMP.json"
CSHARP_RESULTS="$RESULTS_DIR/csharp-$TIMESTAMP.json"
REPORT_FILE="$RESULTS_DIR/comparison-$TIMESTAMP.md"

# ============================================================================
# RESULT TRACKING
# Note: Using simple variables instead of associative arrays for bash 3.x compatibility
# ============================================================================

TOTAL_CALOR_PASS=0
TOTAL_CALOR_FAIL=0
TOTAL_CSHARP_PASS=0
TOTAL_CSHARP_FAIL=0

# ============================================================================
# BENCHMARK FUNCTIONS
# ============================================================================

# Initialize results directory
init_results() {
    mkdir -p "$RESULTS_DIR"
    log_info "Results will be saved to: $RESULTS_DIR"
}

# Run benchmark for a specific language
# Usage: run_language_benchmark "calor|csharp" "category" "single_run"
run_language_benchmark() {
    local lang="$1"
    local category="${2:-}"
    local single_run="${3:-false}"

    log_info "Running $lang refactoring benchmark..."

    # Build filter pattern: matches task IDs like "refactor-extract-simple-calor"
    local filter_pattern="$lang"
    if [[ -n "$category" ]]; then
        # Filter by sub-category within refactoring-benchmark
        # e.g., "sig" matches "refactor-sig-*-calor"
        filter_pattern="$category.*$lang"
    fi

    local args=("--category" "refactoring-benchmark" "--filter" "$filter_pattern")

    if [[ "$single_run" == "true" ]]; then
        args+=("--single-run")
    fi

    # Run the tests and capture output
    # Note: Use AGENT_TASKS_DIR since SCRIPT_DIR is overwritten by helpers.sh
    local output
    output=$("$AGENT_TASKS_DIR/run-agent-tests.sh" "${args[@]}" 2>&1) || true

    echo "$output"
}

# Parse results from test output
# Usage: parse_results "output" "calor|csharp"
parse_results() {
    local output="$1"
    local lang="$2"

    # Extract pass/fail counts from output
    local passed failed
    passed=$(awk '/^Passed:[[:space:]]+[0-9]+[[:space:]]*$/ {print $2}' <<< "$output")
    failed=$(awk '/^Failed:[[:space:]]+[0-9]+[[:space:]]*$/ {print $2}' <<< "$output")
    if ! [[ "$passed" =~ ^[0-9]+$ && "$failed" =~ ^[0-9]+$ ]]; then
        log_fail "$lang: expected exactly one Passed and one Failed count" >&2
        return 1
    fi

    if [[ "$lang" == "calor" ]]; then
        TOTAL_CALOR_PASS=$passed
        TOTAL_CALOR_FAIL=$failed
    else
        TOTAL_CSHARP_PASS=$passed
        TOTAL_CSHARP_FAIL=$failed
    fi

    log_info "$lang results: $passed passed, $failed failed"
}

# Generate comparison report
generate_report() {
    cat > "$REPORT_FILE" << EOF
# After-only refactoring results: current Calor and C#

**Generated:** $(date)
**Test Run ID:** $TIMESTAMP

These task counts are excluded from claims that either language performs better.
The arms do not share an independently specified task set and verifier, and no
analysis was registered before the run. No pre-0.30 arm is included here.

| Metric | Calor | C# |
|--------|-------|-----|
| Tasks Passed | $TOTAL_CALOR_PASS | $TOTAL_CSHARP_PASS |
| Tasks Failed | $TOTAL_CALOR_FAIL | $TOTAL_CSHARP_FAIL |

## Raw Results

- Calor results: \`$CALOR_RESULTS\`
- C# results: \`$CSHARP_RESULTS\`
EOF

    log_info "Report generated: $REPORT_FILE"
}

# ============================================================================
# USAGE
# ============================================================================

print_benchmark_usage() {
    cat << EOF
Calor vs C# Refactoring Benchmark

Usage: $0 [OPTIONS]

Options:
  --quick           Run each task once (no majority voting) - faster
  --category <cat>  Run specific category: extract, rename, inline, move, contract, signature
  --verbose         Enable verbose debug output
  --help            Show this help message

Examples:
  $0                     # Full benchmark (40 tasks, 3 runs each)
  $0 --quick             # Quick run (40 tasks, 1 run each)
  $0 --category extract  # Only extract-method tasks
  $0 --verbose           # With debug output

Output:
  Results are saved to: $RESULTS_DIR/
  - comparison-<timestamp>.md  - Comparison report
  - calor-<timestamp>.json     - Raw Calor results
  - csharp-<timestamp>.json    - Raw C# results
EOF
}

# ============================================================================
# MAIN
# ============================================================================

main() {
    local quick=false
    local category=""
    VERBOSE=false

    # Parse arguments
    while [[ $# -gt 0 ]]; do
        case $1 in
            --quick)
                quick=true
                shift
                ;;
            --category)
                category="$2"
                shift 2
                ;;
            --verbose|-v)
                VERBOSE=true
                export VERBOSE
                shift
                ;;
            --help|-h)
                print_benchmark_usage
                exit 0
                ;;
            *)
                echo "Unknown option: $1"
                print_benchmark_usage
                exit 1
                ;;
        esac
    done

    echo ""
    echo "============================================"
    echo "Calor vs C# Refactoring Benchmark"
    echo "============================================"
    echo ""

    # Initialize
    check_jq
    init_results

    local single_run="false"
    if $quick; then
        single_run="true"
        log_info "Running in quick mode (single run per task)"
    else
        log_info "Running in full mode (3 runs per task with majority voting)"
    fi
    echo ""

    # Run Calor benchmark
    echo "============================================"
    echo "Phase 1: Calor Refactoring Tasks"
    echo "============================================"
    local calor_output
    calor_output=$(run_language_benchmark "calor" "$category" "$single_run")
    echo "$calor_output" > "$CALOR_RESULTS"
    parse_results "$calor_output" "calor"
    echo ""

    # Run C# benchmark
    echo "============================================"
    echo "Phase 2: C# Refactoring Tasks"
    echo "============================================"
    local csharp_output
    csharp_output=$(run_language_benchmark "csharp" "$category" "$single_run")
    echo "$csharp_output" > "$CSHARP_RESULTS"
    parse_results "$csharp_output" "csharp"
    echo ""

    # Generate comparison report
    generate_report

    # Print summary
    cat "$REPORT_FILE"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    main "$@"
fi
