using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Init;
using Calor.Compiler.Mcp.Tools;
using Calor.Compiler.SelfCheck;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1835: the example bank served by <c>calor_help</c> and the <c>calor init</c> starter. Every
/// program must compile, run against its expectation (or say why it cannot), pass the formatter and
/// the lint unchanged, and must not be the answer to an evaluation pair.
/// </summary>
public sealed class ExampleBankTests
{
    private const int WholeTaskMinimumLines = 20;
    private const int WholeTaskMaximumLines = 60;

    private static readonly string Root = CliTestHarness.FindRepoRoot();

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative));

    private static JsonObject Packaged() =>
        JsonNode.Parse(EmbeddedResourceHelper.ReadResource("Calor.Compiler.Resources.example-bank.json"))!.AsObject();

    private static IEnumerable<JsonObject> Entries() =>
        Packaged()["entries"]!.AsArray().Select(entry => entry!.AsObject());

    private static string Text(JsonNode node, string key) => node[key]!.GetValue<string>();

    public static IEnumerable<object[]> AllIds() => Entries().Select(e => new object[] { Text(e, "id") });

    public static IEnumerable<object[]> BankOwnedRunnableIds() => Entries()
        .Where(e => Text(e, "source") == "bank" && e.ContainsKey("expectations"))
        .Select(e => new object[] { Text(e, "id") });

    private static JsonObject Entry(string id) => Entries().Single(e => Text(e, "id") == id);

    [Fact]
    public void PackagedBank_IsTheGeneratedMirrorOfItsSources()
    {
        var expected = ExemplarCompileChecker.GenerateExampleBank(
            Read(ExemplarCompileChecker.TeachingSourcePath), Read(ExemplarCompileChecker.ExampleBankSourcePath));
        Assert.Equal(expected, Read(ExemplarCompileChecker.ExampleBankPath).Replace("\r\n", "\n"));
        Assert.Equal(expected, EmbeddedResourceHelper.ReadResource("Calor.Compiler.Resources.example-bank.json").Replace("\r\n", "\n"));
    }

    [Fact]
    public void EveryEntry_HasTheIndexFields_AndEveryTeachingProgramIsIndexed()
    {
        var teaching = JsonNode.Parse(Read(ExemplarCompileChecker.TeachingSourcePath))!;
        var constructs = teaching["constructs"]!.AsArray().Select(c => Text(c!, "id")).ToHashSet();
        var shapes = Packaged()["shapes"]!.AsObject().Select(pair => pair.Key).Append(ExemplarCompileChecker.ConstructOnlyShape).ToHashSet();
        var entries = Entries().ToList();
        Assert.Equal(entries.Count, entries.Select(e => Text(e, "id")).Distinct().Count());
        Assert.Equal(entries.Count, entries.Select(e => Text(e, "query").ToLowerInvariant()).Distinct().Count());
        Assert.Superset(teaching["programs"]!.AsArray().Select(p => Text(p!, "id")).ToHashSet(),
            entries.Select(e => Text(e, "id")).ToHashSet());
        foreach (var entry in entries)
        {
            var id = Text(entry, "id");
            Assert.False(string.IsNullOrWhiteSpace(Text(entry, "title")), id);
            Assert.False(string.IsNullOrWhiteSpace(Text(entry, "query")), id);
            Assert.Contains(Text(entry, "shape"), shapes);
            Assert.NotEmpty(entry["constructs"]!.AsArray());
            Assert.All(entry["constructs"]!.AsArray(), c => Assert.Contains(c!.GetValue<string>(), constructs));
            Assert.True(entry.ContainsKey("expectations") != entry.ContainsKey("cannotRun"), id);
            if (entry["cannotRun"] is { } reason)
                Assert.DoesNotMatch("[\r\n]", reason.GetValue<string>());
            else
                Assert.All(entry["expectations"]!.AsArray(), e => Assert.True(
                    e!["call"] != null && (e.AsObject().ContainsKey("returns") || e["throws"] != null || e["stdout"] != null), id));
        }
    }

    [Theory]
    [MemberData(nameof(AllIds))]
    public void Program_CompilesToValidCSharp(string id)
    {
        // The check that check 11 of `calor self-check docs` applies to the reference programs.
        var findings = new List<Diagnostic>();
        ExemplarCompileChecker.CheckCompletePrograms(
            new DocFile(id + ".calr", "```calor\n" + Text(Entry(id), "calor") + "\n```\n"), findings);
        Assert.True(findings.Count == 0, $"{id}: {string.Join("\n", findings)}");
    }

    [Theory]
    [MemberData(nameof(BankOwnedRunnableIds))]
    public async Task BankProgram_ExecutesEveryExpectation(string id)
    {
        var entry = Entry(id);
        var expectations = entry["expectations"]!.AsArray();
        var observations = await TeachingReferenceExecutionTests.Execute(id, Text(entry, "calor"), expectations);
        TeachingReferenceExecutionTests.AssertObservations(id, expectations, observations);
    }

    [Fact]
    public void ExecutedPrograms_AreExactlyTheEntriesWithAnExpectation()
    {
        var executed = TeachingReferenceExecutionTests.RunnablePrograms()
            .Concat(BankOwnedRunnableIds()).Select(row => (string)row[0]).ToList();
        Assert.Equal(executed.Count, executed.Distinct().Count());
        Assert.Equal(
            Entries().Where(e => e.ContainsKey("expectations")).Select(e => Text(e, "id")).Order(StringComparer.Ordinal),
            executed.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryProgram_IsFormattedAndLintClean()
    {
        var directory = Directory.CreateTempSubdirectory("calor-bank-").FullName;
        try
        {
            var files = Entries().Select(entry =>
            {
                var path = Path.Combine(directory, Text(entry, "id") + ".calr");
                File.WriteAllText(path, Text(entry, "calor") + "\n");
                return path;
            }).ToArray();
            var format = CliTestHarness.RunCli(directory, ["format", "--check", .. files]);
            Assert.True(format.ExitCode == 0, format.StdOut + format.StdErr);
            var lint = CliTestHarness.RunCli(directory, ["lint", "--check", "--verbose", .. files]);
            Assert.True(lint.ExitCode == 0, lint.StdOut + lint.StdErr);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void NoProgram_SharesTwoFunctionNamesWithAnEvaluationPairSolution()
    {
        var pairs = Path.Combine(Root, "tests", "TestData", "ActiveSyntax", "bench", "phase0-agent-native", "pairs");
        var solutions = Directory.GetDirectories(pairs)
            .Select(pair => (Pair: Path.GetFileName(pair), Names: Directory
                .GetFiles(Path.Combine(pair, "reference", "calor"), "*.calr*")
                .SelectMany(file => FunctionNames(File.ReadAllText(file))).ToHashSet()))
            .ToList();
        Assert.True(solutions.Count >= 25 && solutions.All(s => s.Names.Count > 0), "pair reference solutions not found");
        foreach (var entry in Entries())
        {
            var names = FunctionNames(Text(entry, "calor")).ToHashSet();
            foreach (var (pair, solution) in solutions)
                Assert.True(names.Intersect(solution).Count() < 2,
                    $"{Text(entry, "id")} shares {string.Join(", ", names.Intersect(solution))} with {pair}.");
        }
    }

    private static IEnumerable<string> FunctionNames(string source) =>
        Regex.Matches(source, @"^\s*func\s+@?([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline).Select(m => m.Groups[1].Value);

    [Fact]
    public void EveryShape_HasAtLeastTwoWholeTaskPrograms()
    {
        foreach (var (shape, _) in Packaged()["shapes"]!.AsObject())
        {
            var whole = Entries().Where(e => Text(e, "shape") == shape)
                .Count(e => Text(e, "calor").Split('\n').Length is >= WholeTaskMinimumLines and <= WholeTaskMaximumLines);
            Assert.True(whole >= 2, $"Shape '{shape}' has {whole} programs of {WholeTaskMinimumLines} to {WholeTaskMaximumLines} lines.");
        }
    }

    [Fact]
    public void EveryConstruct_HasAnExecutedProgramOrACannotRunReason()
    {
        var teaching = JsonNode.Parse(Read(ExemplarCompileChecker.TeachingSourcePath))!;
        foreach (var construct in teaching["constructs"]!.AsArray())
        {
            if (construct!["lookupOnly"]?.GetValue<bool>() == true)
                continue;
            var id = Text(construct, "id");
            Assert.True(Entries().Any(e => e["constructs"]!.AsArray().Any(c => c!.GetValue<string>() == id)),
                $"No bank program demonstrates construct '{id}'.");
        }
    }

    [Theory]
    [MemberData(nameof(AllIds))]
    public async Task LookupQuery_ReturnsItsProgramWithItsShape(string id)
    {
        var entry = Entry(id);
        var result = await new HelpTool().ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "syntax", query = Text(entry, "query") }));
        Assert.False(result.IsError, result.Content[0].Text);
        var examples = JsonDocument.Parse(result.Content[0].Text!).RootElement.GetProperty("examples");
        Assert.InRange(examples.GetArrayLength(), 1, 2);
        Assert.Equal(id, examples[0].GetProperty("programId").GetString());
        Assert.Equal(Text(entry, "shape"), examples[0].GetProperty("shape").GetString());
        Assert.Equal(Text(entry, "calor"), examples[0].GetProperty("calor").GetString());
    }

    [Theory]
    [InlineData("append lines to a journal file and rewrite the file to mark an entry", "file-journal")]
    [InlineData("split escaped fields of a delimited line into a list and join them back", "delimited-text")]
    [InlineData("compute a parking fee from minutes with a daily cap", "integer-rules")]
    [InlineData("compute averages over a sliding window of an int array", "array-window")]
    [InlineData("count words into a dictionary updated in place", "keyed-state")]
    [InlineData("write a class with fields a constructor and deposit methods", "class-state")]
    [InlineData("read a text file asynchronously and count its words with await", "async-io")]
    [InlineData("step an enum to its next state with match", "match-enum")]
    public async Task TaskPhrasedQuery_ReturnsAProgramOfThatShape(string query, string shape)
    {
        var result = await new HelpTool().ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "syntax", query }));
        var examples = JsonDocument.Parse(result.Content[0].Text!).RootElement.GetProperty("examples");
        Assert.InRange(examples.GetArrayLength(), 1, 2);
        Assert.Equal(shape, examples[0].GetProperty("shape").GetString());
    }

    [Fact]
    public async Task ExampleList_ReturnsEveryBankEntry()
    {
        var result = await new HelpTool().ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "example", list = true }));
        var listed = JsonDocument.Parse(result.Content[0].Text!).RootElement;
        Assert.Equal(Text(Packaged(), "starter"), listed.GetProperty("starter").GetString());
        Assert.Equal(Entries().Select(e => Text(e, "id")),
            listed.GetProperty("examples").EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        Assert.All(listed.GetProperty("examples").EnumerateArray(), e =>
        {
            Assert.False(e.TryGetProperty("calor", out _));
            Assert.NotEmpty(e.GetProperty("constructs").EnumerateArray());
            Assert.NotEmpty(e.GetProperty("shape").GetString()!);
            Assert.NotEmpty(e.GetProperty("title").GetString()!);
        });
    }

    [Theory]
    [InlineData("bank_todo_file")]
    [InlineData("task_26")]
    [InlineData("BANK_RING_BUFFER")]
    public async Task ExampleByName_ReturnsOneProgramWithItsExpectation(string name)
    {
        var entry = Entry(name.ToLowerInvariant());
        var result = await new HelpTool().ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "example", name }));
        var example = JsonNode.Parse(result.Content[0].Text!)!;
        Assert.Equal(Text(entry, "id"), Text(example, "id"));
        Assert.Equal(Text(entry, "calor"), Text(example, "calor"));
        Assert.True(JsonNode.DeepEquals(entry["expectations"], example["expectations"]));
        Assert.Equal(entry["cannotRun"]?.GetValue<string>(), example["cannotRun"]?.GetValue<string>());
    }

    [Fact]
    public async Task ExampleSearch_NarrowsByWords_AndReportsMisses()
    {
        var tool = new HelpTool();
        var search = JsonNode.Parse((await tool.ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "example", name = "ring buffer" }))).Content[0].Text!)!;
        Assert.Equal("bank_ring_buffer", Text(search, "id"));
        var miss = JsonNode.Parse((await tool.ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "example", name = "quantum entanglement" }))).Content[0].Text!)!;
        Assert.Contains("list", Text(miss, "error"));
        Assert.True((await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { action = "example" }))).IsError);
    }

    [Fact]
    public void InitStarter_IsByteIdenticalToTheNamedBankProgram()
    {
        var directory = Directory.CreateTempSubdirectory("calor-bank-init-").FullName;
        try
        {
            var project = Path.Combine(directory, "App.csproj");
            File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            var (code, stdout, stderr) = CliTestHarness.RunCli(directory, ["init", "--project", project, "--ai", "github", "--starter"]);
            Assert.True(code == 0, stdout + stderr);
            var starter = Entry(Text(Packaged(), "starter"));
            Assert.Equal("primer_branching", Text(starter, "id"));
            Assert.Equal(Text(starter, "calor") + "\n", File.ReadAllText(Path.Combine(directory, "Branching.calr")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("unindexed")]
    [InlineData("override")]
    [InlineData("shape")]
    [InlineData("query")]
    [InlineData("construct")]
    [InlineData("no-expectation")]
    public void Generator_RejectsAnIncompleteIndex(string mutation)
    {
        var bank = JsonNode.Parse(Read(ExemplarCompileChecker.ExampleBankSourcePath))!;
        var entries = bank["entries"]!.AsArray();
        var owned = entries.Select(e => e!.AsObject()).First(e => e.ContainsKey("calor"));
        switch (mutation)
        {
            case "unindexed": entries.RemoveAt(0); break;
            case "override": entries[0]!["calor"] = Text(owned, "calor"); break;
            case "shape": owned["shape"] = "unlisted-shape"; break;
            case "query": owned["query"] = Text(entries[0]!, "query"); break;
            case "construct": owned["constructs"] = new JsonArray("no_such_construct"); break;
            case "no-expectation": owned.Remove("expectations"); break;
        }
        Assert.Throws<InvalidDataException>(() => ExemplarCompileChecker.GenerateExampleBank(
            Read(ExemplarCompileChecker.TeachingSourcePath), bank.ToJsonString()));
    }
}
