//! Public AniLiberty API. Torrent listings and online video have different
//! matching rules. Only the HTTP transport and the provider ID are shared.
use crate::catalog::{read_body, words, Query};
use percent_encoding::{percent_decode_str, utf8_percent_encode, NON_ALPHANUMERIC};
use reqwest::{Client, RequestBuilder};
use serde::Serialize;
use serde_json::Value;
use std::{future::Future, time::Duration};

pub(crate) const API: &str = "https://aniliberty.top/api/v1";

pub(crate) fn number(value: &Value) -> i32 {
    value
        .as_i64()
        .and_then(|n| i32::try_from(n).ok())
        .unwrap_or_default()
}

pub(crate) async fn get(request: RequestBuilder, limit: usize) -> Result<Value, ()> {
    let response = request
        .header("Accept", "application/json")
        .header("User-Agent", "Vesper/1.8.1")
        .send()
        .await
        .map_err(|_| ())?;
    if response.status() != 200 {
        return Err(());
    }
    serde_json::from_slice(&read_body(response, limit).await?).map_err(|_| ())
}

#[derive(Debug, Serialize)]
pub(crate) struct Stream {
    height: u16,
    url: String,
}

fn matches(q: &Query, card: &Value) -> bool {
    let id = number(&card["id"]);
    let kind = card["type"]["value"].as_str().unwrap_or_default();
    if id <= 0
        || q.year != number(&card["year"])
        || card["is_blocked_by_geo"] != false
        || card["is_blocked_by_copyrights"] != false
        || !matches!(
            card["age_rating"]["is_adult"],
            Value::Null | Value::Bool(false)
        )
        || !matches!(
            (q.episode, kind),
            (0, "MOVIE") | (1.., "TV" | "ONA" | "OVA")
        )
    {
        return false;
    }
    if q.liberty > 0 {
        return id == q.liberty;
    }
    let shiki = number(&card["shikimori"]["id"]);
    if shiki > 0 {
        return shiki == q.shiki;
    }
    number(&card["mal"]["id"]) == q.shiki
        && words(card["name"]["main"].as_str().unwrap_or_default()) == words(&q.title)
}

pub fn valid_hls(url: &str) -> bool {
    if url.len() > 4096
        || url
            .chars()
            .any(|c| c.is_control() || c.is_whitespace() || matches!(c, '#' | '\\'))
    {
        return false;
    }
    // Inspect the raw authority and path before URL normalization can discard
    // an explicit :443 or collapse encoded parent directory segments.
    let Some((host, tail)) = url.strip_prefix("https://").and_then(|s| s.split_once('/')) else {
        return false;
    };
    if host.split('.').any(|label| {
        label.is_empty()
            || label.len() > 63
            || label.starts_with('-')
            || label.ends_with('-')
            || !label
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || c == b'-')
    }) {
        return false;
    }
    let host = host.to_ascii_lowercase();
    if !["libria.fun", "aniliberty.top", "anilibria.top"]
        .iter()
        .any(|base| host == *base || host.strip_suffix(base).is_some_and(|s| s.ends_with('.')))
    {
        return false;
    }
    let raw = tail.split('?').next().unwrap_or_default();
    let Ok(path) = percent_decode_str(raw).decode_utf8() else {
        return false;
    };
    path.ends_with(".m3u8")
        && !path.contains("..")
        && !path.contains('\\')
        && !path.chars().any(char::is_control)
}

fn episode(q: &Query, id: i32, detail: &Value) -> Vec<Stream> {
    if number(&detail["id"]) != id || !matches(q, detail) {
        return vec![];
    }
    let mut rows = detail["episodes"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|row| {
            number(&row["release_id"]) == id
                && row["ordinal"].as_f64() == Some(f64::from(q.episode.max(1)))
        });
    let Some(row) = rows.next() else {
        return vec![];
    };
    if rows.next().is_some() {
        return vec![];
    }
    [1080, 720, 480]
        .into_iter()
        .filter_map(|height| {
            let url = row[format!("hls_{height}")].as_str()?;
            valid_hls(url).then(|| Stream {
                height,
                url: url.to_owned(),
            })
        })
        .collect()
}

// Provider-specific matching stays separate. Ambiguous hits must never select a release.
pub(crate) fn unique_id(
    options: &Value,
    accepts: impl Fn(&Value) -> bool,
) -> Result<Option<i32>, ()> {
    let mut id = None;
    for card in options.as_array().ok_or(())?.iter().filter(|c| accepts(c)) {
        let next = number(&card["id"]);
        if next <= 0 || id.is_some_and(|prior| prior != next) {
            return Ok(None);
        }
        id = Some(next);
    }
    Ok(id)
}

async fn resolve<F: Future<Output = Result<Value, ()>>>(
    q: &Query,
    fetch: impl Fn(String) -> F,
) -> Result<Vec<Stream>, ()> {
    if !q.anime
        || !q.valid()
        || q.year == 0
        || (q.liberty <= 0 && (q.shiki <= 0 || q.title.trim().chars().count() > 180))
    {
        return Ok(vec![]);
    }
    let mut id = q.liberty;
    if id <= 0 {
        let term = utf8_percent_encode(q.title.trim(), NON_ALPHANUMERIC);
        let options = fetch(format!("{API}/app/search/releases?query={term}")).await?;
        let Some(found) = crate::aniliberty::unique_id(&options, |c| matches(q, c))? else {
            return Ok(vec![]);
        };
        id = found;
    }
    let release = fetch(format!("{API}/anime/releases/{id}")).await?;
    Ok(episode(q, id, &release))
}

pub(crate) async fn streams(q: &Query, release: Option<&Value>) -> Result<Vec<Stream>, ()> {
    if let Some(detail) = release {
        if !q.anime || !q.valid() || q.year == 0 || q.liberty <= 0 {
            return Ok(vec![]);
        }
        return Ok(episode(q, q.liberty, detail));
    }
    let client = Client::builder()
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .map_err(|_| ())?;
    // The title lookup and the episode request share one deadline.
    tokio::time::timeout(
        Duration::from_secs(14),
        resolve(q, |url| get(client.get(url), 4 << 20)),
    )
    .await
    .map_err(|_| ())?
}

#[cfg(test)]
mod tests;
