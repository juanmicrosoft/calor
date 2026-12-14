//! Append-only key=value journal over a text file. Keys contain neither '='
//! nor newlines; values may contain '=' (the separator is the first '=' on a
//! line). The last occurrence of a key is its current value.

use std::fs::{self, OpenOptions};
use std::io::{self, ErrorKind, Write};

/// Appends `key=value\n` to the journal, creating the file if needed.
pub fn set(path: &str, key: &str, value: &str) -> io::Result<()> {
    let mut file = OpenOptions::new().create(true).append(true).open(path)?;
    file.write_all(format!("{key}={value}\n").as_bytes())
}

fn split(line: &str) -> (&str, &str) {
    line.split_once('=').unwrap_or((line, ""))
}

/// The journal's lines, or `None` when the file does not exist.
fn read_lines(path: &str) -> io::Result<Option<String>> {
    match fs::read_to_string(path) {
        Ok(text) => Ok(Some(text)),
        Err(e) if e.kind() == ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e),
    }
}

/// The current value of `key`, or the empty string when absent.
pub fn get(path: &str, key: &str) -> io::Result<String> {
    let Some(text) = read_lines(path)? else {
        return Ok(String::new());
    };
    let mut found = "";
    for line in text.lines() {
        let (k, v) = split(line);
        if k == key {
            found = v;
        }
    }
    Ok(found.to_string())
}

/// Keys in order of first appearance, each with its last value.
fn current(text: &str) -> Vec<(&str, &str)> {
    let mut entries: Vec<(&str, &str)> = Vec::new();
    for line in text.lines() {
        let (k, v) = split(line);
        match entries.iter_mut().find(|(key, _)| *key == k) {
            Some(entry) => entry.1 = v,
            None => entries.push((k, v)),
        }
    }
    entries
}

/// The number of distinct keys; 0 when the file does not exist.
pub fn count_keys(path: &str) -> io::Result<usize> {
    Ok(read_lines(path)?.map_or(0, |text| current(&text).len()))
}

/// Rewrites the journal with each key once, carrying its current value, in
/// order of first appearance. Does nothing when the file does not exist.
pub fn compact(path: &str) -> io::Result<()> {
    let Some(text) = read_lines(path)? else {
        return Ok(());
    };
    let mut out = String::new();
    for (k, v) in current(&text) {
        out.push_str(&format!("{k}={v}\n"));
    }
    fs::write(path, out)
}
