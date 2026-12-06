# eval-030-stage1-c6: TokenBudgetTests record

Design item 7 ("Report") of #1605 asks for teaching-token counts from `TokenBudgetTests`.
This record transcribes them from a run of that test class in a clean checkout of the
evaluation commit `7095be41044441560321bc067e0d0e5cd7923299`, without its local paths.
The console log does not record the invocation; this command selects the same class:

```bash
dotnet test tests/Calor.Compiler.Tests/ --filter "FullyQualifiedName~TokenBudgetTests"
```

Result: 5 passed, 0 failed, 0 skipped (1.4956 s; xUnit 2.5.4.1, .NET 10.0.15).
The raw console log stays outside the repository because it carries local paths.

Counts are tokens as the test measures them.

| Test | Measured |
|---|---|
| `AlwaysOnMcpSurface_FitsRatchet` | `tools/list` 7627 + instructions 275 = 7902 |
| `InitTemplatePlusServerInstructions_FitsBudget` | 317 + instructions 275 = 592 each for `CLAUDE.md.template`, `AGENTS.md.template`, `GEMINI.md.template` and `copilot-instructions.md.template` |
| `FullReference_DoesNotGrow` | full reference 16840 |
| `Primer_StaysWithinItsBand` | primer 1568 |
| `EveryToolDescription_FitsPerToolCeiling` | see below |

Per-tool description counts from `EveryToolDescription_FitsPerToolCeiling`:

| Tool | Tokens |
|---|---|
| `calor_compile` | 23 |
| `calor_verify` | 20 |
| `calor_analyze` | 22 |
| `calor_check` | 40 |
| `calor_convert` | 22 |
| `calor_batch` | 167 |
| `calor_help` | 25 |
| `calor_navigate` | 23 |
| `calor_structure` | 14 |
| `calor_query` | 113 |
| `calor_edit_preview` | 47 |
| `calor_format` | 32 |
| `calor_session_open` | 54 |
| `calor_session_close` | 16 |
| `calor_file_write` | 116 |
| `calor_refine` | 24 |
| `calor_fix` | 32 |
| `calor_migrate` | 25 |
| `calor_self_test` | 33 |

These counts describe the evaluation commit's MCP surface, init templates, reference and
primer. No arm loaded the agent template or the MCP server (registration
`design.agentTemplateLoaded` and `design.mcpServerLoaded` are both false). The counts are
recorded because item 7 asks for them; they do not measure what any run's context contained.
