---
layout: default
title: "Effects"
parent: Syntax Reference
nav_order: 6
---

# Effects

<!-- Generated from website/content/syntax-reference/effects.mdx by calor self-check docs --fix. Edit the source, not this file. -->

Effects declare the side effects a function may have. This is unique to Calor - traditional languages leave side effects implicit.

---

## Why Declare Effects?

In traditional languages, you must read the entire implementation to know if a function:
- Writes to console
- Reads files
- Makes network calls
- Modifies a database

Calor requires explicit effect declarations:

```calor
func SaveUser (User:user) → bool
  ! db:rw,net:rw           // Declares: database and network operations
  // ...
```

Now an agent knows immediately what side effects to expect.

---

## Effect Syntax

```calor
! cw,fs:w                 // Console write and filesystem write
!                         // No effects (pure function)
```

Place the effect declaration on its own indented line after the signature.
One `!` starts the row; separate effect codes with commas. A second bang
on the same row, as in `! !cw` or `! alloc, !e`, reports `Calor0403`
(unknown effect). It cannot start another row.
This is a template, not a complete function:

```calor
func Name (Type:parameter | (condition on #)) → ReturnType
  ! effects               // Here
  => condition
  // body
```

---

## Inferred Non-public Effects

Private and internal function and method bodies must omit their own effect row.
The compiler infers it from their bodies, including recursive calls. Callers
still need to cover those effects at public boundaries. An unknown inferred row
still fails strict checking; inference does not turn it into Pure.

A non-public virtual method's inferred body is not a contract for every possible
override. Open dispatch and method groups without a declared slot contract remain
Unknown. Writing an own row on a private/internal body reports `Calor0125`, with a suggested fix that removes the row. The fix is never applied automatically, because it edits an effect row.
This does not remove rows from callback types in its signature.

Public/protected functions and methods, public operators, interface and abstract methods, extern
methods, and delegate declarations require an explicit own row. A missing row
reports `Calor0124`; write `!` for Pure. An abstract, interface or extern method
has no body, so its callers are charged the row it declares. The compiler cannot
check an extern row against native code. A constructor's
body may always initialize (`mut`, `alloc`); anything more is `Calor0422` unless
the constructor declares an optional own row after its header (for example
`! throw` or `! unknown`), which then admits those effects too. Callers of `new`
are charged what the constructor body actually does either way.

Since 0.32 a call to an `extern` method is charged the row that method declares
(#1731). Before, callers were charged nothing, so a pure function could call an
`extern` method declared `! fs:w`. That call now reports `Calor0410`:

```calor expect=Calor0410
module ExternCharge
  class Native
    func WriteLog public static extern (string:path) → int
      ! fs:w
    func Run public static (string:path) → int
      !
      return Native.WriteLog(path)
```

Add `fs:w` to `Run`'s row to fix it. An `extern` method declared pure (`!`)
still costs its callers nothing. The row is the declaration's own statement:
nothing checks it against the native code. `calor convert` writes a pure row for
every `[DllImport]` method, so review those rows after converting.

Accessors work the same way since 0.30. A `get`, `set` or `init` body may always
mutate and allocate; anything more is `Calor0423` unless the accessor declares an
optional own row on its own line under the keyword. Readers and writers of the
property are charged what the body does plus the declared row. An auto-implemented
accessor has no body and takes no row. Event `add`/`remove` bodies still have no
row and keep the intrinsic contract.

```calor
module Accessors
  class Account
    field int:balance private
    property int:Balance
      get
        ! throw
        if balance < 0
          throw new InvalidOperationException("corrupt")
        return balance
```

A type's static field initializers can have their own row too; see
[Static initialization](#static-initialization).

The C# converter omits synthesized own rows on private/internal bodies. Callback
parameter and return rows stay explicit, as do existing abstract/extern contracts.
Public callers still declare every reachable effect. A private or internal body
may write `! unknown` as its own row; see
[Declaring Unknown on a Function](#declaring-unknown-on-a-function).

## Effect Rows for Callbacks

When a function accepts another function — a callback, handler, predicate, or
transform — an effect row says what that callback is allowed to do.
Callback parameter and return types require an explicit row (`Calor0407` when
missing), including on inferred private/internal bodies. Write `! unknown` when
no invocation contract is known. A declared callback may remain unused, but its
Unknown row cannot authorize a strict invocation.

**The line matters.** An `!` row on its **own line** is the containing
function's effect declaration. An `!` row on the **same line** as a function
type belongs to that callback, binding, field, property, or return value.

```calor
module Callbacks
  func Apply (Func<int,int>:transform ! cw, int:value) → int
    ! cw
    return transform(value)
```

The `! cw` beside `transform` belongs to the callback type. The `! cw` on
its own line belongs to `Apply`. Calling `transform` charges its `cw` effect to
`Apply`, so both rows are required here.

For a delegate value, `transform.Invoke(value)` charges the same row as
`transform(value)`. The compiler uses the delegate's declaration, not just the
method name `Invoke`. A missing callback row still follows the unknown-effect
rules; `.Invoke()` does not make it pure.

A callback parameter or local binding shadows a same-named module function.
Its invocation charges the callback's row, not the module function's row.
Argument expressions still contribute their own effects. An ordinary class
method named `Invoke` remains a method call with its selected declaration's row.

Rows are part of the type. `Func<int,int> !` and
`Func<int,int> ! cw` have the same inputs and output, but different effect
permissions.

For callback parameters, returned callbacks and delegate declarations, a row
is required. Write `! unknown` to state Unknown explicitly,
or an empty `!` to promise Pure. Unknown is not a wildcard permission:
invoking an Unknown callback fails strict effect checking, even if the caller
declares every known effect. Merely accepting an unused Unknown callback does
not invoke it. Passing or returning one can still produce `Calor0425` when the
compiler cannot prove that the source row fits the destination.

The marker is case-sensitive and stands alone. It is not an effect code, so
do not combine it with `cw` or use it as a binding row, a field row, a property
row or a lambda row. A function's own declaration may use it; see
[Declaring Unknown on a Function](#declaring-unknown-on-a-function). An existing effect placeholder
named `unknown` keeps its normal binding identity; it is not the marker.
These callback contracts do not change intrinsic constructor or accessor
mutation/allocation contracts.
An omitted binding or lambda row can retain a known row inferred from its
initializer or body; it does not automatically mean Pure.

Inline lambda arguments use the selected delegate's actual signature, including
non-generic `Action` and `System.Action`. A void block lambda contains statements
without returning a value. Named arguments keep their selected parameter mapping,
and different named delegate types do not become interchangeable just because
their signatures match. Aliases refer to the declaration they resolve to.

CLR signature compatibility does not grant effect permissions. Passing a lambda
to a Pure callback parameter still requires a Pure row, including for named
arguments and overloaded source functions. Existing delegate values use the
same signature and row checks as inline lambdas.

If the temporary C# used for binding cannot lower an expression, compilation
reports the lowering diagnostic instead of throwing or treating partial output
as a signature or effect proof. It uses the selected runtime contract mode;
turning runtime contracts off does not disable callback signature or row checks.

### Where a row can appear

```calor
module Rows
  func Use (Func<int,int>:callback ! cw, int:value) → Func<int,int> ! cw
    ! cw
    let Func<int,int>:saved ! cw = callback
    let local = (int:x) ! cw =>
      Console.WriteLine(x)
      return x
    return callback

  delegate Handler (int:value) → void
    ! cw

  class Callbacks
    field Action<int>:onChange private ! cw
    property Action<int>:Current ! cw
      get
      set
```

Rows are supported on:

- function and method declarations,
- constructors and property/indexer accessors (their own row, on its own line),
- a type's implicit static initialization (a header line before its first member),
- lambdas and delegates,
- parameters in inline signatures,
- return types after `→`,
- bindings, fields, and properties.

A type carries one row. Put multiple permissions in that row
(`! cw,fs:w`), rather than writing multiple `!` rows.

### Effect placeholders

A higher-order helper often needs to have exactly the effects of the callback
passed to it. Declare an effect placeholder with `<! e>` and use it in the
callback and function rows:

```calor
module HigherOrder
  func Twice<! e> (Func<int,int>:callback ! e, int:value) → int
    ! e
    let int:first = callback(value)
    return callback(first)
```

`Twice` is pure when `callback` is pure and carries `cw` when the callback may
write to the console. The compiler resolves `e` at each call site.

Effect placeholders can be declared on functions and methods, including
interface methods. They can be used in that declaration's own row and its
parameter rows. A placeholder cannot use the name of a real effect code such
as `cw`.

### What the compiler checks

The compiler checks a row whenever a function value moves:

- binding or reassigning it,
- passing it as an argument,
- returning it,
- overriding a method,
- implementing an interface member.

A callback whose effects exceed the destination row is `Calor0424`, always an
error. If one side has no row and the compiler cannot decide, it reports
`Calor0425`; strict mode promotes that warning and permissive mode waives it.

Lambda rows are promises too. If a lambda body does more than its row allows,
the compiler reports the mismatch. If the lambda has no written row, the
compiler infers one from the body when it can.

### Common row mistakes

`Calor0405` means a row is attached to something that cannot carry one, is on
the wrong line, or duplicates another row:

```calor
field int:count private
! cw // Wrong: count is not a function value, and this is a separate line.
```

`Calor0404` means an effect placeholder is declared or used somewhere it is
not allowed, or is named after a real effect code.

### Current limitations

Effect rows do not yet fully verify callbacks reached through reflection or
`dynamic`, event-handler `+=`, or delegates returned by .NET libraries.
Unresolved cases fail closed: the caller is charged `unknown`, and an
under-declared caller fails the build. These boundaries are never silently
treated as verified. Permissive effects explicitly waive that fail-closed
behavior for unknown calls. Async rows remain limited; consult the diagnostics
and the [project index](https://calor.dev/docs/cli/query/) before relying on a higher-order
boundary.

---

## Declaring Unknown on a Function

Since 0.30 a function or method may write `! unknown` as its own row. Use it
when the body calls an API that has no effect contract, so the compiler cannot
name the effects it performs.

```calor
module Encoding
  func Encode public (string?:text) → string?
    ! unknown
    return System.Web.HttpUtility.UrlEncode(text)
```

- Calls in the body to APIs without a contract are accepted. `Calor0411` is not
  reported for them.
- Every caller is charged `unknown`. A caller that declares `!` or known codes
  reports `Calor0410`. It must declare `! unknown` as well, or the API needs a
  contract in a `.calor-effects.json` manifest.
- `! unknown` stands alone. `! unknown, cw` is rejected, because Unknown already
  admits every effect.
- Private and internal bodies infer their effects, and an inferred row cannot be
  Unknown. `! unknown` is the one own row such a body may write.
- `calor convert` writes `! unknown` on a converted function whose effects it
  cannot resolve, instead of preserving the whole file as raw C#.

Prefer a manifest entry when you know what the API does. A known row keeps
every caller's effects precise; `! unknown` only records that nobody checked.

## Static initialization

Reading a native static field charges initialization of its entire declaring
type, including sibling field and property initializers and its static
constructor.

**The static-initialization row.** A type without an explicit static constructor
runs its static field and property initializers as an implicit type initializer.
Those initializers may always mutate and allocate; anything more is `Calor0422`
unless the type declares a row for them. Write the row as a header clause: an `!`
line under the type's header, before its first member, next to `extends`,
`implements` and `where`.

```calor
module Settings
  class Defaults
    ! fs:r
    field string:Text static = Load()

    func Load private static () → string
      return System.IO.File.ReadAllText("settings.txt")

  func Show public () → string
    ! fs:r
    return Defaults.Text
```

The row admits its effects in the initializers, and `! unknown` admits any effect.
Whatever triggers the initialization (below) is charged the initializers' effects
plus the row, so `Show` must declare `fs:r`. Calor does not synthesize a static
constructor for this row. Adding one would drop the C# `beforefieldinit` flag and
change when the initializers run. A type that has an explicit static constructor
(`ctor static`) declares the row on that constructor instead; a type row next to it
is `Calor0405`. A type declared in several parts carries the row on each part.

**What triggers initialization.** The rules follow the C# specification
(ECMA-334, "Static field initialization" and "Static constructors"):

- A type with an explicit static constructor runs it, after its static field
  initializers, before the first instance is created or any static member is
  referenced. Calor charges the initialization at `new`, at every static field
  read or write, and inside every static method, operator and static property
  accessor of the type. A public static method of such a type must therefore
  declare the static constructor's effects in its own row.
- A type without one is `beforefieldinit`: its initializers run at some point
  before the first static field access. Calor charges them at static field reads
  and writes, including the hidden backing field of a static auto-property. Its
  static methods are not charged; a method that reads a static field is charged
  through that read.
- A static field declared in a preserved raw C# member counts too. Reading it
  charges the type's initialization, which is `unknown` when the preserved
  initializer cannot be analyzed. Reading a raw property or other raw member that
  native code cannot see is `unknown`.

A direct, zero-argument CLR `System.Object()` initializer can use
the existing constructor effect contract after successful C# projection and
selection of that exact CLR constructor. This bounded proof requires an
error-free projection bound in one configuration: either the image has no
preprocessor condition symbols, or the build states its configuration.

Source calls are bound in the C# projection of the module. An MSBuild build
passes its `DefineConstants` (one target framework at a time), and the effect
pass binds that configuration only, because the generated C# of that build is
compiled with exactly those symbols. Other surfaces (the CLI, the language
server, the project index) bind every configuration of the image's condition
symbols, up to eight. Beyond eight they report `Calor0410` instead of assuming
purity.
Allocation still requires `alloc`;
the constructor's Pure contract does not make allocation pure.

This is not general initializer binding. Other nonprimitive initializers,
unproved operations, failed projections, partial or conditional owners, and
opaque members that may initialize the type remain Unknown. A source type
named `Object` does not gain CLR constructor authority. This initializer proof
does not expand operation analysis of generated method bodies.

Selected metadata constants such as `decimal.One` and `double.NaN` do not run
a type initializer. Their reads retain the declared CLR type; a `float`
constant does not become a `double`. Other metadata fields are not property
getters and cannot borrow a getter's effect contract. A read of such a field is
charged only from a manifest `fields` entry for that exact field, and the entry
must cover the declaring type's initialization. The built-in manifest declares
`System.String.Empty` pure, so `return string.Empty` needs no effect row. Fields
without an entry, such as `System.EventArgs.Empty`, remain Unknown.

## Generic construction

`where T : new` permits `new T()`; it does not prove that the selected runtime
constructor is pure. A foreign constructor can mutate state, write to the
console, or throw. `class, new` and `struct` constraints do not establish an
effect contract either: a value type can define a parameterless constructor.

Open generic construction is therefore Unknown under strict effect checking,
including parameters declared on enclosing classes and construction inside lambdas.
Declaring `alloc`, or every known effect, cannot authorize Unknown.
This closes an unsafe allocation-only exemption; it adds no constructor-effect
row syntax or new permission. A same-spelled source type or manifest entry
cannot supply the generic parameter's missing constructor contract.

Known concrete constructors retain their existing source or metadata rules.
A metadata constructor is looked up by its CLR name, so `new object()` uses the
`System.Object()` contract and needs only `alloc`.
Source constructors still permit only intrinsic initialization mutation and
allocation. Allocation, argument evaluation, and initializers keep their own
effects. Arrays and primitive `default(int)` do not invoke an open generic
constructor. Native `default(T)` for a type parameter remains unsupported by the
parser; this change does not extend that syntax. Permissive effects retain their
existing explicit waiver, not a proof of constructor effects.

## Effect Codes

Metadata property reads charge the getter's effect row whether the receiver is
fully qualified, imported, or aliased. Reading
`System.Environment.CurrentDirectory`, for example, requires `env:r`; spelling
the type's full name does not make the read pure.

Static field access also accounts for declaring-type initialization (see
[Static initialization](#static-initialization)). A
preserved ordinary method alone does not run during that initialization;
calling it still requires its own effect proof. Preserved initializers,
attributed methods, and unproven member shapes remain unknown boundaries.

An array's `.Length` read is pure when the binder has established an array
receiver, including an inferred local or its alias. Creating the array still
requires `alloc`. Other getters named `Length` keep their own effect rows:
`System.IO.FileInfo.Length`, for example, requires `fs:r`.

| Code | Effect | Description | C# Examples |
|:-----|:-------|:------------|:------------|
| `cw` | Console write | Output to console | `Console.WriteLine()` |
| `cr` | Console read | Input from console | `Console.ReadLine()` |
| `fs:r` | Filesystem read | Read from filesystem | `File.ReadAllText()` |
| `fs:w` | Filesystem write | Write to filesystem | `File.WriteAllText()` |
| `fs:rw` | Filesystem read/write | Read and write filesystem | `File.Copy()` |
| `net` | Network | Unspecified network access | Socket operations |
| `net:r` | Network read | HTTP GET, etc. | `HttpClient.GetStringAsync()` |
| `net:w` | Network write | HTTP POST, etc. | `HttpClient.PostAsync()` |
| `net:rw` | Network read/write | HTTP operations | `HttpClient.SendAsync()` |
| `db` | Database | Unspecified database access | Connection setup |
| `db:r` | Database read | Database queries | `SELECT` queries |
| `db:w` | Database write | Database mutations | `INSERT/UPDATE/DELETE` |
| `db:rw` | Database read/write | Database operations | ORM calls |
| `env` | Environment | Unspecified environment access | Environment operations |
| `env:r` | Environment read | Read environment variables | `Environment.GetEnvironmentVariable()` |
| `env:w` | Environment write | Write environment variables | `Environment.SetEnvironmentVariable()` |
| `env:rw` | Environment read/write | Read and write environment | Read-modify-write of environment variables |
| `proc` | Process | Spawn or control processes | `Process.Start()` |
| `mut` | Mutation | Write shared or caller-owned state | Fields, collections, `ref`/`out` parameters |
| `mut:col` | Collection mutation | Mutate a collection | Indexed dictionary update |
| `alloc` | Allocation | Allocate an object or buffer | `new`, array allocation |
| `unsafe` | Unsafe memory | Use unsafe memory operations | Pointer and fixed operations |
| `time` | Time | Read a nondeterministic clock | `DateTime.Now` |
| `rand` | Randomness | Generate random values | `Random.Next()` |
| `throw` | Exception | Intentionally throw an exception | `throw` statements |

Writing a `ref` or `out` parameter requires `mut` because it changes the caller's
storage. Reassigning an ordinary value parameter or a local does not.

---

## Examples

### Pure Function (No Effects)

```calor
func Add (int:a, int:b) → int
  // No ! row declares this function pure; an effectful body would be an error.
  return a + b
```

Or explicitly:

```calor
func Add (int:a, int:b) → int
  !                       // Explicitly no effects
  return a + b
```

### Console Output

```calor
func Greet (string:name) → void
  ! cw                    // Console write
  Console.WriteLine(name)
```

### File Operations

```calor
func CopyFile (string:source, string:dest) → bool
  ! fs:rw                 // Filesystem read and write
  // ...
```

### Network Call

The historical public `FetchData` fragment took a string parameter named `url`
and returned the retired `str!str` result carrier. There is no approved replacement signature for that
example here. This fragment preserves only its network effect row; it does not
claim that the original return type is currently authorable:

```calor
! net:rw                  // Network operations
```

### Database with Logging

```calor
func CreateUser (User:user) → int
  ! db:rw,cw              // Database and console (for logging)
  // ...
```

### Multiple Effects

```calor
func ProcessOrder (Order:order) → bool
  ! db:rw,net:rw,fs:w,cw   // Database, network, filesystem write, console write
  // ...
```

---

## Effect Patterns

### Read-Only vs Read-Write

```calor
// Read-only file operation
func LoadConfig (string:path) → Config
  ! fs:r                  // Only filesystem read
  // ...

// Read-write file operation
func UpdateConfig (string:path, Config:config) → void
  ! fs:rw                 // Filesystem read and write
  // ...
```

### Interactive Console

```calor
func Prompt (string:question) → string
  ! cw,cr                 // Console write and read
  Console.WriteLine(question)
  return Console.ReadLine()
```

This fragment retains the original non-null return signature. `ReadLine()` can
return null at end of input, so completing it as written reports `Calor0273`.
Choose the API's null-handling policy before using it as a complete program;
the effect row alone does not establish a non-null result.

---

## Benefits for Agents

### 1. Filtering by Effect

"Find all functions that access the database":
```
// Agent queries for functions whose effect rows include db:r, db:w or db:rw.
```

### 2. Refactoring Safety

"This function should be pure, but it has effects":
```calor
func Calculate () → int
  ! cw                    // Wait, why is Calculate logging?
```

### 3. Testing Strategy

- Functions with no effects: Unit test directly
- Functions with `cw/cr`: Mock console
- Functions with `fs:r/fs:w/fs:rw`: Mock filesystem
- Functions with `net:r/net:w/net:rw`: Mock HTTP
- Functions with `db:r/db:w/db:rw`: Mock database

### 4. Composition Analysis

```calor
// If f1 calls f2, f1's effects must include f2's effects
func ProcessAndSave () → void
  ! db:rw,cw              // Must include Process's effects
  Process()

func Process private () → void
  ! cw                    // Has console write effect
  // ...
```

---

## Effect Checking

Effect enforcement is on by default for compile, build, and watch workflows.
Two rules drive everything: a function must declare every effect its body has,
and a caller must declare everything its callees may do. A call the compiler
cannot look up is never quietly treated as harmless.

Collection mutators such as `Add`, `Remove`, `Clear`, `Insert`, `Sort`, and
`CopyTo` are not on the known-pure list.

A call to a function in another file is charged that function's `!` row. When
the name has several overloads, the call is charged the row of the one overload
whose parameter types are exactly the argument types. If no single overload
matches exactly, for example because an argument needs a conversion, the call is
charged every overload's row, and an overload without a row makes the charge
`unknown`. Before 0.33 such a call could be charged nothing (#2060).

Reading a property runs its getter, so every read is charged the getter's
effects. That includes each step of a chain rooted at a type: in
`DateTime.Now.Year`, the `Now` read is charged `time` and the `Year` read is
pure. It also includes a property sub-pattern such as `{ Balance: > 0 }`, which
reads `Balance`. A match case's `when` guard is charged like the case body. A
dotted name the compiler cannot resolve to a type, member, constant or enum
member is charged `unknown`, never treated as pure.

Indexing anything but an array runs an indexer, so `items[key]` is charged the
indexer's getter, and `set items[key] value` its setter plus `mut`. A .NET
indexer is charged its effect manifest entry (`List<T>`, `Dictionary<K,V>` and
`string` indexers are pure; `config["key"]` on `IConfiguration` is `env:r`). A
source class's own indexer is charged its accessor's row. An indexer the
compiler cannot select, or one with no contract, is `unknown`. An array element
costs nothing beyond its receiver and index.

### Asking the index

`calor query effects Name` reports a callable's declared row, inferred body
row and verdict: `fits`, `does not fit`, or `cannot tell`. The index reads the
same analysis used by compilation; it does not independently infer a more
optimistic answer. Assumed effects disclose their reasons. Use `--json` for
structured results.

`calor query impact Log --effects --row fs:w` asks which direct and transitive
callers would no longer fit if `Log` acquired that row. Omit `--row` to use
the current row, or use `--row ""` to ask about a pure replacement. A query
does not edit a declaration or discharge an unknown call.

### What the Compiler Reports

| Code | Level | What it means |
|:-----|:------|:--------------|
| `Calor0410` | Error | A function does something its `!` row does not list. The message often shows the chain of calls that got there. |
| `Calor0411` | Warning | The compiler cannot look up what an outside call does. Add the method to a `.calor-effects.json` manifest. `--strict-effects` makes it an error. |
| `Calor0417` | Warning | An exported `internal` function has no `!` row, so callers in other files have nothing to check against. Raised by the cross-module pass, so it only appears when you compile more than one file together. A `public` function without a row is the `Calor0124` error instead. |
| `Calor0419` | Warning | The effects are assumed rather than checked — the body holds raw C# interop, or something the compiler does not recognise, or a call to a function whose own effects are assumed. `--strict-effects` makes it an error. |
| `Calor0420` | Error | An override declares **more** effects than the method it overrides. Declaring fewer is fine. |
| `Calor0421` | Error | An interface implementation declares **more** effects than the interface method. Declaring fewer is fine. |
| `Calor0424` | Error | A callback's effects do not fit where it is being bound, passed, or returned. |
| `Calor0425` | Warning | The compiler cannot decide whether a callback fits, because one side carries no `!` row. `--strict-effects` makes it an error. |
| `Calor0418` | Error | You invoked something that is provably not a function — an `int`, a string, an array — so there is no effect list to charge. |
| `Calor0406` | Error | Effect checking stopped before it finished. New in 0.16; see below. |

Calling a function value — a callback parameter, a lambda you bound to a name,
a callback field — is not an error. Since 0.15 the compiler reads the
callback's own `!` row and charges it to whoever calls it. `Calor0418` is left
for the one case where the thing being invoked is not a function at all.

### When Effect Checking Gives Up: Calor0406

New in 0.16. Effect checking runs two loops, and each has a safety limit so
that a tangle of functions calling each other cannot make the compiler spin
forever:

- Working out the effects of a group of functions that all call each other.
  The limit is 100 rounds. From 100 functions upward the limit is instead one
  round per function in the group, plus one more round to confirm nothing
  changed — so a big but ordinary group never trips it.
- Carrying the real value of an effect placeholder up through a chain of
  callers. The limit is 10,000 steps.

If either loop reaches its limit while the answer is still changing, the
compiler reports `Calor0406`, naming which loop stopped, the limit, and the
functions involved. It is always an error and no flag waives it: a check the
compiler did not finish must not be handed back as a clean build.

Before 0.16 the first loop reported `Calor0600` — a code that belongs to a
different family — and the second stopped without saying anything at all.

### Turning the Checks Down

`--no-enforce-effects` switches effect checking off. Use it only as a
deliberate migration waiver.

`--permissive-effects` is the gentler step. It keeps checking on but assumes a
call the compiler cannot look up does nothing. In a project file:

```xml
<PropertyGroup>
  <CalorPermissiveEffects>true</CalorPermissiveEffects>
</PropertyGroup>
```

What it waives:

- `Calor0411` and `Calor0425` — the two "I cannot tell what this does"
  messages — are not reported at all.
- `Calor0410`, "this function does something it never said it would", is
  reported as a warning instead of an error. That holds both inside a single
  file and across files.

What it never waives — these stay errors under every flag:

- `Calor0424`, a callback whose effects do not fit where it is going.
- `Calor0420` and `Calor0421`, an override or interface implementation that
  declares **more** effects than the member it inherits from. Declaring fewer
  is always allowed.
- `Calor0418` and `Calor0406`.
- Three narrower forms of `Calor0410`: the one about a lambda's own `!`
  line, and two about effect variables.

Waiving "we cannot tell" is honest; waiving "we know this is wrong" is not.

Because unknown calls are counted as doing nothing, permissive mode gives up
the effect guarantee. [Review packets](https://calor.dev/docs/cli/review-packet/) disclose that
waiver on their first line.

### Measuring how much code is unknown

`CalorUnknownEffectReport` records how much of a project is outside effect
checking because of `unknown`. Set it to a directory:

```bash
dotnet build -p:CalorUnknownEffectReport=obj/unknown-effects
```

The build writes `<file>.calr.unknown-effects.json` for each source file. Each
record lists:

- every callable the effect pass checked, with its span and two flags: it
  declares `! unknown`, or its effects are assumed (`Calor0419`);
- every call, constructor, member access or operator site for which the pass
  looked up an effect contract or charged `unknown`;
- each callee charged `unknown`: the declaring type and member, or the source
  text when the receiver has no type.

A charge is counted where the pass makes it, so the calls inside a callable
that declares `! unknown` are counted although they report no `Calor0411`.
This build always checks effects with the strict policy, whatever
`CalorEnforceEffects` and `CalorPermissiveEffects` say, and recompiles every
file. A file whose compile stops before the effect pass gets a record with
`"measured": false`. Without the property nothing is recorded, and diagnostics
and generated C# are the same either way.

---

## Built-in Contracts That Are Assumptions

The compiler ships effect manifests for the .NET base class library (BCL). Most
of their entries are checked facts about the member. The entries below are not.
Each one calls a member pure (an empty effect list) although the member can run
code the effect pass never sees: a replaced culture, a format provider, an
enumerator, a comparer, or an override of `Equals` or `GetHashCode`. That code
can write a file, print, or throw, and a function with a pure row (`!`) that
calls the member still compiles.

These contracts stay as they are for now so that ordinary code keeps compiling:
`n.ToString()`, `"${n}"`, and a LINQ `Where` or `Select` with pure lambdas are
all accepted in a pure function. An earlier attempt charged these members
`unknown`, which made every caller declare `! unknown`; it was reverted. A sound
contract for each group is tracked in
[#1731](https://github.com/juanmicrosoft/calor/issues/1731). Until it lands,
treat a pure row on code that reaches these members as resting on the
assumption named here.

Lambdas and callback values you pass to these members are not part of the
assumption. They are charged their own rows at the call site, so a `Where`
whose lambda prints still needs `! cw`.

Since 0.33, each overload shown to run no culture, provider, override or
callback code has its own *exact entry*: a manifest entry keyed on the whole
parameter list, such as `Trim()` or `Equals(System.Int32)`. An exact entry wins
over an entry for the member's name, which wins over the type's `"*"` wildcard.
So an exact entry stays pure if the assumption behind the name or wildcard is
ever withdrawn. Each group below lists its exact entries; every other member of
the group still rests on the assumption. No program is rejected by this change.

### `System.String`

Every `System.String` method is pure through one wildcard entry (`"*": []`).
These members read the current culture or run code from their arguments:

- `ToUpper()` and `ToLower()`, and their `CultureInfo` overloads, ask the
  culture for its `TextInfo`. A program can set `CultureInfo.CurrentCulture` to
  a subclass of `CultureInfo` that overrides `TextInfo` with its own code.
- `Compare`, `CompareTo`, and the `string`-argument overloads of `StartsWith`,
  `EndsWith`, `IndexOf` and `LastIndexOf` that take no `StringComparison`
  compare with the current culture's `CompareInfo`, which a subclass can also
  replace. So does any overload given `StringComparison.CurrentCulture`,
  `StringComparison.CurrentCultureIgnoreCase` or a `CultureInfo`.
- `Format` calls `ToString` on each argument, which runs any override, and
  reads the current culture or the format provider you pass.
- The `object` overloads of `Concat`, and `Join` over `object` values or an
  `IEnumerable<T>`, call `ToString` on each value. The `IEnumerable` overloads
  of `Concat` and `Join` also run the sequence's enumerator.

Exact entries (ordinal or invariant, and no throw path): the `Length` getter,
`IsNullOrEmpty(string)`, `IsNullOrWhiteSpace(string)`, `ToUpperInvariant()`,
`ToLowerInvariant()`, `ToString()`, `Trim()`, `Equals(string)`,
`Equals(string, string)`, `CompareOrdinal(string, string)`, and the `char`
overloads of `Contains`, `IndexOf`, `StartsWith` and `EndsWith`.

Other ordinal members, such as `Substring`, `Replace`, `Split` and the overloads
given `StringComparison.Ordinal`, stay on the wildcard. They throw on a bad
argument, and building the exception message reads `CultureInfo.CurrentUICulture`,
which a `CultureInfo` subclass can also replace.

The static properties `StringComparer.Ordinal`, `OrdinalIgnoreCase`,
`InvariantCulture` and `InvariantCultureIgnoreCase` are pure since 0.32. Each
returns a cached comparer that reads no culture, so passing one to a `HashSet`
or `Dictionary` constructor no longer reports `Calor0410`.
`StringComparer.CurrentCulture` has no pure contract.

### Numeric and `bool` formatting and parsing

`Parse`, `TryParse` and `ToString` on `int`, `long` and `double` are pure for
every overload. Without a format provider they read the current culture's
number format, which a `CultureInfo` subclass can supply from its own code.
With a provider argument they call its `GetFormat` method, which is your code.
Interpolating or concatenating an `int`, `long` or `double` (`"${n}"`,
`"n=" + n`) formats the value the same way and is pure for the same reason.

Exact entries: `Equals(T)`, `CompareTo(T)` and `GetHashCode()` on `int`,
`long` and `double` compare or hash the value. On `bool`, the same three and
both `ToString` overloads are exact: `ToString()` returns `True` or `False`,
and `ToString(IFormatProvider)` never calls the provider.

`bool.Parse` and `bool.TryParse` read no culture on success and accept only
those two words, ignoring case and surrounding white space. They stay on the
name entry: `Parse` throws on any other input, and its exception message reads
the UI culture as above; `TryParse` writes an `out` argument, which an exact
entry cannot spell.

Other formatting is already charged `unknown`, not assumed: interpolating or
concatenating a `decimal`, `float`, `uint`, `object` or type-parameter value.

### `System.Linq.Enumerable`

All 61 `Enumerable` operators in the manifest are pure, including `Where`,
`Select`, `OrderBy`, `GroupBy`, `Distinct`, `Contains`, `ToList` and
`ToDictionary`. Apart from your lambdas, an operator can run:

- the source sequence's enumerator (`GetEnumerator`, `MoveNext`, `Current`,
  `Dispose`), which is your code when the source is your own collection type;
- a comparer you pass (`IComparer<T>` or `IEqualityComparer<T>`);
- the element type's `Equals`, `GetHashCode` or `CompareTo` overrides, through
  the default comparer used by operators such as `Distinct`, `Contains`,
  `GroupBy`, `OrderBy`, `Min` and `Max`.

Every operator with a source argument also throws when it is `null`, and the
exception message reads the UI culture. The one exact entry is `Empty<T>()`,
which takes no argument and returns a cached empty sequence.

### `Object.Equals` and `GetHashCode`

`Equals` and `GetHashCode` on `System.Object` are pure. A call through an
`object` receiver dispatches to the override of the value's runtime type,
which can do anything. The static `object.Equals(a, b)` calls the same
override. No overload of `Equals` or `GetHashCode` on `System.Object` can have
an exact entry. Exact entries: `GetType()` and `ReferenceEquals(object, object)`,
which are not virtual and run no user code.

### Exception members

`System.Exception` and nine BCL exception types (`ArgumentException`,
`ArgumentNullException`, `ArgumentOutOfRangeException`,
`InvalidOperationException`, `NotSupportedException`,
`NotImplementedException`, `IndexOutOfRangeException`, `FormatException`,
`ObjectDisposedException`) read pure for every member. `Message`, `ToString`,
`Data`, `StackTrace`, `Source`, `HelpLink`, `GetBaseException` and
`ArgumentException.ParamName` are virtual, so a caught exception of a derived
type runs that type's override. This is the same override dispatch as
`Object.Equals`, and it stays an assumption for the same reason: reading
`error.Message` in a `catch` is common, and an `unknown` contract would force
`! unknown` on every handler and its callers.

The static `ThrowIf*` helpers are not an assumption. Since 0.33
`ArgumentNullException.ThrowIfNull`, `ArgumentException.ThrowIfNullOrEmpty` and
`ThrowIfNullOrWhiteSpace`, the `ArgumentOutOfRangeException.ThrowIf*` family
and `ObjectDisposedException.ThrowIf` are charged `throw`, as a `throw`
statement is. The generic `ArgumentOutOfRangeException` helpers compare through
the argument type's operators; for a user-defined numeric type that comparison
is the remaining assumption.

### `Nullable<T>`

Every member of `Nullable<T>` (`int?`, `double?` and so on) is pure through the
type's default entry. Two parts of that are assumed:

- `Value` throws `InvalidOperationException` when there is no value, and the
  contract does not charge `throw`.
- `Equals`, `GetHashCode` and `ToString` forward to the wrapped value, so they
  run that type's overrides.

Exact entries, which only read or copy the flag and the stored value: the
`HasValue` getter, `GetValueOrDefault()`, and `GetValueOrDefault(T)` and the
`Nullable<T>(T)` constructor for `int`, `long`, `double` and `bool`. Other
instantiations of those two members stay on the type default: an exact entry
names concrete parameter types, not `T`.

### Namespace defaults: `System.Reflection`, `System.Threading`, `System.Threading.Tasks`

This is no longer an assumption. Before 0.33 these three namespaces had an empty
default effect list, so a member with no manifest entry of its own was pure.
For example, a public function declared `!` whose body is
`return System.Reflection.Assembly.LoadFrom(path)` compiled, although loading an
assembly reads a file and can run its code.

Since 0.33 the default for all three namespaces is `unknown`. That call now
reports `Calor0410` (the function uses an effect its row does not declare). A
member of these namespaces is pure only if it has its own manifest entry:

| Type | Entries |
|:-----|:--------|
| `AssemblyName` | `Name`, `Version`, `FullName`: pure |
| `TargetInvocationException` | `InnerException`: pure |
| `CancellationToken` | `None`, `IsCancellationRequested`, `CanBeCanceled`, `new CancellationToken(bool)`: pure; `ThrowIfCancellationRequested`: `throw`; `Register`, `UnsafeRegister`: `unknown` |
| `Interlocked` | `Read`, `MemoryBarrier`: pure; `Increment`, `Decrement`, `Add`, `Exchange`, `CompareExchange`, `And`, `Or`: `mut` |
| `Volatile` | `Read`: pure; `Write`: `mut` |
| `Monitor` | `IsEntered`: pure; `Enter`, `TryEnter`, `Exit`, `Wait`, `Pulse`, `PulseAll`: `mut` |
| `ValueTask` | `CompletedTask`, `FromResult`, `ConfigureAwait`: pure |
| `ValueTask<T>` | constructors and `ConfigureAwait`: pure; `Result`, `IsCompleted` and the other status getters, `AsTask`, `GetAwaiter`, `Preserve`, `Equals`, `GetHashCode`, `ToString` and `==`: `unknown`, because they can call a custom `IValueTaskSource` or the result type's overrides |

The existing entries for `Thread`, `Task` and `Task<T>` are unchanged. A lambda
passed to one of them is still charged its own row at the call site.

`CancellationTokenSource.Cancel` is `unknown` since 0.33. It runs the callbacks
registered on the token synchronously, on the calling thread, so its old pure
contract let a pure function run arbitrary code. The other
`CancellationTokenSource` members keep their contracts: `CancelAfter`,
`CancelAsync` and the timed constructors run callbacks later, on another thread.

Reflection members that can load an assembly, raise the `AssemblyResolve` event
(your handler runs) or dispatch to an override in a subclass are named `unknown`
explicitly. These include `Assembly.Load`, `LoadFrom`, `LoadFile`, `GetName`,
`GetTypes`, `GetType` and `ExportedTypes`, `MethodInfo.GetParameters`,
`IsDefined` and `Name`, and `ParameterInfo.Name`, `ParameterType` and
`HasDefaultValue`.

If your code calls one of these members, declare `! unknown` on the function, or
add an entry for the member to your project's effect manifest (see
[Effect manifests](/guides/effect-manifests/)) if you know its effects. This
correction may reject a program that compiled before. The compatibility promise
allows that for a soundness correction to a built-in contract
([#1805](https://github.com/juanmicrosoft/calor/issues/1805)).

---

## Next

- [Effect manifests and package import](/guides/effect-manifests/) - External call coverage
- [calor query](https://calor.dev/docs/cli/query/) - Ask what a function declares, what it really does, and what a change would break
- [Adoption Playbook](/guides/adoption-playbook/) - Applying effects in an existing solution
