using Calor.Compiler.Parsing;
using Calor.Compiler.Ids;
using Calor.LanguageServer.State;
using Calor.LanguageServer.Utilities;
using Microsoft.CodeAnalysis.CSharp;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;

using TextDocumentSelector = OmniSharp.Extensions.LanguageServer.Protocol.Models.TextDocumentSelector;

namespace Calor.LanguageServer.Handlers;

/// <summary>
/// Handles identity-safe rename requests through the workspace SymbolId index.
/// </summary>
public sealed class RenameHandler : RenameHandlerBase
{
    private readonly WorkspaceState _workspace;
    internal bool SupportsTransactionalWorkspaceEdits { get; set; }

    public RenameHandler(WorkspaceState workspace)
    {
        _workspace = workspace;
    }

    public override async Task<WorkspaceEdit?> Handle(
        RenameParams request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workspace = await _workspace.CaptureSnapshotAsync(
            refreshClosedDocuments: true,
            cancellationToken).ConfigureAwait(false);
        var document = workspace.GetDocument(request.TextDocument.Uri);
        if (document == null
            || string.IsNullOrWhiteSpace(request.NewName)
            || !IsValidIdentifier(request.NewName))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var offset = PositionConverter.ToOffset(
            request.Position,
            document.Analysis.Source);
        var occurrence = _workspace.ResolveOccurrence(
            workspace,
            request.TextDocument.Uri,
            offset);
        if (occurrence == null
            || !_workspace.CanRenameSymbol(workspace, occurrence.SymbolId))
            return null;

        var oldName = occurrence.Snapshot.Source.Substring(
            occurrence.Span.Start,
            occurrence.Span.Length);
        if (string.Equals(oldName, request.NewName, StringComparison.Ordinal))
            return null;

        var occurrences = _workspace.FindSymbolOccurrences(
            workspace,
            occurrence.SymbolId,
            includeDeclaration: true);
        // A type declared across several files is one identity group: the set
        // covers every part, so the edit renames the whole type, never one part.
        if (occurrences.Count == 0
            || occurrences.Any(item =>
                !IsExactIdentifierSpan(item.Snapshot.Source, item.Span, oldName))
            || !_workspace.AreOccurrenceSnapshotsCurrent(occurrences))
        {
            return null;
        }

        if (!await _workspace.ValidateRenameAsync(
                workspace,
                occurrences,
                oldName,
                request.NewName,
                cancellationToken).ConfigureAwait(false))
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        if (!_workspace.AreOccurrenceSnapshotsCurrent(occurrences))
            return null;

        var documentChanges = occurrences
            .GroupBy(item => DocumentUri.From(item.Doc.Uri))
            .OrderBy(group => group.Key.ToString(), StringComparer.Ordinal)
            .Select(group =>
            {
                var first = group.First();
                var edits = group
                    .OrderByDescending(item => item.Span.Start)
                    .Select(item => new TextEdit
                    {
                        Range = PositionConverter.ToLspRange(
                            item.Span,
                            item.Snapshot.Source),
                        NewText = request.NewName,
                    })
                    .ToArray();
                return new WorkspaceEditDocumentChange(new TextDocumentEdit
                {
                    TextDocument = new OptionalVersionedTextDocumentIdentifier
                    {
                        Uri = group.Key,
                        Version = first.IsOpen ? first.Snapshot.Version : null,
                    },
                    Edits = new TextEditContainer(edits),
                });
            })
            .ToList();

        // Preparing a rename must not persist identity before client acceptance.
        var sourceChanges = new List<DeclarationIdentityStore.SourceChange>();
        foreach (var group in occurrences.GroupBy(item => item.Doc.Uri))
        {
            if (!group.Key.IsFile) continue;
            var before = group.First().Snapshot.Source;
            var after = before;
            foreach (var item in group.OrderByDescending(item => item.Span.Start))
                after = after[..item.Span.Start] + request.NewName + after[item.Span.End..];
            sourceChanges.Add(new(group.Key.LocalPath, before, after));
        }
        try
        {
            foreach (var group in sourceChanges.GroupBy(change => DeclarationIdentityStore.Find(change.File)?.Root)
                         .Where(group => group.Key != null))
            {
                var store = new DeclarationIdentityStore(group.Key!);
                var registered = group.Where(change => store.IsRegistered(change.File)).ToArray();
                if (registered.Length == 0) continue;
                var unsaved = registered.Any(change => !File.Exists(change.File)
                    || File.ReadAllText(change.File) != change.Before);
                if (!SupportsTransactionalWorkspaceEdits)
                    throw new InvalidOperationException("Sidecar-backed rename requires a client with transactional text WorkspaceEdit support; no edits were applied.");
                if (unsaved)
                    throw new InvalidOperationException("Save sidecar-backed source buffers before rename; atomic unsaved-buffer rename is not yet supported. No edits were applied.");
                var relocations = occurrences.Any(item => item.IsSplitDeclaration)
                    ? SplitTypeRelocations(store, registered, oldName, request.NewName)
                    : null;
                var sidecar = store.PreviewSidecar(registered, relocations);
                documentChanges.Add(new WorkspaceEditDocumentChange(new TextDocumentEdit
                {
                    TextDocument = new OptionalVersionedTextDocumentIdentifier
                    {
                        Uri = DocumentUri.FromFileSystemPath(sidecar.File)
                    },
                    Edits = new TextEditContainer(new TextEdit
                    {
                        Range = PositionConverter.ToLspRange(new TextSpan(0, sidecar.Before.Length, 1, 1), sidecar.Before),
                        NewText = sidecar.After
                    })
                }));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // RequestFailedException derives from TaskCanceledException, which the
            // JSON-RPC router reports as "Request Cancelled" and drops the reason.
            // RpcErrorException reaches the client with its code and message.
            throw new OmniSharp.Extensions.JsonRpc.RpcErrorException(-32803, null!,
                $"Declaration identity rename refused: {ex.Message}");
        }

        return new WorkspaceEdit
        {
            DocumentChanges = new Container<WorkspaceEditDocumentChange>(
                documentChanges),
        };
    }

    /// <summary>
    /// Maps each renamed part of a type declared across files to its persisted ID.
    /// Without these, reconciliation sees several same-shaped candidates and refuses
    /// as ambiguous. A rename changes names only, so the declarations of each file
    /// align one to one before and after the edit.
    /// </summary>
    private static IReadOnlyList<DeclarationRelocation> SplitTypeRelocations(
        DeclarationIdentityStore store,
        IReadOnlyList<DeclarationIdentityStore.SourceChange> changes,
        string oldName,
        string newName)
    {
        var persisted = store.Preview([]).Declarations
            .ToDictionary(declaration => declaration.Key, StringComparer.Ordinal);
        var relocations = new List<DeclarationRelocation>();
        foreach (var change in changes)
        {
            var relative = Path.GetRelativePath(store.Root, Path.GetFullPath(change.File)).Replace('\\', '/');
            var before = DeclarationIdentityStore.Describe(relative, change.Before!);
            var after = DeclarationIdentityStore.Describe(relative, change.After!);
            if (before.Count != after.Count)
                throw new InvalidOperationException($"Rename changed the declaration structure of '{relative}'; no edits were applied.");
            for (var index = 0; index < before.Count; index++)
            {
                if (before[index].Kind == after[index].Kind
                    && before[index].Name == oldName
                    && after[index].Name == newName
                    && persisted.TryGetValue(before[index].Key, out var declaration))
                {
                    relocations.Add(new DeclarationRelocation(declaration.Id, after[index].Key));
                }
            }
        }
        return relocations;
    }

    private static bool IsExactIdentifierSpan(
        string source,
        Calor.Compiler.Parsing.TextSpan span,
        string identifier)
    {
        return span.Length == identifier.Length
            && span.Start >= 0
            && span.End <= source.Length
            && source.AsSpan(span.Start, span.Length).SequenceEqual(identifier.AsSpan());
    }

    private static bool IsValidIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name)
            || (!char.IsLetter(name[0]) && name[0] != '_'))
        {
            return false;
        }

        if (!name.Skip(1).All(character =>
                char.IsLetterOrDigit(character) || character == '_')
            || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None
            || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None)
        {
            return false;
        }

        var diagnostics = new Calor.Compiler.Diagnostics.DiagnosticBag();
        var tokens = new Lexer(name, diagnostics).TokenizeAll();
        return !diagnostics.HasErrors
            && tokens.Count > 0
            && tokens[0].Kind == TokenKind.Identifier
            && string.Equals(tokens[0].Text, name, StringComparison.Ordinal)
            && tokens.Skip(1).All(token => token.Kind == TokenKind.Eof);
    }

    protected override RenameRegistrationOptions CreateRegistrationOptions(
        RenameCapability capability,
        ClientCapabilities clientCapabilities)
    {
        var failureHandling = clientCapabilities.Workspace?.WorkspaceEdit.Value?.FailureHandling?.ToString();
        SupportsTransactionalWorkspaceEdits = clientCapabilities.Workspace?.WorkspaceEdit.Value?.DocumentChanges == true
            && (string.Equals(failureHandling, "transactional", StringComparison.OrdinalIgnoreCase)
                || string.Equals(failureHandling, "textOnlyTransactional", StringComparison.OrdinalIgnoreCase));
        return new RenameRegistrationOptions
        {
            DocumentSelector = TextDocumentSelector.ForLanguage("calor"),
            PrepareProvider = false,
        };
    }
}
