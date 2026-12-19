//! Page-level anime adapters. Only allow-listed metadata leaves this module.
//! Keep service IDs distinct: a movie can reference the series it adapts.
use super::normalized;
use regex::Regex;
use serde::Serialize;
use serde_json::{json, Value};
use std::collections::HashSet;
use std::sync::LazyLock;

mod liberty;
mod shiki;
#[cfg(test)]
mod tests;

#[derive(Default, Serialize)]
#[serde(rename_all = "camelCase")]
struct Card {
    id: String,
    title: String,
    original: String,
    year: i32,
    kind: String,
    series: bool,
    episodes: i32,
    season: i32,
    shiki: i32,
    liberty: i32,
    anime365: i32,
    poster: String,
    backdrop: String,
    overview: String,
    rating: f64,
    minutes: i32,
    genres: Vec<String>,
}

fn text(v: &Value) -> &str {
    v.as_str().unwrap_or_default()
}

fn decimal(v: &Value) -> f64 {
    v.as_f64()
        .or_else(|| text(v).trim().parse().ok())
        .filter(|n| n.is_finite())
        .unwrap_or_default()
}

fn int(v: &Value) -> i32 {
    let n = decimal(v);
    if n.fract() == 0. && n >= i32::MIN as f64 && n <= i32::MAX as f64 {
        n as i32
    } else {
        0
    }
}

fn rows(v: &Value) -> &[Value] {
    v.as_array().map(Vec::as_slice).unwrap_or_default()
}

fn season(title: &str) -> i32 {
    static RE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(
        r"(?i)(?:^|\s)(?:сезон\s+([0-9]{1,2})|([0-9]{1,2})(?:-й|nd|rd|th|st)?\s+(?:сезон|season))(?:\s|$|[.:])"
    ).unwrap()
    });
    RE.captures(title)
        .and_then(|m| m.get(1).or_else(|| m.get(2)))
        .and_then(|s| s.as_str().parse::<i32>().ok())
        .unwrap_or(1)
        .max(1)
}

fn clean(v: &Value, tv: bool) -> String {
    let value = text(v);
    static CONTROL: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"[\x00-\x1f\x7f]+").unwrap());
    let plain = CONTROL.replace_all(value, " ");
    if tv {
        return plain.trim().into();
    }
    let decoded;
    let value = if plain.contains('&') {
        // Decode entities without interpreting markup in a plain text field.
        let escaped = plain.replace('<', "&lt;").replace('>', "&gt;");
        decoded = scraper::Html::parse_fragment(&escaped)
            .root_element()
            .text()
            .collect::<String>();
        &decoded
    } else {
        &*plain
    };
    value.split_whitespace().collect::<Vec<_>>().join(" ")
}

fn overview(value: &Value, strip_bb: bool, tv: bool) -> String {
    static BB: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"\[/?[A-Za-z_]+(?:=[^\]]+)?\]").unwrap());
    static URL: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"(?i)https?://\S+").unwrap());
    static BLANK: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\n{3,}").unwrap());
    let mut plain = if tv {
        clean(value, true)
    } else {
        text(value).to_owned()
    };
    if strip_bb {
        plain = BB
            .replace_all(&plain, "")
            .replace("[[", "")
            .replace("]]", "");
    }
    if !tv {
        plain = plain.replace("\r\n", "\n").replace('\r', "\n");
        plain.retain(|c| !c.is_control() || matches!(c, '\n' | '\t'));
        let lines = URL
            .replace_all(&plain, "")
            .split('\n')
            .map(|line| line.split_whitespace().collect::<Vec<_>>().join(" "))
            .collect::<Vec<_>>()
            .join("\n");
        plain = BLANK.replace_all(&lines, "\n\n").into_owned();
    }
    plain.trim().chars().take(3000).collect()
}

fn valid_name(s: &str, max: usize) -> bool {
    !s.is_empty() && s.encode_utf16().count() <= max && !s.contains("://")
}

fn matches_query(query: &str, names: &[&str], tv: bool) -> bool {
    if query.is_empty() {
        return true;
    }
    let q = normalized(query);
    if tv {
        !q.is_empty() && names.iter().any(|name| normalized(name).contains(&q))
    } else {
        let combined = normalized(&names.join(" "));
        q.split_whitespace().all(|word| combined.contains(word))
    }
}

pub(super) fn handle(op: &str, request: &Value) -> Result<Value, ()> {
    let data;
    let body = if let Some(raw) = request["body"].as_str() {
        data = serde_json::from_str::<Value>(raw).map_err(|_| ())?;
        &data
    } else {
        &request["body"]
    };
    let tv = request["tv"] == true;
    match op {
        "anime.series" | "anime.voices" => shiki::credits(op, body, request, tv),
        "anime.shiki" => shiki::page(body, request, tv),
        "anime.backup" => shiki::backup(body, request),
        "anime.liberty" => liberty::page(body, request, tv),
        "anime.verify" => liberty::verify(body, request, tv),
        "anime.detail" => liberty::detail(body, int(&request["liberty"])),
        "anime.season" => Ok(json!({"season":season(text(&request["title"]))})),
        "anime.episodes" => Ok(json!({"episodes":liberty::episodes(body, tv).0})),
        "anime.allowed" => Ok(json!({"allowed":liberty::allowed(body)})),
        "anime.video" => Ok(json!({"allowed":vesper_torrent::valid_hls(text(&request["url"]))})),
        _ => Err(()),
    }
}
