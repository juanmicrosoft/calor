using System.Text.Json;
using Calor.Compiler.Init;
using Calor.Compiler.Mcp;
using Microsoft.ML.Tokenizers;
using Xunit;
using Xunit.Abstractions;

namespace Calor.Compiler.Tests;

/// <summary>
/// Offline proxy tokenizer for the agent-surface token budgets (#1603, #1613, #1614).
///
/// <para>This is o200k_base (<c>TiktokenTokenizer.CreateForModel("gpt-4o")</c> from
/// Microsoft.ML.Tokenizers), a <b>proxy</b>. The #1597 measurements used Anthropic's
/// <c>count_tokens</c> API, which CI cannot call (it needs network access and a key).
/// o200k counts are not Claude counts; they move together closely enough to catch growth,
/// which is what these budgets are for. Every budget below is in o200k tokens.</para>
/// </summary>
internal static class ProxyTokenizer
{
    private static readonly Lazy<Tokenizer> Instance =
        new(() => TiktokenTokenizer.CreateForModel("gpt-4o"));

    public static int Count(string text) => Instance.Value.CountTokens(text);
}

/// <summary>
/// Token budgets for the always-loaded and session-start agent surfaces.
///
/// <para>Budgets were set on 2026-11-20 from o200k measurements (see
/// <see cref="ProxyTokenizer"/>). To change one, edit its constant deliberately and say why
/// in the comment next to it (and in the PR): a budget that moves silently is not a budget.
/// Ratchets (full reference, MCP surface) were set to the next multiple of 250 above the
/// measurement; lower them when a surface shrinks.</para>
/// </summary>
public sealed class TokenBudgetTests
{
    private static readonly string[] InitTemplates =
        ["CLAUDE.md.template", "AGENTS.md.template", "GEMINI.md.template", "copilot-instructions.md.template"];

    /// <summary>
    /// #1603: each <c>calor init</c> template plus the MCP server instructions, which an agent
    /// with the MCP server loads together on every turn, must fit 600 tokens. 2026-11-20:
    /// 511 + 442 = 953 before trimming; after trimming both to a pointer plus the rules that
    /// prevent the most common errors, 317 + 275 = 592 for each of the four templates.
    /// #1823 (docs/plans/0.32-delivery-and-budget-record.md, decisions 3 and 4): the server
    /// instructions became a pointer and the rules stay in the agent file only. 2026-12-10:
    /// 317 + 54 = 371 (as written by <c>calor init</c>: 319 + 54 = 373), so the pointer form's
    /// budget is 420. The headroom is divided in the record; it is not free space.
    /// #1650 manual count, Anthropic <c>count_tokens</c> (Claude Opus 5.5), 2026-12-14, run
    /// 49183187368 at main 05d0865a2: the pointer <c>CLAUDE.md</c> that <c>calor init --ai claude</c>
    /// writes plus the server instructions is 611 tokens (545 + 73 counted alone; each count
    /// includes API message framing). o200k counts the same text as 347 + 48 = 395. CI keeps the
    /// o200k proxy as Claude's gate.
    /// </summary>
    private const int TemplatePlusInstructionsBudget = 420;

    /// <summary>
    /// #1823 (docs/plans/0.32-delivery-and-budget-record.md, decision 4): the agent file in the
    /// inlined form (<c>calor init --primer inline</c>) plus the server instructions. 2026-12-10:
    /// 1,906 + 54 = 1,960 for each of the four agents, so the budget is 2,010.
    /// #1650 manual count, Anthropic <c>count_tokens</c>, 2026-12-14, run 49183187368: the inline
    /// <c>CLAUDE.md</c> plus the server instructions is 2,999 tokens; o200k counts 1,942 + 48 = 1,990.
    /// </summary>
    private const int InlinedAgentFilePlusInstructionsBudget = 2010;

    /// <summary>
    /// #1603: the primer (<c>calor://primer</c>) must stay between 800 and 1,600 tokens.
    /// 2026-11-20: 1,728 before trimming, 1,569 after.
    /// </summary>
    private const int PrimerMinimum = 800;
    private const int PrimerBudget = 1600;

    /// <summary>
    /// #1603: no-growth ratchet on the full generated reference
    /// (<c>calor://reference</c>). 2026-11-20: 16,750, so the ratchet is 17,000.
    /// #1734, measured 2026-12-12 on 0.32.0 (e699f7397): 16,851 before (introduction 267,
    /// overview 300, construct sections 10,377, the 87 example programs 5,910) and 10,389 after
    /// (183, 300, 3,999, 5,910), so the ratchet is 10,500. The rendered construct sections now
    /// carry summaries and syntax; <c>details</c> and C# equivalents answer through
    /// <c>calor_help action=syntax</c> and hover, and conversion limits through
    /// <c>action=features</c>. #1597's 6–7K estimate is not reachable without cutting examples:
    /// the examples alone are 5,910. o200k only; no Claude calibration count was taken.
    /// Lower this ratchet as the reference shrinks.
    /// </summary>
    private const int FullReferenceRatchet = 10500;

    /// <summary>
    /// #1614: always-on MCP surface = the serialized <c>tools/list</c> result (names,
    /// descriptions, input schemas, annotations) plus the server instructions.
    /// 2026-11-20: 7,900 (19 tools: tools/list 7,625 + instructions 275; the instructions were
    /// 442 before the #1603 trim), so the ratchet is 8,000.
    /// #1823 (docs/plans/0.32-delivery-and-budget-record.md, decision 3): the instructions became
    /// a pointer. 2026-12-10: tools/list 7,627 + instructions 54 = 7,681, so the ratchet is 7,750.
    /// </summary>
    private const int McpSurfaceRatchet = 7750;

    /// <summary>
    /// #1614: per-tool ceiling on one tool description. 2026-11-20: the longest description
    /// (calor_batch) is 167 tokens, so the ceiling is 200. The next longest are calor_file_write
    /// (116) and calor_query (113).
    /// </summary>
    private const int ToolDescriptionCeiling = 200;

    /// <summary>
    /// #1835: <c>calor_help action=example list=true</c> returns the id, title, shape and constructs
    /// of every example-bank entry. 2026-12-13: 2,896 for 104 entries, so the ceiling is 3,000 (the next multiple of 250).
    /// </summary>
    private const int ExampleListCeiling = 3000;

    /// <summary>
    /// #1835: the largest single <c>calor_help action=example name=&lt;id&gt;</c> response (one
    /// program with its expectations). 2026-12-12: 719 (bank_event_log), so the ceiling is 750 (the next multiple of 250).
    /// </summary>
    private const int SingleExampleCeiling = 750;

    private readonly ITestOutputHelper _output;

    public TokenBudgetTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void InitTemplatePlusServerInstructions_FitsBudget()
    {
        var instructions = new McpMessageHandler(verbose: false).GetServerInstructionsForTest();
        var instructionTokens = ProxyTokenizer.Count(instructions);
        var over = new List<string>();
        foreach (var name in InitTemplates)
        {
            var templateTokens = ProxyTokenizer.Count(EmbeddedResourceHelper.ReadTemplate(name));
            var total = templateTokens + instructionTokens;
            _output.WriteLine($"{name}: {templateTokens} + instructions {instructionTokens} = {total}");
            if (total > TemplatePlusInstructionsBudget)
                over.Add($"{name} ({templateTokens}) + server instructions ({instructionTokens}) = {total}");
        }

        Assert.True(over.Count == 0,
            $"Template plus MCP server instructions exceeds the #1603 budget of {TemplatePlusInstructionsBudget} " +
            $"o200k tokens: {string.Join("; ", over)}. Trim agentInstructions in " +
            "src/Calor.Compiler/Resources/Teaching/reference.json and run 'calor self-check docs --fix'.");
    }

    /// <summary>
    /// #1650 part 2: the tokenizer that gates each agent's always-loaded text in CI. The #1785
    /// tokenizer set is Anthropic <c>count_tokens</c> and o200k_base; Gemini and Copilot are not
    /// measurable (maintainer, 2026-12-12; <c>docs/design/0.32-spelling-confirmation.md</c>). Only
    /// o200k_base runs offline (#1799), so it gates every agent in CI: as the set's own tokenizer for
    /// Codex, and as a proxy for the others. Claude's count needs a key, so its one manual count is
    /// recorded next to the budget constants (2026-12-14, run 49183187368).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> GatingTokenizer = new Dictionary<string, string>
    {
        ["claude"] = "o200k_base (proxy; Anthropic count_tokens: 611 pointer, 2,999 inline, 2026-12-14)",
        ["codex"] = "o200k_base (the set's OpenAI tokenizer)",
        ["gemini"] = "o200k_base (proxy; Gemini is not measurable in the #1785 set)",
        ["github"] = "o200k_base (proxy; Copilot is not measurable in the #1785 set)",
    };

    /// <summary>
    /// #1823: what <c>calor init --ai &lt;agent&gt;</c> writes as the agent file, in both primer
    /// forms, plus the server instructions. The default form is the one
    /// <see cref="AiInitializerFactory.DefaultInlinePrimer"/> selects. #1650: the file is the
    /// agent's <c>instructionFile</c> in the teaching reference, and the output names the tokenizer
    /// that gates each agent (<see cref="GatingTokenizer"/>).
    /// </summary>
    [Fact]
    public async Task InitWrittenAgentFilePlusServerInstructions_FitsBudget()
    {
        var instructionTokens = ProxyTokenizer.Count(new McpMessageHandler(verbose: false).GetServerInstructionsForTest());
        var over = new List<string>();
        foreach (var agent in AiInitializerFactory.SupportedAgents)
        {
            foreach (var inline in new[] { false, true })
            {
                var directory = Directory.CreateTempSubdirectory("calor-init-budget-").FullName;
                try
                {
                    var initializer = AiInitializerFactory.Create(agent, inline);
                    if (initializer is ClaudeInitializer claude)
                        claude.ClaudeJsonPathOverride = Path.Combine(directory, ".claude.json");
                    var result = await initializer.InitializeAsync(directory, force: false);
                    Assert.True(result.Success, string.Join("\n", result.Messages));
                    var agentFile = Path.Combine(directory, AiInitializerFactory.InstructionFile(agent));
                    var fileTokens = ProxyTokenizer.Count(await File.ReadAllTextAsync(agentFile));
                    var total = fileTokens + instructionTokens;
                    var budget = inline ? InlinedAgentFilePlusInstructionsBudget : TemplatePlusInstructionsBudget;
                    var form = (inline ? "inline" : "pointer") +
                        (inline == AiInitializerFactory.DefaultInlinePrimer(agent) ? ", default" : "");
                    _output.WriteLine($"{agent} ({form}): {fileTokens} + instructions {instructionTokens} = {total} of {budget}; gated by {GatingTokenizer[agent]}");
                    if (total > budget)
                        over.Add($"{agent} ({form}) = {total} > {budget}");
                }
                finally
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        Assert.True(over.Count == 0,
            $"The agent file calor init writes plus the MCP server instructions exceeds its #1823 budget: " +
            $"{string.Join("; ", over)}. Shorten text within the allocation in " +
            "docs/plans/0.32-delivery-and-budget-record.md instead of raising the constant.");
    }

    [Fact]
    public void Primer_StaysWithinItsBand()
    {
        var tokens = ProxyTokenizer.Count(McpMessageHandler.GetPrimerContentPublic());
        _output.WriteLine($"primer: {tokens}");

        Assert.True(tokens is >= PrimerMinimum and <= PrimerBudget,
            $"calor://primer measures {tokens} o200k tokens; #1603 requires {PrimerMinimum}..{PrimerBudget}. " +
            "Edit the primer section of src/Calor.Compiler/Resources/Teaching/reference.json.");
    }

    [Fact]
    public void FullReference_DoesNotGrow()
    {
        var tokens = ProxyTokenizer.Count(
            EmbeddedResourceHelper.ReadResource("Calor.Compiler.Resources.current-language-reference.md"));
        _output.WriteLine($"full reference: {tokens}");

        Assert.True(tokens <= FullReferenceRatchet,
            $"The full language reference measures {tokens} o200k tokens; the #1603 no-growth ratchet is " +
            $"{FullReferenceRatchet}. Move material to calor_help instead of growing the reference.");
    }

    [Fact]
    public async Task AlwaysOnMcpSurface_FitsRatchet()
    {
        var handler = new McpMessageHandler(verbose: false);
        var toolsJson = await ToolsListJsonAsync(handler);
        var toolTokens = ProxyTokenizer.Count(toolsJson);
        var instructionTokens = ProxyTokenizer.Count(handler.GetServerInstructionsForTest());
        var total = toolTokens + instructionTokens;
        _output.WriteLine($"tools/list: {toolTokens}, instructions: {instructionTokens}, total: {total}");

        Assert.True(total <= McpSurfaceRatchet,
            $"The always-on MCP surface measures {total} o200k tokens (tools/list {toolTokens} + " +
            $"server instructions {instructionTokens}); the #1614 ratchet is {McpSurfaceRatchet}. " +
            "Merge or shorten tools rather than raising the ratchet.");
    }

    [Fact]
    public async Task EveryToolDescription_FitsPerToolCeiling()
    {
        using var tools = JsonDocument.Parse(await ToolsListJsonAsync(new McpMessageHandler(verbose: false)));
        var over = new List<string>();
        var count = 0;
        foreach (var tool in tools.RootElement.GetProperty("tools").EnumerateArray())
        {
            count++;
            var name = tool.GetProperty("name").GetString()!;
            var tokens = ProxyTokenizer.Count(tool.GetProperty("description").GetString() ?? "");
            _output.WriteLine($"{name}: {tokens}");
            if (tokens > ToolDescriptionCeiling)
                over.Add($"{name} ({tokens})");
        }

        Assert.True(count > 0, "tools/list returned no tools.");
        Assert.True(over.Count == 0,
            $"Tool descriptions over the #1614 per-tool ceiling of {ToolDescriptionCeiling} o200k tokens: " +
            string.Join(", ", over));
    }

    [Fact]
    public async Task ExampleBankResponses_FitTheirCeilings()
    {
        var tool = new Calor.Compiler.Mcp.Tools.HelpTool();
        async Task<string> Call(object arguments)
        {
            var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(arguments));
            Assert.False(result.IsError, result.Content[0].Text);
            return result.Content[0].Text!;
        }

        var listTokens = ProxyTokenizer.Count(await Call(new { action = "example", list = true }));
        var largest = 0;
        var largestId = "";
        foreach (var (id, _, _, _) in Calor.Compiler.Mcp.Tools.HelpTool.GetExampleBankForTesting())
        {
            var tokens = ProxyTokenizer.Count(await Call(new { action = "example", name = id }));
            if (tokens > largest)
                (largest, largestId) = (tokens, id);
        }
        _output.WriteLine($"example list: {listTokens}; largest single example: {largestId} {largest}");

        Assert.True(listTokens <= ExampleListCeiling,
            $"calor_help action=example list=true measures {listTokens} o200k tokens; the #1835 ceiling is {ExampleListCeiling}.");
        Assert.True(largest <= SingleExampleCeiling,
            $"calor_help action=example name={largestId} measures {largest} o200k tokens; the #1835 ceiling is {SingleExampleCeiling}.");
    }

    /// <summary>The exact <c>tools/list</c> result a client receives, serialized as the server writes it.</summary>
    private static async Task<string> ToolsListJsonAsync(McpMessageHandler handler)
    {
        var response = await handler.HandleRequestAsync(new JsonRpcRequest
        {
            Id = JsonSerializer.SerializeToElement(1),
            Method = "tools/list"
        });
        Assert.NotNull(response);
        Assert.Null(response.Error);
        return JsonSerializer.Serialize(response.Result, McpJsonOptions.Default);
    }
}
