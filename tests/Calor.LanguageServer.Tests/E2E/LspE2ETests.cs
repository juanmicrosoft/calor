using System.Diagnostics;
using System.Text.Json;
using Calor.LanguageServer.Tests.E2E.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace Calor.LanguageServer.Tests.E2E;

public class LspE2ETests
{
    private readonly ITestOutputHelper _output;

    public LspE2ETests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task Initialize_AdvertisesRealClientCapabilitiesAsync()
    {
        await using var client = await LspClient.StartAsync(_output);
        var initialize = await client.InitializeAsync();
        var capabilities = initialize.GetProperty("capabilities");

        Assert.True(capabilities.TryGetProperty("textDocumentSync", out _));
        Assert.True(capabilities.TryGetProperty("hoverProvider", out _));
        Assert.True(capabilities.TryGetProperty("completionProvider", out _));
        Assert.True(capabilities.TryGetProperty("definitionProvider", out _));
        Assert.True(capabilities.TryGetProperty("referencesProvider", out _));
        Assert.True(capabilities.TryGetProperty("renameProvider", out _));

        await client.ShutdownAsync();
        AssertProcessExited(client.ProcessId);
    }

    [Fact]
    public async Task SidecarRename_FollowsNegotiatedTransactionalWorkspaceEditCapabilityAsync()
    {
        var root = Path.Combine(FindRepositoryRoot(), "artifacts", "lsp-e2e-rename", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string library = "module Library\n  func Compute () → int\n    !\n    return 42\n";
            const string caller = "module Caller\n  func Use () → int\n    !\n    return Compute()\n";
            var libraryPath = Path.Combine(root, "library.calr");
            var callerPath = Path.Combine(root, "caller.calr");
            File.WriteAllText(libraryPath, library);
            File.WriteAllText(callerPath, caller);
            var store = new Calor.Compiler.Ids.DeclarationIdentityStore(root);
            store.Sync([libraryPath, callerPath]);
            var libraryUri = new Uri(libraryPath).AbsoluteUri;
            var rename = new
            {
                textDocument = new { uri = libraryUri },
                position = new { line = 1, character = 7 },
                newName = "Calculate",
            };

            await using (var client = await LspTestClient.StartAsync(_output))
            {
                await client.InitializeAsync(root, transactionalWorkspaceEdits: true);
                await client.OpenAsync(libraryUri, library, version: 1);
                await client.WaitForDiagnosticsAsync(libraryUri, version: 1);
                var edit = await client.RequestResultAsync("textDocument/rename", rename);
                var changed = edit.GetProperty("documentChanges").EnumerateArray()
                    .Select(change => new Uri(change.GetProperty("textDocument").GetProperty("uri").GetString()!).LocalPath)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
                Assert.Equal(
                    new[] { callerPath, libraryPath, store.SidecarPath }.Order(StringComparer.Ordinal),
                    changed);
                await client.ShutdownAsync();
            }

            await using (var client = await LspTestClient.StartAsync(_output))
            {
                await client.InitializeAsync(root);
                await client.OpenAsync(libraryUri, library, version: 1);
                await client.WaitForDiagnosticsAsync(libraryUri, version: 1);
                var refusal = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => client.RequestResultAsync("textDocument/rename", rename));
                Assert.Contains("\"code\":-32803", refusal.Message);
                Assert.Contains("transactional", refusal.Message);
                await client.ShutdownAsync();
            }

            Assert.Equal(library, File.ReadAllText(libraryPath));
            Assert.Equal(caller, File.ReadAllText(callerPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = Directory.GetCurrentDirectory();
        while (!File.Exists(Path.Combine(directory, "Calor.sln")))
            directory = Directory.GetParent(directory)!.FullName;
        return directory;
    }

    [Theory]
    [InlineData(
        """{"jsonrpc":"2.0","id":1,"method":"workspace/configuration","params":{}}""",
        "Request")]
    [InlineData(
        """{"jsonrpc":"2.0","id":"server-1","method":"workspace/configuration","params":{}}""",
        "Request")]
    [InlineData(
        """{"jsonrpc":"2.0","method":"window/logMessage","params":{}}""",
        "Notification")]
    [InlineData(
        """{"jsonrpc":"2.0","id":1,"result":null}""",
        "Response")]
    public void JsonRpcDispatch_ClassifiesMethodBeforeCollidingResponseId(
        string json,
        string expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(
            expected,
            LspClient.ClassifyMessage(document.RootElement).ToString());
    }

    [Theory]
    [InlineData("""1""")]
    [InlineData("\"server-request-1\"")]
    public void JsonRpcServerResponse_PreservesNumericAndStringIds(string idJson)
    {
        using var id = JsonDocument.Parse(idJson);
        var response = LspClient.CreateServerResponse(
            id.RootElement,
            result: null);

        Assert.Equal(
            id.RootElement.GetRawText(),
            response.GetProperty("id").GetRawText());
    }

    [Fact]
    public async Task CoreCapabilityFlow_IsReadyBoundedAndLeakFreeAsync()
    {
        const string uri = "file:///calor-lsp-e2e/main.calr";
        const string source = """
            module TestModule TestModule block
              func Compute () → int
                !
                return 42

              func Use () → int
                !
                return Compute()
            """;
        await using var client = await LspClient.StartAsync(_output);
        await client.InitializeAsync();

        await client.OpenAsync(uri, source, version: 1);
        var initialDiagnostics = await client.WaitForDiagnosticsAsync(uri, version: 1);
        Assert.Equal(0, initialDiagnostics.GetArrayLength());

        var declaration = PositionOf(source, "Compute");
        var reference = PositionOf(source, "Compute", occurrence: 2);
        var hover = await client.RequestResultAsync(
            "textDocument/hover",
            new
            {
                textDocument = new { uri },
                position = declaration,
            });
        Assert.NotEqual(JsonValueKind.Null, hover.ValueKind);
        Assert.Contains("Compute", hover.GetRawText(), StringComparison.Ordinal);

        var definition = await client.RequestResultAsync(
            "textDocument/definition",
            new
            {
                textDocument = new { uri },
                position = reference,
            });
        Assert.Contains("main.calr", definition.GetRawText(), StringComparison.Ordinal);

        var references = await client.RequestResultAsync(
            "textDocument/references",
            new
            {
                textDocument = new { uri },
                position = declaration,
                context = new { includeDeclaration = true },
            });
        Assert.Equal(2, references.GetArrayLength());

        var rename = await client.RequestResultAsync(
            "textDocument/rename",
            new
            {
                textDocument = new { uri },
                position = declaration,
                newName = "Calculate",
            });
        Assert.Contains("Calculate", rename.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(
            2,
            rename.GetProperty("documentChanges")[0]
                .GetProperty("edits")
                .GetArrayLength());

        const string changedSource = """
            module TestModule TestModule block
              func Calculate () → int
                !
                return 42

              func Use () → int
                !
                return Calculate()
            """;
        await client.ChangeAsync(uri, changedSource, version: 2);
        var changedDiagnostics = await client.WaitForDiagnosticsAsync(uri, version: 2);
        Assert.Equal(0, changedDiagnostics.GetArrayLength());

        // 0.30: completion and diagnostics use native syntax. The section-marker inputs
        // this flow used before are lexer errors now; the live LSP flake gate
        // (scripts/run_flake_gate.py) runs this test, so it is restored, not dropped.
        const string completionUri = "file:///calor-lsp-e2e/completion.calr";
        await client.OpenAsync(completionUri, "mod", version: 1);
        await client.WaitForDiagnosticsAsync(completionUri, version: 1);
        var completion = await client.RequestResultAsync(
            "textDocument/completion",
            new
            {
                textDocument = new { uri = completionUri },
                position = new { line = 0, character = 3 },
            });
        var completionItems = completion.ValueKind == JsonValueKind.Array
            ? completion
            : completion.GetProperty("items");
        Assert.Contains(
            completionItems.EnumerateArray(),
            item => item.GetProperty("label").GetString() == "module");

        const string diagnosticUri = "file:///calor-lsp-e2e/diagnostics.calr";
        await client.OpenAsync(
            diagnosticUri,
            "module Broken Broken block\n  func F () → int\n    !\n    return undefinedName\n",
            version: 1);
        var errors = await client.WaitForDiagnosticsAsync(diagnosticUri, version: 1);
        Assert.Contains(errors.EnumerateArray(), diagnostic =>
            diagnostic.GetProperty("severity").GetInt32() == 1);
        await client.ChangeAsync(
            diagnosticUri,
            "module Fixed Fixed block\n",
            version: 2);
        var cleared = await client.WaitForDiagnosticsAsync(diagnosticUri, version: 2);
        Assert.Equal(0, cleared.GetArrayLength());

        await client.ShutdownAsync();
        AssertProcessExited(client.ProcessId);
    }

    private static object PositionOf(
        string source,
        string value,
        int occurrence = 1)
    {
        var offset = -1;
        for (var index = 0; index < occurrence; index++)
        {
            offset = source.IndexOf(value, offset + 1, StringComparison.Ordinal);
            if (offset < 0)
                throw new InvalidOperationException($"'{value}' occurrence {occurrence} not found.");
        }

        var line = 0;
        var character = 0;
        for (var index = 0; index < offset; index++)
        {
            if (source[index] == '\n')
            {
                line++;
                character = 0;
            }
            else
            {
                character++;
            }
        }

        return new { line, character };
    }

    private static void AssertProcessExited(int processId)
    {
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(processId));
    }
}
