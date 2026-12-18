# Corpus hand-layer authoring

Historical authoring record, retained from before the joint freeze. Final
C/source reconciliation and bounded CLR authoring checks are recorded in
`README.md`; the pending statements below describe the original event.

Unfrozen, authored by the coordinating AI agent, GPT-6.1 Sol (`gpt-6.1-sol`).
The selected bytes come from the #1853 workflow record candidate at
`cfe5ac774c0603732c6eb12ec6cb7bdec7f78803`, run 50173321939. The reporting lane
compared all 281 archived written outputs and classifications with E; source
bytes match. Final C and provenance reconciliation remain pending. The fixed
rule yields one MediatR, three Serilog and four FluentValidation modules.
No relaxation or not-measurable branch is used.

All eight isolated original copies passed default compilation on unchanged E,
independently of their original migrated-project paths. No proof observations
have been made on these authored inputs.

## Clauses and limits

- `Casing.Format`: one postcondition specifies exact passthrough for null or
  unrecognized format strings. It does not specify the uppercase/lowercase
  branches, assume their length preservation or narrow the input domain.
- The four language `GetTranslation` methods each have two postconditions:
  a null key returns null; the existing `NotNullValidator` key returns a
  nonempty, nonnull translation. These are deliberately partial specifications,
  not correctness of every localized translation. They preserve all input
  domains and the original switch tables.
- `ObjectDetails.Compare` and `CompareByLocation`: attempted normal-return
  range postconditions `result >= -1 && result <= 1`. Default E compilation
  then reports `Calor0274` on existing guarded nullable arguments/receivers.
  The original isolated copy compiles. Both attempted clauses were removed
  before freezing, without modifying bodies or adding narrower input domains.
  The exact 19 diagnostics are retained in the coordinator's
  `corpus-hand-default-compile-E.json` session artifact. This is a compilation refusal,
  not a solver outcome or evidence the range promise is false.

## Explicit member omissions

Coverage is recorded conservatively for declared-public relevant members even
inside internal types, not only effectively public API.

- `ObjectDetails.Name`, `AssemblyName`, `Location`: auto-property accessors.
  No new input domain is asserted and no receiver-state/autoproperty rewriting
  is introduced to manufacture a postcondition.
- `ObjectDetails.Compare`: the attempted range clause causes the compilation
  diagnostics above. Retain the original unchanged file and this omission.
- `MessageTemplateFormatMethodAttribute.MessageTemplateParameterName`:
  auto-property with a private setter. Constructor assignment permits null or
  empty runtime values, so nonnull/nonempty is not asserted without justification.
- `MessageTemplateFormatMethodAttribute..ctor(string)` and
  `LoggingFailedException..ctor(string)`: E has no constructor postcondition
  surface. Neither body establishes a defensible new parameter restriction;
  no arbitrary nonempty/nonnull domain is invented to fill coverage.

The private nullable-return helpers are outside the literal int/string/array/
List parameter/result rule; no nullable scalar model is silently assumed.
`CompareByLocation` is an additional attempted private-member contract and is
also removed, as documented above.

Three files remain byte-identical to their originals: ObjectDetails,
MessageTemplateFormatMethodAttribute and LoggingFailedException. Exactly five
files receive contracts (Casing and four language files), with
nine retained source postcondition clauses and two removed attempted clauses.
No body, effect row, constant, raw directive, modifier or import changes.
Compilation alone is not truth, proof yield or mutation evidence; CLR authoring
checks and final joint freeze are still required.
