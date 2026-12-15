using System.Text.Json;
using System.Xml.Linq;
using Calor.Compiler.Binding.Metadata;
using Calor.Compiler.Effects;
using Calor.Compiler.Effects.Manifests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using Xunit.Abstractions;

namespace Calor.Enforcement.Tests;

public sealed class BclAdditionsTests(ITestOutputHelper output)
{
    private const string Before = "10.0.16";
    private const string After = "11.0.1";
    private static readonly string[] Families =
    [
        "System.IO", "System.Net", "System.Security.Cryptography",
        "System.Collections", "System.Text", "System.Threading"
    ];

    [Fact]
    public void EveryAdditionHasAReviewedDecision()
    {
        var loader = new ManifestLoader(loadUserLevelManifests: false);
        var resolver = new EffectResolver(loader);
        resolver.Initialize();
        Assert.Empty(resolver.LoadErrors);
        var routes = RouteProbe(loader);
        var baseline = Surface(Before).Select(member => member.GetDocumentationCommentId()!).ToHashSet(StringComparer.Ordinal);
        var additions = Surface(After).Where(member => !baseline.Contains(member.GetDocumentationCommentId()!))
            .ToDictionary(member => member.GetDocumentationCommentId()!, member => Classify(member, resolver, routes), StringComparer.Ordinal);
        Assert.NotEmpty(additions);
        var header = $"# Microsoft.NETCore.App.Ref {Before} -> {After}; including descendants: {string.Join(", ", Families)}";
        var rows = additions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}\t{pair.Value}");
        if (Environment.GetEnvironmentVariable("CALOR_PRINT_BCL_DIFF") == "1")
            File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "bcl-diff.tsv"), rows.Prepend(header));

        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../eng/bcl-additions-net11.tsv");
        var lines = File.ReadAllLines(path);
        Assert.Equal(header, lines[0]);
        var decisions = lines.Skip(1).Select(line => line.Split('\t'))
            .ToDictionary(parts => parts[0], StringComparer.Ordinal);
        var removed = additions.Keys.Order(StringComparer.Ordinal).First(id => id.StartsWith("M:", StringComparison.Ordinal));
        var incomplete = new Dictionary<string, string[]>(decisions);
        Assert.True(incomplete.Remove(removed), $"Missing decision: {removed}");
        Assert.Contains($"Missing decision: {removed}", Errors(incomplete));
        output.WriteLine($"Self-test: rejected missing decision for {removed}");
        Assert.Empty(Errors(decisions));
        output.WriteLine($"{header}: {additions.Count} reviewed additions");

        IEnumerable<string> Errors(Dictionary<string, string[]> entries)
        {
            foreach (var (id, expected) in additions)
            {
                if (!entries.TryGetValue(id, out var parts))
                    yield return $"Missing decision: {id}";
                else if (parts.Length != 3 || parts[1] != expected || string.IsNullOrWhiteSpace(parts[2]))
                    yield return $"Expected {id} ({expected}) and a review reason";
            }
            foreach (var extra in entries.Keys.Except(additions.Keys))
                yield return $"Not an addition: {extra}";
        }
    }

    // Compare declared public APIs, not inherited copies or XML documentation coverage.
    // Properties and events are represented by their independently callable accessors.
    private static IEnumerable<ISymbol> Surface(string version)
    {
        var root = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "bcl-pack-root.txt")).Trim();
        var pack = Path.Combine(root, version);
        var references = XDocument.Load(Path.Combine(pack, "data", "FrameworkList.xml"))
            .Descendants("File").Where(file => (string?)file.Attribute("Type") == "Managed")
            .Select(file => MetadataReference.CreateFromFile(Path.Combine(pack, file.Attribute("Path")!.Value)))
            .ToArray();
        Assert.NotEmpty(references);
        var compilation = CSharpCompilation.Create("Surface", references: references);
        return Visit(compilation.GlobalNamespace);

        static IEnumerable<ISymbol> Visit(INamespaceOrTypeSymbol container)
        {
            foreach (var member in container.GetMembers())
            {
                if (member is INamespaceSymbol ns)
                {
                    foreach (var row in Visit(ns))
                        yield return row;
                    continue;
                }
                if (member.DeclaredAccessibility != Accessibility.Public || member.IsImplicitlyDeclared)
                    continue;
                if (member is INamedTypeSymbol type)
                {
                    var name = type.ContainingNamespace.ToDisplayString();
                    if (!Families.Any(root => name == root || name.StartsWith(root + ".", StringComparison.Ordinal)))
                        continue;
                    yield return type;
                    foreach (var row in Visit(type))
                        yield return row;
                    continue;
                }
                if (member is IMethodSymbol or IFieldSymbol)
                    yield return member;
            }
        }
    }

    // The resolver exposes the winning file, not the layer. Replay the same keys
    // against labeled copies so signature, wildcard and member-kind matching stay
    // in the production resolver. These labels are never used as API effects.
    private static EffectResolver RouteProbe(ManifestLoader loader)
    {
        var probe = new ManifestLoader(loadUserLevelManifests: false);
        foreach (var (manifest, source) in loader.LoadedManifests)
        {
            var copy = probe.LoadFromJson(JsonSerializer.Serialize(manifest), source.FilePath)!;
            foreach (var mapping in copy.Mappings)
            {
                foreach (var entries in new[] { mapping.Methods, mapping.Getters, mapping.Setters, mapping.Fields, mapping.Constructors })
                    if (entries != null)
                        foreach (var name in entries.Keys.ToArray())
                            entries[name] = name == "*" ? ["mut"] : ["cw"];
                if (mapping.DefaultEffects != null)
                    mapping.DefaultEffects = ["fs:r"];
            }
            foreach (var ns in copy.NamespaceDefaults.Keys.ToArray())
                copy.NamespaceDefaults[ns] = ["net:r"];
        }
        var resolver = new EffectResolver(probe);
        resolver.Initialize();
        Assert.Empty(resolver.LoadErrors);
        return resolver;
    }

    private static string Classify(ISymbol member, EffectResolver resolver, EffectResolver routes)
    {
        if (member is INamedTypeSymbol)
            return "unknown (type)";
        var method = member as IMethodSymbol;
        var kind = method?.MethodKind switch
        {
            null => EffectMemberKind.Field,
            MethodKind.Constructor => EffectMemberKind.Constructor,
            MethodKind.PropertyGet => EffectMemberKind.Getter,
            MethodKind.PropertySet => EffectMemberKind.Setter,
            _ => EffectMemberKind.Method
        };
        var key = EffectResolverKey.FromBoundReceiver(
            MetadataBinderResult.ToBoundType(member.ContainingType),
            method?.AssociatedSymbol is IPropertySymbol property ? property.MetadataName : member.MetadataName,
            method?.Parameters.Select(p => p.Type.ToDisplayString()).ToArray(), kind);
        var actual = resolver.Resolve(key);
        var probe = routes.Resolve(key);
        Assert.Equal(actual.Source, probe.Source);
        if (actual.Status == EffectResolutionStatus.Unknown)
            return "unknown";
        var route = probe.Effects.ToDisplayString() switch
        {
            "cw" => "member",
            "mut" => "wildcard " + key.DeclaringType,
            "fs:r" => "defaultEffects " + key.DeclaringType,
            "net:r" => "namespace " + key.DeclaringType[..key.DeclaringType.LastIndexOf('.')],
            var other => throw new InvalidOperationException($"Unexpected route for {key}: {other}")
        };
        return $"{route}: {actual.Effects}";
    }
}
