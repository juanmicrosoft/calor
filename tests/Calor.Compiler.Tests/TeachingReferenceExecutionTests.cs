using System.Text.Json.Nodes;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Commands;
using Calor.Compiler.SelfCheck;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class TeachingReferenceExecutionTests
{
    // Deliberate coverage pins: removing a program or downgrading it to cannotRun needs review.
    private static readonly string[] RunnableIds = """
        complete_records copilot_smoke complete_arrays task_8 task_14 task_23 task_37 task_39
        primer_contracts primer_branching primer_files primer_strings primer_collections
        primer_effects primer_loops primer_bindings primer_classes nested_arrays
        complete_linq complete_ranges complete_reevaluated_for complete_enum_extensions complete_postfix
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static readonly string[] CannotRunIds = [];

    // Transitional pin: programs with neither expectations nor cannotRun. Classifying one must remove it here.
    private static readonly string[] PendingIds = """
        task_0 task_1 task_2 task_3 task_4 task_5 task_6 task_7 task_9
        task_10 task_11 task_12 task_13 task_15 task_16 task_17 task_18 task_19
        task_20 task_21 task_22 task_24 task_25 task_26 task_27 task_28 task_29
        task_30 task_31 task_32 task_33 task_34 task_35 task_36 task_38
        task_40 task_41 task_42
        complex_class complex_async complex_enum complex_yield complete_objects complete_indexer
        complete_invariant complete_interface complete_using complete_interpolation
        complete_break_continue complete_inheritance complete_sync complete_documentation
        complete_decimal complete_preprocessor complete_struct complete_partial complete_unsafe
        complete_nullable complete_patterns complete_tuples complete_goto
        complete_static_class complete_namespace complete_block_namespace
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static JsonObject TeachingSource()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, ExemplarCompileChecker.TeachingSourcePath)))
            directory = directory.Parent;
        var root = directory?.FullName ?? throw new InvalidOperationException("Teaching source not found.");
        return JsonNode.Parse(File.ReadAllText(Path.Combine(root, ExemplarCompileChecker.TeachingSourcePath)))!.AsObject();
    }

    public static IEnumerable<object[]> RunnablePrograms() =>
        TeachingSource()["programs"]!.AsArray()
            .Where(program => program!["expectations"] is not null)
            .Select(program => new object[] { program!["id"]!.GetValue<string>() });

    [Fact]
    public void EveryProgram_HasExplicitExecutionCoverage()
    {
        var source = TeachingSource();
        ValidateCoverage(source["programs"]!.AsArray());
        Assert.All(source["primer"]!["programs"]!.AsArray(),
            id => Assert.Contains(id!.GetValue<string>(), RunnableIds));
    }

    [Theory]
    [MemberData(nameof(RunnablePrograms))]
    public async Task ReferenceProgram_ExecutesEveryExpectation(string id)
    {
        var program = TeachingSource()["programs"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == id)!;
        var expectations = program["expectations"]!.AsArray();
        var observations = await Execute(id, program["calor"]!.GetValue<string>(), expectations);
        AssertObservations(id, expectations, observations);
    }

    [Fact]
    public void ExecutionMetadata_IsNotRenderedIntoAnyTeachingOutput()
    {
        var source = TeachingSource();
        var withMetadata = ExemplarCompileChecker.GenerateTeachingResources(source.ToJsonString());
        foreach (var program in source["programs"]!.AsArray())
        {
            program!.AsObject().Remove("expectations");
            program.AsObject().Remove("cannotRun");
        }
        var withoutMetadata = ExemplarCompileChecker.GenerateTeachingResources(source.ToJsonString());
        Assert.Equal(withMetadata.Keys, withoutMetadata.Keys);
        foreach (var (path, text) in withMetadata)
            Assert.Equal(text, withoutMetadata[path]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("deleted")]
    [InlineData("downgraded")]
    [InlineData("both")]
    [InlineData("empty")]
    [InlineData("no-observation")]
    [InlineData("conflicting-observation")]
    [InlineData("typo")]
    [InlineData("blank-reason")]
    [InlineData("multiline-reason")]
    [InlineData("pending-classified")]
    public void CoverageGuard_RejectsMissingOrWeakenedExpectations(string mutation)
    {
        var programs = TeachingSource()["programs"]!.AsArray();
        var program = programs[0]!.AsObject();
        switch (mutation)
        {
            case "missing": program.Remove("expectations"); break;
            case "deleted": programs.RemoveAt(0); break;
            case "downgraded":
                program.Remove("expectations");
                program["cannotRun"] = "No longer exercised.";
                break;
            case "both": program["cannotRun"] = "Conflicts with expectations."; break;
            case "empty": program["expectations"] = new JsonArray(); break;
            case "no-observation": program["expectations"]![0]!.AsObject().Remove("returns"); break;
            case "conflicting-observation": program["expectations"]![0]!["throws"] = "System.Exception"; break;
            case "typo": program["expectations"]![0]!["stdOut"] = "ignored?"; break;
            case "blank-reason":
            case "multiline-reason":
                programs.Single(p => p!["id"]!.GetValue<string>() == "task_26")!["cannotRun"] =
                    mutation == "blank-reason" ? " " : "First line\nSecond line";
                break;
            case "pending-classified":
                programs.Single(p => p!["id"]!.GetValue<string>() == "task_26")!["cannotRun"] = "Not yet reviewed.";
                break;
        }
        Assert.Throws<InvalidDataException>(() => ValidateCoverage(programs));
    }

    [Theory]
    [InlineData("returns")]
    [InlineData("stdout")]
    [InlineData("throws")]
    [InlineData("unexpected-exception")]
    public async Task Runner_RejectsWrongResultsOutputAndExceptions(string mutation)
    {
        var expectation = new JsonObject { ["call"] = "GlobalModule.Value()", ["returns"] = 7, ["stdout"] = "value\n" };
        var expectations = new JsonArray(expectation);
        var observations = await Execute("negative-control", """
            module RunnerControl
              func Value () → int
                ! cw
                Console.WriteLine("value")
                return 7
            """, expectations);
        AssertObservations("positive-control", expectations, observations);
        switch (mutation)
        {
            case "returns": expectation["returns"] = 8; break;
            case "stdout": expectation["stdout"] = "value"; break;
            case "throws":
                expectation.Remove("returns");
                expectation["throws"] = "System.InvalidOperationException";
                break;
            case "unexpected-exception":
                observations = await Execute("unexpected-exception", """
                    module RunnerControl
                      func Value () → int
                        ! cw, alloc, throw
                        Console.WriteLine("value")
                        throw new System.InvalidOperationException()
                    """, expectations);
                break;
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertObservations(mutation, expectations, observations));
    }

    [Fact]
    public async Task Runner_TerminatesNonterminatingExamples()
    {
        var expectations = new JsonArray(new JsonObject { ["call"] = "GlobalModule.Spin()", ["returns"] = 0 });
        var failure = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(() => Execute("nonterminating", """
            module Nonterminating
              func Spin () → int
                !
                while true
                  let int:value = 1
                return 0
            """, expectations, TimeSpan.FromSeconds(2)));
        Assert.Contains("timed out", failure.Message);
    }

    private static void ValidateCoverage(JsonArray programs)
    {
        var runnable = new List<string>();
        var cannotRun = new List<string>();
        var pending = new List<string>();
        foreach (var node in programs)
        {
            var program = node!.AsObject();
            var id = program["id"]!.GetValue<string>();
            var hasExpectations = program.ContainsKey("expectations");
            var hasReason = program.ContainsKey("cannotRun");
            if (!hasExpectations && !hasReason)
            {
                pending.Add(id);
                continue;
            }
            if (hasExpectations == hasReason)
                throw new InvalidDataException($"{id}: provide either expectations or cannotRun.");
            if (hasReason)
            {
                RequireText(program, "cannotRun", id, oneLine: true);
                cannotRun.Add(id);
                continue;
            }
            if (program["expectations"] is not JsonArray { Count: > 0 } expectations)
                throw new InvalidDataException($"{id}: expectations must be a nonempty array.");
            foreach (var item in expectations)
            {
                var expectation = item!.AsObject();
                RequireText(expectation, "call", id);
                var returns = expectation.ContainsKey("returns");
                var throws = expectation.ContainsKey("throws");
                if ((!returns && !throws && !expectation.ContainsKey("stdout")) || (returns && throws))
                    throw new InvalidDataException($"{id}: specify returns, throws or stdout; returns and throws conflict.");
                foreach (var (field, value) in expectation)
                {
                    if (field is not ("call" or "setup" or "stdin" or "returns" or "throws" or "stdout"))
                        throw new InvalidDataException($"{id}: unknown expectation field '{field}'.");
                    if (field != "returns" && (value is not JsonValue scalar || !scalar.TryGetValue<string>(out _)))
                        throw new InvalidDataException($"{id}: {field} must be a string.");
                }
                if (throws)
                    RequireText(expectation, "throws", id, oneLine: true);
            }
            runnable.Add(id);
        }
        if (!runnable.Order(StringComparer.Ordinal).SequenceEqual(RunnableIds.Order(StringComparer.Ordinal))
            || !cannotRun.Order(StringComparer.Ordinal).SequenceEqual(CannotRunIds.Order(StringComparer.Ordinal))
            || !pending.Order(StringComparer.Ordinal).SequenceEqual(PendingIds.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Teaching execution coverage changed. Review the runnable/cannotRun/pending ID pins.");
    }

    private static void RequireText(JsonObject node, string field, string id, bool oneLine = false)
    {
        if (node[field] is not JsonValue value || !value.TryGetValue<string>(out var text)
            || string.IsNullOrWhiteSpace(text) || (oneLine && text.IndexOfAny(['\r', '\n']) >= 0))
            throw new InvalidDataException($"{id}: {field} must be nonblank{(oneLine ? " single-line" : "")} text.");
    }

    private static void AssertObservations(string id, JsonArray expectations, JsonArray observations)
    {
        Assert.Equal(expectations.Count, observations.Count);
        for (var index = 0; index < expectations.Count; index++)
        {
            var expected = expectations[index]!.AsObject();
            var actual = observations[index]!;
            var context = $"{id} expectation {index + 1} ({expected["call"]}): {actual}";
            Assert.True(JsonNode.DeepEquals(expected["throws"], actual["exception"]), context);
            if (expected.ContainsKey("returns"))
                Assert.True(JsonNode.DeepEquals(expected["returns"], actual["returns"]), context);
            Assert.True((expected["stdout"]?.GetValue<string>() ?? "") == actual["stdout"]!.GetValue<string>(), context);
            Assert.True(actual["stderr"]!.GetValue<string>() == "", context);
        }
    }

    private static async Task<JsonArray> Execute(
        string id, string source, JsonArray expectations, TimeSpan? timeout = null)
    {
        var compiled = Program.Compile(source, id + ".calr.txt");
        Assert.False(compiled.HasErrors, $"{id}: {string.Join("\n", compiled.Diagnostics)}");
        var directory = Directory.CreateTempSubdirectory("calor-teaching-").FullName;
        try
        {
            var steps = expectations.Select((node, index) =>
            {
                var expectation = node!.AsObject();
                var call = expectation["call"]!.GetValue<string>();
                var body = expectation.ContainsKey("returns") ? $"return {call};" : $"{call}; return null;";
                var input = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(
                    expectation["stdin"]?.GetValue<string>() ?? "", quote: true);
                return $$"""
                    {
                        Directory.SetCurrentDirectory(Directory.CreateDirectory(Path.Combine(root, "case-{{index}}")).FullName);
                        Console.SetIn(new StringReader({{input}}));
                        using var output = new StringWriter(CultureInfo.InvariantCulture);
                        using var error = new StringWriter(CultureInfo.InvariantCulture);
                        Console.SetOut(output);
                        Console.SetError(error);
                        {{expectation["setup"]?.GetValue<string>()}}
                        async Task<object?> Invoke() { {{body}} }
                        object? value = null;
                        string? exception = null;
                        try { value = await Invoke(); }
                        catch (Exception caught) { exception = caught.GetType().FullName; }
                        observations.Add(new { returns = value, exception,
                            stdout = output.ToString().Replace("\r\n", "\n"),
                            stderr = error.ToString().Replace("\r\n", "\n") });
                    }
                    """;
            });
            var probe = $$"""
                using System;
                using System.Collections.Generic;
                using System.Globalization;
                using System.IO;
                using System.Linq;
                using System.Threading.Tasks;
                public static class TeachingProbe
                {
                    public static async Task Main()
                    {
                        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
                        var root = Directory.GetCurrentDirectory();
                        var observations = new List<object>();
                        {{string.Join("\n", steps)}}
                        File.WriteAllText(Path.Combine(root, "observations.json"),
                            System.Text.Json.JsonSerializer.Serialize(observations));
                    }
                }
                """;
            var compilation = CSharpCompilation.Create("TeachingExample",
                new[] { compiled.GeneratedCode, probe }.Select(text => CSharpSyntaxTree.ParseText(text)),
                GeneratedCSharpCompiler.References,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication, mainTypeName: "TeachingProbe",
                    nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));
            var assembly = Path.Combine(directory, "TeachingExample.dll");
            var emission = compilation.Emit(assembly);
            Assert.True(emission.Success, $"{id}: {string.Join("\n", emission.Diagnostics)}");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Calor.Compiler.Tests.runtimeconfig.json"),
                Path.Combine(directory, "TeachingExample.runtimeconfig.json"));
            File.Copy(typeof(Calor.Runtime.ContractViolationException).Assembly.Location,
                Path.Combine(directory, "Calor.Runtime.dll"));

            // A loop regression or stack overflow must fail this case, not hang/crash the test host.
            var process = await ExecutionWorkspace.CaptureProcessAsync("dotnet", [assembly], directory,
                timeout ?? TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(process.ExitCode == 0 && !process.TimedOut, $"{id}: {process.Output}");
            Assert.True(process.Output == "", $"{id}: unexpected process output: {process.Output}");
            var result = Path.Combine(directory, "observations.json");
            Assert.True(File.Exists(result), $"{id}: execution did not produce observations.");
            return JsonNode.Parse(await File.ReadAllTextAsync(result))!.AsArray();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
