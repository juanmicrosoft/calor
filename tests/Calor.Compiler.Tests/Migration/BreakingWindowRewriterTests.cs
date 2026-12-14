using System.Text;
using System.Text.Json;
using Calor.Compiler.Commands;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Xunit;

namespace Calor.Compiler.Tests.BreakingWindow;

/// <summary>
/// The 0.32 breaking-window rewriter (#1806): the rule contract for every rule of the batch,
/// and the batch and text modes of <c>calor fix --migrate</c>.
/// </summary>
public sealed class BreakingWindowRewriterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"calor-1806-{Guid.NewGuid():N}");

    public BreakingWindowRewriterTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    private static string FixtureRoot => Path.Combine(CliTestHarness.FindRepoRoot(), "tests", "TestData", "BreakingWindow");

    private static string Fixture(string rule, string name) => File.ReadAllText(Path.Combine(FixtureRoot, rule, name));

    private static BatchRule Rule(string id) => BreakingWindowRules.All.Single(r => r.Id == id);

    public static TheoryData<string> Rules()
    {
        var data = new TheoryData<string>();
        foreach (var rule in BreakingWindowRules.All)
            data.Add(rule.Id);
        return data;
    }

    /// <summary>
    /// A project directory holding every rule's <c>siblings/*.calr.txt</c> as <c>.calr</c>, so a
    /// rule that reads the other modules of the project (cross-module-overload-row) sees them.
    /// </summary>
    private static readonly Lazy<string> ProjectDirectory = new(() =>
    {
        var directory = Directory.CreateTempSubdirectory("calor-batch-project-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        };
        foreach (var sibling in Directory.EnumerateFiles(FixtureRoot, "*.calr.txt", SearchOption.AllDirectories)
                     .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "siblings"))
            File.Copy(sibling, Path.Combine(directory, Path.GetFileNameWithoutExtension(sibling)));
        return directory;
    });

    private static BatchFileResult Run(string source, IReadOnlyList<BatchRule> rules, BatchOptions? options = null)
        => BreakingWindowRewriter.Rewrite(source, Path.Combine(ProjectDirectory.Value, "fixture.calr"), rules,
            options ?? new BatchOptions());

    /// <summary>The compiler's diagnostics for the old forms the cut-over (#1803) rejects.</summary>
    private static readonly HashSet<string> CutOverCodes = new(StringComparer.Ordinal)
    {
        DiagnosticCode.ReservedWordDecreases,
    };

    private static bool RejectedOnlyAsAnOldForm(CompilationResult result) =>
        result.HasErrors && result.Diagnostics.Errors.All(d => CutOverCodes.Contains(d.Code));

    // ---- The rule table -------------------------------------------------------------------

    [Fact]
    public void EveryRule_NamesItsRow_AndHasBeforeAndAfterFixtures()
    {
        Assert.Equal(BreakingWindowRules.All.Count, BreakingWindowRules.All.Select(r => r.Id).Distinct().Count());
        foreach (var rule in BreakingWindowRules.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.Row), rule.Id);
            Assert.StartsWith("#", rule.Owner);
            foreach (var name in new[] { "before.calr.txt", "after.calr.txt", "unrelated-error-before.calr.txt", "unrelated-error-after.calr.txt" })
                Assert.True(File.Exists(Path.Combine(FixtureRoot, rule.Id, name)), $"{rule.Id} has no {name}");
            if (rule.Kind == BatchRuleKind.ReportOnly)
                Assert.True(File.Exists(Path.Combine(FixtureRoot, rule.Id, "sites.txt")), $"{rule.Id} has no sites.txt");
        }
        var directories = Directory.GetDirectories(FixtureRoot).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal(BreakingWindowRules.All.Select(r => r.Id).Order(StringComparer.Ordinal), directories);
    }

    // ---- The rule contract ----------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Rules))]
    public void Rule_RewritesBeforeToAfter_Deterministically(string id)
    {
        var before = Fixture(id, "before.calr.txt");
        var first = Run(before, [Rule(id)]);
        var second = Run(before, [Rule(id)]);
        Assert.Equal(Fixture(id, "after.calr.txt"), first.Text);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal(first.EditsByRule, second.EditsByRule);
        Assert.Equal(first.Sites, second.Sites);
        if (Rule(id).Kind == BatchRuleKind.ReportOnly)
        {
            Assert.Equal(BatchFileStatus.Unchanged, first.Status);
            Assert.Equal(before, first.Text);
        }
        else
        {
            Assert.Equal(BatchFileStatus.Rewritten, first.Status);
        }
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void Rule_IsIdempotent(string id)
    {
        var after = Fixture(id, "after.calr.txt");
        var result = Run(after, [Rule(id)]);
        Assert.Equal(BatchFileStatus.Unchanged, result.Status);
        Assert.Equal(0, result.Edits);
        Assert.Equal(after, result.Text);
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void Rule_KeepsGeneratedCSharp(string id)
    {
        var before = Program.Compile(Fixture(id, "before.calr.txt"), "fixture.calr", new CompilationOptions());
        var after = Program.Compile(Fixture(id, "after.calr.txt"), "fixture.calr", new CompilationOptions());
        if (RejectedOnlyAsAnOldForm(before))
        {
            // Since the cut-over the compiler rejects the old form, so only the migrated file
            // compiles. The C# equality was established on 0.30 source before the cut-over (#1806).
            Assert.False(after.HasErrors, string.Join("\n", after.Diagnostics.Errors));
            return;
        }
        if (before.HasErrors)
        {
            Assert.Equal(ErrorSignature(before), ErrorSignature(after));
            return;
        }
        Assert.False(after.HasErrors);
        Assert.False(Rule(id).ChangesGeneratedCode);
        Assert.Equal(BreakingWindowRewriter.MaskSourcePositions(before.GeneratedCode),
            BreakingWindowRewriter.MaskSourcePositions(after.GeneratedCode));
    }

    [Fact]
    public void ReserveDecreases_BeforeFixtureIsRejected_AndTheMigratedFixtureCompiles()
    {
        var before = Program.Compile(Fixture("reserve-decreases", "before.calr.txt"), "fixture.calr", new CompilationOptions());
        var after = Program.Compile(Fixture("reserve-decreases", "after.calr.txt"), "fixture.calr", new CompilationOptions());
        Assert.True(RejectedOnlyAsAnOldForm(before), string.Join("\n", before.Diagnostics.Errors));
        Assert.Contains(before.Diagnostics.Errors, d => d.Code == DiagnosticCode.ReservedWordDecreases
            && d.Message.Contains("'@decreases'", StringComparison.Ordinal));
        Assert.False(after.HasErrors, string.Join("\n", after.Diagnostics.Errors));
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void Rule_AppliesToAFileWithAnUnrelatedError_AndKeepsItsErrors(string id)
    {
        var before = Fixture(id, "unrelated-error-before.calr.txt");
        var result = Run(before, [Rule(id)]);
        Assert.Equal(Fixture(id, "unrelated-error-after.calr.txt"), result.Text);
        if (Rule(id).Kind == BatchRuleKind.Rewrite)
            Assert.True(result.Edits > 0);

        var old = Program.Compile(before, "fixture.calr", new CompilationOptions());
        var rewritten = Program.Compile(result.Text, "fixture.calr", new CompilationOptions());
        if (Rule(id).Kind == BatchRuleKind.Rewrite)
        {
            // Since the cut-over (#1803) the compiler rejects the old form while lexing, so the
            // unrelated error is visible only once the file is migrated, and it is kept.
            Assert.True(RejectedOnlyAsAnOldForm(old), string.Join("\n", old.Diagnostics.Errors));
            Assert.Contains(rewritten.Diagnostics.Errors, d => d.Code == DiagnosticCode.ForbiddenEffect);
            Assert.DoesNotContain(rewritten.Diagnostics.Errors, d => CutOverCodes.Contains(d.Code));
            return;
        }
        // A report-only rule edits nothing and still lists its sites. The unbound-old site is
        // itself an error since the cut-over; the namespace-default site is not.
        Assert.NotEmpty(result.Sites);
        Assert.Contains(old.Diagnostics.Errors, d => d.Code == (id == "old-in-postcondition"
            ? DiagnosticCode.UnboundOldInPostcondition : DiagnosticCode.ForbiddenEffect));
        Assert.Equal(ErrorSignature(old), ErrorSignature(rewritten));
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public async Task Rule_PreservesCommentsBlankLinesEncodingBomAndLineEndings(string id)
    {
        var before = Fixture(id, "before.calr.txt").ReplaceLineEndings("\r\n");
        var expected = Fixture(id, "after.calr.txt").ReplaceLineEndings("\r\n");
        var path = Path.Combine(_directory, "crlf-bom.calr");
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await File.WriteAllTextAsync(path, before, encoding);

        var exit = await MigrateAsync(_directory);
        Assert.Equal(0, exit);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Equal(encoding.GetPreamble().Concat(Encoding.UTF8.GetBytes(expected)), bytes);

        // Edits stay inside tokens: line count, blank lines and comment lines are unchanged.
        var beforeLines = before.Split("\r\n");
        var afterLines = expected.Split("\r\n");
        Assert.Equal(beforeLines.Length, afterLines.Length);
        for (var i = 0; i < beforeLines.Length; i++)
        {
            if (beforeLines[i].TrimStart().StartsWith("//", StringComparison.Ordinal) || beforeLines[i].Trim().Length == 0)
                Assert.Equal(beforeLines[i], afterLines[i]);
        }
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void Rule_StillMigratesBeforeFixture_WhenTheDefaultParserRejectsTheOldForm(string id)
    {
        var before = Fixture(id, "before.calr.txt");
        var rule = Rule(id);
        if (rule.ReservedWords.Count > 0)
            Assert.True(RejectedOnlyAsAnOldForm(Program.Compile(before, "fixture.calr", new CompilationOptions())));

        var result = Run(before, [rule]);
        Assert.Equal(Fixture(id, "after.calr.txt"), result.Text);
        Assert.Null(BatchReader.Default.ParseError(result.Text));
        if (rule.Kind == BatchRuleKind.ReportOnly)
        {
            Assert.NotEmpty(result.Sites);
            // The namespace-default rule lists sites whose contract changed; its fixture
            // already declares the new rows, so the compiler rejects nothing there.
            if (id == "old-in-postcondition")
                Assert.Contains(Program.Compile(before, "fixture.calr", new CompilationOptions()).Diagnostics.Errors,
                    d => d.Code == DiagnosticCode.UnboundOldInPostcondition);
        }
    }

    [Fact]
    public void CrossModuleOverloadRow_ListsCallsWhoseChargeGrew()
    {
        var before = Fixture("cross-module-overload-row", "before.calr.txt");
        var result = Run(before, [Rule("cross-module-overload-row")]);
        Assert.Equal(before, result.Text);
        Assert.Equal(0, result.Edits);
        var expected = Fixture("cross-module-overload-row", "sites.txt")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(expected, result.Sites.Select(s => $"{s.Line}:{s.Column}"));
        // Exact(int) selects the console-writing overload; 0.32 charged the bare name nothing.
        Assert.Contains("'Format'", result.Sites[0].Message, StringComparison.Ordinal);
        Assert.Contains("0.32: 'nothing'", result.Sites[0].Message, StringComparison.Ordinal);
        // Widened(short) matches no overload exactly, so every row is charged; 0.32 took the first.
        Assert.Contains("'Orders.Format'", result.Sites[1].Message, StringComparison.Ordinal);
        // Pure(string) selects the pure overload: nothing to report.
        Assert.DoesNotContain(result.Sites, s => s.Message.Contains("'Pure'", StringComparison.Ordinal));

        // Without the other module there is nothing to compare against.
        Assert.Empty(BreakingWindowRewriter.Rewrite(before, Path.Combine(_directory, "alone.calr"),
            [Rule("cross-module-overload-row")], new BatchOptions()).Sites);
    }

    [Fact]
    public void NamespaceDefaultUnknown_ListsTheSitesTheNewContractsCharge()
    {
        var before = Fixture("namespace-default-unknown", "before.calr.txt");
        var result = Run(before, BreakingWindowRules.Batches["0.33"]);
        Assert.Equal(before, result.Text);
        Assert.Equal(0, result.Edits);
        var expected = Fixture("namespace-default-unknown", "sites.txt")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(expected, result.Sites.Select(s => $"{s.Line}:{s.Column}"));
        Assert.Contains("Assembly.LoadFrom", result.Sites[0].Message, StringComparison.Ordinal);
        Assert.Contains("ThrowIfCancellationRequested", result.Sites[1].Message, StringComparison.Ordinal);
        // Thread.Sleep kept its 0.32 row and a pure CancellationToken read stays pure: not listed.
        Assert.DoesNotContain(result.Sites, s => s.Message.Contains("Thread.Sleep", StringComparison.Ordinal)
            || s.Message.Contains("IsCancellationRequested", StringComparison.Ordinal));
        var cancel = Run(Fixture("cancellation-source-cancel-unknown", "before.calr.txt"), BreakingWindowRules.Batches["0.33"]);
        Assert.Equal(Fixture("cancellation-source-cancel-unknown", "sites.txt")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            cancel.Sites.Select(s => $"{s.Line}:{s.Column}"));
        Assert.All(cancel.Sites, s => Assert.Equal("cancellation-source-cancel-unknown", s.RuleId));
        var helpers = Run(Fixture("exception-throw-helpers", "before.calr.txt"), BreakingWindowRules.Batches["0.33"]);
        Assert.Equal(Fixture("exception-throw-helpers", "sites.txt")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            helpers.Sites.Select(s => $"{s.Line}:{s.Column}"));
        Assert.All(helpers.Sites, s => Assert.Equal("exception-throw-helpers", s.RuleId));
        Assert.Equal(2, CliTestHarness.RunCli(_directory, "fix", _directory, "--migrate", "invalid").ExitCode);
        File.WriteAllText(Path.Combine(_directory, "a.calr"), before);
        var (exit, json, error) = CliTestHarness.RunCli(_directory, "fix", _directory, "--migrate", "0.33",
            "--dry-run", "--format", "json");
        Assert.True(exit == 0, error);
        Assert.Contains("namespace-default-unknown", json, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_directory, "a.calr")));
    }

    [Fact]
    public void BclAdditions_ReportsResolverCallbacksButNotUnchangedOptionReads()
    {
        var before = Fixture("bcl-additions-net11", "before.calr.txt");
        var result = Run(before, BreakingWindowRules.Batches["0.34"]);
        Assert.Equal(Fixture("bcl-additions-net11", "sites.txt").Trim(),
            string.Join("\n", result.Sites.Select(s => $"{s.Line}:{s.Column}")));
        Assert.Contains("JsonSerializerOptions.GetTypeInfo", Assert.Single(result.Sites).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OldInPostcondition_ListsEachSite_AndEditsNothing()
    {
        var before = Fixture("old-in-postcondition", "before.calr.txt");
        var result = Run(before, BreakingWindowRules.All);
        Assert.Equal(before, result.Text);
        Assert.Equal(0, result.Edits);
        var expected = Fixture("old-in-postcondition", "sites.txt")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(expected, result.Sites.Select(s => $"{s.Line}:{s.Column}"));
        Assert.All(result.Sites, s => Assert.Equal("old-in-postcondition", s.RuleId));
    }

    [Fact]
    public void OldInPostcondition_IgnoresLambdasMemberCallsAndBoundCalls()
    {
        const string source = """
            module OldElsewhere
              func old public (int:x) → int
                !
                return x

              func Apply public (int:x) → int
                !
                => (result == old(x))
                let Func<int,int>:f = (int:n) => old(n)
                return f(x)
            """;
        var site = Assert.Single(Run(source, [Rule("old-in-postcondition")]).Sites);
        Assert.Equal(8, site.Line);
        Assert.Contains("declares a name 'old'", site.Message);
    }

    [Theory]
    [InlineData("tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs/W5A-001-report-audit/calor/Report.calr")]
    [InlineData("tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs/W5C-001-catalog-cache/calor/Catalog.calr")]
    public void SeededDefectStarters_StillFailWithCalor0410_AfterTheBatch(string relative)
    {
        var source = File.ReadAllText(Path.Combine(CliTestHarness.FindRepoRoot(), relative));
        var result = Run(source, BreakingWindowRules.All);
        Assert.NotEqual(BatchFileStatus.Failed, result.Status);
        Assert.Contains(Program.Compile(result.Text, relative, new CompilationOptions()).Diagnostics.Errors,
            d => d.Code == DiagnosticCode.ForbiddenEffect);
    }

    // ---- Plain `calor fix --apply` never applies a batch rule -------------------------------

    [Theory]
    [MemberData(nameof(Rules))]
    public void SafeRepair_AppliesNoBatchRule(string id)
    {
        foreach (var name in new[] { "before.calr.txt", "unrelated-error-before.calr.txt" })
        {
            var before = Fixture(id, name);
            var compiled = Program.Compile(before, "fixture.calr", new CompilationOptions());
            Assert.DoesNotContain(compiled.Diagnostics.DiagnosticsWithFixes,
                d => d.Fix.IsSafeToApply && d.Fix.Edits.Any(e => e.NewText.Contains("@decreases", StringComparison.Ordinal)));
            var repaired = DiagnosticFixes.Repair(before, "fixture.calr", new CompilationOptions(), out _, out _);
            Assert.Equal(before, repaired);
        }
    }

    [Fact]
    public void FixApplyCli_LeavesBatchFormsUnchanged()
    {
        var path = Path.Combine(_directory, "before.calr");
        var before = Fixture("reserve-decreases", "before.calr.txt");
        File.WriteAllText(path, before);
        var (_, stdout, stderr) = CliTestHarness.RunCli(_directory, "fix", path, "--apply");
        // Since the cut-over (#1803) the old form is an error that plain fix does not repair.
        Assert.Contains("Calor0126", stdout + stderr);
        Assert.Equal(before, File.ReadAllText(path));
    }

    // ---- Rules that give an existing spelling a new meaning ---------------------------------

    /// <summary>
    /// Test-only rule: the bare word <c>meaning</c> is taken to mean something new, so the rule
    /// escapes it only in a file stated to be 0.30 source. A token <c>newform</c> exists only in
    /// newer source.
    /// </summary>
    private sealed class TestRemeaningRule : BatchRule
    {
        public override string Id => "test-remeaning";
        public override string Row => "test-only";
        public override string Owner => "#1806";
        public override bool GivesSpellingNewMeaning => true;

        public override IReadOnlyList<BatchEdit> Rewrite(BatchDocument document)
            => BreakingWindowRewriter.EscapeEdits(document, ["meaning"]);

        public override bool ContradictsOldSource(BatchDocument document)
            => document.Tokens.Any(t => t.Text == "newform");
    }

    private const string RemeaningSource = """
        module Remeaning
          func Get public (int:meaning) → int
            !
            return meaning + 1
        """;

    [Fact]
    public void RemeaningRule_EditsNothing_AndRefusesTheFile_WithoutTheStatement()
    {
        var result = Run(RemeaningSource, [new TestRemeaningRule()]);
        Assert.Equal(BatchFileStatus.Skipped, result.Status);
        Assert.Contains("cannot classify", result.Reason);
        Assert.Equal(RemeaningSource, result.Text);
    }

    [Fact]
    public void RemeaningRule_DoesNotRefuseAFileItCannotAffect()
    {
        var source = RemeaningSource.Replace("meaning", "value");
        var result = Run(source, [new TestRemeaningRule()]);
        Assert.Equal(BatchFileStatus.Unchanged, result.Status);
    }

    [Fact]
    public void RemeaningRule_RefusesAStatedFileItCannotClassify()
    {
        var source = RemeaningSource.Replace("return meaning + 1", "let int:newform = meaning\n    return newform");
        var result = Run(source, [new TestRemeaningRule()], new BatchOptions { StatedOldSource = true });
        Assert.Equal(BatchFileStatus.Skipped, result.Status);
        Assert.Contains("stated 0.30 source", result.Reason);
        Assert.Equal(source, result.Text);
    }

    [Fact]
    public void RemeaningRule_IsIdempotent_WithTheStatement()
    {
        var options = new BatchOptions { StatedOldSource = true };
        var first = Run(RemeaningSource, [new TestRemeaningRule()], options);
        Assert.Equal(BatchFileStatus.Rewritten, first.Status);
        Assert.Equal(2, first.Edits);
        var second = Run(first.Text, [new TestRemeaningRule()], options);
        Assert.Equal(BatchFileStatus.Unchanged, second.Status);
        Assert.Equal(first.Text, second.Text);
    }

    // ---- Batch mode -----------------------------------------------------------------------

    private async Task<int> MigrateAsync(string target, string? excludeFile = null, bool dryRun = false,
        bool json = false, IReadOnlyList<BatchRule>? rules = null, StringWriter? output = null)
        => await FixCommand.MigrateAsync(target, excludeFile, dryRun, json, rules ?? BreakingWindowRules.All,
            new BatchOptions(), output ?? new StringWriter(), new StringWriter());

    private string WriteBefore(string relative, string rule = "reserve-decreases")
    {
        var path = Path.Combine(_directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Fixture(rule, "before.calr.txt"));
        return path;
    }

    [Fact]
    public async Task BatchMode_Rewrites_ThenASecondRunReportsZeroEdits()
    {
        var a = WriteBefore("a.calr");
        var b = WriteBefore("nested/b.calr");

        Assert.Equal(0, await MigrateAsync(_directory));
        Assert.Equal(Fixture("reserve-decreases", "after.calr.txt"), File.ReadAllText(a));
        Assert.Equal(Fixture("reserve-decreases", "after.calr.txt"), File.ReadAllText(b));

        var output = new StringWriter();
        Assert.Equal(0, await MigrateAsync(_directory, json: true, output: output));
        var data = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("data");
        Assert.Equal(0, data.GetProperty("changedFiles").GetInt32());
        Assert.Equal(0, data.GetProperty("editsApplied").GetInt32());
    }

    [Fact]
    public async Task BatchMode_DryRun_WritesNothing_AndCountsPerRuleAndPerFile()
    {
        var a = WriteBefore("a.calr");
        var o = WriteBefore("o.calr", "old-in-postcondition");
        var bytesA = File.ReadAllBytes(a);
        var bytesO = File.ReadAllBytes(o);

        var output = new StringWriter();
        Assert.Equal(0, await MigrateAsync(_directory, dryRun: true, json: true, output: output));
        Assert.Equal(bytesA, File.ReadAllBytes(a));
        Assert.Equal(bytesO, File.ReadAllBytes(o));

        var data = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("data");
        Assert.True(data.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, data.GetProperty("changedFiles").GetInt32());
        var expectedEdits = Run(Fixture("reserve-decreases", "before.calr.txt"), BreakingWindowRules.All).Edits;
        var rules = data.GetProperty("rules").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        Assert.Equal(expectedEdits, rules["reserve-decreases"].GetProperty("edits").GetInt32());
        Assert.Equal(1, rules["old-in-postcondition"].GetProperty("sites").GetInt32());
        var file = Assert.Single(data.GetProperty("files").EnumerateArray());
        Assert.Equal("a.calr", file.GetProperty("path").GetString());
        Assert.Equal(expectedEdits, file.GetProperty("edits").GetProperty("reserve-decreases").GetInt32());
        var report = Assert.Single(data.GetProperty("reports").EnumerateArray());
        Assert.Equal("o.calr", report.GetProperty("path").GetString());
    }

    [Fact]
    public async Task BatchMode_ExcludedAndLegacyPaths_AreByteIdentical_AndListedWithTheirReason()
    {
        var excludedFile = WriteBefore("keep/one.calr");
        var excludedDirectory = WriteBefore("frozen/deep/two.calr");
        var legacy = WriteBefore("legacy/three.calr");
        var migrated = WriteBefore("work/four.calr");
        File.WriteAllText(Path.Combine(_directory, "exclude.txt"), "# kept as evidence\nkeep/one.calr\n\nfrozen/\n");
        var registry = Path.Combine(_directory, FixCommand.LegacyDialectRegistry);
        Directory.CreateDirectory(Path.GetDirectoryName(registry)!);
        File.WriteAllText(registry, """
            {
              "originalPaths": [],
              "legacyDialects": [
                { "dialect": "0.30", "class": "frozen-evidence", "reason": "test", "paths": ["legacy/three.calr"] }
              ]
            }
            """);
        var before = File.ReadAllBytes(excludedFile);

        var output = new StringWriter();
        Assert.Equal(0, await MigrateAsync(_directory, Path.Combine(_directory, "exclude.txt"), output: output));
        Assert.Equal(before, File.ReadAllBytes(excludedFile));
        Assert.Equal(before, File.ReadAllBytes(excludedDirectory));
        Assert.Equal(before, File.ReadAllBytes(legacy));
        Assert.Equal(Fixture("reserve-decreases", "after.calr.txt"), File.ReadAllText(migrated));

        var text = output.ToString();
        Assert.Contains("skip keep/one.calr: excluded by exclude.txt", text);
        Assert.Contains("skip frozen/deep/two.calr: excluded by exclude.txt", text);
        Assert.Contains("skip legacy/three.calr: legacy-dialect allowlist (frozen-evidence, 0.30)", text);
    }

    [Fact]
    public async Task BatchMode_NeverWritesAFileThatFailsToParse()
    {
        var path = Path.Combine(_directory, "broken.calr");
        var source = Fixture("reserve-decreases", "before.calr.txt") + "\n  func (\n";
        File.WriteAllText(path, source);
        var output = new StringWriter();
        Assert.Equal(0, await MigrateAsync(_directory, output: output));
        Assert.Equal(source, File.ReadAllText(path));
        Assert.Contains("skip broken.calr: fails to parse before the rewrite", output.ToString());
    }

    /// <summary>Test-only rule that never reaches a fixed point.</summary>
    private sealed class DivergingRule : BatchRule
    {
        public override string Id => "test-diverging";
        public override string Row => "test-only";
        public override string Owner => "#1806";

        public override IReadOnlyList<BatchEdit> Rewrite(BatchDocument document)
            => [new BatchEdit(document.Source.Length, 0, "\n")];
    }

    [Fact]
    public async Task BatchMode_FailsNamingTheFile_WithoutAFixedPoint()
    {
        var path = WriteBefore("loop.calr");
        var before = File.ReadAllBytes(path);
        var output = new StringWriter();
        var exit = await FixCommand.MigrateAsync(_directory, null, false, json: true, [new DivergingRule()],
            new BatchOptions(), output, new StringWriter());
        Assert.Equal(1, exit);
        Assert.Equal(before, File.ReadAllBytes(path));
        var diagnostic = Assert.Single(JsonDocument.Parse(output.ToString()).RootElement.GetProperty("diagnostics").EnumerateArray());
        Assert.Contains("no fixed point", diagnostic.GetProperty("message").GetString());
        Assert.Contains("loop.calr", diagnostic.GetRawText());
    }

    [Fact]
    public async Task EmptyRuleTable_ChangesNothing()
    {
        var path = WriteBefore("a.calr");
        var before = File.ReadAllBytes(path);
        Assert.Equal(0, await MigrateAsync(_directory, rules: []));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // ---- Text mode ------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Rules))]
    public async Task TextMode_WritesTheRewrittenModule(string id)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await FixCommand.MigrateTextAsync(new StringReader(Fixture(id, "before.calr.txt")), output, error,
            BreakingWindowRules.All, new BatchOptions());
        Assert.Equal(0, exit);
        Assert.Equal(Fixture(id, "after.calr.txt"), output.ToString());
    }

    [Fact]
    public async Task TextMode_WritesNothing_ForAModuleItRefuses()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await FixCommand.MigrateTextAsync(new StringReader("module Broken\n  func (\n"), output, error,
            BreakingWindowRules.All, new BatchOptions());
        Assert.Equal(1, exit);
        Assert.Equal("", output.ToString());
        Assert.Contains("fails to parse", error.ToString());
    }

    // ---- The command line -----------------------------------------------------------------

    [Fact]
    public void Cli_MigratesADirectory_AndRejectsMisuse()
    {
        var path = WriteBefore("a.calr");
        var (dryExit, dryJson, dryErr) = CliTestHarness.RunCli(_directory, "fix", _directory, "--migrate", "0.32", "--dry-run", "--format", "json");
        Assert.True(dryExit == 0, dryErr);
        Assert.Equal(1, JsonDocument.Parse(dryJson).RootElement.GetProperty("data").GetProperty("changedFiles").GetInt32());
        Assert.Equal(Fixture("reserve-decreases", "before.calr.txt"), File.ReadAllText(path));

        var (exit, _, err) = CliTestHarness.RunCli(_directory, "fix", _directory, "--migrate", "0.32");
        Assert.True(exit == 0, err);
        Assert.Equal(Fixture("reserve-decreases", "after.calr.txt"), File.ReadAllText(path));

        Assert.Equal(2, CliTestHarness.RunCli(_directory, "fix", _directory, "--migrate", "0.32", "--apply").ExitCode);
        Assert.Equal(2, CliTestHarness.RunCli(_directory, "fix", _directory, "--migrate", "0.31").ExitCode);
        Assert.Equal(2, CliTestHarness.RunCli(_directory, "fix", _directory, "--stdin").ExitCode);
        Assert.Equal(2, CliTestHarness.RunCli(_directory, "fix", _directory, "--migrate", "0.32", "--from", "0.29").ExitCode);
    }

    private static List<string> ErrorSignature(CompilationResult result)
        => result.Diagnostics.Errors.Select(d => $"{d.Code}: {d.Message}").Order(StringComparer.Ordinal).ToList();
}
