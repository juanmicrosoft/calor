# Calor syntax exemplar (reference sheet)

Calor is an indentation-only DSL (2 spaces per level, Python-style) that compiles
to C#. **Never write structural closer tags**; blocks end by dedent. Calls use
parentheses, block lambdas use indentation, and constructors and empty collection
literals use ordinary constructor calls.

Every complete `module` program in the "Complete programs" section below compiles
(the compiler's own tests prove it); the reference blocks show the shape of each
construct, and every idiom in them is exercised by one of those programs.

## Core syntax

```
module Name                        Module
func Name public (string:x) → string  Function, inline signature (private instead of public)
!                                  Effects: ! pure; fs:r, fs:w, fs:rw file I/O;
                                   mut collection/heap mutation; cw console; comma-join
let string:name = expr             Immutable binding (type annotation optional: let name)
var int:name = 0                   Mutable binding (var required to reassign)
set name expr                      Reassign a mutable binding
int:x | (pre using #)              Precondition: parameter refinement (# is its value)
=> post                            Postcondition (post can use result)
return expr                        Return (bare return for void)
Console.WriteLine(expr)             Print line
if cond / else if cond / else      If / else-if / else (else if/else at if's column)
while cond                         While loop
for i from 0 to 9 step 1           For loop, i from 0 to 9 step 1 (inclusive)
each x in coll                     Foreach over list/array
each k, v in dict                  Foreach over dictionary
```

Expressions use infix operators: `a + b`, `a == b`, `p && q`, `!p`,
`i < n`, `n % 3`. String `+` concatenates. Literals:
`42`, `"hi"`, `true`. Escapes in strings: `\"`, `\n`, `\r`.

## Calls

```
Obj.Method(arg1, arg2)              comma-separated arguments in parentheses
let string[]:lines = File.ReadAllLines(path)
File.AppendAllText(path, key + ("=" + (value + "\n")))
let bool:ok = File.Exists(path)
let int:n = LocalFunc(x)            user functions are called the same way
```

## Strings (properties and method calls)

```
s.Length                           s.Substring(start, count)
s.Contains(sub)                    s.IndexOf(sub, StringComparison.Ordinal)
s.StartsWith(pre)                  s.Replace(old, new)
s.Trim()  s.ToUpper()  s.ToLower()  a.Equals(b)  s.EndsWith(suf)
let string:c = line.Substring(i, 1)  // single char at i, as a string
```

## Lists and dictionaries

```
let List<string>:items = new List<string>()  empty list literal
items.Add(x)                        items.Add(x)         [needs mut effect]
let int:n = items.Count             items.Count
let string:e = items[i]             items[i]
if !items.Contains(k)              Contains check (dict key: d.ContainsKey(k))
let Dictionary<string,int>:ages = new Dictionary<string,int>()  empty dict literal
set ages[k] v                       ages[k] = v          [needs mut effect]
```

A function whose body mutates a collection (`Add`, dictionary assignment, indexed
assignment) must declare `mut` in `! ...`; file reads/writes need `fs:r` / `fs:w` / `fs:rw`.
Callers must declare (at least) the union of their callees' effects.

**Arrays vs lists (common trap):** `File.ReadAllLines` returns an ARRAY — bind it
as `string[]`. Do NOT copy `string[]` into signatures that require `List<string>`; match
the type the surrounding surface declares.

## Complete programs (the compiler's tests prove every one compiles)

```calor
module Contracts
  func Square public (int:x | (# >= 0)) → int
    !
    => result >= 0
    return x * x

  func Divide public (int:a, int:b | (# != 0)) → int
    !
    return a / b
```

```calor
module Branching
  func Sign public (int:x) → int
    !
    if x > 0
      return 1
    else if x < 0
      return 0 - 1
    else
      return 0
```

```calor
module Files
  func Append public (string:path, string:key, string:value) → void
    ! fs:w
    File.AppendAllText(path, key + ("=" + (value + "\n")))

  func CountLines public (string:path) → int
    ! fs:r
    let bool:ok = File.Exists(path)
    if !ok
      return 0
    let string[]:lines = File.ReadAllLines(path)
    return lines.Length
```

```calor
module Strings
  func FirstField public (string:line) → string
    !
    let int:i = line.IndexOf(",", StringComparison.Ordinal)
    if i < 0
      return line
    return line.Substring(0, i)
```

```calor
module Collections
  func Tally public (string:key) → int
    ! mut,alloc
    let Dictionary<string,int>:counts = new Dictionary<string,int>()
    set counts[key] 1
    return counts[key]
```

```calor
module Effects
  func Greet public (string:name) → void
    ! cw
    Console.WriteLine("Hello")
    Console.WriteLine(name)
```

```calor
module Loops
  func PrintOneToFive public () → void
    ! cw
    for i from 1 to 5 step 1
      Console.WriteLine(i)
```

```calor
module Bindings
  func Demo public () → void
    ! cw
    let string:greeting = "Ada"
    var int:count = 0
    Console.WriteLine(greeting)
    Console.WriteLine(count)
```

```calor
module Classes
  class Greeter public
    func Greet public () → string
      !
      return "hello"
```

## Common mistakes (these do NOT compile — shown so you avoid them)

```
=> RESULT >= 0       wrong; the return value is lowercase: => result >= 0
if {x > 0}           wrong; the condition is an expression, not braces
```

Structural closer tags and declaration IDs are removed. Use indentation only
(a block ends on dedent), `else` / `else if` for branches, and an inline function
signature: `func Add public (int:a, int:b) → int`.

Effects: `! cw` declares console write; declare effects on any function that
performs I/O. See the `calor://effects` resource for the full effect catalog.
