// OR-001 adapter, rust arm (harness-provided, fixed, not agent-editable).
// Maps oracle-wire/1 calls onto the pinned surface; holds no expected value.
mod wire;

use wire::{Value, list_arg, serve, str_arg};

fn main() {
    std::process::exit(serve(|op, a| match op {
        "NeedsQuoting" => Ok(Value::Bool(csv_row::needs_quoting(str_arg(a, 0)?))),
        "EscapeField" => Ok(Value::Str(csv_row::escape_field(str_arg(a, 0)?))),
        "JoinRow" => Ok(Value::Str(csv_row::join_row(list_arg(a, 0)?))),
        "SplitRow" => Ok(Value::List(csv_row::split_row(str_arg(a, 0)?))),
        _ => Err(format!("unknown operation {op}")),
    }));
}
