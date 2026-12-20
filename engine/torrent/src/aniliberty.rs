//! Public AniLiberty API. Torrent listings and online video have different
//! matching rules. Only the HTTP transport and the provider ID are shared.
use crate::catalog::{read_body, words, Query};
use crate::endpoints;
use reqwest::{Client, RequestBuilder};
use serde::Serialize;
use serde_json::Value;
use std::{future::Future, time::Duration};

#[cfg(test)]
use endpoints::LIB as API;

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

fn release_url(id: i64) -> String {
    format!("{}/anime/releases/{id}", endpoints::LIB)
}

pub async fn release_document(client: &Client, id: i64) -> Result<Value, ()> {
    let request = client.get(release_url(id)).timeout(Duration::from_secs(4));
    let body = get(request, 4 << 20).await?;
    if i64::from(number(&body["id"])) != id {
        return Err(());
    }
    Ok(body)
}

#[derive(Debug, Serialize)]
pub(crate) struct Stream {
    pub(crate) height: u16,
    pub(crate) url: String,
}

pub(crate) fn available(card: &Value, year: i32) -> bool {
    number(&card["id"]) > 0
        && year > 0
        && number(&card["year"]) == year
        && card["is_blocked_by_geo"] == false
        && card["is_blocked_by_copyrights"] == false
}

fn matches(q: &Query, card: &Value) -> bool {
    let id = number(&card["id"]);
    let kind = card["type"]["value"].as_str().unwrap_or_default();
    if !available(card, q.year)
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

pub use crate::provider_url::valid_hls;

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

// Torrent listings and online streams use different matching rules, but
// neither may guess a release when more than one candidate qualifies.
pub(crate) async fn document<F: Future<Output = Result<Value, ()>>>(
    mut id: i32,
    term: &str,
    accepts: impl Fn(&Value) -> bool,
    fetch: impl Fn(String) -> F,
) -> Result<Option<(i32, Value)>, ()> {
    if id <= 0 {
        let options = fetch(endpoints::search(term)).await?;
        let Some(found) = unique_id(&options, accepts)? else {
            return Ok(None);
        };
        id = found;
    }
    let body = fetch(release_url(id.into())).await?;
    Ok(Some((id, body)))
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
    let Some((id, release)) =
        document(q.liberty, q.title.trim(), |card| matches(q, card), fetch).await?
    else {
        return Ok(vec![]);
    };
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
        Duration::from_secs(crate::provider_policy::LIBERTY_SECONDS),
        resolve(q, |url| get(client.get(url), 4 << 20)),
    )
    .await
    .map_err(|_| ())?
}

#[cfg(test)]
mod tests;
