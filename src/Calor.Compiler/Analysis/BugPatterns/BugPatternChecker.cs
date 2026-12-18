using Calor.Compiler.Binding;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Analysis.BugPatterns;

/// <summary>
/// Base interface for bug pattern checkers.
/// </summary>
public interface IBugPatternChecker
{
    /// <summary>
    /// The name of this bug pattern checker.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Checks a function for this bug pattern.
    /// </summary>
    /// <param name="function">The bound function to check.</param>
    /// <param name="diagnostics">Diagnostic bag to report issues.</param>
    void Check(BoundFunction function, DiagnosticBag diagnostics);
}

/// <summary>
/// Represents a detected bug pattern.
/// </summary>
public sealed class BugPatternResult
{
    public string PatternName { get; }
    public string DiagnosticCode { get; }
    public string Message { get; }
    public TextSpan Span { get; }
    public DiagnosticSeverity Severity { get; }
    public string? Explanation { get; }
    public SuggestedFix? Fix { get; }

    public BugPatternResult(
        string patternName,
        string diagnosticCode,
        string message,
        TextSpan span,
        DiagnosticSeverity severity = DiagnosticSeverity.Error,
        string? explanation = null,
        SuggestedFix? fix = null)
    {
        PatternName = patternName;
        DiagnosticCode = diagnosticCode;
        Message = message;
        Span = span;
        Severity = severity;
        Explanation = explanation;
        Fix = fix;
    }
}

/// <summary>
/// Options for bug pattern checking.
/// </summary>
public sealed class BugPatternOptions
{
    internal IReadOnlySet<BoundExpression>? ParameterRefinements { get; init; }

    /// <summary>
    /// Enable division by zero checking.
    /// </summary>
    public bool CheckDivisionByZero { get; init; } = true;

    /// <summary>
    /// Enable array bounds checking.
    /// </summary>
    public bool CheckIndexOutOfBounds { get; init; } = true;

    /// <summary>
    /// Enable null/None dereference checking.
    /// </summary>
    public bool CheckNullDereference { get; init; } = true;

    /// <summary>
    /// Enable integer overflow checking.
    /// </summary>
    public bool CheckOverflow { get; init; } = true;

    /// <summary>
    /// Enable missing precondition suggestion.
    /// </summary>
    public bool CheckMissingPreconditions { get; init; } = true;

    /// <summary>
    /// Enable off-by-one error detection.
    /// </summary>
    public bool CheckOffByOne { get; init; } = true;

    /// <summary>
    /// When true, only report findings that are definitively proven (by Z3 or constant analysis).
    /// Suppresses Info-level "inconclusive" findings and precondition suggestions.
    /// Default: false (backward compatible). The CLI sets this to true unless --all-findings is passed.
    /// </summary>
    public bool ReportOnlyVerified { get; init; } = false;

    /// <summary>
    /// Use Z3 SMT solver for analyses that still consume it. The typed CFG bug-pattern
    /// engine does not require Z3; this option remains for API compatibility.
    /// </summary>
    public bool UseZ3Verification { get; init; } = true;

    /// <summary>
    /// Z3 solver timeout in milliseconds.
    /// </summary>
    public uint Z3TimeoutMs { get; init; } = 5000;

    /// <summary>
    /// Parameter names guarded by existing preconditions, keyed by function name.
    /// </summary>
    public Dictionary<string, HashSet<string>>? PreconditionGuardedParams { get; init; }

    /// <summary>
    /// Bound-symbol equivalent of <see cref="PreconditionGuardedParams"/>.
    /// This is authoritative when available so overloads and shadowed parameters
    /// cannot share contract facts by name.
    /// </summary>
    public IReadOnlyDictionary<SymbolId, IReadOnlySet<SymbolId>>?
        PreconditionGuardedParameterIds { get; init; }

    public static BugPatternOptions Default => new();

    public static BugPatternOptions Fast => new()
    {
        UseZ3Verification = false
    };
}

/// <summary>
/// Orchestrates all bug pattern checkers.
/// </summary>
public sealed class BugPatternRunner
{
    private readonly DiagnosticBag _diagnostics;
    private readonly BugPatternOptions _options;
    private readonly List<IBugPatternChecker> _checkers;

    public BugPatternRunner(DiagnosticBag diagnostics, BugPatternOptions? options = null)
    {
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _options = options ?? BugPatternOptions.Default;
        _checkers = CreateCheckers();
    }

    private List<IBugPatternChecker> CreateCheckers()
    {
        var checkers = new List<IBugPatternChecker>();
        var typedKinds = TypedBugPatternKind.None;

        if (_options.CheckDivisionByZero)
            typedKinds |= TypedBugPatternKind.DivisionByZero;

        if (_options.CheckIndexOutOfBounds)
            typedKinds |= TypedBugPatternKind.IndexOutOfBounds;

        if (_options.CheckNullDereference)
            typedKinds |= TypedBugPatternKind.NullDereference;

        if (_options.CheckOverflow)
            typedKinds |= TypedBugPatternKind.IntegerOverflow;

        if (_options.CheckOffByOne)
            typedKinds |= TypedBugPatternKind.OffByOne;

        if (typedKinds != TypedBugPatternKind.None)
            checkers.Add(new TypedBugPatternChecker(_options, typedKinds));

        if (_options.CheckMissingPreconditions)
            checkers.Add(new Patterns.PreconditionSuggester(_options));

        return checkers;
    }

    /// <summary>
    /// Runs all bug pattern checkers on a bound module.
    /// </summary>
    public void Check(BoundModule module)
    {
        foreach (var function in module.Functions)
        {
            CheckFunction(function);
        }
    }

    /// <summary>
    /// Runs all bug pattern checkers on a single function.
    /// </summary>
    public void CheckFunction(BoundFunction function)
    {
        foreach (var checker in _checkers)
        {
            checker.Check(function, _diagnostics);
        }
    }

    /// <summary>
    /// Gets the names of all enabled checkers.
    /// </summary>
    public IEnumerable<string> EnabledCheckers => _checkers.Select(c => c.Name);
}
