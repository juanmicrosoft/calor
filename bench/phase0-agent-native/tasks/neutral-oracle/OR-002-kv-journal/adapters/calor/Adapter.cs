// OR-002 adapter, calor arm (harness-provided, fixed, not agent-editable).
// Calor module M emits namespace M / static class MModule.
// Maps oracle-wire/1 calls onto the pinned surface; holds no expected value.
using static OracleWire;

return Serve((op, a) => op switch
{
    "Set" => Void(() => global::KvJournal.KvJournalModule.Set(Str(a[0]), Str(a[1]), Str(a[2]))),
    "Get" => global::KvJournal.KvJournalModule.Get(Str(a[0]), Str(a[1])),
    "CountKeys" => global::KvJournal.KvJournalModule.CountKeys(Str(a[0])),
    "Compact" => Void(() => global::KvJournal.KvJournalModule.Compact(Str(a[0]))),
    _ => throw new NotSupportedException("unknown operation " + op),
});
