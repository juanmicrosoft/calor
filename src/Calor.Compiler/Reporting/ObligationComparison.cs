using System.Security.Cryptography;
using System.Text.Json;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Ids;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Reporting;

internal static class ObligationComparison
{
    internal const string PolicyPath = ".calor/obligations.json";
    internal sealed record Policy(string[] ProtectedPaths, string? ApprovalPublicKey, string TrustRoots = "unlocked");
    internal sealed record Entry(string Mode, string Oid);
    internal sealed record Finding(string Path, string Reason, string? DeclarationId = null,
        string? Before = null, string? After = null);

    internal static List<Finding> Compare(Dictionary<string, Entry> before, Dictionary<string, Entry> after,
        Func<Entry, string> read, Policy policy)
    {
        if (policy.TrustRoots != "unlocked" || policy.ProtectedPaths is not { Length: > 0 }
            || policy.ProtectedPaths.Any(p => string.IsNullOrWhiteSpace(p) || p.Contains('\\')
                || p.Contains('*') || p.TrimEnd('/').Split('/').Any(s => s is "" or "." or "..")))
            throw new InvalidDataException("Expected unlocked trust roots and literal repository-relative protected paths.");

        var findings = new List<Finding>();
        var states = new Dictionary<(Entry, string), DeclarationIdentityStore.State>();
        foreach (var path in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var old = before.GetValueOrDefault(path);
            var current = after.GetValueOrDefault(path);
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
                    if (tokens.Any(t => t.Value is RawCSharpFrame || t.Kind is TokenKind.RawCSharp
                        or TokenKind.CSharpInterop or TokenKind.RawCSharpExpression))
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
