using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Effects.Manifests;
using Calor.Compiler.Ids;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Reporting;

internal static class ObligationComparison
{
    internal const string PolicyPath = ".calor/obligations.json";
    internal sealed record Policy(string[] ProtectedPaths, string? ApprovalPublicKey, string TrustRoots = "unlocked",
        string[]? LockedPaths = null, Dictionary<string, string>? ManifestDigests = null,
        Dictionary<string, string>? GeneratedOutputs = null);
    internal sealed record Entry(string Mode, string Oid);
    internal sealed record Finding(string Path, string Reason, string? DeclarationId = null,
        string? Before = null, string? After = null);

    private static bool ValidPaths(string[]? paths) => paths is { Length: > 0 }
        && paths.All(p => !string.IsNullOrWhiteSpace(p) && !p.Contains('\\')
            && !p.Contains('*') && !p.TrimEnd('/').Split('/').Any(s => s is "" or "." or ".."));

    private static bool Matches(string path, string prefix) =>
        path.Equals(prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);

    private static bool BuildInput(string extension) =>
        extension.EndsWith("proj", StringComparison.Ordinal) || extension is ".props" or ".targets" or ".rsp" or ".tasks";

    internal static List<Finding> Compare(Dictionary<string, Entry> before, Dictionary<string, Entry> after,
        Func<Entry, string> read, Policy policy)
    {
        if (policy.TrustRoots is not ("locked" or "unlocked") || !ValidPaths(policy.ProtectedPaths))
            throw new InvalidDataException("Expected locked or unlocked trust roots and literal repository-relative protected paths.");

        var findings = new List<Finding>();
        var states = new Dictionary<(Entry, string), DeclarationIdentityStore.State>();
        foreach (var path in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var old = before.GetValueOrDefault(path);
            var current = after.GetValueOrDefault(path);
            if (old == current) continue;
            if (path == PolicyPath || path == ".github/CODEOWNERS" || path.StartsWith(".github/workflows/", StringComparison.Ordinal)
                || policy.ProtectedPaths.Any(p => Matches(path, p)))
                findings.Add(new(path, "protected-path"));
            if (path.EndsWith(".calor-effects.json", StringComparison.OrdinalIgnoreCase))
                findings.Add(new(path, "effect-manifest"));
            if (path == DeclarationIdentityStore.RelativePath || path.EndsWith("/" + DeclarationIdentityStore.RelativePath, StringComparison.Ordinal))
                findings.Add(new(path, "identity-store"));
            // Imports, conditions and property indirection can change enforcement without
            // spelling the flag in the edited line. Never evaluate a proposed build.
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (BuildInput(extension))
                findings.Add(new(path, "build-settings"));
            if (extension == ".cs") findings.Add(new(path, "csharp"));
            if (old?.Mode is "120000" or "160000" || current?.Mode is "120000" or "160000")
                findings.Add(new(path, "indirect-input"));
            if (extension != ".calr") continue;

            var left = Snapshot(before, old, path);
            var right = Snapshot(after, current, path);
            foreach (var key in left.Keys.Union(right.Keys).OrderBy(k => k.Id, StringComparer.Ordinal).ThenBy(k => k.Kind, StringComparer.Ordinal))
            {
                var a = left.GetValueOrDefault(key);
                var b = right.GetValueOrDefault(key);
                if (a != b) findings.Add(new(path, key.Kind, key.Id, a, b));
            }
        }
        return findings;

        Dictionary<(string Id, string Kind), string> Snapshot(Dictionary<string, Entry> tree, Entry? blob, string path)
        {
            if (blob == null) return [];
            var prefix = path[..(path.LastIndexOf('/') + 1)];
            while (!tree.ContainsKey(prefix + DeclarationIdentityStore.RelativePath))
            {
                if (prefix.Length == 0) throw new InvalidDataException($"Missing persisted identities for {path}.");
                prefix = prefix[..(prefix.LastIndexOf('/', prefix.Length - 2) + 1)];
            }
            var sidecar = tree[prefix + DeclarationIdentityStore.RelativePath];
            if (!states.TryGetValue((sidecar, prefix), out var state))
            {
                state = DeclarationIdentityStore.ParseSnapshotState(read(sidecar), prefix);
                states.Add((sidecar, prefix), state);
            }
            return Extract(path[prefix.Length..], read(blob), state);
        }
    }

    internal static void CheckTrustRoots(Dictionary<string, Entry> head, Func<Entry, string> read,
        Policy policy, List<Finding> violations, string repository)
    {
        if (!ValidPaths(policy.LockedPaths))
            throw new InvalidDataException("Locked policy requires explicit kernel paths.");
        var kernels = policy.LockedPaths!;
        foreach (var kernel in kernels)
            if (!head.Keys.Any(path => Matches(path, kernel) &&
                (path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))))
                violations.Add(new(kernel, "locked-path-missing"));

        var builtIns = new ManifestLoader(loadUserLevelManifests: false);
        builtIns.LoadAll();
        if (builtIns.LoadErrors.Count != 0 || builtIns.LoadedManifests.Count == 0)
            throw new InvalidDataException("Cannot establish built-in effect manifests.");
        var types = builtIns.LoadedManifests.SelectMany(m => m.Manifest.Mappings)
            .Select(m => EffectResolverKey.NormalizeDeclaringType(m.Type)).ToHashSet(StringComparer.Ordinal);
        var namespaces = builtIns.LoadedManifests.SelectMany(m => m.Manifest.NamespaceDefaults.Keys).ToArray();

        // The runner selects an isolated CALOR_HOME for both this check and the build.
        // Absence, an unreadable directory or an indirect file is not an empty input set.
        var home = Environment.GetEnvironmentVariable(ManifestLoader.CalorHomeVariable);
        if (home == null || !Path.IsPathFullyQualified(home) || ManifestLoader.GetUserManifestsDirectory() is not { } directory
            || Matches(CanonicalPath.Resolve(directory).Replace('\\', '/'), repository.Replace('\\', '/')))
            violations.Add(new("user:", "user-manifests-indeterminate"));
        else
        {
            try
            {
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    if (!file.Name.EndsWith(".calor-effects.json", StringComparison.OrdinalIgnoreCase)) continue;
                    var name = "user:" + file.Name;
                    if (file.LinkTarget != null) violations.Add(new(name, "manifest-indeterminate"));
                    else CheckManifest(name, File.ReadAllBytes(file.FullName));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                violations.Add(new("user:", "user-manifests-indeterminate"));
            }
        }

        foreach (System.Collections.DictionaryEntry pair in Environment.GetEnvironmentVariables())
            CheckFlag("environment", (string)pair.Key, (string)pair.Value!, violations);

        foreach (var (path, entry) in head.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (entry.Mode is not ("100644" or "100755"))
            {
                violations.Add(new(path, "indirect-input-indeterminate"));
                continue;
            }
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (path.EndsWith(".calor-effects.json", StringComparison.OrdinalIgnoreCase))
                CheckManifest("git:" + path, Encoding.UTF8.GetBytes(read(entry)));
            if (extension == ".rsp") violations.Add(new(path, "build-indeterminate"));
            else if (BuildInput(extension)) CheckBuild(path, read(entry), violations);
            if (!kernels.Any(k => Matches(path, k))) continue;
            if (extension == ".cs")
            {
                var text = read(entry);
                if (policy.GeneratedOutputs?.GetValueOrDefault(path) != Digest(Encoding.UTF8.GetBytes(text)))
                    violations.Add(new(path, "unverified-csharp"));
                var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(text);
                if (tree.GetDiagnostics().Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                    || tree.GetRoot().DescendantTrivia().Any(t =>
                        t.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.IfDirectiveTrivia))
                    violations.Add(new(path, "csharp-indeterminate"));
                if (tree.GetRoot().DescendantTokens().Any(t => t.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.ExternKeyword))
                    violations.Add(new(path, "extern"));
            }
            if (extension != ".calr") continue;
            var source = read(entry);
            if (source.Contains('\0'))
            {
                violations.Add(new(path, "source-indeterminate"));
                continue;
            }
            var diagnostics = new DiagnosticBag();
            var tokens = new Lexer(source, diagnostics).TokenizeAllForParser();
            if (tokens.Any(IsPreserved)) violations.Add(new(path, "preserved-csharp"));
            var module = diagnostics.HasErrors ? null : new Parser(tokens, diagnostics).Parse();
            if (module == null || diagnostics.HasErrors) violations.Add(new(path, "source-indeterminate"));
            else if (DeclarationIdentityStore.Describe(path, module).Any(d => d.Node is MethodNode { IsExtern: true }
                || d.Node is PropertyNode p && p.Modifiers.HasFlag(MethodModifiers.Extern)
                || d.Node is IndexerNode i && i.Modifiers.HasFlag(MethodModifiers.Extern)
                || d.Node is ClassFieldNode f && f.Modifiers.HasFlag(MethodModifiers.Extern)))
                violations.Add(new(path, "extern"));
        }

        void CheckManifest(string path, byte[] bytes)
        {
            EffectManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<EffectManifest>(bytes, ManifestJson);
            }
            catch (JsonException)
            {
                violations.Add(new(path, "manifest-indeterminate"));
                return;
            }
            if (manifest?.Mappings == null || manifest.NamespaceDefaults == null
                || manifest.Mappings.Any(m => m == null || string.IsNullOrWhiteSpace(EffectResolverKey.NormalizeDeclaringType(m.Type))
                    || InvalidMembers(m.Methods) || InvalidMembers(m.Getters) || InvalidMembers(m.Setters)
                    || InvalidMembers(m.Fields) || InvalidMembers(m.Constructors))
                || InvalidMembers(manifest.NamespaceDefaults))
            {
                violations.Add(new(path, "manifest-indeterminate"));
                return;
            }
            var loader = new ManifestLoader(loadUserLevelManifests: false);
            if (loader.LoadFromJson(Encoding.UTF8.GetString(bytes), path) == null || loader.ValidateManifests().Count != 0)
            {
                violations.Add(new(path, "manifest-indeterminate"));
                return;
            }
            // EffectResolver.BuildTypeCache replaces the entire normalized type, not
            // just the member keys explicitly present in the later manifest.
            if (manifest.Mappings.Any(m => ReplacesBuiltIn(m.Type))
                || manifest.NamespaceDefaults.Keys.Any(name => namespaces.Any(other => Overlap(name, other))))
                violations.Add(new(path, "builtin-override"));
            else if (policy.ManifestDigests?.GetValueOrDefault(path) != Digest(bytes))
                violations.Add(new(path, "manifest-not-pinned"));
        }

        bool ReplacesBuiltIn(string name)
        {
            var type = EffectResolverKey.NormalizeDeclaringType(name);
            var dot = type.LastIndexOf('.');
            return types.Contains(type) || dot > 0 && namespaces.Any(ns => Overlap(type[..dot], ns));
        }
    }

    private static bool InvalidMembers(Dictionary<string, List<string>>? members) =>
        members != null && members.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value == null);

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNameCaseInsensitive = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
    };

    private static bool Overlap(string a, string b) => a == b
        || a.EndsWith(".*", StringComparison.Ordinal) && b.StartsWith(a[..^2], StringComparison.Ordinal)
        || b.EndsWith(".*", StringComparison.Ordinal) && a.StartsWith(b[..^2], StringComparison.Ordinal);

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool IsPreserved(Token token) => token.Value is RawCSharpFrame
        || token.Kind is TokenKind.RawCSharp or TokenKind.CSharpInterop or TokenKind.RawCSharpExpression;

    private static void CheckBuild(string path, string source, List<Finding> violations)
    {
        XElement root;
        try
        {
            using var reader = XmlReader.Create(new StringReader(source), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            root = XElement.Load(reader);
        }
        catch (XmlException)
        {
            violations.Add(new(path, "build-indeterminate"));
            return;
        }
        // Only literal property groups are decidable without invoking MSBuild.
        var unknown = root.Name.LocalName != "Project"
            || root.Name.NamespaceName is not ("" or "http://schemas.microsoft.com/developer/msbuild/2003")
            || root.Attributes().Any(a => !a.IsNamespaceDeclaration && !(a.Name == "Sdk" && a.Value is "Microsoft.NET.Sdk" or "Calor.Sdk"))
            || root.Elements().Any(g => g.Name != root.Name.Namespace + "PropertyGroup" || g.HasAttributes);
        foreach (var property in root.Elements().Elements())
        {
            var name = property.Name.LocalName;
            var flag = CheckFlag(path, name, property.Value, violations);
            if (property.Name.Namespace != root.Name.Namespace || property.HasAttributes || property.HasElements
                || property.Value.Contains('$') || !flag
                    && name is not ("TargetFramework" or "OutputType" or "Nullable" or "ImplicitUsings"))
                unknown = true;
        }
        if (unknown) violations.Add(new(path, "build-indeterminate"));
    }

    private static bool CheckFlag(string path, string name, string value, List<Finding> violations)
    {
        var permissive = name.Equals("CalorPermissiveEffects", StringComparison.OrdinalIgnoreCase);
        if (!permissive && !name.Equals("CalorEnforceEffects", StringComparison.OrdinalIgnoreCase)) return false;
        if (!bool.TryParse(value, out var enabled)) violations.Add(new(path, "build-indeterminate"));
        else if (enabled == permissive) violations.Add(new(path, permissive ? "permissive-effects" : "enforcement-disabled"));
        return true;
    }

    private static string Hash<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static Dictionary<(string Id, string Kind), string> Extract(
        string file, string source, DeclarationIdentityStore.State state)
    {
        if (source.Contains('\0')) throw new InvalidDataException($"Unexpected NUL in {file}.");
        var diagnostics = new DiagnosticBag();
        var tokens = new Lexer(source, diagnostics).TokenizeAllForParser();
        if (diagnostics.HasErrors)
            throw new InvalidDataException($"Cannot tokenize {file}.");
        var module = new Parser(tokens, diagnostics).Parse();
        if (diagnostics.HasErrors) throw new InvalidDataException($"Cannot parse {file}: {diagnostics.Errors.First().Message}");
        var identities = state.Declarations.Where(d => d.File == file).ToDictionary(d => d.Key);
        var declarations = DeclarationIdentityStore.Describe(file, module);
        var nodes = declarations.Select(d => d.Node).ToHashSet();
        var result = new Dictionary<(string Id, string Kind), string>();
        tokens.RemoveAll(t => t.Kind is TokenKind.Dedent or TokenKind.Eof);
        foreach (var (identity, node) in declarations)
        {
            if (!identities.Remove(identity.Key, out var persisted))
                throw new InvalidDataException($"Missing or ambiguous persisted identity for {file}: {identity.Name}.");
            var id = persisted.Id;
            result.Add((id, "declaration"), Hash(identity.Key));
            var effects = Rows(node).ToArray();
            if (effects.Length != 0) result.Add((id, "effect-row"), Hash(effects));
            switch (node)
            {
                case ModuleNode m:
                    result.Add((id, "invariant"), Hash(m.Invariants.Select(i =>
                        Digest(i.Span.Start, i.Span.End)).Order(StringComparer.Ordinal)));
                    result.Add((id, "module"), Hash(new
                    {
                        attributes = m.Attributes.All().OrderBy(a => a.Key, StringComparer.Ordinal),
                        imports = m.Usings.Select(u => new { u.Namespace, u.Alias, u.IsStatic, u.IsGlobal })
                    }));
                    if (tokens.Any(IsPreserved))
                        result.Add((id, "preserved-csharp"), Hash(source));
                    if (tokens.Any(t => t.Kind is TokenKind.Assume or TokenKind.Proof))
                        result.Add((id, "assumption-or-proof"), Hash(source));
                    break;
                case FunctionNode f: Header(f.Body, f.Postconditions); break;
                case MethodNode m: Header(m.Body, m.Postconditions); break;
                case MethodSignatureNode m: Header([], m.Postconditions); break;
                case OperatorOverloadNode o: Header(o.Body, o.Postconditions); break;
                case ConstructorNode c: Header(c.Body, []); break;
                case DelegateDefinitionNode or RefinementTypeNode or IndexedTypeNode: Header([], []); break;
                case ClassDefinitionNode c:
                    result.Add((id, "type-boundary"), Hash(new
                    {
                        c.Visibility, c.BaseClass, c.ImplementedInterfaces, c.IsAbstract, c.IsSealed, c.IsStatic
                    }));
                    break;
                case InterfaceDefinitionNode i: result.Add((id, "type-boundary"), Hash(new { i.Visibility, i.BaseInterfaces })); break;
                case PropertyNode p: result.Add((id, "property-boundary"), Hash(new { p.Visibility, p.Modifiers })); break;
                case IndexerNode i: result.Add((id, "indexer-boundary"), Hash(new { i.Visibility, i.Modifiers })); break;
            }

            void Header(IReadOnlyList<StatementNode> body, IReadOnlyList<EnsuresNode> clauses)
            {
                // Expression spans can omit grouping parentheses. Slice up to the next
                // clause/body instead, preserving token boundaries and literal contents.
                var end = body.Count == 0 ? node.Span.End : body[0].Span.Start;
                var starts = clauses.Select(c => c.Span.Start).Append(end).ToArray();
                result.Add((id, "signature"), Digest(node.Span.Start, starts[0]));
                if (clauses.Count != 0)
                    result.Add((id, "postcondition"), Hash(Enumerable.Range(0, clauses.Count)
                        .Select(i => Digest(starts[i], starts[i + 1])).Order(StringComparer.Ordinal)));
            }
        }
        if (identities.Count != 0) throw new InvalidDataException($"Stale identities for {file}.");
        return result;

        string Digest(int start, int end)
        {
            var first = LowerBound(start);
            var sequence = tokens.GetRange(first, LowerBound(end) - first)
                .Select(t => new { t.Kind, Text = source.Substring(t.Span.Start, t.Span.Length) }).ToArray();
            if (sequence.Length == 0) throw new InvalidDataException($"Invalid obligation span in {file}.");
            return Hash(sequence);
        }

        int LowerBound(int offset)
        {
            var lo = 0;
            var hi = tokens.Count;
            while (lo < hi)
            {
                var mid = lo + (hi - lo) / 2;
                if (tokens[mid].Span.Start < offset) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        IEnumerable<string> Rows(AstNode parent)
        {
            foreach (var child in RecursiveAstWalker.GetAllChildren(parent))
            {
                if (nodes.Contains(child)) continue;
                if (child is EffectsNode row)
                    yield return Hash(new
                    {
                        owner = parent.GetType().Name,
                        slot = parent switch
                        {
                            PropertyAccessorNode a => a.Kind.ToString(),
                            ParameterNode p => p.Name,
                            BindStatementNode b => b.Name,
                            _ => ""
                        },
                        effects = row.Effects.OrderBy(e => e.Key, StringComparer.Ordinal),
                        variables = row.EffectVariables.Order(StringComparer.Ordinal)
                    });
                else
                    foreach (var nested in Rows(child)) yield return nested;
            }
        }
    }
}
