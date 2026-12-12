using System.Text.RegularExpressions;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calor.Compiler.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Diagnostic = Calor.Compiler.Diagnostics.Diagnostic;
using DiagnosticSeverity = Calor.Compiler.Diagnostics.DiagnosticSeverity;
using RoslynSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace Calor.Compiler.SelfCheck;

/// <summary>
/// Deep, exemplar-specific drift checks for
/// <c>src/Calor.Compiler/Resources/agent-syntax-exemplar.md</c> — the single-sourced
/// idiom sheet served to agents as <c>calor://primer</c>.
///
/// <para>The exemplar promises "every complete module compiles (the compiler's
/// own tests prove it)". <see cref="CheckCompletePrograms"/> makes that literally
/// true: each complete program is compiled Calor→C# and the <em>generated C#</em>
/// is then compiled with Roslyn's full semantic model. That last step is the point
/// — Calor's own emitter happily produces <c>List&lt;string&gt; x = File.ReadAllLines(p);</c>
/// (the E1a trap: an array assigned to a list, CS0029) and only the C# compiler
/// rejects it. Parse-checking, and even Calor→C# emission, both pass it.</para>
///
/// <para><see cref="CheckArrayBindingTraps"/> guards that same array-vs-collection
/// trap on the copyable <em>fragment</em> reference lines (the "Calls" block, etc.),
/// which intermix prose and free identifiers and so cannot be compiled standalone.
/// Together they make "reintroducing the List&lt;str&gt; ReadAllLines bug fails
/// self-check" true wherever the idiom appears. Regression guard for #712.</para>
/// <para><see cref="CheckAgentTaskReference"/> applies the same compilation check
/// to the generated reference copied into agent-task workspaces.</para>
/// </summary>
public static class ExemplarCompileChecker
{
    public const string TeachingSourcePath = "src/Calor.Compiler/Resources/Teaching/reference.json";
    public const string TeachingReferencePath = "src/Calor.Compiler/Resources/Teaching/Generated/current-language-reference.md";
    public const string ExampleBankSourcePath = "src/Calor.Compiler/Resources/Teaching/example-bank.json";
    public const string ExampleBankPath = "src/Calor.Compiler/Resources/Teaching/Generated/example-bank.json";
    public const string ConstructOnlyShape = "construct-only";

    /// <summary>
    /// #1835: packages the example bank served by <c>calor_help action=example</c>. Index entries
    /// for teaching programs take their source and expectations from <c>reference.json</c>; bank-only
    /// programs live in the bank source, so none of them is rendered into the full reference.
    /// </summary>
    public static string GenerateExampleBank(string teachingSource, string bankSource)
    {
        var teaching = JsonNode.Parse(teachingSource)?.AsObject()
            ?? throw new InvalidDataException("Teaching source must be an object.");
        var bank = JsonNode.Parse(bankSource)?.AsObject()
            ?? throw new InvalidDataException("Example bank source must be an object.");
        if (bank["schemaVersion"]?.GetValue<int>() != 1)
            throw new InvalidDataException("Unsupported example bank schema version.");
        string Text(JsonNode? node, string key, string owner) =>
            node?[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
                ? text : throw new InvalidDataException($"Example bank '{owner}': field '{key}' must be nonblank text.");
        var programs = teaching["programs"]!.AsArray().Select(p => p!)
            .ToDictionary(p => Text(p, "id", "reference"), StringComparer.Ordinal);
        var constructs = teaching["constructs"]!.AsArray()
            .Select(c => Text(c, "id", "reference")).ToHashSet(StringComparer.Ordinal);
        var shapes = bank["shapes"]?.AsObject()
            ?? throw new InvalidDataException("Example bank must define its shapes.");
        var entries = new JsonArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var queries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in bank["entries"]?.AsArray() ?? throw new InvalidDataException("Example bank has no entries."))
        {
            var id = Text(node, "id", "entry");
            if (!ids.Add(id))
                throw new InvalidDataException($"Example bank '{id}' is listed twice.");
            var shape = Text(node, "shape", id);
            if (shape != ConstructOnlyShape && !shapes.ContainsKey(shape))
                throw new InvalidDataException($"Example bank '{id}': unknown shape '{shape}'.");
            var query = Text(node, "query", id);
            if (query.IndexOfAny(['\r', '\n']) >= 0 || !queries.Add(query.Trim()))
                throw new InvalidDataException($"Example bank '{id}': the lookup query must be one unique line.");
            if (node!["constructs"] is not JsonArray { Count: > 0 } linked
                || linked.Any(c => c is not JsonValue v || !v.TryGetValue<string>(out var cid) || !constructs.Contains(cid)))
                throw new InvalidDataException($"Example bank '{id}': constructs must name reference constructs.");
            var owned = node["calor"] != null;
            JsonNode program;
            if (programs.TryGetValue(id, out var referenceProgram))
            {
                if (owned || node["title"] != null || node["expectations"] != null || node["cannotRun"] != null)
                    throw new InvalidDataException($"Example bank '{id}' indexes a reference program; its source, title and expectations stay in reference.json.");
                program = referenceProgram;
            }
            else if (owned)
                program = node;
            else
                throw new InvalidDataException($"Example bank '{id}' is neither a reference program nor a bank program.");
            var source = Text(program, "calor", id);
            if (!StartsWithModule(source.Split('\n')))
                throw new InvalidDataException($"Example bank '{id}' must declare a complete module.");
            if ((program["expectations"] != null) == (program["cannotRun"] != null))
                throw new InvalidDataException($"Example bank '{id}': provide either expectations or cannotRun.");
            var entry = new JsonObject
            {
                ["id"] = id,
                ["title"] = Text(program, "title", id),
                ["shape"] = shape,
                ["constructs"] = linked.DeepClone(),
                ["query"] = query.Trim(),
                ["source"] = owned ? "bank" : "reference",
            };
            if (program["expectations"] is { } expectations)
                entry["expectations"] = expectations.DeepClone();
            else
                entry["cannotRun"] = Text(program, "cannotRun", id);
            entry["calor"] = source.TrimEnd();
            entries.Add(entry);
        }
        var missing = programs.Keys.Where(id => !ids.Contains(id)).ToList();
        if (missing.Count > 0)
            throw new InvalidDataException($"Example bank does not index teaching programs: {string.Join(", ", missing)}.");
        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        return new JsonObject
        {
            ["starter"] = Text(teaching, "starterProgram", "reference"),
            ["shapes"] = shapes.DeepClone(),
            ["entries"] = entries
        }.ToJsonString(options) + "\n";
    }

    /// <summary>Renders checked-in teaching mirrors; runtime consumers read only packaged output.</summary>
    public static IReadOnlyDictionary<string, string> GenerateTeachingResources(string source)
    {
        var root = JsonNode.Parse(source)?.AsObject()
            ?? throw new InvalidDataException("Teaching source must be an object.");
        if (root["schemaVersion"]?.GetValue<int>() != 1)
            throw new InvalidDataException("Unsupported teaching schema version.");
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string Text(JsonNode node, string key) => node[key]?.GetValue<string>()
            ?? throw new InvalidDataException($"Teaching field '{key}' is missing.");
        string Json(JsonNode node) => node.ToJsonString(options) + "\n";
        var constructs = root["constructs"]!.AsArray();
        var programs = root["programs"]!.AsArray().Select(p => p!).ToDictionary(p => Text(p, "id"), StringComparer.Ordinal);
        if (constructs.Count == 0 || programs.Count == 0)
            throw new InvalidDataException("Teaching source must contain constructs and complete examples.");
        var starterId = Text(root, "starterProgram");
        if (!programs.TryGetValue(starterId, out var starter))
            throw new InvalidDataException($"Unknown starter teaching program '{starterId}'.");
        foreach (var (id, program) in programs)
            if (!StartsWithModule(Text(program, "calor").Split('\n')))
                throw new InvalidDataException($"Teaching program '{id}' must declare a complete module.");
        var byId = constructs.Select(c => c!).ToDictionary(c => Text(c, "id"), StringComparer.Ordinal);
        var effectCodes = root["catalogs"]!["effects.json"]!["effects"]!.AsArray()
            .Select(effect => Text(effect!, "code")).ToArray();
        if (effectCodes.Distinct(StringComparer.Ordinal).Count() != effectCodes.Length
            || !effectCodes.ToHashSet(StringComparer.Ordinal).SetEquals(Effects.EffectCodes.DocumentedCompactCodes))
            throw new InvalidDataException("Teaching effects must match the current non-legacy effect registry.");
        foreach (var construct in byId.Values)
        {
            foreach (var key in new[] { "csharpConstruct", "calorSyntax", "description", "csharpEquivalent" })
                _ = Text(construct, key);
            if (construct["keywords"]!.AsArray().Count == 0)
                throw new InvalidDataException($"Construct '{Text(construct, "id")}' has no keywords.");
            if (construct["lookupOnly"]?.GetValue<bool>() != true && construct["programs"]!.AsArray().Count == 0)
                throw new InvalidDataException($"Construct '{Text(construct, "id")}' has no complete example.");
            foreach (var id in construct["programs"]!.AsArray())
                if (!programs.ContainsKey(id!.GetValue<string>()))
                    throw new InvalidDataException($"Unknown teaching program '{id}'.");
        }
        var primerIds = root["primer"]!["programs"]!.AsArray().Select(id => id!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, program) in programs)
            if (IsNotRendered(program) && (id == starterId || primerIds.Contains(id)))
                throw new InvalidDataException($"Teaching program '{id}' is marked notRendered but taught by the primer.");
        // #1734: the rendered reference carries `description`; lookup and hover also get `details`.
        string LookupDescription(JsonNode construct) => construct["details"]?.GetValue<string>() is { Length: > 0 } details
            ? Text(construct, "description") + " " + details
            : Text(construct, "description");
        var lookupConstructs = constructs.DeepClone().AsArray();
        foreach (var construct in lookupConstructs)
        {
            construct!["description"] = LookupDescription(construct);
            construct.AsObject().Remove("details");
            construct!["examples"] = new JsonArray(construct["programs"]!.AsArray()
                .Select(id => (JsonNode)new JsonObject
                {
                    ["csharp"] = Text(construct, "csharpEquivalent"),
                    ["calor"] = Text(programs[id!.GetValue<string>()], "calor")
                }).ToArray());
        }

        var tags = root["tags"]!.DeepClone().AsObject();
        foreach (var (_, tag) in tags)
        {
            if (tag!["construct"] is not { } target)
                continue;
            var construct = byId[target.GetValue<string>()];
            tag["name"] ??= Text(construct, "csharpConstruct");
            tag["syntax"] = Text(construct, "calorSyntax");
            tag["description"] = LookupDescription(construct);
            tag["csharpEquivalent"] = Text(construct, "csharpEquivalent");
            tag.AsObject().Remove("construct");
        }

        const string banner = "<!-- Generated from src/Calor.Compiler/Resources/Teaching/reference.json by calor self-check docs --fix. Do not edit. -->\n\n";
        var reference = new StringBuilder(banner);
        // #1822: one procedure sentence, shared by the reference and the calor_help features answer.
        var preservedCSharp = Text(root, "preservedCSharp");
        reference.Append(Text(root, "introduction")).Append(preservedCSharp).Append("\n\n")
            .Append(Text(root, "overview")).Append('\n');
        // #1734: the rendered reference is the summary surface. C# equivalents and `details`
        // stay in calor_help action=syntax and hover; #1823 decision 5c leaves notRendered
        // constructs and programs out of the rendering.
        foreach (var construct in byId.Values.Where(c => !IsNotRendered(c)))
        {
            reference.Append("## ").Append(Text(construct, "csharpConstruct")).Append("\n\n")
                .Append(Text(construct, "description")).Append("\n\n")
                .Append("Syntax: `").Append(Text(construct, "calorSyntax")).Append('`');
            var examples = construct["programs"]!.AsArray().Select(id => id!.GetValue<string>())
                .Where(id => !IsNotRendered(programs[id])).ToArray();
            if (examples.Length > 0)
                reference.Append(" Examples: ").Append(string.Join(", ", examples)).Append('.');
            reference.Append("\n\n");
        }
        var renderedProgramSources = programs.Where(pair => !IsNotRendered(pair.Value)).ToArray();
        foreach (var (id, program) in renderedProgramSources)
        {
            reference.Append("## Example ").Append(id).Append("\n\n")
                .Append(Text(program, "title")).Append("\n\n```calor\n")
                .Append(Text(program, "calor").TrimEnd()).Append("\n```\n\n");
        }

        var referenceText = reference.ToString().TrimEnd() + "\n";
        var renderedPrograms = ExtractAgentTaskPrograms(referenceText);
        if (renderedPrograms.Count != renderedProgramSources.Length || !renderedPrograms.Zip(renderedProgramSources.Select(pair => pair.Value))
                .All(pair => !pair.First.Wrapped && pair.First.Source == Text(pair.Second, "calor").TrimEnd()))
            throw new InvalidDataException("Generated reference must preserve every teaching program not marked notRendered, without splitting or wrapping it.");
        var primerSource = root["primer"]!;
        var primer = new StringBuilder(banner).Append(Text(primerSource, "introduction"))
            .Append("## Complete programs (the compiler's tests prove every one compiles)\n\n");
        foreach (var id in primerSource["programs"]!.AsArray())
            primer.Append("```calor\n").Append(Text(programs[id!.GetValue<string>()], "calor").TrimEnd()).Append("\n```\n\n");
        primer.Append(Text(primerSource, "mistakes"));
        // #1823 decision 3: the rules ride in the agent file; the MCP server sends a pointer.
        var instructions = Text(root, "agentInstructions");
        var serverInstructions = Text(root, "serverInstructions");
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TeachingReferencePath] = referenceText,
            [RelativePath.Replace('\\', '/')] = primer.ToString(),
            ["src/Calor.Compiler/Resources/calor-syntax-documentation.json"] = Json(new JsonObject
            {
                ["version"] = root["version"]!.DeepClone(),
                ["constructs"] = lookupConstructs,
                ["tags"] = tags
            }),
            ["src/Calor.Compiler/Resources/Teaching/Generated/server-instructions.md"] = serverInstructions,
            ["src/Calor.Compiler/Resources/Teaching/Generated/overview.md"] = Text(root, "overview"),
            ["src/Calor.Compiler/Resources/Teaching/Generated/preserved-csharp.md"] = preservedCSharp + "\n",
            ["src/Calor.Compiler/Resources/Teaching/Generated/starter.calr.txt"] = Text(starter, "calor").TrimEnd('\r', '\n') + "\n",
            ["docs/syntax-reference/current-language.md"] =
                "---\nlayout: default\ntitle: Current language reference\nparent: Syntax Reference\n"
                + "nav_order: 0\npermalink: /syntax-reference/current-language/\n---\n\n" + referenceText,
        };
        // The templates are copied into every user project and re-read on every agent turn,
        // so they omit the repository-path banner (#1603 token budget, TokenBudgetTests);
        // the BEGIN marker already says not to edit, and self-check docs still detects drift.
        static string AgentTemplate(string text) =>
            "<!-- BEGIN CalorC SECTION - DO NOT EDIT -->\n<!-- calor-template-version: 1 -->\n"
            + "## Calor-First Project\n\n" + text
            + "\n*Generated by calor v{{VERSION}}*\n<!-- END CalorC SECTION -->\n";
        // #1650: `agents` holds only what differs per agent; the shared rules stay in agentInstructions.
        if (root["agents"] is not JsonObject agents)
        {
            foreach (var template in new[] { "CLAUDE", "AGENTS", "GEMINI", "copilot-instructions" })
                outputs[$"src/Calor.Compiler/Resources/Templates/{template}.md.template"] = AgentTemplate(instructions);
        }
        else
        {
            if (!agents.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(Init.AiInitializerFactory.SupportedAgents))
                throw new InvalidDataException("Teaching agents must list exactly the agents calor init supports: "
                    + string.Join(", ", Init.AiInitializerFactory.SupportedAgents) + ".");
            var manifest = new JsonObject();
            foreach (var (agent, entry) in agents)
            {
                var file = Text(entry!, "instructionFile");
                var primerDefault = Text(entry!, "defaultPrimer");
                if (primerDefault is not ("inline" or "pointer"))
                    throw new InvalidDataException($"Teaching agent '{agent}' defaultPrimer must be 'inline' or 'pointer'.");
                var writeHook = entry!["writeHook"]?.GetValue<bool>()
                    ?? throw new InvalidDataException($"Teaching agent '{agent}' must state writeHook.");
                var text = instructions.TrimEnd('\n') + "\n\n" + Text(entry!, "closing").TrimEnd('\n') + "\n";
                if (!writeHook && ClaimsHook(text))
                    throw new InvalidDataException($"Teaching agent '{agent}' installs no write hook, but its text claims one.");
                outputs[$"src/Calor.Compiler/Resources/Templates/{Path.GetFileName(file)}.template"] = AgentTemplate(text);
                manifest[agent] = new JsonObject
                {
                    ["instructionFile"] = file,
                    ["defaultPrimer"] = primerDefault,
                    ["writeHook"] = writeHook
                };
            }
            outputs["src/Calor.Compiler/Resources/Teaching/Generated/agents.json"] = Json(manifest);
        }
        foreach (var (name, value) in root["catalogs"]!.AsObject())
            outputs["src/Calor.Compiler/Resources/Teaching/Generated/" + name] =
                name.EndsWith(".json", StringComparison.Ordinal) ? Json(value!) : value!.GetValue<string>();
        outputs["src/Calor.Compiler/Resources/Teaching/Generated/tags.json"] = Json(new JsonObject
        {
            ["tags"] = JsonSerializer.SerializeToNode(tags.Select(pair => new
            {
                open = pair.Value!["syntax"]!.GetValue<string>(),
                close = pair.Value["close"]?.GetValue<string>() ?? "(none)",
                tag = pair.Key,
                description = pair.Value["description"]!.GetValue<string>(),
                csharpEquivalent = pair.Value["csharpEquivalent"]!.GetValue<string>()
            }).ToArray(), options),
            ["closingTagRules"] = "Structural blocks end at dedent. Calls, block lambdas, do-while conditions and value literals use their documented delimiters."
        });
        // MDX prose needs escaping; code fences remain byte-identical to the agent reference.
        var mdx = new StringBuilder("---\ntitle: Current language reference\ndescription: Generated current Calor constructs and complete examples\n---\n\n");
        var inFence = false;
        foreach (var line in referenceText.Split('\n'))
        {
            if (line.StartsWith("```", StringComparison.Ordinal))
                inFence = !inFence;
            if (line.StartsWith("<!--", StringComparison.Ordinal))
                mdx.Append("{/* Generated from Teaching/reference.json by calor self-check docs --fix. */}");
            else
                mdx.Append(inFence || line.StartsWith("```", StringComparison.Ordinal) ? line :
                    line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("{", "&#123;").Replace("}", "&#125;"));
            mdx.Append('\n');
        }
        outputs["website/content/syntax-reference/current-language.mdx"] = mdx.ToString().TrimEnd() + "\n";
        return outputs;
    }

    /// <summary>#1823 decision 5c: a construct or program marked <c>notRendered</c> (a form only
    /// the converter emits, or one over the reference budget) is kept for lookup and hover but
    /// left out of the rendered reference.</summary>
    internal static bool IsNotRendered(JsonNode node) => node["notRendered"]?.GetValue<bool>() == true;

    // A binding whose initializer is a call to an array-returning BCL API, e.g.
    // "let string[]:lines = File.ReadAllLines(path)". Captures the declared
    // binding type and the API so the type can be required to be the array form.
    // The recognized APIs come from the shared Analysis.ArrayReturningBcl table
    // (same source the language-level Calor0254 check uses), so the docs-level lint
    // and the compiler diagnostic cannot drift apart. This only guards the fragment
    // reference lines that cannot be compiled; the complete programs get the real
    // Roslyn compile, which catches array/collection mismatches for any API.
    private static readonly Regex ArrayReturningBinding = new(
        @"\b(?:let|var)\s+(?<type>[^=\r\n]+?)\s*:\s*@?[A-Za-z_][A-Za-z0-9_]*\s*=\s*" +
        @"(?<api>" +
        string.Join("|", Analysis.ArrayReturningBcl.Methods.Keys.Select(Regex.Escape)) +
        @")\s*[}(]",
        RegexOptions.Compiled);

    /// <summary>The exemplar's repository-relative path.</summary>
    public static readonly string RelativePath =
        System.IO.Path.Combine("src", "Calor.Compiler", "Resources", "agent-syntax-exemplar.md");

    /// <summary>A complete module program lifted from a fenced block, with the document
    /// line of its first content line (for diagnostic anchoring) and whether the
    /// block was exempted by a preceding <c>drift:ignore</c> marker.</summary>
    public sealed record ExemplarProgram(string Source, int FirstContentLine, bool Suppressed);

    /// <summary>
    /// Runs every exemplar-specific check and returns findings (empty = clean).
    /// </summary>
    public static List<Diagnostic> Check(DocFile exemplar)
    {
        var diagnostics = new List<Diagnostic>();
        CheckCompletePrograms(exemplar, diagnostics);
        CheckArrayBindingTraps(exemplar, diagnostics);
        return diagnostics;
    }

    /// <summary>
    /// Compiles every complete §M program in the exemplar Calor→C→Roslyn and
    /// reports any error that the full C# compile surfaces (including semantic
    /// type errors the Calor pipeline itself does not reject).
    /// </summary>
    public static void CheckCompletePrograms(DocFile exemplar, List<Diagnostic> diagnostics)
    {
        foreach (var program in ExtractCompletePrograms(exemplar.Content))
        {
            // A drift:ignore marker on the line before the fence exempts the block
            // (same escape hatch the rest of self-check honors).
            if (program.Suppressed)
            {
                continue;
            }

            // Stage 1: Calor → C#. A failure here is a genuine Calor-level error.
            // A test program (using Xunit) binds and validates against the shipped test framework.
            var references = Commands.TestCommand.ShippedTestFrameworkFor(program.Source);
            CompilationResult result;
            try
            {
                result = references == null
                    ? Program.Compile(program.Source, exemplar.Path)
                    : Program.Compile(program.Source, exemplar.Path,
                        new CompilationOptions { ReferencedAssemblyPaths = references });
            }
            catch (Exception ex)
            {
                diagnostics.Add(new Diagnostic(
                    DiagnosticCode.DocDriftExampleCompileError, DiagnosticSeverity.Error,
                    $"Exemplar program crashed the Calor compiler: {ex.Message}",
                    exemplar.Path, program.FirstContentLine, 1));
                continue;
            }

            if (result.Diagnostics.HasErrors)
            {
                foreach (var error in result.Diagnostics.Errors)
                {
                    diagnostics.Add(new Diagnostic(
                        DiagnosticCode.DocDriftExampleCompileError, DiagnosticSeverity.Error,
                        $"Exemplar program does not compile (Calor): {error.Code}: {error.Message}",
                        exemplar.Path,
                        program.FirstContentLine + Math.Max(error.Span.Line - 1, 0),
                        Math.Max(error.Span.Column, 1)));
                }

                continue;
            }

            // Stage 2: the generated C# through Roslyn's semantic model. This is
            // the only layer that catches type errors like the List<str>/[str] trap.
            foreach (var message in RoslynErrors(result.GeneratedCode, references))
            {
                diagnostics.Add(new Diagnostic(
                    DiagnosticCode.DocDriftExampleCompileError, DiagnosticSeverity.Error,
                    $"Exemplar program emits C# that does not compile: {message}",
                    exemplar.Path, program.FirstContentLine, 1));
            }
        }
    }

    /// <summary>
    /// Lints the exemplar for the array-vs-collection trap: a binding fed by an
    /// array-returning BCL call must declare the array form (<c>[T]</c>), never a
    /// generic collection like <c>List&lt;T&gt;</c>. Catches the E1a bug even on
    /// the copyable fragment reference lines, which cannot be compiled standalone.
    /// </summary>
    public static void CheckArrayBindingTraps(DocFile exemplar, List<Diagnostic> diagnostics)
    {
        var lines = exemplar.Content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var match = ArrayReturningBinding.Match(lines[i]);
            if (!match.Success)
            {
                continue;
            }

            // Honor the repo-wide drift:ignore escape (e.g. a deliberate "do NOT
            // write this" negative example in the Common mistakes section).
            if (i > 0 && lines[i - 1].Contains(DocDriftChecker.SuppressionMarker, StringComparison.Ordinal))
            {
                continue;
            }

            var type = match.Groups["type"].Value.Trim();
            if (type.StartsWith("[", StringComparison.Ordinal) || type.EndsWith("[]", StringComparison.Ordinal))
            {
                continue;
            }

            var api = match.Groups["api"].Value;
            diagnostics.Add(new Diagnostic(
                DiagnosticCode.DocDriftArrayBindingTrap, DiagnosticSeverity.Error,
                $"Exemplar binds {api} (returns an array) to type '{type}'; use the array form " +
                $"'T[]', not a generic collection — copying this into C# is a CS0029 type error " +
                $"(the E1a trap).",
                exemplar.Path, i + 1, match.Index + 1));
        }
    }

    /// <summary>
    /// Lifts every complete module out of a <c>```calor</c>-tagged
    /// fenced block. Leading comments do not hide the module header. The fence is
    /// what distinguishes a compilable program from the prose-annotated reference
    /// blocks (which use bare <c>```</c> fences and may open with a shape line like
    /// <c>module Name   Module</c>) and the "common mistakes" block (deliberately
    /// non-compiling).
    /// </summary>
    public static IReadOnlyList<ExemplarProgram> ExtractCompletePrograms(string markdown)
    {
        var programs = new List<ExemplarProgram>();
        var lines = markdown.Split('\n');
        var insideFence = false;      // inside any fenced block
        List<string>? current = null; // non-null only while capturing a ```calor block
        var fenceContentStart = 0;
        var suppressed = false;       // drift:ignore on the line before the opening fence

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimEnd('\r').TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (insideFence)
                {
                    // Closing fence. Finalize if we were capturing a calor block.
                    if (current != null)
                    {
                        if (StartsWithModule(current))
                        {
                            programs.Add(new ExemplarProgram(
                                string.Join("\n", current) + "\n", fenceContentStart, suppressed));
                        }

                        current = null;
                    }

                    insideFence = false;
                }
                else
                {
                    // Opening fence. Only ```calor blocks are captured.
                    insideFence = true;
                    if (trimmed[3..].Trim() == "calor")
                    {
                        current = [];
                        fenceContentStart = i + 2; // 1-based line of the first content line
                        suppressed = i > 0 &&
                            lines[i - 1].Contains(DocDriftChecker.SuppressionMarker, StringComparison.Ordinal);
                    }
                }

                continue;
            }

            current?.Add(lines[i].TrimEnd('\r'));
        }

        return programs;
    }

    public static readonly string AgentTaskReferencePath =
        TeachingReferencePath;

    // A retired `§M` header also starts a program, so a stale module example in the docs is
    // compiled and rejected; other retired fragments (`§MT`, `§FOREACH`) are skipped as before.
    private static readonly Regex ModuleStart = new(@"^(?:module(?:\s|$)|§M(?:\s|\{|$))");
    private static readonly Regex ReferenceDeclaration = new(
        @"^(?:module|func|class|record|interface|delegate)\s");

    /// <summary>True when agent text mentions a hook other than to say there is no write hook.</summary>
    internal static bool ClaimsHook(string text) =>
        Regex.Replace(text, @"\bno write hook\b", "", RegexOptions.IgnoreCase)
            .Contains("hook", StringComparison.OrdinalIgnoreCase);

    internal static bool StartsWithModule(IEnumerable<string> lines)
    {
        var first = lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)
            && !line.TrimStart().StartsWith("//", StringComparison.Ordinal));
        return first != null && ModuleStart.IsMatch(first.TrimStart());
    }

    public sealed record ReferenceProgram(string Source, int FirstContentLine, bool Wrapped);

    public static IReadOnlyList<ReferenceProgram> ExtractAgentTaskPrograms(string helperSource)
    {
        var lines = helperSource.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var programs = new List<ReferenceProgram>();
        string? language = null;
        var contentStart = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (!line.StartsWith("```", StringComparison.Ordinal))
                continue;
            if (language == null)
            {
                language = line[3..].Trim();
                contentStart = index + 1;
                continue;
            }
            if (line != "```")
                throw new InvalidDataException($"Agent reference has an unclosed fence before line {index + 1}.");

            var first = contentStart;
            while (first < index && (string.IsNullOrWhiteSpace(lines[first])
                || lines[first].TrimStart().StartsWith("//", StringComparison.Ordinal)))
                first++;
            if (language == "calor-fragment" || first == index || !ReferenceDeclaration.IsMatch(lines[first].TrimStart()))
            {
                language = null;
                continue;
            }
            if (language is not ("" or "calor"))
                throw new InvalidDataException($"Complete Calor example at line {first + 1} has unexpected fence language '{language}'.");
            var body = string.Join("\n", lines[contentStart..index]);
            var wrapped = !ModuleStart.IsMatch(lines[first].TrimStart());
            if (wrapped)
                body = $"module AgentReference{programs.Count}\n"
                    + string.Join("\n", body.Split('\n').Select(line => "  " + line));
            programs.Add(new(body, contentStart + 1, wrapped));
            language = null;
        }
        if (language != null)
            throw new InvalidDataException($"Agent reference has an unterminated fence at line {contentStart}.");
        return programs;
    }

    public static List<Diagnostic> CheckAgentTaskReference(DocFile helper)
    {
        var diagnostics = new List<Diagnostic>();
        IReadOnlyList<ReferenceProgram> programs;
        try
        {
            programs = ExtractAgentTaskPrograms(helper.Content);
            if (programs.Count == 0)
                throw new InvalidDataException("Agent reference contains no complete examples.");
        }
        catch (InvalidDataException exception)
        {
            diagnostics.Add(new(DiagnosticCode.DocDriftExampleCompileError, DiagnosticSeverity.Error,
                exception.Message, helper.Path, 1, 1));
            return diagnostics;
        }

        foreach (var program in programs)
        {
            var example = new DocFile(helper.Path, "```calor\n" + program.Source + "\n```\n");
            var findings = new List<Diagnostic>();
            CheckCompletePrograms(example, findings);
            foreach (var finding in findings)
                diagnostics.Add(new(finding.Code, finding.Severity, finding.Message,
                    helper.Path,
                    program.FirstContentLine + Math.Max(0, finding.Span.Line - (program.Wrapped ? 3 : 2)),
                    Math.Max(1, finding.Span.Column - (program.Wrapped ? 2 : 0))));
        }
        return diagnostics;
    }

    /// <summary>
    /// Compiles generated C# with Roslyn's semantic model and returns error
    /// messages (empty = compiles cleanly). Warnings are ignored. Delegates to
    /// the shared <see cref="CodeGen.GeneratedCSharpCompiler"/> infrastructure
    /// (TPA reference set + Calor.Runtime + the SDK's implicit global usings),
    /// so the self-check, migration, and test compiles cannot drift apart (#761).
    /// </summary>
    public static IReadOnlyList<string> RoslynErrors(string generatedCSharp, IEnumerable<string>? references = null)
    {
        return CodeGen.GeneratedCSharpCompiler.Validate(
                [new CodeGen.GeneratedCSharpSource(generatedCSharp, "generated-0.g.cs")], references)
            .CompilationErrors
            .Select(d => $"{d.Id}: {d.GetMessage()}")
            .ToList();
    }
}
