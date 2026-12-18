using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Calor.Compiler;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Effects;
using Calor.Compiler.Effects.Manifests;
using Calor.Compiler.Reporting;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;
using CompilerProgram = Calor.Compiler.Program;

namespace Calor.ProofInventory;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private sealed record Manifest(int SchemaVersion, ProofInput[] Files);

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var arguments = new Queue<string>(args);
            var inputs = new List<ProofInput>();
            var errors = new List<string>();
            (string Base, string Head)? policy = null;
            string? project = null, framework = null;
            var manifest = false;
            var corpus = false;
            while (arguments.TryDequeue(out var arg))
            {
                switch (arg)
                {
                    case "--corpus":
                        corpus = true;
                        using (var rows = JsonDocument.Parse(Console.OpenStandardInput()))
                        {
                            foreach (var row in rows.RootElement.EnumerateArray())
                            {
                                var kind = row.GetProperty("class").GetString();
                                if (kind == "unwritten") continue;
                                if (kind is not ("native" or "partly_preserved" or "whole_file_preserved"))
                                    throw new InvalidDataException("Unknown migration class.");
                                var path = row.GetProperty("output").GetString()
                                    ?? throw new InvalidDataException("Missing migration output.");
                                inputs.Add(new(Path.GetFullPath(path), path, "", "corpus", kind,
                                    Path.GetFileName(Environment.CurrentDirectory)));
                            }
                        }
                        break;
                    case "--manifest":
                        manifest = true;
                        var file = Path.GetFullPath(arguments.Dequeue());
                        var list = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(file), Json);
                        if (list is not { SchemaVersion: 1, Files.Length: > 0 })
                            throw new InvalidDataException("Expected nonempty schemaVersion 1 manifest.");
                        foreach (var row in list.Files)
                        {
                            if (row == null || Path.IsPathRooted(row.LogicalPath)
                                || !row.LogicalPath.EndsWith(".calr", StringComparison.Ordinal)
                                || row.LogicalPath.Split('/', '\\').Any(p => p is "" or ".." or ".")
                                || string.IsNullOrWhiteSpace(row.Sha256))
                                throw new InvalidDataException("Missing digest or invalid logical source path.");
                            inputs.Add(row with { Path = Path.GetFullPath(row.Path, Path.GetDirectoryName(file)!) });
                        }
                        break;
                    case "--project":
                        project = Path.GetFullPath(arguments.Dequeue());
                        if (!File.Exists(project) || !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                            throw new ArgumentException($"Expected an existing .csproj file: {project}");
                        break;
                    case "--framework": framework = arguments.Dequeue(); break;
                    case "--policy":
                        if (policy != null) throw new ArgumentException("Specify only one policy.");
                        policy = (arguments.Dequeue(), arguments.Dequeue());
                        break;
                    default:
                        if (arg.StartsWith('-')) throw new ArgumentException($"Unknown argument {arg}.");
                        IEnumerable<string> paths = Directory.Exists(arg)
                            ? Directory.EnumerateFiles(arg, "*.calr", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                            : [arg];
                        foreach (var path in paths)
                        {
                            var full = Path.GetFullPath(path);
                            inputs.Add(new(full, full, "", "", "", ""));
                        }
                        break;
                }
            }
            if (inputs.Count == 0 || corpus && (project == null || inputs.Any(i => i.Stratum != "corpus"))
                || manifest && (project != null || inputs.Any(i => i.Sha256 == ""))
                || framework != null && project == null ||
                inputs.DistinctBy(i => (i.Stratum, i.Layer, i.Project, i.LogicalPath)).Count() != inputs.Count)
                throw new ArgumentException("Supply unique files or directories [--project path --framework tfm], or --manifest path.");

            var compiler = typeof(CompilerProgram).Assembly;
            var digest = Hash(compiler.Location);
#if ENTRY_COMPILER
            if (digest != "8b8dc9ac00cdd7e25bb999dc72b412d1e8c5e696aa6fe04bfa2c2f3e70637a8b")
                throw new InvalidDataException("Not the published 0.35 entry compiler E.");
#endif
            var nativeName = OperatingSystem.IsWindows() ? "libz3.dll" : OperatingSystem.IsMacOS() ? "libz3.dylib" : "libz3.so";
            var native = Path.Combine(AppContext.BaseDirectory, nativeName);
            if (!File.Exists(native))
                native = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", nativeName);
            if (!File.Exists(native) || !Z3ContextFactory.IsAvailable)
                errors.Add("Required local Z3 native asset or solver unavailable.");
            var files = new List<ProofFile>();
            var generated = new List<GeneratedCSharpSource>();
            var context = project == null ? null : await GeneratedCSharpCompiler.ResolveProjectContextAsync(
                project, includeImplicitSystemUsing: false, targetFramework: framework);
            var references = context?.References?.Select(r => r.Path).ToArray();
            var configure = context == null ? null : CrossModule(inputs);
            var options = Options(new ManifestLoader(), true);
            foreach (var input in inputs)
            {
                var bytes = File.ReadAllBytes(input.Path);
                var hash = Compiler.Reporting.ProofInventory.Digest(bytes);
                if (manifest && !hash.Equals(input.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Digest mismatch: {input.LogicalPath}");
                var source = new UTF8Encoding(false, true).GetString(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));
                var loader = new ManifestLoader();
                var current = Options(loader, true);
                var sourcePath = project == null ? input.LogicalPath : input.Path;
                var result = CompilerProgram.Compile(source, sourcePath, current);
                string? forced = result.GeneratedCode;
                if (result.GeneratedCode.Length != 0 &&
                    (current.VerificationResults?.Functions.Any(f => f.PostconditionResults.Count > 0) == true
                    || current.ObligationResults?.Obligations.Any(o =>
                        o.Kind != Calor.Compiler.Verification.Obligations.ObligationKind.IndexBounds || o.ParameterName != null) == true))
                {
                    var control = Options(new ManifestLoader(), false);
                    forced = CompilerProgram.Compile(source, sourcePath, control).GeneratedCode;
                }
                var observed = ProofObservations.Read(input with { Sha256 = hash, Path = corpus ? input.LogicalPath : input.Path }, bytes.Length,
                    source, current, result, loader, forced);
                files.Add(observed);
                if (context != null && result.GeneratedCode.Length != 0)
                    generated.Add(new(result.GeneratedCode, Path.ChangeExtension(input.LogicalPath, ".g.cs"), input.LogicalPath));
            }
            if (context != null && generated.Count > 0)
            {
                var validation = GeneratedCSharpCompiler.Validate(generated, context);
                foreach (var diagnostic in validation.CompilationErrors)
                {
                    var path = diagnostic.Location.SourceTree?.FilePath;
                    var index = files.FindIndex(f => Path.ChangeExtension(f.Input.LogicalPath, ".g.cs") == path);
                    if (index < 0)
                    {
                        errors.Add($"Project validation: {diagnostic}");
                        continue;
                    }
                    var entry = files[index];
                    files[index] = entry with { Diagnostics = [.. entry.Diagnostics,
                        new(diagnostic.Id, "Error", diagnostic.GetMessage(), diagnostic.Location.SourceSpan.Start)] };
                }
            }
            var header = new Dictionary<string, object?>
            {
                ["verifyContracts"] = options.VerifyContracts, ["verifyRefinements"] = options.VerifyRefinements,
                ["contractMode"] = options.ContractMode, ["elideProvenGuards"] = options.ElideProvenGuards,
                ["verificationTimeoutMs"] = options.VerificationTimeoutMs, ["cacheEnabled"] = false,
                ["runtime"] = RuntimeInformation.FrameworkDescription, ["rid"] = RuntimeInformation.RuntimeIdentifier,
                ["z3NativeSha256"] = File.Exists(native) ? Hash(native) : null,
                ["z3ManagedSha256"] = Hash(Path.Combine(AppContext.BaseDirectory, "Microsoft.Z3.dll")),
                ["obligationPolicy"] = options.ObligationPolicy, ["enableTypeChecking"] = options.EnableTypeChecking,
                ["strictBindInference"] = options.StrictBindInference, ["unsafeTranspileOnly"] = options.UnsafeTranspileOnly,
                ["enforceEffects"] = options.EnforceEffects, ["unknownCallPolicy"] = options.UnknownCallPolicy,
                ["strictEffects"] = options.StrictEffects, ["strictApi"] = options.StrictApi, ["requireDocs"] = options.RequireDocs,
                ["enableILAnalysis"] = options.EnableILAnalysis, ["allowUnsafeCode"] = options.AllowUnsafeCode,
                ["enableVerificationAnalyses"] = options.EnableVerificationAnalyses,
                ["experimentalFlags"] = options.ExperimentalFlags, ["deferGeneratedOutputValidation"] = options.DeferGeneratedOutputValidation,
                ["includeImplicitSystemUsing"] = options.IncludeImplicitSystemUsing, ["emitLineDirectives"] = options.EmitLineDirectives,
                ["project"] = project == null ? null : Path.GetRelativePath(Environment.CurrentDirectory, project),
                ["framework"] = framework, ["nullable"] = options.ProjectNullableContext,
                ["languageVersion"] = options.TargetLanguageVersion, ["preprocessorSymbols"] = options.PreprocessorSymbols,
                ["references"] = context?.References?.Select(r => new { path = Path.GetFileName(r.Path),
                    aliases = r.Aliases, sha256 = Hash(r.Path) }).ToArray()
            };
            var trust = policy is { } revisions
                ? await Classify(revisions.Base, revisions.Head, files, errors)
                : new ProofTrustRoots("unlocked", ["no-policy"]);
            if (corpus) files.RemoveAll(f => f.Input.Layer == "whole_file_preserved");
            var report = new Calor.Compiler.Reporting.ProofInventory(files, trust,
                compiler.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
                digest, Z3ContextFactory.GetZ3Version(), Hash(Assembly.GetExecutingAssembly().Location), header, errors);
            Console.WriteLine(JsonSerializer.Serialize(report, Json));
            return report.Complete ? 0 : 1;

            CompilationOptions Options(ManifestLoader loader, bool elide)
            {
                var config = new CompilationOptions
                {
                    VerifyContracts = true, VerifyRefinements = true, VerificationTimeoutMs = 5000,
                    VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
                    ContractMode = ContractMode.Debug, ElideProvenGuards = elide, StatusWriter = TextWriter.Null,
                    Context = new CompilationContext { SharedEffectResolver = new EffectResolver(loader) },
                    ProjectDirectory = project == null ? null : Path.GetDirectoryName(project),
                    ReferencedAssemblyPaths = references, PreprocessorSymbols = context?.PreprocessorSymbols?.ToArray(),
                    ProjectNullableContext = context?.NullableContextOptions ?? default,
                    TargetLanguageVersion = context?.LanguageVersion ?? default, AllowUnsafeCode = context?.AllowUnsafe ?? true,
                    DeferGeneratedOutputValidation = context != null
                };
                configure?.Invoke(config);
                return config;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or JsonException or MissingMemberException
            or TargetInvocationException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(e.GetBaseException().Message);
            return 2;
        }
    }

    private static string Hash(string path) => Calor.Compiler.Reporting.ProofInventory.Digest(File.ReadAllBytes(path));

    private static Action<CompilationOptions> CrossModule(List<ProofInput> inputs)
    {
        var types = typeof(CompilationOptions).GetProperty("CrossModuleTypes", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMemberException("CrossModuleTypes");
        var method = typeof(CompilerProgram).Assembly.GetType("Calor.Compiler.CompilationDriver", true)!
            .GetMethod("BuildCrossModuleFunctionMap", BindingFlags.NonPublic | BindingFlags.Static,
                [typeof(IReadOnlyList<FileInfo>), types.PropertyType.MakeByRefType(), typeof(bool)])
            ?? throw new MissingMethodException("BuildCrossModuleFunctionMap");
        object?[] args = [inputs.Select(i => new FileInfo(i.Path)).ToArray(), null, false];
        var functions = (IReadOnlyDictionary<string, CrossModuleFunctionTarget>)method.Invoke(null, args)!;
        return options =>
        {
            options.CrossModuleFunctionModules = functions;
            types.SetValue(options, args[1]);
        };
    }

    private sealed record LockedSource(string Path, string Sha256);
    private sealed record Classification(string TrustRoots, [property: JsonPropertyName("classification")] string ClassificationName, string? Base = null,
        string? Head = null, string[]? TrustRootReasonCodes = null, string[]? LockedPaths = null,
        LockedSource[]? LockedSources = null);

    private static async Task<ProofTrustRoots> Classify(string baseline, string head, List<ProofFile> files,
        List<string> errors)
    {
        if (new[] { baseline, head }.Any(id => id.Length is not (40 or 64) || !id.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("--policy requires two full commit IDs.");
        var command = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(CompilerProgram).Assembly.Location, "classify-change", baseline, head },
            RedirectStandardOutput = true, UseShellExecute = false
        };
        using var child = Process.Start(command) ?? throw new InvalidOperationException("Cannot start classify-change.");
        var output = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync();
        var result = JsonSerializer.Deserialize<Classification>(output, Json)
            ?? throw new InvalidDataException("Missing classify-change result.");
        ProofTrustRoots Reject(string reason)
        {
            errors.Add($"Cannot establish trust for all measured inputs: {reason}.");
            return new("violated", [reason], result.ClassificationName, baseline, head);
        }
        if (result.TrustRoots == "violated" && result.TrustRootReasonCodes is { Length: > 0 }
            && result.Base == baseline && result.Head == head)
        {
            errors.Add("classify-change reported a trust violation.");
            return new("violated", result.TrustRootReasonCodes, result.ClassificationName, baseline, head, result.LockedPaths);
        }
        if (result.Base != baseline || result.Head != head || child.ExitCode is not (0 or 1)
            || result.ClassificationName != (child.ExitCode == 0 ? "implementation-only" : "obligation-changing"))
            return Reject("locked-head-unavailable");
        // The change-only classifier rejects every policy except unlocked.
        if (result.TrustRoots == "unlocked" && result.LockedPaths is null or [])
            return new("unlocked", result.TrustRootReasonCodes ?? [], result.ClassificationName, baseline, head, []);
        if (child.ExitCode != 0 || result.TrustRoots != "locked" || result.LockedPaths is not { Length: > 0 }
            || result.TrustRootReasonCodes is not [] || result.LockedSources == null)
            return Reject("locked-head-unavailable");
        using var git = Process.Start(new ProcessStartInfo("git")
        {
            ArgumentList = { "rev-parse", "--show-toplevel" }, RedirectStandardOutput = true, UseShellExecute = false
        }) ?? throw new InvalidOperationException("Cannot locate policy repository.");
        var root = (await git.StandardOutput.ReadToEndAsync()).TrimEnd('\r', '\n');
        await git.WaitForExitAsync();
        if (git.ExitCode != 0 || !Path.IsPathFullyQualified(root)) return Reject("locked-head-unavailable");
        foreach (var file in files)
        {
            var path = Path.GetRelativePath(root, file.Input.Path).Replace(Path.DirectorySeparatorChar, '/');
            if (path.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(path)
                || !result.LockedSources.Contains(new LockedSource(path, file.Input.Sha256)))
                return Reject("source-out-of-scope-or-modified");
        }
        return new("locked", [], result.ClassificationName, baseline, head, result.LockedPaths);
    }
}
