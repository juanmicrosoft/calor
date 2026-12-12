# example-bank-before-kv-journal-null

Zero-cost null-agent run for #1835 part 4: the `before` arm of the example-bank comparison on
`W3-003-kv-journal`. `--null-agent` applies the pair's reference solution and calls no model, so this
run proves the plumbing only; it measures nothing about the bank.

- Arm product: commit `e699f73973a57d6bc73b648b3895f6b0420765a6` (the commit before the first bank commit)
- Workspace: set up by that commit's real `calor init` (`--initialized-workspace`)
- Result: `nullAgent: true`, `taskSuccess: true`, `invalid: false`

Command, run from the repository root after `dotnet build src/Calor.Tasks/Calor.Tasks.csproj -c Release`
in the arm root, with `TMPDIR` set to a directory outside the checkout that holds a copy of
`global.json`:

```bash
bench/phase0-agent-native/run-pair.sh --pair bench/phase0-agent-native/pairs/W3-003-kv-journal \
  --arm calor --null-agent --initialized-workspace --syntax 0.30 \
  --calor-dll <worktree at e699f7397>/src/Calor.Compiler/bin/Release/net10.0/calor.dll \
  --arm-repo-root <worktree at e699f7397> --out bench/phase0-agent-native/epochs/example-bank-before-kv-journal-null
```

Only `result.json` and `initialization.json` are kept; the full run output is not committed.
