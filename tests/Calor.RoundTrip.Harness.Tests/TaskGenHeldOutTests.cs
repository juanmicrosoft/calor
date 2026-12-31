using Calor.RoundTrip.Harness.TaskGen;
using Xunit;

namespace Calor.RoundTrip.Harness.Tests;

/// <summary>Pins held-out extraction, theory-safe visible/held-out filtering, and failing-behavior synthesis (C2, review [C]).</summary>
public class TaskGenHeldOutTests
{
    // Bare-method-name fixture (synthetic-style TestName).
    private static TestResult T(string name, string outcome, string? error = null) => new()
    {
        TestName = name,
        ClassName = "S.CalculatorTests",
        Assembly = "S.Tests.dll",
        ExecutorUri = "executor://xunit",
        Outcome = outcome,
        ErrorMessage = error,
    };

    // Already-fully-qualified fixture (real TRX shape): TestName includes the class.
    private static TestResult Trx(string fullName, string outcome, string? error = null) => new()
    {
        TestName = fullName,
        ClassName = "GeoLib.Tests.GridTests",
        Assembly = "geolib.tests.dll",
        ExecutorUri = "executor://xunit",
        Outcome = outcome,
        ErrorMessage = error,
    };

    private static TestRunResult Run(params TestResult[] results) => new()
    {
        ExitCode = results.Any(r => r.Outcome == "Failed") ? 1 : 0,
        TotalTests = results.Length,
        Passed = results.Count(r => r.Outcome == "Passed"),
        Failed = results.Count(r => r.Outcome == "Failed"),
        Results = results.ToList(),
    };

    [Fact]
    public void IdentifyCoveringTests_IsPassedInBaseline_FailedAfterMutation()
    {
        var baseline = Run(T("Max_ReturnsLarger", "Passed"), T("Add_ReturnsSum", "Passed"));
        var mutated = Run(T("Max_ReturnsLarger", "Failed", "Assert.Equal() Failure"), T("Add_ReturnsSum", "Passed"));

        var covering = HeldOutExtraction.IdentifyCoveringTests(baseline, mutated);

        var one = Assert.Single(covering);
        Assert.Equal("Max_ReturnsLarger", one.TestName);
    }

    [Fact]
    public void IdentifyCoveringTests_IgnoresPreExistingFailures()
    {
        var baseline = Run(T("A", "Failed"), T("B", "Passed"));
        var mutated = Run(T("A", "Failed"), T("B", "Failed"));

        var covering = HeldOutExtraction.IdentifyCoveringTests(baseline, mutated);

        Assert.Equal("B", Assert.Single(covering).TestName); // A was already failing; only B is a covering test
    }

    [Fact]
    public void BuildVisibleFilter_ExcludesHeldOut_ByMethodFqn_NotContains()
    {
        var heldOut = HeldOutExtraction.ToHeldOut([T("Max_ReturnsLarger", "Failed")]);
        var filter = HeldOutExtraction.BuildVisibleFilter(heldOut);
        Assert.Equal("FullyQualifiedName!~S.CalculatorTests.Max_ReturnsLarger", filter);
    }

    [Fact]
    public void BuildHeldOutFilter_SelectsHeldOut_ByMethodFqn_Contains()
    {
        var heldOut = HeldOutExtraction.ToHeldOut([T("Max_ReturnsLarger", "Failed")]);
        var filter = HeldOutExtraction.BuildHeldOutFilter(heldOut);
        Assert.Equal("FullyQualifiedName~S.CalculatorTests.Max_ReturnsLarger", filter);
    }

    // ---- review [C]: theory rows must not leak metacharacters into the filter ----

    [Fact]
    public void Theory_HeldOut_GroupsRowsToOneMethod_AndFilterHasNoMetacharacters()
    {
        const string t = "GeoLib.Tests.GridTests.SumOfSquares_Theory";
        var baseline = Run(
            Trx($"{t}(a: 3, b: 4, expected: 25)", "Passed"),
            Trx($"{t}(a: 2, b: 2, expected: 8)", "Passed"),
            Trx("GeoLib.Tests.GridTests.Area_Multiplies", "Passed"));
        var mutated = Run(
            Trx($"{t}(a: 3, b: 4, expected: 25)", "Failed", "Assert.Equal() Failure: 25 != 1"),
            Trx($"{t}(a: 2, b: 2, expected: 8)", "Failed", "Assert.Equal() Failure: 8 != 1"),
            Trx("GeoLib.Tests.GridTests.Area_Multiplies", "Passed"));

        var covering = HeldOutExtraction.IdentifyCoveringTests(baseline, mutated);
        Assert.Equal(2, covering.Count); // two theory rows failed

        var heldOut = HeldOutExtraction.ToHeldOut(covering);
        var single = Assert.Single(heldOut); // grouped to ONE method
        Assert.Equal(t, single.FilterName);

        var visible = HeldOutExtraction.BuildVisibleFilter(heldOut);
        var held = HeldOutExtraction.BuildHeldOutFilter(heldOut);
        Assert.Equal($"FullyQualifiedName!~{t}", visible);
        Assert.Equal($"FullyQualifiedName~{t}", held);
        // The catastrophic case: no theory-arg metacharacters survive into the filter expression.
        foreach (var f in new[] { visible, held })
            Assert.DoesNotContain('(', f);
    }

    [Fact]
    public void MethodFqn_TrxShape_AlreadyQualified_NoDoublePrefix()
    {
        // Real TRX TestName is already Namespace.Class.Method — must NOT be re-prefixed by ClassName.
        var fqn = HeldOutExtraction.MethodFqn("GeoLib.Tests.GridTests.Area_Multiplies", "GeoLib.Tests.GridTests");
        Assert.Equal("GeoLib.Tests.GridTests.Area_Multiplies", fqn);

        var heldOut = HeldOutExtraction.ToHeldOut([Trx("GeoLib.Tests.GridTests.Area_Multiplies", "Failed")]);
        Assert.Equal("FullyQualifiedName!~GeoLib.Tests.GridTests.Area_Multiplies",
            HeldOutExtraction.BuildVisibleFilter(heldOut));
    }

    [Fact]
    public void MethodFqn_StripsTheoryArgs()
        => Assert.Equal("N.C.T", HeldOutExtraction.MethodFqn("N.C.T(x: 5, y: 7)", "N.C"));

    [Fact]
    public void EscapeFilterValue_EscapesMetacharacters()
        => Assert.Equal(@"a\(b\)\&c", HeldOutExtraction.EscapeFilterValue("a(b)&c"));

    // ---- residual-[C]: visible-filter round-trip guard (custom DisplayName oracle-leak) ----

    [Fact]
    public void VisibleSuiteLeaks_True_WhenCustomDisplayCoveringTestStillFailingInVisibleSuite()
    {
        // A custom [Theory(DisplayName=...)] whose method FQN is unrecoverable — its !~garbage term
        // fails to exclude it, so it survives the visible suite present-and-failing (the leak).
        var custom = Trx("Nasty, name (with) \"quotes\" & pipes|here", "Failed", "Assert.Equal() Failure");
        var visibleRun = Run(custom, Trx("GeoLib.Tests.GridTests.Area_Multiplies", "Passed"));
        Assert.True(HeldOutExtraction.VisibleSuiteLeaks(visibleRun, new[] { custom.Identity }));
    }

    [Fact]
    public void VisibleSuiteLeaks_False_WhenCoveringTestSuccessfullyExcluded()
    {
        var custom = Trx("Nasty, name (with) \"quotes\" & pipes|here", "Failed");
        // The visible run does NOT contain the covering test at all (the filter excluded it).
        var visibleRun = Run(Trx("GeoLib.Tests.GridTests.Area_Multiplies", "Passed"));
        Assert.False(HeldOutExtraction.VisibleSuiteLeaks(visibleRun, new[] { custom.Identity }));
    }

    [Fact]
    public void VisibleSuiteLeaks_False_WhenCoveringTestPresentButPassing()
    {
        // Present but passing is not a leak (nothing failing reveals the answer).
        var t = Trx("GeoLib.Tests.GridTests.Area_Multiplies", "Passed");
        Assert.False(HeldOutExtraction.VisibleSuiteLeaks(Run(t), new[] { t.Identity }));
    }

    [Fact]
    public void SynthesizeFailingBehavior_ScrubsTestIdentity_KeepsSymptom()
    {
        var covering = T("Max_ReturnsLarger", "Failed",
            "Max_ReturnsLarger : Assert.Equal() Failure\nExpected: 5\nActual: 3");
        var report = HeldOutExtraction.SynthesizeFailingBehavior(covering);

        Assert.DoesNotContain("Max_ReturnsLarger", report.Symptom); // the test name is scrubbed
        Assert.Contains("Assert.Equal()", report.Symptom);          // the symptom survives
        Assert.Equal("Calculator", report.SubjectHint);             // "CalculatorTests" → "Calculator"
    }

    [Fact]
    public void SynthesizeFailingBehavior_NoError_FallsBackToGenericSymptom()
    {
        var report = HeldOutExtraction.SynthesizeFailingBehavior(T("X", "Failed", error: null));
        Assert.False(string.IsNullOrWhiteSpace(report.Symptom));
        Assert.Null(report.Observed);
    }

    // ---- #2170: each test phase is interpreted from its own observations only ----

    private const string Suite = "S.CalculatorTests";
    private const string HeldOutName = Suite + ".Max_ReturnsLarger";
    private const string VisibleName = Suite + ".Add_ReturnsSum";

    private static string SuiteTrx(params (string Name, string Outcome)[] tests) =>
        TrxParserTests.MakeTrx("s.tests.dll", Suite, tests);

    /// <summary>
    /// A directory whose "test project" writes the given TRX under a fresh name, as VSTest does, so the
    /// real RunTestsAsync process launch, file discovery and parsing are exercised without a test host.
    /// </summary>
    private sealed class PhaseDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("taskgen-phases-");
        private int _phase;

        public PhaseDirectory()
        {
            Directory.CreateDirectory(Path.Combine(_root.FullName, "work"));
            File.WriteAllText(Path.Combine(_root.FullName, "work", "Phases.proj"), """
                <Project>
                  <Target Name="VSTest">
                    <Copy Condition="Exists('$(PhasePayload)')" SourceFiles="$(PhasePayload)"
                          DestinationFiles="TestResults/$(PhaseName).trx" />
                    <Error Condition="'$(PhaseFails)' == 'true'" Text="phase failed" />
                  </Target>
                </Project>
                """);
        }

        public Task<TestRunResult> RunAsync(string? trx, bool fails)
        {
            var name = $"roundtrip_{++_phase}";
            var payload = Path.Combine(_root.FullName, name + ".payload");
            if (trx != null)
                File.WriteAllText(payload, trx);
            var work = Path.Combine(_root.FullName, "work");
            return new RoundTripPipeline().RunTestsAsync(work, new RoundTripConfig
            {
                ProjectName = "Phases",
                OriginalProjectPath = work,
                LibrarySourceRelativePath = ".",
                SolutionOrProjectFile = "Phases.proj",
                ExtraBuildProperties = $"-p:PhaseName={name} -p:PhaseFails={fails.ToString().ToLowerInvariant()} \"-p:PhasePayload={payload}\"",
            }, noBuild: true);
        }

        public void Dispose() => _root.Delete(recursive: true);
    }

    private static List<HeldOutTest> HeldOutFrom(TestRunResult run) =>
        HeldOutExtraction.ToHeldOut(run.Results.Where(t => t.Outcome == "Failed").ToList());

    [Fact]
    public async Task HeldOutFailure_DoesNotSurviveIntoLaterPhases()
    {
        using var phases = new PhaseDirectory();
        var heldOutRun = await phases.RunAsync(SuiteTrx((HeldOutName, "Failed")), fails: true);
        var heldOut = HeldOutFrom(heldOutRun);
        Assert.Equal("Failed", TaskGenerator.ObserveHeldOut("held-out", heldOutRun, heldOut).Outcome);

        var visibleRun = await phases.RunAsync(SuiteTrx((VisibleName, "Passed")), fails: false);
        Assert.NotEqual(heldOutRun.TrxFiles, visibleRun.TrxFiles);
        Assert.Equal(VisibleName, Assert.Single(visibleRun.Results).TestName);
        Assert.Null(TaskGenerator.CheckVisibleSuite(visibleRun, heldOut.Select(h => h.Identity)));

        var attributionRun = await phases.RunAsync(SuiteTrx((HeldOutName, "Passed")), fails: false);
        var attribution = TaskGenerator.ObserveHeldOut("attribution", attributionRun, heldOut);
        Assert.Null(attribution.Unavailable);
        Assert.Equal("Passed", attribution.Outcome);
    }

    [Theory]
    [InlineData("<TestRun><Results>", true)]
    [InlineData("<TestRun><ResultSummary /></TestRun>", false)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    public async Task UnreadableSecondPhase_IsUnavailable_NotPassOrLeak(string? secondTrx, bool fails)
    {
        using var phases = new PhaseDirectory();
        var heldOut = HeldOutFrom(await phases.RunAsync(SuiteTrx((HeldOutName, "Failed")), fails: true));

        AssertUnavailable(await phases.RunAsync(secondTrx, fails), heldOut);
    }

    [Theory]
    [InlineData("Passed", 1, "")] // host died after a passing test
    [InlineData("Failed", 1, "Test Run Aborted.")] // host died after a failing test
    [InlineData("Failed", 0, "")]
    [InlineData("Passed", -1, "")]
    public void AbortedPhaseWithReadableResults_IsUnavailable(string outcome, int exitCode, string stdout)
    {
        var heldOut = HeldOutFrom(Run(T("Max_ReturnsLarger", "Failed")));

        AssertUnavailable(new TestRunResult
        {
            ExitCode = exitCode,
            Results = [T("Max_ReturnsLarger", outcome)],
            Stdout = stdout,
        }, heldOut);
    }

    [Fact]
    public void AttributionRun_ThatNeverExecutesEveryHeldOutTest_IsUnavailable()
    {
        var heldOut = HeldOutFrom(Run(T("Max_ReturnsLarger", "Failed"), T("Add_ReturnsSum", "Failed")));

        foreach (var run in new[]
        {
            Run(T("Max_ReturnsLarger", "Passed")),
            Run(T("Max_ReturnsLarger", "Passed"), T("Add_ReturnsSum", "NotExecuted")),
        })
        {
            Assert.Equal(ExclusionReason.TestEvidenceUnavailable,
                TaskGenerator.ObserveHeldOut("attribution", run, heldOut).Unavailable?.Reason);
        }
    }

    private static void AssertUnavailable(TestRunResult run, List<HeldOutTest> heldOut)
    {
        Assert.Equal(ExclusionReason.TestEvidenceUnavailable,
            TaskGenerator.CheckVisibleSuite(run, heldOut.Select(h => h.Identity))?.Reason);
        Assert.Equal(ExclusionReason.TestEvidenceUnavailable,
            TaskGenerator.ObserveHeldOut("attribution", run, heldOut).Unavailable?.Reason);
    }
}
