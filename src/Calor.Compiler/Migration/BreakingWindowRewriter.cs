using System.Text.RegularExpressions;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Migration;

// The 0.32 breaking-window rewriter (#1806) behind `calor fix --migrate 0.32`.
// Each rule implements one row of docs/design/0.32-breaking-window.md that changes
// .calr source. Rules work on the compiler's own token spans, never on regular
// expressions over identifiers, and edit nothing outside their tokens, so comments,
// blank lines and line endings stay as written. No rule edit is a diagnostic fix:
// plain `calor fix --apply`, `calor lint --fix` and the MCP tools never apply one.

internal enum BatchRuleKind
{
    Rewrite,
    ReportOnly,
}

/// <summary>A replacement of <see cref="Length"/> UTF-16 units at <see cref="Start"/>.</summary>
internal readonly record struct BatchEdit(int Start, int Length, string Text);

/// <summary>A site that a report-only rule lists for hand migration.</summary>
internal readonly record struct BatchSite(string RuleId, int Line, int Column, string Message);

/// <summary>
/// One rule per source-changing row of the window record. A rule names the row it
/// implements; <see cref="BreakingWindowRules"/> holds the table.
/// </summary>
internal abstract class BatchRule
{
    /// <summary>Stable rule name used in reports and dry-run counts.</summary>
    public abstract string Id { get; }

    /// <summary>The row of docs/design/0.32-breaking-window.md this rule implements.</summary>
    public abstract string Row { get; }

    /// <summary>Issues that own the row and its compiler support.</summary>
    public abstract string Owner { get; }

    public virtual BatchRuleKind Kind => BatchRuleKind.Rewrite;

    /// <summary>
    /// True when the row gives an existing spelling a new meaning. Such a rule cannot
    /// tell old source from new by its text, so it runs only on a file stated to be
    /// 0.30 source and refuses a file it cannot classify.
    /// </summary>
    public virtual bool GivesSpellingNewMeaning => false;

    /// <summary>True only when the record marks the row as changing generated C#.</summary>
    public virtual bool ChangesGeneratedCode => false;

    /// <summary>
    /// Words this row reserves. Under the 0.30 reading each is an ordinary identifier,
    /// so the rewriter can still read a 0.30 file after #1803 made them errors (Calor0126).
    /// </summary>
    public virtual IReadOnlyCollection<string> ReservedWords => [];

    public virtual IReadOnlyList<BatchEdit> Rewrite(BatchDocument document) => [];

    public virtual IReadOnlyList<BatchSite> Report(BatchDocument document) => [];

    /// <summary>
    /// For a rule that gives a spelling a new meaning: true when the file holds a form
    /// only newer source writes, so a statement that it is 0.30 source is contradicted.
    /// </summary>
    public virtual bool ContradictsOldSource(BatchDocument document) => false;
}

/// <summary>A lexed source file, with the tokens of every interpolation hole flattened in.</summary>
internal sealed class BatchDocument
{
    internal BatchDocument(string source, IReadOnlyList<Token> tokens)
    {
        Source = source;
        Tokens = tokens;
    }

    public string Source { get; }

    /// <summary>The file the source was read from; set by the rewriter for rules that compile it.</summary>
    public string FilePath { get; internal set; } = "module.calr";

    /// <summary>The batch's compilation options; set by the rewriter for rules that compile the source.</summary>
    public CompilationOptions CompilationOptions { get; internal set; } = new();

    /// <summary>Parser tokens in source order, including tokens inside <c>${...}</c> holes.</summary>
    public IReadOnlyList<Token> Tokens { get; }

    /// <summary>True when only whitespace precedes <paramref name="token"/> on its line.</summary>
    public bool StartsLine(Token token)
    {
        for (var i = token.Span.Start - 1; i >= 0; i--)
        {
            var c = Source[i];
            if (c is '\n' or '\r')
                return true;
            if (c is not (' ' or '\t'))
                return false;
        }
        return true;
    }
}

/// <summary>
/// Reads source for the rewriter. <see cref="Read"/> lexes under the 0.30 reading, in which
/// every word the window reserved is an identifier, so a 0.30 file can still be migrated after
/// the cut-over (#1803). <see cref="ParseError"/> lexes and parses as the compiler does. Both
/// lexers are seams for tests.
/// </summary>
internal sealed class BatchReader
{
    internal delegate List<Token> LexFunction(string text, DiagnosticBag diagnostics, int baseOffset, int line, int column);

    private readonly LexFunction _lex;
    private readonly LexFunction _check;

    internal BatchReader(LexFunction lex, LexFunction? check = null)
    {
        _lex = lex;
        _check = check ?? lex;
    }

    public static BatchReader Default { get; } = new(
        (text, diagnostics, offset, line, column) =>
            new Lexer(text, diagnostics, offset, line, column) { ReadsReservedWordsAsIdentifiers = true }
                .TokenizeAllForParser(),
        (text, diagnostics, offset, line, column) =>
            new Lexer(text, diagnostics, offset, line, column).TokenizeAllForParser());

    public BatchDocument? Read(string source, out string? error)
    {
        var diagnostics = new DiagnosticBag();
        var tokens = new List<Token>();
        Flatten(_lex(source, diagnostics, 0, 1, 1), tokens, diagnostics);
        error = FirstError(diagnostics);
        return error is null ? new BatchDocument(source, tokens) : null;
    }

    /// <summary>Lexes and parses <paramref name="source"/>; returns the first error, or null.</summary>
    public string? ParseError(string source)
    {
        var diagnostics = new DiagnosticBag();
        var tokens = _check(source, diagnostics, 0, 1, 1);
        if (!diagnostics.HasErrors)
        {
            new Parser(tokens, diagnostics).Parse();
            RawCSharpFrame.ValidateInteropReasons(tokens, diagnostics);
        }
        return FirstError(diagnostics);
    }

    private void Flatten(List<Token> tokens, List<Token> output, DiagnosticBag diagnostics)
    {
        foreach (var token in tokens)
        {
            output.Add(token);
            if (token.Value is not StringLiteralInfo info)
                continue;
            foreach (var part in info.Parts.OfType<InterpolatedStringExpressionTokenPart>())
            {
                if (part.Intent != InterpolationPartIntent.Expression)
                    continue;
                Flatten(_lex(part.ExpressionText, diagnostics, part.Start, part.Line, part.Column),
                    output, diagnostics);
            }
        }
    }

    private static string? FirstError(DiagnosticBag diagnostics)
        => diagnostics.Errors.Select(d => $"{d.Code} at {d.Span.Line}:{d.Span.Column}: {d.Message}").FirstOrDefault();
}

internal enum BatchFileStatus
{
    Unchanged,
    Rewritten,
    Skipped,
    Failed,
}

internal sealed class BatchFileResult
{
    public required BatchFileStatus Status { get; init; }
    public required string Text { get; init; }
    public string? Reason { get; init; }
    public IReadOnlyDictionary<string, int> EditsByRule { get; init; } = new Dictionary<string, int>();
    public IReadOnlyList<BatchSite> Sites { get; init; } = [];
    public int Edits => EditsByRule.Values.Sum();
}

internal sealed class BatchOptions
{
    /// <summary>The caller states that the input is 0.30 source (<c>--from 0.30</c>).</summary>
    public bool StatedOldSource { get; init; }

    public CompilationOptions CompilationOptions { get; init; } = new();

    public BatchReader Reader { get; init; } = BatchReader.Default;

    /// <summary>When false, the generated-code check is skipped (tests of the reading only).</summary>
    public bool CheckGeneratedCode { get; init; } = true;
}

/// <summary>Applies a rule table to one module of source text.</summary>
internal static class BreakingWindowRewriter
{
    internal const int MaxPasses = 8;

    public static BatchFileResult Rewrite(string source, string filePath, IReadOnlyList<BatchRule> rules, BatchOptions options)
    {
        BatchFileResult Skip(string reason) => new() { Status = BatchFileStatus.Skipped, Text = source, Reason = reason };
        BatchFileResult Fail(string reason) => new() { Status = BatchFileStatus.Failed, Text = source, Reason = reason };

        // The 0.30 reading reserves none of the batch's words, whichever rules run.
        var reserved = rules.Concat(BreakingWindowRules.All).SelectMany(r => r.ReservedWords)
            .ToHashSet(StringComparer.Ordinal);
        var original = options.Reader.Read(source, out var lexError);
        if (original is null)
            return Skip($"fails to lex before the rewrite ({lexError})");
        original.FilePath = filePath;
        original.CompilationOptions = options.CompilationOptions;
        // The 0.30 reading: every reserved word of the batch is an identifier. Escaping a
        // word changes only its token kind, so the escaped text parses exactly when the
        // file parses under that reading.
        var oldReading = Apply(source, EscapeEdits(original, reserved));
        if (options.Reader.ParseError(oldReading) is { } parseError)
            return Skip($"fails to parse before the rewrite ({parseError})");

        var active = new List<BatchRule>();
        foreach (var rule in rules)
        {
            if (rule.GivesSpellingNewMeaning)
            {
                if (!options.StatedOldSource)
                {
                    if (rule.Rewrite(original).Count > 0)
                        return Skip($"cannot classify: rule '{rule.Id}' gives an existing spelling a new meaning; pass --from 0.30 if this is 0.30 source");
                    continue;
                }
                if (rule.ContradictsOldSource(original))
                    return Skip($"cannot classify: stated 0.30 source, but it holds a form that rule '{rule.Id}' only allows in newer source");
            }
            active.Add(rule);
        }

        var sites = active.Where(r => r.Kind == BatchRuleKind.ReportOnly)
            .SelectMany(r => r.Report(original))
            .OrderBy(s => s.Line).ThenBy(s => s.Column)
            .ToList();
        var counts = active.Where(r => r.Kind == BatchRuleKind.Rewrite).ToDictionary(r => r.Id, _ => 0, StringComparer.Ordinal);

        var text = source;
        var converged = false;
        for (var pass = 0; pass < MaxPasses && !converged; pass++)
        {
            converged = true;
            foreach (var rule in active.Where(r => r.Kind == BatchRuleKind.Rewrite))
            {
                var document = options.Reader.Read(text, out var error);
                if (document is null)
                    return Fail($"rule '{rule.Id}' produced text that fails to lex ({error})");
                var edits = rule.Rewrite(document);
                if (edits.Count == 0)
                    continue;
                text = Apply(text, edits);
                counts[rule.Id] += edits.Count;
                converged = false;
            }
        }
        if (!converged)
            return Fail($"no fixed point after {MaxPasses} passes");

        if (text == source)
            return new BatchFileResult { Status = BatchFileStatus.Unchanged, Text = source, EditsByRule = counts, Sites = sites };

        if (options.Reader.ParseError(text) is { } outputError)
            return Fail($"the rewritten file fails to parse ({outputError})");
        if (options.CheckGeneratedCode
            && CheckCompilation(source, text, filePath, active, options) is { } semanticError)
            return Fail(semanticError);

        return new BatchFileResult { Status = BatchFileStatus.Rewritten, Text = text, EditsByRule = counts, Sites = sites };
    }

    /// <summary>
    /// For a file the default reader still accepts: a file that compiled generates the same
    /// C#, and a file that did not keeps the same error codes and messages.
    /// </summary>
    private static string? CheckCompilation(string before, string after, string filePath,
        IReadOnlyList<BatchRule> rules, BatchOptions options)
    {
        if (options.Reader.ParseError(before) is not null)
            return null; // The old form is rejected by the default reader: nothing to compare.
        var old = Program.Compile(before, filePath, options.CompilationOptions);
        var rewritten = Program.Compile(after, filePath, options.CompilationOptions);
        if (old.HasErrors)
        {
            return ErrorSignature(old).SequenceEqual(ErrorSignature(rewritten))
                ? null
                : "the rewrite changed the file's error diagnostics";
        }
        if (rewritten.HasErrors)
            return "the rewritten file no longer compiles";
        if (rules.Any(r => r.ChangesGeneratedCode))
            return null;
        return string.Equals(MaskSourcePositions(old.GeneratedCode), MaskSourcePositions(rewritten.GeneratedCode), StringComparison.Ordinal)
            ? null
            : "the rewrite changed the generated C#";
    }

    private static IEnumerable<string> ErrorSignature(CompilationResult result)
        => result.Diagnostics.Errors.Select(d => $"{d.Code}\u0000{d.Message}").Order(StringComparer.Ordinal);

    private static readonly Regex SourcePositionArgument =
        new(@"\b(startOffset|length|column): \d+", RegexOptions.CultureInvariant);

    /// <summary>
    /// Masks the source offsets, lengths and columns that contract checks embed in
    /// generated C#. Inserting characters into a line moves them without changing what
    /// the program does; every other byte, including line numbers, must stay identical.
    /// </summary>
    internal static string MaskSourcePositions(string generated)
        => SourcePositionArgument.Replace(generated, m => m.Groups[1].Value + ": _");

    /// <summary>Edits that escape every bare occurrence of a reserved word with <c>@</c>.</summary>
    internal static IReadOnlyList<BatchEdit> EscapeEdits(BatchDocument document, IReadOnlyCollection<string> words)
    {
        if (words.Count == 0)
            return [];
        return document.Tokens
            .Where(t => words.Contains(t.Text))
            .Select(t => new BatchEdit(t.Span.Start, 0, "@"))
            .Distinct()
            .ToList();
    }

    internal static string Apply(string source, IReadOnlyList<BatchEdit> edits)
    {
        if (edits.Count == 0)
            return source;
        var sorted = edits.OrderBy(e => e.Start).ThenBy(e => e.Length).ToList();
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].Start < sorted[i - 1].Start + sorted[i - 1].Length || sorted[i] == sorted[i - 1])
                throw new InvalidOperationException("Batch rule edits overlap.");
        }
        var builder = new System.Text.StringBuilder(source.Length + 16);
        var position = 0;
        foreach (var edit in sorted)
        {
            if (edit.Start < position || edit.Start + edit.Length > source.Length)
                throw new InvalidOperationException("Batch rule edit is outside the source.");
            builder.Append(source, position, edit.Start - position).Append(edit.Text);
            position = edit.Start + edit.Length;
        }
        return builder.Append(source, position, source.Length - position).ToString();
    }
}

/// <summary>The rule tables of the breaking-change batches, one per release.</summary>
internal static class BreakingWindowRules
{
    /// <summary>The 0.32 breaking window (docs/design/0.32-breaking-window.md).</summary>
    public static IReadOnlyList<BatchRule> Batch032 { get; } =
    [
        new ReserveDecreasesRule(),
        new OldInPostconditionReportRule(),
    ];

    /// <summary>0.33: soundness fixes admitted under point 6 of the compatibility promise (#1805).</summary>
    public static IReadOnlyList<BatchRule> Batch033 { get; } =
    [
        new NamespaceDefaultUnknownReportRule(),
        new CancellationSourceCancelReportRule(),
        new ExceptionThrowHelpersReportRule(),
        new CrossModuleOverloadRowReportRule(),
    ];

    public static IReadOnlyList<BatchRule> Batch034 { get; } = [new BclAdditionsReportRule()];

    public static IReadOnlyDictionary<string, IReadOnlyList<BatchRule>> Batches { get; } =
        new Dictionary<string, IReadOnlyList<BatchRule>>(StringComparer.Ordinal)
        {
            ["0.32"] = Batch032,
            ["0.33"] = Batch033,
            ["0.34"] = Batch034,
        };

    /// <summary>Every rule of every batch.</summary>
    public static IReadOnlyList<BatchRule> All { get; } = [.. Batch032, .. Batch033, .. Batch034];
}

internal sealed class BclAdditionsReportRule : BatchRule
{
    public override string Id => "bcl-additions-net11";
    public override string Row => "BCL members that read pure through a type default or wildcard";
    public override string Owner => "#1640; promise point 6 #1805";
    public override BatchRuleKind Kind => BatchRuleKind.ReportOnly;

    public override IReadOnlyList<BatchSite> Report(BatchDocument document)
        => ContractChangeSites.Report(document, Id, Changed,
            callee => $"'{callee}' read pure through a 0.33 default or wildcard");

    private static bool Changed(Effects.EffectResolverKey key) => (key.Kind, key.DeclaringType, key.MemberName) switch
    {
        (Effects.EffectMemberKind.Setter, "System.Net.Http.HttpRequestMessage", "ConnectionId") => true,
        (Effects.EffectMemberKind.Setter, "System.Text.Json.JsonSerializerOptions", "InferClosedTypePolymorphism") => true,
        (Effects.EffectMemberKind.Method, "System.Net.IPEndPoint", "TryFormat") => true,
        (Effects.EffectMemberKind.Method, "System.Net.IPEndPoint", "Parse" or "TryParse") =>
            key.ParameterTypes is ["System.ReadOnlySpan`1<Byte>", ..],
        (Effects.EffectMemberKind.Method, "System.Security.Cryptography.Aes",
            "EncryptKeyWrap" or "DecryptKeyWrap" or "TryDecryptKeyWrap" or "GetKeyWrapLength") => true,
        (Effects.EffectMemberKind.Method, "System.Security.Cryptography.HMACSHA256", "Verify" or "VerifyAsync") => true,
        (Effects.EffectMemberKind.Method, "System.Text.Json.JsonSerializerOptions", "GetTypeInfo" or "TryGetTypeInfo") => true,
        (Effects.EffectMemberKind.Method, "System.Text.StringBuilder", "MoveChunks" or "GetRuneAt" or "TryGetRuneAt") => true,
        _ => false
    };
}

/// <summary>
/// Row "Reserve the word <c>decreases</c>": since #1803 the word is an error as an identifier (Calor0126),
/// so an identifier named <c>decreases</c> is escaped as <c>@decreases</c>. The escape
/// keeps the identifier's name, so generated C# names do not change.
/// </summary>
/// <remarks>
/// In 0.32 the word has no meaning, so every bare <c>decreases</c> in source is an old
/// identifier. When #1888 and #1889 give it a clause meaning, this rule must require the
/// 0.30-source statement.
/// </remarks>
internal sealed class ReserveDecreasesRule : BatchRule
{
    public override string Id => "reserve-decreases";
    public override string Row => "Reserve the word `decreases`";
    public override string Owner => "#1888, #1889; compiler support #1793";
    public override IReadOnlyCollection<string> ReservedWords { get; } = ["decreases"];

    public override IReadOnlyList<BatchEdit> Rewrite(BatchDocument document)
        => BreakingWindowRewriter.EscapeEdits(document, ReservedWords);
}

/// <summary>
/// Row "Inside a <c>=&gt;</c> postcondition, a call to <c>old</c> that binds to no Calor
/// declaration": a warning until #1803, an error from #1803. An unbound call cannot be
/// rewritten mechanically, so this rule lists each site and edits nothing.
/// </summary>
internal sealed class OldInPostconditionReportRule : BatchRule
{
    public override string Id => "old-in-postcondition";
    public override string Row => "Inside a `=>` postcondition, a call to `old` that binds to no Calor declaration";
    public override string Owner => "#1890; compiler support #1793";
    public override BatchRuleKind Kind => BatchRuleKind.ReportOnly;

    public override IReadOnlyList<BatchSite> Report(BatchDocument document)
    {
        var tokens = document.Tokens;
        var declaresOld = DeclaresOld(tokens);
        var sites = new List<BatchSite>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var arrow = tokens[i];
            if (arrow.Kind != TokenKind.FatArrow || !document.StartsLine(arrow))
                continue;
            for (var j = i + 1; j < tokens.Count; j++)
            {
                var token = tokens[j];
                if (token.Kind is TokenKind.Eof or TokenKind.Dedent
                    || (token.Span.Line != arrow.Span.Line && token.Span.Column <= arrow.Span.Column))
                    break;
                if (token.Kind == TokenKind.Identifier && token.Text == "old"
                    && j + 1 < tokens.Count && tokens[j + 1].Kind == TokenKind.OpenParen
                    && tokens[j - 1].Kind != TokenKind.Dot)
                {
                    sites.Add(new BatchSite(Id, token.Span.Line, token.Span.Column, declaresOld
                        ? "call to 'old' in a postcondition; this file declares a name 'old', so check that the call binds to it"
                        : "call to 'old' in a postcondition binds to no declaration in this file; from #1803 an unbound call is an error (#1890). Migrate it by hand"));
                }
            }
        }
        return sites;
    }

    private static bool DeclaresOld(IReadOnlyList<Token> tokens)
    {
        for (var i = 1; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.Identifier && tokens[i].Text == "old"
                && tokens[i - 1].Kind is TokenKind.Func or TokenKind.Colon)
                return true;
        }
        return false;
    }
}

/// <summary>
/// Row "Namespace defaults that read pure" (#1731, group 6; point 6 of #1805): members of
/// <c>System.Reflection</c>, <c>System.Threading</c> and <c>System.Threading.Tasks</c> with
/// no manifest entry used to read pure through their namespace default, which is now
/// <c>unknown</c>, and the members code reached got exact rows. Which call sites change
/// depends on effect resolution, so the rule compiles the file and lists every site whose
/// contract the change made non-pure. It edits nothing: the fix is a row entry on the
/// enclosing callable or a project manifest entry. A single-file compile has no project
/// references or other modules, so <c>Calor0410</c> from the project build is authoritative.
/// </summary>
internal sealed class NamespaceDefaultUnknownReportRule : BatchRule
{
    public override string Id => "namespace-default-unknown";
    public override string Row => "Namespace defaults that read pure: `System.Reflection`, `System.Threading`, `System.Threading.Tasks`";
    public override string Owner => "#1731; promise point 6 #1805";
    public override BatchRuleKind Kind => BatchRuleKind.ReportOnly;

    private static readonly HashSet<string> Namespaces = new(StringComparer.Ordinal)
    {
        "System.Reflection", "System.Threading", "System.Threading.Tasks",
    };

    // The 0.32 entries of types in those namespaces (bcl-runtime.calor-effects.json at
    // 0.32.0). A member they named kept its row; every other member read the pure
    // namespace default. CancellationTokenSource had a pure type default.
    private static readonly Dictionary<string, HashSet<string>> ExplicitAt032 = new(StringComparer.Ordinal)
    {
        ["System.Threading.Thread"] =
        [
            "Method:Sleep", "Method:Start", "Method:Join", "Method:Abort", "Method:Interrupt", "Method:Yield",
            "Getter:CurrentThread", "Getter:ManagedThreadId", "Getter:IsAlive", "Getter:IsBackground",
            "Getter:Priority", "Getter:Name", "Setter:IsBackground", "Setter:Priority", "Setter:Name",
        ],
        ["System.Threading.Tasks.Task"] =
        [
            "Method:Delay", "Method:Run", "Method:Wait", "Method:WaitAll", "Method:WaitAny", "Method:WhenAll",
            "Method:WhenAny", "Method:FromResult", "Method:FromException", "Method:FromCanceled",
            "Method:ContinueWith", "Method:ConfigureAwait", "Getter:Result", "Getter:IsCompleted",
            "Getter:IsCompletedSuccessfully", "Getter:IsFaulted", "Getter:IsCanceled", "Getter:Exception",
            "Getter:Status", "Getter:CompletedTask",
        ],
        ["System.Threading.Tasks.Task`1"] = ["Method:ContinueWith", "Method:ConfigureAwait", "Getter:Result"],
    };

    private const string TypeDefaultAt032 = "System.Threading.CancellationTokenSource";

    public override IReadOnlyList<BatchSite> Report(BatchDocument document)
        => ContractChangeSites.Report(document, Id, ChangedByTheNewDefaults,
            callee => $"'{callee}' read pure through its 0.32 namespace default");

    internal static bool ChangedByTheNewDefaults(Effects.EffectResolverKey key)
    {
        if (key.Kind == Effects.EffectMemberKind.Extension)
            return false;
        var lastDot = key.DeclaringType.LastIndexOf('.');
        if (lastDot <= 0 || !Namespaces.Contains(key.DeclaringType[..lastDot]))
            return false;
        if (key.DeclaringType == TypeDefaultAt032)
            return false;
        return !(ExplicitAt032.TryGetValue(key.DeclaringType, out var members)
            && members.Contains($"{key.Kind}:{key.MemberName}"));
    }
}

/// <summary>
/// The sites of one built-in contract change, found by compiling the file: every call
/// whose key the change touched and whose contract is now non-pure.
/// </summary>
internal static class ContractChangeSites
{
    public static IReadOnlyList<BatchSite> Report(BatchDocument document, string ruleId,
        Func<Effects.EffectResolverKey, bool> changed, Func<string, string> before)
    {
        var recorder = new Effects.UnknownEffectRecorder();
        var options = document.CompilationOptions;
        Program.Compile(document.Source, document.FilePath, new CompilationOptions
        {
            EnforceEffects = true,
            UnknownEffects = recorder,
            IncludeImplicitSystemUsing = options.IncludeImplicitSystemUsing,
            ReferencedAssemblyPaths = options.ReferencedAssemblyPaths,
            ProjectDirectory = options.ProjectDirectory,
        });
        var sites = new List<BatchSite>();
        var seen = new HashSet<(int, int, string)>();
        foreach (var (span, key, resolution) in recorder.Resolutions)
        {
            if (!changed(key) || resolution.Effects.IsEmpty)
                continue;
            var callee = $"{key.DeclaringType}.{key.MemberName}";
            if (!seen.Add((span.Line, span.Column, callee)))
                continue;
            sites.Add(new BatchSite(ruleId, span.Line, span.Column,
                $"{before(callee)} and is now charged '{resolution.Effects}'. "
                + "Declare that effect on the enclosing callable, or add a .calor-effects.json entry. Calor0410 from the project build is authoritative"));
        }
        return sites;
    }
}

/// <summary>
/// <c>CancellationTokenSource.Cancel</c> runs the token's registered callbacks synchronously
/// on the calling thread, so its 0.32 pure contract admitted arbitrary code in a pure
/// function. It is now <c>unknown</c> (point 6 of #1805). <c>CancelAsync</c> and the timer
/// overloads run callbacks on another thread and keep their contracts.
/// </summary>
internal sealed class CancellationSourceCancelReportRule : BatchRule
{
    public override string Id => "cancellation-source-cancel-unknown";
    public override string Row => "`CancellationTokenSource.Cancel` read pure although it runs registered callbacks";
    public override string Owner => "#1731; promise point 6 #1805";
    public override BatchRuleKind Kind => BatchRuleKind.ReportOnly;

    public override IReadOnlyList<BatchSite> Report(BatchDocument document)
        => ContractChangeSites.Report(document, Id,
            key => key.Kind == Effects.EffectMemberKind.Method
                && key.DeclaringType == "System.Threading.CancellationTokenSource"
                && key.MemberName == "Cancel",
            callee => $"'{callee}' was pure in 0.32 although it runs registered callbacks");
}

/// <summary>
/// The static <c>ThrowIf*</c> helpers of the BCL argument exceptions and
/// <c>ObjectDisposedException.ThrowIf</c> throw, but they read pure in 0.32 through their
/// types' pure default, so a call laundered the <c>throw</c> a <c>throw</c> statement is
/// charged. They are now <c>throw</c> (point 6 of #1805).
/// </summary>
internal sealed class ExceptionThrowHelpersReportRule : BatchRule
{
    public override string Id => "exception-throw-helpers";
    public override string Row => "The static `ThrowIf*` helpers of the BCL exception types read pure although they throw";
    public override string Owner => "#1731; promise point 6 #1805";
    public override BatchRuleKind Kind => BatchRuleKind.ReportOnly;

    private static readonly HashSet<string> Types = new(StringComparer.Ordinal)
    {
        "System.ArgumentNullException", "System.ArgumentException",
        "System.ArgumentOutOfRangeException", "System.ObjectDisposedException",
    };

    public override IReadOnlyList<BatchSite> Report(BatchDocument document)
        => ContractChangeSites.Report(document, Id,
            key => key.Kind == Effects.EffectMemberKind.Method
                && Types.Contains(key.DeclaringType)
                && key.MemberName.StartsWith("ThrowIf", StringComparison.Ordinal),
            callee => $"'{callee}' was pure in 0.32 although it throws");
}

/// <summary>
/// Cross-module overloads charged nothing (#2060; point 6 of #1805). A call into an overloaded
/// function of another file used to be charged nothing (bare name) or its first overload's row
/// (qualified name). It is now charged the overload whose parameter types equal the argument
/// types exactly, or every overload's row. The rule reads the other <c>.calr</c> files under
/// the project directory (the file's directory when none is set), builds the cross-module
/// registry the compiler builds, and lists every call whose charge grew. Effect summaries
/// carry no call positions, so each site is the calling declaration. It edits nothing;
/// <c>Calor0410</c> from the project build is authoritative.
/// </summary>
internal sealed class CrossModuleOverloadRowReportRule : BatchRule
{
    public override string Id => "cross-module-overload-row";
    public override string Row => "Cross-module overloads charged nothing: calls into another file's overloaded function";
    public override string Owner => "#2060; promise point 6 #1805";
    public override BatchRuleKind Kind => BatchRuleKind.ReportOnly;

    public override IReadOnlyList<BatchSite> Report(BatchDocument document)
    {
        var path = Path.GetFullPath(document.FilePath);
        var directory = document.CompilationOptions.ProjectDirectory ?? Path.GetDirectoryName(path);
        if (directory is null || !Directory.Exists(directory) || Parse(document.Source) is not { } module)
            return [];
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var modules = new List<(Ast.ModuleNode Ast, string FilePath)> { (module, path) };
        foreach (var sibling in Directory.EnumerateFiles(directory, "*.calr", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(sibling);
            if (comparer.Equals(full, path) || full.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
                continue;
            if (Parse(File.ReadAllText(full)) is { } other)
                modules.Add((other, full));
        }
        if (modules.Count < 2)
            return [];

        var summaries = Effects.EffectSummaryBuilder.BuildAll(modules);
        var registry = Effects.CrossModuleEffectRegistry.Build(summaries);
        var own = summaries[0].Summary;
        var internalNames = own.InternalFunctionNames.Concat(own.InternalMethodNames).ToHashSet(StringComparer.Ordinal);
        var sites = new List<BatchSite>();
        foreach (var caller in own.Callers)
        {
            foreach (var call in caller.Calls.Where(call => !call.IsConstructor))
            {
                if (!call.Target.Contains('.') && internalNames.Contains(call.Target))
                    continue;
                var now = registry.TryResolve(call.Target, call.ArgumentTypes);
                if (now is null || comparer.Equals(now.ModulePath, path) || now.DeclaredEffects.IsEmpty)
                    continue;
                var before = registry.TryResolveAt032(call.Target)?.DeclaredEffects;
                if (before is not null && now.DeclaredEffects.IsSubsetOf(before))
                    continue;
                sites.Add(new BatchSite(Id, caller.DiagnosticLine, caller.DiagnosticColumn,
                    $"'{caller.DisplayName}' calls '{call.Target}', an overloaded function in module '{now.ModuleName}', "
                    + $"which is now charged '{now.DeclaredEffects}' (0.32: '{before?.ToString() ?? "nothing"}') (#2060). "
                    + "Declare that effect on the caller, or call an overload with exactly matching argument types. "
                    + "Other modules are the .calr files under the file's directory; Calor0410 from the project build is authoritative"));
            }
        }
        return sites;
    }

    private static Ast.ModuleNode? Parse(string source)
    {
        var diagnostics = new DiagnosticBag();
        var module = new Parser(new Lexer(source, diagnostics).TokenizeAllForParser(), diagnostics).Parse();
        return diagnostics.HasErrors ? null : module;
    }
}
