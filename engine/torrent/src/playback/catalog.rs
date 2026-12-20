use regex::Regex;
use serde_json::{json, Value};
use std::sync::LazyLock;

pub fn fold(value: &str) -> String {
    value.trim().to_lowercase().replace('ё', "е")
}

pub fn normalized(value: &str) -> String {
    static BREAK: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"[^\p{L}\p{Nd}]+").unwrap());
    BREAK.replace_all(&fold(value), " ").trim().to_owned()
}

pub fn query(request: &Value) -> Result<Value, ()> {
    static YEAR: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"^(.+?)(?:\s*\(\s*((?:19|20)[0-9]{2})\s*\)|\s+((?:19|20)[0-9]{2}))$").unwrap()
    });
    let raw = request["query"].as_str().ok_or(())?;
    let latest = request["latest"].as_u64().ok_or(())?;
    let mut title = raw.trim();
    let mut year = 0;
    if request["anime"] == true && title.len() == 4 {
        if let Ok(n @ 1900..=2099) = title.parse::<u64>() {
            return Ok(json!({"title":"","year":n}));
        }
    }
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

pub fn keys(
    id: &str,
    title: &str,
    year: i32,
    series: bool,
    anime: bool,
    liberty: i32,
    shiki: i32,
) -> Vec<String> {
    let mut keys = vec![format!("id:{}", id.trim())];
    let name = normalized(title);
    if year > 0
        && !name.is_empty()
        && (!anime || liberty > 0 || shiki > 0 || id.starts_with("anime-go-"))
    {
        keys.push(format!("title:{series}:{year}:{name}"));
    }
    if liberty > 0 {
        keys.push(format!("liberty:{liberty}"));
    }
    if shiki > 0 {
        keys.push(format!("shiki:{series}:{year}:{shiki}"));
    }
    keys
}

pub fn order(
    indices: &mut [usize],
    sort: i32,
    tv: bool,
    year: impl Fn(usize) -> i32,
    rating: impl Fn(usize) -> f64,
    title: impl Fn(usize) -> String,
) {
    match sort {
        1 => indices.sort_by_key(|&i| std::cmp::Reverse(year(i))),
        2 => indices.sort_by(|&a, &b| rating(b).total_cmp(&rating(a))),
        3 => indices.sort_by_cached_key(|&i| {
            // Android compareToIgnoreCase and .NET OrdinalIgnoreCase place Ё differently.
            let title = title(i);
            let key = if tv {
                title.to_lowercase()
            } else {
                title.to_uppercase()
            };
            key.encode_utf16().collect::<Vec<_>>()
        }),
        _ => {}
    }
}
