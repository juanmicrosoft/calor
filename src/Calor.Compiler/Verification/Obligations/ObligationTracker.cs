using Calor.Compiler.Ast;
using Calor.Compiler.Parsing;

namespace Calor.Compiler.Verification.Obligations;

/// <summary>
/// Status of an obligation after verification.
/// </summary>
public enum ObligationStatus
{
    /// <summary>Not yet checked.</summary>
    Pending,

    /// <summary>Proven correct by the solver (UNSAT on negation).</summary>
    Discharged,

    /// <summary>Disproven — solver found a counterexample (SAT on negation).</summary>
    Failed,

    /// <summary>Solver timed out or returned UNKNOWN.</summary>
    Timeout,

    /// <summary>Boundary obligation — cannot be statically verified (e.g., public API entry).</summary>
    Boundary,

    /// <summary>Contains unsupported constructs for the solver.</summary>
    Unsupported
}

/// <summary>
/// The kind of obligation that was generated.
/// </summary>
public enum ObligationKind
{
    /// <summary>Refinement type constraint on function entry (parameter).</summary>
    RefinementEntry,

    /// <summary>Refinement type constraint on function return.</summary>
    RefinementReturn,

    /// <summary>Explicit proof obligation (§PROOF).</summary>
    ProofObligation,

    /// <summary>Array/collection index bounds check.</summary>
    IndexBounds,

    /// <summary>Refinement required by a write or a call argument.</summary>
    Subtype
}

/// <summary>
/// A single verification obligation.
/// </summary>
public sealed class Obligation
{
    public string Id { get; }
    public ObligationKind Kind { get; }
    public string FunctionId { get; }
    public string Description { get; }
    public ExpressionNode Condition { get; }
    public TextSpan Span { get; }
    public ObligationStatus Status { get; internal set; }
    public string? CounterexampleDescription { get; internal set; }
    public TimeSpan? SolverDuration { get; internal set; }
    public string? SuggestedFix { get; internal set; }

    /// <summary>
    /// The choke-point outcome (five-status vocabulary + structured counterexample).
    /// Null while Pending, and for Boundary obligations which are never solver-checked.
    /// </summary>
    public ProofOutcome? Outcome { get; private set; }

    /// <summary>Applies a choke-point outcome, deriving the legacy status and description from it.</summary>
    internal void ApplyOutcome(ProofOutcome outcome)
    {
        Outcome = outcome;
        Status = outcome.ToObligationStatus();
        CounterexampleDescription = outcome.Describe();
    }

    /// <summary>
    /// For RefinementEntry obligations: the parameter name being constrained.
    /// Used by ObligationSolver to bind # (self-ref) to the correct Z3 variable.
    /// </summary>
    public string? ParameterName { get; internal set; }

    /// <summary>Source target for call-site Subtypes, including refusals. Not a binding identity.</summary>
    public string? CalleeName { get; internal set; }
    internal AstNode? BoundCallSite { get; set; }

    /// <summary>
    /// For Subtype obligations: which refinement the condition checks, as
    /// <c>refinement type 'Name'</c> or <c>inline refinement</c>. The emitter elides a write
    /// guard only when Discharged obligations cover exactly the refinements that guard
    /// enforces, so an obligation generated for a different predicate (the generator tracks
    /// variables by name, the emitter by scope) can never drop a needed guard (#1529 review).
    /// </summary>
    public string? CheckedRefinement { get; internal set; }

    /// <summary>
    /// For the Subtype obligation of a write: its predicate over <c>#</c>, the assigned value, and
    /// the declared type of the variable, or null when that type is not certain. The runtime guard
    /// reads the stored value, so the solver judges the predicate after the conversion.
    /// </summary>
    internal (ExpressionNode Predicate, ExpressionNode Value, string? Type)? Write { get; set; }

    /// <summary>
    /// For ProofObligation: the source proof ID from §PROOF{id}.
    /// Used by CSharpEmitter to match obligations to AST nodes.
    /// </summary>
    public string? SourceProofId { get; internal set; }

    public Obligation(
        string id,
        ObligationKind kind,
        string functionId,
        string description,
        ExpressionNode condition,
        TextSpan span)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        FunctionId = functionId ?? throw new ArgumentNullException(nameof(functionId));
        Description = description ?? throw new ArgumentNullException(nameof(description));
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        Span = span;
        Kind = kind;
        Status = ObligationStatus.Pending;
    }
}

/// <summary>
/// Summary of obligation verification results.
/// </summary>
public sealed record ObligationSummary(
    int Total,
    int Discharged,
    int Failed,
    int Timeout,
    int Boundary,
    int Pending,
    int Unsupported);

/// <summary>
/// Tracks all obligations for a compilation unit.
/// </summary>
public sealed class ObligationTracker
{
    private readonly List<Obligation> _obligations = new();
    private int _nextId;

    public IReadOnlyList<Obligation> Obligations => _obligations;

    public Obligation Add(
        ObligationKind kind,
        string functionId,
        string description,
        ExpressionNode condition,
        TextSpan span)
    {
        var id = $"obl_{_nextId++}";
        var obligation = new Obligation(id, kind, functionId, description, condition, span);
        _obligations.Add(obligation);
        return obligation;
    }

    public IReadOnlyList<Obligation> GetByFunction(string functionId)
        => _obligations.Where(o => o.FunctionId == functionId).ToList();

    public IReadOnlyList<Obligation> GetFailed()
        => _obligations.Where(o => o.Status == ObligationStatus.Failed).ToList();

    public IReadOnlyList<Obligation> GetByStatus(ObligationStatus status)
        => _obligations.Where(o => o.Status == status).ToList();

    public ObligationSummary GetSummary()
        => new(
            Total: _obligations.Count,
            Discharged: _obligations.Count(o => o.Status == ObligationStatus.Discharged),
            Failed: _obligations.Count(o => o.Status == ObligationStatus.Failed),
            Timeout: _obligations.Count(o => o.Status == ObligationStatus.Timeout),
            Boundary: _obligations.Count(o => o.Status == ObligationStatus.Boundary),
            Pending: _obligations.Count(o => o.Status == ObligationStatus.Pending),
            Unsupported: _obligations.Count(o => o.Status == ObligationStatus.Unsupported));
}
