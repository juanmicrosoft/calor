using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Calor.Compiler.Commands;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Mcp;
using Calor.Compiler.Mcp.Tools;
using Calor.Compiler.SelfCheck;
using Calor.Compiler.Verification;
using Xunit;

namespace Calor.Compiler.Tests;

public sealed class ValidationLoopTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"calor-loop-tests-{Guid.NewGuid():N}");

    public ValidationLoopTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string SourcePath => Path.Combine(_directory, "math.calr");

    private void WriteFixture(bool failing = false, string? contract = null, string? testBody = null)
    {
        File.WriteAllText(SourcePath, $$"""
            module MathUtil MathUtil block
              func Add (int:a, int:b) → int
                !
                {{contract ?? ""}}
                return (a + {{(failing ? "(b + 1)" : "b")}})
            """);
        Directory.CreateDirectory(Path.Combine(_directory, "tests"));
        File.WriteAllText(Path.Combine(_directory, "tests", "MathTests.cs"), $$"""
            using Xunit;
            public sealed class MathTests
            {
                [Fact]
                public void Sum()
                {
                    {{testBody ?? "Assert.Equal(5, MathUtil.MathUtilModule.Add(2, 3));"}}
                }
            }
            """);
    }

    private async Task<JsonElement> RunAsync(bool mcp, int timeout = 600)
    {
        if (mcp)
        {
            var arguments = JsonSerializer.SerializeToElement(new { action = "loop", path = _directory, timeoutSeconds = timeout });
            // Go through the protocol dispatcher, not only the tool implementation.
            var response = await new McpMessageHandler().HandleRequestAsync(new JsonRpcRequest
            {
                Id = JsonSerializer.SerializeToElement(1),
                Method = "tools/call",
                Params = JsonSerializer.SerializeToElement(new { name = "calor_check", arguments })
            });
            Assert.NotNull(response);
            Assert.Null(response.Error);
            var result = Assert.IsType<McpToolResult>(response.Result);
            var data = JsonDocument.Parse(result.Content[0].Text!).RootElement.Clone();
            Assert.Equal(!data.GetProperty("success").GetBoolean(), result.IsError);
            return data;
        }

        var cli = CliTestHarness.RunCli(_directory, "check", _directory, "--format", "json", "--timeout", timeout.ToString());
        var json = JsonDocument.Parse(cli.StdOut).RootElement.Clone();
        Assert.Equal(json.GetProperty("exitCode").GetInt32(), cli.ExitCode);
        return json;
    }

    private static JsonElement Stage(JsonElement output, string name)
        => Assert.Single(output.GetProperty("stages").EnumerateArray(), s => s.GetProperty("name").GetString() == name);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Passing_BuildsTestsAndProvesContracts_WithoutSuccessNoise(bool mcp)
    {
        WriteFixture();
        File.AppendAllText(SourcePath, """

              func Identity (int:x) → int
                !
                => (result == x)
                return x
            """);
        var before = File.ReadAllBytes(SourcePath);
        var result = await RunAsync(mcp);
        Assert.True(result.GetProperty("success").GetBoolean(), result.ToString());
        Assert.Empty(result.GetProperty("failures").EnumerateArray());
        Assert.Equal(1, result.GetProperty("testsRun").GetInt32());
        Assert.Equal(1, result.GetProperty("contractsChecked").GetInt32());
        Assert.All(result.GetProperty("stages").EnumerateArray(), s => Assert.Equal("passed", s.GetProperty("status").GetString()));
        // #1818: compile (which includes verification), build and test carry their own wall time.
        foreach (var name in new[] { "compile", "build", "test" })
            Assert.True(Stage(result, name).GetProperty("durationMs").GetInt64() >= 0, name);
        Assert.False(Stage(result, "verify").TryGetProperty("durationMs", out _));
        Assert.True(Stage(result, "build").GetProperty("durationMs").GetInt64() > 0);
        Assert.Equal(before, File.ReadAllBytes(SourcePath));
        Assert.Equal(new[] { ".calor", "math.calr", "tests" }, Directory.GetFileSystemEntries(_directory).Select(Path.GetFileName).Order().ToArray());
        Assert.True(File.Exists(Path.Combine(_directory, ".calor", "ids.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestProjectBuildError_ReportsBuildStage(bool mcp)
    {
        WriteFixture(testBody: "ThisIsNotValidCSharp;");
        var result = await RunAsync(mcp);
        Assert.Equal("failed", Stage(result, "build").GetProperty("status").GetString());
        Assert.Equal("skipped", Stage(result, "test").GetProperty("status").GetString());
        Assert.True(Stage(result, "build").TryGetProperty("durationMs", out _));
        Assert.False(Stage(result, "test").TryGetProperty("durationMs", out _));
        Assert.Contains("error CS", result.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailingTest_ReturnsOnlyFailingTestDetails(bool mcp)
    {
        WriteFixture(failing: true);
        var result = await RunAsync(mcp);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("passed", Stage(result, "build").GetProperty("status").GetString());
        Assert.Equal("failed", Stage(result, "test").GetProperty("status").GetString());
        var failure = Assert.Single(result.GetProperty("failures").EnumerateArray());
        Assert.Equal("test", failure.GetProperty("stage").GetString());
        Assert.Contains("MathTests.Sum", failure.GetProperty("message").GetString());
        Assert.Contains("Assert.Equal", failure.GetProperty("message").GetString());
        Assert.DoesNotContain("Build succeeded", result.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoTestFiles_ReturnsDistinctExitThree(bool mcp)
    {
        WriteFixture();
        File.Delete(Path.Combine(_directory, "tests", "MathTests.cs"));
        var result = await RunAsync(mcp);
        Assert.Equal(3, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("passed", Stage(result, "build").GetProperty("status").GetString());
        Assert.Equal("no_tests", Stage(result, "test").GetProperty("status").GetString());
        var message = Assert.Single(result.GetProperty("failures").EnumerateArray()).GetProperty("message").GetString();
        Assert.Contains("tests/*.cs", message);
        Assert.Contains("tests/*.calr", message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoTests_MessageNamesTestFile_HookAllowsIt_AndLoopThenPasses(bool mcp)
    {
        WriteFixture();
        var testPath = Path.Combine(_directory, "tests", "MathTests.cs");
        var testSource = File.ReadAllText(testPath);
        File.Delete(testPath);

        var empty = await RunAsync(mcp);
        Assert.Equal(3, empty.GetProperty("exitCode").GetInt32());
        var message = Assert.Single(empty.GetProperty("failures").EnumerateArray()).GetProperty("message").GetString();
        Assert.Contains("tests/<Name>Tests.cs", message);
        Assert.Contains("GlobalModule", message);
        Assert.Contains("<last segment of N>Module", message);

        var hookInput = JsonSerializer.Serialize(new { file_path = testPath });
        Assert.Equal(0, HookCommand.ValidateWriteWithReason(hookInput).ExitCode);

        File.WriteAllText(testPath, testSource);
        var passing = await RunAsync(mcp);
        Assert.Equal(0, passing.GetProperty("exitCode").GetInt32());
        Assert.True(passing.GetProperty("testsRun").GetInt32() >= 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoDiscoveredTests_IsNotRunnerSuccess(bool mcp)
    {
        WriteFixture();
        File.WriteAllText(Path.Combine(_directory, "tests", "MathTests.cs"), "public sealed class NotATest {}");
        var result = await RunAsync(mcp);
        Assert.Equal(3, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("no_tests", Stage(result, "test").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkippedTest_IsNotReportedAsExecutedOrPassed(bool mcp)
    {
        WriteFixture();
        var testPath = Path.Combine(_directory, "tests", "MathTests.cs");
        File.WriteAllText(testPath, File.ReadAllText(testPath).Replace("[Fact]", "[Fact(Skip = \"not executed\")]"));
        var result = await RunAsync(mcp);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal(0, result.GetProperty("testsRun").GetInt32());
        Assert.Equal("failed", Stage(result, "test").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefutedContract_ReportsCounterexampleEvenWhenTestsPass(bool mcp)
    {
        WriteFixture(contract: "=> (result > a)");
        var result = await RunAsync(mcp);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("failed", Stage(result, "verify").GetProperty("status").GetString());
        Assert.Equal("passed", Stage(result, "test").GetProperty("status").GetString());
        var verification = result.GetProperty("failures").EnumerateArray()
            .First(f => f.GetProperty("stage").GetString() == "verify").GetProperty("diagnostic").GetProperty("verification");
        Assert.Equal("refuted", verification.GetProperty("status").GetString());
        Assert.NotEmpty(verification.GetProperty("counterexample").GetProperty("bindings").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssumedContract_RemainsNonProvenWithAssumptions(bool mcp)
    {
        WriteFixture(contract: "=> (result == (a + b))");
        var result = await RunAsync(mcp);
        Assert.False(result.GetProperty("success").GetBoolean());
        var proof = result.GetProperty("failures").EnumerateArray()
            .First(f => f.GetProperty("stage").GetString() == "verify").GetProperty("diagnostic").GetProperty("verification");
        Assert.Equal("assumed", proof.GetProperty("status").GetString());
        Assert.NotEmpty(proof.GetProperty("assumptions").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedAndVacuousContracts_RemainFailures(bool mcp)
    {
        WriteFixture();
        File.AppendAllText(SourcePath, """

              func FloatIdentity (double:x) → double
                !
                => (result >= 0.0)
                return x

              func Vacuous (int:x | ((# > 0) && (# < 0))) → int
                !
                => (result == x)
                return x
            """);
        var result = await RunAsync(mcp);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("passed", Stage(result, "test").GetProperty("status").GetString());
        var proofs = result.GetProperty("failures").EnumerateArray()
            .Where(f => f.GetProperty("stage").GetString() == "verify")
            .Select(f => f.GetProperty("diagnostic").GetProperty("verification")).ToList();
        Assert.Contains(proofs, p => p.GetProperty("status").GetString() == "unsupported");
        Assert.Contains(proofs, p => p.GetProperty("status").GetString() == "proven"
            && p.TryGetProperty("vacuous", out var vacuous) && vacuous.GetBoolean());
    }

    private string CreateDistributionWithoutZ3()
    {
        var distribution = Path.Combine(_directory, "distribution");
        Directory.CreateDirectory(distribution);
        var originalAssembly = typeof(Program).Assembly.Location;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(originalAssembly)!))
        {
            if (Path.GetFileName(file).StartsWith("libz3", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(distribution, Path.GetFileName(file)));
        }
        return Path.Combine(distribution, Path.GetFileName(originalAssembly));
    }

    [Fact]
    public async Task MissingZ3_LintReportsSkippedCheckInsteadOfTriviality()
    {
        WriteFixture(contract: "=> result == result");
        var process = await ExecutionWorkspace.CaptureProcessAsync(ExecutionWorkspace.FindDotnet()!,
            [CreateDistributionWithoutZ3(), "lint", SourcePath, "--format", "json"],
            _directory, TimeSpan.FromSeconds(60), CancellationToken.None);
        Assert.Equal(0, process.ExitCode);
        using var doc = JsonDocument.Parse(process.Output);
        var diagnostic = Assert.Single(doc.RootElement.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(DiagnosticCode.Z3Unavailable, diagnostic.GetProperty("code").GetString());
        Assert.Equal("info", diagnostic.GetProperty("severity").GetString());
    }

    [Fact]
    public async Task MissingZ3_InIsolatedDistribution_IsUnavailableNotSuccess()
    {
        WriteFixture(contract: "=> (result == (a + b))");
        var process = await ExecutionWorkspace.CaptureProcessAsync(ExecutionWorkspace.FindDotnet()!,
            [CreateDistributionWithoutZ3(), "check", _directory, "--format", "json"],
            _directory, TimeSpan.FromSeconds(60), CancellationToken.None);
        var result = JsonDocument.Parse(process.Output).RootElement;
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("passed", Stage(result, "test").GetProperty("status").GetString());
        Assert.Contains(result.GetProperty("failures").EnumerateArray(), f =>
            f.GetProperty("diagnostic").GetProperty("verification").GetProperty("status").GetString() == "unavailable");
    }

    [Fact]
    public async Task MultipleModules_BuildAndTestTogether()
    {
        WriteFixture();
        File.WriteAllText(Path.Combine(_directory, "other.calr"), """
            module Other Other block
              func Sum () → int
                !
                return Add(2, 3)
            """);
        var result = await RunAsync(mcp: true);
        Assert.True(result.GetProperty("success").GetBoolean(), result.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmRuns_ReuseUneditedFiles_AndEqualARunWithTheStateDeleted(bool mcp)
    {
        // #1836 step 3: a run reuses the previous run's per-file compile results for files
        // the shared skip decision allows. Every warm result equals a run whose reuse state
        // was deleted, field for field apart from durationMs.
        WriteFixture();
        File.AppendAllText(SourcePath, """

              func Identity (int:x) → int
                !
                => (result == x)
                return x
            """);
        var otherPath = Path.Combine(_directory, "other.calr");
        File.WriteAllText(otherPath, """
            module Other Other block
              func Echo public (int:x) → int
                !
                => (result == x)
                return x
            """);
        var companionPath = Path.Combine(_directory, "companion.calr");
        File.WriteAllText(companionPath, """
            module Companion Companion block
              func Twice public (int:x) → int
                !
                return x * 2
            """);
        var stateDirectory = Calor.Compiler.Commands.TestCommand.CheckReuseState.DirectoryFor(_directory)!;
        if (Directory.Exists(stateDirectory))
            Directory.Delete(stateDirectory, recursive: true);

        var first = await RunAsync(mcp);
        Assert.True(first.GetProperty("success").GetBoolean(), first.ToString());
        Assert.Empty(Calor.Compiler.Commands.TestCommand.CheckReuseState.LastReused(_directory)!);

        var unchanged = await RunAsync(mcp);
        Assert.Equal(Comparable(first), Comparable(unchanged));
        Assert.Equal(new[] { SourcePath, otherPath, companionPath }.Select(Path.GetFullPath).Order(StringComparer.Ordinal),
            Calor.Compiler.Commands.TestCommand.CheckReuseState.LastReused(_directory)!.Select(Path.GetFullPath));

        File.WriteAllText(otherPath, File.ReadAllText(otherPath).Replace("    return x", "    let int:y = x\n    return y"));
        var edited = await RunAsync(mcp);
        var reused = Calor.Compiler.Commands.TestCommand.CheckReuseState.LastReused(_directory)!.Select(Path.GetFullPath).ToArray();
        Assert.Contains(Path.GetFullPath(SourcePath), reused);
        Assert.Contains(Path.GetFullPath(companionPath), reused);
        Assert.DoesNotContain(Path.GetFullPath(otherPath), reused);
        Directory.Delete(stateDirectory, recursive: true);
        var fresh = await RunAsync(mcp);
        Assert.Empty(Calor.Compiler.Commands.TestCommand.CheckReuseState.LastReused(_directory)!);
        Assert.Equal(Comparable(fresh), Comparable(edited));
        Assert.Equal(Comparable(first), Comparable(edited));
        Assert.Equal(2, edited.GetProperty("contractsChecked").GetInt32());

        File.WriteAllText(otherPath, File.ReadAllText(otherPath).Replace("    return y", "    return Missing(y)"));
        var broken = await RunAsync(mcp);
        Assert.Equal("failed", Stage(broken, "compile").GetProperty("status").GetString());
        Directory.Delete(stateDirectory, recursive: true);
        Assert.Equal(Comparable(await RunAsync(mcp)), Comparable(broken));

        static string Comparable(JsonElement result)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(result.GetRawText())!;
            foreach (var stage in node["stages"]!.AsArray())
                stage!.AsObject().Remove("durationMs");
            return node.ToJsonString();
        }
    }

    [Theory]
    [InlineData("proven", false, false)]
    [InlineData("proven", true, true)]
    [InlineData("refuted", false, true)]
    [InlineData("assumed", false, true)]
    [InlineData("unknown", false, true)]
    [InlineData("timeout", false, true)]
    [InlineData("unsupported", false, true)]
    [InlineData("unavailable", false, true)]
    public void ProofPolicy_PreservesAllStatusesAndVacuity(string status, bool vacuous, bool failure)
    {
        var outcome = ProofOutcome.Rehydrate(status, null, "detail", vacuous,
            status == "assumed" ? ["callee summary"] : null);
        var proof = DiagnosticEnvelope.BuildVerification(outcome)!;
        Assert.Equal(status, proof.Status);
        Assert.Equal(failure, TestCommand.IsProofFailure(proof));
        if (status == "assumed") Assert.Equal(new[] { "callee summary" }, proof.Assumptions);
        if (vacuous) Assert.True(proof.Vacuous);
    }

    [Fact]
    public async Task PreCancelled_CLIEquivalentAndMcpPropagateCancellation()
    {
        WriteFixture();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TestCommand.RunLoopAsync(_directory, cancellationToken: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CheckTool().ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "loop", path = _directory }), cts.Token));
    }

    [Fact]
    public async Task RedirectedStdin_IsClosedWhenNoInputIsSupplied()
    {
        var dotnet = ExecutionWorkspace.FindDotnet()!;
        var compiler = typeof(Program).Assembly.Location;
        var result = await ExecutionWorkspace.CaptureProcessAsync(
            dotnet, [compiler, "mcp"], _directory, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void ExecutionWorkspaceProject_UsesCurrentRuntimeTargetFramework()
    {
        var project = ExecutionWorkspace.WriteProject(
            Path.Combine(_directory, "target-framework"), "TargetFrameworkProbe", true, []);

        var targetFramework = XDocument.Load(project)
            .Descendants("TargetFramework")
            .Single()
            .Value;

        Assert.Equal($"net{Environment.Version.Major}.0", targetFramework);
    }

    private async Task<string> BuildProcessTreeHelperAsync()
    {
        var project = ExecutionWorkspace.WriteProject(Path.Combine(_directory, "helper"), "PipeHolder", true,
        [
            new ExecutionWorkspace.CompiledUnit("Program.cs", """
                using System.Diagnostics;
                using System.IO;
                using System.Reflection;
                using System.Threading;
                if (args[0] == "child")
                {
                    Thread.Sleep(30000);
                    return;
                }
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
                start.ArgumentList.Add("child");
                using var child = Process.Start(start)!;
                // Publish each pid atomically: the test polls for the file and must
                // never observe it created but still empty.
                Publish(args[1], child.Id);
                Publish(args[2], Environment.ProcessId);
                if (args[0] == "live")
                    Thread.Sleep(30000);

                static void Publish(string path, int pid)
                {
                    File.WriteAllText(path + ".tmp", pid.ToString());
                    File.Move(path + ".tmp", path, overwrite: true);
                }
                """)
        ]);
        var dotnet = ExecutionWorkspace.FindDotnet()!;
        var build = await ExecutionWorkspace.CaptureProcessAsync(dotnet,
            ["build", project, "--nologo", "-v", "quiet"], _directory, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.Equal(0, build.ExitCode);
        return Path.Combine(_directory, "helper", "bin", "Debug", ExecutionWorkspace.TargetFramework, "PipeHolder.dll");
    }

    private static bool HasTrackedProcessExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static async Task StopTrackedProcessAsync(int pid)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return;
        }
        using (process)
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The tracked process exited between inspection and termination.
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitedRootWithDescendantHoldingPipes_IsBounded(bool cancel)
    {
        var pidPath = Path.Combine(_directory, "child.pid");
        var rootExitPath = Path.Combine(_directory, "root-exiting");
        var helper = await BuildProcessTreeHelperAsync();
        using var cts = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();
        var running = ExecutionWorkspace.CaptureProcessAsync(ExecutionWorkspace.FindDotnet()!,
            [helper, "root", pidPath, rootExitPath],
            _directory, TimeSpan.FromSeconds(2), cts.Token);
        int? descendantId = null;
        try
        {
            for (var i = 0; i < 100 && !File.Exists(rootExitPath) && !running.IsCompleted; i++)
                await Task.Delay(10);
            Assert.True(File.Exists(rootExitPath), "The helper root did not reach exit.");
            descendantId = int.Parse(File.ReadAllText(pidPath));
            // Let the root actually exit, while its descendant still owns both pipes.
            await Task.Delay(150);
            var rootId = int.Parse(File.ReadAllText(rootExitPath));
            Assert.True(HasTrackedProcessExited(rootId), "The helper root is still running.");
            Assert.False(running.IsCompleted, "The descendant did not retain the inherited pipes.");
            if (cancel)
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(result.TimedOut);
                Assert.Equal(2, result.ExitCode);
            }
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        }
        finally
        {
            cts.Cancel();
            if (descendantId == null && File.Exists(pidPath))
                descendantId = int.Parse(File.ReadAllText(pidPath));
            if (descendantId is { } pid)
                await StopTrackedProcessAsync(pid);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveRootAndDescendant_AreTerminatedOnTimeoutOrCancellation(bool cancel)
    {
        var childPidPath = Path.Combine(_directory, "live-child.pid");
        var rootPidPath = Path.Combine(_directory, "live-root.pid");
        var helper = await BuildProcessTreeHelperAsync();
        using var cts = new CancellationTokenSource();
        var running = ExecutionWorkspace.CaptureProcessAsync(ExecutionWorkspace.FindDotnet()!,
            [helper, "live", childPidPath, rootPidPath], _directory, TimeSpan.FromSeconds(3), cts.Token);
        int? rootId = null;
        int? childId = null;
        try
        {
            for (var i = 0; i < 100 && !File.Exists(rootPidPath) && !running.IsCompleted; i++)
                await Task.Delay(10);
            Assert.True(File.Exists(rootPidPath), "The live helper did not start its descendant.");
            rootId = int.Parse(File.ReadAllText(rootPidPath));
            childId = int.Parse(File.ReadAllText(childPidPath));
            Assert.False(HasTrackedProcessExited(rootId.Value), "The helper root must be live before interruption.");
            Assert.False(HasTrackedProcessExited(childId.Value), "The helper descendant must be live before interruption.");
            if (cancel)
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(result.TimedOut);
                Assert.Equal(2, result.ExitCode);
            }
            for (var i = 0; i < 200
                 && (!HasTrackedProcessExited(rootId.Value) || !HasTrackedProcessExited(childId.Value)); i++)
                await Task.Delay(10);
            Assert.True(HasTrackedProcessExited(rootId.Value), "The interrupted helper root was not terminated.");
            Assert.True(HasTrackedProcessExited(childId.Value), "The interrupted helper descendant was not terminated.");
        }
        finally
        {
            cts.Cancel();
            if (childId == null && File.Exists(childPidPath))
                childId = int.Parse(File.ReadAllText(childPidPath));
            if (rootId == null && File.Exists(rootPidPath))
                rootId = int.Parse(File.ReadAllText(rootPidPath));
            if (childId is { } child) await StopTrackedProcessAsync(child);
            if (rootId is { } root) await StopTrackedProcessAsync(root);
        }
    }

    [Theory]
    [InlineData("error")]
    [InlineData("warning")]
    [InlineData("info")]
    public void TextDiagnostics_UseAuthoredShortRenderingAndEscapeEveryLine(string severity)
    {
        const string message = "Legacy structural closing tag '§/M' was removed in Phase 4d and is no longer accepted. A block now ends at the dedent of its body, so delete the closer line -- the indentation already marks where the block ends.";
        var diagnostic = new EnvelopeDiagnostic
        {
            Code = DiagnosticCode.LegacyCloserForm, Severity = severity, Message = message,
            Location = new EnvelopeLocation { File = "C:\\src\\file\tname\n\u001b.calr", Line = 2, Column = 3 },
            Verification = new EnvelopeVerification
            {
                Status = "refuted",
                Counterexample = new EnvelopeCounterexample
                {
                    Rendered = "Counterexample: a=\"first\r\nsecond\t\u0085\u2028\u2029\u0000\u001b\"",
                    Bindings = [new EnvelopeBinding { Name = "a", Value = "first\r\nsecond" }]
                }
            }
        };
        var result = new TestCommand.LoopResult { ExitCode = 1 };
        result.Failures.Add(new("compile", message, diagnostic));
        var text = result.ToText();
        Assert.StartsWith(@"C:\src\file\tname\n\u001b.calr:2:3 Calor0830 ", text);
        Assert.Contains("Remove legacy closer '§/M'; blocks end at dedent", text);
        Assert.DoesNotContain("Phase 4d", text);
        Assert.Contains(@"first\r\nsecond\t\u0085\u2028\u2029\u0000\u001b", text);
        Assert.DoesNotContain(text, c => char.IsControl(c) || c is '\u2028' or '\u2029');
        Assert.Equal(severity == "error", !text.Contains($"{severity}: ", StringComparison.Ordinal));
        var json = JsonSerializer.SerializeToElement(result, TestCommand.LoopJsonOptions);
        var entry = json.GetProperty("failures")[0].GetProperty("diagnostic");
        Assert.Equal(message, entry.GetProperty("message").GetString());
        Assert.Equal(diagnostic.Verification.Counterexample.Rendered,
            entry.GetProperty("verification").GetProperty("counterexample").GetProperty("rendered").GetString());
    }

    [Fact]
    public void MultilineUnknownMessagesAndNonDiagnosticFailures_AreOneLineWithoutLosingDetails()
    {
        var result = new TestCommand.LoopResult { ExitCode = 1 };
        result.Failures.Add(new("compile", "", new EnvelopeDiagnostic
        {
            Code = "Calor9999", Severity = "error", Message = "first\nsecond\rthird\tend",
            Location = new EnvelopeLocation { File = @"C:\work\source.calr", Line = 1, Column = 1 }
        }));
        result.Failures.Add(new("verify", "Contract verification did not complete.\nreason\t\u001b"));
        var lines = result.ToText().Split(Environment.NewLine);
        Assert.Equal(2, lines.Length);
        Assert.Equal(@"C:\work\source.calr:1:1 Calor9999 first\nsecond\rthird\tend", lines[0]);
        Assert.Equal(@"verify: Contract verification did not complete.\nreason\t\u001b", lines[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HangingTest_ReturnsTimeoutWithoutClaimingTestSuccess(bool mcp)
    {
        // The timeout is per child process (build, then test). 5 s let the fixture BUILD time
        // out on a loaded CI runner (stage "skipped", 2026-11-20), so the build gets 45 s and
        // the test sleeps far longer than that: the test stage is still what times out.
        WriteFixture(testBody: "System.Threading.Thread.Sleep(600000);");
        var result = await RunAsync(mcp, timeout: 45);
        Assert.False(result.GetProperty("success").GetBoolean());
        Assert.Equal("timeout", Stage(result, "test").GetProperty("status").GetString());
        Assert.Contains("timed out", result.ToString());
    }

    [Fact]
    public async Task ActiveLoop_CancellationReachesRunningTest()
    {
        var marker = Path.Combine(_directory, "running");
        WriteFixture(testBody: $$"""
            System.IO.File.WriteAllText({{JsonSerializer.Serialize(marker)}}, "running");
            System.Threading.Thread.Sleep(30000);
            """);
        using var cts = new CancellationTokenSource();
        var running = new CheckTool().ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "loop", path = _directory }), cts.Token);
        for (var i = 0; i < 400 && !File.Exists(marker) && !running.IsCompleted; i++)
            await Task.Delay(50);
        cts.Cancel();
        Assert.True(File.Exists(marker), "The test did not reach execution.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task ProcessStartError_IsExplicit()
    {
        var result = await ExecutionWorkspace.CaptureProcessAsync(
            Path.Combine(_directory, "missing-dotnet"), [], _directory, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Failed to start", result.Output);
    }

    [Fact]
    public async Task Snapshot_IsUnaffectedBySourceMutationDuringTest()
    {
        WriteFixture(testBody: $$"""
            System.IO.File.WriteAllText({{JsonSerializer.Serialize(SourcePath)}}, "edited after compilation");
            Assert.Equal(5, MathUtil.MathUtilModule.Add(2, 3));
            """);
        var result = await RunAsync(mcp: true);
        Assert.True(result.GetProperty("success").GetBoolean(), result.ToString());
        Assert.Equal("edited after compilation", File.ReadAllText(SourcePath));
    }

    private void WriteCalorTest(string name, int expected = 5)
    {
        Directory.CreateDirectory(Path.Combine(_directory, "tests"));
        File.WriteAllText(Path.Combine(_directory, "tests", $"{name}.calr"), $$"""
            module {{name}}
              using Xunit
              class {{name}}
                func Sum [@Fact] public () → void
                  ! unknown
                  Assert.Equal({{expected}}, MathUtil.Add(2, 3))
            """);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CalorTestOnly_CompilesWithLibraryAndPasses(bool mcp)
    {
        WriteFixture();
        File.Delete(Path.Combine(_directory, "tests", "MathTests.cs"));
        WriteCalorTest("MathTests");
        var result = await RunAsync(mcp);
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.True(result.GetProperty("testsRun").GetInt32() >= 1, result.ToString());
        Assert.Empty(result.GetProperty("failures").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailingCalorTest_IsNamedUnderTestStage(bool mcp)
    {
        WriteFixture();
        File.Delete(Path.Combine(_directory, "tests", "MathTests.cs"));
        WriteCalorTest("CalorMathTests", expected: 6);
        var result = await RunAsync(mcp);
        Assert.NotEqual(0, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("failed", Stage(result, "test").GetProperty("status").GetString());
        var failure = Assert.Single(result.GetProperty("failures").EnumerateArray());
        Assert.Equal("test", failure.GetProperty("stage").GetString());
        Assert.Contains("CalorMathTests.Sum", failure.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedCSharpAndCalorTests_BothRun(bool mcp)
    {
        WriteFixture();
        WriteCalorTest("CalorMathTests");
        var result = await RunAsync(mcp);
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Equal(2, result.GetProperty("testsRun").GetInt32());
    }

    [Fact]
    public void TopLevelTestsCalr_IsNotLibrarySource_ButNestedTestsCalrIs()
    {
        WriteFixture();
        static string Pure(string name) => $"module {name}\n  func {name}Value () → int\n    !\n    return 2\n";
        File.WriteAllText(Path.Combine(_directory, "tests", "TopLevel.calr"), Pure("TopLevel"));
        Directory.CreateDirectory(Path.Combine(_directory, "tests", "helpers"));
        File.WriteAllText(Path.Combine(_directory, "tests", "helpers", "Nested.calr"), Pure("Nested"));

        var library = ExecutionWorkspace.ResolveSources(_directory, out var tests, out var error);
        Assert.NotNull(library);
        Assert.Equal(new[] { "Nested.calr", "math.calr" }, library.Select(f => f.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("TopLevel.calr", Assert.Single(tests).Name);

        var settings = new ExecutionWorkspace.ExecutionSettings(false, false, false, true, false, false, "debug", 60);
        var compiled = ExecutionWorkspace.CompileSources(library, settings, tests, []);
        Assert.NotNull(compiled);
        Assert.Equal(new[] { "Nested.g.cs", "math.g.cs" }, compiled.Value.Units.Select(u => u.FileName).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("TopLevel.g.cs", Assert.Single(compiled.Value.TestUnits).FileName);
    }

    [Fact]
    public async Task TeachingTestExample_PassesCheckLoopNextToItsModule()
    {
        var root = CliTestHarness.FindRepoRoot();
        var program = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(
                Path.Combine(root, ExemplarCompileChecker.TeachingSourcePath)))!["programs"]!.AsArray()
            .Single(p => p!["id"]!.GetValue<string>() == "complete_unit_test")!;
        WriteFixture();
        File.Delete(Path.Combine(_directory, "tests", "MathTests.cs"));
        File.WriteAllText(Path.Combine(_directory, "tests", "MathTests.calr"), program["calor"]!.GetValue<string>());
        var result = await RunAsync(mcp: false);
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.True(result.GetProperty("testsRun").GetInt32() >= 1, result.ToString());
    }

    [Fact]
    public void CalorTestFile_PassesFormatCheck()
    {
        // The formatter validates one file without a project; a test file binds against the
        // xUnit assemblies shipped with the compiler, including arithmetic under using Xunit.
        Directory.CreateDirectory(Path.Combine(_directory, "tests"));
        var test = Path.Combine(_directory, "tests", "MathTests.calr");
        File.WriteAllText(test, """
            module MathTests
              using Xunit
              class MathTests
                func Sum [@Fact] public () → void
                  ! unknown
                  let int:sum = 2 + 3
                  Assert.Equal(5, sum)

            """.Replace("\r\n", "\n"));
        var format = CliTestHarness.RunCli(_directory, "format", "--check", test);
        Assert.True(format.ExitCode == 0, format.StdOut + format.StdErr);
    }

    [Fact]
    public void TeachingTestExample_CompilesStandaloneInSelfCheck()
    {
        var root = CliTestHarness.FindRepoRoot();
        var source = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(
                Path.Combine(root, ExemplarCompileChecker.TeachingSourcePath)))!["programs"]!.AsArray()
            .Single(p => p!["id"]!.GetValue<string>() == "complete_unit_test")!["calor"]!.GetValue<string>();
        var findings = new List<Diagnostic>();
        ExemplarCompileChecker.CheckCompletePrograms(new DocFile("complete_unit_test.calr", "```calor\n" + source + "\n```\n"), findings);
        Assert.True(findings.Count == 0, string.Join(Environment.NewLine, findings));
    }

    [Fact]
    public async Task HelpQueryTest_ReturnsCalorTestExample()
    {
        var help = await new HelpTool().ExecuteAsync(JsonSerializer.SerializeToElement(new { action = "syntax", query = "test" }));
        Assert.False(help.IsError);
        var text = help.Content[0].Text!;
        Assert.Contains("[@Fact]", text);
        Assert.Contains("Assert.Equal(5, sum)", text);
    }

    [Fact]
    public void LoopSchema_DoesNotClaimExecutionIsReadOnlyOrIdempotent()
    {
        var tool = new CheckTool();
        Assert.False(tool.Annotations!.ReadOnlyHint);
        Assert.False(tool.Annotations.IdempotentHint);
        Assert.Contains("loop", tool.GetInputSchema().GetProperty("properties").GetProperty("action").GetProperty("enum").ToString());
    }
}
