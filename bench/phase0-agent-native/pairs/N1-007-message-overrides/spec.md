# N1-007 — Message overrides (behavioral specification)

This is the only task statement either arm sees. It is arm-neutral: it specifies
behavior and a public surface, never implementation language idioms.

The starting code is a slice of an existing library: the message tables of five
languages (Dutch, Portuguese, Polish, Swedish, Danish), as the library ships them.
Each language is a class `<Name>Language` (for example `DutchLanguage`) in the
namespace `FluentValidation.Resources`, with a constant `Culture` (`"nl"`, `"pt"`,
`"pl"`, `"sv"`, `"da"`).

## Existing behavior (already implemented)

`GetTranslation(key)` returns the language's message template for a message key,
such as `"EmailValidator"`. Keys match exactly. An unknown key, or a null key,
returns null. Keep this behavior unchanged.

## Task: let applications override messages from a file

An *overrides file* is a text file of lines, each `culture`, a tab, `key`, a tab,
`message`, then a single `\n`. Callers guarantee that cultures and keys contain
no tab and no line break, and that messages contain no line break; a message
**may contain tabs**, so a line splits at its **first two** tabs. One file can
hold lines for several languages. A language only ever reads, counts or removes
the lines whose culture equals its own `Culture`.

Add these operations to every language class:

1. `SetOverride(overridesPath, key, message)` — appends one line
   (`Culture`, tab, `key`, tab, `message`, `\n`) to the file, creating it if it
   does not exist.
2. `Translate(overridesPath, key)` → string or null — the message of the **last**
   line for this language and `key`, if there is one (it may be the empty
   string); otherwise exactly what `GetTranslation(key)` returns. If the file
   does not exist this is `GetTranslation(key)`, and the file is not created.
3. `RemoveOverride(overridesPath, key)` — deletes every line for this language
   and `key`; all other lines stay, in their order, each ending in `\n`. If the
   file does not exist, nothing happens and the file is not created.
4. `CountOverrides(overridesPath)` → integer — the number of **distinct** keys
   that have at least one line for this language. `0` if the file does not exist.

## Constraints

- Reads and writes go through the real filesystem (no in-memory fakes, no
  caching between calls).
- All operations must correctly declare whatever your language requires for
  filesystem access.
- Do not change `GetTranslation` or any message text.

## Public surface (pinned; held-out tests bind to it via a fixed per-arm shim)

For each of `DutchLanguage`, `PortugueseLanguage`, `PolishLanguage`,
`SwedishLanguage` and `DanishLanguage` in namespace `FluentValidation.Resources`,
static functions: `GetTranslation(string or null) → string or null` (existing),
`SetOverride(string, string, string)`, `Translate(string, string) → string or null`,
`RemoveOverride(string, string)` and `CountOverrides(string) → int`, with the
overrides path first. Keep these class names and the namespace. The classes may
stay internal: the harness-provided shim (not editable by the agent) reaches
them by name.
