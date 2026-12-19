//! Public film collections and publication hints. Only confirmed RUTUBE/OK keys
//! from the mobile catalog can reach the player-specific extractors.
use super::{http::https, normalize, rutube, Error, Http, Query, Source, Stream};
use regex::Regex;
use scraper::{Html, Selector};
use serde_json::Value;
use std::collections::{BTreeMap, HashSet};
use std::sync::LazyLock;
use url::Url;

mod mobile;

const LIMIT: usize = 3 << 20;
const COMMONS: &str =
    "https://commons.wikimedia.org/w/api.php?action=query&format=json&prop=videoinfo&";
static ID: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^[A-Za-z0-9][A-Za-z0-9_.-]{0,99}$").unwrap());
static LICENSE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^https?://creativecommons\.org/(?:publicdomain/(?:zero|mark)/1\.0|licenses/(?:publicdomain|by(?:-nc)?(?:-sa|-nd)?/[1-4]\.0))/?$").unwrap()
});
static SERVER: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^(?:dn|ia)[0-9]{5,8}(?:\.[a-z]{2})?\.archive\.org$").unwrap());

fn encode(text: &str) -> String {
    use percent_encoding::{utf8_percent_encode, NON_ALPHANUMERIC};
    const ESCAPE: &percent_encoding::AsciiSet = &NON_ALPHANUMERIC
        .remove(b'.')
        .remove(b'-')
        .remove(b'_')
        .remove(b'~');
    utf8_percent_encode(text, ESCAPE).to_string()
}
fn text(v: &Value) -> &str {
    v.as_str().unwrap_or("")
}
fn id(v: &Value) -> String {
    v.as_u64()
        .map(|n| n.to_string())
        .unwrap_or_else(|| text(v).to_owned())
}
fn number(v: &Value) -> i32 {
    id(v).parse().unwrap_or_default()
}
fn duration(v: &Value) -> f64 {
    v.as_f64()
        .or_else(|| text(v).parse().ok())
        .unwrap_or_default()
}
fn list(v: &Value) -> &[Value] {
    v.as_array().map(Vec::as_slice).unwrap_or_default()
}
async fn read(http: &Http, url: &str) -> Result<Value, Error> {
    Ok(serde_json::from_str(&http.get(url, LIMIT).await?)?)
}
fn titles(q: &Query) -> impl Iterator<Item = String> + '_ {
    [&q.original, &q.title]
        .into_iter()
        .map(|s| normalize(s))
        .filter(|n| !n.is_empty() && n.chars().count() <= 200)
}
fn licensed(row: &Value, q: &Query) -> bool {
    let name = normalize(text(&row["title"]));
    LICENSE.is_match(text(&row["licenseurl"]))
        && titles(q).any(|s| name == s || name == format!("{s} {}", q.year))
}
async fn archive(http: &Http, q: &Query) -> Result<Vec<Source>, Error> {
    let mut terms: Vec<_> = titles(q).map(|name| format!("title:\"{name}\"")).collect();
    terms.dedup();
    if terms.is_empty() {
        return Ok(vec![]);
    }
    let search = format!(
        "({}) AND year:{} AND mediatype:movies AND collection:feature_films",
        terms.join(" OR "),
        q.year
    );
    let response=read(http,&format!("https://archive.org/advancedsearch.php?q={}&fl[]=identifier&fl[]=title&fl[]=year&fl[]=licenseurl&rows=25&output=json",encode(&search))).await?;
    let mut keys: Vec<_> = list(&response["response"]["docs"])
        .iter()
        .take(25)
        .filter(|v| number(&v["year"]) == q.year && licensed(v, q))
        .map(|v| text(&v["identifier"]))
        .filter(|key| ID.is_match(key))
        .collect();
    keys.sort_unstable_by(|a, b| b.cmp(a));
    keys.dedup();
    Ok(keys
        .into_iter()
        .take(3)
        .map(|key| Source {
            provider: "archive".into(),
            key: key.into(),
            ..Default::default()
        })
        .collect())
}

async fn archive_streams(http: &Http, q: &Query, key: &str) -> Result<Vec<Stream>, Error> {
    if !ID.is_match(key) {
        return Ok(vec![]);
    }
    let doc = read(http, &format!("https://archive.org/metadata/{key}")).await?;
    let info = &doc["metadata"];
    let host = text(&doc["d1"]);
    let dir = text(&doc["dir"]);
    let prefix = dir
        .strip_prefix('/')
        .and_then(|s| s.strip_suffix(&format!("/items/{key}")))
        .unwrap_or("");
    if info["identifier"] != key
        || info["mediatype"] != "movies"
        || !licensed(info, q)
        || text(&info["date"]).split('-').next() != Some(q.year.to_string().as_str())
        || info.get("require_auth").is_some()
        || info.get("access-restricted-item").is_some()
        || doc.get("is_dark").is_some()
        || !SERVER.is_match(host)
        || !(1..=3).contains(&prefix.len())
        || !prefix.bytes().all(|c| c.is_ascii_digit())
    {
        return Ok(vec![]);
    }
    let mut candidates = vec![];
    let mut longest = 0_f64;
    for file in list(&doc["files"]) {
        let name = text(&file["name"]);
        let height = number(&file["height"]);
        let seconds = duration(&file["length"]);
        let size = id(&file["size"]).parse::<u64>().unwrap_or_default();
        if !name.to_ascii_lowercase().ends_with(".mp4")
            || name.chars().count() > 255
            || name.contains(['/', '\\'])
            || name.chars().any(char::is_control)
            || file.get("private").is_some()
            || rutube::excluded(name)
            || !(1..=4320).contains(&height)
            || !(2400.0..=21600.0).contains(&seconds)
            || !(17..=64 << 30).contains(&size)
        {
            continue;
        }
        longest = longest.max(seconds);
        candidates.push((height, seconds, name, size));
    }
    let mut seen = HashSet::new();
    candidates.sort_by_key(|row| std::cmp::Reverse(row.0));
    let probes = candidates
        .into_iter()
        .filter(|(h, s, ..)| longest - s <= 30.0 && seen.insert(*h))
        .take(6)
        .map(|(h, _, name, size)| {
            let url = format!("https://{host}{dir}/{}", encode(name));
            async move {
                match http.probe(&url, Some(size)).await {
                    Ok(true) => Ok(Some(Stream::new(h, url, ""))),
                    Err(Error::Legal) => Err(Error::Legal),
                    _ => Ok(None),
                }
            }
        });
    Ok(futures_util::future::try_join_all(probes)
        .await?
        .into_iter()
        .flatten()
        .collect())
}

fn video<'a>(page: &'a Value, q: &Query, key: &str) -> Option<&'a Value> {
    if number(&page["ns"]) != 6 || id(&page["pageid"]) != key || !valid_page_id(key) {
        return None;
    }
    let file = text(&page["title"]).strip_prefix("File:")?;
    let name = normalize(file.strip_suffix(".webm")?);
    if !titles(q)
        .any(|s| name == format!("{s} {}", q.year) || name == format!("{s} {} film", q.year))
    {
        return None;
    }
    let [info] = list(&page["videoinfo"]) else {
        return None;
    };
    (2400.0..=21600.0)
        .contains(&duration(&info["duration"]))
        .then_some(info)
}
fn valid_page_id(key: &str) -> bool {
    (1..=18).contains(&key.len())
        && !key.starts_with('0')
        && key.bytes().all(|c| c.is_ascii_digit())
}
async fn commons(http: &Http, q: &Query) -> Result<Vec<Source>, Error> {
    let mut files = vec![];
    for s in [&q.original, &q.title] {
        let name = s.split_whitespace().collect::<Vec<_>>().join(" ");
        if name.is_empty() || name.contains('|') || name.chars().count() > 200 {
            continue;
        }
        for suffix in [
            format!("({})", q.year),
            format!("({} film)", q.year),
            q.year.to_string(),
        ] {
            let file = format!("File:{name} {suffix}.webm");
            if !files.contains(&file) {
                files.push(file);
            }
        }
    }
    if files.is_empty() {
        return Ok(vec![]);
    }
    let reply = read(
        http,
        &format!(
            "{COMMONS}viprop=size&redirects=1&titles={}",
            encode(&files.join("|"))
        ),
    )
    .await?;
    let mut rows = vec![];
    if let Some(pages) = reply["query"]["pages"].as_object() {
        for (key, page) in pages {
            if let Some(v) = video(page, q, key) {
                rows.push((
                    number(&v["height"]),
                    Source {
                        key: key.clone(),
                        provider: "commons".into(),
                        seconds: duration(&v["duration"]) as i32,
                        ..Default::default()
                    },
                ));
            }
        }
    }
    rows.sort_by_key(|r| std::cmp::Reverse(r.0));
    Ok(rows.into_iter().take(3).map(|r| r.1).collect())
}
async fn commons_streams(http: &Http, q: &Query, s: &Source) -> Result<Vec<Stream>, Error> {
    if !valid_page_id(&s.key) {
        return Ok(vec![]);
    }
    let reply = read(
        http,
        &format!("{COMMONS}viprop=url%7Csize%7Cderivatives&pageids={}", s.key),
    )
    .await?;
    let Some(info) = video(&reply["query"]["pages"][&s.key], q, &s.key) else {
        return Ok(vec![]);
    };
    if (duration(&info["duration"]) - f64::from(s.seconds)).abs() > 2.0 {
        return Ok(vec![]);
    }
    let mut files = BTreeMap::new();
    let mut add = |file: &Value, field: &str| {
        let height = number(&file["height"]);
        let raw = text(&file[field]);
        if !(1..=4320).contains(&height) || !https(raw) {
            return;
        }
        let Ok(mut url) = Url::parse(raw) else { return };
        if url.domain() != Some("upload.wikimedia.org")
            || !url.path().starts_with("/wikipedia/commons/")
            || !url.path().to_ascii_lowercase().ends_with(".webm")
        {
            return;
        }
        url.set_query(None);
        files.entry(height).or_insert(url.to_string());
    };
    for file in list(&info["derivatives"]) {
        if text(&file["type"]).split(';').next() == Some("video/webm")
            && number(&file["bandwidth"]) > 0
        {
            add(file, "src");
        }
    }
    add(info, "url");
    Ok(files
        .into_iter()
        .rev()
        .take(6)
        .map(|(h, url)| Stream::new(h, url, ""))
        .collect())
}

fn studio_path(html: &str, q: &Query) -> Option<String> {
    let page = Html::parse_document(html);
    let links = Selector::parse("a.card-shiny.films-search__item").unwrap();
    let name = Selector::parse(".card-shiny__title").unwrap();
    let year = Selector::parse(".card-shiny__bottom span").unwrap();
    let path = Regex::new(r"^/cinema/films/[a-zA-Z0-9_-]+/$").unwrap();
    page.select(&links).take(20).find_map(|link| {
        let href = link.attr("href")?;
        (path.is_match(href)
            && normalize(&link.select(&name).next()?.text().collect::<String>())
                == normalize(&q.title)
            && link.select(&year).next()?.text().collect::<String>().trim() == q.year.to_string())
        .then(|| href.to_owned())
    })
}

fn studio_source(html: &str, q: &Query) -> Option<Source> {
    let page = Html::parse_document(html);
    let title = page
        .select(&Selector::parse("h1.lead-movie__title").unwrap())
        .next()?
        .text()
        .collect::<String>();
    if normalize(&title) != normalize(&q.title) {
        return None;
    }
    let field = |label: &str| -> Option<i32> {
        let pattern =
            format!(r#"{label}:</span>\s*<span class="lead-movie__item-value[^"]*">([0-9]+)"#);
        Regex::new(&pattern).ok()?.captures(html)?[1].parse().ok()
    };
    let minutes = field("Длительность")?;
    if field("Дата выхода")? != q.year || !(40..=360).contains(&minutes) {
        return None;
    }
    let movie = html
        .split_once("id=\"modal-movie-1\"")?
        .1
        .split_once("class=\"modal-video-player__video\"")?
        .0;
    if movie.len() > 8192 {
        return None;
    }
    let key = Regex::new(r#"data-tab-src="https://rutube\.ru/play/embed/([a-f0-9]{32})/""#)
        .ok()?
        .captures(movie)?[1]
        .to_owned();
    Some(Source {
        key,
        provider: "mosfilm".into(),
        channel: "Мосфильм".into(),
        seconds: minutes * 60,
        ..Default::default()
    })
}
async fn mosfilm(http: &Http, q: &Query) -> Result<Vec<Source>, Error> {
    let html = http
        .get(
            &format!("https://www.mosfilm.ru/search/?search={}", encode(&q.title)),
            LIMIT,
        )
        .await?;
    let Some(path) = studio_path(&html, q) else {
        return Ok(vec![]);
    };
    let page = http
        .get(&format!("https://www.mosfilm.ru{path}"), LIMIT)
        .await?;
    Ok(studio_source(&page, q).into_iter().collect())
}

pub(super) async fn find(http: &Http, q: &Query, p: &str) -> Result<Vec<Source>, Error> {
    if q.year <= 0 {
        return Ok(vec![]);
    }
    match p {
        "mobile" => mobile::find(http, q).await,
        _ if q.series() => Ok(vec![]),
        "archive" => archive(http, q).await,
        "commons" => commons(http, q).await,
        "mosfilm"
            if q.year >= 1924 && q.title.chars().any(|c| matches!(c, 'А'..='я' | 'ё' | 'Ё')) =>
        {
            mosfilm(http, q).await
        }
        _ => Ok(vec![]),
    }
}
pub(super) async fn extract(http: &Http, q: &Query, s: &Source) -> Result<Vec<Stream>, Error> {
    if q.series() || q.year <= 0 {
        return Ok(vec![]);
    }
    match s.provider.as_str() {
        "archive" => archive_streams(http, q, &s.key).await,
        "commons" => commons_streams(http, q, s).await,
        _ => Err(Error::Invalid),
    }
}
