# Agent transcript samples (#1651)

Sanitised samples the driver normalisers are tested on (`tests/test_agent_drivers.py`).
None was recorded from a live run: no paid or subscription run was authorised for #1651.

| File | Source |
|---|---|
| `codex.jsonl` | Hand-built from the documented `codex exec --json` event stream (thread, turn and item events; `turn.completed.usage`), Codex CLI 0.172.0 |
| `gemini.jsonl` | Hand-built from the documented Gemini CLI headless `--output-format stream-json` events (`init`, `message`, `tool_use`, `tool_result`, `result.stats`) |
| `copilot.jsonl` | Hand-built following the Copilot CLI session event names (`assistant.message` with `toolRequests`, `tool.execution_complete`); the `--output-format json` stream of 1.0.124 is not documented in its help |
| `copilot-usage.json` | Hand-built from `copilot help billing`, which documents the `--usage-output-file` fields (`totalNanoAiu`, `totalPremiumRequestCost`, `modelMetrics`, `agentMetrics`) |
| `calor-journal.jsonl` | Hand-built in the format `calor-wrapper.py` writes, following the #1820 journal samples |
