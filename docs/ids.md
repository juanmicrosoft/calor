# Declaration identity

Current Calor source contains **no declaration or structural IDs**. Tooling stores
persisted declaration identities in `.calor/ids.json`. Commit that file alongside
the source. Agents edit names, signatures, and bodies, not identity records.

```calor
module Calculator
  func Double (int:value) → int
    return value * 2
```

An ID identifies a declaration independently of its source spelling and offsets.
Renaming a declaration can preserve its identity; adding a declaration creates a
new identity. IDs are not references that an agent must copy into source.
In-memory parsing and formatting do not create persisted project identities.

## Synchronization and commands

Build, check, watch, migration, and project indexing synchronize their actual
active inputs automatically. Their compilation or project inputs define the
boundary; synchronization does not discover historical inputs.

For explicit registration and recovery:

```bash
calor ids sync /path/to/project --register /path/to/project/active.calr
calor ids sync /path/to/project
calor ids check /path/to/project/active.calr --format json
calor ids index /path/to/project/active.calr --output declaration-index.json
```

`ids sync` without `--register` reconciles the already registered files.
`ids check` and `ids index` synchronize explicitly passed active files before
reading their effective sidecar IDs. Directory arguments select registered
files within that directory, not every `.calr` file underneath it. Register
new inputs explicitly or use the ordinary build/project input discovery.
Neither command writes IDs into source.

`ids check` validates sidecar identities, including duplicate IDs, kind prefixes,
and supported canonical payload formats. The compatibility flag `--allow-test-ids`
does not permit noncanonical entries in persisted sidecars.
`--format json` returns the shared diagnostic envelope, including
input, parse, and identity failures. Invalid source keeps its lexer/parser
diagnostics; unavailable or ambiguous persisted identity uses `Calor0806`.
An exported index is a report, not another authoritative identity store.
Index output cannot overwrite `.calr` source or files directly inside `.calor`.

The source-rewriting `ids assign` command is removed. Use `ids sync` instead.
MCP `calor_format` formats ID-free source; its former ID assignment action is
refused with synchronization guidance. In-memory source cannot establish or
validate persisted project IDs; use project-backed commands for that work.
Source-ID mismatch diagnostics (`Calor0101`) and legacy source-ID lint diagnostics
(`Calor0820`, `Calor0821`) are retired.

## Ownership and discovery

Building one registered file or adding a migration output in a subdirectory
reuses its owning project sidecar rather than creating a shadow store.
Unregistered inputs do not adopt a store above a nearer project boundary.
Automatic discovery stops at temporary, home, and filesystem roots before
opening any sidecar or lock there. Use a dedicated project subdirectory for
persisted identity, not an ambient root.

Compile-time recovery requires a confirmed registration in the current or
pending sidecar; merely finding an ancestor store never recovers its journal.
Ownership comparisons resolve physical directory aliases. Source registration
and transaction paths reject symbolic links inside the identity project.

Frozen original inputs, historical replay probes, and immutable ledgers retain
their original bytes. They are not active inputs to current identity tooling.
Do not register them merely because they have a `.calr` extension.

The eight registered edit scripts keep their original `script.json` files and
source bytes. Current compiler and CLI checks resolve all 57 source snapshots
through `tests/TestData/ActiveSyntax/inputs.json`. The active ES-08 copies retain
the registered diagnostic positions, including padding before its delegate
invocation; its expected diagnostics are unchanged. These checks are current
regressions, not historical remeasurements.

The active fixture registry lists mirror-only identity sidecars separately in
`identitySidecarPaths`. They are project metadata, not additional historical
subjects. Registry checks validate their schema and registered source files
without synchronizing or rewriting identities. Only each validated sidecar's
own `ids.lock` is excluded from fixture enumeration; unrelated metadata and
locks remain visible, and incomplete identity transactions fail the check.

The in-process edit-script harness synchronizes its explicit workspace inputs
before calling the compilation driver, as the CLI does. It checks persisted
declaration IDs across each sequence, unchanged sidecar bytes on resynchronization,
and the original cache-reuse witnesses.

## Conservative reconciliation

Synchronization preserves identity for an exact declaration key: file, container,
kind, name, and signature. A vanished declaration can match a new declaration with
the same kind and signature in the same container or file, but only when both
ends have exactly one candidate. Ambiguous changes fail without changing the
sidecar. Refactoring integrations can provide explicit identity relocations,
including moves across both files and containers.

Container renames are reconciled before retrying unique signature edits, so a
class rename preserves a self-typed member such as `Echo(A) -> A`. Multiple
changed overloads remain ambiguous unless tooling supplies an explicit mapping.
Failed parsing or ambiguous reconciliation must not write a partial sidecar.

A member moved by a plain text edit, then `calor ids sync`, keeps its ID only
when it stays in the same file: moving `Helper` from class `A` to class `B` in
one file keeps the ID (`TextMoveBetweenClassesInOneFileKeepsTheIdAfterSync`).
Moved into a class in another file, nothing matches it, so sync drops the old
ID and mints a new one without any message; `ids sync` prints only a count
(`TextMoveToClassInAnotherFileMintsANewIdWithoutAMessage`). To keep the ID across
files, use MCP `calor_file_write` with `action: "move"`, which passes an explicit
relocation.

The enum-extension syntax migration keeps the allocated IDs when an enum extension
becomes a named module and its functions become methods. Migrated entries record
their original `AllocationKind`; their ordinary `Kind` describes the new declaration.
Only explicit migration mappings can make these two kind changes. A child mapping
must target its migrated owner. Ordinary rename/move mappings still require the same
kind, and synchronization never infers an enum-extension origin from an `Extensions`
name suffix. The source and provenance update use the same recoverable transaction.

The shared declaration inventory includes delegates, events, records, unions,
fields, variants, and proof obligations, including declarations
inside accessor bodies and conditional branches. Unsupported declaration kinds
and indistinguishable unnamed proofs fail explicitly rather than disappearing.
Accessor-local declarations have separate get, set, init, add, and remove scopes.
Module declarations use module identities; legacy static-class declarations
retain class identities.

## Transactions and refactoring

Source edits made through the identity transaction API and MCP file-write path
are journaled with their sidecar update. An interrupted transaction rolls forward
on the next synchronization. Recovery refuses to overwrite an external edit and
keeps its journal for investigation. Independent branch additions can be recovered
from ordinary or diff3 Git conflict markers by `ids sync`; conflicting edits to
one identity are rejected rather than guessed.

MCP `calor_file_write` retains its ordinary `path`/`content` call shape. Its
optional `action` also accepts `rename` and `move`, addressed by `projectDirectory`,
`filePath`, `line`, and `column`. Rename requires `newName`; move requires exact
`changes` snapshots plus `destinationFile`, `destinationLine`, and
`destinationColumn`. Set `preview: true` to validate without applying. Moves
validate parsing and identity, not behavioral equivalence. There is no separate
top-level MCP identity tool. Refactor actions reject stale source or sidecar
snapshots and parameters belonging to a different action.

MCP `action: "rename"` and `calor rename` rename types through `RenameEngine`.
`ProjectSymbolIndex` records type references (annotations, `new`, static call
receivers) with the same `TypeReferenceIndex` the language server uses. A type
rename edits every recorded use in every file and keeps the IDs of the type and
its members (`McpClassRenameKeepsClassAndOverloadIdentityAndEditsUses`). It
refuses with `TypeReferencesNotIndexed` when a use has no exact position, such
as a generic constraint, and with `IntroducesCompileErrors` when the renamed
project's generated C# gains a compile error; both write nothing and say to edit
the files with a plain `calor_file_write` or use editor rename
(`McpClassRenameRefusesWithSentenceWhenATypeUseIsNotIndexed`). `calor rename`
in a registered project passes the same relocation as MCP
(`CalorRenameCommandKeepsFunctionIdentityAcrossFilesInRegisteredProject`).
LSP type rename uses the same type-aware index. LSP rename also covers a `partial` type declared
across several files: the parts form one identity group, every part and every
reference to any part is edited, and the sidecar edit carries an explicit
relocation per part so each part keeps its ID
(`SplitTypeRenameKeepsEveryPartSidecarIdentityAsync`). `RenameEngine` (MCP and
`calor rename`) still refuses such a type with `SplitDeclaration`. LSP rename returns source and sidecar changes
together in one client-applied `WorkspaceEdit`; server-side preparation writes
neither. Sidecar-backed LSP rename requires transactional text-edit support from
the client and refuses unsaved source buffers that differ from disk.
The server reads these requirements from the client's `initialize` capabilities
(`workspace.workspaceEdit.documentChanges` with `failureHandling` of
`transactional` or `textOnlyTransactional`), and a refusal reaches the client as
JSON-RPC error -32803 with its reason
(`SidecarRename_FollowsNegotiatedTransactionalWorkspaceEditCapabilityAsync`).
Transactional clients apply saved source and sidecar edits together; this does
not add a filesystem compare-and-swap guarantee against noncooperating writers.

### Support by tool

Each cell names the test that pins it. S is `DeclarationIdentitySidecarTests`,
R is `RenameEngineSmokeTests` (both in `tests/Calor.Compiler.Tests`), L is
`RenameHandlerTests` and E is `LspE2ETests` (in `tests/Calor.LanguageServer.Tests`).
The public version is `website/content/guides/rename-and-move.mdx`; keep both in
step when behaviour changes.

| Task | `calor rename` | MCP `calor_file_write` | Editor (LSP) rename | Text edit, then `ids sync` |
|---|---|---|---|---|
| Function or member | Keeps ID: S `CalorRenameCommandKeepsFunctionIdentityAcrossFilesInRegisteredProject` | Keeps ID: S `McpRenameUsesPositionsAndKeepsNavigationIdentity` | Keeps ID: L `SidecarIdentitySurvivesLspRenameAndSaveWithoutSourceIdsAsync`, E `SidecarRename_FollowsNegotiatedTransactionalWorkspaceEditCapabilityAsync` | Keeps ID when unique: S `TextRenameAndFileMovePreserveIdentityAfterSync`; refuses when ambiguous: S `AmbiguousTextRenamesWriteNothing` |
| Class | Keeps ID: S `CalorRenameCommandKeepsTypeAndFileLabelIdentityInRegisteredProject` | Keeps ID: S `McpClassRenameKeepsClassAndOverloadIdentityAndEditsUses`; refuses an unplaceable use: S `McpClassRenameRefusesWithSentenceWhenATypeUseIsNotIndexed` | Keeps ID: L `ClassRenameKeepsSelfTypedMemberIdentityAsync` | Keeps ID when unique: S `TextClassRenamePreservesSelfTypedMemberIdentity`; refuses when ambiguous: S `AmbiguousSelfTypedOverloadEditsAfterClassRenameWriteNothing` |
| File label | Keeps ID: S `CalorRenameCommandKeepsTypeAndFileLabelIdentityInRegisteredProject` | Keeps ID: S `McpFileLabelRenamePreservesNamespaceAndEveryPersistedIdentity` | Keeps ID: L `FileLabelRenamePreservesSidecarIdentityNamespaceAndClrOwnersAsync` | Keeps ID: S `TextFileLabelRenameKeepsTheIdAfterSync` |
| Move a member to another class or file | Not offered | Keeps ID: S `McpMoveAcrossClassesAndFilesRetainsExactIdentity` | Not offered | Same file keeps ID: S `TextMoveBetweenClassesInOneFileKeepsTheIdAfterSync`; other file mints a new ID silently: S `TextMoveToClassInAnotherFileMintsANewIdWithoutAMessage` |
| Type declared across files | Refuses `SplitDeclaration`: R `TypeSplitGuardUsesActualQualifiedIdentity`, corpus `RN-06` | Refuses `SplitDeclaration` (same engine) | Keeps every part's ID: L `SplitTypeRenameKeepsEveryPartSidecarIdentityAsync`, `SplitTypeRenameEditsEveryPartAndThirdFileTypeUsesAsync` | Refuses as ambiguous: S `TextRenameOfSplitTypePartsRefusesAsAmbiguous` |
