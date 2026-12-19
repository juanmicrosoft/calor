using Calor.Compiler.Parsing;

namespace Calor.Compiler.Diagnostics;

/// <summary>
/// Diagnostic severity levels.
/// </summary>
public enum DiagnosticSeverity
{
    Error,
    Warning,
    Info
}

/// <summary>
/// Standard diagnostic codes for the Calor compiler.
/// </summary>
public static class DiagnosticCode
{
    // Lexer errors (Calor0001-0099)
    public const string UnexpectedCharacter = "Calor0001";
    public const string UnterminatedString = "Calor0002";
    public const string InvalidTypedLiteral = "Calor0003";
    public const string InvalidEscapeSequence = "Calor0004";
    public const string UnterminatedRawBlock = "Calor0005";
    public const string UnknownSectionMarker = "Calor0006";
    public const string InvalidSectionOperator = "Calor0007";
    public const string UnsignedNegativeLiteral = "Calor0010";
    public const string InterpolatedUtf8Literal = "Calor0011";
    public const string SignedIntegerLiteralOverflow = "Calor0012";
    public const string InvalidRawFrame = "Calor0013";

    /// <summary>
    /// Warning: leading whitespace uses tab characters. Calor indentation is
    /// canonically 2 spaces per level; tabs are tolerated (each counts as one
    /// column) but easily produce dedent mismatches when later lines use
    /// spaces. Reported once per file with a machine-applicable fix that
    /// rewrites every tab-indented line (tab → 2 spaces).
    /// </summary>
    public const string TabIndentation = "Calor0008";

    /// <summary>
    /// Warning: a new indentation level is not exactly 2 spaces deeper than
    /// its parent (e.g. 3- or 4-space steps). The file may still parse —
    /// indentation is stack-relative — but non-standard widths are the top
    /// source of agent authoring thrash. Carries a machine-applicable fix
    /// that re-indents the line to the canonical 2-spaces-per-level column.
    /// </summary>
    public const string NonStandardIndentWidth = "Calor0009";

    // Phase 3 lexer errors (RFC §4.1)
    public const string MixedIndentation = "Calor0099";

    // Parser errors (Calor0100-0199)
    public const string UnexpectedToken = "Calor0100";
    public const string MissingRequiredAttribute = "Calor0102";
    public const string ExpectedKeyword = "Calor0103";
    public const string ExpectedExpression = "Calor0104";
    public const string ExpectedClosingTag = "Calor0105";
    public const string InvalidOperator = "Calor0106";
    public const string InvalidModifier = "Calor0107";

    // Parser validation errors (Calor0110-0119)
    public const string OperatorArgumentCount = "Calor0110";
    public const string InvalidComparisonMode = "Calor0111";
    public const string InvalidCharLiteral = "Calor0112";
    public const string ExpectedTypeName = "Calor0113";
    public const string InvalidLispExpression = "Calor0114";
    public const string TypeParameterNotFound = "Calor0115";

    /// <summary>
    /// Error: A <c>§F</c>/<c>§AF</c> function header carries four positional
    /// fields (<c>{id:name:type:vis}</c>) where the third is a return type and
    /// the fourth a visibility. Function headers take at most
    /// <c>{id:name:visibility}</c>; the return type belongs in the signature
    /// (<c>(...) -&gt; type</c>). Left unflagged, the extra field is silently
    /// dropped — the parser reads the type as the visibility and discards the
    /// real visibility — emitting a void method (e.g. <c>void Add() { return 0; }</c>,
    /// CS0127). Only <c>§F</c>/<c>§AF</c> are affected; <c>§MT</c>/<c>§AMT</c>
    /// legitimately take a fourth modifier field.
    /// </summary>
    public const string MalformedFunctionHeader = "Calor0116";

    /// <summary>
    /// Error: a <c>§EI</c>/<c>§EL</c> clause appears where a statement was
    /// expected — its indentation does not align with any open <c>§IF</c>.
    /// The most common agent mistake is dedenting the clause too far (past
    /// the <c>§IF</c> column) so the if-chain closes before the clause is
    /// seen. Carries a machine-applicable fix that re-indents the clause to
    /// the column of the nearest preceding <c>§IF</c>.
    /// </summary>
    public const string MisalignedElseClause = "Calor0117";
    public const string ExpressionNestingTooDeep = "Calor0118";
    public const string InvalidTypeParameterVariance = "Calor0119";
    public const string InvalidDefaultConstraintOwner = "Calor0120";

    /// <summary>
    /// Warning (#1574): a bare binding (<c>§B{~n:i32}</c> with nothing after its header on
    /// that line) takes an expression that starts on a later line at the binding's own
    /// indent as its initializer. The meaning is unchanged; the warning makes that reading
    /// visible, because the next line usually looks like a separate statement.
    /// </summary>
    public const string BareBindingNextLineInitializer = "Calor0121";

    /// <summary>
    /// Error (#1607): a declaration's visibility slot holds a word that is not a
    /// visibility (a typo such as <c>:bogus</c>, or a modifier in the wrong slot).
    /// It used to compile silently as <c>private</c>. The message lists the valid
    /// words: <c>pub</c>/<c>public</c>, <c>int</c>/<c>internal</c>,
    /// <c>prot</c>/<c>pro</c>/<c>protected</c>, <c>priv</c>/<c>pri</c>/<c>private</c>,
    /// <c>prot-int</c>/<c>protected-internal</c>, <c>priv-prot</c>/<c>private-protected</c>.
    /// </summary>
    public const string UnknownVisibility = "Calor0122";

    /// <summary>
    /// Error (#1635): a two-field immutable binding header <c>§B{W:t}</c> whose first
    /// field names a type and whose second field does not. A two-field header is read
    /// name-first unless the first field is a recognizable type spelling, so this header
    /// declared a variable named <c>W</c> of type <c>t</c>, silently swapping the two.
    /// Write the name first (<c>§B{t:W}</c>).
    /// </summary>
    public const string TypeFirstBindingHeader = "Calor0123";

    public const string MissingBoundaryEffectRow = "Calor0124";
    public const string NonPublicEffectRow = "Calor0125";

    /// <summary>
    /// Error (0.32 window, #1784, #1803): <c>decreases</c> is used as an unescaped identifier.
    /// The word is reserved for the termination clause (#1888); <c>@decreases</c> stays an
    /// identifier.
    /// </summary>
    public const string ReservedWordDecreases = "Calor0126";

    /// <summary>
    /// Error (0.32 window, #1794 option 2, #1803): a retired brace group. Class A: an
    /// <c>in{...}</c> or <c>out{...}</c> section line, a braced <c>where{...}</c>, or a group after
    /// <c>invariant</c>. Class C: an empty group after <c>if</c> or <c>match</c>, or a group after a
    /// block end. The message names the replacement.
    /// </summary>
    public const string RetiredBraceGroup = "Calor0127";

    // Call-elision diagnostics (Calor0150-0159) — RFC v0.6 call-closer-elision

    /// <summary>
    /// Error: A closer-less <c>§C{target}</c> call expression consumed one
    /// inline primary expression as its argument and then encountered a
    /// second expression-start token on the same call. The form
    /// <c>§C{f} a b</c> is ambiguous: <c>b</c> might be a second positional
    /// argument (needs <c>§A</c>) or an unrelated token. Use the explicit
    /// form <c>§C{f} §A a §A b §/C</c>. Per RFC v0.6 call-closer-elision §3.2
    /// case B.
    /// </summary>
    public const string AmbiguousCallContinuation = "Calor0150";

    // Semantic errors (Calor0200-0299)
    public const string UndefinedReference = "Calor0200";
    public const string DuplicateDefinition = "Calor0201";
    public const string TypeMismatch = "Calor0202";
    public const string InvalidReference = "Calor0203";

    /// <summary>
    /// Error: Extension method must have a parameter of the extended type.
    /// </summary>
    public const string MissingExtensionSelf = "Calor0204";

    /// <summary>
    /// Error: a value-returning <c>§R expr</c> appears in the body of an owner
    /// that returns no value — a <c>void</c>/<c>Task</c> function or method, an
    /// iterator (its body yields), a constructor, a property/indexer setter or
    /// init accessor, or an event add/remove accessor. The generated C# would
    /// fail to compile (CS0127 "since it returns void" / CS1622 for iterators).
    /// The fix is either to declare a return type (<c>§O{type}</c> / a 3-field
    /// header return type) or to drop the value and use a bare <c>§R</c>.
    /// </summary>
    public const string ReturnValueInVoidOwner = "Calor0205";

    /// <summary>
    /// Error: two internal callables declare the same name, generic arity,
    /// parameter modifiers, and exact parameter types.
    /// </summary>
    public const string DuplicateFunctionSignature = "Calor0206";

    /// <summary>
    /// Error: more than one internal overload is applicable to a call.
    /// </summary>
    public const string AmbiguousOverload = "Calor0207";

    /// <summary>
    /// Error: an internal callable name is known, but none of its overloads
    /// matches the call's generic arity, argument arity, modifiers, and types.
    /// </summary>
    public const string NoMatchingOverload = "Calor0208";

    /// <summary>
    /// Error: a yield appears in a context that C# cannot lower as an iterator,
    /// such as a lambda, constructor, async callable, catch/finally region, or
    /// unsafe suspension point.
    /// </summary>
    public const string IllegalYield = "Calor0209";

    /// <summary>
    /// Error: <c>§YIELD</c> has no value. Calor rejects this form; use
    /// <c>§YBRK</c> for <c>yield break</c>.
    /// </summary>
    public const string YieldRequiresValue = "Calor0210";

    /// <summary>Error (0.25 F3, #847): a local function (nested <c>§F</c>) misplaced or
    /// with effects, contracts, rows, generics, refinement types, yields or §PROOF.</summary>
    public const string UnsupportedLocalFunction = "Calor0211";

    /// <summary>
    /// Error (#943, D1 RO-LV-2 / RO-DECL-2): a <c>§A{ref}</c>, <c>§A{out}</c> or
    /// <c>§A{in}</c> operand that C# cannot pass by reference (a literal, computed
    /// expression, call result, property, indexer, <c>this</c>, a readonly field
    /// outside its constructor, or an <c>in</c> parameter passed as ref/out), or a
    /// <c>_</c> discard that C# would bind to a declared <c>_</c>. Reported by the
    /// binder before C# generation. (Calor0211 is #847's UnsupportedLocalFunction.)
    /// </summary>
    public const string InvalidByReferenceOperand = "Calor0212";

    /// <summary>
    /// Error (#1550, D1 RO-LV-1): a write to a local Calor declares read-only — an immutable
    /// <c>§B</c> binding or a <c>§L</c> loop variable. Every write form is refused: <c>§ASSIGN</c>,
    /// compound assignment, increment/decrement, a <c>§A{ref}</c>/<c>§A{out}</c> argument, and a
    /// mutable rebind (<c>§B{~i}</c>) of a loop variable. These used to compile silently because
    /// the generated C# local is not readonly. Declare the binding mutable (<c>§B{~x}</c>).
    /// </summary>
    public const string WriteToReadOnlyLocal = "Calor0213";

    // Bind inference diagnostics (Calor0250-0260) — RFC v0.6 bind-inference-formalization

    /// <summary>
    /// Error: <c>§B{name}</c> requires either a <c>:type</c> annotation or
    /// an initializer expression. Previously the binder silently defaulted
    /// to <c>INT</c> in this case; that was a latent bug because misuse
    /// produced wrong-typed code with no diagnostic.
    /// </summary>
    public const string BindRequiresTypeOrInitializer = "Calor0250";

    /// <summary>
    /// Error: <c>§B{name} none</c> / <c>§B{name} null</c> cannot infer a
    /// type — the right-hand side carries no concrete element type. The
    /// fix is to give the binding an explicit option type, e.g.
    /// <c>§B{name:Option&lt;T&gt;} none</c>.
    /// Default-on since v0.6.3; disable with <c>--no-strict-bind-inference</c>.
    /// See RFC v0.6 bind-inference-formalization §3.2 / §6.
    /// </summary>
    public const string BindCannotInferNullLiteral = "Calor0251";

    /// <summary>
    /// Error: <c>§B{name} §C{Foo.bar}</c> cannot infer a type when
    /// <c>Foo.bar</c> returns a generic with an unresolved type
    /// parameter (e.g. <c>Vec&lt;T&gt;.empty</c>). The fix is to give
    /// the binding an explicit type argument.
    /// Default-on since v0.6.3; disable with <c>--no-strict-bind-inference</c>.
    /// See RFC v0.6 bind-inference-formalization §3.2 / §6.
    /// </summary>
    public const string BindCannotInferGenericReturn = "Calor0252";

    /// <summary>
    /// Error: <c>§B{name} (+ INT:0 FLOAT:0.0)</c> — the initializer mixes
    /// numeric types and widening could pick more than one bound type.
    /// The fix is to give the binding an explicit numeric annotation
    /// (<c>:i32</c>, <c>:f64</c>, …).
    /// Default-on since v0.6.3; disable with <c>--no-strict-bind-inference</c>.
    /// See RFC v0.6 bind-inference-formalization §3.2 / §6.
    /// </summary>
    public const string BindAmbiguousNumeric = "Calor0253";

    /// <summary>
    /// Error: <c>§B{name:List&lt;T&gt;} …</c> whose initializer is an array
    /// (<c>[T]</c>) — e.g. <c>§B{lines:List&lt;str&gt;} §C{File.ReadAllLines}</c>.
    /// An array is not implicitly convertible to a concrete generic collection in
    /// C# (CS0029), so the emitted code would fail <c>dotnet build</c>. The fix is
    /// the array form <c>[T]</c>, or an explicit wrap. This is the E1a trap caught
    /// at the language level (#722; the docs-level guard is <see cref="DocDriftArrayBindingTrap"/>).
    /// </summary>
    public const string BindArrayToConcreteCollection = "Calor0254";

    /// <summary>
    /// Error: a <c>§B</c> binding reuses the name of a local, parameter, or loop
    /// variable already in an enclosing scope — e.g. an inner-block <c>§B{x}</c>
    /// when an outer <c>§B{x}</c>, a parameter <c>x</c>, or a loop variable <c>x</c>
    /// is in scope. C# forbids a nested local shadowing an enclosing
    /// local/parameter (CS0136), so the emitted code would fail <c>dotnet build</c>.
    /// A mutable rebind (reassignment) and shadowing a <em>field</em> are allowed,
    /// as in C#. The fix is to rename the inner binding (#727).
    /// </summary>
    public const string BindShadowsEnclosingScope = "Calor0255";

    /// <summary>
    /// Error: a mutable <c>§B{~x:T2}</c> rebind re-annotates a variable declared with a
    /// different type <c>T1</c> — e.g. <c>§B{~x:i32} 0</c> then <c>§B{~x:str} "hi"</c>.
    /// A mutable rebind is a reassignment; the emitter emits <c>x = value</c> against the
    /// original type <c>T1</c>, so a mismatched value fails to compile (CS0029/CS0266).
    /// The variable's type is fixed at its first declaration — rename, or keep the type.
    /// (#733)
    /// </summary>
    public const string BindRebindTypeMismatch = "Calor0256";

    /// <summary>
    /// Error: a mutable <c>§B{~x}</c> rebinds a <c>§EACH</c>/<c>§EACHKV</c> iteration
    /// variable — e.g. <c>§EACH{e1:x} arr</c> then <c>§B{~x} "y"</c>. A foreach iteration
    /// variable is read-only in C#: the emitter would emit <c>x = "y"</c> (CS1656 — cannot
    /// assign to an iteration variable), and a re-declaration would shadow it (CS0136), so
    /// there is no valid emission. Rename the binding, or copy into a new variable. (#738)
    /// </summary>
    public const string BindReassignsIterationVariable = "Calor0257";

    /// <summary>
    /// Error: two <c>§B</c> declarations reuse the same name in the <em>same</em> scope —
    /// e.g. <c>§B{x:i32} 1</c> then <c>§B{x:i32} 2</c>. The emitter would emit
    /// <c>int x = 1; int x = 2;</c> (CS0128 — a local named 'x' is already defined). Rename
    /// the second binding, or make it a mutable rebind (<c>§B{~x}</c>) if a reassignment was
    /// intended. Distinct from <c>Calor0255</c> (shadowing an <em>enclosing</em> scope,
    /// CS0136). (#731)
    /// </summary>
    public const string BindDuplicateInScope = "Calor0258";

    /// <summary>
    /// Info: an accepted expression has no structural binder yet and is treated as opaque.
    /// </summary>
    public const string AnalysisIncomplete = "Calor0259";

    /// <summary>
    /// Error: a mutable rebind targets a symbol that was not declared mutable.
    /// (Other writes to an immutable binding or loop variable are Calor0213.)
    /// </summary>
    public const string BindReassignsImmutable = "Calor0260";

    /// <summary>
    /// Error: an instance field or property is accessed by a bare reference from a static member.
    /// </summary>
    public const string InstanceMemberInStaticContext = "Calor0261";

    /// <summary>
    /// Error: the workspace inheritance graph contains a direct or indirect cycle.
    /// </summary>
    public const string InheritanceCycle = "Calor0262";

    /// <summary>
    /// Info (S4) / Warning (S6) / Error (§3.5): a type or signature the compiler
    /// could not resolve, reported so the author knows a claim was declined
    /// rather than made. In every case the result is carried as
    /// <c>UnresolvedBoundType</c> so downstream analyses treat it as
    /// "do not claim". Two producers today, with different message shapes:
    ///
    /// <list type="number">
    /// <item><b>Signature (v0.14 §D6/F-4)</b> — the metadata binder could not
    /// resolve a .NET call site against real metadata. Message names the
    /// receiver-type display, method name, and argument count.</item>
    /// <item><b>Receiver (v0.15 E1 slice 2a)</b> — the binder could not
    /// determine the type of a call's receiver. Message names the receiver as
    /// written and why. Reported only for the shapes an author can act on: an
    /// inferred local the binder could not type, and a declared type string it
    /// cannot resolve. Member chains and converter-synthesized temporaries are
    /// still <i>marked</i> unresolved but are not reported, because the advice
    /// would be unactionable — <c>Binder.ShouldReportUnresolvedReceiver</c>, and
    /// the volume ledger at
    /// <c>bench/phase0-agent-native/calor0270-corpus-ledger.json</c>.</item>
    /// </list>
    ///
    /// <para>One code covers both because they are one fact to the author —
    /// "the compiler does not know this type, so it is not claiming anything
    /// about it" — and consumers act on them identically. If a future producer
    /// needs different consumer handling, allocate a distinct code rather than
    /// stretching this contract further.</para>
    /// See docs/plans/v0.14-metadata-binding-scoping.md §D6 / F-4.
    /// </summary>
    public const string SignatureUnresolved = "Calor0270";

    /// <summary>
    /// Info: the v0.14 metadata binder resolved a .NET call site but the
    /// target's nullable annotation is <c>Oblivious</c> (either from an
    /// unannotated reference assembly or a TPA/runtime-assembly mismatch).
    /// Feeds the §3.2 "explicit boundary adapter" rule — callers that need
    /// a non-null claim must adapt at the interop boundary.
    /// See docs/plans/v0.14-metadata-binding-scoping.md §D6 / F-4.
    /// </summary>
    public const string SignatureResolvedNullableOblivious = "Calor0271";

    /// <summary>
    /// Severity is <see cref="DiagnosticSeverity.Error"/> when
    /// <see cref="SemanticsVersion.Major"/> is >= 2 (v0.14 §S5; current default
    /// post task #14 bump) and <see cref="DiagnosticSeverity.Info"/> otherwise.
    /// A <c>§B{x:string}</c> binding was initialized with a value whose
    /// nullability annotation is Annotated (declared possibly-null) or
    /// Oblivious (unannotated third-party surface, treated conservatively as
    /// possibly-null per D3). The Calor <c>string</c> type is non-nullable
    /// by contract; either change the target to <c>?string</c> or adapt the
    /// interop boundary. #875 D3 is the canonical repro:
    /// <c>§B{bad:string} §C{Environment.GetEnvironmentVariable} ...</c>.
    /// See docs/plans/v0.14-nullability-enforcement-scoping.md §S3 / D2.
    /// </summary>
    public const string NullableToNonNullableBinding = "Calor0272";

    /// <summary>
    /// Severity is <see cref="DiagnosticSeverity.Error"/> when
    /// <see cref="SemanticsVersion.Major"/> is >= 2 (v0.14 §S5; current default
    /// post task #14 bump) and <see cref="DiagnosticSeverity.Info"/> otherwise.
    /// A function declared with a non-nullable <c>string</c> return type
    /// returned a value whose nullability annotation is Annotated (declared
    /// possibly-null) or Oblivious (unannotated third-party surface, treated
    /// conservatively as possibly-null per D3). Either change the return
    /// type to <c>?string</c> or add an explicit non-null check at the
    /// interop boundary. Reuses the same <see cref="NullabilityChecker"/>
    /// predicate as <see cref="NullableToNonNullableBinding"/> (Calor0272);
    /// only scalar STRING return types are in-scope for S3 (per D6).
    /// See docs/plans/v0.14-nullability-enforcement-scoping.md §S4 / D2.
    /// </summary>
    public const string NullableReturnFromNonNullable = "Calor0273";

    /// <summary>
    /// Severity is <see cref="DiagnosticSeverity.Error"/> when
    /// <see cref="SemanticsVersion.Major"/> is >= 2 (v0.14 §S5; current default
    /// post task #14 bump) and <see cref="DiagnosticSeverity.Info"/> otherwise.
    /// A BCL-shaped call site passed an argument whose value may be null
    /// (annotation Annotated or Oblivious) into a callee parameter declared
    /// non-nullable <c>:string</c>. Scoped to scalar STRING parameters
    /// per D6 — non-string parameters do not fire. Mirrors the pattern
    /// of <see cref="NullableToNonNullableBinding"/> at the call-site
    /// boundary. Fix: change the parameter type to <c>?string</c> or add
    /// an explicit non-null check at the interop boundary.
    /// See docs/plans/v0.14-nullability-enforcement-scoping.md §S4 / D2.
    /// </summary>
    public const string NullableArgumentToNonNullableParameter = "Calor0274";

    /// <summary>A supported reference and a runtime Option value have incompatible representations.</summary>
    public const string ReferenceOptionMismatch = "Calor0275";

    // Contract errors (Calor0300-0399)
    public const string InvalidPrecondition = "Calor0300";
    public const string InvalidPostcondition = "Calor0301";
    public const string ContractViolation = "Calor0302";

    /// <summary>
    /// Warning (0.32 window, #1784): a module-level <c>invariant</c> is parsed and emitted
    /// as a C# comment, and nothing checks it. Reported on every use.
    /// </summary>
    public const string ModuleInvariantUnchecked = "Calor0303";

    /// <summary>
    /// Error (0.32 window, #1784, #1803): inside a <c>=&gt;</c> postcondition, a bare call to
    /// <c>old</c> that binds to no function, method, parameter or local. From #1890,
    /// <c>old(e)</c> there means the value of <c>e</c> on entry.
    /// </summary>
    public const string UnboundOldInPostcondition = "Calor0304";

    // Quantifier diagnostics (Calor0320-0329)
    /// <summary>
    /// Error: Quantifier has no bound variables.
    /// </summary>
    public const string QuantifierNoBoundVars = "Calor0320";

    /// <summary>
    /// Warning: Quantifier over infinite range cannot be checked at runtime.
    /// </summary>
    public const string QuantifierInfiniteRange = "Calor0321";

    /// <summary>
    /// Error: Bound variable shadows an outer variable.
    /// </summary>
    public const string QuantifierVariableShadowing = "Calor0322";

    /// <summary>
    /// Info: Quantifier is static-only (Z3 verification, no runtime check).
    /// </summary>
    public const string QuantifierStaticOnly = "Calor0323";

    /// <summary>
    /// Warning: Quantifier variable has non-integer type, which may not support finite range iteration.
    /// </summary>
    public const string QuantifierNonIntegerType = "Calor0324";

    /// <summary>
    /// Info: Nested or multi-variable quantifier may result in O(n^k) runtime complexity.
    /// </summary>
    public const string QuantifierNestedComplexity = "Calor0325";

    /// <summary>Error: Finite-domain discovery cannot preserve runtime evaluation semantics.</summary>
    public const string QuantifierRuntimeLoweringUnsupported = "Calor0326";

    // Effect errors (Calor0400-0499)
    public const string UndeclaredEffect = "Calor0400";
    public const string UnusedEffectDeclaration = "Calor0401";
    public const string EffectMismatch = "Calor0402";
    public const string UnknownEffectCode = "Calor0403";

    /// <summary>
    /// An effect variable was declared or used where the effect-row scope rules
    /// forbid it, or an <c>eff</c> binder was named after a live effect code.
    /// See docs/design/effect-rows-in-the-type-system.md §7.2(c) and §7.3.
    /// </summary>
    public const string EffectVariableScope = "Calor0404";

    /// <summary>
    /// A <c>§E{…}</c> effect row appears where a row cannot be attached: on its own
    /// line at a position with no declaration-level <c>§E</c> arm to fall through to.
    /// See docs/design/effect-rows-in-the-type-system.md §3.1.
    /// </summary>
    public const string EffectRowMisplaced = "Calor0405";

    public const string MissingCallableEffectRow = "Calor0407";

    /// <summary>
    /// Error: effect inference stopped at an iteration cap before the computed
    /// effect sets had stopped changing, so the effects it reports for the named
    /// function(s) may be incomplete and any Calor0410 it did NOT report cannot be
    /// trusted. Emitted at both capped sites of <c>EffectEnforcementPass</c> — the
    /// SCC fixpoint (<c>ProcessScc</c>, default cap
    /// <see cref="Effects.EffectEnforcementPass.DefaultSccFixpointIterationCap"/>)
    /// and the instantiated-charge worklist
    /// (<c>PropagateInstantiatedCharges</c>, default cap
    /// <see cref="Effects.EffectEnforcementPass.DefaultInstantiatedChargeIterationCap"/>)
    /// — at the declaration span of the function being processed when the cap
    /// fired. The message names the site, the cap, and the functions involved.
    /// An error under every policy: a stopped inference is not "we cannot tell"
    /// about one value (Calor0425), it is a claim the compiler cannot stand
    /// behind, so no flag waives it. v0.16 W5 (gate 11); until 0.16 the SCC site
    /// reported the mis-banded Calor0600 and the worklist site was silent.
    /// </summary>
    public const string EffectInferenceDidNotConverge = "Calor0406";

    // Effect enforcement (Calor0410-0429)
    public const string ForbiddenEffect = "Calor0410";
    public const string UnknownExternalCall = "Calor0411";
    public const string MissingSpecificEffect = "Calor0412";
    public const string AmbiguousStub = "Calor0413";
    public const string ILResolvedEffect = "Calor0414";
    public const string ILAnalysisFallback = "Calor0415";
    public const string ILAnalysisBudgetExhausted = "Calor0416";

    /// <summary>
    /// Warning: Public Calor function has no §E effect declaration. Cross-module callers cannot verify effect safety.
    /// </summary>
    public const string UndeclaredPublicFunction = "Calor0417";

    /// <summary>
    /// Error: a value whose type is PROVABLY not a function type (<c>i32</c>,
    /// <c>str</c>, an array …) is invoked as a call, so there is no effect row to
    /// charge. Never demoted by any policy — this is "we know it is wrong", not
    /// "we cannot tell" (design-doc §4.5).
    ///
    /// <para><b>v0.15 E4 — retained for that residual only.</b> Until E4 this code
    /// rejected EVERY invocation of a function-typed value ("function-typed values
    /// carry no effect contract"). They carry one now: the value's effect row —
    /// the <c>§E{…}</c> on the declaration that put it in scope, which is the node
    /// <c>FunctionBoundType.Row</c> is built from (the bound projection itself has
    /// no production reader in 0.15; design-doc §13.5 E4) — is charged to the
    /// invoking function like a callee's declared <c>§E</c>: <c>Concrete</c> is charged silently,
    /// <c>Assumed</c> is charged and reported once as Calor0425, and
    /// <c>Unknown</c> is Calor0425 at the invocation plus the fail-closed Unknown
    /// charge (§10.1, roadmap §4.2 E4). A function-typed value never reaches this
    /// code again; <c>StrictnessBatchTests.Invocation_ProvablyNonFunctionValue_*</c>
    /// and <c>DiagnosticCodeTests.Calor0418_IsRetainedForTheProvablyNonFunctionResidual</c>
    /// pin the decision.</para>
    /// </summary>
    public const string DelegateInvocation = "Calor0418";

    /// <summary>
    /// Warning (error under --strict-effects): the effects of a function are assumed,
    /// not verified — it contains C# interop content, an unrecognized construct, or
    /// calls a function whose effects are assumed. The assumption propagates to
    /// callers through the SCC pass instead of feeding silently-pure summaries
    /// into the enforced tier.
    /// </summary>
    public const string AssumedEffects = "Calor0419";

    /// <summary>
    /// Error: an override declares effects not covered by the base method's declared
    /// effect set (behavioral-subtyping rule: override §E ⊆ base §E). Broader
    /// override effects would launder through dynamic dispatch.
    /// </summary>
    public const string OverrideEffectVariance = "Calor0420";

    /// <summary>
    /// Error: an interface implementation declares effects not covered by the
    /// interface method's declared effect set (implementation §E ⊆ interface §E).
    /// Interface dispatch launders effects identically to overrides.
    /// </summary>
    public const string InterfaceEffectVariance = "Calor0421";

    /// <summary>
    /// Error: a constructor body, or a type's implicit static initialization, has effects
    /// beyond intrinsic initialization (mut, alloc) and declares no row for them. Since
    /// 0.30 a constructor may declare an own row, and a type its static-initialization row
    /// as a header clause.
    /// </summary>
    public const string ConstructorEffectContractUnavailable = "Calor0422";

    /// <summary>
    /// v0.15 E3 slice a — Error: an effect ROW does not fit its destination at one
    /// of the compatibility sites of
    /// docs/design/effect-rows-in-the-type-system.md §6.2 (assignment, argument,
    /// return, rank-1 instantiation). <c>EffectRow.Fits</c> answered
    /// <c>DoesNotFit</c>.
    ///
    /// <para><b>Never waived, at any site, by any flag</b> (§4.5).
    /// <c>--permissive-effects</c> waives "we cannot tell" (Calor0425), not "we
    /// know it is wrong". Sites 4 and 5 — override and interface implementation —
    /// keep their own codes (Calor0420/0421) on top of the same relation, so gate
    /// 1 can observe each laundering class independently (§6.3).</para>
    /// </summary>
    public const string EffectRowMismatch = "Calor0424";

    /// <summary>
    /// v0.15 E3 slice a — Warning (Error under <c>--strict-effects</c>, suppressed
    /// under <c>--permissive-effects</c>): an effect row at a compatibility site is
    /// Unknown on one or both sides, or fits only under an assumption, so
    /// compatibility cannot be decided. <c>EffectRow.Fits</c> answered
    /// <c>CannotTell</c>, or answered <c>Fits</c> while carrying assumption
    /// reasons (§4.3/§4.4 — one Calor0425 per hop, so an assumption cannot be
    /// laundered away by one more assignment).
    ///
    /// <para>This is the one job <c>--permissive-effects</c> keeps in 0.15: a
    /// waiver for <i>we do not know</i> is honest; a waiver for <i>we know it is
    /// wrong</i> is not.</para>
    /// </summary>
    public const string EffectRowUnknown = "Calor0425";

    /// <summary>
    /// Error: a custom property, indexer or event accessor body has effects beyond
    /// intrinsic accessor mutation/allocation and declares no row for them. Since 0.30 a
    /// property or indexer accessor may declare an own row; event accessors still cannot.
    /// </summary>
    public const string AccessorEffectContractUnavailable = "Calor0423";

    // Pattern matching errors (Calor0500-0599)
    public const string NonExhaustiveMatch = "Calor0500";
    public const string UnreachablePattern = "Calor0501";
    public const string DuplicatePattern = "Calor0502";
    public const string InvalidPatternForType = "Calor0503";

    // API strictness errors (Calor0600-0699)
    public const string BreakingChangeWithoutMarker = "Calor0600";
    public const string MissingDocComment = "Calor0601";
    public const string PublicApiChanged = "Calor0602";

    // Semantics version (Calor0700-0799)
    /// <summary>
    /// Warning: Module declares a newer semantics version than the compiler supports.
    /// The code may use features not available in this compiler version.
    /// </summary>
    public const string SemanticsVersionMismatch = "Calor0700";

    /// <summary>
    /// Error: Module declares an incompatible semantics version (major version mismatch).
    /// The code cannot be compiled with this compiler version. Fires in both directions:
    /// a declared major newer than <see cref="SemanticsVersion.Major"/> (the compiler is
    /// too old) and a declared major older than it (the file was written for retired
    /// semantics and must be migrated — roadmap §3.3 decision 1 / #1084: fail-closed,
    /// never silently reinterpreted).
    /// </summary>
    public const string SemanticsVersionIncompatible = "Calor0701";

    /// <summary>
    /// Error: The <c>§SEMVER</c> directive is malformed (not exactly
    /// <c>MAJOR.MINOR.PATCH</c>, bracket form, missing or unterminated braces)
    /// or declared more than once in a module. Not to be confused with the
    /// pre-#702 meaning of "Calor0702" (postcondition may be violated), which
    /// was renumbered to <see cref="PostconditionMayBeViolated"/> (Calor0712);
    /// this code was free from #702 until it was allocated here (#1087).
    /// </summary>
    public const string SemanticsVersionInvalidDeclaration = "Calor0702";

    // Edition marker (Calor0706-0709). Calor0703-0705 stay unused: they meant
    // verification results before #702 renumbered those to Calor0713-0715.

    /// <summary>
    /// Error: The module's <c>edition</c> marker names a well-formed edition that
    /// this compiler does not know. No C# is generated.
    /// </summary>
    public const string EditionUnknown = "Calor0706";

    /// <summary>
    /// Error: The <c>edition</c> marker is malformed: no edition name, a name that is
    /// not a plain integer literal, an opt-in that is not a lowercase identifier, or
    /// a marker after the module's first member declaration.
    /// </summary>
    public const string EditionInvalidDeclaration = "Calor0707";

    /// <summary>Error: The <c>edition</c> marker is declared more than once in a module.</summary>
    public const string EditionDuplicateDeclaration = "Calor0708";

    /// <summary>Error: An opt-in name on the <c>edition</c> marker is unknown or repeated.</summary>
    public const string EditionOptInInvalid = "Calor0709";

    // Contract verification results (Calor0710-0719 reserved; 0710-0719 assigned)
    // — emitted by Verification/ContractVerificationPass. This sub-band is disjoint
    // from the semantics-version codes above: prior to #702, the verification pass
    // reused Calor0700 (Z3 unavailable) and Calor0701 (precondition may be violated),
    // colliding with SemanticsVersionMismatch/Incompatible. All verification results
    // now live in 0710-0719 so no code number carries two meanings. Agents that
    // filtered on the old 0700-0705 numbers must switch to 0710-0719 (see CHANGELOG.md).

    /// <summary>
    /// Info: static contract verification was skipped because the Z3 SMT solver
    /// is not available. (Renumbered from Calor0700 in #702.)
    /// </summary>
    public const string Z3Unavailable = "Calor0710";

    /// <summary>
    /// Warning: Z3 disproved a precondition; a counterexample is reported.
    /// (Renumbered from Calor0701 in #702.)
    /// </summary>
    public const string PreconditionMayBeViolated = "Calor0711";

    /// <summary>
    /// Warning: Z3 disproved a postcondition; a counterexample is reported.
    /// (Renumbered from Calor0702 in #702.)
    /// </summary>
    public const string PostconditionMayBeViolated = "Calor0712";

    /// <summary>
    /// Info: a postcondition was statically proven; its runtime check is elided.
    /// (Renumbered from Calor0703 in #702.)
    /// </summary>
    public const string PostconditionProven = "Calor0713";

    /// <summary>
    /// Info: per-module contract verification summary (proven / unproven /
    /// potentially violated / unsupported counts). (Renumbered from Calor0704 in #702.)
    /// </summary>
    public const string VerificationSummary = "Calor0714";

    /// <summary>
    /// Info (verbose): verification cache statistics. (Renumbered from Calor0705 in #702.)
    /// </summary>
    public const string VerificationCacheStats = "Calor0715";

    /// <summary>
    /// Info: the solver returned an inconclusive verdict for a contract that was
    /// not a timeout (too complex, incomplete theory, or solver error). Loop plan
    /// D1.2: this outcome was previously silent — conflated into "unproven" with
    /// no diagnostic at all.
    /// </summary>
    public const string ContractVerificationInconclusive = "Calor0716";

    /// <summary>
    /// Info: contract verification hit the solver time budget before reaching a
    /// verdict. Loop plan D1.2: previously conflated with "too complex" into a
    /// silent "unproven".
    /// </summary>
    public const string ContractVerificationTimeout = "Calor0717";

    /// <summary>
    /// Info: a contract could not be translated to the solver (unsupported type
    /// or construct); the runtime check is kept. Loop plan D1.2: previously a
    /// silent fallback ("a blacklist by accident").
    /// </summary>
    public const string ContractVerificationUnsupported = "Calor0718";

    /// <summary>
    /// Warning: a contract holds vacuously — the function's precondition set is
    /// unsatisfiable, so no valid call exists and the "proof" says nothing about
    /// the body. Guarantees plan D-G1.3: a vacuous proof is loud and never elides
    /// the runtime check.
    /// </summary>
    public const string VacuousPrecondition = "Calor0719";

    // Contract verification results, continued (Calor0720-0729 sub-band; the
    // 0710-0719 sub-band is full). Guarantees plan WS-G2: the seven-status
    // vocabulary's two new statuses get their own codes.

    /// <summary>
    /// Info: a contract holds conditionally on a named assumption set
    /// (exceptional-path totality, callee summaries) that the solver did not
    /// discharge. Never treated as proven: the runtime check is kept and the
    /// assumptions are listed in the envelope payload (guarantees plan D-G2.1).
    /// </summary>
    public const string ContractVerificationAssumed = "Calor0720";

    /// <summary>
    /// Info: no solver was available to attempt a contract obligation (Z3
    /// missing or disabled) — distinct from the solver giving up (Calor0716).
    /// Guarantees plan D-G2.2 splits these; runtime check kept. RESERVED, not
    /// yet emitted as a standalone diagnostic: the no-solver compile path
    /// reports module-level Calor0710 and per-contract legacy Skipped results;
    /// the `unavailable` status meanwhile surfaces through envelope
    /// verification payloads (e.g. rehydrated legacy outcomes). This code goes
    /// live when a per-contract Unavailable producer exists.
    /// </summary>
    public const string ContractVerificationUnavailable = "Calor0721";
    public const string LoopEntryRefuted = "Calor0722";
    public const string LoopPreservationRefuted = "Calor0723";
    public const string LoopExitRefuted = "Calor0724";
    public const string LoopPhaseProven = "Calor0725";

    // ID errors (Calor0800-0899)
    /// <summary>
    /// Error: Declaration is missing a required ID.
    /// </summary>
    public const string Calor0800 = "Calor0800";

    /// <summary>
    /// Error: ID has an invalid format (not a valid ULID or test ID).
    /// </summary>
    public const string Calor0801 = "Calor0801";

    /// <summary>
    /// Error: ID prefix doesn't match the declaration kind.
    /// </summary>
    public const string Calor0802 = "Calor0802";

    /// <summary>
    /// Error: Duplicate ID detected across declarations.
    /// </summary>
    public const string Calor0803 = "Calor0803";

    /// <summary>
    /// Error: Test ID (e.g., f001) used in production code.
    /// </summary>
    public const string Calor0804 = "Calor0804";

    /// <summary>
    /// Error: ID churn detected (existing ID was modified).
    /// </summary>
    public const string Calor0805 = "Calor0805";

    /// <summary>
    /// Error: Declaration sidecar identity is unavailable or ambiguous.
    /// </summary>
    public const string DeclarationIdentityUnavailable = "Calor0806";

    // Contract inheritance (Calor0810-0814)

    /// <summary>
    /// Error: LSP violation - implementer has stronger precondition than interface.
    /// </summary>
    public const string StrongerPrecondition = "Calor0810";

    /// <summary>
    /// Error: LSP violation - implementer has weaker postcondition than interface.
    /// </summary>
    public const string WeakerPostcondition = "Calor0811";

    /// <summary>
    /// Info: Contracts inherited from interface.
    /// </summary>
    public const string InheritedContracts = "Calor0812";

    /// <summary>
    /// Warning: Interface method not implemented.
    /// </summary>
    public const string InterfaceMethodNotFound = "Calor0813";

    /// <summary>
    /// Info: Contract inheritance is valid.
    /// </summary>
    public const string ContractInheritanceValid = "Calor0814";

    // Contract inheritance Z3 proving (Calor0815-0819)

    /// <summary>
    /// Info: Contract implication proven by Z3 SMT solver.
    /// </summary>
    public const string ImplicationProvenByZ3 = "Calor0815";

    /// <summary>
    /// Warning: Contract implication could not be determined (Z3 timeout or complexity).
    /// </summary>
    public const string ImplicationUnknown = "Calor0816";

    /// <summary>
    /// Info: Z3 SMT solver is unavailable, using heuristic checking only.
    /// </summary>
    public const string Z3UnavailableForInheritance = "Calor0817";

    /// <summary>
    /// Error: Inherited postconditions cannot all be satisfied.
    /// </summary>
    public const string IncompatibleInheritedContracts = "Calor0818";

    /// <summary>
    /// Warning (#1413): a contract implication holds only under a named assumption —
    /// a contract that can throw (zero divisor, checked overflow) or a null the solver
    /// cannot represent — so it is Assumed, not proven, and nothing is claimed.
    /// </summary>
    public const string ImplicationAssumed = "Calor0819";

    /// <summary>
    /// Warning (Phase 2): two declarations in the compile unit produced
    /// the same compact ID. Indicates a generator collision and is
    /// surfaced as a hard error in the registry path.
    /// </summary>
    public const string CompactIdCollision = "Calor0822";

    /// <summary>
    /// Error (Phase 4d): a legacy structural closing tag (e.g.
    /// <c>§/F</c>, <c>§/CL</c>, <c>§/L</c>, <c>§/M</c>) is present in
    /// source. Closer form was removed in Phase 4d — indent form alone
    /// now terminates every structural block. Closers that still carry
    /// payload (<c>§/DO</c> condition, <c>§/PP</c> condition, <c>§/K</c>
    /// case delimiter) and inline expression closers (<c>§/C</c>,
    /// <c>§/T</c>, <c>§/NEW</c>, etc.) are NOT flagged.
    ///
    /// The fix is to delete the entire closer line; the body's indentation
    /// already marks where the block ends. The diagnostic carries a
    /// <see cref="SuggestedFix"/> that performs this deletion, so the LSP
    /// quick-fix and the <c>calor_check</c> MCP tool (<c>apply: true</c>)
    /// can heal the source automatically. (Note: <c>calor format</c> and
    /// <c>calor lint --fix</c> cannot — they parse first and abort on this
    /// very error.)
    /// </summary>
    public const string LegacyCloserForm = "Calor0830";

    // Contract simplification (Calor0330-0339)

    /// <summary>
    /// Info: Contract expression is a tautology (always true).
    /// </summary>
    public const string ContractTautology = "Calor0330";

    /// <summary>
    /// Warning: Contract expression is a contradiction (always false).
    /// </summary>
    public const string ContractContradiction = "Calor0331";

    /// <summary>
    /// Info: Contract expression was simplified.
    /// </summary>
    public const string ContractSimplified = "Calor0332";

    // Dataflow analysis (Calor0900-0919)

    /// <summary>
    /// Error/Warning: Variable is used before initialization.
    /// </summary>
    public const string UninitializedVariable = "Calor0900";

    /// <summary>
    /// Warning: Dead code detected (unreachable statement).
    /// </summary>
    public const string DeadCode = "Calor0901";

    /// <summary>
    /// Warning: Assignment to variable that is never read (dead store).
    /// </summary>
    public const string DeadStore = "Calor0902";

    /// <summary>
    /// Info: Variable is redefined without being used.
    /// </summary>
    public const string RedefinedWithoutUse = "Calor0903";

    // Bug pattern detection (Calor0920-0949)

    /// <summary>
    /// Error: Potential division by zero.
    /// </summary>
    public const string DivisionByZero = "Calor0920";

    /// <summary>
    /// Error: Potential array index out of bounds.
    /// </summary>
    public const string IndexOutOfBounds = "Calor0921";

    /// <summary>
    /// Error: Potential null/None dereference.
    /// </summary>
    public const string NullDereference = "Calor0922";

    /// <summary>
    /// Warning: Potential integer overflow.
    /// </summary>
    public const string IntegerOverflow = "Calor0923";

    /// <summary>
    /// Warning: Result of operation discarded (potential logic error).
    /// </summary>
    public const string DiscardedResult = "Calor0924";

    /// <summary>
    /// Error: Unwrap on Option/Result without prior check.
    /// </summary>
    public const string UnsafeUnwrap = "Calor0925";

    /// <summary>
    /// Warning: Division by parameter without precondition.
    /// </summary>
    public const string MissingPrecondition = "Calor0926";

    /// <summary>
    /// Warning: Potential off-by-one error in loop bounds with array access.
    /// </summary>
    public const string OffByOne = "Calor0927";

    /// <summary>
    /// Info: Contract inferred from function body analysis.
    /// </summary>
    public const string InferredContract = "Calor0928";

    /// <summary>
    /// Info: Typed bug-pattern analysis could not produce a complete verdict.
    /// </summary>
    public const string BugPatternAnalysisIncomplete = "Calor0929";

    // Class member analysis (Calor0930-0949)

    /// <summary>
    /// Warning: Analysis of a class member was skipped due to a known limitation.
    /// </summary>
    public const string AnalysisSkipped = "Calor0930";

    /// <summary>
    /// Info: An AST node type is not fully supported in analysis and is retained structurally.
    /// Deduplicated per NodeTypeName per file.
    /// </summary>
    public const string AnalysisUnsupportedNode = "Calor0931";

    /// <summary>
    /// Error: Internal compiler error during class member analysis.
    /// </summary>
    public const string AnalysisICE = "Calor0932";

    /// <summary>
    /// Info: Unverified division-by-zero hint.
    /// </summary>
    public const string DivisionByZeroHint = "Calor0940";

    /// <summary>
    /// Info: Unverified index-bounds hint.
    /// </summary>
    public const string IndexOutOfBoundsHint = "Calor0941";

    /// <summary>
    /// Info: Unverified null/option hint.
    /// </summary>
    public const string NullDereferenceHint = "Calor0942";

    /// <summary>
    /// Info: Unverified integer-overflow hint.
    /// </summary>
    public const string IntegerOverflowHint = "Calor0943";

    /// <summary>
    /// Info: Unverified off-by-one hint.
    /// </summary>
    public const string OffByOneHint = "Calor0944";

    // K-induction / loop analysis (Calor0950-0979)

    /// <summary>
    /// Info: Loop invariant successfully synthesized.
    /// </summary>
    public const string LoopInvariantSynthesized = "Calor0950";

    /// <summary>
    /// Warning: Loop invariant could not be synthesized.
    /// </summary>
    public const string LoopInvariantUnknown = "Calor0951";

    /// <summary>
    /// Error: Loop may not terminate (potential infinite loop).
    /// </summary>
    public const string PotentialInfiniteLoop = "Calor0952";

    /// <summary>
    /// Info: Loop bound proven by k-induction.
    /// </summary>
    public const string LoopBoundProven = "Calor0953";

    // Taint tracking / security (Calor0980-0999)

    /// <summary>
    /// Error: Tainted data flows to security-sensitive sink (e.g., SQL injection).
    /// </summary>
    public const string TaintedSink = "Calor0980";

    /// <summary>
    /// Warning: Potential SQL injection vulnerability.
    /// </summary>
    public const string SqlInjection = "Calor0981";

    /// <summary>
    /// Warning: Potential command injection vulnerability.
    /// </summary>
    public const string CommandInjection = "Calor0982";

    /// <summary>
    /// Warning: Potential path traversal vulnerability.
    /// </summary>
    public const string PathTraversal = "Calor0983";

    /// <summary>
    /// Warning: Potential cross-site scripting (XSS) vulnerability.
    /// </summary>
    public const string CrossSiteScripting = "Calor0984";

    /// <summary>
    /// Info: Taint source identified.
    /// </summary>
    public const string TaintSource = "Calor0985";

    /// <summary>
    /// Info: Sanitizer applied to tainted data.
    /// </summary>
    public const string TaintSanitized = "Calor0986";

    // Code generation validation (Calor1000-1009)

    /// <summary>
    /// Warning: Generated C# code contains syntax errors.
    /// </summary>
    public const string CodeGenSyntaxError = "Calor1000";

    /// <summary>
    /// Error: postcondition runtime checks cannot be emitted for a declaration
    /// whose body contains opaque raw C# with structurally invisible returns.
    /// </summary>
    public const string PostconditionCheckNotLowered = "Calor1001";

    /// <summary>
    /// Error: Generated C# failed Roslyn compilation.
    /// </summary>
    public const string CodeGenCompilationError = "Calor1002";

    /// <summary>
    /// Error: a constructor with refinement entry guards delegates through an
    /// explicit zero-argument initializer. C# executes that initializer before
    /// the constructor body, and provides no argument expression in which to
    /// enforce the refinements first.
    /// </summary>
    public const string ConstructorRefinementInitializerNotLowered = "Calor1003";

    /// <summary>
    /// Error: iterator postconditions are unsupported until their deferred
    /// execution and completion semantics are defined.
    /// </summary>
    public const string IteratorPostconditionUnsupported = "Calor1004";

    /// <summary>
    /// Error: namespace topology metadata is incomplete or inconsistent.
    /// The emitter preserves the declaration in the global namespace rather
    /// than throwing or silently omitting it.
    /// </summary>
    public const string MalformedNamespaceTopology = "Calor1005";

    /// <summary>
    /// Error: an expression-match arm cannot be lowered without discarding statements.
    /// </summary>
    public const string ExpressionMatchBlockUnsupported = "Calor1006";
    public const string UnionEmissionUnsupported = "Calor1007";

    // C# Interop diagnostics (Calor1010-1019)

    /// <summary>
    /// Error: Unterminated §CSHARP interop block (missing }§/CSHARP).
    /// </summary>
    public const string UnterminatedCSharpInteropBlock = "Calor1010";

    /// <summary>
    /// Info: Raw C# code preserved in interop block for unsupported feature.
    /// </summary>
    public const string CSharpInteropBlockPreserved = "Calor1011";

    /// <summary>
    /// Error: Ordinary raw C# passthrough is missing nonempty feature/reason metadata.
    /// Reason applicability and staleness require separate validation.
    /// </summary>
    public const string InvalidCSharpInteropReason = "Calor1012";

    public const string StaleCSharpInteropReason = "Calor1013";

    // Refinement type diagnostics (Calor1100-1109)

    /// <summary>
    /// Error: Refinement type predicate does not evaluate to a boolean.
    /// </summary>
    public const string RefinementPredicateNotBoolean = "Calor1100";

    /// <summary>
    /// Error: Self-reference placeholder (#) used outside a refinement predicate.
    /// </summary>
    public const string SelfRefOutsidePredicate = "Calor1101";

    /// <summary>
    /// Error: Refinement type references an undefined base type.
    /// </summary>
    public const string RefinementUndefinedBaseType = "Calor1102";

    /// <summary>
    /// Error: Duplicate refinement type name.
    /// </summary>
    public const string RefinementDuplicateName = "Calor1103";

    /// <summary>
    /// Error: a variable with a refinement is passed as a <c>ref</c> or <c>out</c> argument.
    /// The callee writes it through an alias that no refinement guard can check (#1529 review).
    /// </summary>
    public const string RefinedVariableByReference = "Calor1104";

    /// <summary>
    /// Error: a named refinement captures a free value or uses an unmodeled predicate form.
    /// </summary>
    public const string NamedRefinementNotClosed = "Calor1105";

    // Obligation verification diagnostics (Calor1120-1141)

    /// <summary>
    /// Info: Obligation successfully discharged (proven).
    /// </summary>
    public const string ObligationDischarged = "Calor1120";

    /// <summary>
    /// Error: Obligation failed — counterexample found.
    /// </summary>
    public const string ObligationFailed = "Calor1121";

    /// <summary>
    /// Warning: Obligation solver timed out.
    /// </summary>
    public const string ObligationTimeout = "Calor1122";

    /// <summary>
    /// Info: Boundary obligation — requires runtime check.
    /// </summary>
    public const string ObligationBoundary = "Calor1123";

    /// <summary>
    /// Warning: Obligation contains unsupported constructs.
    /// </summary>
    public const string ObligationUnsupported = "Calor1124";

    /// <summary>
    /// Error: Proof obligation failed.
    /// </summary>
    public const string ProofObligationFailed = "Calor1140";

    /// <summary>
    /// Info: Proof obligation discharged (proven).
    /// </summary>
    public const string ProofObligationDischarged = "Calor1141";

    // Experimental feature pilot diagnostics (Calor1200-1299) —
    // reserved for flag-plumbing verification and other short-lived signals
    // from the research-program (docs/plans/calor-native-type-system-v2.md)
    // Phase 0. Not intended to appear in shipped features.

    /// <summary>
    /// Info: An experimental feature flag was enabled for this compilation.
    /// Used by the Phase 0a pilot flag to verify end-to-end plumbing from CLI
    /// and MSBuild property through CompilationOptions. Emits once per
    /// compilation when the <c>pilot-hello-world</c> flag is enabled.
    /// </summary>
    public const string ExperimentalFlagPilot = "Calor1200";

    // CLI diagnostics (Calor1300-1399) — issues surfaced by CLI commands
    // themselves (file resolution, usage errors, lint style findings) rather
    // than by the compilation pipeline. Carrying stable codes lets them flow
    // through the structured output formats (--format json|sarif).

    // `calor lint` style findings (Calor1300-1309)

    /// <summary>
    /// Warning (lint): a line has trailing whitespace.
    /// </summary>
    public const string LintTrailingWhitespace = "Calor1300";

    /// <summary>
    /// Reserved legacy lint diagnostic. Formatting does not normalize IDs, so
    /// this code is intentionally not emitted.
    /// </summary>
    public const string LintNonAbbreviatedId = "Calor1301";

    /// <summary>
    /// Error (lint): an input file passed to <c>calor lint</c> does not exist.
    /// </summary>
    public const string LintFileNotFound = "Calor1302";

    /// <summary>
    /// Error (lint): an input file passed to <c>calor lint</c> is not a
    /// <c>.calr</c> file and cannot be linted.
    /// </summary>
    public const string LintUnsupportedFileType = "Calor1303";

    /// <summary>
    /// Error (lint): an unexpected exception occurred while linting a file.
    /// </summary>
    public const string LintProcessingError = "Calor1304";

    /// <summary>
    /// Warning (lint): a two-branch literal return has a shorter conditional form.
    /// </summary>
    public const string LintConditionalReturn = "Calor1305";

    /// <summary>
    /// Warning (lint): an if/else-if chain compares one parameter or local with
    /// <c>==</c> against three or more distinct constants; a <c>match</c> is shorter.
    /// Report-only: no patch, because the match lowers to a C# switch.
    /// </summary>
    public const string LintPreferMatch = "Calor1306";

    /// <summary>Info: a postcondition is true without body or precondition assumptions.</summary>
    public const string LintTrivialPostcondition = "Calor1307";

    // Root compile command (Calor1310-1319)

    /// <summary>
    /// Error (CLI): an input file passed via <c>--input</c> does not exist.
    /// </summary>
    public const string CliInputNotFound = "Calor1310";

    /// <summary>
    /// Error (CLI): invalid combination of command-line arguments
    /// (e.g. <c>--output</c> with multiple <c>--input</c> files).
    /// </summary>
    public const string CliUsageError = "Calor1311";

    /// <summary>
    /// Error (CLI): an unhandled exception occurred during compilation.
    /// Emitted so structured output modes (<c>--format json|sarif</c>) still
    /// produce a parseable document on crash paths.
    /// </summary>
    public const string CliInternalError = "Calor1312";

    // `calor self-check docs` drift findings (Calor1320-1331) — agent-facing
    // documentation contradicts the implementation. See SelfCheck/DocDriftChecker
    // (1320-1329) and SelfCheck/ExemplarCompileChecker (1330-1331).

    /// <summary>
    /// Error (docs drift): a §-keyword cited in agent-facing docs does not
    /// exist in the lexer's keyword table (the "§FOREACH vs §EACH" class).
    /// </summary>
    public const string DocDriftUnknownKeyword = "Calor1320";

    /// <summary>
    /// Error (docs drift): a diagnostic code cited in agent-facing docs is not
    /// defined in <see cref="DiagnosticCode"/> (the "Calor0820 vs Calor0830" class).
    /// </summary>
    public const string DocDriftUnknownDiagnosticCode = "Calor1321";

    /// <summary>
    /// Error (docs drift): a documented diagnostic-code range (band) contains
    /// no implemented diagnostic codes.
    /// </summary>
    public const string DocDriftEmptyDiagnosticRange = "Calor1322";

    /// <summary>
    /// Error (docs drift): an effect code listed in the docs is unknown to the
    /// compiler's effect-code registry.
    /// </summary>
    public const string DocDriftUnknownEffectCode = "Calor1323";

    /// <summary>
    /// Error (docs drift): an implemented (non-legacy) effect code is missing
    /// from the effect-code documentation (the undocumented-<c>mut</c> class).
    /// </summary>
    public const string DocDriftUndocumentedEffectCode = "Calor1324";

    /// <summary>
    /// Error (docs drift): a doc file hardcodes the current compiler version
    /// string; versions belong in Directory.Build.props only (the stale-version class).
    /// </summary>
    public const string DocDriftHardcodedVersion = "Calor1325";

    /// <summary>
    /// Error (docs drift): a file or doc section the self-check needs is
    /// missing or unreadable.
    /// </summary>
    public const string DocDriftMissingInput = "Calor1326";

    /// <summary>
    /// Error (docs drift): a CLI diagnostic code (Calor1300-1399) is not listed
    /// in docs/cli/structured-output.md's code table.
    /// </summary>
    public const string DocDriftUndocumentedCliCode = "Calor1327";

    /// <summary>
    /// Error (docs drift): a fenced ```calor example that declares a complete
    /// program (first non-blank line starts with §M) no longer lexes/parses
    /// with the current compiler — the example has rotted.
    /// </summary>
    public const string DocDriftExampleParseError = "Calor1328";

    /// <summary>
    /// Error (docs drift): a mirror doc (AGENTS.md) is out of sync with its
    /// single source (CLAUDE.md). The mirror is a deterministic title-swapped
    /// derivative — regenerate it with <c>calor self-check docs --fix</c> rather
    /// than hand-editing, so the two agent manuals cannot silently diverge.
    /// </summary>
    public const string DocDriftMirrorOutOfSync = "Calor1329";

    /// <summary>
    /// Error (docs drift): a complete §M program in the agent syntax exemplar no
    /// longer compiles all the way to C#. Unlike <see cref="DocDriftExampleParseError"/>
    /// (parse only), this compiles the emitted C# with Roslyn's semantic model, so
    /// it catches type errors — e.g. binding <c>File.ReadAllLines</c> (an array) to
    /// <c>List&lt;str&gt;</c>, which Calor emits but the C# compiler rejects (CS0029).
    /// </summary>
    public const string DocDriftExampleCompileError = "Calor1330";

    /// <summary>
    /// Error (docs drift): the exemplar binds an array-returning BCL call (e.g.
    /// <c>File.ReadAllLines</c>) to a generic collection type instead of the array
    /// form <c>[T]</c>. Guards the E1a array-vs-list trap on the copyable fragment
    /// reference lines, which cannot be compiled standalone.
    /// </summary>
    public const string DocDriftArrayBindingTrap = "Calor1331";

    /// <summary>
    /// Error (docs drift, website): a complete ```calor program in
    /// <c>website/content/**/*.mdx</c> does not behave as the page declares. An
    /// unannotated program must compile with the CLI defaults; a program annotated
    /// <c>expect=CalorNNNN</c> must report exactly that set of error and warning codes.
    /// </summary>
    public const string DocDriftWebsiteExampleMismatch = "Calor1332";

    /// <summary>
    /// Error (docs drift, website): a fence labelled <c>output</c> does not match the
    /// diagnostics the preceding example actually produces, or a fence that looks like
    /// tool output (cites <c>CalorNNNN:</c>, a <c>file.calr:line:col</c> location, or a
    /// report banner) is labelled neither <c>output</c> (checked) nor <c>illustrative</c>.
    /// </summary>
    public const string DocDriftWebsiteOutputMismatch = "Calor1333";

    /// <summary>
    /// Error (docs drift, website): a fence annotation is malformed or unknown, sits on a
    /// fence it cannot apply to, or a negative example's expected code or claimed
    /// line/column is not what the adjacent prose states.
    /// </summary>
    public const string DocDriftWebsiteAnnotation = "Calor1334";

    /// <summary>
    /// Error (docs drift, effect claims, #1798): a statement in the teaching text or the effects
    /// reference about whether a .NET member is pure, unknown or needs an effect code does not
    /// match the compiler, or such a statement or <c>[needs ...]</c> annotation has no claim in
    /// <c>src/Calor.Compiler/Resources/Teaching/effect-claims.json</c> and no exemption.
    /// </summary>
    public const string DocDriftEffectClaim = "Calor1335";

    // `calor format` / `calor convert` command diagnostics (Calor1340-1349) —
    // envelope adoption for the two remaining data-carrying E-class commands
    // (loop plan D1.3). These flow through `--format json` so agents never
    // have to scrape stderr for file-resolution or conversion failures.

    /// <summary>
    /// Error (format): an input file passed to <c>calor format</c> does not exist.
    /// </summary>
    public const string FormatFileNotFound = "Calor1340";

    /// <summary>
    /// Warning (format): an input file passed to <c>calor format</c> is not a
    /// <c>.calr</c> file; it is skipped (mirrors the text-mode stderr warning).
    /// </summary>
    public const string FormatUnsupportedFileType = "Calor1341";

    /// <summary>
    /// Error (format): an unexpected exception occurred while formatting a file.
    /// </summary>
    public const string FormatProcessingError = "Calor1342";

    /// <summary>
    /// Conversion issue (convert): a <c>ConversionIssue</c> raised during C# → Calor
    /// conversion (unsupported feature, fallback, degradation). Severity mirrors
    /// the issue's own severity (error | warning | info); the message is prefixed
    /// with the feature name when one is known, e.g. <c>[local-functions] …</c>.
    /// </summary>
    public const string ConversionIssue = "Calor1343";

    /// <summary>
    /// Warning (convert): <c>--validate</c> found a parse error in the generated
    /// Calor output. A warning, not an error — the output file was still written.
    /// </summary>
    public const string ConvertValidationError = "Calor1344";

    /// <summary>
    /// Error (convert): a command-level failure — input file not found, unknown
    /// input file type (neither <c>.cs</c> nor <c>.calr</c>), conversion timeout,
    /// or an unhandled crash. Emitted so <c>--format json</c> always produces a
    /// parseable envelope document, mirroring the root compile command.
    /// </summary>
    public const string ConvertCommandError = "Calor1345";

    /// <summary>
    /// Reserved legacy diagnostic from the temporary #760 write-path
    /// containment. Lossless validated writes no longer emit this code.
    /// </summary>
    public const string FormatWriteExperimentalRequired = "Calor1346";

    /// <summary>
    /// Warning (format/lint fix): a parseable input has semantic or generated-C#
    /// errors, so the lossless formatter used its documented byte-identical fallback.
    /// </summary>
    public const string FormatConservativeFallback = "Calor1347";

    // `calor import` command diagnostics (Calor1350-1354) — package ingestion
    // (wedge plan v0.11 D-W3.1/D-W3.2). Tier C honesty rides Calor1351: an
    // unresolved public member is surfaced loudly, never emitted as pure.

    /// <summary>
    /// Error (import): the package or assembly passed to <c>calor import</c>
    /// could not be resolved — the .dll does not exist, or the NuGet package id
    /// is not present in the global packages folder (at the requested version).
    /// </summary>
    public const string ImportInputNotFound = "Calor1350";

    /// <summary>
    /// Warning (import): one or more public members could not be resolved by
    /// IL analysis or curated manifests (Tier C). Their effects are UNKNOWN and
    /// are deliberately NOT emitted into the manifest — emitting them would
    /// under-approximate (an empty effect list means pure). The report lists
    /// each unresolved member with a reason.
    /// </summary>
    public const string ImportUnresolvedEffects = "Calor1351";

    /// <summary>
    /// Error (import): a command-level failure — unreadable assembly, write
    /// failure, or an unhandled crash. Emitted so <c>--json</c> always produces
    /// a parseable envelope document.
    /// </summary>
    public const string ImportCommandError = "Calor1352";

    /// <summary>
    /// Info (import): contract facts were synthesized from assembly metadata
    /// (NRT non-null parameters, unsigned-type range facts) with <c>assumed</c>
    /// provenance. They are annotation-only output: verification never consumes
    /// them as trusted, they can never produce <c>Proven</c>, and they never
    /// elide runtime checks (wedge plan D-W3.2 / M-T1).
    /// </summary>
    public const string ImportSynthesizedContractsAssumed = "Calor1353";

    // `calor review-packet` command diagnostics (Calor1355-1359) — the
    // per-change review artifact (wedge plan v0.11 D-W3.3).

    /// <summary>
    /// Error (review-packet): a command-level failure — input file missing,
    /// compile failure, git diff failure, or an unhandled crash. Emitted so
    /// <c>--json</c> always produces a parseable envelope document.
    /// </summary>
    public const string ReviewPacketCommandError = "Calor1355";

    /// <summary>
    /// Info (review-packet): the analyzed module(s) carry refinement-type
    /// obligations whose incomplete proof outcomes remain runtime-enforced
    /// at the relevant boundaries (#782).
    /// </summary>
    public const string ReviewPacketRefinementHonesty = "Calor1356";

    /// <summary>
    /// Warning (review-packet): the packet was produced under an explicit
    /// waiver — <c>--permissive-effects</c> (voids the effect guarantee) or
    /// <c>--contract-mode off</c> (voids the contract guarantee). The waiver
    /// is disclosed on the first line of the packet (strategy §5.2).
    /// </summary>
    public const string ReviewPacketWaiverDisclosure = "Calor1357";

    /// <summary>
    /// Warning (review-packet): a <c>--changed</c> selector matched no
    /// declaration id or name in the given files — its caller impact is
    /// silently absent from the packet otherwise, so the mismatch (likely a
    /// typo) is surfaced loudly.
    /// </summary>
    public const string ReviewPacketUnknownChangedDeclaration = "Calor1358";

    // `calor effects suggest` command diagnostics (Calor1360-1364)

    /// <summary>
    /// Warning (effects suggest): a call's receiver has no resolved type — an
    /// inferred local the binder could not type, a member chain, a function
    /// value, or a plain object — so the call was reported but not written into
    /// the suggested manifest (v0.15 E1: a receiver is never given a guessed
    /// type).
    /// </summary>
    public const string EffectsSuggestUntypedReceiver = "Calor1360";
}

/// <summary>
/// Represents a compiler diagnostic (error, warning, or info).
/// </summary>
public sealed class Diagnostic
{
    public string Code { get; }
    public string Message { get; }
    public TextSpan Span { get; }
    public DiagnosticSeverity Severity { get; }
    public string? FilePath { get; }

    /// <summary>
    /// Verification payload for contract diagnostics (envelope schema v1): the
    /// choke-point proof outcome, carrying the closed five-status vocabulary and
    /// the concrete counterexample model when the contract was refuted.
    /// </summary>
    public Verification.ProofOutcome? Verification { get; init; }

    public Binding.BindingDiagnosticContext? BindingContext { get; init; }

    public Diagnostic(
        string code,
        string message,
        TextSpan span,
        DiagnosticSeverity severity = DiagnosticSeverity.Error,
        string? filePath = null)
    {
        Code = code;
        Message = message;
        Span = span;
        Severity = severity;
        FilePath = filePath;
    }

    public Diagnostic(
        string code,
        DiagnosticSeverity severity,
        string message,
        string? filePath,
        int line,
        int column)
    {
        Code = code;
        Message = message;
        Span = new TextSpan(0, 0, line, column);
        Severity = severity;
        FilePath = filePath;
    }

    public bool IsError => Severity == DiagnosticSeverity.Error;
    public bool IsWarning => Severity == DiagnosticSeverity.Warning;

    public override string ToString()
    {
        var severity = Severity == DiagnosticSeverity.Error ? "" : $"{Severity.ToString().ToLowerInvariant()}: ";
        return $"{DiagnosticText.OneLine(FilePath ?? "<input>")}:{Span.Line}:{Span.Column} {Code} {severity}{DiagnosticText.ShortMessage(this)}";
    }
}

/// <summary>
/// A diagnostic with an associated suggested fix.
/// </summary>
public sealed class DiagnosticWithFix
{
    public string Code { get; }
    public string Message { get; }
    public TextSpan Span { get; }
    public DiagnosticSeverity Severity { get; }
    public string? FilePath { get; }
    public SuggestedFix Fix { get; }
    public Binding.BindingDiagnosticContext? BindingContext { get; init; }

    public DiagnosticWithFix(
        string code,
        string message,
        TextSpan span,
        SuggestedFix fix,
        DiagnosticSeverity severity = DiagnosticSeverity.Error,
        string? filePath = null)
    {
        Code = code;
        Message = message;
        Span = span;
        Severity = severity;
        FilePath = filePath;
        Fix = fix ?? throw new ArgumentNullException(nameof(fix));
    }

    public bool IsError => Severity == DiagnosticSeverity.Error;
    public bool IsWarning => Severity == DiagnosticSeverity.Warning;
}

/// <summary>
/// A suggested fix for a diagnostic.
/// </summary>
public sealed class SuggestedFix
{
    /// <summary>False for heuristic suggestions or changes requiring a policy decision.</summary>
    public bool IsSafeToApply { get; }

    /// <summary>
    /// Description of what the fix does.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// The edits to apply to fix the issue.
    /// </summary>
    public IReadOnlyList<TextEdit> Edits { get; }

    public SuggestedFix(string description, IReadOnlyList<TextEdit> edits, bool isSafeToApply = false)
    {
        Description = description ?? throw new ArgumentNullException(nameof(description));
        Edits = edits ?? throw new ArgumentNullException(nameof(edits));
        IsSafeToApply = isSafeToApply;
    }

    public SuggestedFix(string description, TextEdit edit, bool isSafeToApply = false)
        : this(description, new[] { edit }, isSafeToApply)
    {
    }
}

/// <summary>Validates an entire patch against its compilation snapshot before applying any edit.</summary>
internal static class DiagnosticFixes
{
    internal static string Apply(
        string source, string expectedSource, string filePath,
        IReadOnlyList<DiagnosticWithFix> diagnostics, out int fixesApplied)
    {
        if (!string.Equals(source, expectedSource, StringComparison.Ordinal))
            throw new InvalidDataException("Source changed since diagnosis; refusing stale fixes.");

        var fixes = diagnostics.Where(d => d.Fix.IsSafeToApply && d.Fix.Edits.Count > 0).ToList();
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '\r')
            {
                if (i + 1 < source.Length && source[i + 1] == '\n')
                    i++;
                lineStarts.Add(i + 1);
            }
            else if (source[i] == '\n')
                lineStarts.Add(i + 1);
        }

        int Offset(int line, int column)
        {
            if (line < 1 || line > lineStarts.Count || column < 1)
                throw new InvalidDataException("Fix span is outside the source.");
            var start = lineStarts[line - 1];
            var end = line < lineStarts.Count ? lineStarts[line] - 1 : source.Length;
            if (end > start && source[end - 1] == '\r')
                end--;
            if (column - 1 > end - start)
                throw new InvalidDataException("Fix column is outside the source line.");
            var offset = start + column - 1;
            if (offset > 0 && offset < source.Length
                && char.IsHighSurrogate(source[offset - 1]) && char.IsLowSurrogate(source[offset]))
                throw new InvalidDataException("Fix span splits a UTF-16 surrogate pair.");
            return offset;
        }

        var edits = new List<(int Start, int End, string Text)>();
        foreach (var edit in fixes.SelectMany(d => d.Fix.Edits))
        {
            if (edit.FilePath.Length > 0
                && !Incremental.BuildStateCache.GetPathComparer().Equals(
                    Path.GetFullPath(edit.FilePath), Path.GetFullPath(filePath)))
                throw new InvalidDataException($"Fix targets another file: {edit.FilePath}");
            var start = Offset(edit.StartLine, edit.StartColumn);
            var end = Offset(edit.EndLine, edit.EndColumn);
            if (end < start)
                throw new InvalidDataException("Fix span ends before it starts.");
            // Producers use LF in insertions. Preserve the document's line ending.
            var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n"
                : source.Contains('\r') && !source.Contains('\n') ? "\r" : "\n";
            var text = newline != "\n"
                ? edit.NewText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal)
                : edit.NewText;
            if (!string.Equals(source[start..end], text, StringComparison.Ordinal))
                edits.Add((start, end, text));
        }

        var sorted = edits.Distinct().OrderBy(e => e.Start).ThenBy(e => e.End).ToList();
        for (var i = 1; i < sorted.Count; i++)
        {
            var previous = sorted[i - 1];
            var current = sorted[i];
            if (current.Start < previous.End || current.Start == previous.Start)
                throw new InvalidDataException("Fix edits overlap; apply them separately after a fresh diagnosis.");
        }

        var result = source;
        foreach (var edit in sorted.AsEnumerable().Reverse())
            result = result[..edit.Start] + edit.Text + result[edit.End..];
        fixesApplied = sorted.Count;
        return result;
    }

    internal static string Repair(
        string source, string filePath, CompilationOptions options,
        out CompilationResult result, out int editsApplied, List<string>? descriptions = null,
        CompilationResult? initialResult = null)
    {
        result = initialResult ?? Program.Compile(source, filePath, options);
        editsApplied = 0;
        // Re-diagnose after each patch: later phases may expose another safe fix.
        for (var pass = 0; pass < 3; pass++)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            var fixes = result.Diagnostics.DiagnosticsWithFixes.ToList();
            if (!result.HasErrors)
            {
                var whitespace = Formatting.LosslessSourceDocument.DiagnoseTrailingWhitespace(source, filePath);
                fixes.AddRange(whitespace.DiagnosticsWithFixes);
                // Structural edits may cover whitespace edits; apply them on the
                // next freshly diagnosed snapshot instead of overlapping patches.
                if (whitespace.Count == 0 && result.Ast is { } ast)
                    fixes.AddRange(Formatting.LosslessSourceDocument
                        .DiagnoseCanonicalUsage(source, filePath, ast).DiagnosticsWithFixes);
            }
            var next = Apply(source, source, filePath, fixes, out var applied);
            if (next == source)
                break;
            descriptions?.AddRange(fixes
                .Where(d => d.Fix.IsSafeToApply)
                .Select(d => $"{d.Code}: {d.Fix.Description}"));
            editsApplied += applied;
            var recheck = Program.Compile(next, filePath, options);
            if (!result.HasErrors && (recheck.HasErrors
                || !string.Equals(result.GeneratedCode, recheck.GeneratedCode, StringComparison.Ordinal)))
                throw new InvalidDataException("A safe fix changed compilation semantics; refusing the patch.");
            source = next;
            result = recheck;
        }
        return source;
    }
}

/// <summary>
/// A text edit to apply as part of a fix.
/// </summary>
public sealed class TextEdit
{
    public string FilePath { get; }
    public int StartLine { get; }
    public int StartColumn { get; }
    public int EndLine { get; }
    public int EndColumn { get; }
    public string NewText { get; }

    public TextEdit(string filePath, int startLine, int startColumn, int endLine, int endColumn, string newText)
    {
        FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        StartLine = startLine;
        StartColumn = startColumn;
        EndLine = endLine;
        EndColumn = endColumn;
        NewText = newText ?? throw new ArgumentNullException(nameof(newText));
    }

    /// <summary>
    /// Create an insertion edit.
    /// </summary>
    public static TextEdit Insert(string filePath, int line, int column, string text)
        => new(filePath, line, column, line, column, text);

    /// <summary>
    /// Create a replacement edit.
    /// </summary>
    public static TextEdit Replace(string filePath, int startLine, int startColumn, int endLine, int endColumn, string text)
        => new(filePath, startLine, startColumn, endLine, endColumn, text);
}
