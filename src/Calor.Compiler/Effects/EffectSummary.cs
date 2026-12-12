using System.Text.Json;
using System.Text.Json.Nodes;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Effects;

/// <summary>
/// Serializable per-module summary of everything the cross-module effect pass needs:
///   - Module identity (name, file path tracked externally via cache key)
///   - Declared effects of public/internal functions + class methods (cross-module registry inputs)
///   - All internal function/method names (to resolve "is this call internal?" without the AST)
///   - Per-caller list of call targets with diagnostic spans (cross-module caller inputs)
///
/// Summaries are persisted in the build cache so that warm builds (where some files are
/// incrementally skipped) can still run a complete cross-module check using cached summaries
/// for skipped files alongside fresh summaries for newly-compiled files.
///
/// This type is a plain POCO (no domain types like EffectSet) for JSON compatibility.
/// </summary>
public sealed class EffectSummary
{
    public string ModuleName { get; set; } = "";

    /// <summary>
    /// Public/internal top-level functions eligible for the cross-module registry.
    /// </summary>
    public List<EffectFunctionSummary> PublicFunctions { get; set; } = new();

    /// <summary>
    /// Public/internal class methods eligible for the cross-module registry.
    /// <see cref="EffectFunctionSummary.ClassName"/> is populated for these.
    /// </summary>
    public List<EffectFunctionSummary> PublicMethods { get; set; } = new();

    /// <summary>
    /// All function names in the module (regardless of visibility). Used by the cross-module
    /// pass to decide whether a call target refers to an internal-to-this-module function
    /// (and should therefore be ignored, since the per-module pass handles it).
    /// </summary>
    public List<string> InternalFunctionNames { get; set; } = new();

    /// <summary>
    /// All bare method names for class methods in this module (regardless of visibility).
    /// Same purpose as <see cref="InternalFunctionNames"/>.
    /// </summary>
    public List<string> InternalMethodNames { get; set; } = new();

    /// <summary>
    /// Per-caller call-target listings, one per declaration, identified by the
    /// declaration's structural id (<see cref="EffectCallerSummary.CallerId"/>) —
    /// v0.15 E5, design-doc §8.5 / P26: the name is carried for messages and is
    /// not a key. Each caller tracks its own declared effects plus the call targets
    /// it issues; the cross-module pass uses this to verify that each caller
    /// declares the effects of its cross-module callees.
    /// </summary>
    public List<EffectCallerSummary> Callers { get; set; } = new();
}

/// <summary>
/// Declared effects of one public/internal function or method, plus the span to use
/// when reporting Calor0417 (no-declaration warning) or building call-graph indices.
/// </summary>
public sealed class EffectFunctionSummary
{
    public string Name { get; set; } = "";
    public string? ClassName { get; set; }

    /// <summary>True if the function declared §E at all; false if no declaration was present.</summary>
    public bool HasEffectDeclaration { get; set; }

    public List<EffectEntry> DeclaredEffects { get; set; } = new();

    public int DeclarationLine { get; set; }
    public int DeclarationColumn { get; set; }

    /// <summary>
    /// Canonical parameter types (modifier-prefixed), used to pick one overload for a call
    /// whose argument types match exactly (#2060). Null for a generic declaration or one with
    /// a receiver, <c>params</c> or optional parameter: such an overload is never selected
    /// by signature, and the call is charged every overload's row.
    /// </summary>
    public List<string>? ParameterTypes { get; set; }
}

/// <summary>
/// Call-site enumeration for one caller — its declared-effect span, its declared effects,
/// and every call target it issues.
/// </summary>
public sealed class EffectCallerSummary
{
    /// <summary>
    /// The declaration's STRUCTURAL id — <c>FunctionNode.Id</c> for a top-level
    /// function (<c>f001</c>), <c>ClassName.MethodId</c> for a member
    /// (<c>Cls.m001</c>): the key <c>CallGraphAnalysis</c> and
    /// <c>EffectEnforcementPass.DeclarationFacts</c> use, and the <c>ast:</c>
    /// component the binder's <c>SymbolId</c> embeds. v0.15 E5 (P26) replaced
    /// the name key that lived here; two members sharing a name in different
    /// classes are two entries, not one.
    /// </summary>
    public string CallerId { get; set; } = "";

    /// <summary>
    /// Top-level function name, or "ClassName.MethodName" for class methods —
    /// what the cross-module diagnostics print. Display only, never a key.
    /// </summary>
    public string DisplayName { get; set; } = "";

    /// <summary>
    /// Span where diagnostics should be reported — pointing at the §E declaration
    /// (or the function span if no §E was declared).
    /// </summary>
    public int DiagnosticLine { get; set; }
    public int DiagnosticColumn { get; set; }

    public List<EffectEntry> DeclaredEffects { get; set; } = new();

    public List<EffectCallSummary> Calls { get; set; } = new();
}

/// <summary>
/// One call site collected from a caller's body.
/// </summary>
public sealed class EffectCallSummary
{
    public string Target { get; set; } = "";
    public bool IsConstructor { get; set; }

    /// <summary>
    /// Canonical bound argument types, or null when any argument's type is unknown or the
    /// call uses named arguments or ref/out/in modifiers (#2060).
    /// </summary>
    public List<string>? ArgumentTypes { get; set; }
}

/// <summary>
/// One effect entry: kind (e.g., "IO") and internal value (e.g., "database_write").
/// Kind is serialized as the enum name (stable across releases) rather than as a number.
/// </summary>
public sealed class EffectEntry
{
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>
/// #1802: an opt-in record of how much of one module is outside effect checking because of
/// <c>unknown</c>. Pass an instance in <see cref="CompilationOptions.UnknownEffects"/>; after the
/// compile, <see cref="Record"/> is null when the effect pass did not run (enforcement off, or an
/// earlier phase stopped the compile). Recording reads what the pass does and changes nothing.
///
/// <para>A <em>site</em> is a call, constructor, member access or operator for which the pass
/// looked up an effect contract (it asked <see cref="EffectResolver"/>) or charged
/// <c>unknown</c>. A charge is counted where the pass makes it (the unknown-call path, an
/// unresolvable free name, or an invoked value whose row is unknown), not from diagnostics, so
/// sites inside a callable that declares <c>! unknown</c> are counted although Calor0411 is not
/// reported there. Sites are keyed by span: the fixpoint re-walks a body without counting it twice.</para>
/// </summary>
public sealed class UnknownEffectRecorder
{
    public const int SchemaVersion = 1;

    [ThreadStatic] private static UnknownEffectRecorder? t_active;

    private readonly List<OpenSite> _open = new();
    private readonly Dictionary<(int Start, int Length), UnknownEffectSite> _sites = new();

    /// <summary>The record of the last compile, or null when the effect pass did not run.</summary>
    public UnknownEffectRecord? Record { get; private set; }

    internal IDisposable Activate()
    {
        _open.Clear();
        _sites.Clear();
        Resolutions.Clear();
        Record = null;
        var prior = t_active;
        t_active = this;
        return new Activation(prior);
    }

    internal void Complete(EffectEnforcementPass pass, string? sourcePath)
    {
        var callables = pass.DeclarationFacts.Values
            .Select(fact => new UnknownEffectCallable(
                fact.FunctionId, fact.Name, fact.Kind, fact.Span,
                DeclaresUnknown: fact.HasDeclaration
                    && fact.DeclaredRow.Kind == Binding.BoundTypes.EffectRowKind.Unknown,
                EffectsAssumed: fact.InferredRow.Kind == Binding.BoundTypes.EffectRowKind.Assumed,
                BodyChargedUnknown: fact.InferredRow.Kind == Binding.BoundTypes.EffectRowKind.Unknown))
            .Concat(pass.StaticInitializerFacts.Select(init => new UnknownEffectCallable(
                $"{init.Owner}..cctor", $"{init.Owner}..cctor", "static-initializer", init.Span,
                init.DeclaresUnknown, init.Assumed, init.ChargedUnknown)))
            .OrderBy(callable => callable.Span.Start).ThenBy(callable => callable.Id, StringComparer.Ordinal)
            .ToList();
        var sites = _sites.Values.OrderBy(site => site.Span.Start).ThenBy(site => site.Span.Length).ToList();
        Record = new UnknownEffectRecord(sourcePath, callables, sites);
    }

    internal static SiteScope Open(string functionId, string kind, TextSpan span)
    {
        var recorder = t_active;
        if (recorder == null)
            return default;
        recorder._open.Add(new OpenSite(functionId, kind, span));
        return new SiteScope(recorder, recorder._open.Count);
    }

    /// <summary>
    /// Every contract the resolver answered at a call site while this recorder was active,
    /// with the site's span. Not part of the JSON record; read by the breaking-window rule
    /// that lists the sites a contract change affects (#1731).
    /// </summary>
    internal List<(TextSpan Span, EffectResolverKey Key, EffectResolution Resolution)> Resolutions { get; } = new();

    internal static void Resolved(EffectResolverKey key, EffectResolution resolution)
    {
        if (t_active is { _open.Count: > 0 } recorder)
            recorder.Resolutions.Add((recorder._open[^1].Span, key, resolution));
    }

    internal static void Lookup(EffectResolverKey key)
    {
        if (t_active is { _open.Count: > 0 } recorder)
            recorder._open[^1].LastKey = key;
    }

    internal static void Charge(string functionId, string target, TextSpan span)
    {
        var recorder = t_active;
        if (recorder == null)
            return;
        if (recorder._open.Count == 0)
        {
            recorder.Merge(functionId, "other", span, lookedUp: false, [target]);
            return;
        }
        var site = recorder._open[^1];
        site.Callees.Add(site.LastKey is { } key ? CalleeName(key) : target);
    }

    private static string CalleeName(EffectResolverKey key) => key.Kind switch
    {
        EffectMemberKind.Constructor => $"{key.DeclaringType}..ctor",
        EffectMemberKind.Getter => $"{key.DeclaringType}.get_{key.MemberName}",
        EffectMemberKind.Setter => $"{key.DeclaringType}.set_{key.MemberName}",
        _ => $"{key.DeclaringType}.{key.MemberName}",
    };

    private void Close(int depth)
    {
        while (_open.Count >= depth)
        {
            var site = _open[^1];
            _open.RemoveAt(_open.Count - 1);
            if (site.LastKey != null || site.Callees.Count > 0)
                Merge(site.FunctionId, site.Kind, site.Span, site.LastKey != null, site.Callees);
        }
    }

    private void Merge(string functionId, string kind, TextSpan span, bool lookedUp, IEnumerable<string> callees)
    {
        var key = (span.Start, span.Length);
        if (!_sites.TryGetValue(key, out var site))
        {
            site = new UnknownEffectSite(functionId, kind, span);
            _sites[key] = site;
        }
        site.LookedUp |= lookedUp;
        site.Callees.UnionWith(callees);
    }

    private sealed class OpenSite(string functionId, string kind, TextSpan span)
    {
        public string FunctionId { get; } = functionId;
        public string Kind { get; } = kind;
        public TextSpan Span { get; } = span;
        public EffectResolverKey? LastKey { get; set; }
        public List<string> Callees { get; } = new();
    }

    internal readonly struct SiteScope : IDisposable
    {
        private readonly UnknownEffectRecorder? _recorder;
        private readonly int _depth;

        internal SiteScope(UnknownEffectRecorder recorder, int depth)
        {
            _recorder = recorder;
            _depth = depth;
        }

        public void Dispose() => _recorder?.Close(_depth);
    }

    private sealed class Activation(UnknownEffectRecorder? prior) : IDisposable
    {
        public void Dispose() => t_active = prior;
    }
}

/// <summary>#1802: one callable the effect pass checked.</summary>
public sealed record UnknownEffectCallable(
    string Id, string Name, string Kind, TextSpan Span,
    bool DeclaresUnknown, bool EffectsAssumed, bool BodyChargedUnknown);

/// <summary>#1802: one site that looked up an effect contract or was charged <c>unknown</c>.</summary>
public sealed class UnknownEffectSite(string functionId, string kind, TextSpan span)
{
    public string FunctionId { get; } = functionId;
    public string Kind { get; } = kind;
    public TextSpan Span { get; } = span;
    public bool LookedUp { get; internal set; }
    /// <summary>The callees charged <c>unknown</c> here: declaring type and member, or source text.</summary>
    public SortedSet<string> Callees { get; } = new(StringComparer.Ordinal);
    public bool ChargedUnknown => Callees.Count > 0;
}

/// <summary>#1802: the per-file record <see cref="UnknownEffectRecorder"/> produces.</summary>
public sealed record UnknownEffectRecord(
    string? SourcePath,
    IReadOnlyList<UnknownEffectCallable> Callables,
    IReadOnlyList<UnknownEffectSite> Sites)
{
    public int DeclaresUnknownCount => Callables.Count(callable => callable.DeclaresUnknown);
    public int EffectsAssumedCount => Callables.Count(callable => callable.EffectsAssumed);
    public int ChargedUnknownSiteCount => Sites.Count(site => site.ChargedUnknown);

    public JsonObject ToJson(string? source = null)
    {
        static JsonObject Span(TextSpan span) => new()
        {
            ["line"] = span.Line, ["column"] = span.Column, ["start"] = span.Start, ["length"] = span.Length,
        };
        var callees = new JsonArray();
        foreach (var (callee, count) in Sites.SelectMany(site => site.Callees)
                     .GroupBy(callee => callee, StringComparer.Ordinal)
                     .Select(group => (group.Key, group.Count()))
                     .OrderByDescending(pair => pair.Item2).ThenBy(pair => pair.Key, StringComparer.Ordinal))
            callees.Add(new JsonObject { ["callee"] = callee, ["sites"] = count });
        return new JsonObject
        {
            ["schema_version"] = UnknownEffectRecorder.SchemaVersion,
            ["source"] = source ?? SourcePath,
            ["measured"] = true,
            ["callables"] = new JsonObject
            {
                ["total"] = Callables.Count,
                ["declares_unknown"] = DeclaresUnknownCount,
                ["effects_assumed"] = EffectsAssumedCount,
                ["body_charged_unknown"] = Callables.Count(callable => callable.BodyChargedUnknown),
            },
            ["sites"] = new JsonObject
            {
                ["total"] = Sites.Count,
                ["charged_unknown"] = ChargedUnknownSiteCount,
            },
            ["unknown_callees"] = callees,
            ["callable_list"] = new JsonArray(Callables.Select(callable => (JsonNode)new JsonObject
            {
                ["id"] = callable.Id, ["name"] = callable.Name, ["kind"] = callable.Kind,
                ["span"] = Span(callable.Span),
                ["declares_unknown"] = callable.DeclaresUnknown,
                ["effects_assumed"] = callable.EffectsAssumed,
                ["body_charged_unknown"] = callable.BodyChargedUnknown,
            }).ToArray()),
            ["site_list"] = new JsonArray(Sites.Select(site => (JsonNode)new JsonObject
            {
                ["callable"] = site.FunctionId, ["kind"] = site.Kind, ["span"] = Span(site.Span),
                ["looked_up"] = site.LookedUp, ["charged_unknown"] = site.ChargedUnknown,
                ["callees"] = new JsonArray(site.Callees.Select(callee => (JsonNode)callee!).ToArray()),
            }).ToArray()),
        };
    }

    /// <summary>The record for a file the effect pass did not reach.</summary>
    public static JsonObject NotMeasured(string source, string reason) => new()
    {
        ["schema_version"] = UnknownEffectRecorder.SchemaVersion,
        ["source"] = source,
        ["measured"] = false,
        ["reason"] = reason,
    };

    public static string Serialize(JsonObject record) =>
        record.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
}
