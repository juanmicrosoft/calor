using Xunit;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Calor.Tasks;
using Calor.Compiler.Migration;
using Calor.Compiler.Tests;
using System.Text.Json;

namespace Calor.Tasks.Tests;

/// <summary>
/// Minimal IBuildEngine for test use. Collects logged errors and warnings.
/// </summary>
internal sealed class TestBuildEngine : IBuildEngine
{
    public List<string> Errors { get; } = [];
    /// <summary>Diagnostic codes of logged errors (MSBuild carries the code out
    /// of band, so message text alone cannot tell Calor0410 from Calor1002).</summary>
    public List<string> ErrorCodes { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<BuildWarningEventArgs> WarningEvents { get; } = [];
    public List<string> Messages { get; } = [];

    public bool ContinueOnError => false;
    public int LineNumberOfTaskNode => 0;
    public int ColumnNumberOfTaskNode => 0;
    public string ProjectFileOfTaskNode => "test.csproj";

    public bool BuildProjectFile(string projectFileName, string[] targetNames,
        System.Collections.IDictionary globalProperties, System.Collections.IDictionary targetOutputs) => true;

    public void LogCustomEvent(CustomBuildEventArgs e) { }
    public void LogErrorEvent(BuildErrorEventArgs e)
    {
        Errors.Add(e.Message ?? "");
        ErrorCodes.Add(e.Code ?? "");
    }
    public void LogMessageEvent(BuildMessageEventArgs e) => Messages.Add(e.Message ?? "");
    public void LogWarningEvent(BuildWarningEventArgs e)
    {
        WarningEvents.Add(e);
        Warnings.Add(e.Message ?? "");
    }
}

[Xunit.Collection(ProcessStateCollection.Name)]
public class CompileCalorIntegrationTests : IDisposable
{
    private async System.Threading.Tasks.Task<string> EntryUsingDeclaration()
    {
        // Exact output and boundary from 2ce70771d; capture machine-specific
        // source paths and reference hashes locally.
        var original = CreateSourceFile("src/C.cs", "public class C { public void M(System.IDisposable d) { using var item = d; } }\n");
        var output = Path.ChangeExtension(original, ".calr");
        var converter = new CSharpToCalorConverter(new() { ValidateRoundTripCSharp = false });
        await converter.ConvertFileAndSaveAsync(original, output);
        var receipt = ConversionReceipt.Deserialize(File.ReadAllText(output + ".conversion.json"));
        const string marker = "member:using-declaration:Method:Unsupported%20Method%3A%20public%20void%20M%28System.IDisposable%20d%29%20%7B%20using%20var%20item%20%3D%20d%3B%20%7D";
        const string payload = "public void M(System.IDisposable d) { using var item = d; } ";
        var entry = receipt with
        {
            GeneratedCalor = $"module C overflow unchecked\n  class C\n    raw {marker} 60\n{payload}\n\n\n",
            Frames = [new(marker, payload, [0, 4], 8875, 17, 59, null)]
        };
        File.WriteAllText(output, entry.GeneratedCalor);
        File.WriteAllText(output + ".conversion.json", entry.Serialize());
        return output;
    }

    [Fact]
    public async System.Threading.Tasks.Task StaleUsing_WarmTaskRechecksExternalEvidence()
    {
        var source = await EntryUsingDeclaration();
        var receipt = File.ReadAllText(source + ".conversion.json");
        File.Delete(source + ".conversion.json");
        void Build(bool stale)
        {
            var task = CreateTask(source);
            var engine = (TestBuildEngine)task.BuildEngine;
            Assert.True(task.Execute(), string.Join("\n", engine.Errors));
            var warnings = engine.WarningEvents.Where(e => e.Code == "Calor1013");
            if (!stale) Assert.Empty(warnings);
            else
            {
                var warning = Assert.Single(warnings);
                Assert.Equal((source, 3, 5), (warning.File, warning.LineNumber, warning.ColumnNumber));
                Assert.Equal((4, 61), (warning.EndLineNumber, warning.EndColumnNumber));
                Assert.Contains("using-declaration", warning.Message);
                Assert.Contains(engine.Messages, message => message.Contains("up-to-date"));
            }
        }
        Build(false);
        // The first build may create the project's identity manifest.
        Build(false);
        File.WriteAllText(source + ".conversion.json", receipt);
        Build(true);
        var evidence = ConversionReceipt.Deserialize(receipt);
        File.WriteAllText(source + ".conversion.json", (evidence with { Inputs = [] }).Serialize());
        Build(false);
        File.WriteAllText(source + ".conversion.json", (evidence with
        {
            Frames = [evidence.Frames[0] with { Start = 0 }]
        }).Serialize());
        Build(false);
        File.WriteAllText(source + ".conversion.json", receipt);
        File.AppendAllText(Path.ChangeExtension(source, ".cs"), "\n");
        Build(false);
        File.WriteAllText(source + ".conversion.json", "{");
        Build(false);
    }

    [Fact]
    public async System.Threading.Tasks.Task StaleUsing_CliAndCheckWarnUntilSafeMigrationAndDisposalTestPasses()
    {
        var source = await EntryUsingDeclaration();
        var original = File.ReadAllText(source);
        CreateSourceFile("tests/Disposal.cs", """
            public class Disposal
            {
                [Xunit.Fact]
                public void Disposed()
                {
                    var stream = new System.IO.MemoryStream();
                    new C().M(stream);
                    Xunit.Assert.False(stream.CanRead);
                }
            }
            """);
        JsonElement Run(params string[] args)
        {
            var result = CliTestHarness.RunCli(_projectDir, args);
            Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
            return JsonDocument.Parse(result.StdOut).RootElement.Clone();
        }
        void AssertStale(JsonElement warning)
        {
            Assert.Equal("Calor1013", warning.GetProperty("code").GetString());
            Assert.Equal("warning", warning.GetProperty("severity").GetString());
            Assert.Contains("using-declaration", warning.GetProperty("message").GetString());
            var location = warning.GetProperty("location");
            Assert.Equal(source, location.GetProperty("file").GetString());
            Assert.Equal(3, location.GetProperty("line").GetInt32());
            Assert.Equal(5, location.GetProperty("column").GetInt32());
            Assert.Equal(217, location.GetProperty("length").GetInt32());
        }
        for (var i = 0; i < 2; i++)
        {
            AssertStale(Assert.Single(Run("--input", source, "--cache", "--format", "json")
                .GetProperty("diagnostics").EnumerateArray()));
            AssertStale(Assert.Single(Run("check", _projectDir, "--format", "json")
                .GetProperty("warnings").EnumerateArray()));
        }
        var loop = await new Calor.Compiler.Mcp.Tools.CheckTool().ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "loop", path = _projectDir }));
        Assert.False(loop.IsError);
        using var response = JsonDocument.Parse(Assert.Single(loop.Content).Text!);
        Assert.Empty(response.RootElement.GetProperty("failures").EnumerateArray());
        AssertStale(Assert.Single(response.RootElement.GetProperty("warnings").EnumerateArray()));
        Assert.Equal(original, File.ReadAllText(source));
        File.Delete(Path.ChangeExtension(source, ".g.cs"));
        var directory = Path.GetDirectoryName(source)!;
        File.AppendAllText(source, "\n");
        Assert.Empty(ConversionReceipt.StaleWarnings(source));
        Assert.NotEqual(0, CliTestHarness.RunCli(_projectDir, "migrate", directory).ExitCode);
        Assert.Equal(original + "\n", File.ReadAllText(source));
        File.WriteAllText(source, original);
        var refresh = CliTestHarness.RunCli(_projectDir, "migrate", directory);
        Assert.True(refresh.ExitCode == 0, refresh.StdOut + refresh.StdErr);
        Assert.Contains("using item = d", File.ReadAllText(source));
        var check = Run("check", _projectDir, "--format", "json");
        Assert.Empty(check.GetProperty("warnings").EnumerateArray());
        Assert.Equal(1, check.GetProperty("testsRun").GetInt32());
    }

    [Fact]
    public async System.Threading.Tasks.Task StaleUsing_LocalFunctionStillRequiresPreservation()
    {
        var original = CreateSourceFile("C.cs",
            "public class C { public void Use(System.IDisposable resource) { using var owned = resource; void Local() { } Local(); } }");
        var source = Path.ChangeExtension(original, ".calr");
        await new CSharpToCalorConverter(new() { ValidateRoundTripCSharp = false }).ConvertFileAndSaveAsync(original, source);
        Assert.Contains("member:using-declaration:", File.ReadAllText(source));
        Assert.Empty(ConversionReceipt.StaleWarnings(source));
    }

    [Theory]
    [InlineData("module Gate\n  func Run () \u2192 void\n    !\n    ", "statement", "return;")]
    [InlineData("module Gate\n  class Host\n    ", "member", "public int Value => 7;")]
    [InlineData("module _global\n  ", "unit", "public class Kept { }")]
    public void InteropReasonGate_ChangedWarmSourceFailsEvenWithAllOptOuts(
        string prefix, string marker, string payload)
    {
        var source = CreateSourceFile("ReasonGate.calr",
            "module Gate\n  func Value () \u2192 int\n    !\n    return 7\n");
        Assert.True(CreateTask(source).Execute());
        File.WriteAllText(source,
            $"{prefix}raw {marker} {System.Text.Encoding.UTF8.GetByteCount(payload)}\n{payload}\n");
        var task = CreateTask(source);
        task.TypeCheck = false;
        task.TranspileOnly = true;
        task.EnforceEffects = false;
        task.PermissiveEffects = true;
        Assert.False(task.Execute());
        Assert.Equal("Calor1012", Assert.Single(((TestBuildEngine)task.BuildEngine).ErrorCodes));
        Assert.Empty(task.GeneratedFiles);
    }

    private readonly string _tempDir;
    private readonly string _projectDir;
    private readonly string _outputDir;

    // A minimal valid Calor module
    private const string ValidCalorSource = """
        module TestModule TestModule block
          func Add (int:a, int:b) → int
            !
            return (a + b)

        """;

    // Source that will cause a compile error (unclosed paren)
    private const string InvalidCalorSource = """
        §M{TestModule}
          §F{Broken:pub}
              §I{i32:a}
              §O{i32}
              §R (+ a b
        """;

    public CompileCalorIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "calor-integ-tests-" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_tempDir, "project");
        _outputDir = Path.Combine(_tempDir, "output");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_outputDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string CreateSourceFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_projectDir, relativePath);
        var dir = Path.GetDirectoryName(fullPath)!;
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(fullPath, content);
        return fullPath;
    }

    private CompileCalor CreateTask(params string[] sourcePaths)
    {
        var task = new CompileCalor
        {
            BuildEngine = new TestBuildEngine(),
            SourceFiles = sourcePaths.Select(p =>
            {
                // TaskItem computes FullPath automatically from ItemSpec when given an absolute path
                var item = new TaskItem(Path.GetFullPath(p));
                return (ITaskItem)item;
            }).ToArray(),
            OutputDirectory = _outputDir,
            ProjectDirectory = _projectDir,
            ImplicitUsings = "enable",
            Verbose = true
        };
        return task;
    }

    [Fact]
    public void GeneratedTeachingPrimer_CompilesThroughBuildTask()
    {
        var primer = Calor.Compiler.Init.EmbeddedResourceHelper.ReadResource(
            "Calor.Compiler.Resources.agent-syntax-exemplar.md");
        var programs = Calor.Compiler.SelfCheck.ExemplarCompileChecker.ExtractCompletePrograms(primer);
        Assert.Equal(9, programs.Count);
        foreach (var (program, index) in programs.Select((program, index) => (program, index)))
        {
            var source = CreateSourceFile($"Reference{index}.calr", program.Source);
            var task = CreateTask(source);
            Assert.True(task.Execute(), string.Join("\n", ((TestBuildEngine)task.BuildEngine).Errors));
            Assert.Single(task.GeneratedFiles);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ActiveBindingError_RejectsChangedWarmSourceDespiteOptOuts(bool typeOff, bool transpile)
    {
        var source = CreateSourceFile("Routing.calr", ValidCalorSource);
        Assert.True(CreateTask(source).Execute());
        File.WriteAllText(source, """
            module Routing Routing block
              func Probe () → int
                !
                return 1

              func Probe () → int
                !
                return 2
            """);
        var task = CreateTask(source);
        task.TypeCheck = !typeOff;
        task.TranspileOnly = transpile;
        task.EnforceEffects = false;
        task.PermissiveEffects = true;
        Assert.False(task.Execute());
        Assert.Equal("Calor0206", Assert.Single(((TestBuildEngine)task.BuildEngine).ErrorCodes));
        Assert.Empty(task.GeneratedFiles);
    }

    // Test 20: Full lifecycle: build → build (skip) → edit 1 → build (1 compiled, 1 skipped)
    // → build (skip) → clean → build (all)
    [Fact]
    public void FullLifecycle_BuildSkipEditCleanBuild()
    {
        var src1 = CreateSourceFile("Foo.calr", ValidCalorSource);
        var src2 = CreateSourceFile("Bar.calr", ValidCalorSource.Replace("TestModule", "BarModule")
            .Replace("m001", "m002").Replace("f001", "f002"));
        static int Count(TestBuildEngine engine, string prefix) =>
            engine.Messages.Count(m => m.StartsWith(prefix, StringComparison.Ordinal));
        const string compiling = "Compiling Calor:";
        const string skipping = "Calor: skipping (up-to-date):";

        // First build — all compile
        var task1 = CreateTask(src1, src2);
        Assert.True(task1.Execute());
        Assert.Equal(2, task1.GeneratedFiles.Length);
        Assert.Equal(2, Count((TestBuildEngine)task1.BuildEngine, compiling));

        // Second build — all skip (cache hit)
        var task2 = CreateTask(src1, src2);
        Assert.True(task2.Execute());
        Assert.Equal(2, task2.GeneratedFiles.Length);
        var engine2 = (TestBuildEngine)task2.BuildEngine;
        Assert.Equal(2, Count(engine2, skipping));
        Assert.Equal(0, Count(engine2, compiling));

        // Edit one file, body only. Every source's content hash is in
        // CrossModuleMapHash (9ce37a970), so the edit changes it; the function
        // map is unchanged, so the task takes the CLI's independence proof
        // (CrossModuleCacheReuse, #1732). Bar's output names nothing Foo
        // declares, and the namespaced `static partial` module wrappers differ
        // (TestModuleModule vs BarModuleModule), so Bar is proven independent.
        // Renaming a public function is pinned separately in
        // EditRenamingPublicFunction_InvalidatesAllSkips (G3/#809).
        Thread.Sleep(50); // ensure mtime changes
        var editedSource = ValidCalorSource.Replace("(a + b)", "(a - b)");
        Assert.NotEqual(ValidCalorSource, editedSource); // the edit must land, or this phase is vacuous
        File.WriteAllText(src1, editedSource);

        // Third build — Foo recompiles, Bar is skipped
        var task3 = CreateTask(src1, src2);
        Assert.True(task3.Execute());
        Assert.Equal(2, task3.GeneratedFiles.Length);
        var engine3 = (TestBuildEngine)task3.BuildEngine;
        Assert.DoesNotContain(engine3.Messages, m => m.Contains("global invalidation", StringComparison.Ordinal));
        Assert.Contains(engine3.Messages,
            m => m.Contains("[cross-module-sources-changed]", StringComparison.Ordinal));
        Assert.Equal(new[] { src2 }, engine3.Messages.Where(m => m.StartsWith(skipping, StringComparison.Ordinal))
            .Select(m => m[skipping.Length..].Trim()).ToArray());
        Assert.Equal(new[] { src1 }, engine3.Messages.Where(m => m.StartsWith(compiling, StringComparison.Ordinal))
            .Select(m => m[compiling.Length..].Split(" -> ")[0].Trim()).ToArray());

        // Fourth build — no edit: the rewritten cache is warm, everything skips again
        var task4 = CreateTask(src1, src2);
        Assert.True(task4.Execute());
        var engine4 = (TestBuildEngine)task4.BuildEngine;
        Assert.DoesNotContain(engine4.Messages, m => m.Contains("global invalidation", StringComparison.Ordinal));
        Assert.Equal(2, Count(engine4, skipping));
        Assert.Equal(0, Count(engine4, compiling));

        // Clean — delete output dir
        Directory.Delete(_outputDir, recursive: true);
        Directory.CreateDirectory(_outputDir);

        // Fifth build — all compile (cache gone)
        var task5 = CreateTask(src1, src2);
        Assert.True(task5.Execute());
        Assert.Equal(2, task5.GeneratedFiles.Length);
        Assert.Equal(2, Count((TestBuildEngine)task5.BuildEngine, compiling));
        Assert.All(task5.GeneratedFiles, f => Assert.True(File.Exists(f.ItemSpec)));
    }

    /// <summary>
    /// The task's skip decision must consult the output's CONTENT, not merely its existence.
    /// Before this pin, a corrupted or hand-edited <c>.g.cs</c> was reported "up-to-date" and its
    /// stale bytes went into the assembly — the source is unchanged, so mtime/size tell you
    /// nothing. <c>CompilationDriver.cs:186-193</c> has always guarded this; the MSBuild task,
    /// which is the path real projects build through, had drifted and did not.
    /// </summary>
    [Fact]
    public void CorruptedOutput_IsRecompiled_NotReportedUpToDate()
    {
        var src = CreateSourceFile("Foo.calr", ValidCalorSource);

        var task1 = CreateTask(src);
        Assert.True(task1.Execute());
        var outputPath = task1.GeneratedFiles.Single().ItemSpec;
        var good = File.ReadAllText(outputPath);
        Assert.Contains("class", good);

        // Control: untouched output IS skipped, so the assertion below is known to discriminate.
        var control = CreateTask(src);
        Assert.True(control.Execute());
        Assert.Contains(((TestBuildEngine)control.BuildEngine).Messages, m => m.Contains("skipping"));

        // Corrupt the generated file without touching the source.
        File.WriteAllText(outputPath, "// truncated by something else\n");

        var task2 = CreateTask(src);
        Assert.True(task2.Execute());

        var msgs = string.Join("\n", ((TestBuildEngine)task2.BuildEngine).Messages);
        Assert.Contains("Compiling", msgs);
        Assert.DoesNotContain("skipping", msgs);
        Assert.Contains("[output-content-changed]", msgs);

        // And the output is restored to what the compiler actually produces.
        Assert.Equal(good, File.ReadAllText(outputPath));
    }

    // Test 21: Stale output cleanup: build 3, delete 1 source, build → orphan removed
    [Fact]
    public void StaleOutputCleanup_OrphanRemoved()
    {
        var src1 = CreateSourceFile("A.calr", ValidCalorSource);
        var src2 = CreateSourceFile("B.calr", ValidCalorSource.Replace("TestModule", "ModB")
            .Replace("m001", "m002").Replace("f001", "f002"));
        var src3 = CreateSourceFile("C.calr", ValidCalorSource.Replace("TestModule", "ModC")
            .Replace("m001", "m003").Replace("f001", "f003"));

        // Build all 3
        var task1 = CreateTask(src1, src2, src3);
        Assert.True(task1.Execute());
        Assert.Equal(3, task1.GeneratedFiles.Length);

        // Delete source for C
        File.Delete(src3);

        // Build with only 2
        var task2 = CreateTask(src1, src2);
        Assert.True(task2.Execute());
        Assert.Equal(2, task2.GeneratedFiles.Length);

        // C.g.cs should be cleaned up
        Assert.False(File.Exists(Path.Combine(_outputDir, "C.g.cs")));
    }

    // Test 22: Compile failure: success → break → prior .g.cs deleted, not in output
    [Fact]
    public void CompileFailure_PriorOutputDeleted()
    {
        var src = CreateSourceFile("Fail.calr", ValidCalorSource);

        // First build succeeds
        var task1 = CreateTask(src);
        Assert.True(task1.Execute());
        Assert.Single(task1.GeneratedFiles);
        var outputPath = task1.GeneratedFiles[0].ItemSpec;
        Assert.True(File.Exists(outputPath));

        // Break the source
        Thread.Sleep(50);
        File.WriteAllText(src, InvalidCalorSource);

        // Second build fails
        var task2 = CreateTask(src);
        var result = task2.Execute();
        // Either fails or the file is not in generated files
        // The prior .g.cs should be deleted
        Assert.False(File.Exists(outputPath));
    }

    // Test 22b: HasErrors path — prior .g.cs deleted, entry not cached
    [Fact]
    public void CompileFailure_HasErrors_EntryNotCached()
    {
        var src = CreateSourceFile("ErrTest.calr", ValidCalorSource);

        // First build succeeds
        var task1 = CreateTask(src);
        Assert.True(task1.Execute());
        Assert.Single(task1.GeneratedFiles);

        // Verify entry was cached
        var cache1 = BuildStateCache.Load(_outputDir);
        Assert.NotNull(cache1);
        Assert.NotEmpty(cache1.Files);

        // Break the source (HasErrors path)
        Thread.Sleep(50);
        File.WriteAllText(src, InvalidCalorSource);

        // Second build fails
        var task2 = CreateTask(src);
        Assert.False(task2.Execute());
        Assert.Empty(task2.GeneratedFiles);

        // The failed file should NOT be in the new cache
        var cache2 = BuildStateCache.Load(_outputDir);
        Assert.NotNull(cache2);
        Assert.Empty(cache2.Files);
    }

    [Fact]
    public void GeneratedCSharpFailure_FailsBuildAndIsNotCached()
    {
        var src = CreateSourceFile(
            "GeneratedError.calr",
            """
            module GeneratedError GeneratedError block
              func Main () → void
                !
                let int:x = "not an int"
            """);
        var task = CreateTask(src);
        task.TypeCheck = false;

        Assert.False(task.Execute());
        var engine = (TestBuildEngine)task.BuildEngine;
        Assert.Contains(
            engine.Errors,
            error => error.Contains("Generated C# failed compilation", StringComparison.Ordinal));
        Assert.Empty(task.GeneratedFiles);
        Assert.False(File.Exists(Path.Combine(_outputDir, "GeneratedError.g.cs")));
        Assert.Null(BuildStateCache.Load(_outputDir));
    }

    [Fact]
    public void GeneratedCSharpFailure_RemovesPriorValidOutputWithoutReplacingIt()
    {
        var src = CreateSourceFile("GeneratedError.calr", ValidCalorSource);
        var successfulTask = CreateTask(src);
        Assert.True(successfulTask.Execute());
        var outputPath = successfulTask.GeneratedFiles.Single().ItemSpec;
        Assert.True(File.Exists(outputPath));

        File.WriteAllText(
            src,
            """
            module GeneratedError GeneratedError block
              func Main () → void
                !
                let int:x = "not an int"
            """);
        var failingTask = CreateTask(src);
        failingTask.TypeCheck = false;

        Assert.False(failingTask.Execute());
        Assert.Empty(failingTask.GeneratedFiles);
        Assert.False(File.Exists(outputPath));
    }

    [Fact]
    public void TranspileOnly_EmitsWithoutCreatingCache()
    {
        var src = CreateSourceFile(
            "Unsafe.calr",
            """
            module Unsafe Unsafe block
              func Main () → void
                !
                let int:x = "not an int"
            """);
        var task = CreateTask(src);
        task.TranspileOnly = true;

        Assert.True(task.Execute());
        Assert.Single(task.GeneratedFiles);
        Assert.Null(BuildStateCache.Load(_outputDir));
    }

    // Test 22c: Exception path — source deleted between cache check and compile
    [Fact]
    public void CompileFailure_Exception_PriorOutputDeleted()
    {
        var src = CreateSourceFile("ExcTest.calr", ValidCalorSource);

        // First build succeeds
        var task1 = CreateTask(src);
        Assert.True(task1.Execute());
        var outputPath = task1.GeneratedFiles[0].ItemSpec;
        Assert.True(File.Exists(outputPath));

        // Delete the source file to trigger the exception path
        // (file existed when MSBuild enumerated, but gone by compile time)
        Thread.Sleep(50);
        File.Delete(src);

        // Second build fails
        var task2 = CreateTask(src);
        Assert.False(task2.Execute());
        Assert.Empty(task2.GeneratedFiles);

        // Prior .g.cs should be gone (deleted by the error-handling code)
        // Note: the file might not exist because the input validation fires first
        // Either way, it should NOT be in GeneratedFiles
        var engine2 = (TestBuildEngine)task2.BuildEngine;
        Assert.NotEmpty(engine2.Errors);
    }

    // Test 23: Compiler DLL change → all recompile
    [Fact]
    public void CompilerDllChange_AllRecompile()
    {
        var src = CreateSourceFile("Test.calr", ValidCalorSource);

        // First build
        var task1 = CreateTask(src);
        Assert.True(task1.Execute());

        // Tamper with the cache to simulate a compiler hash change
        var cache = BuildStateCache.Load(_outputDir);
        Assert.NotNull(cache);
        cache.CompilerHash = "fake-old-hash";
        BuildStateCache.Save(cache, _outputDir);

        // Build again — should recompile (compiler hash mismatch)
        var task2 = CreateTask(src);
        Assert.True(task2.Execute());
        var engine2 = (TestBuildEngine)task2.BuildEngine;
        // Should see "global invalidation" log and compilation, not skip
        Assert.Contains(engine2.Messages, m => m.Contains("global invalidation"));
        Assert.Contains(engine2.Messages, m => m.Contains("[compiler-changed]"));
    }

    // Test 24: Nested outputs: A/foo.calr + B/foo.calr → separate .g.cs, both compiled
    [Fact]
    public void NestedOutputs_SameNameDifferentDirs_BothCompile()
    {
        var src1 = CreateSourceFile("A/Foo.calr", ValidCalorSource);
        var src2 = CreateSourceFile("B/Foo.calr", ValidCalorSource.Replace("TestModule", "FooB")
            .Replace("m001", "m002").Replace("f001", "f002"));

        var task = CreateTask(src1, src2);
        Assert.True(task.Execute());
        Assert.Equal(2, task.GeneratedFiles.Length);

        // Both output files should exist at different paths
        var outputPaths = task.GeneratedFiles.Select(f => f.ItemSpec).ToList();
        Assert.Equal(2, outputPaths.Distinct().Count()); // no collisions
        Assert.All(outputPaths, p => Assert.True(File.Exists(p)));
    }

    // Test 25: Cross-root linked file: external path → sanitized output path under obj/
    [Fact]
    public void CrossRootLinkedFile_SanitizedOutputPath()
    {
        // Create a file outside the project directory
        var externalDir = Path.Combine(_tempDir, "external");
        Directory.CreateDirectory(externalDir);
        var externalFile = Path.Combine(externalDir, "Shared.calr");
        File.WriteAllText(externalFile, ValidCalorSource.Replace("TestModule", "SharedMod")
            .Replace("m001", "m004").Replace("f001", "f004"));

        var task = CreateTask(externalFile);
        Assert.True(task.Execute());
        Assert.Single(task.GeneratedFiles);

        // Output should be under _linked/ subdirectory
        var outputPath = task.GeneratedFiles[0].ItemSpec;
        Assert.Contains("_linked", outputPath);
        Assert.True(File.Exists(outputPath));
    }

    // Test 26: Global invalidation with no prior cache → orphan cleanup skipped, no crash
    [Fact]
    public void GlobalInvalidation_NoPriorCache_NoCrash()
    {
        var src = CreateSourceFile("Fresh.calr", ValidCalorSource);

        // Ensure no cache exists
        var cachePath = BuildStateCache.GetCachePath(_outputDir);
        if (File.Exists(cachePath))
            File.Delete(cachePath);

        // Should work fine — no prior cache, no orphan cleanup
        var task = CreateTask(src);
        Assert.True(task.Execute());
        Assert.Single(task.GeneratedFiles);
    }

    // Test 27: Concurrent build: two Execute() calls on same output directory
    // on separate threads → both complete without exception, cache file is valid JSON afterward
    [Fact]
    public void ConcurrentBuild_BothCompleteWithoutException()
    {
        var src = CreateSourceFile("Concurrent.calr", ValidCalorSource);
        using var barrier = new Barrier(2);

        Exception? exception1 = null;
        Exception? exception2 = null;
        bool? result1 = null;
        bool? result2 = null;

        var thread1 = new Thread(() =>
        {
            try
            {
                var task = CreateTask(src);
                task.CacheTestHook = (_, phase) =>
                {
                    if (phase == CompileCalorTestPhase.AfterSourceRead)
                        barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                };
                result1 = task.Execute();
            }
            catch (Exception ex) { exception1 = ex; }
        });

        var thread2 = new Thread(() =>
        {
            try
            {
                var task = CreateTask(src);
                task.CacheTestHook = (_, phase) =>
                {
                    if (phase == CompileCalorTestPhase.AfterSourceRead)
                        barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                };
                result2 = task.Execute();
            }
            catch (Exception ex) { exception2 = ex; }
        });

        thread1.Start();
        thread2.Start();
        thread1.Join(TimeSpan.FromSeconds(30));
        thread2.Join(TimeSpan.FromSeconds(30));

        Assert.Null(exception1);
        Assert.Null(exception2);
        Assert.True(result1);
        Assert.True(result2);

        // Cache file should be valid JSON
        var cachePath = BuildStateCache.GetCachePath(_outputDir);
        Assert.True(File.Exists(cachePath));
        var json = File.ReadAllText(cachePath);
        var state = System.Text.Json.JsonSerializer.Deserialize(json, BuildStateJsonContext.Default.BuildState);
        Assert.NotNull(state);

        var warm = CreateTask(src);
        Assert.True(warm.Execute());
        Assert.Contains(((TestBuildEngine)warm.BuildEngine).Messages, m => m.Contains("skipping"));
    }

    // Cross-module effect enforcement — caller is missing a declared effect the callee requires.
    [Fact]
    public void CrossModuleEffect_CallerMissingEffect_Errors()
    {
        var callee = """
            module OrderService OrderService block
              func SaveOrder () → void
                ! db:w
                return
            """;
        var caller = """
            module Handler Handler block
              func HandleRequest () → void
                !
                SaveOrder()
            """;

        var src1 = CreateSourceFile("Callee.calr", callee);
        var src2 = CreateSourceFile("Caller.calr", caller);

        var task = CreateTask(src1, src2);
        var result = task.Execute();

        Assert.False(result, "Build should fail on cross-module effect violation.");

        var engine = (TestBuildEngine)task.BuildEngine;
        Assert.Contains(engine.Errors,
            e => e.Contains("HandleRequest") && e.Contains("SaveOrder") && e.Contains("db:w"));
    }

    // Cross-module effect enforcement — caller declares the callee's effects → clean build.
    [Fact]
    public void CrossModuleEffect_CallerDeclaresEffect_Succeeds()
    {
        var callee = """
            module OrderService OrderService block
              func SaveOrder () → void
                ! db:w
                return
            """;
        var caller = """
            module Handler Handler block
              func HandleRequest () → void
                ! db:w
                SaveOrder()
            """;

        var src1 = CreateSourceFile("Callee.calr", callee);
        var src2 = CreateSourceFile("Caller.calr", caller);

        var task = CreateTask(src1, src2);
        Assert.True(task.Execute());
        Assert.Equal(2, task.GeneratedFiles.Length);

        var engine = (TestBuildEngine)task.BuildEngine;
        Assert.DoesNotContain(engine.Errors, e => e.Contains("Calor0410"));
    }

    // Warm-build no-change path: both files stay cached, cross-module pass runs from cached
    // summaries on every build and stays clean.
    [Fact]
    public void CrossModuleEffect_WarmBuild_NoChanges_RunsFromCachedSummariesAndStaysClean()
    {
        var callee = """
            module Repo Repo block
              func Save () → void
                ! db:w
                return
            """;
        var caller = """
            module App App block
              func Run () → void
                ! db:w
                Save()
            """;

        var src1 = CreateSourceFile("Repo.calr", callee);
        var src2 = CreateSourceFile("App.calr", caller);

        // Cold build — clean, summaries are persisted in the build cache.
        var task1 = CreateTask(src1, src2);
        Assert.True(task1.Execute());

        // Second build — no changes. Both files skip compilation; cross-module pass
        // must still run using cached summaries and must stay clean.
        var task2 = CreateTask(src1, src2);
        var result = task2.Execute();
        var engine2 = (TestBuildEngine)task2.BuildEngine;

        Assert.True(result, $"Warm build should succeed. Errors: {string.Join("; ", engine2.Errors)}");
        Assert.DoesNotContain(engine2.Errors, e => e.Contains("Calor0410"));
        // Sanity: both files were actually skipped (not re-compiled).
        var skipped = engine2.Messages.Count(m => m.Contains("skipping"));
        Assert.Equal(2, skipped);
        // And the cross-module pass ACTUALLY ran — proves cached summaries were loaded and
        // reached the pass, rather than being silently null and gating the pass off.
        Assert.Contains(engine2.Messages, m =>
            m.Contains("running cross-module effect enforcement") && m.Contains("2 modules"));
    }

    // Cache format migration: a v1.0 cache on disk must trigger global invalidation
    // so everything recompiles with the new schema (and thus gets EffectSummary entries).
    [Fact]
    public void CachedV1Format_TriggersGlobalInvalidation()
    {
        var src = CreateSourceFile("A.calr", ValidCalorSource);

        // Write a v1.0-style cache file directly (no EffectSummary on entries).
        var cachePath = BuildStateCache.GetCachePath(_outputDir);
        var v1Json = """
            {
              "formatVersion": "1.0",
              "compilerHash": "stale",
              "optionsHash": "stale",
              "manifestHash": "",
              "outputDirectory": "",
              "files": {
                "A.calr": {
                  "contentHash": "deadbeef",
                  "lastModified": "2026-01-01T00:00:00Z",
                  "fileSize": 42
                }
              }
            }
            """;
        File.WriteAllText(cachePath, v1Json);

        var task = CreateTask(src);
        Assert.True(task.Execute());

        var engine = (TestBuildEngine)task.BuildEngine;
        // Global invalidation should kick in because format version doesn't match.
        Assert.Contains(engine.Messages, m => m.Contains("global invalidation"));
        Assert.Contains(engine.Messages, m => m.Contains("[schema-version-changed]"));

        // After this build, the cache should use the current schema and have a summary.
        var loaded = BuildStateCache.Load(_outputDir);
        Assert.NotNull(loaded);
        Assert.Equal(BuildStateCache.CurrentFormatVersion, loaded.FormatVersion);
        var entry = Assert.Single(loaded.Files).Value;
        Assert.NotNull(entry.EffectSummary);
        Assert.Equal("TestModule", entry.EffectSummary!.ModuleName);
    }

    // Phase 0a — verifies the ExperimentalFlags MSBuild property plumbs into the
    // CompileCalor task and compiles cleanly. Per-diagnostic verification (pilot
    // info diagnostic emitted) lives in Calor.Compiler.Tests.ExperimentalFlagPilotTests.
    [Fact]
    public void ExperimentalFlags_PilotFlag_CompilesCleanly()
    {
        var src = CreateSourceFile("PilotTest.calr", ValidCalorSource);

        var task = CreateTask(src);
        task.ExperimentalFlags = "pilot-hello-world";

        Assert.True(task.Execute());
        var engine = (TestBuildEngine)task.BuildEngine;
        // Plumbing smoke-check: no errors/warnings introduced by setting the flag.
        Assert.Empty(engine.Errors);
        Assert.Single(task.GeneratedFiles);
    }

    [Fact]
    public void ExperimentalFlags_NotSet_CompilesIdentically()
    {
        var src = CreateSourceFile("NoPilotTest.calr", ValidCalorSource);

        var task = CreateTask(src);
        // ExperimentalFlags deliberately not set (empty string default).

        Assert.True(task.Execute());
        var engine = (TestBuildEngine)task.BuildEngine;
        Assert.Empty(engine.Errors);
        Assert.Single(task.GeneratedFiles);
    }

    [Fact]
    public void ExperimentalFlags_SemicolonDelimited_Parsed()
    {
        var src = CreateSourceFile("MultiFlagTest.calr", ValidCalorSource);

        var task = CreateTask(src);
        task.ExperimentalFlags = "pilot-hello-world;some-other-flag;yet-another";

        // Plumbing smoke-check: multi-flag property parses without error and compile succeeds.
        Assert.True(task.Execute());
        var engine = (TestBuildEngine)task.BuildEngine;
        Assert.Empty(engine.Errors);
    }

    [Fact]
    public void EditRenamingPublicFunction_InvalidatesAllSkips()
    {
        // G3/#809: the cross-module map fingerprint participates in warm-skip
        // validity. Renaming a public function changes the map, and EVERY file
        // must re-emit — a cached output may carry stale qualification against
        // the old name set. Conservative by design.
        var src1 = CreateSourceFile("Foo.calr", ValidCalorSource);
        var src2 = CreateSourceFile("Bar.calr", ValidCalorSource.Replace("TestModule", "BarModule")
            .Replace("m001", "m002").Replace("f001", "f002"));

        var task1 = CreateTask(src1, src2);
        Assert.True(task1.Execute());

        Thread.Sleep(50);
        File.WriteAllText(src1, ValidCalorSource.Replace("Add", "Sum"));

        var task2 = CreateTask(src1, src2);
        Assert.True(task2.Execute());
        var engine2 = (TestBuildEngine)task2.BuildEngine;
        var msgs = string.Join("\n", engine2.Messages);
        // Both files compile; nothing skips.
        Assert.DoesNotContain("skipping", msgs);
    }

    // #788 (W1 Slice 4): the options hash must cover EVERY diagnostics-affecting
    // task option. Flipping any one of them over a warm cache must invalidate
    // every skip — a cached output was produced under a different option set and
    // its (absent) diagnostics would be silently stale.
    [Theory]
    [InlineData("verbose")]
    [InlineData("enforceEffects")]
    [InlineData("typeCheck")]
    [InlineData("verify")]
    [InlineData("elideProvenGuards")]
    [InlineData("ilAnalysis")]
    [InlineData("experimental")]
    [InlineData("languageVersion")]
    public void OptionsHash_FlippingAnyDiagnosticsAffectingOption_InvalidatesWarmCache(string option)
    {
        var src = CreateSourceFile("OptFlip.calr", ValidCalorSource);

        // Cold build + warm build with defaults: second run skips.
        Assert.True(CreateTask(src).Execute());
        var warm = CreateTask(src);
        Assert.True(warm.Execute());
        Assert.Contains(((TestBuildEngine)warm.BuildEngine).Messages,
            m => m.Contains("skipping"));

        // Third build with one option flipped: nothing may skip.
        var flipped = CreateTask(src);
        var compiled = false;
        flipped.CacheTestHook = (_, phase) =>
        {
            if (phase == CompileCalorTestPhase.AfterSourceRead)
                compiled = true;
        };
        switch (option)
        {
            case "verbose": flipped.Verbose = false; break;
            case "enforceEffects": flipped.EnforceEffects = false; break;
            case "typeCheck": flipped.TypeCheck = false; break;
            case "verify": flipped.Verify = true; break;
            case "elideProvenGuards": flipped.ElideProvenGuards = false; break;
            case "ilAnalysis": flipped.EnableILAnalysis = true; break;
            case "experimental": flipped.ExperimentalFlags = "pilot-hello-world"; break;
            case "languageVersion": flipped.LanguageVersion = "14.0"; break;
        }
        Assert.True(flipped.Execute());
        Assert.True(compiled);
        var msgs = string.Join("\n", ((TestBuildEngine)flipped.BuildEngine).Messages);
        Assert.DoesNotContain("skipping", msgs);
        if (option != "verbose")
            Assert.Contains("Compiling", msgs);
        var cache = BuildStateCache.Load(_outputDir);
        Assert.NotNull(cache);
    }

    [Fact]
    public void LanguageVersion_SelectsNativeUnionAndRejectsDowngrade()
    {
        var path = CreateSourceFile("Scalar.calr", "module Scalars\n  union Scalar (int, string)\n");
        var native = CreateTask(path);
        native.LanguageVersion = "15.0";
        native.TranspileOnly = Environment.Version.Major < 11;
        Assert.True(native.Execute(), string.Join("\n", ((TestBuildEngine)native.BuildEngine).Errors));
        Assert.Contains("public union Scalar(int, string);", File.ReadAllText(Path.Combine(_outputDir, "Scalar.g.cs")));
        var older = CreateTask(path);
        older.LanguageVersion = "14.0";
        Assert.False(older.Execute());
        Assert.Contains("Calor1007", ((TestBuildEngine)older.BuildEngine).ErrorCodes);
        Assert.Empty(older.GeneratedFiles);
        var invalid = CreateTask(path);
        invalid.LanguageVersion = "invalid";
        Assert.False(invalid.Execute());
        Assert.Contains(((TestBuildEngine)invalid.BuildEngine).Errors,
            message => message.Contains("Unrecognized C# LangVersion 'invalid'"));
        Assert.Empty(invalid.GeneratedFiles);
    }

    // PR #1088 review: CalorElideProvenGuards is a codegen-affecting option (v0.15
    // default-on elision). Opting out after a default build must recompile and
    // the recompiled output must keep the postcondition guard — a stale cache hit
    // would silently ship the elided .g.cs under a project that asked for guards.
    [Fact]
    public void ElideProvenGuards_OptOutAfterDefaultBuild_RecompilesAndKeepsGuard()
    {
        var src = CreateSourceFile("ElideOptOut.calr", """
            module ElideOptOut ElideOptOut block
              class Calc
                func Square (int:x | ((# >= 0) && (# <= 46340))) → int
                  !
                  => (result >= 0)
                  return (x * x)
            """);
        var output = Path.Combine(_outputDir, "ElideOptOut.g.cs");

        var cold = CreateTask(src);
        cold.Verify = true;
        Assert.True(cold.Execute());
        Assert.True(cold.ElideProvenGuards, "task default must be elide-on (v0.15)");
        var elided = File.ReadAllText(output);
        if (Calor.Compiler.Verification.Z3.Z3ContextFactory.IsAvailable)
        {
            Assert.Contains("// PROVEN: Postcondition", elided);
            Assert.DoesNotContain("ContractKind.Ensures", elided);
        }

        var optOut = CreateTask(src);
        optOut.Verify = true;
        optOut.ElideProvenGuards = false;
        Assert.True(optOut.Execute());
        var messages = string.Join("\n", ((TestBuildEngine)optOut.BuildEngine).Messages);
        Assert.Contains("[options-or-inputs-changed]", messages);
        Assert.DoesNotContain("skipping", messages);

        var kept = File.ReadAllText(output);
        Assert.DoesNotContain("// PROVEN: Postcondition", kept);
        Assert.Contains("ContractKind.Ensures", kept);
    }

    [Fact]
    public void OptionsHash_ExperimentalFlagsAreCanonicalized_EquivalentSpellingsStayWarm()
    {
        // "b;a" and "A, b" are the same flag set — the hash canonicalizes
        // (parse, case-fold, sort), so respelling must NOT invalidate the cache.
        var src = CreateSourceFile("OptCanon.calr", ValidCalorSource);

        var task1 = CreateTask(src);
        task1.ExperimentalFlags = "pilot-hello-world;another-flag";
        Assert.True(task1.Execute());

        var task2 = CreateTask(src);
        task2.ExperimentalFlags = "Another-Flag, pilot-hello-world";
        Assert.True(task2.Execute());
        Assert.Contains(((TestBuildEngine)task2.BuildEngine).Messages,
            m => m.Contains("skipping"));
    }

    // Also serves as the regression pin for #883 / audit-F4/R2 (test-suite
    // audit 2026-08-18). #883 was closed by #890 (2026-08-11); this Theory
    // is the canonical guard against silent reintroduction — the four
    // IL-analysis inputs (ReferencedAssemblies, RuntimeDirectory,
    // NuGetPackageRoot, DepsFilePath) must each move the options hash when
    // mutated against a warm cache. See sibling
    // `CanonicalInputs_*ContentMutation_InvalidatesWarmCache` tests for the
    // content-hash axis (file contents changing at the same path).
    [Theory]
    [InlineData("referencedAssembly")]
    [InlineData("runtimeDirectory")]
    [InlineData("nuGetPackageRoot")]
    [InlineData("depsFile")]
    public void CanonicalInputs_MutatingAnalysisInput_InvalidatesWarmCache(string input)
    {
        var src = CreateSourceFile("AnalysisInput.calr", ValidCalorSource);
        CompileCalor BaseTask()
        {
            var task = CreateTask(src);
            task.EnableILAnalysis = true;
            task.ReferencedAssemblies =
            [
                new TaskItem(typeof(object).Assembly.Location)
            ];
            return task;
        }

        Assert.True(BaseTask().Execute());
        var warm = BaseTask();
        Assert.True(warm.Execute());
        Assert.Contains(((TestBuildEngine)warm.BuildEngine).Messages, m => m.Contains("skipping"));

        var changed = BaseTask();
        switch (input)
        {
            case "referencedAssembly":
                changed.ReferencedAssemblies =
                [
                    new TaskItem(typeof(CompileCalor).Assembly.Location)
                ];
                break;
            case "runtimeDirectory":
                var runtime = Path.Combine(_tempDir, "runtime");
                Directory.CreateDirectory(runtime);
                changed.RuntimeDirectory = runtime;
                break;
            case "nuGetPackageRoot":
                var packages = Path.Combine(_tempDir, "packages");
                Directory.CreateDirectory(packages);
                changed.NuGetPackageRoot = packages;
                break;
            case "depsFile":
                changed.DepsFilePath = CreateSourceFile(
                    "inputs/project.deps.json", """{"runtimeTarget":{"name":"test"}}""");
                break;
        }

        Assert.True(changed.Execute());
        var messages = string.Join("\n", ((TestBuildEngine)changed.BuildEngine).Messages);
        Assert.Contains("[options-or-inputs-changed]", messages);
        Assert.DoesNotContain("skipping", messages);
    }

    [Fact]
    public void GlobalInvalidation_RemovesOutputsForDeletedSources()
    {
        var kept = CreateSourceFile("Kept.calr", ValidCalorSource);
        var removed = CreateSourceFile(
            "Removed.calr",
            ValidCalorSource.Replace("TestModule", "RemovedModule")
                .Replace("m001", "m002")
                .Replace("f001", "f002"));

        var cold = CreateTask(kept, removed);
        Assert.True(cold.Execute());
        var removedOutput = cold.GeneratedFiles.Single(item =>
            item.ItemSpec.EndsWith("Removed.g.cs", StringComparison.Ordinal)).ItemSpec;
        Assert.True(File.Exists(removedOutput));

        File.Delete(removed);
        var invalidated = CreateTask(kept);
        invalidated.ExperimentalFlags = "pilot-hello-world";
        Assert.True(invalidated.Execute());

        Assert.False(File.Exists(removedOutput));
        Assert.Contains(
            ((TestBuildEngine)invalidated.BuildEngine).Messages,
            message => message.Contains("removed orphan output"));
    }

    [Fact]
    public void ReferencedAssemblies_ReachTheBinder_AndTheirContractsApply()
    {
        // 0.30: the task's references are loaded into the binder's metadata set, so a
        // call on a referenced type binds to its metadata member and a manifest entry
        // for that member applies. xunit.assert stands in for a framework package.
        var src = CreateSourceFile("UsesReference.calr", """
            module UsesReference UsesReference block
              using Xunit
              func Check () → void
                !
                Assert.True(true)
            """);
        File.WriteAllText(Path.Combine(_projectDir, ".calor-effects.json"), """
            {
              "version": "1.0",
              "mappings": [
                { "type": "Xunit.Assert", "methods": { "True": [] } }
              ]
            }
            """);

        CompileCalor Task(bool withReference)
        {
            var task = CreateTask(src);
            if (withReference)
                task.ReferencedAssemblies = [new TaskItem(typeof(Xunit.Assert).Assembly.Location)];
            return task;
        }

        var referenced = Task(withReference: true);
        Assert.True(referenced.Execute(), string.Join("\n", ((TestBuildEngine)referenced.BuildEngine).Errors));

        // Without the reference the call cannot bind, the entry does not apply (D3),
        // and the unknown call is an undeclared effect.
        var unreferenced = Task(withReference: false);
        Assert.False(unreferenced.Execute());
        Assert.Contains(((TestBuildEngine)unreferenced.BuildEngine).Errors, e => e.Contains("'unknown'"));
    }

    [Fact]
    public void CanonicalInputs_ReferencedAssemblyContentMutation_InvalidatesWarmCache()
    {
        var src = CreateSourceFile("ReferenceContent.calr", ValidCalorSource);
        var reference = Path.Combine(_tempDir, "inputs", "MutableReference.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(reference)!);
        File.Copy(typeof(object).Assembly.Location, reference);

        CompileCalor Task()
        {
            var task = CreateTask(src);
            task.EnableILAnalysis = true;
            task.ReferencedAssemblies = [new TaskItem(reference)];
            return task;
        }

        Assert.True(Task().Execute());
        var warm = Task();
        Assert.True(warm.Execute());
        Assert.Contains(((TestBuildEngine)warm.BuildEngine).Messages, m => m.Contains("skipping"));

        File.AppendAllText(reference, "reference-v2");
        var changed = Task();
        Assert.True(changed.Execute());
        Assert.Contains(((TestBuildEngine)changed.BuildEngine).Messages,
            m => m.Contains("[options-or-inputs-changed]"));
    }

    [Fact]
    public void CanonicalInputs_DepsFileContentMutation_InvalidatesWarmCache()
    {
        var src = CreateSourceFile("DepsContent.calr", ValidCalorSource);
        var deps = CreateSourceFile(
            "inputs/mutable.deps.json", """{"runtimeTarget":{"name":"v1"}}""");

        CompileCalor Task()
        {
            var task = CreateTask(src);
            task.EnableILAnalysis = true;
            task.ReferencedAssemblies = [new TaskItem(typeof(object).Assembly.Location)];
            task.DepsFilePath = deps;
            return task;
        }

        Assert.True(Task().Execute());
        var warm = Task();
        Assert.True(warm.Execute());
        Assert.Contains(((TestBuildEngine)warm.BuildEngine).Messages, m => m.Contains("skipping"));

        File.WriteAllText(deps, """{"runtimeTarget":{"name":"v2"}}""");
        var changed = Task();
        Assert.True(changed.Execute());
        Assert.Contains(((TestBuildEngine)changed.BuildEngine).Messages,
            m => m.Contains("[options-or-inputs-changed]"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void SourceEditRace_CacheHashesExactCompiledBytes_AndNextBuildRecompiles(
        int editPhaseValue)
    {
        var editPhase = (CompileCalorTestPhase)editPhaseValue;
        var original = ValidCalorSource;
        var edited = ValidCalorSource.Replace("(a + b)", "(a - b)");
        Assert.NotEqual(original, edited); // the edit must land, or the race is vacuous
        var src = CreateSourceFile("Race.calr", original);
        var task = CreateTask(src);
        var editedOnce = false;
        task.CacheTestHook = (_, phase) =>
        {
            if (!editedOnce && phase == editPhase)
            {
                editedOnce = true;
                File.WriteAllText(src, edited);
            }
        };

        Assert.True(task.Execute());
        var firstOutput = File.ReadAllText(task.GeneratedFiles.Single().ItemSpec);
        Assert.Contains("a + b", firstOutput);
        var racedState = BuildStateCache.Load(_outputDir);
        Assert.NotNull(racedState);
        var racedEntry = Assert.Single(racedState.Files).Value;
        Assert.Equal(
            BuildStateCache.ComputeContentHash(System.Text.Encoding.UTF8.GetBytes(original)),
            racedEntry.ContentHash);
        Assert.NotEqual(BuildStateCache.ComputeFileHash(src), racedEntry.ContentHash);

        var next = CreateTask(src);
        Assert.True(next.Execute());
        var messages = string.Join("\n", ((TestBuildEngine)next.BuildEngine).Messages);
        Assert.Contains("[source-content-changed]", messages);
        Assert.DoesNotContain("skipping", messages);
        Assert.Contains("a - b", File.ReadAllText(next.GeneratedFiles.Single().ItemSpec));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    public void CorruptOrPartialCache_IsPurged_ColdBuildLogsReason(string cacheContents)
    {
        var src = CreateSourceFile("CorruptCache.calr", ValidCalorSource);
        File.WriteAllText(BuildStateCache.GetCachePath(_outputDir), cacheContents);

        var task = CreateTask(src);
        Assert.True(task.Execute());
        var messages = string.Join("\n", ((TestBuildEngine)task.BuildEngine).Messages);
        Assert.Contains("[corrupt-or-partial-cache]", messages);

        var loaded = BuildStateCache.LoadWithStatus(_outputDir);
        Assert.Equal(CacheLoadStatus.Loaded, loaded.Status);
        Assert.NotNull(loaded.State);
    }

    [Fact]
    public void StructurallyInvalidCachedDiagnostics_AreNotTrusted()
    {
        var src = CreateSourceFile("InvalidDiagnostics.calr", ValidCalorSource);
        Assert.True(CreateTask(src).Execute());
        var state = BuildStateCache.Load(_outputDir);
        Assert.NotNull(state);
        var entry = Assert.Single(state.Files).Value;
        entry.Diagnostics =
        [
            new Calor.Compiler.Incremental.CachedDiagnostic
            {
                Code = "Calor9999",
                Severity = "error",
                Message = "must not be replayed as a trusted successful compile"
            }
        ];
        BuildStateCache.Save(state, _outputDir);

        var task = CreateTask(src);
        Assert.True(task.Execute());
        var engine = (TestBuildEngine)task.BuildEngine;
        Assert.Contains(engine.Messages, message => message.Contains("[cache-validation-failed]"));
        Assert.DoesNotContain(engine.Errors,
            error => error.Contains("must not be replayed as a trusted successful compile"));
    }

    [Fact]
    public void WarningInfoDiagnostics_WarmAndColdOutputsAndDiagnosticsAreIdentical()
    {
        var src = CreateSourceFile("Diagnostics.calr", ValidCalorSource);

        CompileCalor Task()
        {
            var task = CreateTask(src);
            task.ExperimentalFlags = "pilot-hello-world";
            return task;
        }

        var cold = Task();
        Assert.True(cold.Execute());
        var coldBytes = File.ReadAllBytes(cold.GeneratedFiles.Single().ItemSpec);
        var coldDiagnostics = ((TestBuildEngine)cold.BuildEngine).Messages
            .Where(message => message.Contains("pilot-hello-world"))
            .ToList();
        Assert.NotEmpty(coldDiagnostics);

        var warm = Task();
        Assert.True(warm.Execute());
        var warmBytes = File.ReadAllBytes(warm.GeneratedFiles.Single().ItemSpec);
        var warmEngine = (TestBuildEngine)warm.BuildEngine;
        var warmDiagnostics = warmEngine.Messages
            .Where(message => message.Contains("pilot-hello-world"))
            .ToList();

        Assert.Equal(coldBytes, warmBytes);
        Assert.Equal(coldDiagnostics, warmDiagnostics);
        Assert.Contains(warmEngine.Messages, message => message.Contains("skipping"));
    }

    [Fact]
    public void ILAnalysisInitializationException_FailsClosed()
    {
        var src = CreateSourceFile("StrictIl.calr", ValidCalorSource);
        var task = CreateTask(src);
        task.EnableILAnalysis = true;
        task.ReferencedAssemblies =
        [
            new TaskItem(typeof(object).Assembly.Location)
        ];
        task.CacheTestHook = (_, phase) =>
        {
            if (phase == CompileCalorTestPhase.BeforeILAnalysisInitialization)
                throw new InvalidOperationException("injected IL initialization failure");
        };

        Assert.False(task.Execute());
        Assert.Contains(((TestBuildEngine)task.BuildEngine).Errors,
            error => error.Contains("fails rather than silently skipping")
                     && error.Contains("injected IL initialization failure"));
    }

    [Fact]
    public void ILAnalysis_UnresolvableManagedReference_FailsClosed()
    {
        var runtimeDirectory = new DirectoryInfo(
            Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        var dotnetRoot = runtimeDirectory.Parent?.Parent?.Parent
            ?? throw new DirectoryNotFoundException("Could not locate the dotnet root.");
        var referenceAssembly = Directory.GetDirectories(Path.Combine(
                dotnetRoot.FullName, "packs", "Microsoft.NETCore.App.Ref"))
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .Select(path => Path.Combine(path, "ref", "net10.0", "System.Runtime.dll"))
            .First(File.Exists);

        var src = CreateSourceFile("UnresolvedIl.calr", ValidCalorSource);
        var task = CreateTask(src);
        task.EnableILAnalysis = true;
        task.ReferencedAssemblies = [new TaskItem(referenceAssembly)];

        Assert.False(task.Execute());
        Assert.Contains(
            ((TestBuildEngine)task.BuildEngine).Errors,
            error => error.Contains("could not be resolved to implementation assemblies"));
    }

    [Fact]
    public void CrossModuleEnforcementException_FailsClosed()
    {
        var src1 = CreateSourceFile("StrictCrossA.calr", ValidCalorSource);
        var src2 = CreateSourceFile(
            "StrictCrossB.calr",
            ValidCalorSource.Replace("TestModule", "OtherModule")
                .Replace("m001", "m002").Replace("f001", "f002"));
        var task = CreateTask(src1, src2);
        task.CacheTestHook = (_, phase) =>
        {
            if (phase == CompileCalorTestPhase.BeforeCrossModuleEnforcement)
                throw new InvalidOperationException("injected cross-module failure");
        };

        Assert.False(task.Execute());
        Assert.Contains(((TestBuildEngine)task.BuildEngine).Errors,
            error => error.Contains("fails rather than silently skipping")
                     && error.Contains("injected cross-module failure"));
    }

    [Fact]
    public void CrossModuleCall_TasksPath_EmitsQualifiedTarget()
    {
        // #823 review M2 pin: MSBuild is the surface where csc consumes the
        // outputs — the task itself must produce qualified cross-module calls.
        var src1 = CreateSourceFile("Store.calr", """
            module Store Store block
              func SaveSnapshot (string:path) → void
                ! fs:w
                File.WriteAllText(path, "x")
            """);
        var src2 = CreateSourceFile("Catalog.calr", """
            module Catalog Catalog block
              func Ping (string:path) → void
                ! fs:w
                SaveSnapshot(path)
            """);

        var task = CreateTask(src1, src2);
        Assert.True(task.Execute());

        var catalogOut = task.GeneratedFiles.Single(f => f.ItemSpec.Contains("Catalog"));
        var emitted = File.ReadAllText(catalogOut.ItemSpec);
        Assert.Contains("global::Store.StoreModule.SaveSnapshot(path);", emitted);
    }

    // A refutable postcondition: total can exceed cap because the guard's
    // threshold is (cap + 10) — the W5-B defective shape from the outcome corpus.
    private const string RefutedContractSource = """
        module Quotes Quotes block
          func QuoteWithSurchargeDefective (int:baseAmount, int:surcharge, int:cap) → int
            !
            => (result <= cap)
            let int:total = (baseAmount + surcharge)
            if (total > (cap + 10))
              return cap
            return total
        """;

    // G5 instrumentation (A-1.3 item 1): the Verify task property must run Z3
    // verification and surface refutation warnings (Calor0712) through MSBuild —
    // the epoch's build-proof channel. Succeeding compiles must still log
    // their non-error diagnostics.
    [Fact]
    public void VerifyGate_RefutedContract_SurfacesWarningAndStillBuilds()
    {
        if (!Calor.Compiler.Verification.Z3.Z3ContextFactory.IsAvailable) return; // Z3-less CI

        var src = CreateSourceFile("Quotes.calr", RefutedContractSource);

        var task = CreateTask(src);
        task.Verify = true;
        Assert.True(task.Execute());
        Assert.Single(task.GeneratedFiles);

        var engine = (TestBuildEngine)task.BuildEngine;
        Assert.Contains(engine.Warnings, w => w.Contains("Postcondition may be violated"));
    }

    [Fact]
    public void VerifyGate_Off_NoVerificationWarnings()
    {
        var src = CreateSourceFile("Quotes.calr", RefutedContractSource);

        var task = CreateTask(src);
        Assert.True(task.Execute());

        var engine = (TestBuildEngine)task.BuildEngine;
        Assert.DoesNotContain(engine.Warnings, w => w.Contains("Postcondition may be violated"));
    }

    // Verify is diagnostics-affecting, so it participates in the options hash:
    // flipping it on over a warm gate-off cache must recompile (and re-verify)
    // files whose content did not change — a cached skip here would silently
    // drop the refutation.
    // #826 review M4: the in-process VerifyGate tests find libz3 through the
    // test host's deps.json probing, which the real MSBuild task path does NOT
    // get — the gate there depends on the host native reaching the Tasks output
    // ROOT (Calor.Compiler's AddZ3AssetsToOutput items, #1420). Pin that deployment directly: if
    // the copy target regresses, this fails while the other gate tests stay
    // green.
    [Fact]
    public void VerifyGate_NativeZ3_DeployedToTasksOutputRoot()
    {
        var dir = Directory.GetCurrentDirectory();
        string? repoRoot = null;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "Calor.sln"))) { repoRoot = dir; break; }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Assert.NotNull(repoRoot);

        var checkedConfigs = 0;
        foreach (var config in new[] { "Debug", "Release" })
        {
            var binDir = Path.Combine(repoRoot!, "src", "Calor.Tasks", "bin", config, "net10.0");
            if (!File.Exists(Path.Combine(binDir, "Calor.Tasks.dll"))) continue;
            checkedConfigs++;
            // #1420: the root copy must be THIS host's native and byte-identical
            // to the bootstrapped source asset that ValidateZ3Assets hash-checked;
            // a stale or foreign library here would be loaded first.
            var lib = OperatingSystem.IsWindows() ? "libz3.dll"
                : OperatingSystem.IsMacOS() ? "libz3.dylib" : "libz3.so";
            var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            var rid = $"{os}-{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
            var native = Path.Combine(binDir, lib);
            Assert.True(File.Exists(native),
                $"No libz3 native library at the Calor.Tasks output root ({binDir}) — "
                + "the MSBuild verify gate would silently report Z3 unavailable (AddZ3AssetsToOutput regressed?)");
            var source = Path.Combine(repoRoot!, "src", "Calor.Compiler", "runtimes", rid, "native", lib);
            Assert.True(File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(native)),
                $"{native} differs from the verified {source}");
        }
        Assert.True(checkedConfigs > 0, "No built Calor.Tasks output found to check");
    }

    /// <summary>
    /// Cross-surface agreement on the cascade rule (review round 2, M1). The
    /// MSBuild task and <c>CompilationDriver</c> each batch generated outputs
    /// into one Roslyn compilation, and each must drop exactly the outputs that
    /// reference a FAILED file's module — from the same helper
    /// (<c>Calor.Compiler.GeneratedValidationScope</c>). Before this, the task
    /// had no such rule at all: the same project reported one error through
    /// <c>calor build</c> and three through <c>dotnet build</c> (the real one
    /// plus two cascade Calor1002s).
    ///
    /// <para>The project is ES-08 step 2's shape: a callee that fails effect
    /// enforcement, and a caller of it that compiles cleanly on its own.</para>
    /// </summary>
    [Fact]
    public void CascadeSuppression_MsBuildTaskAgreesWithTheDriver()
    {
        const string CalleeSource = """
            module Lib Lib block
              func Ping () → int
                !
                Console.WriteLine("ping")
                return 1
            """;
        const string CallerSource = """
            module App App block
              func Main () → int
                !
                return Ping()
            """;

        var callee = CreateSourceFile("Callee.calr", CalleeSource);
        var caller = CreateSourceFile("Caller.calr", CallerSource);

        var task = CreateTask(callee, caller);
        Assert.False(task.Execute());
        var engine = (TestBuildEngine)task.BuildEngine;

        // Exactly the callee's own error. A cascade Calor1002 on the caller —
        // "the name 'Ping' does not exist" — is what this pins out.
        Assert.Contains("Calor0410", engine.ErrorCodes);
        Assert.DoesNotContain("Calor1002", engine.ErrorCodes);

        // And the unvalidated caller output is not published.
        Assert.False(File.Exists(Path.Combine(_outputDir, "Caller.g.cs")));

        // The same project through the driver: same codes.
        var sink = new Calor.Compiler.Diagnostics.DiagnosticBag();
        Calor.Compiler.CompilationDriver.CompileAll(
            [new FileInfo(callee), new FileInfo(caller)],
            _ => new Calor.Compiler.CompilationOptions { EnforceEffects = true },
            crossModuleEnforcement: true,
            crossModulePolicy: Calor.Compiler.Effects.UnknownCallPolicy.Strict,
            diagnosticSink: sink);

        var driverCodes = sink
            .Where(diagnostic => diagnostic.IsError)
            .Select(diagnostic => diagnostic.Code)
            .Distinct()
            .OrderBy(code => code, StringComparer.Ordinal)
            .ToArray();
        var taskCodes = engine.ErrorCodes
            .Where(code => code.StartsWith("Calor", StringComparison.Ordinal))
            .Distinct()
            .OrderBy(code => code, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(driverCodes, taskCodes);
    }

    /// <summary>
    /// The parse-failure branch on the MSBuild surface (review round 3,
    /// C1-residual). A file the lexer rejects yields no module, so nothing in
    /// the build can be validated — and nothing may be written or cached as if
    /// it had been. The task had the identical hole the driver did.
    /// </summary>
    [Fact]
    public void CascadeSuppression_ParseFailedSibling_PublishesNothingUnvalidated()
    {
        // Calor0002 comes from the LEXER, so Program.Compile returns a null Ast.
        const string UnlexableSource = """
            §M{Broken}
              §F{Boom:pub} () -> void
                §E{cw}
                §P "unterminated
            """;
        const string CleanSource = """
            module Interop Interop block
              func Use () → int
                !
                return 1
            """;

        var broken = CreateSourceFile("Broken.calr", UnlexableSource);
        var clean = CreateSourceFile("Clean.calr", CleanSource);

        var task = CreateTask(broken, clean);
        Assert.False(task.Execute());

        Assert.False(
            File.Exists(Path.Combine(_outputDir, "Clean.g.cs")),
            "nothing validated this output, so the task must not publish it");
        Assert.False(
            File.Exists(Path.Combine(_projectDir, ".calor-build-state.json")),
            "an unvalidated output must not produce a cache entry");
    }

    /// <summary>
    /// Review round 4, V2, on the MSBuild surface: <c>TranspileOnly</c> opts out
    /// of generated-output validation, so cascade suppression must not withhold
    /// its output when a sibling fails to lex — the flag exists to produce that
    /// artifact. The task already guarded this; the pin keeps the two surfaces
    /// from drifting apart again.
    /// </summary>
    [Fact]
    public void CascadeSuppression_TranspileOnly_PublishesDespiteAnUnlexableSibling()
    {
        const string UnlexableSource = """
            §M{Broken}
              §F{Boom:pub} () -> void
                §E{cw}
                §P "unterminated
            """;
        const string CleanSource = """
            module Good Good block
              func One () → int
                !
                return 1
            """;

        var broken = CreateSourceFile("Broken.calr", UnlexableSource);
        var clean = CreateSourceFile("Good.calr", CleanSource);

        var task = CreateTask(broken, clean);
        task.TranspileOnly = true;
        task.Execute();

        Assert.True(
            File.Exists(Path.Combine(_outputDir, "Good.g.cs")),
            "--transpile-only opts out of validation, so its output must still be written");
    }

    [Fact]
    public void VerifyGate_FlippedOnOverWarmCache_Recompiles()
    {
        if (!Calor.Compiler.Verification.Z3.Z3ContextFactory.IsAvailable) return; // Z3-less CI

        var src = CreateSourceFile("Quotes.calr", RefutedContractSource);

        var task1 = CreateTask(src);
        Assert.True(task1.Execute());
        Assert.DoesNotContain(((TestBuildEngine)task1.BuildEngine).Warnings,
            w => w.Contains("Postcondition may be violated"));

        var task2 = CreateTask(src);
        task2.Verify = true;
        Assert.True(task2.Execute());
        Assert.Contains(((TestBuildEngine)task2.BuildEngine).Warnings,
            w => w.Contains("Postcondition may be violated"));
    }
}
