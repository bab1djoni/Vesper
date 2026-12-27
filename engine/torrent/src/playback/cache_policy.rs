use std::cmp::Reverse;

pub(crate) const MIB: u64 = 1 << 20;
pub(crate) const MAX_CACHE: u64 = 1536 * MIB;
pub(crate) const AHEAD_MS: u64 = 300_000;
pub(crate) const HISTORY_MS: u64 = 900_000;

pub(crate) const HLS_LIMIT: u64 = 16 << 30;

pub(crate) fn check_range(
    value: &str,
    start: u64,
    end: u64,
    length: u64,
) -> Result<u64, &'static str> {
    let (span, total) = value
        .strip_prefix("bytes ")
        .and_then(|v| v.split_once('/'))
        .ok_or("range")?;
    let total = total.parse::<u64>().map_err(|_| "range")?;
    if end < start
        || total > i64::MAX as u64
        || total <= start
        || length != 0 && length != total
        || span != format!("{start}-{}", end.min(total - 1))
    {
        return Err("range");
    }
    Ok(total)
}

// Weak ETags cannot be used with If-Match. Reject a changed validator
// even when an origin ignores the precondition and serves another 206.
pub(crate) fn same_entity(expected: Option<&str>, received: Option<&str>) -> bool {
    match (expected, received) {
        (Some(old), Some(new)) => old == new,
        _ => true,
    }
}

// Players probe the header and may seek straight to the MP4 index at EOF.
// Split both from the large sequential blocks. All reads, including prefetch,
// must agree on the same boundaries once the initial 206 reveals the length.
pub(crate) fn block(offset: u64, length: u64) -> (u64, u64) {
    const PROBE: u64 = 64 << 10;
    const FIRST: u64 = 256 << 10;
    const TAIL: u64 = 128 << 10;
    const CHUNK: u64 = 2 * MIB;
    if length == 0 {
        return (0, PROBE - 1);
    }
    if offset < PROBE {
        return (0, PROBE.min(length) - 1);
    }
    if offset < FIRST {
        return (PROBE, FIRST.min(length) - 1);
    }
    let body_end = if length > FIRST + TAIL {
        length - TAIL
    } else {
        length
    };
    if offset >= body_end {
        return (body_end, length - 1);
    }
    let start = offset - (offset - FIRST) % CHUNK;
    (start, start.saturating_add(CHUNK).min(body_end) - 1)
}

// Logical addresses never wrap. Only the file position is modulo capacity.
// Skip the remainder when a whole block won't fit; evict across the gap too.
pub(crate) fn slot(cursor: u64, capacity: u64, size: u64) -> Option<(u64, u64)> {
    if size == 0 || size > capacity {
        return None;
    }
    let left = capacity - cursor % capacity;
    let start = cursor.checked_add(if size > left { left } else { 0 })?;
    Some((start, start.checked_add(size)?.saturating_sub(capacity)))
}

#[derive(serde::Deserialize)]
pub(crate) struct Variant {
    pub width: u32,
    pub height: u32,
    pub bandwidth: u64,
    pub compatible: bool,
}

pub(crate) fn variant_order(variants: &[Variant], preferred: u32) -> Vec<usize> {
    let mut choices: Vec<_> = (0..variants.len())
        .filter(|&i| {
            let v = &variants[i];
            v.compatible && (preferred == 0 || v.height == preferred)
        })
        .collect();
    choices.sort_by_key(|&i| {
        let v = &variants[i];
        Reverse((u64::from(v.width) * u64::from(v.height), v.bandwidth))
    });
    choices
}
