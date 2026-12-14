# REPORT — per-agent runs (#1811): Codex not measured; Gemini and Copilot declined

**Outcome per agent, as the 0.33 record (`docs/plans/0.33-paid-run-registration.md`, Annex
A-1.15) registers them:**

| Agent | Outcome | Reason |
|---|---|---|
| Codex | **not measured** | Both registered collections were ended by the registered isolation abort before 30 slots. The cause was a gap in the harness's Seatbelt profile (below), not the agent or the language. No outcome of any Codex run was read. |
| Gemini | **declined** | `Declined: 2026-12-12, Part A, Gemini, no unattended $0 subscription route (CLI not installed; sign-in is interactive)` |
| Copilot | **declined** | `Declined: 2026-12-12, Part A, Copilot, premium requests may bill and a $0 overage cannot be verified unattended` |

No Calor-to-C# ratio, success rate or diagnostic list exists for any agent in this issue. None
is reported, and nothing here compares agents with each other or with any other epoch.

## Cause: startup reads of the shells that agent CLIs launch

The arm-isolation profile (#1762) denies every read outside an allowlist. The shells and tools
that Codex launches for each command (`bash`, `sh`, `git`) read macOS system-configuration paths
when they start. These include the unified-logging filter, the timezone database, the dtrace
helper, the shell-selector link and the controlling terminal. The profile did not allow them.
The registration counts a recorded Seatbelt denial as an isolation violation and an abort
trigger, so each such read ended the collection. No denial involved the checkout, a reference
or held-out file, the product or the network.

| Collection | Commit | Stopped at | Denials (process: operation, path) |
|---|---|---|---|
| `codex-a1-033b` | `c57f3b632` | round 4, `N1-003-csv-row/csharp/run-4`, after 18 valid slots | `bash`: read `/Library/Preferences/Logging/com.apple.diagnosticd.filter.plist`; `bash`: metadata `/private/var/db/timezone/zoneinfo` (×2); `git`: read `/dev/dtracehelper` |
| `codex-a1-033c` | `bd9ef29eb` (#2100) | round 1, `N1-003-csv-row/calor+initialized/run-1`, attempt 2 of the epoch | `sh`: metadata `/private/var/select/sh`; `bash`: read `/dev/tty` |

`codex-a1-033b` was voided unread under the record's dated section. #2100 allowlisted its three
paths, read-only. The record had fixed, before `codex-a1-033c` started, that another
profile-class denial would leave Codex "not measured" with no second void. The paths found in
`codex-a1-033c` are being allowlisted, read-only, for the Rust reading (#1831) before it is
pinned. They come too late for Codex.

## Pins

| Field | Value |
|---|---|
| Client | `codex-cli 0.172.0`, the exact release package `rust-v0.172.0` (`codex-package-aarch64-apple-darwin.tar.gz`, sha256 `0970016d48209a09c4039139629ed79b4a31c5e3d864e792c043419d98fa6466`), installed side by side. The operator's Homebrew `codex` had auto-updated to 0.177.4 and was not used. |
| Model, effort | `-m gpt-6.2-sol`, `-c model_reasoning_effort="medium"` (#2092). The client does not report the model it served. The model-mismatch trigger could not be checked on this CLI, as the record states. |
| Route | ChatGPT subscription login in a dedicated `CODEX_HOME`, with no API-key variable in the environment. Actual charge: $0. The client reports no cost. |
| Isolation | Seatbelt. `--heuristic-outside-read flag` from the second pilot on (#2097, recorded in the 0.33 record). |
| Arms, pairs | `csharp`; `calor` in the `calor init --ai codex` workspace (`calor-init`, label `calor+initialized`, #2092). Pairs `N1-003-csv-row`, `W3-003-kv-journal`, `W2-003-window-stats`, 5 runs per arm registered. |

## Every collection, against the run-count ceiling

The binding limit was 99 attempts, which covered 30 registered slots, the pilots and the #709
smoke run.

| Collection | Commit | Kind | Attempts | Status |
|---|---|---|---|---|
| `codex-a1-033-null` | `1d9a846bb` | zero-cost pass | 6 (not counted) | complete, 6/6 valid |
| `codex-a1-033-pilot` | `1d9a846bb` | pilot | 6 | 5 invalid on transcript-heuristic outside-reads with 0 denials; led to #2097 |
| `codex-a1-033b-null` | `c57f3b632` | zero-cost pass | 6 (not counted) | complete, 6/6 valid |
| `codex-a1-033b-pilot` | `c57f3b632` | pilot | 2 | 2/2 valid, 0 denials |
| `codex-a1-033b` | `c57f3b632` | registered epoch | 19 | stopped-isolation; **void, unread** |
| `codex-a1-033c-null` | `bd9ef29eb` | zero-cost pass | 6 (not counted) | complete, 6/6 valid |
| `codex-a1-033c-pilot` | `bd9ef29eb` | pilot | 2 | 2/2 valid, 0 denials |
| `codex-a1-033c` | `bd9ef29eb` | registered epoch | 2 | stopped-isolation; **incomplete** |
| **Total counted** | | | **31 of 99** | |

Zero-cost passes ran before each paid run at the same commit. An earlier zero-run attempt of
`codex-a1-033-null` stopped at its canary when a separate track's runaway process exhausted the
host's process limit. It was discarded and rerun. Every pin line was committed to #2095 before
the runs at that commit.

## Archive

Each directory holds the following, with local paths and UUIDs replaced by placeholders:
- `pins.json`, `collection.json` and `spend.jsonl`;
- per attempt, `isolation.json` (validity, denials, flagged probes).

No `result.json`, journal or transcript is committed. The record voids or leaves unread every
Codex outcome, so none is published.

## Hand-over to #1846

Nothing to hand over from Codex: no outcome was read, so no diagnostic list exists. Gemini and
Copilot were declined.
