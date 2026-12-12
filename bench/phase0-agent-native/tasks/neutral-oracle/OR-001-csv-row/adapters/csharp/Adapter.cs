// OR-001 adapter, csharp arm (harness-provided, fixed, not agent-editable).
// Maps oracle-wire/1 calls onto the pinned surface; holds no expected value.
using static OracleWire;

return Serve((op, a) => op switch
{
    "NeedsQuoting" => CsvRowLib.CsvRow.NeedsQuoting(Str(a[0])),
    "EscapeField" => CsvRowLib.CsvRow.EscapeField(Str(a[0])),
    "JoinRow" => CsvRowLib.CsvRow.JoinRow(StrList(a[0])),
    "SplitRow" => CsvRowLib.CsvRow.SplitRow(Str(a[0])),
    _ => throw new NotSupportedException("unknown operation " + op),
});
