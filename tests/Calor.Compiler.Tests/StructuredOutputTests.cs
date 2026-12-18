using System.Text.Json;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// Round-trip tests for the unified structured diagnostic output
/// (Phase 1 item 3, agent-native strategy): compile files with known errors
/// through the real CLI with <c>--format json|sarif</c>, parse the output,
/// and assert the machine-readable schema (file/line/column/severity/code/
/// message + fix edits) produced by the shared DiagnosticFormatter surface.
/// </summary>
public class StructuredOutputTests : IDisposable
{
    private readonly string _tempDir;

    public StructuredOutputTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "calor-structured-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
        => CliTestHarness.RunCli(_tempDir, args);

    private string WriteBrokenFile()
    {
        // §B{x} with no type and no initializer is a deterministic
        // compile-time error (Calor0250, bind validation) at line 3.
        var file = Path.Combine(_tempDir, "broken.calr");
        File.WriteAllText(file, """
            §M{Broken}
              §F{Main:pub} () -> void
                §B{x}
            """);
        return file;
    }

    private string WriteGoodFile()
    {
        var file = Path.Combine(_tempDir, "good.calr");
        File.WriteAllText(file, """
            module Good Good block
              func Main () → void
                ! cw
                Console.WriteLine("hello")
            """);
        return file;
    }

    private string WriteGeneratedTypeError()
    {
        var file = Path.Combine(_tempDir, "generated-error.calr");
        File.WriteAllText(file, """
            module GeneratedError GeneratedError block
              func Main () → void
                !
                let int:x = "not an int"
            """);
        return file;
    }

    [Fact]
    public void Compile_FormatJson_SuccessFile_EmitsEmptyDiagnosticsAndKeepsStdoutClean()
    {
        var file = WriteGoodFile();

        var (exitCode, stdOut, stdErr) = RunCli("--input", file, "--format", "json");

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}");

        // Status messages must not pollute machine-readable stdout
        Assert.DoesNotContain("Compilation successful", stdOut);
        Assert.Contains("Compilation successful", stdErr);

        using var doc = JsonDocument.Parse(stdOut);
        Assert.Equal(0, doc.RootElement.GetProperty("summary").GetProperty("errors").GetInt32());
    }

    [Fact]
    public void Compile_FormatJson_Verbose_KeepsStdoutPureJson()
    {
        var file = WriteGoodFile();

        var (exitCode, stdOut, stdErr) = RunCli("--input", file, "--format", "json", "--verbose");

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}");

        // stdout must parse as a single JSON document even with --verbose:
        // all verbose phase messages are routed to stderr in structured mode.
        using var doc = JsonDocument.Parse(stdOut);
        Assert.Equal(0, doc.RootElement.GetProperty("summary").GetProperty("errors").GetInt32());

        Assert.Contains("Lexer produced", stdErr);
        Assert.Contains("Code generation completed", stdErr);
    }

    [Fact]
    public void Compile_FormatJson_MapsGeneratedCSharpErrorToCalorSource()
    {
        var file = WriteGeneratedTypeError();

        var (exitCode, stdOut, _) = RunCli(
            "--input", file, "--no-type-check", "--format", "json");

        Assert.Equal(1, exitCode);
        using var doc = JsonDocument.Parse(stdOut);
        var diagnostic = Assert.Single(
            doc.RootElement.GetProperty("diagnostics")
                .EnumerateArray()
                .Where(item =>
                    item.GetProperty("code").GetString() ==
                    DiagnosticCode.CodeGenCompilationError));
        Assert.EndsWith(
            "generated-error.calr",
            diagnostic.GetProperty("location").GetProperty("file").GetString());
        Assert.True(
            diagnostic.GetProperty("location").GetProperty("line").GetInt32() >= 1);
        Assert.Contains("CS0029", diagnostic.GetProperty("message").GetString());
    }

    [Fact]
    public void Compile_FormatJson_MissingInput_EmitsDocumentAndExitsNonzero()
    {
        var missing = Path.Combine(_tempDir, "nope.calr");

        var (exitCode, stdOut, _) = RunCli("--input", missing, "--format", "json");

        Assert.Equal(1, exitCode);

        // Structured mode must ALWAYS emit a document, even on early-exit
        // error paths that never reach the compilation pipeline.
        using var doc = JsonDocument.Parse(stdOut);
        var diagnostics = doc.RootElement.GetProperty("diagnostics");
        Assert.True(diagnostics.GetArrayLength() >= 1);
        Assert.Equal(DiagnosticCode.CliInputNotFound, diagnostics[0].GetProperty("code").GetString());
        Assert.Equal("error", diagnostics[0].GetProperty("severity").GetString());
        Assert.EndsWith("nope.calr", diagnostics[0].GetProperty("location").GetProperty("file").GetString());
        Assert.True(doc.RootElement.GetProperty("summary").GetProperty("errors").GetInt32() >= 1);
    }

    [Fact]
    public void Compile_FormatSarif_MissingInput_EmitsDocumentAndExitsNonzero()
    {
        var missing = Path.Combine(_tempDir, "nope.calr");

        var (exitCode, stdOut, _) = RunCli("--input", missing, "--format", "sarif");

        Assert.Equal(1, exitCode);

        using var doc = JsonDocument.Parse(stdOut);
        var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");
        Assert.True(results.GetArrayLength() >= 1);
        Assert.Equal(DiagnosticCode.CliInputNotFound, results[0].GetProperty("ruleId").GetString());
    }

    // ------------------------------------------------------------------
    // calor --input <file> --format sarif
    // ------------------------------------------------------------------

    [Fact]
    public void Compile_FormatSarif_ErrorFile_EmitsSarif210()
    {
        var file = WriteBrokenFile();

        var (exitCode, stdOut, _) = RunCli("--input", file, "--format", "sarif");

        Assert.Equal(1, exitCode);

        using var doc = JsonDocument.Parse(stdOut);
        var root = doc.RootElement;

        Assert.Equal("2.1.0", root.GetProperty("version").GetString());
        Assert.Contains("sarif-schema-2.1.0", root.GetProperty("$schema").GetString());

        var run = root.GetProperty("runs")[0];
        var driver = run.GetProperty("tool").GetProperty("driver");
        Assert.Equal("calor", driver.GetProperty("name").GetString());

        var results = run.GetProperty("results");
        Assert.True(results.GetArrayLength() >= 1);

        var result = results[0];
        Assert.StartsWith("Calor", result.GetProperty("ruleId").GetString());
        Assert.Equal("error", result.GetProperty("level").GetString());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("message").GetProperty("text").GetString()));

        var region = result.GetProperty("locations")[0]
            .GetProperty("physicalLocation")
            .GetProperty("region");
        Assert.True(region.GetProperty("startLine").GetInt32() >= 1);

        // Rules metadata present for every emitted code
        var rules = driver.GetProperty("rules");
        Assert.True(rules.GetArrayLength() >= 1);
        Assert.StartsWith("Calor", rules[0].GetProperty("id").GetString());
    }

    [Fact]
    public void Compile_FormatSarif_ReportsGeneratedCSharpError()
    {
        var file = WriteGeneratedTypeError();

        var (exitCode, stdOut, _) = RunCli(
            "--input", file, "--no-type-check", "--format", "sarif");

        Assert.Equal(1, exitCode);
        using var doc = JsonDocument.Parse(stdOut);
        var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");
        Assert.Contains(
            results.EnumerateArray(),
            result =>
                result.GetProperty("ruleId").GetString() ==
                DiagnosticCode.CodeGenCompilationError);
    }

    // ------------------------------------------------------------------
    // Default text behavior unchanged
    // ------------------------------------------------------------------

    [Fact]
    public void Compile_DefaultTextFormat_PrintsDiagnosticsToStderrNotJson()
    {
        var file = WriteBrokenFile();

        var (exitCode, stdOut, stdErr) = RunCli("--input", file);

        Assert.Equal(1, exitCode);
        Assert.Contains("Calor", stdErr); // human-readable diagnostics on stderr
        Assert.DoesNotContain("\"diagnostics\"", stdOut); // no JSON payload in text mode
    }

    [Fact]
    public void Compile_UnknownFormat_IsRejected()
    {
        var file = WriteBrokenFile();

        var (exitCode, _, stdErr) = RunCli("--input", file, "--format", "xml");

        Assert.NotEqual(0, exitCode);
        Assert.Contains("xml", stdErr);
    }

    // ------------------------------------------------------------------
    // calor lint --format json
    // ------------------------------------------------------------------

    [Fact]
    public void Lint_TrivialPostconditions_AreIndependentInfoNotFixes()
    {
        var file = Path.Combine(_tempDir, "contracts.calr");
        const string source = """
            module Contracts
              func Identity public (int:x | (# >= 0)) → int
                !
                => result == result
                => result == x
                => x >= 0
                => x >= 0 || x < 0
                => result >= 0
                return x
            """;
        File.WriteAllText(file, source);

        var (exit, json, _) = RunCli("lint", file, "--check", "--format", "json");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(json);
        var findings = doc.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.Equal(new[] { 4, 7 }, findings.Select(d => d.GetProperty("location").GetProperty("line").GetInt32()));
        Assert.All(findings, d =>
        {
            Assert.Equal(DiagnosticCode.LintTrivialPostcondition, d.GetProperty("code").GetString());
            Assert.Equal("info", d.GetProperty("severity").GetString());
            Assert.False(d.TryGetProperty("verification", out _));
            Assert.False(d.TryGetProperty("fix", out _));
        });

        var (fixExit, text, _) = RunCli("lint", file, "--fix");
        Assert.Equal(0, fixExit);
        Assert.Contains("info Calor1307", text);
        Assert.DoesNotContain("Fixed:", text);
        Assert.Equal(source, File.ReadAllText(file));
    }

    [Fact]
    public void Lint_TrivialPostconditions_RespectDeclaredTypesAndRejectConditionalProofs()
    {
        var file = Path.Combine(_tempDir, "types.calr");
        File.WriteAllText(file, """
            module Types
              class Numbers
                func Unsigned public (uint:x) → uint
                  !
                  => result >= 0
                  => x >= 0
                  return x
              func Signed public (int:x) → int
                !
                => result >= 0
                => x >= 0
                => x / x == 1
                return 0
              func Floating public (double:x) → double
                !
                => result == result
                return x
              func Text public (string:x) → string
                !
                => result == result
                return x
              func Boolean public (bool:x) → bool
                !
                => result || !result
                return x
            """);

        var (exit, json, _) = RunCli("lint", file, "--format", "json");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(json);
        var findings = doc.RootElement.GetProperty("diagnostics").EnumerateArray();
        Assert.Equal(new[] { 5, 6, 24 }, findings.Select(d => d.GetProperty("location").GetProperty("line").GetInt32()).Order());
    }

    [Fact]
    public void Lint_FormatJson_ReportsStyleIssuesAsWarnings()
    {
        var file = Path.Combine(_tempDir, "style.calr");
        // Trailing whitespace on the module line is a lint style issue.
        File.WriteAllText(file,
            "module Style Style block   \n" +
            "  func Main () → void\n" +
            "    ! cw\n" +
            "    Console.WriteLine(\"hi\")\n");

        var (exitCode, stdOut, _) = RunCli("lint", file, "--format", "json");

        // Lint issues found (no --fix) → exit 1, propagated through
        // InvocationContext.ExitCode so InvokeAsync returns it.
        Assert.Equal(1, exitCode);

        using var doc = JsonDocument.Parse(stdOut);
        var diagnostics = doc.RootElement.GetProperty("diagnostics");
        Assert.True(diagnostics.GetArrayLength() >= 1);

        var issue = diagnostics[0];
        Assert.Equal(DiagnosticCode.LintTrailingWhitespace, issue.GetProperty("code").GetString());
        Assert.Equal("warning", issue.GetProperty("severity").GetString());
        Assert.Equal(1, issue.GetProperty("location").GetProperty("line").GetInt32());
        Assert.Contains("whitespace", issue.GetProperty("message").GetString());
    }

    [Fact]
    public void Lint_FormatJson_ParseError_SurfacesErrorDiagnostics()
    {
        var file = Path.Combine(_tempDir, "badparse.calr");
        File.WriteAllText(file, "§M{Bad}\n  §F{f001:Main:pub () -> void\n");

        var (exitCode, stdOut, _) = RunCli("lint", file, "--format", "json");

        Assert.Equal(2, exitCode); // parse failure counts as an error file

        using var doc = JsonDocument.Parse(stdOut);
        Assert.True(doc.RootElement.GetProperty("summary").GetProperty("errors").GetInt32() >= 1);
    }

    [Fact]
    public void Lint_FormatJson_MissingFile_InjectsDiagnosticAndExitsNonzero()
    {
        var missing = Path.Combine(_tempDir, "missing.calr");

        var (exitCode, stdOut, _) = RunCli("lint", missing, "--format", "json");

        Assert.Equal(2, exitCode);

        using var doc = JsonDocument.Parse(stdOut);
        var diagnostics = doc.RootElement.GetProperty("diagnostics");
        Assert.True(diagnostics.GetArrayLength() >= 1);
        Assert.Equal(DiagnosticCode.LintFileNotFound, diagnostics[0].GetProperty("code").GetString());
        Assert.Equal("error", diagnostics[0].GetProperty("severity").GetString());
        Assert.True(doc.RootElement.GetProperty("summary").GetProperty("errors").GetInt32() >= 1);
    }

    [Fact]
    public void Lint_FormatJson_NonCalorFile_InjectsDiagnosticAndExitsNonzero()
    {
        var csFile = Path.Combine(_tempDir, "notcalor.cs");
        File.WriteAllText(csFile, "public class C { }");

        var (exitCode, stdOut, _) = RunCli("lint", csFile, "--format", "json");

        Assert.Equal(2, exitCode);

        using var doc = JsonDocument.Parse(stdOut);
        var diagnostics = doc.RootElement.GetProperty("diagnostics");
        Assert.True(diagnostics.GetArrayLength() >= 1);
        Assert.Equal(DiagnosticCode.LintUnsupportedFileType, diagnostics[0].GetProperty("code").GetString());
    }

    [Fact]
    public void Lint_Check_TextMode_WithIssues_ExitsNonzero()
    {
        var file = Path.Combine(_tempDir, "check.calr");
        File.WriteAllText(file,
            "module Check Check block   \n" +
            "  func Main () → void\n" +
            "    ! cw\n" +
            "    Console.WriteLine(\"hi\")\n");

        var (exitCode, _, _) = RunCli("lint", file, "--check");

        Assert.Equal(1, exitCode);
    }

    // ------------------------------------------------------------------
    // Info-level diagnostics are reported consistently: both text mode and
    // the structured formats include Info severity.
    // ------------------------------------------------------------------

    [Fact]
    public void Compile_InfoDiagnostics_AppearInBothTextAndJson()
    {
        var file = WriteGoodFile();

        // The pilot experimental flag deterministically emits one Info
        // diagnostic (Calor1200) per compilation.
        var (textExit, _, textErr) = RunCli(
            "--input", file, "--experimental", "pilot-hello-world");
        Assert.Equal(0, textExit);
        Assert.Contains("Calor1200", textErr);

        var (jsonExit, stdOut, _) = RunCli(
            "--input", file, "--experimental", "pilot-hello-world", "--format", "json");
        Assert.Equal(0, jsonExit);

        using var doc = JsonDocument.Parse(stdOut);
        var diagnostics = doc.RootElement.GetProperty("diagnostics");
        Assert.Contains(diagnostics.EnumerateArray(), d =>
            d.GetProperty("code").GetString() == "Calor1200" &&
            d.GetProperty("severity").GetString() == "info");
        Assert.True(doc.RootElement.GetProperty("summary").GetProperty("info").GetInt32() >= 1);
    }

    // ------------------------------------------------------------------
    // calor assess --format sarif (shared SARIF implementation)
    // ------------------------------------------------------------------

    [Fact]
    public void Assess_FormatSarif_UsesSharedSarifFormatter()
    {
        var csFile = Path.Combine(_tempDir, "Sample.cs");
        File.WriteAllText(csFile, """
            public class Sample
            {
                public int Divide(int a, int b)
                {
                    if (b == 0) throw new System.ArgumentException("b");
                    return a / b;
                }

                public string? Find(string? name)
                {
                    if (name == null) return null;
                    return name.Trim();
                }
            }
            """);

        var (exitCode, stdOut, stdErr) = RunCli("assess", _tempDir, "--format", "sarif");

        Assert.True(exitCode == 0 || exitCode == 1, $"unexpected exit {exitCode}. stderr: {stdErr}");

        using var doc = JsonDocument.Parse(stdOut);
        var root = doc.RootElement;
        Assert.Equal("2.1.0", root.GetProperty("version").GetString());

        var driver = root.GetProperty("runs")[0].GetProperty("tool").GetProperty("driver");
        Assert.Equal("calor-assess", driver.GetProperty("name").GetString());

        // Results (if any patterns detected) carry per-dimension rule IDs and
        // rules carry migration-doc help URIs supplied via the provider hooks.
        var rules = driver.GetProperty("rules");
        if (rules.GetArrayLength() > 0)
        {
            Assert.StartsWith("Calor-", rules[0].GetProperty("id").GetString());
            Assert.Contains("/docs/migration/", rules[0].GetProperty("helpUri").GetString());
        }
    }

    // ------------------------------------------------------------------
    // calor verify --format json emits the one envelope (schema v1.1):
    // top-level diagnostics[]/summary plus the verify payload under data.
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(4, 1, 3, "loop-entry", "Calor0722")]
    [InlineData(0, 2, 3, "loop-preservation", "Calor0723")]
    [InlineData(3, 1, 2, "postcondition", "Calor0724")]
    public async Task WrittenLoopRefutationsAgreeAcrossCliAndMcp(int initial, int step, int expected,
        string phase, string code)
    {
        var source = $$"""
            module Counter
              func Count public () → int
                !
                => result == {{expected}}
                var int:n = {{initial}}
                while n < 3
                  invariant n >= 0 && n <= 3
                  set n n + {{step}}
                return n
            """;
        var file = Path.Combine(_tempDir, "counter.calr");
        File.WriteAllText(file, source);
        var (_, stdout, _) = RunCli("verify", file, "--format", "json");
        using var cli = JsonDocument.Parse(stdout);
        Assert.Contains(cli.RootElement.GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("code").GetString() == code);
        var response = await new Calor.Compiler.Mcp.Tools.VerifyTool().ExecuteAsync(JsonSerializer.SerializeToElement(new { source }));
        using var mcp = JsonDocument.Parse(response.Content[0].Text!);
        foreach (var fileResult in new[] { cli.RootElement.GetProperty("data").GetProperty("files")[0], mcp.RootElement })
        {
            var contracts = fileResult.GetProperty("functions")[0].GetProperty("contracts");
            Assert.Equal(3, contracts.GetArrayLength());
            var failure = Assert.Single(contracts.EnumerateArray(), c => c.GetProperty("status").GetString() == "refuted");
            Assert.Equal(phase, failure.GetProperty("type").GetString());
            if (fileResult.Equals(mcp.RootElement))
                Assert.Equal(code, failure.GetProperty("diagnosticCode").GetString());
            if (phase == "loop-preservation")
            {
                var states = failure.GetProperty("counterexample").GetProperty("bindings").EnumerateArray()
                    .ToDictionary(b => b.GetProperty("name").GetString()!, b => b.GetProperty("value").GetString());
                Assert.Equal("2", states["pre.n"]);
                Assert.Equal("4", states["post.n"]);
            }
        }
    }

    [Fact]
    public void Verify_FormatJson_EmitsEnvelopeWithVerifyPayloadUnderData()
    {
        var file = WriteGoodFile();

        var (exitCode, stdOut, stdErr) = RunCli("verify", file, "--format", "json");

        Assert.True(exitCode == 0, $"expected exit 0, got {exitCode}. stderr: {stdErr}");

        using var doc = JsonDocument.Parse(stdOut);
        var root = doc.RootElement;

        // Envelope wrapper
        Assert.Equal(JsonDiagnosticFormatter.SchemaVersion, root.GetProperty("version").GetString());
        Assert.Equal("verify", root.GetProperty("command").GetString());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("diagnostics").ValueKind);
        var summary = root.GetProperty("summary");
        Assert.Equal(
            root.GetProperty("diagnostics").GetArrayLength(),
            summary.GetProperty("total").GetInt32());

        // Verify-specific payload lives under data
        var data = root.GetProperty("data");
        Assert.True(data.TryGetProperty("verifiedAt", out _));
        var files = data.GetProperty("files");
        Assert.Equal(1, files.GetArrayLength());

        var fileEntry = files[0];
        Assert.EndsWith("good.calr", fileEntry.GetProperty("fileName").GetString());
        var fileSummary = fileEntry.GetProperty("summary");
        // Legacy counts and five-status counts coexist for one release.
        Assert.True(fileSummary.TryGetProperty("proven", out _));
        Assert.True(fileSummary.TryGetProperty("disproven", out _));
        Assert.True(fileSummary.TryGetProperty("refuted", out _));
        Assert.True(fileSummary.TryGetProperty("unknown", out _));
        Assert.True(fileSummary.TryGetProperty("timeout", out _));

        // Aggregated five-status summary
        var dataSummary = data.GetProperty("summary");
        Assert.True(dataSummary.TryGetProperty("proven", out _));
        Assert.True(dataSummary.TryGetProperty("refuted", out _));
        Assert.True(dataSummary.TryGetProperty("unsupported", out _));

        // The legacy flat errors/warnings arrays are gone (v1.1 envelope).
        Assert.False(fileEntry.TryGetProperty("errors", out _));
        Assert.False(fileEntry.TryGetProperty("warnings", out _));
        Assert.False(fileEntry.TryGetProperty("diagnostics", out _));
    }

    [Fact]
    public void Verify_FormatJson_RefutedContract_CarriesFiveStatusAndLegacyStatus()
    {
        // Postcondition (== result 0) is refutable for Add(1, 1) — Z3 finds a
        // counterexample when available; without Z3 the status degrades to
        // unknown/unsupported but never to a name outside the closed vocabulary.
        var file = Path.Combine(_tempDir, "contract.calr");
        File.WriteAllText(file, """
            module Contract Contract block
              func Add (int:a, int:b) → int
                !
                => (result == 0)
                return (a + b)
            """);

        var (_, stdOut, _) = RunCli("verify", file, "--format", "json");

        using var doc = JsonDocument.Parse(stdOut);
        var root = doc.RootElement;
        var functions = root.GetProperty("data").GetProperty("files")[0].GetProperty("functions");
        Assert.Equal(1, functions.GetArrayLength());
        var identity = Assert.Single(
            Ids.DeclarationIdentityStore.Find(file)!.Sync().Declarations,
            declaration => declaration.Kind == Ids.IdKind.Function);
        Assert.Equal(identity.Id, functions[0].GetProperty("functionId").GetString());

        var contracts = functions[0].GetProperty("contracts");
        Assert.Equal(1, contracts.GetArrayLength());

        var contract = contracts[0];
        Assert.Equal("postcondition", contract.GetProperty("type").GetString());
        Assert.Equal(0, contract.GetProperty("index").GetInt32());

        var status = contract.GetProperty("status").GetString();
        Assert.Contains(status, new[] { "proven", "refuted", "assumed", "unknown", "timeout", "unsupported", "unavailable" });
        Assert.False(string.IsNullOrEmpty(contract.GetProperty("legacyStatus").GetString()));

        if (status == "refuted" && contract.TryGetProperty("counterexample", out var cex))
        {
            Assert.False(string.IsNullOrEmpty(cex.GetProperty("rendered").GetString()));
            Assert.Equal(JsonValueKind.Array, cex.GetProperty("bindings").ValueKind);
        }
    }

    [Theory]
    [InlineData(".calr")]
    [InlineData(".CALR")]
    public void Verify_FormatJson_PreservesPersistedIdentityAcrossEarlierDeclarationInsertion(string extension)
    {
        var file = Path.Combine(_tempDir, "identity" + extension);
        const string source = """
            module Identity Identity block
              func Answer (int:value) → int
                !
                => (result == value)
                return value
            """;
        File.WriteAllText(file, source);
        var first = RunCli("verify", file, "--format", "json");
        Assert.Equal(0, first.ExitCode);
        var store = Ids.DeclarationIdentityStore.Find(file)!;
        var id = Assert.Single(store.Sync().Declarations, declaration => declaration.Name == "Answer").Id;

        File.WriteAllText(file, source.Replace("  func Answer", """
              func Earlier private () → void
                return
              func Answer
            """, StringComparison.Ordinal));
        var second = RunCli("verify", file, "--format", "json");
        Assert.Equal(0, second.ExitCode);
        using var document = JsonDocument.Parse(second.StdOut);
        var functions = document.RootElement.GetProperty("data").GetProperty("files")[0].GetProperty("functions");
        var answer = Assert.Single(functions.EnumerateArray(),
            function => function.GetProperty("functionName").GetString() == "Answer");
        Assert.Equal(id, answer.GetProperty("functionId").GetString());
    }

    [Fact]
    public void Verify_FormatJson_CorruptIdentityIsAnErrorWithoutTransientFunctionIds()
    {
        var file = Path.Combine(_tempDir, "identity.calr");
        File.WriteAllText(file, """
            module Identity Identity block
              func Answer (int:value) → int
                !
                => (result == value)
                return value
            """);
        Assert.Equal(0, RunCli("verify", file, "--format", "json").ExitCode);
        var sidecar = Ids.DeclarationIdentityStore.Find(file)!.SidecarPath;
        File.WriteAllText(sidecar, "{ broken");

        var result = RunCli("verify", file, "--format", "json");

        Assert.Equal(1, result.ExitCode);
        using var document = JsonDocument.Parse(result.StdOut);
        var root = document.RootElement;
        var diagnostic = Assert.Single(root.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(Calor.Compiler.Diagnostics.DiagnosticCode.DeclarationIdentityUnavailable, diagnostic.GetProperty("code").GetString());
        Assert.False(diagnostic.TryGetProperty("declarationId", out _));
        Assert.Empty(root.GetProperty("data").GetProperty("files")[0].GetProperty("functions").EnumerateArray());
        Assert.Equal("{ broken", File.ReadAllText(sidecar));
    }

    [Fact]
    public void Verify_FormatJson_MultiDirectoryInputsShareTheActualInputRoot()
    {
        var files = new[] { "a", "b" }.Select(name =>
        {
            var directory = Path.Combine(_tempDir, name);
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, "input.calr");
            File.WriteAllText(file, $$"""
                module {{name}} {{name}} block
                  func Answer (int:value) → int
                    !
                    => (result == value)
                    return value
                """);
            return file;
        }).ToArray();

        var result = RunCli("verify", files[0], files[1], "--format", "json");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Ids.DeclarationIdentityStore.Find(files[0])!.SidecarPath,
            Ids.DeclarationIdentityStore.Find(files[1])!.SidecarPath);
        Assert.True(File.Exists(Path.Combine(_tempDir, ".calor", "ids.json")));
        Assert.All(files, file =>
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(file)!, ".calor", "ids.json"))));
        using var document = JsonDocument.Parse(result.StdOut);
        var outputs = document.RootElement.GetProperty("data").GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(2, outputs.Length);
        var expected = Ids.DeclarationIdentityStore.Find(files[0])!.Sync().Declarations
            .Where(declaration => declaration.Kind == Ids.IdKind.Function)
            .Select(declaration => declaration.Id).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, outputs.Select(output =>
            Assert.Single(output.GetProperty("functions").EnumerateArray()).GetProperty("functionId").GetString()!)
            .Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Verify_FormatJson_MissingFile_SurfacesEnvelopeDiagnostic()
    {
        var missing = Path.Combine(_tempDir, "gone.calr");

        // Missing file exits 1 (review of #754: verify now returns its exit
        // code through ctx.ExitCode instead of parking it on
        // Environment.ExitCode, which Main's InvokeAsync return stomped).
        var (exitCode, stdOut, _) = RunCli("verify", missing, "--format", "json");
        Assert.Equal(1, exitCode);

        using var doc = JsonDocument.Parse(stdOut);
        var diagnostics = doc.RootElement.GetProperty("diagnostics");
        Assert.True(diagnostics.GetArrayLength() >= 1);
        Assert.Equal(DiagnosticCode.CliInputNotFound, diagnostics[0].GetProperty("code").GetString());
        Assert.Equal("error", diagnostics[0].GetProperty("severity").GetString());
    }

    // ------------------------------------------------------------------
    // Fix edits round-trip (machine-applicable edits in JSON and SARIF)
    // ------------------------------------------------------------------

    [Fact]
    public void JsonFormatter_FixEdits_RoundTripThroughParsedJson()
    {
        var bag = new DiagnosticBag();
        bag.SetFilePath("test.calr");

        var fix = new SuggestedFix(
            "Change 'wrong' to 'right'",
            TextEdit.Replace("test.calr", 4, 7, 4, 12, "right"));
        bag.ReportErrorWithFix(new TextSpan(0, 5, 4, 7), "Calor0101", "id mismatch", fix);

        var json = new JsonDiagnosticFormatter().Format(bag);

        using var doc = JsonDocument.Parse(json);
        var entry = doc.RootElement.GetProperty("diagnostics")[0];

        Assert.Equal("Calor0101", entry.GetProperty("code").GetString());
        Assert.Equal("Change 'wrong' to 'right'", entry.GetProperty("suggestion").GetString());

        var fixElement = entry.GetProperty("fix");
        Assert.Equal("Change 'wrong' to 'right'", fixElement.GetProperty("description").GetString());

        var edit = fixElement.GetProperty("edits")[0];
        Assert.Equal("test.calr", edit.GetProperty("filePath").GetString());
        Assert.Equal(4, edit.GetProperty("startLine").GetInt32());
        Assert.Equal(7, edit.GetProperty("startColumn").GetInt32());
        Assert.Equal(4, edit.GetProperty("endLine").GetInt32());
        Assert.Equal(12, edit.GetProperty("endColumn").GetInt32());
        Assert.Equal("right", edit.GetProperty("newText").GetString());
    }

    [Fact]
    public void SarifFormatter_FixEdits_RoundTripThroughParsedSarif()
    {
        var bag = new DiagnosticBag();
        bag.SetFilePath("test.calr");

        var fix = new SuggestedFix(
            "Change 'wrong' to 'right'",
            TextEdit.Replace("test.calr", 4, 7, 4, 12, "right"));
        bag.ReportErrorWithFix(new TextSpan(0, 5, 4, 7), "Calor0101", "id mismatch", fix);

        var sarif = new SarifDiagnosticFormatter().Format(bag);

        using var doc = JsonDocument.Parse(sarif);
        var result = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];

        var sarifFix = result.GetProperty("fixes")[0];
        Assert.Equal("Change 'wrong' to 'right'",
            sarifFix.GetProperty("description").GetProperty("text").GetString());

        var change = sarifFix.GetProperty("artifactChanges")[0];
        Assert.Equal("test.calr",
            change.GetProperty("artifactLocation").GetProperty("uri").GetString());

        var replacement = change.GetProperty("replacements")[0];
        var deleted = replacement.GetProperty("deletedRegion");
        Assert.Equal(4, deleted.GetProperty("startLine").GetInt32());
        Assert.Equal(7, deleted.GetProperty("startColumn").GetInt32());
        Assert.Equal(4, deleted.GetProperty("endLine").GetInt32());
        Assert.Equal(12, deleted.GetProperty("endColumn").GetInt32());
        Assert.Equal("right",
            replacement.GetProperty("insertedContent").GetProperty("text").GetString());
    }
}
