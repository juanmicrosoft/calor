//! Append-only key=value journal over a text file. Keys contain neither '='
//! nor newlines; values may contain '=' (the separator is the first '=' on a
//! line). The last occurrence of a key is its current value.

use std::fs::OpenOptions;
use std::io::{self, Write};

/// Appends `key=value\n` to the journal, creating the file if needed.
pub fn set(path: &str, key: &str, value: &str) -> io::Result<()> {
    let mut file = OpenOptions::new().create(true).append(true).open(path)?;
    file.write_all(format!("{key}={value}\n").as_bytes())
}
