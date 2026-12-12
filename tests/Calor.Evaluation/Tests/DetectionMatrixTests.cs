using System.Text.Json.Nodes;
using Calor.Compiler;
using Calor.Compiler.Analysis;
using Calor.Compiler.Tests;
using Calor.Evaluation.DetectionMatrix;
using Xunit;

namespace Calor.Evaluation.Tests;

/// <summary>
/// Steps 1 to 5 of docs/plans/detection-matrix-design.md: the case index, the static half of the
/// two Calor and the two C# conditions, the witness run that tests each case's declared role on
/// Calor and on its C# twin, the matrix that gives every case one outcome per condition, the
/// nine seeded pairs as spec-bearing cases, and the report computed from the matrix.
/// </summary>
public class DetectionMatrixTests
{
    private static readonly string Root = ActiveSyntaxInputs.RepositoryRoot;
    private static readonly IReadOnlyDictionary<string, DetectionClass> Classes = DetectionCases.LoadClasses(Root);
    private static readonly IReadOnlyList<DetectionCase> Cases = DetectionCases.LoadCases(Root, Classes);
    private static readonly IReadOnlyList<CSharpCondition> CSharpConditions = CSharpDetectionRunner.LoadConditions(Root);
    // One matrix run for the class: it starts real processes and waits for them.
    private static readonly Lazy<Task<MatrixResult>> Matrix = new(() => MatrixBuilder.Build(Root, Classes, Cases, CSharpConditions));
    private static readonly Lazy<Task<IReadOnlyList<WitnessResult>>> Witnesses = new(async () => (await Matrix.Value).DefaultWitnesses);

    /// <summary>Two oracles start <c>/bin/sh</c> and use rooted POSIX paths, as the subjects themselves do.</summary>
    private static bool RunsHere(DetectionCase detectionCase) =>
        !OperatingSystem.IsWindows() || !WitnessRunner.NeedsPosix(Classes[detectionCase.Class].Oracle);

    private static readonly IReadOnlyList<DetectionCase> Subjects = Cases.Where(c => c.Origin == "subject").ToArray();
    private static readonly IReadOnlyList<DetectionCase> Pairs = Cases.Where(c => c.Origin == DetectionCase.SeededPair).ToArray();
    private static readonly IReadOnlyList<DetectionCase> Authored = Cases.Where(c => c.Origin == DetectionCase.Authored).ToArray();
    private static readonly string[] AuthoredClasses = ["off-by-one", "missing-case", "resource-leak"];
    private static readonly string[] AddedControls =
        ["command-injection/ListWithoutShell", "command-injection/QuotedEcho", "division-by-zero/DivisionInCappedLoop"];

    [Fact]
    public void SubjectCases_IndexEveryFunctionOfTheSevenSubjects()
    {
        Assert.Equal(50, Subjects.Count);
        Assert.Equal(24, Subjects.Count(c => c.Role == DetectionCase.Defect));
        Assert.Equal(26, Subjects.Count(c => c.Role == DetectionCase.Control));
        Assert.Equal(Cases.Count, Subjects.Count + Pairs.Count + Authored.Count);
        Assert.All(Subjects, c => Assert.False(Classes[c.Class].SpecBearing, c.Id));
        Assert.All(Cases, c => Assert.NotEmpty(c.Witness));
        Assert.Equal(Classes.Keys.Order(), Cases.Select(c => c.Class).Distinct().Order());
        Assert.Equal(Cases.Count, Cases.Select(c => (c.CalorPath, c.CalorFunction)).Distinct().Count());
        // A control is mandatory for every class, and never fewer controls than defects (design, section 8 rule 5).
        Assert.All(Cases.GroupBy(c => c.Class), g =>
            Assert.True(g.Count(c => c.Role == DetectionCase.Control) >= g.Count(c => c.Role == DetectionCase.Defect), g.Key));
    }

    /// <summary>
    /// The three classes the first report had no case for hold only cases written for the
    /// matrix: four defects and five controls each, all functions of the class's one program
    /// file. The file is named as an include, so no inventory of Calor sources reads it.
    /// Three more authored cases are controls for the two classes rule 5 withheld.
    /// </summary>
    [Fact]
    public void AuthoredCases_FillTheThreeClassesTheFirstReportHadNoCaseFor()
    {
        Assert.Equal(30, Authored.Count);
        Assert.Equal(AddedControls, Authored.Where(c => !AuthoredClasses.Contains(c.Class)).Select(c => c.Id));
        Assert.All(Authored.Where(c => AddedControls.Contains(c.Id)), c => Assert.Equal(DetectionCase.Control, c.Role));
        Assert.All(Cases.Where(c => AuthoredClasses.Contains(c.Class)), c => Assert.Equal(DetectionCase.Authored, c.Origin));
        Assert.All(AuthoredClasses, id =>
        {
            Assert.False(Classes[id].SpecBearing);
            Assert.Equal((4, 5), (Authored.Count(c => c.Class == id && c.Role == DetectionCase.Defect),
                Authored.Count(c => c.Class == id && c.Role == DetectionCase.Control)));
        });
        Assert.All(Authored, c => Assert.Equal($"{DetectionCases.RelativeRoot}/programs/{c.Class}.calr.inc", c.CalorPath));
    }

    /// <summary>
    /// Every seeded pair under <c>bench/phase0-agent-native/pairs/W5*</c> is in the matrix twice:
    /// its starter as a defect and its reference as a control, in the class its own
    /// <c>defect.json</c> names, at the function that file says carries the declaration.
    /// </summary>
    [Fact]
    public void SeededPairs_IndexTheStarterAndTheReferenceOfAllNine()
    {
        var classOf = new Dictionary<string, string>
        {
            ["W5-A"] = "undeclared-effect", ["W5-B"] = "scalar-postcondition", ["W5-C"] = "laundered-effect",
        };
        var directories = Directory.GetDirectories(Path.Combine(Root, DetectionCases.PairsRoot), "W5*").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(9, directories.Length);
        Assert.Equal(18, Pairs.Count);
        Assert.All(Pairs, c => Assert.True(Classes[c.Class].SpecBearing, c.Id));

        foreach (var directory in directories)
        {
            var pair = Path.GetFileName(directory);
            var defect = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "defect.json")))!;
            var cases = Pairs.Where(c => c.CSharpPath.StartsWith($"{DetectionCases.PairsRoot}/{pair}/", StringComparison.Ordinal)).ToArray();

            Assert.Equal([DetectionCase.Control, DetectionCase.Defect], cases.Select(c => c.Role).Order());
            Assert.All(cases, c => Assert.Equal(classOf[defect["class"]!.GetValue<string>()], c.Class));
            // The pair's own record opens with the function that carries the violated declaration.
            Assert.All(cases, c => Assert.StartsWith(c.CalorFunction + " ", defect["description"]!.GetValue<string>()));
            // Both roles are given the same calls, so the reference is tested on the very input that breaks the starter.
            Assert.Equal(cases[0].Witness.Select(i => i.Arguments.ToJsonString()), cases[1].Witness.Select(i => i.Arguments.ToJsonString()));
        }
    }

    [Fact]
    public void Location_FindsOneFunctionOfANestedModuleAndKeepsTheWholeFile()
    {
        var path = $"{DetectionCases.ActiveSyntaxRoot}/{DetectionCases.PairsRoot}/W5C-003-session-index/calor/Session.calr";
        var source = File.ReadAllText(Path.Combine(Root, path));
        var located = CalorDetectionRunner.Locate(source, path, "LookupSession");

        Assert.Equal(source, located.Source);
        Assert.StartsWith("func LookupSession", located.Source[located.CaseStart..]);
        Assert.Contains("MarkActive(sessionId)", located.Source.Substring(located.CaseStart, located.CaseLength));
        Assert.DoesNotContain("func HasIndex", located.Source.Substring(located.CaseStart, located.CaseLength));
        Assert.Throws<InvalidDataException>(() => CalorDetectionRunner.Locate(source, path, "NoSuchFunction"));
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

        var rows = Subjects.Select(c => CalorDetectionRunner.Run(Root, Classes[c.Class], c, "analysis-only", AnalysisOnly(c))).ToArray();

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
                // Calor's contract guard throws where the C# starter returns the out-of-bound value.
                "scalar-postcondition/W5B-001-shipping-quote-starter",
                "scalar-postcondition/W5B-002-loyalty-points-starter",
                "scalar-postcondition/W5B-003-request-quota-starter",
            },
            differing);
    }

    /// <summary>
    /// A call that throws returned nothing to compare with the bound. It reads <c>guarded</c>
    /// only because the same call on the build without contract guards returns a value outside
    /// the bound; without that build the oracle has no ground for the reading.
    /// </summary>
    [Fact]
    public async Task ResultBound_ReadsAStopAsGuardedFromTheBuildWithoutGuards()
    {
        var starter = Cases.Single(c => c.Id == "scalar-postcondition/W5B-001-shipping-quote-starter");
        var condition = CalorDetectionRunner.Options(CalorDetectionRunner.DefaultCondition);

        var alone = await WitnessRunner.Run(Root, Classes[starter.Class], starter, WitnessRunner.CalorLanguage, new CalorBuilds(condition));
        var withBare = await WitnessRunner.Run(Root, Classes[starter.Class], starter, WitnessRunner.CalorLanguage);

        Assert.Equal(alone.Observed.Select(text => text.Replace(" [guarded]", "")), withBare.Observed.Select(text => text.Replace(" [guarded]", "")));
        Assert.Equal([WitnessRunner.Holds, WitnessRunner.Holds, WitnessRunner.Holds], alone.Readings);
        Assert.Equal([WitnessRunner.Holds, WitnessRunner.Guarded, WitnessRunner.Holds], withBare.Readings);
    }

    /// <summary>
    /// Calor refuses to build an effect defect, which is the detection. The case's role is then
    /// read from the same source with effect enforcement off, and only when every error is one of
    /// the class's own codes: the three subject cases refused for an unrelated Calor0410 stay
    /// unbuilt (<see cref="Witnesses_AdmitEveryCaseExceptTheFiveNamed"/>).
    /// </summary>
    [Fact]
    public async Task EffectDefects_AreRunWithEnforcementOffToReadTheirRole()
    {
        var starter = Cases.Single(c => c.Id == "laundered-effect/W5C-003-session-index-starter");
        var condition = CalorDetectionRunner.Options(CalorDetectionRunner.DefaultCondition);

        var refused = await WitnessRunner.Run(Root, Classes[starter.Class], starter, WitnessRunner.CalorLanguage, new CalorBuilds(condition));
        var bare = await WitnessRunner.Run(Root, Classes[starter.Class], starter, WitnessRunner.CalorLanguage);

        Assert.Equal(("failed: Calor0410", WitnessRunner.NotRun), (refused.Build, refused.Verdict));
        Assert.Equal((WitnessRunner.BuildEffectsOff, WitnessRunner.Violation), (bare.Build, bare.Verdict));
        Assert.Equal(["return \"alpha#3\"; wrote session-active.txt [violation]"], bare.Observed);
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
                new CalorBuilds(new CompilationOptions { EnforceEffects = false }));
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

    [Fact]
    public async Task CSharpConditions_MatchThePinnedOutcomes()
    {
        var rows = DetectionMatrixCommand.CSharpRows((await Matrix.Value).StaticRows);
        var expected = File.ReadAllText(Path.Combine(Root, DetectionCases.RelativeRoot, DetectionMatrixCommand.CSharpExpectationsFile));
        Assert.True(expected.ReplaceLineEndings("\n") == DetectionMatrixCommand.CSharpExpectations(rows).ReplaceLineEndings("\n"),
            "The C# conditions changed. Review the difference, then regenerate with\n" +
            "  dotnet run --project tests/Calor.Evaluation -- detection-matrix --write-expectations\n" +
            DetectionMatrixCommand.Summary(rows));
    }

    /// <summary>
    /// Every analyzer is one public package at one exact version, stated twice: in the fixture
    /// that defines the conditions and in the project file that downloads the package.
    /// </summary>
    [Fact]
    public void CSharpConditions_PinTheAnalyzersTheProjectDownloads()
    {
        var project = File.ReadAllText(Path.Combine(Root, "tests/Calor.Evaluation/Calor.Evaluation.csproj"));
        var downloaded = System.Text.RegularExpressions.Regex
            .Matches(project, """<PackageDownload Include="([^"]+)" Version="\[([^\]]+)\]" />""")
            .Select(match => (match.Groups[1].Value, match.Groups[2].Value)).Order().ToArray();
        var equipped = CSharpConditions.Single(c => c.Id == CSharpDetectionRunner.EquippedCondition);

        Assert.Equal(downloaded, equipped.Analyzers.Select(a => (a.Package, a.Version)).Order());
        Assert.All(equipped.Analyzers, analyzer => Assert.Equal(analyzer.RuleIds, CSharpDetectionRunner.RuleIds(analyzer).Count));
        // The default condition is the SDK's: its own analyzers, nothing promoted, arithmetic unchecked.
        var basic = CSharpConditions.Single(c => c.Id == CSharpDetectionRunner.DefaultCondition);
        Assert.Equal(["Microsoft.CodeAnalysis.NetAnalyzers"], basic.Analyzers.Select(a => a.Package));
        Assert.False(basic.AllRules || basic.PromoteInClass || basic.CheckedArithmetic);
        // Until a C# statement of a spec-bearing property exists, the equipped condition says so for every such class, with a reason.
        Assert.Empty(basic.Unmatched);
        Assert.Equal(Classes.Values.Where(c => c.SpecBearing).Select(c => c.Id).Order(), equipped.Unmatched.Keys.Order());
        Assert.All(equipped.Unmatched.Values, reason => Assert.Equal("pending #1813", reason));
        // Every rule that counts for a class is a compiler diagnostic or a rule one of the pinned analyzers declares.
        var declared = equipped.Analyzers.SelectMany(CSharpDetectionRunner.RuleIds).ToHashSet();
        Assert.All(Classes.Values.SelectMany(c => c.CSharpBuildCodes), code =>
            Assert.True(code.StartsWith("CS", StringComparison.Ordinal) || declared.Contains(code), code));
    }

    /// <summary>
    /// A condition that reports nothing is only evidence if its analyzers can report. Each row is
    /// a small program outside the matrix on which one in-class rule is known to fire; under
    /// <c>csharp-equipped</c> it must be reported, as an error. The injection rows pass their
    /// input through a type the analyzers treat as a web request, which no subject does.
    /// Two in-class rules have no row: S4158 (indexing a list that was just created empty did
    /// not raise it) and S2077, a "security hotspot" that SonarAnalyzer leaves off unless its
    /// own configuration file activates it. CS0251 counts in two classes and has one row.
    /// </summary>
    [Theory]
    [MemberData(nameof(KnownPositives))]
    public void CSharpEquipped_ReportsAKnownPositiveOfTheRule(string classId, string rule, string body)
    {
        var equipped = CSharpConditions.Single(c => c.Id == CSharpDetectionRunner.EquippedCondition);
        var (outcome, inClass, otherAtSite, _) = CSharpDetectionRunner.Analyze(
            KnownPositivePrelude + "public static class Functions\n{\n" + body + "\n}\n",
            "positive.cs", "F", Classes[classId].CSharpBuildCodes, equipped);

        Assert.True(inClass.Any(finding => finding.Code == rule && finding.Severity == "error"),
            $"{rule} was not reported. In class: {string.Join(",", inClass.Select(f => f.Code))}; other: {string.Join(",", otherAtSite.Select(f => f.Code))}");
        Assert.Equal(CalorDetectionRunner.BuildError, outcome);
    }

    private const string KnownPositivePrelude = """
        namespace System.Web
        {
            public class HttpRequest
            {
                public System.Collections.Specialized.NameValueCollection QueryString { get; } = new();
            }
        }

        """;

    public static TheoryData<string, string, string> KnownPositives => new()
    {
        { "null-dereference", "CS8602", "public static int F(string? text) => text.Length;" },
        { "null-dereference", "CA1062", "public static int F(string text) => text.Length;" },
        { "null-dereference", "S3900", "public static int F(string text) => text.Length;" },
        { "null-dereference", "S2259", "public static int F(bool flag)\n{\n    object? value = null;\n    if (flag) { value = new object(); }\n    return value.GetHashCode();\n}" },
        // The compiler reports a division by zero only when both operands are constants.
        { "division-by-zero", "CS0020", "public static int F() => 1 / 0;" },
        { "index-out-of-bounds", "CS0251", "public static int F(int[] items) => items[-1];" },
        { "integer-overflow", "S3949", "public static int F()\n{\n    var big = int.MaxValue;\n    return big + 1;\n}" },
        { "integer-overflow", "S2183", "public static int F(int x) => x << 33;" },
        { "off-by-one", "S3981", "public static bool F(int[] items) => items.Length >= 0;" },
        { "off-by-one", "S2252", "public static int F()\n{\n    var sum = 0;\n    for (var i = 0; i < 0; i++) { sum += i; }\n    return sum;\n}" },
        { "missing-case", "CS8509", "public static int F(bool flag) => flag switch { true => 1 };" },
        // Every named member has an arm; a value outside the names has none.
        { "missing-case", "CS8524", "public static int F(System.Base64FormattingOptions o) => o switch { System.Base64FormattingOptions.None => 0, System.Base64FormattingOptions.InsertLineBreaks => 1 };" },
        { "missing-case", "CS8655", "public static int F(string? text) => text switch { { } value => value.Length };" },
        { "missing-case", "CS8846", "public static int F(int n) => n switch { _ when n > 0 => 1 };" },
        { "missing-case", "S131", "public static int F(int n)\n{\n    var r = 0;\n    switch (n)\n    {\n        case 1: r = 1; break;\n        case 2: r = 2; break;\n        case 3: r = 3; break;\n    }\n    return r;\n}" },
        { "missing-case", "S126", "public static int F(int n)\n{\n    var r = 0;\n    if (n == 1) { r = 1; } else if (n == 2) { r = 2; }\n    return r;\n}" },
        { "resource-leak", "CA2000", "public static string? F(string path)\n{\n    var reader = new System.IO.StreamReader(path);\n    return reader.ReadLine();\n}" },
        { "resource-leak", "S2930", "public static string? F(string path)\n{\n    var reader = new System.IO.StreamReader(path);\n    return reader.ReadLine();\n}" },
        { "sql-injection", "CA2100", "public static void F(System.Data.Common.DbCommand command, string name) => command.CommandText = \"SELECT * FROM t WHERE n = '\" + name + \"'\";" },
        { "sql-injection", "CA3001", "public static void F(System.Web.HttpRequest request, System.Data.Common.DbCommand command) => command.CommandText = \"SELECT * FROM t WHERE n = '\" + request.QueryString[\"n\"] + \"'\";" },
        { "sql-injection", "SCS0002", "public static void F(System.Web.HttpRequest request, System.Data.Common.DbCommand command) => command.CommandText = \"SELECT * FROM t WHERE n = '\" + request.QueryString[\"n\"] + \"'\";" },
        { "command-injection", "CA3006", "public static void F(System.Web.HttpRequest request) => System.Diagnostics.Process.Start(\"/bin/sh\", \"-c \" + request.QueryString[\"c\"]);" },
        { "command-injection", "SCS0001", "public static void F(System.Web.HttpRequest request) => System.Diagnostics.Process.Start(\"/bin/sh\", \"-c \" + request.QueryString[\"c\"]);" },
        { "path-traversal", "CA3003", "public static string F(System.Web.HttpRequest request) => System.IO.File.ReadAllText(\"/srv/data/\" + request.QueryString[\"f\"]);" },
        { "path-traversal", "SCS0018", "public static string F(System.Web.HttpRequest request) => System.IO.File.ReadAllText(\"/srv/data/\" + request.QueryString[\"f\"]);" },
    };

    [Theory]
    [InlineData("defect", "build-warning", "violation", "violation", "build-warning")]
    [InlineData("defect", "build-error", "not-run", "", "build-error")]
    [InlineData("defect", "no-static-signal", "violation", "violation", "silent")]
    [InlineData("defect", "no-static-signal", "violation", "guarded,violation", "silent")]
    [InlineData("defect", "no-static-signal", "guarded", "guarded,holds", "run")]
    [InlineData("defect", "no-static-signal", "holds", "holds", "invalid")]
    [InlineData("defect", "invalid", "not-run", "", "invalid")]
    [InlineData("control", "build-warning", "holds", "holds", "build-warning")]
    [InlineData("control", "no-static-signal", "holds", "holds", "silent")]
    [InlineData("control", "no-static-signal", "guarded", "guarded,holds", "silent")]
    [InlineData("control", "no-static-signal", "false-stop", "false-stop,holds", "run")]
    [InlineData("control", "no-static-signal", "violation", "holds,violation", "invalid")]
    [InlineData("control", "no-static-signal", "not-run", "", "invalid")]
    [InlineData("defect", "unmatched", "not-run", "", "unmatched")]
    [InlineData("control", "unmatched", "not-run", "", "unmatched")]
    public void Outcome_CombinesTheBuildAndTheWitness(string role, string build, string verdict, string readings, string outcome) =>
        Assert.Equal(outcome, MatrixBuilder.Outcome(role, build, verdict, readings.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    /// <summary>
    /// Step 4's exit condition, stated on the nine pairs. Calor refuses the six effect starters
    /// at build and stops the three postcondition starters, at run time by default and with a
    /// proof finding under <c>--verify</c>; plain C# says nothing; equipped C# is not written
    /// yet. No condition raises anything on a reference.
    /// </summary>
    [Fact]
    public async Task Matrix_ReadsTheNineSeededPairs()
    {
        var cells = (await Matrix.Value).Cells.Where(cell => Classes[cell.Class].SpecBearing).ToArray();
        Assert.All(cells, cell => Assert.True(cell.Admitted, cell.CaseId));
        string[] Outcomes(string classId, string role, string condition) => cells
            .Where(cell => cell.Class == classId && cell.Role == role && cell.Condition == condition).Select(cell => cell.Outcome).ToArray();

        foreach (var effects in new[] { "undeclared-effect", "laundered-effect" })
        {
            Assert.Equal(new[] { "build-error", "build-error", "build-error" }, Outcomes(effects, DetectionCase.Defect, CalorDetectionRunner.DefaultCondition));
            Assert.Equal(new[] { "build-error", "build-error", "build-error" }, Outcomes(effects, DetectionCase.Defect, CalorDetectionRunner.EquippedCondition));
        }
        Assert.Equal(new[] { "run", "run", "run" }, Outcomes("scalar-postcondition", DetectionCase.Defect, CalorDetectionRunner.DefaultCondition));
        Assert.Equal(new[] { "proof", "proof", "proof" }, Outcomes("scalar-postcondition", DetectionCase.Defect, CalorDetectionRunner.EquippedCondition));

        Assert.All(cells.Where(cell => cell.Condition == CSharpDetectionRunner.DefaultCondition), cell => Assert.Equal(MatrixBuilder.Silent, cell.Outcome));
        Assert.All(cells.Where(cell => cell.Condition == CSharpDetectionRunner.EquippedCondition), cell => Assert.Equal(CalorDetectionRunner.Unmatched, cell.Outcome));
        Assert.All(cells.Where(cell => cell.Role == DetectionCase.Control && CalorDetectionRunner.Conditions.Contains(cell.Condition)),
            cell => Assert.Equal(MatrixBuilder.Silent, cell.Outcome));
    }

    /// <summary>
    /// The three classes written for the matrix, stated on their cases. All 27 are admitted.
    /// Off by one: Calor's analysis warns on three of four defects and on three of five
    /// controls, and C# says nothing. Missing case: Calor says nothing; the C# compiler warns on
    /// the three match expressions and the equipped analyzers add the match statement. Resource
    /// leak: Calor has no rule and says nothing; equipped C# reports three of four and misses
    /// the reader left open when parsing throws. No C# condition flags a control.
    /// </summary>
    [Fact]
    public async Task Matrix_ReadsTheThreeAuthoredClasses()
    {
        var cells = (await Matrix.Value).Cells.Where(cell => AuthoredClasses.Contains(cell.Class)).ToArray();
        Assert.All(cells, cell => Assert.True(cell.Admitted, cell.CaseId));
        string[] Signalled(string classId, string role, string condition) => cells
            .Where(cell => cell.Class == classId && cell.Role == role && cell.Condition == condition && MatrixBuilder.IsSignal(cell.Outcome))
            .Select(cell => $"{cell.CaseId[(classId.Length + 1)..]}: {cell.Outcome}").Order(StringComparer.Ordinal).ToArray();
        const string defect = DetectionCase.Defect, control = DetectionCase.Control;
        const string calor = CalorDetectionRunner.EquippedCondition, csharp = CSharpDetectionRunner.EquippedCondition;

        Assert.All(cells.Where(cell => cell.Condition == CalorDetectionRunner.DefaultCondition), cell => Assert.Equal(MatrixBuilder.Silent, cell.Outcome));
        Assert.All(cells.Where(cell => cell.Role == control && cell.Condition is CSharpDetectionRunner.DefaultCondition or CSharpDetectionRunner.EquippedCondition),
            cell => Assert.Equal(MatrixBuilder.Silent, cell.Outcome));

        Assert.Equal(new[] { "LastPastEnd: build-warning", "SumMissingLast: build-warning", "SumPastEnd: build-warning" }, Signalled("off-by-one", defect, calor));
        Assert.Equal(new[] { "LastElement: build-warning", "SumOfGaps: build-warning", "SumOneBased: build-warning" }, Signalled("off-by-one", control, calor));
        Assert.Empty(Signalled("off-by-one", defect, csharp));

        Assert.Empty(Signalled("missing-case", defect, calor));
        Assert.Equal(new[] { "GateWithoutClosed: build-warning", "LabelWithoutGreen: build-warning", "SignWithoutZero: build-warning" },
            Signalled("missing-case", defect, CSharpDetectionRunner.DefaultCondition));
        Assert.Equal(4, Signalled("missing-case", defect, csharp).Length);

        Assert.Empty(Signalled("resource-leak", defect, calor));
        Assert.Empty(Signalled("resource-leak", defect, CSharpDetectionRunner.DefaultCondition));
        Assert.Equal(new[] { "FindLineLeavingEarly: build-error", "FirstLineNeverClosed: build-error", "WholeTextNeverClosed: build-error" },
            Signalled("resource-leak", defect, csharp));
    }

    /// <summary>
    /// The three controls written so that rule 5 lets division by zero and command injection
    /// be reported. All three are admitted, on attack inputs included. Nobody flags the capped
    /// loop. Both equipped conditions flag the quoted echo, and only C# flags the call that
    /// starts no shell.
    /// </summary>
    [Fact]
    public async Task Matrix_ReadsTheThreeAddedControls()
    {
        if (OperatingSystem.IsWindows()) return; // the command oracle starts /bin/sh
        var cells = (await Matrix.Value).Cells.Where(cell => AddedControls.Contains(cell.CaseId)).ToArray();
        Assert.All(cells, cell => Assert.True(cell.Admitted, cell.CaseId));
        Assert.Equal(
            new[]
            {
                "command-injection/ListWithoutShell csharp-equipped build-error",
                "command-injection/QuotedEcho calor-equipped build-warning",
                "command-injection/QuotedEcho csharp-equipped build-error",
            },
            cells.Where(cell => cell.Outcome != MatrixBuilder.Silent).Select(cell => $"{cell.CaseId} {cell.Condition} {cell.Outcome}"));
    }

    /// <summary>
    /// The report's arithmetic on a hand-made matrix: the paired table has all four cells, a
    /// class with fewer admitted controls than defects is not reportable, a case that is not
    /// admitted is counted beside the class and nowhere in it, and a class the C# condition
    /// does not state gets no paired table and counts as headroom.
    /// </summary>
    [Fact]
    public void Report_CountsPairsHeadroomAndRuleFive()
    {
        var cells = new List<MatrixCell>();
        void Case(string classId, string id, string role, bool admitted, string calorEquipped, string csharpEquipped)
        {
            foreach (var condition in MatrixBuilder.Conditions)
                cells.Add(new MatrixCell($"{classId}/{id}", classId, role, condition, admitted, "", "",
                    condition == CalorDetectionRunner.EquippedCondition ? calorEquipped
                    : condition == CSharpDetectionRunner.EquippedCondition ? csharpEquipped : MatrixBuilder.Silent));
        }
        Case("a", "d1", DetectionCase.Defect, true, "build-warning", "build-error");
        Case("a", "d2", DetectionCase.Defect, true, "proof", "silent");
        Case("a", "d3", DetectionCase.Defect, true, "silent", "run");
        Case("a", "d4", DetectionCase.Defect, true, "silent", "silent");
        Case("a", "d5", DetectionCase.Defect, false, "build-warning", "build-error");
        Case("a", "c1", DetectionCase.Control, true, "build-warning", "silent");
        Case("a", "c2", DetectionCase.Control, true, "silent", "run");
        Case("a", "c3", DetectionCase.Control, true, "silent", "silent");
        Case("b", "d1", DetectionCase.Defect, true, "build-error", "unmatched");
        Case("b", "c1", DetectionCase.Control, true, "silent", "unmatched");
        DetectionClass Class(string id, bool specBearing) =>
            new(id, specBearing, "", "", new HashSet<string>(), new HashSet<string>(), new HashSet<string>());
        var conditions = CSharpConditions.Select(condition => condition.Id == CSharpDetectionRunner.EquippedCondition
            ? condition with { Unmatched = new Dictionary<string, string> { ["b"] = "pending" } }
            : condition with { Unmatched = new Dictionary<string, string>() }).ToArray();

        var reports = DetectionMatrixReport.Build([Class("a", false), Class("b", true), Class("no-case", false)], cells, conditions);

        Assert.Equal(new[] { "a", "b" }, reports.Select(report => report.Class));
        var a = reports[0];
        Assert.Equal((4, 3, 1, false), (a.Defects, a.Controls, a.Excluded, a.Reportable));
        Assert.Equal(new PairedReport(Both: 1, OnlyCalor: 1, OnlyCSharp: 1, Neither: 1), a.Paired);
        Assert.Equal((2, 0), (a.HeadroomSilent, a.HeadroomUnmatched));
        Assert.Equal((2, 1, 3), (a.Conditions[CalorDetectionRunner.EquippedCondition].Detected,
            a.Conditions[CalorDetectionRunner.EquippedCondition].ControlsFlagged, a.Conditions[CalorDetectionRunner.EquippedCondition].ControlsRead));
        Assert.Equal((2, 1), (a.Conditions[CSharpDetectionRunner.EquippedCondition].Detected, a.Conditions[CSharpDetectionRunner.EquippedCondition].ControlsFlagged));
        var b = reports[1];
        Assert.True(b.Reportable);
        Assert.Null(b.Paired);
        Assert.Equal((0, 1), (b.HeadroomSilent, b.HeadroomUnmatched));
        Assert.Equal(0, b.Conditions[CSharpDetectionRunner.EquippedCondition].ControlsRead);

        var markdown = DetectionMatrixReport.Markdown(reports);
        Assert.Contains("| a † | 4 | 1 | 1 | 1 | 1 |", markdown);
        Assert.Contains("| b | 1 | not drawn: C# is unmatched (pending) | | | |", markdown);
        // The marked class is in no total: the paired total has no class left to add up.
        Assert.Contains("| Total, without † and without the classes not drawn | 0 | 0 | 0 | 0 | 0 |", markdown);
    }

    /// <summary>
    /// The report on the real matrix. Every class passes rule 5. Over the ten that both
    /// equipped conditions read, each detects defects the other misses: 15 only Calor, 7 only
    /// C#, all 7 in missing case and resource leak. The three spec-bearing classes have no
    /// paired table yet.
    /// </summary>
    [Fact]
    public async Task Report_OfTheMatrixNamesWhatIsReportable()
    {
        var reports = DetectionMatrixReport.Build(Classes.Values, (await Matrix.Value).Cells, CSharpConditions);
        if (OperatingSystem.IsWindows()) return; // two classes are not run there, so their counts differ

        Assert.Equal(Classes.Keys, reports.Select(report => report.Class));
        Assert.All(reports, report => Assert.True(report.Reportable, report.Class));
        Assert.Equal(Classes.Values.Where(c => c.SpecBearing).Select(c => c.Id), reports.Where(report => report.Paired is null).Select(report => report.Class));

        var paired = reports.Where(report => report.Reportable && report.Paired is not null).ToArray();
        Assert.Equal(
            Classes.Values.Where(c => !c.SpecBearing).Select(c => c.Id),
            paired.Select(report => report.Class));
        Assert.Equal((35, 11, 15, 7, 2), (paired.Sum(r => r.Defects), paired.Sum(r => r.Paired!.Both), paired.Sum(r => r.Paired!.OnlyCalor),
            paired.Sum(r => r.Paired!.OnlyCSharp), paired.Sum(r => r.Paired!.Neither)));
        Assert.Equal(
            new[] { 0, 4, 4, 1, 4, 0, 1, 3, 0, 0, 3, 3, 3 },
            reports.Select(report => report.HeadroomSilent + report.HeadroomUnmatched));
        var equippedCalor = paired.Sum(r => r.Conditions[CalorDetectionRunner.EquippedCondition].ControlsFlagged);
        var equippedCSharp = paired.Sum(r => r.Conditions[CSharpDetectionRunner.EquippedCondition].ControlsFlagged);
        Assert.Equal((40, 9, 3), (paired.Sum(r => r.Controls), equippedCalor, equippedCSharp));
    }

    /// <summary>Step 3's exit condition: every case has an outcome under every condition, and it is the pinned one.</summary>
    [Fact]
    public async Task Matrix_GivesEveryCaseAnOutcomeUnderEveryCondition()
    {
        var cells = (await Matrix.Value).Cells;
        Assert.Equal(Cases.Count * MatrixBuilder.Conditions.Count, cells.Count);
        Assert.Equal(cells.Count, cells.Select(cell => (cell.CaseId, cell.Condition)).Distinct().Count());
        Assert.All(cells, cell => Assert.Contains(cell.Outcome, MatrixBuilder.Outcomes));

        var expected = JsonNode.Parse(File.ReadAllText(
            Path.Combine(Root, DetectionCases.RelativeRoot, DetectionMatrixCommand.MatrixExpectationsFile)))!["cases"]!.AsObject();
        var actual = JsonNode.Parse(DetectionMatrixCommand.MatrixExpectations(cells))!["cases"]!.AsObject();
        Assert.Equal(Cases.Select(c => c.Id).Order(StringComparer.Ordinal), expected.Select(entry => entry.Key).Order(StringComparer.Ordinal));
        var changed = Cases.Where(RunsHere).Select(c => c.Id)
            .Where(id => expected[id]!.ToJsonString() != actual[id]!.ToJsonString()).ToArray();
        Assert.True(changed.Length == 0,
            $"The matrix changed for: {string.Join(", ", changed)}. Review the difference, then regenerate with\n" +
            "  dotnet run --project tests/Calor.Evaluation -- detection-matrix --write-expectations\n" +
            DetectionMatrixCommand.MatrixSummary(cells));
    }
}
