// OR-001 adapter, calor arm (harness-provided, fixed, not agent-editable).
// Calor module M emits namespace M / static class MModule.
// Maps oracle-wire/1 calls onto the pinned surface; holds no expected value.
using static OracleWire;

return Serve((op, a) => op switch
{
    "NeedsQuoting" => global::CsvRow.CsvRowModule.NeedsQuoting(Str(a[0])),
    "EscapeField" => global::CsvRow.CsvRowModule.EscapeField(Str(a[0])),
    "JoinRow" => global::CsvRow.CsvRowModule.JoinRow(StrList(a[0])),
    "SplitRow" => global::CsvRow.CsvRowModule.SplitRow(Str(a[0])),
    _ => throw new NotSupportedException("unknown operation " + op),
});
