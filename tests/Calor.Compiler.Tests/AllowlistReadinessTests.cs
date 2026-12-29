using System.Security.Cryptography;
using System.Text.Json;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Commands;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using Xunit.Abstractions;

namespace Calor.Compiler.Tests;

public sealed class AllowlistReadinessTests(ITestOutputHelper output)
{
    private static readonly string Root = CliTestHarness.FindRepoRoot();
    private static readonly string Utility = Path.Combine(Root, "tools", "calor-allowlist-audit");
    private static readonly string Scripts = Path.Combine(Root, "scripts");

    [Fact]
    public async Task InstalledComponent_PassesFrozenAcceptance()
    {
        var requested = Environment.GetEnvironmentVariable("ALLOWLIST_AUDIT_DLL");
        var dll = requested is null
            ? await Build(Utility, "calor-allowlist-audit.dll")
            : Path.GetFullPath(requested, Root);
        var log = await Acceptance(dll, 0);
        Assert.EndsWith("OK", log.TrimEnd());
    }

    [Fact]
    public Task KnownInvalid_SuccessOnFindingsIsRejected() =>
        RejectVariant("return 1", "return 0", "test_stale", "1 entries, 1 finding(s)", 23);

    [Fact]
    public Task SemanticRegression_LostDuplicateCheckIsRejected() =>
        RejectVariant("if seen.Contains(entry)", "if false", "test_duplicate", "2 entries, 0 finding(s)", 6);

    private async Task RejectVariant(string original, string replacement, string witness, string summary, int failures)
    {
        var source = File.ReadAllText(Path.Combine(Utility, "allowlist-audit.calr"));
        var index = source.IndexOf(original, StringComparison.Ordinal);
        Assert.True(index >= 0 && index == source.LastIndexOf(original, StringComparison.Ordinal));
        var variant = source.Remove(index, original.Length).Insert(index, replacement);
        var compiled = Program.Compile(variant, "variant.calr.txt");
        Assert.False(compiled.HasErrors, string.Join("\n", compiled.Diagnostics));
        var directory = Directory.CreateTempSubdirectory("allowlist-variant-");
        try
        {
            var dll = Path.Combine(directory.FullName, "variant.dll");
            var compilation = CSharpCompilation.Create("variant",
                [CSharpSyntaxTree.ParseText(compiled.GeneratedCode)], GeneratedCSharpCompiler.References,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication));
            var emission = compilation.Emit(dll);
            Assert.True(emission.Success, string.Join("\n", emission.Diagnostics));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Calor.Compiler.Tests.runtimeconfig.json"),
                Path.ChangeExtension(dll, "runtimeconfig.json"));
            File.Copy(typeof(Calor.Runtime.ContractViolationException).Assembly.Location,
                Path.Combine(directory.FullName, "Calor.Runtime.dll"));

            var log = await Acceptance(dll, 1);
            var failure = Assert.Single(log.Split("FAIL: "),
                block => block.StartsWith($"{witness} (__main__.RegressionBehaviorTests", StringComparison.Ordinal));
            Assert.Contains("AssertionError: 0 != 1", failure);
            Assert.Contains($"allowlist-audit: {summary}", failure);
            Assert.EndsWith($"FAILED (failures={failures})", log.TrimEnd());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private async Task<string> Acceptance(string dll, int expectedExit)
    {
        Assert.True(File.Exists(dll), $"Missing requested allowlist audit: {dll}");
        var script = Path.Combine(Scripts, "test_allowlist_audit.py");
        Assert.Equal("101e731a5988072978f4b3a9e2955d314510a43cbfca8540172edea4575d2c61",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(script))));
        output.WriteLine($"{dll}: {Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(dll)))}");
        // Set the override only in the child, never in the shared xUnit host.
        const string launch = """
            import os, runpy, sys
            os.environ['ALLOWLIST_AUDIT_DLL'] = sys.argv.pop()
            runpy.run_path(sys.argv.pop(), run_name='__main__')
            """;
        var log = await Run("python3", ["-c", launch, script, dll], Root, expectedExit);
        Assert.Contains("Ran 28 tests in ", log);
        return log;
    }

    [Fact]
    public async Task Inventory_RefusesDistributionWithoutNativeSolver()
    {
        var host = await Build(Path.Combine(Root, "tools", "Calor.ProofInventory"), "Calor.ProofInventory.dll");
        var directory = Directory.CreateTempSubdirectory("allowlist-no-solver-");
        try
        {
            // Copy the managed distribution, omitting both runtimes/ and root native assets.
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(host)!))
            {
                if (!Path.GetFileName(file).StartsWith("libz3.", StringComparison.OrdinalIgnoreCase))
                    File.Copy(file, Path.Combine(directory.FullName, Path.GetFileName(file)));
            }
            var log = await Run("dotnet", [Path.GetFileName(host), Path.Combine(Utility, "allowlist-audit.calr")],
                directory.FullName, 1);
            using var report = JsonDocument.Parse(log);
            Assert.False(report.RootElement.GetProperty("complete").GetBoolean());
            Assert.Contains(report.RootElement.GetProperty("errors").EnumerateArray(),
                error => error.GetString() == "Required local Z3 native asset or solver unavailable.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task EvidenceShapeFixtures_RejectMissingStaleAndInvalidHarnessResults()
    {
        const string suite = "test_evidence_readiness.ReadinessTests.";
        var log = await Run("python3", ["-m", "unittest", "-v",
            suite + "test_missing_and_malformed_results_fail_explicitly",
            suite + "test_stale_candidate_revision_compiler_and_test_identity_fail",
            suite + "test_unavailable_solver_and_invalid_harness_are_not_findings"], Scripts, 0);
        Assert.Contains("Ran 3 tests in ", log);
        Assert.EndsWith("OK", log.TrimEnd());
    }

    private async Task<string> Build(string project, string assembly)
    {
        await Run("dotnet", ["build", project, "-c", "Release", "--disable-build-servers",
            "-p:RestoreLockedMode=true", "-v:q"], Root, 0);
        return Path.Combine(project, "bin", "Release", "net10.0", assembly);
    }

    private async Task<string> Run(string command, string[] args, string cwd, int expectedExit)
    {
        var result = await ExecutionWorkspace.CaptureProcessAsync(command, args, cwd,
            TimeSpan.FromMinutes(5), CancellationToken.None);
        output.WriteLine($"{command} {string.Join(' ', args)}: exit {result.ExitCode}, timeout={result.TimedOut}");
        output.WriteLine(result.Output);
        Assert.False(result.TimedOut, result.Output);
        Assert.True(result.ExitCode == expectedExit, result.Output);
        return result.Output;
    }
}
