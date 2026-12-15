# N1-006 — Legacy message keys (behavioral specification)

This is the only task statement either arm sees. It is arm-neutral: it specifies
behavior and a public surface, never implementation language idioms.

The starting code is a slice of an existing library: the message tables of five
languages (English, French, German, Spanish, Italian), as the library ships them.
Each language is a class `<Name>Language` (for example `FrenchLanguage`) in the
namespace `FluentValidation.Resources`.

## Existing behavior (already implemented)

`GetTranslation(key)` returns the language's message template for a message key,
such as `"EmailValidator"` or `"Length_Simple"`. Keys match exactly
(case-sensitive). An unknown key, or a null key, returns null.

## Task: accept the legacy message keys

Older releases of the library named their messages with lower-case legacy keys.
Change every language's `GetTranslation` so that each legacy key below returns
exactly what the same language returns for the current key beside it:

| Legacy key | Current key |
|---|---|
| `email_error` | `EmailValidator` |
| `greaterthanorequal_error` | `GreaterThanOrEqualValidator` |
| `greaterthan_error` | `GreaterThanValidator` |
| `length_error` | `LengthValidator` |
| `lessthanorequal_error` | `LessThanOrEqualValidator` |
| `lessthan_error` | `LessThanValidator` |
| `notempty_error` | `NotEmptyValidator` |
| `notequal_error` | `NotEqualValidator` |
| `notnull_error` | `NotNullValidator` |
| `predicate_error` | `PredicateValidator` |
| `regex_error` | `RegularExpressionValidator` |
| `equal_error` | `EqualValidator` |
| `exact_length_error` | `ExactLengthValidator` |
| `inclusivebetween_error` | `InclusiveBetweenValidator` |
| `exclusivebetween_error` | `ExclusiveBetweenValidator` |

Rules:

- Legacy keys match exactly, like current keys: `"EMAIL_ERROR"` or
  `" email_error"` is unknown and returns null.
- Every current key keeps its message, in every language.
- Any key that is neither a current key nor a legacy key in the table, and a
  null key, still return null.

## Constraints

- Pure computation only: no I/O, no global state.
- Do not change any message text.

## Public surface (pinned; held-out tests bind to it via a fixed per-arm shim)

For each of `EnglishLanguage`, `FrenchLanguage`, `GermanLanguage`,
`SpanishLanguage` and `ItalianLanguage` in namespace `FluentValidation.Resources`:
the static function `GetTranslation(string or null) → string or null`. Keep these
class names, the namespace and the signature. The classes may stay internal: the
harness-provided shim (not editable by the agent) reaches them by name.
