use crate::bencode::{parse as decode, Value};

#[derive(Debug)]
pub(crate) struct Metadata<'a> {
    pub paths: Vec<String>,
    pub sizes: Vec<i64>,
    pub size: u64,
    pub stride: usize,
    pub hashes: &'a [u8],
}

// Hash the original bytes of "info". Re-encoding a dictionary changes the
// swarm ID if its keys arrived in a different order.
pub(crate) fn public_info(data: &[u8]) -> Result<Option<&[u8]>, ()> {
    let mut input = data.strip_prefix(b"d").ok_or(())?;
    let mut budget = 200_000;
    let mut info = None;
    while !input.starts_with(b"e") {
        let key = decode(&mut input, 1, &mut budget)
            .and_then(|v| v.bytes())
            .ok_or(())?;
        let raw = input;
        let value = decode(&mut input, 1, &mut budget).ok_or(())?;
        if key == b"info" {
            if info.is_some() {
                return Err(());
            }
            let Value::Dict(fields) = value else {
                return Err(());
            };
            if fields
                .iter()
                .any(|(key, value)| *key == b"private" && !matches!(value, Value::Int(0)))
            {
                return Ok(None);
            }
            info = Some(&raw[..raw.len() - input.len()]);
        }
    }
    if input != b"e" || info.is_none() {
        return Err(());
    }
    Ok(info)
}

fn length(value: &Value) -> Option<i64> {
    match value.field(b"length")? {
        Value::Int(n) if *n >= 0 => Some(*n),
        _ => None,
    }
}

// Keep legacy Cyrillic names readable. Candidate selection rejects control
// characters per path without invalidating other files in the torrent.
fn name(bytes: &[u8]) -> std::borrow::Cow<'_, str> {
    match std::str::from_utf8(bytes) {
        Ok(value) => value.into(),
        Err(_) => {
            encoding_rs::WINDOWS_1251
                .decode_without_bom_handling(bytes)
                .0
        }
    }
}

// Sizes and offsets stay 64-bit even on 32-bit TVs. Non-video files, including
// padding, still contribute to the offset of every file that follows.
pub(crate) fn parse(mut input: &[u8]) -> Option<Metadata<'_>> {
    if input.len() > 8 << 20 {
        return None;
    }
    let info = decode(&mut input, 0, &mut 300_000)?;
    if !input.is_empty() {
        return None;
    }
    let stride = info.number(b"piece length")?;
    let hashes = info.field(b"pieces")?.bytes()?;
    if !(16_384..=32 << 20).contains(&stride) || hashes.is_empty() || hashes.len() > 6_000_000 {
        return None;
    }
    let root = info
        .field(b"name.utf-8")
        .and_then(Value::bytes)
        .filter(|s| !s.is_empty())
        .or_else(|| info.field(b"name")?.bytes())
        .unwrap_or_default();
    if root.len() > 4096 {
        return None;
    }
    let root = name(root).into_owned();
    let mut paths = Vec::new();
    let mut sizes = Vec::new();
    match info.field(b"files") {
        Some(Value::List(files)) if !files.is_empty() && files.len() <= 12_000 => {
            if info.field(b"length").is_some() && length(&info)? != 0 {
                return None;
            }
            let mut budget = 8usize << 20;
            for file in files {
                let segments = match file.field(b"path.utf-8") {
                    Some(Value::List(parts)) if !parts.is_empty() => parts,
                    _ => match file.field(b"path")? {
                        Value::List(parts) => parts,
                        _ => return None,
                    },
                };
                if segments.is_empty() {
                    return None;
                }
                let mut path = root.to_owned();
                for segment in segments {
                    let part = name(segment.bytes()?);
                    if part.is_empty() {
                        return None;
                    }
                    if !path.is_empty() {
                        path.push('/')
                    }
                    path.push_str(&part);
                }
                budget = budget.checked_sub(path.len())?;
                paths.push(path);
                sizes.push(length(file)?);
            }
        }
        None => {
            paths.push(root.to_owned());
            sizes.push(length(&info)?);
        }
        _ => return None,
    }
    let size = sizes
        .iter()
        .try_fold(0u64, |sum, &n| sum.checked_add(n as u64))?;
    if size == 0 || size.div_ceil(stride as u64) * 20 != hashes.len() as u64 {
        return None;
    }
    Some(Metadata {
        paths,
        sizes,
        size,
        stride,
        hashes,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn layout_includes_non_video_bytes() {
        let data=b"d5:filesld6:lengthi7e4:pathl1:aeed6:lengthi8e4:pathl5:b.mkveee4:name1:X12:piece lengthi16384e6:pieces20:12345678901234567890e";
        let mut data = data.to_vec();
        let meta = parse(&data).unwrap();
        assert_eq!(meta.size, 15);
        assert_eq!(meta.paths, ["X/a", "X/b.mkv"]);
        assert_eq!(meta.sizes, [7, 8]);
        data.push(0);
        assert!(parse(&data).is_none());
    }
    #[test]
    fn unrelated_legacy_file_keeps_its_offset() {
        for extra in [
            b"\xce\xe1\xeb\xee\xe6\xea\xe0.jpg".as_slice(),
            b"legacy\tcover.jpg",
        ] {
            let mut raw = format!("d5:filesld6:lengthi7e4:pathl{}:", extra.len()).into_bytes();
            raw.extend_from_slice(extra);
            raw.extend_from_slice(b"eed6:lengthi8e4:pathl9:movie.mp4eee4:name4:Film12:piece lengthi16384e6:pieces20:12345678901234567890e");
            let meta = parse(&raw).unwrap();
            assert_eq!(meta.sizes, [7, 8]);
            assert_eq!(meta.paths[1], "Film/movie.mp4");
        }
    }

    #[test]
    fn accepts_large_tv_files() {
        let mut raw =
            b"d6:lengthi4294967297e4:name5:a.mkv12:piece lengthi33554432e6:pieces2580:".to_vec();
        raw.extend([1; 2580]);
        raw.push(b'e');
        assert_eq!(parse(&raw).unwrap().size, 4294967297);
    }

    #[test]
    fn invalid_lengths_are_rejected() {
        for n in ["-1", "0", "16385", "9223372036854775807"] {
            let raw = format!(
                "d6:lengthi{n}e4:name1:X12:piece lengthi16384e6:pieces20:12345678901234567890e"
            );
            assert!(parse(raw.as_bytes()).is_none());
        }
    }
}
