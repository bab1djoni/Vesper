//! Offline catalog operations. Input is a single document, never a playback command.
//! Indices address the client's original objects, including any platform-only fields.
use serde::Deserialize;
use serde_json::{json, Value};
use std::io::{self, Read, Write};

mod anime;
mod desktop;
pub(super) use desktop::run as desktop;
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
        "anime.gallery" => desktop::gallery::parse(request),
        "page" => pages::page(request),
        "feed" => pages::feed(request),
        "filter" => {
            let items = items(request)?;
            let filter = Filter::deserialize(&request["filter"]).map_err(|_| ())?;
            let tv = request["tv"] == true;
            let mut indices: Vec<_> = (0..items.len())
                .filter(|&i| filter.matches(&items[i], tv))
                .collect();
            catalog::order(
                &mut indices,
                filter.sort,
                tv,
                |i| items[i].year,
                |i| items[i].rating,
                |i| items[i].title.clone(),
            );
            Ok(json!({"indices":indices}))
        }
        "tvSearch" | "tvUnique" | "tvPage" | "tvFeed" => tv::handle(op, request),
        _ if op.starts_with("zona.") => zona::handle(op, request),
        _ if op.starts_with("anime.") => anime::handle(op, request),
        _ => Err(()),
    }
}

#[path = "../playback/catalog.rs"]
mod catalog;
use catalog::{fold, normalized, query};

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

impl Item {
    fn keys(&self) -> Vec<String> {
        catalog::keys(
            &self.id,
            &self.title,
            self.year,
            self.series,
            self.anime,
            self.liberty,
            self.shiki,
        )
    }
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
