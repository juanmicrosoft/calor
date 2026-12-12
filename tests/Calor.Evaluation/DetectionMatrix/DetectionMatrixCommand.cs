using System.CommandLine;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calor.Compiler.Tests;

namespace Calor.Evaluation.DetectionMatrix;

/// <summary>
/// <c>detection-matrix</c>: runs every case under the two Calor and the two C# conditions and
/// runs every witness on each condition's own build, then prints counts per class.
/// <c>--output</c> writes the whole matrix; <c>--report</c> writes the report of the design's
/// section 9 as Markdown; <c>--write-expectations</c> rewrites the four ordinary fixtures that
/// <c>DetectionMatrixTests</c> compares against.
/// </summary>
public static class DetectionMatrixCommand
{
    public const string ExpectationsFile = "calor-expectations.json";
    public const string WitnessExpectationsFile = "witness-expectations.json";
    public const string CSharpExpectationsFile = "csharp-expectations.json";
    public const string MatrixExpectationsFile = "matrix-expectations.json";
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    // Observations hold quotes and angle brackets; escaping them as \u0027 would make the fixture unreadable.
    private static readonly JsonSerializerOptions Relaxed = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Command Create()
    {
        var command = new Command("detection-matrix", "Run the detection matrix for the Calor and C# conditions");
        var output = new Option<string?>("--output") { Description = "Write the matrix (every cell, static row and default witness) as JSON to this file" };
        var write = new Option<bool>("--write-expectations") { Description = $"Rewrite the four expectation fixtures in {DetectionCases.RelativeRoot}" };
        var report = new Option<string?>("--report") { Description = "Write the report (counts per class and condition, the paired table, headroom, net detection) as Markdown to this file" };
        command.Options.Add(output);
        command.Options.Add(report);
        command.Options.Add(write);
        command.SetAction(async (parseResult, _) =>
        {
            var root = ActiveSyntaxInputs.RepositoryRoot;
            var classes = DetectionCases.LoadClasses(root);
            var cases = DetectionCases.LoadCases(root, classes);
            var conditions = CSharpDetectionRunner.LoadConditions(root);
            var matrix = await MatrixBuilder.Build(root, classes, cases, conditions);
            Console.Write(Summary(matrix.StaticRows));
            Console.WriteLine();
            Console.Write(WitnessSummary(cases, matrix.DefaultWitnesses));
            Console.WriteLine();
            Console.Write(MatrixSummary(matrix.Cells));
            Console.Write(UnmatchedSummary(conditions));
            if (parseResult.GetValue(output) is { } path)
                File.WriteAllText(path, JsonSerializer.Serialize(matrix, Relaxed) + "\n");
            if (parseResult.GetValue(report) is { } reportPath)
                File.WriteAllText(reportPath, DetectionMatrixReport.Markdown(DetectionMatrixReport.Build(classes.Values, matrix.Cells, conditions)));
            if (parseResult.GetValue(write))
            {
                string Fixture(string name) => Path.Combine(root, DetectionCases.RelativeRoot, name);
                File.WriteAllText(Fixture(ExpectationsFile), Expectations(CalorRows(matrix.StaticRows)));
                File.WriteAllText(Fixture(CSharpExpectationsFile), CSharpExpectations(CSharpRows(matrix.StaticRows)));
                File.WriteAllText(Fixture(WitnessExpectationsFile), WitnessExpectations(cases, matrix.DefaultWitnesses));
                File.WriteAllText(Fixture(MatrixExpectationsFile), MatrixExpectations(matrix.Cells));
            }
            return 0;
        });
        return command;
    }

    public static IReadOnlyList<MatrixRow> CalorRows(IReadOnlyList<MatrixRow> rows) =>
        rows.Where(row => CalorDetectionRunner.Conditions.Contains(row.Condition)).ToArray();

    public static IReadOnlyList<MatrixRow> CSharpRows(IReadOnlyList<MatrixRow> rows) =>
        rows.Where(row => !CalorDetectionRunner.Conditions.Contains(row.Condition)).ToArray();

    /// <summary>Static counts per class and condition, over every case. Detections and false alarms keep their own denominators.</summary>
    public static string Summary(IReadOnlyList<MatrixRow> rows)
    {
        var text = new StringBuilder();
        text.AppendLine("static, all cases. defects: error/warning/proof/none/unmatched/invalid of n; controls: alarm/none/unmatched/invalid of n");
        void Line(string label, string condition, IEnumerable<MatrixRow> group)
        {
            var defects = group.Where(row => row.Role == DetectionCase.Defect).ToArray();
            var controls = group.Where(row => row.Role == DetectionCase.Control).ToArray();
            int Count(MatrixRow[] of, string outcome) => of.Count(row => row.Outcome == outcome);
            text.AppendLine(
                $"{label,-20} {condition,-15} defects " +
                $"{Count(defects, CalorDetectionRunner.BuildError)}/{Count(defects, CalorDetectionRunner.BuildWarning)}/" +
                $"{Count(defects, CalorDetectionRunner.Proof)}/{Count(defects, CalorDetectionRunner.NoStaticSignal)}/" +
                $"{Count(defects, CalorDetectionRunner.Unmatched)}/{Count(defects, CalorDetectionRunner.Invalid)} of {defects.Length,-3} controls " +
                $"{controls.Count(row => CalorDetectionRunner.IsSignal(row.Outcome))}/{Count(controls, CalorDetectionRunner.NoStaticSignal)}/" +
                $"{Count(controls, CalorDetectionRunner.Unmatched)}/{Count(controls, CalorDetectionRunner.Invalid)} of {controls.Length}");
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
    public static string Expectations(IReadOnlyList<MatrixRow> rows) =>
        Expectations(rows, "detection-matrix-calor-expectations/1", "Static outcomes of the two Calor conditions.");

    /// <summary>The same form for the two C# conditions.</summary>
    public static string CSharpExpectations(IReadOnlyList<MatrixRow> rows) =>
        Expectations(rows, "detection-matrix-csharp-expectations/1",
            "Static outcomes of the two C# conditions (csharp-conditions.json) on each case's twin. " +
            "otherAtSite and outsideSite list every other warning the condition raised; they never count.");

    private static string Expectations(IReadOnlyList<MatrixRow> rows, string schema, string what)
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
            ["schema"] = schema,
            ["note"] = what + " An ordinary fixture: regenerate with " +
                       "`dotnet run --project tests/Calor.Evaluation -- detection-matrix --write-expectations` " +
                       "and review the diff.",
            ["cases"] = cases,
        };
        return root.ToJsonString(Indented) + "\n";
    }

    /// <summary>Admitted cases per class, then every case that is not admitted with its reason.</summary>
    public static string WitnessSummary(IReadOnlyList<DetectionCase> cases, IReadOnlyList<WitnessResult> results)
    {
        var admissions = WitnessRunner.Admissions(cases, results);
        var text = new StringBuilder();
        text.AppendLine("witnesses: admitted defects of n; admitted controls of n");
        void Line(string label, IEnumerable<Admission> group)
        {
            var defects = group.Where(a => a.Role == DetectionCase.Defect).ToArray();
            var controls = group.Where(a => a.Role == DetectionCase.Control).ToArray();
            text.AppendLine($"{label,-20} defects {defects.Count(a => a.Admitted)} of {defects.Length,-3} controls {controls.Count(a => a.Admitted)} of {controls.Length}");
        }
        foreach (var group in admissions.GroupBy(a => a.Class))
            Line(group.Key, group);
        Line("all classes", admissions);
        foreach (var admission in admissions.Where(a => !a.Admitted))
            text.AppendLine($"not admitted: {admission.CaseId} ({admission.Role}): {admission.Reason}");
        return text.ToString();
    }

    /// <summary>The pinned form of the witness runs: build, verdict and each input's observation, per case and language.</summary>
    public static string WitnessExpectations(IReadOnlyList<DetectionCase> cases, IReadOnlyList<WitnessResult> results)
    {
        var admissions = WitnessRunner.Admissions(cases, results).ToDictionary(a => a.CaseId);
        var entries = new JsonObject();
        foreach (var group in results.GroupBy(result => result.CaseId).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var entry = new JsonObject
            {
                ["role"] = admissions[group.Key].Role,
                ["admitted"] = admissions[group.Key].Admitted,
            };
            if (!admissions[group.Key].Admitted)
                entry["reason"] = admissions[group.Key].Reason;
            foreach (var result in group)
                entry[result.Language] = new JsonObject
                {
                    ["build"] = result.Build,
                    ["verdict"] = result.Verdict,
                    ["observed"] = new JsonArray(result.Observed.Select(text => (JsonNode)JsonValue.Create(text)!).ToArray()),
                };
            entries[group.Key] = entry;
        }
        var root = new JsonObject
        {
            ["schema"] = "detection-matrix-witness-expectations/1",
            ["note"] = "What each case's witness inputs showed on both languages' default builds, and whether " +
                       "the case's declared role survived. An ordinary fixture: regenerate with " +
                       "`dotnet run --project tests/Calor.Evaluation -- detection-matrix --write-expectations` " +
                       "and review the diff.",
            ["cases"] = entries,
        };
        return root.ToJsonString(Relaxed) + "\n";
    }

    /// <summary>
    /// The matrix over admitted cases: per class and condition, each defect's channel and each
    /// control's reading. Cases that are not admitted are counted beside the row, never in it.
    /// </summary>
    public static string MatrixSummary(IReadOnlyList<MatrixCell> cells)
    {
        var text = new StringBuilder();
        text.AppendLine("matrix, admitted cases. defects: error/warning/proof/run/silent/unmatched/invalid of n; controls: alarm at build/alarm at run/silent/unmatched/invalid of n; (excluded)");
        void Line(string label, string condition, IEnumerable<MatrixCell> group)
        {
            var admitted = group.Where(cell => cell.Admitted).ToArray();
            var defects = admitted.Where(cell => cell.Role == DetectionCase.Defect).ToArray();
            var controls = admitted.Where(cell => cell.Role == DetectionCase.Control).ToArray();
            int Count(MatrixCell[] of, string outcome) => of.Count(cell => cell.Outcome == outcome);
            text.AppendLine(
                $"{label,-20} {condition,-15} defects " +
                $"{Count(defects, CalorDetectionRunner.BuildError)}/{Count(defects, CalorDetectionRunner.BuildWarning)}/" +
                $"{Count(defects, CalorDetectionRunner.Proof)}/{Count(defects, MatrixBuilder.Run)}/" +
                $"{Count(defects, MatrixBuilder.Silent)}/{Count(defects, CalorDetectionRunner.Unmatched)}/" +
                $"{Count(defects, CalorDetectionRunner.Invalid)} of {defects.Length,-3} controls " +
                $"{controls.Count(cell => CalorDetectionRunner.IsSignal(cell.Outcome))}/{Count(controls, MatrixBuilder.Run)}/" +
                $"{Count(controls, MatrixBuilder.Silent)}/{Count(controls, CalorDetectionRunner.Unmatched)}/" +
                $"{Count(controls, CalorDetectionRunner.Invalid)} of {controls.Length,-3} " +
                $"({group.Count(cell => !cell.Admitted)} excluded)");
        }
        foreach (var group in cells.GroupBy(cell => (cell.Class, cell.Condition)))
            Line(group.Key.Class, group.Key.Condition, group);
        foreach (var group in cells.GroupBy(cell => cell.Condition))
            Line("all classes", group.Key, group);
        return text.ToString();
    }

    /// <summary>Why a condition reads <c>unmatched</c> on a class. The reason is part of the reading: pending work is not a finding.</summary>
    public static string UnmatchedSummary(IReadOnlyList<CSharpCondition> conditions) =>
        string.Concat(conditions.SelectMany(condition => condition.Unmatched.Select(entry =>
            $"unmatched: {condition.Id} on {entry.Key} ({entry.Value})\n")));

    /// <summary>The pinned form of the matrix: per case its admission, and per condition the static outcome, the witness verdict and the cell's outcome.</summary>
    public static string MatrixExpectations(IReadOnlyList<MatrixCell> cells)
    {
        var entries = new JsonObject();
        foreach (var group in cells.GroupBy(cell => cell.CaseId).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var entry = new JsonObject { ["role"] = group.First().Role, ["admitted"] = group.First().Admitted };
            foreach (var cell in group)
                entry[cell.Condition] = new JsonObject
                {
                    ["static"] = cell.Static,
                    ["witness"] = cell.Witness,
                    ["outcome"] = cell.Outcome,
                };
            entries[group.Key] = entry;
        }
        var root = new JsonObject
        {
            ["schema"] = "detection-matrix-expectations/1",
            ["note"] = "One outcome per case and condition: the static outcome of the build, the verdict of the witness " +
                       "on that condition's own build, and the two combined (MatrixBuilder.Outcome). admitted is decided " +
                       "on the two default builds. An ordinary fixture: regenerate with " +
                       "`dotnet run --project tests/Calor.Evaluation -- detection-matrix --write-expectations` " +
                       "and review the diff.",
            ["cases"] = entries,
        };
        return root.ToJsonString(Indented) + "\n";
    }
}
