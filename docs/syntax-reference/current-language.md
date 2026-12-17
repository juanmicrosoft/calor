---
layout: default
title: Current language reference
parent: Syntax Reference
nav_order: 0
permalink: /syntax-reference/current-language/
---

<!-- Generated from src/Calor.Compiler/Resources/Teaching/reference.json by calor self-check docs --fix. Do not edit. -->

# Current Calor language reference

Write .calr files. Bodies use two-space indentation and structural blocks end at dedent.
Effects (!) and postconditions (=>) occur before the first body statement. result is the body result.
Use declaration /// documentation. Tooling owns source identities; do not write declaration IDs.
module FileLabel Contoso.Tools: an optional namespace follows the label, which is not itself a namespace.
Construct sections summarize; calor_help action=syntax and hover add every rule and C# equivalent.
Preserved C# (a `raw` frame) is converter-owned: never edit the frame. To change it, edit its C# as text (the original `.cs`, the receipt's `Original.Text`, or a whole-file frame's payload), pass that text as `source` to `calor_convert` with `outputPath` set to the `.calr` file, then run `calor_compile`.

## Calor Language Overview

Module, class and function bodies use indentation and lowercase, space-separated headers.
Functions use func, type:name parameters and → returnType; public visibility is the default.
Types and members include class, record, interface, property and this[...] indexer declarations.
Use let for immutable bindings, var for mutable bindings and set for updates.
Control flow includes if/else if/else, while, each collection iteration and two distinct for modes.
Contracts and authoritative effects describe obligations and side effects with parameter refinements (| (# > 0)), => and !.
Async functions distinguish their body result from the callable Task or ValueTask carrier.
Expressions use C# precedence, postfix calls and indexing. Collections use ordinary .NET types.
Types use C# names, T[] arrays and T? nullability. Literals include 42, true, "hello" and 18.00m.
CLI/project/MCP compilation and editor diagnostics import System only by default; Tasks, LINQ and IO are not implied. Low-level APIs remain standalone. Use --no-implicit-system, CalorImplicitSystemUsing=false, or the MCP/LSP implicitSystem setting to opt out. SDK ImplicitUsings and explicit imports are independent. Downstream C# needs the same context. Aliases or fully qualified names resolve CS0104 ambiguity; imports never make raw C# native or unknown calls pure.
Query a specific feature for complete examples; use action=features for conversion support.

## object instantiation

Creates an instance with constructor-call syntax; a zero-argument constructor still uses ().

Syntax: `new ClassName(arg1, arg2)` Examples: complete_objects.

## variable declaration

let declares an immutable binding; var a mutable one. Both infer an omitted type; var is mutability, not type inference.

Syntax: `let type:name = expression; var type:name = expression` Examples: primer_bindings, nested_arrays.

## method definition

Declares a class method with the module function header; public is the default.

Syntax: `func Name (type:param, ...) → returnType` Examples: task_28.

## function definition

Declares a function or class method, public by default. Parameter modifiers precede the type; functions in a named static module are implicitly static.

Syntax: `func Name (type:param, ...) → returnType` Examples: primer_contracts.

## lambda expression

Creates a lambda with an expression or indented statement body. An explicit row follows the parameters on the same line: (int:x) ! cw => body; empty ! is pure. No brace bodies.

Syntax: `(type:name, ...) => expression; indented statements after =>` Examples: task_25, complete_postfix.

## property definition

Declares a property with indented get, set or init accessors; empty accessor bodies are auto-implemented. Restricted visibility follows the keyword: set private.

Syntax: `property type:Name` Examples: task_31, task_32.

## indexer definition

Declares an indexer with inline typed parameters and indented get/set accessors.

Syntax: `this[int:index] → resultType` Examples: complete_indexer.

## property access vs method call

Properties and fields use bare member access; parentheses invoke a method.

Syntax: `Property: obj.Property. Method: obj.Method(arg).` Examples: task_31, complete_objects.

## for loop

Two distinct counted loops. from/to/step snapshots start, end and step once and includes the endpoint (step defaults to +1; zero throws). The =/semicolon form reevaluates its condition each iteration and updates after the body or continue. Do not swap one for the other. Count with from/to when the bound cannot change in the body; use while otherwise.

Syntax: `for i from start to end step stepValue; for i = start; condition; i = next` Examples: primer_loops, complete_reevaluated_for, copilot_smoke.

## foreach loop

each iterates a collection with an indented body; an explicit type precedes the item name, and two names deconstruct each element.

Syntax: `each item in collection; each Type:item in collection; each key, value in collection` Examples: task_14, task_16.

## while loop

Evaluates the condition before each iteration and executes an indented body while true.

Syntax: `while condition` Examples: task_12.

## if statement

Branches have indented bodies; else if and else align with if. An else whose body is only an if is an error (Calor0100); write else if.

Syntax: `if condition; else if condition; else` Examples: primer_branching.

## ternary / conditional expression

Use a conditional expression when a condition chooses a value; use if for statement bodies and side effects. Only the selected branch evaluates.

Syntax: `condition ? trueValue : falseValue` Examples: task_4.

## return statement

Returns a value or exits a void-result body.

Syntax: `return expression; return` Examples: task_4.

## class definition

Declares a class, public by default, with indented members.

Syntax: `class Name` Examples: primer_classes, complex_class.

## async method

An async function with output T is callable as Task<T> but its body returns T; void output produces Task. Postconditions describe the body result.

Syntax: `func Name async (type:param, ...) → returnType` Examples: complex_async.

## await expression

Awaiting Task<T> or ValueTask<T> produces T; a non-generic carrier produces no value. await can be a statement.

Syntax: `await expression` Examples: complex_async.

## try catch

An indented try body with catch clauses and/or finally; catch types, binders and filters are optional.

Syntax: `try; catch ExceptionType:name when condition; finally` Examples: complex_async.

## throw statement

Throws an exception; bare throw inside a catch rethrows with the original stack.

Syntax: `throw expression; throw` Examples: task_8.

## side effects

Declares effects before the first body statement. Public/protected boundaries need an own row (empty ! is Pure); private/internal bodies infer theirs and reject annotations. Callback, returned-callback and delegate types need explicit rows, ! unknown when no contract is known. Unknown is not permission: strict invocation fails.

Syntax: `! effect1,effect2,...` Examples: primer_effects.

## precondition

A parameter refinement, with # for the value, checked on entry and every reassignment: (int:lo, int:hi | (# > lo)). Use a refinement, not an if-throw guard. Failure throws ArgumentOutOfRangeException.

Syntax: `type:name | (condition on #)` Examples: primer_contracts.

## postcondition

Declared before the first body statement; result is the body return value, not an async task.

Syntax: `=> condition` Examples: primer_contracts.

## module invariant

A module invariant is emitted as a C# comment and checked by neither runtime nor verifier (Calor0303 warns). Use a refinement or => postcondition.

Syntax: `invariant condition` Examples: complete_invariant.

## method call

Calls take comma-separated arguments; named arguments use name: value and ref, out, in precede values.

Syntax: `target(arg1, arg2); target<T>(arg); Factory()(arg)` Examples: primer_files, complete_postfix.

## field definition

Declares a field, type before name, with optional visibility, modifiers and initializer; public is the default.

Syntax: `field type:name private = expression` Examples: task_33.

## interface definition

Declares an interface with indented func signatures; explicit visibility follows the name and type parameters.

Syntax: `interface Name` Examples: complete_interface.

## enum definition

Declares an enumeration with indented members and optional values; the underlying type defaults to int.

Syntax: `enum Name byte` Examples: complex_enum.

## constructor

Declares a constructor; a base(args) or this(args) initializer is the first body clause.

Syntax: `ctor (type:param, ...)` Examples: task_33.

## switch expression

Use return match; indent statement arms. Branching on one value against 3 or more constants uses match; otherwise use if. Module-level union Pet (Cat, Dog) names existing types (C# 15, .NET 11). Cover each with unguarded typed arms or case _.

Syntax: `match expression with indented case pattern → result arms` Examples: complex_enum.

## null check

?? returns the left value when non-null, else the fallback; ?. reads the member only on a non-null target.

Syntax: `left ?? fallback; target?.Member` Examples: task_6.

## using statement

At file scope, using imports a namespace or alias; in a body, using type:name = resource disposes on exit. System is already imported.

Syntax: `using System.Text; using Text = System.Text; namespace using Text = System.Text; using type:name = resource` Examples: complete_using, complete_namespace, complete_block_namespace.

## generic type

Generic parameters follow the declaration name; indented where clauses add constraints.

Syntax: `class Repository<T>` Examples: task_29.

## LINQ query

Enumerable.Where on an array with a pure typed predicate and Enumerable.ToArray on an IEnumerable<int> compile in an empty row, including under strict checking. Default to a loop for transformations and queries: it measured fewer tokens.

Syntax: `System.Linq.Enumerable.Where(collection, predicate)` Examples: complete_linq.

## string interpolation

Ordinary strings interpolate ${expression}; \${0} keeps literal text and ${name,-8} aligns. int, long and double holes such as ${i}, ${l:D3}, ${d:F2} compile in an empty row.

Syntax: `Inline: "text ${expression} text"` Examples: complete_interpolation.

## break and continue

break exits the nearest loop; continue goes to its next iteration (a C#-form for still updates).

Syntax: `break; continue` Examples: complete_break_continue.

## record type

Record class by default. Use record Point struct or record Point struct readonly for value types. Only mutable structs synthesize set instead of init.

Syntax: `record Point (int:X, int:Y)` Examples: complete_records.

## Array Creation/Initialization

Creates an array from a typed initializer or explicit dimensions; multidimensional arrays keep their rank.

Syntax: `new int[]{1, 2, 3}; new int[length]; new int[rows, columns]` Examples: complete_arrays.

## static class

A nested module declares a named static container with implicitly static functions; class Counter static is rejected.

Syntax: `module Counter` Examples: complete_static_class.

## virtual method

Declares a virtual class method using virtual. Derived classes may override it.

Syntax: `func Name virtual (type:param, ...) → returnType` Examples: complete_inheritance.

## override method

Overrides a virtual or abstract base method using override.

Syntax: `func Name override (type:param, ...) → returnType` Examples: complete_inheritance.

## abstract class

Declares an abstract class using abstract. It cannot be instantiated directly.

Syntax: `class Name abstract` Examples: complete_inheritance.

## abstract method

Declares an abstract class method using abstract, without a body. Concrete derived classes must implement it.

Syntax: `func Name abstract (type:param, ...) → returnType` Examples: complete_inheritance.

## sealed class

Declares a sealed class using sealed. It cannot be inherited from.

Syntax: `class Name sealed` Examples: complete_inheritance.

## lock statement

Runs an indented body while holding the monitor.

Syntax: `lock gate` Examples: complete_sync.

## todo comment

Use ordinary comments for todo items, fixmes and hacks.

Syntax: `// TODO: description` Examples: complete_documentation.

## obsolete attribute

A /// deprecated line gives the version and optional replacement.

Syntax: `/// deprecated version [Replacement]` Examples: complete_documentation.

## complexity documentation

Document algorithmic complexity in an ordinary comment.

Syntax: `// Complexity: O(n)` Examples: complete_documentation.

## access modifiers

Public is the default. Visibility words follow the declaration name and generic parameters; compound forms are two words: protected internal and private protected.

Syntax: `public (default), private, protected, internal, protected internal, private protected` Examples: complete_documentation.

## event definition

Declares an event with optional add and remove bodies. Use add target.Event handler or remove target.Event handler.

Syntax: `event DelegateType:Name` Examples: task_23.

## operator overload

Declares an operator or conversion (op implicit/explicit) with an indented body. Public operators require a standalone ! row; a missing row is a parse error.

Syntax: `op + (type:left, type:right) → resultType; op implicit (type:value) → resultType` Examples: complex_class.

## decimal literal

Decimal literals use the m/M suffix; unsuffixed fractional literals are double.

Syntax: `18.00m (or M suffix)` Examples: complete_decimal.

## char type

Single Unicode character. Uses 'char' type name directly (no abbreviation).

Syntax: `char` Examples: task_41.

## yield return

Yields a value from an iterator or ends iteration; do not materialize the sequence eagerly.

Syntax: `yield expression; yield break` Examples: complex_yield.

## delegate definition

Declares a delegate with inline parameters and an optional indented ! row. Omission and ! unknown mean Unknown; empty ! means Pure.

Syntax: `delegate Name (type:param, ...) → returnType` Examples: task_26.

## preprocessor directive

pp CONDITION includes indented code; pp elif and pp else align with the opening pp.

Syntax: `pp CONDITION; pp elif CONDITION; pp else` Examples: complete_preprocessor.

## struct definition

Declares a value type with the struct modifier.

Syntax: `class Name struct` Examples: complete_struct.

## generic type constraint

Adds generic constraints before a declaration body; in a quantified contract, where is a guard instead.

Syntax: `where T : class, new()` Examples: task_30.

## do-while loop

Runs the body at least once; the trailing while aligns with do.

Syntax: `do indentedBody; while condition at the do indentation` Examples: task_13.

## partial class

Defines part of a class that can be split across multiple files. Uses the 'partial' modifier.

Syntax: `class Name partial` Examples: complete_partial.

## unsafe block

An indented unsafe body; it is not permission to bypass diagnostics.

Syntax: `unsafe` Examples: complete_unsafe.

## null-coalescing assignment

Use a null check and set; assignment expressions, including ??=, are not authored forms.

Syntax: `if x == null
  set x fallback` Examples: complete_nullable.

## attribute

Attach metadata after a declaration header. Put [@assembly:System.CLSCompliant(true)] or [@module:Name] after file imports and before declarations.

Syntax: `Attach [@AttributeName] or [@Attr(arg1, arg2)] after a declaration header` Examples: complete_struct.

## is pattern with combinators

Combine conditions with infix &&, || and unary !; these are expressions, not pattern headers.

Syntax: `(x > 0) && (x < 100); (x < 0) || (x > 100)` Examples: complete_patterns.

## range expression

Half-open C# ranges and index-from-end go inside brackets; a slice is a new array, not an alias.

Syntax: `array[start..end]; array[^offset]; array[start..]` Examples: complete_ranges.

## positional and property patterns

For handwritten decomposition, use if/else if with explicit comparisons.

Syntax: `Supported in C# → Calor migration; use if chains for handwritten decomposition.` Examples: complete_patterns.

## #pragma warning directive

Query calor_help action=features for current support; do not handwrite passthrough.

Syntax: `No authored Calor form`

## tuple type and tuple literal

Tuple types and literals are comma-separated: (int, string), (1, "hello"), named (int X, int Y). A parenthesized single expression is grouping.

Syntax: `(Type1, Type2) for types; (expr1, expr2) for literals` Examples: complete_tuples.

## null coalescing operator

Returns left when non-null; otherwise evaluates and returns fallback. Coalescing associates right.

Syntax: `left ?? fallback` Examples: complete_nullable.

## null conditional operator

Accesses Member only when target is non-null; otherwise returns null.

Syntax: `target?.Member` Examples: complete_objects.

## goto case / goto default

Jumps to a match case, the default arm, or a label written name:; the selector is not reevaluated.

Syntax: `goto case expression; goto default; goto label` Examples: complete_goto.

## string operations

Strings use C# properties, UTF-16 indexing and methods. string.Concat(a, b), Contains, Substring, Trim, TrimStart, TrimEnd and IndexOf(value, StringComparison.Ordinal) compile in an empty row.

Syntax: `left + right; text.Length; text[index]; text.Contains(character); text.IndexOf(character); string.Concat(a, b); text.IndexOf(value, StringComparison.Ordinal)` Examples: primer_strings, task_37, task_38.

## character operations

Characters use single-quoted literals, indexing, casts and char methods; a char is not a one-character string.

Syntax: `text[index]; (int)character; char.IsDigit(character); '0'` Examples: task_36, task_41, task_42.

## array element access

Use T[] and T[][] for jagged arrays. File.ReadAllLines returns string[], not List<string>.

Syntax: `items[index]` Examples: nested_arrays, primer_files.

## variable assignment

set updates bindings, fields or indexed storage; dictionary stores are upserts. Increment/decrement and compound assignment aliases are not separate expression forms.

Syntax: `set target expression; set receiver[index] expression` Examples: task_27.

## primitive types

Use C# type names, T? and T[]. Literal suffixes: L, U, UL, m/M, f/F. Absence and failure use nullability and exceptions.

Syntax: `int, long, short, sbyte, byte, ushort, uint, ulong, float, double, decimal, string, bool, char, object, void, T?, T[]` Examples: primer_bindings, task_6.

## Infix expressions and precedence

Infix operators with C# precedence and postfix calls/indexing; ?? and ?: associate right. Express implication as !p || q.

Syntax: `a + b; p && q; !p; condition ? yes : no; f(x); receiver[index]` Examples: task_4, task_10, nested_arrays, complete_postfix.

## quantified contracts

forall/exists ranges are half-open; an empty range is vacuous for forall and false for exists. Use where for other guards.

Syntax: `forall int:i in start..end : body; exists int:i in start..end : body; forall int:i where guard : body` Examples: task_39, task_40.

## collection operations

List<T>, Dictionary<K,V> and HashSet<T> are distinct from arrays. Mutating them requires mut; significant allocation requires alloc. Dictionary indexed updates are upserts.

Syntax: `items.Add(value); set counts[key] value; items.Count; items.Contains(value)` Examples: task_14, task_15, task_16, primer_collections, copilot_smoke.

## Staged section call

Legacy section-call delimiters are retired. This migration lookup points to ordinary postfix calls, not a compatibility syntax. A manifest effect charge alone does not establish authoritative method metadata or a purity proof.

Syntax: `target<T>(arg)`

## module definition

At file scope, labels the compilation unit; an optional namespace follows (omitted means global). A nested module declares a named static container.

Syntax: `module FileLabel Contoso.Tools` Examples: complete_namespace, complete_block_namespace, complete_static_class.

## enum extension methods

Enum extensions are an ordinary named static module whose first parameter has this before its type.

Syntax: `module ModeExtensions; func IsActive (this Mode:value) → bool` Examples: complete_enum_extensions.

## introduction version metadata

A /// since line before a declaration records its introduction version.

Syntax: `/// since 1.0.0` Examples: complete_documentation.

## breaking change metadata

A /// breaking line records a version and one string description; repeat it for several changes.

Syntax: `/// breaking 2.0.0 "Description of the change"` Examples: complete_documentation.

## Example complete_records

Native record construction and copying

```calor
module Records
  record Point (int:X, int:Y = 2)
  func Create () → Point
    ! alloc,mut
    return new Point(1)
  func Shift (Point:point) → Point
    ! alloc,mut
    return point with { X = 3 }
```

## Example copilot_smoke

Collection allocation, loop mutation and count

```calor
module CopilotSmoke
  func Collect (int:n) → int
    ! mut,alloc
    let List<int>:items = new List<int>()
    for i from 1 to n step 1
      items.Add(i)
    let int:count = items.Count
    return count
```

## Example complete_arrays

Array values and indexed access

```calor
module ArrayValues
  func First () → int
    ! alloc
    let items = new int[]{10, 20, 30}
    return items[0]
```

## Example task_0

ReadInput

```calor
module AgentReference0
  func ReadInput () → string?
    ! cr
    let line = Console.ReadLine()
    return line
```

## Example task_1

PrintValue

```calor
module AgentReference1
  func PrintValue (int:x) → void
    ! cw
    Console.WriteLine(x)
```

## Example task_2

ClampScore

```calor
module AgentReference2
  func ClampScore (int:score) → int
    !
    let int:value = Math.Clamp(value: score, min: 0, max: 100)
    return value
```

## Example task_3

SquareRoot

```calor
module AgentReference3
  func SquareRoot (int:x | (# >= 0)) → int
    !
    return x
```

## Example task_4

Abs

```calor
module AgentReference4
  func Abs (int:x) → int
    !
    => (result >= 0)
    return ((x < 0) ? (0 - x) : x)
```

## Example task_5

PrintNumber

```calor
module AgentReference5
  func PrintNumber (int:x) → void
    ! cw
    Console.WriteLine(x)
```

## Example task_6

TryDouble

```calor
module AgentReference6
  func TryDouble (int:x) → int?
    !
    if (x > 0)
      return (x * 2)
    else
      return null
```

## Example task_7

TryParseDigit

```calor
module AgentReference7
  func TryParseDigit (char:c) → int?
    !
    if ((c >= '0') && (c <= '9'))
      return (c - '0')
    else
      return null
```

## Example task_8

SafeDivide

```calor
module AgentReference8
  func SafeDivide (int:a, int:b) → int
    ! alloc,throw
    if b != 0
      return a / b
    else
      throw new ArgumentException("Division by zero")
```

## Example task_9

Classify

```calor
module AgentReference9
  func Classify (int:n) → string
    !
    if (n < 0)
      return "negative"
    else if (n == 0)
      return "zero"
    else
      return "positive"
```

## Example task_10

Max

```calor
module AgentReference10
  func Max (int:a, int:b) → int
    !
    if (a >= b)
      return a
    else
      return b
```

## Example task_11

GetGrade

```calor
module AgentReference11
  func GetGrade (int:score) → string
    !
    var string:grade = "F"
    if (score >= 90)
      set grade "A"
    else if (score >= 80)
      set grade "B"
    else if (score >= 70)
      set grade "C"
    else
      set grade "F"
    return grade
```

## Example task_12

Countdown

```calor
module AgentReference12
  func Countdown () → void
    ! cw
    var int:count = 5
    while (count > 0)
      Console.WriteLine(count)
      set count (count - 1)
```

## Example task_13

DoWhileDemo

```calor
module AgentReference13
  func DoWhileDemo () → void
    ! cw
    var int:x = 0
    do
      Console.WriteLine(x)
      set x (x + 1)
    while (x < 3)
```

## Example task_14

SumList

```calor
module AgentReference14
  func SumList () → int
    ! alloc,mut
    let List<int>:nums = new List<int>()
    nums.Add(10)
    nums.Add(20)
    nums.Add(30)
    var int:sum = 0
    each n in nums
      set sum sum + n
    return sum
```

## Example task_15

GetListLength

```calor
module AgentReference15
  func GetListLength (int:n | (# >= 0)) → int
    ! alloc,mut
    let List<int>:nums = new List<int>()
    for i from 1 to n step 1
      nums.Add(i)
    return nums.Count
```

## Example task_16

PrintDictionary

```calor
module AgentReference16
  func PrintDictionary (Dictionary<string,int>:scores) → void
    ! cw
    each k, v in scores
      Console.WriteLine(k)
      Console.WriteLine(v)
```

## Example task_17

GetDataAsync

```calor
module AgentReference17
  func GetDataAsync async () → Task<int>
    !
    return 42
```

## Example task_18

GetStatus

```calor
module AgentReference18
  func GetStatus (int:code) → string
    !
    return match code
      case 200 → "OK"
      case 404 → "Not Found"
      case 500 → "Server Error"
      case _ → "Unknown"
```

## Example task_19

DayName

```calor
module AgentReference19
  func DayName (int:day) → int
    !
    return match day
      case 1 → 100
      case 2 → 100
      case 3 → 100
      case 4 → 100
      case 5 → 100
      case 6 → 200
      case 7 → 200
      case _ → 0
```

## Example task_20

GetGrade

```calor
module AgentReference20
  func GetGrade (int:score) → string
    !
    return match score
      case >= 90 → "A"
      case >= 80 → "B"
      case >= 70 → "C"
      case _ → "F"
```

## Example task_21

Describe

```calor
module AgentReference21
  func Describe (int:x) → string
    !
    return match x
      case var n when (n > 100) → "large"
      case var n when (n < 0) → "negative"
      case 0 → "zero"
      case _ → "normal"
```

## Example task_22

IsSingleDigit

```calor
module AgentReference22
  func IsSingleDigit (int:n) → bool
    !
    return match n
      case 0 → true
      case 1 → true
      case 2 → true
      case 3 → true
      case 4 → true
      case 5 → true
      case 6 → true
      case 7 → true
      case 8 → true
      case 9 → true
      case _ → false
```

## Example task_23

Event declaration

```calor
module AgentReference23
  class EventPublisher
    event EventHandler:OnDataReceived
```

## Example task_24

ApplyDouble

```calor
module AgentReference24
  func ApplyDouble (int:x) → int
    !
    let Func<int,int>:doubler = (int:n) => (n * 2)
    return doubler(x)
```

## Example task_25

ApplyComplex

```calor
module AgentReference25
  func ApplyComplex (int:x) → int
    !
    let Func<int,int>:process = (int:n) =>
      return n > 0 ? n * 2 : 0
    return process(x)
```

## Example task_26

MathOperation

```calor
module AgentReference26
  delegate MathOperation (int:x, int:y) → int
    ! unknown
```

## Example task_27

Accumulate

```calor
module AgentReference27
  func Accumulate (int:n) → int
    !
    var int:acc = 0          // Bind mutable variable acc = 0
    set acc (acc + n)   // Assign acc = acc + n
    set acc (acc + n)   // Assign again
    set acc (acc + n)   // And again
    return acc
```

## Example task_28

Calculator

```calor
module AgentReference28
  class Calculator
    func Add (int:a, int:b) → int
      !
      return (a + b)
```

## Example task_29

Container

```calor
module AgentReference29
  class Container<T>
    field T:_value private
    func Get () → T
      !
      return _value
    func HashSet (T:value) → void
      ! mut
      set _value value
```

## Example task_30

Repository

```calor
module AgentReference30
  class Repository<T>
    where T : class
    field List<T>:_items private = new List<T>()
    func Add (T:item) → void
      ! mut
      _items.Add(item)
    func Count () → int
      !
      return _items.Count
```

## Example task_31

Product

```calor
module AgentReference31
  class Product
    field double:_price private
    property double:Price
      get
        return _price
      set
        set _price value
```

## Example task_32

Person

```calor
module AgentReference32
  class Person
    property string:Name
      get
      set
```

## Example task_33

Person

```calor
module AgentReference33
  class Person
    field string:_name private
    field int:_age private
    ctor (string:name, int:age)
      set _name name
      set _age age
    func GetName () → string
      !
      return _name
```

## Example task_34

AbsoluteValue

```calor
module AgentReference34
  func AbsoluteValue (int:x) → int
    !
    => (result >= 0)
    => (!((x >= 0)) || (result == x))
    => (!((x < 0)) || (result == (0 - x)))
    return ((x < 0) ? (0 - x) : x)
```

## Example task_35

LogToFileAndConsole

```calor
module AgentReference35
  func LogToFileAndConsole (string:path, string:message) → void
    ! cw,fs:w
    Console.WriteLine(message)
    File.AppendAllText(path, message)
```

## Example task_36

GetFirstChar

```calor
module AgentReference36
  func GetFirstChar (string:s | (#.Length > 0)) → char
    !
    return s[0]
```

## Example task_37

StringContains

```calor
module AgentReference37
  func StringContains (string:s, string:sub) → bool
    !
    if sub.Length > s.Length
      return false
    var int:start = 0
    while start <= s.Length - sub.Length
      var int:offset = 0
      while offset < sub.Length && s[start + offset] == sub[offset]
        set offset offset + 1
      if offset == sub.Length
        return true
      set start start + 1
    return false
```

## Example task_38

BuildGreeting

```calor
module AgentReference38
  func BuildGreeting (string:name) → string
    ! alloc,mut
    let System.Text.StringBuilder:sb = new System.Text.StringBuilder()
    sb.Append("Hello, ")
    sb.Append(name)
    sb.Append("!")
    return sb.ToString()
```

## Example task_39

AllPositive

```calor
module AgentReference39
  func AllPositive (int[]:arr, int:n | (# == arr.Length)) → bool
    !
    => !result || !(exists int:i in 0..n : arr[i] <= 0)
    var bool:allPos = true
    for i from 0 to arr.Length - 1 step 1
      if arr[i] <= 0
        set allPos false
    return allPos
```

## Example task_40

HasNegative

```calor
module AgentReference40
  func HasNegative (int[]:arr, int:n | (# == arr.Length)) → bool
    !
    => result == (exists int:i in 0..n : arr[i] < 0)
    for i from 0 to arr.Length - 1 step 1
      if arr[i] < 0
        return true
    return false
```

## Example task_41

DigitValue

```calor
module AgentReference41
  func DigitValue (char:c | (char.IsDigit(#))) → int
    !
    return c - '0'
```

## Example task_42

Offset

```calor
module AgentReference42
  func Offset (char:c) → int
    !
    return (c - '0')
```

## Example primer_contracts

Contracts

```calor
module Contracts
  func Square (int:x | (# >= 0)) → int
    !
    => result >= 0
    return x * x

  func Divide (int:a, int:b | (# != 0)) → int
    !
    return a / b
```

## Example primer_branching

Branching

```calor
module Branching
  func Sign (int:x) → int
    !
    if (x > 0)
      return 1
    else if (x < 0)
      return (-1)
    else
      return 0
```

## Example primer_files

Files

```calor
module Files
  func Append (string:path, string:key, string:value) → void
    ! fs:w
    File.AppendAllText(path, (key + ("=" + (value + "\n"))))

  func CountLines (string:path) → int
    ! fs:r
    let bool:ok = File.Exists(path)
    if (!ok)
      return 0
    let string[]:lines = File.ReadAllLines(path)
    return lines.Length
```

## Example primer_strings

Strings

```calor
module Strings
  func FirstField (string:line) → string
    ! alloc, mut
    var int:end = 0
    while end < line.Length && line[end] != ','
      set end end + 1
    if end == line.Length
      return line
    let char[]:prefix = new char[end]
    var int:i = 0
    while i < end
      set prefix[i] line[i]
      set i i + 1
    return new string(prefix)
```

## Example primer_collections

Collections

```calor
module Collections
  func Tally (string:key) → int
    ! mut,alloc
    let Dictionary<string,int>:counts = new Dictionary<string,int>()
    set counts[key] 1
    return counts[key]
```

## Example primer_effects

Effects

```calor
module Effects
  func Greet (string:name) → void
    ! cw
    Console.WriteLine("Hello")
    Console.WriteLine(name)
```

## Example primer_loops

Loops

```calor
module Loops
  func PrintOneToFive () → void
    ! cw
    for i from 1 to 5 step 1
      Console.WriteLine(i)
```

## Example primer_bindings

Bindings

```calor
module Bindings
  func Demo () → void
    ! cw
    let string:greeting = "Ada"
    var int:count = 0
    Console.WriteLine(greeting)
    Console.WriteLine(count)
```

## Example primer_classes

Classes

```calor
module Classes
  class Greeter
    func Greet () → string
      !
      return "hello"
```

## Example nested_arrays

Nested array expressions

```calor
module NestedArrayExpressions
  func SumPair (int[]:data) → int
    !
    => (result == (data[0] + data[1]))
    var sum = 0
    set sum (sum + data[0])
    return (sum + data[1])

  func MixFirst (int[]:data, int:hash) → int
    !
    return (hash ^ data[0])
```

## Example complex_class

Class with Fields, Constructor + Operators

```calor
module PointModule
  class Point
    field int:_x private
    field int:_y private

    ctor (int:x, int:y)
      set this._x x
      set this._y y

    func Equals (Point?:other) → bool
      !
      if ((object?)other == null)
        return false
      else
        return ((this._x == other._x) && (this._y == other._y))

    func Equals override (object?:obj) → bool
      !
      return this.Equals(obj as Point)

    func GetHashCode override () → int
      !
      return (this._x ^ (this._y << 16))

    op == (Point:left, Point:right) → bool
      !
      if ((object)left == null)
        return ((object)right == null)
      else
        return left.Equals(right)

    op != (Point:left, Point:right) → bool
      !
      return (!(left == right))
```

## Example complex_async

Async Method with Try/Catch

```calor
module ConvertedModule
  using System
  using System.Threading.Tasks
  class DataService
    func FetchAsync async (string:url) → string
      !
      try
        await Task.Delay(100)
        return "data from " + url
      catch Exception:ex
        return "error: " + ex.Message
```

## Example complex_enum

Enum with Switch/Match

```calor
module ConvertedModule
  enum Status
    Pending
    Active
    Suspended
    Closed

  class StatusHelper
    func GetLabel static (Status:s) → string
      !
      return match s
        case Status.Pending → "Pending Review"
        case Status.Active → "Active"
        case Status.Suspended → "Temporarily Suspended"
        case Status.Closed → "Closed"
        case _ → "Unknown"
```

## Example complex_yield

Yield Iterator

```calor
module ConvertedModule
  using System.Collections.Generic

  class NumberGen
    func GetEvens (int:max) → IEnumerable<int>
      !
      for i from 0 to max step 2
        yield i
```

## Example complete_objects

objects

```calor
module Objects
  class Person
    property string:Name
      get
      set
  func Create () → Person
    ! alloc
    return new Person()
  func ReadName (Person:person) → string?
    !
    return person?.Name
```

## Example complete_indexer

indexer

```calor
module Indexers
  class Numbers
    this[int:index] → int
      get
        return index + 1
```

## Example complete_invariant

Postcondition in place of a module invariant

```calor
module Invariants
  func Read () → int
    !
    => result > 0
    return 1
```

## Example complete_interface

interface

```calor
module Interfaces
  interface ICounter
    func Count () → int
      !
  class Counter
    implements ICounter
    func Count () → int
      !
      return 1
```

## Example complete_using

using

```calor
module Resources
  func Read (string:value) → string
    ! alloc
    using System.IO.StringReader:reader = new System.IO.StringReader(value)
      return reader.ReadToEnd()
```

## Example complete_linq

Stable positive-array filtering (native loop alternative, not LINQ)

```calor
module Queries
  func Positive (int[]:values) → int[]
    ! alloc, mut
    let int[]:buffer = new int[values.Length]
    var int:count = 0
    each int:value in values
      if value > 0
        set buffer[count] value
        set count count + 1
    let int[]:filtered = new int[count]
    var int:index = 0
    while index < count
      set filtered[index] buffer[index]
      set index index + 1
    return filtered
```

## Example complete_interpolation

interpolation

```calor
module Interpolation
  func Greet (string:name) → string
    !
    return "Hello ${name}"
```

## Example complete_break_continue

break continue

```calor
module LoopControl
  func FirstPositive (int[]:values) → int
    !
    var int:answer = 0
    each int:value in values
      if (value <= 0)
        continue
      set answer value
      break
    return answer
```

## Example complete_inheritance

inheritance

```calor
module Inheritance
  class Base abstract
    func Read abstract () → int
      !
    func Label virtual () → string
      !
      return "base"
  class Derived sealed
    extends Base
    func Read override () → int
      !
      return 7
    func Label override () → string
      !
      return "derived"
```

## Example complete_sync

sync

```calor
module Synchronization
  func Read (object:gate) → int
    !
    lock (gate)
      return 7
```

## Example complete_documentation

documentation

```calor
module Documentation
  // TODO: add another algorithm.
  // Complexity: O(1).
  /// deprecated 1.0.0 ReadCurrent
  func Read () → int
    !
    return 7
  /// since 1.0.0
  /// breaking 2.0.0 "Returns the current value instead of the cached value."
  func ReadCurrent private () → int
    return 8
```

## Example complete_decimal

decimal

```calor
module Decimals
  func Price () → decimal
    !
    return 18.00m
```

## Example complete_preprocessor

preprocessor

```calor
module Preprocessor
  func Mode () → string
    !
    pp DEBUG
      return "debug"
    pp else
      return "release"
```

## Example complete_struct

struct

```calor
module Values
  class Point struct [@Serializable]
    property int:X
      get
      set
```

## Example complete_partial

partial

```calor
module PartialTypes
  class Counter partial
    func Read () → int
      !
      return 1
```

## Example complete_unsafe

unsafe

```calor
module UnsafeCode
  func Size () → int
    ! unsafe
    unsafe
      return 4
```

## Example complete_nullable

nullable

```calor
module NullableValues
  func DefaultName (string?:name) → string
    !
    var string?:value = name
    if (value == null)
      set value "unknown"
    return (value ?? "unknown")
```

## Example complete_patterns

patterns

```calor
module Patterns
  func InRange (int:value) → bool
    !
    return ((value > 0) && (value < 100))
```

## Example complete_tuples

tuples

```calor
module Tuples
  func Pair (int:value) → (int, string)
    !
    return (value, "value")
```

## Example complete_goto

goto

```calor
module Jumps
  func Normalize (int:value) → int
    !
    match value
      case 0
        goto case 1
      case 1
        return 1
      case _
        return 0
```

## Example complete_ranges

array ranges

```calor
module ArrayRanges
  func FirstTwo (int[]:values) → int[]
    !
    return values[0..2]
```

## Example complete_postfix

Expression-valued call target with an explicit pure delegate row

```calor
module PostfixCalls
  func Apply (Holder:h) → int
    !
    return h.Make()(41)
  class Holder
    func Make () → Func<int,int> !
      !
      return (int:x) ! => x + 1
```

## Example complete_reevaluated_for

Reevaluated counted-loop condition with a changing local bound

```calor
module ReevaluatedLoops
  func Count () → int
    !
    var int:limit = 3
    var int:count = 0
    for i = 0; i < limit; i = i + 1
      set count count + 1
      if i == 0
        set limit 4
    return count
```

## Example complete_static_class

Named static module with implicit static function

```calor
module StaticTypes
  module Counter
    func Read () → int
      !
      return 7
  func Run () → int
    !
    return Counter.Read()
```

## Example complete_namespace

Explicit file-scoped namespace, independent of the file label

```calor
module NamespaceFile Contoso.Tools
  using Text = System.Text
  class Box
    field Text.StringBuilder?:Builder
    func Read () → int
      !
      return 7
```

## Example complete_block_namespace

Explicit block namespace with the same CLR type identity

```calor
module BlockFile Contoso.Tools block
  using Text = System.Text
  class Box
    field Text.StringBuilder?:Builder
    func Read () → int
      !
      return 7
```

## Example complete_enum_extensions

Enum extension functions in their named static container

```calor
module EnumExtensionExample
  enum Mode byte
    Inactive = 0
    Active = 1
  module ModeExtensions
    func IsActive (this Mode:value) → bool
      !
      return value == Mode.Active
```
