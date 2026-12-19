use super::*;
use std::collections::{HashMap, HashSet};

fn title_key(row: &Item) -> String {
    format!("{}:{}:{}", row.series, row.year, normalized(&row.title))
}

fn unique(indices: &mut Vec<usize>, rows: &[Item]) {
    let mut ids = HashSet::new();
    let mut titles = HashSet::new();
    let mut liberty = HashSet::new();
    let mut shiki = HashSet::new();
    indices.retain(|&i| {
        let row = &rows[i];
        let name = title_key(row);
        let season = (row.series, row.year, row.shiki);
        if row.id.trim().is_empty()
            || row.title.trim().is_empty()
            || ids.contains(&row.id)
            || titles.contains(&name)
            || row.anime
                && (row.liberty > 0 && liberty.contains(&row.liberty)
                    || row.shiki > 0 && shiki.contains(&season))
        {
            return false;
        }
        ids.insert(&row.id);
        titles.insert(name);
        if row.anime && row.shiki > 0 {
            shiki.insert(season);
        }
        if row.anime && row.liberty > 0 {
            liberty.insert(row.liberty);
        }
        true
    });
}

fn quality(item: &Item, query: &str) -> u8 {
    [&item.title, &item.original]
        .map(|s| {
            let value = normalized(s);
            if query.is_empty() || value == query {
                0
            } else if value.starts_with(query) {
                1
            } else if value.contains(query) {
                2
            } else {
                3
            }
        })
        .into_iter()
        .min()
        .unwrap_or_default()
}

#[derive(Deserialize)]
struct Source {
    name: String,
    ok: bool,
    more: bool,
    count: usize,
}

// Sources may finish in any order. Their names define precedence and whether
// a missing response means "retry" or "end of catalog".
pub(super) fn page(r: &Value) -> Result<Value, ()> {
    let section = r["section"].as_str().ok_or(())?;
    let first = r["page"].as_u64().filter(|&n| n > 0).ok_or(())? == 1;
    let sources = Vec::<Source>::deserialize(&r["sources"]).map_err(|_| ())?;
    let rows = items(r)?;
    let filter = Filter::deserialize(&r["filter"]).map_err(|_| ())?;
    let mut map = HashMap::new();
    let mut offset = 0;
    for s in &sources {
        if s.count > rows.len() - offset || map.insert(s.name.as_str(), (s, offset)).is_some() {
            return Err(());
        }
        offset += s.count;
    }
    if offset != rows.len() {
        return Err(());
    }
    let order: &[&str] = match section {
        "movies" | "series" => &["feed", "zona"],
        "home" => &["feedMovies", "feedSeries", "movies", "anime", "series"],
        "anime" => &["series", "movies"],
        "anime-movies" | "anime-series" => &["anime"],
        "search" => &["liberty", "zona", "feed", "shiki", "rutube"],
        _ => return Err(()),
    };
    if map.len() != order.len() || !order.iter().all(|n| map.contains_key(n)) {
        return Err(());
    }
    let ok = |name: &str| map[name].0.ok;
    let more = |name: &str| map[name].0.more;
    let empty = |name: &str| map[name].0.count == 0;
    let (all_ok, more) = match section {
        "movies" | "series" => (ok("zona") && (ok("feed") || !empty("zona")), more("zona")),
        "home" => (
            ok("movies")
                && ok("series")
                && ok("anime")
                && (ok("feedMovies") && ok("feedSeries") || !rows.is_empty()),
            more("movies") || more("series") || more("anime"),
        ),
        "search" => (
            ok("feed")
                && if first {
                    ok("zona") && ok("liberty")
                } else {
                    ok("shiki")
                },
            more("zona")
                || more("liberty")
                || more("feed")
                || more("shiki")
                || first && !ok("shiki"),
        ),
        _ => (sources.iter().all(|s| s.ok), sources.iter().any(|s| s.more)),
    };
    let mut priority = vec![0; rows.len()];
    let mut indices = Vec::new();
    for (rank, name) in order.iter().enumerate() {
        let (source, start) = map[name];
        priority[start..start + source.count].fill(rank);
        indices.extend(start..start + source.count);
    }
    if section == "search" {
        let text = normalized(r["query"].as_str().ok_or(())?);
        let year = r["year"].as_i64().ok_or(())?;
        // Only Zona and Rutube return unverified title matches. Anime sources
        // can match alternate titles absent from the localized card.
        indices.retain(|&i| {
            let item = &rows[i];
            !matches!(order[priority[i]], "zona" | "rutube")
                || item.poster && (year == 0 || i64::from(item.year) == year) && {
                    let haystack = normalized(&format!("{} {}", item.title, item.original));
                    text.split_whitespace().all(|word| haystack.contains(word))
                }
        });
        indices.sort_by_key(|&i| (priority[i], !rows[i].backdrop, !rows[i].poster));
        unique(&mut indices, &rows);
        indices.sort_by_cached_key(|&i| (quality(&rows[i], &text), priority[i], i));
    } else if order.len() > 1 {
        unique(&mut indices, &rows);
    }
    // Sort only after pages have accumulated in the client.
    indices.retain(|&i| filter.matches(&rows[i], false));
    Ok(json!({"indices":indices,"hasMore":more || !all_ok,"allOk":all_ok}))
}

pub(super) fn feed(r: &Value) -> Result<Value, ()> {
    let rows = items(r)?;
    let query = normalized(r["query"].as_str().ok_or(())?);
    let year = r["year"].as_i64().ok_or(())?;
    let page = r["page"].as_u64().filter(|p| *p > 0).ok_or(())?;
    let primary = r["primary"]
        .as_u64()
        .filter(|&n| n <= rows.len() as u64)
        .ok_or(())? as usize;
    let mut indices: Vec<_> = (0..rows.len())
        .filter(|&i| {
            let row = &rows[i];
            let name = normalized(&row.title);
            (year == 0 || year == i64::from(row.year))
                && query.split_whitespace().all(|w| name.contains(w))
        })
        .collect();
    let split = indices.partition_point(|&i| i < primary);
    let newest = |&i: &usize| std::cmp::Reverse(rows[i].fresh_ticks);
    indices[..split].sort_by_key(newest);
    let mut ids = HashSet::new();
    let mut titles = HashSet::new();
    indices.retain(|&i| ids.insert(&rows[i].id) && titles.insert(title_key(&rows[i])));
    let extra = indices.len() < 3 && year == 0;
    indices.sort_by_key(newest);
    let start = ((page - 1).min(indices.len() as u64) as usize * 10).min(indices.len());
    let end = (start + 10).min(indices.len());
    Ok(json!({"indices":&indices[start..end],"hasMore":end<indices.len(),"extra":extra}))
}
