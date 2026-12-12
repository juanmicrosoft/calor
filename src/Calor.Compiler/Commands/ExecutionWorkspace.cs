using System.CommandLine;
using System.Diagnostics;
using System.Security;
using System.Text;
using Calor.Compiler.Effects;

namespace Calor.Compiler.Commands;

/// <summary>
/// Shared workspace materialization for the <c>calor run</c> and <c>calor test</c>
/// commands. Compiles .calr sources in-process via <see cref="CompilationDriver"/>
/// (the same orchestration as the top-level compile command), writes the generated
/// C# into a temporary project referencing the Calor.Runtime assembly that ships
/// alongside the compiler, and shells out to the dotnet CLI to build/run/test it.
/// No hand-wired MSBuild required.
/// </summary>
internal static class ExecutionWorkspace
{
    internal const string DotnetMissingMessage =
        "Error: the 'dotnet' CLI was not found on PATH. " +
        "The .NET 10 or .NET 11 SDK is required to execute Calor programs. " +
        "Install it from https://dotnet.microsoft.com/download and ensure 'dotnet' is on PATH.";

    /// <summary>Default per-child-process timeout in seconds (overridable via --timeout).</summary>
    internal const int DefaultTimeoutSeconds = 600;

    /// <summary>Exit code used when a child process exceeds the timeout.</summary>
    internal const int TimeoutExitCode = 2;

    internal static string TargetFramework => $"net{Environment.Version.Major}.0";

    internal sealed record CompiledUnit(string FileName, string GeneratedCode);

    /// <summary>
    /// Settings shared by <c>calor run</c> and <c>calor test</c>, bound from the
    /// common CLI options declared in <see cref="AddCommonOptions"/>.
    /// </summary>
    internal sealed record ExecutionSettings(
        bool Permissive,
        bool KeepTemp,
        bool Verbose,
        bool EnforceEffects,
        bool Verify,
        bool KeepProvenGuards,
        string ContractMode,
        int TimeoutSeconds,
        bool IncludeImplicitSystemUsing = true)
    {
        public TimeSpan Timeout => TimeSpan.FromSeconds(TimeoutSeconds);
    }

    /// <summary>
    /// Declares the CLI options shared by run/test, adds them to
    /// <paramref name="command"/>, and returns a binder that extracts an
    /// <see cref="ExecutionSettings"/> from an invocation.
    /// </summary>
    internal static Func<ParseResult, ExecutionSettings> AddCommonOptions(Command command)
    {
        var permissiveOption = new Option<bool>("--permissive")
        {
            Description = "Relax effect enforcement: unknown calls assumed pure, forbidden effects (including cross-module violations) demoted to warnings"
        };

        var keepTempOption = new Option<bool>("--keep-temp")
        {
            Description = "Preserve the materialized temp project and print its path"
        };

        var verboseOption = new Option<bool>("--verbose", "-v")
        {
            Description = "Show compilation details and stream build output live"
        };

        var enforceEffectsOption = new Option<bool>("--enforce-effects")
        {
            Description = "Enforce effect declarations (default: true; pass 'false' to opt out)",
            DefaultValueFactory = _ => true
        };

        var verifyOption = new Option<bool>("--verify")
        {
            Description = "Enable static contract verification with Z3 SMT solver"
        };

        // Same aliases as `calor compile`: run/test execute the generated code, so
        // the v0.15 default-on elision needs its opt-out here too (PR #1088 review).
        var keepProvenGuardsOption = new Option<bool>("--keep-proven-guards", "--no-elide-proven-guards")
        {
            Description = "Keep every runtime contract guard even when Z3 proves the contract (opts out of the v0.15 default elision; only matters with --verify)"
        };

        var contractModeOption = new Option<string>("--contract-mode")
        {
            Description = "Contract enforcement mode: off, debug, or release (default: debug)",
            DefaultValueFactory = _ => "debug"
        };

        var timeoutOption = new Option<int>("--timeout")
        {
            Description = $"Timeout in seconds for each child process (build/run/test; default: {DefaultTimeoutSeconds})",
            DefaultValueFactory = _ => DefaultTimeoutSeconds
        };
        timeoutOption.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<int>() <= 0)
            {
                result.AddError("Timeout must be a positive number of seconds");
            }
        });

        command.Options.Add(permissiveOption);
        command.Options.Add(keepTempOption);
        command.Options.Add(verboseOption);
        command.Options.Add(enforceEffectsOption);
        command.Options.Add(verifyOption);
        command.Options.Add(keepProvenGuardsOption);
        command.Options.Add(contractModeOption);
        command.Options.Add(timeoutOption);
        var noImplicitSystemOption = new Option<bool>("--no-implicit-system") { Description = "Validate standalone without the default System-only project import" };
        command.Options.Add(noImplicitSystemOption);

        return parseResult => new ExecutionSettings(
            Permissive: parseResult.GetValue(permissiveOption),
            KeepTemp: parseResult.GetValue(keepTempOption),
            Verbose: parseResult.GetValue(verboseOption),
            EnforceEffects: parseResult.GetValue(enforceEffectsOption),
            Verify: parseResult.GetValue(verifyOption),
            KeepProvenGuards: parseResult.GetValue(keepProvenGuardsOption),
            ContractMode: parseResult.GetValue(contractModeOption) ?? "debug",
            TimeoutSeconds: parseResult.GetValue(timeoutOption),
            IncludeImplicitSystemUsing: !parseResult.GetValue(noImplicitSystemOption));
    }

    internal sealed record PreparedExecution(string Dotnet, List<CompiledUnit> Units, List<CompiledUnit> TestUnits);

    /// <summary>
    /// Shared run/test prologue: resolve sources, locate the dotnet CLI, and
    /// compile everything. Returns null with <paramref name="exitCode"/> set
    /// when any step fails. Top-level tests/*.calr files are test sources:
    /// without <paramref name="testReferences"/> (<c>calor run</c>) they are
    /// left out of the compilation; with it they are compiled in the same
    /// compilation as the library, against the returned test-framework
    /// assemblies, and their C# is returned in <see cref="PreparedExecution.TestUnits"/>.
    /// </summary>
    internal static PreparedExecution? Prepare(string path, ExecutionSettings settings, out int exitCode,
        Func<string, IReadOnlyList<string>?>? testReferences = null)
    {
        exitCode = 0;

        var sources = ResolveSources(path, out var testSources, out var error);
        if (sources != null && testReferences == null && sources.Count == 0)
        {
            sources = null;
            error = $"No .calr program sources found in directory: {path} (top-level tests/*.calr files are tests and are not part of the program)";
        }

        if (sources == null)
        {
            Console.Error.WriteLine($"Error: {error}");
            exitCode = 2;
            return null;
        }

        var dotnet = FindDotnet();
        if (dotnet == null)
        {
            Console.Error.WriteLine(DotnetMissingMessage);
            exitCode = 2;
            return null;
        }

        IReadOnlyList<string> references = [];
        if (testReferences == null)
        {
            testSources = [];
        }
        else if (testSources.Count > 0)
        {
            var resolved = testReferences(dotnet);
            if (resolved == null)
            {
                exitCode = 2;
                return null;
            }

            references = resolved;
        }

        var compiled = CompileSources(sources, settings, testSources, references);
        if (compiled == null)
        {
            exitCode = 1;
            return null;
        }

        return new PreparedExecution(dotnet, compiled.Value.Units, compiled.Value.TestUnits);
    }

    /// <summary>
    /// Resolves a path argument (a .calr file or a directory containing .calr files)
    /// to the list of library source files. Files under bin/, obj/, or reference/ directory
    /// segments are skipped (with a stderr warning listing them) — reference/ holds
    /// benchmark-pair reference solutions that duplicate the primary modules.
    /// .calr files directly in the directory's top-level tests/ folder are test
    /// sources: they are returned in <paramref name="testSources"/>, not as library
    /// sources (.calr files in subdirectories of tests/ stay library sources).
    /// Returns null and sets <paramref name="error"/> when the path is invalid or
    /// contains no Calor sources.
    /// </summary>
    internal static List<FileInfo>? ResolveSources(string path, out List<FileInfo> testSources, out string error)
    {
        error = string.Empty;
        testSources = [];

        if (File.Exists(path))
        {
            if (!path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Not a Calor source file (expected .calr extension): {path}";
                return null;
            }

            return [new FileInfo(Path.GetFullPath(path))];
        }

        if (Directory.Exists(path))
        {
            var sources = new List<FileInfo>();
            var skipped = new List<string>();
            foreach (var file in Directory.EnumerateFiles(path, "*.calr", SearchOption.AllDirectories)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                if (IsInExcludedDirectory(path, file))
                {
                    skipped.Add(Path.GetRelativePath(path, file));
                }
                else if (IsTestSource(path, file))
                {
                    testSources.Add(new FileInfo(Path.GetFullPath(file)));
                }
                else
                {
                    sources.Add(new FileInfo(Path.GetFullPath(file)));
                }
            }

            if (skipped.Count > 0)
            {
                Console.Error.WriteLine(
                    $"Warning: skipping {skipped.Count} .calr file(s) under bin/, obj/, or reference/ directories: " +
                    string.Join(", ", skipped));
            }

            if (sources.Count == 0 && testSources.Count == 0)
            {
                error = $"No .calr files found in directory: {path}";
                return null;
            }

            return sources;
        }

        error = $"File or directory not found: {path}";
        return null;
    }

    /// <summary>
    /// True for a file directly in the top-level tests/ folder of <paramref name="root"/>.
    /// The folder name compares case-insensitively except on Linux, matching how
    /// tests/*.cs discovery resolves the folder on each file system's default.
    /// </summary>
    internal static bool IsTestSource(string root, string file)
    {
        var segments = Path.GetRelativePath(root, file)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Length == 2 && segments[0].Equals("tests",
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsInExcludedDirectory(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // Only directory segments count — the file name itself is never an exclusion key.
        return segments.Take(segments.Length - 1).Any(s =>
            s.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("reference", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Compiles all sources in-process through <see cref="CompilationDriver"/> —
    /// the same orchestration as the top-level compile command, so warnings
    /// (including permissive demotions) are always printed and cross-module
    /// effect enforcement honors the permissive policy. Returns null on errors.
    /// </summary>
    internal static (List<CompiledUnit> Units, List<CompiledUnit> TestUnits)? CompileSources(
        IReadOnlyList<FileInfo> sources, ExecutionSettings settings,
        IReadOnlyList<FileInfo>? testSources = null, IReadOnlyList<string>? testReferences = null)
    {
        var units = new List<CompiledUnit>();
        var testUnits = new List<CompiledUnit>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedTestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tests = new HashSet<string>((testSources ?? []).Select(f => f.FullName), StringComparer.Ordinal);
        var policy = settings.Permissive ? UnknownCallPolicy.Permissive : UnknownCallPolicy.Strict;

        var result = CompilationDriver.CompileAll(
            [.. sources, .. testSources ?? []],
            file => new CompilationOptions
            {
                Verbose = settings.Verbose,
                IncludeImplicitSystemUsing = settings.IncludeImplicitSystemUsing,
                EnforceEffects = settings.EnforceEffects,
                UnknownCallPolicy = policy,
                VerifyContracts = settings.Verify,
                ElideProvenGuards = !settings.KeepProvenGuards,
                ContractMode = CompilationDriver.ParseContractMode(settings.ContractMode),
                ProjectDirectory = Path.GetDirectoryName(file.FullName),
                // One project pass binds every module in a shared image, so the
                // test framework is referenced by all sources, not only the tests.
                ReferencedAssemblyPaths = testReferences
            },
            crossModuleEnforcement: settings.EnforceEffects,
            crossModulePolicy: policy,
            onCompiled: (file, compileResult) =>
            {
                var isTest = tests.Contains(file.FullName);
                (isTest ? testUnits : units).Add(new CompiledUnit(
                    UniqueUnitName(file, isTest ? usedTestNames : usedNames), compileResult.GeneratedCode));
            });

        return result.AnyErrors ? null : (units, testUnits);
    }

    /// <summary>Generated file name for a source, unique within one generated project.</summary>
    internal static string UniqueUnitName(FileInfo file, HashSet<string> usedNames)
    {
        var baseName = Path.GetFileNameWithoutExtension(file.Name);
        var fileName = $"{baseName}.g.cs";
        for (var i = 2; !usedNames.Add(fileName); i++)
        {
            fileName = $"{baseName}_{i}.g.cs";
        }

        return fileName;
    }

    /// <summary>
    /// Creates an isolated temp workspace. Empty Directory.Build.props/targets
    /// insulate the materialized projects from any repository-level MSBuild
    /// customization above the temp directory.
    /// </summary>
    internal static string CreateWorkspace(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project />");
        return dir;
    }

    /// <summary>
    /// Writes the generated C# files and a .csproj into <paramref name="projectDir"/>.
    /// The project references the Calor.Runtime assembly shipped next to the running
    /// compiler (works both for repo dev builds, where the ProjectReference copies it
    /// to the compiler output, and for the installed global tool).
    /// </summary>
    internal static string WriteProject(string projectDir, string projectName, bool executable, IReadOnlyList<CompiledUnit> units,
        bool includeImplicitSystemUsing = true)
    {
        Directory.CreateDirectory(projectDir);
        foreach (var unit in units)
        {
            File.WriteAllText(Path.Combine(projectDir, unit.FileName), unit.GeneratedCode);
        }

        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <OutputType>{(executable ? "Exe" : "Library")}</OutputType>
                <TargetFramework>{TargetFramework}</TargetFramework>
                <ImplicitUsings>disable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <CheckForOverflowUnderflow>false</CheckForOverflowUnderflow>
                <AssemblyName>{projectName}</AssemblyName>
              </PropertyGroup>
              {(includeImplicitSystemUsing ? "<ItemGroup><Using Include=\"System\" /></ItemGroup>" : "")}

            {RuntimeReference()}

            </Project>
            """;

        var csprojPath = Path.Combine(projectDir, $"{projectName}.csproj");
        File.WriteAllText(csprojPath, csproj);
        return csprojPath;
    }

    /// <summary>
    /// MSBuild item group referencing the Calor.Runtime assembly shipped next to
    /// the running compiler, which generated C# may use.
    /// </summary>
    internal static string RuntimeReference()
    {
        var runtimePath = Path.Combine(AppContext.BaseDirectory, "Calor.Runtime.dll");
        return File.Exists(runtimePath)
            ? $"""
                 <ItemGroup>
                   <Reference Include="Calor.Runtime">
                     <HintPath>{EscapeForMsBuildValue(runtimePath)}</HintPath>
                     <Private>true</Private>
                   </Reference>
                 </ItemGroup>
               """
            : "  <!-- Calor.Runtime.dll not found next to the compiler; runtime types unavailable -->";
    }

    /// <summary>
    /// Escapes a path for use as an MSBuild element value: first MSBuild special
    /// characters (%, $, @, ', ;, ?, *) so the evaluator takes them literally,
    /// then XML entities so the project file stays well-formed.
    /// </summary>
    internal static string EscapeForMsBuildValue(string value)
    {
        var msbuildEscaped = value
            .Replace("%", "%25") // must be first — the escapes below introduce '%'
            .Replace("$", "%24")
            .Replace("@", "%40")
            .Replace("'", "%27")
            .Replace(";", "%3B")
            .Replace("?", "%3F")
            .Replace("*", "%2A");
        return SecurityElement.Escape(msbuildEscaped) ?? msbuildEscaped;
    }

    /// <summary>
    /// Locates the dotnet CLI on PATH (or DOTNET_ROOT). Returns null when the
    /// .NET SDK is not installed.
    /// </summary>
    internal static string? FindDotnet()
    {
        var exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                // Windows PATH entries may be quoted ("C:\Program Files\dotnet").
                var candidate = Path.Combine(dir.Trim().Trim('"'), exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry — skip it.
            }
        }

        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(dotnetRoot))
        {
            var candidate = Path.Combine(dotnetRoot, exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Runs a process with inherited stdio (output streams directly to the console)
    /// and returns its exit code. If the process exceeds <paramref name="timeout"/>,
    /// its entire process tree is killed and <see cref="TimeoutExitCode"/> is returned.
    /// </summary>
    internal static int RunProcess(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi);
        if (process == null)
        {
            Console.Error.WriteLine($"Error: failed to start process: {fileName}");
            return 2;
        }

        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            KillProcessTree(process);
            Console.Error.WriteLine($"Error: process timed out after {timeout.TotalSeconds:0}s: {fileName} {string.Join(' ', arguments)}");
            return TimeoutExitCode;
        }

        return process.ExitCode;
    }

    /// <summary>
    /// Runs a process capturing its combined output. Used for build steps so
    /// MSBuild noise stays hidden unless the build fails, in which case the
    /// buffered output is replayed. With <paramref name="stream"/> (--verbose)
    /// output is streamed to the console live instead of buffered. Applies the
    /// same timeout/kill-tree semantics as <see cref="RunProcess"/>.
    /// </summary>
    internal static int RunProcessCaptured(string fileName, IReadOnlyList<string> arguments, string workingDirectory, bool stream, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var stdOut = new StringBuilder();
        var stdErr = new StringBuilder();

        using var process = new Process();
        process.StartInfo = psi;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (stream)
            {
                Console.Out.WriteLine(e.Data);
            }
            else
            {
                lock (stdOut) stdOut.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (stream)
            {
                Console.Error.WriteLine(e.Data);
            }
            else
            {
                lock (stdErr) stdErr.AppendLine(e.Data);
            }
        };

        try
        {
            if (!process.Start())
            {
                Console.Error.WriteLine($"Error: failed to start process: {fileName}");
                return 2;
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Console.Error.WriteLine($"Error: failed to start process: {fileName} ({ex.Message})");
            return 2;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            KillProcessTree(process);
            Console.Error.WriteLine($"Error: process timed out after {timeout.TotalSeconds:0}s: {fileName} {string.Join(' ', arguments)}");
            return TimeoutExitCode;
        }

        // A second, untimed WaitForExit drains the async output handlers
        // (WaitForExit(int) returning true does not wait for stream EOF).
        process.WaitForExit();

        if (!stream && process.ExitCode != 0)
        {
            lock (stdOut)
            {
                if (stdOut.Length > 0) Console.Out.Write(stdOut.ToString());
            }

            lock (stdErr)
            {
                if (stdErr.Length > 0) Console.Error.Write(stdErr.ToString());
            }
        }

        return process.ExitCode;
    }

    internal sealed record ProcessResult(int ExitCode, string Output, bool TimedOut = false);

    internal static async Task<ProcessResult> CaptureProcessAsync(
        string fileName, IReadOnlyList<string> arguments, string workingDirectory,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return new ProcessResult(2, $"Failed to start process: {fileName}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new ProcessResult(2, $"Failed to start process: {fileName}: {ex.Message}");
        }

        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var stdout = process.StandardOutput.ReadToEndAsync(linked.Token);
        var stderr = process.StandardError.ReadToEndAsync(linked.Token);
        var completion = Task.WhenAll(process.WaitForExitAsync(linked.Token), stdout, stderr);
        try
        {
            // A descendant can retain a pipe after the root exits. The deadline
            // covers both root exit and stream EOF, not only WaitForExitAsync.
            await completion.WaitAsync(linked.Token);
            return new ProcessResult(process.ExitCode, (await stdout) + (await stderr));
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The process exited between inspection and termination.
            }
            process.StandardOutput.BaseStream.Dispose();
            process.StandardError.BaseStream.Dispose();
            // Observe read failures without waiting indefinitely for an inherited
            // handle in an already-orphaned descendant.
            _ = completion.ContinueWith(
                task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            return new ProcessResult(TimeoutExitCode, $"Process timed out after {timeout.TotalSeconds:0}s.", TimedOut: true);
        }
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort: the process may have exited between the timeout and the kill.
        }
    }

    /// <summary>
    /// Deletes the workspace unless --keep-temp was requested, in which case its
    /// path is printed so the materialized project can be inspected.
    /// </summary>
    internal static void FinishWorkspace(string workspace, bool keepTemp)
    {
        if (keepTemp)
        {
            Console.WriteLine($"Workspace kept at: {workspace}");
            return;
        }

        try
        {
            Directory.Delete(workspace, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup; temp directories are reaped by the OS eventually.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
