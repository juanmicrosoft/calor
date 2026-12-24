// Syntax analysis for the 0.36 change-verification study, registration section 3
// (docs/plans/0.36-change-verification-registration.md). It reads git objects and parses source
// text. It never builds, restores, compiles or runs third-party code.
//
//   pin <job.json>      classes of the candidate files, with an index of every type in the tree
//   history <job.json>  behaviour changes of the given classes over the given file versions
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Calor.ChangeStudy;

public sealed record FileRef(string Path, string Oid);
public sealed record PinJob(string GitDir, FileRef[] Files, string[] Candidates, string Index);
public sealed record Version(string Commit, string? Before, string? After);
public sealed record HistoryFile(string Path, string[] Classes, Version[] Versions);
public sealed record HistoryJob(string GitDir, HistoryFile[] Files, string Index);
public sealed record DeclaredType(string FullName, bool IntEnum, string Path);
public sealed record TypeIndex(DeclaredType[] Types, string[] GlobalUsings, Dictionary<string, string> GlobalAliases);

public static class Program
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static int Main(string[] args)
    {
        if (args is not [var command, var jobPath])
        {
            Console.Error.WriteLine("usage: pin|history <job.json>");
            return 2;
        }

        var job = File.ReadAllText(jobPath);
        object result = command switch
        {
            "pin" => Pin(JsonSerializer.Deserialize<PinJob>(job, Json)!),
            "history" => History(JsonSerializer.Deserialize<HistoryJob>(job, Json)!),
            _ => throw new ArgumentException($"unknown command {command}"),
        };
        Console.Out.WriteLine(JsonSerializer.Serialize(result, Json));
        return 0;
    }

    private static object Pin(PinJob job)
    {
        var candidates = job.Candidates.ToHashSet(StringComparer.Ordinal);
        var roots = new ConcurrentDictionary<string, CompilationUnitSyntax>(StringComparer.Ordinal);
        var types = new ConcurrentBag<DeclaredType>();
        var globals = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var aliases = new ConcurrentBag<(string Path, string Name, string Target)>();
        Git.ReadAll(job.GitDir, job.Files, (file, bytes) =>
        {
            var root = Source.Parse(bytes);
            foreach (var type in Source.DeclaredTypes(root, file.Path))
                types.Add(type);
            foreach (var use in root.Usings.Where(u => u.GlobalKeyword != default && u.StaticKeyword == default))
            {
                if (use.Alias != null)
                    aliases.Add((file.Path, use.Alias.Name.Identifier.ValueText, Source.Dotted(use.NamespaceOrType)));
                else
                    globals[Source.Dotted(use.NamespaceOrType)] = true;
            }
            if (candidates.Contains(file.Path))
                roots[file.Path] = root;
        });

        var index = new TypeIndex(
            [.. types.OrderBy(t => t.Path, StringComparer.Ordinal).ThenBy(t => t.FullName, StringComparer.Ordinal)],
            [.. globals.Keys.Order(StringComparer.Ordinal)],
            aliases.OrderBy(a => a.Path, StringComparer.Ordinal).DistinctBy(a => a.Name)
                .ToDictionary(a => a.Name, a => a.Target, StringComparer.Ordinal));
        File.WriteAllText(job.Index, JsonSerializer.Serialize(index, Json));
        var resolver = new Resolver(index);
        return job.Candidates.Select(path => new
        {
            path,
            classes = Source.Classes(roots[path]).Select(type => Describe(type, resolver)).ToArray(),
        }).ToArray();
    }

    private static object Describe(ClassDeclarationSyntax type, Resolver resolver)
    {
        var shape = Component.Describe(type, resolver);
        return new
        {
            id = Source.Id(type),
            component = shape.Component,
            relaxed = shape.Relaxed,
            exclusion = shape.NumericExclusion,
            guessedTypes = resolver.TakeGuesses(),
            methods = shape.Methods.Select(m => new { m.Identity, m.Kind, m.Public }).ToArray(),
        };
    }

    private static object History(HistoryJob job)
    {
        var resolver = new Resolver(JsonSerializer.Deserialize<TypeIndex>(File.ReadAllText(job.Index), Json)!);
        var oids = job.Files.SelectMany(f => f.Versions).SelectMany(v => new[] { v.Before, v.After })
            .OfType<string>().Distinct(StringComparer.Ordinal).Select(oid => new FileRef(oid, oid)).ToArray();
        var roots = new ConcurrentDictionary<string, CompilationUnitSyntax>(StringComparer.Ordinal);
        Git.ReadAll(job.GitDir, oids, (file, bytes) => roots[file.Oid] = Source.Parse(bytes));
        return job.Files.SelectMany(file => file.Classes.Select(id =>
            ClassHistory(file, id, oid => oid == null ? null : roots[oid], resolver))).ToArray();
    }

    /// <summary>Registration 3.4. Versions run newest to oldest; the walk ends where the class is absent.</summary>
    private static object ClassHistory(
        HistoryFile file, string id, Func<string?, CompilationUnitSyntax?> root, Resolver resolver)
    {
        var strict = new List<object>();
        var relaxed = new List<object>();
        var strictMethods = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var relaxedMethods = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var walked = 0;
        var end = "start of history";
        foreach (var version in file.Versions)
        {
            var after = Source.Find(root(version.After), id);
            if (after == null)
            {
                end = $"class absent after {version.Commit}";
                break;
            }
            walked++;
            var newer = Component.Describe(after, resolver);
            foreach (var method in newer.Methods)
            {
                strictMethods.TryAdd(method.Identity, 0);
                if (method.Kind == MethodKind.Qualifying)
                    relaxedMethods.TryAdd(method.Identity, 0);
            }
            var before = Source.Find(root(version.Before), id);
            if (before == null)
            {
                end = $"class absent before {version.Commit}";
                break;
            }
            var older = Component.Describe(before, resolver);
            var prior = older.Methods.ToLookup(m => m.Identity, StringComparer.Ordinal);
            var changed = newer.Methods
                .Select(m => (Now: m, Then: prior[m.Identity].FirstOrDefault()))
                .Where(p => p.Then != null && !Component.SameBody(p.Then.Syntax, p.Now.Syntax))
                .ToArray();
            if (newer.Component && older.Component && changed.Length > 0)
            {
                strict.Add(new { commit = version.Commit, methods = changed.Select(c => c.Now.Identity).ToArray() });
                foreach (var (now, _) in changed)
                    strictMethods[now.Identity] = strictMethods.GetValueOrDefault(now.Identity) + 1;
            }
            var qualifying = changed.Where(c =>
                c.Now.Kind == MethodKind.Qualifying && c.Then!.Kind == MethodKind.Qualifying).ToArray();
            if (qualifying.Length > 0)
            {
                relaxed.Add(new { commit = version.Commit, methods = qualifying.Select(c => c.Now.Identity).ToArray() });
                foreach (var (now, _) in qualifying)
                    relaxedMethods[now.Identity] = relaxedMethods.GetValueOrDefault(now.Identity) + 1;
            }
        }

        return new
        {
            path = file.Path, id, walked, end, guessedTypes = resolver.TakeGuesses(),
            behaviourChanges = strict, perMethod = strictMethods,
            relaxedChanges = relaxed, relaxedPerMethod = relaxedMethods,
        };
    }
}

/// <summary>Reads blobs with one `git cat-file --batch`. A missing object is an error, never a skip.</summary>
public static class Git
{
    public static void ReadAll(string gitDir, FileRef[] files, Action<FileRef, byte[]> use)
    {
        if (files.Length == 0)
            return;
        var start = new ProcessStartInfo("git", ["--git-dir", gitDir, "cat-file", "--batch"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        using var process = Process.Start(start)!;
        var writer = Task.Run(() =>
        {
            foreach (var file in files)
                process.StandardInput.Write(file.Oid + "\n");
            process.StandardInput.Close();
        });
        var output = new BufferedStream(process.StandardOutput.BaseStream, 1 << 20);

        IEnumerable<(FileRef, byte[])> Blobs()
        {
            foreach (var file in files)
            {
                var header = new List<byte>();
                for (int b; (b = output.ReadByte()) != '\n';)
                    header.Add(b >= 0 ? (byte)b : throw new InvalidDataException($"cat-file ended before {file.Path}"));
                var parts = System.Text.Encoding.ASCII.GetString([.. header]).Split(' ');
                if (parts is not [_, "blob", var length])
                    throw new InvalidDataException($"{file.Path}: {string.Join(' ', parts)}");
                var bytes = new byte[int.Parse(length, CultureInfo.InvariantCulture)];
                output.ReadExactly(bytes);
                output.ReadByte();
                yield return (file, bytes);
            }
        }

        var partitioner = Partitioner.Create(Blobs(), EnumerablePartitionerOptions.NoBuffering);
        Parallel.ForEach(partitioner, new ParallelOptions { MaxDegreeOfParallelism = 4 }, item => use(item.Item1, item.Item2));
        writer.Wait();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git cat-file exited {process.ExitCode}");
    }
}

public static class Source
{
    public static CompilationUnitSyntax Parse(byte[] bytes)
    {
        // SourceText detects a byte-order mark; without one it reads UTF-8.
        using var stream = new MemoryStream(bytes);
        return (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(
            SourceText.From(stream), new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
    }

    public static string Dotted(TypeSyntax name) =>
        string.Concat(name.DescendantTokens().Select(t => t.ValueText)).Replace("global::", "", StringComparison.Ordinal);

    /// <summary>Namespace and containing types, innermost first; each prefix is a lookup scope.</summary>
    public static List<string> Scopes(SyntaxNode node)
    {
        var parts = new List<string>();
        foreach (var ancestor in node.AncestorsAndSelf().Reverse())
        {
            if (ancestor is BaseNamespaceDeclarationSyntax ns)
                parts.AddRange(Dotted(ns.Name).Split('.'));
            else if (ancestor is TypeDeclarationSyntax type)
                parts.Add(Named(type));
        }
        var scopes = new List<string>();
        for (var length = parts.Count; length >= 0; length--)
            scopes.Add(string.Join('.', parts.Take(length)));
        return scopes;
    }

    private static string Named(TypeDeclarationSyntax type) =>
        type.Identifier.ValueText + (type.TypeParameterList is { } p ? "`" + p.Parameters.Count : "");

    public static IEnumerable<DeclaredType> DeclaredTypes(CompilationUnitSyntax root, string path)
    {
        foreach (var node in root.DescendantNodes(n => n is not (BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax)))
        {
            var (name, isIntEnum) = node switch
            {
                TypeDeclarationSyntax t => (Named(t), false),
                EnumDeclarationSyntax e => (e.Identifier.ValueText,
                    e.BaseList == null || Dotted(e.BaseList.Types[0].Type) is "int" or "Int32" or "System.Int32"),
                DelegateDeclarationSyntax d => (d.Identifier.ValueText
                    + (d.TypeParameterList is { } p ? "`" + p.Parameters.Count : ""), false),
                _ => ((string?)null, false),
            };
            if (name == null)
                continue;
            var scope = Scopes(node.Parent!)[0];
            yield return new DeclaredType(scope.Length == 0 ? name : scope + "." + name, isIntEnum, path);
        }
    }

    public static IEnumerable<ClassDeclarationSyntax> Classes(CompilationUnitSyntax root) =>
        root.DescendantNodes().OfType<ClassDeclarationSyntax>();

    public static bool TopLevel(ClassDeclarationSyntax type) =>
        !type.Ancestors().OfType<TypeDeclarationSyntax>().Any();

    /// <summary>`namespace|Outer.Inner`: the simple name (registration 3.4) with its nesting.</summary>
    public static string Id(ClassDeclarationSyntax type)
    {
        var ns = string.Join('.', type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => Dotted(n.Name)));
        return ns + "|" + Nesting(type);
    }

    private static string Nesting(ClassDeclarationSyntax type) =>
        string.Join('.', type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(Named));

    /// <summary>The class by name and nesting; a namespace change is followed, and decides only between twins.</summary>
    public static ClassDeclarationSyntax? Find(CompilationUnitSyntax? root, string id)
    {
        if (root == null)
            return null;
        var nesting = id[(id.IndexOf('|', StringComparison.Ordinal) + 1)..];
        var matches = Classes(root).Where(c => Nesting(c) == nesting).ToArray();
        return matches.FirstOrDefault(c => Id(c) == id) ?? matches.FirstOrDefault();
    }
}

public enum NumericClass { Integer, Decimal, FloatingPoint, Other }

/// <summary>Decides whether a type name is `int`, `bool` or an `int`-backed enum of the repository.</summary>
public sealed class Resolver
{
    private readonly TypeIndex _index;
    private readonly ILookup<string, DeclaredType> _byFullName;
    private readonly ILookup<string, DeclaredType> _bySimpleName;
    private readonly SortedSet<string> _guesses = new(StringComparer.Ordinal);

    public Resolver(TypeIndex index)
    {
        _index = index;
        _byFullName = index.Types.ToLookup(t => t.FullName, StringComparer.Ordinal);
        _bySimpleName = index.Types.ToLookup(t => t.FullName[(t.FullName.LastIndexOf('.') + 1)..], StringComparer.Ordinal);
    }

    /// <summary>
    /// Names resolved by simple name alone, because no visible scope holds a declaration. The
    /// driver refuses a decision until each one behind a component has been checked by hand.
    /// </summary>
    public string[] TakeGuesses()
    {
        var result = _guesses.ToArray();
        _guesses.Clear();
        return result;
    }

    /// <summary>
    /// The numeric class of a type, and a name for it that does not depend on how it is spelled:
    /// the keyword, or the full name of the repository type. Other types keep their spelling.
    /// </summary>
    public (NumericClass Class, string Name) Resolve(TypeSyntax type)
    {
        if (type is PredefinedTypeSyntax predefined)
            return Keyword(predefined.Keyword.ValueText) ?? (NumericClass.Other, predefined.Keyword.ValueText);
        switch (type)
        {
            case NullableTypeSyntax nullable:
                return (NumericClass.Other, Resolve(nullable.ElementType).Name + "?");
            case ArrayTypeSyntax array:
                return (NumericClass.Other, Resolve(array.ElementType).Name + string.Concat(array.RankSpecifiers.Select(r => r.ToString())));
            case QualifiedNameSyntax { Right: GenericNameSyntax right }:
                return Resolve(right);
            case GenericNameSyntax generic:
                return (NumericClass.Other, generic.Identifier.ValueText
                    + "<" + string.Join(",", generic.TypeArgumentList.Arguments.Select(a => Resolve(a).Name)) + ">");
            case not NameSyntax:
                return (NumericClass.Other, string.Concat(type.DescendantTokens().Select(t => t.ValueText)));
        }
        var name = Source.Dotted(type);

        var usings = type.Ancestors().SelectMany(a => a switch
        {
            BaseNamespaceDeclarationSyntax ns => ns.Usings.Select(u => (Scope: Source.Scopes(ns), Using: u)),
            CompilationUnitSyntax unit => unit.Usings.Select(u => (Scope: new List<string> { "" }, Using: u)),
            _ => [],
        }).Where(u => u.Using.StaticKeyword == default).ToArray();
        var head = name.Split('.')[0];
        var alias = usings.FirstOrDefault(u => u.Using.Alias?.Name.Identifier.ValueText == head).Using is { } found
            ? Source.Dotted(found.NamespaceOrType)
            : _index.GlobalAliases.GetValueOrDefault(head);
        if (alias != null)
            name = alias + name[head.Length..];
        if (Keyword(name) is { } keyword)
            return keyword;

        foreach (var scope in Source.Scopes(type))
        {
            if (Declared(scope, name) is { } declared)
                return declared;
        }
        foreach (var (scopes, use) in usings.Where(u => u.Using.Alias == null))
        {
            foreach (var scope in scopes)
            {
                if (Declared(Join(scope, Source.Dotted(use.NamespaceOrType)), name) is { } declared)
                    return declared;
            }
        }
        foreach (var global in _index.GlobalUsings)
        {
            if (Declared(global, name) is { } declared)
                return declared;
        }

        switch (name.StartsWith("System.", StringComparison.Ordinal) ? name[7..] : name)
        {
            case "Int32": return (NumericClass.Integer, "int");
            case "Boolean": return (NumericClass.Integer, "bool");
            case "Decimal": return (NumericClass.Decimal, "decimal");
            case "Double": return (NumericClass.FloatingPoint, "double");
            case "Single": return (NumericClass.FloatingPoint, "float");
        }

        // Not visible by this lookup (an inherited nested enum, for example): take the first
        // declaration of that name in the repository, and report the guess.
        var guess = _bySimpleName[name[(name.LastIndexOf('.') + 1)..]]
            .FirstOrDefault(t => t.FullName == name || t.FullName.EndsWith("." + name, StringComparison.Ordinal));
        if (guess is not { IntEnum: true })
            return (NumericClass.Other, External(name));
        _guesses.Add($"{name} -> {guess.FullName} ({guess.Path})");
        return (NumericClass.Integer, guess.FullName);
    }

    /// <summary>A type from outside the repository, by simple name: `String` and `System.String` are `string`.</summary>
    private static string External(string name) => name[(name.LastIndexOf('.') + 1)..] switch
    {
        "String" => "string",
        "Object" => "object",
        "Byte" => "byte",
        "SByte" => "sbyte",
        "Int16" => "short",
        "UInt16" => "ushort",
        "UInt32" => "uint",
        "Int64" => "long",
        "UInt64" => "ulong",
        "Char" => "char",
        var simple => simple,
    };

    private static string Join(string scope, string name) => scope.Length == 0 ? name : scope + "." + name;

    private (NumericClass, string)? Declared(string scope, string name)
    {
        var declared = _byFullName[Join(scope, name)].FirstOrDefault();
        return declared == null ? null
            : (declared.IntEnum ? NumericClass.Integer : NumericClass.Other, declared.FullName);
    }

    private static (NumericClass, string)? Keyword(string name) => name switch
    {
        "int" or "bool" => (NumericClass.Integer, name),
        "decimal" => (NumericClass.Decimal, name),
        "double" or "float" => (NumericClass.FloatingPoint, name),
        _ => null,
    };
}

public enum MethodKind { Qualifying, DecimalOnly, FloatingPointOnly, MixedNumeric, Other }

public sealed record MethodShape(
    MethodDeclarationSyntax Syntax, string Identity, bool Public, MethodKind Kind);

public sealed record ClassShape(bool Component, bool Relaxed, string? NumericExclusion, MethodShape[] Methods);

public static class Component
{
    /// <summary>Registration 3.3.</summary>
    public static ClassShape Describe(ClassDeclarationSyntax type, Resolver resolver)
    {
        var methods = type.Members.OfType<MethodDeclarationSyntax>().Select(m => new MethodShape(
            m, Identity(m, resolver), m.Modifiers.Any(SyntaxKind.PublicKeyword), Kind(m, resolver))).ToArray();
        var publics = methods.Where(m => m.Public).ToArray();
        var shape = Source.TopLevel(type)
            && type.TypeParameterList == null
            && !type.Modifiers.Any(SyntaxKind.PartialKeyword)
            && publics.Length > 0;
        var component = shape && publics.All(m => m.Kind == MethodKind.Qualifying);
        string? exclusion = null;
        if (shape && !component && publics.All(m => m.Kind != MethodKind.Other))
        {
            exclusion = publics.All(m => m.Kind is MethodKind.Qualifying or MethodKind.DecimalOnly) ? "decimal"
                : publics.All(m => m.Kind is MethodKind.Qualifying or MethodKind.FloatingPointOnly) ? "floating"
                : "mixed";
        }
        return new ClassShape(
            component, !component && methods.Any(m => m.Kind == MethodKind.Qualifying), exclusion, methods);
    }

    private static MethodKind Kind(MethodDeclarationSyntax method, Resolver resolver)
    {
        if ((method.Body == null && method.ExpressionBody == null)
            || method.TypeParameterList != null
            || method.Modifiers.Any(m => m.Kind() is SyntaxKind.AbstractKeyword or SyntaxKind.ExternKeyword or SyntaxKind.AsyncKeyword)
            || method.ParameterList.Parameters.Any(p => p.Modifiers.Count > 0))
        {
            return MethodKind.Other;
        }
        var classes = method.ParameterList.Parameters.Select(p => p.Type).Prepend(method.ReturnType)
            .Select(t => t == null ? NumericClass.Other : resolver.Resolve(t).Class).ToHashSet();
        return classes.Contains(NumericClass.Other) ? MethodKind.Other
            : classes.Contains(NumericClass.Decimal) && classes.Contains(NumericClass.FloatingPoint) ? MethodKind.MixedNumeric
            : classes.Contains(NumericClass.Decimal) ? MethodKind.DecimalOnly
            : classes.Contains(NumericClass.FloatingPoint) ? MethodKind.FloatingPointOnly
            : MethodKind.Qualifying;
    }

    /// <summary>
    /// Registration 3.4: name, return type, parameter types and parameter names. Types compare by
    /// what they resolve to; a parameter's `ref`, `out` or `in` is part of its type.
    /// </summary>
    private static string Identity(MethodDeclarationSyntax m, Resolver resolver) =>
        resolver.Resolve(m.ReturnType).Name + " "
        + (m.ExplicitInterfaceSpecifier is { } e ? Source.Dotted(e.Name) + "." : "")
        + m.Identifier.ValueText + (m.TypeParameterList is { } p ? "`" + p.Parameters.Count : "")
        + "(" + string.Join(", ", m.ParameterList.Parameters.Select(q =>
            string.Concat(q.Modifiers.Select(x => x.ValueText + " "))
            + (q.Type == null ? "?" : resolver.Resolve(q.Type).Name) + " " + q.Identifier.ValueText)) + ")";

    public static bool SameBody(MethodDeclarationSyntax a, MethodDeclarationSyntax b)
    {
        var (x, y) = ((SyntaxNode?)a.Body ?? a.ExpressionBody, (SyntaxNode?)b.Body ?? b.ExpressionBody);
        return x == null || y == null
            ? x == y
            : SyntaxFactory.AreEquivalent(x, y, topLevel: false);
    }
}
