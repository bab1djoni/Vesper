//! StudioMir publishes a JSON playlist in the series page's tsmp player.
use super::{decode, normalize, Error, Http, Query, Stream};
use regex::Regex;
use scraper::{ElementRef, Html, Selector};
use serde_json::Value;
use std::{collections::HashMap, sync::LazyLock};
use url::form_urlencoded;

const API: &str = "https://api.studiomir.club/api/main";
const SITE: &str = "https://studiomir.club";
const MAX_SEARCH: usize = 512 << 10;
const MAX_PAGE: usize = 1 << 20;
const MAX_PLAYER: usize = 256 << 10;

static LINK: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\A/anime/([1-9][0-9]{0,7})-[a-z0-9-]{1,190}\z").unwrap());
static SEASON: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?i)\b(?:сезон|season)\s*([0-9]{1,2})\b|\b([0-9]{1,2})\s*(?:-?й|-?ый|-?ой)?\s+сезон\b|\b([0-9]{1,2})\s*(?:st|nd|rd|th)?\s+season\b|第\s*([0-9]{1,2})\s*期"
).unwrap()
});
static PLAYER: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\bnew\s+Playerjs\s*\(").unwrap());
static TSMP: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r#"(?:\bid|["']id["'])\s*:\s*["']tsmp["']"#).unwrap());
static FILES: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r#"(?:\bfile\b|["']file["'])\s*:\s*\["#).unwrap());
static EPISODE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\AСерия\s+0*([1-9][0-9]{0,3})\z").unwrap());
static HLS: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"\A\[([0-9]{3,4})p\](https://nero\.studiomir\.club/animes/vids/encoded/([1-9][0-9]{0,7})/([1-9][0-9]{0,7})/hls/(720|1080|4k)/[0-9a-f]{32}_(720|1080|4k)\.m3u8)\z"
).unwrap()
});

fn compact(s: &str) -> String {
    s.split_whitespace().collect::<Vec<_>>().join(" ")
}

fn text(el: ElementRef<'_>) -> String {
    compact(&el.text().collect::<String>())
}

fn season<'a>(names: impl IntoIterator<Item = &'a str>) -> Option<i32> {
    let mut found = 0;
    for name in names {
        for c in SEASON.captures_iter(name) {
            let n = c
                .iter()
                .skip(1)
                .flatten()
                .next()?
                .as_str()
                .parse::<i32>()
                .ok()?;
            if n == 0 || (found != 0 && found != n) {
                return None;
            }
            found = n;
        }
    }
    Some(found)
}

struct Card {
    path: String,
    id: i32,
    title: String,
}

fn candidates(body: &str, names: &[String; 2]) -> Option<Vec<Card>> {
    let response: Value = serde_json::from_str(body).ok()?;
    let html = Html::parse_fragment(response["content"].as_str()?);
    let links = Selector::parse("a.m-ani-ti[href]").unwrap();
    let heading = Selector::parse("h2").unwrap();
    let mut cards = Vec::new();
    for (i, link) in html.select(&links).enumerate() {
        if i >= 60 {
            return None;
        }
        let href = link.attr("href")?.trim();
        let path = href.strip_prefix(SITE).unwrap_or(href);
        let Some(m) = LINK.captures(path) else {
            continue;
        };
        let Some(title) = link.select(&heading).next().map(text) else {
            continue;
        };
        if !(1..=300).contains(&title.encode_utf16().count())
            || cards.iter().any(|c: &Card| c.path == path)
        {
            continue;
        }
        cards.push(Card {
            path: path.to_owned(),
            id: m[1].parse().ok()?,
            title: normalize(&title),
        });
    }
    let exact = |c: &Card| !c.title.is_empty() && names.contains(&c.title);
    if cards.iter().any(exact) {
        cards.retain(exact);
    }
    (cards.len() <= 4).then_some(cards)
}

fn subtitles(key: &str, value: &str) -> bool {
    (key.contains("озвуч") || key == "перевод" || key.starts_with("перевод "))
        && [
            "субтитр",
            "сабы",
            "сабов",
            "оригинал",
            "японск",
            "без озвуч",
            "subtitle",
        ]
        .iter()
        .any(|word| value.to_lowercase().contains(word))
}

fn metadata_matches(html: &Html, year: i32) -> bool {
    let labels = Selector::parse("b").unwrap();
    let mut values = HashMap::new();
    for span in html.select(&Selector::parse("span.ani-full-info-con").unwrap()) {
        let Some(label) = span.select(&labels).next().map(text) else {
            continue;
        };
        let key = label.trim_end_matches(':').trim().to_lowercase();
        if key.is_empty() {
            continue;
        }
        let full = text(span);
        let value = full
            .split_once(':')
            .map(|(_, v)| v)
            .or_else(|| full.strip_prefix(&label))
            .unwrap_or_default()
            .trim();
        if subtitles(&key, value)
            || values
                .insert(key, value.to_owned())
                .is_some_and(|old| old != value)
        {
            return false;
        }
    }
    if !values.get("год").is_some_and(|v| *v == year.to_string()) {
        return false;
    }
    if let Some(kind) = values.get("тип") {
        let kind = kind.to_lowercase();
        if [
            "фильм",
            "movie",
            "полнометраж",
            "субтитр",
            "subtitle",
            "сабы",
        ]
        .iter()
        .any(|word| kind.contains(word))
        {
            return false;
        }
    }
    for strong in html.select(&Selector::parse("strong").unwrap()) {
        let key = normalize(&text(strong));
        if matches!(key.as_str(), "озвучка" | "перевод") {
            let next = strong
                .parent()
                .and_then(|p| p.next_siblings().find_map(ElementRef::wrap));
            if next.is_some_and(|el| subtitles(&key, &text(el))) {
                return false;
            }
        }
    }
    true
}

fn alternative_titles(html: &Html) -> Vec<String> {
    let mut names = vec![];
    if let Some(alt) = html
        .select(&Selector::parse("span.ani-full-name-alt").unwrap())
        .next()
    {
        let mut line = String::new();
        for child in alt.descendants() {
            if child.value().as_element().is_some_and(|e| e.name() == "br") {
                names.push(compact(&line));
                if names.len() >= 4 {
                    return vec![];
                }
                line.clear();
            } else if let Some(t) = child.value().as_text() {
                line.push_str(t);
            }
        }
        names.push(compact(&line));
        names.retain(|name| (1..=300).contains(&name.encode_utf16().count()));
    }
    names
}

fn page_matches(page: &str, names: &[String; 2], year: i32, expected: i32) -> bool {
    let html = Html::parse_document(page);
    let selector = Selector::parse("h2.ani-full-name-ru").unwrap();
    let mut titles = html.select(&selector);
    let Some(title) = titles.next().map(text) else {
        return false;
    };
    if titles.next().is_some()
        || !(1..=300).contains(&title.encode_utf16().count())
        || !metadata_matches(&html, year)
    {
        return false;
    }
    let alt = alternative_titles(&html);
    if normalize(&title) != names[0]
        && (names[1].is_empty() || !alt.iter().any(|s| normalize(s) == names[1]))
    {
        return false;
    }
    season(std::iter::once(title.as_str()).chain(alt.iter().map(String::as_str)))
        .is_some_and(|s| s.max(1) == expected)
}

// Find the end of one literal, ignoring brackets in quoted filenames and descriptions.
fn block(s: &str, open: u8, close: u8) -> Option<&str> {
    if s.as_bytes().first() != Some(&open) {
        return None;
    }
    let (mut depth, mut quote, mut escape) = (0, 0, false);
    for (i, c) in s.bytes().take(MAX_PLAYER).enumerate() {
        if quote != 0 {
            if escape {
                escape = false;
            } else if c == b'\\' {
                escape = true;
            } else if c == quote {
                quote = 0;
            }
        } else if matches!(c, b'\'' | b'"' | 96) {
            quote = c;
        } else if c == open {
            depth += 1;
        } else if c == close {
            depth -= 1;
            if depth == 0 {
                return Some(&s[..=i]);
            }
        }
    }
    None
}

fn episode_file(html: &str, episode: i32) -> Option<String> {
    let mut player = None;
    for (i, m) in PLAYER.find_iter(html).enumerate() {
        if i >= 8 {
            return None;
        }
        let obj = block(html[m.end()..].trim_start(), b'{', b'}')?;
        if TSMP.is_match(obj) && player.replace(obj).is_some() {
            return None;
        }
    }
    let obj = player?;
    let mut arrays = FILES.find_iter(obj);
    let array = block(&obj[arrays.next()?.end() - 1..], b'[', b']')?;
    if arrays.next().is_some() {
        return None;
    }
    let rows: Vec<Value> = serde_json::from_str(array).ok()?;
    if rows.len() > 500 || rows.iter().any(|r| !r.is_object()) {
        return None;
    }
    let mut hits = rows.iter().filter(|row| {
        row["title"]
            .as_str()
            .and_then(|title| EPISODE.captures(title.trim()))
            .and_then(|m| m[1].parse::<i32>().ok())
            == Some(episode)
    });
    let field = hits.next()?["file"].as_str()?;
    if hits.next().is_some() || field.len() > 8192 || field.split(',').count() > 8 {
        return None;
    }
    Some(field.to_owned())
}

fn playlist(page: &str, id: i32, episode: i32) -> Vec<Stream> {
    let Some(files) = episode_file(page, episode) else {
        return vec![];
    };
    let mut options = vec![];
    for part in files.split(',') {
        let Some(c) = HLS.captures(part.trim()) else {
            continue;
        };
        let height = match &c[5] {
            "720" => 720,
            "1080" => 1080,
            "4k" => 2160,
            _ => continue,
        };
        if c[1].parse().ok() != Some(height)
            || c[3].parse().ok() != Some(id)
            || c[4].parse().ok() != Some(episode)
            || c[5] != c[6]
        {
            continue;
        }
        options.push(Stream::new(height, &c[2], "Студия МИР"));
    }
    options.sort_by(|a, b| b.height.cmp(&a.height).then_with(|| a.url.cmp(&b.url)));
    options.dedup_by(|a, b| a.url == b.url);
    options
}

pub(super) async fn resolve(http: &Http, q: &Query) -> Result<Vec<Stream>, Error> {
    if !(1..=99).contains(&q.season)
        || !(1..=9999).contains(&q.episode)
        || !(1900..=2100).contains(&q.year)
    {
        return Ok(vec![]);
    }
    let title = compact(&decode(&q.title));
    let mut original = compact(&decode(&q.original));
    if original.is_empty() || original.encode_utf16().count() > 180 {
        original.clone_from(&title);
    }
    let names = [normalize(&title), normalize(&original)];
    if names[0].is_empty() || title.encode_utf16().count() > 180 {
        return Ok(vec![]);
    }
    let Some(marker) = season([title.as_str(), original.as_str()]) else {
        return Ok(vec![]);
    };
    if q.season > 1 && marker > 0 && q.season != marker {
        return Ok(vec![]);
    }
    // A TV history entry can disagree with the season of the current card.
    // Older cards used 1 as a fallback even when the title names another season.
    if let Some(declared) = q.declared_season {
        let matches = match declared {
            0 => q.season == marker.max(1),
            1 => q.season == 1 || q.season == marker,
            2..=99 => q.season == declared,
            _ => false,
        };
        if !matches {
            return Ok(vec![]);
        }
    }
    let expected = q.season.max(marker);
    for (i, name) in [title, original].into_iter().enumerate() {
        if i == 1 && (names[0] == names[1] || names[1].is_empty()) {
            break;
        }
        let encoded = form_urlencoded::Serializer::new(String::new())
            .append_pair("aniSeName", &name)
            .finish()
            .replace('+', "%20");
        let body = http
            .post(
                API,
                &format!("{encoded}&filters=&page=1&scrWdt=1920"),
                MAX_SEARCH,
            )
            .await?;
        let Some(cards) = candidates(&body, &names) else {
            return Ok(vec![]);
        };
        let mut matched = None;
        for card in cards {
            let page = http.get(&format!("{SITE}{}", card.path), MAX_PAGE).await?;
            if page_matches(&page, &names, q.year, expected)
                && matched.replace((page, card.id)).is_some()
            {
                return Ok(vec![]);
            }
        }
        // An unavailable episode on a matching page is not a search miss.
        if let Some((page, id)) = matched {
            return Ok(playlist(&page, id, q.episode));
        }
    }
    Ok(vec![])
}

#[cfg(test)]
mod tests;
