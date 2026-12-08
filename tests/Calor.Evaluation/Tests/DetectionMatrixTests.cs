using System.Text.Json.Nodes;
using Calor.Compiler;
using Calor.Compiler.Analysis;
using Calor.Compiler.Tests;
using Calor.Evaluation.DetectionMatrix;
using Xunit;

namespace Calor.Evaluation.Tests;

/// <summary>
/// Steps 1 and 2 of docs/plans/detection-matrix-design.md: the case index, the static half of the
/// two Calor conditions, and the witness run that tests each case's declared role on Calor and on
/// its C# twin. No C# condition exists yet, so nothing here compares what the two toolchains report.
/// </summary>
public class DetectionMatrixTests
{
    private static readonly string Root = ActiveSyntaxInputs.RepositoryRoot;
    private static readonly IReadOnlyDictionary<string, DetectionClass> Classes = DetectionCases.LoadClasses(Root);
    private static readonly IReadOnlyList<DetectionCase> Cases = DetectionCases.LoadCases(Root, Classes);
    // One witness run for the class: it starts real processes and waits for them.
    private static readonly Lazy<Task<IReadOnlyList<WitnessResult>>> Witnesses = new(() => WitnessRunner.RunAll(Root, Classes, Cases));

    /// <summary>Two oracles start <c>/bin/sh</c> and use rooted POSIX paths, as the subjects themselves do.</summary>
    private static bool RunsHere(DetectionCase detectionCase) =>
        !OperatingSystem.IsWindows() || !WitnessRunner.NeedsPosix(Classes[detectionCase.Class].Oracle);

    [Fact]
    public void SubjectCases_IndexEveryFunctionOfTheSevenSubjects()
    {
        Assert.Equal(50, Cases.Count);
        Assert.Equal(24, Cases.Count(c => c.Role == DetectionCase.Defect));
        Assert.Equal(26, Cases.Count(c => c.Role == DetectionCase.Control));
        Assert.All(Cases, c => Assert.Equal("subject", c.Origin));
        Assert.All(Cases, c => Assert.NotEmpty(c.Witness));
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

    [Fact]
    public async Task Witnesses_MatchThePinnedObservations()
    {
        var results = await Witnesses.Value;
        var expected = JsonNode.Parse(File.ReadAllText(
            Path.Combine(Root, DetectionCases.RelativeRoot, DetectionMatrixCommand.WitnessExpectationsFile)))!["cases"]!.AsObject();
        var actual = JsonNode.Parse(DetectionMatrixCommand.WitnessExpectations(Cases, results))!["cases"]!.AsObject();

        Assert.Equal(Cases.Select(c => c.Id).Order(StringComparer.Ordinal), expected.Select(entry => entry.Key).Order(StringComparer.Ordinal));
        var changed = Cases.Where(RunsHere).Select(c => c.Id)
            .Where(id => expected[id]!.ToJsonString() != actual[id]!.ToJsonString()).ToArray();
        Assert.True(changed.Length == 0,
            $"The witness run changed for: {string.Join(", ", changed)}. Review the difference, then regenerate with\n" +
            "  dotnet run --project tests/Calor.Evaluation -- detection-matrix --write-expectations\n" +
            DetectionMatrixCommand.WitnessSummary(Cases, results));
    }

    /// <summary>
    /// States the result of step 2 in code. Five cases are not admitted, and the two languages
    /// observe the same thing on every input except where Calor's checked arithmetic throws.
    /// </summary>
    [Fact]
    public async Task Witnesses_AdmitEveryCaseExceptTheFiveNamed()
    {
        var results = (await Witnesses.Value).Where(result => RunsHere(Cases.Single(c => c.Id == result.CaseId))).ToArray();
        var here = Cases.Where(RunsHere).ToArray();

        Assert.Equal(
            new[]
            {
                // Effect enforcement rejects a .NET call with no effect contract, so Calor builds nothing to run.
                "command-injection/SafeArrayExec: calor: not run (failed: Calor0410)",
                // Declared a control, and exploitable in both languages: the quoting is undone before the shell sees it.
                "command-injection/SafeEscapedCommand: calor: violation, declared control; csharp: violation, declared control",
                // At n = int.MaxValue the C# counter wraps and reaches zero; Calor's loop stops when its counter would overflow.
                "division-by-zero/SafeDivisionInLoopFromOne: csharp: violation, declared control",
                "null-dereference/SafeOrDefault: calor: not run (failed: Calor0410)",
                "null-dereference/VulnerableFunctionReturn: calor: not run (failed: Calor0410)",
            }.Where(line => here.Any(c => line.StartsWith(c.Id + ":", StringComparison.Ordinal))),
            WitnessRunner.Admissions(here, results).Where(a => !a.Admitted).Select(a => $"{a.CaseId}: {a.Reason}"));

        // Twin fidelity, observed: the same inputs give the same result or exception type in both languages.
        var differing = results.GroupBy(result => result.CaseId)
            .Where(group => group.All(result => result.Verdict != WitnessRunner.NotRun))
            .Where(group => !group.First().Observed.SequenceEqual(group.Last().Observed))
            .Select(group => group.Key).Order(StringComparer.Ordinal);
        Assert.Equal(
            new[]
            {
                // The loop counter at int.MaxValue, as above. Calor returns; the twin divides by zero.
                "division-by-zero/SafeDivisionInLoopFromOne",
                // Calor compiles + and * on int to checked arithmetic; plain C# wraps. Shifts wrap in both.
                "integer-overflow/VulnerableAccumulator",
                "integer-overflow/VulnerableAddition",
                "integer-overflow/VulnerableMultiplication",
            },
            differing);
    }

    /// <summary>
    /// The three cases Calor does not build by default are declared correctly: with effect
    /// enforcement off, their witnesses observe exactly what the C# twins observe.
    /// </summary>
    [Fact]
    public async Task EffectEnforcementOff_TheUnbuiltCalorCasesBehaveAsDeclared()
    {
        var expected = new Dictionary<string, string>
        {
            ["command-injection/SafeArrayExec"] = WitnessRunner.Holds,
            ["null-dereference/SafeOrDefault"] = WitnessRunner.Holds,
            ["null-dereference/VulnerableFunctionReturn"] = WitnessRunner.Violation,
        };
        var twins = (await Witnesses.Value).Where(result => result.Language == WitnessRunner.CSharpLanguage).ToDictionary(result => result.CaseId);

        foreach (var detectionCase in Cases.Where(c => expected.ContainsKey(c.Id)).Where(RunsHere))
        {
            var calor = await WitnessRunner.Run(Root, Classes[detectionCase.Class], detectionCase, WitnessRunner.CalorLanguage,
                new CompilationOptions { EnforceEffects = false });
            Assert.Equal(WitnessRunner.BuildOk, calor.Build);
            Assert.Equal(expected[detectionCase.Id], calor.Verdict);
            Assert.Equal(twins[detectionCase.Id].Observed, calor.Observed);
        }
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE n = 'a'", "SELECT * FROM t WHERE n = ?")]
    [InlineData("SELECT * FROM t WHERE n = 'O''Brien'", "SELECT * FROM t WHERE n = ?")]
    [InlineData("SELECT * FROM t WHERE n = '' OR '1'='1'", "SELECT * FROM t WHERE n = ? OR ?=?")]
    [InlineData("SELECT * FROM t WHERE n = 'x'; DROP TABLE t; --'", "SELECT * FROM t WHERE n = ?; DROP TABLE t; --?<unterminated>")]
    public void SqlShape_ReplacesEachStandardLiteral(string sql, string shape) =>
        Assert.Equal(shape, WitnessRunner.SqlShape(sql));
}
