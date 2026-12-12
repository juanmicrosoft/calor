using System.Text.Json.Nodes;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Effects.Manifests;
using Xunit;

namespace Calor.Enforcement.Tests;

/// <summary>
/// #1731: the exact-entry split in the <c>System.Convert</c> pattern
/// (<see cref="ConvertUserCodeEffectTests"/>). Each overload shown to run no culture, provider,
/// override or user-delegate code has its own exact pure entry in
/// <c>bcl-system.calor-effects.json</c>. The remaining members keep the name, wildcard or type
/// default entry that the 0.32 window record lists as an assumption (outcome (c)), so today's
/// programs keep compiling.
///
/// <para>With the shipped manifest every row resolves pure, as before. To show that the exact
/// entries carry the proof on their own, the tests also load the shipped mapping with each
/// assumption withdrawn: name entries, the wildcard and the type default become
/// <c>["unknown"]</c>, and nothing else changes. Exact entries must still answer pure (an exact
/// entry wins over the name entry, which wins over <c>"*"</c>); the assumed members must not.</para>
/// </summary>
public class ExactBclEntryTests
{
    private const string BuiltInResource = "Calor.Compiler.Manifests.bcl-system.calor-effects.json";

    public static TheoryData<string, string, string[]?, EffectMemberKind, bool> Members => new()
    {
        // System.String: ordinal or invariant, and no throw path.
        { "System.String", "IsNullOrEmpty", ["System.String"], EffectMemberKind.Method, true },
        { "System.String", "IsNullOrWhiteSpace", ["System.String"], EffectMemberKind.Method, true },
        { "System.String", "ToUpperInvariant", [], EffectMemberKind.Method, true },
        { "System.String", "ToLowerInvariant", [], EffectMemberKind.Method, true },
        { "System.String", "ToString", [], EffectMemberKind.Method, true },
        { "System.String", "Trim", [], EffectMemberKind.Method, true },
        { "System.String", "Equals", ["System.String"], EffectMemberKind.Method, true },
        { "System.String", "Equals", ["System.String", "System.String"], EffectMemberKind.Method, true },
        { "System.String", "CompareOrdinal", ["System.String", "System.String"], EffectMemberKind.Method, true },
        { "System.String", "Contains", ["System.Char"], EffectMemberKind.Method, true },
        { "System.String", "IndexOf", ["System.Char"], EffectMemberKind.Method, true },
        { "System.String", "StartsWith", ["System.Char"], EffectMemberKind.Method, true },
        { "System.String", "EndsWith", ["System.Char"], EffectMemberKind.Method, true },
        { "System.String", "Length", null, EffectMemberKind.Getter, true },
        // System.String: culture, provider, override or exception-resource reach stays assumed.
        { "System.String", "ToUpper", [], EffectMemberKind.Method, false },
        { "System.String", "ToLower", ["System.Globalization.CultureInfo"], EffectMemberKind.Method, false },
        { "System.String", "StartsWith", ["System.String"], EffectMemberKind.Method, false },
        { "System.String", "IndexOf", ["System.String"], EffectMemberKind.Method, false },
        { "System.String", "CompareTo", ["System.String"], EffectMemberKind.Method, false },
        { "System.String", "Format", ["System.String", "System.Object"], EffectMemberKind.Method, false },
        { "System.String", "Concat", ["System.Object", "System.Object"], EffectMemberKind.Method, false },
        { "System.String", "Substring", ["System.Int32"], EffectMemberKind.Method, false },
        { "System.String", "Equals", ["System.String", "System.StringComparison"], EffectMemberKind.Method, false },
        // Numeric and bool: value comparison and hashing; bool formatting returns a literal and
        // never calls the provider.
        { "System.Int32", "Equals", ["System.Int32"], EffectMemberKind.Method, true },
        { "System.Int32", "CompareTo", ["System.Int32"], EffectMemberKind.Method, true },
        { "System.Int32", "GetHashCode", [], EffectMemberKind.Method, true },
        { "System.Int64", "Equals", ["System.Int64"], EffectMemberKind.Method, true },
        { "System.Int64", "CompareTo", ["System.Int64"], EffectMemberKind.Method, true },
        { "System.Int64", "GetHashCode", [], EffectMemberKind.Method, true },
        { "System.Double", "Equals", ["System.Double"], EffectMemberKind.Method, true },
        { "System.Double", "CompareTo", ["System.Double"], EffectMemberKind.Method, true },
        { "System.Double", "GetHashCode", [], EffectMemberKind.Method, true },
        { "System.Boolean", "ToString", [], EffectMemberKind.Method, true },
        { "System.Boolean", "ToString", ["System.IFormatProvider"], EffectMemberKind.Method, true },
        { "System.Boolean", "Equals", ["System.Boolean"], EffectMemberKind.Method, true },
        { "System.Boolean", "CompareTo", ["System.Boolean"], EffectMemberKind.Method, true },
        { "System.Boolean", "GetHashCode", [], EffectMemberKind.Method, true },
        // Numeric formatting and parsing read the culture or call the provider; bool parsing
        // reads the UI culture on its exception path.
        { "System.Int32", "ToString", [], EffectMemberKind.Method, false },
        { "System.Int32", "ToString", ["System.IFormatProvider"], EffectMemberKind.Method, false },
        { "System.Int32", "Parse", ["System.String"], EffectMemberKind.Method, false },
        { "System.Int64", "ToString", [], EffectMemberKind.Method, false },
        { "System.Double", "ToString", [], EffectMemberKind.Method, false },
        { "System.Double", "Parse", ["System.String"], EffectMemberKind.Method, false },
        { "System.Boolean", "Parse", ["System.String"], EffectMemberKind.Method, false },
        { "System.Boolean", "TryParse", ["System.String"], EffectMemberKind.Method, false },
        // Enumerable.Empty takes no argument, runs no callback and has no throw path.
        { "System.Linq.Enumerable", "Empty", [], EffectMemberKind.Method, true },
        // The other operators run the source's enumerator, a comparer or an element override, or
        // throw on a null source (the exception message reads the UI culture). AsEnumerable runs
        // nothing, but an exact entry cannot spell its generic parameter type, so it stays assumed.
        { "System.Linq.Enumerable", "Where", ["System.Collections.Generic.IEnumerable`1", "System.Func`2"], EffectMemberKind.Method, false },
        { "System.Linq.Enumerable", "Select", ["System.Collections.Generic.IEnumerable`1", "System.Func`2"], EffectMemberKind.Method, false },
        { "System.Linq.Enumerable", "Distinct", ["System.Collections.Generic.IEnumerable`1"], EffectMemberKind.Method, false },
        { "System.Linq.Enumerable", "AsEnumerable", ["System.Collections.Generic.IEnumerable`1"], EffectMemberKind.Method, false },
        { "System.Linq.Enumerable", "Range", ["System.Int32", "System.Int32"], EffectMemberKind.Method, false },
        // Object: GetType and ReferenceEquals are non-virtual and compare or return identity.
        { "System.Object", "GetType", [], EffectMemberKind.Method, true },
        { "System.Object", "ReferenceEquals", ["System.Object", "System.Object"], EffectMemberKind.Method, true },
        // Equals and GetHashCode dispatch to the runtime type's override; no overload is exact.
        { "System.Object", "Equals", ["System.Object"], EffectMemberKind.Method, false },
        { "System.Object", "Equals", ["System.Object", "System.Object"], EffectMemberKind.Method, false },
        { "System.Object", "GetHashCode", [], EffectMemberKind.Method, false },
        // Nullable<T>: reads and copies of the flag and the stored value.
        { "System.Nullable`1", "HasValue", null, EffectMemberKind.Getter, true },
        { "System.Nullable`1", "GetValueOrDefault", [], EffectMemberKind.Method, true },
        { "System.Nullable`1", "GetValueOrDefault", ["System.Int32"], EffectMemberKind.Method, true },
        { "System.Nullable`1", "GetValueOrDefault", ["System.Int64"], EffectMemberKind.Method, true },
        { "System.Nullable`1", "GetValueOrDefault", ["System.Double"], EffectMemberKind.Method, true },
        { "System.Nullable`1", "GetValueOrDefault", ["System.Boolean"], EffectMemberKind.Method, true },
        { "System.Nullable`1", ".ctor", ["System.Int32"], EffectMemberKind.Constructor, true },
        { "System.Nullable`1", ".ctor", ["System.Int64"], EffectMemberKind.Constructor, true },
        { "System.Nullable`1", ".ctor", ["System.Double"], EffectMemberKind.Constructor, true },
        { "System.Nullable`1", ".ctor", ["System.Boolean"], EffectMemberKind.Constructor, true },
        // Value throws when empty; ToString, Equals and GetHashCode forward to the stored value.
        { "System.Nullable`1", "Value", null, EffectMemberKind.Getter, false },
        { "System.Nullable`1", "ToString", [], EffectMemberKind.Method, false },
        { "System.Nullable`1", "Equals", ["System.Object"], EffectMemberKind.Method, false },
        { "System.Nullable`1", "GetHashCode", [], EffectMemberKind.Method, false },
    };

    [Theory]
    [MemberData(nameof(Members))]
    public void ShippedManifest_KeepsEveryListedMemberPure(
        string type, string member, string[]? parameters, EffectMemberKind kind, bool exact)
    {
        _ = exact;
        var resolution = BuiltInResolver().Resolve(EffectResolverKey.FromStrings(type, member, parameters, kind));
        Assert.Equal(EffectResolutionStatus.PureExplicit, resolution.Status);
        Assert.Equal($"embedded:{BuiltInResource}", resolution.Source);
    }

    [Theory]
    [MemberData(nameof(Members))]
    public void AssumptionWithdrawn_ExactEntryBeatsNameEntryWhichBeatsWildcard(
        string type, string member, string[]? parameters, EffectMemberKind kind, bool exact)
    {
        var resolution = WithdrawnResolver(type).Resolve(EffectResolverKey.FromStrings(type, member, parameters, kind));
        Assert.Equal(exact ? EffectResolutionStatus.PureExplicit : EffectResolutionStatus.Resolved,
            resolution.Status);
        Assert.Equal(!exact, resolution.Effects.IsUnknown);
    }

    // Done when, second bullet: these stay accepted in a pure function.
    [Theory]
    [InlineData("int:n", "string", "n.ToString()")]
    [InlineData("int:n", "string", "\"${n}\"")]
    [InlineData("string:s", "string", "s.Trim()")]
    [InlineData("string:s", "bool", "s.StartsWith('a')")]
    public void DoneWhenProbes_CompileInAPureFunction(string parameters, string returnType, string expression)
    {
        var result = TestHarness.Compile(
            "module ExactEntryProbe\n"
            + $"  func Probe public ({parameters}) → {returnType}\n"
            + "    !\n"
            + $"    return {expression}\n");
        Assert.False(result.HasErrors,
            string.Join("\n", result.Diagnostics.Errors.Select(d => $"{d.Code}: {d.Message}")));
        TestHarness.AssertNoDiagnostic(result.Diagnostics, DiagnosticCode.ForbiddenEffect);
    }

    [Fact]
    public void DoneWhenProbes_LinqWhereAndSelectWithPureLambdasCompileInAPureFunction()
    {
        var result = TestHarness.Compile("""
            module ExactEntryLinq
              using System.Linq
              using System.Collections.Generic

              func Probe public (List<int>:items) → List<int>
                !
                let keep = (int:x) => x > 0
                let twice = (int:x) => x * 2
                return items.Where(keep).Select(twice).ToList()
            """);
        Assert.False(result.HasErrors,
            string.Join("\n", result.Diagnostics.Errors.Select(d => $"{d.Code}: {d.Message}")));
        TestHarness.AssertNoDiagnostic(result.Diagnostics, DiagnosticCode.ForbiddenEffect);
    }

    private static EffectResolver BuiltInResolver()
    {
        var resolver = new EffectResolver(new ManifestLoader(loadUserLevelManifests: false));
        resolver.Initialize();
        return resolver;
    }

    /// <summary>
    /// The shipped mapping for <paramref name="type"/>, loaded as a project manifest with every
    /// assumption withdrawn: name-only method entries, <c>"*"</c> and the type default become
    /// <c>["unknown"]</c>. Exact signatures, accessors, fields and constructors are kept as
    /// shipped. A project mapping replaces the built-in mapping for the same type.
    /// </summary>
    private static EffectResolver WithdrawnResolver(string type)
    {
        using var stream = typeof(EffectResolver).Assembly.GetManifestResourceStream(BuiltInResource);
        Assert.NotNull(stream);
        var shipped = JsonNode.Parse(stream)!;
        var mapping = Assert.Single(shipped["mappings"]!.AsArray(),
            entry => (string?)entry!["type"] == type)!.DeepClone().AsObject();
        if (mapping["defaultEffects"] is not null)
            mapping["defaultEffects"] = new JsonArray("unknown");
        if (mapping["methods"] is JsonObject methods)
            foreach (var name in methods.Select(entry => entry.Key).Where(key => !key.Contains('(')).ToArray())
                methods[name] = new JsonArray("unknown");

        var directory = Directory.CreateTempSubdirectory("calor-1731-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, ".calor-effects.json"),
                new JsonObject { ["version"] = "1.0", ["mappings"] = new JsonArray(mapping) }.ToJsonString());
            var loader = new ManifestLoader(loadUserLevelManifests: false);
            var resolver = new EffectResolver(loader);
            resolver.Initialize(directory.FullName);
            Assert.Empty(resolver.LoadErrors);
            return resolver;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
