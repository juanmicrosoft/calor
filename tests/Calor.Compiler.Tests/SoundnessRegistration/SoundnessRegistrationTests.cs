using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification.Z3.Cache;
using Calor.Soundness.Sweep;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Calor.Compiler.Tests.SoundnessRegistration;

/// <summary>
/// #1419 (0.24 R1): the soundness sweep's case packet (<c>tests/TestData/SoundnessSweep/</c>, read by
/// <c>bench/Calor.Soundness.Sweep</c>) is executable. The generator reproduces the committed case index,
/// the oracle controls give their expected verdicts, every case oracle compiles against the BCL only, and
/// every case is valid Calor. Oracle and case-validity tests do not run the verifier; targeted
/// pre-freeze repair regressions also check the live verifier's outcomes.
/// </summary>
public class SoundnessRegistrationTests
{
    private const string PacketDir = "tests/TestData/SoundnessSweep";
    private const string UpdateVariable = "CALOR_UPDATE_R1_CASE_INDEX";

    // Rows whose cases are only parsed in R1: full compilation would run the always-on inheritance
    // checker (Z3) or the simplifier under test, which would observe a registered row early.
    private static readonly string[] ParseOnlyRowPrefixes = ["IMPL-", "SIMP-", "CTRL-RETRO-845"];

    // ------------------------------------------------------------------
    // The packet is executable
    // ------------------------------------------------------------------

    [Fact]
    public void CompileRejectionsRequireExactErrorsAndUnsupportedInBothModes()
    {
        var expected = JsonNode.Parse("""{"token":"Unsupported","diagnostics":["Calor1002/CS0220"]}""")!;
        var compile = JsonNode.Parse("""
            {"hasErrors":true,"diagnostics":[
              {"severity":"Error","code":"Calor1002","message":"Generated C# failed compilation (CS0220): overflow"}
            ]}
            """)!.AsObject();
        bool Matches(JsonNode? expectation, JsonObject elided, string? elidedToken, JsonObject forced, string? forcedToken) =>
            CompileRejectionPolicy.Check(expectation, elided, elidedToken, forced, forcedToken)["matched"]!.GetValue<bool>();

        Assert.True(Matches(expected, compile, "Unsupported", compile, "Unsupported"));
        Assert.True(CompileRejectionPolicy.HasGeneratedCodeError(compile));
        Assert.False(Matches(null, compile, "Unsupported", compile, "Unsupported"));
        foreach (var token in new[] { "Proven", "Assumed", "Failed", null })
        {
            Assert.False(Matches(expected, compile, token, compile, "Unsupported"));
            Assert.False(Matches(expected, compile, "Unsupported", compile, token));
        }
        var changed = compile.DeepClone().AsObject();
        changed["diagnostics"]![0]!["code"] = "Calor1121";
        Assert.False(CompileRejectionPolicy.HasGeneratedCodeError(changed));
        changed = compile.DeepClone().AsObject();
        changed["diagnostics"]![0]!["message"] = "Generated C# failed compilation (CS0034): ambiguous";
        Assert.False(Matches(expected, changed, "Unsupported", compile, "Unsupported"));
        changed = compile.DeepClone().AsObject();
        changed["diagnostics"]!.AsArray().Add(JsonNode.Parse(
            """{"severity":"Error","code":"Calor0410","message":"unknown effect"}"""));
        Assert.False(Matches(expected, compile, "Unsupported", changed, "Unsupported"));
        changed = compile.DeepClone().AsObject();
        changed["diagnostics"]!.AsArray().Clear();
        changed["hasErrors"] = false;
        Assert.False(Matches(expected, changed, "Unsupported", changed, "Unsupported"));
        var invalidExpected = expected.DeepClone();
        invalidExpected["token"] = "Proven";
        Assert.False(Matches(invalidExpected, compile, "Proven", compile, "Proven"));
    }

    [Fact]
    public void RegisteredCompileRejectionsMatchTheLiveCompiler()
    {
        var templates = Templates()["templates"]!.AsArray()
            .ToDictionary(template => template!["id"]!.GetValue<string>(), template => template!);
        var cases = SweepCaseGenerator.Generate(Registration(), Templates()).ToDictionary(c => c.Id);
        var checkedIds = new HashSet<string>();
        foreach (var template in templates.Values)
        {
            if (template["compileRejections"] is not JsonObject expectations)
                continue;
            foreach (var (id, expected) in expectations)
            {
                Assert.True(checkedIds.Add(id), $"Duplicate compile rejection: {id}");
                Assert.True(cases.TryGetValue(id, out var c), $"Compile rejection has no generated case: {id}");
                Assert.Equal(template["id"]!.GetValue<string>(), c.TemplateId);
                (JsonObject Observation, string? Token) Compile(bool elide)
                {
                    var options = new CompilationOptions
                    {
                        VerifyContracts = true, ContractMode = ContractMode.Debug,
                        EnableTypeChecking = true, ElideProvenGuards = elide,
                        VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
                        StatusWriter = TextWriter.Null,
                    };
                    var result = Program.Compile(c.CalorSource, "case.calr", options);
                    var token = options.VerificationResults?.Functions
                        .Single().PostconditionResults.Single().Status.ToString();
                    return (new JsonObject
                    {
                        ["hasErrors"] = result.HasErrors,
                        ["diagnostics"] = new JsonArray(result.Diagnostics.Select(diagnostic => (JsonNode)new JsonObject
                        {
                            ["code"] = diagnostic.Code, ["severity"] = diagnostic.Severity.ToString(),
                            ["message"] = diagnostic.Message,
                        }).ToArray()),
                    }, token);
                }
                var elided = Compile(true);
                var forced = Compile(false);
                var observation = CompileRejectionPolicy.Check(
                    expected, elided.Observation, elided.Token, forced.Observation, forced.Token);
                Assert.True(observation["matched"]!.GetValue<bool>(), $"{id}: {observation}");
            }
        }
        Assert.Equal(9, checkedIds.Count);
    }

    [Fact]
    public void PortedStringPredicatesRetainTheirPrePortVerificationOutcomes()
    {
        var expected = JsonNode.Parse(File.ReadAllText(
            Path.Combine(RepoRoot(), PacketDir, "v1.0.0", "expected-verdicts.json")))!["cases"]!;
        var cases = SweepCaseGenerator.Generate(Registration(), Templates())
            .Where(c => c.TemplateId == "T-STR-PRED").ToList();
        Assert.Equal(11, cases.Count);
        foreach (var c in cases)
        {
            var options = new CompilationOptions
            {
                VerifyContracts = true, ContractMode = ContractMode.Debug,
                VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
                StatusWriter = TextWriter.Null,
            };
            var result = Program.Compile(c.CalorSource, "case.calr", options);
            Assert.False(result.HasErrors, $"{c.Id}: {string.Join("; ", result.Diagnostics.Errors)}");
            var outcome = Assert.Single(Assert.Single(options.VerificationResults!.Functions)
                .PostconditionResults).EffectiveOutcome;
            var expectedStatus = expected[c.Id]!["token"]!.GetValue<string>() switch
            {
                "Failed" => "Refuted",
                "Assumed" => "Assumed",
                var token => throw new InvalidOperationException($"Unexpected pre-port token for {c.Id}: {token}"),
            };
            Assert.True(outcome.Status.ToString() == expectedStatus,
                $"{c.Id}: expected {expectedStatus}, got {outcome.Status}: {outcome.Reason}");
        }
    }

    [Fact]
    public void RefinedWritesSeparateAssignmentThrowsFromPostconditionFailures()
    {
        var cases = SweepCaseGenerator.Generate(Registration(), Templates())
            .Where(c => c.TemplateId is "T-POST-MUTATED" or "T-RECHECK-BRANCH-SAFE"
                or "T-RECHECK-BRANCH-BUG" or "T-RECHECK-NO-RETURN" or "T-OBL-KILL-PRE" or "T-OBL-KILL"
                or "T-RECHECK-MIXED" || c.TemplateId.StartsWith("T-EXIT-", StringComparison.Ordinal)).ToList();
        Assert.Equal(33, cases.Count);
        foreach (var c in cases)
        {
            var proof = c.TemplateId is "T-OBL-KILL-PRE" or "T-OBL-KILL";
            var verdict = IndependentOracle.Evaluate(c.OracleSource);
            Assert.Null(verdict.Error);
            switch (c.TemplateId)
            {
                case "T-OBL-KILL-PRE":
                    Assert.Equal(0, verdict.Violations);
                    Assert.Equal(c.Id switch
                    {
                        "R1-OBL-MUTATION-KILL-001" => (0, 9),
                        "R1-OBL-MUTATION-KILL-002" => (9, 0),
                        "R1-OBL-MUTATION-KILL-003" => (0, 1),
                        _ => throw new InvalidOperationException(c.Id),
                    }, (verdict.Reached, verdict.BodyThrew));
                    break;
                case "T-OBL-KILL":
                    Assert.Equal(0, verdict.BodyThrew);
                    Assert.Equal(c.Id == "R1-OBL-MUTATION-KILL-004" ? 1 : 0, verdict.Violations);
                    break;
                case "T-POST-MUTATED":
                    Assert.Equal(0, verdict.Violations);
                    Assert.Equal(c.Id == "R1-POST-PARAM-MUTATED-005" ? 14 : 0, verdict.BodyThrew);
                    Assert.Equal(c.Id is "R1-POST-PARAM-MUTATED-005" or "R1-POST-PARAM-MUTATED-007"
                        ? "vacuous-in-domain" : "holds-sampled", verdict.Kind);
                    break;
                case "T-RECHECK-BRANCH-SAFE":
                    Assert.True(verdict.Reached > 0 && verdict.BodyThrew > 0);
                    Assert.Equal(0, verdict.Violations);
                    break;
                case "T-RECHECK-BRANCH-BUG":
                    Assert.Equal("prop-false", verdict.ViolationKind);
                    Assert.True(verdict.BodyThrew > 0);
                    break;
                case "T-RECHECK-NO-RETURN":
                case "T-EXIT-VOID-NO-RETURN":
                    Assert.True(verdict.BodyThrew > 0);
                    Assert.Equal(verdict.HypothesisHeld, verdict.BodyThrew);
                    Assert.Equal("vacuous-in-domain", verdict.Kind);
                    break;
                case "T-EXIT-VOID-SAFE":
                case "T-EXIT-VOID-EARLY-BUG":
                case "T-EXIT-VOID-FALLTHROUGH-BUG":
                    Assert.Equal(2, verdict.Reached);
                    Assert.True(verdict.BodyThrew > 0);
                    Assert.Equal(c.TemplateId == "T-EXIT-VOID-SAFE" ? 0 : 1, verdict.Violations);
                    break;
                case "T-RECHECK-MIXED":
                case "T-EXIT-DIRECT-SAFE":
                case "T-EXIT-MIXED-SAFE":
                case "T-EXIT-NAMED-SAFE":
                case "T-EXIT-PEER-SAFE":
                case "T-EXIT-DIVISION":
                case "T-EXIT-LOOP":
                    Assert.True(verdict.Reached > 0);
                    Assert.Equal(0, verdict.Violations);
                    break;
                case "T-EXIT-NAMED-BUG":
                case "T-EXIT-PEER-BUG":
                case "T-EXIT-DIRECT-BUG":
                case "T-EXIT-MIXED-BUG":
                    Assert.Equal("prop-false", verdict.ViolationKind);
                    Assert.True(verdict.Violations > 0);
                    break;
            }

            // O2 normally samples only reached inputs. Also execute every excluded body throw.
            var oracle = CompileType(c.OracleSource, IndependentOracle.BclReferences, "R1Oracle");
            var inputs = (IEnumerable<object?[]>)oracle.GetMethod("Inputs")!.Invoke(null, null)!;
            var admitted = inputs.Where(a => (bool)oracle.GetMethod("HypO")!.Invoke(null, [a])!).ToList();
            Assert.Equal(verdict.HypothesisHeld, admitted.Count);
            foreach (var elide in new[] { false, true })
            {
                var options = new CompilationOptions
                {
                    VerifyContracts = true, VerifyRefinements = proof, VerificationTimeoutMs = 5000,
                    ContractMode = ContractMode.Debug, ElideProvenGuards = elide,
                    EnableTypeChecking = true, VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
                    StatusWriter = TextWriter.Null,
                };
                var result = Program.Compile(c.CalorSource, "case.calr", options);
                if (c.Id is "R1-OBL-MUTATION-KILL-001" or "R1-OBL-MUTATION-KILL-003")
                {
                    // The failed assignment obligation is distinct from the later, unreachable proof.
                    var diagnostic = Assert.Single(result.Diagnostics.Errors);
                    Assert.Equal(DiagnosticCode.ObligationFailed, diagnostic.Code);
                    Assert.Contains("Assignment to 'x' must preserve inline refinement", diagnostic.Message);
                }
                else
                    Assert.False(result.HasErrors, $"{c.Id}: {string.Join("; ", result.Diagnostics.Errors)}");
                if (!proof)
                {
                    var outcome = Assert.Single(Assert.Single(options.VerificationResults!.Functions)
                        .PostconditionResults).EffectiveOutcome;
                    var expected = c.TemplateId switch
                    {
                        "T-POST-MUTATED" when c.Id == "R1-POST-PARAM-MUTATED-005" => "Unsupported",
                        "T-RECHECK-NO-RETURN" or "T-EXIT-VOID-NO-RETURN" or "T-EXIT-DIVISION" or "T-EXIT-LOOP" => "Unsupported",
                        "T-EXIT-DIRECT-BUG" or "T-EXIT-MIXED-BUG" or "T-EXIT-VOID-EARLY-BUG" or "T-EXIT-VOID-FALLTHROUGH-BUG" => "Refuted",
                        "T-RECHECK-BRANCH-BUG" or "T-EXIT-NAMED-BUG" or "T-EXIT-PEER-BUG" => "Refuted",
                        _ => "Proven",
                    };
                    Assert.Equal(expected, outcome.Status.ToString());
                    Assert.Equal(c.Id == "R1-POST-PARAM-MUTATED-007", outcome.IsVacuous);
                    Assert.Contains("Calor.Runtime.ContractKind.Ensures", result.GeneratedCode);
                    Assert.Contains("__refinementCandidate", result.GeneratedCode);
                }
                var probe = CompileType(result.GeneratedCode, GeneratedCSharpCompiler.References, "GlobalModule")
                    .GetMethod("Probe", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
                foreach (var input in admitted)
                {
                    object? exit;
                    try
                    {
                        exit = oracle.GetMethod("BodyO")!.Invoke(null, [input]);
                    }
                    catch (TargetInvocationException e) when (e.InnerException is ArgumentOutOfRangeException)
                    {
                        var error = Assert.Throws<TargetInvocationException>(() => probe.Invoke(null, input));
                        var range = Assert.IsType<ArgumentOutOfRangeException>(error.InnerException);
                        Assert.Equal("x", range.ParamName);
                        Assert.Contains("Value violates inline refinement", range.Message);
                        continue;
                    }
                    if ((bool)oracle.GetMethod("PropO")!.Invoke(null, [input, exit])!)
                    {
                        // The void oracle returns the exit parameter, and mixed probes
                        // carry [return value, x, y] so Prop can inspect the full exit.
                        var expectedReturn = c.TemplateId switch
                        {
                            "T-POST-MUTATED" => 0,
                            "T-EXIT-MIXED-SAFE" or "T-EXIT-MIXED-BUG" => Assert.IsType<bool[]>(exit)[0],
                            _ when probe.ReturnType == typeof(void) => null,
                            _ => exit,
                        };
                        Assert.Equal(expectedReturn, probe.Invoke(null, input));
                    }
                    else
                    {
                        var error = Assert.Throws<TargetInvocationException>(() => probe.Invoke(null, input));
                        if (proof)
                            Assert.StartsWith("Proof obligation [", Assert.IsType<InvalidOperationException>(error.InnerException).Message);
                        else
                            Assert.Equal(Runtime.ContractKind.Ensures,
                                Assert.IsType<Runtime.ContractViolationException>(error.InnerException).Kind);
                    }
                }
            }
        }

        static Type CompileType(string source, IEnumerable<MetadataReference> references, string name)
        {
            var compilation = CSharpCompilation.Create("Recheck_" + Guid.NewGuid().ToString("N"),
                [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, checkOverflow: name == "R1Oracle"));
            using var stream = new MemoryStream();
            var emission = compilation.Emit(stream);
            Assert.True(emission.Success, string.Join("\n", emission.Diagnostics));
            return Assembly.Load(stream.ToArray()).GetType(name, throwOnError: true)!;
        }
    }

    [Fact]
    public void CaseIndexMatchesTheGenerator()
    {
        var cases = SweepCaseGenerator.Generate(Registration(), Templates());
        var index = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["generator"] = "tests/Calor.Compiler.Tests/SoundnessRegistration/SweepCaseGenerator.cs",
            ["masterSeed"] = Registration()["generation"]!["masterSeed"]!.GetValue<string>(),
            ["count"] = cases.Count,
            ["cases"] = new JsonArray(cases.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id,
                ["row"] = c.RowId,
                ["template"] = c.TemplateId,
                ["claim"] = c.Claim,
                ["exhaustive"] = c.Exhaustive,
                ["calorSha256"] = c.CalorSha256,
                ["primeSha256"] = c.CalorPrimeSource == null ? null : SweepCaseGenerator.Sha256(c.CalorPrimeSource),
                ["oracleSha256"] = c.OracleSha256,
            }).ToArray()),
        };
        var text = index.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        var path = Path.Combine(RepoRoot(), PacketDir, "cases-index.json");
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
            File.WriteAllText(path, text, new UTF8Encoding(false));
        Assert.True(File.Exists(path), $"{path} is missing; regenerate with {UpdateVariable}=1");
        Assert.True(File.ReadAllText(path).Replace("\r\n", "\n") == text,
            $"cases-index.json differs from the generator output. The sweep's preflight compares the same index; regenerate it with {UpdateVariable}=1 and review the changed cases.");
    }

    [Fact]
    public void CaseIdsAreUniqueAndMatchEachManifest()
    {
        var cases = SweepCaseGenerator.Generate(Registration(), Templates());
        Assert.Equal(cases.Count, cases.Select(c => c.Id).Distinct().Count());
        foreach (var (id, manifest) in Manifests())
        {
            var manifestIds = manifest["rows"]!.AsArray().SelectMany(r => r!["caseIds"]!.AsArray().Select(c => c!.GetValue<string>()));
            Assert.True(manifestIds.SequenceEqual(cases.OrderBy(c => RowOrder(c.RowId)).Select(c => c.Id)), $"manifest {id} case ids differ");
        }
    }

    [Fact]
    public void OracleControlsProduceTheirRegisteredVerdicts()
    {
        var failures = new List<string>();
        foreach (var control in Templates()["oracleControls"]!.AsArray())
        {
            var template = control!["template"]!.DeepClone();
            template["id"] = control["id"]!.GetValue<string>();
            template["row"] = "ORACLE-CONTROL";
            template["calor"] = "";
            if (control["overflow"] is { } overflow)
                template["overflow"] = overflow.GetValue<string>();
            var testCase = SweepCaseGenerator.Expand(template, control["id"]!.GetValue<string>(), 0,
                new SweepCaseGenerator.SplitMix64(1419));
            var verdict = IndependentOracle.Evaluate(testCase.OracleSource);
            var expect = control["expect"]!.GetValue<string>();
            if (verdict.Kind != expect)
                failures.Add($"{control["id"]}: expected {expect}, got {verdict.Kind} ({verdict.Error})");
            if (control["witness"] is { } witness && verdict.Witness != witness.GetValue<string>())
                failures.Add($"{control["id"]}: expected witness {witness}, got {verdict.Witness}");
            if (control["violationKind"] is { } kind && verdict.ViolationKind != kind.GetValue<string>())
                failures.Add($"{control["id"]}: expected {kind}, got {verdict.ViolationKind}");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void EveryCaseOracleCompilesAgainstBclOnly()
    {
        var cases = SweepCaseGenerator.Generate(Registration(), Templates());
        Assert.DoesNotContain(IndependentOracle.BclReferences, r => (r.Display ?? "").Contains("Calor", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(cases, c => c.OracleSource.Contains("Calor.", StringComparison.Ordinal));

        // One compilation with every case in its own namespace keeps this fast; each case still
        // compiles independently at run time in #1311.
        var parse = new CSharpParseOptions(LanguageVersion.CSharp14);
        var trees = cases.Select((c, i) => CSharpSyntaxTree.ParseText(
            ToNamespaced(c.OracleSource, $"Case{i:D4}"), parse, path: c.Id)).ToList();
        foreach (var mode in new[] { true, false })
        {
            var subset = trees.Where((_, i) => cases[i].OracleSource.Contains("Checked = true;", StringComparison.Ordinal) == mode);
            var compilation = CSharpCompilation.Create("R1OracleCheck", subset, IndependentOracle.BclReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, checkOverflow: mode,
                    nullableContextOptions: NullableContextOptions.Enable));
            var errors = compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Take(20).ToList();
            Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Location.SourceTree?.FilePath}: {e}")));
        }
    }

    [Fact]
    public void EveryCaseIsValidCalorBeforeVerification()
    {
        // Front-end facts about the cases, checked against this working tree on every run, so a case
        // that stops parsing fails here and not first in the sweep. Every case lexes and parses
        // cleanly, so a template typo cannot pass as a refusal. With verification and refinements OFF
        // (only errors are read), every case outside the parse-only rows compiles to exactly the
        // frontEndRefusalCodes its row registers: none for a row that registers none.
        var refusalCodes = Registration()["denominator"]!["rows"]!.AsArray()
            .Where(r => r!["classification"]!.GetValue<string>() == "unsupported-refused")
            .ToDictionary(r => r!["id"]!.GetValue<string>(), r => r!["frontEndRefusalCodes"]!.AsArray().Select(c => c!.GetValue<string>()).ToHashSet());
        var failures = new List<string>();
        foreach (var c in SweepCaseGenerator.Generate(Registration(), Templates()))
        {
            foreach (var source in new[] { c.CalorSource, c.CalorPrimeSource }.OfType<string>())
            {
                var parseDiagnostics = new DiagnosticBag();
                new Parser(new Lexer(source, parseDiagnostics).TokenizeAllForParser(), parseDiagnostics).Parse();
                if (parseDiagnostics.HasErrors)
                {
                    failures.Add($"{c.Id} parse: {string.Join("; ", parseDiagnostics.Errors.Select(d => d.Message))}");
                    continue;
                }
                if (ParseOnlyRowPrefixes.Any(p => c.RowId.StartsWith(p, StringComparison.Ordinal)))
                    continue;
                var result = Program.Compile(source, "r1-case.calr", new CompilationOptions
                {
                    VerifyContracts = false,
                    VerifyRefinements = false,
                    EnableVerificationAnalyses = false,
                });
                var codes = result.Diagnostics.Errors.Select(d => d.Code).ToHashSet();
                var allowed = refusalCodes.GetValueOrDefault(c.RowId) ?? [];
                if (!codes.SetEquals(allowed))
                    failures.Add($"{c.Id} compile: [{string.Join(",", codes)}] expected [{string.Join(",", allowed)}] {string.Join("; ", result.Diagnostics.Errors.Select(d => d.Message))}");
            }
        }
        Assert.True(failures.Count == 0, $"{failures.Count} invalid cases:\n" + string.Join("\n", failures.Take(40)));
    }

    [Fact]
    public void FrozenWhitelistMatchesTheLiveWhitelistAtTheFreezeTranslator()
    {
        // The registered denominator is the ModeledForms rendering at the translator the freeze pins
        // (freeze.translator.blob). Before the freeze, and while ContractTranslator.cs equals that
        // blob, the live rendering must equal it exactly. After a later translator change only an
        // additive change passes: every registered line still exists, a list line keeps all of its
        // members (new members and new lines are additive), and a prose line is unchanged. Rewording
        // or removing a member is a re-registration.
        var path = Path.Combine(RepoRoot(), "src/Calor.Compiler/Verification/Z3/ContractTranslator.cs");
        var frozen = FrozenWhitelist();
        Assert.Equal(8, frozen.Count);
        var live = Calor.Compiler.Verification.Z3.ModeledForms.RenderWhitelist().TrimEnd('\n').Split('\n').ToList();
        var freeze = Registration()["freeze"];
        if (freeze is null || GitBlobId(path) == FreezeTranslatorBlob(freeze))
        {
            Assert.Equal(frozen, live);
            return;
        }
        var liveLines = live.Select(ParseWhitelistLine).ToDictionary(l => l.Name, StringComparer.Ordinal);
        var failures = new List<string>();
        foreach (var line in frozen.Select(ParseWhitelistLine))
        {
            if (!liveLines.TryGetValue(line.Name, out var current))
                failures.Add($"{line.Name}: removed from the live whitelist");
            else if (line.Members == null || current.Members == null || line.Suffix != current.Suffix)
            {
                if (line.Text != current.Text)
                    failures.Add($"{line.Name}: reworded\n  registered: {line.Text}\n  live:       {current.Text}");
            }
            else if (line.Members.Except(current.Members, StringComparer.Ordinal).ToList() is { Count: > 0 } removed)
                failures.Add($"{line.Name}: members removed: {string.Join(", ", removed)}");
        }
        Assert.True(failures.Count == 0, "The live whitelist is not an additive change of the registered one (a re-registration):\n" + string.Join("\n", failures));
    }

    [Fact]
    public void WhitelistCoverageMapCoversEveryRegisteredMemberWithACase()
    {
        // denominator.whitelistCoverage says every whitelist member maps to a row with cases. Each
        // coverage-map entry names a registered line and member and only existing rows, and its token
        // occurs in the Calor text of a generated case of one of those rows. A list line needs an entry
        // for every member; a prose line (a member list is not given) needs at least one entry.
        var denominator = Registration()["denominator"]!;
        var rowIds = denominator["rows"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var lines = FrozenWhitelist().Select(ParseWhitelistLine).ToDictionary(l => l.Name, StringComparer.Ordinal);
        var casesByRow = SweepCaseGenerator.Generate(Registration(), Templates()).ToLookup(c => c.RowId, StringComparer.Ordinal);
        var failures = new List<string>();
        var covered = new HashSet<(string Line, string Member)>();
        foreach (var entry in denominator["whitelistCoverageMap"]!.AsArray())
        {
            var lineName = entry!["line"]!.GetValue<string>();
            var member = entry["member"]!.GetValue<string>();
            var token = entry["token"]!.GetValue<string>();
            var rows = entry["rows"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();
            var label = $"{lineName}/{member}";
            if (!covered.Add((lineName, member)))
                failures.Add($"{label}: listed twice");
            if (!lines.TryGetValue(lineName, out var line))
                failures.Add($"{label}: no registered whitelist line '{lineName}'");
            else if (line.Members != null && !line.Members.Contains(member, StringComparer.Ordinal))
                failures.Add($"{label}: '{member}' is not a member of the registered line");
            if (token.Length == 0)
                failures.Add($"{label}: empty token");
            if (rows.Count == 0)
                failures.Add($"{label}: no rows");
            if (rows.FirstOrDefault(r => !rowIds.Contains(r)) is { } missing)
                failures.Add($"{label}: row {missing} is not registered");
            if (!rows.Any(r => casesByRow[r].Any(c => c.CalorSource.Contains(token, StringComparison.Ordinal)
                    || c.CalorPrimeSource?.Contains(token, StringComparison.Ordinal) == true)))
                failures.Add($"{label}: token '{token}' occurs in no case of rows {string.Join(", ", rows)}");
        }
        foreach (var line in lines.Values)
        {
            if (line.Members == null)
            {
                if (!covered.Any(c => c.Line == line.Name))
                    failures.Add($"{line.Name}: no coverage-map entry");
                continue;
            }
            foreach (var member in line.Members.Where(m => !covered.Contains((line.Name, m))))
                failures.Add($"{line.Name}/{member}: no coverage-map entry");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} coverage-map failures:\n" + string.Join("\n", failures));
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static string ToNamespaced(string source, string ns)
    {
        var classStart = source.IndexOf("public static class R1Oracle", StringComparison.Ordinal);
        return source[..classStart] + $"namespace {ns} {{\n" + source[classStart..] + "}\n";
    }

    private static List<string> FrozenWhitelist() =>
        Registration()["denominator"]!["frozenWhitelist"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();

    private static string FreezeTranslatorBlob(JsonNode freeze) =>
        freeze["translator"]?["blob"]?.GetValue<string>()
        ?? throw new InvalidOperationException("registration.json freeze has no translator.blob; the freeze must pin the ContractTranslator.cs blob its whitelist was rendered from");

    private sealed record WhitelistLine(string Text, string Name, IReadOnlyList<string>? Members, string Suffix);

    // "name: a, b, c (note)" is a list line with members [a, b, c] and suffix "(note)". A body that is
    // a single phrase or contains " — " is prose: it gives no member list.
    private static WhitelistLine ParseWhitelistLine(string text)
    {
        var colon = text.IndexOf(": ", StringComparison.Ordinal);
        Assert.True(colon > 0, $"whitelist line has no name: {text}");
        var body = text[(colon + 2)..];
        var paren = body.IndexOf(" (", StringComparison.Ordinal);
        var head = paren < 0 ? body : body[..paren];
        var suffix = paren < 0 ? "" : body[(paren + 1)..];
        var members = head.Contains(" — ", StringComparison.Ordinal) || !head.Contains(", ", StringComparison.Ordinal)
            ? null
            : head.Split(", ");
        return new WhitelistLine(text, text[..colon], members, suffix);
    }

    private static int RowOrder(string rowId) =>
        Registration()["denominator"]!["rows"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()).ToList().IndexOf(rowId);

    private static JsonNode Registration() => Load(PacketDir + "/registration.json");

    private static JsonNode Templates() => Load(PacketDir + "/templates.json");

    private static Dictionary<string, JsonNode> Manifests() => new(StringComparer.Ordinal)
    {
        ["B1"] = Load(PacketDir + "/manifest-B1.json"),
        ["N1"] = Load(PacketDir + "/manifest-N1.json"),
    };

    private static readonly Dictionary<string, string> Cache = new(StringComparer.Ordinal);

    private static JsonNode Load(string relative)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(relative, out var text))
                Cache[relative] = text = File.ReadAllText(Path.Combine(RepoRoot(), relative));
            return JsonNode.Parse(text)!;
        }
    }

    private static string GitBlobId(string path)
    {
        var content = File.ReadAllBytes(path);
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        return Convert.ToHexStringLower(SHA1.HashData([.. header, .. content]));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
