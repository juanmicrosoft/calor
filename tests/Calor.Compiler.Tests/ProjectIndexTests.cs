using Calor.Compiler.Effects;
using Calor.Compiler.Indexing;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// Index persistence and — the part that matters — staleness.
///
/// A missing index is harmless: you notice. A STALE index that answers anyway
/// is #788/#883 in a new component, and it is the failure this suite exists to
/// make impossible.
/// </summary>
public sealed class ProjectIndexTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private string NewProject(params (string Name, string Source)[] files)
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "calor-index-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        foreach (var (name, source) in files)
            File.WriteAllText(Path.Combine(dir, name), source);
        return dir;
    }

    private static ProjectIndexBuilder.Options OptionsFor(string dir, string token = "t") =>
        new(dir, token, ProjectIndexBuilder.DiscoverSources(dir));

    private const string Library = """
        module Lib Lib block
          func Double (int:n) → int
            !
            return (n * 2)
        """;

    private const string App = """
        module App App block
          func Run () → int
            !
            return Double(5)
        """;

    [Fact]
    public void ExplicitProjectEnrollmentKeepsPersistedIdentitiesAcrossBuildsAndNewInputs()
    {
        var root = NewProject(("lib.calr", Library), ("app.calr", App));
        var first = ProjectIndexBuilder.Build(OptionsFor(root));
        var sidecar = Path.Combine(root, ".calor", "ids.json");
        var originalState = File.ReadAllText(sidecar);
        var repeated = ProjectIndexBuilder.Build(OptionsFor(root));
        Assert.Equal(originalState, File.ReadAllText(sidecar));
        Assert.Equal(first.Declarations.Select(declaration => (declaration.SymbolId, declaration.Name)),
            repeated.Declarations.Select(declaration => (declaration.SymbolId, declaration.Name)));
        Assert.Equal(first.CallEdges.Select(edge => (edge.CallerSymbolId, edge.CalleeSymbolId)),
            repeated.CallEdges.Select(edge => (edge.CallerSymbolId, edge.CalleeSymbolId)));

        File.WriteAllText(Path.Combine(root, "new.calr"),
            "module Added Added block\n  func Fresh () → int\n    !\n    return 1\n");
        var extended = ProjectIndexBuilder.Build(OptionsFor(root));
        Assert.Contains(extended.Declarations, declaration => declaration.Name == "Fresh");
        Assert.All(first.Declarations, declaration =>
            Assert.Contains(extended.Declarations, current => current.SymbolId == declaration.SymbolId));
        var state = new Calor.Compiler.Ids.DeclarationIdentityStore(root).Sync();
        Assert.Contains("new.calr", state.Files);
        Assert.Contains(state.Declarations, declaration => declaration.Name == "Fresh");

        File.WriteAllText(sidecar, "{invalid");
        Assert.Throws<System.Text.Json.JsonException>(() => ProjectIndexBuilder.Build(OptionsFor(root)));
        Assert.Equal("{invalid", File.ReadAllText(sidecar));
        Assert.Equal(Library, File.ReadAllText(Path.Combine(root, "lib.calr")));
        Assert.Equal(App, File.ReadAllText(Path.Combine(root, "app.calr")));
    }

    // --- staleness: every recorded input must be compared -------------------

    public static TheoryData<string> HeaderInputs()
    {
        var data = new TheoryData<string>();
        foreach (var input in new[]
                 { "compiler", "options", "manifest", "sources", "format", "semantics" })
        {
            data.Add(input);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(HeaderInputs))]
    public void EveryRecordedHeaderInputIsCompared(string input)
    {
        // The discriminating test the scoping doc requires: mutate one recorded
        // input and the index must refuse to be considered fresh. An input the
        // builder records but the check ignores is a silent staleness hole —
        // precisely the defect #788 and #883 were.
        var dir = NewProject(("lib.calr", Library), ("app.calr", App));
        var options = OptionsFor(dir);
        var index = ProjectIndexBuilder.Build(options);
        var inputs = ProjectIndexBuilder.CurrentInputs(options);

        Assert.Equal(
            ProjectIndex.Freshness.Fresh,
            index.CheckFreshness(
                inputs.CompilerHash, inputs.OptionsHash, inputs.ManifestHash, inputs.Files));

        var compiler = inputs.CompilerHash;
        var optionsHash = inputs.OptionsHash;
        var manifest = inputs.ManifestHash;
        var files = new Dictionary<string, string>(inputs.Files, StringComparer.Ordinal);
        var expected = ProjectIndex.Freshness.Fresh;

        switch (input)
        {
            case "compiler":
                compiler = "different";
                expected = ProjectIndex.Freshness.CompilerChanged;
                break;
            case "options":
                optionsHash = "different";
                expected = ProjectIndex.Freshness.OptionsChanged;
                break;
            case "manifest":
                manifest = "different";
                expected = ProjectIndex.Freshness.ManifestChanged;
                break;
            case "sources":
                files["lib.calr"] = "different";
                expected = ProjectIndex.Freshness.SourcesChanged;
                break;
            case "format":
                index.FormatVersion = "0.0-old";
                expected = ProjectIndex.Freshness.FormatChanged;
                break;
            case "semantics":
                index.CompilerSemanticsVersion = "calor-semantics-from-another-era";
                expected = ProjectIndex.Freshness.SemanticsChanged;
                break;
        }

        Assert.Equal(
            expected,
            index.CheckFreshness(compiler, optionsHash, manifest, files));
    }

    // --- v0.15 E5: the effects facet ---------------------------------------

    /// <summary>
    /// E4's 0.15.x obligation (roadmap §4.2 E5), the half E5 discharges:
    /// <c>FunctionBoundType.Row</c> has a production reader — the index records
    /// it for every rowed parameter/return position as <c>BoundRow</c> — and it
    /// AGREES with the <c>§E</c> node's row wherever the row mentions no
    /// <c>eff</c> variable. Where it does, the binder collapses the row to
    /// Unknown (E2b; <c>Binder.BindRow</c>) and the index says so, in the open:
    /// <c>declared e</c> beside <c>bound [unknown]</c>. That collapse is the
    /// half that stays registered. Discriminating revert: make the binder record
    /// pure for a row-less position, or drop the row from the bound type, and
    /// the agreement fails.
    /// </summary>
    [Fact]
    public void BoundPositionRow_AgreesWithTheDeclaredRow_WhereTheBinderDoesNotCollapse()
    {
        var dir = NewProject(("rows.calr", """
            module Rows Rows block
              func Apply (Func<int, int>:transform ! cw, int:value) → int
                ! cw
                return transform(value)

              func Make (Func<int, int>:g ! fs:w) → Func<int, int> ! fs:w
                !
                return g

              func Map <! e> (Func<int, int>:f ! e, int:value) → int
                ! e
                return f(value)
            """));
        var index = ProjectIndexBuilder.Build(OptionsFor(dir));

        Assert.Empty(index.Residual.EffectRowsUnavailable);
        var positions = index.EffectRows.Where(row => row.Kind is "parameter" or "return").ToArray();
        Assert.Equal(4, positions.Length);
        foreach (var position in positions)
        {
            Assert.NotNull(position.BoundRow);
            if (position.DeclaredRow.Variables.Count == 0)
                Assert.Equal(position.DeclaredRow.Display, position.BoundRow);
            else
                Assert.Equal("[unknown]", position.BoundRow);
        }

        var transform = Assert.Single(positions, row => row.Name == "transform");
        Assert.Equal("cw", transform.DeclaredRow.Display);
        Assert.Equal("declared-only", transform.Verdict);
        Assert.NotEqual(transform.SymbolId, transform.OwnerSymbolId);

        var make = Assert.Single(positions, row => row.Kind == "return");
        Assert.Equal("fs:w", make.DeclaredRow.Display);
        Assert.Equal(make.SymbolId, make.OwnerSymbolId);

        var polymorphic = Assert.Single(positions, row => row.Name == "f");
        Assert.Equal("e", polymorphic.DeclaredRow.Display);
        Assert.Equal(0, Assert.Single(polymorphic.DeclaredRow.Variables).Ordinal);

        var map = Assert.Single(index.EffectRows, row => row.Name == "Map" && row.Kind == "function");
        Assert.Equal("e", map.DeclaredRow.Display);
        Assert.Equal("fits", map.Verdict);
    }

    /// <summary>
    /// The three-valued row state reaches the facet: interop content makes a
    /// function's effects ASSUMED, and the index carries the reasons the pass
    /// would print in Calor0419 — the "assumption reasons when Assumed" of
    /// design §8.6.
    /// </summary>
    [Fact]
    public void EffectsFacet_RecordsTheAssumedStateWithItsReasons()
    {
        var dir = NewProject(("assumed.calr", "\nmodule Interop Interop block\n  func UsesInterop () → void\n    ! unknown\n    raw member:conversion-error:Other:interop%20statement 37\nvar x = System.Environment.TickCount;\n"));
        var index = ProjectIndexBuilder.Build(OptionsFor(dir));

        var row = Assert.Single(index.EffectRows, row => row.Name == "UsesInterop");
        Assert.NotNull(row.InferredRow);
        Assert.Equal("assumed", row.InferredRow!.State);
        Assert.StartsWith("[assumed: ", row.InferredRow.Display, StringComparison.Ordinal);
        Assert.Contains(row.InferredRow.Reasons, reason => reason.Contains("interop", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("fits", row.Verdict);
        Assert.Equal("Calor0419", row.DiagnosticCode);
    }

    /// <summary>
    /// A file the binder reports errors for gets no rows and a residual entry —
    /// the CLI skips the effect pass on such a file, and an index answering
    /// with rows the CLI never computed would be an answer with no producer.
    /// </summary>
    [Fact]
    public void EffectsFacet_SkipsAFileWithBinderErrors_AndSaysSo()
    {
        var dir = NewProject(
            ("lib.calr", Library),
            ("broken.calr", """
                module Broken Broken block
                  func Uses () → int
                    !
                    return (undefinedName + 1)
                """));
        var index = ProjectIndexBuilder.Build(OptionsFor(dir));

        Assert.DoesNotContain(index.EffectRows, row => row.File == "broken.calr");
        Assert.Contains(index.EffectRows, row => row.File == "lib.calr" && row.Name == "Double");
        var entry = Assert.Single(index.Residual.EffectRowsUnavailable);
        Assert.StartsWith("broken.calr: ", entry, StringComparison.Ordinal);
        var uses = Assert.Single(index.FindDeclarations("Uses"));
        Assert.True(index.EffectsAnswerIsPartial(uses.SymbolId, uses.File));
        Assert.Empty(index.FindEffectRows(uses.SymbolId));
    }

    /// <summary>
    /// v0.16 W5 (review #2 M1) — a file whose effect inference stopped at a cap
    /// (Calor0406) gets NO rows and a residual entry, exactly like a file the
    /// binder rejected: <c>calor build</c> fails on it, and the pass's facts are
    /// partial by its own account, so the index must not present them as rows.
    /// Driven with an injected cap on three-hop fixtures (the SCC ring at cap 1,
    /// the E3b rank-1 chain at worklist cap 2); the other file's rows are
    /// unaffected, and the residual survives the JSON round-trip.
    /// </summary>
    [Theory]
    [InlineData("scc")]
    [InlineData("worklist")]
    public void EffectsFacet_SkipsAFileWhoseInferenceDidNotConverge_AndSaysSo(string site)
    {
        var (source, subject) = site == "scc"
            ? (ThreeHopMutualRecursion, "A")
            : (ThreeHopRank1Chain, "Top2");
        var dir = NewProject(("lib.calr", Library), ("capped.calr", source));
        var options = site == "scc"
            ? OptionsFor(dir) with { SccFixpointIterationCap = 1 }
            : OptionsFor(dir) with { InstantiatedChargeIterationCap = 2 };

        var index = ProjectIndexBuilder.Build(options);

        Assert.DoesNotContain(index.EffectRows, row => row.File == "capped.calr");
        Assert.Contains(index.EffectRows, row => row.File == "lib.calr" && row.Name == "Double");
        var entry = Assert.Single(index.Residual.EffectRowsUnavailable);
        Assert.Equal("capped.calr: effect inference did not converge (Calor0406), facts not recorded", entry);
        var declaration = Assert.Single(index.FindDeclarations(subject));
        Assert.True(index.EffectsAnswerIsPartial(declaration.SymbolId, declaration.File));
        Assert.Empty(index.FindEffectRows(declaration.SymbolId));

        // Round-trip: the residual is data, not a transient.
        var output = Path.Combine(dir, "index-out");
        index.Save(output);
        var (loaded, status) = ProjectIndex.Load(output);
        Assert.Equal(ProjectIndex.Freshness.Fresh, status);
        Assert.Equal(entry, Assert.Single(loaded!.Residual.EffectRowsUnavailable));

        // Negative: at the default caps the same file converges and is indexed.
        var converged = ProjectIndexBuilder.Build(OptionsFor(dir));
        Assert.Empty(converged.Residual.EffectRowsUnavailable);
        Assert.Contains(converged.EffectRows, row => row.File == "capped.calr" && row.Name == subject);
    }

    /// <summary>
    /// A doubly-linked chain <c>A1 ⇄ A2 ⇄ … ⇄ An</c> sharing ONE effect (only
    /// <c>A1</c> prints): one SCC of n members whose effect travels one back edge
    /// per round, so the fixpoint needs about n rounds. The fixture
    /// <c>NonConvergenceTests</c> uses for the size-floored default cap, restated
    /// here because the two suites are separate assemblies.
    /// </summary>
    private static string DoubleChain(int n)
    {
        var sb = new System.Text.StringBuilder("module M M block\n");
        for (var i = 1; i <= n; i++)
        {
            sb.Append($"  func A{i} (int:n) → int\n    ! cw\n");
            if (i == 1)
                sb.Append("    Console.WriteLine(\"x\")\n");
            sb.Append("    if (n > 0)\n");
            if (i < n)
                sb.Append($"      let int:u{i} = A{i + 1}(n - 1)\n");
            sb.Append(i > 1 ? $"      return A{i - 1}(n - 1)\n" : "      return 0\n");
            sb.Append("    return n\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// The index and the compiler must apply the SAME effective SCC cap when no
    /// cap is configured. They did not: <c>RecordEffectRows</c> passed
    /// <c>options.SccFixpointIterationCap ?? DefaultSccFixpointIterationCap</c>,
    /// and setting the pass's cap AT ALL marks it injected — an injected cap is
    /// used verbatim, which switches off the size floor
    /// (<c>max(default, scc.Count + 1)</c>) that v0.16 W5 added precisely so a
    /// large well-behaved recursive group never sees Calor0406. So a program
    /// <c>calor build</c> compiles cleanly made the index emit Calor0406, drop
    /// every row in that file, and answer <c>calor query effects</c> /
    /// <c>calor_query</c> with "did not converge".
    ///
    /// <para>Measured on this fixture before the fix: n = 99 agreed (99 rows, no
    /// residual); n = 100, 101 and 150 all compiled successfully yet indexed 0
    /// rows with the Calor0406 residual. Two-sided by construction — the compile
    /// side is the real CLI, the index side is <c>ProjectIndexBuilder.Build</c> —
    /// so restoring the <c>?? Default</c> is RED here.</para>
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(101)]
    public void EffectsFacet_ALargeRecursiveGroup_IsIndexedTheWayTheCompilerCompilesIt(int members)
    {
        var dir = NewProject(("lib.calr", Library), ("chain.calr", DoubleChain(members)));

        // The compiler's answer: clean, no Calor0406.
        var emitted = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")[..12] + ".cs");
        var compiled = CliTestHarness.RunCli(dir, "-i", "chain.calr", "-o", emitted);
        try { File.Delete(emitted); } catch { }
        Assert.True(compiled.ExitCode == 0, compiled.StdOut + compiled.StdErr);
        Assert.DoesNotContain("Calor0406", compiled.StdOut + compiled.StdErr, StringComparison.Ordinal);

        // The index's answer must be the same one: every member indexed, and no
        // "effect inference did not converge" residual.
        var index = ProjectIndexBuilder.Build(OptionsFor(dir));

        Assert.Empty(index.Residual.EffectRowsUnavailable);
        var declarationRows = index.EffectRows
            .Where(row => row.File == "chain.calr" && row.Kind == "function")
            .ToList();
        Assert.Equal(members, declarationRows.Count);
        for (var i = 1; i <= members; i++)
        {
            var name = "A" + i;
            var row = Assert.Single(declarationRows, candidate => candidate.Name == name);
            Assert.Equal("fits", row.Verdict);
            Assert.Equal("cw", row.DeclaredRow.Display);
            Assert.Equal("cw", row.InferredRow?.Display);
            Assert.Null(row.DiagnosticCode);
        }
    }

    /// <summary>
    /// …and the fix is "inject only what was configured", not "never inject": an
    /// explicit cap still reaches the pass on the index path and is still used
    /// verbatim. A flat 100 injected over a 101-member SCC is exactly the cap the
    /// bug applied silently, so this goes RED if the fix drops injection
    /// altogether — the mutation the pin above cannot see.
    /// </summary>
    [Fact]
    public void EffectsFacet_AnExplicitlyInjectedSccCap_StillApplies()
    {
        var dir = NewProject(("lib.calr", Library), ("chain.calr", DoubleChain(101)));

        var capped = ProjectIndexBuilder.Build(
            OptionsFor(dir) with { SccFixpointIterationCap = EffectEnforcementPass.DefaultSccFixpointIterationCap });

        Assert.DoesNotContain(capped.EffectRows, row => row.File == "chain.calr");
        Assert.Equal(
            "chain.calr: effect inference did not converge (Calor0406), facts not recorded",
            Assert.Single(capped.Residual.EffectRowsUnavailable));
        Assert.Contains(capped.EffectRows, row => row.File == "lib.calr" && row.Name == "Double");

        // Same project, nothing injected: the size floor applies and it converges.
        var uncapped = ProjectIndexBuilder.Build(OptionsFor(dir));
        Assert.Empty(uncapped.Residual.EffectRowsUnavailable);
        Assert.Contains(uncapped.EffectRows, row => row.File == "chain.calr" && row.Name == "A101");
    }

    /// <summary>
    /// Every arm of <see cref="ProjectIndexBuilder.CreateEffectPass"/> is observed,
    /// including the both-caps-configured one that no other test reaches — an arm
    /// no test can tell from a no-op is not insurance, it is unverified code.
    ///
    /// <para>Each half configures BOTH caps and makes only ONE of them capable of
    /// causing Calor0406, so the diagnostic names which cap actually arrived:
    /// a flat SCC cap of 100 over a 101-member chain with the charge cap parked at
    /// its default; then a worklist cap of 2 over the rank-1 chain with the SCC cap
    /// parked so high it cannot be the cause. Replacing the <c>_ =&gt;</c> arm's
    /// body with the plain no-inject constructor is RED here (both halves index
    /// cleanly instead).</para>
    ///
    /// <para>The third block is the behavioural guard on the no-caps arm: it asks
    /// the constructed pass for its EFFECTIVE cap rather than inferring it from a
    /// fixture, so it is red for <c>?? Default</c>, for <c>?? 100</c>, and for any
    /// future spelling of the same mistake — in about a millisecond.</para>
    /// </summary>
    [Fact]
    public void EffectsFacet_EveryConfiguredCapArrivesAtThePass()
    {
        const string Residual =
            "capped.calr: effect inference did not converge (Calor0406), facts not recorded";

        // Both caps set; only the SCC cap can fire (101 members > a flat 100).
        var sccDir = NewProject(("lib.calr", Library), ("capped.calr", DoubleChain(101)));
        var bySccCap = ProjectIndexBuilder.Build(OptionsFor(sccDir) with
        {
            SccFixpointIterationCap = EffectEnforcementPass.DefaultSccFixpointIterationCap,
            InstantiatedChargeIterationCap = EffectEnforcementPass.DefaultInstantiatedChargeIterationCap,
        });
        Assert.Equal(Residual, Assert.Single(bySccCap.Residual.EffectRowsUnavailable));
        Assert.DoesNotContain(bySccCap.EffectRows, row => row.File == "capped.calr");

        // Both caps set; only the worklist cap can fire (the SCC cap is parked far
        // above anything a four-function chain could need).
        var chargeDir = NewProject(("lib.calr", Library), ("capped.calr", ThreeHopRank1Chain));
        var byChargeCap = ProjectIndexBuilder.Build(OptionsFor(chargeDir) with
        {
            SccFixpointIterationCap = 10_000,
            InstantiatedChargeIterationCap = 2,
        });
        Assert.Equal(Residual, Assert.Single(byChargeCap.Residual.EffectRowsUnavailable));
        Assert.DoesNotContain(byChargeCap.EffectRows, row => row.File == "capped.calr");

        // Neither cap set: the pass must carry the compiler's size-floored
        // effective cap, asked of the pass directly rather than via a fixture.
        var resolver = new EffectResolver();
        resolver.Initialize(sccDir);
        var uncapped = ProjectIndexBuilder.CreateEffectPass(
            new Calor.Compiler.Diagnostics.DiagnosticBag(), resolver, sccDir, [], OptionsFor(sccDir));
        Assert.Equal(501, uncapped.EffectiveSccFixpointIterationCap(500));
        Assert.Equal(
            EffectEnforcementPass.DefaultSccFixpointIterationCap,
            uncapped.EffectiveSccFixpointIterationCap(1));
        Assert.Equal(
            EffectEnforcementPass.DefaultInstantiatedChargeIterationCap,
            uncapped.EffectiveInstantiatedChargeIterationCap);
    }

    /// <summary>
    /// The contract of <see cref="CliTestHarness.StampForChildCli"/>, pinned
    /// directly: the hash it stamps is the one a child <c>calor</c> computes for
    /// itself. Built by the child (<c>calor index build</c>) and read back, so a
    /// helper that hashed the wrong file is red here rather than showing up as a
    /// puzzling "index unusable" in whichever test used it next.
    ///
    /// <para>What each lane catches, measured: hashing the wrong assembly
    /// (<c>Calor.Runtime.dll</c>) is red in both lanes; hashing the test host's
    /// own copy (<c>ComputeCliCompilerHash</c>) is caught by the coverage lane
    /// specifically, since outside it that file is byte-identical to the child's
    /// — an information-theoretic limit rather than a gap, and CI runs both
    /// lanes.</para>
    /// </summary>
    [Fact]
    public void StampForChildCli_UsesTheHashTheChildComputesForItself()
    {
        var dir = NewProject(("lib.calr", Library));

        var built = CliTestHarness.RunCli(dir, "index", "build", dir);
        Assert.True(built.ExitCode == 0, built.StdOut + built.StdErr);

        var (fromChild, status) = ProjectIndex.Load(Commands.IndexCommand.DefaultOutputDirectory(dir));
        Assert.Equal(ProjectIndex.Freshness.Fresh, status);
        Assert.NotNull(fromChild);
        Assert.NotEqual("", fromChild!.CompilerHash);
        Assert.Equal(fromChild.CompilerHash, CliTestHarness.ChildCompilerHash());
    }

    /// <summary>
    /// …and <c>calor query effects</c> on a symbol in that file answers with the
    /// residual, not a row. The index is built with the injected cap and saved
    /// where the CLI looks; the CLI finds it fresh (the cap is not an input) and
    /// answers from it.
    ///
    /// <para>The index is stamped with the child's compiler hash before it is
    /// saved (<see cref="CliTestHarness.StampForChildCli"/>, whose comment states
    /// what that suppresses): an index built in-process is otherwise refused by
    /// the child with <c>index unusable — the compiler changed</c> whenever the
    /// two load different <c>calor.dll</c> files — under
    /// <c>--collect:"XPlat Code Coverage"</c>, which instruments the host's copy,
    /// and equally in a tree where both build configurations exist, since a Debug
    /// test host is handed the Release binary for the child.
    /// <c>--no-build</c> is kept deliberately: it makes any remaining mismatch a
    /// hard error rather than a silent rebuild that would erase the residual, so
    /// the pin cannot pass by accident — and the assertions below check the
    /// residual line itself, not merely the exit code.</para>
    /// </summary>
    [Fact]
    public void QueryEffects_OnAFileWhoseInferenceDidNotConverge_ReportsTheResidual()
    {
        var dir = NewProject(("lib.calr", Library), ("capped.calr", ThreeHopMutualRecursion));
        var options = new ProjectIndexBuilder.Options(
            dir, "index-v1", ProjectIndexBuilder.DiscoverSources(dir)) { SccFixpointIterationCap = 1 };
        var index = ProjectIndexBuilder.Build(options);
        CliTestHarness.StampForChildCli(index);
        index.Save(Commands.IndexCommand.DefaultOutputDirectory(dir));

        var text = CliTestHarness.RunCli(dir, "query", "effects", "A", "--project", dir, "--no-build");
        Assert.True(
            text.StdErr.Length == 0,
            $"the child must accept the index; it said: {text.StdErr}");
        Assert.Equal(1, text.ExitCode);
        Assert.Contains(
            "function A — effect inference did not converge (Calor0406), facts not recorded",
            text.StdOut);
        Assert.DoesNotContain("declared:", text.StdOut);

        // The control: the un-capped file answers with a row through the same path.
        var control = CliTestHarness.RunCli(dir, "query", "effects", "Double", "--project", dir, "--no-build");
        Assert.True(control.ExitCode == 0, control.StdOut + control.StdErr);
        Assert.Contains("declared: [pure]", control.StdOut);
        Assert.DoesNotContain("did not converge", control.StdOut);
    }

    /// <summary>
    /// A → B → C → A, all printing (the index's binder has no BCL references, so
    /// the fixture stays on core statements). One effect shared by the ring
    /// means round 1 changes every member, so a cap of 1 fires.
    /// </summary>
    private const string ThreeHopMutualRecursion = """
        module Ring Ring block
          func A (int:n) → int
            ! cw
            Console.WriteLine("a")
            if (n > 0)
              return B((n - 1))
            return n

          func B (int:n) → int
            ! cw
            Console.WriteLine("b")
            if (n > 0)
              return C((n - 1))
            return n

          func C (int:n) → int
            ! cw
            Console.WriteLine("c")
            if (n > 0)
              return A((n - 1))
            return n
        """;

    private const string ThreeHopRank1Chain = """
        module Chain Chain block
          func Run <! e> (Func<int>:g ! e) → int
            ! e
            return g()

          func Outer (Func<int>:h ! cw) → int
            ! cw
            return Run(h)

          func Top (Func<int>:q ! cw) → int
            ! cw
            return Outer(q)

          func Top2 (Func<int>:r ! cw) → int
            ! cw
            return Top(r)
        """;

    [Fact]
    public void AddingOrRemovingAFileIsStale()
    {
        var dir = NewProject(("lib.calr", Library), ("app.calr", App));
        var index = ProjectIndexBuilder.Build(OptionsFor(dir));

        File.WriteAllText(Path.Combine(dir, "extra.calr"), """
            module Extra Extra block
              func Nothing () → int
                !
                return 0
            """);
        var afterAdd = ProjectIndexBuilder.CurrentInputs(OptionsFor(dir));
        Assert.Equal(
            ProjectIndex.Freshness.SourcesChanged,
            index.CheckFreshness(
                afterAdd.CompilerHash, afterAdd.OptionsHash, afterAdd.ManifestHash, afterAdd.Files));

        File.Delete(Path.Combine(dir, "extra.calr"));
        File.Delete(Path.Combine(dir, "app.calr"));
        var afterDelete = ProjectIndexBuilder.CurrentInputs(OptionsFor(dir));
        Assert.Equal(
            ProjectIndex.Freshness.SourcesChanged,
            index.CheckFreshness(
                afterDelete.CompilerHash, afterDelete.OptionsHash,
                afterDelete.ManifestHash, afterDelete.Files));
    }

    // --- persistence -------------------------------------------------------

    [Fact]
    public void SaveAndLoadRoundTripsContents()
    {
        var dir = NewProject(("lib.calr", Library), ("app.calr", App));
        var built = ProjectIndexBuilder.Build(OptionsFor(dir));
        var output = Path.Combine(dir, "obj", "calor");
        built.Save(output);

        var (loaded, status) = ProjectIndex.Load(output);
        Assert.Equal(ProjectIndex.Freshness.Fresh, status);
        Assert.NotNull(loaded);
        Assert.Equal(built.Declarations.Count, loaded!.Declarations.Count);
        Assert.Equal(built.CallEdges.Count, loaded.CallEdges.Count);
        Assert.Equal(built.Files, loaded.Files);

        var inputs = ProjectIndexBuilder.CurrentInputs(OptionsFor(dir));
        Assert.Equal(
            ProjectIndex.Freshness.Fresh,
            loaded.CheckFreshness(
                inputs.CompilerHash, inputs.OptionsHash, inputs.ManifestHash, inputs.Files));
    }

    [Fact]
    public void CorruptIndexIsUnreadableRatherThanTrusted()
    {
        var dir = NewProject(("lib.calr", Library));
        var output = Path.Combine(dir, "obj", "calor");
        Directory.CreateDirectory(output);
        File.WriteAllText(ProjectIndex.PathFor(output), "{ this is not json");

        var (index, status) = ProjectIndex.Load(output);
        Assert.Null(index);
        Assert.Equal(ProjectIndex.Freshness.Unreadable, status);
    }

    [Fact]
    public void BuildIsDeterministicRegardlessOfInputOrder()
    {
        // Gate 2 compares index contents byte-for-byte, so ordering may not
        // follow the order files happened to be enumerated in.
        var dir = NewProject(("lib.calr", Library), ("app.calr", App));
        var sources = ProjectIndexBuilder.DiscoverSources(dir);

        var forward = ProjectIndexBuilder.Build(
            new ProjectIndexBuilder.Options(dir, "t", sources));
        var reversed = ProjectIndexBuilder.Build(
            new ProjectIndexBuilder.Options(dir, "t", sources.Reverse().ToArray()));

        var a = Path.Combine(dir, "a");
        var b = Path.Combine(dir, "b");
        forward.Save(a);
        reversed.Save(b);
        Assert.Equal(
            File.ReadAllText(ProjectIndex.PathFor(a)),
            File.ReadAllText(ProjectIndex.PathFor(b)));
    }

    // --- residual ----------------------------------------------------------

    [Fact]
    public void UnresolvedAndAmbiguousCallsAreNamedNotDropped()
    {
        // An index that reports its edges and stays silent about what it could
        // not resolve is the shape this project keeps paying for.
        var dir = NewProject(
            ("a.calr", """
                module A A block
                  func Shared () → int
                    !
                    return 1

                  func Caller () → int
                    !
                    return Missing()
                """),
            ("b.calr", """
                module B B block
                  func Shared () → int
                    !
                    return 2
                """),
            ("c.calr", """
                module C C block
                  func Ask () → int
                    !
                    return Shared()
                """));

        var index = ProjectIndexBuilder.Build(OptionsFor(dir));

        Assert.False(index.Residual.IsEmpty);
        Assert.Contains(index.Residual.UnresolvedCalls, entry => entry.Target == "Missing");
        // `Shared` is declared twice, so the cross-file call from c.calr cannot
        // be attributed — and the ambiguity is named, not merely counted.
        Assert.Contains("Shared", index.Residual.AmbiguousCallees);
        Assert.DoesNotContain(
            index.CallEdges,
            edge => edge.File == "c.calr");
    }

    [Fact]
    public void UnreadableFilesAreReportedNotSilentlySkipped()
    {
        var dir = NewProject(
            ("good.calr", Library),
            ("broken.calr", "§M{Broken}\n  this is not Calor\n"));

        var index = ProjectIndexBuilder.Build(OptionsFor(dir));
        Assert.Contains("broken.calr", index.Residual.UnreadableFiles);
        Assert.Contains(index.Declarations, declaration => declaration.Name == "Double");
    }

    // --- contents ----------------------------------------------------------

    /// <summary>
    /// A native module-qualified call into another file (<c>OrderService.SaveOrder()</c>)
    /// is charged to the caller's inferred row the way <c>calor build</c> charges
    /// it. 0.30 regression: the summary was built without the driver's cross-module
    /// map and recorded the call as <c>&lt;expression&gt;.SaveOrder</c>, so the
    /// callee's <c>db:w</c> never reached the caller and an undeclared write was
    /// indexed as fitting.
    /// </summary>
    [Fact]
    public void EffectsFacet_NativeQualifiedCrossFileCall_IsChargedToTheCaller()
    {
        const string orderService = """
            module OrderService OrderService block
              func SaveOrder () → void
                ! db:w
                return
            """;
        const string handler = """
            module Handler Handler block
              func HandleRequest () → void
                !
                OrderService.SaveOrder()
            """;
        var dir = NewProject(("orders.calr", orderService), ("handler.calr", handler));
        var index = ProjectIndexBuilder.Build(OptionsFor(dir));

        var row = Assert.Single(index.EffectRows, row => row.Name == "HandleRequest");
        Assert.NotNull(row.InferredRow);
        Assert.Contains("db:w", row.InferredRow!.Display, StringComparison.Ordinal);
        Assert.NotEqual("fits", row.Verdict);
    }

    [Fact]
    public void CrossFileCallProducesAnEdgeWithItsCaller()
    {
        var dir = NewProject(("lib.calr", Library), ("app.calr", App));
        var index = ProjectIndexBuilder.Build(OptionsFor(dir));

        var callee = Assert.Single(
            index.Declarations.Where(declaration => declaration.Name == "Double"));
        var caller = Assert.Single(
            index.Declarations.Where(declaration => declaration.Name == "Run"));
        var edge = Assert.Single(index.CallEdges);

        Assert.Equal(caller.SymbolId, edge.CallerSymbolId);
        Assert.Equal(callee.SymbolId, edge.CalleeSymbolId);
        Assert.Equal("app.calr", edge.File);
        Assert.True(index.Residual.IsEmpty);
    }
}
