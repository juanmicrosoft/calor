# check-journal-033-null — no-provider `calor check` journal run (#1832)

The #1832 rule: no paid Calor arm runs in a `calor init` workspace until a `calor check`
that follows an edit is journalled as an iteration. This run shows it. No model was called and
nothing was spent.

- Commit: `b39af1cc43e9c3938b7fa852c47568f1ba01bebb` (main, after #2071), with a Release build of `Calor.Compiler` and `Calor.Tasks`.
- Pair `N1-003-csv-row`, arm `calor`, `--initialized-workspace --syntax 0.30 --no-isolation`.
- Agents: `claude` (Part B) and `codex` (Part A, `--agent codex`). Each client was a stub
  executable from `tests/test_agent_drivers.py` (`write_stubs`). The stub appended a newline to
  the `.calr` file, then ran `calor check .`. No provider process was started.
- Result for each agent: the journal holds exactly one record, `cmd: "check"`, `edited: true`.
  `validate-telemetry.sh` reports 1 valid record. The check exits 3 because the unchanged starter
  fails the held-out tests (0 of 20 pass). That is expected and not a harness fault.
- Archived: each run's `journal.jsonl`, as `claude-journal.jsonl` and `codex-journal.jsonl`.
  The full run directories (build outputs, stub transcripts) are not committed.

Reproduce: the `InitializedCheckTests` case in `tests/test_agent_drivers.py` runs the same stub
for all four drivers.
