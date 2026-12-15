# Disposal check spike (#1842)

## Definitions and decision rule

[Annex A, A-1.13, item 8](../plans/agent-native-gates.md#annex-a)
([#1770](https://github.com/juanmicrosoft/calor/issues/1770)):

> Item 8 counts distinct B runs with null, missing-case or resource-leak failed iterations
> or escaped defects. Fewer than five static opportunities or 30 valid runs on pairs with
> opportunities is not measurable; at least five event runs and at least 10% is above
> threshold; at least 30 runs and at most one event run is below threshold; the gap is held.

- **Opportunity:** a local of a type implementing `IDisposable` or `IAsyncDisposable`
  created in code the agent wrote or changed. Count static sites, not loop iterations.
- **Leak:** an opportunity left undisposed on some path that does not escape.
  Returning the resource, storing it in a field or passing it to a call or
  constructor counts as escape.
- **Run:** a valid run on a pair with at least one opportunity. A declined
  source or missing archive is absent, not a negative observation.
- **Event (the deviation):** a run whose final sources contain at least one
  hand-checked leak, not a failed iteration. A leak need not fail a test.

Apply the rule within each registered epoch, never pooling epochs. Read the
Calor arm (B in #1605); report C# alongside it under the same definitions.
First require at least five opportunities across the pair set and 30 eligible
runs. Otherwise **not measurable** keeps #1870 open and unstarted. With both
floors met, at least five distinct event runs and at least 10% of eligible
runs means **go** (proceed); at most one event run means **drop** (close as
not planned); anything between means **hold** (wait for more sources).
