// SPDX-License-Identifier: GPL-3.0-or-later
//! RFC 8785 (JCS) canonical JSON for BitBook's signed-JSON subset (SPEC §2.4): integers only, within
//! ±(2^53 − 1), no duplicate keys. Also a strict parser (for the JCS vectors) and a pretty printer
//! (for the human-readable vector index files).

use std::fmt::Write as _;

/// The largest integer that JCS (ECMAScript numbers) represents exactly.
pub const MAX_SAFE_INTEGER: i64 = (1 << 53) - 1;

/// A JSON value in BitBook's subset. Objects keep insertion order; [`canonical`] sorts them.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Value {
    /// `null`
    Null,
    /// `true` or `false`
    Bool(bool),
    /// An integer within ±[`MAX_SAFE_INTEGER`]
    Int(i64),
    /// A string
    Str(String),
    /// An array
    Arr(Vec<Value>),
    /// An object, in insertion order
    Obj(Vec<(String, Value)>),
}

impl Value {
    /// Builds an object from `(key, value)` pairs, keeping their order.
    pub fn obj(members: Vec<(&str, Value)>) -> Self {
        Value::Obj(
            members
                .into_iter()
                .map(|(k, v)| (k.to_owned(), v))
                .collect(),
        )
    }

    /// A copy of this object without `key`.
    pub fn without(&self, key: &str) -> Value {
        match self {
            Value::Obj(m) => Value::Obj(m.iter().filter(|(k, _)| k != key).cloned().collect()),
            other => other.clone(),
        }
    }

    /// This object with `key` appended (or replaced).
    pub fn with(&self, key: &str, value: Value) -> Value {
        let Value::Obj(mut m) = self.without(key) else {
            panic!("with() on a non-object")
        };
        m.push((key.to_owned(), value));
        Value::Obj(m)
    }
}

/// A string value.
pub fn s(text: impl Into<String>) -> Value {
    Value::Str(text.into())
}

/// An integer value; panics outside the JCS-safe range.
pub fn int(n: i64) -> Value {
    assert!(
        n.abs() <= MAX_SAFE_INTEGER,
        "integer {n} is outside ±(2^53 − 1)"
    );
    Value::Int(n)
}

/// An array of strings.
pub fn strs(items: &[&str]) -> Value {
    Value::Arr(items.iter().map(|x| s(*x)).collect())
}

/// The RFC 8785 canonical form: members sorted by UTF-16 code units, no whitespace.
pub fn canonical(v: &Value) -> String {
    let mut out = String::new();
    write_canonical(v, &mut out);
    out
}

fn write_canonical(v: &Value, out: &mut String) {
    match v {
        Value::Null => out.push_str("null"),
        Value::Bool(b) => out.push_str(if *b { "true" } else { "false" }),
        Value::Int(n) => write!(out, "{n}").expect("write to String"),
        Value::Str(text) => escape(text, out),
        Value::Arr(items) => {
            out.push('[');
            for (i, item) in items.iter().enumerate() {
                if i > 0 {
                    out.push(',');
                }
                write_canonical(item, out);
            }
            out.push(']');
        }
        Value::Obj(members) => {
            let mut sorted: Vec<&(String, Value)> = members.iter().collect();
            sorted.sort_by(|a, b| a.0.encode_utf16().cmp(b.0.encode_utf16()));
            for pair in sorted.windows(2) {
                assert!(pair[0].0 != pair[1].0, "duplicate key {:?}", pair[0].0);
            }
            out.push('{');
            for (i, (k, val)) in sorted.iter().enumerate() {
                if i > 0 {
                    out.push(',');
                }
                escape(k, out);
                out.push(':');
                write_canonical(val, out);
            }
            out.push('}');
        }
    }
}

/// ECMAScript `JSON.stringify` string escaping, as RFC 8785 §3.2.2.2 requires.
fn escape(text: &str, out: &mut String) {
    out.push('"');
    for c in text.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\u{08}' => out.push_str("\\b"),
            '\t' => out.push_str("\\t"),
            '\n' => out.push_str("\\n"),
            '\u{0c}' => out.push_str("\\f"),
            '\r' => out.push_str("\\r"),
            c if u32::from(c) < 0x20 => {
                write!(out, "\\u{:04x}", u32::from(c)).expect("write to String");
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

/// Indented JSON in insertion order, for the vector index files (not a signed format).
pub fn pretty(v: &Value) -> String {
    let mut out = String::new();
    write_pretty(v, 0, &mut out);
    out.push('\n');
    out
}

fn write_pretty(v: &Value, depth: usize, out: &mut String) {
    let pad = |d: usize, out: &mut String| out.push_str(&"  ".repeat(d));
    match v {
        Value::Arr(items) if !items.is_empty() => {
            if items
                .iter()
                .all(|x| !matches!(x, Value::Arr(_) | Value::Obj(_)))
            {
                write_canonical(v, out);
                return;
            }
            out.push_str("[\n");
            for (i, item) in items.iter().enumerate() {
                pad(depth + 1, out);
                write_pretty(item, depth + 1, out);
                out.push_str(if i + 1 < items.len() { ",\n" } else { "\n" });
            }
            pad(depth, out);
            out.push(']');
        }
        Value::Obj(members) if !members.is_empty() => {
            out.push_str("{\n");
            for (i, (k, val)) in members.iter().enumerate() {
                pad(depth + 1, out);
                escape(k, out);
                out.push_str(": ");
                write_pretty(val, depth + 1, out);
                out.push_str(if i + 1 < members.len() { ",\n" } else { "\n" });
            }
            pad(depth, out);
            out.push('}');
        }
        other => write_canonical(other, out),
    }
}

/// Strict parser for the subset: rejects floats, exponents, leading zeros, out-of-range integers,
/// duplicate keys, unpaired surrogates and trailing data.
pub fn parse(text: &str) -> Result<Value, String> {
    let mut p = Parser {
        b: text.as_bytes(),
        i: 0,
    };
    let v = p.value()?;
    p.ws();
    if p.i != p.b.len() {
        return Err(format!("trailing data at byte {}", p.i));
    }
    Ok(v)
}

struct Parser<'a> {
    b: &'a [u8],
    i: usize,
}

impl Parser<'_> {
    fn ws(&mut self) {
        while self.i < self.b.len() && matches!(self.b[self.i], b' ' | b'\t' | b'\n' | b'\r') {
            self.i += 1;
        }
    }

    fn peek(&self) -> Option<u8> {
        self.b.get(self.i).copied()
    }

    fn expect(&mut self, lit: &str) -> Result<(), String> {
        if self.b[self.i..].starts_with(lit.as_bytes()) {
            self.i += lit.len();
            Ok(())
        } else {
            Err(format!("expected {lit} at byte {}", self.i))
        }
    }

    fn value(&mut self) -> Result<Value, String> {
        self.ws();
        match self.peek() {
            Some(b'{') => self.object(),
            Some(b'[') => self.array(),
            Some(b'"') => Ok(Value::Str(self.string()?)),
            Some(b't') => self.expect("true").map(|()| Value::Bool(true)),
            Some(b'f') => self.expect("false").map(|()| Value::Bool(false)),
            Some(b'n') => self.expect("null").map(|()| Value::Null),
            Some(b'-' | b'0'..=b'9') => self.number(),
            _ => Err(format!("unexpected input at byte {}", self.i)),
        }
    }

    fn object(&mut self) -> Result<Value, String> {
        self.i += 1;
        let mut members: Vec<(String, Value)> = Vec::new();
        self.ws();
        if self.peek() == Some(b'}') {
            self.i += 1;
            return Ok(Value::Obj(members));
        }
        loop {
            self.ws();
            if self.peek() != Some(b'"') {
                return Err(format!("expected a key at byte {}", self.i));
            }
            let key = self.string()?;
            if members.iter().any(|(k, _)| *k == key) {
                return Err(format!("duplicate key {key:?}"));
            }
            self.ws();
            self.expect(":")?;
            let val = self.value()?;
            members.push((key, val));
            self.ws();
            match self.peek() {
                Some(b',') => self.i += 1,
                Some(b'}') => {
                    self.i += 1;
                    return Ok(Value::Obj(members));
                }
                _ => return Err(format!("expected , or }} at byte {}", self.i)),
            }
        }
    }

    fn array(&mut self) -> Result<Value, String> {
        self.i += 1;
        let mut items = Vec::new();
        self.ws();
        if self.peek() == Some(b']') {
            self.i += 1;
            return Ok(Value::Arr(items));
        }
        loop {
            items.push(self.value()?);
            self.ws();
            match self.peek() {
                Some(b',') => self.i += 1,
                Some(b']') => {
                    self.i += 1;
                    return Ok(Value::Arr(items));
                }
                _ => return Err(format!("expected , or ] at byte {}", self.i)),
            }
        }
    }

    fn number(&mut self) -> Result<Value, String> {
        let start = self.i;
        if self.peek() == Some(b'-') {
            self.i += 1;
        }
        let digits = self.i;
        while matches!(self.peek(), Some(b'0'..=b'9')) {
            self.i += 1;
        }
        if self.i == digits {
            return Err(format!("bad number at byte {start}"));
        }
        if self.b[digits] == b'0' && self.i - digits > 1 {
            return Err(format!("leading zero at byte {start}"));
        }
        if matches!(self.peek(), Some(b'.' | b'e' | b'E')) {
            return Err(format!("non-integer number at byte {start}"));
        }
        let text = std::str::from_utf8(&self.b[start..self.i]).expect("ASCII digits");
        let n: i64 = text
            .parse()
            .map_err(|_| format!("integer out of range at byte {start}"))?;
        if n.abs() > MAX_SAFE_INTEGER {
            return Err(format!("integer outside ±(2^53 − 1) at byte {start}"));
        }
        Ok(Value::Int(n))
    }

    fn hex4(&mut self) -> Result<u32, String> {
        let h = self
            .b
            .get(self.i..self.i + 4)
            .ok_or("truncated \\u escape")?;
        let h = std::str::from_utf8(h).map_err(|_| "bad \\u escape")?;
        let v =
            u32::from_str_radix(h, 16).map_err(|_| format!("bad \\u escape at byte {}", self.i))?;
        self.i += 4;
        Ok(v)
    }

    fn string(&mut self) -> Result<String, String> {
        self.i += 1;
        let mut out = String::new();
        loop {
            let c = self.peek().ok_or("unterminated string")?;
            match c {
                b'"' => {
                    self.i += 1;
                    return Ok(out);
                }
                b'\\' => {
                    self.i += 1;
                    let e = self.peek().ok_or("truncated escape")?;
                    self.i += 1;
                    match e {
                        b'"' => out.push('"'),
                        b'\\' => out.push('\\'),
                        b'/' => out.push('/'),
                        b'b' => out.push('\u{08}'),
                        b'f' => out.push('\u{0c}'),
                        b'n' => out.push('\n'),
                        b'r' => out.push('\r'),
                        b't' => out.push('\t'),
                        b'u' => {
                            let hi = self.hex4()?;
                            let cp = if (0xD800..0xDC00).contains(&hi) {
                                self.expect("\\u")?;
                                let lo = self.hex4()?;
                                if !(0xDC00..0xE000).contains(&lo) {
                                    return Err("unpaired surrogate".into());
                                }
                                0x10000 + ((hi - 0xD800) << 10) + (lo - 0xDC00)
                            } else if (0xDC00..0xE000).contains(&hi) {
                                return Err("unpaired surrogate".into());
                            } else {
                                hi
                            };
                            out.push(char::from_u32(cp).ok_or("bad code point")?);
                        }
                        _ => return Err(format!("bad escape at byte {}", self.i - 1)),
                    }
                }
                0x00..=0x1f => return Err(format!("raw control character at byte {}", self.i)),
                _ => {
                    // Copy one whole UTF-8 character.
                    let rest =
                        std::str::from_utf8(&self.b[self.i..]).map_err(|_| "invalid UTF-8")?;
                    let ch = rest.chars().next().expect("non-empty");
                    out.push(ch);
                    self.i += ch.len_utf8();
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sorts_by_utf16_code_units_not_code_points() {
        // U+FFFD is one unit (0xFFFD); U+1F600 is the surrogate pair 0xD83D 0xDE00, which sorts first.
        let v = Value::obj(vec![
            ("\u{FFFD}", int(1)),
            ("\u{1F600}", int(2)),
            ("a", int(3)),
        ]);
        assert_eq!(canonical(&v), "{\"a\":3,\"\u{1F600}\":2,\"\u{FFFD}\":1}");
    }

    #[test]
    fn escapes_like_ecmascript() {
        assert_eq!(
            canonical(&s("a\"b\\c\u{01}\n\u{7f}é")),
            "\"a\\\"b\\\\c\\u0001\\n\u{7f}é\""
        );
    }

    #[test]
    fn parser_round_trips_and_rejects() {
        let v =
            parse(" { \"b\" : [ 1 , -0 , true ] , \"a\" : \"\\u00e9\\ud83d\\ude00\" } ").unwrap();
        assert_eq!(canonical(&v), "{\"a\":\"é\u{1F600}\",\"b\":[1,0,true]}");
        for bad in [
            "1.5",
            "1e3",
            "01",
            "{\"a\":1,\"a\":2}",
            "9007199254740992",
            "\"\\ud800\"",
            "[1,]",
        ] {
            assert!(parse(bad).is_err(), "{bad} should be rejected");
        }
    }
}
