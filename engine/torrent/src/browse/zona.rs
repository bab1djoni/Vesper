//! Offline CinemaWeb pages. Clients keep HTTP, caching and playback URLs.
use regex::Regex;
use scraper::{ElementRef, Html, Selector};
use serde::Serialize;
use serde_json::{json, Value};
use std::collections::{BTreeMap, HashSet};
use std::sync::LazyLock;
use url::Url;

macro_rules! css {
    ($s:literal) => {{
        static SELECTOR: LazyLock<Selector> = LazyLock::new(|| Selector::parse($s).unwrap());
        &*SELECTOR
    }};
}
macro_rules! regex {
    ($s:literal) => {{
        static PATTERN: LazyLock<Regex> = LazyLock::new(|| Regex::new($s).unwrap());
        &*PATTERN
    }};
}

mod guide;
#[cfg(test)]
mod tests;

const ORIGIN: &str = "https://w140.zona.plus";

// The desktop catalog requires verified artwork. The native Swift fallback
// and TV can show a listing before a poster has been resolved.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Profile {
    Desktop,
    Swift,
    Tv,
}

pub(super) fn handle(op: &str, request: &Value) -> Result<Value, ()> {
    let html = request["html"].as_str().ok_or(())?;
    if html.len() > 4 << 20 {
        return Err(());
    }
    let profile = match request["profile"].as_str() {
        None | Some("desktop") => Profile::Desktop,
        Some("swift") => Profile::Swift,
        Some("tv") => Profile::Tv,
        _ => return Err(()),
    };
    let doc = Html::parse_document(html);
    let root = doc.root_element();
    match op {
        "zona.list" => listing(root, html, request, profile),
        "zona.detail" => {
            let mut row = detail(root, request, profile);
            if profile == Profile::Tv {
                row["stills"] = json!(frames(root, true));
                if let Some(embed) = root
                    .select(css!("link[itemprop=embedUrl][href]"))
                    .next()
                    .and_then(|e| e.attr("href"))
                    .filter(|v| !v.is_empty())
                    .and_then(|href| Url::parse(request["web"].as_str()?).ok()?.join(href).ok())
                    .filter(|url| url.scheme() == "https" && url.as_str().len() <= 2048)
                {
                    row["embed"] = json!(embed.as_str());
                }
            }
            Ok(row)
        }
        "zona.seasons" | "zona.episodes" => guide::parse(op, root, request, profile),
        _ => Err(()),
    }
}

fn text(el: ElementRef<'_>) -> String {
    el.text()
        .flat_map(str::split_whitespace)
        .collect::<Vec<_>>()
        .join(" ")
}

fn first(root: ElementRef<'_>, selector: &Selector) -> String {
    root.select(selector).next().map(text).unwrap_or_default()
}

fn attr<'a>(root: ElementRef<'a>, selector: &Selector, name: &str) -> &'a str {
    root.select(selector)
        .next()
        .and_then(|el| el.attr(name))
        .unwrap_or_default()
}

fn capitalized(s: &str) -> String {
    let mut chars = s.trim().chars();
    match chars.next() {
        Some(first) => first.to_uppercase().chain(chars).collect(),
        None => String::new(),
    }
}

fn rating(value: &str) -> Option<f64> {
    value
        .trim()
        .replace(',', ".")
        .parse::<f64>()
        .ok()
        .filter(|n| n.is_finite())
        .map(|n| n.clamp(0.0, 10.0))
}

fn poster(root: ElementRef<'_>, profile: Profile) -> &str {
    let image = attr(root, css!("meta[itemprop=image]"), "content");
    if profile == Profile::Desktop {
        if regex!(
            r"^https://img[0-9]{1,3}\.zonapic\.com/images/film_240/[0-9]{1,8}/[0-9]{1,10}\.jpg$"
        )
        .is_match(image)
        {
            return image;
        }
    } else if image.starts_with("https://") && image.len() <= 2048 {
        return image;
    }
    ""
}

fn filters(root: ElementRef<'_>, kind: &str, profile: Profile) -> BTreeMap<String, String> {
    let mut options = BTreeMap::new();
    let selector = if kind == "genre" {
        css!("select[name=genre] option[value]")
    } else {
        css!("select[name=country] option[value]")
    };
    let prefix = format!("{kind}-");
    for option in root.select(selector).take(1000) {
        let slug = option.attr("value").unwrap_or_default();
        let Some(tail) = slug.strip_prefix(&prefix) else {
            continue;
        };
        if !regex!(r"^[a-z0-9][a-z0-9_-]{0,80}$").is_match(tail) {
            continue;
        }
        let label = option.attr("label").unwrap_or_default();
        let name = if label.is_empty() || profile == Profile::Tv {
            text(option)
        } else {
            label.split_whitespace().collect::<Vec<_>>().join(" ")
        };
        if !name.is_empty() && name.chars().count() <= 60 {
            options.insert(capitalized(&name), slug.into());
        }
    }
    options
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Card<'a> {
    path: &'a str,
    title: String,
    year: u32,
    series: bool,
    poster: &'a str,
    rating: f64,
    rating_text: String,
}

fn card(li: ElementRef<'_>, profile: Profile) -> Option<Card<'_>> {
    let link = li
        .select(if profile == Profile::Swift {
            css!("a[href^='/movies/'], a[href^='/tvseries/']")
        } else {
            css!("a.results-item")
        })
        .next()?;
    let path = link.attr("href")?;
    let pattern = if profile == Profile::Tv {
        regex!(r"^/(?:movies|tvseries)/(?:embed/)?[a-zA-Z0-9_-]+(?:/season-[0-9]{1,3})?$")
    } else {
        regex!(r"^/(?:movies|tvseries)/[a-z0-9][a-z0-9-]{0,110}$")
    };
    if !pattern.is_match(path) {
        return None;
    }
    let mut title = first(li, css!(".results-item-title"));
    let raw_year = first(li, css!(".results-item-year"));
    let mut year = raw_year.parse().unwrap_or_default();
    if profile == Profile::Desktop {
        let fallback = link.attr("title").unwrap_or_default();
        let trailing_year = regex!(r"\s*\(((?:19|20)[0-9]{2})\)\s*$");
        if title.is_empty() {
            title = trailing_year.replace(fallback, "").trim().to_owned();
        }
        if !(1900..=2099).contains(&year) {
            year = trailing_year.captures(fallback)?[1].parse().ok()?;
        }
    } else if profile == Profile::Tv {
        year = regex!(r"[0-9]{1,4}")
            .find(&raw_year)
            .and_then(|m| m.as_str().parse().ok())
            .unwrap_or_default();
    } else if year == 0 {
        return None;
    }
    if title.is_empty() || title.contains("://") || title.chars().count() > 200 {
        return None;
    }
    let poster = poster(li, profile);
    if profile == Profile::Desktop && poster.is_empty() {
        return None;
    }
    let mut rating_text = first(li, css!(".results-item-rating span"));
    if rating_text.is_empty() {
        rating_text = first(li, css!(".results-item-rating"));
    }
    let rating = rating(&rating_text).unwrap_or_else(|| {
        rating_text.clear();
        0.0
    });
    Some(Card {
        path,
        title,
        year,
        series: path.starts_with("/tvseries/"),
        poster,
        rating,
        rating_text,
    })
}

fn listing(
    root: ElementRef<'_>,
    html: &str,
    request: &Value,
    profile: Profile,
) -> Result<Value, ()> {
    let year = request["year"].as_u64().unwrap_or(0);
    let page = request["page"].as_u64().unwrap_or(1);
    let mut paths = HashSet::new();
    let mut cards: Vec<_> = root
        .select(css!("li.results-item-wrap"))
        .filter_map(|li| card(li, profile))
        .filter(|card| profile == Profile::Tv || paths.insert(card.path))
        .filter(|card| year == 0 || u64::from(card.year) == year)
        .take(1001)
        .collect();
    if cards.len() > 1000 {
        // Truncation could turn multiple candidates into a false unique hit.
        return Err(());
    }
    // A feed row has no CinemaWeb path. Artwork accepts the first exact
    // title/year/type hit, but a season guide must bind to just one series.
    if let Some(title) = request["exactTitle"].as_str() {
        let series = request["series"].as_bool().ok_or(())?;
        let normalized = super::normalized(title);
        if year == 0 || normalized.is_empty() {
            return Err(());
        }
        cards.retain(|card| card.series == series && super::normalized(&card.title) == normalized);
        if request["unique"] == true && cards.len() > 1 {
            cards.clear();
        }
        cards.truncate(1);
    }
    if profile == Profile::Tv
        && cards.is_empty()
        && root
            .select(css!(
                "form.filters, .results, .search-results, .results-list, .results-not-found"
            ))
            .next()
            .is_none()
        && !first(root, css!("title")).contains("Поиск")
    {
        return Err(());
    }
    // A nonempty page without explicit pagination is retried until the
    // provider returns no new titles.
    let more = !cards.is_empty()
        && (root
            .select(css!("link[rel=next], a[rel=next]"))
            .next()
            .is_some()
            || regex!(r"(?i)[?&](?:amp;)?page=([0-9]{1,4})")
                .captures_iter(html)
                .any(|c| c[1].parse::<u64>().is_ok_and(|n| n > page))
            || !regex!(r"(?i)\b(?:pagination|pager)\b").is_match(html));
    Ok(json!({
        "cards": cards, "hasMore": more,
        "genres": filters(root, "genre", profile),
        "countries": filters(root, "country", profile)
    }))
}

fn backdrop(root: ElementRef<'_>, profile: Profile, base: &str) -> String {
    let raw = attr(root, css!("video[poster]"), "poster");
    if raw.is_empty() {
        return String::new();
    }
    if profile == Profile::Desktop {
        if regex!(r"^https://(?:[a-z0-9-]{1,40}\.imgzona\.video/[0-9]{1,8}/[0-9]{1,10}/frame[0-9]{1,6}|img[0-9]{1,3}\.zonapic\.com/images/backdrop_(?:640|1280)/[0-9]{1,8}/[0-9]{1,10})\.jpg$").is_match(raw) {
            return raw.replace("/images/backdrop_640/", "/images/backdrop_1280/");
        }
        return String::new();
    }
    Url::parse(base)
        .and_then(|url| url.join(raw))
        .ok()
        .filter(|url| url.scheme() == "https" && url.as_str().len() <= 2048)
        .map(String::from)
        .unwrap_or_default()
}

// Preserve paragraph boundaries in desktop descriptions without recursing
// through arbitrarily nested provider markup.
fn paragraph(el: ElementRef<'_>) -> String {
    let mut raw = String::new();
    for mut node in el.descendants().skip(1) {
        if let Some(value) = node.value().as_text() {
            raw.push_str(value);
            raw.push(' ');
        }
        if node.first_child().is_some() {
            continue;
        }
        while node.id() != el.id() {
            if let Some(tag) = node.value().as_element() {
                if matches!(
                    tag.name(),
                    "br" | "p" | "div" | "li" | "h1" | "h2" | "h3" | "h4" | "h5" | "h6"
                ) {
                    raw.push('\n');
                }
            }
            if node.next_sibling().is_some() {
                break;
            }
            let Some(parent) = node.parent() else {
                break;
            };
            node = parent;
        }
    }
    let raw = regex!(r"(?i)https?://\S+").replace_all(&raw, "");
    let lines = raw
        .lines()
        .map(|line| line.split_whitespace().collect::<Vec<_>>().join(" "))
        .collect::<Vec<_>>()
        .join("\n");
    regex!(r"\n{3,}")
        .replace_all(lines.trim(), "\n\n")
        .chars()
        .take(3000)
        .collect()
}

fn synopsis(root: ElementRef<'_>, profile: Profile) -> String {
    let mut blocks: Vec<String> = Vec::new();
    for el in root.select(css!(".entity-desc-description")).take(64) {
        let block = if profile == Profile::Desktop {
            paragraph(el)
        } else {
            text(el)
        };
        if profile == Profile::Swift {
            return block;
        }
        if block.is_empty() || blocks.contains(&block) {
            continue;
        }
        if let Some(last) = blocks.last_mut() {
            if block.starts_with(&format!("{last} ")) {
                *last = block;
                continue;
            }
            if last.starts_with(&format!("{block} ")) {
                continue;
            }
        }
        blocks.push(block);
    }
    let overview = blocks.join("\n\n");
    if profile == Profile::Desktop {
        overview
            .chars()
            .take(3000)
            .collect::<String>()
            .trim_end()
            .to_owned()
    } else {
        overview
    }
}

fn labels(root: ElementRef<'_>, selector: &Selector, limit: usize) -> Vec<String> {
    let mut seen = HashSet::new();
    root.select(selector)
        .map(text)
        .map(|s| capitalized(s.trim_end_matches([',', ';', '.', ' '])))
        .filter(|s| !s.is_empty() && s.chars().count() <= 60 && seen.insert(s.to_lowercase()))
        .take(limit)
        .collect()
}

fn plain_labels(root: ElementRef<'_>, selector: &Selector, limit: usize) -> Vec<String> {
    let mut seen = HashSet::new();
    first(root, selector)
        .split([',', ';', '\n'])
        .map(capitalized)
        .filter(|s| !s.is_empty() && s.chars().count() <= 60 && seen.insert(s.to_lowercase()))
        .take(limit)
        .collect()
}

fn minutes(raw: &str) -> u32 {
    let value = if let Some(parts) =
        regex!(r"(?i)^PT(?:([0-9]{1,2})H)?(?:([0-9]{1,3})M)?(?:[0-9]+S)?$").captures(raw.trim())
    {
        let number = |n| {
            parts
                .get(n)
                .and_then(|s| s.as_str().parse::<u32>().ok())
                .unwrap_or(0)
        };
        number(1) * 60 + number(2)
    } else {
        raw.trim().parse().unwrap_or(0)
    };
    if value > 1440 {
        0
    } else {
        value
    }
}

pub(super) fn frames(doc: ElementRef<'_>, series: bool) -> Vec<String> {
    let mut items = vec![];
    if let Some(id) = doc
        .select(&Selector::parse(".entity-player:not(.promo)[data-id]").unwrap())
        .filter_map(|node| node.attr("data-id")?.parse::<u64>().ok())
        .find(|n| (1000..=9999999999).contains(n))
    {
        for i in 1..=8 {
            items.push(format!(
                "https://img-vibio.imgzona.video/{}/{id}/frame{i:05}.jpg",
                id / 1000
            ))
        }
    }
    if series {
        static IMG: LazyLock<Regex> = LazyLock::new(|| {
            Regex::new(r#"url\(\s*["']?(https://(?:img-vibio\.imgzona\.video|img[1-4]\.zonapic\.com)/([0-9]+)/([0-9]+)/bigthumb0\.jpg)["']?\s*\)"#).unwrap()
        });
        for node in doc.select(&Selector::parse(".entity-episode-img[style]").unwrap()) {
            for c in IMG.captures_iter(node.attr("style").unwrap_or_default()) {
                if c[3]
                    .parse::<u64>()
                    .is_ok_and(|id| id >= 1000 && (id / 1000).to_string() == c[2])
                {
                    items.push(c[1].into())
                }
            }
        }
    }
    let mut seen = HashSet::new();
    items.retain(|url| seen.insert(url.clone()));
    items.truncate(12);
    items
}

fn detail(root: ElementRef<'_>, request: &Value, profile: Profile) -> Value {
    let path = request["path"].as_str().unwrap_or_default();
    let base = request["web"]
        .as_str()
        .map(str::to_string)
        .unwrap_or_else(|| format!("{ORIGIN}{path}"));
    let mut title = first(root, css!(".js-title"));
    if title.is_empty() {
        title = first(root, css!("h1"));
    }
    title = regex!(r"\s+[0-9]{1,2}\+$")
        .replace(&title, "")
        .trim()
        .to_owned();
    if title.is_empty() || title.chars().count() > 200 || title.contains("://") {
        title = request["title"].as_str().unwrap_or_default().into();
    }
    let mut original = attr(root, css!("meta[itemprop=alternativeHeadline]"), "content")
        .trim()
        .to_string();
    if original.is_empty() || profile == Profile::Tv {
        original = first(root, css!("[itemprop=alternateName]"));
    }
    if profile == Profile::Desktop
        && (original.chars().count() > 180
            || original.contains("://")
            || super::normalized(&original) == super::normalized(&title))
    {
        original.clear();
    }
    let mut image = poster(root, profile);
    if image.is_empty() {
        image = request["poster"].as_str().unwrap_or_default();
    }
    let score = rating(attr(root, css!("meta[itemprop=ratingValue]"), "content"))
        .or_else(|| request["rating"].as_f64())
        .unwrap_or(0.0);
    let runtime = attr(root, css!("meta[itemprop=duration]"), "content");
    let mut genres = if profile == Profile::Tv {
        labels(root, css!("[itemprop=genre]"), 12)
    } else {
        labels(root, css!("a[href*='/filter/genre-']"), 12)
    };
    if genres.is_empty() {
        genres = labels(root, css!("span[itemprop=genre]"), 12);
    }
    if genres.is_empty() {
        genres = plain_labels(root, css!("dd[itemprop=genre]"), 12);
    }
    let mut countries = labels(root, css!("a[href*='/filter/country-']"), 8);
    if countries.is_empty() {
        countries = plain_labels(root, css!("dd.js-countries"), 8);
    }
    let mut directors = HashSet::new();
    let author = root
        .select(css!("[itemprop=director] [itemprop=name]"))
        .map(text)
        .filter(|s| !s.is_empty() && directors.insert(s.clone()))
        .take(32)
        .collect::<Vec<_>>()
        .join(", ");
    let numbers: Vec<_> = guide::episodes(root).into_keys().collect();
    let count = if request["series"].as_bool().unwrap_or(false) {
        numbers.iter().filter(|&&n| n <= 9999).count()
    } else {
        0
    };
    json!({
        "title": title, "original": original, "poster": image, "rating": score,
        "backdrop": backdrop(root, profile, &base), "overview": synopsis(root, profile),
        "genres": genres, "countries": countries, "author": author,
        "minutes": minutes(runtime), "runtime": runtime,
        "episodes": count, "numbers": numbers, "seasons": guide::seasons(root, &base, profile)
    })
}
