using Calor.Compiler;
using Calor.Compiler.Analysis;
using Calor.Compiler.Analysis.BugPatterns;
using Calor.Compiler.Analysis.Security;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification.Z3;

namespace Calor.Evaluation.DetectionMatrix;

/// <summary>One diagnostic of a case, with its line in the case's original source file.</summary>
public sealed record MatrixFinding(string Code, string Severity, int Line);

/// <summary>
/// The static result of one case under one Calor condition. <see cref="InClass"/> holds the
/// diagnostics that count as a detection; <see cref="OtherAtSite"/> and <see cref="OutsideSite"/>
/// are listed beside the row and never count.
/// </summary>
public sealed record MatrixRow(
    string CaseId,
    string Class,
    string Role,
    string Condition,
    string Outcome,
    IReadOnlyList<MatrixFinding> InClass,
    IReadOnlyList<MatrixFinding> OtherAtSite,
    IReadOnlyList<MatrixFinding> OutsideSite);

/// <summary>
/// The two Calor conditions of the detection matrix (docs/plans/detection-matrix-design.md,
/// section 4), without the witness run: this is the static half only, so a clean build reads
/// <see cref="NoStaticSignal"/> and never <c>run</c> or <c>silent</c>.
/// </summary>
public static class CalorDetectionRunner
{
    public const string DefaultCondition = "calor-default";
    public const string EquippedCondition = "calor-equipped";
    public static readonly IReadOnlyList<string> Conditions = [DefaultCondition, EquippedCondition];

    /// <summary>An in-class error at the case's function: the build fails.</summary>
    public const string BuildError = "build-error";
    /// <summary>An in-class warning at the case's function: reported, but <c>calor</c> has no option that makes it fail the build.</summary>
    public const string BuildWarning = "build-warning";
    /// <summary>An in-class proof finding (a contract reported violated or unproven) at the case's function.</summary>
    public const string Proof = "proof";
    /// <summary>True for the outcomes that are a detection on a defect and a false alarm on a control.</summary>
    public static bool IsSignal(string outcome) => outcome is BuildError or BuildWarning or Proof;

    /// <summary>The build is clean and nothing in the class was reported. The witness decides between run and silent.</summary>
    public const string NoStaticSignal = "no-static-signal";
    /// <summary>No in-class finding, and an unrelated error stopped the build, so the case says nothing.</summary>
    public const string Invalid = "invalid";
    /// <summary>
    /// Spec-bearing classes only: the condition does not state the case's property, so it has
    /// nothing to report on. A result of its own, never added to silence (design, section 8 rule 4).
    /// </summary>
    public const string Unmatched = "unmatched";

    /// <summary>
    /// What <c>calor</c> does for the condition, mirrored in process. <c>calor-default</c> is the
    /// option defaults (effect enforcement on, strict unknown calls, Debug contract guards);
    /// <c>calor-equipped</c> adds what <c>--verify</c> and <c>--analyze</c> set in
    /// <c>src/Calor.Compiler/Program.cs</c> (the options built for the compile command).
    /// The two optional arguments are not part of any condition. They give the witness runner the
    /// same program with one of the toolchain's own checks off (<see cref="CalorBuilds"/>).
    /// </summary>
    public static CompilationOptions Options(string condition, ContractMode contractMode = ContractMode.Debug, bool enforceEffects = true) => condition switch
    {
        DefaultCondition => new CompilationOptions { ContractMode = contractMode, EnforceEffects = enforceEffects },
        EquippedCondition => new CompilationOptions
        {
            ContractMode = contractMode,
            EnforceEffects = enforceEffects,
            VerifyContracts = true,
            EnableVerificationAnalyses = true,
            VerificationAnalysisOptions = new VerificationAnalysisOptions
            {
                BugPatternOptions = new BugPatternOptions
                {
                    ReportOnlyVerified = true,
                    Z3TimeoutMs = VerificationOptions.DefaultTimeoutMs,
                },
                TaintOptions = new TaintAnalysisOptions(),
            },
        },
        _ => throw new ArgumentException($"Unknown Calor condition {condition}", nameof(condition)),
    };

    public static IReadOnlyList<MatrixRow> RunAll(
        string repoRoot,
        IReadOnlyDictionary<string, DetectionClass> classes,
        IReadOnlyList<DetectionCase> cases) =>
        cases.SelectMany(detectionCase => Conditions.Select(condition =>
            Run(repoRoot, classes[detectionCase.Class], detectionCase, condition))).ToArray();

    public static MatrixRow Run(string repoRoot, DetectionClass detectionClass, DetectionCase detectionCase, string condition) =>
        Run(repoRoot, detectionClass, detectionCase, condition, Options(condition));

    /// <summary>Runs a case under explicit options; <paramref name="condition"/> only labels the row.</summary>
    public static MatrixRow Run(
        string repoRoot, DetectionClass detectionClass, DetectionCase detectionCase, string condition, CompilationOptions options)
    {
        var original = File.ReadAllText(Path.Combine(repoRoot, detectionCase.CalorPath));
        var isolated = Program(original, detectionCase);
        var result = Calor.Compiler.Program.Compile(isolated.Source, detectionCase.CalorPath, options);

        var inClass = new List<MatrixFinding>();
        var otherAtSite = new List<MatrixFinding>();
        var outsideSite = new List<MatrixFinding>();
        foreach (var diagnostic in result.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Info))
        {
            var finding = new MatrixFinding(diagnostic.Code, diagnostic.Severity.ToString().ToLowerInvariant(),
                isolated.OriginalLine(original, diagnostic.Span.Start));
            if (!isolated.IsInCase(diagnostic.Span.Start))
                outsideSite.Add(finding);
            else if (detectionClass.CalorBuildCodes.Contains(diagnostic.Code)
                     || detectionClass.CalorProofCodes.Contains(diagnostic.Code))
                inClass.Add(finding);
            else
                otherAtSite.Add(finding);
        }

        var build = inClass.Where(f => detectionClass.CalorBuildCodes.Contains(f.Code)).ToArray();
        var outcome = build.Any(f => f.Severity == "error") ? BuildError
            : build.Length > 0 ? BuildWarning
            : inClass.Count > 0 ? Proof
            : result.HasErrors ? Invalid
            : NoStaticSignal;
        return new MatrixRow(detectionCase.Id, detectionCase.Class, detectionCase.Role, condition, outcome,
            Sorted(inClass), Sorted(otherAtSite), Sorted(outsideSite));
    }

    private static IReadOnlyList<MatrixFinding> Sorted(IEnumerable<MatrixFinding> findings) =>
        findings.Distinct().OrderBy(f => f.Line).ThenBy(f => f.Code, StringComparer.Ordinal).ToArray();

    /// <summary>What is compiled for a case: the whole file of a seeded pair, one isolated function otherwise.</summary>
    internal static IsolatedSource Program(string original, DetectionCase detectionCase) => detectionCase.WholeFile
        ? Locate(original, detectionCase.CalorPath, detectionCase.CalorFunction)
        : Isolate(original, detectionCase.CalorPath, detectionCase.CalorFunction);

    /// <summary>
    /// The whole file, unchanged, with the site of one function of a nested static module: its
    /// text from its first token to the next function of that module, or to the end of the file.
    /// </summary>
    internal static IsolatedSource Locate(string source, string path, string function)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        if (diagnostics.HasErrors)
            throw new InvalidDataException($"{path}: does not parse: {string.Join("; ", diagnostics.Select(d => d.Code))}");

        var starts = module.Classes.SelectMany(type => type.Methods).Select(method => (method.Name, method.Span.Start))
            .OrderBy(method => method.Start).ToArray();
        var matches = starts.Where(method => method.Name == function).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException($"{path}: expected one function {function} in a nested module, found {matches.Length}");
        var end = starts.Where(method => method.Start > matches[0].Start).Select(method => method.Start).DefaultIfEmpty(source.Length).First();
        return new IsolatedSource(source, matches[0].Start, end - matches[0].Start, [(0, source.Length, 0)]);
    }

    /// <summary>
    /// The case's source: the file with every other module-level function removed. Interfaces,
    /// classes and the module header stay, so each case compiles alone and a hard error in one
    /// case cannot change another case's row.
    /// </summary>
    internal static IsolatedSource Isolate(string source, string path, string function)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        if (diagnostics.HasErrors)
            throw new InvalidDataException($"{path}: does not parse: {string.Join("; ", diagnostics.Select(d => d.Code))}");

        var matches = module.Functions.Where(f => f.Name == function).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException($"{path}: expected one module-level function {function}, found {matches.Length}");

        // A member's text runs from its start to the start of the next member of any kind.
        var starts = module.Functions.Select(f => (f.Span.Start, IsFunction: true))
            .Concat(new IEnumerable<AstNode>[] { module.Interfaces, module.Classes, module.Enums, module.EnumExtensions, module.Delegates }
                .SelectMany(nodes => nodes).Select(node => (node.Span.Start, IsFunction: false)))
            .OrderBy(member => member.Start).ToArray();

        var segments = new List<(int OriginalStart, int Length, int NewStart)>();
        var text = new System.Text.StringBuilder();
        void Keep(int start, int end)
        {
            if (end <= start) return;
            segments.Add((start, end - start, text.Length));
            text.Append(source, start, end - start);
        }

        var (caseStart, caseLength) = (-1, 0);
        var cursor = 0;
        for (var i = 0; i < starts.Length; i++)
        {
            var (start, isFunction) = starts[i];
            var end = i + 1 < starts.Length ? starts[i + 1].Start : source.Length;
            if (!isFunction) continue;
            Keep(cursor, start);
            if (start == matches[0].Span.Start)
            {
                caseStart = text.Length;
                caseLength = end - start;
                Keep(start, end);
            }
            cursor = end;
        }
        Keep(cursor, source.Length);
        return new IsolatedSource(text.ToString(), caseStart, caseLength, segments);
    }

    internal sealed record IsolatedSource(
        string Source,
        int CaseStart,
        int CaseLength,
        IReadOnlyList<(int OriginalStart, int Length, int NewStart)> Segments)
    {
        public bool IsInCase(int offset) => offset >= CaseStart && offset < CaseStart + CaseLength;

        public int OriginalLine(string original, int offset)
        {
            var segment = Segments.LastOrDefault(s => s.NewStart <= offset);
            var originalOffset = Math.Min(original.Length, segment.OriginalStart + (offset - segment.NewStart));
            return 1 + original.AsSpan(0, Math.Max(0, originalOffset)).Count('\n');
        }
    }
}
