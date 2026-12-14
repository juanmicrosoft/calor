# calor-o200k-count

An offline `o200k_base` token counter, written in Calor (#1799). It uses the pinned
`Microsoft.ML.Tokenizers` packages with the embedded `o200k_base` data, the same tokenizer as
`ProxyTokenizer` in the compiler tests, so it needs no key and no network.

```bash
dotnet build tools/calor-o200k-count/CalorO200kCount.csproj -c Release
dotnet tools/calor-o200k-count/bin/Release/net10.0/calor-o200k-count.dll FILE... [--list LISTFILE]
```

It prints `encoding<TAB>o200k_base`, then one `count<TAB>path` line per input. A missing input
exits 2 before any count is printed. To count a `count_tokens.py` manifest, use
`scripts/count_tokens_o200k.py`; see `docs/design/tokenizer-set.md`.

`TreatWarningsAsErrors` is off in this project only: Calor's generated-C# validation does not apply
the SDK's default `NoWarn` for CS1701, which the tokenizer package's `System.Runtime` 8.0 reference
raises under .NET 10.
