using Xunit;

namespace Calor.Compiler.Tests;

public sealed class FirstRunHelpTests
{
    [Fact]
    public void RootListsFirstRunCommandsFirst()
    {
        var (exit, output, _) = CliTestHarness.RunCli(CliTestHarness.FindRepoRoot(), "--help");
        Assert.Equal(0, exit);
        var commands = output.Split("Commands:").Last().Split('\n')
            .Where(line => line.StartsWith("  ") && !line.StartsWith("   "))
            .Select(line => line.Trim().Split(' ')[0]);
        Assert.Equal("convert migrate ids classify-change verify init format rename index query lint analyze, " +
            "analyze-convertibility hook fix effects import review-packet lsp mcp primer run test check watch",
            string.Join(' ', commands));
    }

    [Theory]
    [InlineData("benchmark", "--quick --cs tests/FirstRun/Before/Eligibility.cs --calor samples/FizzBuzz/fizzbuzz.calr", "Token Economics")]
    [InlineData("evaluation", "registry --query stale-holds", "\"stale\"")]
    [InlineData("self-test", "--scenario 01_hello_world", "1/1 passed")]
    [InlineData("self-check", "docs --root missing-first-run-root", "Calor1326", 1)]
    [InlineData("coverage", "tests/FirstRun/Before/Eligibility.cs", "\"coverage\"")]
    [InlineData("feature-check", "--list", "\"feature-check\"")]
    public void HiddenCommandStillRunsAndPrintsHelp(string name, string arguments, string marker, int expected = 0)
    {
        var root = CliTestHarness.FindRepoRoot();
        var (helpExit, help, _) = CliTestHarness.RunCli(root, name, "--help");
        Assert.Equal(0, helpExit);
        Assert.Contains($"calor {name} ", help);
        var (exit, output, error) = CliTestHarness.RunCli(root, [name, .. arguments.Split(' ')]);
        Assert.Equal(expected, exit);
        Assert.Contains(marker, output + error);
    }
}
