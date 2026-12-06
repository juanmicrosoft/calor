using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Calor.Soundness.Sweep;

internal static partial class CompileRejectionPolicy
{
    internal static bool HasGeneratedCodeError(JsonObject compile) =>
        compile["diagnostics"]!.AsArray().Any(diagnostic =>
            diagnostic!["severity"]!.GetValue<string>() == "Error"
            && diagnostic["code"]!.GetValue<string>() == "Calor1002");

    internal static JsonObject Check(
        JsonNode? expected, JsonObject elided, string? elidedToken, JsonObject forced, string? forcedToken)
    {
        var expectedCodes = expected?["diagnostics"]?.AsArray()
            .Select(code => code!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray() ?? [];
        var elidedCodes = ErrorCodes(elided);
        var forcedCodes = ErrorCodes(forced);
        var matched = expected?["token"]?.GetValue<string>() == "Unsupported"
            && expectedCodes.Length > 0
            && expectedCodes.All(code => code is "Calor1002/CS0023" or "Calor1002/CS0034" or "Calor1002/CS0220")
            && elided["hasErrors"]?.GetValue<bool>() == true
            && forced["hasErrors"]?.GetValue<bool>() == true
            && elidedToken == "Unsupported" && forcedToken == "Unsupported"
            && expectedCodes.SequenceEqual(elidedCodes)
            && expectedCodes.SequenceEqual(forcedCodes);
        return new JsonObject
        {
            ["matched"] = matched,
            ["expected"] = expected?.DeepClone(),
            ["elided"] = Observation(elided, elidedToken, elidedCodes),
            ["forced"] = Observation(forced, forcedToken, forcedCodes),
        };
    }

    private static JsonObject Observation(JsonObject compile, string? token, string[] codes) => new()
    {
        ["hasErrors"] = compile["hasErrors"]?.DeepClone(),
        ["token"] = token,
        ["diagnostics"] = new JsonArray(codes.Select(code => (JsonNode)code).ToArray()),
    };

    private static string[] ErrorCodes(JsonObject compile) =>
        compile["diagnostics"]!.AsArray()
            .Where(diagnostic => diagnostic!["severity"]!.GetValue<string>() == "Error")
            .Select(diagnostic =>
            {
                var code = diagnostic!["code"]!.GetValue<string>();
                var match = GeneratedCodeError().Match(diagnostic["message"]!.GetValue<string>());
                return code == "Calor1002" && match.Success ? code + "/" + match.Groups[1].Value : code;
            })
            .Order(StringComparer.Ordinal).ToArray();

    [GeneratedRegex(@"^Generated C# failed compilation \((CS[0-9]{4})\):")]
    private static partial Regex GeneratedCodeError();
}
