using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Effects;

/// <summary>
/// Builds a serializable <see cref="EffectSummary"/> from a module AST. The summary
/// contains everything the cross-module effect pass needs — declared effects of public
/// functions, internal function names (for "is this an internal call?" decisions),
/// and per-caller call-target listings.
/// </summary>
public static class EffectSummaryBuilder
{
    public static EffectSummary Build(ModuleNode module) => Build(module, null);

    /// <summary>
    /// Summaries for a whole set of modules, built over the cross-module
    /// qualification map <c>calor build</c> passes (see
    /// <see cref="CrossModuleFunctionMap"/>). Without that map a qualified call
    /// into another module (<c>OrderService.SaveOrder()</c>) is not recognized as
    /// one, so every multi-module entry point that builds summaries from ASTs goes
    /// through here rather than <see cref="Build(ModuleNode)"/>.
    /// </summary>
    internal static List<(EffectSummary Summary, string FilePath)> BuildAll(
        IReadOnlyList<(ModuleNode Ast, string FilePath)> modules)
    {
        var crossModuleFunctions = CrossModuleFunctionMap(modules);
        var summaries = new List<(EffectSummary, string)>(modules.Count);
        foreach (var (ast, path) in modules)
            summaries.Add((Build(ast, crossModuleFunctions), path));
        return summaries;
    }

    /// <summary>
    /// The driver's cross-module function map over <paramref name="modules"/> —
    /// built only when there is more than one module, exactly as
    /// <c>CompilationDriver</c> builds it before calling
    /// <see cref="Build(ModuleNode, IReadOnlyDictionary{string, CodeGen.CrossModuleFunctionTarget})"/>.
    /// </summary>
    internal static IReadOnlyDictionary<string, CodeGen.CrossModuleFunctionTarget>? CrossModuleFunctionMap(
        IReadOnlyList<(ModuleNode Ast, string FilePath)> modules) =>
        modules.Count > 1
            ? CompilationDriver.BuildCrossModuleFunctionMap(modules.Select(module => module.Ast).ToList())
            : null;

    internal static EffectSummary Build(ModuleNode module,
        IReadOnlyDictionary<string, CodeGen.CrossModuleFunctionTarget>? crossModuleFunctions)
    {
        var summary = new EffectSummary
        {
            ModuleName = module.Name
        };

        foreach (var function in module.Functions)
        {
            summary.InternalFunctionNames.Add(function.Name);

            if (function.Visibility == Visibility.Public || function.Visibility == Visibility.Internal)
            {
                summary.PublicFunctions.Add(BuildFunctionLikeSummary(
                    name: function.Name,
                    className: null,
                    effectsNode: function.Effects,
                    span: function.Span,
                    parameterTypes: ParameterTypes(function.TypeParameters.Count, function.Parameters)));
            }
        }

        foreach (var cls in module.Classes)
        {
            foreach (var method in cls.Methods)
            {
                summary.InternalMethodNames.Add(method.Name);

                if (method.Visibility == Visibility.Public || method.Visibility == Visibility.Internal)
                {
                    summary.PublicMethods.Add(BuildFunctionLikeSummary(
                        name: method.Name,
                        className: cls.Name,
                        effectsNode: method.Effects,
                        span: method.Span,
                        parameterTypes: ParameterTypes(method.TypeParameters.Count, method.Parameters)));
                }
            }
        }

        // Per-caller listings — group raw calls by the caller's STRUCTURAL id
        // (v0.15 E5, design-doc §8.5 / P26: the name keys that used to live here
        // are gone; `NoNameKeyedEffectStoreRemains` pins it), then attach them
        // with the caller's declared effects + a diagnostic span for any
        // cross-module errors.
        // The summary reads only the module's declarations, contract inheritance and
        // plain binding, never the call graph's edges or its C# operator bindings, so it
        // scans those instead of building (and Roslyn-binding) the whole call graph
        // (#1738). The scan computes them exactly as CallGraphAnalysis.Build does.
        var callGraph = Analysis.CallGraphAnalysis.ScanDeclarations(module, crossModuleFunctions);
        var rawCalls = ExternalCallCollector.CollectPerFunctionWithBareNames(callGraph);
        var callsByCaller = new Dictionary<string, List<RawCall>>(StringComparer.Ordinal);
        foreach (var call in rawCalls)
        {
            if (!callsByCaller.TryGetValue(call.CallerId, out var list))
            {
                list = new List<RawCall>();
                callsByCaller[call.CallerId] = list;
            }
            list.Add(call);
        }

        foreach (var function in module.Functions)
        {
            AppendCallerSummary(
                summary, function.Effects, function.Span,
                callerId: function.Id, displayName: function.Name, callsByCaller);
        }

        foreach (var cls in module.Classes)
        {
            foreach (var method in cls.Methods)
            {
                AppendCallerSummary(
                    summary, method.Effects, method.Span,
                    callerId: $"{cls.Name}.{method.Id}",
                    displayName: $"{cls.Name}.{method.Name}",
                    callsByCaller);
            }
        }

        var existingCallers = summary.Callers.Select(caller => caller.CallerId).ToHashSet(StringComparer.Ordinal);
        foreach (var function in callGraph.Functions.Values)
        {
            if (!existingCallers.Contains(function.Id))
                AppendCallerSummary(summary, function.Effects, function.Span,
                    function.Id, function.Name, callsByCaller);
        }

        return summary;
    }

    /// <summary>
    /// Parse an <see cref="EffectsNode"/> into serializable <see cref="EffectEntry"/> entries.
    /// Returns an empty list if the node is null or has no effects.
    /// </summary>
    private static List<EffectEntry> ParseEffectsToEntries(EffectsNode? effectsNode)
    {
        var entries = new List<EffectEntry>();
        if (effectsNode == null)
            return entries;

        foreach (var kv in effectsNode.Effects)
        {
            var kind = EffectEnforcementPass.ParseEffectCategory(kv.Key);
            foreach (var value in kv.Value.Split(','))
            {
                var trimmed = value.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    entries.Add(new EffectEntry { Kind = kind.ToString(), Value = trimmed });
                }
            }
        }
        return entries;
    }

    /// <summary>
    /// Build a summary for a function or class method. Both AST node types carry the
    /// same effect-relevant shape (name, effects, span); this unifies the two paths.
    ///
    /// Note: <c>HasEffectDeclaration</c> is true when the §E block exists at all —
    /// even if empty. An explicit <c>§E{}</c> is a deliberate "no effects" contract
    /// (callers can verify against it as EffectSet.Empty); only the absence of §E
    /// is treated as missing a declaration.
    /// </summary>
    private static List<string>? ParameterTypes(int typeParameterCount, IReadOnlyList<ParameterNode> parameters)
    {
        if (typeParameterCount != 0 || parameters.Any(parameter => parameter.DefaultValue != null
                || (parameter.Modifier & (ParameterModifier.This | ParameterModifier.Params)) != 0
                || string.IsNullOrWhiteSpace(parameter.TypeName)))
            return null;
        return parameters.Select(parameter => Signature(parameter.Modifier, parameter.TypeName)).ToList();
    }

    /// <summary>One canonical parameter or argument type, prefixed by its by-reference modifier.</summary>
    internal static string Signature(ParameterModifier modifier, string typeName)
    {
        var prefix = (modifier & ParameterModifier.Ref) != 0 ? "ref "
            : (modifier & ParameterModifier.Out) != 0 ? "out "
            : (modifier & ParameterModifier.In) != 0 ? "in " : "";
        return prefix + TypeIdentity.Canonicalize(typeName);
    }

    private static EffectFunctionSummary BuildFunctionLikeSummary(
        string name,
        string? className,
        EffectsNode? effectsNode,
        TextSpan span,
        List<string>? parameterTypes)
    {
        return new EffectFunctionSummary
        {
            ParameterTypes = parameterTypes,
            Name = name,
            ClassName = className,
            HasEffectDeclaration = effectsNode != null,
            DeclaredEffects = ParseEffectsToEntries(effectsNode),
            DeclarationLine = span.Line,
            DeclarationColumn = span.Column
        };
    }

    private static void AppendCallerSummary(
        EffectSummary summary,
        EffectsNode? effectsNode,
        TextSpan functionSpan,
        string callerId,
        string displayName,
        Dictionary<string, List<RawCall>> callsByCaller)
    {
        if (!callsByCaller.TryGetValue(callerId, out var calls) || calls.Count == 0)
            return;

        var diagnosticSpan = effectsNode?.Span ?? functionSpan;
        var callerSummary = new EffectCallerSummary
        {
            CallerId = callerId,
            DisplayName = displayName,
            DiagnosticLine = diagnosticSpan.Line,
            DiagnosticColumn = diagnosticSpan.Column,
            DeclaredEffects = ParseEffectsToEntries(effectsNode)
        };

        foreach (var call in calls)
        {
            callerSummary.Calls.Add(new EffectCallSummary
            {
                Target = call.Target,
                IsConstructor = call.IsConstructor,
                ArgumentTypes = call.ArgumentTypes?.ToList()
            });
        }

        summary.Callers.Add(callerSummary);
    }

    /// <summary>
    /// Parse an EffectEntry list back into an EffectSet. Kind is stored as enum name.
    /// Null or empty input yields <see cref="EffectSet.Empty"/>. Entries with an
    /// unknown Kind string are silently skipped — safe because the options-hash
    /// includes the EffectKind enum shape, so any change to the enum invalidates
    /// the cache before this code runs against stale values.
    /// </summary>
    internal static EffectSet ToEffectSet(IReadOnlyList<EffectEntry>? entries)
    {
        if (entries == null || entries.Count == 0)
            return EffectSet.Empty;

        var effects = new List<(EffectKind Kind, string Value)>();
        foreach (var entry in entries)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Kind))
                continue;
            if (Enum.TryParse<EffectKind>(entry.Kind, out var kind))
            {
                effects.Add((kind, entry.Value ?? ""));
            }
        }
        return EffectSet.FromInternal(effects);
    }
}
