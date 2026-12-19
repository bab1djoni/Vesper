use super::*;
use std::collections::{HashMap, HashSet};

fn key(item: &Item) -> String {
    let name = normalized(&item.title);
    if item.year <= 0 || name.is_empty() {
        format!("id:{}", item.id)
    } else {
        format!("{}:{}:{name}", item.series, item.year)
    }
}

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
        slots.insert(key(row), i);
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
        let slot = *slots.entry(key(row)).or_insert(indices.len());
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
        let mut ids = HashSet::new();
        indices.retain(|&i| ids.insert(&items[i].id));
        return Ok(json!({"indices":indices}));
    }
    let term = r["query"].as_str().ok_or(())?;
    if op == "tvFeed" {
        static YEAR: LazyLock<Regex> =
            LazyLock::new(|| Regex::new(r"(?:^|\s|\()((?:19|20)[0-9]{2})\)?$").unwrap());
        if !term.is_empty() {
            let raw = term.trim();
            let (name, year) = YEAR
                .captures(raw)
                .and_then(|m| {
                    let start = m.get(0)?.start();
                    (start > 0).then(|| (&raw[..start], m[1].parse::<i32>().unwrap_or_default()))
                })
                .unwrap_or((raw, 0));
            let name = normalized(name);
            indices.retain(|&i| {
                !name.is_empty()
                    && (year == 0 || items[i].year == year)
                    && normalized(&items[i].title).contains(&name)
            });
        }
    } else {
        let primary = count(r, "primary", items.len())?;
        let query = fold(term);
        indices[primary..]
            .sort_by_cached_key(|&i| (fold(&items[i].title) != query, items[i].series));
        let mut ids = HashSet::new();
        let mut keys = HashSet::new();
        indices.retain(|&i| ids.insert(&items[i].id) && keys.insert(key(&items[i])));
    }
    Ok(json!({"indices":indices}))
}
