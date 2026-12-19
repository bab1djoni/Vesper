//! Public RUTUBE search and verification of individual, muxed VOD playlists.
use super::{decode, http::https, normalize, Error, Http, Query, Source, Stream};
use futures_util::future::join_all;
use percent_encoding::{utf8_percent_encode, NON_ALPHANUMERIC};
use regex::Regex;
use serde_json::{json, Value};
use std::sync::LazyLock;
use url::Url;

mod hls;
pub(super) use hls::heights;
#[cfg(test)]
mod tests;

const PLAYLIST_LIMIT: usize = 1 << 20;
static SKIP: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?i)\b(трейлер|тизер|обзор|пересказ|нарезка|отрывок|реакция|интервью|саундтрек|trailer|teaser|shorts|review|recap|soundtrack)\b"
).unwrap()
});
static VOICE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?i)\b(дубляж|дублированный|оригинал|original|закадровый|с тифлокомментариями|кубик в кубе|lostfilm|newstudio|hdrezka studio|alexfilm|coldfilm)\b"
).unwrap()
});
static YEAR: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\b(?:19|20)[0-9]{2}\b").unwrap());
static EPISODE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?i)\b(?:([0-9]{1,3})\s*сезон|сезон\s*([0-9]{1,3}))[\s,|.–—-]+(?:([0-9]{1,5})\s*серия|серия\s*([0-9]{1,5}))\b"
).unwrap()
});
static PACK: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\s*[-–—+]\s*[0-9]").unwrap());

pub(super) fn excluded(raw: &str) -> bool {
    raw.is_empty() || raw.encode_utf16().count() > 350 || raw.contains("://") || SKIP.is_match(raw)
}

pub(super) fn voice(raw: &str) -> &str {
    VOICE.find(raw).map_or("", |v| v.as_str())
}

pub(super) fn off_runtime(q: &Query, seconds: i32) -> bool {
    !q.series() && q.minutes > 0 && (seconds - q.minutes * 60).abs() > 900.max(q.minutes * 12)
}

pub(super) fn query(q: &Query) -> String {
    if q.series() {
        format!("{} {} сезон {} серия", q.title, q.season, q.episode)
    } else {
        q.title.clone()
    }
}

fn valid_id(id: &str) -> bool {
    id.len() == 32 && id.bytes().all(|c| c.is_ascii_hexdigit())
}

struct Title {
    name: String,
    year: i32,
    season: i32,
    episode: i32,
}

impl Title {
    fn parse(raw: &str, seconds: i32, kind: &str, official: bool) -> Option<Self> {
        if excluded(raw) || (kind.is_empty() && !official && voice(raw).is_empty()) {
            return None;
        }
        // A year in the first position can itself be the film title (e.g. 1917).
        let year = YEAR.find_iter(raw).find(|m| m.start() > 0);
        let (season, episode, end) = if let Some(ep) = EPISODE.captures(raw) {
            let number = |index| {
                ep.get(index)
                    .or_else(|| ep.get(index + 1))
                    .and_then(|s| s.as_str().parse::<i32>().ok())
                    .filter(|n| *n > 0)
            };
            let span = ep.get(0)?;
            if seconds < 180 || !matches!(kind, "" | "Сериал") || PACK.is_match(&raw[span.end()..])
            {
                return None;
            }
            (number(1)?, number(3)?, span.start())
        } else {
            if seconds < 2400
                || !matches!(kind, "" | "Фильм")
                || raw.to_lowercase().contains("сезон")
            {
                return None;
            }
            (0, 0, year?.start())
        };
        let name = raw[..end]
            .split(['(', '|', '/', '['])
            .next()?
            .trim_matches([' ', ',', '–', '—', '-', '.', '«', '»', '"']);
        if normalize(name).is_empty() {
            return None;
        }
        Some(Self {
            name: name.into(),
            year: year
                .and_then(|m| m.as_str().parse().ok())
                .unwrap_or_default(),
            season,
            episode,
        })
    }

    fn matches(&self, q: &Query) -> bool {
        let title = normalize(&self.name);
        self.season == q.season
            && self.episode == q.episode
            && (title == normalize(&q.title) || title == normalize(&q.original))
            && if q.series() {
                self.year == 0
                    || q.year == 0
                    || (q.year..q.year + q.season + 2).contains(&self.year)
            } else {
                self.year == q.year
            }
    }
}

struct Publication {
    title: Title,
    source: Source,
    official: bool,
    poster: String,
    rating: f64,
}

fn clean(value: &Value) -> String {
    decode(value.as_str().unwrap_or_default())
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
}

fn publications(body: &str) -> Result<Vec<Publication>, Error> {
    let root: Value = serde_json::from_str(body)?;
    let rows = root["results"].as_array().ok_or(Error::Invalid)?;
    let mut found = Vec::new();
    for row in rows.iter().take(100) {
        let key = row["id"].as_str().unwrap_or_default();
        if !valid_id(key)
            || row["is_paid"] != false
            || row["is_locked"] != false
            || [
                "is_hidden",
                "is_deleted",
                "is_livestream",
                "is_adult",
                "is_audio",
            ]
            .iter()
            .any(|k| row[*k] == true)
        {
            continue;
        }
        let Some(seconds) = row["duration"].as_i64().and_then(|v| i32::try_from(v).ok()) else {
            continue;
        };
        let raw = clean(&row["title"]);
        let meta = &row["movie_meta"];
        let kind = meta["content_type"].as_str().unwrap_or_default();
        let official = row["is_official"] == true;
        let Some(title) = Title::parse(&raw, seconds, kind, official) else {
            continue;
        };
        let source = Source {
            provider: "rutube".into(),
            key: key.into(),
            seconds,
            voice: voice(&raw).into(),
            channel: clean(&row["author"]["name"]).chars().take(160).collect(),
        };
        let rating = meta["kinopoisk_rating"]
            .as_f64()
            .filter(|v| *v > 0.0 && *v <= 10.0)
            .unwrap_or_default();
        let poster = row["thumbnail_url"].as_str().unwrap_or_default().to_owned();
        found.push(Publication {
            title,
            source,
            official,
            poster,
            rating,
        });
    }
    Ok(found)
}

async fn search(http: &Http, term: &str) -> Result<Vec<Publication>, Error> {
    let url = format!(
        "https://rutube.ru/api/search/video/?query={}",
        utf8_percent_encode(term, NON_ALPHANUMERIC)
    );
    publications(&http.get(&url, 4 << 20).await?)
}

pub(super) async fn find(http: &Http, q: &Query) -> Result<Vec<Source>, Error> {
    let mut hits = search(http, &query(q)).await?;
    hits.retain(|hit| hit.title.matches(q));
    hits.sort_by_key(|hit| {
        (
            off_runtime(q, hit.source.seconds),
            !hit.official,
            q.film_id.strip_prefix("rutube-") != Some(hit.source.key.as_str()),
        )
    });
    Ok(hits.into_iter().map(|hit| hit.source).collect())
}

// Catalog accepts partial title matches, while playback requires exact identity.
pub(super) async fn catalog(http: &Http, q: &Query) -> Result<Vec<Value>, Error> {
    let terms = normalize(&q.title);
    let mut hits = search(http, &q.title).await?;
    hits.sort_by_key(|hit| !hit.official);
    Ok(hits
        .into_iter()
        .filter_map(|hit| {
            let title = hit.title;
            if title.season > 1
                || (q.year > 0 && q.year != title.year)
                || hit.poster.len() > 400
                || !hit.poster.starts_with("https://pic.rtbcdn.ru/")
                || !https(&hit.poster)
            {
                return None;
            }
            let name = normalize(&title.name);
            if !terms.split_whitespace().all(|word| name.contains(word)) {
                return None;
            }
            Some(json!({
                "id": format!("rutube-{}", hit.source.key), "name": title.name, "year": title.year,
                "poster": hit.poster, "type": if title.season > 0 { "series" } else { "movie" },
                "imdbRating": hit.rating
            }))
        })
        .collect())
}

fn master(root: &Value, id: &str) -> Option<Url> {
    if root["video_id"].as_str() != Some(id)
        || root["has_video"] != true
        || root["is_licensed"] != true
        || root["acl_access"]["allowed"] != true
        || [
            "is_hidden",
            "is_adult",
            "is_paid",
            "is_locked",
            "is_deleted",
            "is_livestream",
        ]
        .iter()
        .any(|k| root[*k] == true)
        || !(root["drm_token"].is_null() || root["drm_token"] == "")
        || !(root["limits"].is_null() || root["limits"].as_array().is_some_and(Vec::is_empty))
    {
        return None;
    }
    hls::trusted(None, root["video_balancer"]["m3u8"].as_str()?)
}

pub(super) async fn extract(http: &Http, q: &Query, source: &Source) -> Result<Vec<Stream>, Error> {
    if !valid_id(&source.key) {
        return Ok(vec![]);
    }
    let url = format!("https://rutube.ru/api/play/options/{}/", source.key);
    let root: Value = serde_json::from_str(&http.get(&url, PLAYLIST_LIMIT).await?)?;
    let Some(master) = master(&root, &source.key) else {
        return Ok(vec![]);
    };
    // Mobile publications lack a search result. Bind them to actual player metadata.
    let mut seconds = source.seconds;
    let mut studio = source.voice.clone();
    if seconds == 0 {
        seconds = root["duration"]
            .as_i64()
            .and_then(|ms| i32::try_from(ms / 1000).ok())
            .unwrap_or_default();
        let raw = clean(&root["title"]);
        let kind = if q.series() {
            "Сериал"
        } else {
            "Фильм"
        };
        if !Title::parse(&raw, seconds, kind, true).is_some_and(|title| title.matches(q)) {
            return Ok(vec![]);
        }
        let selected = voice(&raw);
        if !studio.is_empty() && studio.to_lowercase() != selected.to_lowercase() {
            return Ok(vec![]);
        }
        studio = selected.to_owned();
    }
    let body = http.get(master.as_str(), PLAYLIST_LIMIT).await?;
    let variants = hls::variants(&body, &master);
    let results = join_all(variants.into_iter().map(|(height, urls)| {
        let studio = &studio;
        async move {
            for url in urls {
                match http.get(url.as_str(), PLAYLIST_LIMIT).await {
                    Ok(body) if hls::media(&body, &url, seconds) => {
                        let mut stream = Stream::new(height, url.as_str(), studio.as_str());
                        stream.seconds = seconds;
                        return Ok(Some(stream));
                    }
                    Err(Error::Legal | Error::Status(451)) => return Err(Error::Legal),
                    _ => {}
                }
            }
            Ok(None)
        }
    }))
    .await;
    Ok(results
        .into_iter()
        .collect::<Result<Vec<_>, _>>()?
        .into_iter()
        .flatten()
        .collect())
}
