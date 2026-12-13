using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Calor.Compiler.Mcp;
using Xunit;

namespace Calor.Compiler.Tests.Mcp;

/// <summary>
/// #1652: MCP compatibility with the clients <c>calor init</c> configures, with no client installed.
/// Handshakes replay each client's recorded or documented requests against a real
/// <c>calor mcp --stdio</c> process; each fixture says where its requests came from.
/// </summary>
public sealed class McpClientCompatibilityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"calor-mcp-clients-{Guid.NewGuid():N}");

    public McpClientCompatibilityTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private static string FixtureDirectory =>
        Path.Combine(CliTestHarness.FindRepoRoot(), "tests", "TestData", "Mcp", "ClientHandshakes");

    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        foreach (var name in new[] { "claude-code.json", "codex.json", "gemini-cli.json", "vscode-copilot.json" })
            data.Add(name);
        return data;
    }

    private static readonly string[] Sources = ["archived", "client source", "documentation"];

    /// <summary>(a) The client's initialize succeeds and tools/list returns every registered tool.</summary>
    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Handshake_Replay_InitializesAndListsEveryTool(string fixture)
    {
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureDirectory, fixture)))!;
        Assert.Contains(data["source"]!.GetValue<string>(), Sources);
        Assert.False(string.IsNullOrWhiteSpace(data["sourceDetail"]?.GetValue<string>()));
        var requests = data["requests"]!.AsArray().Select(r => r!.ToJsonString()).ToList();

        var responses = Exchange(requests, _directory);

        var initialize = Response(responses, requests, "initialize");
        Assert.True(initialize["error"] is null, initialize.ToJsonString());
        var result = initialize["result"]!;
        Assert.False(string.IsNullOrEmpty(result["protocolVersion"]?.GetValue<string>()));
        Assert.NotNull(result["capabilities"]!["tools"]);
        Assert.Equal("calor", result["serverInfo"]!["name"]!.GetValue<string>());

        var listed = Response(responses, requests, "tools/list")["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        Assert.True(listed.SetEquals(new McpMessageHandler(verbose: false).GetRegisteredToolNamesForTest()),
            string.Join(", ", listed.Order()));

        // A request the server does not implement (Claude Code's server/discover probe) gets an
        // error, which is what makes the client fall back to initialize.
        foreach (var request in requests.Select(r => JsonNode.Parse(r)!).Where(r => r["id"] is not null))
        {
            var method = request["method"]!.GetValue<string>();
            if (method is not ("initialize" or "tools/list"))
                Assert.NotNull(Response(responses, requests, method)["error"]);
        }
    }

    private sealed record SchemaRule(string Client, string Id, string Source, Func<JsonNode, IEnumerable<string>> Check);

    private static readonly Regex AnthropicName = new("^[a-zA-Z0-9_-]{1,128}$");
    private static readonly Regex OpenAiName = new("^[a-zA-Z0-9_-]{1,64}$");
    private static readonly Regex GeminiName = new("^[A-Za-z_][A-Za-z0-9_.:-]{0,63}$");
    private static readonly Regex GeminiParameter = new("^[A-Za-z_][A-Za-z0-9_]{0,63}$");

    private static IEnumerable<string> ObjectSchema(JsonNode tool) =>
        tool["inputSchema"]?["type"]?.GetValue<string>() == "object" ? [] : ["inputSchema.type is not \"object\""];

    private static IEnumerable<string> Name(JsonNode tool, Regex pattern) =>
        pattern.IsMatch(tool["name"]!.GetValue<string>()) ? [] : [$"name does not match {pattern}"];

    private const string McpToolsSpec = "https://modelcontextprotocol.io/specification/2025-06-18/server/tools";

    /// <summary>
    /// Each client's documented rules for a tool definition. A rule without a source is not added
    /// (#1652). The Anthropic combiner rule is reported against the Messages API, not documented;
    /// whether Claude Code rewrites such schemas before sending them is not verified.
    /// </summary>
    private static readonly SchemaRule[] Rules =
    [
        new("Claude Code", "input-schema-object", McpToolsSpec, ObjectSchema),
        new("Claude Code", "anthropic-tool-name",
            "https://platform.claude.com/docs/en/agents-and-tools/tool-use/define-tools", t => Name(t, AnthropicName)),
        new("Claude Code", "anthropic-top-level-combiner", "https://github.com/anomalyco/opencode/issues/38616",
            t => new[] { "anyOf", "oneOf", "allOf" }.Where(k => t["inputSchema"]?[k] is not null).Select(k => $"top-level {k}")),
        new("Codex CLI", "input-schema-object", McpToolsSpec, ObjectSchema),
        new("Codex CLI", "openai-function-name",
            "https://platform.openai.com/docs/api-reference/chat/create", t => Name(t, OpenAiName)),
        new("Gemini CLI", "input-schema-object", McpToolsSpec, ObjectSchema),
        new("Gemini CLI", "gemini-function-name",
            "https://docs.cloud.google.com/gemini-enterprise-agent-platform/reference/models/function-calling",
            t => Name(t, GeminiName)),
        new("Gemini CLI", "gemini-parameter-name",
            "https://docs.cloud.google.com/gemini-enterprise-agent-platform/reference/rest/Shared.Types/FunctionDeclaration",
            t => (t["inputSchema"]?["properties"]?.AsObject() ?? new JsonObject()).Select(p => p.Key)
                .Where(k => !GeminiParameter.IsMatch(k)).Select(k => $"parameter '{k}'")),
        new("GitHub Copilot in VS Code agent mode", "input-schema-object", McpToolsSpec, ObjectSchema),
    ];

    /// <summary>Per-request tool-count limits: Gemini 128 declarations, VS Code 128 tools.</summary>
    private static readonly (string Client, string Source, int Limit)[] ToolCountLimits =
    [
        ("Gemini CLI", "https://docs.cloud.google.com/gemini-enterprise-agent-platform/reference/models/function-calling", 128),
        ("GitHub Copilot in VS Code agent mode", "https://code.visualstudio.com/updates/v1_103", 128),
    ];

    /// <summary>
    /// (b) Every tool passes each client's sourced rules, or the tool and rule are listed as a
    /// client limit in docs/cli/mcp.md. The documented list must match the findings exactly.
    /// </summary>
    [Fact]
    public async Task SchemaLint_FindingsAreExactlyTheDocumentedClientLimits()
    {
        var tools = await ListToolsAsync();
        var findings = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var rule in Rules)
        {
            Assert.StartsWith("https://", rule.Source);
            foreach (var tool in tools)
                if (rule.Check(tool).Any())
                    findings.Add($"{rule.Client}|{tool["name"]!.GetValue<string>()}|{rule.Id}");
        }
        foreach (var (client, source, limit) in ToolCountLimits)
        {
            Assert.StartsWith("https://", source);
            Assert.True(tools.Count <= limit, $"{client}: {tools.Count} tools exceed {limit} ({source}).");
        }

        var doc = File.ReadAllText(Path.Combine(CliTestHarness.FindRepoRoot(), "docs", "cli", "mcp.md"));
        var documented = new SortedSet<string>(
            Regex.Matches(doc, @"^\| (?<client>[^|`]+?) \| `(?<tool>calor_[a-z_]+)` \| `(?<rule>[a-z0-9-]+)` \|", RegexOptions.Multiline)
                .Select(m => $"{m.Groups["client"].Value}|{m.Groups["tool"].Value}|{m.Groups["rule"].Value}"),
            StringComparer.Ordinal);
        Assert.Equal(findings, documented);
        foreach (var rule in Rules.Where(r => findings.Any(f => f.EndsWith("|" + r.Id, StringComparison.Ordinal)
                                                               && f.StartsWith(r.Client + "|", StringComparison.Ordinal))))
            Assert.Contains(rule.Source, doc);
    }

    /// <summary>
    /// (c) Once, not per client: the build-test-verify call after a replayed handshake returns a
    /// tool result with no protocol error.
    /// </summary>
    [Fact]
    public void LoopCall_AfterReplayedHandshake_ReturnsAToolResult()
    {
        File.WriteAllText(Path.Combine(_directory, "math.calr"), """
            module MathUtil MathUtil block
              func Add (int:a, int:b) → int
                !
                return (a + b)
            """);
        Directory.CreateDirectory(Path.Combine(_directory, "tests"));
        File.WriteAllText(Path.Combine(_directory, "tests", "MathTests.cs"), """
            using Xunit;
            public sealed class MathTests
            {
                [Fact]
                public void Sum() => Assert.Equal(5, MathUtil.MathUtilModule.Add(2, 3));
            }
            """);
        var handshake = JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureDirectory, "claude-code.json")))!["requests"]!
            .AsArray().Select(r => r!.ToJsonString()).ToList();
        var call = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 900, ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "calor_check",
                ["arguments"] = new JsonObject { ["action"] = "loop", ["path"] = _directory, ["timeoutSeconds"] = 600 }
            }
        }.ToJsonString();
        var requests = handshake.Append(call).ToList();

        var responses = Exchange(requests, _directory);

        var response = responses[JsonNode.Parse(call)!["id"]!.ToJsonString()];
        Assert.True(response["error"] is null, response.ToJsonString());
        var text = response["result"]!["content"]![0]!["text"]!.GetValue<string>();
        var output = JsonNode.Parse(text)!;
        Assert.True(response["result"]!["isError"]?.GetValue<bool>() != true, text);
        Assert.True(output["success"]!.GetValue<bool>(), text);
    }

    /// <summary>(d) Every argument a calor://workflows step passes is accepted by its tool's inputSchema.</summary>
    [Fact]
    public async Task Workflows_PassOnlyArgumentsTheirToolsAccept()
    {
        var tools = (await ListToolsAsync()).ToDictionary(t => t["name"]!.GetValue<string>(), t => t["inputSchema"]!);
        var workflows = JsonNode.Parse(McpMessageHandler.GetWorkflowsJsonPublic())!;
        var problems = new List<string>();
        var steps = 0;
        foreach (var step in Steps(workflows))
        {
            var tool = step["tool"]!.GetValue<string>();
            if (!tools.TryGetValue(tool, out var schema))
            {
                problems.Add($"unregistered tool {tool}");
                continue;
            }
            steps++;
            if (step["args"] is JsonObject args)
                CheckArguments(tool, args, schema, tool, problems);
        }
        Assert.True(steps > 0, "calor://workflows names no tool.");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static IEnumerable<JsonNode> Steps(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            if (obj["tool"] is JsonValue)
                yield return obj;
            foreach (var (_, child) in obj)
                if (child is not null)
                    foreach (var step in Steps(child))
                        yield return step;
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array)
                if (child is not null)
                    foreach (var step in Steps(child))
                        yield return step;
        }
    }

    private static void CheckArguments(string tool, JsonObject args, JsonNode schema, string position, List<string> problems)
    {
        var properties = schema["properties"] as JsonObject;
        foreach (var (key, value) in args)
        {
            var property = properties?[key];
            if (property is null)
            {
                problems.Add($"{tool}: '{position}.{key}' is not a property of the schema at '{position}'");
                continue;
            }
            if (value is JsonObject nested)
                CheckArguments(tool, nested, property, position + "." + key, problems);
        }
    }

    private async Task<List<JsonNode>> ListToolsAsync()
    {
        var response = await new McpMessageHandler(verbose: false).HandleRequestAsync(new JsonRpcRequest
        {
            Id = JsonSerializer.SerializeToElement(1),
            Method = "tools/list"
        });
        var result = JsonSerializer.SerializeToNode(response!.Result, McpJsonOptions.Default)!;
        return result["tools"]!.AsArray().Select(t => t!).ToList();
    }

    private static JsonNode Response(IReadOnlyDictionary<string, JsonNode> responses, List<string> requests, string method)
    {
        var request = requests.Select(r => JsonNode.Parse(r)!).First(r => r["method"]!.GetValue<string>() == method);
        return responses[request["id"]!.ToJsonString()];
    }

    /// <summary>
    /// Sends the requests, one JSON-RPC message per line, to a real <c>calor mcp --stdio</c> process
    /// and returns its responses keyed by request id. Stdin closes once every request is answered.
    /// </summary>
    private static Dictionary<string, JsonNode> Exchange(List<string> requests, string workingDirectory)
    {
        var expected = requests.Select(r => JsonNode.Parse(r)!["id"]).Where(id => id is not null)
            .Select(id => id!.ToJsonString()).ToHashSet(StringComparer.Ordinal);
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { CliTestHarness.FindCalorDll(), "--no-telemetry", "mcp", "--stdio" })
            psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        foreach (var request in requests)
            process.StandardInput.WriteLine(request);
        process.StandardInput.Flush();

        var responses = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var deadline = DateTime.UtcNow.AddMinutes(10);
        while (!expected.IsSubsetOf(responses.Keys))
        {
            var read = process.StandardOutput.ReadLineAsync();
            if (!read.Wait(deadline - DateTime.UtcNow) || read.Result is null)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new InvalidOperationException(
                    $"calor mcp answered {responses.Count} of {expected.Count} requests. stderr: {stderr.Result}");
            }
            var message = JsonNode.Parse(read.Result)!;
            if (message["id"] is { } id)
                responses[id.ToJsonString()] = message;
        }
        process.StandardInput.Close();
        if (!process.WaitForExit(30_000))
            process.Kill(entireProcessTree: true);
        return responses;
    }
}
