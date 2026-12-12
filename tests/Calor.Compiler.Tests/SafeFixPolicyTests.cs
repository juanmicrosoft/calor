using System.Text.Json;
using System.Text.RegularExpressions;
using Calor.Compiler.Analysis;
using Calor.Compiler.Analysis.BugPatterns;
using Calor.Compiler.Analysis.ContractInference;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Mcp.Tools;
using Calor.Compiler.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1801: no automatic path applies an effect-row or contract edit. A fix is applied
/// without review only when it is marked safe, so the set of sites that mark one safe is
/// pinned here, and each effect-row and contract fix is shown to stay unapplied.
/// </summary>
public sealed class SafeFixPolicyTests
{
    private const string Rule =
        "A fix that adds, removes or changes an effect row (a '!' line), a parameter refinement "
        + "('| (...)') or a postcondition (a '=>' line) is never marked safe. Add any other new "
        + "safe site to SafeSites with a note of what it edits.";

    /// <summary>Every SuggestedFix creation whose isSafeToApply is not absent or false.</summary>
    private static readonly Dictionary<string, string> SafeSites = new(StringComparer.Ordinal)
    {
        ["Parsing/Parser.cs:BuildLegacyCloserRemovalFix:true"] =
            "Calor0830: deletes a legacy closer line",
        ["Parsing/Lexer.cs:PostProcessIndent:!sawMixedIndent && !sawSpaceIndent"] =
            "Calor0008: expands tab indentation to spaces",
        ["Parsing/Lexer.cs:PostProcessIndent:!sawMixedIndent && tabIndentEdits.Count == 0"] =
            "Calor0009: normalises indentation width",
        ["Formatting/CalorFormatter.cs:DiagnoseTrailingWhitespace:true"] =
            "Calor1300: deletes trailing whitespace",
        ["Formatting/CalorFormatter.cs:DiagnoseCanonicalUsage:true"] =
            "Calor1305: merges two literal return branches",
        ["Parsing/Parser.cs:ReportKeywordAsName:safe"] =
            "Calor0100 (#1790): inserts '@' before a keyword used as a name, safe only before '=', ',' or ')'",
        ["Parsing/Parser.cs:ReportWrongHeaderWord:safe"] =
            "Calor0107 (#1790): replaces one short or mis-cased visibility or modifier word in a header",
        ["Parsing/Parser.cs:TryReportLeadingModifiers:safe"] =
            "Calor0100 (#1790): moves C# leading modifiers after a func, class, record or module name",
    };

    internal static IEnumerable<string> CollectSafeFlaggedSites(string relativePath, string text)
    {
        var root = CSharpSyntaxTree.ParseText(text).GetRoot();
        foreach (var creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            var arguments = creation.ArgumentList?.Arguments;
            if (arguments is not { } list)
                continue;
            ArgumentSyntax? flag;
            if (creation is ObjectCreationExpressionSyntax { Type: var type }
                && type.ToString().Split('.').Last() == "SuggestedFix")
            {
                flag = list.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == "isSafeToApply")
                    ?? (list.Count >= 3 && list[2].NameColon is null ? list[2] : null);
            }
            else
            {
                flag = list.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == "isSafeToApply");
            }

            if (flag is null || flag.Expression.IsKind(SyntaxKind.FalseLiteralExpression))
                continue;
            var member = creation.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault() switch
            {
                MethodDeclarationSyntax method => method.Identifier.Text,
                ConstructorDeclarationSyntax constructor => constructor.Identifier.Text,
                _ => creation.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault()?.ToString().Split('(')[0] ?? "?",
            };
            yield return $"{relativePath}:{member}:{flag.Expression}";
        }
    }

    [Fact]
    public void EverySafeFixSite_IsListedAndTouchesNoEffectRowOrContract()
    {
        var compilerRoot = Path.Combine(RepoRoot(), "src");
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(compilerRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(compilerRoot, file).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
                continue;
            if (relative.StartsWith("Calor.Compiler/", StringComparison.Ordinal))
                relative = relative["Calor.Compiler/".Length..];
            found.AddRange(CollectSafeFlaggedSites(relative, File.ReadAllText(file)));
        }

        var unexpected = found.Where(site => !SafeSites.ContainsKey(site)).ToList();
        var missing = SafeSites.Keys.Where(site => !found.Contains(site)).ToList();
        Assert.True(unexpected.Count == 0 && missing.Count == 0,
            $"{Rule}\nUnlisted safe sites: {string.Join("; ", unexpected)}\nListed but not found: {string.Join("; ", missing)}");
    }

    [Fact]
    public void Collector_FindsANewSafeSite()
    {
        const string snippet = """
            class Probe
            {
                SuggestedFix Named() => new SuggestedFix("x", edit, isSafeToApply: true);
                SuggestedFix Positional() => new Calor.Compiler.Diagnostics.SuggestedFix("x", edit, flag);
                SuggestedFix TargetTyped() => new("x", edit, isSafeToApply: ok);
                SuggestedFix Unsafe() => new SuggestedFix("x", edit, isSafeToApply: false);
                SuggestedFix Default() => new SuggestedFix("x", edit);
            }
            """;
        Assert.Equal<IEnumerable<string>>(
            ["Probe.cs:Named:true", "Probe.cs:Positional:flag", "Probe.cs:TargetTyped:ok"],
            CollectSafeFlaggedSites("Probe.cs", snippet).ToList());
    }

    [Fact]
    public void Calor0410_ExtendRowFix_IsOfferedButNeverApplied()
    {
        var source = "module Native\n  func Echo public (int:value) → int\n    ! alloc\n"
            + "    System.Console.Write(\"effect\")\n    return value\n";
        var compiled = Program.Compile(source, "native.calr");
        var diagnostic = Assert.Single(compiled.Diagnostics.DiagnosticsWithFixes,
            d => d.Code == DiagnosticCode.ForbiddenEffect);
        Assert.StartsWith("Add ", diagnostic.Fix.Description, StringComparison.Ordinal);
        Assert.False(diagnostic.Fix.IsSafeToApply);
        AssertRepairLeavesSourceUnchanged(source, new CompilationOptions());
    }

    [Fact]
    public void Calor0410_InsertRowFix_IsOfferedButNeverApplied()
    {
        // A public function with no row stops at Calor0124 in the parser, so the effect pass
        // never sees it through Program.Compile. Run the pass on the parsed module directly.
        const string source = "module Native\n  func Echo public (int:value) → int\n"
            + "    System.Console.Write(value)\n    return value\n";
        var module = Parse(source, out _);
        Assert.Null(module.Functions.Single().Effects);
        var diagnostics = new DiagnosticBag();
        new EffectEnforcementPass(diagnostics, UnknownCallPolicy.Strict).Enforce(module);
        var diagnostic = Assert.Single(diagnostics.DiagnosticsWithFixes,
            d => d.Code == DiagnosticCode.ForbiddenEffect);
        Assert.StartsWith("Add effect declaration", diagnostic.Fix.Description, StringComparison.Ordinal);
        AssertNeverAutomaticallyApplied(source, diagnostic);
    }

    [Theory]
    [InlineData("func Divide (int:a, int:b) → int\n    !\n    return a / b", "refinement")]
    [InlineData("func Same (int:a) → int\n    !\n    return a", "=> result == a")]
    [InlineData("func Square (int:a) → int\n    !\n    return a * a", "=> result >= 0")]
    public void Calor0928_InferredContractFixes_AreOfferedButNeverApplied(string function, string expected)
    {
        var source = "module Native\n  " + function + "\n";
        var module = Parse(source, out var parseDiagnostics);
        Assert.False(parseDiagnostics.HasErrors, string.Join("\n", parseDiagnostics));
        var bound = new Binder(new DiagnosticBag()).Bind(module);
        var diagnostics = new DiagnosticBag();
        new ContractInferencePass(diagnostics).Infer(module, bound);
        var diagnostic = Assert.Single(diagnostics.DiagnosticsWithFixes,
            d => d.Code == DiagnosticCode.InferredContract);
        Assert.Contains(expected, diagnostic.Fix.Description, StringComparison.Ordinal);
        AssertNeverAutomaticallyApplied(source, diagnostic);
    }

    [Fact]
    public void Calor0926_SuggestedRefinementFix_IsOfferedButNeverApplied()
    {
        const string source = "module Native\n  func Divide public (int:a, int:b) → int\n    !\n    return a / b\n";
        var options = new CompilationOptions
        {
            EnableVerificationAnalyses = true,
            VerificationAnalysisOptions = new VerificationAnalysisOptions
            {
                BugPatternOptions = new BugPatternOptions { ReportOnlyVerified = false },
            },
        };
        var compiled = Program.Compile(source, "native.calr", options);
        var diagnostic = Assert.Single(compiled.Diagnostics.DiagnosticsWithFixes,
            d => d.Code == DiagnosticCode.MissingPrecondition);
        Assert.Contains("b | (# != 0)", diagnostic.Fix.Description, StringComparison.Ordinal);
        AssertNeverAutomaticallyApplied(source, diagnostic);
        AssertRepairLeavesSourceUnchanged(source, options);
    }

    // The three sentences that told agents effect errors are fixed automatically, as they
    // read at bc80daeb (the calor_compile description and two workflow steps).
    [Theory]
    [InlineData("Compile Calor source code to C#. Auto-fixes parser, ID, and effect errors by default. Follow with calor_verify for contracts.")]
    [InlineData("Compile and auto-fix syntax/effect errors")]
    [InlineData("Auto-fix all high-confidence errors (parser, effects)")]
    public void AutoFixClaimDetector_FlagsTheRetiredSentences(string text)
        => Assert.True(ClaimsEffectAutoFix(text), text);

    [Fact]
    public void AgentText_DoesNotClaimEffectErrorsAreFixedAutomatically()
    {
        var texts = new List<string>();
        using (var reference = JsonDocument.Parse(File.ReadAllText(Path.Combine(
                   RepoRoot(), "src", "Calor.Compiler", "Resources", "Teaching", "reference.json"))))
            CollectWhy(reference.RootElement, texts);
        using (var workflows = JsonDocument.Parse(
                   Init.EmbeddedResourceHelper.ReadResource("Calor.Compiler.Resources.workflows.json")))
            CollectWhy(workflows.RootElement, texts);
        Assert.NotEmpty(texts);
        var tools = typeof(McpToolBase).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(McpToolBase).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null)
            .Select(type => (McpToolBase)Activator.CreateInstance(type)!)
            .ToList();
        Assert.Contains(tools, tool => tool.Name == "calor_compile");
        texts.AddRange(tools.Select(tool => tool.Description));

        Assert.Empty(texts.Where(ClaimsEffectAutoFix));
    }

    private static bool ClaimsEffectAutoFix(string text)
        => Regex.Split(text, @"(?<=[.;])\s+").Any(sentence =>
            Regex.IsMatch(sentence, @"\bauto-?fix", RegexOptions.IgnoreCase)
            && Regex.IsMatch(sentence, @"\beffect", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(sentence, @"\b(never|not|no)\b", RegexOptions.IgnoreCase));

    private static void CollectWhy(JsonElement element, List<string> texts)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name == "why" && property.Value.ValueKind == JsonValueKind.String)
                        texts.Add(property.Value.GetString()!);
                    else
                        CollectWhy(property.Value, texts);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectWhy(item, texts);
                break;
        }
    }

    private static void AssertNeverAutomaticallyApplied(string source, DiagnosticWithFix diagnostic)
    {
        Assert.NotEmpty(diagnostic.Fix.Edits);
        Assert.False(diagnostic.Fix.IsSafeToApply, diagnostic.Fix.Description);
        var applied = DiagnosticFixes.Apply(source, source, "native.calr", [diagnostic], out var count);
        Assert.Equal(source, applied);
        Assert.Equal(0, count);
    }

    private static void AssertRepairLeavesSourceUnchanged(string source, CompilationOptions options)
    {
        var repaired = DiagnosticFixes.Repair(source, "native.calr", options, out _, out var edits);
        Assert.Equal(source, repaired);
        Assert.Equal(0, edits);
    }

    private static ModuleNode Parse(string source, out DiagnosticBag diagnostics)
    {
        diagnostics = new DiagnosticBag();
        var tokens = new Lexer(source, diagnostics).TokenizeAllForParser();
        return new Parser(tokens, diagnostics).Parse();
    }

    private static string RepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
}
