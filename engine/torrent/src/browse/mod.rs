//! Offline catalog operations. Input is a single document, never a playback command.
//! Indices address the client's original objects, including any platform-only fields.
use regex::Regex;
use serde::Deserialize;
use serde_json::{json, Value};
use std::io::{self, Read, Write};
use std::sync::LazyLock;

mod anime;
mod pages;
mod tv;
mod zona;

pub(super) const LIMIT: usize = 16 << 20;

pub(super) fn run() -> Result<(), ()> {
    let mut bytes = Vec::new();
    io::stdin()
        .lock()
        .take(LIMIT as u64 + 1)
        .read_to_end(&mut bytes)
        .map_err(|_| ())?;
    let output = reply(&bytes)?;
    io::stdout().lock().write_all(&output).map_err(|_| ())
}

pub(super) fn reply(bytes: &[u8]) -> Result<Vec<u8>, ()> {
    if bytes.len() > LIMIT {
        return Err(());
    }
    let request = serde_json::from_slice(bytes).map_err(|_| ())?;
    let result = dispatch(&request)?;
    let output = serde_json::to_vec(&result).map_err(|_| ())?;
    if output.len() > LIMIT {
        return Err(());
    }
    Ok(output)
}

fn dispatch(request: &Value) -> Result<Value, ()> {
    let op = request["op"].as_str().ok_or(())?;
    match op {
        "version" => Ok(json!({"version":"vesper-browse-v1"})),
        "query" => query(request),
        "page" => pages::page(request),
        "feed" => pages::feed(request),
        "filter" => {
            let items = items(request)?;
            let filter = Filter::deserialize(&request["filter"]).map_err(|_| ())?;
            let tv = request["tv"] == true;
            let mut indices: Vec<_> = (0..items.len())
                .filter(|&i| filter.matches(&items[i], tv))
                .collect();
            match filter.sort {
                1 => indices.sort_by_key(|&i| std::cmp::Reverse(items[i].year)),
                2 => indices.sort_by(|&a, &b| items[b].rating.total_cmp(&items[a].rating)),
                3 => indices.sort_by_cached_key(|&i| {
                    // Android compareToIgnoreCase and .NET OrdinalIgnoreCase place Ё differently.
                    let title = &items[i].title;
                    let key = if tv {
                        title.to_lowercase()
                    } else {
                        title.to_uppercase()
                    };
                    key.encode_utf16().collect::<Vec<_>>()
                }),
                _ => {}
            }
            Ok(json!({"indices":indices}))
        }
        "tvSearch" | "tvUnique" | "tvPage" | "tvFeed" => tv::handle(op, request),
        _ if op.starts_with("zona.") => zona::handle(op, request),
        _ if op.starts_with("anime.") => anime::handle(op, request),
        _ => Err(()),
    }
}

fn fold(value: &str) -> String {
    value.trim().to_lowercase().replace('ё', "е")
}

fn normalized(value: &str) -> String {
    static BREAK: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"[^\p{L}\p{Nd}]+").unwrap());
    BREAK.replace_all(&fold(value), " ").trim().to_owned()
}

fn query(request: &Value) -> Result<Value, ()> {
    static YEAR: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"^(.+?)(?:\s*\(\s*((?:19|20)[0-9]{2})\s*\)|\s+((?:19|20)[0-9]{2}))$").unwrap()
    });
    let raw = request["query"].as_str().ok_or(())?;
    let latest = request["latest"].as_u64().ok_or(())?;
    let mut title = raw.trim();
    let mut year = 0;
    if let Some(m) = YEAR.captures(title) {
        let n = m
            .get(2)
            .or_else(|| m.get(3))
            .ok_or(())?
            .as_str()
            .parse::<u64>()
            .map_err(|_| ())?;
        if n <= latest && m[1].chars().any(char::is_alphanumeric) {
            year = n;
            title = m.get(1).ok_or(())?.as_str().trim();
        }
    }
    Ok(json!({"title":title,"year":year}))
}

#[derive(Default, Deserialize)]
#[serde(default, rename_all = "camelCase")]
struct Item {
    id: String,
    title: String,
    original: String,
    year: i32,
    series: bool,
    anime: bool,
    poster: bool,
    backdrop: bool,
    shiki: i32,
    liberty: i32,
    genres: Vec<String>,
    countries: Vec<String>,
    rating: f64,
    watched: bool,
    available: bool,
    server_filtered: bool,
    fresh_ticks: i64,
}

fn items(request: &Value) -> Result<Vec<Item>, ()> {
    let rows = request["items"].as_array().ok_or(())?;
    if rows.len() > 100_000 {
        return Err(());
    }
    Vec::<Item>::deserialize(&request["items"]).map_err(|_| ())
}

#[derive(Default, Deserialize)]
#[serde(default)]
struct Filter {
    start: i32,
    end: i32,
    rating: f64,
    sort: i32,
    fresh: bool,
    ready: bool,
    include: Vec<String>,
    exclude: Vec<String>,
    yes: Vec<String>,
    no: Vec<String>,
}

fn label(value: &str, country: bool) -> String {
    let s = value.trim().to_lowercase();
    match (s.as_str(), country) {
        ("короткий метр", false) => "короткометражка".into(),
        ("реалити", false) => "реальное тв".into(),
        ("южная корея", true) => "корея южная".into(),
        _ => s,
    }
}

impl Filter {
    fn matches(&self, item: &Item, tv: bool) -> bool {
        if self.fresh && item.watched
            || self.ready && !item.available
            || item.rating < self.rating
            || self.start > 0 && item.year < self.start
            || self.end > 0 && (item.year == 0 || item.year > self.end)
        {
            return false;
        }
        if tv && item.server_filtered {
            return true;
        }
        let accepts = |values: &[String], include: &[String], exclude: &[String], country| {
            let has = |want: &String| {
                values.iter().any(|v| {
                    if tv {
                        v == want
                    } else {
                        !want.trim().is_empty() && label(want, country) == label(v, country)
                    }
                })
            };
            (include.iter().all(|s| s.trim().is_empty()) || include.iter().any(has))
                && !exclude.iter().any(has)
        };
        accepts(&item.genres, &self.include, &self.exclude, false)
            && accepts(&item.countries, &self.yes, &self.no, true)
    }
}

#[cfg(test)]
mod tests;
