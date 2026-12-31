namespace Calor.Evaluation.DetectionMatrix;

/// <summary>
/// One cell of the matrix: a case under a condition. <see cref="Static"/> is the outcome of the
/// build alone, <see cref="Witness"/> is what the witness inputs showed on that condition's own
/// build, and <see cref="Outcome"/> combines the two (docs/plans/detection-matrix-design.md,
/// section 7). <see cref="Admitted"/> is the case's admission on the two default builds and is
/// the same in all four cells of a case.
/// </summary>
public sealed record MatrixCell(
    string CaseId,
    string Class,
    string Role,
    string Condition,
    bool Admitted,
    string Static,
    string Witness,
    string Outcome);

/// <summary>Everything one run of the matrix produced.</summary>
public sealed record MatrixResult(
    IReadOnlyList<MatrixRow> StaticRows,
    IReadOnlyList<WitnessResult> DefaultWitnesses,
    IReadOnlyList<MatrixCell> Cells);

/// <summary>
/// Builds the full matrix: every case under the two Calor and the two C# conditions, with the
/// witness rerun on each condition's own build.
/// </summary>
public static class MatrixBuilder
{
    /// <summary>The build is clean and a run-time check stopped the witness: a toolchain signal at run time.</summary>
    public const string Run = "run";
    /// <summary>On a defect: the build is clean and the witness shows the violation. On a control: nothing was reported, which is correct.</summary>
    public const string Silent = "silent";

    public static readonly IReadOnlyList<string> Conditions =
    [
        CalorDetectionRunner.DefaultCondition, CalorDetectionRunner.EquippedCondition,
        CSharpDetectionRunner.DefaultCondition, CSharpDetectionRunner.EquippedCondition,
    ];

    public static readonly IReadOnlySet<string> Outcomes = new HashSet<string>
    {
        CalorDetectionRunner.BuildError, CalorDetectionRunner.BuildWarning, CalorDetectionRunner.Proof,
        Run, Silent, CalorDetectionRunner.Unmatched, CalorDetectionRunner.Invalid,
    };

    /// <summary>True for the outcomes that are a detection on a defect and a false alarm on a control.</summary>
    public static bool IsSignal(string outcome) => CalorDetectionRunner.IsSignal(outcome) || outcome == Run;

    /// <summary>
    /// The outcome of one cell. A static signal wins. A condition that does not state the case's
    /// property is <c>unmatched</c> whatever the program does. A build that fails for another reason, or
    /// a witness that did not run, is <c>invalid</c>. Otherwise the witness decides: a defect is
    /// <c>silent</c> when any input violated the property and <c>run</c> when a check stopped
    /// every input that would have; a control is <c>run</c> when a check stopped an input that
    /// would not have violated it, and <c>silent</c> otherwise. A case that does not behave as
    /// its role declares on this build is <c>invalid</c>.
    /// </summary>
    public static string Outcome(string role, string staticOutcome, string witnessVerdict, IReadOnlyList<string> readings)
    {
        if (CalorDetectionRunner.IsSignal(staticOutcome) || staticOutcome == CalorDetectionRunner.Unmatched)
            return staticOutcome;
        if (staticOutcome != CalorDetectionRunner.NoStaticSignal || witnessVerdict == WitnessRunner.NotRun)
            return CalorDetectionRunner.Invalid;
        if (readings.Contains(WitnessRunner.Violation))
            return role == DetectionCase.Defect ? Silent : CalorDetectionRunner.Invalid;
        if (role == DetectionCase.Defect)
            return readings.Contains(WitnessRunner.Guarded) ? Run : CalorDetectionRunner.Invalid;
        return readings.Contains(WitnessRunner.FalseStop) ? Run : Silent;
    }

    public static async Task<MatrixResult> Build(
        string repoRoot,
        IReadOnlyDictionary<string, DetectionClass> classes,
        IReadOnlyList<DetectionCase> cases,
        IReadOnlyList<CSharpCondition> csharpConditions)
    {
        var staticRows = CalorDetectionRunner.RunAll(repoRoot, classes, cases)
            .Concat(CSharpDetectionRunner.RunAll(repoRoot, classes, cases, csharpConditions)).ToArray();
        var byCell = staticRows.ToDictionary(row => (row.CaseId, row.Condition));

        // The default builds are the ones that decide a case's role, so they are run for every case.
        var defaults = await WitnessRunner.RunAll(repoRoot, classes, cases);
        var witnesses = new Dictionary<(string CaseId, string Condition), Task<WitnessResult>>();
        foreach (var result in defaults)
            witnesses[(result.CaseId, result.Language == WitnessRunner.CalorLanguage
                ? CalorDetectionRunner.DefaultCondition : CSharpDetectionRunner.DefaultCondition)] = Task.FromResult(result);

        // An equipped build that fails has nothing to run, and one that does not state the property
        // has nothing to show. One that only warns is run like any other.
        var csharpEquipped = csharpConditions.Single(condition => condition.Id == CSharpDetectionRunner.EquippedCondition);
        foreach (var detectionCase in cases)
        {
            witnesses[(detectionCase.Id, CalorDetectionRunner.EquippedCondition)] = Equipped(
                byCell[(detectionCase.Id, CalorDetectionRunner.EquippedCondition)], WitnessRunner.CalorLanguage,
                () => WitnessRunner.Run(repoRoot, classes[detectionCase.Class], detectionCase, WitnessRunner.CalorLanguage,
                    CalorBuilds.For(CalorDetectionRunner.EquippedCondition)));
            witnesses[(detectionCase.Id, CSharpDetectionRunner.EquippedCondition)] = Equipped(
                byCell[(detectionCase.Id, CSharpDetectionRunner.EquippedCondition)], WitnessRunner.CSharpLanguage,
                () => WitnessRunner.Run(repoRoot, classes[detectionCase.Class], detectionCase, WitnessRunner.CSharpLanguage,
                    checkedArithmetic: csharpEquipped.CheckedArithmetic));
        }
        await Task.WhenAll(witnesses.Values);

        var admitted = WitnessRunner.Admissions(cases, defaults).ToDictionary(admission => admission.CaseId, admission => admission.Admitted);
        var cells = new List<MatrixCell>();
        foreach (var detectionCase in cases)
            foreach (var condition in Conditions)
            {
                var row = byCell[(detectionCase.Id, condition)];
                var witness = witnesses[(detectionCase.Id, condition)].Result;
                cells.Add(new MatrixCell(detectionCase.Id, detectionCase.Class, detectionCase.Role, condition, admitted[detectionCase.Id],
                    row.Outcome, witness.Verdict, Outcome(detectionCase.Role, row.Outcome, witness.Verdict, witness.Readings)));
            }
        return new MatrixResult(staticRows, defaults, cells);
    }

    private static Task<WitnessResult> Equipped(MatrixRow row, string language, Func<Task<WitnessResult>> run) =>
        row.Outcome is CalorDetectionRunner.BuildError or CalorDetectionRunner.Invalid or CalorDetectionRunner.Unmatched
            ? Task.FromResult(new WitnessResult(row.CaseId, row.Role, language, $"not run: {row.Outcome}", WitnessRunner.NotRun, [], []))
            : run();
}
