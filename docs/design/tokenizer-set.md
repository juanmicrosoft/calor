# Tokenizer-set tooling (#1799)

These tools count one payload manifest with each tokenizer of the set chosen under #1785 part B
(`docs/design/0.32-breaking-window.md`, "The spelling rule"). Counting is not an agent run: no
counter sends a completion, generation or agent request.

**Set narrowed 2026-12-12 (maintainer):** "Narrow the set to Anthropic (Claude) + o200k; record
Gemini and Copilot as not measurable, so #1646 and #1797 can close". The rule's set is now
Anthropic `count_tokens` and `o200k_base`. The Gemini counter stays available but disabled, for a
later edition that names a model.

## One manifest for every tokenizer

Every counter reads the manifest format of `scripts/count_tokens.py` (schema version 1: a
41-file population of samples, their variants and optional probes). The sibling counters import
its validation, so they accept and reject exactly the same manifests and print the same
`inputs_sha256` for the same bytes. The manifest's `target_model` names the Anthropic model only;
each other counter takes its own model or encoding as an argument and writes it into its results.

Each counter writes a results file in the shape `count_tokens.py --output` writes. Each payload
gets an `input_tokens` count and a `delta_tokens` difference from the manifest's baseline variant.
Results are written only after every payload is counted. A missing key, a failed request or a
digest mismatch writes no results file and leaves an earlier file untouched.

## The tokenizer table

Tool commit: `99fffaee216bbe56c49708a75d8c205ab94c14ec`.

| Member | Model or encoding | Offline or key | Command or workflow | Charges for counting |
|---|---|---|---|---|
| Anthropic `count_tokens` (primary) | Claude Opus 5.5, `TARGET_MODEL` in `.github/workflows/syntax-token-count.yml` | Key: environment `anthropic-count-tokens`, secret `ANTHROPIC_API_KEY` | `scripts/count_tokens.py`, dispatched by `syntax-token-count.yml` | Free of token charges, per `docs/design/0.30-syntax-token-decision.md:13` |
| OpenAI `o200k_base` | `o200k_base`, through `TiktokenTokenizer.CreateForModel("gpt-4o")` in `Microsoft.ML.Tokenizers` 2.0.1 with the embedded `Data.O200kBase` 2.0.1 data | Offline: no key, no network | `python3 scripts/count_tokens_o200k.py MANIFEST --output o200k.json` after `dotnet build tools/calor-o200k-count/CalorO200kCount.csproj -c Release` | None: runs locally |
| Google Gemini `countTokens` (not in the set since 2026-12-12: not measurable) | **Not named.** #1785 names no Gemini model; `GEMINI_MODEL` in the workflow is empty, so the workflow fails in preflight | Key: environment `google-count-tokens` (must be created and protected first), secret `GEMINI_API_KEY` | `scripts/count_tokens_gemini.py --model MODEL`, dispatched by `.github/workflows/syntax-token-count-gemini.yml` | Not verified |
| Copilot (not in the set since 2026-12-12: not measurable) | **Not named.** #1785 names no Copilot model | Depends on the model | No Copilot counting endpoint is used. Once a model is named, it is counted by the counter of that model's vendor above. A model without such a counter cannot be counted, and the set must then be amended in the record | Depends on the counter |

The o200k counter counts each payload's text alone. The two API counters add their own message
framing, so absolute counts differ between tokenizers by design; compare deltas within one
tokenizer, not totals across tokenizers.

Which encoding each vendor's agent models really use is not verified here. `o200k_base` is the
encoding #1785 names, not a claim about any Codex or Copilot model.

## Commands

```bash
# Offline, any machine with the .NET 10 SDK:
dotnet build tools/calor-o200k-count/CalorO200kCount.csproj -c Release
python3 scripts/count_tokens_o200k.py manifest.json --validate-only
python3 scripts/count_tokens_o200k.py manifest.json --output o200k.json --table o200k.md

# Key-requiring counters run only from their manual workflows, from main, with the payload
# commit, the inputs_sha256 from --validate-only, and the typed confirmation count-tokens-only.

# Merge the downloaded results of one manifest into one payload-by-tokenizer table:
python3 scripts/merge_token_counts.py anthropic.json o200k.json gemini.json \
    --output merged.json --table merged.md
```

The merge refuses results whose `manifest_sha256` or `inputs_sha256` differ, two results for the
same tokenizer, and any payload one file counted and another did not. It applies no spelling
rule; deciding a spelling stays with the issue that owns it.

The o200k counter is also a plain file counter for other offline measurements, such as corpus
density (#1746) or per-agent budgets (#1650):

```bash
dotnet tools/calor-o200k-count/bin/Release/net10.0/calor-o200k-count.dll FILE... [--list LISTFILE]
```

It prints `encoding<TAB>o200k_base`, then one `count<TAB>path` line per file, decoding each file's
bytes as UTF-8 without stripping a byte-order mark.

## Controls

- `scripts/test_tokenizer_counters.py` runs in the "Check test manifest, skips, and assertion
  quality" step of `.github/workflows/test.yml`, beside `scripts/test_count_tokens.py`, whose
  assertions are unchanged. It checks that the o200k driver writes identical output twice and
  opens no socket. It checks that every counter writes nothing on a missing key, a failed request
  or a digest mismatch. It also checks the Gemini workflow's guards and the merge's refusals.
- The "Check the offline o200k counter without network" step of the same workflow runs the built
  counter twice inside a network namespace (`unshare --net`; `sandbox-exec` on macOS). It first
  proves the namespace denies a connection. Both runs must be byte-identical and must match
  `tests/TestData/Tokenizers/o200k-expectations.json`.
- `O200kCounterExpectationTests` checks `ProxyTokenizer.Count` against the same expectations file,
  so the counter and the CI token budgets count alike.
