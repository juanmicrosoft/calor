// OR-002 adapter, csharp arm (harness-provided, fixed, not agent-editable).
// Maps oracle-wire/1 calls onto the pinned surface; holds no expected value.
using static OracleWire;

return Serve((op, a) => op switch
{
    "Set" => Void(() => KvJournalLib.KvJournal.Set(Str(a[0]), Str(a[1]), Str(a[2]))),
    "Get" => KvJournalLib.KvJournal.Get(Str(a[0]), Str(a[1])),
    "CountKeys" => KvJournalLib.KvJournal.CountKeys(Str(a[0])),
    "Compact" => Void(() => KvJournalLib.KvJournal.Compact(Str(a[0]))),
    _ => throw new NotSupportedException("unknown operation " + op),
});
