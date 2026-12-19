//! OK exposes direct MP4 files and separate HLS metadata. Match by quality key,
//! never by list position, then verify the initial MP4 bytes for each option.
use super::{
    http::https,
    normalize,
    rutube::{excluded, heights, off_runtime, query, voice},
    Error, Http, Query, Source, Stream,
};
use futures_util::future::join_all;
use percent_encoding::{utf8_percent_encode, NON_ALPHANUMERIC};
use regex::Regex;
use scraper::{Html, Selector};
use serde_json::Value;
use std::{collections::HashSet, sync::LazyLock};
use url::Url;

#[cfg(test)]
mod tests;

static PACK: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?i)\b(?:все серии|сборник|серии|все сезоны|часть|клип|тизер|фрагмент)\b|(?:серия\s*)?[0-9]+\s*[-–—+]\s*[0-9]+\s*(?:серии|серия|$)"
).unwrap()
});
const MAX_PAGE: usize = 3 << 20;

fn pair(a: &str, b: &str, label: &str, value: i32) -> bool {
    a == label && b.parse::<i32>() == Ok(value) || b == label && a.parse::<i32>() == Ok(value)
}

fn matches(q: &Query, raw: &str, seconds: i32) -> bool {
    let duration = if q.series() {
        300..=10800
    } else {
        2400..=21600
    };
    if !duration.contains(&seconds) || excluded(raw) || PACK.is_match(raw) {
        return false;
    }
    let text = normalize(raw);
    for name in [&q.title, &q.original] {
        let prefix = normalize(name);
        if prefix.is_empty() {
            continue;
        }
        let Some(rest) = text.strip_prefix(&prefix).and_then(|s| s.strip_prefix(' ')) else {
            continue;
        };
        if !q.series() {
            let year = rest
                .strip_prefix("фильм ")
                .unwrap_or(rest)
                .split(' ')
                .next()
                .unwrap_or_default();
            if q.year > 0
                && year == q.year.to_string()
                && !rest.contains("сезон")
                && !rest.contains("серия")
            {
                return true;
            }
        } else {
            let tokens: Vec<_> = rest.split(' ').take(5).collect();
            if tokens.len() >= 4
                && pair(tokens[0], tokens[1], "сезон", q.season)
                && pair(tokens[2], tokens[3], "серия", q.episode)
                && tokens
                    .get(4)
                    .is_none_or(|next| next.parse::<i32>().is_err())
            {
                return true;
            }
        }
    }
    false
}

fn digits(s: &str) -> bool {
    !s.is_empty() && s.bytes().all(|c| c.is_ascii_digit())
}

fn clock(text: &str) -> Option<i32> {
    let parts: Vec<_> = text.trim().split(':').collect();
    let (h, m, s) = match *parts.as_slice() {
        [m, s] => ("0", m, s),
        [h, m, s] => (h, m, s),
        _ => return None,
    };
    if h.len() > 2 || m.len() != 2 || s.len() != 2 || ![h, m, s].into_iter().all(digits) {
        return None;
    }
    let (h, m, s) = (
        h.parse::<i32>().ok()?,
        m.parse::<i32>().ok()?,
        s.parse::<i32>().ok()?,
    );
    (m < 60 && s < 60).then_some((h * 60 + m) * 60 + s)
}

fn candidate(q: &Query, title: &str, path: &str, seconds: i32) -> Option<Source> {
    let key = path.strip_prefix("/video/")?.split('?').next()?;
    if !digits(key) || key.len() > 20 || !matches(q, title, seconds) {
        return None;
    }
    Some(Source {
        provider: "ok".into(),
        key: key.into(),
        voice: voice(title).into(),
        seconds,
        ..Source::default()
    })
}

fn video_props(q: &Query, doc: &Html) -> Option<Vec<Source>> {
    let selector = Selector::parse("video-search-result[data-props]").unwrap();
    let props = doc.select(&selector).next()?.attr("data-props")?;
    let data: Value = serde_json::from_str(props).ok()?;
    let rows = data["videos"]["list"].as_array()?;
    Some(
        rows.iter()
            .take(23)
            .filter_map(|row| {
                let movie = &row["movie"];
                if movie["blocked"] != false
                    || row["warning"] == true
                    || row["wait"] == true
                    || row["loading"] == true
                {
                    return None;
                }
                let title = row["name"].as_str()?;
                let path = row["openMovieLink"].as_str()?;
                let seconds = i32::try_from(movie["duration"].as_u64()? / 1000).ok()?;
                let source = candidate(q, title, path, seconds)?;
                (movie["id"] == source.key && movie["title"] == title).then_some(source)
            })
            .collect(),
    )
}

fn html_cards(q: &Query, doc: &Html) -> Vec<Source> {
    // In horizontal results the duration is inside the thumbnail, but the
    // title and link are in a sibling. Keep both bound to one search result.
    let wrapper = Selector::parse(".video_search_result_video-card").unwrap();
    let cards = if doc.select(&wrapper).next().is_some() {
        wrapper
    } else {
        Selector::parse(r#"[tsid="movie-card"]"#).unwrap()
    };
    let headline = Selector::parse("h3.video_search_result_name[title]").unwrap();
    let href = Selector::parse("a[href]").unwrap();
    let clock_text = Selector::parse(".video-card_duration").unwrap();
    doc.select(&cards)
        .take(23)
        .filter_map(|card| {
            let heading = card.select(&headline).next()?;
            let title = heading.attr("title")?;
            let path = heading.select(&href).next()?.attr("href")?;
            let seconds = clock(&card.select(&clock_text).next()?.text().collect::<String>())?;
            candidate(q, title, path, seconds)
        })
        .collect()
}

fn candidates(q: &Query, body: &str) -> Vec<Source> {
    let doc = Html::parse_document(body);
    let mut list = video_props(q, &doc).unwrap_or_else(|| html_cards(q, &doc));
    list.sort_by_key(|s| off_runtime(q, s.seconds));
    // Prefer a second voice before trying an alternative publication of the first.
    let mut ids = HashSet::new();
    let mut voices = HashSet::new();
    list.retain(|s| ids.insert(s.key.clone()));
    let (first, rest): (Vec<_>, Vec<_>) = list
        .into_iter()
        .partition(|s| voices.insert(normalize(&s.voice)));
    first.into_iter().chain(rest).take(3).collect()
}

pub(super) async fn find(http: &Http, q: &Query) -> Result<Vec<Source>, Error> {
    if !q.series() && q.year <= 0 {
        return Ok(vec![]);
    }
    let term = if q.series() {
        query(q)
    } else {
        format!("{} {}", q.title, q.year)
    };
    let url = format!(
        "https://ok.ru/video/search?st.v.sq={}",
        utf8_percent_encode(&term, NON_ALPHANUMERIC)
    );
    Ok(candidates(q, &http.get(&url, MAX_PAGE).await?))
}

fn cdn(raw: &str) -> Option<Url> {
    if raw.len() > 4096 || !https(raw) {
        return None;
    }
    let url = Url::parse(raw).ok()?;
    let node = url
        .domain()?
        .strip_prefix("vd")?
        .strip_suffix(".okcdn.ru")?;
    digits(node).then_some(url)
}

fn is_file(raw: &str) -> bool {
    let Some(url) = cdn(raw) else { return false };
    if url.path() != "/"
        || !raw.starts_with("https://")
        || !raw[8..]
            .split_once('/')
            .is_some_and(|(_, path)| path.starts_with('?'))
    {
        return false;
    }
    let mut required = HashSet::new();
    for (key, value) in url.query_pairs() {
        let valid = match key.as_ref() {
            "id" | "expires" => digits(&value),
            "sig" => !value.trim().is_empty(),
            _ => continue,
        };
        if !valid || !required.insert(key) {
            return false;
        }
    }
    required.len() == 3
}

struct Player {
    master: String,
    files: Vec<(String, String)>,
    studio: String,
    seconds: i32,
}

fn player(q: &Query, s: &Source, html: &str) -> Option<Player> {
    let doc = Html::parse_document(html);
    let selector = Selector::parse("[data-options]").unwrap();
    let player_id = format!("VideoPopup_player_{}", s.key);
    let players = doc
        .select(&selector)
        .filter_map(|el| el.attr("data-options"))
        .filter(|raw| raw.contains(&player_id));
    for raw in players.take(6) {
        let root: Value = serde_json::from_str(raw).ok()?;
        if root["playerId"] != player_id {
            continue;
        }
        let data = &root["flashvars"]["metadata"];
        let movie = &data["movie"];
        let seconds = movie["duration"].as_str()?.parse::<i32>().ok()?;
        let title = movie["title"].as_str()?;
        let studio = voice(title);
        if !matches!(data["provider"].as_str(), Some("UPLOADED_ODKL" | "PARTNER"))
            || data.get("drm").is_some()
            || data["blocked"] == true
            || data["isPaid"] == true
            || movie["id"] != s.key
            || movie["status"] != "OK"
            || movie["isLive"] != false
            || movie["notPublished"] != false
            || movie["isClip"] == true
            || movie["isPaid"] == true
            || !matches(q, title, seconds)
            || (s.seconds != 0 && seconds.abs_diff(s.seconds) > 5)
            || (!s.voice.is_empty() && s.voice.to_lowercase() != studio.to_lowercase())
        {
            return None;
        }
        let master = data["hlsManifestUrl"].as_str()?;
        if !cdn(master)?.path().ends_with(".m3u8") {
            return None;
        }
        let files: Vec<_> = data["videos"]
            .as_array()?
            .iter()
            .take(10)
            .filter_map(|file| {
                let url = file["url"].as_str()?;
                let key = file["name"].as_str()?;
                (file["disallowed"] == false && is_file(url))
                    .then(|| (key.to_owned(), url.to_owned()))
            })
            .collect();
        return (!files.is_empty()).then(|| Player {
            master: master.into(),
            studio: studio.into(),
            seconds,
            files,
        });
    }
    None
}

pub(super) async fn extract(http: &Http, q: &Query, s: &Source) -> Result<Vec<Stream>, Error> {
    if s.key.len() > 20 || !digits(&s.key) {
        return Ok(vec![]);
    }
    let page = format!("https://ok.ru/video/{}", s.key);
    for attempt in 0..=1 {
        let Some(data) = player(q, s, &http.get(&page, MAX_PAGE).await?) else {
            return Ok(vec![]);
        };
        let playlist = match http.get(&data.master, 1 << 20).await {
            Err(Error::Status(400 | 410)) if attempt == 0 => continue,
            result => result?,
        };
        let sizes = heights(&playlist);
        let probes = data.files.iter().filter_map(|(name, url)| {
            let height = *sizes.get(name.as_str())?;
            Some(async move { (height, url, http.probe(url, None).await) })
        });
        let mut streams = Vec::new();
        let mut seen = HashSet::new();
        for (height, url, probe) in join_all(probes).await {
            match probe {
                Ok(true) if seen.insert(height) => {
                    let mut stream = Stream::new(height, url.as_str(), data.studio.as_str());
                    stream.seconds = data.seconds;
                    streams.push(stream);
                }
                Err(Error::Legal | Error::Status(451)) => return Err(Error::Legal),
                _ => {}
            }
        }
        streams.sort_by_key(|s| std::cmp::Reverse(s.height));
        return Ok(streams);
    }
    Ok(vec![])
}
