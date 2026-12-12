using System.Numerics;
using System.Text.Json.Nodes;

namespace Calor.Evaluation.DetectionMatrix;

/// <summary>
/// A defect class: its arm-neutral property, the run-time oracle that decides whether one
/// execution violated it (<see cref="WitnessRunner"/>), and the diagnostics that count as a
/// detection: Calor's, and those of the C# compiler and the pinned C# analyzers.
/// </summary>
public sealed record DetectionClass(
    string Id,
    bool SpecBearing,
    string Property,
    string Oracle,
    IReadOnlySet<string> CalorBuildCodes,
    IReadOnlySet<string> CalorProofCodes,
    IReadOnlySet<string> CSharpBuildCodes);

/// <summary>
/// One call of the case's function. <see cref="Arguments"/> is one JSON value per parameter;
/// <see cref="Exact"/> is the mathematically exact result, used by the integer-overflow oracle.
/// <see cref="AtMost"/> and <see cref="AtLeast"/> are the bound the case's property puts on the
/// result for these arguments, used by the result-bound oracle. <see cref="Expected"/> is the
/// value a correct function returns for them, used by the expected-result oracle.
/// </summary>
public sealed record WitnessInput(JsonArray Arguments, BigInteger? Exact, int? AtMost = null, int? AtLeast = null, JsonNode? Expected = null);

/// <summary>
/// One program with a declared role. <see cref="CalorPath"/> is repository-relative and
/// <see cref="CalorFunction"/> names one module-level function in it. <see cref="CSharpPath"/> is
/// the hand-written twin, a whole file holding one public static method named
/// <see cref="CSharpFunction"/>. The role is the author's declaration; the witness inputs test it
/// (docs/plans/detection-matrix-design.md, section 3).
/// <para>
/// A seeded pair (<see cref="WholeFile"/>) differs: both sources are the pair's own files under
/// <c>bench/phase0-agent-native/pairs</c>, the program is the whole file, and the function is
/// the one that carries the property. A defect is the pair's starter, a control its reference.
/// </para>
/// <para>
/// An authored case (<see cref="Authored"/>) was written for the matrix. Its Calor function is
/// one of its class's file under <c>programs/</c>, isolated like a subject's.
/// </para>
/// </summary>
public sealed record DetectionCase(
    string Id,
    string Class,
    string Role,
    string Origin,
    string Description,
    string CalorPath,
    string CalorFunction,
    string CSharpPath,
    string CSharpFunction,
    IReadOnlyList<WitnessInput> Witness)
{
    public const string Defect = "defect";
    public const string Control = "control";
    public const string SeededPair = "seeded-pair";
    public const string Authored = "authored";

    /// <summary>The program is the whole source file; nothing is removed before it is compiled.</summary>
    public bool WholeFile => Origin == SeededPair;
}

/// <summary>Reads <c>tests/TestData/DetectionMatrix</c>. Unknown or missing fields are errors, not defaults.</summary>
public static class DetectionCases
{
    public const string RelativeRoot = "tests/TestData/DetectionMatrix";
    private const string ClassSchema = "detection-matrix-classes/1";
    private const string CaseSchema = "detection-matrix-case/1";
    private static readonly string[] Origins = ["subject", DetectionCase.SeededPair, DetectionCase.Authored, "mutant", "external"];
    /// <summary>The seeded pairs' C# files, and under <see cref="ActiveSyntaxRoot"/> their Calor files in current syntax.</summary>
    public const string PairsRoot = "bench/phase0-agent-native/pairs";
    public const string ActiveSyntaxRoot = "tests/TestData/ActiveSyntax";

    public static IReadOnlyDictionary<string, DetectionClass> LoadClasses(string repoRoot)
    {
        var path = Path.Combine(repoRoot, RelativeRoot, "classes.json");
        var root = Parse(path);
        Require(root, path, "schema", "note", "classes");
        Expect(Text(root, "schema", path) == ClassSchema, path, $"schema must be {ClassSchema}");
        var classes = new Dictionary<string, DetectionClass>(StringComparer.Ordinal);
        foreach (var node in root["classes"]!.AsArray())
        {
            var entry = node!.AsObject();
            Require(entry, path, "id", "specBearing", "property", "oracle", "calorBuildCodes", "calorProofCodes", "csharpBuildCodes");
            var detectionClass = new DetectionClass(
                Text(entry, "id", path),
                entry["specBearing"]!.GetValue<bool>(),
                Text(entry, "property", path),
                Text(entry, "oracle", path),
                Codes(entry, "calorBuildCodes"),
                Codes(entry, "calorProofCodes"),
                Codes(entry, "csharpBuildCodes"));
            Expect(classes.TryAdd(detectionClass.Id, detectionClass), path, $"duplicate class {detectionClass.Id}");
            Expect(!detectionClass.CalorBuildCodes.Overlaps(detectionClass.CalorProofCodes), path,
                $"{detectionClass.Id}: a code is both a build and a proof code");
            Expect(WitnessRunner.IsOracle(detectionClass.Oracle), path, $"{detectionClass.Id}: unknown oracle {detectionClass.Oracle}");
        }
        return classes;
    }

    public static IReadOnlyList<DetectionCase> LoadCases(string repoRoot, IReadOnlyDictionary<string, DetectionClass> classes)
    {
        var casesRoot = Path.Combine(repoRoot, RelativeRoot, "cases");
        var cases = new List<DetectionCase>();
        foreach (var path in Directory.EnumerateFiles(casesRoot, "case.json", SearchOption.AllDirectories)
                     .Order(StringComparer.Ordinal))
        {
            var root = Parse(path);
            Require(root, path, "schema", "id", "class", "role", "origin", "description", "sources", "witness");
            Expect(Text(root, "schema", path) == CaseSchema, path, $"schema must be {CaseSchema}");
            var sources = root["sources"]!.AsObject();
            Require(sources, path, "calor", "csharp");
            var calor = sources["calor"]!.AsObject();
            Require(calor, path, "path", "function");
            var csharp = sources["csharp"]!.AsObject();
            Require(csharp, path, "path", "function");
            var detectionCase = new DetectionCase(
                Text(root, "id", path),
                Text(root, "class", path),
                Text(root, "role", path),
                Text(root, "origin", path),
                Text(root, "description", path),
                Text(calor, "path", path),
                Text(calor, "function", path),
                Text(csharp, "path", path),
                Text(csharp, "function", path),
                Witness(root["witness"], path));

            Expect(classes.ContainsKey(detectionCase.Class), path, $"unknown class {detectionCase.Class}");
            Expect(detectionCase.Role is DetectionCase.Defect or DetectionCase.Control, path, "role must be defect or control");
            Expect(Origins.Contains(detectionCase.Origin), path, $"unknown origin {detectionCase.Origin}");
            // The id is the case's directory under cases/, so a moved or copied case cannot keep a stale id.
            var directoryId = Path.GetRelativePath(casesRoot, Path.GetDirectoryName(path)!).Replace('\\', '/');
            Expect(detectionCase.Id == directoryId, path, $"id must equal its directory, {directoryId}");
            Expect(File.Exists(Path.Combine(repoRoot, detectionCase.CalorPath)), path, $"missing source {detectionCase.CalorPath}");
            if (detectionCase.WholeFile)
                ExpectPairSources(detectionCase, path);
            else
                // The twin lives in the case's own directory, so a case is one directory to review.
                Expect(detectionCase.CSharpPath == $"{RelativeRoot}/cases/{directoryId}/twin.cs", path, "the C# twin must be twin.cs in the case directory");
            // One file per class, named as an include so that no inventory of the repository's Calor sources reads it.
            if (detectionCase.Origin == DetectionCase.Authored)
                Expect(detectionCase.CalorPath == $"{RelativeRoot}/programs/{detectionCase.Class}.calr.inc", path,
                    $"an authored case reads {RelativeRoot}/programs/<class>.calr.inc");
            Expect(File.Exists(Path.Combine(repoRoot, detectionCase.CSharpPath)), path, $"missing twin {detectionCase.CSharpPath}");
            Expect(detectionCase.CSharpFunction == detectionCase.CalorFunction, path, "the twin's function keeps the Calor function's name");
            cases.Add(detectionCase);
        }
        return cases;
    }

    /// <summary>
    /// A seeded pair's defect is the pair's starter in both languages and its control is the
    /// pair's reference in both, so the two sources of a case are always the same variant of
    /// the same pair, and the case's id names both.
    /// </summary>
    private static void ExpectPairSources(DetectionCase detectionCase, string path)
    {
        var (variant, folder) = detectionCase.Role == DetectionCase.Defect ? ("starter", "") : ("reference", "reference/");
        var pair = detectionCase.CSharpPath.StartsWith(PairsRoot + "/", StringComparison.Ordinal)
            ? detectionCase.CSharpPath[(PairsRoot.Length + 1)..].Split('/')[0] : "";
        var file = Path.GetFileNameWithoutExtension(detectionCase.CSharpPath);
        Expect(detectionCase.CSharpPath == $"{PairsRoot}/{pair}/{folder}csharp/{file}.cs", path,
            $"a seeded pair's {detectionCase.Role} reads the pair's {variant}: {PairsRoot}/<pair>/{folder}csharp/<file>.cs");
        Expect(detectionCase.CalorPath == $"{ActiveSyntaxRoot}/{PairsRoot}/{pair}/{folder}calor/{file}.calr", path,
            "the Calor source is the current-syntax copy of the same file of the same pair");
        Expect(detectionCase.Id == $"{detectionCase.Class}/{pair}-{variant}", path, $"id must be {detectionCase.Class}/{pair}-{variant}");
    }

    private static IReadOnlyList<WitnessInput> Witness(JsonNode? node, string path)
    {
        Expect(node is JsonObject, path, "witness must be an object");
        var witness = node!.AsObject();
        Require(witness, path, "inputs");
        var inputs = new List<WitnessInput>();
        foreach (var item in witness["inputs"]!.AsArray())
        {
            var input = item!.AsObject();
            Expect(input.ContainsKey("arguments") && input.All(p => p.Key is "arguments" or "exact" or "atMost" or "atLeast" or "expected"), path,
                "a witness input has arguments and, for the integer-overflow oracle, exact, for the result-bound oracle, atMost or atLeast, " +
                "or for the expected-result oracle, expected");
            // Exact results can exceed every .NET integer type's range, so they are read from the JSON text.
            inputs.Add(new WitnessInput(input["arguments"]!.AsArray(),
                input["exact"] is { } exact ? BigInteger.Parse(exact.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture) : null,
                input["atMost"]?.GetValue<int>(), input["atLeast"]?.GetValue<int>(), input["expected"]));
        }
        Expect(inputs.Count > 0, path, "a witness needs at least one input");
        return inputs;
    }

    private static JsonObject Parse(string path) =>
        JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new InvalidDataException($"{path}: not a JSON object");

    private static string Text(JsonObject node, string name, string path)
    {
        var value = node[name]?.GetValue<string>();
        Expect(!string.IsNullOrWhiteSpace(value), path, $"{name} must be a non-empty string");
        return value!;
    }

    private static IReadOnlySet<string> Codes(JsonObject node, string name) =>
        node[name]!.AsArray().Select(code => code!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);

    private static void Require(JsonObject node, string path, params string[] names)
    {
        var actual = node.Select(property => property.Key).Order(StringComparer.Ordinal).ToArray();
        Expect(actual.SequenceEqual(names.Order(StringComparer.Ordinal)), path,
            $"fields must be exactly [{string.Join(", ", names)}], found [{string.Join(", ", actual)}]");
    }

    private static void Expect(bool condition, string path, string message)
    {
        if (!condition)
            throw new InvalidDataException($"{path}: {message}");
    }
}
