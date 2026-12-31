using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Calor.Evaluation.Equivalence;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Calor.Evaluation.DetectionMatrix;

/// <summary>
/// A public analyzer package at one exact version. <see cref="RuleIds"/> is how many distinct
/// rule ids it declares. <see cref="AllRulesConfig"/> names the package's own configuration file
/// for its broadest mode, when it ships one.
/// </summary>
public sealed record AnalyzerPackage(string Package, string Version, string License, int RuleIds, string? AllRulesConfig);

/// <summary>
/// One C# condition. <see cref="AllRules"/> turns each listed analyzer to its broadest mode:
/// its own configuration file for that mode, or every rule as a warning when it ships none.
/// Otherwise each rule keeps the severity its analyzer ships with.
/// <see cref="AdditionalFiles"/> are analyzer configuration files, passed as a project's
/// <c>AdditionalFiles</c> are. <see cref="PromoteInClass"/> turns the diagnostics of the case's
/// own class into errors. <see cref="Unmatched"/> names the spec-bearing classes whose property
/// the condition does not state, each with the reason; a case of such a class reads
/// <c>unmatched</c> under the condition.
/// </summary>
public sealed record CSharpCondition(
    string Id,
    bool CheckedArithmetic,
    IReadOnlyList<AnalyzerPackage> Analyzers,
    bool AllRules,
    IReadOnlyList<(string Name, string Text)> AdditionalFiles,
    bool PromoteInClass,
    IReadOnlyDictionary<string, string> Unmatched);

/// <summary>
/// The two C# conditions of the detection matrix (docs/plans/detection-matrix-design.md,
/// section 4), static half: the twin is compiled by Roslyn with the condition's analyzers and
/// every warning and error is attributed by site and class, as <see cref="CalorDetectionRunner"/>
/// does for Calor. Nothing here runs MSBuild; section 18 records the comparison with
/// <c>dotnet build</c>.
/// </summary>
public static class CSharpDetectionRunner
{
    public const string DefaultCondition = "csharp-default";
    public const string EquippedCondition = "csharp-equipped";
    public const string ConditionsFile = "csharp-conditions.json";
    /// <summary>Where the project file copies each downloaded analyzer: <c>&lt;package&gt;/&lt;version&gt;</c> under this directory.</summary>
    public const string AnalyzerRoot = "DetectionMatrixAnalyzers";
    private const string ConditionsSchema = "detection-matrix-csharp-conditions/1";

    /// <summary>
    /// What the SDK passes for a <c>net10.0</c> project: warning waves up to the framework's
    /// version. Without it the compiler would not report CS8981 on the SQL subject's type name.
    /// </summary>
    private const int SdkWarningLevel = 10;

    /// <summary>The assembly attributes the SDK generates for every project; two analyzer rules report an assembly without them.</summary>
    private const string SdkAssemblyInfo =
        "[assembly: System.Reflection.AssemblyCompanyAttribute(\"twin\")]\n" +
        "[assembly: System.Reflection.AssemblyConfigurationAttribute(\"Debug\")]\n" +
        "[assembly: System.Reflection.AssemblyFileVersionAttribute(\"1.0.0.0\")]\n" +
        "[assembly: System.Reflection.AssemblyInformationalVersionAttribute(\"1.0.0\")]\n" +
        "[assembly: System.Reflection.AssemblyProductAttribute(\"twin\")]\n" +
        "[assembly: System.Reflection.AssemblyTitleAttribute(\"twin\")]\n" +
        "[assembly: System.Reflection.AssemblyVersionAttribute(\"1.0.0.0\")]\n";

    public static IReadOnlyList<CSharpCondition> LoadConditions(string repoRoot)
    {
        var path = Path.Combine(repoRoot, DetectionCases.RelativeRoot, ConditionsFile);
        var root = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new InvalidDataException($"{path}: not a JSON object");
        Expect(Keys(root).SequenceEqual(["analyzers", "conditions", "note", "schema"]), path, "fields must be exactly schema, note, analyzers, conditions");
        Expect(root["schema"]!.GetValue<string>() == ConditionsSchema, path, $"schema must be {ConditionsSchema}");

        var packages = new Dictionary<string, AnalyzerPackage>(StringComparer.Ordinal);
        foreach (var node in root["analyzers"]!.AsArray())
        {
            var entry = node!.AsObject();
            Expect(Keys(entry).SequenceEqual(["allRulesConfig", "license", "package", "ruleIds", "version"]), path,
                "an analyzer has package, version, license, ruleIds, allRulesConfig");
            var package = new AnalyzerPackage(entry["package"]!.GetValue<string>(), entry["version"]!.GetValue<string>(),
                entry["license"]!.GetValue<string>(), entry["ruleIds"]!.GetValue<int>(), entry["allRulesConfig"]?.GetValue<string>());
            Expect(packages.TryAdd(package.Package, package), path, $"duplicate analyzer {package.Package}");
        }

        var conditions = new List<CSharpCondition>();
        foreach (var node in root["conditions"]!.AsArray())
        {
            var entry = node!.AsObject();
            Expect(Keys(entry).SequenceEqual(["additionalFiles", "analyzers", "checkedArithmetic", "id", "promoteInClass", "rules", "unmatched"]), path,
                "a condition has id, checkedArithmetic, analyzers, rules, additionalFiles, promoteInClass, unmatched");
            var unmatched = entry["unmatched"]!.AsArray().Select(item => item!.AsObject()).ToArray();
            Expect(unmatched.All(item => Keys(item).SequenceEqual(["class", "reason"])), path, "an unmatched entry has class and reason");
            var files = entry["additionalFiles"]!.AsArray().Select(file => file!.AsObject()).ToArray();
            Expect(files.All(file => Keys(file).SequenceEqual(["name", "text"])), path, "an additional file has name and text");
            var rules = entry["rules"]!.GetValue<string>();
            Expect(rules is "default" or "all", path, "rules must be default or all");
            var names = entry["analyzers"]!.AsArray().Select(name => name!.GetValue<string>()).ToArray();
            Expect(names.Length > 0 && names.All(packages.ContainsKey), path, "a condition lists at least one declared analyzer");
            conditions.Add(new CSharpCondition(entry["id"]!.GetValue<string>(), entry["checkedArithmetic"]!.GetValue<bool>(),
                names.Select(name => packages[name]).ToArray(), rules == "all",
                files.Select(file => (file["name"]!.GetValue<string>(), file["text"]!.GetValue<string>())).ToArray(),
                entry["promoteInClass"]!.GetValue<bool>(),
                unmatched.ToDictionary(item => item["class"]!.GetValue<string>(), item => item["reason"]!.GetValue<string>(), StringComparer.Ordinal)));
        }
        Expect(conditions.Select(c => c.Id).SequenceEqual([DefaultCondition, EquippedCondition]), path,
            $"conditions must be {DefaultCondition} then {EquippedCondition}");
        return conditions;
    }

    public static IReadOnlyList<MatrixRow> RunAll(
        string repoRoot,
        IReadOnlyDictionary<string, DetectionClass> classes,
        IReadOnlyList<DetectionCase> cases,
        IReadOnlyList<CSharpCondition> conditions) =>
        cases.SelectMany(detectionCase => conditions.Select(condition =>
            Run(repoRoot, classes[detectionCase.Class], detectionCase, condition))).ToArray();

    public static MatrixRow Run(string repoRoot, DetectionClass detectionClass, DetectionCase detectionCase, CSharpCondition condition)
    {
        var source = File.ReadAllText(Path.Combine(repoRoot, detectionCase.CSharpPath));
        var (outcome, inClass, otherAtSite, outsideSite) =
            Analyze(source, detectionCase.CSharpPath, detectionCase.CSharpFunction, detectionClass.CSharpBuildCodes, condition);
        // The analyzers still run, so the row lists what they said at the site; none of it is about the property.
        if (outcome == CalorDetectionRunner.NoStaticSignal && condition.Unmatched.ContainsKey(detectionClass.Id))
            outcome = CalorDetectionRunner.Unmatched;
        return new MatrixRow(detectionCase.Id, detectionCase.Class, detectionCase.Role, condition.Id, outcome, inClass, otherAtSite, outsideSite);
    }

    /// <summary>
    /// One source file under one condition. A diagnostic is at the site when it starts inside
    /// the declaration of <paramref name="function"/>, and in class when its id is in
    /// <paramref name="inClassCodes"/>. Only warnings and errors are read.
    /// </summary>
    public static (string Outcome, IReadOnlyList<MatrixFinding> InClass, IReadOnlyList<MatrixFinding> OtherAtSite, IReadOnlyList<MatrixFinding> OutsideSite)
        Analyze(string source, string path, string function, IReadOnlySet<string> inClassCodes, CSharpCondition condition)
    {
        var analyzers = condition.Analyzers.SelectMany(package => Load(package).AsEnumerable()).ToImmutableArray();
        var severities = new Dictionary<string, ReportDiagnostic>(StringComparer.Ordinal);
        if (condition.AllRules)
            foreach (var package in condition.Analyzers)
                foreach (var (id, severity) in AllRules(package))
                    severities[id] = severity;
        if (condition.PromoteInClass)
            foreach (var code in inClassCodes)
                severities[code] = ReportDiagnostic.Error;

        var compilation = Compilation(source, path, "detection-matrix-case", condition.CheckedArithmetic, severities);
        var tree = compilation.SyntaxTrees.Single(candidate => candidate.FilePath == path);
        var methods = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => method.Identifier.ValueText == function).ToArray();
        if (methods.Length != 1)
            throw new InvalidDataException($"{path}: expected one method {function}, found {methods.Length}");
        var site = methods[0].Span;

        var diagnostics = compilation
            .WithAnalyzers(analyzers, new CompilationWithAnalyzersOptions(
                new AnalyzerOptions(condition.AdditionalFiles.Select(file => (AdditionalText)new ConfigurationFile(file.Name, file.Text)).ToImmutableArray()),
                onAnalyzerException: null,
                concurrentAnalysis: false, logAnalyzerExecutionTime: false))
            .GetAllDiagnosticsAsync().GetAwaiter().GetResult();
        // An analyzer that threw would otherwise read as an analyzer that found nothing.
        if (diagnostics.FirstOrDefault(diagnostic => diagnostic.Id == "AD0001") is { } crash)
            throw new InvalidOperationException($"{path} ({condition.Id}): {crash.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}");

        var inClass = new List<MatrixFinding>();
        var otherAtSite = new List<MatrixFinding>();
        var outsideSite = new List<MatrixFinding>();
        foreach (var diagnostic in diagnostics.Where(d => !d.IsSuppressed && d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error))
        {
            var inTwin = diagnostic.Location.SourceTree == tree;
            var finding = new MatrixFinding(diagnostic.Id, diagnostic.Severity.ToString().ToLowerInvariant(),
                inTwin ? diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1 : 0);
            if (!inTwin || !site.Contains(diagnostic.Location.SourceSpan.Start))
                outsideSite.Add(finding);
            else if (inClassCodes.Contains(diagnostic.Id))
                inClass.Add(finding);
            else
                otherAtSite.Add(finding);
        }

        var anyError = inClass.Concat(otherAtSite).Concat(outsideSite).Any(finding => finding.Severity == "error");
        var outcome = inClass.Any(finding => finding.Severity == "error") ? CalorDetectionRunner.BuildError
            : inClass.Count > 0 ? CalorDetectionRunner.BuildWarning
            : anyError ? CalorDetectionRunner.Invalid
            : CalorDetectionRunner.NoStaticSignal;
        return (outcome, Sorted(inClass), Sorted(otherAtSite), Sorted(outsideSite));
    }

    /// <summary>
    /// The twin as a library: nullable enabled, the SDK's implicit usings, and only the shared
    /// framework's assemblies as references. The test host's own references are left out because
    /// an analyzer that sees a test framework treats the code as test code and skips rules.
    /// </summary>
    internal static CSharpCompilation Compilation(
        string source, string path, string assemblyName, bool checkedArithmetic,
        IReadOnlyDictionary<string, ReportDiagnostic>? severities = null)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        return CSharpCompilation.Create(assemblyName,
            [
                CSharpSyntaxTree.ParseText(PairDifferentialOracle.SdkImplicitUsings, parse, "GlobalUsings.g.cs"),
                CSharpSyntaxTree.ParseText(SdkAssemblyInfo, parse, "AssemblyInfo.g.cs"),
                CSharpSyntaxTree.ParseText(source, parse, path),
            ],
            FrameworkReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release,
                checkOverflow: checkedArithmetic, nullableContextOptions: NullableContextOptions.Enable, deterministic: true,
                warningLevel: SdkWarningLevel, specificDiagnosticOptions: severities)
                .WithSyntaxTreeOptionsProvider(NoTreeOptions.Instance));
    }

    /// <summary>
    /// A build always gives the compiler a per-file options provider, because MSBuild passes it
    /// configuration files, and SonarAnalyzer's symbolic execution dereferences it. This one
    /// answers that no file sets anything, so severities come from the compilation options alone.
    /// </summary>
    private sealed class ConfigurationFile(string name, string text) : AdditionalText
    {
        public override string Path => name;

        public override Microsoft.CodeAnalysis.Text.SourceText GetText(CancellationToken cancellationToken = default) =>
            Microsoft.CodeAnalysis.Text.SourceText.From(text);
    }

    private sealed class NoTreeOptions : SyntaxTreeOptionsProvider
    {
        public static readonly NoTreeOptions Instance = new();

        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) => GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
        {
            severity = ReportDiagnostic.Default;
            return false;
        }

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
        {
            severity = ReportDiagnostic.Default;
            return false;
        }
    }

    /// <summary>The image of <see cref="Compilation"/> with no analyzer and no promoted diagnostic, or the ids of its errors.</summary>
    internal static (byte[]? Image, IReadOnlyList<string> Errors) Emit(string source, string path, string assemblyName, bool checkedArithmetic)
    {
        using var stream = new MemoryStream();
        var emit = Compilation(source, path, assemblyName, checkedArithmetic).Emit(stream);
        var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Distinct().Order(StringComparer.Ordinal).ToArray();
        return emit.Success ? (stream.ToArray(), errors) : (null, errors);
    }

    private static readonly Lazy<IReadOnlyList<MetadataReference>> FrameworkReferences = new(() =>
    {
        var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(assembly => Path.GetDirectoryName(assembly) == framework)
            .Order(StringComparer.Ordinal).Select(assembly => (MetadataReference)MetadataReference.CreateFromFile(assembly)).ToArray();
    });

    // ----- analyzers -----

    private static readonly ConcurrentDictionary<AnalyzerPackage, ImmutableArray<DiagnosticAnalyzer>> Analyzers = new();

    public static string AnalyzerDirectory(AnalyzerPackage package) =>
        Path.Combine(AppContext.BaseDirectory, AnalyzerRoot, package.Package, package.Version);

    /// <summary>
    /// The package's broadest mode. With a configuration file: its
    /// <c>dotnet_diagnostic.&lt;id&gt;.severity</c> lines and nothing else, so a rule the file
    /// leaves out keeps its shipped default. Without one: every rule as a warning, or as an
    /// error where it ships as one.
    /// </summary>
    private static IEnumerable<(string Id, ReportDiagnostic Severity)> AllRules(AnalyzerPackage package)
    {
        if (package.AllRulesConfig is null)
            return Load(package).SelectMany(analyzer => analyzer.SupportedDiagnostics)
                .Select(descriptor => (descriptor.Id, descriptor.DefaultSeverity == DiagnosticSeverity.Error ? ReportDiagnostic.Error : ReportDiagnostic.Warn));

        var path = Path.Combine(AnalyzerDirectory(package), package.AllRulesConfig);
        var rules = new List<(string, ReportDiagnostic)>();
        foreach (var line in File.ReadLines(path))
        {
            var match = System.Text.RegularExpressions.Regex.Match(line, @"^dotnet_diagnostic\.(\w+)\.severity\s*=\s*(\w+)\s*$");
            if (!match.Success) continue;
            rules.Add((match.Groups[1].Value, match.Groups[2].Value switch
            {
                "error" => ReportDiagnostic.Error,
                "warning" => ReportDiagnostic.Warn,
                "suggestion" => ReportDiagnostic.Info,
                "silent" => ReportDiagnostic.Hidden,
                "none" => ReportDiagnostic.Suppress,
                var other => throw new InvalidDataException($"{path}: unknown severity {other}"),
            }));
        }
        return rules.Count > 0 ? rules : throw new InvalidDataException($"{path}: no rule severity found");
    }

    /// <summary>The distinct rule ids the package's C# analyzers declare.</summary>
    public static IReadOnlySet<string> RuleIds(AnalyzerPackage package) =>
        Load(package).SelectMany(analyzer => analyzer.SupportedDiagnostics).Select(descriptor => descriptor.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Every C# analyzer in the package's directory, loaded once. Each package gets a load
    /// context of its own for its private dependencies; Roslyn itself resolves to the host's copy.
    /// A package whose rule count differs from its pin is an error, not a smaller analysis.
    /// </summary>
    private static ImmutableArray<DiagnosticAnalyzer> Load(AnalyzerPackage package) => Analyzers.GetOrAdd(package, static package =>
    {
        var directory = AnalyzerDirectory(package);
        if (!Directory.Exists(directory))
            throw new InvalidDataException(
                $"{directory}: analyzer {package.Package} {package.Version} was not copied. The version in {ConditionsFile} must match the PackageDownload in Calor.Evaluation.csproj.");
        var context = new AssemblyLoadContext($"detection-matrix-{package.Package}");
        context.Resolving += (resolving, name) =>
        {
            var candidate = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(candidate) ? resolving.LoadFromAssemblyPath(candidate) : null;
        };

        var analyzers = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.Ordinal))
            foreach (var type in LoadableTypes(context.LoadFromAssemblyPath(file)).OrderBy(type => type.FullName, StringComparer.Ordinal))
                if (!type.IsAbstract && typeof(DiagnosticAnalyzer).IsAssignableFrom(type)
                    && type.GetCustomAttribute<DiagnosticAnalyzerAttribute>() is { } attribute
                    && attribute.Languages.Contains(LanguageNames.CSharp))
                    analyzers.Add((DiagnosticAnalyzer)Activator.CreateInstance(type)!);

        var ruleIds = analyzers.SelectMany(analyzer => analyzer.SupportedDiagnostics).Select(descriptor => descriptor.Id).Distinct().Count();
        if (ruleIds != package.RuleIds)
            throw new InvalidDataException($"{package.Package} {package.Version}: {ruleIds} rule ids loaded, {ConditionsFile} pins {package.RuleIds}");
        return analyzers.ToImmutable();
    });

    /// <summary>
    /// An analyzer assembly also holds code fixes, which need the Workspaces assembly that a
    /// compiler does not load. Those types fail to load and are left out; analyzers do not
    /// depend on them, and the rule count pinned per package would show a missing analyzer.
    /// </summary>
    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException partial)
        {
            return partial.Types.Where(type => type is not null)!;
        }
    }

    private static IReadOnlyList<MatrixFinding> Sorted(IEnumerable<MatrixFinding> findings) =>
        findings.Distinct().OrderBy(f => f.Line).ThenBy(f => f.Code, StringComparer.Ordinal).ToArray();

    private static string[] Keys(JsonObject node) => node.Select(property => property.Key).Order(StringComparer.Ordinal).ToArray();

    private static void Expect(bool condition, string path, string message)
    {
        if (!condition)
            throw new InvalidDataException($"{path}: {message}");
    }
}
