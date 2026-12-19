use std::cmp::Reverse;

pub(crate) const MIB: u64 = 1 << 20;
pub(crate) const MAX_CACHE: u64 = 256 * MIB;

// A short initial probe keeps startup cheap. Subsequent ranges are aligned
// relative to the end of the probe, including after an arbitrary seek.
pub(crate) fn block(offset: u64, length: u64) -> (u64, u64) {
    const FIRST: u64 = 256 << 10;
    const CHUNK: u64 = 2 * MIB;
    if offset < FIRST {
        (0, FIRST - 1)
    } else {
        let start = offset - (offset - FIRST) % CHUNK;
        (
            start,
            start.saturating_add(CHUNK).min(length).saturating_sub(1),
        )
    }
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
