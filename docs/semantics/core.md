# Calor Core Semantics Specification

Semantics Version: 2.0.0

This document defines the formal semantics of the Calor programming language. These semantics are **backend-independent** - any backend (including the .NET backend) must conform to these rules.

---

## 1. Design Principles

### 1.1 Why "Emits C#" Is Not Enough

> **Problem:** An agent-friendly language needs a spec that is tighter than "it emits C#."

Emitting C# can hide semantic gaps:

| What You Write | What You Need to Know |
|----------------|----------------------|
| `f(a(), b())` | Is `a()` guaranteed to be called before `b()`? |
| `x + y` | What happens if the result overflows? |
| `inner.x = 1` | Does this shadow or mutate the outer `x`? |
| `return` in `if` | Does this return from the function or just the block? |

If these answers depend on C# implementation details, agents cannot reliably reason about their code. **If the semantics are not crisp, you get "works on this compiler version" behavior, and that kills trust.**

### 1.2 Backend Independence

> **Key Principle:** The semantics of Calor are defined independently of any backend. The C# emitter must conform to Calor semantics, not define them.

The backend must:
- Enforce evaluation order through code generation
- Never rely on unspecified backend behavior
- Generate explicit temporaries when needed to preserve semantics

This means agents can be trained on Calor semantics and trust that any conforming backend will produce correct behavior.

### 1.3 Safety First

Calor prioritizes safety and predictability:
- Overflow traps by default (no silent wraparound bugs)
- Explicit type conversions for narrowing (no accidental data loss)
- Contracts are first-class semantic constructs (not just comments)
- Effects are tracked and enforced (side effects are visible)

### 1.4 Agent Trainability

The rules are version-controlled and intended to be backend-independent.
Representative conformance tests live in `tests/Calor.Semantics.Tests/`;
production regressions also live in the compiler, enforcement, conversion and
verification suites. These references are not an exhaustive coverage claim.
Pin the compiler and test upgrades rather than assuming every interaction is
proved by the specification.

---

## 2. Evaluation Order

### 2.1 Left-to-Right Evaluation

All expressions with multiple sub-expressions are evaluated **strictly left-to-right**.

#### 2.1.1 Function Arguments

```calor
f(a(), b(), c())
```

**Semantics:** Evaluate `a()`, then `b()`, then `c()`, then call `f`.

**Rationale:** Predictable side-effect ordering enables reasoning about code behavior.

**Test Reference:** `S1: FunctionArguments_EvaluatedLeftToRight`

#### 2.1.2 Binary Operators

```calor
a() + b() + c()
```

**Semantics:** Evaluate `a()`, then `b()`, compute `a() + b()`, then evaluate `c()`, compute result.

**Test Reference:** `S2: BinaryOperators_EvaluatedLeftToRight`

### 2.2 Short-Circuit Evaluation

Logical operators `&&` and `||` use short-circuit evaluation.

#### 2.2.1 Logical AND (`&&`)

```calor
left && right
```

**Semantics:**
1. Evaluate `left`
2. If `left` is `false`, result is `false` (do NOT evaluate `right`)
3. If `left` is `true`, evaluate `right` and return its value

**Test Reference:** `S3: LogicalAnd_ShortCircuits`

#### 2.2.2 Logical OR (`||`)

```calor
left || right
```

**Semantics:**
1. Evaluate `left`
2. If `left` is `true`, result is `true` (do NOT evaluate `right`)
3. If `left` is `false`, evaluate `right` and return its value

**Test Reference:** `S4: LogicalOr_ShortCircuits`

### 2.3 Conditional Expressions

```calor
condition ? whenTrue : whenFalse
```

**Semantics:**
1. Evaluate `condition`
2. If `condition` is `true`, evaluate and return `whenTrue` (do NOT evaluate `whenFalse`)
3. If `condition` is `false`, evaluate and return `whenFalse` (do NOT evaluate `whenTrue`)

### 2.4 Null Coalescing

```calor
left ?? right
```

**Semantics:**
1. Evaluate `left`
2. If `left` is not `null`, return `left` (do NOT evaluate `right`)
3. If `left` is `null`, evaluate and return `right`

---

## 3. Scoping Rules

### 3.1 Lexical Scoping

Calor uses **lexical scoping** with parent chain lookup. See `src/Calor.Compiler/Binding/Scope.cs:74-82`.

```calor
module CoreScopes
  func Read (bool:enter) → int
    !
    let int:outer = 1
    if enter
      let int:inner = outer + 1
      return inner
    return outer
```

`Read(true)` returns 2; `Read(false)` returns 1. The inner scope can read the
outer binding, but its own `inner` binding is not visible after that scope.

### 3.2 Shadowing

Name lookup selects the nearest visible declaration. This is not permission
to reuse every spelling: duplicate declarations and C# local declaration-space
rules can still reject a program. Use distinct names for nested locals.

**Key Semantics:**
- A declaration is visible only in its applicable scope
- Reading an outer binding does not mutate it
- Leaving an inner scope does not change the outer binding

**Test Reference:** `S5: LexicalScoping_InnerReadsOuter`

### 3.3 Scope Resolution Order

1. Look up in current scope
2. If not found, look up in parent scope
3. Continue until found or root scope reached
4. If not found in any scope, emit `Calor0200: UndefinedReference`

### 3.4 Return from Nested Scope

Return statements in nested scopes must correctly unwind to the function boundary.

```calor
module CoreNestedReturn
  func Read (bool:early) → int
    !
    if early
      return 42
    return 7
```

**Test Reference:** `S6: ReturnFromNestedScope`

---

## 4. Numeric Semantics

### 4.1 Integer Overflow

**Default Behavior:** TRAP (throw `OverflowException`)

```calor
module CoreOverflow
  func Increment public (int:value) → int
    !
    return value + 1
// Increment(int.MaxValue) throws OverflowException.
```

**Rationale:** Safety-first philosophy aligns with the contracts design. Silent wraparound can hide bugs.

Native addition, subtraction, multiplication, negation, increment/decrement,
and narrowing casts emit explicit C# `checked` contexts. Dynamic operations
outside the destination type's range throw `OverflowException`, including
floating-point-to-integer and integer-to-character casts. Widening conversions
retain their normal behavior. Floating-point arithmetic still uses IEEE 754;
`checked` does not turn floating-point infinity into an exception.

Generated-C# validation and the projects used by `calor run` and `calor test`
retain ordinary C# backend settings, so preserved C# interop keeps its own
semantics. Explicit source-level checks enforce the native policy, including
when generated C# is compiled separately with ordinary Roslyn settings.

An explicit module attribute, `overflow=unchecked`, selects C#-compatible
wrapping integer arithmetic and narrowing casts. C# migration records its
source policy in this attribute; explicit C# `checked`/`unchecked` expressions
remain preserved interop. Omitting the attribute, or using `overflow=checked`,
selects TRAP. The verifier and proof cache distinguish these policies.
Migration rejects globally checked source compilations with unscoped opaque
C# interop, including whole-compilation-unit passthrough. A module attribute
cannot safely restore that implicit context inside preserved code. Native
lowering and explicit `checked`/`unchecked` expressions and blocks remain
supported.

Contract verification checks whether arithmetic in a predicate can overflow.
If its safety follows from the preconditions and lazy evaluation paths, a proof
can still remove that guard. Otherwise a conditional proof reports the
`checked-arithmetic` assumption and keeps the runtime check. Postconditions
describe normal returns: overflow in the function body still throws before a
postcondition is evaluated.

There is currently no `--overflow` switch. The earlier reference to that flag
described an unimplemented option, not a supported wrap mode. This implementation
corrects the backend to the existing semantics 2.0 TRAP policy; it does not
introduce an intentionally different default policy.

**Test Reference:** `S7: IntegerOverflow_Traps`

### 4.2 Type Coercion

| Conversion | Behavior | Rationale |
|------------|----------|-----------|
| `int` → `double` | Implicit widening | Every 32-bit integer is representable |
| `double` → `int` | Explicit required | Fractional part discarded; checked range rules apply |
| Narrowing conversions | Explicit required | Data may be lost |

```calor
module CoreConversions
  func Value () → int
    !
    let int:whole = 42
    let double:widened = whole
    let int:narrowed = (int)3.75
    return (int)widened + narrowed
```

`Value()` returns 45. Widening is not universally exact: large `long` values
can lose precision when converted to `double`.

**Test Reference:** `S8: NumericConversion_IntToFloat`

### 4.3 Division

- Integer division: Truncates toward zero
- Division by zero: Throws `DivideByZeroException`
- Float division by zero: Returns `Infinity` or `NaN` per IEEE 754

### 4.4 Numeric Literals

| Type | Examples | Range |
|------|----------|-------|
| `int` | `42`, `-1`, `0` | -2^31 to 2^31-1 |
| `double` | `3.14`, `-0.5`, `1e10` | IEEE 754 double |
| `bool` | `true`, `false` | - |

---

## 5. Contracts

Contracts are semantic constructs that specify behavioral requirements.

### 5.1 Preconditions (REQUIRES)

```calor
module CoreRequires
  func Positive (int:x | (# > 0)) → int
    !
    return x
```

A precondition is an inline refinement on a parameter: `#` names the
parameter's value. A condition over several parameters goes on the last
parameter it mentions and names the others, as in
`(int:lo, int:hi | (# > lo))`.

**Semantics (every contract mode, including `off`):**
1. Evaluated **before** function body execution, in parameter order
2. Has access to the constrained parameter (`#`) and all other parameters
3. If condition is `false`, throws `System.ArgumentOutOfRangeException` whose
   `ParamName` is the constrained parameter and whose message is
   `Violation of inline refinement for parameter '<name>'`
4. Precondition failures do not throw `ContractViolationException`, and
   `--contract-mode off` does not remove the check

**Test Reference:** `S10` in `tests/Calor.Semantics.Tests/ContractTests.cs`

### 5.2 Postconditions (ENSURES)

```calor
module CoreEnsures
  func Positive (int:x) → int
    !
    => result > 0
    return x
```

**Semantics with runtime checks enabled:**
1. Evaluated **after** function body, **before** return
2. Has access to:
   - All function parameters
   - Special `result` binding (the return value)
3. If condition is `false`, throws `ContractViolationException`

### 5.3 Invariants

An invariant annotation is not an automatic type-level entry/exit guarantee.
The production module emitter records module invariants as diagnostic comments;
that does not establish a runtime check on every method. Use supported explicit
preconditions and postconditions, and inspect their lowering. This specification
does not claim complete class-invariant enforcement.

### 5.4 Contract Evaluation Order

1. All parameter-refinement preconditions (in parameter order)
2. Function body
3. All ENSURES clauses (in declaration order)

Precondition guards are emitted in every contract mode. Both `debug` and
`release` emit supported postcondition checks, which throw
`ContractViolationException` (`release` with a leaner message); `off` emits no
postcondition or invariant guards. An explicit `proof` statement retains its
separate runtime check unless eligible verification discharges it.
Optional verification may remove only eligible clean proven postcondition
guards. It does not remove preconditions based on satisfiability. Unsupported
requested runtime lowering must fail rather than silently omit checks.

---

## 6. Nullable Values and Exceptions

The absence model is .NET nullability. `string?` permits a null reference;
`int?` is a nullable value type. Values are ordinary values or `null`, with no
special wrapper construction. Use `value ?? fallback` to supply a default.

Failure uses .NET exceptions: `throw` raises one, `try` / `catch` handle it,
and `finally` runs cleanup. A bare `throw` in a catch rethrows. Explicit throw
operations require their effect row; a pure row does not promise that checked
arithmetic, indexing or every other operation cannot throw.

Third-party generic types use ordinary library APIs, with no special language
encoding or implicit conversion.

---

## 7. Effects System

Effects track side-effect capabilities of functions.

### 7.1 Effect Categories

| Effect | Symbol | Description |
|--------|--------|-------------|
| Console Read | `cr` | Reads from console |
| Console Write | `cw` | Writes to console |
| File Read | `fs:r` | Reads from files |
| File Write | `fs:w` | Writes to files |
| Network Read | `net:r` | Network input |
| Network Write | `net:w` | Network output |
| Mutation | `mut` | Mutates state |
| Exception | `throw` | May throw |

### 7.2 Effect Declaration

```calor-fragment
func ReadFile public (string:path) → string
  ! fs:r
  return System.IO.File.ReadAllText(path)
```

This is a declaration fragment. Its call still requires valid framework
metadata and the selected external effect contract.

### 7.3 Effect Enforcement

Functions may only:
1. Perform effects they declare
2. Call functions whose effects are subsets of their own

That rule depends on selected-call coverage and reviewed external contracts.
It is not a whole-program proof of arbitrary library behavior. Unknown calls
are rejected under ordinary enforcement rather than assumed pure.

---

## 8. Match Expressions

### 8.1 Exhaustiveness

Match expressions should cover their input domain. `Calor0500:
NonExhaustiveMatch` reports non-exhaustiveness where the checker can establish
it. Include a fallback unless the covered cases are known to be exhaustive;
do not assume complete reasoning about arbitrary guarded patterns.

What the checker can establish today:

- The target is a `bool`. The type comes from the type checker, so a parameter,
  local, field or any other `bool` expression is checked, in a match statement
  and in a match expression, anywhere in the module. `bool?`, enums and every
  other type except a declared union (below) have no verdict.
- An unguarded `case _`, `case var x` or bare-identifier case makes the match
  exhaustive. A guarded case covers nothing.
- A `bool` match with an unguarded case the checker does not model (a type
  test, a negation, a named constant) has no verdict.
- For a `bool` target the diagnostic is a warning in a default build, and the
  check has no verdict under `--no-type-check`.

For a declared union such as `union Pet (Cat, Dog)`, both statement and
expression matches must cover every alternative. An unguarded `case Cat c`
covers `Cat`; a guard or a restrictive property pattern does not. An
unguarded `case _` covers all remaining alternatives. `Calor0500` names
the missing alternatives and stops generation.

`Calor0501: UnreachablePattern` reports an unguarded case after a catch-all.
`Calor0502: DuplicatePattern` reports an unguarded case that repeats an earlier
literal, constant or enum member. Both are warnings.

### 8.2 Evaluation

```calor
module CoreMatch
  func Describe (int:n) → string
    !
    return match n
      case var x when x > 100 → "large"
      case 0 → "zero"
      case _ → "other"
```

**Semantics:**
1. Evaluate `expr` once
2. Try patterns in order until one matches
3. If pattern has guard, evaluate guard; if false, try next pattern
4. Execute matched case body
5. Return result (for match expressions)

### 8.3 Pattern Precedence

Patterns are tried in **declaration order**. First matching pattern wins.

---

## 9. Exception Handling

### 9.1 Try/Catch/Finally

```calor-fragment
try
  Work()
catch System.InvalidOperationException:error
  Handle(error)
finally
  Cleanup()
```

**Semantics:**
1. Execute `body`
2. If exception occurs, find first matching catch clause
3. Execute matched handler
4. `FINALLY` block always executes (even if no exception)

### 9.2 Exception Propagation

Uncaught exceptions propagate up the call stack until caught or program terminates.

### 9.3 Rethrow

A bare `throw` inside a catch rethrows the current exception, preserving the
original stack trace.

---

## 10. Memory Model

### 10.1 Value vs Reference Types

| Category | Behavior | Examples |
|----------|----------|----------|
| Value Types | Copied on assignment | `int`, `double`, `bool`, structs |
| Reference Types | Reference copied | Classes, arrays, delegates |

### 10.2 Immutability

By default, bindings are immutable. Reassigning an immutable local is rejected
with `Calor0213`:

```calor expect=Calor0213
module CoreReadOnly
  func Value () → int
    !
    let int:x = 42
    set x 43
    return x
```

Mutable bindings require explicit declaration:

```calor
module CoreMutable
  func Value () → int
    !
    var int:x = 42
    set x 43
    return x
```

---

## 11. Async/Await

### 11.1 Semantics

```calor-fragment
await expression
```

**Semantics:**
1. Evaluate `expr` (must return awaitable type)
2. If already completed, continue with result
3. If not completed, suspend execution and return control
4. When completed, resume with result

### 11.2 ConfigureAwait

```calor
module CoreConfiguredAwait
  using System.Threading.Tasks
  func Read async () → int
    !
    return await Task.FromResult(42).ConfigureAwait(false)
```

`Read()` completes with 42. The compiler requires the actual selected awaiter
and result facts; a similarly named custom method does not inherit a pure
framework contract.

---

## 12. Diagnostics

### 12.1 Semantic Error Codes

| Code | Name | Description |
|------|------|-------------|
| Calor0122 | UnknownVisibility | Visibility slot holds a word that is not a visibility (parser) |
| Calor0123 | TypeFirstBindingHeader | Historical name-first binding-header diagnostic; native typed bindings use `type:name` |
| Calor0200 | UndefinedReference | Reference to undefined symbol |
| Calor0201 | DuplicateDefinition | Symbol already defined |
| Calor0202 | TypeMismatch | Type incompatibility |
| Calor0213 | WriteToReadOnlyLocal | Write (`set`, compound, inc/dec, `ref`/`out`) to an immutable `let` binding or a counted-loop variable |
| Calor0300 | InvalidPrecondition | Malformed REQUIRES |
| Calor0301 | InvalidPostcondition | Malformed ENSURES |
| Calor0302 | ContractViolation | Runtime contract failure |
| Calor0500 | NonExhaustiveMatch | Error: match over a declared union misses an alternative. Warning: match over a `bool` misses a case |
| Calor0501 | UnreachablePattern | Warning: case after a catch-all |
| Calor0502 | DuplicatePattern | Warning: case repeats an earlier one |
| Calor0700 | SemanticsVersionMismatch | Warning: version mismatch |
| Calor0701 | SemanticsVersionIncompatible | Error: incompatible version |

---

## 13. Versioning

See `docs/semantics/versioning.md` for details on semantics versioning.

**Current Version:** 2.0.0

Native modules currently use the installed compiler's semantics. There is no
native source-version declaration or compatibility gate. The retained
compatibility helpers and their historical diagnostics do not establish that
channel. Pin the compiler and test upgrades; see `versioning.md` for the
distinction between current behavior and the historical declaration parser.

---

## References

- Scope Implementation: `src/Calor.Compiler/Binding/Scope.cs`
- Diagnostics: `src/Calor.Compiler/Diagnostics/Diagnostic.cs`
- Test Suite: `tests/Calor.Semantics.Tests/`
- CNF Specification: `docs/semantics/normal-form.md`
- Backend Specification: `docs/semantics/dotnet-backend.md`
