//! Public video providers. Searches yield stable publication keys. Only extraction
//! returns playback URLs, so clients can refresh one selection without reranking.
mod animego;
mod animevost;
mod desktop;
mod http;
mod ok;
mod open;
pub use open::{exact_mobile, mobile_search};
#[path = "../playback/publications.rs"]
mod planning;
mod published;
mod rutube;
mod sites;
#[cfg(test)]
mod tests;
mod tsm;

use crate::catalog::words as normalize;
use http::Http;
use serde::{Deserialize, Serialize};
use std::time::Duration;

#[derive(Clone, Debug, Default, Deserialize, Hash, Eq, PartialEq)]
#[serde(default, rename_all = "camelCase")]
struct Query {
    title: String,
    original: String,
    film_id: String,
    poster: String,
    year: i32,
    season: i32,
    declared_season: Option<i32>,
    episode: i32,
    episodes: i32,
    minutes: i32,
    shiki: i32,
    liberty: i32,
}
impl Query {
    fn series(&self) -> bool {
        self.season > 0
    }
    fn valid(&self) -> bool {
        self.title.encode_utf16().count() <= 250
            && !normalize(&self.title).is_empty()
            && self.original.len() <= 1024
            && self.poster.len() <= 2048
            && self.film_id.len() <= 512
            && matches!(self.year, 0 | 1870..=2200)
            && matches!((self.season, self.episode), (0, 0) | (1..=999, 1..=99999))
            && (0..=99999).contains(&self.episodes)
            && (0..=10000).contains(&self.minutes)
    }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(default)]
struct Source {
    provider: String,
    key: String,
    voice: String,
    channel: String,
    seconds: i32,
}
impl Source {
    fn valid(&self) -> bool {
        (1..=128).contains(&self.key.len())
            && !self.key.contains("://")
            && self.voice.len() <= 512
            && self.channel.len() <= 1024
            && (0..=86400).contains(&self.seconds)
    }
}

#[derive(Clone, Debug, Default, Serialize, PartialEq, Eq)]
struct Stream {
    height: i32,
    url: String,
    voice: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    master: String,
    key: String,
    seconds: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    rank: Option<u8>,
    #[serde(skip_serializing_if = "Option::is_none")]
    publication: Option<Source>,
    provider: String,
    channel: String,
}
impl Stream {
    fn new(height: i32, url: impl Into<String>, voice: impl Into<String>) -> Self {
        Self {
            height,
            url: url.into(),
            voice: voice.into(),
            ..Default::default()
        }
    }
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Error {
    Status(u16),
    Invalid,
    Network,
    Legal,
}
impl Error {
    fn record_probe_failure(self, failure: &mut Option<Self>) -> Result<(), Self> {
        match self {
            Self::Legal | Self::Status(451) => return Err(Self::Legal),
            Self::Network | Self::Status(403 | 408 | 429 | 500..=599) => *failure = Some(self),
            _ => {}
        }
        Ok(())
    }
}

fn verified_streams(
    results: impl IntoIterator<Item = Result<Option<Stream>, Error>>,
) -> Result<Vec<Stream>, Error> {
    let mut streams = Vec::new();
    let mut failure = None;
    for result in results {
        match result {
            Ok(Some(stream)) => streams.push(stream),
            Err(e) => e.record_probe_failure(&mut failure)?,
            Ok(None) => {}
        }
    }
    if streams.is_empty() {
        if let Some(e) = failure {
            return Err(e);
        }
    }
    Ok(streams)
}

impl From<serde_json::Error> for Error {
    fn from(_: serde_json::Error) -> Self {
        Self::Invalid
    }
}

fn decode(text: &str) -> String {
    if !text.contains('&') {
        return text.to_owned();
    }
    scraper::Html::parse_fragment(&text.replace('<', "&lt;"))
        .root_element()
        .text()
        .collect()
}

#[derive(Deserialize, Default)]
#[serde(default, rename_all = "camelCase")]
struct Request {
    page: u32,
    series: Option<bool>,
    provider: String,
    mode: String,
    query: Query,
    source: Source,
    master: String,
    height: i32,
    user_agent: String,
}
#[derive(Serialize, Default, Debug)]
struct Reply {
    #[serde(skip_serializing_if = "Option::is_none")]
    films: Option<Vec<serde_json::Value>>,
    sources: Vec<Source>,
    streams: Vec<Stream>,
}

async fn find(http: &Http, q: &Query, p: &str) -> Result<Vec<Source>, Error> {
    let rows = match p {
        "rutube" => rutube::find(http, q).await?,
        "ok" => ok::find(http, q).await?,
        "mosfilm" | "archive" | "commons" | "mobile" => open::find(http, q, p).await?,
        _ => return Err(Error::Invalid),
    };
    let mut seen = std::collections::HashSet::new();
    Ok(rows
        .into_iter()
        .filter(|s| s.valid() && seen.insert((s.provider.clone(), s.key.clone())))
        .take(64)
        .collect())
}

async fn extract(http: &Http, q: &Query, s: &Source) -> Result<Vec<Stream>, Error> {
    if !s.valid() {
        return Err(Error::Invalid);
    }
    let mut rows = match s.provider.as_str() {
        "rutube" | "mosfilm" => rutube::extract(http, q, s).await?,
        "ok" => ok::extract(http, q, s).await?,
        "archive" | "commons" => open::extract(http, q, s).await?,
        _ => return Err(Error::Invalid),
    };
    for row in &mut rows {
        row.key.clone_from(&s.key);
        row.provider.clone_from(&s.provider);
        row.channel.clone_from(&s.channel);
        if row.seconds == 0 {
            row.seconds = s.seconds;
        }
        if !q.series() && q.minutes > 0 {
            row.rank = Some(planning::rank(q.minutes, row.seconds));
        }
        if row.voice.is_empty() {
            row.voice.clone_from(&s.voice);
        }
    }
    Ok(rows)
}

fn publications(rows: &[Source], mobile: bool, minutes: i32) -> Vec<Vec<usize>> {
    let candidates: Vec<_> = rows
        .iter()
        .map(|s| planning::Candidate {
            provider: &s.provider,
            key: &s.key,
            voice: &s.voice,
            seconds: s.seconds,
        })
        .collect();
    planning::plan(&candidates, minutes, mobile)
}

async fn direct(http: &Http, q: &Query, p: &str) -> Result<Vec<Stream>, Error> {
    let cached = desktop::cached(q, p);
    let sources = match &cached {
        Some(rows) => rows.clone(),
        None => find(http, q, p).await?,
    };
    let result = resolve_publications(q, p, &sources, |source| extract(http, q, source)).await;
    if result.as_ref().is_ok_and(|streams| !streams.is_empty()) {
        if cached.is_none() {
            desktop::remember(q, p, sources);
        }
    } else {
        desktop::forget(q, p);
    }
    result
}

async fn resolve_publications<'a, F, Fut>(
    q: &Query,
    p: &str,
    sources: &'a [Source],
    fetch: F,
) -> Result<Vec<Stream>, Error>
where
    F: Fn(&'a Source) -> Fut,
    Fut: std::future::Future<Output = Result<Vec<Stream>, Error>>,
{
    let groups = publications(
        &sources,
        p == "mobile",
        if q.series() { 0 } else { q.minutes },
    );
    let fetch = &fetch;
    let results = futures_util::future::join_all(groups.into_iter().map(|group| async move {
        let mut last = Ok(Vec::new());
        for index in group {
            match fetch(&sources[index]).await {
                Ok(mut rows) if !rows.is_empty() => {
                    for row in &mut rows {
                        row.publication = Some(sources[index].clone());
                    }
                    return Ok(rows);
                }
                Err(Error::Legal | Error::Status(451)) => return Err(Error::Legal),
                Err(e) => last = Err(e),
                _ => {}
            }
        }
        last
    }))
    .await;
    let mut rows = Vec::new();
    let mut failure = None;
    for result in results {
        match result {
            Ok(streams) => rows.extend(streams),
            Err(e) if failure != Some(Error::Legal) => failure = Some(e),
            _ => {}
        }
    }
    if rows.is_empty() {
        if let Some(e) = failure {
            return Err(e);
        }
    }
    Ok(rows)
}

async fn resolve(
    http: &Http,
    r: &Request,
    preview: Option<desktop::Preview<'_>>,
) -> Result<Reply, Error> {
    let q = &r.query;
    let p = r.provider.as_str();
    if p == "published" && r.mode == "resolve" {
        return Ok(Reply {
            streams: published::resolve(http, &q.film_id).await?,
            ..Reply::default()
        });
    }
    if r.mode == "catalog" && p == "animego" {
        return animego::catalog(http, q, r.page, r.series).await;
    }
    if r.mode != "refresh" && !q.valid() {
        return Err(Error::Invalid);
    }
    if r.mode == "catalog" && p == "rutube" && !q.series() {
        return Ok(Reply {
            films: Some(rutube::catalog(http, q).await?),
            ..Reply::default()
        });
    }
    if r.mode == "find" {
        return Ok(Reply {
            sources: find(http, q, p).await?,
            ..Reply::default()
        });
    }
    if r.mode == "resolve"
        && crate::provider_policy::ANIME.contains(&p)
        && !crate::provider_policy::anime(p, q.series(), q.season, q.declared_season)
    {
        return Ok(Reply::default());
    }
    let mut streams = match (r.mode.as_str(), p) {
        ("extract", _) if p == r.source.provider => {
            // A reissued URL must pass the same checks as the original desktop choice.
            let mut rows = extract(http, q, &r.source).await?;
            rows.retain(desktop::allowed);
            rows
        }
        ("refresh", "anidub") if (1..=4320).contains(&r.height) => {
            sites::refresh(http, &r.master, r.height).await?
        }
        ("resolve", "animego") => animego::resolve(http, q).await?,
        ("resolve", "animevost") => animevost::resolve(http, q).await?,
        ("resolve", "tsm") => tsm::resolve(http, q).await?,
        ("resolve", "anidub" | "sameband" | "animedia") => sites::resolve(http, q, p).await?,
        ("resolve", "desktop") => desktop::resolve(http, q, preview).await?,
        ("resolve", _) => direct(http, q, p).await?,
        _ => return Err(Error::Invalid),
    };
    streams.retain(|s| (1..=4320).contains(&s.height) && http::https(&s.url));
    streams.truncate(64);
    for stream in &mut streams {
        if stream.provider.is_empty() {
            stream.provider = p.to_owned();
        }
    }
    Ok(Reply {
        streams,
        ..Reply::default()
    })
}

pub(crate) async fn run(first: &str) -> Result<(), &'static str> {
    crate::protocol::send(lookup(first).await?)
}

async fn lookup(first: &str) -> Result<serde_json::Value, &'static str> {
    lookup_request(serde_json::from_str(first).map_err(|_| "invalid")?, None).await
}

pub async fn lookup_value(value: serde_json::Value) -> Result<serde_json::Value, &'static str> {
    lookup_request(serde_json::from_value(value).map_err(|_| "invalid")?, None).await
}

/// Only session-v1 accepts multiple replies. Standalone and JNI lookups stay single-shot.
pub async fn lookup_session(
    value: serde_json::Value,
    mut send: impl FnMut(serde_json::Value) -> Result<(), ()> + Send,
) -> Result<serde_json::Value, &'static str> {
    if value["progressive"] != true {
        return lookup_value(value).await;
    }
    lookup_request(
        serde_json::from_value(value).map_err(|_| "invalid")?,
        Some(&mut send),
    )
    .await
}

async fn lookup_request(
    r: Request,
    preview: Option<desktop::Preview<'_>>,
) -> Result<serde_json::Value, &'static str> {
    let http = Http::new(&r.user_agent).map_err(|_| "invalid")?;
    let result = tokio::time::timeout(
        Duration::from_secs(crate::provider_policy::REQUEST_SECONDS),
        resolve(&http, &r, preview),
    )
    .await
    .map_err(|_| "timeout")?;
    let reply = result.map_err(|err| match err {
        Error::Legal | Error::Status(451) => "legal",
        Error::Invalid => "invalid",
        Error::Status(403) => "denied",
        Error::Status(408) => "timeout",
        _ => "network",
    })?;
    serde_json::to_value(reply).map_err(|_| "invalid")
}

/// Emit independent replies so a slow studio never holds up a playable release.
pub async fn anime_sources(
    film: &serde_json::Value,
    episode: i32,
    release: Option<&serde_json::Value>,
    studio: Option<&str>,
    send: impl FnMut(serde_json::Value) -> Result<(), ()>,
) -> Result<(), ()> {
    let http = Http::new("").map_err(|_| ())?;
    anime_sources_with(&http, film, episode, release, studio, send).await
}

async fn anime_sources_with(
    http: &Http,
    film: &serde_json::Value,
    episode: i32,
    release: Option<&serde_json::Value>,
    studio: Option<&str>,
    mut send: impl FnMut(serde_json::Value) -> Result<(), ()>,
) -> Result<(), ()> {
    use crate::provider_policy::{anime, ANIME};
    use futures_util::{stream::FuturesUnordered, StreamExt};
    use serde_json::json;
    let mut q = Query::deserialize(film).map_err(|_| ())?;
    q.film_id = film["id"].as_str().unwrap_or_default().into();
    let series = film["series"] == true;
    q.season = if series { q.season.max(1) } else { 0 };
    q.episode = if series { episode } else { 0 };
    if film["anime"] != true || !q.valid() || studio.is_some_and(|id| !ANIME.contains(&id)) {
        return Err(());
    }
    let q = &q;
    let mut pending = ANIME
        .iter()
        .copied()
        .filter(|name| studio.is_none_or(|id| id == *name) && anime(name, series, q.season, None))
        .map(|name| async move {
            let mut rows = if name == "aniliberty" {
                let query = crate::catalog::Query {
                    title: q.title.clone(),
                    anime: true,
                    year: q.year,
                    season: q.season,
                    episode: q.episode,
                    shiki: q.shiki,
                    liberty: q.liberty,
                    ..Default::default()
                };
                let items = crate::aniliberty::streams(&query, release).await?;
                items
                    .into_iter()
                    .map(|s| Stream::new(s.height.into(), s.url, "AniLiberty"))
                    .collect()
            } else {
                let request = Request {
                    provider: name.into(),
                    mode: "resolve".into(),
                    query: q.clone(),
                    ..Default::default()
                };
                tokio::time::timeout(
                    Duration::from_secs(crate::provider_policy::REQUEST_SECONDS),
                    resolve(http, &request, None),
                )
                .await
                .map_err(|_| ())?
                .map_err(|_| ())?
                .streams
            };
            rows.sort_by_key(|s| std::cmp::Reverse(s.height));
            let mut seen = std::collections::HashSet::new();
            rows.retain(|s| {
                !s.voice.is_empty()
                    && s.voice.chars().count() <= 100
                    && (1..=4320).contains(&s.height)
                    && crate::provider_url::allowed(name, &s.url, &s.master)
                    && seen.insert(s.url.clone())
            });
            for row in &mut rows {
                row.key = name.into();
                row.provider = name.into()
            }
            Ok::<_, ()>(rows)
        })
        .collect::<FuturesUnordered<_>>();
    let (mut failed, mut found) = (false, false);
    while let Some(result) = pending.next().await {
        failed |= result.is_err();
        let rows = result.unwrap_or_default();
        found |= !rows.is_empty();
        send(json!({"sources":rows}))?;
    }
    if failed && !found {
        Err(())
    } else {
        Ok(())
    }
}
