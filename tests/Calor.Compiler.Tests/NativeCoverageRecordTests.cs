using Calor.Compiler.Migration;
using Xunit;

namespace Calor.Compiler.Tests;

public class NativeCoverageRecordTests
{
    [Fact]
    public void RegistryTableAgreesWithCurrentSupport()
    {
        var path = Path.Combine(CliTestHarness.FindRepoRoot(), "docs", "plans", "0.34-native-coverage.md");
        var registry = FeatureSupport.GetAllFeatures().ToDictionary(f => f.Name, f => f.Support);
        Assert.Empty(FindErrors(File.ReadLines(path), registry));
    }

    [Theory]
    [InlineData("", SupportLevel.NotSupported, "missing row")]
    [InlineData("native", SupportLevel.NotSupported, "native but NotSupported")]
    [InlineData("preserved", SupportLevel.Partial, "preserved but Partial")]
    public void RejectsInconsistentRows(string outcome, SupportLevel support, string error)
    {
        var lines = new List<string>
        {
            "## Registry table",
            "| Entry | Owner issue | Occurrences | Outcome | Reason kind | Evidence |",
            "|---|---|---|---|---|---|",
            "| `checked-block` | #1655 | 0/1/1 S | open | — | Pending demotion. |"
        };
        if (outcome.Length > 0)
            lines.Add($"| `example` | #1850 | 0/0/0 S | {outcome} | zero-in-corpus | Example. |");
        lines.Add("## Family shapes");
        lines.Add("| `example` | #1654 | 0/0/0 S | open | — | Not a registry row. |");

        var registry = new Dictionary<string, SupportLevel>
        {
            ["checked-block"] = SupportLevel.Full,
            ["example"] = support
        };
        Assert.Equal($"example: {error}", Assert.Single(FindErrors(lines, registry)));
    }

    private static IEnumerable<string> FindErrors(IEnumerable<string> lines,
        IReadOnlyDictionary<string, SupportLevel> registry)
    {
        var rows = lines.SkipWhile(line => line != "## Registry table").Skip(1)
            .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal))
            .Where(line => line.StartsWith('|'))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries));
        var seen = new HashSet<string>();
        foreach (var cells in rows)
        {
            if (cells[1] == "Entry" || cells[1].StartsWith("---", StringComparison.Ordinal))
                continue;

            var key = cells[1].Trim('`');
            if (!seen.Add(key))
                yield return $"{key}: duplicate row";
            if (!registry.TryGetValue(key, out var support))
                yield return $"{key}: unknown registry entry";
            else if (cells.Length < 5 || cells[4] is not ("open" or "convert" or "preserved" or "native"))
                yield return $"{key}: missing or invalid outcome";
            else if (cells[4] == "preserved" && support != SupportLevel.NotSupported)
                yield return $"{key}: preserved but {support}";
            else if (cells[4] == "native" && support is not (SupportLevel.Full or SupportLevel.Partial))
                yield return $"{key}: native but {support}";
        }

        foreach (var (key, support) in registry)
            if ((support == SupportLevel.NotSupported || key == "checked-block") && !seen.Contains(key))
                yield return $"{key}: missing row";
    }
}
