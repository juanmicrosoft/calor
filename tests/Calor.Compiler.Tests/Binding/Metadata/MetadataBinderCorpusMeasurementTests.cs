using Calor.Compiler.Binding.Metadata;
using Calor.Compiler.CodeGen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Sdk;

namespace Calor.Compiler.Tests;

/// <summary>
/// v0.14 §S5 — resolved-fraction measurement over the three A-1.5.3-pinned
/// conversion subjects (MediatR <c>fb309026</c>, Serilog <c>0597ddfb</c>,
/// FluentValidation <c>71b3c60c</c>). Produces the per-subject and aggregate
/// numbers that §3.5.2's bar freezes at.
///
/// <para>Denominator: all invocations in each subject's source that target
/// a BCL type in <see cref="MetadataAllowedNamePrefixes"/>. Numerator:
/// invocations that <see cref="MetadataBinder"/> resolves back to the same
/// <see cref="IMethodSymbol"/> (by ToDisplayString match) that the corpus's
/// own SemanticModel identified.</para>
///
/// <para>Excluded from the denominator: (a) invocations whose target is in
/// the corpus itself or in a NuGet dependency outside our whitelist (Calor
/// programs will not bind against those), (b) invocations whose semantic
/// resolution failed in the corpus's own model (broken source).</para>
///
/// <para>Skipped when submodules are not initialized — the CI job's
/// <c>submodules: recursive</c> checkout ensures they are; local runs
/// without <c>git submodule update</c> get a
/// <see cref="SkipException"/>.</para>
/// </summary>
public class MetadataBinderCorpusMeasurementTests
{
    private static readonly string RepoRoot = CliTestHarness.FindRepoRoot();

    [SkippableFact]
    public void ResolvedFraction_OverPinnedCorpus_Measured()
    {
        // ImplicitUsings: the subject's own project setting (project context).
        // Serilog's Directory.Build.props enables the SDK implicit global usings
        // and its sources rely on them: most files have no `using System;`.
        // Without them most of Serilog's BCL calls did not bind in this model and
        // never became candidates, and `logEvent.Exception?` was Nullable<error
        // type>, so Roslyn's "truth" for `.ToString()`/`.GetType()` was
        // Nullable<T>.ToString / object.GetType. In 0.30 the binder answers those
        // two with System.Exception's members, which counted as
        // ResolvedButDifferentSymbol (1197 -> 1195). With the project's usings:
        // Serilog 110/113 -> 507/521, aggregate 1197/1248 -> 1594/1656 (96.26%),
        // and no different-symbol results. MediatR and FluentValidation do not
        // enable implicit usings and are unchanged.
        var subjects = new (string Name, string SubmodulePath, string SrcSubpath, bool ImplicitUsings)[]
        {
            ("MediatR",          "bench/corpus/MediatR",          "src", false),
            ("Serilog",          "bench/corpus/serilog",          "src", true),
            ("FluentValidation", "bench/corpus/FluentValidation", "src", false),
        };

        var perSubject = new List<CorpusSubjectResult>();
        using var ctx = MetadataContext.Create();
        var binder = new MetadataBinder(ctx);

        foreach (var subject in subjects)
        {
            var srcRoot = Path.Combine(RepoRoot, subject.SubmodulePath, subject.SrcSubpath);
            Skip.IfNot(Directory.Exists(srcRoot),
                $"Corpus submodule '{subject.Name}' not initialized at {srcRoot}. " +
                "Run `git submodule update --init --depth=1 " + subject.SubmodulePath + "` first.");

            var result = MeasureSubject(subject.Name, srcRoot, binder, subject.ImplicitUsings);
            perSubject.Add(result);
            Console.WriteLine(
                $"S5-corpus {subject.Name}: {result.ResolvedCount} / {result.CandidateCount} " +
                $"({(result.CandidateCount == 0 ? 0.0 : (double)result.ResolvedCount / result.CandidateCount * 100):F1}%)");
        }

        var totalResolved = perSubject.Sum(r => r.ResolvedCount);
        var totalCandidates = perSubject.Sum(r => r.CandidateCount);
        var aggregatePct = totalCandidates == 0 ? 0.0 : (double)totalResolved / totalCandidates * 100;

        Console.WriteLine($"S5-corpus aggregate: {totalResolved} / {totalCandidates} ({aggregatePct:F1}%)");
        Console.WriteLine($"Metadata-binding corpus resolved-fraction: {aggregatePct:F1}%");

        // §S5 ratchet — the committed ledger is the floor. Regenerate via
        // the CALOR_REGENERATE_S5_LEDGER=1 env var when landing intended
        // changes (S6+ improvements, corpus SHA bumps).
        var ledgerPath = Path.Combine(RepoRoot, "bench", "phase0-agent-native",
            "metadata-binding-corpus-ledger.json");
        var regenerate = string.Equals(
            Environment.GetEnvironmentVariable("CALOR_REGENERATE_S5_LEDGER"),
            "1", StringComparison.Ordinal);

        var net11 = Environment.Version.Major == 11;
        if (net11 && regenerate)
            throw new InvalidOperationException("Regenerate the S5 ledger only on its original .NET 10 runtime.");
        if (regenerate || (!net11 && !File.Exists(ledgerPath)))
        {
            var ledger = BuildLedger(perSubject, totalResolved, totalCandidates, aggregatePct);
            var opts = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(ledgerPath, System.Text.Json.JsonSerializer.Serialize(ledger, opts));
            Console.WriteLine($"S5-corpus ledger regenerated: {ledgerPath}");
        }
        else
        {
            // V-1 gap #35 fix: round-2 m4's anti-tautology pin. Strict
            // per-subject and aggregate equality against the committed
            // ledger — the current measurement (recomputed live) must match
            // the ledger's numbers exactly. Prevents a scenario where a PR
            // silently hardcodes a stale number in the ledger without a
            // corresponding measurement update.
            using var stream = File.OpenRead(ledgerPath);
            var committed = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(stream);

            var ledgerAggResolved = committed.GetProperty("aggregateResolved").GetInt32();
            var ledgerAggCandidates = committed.GetProperty("aggregateCandidates").GetInt32();
            // .NET 11 ships DependencyInjection.Abstractions in the shared framework.
            // Roslyn now binds 18 more MediatR calls (all but OfType resolve) and two
            // more FluentValidation Where calls. Nine expression-tree calls below
            // have distinct Roslyn symbols across the two reference sets on 11.
            Assert.Equal(ledgerAggResolved + (net11 ? 10 : 0), totalResolved);
            Assert.Equal(ledgerAggCandidates + (net11 ? 20 : 0), totalCandidates);

            var ledgerSubjects = committed.GetProperty("perSubject");
            for (var i = 0; i < perSubject.Count; i++)
            {
                var ledgerSubject = ledgerSubjects[i];
                var live = perSubject[i];
                Assert.Equal(ledgerSubject.GetProperty("subject").GetString(), live.SubjectName);
                var (resolvedDelta, candidateDelta) = (net11, live.SubjectName) switch
                {
                    (true, "MediatR") => (17, 18),
                    (true, "FluentValidation") => (2 - 9, 2),
                    _ => (0, 0)
                };
                Assert.Equal(ledgerSubject.GetProperty("resolvedCount").GetInt32() + resolvedDelta, live.ResolvedCount);
                Assert.Equal(ledgerSubject.GetProperty("candidateCount").GetInt32() + candidateDelta, live.CandidateCount);
            }
        }

        Assert.True(totalCandidates > 0,
            "S5 measurement produced zero candidates across all three subjects. " +
            "Submodules likely uninitialized or corpus source detection broke.");
    }

    private static object BuildLedger(
        List<CorpusSubjectResult> perSubject, int totalResolved, int totalCandidates, double aggregatePct) =>
        new
        {
            schemaVersion = 1,
            aggregateResolvedFraction = Math.Round(aggregatePct, 2),
            aggregateResolved = totalResolved,
            aggregateCandidates = totalCandidates,
            perSubject = perSubject.Select(r => new
            {
                subject = r.SubjectName,
                sha = r.SubjectSha,
                candidateCount = r.CandidateCount,
                resolvedCount = r.ResolvedCount,
                resolvedFraction = r.CandidateCount == 0
                    ? 0.0
                    : Math.Round((double)r.ResolvedCount / r.CandidateCount * 100, 2),
                unresolvedByClass = r.UnresolvedByClass,
                filesScanned = r.FilesScanned,
                filesSkipped = r.FilesSkipped,
            }).ToArray(),
        };

    private static CorpusSubjectResult MeasureSubject(
        string name, string srcRoot, MetadataBinder binder, bool implicitUsings)
    {
        var candidateCount = 0;
        var resolvedCount = 0;
        var expressionSymbolDifferences = 0;
        var unresolvedByClass = new Dictionary<string, int>();
        var filesScanned = 0;
        var filesSkipped = 0;

        // Build a Roslyn compilation for the corpus using the same TPA-derived
        // references as MetadataContext. Missing NuGet packages produce
        // per-invocation resolution failures which we categorize as
        // "corpus-side unresolved" and exclude from the denominator.
        var files = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToArray();

        var syntaxTrees = new List<SyntaxTree>();
        foreach (var file in files)
        {
            try
            {
                var source = File.ReadAllText(file);
                syntaxTrees.Add(CSharpSyntaxTree.ParseText(source, path: file));
                filesScanned++;
            }
            catch
            {
                filesSkipped++;
            }
        }

        var compilation = CSharpCompilation.Create(
            $"CorpusMeasurement_{name}",
            GeneratedCSharpCompiler.AddImplicitUsings(syntaxTrees, includeSystem: false, includeSdk: implicitUsings),
            GeneratedCSharpCompiler.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithNullableContextOptions(NullableContextOptions.Enable));

        foreach (var tree in syntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var invocations = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>();
            foreach (var invocation in invocations)
            {
                var info = model.GetSymbolInfo(invocation);
                if (info.Symbol is not IMethodSymbol target)
                {
                    continue;
                }

                var containingAssembly = target.ContainingAssembly?.Name;
                if (containingAssembly is null ||
                    !MetadataAllowedNamePrefixes.IsAllowed(containingAssembly))
                {
                    continue;
                }

                candidateCount++;

                // v0.17 R3 — MEASUREMENT CORRECTION. `GetSymbolInfo` hands back the
                // REDUCED form of an extension method: `items.Where(pred)` yields a
                // symbol whose ContainingType is `System.Linq.Enumerable` and whose
                // Parameters have had `this IEnumerable<T> source` REMOVED. Pairing
                // those two — the static class as receiver, the reduced parameter
                // list as arguments — asks the binder to find
                // `Enumerable.Where(Func<T,bool>)`, a one-argument overload that
                // does not exist and never did. Every such candidate was counted
                // and could not be resolved, whatever the binder did.
                //
                // 341 of the 431 unresolved candidates were this. See the note in
                // the ledger: the corrected question is asked of `ReducedFrom`,
                // which is the unreduced symbol Roslyn actually resolved, and the
                // numerator compares against THAT symbol rather than the reduced
                // one — comparing a two-parameter result to a one-parameter
                // definition would simply move the failure into the equality.
                var queried = target.ReducedFrom ?? target;

                var receiverType = queried.IsStatic || queried.IsExtensionMethod
                    ? queried.ContainingType
                    : ExtractReceiverType(invocation, model) ?? queried.ContainingType;

                if (receiverType is null) { Tally(unresolvedByClass, "NoReceiverType"); continue; }

                var argTypes = queried.Parameters.Select(p =>
                    new MetadataArgument(p.Type, p.RefKind)).ToArray();

                var result = binder.ResolveCall(receiverType, queried.Name, argTypes);
                if (result.IsResolved &&
                    SymbolEqualityComparer.Default.Equals(result.Symbol!.OriginalDefinition, queried.OriginalDefinition))
                {
                    resolvedCount++;
                }
                else if (result.IsResolved)
                {
                    // Keep the original symbol-equality metric. Independently require that
                    // the nine additional mismatches still select the very same PE methods.
                    if (queried.ContainingAssembly.Name == "System.Linq.Expressions")
                    {
                        Assert.Equal(queried.ContainingAssembly.Identity, result.Symbol!.ContainingAssembly.Identity);
                        Assert.Equal(queried.OriginalDefinition.MetadataToken, result.Symbol.OriginalDefinition.MetadataToken);
                        expressionSymbolDifferences++;
                    }
                    Tally(unresolvedByClass, "ResolvedButDifferentSymbol");
                }
                else
                {
                    Tally(unresolvedByClass, result.UnresolvedReason ?? "Unknown");
                }
            }
        }

        Assert.Equal(Environment.Version.Major == 11 && name == "FluentValidation" ? 9 : 0,
            expressionSymbolDifferences);
        return new CorpusSubjectResult(
            SubjectName: name,
            SubjectSha: GetSubmoduleSha(name),
            CandidateCount: candidateCount,
            ResolvedCount: resolvedCount,
            UnresolvedByClass: unresolvedByClass,
            FilesScanned: filesScanned,
            FilesSkipped: filesSkipped);
    }

    private static ITypeSymbol? ExtractReceiverType(InvocationExpressionSyntax invocation, SemanticModel model)
    {
        if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
        {
            return model.GetTypeInfo(memberAccess.Expression).Type;
        }
        return null;
    }

    private static void Tally(Dictionary<string, int> byClass, string reason)
    {
        // Trim long unresolved reasons to a class prefix to keep the ledger tidy.
        var key = reason.Length > 60 ? reason[..60] + "…" : reason;
        byClass[key] = byClass.TryGetValue(key, out var c) ? c + 1 : 1;
    }

    private static string GetSubmoduleSha(string name) => name switch
    {
        "MediatR" => "fb309026775ef953a64fb5339d074426c1ad2c37",
        "Serilog" => "0597ddfbd4ec594d9c42edd745fe728a2198bad9",
        "FluentValidation" => "71b3c60cb5a16e02cb7957e478ec3fb6b983a73c",
        _ => "unknown",
    };

    private sealed record CorpusSubjectResult(
        string SubjectName,
        string SubjectSha,
        int CandidateCount,
        int ResolvedCount,
        Dictionary<string, int> UnresolvedByClass,
        int FilesScanned,
        int FilesSkipped);
}
