using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Effects;
using Calor.Compiler.Parsing;
using Xunit;

namespace Calor.Enforcement.Tests;

/// <summary>
/// v0.16 W5 — "Silent stop made loud, in the effects band" (roadmap-v0.16.md §3.1
/// W5, gate 11, §6 rows "ProcessScc emits Calor0600" / "PropagateInstantiatedCharges
/// cap silent").
///
/// <para>Two loops in <see cref="EffectEnforcementPass"/> have an iteration cap:
/// the SCC fixpoint in <c>ProcessScc</c> (default 100 rounds, floored at the
/// SCC's size + 1) and the instantiated-charge worklist in
/// <c>PropagateInstantiatedCharges</c> (default 10 000 steps). Before 0.16 the
/// first reported the API-strictness code Calor0600 as a warning and the second
/// said nothing. Both now report <b>Calor0406 <c>EffectInferenceDidNotConverge</c></b>
/// as an error. The caps are injectable so these pins drive three-hop fixtures
/// into the cap at 2 instead of building a hundred-function SCC.</para>
///
/// <para>Gate 11's discriminating pins are
/// <see cref="ProcessScc_CapHit_Calor0406_IsReported"/> and
/// <see cref="PropagateInstantiatedCharges_CapHit_Calor0406_IsReported"/>:
/// revert either emission and its pin is red.</para>
/// </summary>
public class NonConvergenceTests
{
    // ------------------------------------------------------------------
    // Fixtures
    // ------------------------------------------------------------------

    /// <summary>
    /// A → B → C → A, each member contributing a DISTINCT effect, so the SCC
    /// fixpoint needs more than one growing round: a round carries an effect
    /// along a forward edge at once but along a back edge only one hop, so the
    /// ring converges in three rounds — two that grow and one that confirms —
    /// whichever order Tarjan hands the members back in. Every member declares
    /// the full union so the converged program is clean and the only thing a cap
    /// can add is Calor0406.
    /// </summary>
    private const string ThreeHopMutualRecursion = """
        §M{M}
          §F{A:pub} (i32:n) -> i32
            §E{cw,cr,fs:r}
            §C{Console.WriteLine} §A "a" §/C
            §IF (> n 0)
              §R §C{B} §A (- n 1) §/C
            §R n
          §F{B:pub} (i32:n) -> i32
            §E{cw,cr,fs:r}
            §B{s:str} §C{Console.ReadLine}
            §IF (> n 0)
              §R §C{C} §A (- n 1) §/C
            §R n
          §F{C:pub} (i32:n) -> i32
            §E{cw,cr,fs:r}
            §B{t:str} §C{File.ReadAllText} §A "x" §/C
            §IF (> n 0)
              §R §C{A} §A (- n 1) §/C
            §R n
        """;

    /// <summary>
    /// The E3b three-hop rank-1 chain (PR #1106,
    /// <c>StrictnessBatchTests.GenericInstantiation_ChargePropagatesThroughThreeHops</c>):
    /// <c>Run&lt;eff e&gt;</c> is instantiated at <c>cw</c> inside <c>Outer</c>, and the
    /// charge must travel <c>Outer → Top → Top2</c>. Only <c>Outer</c> seeds the
    /// worklist, so the propagation takes exactly three dequeues: <c>Outer</c>
    /// (charging <c>Top</c>), <c>Top</c> (charging <c>Top2</c>), <c>Top2</c> (no
    /// callers). <c>Top2</c> under-declares, so whether it was charged is
    /// observable as its Calor0410.
    /// </summary>
    private const string ThreeHopRank1Chain = """
        module M M block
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
            !
            return Top(r)
        """;

    /// <summary>
    /// One hop deeper — <c>Outer → Top → Top2 → Top3</c> — so a cap of 2 leaves
    /// <c>Top3</c> UNCHARGED (the dequeue of <c>Top2</c>, which would charge it,
    /// never happens) and the silent hole W5 closes is observable as
    /// <c>Top3</c>'s missing Calor0410.
    /// </summary>
    private const string FourHopRank1Chain = """
        module M M block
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

          func Top3 (Func<int>:s ! cw) → int
            !
            return Top2(s)
        """;

    private const string SelfRecursive = """
        module M M block
          func Fact (int:n) → int
            ! cw
            Console.WriteLine("step")
            if (n <= 1)
              return 1
            return (n * Fact((n - 1)))
        """;

    private const string NoRecursionNoRows = """
        module M M block
          func Leaf () → void
            ! cw
            Console.WriteLine("leaf")

          func Root () → void
            ! cw
            Leaf()
        """;

    // Frozen inputs above retain the original theory identities. These native
    // mirrors keep their declared rows, call edges and namespace-qualified owners.
    private const string ThreeHopMutualRecursionCurrentNative = """
        module M M
          func A public (int:n) → int
            ! cw,cr,fs:r
            Console.WriteLine("a")
            if n > 0
              return B(n - 1)
            return n
          func B public (int:n) → int
            ! cw,cr,fs:r
            let string:s = Console.ReadLine()
            if n > 0
              return C(n - 1)
            return n
          func C public (int:n) → int
            ! cw,cr,fs:r
            let string:t = File.ReadAllText("x")
            if n > 0
              return A(n - 1)
            return n
        """;

    private const string UnderDeclaredMutualRecursionCurrentNative = """
        module M M
          func A public (int:n) → int
            ! cw,cr,fs:r
            Console.WriteLine("a")
            if n > 0
              return B(n - 1)
            return n
          func B public (int:n) → int
            ! cw,cr,fs:r
            let string:s = Console.ReadLine()
            if n > 0
              return C(n - 1)
            return n
          func C public (int:n) → int
            ! cw,cr
            let string:t = File.ReadAllText("x")
            if n > 0
              return A(n - 1)
            return n
        """;

    private const string ThreeHopRank1ChainCurrentNative = """
        module M M
          func Run<!e> public (Func<int>:g ! e) → int
            ! e
            return g()
          func Outer public (Func<int>:h ! cw) → int
            ! cw
            return Run(h)
          func Top public (Func<int>:q ! cw) → int
            ! cw
            return Outer(q)
          func Top2 public (Func<int>:r ! cw) → int
            !
            return Top(r)
        """;

    private const string FourHopRank1ChainCurrentNative = """
        module M M
          func Run<!e> public (Func<int>:g ! e) → int
            ! e
            return g()
          func Outer public (Func<int>:h ! cw) → int
            ! cw
            return Run(h)
          func Top public (Func<int>:q ! cw) → int
            ! cw
            return Outer(q)
          func Top2 public (Func<int>:r ! cw) → int
            ! cw
            return Top(r)
          func Top3 public (Func<int>:s ! cw) → int
            !
            return Top2(s)
        """;

    private const string SelfRecursiveCurrentNative = """
        module M M
          func Fact public (int:n) → int
            ! cw
            Console.WriteLine("step")
            if n <= 1
              return 1
            return n * Fact(n - 1)
        """;

    private const string NoRecursionNoRowsCurrentNative = """
        module M M
          func Leaf public () → void
            ! cw
            Console.WriteLine("leaf")
          func Root public () → void
            ! cw
            Leaf()
        """;

    /// <summary>
    /// A ring of <paramref name="n"/> functions, <c>F1 → F2 → … → Fn → F1</c>,
    /// each declaring <c>cw</c> and one of them printing. One SCC of n members
    /// sharing one effect: every member changes in round 1, so a cap of 1 fires
    /// and names all n.
    /// </summary>
    private static string Ring(int n)
    {
        var sb = new StringBuilder("module M M block\n");
        for (var i = 1; i <= n; i++)
        {
            var next = i == n ? 1 : i + 1;
            sb.Append($"  §F{{F{i}:pub}} (i32:n) -> i32\n    §E{{cw}}\n");
            if (i == 1)
                sb.Append("    §C{Console.WriteLine} §A \"x\" §/C\n");
            sb.Append($"    §IF (> n 0)\n      §R §C{{F{next}}} §A (- n 1) §/C\n    §R n\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// The reviewer's counter-example to "a >100-member ring of distinct effects":
    /// a doubly-linked chain <c>A1 ⇄ A2 ⇄ … ⇄ An</c> sharing ONE effect (only
    /// <c>A1</c> prints). Under Tarjan's pop order the effect travels the chain
    /// one back edge per round, so the SCC needs about n rounds — n = 101 hits a
    /// flat cap of 100 (measured), which is why the effective default cap is
    /// floored at the SCC's size + 1.
    /// </summary>
    private static string DoubleChain(int n)
    {
        var sb = new StringBuilder("module M M block\n");
        for (var i = 1; i <= n; i++)
        {
            sb.Append($"  §F{{A{i}:pub}} (i32:n) -> i32\n    §E{{cw}}\n");
            if (i == 1)
                sb.Append("    §C{Console.WriteLine} §A \"x\" §/C\n");
            sb.Append("    §IF (> n 0)\n");
            if (i < n)
                sb.Append($"      §B{{u{i}:i32}} §C{{A{i + 1}}} §A (- n 1) §/C\n");
            sb.Append(i > 1 ? $"      §R §C{{A{i - 1}}} §A (- n 1) §/C\n" : "      §R 0\n");
            sb.Append("    §R n\n");
        }
        return sb.ToString();
    }

    private static string RingCurrentNative(int n)
    {
        var sb = new StringBuilder("module M M\n");
        for (var i = 1; i <= n; i++)
        {
            var next = i == n ? 1 : i + 1;
            sb.Append($"  func F{i} public (int:n) → int\n    ! cw\n");
            if (i == 1)
                sb.Append("    Console.WriteLine(\"x\")\n");
            sb.Append($"    if n > 0\n      return F{next}(n - 1)\n    return n\n");
        }
        return sb.ToString();
    }

    private static string DoubleChainCurrentNative(int n)
    {
        var sb = new StringBuilder("module M M\n");
        for (var i = 1; i <= n; i++)
        {
            sb.Append($"  func A{i} public (int:n) → int\n    ! cw\n");
            if (i == 1)
                sb.Append("    Console.WriteLine(\"x\")\n");
            sb.Append("    if n > 0\n");
            if (i < n)
                sb.Append($"      let int:u{i} = A{i + 1}(n - 1)\n");
            sb.Append(i > 1 ? $"      return A{i - 1}(n - 1)\n" : "      return 0\n");
            sb.Append("    return n\n");
        }
        return sb.ToString();
    }

    private static (ModuleNode Module, DiagnosticBag Diagnostics) Parse(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(
            new Lexer(source, diagnostics).TokenizeAllForParser(),
            diagnostics).Parse();
        Assert.False(diagnostics.HasErrors,
            "fixture must parse: " + string.Join("; ", diagnostics.Errors.Select(d => d.Message)));
        return (module, diagnostics);
    }

    /// <summary>
    /// Runs the pass directly with injected caps. <c>null</c> configures nothing
    /// for that cap — assigning it is the identity (#1142) — so the negative pins
    /// see the same effective caps the compiler driver (<c>Program.cs</c>) uses,
    /// including the size-floored SCC cap.
    /// </summary>
    private static DiagnosticBag Enforce(
        string source,
        int? sccCap = null,
        int? chargeCap = null,
        UnknownCallPolicy policy = UnknownCallPolicy.Strict)
    {
        var (module, diagnostics) = Parse(source);
        var pass = new EffectEnforcementPass(diagnostics, policy)
        {
            SccFixpointIterationCap = sccCap,
            InstantiatedChargeIterationCap = chargeCap,
        };
        pass.Enforce(module);
        return diagnostics;
    }

    private static IReadOnlyList<Diagnostic> NonConvergence(DiagnosticBag diagnostics) =>
        diagnostics.Where(d => d.Code == DiagnosticCode.EffectInferenceDidNotConverge).ToList();

    // ------------------------------------------------------------------
    // Gate 11 pin 1 — ProcessScc
    // ------------------------------------------------------------------

    /// <summary>
    /// Gate 11, denominator 1 (<c>ProcessScc</c>). Discriminating revert: delete
    /// the <c>if (changed) ReportDidNotConverge(...)</c> after the fixpoint loop
    /// and this is red.
    /// </summary>
    [Fact]
    public void ProcessScc_CapHit_Calor0406_IsReported()
    {
        var diagnostics = Enforce(ThreeHopMutualRecursionCurrentNative, sccCap: 2);

        var reported = Assert.Single(NonConvergence(diagnostics));
        Assert.Equal(DiagnosticSeverity.Error, reported.Severity);
        Assert.Contains(reported, diagnostics.Errors);

        // (e) the message names the site, the cap, and the functions involved.
        Assert.Contains("SCC fixpoint", reported.Message);
        Assert.Contains("cap of 2 rounds", reported.Message);
        Assert.Contains("'A'", reported.Message);
        Assert.Contains("'B'", reported.Message);
        Assert.Contains("'C'", reported.Message);
        Assert.DoesNotContain("instantiated-charge", reported.Message);
    }

    [Fact]
    public void ProcessScc_CapHit_IsReportedAtTheDeclarationOfAnSccMember()
    {
        var (module, diagnostics) = Parse(ThreeHopMutualRecursionCurrentNative);
        new EffectEnforcementPass(diagnostics) { SccFixpointIterationCap = 2 }.Enforce(module);

        var reported = Assert.Single(NonConvergence(diagnostics));
        var memberSpans = module.Functions.Select(f => f.Span).ToList();
        Assert.Contains(reported.Span, memberSpans);
    }

    /// <summary>
    /// (c) negative pin: the same fixture at the default cap converges — no
    /// Calor0406, and nothing else either, since every member declares the union.
    /// </summary>
    [Fact]
    public void ProcessScc_DefaultCap_Converges_NoCalor0406()
    {
        var diagnostics = Enforce(ThreeHopMutualRecursionCurrentNative);

        Assert.Empty(NonConvergence(diagnostics));
        Assert.Empty(diagnostics.Errors);
    }

    /// <summary>
    /// The three-hop ring converges in three rounds (two growing, one confirming)
    /// in both declaration orders, so the edge is 2 | 3: caps of 1 and 2 fire,
    /// 3 and above are silent. Pins that the cap is compared against the injected
    /// value and not a constant.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    public void ProcessScc_CapBoundary(int cap, bool expectReport)
    {
        var diagnostics = Enforce(ThreeHopMutualRecursionCurrentNative, sccCap: cap);

        if (expectReport)
        {
            var reported = Assert.Single(NonConvergence(diagnostics));
            Assert.Contains($"cap of {cap} rounds", reported.Message);
        }
        else
        {
            Assert.Empty(NonConvergence(diagnostics));
        }
    }

    /// <summary>
    /// A directly self-recursive function is a singleton SCC with a self edge and
    /// goes through the same fixpoint loop (the #785-era fix). It needs two
    /// rounds — one to grow, one to confirm — so a cap of 1 fires and 2 does not.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void ProcessScc_SelfRecursiveSingleton_HonoursTheCap(int cap, bool expectReport)
    {
        var diagnostics = Enforce(SelfRecursiveCurrentNative, sccCap: cap);

        var reported = NonConvergence(diagnostics);
        if (expectReport)
        {
            Assert.Contains("'Fact'", Assert.Single(reported).Message);
        }
        else
        {
            Assert.Empty(reported);
            Assert.Empty(diagnostics.Errors);
        }
    }

    /// <summary>
    /// A non-recursive singleton never enters the fixpoint loop, so no cap — not
    /// even 1 — can make it report.
    /// </summary>
    [Fact]
    public void ProcessScc_NonRecursive_NeverReports_EvenAtCapOne()
    {
        var diagnostics = Enforce(NoRecursionNoRowsCurrentNative, sccCap: 1, chargeCap: 1);

        Assert.Empty(NonConvergence(diagnostics));
        Assert.Empty(diagnostics.Errors);
    }

    /// <summary>
    /// The message lists at most eight names and then counts the rest: an
    /// eleven-member ring at cap 1 names eight and says "and 3 more". The same
    /// ring at the default cap converges.
    /// </summary>
    [Fact]
    public void ProcessScc_MessageTruncatesAfterEightNames()
    {
        var capped = Enforce(RingCurrentNative(11), sccCap: 1);
        var reported = Assert.Single(NonConvergence(capped));
        Assert.Contains(", and 3 more", reported.Message);
        Assert.Equal(8, Regex.Matches(reported.Message, @"'F\d+'").Count);

        Assert.Empty(NonConvergence(Enforce(RingCurrentNative(11))));
    }

    // ------------------------------------------------------------------
    // The size-floored default (review #2 M2)
    // ------------------------------------------------------------------

    /// <summary>
    /// The default SCC cap is not a flat 100: a doubly-linked chain of 101
    /// functions sharing one effect needs about 101 rounds under Tarjan's order
    /// (measured by the reviewer: 99 clean, 101 and 150 red at a flat 100), and
    /// a well-behaved program must never see Calor0406. With the floor at
    /// <c>scc.Count + 1</c> both sizes converge at the default.
    /// </summary>
    [Theory]
    [InlineData(101)]
    [InlineData(150)]
    public void DoubleChain_AtTheDefaultCap_Converges(int n)
    {
        var diagnostics = Enforce(DoubleChainCurrentNative(n));

        Assert.Empty(NonConvergence(diagnostics));
        Assert.Empty(diagnostics.Errors);
    }

    /// <summary>
    /// …and it is the floor that saves it: the same chain with a flat 100
    /// INJECTED is red, which also proves an injected cap is used verbatim
    /// (the pins above rely on that).
    /// </summary>
    [Fact]
    public void DoubleChain101_AtAnInjectedFlatCapOf100_DoesNotConverge()
    {
        var diagnostics = Enforce(DoubleChainCurrentNative(101), sccCap: 100);

        var reported = Assert.Single(NonConvergence(diagnostics));
        Assert.Contains("cap of 100 rounds", reported.Message);
        Assert.Contains(", and 93 more", reported.Message);
    }

    [Theory]
    [InlineData(1, 100)]
    [InlineData(3, 100)]
    [InlineData(99, 100)]
    [InlineData(100, 101)]
    [InlineData(150, 151)]
    public void EffectiveSccCap_WhenNothingIsInjected_IsTheDefaultFlooredAtSizePlusOne(int sccSize, int expected)
    {
        var pass = new EffectEnforcementPass(new DiagnosticBag());
        Assert.Equal(expected, pass.EffectiveSccFixpointIterationCap(sccSize));
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(2, 150)]
    [InlineData(500, 150)]
    public void EffectiveSccCap_WhenInjected_IsTheInjectedValueVerbatim(int injected, int sccSize)
    {
        var pass = new EffectEnforcementPass(new DiagnosticBag()) { SccFixpointIterationCap = injected };
        Assert.Equal(injected, pass.EffectiveSccFixpointIterationCap(sccSize));
    }

    /// <summary>
    /// #1142 — configured-vs-defaulted lives in the value, not in whether the
    /// initializer was written. Assigning <c>null</c> must leave the size floor
    /// on (before #1142 assigning the property at all switched it off), and an
    /// explicit value — even the default — is honored verbatim.
    /// </summary>
    [Fact]
    public void EffectiveCaps_AssigningNull_IsTheSameAsNotAssigning()
    {
        var unassigned = new EffectEnforcementPass(new DiagnosticBag());
        var assignedNull = new EffectEnforcementPass(new DiagnosticBag())
        {
            SccFixpointIterationCap = null,
            InstantiatedChargeIterationCap = null,
        };
        var assignedDefault = new EffectEnforcementPass(new DiagnosticBag())
        {
            SccFixpointIterationCap = EffectEnforcementPass.DefaultSccFixpointIterationCap,
        };

        Assert.Equal(501, unassigned.EffectiveSccFixpointIterationCap(500));
        Assert.Equal(501, assignedNull.EffectiveSccFixpointIterationCap(500));
        Assert.Equal(
            EffectEnforcementPass.DefaultSccFixpointIterationCap,
            assignedDefault.EffectiveSccFixpointIterationCap(500));
        Assert.Equal(
            EffectEnforcementPass.DefaultInstantiatedChargeIterationCap,
            assignedNull.EffectiveInstantiatedChargeIterationCap);
    }

    // ------------------------------------------------------------------
    // Gate 11 pin 2 — PropagateInstantiatedCharges
    // ------------------------------------------------------------------

    /// <summary>
    /// Gate 11, denominator 2 (<c>PropagateInstantiatedCharges</c>). Discriminating
    /// revert: delete the <c>if (queue.Count > 0) ReportDidNotConverge(...)</c>
    /// after the worklist and this is red.
    /// </summary>
    [Fact]
    public void PropagateInstantiatedCharges_CapHit_Calor0406_IsReported()
    {
        var diagnostics = Enforce(ThreeHopRank1ChainCurrentNative, chargeCap: 2);

        var reported = Assert.Single(NonConvergence(diagnostics));
        Assert.Equal(DiagnosticSeverity.Error, reported.Severity);
        Assert.Contains(reported, diagnostics.Errors);

        // (e) the message names the site, the cap, and the function still queued.
        Assert.Contains("instantiated-charge propagation", reported.Message);
        Assert.Contains("cap of 2 steps", reported.Message);
        Assert.Contains("'Top2'", reported.Message);
        Assert.DoesNotContain("SCC fixpoint", reported.Message);
    }

    /// <summary>
    /// What a cap hit MEANS, made observable: on the four-hop chain at cap 2 the
    /// dequeue that would charge <c>Top3</c> never happens, so <c>Top3</c> has no
    /// Calor0410 — before W5 that program compiled clean, laundering <c>cw</c>.
    /// Calor0406 is the only thing standing between that and "Compilation
    /// successful".
    /// </summary>
    [Fact]
    public void PropagateInstantiatedCharges_CapHit_TheUnchargedCallerIsSilent_SoCalor0406_IsTheOnlyError()
    {
        var diagnostics = Enforce(FourHopRank1ChainCurrentNative, chargeCap: 2);

        Assert.DoesNotContain(diagnostics,
            d => d.Code == DiagnosticCode.ForbiddenEffect && d.Message.Contains("'Top3'"));
        var onlyError = Assert.Single(diagnostics.Errors);
        Assert.Equal(DiagnosticCode.EffectInferenceDidNotConverge, onlyError.Code);
        Assert.Contains("'Top2'", onlyError.Message);
    }

    [Fact]
    public void PropagateInstantiatedCharges_CapHit_IsReportedAtTheFirstUnprocessedFunction()
    {
        var (module, diagnostics) = Parse(ThreeHopRank1ChainCurrentNative);
        new EffectEnforcementPass(diagnostics) { InstantiatedChargeIterationCap = 2 }.Enforce(module);

        var reported = Assert.Single(NonConvergence(diagnostics));
        var top2 = Assert.Single(module.Functions, f => f.Name == "Top2");
        Assert.Equal(top2.Span, reported.Span);
    }

    /// <summary>
    /// (c) negative pin: at the default cap the chain converges — no Calor0406 —
    /// and the propagation reached <c>Top2</c>, whose Calor0410 is the proof.
    /// </summary>
    [Fact]
    public void PropagateInstantiatedCharges_DefaultCap_Converges_NoCalor0406()
    {
        var diagnostics = Enforce(ThreeHopRank1ChainCurrentNative);

        Assert.Empty(NonConvergence(diagnostics));
        Assert.Contains(diagnostics,
            d => d.Code == DiagnosticCode.ForbiddenEffect
              && d.Message.Contains("Function 'Top2' uses effect 'cw' but does not declare it"));
    }

    /// <summary>
    /// The four-hop chain needs exactly four dequeues (<c>Outer</c>, <c>Top</c>,
    /// <c>Top2</c>, <c>Top3</c>), so 4 is the smallest cap that converges and the
    /// boundary is pinned on both sides. <c>Top3</c> is charged by the third
    /// dequeue, so caps 1–2 leave it silent, cap 3 charges it but still reports
    /// (Top3 is left queued — the pass does not know it has no callers without
    /// doing the work, and says so), and 4+ is clean. The cap is shown to be the
    /// injected value rather than a constant.
    /// </summary>
    [Theory]
    [InlineData(1, true, false)]
    [InlineData(2, true, false)]
    [InlineData(3, true, true)]
    [InlineData(4, false, true)]
    [InlineData(5, false, true)]
    public void PropagateInstantiatedCharges_CapBoundary(int cap, bool expectReport, bool expectTop3Charged)
    {
        var diagnostics = Enforce(FourHopRank1ChainCurrentNative, chargeCap: cap);

        var top3Charged = diagnostics.Any(
            d => d.Code == DiagnosticCode.ForbiddenEffect && d.Message.Contains("'Top3'"));
        Assert.Equal(expectTop3Charged, top3Charged);

        if (expectReport)
        {
            var reported = Assert.Single(NonConvergence(diagnostics));
            Assert.Contains($"cap of {cap} steps", reported.Message);
        }
        else
        {
            Assert.Empty(NonConvergence(diagnostics));
        }
    }

    /// <summary>
    /// The two caps are independent: injecting one leaves the other loop at its
    /// default, so a fixture that stresses only the SCC loop reports only the SCC
    /// site and vice versa.
    /// </summary>
    [Fact]
    public void Caps_AreIndependent_EachSiteReportsOnlyItself()
    {
        var sccOnly = Enforce(ThreeHopMutualRecursionCurrentNative, sccCap: 2, chargeCap: 1);
        var reportedScc = Assert.Single(NonConvergence(sccOnly));
        Assert.Contains("SCC fixpoint", reportedScc.Message);

        var chargeOnly = Enforce(ThreeHopRank1ChainCurrentNative, sccCap: 1, chargeCap: 2);
        var reportedCharge = Assert.Single(NonConvergence(chargeOnly));
        Assert.Contains("instantiated-charge propagation", reportedCharge.Message);
    }

    // ------------------------------------------------------------------
    // Severity under every policy (review #1 MAJOR 1)
    // ------------------------------------------------------------------

    /// <summary>
    /// "Always an error, and no flag waives it" (effects.md, Diagnostic.cs):
    /// <c>--permissive-effects</c> demotes Calor0410 and silences Calor0425, and
    /// must not touch Calor0406 at either site. <c>HasErrors</c> is what the
    /// driver reads to fail the build.
    /// </summary>
    [Theory]
    [InlineData("scc", UnknownCallPolicy.Permissive)]
    [InlineData("scc", UnknownCallPolicy.Strict)]
    [InlineData("worklist", UnknownCallPolicy.Permissive)]
    [InlineData("worklist", UnknownCallPolicy.Strict)]
    public void Calor0406_IsAnError_UnderEveryPolicy(string site, UnknownCallPolicy policy)
    {
        var diagnostics = site == "scc"
            ? Enforce(ThreeHopMutualRecursionCurrentNative, sccCap: 2, policy: policy)
            : Enforce(ThreeHopRank1ChainCurrentNative, chargeCap: 2, policy: policy);

        var reported = Assert.Single(NonConvergence(diagnostics));
        Assert.Equal(DiagnosticSeverity.Error, reported.Severity);
        Assert.True(diagnostics.HasErrors);
        Assert.Contains(reported, diagnostics.Errors);
    }

    /// <summary>
    /// The control for the theory above: Permissive leaves Calor0406 alone.
    /// <para>
    /// <b>Updated 2026-09-04 (roadmap-v0.18 §9.4).</b> This test used to assert that
    /// the same fixture's Calor0410 came back as a WARNING. It no longer does, and the
    /// change is the point: the forbidden effect here is <c>fs:r</c>, a NAMED effect
    /// reached through <c>File.ReadAllText</c>. That is "we know it is wrong", and no
    /// flag demotes it now — matching what the compiler already said about Calor0424
    /// ("never waived, at any site, by any flag") and about Calor0425 ("a waiver for
    /// <i>we do not know</i> is honest; a waiver for <i>we know it is wrong</i> is
    /// not"). Permissive still waives an <c>EffectKind.Unknown</c> charge; see
    /// <see cref="Permissive_StillWaives_UnknownChargedCalor0410"/>.
    /// </para>
    /// </summary>
    [Fact]
    public void Permissive_DoesNotDemoteNamedCalor0410_AndLeavesCalor0406Alone()
    {
        var underDeclared = ThreeHopMutualRecursion.Replace(
            "§F{C:pub} (i32:n) -> i32\n    §E{cw,cr,fs:r}",
            "§F{C:pub} (i32:n) -> i32\n    §E{cw,cr}",
            StringComparison.Ordinal);
        Assert.NotEqual(ThreeHopMutualRecursion, underDeclared);

        var diagnostics = Enforce(UnderDeclaredMutualRecursionCurrentNative, sccCap: 100, policy: UnknownCallPolicy.Permissive);
        var forbidden = diagnostics.Where(d => d.Code == DiagnosticCode.ForbiddenEffect).ToList();
        Assert.NotEmpty(forbidden);

        // 'fs:r' is a named effect, so Permissive does not touch it.
        Assert.All(forbidden, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        Assert.All(forbidden, d => Assert.Contains("fs:r", d.Message, StringComparison.Ordinal));

        var capped = Enforce(UnderDeclaredMutualRecursionCurrentNative, sccCap: 2, policy: UnknownCallPolicy.Permissive);
        Assert.Equal(DiagnosticSeverity.Error, Assert.Single(NonConvergence(capped)).Severity);
    }

    /// <summary>
    /// The other half of the 2026-09-04 adjudication, and the one that makes it a
    /// SCOPING of <c>--permissive-effects</c> rather than a removal: a Calor0410 whose
    /// forbidden effect is <c>EffectKind.Unknown</c> is still demoted under Permissive.
    /// <para>
    /// That charge means the pass could not name the value it was charging — "we cannot
    /// tell" — which is exactly what the flag exists to waive. Here <c>Twice</c> passes
    /// a field the pass cannot resolve to a rowed declaration, so v0.17's S1 fail-closed
    /// rule charges Unknown; under Strict that is an error, under Permissive a warning.
    /// </para>
    /// <para>
    /// Without this test the adjudication is indistinguishable from deleting the flag's
    /// effect on Calor0410 entirely, and the pair
    /// (<see cref="Permissive_DoesNotDemoteNamedCalor0410_AndLeavesCalor0406Alone"/>,
    /// this) is what pins the line between the two halves.
    /// </para>
    /// </summary>
    [Fact]
    public void Permissive_StillWaives_UnknownChargedCalor0410()
    {
        const string source = """
            module UnknownCharge UnknownCharge block
              func RunTwice <! e> (Func<int>:stage ! e) → int
                ! e
                return (stage() + stage())

              class Holder
                field Func<int>:stage private ! cw
                func Twice () → int
                  !
                  return RunTwice(this.stage)
            """;

        const string currentNativeSource = """
            module UnknownCharge UnknownCharge
              func RunTwice<!e> public (Func<int>:stage ! e) → int
                ! e
                return stage() + stage()

              class Holder public
                field Func<int>:stage private ! cw
                func Twice public () → int
                  !
                  return RunTwice(this.stage)
            """;
        Assert.NotEqual(source, currentNativeSource);
        _ = Parse(currentNativeSource);

        var strict = TestHarness.CompileWithEffects(
            currentNativeSource, policy: UnknownCallPolicy.Strict);
        var strictForbidden = strict.Diagnostics
            .Where(d => d.Code == DiagnosticCode.ForbiddenEffect).ToList();
        Assert.NotEmpty(strictForbidden);
        Assert.All(strictForbidden, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));

        var permissive = TestHarness.CompileWithEffects(
            currentNativeSource, policy: UnknownCallPolicy.Permissive);
        var permissiveForbidden = permissive.Diagnostics
            .Where(d => d.Code == DiagnosticCode.ForbiddenEffect).ToList();

        // Waived, not escalated: whatever Permissive leaves is a warning, never an error.
        Assert.DoesNotContain(
            permissive.Diagnostics.Errors,
            d => d.Code == DiagnosticCode.ForbiddenEffect);
        Assert.All(permissiveForbidden, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
    }

    // ------------------------------------------------------------------
    // Defaults and the driver path
    // ------------------------------------------------------------------

    /// <summary>
    /// Gate 11's denominator: the two caps at the values the roadmap cites
    /// (<c>:455</c> cap 100, <c>:1129</c> cap 10 000). A pass constructed with
    /// nothing injected — the <c>Program.cs</c> / SDK / MCP / index path — carries
    /// them.
    /// </summary>
    [Fact]
    public void DefaultCaps_AreTheRoadmapValues_AndApplyWhenNothingIsInjected()
    {
        Assert.Equal(100, EffectEnforcementPass.DefaultSccFixpointIterationCap);
        Assert.Equal(10_000, EffectEnforcementPass.DefaultInstantiatedChargeIterationCap);

        var pass = new EffectEnforcementPass(new DiagnosticBag());
        Assert.Null(pass.SccFixpointIterationCap);
        Assert.Null(pass.InstantiatedChargeIterationCap);
        Assert.Equal(EffectEnforcementPass.DefaultSccFixpointIterationCap, pass.EffectiveSccFixpointIterationCap(1));
        Assert.Equal(EffectEnforcementPass.DefaultInstantiatedChargeIterationCap, pass.EffectiveInstantiatedChargeIterationCap);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Caps_RejectValuesBelowOne(int cap)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new EffectEnforcementPass(new DiagnosticBag()) { SccFixpointIterationCap = cap });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new EffectEnforcementPass(new DiagnosticBag()) { InstantiatedChargeIterationCap = cap });
    }

    /// <summary>
    /// Through the full compiler driver (the path <c>calor build</c> takes), both
    /// fixtures converge at the default caps: no Calor0406 and no Calor0600.
    /// </summary>
    [Theory]
    [InlineData(ThreeHopMutualRecursion)]
    [InlineData(ThreeHopRank1Chain)]
    [InlineData(FourHopRank1Chain)]
    [InlineData(SelfRecursive)]
    public void Driver_DefaultCaps_NoNonConvergenceCodes(string source)
    {
        var currentNativeSource = source switch
        {
            ThreeHopMutualRecursion => ThreeHopMutualRecursionCurrentNative,
            ThreeHopRank1Chain => ThreeHopRank1ChainCurrentNative,
            FourHopRank1Chain => FourHopRank1ChainCurrentNative,
            SelfRecursive => SelfRecursiveCurrentNative,
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        _ = Parse(currentNativeSource);
        var result = TestHarness.Compile(currentNativeSource);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.EffectInferenceDidNotConverge);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == DiagnosticCode.BreakingChangeWithoutMarker);
    }

    // ------------------------------------------------------------------
    // The code itself
    // ------------------------------------------------------------------

    [Fact]
    public void Calor0406_IsReservedInTheEffectsBand()
    {
        Assert.Equal("Calor0406", DiagnosticCode.EffectInferenceDidNotConverge);
        var number = int.Parse(DiagnosticCode.EffectInferenceDidNotConverge["Calor".Length..]);
        Assert.InRange(number, 400, 499);

        // And it is NOT the API-strictness code the SCC site used to borrow.
        Assert.Equal("Calor0600", DiagnosticCode.BreakingChangeWithoutMarker);
        Assert.NotEqual(DiagnosticCode.BreakingChangeWithoutMarker, DiagnosticCode.EffectInferenceDidNotConverge);
    }

    /// <summary>
    /// (d) Calor0600 is retired from the effects pass: neither the quoted string
    /// literal nor the constant that carries it occurs anywhere under
    /// <c>src/Calor.Compiler/Effects/</c>. The constant's NAME is read off
    /// <see cref="DiagnosticCode"/> by reflection (the field whose value is
    /// "Calor0600"), so renaming it cannot silently blind the pin. A source-level
    /// pin, so it catches a reintroduction at any site, not only the two this
    /// item touched; a comment recording the history is fine, an emission is not.
    /// </summary>
    [Fact]
    public void Calor0600_IsNoLongerEmittedAnywhereInTheEffectsPass()
    {
        var effectsDir = Path.Combine(RepoRoot(), "src", "Calor.Compiler", "Effects");
        Assert.True(Directory.Exists(effectsDir), $"Effects directory not found at {effectsDir}");

        var constant = Assert.Single(
            typeof(DiagnosticCode)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string) && (string?)f.GetRawConstantValue() == "Calor0600"));
        var pattern = new Regex($@"""Calor0600""|\b{Regex.Escape(constant.Name)}\b");

        var offenders = Directory
            .EnumerateFiles(effectsDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(file => File.ReadLines(file)
                .Select((line, index) => (File: Path.GetRelativePath(effectsDir, file), Line: index + 1, Text: line))
                .Where(entry => pattern.IsMatch(entry.Text)))
            .Select(entry => $"{entry.File}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        Assert.True(offenders.Count == 0,
            "Calor0600 belongs to the API-strictness band and must not be emitted by the effects pass:\n  "
            + string.Join("\n  ", offenders));
    }

    /// <summary>
    /// The same fixture that used to produce the Calor0600 warning at the SCC cap
    /// now produces Calor0406 and nothing under the old code.
    /// </summary>
    [Fact]
    public void SccCapHit_ProducesCalor0406_NotCalor0600()
    {
        var diagnostics = Enforce(ThreeHopMutualRecursionCurrentNative, sccCap: 2);

        Assert.DoesNotContain(diagnostics, d => d.Code == DiagnosticCode.BreakingChangeWithoutMarker);
        Assert.Contains(diagnostics, d => d.Code == DiagnosticCode.EffectInferenceDidNotConverge);
    }

    /// <summary>
    /// The test assembly runs from <c>tests/Calor.Enforcement.Tests/bin/{cfg}/{tfm}/</c>,
    /// five levels below the repository root — the same walk
    /// <c>EffectsSuggestTests.RepoRoot</c> uses.
    /// </summary>
    private static string RepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
}
