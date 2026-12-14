using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Commands;
using Calor.Compiler.Effects;
using Calor.Compiler.Parsing;
using Xunit;

// Flat test namespace: see BinderDispatchCompletenessTests.
namespace Calor.Compiler.Tests;

/// <summary>
/// v0.15 E1 slice 2c — the effect-resolver KEY ledger
/// (<c>bench/phase0-agent-native/effect-resolver-key-ledger.json</c>).
/// The immutable ledger is replayed with its recorded compiler and original
/// source tree. Today's compiler has separate ordinary expectations under
/// <c>tests/TestData/Effects/</c>; its measurement keeps active copies separate
/// from the original logical input identities.
///
/// <para><b>What it measures, and why a ledger rather than an assertion.</b>
/// Exit pin (c) (roadmap §4.2 E1) is structural: it says no
/// <c>Resolve(string, string, …)</c> overload survives, and
/// <c>ArchitectureTests.EffectResolver_ExposesNoStringTypeNameResolveOverload</c>
/// enforces exactly that. But an API can be keyed on symbol identity while
/// every caller still funnels text through one factory — the deletion would
/// then be cosmetic. This ledger is the instrument that makes the difference
/// observable: for each subject it records how many keys the compiler builds
/// from a BOUND receiver's <c>BoundType</c> versus from a string fallback, and
/// pins both numbers exactly.</para>
///
/// <para><b>It freezes today's split, and takes no position on it.</b> The
/// numbers here are not a target. E1 slice 2c re-keys the resolver; it does not
/// widen what the binder can type, and the resolution ceiling (design doc §2.2:
/// 431 of 1248 BCL call sites unresolved) is untouched. The ledger exists so
/// that E2's work has a baseline to move, and so that a regression — a call
/// site quietly reverting from a bound key to a string key — is a red test
/// rather than an invisible drift.</para>
///
/// <para><b>Denominator.</b> Every committed <c>.calr</c> under the repository
/// root, with the same exclusions <c>HigherOrderDemandLedgerTests</c>'s D-A leg
/// uses (<c>bin/</c>, <c>obj/</c>, <c>.git/</c>, <c>.claude/</c>,
/// <c>node_modules/</c>, the <c>bench/corpus/</c> submodules,
/// <c>docs/design/spikes/</c> artifacts, and the PP-W-rows measurement fixtures
/// and epoch archives <see cref="PpwFixture"/> names), partitioned into SUBJECTS by
/// top-level directory. Each file is lexed, parsed, and run through
/// <see cref="EffectEnforcementPass"/> under
/// <see cref="UnknownCallPolicy.Strict"/> with a hermetic
/// <see cref="EffectResolver"/> — built-in manifests only, no project, solution
/// or user manifests.</para>
///
/// <para><b>Files that contribute no keys are pinned BY NAME</b> (review round
/// 1, MAJOR 5). A count alone lets one file start failing to parse while
/// another starts parsing and the total stays put; the name list makes that
/// swap a red test. It is also the honest form of the claim: the ledger says
/// which files it could not measure, not merely how many.</para>
///
/// <para><b>Anti-tautology.</b> Exact per-subject and aggregate equality,
/// recomputed live — the <c>MetadataBinderCorpusMeasurementTests</c> pattern.
/// The historical ledger's <c>measuredCommit</c> selects its original producer;
/// current expectations claim no historical identity. A pre-registered
/// <c>floor</c> ensures a collapse to near-zero keys
/// cannot pass as "the numbers moved". A missing ledger file is a FAILURE, not
/// a silent regeneration (the #1095 R2-A pattern). Historical regeneration is
/// forbidden; current expectation changes must explain the compiler delta.</para>
///
/// <para>The current test skips only when the repository holds no committed
/// <c>.calr</c> at all (a partial checkout), and needs no submodules.
/// Historical replay requires original history and initialized submodule object
/// stores; missing prerequisites fail rather than skip.</para>
/// </summary>
public class EffectResolverKeyLedgerTests
{
    private const string RegenerateEnvVar = "CALOR_REGENERATE_EFFECT_RESOLVER_KEY_LEDGER";

    /// <summary>
    /// Pre-registered with the ledger, and deliberately far below the measured
    /// total (953 keys at registration). It is a collapse detector, not a bar:
    /// if a refactor silently stops asking the resolver anything, every exact
    /// equality above would still be satisfiable by regenerating, and this is
    /// what makes that regeneration obviously wrong.
    /// </summary>
    private const int Floor = 200;

    private const string FloorRule =
        "Pre-registered with the ledger (v0.15 E1 slice 2c): keysFromBound + keysFromString "
        + "across all subjects must be at least 200. The floor detects a collapsed denominator "
        + "— a refactor that stops asking the resolver at all — which exact-equality alone "
        + "cannot catch, because a regenerated ledger of zeroes is self-consistent. It is not a "
        + "quality bar and is not re-tuned when the measurement moves.";

    private const string ScopeText =
        "Every committed .calr under the repository root (bin/, obj/, .git/, .claude/, "
        + "node_modules/, bench/corpus/ submodules, docs/design/spikes/ artifacts and the "
        + "PP-W-rows measurement fixtures (bench/phase0-agent-native/{pairs,epochs/*}/W-<ddd>-*, "
        + "roadmap v0.16 §4.1) excluded; "
        + "nothing else filtered), partitioned into subjects by top-level directory. Each file is "
        + "lexed with TokenizeAllForParser and parsed, then run through EffectEnforcementPass "
        + "with UnknownCallPolicy.Strict and a hermetic EffectResolver (built-in manifests only; "
        + "ProjectDirectory and SolutionDirectory null). keysFromBound counts EffectResolverKey "
        + "instances built by EffectResolverKey.FromBoundReceiver — the receiver's type came from "
        + "the bound tree; keysFromString counts EffectResolverKey.FromStrings — the caller held "
        + "only text. Both are counted per CALL SITE, before the resolver's cache, so the ledger "
        + "measures how the compiler ASKS rather than how often an answer had to be computed. A "
        + "key's parameter component is the inferred types of the ARGUMENTS, not the callee's "
        + "resolved signature (design doc §8.4), so this ledger measures declaring-type "
        + "provenance only. Files that fail to lex/parse, or whose pass throws, contribute no "
        + "keys and are listed by repo-relative path in notMeasured.";

    private static readonly string RepoRoot = CliTestHarness.FindRepoRoot();

    /// <summary>
    /// The current fixture (not the immutable historical ledger).
    /// <para><b>0.30 refresh: bound 280 -> 2103, string 874 -> 688.</b> The inputs
    /// themselves changed. (1) File set: +6 D-S1.5 fixtures (bb946729b: checked,
    /// unchecked, record; 8 string keys); 14 inputs still written in the retired
    /// <c>§</c> syntax with no native mirror no longer parse and are listed in
    /// notMeasured (the 12 BinderIncompleteRatchetTests registers, plus
    /// scripts/h2_deep_fixture.calr and h2_edit_fixture.calr). (2) Every other input is
    /// now read in 0.30 native syntax, where a call is an expression on a bound
    /// receiver (<c>Console.WriteLine(i)</c> binds <c>Console</c>) instead of a
    /// <c>§C{Console.WriteLine}</c> string target, and output that <c>§P</c> wrote without
    /// asking the resolver is now an ordinary call that does. Checked exactly on
    /// samples/: the 2cc3cf3e5 compiler on the 5f3bc87bb sources gives 1 bound / 29
    /// string, the current compiler on the native sources 71 / 5.</para>
    /// <para><b>0.30 k1 refresh: bound 2099 -> 2517, string unchanged at 685.</b> An
    /// element access on a non-array receiver now charges its indexer, so every
    /// <c>list[i]</c>, <c>dict[k]</c> or <c>config["k"]</c> asks the resolver for the
    /// selected accessor with a bound key (bench +409, samples +3, src +3, tests +3).
    /// Measured with the indexer charge disabled, the counts are exactly the previous
    /// fixture (2099 / 685), so the manifest review in the same change moved nothing.</para>
    /// <para><b>0.30 legacy cleanup: bound 2517 -> 2536, string 685 -> 702.</b> Inputs only,
    /// no compiler change. The 50 retired-syntax inputs with no native mirror that this fixture
    /// listed in notMeasured left it: seven obsolete bench/mcp tasks (closing tags, IDs), nine
    /// stale conversion snapshots, 07_collections/output.g.calr and mismatched_ids.calr were
    /// deleted; scripts/h2_*_fixture.calr moved to scripts/historical/*.calr.txt (the scripts
    /// subject disappears). The 13 surviving bench/mcp tasks were rewritten natively: 17 of their 19
    /// files now parse; the two others are deliberately broken inputs (02 input lacks its effect row,
    /// 18 input names an unknown effect code), adding bench +19 bound / +17 string. The
    /// natively rewritten Issue1104 and refactor-signature-calor/Signature.calr now parse
    /// (tests +2 files measured) and add no keys.</para>
    /// <para><b>#1799: bound 2596 -> 2615, string 717 -> 724.</b> Inputs only, no compiler
    /// change: the tools subject gains tools/calor-o200k-count/o200k-count.calr (+1 file measured,
    /// +19 bound, +7 string).</para>
    /// <para>#2118: the two event subscription fixtures add 2 bound and 4 string keys to bench.</para>
    /// </summary>
    [SkippableFact]
    public void CurrentCompiler_KeyOrigins_OverCommittedCalorCorpus_MatchExpectationsExactly()
    {
        Assert.False(Environment.GetEnvironmentVariable(RegenerateEnvVar) == "1",
            "The historical key ledger is immutable; current expectations are a separate test fixture.");
        Skip.If(
            EnumerateCalorFiles(RepoRoot).Count == 0,
            "no committed .calr found under the repository root — partial checkout");

        var perSubject = MeasureSubjects(RepoRoot);
        var aggregateBound = perSubject.Sum(s => s.KeysFromBound);
        var aggregateString = perSubject.Sum(s => s.KeysFromString);

        foreach (var subject in perSubject)
        {
            Console.WriteLine(
                $"key-ledger {subject.Subject}: bound {subject.KeysFromBound} / string "
                + $"{subject.KeysFromString} over {subject.FilesMeasured} files "
                + $"({subject.NotMeasured.Count} not measured)");
        }

        Console.WriteLine(
            $"key-ledger aggregate: bound {aggregateBound} / string {aggregateString}");

        // Check the live floor independently of the expected counts.
        Assert.True(
            aggregateBound + aggregateString >= Floor,
            $"key ledger measured {aggregateBound + aggregateString} keys, below the "
            + $"pre-registered floor of {Floor}. {FloorRule}");

        using var stream = File.OpenRead(CurrentExpectationsPath());
        var committed = JsonSerializer.Deserialize<JsonElement>(stream);
        AssertCurrentExpectations(committed, perSubject);
    }

    [Fact]
    [Trait("Category", "HistoricalReplay")]
    public async Task KeyOrigins_OverCommittedCalorCorpus_MatchLedgerExactly()
    {
        var result = await ExecutionWorkspace.CaptureProcessAsync(
            "python3", [Path.Combine(RepoRoot, "scripts", "registered_ledger_historical_replay.py"), "key"],
            RepoRoot, TimeSpan.FromMinutes(20), CancellationToken.None);
        Assert.True(result.ExitCode == 0 && !result.TimedOut,
            $"Historical key replay failed (exit {result.ExitCode}).\n{result.Output}");
    }

    private static string CurrentExpectationsPath() => Path.Combine(
        RepoRoot, "tests", "TestData", "Effects", "effect-resolver-key-current-expectations.json");

    private static void AssertCurrentExpectations(JsonElement committed, List<KeySubject> perSubject)
    {
        Assert.Equal(1, committed.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(Floor, committed.GetProperty("floor").GetInt32());
        Assert.Equal(FloorRule, committed.GetProperty("floorRule").GetString());
        Assert.Equal(ScopeText, committed.GetProperty("scope").GetString());
        var aggregateBound = perSubject.Sum(s => s.KeysFromBound);
        var aggregateString = perSubject.Sum(s => s.KeysFromString);
        Assert.True(aggregateBound + aggregateString >= Floor);
        Assert.Equal(committed.GetProperty("aggregateKeysFromBound").GetInt32(), aggregateBound);
        Assert.Equal(committed.GetProperty("aggregateKeysFromString").GetInt32(), aggregateString);

        var ledgerSubjects = committed.GetProperty("perSubject");
        Assert.Equal(ledgerSubjects.GetArrayLength(), perSubject.Count);
        for (var i = 0; i < perSubject.Count; i++)
        {
            var expected = ledgerSubjects[i];
            var live = perSubject[i];
            Assert.Equal(expected.GetProperty("subject").GetString(), live.Subject);
            Assert.Equal(expected.GetProperty("keysFromBound").GetInt32(), live.KeysFromBound);
            Assert.Equal(expected.GetProperty("keysFromString").GetInt32(), live.KeysFromString);
            Assert.Equal(expected.GetProperty("filesMeasured").GetInt32(), live.FilesMeasured);

            // BY NAME, not by count: a file that starts failing to parse while
            // another starts parsing keeps the count still and must not pass.
            Assert.Equal(
                expected.GetProperty("notMeasured").EnumerateArray()
                    .Select(e => e.GetString() ?? string.Empty).ToList(),
                live.NotMeasured);
        }
    }

    [Theory]
    [InlineData("keysFromBound")]
    [InlineData("keysFromString")]
    [InlineData("filesMeasured")]
    [InlineData("notMeasured")]
    public void CurrentExpectations_RejectCountOrNamedExclusionTampering(string field)
    {
        var text = File.ReadAllText(CurrentExpectationsPath());
        var original = JsonSerializer.Deserialize<JsonElement>(text);
        var live = original.GetProperty("perSubject").EnumerateArray().Select(s => new KeySubject(
            s.GetProperty("subject").GetString()!,
            s.GetProperty("keysFromBound").GetInt32(),
            s.GetProperty("keysFromString").GetInt32(),
            s.GetProperty("filesMeasured").GetInt32(),
            s.GetProperty("notMeasured").EnumerateArray().Select(f => f.GetString()!).ToList())).ToList();
        AssertCurrentExpectations(original, live);
        var changed = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        var subject = changed["perSubject"]![0]!;
        if (field == "notMeasured")
            subject[field]![0] = "deliberately-wrong-input.calr";
        else
            subject[field] = subject[field]!.GetValue<int>() + 1;
        var tampered = JsonSerializer.Deserialize<JsonElement>(changed.ToJsonString());
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertCurrentExpectations(tampered, live));
    }

    /// <summary>
    /// The ledger's own shape: it must not be able to pass by measuring nothing,
    /// its scope and floor must be the ones this test enforces, and its
    /// <c>measuredCommit</c> must be a real SHA rather than a placeholder.
    /// <c>registeredAt</c> is read FROM the ledger rather than compared to a
    /// literal here — a date the test also hard-codes proves nothing about the
    /// committed file.
    /// </summary>
    [Fact]
    public void Ledger_DeclaresItsScopeFloorAndMeasuredCommit()
    {
        var ledgerPath = LedgerPath();

        // Deliberately NOT a skip: the ledger is committed, so a missing file is
        // a deleted instrument, not an environment gap.
        Assert.True(File.Exists(ledgerPath), $"key ledger is missing at {ledgerPath}");

        using var stream = File.OpenRead(ledgerPath);
        var committed = JsonSerializer.Deserialize<JsonElement>(stream);

        var measured = committed.GetProperty("perSubject")
            .EnumerateArray()
            .Sum(s => s.GetProperty("filesMeasured").GetInt32());
        Assert.True(measured > 0, "key ledger measured zero files — the denominator collapsed");

        var totalKeys = committed.GetProperty("aggregateKeysFromBound").GetInt32()
            + committed.GetProperty("aggregateKeysFromString").GetInt32();
        Assert.True(
            totalKeys >= Floor,
            $"committed key ledger records {totalKeys} keys, below its own floor of {Floor}");

        Assert.Equal(ScopeText, committed.GetProperty("scope").GetString());
        Assert.Equal(Floor, committed.GetProperty("floor").GetInt32());
        Assert.Equal(FloorRule, committed.GetProperty("floorRule").GetString());

        // CONVENTION (v0.16 kickoff sweep, review round 1, M3; shape-only by
        // necessity — a test cannot know its own future commit): this names the
        // commit whose TREE the counts were measured against, so a PR that
        // changes the corpus regenerates with the corpus change already
        // committed. Stamping the branch base records a count that is not
        // reproducible at the commit named.
        var measuredCommit = committed.GetProperty("measuredCommit").GetString();
        Assert.True(
            measuredCommit != null && Regex.IsMatch(measuredCommit, "^[0-9a-f]{40}$"),
            $"measuredCommit must be a 40-hex commit SHA, was '{measuredCommit}'");

        // Read, not asserted against a literal: the point is that the committed
        // file carries a registration date at all.
        var registeredAt = committed.GetProperty("registeredAt").GetString();
        Assert.True(
            registeredAt != null && Regex.IsMatch(registeredAt, @"^\d{4}-\d{2}-\d{2}$"),
            $"registeredAt must be an ISO date, was '{registeredAt}'");
    }

    private static string LedgerPath() => Path.Combine(
        RepoRoot, "bench", "phase0-agent-native", "effect-resolver-key-ledger.json");

    private static List<KeySubject> MeasureSubjects(string root)
    {
        var bySubject = new SortedDictionary<string, SubjectTotals>(StringComparer.Ordinal);

        foreach (var file in EnumerateCalorFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var subject = relative.Contains('/', StringComparison.Ordinal)
                ? relative[..relative.IndexOf('/', StringComparison.Ordinal)]
                : "(root)";

            if (!bySubject.TryGetValue(subject, out var totals))
            {
                totals = new SubjectTotals();
                bySubject[subject] = totals;
            }

            // One resolver per FILE keeps the measurement independent of file
            // order: the resolver's cache would otherwise make the count depend
            // on which file warmed which entry. Counts are per call site, so
            // caching never changes them — but the guarantee is cheap and the
            // ledger's determinism is the whole point.
            var resolver = new EffectResolver();
            resolver.Initialize();

            try
            {
                var diagnostics = new DiagnosticBag();
                var active = ActiveSyntaxInputs.ForCurrentCompiler(root, file);
                var source = File.ReadAllText(active).Replace("\r\n", "\n");
                // TokenizeAllForParser, not Tokenize: the parser-facing token
                // stream is what Program.Compile feeds the parser, and the two
                // are not interchangeable — measuring through the wrong one
                // silently drops most of the corpus into notMeasured.
                var tokens = new Lexer(source, diagnostics).TokenizeAllForParser();
                var module = new Parser(tokens, diagnostics).Parse();
                if (diagnostics.HasErrors)
                {
                    totals.NotMeasured.Add(relative);
                    continue;
                }

                var effectDiagnostics = new DiagnosticBag();
                new EffectEnforcementPass(effectDiagnostics, UnknownCallPolicy.Strict, resolver)
                    .Enforce(module);
            }
            catch (Exception)
            {
                // Named, never dropped — see notMeasured.
                totals.NotMeasured.Add(relative);
                continue;
            }

            var origins = resolver.KeyOrigins;
            totals.Bound += (int)origins.FromBoundReceiver;
            totals.String += (int)origins.FromStringFallback;
            totals.Measured++;
        }

        return bySubject
            .Select(entry => new KeySubject(
                entry.Key,
                entry.Value.Bound,
                entry.Value.String,
                entry.Value.Measured,
                entry.Value.NotMeasured.OrderBy(f => f, StringComparer.Ordinal).ToList()))
            .ToList();
    }


    private static List<string> EnumerateCalorFiles(string root)
    {
        // Filter on REPO-RELATIVE paths, for the reason HigherOrderDemandLedgerTests
        // records: the checkout may itself live under a directory named like an
        // excluded segment (a worktree under `.claude/worktrees/`), and an
        // absolute-path filter would then match every file. Every dot-directory is
        // skipped, for the reason recorded there too: this is a filesystem walk, and
        // the harness's gitignored `epochs/**/.prev-src/` / `.envelope-src/` copies
        // would otherwise enter the denominator (1006 vs 926 on a clean tree, PR #1110;
        // the clean-tree count is 927 since #1104's crash-repro fixture).
        // No committed .calr lives under a dot-directory, so the counts are unchanged.
        return Directory.EnumerateFiles(root, "*.calr", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(rel =>
            {
                var segments = rel.Split('/');
                var directories = segments.Take(segments.Length - 1).ToList();
                return !directories.Any(d => d is "bin" or "obj" or "node_modules" || d.StartsWith('.'))
                    && !rel.StartsWith("bench/corpus/", StringComparison.Ordinal)
                    && !rel.StartsWith("docs/design/spikes/", StringComparison.Ordinal)
                    // Harness scratch that is not product corpus, excluded the way docs/design/spikes/ is:
                    // (1) templates/ — the arm csproj template and the permissive canary run-pair.sh compiles
                    //     before a pre-rows epoch (v0.16 W1), a program written to draw Calor0410;
                    // (2) the PP-W-rows fixtures and epoch archives PpwFixture names (roadmap v0.16 §4.1,
                    //     S3 (c)). W1 landed the seeded-only form and asked for the STARTERS to be
                    //     dispositioned when the pairs landed; PpwFixture records that disposition and why
                    //     the other two options it listed are unavailable. Counts are unchanged either way.
                    && !rel.StartsWith("bench/phase0-agent-native/templates/", StringComparison.Ordinal)
                    && !PpwFixture.IsMatch(rel)
                    && !ActiveSyntaxInputs.IsActiveCopy(rel);
            })
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => Path.Combine(root, f))
            .ToList();
    }

    private sealed class SubjectTotals
    {
        public int Bound { get; set; }
        public int String { get; set; }
        public int Measured { get; set; }
        public List<string> NotMeasured { get; } = [];
    }

    private sealed record KeySubject(
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("keysFromBound")] int KeysFromBound,
        [property: JsonPropertyName("keysFromString")] int KeysFromString,
        [property: JsonPropertyName("filesMeasured")] int FilesMeasured,
        [property: JsonPropertyName("notMeasured")] IReadOnlyList<string> NotMeasured);
}
