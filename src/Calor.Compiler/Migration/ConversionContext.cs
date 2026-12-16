using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Calor.Compiler.Migration;

/// <summary>
/// Severity level for conversion issues.
/// </summary>
public enum ConversionIssueSeverity
{
    Info,
    Warning,
    Error
}

/// <summary>
/// Represents a single instance of an unsupported feature usage.
/// </summary>
public sealed class UnsupportedFeatureInstance
{
    public required string Code { get; init; }
    public required int Line { get; init; }
    public string? Suggestion { get; init; }
}

/// <summary>
/// Detailed explanation of conversion issues and unsupported features.
/// </summary>
public sealed class ConversionExplanation
{
    /// <summary>
    /// Dictionary of feature name → list of instances where that feature was used.
    /// </summary>
    public required Dictionary<string, List<UnsupportedFeatureInstance>> UnsupportedFeatures { get; init; }

    /// <summary>
    /// Total count of unsupported feature instances.
    /// </summary>
    public int TotalUnsupportedCount { get; init; }

    /// <summary>
    /// List of partially supported features that were used (may need review).
    /// </summary>
    public required List<string> PartialFeatures { get; init; }

    /// <summary>
    /// List of features that require manual conversion.
    /// </summary>
    public required List<string> ManualRequiredFeatures { get; init; }

    /// <summary>
    /// Returns feature names and occurrence counts only (no source code).
    /// </summary>
    public Dictionary<string, int> GetFeatureCounts()
    {
        return UnsupportedFeatures.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value.Count);
    }

    /// <summary>
    /// Formats the explanation as a human-readable string for CLI output.
    /// </summary>
    public string FormatForCli()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== Conversion Explanation ===");
        sb.AppendLine();

        if (UnsupportedFeatures.Count > 0)
        {
            sb.AppendLine($"Unsupported Features ({TotalUnsupportedCount} instance(s)):");
            foreach (var (feature, instances) in UnsupportedFeatures)
            {
                sb.AppendLine($"  [{feature}] - {instances.Count} occurrence(s)");
                foreach (var instance in instances.Take(3))
                {
                    sb.AppendLine($"    (line {instance.Line}): {instance.Code}");
                    if (!string.IsNullOrEmpty(instance.Suggestion))
                    {
                        sb.AppendLine($"      Suggestion: {instance.Suggestion}");
                    }
                }
                if (instances.Count > 3)
                {
                    sb.AppendLine($"    ... and {instances.Count - 3} more");
                }
            }
            sb.AppendLine();
        }

        if (PartialFeatures.Count > 0)
        {
            sb.AppendLine("Partially Supported Features (may need review):");
            foreach (var feature in PartialFeatures)
            {
                var workaround = FeatureSupport.GetWorkaround(feature);
                var hint = workaround != null ? $": {workaround}" : "";
                sb.AppendLine($"  - {feature}{hint}");
            }
            sb.AppendLine();
        }

        if (ManualRequiredFeatures.Count > 0)
        {
            sb.AppendLine("Features Requiring Manual Conversion:");
            foreach (var feature in ManualRequiredFeatures)
            {
                var workaround = FeatureSupport.GetWorkaround(feature);
                var hint = workaround != null ? $": {workaround}" : "";
                sb.AppendLine($"  - {feature}{hint}");
            }
            sb.AppendLine();
        }

        if (UnsupportedFeatures.Count == 0 && PartialFeatures.Count == 0 && ManualRequiredFeatures.Count == 0)
        {
            sb.AppendLine("All features fully supported. No manual conversion needed.");
        }

        return sb.ToString();
    }
}

/// <summary>
/// The kind of semantic loss recorded during a C# → Calor conversion (#770).
/// </summary>
public enum ConversionLossKind
{
    /// <summary>A member/type/statement was preserved verbatim as §CSHARP interop instead of native Calor.</summary>
    InteropPreserved,

    /// <summary>A construct was replaced by a TODO fallback comment (its behavior is lost).</summary>
    FallbackTodo,

    /// <summary>A construct was dropped entirely from the output.</summary>
    Dropped,

    /// <summary>A preprocessor directive/branch was stripped before conversion (branch content or condition lost).</summary>
    PreprocessorStripped,

    /// <summary>An inactive nonconditional compiler directive was removed by selected-branch mode.</summary>
    DirectiveRemoved,

    /// <summary>
    /// A raw C# fallback (§CS{…}/§RAW/§CSHARP) found in the emitted Calor with no
    /// matching ledger entry — produced by the Calor emitter's internal fallback
    /// paths, which do not (yet) thread through the loss ledger (#836 M2). Counted
    /// by post-emission reconciliation so raw C# in the output can never coexist
    /// with a zero-loss "fully native" claim.
    /// </summary>
    EmitterFallback
}

/// <summary>
/// One structured, located semantic loss recorded during conversion (#770 item 8):
/// every interop preservation, fallback, and dropped construct is counted with a
/// file:line location so callers can distinguish faithful conversion from loss.
/// </summary>
public sealed class ConversionLoss
{
    public required ConversionLossKind Kind { get; init; }
    public required string Feature { get; init; }
    public required string Description { get; init; }
    public int? Line { get; init; }
    public string? File { get; init; }

    /// <summary>
    /// #1144: the path that produced this loss — <c>interop</c>, <c>rescue</c>,
    /// <c>passthrough</c>, <c>lossy</c> or <c>dropped</c> (<see cref="ConversionPath"/>).
    /// </summary>
    public string Path
    {
        get => _path ?? ConversionPath.ForKind(Kind);
        init => _path = value;
    }
    private readonly string? _path;

    /// <summary>#1144: the failure that fired a rescue or passthrough (<see cref="ConversionTrigger"/>); null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Trigger { get; init; }

    /// <summary>#1144: the option or default that made the rescue or passthrough reachable (<see cref="ConversionEnabledBy"/>); null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EnabledBy { get; init; }

    public bool IsSemanticLoss => Kind is ConversionLossKind.FallbackTodo
        or ConversionLossKind.Dropped
        or ConversionLossKind.PreprocessorStripped
        or ConversionLossKind.DirectiveRemoved;

    public override string ToString()
    {
        var location = File != null
            ? $"{File}:{Line?.ToString() ?? "?"}"
            : Line.HasValue ? $"line {Line}" : "unknown location";
        var path = Trigger != null ? $" [{Path}: {Trigger}]" : "";
        return $"[{Kind}] {location} [{Feature}]{path} {Description}";
    }
}

/// <summary>
/// Represents an issue encountered during conversion.
/// </summary>
public sealed class ConversionIssue
{
    public required ConversionIssueSeverity Severity { get; init; }
    public required string Message { get; init; }
    public string? Feature { get; init; }
    public int? Line { get; init; }
    public int? Column { get; init; }
    public string? Suggestion { get; init; }

    public override string ToString()
    {
        var location = Line.HasValue ? $" (line {Line}" + (Column.HasValue ? $", col {Column})" : ")") : "";
        var feature = Feature != null ? $" [{Feature}]" : "";
        return $"{Severity}{feature}{location}: {Message}";
    }
}

/// <summary>
/// Statistics about the conversion process.
/// </summary>
public sealed class ConversionStats
{
    public int TotalNodes { get; set; }
    public int ConvertedNodes { get; set; }
    public int SkippedNodes { get; set; }
    public int ClassesConverted { get; set; }
    public int InterfacesConverted { get; set; }
    public int EnumsConverted { get; set; }
    public int MethodsConverted { get; set; }
    public int PropertiesConverted { get; set; }
    public int FieldsConverted { get; set; }
    public int StatementsConverted { get; set; }
    public int ExpressionsConverted { get; set; }
    public int InteropBlocksEmitted { get; set; }

    /// <summary>
    /// The subset of <see cref="InteropBlocksEmitted"/> produced by the #717
    /// post-validation fallback specifically — a member whose emitted Calor did not
    /// parse, re-preserved as §CSHARP (as opposed to the visitor wrapping a known-
    /// unsupported feature). Lets a caller attribute how many blocks a C#-preserving
    /// mode (e.g. <c>--passthrough</c>) actually rescued.
    /// </summary>
    public int FallbackInteropBlocksEmitted { get; set; }

    public int MembersDropped { get; set; }

    public double ConversionRate => TotalNodes > 0 ? (double)ConvertedNodes / TotalNodes * 100 : 0;
}

/// <summary>
/// Records the C# parse and conditional-compilation configuration used for a conversion.
/// </summary>
public sealed record ConversionMetadata
{
    public PreprocessorConversionMode PreprocessorMode { get; init; } =
        PreprocessorConversionMode.PreserveAllBranches;
    public string? Configuration { get; init; }
    public string? TargetFramework { get; init; }
    public string LanguageVersion { get; init; } = "";
    public string DocumentationMode { get; init; } = "";
    public string SourceCodeKind { get; init; } = "";
    public string OutputKind { get; init; } = "";
    public string NullableContextOptions { get; init; } = "";
    public bool IncludeImplicitSystemUsing { get; init; }
    public bool ReferencesAreComplete { get; init; }
    public IReadOnlyList<string> DefinedSymbols { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, string> Features { get; init; } =
        new Dictionary<string, string>();
    public IReadOnlyList<ConversionReference> References { get; init; } =
        Array.Empty<ConversionReference>();
}

public sealed record ConversionReference(
    string Path,
    IReadOnlyList<string> Aliases);

// Generation records are context associations and edit bases, not authenticated
// provenance or permission to compile raw C#.
internal sealed record ConversionReceipt(
    int Version,
    string ConverterIdentity,
    ConversionSourceSnapshot Original,
    string GeneratedCalor,
    ConversionMetadata Metadata,
    JsonElement Settings,
    IReadOnlyList<ConversionSourceSnapshot> Siblings,
    IReadOnlyList<ConversionInputSnapshot> Inputs,
    IReadOnlyList<ConversionFrameSnapshot> Frames,
    IReadOnlyList<string> ReplayLimitations)
{
    internal const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static ConversionReceipt Capture(
        ConversionResult result, ConversionOptions options, IReadOnlyList<ConversionInputSnapshot> inputs)
    {
        if (!result.Success || result.CalorSource == null || result.Context.OriginalSource == null
            || !result.Context.CapturePreservationContext)
            throw new InvalidOperationException("A successful conversion with original-context capture is required to establish a generation base.");
        var context = result.Context;
        var frames = ReadFrames(result.CalorSource);
        var emissions = context.EmittedPreservations;
        var ordered = frames.SequenceEqual(emissions.Select(emission => emission.Frame));
        var associations = frames.Select((frame, index) =>
        {
            var boundary = ordered ? emissions[index].Boundary : null;
            var path = boundary == null ? null : SyntaxPath(boundary, context.OriginalSyntaxTree);
            return new ConversionFrameSnapshot(frame.ReasonMarker, frame.Code, path,
                boundary?.RawKind ?? 0, boundary?.SpanStart ?? 0, boundary?.Span.Length ?? 0,
                path == null
                    ? "The producer did not supply an exact original boundary; retain original enclosing context and reconvert."
                    : null);
        }).ToArray();
        return new(CurrentVersion, typeof(CSharpToCalorConverter).Assembly.ManifestModule.ModuleVersionId.ToString(),
            ConversionSourceSnapshot.FromMetadata(context.SourceFile ?? "", context.OriginalSource, result.Metadata),
            result.CalorSource, result.Metadata, JsonSerializer.SerializeToElement(new
            {
                options.Fidelity, options.ModuleName, options.PreserveDocumentationComments,
                options.AutoGenerateIds, options.GracefulFallback, options.Mode,
                options.PassthroughOnError, options.RescueUnusableMembers,
                options.ValidateRoundTripCSharp,
                options.ProjectDirectory, options.SolutionDirectory,
                UserManifestRoot = context.UserManifestRoot
            }),
            options.AdditionalSemanticSyntaxTrees.Select(ConversionSourceSnapshot.FromTree).ToArray(),
            inputs, associations,
            [
                "Reference hashes observe files, not pinned in-memory metadata images.",
                "The complete evaluated project, generators and effect-manifest dependency closure is not established.",
                "Transformed, conditional and rescue producers without an original boundary remain unresolved.",
                "No native-only conversion query or semantic replay is established by this receipt."
            ]);
    }

    internal string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    internal static ConversionReceipt Deserialize(string json)
    {
        ConversionReceipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<ConversionReceipt>(json, JsonOptions)
                ?? throw new InvalidDataException("Empty conversion context. Reconvert the original C#.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "Malformed conversion context. Keep the existing output and reconvert the original C# to a new destination.", ex);
        }
        if (receipt.Version != CurrentVersion || receipt.Original?.Text == null
            || receipt.GeneratedCalor == null || receipt.Metadata == null
            || receipt.Frames == null || receipt.Inputs == null || receipt.Siblings == null
            || receipt.ReplayLimitations == null || receipt.ReplayLimitations.Count == 0
            || receipt.Settings.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unsupported or incomplete conversion context. Reconvert the original C#.");
        // Validate the stored frame inventory before it can become an edit base.
        var frames = ReadFrames(receipt.GeneratedCalor);
        if (frames.Count != receipt.Frames.Count || receipt.Frames.Where((entry, index) =>
                entry == null || entry.Marker != frames[index].ReasonMarker || entry.Payload != frames[index].Code).Any())
            throw new InvalidDataException("Conversion context does not match its generated frames. Reconvert the original C#.");
        return receipt;
    }

    internal SyntaxNode ResolveBoundary(int frameIndex, string currentCalor)
    {
        VerifyInputs(Inputs);
        if (!string.Equals(currentCalor, GeneratedCalor, StringComparison.Ordinal))
            throw new InvalidDataException("Generated Calor was edited. Keep those edits; do not refresh it automatically.");
        return ResolveBoundary(frameIndex, Original.Parse().GetRoot());
    }

    private SyntaxNode ResolveBoundary(int frameIndex, SyntaxNode node)
    {
        if ((uint)frameIndex >= (uint)Frames.Count)
            throw new InvalidDataException("Conversion frame index is outside the saved generation.");
        var frame = Frames[frameIndex];
        if (frame.BoundaryPath == null)
            throw new InvalidDataException(frame.Unresolved ?? "Original preservation boundary is unavailable. Reconvert the original C#.");
        foreach (var index in frame.BoundaryPath)
        {
            var children = node.ChildNodesAndTokens();
            if ((uint)index >= (uint)children.Count || children[index].AsNode() is not { } child)
                throw new InvalidDataException("Original preservation boundary path no longer resolves.");
            node = child;
        }
        if (node.RawKind != frame.RawKind || node.SpanStart != frame.Start || node.Span.Length != frame.Length)
            throw new InvalidDataException("Original preservation boundary kind or span does not match.");
        return node;
    }

    // Receipt and reference changes don't invalidate generated C#. Run this
    // advisory pass independently of output caches, including on cache hits.
    internal static IReadOnlyList<Diagnostics.Diagnostic> StaleWarnings(string path, string? snapshot = null)
        => StaleWarnings(path, out _, snapshot);

    internal static IReadOnlyList<Diagnostics.Diagnostic> StaleWarnings(
        string path, out string source, string? snapshot = null)
    {
        source = "";
        var receiptPath = path + ".conversion.json";
        if (!File.Exists(receiptPath)) return [];
        try
        {
            source = File.ReadAllText(snapshot ?? path);
            if (!source.Contains("using-declaration", StringComparison.Ordinal)) return [];
            var receipt = Deserialize(File.ReadAllText(receiptPath));
            if (source != receipt.GeneratedCalor) return [];
            return receipt.CheckUsings(snapshot ?? path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException
            or JsonException or BadImageFormatException or NotSupportedException)
        {
            // Missing, stale or malformed optional evidence cannot disprove a marker.
            return [];
        }
    }

    private IReadOnlyList<Diagnostics.Diagnostic> CheckUsings(string path)
    {
        var tokens = new Parsing.Lexer(GeneratedCalor, new Diagnostics.DiagnosticBag()).TokenizeAllForParser()
            .Where(token => token.Value is Parsing.RawCSharpFrame { IsCompilerDirective: false }).ToArray();
        if (!tokens.Any(token => token.Value is Parsing.RawCSharpFrame { FeatureName: "using-declaration" })
            || string.IsNullOrEmpty(ConverterIdentity)
            || string.IsNullOrEmpty(Original.Path) || !Path.IsPathFullyQualified(Original.Path)
            || !Inputs.Any(input => input?.Path == Original.Path)
            || Metadata.References == null || Metadata.References.Any(reference => reference?.Aliases == null
                || !Path.IsPathFullyQualified(reference.Path) || !Inputs.Any(input => input?.Path == reference.Path))
            || Siblings.Any(sibling => sibling?.Path == null || sibling.Text == null)
            || Settings.GetProperty("Fidelity").GetInt32() != (int)ConversionFidelity.Lossless)
            return [];

        if (!File.Exists(Original.Path) || File.ReadAllText(Original.Path) != Original.Text
            || Siblings.Any(sibling => Path.IsPathFullyQualified(sibling.Path)
                && (!Inputs.Any(input => input?.Path == sibling.Path) || File.ReadAllText(sibling.Path) != sibling.Text)))
            return [];
        var tree = Original.Parse();
        var root = tree.GetRoot();
        var options = new ConversionOptions
        {
            ParseOptions = (CSharpParseOptions)tree.Options,
            AdditionalSemanticSyntaxTrees = Siblings.Select(sibling => sibling.Parse()).ToArray(),
            References = Metadata.References, ReferencesAreComplete = Metadata.ReferencesAreComplete,
            IncludeImplicitSystemUsing = Metadata.IncludeImplicitSystemUsing,
            PreprocessorMode = Metadata.PreprocessorMode, Configuration = Metadata.Configuration,
            TargetFramework = Metadata.TargetFramework, OutputKind = Enum.Parse<OutputKind>(Metadata.OutputKind),
            NullableContextOptions = Metadata.NullableContextOptions == "Unspecified"
                ? null : Enum.Parse<NullableContextOptions>(Metadata.NullableContextOptions),
            ModuleName = Settings.GetProperty("ModuleName").GetString(),
            Mode = Settings.GetProperty("Mode").Deserialize<ConversionMode>(),
            ProjectDirectory = Settings.GetProperty("ProjectDirectory").GetString(),
            SolutionDirectory = Settings.GetProperty("SolutionDirectory").GetString(),
            PreserveDocumentationComments = Settings.GetProperty("PreserveDocumentationComments").GetBoolean(),
            AutoGenerateIds = Settings.GetProperty("AutoGenerateIds").GetBoolean(),
            GracefulFallback = Settings.GetProperty("GracefulFallback").GetBoolean(),
            PassthroughOnError = Settings.GetProperty("PassthroughOnError").GetBoolean(),
            RescueUnusableMembers = Settings.GetProperty("RescueUnusableMembers").GetBoolean(),
            ValidateRoundTripCSharp = Settings.GetProperty("ValidateRoundTripCSharp").GetBoolean()
        };
        var converter = new CSharpToCalorConverter(options);
        if (!Enum.IsDefined(options.Mode) || !Enum.IsDefined(options.OutputKind)
            || !Enum.IsDefined(options.PreprocessorMode)
            || converter.ResolveUserManifestRoot() != Settings.GetProperty("UserManifestRoot").GetString()
            || !CaptureInputs(Original.Path, converter.GetSemanticMetadataReferences(), options).SequenceEqual(Inputs))
            return [];
        var replay = converter.ConvertWithPreservationContext(Original.Text, Original.Path);
        if (JsonSerializer.Serialize(replay.Metadata) != JsonSerializer.Serialize(Metadata)) return [];
        var warnings = new List<Diagnostics.Diagnostic>();
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Value is not Parsing.RawCSharpFrame { FeatureName: "using-declaration" } frame
                || Frames[i].BoundaryPath == null) continue;
            var boundary = ResolveBoundary(i, root);
            if (frame.Code != boundary.ToFullString()
                || frame.Reason != RoslynSyntaxVisitor.MemberPreservationReason(boundary, frame.MemberKind)) continue;
            var decision = FeatureSupport.AssessUsingDeclaration(boundary, replay);
            if (decision.Kind == FeatureSupport.PreservationDecisionKind.NowNative)
                warnings.Add(new(Diagnostics.DiagnosticCode.StaleCSharpInteropReason, decision.Explanation,
                    tokens[i].Span, Diagnostics.DiagnosticSeverity.Warning, path));
        }
        return warnings;
    }

    internal static IReadOnlyList<ConversionInputSnapshot> CaptureInputs(
        string sourcePath, IEnumerable<MetadataReference> references, ConversionOptions options,
        CancellationToken cancellationToken = default)
    {
        var paths = new[] { sourcePath }
            .Concat(references.OfType<PortableExecutableReference>().Select(reference => reference.FilePath)
                .Where(path => path != null).Select(path => path!))
            .Concat(options.References.Select(reference => reference.Path))
            .Concat(options.AdditionalSemanticSyntaxTrees.Select(tree => tree.FilePath)
                .Where(path => !string.IsNullOrEmpty(path) && File.Exists(path)));
        return paths.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal)
            .Select(path => new ConversionInputSnapshot(path, FileHash(path, cancellationToken))).ToArray();
    }

    internal static void VerifyInputs(IReadOnlyList<ConversionInputSnapshot> inputs,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var input in inputs)
            if (input == null || !Path.IsPathFullyQualified(input.Path)
                || !File.Exists(input.Path) || FileHash(input.Path, cancellationToken) != input.Sha256)
                throw new IOException($"Original conversion input changed or is unavailable: {input?.Path}. Reconvert with its complete original project context.");
    }

    private static string FileHash(string path, CancellationToken cancellationToken)
    {
        using var stream = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer[..read]);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IReadOnlyList<Parsing.RawCSharpFrame> ReadFrames(string source)
    {
        var diagnostics = new Diagnostics.DiagnosticBag();
        var tokens = new Parsing.Lexer(source, diagnostics).TokenizeAllForParser();
        if (diagnostics.HasErrors)
            throw new InvalidDataException("Conversion generation contains malformed raw framing.");
        return tokens.Select(token => token.Value).OfType<Parsing.RawCSharpFrame>()
            .Where(frame => !frame.IsCompilerDirective).ToArray();
    }

    private static int[]? SyntaxPath(SyntaxNode boundary, SyntaxTree? original)
    {
        if (!ReferenceEquals(boundary.SyntaxTree, original)) return null;
        var path = new List<int>();
        for (var node = boundary; node.Parent is { } parent; node = parent)
        {
            var children = parent.ChildNodesAndTokens();
            var index = 0;
            while (index < children.Count && !ReferenceEquals(children[index].AsNode(), node))
                index++;
            if (index == children.Count) return null;
            path.Add(index);
        }
        path.Reverse();
        return path.ToArray();
    }
}

internal sealed record ConversionInputSnapshot(string Path, string Sha256);
internal sealed record ConversionFrameSnapshot(
    string Marker, string Payload, int[]? BoundaryPath, int RawKind, int Start, int Length, string? Unresolved);

internal sealed record ConversionSourceSnapshot(
    string Path, string Text, string LanguageVersion, string DocumentationMode, string SourceCodeKind,
    IReadOnlyList<string> Symbols, IReadOnlyDictionary<string, string> Features)
{
    internal static ConversionSourceSnapshot FromTree(SyntaxTree tree)
    {
        var options = (CSharpParseOptions)tree.Options;
        return new(tree.FilePath, tree.GetText().ToString(), options.LanguageVersion.ToString(),
            options.DocumentationMode.ToString(), options.Kind.ToString(),
            options.PreprocessorSymbolNames.ToArray(), options.Features.ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    internal static ConversionSourceSnapshot FromMetadata(string path, string text, ConversionMetadata metadata)
        => new(path, text, metadata.LanguageVersion, metadata.DocumentationMode, metadata.SourceCodeKind,
            metadata.DefinedSymbols, metadata.Features);

    internal SyntaxTree Parse()
    {
        if (!Enum.TryParse<Microsoft.CodeAnalysis.CSharp.LanguageVersion>(LanguageVersion, out var language)
            || !Enum.TryParse<Microsoft.CodeAnalysis.DocumentationMode>(DocumentationMode, out var documentation)
            || !Enum.TryParse<Microsoft.CodeAnalysis.SourceCodeKind>(SourceCodeKind, out var kind)
            || !Enum.IsDefined(language) || !Enum.IsDefined(documentation) || !Enum.IsDefined(kind)
            || Text == null || Symbols == null || Features == null)
            throw new InvalidDataException("Original parse context is incomplete. Reconvert the original C#.");
        return CSharpSyntaxTree.ParseText(Text,
            new CSharpParseOptions(language, documentation, kind, Symbols).WithFeatures(Features), Path);
    }
}

/// <summary>
/// Shared context for tracking state during C# to Calor conversion.
/// </summary>
public sealed class ConversionContext
{
    internal bool CapturePreservationContext { get; set; }
    internal Microsoft.CodeAnalysis.SyntaxTree? OriginalSyntaxTree { get; set; }
    private readonly Dictionary<Ast.AstNode, Microsoft.CodeAnalysis.SyntaxNode> _preservationOrigins = new();
    internal List<(Parsing.RawCSharpFrame Frame, Microsoft.CodeAnalysis.SyntaxNode? Boundary)> EmittedPreservations { get; } = [];
    internal HashSet<(int Start, int Length)> EmittedUsings { get; } = [];

    internal T AssociatePreservation<T>(T emitted, Microsoft.CodeAnalysis.SyntaxNode? boundary)
        where T : Ast.AstNode
    {
        if (CapturePreservationContext && boundary != null && ReferenceEquals(boundary.SyntaxTree, OriginalSyntaxTree))
            _preservationOrigins[emitted] = boundary;
        return emitted;
    }

    internal void RecordPreservationEmission(Ast.AstNode node, Parsing.RawCSharpFrame frame)
    {
        if (!CapturePreservationContext) return;
        _preservationOrigins.TryGetValue(node, out var boundary);
        EmittedPreservations.Add((frame, boundary));
    }

    private readonly List<ConversionIssue> _issues = new();
    private readonly List<ConversionLoss> _losses = new();
    private readonly HashSet<string> _usedFeatures = new();
    private readonly Stack<string> _scopeStack = new();
    private readonly Stack<(string FullName, string ScopeId)> _namespaceStack = new();
    private readonly Dictionary<string, List<UnsupportedFeatureInstance>> _unsupportedFeatures = new();
    private int _idCounter = 0;

    /// <summary>
    /// #1564: the user-level effect manifest directory this conversion resolves with,
    /// fixed when the conversion starts (<see cref="ConversionOptions.UserManifestRoot"/>,
    /// else <c>CALOR_HOME</c> or <c>HOME</c>). Empty means no user-level manifests.
    /// </summary>
    internal string UserManifestRoot { get; set; } = "";

    /// <summary>
    /// The source file being converted.
    /// </summary>
    public string? SourceFile { get; set; }

    /// <summary>
    /// Whether to use verbose output.
    /// </summary>
    public bool Verbose { get; set; }

    /// <summary>
    /// Whether to include benchmark metrics.
    /// </summary>
    public bool IncludeBenchmark { get; set; }

    /// <summary>
    /// Whether to preserve XML documentation comments.
    /// </summary>
    public bool PreserveDocumentationComments { get; set; } = true;

    /// <summary>
    /// Compatibility alias for <see cref="PreserveDocumentationComments"/>.
    /// It does not preserve ordinary source comments.
    /// </summary>
    public bool PreserveComments
    {
        get => PreserveDocumentationComments;
        set => PreserveDocumentationComments = value;
    }

    /// <summary>
    /// Whether to generate module IDs automatically.
    /// </summary>
    public bool AutoGenerateIds { get; set; } = true;

    /// <summary>
    /// Whether to emit graceful fallback for unsupported constructs.
    /// When true (default), unsupported code emits TODO comments and conversion succeeds.
    /// When false, unsupported code causes conversion to fail with errors.
    /// </summary>
    public bool GracefulFallback { get; set; } = true;

    /// <summary>The fidelity contract applied to this conversion.</summary>
    public ConversionFidelity Fidelity { get; set; } = ConversionFidelity.Lossless;

    /// <summary>The parse and conditional-compilation configuration used for this conversion.</summary>
    public ConversionMetadata Metadata { get; set; } = new();

    /// <summary>
    /// The module name to use (derived from file name if not set).
    /// </summary>
    public string? ModuleName { get; set; }

    /// <summary>
    /// Conversion mode controlling how unsupported constructs are handled.
    /// </summary>
    public ConversionMode Mode { get; set; } = ConversionMode.Standard;

    /// <summary>When true, wraps unsupported constructs in §CSHARP blocks instead of emitting broken Calor.</summary>
    public bool PassthroughOnError { get; set; }

    /// <summary>Mirrors <see cref="ConversionOptions.RescueUnusableMembers"/> so reports can name the default that applied (#1144).</summary>
    public bool RescueUnusableMembers { get; set; }

    /// <summary>
    /// #1514: what the converter's own round-trip compile check found for the
    /// emitted output (<see cref="ConversionRoundTrip"/>). Stays
    /// <see cref="ConversionRoundTrip.NotRun"/> when conversion stopped earlier.
    /// </summary>
    public string RoundTrip { get; set; } = ConversionRoundTrip.NotRun;

    /// <summary>
    /// The most recent round-trip compile of this conversion's Calor. The #717 rewrap gate and
    /// the lossless round-trip check compile the same source under the same options; the second
    /// reuses this result when every input in its key is equal. Converter-internal.
    /// </summary>
    internal CSharpToCalorConverter.RoundTripCompile? LastRoundTripCompile { get; set; }

    /// <summary>
    /// Whether unsupported constructs should be preserved as C# passthrough blocks.
    /// True when Mode is Interop or PassthroughOnError is enabled.
    /// </summary>
    /// <remarks>
    /// #1144: read this only where a true result leads to a preservation. When only
    /// PassthroughOnError opens the gate, the next interop loss is attributed to
    /// passthrough. Use <see cref="PreservesCSharp"/> for a read with no attribution.
    /// </remarks>
    public bool ShouldPreserveCSharp
    {
        get
        {
            var preserves = PreservesCSharp;
            _passthroughGateOpened = preserves
                && Fidelity != ConversionFidelity.Lossless && Mode != ConversionMode.Interop;
            return preserves;
        }
    }

    /// <summary>The <see cref="ShouldPreserveCSharp"/> value without passthrough attribution.</summary>
    public bool PreservesCSharp =>
        Fidelity == ConversionFidelity.Lossless ||
        Mode == ConversionMode.Interop ||
        PassthroughOnError;

    private bool _passthroughGateOpened;

    /// <summary>
    /// Current namespace being processed.
    /// </summary>
    public string? CurrentNamespace { get; private set; }

    /// <summary>
    /// Current lexical namespace declaration identity.
    /// </summary>
    public string? CurrentNamespaceScopeId { get; private set; }

    /// <summary>
    /// Current type being processed.
    /// </summary>
    public string? CurrentTypeName { get; private set; }

    /// <summary>
    /// Current method being processed.
    /// </summary>
    public string? CurrentMethodName { get; private set; }

    /// <summary>
    /// All issues encountered during conversion.
    /// </summary>
    public IReadOnlyList<ConversionIssue> Issues => _issues;

    /// <summary>
    /// All features used in the source code.
    /// </summary>
    public IReadOnlySet<string> UsedFeatures => _usedFeatures;

    /// <summary>
    /// Conversion statistics.
    /// </summary>
    public ConversionStats Stats { get; } = new();

    /// <summary>
    /// #1647: parameters and outputs whose original type is a delegate per the semantic model.
    /// Effect-row synthesis gives any of them it left unrowed an explicit <c>! unknown</c>.
    /// </summary>
    internal HashSet<Ast.AstNode> SemanticCallbackPositions { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// #1647: native parts of a partial class that has parts in other files of the semantic
    /// context and a static constructor. A multi-file build keeps such a type open, so its
    /// static initialization is unknown there; effect-row synthesis declares the type's
    /// static-initialization row <c>! unknown</c>.
    /// </summary>
    internal HashSet<Ast.ClassDefinitionNode> PartialsInitializedElsewhere { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Structured semantic-loss accounting (#770): every interop preservation,
    /// fallback, dropped construct, and stripped preprocessor branch, each with a
    /// file:line location. Empty means the output is fully native with no known loss.
    /// </summary>
    public IReadOnlyList<ConversionLoss> Losses => _losses;

    /// <summary>
    /// Records a structured semantic loss with its location.
    /// </summary>
    public void RecordLoss(ConversionLossKind kind, string feature, string description, int? line = null)
    {
        RecordLoss(kind, feature, description, line, path: null, trigger: null, enabledBy: null);
    }

    /// <summary>Records a loss with explicit #1144 path provenance.</summary>
    public void RecordLoss(
        ConversionLossKind kind, string feature, string description, int? line,
        string? path, string? trigger, string? enabledBy)
    {
        // #1144: the gate read is consumed by the next loss of any kind, and re-checked
        // against the current options, so a stale read cannot label an unrelated loss.
        if (kind == ConversionLossKind.InteropPreserved && path == null && _passthroughGateOpened
            && PassthroughOnError && Fidelity != ConversionFidelity.Lossless && Mode != ConversionMode.Interop)
        {
            path = ConversionPath.Passthrough;
            trigger = ConversionTrigger.UnsupportedConstruct;
            enabledBy = ConversionEnabledBy.PassthroughOnError;
        }
        _passthroughGateOpened = false;

        _losses.Add(new ConversionLoss
        {
            Kind = kind,
            Feature = feature,
            Description = description.Length > 120 ? description[..117] + "..." : description,
            Line = line,
            File = SourceFile,
            Path = path!,
            Trigger = trigger,
            EnabledBy = enabledBy
        });
    }

    /// <summary>
    /// The file exactly as written, before lossy active-branch selection removed inactive
    /// <c>#if</c> branches, or null when nothing was selected. Whole compilation-unit
    /// preservation writes this text, never the selected one: preserved C# must keep every
    /// preprocessor branch, because a source generator or another build context can still
    /// read a branch the current context leaves inactive (FluentValidation's
    /// <c>#if SYNC_ONLY</c> throw, read by Zomp.SyncMethodGenerator).
    /// </summary>
    internal string? UnselectedSource { get; private set; }
    private readonly List<ConversionLoss> _branchSelectionLosses = [];

    /// <summary>Records the losses that lossy active-branch selection made to <paramref name="unselected"/>.</summary>
    internal void RecordBranchSelection(string unselected, string selected, Action recordLosses)
    {
        if (string.Equals(unselected, selected, StringComparison.Ordinal))
        {
            recordLosses();
            return;
        }
        UnselectedSource = unselected;
        var mark = _losses.Count;
        recordLosses();
        _branchSelectionLosses.AddRange(_losses.Skip(mark));
    }

    /// <summary>
    /// The text a whole compilation-unit preservation must write in place of
    /// <paramref name="selected"/>. When branch selection changed the file, that is the
    /// unselected original, and the selection losses are withdrawn because no branch is lost.
    /// </summary>
    internal string TakeWholeUnitPreservationSource(string selected)
    {
        if (UnselectedSource is not { } unselected)
            return selected;
        _losses.RemoveAll(loss => _branchSelectionLosses.Contains(loss));
        _branchSelectionLosses.Clear();
        return unselected;
    }

    /// <summary>
    /// Original C# source code.
    /// </summary>
    public string? OriginalSource
    {
        get => _originalSource;
        set
        {
            _originalSource = value;
            _reservedNames = null;
        }
    }

    private string? _originalSource;
    private HashSet<string>? _reservedNames;
    private readonly List<Microsoft.CodeAnalysis.SyntaxTree> _reservedSources = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        Microsoft.CodeAnalysis.SyntaxTree, HashSet<string>> TreeNames = new();

    /// <summary>#1132: other trees whose names generated names avoid (project files, the converted tree).</summary>
    public void ReserveNamesFrom(IEnumerable<Microsoft.CodeAnalysis.SyntaxTree> trees)
    {
        _reservedSources.AddRange(trees);
        _reservedNames = null;
    }

    // Generated names end in a counter, so only digit-final names can collide.
    private static HashSet<string> NamesIn(Microsoft.CodeAnalysis.SyntaxTree tree, string text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in tree.GetRoot().DescendantTokens())
        {
            if (token.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.IdentifierToken
                && token.ValueText.Length > 0 && char.IsDigit(token.ValueText[^1]))
                names.Add(token.ValueText);
        }
        foreach (System.Text.RegularExpressions.Match match in
            System.Text.RegularExpressions.Regex.Matches(text, @"[\p{L}_][\p{L}\p{Nd}_]*\p{Nd}\b"))
        {
            names.Add(match.Value);
        }
        return names;
    }

    /// <summary>
    /// #1132: true when <paramref name="name"/> is an identifier (escapes decoded) or identifier-shaped
    /// text in the source or a reserved tree; generated names skip these.
    /// </summary>
    public bool IsReservedName(string name)
    {
        if (_originalSource == null && _reservedSources.Count == 0)
            return false;
        if (_reservedNames == null)
        {
            var source = _originalSource ?? "";
            var names = NamesIn(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source), source);
            foreach (var tree in _reservedSources)
                names.UnionWith(TreeNames.GetValue(tree, t => NamesIn(t, t.ToString())));
            _reservedNames = names;
        }
        return _reservedNames.Contains(name);
    }

    /// <summary>
    /// Checks if any errors were encountered.
    /// </summary>
    public bool HasErrors => _issues.Any(i => i.Severity == ConversionIssueSeverity.Error);

    /// <summary>
    /// Checks if any warnings were encountered.
    /// </summary>
    public bool HasWarnings => _issues.Any(i => i.Severity == ConversionIssueSeverity.Warning);

    /// <summary>
    /// Generates a unique ID for Calor elements.
    /// When a hint is provided and valid, it is appended to the prefix for readability
    /// (e.g., prefix="_chain", hint="Where" → "_chainWhere001").
    /// </summary>
    public string GenerateId(string prefix = "", string hint = "")
    {
        var sanitized = SanitizeHint(hint);
        var effectivePrefix = string.IsNullOrEmpty(sanitized) ? prefix : $"{prefix}{sanitized}";
        if (string.IsNullOrEmpty(effectivePrefix))
            effectivePrefix = "id";
        string id;
        do
        {
            _idCounter++;
            id = $"{effectivePrefix}{_idCounter:D3}";
        }
        while (IsReservedName(id));
        return id;
    }

    /// <summary>
    /// Sanitizes a hint string to be a valid C# identifier fragment.
    /// Strips invalid characters, capitalizes the first letter, and truncates to 20 chars.
    /// </summary>
    internal static string SanitizeHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
            return "";

        // Keep only letters and digits
        var chars = hint.Where(c => char.IsLetterOrDigit(c)).ToArray();
        if (chars.Length == 0)
            return "";

        // Capitalize first letter for camelCase readability
        chars[0] = char.ToUpperInvariant(chars[0]);

        // Truncate to 20 characters
        var length = Math.Min(chars.Length, 20);
        return new string(chars, 0, length);
    }

    // For conversions that already report their outcome through RecordLoss.
    internal void TrackFeatureUsage(string feature) => _usedFeatures.Add(feature);

    /// <summary>
    /// Records usage of a feature and reports registry diagnostics.
    /// </summary>
    public void RecordFeatureUsage(string feature)
    {
        TrackFeatureUsage(feature);

        var info = FeatureSupport.GetFeatureInfo(feature);
        if (info == null)
            return;

        switch (info.Support)
        {
            case SupportLevel.Partial:
                AddWarning($"Feature '{feature}' is partially supported. {info.Workaround ?? ""}", feature);
                break;
            case SupportLevel.NotSupported:
                AddError($"Feature '{feature}' is not supported. {info.Workaround ?? ""}", feature);
                break;
            case SupportLevel.ManualRequired:
                AddWarning($"Feature '{feature}' requires manual intervention. {info.Workaround ?? ""}", feature);
                break;
        }
    }

    /// <summary>
    /// Enters a new namespace scope.
    /// </summary>
    public void EnterNamespace(string namespaceName, string scopeId)
    {
        var fullName = string.IsNullOrEmpty(CurrentNamespace)
            ? namespaceName
            : $"{CurrentNamespace}.{namespaceName}";
        _namespaceStack.Push((fullName, scopeId));
        CurrentNamespace = fullName;
        CurrentNamespaceScopeId = scopeId;
        _scopeStack.Push($"namespace:{fullName}");
    }

    /// <summary>
    /// Exits the current namespace scope.
    /// </summary>
    public void ExitNamespace()
    {
        if (_scopeStack.Count > 0 && _scopeStack.Peek().StartsWith("namespace:"))
        {
            _scopeStack.Pop();
            if (_namespaceStack.Count > 0)
                _namespaceStack.Pop();
            CurrentNamespace = _namespaceStack.Count > 0
                ? _namespaceStack.Peek().FullName
                : null;
            CurrentNamespaceScopeId = _namespaceStack.Count > 0
                ? _namespaceStack.Peek().ScopeId
                : null;
        }
    }

    /// <summary>
    /// Enters a type scope.
    /// </summary>
    public void EnterType(string typeName)
    {
        CurrentTypeName = typeName;
        _scopeStack.Push($"type:{typeName}");
    }

    /// <summary>
    /// Exits the current type scope.
    /// </summary>
    public void ExitType()
    {
        if (_scopeStack.Count > 0 && _scopeStack.Peek().StartsWith("type:"))
        {
            _scopeStack.Pop();
            CurrentTypeName = _scopeStack
                .Where(s => s.StartsWith("type:"))
                .Select(s => s["type:".Length..])
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// Enters a method scope.
    /// </summary>
    public void EnterMethod(string methodName)
    {
        CurrentMethodName = methodName;
        _scopeStack.Push($"method:{methodName}");
    }

    /// <summary>
    /// Exits the current method scope.
    /// </summary>
    public void ExitMethod()
    {
        if (_scopeStack.Count > 0 && _scopeStack.Peek().StartsWith("method:"))
        {
            _scopeStack.Pop();
            CurrentMethodName = _scopeStack
                .Where(s => s.StartsWith("method:"))
                .Select(s => s["method:".Length..])
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// Gets the current scope path.
    /// </summary>
    public string GetCurrentScopePath()
    {
        var parts = new List<string>();
        if (CurrentNamespace != null) parts.Add(CurrentNamespace);
        if (CurrentTypeName != null) parts.Add(CurrentTypeName);
        if (CurrentMethodName != null) parts.Add(CurrentMethodName);
        return string.Join(".", parts);
    }

    /// <summary>
    /// Adds an informational message.
    /// </summary>
    public void AddInfo(string message, string? feature = null, int? line = null, int? column = null)
    {
        _issues.Add(new ConversionIssue
        {
            Severity = ConversionIssueSeverity.Info,
            Message = message,
            Feature = feature,
            Line = line,
            Column = column
        });
    }

    /// <summary>
    /// Adds a warning.
    /// </summary>
    public void AddWarning(string message, string? feature = null, int? line = null, int? column = null, string? suggestion = null)
    {
        _issues.Add(new ConversionIssue
        {
            Severity = ConversionIssueSeverity.Warning,
            Message = message,
            Feature = feature,
            Line = line,
            Column = column,
            Suggestion = suggestion
        });
    }

    /// <summary>
    /// Adds an error.
    /// </summary>
    public void AddError(string message, string? feature = null, int? line = null, int? column = null, string? suggestion = null)
    {
        _issues.Add(new ConversionIssue
        {
            Severity = ConversionIssueSeverity.Error,
            Message = message,
            Feature = feature,
            Line = line,
            Column = column,
            Suggestion = suggestion
        });
    }

    /// <summary>
    /// Increments the converted nodes count.
    /// </summary>
    public void IncrementConverted()
    {
        Stats.TotalNodes++;
        Stats.ConvertedNodes++;
    }

    /// <summary>
    /// Increments the skipped nodes count.
    /// </summary>
    public void IncrementSkipped()
    {
        Stats.TotalNodes++;
        Stats.SkippedNodes++;
    }

    /// <summary>
    /// Gets a summary of all issues.
    /// </summary>
    public string GetIssuesSummary()
    {
        var errors = _issues.Count(i => i.Severity == ConversionIssueSeverity.Error);
        var warnings = _issues.Count(i => i.Severity == ConversionIssueSeverity.Warning);
        var infos = _issues.Count(i => i.Severity == ConversionIssueSeverity.Info);

        return $"{errors} error(s), {warnings} warning(s), {infos} info(s)";
    }

    /// <summary>
    /// Gets issues filtered by severity.
    /// </summary>
    public IEnumerable<ConversionIssue> GetIssuesBySeverity(ConversionIssueSeverity severity)
    {
        return _issues.Where(i => i.Severity == severity);
    }

    /// <summary>
    /// Gets features that were used but are not fully supported.
    /// </summary>
    public IEnumerable<string> GetProblematicFeatures()
    {
        return _usedFeatures.Where(f => !FeatureSupport.IsFullySupported(f));
    }

    /// <summary>
    /// Records an instance of an unsupported feature for explanation output.
    /// </summary>
    public void RecordUnsupportedFeature(string featureName, string originalCode, int line, string? suggestion = null)
    {
        if (!_unsupportedFeatures.TryGetValue(featureName, out var instances))
        {
            instances = new List<UnsupportedFeatureInstance>();
            _unsupportedFeatures[featureName] = instances;
        }

        var truncatedCode = originalCode.Length > 100 ? originalCode.Substring(0, 97) + "..." : originalCode;

        instances.Add(new UnsupportedFeatureInstance
        {
            Code = truncatedCode,
            Line = line,
            Suggestion = suggestion
        });

        // When GracefulFallback is disabled, unsupported features cause errors
        if (!GracefulFallback)
        {
            AddError($"Unsupported feature [{featureName}]: {truncatedCode}", feature: featureName, line: line);
        }
    }

    /// <summary>
    /// Gets a detailed explanation of the conversion, including unsupported features.
    /// </summary>
    public ConversionExplanation GetExplanation()
    {
        var partialFeatures = _usedFeatures
            .Where(f => FeatureSupport.GetSupportLevel(f) == SupportLevel.Partial)
            .ToList();

        var manualRequired = _usedFeatures
            .Where(f => FeatureSupport.GetSupportLevel(f) == SupportLevel.ManualRequired)
            .ToList();

        var totalUnsupported = _unsupportedFeatures.Values.Sum(list => list.Count);

        return new ConversionExplanation
        {
            UnsupportedFeatures = new Dictionary<string, List<UnsupportedFeatureInstance>>(_unsupportedFeatures),
            TotalUnsupportedCount = totalUnsupported,
            PartialFeatures = partialFeatures,
            ManualRequiredFeatures = manualRequired
        };
    }

    /// <summary>
    /// Resets the context for a new conversion.
    /// </summary>
    public void Reset()
    {
        OriginalSyntaxTree = null;
        _preservationOrigins.Clear();
        EmittedPreservations.Clear();
        EmittedUsings.Clear();
        _issues.Clear();
        _losses.Clear();
        _branchSelectionLosses.Clear();
        UnselectedSource = null;
        _usedFeatures.Clear();
        _scopeStack.Clear();
        _unsupportedFeatures.Clear();
        _idCounter = 0;
        CurrentNamespace = null;
        CurrentNamespaceScopeId = null;
        _namespaceStack.Clear();
        CurrentTypeName = null;
        CurrentMethodName = null;
        Stats.TotalNodes = 0;
        Stats.ConvertedNodes = 0;
        Stats.SkippedNodes = 0;
        Stats.ClassesConverted = 0;
        Stats.InterfacesConverted = 0;
        Stats.EnumsConverted = 0;
        Stats.MethodsConverted = 0;
        Stats.PropertiesConverted = 0;
        Stats.FieldsConverted = 0;
        Stats.StatementsConverted = 0;
        Stats.ExpressionsConverted = 0;
        Stats.InteropBlocksEmitted = 0;
        Stats.FallbackInteropBlocksEmitted = 0;
        Stats.MembersDropped = 0;
        RoundTrip = ConversionRoundTrip.NotRun;
    }
}

/// <summary>
/// #1144: the path that actually produced each recorded loss. Every conversion
/// surface (CLI convert, project migration, MCP convert/migrate/batch, the library)
/// reports these values, so a reader can tell which mechanism preserved a member
/// without inferring it from the flags that were passed.
/// </summary>
public static class ConversionPath
{
    /// <summary>The converter preserved a construct it does not support natively, whatever the rescue/passthrough options.</summary>
    public const string Interop = "interop";

    /// <summary>Automatic rescue: the #717 post-validation fallback, enabled by a default rather than by a passthrough request.</summary>
    public const string Rescue = "rescue";

    /// <summary>Preservation that happened only because the caller asked for passthrough (<c>PassthroughOnError</c>).</summary>
    public const string Passthrough = "passthrough";

    /// <summary>A lossy substitution (TODO fallback, stripped preprocessor branch, removed directive).</summary>
    public const string Lossy = "lossy";

    /// <summary>A construct dropped from the output.</summary>
    public const string Dropped = "dropped";

    internal static string ForKind(ConversionLossKind kind) => kind switch
    {
        ConversionLossKind.InteropPreserved or ConversionLossKind.EmitterFallback => Interop,
        ConversionLossKind.Dropped => Dropped,
        _ => Lossy
    };
}

/// <summary>#1144: the failure that fired a rescue or passthrough preservation.</summary>
public static class ConversionTrigger
{
    /// <summary>The member's emitted Calor did not parse.</summary>
    public const string ParseFailure = "parse-failure";

    /// <summary>The member's emitted Calor parsed but did not survive the Calor → C# round trip.</summary>
    public const string RoundTripFailure = "round-trip-failure";

    /// <summary>The visitor met a construct it cannot convert.</summary>
    public const string UnsupportedConstruct = "unsupported-construct";

    /// <summary>#1609: native conversion ran past its time limit, so the original was preserved whole.</summary>
    public const string Timeout = "timeout";
}

/// <summary>#1144: the option or default that made a rescue or passthrough reachable.</summary>
public static class ConversionEnabledBy
{
    /// <summary>The lossless fidelity contract (the default on every surface) preserves C#.</summary>
    public const string LosslessFidelity = "lossless-fidelity";

    /// <summary><see cref="ConversionMode.Interop"/> preserves C#.</summary>
    public const string InteropMode = "interop-mode";

    /// <summary><see cref="ConversionOptions.RescueUnusableMembers"/> (the CLI sets it by default).</summary>
    public const string RescueUnusableMembers = "rescueUnusableMembers";

    /// <summary><see cref="ConversionOptions.PassthroughOnError"/> (<c>--passthrough</c>, MCP <c>passthroughOnError</c>).</summary>
    public const string PassthroughOnError = "passthroughOnError";
}

/// <summary>
/// #1514: the result of the converter's own round-trip compile check (emitted Calor
/// → C# → Roslyn compile). Reported per file as <c>conversionPaths.roundTrip</c>.
/// </summary>
public static class ConversionRoundTrip
{
    /// <summary>The emitted Calor compiled, and the C# it generates compiled.</summary>
    public const string Verified = "verified";

    /// <summary>
    /// The check ran and failed (or crashed). Lossless and selected-branch-lossy
    /// conversions are then refused; a plain lossy conversion keeps its output but
    /// reports the outcome <c>unverified</c>.
    /// </summary>
    public const string Failed = "failed";

    /// <summary>
    /// The caller turned the check off (<see cref="ConversionOptions.ValidateRoundTripCSharp"/>
    /// = false) because it compiles the generated C# itself: project migration
    /// validates all files together, and the round-trip harness compiles the bytes.
    /// </summary>
    public const string Deferred = "deferred";

    /// <summary>Conversion stopped before the check (the file is refused).</summary>
    public const string NotRun = "not-run";
}

/// <summary>
/// #1144: per-file summary of the paths a conversion took, with the options that
/// applied. Additive to the existing loss counters; <see cref="SchemaVersion"/>
/// versions this object only. Version 2 (#1514) added <see cref="RoundTrip"/> and
/// the <c>unverified</c> outcome.
/// </summary>
public sealed record ConversionPathSummary
{
    public const int CurrentSchemaVersion = 2;

    /// <summary>Outcome of a written file whose generated C# failed the round-trip compile check (plain lossy mode only).</summary>
    public const string UnverifiedOutcome = "unverified";

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>
    /// <c>native</c>, <c>preserved</c> (interop/rescue/passthrough, no loss), <c>lossy</c>,
    /// <c>unverified</c> (written, but the generated C# failed the round-trip compile
    /// check; plain lossy mode only), or <c>refused</c> (conversion failed).
    /// </summary>
    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("interop")]
    public int Interop { get; init; }

    [JsonPropertyName("rescue")]
    public int Rescue { get; init; }

    [JsonPropertyName("passthrough")]
    public int Passthrough { get; init; }

    [JsonPropertyName("lossy")]
    public int Lossy { get; init; }

    [JsonPropertyName("dropped")]
    public int Dropped { get; init; }

    /// <summary>Trigger → count over the rescue and passthrough entries.</summary>
    [JsonPropertyName("triggers")]
    public required IReadOnlyDictionary<string, int> Triggers { get; init; }

    /// <summary>Whether <see cref="ConversionOptions.RescueUnusableMembers"/> was on for this conversion.</summary>
    [JsonPropertyName("rescueUnusableMembers")]
    public bool RescueUnusableMembers { get; init; }

    /// <summary>Whether <see cref="ConversionOptions.PassthroughOnError"/> was on for this conversion.</summary>
    [JsonPropertyName("passthroughOnError")]
    public bool PassthroughOnError { get; init; }

    /// <summary>#1514: the converter's round-trip compile check (<see cref="ConversionRoundTrip"/>).</summary>
    [JsonPropertyName("roundTrip")]
    public string RoundTrip { get; init; } = ConversionRoundTrip.NotRun;

    public static ConversionPathSummary From(
        IEnumerable<ConversionLoss> losses,
        bool success,
        bool rescueUnusableMembers,
        bool passthroughOnError,
        string roundTrip = ConversionRoundTrip.NotRun)
    {
        var list = losses.ToList();
        int Count(string path) => list.Count(l => l.Path == path);
        var lossy = Count(ConversionPath.Lossy);
        var dropped = Count(ConversionPath.Dropped);
        return new ConversionPathSummary
        {
            Outcome = "native",
            Interop = Count(ConversionPath.Interop),
            Rescue = Count(ConversionPath.Rescue),
            Passthrough = Count(ConversionPath.Passthrough),
            Lossy = lossy,
            Dropped = dropped,
            Triggers = list.Where(l => l.Trigger != null)
                .GroupBy(l => l.Trigger!)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count()),
            RescueUnusableMembers = rescueUnusableMembers,
            PassthroughOnError = passthroughOnError,
            RoundTrip = roundTrip
        }.WithSuccess(success);
    }

    /// <summary>
    /// The same counts with the outcome recomputed for whether the file was written.
    /// A written file whose round-trip check failed is <c>unverified</c> whatever its
    /// counts (#1514): it must never read as a clean result.
    /// </summary>
    public ConversionPathSummary WithSuccess(bool success) => this with
    {
        Outcome = !success ? "refused"
            : RoundTrip == ConversionRoundTrip.Failed ? UnverifiedOutcome
            : Lossy + Dropped > 0 ? "lossy"
            : Interop + Rescue + Passthrough > 0 ? "preserved"
            : "native"
    };

    /// <summary>Summary of <paramref name="result"/>; <paramref name="success"/> overrides when a surface refuses after conversion.</summary>
    public static ConversionPathSummary From(ConversionResult result, bool? success = null)
        => From(result.Losses, success ?? result.Success,
            result.Context.RescueUnusableMembers, result.Context.PassthroughOnError,
            result.Context.RoundTrip);

    /// <summary>
    /// One human-readable line naming the preservation paths, or null when no member
    /// was preserved. <paramref name="passthroughName"/> is the surface's spelling of
    /// the passthrough request (<c>--passthrough</c>, <c>passthroughOnError</c>).
    /// </summary>
    public static string? Describe(IEnumerable<ConversionLoss> losses, string passthroughName)
    {
        var list = losses.ToList();
        string Triggers(string path) => string.Join(", ", list
            .Where(l => l.Path == path && l.Trigger != null)
            .GroupBy(l => l.Trigger!)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}: {g.Count()}"));
        var parts = new List<string>();
        var rescue = list.Count(l => l.Path == ConversionPath.Rescue);
        if (rescue > 0)
            parts.Add($"{rescue} by automatic rescue ({Triggers(ConversionPath.Rescue)}; no passthrough request needed)");
        var passthrough = list.Count(l => l.Path == ConversionPath.Passthrough);
        if (passthrough > 0)
            parts.Add($"{passthrough} by requested passthrough ({passthroughName}; {Triggers(ConversionPath.Passthrough)})");
        var interop = list.Count(l => l.Path == ConversionPath.Interop);
        if (interop > 0)
            parts.Add($"{interop} by converter interop (unsupported construct)");
        return parts.Count == 0 ? null : "Preservation paths: " + string.Join("; ", parts);
    }
}
