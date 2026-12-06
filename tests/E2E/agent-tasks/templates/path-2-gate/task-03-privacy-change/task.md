# task-03: Make a private function public and update 5 call sites

## Prompt to the agent

The function `ComputeTax` in `setup/TaxCalc.calr` is private.
Five call sites across three other files
(`setup/Order.calr`, `setup/Invoice.calr`, `setup/Receipt.calr`)
currently call a public wrapper named `ComputeTaxWrapper`.

Make `ComputeTax` public and update all 5 call sites to call
`ComputeTax` directly. Delete the now-unused `ComputeTaxWrapper`
function from `TaxCalc.calr`.

## Acceptance

Use `calor://primer` or `calor_help` for current visibility and calls.
The check compiles the four files, verifies visibility and wrapper removal,
and runs all callers. Two tax calls must supply `OrderTotal`, and one each
must supply `InvoiceLine`, `InvoiceFooter` and `ReceiptTotal`.

## Why this stresses the ID system

Tests cross-file identity. In Phase 2, callers reference compact IDs
of `ComputeTax`. The wrapper deletion forces the agent to update all
sites correctly; a missed site would either compile-fail or change
semantics.

## Multi-edit qualifier

3 caller files × variable sites + 1 visibility change + 1 deletion =
≥6 sites across ≥4 files.
