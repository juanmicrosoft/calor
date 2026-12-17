using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Reflection;
using System.Security.Cryptography;
using Calor.Compiler.Binding;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Formatting;
using Calor.Compiler.Parsing;

namespace Calor.RoundTrip.Harness;

/// <summary>
/// Generates Markdown and JSON reports from round-trip results.
/// </summary>
public static class ReportGenerator
{
    internal static int LintCanonical(string directory, string sdk, TextWriter output)
    {
        if (sdk is not ("10" or "11"))
            throw new ArgumentException("Expected --sdk 10 or 11.");

        var failed = false;
        output.WriteLine("| Default conversion | Linted | Whole-file preserved | Calor1305 | Calor1306 | Excluded before conversion |");
        output.WriteLine("|---|---:|---:|---:|---:|---:|");
        foreach (var project in ProjectConfigs.KnownProjects)
        {
            if (sdk == "10" && ProjectConfigs.Net11Projects.Contains(project))
            {
                output.WriteLine($"| {project} (requires SDK 11) | N/A | N/A | N/A | N/A | N/A |");
                continue;
            }

            var path = Path.Combine(directory, $"{project}-roundtrip.json");
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var report = document.RootElement;
            if (report.GetProperty("project").GetString() != project
                || report.GetProperty("conversion_mode").GetString() != "default")
                throw new InvalidDataException($"{path}: expected default conversion for {project}");

            // Recovery and compilation status do not describe the original converter output.
            var evidence = report.GetProperty("evidence");
            var inputs = evidence.GetProperty("Inputs");
            var pending = inputs.EnumerateArray()
                .Where(input => !input.GetProperty("Excluded").GetBoolean())
                .ToDictionary(input => input.GetProperty("Path").GetString()!, StringComparer.Ordinal);
            if (!evidence.GetProperty("InventoryComplete").GetBoolean() || pending.Count == 0)
                throw new InvalidDataException($"{project}: incomplete conversion inventory");
            var excluded = inputs.GetArrayLength() - pending.Count;

            int linted = 0, preserved = 0;
            var counts = new Dictionary<string, int>();
            foreach (var file in report.GetProperty("file_detail").EnumerateArray())
            {
                var name = file.GetProperty("path").GetString()!;
                var candidate = file.GetProperty("candidate");
                if (!pending.Remove(name, out var input)
                    || candidate.GetProperty("FileId").GetString() != input.GetProperty("FileId").GetString()
                    || !candidate.TryGetProperty("ConvertedCalor", out var converted)
                    || converted.GetString() is not { } source || string.IsNullOrWhiteSpace(source)
                    || candidate.GetProperty("ConvertedCalorSha256").GetString() != Hash(source))
                    throw new InvalidDataException($"{project}/{name}: unexpected or incomplete candidate");

                var diagnostics = new DiagnosticBag();
                diagnostics.SetFilePath(name);
                var tokens = new Lexer(source, diagnostics).TokenizeAllForParser();
                var module = new Parser(tokens, diagnostics).Parse();
                if (diagnostics.HasErrors)
                    throw new InvalidDataException($"{project}/{name}: {string.Join("; ", diagnostics.Errors)}");
                if (CSharpEmitter.GetWholeCompilationUnitInterop(module) != null)
                {
                    preserved++;
                    continue;
                }

                linted++;
                foreach (var finding in LosslessSourceDocument.DiagnoseCanonicalUsage(source, name, module))
                {
                    Console.Error.WriteLine($"{project}/{name}:{finding.Span.Line}: {finding.Code}: {finding.Message}");
                    counts[finding.Code] = counts.GetValueOrDefault(finding.Code) + 1;
                    failed = true;
                }
            }
            if (pending.Count != 0)
                throw new InvalidDataException($"{project}: missing candidates for {string.Join(", ", pending.Keys)}");
            output.WriteLine($"| {project} | {linted} | {preserved} | {counts.GetValueOrDefault(DiagnosticCode.LintConditionalReturn)}"
                + $" | {counts.GetValueOrDefault(DiagnosticCode.LintPreferMatch)} | {excluded} |");
        }
        return failed ? 1 : 0;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Stable lower-case leg name used in JSON reports, file names and CI (#1586).</summary>
    public static string ConversionModeName(HarnessConversionMode mode) => mode switch
    {
        HarnessConversionMode.Default => "default",
        _ => "lossy",
    };

    private static string ConversionModeDescription(HarnessConversionMode mode) => mode switch
    {
        HarnessConversionMode.Default => "the options `calor convert` builds with no flags: Lossless, all preprocessor branches preserved, passthrough off",
        _ => "Lossy, active preprocessor branch per project context, passthrough on",
    };

    public static string GenerateMarkdown(RoundTripReport report)
    {
        var sb = new StringBuilder();
        var verdict = GetVerdict(report);

        sb.AppendLine($"# {report.ProjectName} — Round-Trip Verification Report");
        sb.AppendLine();
        sb.AppendLine($"**Conversion mode:** {ConversionModeName(report.ConversionMode)} ({ConversionModeDescription(report.ConversionMode)})");
        if (report.StrictCompile)
            sb.AppendLine("**Calor compile:** strict (default contract mode, effects enforced)");
        sb.AppendLine($"**Calor Version:** {report.CalorVersion}");
        sb.AppendLine($"**Date:** {report.StartedAt:yyyy-MM-dd}");
        sb.AppendLine($"**Duration:** {report.Duration.TotalSeconds:F1}s");
        sb.AppendLine($"**Verdict:** {verdict}");
        if (report.Evidence is { } evidence)
        {
            sb.AppendLine($"**Nullability acceptance:** {evidence.Acceptance} (not the legacy fidelity verdict)");
            sb.AppendLine($"**Evidence run:** `{evidence.RunId}`; inventory complete: {evidence.InventoryComplete}");
            sb.AppendLine($"**Subject-test retry rule:** {evidence.RetryRule}");
            sb.AppendLine($"**Declared attempts per leg:** {evidence.DeclaredTestAttemptsPerLeg}");
            foreach (var limitation in evidence.Limitations.Concat(evidence.Failures))
                sb.AppendLine($"- {limitation}");
        }
        sb.AppendLine();
        var gateFailures = RoundTripExitPolicy.GetFailureReasons(report);
        if (gateFailures.Count > 0)
        {
            sb.AppendLine("**Blocking gate failures:**");
            foreach (var reason in gateFailures)
                sb.AppendLine($"- {reason}");
            sb.AppendLine();
        }

        // Pipeline Summary
        sb.AppendLine("## Pipeline Summary");
        sb.AppendLine();
        sb.AppendLine("| Stage | Result |");
        sb.AppendLine("|-------|--------|");

        if (report.Baseline != null)
            sb.AppendLine($"| Baseline tests | {report.Baseline.Passed} passed, {report.Baseline.Failed} failed, {report.Baseline.Skipped} skipped |");

        var replaced = report.FileResults.Count(f => f.Status == FileStatus.Replaced);
        var totalFiles = report.Fidelity?.Coverage.TotalConvertibleFiles
            ?? report.FileResults.Count + report.ExcludedFileCount;
        var pct = totalFiles > 0 ? (double)replaced / totalFiles * 100 : 0;
        sb.AppendLine($"| Files converted | {replaced}/{totalFiles} ({pct:F1}%) |");
        sb.AppendLine($"| Files reverted by recovery | {report.FileResults.Count(f => f.Status == FileStatus.Reverted)} |");
        sb.AppendLine($"| Files with interop blocks | {report.FileResults.Count(f => f.InteropBlocks > 0)} |");

        if (report.BuildResult != null)
            sb.AppendLine($"| Build after replacement | {(report.BuildResult.Succeeded ? "Success" : "FAILED")} |");

        if (report.RoundTripTests != null)
            sb.AppendLine($"| Round-trip tests | {report.RoundTripTests.Passed} passed, {report.RoundTripTests.Failed} failed, {report.RoundTripTests.Skipped} skipped |");

        if (report.Comparison != null)
        {
            var ignored = report.Comparison.IgnoredFlakyRegressions.Count;
            var ignoredNote = ignored == 0
                ? ""
                : $" ({ignored} ignored upstream flake{(ignored == 1 ? "" : "s")})";
            sb.AppendLine($"| Regressions | **{report.Comparison.Regressions.Count}**{ignoredNote} |");
            if (report.Comparison.IgnoredFlakyBaselineFailures.Count > 0)
                sb.AppendLine($"| Baseline failures ignored as upstream flakes | {report.Comparison.IgnoredFlakyBaselineFailures.Count} |");
        }

        sb.AppendLine();

        // Fidelity dimensions — suppressed for an inconclusive (unattributable build
        // failure) run: the coverage fraction would be spuriously inflated, so we emit a
        // clear notice instead of a number.
        if (report.Inconclusive)
        {
            sb.AppendLine("## Fidelity — INCONCLUSIVE");
            sb.AppendLine();
            sb.AppendLine($"No coverage fraction is reported: {report.InconclusiveReason}");
            sb.AppendLine();
        }
        else if (report.Fidelity != null)
        {
            var cov = report.Fidelity.Coverage;
            var build = report.Fidelity.Build;
            var tests = report.Fidelity.Tests;

            sb.AppendLine("## Fidelity (separated verdict dimensions)");
            sb.AppendLine();
            sb.AppendLine("### Conversion Coverage");
            sb.AppendLine();
            sb.AppendLine("| Metric | Value |");
            sb.AppendLine("|--------|-------|");
            sb.AppendLine($"| Coverage (converted-and-kept / total) | **{cov.CoverageFraction:P1}** ({cov.ConvertedNative + cov.ConvertedWithLosses}/{cov.TotalConvertibleFiles}) |");
            sb.AppendLine($"| Converted natively (zero losses) | {cov.ConvertedNative} ({cov.NativeFraction:P1}) |");
            sb.AppendLine($"| Converted with losses | {cov.ConvertedWithLosses} |");
            sb.AppendLine($"| Reverted by recovery (coverage failures) | {cov.Reverted} |");
            sb.AppendLine($"| Failed conversion | {cov.FailedConversion} |");
            sb.AppendLine($"| Excluded by pattern (coverage failures in denominator) | {cov.ExcludedFiles} |");
            sb.AppendLine($"| Minimum total coverage | {report.MinimumCoverageFraction:P1} |");
            sb.AppendLine($"| Minimum native coverage | {report.MinimumNativeFraction:P1} |");
            sb.AppendLine($"| Interop blocks (raw C# preserved) | {cov.TotalInteropBlocks} |");
            sb.AppendLine($"| Distinct semantic gaps | {cov.DistinctGaps.Count} |");
            if (cov.LossKindCounts.Count > 0)
            {
                var kinds = string.Join(", ", cov.LossKindCounts
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key}: {kv.Value}"));
                sb.AppendLine($"| Loss ledger by kind | {kinds} |");
            }
            if (cov.DistinctGaps.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Gap features: " + string.Join(", ", cov.DistinctGaps.Take(30).Select(g => $"`{g}`")));
                if (cov.DistinctGaps.Count > 30)
                    sb.AppendLine($"... and {cov.DistinctGaps.Count - 30} more");
            }
            sb.AppendLine();
            sb.AppendLine("### Build Outcome");
            sb.AppendLine();
            sb.AppendLine($"- Baseline succeeded: {build.BaselineSucceeded}");
            sb.AppendLine($"- Round-trip succeeded: {build.Succeeded} (exit {build.ExitCode})");
            sb.AppendLine($"- Files reverted to reach this outcome: {build.RecoveryRevertedFiles}");
            sb.AppendLine($"- Build errors: {build.ErrorCount}");
            sb.AppendLine();
            sb.AppendLine("### Test Outcome");
            sb.AppendLine();
            sb.AppendLine($"- Baseline: {tests.BaselinePassed}/{tests.BaselineTotal} passed ({tests.BaselineTrxFiles} TRX file(s){(tests.BaselineUsedConsoleFallback ? ", console fallback" : "")})");
            sb.AppendLine($"- Round-trip: {tests.RoundTripPassed}/{tests.RoundTripTotal} passed ({tests.RoundTripTrxFiles} TRX file(s){(tests.RoundTripUsedConsoleFallback ? ", console fallback" : "")})");
            sb.AppendLine($"- Test inventory delta: {tests.InventoryDelta:+0;-0;0}");
            var regressionCount = report.Comparison?.FormatRegressionCount() ?? tests.Regressions.ToString();
            sb.AppendLine($"- Regressions: {regressionCount}; new passes: {tests.NewPasses}; status: {tests.ComparisonStatus}");
            if (tests.IgnoredFlakyBaselineFailures > 0)
                sb.AppendLine($"- Baseline failures ignored as upstream flakes: {tests.IgnoredFlakyBaselineFailures}");
            sb.AppendLine();
        }

        // File-by-file results
        sb.AppendLine("## File-by-File Results");
        sb.AppendLine();
        sb.AppendLine("| File | Status | Context mode | Contexts | Conv. Rate | Losses | Interop | Gaps | Errors |");
        sb.AppendLine("|------|--------|--------------|----------|-----------|--------|---------|------|--------|");

        foreach (var file in report.FileResults.OrderBy(f => f.FilePath))
        {
            var statusEmoji = file.Status switch
            {
                FileStatus.Replaced => "Replaced",
                FileStatus.ConversionFailed => "Conv. Failed",
                FileStatus.ConversionTimedOut => "Conv. Timed Out",
                FileStatus.EmitSyntaxError => "Emit Error",
                FileStatus.EmitCompilationError => "Emit Compilation Error",
                FileStatus.CompileError => "Compile Error",
                FileStatus.Crashed => "Crashed",
                FileStatus.Excluded => "Excluded",
                FileStatus.Reverted => "REVERTED",
                FileStatus.NotAttempted => "Not Attempted",
                _ => "Unknown",
            };
            var errors = file.Errors.Count > 0 ? file.Errors.First().Truncate(80) : "-";
            var gaps = file.Gaps.Count > 0 ? string.Join("; ", file.Gaps.Take(3)) + (file.Gaps.Count > 3 ? $"; +{file.Gaps.Count - 3}" : "") : "-";
            sb.AppendLine($"| {file.FilePath} | {statusEmoji} | {file.ContextSelectionMode ?? "-"} | {file.ValidatedContexts.Count} | {file.ConversionRate:F0}% | {file.LossCount} | {file.InteropBlocks} | {gaps} | {errors} |");
        }

        sb.AppendLine();
        if (report.FileResults.Any(file => file.Candidate is not null))
        {
            sb.AppendLine("## Candidate diagnostics (retained before recovery)");
            sb.AppendLine();
            sb.AppendLine("Coordinates are one-based UTF-16 line/column; offsets are zero-based UTF-16. "
                + "ConvertedCalor coordinates do not address the original C# despite a shared path. "
                + "Analysis rows are independent observations, not production rejection or proof of resolution.");
            sb.AppendLine();
            sb.AppendLine("| File | Phase | Source | Code | Severity | Line:column | Binding disposition |");
            sb.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var file in report.FileResults)
            foreach (var diagnostic in (file.Candidate?.Diagnostics ?? [])
                .Concat(file.Candidate?.AnalysisDiagnostics ?? []))
            {
                sb.AppendLine($"| {file.FilePath} | {diagnostic.Phase} | {diagnostic.SourceKind} | "
                    + $"{diagnostic.Code ?? "(not supplied)"} | {diagnostic.Severity} | "
                    + $"{diagnostic.Line}:{diagnostic.Column} | {diagnostic.BindingDisposition ?? "-"} |");
            }
            sb.AppendLine();
        }

        // Regression analysis
        if (report.Comparison is { Regressions.Count: > 0 })
        {
            sb.AppendLine("## Regressions");
            sb.AppendLine();
            sb.AppendLine($"{report.Comparison.Regressions.Count} test(s) that passed in baseline now fail after round-trip:");
            sb.AppendLine();

            foreach (var reg in report.Comparison.Regressions.Take(50))
            {
                sb.AppendLine($"- **{reg.TestName}**");
                if (reg.ErrorMessage != null)
                    sb.AppendLine($"  > {reg.ErrorMessage.Truncate(200)}");
            }

            if (report.Comparison.Regressions.Count > 50)
                sb.AppendLine($"\n... and {report.Comparison.Regressions.Count - 50} more");
        }
        else if (report.Comparison is { Status: ComparisonStatus.Pass })
        {
            sb.AppendLine("## Regression Analysis");
            sb.AppendLine();
            sb.AppendLine("No regressions detected. All previously-passing tests continue to pass.");
        }

        // Known-flake regressions that were excluded from the gate verdict.
        // Surfaced explicitly so drift on upstream-flake tests stays visible.
        if (report.Comparison is { IgnoredFlakyRegressions.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## Upstream Flake Regressions (Not Blocking)");
            sb.AppendLine();
            sb.AppendLine(
                $"{report.Comparison.IgnoredFlakyRegressions.Count} test(s) regressed but are in the project's known-flake list; " +
                "the gate does not block on them. See `RoundTripConfig.ExpectedFlakyTestFullyQualifiedNames` for provenance.");
            sb.AppendLine();
            foreach (var reg in report.Comparison.IgnoredFlakyRegressions.Take(50))
            {
                sb.AppendLine($"- **{reg.FullyQualifiedName}**");
                if (reg.ErrorMessage != null)
                    sb.AppendLine($"  > {reg.ErrorMessage.Truncate(200)}");
            }
        }

        // Known-flake failures in the BASELINE leg. These explain a non-zero
        // baseline exit code without blocking, and are listed so nobody mistakes
        // a tolerated baseline for a clean one.
        if (report.Comparison is { IgnoredFlakyBaselineFailures.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## Upstream Flake Baseline Failures (Not Blocking)");
            sb.AppendLine();
            sb.AppendLine(
                $"{report.Comparison.IgnoredFlakyBaselineFailures.Count} test(s) failed in the baseline run but are in the project's known-flake list; " +
                "the baseline exit code is tolerated and the comparison still ran. See `RoundTripConfig.ExpectedFlakyTestFullyQualifiedNames` for provenance.");
            sb.AppendLine();
            foreach (var failure in report.Comparison.IgnoredFlakyBaselineFailures.Take(50))
            {
                sb.AppendLine($"- **{failure.FullyQualifiedName}**");
                if (failure.ErrorMessage != null)
                    sb.AppendLine($"  > {failure.ErrorMessage.Truncate(200)}");
            }
        }

        sb.AppendLine();

        // Pre-existing failures
        if (report.Comparison is { PreExistingFailures: > 0 })
        {
            sb.AppendLine("## Pre-Existing Failures (not caused by conversion)");
            sb.AppendLine();
            sb.AppendLine($"{report.Comparison.PreExistingFailures} test(s) were already failing in the unmodified project.");
        }

        // Build errors
        if (report.BuildResult is { Succeeded: false, Errors.Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## Build Errors");
            sb.AppendLine();
            foreach (var error in report.BuildResult.Errors.Take(30))
            {
                sb.AppendLine($"- {error.Truncate(200)}");
            }
        }

        // Bisect results
        if (report.BisectResults is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## Bisect Results");
            sb.AppendLine();
            sb.AppendLine("Files identified as causing regressions:");
            sb.AppendLine();

            foreach (var (file, tests) in report.BisectResults)
            {
                sb.AppendLine($"- **{file}** caused {tests.Count} regression(s):");
                foreach (var test in tests.Take(10))
                    sb.AppendLine($"  - {test}");
            }
        }

        return sb.ToString();
    }

    public static string GenerateJson(RoundTripReport report)
    {
        var summary = new
        {
            report_schema_version = 2,
            project = report.ProjectName,
            conversion_mode = ConversionModeName(report.ConversionMode),
            strict_compile = report.StrictCompile,
            calor_version = report.CalorVersion,
            timestamp = report.StartedAt.ToString("o"),
            duration_seconds = report.Duration.TotalSeconds,
            verdict = report.Inconclusive
                ? "inconclusive"
                : RoundTripExitPolicy.IsFailure(report) ? "fail" : "pass",
            gate_failures = RoundTripExitPolicy.GetFailureReasons(report),
            evidence = report.Evidence,
            evidence_counts = report.Evidence is null ? null : new
            {
                inventory = report.Evidence.Inputs.Count,
                attempted = report.FileResults.Count(f => f.Candidate?.Attempted == true),
                context_resolved = report.FileResults.Count(f => f.Candidate?.ContextResolution == "Resolved"),
                semantic_resolved = report.FileResults.Count(f => f.Candidate?.SemanticResolution == "Resolved"),
                semantic_unassessed = report.FileResults.Count(f => f.Candidate?.SemanticResolution == "Unassessed"),
                compilation_accepted = report.FileResults.Count(f => f.Candidate?.CompilationOutcome == "Accepted"),
                compilation_rejected = report.FileResults.Count(f => f.Candidate?.CompilationOutcome == "Rejected"),
                compilation_not_reached = report.FileResults.Count(f => f.Candidate?.CompilationOutcome == "NotReached"),
                skipped = report.Evidence.Inputs.Count(i => i.Excluded),
                not_attempted = report.FileResults.Count(f => f.Candidate?.Attempted == false),
                crashed = report.FileResults.Count(f => f.Status == FileStatus.Crashed),
                reverted = report.FileResults.Count(f => f.Status == FileStatus.Reverted),
            },
            // When inconclusive, no coverage fraction is trustworthy — see below (fidelity is nulled).
            inconclusive = report.Inconclusive,
            inconclusive_reason = report.InconclusiveReason,
            baseline = report.Baseline != null ? new
            {
                total = report.Baseline.TotalTests,
                passed = report.Baseline.Passed,
                failed = report.Baseline.Failed,
                skipped = report.Baseline.Skipped,
            } : null,
            round_trip = report.RoundTripTests != null ? new
            {
                total = report.RoundTripTests.TotalTests,
                passed = report.RoundTripTests.Passed,
                failed = report.RoundTripTests.Failed,
                skipped = report.RoundTripTests.Skipped,
            } : null,
            regressions = report.Comparison?.Regressions.Count ?? -1,
            // Upstream flakes excluded from the verdict, listed by name so the
            // JSON stays as honest as the markdown about what was ignored.
            ignored_upstream_flakes = new
            {
                regressions = report.Comparison?.IgnoredFlakyRegressions
                    .Select(t => t.FullyQualifiedName).ToList() ?? [],
                baseline_failures = report.Comparison?.IgnoredFlakyBaselineFailures
                    .Select(t => t.FullyQualifiedName).ToList() ?? [],
            },
            files = new
            {
                total = report.Fidelity?.Coverage.TotalConvertibleFiles
                    ?? report.FileResults.Count + report.ExcludedFileCount,
                replaced = report.FileResults.Count(f => f.Status == FileStatus.Replaced),
                reverted = report.FileResults.Count(f => f.Status == FileStatus.Reverted),
                conversion_failed = report.FileResults.Count(f => f.Status == FileStatus.ConversionFailed),
                conversion_timed_out = report.FileResults.Count(f => f.Status == FileStatus.ConversionTimedOut),
                emit_error = report.FileResults.Count(f => f.Status == FileStatus.EmitSyntaxError),
                emit_compilation_error = report.FileResults.Count(f => f.Status == FileStatus.EmitCompilationError),
                compile_error = report.FileResults.Count(f => f.Status == FileStatus.CompileError),
                crashed = report.FileResults.Count(f => f.Status == FileStatus.Crashed),
                not_attempted = report.FileResults.Count(f => f.Status == FileStatus.NotAttempted),
                excluded_by_pattern = report.ExcludedFileCount,
            },
            avg_conversion_rate = report.FileResults.Count > 0
                ? report.FileResults.Average(f => f.ConversionRate) / 100.0
                : 0.0,
            build_succeeded = report.BuildResult?.Succeeded ?? false,
            // Do NOT emit a fidelity fraction for an inconclusive (unattributable build
            // failure) run — the coverage numbers would be spuriously inflated because no
            // file was reverted. Emit null so no downstream reader trusts a fraction.
            fidelity = (report.Inconclusive || report.Fidelity == null) ? null : new
            {
                coverage = new
                {
                    total_convertible_files = report.Fidelity.Coverage.TotalConvertibleFiles,
                    converted_native = report.Fidelity.Coverage.ConvertedNative,
                    converted_with_losses = report.Fidelity.Coverage.ConvertedWithLosses,
                    reverted = report.Fidelity.Coverage.Reverted,
                    failed_conversion = report.Fidelity.Coverage.FailedConversion,
                    excluded_files = report.Fidelity.Coverage.ExcludedFiles,
                    coverage_fraction = report.Fidelity.Coverage.CoverageFraction,
                    native_fraction = report.Fidelity.Coverage.NativeFraction,
                    loss_kind_counts = report.Fidelity.Coverage.LossKindCounts,
                    total_interop_blocks = report.Fidelity.Coverage.TotalInteropBlocks,
                    distinct_gaps = report.Fidelity.Coverage.DistinctGaps,
                    minimum_coverage_fraction = report.MinimumCoverageFraction,
                    minimum_native_fraction = report.MinimumNativeFraction,
                },
                build = new
                {
                    baseline_succeeded = report.Fidelity.Build.BaselineSucceeded,
                    succeeded = report.Fidelity.Build.Succeeded,
                    exit_code = report.Fidelity.Build.ExitCode,
                    recovery_reverted_files = report.Fidelity.Build.RecoveryRevertedFiles,
                    error_count = report.Fidelity.Build.ErrorCount,
                },
                tests = new
                {
                    baseline_total = report.Fidelity.Tests.BaselineTotal,
                    baseline_passed = report.Fidelity.Tests.BaselinePassed,
                    baseline_failed = report.Fidelity.Tests.BaselineFailed,
                    baseline_trx_files = report.Fidelity.Tests.BaselineTrxFiles,
                    baseline_console_fallback = report.Fidelity.Tests.BaselineUsedConsoleFallback,
                    round_trip_total = report.Fidelity.Tests.RoundTripTotal,
                    round_trip_passed = report.Fidelity.Tests.RoundTripPassed,
                    round_trip_failed = report.Fidelity.Tests.RoundTripFailed,
                    round_trip_trx_files = report.Fidelity.Tests.RoundTripTrxFiles,
                    round_trip_console_fallback = report.Fidelity.Tests.RoundTripUsedConsoleFallback,
                    inventory_delta = report.Fidelity.Tests.InventoryDelta,
                    regressions = report.Fidelity.Tests.Regressions,
                    new_passes = report.Fidelity.Tests.NewPasses,
                    ignored_flaky_regressions = report.Fidelity.Tests.IgnoredFlakyRegressions,
                    ignored_flaky_baseline_failures = report.Fidelity.Tests.IgnoredFlakyBaselineFailures,
                    ignored_flaky_round_trip_failures = report.Fidelity.Tests.IgnoredFlakyRoundTripFailures,
                    comparison_status = report.Fidelity.Tests.ComparisonStatus.ToString(),
                },
            },
            file_detail = report.FileResults
                .OrderBy(f => f.FilePath, StringComparer.Ordinal)
                .Select(f => new
                {
                    path = f.FilePath,
                    status = f.Status.ToString(),
                    preprocessor_mode = f.PreprocessorMode,
                    configuration = f.Configuration,
                    target_framework = f.TargetFramework,
                    language_version = f.LanguageVersion,
                    defined_symbols = f.DefinedSymbols,
                    context_selection_mode = f.ContextSelectionMode,
                    validated_contexts = f.ValidatedContexts,
                    loss_count = f.LossCount,
                    loss_kinds = f.LossKindCounts,
                    losses = f.Losses,
                    interop_blocks = f.InteropBlocks,
                    gaps = f.Gaps,
                    revert_reason = f.RevertReason,
                    // Serialized so a failure-cause census is possible from the committed report
                    // alone; previously these lived in-model only and the record said only "how
                    // many" files failed, never "why".
                    errors = f.Errors,
                    candidate = f.Candidate,
                    recovery = f.Recovery,
                })
                .ToList(),
        };

        return JsonSerializer.Serialize(summary, JsonOptions);
    }

    public static string GenerateClassificationTemplate(RoundTripReport report)
    {
        var entries = report.FileResults.SelectMany(file =>
        {
            var ids = (file.Candidate?.Diagnostics ?? [])
                .Concat(file.Candidate?.AnalysisDiagnostics ?? [])
                .Concat(file.Recovery.SelectMany(recovery => recovery.Diagnostics))
                .Select(diagnostic => diagnostic.Id)
                .Distinct(StringComparer.Ordinal)
                .Cast<string?>()
                .Prepend(null);
            return ids.Select(id => new
            {
                file_id = file.Candidate?.FileId,
                input_sha256 = file.Candidate?.InputSha256,
                candidate_id = file.Candidate?.CandidateId,
                path = file.FilePath,
                diagnostic_id = id,
                classification = "unresolved",
                reviewer = (string?)null,
                rationale = (string?)null,
                migration_evidence = (string?)null,
            });
        }).Concat((report.Evidence?.Inputs ?? []).Where(input => input.Excluded).Select(input => new
        {
            file_id = (string?)input.FileId,
            input_sha256 = input.Sha256,
            candidate_id = (string?)null,
            path = input.Path,
            diagnostic_id = (string?)null,
            classification = "unresolved",
            reviewer = (string?)null,
            rationale = (string?)"Excluded by configured pattern; no candidate attempted.",
            migration_evidence = (string?)null,
        })).ToList();
        return JsonSerializer.Serialize(new
        {
            schema_version = 1,
            run_id = report.Evidence?.RunId,
            acceptance = "Unadjudicated",
            entries,
        }, JsonOptions);
    }

    /// <summary>Join immutable inputs, not final recovered file contents; preserve both sides for adjudication.</summary>
    public static string CompareEvidence(string baselineJson, string candidateJson)
    {
        using var baseline = JsonDocument.Parse(baselineJson);
        using var candidate = JsonDocument.Parse(candidateJson);
        var left = baseline.RootElement;
        var right = candidate.RootElement;
        if (!left.TryGetProperty("evidence", out var leftEvidence)
            || !right.TryGetProperty("evidence", out var rightEvidence)
            || leftEvidence.ValueKind != JsonValueKind.Object || rightEvidence.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Both reports require structured evidence; legacy counts cannot supply missing provenance.");
        if (left.GetProperty("project").GetString() != right.GetProperty("project").GetString())
            throw new InvalidOperationException("Cannot compare different project identities.");
        var leftInputs = Index(leftEvidence.GetProperty("Inputs"), "FileId");
        var rightInputs = Index(rightEvidence.GetProperty("Inputs"), "FileId");
        var leftFiles = Files(left);
        var rightFiles = Files(right);
        return JsonSerializer.Serialize(new
        {
            comparison_schema_version = 1,
            acceptance = "Unadjudicated",
            baseline_run_id = leftEvidence.GetProperty("RunId").GetString(),
            candidate_run_id = rightEvidence.GetProperty("RunId").GetString(),
            same_retry_rule = leftEvidence.GetProperty("RetryRule").GetString() == rightEvidence.GetProperty("RetryRule").GetString()
                && leftEvidence.GetProperty("DeclaredTestAttemptsPerLeg").GetInt32()
                    == rightEvidence.GetProperty("DeclaredTestAttemptsPerLeg").GetInt32(),
            baseline_provenance = leftEvidence.GetProperty("Provenance"),
            candidate_provenance = rightEvidence.GetProperty("Provenance"),
            baseline_test_attempts = leftEvidence.GetProperty("TestAttempts"),
            candidate_test_attempts = rightEvidence.GetProperty("TestAttempts"),
            baseline_failures = leftEvidence.GetProperty("Failures"),
            candidate_failures = rightEvidence.GetProperty("Failures"),
            rows = leftInputs.Keys.Union(rightInputs.Keys, StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal)
                .Select(id => new
                {
                    file_id = id,
                    same_input = leftInputs.TryGetValue(id, out var a) && rightInputs.TryGetValue(id, out var b)
                        && a.TryGetProperty("Sha256", out var ah) && b.TryGetProperty("Sha256", out var bh)
                        && ah.GetString() is { } hash && hash == bh.GetString(),
                    baseline_input = Get(leftInputs, id),
                    candidate_input = Get(rightInputs, id),
                    baseline_file = Get(leftFiles, id),
                    candidate_file = Get(rightFiles, id),
                }).ToList(),
        }, JsonOptions);

        static Dictionary<string, JsonElement> Index(JsonElement array, string key) =>
            array.EnumerateArray().ToDictionary(item => item.GetProperty(key).GetString()!, item => item, StringComparer.Ordinal);
        static Dictionary<string, JsonElement> Files(JsonElement report) =>
            report.GetProperty("file_detail").EnumerateArray()
                .Where(file => file.TryGetProperty("candidate", out var item) && item.ValueKind == JsonValueKind.Object)
                .ToDictionary(file => file.GetProperty("candidate").GetProperty("FileId").GetString()!, file => file, StringComparer.Ordinal);
        static JsonElement? Get(Dictionary<string, JsonElement> items, string id) =>
            items.TryGetValue(id, out var item) ? item : null;
    }

    internal static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static ReferenceEvidence Fingerprint(string path, Assembly? assembly = null)
    {
        try
        {
            string? identity = null;
            if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                identity = AssemblyName.GetAssemblyName(path).FullName;
            return new ReferenceEvidence
            {
                Path = path,
                Sha256 = HashFile(path),
                Identity = identity,
                InformationalVersion = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return new ReferenceEvidence { Path = path, Error = $"{ex.GetType().Name}: {ex.Message}" };
        }
    }

    internal static Dictionary<string, JsonElement> SnapshotOptions(object options)
        => options.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property.GetIndexParameters().Length == 0
                && property.Name is not ("CancellationToken" or "StatusWriter" or "Context"
                    or "VerificationResults" or "VerificationAnalysisResult" or "ObligationResults"
                    or "AdditionalSemanticSyntaxTrees"))
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToDictionary(property => property.Name,
                property => JsonSerializer.SerializeToElement(SnapshotValue(property.GetValue(options)), JsonOptions));

    private static object? SnapshotValue(object? value) => value switch
    {
        Microsoft.CodeAnalysis.CSharp.CSharpParseOptions parse => new
        {
            parse.LanguageVersion, parse.SpecifiedLanguageVersion, parse.DocumentationMode,
            parse.Kind, parse.Features, DefinedSymbols = parse.PreprocessorSymbolNames.ToList(),
        },
        Encoding encoding => encoding.WebName,
        _ => value,
    };

    internal static DiagnosticEvidence CaptureDiagnostic(
        Calor.Compiler.Diagnostics.Diagnostic diagnostic, string phase, string path, string source,
        bool independentBinding = false)
    {
        var span = diagnostic.Span;
        var endLine = span.Line;
        var endColumn = span.Column;
        var valid = span.Start >= 0 && span.Length >= 0 && span.End <= source.Length;
        if (valid)
        {
            foreach (var character in source.AsSpan(span.Start, span.Length))
            {
                if (character == '\n') { endLine++; endColumn = 1; }
                else endColumn++;
            }
        }
        var binding = diagnostic.BindingContext;
        var result = new DiagnosticEvidence
        {
            Code = diagnostic.Code,
            Severity = diagnostic.Severity.ToString(),
            Message = diagnostic.Message,
            Phase = phase,
            Producer = independentBinding || binding is not null ? "Binder" : null,
            SourceKind = "ConvertedCalor",
            Path = path,
            SourceSha256 = Hash(source),
            Start = span.Start,
            Length = span.Length,
            Line = span.Line,
            Column = span.Column,
            EndLine = valid ? endLine : null,
            EndColumn = valid ? endColumn : null,
            BindingBoundary = binding?.Boundary.ToString(),
            BindingShape = binding?.Shape.ToString(),
            BindingDisposition = binding is null && !independentBinding ? null
                : BindingDiagnosticPolicy.Catalog.ContainsKey(diagnostic.Code)
                    ? BindingDiagnosticPolicy.GetRule(diagnostic.Code, binding).Disposition.ToString()
                    : "Uncataloged",
        };
        return Identify(result);
    }

    internal static DiagnosticEvidence CaptureRoslynDiagnostic(
        Microsoft.CodeAnalysis.Diagnostic diagnostic, string phase, string workDir,
        string attribution = "direct")
    {
        var location = diagnostic.Location;
        var span = location.GetLineSpan();
        var source = location.SourceTree?.GetText().ToString();
        return Identify(new DiagnosticEvidence
        {
            Code = diagnostic.Id,
            Severity = diagnostic.Severity.ToString(),
            Message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            Phase = phase,
            Producer = "Roslyn",
            SourceKind = "EmittedCSharp",
            Path = string.IsNullOrEmpty(span.Path) ? null : RelativePath(workDir, span.Path),
            SourceSha256 = source is null ? null : Hash(source),
            Start = location.IsInSource ? location.SourceSpan.Start : null,
            Length = location.IsInSource ? location.SourceSpan.Length : null,
            Line = location.IsInSource ? span.StartLinePosition.Line + 1 : null,
            Column = location.IsInSource ? span.StartLinePosition.Character + 1 : null,
            EndLine = location.IsInSource ? span.EndLinePosition.Line + 1 : null,
            EndColumn = location.IsInSource ? span.EndLinePosition.Character + 1 : null,
            Attribution = attribution,
        });
    }

    internal static List<DiagnosticEvidence> CaptureBuildDiagnostics(
        IEnumerable<string> errors, string phase, string workDir, string? reportedSourceRoot = null,
        string attribution = "direct")
    {
        var result = new List<DiagnosticEvidence>();
        foreach (var error in errors)
        {
            var match = System.Text.RegularExpressions.Regex.Match(error,
                @"^(?<path>.+?)(?:\((?<line>\d+),(?<column>\d+)(?:,(?<endLine>\d+),(?<endColumn>\d+))?\))?:\s*(?<severity>error|warning)\s+(?<code>[\w]+\d+)\s*:\s*(?<message>.*)$",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            result.Add(Identify(new DiagnosticEvidence
            {
                Code = match.Success ? match.Groups["code"].Value : null,
                Severity = match.Success && match.Groups["severity"].Value == "warning" ? "Warning" : "Error",
                Message = match.Success ? match.Groups["message"].Value : error,
                Phase = phase,
                // MSBuild output does not identify the emitting compiler/analyzer pass.
                Producer = null,
                SourceKind = "MSBuildReportedLocation",
                Path = match.Success ? DiagnosticPath(match.Groups["path"].Value) : null,
                Line = Number("line"),
                Column = Number("column"),
                EndLine = Number("endLine"),
                EndColumn = Number("endColumn"),
                Attribution = attribution,
            }));
            int? Number(string name) => int.TryParse(match.Groups[name].Value, out var value) ? value : null;
        }
        return result;

        string DiagnosticPath(string path)
        {
            var relative = RelativePath(workDir, path);
            if (reportedSourceRoot is not null && Path.IsPathRooted(path)
                && (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)))
            {
                var sourceRelative = RelativePath(reportedSourceRoot, path);
                if (sourceRelative != ".." && !sourceRelative.StartsWith("../", StringComparison.Ordinal))
                    return sourceRelative;
            }
            return relative;
        }
    }

    internal static DiagnosticEvidence Identify(DiagnosticEvidence diagnostic)
    {
        diagnostic.Id = Hash(JsonSerializer.Serialize(new
        {
            diagnostic.Phase, diagnostic.SourceKind, diagnostic.Path, diagnostic.SourceSha256,
            diagnostic.Code, diagnostic.Severity, diagnostic.Start, diagnostic.Length,
            diagnostic.Line, diagnostic.Column, diagnostic.Message, diagnostic.BindingBoundary,
            diagnostic.BindingShape, diagnostic.Attribution,
        }));
        return diagnostic;
    }

    internal static string RelativePath(string root, string path) =>
        (Path.IsPathRooted(path) ? Path.GetRelativePath(root, path) : path).Replace('\\', '/');

    private static string GetVerdict(RoundTripReport report)
    {
        var failures = RoundTripExitPolicy.GetFailureReasons(report);
        return failures.Count == 0
            ? "PASS — 0 regressions"
            : $"FAIL — {string.Join("; ", failures)}";
    }
}

internal static class StringExtensions
{
    public static string Truncate(this string s, int maxLength) =>
        s.Length <= maxLength ? s : s[..maxLength] + "...";
}
