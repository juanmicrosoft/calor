using System.Xml.Linq;
using Calor.Compiler.Commands;
using Calor.Compiler.Verification.Z3;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// End-to-end CLI tests for `calor run` and `calor test`: invoke calor.dll as a
/// subprocess so System.CommandLine parsing, workspace materialization, the
/// dotnet build/run/test pipeline, and exit-code propagation are all exercised
/// through the real command-line surface.
/// </summary>
public class RunTestCommandTests : IDisposable
{
    private readonly string _tempDir;

    public RunTestCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "calor-runtest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
        => CliTestHarness.RunCli(_tempDir, args);

    // ------------------------------------------------------------------
    // calor run
    // ------------------------------------------------------------------

    [Fact]
    public void Run_FizzBuzzSample_PrintsFizzBuzzAndExitsZero()
    {
        var sample = Path.Combine(CliTestHarness.FindRepoRoot(), "samples", "FizzBuzz", "fizzbuzz.calr");

        var (exitCode, stdOut, stdErr) = RunCli("run", sample);

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("FizzBuzz", stdOut);
        Assert.Contains("Fizz", stdOut);
        Assert.Contains("Buzz", stdOut);
        Assert.Contains("14", stdOut); // plain numbers printed too
    }

    [Fact]
    public void Run_ProgramWithIntMain_PropagatesExitCode()
    {
        var file = Path.Combine(_tempDir, "exitcoder.calr");
        File.WriteAllText(file, """
            module ExitCoder ExitCoder block
              func Main () → int
                !
                return 3
            """);

        var (exitCode, stdOut, stdErr) = RunCli("run", file);

        Assert.True(exitCode == 3, $"expected exit 3, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
    }

    [Fact]
    public void Run_CompileError_ExitsOneWithDiagnostics()
    {
        var file = Path.Combine(_tempDir, "broken.calr");
        File.WriteAllText(file, """
            module Broken Broken block
              func Main () → void
                !
                Console.WriteLine(undefined_variable_xyz)
            """);

        var (exitCode, _, stdErr) = RunCli("run", file);

        Assert.Equal(1, exitCode);
        Assert.Contains("Calor", stdErr); // a Calor diagnostic code was printed
    }

    [Fact]
    public void Run_MissingFile_ExitsTwo()
    {
        var (exitCode, _, stdErr) = RunCli("run", Path.Combine(_tempDir, "does-not-exist.calr"));

        Assert.Equal(2, exitCode);
        Assert.Contains("not found", stdErr);
    }

    [Fact]
    public void Run_KeepTemp_PrintsWorkspacePath()
    {
        var file = Path.Combine(_tempDir, "hello.calr");
        File.WriteAllText(file, """
            module Hello Hello block
              func Main () → void
                ! cw
                Console.WriteLine("hello from calor run")
            """);

        var (exitCode, stdOut, stdErr) = RunCli("run", file, "--keep-temp");

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("hello from calor run", stdOut);
        Assert.Contains("Workspace kept at:", stdOut);

        var line = stdOut.Split('\n').First(l => l.Contains("Workspace kept at:"));
        var workspace = line.Split("Workspace kept at:")[1].Trim();
        Assert.True(Directory.Exists(workspace), $"kept workspace should exist: {workspace}");
        try { Directory.Delete(workspace, recursive: true); } catch { }
    }

    // ------------------------------------------------------------------
    // proof-based guard elision on calor run (v0.15 default-on, PR #1088)
    // ------------------------------------------------------------------

    private string WriteProvenSquareProgram()
    {
        // A genuine ∀-proof (x in [0, 46340] ⇒ x*x >= 0) on a function that Main calls.
        var file = Path.Combine(_tempDir, "square.calr");
        File.WriteAllText(file, """
            module SquareApp SquareApp block
              func Square (int:x | ((# >= 0) && (# <= 46340))) → int
                !
                => (result >= 0)
                return (x * x)

              func Main () → void
                ! cw
                Console.WriteLine(Square(7))
            """);
        return file;
    }

    private (int ExitCode, string StdOut, string StdErr, string Generated) RunVerifiedKeepTemp(params string[] extraArgs)
    {
        var file = WriteProvenSquareProgram();
        var args = new List<string> { "run", file, "--verify", "--keep-temp" };
        args.AddRange(extraArgs);
        var (exitCode, stdOut, stdErr) = RunCli(args.ToArray());

        var generated = string.Empty;
        var line = stdOut.Split('\n').FirstOrDefault(l => l.Contains("Workspace kept at:"));
        if (line != null)
        {
            var workspace = line.Split("Workspace kept at:")[1].Trim();
            var generatedFile = Directory.Exists(workspace)
                ? Directory.GetFiles(workspace, "square.g.cs", SearchOption.AllDirectories).FirstOrDefault()
                : null;
            if (generatedFile != null) generated = File.ReadAllText(generatedFile);
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }

        return (exitCode, stdOut, stdErr, generated);
    }

    [SkippableFact]
    public void Run_Verify_Default_ElidesProvenPostcondition()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");

        var (exitCode, stdOut, stdErr, generated) = RunVerifiedKeepTemp();

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("49", stdOut);
        Assert.NotEmpty(generated);
        Assert.Contains("// PROVEN: Postcondition", generated);
        Assert.DoesNotContain("ContractKind.Ensures", generated);
        // Preconditions never elide (#1618: the refinement's entry check on x).
        Assert.Contains("throw new ArgumentOutOfRangeException(nameof(x)", generated);
    }

    [SkippableFact]
    public void Run_Verify_KeepProvenGuards_KeepsGuard()
    {
        Skip.IfNot(Z3ContextFactory.IsAvailable, "Z3 not available");

        var (exitCode, stdOut, stdErr, generated) = RunVerifiedKeepTemp("--keep-proven-guards");

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("49", stdOut);
        Assert.NotEmpty(generated);
        Assert.DoesNotContain("// PROVEN: Postcondition", generated);
        Assert.Contains("ContractKind.Ensures", generated);
    }

    // ------------------------------------------------------------------
    // effect enforcement on calor run
    // ------------------------------------------------------------------

    /// <summary>
    /// The counterpart to <see cref="WritePureViolator"/> after the 2026-09-04
    /// adjudication (roadmap-v0.18 §9.4): a Calor0410 whose forbidden effect is
    /// <c>Unknown</c>, because the pass cannot name the value being passed. That is
    /// "we cannot tell", so <c>--permissive-effects</c> still waives it and the
    /// compilation still succeeds — which is what keeps the warning-visible-on-success
    /// guarantee testable now that a NAMED violation is an error.
    /// </summary>
    private string WriteUnknownCharger()
    {
        var file = Path.Combine(_tempDir, "unknowncharger.calr");
        File.WriteAllText(file, """
            module UnknownCharger UnknownCharger block
              func RunTwice <! e> (Func<int>:stage ! e) → int
                ! e
                return (stage() + stage())

              class Holder
                field Func<int>:stage private ! cw
                func Twice () → int
                  !
                  return RunTwice(this.stage)
            """);
        return file;
    }

    private string WritePureViolator()
    {
        // Declares §E{} (pure) but prints — a forbidden 'cw' effect.
        var file = Path.Combine(_tempDir, "pureviolator.calr");
        File.WriteAllText(file, """
            module PureViolator PureViolator block
              func Main () → void
                !
                Console.WriteLine("side effect!")
            """);
        return file;
    }

    [Fact]
    public void Run_EffectViolation_Strict_ExitsOneWithError()
    {
        var (exitCode, _, stdErr) = RunCli("run", WritePureViolator());

        Assert.Equal(1, exitCode);
        Assert.Contains("Calor0410 Function", stdErr);
    }

    [Fact]
    /// <summary>
    /// <b>Updated 2026-09-04 (roadmap-v0.18 §9.4).</b> Was
    /// <c>Run_EffectViolation_Permissive_RunsAndPrintsDemotedWarning</c>. This fixture
    /// declares <c>§E{}</c> and prints — a NAMED <c>cw</c> effect, i.e. "we know it is
    /// wrong" — and <c>--permissive</c> no longer demotes that. The waiver still covers
    /// an Unknown charge; see
    /// <see cref="TopLevelCompile_PermissiveEffects_WarningVisibleOnSuccess"/>.
    /// </summary>
    public void Run_NamedEffectViolation_Permissive_StillFails()
    {
        var (exitCode, stdOut, stdErr) = RunCli("run", WritePureViolator(), "--permissive");

        Assert.True(exitCode != 0, $"expected a non-zero exit, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("Calor0410", stdErr);
        Assert.DoesNotContain("Calor0410 warning:", stdErr);
    }

    [Fact]
    public void Run_EffectViolation_EnforceEffectsFalse_RunsWithoutDiagnostics()
    {
        var (exitCode, stdOut, stdErr) = RunCli("run", WritePureViolator(), "--enforce-effects", "false");

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.DoesNotContain("Calor04", stdErr);
    }

    [Fact]
    public void TopLevelCompile_PermissiveEffects_WarningVisibleOnSuccess()
    {
        // Same visibility guarantee on the top-level compile command: a WAIVED
        // warning prints even though the compilation succeeds. Retargeted
        // 2026-09-04 at an Unknown-charged Calor0410, because a NAMED violation is
        // no longer waived and so no longer reaches a successful compile.
        var file = WriteUnknownCharger();

        var (exitCode, stdOut, stdErr) = RunCli(
            "--input", file, "--enforce-effects", "--permissive-effects");

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Matches(@"Calor04\d{2} warning:", stdErr);
        Assert.Contains("Compilation successful", stdOut);
    }

    // ------------------------------------------------------------------
    // calor test
    // ------------------------------------------------------------------

    private void WriteMathFixture(string dir, bool withBug)
    {
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "tests"));

        File.WriteAllText(Path.Combine(dir, "mathutil.calr"), $$"""
            module MathUtil MathUtil block
              func Add (int:a, int:b) → int
                !
                return (a + {{(withBug ? "(+ b INT:1)" : "b")}})
            """);

        File.WriteAllText(Path.Combine(dir, "tests", "MathUtilTests.cs"), """
            using Xunit;

            namespace MathUtil.Tests;

            public class MathUtilTests
            {
                [Fact]
                public void Add_ReturnsSum() => Assert.Equal(5, global::MathUtil.MathUtilModule.Add(2, 3));

                [Fact]
                public void Add_Zero() => Assert.Equal(7, global::MathUtil.MathUtilModule.Add(7, 0));
            }
            """);
    }

    [Fact]
    public void Test_PairLayoutFixture_PassesAndExitsZero()
    {
        var fixtureDir = Path.Combine(_tempDir, "math-pass");
        WriteMathFixture(fixtureDir, withBug: false);

        var (exitCode, stdOut, stdErr) = RunCli("test", fixtureDir);

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
    }

    private static void WriteCalorMathTest(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, "tests"));
        File.WriteAllText(Path.Combine(dir, "tests", "MathUtilTests.calr"), """
            module MathUtilTests
              using Xunit
              class MathUtilTests
                func Add_ReturnsSum [@Fact] public () → void
                  ! unknown
                  Assert.Equal(5, MathUtil.Add(2, 3))
            """);
    }

    [Fact]
    public void Test_CalorTestOnlyFixture_PassesAndExitsZero()
    {
        var fixtureDir = Path.Combine(_tempDir, "math-calr");
        WriteMathFixture(fixtureDir, withBug: false);
        File.Delete(Path.Combine(fixtureDir, "tests", "MathUtilTests.cs"));
        WriteCalorMathTest(fixtureDir);

        var (exitCode, stdOut, stdErr) = RunCli("test", fixtureDir);

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("Passed!", stdOut);
    }

    [Fact]
    public void Run_DirectoryWithCalorTest_LeavesTestOutOfProgram()
    {
        // The test file needs xUnit, which the program does not reference: compiling it
        // into the program would fail, so a clean run shows it was left out.
        var fixtureDir = Path.Combine(_tempDir, "run-with-tests");
        WriteMathFixture(fixtureDir, withBug: false);
        File.Delete(Path.Combine(fixtureDir, "tests", "MathUtilTests.cs"));
        WriteCalorMathTest(fixtureDir);
        File.WriteAllText(Path.Combine(fixtureDir, "app.calr"), """
            module App
              func Main () → void
                ! cw
                let int:sum = MathUtil.Add(20, 22)
                Console.WriteLine(sum)
            """);

        var (exitCode, stdOut, stdErr) = RunCli("run", fixtureDir);

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("42", stdOut);
    }

    [Fact]
    public void Test_FailingTests_ExitNonZero()
    {
        var fixtureDir = Path.Combine(_tempDir, "math-fail");
        WriteMathFixture(fixtureDir, withBug: true);

        var (exitCode, _, _) = RunCli("test", fixtureDir);

        Assert.NotEqual(0, exitCode);
    }

    [Fact]
    public void Test_SingleFileWithoutTests_BuildsAndExitsThree()
    {
        var file = Path.Combine(_tempDir, "lib.calr");
        File.WriteAllText(file, """
            module LibOnly LibOnly block
              func Double (int:x) → int
                !
                return (x * 2)
            """);

        var (exitCode, stdOut, stdErr) = RunCli("test", file);

        Assert.True(exitCode == 3, $"expected exit 3 (no tests found), got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("No tests found", stdErr);
        Assert.Contains("tests/*.cs", stdErr);
        Assert.Contains("tests/*.calr", stdErr);
        Assert.Contains("tests/<Name>Tests.cs", stdErr);
        Assert.Contains("GlobalModule", stdErr);
        Assert.Contains("<last segment of N>Module", stdErr);
    }

    [Fact]
    public void TestProject_UsesCurrentRuntimeTargetFramework()
    {
        var projectDir = Path.Combine(_tempDir, "target-framework");
        var project = TestCommand.WriteTestProject(projectDir, []);

        var targetFramework = XDocument.Load(project)
            .Descendants("TargetFramework")
            .Single()
            .Value;

        Assert.Equal($"net{Environment.Version.Major}.0", targetFramework);
    }

    [Fact]
    public void Test_BenchmarkPairDirectory_N1003CsvRow_PassesAndExitsZero()
    {
        // The real benchmark-pair layout: calor/ sources, a same-module copy under
        // reference/calor/, and tests/ with a Calor-arm shim. reference/ must be
        // excluded (with a warning) or the materialized project fails with CS0101.
        // The checked-in calor/ fixture is the unsolved scaffold by design, so the
        // pair is copied and solved (reference implementation applied) to get a
        // green run — reference/ stays in place to exercise the exclusion.
        var pairDir = Path.Combine(CliTestHarness.FindRepoRoot(),
            "bench", "phase0-agent-native", "pairs", "N1-003-csv-row");
        Assert.True(Directory.Exists(pairDir), $"benchmark pair not found: {pairDir}");

        var pairCopy = Path.Combine(_tempDir, "N1-003-csv-row");
        CopyDirectory(pairDir, pairCopy);
        var original = Path.Combine(pairDir, "reference", "calor", "CsvRow.calr");
        var originalBytes = File.ReadAllBytes(original);
        File.Copy(
            ActiveSyntaxInputs.ForCurrentCompiler(CliTestHarness.FindRepoRoot(), original),
            Path.Combine(pairCopy, "calor", "CsvRow.calr"),
            overwrite: true);

        var (exitCode, stdOut, stdErr) = RunCli("test", pairCopy);

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}\nstdout: {stdOut}");
        Assert.Contains("skipping", stdErr);
        Assert.Contains("reference", stdErr);
        Assert.Equal(originalBytes, File.ReadAllBytes(original));
        Assert.Equal(originalBytes, File.ReadAllBytes(Path.Combine(pairCopy, "reference", "calor", "CsvRow.calr")));
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        }

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
        }
    }
}
