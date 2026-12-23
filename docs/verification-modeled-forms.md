# Z3 Verification — Modeled-Forms Whitelist

**Status:** Normative, documentation-grade (v1, 2026-07-02)
**Role:** This is the enumerated definition of the *sound subset* — the expression forms the contract prover actually models. Phase 0 wedge fixtures are authored against this list; a contract using anything outside it receives `Unsupported` (runtime check retained). See [`plans/agent-native-strategy.md`](plans/agent-native-strategy.md) §4–§5 for the plan context; the enforcement rearchitecture (positive whitelist in code, replacing the exception-fallback sites across `Z3Verifier.cs` and `ContractTranslator.cs`) is Phase 2b item 5.
**Source of truth:** `src/Calor.Compiler/Verification/Z3/ContractTranslator.cs` (primary translator, ~1,600 lines), `Verification/Z3/Z3Verifier.cs` (driver). Every claim below carries a file:line reference verified against v0.6.7. When code and this document disagree, the code is the bug or this document is stale — either way, file it.

All arithmetic is modeled with Z3 **bit-vectors** (two's-complement, fixed-width), not unbounded integers (`ContractTranslator.cs:17–20`).

---

## 1. Types modeled as Z3 variables

Names are case-insensitive and normalized (`NormalizeTypeName`, `:656–677`). Accepted forms and sorts:

| Accepted names | Z3 sort | Width | Signed |
|---|---|---|---|
| `i8`, `sbyte`, `int8`, `System.SByte` | BitVec | 8 | yes |
| `i16`, `short`, `int16`, `System.Int16` | BitVec | 16 | yes |
| `i32`, `int`, `int32`, `System.Int32` | BitVec | 32 | yes |
| `i64`, `long`, `int64`, `System.Int64` | BitVec | 64 | yes |
| `u8`, `byte`, `uint8`, `System.Byte` | BitVec | 8 | no |
| `u16`, `ushort`, `uint16`, `System.UInt16` | BitVec | 16 | no |
| `u32`, `uint`, `uint32`, `System.UInt32` | BitVec | 32 | no |
| `u64`, `ulong`, `uint64`, `System.UInt64` | BitVec | 64 | no |
| `bool`, `boolean`, `System.Boolean` | Bool | — | — |
| `string`, `str` | Z3 String (Seq) | — | — |
| `T[]` where `T` is an integer type above | Array: BitVec64 → BitVec(width of T) | 64-bit index | element per T |
| Any other non-empty name (user class; `?` suffix stripped) | Uninterpreted sort, one per name | — | — |

- Every array variable auto-creates a companion `<name>$length` variable of type **u32** (`:647–650`).
- **Not modelable as variables:** `f32`/`f64`/`float`/`double`/`single`/`decimal`; `object`/`dynamic`; `Func`/`Action`/delegate types; arrays of strings, bools, floats, or user types (`:606`, `:638–640`, `DiagnoseUnsupportedType :1597–1610`).

## 2. Expression forms modeled

**Literals:** integer (always emitted as signed 32-bit — see divergence D2), boolean, string. **Float literals are not modeled** (`:244`).

**References:** simple variable references; dotted paths (`a.b.c`) resolve as chained uninterpreted field functions on user-type sorts (`ResolveDotPath :275–327`).

**Binary operators** (operand widths normalized by sign/zero-extension):
`+  -  *  /  %  ==  !=  <  <=  >  >=  &&  ||  &  |  ^  <<  >>`
Division, modulo, comparisons, and right-shift are signedness-aware. **Binary numeric promotion:** paired with `uint` in either order, a modeled nonnegative `int` source constant expression converts to `uint`. For `uint x`, unchecked `x + (1 + 1)` wraps at 32 bits. By contrast, `x + n` for a runtime `int n` computes in `long`, even if substitution or a caller fact establishes `n == 2`. Solver folding alone cannot establish constant status. A negative `int` or a `long` also promotes the pair to `long`. Proofs that depend on the corrected width carry `uint-constant-promotion` and keep their runtime guards (#2210, #1879).

For `ulong`, the translator accepts a signed source constant only when it already translates to a nonnegative bit-vector numeral. It refuses other signed operands, including compound expressions that would require solver simplification. Narrow unsigned operands do not get the constant conversion: `byte - int` computes in `int` and can be negative (#833).

**Typing refusals:** arithmetic/shifts/negation where BOTH operands are sub-32-bit are `Unsupported` (D1); shift counts wider than 32 bits are `Unsupported` (no C# typing). **Shifts follow C#'s own rules, not binary numeric promotion** (#833 review C3): the left operand promotes individually, and the count is **masked by width − 1** exactly as the runtime does — `1 << 32` is 1, not 0 (D11). **Division and modulo inside contract expressions carry divisor-nonzero side conditions** (collected with the body collector's position rules); a proof that used them reports **`assumed`** with the named `exceptional-paths:contract-division` assumption, never plain `Proven` — and divisors in conditionally-evaluated positions (short-circuit RHS, `?:` arms) make the obligation `Unsupported` (D8, closed W1 Slice 1). *Residual:* `Z3ImplicationProver` (the M-G4 weakening check) still totalizes division — an implication verdict over dividing contracts can be wrong in either direction; treat those as indeterminate until it adopts the same side conditions.

**Unary operators:** `!` (bool), unary `-` (integer, 32-bit-or-wider operand only — narrow negation refused, D1's unary form).

**Conditional:** `(cond ? a : b)` → Z3 ITE (`:420–430`).

**Quantifiers:** `forall` / `exists` with integer-typed bound variables; **implication** `(-> p q)` (`:454–524`).

**Self-reference `#`** in refinement predicates (`:332–342`).

**Arrays:** element access **only on a simple variable base** (no computed/nested/method-returned arrays); array length (simple variable base only). An array must be **declared with an element type** — an array first seen at an access or length site is `Unsupported` (the old i32-element default guessed a width; D6, closed W1 Slice 1).

**User-type fields:** `obj.Field` and dot-paths, modeled as uninterpreted functions; result sorts **must come from the user-type registry** — a field the registry doesn't know is `Unsupported` (the old i32 default guessed a width/signedness; D7, closed W1 Slice 1).

**BCL recognition:** The translator checks the receiver type and selected
overload before rewriting a supported member to a form in Appendix A. A
matching name alone is not enough. Recognition does not establish non-nullness
or guarantee a proof (see §4.1).

| Receiver | Modeled members | Boundary |
|---|---|---|
| Array variable | `Length`, element access | `Length` measures the array; indexing reads an element. Translating a read does not prove its bounds. See §4.2 for array state. |
| `System.Collections.Generic.List<T>` variable | `Count` property | An uninterpreted function of the list supplies the synthetic length. It does not model elements or mutations. Proofs using it remain `Assumed` with `reference-model`. |
| `string` instance | `Length`, `Contains`, `Equals` | Searches and comparisons take a string, not a character. `Contains` and `Equals` default to ordinal comparison. |
| `string` instance | `StartsWith`, `EndsWith`, `IndexOf` | A string argument followed by explicit `StringComparison.Ordinal` (§3). |
| `string` instance | `Substring` | `Substring(start)` maps to `SubstringFrom`; `Substring(start, length)` maps to `Substring`. Both arguments use `int`. |
| `string` static | `IsNullOrEmpty`, `Equals`, `Concat` | One, two and two to four string arguments respectively. No object or `params` overloads. |

## 3. Explicitly NOT modeled (→ `Unsupported`, runtime check retained)

1. **Calls that remain after §2 normalization.** There is no general callee model. Named, by-reference and generic calls do not qualify for the string rewrite.
2. **All floating-point** types and literals.
3. **String operations outside §2**, including all regex operations. See the refusal reasons below.
4. **Non-ordinal string comparison** (D4). Any mode other than `StringComparison.Ordinal` is refused. The single-string overloads of `StartsWith`, `EndsWith` and `IndexOf` default to `CurrentCulture`, so omitting the mode also fails.
5. **Computed array bases** (method returns, nested accesses) for element access or length.
6. **`object`/`dynamic`, delegate types** as variables.
7. **Generic-typed values** (including `Option<T>`/`Result<T,E>`-typed ones) — they fall to uninterpreted sorts at best; contracts over their *contents* are not modeled. Constrains Phase 0 fixture authoring.
8. **Null literals** in solver expressions remain unsupported by [the 0.35 reference-null decision](plans/0.35-reference-null-decision.md); a dereference does not establish a non-null fact.
9. Anything not listed in §2 (default case `:246`).

### BCL refusals

Neither the [project inventory](plans/0.35-proof-status-inventory.md) nor
the [frozen proof-yield baseline](../bench/proof-yield/before.json) identifies
a missing overload below as the cause of a refusal. An `IndexBounds` goal
is not evidence of a missing indexer. These limits describe the current
translator, not what Z3 could express.

| Refused operation | Why the existing model does not cover it |
|---|---|
| `ToUpper`, `ToLower` | The defaults use the current culture. Ordinal comparison does not implement Unicode case conversion, even for invariant casing. |
| `TrimStart`, `TrimEnd`, `Trim` | Removing the maximal matching prefix, suffix or both requires .NET whitespace classification or the supplied character set. Neither rule is encoded. |
| `PadLeft`, `PadRight` | The model does not compute left or right fill from the UTF-16 width, preserve an already wide string and check for negative widths. |
| `Split` | Separator matching and options determine an array of substrings. The array model has no string elements. |
| `Join` | Fixed-arity string concatenation does not enumerate elements, place separators or handle null elements as empty strings. |
| `Format`, `ToString` | Composite formatting can dispatch to type-specific conversions. Neither those conversions nor provider and current-culture rules are modeled. |
| `IsNullOrWhiteSpace` | Requires a null case and .NET whitespace classification for every character. A length test cannot distinguish spaces from other nonempty text. |
| `Regex.IsMatch` | No translation for .NET pattern syntax, matching options or exceptional cases such as invalid patterns. |
| `Replace` (D9) | The solver primitive replaces the first match; .NET replaces all occurrences. |
| `IndexOf` with a start index | .NET throws for an out-of-range start; the solver returns `-1`. |
| Array `Count`, sequence `Count()` on arrays or lists | Arrays expose `Length`, not a public `Count` property. Interface dispatch and LINQ counting are not the `List<T>.Count` property rewrite. |
| List indexing | A count accessor supplies no element values or relation between reads and writes. |
| Array or list `Contains` | String containment is not collection membership. Neither a search over valid indices nor .NET element equality and comparer semantics are encoded. |
| Integer `Math.Min`, `Math.Max` | No rewrite selects the overload's signed or unsigned comparison and returns the lesser or greater operand. |
| Integer `Math.Abs` | Negating the signed minimum wraps in bit-vector arithmetic; .NET throws `OverflowException`. No exceptional-path check is encoded for this call. |
| Integer `Math.Clamp` | A pair of comparisons alone misses `ArgumentException` when `min > max`. No bound-order check is encoded for this call. |

## 4. Known semantic divergences from C# (tracked as defects per strategy §5.2 rule 4)

| # | Divergence | Consequence / status |
|---|---|---|
| D1 | **No narrow-type promotion**: `byte + byte` wraps at 8 bits; C# promotes to `int` (400 stays 400) | **Closed by refusal (W1 Slice 1):** arithmetic/shifts/negation on all-sub-32-bit operands → `Unsupported`. Comparisons on narrow operands stay modeled (extension matches promotion). Full promotion modeling deferred |
| D2 | **Integer literals always signed 32-bit**; out-of-int32 literals are **refused** (cache 1.7) | Within-range signedness context still unmodeled; the truncation half is closed |
| D3 | **Z3 strings cannot be null** (`IsNullOrEmpty` tests length==0 only) | `null` satisfies `IsNullOrEmpty` but not `== ""` in C#. Unestablished terms require `string-model`. Established predicates can be proven, with elision held (§4.1). |
| D4 | **Non-ordinal string comparison was translated as ordinal** after a warning, and the mode-bearing form stayed whitelisted in `ModeledForms`, so the solver returned `Proven` — which the emitter acts on by **eliding the runtime check** (`Proven && !IsVacuous`, D-G1.3) | **Closed by refusal (v0.12, PP-A1 item 6):** non-ordinal modes → `Unsupported` in both the translator and the whitelist; cache format bumped 1.8 → 1.9 (warm caches hold the false `Proven` verdicts). **Reproduced end-to-end on a shipped path before the fix:** `§S (! (Equals result STR:"ABC" :ignore-case))` over `§R s` with `s == "abc"` threw `ContractViolationException` under `calor run` and printed `abc` under `calor run --verify`. A warning could not carry this — the whole point of the elision is that the check is gone by the time anyone reads it. **Second half, found by adversarial review of the first fix and closed with it (cache 1.9 → 1.10):** the no-mode spelling carried the identical vector on the *more common* form, because `String.StartsWith(String)`, `EndsWith(String)` and `IndexOf(String)` resolve to **CurrentCulture** while the solver models them ordinally (`Contains`/`Equals` are ordinal, so they are unaffected). Same reproduction with `§S (! (starts result STR:"\u200dabc"))`: threw under `calor run`, printed `abc` under `--verify`. Refused rather than re-emitted as ordinal — changing which overload the emitter picks would silently change existing programs' runtime behaviour and needs its own adjudication |
| D5 | Contract `§S` holds **only on normal return**; exceptional paths surface as `assumed` (D-G2.5) | Exception-heavy code has weaker guarantees than the word "Proven" suggests |
| D6 | Arrays first seen at an access/length site default to **i32 elements** | **Closed on both channels in 0.35 (#1862):** each parameter's true type is registered before translation and minted on its first read. Unknown array access and length refuse; neither an element sort nor a free length is guessed. The earlier W1 adjudication covered only the contract path. |
| D7 | User-type fields defaulted to **i32** without a registry entry | **Closed by refusal (W1 Slice 1):** unregistered fields → `Unsupported` |
| D8 | **Contract-expression division/modulo was totalized** — no divisor-nonzero side conditions | **Closed (W1 Slice 1 + #833 review C4/C5):** §Q/§S divisors carry `≠ 0` side conditions AND, for signed division, `¬(dividend = MinValue ∧ divisor = −1)` (that state throws `OverflowException` in C#, checked and unchecked, while bvsdiv wraps); proofs demote to `assumed` (`exceptional-paths:contract-division`) unless the preconditions entail every condition; conditional-position divisors — incl. implication consequents and quantifier bodies — → `Unsupported`; literal divisors ∉ {0, −1} need nothing. Residual: `Z3ImplicationProver` still totalizes (noted §2) |
| D9 | **`string.Replace` modeled as first-occurrence** while .NET replaces all occurrences (was documented in §2 but untabled — the W1 kickoff's T1 finding) | **Closed by refusal (W1 Slice 1):** `Replace` un-whitelisted → `Unsupported` |
| D10 | **Mixed signed/unsigned operations** used signed same-width bit comparison (`-1 == 4294967295u` held) | **Modeled (#833, #2210):** `uint` with a nonnegative `int` source constant expression stays `uint`; runtime `int` promotes the pair to `long`. Corrected proofs retain guards. `ulong` with a signed operand is `Unsupported` unless the source constant translates directly to a nonnegative numeral (see §2). |
| D12 | **Historical byte-count divergence** | Since #1413 the translator encodes each UTF-16 literal code unit as one solver character, including each half of a surrogate pair. This fixes literal counts, not a general symbolic count/index equivalence claim. `Length`, `IndexOf` and both substring forms still require `string-model`. |
| D14 | **Z3's array and user-type sorts are TOTAL and non-null; .NET's `T[]` and class types are nullable references.** `DeclareArrayVariable` mints `<name>$length` as an unconstrained u32, so `a.Length >= 0` is a solver tautology while the same expression throws at runtime on a null array | **Elide-vector CLOSED by demotion (v0.12); the modeling gap remains open.** Found on the FIFTH audit of PP-A1 item 6, after the string demotion had closed D3/D12 and this file had stated that "numeric and array contracts are unaffected" — which was true, and was the hole. Reproduced end-to-end in pure Calor: `§S (>= §LEN a INT:0)` over a never-assigned `[i32]` field was `Proven`, `calor run` crashed with a NullReferenceException, `calor run --verify` printed and exited 0. Array- and user-type-carried proofs are now `Assumed` (§4.1), which never elides. Cache 1.12 → 1.13 |
| D15 | **The RUNTIME LOWERING of a bounded `forall` dropped antecedent conjuncts** — `TryExtractFiniteRange` mined the antecedent for bounds and then set the loop body to `impl.Consequent` alone, discarding every conjunct that is not a bound on the loop variable, and (via `??=`) every bound after the first in each direction. Z3 proved `∀i. (bounds ∧ G) → P(i)`; the emitter checked `∀i ∈ [lo,hi). P(i)` — a strictly STRONGER proposition, which `Proven && !IsVacuous` then deleted | **Closed by emitting the whole implication (v0.12).** The seventh elide vector of the cycle and **the first on the emitter side** — no Z3 sort is minted anywhere in this path, so the §4.1 sort-demotion is structurally blind to it, and no re-audit of the encoding could have found it. Reproduced on a postcondition that is a TAUTOLOGY as written: `§S (forall ((i i32)) (-> (&& (&& (>= i INT:0) (< i n)) (!= i INT:3)) (!= i INT:3)))` threw under `calor run` and printed under `calor run --verify`. Also mis-lowered `§Q` preconditions, which never elide — a pure false alarm there, fixed by the same change. Keeping the implication makes a too-wide range harmless: the extra values are guarded by the antecedent, so the implication is vacuously true, and `??=` can only ever widen. `exists` shares the extraction but fails safe (its runtime check comes out weaker than the proof) |
| D13 | **`Substring` out of range throws in .NET; Z3's `str.substr` totalizes to `""`** | The body encoder collects start/count range conditions for normal returns. This does not establish all exceptional paths. Neither overload qualifies for the predicate lift. |
| D11 | **Shift counts were unmasked** — solver shifts yield 0 for count ≥ width while C# masks by width−1 (`1 << 32` is 1 at runtime; a proof of `(x << 32) == 0` elided a failing check) (#833 review C3) | **Closed by modeling (W1 Slice 1):** the count is masked at the left operand's promoted width; shifts bypass binary numeric promotion (left promotes individually); counts wider than 32 bits → `Unsupported` |

### 4.1 The string-model demotion (D3/D12, v0.12)

A proof with any unestablished string term or excluded string operation remains
**`Assumed`**. The stable assumption identifier retains its historical byte-model
wording for compatibility; see D12 for the current literal encoding:

> `string-model` — the solver's strings are total, non-null and UTF-8-byte-counted, while .NET's are
> nullable and UTF-16-code-unit-counted (D3/D12); a proof touching string semantics is conditional on
> the value being non-null and ASCII

`Assumed` **never elides** the runtime check (elision also requires a non-vacuous proof without a hold — opt-in during
v0.13/v0.14, and **on by default since v0.15** once the differential gate below reached 0 mismatches;
`--keep-proven-guards` opts out), so a false string proof can no longer delete a check that would
have failed. This is the D8 precedent — name the
assumption rather than silently strengthen the claim.

**Both elision channels are covered.** Postconditions elide on `Proven`; *refinement obligations*
separately elide on `Discharged` (`CSharpEmitter` drops the `if (!(cond)) throw`), and
`ObligationSolver` shares this string theory. It carries the same demotion, so a refinement predicate
like `(> (len #) INT:0)` cannot discharge away its guard either. That path is reachable only through
the MCP `refine` tool today, which is why it was missed on the first pass.

**Why demotion instead of refusal.** D4 and D9 were closed by refusing an operation, because the
divergence was confined to one. D3 and D12 are properties of the *sort*: every total axiom of Z3's
string theory is affected. Refusing operation-by-operation would be whack-a-mole, and three
adversarial review rounds found three separate vectors behind exactly that kind of enumeration. The
demotion closes the whole class **including vectors nobody has found yet**, because it removes the
mechanism — elision — that turns any false `Proven` into a deleted check.

**The trigger asks the solver, not the AST.** `ContractTranslator.TouchedStringTheory` is set at the
point a term of Z3's string sort is *created* — every string literal, every declared `str`, every
string operation, every field-accessor result sort. `RequiresStringAssumption`
also records unsafe sources and excluded operations monotonically across the query.
An established term never clears an earlier unestablished read.

That is a **structural** claim, not an enumeration, and it rests on one checkable fact: `MkString`,
`StringSort` and `MkSeqSort` appear in `ContractTranslator.cs` and **nowhere else in the compiler**.
If that stops being true, this argument stops holding — so a change that mints a string sort
elsewhere must set the flag there too.

This is the second version of the trigger, and the first one's failure is worth recording because it
is the natural thing to write. It derived the answer from the parameter/result types plus a walk of
`§Q`/`§S`, and it **missed the function body** — which is asserted into the same solver
(`TryEncodeResult` adds `result == encode(body)`). So this program had no string parameter, an `i32`
return, and no string node anywhere in its contract, and was still `Proven` and still **elided**:

```calor
§F{f1:ByteLen:pub} () -> i32
  §S (== result INT:2)
  §R (len STR:"é")
```

The accompanying claim that "the body is covered by the same coarseness" was a **non-sequitur**: the
coarse rule covered the body only when a string arrived via a parameter or the result type. Asking
the translator removes the reasoning step entirely.

**Declarations are query-local (#1862).** Both proof channels register each
parameter's true type without creating its solver sort. Translation creates
the sort on its first read, including reads through the encoded body,
preconditions, asserted path facts and immutable local definitions. An unread
string does not demote an integer-only query. A string read only by the body
still sets the same string-theory flag and undergoes the same establishment check.

**What it costs.** Elision on string postconditions — an optimization, not assurance. The proof is
still computed and still reported; the runtime check simply survives. Nothing that compiled before
stops compiling.

**Arrays and user types are covered by the same demotion (D14).** An earlier revision of this section
said "numeric and array contracts are unaffected". That was accurate and it was the hole: the class
is not *strings*, it is **a sort Z3 models as total where the .NET value can be null**, and arrays
and user-type sorts are two more members of it. `TouchedNullableReferenceSort` is set where those
sorts are minted and drives the same demotion unless an array has the
establishment evidence below. `List<T>` remains a user type: its `Count`
can change through mutation, unlike array length. No user type qualifies.

**The query, not the signature, determines the reach.** Unread arrays and
class-typed parameters create no reference sort. An unread floating-point
parameter no longer refuses a numeric query; reading it still refuses with
its declared type. `result` is also created only when read. Array element
and length access must resolve a registered true type: there is no fallback
to `i32` elements or an invented length. These rules do not drop preconditions
or facts merely because they share no variable with the goal.

Proofs newly enabled by omitting unread nonprimitive declarations carry
`query-local-declarations` provenance. They remain `Proven`, but display
`proven (elision held)` and retain runtime guards throughout 0.35. Cache
restoration reapplies the live hold policy; neither time nor a warm cache
promotes them.

**Established predicates (#875).** Postconditions and explicit proofs can use
literal strings, immutable bindings of established values and string-only
`Concat`. A string result requires established returns on every modeled branch.
Equality, `Equals`, `Contains`, `IsNullOrEmpty` and explicitly ordinal
`StartsWith` and `EndsWith` use ordinal code-unit semantics. Nonordinal modes
and culture-dependent defaults remain refused. Count, index and substring
operations anywhere in the query retain the assumption (D12/D13).

The structural guard slice accepts a leading binder-selected built-in
`if s == null` (either operand order) with only a throw, no alternatives,
no entry predicates, and a by-value string or `int[]` parameter. For a string,
only an immediate `return s` or final `proof` consumes that fact. The compiler keeps the throw
and never translates null. No fact crosses mutation, an intervening statement
or a join. An annotation, dereference, field, generic payload, mutable local,
unknown call or oblivious module cannot establish a string. Unsupported
expressions may be refused rather than assumed. Neither implication nor
precondition vacuity checks use this lift. Newly proven predicates carry
`established-string` provenance and retain runtime guards throughout 0.35.

**Established arrays (#1851).** Both types require a known non-null source
or the kept guard above, in a non-oblivious module. A string literal supplies
its own value; an array needs a fresh allocation with modeled length (§4.2).
Unlike strings, arrays have mutable elements. Guard evidence covers only an
immediate `return s.Length` for postconditions without element reads, or
`if s.Length > 0` with a direct `return s[k]` and a literal fallback return.
Here `k` is a literal and the separate test must prove its bounds. No alias,
loop or element state is inferred. A direct literal index returned immediately
after a `let` allocation uses its exact literal size or integer initializer.
Mutable and oblivious bindings cannot lift the demotion. Unmodeled paths can
be `Unsupported` rather than `Assumed`.

Neither an earlier dereference nor the access itself establishes non-null:
it may throw or be caught, and using the access would assume its own safety.
For plain arrays the emitter retains CLR indexing; `ShouldEmitObligationGuard`
controls additional logical bounds for indexed types. The kept throw and
postcondition remain observable, including to null callers from C#. New
proofs retain guards through `throw-fallthrough` or `established-array-allocation`.
Binder-dependent null throws bypass the syntax-only postcondition cache.

### 4.2 Bounded array-state encoding

The postcondition body encoder supports straight-line `int[]` allocations,
initializers, aliases and element stores. Literal allocation sizes range from
0 to 1024. Stores use the current array version; aliases share updates, scalar
snapshots retain their earlier values, and returned arrays retain their length.
Distinct fresh allocations have distinct reference identities even when their
contents match.

Every access must have an index proved in range from entry predicates and
current scalar definitions. Unknown bounds, symbolic allocation sizes, branching
array bodies, allocations or stores for other element types, computed array bases, reference reassignments
and element-bearing entry refinements remain `Unsupported`. This is not a
normal-return assumption that silently drops out-of-range paths.

**Immutable fresh allocations can be `Proven`; their guards remain.** In a
non-oblivious module, an allocation, its immutable aliases and a result returned
from them have recorded non-null establishment. A mutable binding or alias,
an input array outside the guarded slice in §4.1, and every oblivious module
retain demotion.

Queries that read multiple array parameters and write to one additionally name
`array-parameter-separation`; an aliased caller can violate that assumption,
and its runtime postcondition guard remains. Unread parameters are not minted
while updating known aliases. Both `array-state` and `established-array-allocation` are under the
0.35 elision hold. All ten array-state sweep cases retain postcondition guards
in both emissions, including the three `Proven` cases. This coverage does not
extend to general aliasing, array `old()` snapshots or loop havoc.

Each function result records syntactic array-write targets. This is not a
complete interprocedural heap summary: computed targets carry `<computed>`,
and callers must separately account for calls and aliases before using it for
loop havoc. The semantics version and structural cache keys cover allocation
sizes, initializer elements, stores and their indices.
Cache scope also includes module nullability, so an oblivious module cannot
reuse a non-oblivious module's established-allocation proof.

### 4.3 Written `while` invariants

The verifier checks partial correctness for a single mutable `int` local,
initialized from a literal or an `int` parameter, then returned immediately
after a `while`. The loop has one written invariant, one assignment using
addition or subtraction, and optionally a trailing `continue`. A single
leading `if` may break, return an integer atom or continue without updating.
Break exits with the current value; return uses its own expression. Predicates
combine comparisons of names and literals with `&&` and `||`. Checked
updates must be safe over the entire induction domain.

`loop-entry` checks the initial value. `loop-preservation` starts from an
arbitrary local value satisfying the invariant and guard, not the initializer.
Its `pre.` and `post.` bindings describe one induction step, not necessarily
a reachable execution. The postcondition checks the exit state only after
both proofs succeed. An insufficient invariant is not a function refutation:
only a concrete exit at the initial head currently establishes one. Empty or
unconfirmed proof domains do not earn proofs. These checks bypass the
ordinary postcondition cache and retain runtime guards under the 0.35 hold.

Other loop shapes, including later branches, array writes, multiple clauses and
nested loops, do not use this rule. No termination claim follows.

### 4.4 Bounded scalar SSA

In loop-free `int` and `bool` code, `scalar-ssa` gives each `set` a new
version on its path. A `let` snapshot keeps the version it read. A top-level
`proof` reads mutable locals at that statement, not at exit. Its prefix may
branch but cannot contain earlier exits, proof guards, calls, division,
remainder or parameter writes. By-reference parameters and refinements also
exclude this proof path.

Postconditions read the last committed parameter values at each normal exit,
including early returns and `void` fallthrough. Unwritten parameters keep their
input values. With inline entry predicates and parameter writes, all parameters
must be by-value `int` or `bool`, the return type `int`, `bool` or `void`, and
the claim must read `result` or a reassigned parameter. A write rechecks only
its target's refinement: `#` denotes the candidate and names read pre-write
values. Failure throws before commit. The verifier must establish a feasible
normal return; always throwing cannot prove the postcondition.

The scalar model excludes width-changing bindings, reference writes and heap
updates. Parameter exit-state queries also exclude division and remainder.
The body encoder allows 32 levels of branch nesting, 1,024 steps across
branches and 10,000 nodes per substituted expression. The 0.35 elision hold
keeps assignment rechecks and postcondition guards even for `Proven` results.
See [`calor verify`](cli/verify.md).

## 5. Typed bug-pattern analysis

Division-by-zero, integer-overflow, index-bounds, off-by-one, and null/option
findings do not use a second Z3 translator. `TypedBugPatternAnalysis` consumes the
bound tree and shared CFG directly:

- facts are keyed by `SymbolId`; assignments and `ref`/`out` calls are strong updates;
- authoritative `SymbolId` nonzero guards disable the legacy name fallback, so
  overloads cannot inherit another declaration's guard. For each callable, the AST
  analysis pass also applies typed CFG narrowing at entry to supported integral
  comparisons and one-dimensional array-length bounds in bound parameter
  refinements, excluding postconditions and `out` refinements;
- true and false CFG edges receive positive and negated refinements respectively;
- constant conditions are evaluated before edge propagation, pruning infeasible CFG
  branches rather than analyzing dead bug seeds;
- conditional expressions and short-circuit `&&`/`||` use expression-level control
  flow: exact dead arms are skipped, while unknown conditions refine and join branch
  states;
- condition refinement itself is evaluation-ordered: `&&` evaluates its right side
  only after a true left refinement, `||` only after a false left refinement, and
  right-side `ref`/`out` mutations are visible in the selected branch;
- ordinary expression operands are evaluated left-to-right, so `ref`/`out`
  mutations in a left operand affect analysis of the right operand;
- integral ranges retain width and signedness, apply C# integral promotions
  including `int`/`long` constant-expression conversion beside `uint`/`ulong`,
  and model target conversions, unchecked wraparound, and signed `MinValue / -1`;
- narrow integral operands are promoted before mixed `u32` rules, and division
  ranges include the interior `-1`/`1` extrema without ever evaluating a zero
  endpoint;
- signed `MinValue / -1` and `MinValue % -1` exceptional overflow is checked
  for binary and compound forms;
- binary and compound shift counts use C# low-bit masking (five bits for the
  `int` family, six for the `long` family), including negative counts;
- explicit numeric casts are checked against the exact target range; decimal to
  integral overflow is exceptional, while narrowing integral casts retain their
  emitted unchecked-wrap semantics;
- decimal literals and constant arithmetic retain exact `decimal` values; unknown
  decimals use a sound zero/nonzero abstraction;
- arrays, multidimensional arrays, strings, ranges, index-from-end, array length,
  `None`/`Some`, explicit `Ok`/`Err` variants, and exact typed Option/Result
  operations (including inverse `UnwrapErr`) are structural bound-node semantics;
- sequence receivers and every index operand are evaluated exactly once, left to
  right; mutations in the receiver or an earlier multidimensional index affect
  every later index check;
- `None` comparisons are normalized in either operand order, and any evaluated
  expression call with a `ref`/`out` argument strongly invalidates the referenced
  Option/Result state;
- compound `/=` and `%=` share the same guaranteed/possible/incomplete divisor
  analysis as binary division and remainder;
- direct same-symbol identities such as `x - x == 0` retain correlation without
  inferring equality for unrelated or merely same-named symbols;
- lattice joins treat unknown presence/variant state as top (`Maybe`), never as an
  identity element that preserves one predecessor's proof;
- for-loop conditions convert symbolic `Length` and `Length - 1` aliases into
  sequence-bound facts, including unreachable empty-array loop bodies;
- bounds facts relate an index to the identity and dimension of the sequence whose
  length was checked, so an unrelated length cannot prove safety;
- off-by-one findings require an inclusive loop, a real structural sequence access,
  the induction variable in that access, the same sequence length in the bound,
  a shared semantic constant-step direction, a feasible initial loop condition,
  and endpoint reachability under step divisibility;
- unresolved/interop semantics emit `Calor0929`; optional heuristic hints use
  distinct `Calor0940`–`Calor0944` info codes and never masquerade as verified
  `Calor0920`–`Calor0927` findings.

The adversarial typed-checker corpus enforces at least **95% precision** and
**95% recall**, with zero known false-safety cases in that corpus. A generated-C#
runtime oracle separately executes representative safe and failing programs.

Call-target substrings and variable names are not proof facts. Exact Option/Result
method identities are interpreted only when the receiver has the corresponding
bound type. Contract proofs still use `ContractTranslator`; bug-pattern findings
and contract proofs therefore remain separate analyses.

### 5.1 Bounded taint sanitization

These are sink-local taint rules, not contract proofs or general sanitizer
registrations. `BenchmarkSubjectRegressionTests` is their registered instrument;
the soundness sweep has no taint-diagnostics channel.

For command execution, immutable string bindings may build
`"'" + x.Replace("'", "'\\''") + "'"` with the resolved .NET string
overload, with arguments mapped to `oldValue` and `newValue` in that order.
The admitted later operation is literal concatenation: the recorded
script is exactly `echo ` followed by that single-quoted word, optionally
followed by one space. Both forms recover the original hostile input after
.NET's actual argument handling and a restricted POSIX literal check.
Only a straight-line `/bin/sh` `ProcessStartInfo.ArgumentList` sequence
`Add("-c")`, `Add(script)`, `Process.Start(startInfo)` qualifies. All three
calls must be standalone statements in order. Object initializers,
configuration writes other than `UseShellExecute=false`, configuration
escapes, control-flow blocks, collection aliases and extra collection uses
reject this proof. Other transformations, argument-string transport,
interpreters, `eval`, and quoting contexts retain command taint.
Adding a tainted argument to a shell or unknown process configuration is a
conservative sink even if no later `Start` is visible. Only the subject's
unmodified `ProcessStartInfo("ls")` direct-argv case is exempt; an executable
missing from a shell-name list is not trusted. Explicit `AdditionalSinks`
contracts remain independent and never receive the POSIX exemption, including
through function summaries.

For file paths, an immutable built-in string basename must come from the resolved
`System.IO.Path.GetFileName(string)` overload, optionally coalesced with `""`.
CFG edges must exclude both `"."` and `".."` on every path to the read or
write. An untainted literal directory prefix ending in `/` must precede that
value; a bare basename, later suffixes and transformations retain taint.
Each immutable alias is checked separately; an intervening mutable read
cannot be reinterpreted using its sink-time value. Late or
non-dominating guards, object-typed or mutable basename bindings, the original input, and
user-declared `GetFileName` helpers do not qualify. This rule assumes the
platform's path separators and a trusted parent directory and prefix. It
establishes lexical confinement, not protection against symlinks or filesystem
races. Runtime controls intercept the requested paths; they perform no real
file operation.

Neither rule clears taint for another sink category or for a later unmodeled
transformation. The original security findings and the subject-file negative
controls remain required diagnostics.

## 6. Maintenance rule

Any change to `ContractTranslator`'s accepted forms MUST update this document in the same PR. When Phase 2b lands the positive-whitelist rearchitecture, this document becomes generated output and the hand-maintained version is retired.

## Appendix A — machine-enumerated whitelist (generated)

The authoritative enumeration lives in code: `ModeledForms` in
`src/Calor.Compiler/Verification/Z3/ContractTranslator.cs` (guarantees plan
D-G2.3). The block below is generated from `ModeledForms.RenderWhitelist()` and
byte-checked by `ModeledFormsTests.Doc_GeneratedAppendix_MatchesCodeWhitelist` —
when the whitelist changes, regenerate this block from the test's failure
output.

**Reading BCL members:** The generated block lists normalized forms, not
method names. Array indexing uses `ArrayAccessNode`; array `Length` and
list `Count` use `ArrayLengthNode`. String members use `StringOperationNode`
and the `string-operations` row. See §2 for the accepted overloads and §3
for refusals; no general call or `Math` node is whitelisted.

**Scope:** the whitelist gates the `§Q`/`§S` contract path in `Z3Verifier`.
The obligation solver, implication prover, and guard discovery instantiate
the translator directly and remain ungated (their fallback behavior is
unchanged); extending the gate to those paths is future work.

<!-- BEGIN GENERATED WHITELIST (ModeledForms.RenderWhitelist) — do not edit by hand -->
```
scalar-types: i8, i16, i32, i64, u8, u16, u32, u64, bool, str
array-element-types: i8, i16, i32, i64, u8, u16, u32, u64 (with synthetic $length)
expression-kinds: IntLiteralNode, BoolLiteralNode, StringLiteralNode, ReferenceNode, BinaryOperationNode, UnaryOperationNode, ConditionalExpressionNode, ForallExpressionNode, ExistsExpressionNode, ImplicationExpressionNode, ArrayAccessNode, ArrayLengthNode, FieldAccessNode, StringOperationNode, SelfRefNode
binary-operators: Add, Subtract, Multiply, Divide, Modulo, Equal, NotEqual, LessThan, LessOrEqual, GreaterThan, GreaterOrEqual, And, Or, BitwiseAnd, BitwiseOr, BitwiseXor, LeftShift, RightShift
unary-operators: Not, Negate
string-operations: Length, Contains, StartsWith, EndsWith, Equals, IsNullOrEmpty, IndexOf, Substring, SubstringFrom, Concat
string-comparison-modes: Ordinal only — a non-ordinal mode is refused, and StartsWith/EndsWith/IndexOf require ':ordinal' EXPLICITLY (.NET resolves their no-mode overloads to CurrentCulture; Contains/Equals are ordinal)
quantifier-bound-variable-types: any declarable type except floating-point (unmodeled types become uninterpreted sorts)
```
<!-- END GENERATED WHITELIST -->
