using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Calor.Evaluation.Scorecard;

/// <summary>
/// Scorecard tests run the full C# → Calor → C# round-trip pipeline on the
/// CSharpImport corpus and assert that conversion rates stay above committed baselines.
///
/// To update the baseline after improving the converter/compiler:
///   dotnet run --project tests/Calor.Evaluation -- scorecard --format json -o tests/Calor.Evaluation/Scorecard/baseline
/// Then commit the updated baseline.json.
/// </summary>
public class ConversionScorecardTests
{
    // Re-calibrated for #775: interop-preserved records round-trip faithfully
    // but are partial conversions, so they no longer inflate the native score.
    // Baselines are exact (no slack): the corpus and converter are
    // deterministic, and per-fixture zero-regression is enforced against
    // baseline.json by NoRegressionsVsCommittedBaseline.
    // #1132 (0.25 F5): 93 -> 94 fully converted and 97 -> 98 round-trip, both improvements
    // (array expressions convert and round-trip natively).
    // 0.25 F3 (#847): 94 -> 95 fully converted, 074_LocalFunctions converts natively in place.
    // 0.28 (#1679): 94 -> 95. 092_Events.cs snapshots the delegate before hoisting an
    // initializer proved to run no user code. Round-trip stays 98.
    // 0.30: full indexer parameters and generic sized arrays survive reparse.
    // Built-in unary plus retains numeric promotion through a native cast.
    // Generic ref T uses native parameter/argument modifiers without copying storage.
    // Native record classes close unchanged original cases 044 and 100.
    private const int BASELINE_FULLY_CONVERTED = 107;
    private const int BASELINE_ROUNDTRIP = 107;

    private static readonly Lazy<ConversionScorecard> _scorecard = new(() =>
    {
        var testDataDir = FindTestDataDir();
        var runner = new ConversionScorecardRunner();
        return runner.Run(testDataDir);
    });

    private static ConversionScorecard Scorecard => _scorecard.Value;

    private readonly ITestOutputHelper _output;

    public ConversionScorecardTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void NoSnippetsCrash()
    {
        _output.WriteLine($"Crashed: {Scorecard.Crashed}/{Scorecard.Total}");
        if (Scorecard.Crashed > 0)
        {
            foreach (var r in Scorecard.Results.Where(r => r.Status == SnippetStatus.Crashed))
                _output.WriteLine($"  CRASH: {r.Id} {r.FileName} — {r.ConversionIssues.FirstOrDefault() ?? r.CompilationDiagnostics.FirstOrDefault()}");
        }
        Assert.Equal(0, Scorecard.Crashed);
    }

    [Fact]
    public void ConversionRate_AboveBaseline()
    {
        _output.WriteLine($"Fully converted: {Scorecard.FullyConverted}/{Scorecard.Total} (baseline: {BASELINE_FULLY_CONVERTED})");
        Assert.Equal(BASELINE_FULLY_CONVERTED, Scorecard.FullyConverted);
    }

    [Fact]
    public void Level1_HighConversionRate()
    {
        if (!Scorecard.ByLevel.TryGetValue(1, out var level1))
        {
            Assert.Fail("No Level 1 results found");
            return;
        }
        _output.WriteLine($"Level 1: {level1.Passed}/{level1.Total} ({level1.Rate:P0})");
        Assert.True(level1.Rate >= 0.70,
            $"Level 1 rate {level1.Rate:P0} < 70%");
    }

    [Fact]
    public void RoundTrip_AboveBaseline()
    {
        _output.WriteLine($"Round-trip: {Scorecard.RoundTripPassing}/{Scorecard.Total} (baseline: {BASELINE_ROUNDTRIP})");
        Assert.Equal(BASELINE_ROUNDTRIP, Scorecard.RoundTripPassing);
    }

    [Fact]
    public void GeneratesValidJsonReport()
    {
        var json = ScorecardReportGenerator.GenerateJson(Scorecard);
        Assert.False(string.IsNullOrWhiteSpace(json));

        // Verify it's valid JSON that can be round-tripped
        var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("total", out var totalProp));
        Assert.Equal(Scorecard.Total, totalProp.GetInt32());
    }

    [Fact]
    public void GeneratesValidMarkdownReport()
    {
        var md = ScorecardReportGenerator.GenerateMarkdown(Scorecard);
        Assert.False(string.IsNullOrWhiteSpace(md));
        Assert.Contains("# Calor Conversion Scorecard", md);
        Assert.Contains("Round-trip verified", md);

        _output.WriteLine(md);
    }

    [Fact]
    public void AllSnippetsHaveResults()
    {
        Assert.Equal(107, Scorecard.Total);
    }

    [Fact]
    public void RecordClassesAndStructs_AreNativeWithoutPreservation()
    {
        Assert.Contains("record", Scorecard.ByFeature);
        var records = Scorecard.ByFeature["record"];

        Assert.Equal(4, records.Total);
        Assert.Equal(4, records.Passed);
        Assert.Equal(1, records.Rate);
        foreach (var id in new[] { "044", "100", "103", "104" })
        {
            var result = Assert.Single(Scorecard.Results.Where(result => result.Id == id));
            Assert.Equal(SnippetStatus.FullyConverted, result.Status);
            Assert.Equal(0, result.InteropPreservationCount);
            Assert.Equal(0, result.SemanticLossCount);
            Assert.True(result.RoundTripSuccess);
        }
    }

    [Fact]
    public void BuiltInUnaryPlus_IsNativeWithoutPreservation()
    {
        var result = Assert.Single(Scorecard.Results.Where(result => result.Id == "017"));
        Assert.Equal(SnippetStatus.FullyConverted, result.Status);
        Assert.Equal(0, result.InteropPreservationCount);
        Assert.Equal(0, result.SemanticLossCount);
        Assert.True(result.RoundTripSuccess);
    }

    [Fact]
    public void GenericRefMethod_IsNativeWithoutPreservation()
    {
        var result = Assert.Single(Scorecard.Results.Where(result => result.Id == "086"));
        Assert.Equal(SnippetStatus.FullyConverted, result.Status);
        Assert.Equal(0, result.InteropPreservationCount);
        Assert.Equal(0, result.SemanticLossCount);
        Assert.True(result.RoundTripSuccess);
    }

    [Fact]
    public void NonCapturingLocalFunctions_AreReportedAsNativeFeatureConversion()
    {
        // 0.25 F3 (#847): 074's local functions are non-capturing, so they convert
        // in place natively; the interop case is covered by LocalFunctionConversionTests.
        Assert.Contains("local_function", Scorecard.ByFeature);
        var localFunctions = Scorecard.ByFeature["local_function"];

        Assert.Equal(1, localFunctions.Total);
        Assert.Equal(1, localFunctions.Passed);
        Assert.Equal(1, localFunctions.Rate);
    }

    [Fact]
    public async Task NoRegressionsVsCommittedBaseline()
    {
        var baselinePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Scorecard", "baseline.json");
        Assert.True(File.Exists(baselinePath),
            $"Committed scorecard baseline is missing: {baselinePath}");

        var baseline = await ScorecardComparison.LoadBaselineAsync(baselinePath);
        var diff = ScorecardComparison.Compare(baseline, Scorecard);

        Assert.Equal(
            baseline.Results.Select(result => result.Id).OrderBy(id => id),
            Scorecard.Results.Select(result => result.Id).OrderBy(id => id));

        _output.WriteLine($"Baseline: {baseline.RoundTripPassing}/{baseline.Total}");
        _output.WriteLine($"Current:  {Scorecard.RoundTripPassing}/{Scorecard.Total}");
        _output.WriteLine($"Delta:    {diff.RoundTripDelta:+#;-#;0}");

        if (diff.Regressions.Count > 0)
        {
            foreach (var id in diff.Regressions)
                _output.WriteLine($"  REGRESSION: {id}");
        }
        if (diff.Improvements.Count > 0)
        {
            foreach (var id in diff.Improvements)
                _output.WriteLine($"  IMPROVEMENT: {id}");
        }

        Assert.Empty(diff.Regressions);
    }

    private static string FindTestDataDir()
    {
        // Try output directory first (copied by csproj)
        var outputDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestData", "CSharpImport");
        if (Directory.Exists(outputDir) && File.Exists(Path.Combine(outputDir, "manifest.json")))
            return outputDir;

        // Try relative path from project
        var projectDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
        var testDataDir = Path.Combine(projectDir, "TestData", "CSharpImport");
        if (Directory.Exists(testDataDir))
            return testDataDir;

        throw new DirectoryNotFoundException(
            $"Cannot find CSharpImport test data. Tried:\n  {outputDir}\n  {testDataDir}");
    }
}
