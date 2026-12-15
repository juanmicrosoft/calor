using System.CommandLine;
using System.Text;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Migration;
using Calor.Compiler.Formatting;

namespace Calor.Compiler.Commands;

/// <summary>
/// <c>calor fix --apply</c> applies the safe, deterministic patches that diagnostics
/// carry (<c>--dry-run</c> reports them without writing). <c>calor fix --migrate 0.32</c>
/// applies only the rules of the 0.32 breaking-window batch (#1806), never a safe patch.
/// The archived section-tag migrations (<c>--elide-call-closers</c>, <c>--heal-closers</c>)
/// were removed in 0.30 with the <c>§</c> syntax (#1598).
/// </summary>
public static class FixCommand
{
    public static Command Create()
    {
        var rootArgument = new Argument<string>("root")
        {
            Description = "Calor file or root directory (default: current directory)",
            DefaultValueFactory = _ => ".",
            Arity = ArgumentArity.ZeroOrOne
        };

        var applyOption = new Option<bool>("--apply") { Description = "Apply deterministic safe diagnostic patches" };
        var noImplicitSystemOption = new Option<bool>("--no-implicit-system") { Description = "Validate without the implicit System project import" };
        var dryRunOption = new Option<bool>("--dry-run", "-n")
        {
            Description = "Report what would change without writing files"
        };

        var formatOption = new Option<string>("--format", "-f")
        {
            Description = "Output format: text or json (envelope v1.1)",
            DefaultValueFactory = _ => "text"
        };

        var migrateOption = new Option<string?>("--migrate")
        {
            Description = $"Apply only the rules of a migration batch ({string.Join(", ", BreakingWindowRules.Batches.Keys)}) instead of safe patches"
        };
        var excludeFileOption = new Option<string?>("--exclude-file")
        {
            Description = "With --migrate: a file listing paths to skip, one per line (relative to that file; a trailing / names a directory)"
        };
        var fromOption = new Option<string?>("--from")
        {
            Description = "With --migrate: state that the input is source of this edition (0.30), for rules that give a spelling a new meaning"
        };
        var stdinOption = new Option<bool>("--stdin")
        {
            Description = "With --migrate: read one module on standard input and write the rewritten module to standard output"
        };

        var command = new Command("fix", "Apply safe diagnostic patches, or migrate a breaking-window batch")
        {
            rootArgument,
            applyOption,
            noImplicitSystemOption,
            dryRunOption,
            formatOption,
            migrateOption,
            excludeFileOption,
            fromOption,
            stdinOption,
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var json = string.Equals(parseResult.GetValue(formatOption), "json", StringComparison.OrdinalIgnoreCase);
            var batch = parseResult.GetValue(migrateOption);
            var migrateOnly = parseResult.GetValue(stdinOption) || parseResult.GetValue(excludeFileOption) != null
                || parseResult.GetValue(fromOption) != null;
            if (batch != null || migrateOnly)
            {
                var usage = batch == null ? "--stdin, --exclude-file and --from require --migrate"
                    : parseResult.GetValue(applyOption) ? "--migrate applies only batch rules; do not combine it with --apply"
                    : !BreakingWindowRules.Batches.ContainsKey(batch) ? $"unknown batch '{batch}'; expected one of {string.Join(", ", BreakingWindowRules.Batches.Keys)}"
                    : parseResult.GetValue(fromOption) is { } from && from != "0.30" ? $"unknown edition '{from}' for --from; expected 0.30"
                    : null;
                if (usage != null)
                {
                    EmitErrorEnvelope(json, DiagnosticCode.CliUsageError, usage, filePath: null);
                    Console.Error.WriteLine(usage);
                    return 2;
                }
                var batchOptions = new BatchOptions
                {
                    StatedOldSource = parseResult.GetValue(fromOption) != null,
                    CompilationOptions = new CompilationOptions
                    {
                        IncludeImplicitSystemUsing = !parseResult.GetValue(noImplicitSystemOption)
                    },
                };
                if (parseResult.GetValue(stdinOption))
                    return await MigrateTextAsync(Console.In, Console.Out, Console.Error, BreakingWindowRules.Batches[batch!], batchOptions);
                return await MigrateAsync(parseResult.GetValue(rootArgument)!, parseResult.GetValue(excludeFileOption),
                    parseResult.GetValue(dryRunOption), json, BreakingWindowRules.Batches[batch!], batchOptions, Console.Out, Console.Error);
            }
            if (!parseResult.GetValue(applyOption))
            {
                const string message = "specify --apply";
                EmitErrorEnvelope(json, DiagnosticCode.CliUsageError, message, filePath: null);
                Console.Error.WriteLine(message);
                return 2;
            }
            return await ApplyDiagnosticsAsync(
                parseResult.GetValue(rootArgument)!,
                parseResult.GetValue(dryRunOption), json,
                !parseResult.GetValue(noImplicitSystemOption));
        });

        return command;
    }

    /// <summary>
    /// Envelope mode (--format json): stdout carries exactly one document,
    /// always — including early-exit error paths, which get a CLI-band
    /// diagnostic (Calor1310 missing input, Calor1311 usage error).
    /// </summary>
    private static void EmitErrorEnvelope(bool json, string code, string message, string? filePath)
    {
        if (!json)
        {
            return;
        }
        Console.WriteLine(EnvelopeWriter.Serialize("fix", null,
            [new Diagnostic(code, DiagnosticSeverity.Error, message, filePath, line: 1, column: 1)]));
    }

    private static async Task<int> ApplyDiagnosticsAsync(string target, bool dryRun, bool json,
        bool includeImplicitSystemUsing)
    {
        var diagnostics = new DiagnosticBag();
        var changedFiles = 0;
        var editsApplied = 0;
        try
        {
            var fullPath = Path.GetFullPath(target);
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                diagnostics.Add(new Diagnostic(DiagnosticCode.CliInputNotFound, DiagnosticSeverity.Error,
                    "Input path not found", fullPath, 1, 1));
            }
            else
            {
                var paths = File.Exists(fullPath) ? [fullPath]
                    : EnumerateCalrFiles(new DirectoryInfo(fullPath)).Order(StringComparer.Ordinal).ToArray();
                if (paths.Length == 0 || paths.Any(path => !path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Expected a .calr file or a directory containing .calr files.");

                foreach (var path in paths)
                {
                    var snapshot = await SourceFileSnapshot.ReadAsync(path);
                    var fixedSource = DiagnosticFixes.Repair(snapshot.Text, snapshot.Path,
                        new CompilationOptions { IncludeImplicitSystemUsing = includeImplicitSystemUsing },
                        out var result, out var applied);
                    if (fixedSource != snapshot.Text)
                    {
                        if (!dryRun)
                        {
                            await SafeSourceFile.WriteParsedAsync(snapshot, fixedSource, persisted =>
                            {
                                if (!string.Equals(persisted, fixedSource, StringComparison.Ordinal))
                                    throw new InvalidDataException("Persisted source does not match the validated patch.");
                            });
                        }
                        changedFiles++;
                        editsApplied += applied;
                    }
                    // A preview describes the unchanged disk, not a fictional successful repair.
                    if (dryRun)
                        result = Program.Compile(snapshot.Text, snapshot.Path);
                    diagnostics.AddRange(result.Diagnostics);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            diagnostics.Add(new Diagnostic(DiagnosticCode.CliInternalError, DiagnosticSeverity.Error,
                $"Fix failed: {ex.Message}", target, 1, 1));
        }

        if (json)
            Console.WriteLine(EnvelopeWriter.Serialize("fix",
                new { operation = "apply", dryRun, changedFiles, editsApplied }, diagnostics));
        else
        {
            foreach (var diagnostic in diagnostics)
                Console.Error.WriteLine(diagnostic);
            Console.WriteLine($"fix: {(dryRun ? "[dry-run] " : "")}files_changed={changedFiles} edits={editsApplied} errors={diagnostics.Errors.Count} warnings={diagnostics.Warnings.Count}");
        }
        return diagnostics.HasErrors ? 1 : 0;
    }

    /// <summary>
    /// Text mode: one complete module on <paramref name="input"/>, the rewritten module on
    /// <paramref name="output"/>. A refused or failed module writes nothing to the output.
    /// </summary>
    internal static async Task<int> MigrateTextAsync(TextReader input, TextWriter output, TextWriter error,
        IReadOnlyList<BatchRule> rules, BatchOptions options)
    {
        var source = await input.ReadToEndAsync();
        var result = BreakingWindowRewriter.Rewrite(source, "stdin.calr", rules, options);
        foreach (var site in result.Sites)
            error.WriteLine($"report stdin:{site.Line}:{site.Column}: [{site.RuleId}] {site.Message}");
        if (result.Status is BatchFileStatus.Skipped or BatchFileStatus.Failed)
        {
            error.WriteLine($"{(result.Status == BatchFileStatus.Skipped ? "skip" : "fail")} stdin: {result.Reason}");
            return 1;
        }
        await output.WriteAsync(result.Text);
        await output.FlushAsync();
        return 0;
    }

    /// <summary>The name of the batch whose table <paramref name="rules"/> is; "custom" for any other list.</summary>
    internal static string BatchName(IReadOnlyList<BatchRule> rules)
        => BreakingWindowRules.Batches.FirstOrDefault(pair => ReferenceEquals(pair.Value, rules)).Key ?? "custom";

    /// <summary>
    /// Batch mode: applies the batch rules to every <c>.calr</c> file under <paramref name="target"/>,
    /// except paths on the legacy-dialect allowlist and in the exclusion file.
    /// </summary>
    internal static async Task<int> MigrateAsync(string target, string? excludeFile, bool dryRun, bool json,
        IReadOnlyList<BatchRule> rules, BatchOptions options, TextWriter output, TextWriter error)
    {
        var diagnostics = new DiagnosticBag();
        var files = new List<object>();
        var skipped = new List<(string Path, string Reason)>();
        var sites = new List<(string Path, BatchSite Site)>();
        var edits = rules.ToDictionary(r => r.Id, _ => 0, StringComparer.Ordinal);
        var filesByRule = rules.ToDictionary(r => r.Id, _ => 0, StringComparer.Ordinal);
        var changedFiles = 0;
        var failed = 0;
        var lines = new List<string>();
        try
        {
            var fullPath = Path.GetFullPath(target);
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                throw new FileNotFoundException("Input path not found", fullPath);
            var baseDirectory = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath)!;
            string Display(string path) => Path.GetRelativePath(baseDirectory, path).Replace('\\', '/');

            var exclusions = new List<(string Path, bool Directory, string Reason)>();
            if (excludeFile != null)
                exclusions.AddRange(ReadExclusionFile(Path.GetFullPath(excludeFile)));
            exclusions.AddRange(ReadLegacyDialectRegistry(baseDirectory));

            var paths = File.Exists(fullPath) ? [fullPath]
                : EnumerateCalrFiles(new DirectoryInfo(fullPath)).Order(StringComparer.Ordinal).ToArray();
            if (paths.Any(path => !path.EndsWith(".calr", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Expected a .calr file or a directory containing .calr files.");

            var comparer = Incremental.BuildStateCache.GetPathComparer();
            foreach (var path in paths)
            {
                var exclusion = exclusions.FirstOrDefault(e => e.Directory
                    ? path.StartsWith(e.Path, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                    : comparer.Equals(path, e.Path));
                if (exclusion.Reason != null)
                {
                    skipped.Add((Display(path), exclusion.Reason));
                    continue;
                }

                var snapshot = await SourceFileSnapshot.ReadAsync(path);
                var result = BreakingWindowRewriter.Rewrite(snapshot.Text, snapshot.Path, rules, options);
                foreach (var site in result.Sites)
                    sites.Add((Display(path), site));
                switch (result.Status)
                {
                    case BatchFileStatus.Skipped:
                        skipped.Add((Display(path), result.Reason!));
                        continue;
                    case BatchFileStatus.Failed:
                        failed++;
                        diagnostics.Add(new Diagnostic(DiagnosticCode.CliInternalError, DiagnosticSeverity.Error,
                            $"Migration failed: {result.Reason}", path, 1, 1));
                        continue;
                    case BatchFileStatus.Rewritten:
                        if (!dryRun)
                        {
                            await SafeSourceFile.WriteParsedAsync(snapshot, result.Text, persisted =>
                            {
                                if (!string.Equals(persisted, result.Text, StringComparison.Ordinal))
                                    throw new InvalidDataException("Persisted source does not match the rewritten module.");
                            });
                        }
                        changedFiles++;
                        var perRule = result.EditsByRule.Where(e => e.Value > 0).ToDictionary(e => e.Key, e => e.Value);
                        foreach (var (rule, count) in perRule)
                        {
                            edits[rule] += count;
                            filesByRule[rule]++;
                        }
                        files.Add(new { path = Display(path), edits = perRule });
                        lines.Add($"{(dryRun ? "would rewrite" : "rewrote")} {Display(path)}: "
                            + string.Join(" ", perRule.Select(e => $"{e.Key}={e.Value}")));
                        break;
                }
            }
            foreach (var group in sites.GroupBy(s => s.Site.RuleId))
                filesByRule[group.Key] = group.Select(s => s.Path).Distinct().Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or System.Text.Json.JsonException)
        {
            var code = ex is FileNotFoundException ? DiagnosticCode.CliInputNotFound : DiagnosticCode.CliInternalError;
            diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, $"Migration failed: {ex.Message}", target, 1, 1));
        }

        if (json)
        {
            output.WriteLine(EnvelopeWriter.Serialize("fix", new
            {
                operation = "migrate",
                batch = BatchName(rules),
                dryRun,
                changedFiles,
                editsApplied = edits.Values.Sum(),
                rules = rules.Select(r => new
                {
                    id = r.Id,
                    row = r.Row,
                    kind = r.Kind == BatchRuleKind.ReportOnly ? "report-only" : "rewrite",
                    edits = edits[r.Id],
                    files = filesByRule[r.Id],
                    sites = sites.Count(s => s.Site.RuleId == r.Id),
                }),
                files,
                skipped = skipped.Select(s => new { path = s.Path, reason = s.Reason }),
                reports = sites.Select(s => new { path = s.Path, line = s.Site.Line, column = s.Site.Column, rule = s.Site.RuleId, message = s.Site.Message }),
            }, diagnostics));
        }
        else
        {
            foreach (var line in lines)
                output.WriteLine(line);
            foreach (var (path, reason) in skipped)
                output.WriteLine($"skip {path}: {reason}");
            foreach (var (path, site) in sites)
                output.WriteLine($"report {path}:{site.Line}:{site.Column}: [{site.RuleId}] {site.Message}");
            foreach (var diagnostic in diagnostics)
                error.WriteLine(diagnostic);
            foreach (var rule in rules)
            {
                output.WriteLine(rule.Kind == BatchRuleKind.ReportOnly
                    ? $"rule {rule.Id} (report-only): sites={sites.Count(s => s.Site.RuleId == rule.Id)} files={filesByRule[rule.Id]}"
                    : $"rule {rule.Id}: edits={edits[rule.Id]} files={filesByRule[rule.Id]}");
            }
            output.WriteLine($"fix --migrate {BatchName(rules)}: {(dryRun ? "[dry-run] " : "")}files_changed={changedFiles} "
                + $"edits={edits.Values.Sum()} skipped={skipped.Count} reported={sites.Count} failed={failed}");
        }
        return diagnostics.HasErrors ? 1 : 0;
    }

    /// <summary>
    /// One path per line, relative to the exclusion file's directory. A trailing <c>/</c>
    /// names a directory; blank lines and lines starting with <c>#</c> are ignored.
    /// </summary>
    private static IEnumerable<(string Path, bool Directory, string Reason)> ReadExclusionFile(string file)
    {
        if (!File.Exists(file))
            throw new FileNotFoundException("Exclusion file not found", file);
        var directory = Path.GetDirectoryName(file)!;
        foreach (var raw in File.ReadAllLines(file))
        {
            var entry = raw.Trim();
            if (entry.Length == 0 || entry.StartsWith('#'))
                continue;
            yield return ToExclusion(directory, entry, $"excluded by {Path.GetFileName(file)}");
        }
    }

    internal const string LegacyDialectRegistry = "tests/TestData/ActiveSyntax/inputs.json";

    /// <summary>
    /// The legacy-dialect allowlist (#1763) of the enclosing repository, found by walking up
    /// from <paramref name="start"/>. Its files must stay byte-identical. A prefix entry selects
    /// the registered <c>originalPaths</c> under it, as <c>scripts/check_legacy_dialects.py</c> reads it.
    /// </summary>
    private static IEnumerable<(string Path, bool Directory, string Reason)> ReadLegacyDialectRegistry(string start)
    {
        var directory = new DirectoryInfo(start);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, LegacyDialectRegistry)))
            directory = directory.Parent;
        if (directory == null)
            yield break;

        using var registry = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(directory.FullName, LegacyDialectRegistry)));
        if (!registry.RootElement.TryGetProperty("legacyDialects", out var groups))
            yield break;
        var originals = registry.RootElement.TryGetProperty("originalPaths", out var list)
            ? list.EnumerateArray().Select(p => p.GetString()!).ToList()
            : [];
        foreach (var group in groups.EnumerateArray())
        {
            var reason = $"legacy-dialect allowlist ({group.GetProperty("class").GetString()}, "
                + $"{group.GetProperty("dialect").GetString()})";
            var selected = group.TryGetProperty("originalPrefix", out var prefix)
                ? originals.Where(p => p.StartsWith(prefix.GetString()!, StringComparison.Ordinal))
                : group.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!);
            foreach (var path in selected)
                yield return ToExclusion(directory.FullName, path, reason);
        }
    }

    private static (string Path, bool Directory, string Reason) ToExclusion(string root, string entry, string reason)
    {
        var isDirectory = entry.EndsWith('/');
        var full = Path.GetFullPath(Path.Combine(root, entry.TrimEnd('/')));
        return (isDirectory ? full + Path.DirectorySeparatorChar : full, isDirectory, reason);
    }

    private static IEnumerable<string> EnumerateCalrFiles(DirectoryInfo root)
    {
        return Directory.EnumerateFiles(root.FullName, "*.calr", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }
}
