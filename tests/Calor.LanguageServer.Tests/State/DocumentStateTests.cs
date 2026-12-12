using Calor.LanguageServer.State;
using Calor.LanguageServer.Handlers;
using Calor.LanguageServer.Tests.Helpers;
using OmniSharp.Extensions.LanguageServer.Protocol;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Calor.LanguageServer.Tests.State;

public class DocumentStateTests
{
    [Theory]
    [InlineData("module Gate\n  func Run () \u2192 void\n    ", "statement", "return;", "Calor1012")]
    [InlineData("module Gate\n  class Host\n    ", "member", "public int Value => 7;", "Calor1012")]
    [InlineData("module _global\n  ", "unit", "public class Kept { }", "Calor1012")]
    [InlineData("module _global\n  ", "unit:feature:Other:%20", "public class Kept { }", "Calor1012")]
    [InlineData("module _global\n  ", "unit:feature:Other:%ZZ", "public class Kept { }", "Calor0013")]
    [InlineData("module _global\n  ", "unit:feature:Other:%FF", "public class Kept { }", "Calor0013")]
    [InlineData("module Gate\n  func Run () \u2192 void\n    !\n    ", "member:unresolved-feature:Other:reason", "return;", "Calor1012")]
    [InlineData("module Gate\n  class Host\n    ", "member:unresolved-feature:Other:reason", "public int Value => 7;", "Calor1012")]
    [InlineData("module _global\n  ", "unit:unresolved-feature:Other:reason", "public class Kept { }", "Calor1012")]
    public void InteropReasonGate_EditorMatchesSharedCompilation(
        string prefix, string marker, string payload, string code)
    {
        var source = $"{prefix}raw {marker} {System.Text.Encoding.UTF8.GetByteCount(payload)}\n{payload}\n";
        var state = LspTestHarness.CreateDocument(source);
        var editor = Assert.Single(state.Diagnostics.Where(d => d.Code == code));
        var result = Compiler.Program.Compile(source, "editor-reason.calr",
            new Compiler.CompilationOptions
            {
                EnforceEffects = false, EnableTypeChecking = false, UnsafeTranspileOnly = true
            });
        var compiler = Assert.Single(result.Diagnostics.Where(d => d.Code == code));
        Assert.Equal(compiler.Span, editor.Span);
        Assert.Equal(compiler.Message, editor.Message);
        Assert.Equal(compiler.Severity, editor.Severity);
        Assert.Empty(result.GeneratedCode);
    }

    [Fact]
    public void InteropReasonGate_EditorAndCompilerExemptValidatedDirectives()
    {
        const string payload = "#nullable enable";
        var source = "module Directives\n  raw directive:nullable-directive "
            + System.Text.Encoding.UTF8.GetByteCount(payload) + "\n" + payload
            + "\n  func Value () \u2192 int\n    !\n    return 7\n";
        var state = LspTestHarness.CreateDocument(source);
        Assert.False(state.Diagnostics.HasErrors, string.Join("\n", state.Diagnostics));
        var result = Compiler.Program.Compile(source);
        Assert.False(result.HasErrors, string.Join("\n", result.Diagnostics));
        Assert.DoesNotContain(result.Diagnostics,
            diagnostic => diagnostic.Code == Compiler.Diagnostics.DiagnosticCode.InvalidCSharpInteropReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void N3_NamedCall_EditorRetainsActualArgumentSpanAndActiveRoute(bool expression)
    {
        var source = $$"""
            module EditorMapping EditorMapping
              func Caller public (string?:maybe) → string
                !
                {{(expression ? "return " : "")}}System.IO.Path.Combine(path2: "safe", path1: maybe)
                {{(expression ? "" : "return \"done\"")}}
            """;
        var state = LspTestHarness.CreateDocument(source);
        var diagnostic = Assert.Single(state.Diagnostics.Where(d =>
            d.Code == Compiler.Diagnostics.DiagnosticCode.NullableArgumentToNonNullableParameter));
        Assert.Contains("'path1'", diagnostic.Message);
        Assert.Equal(source.LastIndexOf("maybe", StringComparison.Ordinal), diagnostic.Span.Start);
        var lsp = Calor.LanguageServer.Utilities.DiagnosticConverter.ToLspDiagnostic(diagnostic, source);
        Assert.Equal("calor", lsp.Source);
        Assert.Equal(OmniSharp.Extensions.LanguageServer.Protocol.Models.DiagnosticSeverity.Error, lsp.Severity);
        Assert.Equal(diagnostic.Span.Line - 1, lsp.Range.Start.Line);
        Assert.Equal(diagnostic.Span.Column - 1, lsp.Range.Start.Character);
        Assert.Equal(5, lsp.Range.End.Character - lsp.Range.Start.Character);
        var result = Compiler.Program.Compile(source, "n3-editor.calr",
            new Compiler.CompilationOptions { EnforceEffects = false, StatusWriter = TextWriter.Null });
        Assert.True(result.HasErrors);
        var compiler = Assert.Single(result.Diagnostics.Where(d =>
            d.Code == Compiler.Diagnostics.DiagnosticCode.NullableArgumentToNonNullableParameter));
        Assert.Equal(diagnostic.Span, compiler.Span);
        Assert.Equal(diagnostic.Severity, compiler.Severity);
        Assert.True(string.IsNullOrEmpty(result.GeneratedCode));
    }

    [Fact]
    public void Constructor_SetsProperties()
    {
        var uri = new Uri("file:///test.calr");
        var source = "test source";

        var state = new DocumentState(uri, source, 1);

        Assert.Equal(uri, state.Uri);
        Assert.Equal(source, state.Source);
        Assert.Equal(1, state.Version);
    }

    [Fact]
    public void Reanalyze_ValidSource_ParsesAst()
    {
        var source = """
            module TestModule TestModule
              func Test public () → int
                !
                return 0
            """;

        var state = LspTestHarness.CreateDocument(source);

        Assert.NotNull(state.Ast);
        Assert.NotEmpty(state.Tokens);
        Assert.False(state.Diagnostics.HasErrors);
    }

    [Fact]
    public void Reanalyze_InvalidSource_HasErrors()
    {
        var source = "§M{Test} §UNKNOWN_TOKEN_XYZ"; // Invalid section marker

        var state = LspTestHarness.CreateDocument(source);

        Assert.True(state.Diagnostics.HasErrors);
    }

    /// <summary>
    /// The semver compatibility check runs at parse time, so the language server
    /// surfaces the fail-closed refusal of a retired-major file as Calor0701 with the
    /// migration pointer (#1084 item 1 / #1087) — not only `calor build`.
    /// </summary>
    [Fact]
    public void Reanalyze_LegacySemver_ReportsCalor0701()
    {
        var source = """
            module Legacy Legacy
              semver "1.0.0"
              func Test public () → int
                !
                return 0
            """;

        var state = LspTestHarness.CreateDocument(source);

        Assert.True(state.Diagnostics.HasErrors);
        var refusal = Assert.Single(
            state.Diagnostics,
            d => d.Code == Compiler.Diagnostics.DiagnosticCode.SemanticsVersionIncompatible);
        Assert.Equal(Compiler.Diagnostics.DiagnosticSeverity.Error, refusal.Severity);
        Assert.Contains("docs/semantics/versioning.md#8-migration-guidance", refusal.Message);
        Assert.Equal(2, refusal.Span.Line);
    }

    /// <summary>
    /// The edition marker is validated by the parser, so the language server reports
    /// the same code as the compiler for an unknown edition.
    /// </summary>
    [Fact]
    public void Reanalyze_UnknownEdition_ReportsSameCodeAsCompiler()
    {
        var source = """
            module Editioned Editioned
              edition 1999
              func Test public () → int
                !
                return 0
            """;

        var state = LspTestHarness.CreateDocument(source);
        var compiled = Compiler.Program.Compile(source, "editioned.calr");

        var lsp = Assert.Single(state.Diagnostics.Errors);
        var compiler = Assert.Single(compiled.Diagnostics.Errors);
        Assert.Equal(Compiler.Diagnostics.DiagnosticCode.EditionUnknown, lsp.Code);
        Assert.Equal(compiler.Code, lsp.Code);
        Assert.Equal(2, lsp.Span.Line);
    }

    /// <summary>Same document at the compiler's own major is clean in the language server.</summary>
    [Fact]
    public void Reanalyze_CurrentSemver_NoVersionDiagnostics()
    {
        var source = $$"""
            module Modern Modern
              semver "{{Compiler.SemanticsVersion.VersionString}}"
              func Test public () → int
                !
                return 0
            """;

        var state = LspTestHarness.CreateDocument(source);

        Assert.False(state.Diagnostics.HasErrors);
        Assert.DoesNotContain(state.Diagnostics, d => d.Code.StartsWith("Calor070", StringComparison.Ordinal));
        Assert.Equal(Compiler.SemanticsVersion.VersionString, state.Ast?.DeclaredSemanticsVersion);
    }

    [Theory]
    [InlineData("§NEW{}")]
    [InlineData("§NEW{   }")]
    [InlineData("§NEW{<i32>}")]
    public void Reanalyze_MalformedNewType_PublishesDiagnosticWithoutThrowing(
        string expression)
    {
        var source = $$"""
            module TestModule TestModule
              func Make public () → object
                !
                return {{expression}}
            """;

        DocumentState? state = null;
        var exception = Record.Exception(
            () => state = LspTestHarness.CreateDocument(source));

        Assert.Null(exception);
        Assert.NotNull(state);
        var diagnostic = Assert.Single(
            state.Diagnostics,
            item => item.Code
                    == Compiler.Diagnostics.DiagnosticCode.UnknownSectionMarker);
        Assert.Equal(
            "Legacy section marker '§NEW' is removed. Use canonical lowercase words and ordinary C# expression punctuation.",
            diagnostic.Message);
    }

    [Theory]
    [InlineData("new ()", "(")]
    [InlineData("new <int>()", "<")]
    public void Reanalyze_MalformedNativeNewType_PublishesDiagnosticWithoutThrowing(
        string expression, string unexpectedToken)
    {
        var source = $$"""
            module MalformedCreation
              func Make public () → object
                !
                return {{expression}}
            """;
        DocumentState? state = null;
        var exception = Record.Exception(() => state = LspTestHarness.CreateDocument(source));

        Assert.Null(exception);
        Assert.NotNull(state);
        const string message = "Use a C# type spelling with suffix arrays and nullability, such as 'int[]' or 'string?'.";
        var diagnostic = Assert.Single(state.Diagnostics.Where(item =>
            item.Code == Compiler.Diagnostics.DiagnosticCode.UnexpectedToken
            && item.Message == message));
        Assert.Equal(Compiler.Diagnostics.DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(4, diagnostic.Span.Line);
        Assert.Equal(source.IndexOf(expression, StringComparison.Ordinal)
            + expression.IndexOf(unexpectedToken, StringComparison.Ordinal), diagnostic.Span.Start);
        Assert.DoesNotContain(state.Diagnostics, item =>
            item.Code == Compiler.Diagnostics.DiagnosticCode.UnknownSectionMarker
            || item.Code == "Calor9999");
    }

    [Fact]
    public void Reanalyze_InteropConstruct_PublishesInfoSeverityUnsupported_NotError()
    {
        var conversion = new Compiler.Migration.CSharpToCalorConverter(
            new Compiler.Migration.ConversionOptions
            {
                ValidateRoundTripCSharp = false
            }).Convert("""
                public class MarkerCases {
                    int value;
                    int[] values = new int[2];
                    public void Run() { checked { int n = 1; } }
                }
                """);
        Assert.True(conversion.Success, string.Join("\n", conversion.Issues));
        Assert.True(conversion.InteropPreservationCount > 0);
        var source = Assert.IsType<string>(conversion.CalorSource);

        var state = LspTestHarness.CreateDocument(source);

        Assert.False(state.Diagnostics.HasErrors);
        var unsupported = state.Diagnostics.Where(
            d => d.Code == Compiler.Diagnostics.DiagnosticCode.AnalysisUnsupportedNode).ToList();
        Assert.NotEmpty(unsupported);
        Assert.All(unsupported,
            d => Assert.Equal(Compiler.Diagnostics.DiagnosticSeverity.Info, d.Severity));
    }

    [Fact]
    public void Update_ChangesSource()
    {
        var source1 = """
            module TestModule TestModule
              func Test () → int
                !
                return 0
            """;
        var source2 = """
            module TestModule TestModule
              func Test2 () → int
                !
                return 1
            """;

        var state = LspTestHarness.CreateDocument(source1);
        state.Update(source2, 2);

        Assert.Equal(source2, state.Source);
        Assert.Equal(2, state.Version);
        Assert.NotNull(state.Ast);
        Assert.Equal("Test2", state.Ast.Functions[0].Name);
    }

    [Fact]
    public void Update_ClearsPreviousDiagnostics()
    {
        var badSource = "§M{Test} §UNKNOWN_TOKEN_XYZ"; // Invalid
        var goodSource = """
            module TestModule TestModule
            """;

        var state = LspTestHarness.CreateDocument(badSource);
        Assert.True(state.Diagnostics.HasErrors);

        state.Update(goodSource, 2);

        Assert.False(state.Diagnostics.HasErrors);
    }

    [Fact]
    public void GetTokenAtPosition_ReturnsToken()
    {
        var source = """
            module TestModule TestModule
            """;

        var state = LspTestHarness.CreateDocument(source);
        var token = state.GetTokenAtPosition(1, 1);

        Assert.NotNull(token);
    }

    [Fact]
    public void GetTokenAtPosition_InvalidPosition_ReturnsNull()
    {
        var source = """
            module TestModule TestModule
            """;

        var state = LspTestHarness.CreateDocument(source);
        var token = state.GetTokenAtPosition(100, 1);

        Assert.Null(token);
    }

    [Fact]
    public void GetTokenAtOffset_ReturnsToken()
    {
        var source = """
            module TestModule TestModule
            """;

        var state = LspTestHarness.CreateDocument(source);
        var token = state.GetTokenAtOffset(0);

        Assert.NotNull(token);
    }

    [Fact]
    public void Reanalyze_SetsFilePath()
    {
        var source = """
            module TestModule TestModule
            """;

        var state = LspTestHarness.CreateDocument(source, "file:///path/to/test.calr");

        // Diagnostics should have the file path set
        // We can verify by checking if the state processed correctly with a file path
        Assert.NotNull(state.Ast);
    }

    [Fact]
    public void Reanalyze_WithBindingErrors_StillHasAst()
    {
        var source = """
            module TestModule TestModule
              func Test () → int
                !
                return undefined_variable
            """;

        var state = LspTestHarness.CreateDocument(source);

        // Parsing should succeed, binding might have errors
        Assert.NotNull(state.Ast);
        Assert.NotEmpty(state.Ast.Functions);
    }

    [Fact]
    public void UndefinedVariable_WithSimilarName_HasDidYouMeanSuggestion()
    {
        // Uses "valeu" instead of "value" - a typo that should be suggested
        var source = """
            module TestModule TestModule
              func Test (int:value) → int
                !
                return valeu
            """;

        var state = LspTestHarness.CreateDocument(source);

        // Should have an error for undefined reference
        Assert.True(state.Diagnostics.HasErrors);

        // Should have a "did you mean" suggestion
        var undefinedError = state.Diagnostics.Errors
            .FirstOrDefault(d => d.Code == "Calor0200"); // UndefinedReference
        Assert.NotNull(undefinedError);
        Assert.Contains("Did you mean", undefinedError.Message);
        Assert.Contains("value", undefinedError.Message);
    }

    [Fact]
    public void UndefinedVariable_WithSimilarName_HasQuickFix()
    {
        // Uses "valeu" instead of "value" - should have a quick fix
        var source = """
            module TestModule TestModule
              func Test (int:value) → int
                !
                return valeu
            """;

        var fixes = LspTestHarness.GetDiagnosticsWithFixes(source);

        // Should have a quick fix for the undefined reference
        var undefinedFix = fixes.FirstOrDefault(d => d.Code == "Calor0200");
        Assert.NotNull(undefinedFix);
        Assert.NotNull(undefinedFix.Fix);
        Assert.Contains("value", undefinedFix.Fix.Description);
        Assert.NotEmpty(undefinedFix.Fix.Edits);
        Assert.Equal("value", undefinedFix.Fix.Edits.First().NewText);
    }

    [Fact]
    public async Task ConcurrentUpdatesAndReads_PublishOnlyCoherentLatestSnapshotAsync()
    {
        var state = new DocumentState(
            new Uri("file:///concurrent.calr"),
            VersionedSource(0),
            version: 0);
        await state.ReanalyzeAsync();
        using var stopReaders = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!stopReaders.IsCancellationRequested)
                AssertCoherent(state.Snapshot);
        });

        var updates = Enumerable.Range(1, 200)
            .Select(version => state.UpdateAsync(
                VersionedSource(version),
                version))
            .ToArray();
        await Task.WhenAll(updates);
        await stopReaders.CancelAsync();
        await reader;

        var latest = state.Snapshot;
        Assert.Equal(200, latest.Version);
        AssertCoherent(latest);
        Assert.Equal("Version200", latest.Ast!.Functions.Single().Name);
    }

    [Fact]
    public async Task CancellationRace_NewerVersionWinsAndCanceledAnalysisCannotPublishAsync()
    {
        using var firstBindingEntered = new ManualResetEventSlim();
        using var releaseFirstBinding = new ManualResetEventSlim();
        var bindingCalls = 0;
        var state = new DocumentState(
            new Uri("file:///cancellation.calr"),
            VersionedSource(1),
            version: 1,
            sourceIdentity: null,
            logger: new CapturingLogger(),
            failureInjector: phase =>
            {
                if (phase == DocumentState.DocumentAnalysisPhase.Binding
                    && Interlocked.Increment(ref bindingCalls) == 1)
                {
                    firstBindingEntered.Set();
                    Assert.True(releaseFirstBinding.Wait(TimeSpan.FromSeconds(10)));
                }
                return null;
            });

        var canceledAnalysis = state.ReanalyzeAsync();
        Assert.True(firstBindingEntered.Wait(TimeSpan.FromSeconds(10)));
        var latest = await state.UpdateAsync(VersionedSource(2), newVersion: 2);
        Assert.True(latest.Accepted);
        releaseFirstBinding.Set();
        await canceledAnalysis;

        Assert.Equal(2, state.Snapshot.Version);
        Assert.Equal("Version2", state.Snapshot.Ast!.Functions.Single().Name);
        AssertCoherent(state.Snapshot);
    }

    [Fact]
    public async Task DisposeDuringBlockedAnalysis_CancelsWithoutDisposingWorkerTokenAsync()
    {
        using var workerEntered = new ManualResetEventSlim();
        using var releaseWorker = new ManualResetEventSlim();
        var logger = new CapturingLogger();
        var state = new DocumentState(
            new Uri("file:///dispose-race.calr"),
            VersionedSource(1),
            version: 1,
            sourceIdentity: null,
            logger,
            failureInjector: phase =>
            {
                if (phase == DocumentState.DocumentAnalysisPhase.Lexing)
                {
                    workerEntered.Set();
                    Assert.True(releaseWorker.Wait(TimeSpan.FromSeconds(10)));
                }
                return null;
            });

        var analysis = state.ReanalyzeAsync();
        Assert.True(workerEntered.Wait(TimeSpan.FromSeconds(10)));
        state.Dispose();
        releaseWorker.Set();
        var snapshot = await analysis.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, snapshot.Version);
        Assert.Empty(logger.Entries);
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => state.ReanalyzeAsync());
    }

    [Fact]
    public async Task ReanalysisRegistrationRace_DidChangeVersionAlwaysWinsAsync()
    {
        var reanalysisCapturedOldContent = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReanalysisRegistration = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var barrierCalls = 0;
        var state = new DocumentState(
            new Uri("file:///save-change-race.calr"),
            VersionedSource(1),
            version: 1,
            sourceIdentity: null,
            logger: new CapturingLogger(),
            failureInjector: null,
            reanalysisRegistrationBarrier: () =>
            {
                if (Interlocked.Increment(ref barrierCalls) == 2)
                {
                    reanalysisCapturedOldContent.TrySetResult();
                    return allowReanalysisRegistration.Task;
                }
                return Task.CompletedTask;
            });
        await state.ReanalyzeAsync();

        var save = state.ReanalyzeAsync();
        await reanalysisCapturedOldContent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var change = await state.UpdateAsync(
            VersionedSource(2),
            newVersion: 2);
        Assert.True(change.Accepted);
        allowReanalysisRegistration.TrySetResult();
        var saveSnapshot = await save.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(2, saveSnapshot.Version);
        Assert.Equal(2, state.Snapshot.Version);
        Assert.Equal(VersionedSource(2), state.Snapshot.Source);
        Assert.Equal("Version2", state.Snapshot.Ast!.Functions.Single().Name);
        AssertCoherent(state.Snapshot);
    }

    [Fact]
    public async Task CancelledInitialOpen_IsUnacceptedAndAbsentAsync()
    {
        var workspace = new WorkspaceState();
        var uri = DocumentUri.From("file:///cancelled-initial-open.calr");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var accepted = await workspace.GetOrCreateAsync(
            uri,
            VersionedSource(1),
            version: 1,
            cancellation.Token);

        Assert.False(accepted);
        Assert.False(workspace.Contains(uri));
        Assert.Null(workspace.Get(uri));
    }

    [Fact]
    public async Task CancelledUpdate_PreservesCompletedSnapshotAndSameVersionRetrySucceedsAsync()
    {
        using var updateEntered = new ManualResetEventSlim();
        using var releaseUpdate = new ManualResetEventSlim();
        var bindingCalls = 0;
        var state = new DocumentState(
            new Uri("file:///cancelled-retry.calr"),
            VersionedSource(1),
            version: 1,
            sourceIdentity: null,
            logger: new CapturingLogger(),
            failureInjector: phase =>
            {
                if (phase == DocumentState.DocumentAnalysisPhase.Binding
                    && Interlocked.Increment(ref bindingCalls) == 2)
                {
                    updateEntered.Set();
                    Assert.True(releaseUpdate.Wait(TimeSpan.FromSeconds(10)));
                }
                return null;
            });
        await state.ReanalyzeAsync();
        var completed = state.Snapshot;
        using var cancellation = new CancellationTokenSource();

        var canceledUpdate = state.UpdateAsync(
            VersionedSource(2),
            newVersion: 2,
            cancellation.Token);
        Assert.True(updateEntered.Wait(TimeSpan.FromSeconds(10)));
        await cancellation.CancelAsync();
        releaseUpdate.Set();
        var canceled = await canceledUpdate;

        Assert.False(canceled.Accepted);
        Assert.Same(completed, state.Snapshot);
        Assert.Equal(1, state.Snapshot.Version);

        var retry = await state.UpdateAsync(
            VersionedSource(2),
            newVersion: 2);
        Assert.True(retry.Accepted);
        Assert.Equal(2, state.Snapshot.Version);
        Assert.Equal(VersionedSource(2), state.Snapshot.Source);
        AssertCoherent(state.Snapshot);
    }

    [Fact]
    public async Task NewerPendingUpdateWinsAndOlderRetryRemainsRejectedAsync()
    {
        using var newerEntered = new ManualResetEventSlim();
        using var releaseNewer = new ManualResetEventSlim();
        var bindingCalls = 0;
        var state = new DocumentState(
            new Uri("file:///pending-order.calr"),
            VersionedSource(1),
            version: 1,
            sourceIdentity: null,
            logger: new CapturingLogger(),
            failureInjector: phase =>
            {
                if (phase == DocumentState.DocumentAnalysisPhase.Binding
                    && Interlocked.Increment(ref bindingCalls) == 2)
                {
                    newerEntered.Set();
                    Assert.True(releaseNewer.Wait(TimeSpan.FromSeconds(10)));
                }
                return null;
            });
        await state.ReanalyzeAsync();

        var newer = state.UpdateAsync(VersionedSource(3), newVersion: 3);
        Assert.True(newerEntered.Wait(TimeSpan.FromSeconds(10)));
        var older = await state.UpdateAsync(VersionedSource(2), newVersion: 2);
        Assert.False(older.Accepted);
        releaseNewer.Set();
        Assert.True((await newer).Accepted);

        Assert.Equal(3, state.Snapshot.Version);
        Assert.Equal(VersionedSource(3), state.Snapshot.Source);
        AssertCoherent(state.Snapshot);
    }

    [Fact]
    public async Task DiagnosticPublicationRace_NeverRegressesGenerationForUnchangedUriAsync()
    {
        var coordinator = new DiagnosticPublicationCoordinator();
        var uri = DocumentUri.From("file:///unchanged-b.calr");
        var published = new List<long>();
        var tasks = Enumerable.Range(1, 100)
            .OrderByDescending(generation => generation % 7)
            .Select(generation => Task.Run(() => coordinator.PublishAsync(
                () => (
                    generation,
                    (IReadOnlyList<DiagnosticPublication>)
                    [
                        new DiagnosticPublication(
                            uri,
                            () =>
                            {
                                published.Add(generation);
                                return true;
                            }),
                    ]),
                CancellationToken.None)))
            .ToArray();

        await Task.WhenAll(tasks);
        await coordinator.PublishAsync(
            () => (
                99L,
                (IReadOnlyList<DiagnosticPublication>)
                [
                    new DiagnosticPublication(
                        uri,
                        () =>
                        {
                            published.Add(99);
                            return true;
                        }),
                ]),
            CancellationToken.None);

        Assert.NotEmpty(published);
        Assert.Equal(100, published[^1]);
        Assert.True(published.Zip(published.Skip(1), (left, right) => left < right)
            .All(increasing => increasing));
    }

    [Fact]
    public async Task SupersededWorkspaceDiagnostics_CannotOverwriteUnchangedDocumentAsync()
    {
        var workspace = new WorkspaceState();
        var aUri = DocumentUri.From("file:///publication-a.calr");
        var bUri = DocumentUri.From("file:///publication-b.calr");
        workspace.GetOrCreate(aUri, "module A\n", version: 1);
        workspace.GetOrCreate(bUri, "module B\n", version: 1);
        var older = workspace.CaptureSnapshot();
        var olderB = older.GetDocument(bUri)!;

        workspace.Update(aUri, "module A2\n", version: 2);
        var newer = workspace.CaptureSnapshot();
        var newerB = newer.GetDocument(bUri)!;
        Assert.Same(olderB.Analysis, newerB.Analysis);
        Assert.Equal(olderB.Analysis.Version, newerB.Analysis.Version);

        var coordinator = new DiagnosticPublicationCoordinator();
        var published = new List<string>();
        await coordinator.PublishAsync(
            () => (
                newer.Generation,
                (IReadOnlyList<DiagnosticPublication>)
                [
                    new DiagnosticPublication(
                        bUri,
                        () => workspace.TryPublishDiagnostics(
                            newer,
                            newerB,
                            () => published.Add("newer"))),
                ]),
            CancellationToken.None);
        await coordinator.PublishAsync(
            () => (
                older.Generation,
                (IReadOnlyList<DiagnosticPublication>)
                [
                    new DiagnosticPublication(
                        bUri,
                        () => workspace.TryPublishDiagnostics(
                            older,
                            olderB,
                            () => published.Add("older"))),
                ]),
            CancellationToken.None);

        Assert.Equal(["newer"], published);
    }

    [Fact]
    public async Task OutOfOrderAndEqualVersions_AreIgnoredAsync()
    {
        var state = new DocumentState(
            new Uri("file:///ordering.calr"),
            VersionedSource(5),
            version: 5);
        await state.ReanalyzeAsync();
        var captured = state.Snapshot;

        var older = await state.UpdateAsync(VersionedSource(4), newVersion: 4);
        var equal = await state.UpdateAsync(VersionedSource(50), newVersion: 5);

        Assert.False(older.Accepted);
        Assert.False(equal.Accepted);
        Assert.Same(captured, state.Snapshot);
        Assert.Equal("Version5", state.Snapshot.Ast!.Functions.Single().Name);
    }

    [Theory]
    [InlineData((int)DocumentState.DocumentAnalysisPhase.Binding)]
    [InlineData((int)DocumentState.DocumentAnalysisPhase.BindValidation)]
    [InlineData((int)DocumentState.DocumentAnalysisPhase.ReturnValidation)]
    public async Task AnalysisFailure_IsObservableAsCalor9999AndStructuredLogAsync(
        int phaseValue)
    {
        var phase = (DocumentState.DocumentAnalysisPhase)phaseValue;
        var logger = new CapturingLogger();
        var state = new DocumentState(
            new Uri("file:///failure.calr"),
            VersionedSource(7),
            version: 7,
            sourceIdentity: null,
            logger: logger,
            failureInjector: candidate => candidate == phase
                ? new InvalidOperationException("injected")
                : null);

        var snapshot = await state.ReanalyzeAsync();

        var diagnostic = Assert.Single(
            snapshot.Diagnostics.Where(item => item.Code == "Calor9999"));
        Assert.Contains("Internal", diagnostic.Message, StringComparison.Ordinal);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.IsType<InvalidOperationException>(entry.Exception);
        Assert.Equal(phase, entry.Properties["AnalysisPhase"]);
        Assert.Equal(state.Uri, entry.Properties["DocumentUri"]);
        Assert.Equal(7, entry.Properties["DocumentVersion"]);
    }

    private static string VersionedSource(int version) => $$"""
        module Versioned Versioned
          func Version{{version}} public () → int
            !
            return MissingVersion{{version}}
        """;

    private static void AssertCoherent(DocumentSnapshot snapshot)
    {
        var expectedName = $"Version{snapshot.Version}";
        Assert.Contains(expectedName, snapshot.Source, StringComparison.Ordinal);
        Assert.Contains(snapshot.Tokens, token =>
            token.Text.Contains(expectedName, StringComparison.Ordinal));
        Assert.Equal(expectedName, snapshot.Ast?.Functions.Single().Name);
        Assert.Contains(snapshot.BoundModule?.Functions ?? [], function =>
            function.Symbol.Name.EndsWith(expectedName, StringComparison.Ordinal));
        Assert.Contains(snapshot.Diagnostics, diagnostic =>
            diagnostic.Code == Compiler.Diagnostics.DiagnosticCode.UndefinedReference
            && diagnostic.Message.Contains(
                $"MissingVersion{snapshot.Version}",
                StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot.Diagnostics, diagnostic =>
            diagnostic.Code == "Calor9999");
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) =>
            NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();
            Entries.Add(new LogEntry(logLevel, exception, properties));
        }

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();
            public void Dispose()
            {
            }
        }
    }

    // ========================================================================
    // v0.15 E1 slice 2a, review round 1 finding 2 — Calor0270 in the editor.
    //
    // The binder marks EVERY receiver it cannot type UnresolvedBoundType, but
    // only reports the shapes an author can act on. These two pins observe that
    // split where the author actually sees it: the LSP diagnostic stream
    // (DocumentState.Reanalyze -> DiagnosticConverter), not just the bag.
    // ========================================================================

    [Fact]
    public void Calor0270_InferredLocalReceiver_IsOneInformationDiagnostic()
    {
        var source = """
            module Test Test
              func DoWork public () → void
                !
                let x = Unknown.Make()
                x.Run()
            """;

        var state = LspTestHarness.CreateDocument(source);

        var diagnostic = Assert.Single(state.Diagnostics.Where(
            d => d.Code == Calor.Compiler.Diagnostics.DiagnosticCode.SignatureUnresolved));
        Assert.Contains("'x'", diagnostic.Message, StringComparison.Ordinal);

        // What the editor is actually handed: an Information squiggle, never a
        // warning or an error — the type is unknown, the code is not wrong.
        var lsp = Calor.LanguageServer.Utilities.DiagnosticConverter
            .ToLspDiagnostic(diagnostic, source);
        Assert.Equal(
            OmniSharp.Extensions.LanguageServer.Protocol.Models.DiagnosticSeverity.Information,
            lsp.Severity);
    }

    [Fact]
    public void Calor0270_MemberChainReceiver_IsSilentInTheEditor()
    {
        var source = """
            module Test Test
              func DoWork public (Widget:a) → void
                ! unknown
                a.b.Chain()
            """;
        // 0.30: the receiver root must stay unresolved for this shape. On a metadata
        // type such as System.Random, `a.b` is now resolved against metadata and a
        // missing member is an actionable Calor0270 (CS1061), not a member chain.

        var state = LspTestHarness.CreateDocument(source);

        // The receiver is still unresolved to every analysis — it just does not
        // put an unactionable squiggle in the author's editor. Ungated, this
        // shape produced the bulk of 875 diagnostics over the converted corpus
        // (bench/phase0-agent-native/calor0270-corpus-ledger.json).
        Assert.Empty(state.Diagnostics.Where(
            d => d.Code == Calor.Compiler.Diagnostics.DiagnosticCode.SignatureUnresolved));
    }

    private sealed record LogEntry(
        LogLevel Level,
        Exception? Exception,
        IReadOnlyDictionary<string, object?> Properties);
}
