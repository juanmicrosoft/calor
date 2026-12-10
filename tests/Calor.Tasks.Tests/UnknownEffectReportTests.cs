using System.Text.Json.Nodes;
using Microsoft.Build.Utilities;
using Xunit;

namespace Calor.Tasks.Tests;

/// <summary>
/// #1802 part 1: <c>CalorUnknownEffectReport</c> writes one unknown-effect record per source
/// file, from a fresh compile with effect checking on and the strict policy, whatever the
/// build's own effect settings are.
/// </summary>
[Xunit.Collection(ProcessStateCollection.Name)]
public sealed class UnknownEffectReportTests : IDisposable
{
    private const string Measured = """
        module Measured
          func Make public () → int
            ! unknown
            let System.Version:first = new System.Version()
            return 0

        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "calor-unknown-report-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void ReportDirectory_WritesARecordPerFile_EvenWhenTheBuildDisablesEffectsOrWasCached()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var reports = Path.Combine(_root, "reports");
        File.WriteAllText(Path.Combine(project, "Measured.calr"), Measured);
        Directory.CreateDirectory(Path.Combine(project, "sub"));
        File.WriteAllText(Path.Combine(project, "sub", "Broken.calr"), "module Broken\n  func (\n");

        CompileCalor Task(string reportDirectory) => new()
        {
            BuildEngine = new TestBuildEngine(),
            SourceFiles = new[] { "Measured.calr", "sub/Broken.calr" }
                .Select(path => (Microsoft.Build.Framework.ITaskItem)new TaskItem(Path.Combine(project, path)))
                .ToArray(),
            OutputDirectory = Path.Combine(_root, "obj"),
            ProjectDirectory = project,
            EnforceEffects = false,
            PermissiveEffects = true,
            UnknownEffectReportDirectory = reportDirectory,
        };

        Task(string.Empty).Execute();
        Assert.False(Directory.Exists(reports));
        Task(reports).Execute();
        // A warm build would skip the unchanged file; a recording build compiles it again.
        Directory.Delete(reports, recursive: true);
        Task(reports).Execute();

        var measured = JsonNode.Parse(File.ReadAllText(Path.Combine(reports, "Measured.calr.unknown-effects.json")))!;
        Assert.True((bool)measured["measured"]!);
        Assert.Equal("Measured.calr", (string)measured["source"]!);
        Assert.Equal(1, (int)measured["callables"]!["declares_unknown"]!);
        Assert.Equal(1, (int)measured["sites"]!["charged_unknown"]!);

        var broken = JsonNode.Parse(File.ReadAllText(
            Path.Combine(reports, "sub", "Broken.calr.unknown-effects.json")))!;
        Assert.False((bool)broken["measured"]!);
        Assert.StartsWith("compile stopped before the effect pass at Calor", (string)broken["reason"]!);
    }
}
