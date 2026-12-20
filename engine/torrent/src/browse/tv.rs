use super::*;
use std::collections::{HashMap, HashSet};

fn count(r: &Value, field: &str, max: usize) -> Result<usize, ()> {
    let n = r[field].as_u64().ok_or(())?;
    if n > max as u64 {
        return Err(());
    }
    Ok(n as usize)
}

// Existing slots are retained when a preferred source arrives after the release feed.
fn page(r: &Value, items: &[Item]) -> Result<Value, ()> {
    let existing = count(r, "existing", items.len())?;
    let end = existing + count(r, "primary", items.len() - existing)?;
    let mut seen: HashSet<String> = Deserialize::deserialize(&r["seen"]).map_err(|_| ())?;
    let mut preferred: HashSet<usize> =
        Deserialize::deserialize(&r["preferred"]).map_err(|_| ())?;
    if preferred.iter().any(|&i| i >= existing) {
        return Err(());
    }
    let mut slots = HashMap::new();
    let mut indices: Vec<_> = (0..existing).collect();
    for (i, row) in items[..existing].iter().enumerate() {
        for key in row.keys() {
            slots.insert(key, i);
        }
        seen.insert(row.id.clone());
    }
    let mut changed = false;
    let mut consumed = 0;
    let mut left = if r["last"] == true { items.len() } else { 7 };
    for (i, row) in items.iter().enumerate().skip(existing) {
        if i >= end {
            if left == 0 {
                break;
            }
            consumed += 1;
        }
        if !seen.insert(row.id.clone()) {
            continue;
        }
        let keys = row.keys();
        let slot = keys
            .iter()
            .find_map(|k| slots.get(k).copied())
            .unwrap_or(indices.len());
        for key in keys {
            slots.entry(key).or_insert(slot);
        }
        if slot == indices.len() {
            indices.push(i);
            if i >= end {
                left -= 1;
            }
        }
        if i < end && preferred.insert(slot) {
            indices[slot] = i;
            changed = true;
        }
    }
    let mut preferred = preferred.into_iter().collect::<Vec<_>>();
    preferred.sort_unstable();
    Ok(json!({"indices":indices,"preferred":preferred,"consumed":consumed,"changed":changed}))
}

pub(super) fn handle(op: &str, r: &Value) -> Result<Value, ()> {
    let items = items(r)?;
    if op == "tvPage" {
        return page(r, &items);
    }

    let mut indices: Vec<_> = (0..items.len()).collect();
    if op == "tvUnique" {
        pages::unique(&mut indices, &items);
        return Ok(json!({"indices":indices}));
    }
    let term = r["query"].as_str().ok_or(())?;
    if op == "tvFeed" {
        if !term.is_empty() {
            let name = normalized(term);
            let year = r["year"].as_i64().ok_or(())?;
            indices.retain(|&i| {
                !name.is_empty()
                    && (year == 0 || i64::from(items[i].year) == year)
                    && normalized(&items[i].title).contains(&name)
            });
        }
    } else {
        let primary = count(r, "primary", items.len())?;
        let query = fold(term);
        indices[primary..]
            .sort_by_cached_key(|&i| (fold(&items[i].title) != query, items[i].series));
        pages::unique(&mut indices, &items);
    }
    Ok(json!({"indices":indices}))
}
