<p align="center">
  <img src="docs/assets/calor-logo.png" alt="Calor Logo" width="200">
</p>

# Calor
> Coding Agent Language for Optimized Reasoning
<br/>
A programming language designed specifically for AI coding agents, compiling to .NET via C# emission.

## Why Calor Exists

AI coding agents are transforming software development, but they're forced to work with languages designed for humans. This creates a fundamental mismatch:

**AI agents need to understand code semantically** — what it does, what side effects it has, what contracts it upholds — but traditional languages hide this information behind syntax that requires deep semantic analysis to parse.

Calor asks: *What if we designed a language from the ground up for AI agents?*

### The Core Insight

When an AI agent reads code, it needs answers to specific questions:
- What does this function **do**? (not just how it's implemented)
- What are the **side effects**? (I/O, state mutations, network calls)
- What **constraints** must hold? (preconditions, postconditions)
- How do I **precisely reference** this code element across edits?
- Where does this **scope end**?

Traditional languages make agents *infer* these answers through complex analysis. Calor makes them *explicit* in the syntax.

## What Makes Calor Different

| Principle | How Calor Implements It | Agent Benefit |
|-----------|------------------------|---------------|
| **Explicit over implicit** | Effect rows such as `! cw, fs:r, net:rw` (`!` alone means pure) | Know side effects without reading implementation |
| **Contracts are code** | Parameter refinements (`int:x | (# >= 0)`) as preconditions and `=>` postconditions | Generate tests from specs, verify correctness |
| **Tooling-owned identity** | `.calor/ids.json`; no declaration IDs in source | Precise references preserved by supported refactoring tools |
| **Indent-based blocks** | Python-style indentation — no closer tags to mismatch | No closer tag to keep in sync when a block is edited |
| **Familiar expressions** | Ordinary C# operators and calls (`x * x`, `items.Count`) | No separate expression language to learn |

### Side-by-Side: What Agents See

**Calor** — Everything explicit:
```calor
module Squares
  func Square (int:x | (# >= 0)) → int
    !
    => result >= 0
    return x * x
```

**C#** — Contracts buried in implementation:
```csharp
public static int Square(int x)
{
    if (!(x >= 0))
        throw new ArgumentOutOfRangeException(nameof(x));
    var result = x * x;
    if (!(result >= 0))
        throw new InvalidOperationException("Postcondition failed");
    return result;
}
```

**What Calor tells the agent directly:**
- Precondition (refinement on `x`): `x >= 0`
- Postcondition (`=>`): `result >= 0`
- No side effects (the `!` row is empty, which means pure)
- Block ends at dedent — no closer tag to forget

**What C# requires the agent to infer:**
- Parse exception patterns to find contracts
- Understand that lack of I/O calls *probably* means no side effects
- Hope line numbers don't change across edits

## The Tradeoff

Calor deliberately trades token efficiency for semantic explicitness. Expressions are
the same as in C#; the extra tokens go to declarations C# leaves implicit, such as the
effect row every public function states:

```calor
module Math
  func Add (int:a, int:b) → int
    !
    return a + b
```

### Evidence and its limits

In a July 2026 experiment with the pre-0.30 syntax, agents fixed 9 of 9 seeded
defects in Calor fixtures versus 4 of 9 in conventional C# fixtures. The C#
arm did not have executable specifications. This shows a catch-rate advantage
on those fixtures, not on naturally occurring bugs or production applications.

In July 2026, with the pre-0.30 syntax, writing new Calor took more agent
iterations than C#: 2.38 versus 1.00 on two tasks, or 1.62 with a Calor syntax sheet.
The first registered agent evaluation of the 0.30 syntax, with a concurrent C# arm, is
in the [Stage 1 report](bench/phase0-agent-native/epochs/eval-030-stage1-c6/README.md).
It makes no comparison with July.
The [static benchmark](docs/benchmarking/results.md) runs no agent. Its outputs
do not establish a language, coding-agent productivity, correctness, or safety advantage.
The [evidence ledger](docs/benchmarking/evidence-ledger.md) links each result to
its experiment and explains what it can support.

## Quick Start

```bash
# Install the compiler
dotnet tool install -g calor

# Initialize for Claude Code (run in a folder with a C# project or solution)
calor init --ai claude

# Initialize for OpenAI Codex CLI
calor init --ai codex

# Initialize for Google Gemini CLI
calor init --ai gemini

# Initialize for GitHub Copilot (with MCP tools)
calor init --ai github

# Compile Calor to C#
calor --input program.calr --output program.g.cs
```

### Editor Support

Calor ships a first-class **language server** (`calor lsp`) speaking the standard
Language Server Protocol over stdio: diagnostics, go-to-definition, references,
symbol-exact rename, formatting, and semantic tokens. Any LSP-capable editor can
use it — see [the LSP docs](docs/cli/lsp.md) for how to point your editor at it.

**VS Code extension support was withdrawn after v0.13.1.** The extension was
distributed as platform-specific VSIX assets on each release; that channel is
gone, along with the `editors/vscode` tree and its publishing workflows. The
Marketplace listing was already frozen at v0.3.8 and is not maintained. The
language server itself is unaffected and remains supported.

### AI Integration Comparison

| Feature | Claude Code | Gemini CLI | Codex CLI | GitHub Copilot |
|:--------|:------------|:-----------|:----------|:---------------|
| Project instructions | `CLAUDE.md` | `GEMINI.md` | `AGENTS.md` | `copilot-instructions.md` |
| Skill invocation | `/calor` | `@calor` | `$calor` | Reference skill name |
| MCP tools | ✓ (`~/.claude.json`) | ✓ (`.gemini/settings.json`) | ✓ (`.codex/config.toml`) | ✓ (`.vscode/mcp.json`) |
| Enforcement | **Hooks (enforced)** | **Hooks (enforced)** | Guidance + MCP tools | Guidance + MCP tools |

### Your First Calor Program

```calor
module Hello Hello block
  func Main () → void
    ! cw
    Console.WriteLine("Hello from Calor!")
```

Save as `hello.calr`, then:

```bash
calor --input hello.calr --output hello.g.cs
```

### Building from Source

```bash
git clone https://github.com/juanmicrosoft/calor.git
cd calor
bash src/Calor.Compiler/scripts/download-z3.sh
dotnet restore --locked-mode
dotnet build --no-restore

# Run the sample
dotnet run --project src/Calor.Compiler -- \
  --input samples/HelloWorld/hello.calr \
  --output samples/HelloWorld/hello.g.cs
dotnet run --project samples/HelloWorld
```

## MCP Tooling

Calor ships an **MCP (Model Context Protocol) server** that gives AI agents direct access to the compiler. Run `calor init --ai <agent>` to auto-configure it, or start it manually:

```bash
calor mcp
```

The server exposes 19 tools across five categories:

| Category | Tools |
|:---------|:------|
| Compilation & Verification | `calor_compile`, `calor_typecheck`, `calor_verify`, `calor_verify_contracts`, `calor_check` |
| Code Navigation (LSP-style) | `calor_goto_definition`, `calor_find_references`, `calor_symbol_info`, `calor_document_outline`, `calor_find_symbol` |
| Analysis & Migration | `calor_analyze`, `calor_assess`, `calor_convert`, `calor_compile_check_compat` |
| Code Quality | `calor_lint`, `calor_format`, `calor_validate_snippet` |
| Syntax Help | `calor_syntax_help`, `calor_syntax_lookup`, `calor_ids` |

See [calor mcp](https://calor.dev/docs/cli/mcp/) for the complete reference.

## Documentation

- **[Getting Started](https://calor.dev/docs/getting-started/)** — Installation, hello world, and AI agent integration
  - [Claude Integration](https://calor.dev/docs/getting-started/claude-integration/) — Enforced Calor-first with hooks
  - [Codex Integration](https://calor.dev/docs/getting-started/codex-integration/) — OpenAI Codex CLI with MCP
  - [Gemini Integration](https://calor.dev/docs/getting-started/gemini-integration/) — Google Gemini CLI with hooks and MCP
  - [GitHub Copilot Integration](https://calor.dev/docs/getting-started/github-integration/) — GitHub Copilot with MCP tools
- **[Syntax Reference](https://calor.dev/docs/syntax-reference/)** — Complete language reference
- **[CLI Reference](https://calor.dev/docs/cli/)** — All `calor` commands including `mcp`, `analyze`, `convert`, and `migrate`
- **[Benchmarking](https://calor.dev/docs/benchmarking/)** — What has been measured against C#, and what has not
- **[Telemetry](docs/telemetry.md)** — Opt-in, off by default; exactly what is (and is never) collected

## Contributing

Calor is an experiment in language design for AI agents. We welcome contributions, especially:
- Additional benchmark programs
- Metric refinements
- Parser improvements
- Documentation

See the evaluation framework in `tests/Calor.Evaluation/` for how we measure progress.
