---
layout: default
title: "Contracts"
parent: Syntax Reference
nav_order: 5
---

# Contracts

<!-- Generated from website/content/syntax-reference/contracts.mdx by calor self-check docs --fix. Edit the source, not this file. -->

Contracts state what a function requires from its caller and what it guarantees
on a normal return. A precondition is a refinement on the parameter it
constrains, written `| (condition)` after the parameter with `#` standing for its
value. Postconditions use `=>` lines before the first body statement.

```calor
module ContractDivide
  func Divide (int:dividend | (# >= 0), int:divisor | (# > 0)) → int
    !
    => result >= 0
    => result <= dividend
    return dividend / divisor
```

`Divide(9, 2)` returns `4`. Both input conditions are needed: allowing a negative
divisor would contradict the promised non-negative result.

## Preconditions

A refinement is an ordinary Boolean expression in which `#` is the parameter's
value. A condition on several parameters goes on the last one it mentions and
names the earlier ones: `int:lo, int:hi | (# > lo)`. Two conditions on one
parameter are joined with `&&`. There is no separate precondition clause; the
`requires` keyword from earlier versions is an error.

In every contract mode, including `--contract-mode off`, a failed refinement
throws `ArgumentOutOfRangeException` naming the parameter before the body runs.
The check runs again whenever the body assigns the parameter. For example,
`Divide(9, 0)` fails the refinement on `divisor` rather than reaching integer
division.

A method that implements an interface method or overrides a base method, and
states no refinements or postconditions of its own, inherits those of the
method it implements. An inherited refinement is checked the same way as one
written on the method: it throws `ArgumentOutOfRangeException` naming the
implementation's parameter, in every contract mode. If a method implements
several refined methods at once, a call passes when it satisfies any one of
them. Inherited postconditions follow the contract mode, like direct ones, and
throw `ContractViolationException`.

Before 0.32, an inherited refinement threw `ContractViolationException` (kind
`Requires`) and `--contract-mode off` removed it. Code that caught that
exception from an inherited refinement, or relied on `off` removing the check,
behaves differently now. The `.calr` source does not change.

Contracts do not replace the implementation or automatically prove every call
safe. A runtime test that exercises a guard is not a verifier proof.

## Postconditions and `result`

In a postcondition, `result` denotes the value the body returns, not a local
variable to declare or assign. A postcondition is checked on a normal return
when its runtime guard is enabled. It does not promise that the body cannot
throw.

```calor
module AbsoluteValue
  func Abs (int:x) → int
    !
    => result >= 0
    if x >= 0
      return x
    return 0 - x
```

`Abs(-5)` returns `5`. The default checked integer arithmetic throws
`OverflowException` for `Abs(int.MinValue)`; that execution does not reach a
normal return or establish the postcondition.

## Range validation

Separate a valid input range from the promised result range.

```calor
module ContractClamp
  func Clamp (int:value, int:min, int:max | (min <= #)) → int
    !
    => result >= min
    => result <= max
    if value < min
      return min
    if value > max
      return max
    return value

  func Main () → int
    !
    return Clamp(-3, 0, 10) + Clamp(15, 0, 10) + Clamp(5, 0, 10)
```

`Main()` returns `15`. An inverted range violates the precondition; it is not
silently repaired.

## Non-empty collections

Use the actual collection type and its members in the contract.

```calor
module NonEmptyCollection
  func First (int[]:items | (#.Length > 0)) → int
    !
    => result == items[0]
    return items[0]
```

`First(new int[] { 42 })` returns `42`. An empty array fails the precondition
before indexing, in every contract mode. The declared input is non-null; a
nullable input would need its own null guard before reading `Length`.

<a id="runtime-contract-enforcement"></a>
<a id="contract-modes"></a>
<a id="runtime-vs-static-verification"></a>

## Runtime modes and verification

`--contract-mode debug` emits detailed runtime checks. `--contract-mode release`
emits leaner checks; `--contract-mode off` removes postcondition checks. Parameter refinements, the precondition form, are always checked: their
`ArgumentOutOfRangeException` guard is emitted in every mode.
Turning checks off does not make invalid inputs valid,
prove a contract or prevent exceptions from the body.

The verifier reports `proven`, `refuted`, `assumed`, `unknown`, `timeout`,
`unsupported` or `unavailable`. Only a clean, non-vacuous, assumption-free
`proven` postcondition is eligible for proof-based runtime-guard removal with
`--verify`. Pass `--keep-proven-guards` to retain otherwise-emitted guards.
An inconclusive result does not authorize removal.

Runtime lowering has its own support boundary. Requested unsupported lowering,
including uncertified quantified checks, fails rather than silently dropping a
guard. See [verification guarantees and limits](https://calor.dev/docs/guides/verification-guarantees/).

## Source predicates

A contract can call a source function that returns `bool`, including a
selected static member such as `Predicates.Positive(x)`. Normal overload
resolution, accessibility and argument checking still apply.

```calor
module FunctionCallBoundary
  func Positive (int:value) → bool
    !
    return value > 0

  func Identity (int:x | (Positive(#))) → int
    !
    => Positive(result)
    return x
```

`Identity(1)` returns `1`. `Identity(0)` fails its precondition in every
contract mode. Predicate receiver and argument expressions run once, in source
order. Turning contracts off removes the postcondition's runtime evaluation, not
the refinement's or the body's.
Their effects must still fit the enclosing function even when runtime guards
are off; an effectful predicate cannot hide behind an omitted guard.
Inherited contracts contribute the calls that will actually execute.

Runtime support does not make a source-function call provable by Z3. Such
contracts remain unsupported for static verification and retain runtime
guards with verification enabled.

## Bounded string verification

Native calls such as `string.IsNullOrEmpty(s)`, `string.Concat(s, "d")` and
`s.Substring(1)` can use the verifier's existing string models when binding
selects the supported .NET string overload. A same-spelled source method or
shadowed receiver does not inherit that model. Named, generic, by-reference
and unsupported overloads remain unsupported for verification.

String proofs remain `assumed`, not `proven`, and retain runtime guards.
Substring models also retain their existing normal-return and index-range
restrictions. Culture-sensitive comparisons are not modeled; supported
comparison overloads require the actual `StringComparison.Ordinal` constant.
Nested calls are supported only when every evaluated receiver and argument
is itself modeled. This does not add arbitrary method inlining.

## Quantified contracts

`forall` checks every value in a range; `exists` checks whether at least one
value satisfies the predicate. Ranges are **half-open**: `start..end` means
`start <= i && i < end`, unlike the inclusive counted-loop range.
An empty range is true for `forall` and false for `exists`.

```calor-fragment
forall int:i in 0..n : items[i] >= 0
exists int:i in 0..n : items[i] == target
forall int:i in 0..n, int:j in 0..n : matrix[i,j] == matrix[j,i]
forall int:i where i >= 0 && i < n : items[i] >= 0
```

Keep the quantified bindings, guard and predicate on one physical line.
Multiple bindings are comma-separated; an inner bound may depend on an
earlier variable. Express implication as `!condition || consequence`, not a
special arrow operator. Quantifier variables are lexical bindings, not IDs.

### Matrix symmetry

Check the matrix's dimensions before indexing it in the quantified predicate.
`GetLength` uses the actual `System.Array` metadata method and its existing
effect contract.

```calor
module MatrixSymmetry
  func CheckSymmetric (int[,]:matrix, int:n | (((# >= 0) && (matrix.GetLength(0) == # && matrix.GetLength(1) == #)) && (forall int:i in 0..#, int:j in 0..# : matrix[i,j] == matrix[j,i]))) → bool
    !
    return true
```

`CheckSymmetric(new int[,] { { 1, 2 }, { 2, 3 } }, 2)` returns `true`.
A non-square matrix or an asymmetric entry fails a precondition with guards
enabled. An empty `0 × 0` matrix passes for `n = 0`. Contract mode `off` removes
these checks; successful compilation is not a static proof of symmetry.
The compiler reports `Calor0325`, an informational notice about the nested
quantifier's quadratic runtime cost.

### All array elements non-negative

```calor
module NonNegativeArray
  func ProcessArray (int[]:arr, int:n | ((# >= 0 && # == arr.Length) && (forall int:i in 0..# : arr[i] >= 0))) → bool
    !
    return true
```

`ProcessArray(new int[] { 0, 3 }, 2)` returns `true`. A negative element
fails the second precondition before the body runs, in every contract mode.

### Search precondition

```calor
module ArraySearch
  func Find (int[]:arr, int:target | (exists int:i in 0..arr.Length : arr[i] == #)) → int
    !
    => result >= 0 && result < arr.Length
    => arr[result] == target
    for i from 0 to arr.Length - 1 step 1
      if arr[i] == target
        return i
    return -1
```

`Find(new int[] { 4, 9 }, 9)` returns `1`. This is a linear search, not a
claim that an unsorted input supports binary search. An absent target fails
the precondition and throws `ArgumentOutOfRangeException`, also with
`--contract-mode off`, so the body's `return -1` is not reached for it.

### Runtime and static limits

Certified finite domains lower to `ContractQuantifier.Range(...).All(...)`
or `.Any(...)`. The compiler preserves guard order and short-circuiting;
potentially throwing bounds stay behind their guards. `Calor0326` rejects a
requested runtime guard whose finite domain cannot be lowered faithfully.
It is not silently replaced by a comment.

Signed and unsigned primitive integer domains retain their own bounds.
Nested quantifiers cost the product of their domain sizes at runtime:
two ranges of lengths `n` and `m` may require `n * m` predicate evaluations.
A proof result does not make unsupported requested runtime lowering valid.

If runtime quantifier lowering is the only compilation error, explicitly
requested static verification still reports its result, including `Unsupported`
for nested quantifiers. Compilation fails without generated code.

Write a proof-obligation statement as `proof condition`, or
`proof{"description"} condition` to name it. Formatting preserves its
condition and description, including escaped quotes and newlines.

## Typed .NET calls in verified contracts

The verifier recognizes a bounded set of ordinary string calls after exact
receiver and overload resolution: `Contains`, `Equals`, `Substring`,
`string.IsNullOrEmpty`, and `string.Concat` with two to four string arguments.
`StartsWith`, `EndsWith` and `IndexOf` require an explicit
`System.StringComparison.Ordinal`; ordinal `Contains` and `Equals` overloads
are also modeled. Culture-sensitive, named, by-reference, generic and other
unsupported overloads retain their runtime checks.

String and integer-array `Length`, and metadata-resolvable `List<T>.Count`,
can be modeled as signed integers from zero through `Int32.MaxValue`,
including inside integer quantifiers. Modeling a list's count does not model
its element reads or make an arbitrary producer pure.
Verification lowering does not change the executable AST or evaluation order.

## State preservation

`=> result == x + 1` can describe an increment's result. It does not snapshot
arbitrary heap state. There is no native `old` expression on this page: a
balance-transfer precondition is not a proof of total-balance conservation.
Choose explicit state representation and postconditions rather than inventing
an old-value syntax.

Since 0.32, `old(...)` inside a `=>` postcondition is reserved for a later
release, where it will mean the value of an expression on entry. A call to `old`
there that binds to no function, method, parameter or local is an error
(`Calor0304`):

```calor expect=Calor0304
module UnboundOld
  func Next (int:x) → int
    !
    => result == old(x) + 1
    return x + 1
```

A call that binds to a declaration named `old` keeps its meaning, and `old`
outside `=>` is untouched. `calor fix --migrate 0.32` lists each unbound call but
cannot rewrite it; declare the `old` you mean or rename the call.

## Loop invariants

An `invariant condition` line at the start of a loop states what must hold
on entry and after each completed iteration. Use a Boolean expression without
side effects: the number of evaluations depends on `--contract-mode`.

| Mode | When the runtime checks each clause |
|:-----|:------------------------------------|
| `debug` | On entry, even for zero iterations, and after each iteration |
| `release` | On entry only |
| `off` | Never |

For `do`, entry precedes the first body execution. For both `for` forms, the
debug check follows the update and precedes the next test. A `continue` still
reaches the check. A `break`, `return` or exception leaves the loop without
another check. A failed check throws `ContractViolationException` with kind
`Invariant`.

`--verify` checks a limited `while` pattern: initialize one mutable `int`,
update it by addition or subtraction under one written invariant, then
return it. The verifier checks entry and preservation separately. A failed
preservation check shows a possible step, not necessarily a reachable input.
Only after both checks succeed can the exit proof use the invariant.
Other loop shapes get no induction proof. Verification keeps the runtime checks
above and does not prove termination. See [loop syntax](https://calor.dev/docs/syntax-reference/control-flow/#loop-invariants).

## Module invariants

A module-level `invariant condition` line still parses, but nothing checks it.
The compiler emits it as a C# comment; neither the runtime nor the verifier
enforces it. Since 0.32 each one reports the warning `Calor0303`:

```calor expect=Calor0303
module UncheckedInvariant
  invariant 1 > 0
  func Main () → int
    !
    return 1
```

State the condition as a parameter refinement or a `=>` postcondition on the
functions it constrains. A later release may enforce module invariants, but only
through a per-module opt-in or a new edition.

<a id="contract-ordering"></a>
<a id="custom-error-messages"></a>

## Declaration order and failure messages

Put the signature first, followed by effect and contract lines, then the body.
Keep contracts above the first statement; they are declaration clauses, not
statements to execute in the middle of a function.

A refinement has no custom-message clause. When an API needs a particular
exception type and message, use an explicit condition and exception in the body
rather than inventing a contract attribute.

## Related references

- [Types](https://calor.dev/docs/syntax-reference/types/) — arrays, nullable inputs and exceptions
- [Effects](https://calor.dev/docs/syntax-reference/effects/) — declarations for side effects
- [Verification guarantees](https://calor.dev/docs/guides/verification-guarantees/) — proof outcomes and guard removal
