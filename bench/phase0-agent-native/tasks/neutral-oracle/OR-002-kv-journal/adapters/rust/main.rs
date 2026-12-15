// OR-002 adapter, rust arm (harness-provided, fixed, not agent-editable).
// Maps oracle-wire/1 calls onto the pinned surface; holds no expected value.
// An io::Error is reported as an err record, like an exception in .NET.
mod wire;

use wire::{Value, serve, str_arg};

fn io<T>(result: std::io::Result<T>) -> Result<T, String> {
    result.map_err(|e| format!("io error: {e}"))
}

fn main() {
    std::process::exit(serve(|op, a| match op {
        "Set" => io(kv_journal::set(str_arg(a, 0)?, str_arg(a, 1)?, str_arg(a, 2)?)).map(|_| Value::Void),
        "Get" => io(kv_journal::get(str_arg(a, 0)?, str_arg(a, 1)?)).map(Value::Str),
        "CountKeys" => io(kv_journal::count_keys(str_arg(a, 0)?)).map(|n| Value::Int(n as i64)),
        "Compact" => io(kv_journal::compact(str_arg(a, 0)?)).map(|_| Value::Void),
        _ => Err(format!("unknown operation {op}")),
    }));
}
