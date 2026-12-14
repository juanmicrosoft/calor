using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Effects;

/// <summary>
/// Resolution result for a cross-module function call: which module it came from,
/// the function's name, and the effects it declared via §E.
/// </summary>
public sealed record CrossModuleResolution(
    string ModulePath,
    string ModuleName,
    string FunctionName,
    EffectSet DeclaredEffects,
    bool Declared = true,
    IReadOnlyList<string>? ParameterTypes = null);

/// <summary>
/// Tracks declared effects of public/internal Calor functions across multiple modules,
/// so that cross-module callers can verify their §E declarations cover the effects
/// of functions they call.
///
/// Registry keys:
///   - Bare function name: "SaveOrder" → unique match only (skipped if ambiguous across modules)
///   - Module-qualified: "OrderService.SaveOrder"
///   - Class-qualified for class methods: "ClassName.MethodName"
///
/// The registry is built from <see cref="EffectSummary"/> — a serializable projection of
/// each module's public surface. This lets warm builds mix fresh summaries (from files
/// that just recompiled) with cached summaries (from files that were incrementally skipped)
/// without needing ASTs for the skipped files.
/// </summary>
public sealed class CrossModuleEffectRegistry
{
    private readonly Dictionary<string, List<CrossModuleResolution>> _qualified =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CrossModuleResolution>> _bareName =
        new(StringComparer.Ordinal);

    private CrossModuleEffectRegistry() { }

    /// <summary>
    /// Diagnostics produced while building the registry (e.g., Calor0417 for undeclared
    /// public functions). These must be reported by the caller.
    /// </summary>
    public List<Diagnostic> BuildDiagnostics { get; } = new();

    /// <summary>
    /// Build the registry from a set of module summaries. This is the primary entry point;
    /// warm builds pass in a mix of freshly-computed and cache-restored summaries.
    /// Null list fields on a summary (e.g., from a hand-edited or partial cache) are
    /// tolerated — treated as empty.
    /// </summary>
    public static CrossModuleEffectRegistry Build(
        IReadOnlyList<(EffectSummary Summary, string FilePath)> summaries)
    {
        var registry = new CrossModuleEffectRegistry();

        foreach (var (summary, filePath) in summaries)
        {
            if (summary.PublicFunctions != null)
            {
                foreach (var func in summary.PublicFunctions)
                {
                    if (func != null)
                        registry.RegisterFunction(summary.ModuleName ?? "", filePath, func);
                }
            }
            if (summary.PublicMethods != null)
            {
                foreach (var method in summary.PublicMethods)
                {
                    if (method != null)
                        registry.RegisterMethod(summary.ModuleName ?? "", filePath, method);
                }
            }
        }

        return registry;
    }

    /// <summary>
    /// Convenience overload: builds summaries from ASTs on the fly, then builds the registry.
    /// Used by the CLI path which has no build cache.
    /// </summary>
    public static CrossModuleEffectRegistry Build(
        IReadOnlyList<(ModuleNode Ast, string FilePath)> modules)
    {
        // The driver's cross-module map, as `calor build` passes it.
        return Build(EffectSummaryBuilder.BuildAll(modules));
    }

    private void RegisterFunction(string moduleName, string filePath, EffectFunctionSummary func)
    {
        if (!func.HasEffectDeclaration)
        {
            BuildDiagnostics.Add(new Diagnostic(
                DiagnosticCode.UndeclaredPublicFunction,
                $"Public function '{func.Name}' in module '{moduleName}' has no effect declaration. " +
                $"Cross-module callers cannot verify effect safety. Add an indented ! row to declare effects.",
                new TextSpan(0, 0, func.DeclarationLine, func.DeclarationColumn),
                DiagnosticSeverity.Warning,
                filePath));
        }

        var resolution = new CrossModuleResolution(
            filePath, moduleName, func.Name, RowOf(func), func.HasEffectDeclaration, func.ParameterTypes);

        AddQualified($"{moduleName}.{func.Name}", resolution);
        AddBareName(func.Name, resolution);
    }

    private void RegisterMethod(string moduleName, string filePath, EffectFunctionSummary method)
    {
        var className = method.ClassName ?? "";
        var qualifiedName = string.IsNullOrEmpty(className) ? method.Name : $"{className}.{method.Name}";

        if (!method.HasEffectDeclaration)
        {
            BuildDiagnostics.Add(new Diagnostic(
                DiagnosticCode.UndeclaredPublicFunction,
                $"Public method '{qualifiedName}' in module '{moduleName}' has no effect declaration. " +
                $"Cross-module callers cannot verify effect safety. Add an indented ! row to declare effects.",
                new TextSpan(0, 0, method.DeclarationLine, method.DeclarationColumn),
                DiagnosticSeverity.Warning,
                filePath));
        }

        var resolution = new CrossModuleResolution(
            filePath, moduleName, qualifiedName, RowOf(method), method.HasEffectDeclaration, method.ParameterTypes);

        AddQualified($"{moduleName}.{qualifiedName}", resolution);
        AddQualified(qualifiedName, resolution);
    }

    // A function without a declared row is Unknown to its callers. On its own it stays
    // unregistered (Calor0417 above); as one of several overloads it makes the name's
    // charge Unknown, so the declared overloads cannot stand in for it (#2060).
    private static EffectSet RowOf(EffectFunctionSummary function) =>
        function.HasEffectDeclaration ? EffectSummaryBuilder.ToEffectSet(function.DeclaredEffects) : EffectSet.Unknown;

    private void AddQualified(string key, CrossModuleResolution resolution) => Add(_qualified, key, resolution);

    private void AddBareName(string name, CrossModuleResolution resolution) => Add(_bareName, name, resolution);

    private static void Add(Dictionary<string, List<CrossModuleResolution>> index, string key, CrossModuleResolution resolution)
    {
        if (!index.TryGetValue(key, out var list))
        {
            list = new List<CrossModuleResolution>();
            index[key] = list;
        }
        list.Add(resolution);
    }

    /// <summary>
    /// Try to resolve a call target to a registered cross-module function.
    /// Resolution priority:
    ///   1. Exact qualified match (e.g., "OrderService.SaveOrder" or "ClassName.MethodName").
    ///   2. Bare name match — only if every registration comes from one module (one
    ///      function, or overloads of one function).
    /// A call target names functions, not an overload, so a name with several overloads
    /// resolves to the union of their declared rows (#2060): the call is charged at least
    /// the row of whichever overload it binds to. When the call's bound argument types
    /// match exactly one overload's parameter types, and every overload has a known
    /// signature, that overload is the one C# selects (an identity conversion is always
    /// best), so only its row is charged. Returns null if the target is not registered,
    /// has no declared overload, or the bare name spans several modules.
    /// </summary>
    public CrossModuleResolution? TryResolve(string callTarget, IReadOnlyList<string>? argumentTypes = null)
    {
        if (string.IsNullOrEmpty(callTarget))
            return null;

        if (_qualified.TryGetValue(callTarget, out var qualified))
            return Merge(qualified, argumentTypes);

        if (!callTarget.Contains('.') &&
            _bareName.TryGetValue(callTarget, out var matches) &&
            matches.Select(match => (match.ModulePath, match.ModuleName)).Distinct().Count() == 1)
        {
            return Merge(matches, argumentTypes);
        }

        return null;
    }

    /// <summary>
    /// The 0.32 answer, for the report-only migration rule (#2060): a qualified name took its
    /// first declared registration, and a bare name resolved only when exactly one declared
    /// function had it.
    /// </summary>
    internal CrossModuleResolution? TryResolveAt032(string callTarget)
    {
        if (string.IsNullOrEmpty(callTarget))
            return null;
        if (_qualified.TryGetValue(callTarget, out var qualified))
            return qualified.FirstOrDefault(resolution => resolution.Declared);
        if (!callTarget.Contains('.') && _bareName.TryGetValue(callTarget, out var matches)
            && matches.Where(match => match.Declared).Take(2).ToList() is [var single])
            return single;
        return null;
    }

    private static List<CrossModuleResolution> Select(List<CrossModuleResolution> overloads,
        IReadOnlyList<string>? argumentTypes)
    {
        if (overloads.Count < 2 || argumentTypes == null
            || overloads.Any(overload => overload.ParameterTypes == null))
            return overloads;
        var exact = overloads.Where(overload => overload.ParameterTypes!.SequenceEqual(argumentTypes, StringComparer.Ordinal))
            .ToList();
        return exact.Count == 1 ? exact : overloads;
    }

    private static CrossModuleResolution? Merge(List<CrossModuleResolution> overloads,
        IReadOnlyList<string>? argumentTypes)
    {
        // A lone undeclared function keeps its pre-#2060 treatment: not registered.
        if (overloads.Count == 1)
            return overloads[0].Declared ? overloads[0] : null;
        var selected = Select(overloads, argumentTypes);
        var row = selected.Aggregate(EffectSet.Empty, (union, overload) => union.Union(overload.DeclaredEffects));
        return selected[0] with { DeclaredEffects = row };
    }
}
