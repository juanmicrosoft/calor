using System.Text.Json;
using Calor.RoundTrip.Harness.Oracle;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Calor.RoundTrip.Harness.TaskGen;

internal static class GuardCensusCommand
{
    internal sealed record FileRow(string Path, string Class);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static async Task<int> Run(string[] args)
    {
        try
        {
            if (args is not [var project, var framework, var pin])
                throw new InvalidDataException("Expected <project.csproj> <framework> <source-commit>");
            var rows = JsonSerializer.Deserialize<FileRow[]>(Console.In.ReadToEnd(), Json)
                ?? throw new InvalidDataException("Missing per_file");
            var root = Directory.GetCurrentDirectory();
            var library = Path.GetDirectoryName(Path.GetFullPath(project))!;
            var config = new RoundTripConfig
            {
                ProjectName = Path.GetFileNameWithoutExtension(project),
                OriginalProjectPath = root,
                LibrarySourceRelativePath = Path.GetRelativePath(root, library),
                SolutionOrProjectFile = project,
                TargetFramework = framework,
                ExtraBuildProperties = "-p:NuGetAudit=false"
            };
            var files = Directory.EnumerateFiles(library, "*.cs", SearchOption.AllDirectories)
                .Where(path => IsLibraryFile(Path.GetRelativePath(library, path))).ToArray();
            var build = await SubjectBuild.CreateAsync(Path.GetFullPath(project), root, config, CancellationToken.None);
            if (build.TargetFramework != framework)
                throw new InvalidDataException($"Expected {framework}, got {build.TargetFramework}");
            var trees = build.Trees;
            var inputs = files.ToDictionary(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'),
                path => trees.TryGetValue(path, out var tree) ? tree :
                    throw new InvalidDataException($"Library file missing from {framework} compilation: {path}"));
            var classes = Join(inputs, rows, config.LibrarySourceRelativePath.Replace(Path.DirectorySeparatorChar, '/'),
                pin, out var outside, out var exclusions);
            var records = GuardCensus.Scan(build.OriginalCompilation(), inputs, classes);

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                records,
                out_of_scope = outside,
                default_exclusions = exclusions,
                total = records.Length,
                native = records.Count(g => g.FileStatus == "native"),
                liftable = records.Count(g => g.Liftable),
                liftable_wide = records.Count(g => g.LiftableWide),
                project_helpers = records.Select(g => g.Helper).OfType<string>().Distinct().Order(StringComparer.Ordinal)
            }, Json));
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or JsonException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static bool IsLibraryFile(string path) => !Path.IsPathRooted(path)
        && !path.Split(Path.DirectorySeparatorChar).Any(part => part is ".." or "bin" or "obj");

    internal static Dictionary<string, string> Join(IReadOnlyDictionary<string, SyntaxTree> inputs, FileRow[] rows,
        string library, string pin, out FileRow[] outside, out string[] exclusions)
    {
        bool InScope(FileRow row) => IsLibraryFile(Path.GetRelativePath(library, row.Path));
        outside = rows.Where(row => !InScope(row)).ToArray();
        var classes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows.Where(InScope))
            if (row.Class is not ("native" or "partly_preserved" or "whole_file_preserved")
                || !classes.TryAdd(row.Path, row.Class))
                throw new InvalidDataException($"Invalid or duplicate classification: {row.Path} ({row.Class})");
        var differences = inputs.Keys.ToHashSet(StringComparer.Ordinal);
        if (differences.Count == 0)
            throw new InvalidDataException("No library sources");
        differences.SymmetricExceptWith(classes.Keys);
        var omitted = new List<string>();
        if (library == "src/Serilog" && pin == "0597ddfbd4ec594d9c42edd745fe728a2198bad9")
        {
            VerifyMetadata("src/Serilog/GlobalUsings.cs", assembly: false);
            VerifyMetadata("src/Serilog/Properties/AssemblyInfo.cs", assembly: true);
        }
        exclusions = omitted.ToArray();
        if (differences.Count != 0)
            throw new InvalidDataException($"Unmatched library paths: {string.Join(", ", differences)}");
        return classes;

        void VerifyMetadata(string path, bool assembly)
        {
            if (!inputs.TryGetValue(path, out var tree))
                throw new InvalidDataException($"Missing required Serilog original: {path}");
            var root = tree.GetCompilationUnitRoot();
            if (root.ContainsDiagnostics || root.ContainsDirectives || root.Externs.Count != 0 || root.Members.Count != 0
                || root.AttributeLists.Any(list => list.Target?.Identifier.ValueText != "assembly")
                || (assembly ? root.AttributeLists.Count == 0 : root.AttributeLists.Count != 0 || root.Usings.Count == 0)
                || root.DescendantNodes().Any(node => node is AnonymousFunctionExpressionSyntax or ThrowExpressionSyntax))
                throw new InvalidDataException($"Unexpected Serilog metadata content: {path}");
            if (differences.Remove(path))
                omitted.Add(path);
        }
    }
}
