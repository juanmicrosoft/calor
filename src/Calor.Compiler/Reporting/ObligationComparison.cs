using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    internal static bool CoverageExempt(Token token) =>
        token.DocComment?.Split('\n').Any(line => line.Trim() == "verification-coverage exempt") == true;
    internal sealed record Policy(string[] ProtectedPaths, string? ApprovalPublicKey, string TrustRoots = "unlocked",
        string[]? LockedPaths = null, Dictionary<string, string>? ManifestPins = null);
    internal sealed record Entry(string Mode, string Oid)
    {
        public bool IsRegular => Mode is "100644" or "100755";
    }
    internal sealed record Finding(string Path, string Reason, string? DeclarationId = null,
        string? Before = null, string? After = null);

    internal sealed record LockedSource(string Path, string Sha256);
    internal sealed record Result(List<Finding> Findings, string[] LockedPaths, List<Finding> TrustFindings,
        List<LockedSource> LockedSources)
    {
        public string TrustRoots => TrustFindings.Count != 0 ? "violated" : LockedPaths.Length == 0 ? "unlocked" : "locked";
        public IEnumerable<string> TrustRootReasonCodes => TrustFindings.Select(f => f.Reason).Distinct().Order(StringComparer.Ordinal);
    }

    private static bool InvalidPath(string p) => string.IsNullOrWhiteSpace(p) || p.Contains('\\')
        || p.Contains('*') || p.TrimEnd('/').Split('/').Any(s => s is "" or "." or "..");

    internal static Result Compare(Dictionary<string, Entry> before, Dictionary<string, Entry> after,
        Func<Entry, byte[]> read, Policy policy)
    {
        if (policy.ProtectedPaths is not { Length: > 0 } || policy.ProtectedPaths.Any(InvalidPath))
            throw new InvalidDataException("Expected literal repository-relative protected paths.");
        if (policy.TrustRoots == "locked" ? policy.LockedPaths is not { Length: > 0 }
                || policy.LockedPaths.Any(p => p != "." && (InvalidPath(p) || p.Contains('?') || p.Contains(':')))
            : policy.TrustRoots != "unlocked" || policy.LockedPaths != null || policy.ManifestPins != null)
            throw new InvalidDataException("Expected unlocked policy or locked policy with literal project directories.");

        var scopes = policy.LockedPaths?.Select(p => p.TrimEnd('/')).ToArray() ?? [];
        var findings = new List<Finding>();
        var violations = new List<Finding>();
        var sources = new List<LockedSource>();
        var states = new Dictionary<(Entry, string), DeclarationIdentityStore.State>();
        var utf8 = new UTF8Encoding(false, true);
        if (scopes.Length != 0)
            CheckHead(after, read, scopes, policy.ManifestPins ?? [], violations);
        foreach (var path in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var old = before.GetValueOrDefault(path);
            var current = after.GetValueOrDefault(path);
            var locked = current is { IsRegular: true } && path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase)
                && scopes.Any(s => InScope(path, s));
            if (old == current && !locked) continue;
            var right = locked ? Snapshot(after, current, path, true) : null;
            if (old == current) continue;
            if (path == PolicyPath || path == ".github/CODEOWNERS" || path.StartsWith(".github/workflows/", StringComparison.Ordinal)
                || policy.ProtectedPaths.Any(p => path.Equals(p.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(p.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
                findings.Add(new(path, "protected-path"));
            if (path.EndsWith(".calor-effects.json", StringComparison.OrdinalIgnoreCase))
                findings.Add(new(path, "effect-manifest"));
            if (path == DeclarationIdentityStore.RelativePath || path.EndsWith("/" + DeclarationIdentityStore.RelativePath, StringComparison.Ordinal))
                findings.Add(new(path, "identity-store"));
            // Imports, conditions and property indirection can change enforcement without
            // spelling the flag in the edited line. Never evaluate a proposed build.
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension.EndsWith("proj", StringComparison.Ordinal) || extension is ".props" or ".targets" or ".rsp" or ".tasks")
                findings.Add(new(path, "build-settings"));
            if (extension == ".cs") findings.Add(new(path, "csharp"));
            if (old?.Mode is "120000" or "160000" || current?.Mode is "120000" or "160000")
                findings.Add(new(path, "indirect-input"));
            if (extension != ".calr") continue;
            if (scopes.Length != 0 && current is { IsRegular: false }) continue;

            right ??= Snapshot(after, current, path);
            if (right == null) continue;
            var left = Snapshot(before, old, path)
                ?? throw new InvalidDataException($"Cannot compare base identities for {path}.");
            foreach (var key in left.Keys.Union(right.Keys).OrderBy(k => k.Id, StringComparer.Ordinal).ThenBy(k => k.Kind, StringComparer.Ordinal))
            {
                var a = left.GetValueOrDefault(key);
                var b = right.GetValueOrDefault(key);
                if (a != b) findings.Add(new(path, key.Kind, key.Id, a, b));
            }
        }
        foreach (var scope in scopes)
        {
            var prefix = scope == "." ? "" : scope + "/";
            var path = prefix + DeclarationIdentityStore.RelativePath;
            if (!after.TryGetValue(path, out var sidecar) || !states.TryGetValue((sidecar, prefix), out var state)
                || state.Files.Any(file => !after.ContainsKey(prefix + file)))
                violations.Add(new(path, "identity-scope"));
        }
        return new(findings, scopes, violations, violations.Count == 0 ? sources : []);

        Dictionary<(string Id, string Kind), string>? Snapshot(Dictionary<string, Entry> tree, Entry? blob, string path,
            bool checkTrust = false)
        {
            if (blob == null) return [];
            var prefix = path[..(path.LastIndexOf('/') + 1)];
            while (!tree.ContainsKey(prefix + DeclarationIdentityStore.RelativePath))
            {
                if (prefix.Length == 0) throw new InvalidDataException($"Missing persisted identities for {path}.");
                prefix = prefix[..(prefix.LastIndexOf('/', prefix.Length - 2) + 1)];
            }
            var sidecar = tree[prefix + DeclarationIdentityStore.RelativePath];
            // CheckHead already rejected the link. Do not infer declaration removals from an unreadable store.
            if (scopes.Length != 0 && !sidecar.IsRegular)
                return null;
            if (!states.TryGetValue((sidecar, prefix), out var state))
            {
                state = DeclarationIdentityStore.ParseSnapshotState(utf8.GetString(read(sidecar)), prefix);
                states.Add((sidecar, prefix), state);
            }
            var bytes = read(blob);
            if (checkTrust)
            {
                sources.Add(new(path, DigestBytes(bytes)));
                if (!scopes.Contains(prefix.Length == 0 ? "." : prefix.TrimEnd('/'), StringComparer.Ordinal)
                    || !state.Files.Contains(path[prefix.Length..], StringComparer.Ordinal))
                    violations.Add(new(path, "identity-scope"));
            }
            return Extract(path[prefix.Length..], utf8.GetString(bytes), state,
                checkTrust ? reason => violations.Add(new(path, reason)) : null);
        }
    }

    private static void InspectSource(AstNode node, ref bool preserved, ref bool hasExtern)
    {
        // Interpolation holes are lexed separately, outside the file token stream.
        preserved |= node is RawCSharpNode or RawCSharpExpressionNode or CSharpInteropBlockNode or CompilerDirectiveNode;
        var modifiers = node switch
        {
            MethodNode m => m.Modifiers,
            ClassFieldNode f => f.Modifiers,
            PropertyNode p => p.Modifiers,
            IndexerNode i => i.Modifiers,
            _ => default
        };
        hasExtern |= modifiers.HasFlag(MethodModifiers.Extern);
        // The general walker treats separate callables as leaves.
        if (node is LocalFunctionStatementNode local)
            InspectSource(local.Function, ref preserved, ref hasExtern);
        foreach (var child in RecursiveAstWalker.GetAllChildren(node))
            InspectSource(child, ref preserved, ref hasExtern);
    }

    private static bool InScope(string path, string scope) =>
        scope == "." || path.StartsWith(scope + "/", StringComparison.Ordinal);

    private static string DigestBytes(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void CheckHead(Dictionary<string, Entry> tree, Func<Entry, byte[]> read, string[] scopes,
        Dictionary<string, string> pins, List<Finding> violations)
    {
        var projects = new List<string>();
        var inputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var scope in scopes)
        {
            if (scopes.Count(s => s == scope || InScope(scope, s)) != 1)
                throw new InvalidDataException("Overlapping locked projects.");
            var prefix = scope == "." ? "" : scope + "/";
            var files = tree.Keys.Where(p => InScope(p, scope)).ToArray();
            var project = files.Where(p => p.EndsWith(".csproj", StringComparison.Ordinal)).ToArray();
            if (project.Length != 1 || project[0][prefix.Length..].Contains('/')
                || !files.Any(p => p.EndsWith(".calr", StringComparison.Ordinal)))
                throw new InvalidDataException($"Expected one leaf project with Calor sources at {scope}.");
            projects.Add(project[0]);
            foreach (var path in files)
            {
                var local = path[prefix.Length..];
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    violations.Add(new(path, "csharp"));
                else if (local != DeclarationIdentityStore.RelativePath && path != PolicyPath
                    && !path.EndsWith(".calor-effects.json", StringComparison.Ordinal)
                    && !(local.EndsWith(".calr", StringComparison.Ordinal) && !local.Contains('/') && !local.StartsWith('.'))
                    && path != project[0] && !local.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    violations.Add(new(path, "unsupported-project-input"));
            }
        }

        foreach (var (path, entry) in tree)
        {
            var name = Path.GetFileName(path).ToLowerInvariant();
            var directory = path[..(path.LastIndexOf('/') + 1)];
            var ancestor = scopes.Any(s => (s + "/").StartsWith(directory, StringComparison.OrdinalIgnoreCase));
            var manifest = name.EndsWith(".calor-effects.json", StringComparison.Ordinal);
            if (!entry.IsRegular)
                violations.Add(new(path, "indirect-input"));
            if (!inputs.Add(path) || path.Split('/').Any(part => part.EndsWith(' ') || part.EndsWith('.'))
                || scopes.Any(s => path.StartsWith(s + "/", StringComparison.OrdinalIgnoreCase) && !InScope(path, s)))
                violations.Add(new(path, "ambiguous-path"));
            if (ancestor && (Path.GetExtension(name) is ".props" or ".targets" or ".rsp" or ".tasks" or ".user"
                || name is "global.json" or "nuget.config" or "msbuild.rsp"))
                violations.Add(new(path, "unsupported-build-input"));
            if (manifest && !path.EndsWith(".calor-effects.json", StringComparison.Ordinal))
                violations.Add(new(path, "ambiguous-path"));
        }
        foreach (var path in projects)
            if (tree[path].IsRegular)
                CheckProject(path, read(tree[path]), violations);
        CheckManifests(tree, read, pins, violations);
    }

    // Recognize only the packaged consumer shape. Never expand MSBuild expressions or follow imports.
    private static void CheckProject(string path, byte[] bytes, List<Finding> violations)
    {
        using var reader = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var root = XElement.Load(reader);
        var sdk = "Microsoft.NET.Sdk;Calor.Sdk/" + Init.EmbeddedResourceHelper.GetVersion();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (root.Name != "Project" || root.Attributes().Count() != 1 || (string?)root.Attribute("Sdk") != sdk
            || root.Elements().Any(g => g.Name != "PropertyGroup" || g.HasAttributes)
            || root.Elements().Prepend(root).Any(e => e.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value))))
            violations.Add(new(path, "unsupported-project"));
        foreach (var property in root.Elements().Elements())
        {
            var name = property.Name.ToString();
            var value = property.Value;
            var reason = name switch
            {
                "TargetFramework" when value == "net10.0" => null,
                "ImplicitUsings" or "Nullable" when value is "enable" or "disable" => null,
                "CalorVerify" when value is "true" or "false" => null,
                "CalorEnforceEffects" when value == "false" => "enforcement-disabled",
                "CalorPermissiveEffects" when value == "true" => "permissive-effects",
                "CalorEnforceEffects" or "CalorTypeCheck" when value == "true" => null,
                "CalorPermissiveEffects" or "CalorTranspileOnly" when value == "false" => null,
                _ => "unsupported-project"
            };
            if (!seen.Add(name) || property.HasAttributes || property.HasElements
                || property.Nodes().Any(n => n.GetType() != typeof(XText)))
                reason = "unsupported-project";
            if (reason != null) violations.Add(new(path, reason));
        }
        if (!seen.Contains("TargetFramework")) violations.Add(new(path, "unsupported-project"));
    }

    private static void CheckManifests(Dictionary<string, Entry> tree, Func<Entry, byte[]> read,
        Dictionary<string, string> pins, List<Finding> violations)
    {
        var loader = new ManifestLoader(false);
        var resolver = new EffectResolver(loader);
        resolver.Initialize();
        var types = loader.LoadedManifests.SelectMany(m => m.Manifest.Mappings)
            .Select(m => EffectResolverKey.NormalizeDeclaringType(m.Type)).ToHashSet(StringComparer.Ordinal);
        if (loader.LoadErrors.Count != 0 || types.Count == 0)
            throw new InvalidDataException("Built-in manifests unavailable.");

        var remaining = pins.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var file in UserManifests())
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Indirect user manifest.");
            Inspect("user:" + Path.GetFileName(file), File.ReadAllBytes(file));
        }
        // Check the union of possible solution/project catalogs. Add-only entries cannot depend on order.
        foreach (var path in tree.Keys.Where(p => p.EndsWith(".calor-effects.json", StringComparison.OrdinalIgnoreCase))
                     .Order(StringComparer.Ordinal))
        {
            if (tree[path].IsRegular) Inspect("repo:" + path, read(tree[path]));
            else remaining.Remove("repo:" + path);
        }
        foreach (var missing in remaining.Order(StringComparer.Ordinal))
            violations.Add(new(missing, "manifest-missing"));

        void Inspect(string path, byte[] bytes)
        {
            if (!remaining.Remove(path)) violations.Add(new(path, "manifest-unpinned"));
            else if (pins[path] != DigestBytes(bytes)) violations.Add(new(path, "manifest-digest"));
            using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true));
            var external = new ManifestLoader(false);
            var manifest = external.LoadFromJson(reader.ReadToEnd(), path);
            if (manifest?.Mappings == null || manifest.NamespaceDefaults == null
                || manifest.Mappings.Any(m => m == null || string.IsNullOrWhiteSpace(EffectResolverKey.NormalizeDeclaringType(m.Type))
                    || new[] { m.Methods, m.Getters, m.Setters, m.Fields, m.Constructors }
                        .Any(entries => entries?.Values.Any(v => v == null) == true))
                || external.ValidateManifests().Count != 0)
            {
                violations.Add(new(path, "manifest-invalid"));
                return;
            }
            if (manifest.NamespaceDefaults.Count != 0) violations.Add(new(path, "manifest-namespace"));
            foreach (var mapping in manifest.Mappings)
            {
                var type = EffectResolverKey.NormalizeDeclaringType(mapping.Type);
                if (!types.Add(type) || resolver.ResolveFromNamespaceDefaults(type) != null)
                    violations.Add(new(path, "manifest-override"));
            }
        }
    }

    private static string[] UserManifests()
    {
        var directory = ManifestLoader.GetUserManifestsDirectory()
            ?? throw new InvalidDataException("Cannot resolve user manifest directory.");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(directory); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || !attributes.HasFlag(FileAttributes.Directory))
            throw new InvalidDataException("Expected a direct user manifest directory.");
        return Directory.GetFiles(directory, "*.calor-effects.json", SearchOption.TopDirectoryOnly)
            .Order(StringComparer.Ordinal).ToArray();
    }

    private static string Hash<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static Dictionary<(string Id, string Kind), string> Extract(
        string file, string source, DeclarationIdentityStore.State state, Action<string>? violation)
    {
        if (source.Contains('\0')) throw new InvalidDataException($"Unexpected NUL in {file}.");
        var diagnostics = new DiagnosticBag();
        var tokens = new Lexer(source, diagnostics).TokenizeAllForParser();
        if (diagnostics.HasErrors)
            throw new InvalidDataException($"Cannot tokenize {file}.");
        var module = new Parser(tokens, diagnostics).Parse();
        if (diagnostics.HasErrors) throw new InvalidDataException($"Cannot parse {file}: {diagnostics.Errors.First().Message}");
        var preserved = tokens.Any(t => t.Value is RawCSharpFrame || t.Kind is TokenKind.RawCSharp
            or TokenKind.CSharpInterop or TokenKind.RawCSharpExpression);
        if (violation != null)
        {
            var hasExtern = false;
            InspectSource(module, ref preserved, ref hasExtern);
            if (preserved) violation("preserved-csharp");
            if (hasExtern) violation("extern");
        }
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
            if (tokens.ElementAtOrDefault(LowerBound(node.Span.Start)) is { } first
                && first.Span.Start == node.Span.Start && CoverageExempt(first))
                result.Add((id, "verification-coverage"), Hash("exempt"));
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
                    if (preserved)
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
