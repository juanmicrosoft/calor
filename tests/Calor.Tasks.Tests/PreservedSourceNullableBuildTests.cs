using System.Diagnostics;
using System.Security;
using Calor.Compiler.Tests;
using Xunit;
using Xunit.Abstractions;

namespace Calor.Tasks.Tests;

/// <summary>
/// #1782: the migrated project builds through Sdk.targets with <c>Nullable</c> enabled and
/// warnings as errors when files are preserved originals (whole-file and whole-unit) that
/// use <c>?</c>.
/// </summary>
[Xunit.Collection(ProcessStateCollection.Name)]
public sealed class PreservedSourceNullableBuildTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"calor-1782-{Guid.NewGuid():N}");

    [Fact]
    public async Task MigratedProjectWithWholeFileOriginal_BuildsUnderEnabledNullable()
    {
        var report = await PreservedSourceNullableFixture.WriteAndMigrateAsync(_directory);
        Assert.Equal(PreservedSourceNullableFixture.SourceFileNames.Length, report.FileResults.Count);
        var outputs = report.FileResults
            .Select(result => Assert.IsType<string>(result.OutputPath))
            .ToList();
        Assert.All(outputs, path => Assert.True(File.Exists(path), path));
        Assert.Contains(
            report.FileResults,
            result => Path.GetFileName(result.SourcePath) == PreservedSourceNullableFixture.PreservedFileName
                && result.Losses.Any(loss => loss.Feature == "whole-file-preservation"));

        var targets = Path.Combine(CliTestHarness.FindRepoRoot(), "src/Calor.Sdk/Sdk/Sdk.targets");
        var properties =
            $"    <CalorTasksAssembly>{SecurityElement.Escape(typeof(CompileCalor).Assembly.Location)}</CalorTasksAssembly>\n" +
            "    <CalorSdkImportRuntime>false</CalorSdkImportRuntime>\n";
        var items =
            "  <ItemGroup>\n" +
            $"    <Compile Remove=\"{string.Join(';', PreservedSourceNullableFixture.SourceFileNames)}\" />\n" +
            string.Concat(outputs.Select(path =>
                $"    <CalorCompile Include=\"{SecurityElement.Escape(Path.GetRelativePath(_directory, path))}\" />\n")) +
            "  </ItemGroup>\n" +
            $"  <Import Project=\"{SecurityElement.Escape(targets)}\" />\n";
        var project = Path.Combine(_directory, PreservedSourceNullableFixture.ProjectFileName);
        File.WriteAllText(project, PreservedSourceNullableFixture.ProjectXml(properties, items));

        var (exitCode, text) = await Build(project);
        output.WriteLine(text);
        Assert.True(exitCode == 0, text);
        Assert.DoesNotContain("CS8669", text, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Text)> Build(string project)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var argument in new[] { "build", project, "--nologo", "--verbosity", "quiet", "-nodeReuse:false", "-p:UseSharedCompilation=false" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await stdout + await stderr);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
