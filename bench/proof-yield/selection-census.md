# Prospective corpus selection census

Recorded before computing public-member rankings or selecting corpus modules.
This only makes #1843's source census explicit; it does not change the four-per-
project quota, default-compilation condition, type families or six-module floor.
No proof outcomes inform selection.

Use the immutable E parser on the native converted source bytes, not regexes,
inherited CLR members or a second proof counter. Count source-declared public
API declarations: public types, constructors, methods, functions, operators,
properties, indexers, fields and events, plus implicit-public interface
signatures and enum members. A declaration inside a nonpublic type is not
effectively public. Count a property once, not once per accessor. Exclude local
functions, inherited members and compiler-synthesized record members. A written
record's primary parameters belong to its written type declaration for the
type-eligibility census, without inventing extra synthesized declarations.
Count all written preprocessor branches, deduplicating shared AST references;
the later default-compilation predicate is unchanged.

The eligibility condition says "a member", not "a public member": inspect
declared nonpublic members too. The hand-layer coverage condition remains
specifically public. Parameter/result types match `int` / `System.Int32`,
`string` / `System.String`, arrays, and syntactically named `List<T>` /
`System.Collections.Generic.List<T>`. Strip a leading `global::`; reference
nullable suffixes do not change these families. Nullable value `int?`, wrapper
types such as `Task<string>`, `IList<T>` and nested generic arguments alone do
not qualify. Properties/indexers expose their declared value type as their
getter result or setter input. A field's type alone is not a parameter/result.
Delegate signatures expose their declared parameter/result types; E emits
delegate declarations as public. These are selection categories, not claims
that a name is a trusted BCL model or that a body can be proved.

Order by public declaration count descending and original corpus source path
ordinal ascending. A parse failure has an unavailable count, never zero; such
a file also fails default compilation and cannot be selected. Retain its exact
first diagnostic. Record all candidates and the quota/type/compilation reason
for every exclusion, with a null compiler error for non-error exclusions.

The E-native eligibility run already inspected default compilation only:
153 candidates, 74 passing and 79 failing. It did not inspect public counts,
qualifying types, contract yield or solver results. Final selection still
requires C's native classifications and archived bytes to match, or a fresh
census over C's actual output.
