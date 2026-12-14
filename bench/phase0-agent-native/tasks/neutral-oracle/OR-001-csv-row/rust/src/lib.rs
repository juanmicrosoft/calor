//! RFC-4180-style CSV row encoding. A field needs quoting when it contains a
//! comma, a double quote, CR or LF; quoted fields double their internal quotes.

/// Whether `field` must be quoted when serialized.
pub fn needs_quoting(field: &str) -> bool {
    field.contains([',', '"', '\r', '\n'])
}
