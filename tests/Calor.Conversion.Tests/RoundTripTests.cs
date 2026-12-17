using Xunit;
using Xunit.Abstractions;

namespace Calor.Conversion.Tests;

/// <summary>
/// Round-trip tests: C# → Calor → C# emit → Roslyn compile.
/// Verifies that the full conversion pipeline produces valid C#.
/// Only runs on snippets marked as RoundTripSupported.
/// </summary>
public class RoundTripTests
{
    private readonly ITestOutputHelper _output;

    public RoundTripTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public static IEnumerable<object[]> RoundTripSnippetData()
    {
        foreach (var snippet in ConversionCatalog.RoundTripSnippets)
            yield return new object[] { snippet.Id, snippet.Description, snippet.CSharpSource };
    }

    [Theory]
    [MemberData(nameof(RoundTripSnippetData))]
    public void RoundTrip_ConversionSucceeds(string id, string description, string csharpSource)
    {
        var result = TestHelpers.FullRoundTrip(csharpSource, $"Test_{id.Replace("-", "_")}");

        _output.WriteLine($"[{id}] {description}");
        _output.WriteLine($"  Conversion: {(result.ConversionSuccess ? "OK" : "FAILED")}");

        if (!result.ConversionSuccess)
        {
            foreach (var issue in result.ConversionIssues)
                _output.WriteLine($"    Issue: {issue}");
        }

        Assert.True(result.ConversionSuccess,
            $"[{id}] C# → Calor conversion failed: " +
            string.Join("; ", result.ConversionIssues));
    }

    [Theory]
    [MemberData(nameof(RoundTripSnippetData))]
    public void RoundTrip_CalorParseSucceeds(string id, string description, string csharpSource)
    {
        var result = TestHelpers.FullRoundTrip(csharpSource, $"Test_{id.Replace("-", "_")}");

        _output.WriteLine($"[{id}] {description}");
        _output.WriteLine($"  Calor parse: {(result.CalorParseSuccess ? "OK" : "FAILED")}");
        if (result.CalorSource != null)
            _output.WriteLine($"  Calor source length: {result.CalorSource.Length}");

        Assert.True(result.ConversionSuccess, $"[{id}] Conversion step failed.");
        Assert.True(result.CalorParseSuccess,
            $"[{id}] Calor → AST parse failed. Calor source:\n{result.CalorSource}");
    }

    [Theory]
    [MemberData(nameof(RoundTripSnippetData))]
    public void RoundTrip_EmittedCSharpIsNotEmpty(string id, string description, string csharpSource)
    {
        _ = description; // used for display in test explorer
        var result = TestHelpers.FullRoundTrip(csharpSource, $"Test_{id.Replace("-", "_")}");

        Assert.True(result.ConversionSuccess, $"[{id}] Conversion step failed.");
        Assert.True(result.CalorParseSuccess, $"[{id}] Calor parse step failed.");
        Assert.NotNull(result.EmittedCSharp);
        Assert.NotEmpty(result.EmittedCSharp!);

        _output.WriteLine($"[{id}] Emitted C# ({result.EmittedCSharp!.Length} chars):");
        _output.WriteLine(result.EmittedCSharp);
    }

    [Theory]
    [MemberData(nameof(RoundTripSnippetData))]
    public void RoundTrip_RoslynCompileSucceeds(string id, string description, string csharpSource)
    {
        var result = TestHelpers.FullRoundTrip(csharpSource, $"Test_{id.Replace("-", "_")}");

        _output.WriteLine($"[{id}] {description}");

        Assert.True(result.ConversionSuccess, $"[{id}] Conversion step failed.");
        Assert.True(result.CalorParseSuccess, $"[{id}] Calor parse step failed.");

        _output.WriteLine($"  Roslyn compile: {(result.RoslynSuccess ? "OK" : "FAILED")}");

        if (!result.RoslynSuccess)
        {
            _output.WriteLine($"  Emitted C#:\n{result.EmittedCSharp}");
            _output.WriteLine($"  Roslyn errors:");
            foreach (var err in result.RoslynErrors)
                _output.WriteLine($"    - {err}");
        }

        // #771: this test's name promises a compile — it must ASSERT one. The
        // shared GeneratedCSharpCompiler resolves the full trusted-platform
        // reference set plus Calor.Runtime, so a failure here is a real
        // conversion/emitter defect, not missing-reference noise.
        Assert.True(result.CSharpSyntaxSuccess,
            $"[{id}] Emitted C# has syntax errors: {string.Join("; ", result.RoslynErrors)}");
        Assert.True(result.RoslynSuccess,
            $"[{id}] Emitted C# does not compile: {string.Join("; ", result.RoslynErrors)}");
        Assert.Empty(result.SemanticLosses);
    }

    [Fact]
    public void RoundTrip_AllRoundTripSnippets_Summary()
    {
        var results = new List<(string Id, string Desc, bool ConvOk, bool ParseOk, bool RoslynOk, bool Lossless)>();

        foreach (var snippet in ConversionCatalog.RoundTripSnippets)
        {
            var result = TestHelpers.FullRoundTrip(snippet.CSharpSource, $"Test_{snippet.Id.Replace("-", "_")}");
            results.Add((snippet.Id, snippet.Description,
                result.ConversionSuccess, result.CalorParseSuccess, result.RoslynSuccess,
                result.SemanticLosses.Count == 0));
        }

        _output.WriteLine("=== Round-Trip Summary ===");
        _output.WriteLine($"Total: {results.Count}");
        _output.WriteLine($"Conversion OK: {results.Count(r => r.ConvOk)}/{results.Count}");
        _output.WriteLine($"Calor Parse OK: {results.Count(r => r.ParseOk)}/{results.Count}");
        _output.WriteLine($"Roslyn Compile OK: {results.Count(r => r.RoslynOk)}/{results.Count}");
        _output.WriteLine($"Full Round-Trip OK: {results.Count(r => r.ConvOk && r.ParseOk && r.RoslynOk && r.Lossless)}/{results.Count}");
        _output.WriteLine("");

        foreach (var (id, desc, convOk, parseOk, roslynOk, lossless) in results)
        {
            var status = convOk && parseOk && roslynOk && lossless ? "PASS" :
                         convOk && parseOk ? "PARTIAL" : "FAIL";
            _output.WriteLine($"  [{status}] {id}: {desc}");
        }

        // All round-trip snippets must convert, parse, AND compile (#771 — the
        // Roslyn column was previously computed but never asserted).
        Assert.All(results, r => Assert.True(r.ConvOk,
            $"[{r.Id}] {r.Desc}: conversion failed"));
        Assert.All(results, r => Assert.True(r.ParseOk,
            $"[{r.Id}] {r.Desc}: Calor parse failed"));
        Assert.All(results, r => Assert.True(r.RoslynOk,
            $"[{r.Id}] {r.Desc}: emitted C# does not compile"));
        Assert.All(results, r => Assert.True(r.Lossless,
            $"[{r.Id}] {r.Desc}: semantic loss was recorded"));
    }

    [Fact]
    public void FullRoundTrip_PreservesCheckedExpressionSemantics()
    {
        const string source = """
            public static class Overflow
            {
                public static int Add(int value) => checked(value + 1);
            }
            """;

        var result = TestHelpers.FullRoundTrip(source, "Overflow");

        Assert.True(result.RoslynSuccess);
        Assert.Empty(result.SemanticLosses);
        Assert.True(result.FullSuccess);
    }

    [Fact]
    public void RoslynGate_RejectsSyntaxValidTypeInvalidOutput()
    {
        var validation = TestHelpers.RoslynCompile(
            "public static class Invalid { public static int Read() => \"wrong\"; }");

        Assert.True(validation.SyntaxSuccess);
        Assert.False(validation.CompilationSuccess);
        Assert.Contains(
            validation.FormattedCompilationErrors,
            error => error.Contains("CS0029", StringComparison.Ordinal));
    }

    [Fact]
    public void RoslynGate_ClassifiesMissingProjectReferenceAsCompilationFailure()
    {
        var validation = TestHelpers.RoslynCompile(
            "public sealed class Consumer { public External.Library.Api Read() => new(); }");

        Assert.True(validation.SyntaxSuccess);
        Assert.False(validation.CompilationSuccess);
        Assert.Contains(
            validation.FormattedCompilationErrors,
            error => error.Contains("CS0246", StringComparison.Ordinal));
    }

    private const string ExplicitInterfaceMembers = """
        using System;

        public interface IHas
        {
            int X { get; }
            int this[int i] { get; }
            event EventHandler E;
        }

        public class Holder : IHas
        {
            public int Subscriptions;
            public int X => 1;
            int IHas.X => 5;
            int IHas.this[int i] => i * 2;
            event EventHandler IHas.E { add { Subscriptions = Subscriptions + 1; } remove { } }
        }

        public static class Probe
        {
            public static string Run()
            {
                var holder = new Holder();
                IHas has = holder;
                has.E += (sender, args) => { };
                return holder.X + "," + has.X + "," + has[3] + "," + holder.Subscriptions;
            }
        }
        """;

    /// <summary>
    /// #1647: an explicit interface property, indexer or event has no Calor form. The
    /// converter used to drop its qualifier, which collides with a same-named member (the
    /// whole file then fell back to C#) or silently makes the member public. Each is now
    /// preserved as member C# interop, like an explicit interface method.
    /// </summary>
    [Fact]
    public void ExplicitInterfaceMembers_ArePreservedPerMember()
    {
        Assert.Equal("1,5,6,1", EmptyClauseRoundTripTests.Run(ExplicitInterfaceMembers, "original_explicit"));

        var conversion = TestHelpers.ConvertCSharp(ExplicitInterfaceMembers, "Explicit");
        Assert.True(conversion.Success, string.Join("; ", conversion.Issues.Select(issue => issue.Message)));
        Assert.Equal(3, conversion.Losses.Count(loss => loss.Feature == "explicit-interface"));
        Assert.DoesNotContain(conversion.Losses, loss => loss.Feature == "whole-file-preservation");
        Assert.Contains("add has.E (sender, args) =>\n        return", conversion.CalorSource!.ReplaceLineEndings("\n"));

        var result = TestHelpers.FullRoundTrip(ExplicitInterfaceMembers, "Explicit");
        Assert.True(result.RoslynSuccess, string.Join("\n", result.RoslynErrors) + "\n" + result.CalorSource);
        Assert.Equal("1,5,6,1", EmptyClauseRoundTripTests.Run(result.EmittedCSharp!, "roundtrip_explicit"));
    }

    private const string ElseOnlyIf = """
        public static class Probe
        {
            private static string Classify(int x)
            {
                if (x > 10)
                {
                    return "big";
                }
                else
                {
                    if (x > 5)
                    {
                        return "mid";
                    }
                }
                return "small";
            }

            public static string Run()
            {
                return Classify(20) + "," + Classify(7) + "," + Classify(1);
            }
        }
        """;

    private const string ElseOnlyIfElse = """
        public static class Probe
        {
            private static string Classify(int x)
            {
                var result = "";
                if (x > 10)
                {
                    result = "big";
                }
                else
                {
                    if (x > 5)
                    {
                        result = "mid";
                    }
                    else
                    {
                        result = "sm";
                        result = result + "all";
                    }
                }
                return result;
            }

            public static string Run()
            {
                return Classify(20) + "," + Classify(7) + "," + Classify(1);
            }
        }
        """;

    private const string ElseOnlyPatternIf = """
        public static class Probe
        {
            private static string Describe(object o)
            {
                if (o is int i)
                {
                    return "int" + i;
                }
                else
                {
                    if (o is string s)
                    {
                        return "str" + s;
                    }
                    else
                    {
                        return "other";
                    }
                }
            }

            public static string Run()
            {
                return Describe(4) + "," + Describe("x") + "," + Describe(2.5);
            }
        }
        """;

    /// <summary>
    /// #1743: an else body that is only an if is written as an else-if clause, because the
    /// parser rejects the nested form (Calor0100). The round-tripped program must still reach
    /// every branch the C# reaches.
    /// </summary>
    [Theory]
    [InlineData("else-only-if", ElseOnlyIf, "big,mid,small")]
    [InlineData("else-only-if-else", ElseOnlyIfElse, "big,mid,small")]
    [InlineData("else-only-pattern-if", ElseOnlyPatternIf, "int4,strx,other")]
    public void ElseBodyOnlyIf_EmitsElseIfClause(string name, string csharp, string expected)
    {
        Assert.Equal(expected, EmptyClauseRoundTripTests.Run(csharp, $"original_{name}"));

        var result = TestHelpers.FullRoundTrip(csharp, "ElseOnlyIf");
        _output.WriteLine(result.CalorSource ?? "");
        Assert.True(result.ConversionSuccess, string.Join("; ", result.ConversionIssues));
        Assert.True(result.CalorParseSuccess,
            string.Join("\n", result.CalorDiagnostics) + "\n" + result.CalorSource);
        Assert.DoesNotContain(result.CalorDiagnostics, d => d.Contains("Calor0100", StringComparison.Ordinal));
        Assert.Contains("else if ", result.CalorSource!, StringComparison.Ordinal);
        Assert.True(result.RoslynSuccess, string.Join("\n", result.RoslynErrors));

        Assert.Equal(expected, EmptyClauseRoundTripTests.Run(result.EmittedCSharp!, $"roundtrip_{name}"));
    }
}
