using System.CommandLine;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calor.Compiler.Tests;

namespace Calor.Evaluation.DetectionMatrix;

/// <summary>
/// <c>detection-matrix</c>: runs every case under the two Calor conditions and prints counts per
/// class. <c>--output</c> writes every row; <c>--write-expectations</c> rewrites the ordinary
/// fixture that <c>DetectionMatrixTests</c> compares against.
/// </summary>
public static class DetectionMatrixCommand
{
    public const string ExpectationsFile = "calor-expectations.json";
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static Command Create()
    {
        var command = new Command("detection-matrix", "Run the detection matrix for the Calor conditions");
        var output = new Option<string?>("--output") { Description = "Write every row as JSON to this file" };
        var write = new Option<bool>("--write-expectations") { Description = $"Rewrite {DetectionCases.RelativeRoot}/{ExpectationsFile}" };
        command.Options.Add(output);
        command.Options.Add(write);
        command.SetAction(parseResult =>
        {
            var root = ActiveSyntaxInputs.RepositoryRoot;
            var classes = DetectionCases.LoadClasses(root);
            var rows = CalorDetectionRunner.RunAll(root, classes, DetectionCases.LoadCases(root, classes));
            Console.Write(Summary(rows));
            if (parseResult.GetValue(output) is { } path)
                File.WriteAllText(path, JsonSerializer.Serialize(rows, Indented) + "\n");
            if (parseResult.GetValue(write))
                File.WriteAllText(Path.Combine(root, DetectionCases.RelativeRoot, ExpectationsFile), Expectations(rows));
            return 0;
        });
        return command;
    }

    /// <summary>Counts per class and condition. Detections and false alarms keep their own denominators.</summary>
    public static string Summary(IReadOnlyList<MatrixRow> rows)
    {
        var text = new StringBuilder();
        text.AppendLine("defects: error/warning/proof/none/invalid of n; controls: alarm/none/invalid of n");
        void Line(string label, string condition, IEnumerable<MatrixRow> group)
        {
            var defects = group.Where(row => row.Role == DetectionCase.Defect).ToArray();
            var controls = group.Where(row => row.Role == DetectionCase.Control).ToArray();
            int Count(MatrixRow[] of, string outcome) => of.Count(row => row.Outcome == outcome);
            text.AppendLine(
                $"{label,-20} {condition,-15} defects " +
                $"{Count(defects, CalorDetectionRunner.BuildError)}/{Count(defects, CalorDetectionRunner.BuildWarning)}/" +
                $"{Count(defects, CalorDetectionRunner.Proof)}/{Count(defects, CalorDetectionRunner.NoStaticSignal)}/" +
                $"{Count(defects, CalorDetectionRunner.Invalid)} of {defects.Length,-3} controls " +
                $"{controls.Count(row => CalorDetectionRunner.IsSignal(row.Outcome))}/" +
                $"{Count(controls, CalorDetectionRunner.NoStaticSignal)}/{Count(controls, CalorDetectionRunner.Invalid)} of {controls.Length}");
        }
        foreach (var group in rows.GroupBy(row => (row.Class, row.Condition)))
            Line(group.Key.Class, group.Key.Condition, group);
        foreach (var group in rows.GroupBy(row => row.Condition))
            Line("all classes", group.Key, group);
        return text.ToString();
    }

    /// <summary>
    /// The pinned form of the matrix: outcome and diagnostic codes per case and condition. Lines
    /// are left out so that editing a subject's comments does not change the fixture.
    /// </summary>
    public static string Expectations(IReadOnlyList<MatrixRow> rows)
    {
        static JsonArray Codes(IEnumerable<MatrixFinding> findings) =>
            new(findings.Select(f => $"{f.Code}:{f.Severity}").Distinct().Order(StringComparer.Ordinal)
                .Select(code => (JsonNode)JsonValue.Create(code)!).ToArray());

        var cases = new JsonObject();
        foreach (var group in rows.GroupBy(row => row.CaseId).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var conditions = new JsonObject();
            foreach (var row in group)
                conditions[row.Condition] = new JsonObject
                {
                    ["outcome"] = row.Outcome,
                    ["inClass"] = Codes(row.InClass),
                    ["otherAtSite"] = Codes(row.OtherAtSite),
                    ["outsideSite"] = Codes(row.OutsideSite),
                };
            cases[group.Key] = conditions;
        }
        var root = new JsonObject
        {
            ["schema"] = "detection-matrix-calor-expectations/1",
            ["note"] = "Static outcomes of the two Calor conditions. An ordinary fixture: regenerate with " +
                       "`dotnet run --project tests/Calor.Evaluation -- detection-matrix --write-expectations` " +
                       "and review the diff.",
            ["cases"] = cases,
        };
        return root.ToJsonString(Indented) + "\n";
    }
}
