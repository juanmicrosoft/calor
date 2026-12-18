---
layout: default
title: "Control Flow"
parent: Syntax Reference
nav_order: 4
---

# Control Flow

<!-- Generated from website/content/syntax-reference/control-flow.mdx by calor self-check docs --fix. Edit the source, not this file. -->

Control-flow headers use lowercase words. Indent each body two spaces below its
header. A dedent ends the body; do not write closing tags or source IDs.

<a id="loops"></a>

## Loop invariants

Write `invariant` followed by a Boolean expression on its own line. Put one
or more clauses directly under a `while`, `do`, `for` (either form) or `each`
header, aligned with and before the first statement.

```calor
module CountUp
  func Main () → int
    !
    var int:n = 0
    while n < 3
      invariant 0 <= n
      invariant n <= 3
      set n n + 1
    return n
```

The final debug check sees `n == 3`, even though the next test ends the loop.
A `for` invariant can use the initialized loop variable. An `each` invariant
can use the surrounding state, not the item or key and value: the collection
may be empty. See [runtime modes for loop invariants](https://calor.dev/docs/syntax-reference/contracts/#loop-invariants).

## Counted loops

Calor has two `for` forms with different evaluation rules.

| Form | Bounds and condition | Endpoint |
|:-----|:---------------------|:---------|
| `for i from start to end step amount` | Evaluates start, end and step once, in that order | Inclusive |
| `for i = start; condition; i = next` | Evaluates the condition before every iteration | Determined by the condition |

### Snapshot range

```calor
for i from 1 to 10 step 1
  Console.WriteLine(i)

for i from 10 to 1 step -1
  Console.WriteLine(i)

for i from 0 to n - 1 step 2
  Console.WriteLine(i)
```

The omitted step is `1`. A zero step throws. A step that would overflow the
loop variable ends the range rather than wrapping around.

Changing the original bound does not change an already-started snapshot range.
This complete example visits `1`, `2` and `3`, then returns `33`: three visits
and a final loop value of three.

```calor
module RangeSnapshots
  func Main () → int
    !
    var int:limit = 3
    var int:count = 0
    var int:last = 0
    for i from 1 to limit step 1
      set count count + 1
      set last i
      set limit 4
    return count * 10 + last
```

### Reevaluated condition

Use the semicolon form when changes in the body must affect the next condition.
This program visits `0`, `1`, `2` and `3`, then returns `4`.

```calor
module ReevaluatedLoops
  func Main () → int
    !
    var int:limit = 3
    var int:count = 0
    for i = 0; i < limit; i = i + 1
      set count count + 1
      if i == 0
        set limit 4
    return count
```

The update runs after the body or a `continue`, but not after a `break`.
These two `for` forms are not interchangeable.

## While and do-while

`while condition` tests before the body. `do` tests after the body, so its body
runs at least once. Put the final `while` at the same indentation as `do`.

```calor
module WhileAndDo
  func Main () → int
    !
    var int:before = 0
    while before < 3
      set before before + 1

    var int:after = 0
    do
      set after after + 1
    while false
    return before * 10 + after
```

The result is `31`: the first loop runs three times, and the second runs once.
Use `var` and `set` for state that changes across iterations.

<a id="dictionary-iteration"></a>

## Collection iteration

`each item in collection` visits collection elements. An explicit element type
uses `each Type:item in collection`. For dictionaries, the two-name form
deconstructs each entry into its key and value.

```calor
each item in items
  Console.WriteLine(item)

each string:name in names
  Console.WriteLine(name)

each key, value in dictionary
  Console.WriteLine(key)
  Console.WriteLine(value)
```

This complete program constructs a dictionary and sums its values. Its result
is `55`. Allocation and collection mutation require `alloc` and `mut`; updating
the local accumulator does not require a heap-mutation effect.

```calor
module DictionaryIteration
  func Main () → int
    ! alloc, mut
    let Dictionary<string,int>:scores = new Dictionary<string,int>()
    scores.Add("alice", 30)
    scores.Add("bob", 25)
    var int:total = 0
    each name, score in scores
      if name.Length > 0
        set total total + score
    return total
```

`break` exits the nearest loop. `continue` advances to its next iteration.
Neither keyword takes a source ID.

```calor
module LoopExits
  func Main () → int
    !
    var int:sum = 0
    for i from 0 to 5 step 1
      if i == 1
        continue
      if i == 4
        break
      set sum sum + i
    return sum
```

The result is `5`: the loop adds zero, two and three, skips one, and stops at
four before adding it.

## Conditionals

`if`, `else if` and `else` belong at the same indentation. Each selected branch
has an indented body. Conditions use ordinary expression precedence.

Use `condition ? first : second` when a condition chooses a value, for example
`return count > 0 ? "items" : "none"`. Use `if` for statement bodies and side effects.
`calor lint` reports `Calor1305` for two branches returning matching primitive
literals. Its safe patch retains comments by leaving commented branches alone,
keeps later source-line mappings, and does not introduce a wider conditional
type into a narrow return. The converter emits the same bounded canonical form.
This rule does not rewrite calls, assignments, lambdas, or mixed-type branches.

Branch on one value against three or more constants with `match`; use `if`
otherwise. `calor lint` reports `Calor1306` for an `if`/`else if` chain whose
every condition compares the same parameter or local with `==` against a
distinct integer, char, string or enum constant. It offers no patch: a statement
match lowers to a C# `switch`, so generated C# changes, and a `break` inside a
case exits the switch rather than the loop. Chains containing a loop `break` are
not reported.

```calor
if x > 0
  Console.WriteLine("positive")
else if x < 0
  Console.WriteLine("negative")
else
  Console.WriteLine("zero")

if x > 0
  if x < 100
    Console.WriteLine("between 0 and 100")
  else
    Console.WriteLine("100 or greater")
```

<a id="fizzbuzz-complete-example"></a>

### FizzBuzz

`PrintOne` writes one value. `Main` prints values one through 100. Both declare
`cw`, the console-write effect.

```calor
module FizzBuzz
  func PrintOne (int:i) → void
    ! cw
    if i % 15 == 0
      Console.WriteLine("FizzBuzz")
    else if i % 3 == 0
      Console.WriteLine("Fizz")
    else if i % 5 == 0
      Console.WriteLine("Buzz")
    else
      Console.WriteLine(i)

  func Main () → void
    ! cw
    for i from 1 to 100 step 1
      PrintOne(i)
```

<a id="loop-with-conditional"></a>

### Combining a loop and a condition

`PrintEvens` prints each even value in the inclusive range. `CountEvens`
counts the same values; `CountEvens(6)` returns `3`.

```calor
module Example
  func PrintEvens (int:n | (# > 0)) → void
    ! cw
    for i from 1 to n step 1
      if i % 2 == 0
        Console.WriteLine(i)

  func CountEvens (int:n | (# > 0)) → int
    !
    var int:count = 0
    for i from 1 to n step 1
      if i % 2 == 0
        set count count + 1
    return count
```

## Early return

A `return` exits its function, including from inside a branch or loop. This
factorial example returns immediately for zero or one; `Main` returns `120`.

```calor
module EarlyReturn
  func Factorial (int:n | (# >= 0)) → int
    !
    if n <= 1
      return 1
    return n * Factorial(n - 1)

  func Main () → int
    !
    return Factorial(5)
```

## Pattern matching

`match value` selects a case. In an expression match, each `case pattern → value`
produces the result. `_` is the fallback pattern. Relational patterns use
ordinary comparison operators. `case var name when condition` captures a value
and applies a guard.

```calor
module HttpStatus
  func GetStatusMessage (int:code) → string
    !
    return match code
      case 200 → "OK"
      case 201 → "Created"
      case 400 → "Bad Request"
      case 404 → "Not Found"
      case 500 → "Server Error"
      case _ → "Unknown Status"

  func Grade (int:score) → string
    !
    return match score
      case >= 90 → "A"
      case >= 80 → "B"
      case >= 70 → "C"
      case >= 60 → "D"
      case _ → "F"

  func Describe (int:value) → string
    !
    return match value
      case var n when n > 100 → "large positive"
      case var n when n > 0 → "small positive"
      case 0 → "zero"
      case var n when n > -100 → "small negative"
      case _ → "large negative"

  func Main () → string
    !
    return GetStatusMessage(404) + ":" + Grade(95) + ":" + Describe(101)
```

`Main` returns `"Not Found:A:large positive"`. For nullable values, use `??`
when a missing value needs a fallback. For failures, use exceptions and
`try`/`catch`; see [Types](https://calor.dev/docs/syntax-reference/types/#failure-uses-exceptions).

### List patterns

List patterns use brackets: `[]` matches an empty list and `[var first]`
matches one element. A single `..` can skip elements at the start, middle or
end. Use `.. var rest` to bind that slice, as in
`[var first, .. var rest, var last]`.

Binding an array slice requires the `alloc` effect; bare `..` does not allocate.
Other list-like receiver types currently retain unresolved effects rather than
acquiring an array's purity contract.

### Statement match

A statement match uses indented case bodies, not expression arrows. A body can
contain several statements, including an explicit return.

```calor
module MatchBlocks
  func Word (int:value) → string
    ! cw
    match value
      case 1
        return "one"
      case 2
        Console.WriteLine("matched two")
        return "two"
      case _
        return "other"
```

`Word(2)` prints `"matched two"` and returns `"two"`. The console-write effect
is explicit even though the other branches do not print.

## Iterators and yield

Use `yield expression` to produce the next value and `yield break` to stop.
Both forms stay on one physical line. A bare `yield` is not termination.
The function's declared return type is the actual iterator carrier.

```calor
module IteratorValues
  using System.Collections.Generic
  func Count () → IEnumerable<int>
    !
    yield 1
    yield 2
    yield break

  func Main () → int
    !
    var int:sum = 0
    each int:item in Count()
      set sum sum + item
    return sum
```

`Main()` returns `3`. Calling `Count()` produces an enumerable; enumeration
runs its body. Yields are detected structurally inside loops, matches and
other statement containers, but a nested lambda's yield does not turn its
enclosing function into an iterator.

Iterator parameters must be by value, not `ref`, `in` or `out`. C#-illegal
suspension points are rejected before emission: value-yields in a catch,
unsafe, fixed or try-with-catch region; every yield in a finally; and yields
in constructors, property/indexer/event accessors, operators, async callables
and lambdas. Property and indexer iterators remain fail-closed rather than
receiving guessed deferred-execution semantics.

## Identity and refactoring

Source headers contain names, not IDs. Tools maintain declaration identity in
the project's `.calor/ids.json` sidecar. Use identity-aware
[rename and move operations](https://calor.dev/docs/guides/rename-and-move/) rather than inserting
IDs into loops or functions.
