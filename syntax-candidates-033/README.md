# 0.33 spelling-confirmation payloads (#1646, #1797)

Data only. No workflow executes anything in this commit.

- `manifest.json`: the `scripts/count_tokens.py` schema-1 manifest, baseline `current`.
- Population: the 0.30 run C population (payload commit 42454067e), arms `current` and `infix`
  only, byte-identical. It is a reproduction control: its counts should equal runs A-C.
- `probes-033/<probe>/<arm>.txt`: one probe per row of the "Measured choices" table of
  `docs/design/0.30-syntax-token-decision.md` (rows 1-36; rows 6 and 24 share one probe), the
  never-measured `match` heads and typed pattern, and the #1797 union candidates.
- Every `current` arm except the `u1797-*` probes is the shipped 0.30 spelling in a complete
  module. Each was compiled with `dotnet calor.dll --input probe.calr --output probe.g.cs`
  using the compiler built from tag v0.30.0 and the compiler at the tool commit; all succeeded.
- Every other arm changes only the spelling under test. Those arms, and all `u1797-*` arms, are
  token-measurement text, not compiler-accepted syntax.
- `generate.py` wrote this directory from the run C population; it is provenance, not executed.
