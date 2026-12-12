using Calor.Compiler.CodeGen;
using Calor.LanguageServer.Handlers;
using Calor.LanguageServer.State;
using Calor.LanguageServer.Tests.Helpers;
using Calor.LanguageServer.Utilities;
using TypeReferenceIndex = Calor.Compiler.Refactoring.TypeReferenceIndex;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Xunit;

namespace Calor.LanguageServer.Tests.Handlers;

public class RenameHandlerTests
{
    [Fact]
    public async Task ClassRenameKeepsSelfTypedMemberIdentityAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var source = "module Demo\n  class A\n    func Echo (A:value) → A\n      !\n      return value\n";
            var file = Path.Combine(root, "active.calr");
            File.WriteAllText(file, source);
            var store = new Calor.Compiler.Ids.DeclarationIdentityStore(root);
            var before = store.Sync([file]);
            var originalSidecar = File.ReadAllText(store.SidecarPath);
            var uri = DocumentUri.FromFileSystemPath(file);
            var workspace = new WorkspaceState();
            workspace.GetOrCreate(uri, source, version: 3);
            var edit = await RenameAtAsync(workspace, uri, source, "A\n", "B",
                supportsTransactionalEdits: true);
            var changes = edit!.DocumentChanges!.ToArray();
            var sidecarEdit = Assert.Single(changes.Where(change =>
                change.TextDocumentEdit?.TextDocument.Uri.GetFileSystemPath() == store.SidecarPath)).TextDocumentEdit!;
            var sourceEdit = Assert.Single(changes.Where(change =>
                change.TextDocumentEdit is { } documentEdit && documentEdit.TextDocument.Uri == uri));
            var updated = ApplySingleDocumentEdit(source, new WorkspaceEdit
            {
                DocumentChanges = new Container<WorkspaceEditDocumentChange>(sourceEdit)
            });
            Assert.Contains("(B:value) → B", updated);
            Assert.Equal(source, File.ReadAllText(file));
            Assert.Equal(originalSidecar, File.ReadAllText(store.SidecarPath));
            File.WriteAllText(file, updated);
            File.WriteAllText(store.SidecarPath, Assert.Single(sidecarEdit.Edits).NewText);
            var after = store.Sync();
            Assert.Equal(before.Declarations.Single(d => d.Name == "Echo").Id,
                after.Declarations.Single(d => d.Name == "Echo").Id);
            Assert.Equal(before.Declarations.Single(d => d.Name == "A").Id,
                after.Declarations.Single(d => d.Name == "B").Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SidecarRenameRefusesNontransactionalClientsAndUnsavedBuffersExplicitlyAsync(
        bool unsaved, bool transactional)
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string source = "module Demo\n  func Compute () → int\n    !\n    return 42\n";
            var file = Path.Combine(root, "active.calr");
            File.WriteAllText(file, source);
            var store = new Calor.Compiler.Ids.DeclarationIdentityStore(root);
            store.Sync([file]);
            var sidecar = File.ReadAllText(store.SidecarPath);
            var buffer = unsaved ? source.Replace("42", "43") : source;
            var uri = DocumentUri.FromFileSystemPath(file);
            var workspace = new WorkspaceState();
            workspace.GetOrCreate(uri, buffer, version: 2);
            var error = await Assert.ThrowsAsync<OmniSharp.Extensions.JsonRpc.RpcErrorException>(
                () => RenameAtAsync(workspace, uri, buffer, "Compute", "Calculate",
                    supportsTransactionalEdits: transactional));
            Assert.Contains(transactional ? "Save sidecar-backed" : "transactional", error.Message);
            Assert.Equal(source, File.ReadAllText(file));
            Assert.Equal(sidecar, File.ReadAllText(store.SidecarPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SidecarIdentitySurvivesLspRenameAndSaveWithoutSourceIdsAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string source = """
                module Demo
                  func Compute () → int
                    !
                    return 42
                  func Use () → int
                    !
                    return Compute()
                """;
            var file = Path.Combine(root, "active.calr");
            File.WriteAllText(file, source);
            var store = new Calor.Compiler.Ids.DeclarationIdentityStore(root);
            var before = store.Sync([file]);
            var expected = before.Declarations.Single(d => d.Name == "Compute").Id;
            var uri = DocumentUri.FromFileSystemPath(file);
            var workspace = new WorkspaceState();
            var document = workspace.GetOrCreate(uri, source, version: 1);
            var symbol = document.BoundModule!.SymbolsById.Values.Single(s => s.Name == "Compute").Id;
            var refusal = await Assert.ThrowsAsync<OmniSharp.Extensions.JsonRpc.RpcErrorException>(
                () => RenameAtAsync(workspace, uri, source, "Compute", "Calculate"));
            Assert.Contains("transactional", refusal.Message);
            var edit = await RenameAtAsync(workspace, uri, source, "Compute", "Calculate",
                supportsTransactionalEdits: true);
            Assert.NotNull(edit);
            var changes = edit!.DocumentChanges!.ToArray();
            Assert.Equal(2, changes.Length);
            var sidecarEdit = Assert.Single(changes.Where(change =>
                change.TextDocumentEdit?.TextDocument.Uri.GetFileSystemPath() == store.SidecarPath)).TextDocumentEdit!;
            var sourceEdit = Assert.Single(changes.Where(change =>
                change.TextDocumentEdit is { } documentEdit && documentEdit.TextDocument.Uri == uri));
            Assert.Equal(expected, store.Preview([]).Declarations.Single(d => d.Name == "Compute").Id);
            var updated = ApplySingleDocumentEdit(source, new WorkspaceEdit
            {
                DocumentChanges = new Container<WorkspaceEditDocumentChange>(sourceEdit)
            });
            File.WriteAllText(store.SidecarPath, Assert.Single(sidecarEdit.Edits).NewText);
            File.WriteAllText(file, updated);
            var reloaded = LspTestHarness.CreateDocument(updated, new Uri(file).AbsoluteUri);
            Assert.Equal(expected, store.Sync().Declarations.Single(d => d.Name == "Calculate").Id);
            Assert.Equal(symbol, reloaded.BoundModule!.SymbolsById.Values.Single(s => s.Name == "Calculate").Id);
            Assert.DoesNotContain(expected, updated);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameUsesVersionedDocumentChangesAndExactTokenRangesAsync()
    {
        const string source = """
            module TestModule
              func Compute () → int
                !
                return 42
              func Use () → int
                !
                return Compute()
            """;
        var uri = DocumentUri.From("file:///rename.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source, version: 7);
        var edit = await RenameAtAsync(workspace, uri, source, "Compute", "Calculate");

        Assert.NotNull(edit);
        Assert.Null(edit.Changes);
        var change = Assert.Single(Assert.IsType<Container<WorkspaceEditDocumentChange>>(
            edit.DocumentChanges));
        var documentEdit = Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit);
        Assert.Equal(7, documentEdit.TextDocument.Version);
        Assert.Equal(uri, documentEdit.TextDocument.Uri);
        var edits = documentEdit.Edits.ToArray();
        Assert.Equal(2, edits.Length);
        Assert.All(edits, textEdit =>
        {
            Assert.Equal("Compute", TextAt(source, textEdit.Range));
            Assert.Equal("Calculate", textEdit.NewText);
        });
    }

    [Fact]
    public async Task RenameInheritedFieldAccessesEditsOnlyFieldIdentifiersAsync()
    {
        const string source = """
            module TestModule
              class Base
                field int:shared protected
              class Derived extends Base
                func Use () → int
                  !
                  return this.shared + base.shared
            """;
        var uri = DocumentUri.From("file:///rename-field.calr");
        var workspace = new WorkspaceState();
        var state = workspace.GetOrCreate(uri, source);
        Assert.False(state.Diagnostics.HasErrors, string.Join("\n", state.Diagnostics));
        var field = workspace.ResolveOccurrence(uri, source.IndexOf("shared protected", StringComparison.Ordinal));
        Assert.NotNull(field);
        Assert.True(workspace.CanRenameSymbol(field.SymbolId));
        Assert.Equal(3, workspace.FindSymbolOccurrences(field.SymbolId, includeDeclaration: true).Count);
        var edit = await RenameAtAsync(
            workspace,
            uri,
            source,
            "shared protected",
            "renamed");

        Assert.NotNull(edit);
        var change = Assert.Single(Assert.IsType<Container<WorkspaceEditDocumentChange>>(
            edit.DocumentChanges));
        var documentEdit = Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit);
        var edits = documentEdit.Edits.ToArray();
        Assert.Equal(3, edits.Length);
        Assert.All(edits, textEdit => Assert.Equal("shared", TextAt(source, textEdit.Range)));
    }

    [Fact]
    public async Task RenameTypeDoesNotEditQualifiedExternalTypeAsync()
    {
        const string source = """
            module TestModule
              class Exception
              class Holder
                field Exception:local private
                field System.Exception:external private
            """;
        var uri = DocumentUri.From("file:///rename-qualified-type.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);
        var edit = await RenameAtAsync(
            workspace,
            uri,
            source,
            "Exception",
            "LocalException");

        Assert.NotNull(edit);
        var change = Assert.Single(Assert.IsType<Container<WorkspaceEditDocumentChange>>(
            edit.DocumentChanges));
        var documentEdit = Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit);
        var edits = documentEdit.Edits.ToArray();
        Assert.Equal(2, edits.Length);
        Assert.All(edits, textEdit => Assert.Equal("Exception", TextAt(source, textEdit.Range)));
        Assert.DoesNotContain(
            edits,
            textEdit => PositionConverter.ToOffset(textEdit.Range.Start, source)
                == source.LastIndexOf("Exception", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RenameModuleUsesStableModuleSymbolIdAndExactNameSpanAsync()
    {
        const string source = """
            module OriginalModule
              func Run () → int
                !
                return 1
            """;
        var uri = DocumentUri.From("file:///rename-module.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source, version: 3);
        var edit = await RenameAtAsync(
            workspace,
            uri,
            source,
            "OriginalModule",
            "RenamedModule");

        Assert.NotNull(edit);
        var change = Assert.Single(Assert.IsType<Container<WorkspaceEditDocumentChange>>(
            edit.DocumentChanges));
        var documentEdit = Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit);
        var textEdit = Assert.Single(documentEdit.Edits);
        Assert.Equal("OriginalModule", TextAt(source, textEdit.Range));
        Assert.Equal(3, documentEdit.TextDocument.Version);
    }

    [Fact]
    public async Task RenameTypeIncludesClosedDefinitionAndOpenReferencesAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string definition = """
                module Models
                  class Widget
                """;
            const string use = """
                module Models
                  func Make () → Widget
                    !
                    return new Widget()
                """;
            var definitionPath = Path.Combine(root, "definition.calr");
            var usePath = Path.Combine(root, "use.calr");
            File.WriteAllText(definitionPath, definition);
            File.WriteAllText(usePath, use);
            var workspace = new WorkspaceState(root);
            var useUri = DocumentUri.FromFileSystemPath(usePath);
            workspace.GetOrCreate(useUri, use, version: 5);
            var edit = await RenameAtAsync(
                workspace,
                useUri,
                use,
                "Widget()",
                "Gadget");

            Assert.NotNull(edit);
            var documentEdits = Assert.IsType<Container<WorkspaceEditDocumentChange>>(
                    edit.DocumentChanges)
                .Select(change => Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit))
                .ToArray();
            Assert.Equal(2, documentEdits.Length);
            Assert.Equal(3, documentEdits.Sum(documentEdit => documentEdit.Edits.Count()));
            Assert.Contains(
                documentEdits,
                documentEdit => documentEdit.TextDocument.Uri == useUri
                    && documentEdit.TextDocument.Version == 5);
            Assert.Contains(
                documentEdits,
                documentEdit => documentEdit.TextDocument.Uri.ToUri().LocalPath
                        == definitionPath
                    && documentEdit.TextDocument.Version == null);
            foreach (var documentEdit in documentEdits)
            {
                var source = documentEdit.TextDocument.Uri == useUri ? use : definition;
                Assert.All(
                    documentEdit.Edits,
                    textEdit => Assert.Equal("Widget", TextAt(source, textEdit.Range)));
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task RenameDoesNotResolveAdjacentOrWhitespaceCursorsAsync(int relativeOffset)
    {
        const string source = """
            module TestModule
              func Compute () → int
                !
                return 42
            """;
        var uri = DocumentUri.From("file:///rename-cursor.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);
        var identifier = source.IndexOf("Compute", StringComparison.Ordinal);
        var cursor = identifier + relativeOffset;
        var (line, column) = LspTestHarness.GetLineColumn(source, cursor);
        var edit = await new RenameHandler(workspace).Handle(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier(uri),
                Position = new Position(line - 1, column - 1),
                NewName = "Calculate",
            },
            CancellationToken.None);

        Assert.Null(edit);
    }

    [Fact]
    public async Task GenericModuleFunctionRefactoringUsesBaseIdentifierAndCompilesAsync()
    {
        const string source = """
            module GenericModule
              func Identity<T> (T:value) → T
                !
                return value
              func Use () → int
                !
                return Identity<int>(1)
            """;
        var uri = DocumentUri.From("file:///generic-refactor.calr");
        var workspace = new WorkspaceState();
        var state = workspace.GetOrCreate(uri, source, version: 4);
        var function = Assert.Single(state.Ast!.Functions, function =>
            function.Name == "Identity");
        Assert.Equal("T", Assert.Single(function.TypeParameters).Name);
        Assert.Equal("Identity", source[function.IdentifierSpan.Start..function.IdentifierSpan.End]);

        var callOffset = source.IndexOf("Identity<int>", StringComparison.Ordinal);
        var (line, column) = LspTestHarness.GetLineColumn(source, callOffset);
        var definition = await new DefinitionHandler(workspace).Handle(
            new DefinitionParams
            {
                TextDocument = new TextDocumentIdentifier(uri),
                Position = new Position(line - 1, column - 1),
            },
            CancellationToken.None);
        var definitionLocation = Assert.Single(definition!).Location!;
        Assert.Equal("Identity", TextAt(source, definitionLocation.Range));

        var references = await new ReferencesHandler(workspace).Handle(
            new ReferenceParams
            {
                TextDocument = new TextDocumentIdentifier(uri),
                Position = new Position(line - 1, column - 1),
                Context = new ReferenceContext { IncludeDeclaration = true },
            },
            CancellationToken.None);
        Assert.Equal(2, references!.Count());
        Assert.All(references!, location => Assert.Equal("Identity", TextAt(source, location.Range)));

        var edit = await RenameAtAsync(workspace, uri, source, "Identity<int>", "Transform");
        Assert.NotNull(edit);
        var updated = ApplySingleDocumentEdit(source, edit!);
        Assert.Contains("func Transform<T> ", updated);
        Assert.Contains("Transform<int>(", updated);
        AssertRoslynClean(updated);
    }

    [Fact]
    public async Task TypeRenamesCoverStaticCallsAndTypeBearingPositionsAsync()
    {
        const string source = """
            module TypeRefactor
              using System.Collections.Generic
              interface IWidget
                func Marker () → void
                  !
              class WidgetException
                extends System.Exception
                implements IWidget
                func Create static () → WidgetException
                  ! alloc
                  return new WidgetException()
                func Marker () → void
                  ! cw
                  System.Console.WriteLine("marker")
              class DerivedException
                extends WidgetException
                field int:Code
              func Use (object:value) → WidgetException
                ! alloc
                let WidgetException[]:items = new WidgetException[1]
                let List<WidgetException>:values = new List<WidgetException> {new WidgetException()}
                try
                  return (WidgetException)value
                catch WidgetException:ex
                  return WidgetException.Create()
            """;
        var uri = DocumentUri.From("file:///type-refactor.calr");
        var workspace = new WorkspaceState();
        var state = workspace.GetOrCreate(uri, source, version: 1);
        Assert.False(
            state.Diagnostics.HasErrors,
            string.Join(Environment.NewLine, state.Diagnostics.Select(diagnostic =>
                $"{diagnostic.Code}: {diagnostic.Message}")));
        var classOffset = source.IndexOf(
            "WidgetException",
            StringComparison.Ordinal);
        var classOccurrence = workspace.ResolveOccurrence(uri, classOffset);
        Assert.NotNull(classOccurrence);
        Assert.NotNull(workspace.FindSymbolDefinition(classOccurrence!.SymbolId));
        Assert.Contains(
            workspace.FindSymbolOccurrences(classOccurrence.SymbolId, includeDeclaration: true),
            occurrence => occurrence.Kind == SymbolOccurrenceKind.Definition);
        var typeIndex = TypeReferenceIndex.BuildDetailed(
            state.Ast!,
            state.BoundModule!,
            source,
            state.BoundModule!.SymbolsById.Values.OfType<Calor.Compiler.Binding.TypeSymbol>().ToArray());
        var spanless = DescendantsAndSelf(state.Ast!)
            .Select(node => node switch
            {
                Calor.Compiler.Ast.EventDefinitionNode value => value.DelegateType,
                Calor.Compiler.Ast.LambdaParameterNode value => value.TypeName,
                Calor.Compiler.Ast.QuantifierVariableNode value => value.TypeName,
                Calor.Compiler.Ast.PositionalPatternNode value => value.TypeName,
                Calor.Compiler.Ast.PropertyPatternNode value => value.TypeName,
                Calor.Compiler.Ast.TypePatternNode value => value.TypeName,
                Calor.Compiler.Ast.RecordCreationNode value => value.TypeName,
                Calor.Compiler.Ast.FieldDefinitionNode value => value.TypeName,
                Calor.Compiler.Ast.TypeConstraintNode value => value.TypeName,
                Calor.Compiler.Ast.GenericTypeNode value => value.TypeName,
                Calor.Compiler.Ast.RefinementTypeNode value => value.BaseTypeName,
                Calor.Compiler.Ast.IndexedTypeNode value => value.BaseTypeName,
                _ => null,
            })
            .Where(typeName => typeName == "WidgetException")
            .ToArray();
        Assert.Empty(spanless);
        var spanlessNewTypes = Calor.Compiler.Analysis.Dataflow.BoundNodeHelpers
            .DescendantsAndSelf(state.BoundModule!)
            .OfType<Calor.Compiler.Binding.BoundNewExpression>()
            .SelectMany(creation => DescendantTypeReferences(creation.TypeReference))
            .Where(reference => reference.ResolvedTypeSymbolId == classOccurrence.SymbolId)
            .Where(reference => reference.Span.Length == 0
                || reference.Span.Start < 0
                || reference.Span.End > source.Length)
            .ToArray();
        Assert.Empty(spanlessNewTypes);
        var incompleteSpannedPositions = DescendantsAndSelf(state.Ast!)
            .Select(node => node switch
            {
                Calor.Compiler.Ast.OutputNode value when value.TypeName == "WidgetException"
                    => (Node: node.GetType().Name, Span: value.TypeNameSpan),
                Calor.Compiler.Ast.ClassDefinitionNode value when value.BaseClass == "WidgetException"
                    => (Node: node.GetType().Name, Span: value.BaseClassSpan ?? default),
                Calor.Compiler.Ast.ArrayCreationNode value when value.ElementType == "WidgetException"
                    => (Node: node.GetType().Name, Span: value.ElementTypeSpan),
                Calor.Compiler.Ast.ListCreationNode value when value.ElementType == "WidgetException"
                    => (Node: node.GetType().Name, Span: value.ElementTypeSpan),
                Calor.Compiler.Ast.TypeOperationNode value when value.TargetType == "WidgetException"
                    => (Node: node.GetType().Name, Span: value.TargetTypeSpan),
                Calor.Compiler.Ast.CatchClauseNode value when value.ExceptionType == "WidgetException"
                    => (Node: node.GetType().Name, Span: value.ExceptionTypeSpan ?? default),
                _ => default,
            })
            .Where(position => position.Node != null && position.Span.Length == 0)
            .ToArray();
        Assert.Empty(incompleteSpannedPositions);
        Assert.DoesNotContain(classOccurrence.SymbolId, typeIndex.IncompleteSymbolIds);
        Assert.True(workspace.CanRenameSymbol(classOccurrence!.SymbolId));
        var staticCall = Assert.IsType<Calor.Compiler.Binding.BoundCallExpression>(
            SymbolFinder.FindBoundCallAtOffset(
                state.BoundModule,
                source.IndexOf("WidgetException.Create", StringComparison.Ordinal)));
        Assert.Equal(classOccurrence.SymbolId, staticCall.ReceiverTypeSymbolId);

        var classEdit = await RenameAtAsync(
            workspace,
            uri,
            source,
            "WidgetException",
            "RenamedException");
        Assert.NotNull(classEdit);
        var renamedClass = ApplySingleDocumentEdit(source, classEdit!);
        Assert.DoesNotContain("WidgetException", renamedClass);
        Assert.Contains("RenamedException.Create()", renamedClass);
        Assert.Contains("catch RenamedException:ex", renamedClass);
        Assert.Contains("new RenamedException[1]", renamedClass);
        Assert.Contains("new List<RenamedException> {new RenamedException()}", renamedClass);
        Assert.Contains("(RenamedException)value", renamedClass);
        AssertRoslynClean(renamedClass);

        workspace.Update(uri, renamedClass, version: 2);
        var interfaceEdit = await RenameAtAsync(
            workspace,
            uri,
            renamedClass,
            "IWidget",
            "IRenamedWidget");
        Assert.NotNull(interfaceEdit);
        var renamedInterface = ApplySingleDocumentEdit(
            renamedClass,
            interfaceEdit!);
        Assert.Contains("interface IRenamedWidget", renamedInterface);
        Assert.Contains("implements IRenamedWidget", renamedInterface);
        AssertRoslynClean(renamedInterface);
    }

    [Fact]
    public async Task ConditionalAlternativeReferencesRefuseDefinitionReferencesAndRenameAsync()
    {
        const string source = """
            module Conditional
              class Worker
                pp FEATURE
                  func Pick () → int
                    !
                    return 1
                pp else
                  func Pick () → int
                    !
                    return 2
                pp FEATURE
                  field int:value
                pp else
                  field int:value
                func Run () → int
                  !
                  return Pick() + this.value
            """;
        var uri = DocumentUri.From("file:///conditional-refactor.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);
        var callOffset = source.LastIndexOf("Pick", StringComparison.Ordinal);
        var (line, column) = LspTestHarness.GetLineColumn(source, callOffset);

        var definition = await new DefinitionHandler(workspace).Handle(
            new DefinitionParams
            {
                TextDocument = new TextDocumentIdentifier(uri),
                Position = new Position(line - 1, column - 1),
            },
            CancellationToken.None);
        Assert.Null(definition);

        var references = await new ReferencesHandler(workspace).Handle(
            new ReferenceParams
            {
                TextDocument = new TextDocumentIdentifier(uri),
                Position = new Position(line - 1, column - 1),
                Context = new ReferenceContext { IncludeDeclaration = true },
            },
            CancellationToken.None);
        Assert.Null(references);

        Assert.Null(await RenameAtAsync(workspace, uri, source, "Pick() +", "Choose"));
        Assert.Null(await RenameAtAsync(workspace, uri, source, "Pick ()", "Choose"));
        Assert.Null(await RenameAtAsync(
            workspace, uri, source, "this.value", "renamed", cursorOffset: "this.".Length));
    }

    [Theory]
    [InlineData("if")]
    [InlineData("class")]
    [InlineData("return")]
    [InlineData("async")]
    public async Task RenameRejectsCalorAndCSharpReservedWordsAsync(string newName)
    {
        const string source = """
            module Keywords
              func Compute () → int
                !
                return 1
            """;
        var uri = DocumentUri.From("file:///rename-keyword.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);

        Assert.Null(await RenameAtAsync(workspace, uri, source, "Compute", newName));
    }

    [Fact]
    public async Task RenameRejectsDeclarationCollisionWithoutPartialEditsAsync()
    {
        const string source = """
            module Collisions
              func First () → int
                !
                return 1
              func Second () → int
                !
                return 2
              func Use () → int
                !
                return First()
            """;
        var uri = DocumentUri.From("file:///rename-collision.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);

        Assert.Null(await RenameAtAsync(workspace, uri, source, "First ()", "Second"));
    }

    [Fact]
    public async Task RenameAcrossDistinctModulesUsesProductionCrossModuleEmissionAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["models.calr"] = """
                    module Models Models
                      class Widget
                        field int:Value
                    """,
                ["services.calr"] = """
                    module Services
                      using Models
                      func Make () → Widget
                        !
                        return new Widget()
                    """,
                ["app.calr"] = """
                    module App
                      using Models
                      func Run () → Widget
                        !
                        return Make()
                    """,
            };
            foreach (var (fileName, source) in sources)
                File.WriteAllText(Path.Combine(root, fileName), source);

            var workspace = new WorkspaceState(root);
            var servicesPath = Path.Combine(root, "services.calr");
            var servicesUri = DocumentUri.FromFileSystemPath(servicesPath);
            workspace.GetOrCreate(
                servicesUri,
                sources["services.calr"],
                version: 3);

            var edit = await RenameAtAsync(
                workspace,
                servicesUri,
                sources["services.calr"],
                "Make ()",
                "Create");

            Assert.NotNull(edit);
            var documentEdits = Assert.IsType<Container<WorkspaceEditDocumentChange>>(
                    edit.DocumentChanges)
                .Select(change => Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit))
                .ToArray();
            Assert.Equal(2, documentEdits.Length);
            Assert.Equal(2, documentEdits.Sum(documentEdit => documentEdit.Edits.Count()));
            Assert.Contains(
                documentEdits,
                documentEdit => documentEdit.TextDocument.Uri == servicesUri
                    && documentEdit.TextDocument.Version == 3);
            Assert.Contains(
                documentEdits,
                documentEdit => documentEdit.TextDocument.Uri.ToUri().LocalPath
                    == Path.Combine(root, "app.calr"));

            var updated = sources.ToDictionary(
                pair => Path.Combine(root, pair.Key),
                pair => pair.Value,
                StringComparer.Ordinal);
            ApplyDocumentEdits(updated, documentEdits);
            var generated = AssertWorkspaceRoslynCleanWithProductionMap(updated);
            Assert.Contains(
                "return Create();",
                generated[Path.Combine(root, "app.calr")]);
            Assert.All(
                new[] { "services.calr", "app.calr" },
                fileName => Assert.Contains(
                    "public static partial class GlobalModule",
                    generated[Path.Combine(root, fileName)]));
            var namespaced = updated.ToDictionary(
                pair => pair.Key,
                pair => pair.Value
                    .Replace("module Services", "module Services Services", StringComparison.Ordinal)
                    .Replace("module App", "module App App", StringComparison.Ordinal),
                StringComparer.Ordinal);
            var namespacedGenerated = AssertWorkspaceRoslynCleanWithProductionMap(namespaced);
            Assert.Contains(
                "global::Services.ServicesModule.Create",
                namespacedGenerated[Path.Combine(root, "app.calr")]);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameAllowsSplitModuleLocalCallableWithUnrelatedBaselineErrorAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["definition.calr"] = """
                    module Split
                      class Worker partial
                        func Pick (int:value) → int
                          !
                          return value
                    """,
                ["use.calr"] = """
                    module Split
                      class Worker partial
                        func Run () → int
                          !
                          return Pick(1)
                    """,
                ["broken.calr"] = ConvertInteropSupport("""
                    public static class BrokenProbe
                    {
                        public static int Value => MissingValue;
                    }
                    """, "broken.cs"),
            };
            foreach (var (fileName, source) in sources)
                File.WriteAllText(Path.Combine(root, fileName), source);

            var baselineError = Assert.Single(GetRoslynErrors(sources["broken.calr"]));
            Assert.Equal("CS0103", baselineError.Id);
            Assert.Equal("MissingValue", (await baselineError.Location.SourceTree!.GetTextAsync())
                .ToString(baselineError.Location.SourceSpan));
            AssertWorkspaceRoslynCleanWithProductionMap(
                sources
                    .Where(pair => pair.Key != "broken.calr")
                    .ToDictionary(
                        pair => Path.Combine(root, pair.Key),
                        pair => pair.Value,
                        StringComparer.Ordinal));
            var combinedBaseline = Assert.Single(GetRoslynErrors(sources.Values.ToArray()));
            Assert.Equal(baselineError.Id, combinedBaseline.Id);
            Assert.Equal(baselineError.GetMessage(), combinedBaseline.GetMessage());
            var workspace = new WorkspaceState(root);
            var definitionPath = Path.Combine(root, "definition.calr");
            var definitionUri = DocumentUri.FromFileSystemPath(definitionPath);
            workspace.GetOrCreate(
                definitionUri,
                sources["definition.calr"],
                version: 1);

            var edit = await RenameAtAsync(
                workspace,
                definitionUri,
                sources["definition.calr"],
                "Pick (",
                "Choose");

            Assert.NotNull(edit);
            Assert.Equal(2, workspace.RenameValidationCompilationCount);
            var documentEdits = Assert.IsType<Container<WorkspaceEditDocumentChange>>(
                    edit.DocumentChanges)
                .Select(change => Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit))
                .ToArray();
            Assert.Equal(2, documentEdits.Length);
            Assert.DoesNotContain(
                documentEdits,
                documentEdit => documentEdit.TextDocument.Uri.ToUri().LocalPath
                    == Path.Combine(root, "broken.calr"));
            var updated = sources.ToDictionary(
                pair => Path.Combine(root, pair.Key),
                pair => pair.Value,
                StringComparer.Ordinal);
            foreach (var documentEdit in documentEdits)
            {
                var textEdit = Assert.Single(documentEdit.Edits);
                var original = updated[documentEdit.TextDocument.Uri.ToUri().LocalPath];
                var start = PositionConverter.ToOffset(textEdit.Range.Start, original);
                var end = PositionConverter.ToOffset(textEdit.Range.End, original);
                Assert.Equal("Pick", original[start..end]);
                Assert.Equal("Choose", textEdit.NewText);
            }
            ApplyDocumentEdits(updated, documentEdits);
            Assert.Equal(sources["broken.calr"], updated[Path.Combine(root, "broken.calr")]);
            var candidateError = Assert.Single(GetRoslynErrors(updated.Values.ToArray()));
            Assert.Equal(baselineError.Id, candidateError.Id);
            Assert.Equal(baselineError.GetMessage(), candidateError.GetMessage());
            Assert.Equal(baselineError.Location.SourceSpan, candidateError.Location.SourceSpan);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameRejectsNewCompilationErrorWhenAbsoluteCountIsUnchangedAsync()
    {
        var source = """
            module SwapErrors
              func Old () → int
                !
                return 1
            """;
        const string supportingPayload = """
            public static class Probe
            {
                public static int Existing() => GlobalModule.Old();
                public static int Missing() => GlobalModule.NewName();
            }
            """;
        var originalContext = CreateRoslynCompilation(source);
        Assert.DoesNotContain(originalContext.GetDiagnostics(),
            diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        // Keep the converter's whole-unit rescue intact, separate from the indexed Old declaration.
        var support = ConvertInteropSupport(
            supportingPayload, "probe.cs", originalContext.SyntaxTrees.ToArray());
        var candidate = source.Replace(
            "func Old ",
            "func NewName ",
            StringComparison.Ordinal);
        var baselineCompilation = CreateRoslynCompilation(source, support);
        var candidateCompilation = CreateRoslynCompilation(candidate, support);
        var baselineErrors = GetRoslynErrors(baselineCompilation);
        var candidateErrors = GetRoslynErrors(candidateCompilation);
        var baselineError = Assert.Single(baselineErrors);
        var candidateError = Assert.Single(candidateErrors);
        Assert.Equal("CS0117", baselineError.Id);
        Assert.Equal(baselineError.Id, candidateError.Id);
        Assert.Contains("GlobalModule", baselineError.GetMessage());
        Assert.Contains("GlobalModule", candidateError.GetMessage());
        Assert.Equal("NewName", (await baselineError.Location.SourceTree!.GetTextAsync())
            .ToString(baselineError.Location.SourceSpan));
        Assert.Equal("Old", (await candidateError.Location.SourceTree!.GetTextAsync())
            .ToString(candidateError.Location.SourceSpan));
        Assert.Equal(supportingPayload.IndexOf("NewName", StringComparison.Ordinal),
            baselineError.Location.SourceSpan.Start);
        Assert.Equal(supportingPayload.IndexOf("Old", StringComparison.Ordinal),
            candidateError.Location.SourceSpan.Start);
        Assert.Equal(supportingPayload, (await baselineError.Location.SourceTree.GetTextAsync()).ToString());
        Assert.Equal(supportingPayload, (await candidateError.Location.SourceTree.GetTextAsync()).ToString());
        var originalOwner = baselineCompilation.GetTypeByMetadataName("GlobalModule");
        var candidateOwner = candidateCompilation.GetTypeByMetadataName("GlobalModule");
        Assert.NotNull(originalOwner);
        Assert.NotNull(candidateOwner);
        Assert.True(originalOwner.ContainingNamespace.IsGlobalNamespace);
        Assert.True(candidateOwner.ContainingNamespace.IsGlobalNamespace);
        Assert.True(Assert.Single(originalOwner.GetMembers("Old").OfType<IMethodSymbol>()).IsStatic);
        Assert.True(Assert.Single(candidateOwner.GetMembers("NewName").OfType<IMethodSymbol>()).IsStatic);
        Assert.NotNull(baselineCompilation.GetTypeByMetadataName("Probe"));
        Assert.NotNull(candidateCompilation.GetTypeByMetadataName("Probe"));
        Assert.NotEqual(
            baselineError.Location.GetLineSpan().StartLinePosition.Line,
            candidateError.Location.GetLineSpan().StartLinePosition.Line);

        var uri = DocumentUri.From("file:///rename-error-identity.calr");
        var workspace = new WorkspaceState();
        var document = workspace.GetOrCreate(uri, source);
        var supportUri = DocumentUri.From("file:///rename-error-support.calr");
        var supportingDocument = workspace.GetOrCreate(supportUri, support);
        var originalSnapshot = document.Snapshot;
        var supportSnapshot = supportingDocument.Snapshot;
        var target = workspace.ResolveOccurrence(uri, source.IndexOf("Old ()", StringComparison.Ordinal));
        Assert.NotNull(target);
        var occurrence = Assert.Single(workspace.FindSymbolOccurrences(
            target.SymbolId, includeDeclaration: true));
        Assert.Equal(SymbolOccurrenceKind.Definition, occurrence.Kind);
        Assert.Equal(uri.ToString(), occurrence.Doc.Uri.AbsoluteUri);
        Assert.Equal("Old", source[occurrence.Span.Start..occurrence.Span.End]);
        Assert.Equal(candidate, source[..occurrence.Span.Start] + "NewName" + source[occurrence.Span.End..]);

        Assert.Null(await RenameAtAsync(
            workspace,
            uri,
            source,
            "Old ()",
            "NewName"));
        Assert.Equal(2, workspace.RenameValidationCompilationCount);
        Assert.Equal(source, document.Source);
        Assert.Equal(support, supportingDocument.Source);
        Assert.Equal(originalSnapshot.Version, document.Version);
        Assert.Equal(supportSnapshot.Version, supportingDocument.Version);
    }

    [Fact]
    public async Task RenameRejectsFieldToParameterCaptureThatStillCompilesAsync()
    {
        const string source = """
            module Capture
              class Box
                field int:stored private
                func Read (int:value) → int
                  !
                  return stored
            """;
        var candidate = source
            .Replace("stored private", "value private", StringComparison.Ordinal)
            .Replace("return stored", "return value", StringComparison.Ordinal);
        AssertRoslynClean(candidate);
        var uri = DocumentUri.From("file:///field-to-parameter-capture.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);

        Assert.Null(await RenameAtAsync(
            workspace,
            uri,
            source,
            "stored private",
            "value"));
    }

    [Fact]
    public async Task RenameRejectsParameterToFieldCaptureThatStillCompilesAsync()
    {
        const string source = """
            module Capture
              class Box
                field int:value private
                func Read (int:input) → int
                  !
                  return input + value
            """;
        var candidate = source
            .Replace("int:input", "int:value", StringComparison.Ordinal)
            .Replace("input + value", "value + value", StringComparison.Ordinal);
        AssertRoslynClean(candidate);
        var uri = DocumentUri.From("file:///parameter-to-field-capture.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);

        Assert.Null(await RenameAtAsync(
            workspace,
            uri,
            source,
            "input)",
            "value"));
    }

    [Fact]
    public async Task RenameRejectsFieldLocalCaptureInBothDirectionsAsync()
    {
        const string fieldToLocal = """
            module Capture
              class Box
                field int:stored private
                func Read () → int
                  !
                  let int:value = 2
                  return stored + value
            """;
        var fieldToLocalCandidate = fieldToLocal
            .Replace("stored private", "value private", StringComparison.Ordinal)
            .Replace("stored + value", "value + value", StringComparison.Ordinal);
        AssertRoslynClean(fieldToLocalCandidate);
        var fieldUri = DocumentUri.From("file:///field-to-local-capture.calr");
        var fieldWorkspace = new WorkspaceState();
        fieldWorkspace.GetOrCreate(fieldUri, fieldToLocal);
        Assert.Null(await RenameAtAsync(
            fieldWorkspace,
            fieldUri,
            fieldToLocal,
            "stored private",
            "value"));

        const string localToField = """
            module Capture
              class Box
                field int:value private
                func Read () → int
                  !
                  let int:input = 2
                  return input + value
            """;
        var localToFieldCandidate = localToField
            .Replace("int:input", "int:value", StringComparison.Ordinal)
            .Replace("input + value", "value + value", StringComparison.Ordinal);
        AssertRoslynClean(localToFieldCandidate);
        var localUri = DocumentUri.From("file:///local-to-field-capture.calr");
        var localWorkspace = new WorkspaceState();
        localWorkspace.GetOrCreate(localUri, localToField);
        Assert.Null(await RenameAtAsync(
            localWorkspace,
            localUri,
            localToField,
            "input =",
            "value"));
    }

    [Fact]
    public async Task RenameAllowsExplicitFieldAccessToShadowParameterSafelyAsync()
    {
        const string source = """
            module Capture
              class Box
                field int:stored private
                func Read (int:value) → int
                  !
                  return this.stored + value
            """;
        var uri = DocumentUri.From("file:///shadow-safe-field-rename.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);

        var edit = await RenameAtAsync(
            workspace,
            uri,
            source,
            "stored private",
            "value");

        Assert.NotNull(edit);
        var candidate = ApplySingleDocumentEdit(source, edit!);
        Assert.Contains("field int:value private", candidate);
        Assert.Contains("this.value", candidate);
        AssertRoslynClean(candidate);
    }

    [Fact]
    public async Task UnrelatedPreprocessorSymbolsDoNotExpandRenameValidationAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var source = CreatePreprocessorRenameSource(
                "RenameTarget",
                preprocessorSymbolCount: 0);
            var unrelated = CreatePreprocessorRenameSource(
                "UnrelatedFlags",
                preprocessorSymbolCount: 8,
                includeRenameTarget: false);
            unrelated += "\n" + CreateRawMember("""
                public static class IdentifierTextOnly
                {
                    public const string Value = "Compute Calculate";
                    // Compute Calculate
                }
                """);
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, source);
            File.WriteAllText(Path.Combine(root, "unrelated.calr"), unrelated);
            var unrelatedState = LspTestHarness.CreateDocument(unrelated);
            Assert.Equal(
                8,
                new CSharpEmitter().Emit(unrelatedState.Ast!)
                    .Split("#if FLAG_", StringSplitOptions.None)
                    .Length - 1);

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, source, version: 1);
            var targetOffset = source.IndexOf("Compute ()", StringComparison.Ordinal);
            Assert.NotNull(workspace.ResolveOccurrence(uri, targetOffset));
            workspace.RefreshClosedDocuments();
            var target = workspace.ResolveOccurrence(uri, targetOffset);
            Assert.NotNull(target);
            Assert.True(workspace.CanRenameSymbol(target!.SymbolId));
            var targetOccurrences = workspace.FindSymbolOccurrences(
                target.SymbolId,
                includeDeclaration: true);
            Assert.Equal(2, targetOccurrences.Count);
            Assert.DoesNotContain(
                targetOccurrences,
                occurrence => occurrence.IsSplitDeclaration);
            Assert.True(workspace.AreOccurrenceSnapshotsCurrent(targetOccurrences));
            var before = workspace.RenameValidationCompilationCount;

            var edit = await RenameAtAsync(
                workspace,
                uri,
                source,
                "Compute ()",
                "Calculate");

            Assert.NotNull(edit);
            Assert.Equal(
                2,
                workspace.RenameValidationCompilationCount - before);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameRejectsMethodCollisionInUnchangedPreprocessorFileAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string target = """
                module ConditionalCollision
                  class Worker partial
                    func Compute () → int
                      !
                      return 1
                """;
            const string conditional = """
                module ConditionalCollision
                  class Worker partial
                    pp COLLIDING_METHOD
                      func Calculate () → int
                        !
                        return 2
                """;
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, target);
            File.WriteAllText(Path.Combine(root, "conditional.calr"), conditional);

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, target);
            var before = workspace.RenameValidationCompilationCount;

            Assert.Null(await RenameAtAsync(
                workspace,
                uri,
                target,
                "Compute ()",
                "Calculate"));
            Assert.Equal(
                4,
                workspace.RenameValidationCompilationCount - before);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameRejectsFieldCollisionInUnchangedPreprocessorFileAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string target = """
                module ConditionalCollision
                  class Worker partial
                    field int:stored
                """;
            const string conditional = """
                module ConditionalCollision
                  class Worker partial
                    pp COLLIDING_FIELD
                      field int:value
                """;
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, target);
            File.WriteAllText(Path.Combine(root, "conditional.calr"), conditional);

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, target);
            var before = workspace.RenameValidationCompilationCount;

            Assert.Null(await RenameAtAsync(
                workspace,
                uri,
                target,
                "stored",
                "value"));
            Assert.Equal(
                4,
                workspace.RenameValidationCompilationCount - before);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameRejectsGuardedRawCSharpStaleReferenceInUnchangedFileAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string target = """
                module RawGuard
                  func Compute () → int
                    !
                    return 1
                """;
            var guardedReference = "module RawGuard\n" + CreateRawMember("""
                public static class RawProbe
                {
                #if PRIMARY_RAW
                    public static int ReadPrimary() => 0;
                #elif RAW_REFERENCE
                    public static int Read() => GlobalModule.Compute();
                #endif
                }
                """);
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, target);
            File.WriteAllText(Path.Combine(root, "guarded-reference.calr"), guardedReference);
            var guardedState = LspTestHarness.CreateDocument(guardedReference);
            Assert.Contains(
                "#elif RAW_REFERENCE",
                new CSharpEmitter().Emit(guardedState.Ast!));

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, target);
            var before = workspace.RenameValidationCompilationCount;

            Assert.Null(await RenameAtAsync(
                workspace,
                uri,
                target,
                "Compute ()",
                "Calculate"));
            Assert.Equal(
                6,
                workspace.RenameValidationCompilationCount - before);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("#if(PARENTHESIZED_RAW)")]
    [InlineData("#if\tTAB_RAW")]
    public async Task RenameRejectsRawCSharpStaleReferenceWithFlexibleDirectiveSpacingAsync(
        string directive)
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string target = """
                module RawSpacing
                  func Compute () → int
                    !
                    return 1
                """;
            var guardedReference = "module RawSpacing\n" + CreateRawMember($$$"""
                public static class RawProbe
                {
                {{{directive}}}
                    public static int Read() => GlobalModule.Compute();
                #endif
                }
                """);
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, target);
            File.WriteAllText(Path.Combine(root, "guarded-reference.calr"), guardedReference);
            var emitted = new CSharpEmitter().Emit(
                LspTestHarness.CreateDocument(guardedReference).Ast!);
            Assert.Contains(directive, emitted);

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, target);
            var before = workspace.RenameValidationCompilationCount;

            Assert.Null(await RenameAtAsync(
                workspace,
                uri,
                target,
                "Compute ()",
                "Calculate"));
            Assert.Equal(
                4,
                workspace.RenameValidationCompilationCount - before);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameRejectsRawCSharpStaleReferenceInNestedDisabledCompoundConditionAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string target = """
                module RawCompound
                  func Compute () → int
                    !
                    return 1
                """;
            var guardedReference = "module RawCompound\n" + CreateRawMember("""
                public static class RawProbe
                {
                #if OUTER_RAW
                #if PRIMARY_RAW
                    public static int ReadPrimary() => 0;
                #elif INNER_RAW && SECONDARY_RAW
                    public static int Read() => GlobalModule.Compute();
                #endif
                #endif
                }
                """);
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, target);
            File.WriteAllText(Path.Combine(root, "guarded-reference.calr"), guardedReference);
            var emitted = new CSharpEmitter().Emit(
                LspTestHarness.CreateDocument(guardedReference).Ast!);
            Assert.Contains("#if OUTER_RAW", emitted);
            Assert.Contains("#elif INNER_RAW && SECONDARY_RAW", emitted);

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, target);
            var before = workspace.RenameValidationCompilationCount;

            Assert.Null(await RenameAtAsync(
                workspace,
                uri,
                target,
                "Compute ()",
                "Calculate"));
            Assert.Equal(
                24,
                workspace.RenameValidationCompilationCount - before);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShorteningRenameNearEndOfFileIsIndependentOfTrailingContextAsync(
        bool includeTrailingContext)
    {
        var source = """
            module ListOps
              func Sum (int:a, int:b) → int
                !
                return a + b
              func Count (int:n) → int
                !
                return n
              func FirstOrDefault (int:value, int:defaultVal, bool:hasElements) → int
                !
                if hasElements
                  return value
                else
                  return defaultVal
              func Use () → int
                !
                return FirstOrDefault(1, 0, true)
            """;
        if (includeTrailingContext)
        {
            source += """

                  func TrailingContext () → int
                    !
                    return 0
                """;
        }

        var uri = DocumentUri.From("file:///list-ops-shortening-rename.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);

        var edit = await RenameAtAsync(
            workspace,
            uri,
            source,
            "FirstOrDefault (",
            "First");

        Assert.NotNull(edit);
        var candidate = ApplySingleDocumentEdit(source, edit!);
        Assert.DoesNotContain("FirstOrDefault", candidate);
        Assert.Equal(2, candidate.Split("First", StringSplitOptions.None).Length - 1);
        AssertRoslynClean(candidate);
    }

    [Fact]
    public async Task RenameAllowsNonCollidingMembersInUnchangedPreprocessorFileAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string target = """
                module ConditionalControl
                  class Worker partial
                    func Compute () → int
                      !
                      return 1
                    field int:stored
                """;
            const string conditional = """
                module ConditionalControl
                  class Worker partial
                    pp UNRELATED_MEMBERS
                      func OtherMethod () → int
                        !
                        return 2
                      field int:otherField
                """;
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, target);
            File.WriteAllText(Path.Combine(root, "conditional.calr"), conditional);

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, target);
            var before = workspace.RenameValidationCompilationCount;

            Assert.NotNull(await RenameAtAsync(
                workspace,
                uri,
                target,
                "Compute ()",
                "Calculate"));
            Assert.Equal(
                2,
                workspace.RenameValidationCompilationCount - before);

            before = workspace.RenameValidationCompilationCount;
            Assert.NotNull(await RenameAtAsync(
                workspace,
                uri,
                target,
                "stored",
                "value"));
            Assert.Equal(
                2,
                workspace.RenameValidationCompilationCount - before);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameFailsClosedWhenRelevantConfigurationBudgetIsExceededAsync()
    {
        var source = CreatePreprocessorRenameSource(
            "TooManyFlags",
            preprocessorSymbolCount: 6);
        var uri = DocumentUri.From("file:///rename-too-many-flags.calr");
        var workspace = new WorkspaceState();
        workspace.GetOrCreate(uri, source);
        var before = workspace.RenameValidationCompilationCount;

        Assert.Null(await RenameAtAsync(
            workspace,
            uri,
            source,
            "Compute ()",
            "Calculate"));
        Assert.Equal(
            before,
            workspace.RenameValidationCompilationCount);
    }

    [Fact]
    public async Task RenameFailsClosedWhenAffectedUnchangedFileExceedsCombinedBudgetAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var target = CreatePreprocessorRenameSource(
                "CombinedBudget",
                preprocessorSymbolCount: 3);
            const string conditional = """
                module CombinedBudget
                  class OtherFlags
                    pp OTHER_FLAG_0
                      field int:Calculate
                    pp OTHER_FLAG_1
                      field int:Field1
                    pp OTHER_FLAG_2
                      field int:Field2
                """;
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, target);
            File.WriteAllText(Path.Combine(root, "conditional.calr"), conditional);

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, target);
            var before = workspace.RenameValidationCompilationCount;

            Assert.Null(await RenameAtAsync(
                workspace,
                uri,
                target,
                "Compute ()",
                "Calculate"));
            Assert.Equal(
                before,
                workspace.RenameValidationCompilationCount);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RenameValidationHonorsCancellationDuringCompilationAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var source = CreatePreprocessorRenameSource(
                "Cancellation",
                preprocessorSymbolCount: 5);
            var targetPath = Path.Combine(root, "target.calr");
            File.WriteAllText(targetPath, source);
            for (var index = 0; index < 20; index++)
            {
                File.WriteAllText(
                    Path.Combine(root, $"unrelated-{index}.calr"),
                    $$"""
                    module Unrelated{{index}}
                      class Type{{index}}
                        field int:Value
                    """);
            }

            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(targetPath);
            workspace.GetOrCreate(uri, source);
            var before = workspace.RenameValidationCompilationCount;
            using var cancellation = new CancellationTokenSource();

            var rename = RenameAtAsync(
                workspace,
                uri,
                source,
                "Compute ()",
                "Calculate",
                cancellation.Token);
            Assert.True(SpinWait.SpinUntil(
                () => workspace.RenameValidationCompilationCount > before
                    || rename.IsCompleted,
                TimeSpan.FromSeconds(5)));
            Assert.False(rename.IsCompleted);
            await cancellation.CancelAsync();

            try
            {
                await rename;
                Assert.Fail("Rename validation should have observed cancellation.");
            }
            catch (OperationCanceledException)
            {
            }
            Assert.True(workspace.RenameValidationCompilationCount > before);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TypeRenameRefusesWhenSemanticCompletenessSignalFindsSpanlessConstraintAsync()
    {
        const string source = """
            module IncompleteTypeSpan
              class Widget
                field int:Value
              func Use<T> (T:value) → T
                !
                where T : Widget
                return value
            """;
        var uri = DocumentUri.From("file:///rename-incomplete-type.calr");
        var workspace = new WorkspaceState();
        var state = workspace.GetOrCreate(uri, source);
        Assert.False(state.Diagnostics.HasErrors);

        var offset = source.IndexOf("Widget", StringComparison.Ordinal);
        var occurrence = workspace.ResolveOccurrence(uri, offset);
        Assert.NotNull(occurrence);
        Assert.False(workspace.CanRenameSymbol(occurrence!.SymbolId));
        Assert.Null(await RenameAtAsync(workspace, uri, source, "Widget", "RenamedWidget"));
    }

    [Fact]
    public void CachedProjectCallResolutionDoesNotRereadWorkspaceFiles()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            const string definitions = """
                module Definitions
                  func Pick (int:value) → int
                    !
                    return value
                """;
            const string use = """
                module Use
                  func Run () → int
                    !
                    return Pick(1)
                """;
            File.WriteAllText(Path.Combine(root, "definitions.calr"), definitions);
            var usePath = Path.Combine(root, "use.calr");
            File.WriteAllText(usePath, use);
            var workspace = new WorkspaceState(root);
            var state = workspace.GetOrCreate(
                DocumentUri.FromFileSystemPath(usePath),
                use,
                version: 1);
            var call = SymbolFinder.FindBoundCallAtOffset(
                state.BoundModule,
                use.IndexOf("Pick", StringComparison.Ordinal));
            var reads = workspace.WorkspaceFileReadCount;

            for (var iteration = 0; iteration < 10; iteration++)
                Assert.NotNull(workspace.ResolveProjectCall(state, state.Snapshot, call).Symbol);

            Assert.Equal(reads, workspace.WorkspaceFileReadCount);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(
        "module First\n  class Worker partial\n    field int:Left",
        "module Second\n  class Worker partial\n    field int:Right", true)]
    [InlineData(
        "module First Shared\n  class Worker partial\n    field int:Left",
        "module Second Shared\n  class Worker partial\n    field int:Right", true)]
    [InlineData(
        "module Same Left\n  class Worker partial\n    field int:Left",
        "module Same Right\n  class Worker partial\n    field int:Right", false)]
    [InlineData(
        "module Same\n  class Worker<T> partial\n    field int:Left",
        "module Same\n  class Worker<T,U> partial\n    field int:Right", false)]
    [InlineData(
        "module Same\n  class OwnerA\n    class Worker partial\n      field int:Left",
        "module Same\n  class OwnerB\n    class Worker partial\n      field int:Right", false)]
    [InlineData(
        "module Same\n  class Owner<T>\n    class Worker partial\n      field int:Left",
        "module Same\n  class Owner<T,U>\n    class Worker partial\n      field int:Right", false)]
    public async Task PartialTypeSplitProtectionUsesActualQualifiedIdentityAsync(
        string first, string second, bool splitType)
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var firstPath = Path.Combine(root, "first.calr");
            var secondPath = Path.Combine(root, "second.calr");
            File.WriteAllText(firstPath, first);
            File.WriteAllText(secondPath, second);
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [firstPath] = first,
                [secondPath] = second,
            };
            AssertWorkspaceRoslynCleanWithProductionMap(sources);
            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(firstPath);
            var state = workspace.GetOrCreate(uri, first, version: 1);
            Assert.False(state.Diagnostics.HasErrors, string.Join("\n", state.Diagnostics));
            var symbol = Assert.Single(state.BoundModule!.SymbolsById.Values
                .OfType<Calor.Compiler.Binding.TypeSymbol>().Where(symbol => symbol.Name == "Worker"));
            workspace.RefreshClosedDocuments();
            Assert.Equal(splitType, workspace.FindSymbolOccurrences(symbol.Id, includeDeclaration: true)
                .Any(occurrence => occurrence.IsSplitDeclaration));
            var edit = await RenameAtAsync(workspace, uri, first, "Worker", "Renamed");
            Assert.Equal(first, File.ReadAllText(firstPath));
            Assert.Equal(second, File.ReadAllText(secondPath));
            Assert.NotNull(edit);
            if (splitType)
            {
                // One identity across files: both parts are edited, and only the old name.
                var documentEdits = edit!.DocumentChanges!.Select(change => change.TextDocumentEdit!).ToArray();
                Assert.Equal(
                    new[] { firstPath, secondPath }.Order(StringComparer.Ordinal),
                    documentEdits.Select(change => change.TextDocument.Uri.GetFileSystemPath()).Order(StringComparer.Ordinal));
                Assert.All(documentEdits, change => Assert.All(change.Edits, textEdit =>
                {
                    var path = change.TextDocument.Uri.GetFileSystemPath();
                    Assert.Equal("Worker", TextAt(sources[path], textEdit.Range));
                    Assert.Equal("Renamed", textEdit.NewText);
                }));
                ApplyDocumentEdits(sources, documentEdits);
                var metadataPrefix = first.StartsWith("module First Shared", StringComparison.Ordinal) ? "Shared." : "";
                AssertWorkspaceRoslynCleanWithProductionMap(sources, compilation =>
                {
                    Assert.NotNull(compilation.GetTypeByMetadataName(metadataPrefix + "Renamed"));
                    Assert.Null(compilation.GetTypeByMetadataName(metadataPrefix + "Worker"));
                });
                return;
            }
            var documentEdit = Assert.Single(edit!.DocumentChanges!).TextDocumentEdit!;
            Assert.Equal(uri, documentEdit.TextDocument.Uri);
            var textEdit = Assert.Single(documentEdit.Edits);
            Assert.Equal("Worker", TextAt(first, textEdit.Range));
            Assert.Equal("Renamed", textEdit.NewText);
            sources[firstPath] = ApplySingleDocumentEdit(first, edit);
            AssertWorkspaceRoslynCleanWithProductionMap(sources);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SplitTypeRenameEditsEveryPartAndThirdFileTypeUsesAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Path.Combine(root, "first.calr")] = "module First\n  class Worker partial\n    field int:Left\n",
                [Path.Combine(root, "second.calr")] = "module Second\n  class Worker partial\n    field int:Right\n",
                [Path.Combine(root, "use.calr")] = """
                    module Use
                      func Take (Worker:value) → int
                        !
                        return 1
                      func Make () → int
                        !
                        return Take(new Worker())
                    """,
            };
            foreach (var (path, source) in sources)
                File.WriteAllText(path, source);
            AssertWorkspaceRoslynCleanWithProductionMap(sources);
            var usePath = Path.Combine(root, "use.calr");
            var workspace = new WorkspaceState(root);
            var useUri = DocumentUri.FromFileSystemPath(usePath);
            workspace.GetOrCreate(useUri, sources[usePath], version: 1);
            workspace.RefreshClosedDocuments();

            // Renaming from a use site in the third file reaches the whole group.
            var edit = await RenameAtAsync(workspace, useUri, sources[usePath], "Worker:value", "Employee");

            Assert.NotNull(edit);
            var documentEdits = edit!.DocumentChanges!.Select(change => change.TextDocumentEdit!).ToArray();
            Assert.Equal(3, documentEdits.Length);
            var useEdit = Assert.Single(documentEdits, change => change.TextDocument.Uri == useUri);
            Assert.Equal(2, useEdit.Edits.Count());
            Assert.All(documentEdits, change => Assert.All(change.Edits, textEdit =>
                Assert.Equal("Worker", TextAt(sources[change.TextDocument.Uri.GetFileSystemPath()], textEdit.Range))));
            ApplyDocumentEdits(sources, documentEdits);
            Assert.Contains("func Take (Employee:value)", sources[usePath]);
            Assert.Contains("new Employee()", sources[usePath]);
            Assert.DoesNotContain("Worker", string.Concat(sources.Values));
            AssertWorkspaceRoslynCleanWithProductionMap(sources, compilation =>
            {
                Assert.NotNull(compilation.GetTypeByMetadataName("Employee"));
                Assert.Null(compilation.GetTypeByMetadataName("Worker"));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SplitTypeRenameKeepsEveryPartSidecarIdentityAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Path.Combine(root, "first.calr")] =
                    "module First\n  class Worker partial\n    func Echo (Worker:value) → Worker\n      !\n      return value\n",
                [Path.Combine(root, "second.calr")] =
                    "module Second\n  class Worker partial\n    func Count () → int\n      !\n      return 2\n",
            };
            foreach (var (path, source) in sources)
                File.WriteAllText(path, source);
            var store = new Calor.Compiler.Ids.DeclarationIdentityStore(root);
            var before = store.Sync(sources.Keys);
            var originalSidecar = File.ReadAllText(store.SidecarPath);
            var firstPath = Path.Combine(root, "first.calr");
            var uri = DocumentUri.FromFileSystemPath(firstPath);
            var workspace = new WorkspaceState(root);
            workspace.GetOrCreate(uri, sources[firstPath], version: 1);
            workspace.RefreshClosedDocuments();

            var edit = await RenameAtAsync(workspace, uri, sources[firstPath], "Worker partial", "Employee",
                supportsTransactionalEdits: true);

            Assert.NotNull(edit);
            var documentEdits = edit!.DocumentChanges!.Select(change => change.TextDocumentEdit!).ToArray();
            var sidecarEdit = Assert.Single(documentEdits, change =>
                change.TextDocument.Uri.GetFileSystemPath() == store.SidecarPath);
            Assert.Equal(originalSidecar, File.ReadAllText(store.SidecarPath));
            ApplyDocumentEdits(sources, documentEdits.Where(change => change != sidecarEdit));
            foreach (var (path, source) in sources)
                File.WriteAllText(path, source);
            File.WriteAllText(store.SidecarPath, Assert.Single(sidecarEdit.Edits).NewText);

            var after = store.Sync();
            string IdOf(Calor.Compiler.Ids.DeclarationIdentityStore.State state, string file, string name) =>
                state.Declarations.Single(d => d.File == file && d.Name == name).Id;
            Assert.Equal(IdOf(before, "first.calr", "Worker"), IdOf(after, "first.calr", "Employee"));
            Assert.Equal(IdOf(before, "second.calr", "Worker"), IdOf(after, "second.calr", "Employee"));
            Assert.Equal(IdOf(before, "first.calr", "Echo"), IdOf(after, "first.calr", "Echo"));
            Assert.Equal(IdOf(before, "second.calr", "Count"), IdOf(after, "second.calr", "Count"));
            Assert.DoesNotContain(after.Declarations, d => d.Name == "Worker");
            AssertWorkspaceRoslynCleanWithProductionMap(sources, compilation =>
                Assert.NotNull(compilation.GetTypeByMetadataName("Employee")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileLabelRenamePreservesSidecarIdentityNamespaceAndClrOwnersAsync(bool importedNamespace)
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var label = importedNamespace ? "Shared" : "Same";
            var source = importedNamespace
                ? "module Shared Shared\n  class LeftType\n    field int:Value\n"
                : "module Same\n  class Worker partial\n    field int:Left\n";
            var other = importedNamespace
                ? "module Other\n  using Shared\n  class RightType\n    field LeftType:Value\n"
                : "module Same\n  class Worker partial\n    field int:Right\n";
            var file = Path.Combine(root, "target.calr");
            var otherFile = Path.Combine(root, "other.calr");
            File.WriteAllText(file, source);
            File.WriteAllText(otherFile, other);
            var store = new Calor.Compiler.Ids.DeclarationIdentityStore(root);
            var before = store.Sync([file, otherFile]);
            var originalSidecar = File.ReadAllText(store.SidecarPath);
            var expected = before.Declarations.Single(declaration =>
                declaration.File == "target.calr" && declaration.Name == label).Id;
            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(file);
            workspace.GetOrCreate(uri, source, version: 7);
            var originalSymbol = workspace.ResolveOccurrence(uri, source.IndexOf(label, StringComparison.Ordinal))!.SymbolId;
            var edit = await RenameAtAsync(workspace, uri, source, label, "Renamed",
                supportsTransactionalEdits: true);
            Assert.NotNull(edit);
            Assert.Equal(source, File.ReadAllText(file));
            Assert.Equal(other, File.ReadAllText(otherFile));
            Assert.Equal(originalSidecar, File.ReadAllText(store.SidecarPath));
            var changes = edit!.DocumentChanges!.ToArray();
            Assert.Equal(2, changes.Length);
            var sourceChange = Assert.Single(changes.Where(change =>
                change.TextDocumentEdit is { } documentEdit && documentEdit.TextDocument.Uri == uri));
            Assert.Equal(7, sourceChange.TextDocumentEdit!.TextDocument.Version);
            var tokenEdit = Assert.Single(sourceChange.TextDocumentEdit.Edits);
            Assert.Equal(label, TextAt(source, tokenEdit.Range));
            var updated = ApplySingleDocumentEdit(source, new WorkspaceEdit
            {
                DocumentChanges = new Container<WorkspaceEditDocumentChange>(sourceChange)
            });
            var sidecarChange = Assert.Single(changes.Where(change =>
                change.TextDocumentEdit?.TextDocument.Uri.GetFileSystemPath() == store.SidecarPath)).TextDocumentEdit!;
            File.WriteAllText(file, updated);
            File.WriteAllText(store.SidecarPath, Assert.Single(sidecarChange.Edits).NewText);
            var after = store.Sync();
            Assert.Equal(before.Declarations.Select(declaration => declaration.Id).Order(StringComparer.Ordinal),
                after.Declarations.Select(declaration => declaration.Id).Order(StringComparer.Ordinal));
            foreach (var declaration in before.Declarations)
            {
                var retained = after.Declarations.Single(candidate => candidate.Id == declaration.Id);
                Assert.Equal(declaration.Kind, retained.Kind);
                Assert.Equal(declaration.File, retained.File);
                Assert.Equal(declaration.Container, retained.Container);
                Assert.Equal(declaration.Id == expected ? "Renamed" : declaration.Name, retained.Name);
            }
            Assert.Equal(other, File.ReadAllText(otherFile));
            Assert.DoesNotContain(expected, updated);
            var reloaded = new WorkspaceState(root);
            reloaded.GetOrCreate(uri, updated, version: 8);
            Assert.Equal(originalSymbol, reloaded.ResolveOccurrence(uri,
                updated.IndexOf("Renamed", StringComparison.Ordinal))!.SymbolId);
            AssertWorkspaceRoslynCleanWithProductionMap(
                new Dictionary<string, string> { [file] = updated, [otherFile] = other },
                compilation =>
                {
                    Assert.NotNull(compilation.GetTypeByMetadataName(importedNamespace ? "Shared.LeftType" : "Worker"));
                    Assert.Null(compilation.GetTypeByMetadataName("Renamed.LeftType"));
                    Assert.Null(compilation.GetTypeByMetadataName("Renamed.Worker"));
                });
            if (importedNamespace)
            {
                Assert.Contains("module Renamed Shared", updated);
                Assert.Contains("using Shared", other);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("Shared.Tools", false)]
    [InlineData("", true)]
    [InlineData("Shared.Tools", true)]
    public void FileLabelsDoNotPartitionPartialInheritanceDiagnostics(string namespaceName, bool nested)
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var header = $"module Same{(namespaceName.Length == 0 ? "" : $" {namespaceName}")}\n";
            if (nested)
                header += "  class Outer<T> partial\n";
            var indent = nested ? "    " : "  ";
            var sources = new[]
            {
                $"{header}{indent}class A extends B",
                $"{header}{indent}class B partial extends A\n{indent}  field int:Left",
                $"{header}{indent}class B partial extends A\n{indent}  field int:Right",
            };
            for (var index = 0; index < sources.Length; index++)
                File.WriteAllText(Path.Combine(root, $"{index}.calr"), sources[index]);
            var workspace = new WorkspaceState(root);
            var uri = DocumentUri.FromFileSystemPath(Path.Combine(root, "0.calr"));
            workspace.GetOrCreate(uri, sources[0], version: 1);
            var before = Cycles(workspace.CaptureSnapshot(refreshClosedDocuments: true));
            Assert.Equal(3, before.Length);
            File.WriteAllText(Path.Combine(root, "2.calr"),
                sources[2].Replace("module Same", "module Other", StringComparison.Ordinal));
            var after = workspace.CaptureSnapshot(refreshClosedDocuments: true);
            Assert.Contains(after.Documents, document => document.Analysis.Source.StartsWith("module Other", StringComparison.Ordinal));
            Assert.Equal(before, Cycles(after));

            string[] Cycles(WorkspaceIndexSnapshot snapshot)
                => snapshot.Documents.SelectMany(document => workspace.GetDiagnostics(snapshot, document)
                        .Where(diagnostic => diagnostic.Code == Calor.Compiler.Diagnostics.DiagnosticCode.InheritanceCycle)
                        .Select(diagnostic => $"{document.Document.Uri}:{diagnostic.Message}"))
                    .Order(StringComparer.Ordinal).ToArray();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ActualNamespacesKeepSameNamedInheritanceCyclesSeparate()
    {
        var workspace = new WorkspaceState();
        foreach (var namespaceName in new[] { "Left", "Right" })
        {
            foreach (var (name, baseName) in new[] { ("A", "B"), ("B", "A") })
            {
                workspace.GetOrCreate(DocumentUri.From($"file:///{namespaceName}-{name}.calr"),
                    $"module Same {namespaceName}\n  class {name} extends {baseName}");
            }
        }

        var snapshot = workspace.CaptureSnapshot();
        Assert.Equal(4, snapshot.Documents.Length);
        foreach (var document in snapshot.Documents)
        {
            var diagnostic = Assert.Single(workspace.GetDiagnostics(snapshot, document)
                .Where(diagnostic => diagnostic.Code == Calor.Compiler.Diagnostics.DiagnosticCode.InheritanceCycle));
            Assert.Equal("Inheritance cycle detected: A -> B -> A.", diagnostic.Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossNamespaceInheritanceUsesNamespacesNotFileLabels(bool imports)
    {
        var workspace = new WorkspaceState();
        var aBase = imports ? "B" : "Right.B";
        var bBase = imports ? "A" : "Left.A";
        var aImport = imports ? "  using Right\n" : "";
        var bImport = imports ? "  using Left\n" : "";
        workspace.GetOrCreate(DocumentUri.From("file:///left-a.calr"),
            $"module Same Left\n{aImport}  class A extends {aBase}");
        workspace.GetOrCreate(DocumentUri.From("file:///right-b.calr"),
            $"module Same Right\n{bImport}  class B extends {bBase}");

        var snapshot = workspace.CaptureSnapshot();
        Assert.Equal(2, snapshot.Documents.Length);
        foreach (var document in snapshot.Documents)
        {
            var diagnostic = Assert.Single(workspace.GetDiagnostics(snapshot, document)
                .Where(diagnostic => diagnostic.Code == Calor.Compiler.Diagnostics.DiagnosticCode.InheritanceCycle));
            Assert.Equal("Inheritance cycle detected: A -> B -> A.", diagnostic.Message);
        }
    }

    private static async Task<WorkspaceEdit?> RenameAtAsync(
        WorkspaceState workspace,
        DocumentUri uri,
        string source,
        string cursorText,
        string newName,
        CancellationToken cancellationToken = default,
        bool supportsTransactionalEdits = false,
        int cursorOffset = 0)
    {
        var offset = source.IndexOf(cursorText, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Rename cursor marker '{cursorText}' was not found in the source.");
        Assert.InRange(cursorOffset, 0, cursorText.Length - 1);
        offset += cursorOffset;
        var (line, column) = LspTestHarness.GetLineColumn(source, offset);
        return await new RenameHandler(workspace) { SupportsTransactionalWorkspaceEdits = supportsTransactionalEdits }.Handle(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier(uri),
                Position = new Position(line - 1, column - 1),
                NewName = newName,
            },
            cancellationToken);
    }

    private static string TextAt(string source, OmniSharp.Extensions.LanguageServer.Protocol.Models.Range range)
    {
        var start = PositionConverter.ToOffset(range.Start, source);
        var end = PositionConverter.ToOffset(range.End, source);
        return source[start..end];
    }

    private static string ApplySingleDocumentEdit(string source, WorkspaceEdit edit)
    {
        var change = Assert.Single(Assert.IsType<Container<WorkspaceEditDocumentChange>>(
            edit.DocumentChanges));
        var documentEdit = Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit);
        foreach (var textEdit in documentEdit.Edits.OrderByDescending(textEdit =>
                     PositionConverter.ToOffset(textEdit.Range.Start, source)))
        {
            var start = PositionConverter.ToOffset(textEdit.Range.Start, source);
            var end = PositionConverter.ToOffset(textEdit.Range.End, source);
            source = source[..start] + textEdit.NewText + source[end..];
        }
        return source;
    }

    private static void AssertRoslynClean(string source)
    {
        var state = LspTestHarness.CreateDocument(source);
        Assert.NotNull(state.Ast);
        Assert.NotNull(state.BoundModule);
        Assert.False(
            state.Diagnostics.HasErrors,
            string.Join(Environment.NewLine, state.Diagnostics.Select(diagnostic =>
                $"{diagnostic.Code}: {diagnostic.Message}")));
        var syntaxTree = CSharpSyntaxTree.ParseText(new CSharpEmitter().Emit(state.Ast!));
        Assert.DoesNotContain(
            syntaxTree.GetDiagnostics(),
            diagnostic => diagnostic.Severity
                == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        var compilation = CSharpCompilation.Create(
            "RenameAppliedCompile",
            [syntaxTree],
            GetPlatformReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.DoesNotContain(
            compilation.GetDiagnostics(),
            diagnostic => diagnostic.Severity
                == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    }

    private static Microsoft.CodeAnalysis.Diagnostic[] GetRoslynErrors(params string[] sources)
        => GetRoslynErrors(CreateRoslynCompilation(sources));

    private static Microsoft.CodeAnalysis.Diagnostic[] GetRoslynErrors(CSharpCompilation compilation)
        => compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity
                == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToArray();

    private static CSharpCompilation CreateRoslynCompilation(params string[] sources)
    {
        var modules = sources.Select(source =>
        {
            var state = LspTestHarness.CreateDocument(source);
            Assert.NotNull(state.Ast);
            Assert.False(
                state.Diagnostics.HasErrors,
                string.Join(Environment.NewLine, state.Diagnostics.Select(diagnostic =>
                    $"{diagnostic.Code}: {diagnostic.Message}")));
            return state.Ast!;
        }).ToArray();
        var crossModuleMap = modules.Length > 1
            ? Calor.Compiler.CompilationDriver.BuildCrossModuleFunctionMap(modules)
            : null;
        var trees = modules.Select(module => CSharpSyntaxTree.ParseText(
            new CSharpEmitter { CrossModuleFunctionModules = crossModuleMap }.Emit(module)));
        return CSharpCompilation.Create(
            "RenameBaselineErrors",
            trees,
            GetPlatformReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static string ConvertInteropSupport(
        string payload, string sourceFile, params SyntaxTree[] context)
    {
        var conversion = new Calor.Compiler.Migration.CSharpToCalorConverter(
            new Calor.Compiler.Migration.ConversionOptions
            {
                // The converter parses at LanguageVersion.Preview; Roslyn rejects a compilation
                // whose trees disagree on language version, so align the semantic context.
                AdditionalSemanticSyntaxTrees = context
                    .Select(tree => tree.WithRootAndOptions(
                        tree.GetRoot(),
                        new CSharpParseOptions(LanguageVersion.Preview)))
                    .ToArray()
            }).Convert(payload, sourceFile);
        Assert.True(conversion.Success, string.Join(Environment.NewLine, conversion.Issues));
        // These are intentionally erroneous C# oracles, not native or verified conversion acceptance.
        Assert.Equal(Calor.Compiler.Migration.ConversionRoundTrip.Failed, conversion.Context.RoundTrip);
        Assert.NotNull(conversion.CalorSource);
        var state = LspTestHarness.CreateDocument(conversion.CalorSource);
        Assert.NotNull(state.Ast);
        Assert.False(state.Diagnostics.HasErrors, string.Join(Environment.NewLine, state.Diagnostics));
        var preserved = Assert.Single(state.Ast.InteropBlocks);
        Assert.True(preserved.IsCompilationUnitPassthrough);
        Assert.False(string.IsNullOrWhiteSpace(preserved.FeatureName));
        Assert.False(string.IsNullOrWhiteSpace(preserved.Reason));
        Assert.Equal(payload, preserved.CSharpCode);
        Assert.Equal(payload, new CSharpEmitter().Emit(state.Ast));
        return conversion.CalorSource;
    }

    internal static Dictionary<string, string> AssertWorkspaceRoslynCleanWithProductionMap(
        IReadOnlyDictionary<string, string> sources,
        Action<CSharpCompilation>? inspect = null)
    {
        var modules = sources
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
            {
                var state = LspTestHarness.CreateDocument(
                    pair.Value,
                    new Uri(pair.Key).AbsoluteUri);
                Assert.NotNull(state.Ast);
                Assert.NotNull(state.BoundModule);
                Assert.False(
                    state.Diagnostics.HasErrors,
                    string.Join(Environment.NewLine, state.Diagnostics.Select(diagnostic =>
                        $"{diagnostic.Code}: {diagnostic.Message}")));
                return (pair.Key, Module: state.Ast!);
            })
            .ToArray();
        var crossModuleMap = modules.Length > 1
            ? Calor.Compiler.CompilationDriver.BuildCrossModuleFunctionMap(
                modules.Select(module => module.Module).ToArray())
            : null;
        var generated = new Dictionary<string, string>(StringComparer.Ordinal);
        var trees = modules
            .Select(module =>
            {
                var emitter = new CSharpEmitter
                {
                    CrossModuleFunctionModules = crossModuleMap,
                    LineDirectiveFilePath = module.Key,
                };
                var source = emitter.Emit(module.Module);
                generated[module.Key] = source;
                return CSharpSyntaxTree.ParseText(
                    source,
                    path: module.Key + ".g.cs");
            })
            .ToArray();
        var compilation = CSharpCompilation.Create(
            "RenameWorkspaceCompile",
            trees,
            GetPlatformReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.DoesNotContain(
            compilation.GetDiagnostics(),
            diagnostic => diagnostic.Severity
                == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        inspect?.Invoke(compilation);
        return generated;
    }

    private static void ApplyDocumentEdits(
        IDictionary<string, string> sources,
        IEnumerable<TextDocumentEdit> documentEdits)
    {
        foreach (var documentEdit in documentEdits)
        {
            var path = documentEdit.TextDocument.Uri.ToUri().LocalPath;
            var source = sources[path];
            foreach (var textEdit in documentEdit.Edits.OrderByDescending(textEdit =>
                         PositionConverter.ToOffset(textEdit.Range.Start, source)))
            {
                var start = PositionConverter.ToOffset(textEdit.Range.Start, source);
                var end = PositionConverter.ToOffset(textEdit.Range.End, source);
                source = source[..start] + textEdit.NewText + source[end..];
            }
            sources[path] = source;
        }
    }

    private static string CreatePreprocessorRenameSource(
        string moduleName,
        int preprocessorSymbolCount,
        bool includeRenameTarget = true)
    {
        var lines = new List<string>
        {
            $"module {moduleName}",
        };
        if (preprocessorSymbolCount > 0)
        {
            lines.Add("  class Flags");
            for (var index = 0; index < preprocessorSymbolCount; index++)
            {
                lines.Add($"    pp FLAG_{index}");
                lines.Add($"      field int:Field{index}");
            }
        }
        if (includeRenameTarget)
        {
            lines.Add("  func Compute () → int");
            lines.Add("    !");
            lines.Add("    return 1");
            lines.Add("  func Use () → int");
            lines.Add("    !");
            lines.Add("    return Compute()");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string CreateRawMember(string payload)
        => $"  raw member {System.Text.Encoding.UTF8.GetByteCount(payload)}\n{payload}\n";

    private static IEnumerable<MetadataReference> GetPlatformReferences()
    {
        var trustedAssemblies =
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Trusted platform assemblies are unavailable.");
        return trustedAssemblies
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
    }

    private static IEnumerable<Calor.Compiler.Ast.AstNode> DescendantsAndSelf(
        Calor.Compiler.Ast.AstNode node)
    {
        yield return node;
        foreach (var child in Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node))
        {
            foreach (var descendant in DescendantsAndSelf(child))
                yield return descendant;
        }
    }

    private static IEnumerable<Calor.Compiler.Binding.BoundTypeReference> DescendantTypeReferences(
        Calor.Compiler.Binding.BoundTypeReference reference)
    {
        yield return reference;
        foreach (var argument in reference.TypeArguments)
        {
            foreach (var descendant in DescendantTypeReferences(argument))
                yield return descendant;
        }
    }

    private static string CreateWorkspaceDirectory()
    {
        var directory = Directory.GetCurrentDirectory();
        while (!File.Exists(Path.Combine(directory, "Calor.sln")))
            directory = Directory.GetParent(directory)!.FullName;

        var root = Path.Combine(
            directory,
            "artifacts",
            "lsp-refactoring-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}

public sealed class ExactSpanRefactoringGateTests
{
    [Fact]
    public async Task AdversarialWorkspaceRenameAppliesAndCompilesRoslynCleanAsync()
    {
        var serverAssembly = typeof(RenameHandler).Assembly;
        Assert.Null(serverAssembly.GetType(
            "Calor.LanguageServer.Handlers.ReferenceCollector"));
        Assert.Null(serverAssembly.GetType(
            "Calor.LanguageServer.Handlers.ReferenceCollectorForRename"));
        var programSource = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Calor.LanguageServer",
            "Program.cs"));
        Assert.Contains(".WithHandler<RenameHandler>()", programSource);
        Assert.DoesNotContain("CALOR_LSP_EXPERIMENTAL", programSource);
        foreach (var handlerName in new[]
                 {
                     "DefinitionHandler.cs",
                     "ReferencesHandler.cs",
                     "RenameHandler.cs",
                 })
        {
            var handlerSource = File.ReadAllText(Path.Combine(
                FindRepositoryRoot(),
                "src",
                "Calor.LanguageServer",
                "Handlers",
                handlerName));
            Assert.Contains("ResolveOccurrence", handlerSource);
            Assert.DoesNotContain("FindSymbolAtPosition", handlerSource);
            Assert.DoesNotContain("FindBoundReferences", handlerSource);
            Assert.DoesNotContain("ReferenceCollector", handlerSource);
        }

        var root = CreateWorkspaceDirectory();
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["definitions.calr"] = """
                    module Collision
                      class Worker partial
                        field int:value
                        func Pick (int:value) → int
                          !
                          if value == 0
                            let int:result = 10
                            return result
                          else
                            let int:result = value
                            return result
                        func Pick (string:value) → int
                          !
                          return 2
                        func Run () → int
                          !
                          let int:value = 3
                          return value + this.value
                        class Nested
                          func Run () → int
                            !
                            let int:result = 4
                            return result
                    """,
                ["open-use.calr"] = """
                    module Collision
                      class Worker partial
                        func UseOne () → int
                          !
                          return Pick(1)
                    """,
                ["closed-use.calr"] = """
                    module Collision
                      class Worker partial
                        func UseTwo () → int
                          !
                          return Pick(2)
                    """,
                ["collisions.calr"] = """
                    module Collision
                      class OtherType
                        field int:value
                        func Pick (string:value) → int
                          !
                          return 3
                        func Run (int:value) → int
                          !
                          return value
                    """,
            };
            foreach (var (fileName, source) in sources)
                File.WriteAllText(Path.Combine(root, fileName), source);

            var workspace = new WorkspaceState(root);
            var openPath = Path.Combine(root, "open-use.calr");
            var openUri = DocumentUri.FromFileSystemPath(openPath);
            workspace.GetOrCreate(openUri, sources["open-use.calr"], version: 11);
            var edit = await RenameAtAsync(
                workspace,
                openUri,
                sources["open-use.calr"],
                "Pick",
                "Choose");

            Assert.NotNull(edit);
            Assert.Null(edit.Changes);
            var changes = Assert.IsType<Container<WorkspaceEditDocumentChange>>(
                    edit.DocumentChanges)
                .Select(change => Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit))
                .ToArray();
            Assert.Equal(3, changes.Length);
            Assert.Contains(
                changes,
                documentEdit => documentEdit.TextDocument.Uri == openUri
                    && documentEdit.TextDocument.Version == 11);
            Assert.Equal(
                2,
                changes.Count(documentEdit =>
                    documentEdit.TextDocument.Uri != openUri
                    && documentEdit.TextDocument.Version == null));

            var updated = sources.ToDictionary(
                pair => Path.Combine(root, pair.Key),
                pair => pair.Value,
                StringComparer.Ordinal);
            foreach (var documentEdit in changes)
            {
                var path = documentEdit.TextDocument.Uri.ToUri().LocalPath;
                var source = updated[path];
                foreach (var textEdit in documentEdit.Edits)
                {
                    Assert.Equal("Pick", TextAt(source, textEdit.Range));
                    var start = PositionConverter.ToOffset(textEdit.Range.Start, source);
                    var end = PositionConverter.ToOffset(textEdit.Range.End, source);
                    source = source[..start] + textEdit.NewText + source[end..];
                }
                updated[path] = source;
                if (documentEdit.TextDocument.Version == null)
                    File.WriteAllText(path, source);
                else
                    workspace.Update(documentEdit.TextDocument.Uri, source, version: 12);
            }

            Assert.Equal(3, updated.Values.Sum(source => Count(source, "Choose")));
            Assert.Equal(
                1,
                Count(updated[Path.Combine(root, "definitions.calr")], "func Pick ("));
            Assert.Equal(
                1,
                Count(updated[Path.Combine(root, "collisions.calr")], "func Pick ("));
            Assert.Contains("func Run (", updated[Path.Combine(root, "definitions.calr")]);
            Assert.Contains("func Run (", updated[Path.Combine(root, "collisions.calr")]);

            var syntaxTrees = new List<SyntaxTree>();
            foreach (var (path, source) in updated.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var state = LspTestHarness.CreateDocument(
                    source,
                    new Uri(path).AbsoluteUri);
                Assert.NotNull(state.Ast);
                Assert.NotNull(state.BoundModule);
                Assert.False(
                    state.Diagnostics.HasErrors,
                    string.Join(
                        Environment.NewLine,
                        state.Diagnostics.Select(diagnostic =>
                            $"{diagnostic.Code}: {diagnostic.Message}")));
                var generated = new CSharpEmitter().Emit(state.Ast!);
                var syntaxTree = CSharpSyntaxTree.ParseText(generated, path: path + ".cs");
                Assert.DoesNotContain(
                    syntaxTree.GetDiagnostics(),
                    diagnostic => diagnostic.Severity
                        == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
                syntaxTrees.Add(syntaxTree);
            }

            var compilation = CSharpCompilation.Create(
                "ExactSpanRefactoringGate",
                syntaxTrees,
                GetPlatformReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.DoesNotContain(
                compilation.GetDiagnostics(),
                diagnostic => diagnostic.Severity
                    == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    // File labels are independent, but a partial type is one CLR declaration.
    [Theory]
    [InlineData("Collision", "Renamed", false)]
    [InlineData("Worker", "Employee", true)]
    public async Task RenameDistinguishesFileLabelsFromSplitPartialTypesAsync(
        string cursorText,
        string newName,
        bool splitType)
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["definitions.calr"] = """
                    module Collision
                      class Worker partial
                        func Pick (int:value) → int
                          !
                          return value
                    """,
                ["open-use.calr"] = """
                    module Collision
                      class Worker partial
                        func UseOne () → int
                          !
                          return Pick(1)
                    """,
            };
            foreach (var (fileName, source) in sources)
                File.WriteAllText(Path.Combine(root, fileName), source);

            var workspace = new WorkspaceState(root);
            var openUri = DocumentUri.FromFileSystemPath(
                Path.Combine(root, "definitions.calr"));
            var state = workspace.GetOrCreate(openUri, sources["definitions.calr"], version: 1);
            Assert.False(state.Diagnostics.HasErrors, string.Join("\n", state.Diagnostics));

            var edit = await RenameAtAsync(
                workspace,
                openUri,
                sources["definitions.calr"],
                cursorText,
                newName);
            if (splitType)
            {
                Assert.NotNull(edit);
                var documentEdits = edit!.DocumentChanges!.Select(change => change.TextDocumentEdit!).ToArray();
                Assert.Equal(2, documentEdits.Length);
                var updated = sources.ToDictionary(
                    pair => Path.Combine(root, pair.Key),
                    pair => pair.Value,
                    StringComparer.Ordinal);
                foreach (var documentEdit in documentEdits)
                {
                    var path = documentEdit.TextDocument.Uri.GetFileSystemPath();
                    var source = updated[path];
                    var textEdit = Assert.Single(documentEdit.Edits);
                    Assert.Equal(cursorText, TextAt(source, textEdit.Range));
                    Assert.Equal(newName, textEdit.NewText);
                    var start = PositionConverter.ToOffset(textEdit.Range.Start, source);
                    var end = PositionConverter.ToOffset(textEdit.Range.End, source);
                    updated[path] = source[..start] + newName + source[end..];
                }
                RenameHandlerTests.AssertWorkspaceRoslynCleanWithProductionMap(updated, compilation =>
                {
                    Assert.NotNull(compilation.GetTypeByMetadataName(newName));
                    Assert.Null(compilation.GetTypeByMetadataName(cursorText));
                });
            }
            else
            {
                Assert.NotNull(edit);
                var change = Assert.Single(edit!.DocumentChanges!);
                var documentEdit = Assert.IsType<TextDocumentEdit>(change.TextDocumentEdit);
                Assert.Equal(openUri, documentEdit.TextDocument.Uri);
                var textEdit = Assert.Single(documentEdit.Edits);
                Assert.Equal("Collision", TextAt(sources["definitions.calr"], textEdit.Range));
                Assert.Equal(newName, textEdit.NewText);
                var updated = sources.ToDictionary(
                    pair => Path.Combine(root, pair.Key),
                    pair => pair.Value,
                    StringComparer.Ordinal);
                var start = PositionConverter.ToOffset(textEdit.Range.Start, sources["definitions.calr"]);
                var end = PositionConverter.ToOffset(textEdit.Range.End, sources["definitions.calr"]);
                updated[Path.Combine(root, "definitions.calr")] = sources["definitions.calr"][..start]
                    + textEdit.NewText + sources["definitions.calr"][end..];
                RenameHandlerTests.AssertWorkspaceRoslynCleanWithProductionMap(updated, compilation =>
                    Assert.NotNull(compilation.GetTypeByMetadataName("Worker")));
            }
            Assert.All(sources, pair => Assert.Equal(
                pair.Value, File.ReadAllText(Path.Combine(root, pair.Key))));

            // A method declared in one part still renames across the workspace.
            Assert.NotNull(await RenameAtAsync(
                workspace,
                openUri,
                sources["definitions.calr"],
                "Pick",
                "Choose"));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    // An explicit namespace is not owned by a compilation-unit label with the same text.
    [Fact]
    public async Task RenameFileLabelPreservesAnExplicitImportedNamespaceAsync()
    {
        var root = CreateWorkspaceDirectory();
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["models.calr"] = """
                    module Models Models
                      class Widget
                    """,
                ["app.calr"] = """
                    module App
                      using Models
                      func Make () → Widget
                        !
                        return new Widget()
                    """,
            };
            foreach (var (fileName, source) in sources)
                File.WriteAllText(Path.Combine(root, fileName), source);

            var workspace = new WorkspaceState(root);
            var openUri = DocumentUri.FromFileSystemPath(Path.Combine(root, "models.calr"));
            workspace.GetOrCreate(openUri, sources["models.calr"], version: 1);

            var edit = await RenameAtAsync(
                workspace,
                openUri,
                sources["models.calr"],
                "Models",
                "Domain");
            var documentEdit = Assert.IsType<TextDocumentEdit>(Assert.Single(edit!.DocumentChanges!).TextDocumentEdit);
            Assert.Equal(openUri, documentEdit.TextDocument.Uri);
            var textEdit = Assert.Single(documentEdit.Edits);
            Assert.Equal("Models", TextAt(sources["models.calr"], textEdit.Range));
            var start = PositionConverter.ToOffset(textEdit.Range.Start, sources["models.calr"]);
            var end = PositionConverter.ToOffset(textEdit.Range.End, sources["models.calr"]);
            var updated = sources.ToDictionary(pair => Path.Combine(root, pair.Key), pair => pair.Value);
            updated[Path.Combine(root, "models.calr")] = sources["models.calr"][..start]
                + textEdit.NewText + sources["models.calr"][end..];
            Assert.Contains("module Domain Models", updated[Path.Combine(root, "models.calr")]);
            Assert.Contains("using Models", updated[Path.Combine(root, "app.calr")]);
            RenameHandlerTests.AssertWorkspaceRoslynCleanWithProductionMap(updated, compilation =>
            {
                Assert.NotNull(compilation.GetTypeByMetadataName("Models.Widget"));
                Assert.Null(compilation.GetTypeByMetadataName("Domain.Widget"));
                Assert.Equal("Models.Widget", compilation.GetTypeByMetadataName("GlobalModule")!
                    .GetMembers("Make").OfType<IMethodSymbol>().Single().ReturnType.ToDisplayString());
            });

            // The importing module is not imported anywhere, so it still renames.
            var appUri = DocumentUri.FromFileSystemPath(Path.Combine(root, "app.calr"));
            workspace.GetOrCreate(appUri, sources["app.calr"], version: 1);
            Assert.NotNull(await RenameAtAsync(
                workspace,
                appUri,
                sources["app.calr"],
                "App",
                "Application"));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<WorkspaceEdit?> RenameAtAsync(
        WorkspaceState workspace,
        DocumentUri uri,
        string source,
        string cursorText,
        string newName)
    {
        var offset = source.IndexOf(cursorText, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Rename cursor marker '{cursorText}' was not found in the source.");
        var (line, column) = LspTestHarness.GetLineColumn(source, offset);
        return await new RenameHandler(workspace).Handle(
            new RenameParams
            {
                TextDocument = new TextDocumentIdentifier(uri),
                Position = new Position(line - 1, column - 1),
                NewName = newName,
            },
            CancellationToken.None);
    }

    private static string TextAt(string source, OmniSharp.Extensions.LanguageServer.Protocol.Models.Range range)
    {
        var start = PositionConverter.ToOffset(range.Start, source);
        var end = PositionConverter.ToOffset(range.End, source);
        return source[start..end];
    }

    private static int Count(string source, string value)
    {
        var count = 0;
        for (var index = 0;
             (index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0;
             index += value.Length)
        {
            count++;
        }
        return count;
    }

    private static string CreateWorkspaceDirectory()
    {
        var root = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "lsp-refactoring-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string FindRepositoryRoot()
    {
        var directory = Directory.GetCurrentDirectory();
        while (!File.Exists(Path.Combine(directory, "Calor.sln")))
            directory = Directory.GetParent(directory)!.FullName;
        return directory;
    }

    private static IEnumerable<MetadataReference> GetPlatformReferences()
    {
        var trustedAssemblies =
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Trusted platform assemblies are unavailable.");
        return trustedAssemblies
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
    }
}
