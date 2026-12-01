using System.Diagnostics;
using Calor.Compiler.Migration;
using Calor.Compiler.Migration.Project;
using Xunit;

namespace Calor.Compiler.Tests;

/// <summary>
/// #1782: a project with <c>Nullable</c> enabled and warnings as errors, holding one file
/// that converts natively, one that project-mode migration preserves whole and one that the
/// converter preserves as a whole unit. All use <c>?</c> annotations. Shared by the compiler
/// (migrate) and tasks (build) tests.
/// </summary>
internal static class PreservedSourceNullableFixture
{
    public const string ProjectFileName = "PreservedFixture.csproj";
    public const string NativeFileName = "Names.cs";
    public const string PreservedFileName = "ByReferenceStringComparer.cs";
    public const string PassthroughFileName = "DisposingSink.cs";

    /// <summary>Every source file, in the order written.</summary>
    public static readonly string[] SourceFileNames = [NativeFileName, PreservedFileName, PassthroughFileName];

    /// <summary>The project file; callers may add properties and items (each a full line).</summary>
    public static string ProjectXml(string additionalProperties = "", string additionalContent = "") =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
        "  <PropertyGroup>\n" +
        "    <TargetFramework>net10.0</TargetFramework>\n" +
        "    <Nullable>enable</Nullable>\n" +
        "    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n" +
        additionalProperties +
        "  </PropertyGroup>\n" +
        additionalContent +
        "</Project>\n";

    public const string NativeSource = """
        namespace Fixture;

        public static class Names
        {
            public static string? Find(string? value) => value;
        }
        """;

    // Reduced from Serilog's src/Serilog/Core/Pipeline/ByReferenceStringComparer.cs, which
    // the corpus check preserves whole (its native output reports CS0108).
    public const string PreservedSource = """
        using System.Collections;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;

        namespace Fixture.Pipeline;

        class ByReferenceStringComparer : IEqualityComparer, IEqualityComparer<string>
        {
            public static readonly ByReferenceStringComparer Instance = new();

            ByReferenceStringComparer()
            {
            }

            public new bool Equals(object? x, object? y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(object obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }

            public bool Equals(string? x, string? y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(string obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }
        """;

    // Reduced from Serilog's src/Serilog/Core/Sinks/DisposingAggregateSink.cs. The converter
    // itself preserves it as a whole unit (conditional-declaration-header), so the first
    // project check already compiles its exact original.
    public const string PassthroughSource = """
        using System;

        namespace Fixture.Sinks;

        sealed class DisposingSink : IDisposable
        #if FEATURE_ASYNCDISPOSABLE
            , IAsyncDisposable
        #endif
        {
            readonly IDisposable? _inner;

            public DisposingSink(IDisposable? inner)
            {
                _inner = inner;
            }

            public void Dispose() => _inner?.Dispose();
        }
        """;

    /// <summary>Writes the C# project, restores it and migrates it in project mode.</summary>
    public static async Task<MigrationReport> WriteAndMigrateAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var projectPath = Path.Combine(directory, ProjectFileName);
        await File.WriteAllTextAsync(projectPath, ProjectXml());
        await File.WriteAllTextAsync(Path.Combine(directory, NativeFileName), NativeSource);
        await File.WriteAllTextAsync(Path.Combine(directory, PreservedFileName), PreservedSource);
        await File.WriteAllTextAsync(Path.Combine(directory, PassthroughFileName), PassthroughSource);
        await RestoreAsync(projectPath);

        var migrator = new ProjectMigrator(
            new MigrationPlanOptions
            {
                Parallel = false,
                SkipAnalyze = true,
                SkipVerify = true,
                ValidateOutput = true
            });
        var plan = await migrator.CreatePlanAsync(projectPath, MigrationDirection.CSharpToCalor);
        return await migrator.ExecuteAsync(plan);
    }

    private static async Task RestoreAsync(string projectPath)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[]
        {
            "restore", projectPath, "--nologo", "--verbosity:quiet",
            "-nodeReuse:false", "-p:UseSharedCompilation=false"
        })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(
            process.ExitCode == 0,
            (await outputTask) + Environment.NewLine + await errorTask);
    }
}
