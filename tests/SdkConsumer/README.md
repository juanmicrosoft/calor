# SdkConsumer — the M-A1 package-consumption fixture

This is the template consumer project behind the **M-A1 SDK consumability**
metric (wedge plan v0.11, D-W1.2): a fresh project that restores, builds, and
tests green against the **published `Calor.Sdk` package artifact** — never a
source-tree `ProjectReference`.

It is exercised by `.github/scripts/test-sdk-package.sh`, which:

1. packs `Calor.Sdk` into a temporary local feed, or copies the package from
   `CALOR_PACKAGE_FEED` when testing an already-built artifact,
2. copies this template to a temp directory and substitutes the explicit
   `Sdk="Calor.Sdk/<version>"`, the local feed, and the target framework of
   both projects (`CALOR_CONSUMER_TFM`, default `net10.0`),
3. restores with a **fresh** `NUGET_PACKAGES` directory and lock files,
4. repeats restore with the package feed unavailable to prove offline use,
5. performs clean Release and Debug builds, an incremental rebuild, and a
   design-time build,
6. builds with `CalorVerify=true` and asserts:
   - no `Calor0710` (Z3-unavailable-in-task-context) warning, and
   - a `Calor0712` refutation warning from the deliberate canary contract in
     `CalorLib/quotes.calr` — positive proof that the packaged Z3 actually ran,
7. runs a dependency-free console assertion harness that calls into the
   `.calr`-compiled code,
8. copies `metadata-probe.calr.txt` into the library and requires the next build
   to fail with `Calor0272`: the task must read .NET metadata to detect the
   nullable return assigned to a non-nullable string.

The placeholders make this template unbuildable in place — that is intentional.
Only the script's substituted copy builds, so the fixture can never silently
degrade into a source-tree consumer.

## Installed CLI metadata on .NET 11

With `CALOR_CONSUMER_TFM=net11.0`, `.github/scripts/test-cli-tool-consumer.sh`
also compiles `metadata-probe-net11.calr.txt` outside the checkout. The only
errors must be `Calor0272` on line 4 and `Calor0274` on line 5. The .NET 11
API `System.Net.Mime.MediaTypeMap.GetExtension(string)` returns `string?`
but requires a non-null argument. The two calls violate one boundary each.

The compiler uses a separate .NET 11 manifest (#1639). Comparing **all**
`Microsoft.NETCore.App/11.0.1/*.dll` basenames on macOS arm64 with
`assemblies[].assemblyName` in `bench/phase0-agent-native/metadata-references-manifest-11.json`
found all 167 listed names and 14 exclusions (#1640). None of the excluded
names pass `MetadataAllowedNamePrefixes`. Keep them out of implicit binding:

- `Microsoft.Extensions.Caching.Abstractions`, `Microsoft.Extensions.Configuration.Abstractions`,
  `Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Diagnostics.Abstractions`,
  `Microsoft.Extensions.FileProviders.Abstractions`, `Microsoft.Extensions.Hosting.Abstractions`,
  `Microsoft.Extensions.Logging.Abstractions`, `Microsoft.Extensions.Options` and
  `Microsoft.Extensions.Primitives` are new to the shared framework since 10.0.16.
  Keep the explicit-reference policy for these package contracts: admitting
  runtime copies would cause `MetadataContext` to skip same-named project references.
- `Microsoft.VisualBasic.Core`, `Microsoft.Win32.Primitives`, `Microsoft.Win32.Registry`,
  `System` and `WindowsBase` were already excluded on 10.0.16. Keep the same
  language-specific, platform and compatibility assembly boundary on both
  runtimes. The `System.` prefix does not include bare `System`.
