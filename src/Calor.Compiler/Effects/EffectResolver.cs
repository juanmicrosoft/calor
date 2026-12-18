using Calor.Compiler.Effects.Manifests;

namespace Calor.Compiler.Effects;

/// <summary>
/// Resolves effects for .NET method calls using a layered approach.
/// Resolution order:
/// 1. Specific method signature in type mapping (from manifests)
/// 2. Method entry on the resolved declaring type
/// 3. Wildcard "*" in type mapping
/// 4. DefaultEffects on type
/// 5. NamespaceDefaults matching namespace pattern
/// 6. Unknown
/// </summary>
public sealed class EffectResolver
{
    private readonly ManifestLoader _manifestLoader;
    private readonly IL.ILEffectAnalyzer? _ilAnalyzer;
    private readonly Dictionary<string, ResolvedTypeInfo> _typeCache = new(StringComparer.Ordinal);

    // v0.15 E1 slice 2c — keyed by EffectResolverKey, whose equality includes
    // the member Kind. That is the STRUCTURAL replacement for the "m:"/"g:"/
    // "s:"/"c:" string prefixes this cache used to carry: without them
    // Resolve(T, "set_X") and the setter of X built the IDENTICAL key and
    // whichever ran first poisoned the other's result (observed: the IL
    // propagator probed the method form first and cached Unknown, making
    // manifest-covered setters look like assumptions). Kind now makes that
    // collision unrepresentable rather than merely avoided.
    private readonly Dictionary<EffectResolverKey, EffectResolution> _resolutionCache = new();
    private readonly HashSet<string> _extensionProviders = new(StringComparer.Ordinal);
    private long _keysFromBoundReceiver;
    private long _keysFromStringFallback;
    private bool _initialized;

    public EffectResolver(ManifestLoader? manifestLoader = null, IL.ILEffectAnalyzer? ilAnalyzer = null)
    {
        _manifestLoader = manifestLoader ?? new ManifestLoader();
        _ilAnalyzer = ilAnalyzer;
    }

    /// <summary>
    /// Initialize the resolver by loading all manifests.
    /// </summary>
    public void Initialize(string? projectDirectory = null, string? solutionDirectory = null)
    {
        if (_initialized) return;

        _manifestLoader.LoadAll(projectDirectory, solutionDirectory);
        BuildTypeCache();
        _initialized = true;
    }

    /// <summary>
    /// v0.15 E1 slice 2c — THE resolution entry point. One method, one
    /// argument, and that argument is a symbol identity
    /// (<see cref="EffectResolverKey"/>) rather than a bag of strings.
    ///
    /// <para>Roadmap §4.2 E1 exit pin (c) is the deletion this replaces: no
    /// <c>Resolve(string, string, …)</c> overload remains, and
    /// <c>ArchitectureTests.EffectResolver_ExposesNoStringTypeNameResolveOverload</c>
    /// asserts it by reflection so the overload cannot come back by accident.
    /// Callers that genuinely hold only text build their key through the single
    /// <see cref="EffectResolverKey.FromStrings"/> factory, which stamps
    /// <see cref="EffectResolverKey.FromStringFallback"/>; the split between
    /// that and <see cref="EffectResolverKey.FromBoundReceiver"/> is counted in
    /// <see cref="KeyOrigins"/> and frozen per subject by the key ledger.</para>
    ///
    /// <para>The six-step order of the class remarks is preserved exactly, and
    /// so is <c>"*"</c> wildcard semantics.</para>
    /// </summary>
    public EffectResolution Resolve(EffectResolverKey key)
    {
        var resolution = ResolveCore(key);
        UnknownEffectRecorder.Resolved(key, resolution);
        return resolution;
    }

    private EffectResolution ResolveCore(EffectResolverKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        EnsureInitialized();
        UnknownEffectRecorder.Lookup(key);

        // Counted per CALL SITE, before the cache, because the ledger measures
        // how the compiler ASKS — not how often the answer had to be computed.
        if (key.FromStringFallback)
            _keysFromStringFallback++;
        else
            _keysFromBoundReceiver++;

        // Extension resolution is deliberately UNCACHED, as it was before this
        // slice. Its answer depends on ReceiverInterfaces, which is outside key
        // equality: caching it would let one receiver's interface set decide
        // another receiver's extension lookup.
        if (key.Kind == EffectMemberKind.Extension)
            return ResolveExtensionInternal(key);

        if (_resolutionCache.TryGetValue(key, out var cached))
            return cached;

        var resolution = key.Kind switch
        {
            EffectMemberKind.Getter or EffectMemberKind.Setter => ResolveAccessorInternal(key),
            EffectMemberKind.Constructor => ResolveConstructorInternal(key),
            EffectMemberKind.Field => ResolveFieldInternal(key),
            _ => ResolveMethodInternal(key),
        };
        _resolutionCache[key] = resolution;
        return resolution;
    }

    /// <summary>
    /// How many keys this resolver has been asked with, split by provenance.
    /// Read by <c>EffectResolverKeyLedgerTests</c>, which freezes the split per
    /// corpus subject so a silent regression from bound keys back to string
    /// keys is a red test rather than an unnoticed drift.
    /// </summary>
    public EffectResolverKeyOrigins KeyOrigins =>
        new(_keysFromBoundReceiver, _keysFromStringFallback);

    private EffectResolution ResolveExtensionInternal(EffectResolverKey key)
    {
        // The receiver type is the first signature parameter, exactly as before.
        var allParameterTypes = new[] { key.DeclaringType }
            .Concat(key.ParameterTypes ?? Array.Empty<string>())
            .Select(NormalizeParameterType)
            .ToArray();

        foreach (var provider in _extensionProviders.OrderBy(p => p, StringComparer.Ordinal))
        {
            if (!_typeCache.TryGetValue(provider, out var typeInfo))
                continue;

            if (allParameterTypes.All(IsKnownParameterType))
            {
                var signatureProbe = EffectResolverKey.ForManifestEntry(
                    EffectMemberKind.Method, provider, key.MemberName, allParameterTypes);
                if (typeInfo.Members.TryGetValue(signatureProbe, out var signatureEffects))
                    return CreateResolution(signatureEffects, typeInfo.Source);
            }

            var nameProbe = EffectResolverKey.ForManifestEntry(
                EffectMemberKind.Method, provider, key.MemberName, null);
            if (IsCompatibleExtensionReceiver(provider, key)
                && typeInfo.Members.TryGetValue(nameProbe, out var methodEffects))
                return CreateResolution(methodEffects, typeInfo.Source);
        }

        return new EffectResolution(EffectResolutionStatus.Unknown, EffectSet.Unknown, "unknown");
    }

    /// <summary>
    /// Whether an extension provider's name-only entry applies to this receiver.
    ///
    /// <para>v0.15 E1 slice 2c — asked of the BINDER first. When the bound
    /// receiver carries interfaces
    /// (<see cref="EffectResolverKey.ReceiverInterfaces"/>) the question is
    /// answered structurally: does the receiver implement <c>IEnumerable</c>?
    /// That is the real predicate; the list below was only ever a proxy for
    /// it.</para>
    ///
    /// <para>The name-shape list SURVIVES as the documented fallback, and will
    /// keep surviving until bound types carry interface sets (E2). It is
    /// reached whenever the binder has nothing to say — a receiver typed only
    /// by an AST string, a member chain, a module whose binding threw — which
    /// is still the majority of call sites today. Deleting it now would delete
    /// resolution, which is the mistake slice 2b measured and reverted.</para>
    /// </summary>
    private static bool IsCompatibleExtensionReceiver(string provider, EffectResolverKey key)
    {
        if (!provider.Equals("System.Linq.Enumerable", StringComparison.Ordinal))
            return false;

        if (key.ReceiverInterfaces.Count > 0)
        {
            return key.ReceiverInterfaces.Any(name =>
                name.Equals("System.Collections.Generic.IEnumerable`1", StringComparison.Ordinal)
                || name.Equals("System.Collections.IEnumerable", StringComparison.Ordinal));
        }

        var normalized = key.DeclaringType;
        return normalized.EndsWith("[]", StringComparison.Ordinal)
            || normalized.StartsWith("System.Collections.", StringComparison.Ordinal)
            || normalized.StartsWith("IEnumerable<", StringComparison.Ordinal)
            || normalized.StartsWith("ICollection<", StringComparison.Ordinal)
            || normalized.StartsWith("IList<", StringComparison.Ordinal)
            || normalized.StartsWith("List<", StringComparison.Ordinal)
            || normalized.StartsWith("HashSet<", StringComparison.Ordinal)
            || normalized.StartsWith("Dictionary<", StringComparison.Ordinal)
            // v0.17 R4(a) / #1128 — the shapes a LINQ CHAIN produces, which the
            // list omitted even though `System.Linq.Enumerable` was already
            // covered with every operator. `numbers.Where(…)` resolved and then
            // `evens.OrderBy(…)` did not, because the result's type never
            // appeared here: `Seq<T>` is what the converter emits for
            // `IEnumerable<T>`, and `OrderBy` returns `IOrderedEnumerable<T>`.
            // The manifest was never the gap — the receiver shapes were.
            || normalized.StartsWith("Seq<", StringComparison.Ordinal)
            || normalized.StartsWith("IOrderedEnumerable<", StringComparison.Ordinal)
            || normalized.StartsWith("IGrouping<", StringComparison.Ordinal)
            || normalized.StartsWith("IQueryable<", StringComparison.Ordinal)
            || normalized.StartsWith("IReadOnlyCollection<", StringComparison.Ordinal)
            || normalized.StartsWith("IReadOnlyList<", StringComparison.Ordinal);
    }

    /// <summary>
    /// Gets any errors encountered during manifest loading.
    /// </summary>
    public IReadOnlyList<string> LoadErrors => _manifestLoader.LoadErrors;

    private EffectResolution ResolveMethodInternal(EffectResolverKey key)
    {
        // 1. Check type cache from manifests
        if (_typeCache.TryGetValue(key.DeclaringType, out var typeInfo))
        {
            // 2a. Try specific method with parameters. `key` IS the signature
            //     probe: its parameter list is non-null and normalized, and key
            //     equality ignores provenance, so a bound key and a string key
            //     for one member hit the same manifest entry.
            if (key.HasKnownParameterTypes
                && typeInfo.Members.TryGetValue(key, out var specificEffects))
            {
                return CreateResolution(specificEffects, typeInfo.Source);
            }

            // 2b. Try method name without parameters
            if (typeInfo.Members.TryGetValue(key.WithoutParameterList(), out var methodEffects))
            {
                return CreateResolution(methodEffects, typeInfo.Source);
            }

            // 2c. Try wildcard
            if (typeInfo.Members.TryGetValue(WildcardProbe(key), out var wildcardEffects))
            {
                return CreateResolution(wildcardEffects, typeInfo.Source);
            }

            // 2d. Try default effects on type
            if (typeInfo.DefaultEffects != null)
            {
                return CreateResolution(typeInfo.DefaultEffects, typeInfo.Source);
            }
        }

        // 3. Check namespace defaults
        var nsResolution = ResolveFromNamespaceDefaults(key.DeclaringType);
        if (nsResolution != null)
            return nsResolution;

        // 4. IL analysis fallback (after all manifest layers, before Unknown)
        var ilResolution = TryILAnalysis(key);
        if (ilResolution != null)
            return ilResolution;

        // 5. Unknown
        return new EffectResolution(EffectResolutionStatus.Unknown, EffectSet.Unknown, "unknown");
    }

    /// <summary>
    /// Getters and setters share one shape: a name-keyed manifest entry, then
    /// the type default, then namespace defaults, then IL analysis under the
    /// CLR accessor spelling (<c>get_X</c> / <c>set_X</c>).
    /// </summary>
    private EffectResolution ResolveAccessorInternal(EffectResolverKey key)
    {
        // Array Length is declared on System.Array, not on the element/rank-specific receiver.
        if (key.Kind == EffectMemberKind.Getter && key.MemberName == "Length"
            && (key.DeclaringType.StartsWith("ARRAY[element=", StringComparison.Ordinal) && key.DeclaringType.EndsWith(']')
                || key.DeclaringType.StartsWith('[') && key.DeclaringType.EndsWith(']')
                || key.DeclaringType.LastIndexOf('[') is var rank && rank > 0 && key.DeclaringType.EndsWith(']')
                    && key.DeclaringType[(rank + 1)..^1].All(character => character == ',')))
            key = EffectResolverKey.ForManifestEntry(EffectMemberKind.Getter, "System.Array", "Length", null);

        // Accessor entries are name-only in every manifest, so the probe drops
        // the parameter list even when the caller supplied an empty one.
        var probe = key.WithoutParameterList();

        if (_typeCache.TryGetValue(key.DeclaringType, out var typeInfo))
        {
            if (typeInfo.Members.TryGetValue(probe, out var accessorEffects))
            {
                return CreateResolution(accessorEffects, typeInfo.Source);
            }

            // Fall back to default effects
            if (typeInfo.DefaultEffects != null)
            {
                return CreateResolution(typeInfo.DefaultEffects, typeInfo.Source);
            }
        }

        // Check namespace defaults
        var nsResolution = ResolveFromNamespaceDefaults(key.DeclaringType);
        if (nsResolution != null)
            return nsResolution;

        // IL analysis fallback
        var accessorPrefix = key.Kind == EffectMemberKind.Getter ? "get_" : "set_";
        var ilResolution = TryILAnalysis(
            key.WithMemberName($"{accessorPrefix}{key.MemberName}").WithoutParameterList());
        if (ilResolution != null)
            return ilResolution;

        return new EffectResolution(EffectResolutionStatus.Unknown, EffectSet.Unknown, "unknown");
    }

    /// <summary>
    /// A metadata field read has exactly one source of authority: a
    /// <c>fields</c> entry naming that field on that declaring type. Unlike
    /// accessors it never falls back to <c>defaultEffects</c>, namespace
    /// defaults, a getter of the same name or IL analysis. A field read runs no
    /// accessor body, so a type's method or getter defaults say nothing about
    /// it, and a static read may run the declaring type's initializer, which
    /// only an explicit entry can vouch for. The caller asks only after the
    /// binder selected the actual <c>IFieldSymbol</c>; there is no name-only
    /// route into this table.
    /// </summary>
    private EffectResolution ResolveFieldInternal(EffectResolverKey key)
    {
        if (_typeCache.TryGetValue(key.DeclaringType, out var typeInfo)
            && typeInfo.Members.TryGetValue(key.WithoutParameterList(), out var fieldEffects))
            return CreateResolution(fieldEffects, typeInfo.Source);
        return new EffectResolution(EffectResolutionStatus.Unknown, EffectSet.Unknown, "unknown");
    }

    private EffectResolution ResolveConstructorInternal(EffectResolverKey key)
    {
        // Check type cache from manifests
        if (_typeCache.TryGetValue(key.DeclaringType, out var typeInfo))
        {
            if (typeInfo.Members.TryGetValue(key, out var ctorEffects))
            {
                return CreateResolution(ctorEffects, typeInfo.Source);
            }

            // Fall back to default effects
            if (typeInfo.DefaultEffects != null)
            {
                return CreateResolution(typeInfo.DefaultEffects, typeInfo.Source);
            }
        }

        // Check namespace defaults
        var nsResolution = ResolveFromNamespaceDefaults(key.DeclaringType);
        if (nsResolution != null)
            return nsResolution;

        // IL analysis fallback
        var ilResolution = TryILAnalysis(key);
        if (ilResolution != null)
            return ilResolution;

        return new EffectResolution(EffectResolutionStatus.Unknown, EffectSet.Unknown, "unknown");
    }

    /// <summary>
    /// The manifest wildcard probe: the same declaring type, member name
    /// <c>"*"</c>, no parameter list. Wildcard semantics are unchanged — a
    /// <c>"*"</c> methods entry answers for any method on the type, after the
    /// signature and name probes and before the type default.
    /// </summary>
    private static EffectResolverKey WildcardProbe(EffectResolverKey key) =>
        EffectResolverKey.ForManifestEntry(
            EffectMemberKind.Method, key.DeclaringType, "*", null);

    private EffectResolution? TryILAnalysis(EffectResolverKey key)
    {
        return _ilAnalyzer?.TryResolve(key);
    }

    internal EffectResolution? ResolveFromNamespaceDefaults(string type)
    {
        // Extract namespace from type
        var lastDot = type.LastIndexOf('.');
        if (lastDot <= 0)
            return null;

        var ns = type[..lastDot];

        // Check all manifests for namespace defaults (higher priority manifests win)
        var orderedManifests = _manifestLoader.LoadedManifests
            .OrderByDescending(m => m.Source.Priority);

        foreach (var (manifest, source) in orderedManifests)
        {
            // Try exact namespace match
            if (manifest.NamespaceDefaults.TryGetValue(ns, out var effects))
            {
                return CreateResolution(effects, source.FilePath);
            }

            // Try wildcard patterns
            foreach (var (pattern, patternEffects) in manifest.NamespaceDefaults)
            {
                if (pattern.EndsWith(".*") && ns.StartsWith(pattern[..^2]))
                {
                    return CreateResolution(patternEffects, source.FilePath);
                }
            }
        }

        return null;
    }

    private void BuildTypeCache()
    {
        // Process manifests in priority order (lower to higher, so higher priority wins)
        var orderedManifests = _manifestLoader.LoadedManifests
            .OrderBy(m => m.Source.Priority);

        foreach (var (manifest, source) in orderedManifests)
        {
            foreach (var mapping in manifest.Mappings)
            {
                var typeInfo = new ResolvedTypeInfo(source.FilePath);

                // v0.15 E1 slice 2c, review round 1 (MINOR 7) — the manifest's
                // type name is normalized ON INSERT, with the same rule the key
                // applies on lookup. Before this, the cache was keyed on the raw
                // manifest string while every lookup arrived normalized, so a
                // mapping written `"type": "global::Foo"` became unreachable.
                var mappingType = EffectResolverKey.NormalizeDeclaringType(mapping.Type);
                if (mapping.ExtensionProvider)
                    _extensionProviders.Add(mappingType);

                // Copy default effects
                if (mapping.DefaultEffects != null)
                {
                    typeInfo.DefaultEffects = mapping.DefaultEffects;
                }

                // v0.15 E1 slice 2c — every manifest entry is parsed into an
                // EffectResolverKey exactly ONCE, here, at load. Lookup is then
                // a dictionary hit on a key, never a signature string rebuilt
                // and re-parsed per call site.
                if (mapping.Methods != null)
                {
                    foreach (var (method, effects) in mapping.Methods)
                    {
                        typeInfo.Members[ParseMethodManifestKey(mappingType, method)] = effects;
                    }
                }

                if (mapping.Getters != null)
                {
                    foreach (var (prop, effects) in mapping.Getters)
                    {
                        typeInfo.Members[EffectResolverKey.ForManifestEntry(
                            EffectMemberKind.Getter, mappingType, prop, null)] = effects;
                    }
                }

                if (mapping.Setters != null)
                {
                    foreach (var (prop, effects) in mapping.Setters)
                    {
                        typeInfo.Members[EffectResolverKey.ForManifestEntry(
                            EffectMemberKind.Setter, mappingType, prop, null)] = effects;
                    }
                }

                if (mapping.Fields != null)
                {
                    foreach (var (field, effects) in mapping.Fields)
                    {
                        typeInfo.Members[EffectResolverKey.ForManifestEntry(
                            EffectMemberKind.Field, mappingType, field, null)] = effects;
                    }
                }

                if (mapping.Constructors != null)
                {
                    foreach (var (sig, effects) in mapping.Constructors)
                    {
                        typeInfo.Members[ParseConstructorManifestKey(mappingType, sig)] = effects;
                    }
                }

                // This will overwrite if already exists (higher priority wins)
                _typeCache[mappingType] = typeInfo;
            }
        }
    }

    /// <summary>
    /// A manifest <c>methods</c> entry, parsed into a key. A bare name
    /// (<c>"ReadAllText"</c>) and the wildcard (<c>"*"</c>) yield a key with NO
    /// parameter list; a signature (<c>"ReadAllText(String)"</c>) yields one
    /// with a normalized list. That is the same two-form distinction the
    /// pre-slice string dictionary drew, and steps 2a/2b depend on it.
    /// </summary>
    private static EffectResolverKey ParseMethodManifestKey(string type, string method)
    {
        var open = method.IndexOf('(');
        if (open <= 0 || !method.EndsWith(')'))
            return EffectResolverKey.ForManifestEntry(EffectMemberKind.Method, type, method, null);

        return EffectResolverKey.ForManifestEntry(
            EffectMemberKind.Method,
            type,
            method[..open],
            ParseParameterSignature(method[open..]));
    }

    /// <summary>
    /// A manifest <c>constructors</c> entry, parsed into a key. A signature
    /// that is not parenthesized keeps its text as the member name and carries
    /// NO parameter list, so — exactly as before this slice — it matches no
    /// constructor lookup (every lookup names a parameter list). Preserved
    /// rather than "fixed": turning such an entry live would change effects on
    /// the corpus, which is E2's decision to make, not this slice's.
    /// </summary>
    private static EffectResolverKey ParseConstructorManifestKey(string type, string signature)
    {
        if (!signature.StartsWith('(') || !signature.EndsWith(')'))
            return EffectResolverKey.ForManifestEntry(
                EffectMemberKind.Constructor, type, signature, null);

        return EffectResolverKey.ForManifestEntry(
            EffectMemberKind.Constructor,
            type,
            ".ctor",
            ParseParameterSignature(signature));
    }

    /// <summary>
    /// The manifest code that charges <see cref="EffectSet.Unknown"/>: the member can run code
    /// the manifest cannot name (a user's virtual <c>ToString</c>, an <c>IConvertible</c>
    /// implementation, an <c>IFormatProvider</c>). The answer is still definitive, so the
    /// resolution is <see cref="EffectResolutionStatus.Resolved"/>: no later fallback (a
    /// wildcard, a namespace default, IL analysis) may replace it with something weaker.
    /// </summary>
    public const string UnknownManifestCode = "unknown";

    private static EffectResolution CreateResolution(List<string> effectCodes, string source)
    {
        if (effectCodes.Contains(UnknownManifestCode, StringComparer.Ordinal))
            return new EffectResolution(EffectResolutionStatus.Resolved, EffectSet.Unknown, source);

        var effectSet = effectCodes.Count == 0
            ? EffectSet.Empty
            : EffectSet.From(effectCodes.ToArray());

        var status = effectSet.IsEmpty
            ? EffectResolutionStatus.PureExplicit
            : EffectResolutionStatus.Resolved;

        return new EffectResolution(status, effectSet, source);
    }

    /// <summary>
    /// Normalizes Calor and CLR type spellings to the short signature form used by
    /// effect manifests.
    /// </summary>
    public static string NormalizeParameterType(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName) || typeName == "?")
            return "?";

        var type = typeName.Trim().Replace("global::", "", StringComparison.Ordinal);
        var nullable = type.EndsWith("?", StringComparison.Ordinal);
        if (nullable)
            type = type[..^1];

        if (type.EndsWith("[]", StringComparison.Ordinal))
            return $"{NormalizeParameterType(type[..^2])}[]";

        type = type switch
        {
            "str" or "string" or "STRING" or "System.String" => "String",
            "bool" or "BOOL" or "System.Boolean" => "Boolean",
            "i8" or "sbyte" or "System.SByte" => "SByte",
            "u8" or "byte" or "System.Byte" => "Byte",
            "i16" or "short" or "System.Int16" => "Int16",
            "u16" or "ushort" or "System.UInt16" => "UInt16",
            "i32" or "int" or "INT" or "System.Int32" => "Int32",
            "u32" or "uint" or "System.UInt32" => "UInt32",
            "i64" or "long" or "System.Int64" => "Int64",
            "u64" or "ulong" or "System.UInt64" => "UInt64",
            "f32" or "float" or "System.Single" => "Single",
            "f64" or "float" or "double" or "FLOAT" or "System.Double" => "Double",
            "dec" or "decimal" or "DECIMAL" or "System.Decimal" => "Decimal",
            "char" or "CHAR" or "System.Char" => "Char",
            _ => type
        };

        var genericStart = type.IndexOf('<');
        if (genericStart > 0)
        {
            var genericEnd = type.LastIndexOf('>');
            if (genericEnd > genericStart)
            {
                var genericArguments = ParseParameterSignature(
                        type[(genericStart + 1)..genericEnd])
                    .Select(NormalizeParameterType)
                    .ToArray();
                var genericType = type[..genericStart];
                if (genericType.StartsWith("System.Collections.Generic.", StringComparison.Ordinal))
                    genericType = genericType["System.Collections.Generic.".Length..];
                if (!genericType.Contains('`'))
                    genericType = $"{genericType}`{genericArguments.Length}";
                return $"{genericType}<{string.Join(",", genericArguments)}>";
            }
        }

        var lastDot = type.LastIndexOf('.');
        type = lastDot >= 0 ? type[(lastDot + 1)..] : type;
        return type;
    }

    /// <summary>
    /// Parses a serialized parameter signature such as
    /// <c>(System.String,System.Collections.Generic.List`1&lt;System.Int32&gt;)</c>.
    /// </summary>
    public static string[] ParseParameterSignature(string parameterSignature)
    {
        if (string.IsNullOrWhiteSpace(parameterSignature)
            || parameterSignature == "*"
            || parameterSignature == "()")
        {
            return [];
        }

        var content = parameterSignature.Trim();
        if (content.StartsWith('(') && content.EndsWith(')'))
            content = content[1..^1];

        var result = new List<string>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < content.Length; i++)
        {
            depth += content[i] switch
            {
                '<' or '{' or '[' => 1,
                '>' or '}' or ']' => -1,
                _ => 0
            };
            if (content[i] == ',' && depth == 0)
            {
                result.Add(content[start..i].Trim());
                start = i + 1;
            }
        }
        if (start < content.Length)
            result.Add(content[start..].Trim());
        return result.ToArray();
    }

    private static bool IsKnownParameterType(string typeName)
        => !string.IsNullOrWhiteSpace(typeName) && typeName != "?";

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            Initialize();
        }
    }

    /// <summary>
    /// Cached type information from manifests.
    ///
    /// <para>v0.15 E1 slice 2c — the four string dictionaries (methods,
    /// getters, setters, constructors) collapse into ONE keyed by
    /// <see cref="EffectResolverKey"/>, because
    /// <see cref="EffectResolverKey.Kind"/> already separates the families.
    /// Four tables were how the pre-slice code kept <c>set_X</c>-as-a-method
    /// from colliding with <c>X</c>-as-a-setter; the key does it structurally
    /// now.</para>
    /// </summary>
    private sealed class ResolvedTypeInfo
    {
        public string Source { get; }
        public List<string>? DefaultEffects { get; set; }
        public Dictionary<EffectResolverKey, List<string>> Members { get; } = new();

        public ResolvedTypeInfo(string source)
        {
            Source = source;
        }
    }
}

/// <summary>
/// v0.15 E1 slice 2c — how many keys an <see cref="EffectResolver"/> was asked
/// with, split by where the key's declaring type came from. The whole point of
/// E1 is that the first number grows and the second shrinks, so the ledger
/// records both rather than asserting the direction.
/// </summary>
/// <param name="FromBoundReceiver">Keys built from a bound receiver's <c>BoundType</c>.</param>
/// <param name="FromStringFallback">Keys built from text through <see cref="EffectResolverKey.FromStrings"/>.</param>
public readonly record struct EffectResolverKeyOrigins(
    long FromBoundReceiver,
    long FromStringFallback)
{
    /// <summary>Every key the resolver was asked with.</summary>
    public long Total => FromBoundReceiver + FromStringFallback;
}

/// <summary>
/// Result of resolving effects for a method call.
/// </summary>
public sealed record EffectResolution(
    EffectResolutionStatus Status,
    EffectSet Effects,
    string Source);

/// <summary>
/// Status of effect resolution.
/// </summary>
public enum EffectResolutionStatus
{
    /// <summary>
    /// Effects were resolved from a manifest or built-in catalog.
    /// </summary>
    Resolved,

    /// <summary>
    /// Method was explicitly marked as pure (no effects).
    /// </summary>
    PureExplicit,

    /// <summary>
    /// Method's effects are unknown (not in any manifest).
    /// </summary>
    Unknown
}

/// <summary>
/// v0.15 E1 slice 2c (roadmap §4.2 E1 exit pin (c)) — the member kind an
/// <see cref="EffectResolverKey"/> names. This is the discriminator that used
/// to be a string prefix on the resolver's cache key (<c>"m:"</c>/<c>"g:"</c>/
/// <c>"s:"</c>/<c>"c:"</c>), and it is what keeps <c>Resolve(T, "set_X")</c>
/// and the setter of <c>X</c> from colliding.
/// </summary>
public enum EffectMemberKind
{
    /// <summary>An ordinary method call on the declaring type.</summary>
    Method,

    /// <summary>
    /// An extension-method call. <see cref="EffectResolverKey.DeclaringType"/>
    /// is the RECEIVER's type, not the provider's; the resolver searches the
    /// manifest-declared extension providers.
    /// </summary>
    Extension,

    /// <summary>A property getter. <see cref="EffectResolverKey.MemberName"/> is the property name.</summary>
    Getter,

    /// <summary>A property setter. <see cref="EffectResolverKey.MemberName"/> is the property name.</summary>
    Setter,

    /// <summary>A constructor. <see cref="EffectResolverKey.MemberName"/> is <c>".ctor"</c>.</summary>
    Constructor,

    /// <summary>
    /// A read of a binder-selected metadata field. <see cref="EffectResolverKey.MemberName"/>
    /// is the field name. Only a manifest <c>fields</c> entry answers it; see
    /// <c>EffectResolver.ResolveFieldInternal</c>.
    /// </summary>
    Field,
}

/// <summary>
/// v0.15 E1 slice 2c — the identity of an external member, as the effect
/// resolver keys on it. This replaces the
/// <c>Resolve(string type, string method, params string[] parameterTypes)</c>
/// family (roadmap §4.2 E1 exit pin (c): "no
/// <c>EffectResolver.Resolve(string, string, …)</c> overload remains").
///
/// <para><b>What is in the identity, and what is only provenance.</b> Equality
/// and hashing cover exactly <see cref="Kind"/>, <see cref="DeclaringType"/>,
/// <see cref="MemberName"/> and <see cref="ParameterTypes"/> — the four things
/// a manifest entry can name. <see cref="IsStatic"/>,
/// <see cref="ReceiverInterfaces"/> and <see cref="FromStringFallback"/> are
/// deliberately OUTSIDE equality: manifests record none of them, so letting
/// them split the cache would make two spellings of one member resolve twice
/// and, worse, let a bound-receiver key and a string-fallback key for the same
/// member disagree. They are provenance and side information, read where the
/// resolver needs them (extension-receiver compatibility) and reported by the
/// key ledger.</para>
///
/// <para><b><see cref="ParameterTypes"/> is nullable, and the two states are
/// not the same.</b> <c>null</c> means "no parameter list was named" — the
/// manifest's name-only entry (<c>"ReadAllText"</c>) and the wildcard
/// (<c>"*"</c>). An EMPTY list means "explicitly zero parameters"
/// (<c>"ReadLine()"</c>). The pre-slice string path drew exactly the same
/// distinction between its <c>"Name(…)"</c> and <c>"Name"</c> dictionary keys,
/// and the six-step resolution order depends on it: step 2a probes the
/// signature form, step 2b the name form.</para>
///
/// <para><b>Two factories, and only two.</b> <see cref="FromBoundReceiver"/>
/// builds a key from a bound receiver's
/// <see cref="Binding.BoundTypes.BoundType"/> — the symbol-identity path E1
/// exists to create. <see cref="FromStrings"/> is the SINGLE entry point for
/// every caller that has only text (the enforcement pass's surviving AST
/// fallbacks, <c>calor effects suggest</c>, the migration converter, the IL
/// propagator), and it stamps <see cref="FromStringFallback"/> so the split is
/// countable rather than asserted:
/// <c>bench/phase0-agent-native/effect-resolver-key-ledger.json</c> freezes it
/// per subject.</para>
/// </summary>
public sealed class EffectResolverKey : IEquatable<EffectResolverKey>
{
    /// <summary>
    /// The fully-qualified declaring type, normalized the way the manifests
    /// spell it. For a generic instantiation this is the generic DEFINITION
    /// plus arity (<c>Microsoft.Extensions.Logging.ILogger`1</c>), never the
    /// instantiated display form (<c>ILogger&lt;Foo&gt;</c>) — no committed
    /// manifest names a type with angle brackets.
    /// </summary>
    public string DeclaringType { get; }

    /// <summary>
    /// The member name: a method name, a property name for
    /// <see cref="EffectMemberKind.Getter"/>/<see cref="EffectMemberKind.Setter"/>,
    /// <c>".ctor"</c> for <see cref="EffectMemberKind.Constructor"/>, or the
    /// wildcard <c>"*"</c> for a manifest catch-all entry.
    /// </summary>
    public string MemberName { get; }

    /// <summary>
    /// Normalized parameter types, or null when no parameter list was named.
    /// See the class remarks: null and empty are different lookups.
    ///
    /// <para><b>What these actually are, since it is easy to over-read
    /// (review round 1, MAJOR 3).</b> On a manifest entry they are the DECLARED
    /// parameter types, parsed from the entry's signature. On a CALL-SITE key
    /// they are the inferred types of the ARGUMENTS, from
    /// <c>EffectEnforcementPass.InferExpressionType</c> — bound where the
    /// receiver side channel typed the name, AST-derived otherwise. They are
    /// <b>not</b> the callee's resolved parameter types: the binder's
    /// <c>BclCallResolution</c> is private to <c>Binder</c> and is not reachable
    /// from <c>Effects/</c>, and the effect pass is an AST walk that never holds
    /// a <c>BoundCallExpression</c>. Overload discrimination is therefore only
    /// as good as argument inference, exactly as it was before this slice —
    /// re-keying did not change it. Carrying the callee's real signature is E2
    /// work.</para>
    /// </summary>
    public IReadOnlyList<string>? ParameterTypes { get; }

    /// <summary>Which member family this key names.</summary>
    public EffectMemberKind Kind { get; }

    // v0.15 E1 slice 2c, review round 1 (MINOR 8) — there is deliberately NO
    // IsStatic here. The slice's first revision carried one, computed at every
    // call site from IsTypeQualifiedReference and read by nothing: no manifest
    // entry records staticness, so no lookup could consult it. Write-only state
    // on a key that exists to BE the identity is worse than an absent field,
    // because it reads as though the identity is finer than it is. If a future
    // slice needs static-vs-instance (extension methods cannot apply to a type
    // reference, for one), it lands with the code that reads it.

    /// <summary>
    /// Interfaces the BINDER knows the receiver implements, fully qualified.
    /// Empty when the binder has nothing to say — which is the common case
    /// today, because <c>TypeSymbol</c> carries no interface list (that is E2
    /// work). The resolver reads this to decide extension-method receiver
    /// compatibility, and falls back to its documented name-shape list when it
    /// is empty. Outside equality.
    /// </summary>
    public IReadOnlyList<string> ReceiverInterfaces { get; }

    /// <summary>
    /// True when this key was built from text rather than from a bound
    /// receiver — i.e. through <see cref="FromStrings"/>. Outside equality;
    /// counted by <c>EffectResolver.KeyOrigins</c> and frozen per subject by
    /// the key ledger.
    /// </summary>
    public bool FromStringFallback { get; }

    /// <summary>
    /// Whether every named parameter type is usable for overload matching.
    /// The pre-slice path gated its signature probe on exactly this
    /// (<c>parameterTypes.All(IsKnownParameterType)</c>); step 2a still does.
    /// </summary>
    public bool HasKnownParameterTypes =>
        ParameterTypes is { } parameters
        && parameters.All(p => !string.IsNullOrWhiteSpace(p) && p != "?");

    private EffectResolverKey(
        EffectMemberKind kind,
        string declaringType,
        string memberName,
        IReadOnlyList<string>? parameterTypes,
        IReadOnlyList<string> receiverInterfaces,
        bool fromStringFallback)
    {
        Kind = kind;
        DeclaringType = declaringType;
        MemberName = memberName;
        ParameterTypes = parameterTypes;
        ReceiverInterfaces = receiverInterfaces;
        FromStringFallback = fromStringFallback;
    }

    /// <summary>
    /// THE string-fallback factory. Every caller that holds only text goes
    /// through here, and every key it produces carries
    /// <see cref="FromStringFallback"/> = true.
    ///
    /// <para><paramref name="parameterTypes"/> follows the pre-slice
    /// <c>params string[]</c> semantics: omitting it yields an EMPTY list
    /// ("explicitly zero parameters"), which is what
    /// <c>Resolve(type, method)</c> meant. Call
    /// <see cref="WithoutParameterList"/> afterwards for a name-only key.</para>
    /// </summary>
    public static EffectResolverKey FromStrings(
        string declaringType,
        string memberName,
        IReadOnlyList<string>? parameterTypes = null,
        EffectMemberKind kind = EffectMemberKind.Method) =>
        new(
            kind,
            NormalizeDeclaringType(declaringType),
            memberName ?? string.Empty,
            NormalizeParameters(parameterTypes ?? Array.Empty<string>()),
            Array.Empty<string>(),
            fromStringFallback: true);

    /// <summary>
    /// The symbol-identity factory: a key built from the BOUND receiver's type.
    /// <see cref="DeclaringType"/> comes from the bound type (generic definition
    /// + arity for a
    /// <see cref="Binding.BoundTypes.GenericInstantiationBoundType"/>), and
    /// <see cref="ReceiverInterfaces"/> from what the bound type structurally
    /// implies. <see cref="FromStringFallback"/> is false.
    /// </summary>
    public static EffectResolverKey FromBoundReceiver(
        Binding.BoundTypes.BoundType receiverType,
        string memberName,
        IReadOnlyList<string>? parameterTypes = null,
        EffectMemberKind kind = EffectMemberKind.Method)
    {
        ArgumentNullException.ThrowIfNull(receiverType);
        return new EffectResolverKey(
            kind,
            NormalizeDeclaringType(DeclaringTypeOf(receiverType)),
            memberName ?? string.Empty,
            NormalizeParameters(parameterTypes ?? Array.Empty<string>()),
            InterfacesOf(receiverType),
            fromStringFallback: false);
    }

    /// <summary>
    /// The manifest-side factory: one key per parsed manifest entry, built once
    /// at load. <paramref name="parameterTypes"/> is null for a name-only or
    /// wildcard entry.
    /// </summary>
    internal static EffectResolverKey ForManifestEntry(
        EffectMemberKind kind,
        string declaringType,
        string memberName,
        IReadOnlyList<string>? parameterTypes) =>
        new(
            kind,
            NormalizeDeclaringType(declaringType),
            memberName ?? string.Empty,
            parameterTypes == null ? null : NormalizeParameters(parameterTypes),
            Array.Empty<string>(),
            fromStringFallback: false);

    /// <summary>
    /// This key with its parameter list dropped — the step-2b name probe.
    ///
    /// <para>This and <see cref="WithMemberName"/> are the ONLY derivation
    /// helpers, and both exist because the resolution order needs them
    /// (step 2b, and the <c>get_X</c>/<c>set_X</c> spelling the IL fallback
    /// uses). Review round 1 (MINOR 8) deleted <c>WithDeclaringType</c>,
    /// <c>WithKind</c> and <c>WithParameterTypes</c>: they had no caller, and
    /// <c>WithDeclaringType</c> in particular was a ledger-defeating back door
    /// — it re-pointed a key at a different type while preserving
    /// <see cref="FromStringFallback"/> = false, so a string-derived type could
    /// be counted as bound-derived.</para>
    /// </summary>
    public EffectResolverKey WithoutParameterList() =>
        ParameterTypes == null
            ? this
            : new EffectResolverKey(
                Kind, DeclaringType, MemberName, null, ReceiverInterfaces, FromStringFallback);

    /// <summary>This key with a different member name, keeping type and provenance.</summary>
    public EffectResolverKey WithMemberName(string memberName) =>
        new(Kind, DeclaringType, memberName, ParameterTypes, ReceiverInterfaces, FromStringFallback);

    /// <summary>
    /// The one spelling rule for a declaring type: trimmed, with <c>global::</c>
    /// removed. <c>EffectResolver.BuildTypeCache</c> applies it to manifest
    /// mapping names too, so the type cache's outer key and the key's
    /// <see cref="DeclaringType"/> cannot disagree (review round 1, MINOR 7 — a
    /// user manifest declaring <c>"type": "global::Foo"</c> otherwise became
    /// unreachable the moment lookups started normalizing).
    /// </summary>
    internal static string NormalizeDeclaringType(string declaringType) =>
        string.IsNullOrWhiteSpace(declaringType)
            ? string.Empty
            : declaringType.Trim().Replace("global::", "", StringComparison.Ordinal);

    /// <summary>
    /// The CLR metadata name a C# built-in type keyword denotes, or null. The
    /// language defines these aliases, so <c>new object()</c> constructs exactly
    /// <c>System.Object</c>. Only the exact lower-case keywords are mapped: the
    /// binder's canonical <c>OBJECT</c> also stands for <c>any</c>/<c>unknown</c>,
    /// and a capitalized <c>Object</c> may be a source type.
    ///
    /// <para>Deliberately NOT applied in <see cref="NormalizeDeclaringType"/>:
    /// a method key on an <c>object</c>-typed receiver names a virtual call
    /// (<c>Equals</c>, <c>GetHashCode</c>) that may dispatch to a user
    /// override, so mapping it onto the <c>System.Object</c> entry would borrow
    /// a contract the runtime target never promised. Constructors do not
    /// dispatch, which is why the constructor path uses this.</para>
    /// </summary>
    internal static string? KeywordAliasMetadataName(string type) => type switch
    {
        "object" => "System.Object",
        "string" => "System.String",
        "bool" => "System.Boolean",
        "char" => "System.Char",
        "sbyte" => "System.SByte",
        "byte" => "System.Byte",
        "short" => "System.Int16",
        "ushort" => "System.UInt16",
        "int" => "System.Int32",
        "uint" => "System.UInt32",
        "long" => "System.Int64",
        "ulong" => "System.UInt64",
        "nint" => "System.IntPtr",
        "nuint" => "System.UIntPtr",
        "float" => "System.Single",
        "double" => "System.Double",
        "decimal" => "System.Decimal",
        _ => null,
    };

    /// <summary>
    /// The CLR metadata name of a named type: namespace, metadata name with
    /// generic arity, nested types joined by <c>+</c>. This is the spelling
    /// every manifest uses, unlike <c>ToDisplayString()</c>, which prints C#
    /// keywords (<c>object</c>) and type-parameter lists (<c>List&lt;T&gt;</c>).
    /// </summary>
    internal static string MetadataTypeName(Microsoft.CodeAnalysis.INamedTypeSymbol type) =>
        MetadataName(type.OriginalDefinition);

    private static IReadOnlyList<string> NormalizeParameters(IReadOnlyList<string> parameterTypes) =>
        parameterTypes.Count == 0
            ? Array.Empty<string>()
            : parameterTypes.Select(EffectResolver.NormalizeParameterType).ToArray();

    /// <summary>
    /// The declaring-type name a bound receiver contributes, in the spelling
    /// the manifests use.
    ///
    /// <para>Every shape runs through
    /// <see cref="Binding.TypeIdentity.MapShortTypeNameToFullName"/> — the same
    /// mapping the pre-slice AST path applied to
    /// <c>ResolveLocalValueType</c>'s answer — so a bound key and the string
    /// key it replaces name the SAME type. That equality is what lets this
    /// slice re-key the resolver without moving a diagnostic.</para>
    ///
    /// <para>Metadata-backed instantiations use the selected CLR definition,
    /// including nested declaring types, rather than a constructed display name.
    /// For source-only generic instantiations, when the legacy
    /// name-shape map already knows the type (it hard-codes <c>List</c>,
    /// <c>Dictionary</c>, <c>HashSet</c>, <c>Task</c>) its answer wins, byte for
    /// byte. Otherwise the key falls back to the generic DEFINITION plus arity
    /// (<c>Microsoft.Extensions.Logging.ILogger`1</c>), because that is how
    /// every committed manifest names a generic type and the instantiated
    /// display form <c>ILogger&lt;Foo&gt;</c> matches no entry at all. That
    /// fallback can only ADD a resolution the string path never had; it cannot
    /// take one away, since the form it replaces was a guaranteed miss.</para>
    /// </summary>
    private static string DeclaringTypeOf(Binding.BoundTypes.BoundType type)
    {
        if (type is Binding.BoundTypes.NominalBoundType
            { RoslynSymbol: Microsoft.CodeAnalysis.INamedTypeSymbol metadata })
            return MetadataName(metadata.OriginalDefinition);
        if (type is Binding.BoundTypes.GenericInstantiationBoundType generic)
        {
            if (generic.RoslynSymbol is { } constructed)
                return MetadataName(constructed.OriginalDefinition);
            var mappedDisplay = Binding.TypeIdentity.MapShortTypeNameToFullName(generic.DisplayString);
            if (mappedDisplay.Contains('`'))
                return mappedDisplay;

            return Binding.TypeIdentity.MapShortTypeNameToFullName(
                WithArity(generic.Definition.QualifiedName, generic.TypeArguments.Length));
        }

        return Binding.TypeIdentity.MapShortTypeNameToFullName(type.DisplayString);
    }

    private static string MetadataName(Microsoft.CodeAnalysis.INamedTypeSymbol type) =>
        type.ContainingType is { } parent ? MetadataName(parent) + "+" + type.MetadataName
        : type.ContainingNamespace.IsGlobalNamespace ? type.MetadataName
        : type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;

    private static string WithArity(string qualifiedName, int arity) =>
        string.IsNullOrEmpty(qualifiedName) || qualifiedName.Contains('`') || arity == 0
            ? qualifiedName
            : $"{qualifiedName}`{arity}";

    /// <summary>
    /// Interfaces the receiver's bound type structurally implies. Deliberately
    /// small and deliberately honest: the binder's <c>TypeSymbol</c> carries no
    /// interface list today, so the only things derivable here are the ones the
    /// LANGUAGE guarantees — an array implements <c>IEnumerable`1</c> of its
    /// element type — plus the generic collection definitions the manifests
    /// already name. Everything else returns empty and the resolver falls back
    /// to its documented name-shape test. Widening this is E2 work (interface
    /// sets on bound types).
    /// </summary>
    private static IReadOnlyList<string> InterfacesOf(Binding.BoundTypes.BoundType type) =>
        type switch
        {
            Binding.BoundTypes.ArrayBoundType => EnumerableShape,
            Binding.BoundTypes.GenericInstantiationBoundType generic
                when IsEnumerableDefinition(generic.Definition.QualifiedName) => EnumerableShape,
            _ => Array.Empty<string>(),
        };

    private static readonly string[] EnumerableShape =
    [
        "System.Collections.Generic.IEnumerable`1",
        "System.Collections.IEnumerable",
    ];

    private static bool IsEnumerableDefinition(string qualifiedName)
    {
        var name = qualifiedName;
        var lastDot = name.LastIndexOf('.');
        if (lastDot >= 0)
            name = name[(lastDot + 1)..];
        var tick = name.IndexOf('`');
        if (tick > 0)
            name = name[..tick];
        return name is "IEnumerable" or "ICollection" or "IList" or "IReadOnlyList"
            or "IReadOnlyCollection" or "List" or "HashSet" or "Dictionary" or "Queue" or "Stack";
    }

    public bool Equals(EffectResolverKey? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (Kind != other.Kind) return false;
        if (!string.Equals(DeclaringType, other.DeclaringType, StringComparison.Ordinal)) return false;
        if (!string.Equals(MemberName, other.MemberName, StringComparison.Ordinal)) return false;
        if (ParameterTypes is null) return other.ParameterTypes is null;
        if (other.ParameterTypes is null) return false;
        return ParameterTypes.SequenceEqual(other.ParameterTypes, StringComparer.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as EffectResolverKey);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add((int)Kind);
        hash.Add(DeclaringType, StringComparer.Ordinal);
        hash.Add(MemberName, StringComparer.Ordinal);
        if (ParameterTypes is null)
        {
            hash.Add(-1);
        }
        else
        {
            hash.Add(ParameterTypes.Count);
            foreach (var parameter in ParameterTypes)
                hash.Add(parameter, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    /// <summary>A human-readable rendering, used in resolver diagnostics and test failure text.</summary>
    public override string ToString()
    {
        var parameters = ParameterTypes is null ? "" : $"({string.Join(",", ParameterTypes)})";
        var prefix = Kind switch
        {
            EffectMemberKind.Method => "m",
            EffectMemberKind.Extension => "x",
            EffectMemberKind.Getter => "g",
            EffectMemberKind.Setter => "s",
            EffectMemberKind.Constructor => "c",
            EffectMemberKind.Field => "f",
            _ => "?",
        };
        return $"{prefix}:{DeclaringType}::{MemberName}{parameters}";
    }
}
