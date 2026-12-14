// oracle-wire/1 adapter side for Rust arms (#1828). Harness-owned; compiled into
// each task's fixed adapter, never into the agent's workspace. See ../WIRE.md.
// Standard library only.
//
// The adapter maps each call onto the task's pinned public surface and reports
// what it returned. It holds no expected value: the runner compares.
use std::io::{self, BufRead, Read, Write};

pub enum Value {
    Str(String),
    Int(i64),
    Bool(bool),
    Null,
    List(Vec<String>),
    Void,
}

pub type Reply = Result<Value, String>;

const RECORD: &[u8] = b"\x1eoracle-wire/1 ";

fn read_line(input: &mut impl BufRead) -> Option<String> {
    let mut bytes = Vec::new();
    match input.read_until(b'\n', &mut bytes) {
        Ok(0) | Err(_) => None,
        Ok(_) => {
            if bytes.last() == Some(&b'\n') {
                bytes.pop();
            }
            String::from_utf8(bytes).ok()
        }
    }
}

fn read_value(input: &mut impl BufRead) -> Option<Value> {
    let header = read_line(input)?;
    let (kind, arg) = header.split_once(' ').unwrap_or((header.as_str(), ""));
    match kind {
        "s" => {
            let length: usize = arg.parse().ok()?;
            let mut data = vec![0u8; length + 1];
            input.read_exact(&mut data).ok()?;
            data.pop();
            String::from_utf8(data).ok().map(Value::Str)
        }
        "i" => arg.parse().ok().map(Value::Int),
        "b" => Some(Value::Bool(arg == "1")),
        "n" => Some(Value::Null),
        "l" => {
            let count: usize = arg.parse().ok()?;
            let mut items = Vec::with_capacity(count);
            for _ in 0..count {
                match read_value(input)? {
                    Value::Str(s) => items.push(s),
                    _ => return None,
                }
            }
            Some(Value::List(items))
        }
        _ => None,
    }
}

fn write_value(out: &mut Vec<u8>, value: &Value) {
    match value {
        Value::Str(s) => {
            out.extend_from_slice(format!("s {}\n", s.len()).as_bytes());
            out.extend_from_slice(s.as_bytes());
            out.push(b'\n');
        }
        Value::Int(n) => out.extend_from_slice(format!("i {}\n", n).as_bytes()),
        Value::Bool(b) => out.extend_from_slice(if *b { b"b 1\n" } else { b"b 0\n" }),
        Value::Null => out.extend_from_slice(b"n\n"),
        Value::Void => out.extend_from_slice(b"v\n"),
        Value::List(items) => {
            out.extend_from_slice(format!("l {}\n", items.len()).as_bytes());
            for item in items {
                write_value(out, &Value::Str(item.clone()));
            }
        }
    }
}

pub fn str_arg(args: &[Value], i: usize) -> Result<&str, String> {
    match args.get(i) {
        Some(Value::Str(s)) => Ok(s),
        _ => Err(format!("argument {} is not a string", i)),
    }
}

pub fn list_arg(args: &[Value], i: usize) -> Result<&[String], String> {
    match args.get(i) {
        Some(Value::List(items)) => Ok(items),
        _ => Err(format!("argument {} is not a list", i)),
    }
}

/// Serves calls until `end`. A panic in the code under test becomes an `err`
/// record for that call. Returns the process exit status.
pub fn serve(dispatch: impl Fn(&str, &[Value]) -> Reply) -> i32 {
    let stdin = io::stdin();
    let mut input = stdin.lock();
    let mut output = io::stdout();
    if read_line(&mut input).as_deref() != Some("oracle-wire/1") {
        return 2;
    }
    std::panic::set_hook(Box::new(|_| {}));
    loop {
        let header = match read_line(&mut input) {
            Some(h) => h,
            None => return 2,
        };
        if header == "end" {
            return 0;
        }
        let parts: Vec<&str> = header.split(' ').collect();
        if parts.len() != 3 || parts[0] != "call" {
            return 2;
        }
        let argc: usize = match parts[2].parse() {
            Ok(n) => n,
            Err(_) => return 2,
        };
        let mut args = Vec::with_capacity(argc);
        for _ in 0..argc {
            match read_value(&mut input) {
                Some(v) => args.push(v),
                None => return 2,
            }
        }
        let op = parts[1];
        let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| dispatch(op, &args)))
            .unwrap_or_else(|panic| {
                let text = panic
                    .downcast_ref::<String>()
                    .cloned()
                    .or_else(|| panic.downcast_ref::<&str>().map(|s| s.to_string()))
                    .unwrap_or_else(|| "panic".to_string());
                Err(format!("panic: {}", text))
            });
        let mut reply = RECORD.to_vec();
        match outcome {
            Ok(value) => {
                reply.extend_from_slice(b"ok\n");
                write_value(&mut reply, &value);
            }
            Err(message) => {
                reply.extend_from_slice(format!("err {}\n", message.len()).as_bytes());
                reply.extend_from_slice(message.as_bytes());
                reply.push(b'\n');
            }
        }
        if output.write_all(&reply).and_then(|_| output.flush()).is_err() {
            return 2;
        }
    }
}
