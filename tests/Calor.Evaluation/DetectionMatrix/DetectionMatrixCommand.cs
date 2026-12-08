using System.CommandLine;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calor.Compiler.Tests;

namespace Calor.Evaluation.DetectionMatrix;

/// <summary>
/// <c>detection-matrix</c>: runs every case under the two Calor conditions and runs every
/// witness on both languages, then prints counts per class. <c>--output</c> writes every static
/// row; <c>--write-expectations</c> rewrites the two ordinary fixtures that
/// <c>DetectionMatrixTests</c> compares against.
/// </summary>
public static class DetectionMatrixCommand
{
    public const string ExpectationsFile = "calor-expectations.json";
    public const string WitnessExpectationsFile = "witness-expectations.json";
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    // Observations hold quotes and angle brackets; escaping them as \u0027 would make the fixture unreadable.
    private static readonly JsonSerializerOptions Relaxed = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Command Create()
    {
        var command = new Command("detection-matrix", "Run the detection matrix for the Calor conditions");
        var output = new Option<string?>("--output") { Description = "Write every row as JSON to this file" };
        var write = new Option<bool>("--write-expectations") { Description = $"Rewrite {ExpectationsFile} and {WitnessExpectationsFile} in {DetectionCases.RelativeRoot}" };
        command.Options.Add(output);
        command.Options.Add(write);
        command.SetAction(async (parseResult, _) =>
        {
            var root = ActiveSyntaxInputs.RepositoryRoot;
            var classes = DetectionCases.LoadClasses(root);
            var cases = DetectionCases.LoadCases(root, classes);
            var rows = CalorDetectionRunner.RunAll(root, classes, cases);
            Console.Write(Summary(rows));
            var witnesses = await WitnessRunner.RunAll(root, classes, cases);
            Console.WriteLine();
            Console.Write(WitnessSummary(cases, witnesses));
            if (parseResult.GetValue(output) is { } path)
                File.WriteAllText(path, JsonSerializer.Serialize(rows, Indented) + "\n");
            if (parseResult.GetValue(write))
            {
                File.WriteAllText(Path.Combine(root, DetectionCases.RelativeRoot, ExpectationsFile), Expectations(rows));
                File.WriteAllText(Path.Combine(root, DetectionCases.RelativeRoot, WitnessExpectationsFile), WitnessExpectations(cases, witnesses));
            }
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
}
