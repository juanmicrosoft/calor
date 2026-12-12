using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Ids;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Refactoring;

/// <summary>One identifier rewrite in one file.</summary>
public sealed record RenameEdit(string FilePath, TextSpan Span, string NewText);

/// <summary>
/// Why a rename was refused. Every refusal is explicit: the engine never
/// silently renames less than it should, because a partial rename produces a
/// program that still compiles and no longer means the same thing.
/// </summary>
public enum RenameRefusal
{
    None,
    SymbolNotFound,
    NotAnIdentifier,
    NameUnchanged,
    /// <summary>
    /// The type declaration spans several files under one qualified name
    /// but this index carries one identity per file, so the edit set
    /// would cover only one part and split the declaration. Editor (LSP)
    /// rename groups the parts and renames every one of them.
    /// </summary>
    SplitDeclaration,
    /// <summary>An occurrence's span does not hold the symbol's current name.</summary>
    InexactOccurrence,
    /// <summary>The new name already denotes something where the symbol is used.</summary>
    NameCollision,
    /// <summary>
    /// A type with a reference the index cannot place on an exact identifier
    /// (a generic constraint, a type argument, an annotation without a recorded
    /// span). Renaming the declaration would leave that use pointing at a name
    /// that no longer exists.
    /// </summary>
    TypeReferencesNotIndexed,
    /// <summary>
    /// The renamed type's generated C# no longer compiles where the original
    /// did: some use of the type is outside the index. Nothing is written.
    /// </summary>
    IntroducesCompileErrors,
}

public sealed record RenameResult(
    RenameRefusal Refusal,
    string? OldName,
    IReadOnlyList<RenameEdit> Edits)
{
    public bool Succeeded => Refusal == RenameRefusal.None && Edits.Count > 0;
}

/// <summary>
/// SymbolId-addressed rename over a <see cref="ProjectSymbolIndex"/>.
///
/// The instrument behind roadmap §2.5 gate 4. Renames are addressed by identity,
/// never by text, and every edit targets an exact identifier token.
/// </summary>
public static class RenameEngine
{
    public static RenameResult Rename(
        ProjectSymbolIndex index,
        SymbolId symbolId,
        string newName)
    {
        ArgumentNullException.ThrowIfNull(index);

        if (!IsValidIdentifier(newName))
            return Refuse(RenameRefusal.NotAnIdentifier);

        var occurrences = index.Occurrences(symbolId);
        if (occurrences.Count == 0)
            return Refuse(RenameRefusal.SymbolNotFound);

        if (occurrences.Any(occurrence => occurrence.IsSplitDeclaration))
            return Refuse(RenameRefusal.SplitDeclaration);

        var isType = occurrences.Any(occurrence => occurrence.IsTypeDeclaration);
        if (isType && index.HasUnindexedTypeReferences(symbolId))
            return Refuse(RenameRefusal.TypeReferencesNotIndexed);

        var sources = index.Documents.ToDictionary(
            document => document.FilePath,
            document => document.Source,
            StringComparer.Ordinal);

        var definition = occurrences.FirstOrDefault(
            occurrence => occurrence.Kind == SymbolOccurrenceKind.Definition)
            ?? occurrences[0];
        var oldName = sources[definition.FilePath]
            .Substring(definition.Span.Start, definition.Span.Length);

        if (string.Equals(oldName, newName, StringComparison.Ordinal))
            return Refuse(RenameRefusal.NameUnchanged, oldName);

        // Every occurrence must currently read as the symbol's own name. A span
        // that holds anything else means the index and the text disagree, and
        // the safe response is to touch nothing.
        foreach (var occurrence in occurrences)
        {
            var source = sources[occurrence.FilePath];
            if (occurrence.Span.End > source.Length
                || !source.AsSpan(occurrence.Span.Start, occurrence.Span.Length)
                    .SequenceEqual(oldName.AsSpan()))
            {
                return Refuse(RenameRefusal.InexactOccurrence, oldName);
            }
        }

        // Capture check. The behaviour oracle exists because a capturing rename
        // still compiles; refusing the ones we can see keeps the corpus honest
        // about which cases are prevented rather than merely detected.
        if (WouldCollide(index, symbolId, occurrences, newName))
            return Refuse(RenameRefusal.NameCollision, oldName);

        var edits = occurrences
            .Select(occurrence => new RenameEdit(occurrence.FilePath, occurrence.Span, newName))
            .OrderBy(edit => edit.FilePath, StringComparer.Ordinal)
            .ThenByDescending(edit => edit.Span.Start)
            .ToArray();

        // A type name also reaches the generated C# through places the index does
        // not model. Compiling both versions catches a use it missed.
        if (isType && !PreservesGeneratedCompilation(index, edits))
            return Refuse(RenameRefusal.IntroducesCompileErrors, oldName);

        return new RenameResult(RenameRefusal.None, oldName, edits);
    }

    /// <summary>A sentence for the user: why the rename was refused and what to do instead.</summary>
    public static string Explain(RenameRefusal refusal) => refusal switch
    {
        RenameRefusal.SymbolNotFound => "the symbol has no indexed occurrences.",
        RenameRefusal.NotAnIdentifier => "the new name is not a valid identifier.",
        RenameRefusal.NameUnchanged => "the new name matches the current name.",
        RenameRefusal.SplitDeclaration =>
            "the type is declared across several files. Renaming one part would split it "
                + "silently; use editor rename (calor lsp), which renames every part.",
        RenameRefusal.InexactOccurrence =>
            "an occurrence no longer reads as the symbol's name — the sources changed "
                + "under the index.",
        RenameRefusal.NameCollision =>
            "the new name already denotes something in a file this rename would touch.",
        RenameRefusal.TypeReferencesNotIndexed =>
            "a use of this type (such as a generic constraint or type argument) has no exact "
                + "position in the index, so renaming would leave it pointing at the old name. "
                + "Edit the files and write them with calor_file_write, or use editor rename.",
        RenameRefusal.IntroducesCompileErrors =>
            "the renamed project's generated C# would not compile, so some use of the type is "
                + "outside the index. Nothing was written; edit the files and write them with "
                + "calor_file_write, or use editor rename.",
        _ => refusal.ToString(),
    };

    /// <summary>
    /// The relocation that keeps the renamed declaration's persisted ID, when the
    /// symbol is a registered declaration. Members of a renamed type follow it
    /// through reconciliation.
    /// </summary>
    public static IReadOnlyList<DeclarationRelocation> IdentityRelocations(
        IEnumerable<DeclarationIdentity> persisted,
        SymbolId symbolId,
        string newName)
    {
        var declaration = persisted.SingleOrDefault(candidate =>
            SymbolId.Create("declaration", candidate.Id) == symbolId);
        return declaration == null
            ? []
            : [new DeclarationRelocation(declaration.Id, (declaration with { Name = newName }).Key)];
    }

    private static bool PreservesGeneratedCompilation(
        ProjectSymbolIndex index,
        IReadOnlyList<RenameEdit> edits)
    {
        var sources = index.Documents.ToDictionary(
            document => document.FilePath,
            document => document.Source,
            StringComparer.Ordinal);
        var baseline = CompilationErrors(sources);
        var candidate = CompilationErrors(Apply(sources, edits));
        if (baseline == null || candidate == null)
            return false;
        return candidate.GroupBy(id => id, StringComparer.Ordinal)
            .All(group => group.Count() <= baseline.Count(id => id == group.Key));
    }

    private static IReadOnlyList<string>? CompilationErrors(IReadOnlyDictionary<string, string> sources)
    {
        var modules = new List<(string Path, ModuleNode Ast)>();
        foreach (var (path, source) in sources.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var diagnostics = new DiagnosticBag();
            try
            {
                var ast = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
                if (diagnostics.HasErrors)
                    return null;
                modules.Add((path, ast));
            }
            catch (Exception)
            {
                return null;
            }
        }

        var map = modules.Count > 1
            ? CompilationDriver.BuildCrossModuleFunctionMap(modules.Select(module => module.Ast).ToList())
            : null;
        var generated = new List<GeneratedCSharpSource>();
        foreach (var (path, ast) in modules)
        {
            try
            {
                generated.Add(new GeneratedCSharpSource(
                    new CSharpEmitter { CrossModuleFunctionModules = map }.Emit(ast), path + ".g.cs", path));
            }
            catch (Exception)
            {
                return null;
            }
        }
        return GeneratedCSharpCompiler.Validate(
                generated,
                new GeneratedCSharpCompilationContext { IncludeImplicitSystemUsing = true })
            .CompilationErrors
            .Select(diagnostic => diagnostic.Id)
            .ToArray();
    }

    /// <summary>
    /// Applies edits to in-memory sources. Edits are applied back-to-front per
    /// file so earlier spans stay valid.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Apply(
        IReadOnlyDictionary<string, string> sources,
        IReadOnlyList<RenameEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(edits);

        var updated = new Dictionary<string, string>(sources, StringComparer.Ordinal);
        foreach (var group in edits.GroupBy(edit => edit.FilePath, StringComparer.Ordinal))
        {
            var text = updated[group.Key];
            foreach (var edit in group.OrderByDescending(edit => edit.Span.Start))
                text = text[..edit.Span.Start] + edit.NewText + text[edit.Span.End..];
            updated[group.Key] = text;
        }

        return updated;
    }

    /// <summary>
    /// True when some other symbol already declares <paramref name="newName"/>
    /// in a file the renamed symbol appears in. Deliberately conservative and
    /// file-scoped: it is a guard, not a scope analysis, and the apply-and-run
    /// oracle is what actually establishes that behaviour is preserved.
    /// </summary>
    private static bool WouldCollide(
        ProjectSymbolIndex index,
        SymbolId symbolId,
        IReadOnlyList<SymbolOccurrence> occurrences,
        string newName)
    {
        var touchedFiles = occurrences
            .Select(occurrence => occurrence.FilePath)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var document in index.Documents)
        {
            if (!touchedFiles.Contains(document.FilePath))
                continue;

            foreach (var symbol in document.BoundModule.SymbolsById.Values)
            {
                if (symbol.Id == symbolId || symbol.Id.IsNone)
                    continue;
                if (string.Equals(symbol.Name, newName, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static RenameResult Refuse(RenameRefusal refusal, string? oldName = null) =>
        new(refusal, oldName, Array.Empty<RenameEdit>());

    private static bool IsValidIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        if (!char.IsLetter(name[0]) && name[0] != '_')
            return false;

        return name.Skip(1).All(character =>
            char.IsLetterOrDigit(character) || character == '_');
    }
}
