using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Commands;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

// Flat test namespace: see BinderDispatchCompletenessTests.
namespace Calor.Compiler.Tests;

/// <summary>
/// #762 B1: the incomplete-fraction instrument (freeze registration F-2 as amended
/// 2026-08-10). Parses and binds every `.calr` under the F-2 in-repo corpus roots and
/// counts Calor0259 (AnalysisIncomplete) against binder expression attempts.
/// The committed baseline is a RATCHET, and parse coverage is asserted too:
/// - the incomplete count may only move DOWN as family PRs land (update the baseline in
///   the same PR — an unrecorded improvement also fails, so the baseline tracks reality);
/// - routing a bound construct back to the fallback RAISES the count and fails here —
///   the F-2 discriminating pin, running on every test invocation;
/// - corpus additions may legitimately move counts, in which case the PR updates the
///   baseline with the added files named (the F-2 amendment's stated exception);
/// - a parse failure is allowed ONLY for files on the explicit list below — anything
///   else fails by NAME (review C2: without this, a parser regression removes files from
///   the denominator, the count "improves", and the failure message invites laundering
///   the regression into the baseline).
/// CALOR_UPDATE_BINDER_BASELINE updates the native leg only. Conversion artifacts
/// remain immutable: the original exact conversion test replays its original compiler.
/// The separate current conversion test retains every source/coverage/count comparison,
/// with explicit current serialized diagnostic sites instead of historical source IDs.
/// Only the current conversion test skips where corpus submodules are absent.
/// </summary>
public class BinderIncompleteRatchetTests
{
    private static readonly string[] CorpusRoots = ["samples", "tests", "benchmarks",
        Path.Combine("src", "Calor.Compiler", "Resources", "SelfTest")];

    /// <summary>
    /// The ONLY files allowed to fail parsing, each with its registered reason.
    /// Repo-relative, forward slashes. Deliberate error fixtures stay; the known-stale
    /// benchmark subjects are tracked by #901 and leave this list as they are repaired.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> AllowedParseFailures =
        new Dictionary<string, string>
        {
            // Deliberately-invalid lint fixtures (they exist to fail):
            ["tests/TestData/LintScenarios/10_error_cases/syntax_error.calr"] = "error fixture",
            ["tests/TestData/LintScenarios/10_error_cases/unterminated_string.calr"] = "error fixture",
            // 0.30 native-syntax cutover: the retired-syntax inputs with no active mirror
            // that used to be registered here were migrated or deleted (mismatched_ids, the
            // nine stale conversion snapshots and 07_collections/output.g.calr were deleted;
            // Issue1104 and refactor-signature-calor/Signature.calr now parse natively).
        };

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Directory.Build.props")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private static string BaselinePath() => Path.Combine(RepoRoot(),
        "bench", "phase0-agent-native", "binder-incomplete-baseline.json");

    private static string NativeCurrentExpectationsPath() => Path.Combine(RepoRoot(),
        "tests", "TestData", "Binding", "binder-native-current-expectations.json");

    /// <summary>
    /// Why the current native counts differ from the historical baseline (523 parsed,
    /// 3 failures, 0 incomplete, 5194 expressions bound, measured 2026-10-30 on the
    /// section-marker spellings). 0.30: 511 parsed, 15 failures, 0 incomplete. The 12
    /// new parse failures are exactly the retired-syntax inputs AllowedParseFailures
    /// registers (no active mirror). ExpressionsBound 5194 -> 7386 because every other
    /// input is now bound in native syntax, where member reads and calls are expression
    /// nodes; it is recorded, not asserted, and is not a precision claim.
    /// <para>Follow-up refresh after i8: 511 → 514 parsed, failures still 15, incomplete
    /// still 0, ExpressionsBound 7386 → 7425. Measured per file with the compiler at
    /// 1ea0a1280 (where the fixture was pinned; it reproduces 511/15/7386) and at each later
    /// binder or parser change. Inputs: +3 files, the ES-04 <c>bystander.calr</c> at steps
    /// 00, 01 and 02 (h3, 5a9d7e7c8; one bound expression each); the null-deref benchmark
    /// subject re-seeded on a user <c>T?</c> (h2, 723c52dc0) binds 39 → 35. Compiler: +40,
    /// all from i7 (a9f260a6f), which parses unspaced <c>x.Field</c> on a value as a
    /// member-access node over a reference (two expressions where the dotted name was one),
    /// across 18 files (largest: StringContracts +10, bounds-violation +6, null-deref +6,
    /// 12-03 snapshot +4). 7386 + 3 - 4 + 40 = 7425.</para>
    /// <para>Legacy cleanup (0.30 acceptance audit): 514 → 516 parsed, 15 → 2 failures. The
    /// nine stale conversion snapshots, <c>07_collections/output.g.calr</c> and
    /// <c>mismatched_ids.calr</c> were deleted (11 failures, no bound expressions);
    /// <c>Issue1104_BatchingSink_LoopAsync.calr</c> (+4) and
    /// <c>refactor-signature-calor/Signature.calr</c> (+20) were rewritten natively and now
    /// parse. ExpressionsBound 7425 → 7478; removing those two files gives 7454, so 29 of
    /// the change predates this cleanup (the informational count is not asserted and had
    /// drifted) and is recorded rather than attributed.</para>
    /// </summary>
    private const string NativeCurrentNote =
        "0.30 current native leg: 12 retired-syntax inputs registered in AllowedParseFailures no "
        + "longer parse; all other in-repo inputs are bound in native syntax. Incomplete diagnostics "
        + "remain zero. ExpressionsBound is informational. Follow-up: the 3 added parsed inputs are "
        + "the ES-04 bystander.calr steps (h3); ExpressionsBound 7386 to 7425 is 3 bystander "
        + "expressions, 4 fewer in the re-seeded null-deref benchmark (h2) and 40 more from i7 "
        + "member-access parsing of x.Field. Legacy cleanup: 514 to 516 parsed and 15 to 2 failures; "
        + "11 retired-syntax inputs were deleted and Issue1104 and Signature.calr now parse natively, "
        + "leaving only the two lint error fixtures. ExpressionsBound 7425 to 7478: 24 from the two "
        + "newly parsed files (Signature 20, Issue1104 4); the other 29 were already present before "
        + "this change (7454 with both files removed) and are not attributed here.";

    // ONE scope string — the two regen writers previously hardcoded different texts,
    // making the committed file depend on writer order (review minor 5).
    private const string ScopeText =
        "in-repo F-2 plus selected-active conversion binding and preserve-all opaque coverage; "
        + "Roslyn-selected conversion uses genuinely empty default symbols with "
        + "C# Preview/regular/parse options; legacy source-order 18005 is informational. "
        + "#1189 preserves unchecked blocks in serilog/src/Serilog/Events/EventProperty.cs "
        + "and FluentValidation/src/FluentValidation/Internal/AccessorCache.cs: "
        + "previously unconverted files 2 -> 0, accounted opaque boundaries 89 -> 91 "
        + "and opaque expressions 6423 -> 6471; incomplete diagnostics remain zero. "
        + "#1191: RoslynSelectedAttempted counts binder visits, including generated "
        + "references and opaque expressions, NOT faithful native source expressions. "
        + "34942 -> 34734 -> 34703 is reconciled per file in binder-expression-attribution.json "
        + "(the last step preserves eager operand regions in 67d4c259); "
        + "expression interop is now included in opaque coverage. "
        + "binder-source-coverage.json separately pins source and representation identities; "
        + "the expanded opaque budget (+20 boundaries/+180 source expressions) was explicitly "
        + "accepted by the parent for #1191 after per-file evidence review, not as a native-fidelity claim. "
        + "Combined migration measurement compares accepted 7d218c59 with exact 46baabf8: "
        + "34703 -> 35179 binder visits; binder-combined-integration.json records the separate "
        + "additional 11 opaque boundaries/268 source expressions and four generated lambda carrier "
        + "renames. The additional opacity was separately accepted after parent per-site evidence "
        + "review; it is not folded into the earlier M1 budget or an independent-review claim. "
        + "#1385's scalar-nullability flow repairs move 35179 -> 35163 visits with incomplete "
        + "diagnostics still zero: MediatR/Mediator.cs -12, and the two request-exception "
        + "processor behaviors -2 each. The same three records gain 8 exact source spans and "
        + "remove 8 unmapped source expressions, so the lower visit count is attributed rather "
        + "than treated as a coverage improvement. #1386 preserves C# null-forgiving expressions "
        + "as explicit interop and keeps calls opaque when a same-name overload is preserved in a "
        + "member interop block. This moves 35163 -> 35153 visits and 114 -> 129 opaque boundaries; "
        + "binder-source-coverage.json records every changed source identity. "
        + "#1139 (0.25 F4) preserves iterator accessors (a get body that yields) as member "
        + "interop instead of emitting a native getter that holds yield (Calor0209). The corpus has "
        + "three: FluentValidation/TestHelper/ITestValidationContinuation.cs UnmatchedFailures moves "
        + "24 -> 17 visits (exact source spans 24 -> 18, unmapped 74 -> 69, opaque source "
        + "expressions 0 -> 11: the 11 getter-body expressions are now inside one boundary; the 7th "
        + "visit had no source span), and FluentValidation.Tests/EmptyTester.cs and NotEmptyTester.cs "
        + "TestModel.Strings (get { yield break; }) keep their visit counts while 2 unmapped source "
        + "expressions each become opaque. Net 35159 -> 35152 visits, 129 -> 132 opaque boundaries "
        + "and 6944 -> 6959 opaque expressions, with incomplete diagnostics still zero. "
        + "#906 (0.25 F2) parses C#-form call holes such as ${Console.ReadLine()} as calls, reports "
        + "hole diagnostics at the hole, and converts holes outside the native subset (indexing, calls "
        + "on call results, ?., ?:, named/ref/generic calls) as explicit \u00A7CS{...} hole interop "
        + "instead of C#-syntax text that reparsed as raw C# anyway. Measured on main after #1132: "
        + "in-repo bound expressions 4827 -> 4828 (Conversion.Tests 12-01.approved.calr, whose "
        + "${Format(x)} hole now binds as a call); conversion visits 35176 -> 35177; opaque boundaries "
        + "132 -> 140 and opaque expressions 6959 -> 7009 (newly counted holes, not new preservation): "
        + "+1 boundary each in FluentValidation MessageFormatterTests.cs, IValidationContext.cs, "
        + "Internal/MessageFormatter.cs, TestHelper/ValidatorTestExtensions.cs, "
        + "Validators/PolymorphicValidator.cs and serilog Formatting/Display/MessageTemplateTextFormatter.cs, "
        + "+2 in TestHelper/TestValidationResult.cs; serialized opaque boundaries in serilog "
        + "Debugging/SelfLog.cs 3 -> 1 and FluentValidation ValidationException.cs 1 -> 0 (lifted call "
        + "holes); 22 source records change with the same per-file deltas as on F2's original base, "
        + "binding-error identities by location only, with binding-error counts and incomplete "
        + "diagnostics unchanged. #1588/#1686 (0.27): converter safety guards and exact native "
        + "rewrites change 59 source-coverage records, with every corpus source hash unchanged "
        + "and all 364 selected outputs still parsed and bound. Binder visits 29347 -> 25268 "
        + "are not a precision improvement: exact native spans 28655 -> 25057, opaque source "
        + "expressions 12208 -> 21885, and unmapped expressions 47295 -> 41216. Selected opaque "
        + "boundaries 689 -> 838; separately, preserve-all boundaries 729 -> 918 and opaque "
        + "expressions 14397 -> 17112. These are additional preservation costs, not historical "
        + "budget waivers. All 72 source-carrier identities remain guarded (63 native, nine "
        + "preserved expressions), including all 47 native generic identities. In-repo visits "
        + "4828 -> 4826 come solely from the approved 06-03 declaration-pattern snapshot "
        + "(seven -> five visits); incomplete diagnostics remain zero. "
        + "#1601 (0.30): current binder visits 25268 to 25240 (-28) reflect ordinary Length "
        + "serialization, not improved precision or native fidelity. Across 21 files, 55 "
        + "source Length identities explain the original -54; nameless-inference legacy "
        + "preservation restores 26 visits. The remaining 28 visits fold operation-plus-receiver "
        + "into dotted references. Three selected metadata array-property reads remove raw "
        + "Calor0200 errors in ServiceRegistrar (58 to 55); propagated errors are unchanged. "
        + "The 13 updated source records retain every source, native, opaque, loss and disposition "
        + "identity; other diagnostic hashes change only by location or the two unresolved "
        + "bytes references becoming bytes.Length. This is a current structural inventory "
        + "correction, not a historical remeasurement or an opacity-budget change. "
        + "Current inventory refreshed on staged 2430c65a7, not final 0.30: named-constructor "
        + "support exposes AddScanResult and Serilog Logger, moving visits 25240 -> 25276, "
        + "with 43 additional exact-span mappings, 109 fewer opaque source expressions and "
        + "66 additional unmapped expressions, not native expressions. Raw binding errors "
        + "move 1 -> 5 and 7 -> 10 respectively; the indexer-parameter fix moves "
        + "TrackingCollection 14 -> 13 and conversion success false -> true. The 143 raw "
        + "and 78 propagated diagnostic identity hashes include those changes and 140 "
        + "layout-only records; propagated error counts are unchanged. Preserve-all "
        + "boundaries move 918 -> 914 and expressions 17112 -> 17068, with zero opaque-unmapped "
        + "boundaries or unconverted files. All source identities and mixed partitions are unchanged. "
        + "Current inventory refreshed on staged 1d253aab8, not final 0.30: named modules change "
        + "20 raw and five propagated diagnostic identity hashes through declaration-header "
        + "locations and class-to-module candidate identities. Correct static registration of "
        + "two const fields removes two false Calor0261 errors in KeyValuePairSettings "
        + "(raw 12 -> 10, propagated 3 -> 1); the existing Calor0208 remains blocking. "
        + "Legal nested access to containing private static members removes one false raw "
        + "Calor0200 each in LogContext (9 -> 8) and SelfLog (4 -> 3). All other diagnostic "
        + "counts, source and representation identities, binder visits and preserve-all "
        + "coverage are unchanged";

    /// <summary>
    /// The note in the current conversion fixture. The per-phase attribution is on
    /// <see cref="CurrentCompiler_ConversionLeg_MatchesCoverageAndDiagnosticSitesExactly"/>.
    /// </summary>
    private const string CurrentConversionNote =
        "Current fixture for the 0.30 conversion leg (schema 2). This file pins the native leg "
        + "(206 converted records, with diagnostic sites in binder-current-diagnostic-sites.json) and the "
        + "preserve-mode leg exactly: 279 opaque boundaries / 76629 opaque expressions after #1655 "
        + "converted MessageTemplate.Render and EventProperty.GetHashCode and #1656 restored optional struct defaults in interface signatures. #1658 converted unit metadata. "
        + "The 158 refused files have no record; their names "
        + "and causes are pinned in current-source-carrier-dispositions.json. The historical cap is "
        + "bench/phase0-agent-native/binder-incomplete-baseline.json (preserve at most 914 boundaries / "
        + "17068 expressions); it is immutable and is checked only by its original-compiler replay "
        + "(ConversionLeg_IncompleteCount_MatchesBaseline). Refreshed from the 2026-11-09 fixture "
        + "(9e1160ad2) phase by phase; every phase is attributed to its commits on the conversion-leg test.";

    private static string SourceCoveragePath() => Path.Combine(RepoRoot(),
        "bench", "phase0-agent-native", "binder-source-coverage.json");

    private static readonly Lazy<IReadOnlyList<SourceCarrierCase>> SourceCarrierCases = new(() =>
        JsonSerializer.Deserialize<SourceCarrierEvidence>(File.ReadAllText(Path.Combine(RepoRoot(),
            "bench", "phase0-agent-native", "binder-source-carrier-evidence.json")))!.Cases);

    /// <summary>Historically preserved member identities; native restoration must match the original registered carrier.</summary>
    private static readonly Lazy<IReadOnlyList<SourceCarrierCase>> PreservedCarrierCases = new(() =>
        JsonSerializer.Deserialize<SourceCarrierEvidence>(File.ReadAllText(Path.Combine(RepoRoot(),
            "bench", "phase0-agent-native", "binder-source-carrier-evidence.json")))!.PreservedCases ?? []);

    private static readonly Lazy<IReadOnlyList<CurrentSourceCarrier>> CurrentSourceCarriers = new(() =>
        JsonSerializer.Deserialize<CurrentSourceCarrier[]>(File.ReadAllText(Path.Combine(RepoRoot(),
            "tests", "TestData", "Binding", "current-source-carrier-compatibility.json")))!);

    /// <summary>
    /// 0.30 current dispositions of the immutable carrier evidence
    /// (tests/TestData/Binding/current-source-carrier-dispositions.json). The evidence file is
    /// byte-pinned by the historical binder replay, so moves are recorded here, never there:
    /// <list type="bullet">
    /// <item><c>Refusals</c>: every corpus file the converter now refuses under the leg's one-file
    /// Lossy/SelectActiveBranchLossy options (no Calor at all; maintainer decision 2026-11-18:
    /// refusals are kept and counted). The conversion leg checks all of them; the carrier test
    /// checks the 20 that hold evidence. The cause is the sorted, distinct features of the
    /// conversion errors, as in the Calor0270 leg. A refused file's carriers and native record
    /// resume when it converts again (the refusal pin then fails and must be re-adjudicated).</item>
    /// <item><c>Cases</c>: a single identity that moved in a converted file, with its cause.
    /// <c>preserved-member</c>: the source expression is now inside a member kept as C#.
    /// <c>native-carrier</c>: a native carrier of the stated kind, span and tokens.</item>
    /// </list>
    /// </summary>
    private static readonly Lazy<CurrentCarrierDispositions> CarrierDispositions = new(() =>
        JsonSerializer.Deserialize<CurrentCarrierDispositions>(File.ReadAllText(Path.Combine(RepoRoot(),
            "tests", "TestData", "Binding", "current-source-carrier-dispositions.json")))!);

    [Fact]
    public void CurrentSourceCarrierCompatibility_RegistersOnlySixExactHistoricalIdentities()
    {
        // 0.30: the seventh (ServiceRegistrar's renamed _chainGetInterfaces capture) has no
        // capture at all now; it is a native-carrier disposition instead.
        Assert.Equal(6, CurrentSourceCarriers.Value.Count);
        Assert.Equal(6, CurrentSourceCarriers.Value.Select(current => current.Original).Distinct().Count());
        foreach (var current in CurrentSourceCarriers.Value)
        {
            Assert.Contains(current.Original, SourceCarrierCases.Value);
            AssertCurrentCarrierTokenTransition(current);
        }
    }

    [Fact]
    public void CurrentSourceCarrierDispositions_NameEveryRefusalAndMovedIdentity()
    {
        var dispositions = CarrierDispositions.Value;
        var evidenceFiles = SourceCarrierCases.Value.Concat(PreservedCarrierCases.Value)
            .Select(evidence => evidence.File).ToHashSet(StringComparer.Ordinal);
        var corpusFiles = JsonSerializer.Deserialize<SortedDictionary<string, SourceCoverageRecord>>(
            File.ReadAllText(SourceCoveragePath()))!.Keys.ToHashSet(StringComparer.Ordinal);
        Assert.Equal(158, dispositions.Refusals.Count);
        Assert.Equal(20, dispositions.Refusals.Keys.Count(evidenceFiles.Contains));
        Assert.All(dispositions.Refusals, refusal =>
        {
            Assert.Contains(refusal.Key, corpusFiles);
            Assert.False(string.IsNullOrWhiteSpace(refusal.Value));
        });
        Assert.Equal(2, dispositions.Cases.Count);
        Assert.Equal(dispositions.Cases.Count, dispositions.Cases
            .Select(moved => (moved.File, moved.SourceStart, moved.SourceEnd)).Distinct().Count());
        foreach (var moved in dispositions.Cases)
        {
            var evidence = Assert.Single(SourceCarrierCases.Value, evidence => evidence.File == moved.File
                && evidence.SourceStart == moved.SourceStart && evidence.SourceEnd == moved.SourceEnd);
            Assert.DoesNotContain(moved.File, dispositions.Refusals.Keys);
            Assert.DoesNotContain(CurrentSourceCarriers.Value, current => current.Original == evidence);
            Assert.False(string.IsNullOrWhiteSpace(moved.Cause));
            switch (moved.Disposition)
            {
                case "preserved-member":
                    Assert.Null(moved.CarrierKind);
                    Assert.Null(moved.CarrierCode);
                    break;
                case "native-carrier":
                    Assert.NotNull(moved.CarrierKind);
                    Assert.NotNull(moved.CarrierStart);
                    Assert.NotNull(moved.CarrierEnd);
                    Assert.NotNull(moved.CarrierCode);
                    Assert.NotEqual(evidence.CarrierCode, moved.CarrierCode);
                    break;
                default:
                    Assert.Fail($"Unknown carrier disposition '{moved.Disposition}'.");
                    break;
            }
        }
    }

    [Theory]
    [InlineData("preserved", false)]
    [InlineData("preserved-but-native", true)]
    [InlineData("native", false)]
    [InlineData("native-wrong-code", true)]
    [InlineData("native-wrong-span", true)]
    public void CurrentSourceCarrierDisposition_RequiresTheStatedCurrentForm(string shape, bool fails)
    {
        const string source = "class C { object Run(object x) => F(x); }";
        var start = source.IndexOf("F(x)", StringComparison.Ordinal);
        var span = new TextSpan(start, "F(x)".Length, 1, start + 1);
        var evidence = new SourceCarrierCase("control.cs", span.Start, span.End, "InvocationExpression",
            "F(x)", nameof(CallExpressionNode), span.Start, span.End, "F(_old)");
        var moved = shape.StartsWith("preserved", StringComparison.Ordinal)
            ? new CarrierDisposition("control.cs", span.Start, span.End, "preserved-member", "control",
                null, null, null, null)
            : new CarrierDisposition("control.cs", span.Start, span.End, "native-carrier", "control",
                nameof(CallExpressionNode), span.Start, span.End, shape == "native-wrong-code" ? "G(x)" : "F(x)");
        var call = new CallExpressionNode(
            shape == "native-wrong-span" ? new TextSpan(span.Start, span.Length + 1, 1, span.Column) : span,
            "F", [new ReferenceNode(new TextSpan(start + 2, 1, 1, start + 3), "x")]);
        var module = shape == "preserved"
            ? new ModuleNode(default, "m", "Control", [], [], [], [], [], [], [], new AttributeCollection(),
                [], [], [], [], null,
                interopBlocks: [new CSharpInteropBlockNode(default, "object Run(object x) => F(x);")])
            : MeasurementModule(call);
        void Check() => AssertCarrierDisposition(module, Walk(module).OfType<ExpressionNode>().ToArray(),
            source, evidence, moved);
        if (fails)
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(Check);
        else
            Check();
    }

    [Theory]
    [InlineData("none")]
    [InlineData("name-only-swap")]
    [InlineData("source-span")]
    [InlineData("carrier-kind")]
    [InlineData("carrier-span")]
    [InlineData("unrelated-token")]
    [InlineData("arbitrary-name")]
    [InlineData("declaration-span")]
    [InlineData("operation-span")]
    [InlineData("operation-change")]
    [InlineData("opaque-initializer")]
    [InlineData("declaration-scope")]
    [InlineData("historical-evidence")]
    public void CurrentSourceCarrierCompatibility_RequiresSourceOperationAndActualLexicalDeclaration(string mutation)
    {
        const string source = "class C { object Run() => F(typeof(int)); }";
        var callStart = source.IndexOf("F(", StringComparison.Ordinal);
        var operationStart = source.IndexOf("typeof", StringComparison.Ordinal);
        var operationSpan = new TextSpan(operationStart, "typeof(int)".Length, 1, operationStart + 1);
        var callSpan = TextSpan.FromBounds(callStart, operationSpan.End + 1, 1, callStart + 1);
        var original = new SourceCarrierCase("control.cs", callSpan.Start, callSpan.End,
            "InvocationExpression", source[callSpan.Start..callSpan.End],
            nameof(CallExpressionNode), callSpan.Start, callSpan.End, "F(_old)");
        var current = new CurrentSourceCarrier(original, "_old", "_current", "F(_current)",
            nameof(BindStatementNode), operationSpan.Start, operationSpan.End,
            "var _current = typeof(int);", nameof(TypeOfExpressionNode),
            "TypeOfExpression", operationSpan.Start, operationSpan.End, "typeof(int)");
        ExpressionNode initializer = new TypeOfExpressionNode(operationSpan, "int");
        var declarationSpan = operationSpan;
        var declarationName = "_current";
        ExpressionNode carrier = new CallExpressionNode(callSpan, "F", [new ReferenceNode(operationSpan, "_current")]);
        switch (mutation)
        {
            case "none": break;
            case "name-only-swap": declarationName = "_other"; break;
            case "source-span":
                current = current with { Original = original with { SourceStart = original.SourceStart + 1 } }; break;
            case "carrier-kind": carrier = new RawCSharpExpressionNode(callSpan, "F(_current)"); break;
            case "carrier-span":
                carrier = new CallExpressionNode(TextSpan.FromBounds(callSpan.Start, callSpan.End + 1, 1, 1),
                    "F", [new ReferenceNode(operationSpan, "_current")]); break;
            case "unrelated-token": current = current with { CurrentCarrierCode = "G(_current)" }; break;
            case "arbitrary-name":
                carrier = new CallExpressionNode(callSpan, "F", [new ReferenceNode(operationSpan, "_arbitrary")]); break;
            case "declaration-span":
                declarationSpan = TextSpan.FromBounds(operationSpan.Start, operationSpan.End + 1, 1, 1); break;
            case "operation-span":
                initializer = new TypeOfExpressionNode(new TextSpan(operationSpan.Start + 1, operationSpan.Length, 1, 1), "int"); break;
            case "operation-change": initializer = new TypeOfExpressionNode(operationSpan, "string"); break;
            case "opaque-initializer": initializer = new RawCSharpExpressionNode(operationSpan, "typeof(int)"); break;
            case "declaration-scope": break;
            case "historical-evidence": original = original with { CarrierCode = "F(_changed)" }; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        var declaration = new BindStatementNode(declarationSpan, declarationName, null, false,
            initializer, new AttributeCollection());
        FunctionNode Function(string name, params StatementNode[] body) =>
            new(default, name, name, Visibility.Public, [], new OutputNode(default, "object"),
                null, body, new AttributeCollection());
        var module = new ModuleNode(default, "m", "Control", [],
            mutation == "declaration-scope"
                ? [Function("Run", new ReturnStatementNode(callSpan, carrier)),
                    Function("Other", declaration, new ReturnStatementNode(operationSpan, new ReferenceNode(operationSpan, declarationName)))]
                : [Function("Run", declaration, new ReturnStatementNode(callSpan, carrier))],
            new AttributeCollection());
        void Check() => AssertCurrentSourceCarrier(module, source, original, current,
            CreateCarrierBindingModel(module));
        if (mutation == "none")
            Check();
        else
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(Check);
    }

    [Fact]
    public void InRepoCorpus_IncompleteCount_DoesNotExceedBaseline()
    {
        var root = RepoRoot();
        var files = CorpusRoots
            .Select(r => Path.Combine(root, r))
            .Where(Directory.Exists)
            .SelectMany(r => Directory.EnumerateFiles(r, "*.calr", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => !ActiveSyntaxInputs.IsActiveCopy(Path.GetRelativePath(root, f).Replace('\\', '/')))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(files);

        int incomplete = 0, parsedFiles = 0, expressionsBound = 0;
        var parseFailures = new List<string>();
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var diagnostics = new DiagnosticBag();
            var active = ActiveSyntaxInputs.ForCurrentCompiler(root, file);
            var lexer = new Lexer(File.ReadAllText(active).Replace("\r\n", "\n"), diagnostics);
            var parser = new Parser(lexer.TokenizeAllForParser(), diagnostics);
            var module = parser.Parse();
            if (diagnostics.HasErrors) { parseFailures.Add(rel); continue; }
            parsedFiles++;

            var bindBag = new DiagnosticBag();
            var binder = new Binder(bindBag);
            binder.Bind(module);
            expressionsBound += binder.ExpressionsBound;
            incomplete += bindBag.Count(d => d.Code == DiagnosticCode.AnalysisIncomplete);
        }

        // Parse failures outside the registered list fail BY NAME — never a silent
        // denominator shrink (review C2 / the F-2 anti-vacuity rule).
        var unexpected = parseFailures.Where(f => !AllowedParseFailures.ContainsKey(f)).ToList();
        Assert.True(unexpected.Count == 0,
            "Files failed to parse that are NOT on the registered allowed list — a parser " +
            "regression or an unregistered stale file; fix the parse or register with a " +
            $"reason and an issue:\n  {string.Join("\n  ", unexpected)}");
        var recovered = AllowedParseFailures.Keys.Except(parseFailures).ToList();
        Assert.True(recovered.Count == 0,
            "Files on the allowed-parse-failure list now PARSE — remove them from the list " +
            $"(and the F-2 amendment) in this PR:\n  {string.Join("\n  ", recovered)}");

        var measured = new NativeCurrentExpectations(incomplete, parsedFiles, parseFailures.Count,
            expressionsBound, NativeCurrentNote);

        // 0.30: the native leg's counts live in their own current fixture. The original
        // binder-incomplete-baseline.json is byte-pinned by the historical binder replay
        // (ConversionLeg_IncompleteCount_MatchesBaseline), so regenerating its native
        // fields there broke that replay. The hook now writes only the current fixture.
        if (Environment.GetEnvironmentVariable("CALOR_UPDATE_BINDER_BASELINE") == "1")
        {
            File.WriteAllText(NativeCurrentExpectationsPath(), JsonSerializer.Serialize(
                measured, new JsonSerializerOptions { WriteIndented = true }) + "\n");
            return;
        }

        Assert.True(File.Exists(NativeCurrentExpectationsPath()),
            "Current native expectations missing — run once with CALOR_UPDATE_BINDER_BASELINE=1");
        var baseline = JsonSerializer.Deserialize<NativeCurrentExpectations>(
            File.ReadAllText(NativeCurrentExpectationsPath()))!;
        Assert.Equal(NativeCurrentNote, baseline.Note);

        Assert.True(parsedFiles == baseline.ParsedFiles && parseFailures.Count == baseline.ParseFailures,
            $"Parse coverage moved: {parsedFiles} parsed/{parseFailures.Count} failed vs baseline " +
            $"{baseline.ParsedFiles}/{baseline.ParseFailures}. Corpus additions/repairs must " +
            "regenerate the baseline IN THIS PR with the change named — never silently.");
        Assert.True(incomplete <= baseline.IncompleteCount,
            $"RATCHET: incomplete count rose from {baseline.IncompleteCount} to {incomplete} " +
            $"({parsedFiles} files, {expressionsBound} expressions). A bound construct regressed " +
            "to the fallback, or new corpus files use unbound constructs — if the latter, update " +
            "the baseline in this PR with the added files named (F-2 amendment exception).");
        Assert.True(incomplete == baseline.IncompleteCount,
            $"Incomplete count IMPROVED from {baseline.IncompleteCount} to {incomplete} — " +
            "record it: regenerate the baseline in this PR so the ratchet tracks reality.");
    }

    [SkippableFact]
    public void SourceCarrierIdentities_SurviveWithoutRegeneratingAggregateCoverage()
    {
        var files = SourceCarrierCases.Value.Concat(PreservedCarrierCases.Value)
            .Select(evidence => Path.Combine(RepoRoot(), "bench", "corpus", evidence.File))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Skip.IfNot(files.All(File.Exists), "corpus submodules not initialized");
        Assert.Multiple(files.Select(file => (Action)(() =>
        {
            var relative = Path.GetRelativePath(Path.Combine(RepoRoot(), "bench", "corpus"), file)
                .Replace('\\', '/');
            var coverage = new NativeConversionCoverage();
            MeasureNative(file, File.ReadAllText(file).Replace("\r\n", "\n"), coverage);
            // A refused file produces no Calor, so its carriers cannot be checked. The refusal
            // must be the pinned one; a refusal that ends or changes cause fails here.
            var pinned = CarrierDispositions.Value.Refusals.GetValueOrDefault(relative);
            Assert.True(pinned == coverage.LastRefusal,
                $"Conversion refusal moved for {relative}: pinned '{pinned ?? "<converted>"}', measured "
                + $"'{coverage.LastRefusal ?? "<converted>"}'. Re-adjudicate its carriers.");
            if (pinned is null)
                Assert.NotNull(coverage.LastSourceCoverage);
            else
                Assert.Null(coverage.LastSourceCoverage);
        })).ToArray());
    }

    [Fact]
    [Trait("Category", "HistoricalReplay")]
    public async Task ConversionLeg_IncompleteCount_MatchesBaseline()
    {
        var result = await ExecutionWorkspace.CaptureProcessAsync(
            "python3", [Path.Combine(RepoRoot(), "scripts", "registered_ledger_historical_replay.py"), "binder"],
            RepoRoot(), TimeSpan.FromMinutes(20), CancellationToken.None);
        Assert.True(result.ExitCode == 0 && !result.TimedOut,
            $"Historical binder conversion replay failed (exit {result.ExitCode}).\n{result.Output}");
    }

    /// <summary>
    /// <para><b>0.30 refresh (schema 2).</b> The fixture was pinned on 2026-11-09 at 9e1160ad2:
    /// 364 converted, 25865 binder visits, preserve 909 / 17054. Now: 206 converted, 158 refused,
    /// 6471 visits, preserve 282 / 76666. #1655 adds one overflow expression visit in EventProperty
    /// and removes its preserved block (24 expressions). Measured by running this leg's converter and binder
    /// (Lossy/SelectActiveBranchLossy, module Leg2, LF input) at 9e1160ad2, which reproduces
    /// the old fixture, and at later commits, file by file. Change points inside a phase were
    /// found by bisecting the per-file state (refusal cause, visits, raw error count,
    /// conversion success, output text, error sites). "Visits" and "errors" below are summed
    /// over the files that changed.</para>
    /// <list type="number">
    /// <item><b>Native-syntax cutover, 9e1160ad2..5784ac9ca (293 commits, 2026-11-09/10).</b>
    /// The converter emits native syntax instead of section markers, so all 196 outputs that
    /// still convert change text and every representation hash moves. Commits inside this range
    /// emit output their own parser cannot always read (94 files at 246f8508a), so finer
    /// attribution is not meaningful except for two bisected moves: c58dc67d2 (native namespace
    /// headers) refuses 168 files as <c>namespace-topology</c> (be8ff56f7 refuses none), and
    /// 5dad9f937 drops the ServiceRegistrar receiver capture (see the carrier dispositions).
    /// Preserve mode keeps the same namespace topologies whole: whole-file units 15 → 184.</item>
    /// <item><b>047dd14b8</b> (<c>class-unresolved-base-kind</c>): 55 files keep classes whose base
    /// kind cannot be resolved in a one-file model as C#: visits −2784, errors −231; 8 more
    /// whole-file units in preserve mode.</item>
    /// <item><b>047dd14b8..372cf7bac, bisected change points.</b> 85b6aa11c: 29 files, visits +275,
    /// errors −122. 7b09e0302: ObjectDetails errors +10. e0c91e22b: CallableConfigurationMethodFinder
    /// visits +1. f31a8fe8d: 1 file's text. affcec04f and 0502c9a16: ObjectDetails errors −6 and
    /// −10; it now converts successfully. 8b8de9215: 3 files, visits −1 each. 9d3e8807f: 1 file's
    /// sites. 92b4d8c42 (validated scoped imports): of the 168 refusals, 141 become
    /// <c>scoped-namespace-source-validation</c>, 7 <c>scoped-namespace-fidelity</c>,
    /// 1 <c>generated-calor-validation</c>, and 6 convert. 599021cf3 (string receivers must be
    /// proven non-null): LevelOutputFormat errors +3 (Calor0274 after an unresolved name, where the
    /// guard has no projection proof; sound). 9262062e4 (slot rows): 7 files' text. 11d236798
    /// (no synthesized rows on non-public bodies): 7. 3b439c47a (explicit <c>!</c> rows): 111.
    /// b93fbe618 (<c>! unknown</c> own rows): 27, and ComparableComparer converts. 010b3fde1: 11.</item>
    /// <item><b>af5d914ab</b> (native printing only): ServiceRegistrar visits −291 and LogEvent −33,
    /// errors −6; TrackingCollection's refusal cause becomes <c>scoped-namespace-fidelity</c>.</item>
    /// <item><b>Merges after af5d914ab.</b> a21ac1c46 (R1, constructor rows): 15 files' text, and
    /// AsyncValidatorInvokedSynchronouslyException converts. 7f6b4379e (g3, native nullable hints):
    /// 57 Calor0273 messages. 0c049e2b0 (g1): 1 file's text. adb832055 (h1, accessor and type
    /// rows): 16 files' text, and TestMessages.Designer converts. 1fa1a4140 (i5, no uncompilable
    /// temporaries or guesses): CultureScope converts; 15 files visits −228 and errors −27.
    /// 1b2c0cb67 (i7, unspaced member access): 15 files visits −83, errors −1; enum reads such as
    /// <c>LogEventLevel.Fatal</c> now report as one dotted name (13 files' messages). 1b1fc16e4
    /// (i8): LogContext's row returns. No other merge moves this leg.</item>
    /// <item><b>#1742</b>: 6496 → 6461 visits. Nesting eliminates references to 31 constructor
    /// temporaries, one staged argument and three chain results. LevelOverrideMap and
    /// MessageTemplate gain two and one exact source spans respectively. Eight files' diagnostic
    /// positions move; their codes, messages and span texts are unchanged.</item>
    /// <item><b>#1658:</b> CommonAssemblyInfo, AssemblyInfo.FluentValidation and TypeForwardings
    /// lose three opaque boundaries. Their 37 syntax expressions are now unmapped, not bound:
    /// attribute values are metadata, not expression nodes. Serilog retains a more specific loss.</item>
    /// </list>
    /// <para>#1655: MessageTemplate.Render adds nine binder visits and seven exact source
    /// spans. Of 22 formerly opaque expressions, 15 are now unmapped. The single-file
    /// binder lacks ReusableStringWriter's definition, adding one raw Calor0200.</para>
    /// <para>#1656: Seven optional struct defaults in IPublisher and ISender remove seven
    /// preserved methods and 40 opaque expressions. The native leg now maps seven literal
    /// spans exactly; 33 more syntax expressions are unmapped. Binder visits do not change.</para>
    /// <para>Every source identity (SourceHash, SelectedSourceHash, SourceExpressions) still equals
    /// the immutable binder-source-coverage.json, and incomplete diagnostics stay zero.</para>
    /// </summary>
    [SkippableFact]
    public void CurrentCompiler_ConversionLeg_MatchesCoverageAndDiagnosticSitesExactly()
    {
        Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CALOR_UPDATE_BINDER_BASELINE")),
            "Conversion baselines are immutable; CALOR_UPDATE_BINDER_BASELINE is forbidden.");
        Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CALOR_REGENERATE_CURRENT_BINDING_SITES")),
            "Current binding sites are explicit regression expectations, not a live regeneration target.");
        var root = RepoRoot();
        var subjects = new[] { "MediatR", "serilog", "FluentValidation" }
            .Select(subject => Path.Combine(root, "bench", "corpus", subject, "src"))
            .ToList();
        Skip.IfNot(subjects.All(Directory.Exists), "corpus submodules not initialized");

        var files = subjects
            .SelectMany(directory => Directory.EnumerateFiles(
                directory, "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .OrderBy(file => file, StringComparer.Ordinal)
            .ToArray();
        var preserveParseOptions = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview,
            Microsoft.CodeAnalysis.DocumentationMode.Parse,
            Microsoft.CodeAnalysis.SourceCodeKind.Regular,
            preprocessorSymbols: Array.Empty<string>());

        var native = new NativeConversionCoverage();
        var preserve = new PreserveConversionCoverage();
        var opaqueIdentities = new HashSet<string>(StringComparer.Ordinal);
        var unconvertedIdentities = new HashSet<string>(StringComparer.Ordinal);
        var sourceCoverage = new SortedDictionary<string, SourceCoverageRecord>(StringComparer.Ordinal);
        var diagnosticSites = new SortedDictionary<string, BindingDiagnosticSites>(StringComparer.Ordinal);
        var refusals = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var source = File.ReadAllText(file).Replace("\r\n", "\n");
            MeasureNative(file, source, native);
            var relative = Path.GetRelativePath(Path.Combine(root, "bench", "corpus"), file)
                .Replace('\\', '/');
            if (native.LastRefusal is { } refusal)
            {
                // 0.30: a refused file produces no Calor (maintainer decision 2026-11-18:
                // refusals are kept and counted). It has no native record; its name and
                // cause are pinned in current-source-carrier-dispositions.json.
                Assert.Null(native.LastSourceCoverage);
                refusals.Add(relative, refusal);
            }
            else
            {
                sourceCoverage.Add(relative, native.LastSourceCoverage!);
                Assert.NotNull(native.LastBindingSites);
                diagnosticSites.Add(relative, native.LastBindingSites);
            }
            MeasurePreserve(
                file,
                source,
                preserveParseOptions,
                preserve,
                opaqueIdentities,
                unconvertedIdentities);
        }
        preserve.OpaqueIdentityCount =
            opaqueIdentities.Count;
        preserve.UnconvertedIdentityCount =
            unconvertedIdentities.Count;

        var measuredNative = native.ToRecord();
        var measuredPreserve = preserve.ToRecord();
        Assert.Equal(0, measuredPreserve.OpaqueUnmapped);
        Assert.Equal(measuredPreserve.OpaqueBoundaries, measuredPreserve.OpaqueIdentityCount);
        Assert.Equal(measuredPreserve.UnconvertedFiles, measuredPreserve.UnconvertedIdentityCount);
        Assert.Equal(files.Length, measuredNative.ConvertedAndBound + refusals.Count);
        Assert.Equal(0, measuredNative.ConvertExceptions);
        Assert.Equal(refusals.Count, measuredNative.EmptyOutput);
        Assert.Equal(0, measuredNative.OutputParseFailures);
        // Every refusal is pinned by name and cause; a refusal that appears, ends or
        // changes cause is a move to adjudicate, never a smaller denominator.
        Assert.Equal(CarrierDispositions.Value.Refusals.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            refusals);
        var recorded = JsonSerializer.Deserialize<Baseline>(
            File.ReadAllText(BaselinePath()))!;
        Assert.NotNull(recorded.Conversion);
        Assert.NotNull(recorded.PreserveCoverage);
        Assert.Equal(
            LegacySourceOrderAttempted,
            measuredNative.LegacySourceOrderAttempted);
        var current = ReadCurrentConversionExpectations();
        // The current fixture (tests/TestData/Binding/binder-current-conversion-expectations.json)
        // pins both legs exactly, the preserve-mode leg included. The historical cap in
        // bench/phase0-agent-native/binder-incomplete-baseline.json (preserve at most 914
        // boundaries / 17068 expressions) is immutable and is checked only by its replay,
        // ConversionLeg_IncompleteCount_MatchesBaseline; 0.30 accepted a larger opacity
        // budget (CurrentConversionNote).
        AssertCurrentConversionTotals(current, measuredNative, measuredPreserve);
        var recordedSources = JsonSerializer.Deserialize<
            SortedDictionary<string, SourceCoverageRecord>>(
                File.ReadAllText(SourceCoveragePath()))!;
        Assert.Equal(recordedSources.Keys.Order(StringComparer.Ordinal),
            sourceCoverage.Keys.Concat(refusals.Keys).Order(StringComparer.Ordinal));
        Assert.Equal(sourceCoverage.Keys, current.SourceCoverage.Keys);
        var expectedSites = ReadCurrentDiagnosticSites();
        Assert.Equal(sourceCoverage.Keys, expectedSites.Keys);
        Assert.Equal(sourceCoverage.Keys, diagnosticSites.Keys);
        foreach (var (file, measured) in sourceCoverage)
            AssertCurrentSourceCoverage(file, recordedSources[file], current.SourceCoverage[file], measured,
                expectedSites[file], diagnosticSites[file]);
        Assert.Equal(0, measuredPreserve.OpaqueUnmapped);
        Assert.Equal(
            measuredPreserve.OpaqueBoundaries,
            measuredPreserve.OpaqueIdentityCount);
        Assert.Equal(
            measuredPreserve.UnconvertedFiles,
            measuredPreserve.UnconvertedIdentityCount);
    }

    private static CurrentConversionExpectations ReadCurrentConversionExpectations()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(),
            "tests", "TestData", "Binding", "binder-current-conversion-expectations.json")));
        Assert.False(document.RootElement.TryGetProperty("measuredCommit", out _));
        var current = document.RootElement.Deserialize<CurrentConversionExpectations>()!;
        Assert.Equal(CurrentConversionNote, current.Note);
        return current with
        {
            SourceCoverage = new SortedDictionary<string, SourceCoverageRecord>(
                current.SourceCoverage, StringComparer.Ordinal)
        };
    }

    private static void AssertCurrentConversionTotals(
        CurrentConversionExpectations expected, NativeConversionLeg native, PreserveCoverageLeg preserve)
    {
        Assert.Equal(2, expected.SchemaVersion);
        Assert.Equal(expected.Conversion, native);
        Assert.Equal(expected.PreserveCoverage, preserve);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("native-visits")]
    [InlineData("incomplete")]
    [InlineData("empty-output")]
    [InlineData("preserve-boundaries")]
    [InlineData("preserve-expressions")]
    public void CurrentConversionGuard_RejectsAggregateTampering(string field)
    {
        var expected = ReadCurrentConversionExpectations();
        var changed = field switch
        {
            "schema" => expected with { SchemaVersion = expected.SchemaVersion + 1 },
            "native-visits" => expected with
            {
                Conversion = expected.Conversion with
                {
                    RoslynSelectedAttempted = expected.Conversion.RoslynSelectedAttempted + 1
                }
            },
            "incomplete" => expected with
                { Conversion = expected.Conversion with { Incomplete = expected.Conversion.Incomplete + 1 } },
            "empty-output" => expected with
                { Conversion = expected.Conversion with { EmptyOutput = expected.Conversion.EmptyOutput + 1 } },
            "preserve-boundaries" => expected with
            {
                PreserveCoverage = expected.PreserveCoverage with
                {
                    OpaqueBoundaries = expected.PreserveCoverage.OpaqueBoundaries + 1
                }
            },
            "preserve-expressions" => expected with
            {
                PreserveCoverage = expected.PreserveCoverage with
                {
                    OpaqueExpressions = expected.PreserveCoverage.OpaqueExpressions + 1
                }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertCurrentConversionTotals(changed, expected.Conversion, expected.PreserveCoverage));
    }

    private static SortedDictionary<string, BindingDiagnosticSites> ReadCurrentDiagnosticSites() =>
        new(JsonSerializer.Deserialize<Dictionary<string, BindingDiagnosticSites>>(File.ReadAllText(
            Path.Combine(RepoRoot(), "tests", "TestData", "Binding", "binder-current-diagnostic-sites.json")))!,
            StringComparer.Ordinal);

    private static SourceCoverageRecord WithCurrentDiagnosticIdentities(
        SourceCoverageRecord coverage, BindingDiagnosticSites expected)
    {
        static string Identities(IEnumerable<BindingErrorSite> errors) => HashIdentities(errors
            .Select(error => $"{error.Code}:{error.Start}:{error.End}:{error.Message}")
            .Order(StringComparer.Ordinal));
        return coverage with
        {
            BindingErrorIdentityHash = Identities(expected.RawErrors),
            PropagatedBindingErrorIdentityHash = Identities(expected.PropagatedErrors)
        };
    }

    private static void AssertCurrentSourceCoverage(
        string file, SourceCoverageRecord historical, SourceCoverageRecord expectedCoverage,
        SourceCoverageRecord measured,
        BindingDiagnosticSites expected, BindingDiagnosticSites actual)
    {
        var original = JsonSerializer.Deserialize<SortedDictionary<string, SourceCoverageRecord>>(
            File.ReadAllText(SourceCoveragePath()))![file];
        Assert.Equal(original, historical);
        Assert.Equal(historical.SourceHash, expectedCoverage.SourceHash);
        Assert.Equal(historical.SelectedSourceHash, expectedCoverage.SelectedSourceHash);
        Assert.Equal(historical.SourceExpressions, expectedCoverage.SourceExpressions);
        Assert.Equal(expected.RawErrors, actual.RawErrors);
        Assert.Equal(expected.PropagatedErrors, actual.PropagatedErrors);
        Assert.Equal(expectedCoverage.BindingErrorCount, expected.RawErrors.Length);
        Assert.Equal(expectedCoverage.PropagatedBindingErrorCount, expected.PropagatedErrors.Length);
        Assert.Equal(WithCurrentDiagnosticIdentities(expectedCoverage, expected), expectedCoverage);
        Assert.Equal(expectedCoverage, measured);
    }

    [Theory]
    [InlineData("code")]
    [InlineData("message")]
    [InlineData("start")]
    [InlineData("end")]
    [InlineData("line")]
    [InlineData("column")]
    [InlineData("span-text")]
    [InlineData("raw-count")]
    [InlineData("propagated-count")]
    [InlineData("propagated-message")]
    [InlineData("source-hash")]
    [InlineData("coverage-identity")]
    [InlineData("loss-identity")]
    [InlineData("conversion-success")]
    [InlineData("binder-attempts")]
    [InlineData("historical-raw-count")]
    [InlineData("historical-propagated-count")]
    public void CurrentConversionGuard_RejectsDiagnosticAndCoverageTampering(string mutation)
    {
        var (file, expected) = ReadCurrentDiagnosticSites().First(pair =>
            pair.Value.RawErrors.Length > 0 && pair.Value.PropagatedErrors.Length > 0);
        var historical = JsonSerializer.Deserialize<SortedDictionary<string, SourceCoverageRecord>>(
            File.ReadAllText(SourceCoveragePath()))![file];
        var expectedCoverage = ReadCurrentConversionExpectations().SourceCoverage[file];
        var measured = expectedCoverage;
        AssertCurrentSourceCoverage(file, historical, expectedCoverage, measured, expected, expected);
        var actual = expected with
        {
            RawErrors = expected.RawErrors.ToArray(),
            PropagatedErrors = expected.PropagatedErrors.ToArray()
        };
        var first = actual.RawErrors[0];
        switch (mutation)
        {
            case "code": actual.RawErrors[0] = first with { Code = "Calor9999" }; break;
            case "message": actual.RawErrors[0] = first with { Message = first.Message + " changed" }; break;
            case "start": actual.RawErrors[0] = first with { Start = first.Start + 1 }; break;
            case "end": actual.RawErrors[0] = first with { End = first.End + 1 }; break;
            case "line": actual.RawErrors[0] = first with { Line = first.Line + 1 }; break;
            case "column": actual.RawErrors[0] = first with { Column = first.Column + 1 }; break;
            case "span-text": actual.RawErrors[0] = first with { SpanText = first.SpanText + " changed" }; break;
            case "raw-count": actual = actual with { RawErrors = actual.RawErrors.Skip(1).ToArray() }; break;
            case "propagated-count":
                actual = actual with { PropagatedErrors = actual.PropagatedErrors.Skip(1).ToArray() }; break;
            case "propagated-message":
                actual.PropagatedErrors[0] = actual.PropagatedErrors[0] with { Message = "changed" }; break;
            case "source-hash": measured = measured with { SourceHash = "changed" }; break;
            case "coverage-identity": measured = measured with { ExactExpressionSourceIdentityHash = "changed" }; break;
            case "loss-identity": measured = measured with { LossIdentityHash = "changed" }; break;
            case "conversion-success":
                measured = measured with { ConversionReportedSuccess = !measured.ConversionReportedSuccess }; break;
            case "binder-attempts": measured = measured with { BinderAttempts = measured.BinderAttempts + 1 }; break;
            case "historical-raw-count":
                historical = historical with { BindingErrorCount = historical.BindingErrorCount + 1 }; break;
            case "historical-propagated-count":
                historical = historical with { PropagatedBindingErrorCount = historical.PropagatedBindingErrorCount + 1 }; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            AssertCurrentSourceCoverage(file, historical, expectedCoverage, measured, expected, actual));
    }

    [Fact]
    public void ExpressionInterop_IsOpaqueAndSurvivesSerialization()
    {
        const string source = "class C { int F() => Call(1); }";
        var start = source.IndexOf("Call(1)", StringComparison.Ordinal);
        var expression = new RawCSharpExpressionNode(new TextSpan(start, 7, 1, start + 1), "Call(1)");
        var module = MeasurementModule(expression);
        var coverage = MeasureSourceCoverage(module,
            Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source),
            source, "expression.cs", 1);
        Assert.Equal(1, coverage.OpaqueBoundaries);
        Assert.Equal(3, coverage.OpaqueSourceExpressions); // Invocation, callee, argument.
        Assert.Equal(0, coverage.ExactExpressionSourceSpans);

        // 0.30 (af5d914ab): native syntax has no inline raw C# expression form, and
        // the converter no longer builds RawCSharpExpressionNode; an expression it
        // cannot express natively is preserved at its member boundary instead (see
        // SelectedBranchMode_UsesRoslynBooleanConditions). So this node no longer
        // round-trips through CalorEmitter (which still prints the retired `§CS{}`
        // marker). The identity guard below is exercised directly; converted corpus
        // output, whose opaque boundaries are raw members, is reparsed in MeasureNative.
        AssertOpaqueSerializationPreserved(module, MeasurementModule(
            new RawCSharpExpressionNode(expression.Span, "Call(1)")), "expression.cs");
        Assert.Throws<Xunit.Sdk.TrueException>(() =>
            AssertOpaqueSerializationPreserved(module, MeasurementModule(), "dropped.cs"));
        Assert.Throws<Xunit.Sdk.TrueException>(() =>
            AssertOpaqueSerializationPreserved(module,
                MeasurementModule(new RawCSharpExpressionNode(expression.Span, "Call(2)")), "changed.cs"));
        Assert.Throws<Xunit.Sdk.TrueException>(() =>
            CollectOpaqueSpans(
                MeasurementModule(new RawCSharpExpressionNode(expression.Span, "Call(2)")),
                source, "misattributed.cs", new PreserveConversionCoverage()));
        Assert.Throws<Xunit.Sdk.TrueException>(() =>
            AssertOpaqueSerializationPreserved(
                MeasurementModule(new RawCSharpExpressionNode(default,
                    "F(\n#if A\n1\n#else\n2\n#endif\n)")),
                MeasurementModule(new RawCSharpExpressionNode(default,
                    "F(\n#if A\n3\n#else\n2\n#endif\n)")),
                "inactive-branch.cs"));
    }

    [Fact]
    public void SourceIdentityGuard_DetectsEqualCountSwapsAndNativeToOpaque()
    {
        const string source = "class C { int F() => 1 + 2; }";
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source);
        var literals = tree.GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>().ToArray();
        var first = literals[0].Span;
        var second = literals[1].Span;
        var firstSpan = new TextSpan(first.Start, first.Length, 1, first.Start + 1);
        var secondSpan = new TextSpan(second.Start, second.Length, 1, second.Start + 1);
        var before = MeasureSourceCoverage(MeasurementModule(new IntLiteralNode(firstSpan, 1)),
            tree, source, "identity.cs", 1);
        var swapped = MeasureSourceCoverage(MeasurementModule(new IntLiteralNode(secondSpan, 2)),
            tree, source, "identity.cs", 1);
        Assert.Equal(before.BinderAttempts, swapped.BinderAttempts);
        Assert.Equal(before.ExactExpressionSourceSpans, swapped.ExactExpressionSourceSpans);
        Assert.NotEqual(before.ExactExpressionSourceIdentityHash, swapped.ExactExpressionSourceIdentityHash);
        Assert.Equal(before.UnmappedSourceExpressions, swapped.UnmappedSourceExpressions);
        Assert.NotEqual(before.UnmappedSourceIdentityHash, swapped.UnmappedSourceIdentityHash);
        var opaque = MeasureSourceCoverage(MeasurementModule(new RawCSharpExpressionNode(firstSpan, "1")),
            tree, source, "identity.cs", 1);
        Assert.Equal(before.BinderAttempts, opaque.BinderAttempts);
        Assert.Equal(0, opaque.ExactExpressionSourceSpans);
        Assert.Equal(1, opaque.OpaqueSourceExpressions);
        Assert.NotEqual(before, opaque);
        var binarySpan = TextSpan.FromBounds(first.Start, second.End, 1, first.Start + 1);
        var mixed = MeasureSourceCoverage(MeasurementModule(
                new BinaryOperationNode(binarySpan, BinaryOperator.Add,
                    new RawCSharpExpressionNode(firstSpan, "1"), new IntLiteralNode(secondSpan, 2))),
            tree, source, "mixed.cs", 3);
        Assert.Equal(1, mixed.OpaqueSourceExpressions);
        Assert.Equal(2, mixed.ExactExpressionSourceSpans);
        Assert.Equal(1, mixed.ExactExpressionsWithOpaqueDescendants);
        Assert.Equal(mixed.SourceExpressions,
            mixed.ExactExpressionSourceSpans + mixed.OpaqueSourceExpressions + mixed.UnmappedSourceExpressions);

        var bindDiagnostics = new DiagnosticBag();
        new Binder(bindDiagnostics).Bind(MeasurementModule(new ReferenceNode(firstSpan, "missing")));
        var failedBinding = WithBindingCoverage(before, bindDiagnostics);
        Assert.True(failedBinding.BindingErrorCount > 0);
        Assert.NotEqual(WithBindingCoverage(before, new DiagnosticBag()), failedBinding);
        // #943 moved four identities; #1588 preserves five more explicit member identities.
        Assert.Equal(63, SourceCarrierCases.Value.Count);
        Assert.Equal(9, PreservedCarrierCases.Value.Count);
        Assert.Equal(47, SourceCarrierCases.Value.Count(c => c.SourceKind == "GenericName"));
        Assert.Equal(16, SourceCarrierCases.Value.Count(c => c.SourceKind == "ConditionalAccessExpression"));
        Assert.Equal(63, SourceCarrierCases.Value
            .Select(c => (c.File, c.SourceStart, c.SourceEnd)).Distinct().Count());
        Assert.Equal(72, SourceCarrierCases.Value.Concat(PreservedCarrierCases.Value)
            .Select(c => (c.File, c.SourceStart, c.SourceEnd)).Distinct().Count());
        var carrier = new SourceCarrierCase("identity.cs", first.Start, first.End,
            "NumericLiteralExpression", "1", nameof(IntLiteralNode), first.Start, first.End, "1");
        AssertSourceCarrierPreserved([new IntLiteralNode(firstSpan, 1)], source, carrier);
        Assert.Throws<Xunit.Sdk.TrueException>(() =>
            AssertSourceCarrierPreserved([new IntLiteralNode(firstSpan, 2)], source, carrier));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviouslyPreservedSourceCarrier_RequiresExactNativeOrPreservedIdentity(bool preserveMember)
    {
        var source = $$"""
            using System;
            public static class C
            {
                public static object Run(Func<int, bool> filter, int value)
                {
                    bool shouldRegister = filter?.Invoke(value) ?? true;
                    {{(preserveMember ? "bool Captured() => shouldRegister;" : "")}}
                    return new Tuple<bool, int>(item2: value, item1: {{(preserveMember ? "Captured()" : "shouldRegister")}});
                }
            }
            """;
        var conditional = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)
            .GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ConditionalAccessExpressionSyntax>().Single();
        var carrier = new SourceCarrierCase("named-constructor.cs",
            conditional.Span.Start, conditional.Span.End, "ConditionalAccessExpression",
            conditional.ToString(), nameof(ExpressionCallNode),
            conditional.WhenNotNull.Span.Start, conditional.WhenNotNull.Span.End,
            conditional.ToString());
        var conversion = new Compiler.Migration.CSharpToCalorConverter(
            new Compiler.Migration.ConversionOptions
            {
                Fidelity = Compiler.Migration.ConversionFidelity.Lossy,
                PreprocessorMode = Compiler.Migration.PreprocessorConversionMode.SelectActiveBranchLossy
            }).Convert(source);
        Assert.NotNull(conversion.Ast);
        AssertSourceCarrierPreservedOrInMember(conversion.Ast, source, carrier);
        if (preserveMember)
            Assert.Single(Walk(conversion.Ast).OfType<CSharpInteropBlockNode>());
        else
        {
            Assert.Empty(OpaqueCodeIdentities(conversion.Ast));
            Assert.Equal(["item2", "item1"],
                Assert.Single(Walk(conversion.Ast).OfType<NewExpressionNode>()).ArgumentNames);
        }

        var span = new TextSpan(carrier.CarrierStart,
            carrier.CarrierEnd - carrier.CarrierStart, 1, 1);
        var native = new ExpressionCallNode(span,
            new NullConditionalNode(default, new ReferenceNode(default, "filter"), "Invoke"),
            [new ReferenceNode(default, "value")]);
        AssertSourceCarrierPreservedOrInMember(MeasurementModule(native), source, carrier);
        foreach (var invalid in new[]
        {
            MeasurementModule(),
            MeasurementModule(new RawCSharpExpressionNode(span, carrier.CarrierCode)),
            MeasurementModule(new ExpressionCallNode(default, native.TargetExpression, native.Arguments)),
            MeasurementModule(new ExpressionCallNode(span, native.TargetExpression,
                [new ReferenceNode(default, "other")])),
            MeasurementModule(new ExpressionCallNode(span,
                new FieldAccessNode(default, new ReferenceNode(default, "filter"), "Invoke"),
                native.Arguments))
        })
            Assert.Throws<Xunit.Sdk.TrueException>(() =>
                AssertSourceCarrierPreservedOrInMember(invalid, source, carrier));
    }

    [Theory]
    [InlineData("return gate && Check();")]
    [InlineData("return gate || Check();")]
    [InlineData("return gate ? Check() : false;")]
    public void NativeMeasurementControls_RejectInteropAndEmitterFallback(string body)
    {
        var conversion = new Compiler.Migration.CSharpToCalorConverter().Convert(
            "public static class C { static bool Check() => true; "
            + "public static bool Run(bool gate) { " + body + " } }");
        Assert.True(conversion.Success, string.Join("; ", conversion.Issues));
        Assert.DoesNotContain(conversion.Losses, loss =>
            loss.Kind is Compiler.Migration.ConversionLossKind.InteropPreserved
                or Compiler.Migration.ConversionLossKind.EmitterFallback);
        Assert.NotNull(conversion.Ast);
        Assert.Empty(OpaqueCodeIdentities(conversion.Ast));
        var diagnostics = new DiagnosticBag();
        var reparsed = new Parser(new Lexer(conversion.CalorSource!, diagnostics)
            .TokenizeAllForParser(), diagnostics).Parse();
        Assert.False(diagnostics.HasErrors);
        Assert.Empty(OpaqueCodeIdentities(reparsed));
    }

    private static ModuleNode MeasurementModule(params ExpressionNode[] expressions) =>
        new(default, "m1", "Measurement", [],
            [new FunctionNode(default, "f1", "Run", Visibility.Public, [],
                new OutputNode(default, "i32"), null,
                expressions.Select(expression =>
                    (StatementNode)new ReturnStatementNode(expression.Span, expression)).ToArray(),
                new AttributeCollection())],
            new AttributeCollection());

    [Fact]
    public void SelectedBranchMode_UsesRoslynBooleanConditions()
    {
        const string source = """
            #if A && !B
            public class SelectedAB { }
            #elif C || D
            public class SelectedCD { }
            #else
            public class SelectedFallback { }
            #endif
            """;

        AssertSelection([], "SelectedFallback");
        AssertSelection(["A"], "SelectedAB");
        AssertSelection(["A", "B"], "SelectedFallback");
        AssertSelection(["C"], "SelectedCD");
        AssertSelection(["D"], "SelectedCD");

        // Stripping deletes text: conversion spans cannot be applied to the original file.
        const string shiftedSource = """
            #if NOT_DEFINED
            public class RemovedPrefix { public int LongEnoughToShiftEveryOffset() => 12345; }
            #endif
            public class Kept
            {
                public static bool Run(bool gate) => gate && int.TryParse("1", out var value);
            }
            """;
        var options = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview,
            Microsoft.CodeAnalysis.DocumentationMode.Parse,
            Microsoft.CodeAnalysis.SourceCodeKind.Regular,
            preprocessorSymbols: Array.Empty<string>());
        var selected = Compiler.Migration.PreprocessorStripper
            .SelectActiveBranchLossy(shiftedSource, options).Source;
        var originalInvocation = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(shiftedSource, options)
            .GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().Single();
        var selectedInvocation = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(selected, options)
            .GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().Single();
        Assert.NotEqual(originalInvocation.Span.Start, selectedInvocation.Span.Start);
        var shiftedCoverage = new NativeConversionCoverage();
        MeasureNative("offset-shift.cs", shiftedSource, shiftedCoverage);
        var identityCoverage = new NativeConversionCoverage();
        MeasureNative("offset-selected.cs", selected, identityCoverage);
        var shifted = Assert.IsType<SourceCoverageRecord>(shiftedCoverage.LastSourceCoverage);
        var identity = Assert.IsType<SourceCoverageRecord>(identityCoverage.LastSourceCoverage);
        Assert.Equal(Hash(shiftedSource), shifted.SourceHash);
        Assert.Equal(Hash(selected), shifted.SelectedSourceHash);
        Assert.NotEqual(shifted.SourceHash, shifted.SelectedSourceHash);
        Assert.Equal(identity.SourceHash, identity.SelectedSourceHash);
        Assert.Equal(1, shifted.OpaqueBoundaries);
        // 0.30 (af5d914ab): native syntax has no inline raw C# expression, so the
        // out-var call inside `&&` (conditional-expression-hoisting) is preserved at
        // its member boundary, not as the invocation alone: the opaque expressions are
        // every expression of the selected method (its types, `&&`, `gate`, the call).
        var selectedMethod = Assert.Single(selectedInvocation.Ancestors()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>());
        Assert.Equal(selectedMethod.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax>().Count(),
            shifted.OpaqueSourceExpressions);
        Assert.Equal(identity.OpaqueSourceExpressionIdentityHash, shifted.OpaqueSourceExpressionIdentityHash);
        Assert.Equal(identity.OpaqueBoundaryIdentityHash, shifted.OpaqueBoundaryIdentityHash);
        Assert.Equal(identity.ExactExpressionSourceIdentityHash, shifted.ExactExpressionSourceIdentityHash);

        static void AssertSelection(
            IReadOnlyList<string> symbols,
            string expected)
        {
            var parseOptions =
                new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
                    Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview,
                    Microsoft.CodeAnalysis.DocumentationMode.Parse,
                    Microsoft.CodeAnalysis.SourceCodeKind.Regular,
                    preprocessorSymbols: symbols);
            var result =
                new Compiler.Migration.CSharpToCalorConverter(
                    new Compiler.Migration.ConversionOptions
                    {
                        Fidelity =
                            Compiler.Migration.ConversionFidelity.Lossy,
                        PreprocessorMode =
                            Compiler.Migration.PreprocessorConversionMode
                                .SelectActiveBranchLossy,
                        ParseOptions = parseOptions,
                        ModuleName = "Selection"
                    }).Convert(source, "Selection.cs");
            Assert.True(
                result.Success,
                string.Join("; ", result.Issues.Select(issue => issue.Message)));
            Assert.Contains(expected, result.CalorSource);
            foreach (var other in new[]
                     {
                         "SelectedAB",
                         "SelectedCD",
                         "SelectedFallback"
                     }.Where(name => name != expected))
                Assert.DoesNotContain(other, result.CalorSource);
        }
    }

    private static void MeasureNative(
        string file,
        string source,
        NativeConversionCoverage coverage)
    {
        coverage.FilesSeen++;
        coverage.LastSourceCoverage = null;
        coverage.LastBindingSites = null;
        coverage.LastRefusal = null;
        var parseOptions = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview,
            Microsoft.CodeAnalysis.DocumentationMode.Parse,
            Microsoft.CodeAnalysis.SourceCodeKind.Regular,
            preprocessorSymbols: Array.Empty<string>());
        Compiler.Migration.ConversionResult conversion;
        try
        {
            conversion = new Compiler.Migration.CSharpToCalorConverter(
                new Compiler.Migration.ConversionOptions
                {
                    Fidelity = Compiler.Migration.ConversionFidelity.Lossy,
                    PreprocessorMode = Compiler.Migration.PreprocessorConversionMode
                        .SelectActiveBranchLossy,
                    ParseOptions = parseOptions,
                    DefinedSymbols = Array.Empty<string>(),
                    ModuleName = "Leg2",
                    GracefulFallback = true,
                    AutoGenerateIds = true
                }).Convert(source, Path.GetFileName(file));
        }

        catch
        {
            coverage.ConvertExceptions++;
            return;
        }
        if (string.IsNullOrEmpty(conversion.CalorSource))
        {
            coverage.EmptyOutput++;
            coverage.LastRefusal = RefusalOf(conversion, file);
            return;
        }
        var diagnostics = new DiagnosticBag();
        var module = new Parser(
            new Lexer(RawCSharpFrame.NormalizeLineEndings(conversion.CalorSource), diagnostics)
                .TokenizeAllForParser(),
            diagnostics).Parse();
        if (diagnostics.HasErrors)
        {
            coverage.OutputParseFailures++;
            Console.WriteLine($"Native conversion output parse failure for {file}: "
                + string.Join("\n", diagnostics.Errors));
            return;
        }
        var bindDiagnostics = new DiagnosticBag();
        var binder = new Binder(bindDiagnostics);
        binder.Bind(module);
        coverage.LastBindingSites = CaptureBindingSites(bindDiagnostics,
            RawCSharpFrame.NormalizeLineEndings(conversion.CalorSource));
        Assert.NotNull(conversion.Ast);
        // Branch selection removes trivia/text and shifts offsets. Conversion AST spans
        // belong to this selected source, not the original file.
        var selectedSource = Compiler.Migration.PreprocessorStripper
            .SelectActiveBranchLossy(source, parseOptions).Source;
        var sourceTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(selectedSource, parseOptions);
        var serializedOpaque = OpaqueCodeIdentities(module).ToArray();
        coverage.LastSourceCoverage = WithBindingCoverage(MeasureSourceCoverage(
            conversion.Ast, sourceTree, selectedSource, file, binder.ExpressionsBound) with
        {
            SourceHash = Hash(source),
            SelectedSourceHash = Hash(selectedSource),
            SerializedOpaqueBoundaries = serializedOpaque.Length,
            SerializedOpaqueCodeHash = HashIdentities(serializedOpaque),
            ConversionReportedSuccess = conversion.Success,
            LossIdentityHash = HashIdentities(conversion.Losses
                .Select(loss => $"{loss.Kind}:{loss.Line}:{loss.Feature}:{loss.Description}")
                .Order(StringComparer.Ordinal))
        }, bindDiagnostics);
        AssertSourceCarriersPreserved(conversion.Ast, selectedSource, file);
        AssertOpaqueSerializationPreserved(conversion.Ast, module, file);
        coverage.ConvertedAndBound++;
        coverage.RoslynSelectedAttempted +=
            binder.ExpressionsBound;
        coverage.Incomplete += bindDiagnostics.Count(diagnostic =>
            diagnostic.Code == DiagnosticCode.AnalysisIncomplete);
    }

    private static void MeasurePreserve(
        string file,
        string source,
        Microsoft.CodeAnalysis.CSharp.CSharpParseOptions parseOptions,
        PreserveConversionCoverage coverage,
        HashSet<string> opaqueIdentities,
        HashSet<string> unconvertedIdentities)
    {
        coverage.FilesSeen++;
        Compiler.Migration.ConversionResult? conversion = null;
        var unconverted = false;
        try
        {
            conversion = new Compiler.Migration.CSharpToCalorConverter(
                new Compiler.Migration.ConversionOptions
                {
                    Fidelity = Compiler.Migration.ConversionFidelity.Lossless,
                    PreprocessorMode = Compiler.Migration.PreprocessorConversionMode
                        .PreserveAllBranches,
                    ParseOptions = parseOptions,
                    DefinedSymbols = Array.Empty<string>(),
                    ModuleName = "Leg2",
                    GracefulFallback = true,
                    AutoGenerateIds = true,
                    ValidateRoundTripCSharp = false
                }).Convert(source, Path.GetFileName(file));
        }
        catch
        {
            coverage.ConvertExceptions++;
            unconverted = true;
        }

        if (conversion?.Ast != null)
        {
            var spans = CollectOpaqueSpans(conversion.Ast, source, file, coverage);
            var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source, parseOptions);
            var root = tree.GetRoot();
            foreach (var span in spans)
            {
                var identity = $"{Path.GetFullPath(file)}:{span.Start}:{span.End}";
                Assert.True(opaqueIdentities.Add(identity),
                    $"Duplicate opaque identity: {identity}");
                coverage.OpaqueBoundaries++;
                var target = Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                    span.Start, span.End);
                coverage.OpaqueExpressions += root.DescendantNodes()
                    .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax>()
                    .Count(expression => target.Contains(expression.Span));
            }
        }

        if (string.IsNullOrEmpty(conversion?.CalorSource))
        {
            coverage.EmptyOutput++;
            unconverted = true;
        }
        else
        {
            var diagnostics = new DiagnosticBag();
            var reparsed = new Parser(
                new Lexer(conversion.CalorSource, diagnostics).TokenizeAllForParser(),
                diagnostics).Parse();
            if (diagnostics.HasErrors)
            {
                coverage.OutputParseFailures++;
                unconverted = true;
            }
            else if (conversion.Ast != null)
                AssertOpaqueSerializationPreserved(conversion.Ast, reparsed, file);
        }
        if (conversion is { Success: false })
            unconverted = true;
        if (unconverted)
        {
            coverage.UnconvertedFiles++;
            var identity = $"{Path.GetFullPath(file)}:0:{source.Length}";
            Assert.True(unconvertedIdentities.Add(identity),
                $"Duplicate unconverted identity: {identity}");
        }
    }

    private static IReadOnlyList<(int Start, int End)> CollectOpaqueSpans(
        Calor.Compiler.Ast.ModuleNode module,
        string source,
        string file,
        PreserveConversionCoverage coverage)
    {
        var entries = new List<(Calor.Compiler.Ast.AstNode Node, string Code)>();
        var stack = new Stack<Calor.Compiler.Ast.AstNode>();
        var seen = new HashSet<Calor.Compiler.Ast.AstNode>(
            ReferenceEqualityComparer.Instance);
        stack.Push(module);
        while (stack.TryPop(out var node))
        {
            if (!seen.Add(node))
                continue;
            switch (node)
            {
                case Calor.Compiler.Ast.CSharpInteropBlockNode interop:
                    entries.Add((node, interop.CSharpCode));
                    break;
                case Calor.Compiler.Ast.RawCSharpNode raw:
                    entries.Add((node, raw.CSharpCode));
                    break;
                case Calor.Compiler.Ast.RawCSharpExpressionNode expression:
                    entries.Add((node, expression.CSharpCode));
                    break;
            }
            foreach (var child in Calor.Compiler.Analysis.RecursiveAstWalker
                         .GetAllChildren(node))
                stack.Push(child);
        }

        var used = new List<(int Start, int End)>();
        foreach (var entry in entries
                     .OrderByDescending(entry => entry.Node.Span.Length)
                     .ThenByDescending(entry => entry.Code.Length))
        {
            var mapped = TryMapOpaqueSpan(entry.Node, entry.Code, source, used);
            if (mapped == null)
            {
                coverage.OpaqueUnmapped++;
                continue;
            }
            if (entry.Node is RawCSharpExpressionNode)
                AssertRawExpressionSourcePreserved(
                    entry.Code, source[mapped.Value.Start..mapped.Value.End], file);
            if (used.Any(existing => mapped.Value.Start >= existing.Start
                && mapped.Value.End <= existing.End))
                continue;
            Assert.False(used.Any(existing => mapped.Value.Start < existing.End
                && mapped.Value.End > existing.Start),
                $"Partially overlapping opaque spans in {file}: "
                + $"{mapped.Value.Start}..{mapped.Value.End}");
            used.Add(mapped.Value);
        }
        return used.OrderBy(span => span.Start).ToArray();
    }

    private static (int Start, int End)? TryMapOpaqueSpan(
        Calor.Compiler.Ast.AstNode node,
        string code,
        string source,
        IReadOnlyList<(int Start, int End)> used)
    {
        if (node.Span.Length > 0
            && node.Span.Start >= 0
            && node.Span.End <= source.Length)
        {
            var span = (node.Span.Start, node.Span.End);
            return span;
        }
        foreach (var candidate in new[] { code, code.Trim() }
                     .Where(candidate => candidate.Length > 0)
                     .Distinct(StringComparer.Ordinal))
        {
            var search = 0;
            while (search <= source.Length - candidate.Length)
            {
                var start = source.IndexOf(candidate, search, StringComparison.Ordinal);
                if (start < 0)
                    break;
                var span = (Start: start, End: start + candidate.Length);
                if (!used.Any(existing =>
                        span.Start < existing.End
                        && span.End > existing.Start)
                    || used.Any(existing =>
                        span.Start >= existing.Start
                        && span.End <= existing.End))
                    return span;
                search = start + 1;
            }
        }
        return null;
    }

    private const int LegacySourceOrderAttempted = 18005;

    private static void AssertRawExpressionSourcePreserved(string code, string source, string file)
    {
        static IEnumerable<string> Tokens(string text)
        {
            var expression = Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseExpression(text);
            Assert.False(expression.ContainsDiagnostics, "Opaque expression must parse in full.");
            while (expression is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
                expression = parenthesized.Expression;
            return expression.DescendantTokens().Select(token => $"{token.RawKind}:{token.Text}");
        }

        Assert.True(Tokens(code).SequenceEqual(Tokens(source)),
            $"Opaque expression is not the source expression at its recorded span in {file}.");
    }

    // Exact source-span matches are provenance, not a semantic-fidelity certificate:
    // some callees live in strings and generated references can reuse source spans.
    // Pinning identities (not only cardinalities) detects loss/swaps even at equal totals.
    private static SourceCoverageRecord MeasureSourceCoverage(
        ModuleNode module,
        Microsoft.CodeAnalysis.SyntaxTree sourceTree,
        string source,
        string file,
        int binderAttempts)
    {
        var opaqueCoverage = new PreserveConversionCoverage();
        var opaque = CollectOpaqueSpans(module, source, file, opaqueCoverage);
        Assert.Equal(0, opaqueCoverage.OpaqueUnmapped);
        var mapped = Walk(module).OfType<ExpressionNode>()
            .Where(node => node is not RawCSharpExpressionNode)
            .Select(node => (node.Span.Start, node.Span.End)).ToHashSet();
        var expressions = sourceTree.GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax>()
            .ToArray();
        var representedIdentities = new List<string>();
        var opaqueIdentities = new List<string>();
        var unmappedIdentities = new List<string>();
        var mixedIdentities = new List<string>();
        foreach (var expression in expressions)
        {
            var identity = $"{expression.Span.Start}:{expression.Span.End}:{expression.RawKind}";
            if (opaque.Any(span =>
                    span.Start <= expression.Span.Start && span.End >= expression.Span.End))
                opaqueIdentities.Add(identity);
            else if (mapped.Contains((expression.Span.Start, expression.Span.End)))
            {
                representedIdentities.Add(identity);
                if (opaque.Any(span =>
                        expression.Span.Start <= span.Start && expression.Span.End >= span.End))
                    mixedIdentities.Add(identity);
            }
            else
                unmappedIdentities.Add(identity);
        }
        return new SourceCoverageRecord(
            Hash(source), binderAttempts, expressions.Length,
            representedIdentities.Count, HashIdentities(representedIdentities),
            opaqueIdentities.Count, HashIdentities(opaqueIdentities),
            opaque.Count, HashIdentities(opaque.Select(span => $"{span.Start}:{span.End}")))
        {
            UnmappedSourceExpressions = unmappedIdentities.Count,
            UnmappedSourceIdentityHash = HashIdentities(unmappedIdentities),
            ExactExpressionsWithOpaqueDescendants = mixedIdentities.Count,
            MixedExpressionSourceIdentityHash = HashIdentities(mixedIdentities)
        };
    }

    private static SourceCoverageRecord WithBindingCoverage(
        SourceCoverageRecord coverage, DiagnosticBag diagnostics)
    {
        static string ErrorIdentities(DiagnosticBag bag) => HashIdentities(bag.Errors
            .Select(error => $"{error.Code}:{error.Span.Start}:{error.Span.End}:{error.Message}")
            .Order(StringComparer.Ordinal));
        var propagated = new DiagnosticBag();
        BindingDiagnosticPolicy.PropagateCompilationErrors(diagnostics, propagated);
        return coverage with
        {
            BindingErrorCount = diagnostics.Errors.Count(),
            BindingErrorIdentityHash = ErrorIdentities(diagnostics),
            PropagatedBindingErrorCount = propagated.Errors.Count(),
            PropagatedBindingErrorIdentityHash = ErrorIdentities(propagated)
        };
    }

    private static BindingDiagnosticSites CaptureBindingSites(DiagnosticBag diagnostics, string serialized)
    {
        BindingErrorSite[] Sites(DiagnosticBag bag) => bag.Errors.Select(error => new BindingErrorSite(
            error.Code, error.Span.Start, error.Span.End, error.Span.Line, error.Span.Column,
            error.Message, serialized[error.Span.Start..error.Span.End])).ToArray();
        var propagated = new DiagnosticBag();
        BindingDiagnosticPolicy.PropagateCompilationErrors(diagnostics, propagated);
        return new BindingDiagnosticSites(Sites(diagnostics), Sites(propagated));
    }

    private static void AssertSourceCarriersPreserved(ModuleNode module, string source, string file)
    {
        var relative = Path.GetRelativePath(Path.Combine(RepoRoot(), "bench", "corpus"), file)
            .Replace('\\', '/');
        var nodes = Walk(module).OfType<ExpressionNode>().ToArray();
        var current = CurrentSourceCarriers.Value.Where(c => c.Original.File == relative).ToArray();
        var bindingModel = current.Length == 0 ? null : CreateCarrierBindingModel(module);
        Assert.Multiple(SourceCarrierCases.Value.Where(c => c.File == relative)
            .Select(evidence => (Action)(() =>
            {
                var compatibility = current.SingleOrDefault(c => c.Original == evidence);
                var moved = CarrierDispositions.Value.Cases.SingleOrDefault(c => c.File == evidence.File
                    && c.SourceStart == evidence.SourceStart && c.SourceEnd == evidence.SourceEnd);
                if (moved is not null)
                    AssertCarrierDisposition(module, nodes, source, evidence, moved);
                else if (compatibility is null)
                    AssertSourceCarrierPreserved(nodes, source, evidence);
                else
                    AssertCurrentSourceCarrier(module, source, evidence, compatibility, bindingModel!);
            }))
            .ToArray());
        foreach (var evidence in PreservedCarrierCases.Value.Where(c => c.File == relative))
            AssertSourceCarrierPreservedOrInMember(module, source, evidence);
    }

    /// <summary>
    /// A registered 0.30 move of one carrier identity. <c>preserved-member</c>: the exact source
    /// expression is inside a member kept as C#, and no native carrier of the original kind and
    /// span survives beside it. <c>native-carrier</c>: a native node of the stated kind, span
    /// and emitted tokens carries the source expression.
    /// </summary>
    private static void AssertCarrierDisposition(ModuleNode module, IReadOnlyList<ExpressionNode> nodes,
        string source, SourceCarrierCase evidence, CarrierDisposition moved)
    {
        Assert.Equal(evidence.SourceExpression, source[evidence.SourceStart..evidence.SourceEnd]);
        switch (moved.Disposition)
        {
            case "preserved-member":
                Assert.True(Walk(module).OfType<CSharpInteropBlockNode>().Any(block =>
                        block.CSharpCode.Contains(evidence.SourceExpression, StringComparison.Ordinal)),
                    $"Carrier for {evidence.File}:{evidence.SourceStart}..{evidence.SourceEnd} is pinned as "
                    + "preserved in a C# member, but no preserved member contains the source expression.");
                Assert.DoesNotContain(nodes, node => node.GetType().Name == evidence.CarrierKind
                    && node.Span.Start == evidence.CarrierStart && node.Span.End == evidence.CarrierEnd);
                break;
            case "native-carrier":
                AssertSourceCarrierPreserved(nodes, source, evidence with
                {
                    CarrierKind = moved.CarrierKind!,
                    CarrierStart = moved.CarrierStart!.Value,
                    CarrierEnd = moved.CarrierEnd!.Value,
                    CarrierCode = moved.CarrierCode!
                });
                break;
            default:
                Assert.Fail($"Unknown carrier disposition '{moved.Disposition}'.");
                break;
        }
    }

    /// <summary>
    /// The sorted, distinct features of a refused conversion's errors (the Calor0270 leg's rule).
    /// </summary>
    private static string RefusalOf(Compiler.Migration.ConversionResult conversion, string file)
    {
        var features = conversion.Issues
            .Where(issue => issue.Severity == Compiler.Migration.ConversionIssueSeverity.Error)
            .Select(issue => issue.Feature ?? "unattributed")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.True(features.Length > 0, $"Empty conversion without a conversion error: {file}");
        return string.Join(",", features);
    }

    private static SemanticModel CreateCarrierBindingModel(ModuleNode module)
    {
        var tree = CSharpSyntaxTree.ParseText(new Compiler.CodeGen.CSharpEmitter().Emit(module));
        return CSharpCompilation.Create("CurrentCarrierBindings", [tree],
                Compiler.CodeGen.GeneratedCSharpCompiler.References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .GetSemanticModel(tree);
    }

    private static void AssertCurrentCarrierTokenTransition(CurrentSourceCarrier current)
    {
        var before = OpaqueTokens(current.Original.CarrierCode).ToArray();
        var after = OpaqueTokens(current.CurrentCarrierCode).ToArray();
        Assert.Equal(before.Length, after.Length);
        Assert.NotEqual(current.OriginalGeneratedName, current.CurrentGeneratedName);
        var originalIdentifier = $"{(int)SyntaxKind.IdentifierToken}:{current.OriginalGeneratedName}";
        var currentIdentifier = $"{(int)SyntaxKind.IdentifierToken}:{current.CurrentGeneratedName}";
        Assert.Equal(current.DeclarationKind == "VarPattern" ? 2 : 1,
            before.Count(token => token == originalIdentifier));
        for (var index = 0; index < before.Length; index++)
            Assert.Equal(before[index] == originalIdentifier ? currentIdentifier : before[index], after[index]);
    }

    private static void AssertCurrentSourceCarrier(
        ModuleNode module, string source, SourceCarrierCase original, CurrentSourceCarrier current,
        SemanticModel bindingModel)
    {
        Assert.Equal(original, current.Original);
        AssertCurrentCarrierTokenTransition(current);
        AssertSourceCarrierPreserved(Walk(module).OfType<ExpressionNode>().ToArray(), source,
            original with { CarrierCode = current.CurrentCarrierCode });
        var sourceRoot = CSharpSyntaxTree.ParseText(source).GetRoot();
        Assert.Single(sourceRoot.DescendantNodes().OfType<ExpressionSyntax>().Where(node =>
            node.Span.Start == original.SourceStart && node.Span.End == original.SourceEnd
            && node.Kind().ToString() == original.SourceKind));
        Assert.Equal(current.SourceOperation, source[current.SourceOperationStart..current.SourceOperationEnd]);
        Assert.Single(sourceRoot.DescendantNodes().OfType<ExpressionSyntax>().Where(node =>
            node.Span.Start == current.SourceOperationStart && node.Span.End == current.SourceOperationEnd
            && node.Kind().ToString() == current.SourceOperationKind));

        var emittedRoot = bindingModel.SyntaxTree.GetRoot();
        var emittedCarrier = Assert.Single(emittedRoot.DescendantNodes().OfType<ExpressionSyntax>()
            .Where(node => OpaqueTokens(node.ToString()).SequenceEqual(OpaqueTokens(current.CurrentCarrierCode))));
        ISymbol? declarationSymbol;
        if (current.DeclarationKind == nameof(BindStatementNode))
        {
            var binding = Assert.Single(Walk(module).OfType<BindStatementNode>()
                .Where(node => node.Name == current.CurrentGeneratedName));
            Assert.Equal(current.DeclarationStart, binding.Span.Start);
            Assert.Equal(current.DeclarationEnd, binding.Span.End);
            Assert.Equal(OpaqueTokens(current.DeclarationCode),
                OpaqueTokens(binding.Accept(new Compiler.CodeGen.CSharpEmitter())));
            Assert.NotNull(binding.Initializer);
            Assert.Equal(current.OperationCarrierKind, binding.Initializer.GetType().Name);
            Assert.Equal(current.SourceOperationStart, binding.Initializer.Span.Start);
            Assert.Equal(current.SourceOperationEnd, binding.Initializer.Span.End);
            Assert.Equal(OpaqueTokens(current.SourceOperation),
                OpaqueTokens(binding.Initializer.Accept(new Compiler.CodeGen.CSharpEmitter())));
            var emittedDeclaration = Assert.Single(emittedRoot.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                .Where(node => node.Identifier.ValueText == current.CurrentGeneratedName));
            Assert.Equal(OpaqueTokens(current.DeclarationCode),
                OpaqueTokens(Assert.IsType<LocalDeclarationStatementSyntax>(emittedDeclaration.Parent?.Parent).ToString()));
            declarationSymbol = bindingModel.GetDeclaredSymbol(emittedDeclaration);
        }
        else
        {
            Assert.Equal("VarPattern", current.DeclarationKind);
            Assert.Null(current.DeclarationStart);
            Assert.Null(current.DeclarationEnd);
            Assert.Null(current.OperationCarrierKind);
            var capture = Assert.Single(emittedCarrier.DescendantNodesAndSelf().OfType<IsPatternExpressionSyntax>());
            Assert.Equal(OpaqueTokens(current.DeclarationCode), OpaqueTokens(capture.ToString()));
            Assert.Equal(OpaqueTokens(current.SourceOperation), OpaqueTokens(capture.Expression.ToString()));
            var designation = Assert.IsType<SingleVariableDesignationSyntax>(
                Assert.IsType<VarPatternSyntax>(capture.Pattern).Designation);
            Assert.Equal(current.CurrentGeneratedName, designation.Identifier.ValueText);
            declarationSymbol = bindingModel.GetDeclaredSymbol(designation);
        }
        var local = Assert.IsAssignableFrom<ILocalSymbol>(declarationSymbol);
        var reference = Assert.Single(emittedCarrier.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Where(node => node.Identifier.ValueText == current.CurrentGeneratedName));
        Assert.True(SymbolEqualityComparer.Default.Equals(local, bindingModel.GetSymbolInfo(reference).Symbol),
            "The renamed carrier reference must resolve to its actual source-corresponding local declaration.");
    }

    private static void AssertSourceCarrierPreservedOrInMember(
        ModuleNode module, string source, SourceCarrierCase evidence)
    {
        Assert.Equal(evidence.SourceExpression, source[evidence.SourceStart..evidence.SourceEnd]);
        if (Walk(module).OfType<CSharpInteropBlockNode>().Any(block =>
                block.CSharpCode.Contains(evidence.SourceExpression, StringComparison.Ordinal)))
            return;

        // New native support must restore the registered kind, span and emitted tokens.
        // Aggregate source/opacity equalities remain independent of this identity check.
        AssertSourceCarrierPreserved(Walk(module).OfType<ExpressionNode>().ToArray(), source, evidence);
    }

    private static void AssertSourceCarrierPreserved(
        IReadOnlyList<ExpressionNode> nodes, string source, SourceCarrierCase evidence)
    {
        Assert.Equal(evidence.SourceExpression, source[evidence.SourceStart..evidence.SourceEnd]);
        var candidates = nodes.Where(node => node.GetType().Name == evidence.CarrierKind
            && node.Span.Start == evidence.CarrierStart && node.Span.End == evidence.CarrierEnd);
        Assert.True(candidates.Any(node => OpaqueTokens(
                node.Accept(new Compiler.CodeGen.CSharpEmitter()))
            .SequenceEqual(OpaqueTokens(evidence.CarrierCode))),
            $"Source carrier disappeared or changed for {evidence.File}:"
            + $"{evidence.SourceStart}..{evidence.SourceEnd} ({evidence.SourceKind}). "
            + "Resolve the source operation explicitly; regenerating aggregate coverage is not sufficient. "
            + "Current source-region carriers: " + string.Join("; ",
                nodes.Where(node => node.Span.Start >= evidence.SourceStart
                    && node.Span.Start < evidence.SourceEnd).Select(node =>
                    $"{node.GetType().Name} {node.Span.Start}..{node.Span.End}: "
                    + node.Accept(new Compiler.CodeGen.CSharpEmitter()))));
    }

    private static void AssertOpaqueSerializationPreserved(
        ModuleNode converted, ModuleNode reparsed, string file)
    {
        // The emitter can introduce additional raw expressions. They are separately
        // pinned in SourceCoverageRecord, never silently counted as native source.
        var remaining = OpaqueCodeIdentities(reparsed).ToList();
        foreach (var identity in OpaqueCodeIdentities(converted))
            Assert.True(remaining.Remove(identity),
                $"Opaque C# changed or disappeared during Calor serialization in {file}.");
    }

    private static IEnumerable<string> OpaqueCodeIdentities(ModuleNode module) =>
        Walk(module).Select(node => node switch
                {
                    RawCSharpExpressionNode expression => expression.CSharpCode,
                    RawCSharpNode statement => statement.CSharpCode,
                    CSharpInteropBlockNode block => block.CSharpCode,
                    _ => null
                })
                .Where(code => code != null)
                .Select(code => HashIdentities(OpaqueTokens(code!)))
                .Order(StringComparer.Ordinal);

    private static IEnumerable<string> OpaqueTokens(string code)
    {
        static IEnumerable<string> Directives(Microsoft.CodeAnalysis.SyntaxTriviaList triviaList) =>
            triviaList.Where(trivia => trivia.IsDirective
                    || trivia.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.DisabledTextTrivia)
                .Select(trivia =>
                    $"trivia:{trivia.RawKind}:{trivia.ToFullString().Replace("\r\n", "\n").Trim()}");

        foreach (var token in Microsoft.CodeAnalysis.CSharp.SyntaxFactory.ParseTokens(code))
        {
            foreach (var trivia in Directives(token.LeadingTrivia))
                yield return trivia;
            yield return $"{token.RawKind}:{token.Text}";
            foreach (var trivia in Directives(token.TrailingTrivia))
                yield return trivia;
        }
    }

    private static IEnumerable<AstNode> Walk(AstNode root)
    {
        var stack = new Stack<AstNode>();
        var seen = new HashSet<AstNode>(ReferenceEqualityComparer.Instance);
        stack.Push(root);
        while (stack.TryPop(out var node))
        {
            if (!seen.Add(node))
                continue;
            yield return node;
            foreach (var child in Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node))
                stack.Push(child);
        }
    }

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string HashIdentities(IEnumerable<string> identities) =>
        Hash(string.Join("\n", identities));

    private sealed record SourceCoverageRecord(
        string SourceHash,
        int BinderAttempts,
        int SourceExpressions,
        int ExactExpressionSourceSpans,
        string ExactExpressionSourceIdentityHash,
        int OpaqueSourceExpressions,
        string OpaqueSourceExpressionIdentityHash,
        int OpaqueBoundaries,
        string OpaqueBoundaryIdentityHash,
        int SerializedOpaqueBoundaries = 0,
        string SerializedOpaqueCodeHash = "",
        string LossIdentityHash = "",
        bool ConversionReportedSuccess = false,
        string SelectedSourceHash = "",
        int BindingErrorCount = 0,
        string BindingErrorIdentityHash = "",
        int PropagatedBindingErrorCount = 0,
        string PropagatedBindingErrorIdentityHash = "",
        int UnmappedSourceExpressions = 0,
        string UnmappedSourceIdentityHash = "",
        int ExactExpressionsWithOpaqueDescendants = 0,
        string MixedExpressionSourceIdentityHash = "");

    private sealed record BindingErrorSite(
        string Code, int Start, int End, int Line, int Column, string Message, string SpanText);

    private sealed record BindingDiagnosticSites(
        BindingErrorSite[] RawErrors, BindingErrorSite[] PropagatedErrors);

    private sealed record SourceCarrierEvidence(IReadOnlyList<SourceCarrierCase> Cases, IReadOnlyList<SourceCarrierCase>? PreservedCases = null);

    private sealed record SourceCarrierCase(
        string File,
        int SourceStart,
        int SourceEnd,
        string SourceKind,
        string SourceExpression,
        string CarrierKind,
        int CarrierStart,
        int CarrierEnd,
        string CarrierCode);

    private sealed record CurrentCarrierDispositions(
        IReadOnlyDictionary<string, string> Refusals,
        IReadOnlyList<CarrierDisposition> Cases);

    private sealed record CarrierDisposition(
        string File,
        int SourceStart,
        int SourceEnd,
        string Disposition,
        string Cause,
        string? CarrierKind,
        int? CarrierStart,
        int? CarrierEnd,
        string? CarrierCode);

    private sealed record CurrentSourceCarrier(
        SourceCarrierCase Original,
        string OriginalGeneratedName,
        string CurrentGeneratedName,
        string CurrentCarrierCode,
        string DeclarationKind,
        int? DeclarationStart,
        int? DeclarationEnd,
        string DeclarationCode,
        string? OperationCarrierKind,
        string SourceOperationKind,
        int SourceOperationStart,
        int SourceOperationEnd,
        string SourceOperation);

    private sealed class NativeConversionCoverage
    {
        public int Incomplete;
        public int RoslynSelectedAttempted;
        public int FilesSeen;
        public int ConvertedAndBound;
        public int ConvertExceptions;
        public int EmptyOutput;
        public int OutputParseFailures;
        public SourceCoverageRecord? LastSourceCoverage;
        public BindingDiagnosticSites? LastBindingSites;
        public string? LastRefusal;
        public NativeConversionLeg ToRecord() => new(
            Incomplete,
            LegacySourceOrderAttempted,
            RoslynSelectedAttempted,
            FilesSeen,
            ConvertedAndBound,
            ConvertExceptions,
            EmptyOutput,
            OutputParseFailures);
    }

    private sealed class PreserveConversionCoverage
    {
        public int FilesSeen;
        public int OpaqueBoundaries;
        public int OpaqueExpressions;
        public int OpaqueUnmapped;
        public int OpaqueIdentityCount;
        public int UnconvertedFiles;
        public int UnconvertedIdentityCount;
        public int ConvertExceptions;
        public int EmptyOutput;
        public int OutputParseFailures;
        public PreserveCoverageLeg ToRecord() => new(
            FilesSeen,
            OpaqueBoundaries,
            OpaqueExpressions,
            OpaqueUnmapped,
            OpaqueIdentityCount,
            UnconvertedFiles,
            UnconvertedIdentityCount,
            ConvertExceptions,
            EmptyOutput,
            OutputParseFailures);
    }

    private sealed record NativeConversionLeg(
        int Incomplete,
        int LegacySourceOrderAttempted,
        int RoslynSelectedAttempted,
        int FilesSeen,
        int ConvertedAndBound,
        int ConvertExceptions,
        int EmptyOutput,
        int OutputParseFailures);

    private sealed record PreserveCoverageLeg(
        int FilesSeen,
        int OpaqueBoundaries,
        int OpaqueExpressions,
        int OpaqueUnmapped,
        int OpaqueIdentityCount,
        int UnconvertedFiles,
        int UnconvertedIdentityCount,
        int ConvertExceptions,
        int EmptyOutput,
        int OutputParseFailures);

    private sealed record CurrentConversionExpectations(
        int SchemaVersion,
        string Note,
        NativeConversionLeg Conversion,
        PreserveCoverageLeg PreserveCoverage,
        SortedDictionary<string, SourceCoverageRecord> SourceCoverage);

    /// <summary>
    /// The in-repo native leg's current counts (tests/TestData/Binding). Separate from the
    /// byte-pinned historical baseline; ExpressionsBound is recorded, not asserted.
    /// </summary>
    private sealed record NativeCurrentExpectations(
        int IncompleteCount,
        int ParsedFiles,
        int ParseFailures,
        int ExpressionsBound,
        string Note);

    private sealed record Baseline(
        int IncompleteCount,
        int ParsedFiles,
        int ParseFailures,
        int ExpressionsBound,
        string Scope,
        NativeConversionLeg? Conversion = null,
        PreserveCoverageLeg? PreserveCoverage = null);
}
