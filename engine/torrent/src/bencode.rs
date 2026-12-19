use std::io::{self, ErrorKind::InvalidData};

// Only small KRPC and extension headers pass through this decoder. The binary
// payload of ut_metadata follows the dictionary and is never decoded here.
#[derive(Debug)]
pub enum Value<'a> {
    Bytes(&'a [u8]),
    Int(i64),
    List(Vec<Self>),
    Dict(Vec<(&'a [u8], Self)>),
}

impl<'a> Value<'a> {
    pub fn field(&self, key: &[u8]) -> Option<&Self> {
        match self {
            Self::Dict(entries) => entries.iter().find(|(k, _)| *k == key).map(|(_, v)| v),
            _ => None,
        }
    }

    pub fn bytes(&self) -> Option<&'a [u8]> {
        match self {
            Self::Bytes(b) => Some(b),
            _ => None,
        }
    }

    pub fn number(&self, key: &[u8]) -> Option<usize> {
        match self.field(key)? {
            Self::Int(n) => (*n).try_into().ok(),
            _ => None,
        }
    }
}

fn digits(input: &mut &[u8], end: u8) -> Option<i64> {
    let n = input.iter().take(21).position(|&b| b == end)?;
    let value = std::str::from_utf8(&input[..n]).ok()?.parse().ok()?;
    *input = &input[n + 1..];
    Some(value)
}

pub(crate) fn parse<'a>(input: &mut &'a [u8], depth: usize, left: &mut usize) -> Option<Value<'a>> {
    *left = left.checked_sub(1)?;
    if depth > 12 {
        return None;
    }
    let kind = *input.first()?;
    if kind.is_ascii_digit() {
        let n = usize::try_from(digits(input, b':')?).ok()?;
        let (s, rest) = input.split_at_checked(n)?;
        *input = rest;
        return Some(Value::Bytes(s));
    }
    *input = &input[1..];
    match kind {
        b'i' => Some(Value::Int(digits(input, b'e')?)),
        b'l' => {
            let mut list = Vec::new();
            while *input.first()? != b'e' {
                list.push(parse(input, depth + 1, left)?);
            }
            *input = &input[1..];
            Some(Value::List(list))
        }
        b'd' => {
            let mut entries = Vec::new();
            while *input.first()? != b'e' {
                let key = parse(input, depth + 1, left)?.bytes()?;
                entries.push((key, parse(input, depth + 1, left)?));
            }
            *input = &input[1..];
            Some(Value::Dict(entries))
        }
        _ => None,
    }
}

pub fn header<'a>(input: &mut &'a [u8]) -> io::Result<Value<'a>> {
    parse(input, 0, &mut 2048).ok_or_else(|| InvalidData.into())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn header_preserves_binary_tail_and_rejects_bad_lengths() {
        let mut input = &b"d5:piecei2ee\0\xff"[..];
        assert_eq!(header(&mut input).unwrap().number(b"piece"), Some(2));
        assert_eq!(input, b"\0\xff");
        for raw in [
            &b"99999999999999999999999:x"[..],
            b"d1:xi3e",
            b"llllllllllllllllllle",
            b"i-e",
        ] {
            assert!(header(&mut &raw[..]).is_err());
        }
    }
}
