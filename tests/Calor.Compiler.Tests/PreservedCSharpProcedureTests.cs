using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calor.Compiler.Commands;
using Calor.Compiler.Init;
using Calor.Compiler.Mcp;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1822: the sanctioned procedure for changing C# the converter preserved (option A:
/// change the C#, then convert again through <c>calor_convert</c>), driven through the
/// entry points an agent uses, and the instruction texts that state or point to it.
/// </summary>
public sealed class PreservedCSharpProcedureTests : IDisposable
{
    private const string TwoNamespaces = """
        namespace Contoso.A
        {
            public static class Greeter
            {
                public static string Greet(string name) => "Hello, " + name;
            }
        }

        namespace Contoso.B
        {
            public static class Counter
            {
                public static int Twice(int x) => x * 2;
            }
        }

        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("calor-preserved-csharp-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string OriginalPath => Path.Combine(_directory, "Shapes.cs");
    private string CalorPath => Path.Combine(_directory, "Shapes.calr");

    /// <summary>Converts the two-namespace file on the command line, as an adopter would, and returns the frame.</summary>
    private (string Header, string Payload) ConvertWholeFile()
    {
        File.WriteAllText(OriginalPath, TwoNamespaces);
        var run = CliTestHarness.RunCli(_directory, "convert", OriginalPath, "-o", CalorPath, "--format", "json");
        Assert.True(run.ExitCode == 0, run.StdOut + run.StdErr);
        Assert.Contains("namespace-topology", run.StdOut);
        return ReadSingleFrame(File.ReadAllBytes(CalorPath));
    }

    /// <summary>Reads the only <c>raw</c> frame: its header line and exactly the counted UTF-8 bytes after it.</summary>
    private static (string Header, string Payload) ReadSingleFrame(byte[] calor)
    {
        var text = Encoding.UTF8.GetString(calor);
        var start = text.IndexOf("raw unit:namespace-topology:", StringComparison.Ordinal);
        Assert.True(start >= 0, text);
        Assert.Equal(start, text.LastIndexOf("raw ", StringComparison.Ordinal));
        var end = text.IndexOf('\n', start);
        var header = text[start..end];
        var count = int.Parse(header[(header.LastIndexOf(' ') + 1)..]);
        var payloadStart = Encoding.UTF8.GetByteCount(text[..(end + 1)]);
        return (header, Encoding.UTF8.GetString(calor, payloadStart, count));
    }

    private static async Task<(JsonElement Data, bool IsError)> CallToolAsync(string name, object arguments)
    {
        var response = await new McpMessageHandler().HandleRequestAsync(new JsonRpcRequest
        {
            Id = JsonSerializer.SerializeToElement(1),
            Method = "tools/call",
            Params = JsonSerializer.SerializeToElement(new { name, arguments })
        });
        Assert.NotNull(response);
        Assert.Null(response.Error);
        var result = Assert.IsType<McpToolResult>(response.Result);
        return (JsonDocument.Parse(result.Content[0].Text!).RootElement.Clone(), result.IsError);
    }

    private Dictionary<string, byte[]> Snapshot() => Directory
        .EnumerateFiles(_directory, "*", SearchOption.AllDirectories)
        .ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);

    /// <summary>
    /// Performs the documented procedure once: take the C# from the frame, change it as text,
    /// pass it to <c>calor_convert</c> with <c>outputPath</c>, then <c>calor_compile</c>. Every file
    /// the procedure changes goes through the write hook, and none of them is a <c>.cs</c> file.
    /// </summary>
    private async Task<(string GeneratedCSharp, List<string> Written)> PerformProcedureAsync(string changedCSharp)
    {
        var before = Snapshot();
        var (converted, convertError) = await CallToolAsync("calor_convert",
            new { source = changedCSharp, outputPath = CalorPath });
        Assert.False(convertError, converted.ToString());
        Assert.True(converted.GetProperty("success").GetBoolean(), converted.ToString());

        var (compiled, compileError) = await CallToolAsync("calor_compile", new { filePath = CalorPath });
        Assert.False(compileError, compiled.ToString());
        Assert.True(compiled.GetProperty("success").GetBoolean(), compiled.ToString());

        var after = Snapshot();
        var written = after.Where(file => !before.TryGetValue(file.Key, out var old) || !old.SequenceEqual(file.Value))
            .Select(file => file.Key).Concat(before.Keys.Except(after.Keys)).ToList();
        foreach (var path in written)
        {
            Assert.False(path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase), $"The procedure wrote C#: {path}");
            var (exitCode, reason, _) = HookCommand.ValidateWriteWithReason(
                JsonSerializer.Serialize(new { file_path = path, content = "" }));
            Assert.True(exitCode == 0, $"The write hook blocks {path}: {reason}");
        }
        return (compiled.GetProperty("generatedCode").GetString()!, written);
    }

    [Fact]
    public async Task ChangingWholeFilePreservedCSharp_ThroughCalorConvert_CompilesTheChangeAndRepeats()
    {
        var (_, payload) = ConvertWholeFile();
        Assert.Equal(TwoNamespaces.ReplaceLineEndings("\n"), payload.ReplaceLineEndings("\n"));
        var originalBytes = File.ReadAllBytes(OriginalPath);
        var changed = payload.Replace("x * 2", "x * 3", StringComparison.Ordinal);
        Assert.NotEqual(payload, changed);

        var (generated, written) = await PerformProcedureAsync(changed);
        Assert.Contains(CalorPath, written);
        Assert.Contains("x * 3", generated);
        Assert.DoesNotContain("x * 2", generated);
        var calor = File.ReadAllBytes(CalorPath);
        Assert.Equal(changed, ReadSingleFrame(calor).Payload);
        Assert.Equal(originalBytes, File.ReadAllBytes(OriginalPath));

        // The same step with no further change succeeds and writes the same file.
        Assert.Contains("x * 3", (await PerformProcedureAsync(changed)).GeneratedCSharp);
        Assert.Equal(calor, File.ReadAllBytes(CalorPath));

        // The entry point the procedure does not use: the command-line converter refuses to
        // overwrite a .calr that no longer matches its receipt, and writes nothing.
        var receiptPath = CalorPath + ".conversion.json";
        var receipt = File.ReadAllBytes(receiptPath);
        var cli = CliTestHarness.RunCli(_directory, "convert", OriginalPath, "-o", CalorPath, "--format", "json");
        Assert.Equal(1, cli.ExitCode);
        Assert.Contains("was edited after it was generated", cli.StdOut);
        Assert.Equal(calor, File.ReadAllBytes(CalorPath));
        Assert.Equal(receipt, File.ReadAllBytes(receiptPath));
    }

    [Fact]
    public async Task DeletingAPayloadLineWithoutTheByteCount_ReportsInvalidRawFrame()
    {
        ConvertWholeFile();
        var text = File.ReadAllText(CalorPath);
        const string line = "        public static int Twice(int x) => x * 2;\n";
        Assert.Contains(line, text);
        File.WriteAllText(CalorPath, text.Replace(line, "", StringComparison.Ordinal));

        var (compiled, isError) = await CallToolAsync("calor_compile", new { filePath = CalorPath });
        Assert.True(isError);
        Assert.False(compiled.GetProperty("success").GetBoolean());
        Assert.Contains(compiled.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString() == "Calor0013");
    }

    [Fact]
    public async Task InstructionTexts_StateOrPointToTheOneProcedureSentence()
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(CliTestHarness.FindRepoRoot(),
            "src", "Calor.Compiler", "Resources", "Teaching", "reference.json")))!;
        var procedure = root["preservedCSharp"]!.GetValue<string>();
        Assert.Contains("calor_convert", procedure);
        Assert.Contains("outputPath", procedure);

        var reference = EmbeddedResourceHelper.ReadResource("Calor.Compiler.Resources.current-language-reference.md");
        Assert.Contains(procedure, reference);

        // #1823 decision 3: Rule 2 rides in the four templates; it points to the calor_help features answer.
        var templates = new[] { "CLAUDE.md.template", "AGENTS.md.template", "GEMINI.md.template", "copilot-instructions.md.template" }
            .Select(EmbeddedResourceHelper.ReadTemplate).ToList();
        foreach (var template in templates)
        {
            var rule2 = Assert.Single(template.Split('\n'), l => l.StartsWith("Rule 2:", StringComparison.Ordinal));
            Assert.Contains("never edit `raw` frames", rule2);
            Assert.Contains("`calor_help` action=features", rule2);
        }

        var (features, isError) = await CallToolAsync("calor_help", new { action = "features", feature = "namespace-topology" });
        Assert.False(isError, features.ToString());
        Assert.EndsWith(procedure, features.GetProperty("guidance").GetString());

        var generated = templates.Append(reference)
            .Append(McpMessageHandler.GetPrimerContentPublic())
            .Append(new McpMessageHandler(verbose: false).GetServerInstructionsForTest());
        foreach (var text in generated)
            foreach (var l in text.Split('\n').Where(l => l.Contains("edit the `.calr` file", StringComparison.Ordinal)))
                Assert.Contains("never edit `raw` frames", l);
    }
}
