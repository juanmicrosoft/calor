using System.Text;

namespace Calor.Evaluation.DetectionMatrix;

/// <summary>
/// One class under one condition, over admitted cases. <see cref="Defects"/> counts the defects
/// per outcome; <see cref="Detected"/> is how many of them got any signal, at build or at run.
/// <see cref="ControlsRead"/> leaves out the controls the condition does not read
/// (<c>unmatched</c> or <c>invalid</c>). <see cref="Unmatched"/> is the reason when the
/// condition does not state the class's property.
/// </summary>
public sealed record ConditionReport(
    IReadOnlyDictionary<string, int> Defects,
    int Detected,
    int ControlsFlagged,
    int ControlsRead,
    string? Unmatched);

/// <summary>The same admitted defects under the two equipped conditions.</summary>
public sealed record PairedReport(int Both, int OnlyCalor, int OnlyCSharp, int Neither);

/// <summary>
/// One class of the report. <see cref="Reportable"/> is rule 5 of the design's section 8: at
/// least as many admitted controls as admitted defects. <see cref="Paired"/> is absent when
/// <c>csharp-equipped</c> does not state the class's property, because there is nothing to pair.
/// </summary>
public sealed record ClassReport(
    string Class,
    bool SpecBearing,
    int Defects,
    int Controls,
    int Excluded,
    bool Reportable,
    IReadOnlyDictionary<string, ConditionReport> Conditions,
    PairedReport? Paired,
    int HeadroomSilent,
    int HeadroomUnmatched);

/// <summary>
/// The report of the design's section 9, computed from the matrix: counts per class and
/// condition, the paired table of the two equipped conditions, headroom and net detection.
/// Counts only; no percentage and no composite score.
/// </summary>
public static class DetectionMatrixReport
{
    private static readonly string[] DefectOutcomes =
    [
        CalorDetectionRunner.BuildError, CalorDetectionRunner.BuildWarning, CalorDetectionRunner.Proof,
        MatrixBuilder.Run, MatrixBuilder.Silent, CalorDetectionRunner.Unmatched, CalorDetectionRunner.Invalid,
    ];

    /// <summary>One entry per class that has a case, in the order of <paramref name="classes"/>.</summary>
    public static IReadOnlyList<ClassReport> Build(
        IEnumerable<DetectionClass> classes, IReadOnlyList<MatrixCell> cells, IReadOnlyList<CSharpCondition> csharpConditions)
    {
        var reasons = csharpConditions.ToDictionary(condition => condition.Id, condition => condition.Unmatched);
        var reports = new List<ClassReport>();
        foreach (var detectionClass in classes)
        {
            var all = cells.Where(cell => cell.Class == detectionClass.Id).ToArray();
            if (all.Length == 0) continue;
            var admitted = all.Where(cell => cell.Admitted).ToArray();
            MatrixCell[] Of(string role, string condition) =>
                admitted.Where(cell => cell.Role == role && cell.Condition == condition).ToArray();

            var conditions = new Dictionary<string, ConditionReport>();
            foreach (var condition in MatrixBuilder.Conditions)
            {
                var defects = Of(DetectionCase.Defect, condition);
                var controls = Of(DetectionCase.Control, condition);
                conditions[condition] = new ConditionReport(
                    DefectOutcomes.ToDictionary(outcome => outcome, outcome => defects.Count(cell => cell.Outcome == outcome)),
                    defects.Count(cell => MatrixBuilder.IsSignal(cell.Outcome)),
                    controls.Count(cell => MatrixBuilder.IsSignal(cell.Outcome)),
                    controls.Count(cell => cell.Outcome is not (CalorDetectionRunner.Unmatched or CalorDetectionRunner.Invalid)),
                    reasons.GetValueOrDefault(condition)?.GetValueOrDefault(detectionClass.Id));
            }

            var calor = Of(DetectionCase.Defect, CalorDetectionRunner.EquippedCondition).ToDictionary(cell => cell.CaseId, cell => MatrixBuilder.IsSignal(cell.Outcome));
            var csharp = Of(DetectionCase.Defect, CSharpDetectionRunner.EquippedCondition).ToDictionary(cell => cell.CaseId, cell => MatrixBuilder.IsSignal(cell.Outcome));
            int Pairs(bool byCalor, bool byCSharp) => calor.Count(entry => entry.Value == byCalor && csharp[entry.Key] == byCSharp);
            var equipped = conditions[CSharpDetectionRunner.EquippedCondition];

            var defectCount = Of(DetectionCase.Defect, CalorDetectionRunner.DefaultCondition).Length;
            var controlCount = Of(DetectionCase.Control, CalorDetectionRunner.DefaultCondition).Length;
            reports.Add(new ClassReport(
                detectionClass.Id, detectionClass.SpecBearing, defectCount, controlCount,
                all.Where(cell => !cell.Admitted).Select(cell => cell.CaseId).Distinct().Count(),
                controlCount >= defectCount,
                conditions,
                equipped.Unmatched is null ? new PairedReport(Pairs(true, true), Pairs(true, false), Pairs(false, true), Pairs(false, false)) : null,
                equipped.Defects[MatrixBuilder.Silent],
                equipped.Defects[CalorDetectionRunner.Unmatched]));
        }
        return reports;
    }

    /// <summary>The report as Markdown tables. Classes that fail rule 5 are marked and kept out of every total.</summary>
    public static string Markdown(IReadOnlyList<ClassReport> reports)
    {
        var text = new StringBuilder();
        var reportable = reports.Where(report => report.Reportable).ToArray();
        var withheld = reports.Where(report => !report.Reportable).ToArray();
        string Name(ClassReport report) => report.Reportable ? report.Class : report.Class + " †";
        var total = withheld.Length > 0 ? "Total, without †" : "Total";

        text.AppendLine($"Admitted cases: {reports.Sum(r => r.Defects)} defects and {reports.Sum(r => r.Controls)} controls in {reports.Count} classes; " +
                        $"{reports.Sum(r => r.Excluded)} cases excluded. Counts are over admitted cases.");
        if (withheld.Length > 0)
            text.AppendLine($"† Fewer admitted controls than defects (rule 5): {string.Join(", ", withheld.Select(r => $"{r.Class} (controls {r.Controls}, defects {r.Defects})"))}. " +
                            "Shown for the record and left out of every total.");
        text.AppendLine();

        text.AppendLine("**Defects, by outcome.**");
        text.AppendLine();
        text.AppendLine("| Class | Defects | " + string.Join(" | ", MatrixBuilder.Conditions.Select(c => $"`{c}`")) + " |");
        text.AppendLine("|---|---|" + string.Concat(MatrixBuilder.Conditions.Select(_ => "---|")));
        foreach (var report in reports)
            text.AppendLine($"| {Name(report)} | {report.Defects} | " +
                            string.Join(" | ", MatrixBuilder.Conditions.Select(c => Outcomes(report.Conditions[c]))) + " |");
        text.AppendLine();

        text.AppendLine("**Controls flagged (false alarms), of the controls the condition reads.**");
        text.AppendLine();
        text.AppendLine("| Class | Controls | " + string.Join(" | ", MatrixBuilder.Conditions.Select(c => $"`{c}`")) + " |");
        text.AppendLine("|---|---|" + string.Concat(MatrixBuilder.Conditions.Select(_ => "---|")));
        foreach (var report in reports)
            text.AppendLine($"| {Name(report)} | {report.Controls} | " +
                            string.Join(" | ", MatrixBuilder.Conditions.Select(c => Alarms(report.Conditions[c]))) + " |");
        text.AppendLine($"| {total} | {reportable.Sum(r => r.Controls)} | " +
                        string.Join(" | ", MatrixBuilder.Conditions.Select(c =>
                            $"{reportable.Sum(r => r.Conditions[c].ControlsFlagged)} of {reportable.Sum(r => r.Conditions[c].ControlsRead)}")) + " |");
        text.AppendLine();

        text.AppendLine($"**`{CalorDetectionRunner.EquippedCondition}` against `{CSharpDetectionRunner.EquippedCondition}`, the same defects.** A defect is detected when the condition gives any signal, at build or at run.");
        text.AppendLine();
        text.AppendLine("| Class | Defects | Both detect | Only Calor | Only C# | Neither |");
        text.AppendLine("|---|---|---|---|---|---|");
        foreach (var report in reports)
            text.AppendLine(report.Paired is { } pairs
                ? $"| {Name(report)} | {report.Defects} | {pairs.Both} | {pairs.OnlyCalor} | {pairs.OnlyCSharp} | {pairs.Neither} |"
                : $"| {Name(report)} | {report.Defects} | not drawn: C# is {Unmatched(report.Conditions[CSharpDetectionRunner.EquippedCondition])} | | | |");
        var paired = reportable.Where(r => r.Paired is not null).ToArray();
        text.AppendLine($"| {total}{(withheld.Length > 0 ? " and" : ",")} without the classes not drawn | {paired.Sum(r => r.Defects)} | {paired.Sum(r => r.Paired!.Both)} | " +
                        $"{paired.Sum(r => r.Paired!.OnlyCalor)} | {paired.Sum(r => r.Paired!.OnlyCSharp)} | {paired.Sum(r => r.Paired!.Neither)} |");
        text.AppendLine();

        text.AppendLine($"**Headroom: admitted defects that `{CSharpDetectionRunner.EquippedCondition}` leaves without a signal.**");
        text.AppendLine();
        text.AppendLine("| Class | Defects | Silent | Unmatched | Headroom |");
        text.AppendLine("|---|---|---|---|---|");
        foreach (var report in reports)
            text.AppendLine($"| {Name(report)} | {report.Defects} | {report.HeadroomSilent} | {report.HeadroomUnmatched} | " +
                            $"{report.HeadroomSilent + report.HeadroomUnmatched} of {report.Defects} |");
        text.AppendLine();

        text.AppendLine("**Net detection: defects detected, and controls flagged, each over its own denominator.**");
        text.AppendLine();
        text.AppendLine("| Class | " + string.Join(" | ", MatrixBuilder.Conditions.Select(c => $"`{c}`")) + " |");
        text.AppendLine("|---|" + string.Concat(MatrixBuilder.Conditions.Select(_ => "---|")));
        foreach (var report in reports)
            text.AppendLine($"| {Name(report)} | " + string.Join(" | ", MatrixBuilder.Conditions.Select(c => Net(report, report.Conditions[c]))) + " |");
        return text.ToString();
    }

    private static string Unmatched(ConditionReport condition) => $"unmatched ({condition.Unmatched})";

    private static string Outcomes(ConditionReport condition)
    {
        var parts = DefectOutcomes.Where(outcome => condition.Defects[outcome] > 0)
            .Select(outcome => outcome == CalorDetectionRunner.Unmatched && condition.Unmatched is not null
                ? $"{condition.Defects[outcome]} {Unmatched(condition)}"
                : $"{condition.Defects[outcome]} {outcome}").ToArray();
        return parts.Length == 0 ? "none" : string.Join(", ", parts);
    }

    private static string Alarms(ConditionReport condition) =>
        condition.ControlsRead == 0 && condition.Unmatched is not null ? "not read" : $"{condition.ControlsFlagged} of {condition.ControlsRead}";

    private static string Net(ClassReport report, ConditionReport condition) =>
        condition.Unmatched is not null
            ? Unmatched(condition)
            : $"{condition.Detected} of {report.Defects} detected; {condition.ControlsFlagged} of {condition.ControlsRead} flagged";
}
