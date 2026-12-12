using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Ids;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3.Cache;

namespace Calor.Compiler.Commands;

/// <summary>
/// CLI command that compiles Calor sources and runs tests against them:
/// <c>calor test file.calr</c> or <c>calor test dir/</c>. The sources are
/// materialized as a temporary class library; when the target directory has a
/// top-level tests/ folder of xUnit tests written as C# (tests/*.cs, the
/// benchmark-pair layout) or Calor (tests/*.calr), a generated xUnit project
/// referencing the library runs them via <c>dotnet test</c>. Calor tests are
/// compiled in the same compilation as the library sources, so cross-module calls
/// bind, and their generated C# goes into the test project. When no tests are
/// found, the library is still built to validate the generated C#, and the
/// command exits with <see cref="NoTestsExitCode"/>.
/// </summary>
public static class TestCommand
{
    /// <summary>
    /// Exit code when the target compiled and built but no tests were found —
    /// distinct from test failure (non-zero from dotnet test) and usage errors (2).
    /// </summary>
    public const int NoTestsExitCode = 3;

    internal const string NoTestsLayout = "expected tests/*.cs or tests/*.calr in the target directory";

    internal const string CreateTestsHint =
        "Create tests/<Name>Tests.calr (a class whose functions carry [@Fact] and declare ! unknown, with using Xunit) " +
        "or tests/<Name>Tests.cs (xUnit). " +
        "A C# test reaches a Calor function through its container class: root functions are emitted in GlobalModule, " +
        "or, under namespace N, in N.<last segment of N>Module (for example MathUtil.MathUtilModule.Add).";

    public static Command Create()
    {
        var pathArgument = new Argument<string>("path")
        {
            Description = "A .calr file, or a directory containing .calr files (with an optional tests/ folder whose top-level *.cs and *.calr files are xUnit tests; bin/, obj/ and reference/ subdirectories are excluded)"
        };

        var command = new Command("test", "Compile Calor sources and run tests against them (no project file required)")
        {
            pathArgument
        };

        var bindSettings = ExecutionWorkspace.AddCommonOptions(command);

        command.SetAction(parseResult =>
        {
            var path = parseResult.GetValue(pathArgument)!;
            return Execute(path, bindSettings(parseResult));
        });

        return command;
    }

    public static Command CreateLoop()
    {
        var path = new Argument<string>("path") { Description = "Calor source file or directory with tests/*.cs or tests/*.calr xUnit tests" };
        var format = new Option<string>("--format") { Description = "Output format: text or json", DefaultValueFactory = _ => "text" };
        format.AcceptOnlyFromAmong("text", "json");
        var timeout = new Option<int>("--timeout") { Description = "Timeout per build/test process in seconds", DefaultValueFactory = _ => 600 };
        var solverTimeout = new Option<int>("--verification-timeout") { Description = "Solver timeout per contract in milliseconds", DefaultValueFactory = _ => 5000 };
        var noImplicitSystem = new Option<bool>("--no-implicit-system") { Description = "Validate without the implicit System project import" };
        foreach (var option in new[] { timeout, solverTimeout })
            option.Validators.Add(r => { if (r.GetValueOrDefault<int>() <= 0) r.AddError("Timeout must be positive."); });
        var command = new Command("check", "Build, test and verify one source snapshot; return only failures")
        {
            path, format, timeout, solverTimeout, noImplicitSystem
        };
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            try
            {
                var result = await RunLoopAsync(
                    parseResult.GetValue(path)!,
                    parseResult.GetValue(timeout),
                    parseResult.GetValue(solverTimeout),
                    cancellationToken,
                    !parseResult.GetValue(noImplicitSystem));
                Console.WriteLine(parseResult.GetValue(format) == "json"
                    ? JsonSerializer.Serialize(result, LoopJsonOptions)
                    : result.ToText());
                return result.ExitCode;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Validation cancelled.");
                return 130;
            }
        });
        return command;
    }

    internal static readonly JsonSerializerOptions LoopJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // DurationMs is wall time of the stage; compile includes in-process contract verification.
    internal sealed record LoopStage(string Name, string Status, int? ExitCode = null, long? DurationMs = null);
    internal sealed record LoopFailure(string Stage, string Message, EnvelopeDiagnostic? Diagnostic = null);
    internal sealed class LoopResult
    {
        public string Version => JsonDiagnosticFormatter.SchemaVersion;
        public bool Success => ExitCode == 0;
        public int ExitCode { get; set; }
        public List<LoopStage> Stages { get; } = [];
        public List<LoopFailure> Failures { get; } = [];
        public int TestsRun { get; set; }
        public int ContractsChecked { get; set; }

        internal string ToText() => Success
            ? $"Validation passed: build succeeded, {TestsRun} tests passed, {ContractsChecked} contracts proven."
            : string.Join(Environment.NewLine, Failures.Select(f => f.Diagnostic is { } d
                ? new Diagnostic(d.Code, d.Message,
                        new TextSpan(0, d.Location.Length, d.Location.Line, d.Location.Column),
                        d.Severity switch
                        {
                            "warning" => DiagnosticSeverity.Warning,
                            "info" => DiagnosticSeverity.Info,
                            _ => DiagnosticSeverity.Error
                        }, d.Location.File).ToString()
                    + (d.Verification?.Counterexample is { } counterexample ? $" {DiagnosticText.OneLine(counterexample.Rendered)}" : "")
                : $"{f.Stage}: {DiagnosticText.OneLine(f.Message)}"));
    }

    // Both surfaces use the same frozen inputs, compilation and proof outcomes.
    // No original source, project file or test is written or repaired.
    internal static async Task<LoopResult> RunLoopAsync(
        string path, int timeoutSeconds = 600, int verificationTimeoutMs = 5000,
        CancellationToken cancellationToken = default,
        bool includeImplicitSystemUsing = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = new LoopResult();
        var activeStage = "compile";
        string? workspace = null;
        try
        {
            if (timeoutSeconds <= 0 || timeoutSeconds > 600 || verificationTimeoutMs <= 0)
                throw new ArgumentException("Process timeout must be 1..600 seconds and verification timeout must be positive.");
            var sources = ExecutionWorkspace.ResolveSources(path, out var testSources, out var error);
            if (sources == null)
            {
                output.ExitCode = 2;
                output.Failures.Add(new("compile", error));
                output.Stages.Add(new("compile", "failed", 2));
                return Finish();
            }

            workspace = ExecutionWorkspace.CreateWorkspace("calor-check");
            var root = Directory.Exists(path) ? Path.GetFullPath(path) : Path.GetDirectoryName(Path.GetFullPath(path))!;
            DeclarationIdentityStore.SyncActiveInputs(sources.Concat(testSources).Select(source => source.FullName), root);
            var originals = new Dictionary<string, string>(StringComparer.Ordinal);
            var snapshots = new List<FileInfo>();
            var testSnapshots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in sources.Concat(testSources))
            {
                var snapshot = Path.Combine(workspace, "snapshot", Path.GetRelativePath(root, source.FullName));
                Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
                await File.WriteAllBytesAsync(snapshot, await File.ReadAllBytesAsync(source.FullName, cancellationToken), cancellationToken);
                originals.Add(snapshot, source.FullName);
                snapshots.Add(new FileInfo(snapshot));
                if (testSources.Contains(source)) testSnapshots.Add(snapshot);
            }
            DeclarationIdentityStore.CopyToSnapshot(originals.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal));
            // Capture tests before compilation: an edit during build cannot change this run.
            var testFiles = FindTestFiles(path);
            var testProject = testFiles.Count > 0 || testSources.Count > 0
                ? WriteTestProject(Path.Combine(workspace, "tests"), testFiles)
                : null;
            IReadOnlyList<string> testReferences = [];
            if (testSources.Count > 0)
            {
                // Calor tests bind and validate against the test framework, so it
                // is restored before compilation. The library placeholder lets
                // restore follow the test project's reference; it is rewritten below.
                var restoreDotnet = ExecutionWorkspace.FindDotnet()
                    ?? throw new InvalidOperationException(ExecutionWorkspace.DotnetMissingMessage);
                ExecutionWorkspace.WriteProject(Path.Combine(workspace, "src"), "CalorSrc", false, [], includeImplicitSystemUsing);
                var restore = await ExecutionWorkspace.CaptureProcessAsync(restoreDotnet,
                    ["restore", testProject!, "--nologo", "-v", "quiet"],
                    workspace, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);
                if (restore.ExitCode != 0)
                    throw new InvalidOperationException($"{TestFrameworkRestoreFailed} {restore.Output.Trim()}");
                testReferences = ReadCompileAssemblies(testProject!);
            }
            var diagnostics = new DiagnosticBag();
            var resolver = new DeclarationIdResolver();
            var options = new List<CompilationOptions>();
            var compileClock = System.Diagnostics.Stopwatch.StartNew();
            var units = new List<ExecutionWorkspace.CompiledUnit>();
            var testUnits = new List<ExecutionWorkspace.CompiledUnit>();
            var usedTestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var compiled = CompilationDriver.CompileAll(snapshots, file =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var settings = new CompilationOptions
                {
                    IncludeImplicitSystemUsing = includeImplicitSystemUsing,
                    EnforceEffects = true,
                    UnknownCallPolicy = UnknownCallPolicy.Strict,
                    VerifyContracts = true,
                    VerificationTimeoutMs = (uint)verificationTimeoutMs,
                    VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
                    CancellationToken = cancellationToken,
                    ProjectDirectory = Path.GetDirectoryName(originals[file.FullName]),
                    // One project pass binds every module in a shared image, so the
                    // test framework is referenced by all sources, not only the tests.
                    ReferencedAssemblyPaths = testReferences
                };
                options.Add(settings);
                return settings;
            }, crossModuleEnforcement: true, crossModulePolicy: UnknownCallPolicy.Strict,
                diagnosticSink: diagnostics,
                onAst: (file, source, ast) => resolver.AddFile(file.FullName, source, ast),
                onCompiled: (file, result) =>
                {
                    if (testSnapshots.Contains(file.FullName))
                        testUnits.Add(new(ExecutionWorkspace.UniqueUnitName(file, usedTestNames), result.GeneratedCode));
                    else
                        units.Add(new($"source{units.Count}.g.cs", result.GeneratedCode));
                });
            cancellationToken.ThrowIfCancellationRequested();
            var compileMs = compileClock.ElapsedMilliseconds;
            var entries = DiagnosticEnvelope.Build(diagnostics, resolver);
            foreach (var entry in entries.Where(d => d.Severity == "error"))
                output.Failures.Add(new("compile", entry.Message, Remap(entry)));
            output.Stages.Add(new("compile", compiled.AnyErrors ? "failed" : "passed", compiled.AnyErrors ? 1 : 0, compileMs));
            var verificationFailures = entries.Where(d => IsProofFailure(d.Verification)).ToList();
            foreach (var entry in verificationFailures.Where(d => d.Severity != "error"))
                output.Failures.Add(new("verify", entry.Message, Remap(entry)));
            output.ContractsChecked = options.Sum(o => o.VerificationResults?.GetSummary().Total ?? 0);
            var verificationComplete = options.Count == snapshots.Count && options.All(o => o.VerificationResults != null);
            if (!verificationComplete)
                output.Failures.Add(new("verify", "Contract verification did not complete for all source files."));
            // Unavailable Z3 is a module-level diagnostic, including modules without contracts.
            var unavailable = entries.Where(d => d.Code == DiagnosticCode.Z3Unavailable).ToList();
            foreach (var entry in unavailable)
                output.Failures.Add(new("verify", entry.Message, Remap(entry,
                    DiagnosticEnvelope.BuildVerification(ProofOutcome.Assign(ProofEvidence.SolverUnavailable(entry.Message))))));
            var verificationPassed = verificationComplete && verificationFailures.Count == 0 && unavailable.Count == 0;
            var verificationStage = new LoopStage("verify",
                verificationPassed ? "passed" : verificationComplete ? "failed" : "incomplete",
                verificationComplete ? verificationPassed ? 0 : 1 : null);
            if (compiled.AnyErrors)
            {
                output.ExitCode = 1;
                output.Stages.Add(new("build", "skipped"));
                output.Stages.Add(new("test", "skipped"));
                output.Stages.Add(verificationStage);
                return output;
            }
            activeStage = "build";
            var dotnet = ExecutionWorkspace.FindDotnet();
            if (dotnet == null)
                throw new InvalidOperationException(ExecutionWorkspace.DotnetMissingMessage);
            var buildClock = System.Diagnostics.Stopwatch.StartNew();
            var project = ExecutionWorkspace.WriteProject(Path.Combine(workspace, "src"), "CalorSrc", false, units,
                includeImplicitSystemUsing);
            if (testProject != null)
                WriteTestUnits(Path.GetDirectoryName(testProject)!, testUnits);
            var build = await ExecutionWorkspace.CaptureProcessAsync(dotnet,
                ["build", testProject ?? project, "--nologo", "-v", "quiet", "-clp:ErrorsOnly;NoSummary"],
                workspace, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);
            output.Stages.Add(new("build", build.TimedOut ? "timeout" : build.ExitCode == 0 ? "passed" : "failed", build.ExitCode,
                buildClock.ElapsedMilliseconds));
            if (build.ExitCode != 0)
            {
                output.ExitCode = build.ExitCode;
                output.Failures.Add(new("build", $"Build exited with code {build.ExitCode}. {build.Output.Trim()}"));
                output.Stages.Add(new("test", "skipped"));
            }
            else if (testProject == null)
            {
                output.ExitCode = NoTestsExitCode;
                output.Stages.Add(new("test", "no_tests", NoTestsExitCode));
                output.Failures.Add(new("test", $"No tests found: {NoTestsLayout}. " + CreateTestsHint));
            }
            else
            {
                activeStage = "test";
                var testClock = System.Diagnostics.Stopwatch.StartNew();
                var resultsDir = Path.Combine(workspace, "results");
                var test = await ExecutionWorkspace.CaptureProcessAsync(dotnet,
                    ["test", testProject, "--no-build", "--no-restore", "--nologo", "-v", "quiet",
                        "--logger", "trx;LogFileName=validation.trx", "--results-directory", resultsDir],
                    workspace, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);
                var trxPath = Path.Combine(resultsDir, "validation.trx");
                var status = test.TimedOut ? "timeout" : "failed";
                output.ExitCode = test.ExitCode;
                if (!test.TimedOut && File.Exists(trxPath))
                {
                    var trx = XDocument.Load(trxPath);
                    XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
                    var results = trx.Descendants(ns + "UnitTestResult").ToList();
                    output.TestsRun = results.Count(r => (string?)r.Attribute("outcome") != "NotExecuted");
                    foreach (var failed in results.Where(r => (string?)r.Attribute("outcome") != "Passed")
                                 .OrderBy(r => (string?)r.Attribute("testName"), StringComparer.Ordinal))
                        output.Failures.Add(new("test", $"{failed.Attribute("testName")?.Value}: {failed.Attribute("outcome")?.Value}: "
                            + failed.Element(ns + "Output")?.Value.Trim()));
                    if (results.Count == 0)
                    {
                        output.ExitCode = test.ExitCode == 0 ? NoTestsExitCode : test.ExitCode;
                        status = "no_tests";
                        output.Failures.Add(new("test", "No tests were executed."));
                    }
                    else if (test.ExitCode == 0 && results.All(r => (string?)r.Attribute("outcome") == "Passed"))
                        status = "passed";
                    else if (test.ExitCode == 0)
                        output.ExitCode = 1;
                    if (status == "failed" && output.Failures.All(f => f.Stage != "test"))
                        output.Failures.Add(new("test", $"Test runner exited with code {test.ExitCode}. {test.Output.Trim()}"));
                }
                else
                {
                    if (output.ExitCode == 0) output.ExitCode = 2;
                    output.Failures.Add(new("test", test.TimedOut ? test.Output : $"Test runner did not produce results. {test.Output.Trim()}"));
                }
                output.Stages.Add(new("test", status, output.ExitCode, testClock.ElapsedMilliseconds));
            }
            output.Stages.Add(verificationStage);
            if (!verificationPassed && output.ExitCode == 0) output.ExitCode = 1;
            return output;

            EnvelopeDiagnostic Remap(EnvelopeDiagnostic d, EnvelopeVerification? verification = null)
            {
                string? Original(string? value) => value != null && originals.TryGetValue(value, out var original) ? original : value;
                return new EnvelopeDiagnostic
                {
                    Code = d.Code, Message = d.Message, Severity = d.Severity, DeclarationId = d.DeclarationId,
                    Verification = verification ?? d.Verification, Suggestion = d.Suggestion,
                    Location = new EnvelopeLocation
                    {
                        File = Original(d.Location.File), Line = d.Location.Line,
                        Column = d.Location.Column, Length = d.Location.Length
                    },
                    Fix = d.Fix == null ? null : new EnvelopeFix
                    {
                        Description = d.Fix.Description, IsSafeToApply = d.Fix.IsSafeToApply,
                        Edits = d.Fix.Edits.Select(e => new EnvelopeEdit
                        {
                            FilePath = Original(e.FilePath)!, StartLine = e.StartLine, StartColumn = e.StartColumn,
                            EndLine = e.EndLine, EndColumn = e.EndColumn, NewText = e.NewText
                        }).ToList()
                    }
                };
            }
        }
        catch (DeclarationIdentityParseException ex)
        {
            output.ExitCode = 1;
            foreach (var diagnostic in DiagnosticEnvelope.Build(ex.Diagnostics))
                output.Failures.Add(new("compile", diagnostic.Message, diagnostic));
            output.Stages.Add(new("compile", "failed", 1));
            output.Failures.Add(new("verify", "Contract verification did not complete for all source files."));
            output.Stages.Add(new("verify", "incomplete"));
            return Finish();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Xml.XmlException)
        {
            output.ExitCode = 2;
            output.Failures.Add(new(activeStage, ex.Message));
            if (output.Stages.All(s => s.Name != activeStage))
                output.Stages.Add(new(activeStage, "failed", 2));
            return Finish();
        }
        finally
        {
            if (workspace != null) ExecutionWorkspace.FinishWorkspace(workspace, keepTemp: false);
        }

        LoopResult Finish()
        {
            foreach (var stage in new[] { "compile", "build", "test", "verify" })
                if (output.Stages.All(s => s.Name != stage))
                    output.Stages.Add(new(stage, "skipped"));
            return output;
        }
    }

    internal static bool IsProofFailure(EnvelopeVerification? proof)
        => proof != null && (proof.Status != "proven" || proof.Vacuous == true);

    private static int Execute(string path, ExecutionWorkspace.ExecutionSettings settings)
    {
        var testFiles = FindTestFiles(path);
        string? workspace = null;
        string? testProjectPath = null;
        try
        {
            var prepared = ExecutionWorkspace.Prepare(path, settings, out var exitCode, dotnet =>
            {
                // Calor tests bind and validate against the test framework, so it
                // is restored before compilation (see RunLoopAsync).
                workspace = ExecutionWorkspace.CreateWorkspace("calor-test");
                ExecutionWorkspace.WriteProject(Path.Combine(workspace, "src"), "CalorSrc", executable: false, [],
                    settings.IncludeImplicitSystemUsing);
                testProjectPath = WriteTestProject(Path.Combine(workspace, "tests"), testFiles);
                var restoreExit = ExecutionWorkspace.RunProcessCaptured(dotnet,
                    ["restore", testProjectPath, "--nologo", "-v", settings.Verbose ? "minimal" : "quiet"],
                    workspace,
                    stream: settings.Verbose,
                    settings.Timeout);
                if (restoreExit != 0)
                {
                    Console.Error.WriteLine($"Error: {TestFrameworkRestoreFailed}");
                    return null;
                }

                return ReadCompileAssemblies(testProjectPath);
            });
            if (prepared == null)
            {
                return exitCode;
            }

            workspace ??= ExecutionWorkspace.CreateWorkspace("calor-test");
            var srcProjectPath = ExecutionWorkspace.WriteProject(
                Path.Combine(workspace, "src"), "CalorSrc", executable: false, prepared.Units,
                settings.IncludeImplicitSystemUsing);

            if (testFiles.Count == 0 && prepared.TestUnits.Count == 0)
            {
                // No tests to run: still build the library so the generated C#
                // is validated, then report the distinct "no tests" exit code.
                var buildExit = ExecutionWorkspace.RunProcessCaptured(prepared.Dotnet,
                    ["build", srcProjectPath, "--nologo", "-v", settings.Verbose ? "minimal" : "quiet"],
                    workspace,
                    stream: settings.Verbose,
                    settings.Timeout);
                if (buildExit != 0)
                {
                    Console.Error.WriteLine("Error: build of the generated C# project failed (see output above).");
                    return buildExit;
                }

                Console.Error.WriteLine(
                    $"No tests found: {NoTestsLayout}. " +
                    "The generated C# builds successfully. " + CreateTestsHint);
                return NoTestsExitCode;
            }

            testProjectPath ??= WriteTestProject(Path.Combine(workspace, "tests"), testFiles);
            WriteTestUnits(Path.GetDirectoryName(testProjectPath)!, prepared.TestUnits);

            return ExecutionWorkspace.RunProcess(prepared.Dotnet,
                ["test", testProjectPath, "--nologo", "-v", settings.Verbose ? "normal" : "minimal"],
                workspace,
                settings.Timeout);
        }
        finally
        {
            if (workspace != null) ExecutionWorkspace.FinishWorkspace(workspace, settings.KeepTemp);
        }
    }

    internal const string TestFrameworkRestoreFailed =
        "restoring the xUnit test framework that tests/*.calr files compile against failed.";

    /// <summary>
    /// Finds C# test sources for the v1 benchmark-pair layout: a tests/ subdirectory
    /// with top-level *.cs files (top-level tests/*.calr files are test sources
    /// resolved by <see cref="ExecutionWorkspace.ResolveSources"/>), plus an optional tests/shims/TestShim.calor.cs
    /// (the Calor-arm shim, copied in as TestShim.cs).
    /// </summary>
    private static List<(string SourcePath, string TargetName)> FindTestFiles(string path)
    {
        var files = new List<(string SourcePath, string TargetName)>();
        if (!Directory.Exists(path))
        {
            return files;
        }

        var testsDir = Path.Combine(path, "tests");
        if (!Directory.Exists(testsDir))
        {
            return files;
        }

        foreach (var file in Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            files.Add((file, Path.GetFileName(file)));
        }

        var calorShim = Path.Combine(testsDir, "shims", "TestShim.calor.cs");
        if (File.Exists(calorShim))
        {
            files.Add((calorShim, "TestShim.cs"));
        }

        return files;
    }

    internal static string WriteTestProject(string projectDir, List<(string SourcePath, string TargetName)> testFiles)
    {
        Directory.CreateDirectory(projectDir);
        foreach (var (sourcePath, targetName) in testFiles)
        {
            File.Copy(sourcePath, Path.Combine(projectDir, targetName), overwrite: true);
        }

        // Package versions match the phase0 benchmark harness pins
        // (bench/phase0-agent-native/run-pair.sh) so both execution paths
        // resolve identical test-stack versions from the local NuGet cache.
        // Generated C# from tests/*.calr is written next to the copied C# tests
        // and may use Calor.Runtime, like the library project.
        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>{ExecutionWorkspace.TargetFramework}</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <IsPackable>false</IsPackable>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.1" />
                <PackageReference Include="xunit" Version="2.9.2" />
                <PackageReference Include="xunit.runner.visualstudio" Version="2.8.2" />
              </ItemGroup>

              <ItemGroup>
                <ProjectReference Include="../src/CalorSrc.csproj" />
              </ItemGroup>

            {ExecutionWorkspace.RuntimeReference()}

            </Project>
            """;

        var csprojPath = Path.Combine(projectDir, "CalorTests.csproj");
        File.WriteAllText(csprojPath, csproj);
        return csprojPath;
    }

    /// <summary>Writes the generated C# of tests/*.calr files into the test project.</summary>
    internal static void WriteTestUnits(string projectDir, IReadOnlyList<ExecutionWorkspace.CompiledUnit> units)
    {
        foreach (var unit in units)
        {
            File.WriteAllText(Path.Combine(projectDir, unit.FileName), unit.GeneratedCode);
        }
    }

    /// <summary>
    /// Compile-time assemblies of the packages a restored test project references
    /// (xUnit and its dependencies), read from its project.assets.json. Calor tests
    /// bind to these and their generated C# is validated against them.
    /// </summary>
    internal static IReadOnlyList<string> ReadCompileAssemblies(string testProjectPath)
    {
        var assetsPath = Path.Combine(Path.GetDirectoryName(testProjectPath)!, "obj", "project.assets.json");
        using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var root = assets.RootElement;
        var folders = root.GetProperty("packageFolders").EnumerateObject().Select(folder => folder.Name).ToList();
        var libraries = root.GetProperty("libraries");
        var paths = new List<string>();
        foreach (var target in root.GetProperty("targets").EnumerateObject())
        {
            foreach (var library in target.Value.EnumerateObject())
            {
                if (library.Value.GetProperty("type").GetString() != "package"
                    || !library.Value.TryGetProperty("compile", out var compile)
                    || !libraries.TryGetProperty(library.Name, out var libraryInfo))
                    continue;
                var libraryPath = libraryInfo.GetProperty("path").GetString()!;
                foreach (var asset in compile.EnumerateObject())
                {
                    if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var resolved = folders
                        .Select(folder => Path.GetFullPath(Path.Combine(folder, libraryPath, asset.Name)))
                        .FirstOrDefault(File.Exists);
                    if (resolved != null && !paths.Contains(resolved, StringComparer.Ordinal))
                        paths.Add(resolved);
                }
            }
        }

        return paths;
    }
}
