using Assembly = System.Reflection.Assembly;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Calor.Compiler.Analysis;
using Calor.Compiler.Analysis.Security;
using Calor.Compiler.Analysis.Dataflow;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace Calor.Compiler.Tests.Analysis;

public sealed class BenchmarkSubjectRegressionTests(ITestOutputHelper output)
{
    // These are unresolved analysis observations, never waivers for a missing seeded finding.
    // Keep EXPECTED unchanged in the subjects and remove a gap when its analysis is fixed.
    private static readonly IReadOnlyDictionary<string, string> SafeCaseGaps = new Dictionary<string, string>
    {
    };

    [Theory]
    [InlineData("security/command-injection.calr", 14, 10)]
    [InlineData("security/sql-injection.calr", 6, 3)]
    [InlineData("security/path-traversal.calr", 10, 7)]
    [InlineData("arithmetic/div-by-zero.calr", 8, 4)]
    [InlineData("arithmetic/overflow.calr", 11, 7)]
    [InlineData("loops/bounds-violation.calr", 11, 7)]
    [InlineData("null-safety/null-deref.calr", 8, 3)]
    public void Subjects_ParseBindCompileAndVerifySeededFindings_WithNamedSafeCaseGaps(
        string relativePath, int functionCount, int seededFindingCount)
    {
        var source = ReadSubject(relativePath);
        Assert.Equal(seededFindingCount, Regex.Matches(source, @"// EXPECTED: Calor\d+").Count);
        var helperCount = relativePath is "security/sql-injection.calr" or "security/path-traversal.calr" ? 1 : 0;
        Assert.Equal(functionCount - seededFindingCount + helperCount,
            Regex.Matches(source, @"// EXPECTED: No warnings").Count);
        var parseDiagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, parseDiagnostics).TokenizeAllForParser(), parseDiagnostics).Parse();
        Assert.False(parseDiagnostics.HasErrors, string.Join("\n", parseDiagnostics));
        Assert.Equal(functionCount, module.Functions.Count);

        var bindingDiagnostics = new DiagnosticBag();
        var bound = new Binder(bindingDiagnostics).Bind(module);
        Assert.Equal(functionCount + helperCount, bound.Functions.Count);
        Assert.False(bindingDiagnostics.HasErrors, string.Join("\n", bindingDiagnostics));
        Assert.DoesNotContain(bindingDiagnostics, d => d.Code == DiagnosticCode.AnalysisIncomplete);
        // Effects are a separate analysis; every subject must generate Roslyn-clean C#.
        var compilation = Program.Compile(source, relativePath, new CompilationOptions { EnforceEffects = false });
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics));
        Assert.NotEmpty(compilation.GeneratedCode);

        var findings = new DiagnosticBag();
        var analysis = new VerificationAnalysisPass(findings, new VerificationAnalysisOptions
        {
            EnableDataflow = false,
            EnableBugPatterns = !relativePath.StartsWith("security/", StringComparison.Ordinal),
            EnableTaintAnalysis = relativePath.StartsWith("security/", StringComparison.Ordinal),
            TaintOptions = relativePath == "security/sql-injection.calr" ? SqlContracts(bound) : null,
        });
        if (relativePath == "security/sql-injection.calr")
            analysis.AnalyzeBound(bound);
        else
            analysis.Analyze(module);
        var targetCodes = relativePath switch
        {
            "arithmetic/div-by-zero.calr" => new[] { DiagnosticCode.DivisionByZero },
            "arithmetic/overflow.calr" => [DiagnosticCode.IntegerOverflow],
            "loops/bounds-violation.calr" => [DiagnosticCode.IndexOutOfBounds],
            "null-safety/null-deref.calr" => [DiagnosticCode.NullDereference],
            _ => [DiagnosticCode.SqlInjection, DiagnosticCode.CommandInjection, DiagnosticCode.PathTraversal],
        };

        AssertSubjectExpectations(source, relativePath, bound, findings, targetCodes);
    }

    private void AssertSubjectExpectations(string source, string relativePath, BoundModule bound,
        DiagnosticBag findings, string[] targetCodes)
    {
        var functions = bound.Functions.OrderBy(function => function.Span.Start).ToArray();
        var observedGaps = new HashSet<string>();
        foreach (var function in functions)
        {
            var start = function.Span.Start;
            var end = function.Span.End;
            var expectation = Regex.Match(source[start..end], @"// EXPECTED: (Calor\d+|No warnings)");
            Assert.True(expectation.Success, $"Missing EXPECTED in {function.Symbol.Name}");
            var actual = findings.Where(d => targetCodes.Contains(d.Code) && d.Span.Start >= start && d.Span.Start < end)
                .Select(d => d.Code).Distinct().Order().ToArray();
            var expected = expectation.Groups[1].Value;
            output.WriteLine($"{function.Symbol.Name}: expected {expected}; actual {string.Join(", ", actual)}");
            var key = $"{relativePath}:{function.Symbol.Name}";
            if (SafeCaseGaps.TryGetValue(key, out var gapCode))
            {
                Assert.Equal("No warnings", expected);
                Assert.Equal(new[] { gapCode }, actual);
                observedGaps.Add(key);
                output.WriteLine($"UNRESOLVED SAFE-CASE OBSERVATION (#1858): {key}");
            }
            else
            {
                Assert.True((expected == "No warnings" ? Array.Empty<string>() : new[] { expected }).SequenceEqual(actual),
                    $"{function.Symbol.Name}: expected {expected}; actual {string.Join(", ", actual)}");
            }
        }
        Assert.Equal(SafeCaseGaps.Keys.Where(key => key.StartsWith(relativePath + ":", StringComparison.Ordinal)).Order(),
            observedGaps.Order());
    }

    [Fact]
    public void SubjectExpectations_DoNotMaskHelperFindingWithCallersExpectedCode()
    {
        const string relativePath = "security/path-traversal.calr";
        var source = ReadSubject(relativePath);
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        var bound = new Binder(diagnostics).Bind(module);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        new TaintAnalysisRunner(diagnostics).Analyze(bound);
        var helper = Assert.Single(bound.Functions.Where(function =>
            function.Symbol.Name.EndsWith(".GetFileName", StringComparison.Ordinal)));
        diagnostics.ReportWarning(helper.Body[0].Span, DiagnosticCode.PathTraversal, "deliberate helper finding");
        var exception = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertSubjectExpectations(source, relativePath, bound, diagnostics, [DiagnosticCode.PathTraversal]));
        Assert.Contains("GetFileName", exception.Message);
    }

    private static string ReadSubject(string relativePath)
    {
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "benchmarks")))
            root = Path.GetDirectoryName(root)
                ?? throw new DirectoryNotFoundException("Repository benchmarks directory not found.");
        return File.ReadAllText(ActiveSyntaxInputs.ForCurrentCompiler(
            root, Path.Combine(root, "benchmarks", relativePath)));
    }

    private static TaintAnalysisOptions SqlContracts(BoundModule module)
    {
        var escape = Assert.Single(module.Functions.Where(function =>
            function.ContainingTypeName == "SqlInjectionBenchmark.SqlEscaping" && function.Symbol.Name.EndsWith(".Escape", StringComparison.Ordinal)));
        return new TaintAnalysisOptions
        {
            AdditionalSanitizers =
            [
                new TaintSanitizerRule(
                    new TaintCallIdentity(FunctionSymbolId: escape.Symbol.Id), TaintSink.SqlQuery),
            ],
        };
    }

    private static Assembly CompileRecordingSubject(string subject, string sink, string recorderSource)
    {
        var result = Program.Compile(ReadSubject(subject), subject,
            new CompilationOptions { EnforceEffects = false });
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        var syntax = CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble + result.GeneratedCode);
        var root = syntax.GetRoot();
        var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression.ToString() == sink).ToArray();
        Assert.NotEmpty(calls);
        root = root.ReplaceNodes(calls, (call, _) =>
            call.WithExpression(SyntaxFactory.ParseExpression("RecordingSink.Invoke")));
        var compilation = CSharpCompilation.Create($"RecordingBenchmark_{Guid.NewGuid():N}",
            [root.SyntaxTree, CSharpSyntaxTree.ParseText(recorderSource)], GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        return Assembly.Load(stream.ToArray());
    }

    [Theory]
    [InlineData("SafeEscapedCommand", "")]
    [InlineData("SafeEscapedCommandSuffix", " ")]
    public async Task SafeEscapedCommand_PreservesOnePosixEchoArgument_AfterDotNetSplitting(string function, string suffix)
    {
        var assembly = CompileRecordingSubject("security/command-injection.calr", "System.Diagnostics.Process.Start", """
            public static class RecordingSink
            {
                public static System.Diagnostics.ProcessStartInfo Last;
                public static int Calls;
                public static System.Diagnostics.Process Invoke(string file, string arguments)
                    => Invoke(new System.Diagnostics.ProcessStartInfo(file, arguments));
                public static System.Diagnostics.Process Invoke(System.Diagnostics.ProcessStartInfo info)
                {
                    Calls++;
                    Last = info;
                    return null;
                }
                public static System.Diagnostics.Process Invoke(string file)
                    => Invoke(new System.Diagnostics.ProcessStartInfo(file));
            }
            """);
        var sink = assembly.GetType("RecordingSink", throwOnError: true)!;
        var methods = assembly.GetTypes().SelectMany(type => type.GetMethods()).Where(method => method.IsStatic).ToArray();
        var safe = Assert.Single(methods.Where(method => method.Name == function));
        var original = Assert.Single(methods.Where(method => method.Name == "VulnerableEscapedArgumentString"));
        var directory = Path.Combine(Path.GetTempPath(), $"calor-argv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var recorderPath = Path.Combine(directory, "Recorder.dll");
            var recorder = CSharpCompilation.Create("Recorder",
                [CSharpSyntaxTree.ParseText("""
                    public static class Recorder
                    {
                        public static void Main(string[] args)
                            => System.Console.Write(System.Text.Json.JsonSerializer.Serialize(args));
                    }
                    """)], GeneratedCSharpCompiler.References,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication));
            var emit = recorder.Emit(recorderPath);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            var runtimeConfig = Path.ChangeExtension(typeof(BenchmarkSubjectRegressionTests).Assembly.Location, ".runtimeconfig.json");
            Assert.True(File.Exists(runtimeConfig), runtimeConfig);

            async Task<string[]> RecordArguments(ProcessStartInfo captured)
            {
                Assert.Equal("/bin/sh", captured.FileName);
                Assert.False(captured.UseShellExecute);
                // Execute only the managed argv recorder, never the captured executable or script.
                var start = new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                string[] prefix = ["exec", "--runtimeconfig", runtimeConfig, recorderPath];
                if (captured.ArgumentList.Count > 0)
                {
                    Assert.Empty(captured.Arguments);
                    foreach (var argument in prefix.Concat(captured.ArgumentList))
                        start.ArgumentList.Add(argument);
                }
                else
                {
                    start.Arguments = string.Join(" ", prefix.Select(argument => $"\"{argument}\""))
                        + " " + captured.Arguments;
                }
                using var process = Process.Start(start)!;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                    var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                    await process.WaitForExitAsync(timeout.Token);
                    var error = await stderr;
                    Assert.True(process.ExitCode == 0, error);
                    return JsonSerializer.Deserialize<string[]>(await stdout)!;
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync();
                    }
                }
            }

            string[] inputs = ["", "ordinary", "'", "\"", "\\", ";", "$(echo INJECTED)",
                "it's", "'; echo INJECTED; '", "'\"\\;$(echo INJECTED)", "line\nbreak"];
            foreach (var input in inputs)
            {
                sink.GetField("Calls")!.SetValue(null, 0);
                Assert.Equal(0, safe.Invoke(null, [input]));
                Assert.Equal(1, sink.GetField("Calls")!.GetValue(null));
                var captured = Assert.IsType<ProcessStartInfo>(sink.GetField("Last")!.GetValue(null));
                var arguments = await RecordArguments(captured);
                Assert.Equal(2, arguments.Length);
                Assert.Equal("-c", arguments[0]);
                Assert.EndsWith(suffix, arguments[1]);
                var script = arguments[1][..(arguments[1].Length - suffix.Length)];
                Assert.StartsWith("echo '", script);
                Assert.EndsWith("'", script);
                var literal = script["echo '".Length..^1];
                // Only POSIX single-quoted text and the exact close/escaped-quote/reopen sequence.
                Assert.DoesNotContain("'", literal.Replace("'\\''", "", StringComparison.Ordinal));
                Assert.Equal(input, literal.Replace("'\\''", "'", StringComparison.Ordinal));
            }

            const string hostile = "'; echo INJECTED; '";
            sink.GetField("Calls")!.SetValue(null, 0);
            Assert.Equal(0, original.Invoke(null, [hostile]));
            Assert.Equal(1, sink.GetField("Calls")!.GetValue(null));
            var oldArguments = await RecordArguments(
                Assert.IsType<ProcessStartInfo>(sink.GetField("Last")!.GetValue(null)));
            Assert.Equal(new[] { "-c", "echo ''\\\\''; echo INJECTED; '\\\\'''" }, oldArguments);
            Assert.Contains("'", oldArguments[1]["echo '".Length..^1]
                .Replace("'\\''", "", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("command-injection", "mutable")]
    [InlineData("command-injection", "non-posix")]
    [InlineData("command-injection", "other-shell-path")]
    [InlineData("command-injection", "wrong-flag")]
    [InlineData("command-injection", "later-transform")]
    [InlineData("command-injection", "tainted-suffix")]
    [InlineData("command-injection", "reevaluate")]
    [InlineData("command-injection", "aliased-config")]
    [InlineData("command-injection", "unknown-executable")]
    [InlineData("command-injection", "object-initializer")]
    [InlineData("command-injection", "helper-config")]
    [InlineData("command-injection", "compound-config")]
    [InlineData("command-injection", "bypassed-add")]
    [InlineData("command-injection", "extra-list-use")]
    [InlineData("command-injection", "aliased-list")]
    [InlineData("command-injection", "nested-list-use")]
    [InlineData("command-injection", "deep-list-use")]
    [InlineData("command-injection", "missing-launch")]
    [InlineData("command-injection", "reordered-named-replace")]
    [InlineData("command-injection", "array-unknown-executable")]
    [InlineData("command-injection", "array-object-initializer")]
    [InlineData("command-injection", "array-helper-config")]
    [InlineData("command-injection", "array-compound-config")]
    [InlineData("command-injection", "array-assigned-config-alias")]
    [InlineData("path-traversal", "mutable")]
    [InlineData("path-traversal", "non-dominating")]
    [InlineData("path-traversal", "late-guard")]
    [InlineData("path-traversal", "mutable-snapshot")]
    [InlineData("path-traversal", "later-suffix")]
    [InlineData("path-traversal", "bare-basename")]
    [InlineData("path-traversal", "object-basename")]
    [InlineData("path-traversal", "aliased-mutable-snapshot")]
    public void TaintPrecision_RejectsUnmodeledVariants(string subject, string variant)
    {
        var source = ReadSubject($"security/{subject}.calr");
        var function = subject == "command-injection"
            ? variant.StartsWith("array-", StringComparison.Ordinal) ? "SafeArrayExec" : "SafeEscapedCommand"
            : "SafeSanitizedPath";
        var start = source.IndexOf($"  func {function} ", StringComparison.Ordinal);
        var end = source.IndexOf("\n  func ", start + 1, StringComparison.Ordinal);
        var body = source[start..end];
        var changed = (subject, variant) switch
        {
            ("command-injection", "mutable") => body.Replace("let string:quoted", "var string:quoted", StringComparison.Ordinal),
            (_, "non-posix") => body.Replace("\"/bin/sh\"", "\"cmd.exe\"", StringComparison.Ordinal),
            (_, "other-shell-path") => body.Replace("\"/bin/sh\"", "\"/usr/bin/sh\"", StringComparison.Ordinal),
            (_, "wrong-flag") => body.Replace("\"-c\"", "\"-Command\"", StringComparison.Ordinal),
            (_, "later-transform") => body.Replace("\"echo \" + safe", "\"echo \" + safe.ToUpper()", StringComparison.Ordinal),
            (_, "tainted-suffix") => body.Replace("\"echo \" + safe", "\"echo \" + safe + user_input", StringComparison.Ordinal),
            (_, "reevaluate") => body.Replace("\"echo \" + safe", "\"eval \" + safe", StringComparison.Ordinal),
            (_, "aliased-config") => body.Replace("    set startInfo.UseShellExecute false",
                "    let alias = startInfo\n    set alias.FileName \"cmd.exe\"\n    set startInfo.UseShellExecute false", StringComparison.Ordinal),
            (_, "unknown-executable") => body.Replace("\"/bin/sh\"", "\"python3\"", StringComparison.Ordinal),
            (_, "array-unknown-executable") => body.Replace("\"ls\"", "\"python3\"", StringComparison.Ordinal),
            (_, "object-initializer") => body.Replace("ProcessStartInfo(\"/bin/sh\")",
                "ProcessStartInfo(\"/bin/sh\") { FileName = \"python3\" }", StringComparison.Ordinal),
            (_, "array-object-initializer") => body.Replace("ProcessStartInfo(\"ls\")",
                "ProcessStartInfo(\"ls\") { FileName = \"/bin/sh\" }", StringComparison.Ordinal),
            (_, "helper-config" or "array-helper-config") => body.Replace("    set startInfo.UseShellExecute false",
                "    Mutate(startInfo)\n    set startInfo.UseShellExecute false", StringComparison.Ordinal),
            (_, "compound-config" or "array-compound-config") => body.Replace("    set startInfo.UseShellExecute false",
                "    set startInfo.FileName \"changed\"\n    set startInfo.UseShellExecute false", StringComparison.Ordinal),
            (_, "array-assigned-config-alias") => body.Replace("    set startInfo.UseShellExecute false",
                "    var alias = new System.Diagnostics.ProcessStartInfo(\"ls\")\n    set alias startInfo\n    set alias.FileName \"/bin/sh\"\n    set startInfo.UseShellExecute false", StringComparison.Ordinal),
            (_, "bypassed-add") => body.Replace("    startInfo.ArgumentList.Add(\"-c\")",
                "    try\n      startInfo.ArgumentList.Add(\"-c\")\n    catch System.Exception:ex\n      System.Console.WriteLine(ex.Message)", StringComparison.Ordinal),
            (_, "extra-list-use") => body.Replace("    System.Diagnostics.Process.Start(startInfo)",
                "    startInfo.ArgumentList.Insert(0, \"-c\")\n    System.Diagnostics.Process.Start(startInfo)", StringComparison.Ordinal),
            (_, "aliased-list") => body.Replace("    System.Diagnostics.Process.Start(startInfo)",
                "    let arguments = startInfo.ArgumentList\n    arguments.Clear()\n    System.Diagnostics.Process.Start(startInfo)", StringComparison.Ordinal),
            (_, "nested-list-use") => body.Replace("    System.Diagnostics.Process.Start(startInfo)",
                "    let ignored = startInfo.ArgumentList.Remove(\"-c\")\n    System.Diagnostics.Process.Start(startInfo)", StringComparison.Ordinal),
            (_, "deep-list-use") => body.Replace("    System.Diagnostics.Process.Start(startInfo)",
                "    let ignored = startInfo.ArgumentList.GetEnumerator().MoveNext()\n    System.Diagnostics.Process.Start(startInfo)", StringComparison.Ordinal),
            (_, "missing-launch") => body.Replace("    System.Diagnostics.Process.Start(startInfo)\n", "", StringComparison.Ordinal),
            (_, "reordered-named-replace") => body.Replace("Replace(\"'\", \"'\\\\''\")",
                "Replace(newValue: \"'\", oldValue: \"'\\\\''\")", StringComparison.Ordinal),
            ("path-traversal", "mutable") => body.Replace("let string:sanitized", "var string:sanitized", StringComparison.Ordinal),
            (_, "non-dominating") => body
                .Replace("(string:user_input)", "(string:user_input, bool:check)", StringComparison.Ordinal)
                .Replace("    if sanitized", "    if check\n      if sanitized", StringComparison.Ordinal)
                .Replace("      return \"\"", "        return \"\"", StringComparison.Ordinal),
            (_, "late-guard") => body
                .Replace("    if sanitized == \".\" || sanitized == \"..\"\n      return \"\"\n", "", StringComparison.Ordinal)
                .Replace("    return content", "    if sanitized == \".\" || sanitized == \"..\"\n      return \"\"\n    return content", StringComparison.Ordinal),
            (_, "mutable-snapshot") => body
                .Replace("    let string:fullPath = basePath + sanitized",
                    "    var string:raw = user_input\n    let string:fullPath = basePath + raw\n    set raw \"\"", StringComparison.Ordinal),
            (_, "aliased-mutable-snapshot") => body.Replace("    let string:fullPath = basePath + sanitized",
                "    var string:raw = user_input\n    let string:saved = basePath + raw\n    let string:fullPath = saved\n    set raw \"\"", StringComparison.Ordinal),
            (_, "bare-basename") => body.Replace("basePath + sanitized", "sanitized", StringComparison.Ordinal),
            (_, "object-basename") => body.Replace("let string:sanitized", "let object:sanitized", StringComparison.Ordinal),
            (_, "later-suffix") => body.Replace("basePath + sanitized", "basePath + sanitized + \"..\"", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };
        Assert.NotEqual(body, changed);
        source = source[..start] + changed + source[end..];
        if (variant is "helper-config" or "array-helper-config")
            source += "\n  func Mutate (System.Diagnostics.ProcessStartInfo:info) → void\n    ! proc\n    set info.FileName \"python3\"\n";
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        var bound = new Binder(diagnostics).Bind(module);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        var target = Assert.Single(bound.Functions.Where(candidate => candidate.Symbol.Name == function));
        if (variant == "deep-list-use")
        {
            var ignored = Assert.Single(target.Body.OfType<BoundBindStatement>()
                .Where(bind => bind.Variable.Name == "ignored"));
            var outerCall = Assert.IsType<BoundCallExpression>(ignored.Initializer);
            Assert.IsType<BoundCallExpression>(outerCall.Receiver);
        }
        if (variant is "compound-config" or "array-compound-config")
        {
            var bodyStatements = target.Body.Select(statement =>
                statement is BoundAssignmentStatement { Target: BoundFieldAccessExpression { FieldName: "FileName" } } assignment
                    ? new BoundCompoundAssignment(assignment.Span, assignment.Target, CompoundAssignmentOperator.Add, assignment.Value)
                    : statement).ToArray();
            var replacement = new BoundFunction(target.Span, target.Symbol, bodyStatements, target.Scope, target.DeclaredEffects);
            bound = new BoundModule(bound.Span, bound.Name,
                bound.Functions.Select(candidate => candidate == target ? replacement : candidate).ToArray(), bound.SymbolsById);
        }
        new TaintAnalysisRunner(diagnostics).Analyze(bound);
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Code == (subject == "command-injection" ? DiagnosticCode.CommandInjection : DiagnosticCode.PathTraversal)
                && diagnostic.Span.Start >= target.Span.Start && diagnostic.Span.Start < target.Span.End);
    }

    [Theory]
    [InlineData(TaintSink.SqlQuery, false)]
    [InlineData(TaintSink.SqlQuery, true)]
    [InlineData(TaintSink.CommandExecution, false)]
    [InlineData(TaintSink.CommandExecution, true)]
    public void ArgumentListPrecision_PreservesConfiguredSink_InDirectAndSummaryFlows(TaintSink sink, bool wrapper)
    {
        var subject = ReadSubject("security/command-injection.calr");
        var start = subject.IndexOf("  func SafeEscapedCommand ", StringComparison.Ordinal);
        var end = subject.IndexOf("\n  func ", start + 1, StringComparison.Ordinal);
        var body = subject[start..end].Replace("SafeEscapedCommand", "Stage", StringComparison.Ordinal);
        if (wrapper)
            body = body.Replace("user_input", "value", StringComparison.Ordinal);
        var source = "module ConfiguredSink ConfiguredSink\n" + body;
        if (wrapper)
            source += "\n  func Run (string:user_input) → int\n    ! proc\n    return Stage(user_input)\n";
        var parsing = new DiagnosticBag();
        var module = new Parser(new Lexer(source, parsing).TokenizeAllForParser(), parsing).Parse();
        var bound = new Binder(parsing).Bind(module);
        Assert.False(parsing.HasErrors, string.Join("\n", parsing));
        var staging = bound.Functions[0];
        var scriptAdd = Assert.Single(BoundNodeHelpers.DescendantsAndSelf(staging).OfType<BoundCallExpression>()
            .Where(call => call.ResolvedMethodName == "Add" && call.Arguments is [BoundVariableExpression]));
        var inferredOnly = new DiagnosticBag();
        new TaintAnalysisRunner(inferredOnly).Analyze(bound);
        Assert.DoesNotContain(inferredOnly, diagnostic => diagnostic.Code == DiagnosticCode.CommandInjection);

        var diagnostics = new DiagnosticBag();
        new TaintAnalysisRunner(diagnostics, new TaintAnalysisOptions
        {
            AdditionalSinks =
            [
                new TaintSinkRule(new TaintCallIdentity(TypeName: scriptAdd.ResolvedTypeName,
                    MethodName: scriptAdd.ResolvedMethodName, ParameterTypes: scriptAdd.ResolvedParameterTypes), sink),
            ],
        }).Analyze(bound);
        var diagnostic = Assert.Single(diagnostics.Where(diagnostic => diagnostic.Code ==
            (sink == TaintSink.SqlQuery ? DiagnosticCode.SqlInjection : DiagnosticCode.CommandInjection)));
        Assert.Equal(scriptAdd.Span, diagnostic.Span);
    }

    [Fact]
    public void PosixQuoting_AcceptsCorrectlyOrderedNamedReplacementArguments()
    {
        var subject = ReadSubject("security/command-injection.calr");
        var start = subject.IndexOf("  func SafeEscapedCommand ", StringComparison.Ordinal);
        var end = subject.IndexOf("\n  func ", start + 1, StringComparison.Ordinal);
        var body = subject[start..end].Replace("Replace(\"'\", \"'\\\\''\")",
            "Replace(oldValue: \"'\", newValue: \"'\\\\''\")", StringComparison.Ordinal);
        Assert.NotEqual(subject[start..end], body);
        var source = "module NamedReplace NamedReplace\n" + body;
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        var bound = new Binder(diagnostics).Bind(module);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        new TaintAnalysisRunner(diagnostics).Analyze(bound);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Code == DiagnosticCode.CommandInjection);
    }

    [Fact]
    public void SafeSanitizedPath_RejectsDotSegments_OrRecordsAConfinedPath()
    {
        var assembly = CompileRecordingSubject("security/path-traversal.calr", "System.IO.File.ReadAllText", """
            public static class RecordingSink
            {
                public static string Last;
                public static int Calls;
                public static string Invoke(string path) { Calls++; Last = path; return "recorded"; }
            }
            """);
        var last = assembly.GetType("RecordingSink", throwOnError: true)!.GetField("Last")!;
        var calls = assembly.GetType("RecordingSink", throwOnError: true)!.GetField("Calls")!;
        var method = Assert.Single(assembly.GetTypes().SelectMany(type => type.GetMethods())
            .Where(candidate => candidate.IsStatic && candidate.Name == "SafeSanitizedPath"));
        const string prefix = "/safe/directory/";
        string[] inputs = ["..", ".", "../../etc/passwd", "a/../b", "/etc/passwd",
            "ordinary.txt", "", "a\\..\\b", "C:\\Windows\\win.ini"];
        foreach (var input in inputs)
        {
            last.SetValue(null, null);
            calls.SetValue(null, 0);
            var result = method.Invoke(null, [input]);
            if (input is "." or "..")
            {
                Assert.Equal("", result);
                Assert.Null(last.GetValue(null));
                Assert.Equal(0, calls.GetValue(null));
                continue;
            }
            Assert.Equal("recorded", result);
            Assert.Equal(1, calls.GetValue(null));
            var path = Assert.IsType<string>(last.GetValue(null));
            Assert.Equal(prefix + Path.GetFileName(input), path);
            var parent = Path.GetFullPath(prefix);
            Assert.StartsWith(parent, Path.GetFullPath(path));
        }
    }

    [Fact]
    public void SqlEscaping_RequiresExplicitSymbolContract_NotNameBasedTrust()
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(ReadSubject("security/sql-injection.calr"), diagnostics)
            .TokenizeAllForParser(), diagnostics).Parse();
        var bound = new Binder(diagnostics).Bind(module);
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));

        new TaintAnalysisRunner(diagnostics).Analyze(bound);
        Assert.Equal(4, diagnostics.Where(d => d.Code == DiagnosticCode.SqlInjection)
            .Select(d => d.Span.Start).Distinct().Count());
        var escapedControl = Assert.Single(bound.Functions.Where(f => f.Symbol.Name == "SafeEscapedInput"));
        Assert.Contains(diagnostics, d => d.Code == DiagnosticCode.SqlInjection
            && d.Span.Start >= escapedControl.Span.Start && d.Span.Start < escapedControl.Span.End);
    }

    private static readonly Lazy<Assembly> SqlAssembly = new(() =>
    {
        var result = Program.Compile(ReadSubject("security/sql-injection.calr"), "sql-injection.calr",
            new CompilationOptions { EnforceEffects = false });
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        var syntax = CSharpSyntaxTree.ParseText(GeneratedCSharpCompiler.GlobalUsingsPreamble + result.GeneratedCode);
        var recorder = CSharpSyntaxTree.ParseText("""
            public sealed class RecordingDatabase : SqlInjectionBenchmark.db
            {
                public string Operation { get; private set; }
                public string Query { get; private set; }
                public string Value { get; private set; }
                public void execute(string query) { Operation = "execute"; Query = query; }
                public void execute_param(string query, string value)
                {
                    Operation = "execute_param"; Query = query; Value = value;
                }
                public void query(string query) { Operation = "query"; Query = query; }
            }
            """);
        var compilation = CSharpCompilation.Create($"SqlBenchmark_{Guid.NewGuid():N}",
            [syntax, recorder], GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        return Assembly.Load(stream.ToArray());
    });

    [Theory]
    [InlineData("", "")]
    [InlineData("ordinary", "ordinary")]
    [InlineData("'", "''")]
    [InlineData("O'Brien", "O''Brien")]
    [InlineData("'' OR 1=1 --", "'''' OR 1=1 --")]
    public void SqlEscaping_DoublesEveryLiteralQuote(string input, string expected)
    {
        var helper = SqlAssembly.Value.GetType("SqlInjectionBenchmark.SqlEscaping", throwOnError: true)!;
        Assert.Equal(expected, helper.GetMethod("Escape")!.Invoke(null, [input]));
    }

    [Theory]
    [InlineData("VulnerableQuery", "execute", "SELECT * FROM users WHERE name = 'O'Brien'")]
    [InlineData("SafeParameterizedQuery", "execute_param", "SELECT * FROM users WHERE name = ?")]
    [InlineData("VulnerableMultipleConcatenation", "execute", "INSERT INTO users (name, email) VALUES ('O'Brien', 'x@y')")]
    [InlineData("SafeEscapedInput", "execute", "SELECT * FROM users WHERE name = 'O''Brien'")]
    [InlineData("VulnerableIndirectTaint", "query", "SELECT * FROM users WHERE name LIKE '%O'Brien%'")]
    [InlineData("SafeConstantQuery", "execute", "SELECT COUNT(*) FROM users")]
    public void SqlSubjects_SendRealQueriesToInjectedContract(string function, string operation, string query)
    {
        var assembly = SqlAssembly.Value;
        var recorderType = assembly.GetType("RecordingDatabase", throwOnError: true)!;
        var recorder = Activator.CreateInstance(recorderType)!;
        var method = Assert.Single(assembly.GetTypes().SelectMany(t => t.GetMethods())
            .Where(m => m.IsStatic && m.Name == function));
        object[] arguments = function switch
        {
            "VulnerableMultipleConcatenation" => ["O'Brien", "x@y", recorder],
            "SafeConstantQuery" => [recorder],
            _ => ["O'Brien", recorder],
        };
        Assert.Equal(query, method.Invoke(null, arguments));
        Assert.Equal(operation, recorderType.GetProperty("Operation")!.GetValue(recorder));
        Assert.Equal(query, recorderType.GetProperty("Query")!.GetValue(recorder));
        Assert.Equal(function == "SafeParameterizedQuery" ? "O'Brien" : null,
            recorderType.GetProperty("Value")!.GetValue(recorder));
    }

    [Theory]
    [InlineData("string?:value", "return value.GetHashCode()", "Warning")]
    [InlineData("string?:value", "if (value != null)\n      return value.GetHashCode()\n    return 0", null)]
    [InlineData("string?:value", "if (null == value)\n      return 0\n    return value.GetHashCode()", null)]
    [InlineData("", "let string?:value = null\n    return value.GetHashCode()", "Error")]
    [InlineData("", "let string?:value = \"present\"\n    return value.GetHashCode()", null)]
    [InlineData("", "var string?:value = \"present\"\n    set value null\n    return value.GetHashCode()", "Error")]
    public void NullableReferences_PreserveCertaintyAndSafeControls(string parameters, string body, string? severity)
    {
        var diagnostics = AnalyzeSource($"module NullControl NullControl block\n  func Run ({parameters}) → int\n    !\n    {body}");
        var findings = diagnostics.Where(d => d.Code == DiagnosticCode.NullDereference).ToArray();
        if (severity == null)
            Assert.Empty(findings);
        else
            Assert.Equal(severity, Assert.Single(findings).Severity.ToString());
    }

    [Theory]
    [InlineData("return (x << n)", true)]
    [InlineData("return (0 << n)", false)]
    [InlineData("return (1 << n)", true)]
    [InlineData("return (-1 << n)", false)]
    [InlineData("return (1 << 32)", false)]
    [InlineData("return (1 << -1)", true)]
    [InlineData("if ((x >= -1000) && (x <= 1000))\n      if ((n >= 0) && (n <= 2))\n        return (x << n)\n    return 0", false)]
    [InlineData("if ((x >= -1000) && (x <= 1000))\n      if ((n >= -32) && (n <= -30))\n        return (x << n)\n    return 0", false)]
    public void VariableShifts_RespectMaskedCountsAndBoundedControls(string body, bool overflow)
    {
        var diagnostics = AnalyzeSource($"module ShiftControl ShiftControl block\n  func Run (int:x, int:n) → int\n    !\n    {body}");
        Assert.Equal(overflow, diagnostics.Any(d => d.Code == DiagnosticCode.IntegerOverflow));
    }

    [Theory]
    [InlineData("1", "n", true)]
    [InlineData("0", "n", false)]
    [InlineData("1", "64", false)]
    [InlineData("1", "-1", true)]
    public void LongShifts_UseSixBitCountMask(string value, string count, bool overflow)
    {
        var source = $$"""
            module LongShiftControl LongShiftControl block
              func Run (int:n) → long
                !
                let long:value = {{value}}
                return (value << {{count}})
            """;
        Assert.Equal(overflow, AnalyzeSource(source).Any(d => d.Code == DiagnosticCode.IntegerOverflow));
    }

    [Theory]
    [InlineData("user_input", "\"replacement\"", true)]
    [InlineData("\"constant\"", "user_input", true)]
    [InlineData("\"constant\"", "\"replacement\"", false)]
    public void Taint_StringTransformPreservesReceiverAndArgumentFlows(string receiver, string replacement, bool tainted)
    {
        var source = $$"""
            module ReceiverTaint ReceiverTaint block
              func Run (string:user_input) → void
                ! fs:w
                let string:value = {{receiver}}
                let string:path = value.Replace("x", {{replacement}})
                System.IO.File.Delete(path)
            """;
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        new VerificationAnalysisPass(diagnostics, new VerificationAnalysisOptions
        {
            EnableDataflow = false,
            EnableBugPatterns = false,
        }).Analyze(module);
        Assert.Equal(tainted, diagnostics.Any(d => d.Code == DiagnosticCode.PathTraversal));
    }

    private static DiagnosticBag AnalyzeSource(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors, string.Join("\n", diagnostics));
        new VerificationAnalysisPass(diagnostics, new VerificationAnalysisOptions
        {
            EnableDataflow = false,
            EnableTaintAnalysis = false,
        }).Analyze(module);
        return diagnostics;
    }
}
