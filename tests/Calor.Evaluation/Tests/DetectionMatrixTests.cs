using Calor.Compiler;
using Calor.Compiler.Analysis;
using Calor.Compiler.Tests;
using Calor.Evaluation.DetectionMatrix;
using Xunit;

namespace Calor.Evaluation.Tests;

/// <summary>
/// Step 1 of docs/plans/detection-matrix-design.md: the case index and the static half of the two
/// Calor conditions. No C# condition and no witness run exists yet, so nothing here compares
/// languages or establishes that a case's declared role is true.
/// </summary>
public class DetectionMatrixTests
{
    private static readonly string Root = ActiveSyntaxInputs.RepositoryRoot;
    private static readonly IReadOnlyDictionary<string, DetectionClass> Classes = DetectionCases.LoadClasses(Root);
    private static readonly IReadOnlyList<DetectionCase> Cases = DetectionCases.LoadCases(Root, Classes);

    [Fact]
    public void SubjectCases_IndexEveryFunctionOfTheSevenSubjects()
    {
        Assert.Equal(50, Cases.Count);
        Assert.Equal(24, Cases.Count(c => c.Role == DetectionCase.Defect));
        Assert.Equal(26, Cases.Count(c => c.Role == DetectionCase.Control));
        Assert.All(Cases, c => Assert.Equal("subject", c.Origin));
        Assert.All(Cases, c => Assert.False(c.HasWitness));
        Assert.Equal(Classes.Keys.Order(), Cases.Select(c => c.Class).Distinct().Order());
        Assert.Equal(Cases.Count, Cases.Select(c => (c.CalorPath, c.CalorFunction)).Distinct().Count());
        // A control is mandatory for every class, and never fewer controls than defects (design, section 8 rule 5).
        Assert.All(Cases.GroupBy(c => c.Class), g =>
            Assert.True(g.Count(c => c.Role == DetectionCase.Control) >= g.Count(c => c.Role == DetectionCase.Defect), g.Key));
    }

    [Fact]
    public void Isolation_KeepsOneFunctionAndEverySupportingDeclaration()
    {
        var path = "tests/TestData/ActiveSyntax/benchmarks/security/sql-injection.calr";
        var source = File.ReadAllText(Path.Combine(Root, path));
        var isolated = CalorDetectionRunner.Isolate(source, path, "SafeEscapedInput");

        Assert.Contains("interface db", isolated.Source);
        Assert.Contains("class SqlEscaping public", isolated.Source);
        Assert.Contains("func SafeEscapedInput public", isolated.Source);
        Assert.DoesNotContain("func VulnerableQuery", isolated.Source);
        Assert.DoesNotContain("func SafeConstantQuery", isolated.Source);
        Assert.StartsWith("func SafeEscapedInput", isolated.Source[isolated.CaseStart..]);
        // A diagnostic offset in the isolated text maps back to the line of the original file.
        var originalLine = 1 + source[..source.IndexOf("func SafeEscapedInput", StringComparison.Ordinal)].Count(c => c == '\n');
        Assert.Equal(originalLine, isolated.OriginalLine(source, isolated.CaseStart));
    }

    [Fact]
    public void CalorConditions_MatchThePinnedOutcomes()
    {
        var expected = File.ReadAllText(Path.Combine(Root, DetectionCases.RelativeRoot, DetectionMatrixCommand.ExpectationsFile));
        var actual = DetectionMatrixCommand.Expectations(CalorDetectionRunner.RunAll(Root, Classes, Cases));
        Assert.True(expected.ReplaceLineEndings("\n") == actual.ReplaceLineEndings("\n"),
            "The detection matrix changed. Review the difference, then regenerate with\n" +
            "  dotnet run --project tests/Calor.Evaluation -- detection-matrix --write-expectations\n" +
            DetectionMatrixCommand.Summary(CalorDetectionRunner.RunAll(Root, Classes, Cases)));
    }

    /// <summary>
    /// Checks the runner's site and class attribution against an independent statement of the same
    /// facts. <c>BenchmarkSubjectRegressionTests</c> turns effect enforcement and dataflow off and
    /// asserts 24 seeded findings and five named safe-case gaps; its second test asserts that
    /// default taint analysis also flags the escaped SQL control. Under that configuration the
    /// runner must report exactly those.
    /// </summary>
    [Fact]
    public void AnalysisOnlyConfiguration_ReproducesTheSubjectRegressionTest()
    {
        static CompilationOptions AnalysisOnly(DetectionCase detectionCase)
        {
            var security = detectionCase.CalorPath.Contains("/security/", StringComparison.Ordinal);
            return new CompilationOptions
            {
                EnforceEffects = false,
                EnableVerificationAnalyses = true,
                VerificationAnalysisOptions = new VerificationAnalysisOptions
                {
                    EnableDataflow = false,
                    EnableBugPatterns = !security,
                    EnableTaintAnalysis = security,
                },
            };
        }

        var rows = Cases.Select(c => CalorDetectionRunner.Run(Root, Classes[c.Class], c, "analysis-only", AnalysisOnly(c))).ToArray();

        Assert.DoesNotContain(rows, row => row.Outcome == CalorDetectionRunner.Invalid);
        Assert.All(rows.Where(row => row.Role == DetectionCase.Defect),
            row => Assert.True(CalorDetectionRunner.IsSignal(row.Outcome), row.CaseId));
        Assert.Equal(
            new[]
            {
                "command-injection/SafeEscapedCommand",
                "index-out-of-bounds/SafeWithPrecondition",
                "integer-overflow/SafeBoundedShift",
                "integer-overflow/SafeSmallValues",
                "path-traversal/SafeSanitizedPath",
                // Not one of the five gaps: the regression test registers this sanitizer by symbol,
                // which no calor option can do, and asserts separately that it is flagged without it.
                "sql-injection/SafeEscapedInput",
            },
            rows.Where(row => row.Role == DetectionCase.Control && CalorDetectionRunner.IsSignal(row.Outcome))
                .Select(row => row.CaseId).Order(StringComparer.Ordinal));
    }
}
