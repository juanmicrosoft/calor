using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Ids;
using Calor.Compiler.Incremental;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3.Cache;

namespace Calor.Compiler.Commands;

/// <summary>
/// CLI command that compiles Calor sources and runs tests against them:
/// <c>calor test file.calr</c> or <c>calor test dir/</c>. The sources are
/// materialized as a temporary class library; when the target directory has a
/// tests/ subdirectory of C# files (the benchmark-pair layout: src .calr +
/// tests/*.cs), a generated xUnit project referencing the library runs them via
/// <c>dotnet test</c>. When no tests are found, the library is still built to
/// validate the generated C#, and the command exits with
/// <see cref="NoTestsExitCode"/>.
/// </summary>
public static class TestCommand
{
    /// <summary>
    /// Exit code when the target compiled and built but no tests were found —
    /// distinct from test failure (non-zero from dotnet test) and usage errors (2).
    /// </summary>
    public const int NoTestsExitCode = 3;

    internal const string CreateTestsHint =
        "Create tests/<Name>Tests.cs (xUnit). " +
        "A C# test reaches a Calor function through its container class: root functions are emitted in GlobalModule, " +
        "or, under namespace N, in N.<last segment of N>Module (for example MathUtil.MathUtilModule.Add).";

    public static Command Create()
    {
        var pathArgument = new Argument<string>("path")
        {
            Description = "A .calr file, or a directory containing .calr files (with an optional tests/ subdirectory of *.cs xUnit tests; bin/, obj/ and reference/ subdirectories are excluded)"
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
        var path = new Argument<string>("path") { Description = "Calor source file or directory with tests/*.cs xUnit tests" };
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

    private static bool SameBytes(byte[] left, byte[]? right) => right != null && left.AsSpan().SequenceEqual(right);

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

    /// <summary>
    /// Per-target state that lets one <c>calor check</c> reuse the previous run's per-file
    /// compile results (#1836, step 3). It lives under the system temp directory, keyed by
    /// the target's full path, never in the project: <c>check</c> still repairs and writes
    /// nothing there. It holds a stable snapshot directory (rewritten only where bytes
    /// changed, so <c>#line</c> paths and cache keys are stable), the generated outputs,
    /// the shared build-state cache (<see cref="CompilationDriver.DriverCacheSettings"/>)
    /// and, per cached file, its contract count.
    /// <para>Why reuse returns the cold result. Files are skipped only by the shared skip
    /// decision (independence proof or declaration-surface tier) that <c>dotnet build</c>
    /// and <c>calor --cache</c> use, with an options token covering every setting this
    /// path varies (implicit System, verification timeout, Z3 availability) and the
    /// compiler hash. The driver caches a file only when it compiled with no diagnostic at
    /// all, so every one of its contracts was proven; a proof is a certificate for the same
    /// obligations, which the skip decision guarantees are unchanged (same source, same
    /// companion declarations). So the reused file contributes no diagnostic, its recorded
    /// contract count, and its recorded output, exactly as a fresh compile would. Unproven,
    /// timed-out or vacuous outcomes are diagnostics, so their files are never reused.
    /// Cross-module enforcement and generated-output validation still run over every file.
    /// A concurrent run on the same target finds the state locked and reuses nothing.</para>
    /// </summary>
    internal sealed class CheckReuseState : IDisposable
    {
        private readonly FileStream _lock;
        private readonly string _directory;
        private Dictionary<string, ContractRecord> _contracts;

        internal sealed record ContractRecord(string Hash, int Total);

        private CheckReuseState(string directory, FileStream @lock)
        {
            _directory = directory;
            _lock = @lock;
            SnapshotDirectory = Path.Combine(directory, "snapshot");
            Directory.CreateDirectory(SnapshotDirectory);
            try
            {
                _contracts = JsonSerializer.Deserialize<Dictionary<string, ContractRecord>>(
                    File.ReadAllText(ContractsPath)) ?? [];
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _contracts = [];
            }
        }

        internal string SnapshotDirectory { get; }
        private string OutputDirectory => Path.Combine(_directory, "out");
        private string ContractsPath => Path.Combine(_directory, "contracts.json");

        /// <summary>The state directory of a target, or null when reuse is disabled.</summary>
        internal static string? DirectoryFor(string path) =>
            Environment.GetEnvironmentVariable("CALOR_CHECK_REUSE") == "0" ? null
                : Path.Combine(Path.GetTempPath(), "calor-check-state",
                    BuildStateCache.ComputePathHash(Path.GetFullPath(path))[..16]);

        /// <summary>Source paths the last run of this target reused (for tests and diagnosis).</summary>
        internal static string[]? LastReused(string path) =>
            DirectoryFor(path) is { } directory && File.Exists(Path.Combine(directory, "last-reused.json"))
                ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(directory, "last-reused.json")))
                : null;

        internal static CheckReuseState? TryOpen(string path)
        {
            if (DirectoryFor(path) is not { } directory)
                return null;
            try
            {
                Directory.CreateDirectory(directory);
                var @lock = new FileStream(Path.Combine(directory, ".lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                return new CheckReuseState(directory, @lock);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        internal CompilationDriver.DriverCacheSettings CacheSettings(string token)
        {
            // A cached entry without its contract count would make the run incomplete,
            // not cold-equal: start cold instead.
            var state = BuildStateCache.Load(SnapshotDirectory);
            if (state?.Files.Any(pair => !_contracts.TryGetValue(pair.Key, out var record)
                    || record.Hash != pair.Value.ContentHash) == true)
                BuildStateCache.Delete(SnapshotDirectory);
            return new(SnapshotDirectory, token, false, OutputPath);
        }

        private string Key(FileInfo file) =>
            BuildStateCache.ComputeRelativePathFromFullProjectDir(file.FullName, Path.GetFullPath(SnapshotDirectory)).Item1;

        private string OutputPath(FileInfo file) =>
            Path.Combine(OutputDirectory, Path.GetRelativePath(SnapshotDirectory, file.FullName) + ".g.cs");

        internal void WriteOutput(FileInfo file, string code)
        {
            var output = OutputPath(file);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, code);
        }

        internal string ReadOutput(FileInfo file) => File.ReadAllText(OutputPath(file));

        internal void RemoveStaleSnapshots(IReadOnlyCollection<FileInfo> current)
        {
            var keep = current.Select(file => Path.GetFullPath(file.FullName)).ToHashSet(BuildStateCache.GetPathComparer());
            foreach (var stale in Directory.EnumerateFiles(SnapshotDirectory, "*.calr", SearchOption.AllDirectories)
                         .Where(file => !keep.Contains(Path.GetFullPath(file))))
                File.Delete(stale);
        }

        internal int? RecordedContracts(FileInfo file) =>
            _contracts.TryGetValue(Key(file), out var record)
            && record.Hash == BuildStateCache.ComputeContentHash(File.ReadAllBytes(file.FullName))
                ? record.Total : null;

        /// <summary>Records the contract count of every file compiled in this run, and which files were reused.</summary>
        internal void RecordContracts(IReadOnlyList<FileInfo> snapshots, IReadOnlyList<CompilationOptions> options,
            IReadOnlyCollection<string> reusedOriginals)
        {
            for (var index = 0; index < snapshots.Count && index < options.Count; index++)
            {
                if (options[index].VerificationResults is { } results)
                    _contracts[Key(snapshots[index])] = new(
                        BuildStateCache.ComputeContentHash(File.ReadAllBytes(snapshots[index].FullName)),
                        results.GetSummary().Total);
            }
            File.WriteAllText(ContractsPath, JsonSerializer.Serialize(_contracts));
            File.WriteAllText(Path.Combine(_directory, "last-reused.json"),
                JsonSerializer.Serialize(reusedOriginals.Order(StringComparer.Ordinal).ToArray()));
        }

        public void Dispose() => _lock.Dispose();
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
        CheckReuseState? reuse = null;
        try
        {
            if (timeoutSeconds <= 0 || timeoutSeconds > 600 || verificationTimeoutMs <= 0)
                throw new ArgumentException("Process timeout must be 1..600 seconds and verification timeout must be positive.");
            var sources = ExecutionWorkspace.ResolveSources(path, out var error);
            if (sources == null)
            {
                output.ExitCode = 2;
                output.Failures.Add(new("compile", error));
                output.Stages.Add(new("compile", "failed", 2));
                return Finish();
            }

            workspace = ExecutionWorkspace.CreateWorkspace("calor-check");
            var root = Directory.Exists(path) ? Path.GetFullPath(path) : Path.GetDirectoryName(Path.GetFullPath(path))!;
            DeclarationIdentityStore.SyncActiveInputs(sources.Select(source => source.FullName), root);
            // #1836 step 3: a run reuses the previous run's per-file compile results through
            // the shared skip decision. The state lives outside the project; when it is busy
            // or disabled, the run snapshots into its own workspace and reuses nothing.
            var reuseToken = $"calor-check|implicit-system={includeImplicitSystemUsing}"
                + $"|verify-timeout-ms={verificationTimeoutMs}|z3={Verification.Z3.Z3ContextFactory.IsAvailable}";
            reuse = CheckReuseState.TryOpen(path);
            var snapshotRoot = reuse?.SnapshotDirectory ?? Path.Combine(workspace, "snapshot");
            var originals = new Dictionary<string, string>(StringComparer.Ordinal);
            var snapshots = new List<FileInfo>();
            foreach (var source in sources)
            {
                var snapshot = Path.Combine(snapshotRoot, Path.GetRelativePath(root, source.FullName));
                Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
                var bytes = await File.ReadAllBytesAsync(source.FullName, cancellationToken);
                var existing = File.Exists(snapshot) ? await File.ReadAllBytesAsync(snapshot, cancellationToken) : null;
                if (!SameBytes(bytes, existing))
                    await File.WriteAllBytesAsync(snapshot, bytes, cancellationToken);
                originals.Add(snapshot, source.FullName);
                snapshots.Add(new FileInfo(snapshot));
            }
            reuse?.RemoveStaleSnapshots(snapshots);
            DeclarationIdentityStore.CopyToSnapshot(originals.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal));
            // Capture tests before compilation: an edit during build cannot change this run.
            var testFiles = FindTestFiles(path);
            var testProject = testFiles.Count > 0
                ? WriteTestProject(Path.Combine(workspace, "tests"), testFiles)
                : null;
            var diagnostics = new DiagnosticBag();
            var resolver = new DeclarationIdResolver();
            var options = new List<CompilationOptions>();
            var compileClock = System.Diagnostics.Stopwatch.StartNew();
            var generated = new Dictionary<string, string>(StringComparer.Ordinal);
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
                    ProjectDirectory = Path.GetDirectoryName(originals[file.FullName])
                };
                options.Add(settings);
                return settings;
            }, crossModuleEnforcement: true, crossModulePolicy: UnknownCallPolicy.Strict,
                diagnosticSink: diagnostics,
                onAst: (file, source, ast) => resolver.AddFile(file.FullName, source, ast),
                onCompiled: (file, result) =>
                {
                    generated[file.FullName] = result.GeneratedCode;
                    reuse?.WriteOutput(file, result.GeneratedCode);
                },
                cache: reuse?.CacheSettings(reuseToken));
            cancellationToken.ThrowIfCancellationRequested();
            // A reused file was cached only after it compiled with no diagnostic at all, so
            // every contract in it was proven against the same declarations; its proof count
            // is the one recorded then. Its output comes from the state, and its declarations
            // are parsed again for diagnostic identities.
            var reusedContracts = 0;
            var reusedComplete = true;
            var reusedModules = new List<(string Path, string Text, Ast.ModuleNode Module)>();
            // Declaration IDs are looked up only for files that carry a diagnostic. A reused
            // file has none of its own, but cross-module enforcement can report into it.
            var diagnosedFiles = diagnostics.Select(d => d.FilePath).OfType<string>()
                .Select(Path.GetFullPath).ToHashSet(BuildStateCache.GetPathComparer());
            foreach (var file in compiled.Skipped)
            {
                generated[file.FullName] = reuse!.ReadOutput(file);
                var text = File.ReadAllText(file.FullName);
                if (diagnosedFiles.Contains(Path.GetFullPath(file.FullName))
                    && new Parser(new Lexer(text, new DiagnosticBag()).TokenizeAllForParser(), new DiagnosticBag()).Parse()
                    is { } module)
                    reusedModules.Add((file.FullName, text, module));
                if (reuse.RecordedContracts(file) is { } count)
                    reusedContracts += count;
                else
                    reusedComplete = false;
            }
            // One identity reconciliation for all reused files, not one per file.
            DeclarationIdentityStore.AttachAllIfRegistered(reusedModules);
            foreach (var (reusedPath, text, module) in reusedModules)
                resolver.AddFile(reusedPath, text, module, identitiesAttached: true);
            reuse?.RecordContracts(snapshots, options, compiled.Skipped.Select(file => originals[file.FullName]).ToArray());
            var units = snapshots.Where(file => generated.ContainsKey(file.FullName))
                .Select((file, index) => new ExecutionWorkspace.CompiledUnit($"source{index}.g.cs", generated[file.FullName]))
                .ToList();
            var compileMs = compileClock.ElapsedMilliseconds;
            var entries = DiagnosticEnvelope.Build(diagnostics, resolver);
            foreach (var entry in entries.Where(d => d.Severity == "error"))
                output.Failures.Add(new("compile", entry.Message, Remap(entry)));
            output.Stages.Add(new("compile", compiled.AnyErrors ? "failed" : "passed", compiled.AnyErrors ? 1 : 0, compileMs));
            var verificationFailures = entries.Where(d => IsProofFailure(d.Verification)).ToList();
            foreach (var entry in verificationFailures.Where(d => d.Severity != "error"))
                output.Failures.Add(new("verify", entry.Message, Remap(entry)));
            output.ContractsChecked = options.Sum(o => o.VerificationResults?.GetSummary().Total ?? 0) + reusedContracts;
            var verificationComplete = options.Count == snapshots.Count && reusedComplete
                && options.Count(o => o.VerificationResults == null) == compiled.Skipped.Count;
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
                output.Failures.Add(new("test", "No tests found: expected tests/*.cs in the target directory. " + CreateTestsHint));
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
            reuse?.Dispose();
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
        var prepared = ExecutionWorkspace.Prepare(path, settings, out var exitCode);
        if (prepared == null)
        {
            return exitCode;
        }

        var testFiles = FindTestFiles(path);

        var workspace = ExecutionWorkspace.CreateWorkspace("calor-test");
        try
        {
            var srcProjectPath = ExecutionWorkspace.WriteProject(
                Path.Combine(workspace, "src"), "CalorSrc", executable: false, prepared.Units,
                settings.IncludeImplicitSystemUsing);

            if (testFiles.Count == 0)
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
                    "No tests found: no tests/ directory with .cs files next to the sources. " +
                    "The generated C# builds successfully. " + CreateTestsHint);
                return NoTestsExitCode;
            }

            var testProjectPath = WriteTestProject(Path.Combine(workspace, "tests"), testFiles);

            return ExecutionWorkspace.RunProcess(prepared.Dotnet,
                ["test", testProjectPath, "--nologo", "-v", settings.Verbose ? "normal" : "minimal"],
                workspace,
                settings.Timeout);
        }
        finally
        {
            ExecutionWorkspace.FinishWorkspace(workspace, settings.KeepTemp);
        }
    }

    /// <summary>
    /// Finds test sources for the v1 benchmark-pair layout: a tests/ subdirectory
    /// with top-level *.cs files, plus an optional tests/shims/TestShim.calor.cs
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

            </Project>
            """;

        var csprojPath = Path.Combine(projectDir, "CalorTests.csproj");
        File.WriteAllText(csprojPath, csproj);
        return csprojPath;
    }
}
