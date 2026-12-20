//! Torrent catalog shared by all clients. Network input is never used as a playback URL.
use base64::{engine::general_purpose::URL_SAFE_NO_PAD, Engine};
use data_encoding::{BASE32, HEXLOWER};
use futures_util::{future::BoxFuture, stream::FuturesUnordered, FutureExt, StreamExt};
use reqwest::{Client, Url};
use serde::{Deserialize, Serialize};
use serde_json::{value::RawValue, Value};
use sha2::{Digest, Sha256};
use std::{cmp::Ordering, collections::HashMap, time::Duration};
use tokio::time::{timeout_at, Instant};

macro_rules! pattern {
    ($name:ident, $expression:literal) => {
        pub(super) static $name: std::sync::LazyLock<regex::Regex> =
            std::sync::LazyLock::new(|| regex::Regex::new($expression).unwrap());
    };
}

mod anime;
mod audio;
mod episode;
mod liberty;
mod mirrors;
mod model;
pub mod select;
mod senu;
mod sites;
pub use model::*;
pub use select::{select, video_candidates, words};

const DEFAULT_ORIGIN: &str = "https://jac.red";
const MAX_RESPONSE: usize = 6 << 20;

#[derive(Default, Deserialize)]
#[serde(default, rename_all = "lowercase")]
pub(crate) struct Raw {
    #[serde(skip)]
    indexed: bool,
    tracker: String,
    #[serde(rename = "trackerid")]
    tracker_id: String,
    pub(crate) title: String,
    description: String,
    #[serde(rename = "infohash")]
    info_hash: String,
    #[serde(rename = "magneturi")]
    magnet_uri: String,
    link: String,
    seeders: Option<i32>,
    size: f64,
    languages: Vec<String>,
    ffprobe: Vec<Track>,
    pub(crate) info: Info,
}

#[derive(Default, Deserialize)]
#[serde(default)]
pub(crate) struct Info {
    pub(crate) name: String,
    #[serde(rename = "originalname")]
    pub(crate) original_name: String,
    // This spelling is part of JacRed's TorrentInfo format.
    #[serde(rename = "relased")]
    pub(crate) year: i32,
    quality: i32,
    pub(crate) seasons: Vec<i32>,
    voices: Vec<String>,
}

#[derive(Default, Deserialize)]
#[serde(default)]
struct Track {
    #[serde(rename = "codec_type")]
    kind: String,
    #[serde(rename = "codec_name")]
    codec: String,
    height: i32,
    tags: Tags,
}

#[derive(Default, Deserialize)]
#[serde(default)]
struct Tags {
    language: String,
    title: String,
}

impl Query {
    pub fn valid(&self) -> bool {
        self.title.len() <= 1024
            && self.original.len() <= 1024
            && !words(&self.title).is_empty()
            && matches!(self.year, 0 | 1870..=2200)
            && matches!((self.season, self.episode), (0, 0) | (1..=999, 1..=99999))
    }

    fn term(&self) -> &str {
        if self.original.is_empty() {
            &self.title
        } else {
            &self.original
        }
    }
}

fn address(origin: &str, q: &Query) -> Result<Url, ()> {
    let origin = if origin.is_empty() {
        DEFAULT_ORIGIN
    } else {
        origin
    };
    let authority = origin.split_once("://").ok_or(())?.1;
    let host = authority.strip_suffix('/').unwrap_or(authority);
    if !q.valid()
        || host.is_empty()
        || host.ends_with(':')
        || host.contains(['/', '\\', '?', '#', '@'])
        || origin.chars().any(|c| c.is_control() || c.is_whitespace())
    {
        return Err(());
    }
    let mut url = Url::parse(origin).map_err(|_| ())?;
    if !matches!(url.scheme(), "http" | "https") || !url.has_host() || url.port() == Some(0) {
        return Err(());
    }
    url.set_path("/api/v2.0/indexers/all/results");
    url.query_pairs_mut()
        .append_pair("is_serial", if q.season > 0 { "2" } else { "1" })
        .append_pair("query", q.term())
        .append_pair("title", &q.title)
        .append_pair("title_original", &q.original)
        .append_pair("year", &q.year.to_string());
    Ok(url)
}

pub(crate) async fn read_body(
    mut response: reqwest::Response,
    limit: usize,
) -> Result<Vec<u8>, ()> {
    if response.content_length().is_some_and(|n| n > limit as u64) {
        return Err(());
    }
    let mut data = Vec::new();
    while let Some(chunk) = response.chunk().await.map_err(|_| ())? {
        if chunk.len() > limit - data.len() {
            return Err(());
        }
        data.extend_from_slice(&chunk);
    }
    Ok(data)
}

// Deserialize the array without materializing every release as a JSON tree.
// A single broken field invalidates its release only.
#[derive(Deserialize)]
struct Index<'a> {
    #[serde(
        alias = "Results",
        alias = "RESULTS",
        borrow,
        deserialize_with = "bounded_rows"
    )]
    results: Vec<&'a RawValue>,
}
fn bounded_rows<'de, D: serde::Deserializer<'de>>(d: D) -> Result<Vec<&'de RawValue>, D::Error> {
    struct Rows;
    impl<'de> serde::de::Visitor<'de> for Rows {
        type Value = Vec<&'de RawValue>;
        fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
            f.write_str("torrent listings")
        }
        fn visit_seq<A: serde::de::SeqAccess<'de>>(
            self,
            mut seq: A,
        ) -> Result<Self::Value, A::Error> {
            let mut rows = Vec::new();
            while let Some(row) = seq.next_element::<&RawValue>()? {
                if rows.len() == 8192 {
                    return Err(serde::de::Error::custom("too many rows"));
                }
                rows.push(row);
            }
            Ok(rows)
        }
    }
    d.deserialize_seq(Rows)
}

// Providers vary field capitalization and use null for missing metadata.
fn normalize(value: &mut Value) {
    match value {
        Value::Array(values) => values.iter_mut().for_each(normalize),
        Value::Object(object) => {
            for (name, mut field) in std::mem::take(object) {
                if !field.is_null() {
                    normalize(&mut field);
                    object.insert(name.to_ascii_lowercase(), field);
                }
            }
        }
        _ => {}
    }
}

fn decode(data: &[u8], q: &Query) -> Result<Vec<Release>, ()> {
    if data.len() > MAX_RESPONSE || data.trim_ascii_start().first() != Some(&b'{') {
        return Err(());
    }
    let index: Index<'_> = serde_json::from_slice(data).map_err(|_| ())?;
    let mut found = HashMap::new();
    for row in index.results {
        if row.get().len() > 128 * 1024 {
            continue;
        }
        let Ok(mut json) = serde_json::from_str::<Value>(row.get()) else {
            continue;
        };
        normalize(&mut json);
        let Ok(mut raw) = serde_json::from_value::<Raw>(json) else {
            continue;
        };
        raw.indexed = true;
        if let Some(result) = raw.matched(q) {
            merge(&mut found, result, q.chiq);
        } else if raw.ffprobe.iter().any(|stream| stream.kind == "audio")
            && raw.russian_audio().is_none()
        {
            if let Some(key) = raw.hash() {
                found.insert(
                    key.clone(),
                    Release {
                        key,
                        no_russian_audio: true,
                        ..Default::default()
                    },
                );
            }
        }
    }
    Ok(found.into_values().collect())
}

async fn index_search(client: &Client, url: Url, q: &Query) -> Result<Vec<Release>, ()> {
    let response = client
        .get(url)
        .header("Accept", "application/json")
        .send()
        .await
        .map_err(|_| ())?;
    if response.status() != 200 {
        return Err(());
    }
    decode(&read_body(response, MAX_RESPONSE).await?, q)
}

fn provider(name: &str) -> Option<&'static str> {
    Some(match name.trim().to_ascii_lowercase().as_str() {
        "rutor" | "rutor.info" | "rutor.org" | "rutor.is" => "RuTor",
        "rutracker" | "rutracker.org" | "rutracker-ru" | "rutracker.ru" => "RuTracker.RU",
        "thepiratebay10.xyz" | "thepiratebay.org" | "thepiratebay" | "the pirate bay" | "tpb" => {
            "The Pirate Bay"
        }
        "kinozal" | "kinozal.tv" | "kinozal.me" => "Кинозал",
        "nnmclub" | "nnmclub.to" | "nnm-club" | "nnmclub.me" => "NNM-Club",
        "megapeer" | "megapeer.vip" | "megapeer.org" | "megapeer.ru" => "MegaPeer",
        _ => return None,
    })
}

fn hash_of(value: &str) -> Option<String> {
    match value.len() {
        40 if value.bytes().all(|c| c.is_ascii_hexdigit()) => Some(value.to_ascii_lowercase()),
        32 => Some(HEXLOWER.encode(&BASE32.decode(value.to_ascii_uppercase().as_bytes()).ok()?)),
        _ => None,
    }
}

fn magnet_hash(magnet: &str, mut hash: Option<String>) -> Option<String> {
    if magnet.is_empty() {
        return hash;
    }
    if magnet.len() > 16384 {
        return None;
    }
    let query = magnet.strip_prefix("magnet:?")?;
    for (name, value) in url::form_urlencoded::parse(query.as_bytes()) {
        if name != "xt" {
            continue;
        }
        let value = value.to_ascii_lowercase();
        let Some(token) = value.strip_prefix("urn:btih:") else {
            continue;
        };
        let digest = hash_of(token)?;
        if hash.as_ref().is_some_and(|old| old != &digest) {
            return None;
        }
        hash = Some(digest);
    }
    hash
}

pub fn release_id(hash: &str, q: &Query) -> String {
    let text = format!(
        "vesper/catalog/{}/{}/{}/{}",
        hash.to_ascii_lowercase(),
        q.year,
        q.season,
        q.episode
    );
    format!(
        "local_{}",
        URL_SAFE_NO_PAD.encode(Sha256::digest(text.as_bytes()))
    )
}

pattern!(TRACKER_LABEL, r"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,34}$");
pattern!(
    RESOLUTION,
    r"(?i)(?:^|[^0-9])(2160|1440|1080|720|576|480|360)[pi](?:[^0-9]|$)"
);
pattern!(
    DIMENSIONS,
    r"(?i)\d{3,4}\s*[xх×]\s*(2160|1440|1080|720|576|480|360)(?:[^0-9]|$)"
);
pattern!(FOUR_K, r"(?i)\b(?:4k|uhd)\b");
pattern!(AV1, r"(?i)\bav[ .-]?1\b");
pattern!(HEVC, r"(?i)\b(?:[hx][. -]?265|hevc)\b");
pattern!(AVC, r"(?i)\b(?:[hx][. -]?264|avc)\b");
pattern!(VP9, r"(?i)\bvp9\b");

fn codec(s: &str) -> Option<&'static str> {
    [
        (&AV1, "AV1"),
        (&HEVC, "HEVC"),
        (&AVC, "H.264"),
        (&VP9, "VP9"),
    ]
    .into_iter()
    .find(|(re, _)| re.is_match(s))
    .map(|(_, label)| label)
}

fn media_format(title: &str) -> (i32, String) {
    let height = RESOLUTION
        .captures(title)
        .or_else(|| DIMENSIONS.captures(title))
        .and_then(|m| m[1].parse().ok())
        .unwrap_or_else(|| if FOUR_K.is_match(title) { 2160 } else { 0 });
    (height, codec(title).unwrap_or_default().into())
}

impl Raw {
    fn source(&self) -> Option<String> {
        let id = &self.tracker_id;
        let names = if self.tracker.trim().is_empty() {
            id
        } else {
            &self.tracker
        };
        for name in names.split(',').map(str::trim) {
            let label = match provider(name) {
                Some(label) => label.to_owned(),
                None if self.indexed && TRACKER_LABEL.is_match(name) => format!("JacRed · {name}"),
                None => continue,
            };
            if id.is_empty()
                || provider(id) == Some(label.as_str())
                || name.eq_ignore_ascii_case(id)
                || self.indexed
                    && TRACKER_LABEL.is_match(id)
                    && id
                        .to_ascii_lowercase()
                        .starts_with(&format!("{}.", name.to_ascii_lowercase()))
            {
                return Some(label);
            }
        }
        None
    }
    fn hash(&self) -> Option<String> {
        let magnet = if self.magnet_uri.is_empty() && self.link.starts_with("magnet:?") {
            &self.link
        } else {
            &self.magnet_uri
        };
        magnet_hash(magnet, hash_of(&self.info_hash))
    }
    fn matched(&self, q: &Query) -> Option<Release> {
        if self.title.len() > 4096 || self.description.len() > 8192 {
            return None;
        }
        let provider = self.source()?;
        let key = self.hash()?;
        let span = self.matches_title(q)?;
        let audio = self.russian_audio()?;
        let (mut height, mut name) = media_format(&self.title);
        if height == 0 && (240..=4320).contains(&self.info.quality) {
            height = self.info.quality
        }
        for stream in self.ffprobe.iter().filter(|s| s.kind == "video") {
            if height == 0 && (1..=4320).contains(&stream.height) {
                height = stream.height
            }
            if let Some(label) = codec(&stream.codec) {
                name = label.into();
                break;
            }
        }
        Some(Release {
            id: release_id(&key, q),
            key,
            span,
            provider,
            audio,
            codec: name,
            height,
            title: q.title.clone(),
            seeds: self.seeders.filter(|&s| s >= 0).unwrap_or(-1),
            bytes: if self.size > 0.0 && self.size < (1u64 << 53) as f64 {
                self.size as i64
            } else {
                0
            },
            studios: if q.anime { self.studios() } else { vec![] },
            no_russian_audio: false,
        })
    }
}

fn rank(r: &Release, chiq: bool) -> i32 {
    let seeds = match r.seeds {
        0 => 2000,
        n if n < 0 => 1000,
        _ => 0,
    };
    let resolution = match r.height {
        1080 => 0,
        2160 => 10,
        720 => 20,
        _ => 30,
    };
    let format = match r.codec.as_str() {
        "H.264" => 0,
        "HEVC" => 1,
        "" => 3,
        "AV1" if chiq => 502,
        _ => 2,
    };
    seeds + resolution + format
}
fn compare(a: &Release, b: &Release, chiq: bool) -> Ordering {
    rank(a, chiq)
        .cmp(&rank(b, chiq))
        .then_with(|| b.seeds.cmp(&a.seeds))
        .then_with(|| a.id.cmp(&b.id))
        .then_with(|| a.provider.cmp(&b.provider))
}

// Contradictory ffprobe evidence wins regardless of source response order.
fn merge(found: &mut HashMap<String, Release>, mut other: Release, chiq: bool) {
    if other.key.is_empty() {
        return;
    }
    if other.no_russian_audio {
        found.insert(other.key.clone(), other);
        return;
    }
    if other.audio.is_empty() {
        return;
    }
    let Some(best) = found.get_mut(&other.key) else {
        found.insert(other.key.clone(), other);
        return;
    };
    if best.no_russian_audio {
        return;
    }
    if compare(&other, best, chiq).is_lt() {
        std::mem::swap(best, &mut other)
    }
    if !other.studios.is_empty()
        && ((best.provider == "SENU" && other.provider != "SENU")
            || (other.provider == "SENU" && best.studios.is_empty()))
    {
        best.provider = other.provider;
        best.studios = other.studios;
    }
}

#[derive(Serialize, Debug)]
pub struct Report {
    pub completed: usize,
    pub total: usize,
}

type Lookup<'a> = BoxFuture<'a, Result<Vec<Release>, ()>>;

pub async fn search(origin: &str, q: &Query) -> Result<(Vec<Release>, Report), ()> {
    search_with_release(origin, q, None).await
}

pub(crate) async fn search_with_release(
    origin: &str,
    q: &Query,
    release: Option<&serde_json::Value>,
) -> Result<(Vec<Release>, Report), ()> {
    let mut q = q.clone();
    q.title = q.title.trim().into();
    q.original = q.original.trim().into();
    let url = address(origin, &q)?;
    let client = Client::builder()
        .user_agent("Vesper/1.7")
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_secs(14))
        .build()
        .map_err(|_| ())?;
    let mut sources: Vec<Lookup> = vec![index_search(&client, url, &q).boxed()];
    // Never fan a private index query out to external services.
    let mut primary = 1;
    if origin.is_empty() || origin == DEFAULT_ORIGIN {
        if q.anime && q.year > 0 {
            if q.shiki > 0 || q.liberty > 0 {
                sources.push(liberty::search(&client, &q, release).boxed());
            }
            sources.push(senu::search(&client, &q).boxed());
        }
        primary = sources.len();
        for site in sites::SITES {
            sources.push(site.find(&client, &q).boxed());
        }
    }
    collect(
        sources,
        primary,
        q.chiq,
        Duration::from_secs(11),
        Duration::from_millis(850),
    )
    .await
}

async fn collect(
    sources: Vec<Lookup<'_>>,
    primary: usize,
    chiq: bool,
    budget: Duration,
    grace: Duration,
) -> Result<(Vec<Release>, Report), ()> {
    let started = Instant::now();
    let mut deadline = started + budget;
    let mut report = Report {
        completed: 0,
        total: sources.len(),
    };
    let mut jobs: FuturesUnordered<_> = sources
        .into_iter()
        .enumerate()
        .map(|(i, f)| async move { (i, f.await) })
        .collect();
    let mut found = HashMap::new();
    let mut active = false;
    let mut pending = primary;
    while let Ok(Some((i, result))) = timeout_at(deadline, jobs.next()).await {
        if i < primary {
            pending -= 1;
            if i == 0 {
                active = result.as_ref().is_ok_and(|rows| {
                    rows.iter()
                        .filter(|r| {
                            r.seeds > 0
                                && !r.key.is_empty()
                                && !r.audio.is_empty()
                                && !r.no_russian_audio
                        })
                        .take(3)
                        .count()
                        == 3
                });
            }
            if pending == 0 && active {
                deadline = deadline.min(started + grace)
            }
        }
        if let Ok(rows) = result {
            report.completed += 1;
            for row in rows {
                merge(&mut found, row, chiq)
            }
        }
    }
    if report.completed == 0 {
        return Err(());
    }
    let mut rows: Vec<_> = found
        .into_values()
        .filter(|r| !r.no_russian_audio)
        .collect();
    rows.sort_by(|a, b| compare(a, b, chiq));
    rows.truncate(80);
    Ok((rows, report))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn movie() -> Query {
        Query {
            title: "Круг".into(),
            original: "Circle".into(),
            year: 2022,
            chiq: true,
            ..Default::default()
        }
    }

    #[test]
    fn strict_origin_and_query() {
        let q = movie();
        let uri = address("", &q).unwrap();
        assert_eq!(uri.host_str(), Some("jac.red"));
        assert_eq!(uri.path(), "/api/v2.0/indexers/all/results");
        let params: HashMap<_, _> = uri.query_pairs().collect();
        assert_eq!(params["query"], "Circle");
        assert_eq!(params["title"], "Круг");
        assert_eq!(params["is_serial"], "1");
        assert_eq!(params["year"], "2022");
        for bad in [
            "ftp://abc",
            "https://user:pass@example.org",
            "https://example.org?token=x",
            "https://example.org/#",
            "https://example.org/a",
            "https://example.org:0",
            "http:///",
            "http://host/.",
            "http://host/a/..",
            "https://host:",
        ] {
            assert!(address(bad, &q).is_err(), "{bad}");
        }
        for bad in [
            Query::default(),
            Query {
                year: 1600,
                ..movie()
            },
            Query {
                season: 1,
                ..movie()
            },
            Query {
                episode: 2,
                ..movie()
            },
        ] {
            assert!(address("", &bad).is_err());
        }
    }

    #[test]
    fn bounded_and_fault_tolerant() {
        let q = movie();
        for bad in [
            "[]",
            "[[]]",
            "{}}",
            r#"{"Results":null}"#,
            r#"{"Results":"too bad"}"#,
            r#"{"Results":[],"results":[]}"#,
            r#"{"Results":[]}{}"#,
            r#"{"Results":[{}"#,
        ] {
            assert!(decode(bad.as_bytes(), &q).is_err(), "{bad}");
        }
        let huge = format!(r#"{{"Results":[]}}{}"#, " ".repeat(MAX_RESPONSE));
        assert!(decode(huge.as_bytes(), &q).is_err());
        let flood = json!({"results":vec![0;8193]}).to_string();
        assert!(decode(flood.as_bytes(), &q).is_err());
        let mixed = json!({"jacred":true,"results":[
             {"title":"Круг (2022) | RUS DUB","Tracker":"RuTor","InfoHash":"A".repeat(40),"junk":" ".repeat(128*1024)},
             {"title":"Круг (2022) | RUS DUB","Tracker":"RuTor","InfoHash":"B".repeat(40),"Seeders":"broken"},
             {"title":"Круг (2022) | RUS DUB","Tracker":"RuTor","InfoHash":"C".repeat(40),"ffprobe":null}
        ],"extra":{"x":2}});
        let list = decode(mixed.to_string().as_bytes(), &q).unwrap();
        assert_eq!(list.len(), 1);
        assert_eq!(list[0].key, "c".repeat(40));
    }

    #[test]
    fn tracker_and_magnet_must_agree() {
        let mut raw = Raw {
            title: "Круг (2022) | Русский дубляж".into(),
            info_hash: "a".repeat(40),
            ..Default::default()
        };
        for label in ["rutor", "RuTracker.RU", "rutracker.org", "megapeer.vip"] {
            raw.tracker = label.into();
            assert!(raw.matched(&movie()).is_some(), "{label}");
        }
        for label in [
            "",
            "rutor.example.com",
            "other",
            "rutracker.ru.example",
            "rutor.extra",
        ] {
            raw.tracker = label.into();
            assert!(raw.matched(&movie()).is_none(), "{label}");
        }
        raw.tracker = "RuTor".into();
        raw.tracker_id = "other".into();
        assert!(raw.matched(&movie()).is_none());
        raw.magnet_uri = format!("magnet:?xt=urn:btih:{}", "b".repeat(40));
        assert!(raw.hash().is_none());
        assert_eq!(hash_of(&"A".repeat(32)), Some("0".repeat(40)));
    }

    #[test]
    fn index_metadata_ranking_and_stable_ids() {
        let index = r#"{"Results":[
            {"Tracker":"rutracker","TrackerId":"rutracker.org","Title":"Круг / Circle (2022) [AV1]","Size":21474836480.0,"Seeders":42,"MagnetUri":"magnet:?xt=urn:btih:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&tr=http://invalid.local","ffprobe":[{"codec_type":"video","codec_name":"h264","height":1080},{"codec_type":"audio","tags":{"language":"rus","title":"Дубляж"}}]},
            {"TrackerId":"rutor.info","Title":"Круг (2022) 1080p AV1 | Русский дубляж","InfoHash":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","Seeders":150},
            {"Tracker":"megapeer","Title":"Круг 720p HEVC","MagnetUri":"magnet:?xt=urn:btih:cccccccccccccccccccccccccccccccccccccccc","languages":["eng","rus"],"info":{"voices":["MVO"],"name":"Круг","relased":2022},"Seeders":22},
            {"Tracker":"rutor","Title":"Круг (2022) 1080p AVC | RUS DUB","InfoHash":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","Seeders":13},
            {"Tracker":"rutor","Title":"Круг (2022) 1080p AVC | RUS DUB","InfoHash":"dddddddddddddddddddddddddddddddddddddddd","Seeders":0},
            {"Tracker":"rutor","Title":"Круг (2022) | RUS DUB","Link":"https://invalid.local/download"}
        ]}"#;
        let mut rows = decode(index.as_bytes(), &movie()).unwrap();
        rows.sort_by(|a, b| compare(a, b, true));
        assert_eq!(rows.len(), 4);
        let hit = &rows[0];
        assert_eq!(hit.id, "local_FbU2DD14LSiIsV-ezwWeMVnhy2dT-MVALEYo2iVrixQ");
        assert_eq!(
            (
                hit.provider.as_str(),
                hit.audio.as_str(),
                hit.bytes,
                hit.codec.as_str(),
                hit.height
            ),
            ("RuTracker.RU", "Русский дубляж", 20 << 30, "H.264", 1080)
        );
        assert_eq!(rows[1].audio, "Русский многоголосый");
        assert_eq!(rows[2].codec, "AV1");
        assert_eq!(rows[3].seeds, 0);
    }

    fn row(key: &str, seeds: i32) -> Release {
        Release {
            key: key.into(),
            seeds,
            audio: "Русская озвучка".into(),
            ..Default::default()
        }
    }
    fn reply(rows: Vec<Release>) -> Lookup<'static> {
        async move { Ok(rows) }.boxed()
    }

    #[tokio::test]
    async fn dedup_veto_and_partial_timeout() {
        let veto = Release {
            key: "c".into(),
            no_russian_audio: true,
            ..Default::default()
        };
        for reverse in [true, false] {
            let mut sources = vec![
                reply(vec![row("a", 2), row("c", 4)]),
                reply(vec![row("a", 5), veto.clone()]),
                async { Err(()) }.boxed(),
                std::future::pending().boxed(),
            ];
            if reverse {
                sources.reverse()
            }
            let (rows, status) =
                collect(sources, 0, false, Duration::from_millis(20), Duration::ZERO)
                    .await
                    .unwrap();
            assert_eq!(rows, vec![row("a", 5)]);
            assert_eq!((status.completed, status.total), (2, 4));
        }
        assert!(collect(
            vec![async { Err(()) }.boxed()],
            1,
            false,
            Duration::from_secs(1),
            Duration::ZERO
        )
        .await
        .is_err());
    }

    #[tokio::test]
    async fn cancel_optional_work_only_after_primary_and_grace() {
        let ready = reply(vec![row("a", 2), row("b", 1), row("c", 8)]);
        let extra = async {
            tokio::time::sleep(Duration::from_millis(30)).await;
            Ok(vec![row("d", 4)])
        }
        .boxed();
        let stalled = std::future::pending().boxed();
        let (rows, status) = tokio::time::timeout(
            Duration::from_secs(1),
            collect(
                vec![ready, extra, stalled],
                2,
                false,
                Duration::from_secs(5),
                Duration::from_millis(5),
            ),
        )
        .await
        .unwrap()
        .unwrap();
        assert_eq!(rows.len(), 4);
        assert_eq!((status.completed, status.total), (2, 3));
    }

    #[tokio::test]
    async fn private_index_and_redirect() {
        use axum::{response::Redirect, routing::get, Router};
        let app = Router::new()
            .route(
                "/api/v2.0/indexers/all/results",
                get(|uri: axum::http::Uri| async move {
                    if uri.query().unwrap().contains("is_serial=2") {
                        Ok(r#"{"Results":[]}"#)
                    } else {
                        Err(Redirect::temporary("/redirect"))
                    }
                }),
            )
            .route("/redirect", get(|| async { r#"{"Results":[]}"# }));
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let origin = format!("http://{}", listener.local_addr().unwrap());
        let task = tokio::spawn(async move { axum::serve(listener, app).await.unwrap() });
        assert!(search(&origin, &movie()).await.is_err());
        let (_, status) = search(
            &origin,
            &Query {
                season: 1,
                episode: 3,
                ..movie()
            },
        )
        .await
        .unwrap();
        assert_eq!((status.completed, status.total), (1, 1));
        task.abort()
    }
}
