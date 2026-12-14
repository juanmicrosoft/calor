//! RFC-4180-style CSV row encoding. A field needs quoting when it contains a
//! comma, a double quote, CR or LF; quoted fields double their internal quotes.

/// Whether `field` must be quoted when serialized.
pub fn needs_quoting(field: &str) -> bool {
    field.contains([',', '"', '\r', '\n'])
}

/// Serializes one field: quoted, with internal quotes doubled, when it needs
/// quoting; verbatim otherwise.
pub fn escape_field(field: &str) -> String {
    if !needs_quoting(field) {
        return field.to_string();
    }
    format!("\"{}\"", field.replace('"', "\"\""))
}

/// Serializes a row: each field escaped, joined with commas.
pub fn join_row(fields: &[String]) -> String {
    let mut out = String::new();
    for (i, field) in fields.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        out.push_str(&escape_field(field));
    }
    out
}

/// Parses one well-formed serialized row back into its fields.
pub fn split_row(line: &str) -> Vec<String> {
    let mut fields = Vec::new();
    let mut current = String::new();
    let mut in_quotes = false;
    let mut chars = line.chars().peekable();
    while let Some(c) = chars.next() {
        if in_quotes {
            if c == '"' {
                if chars.peek() == Some(&'"') {
                    current.push('"');
                    chars.next();
                } else {
                    in_quotes = false;
                }
            } else {
                current.push(c);
            }
        } else if c == ',' {
            fields.push(std::mem::take(&mut current));
        } else if c == '"' && current.is_empty() {
            in_quotes = true;
        } else {
            current.push(c);
        }
    }
    fields.push(current);
    fields
}
