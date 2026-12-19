//! SameBand, AniMedia and AniDUB share a search form, but not player URLs.
//! Resolve exactly one matching card and one frame before fetching its playlist.
use super::{normalize, Error, Http, Query, Stream};
use regex::Regex;
use scraper::{ElementRef, Html, Selector};
use std::sync::LazyLock;
use url::form_urlencoded::byte_serialize;

mod band;
mod dub;
mod media;
#[cfg(test)]
mod tests;

const LIMIT: usize = 2 << 20;
const BAND: &str = "https://sameband.studio";
const MEDIA: &str = "https://amd.online";
const DUB: &str = "https://anidub.com";

static SUFFIX: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?i)(?:\s+|[(\[])\s*(?:сезон\s+([0-9]{1,2})|([0-9]{1,2})(?:-й|st|nd|rd|th)?\s+(?:сезон|season))\s*[\])]?$"
).unwrap()
});
static RELEASE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\A/(?:anime/)?[0-9]{1,9}-[a-z0-9_-]{1,220}\.html\z").unwrap());

struct Target<'a> {
    query: &'a Query,
    site: &'static str,
    title: String,
    name: String,
    season: i32,
}

impl<'a> Target<'a> {
    fn new(q: &'a Query, provider: &str) -> Option<Self> {
        let site = match provider {
            "sameband" if q.series() => BAND,
            "animedia" if q.series() => MEDIA,
            "anidub" => DUB,
            _ => return None,
        };
        let mut title = q.title.split_whitespace().collect::<Vec<_>>().join(" ");
        if q.year < 1900 || title.encode_utf16().count() > 180 || q.series() != (q.episode > 0) {
            return None;
        }
        let mut season = q.season.max(1);
        if q.series() {
            if let Some(cap) = SUFFIX.captures(&title) {
                let n = cap
                    .get(1)
                    .or_else(|| cap.get(2))?
                    .as_str()
                    .parse::<i32>()
                    .ok()?;
                if n < 1 || season > 1 && n != season {
                    return None;
                }
                season = n;
                title = title[..cap.get(0)?.start()]
                    .trim_end_matches([' ', ':', '-'])
                    .to_owned();
            }
        }
        let name = normalize(&title);
        (!name.is_empty()).then_some(Self {
            query: q,
            site,
            title,
            name,
            season,
        })
    }

    fn matches(&self, value: &str) -> bool {
        let name = normalize(value);
        self.name == name
            || self.season > 1 && name == format!("{} {}", self.name, self.season)
            || self.site == BAND && band::same_words(&name, &self.name)
    }

    fn release(&self, body: &str) -> Option<String> {
        let doc = Html::parse_document(body);
        let (cards, title) = match self.site {
            BAND => ("a.info[href]", ".info-title"),
            MEDIA => ("a.poster__link[href]", "h3"),
            _ => ("a.th-in[href]", ".th-title"),
        };
        let title = css(title);
        let cards = css(cards);
        let links = doc.select(&cards).filter_map(|link| {
            let href = link.attr("href")?;
            let path = href.strip_prefix(self.site).unwrap_or(href);
            if !RELEASE.is_match(path) || !self.matches(&text(link.select(&title).next()?)) {
                return None;
            }
            if self.site == BAND
                && (!path.starts_with("/anime/")
                    || !text(link).contains(&format!("Аниме, {} г.", self.query.year)))
            {
                return None;
            }
            if self.site == DUB && !dub::matches_card(link, self) {
                return None;
            }
            Some(path)
        });
        unique(links).map(|path| format!("{}{path}", self.site))
    }

    fn frame(&self, body: &str) -> Option<String> {
        let doc = Html::parse_document(body);
        let heading = text(doc.select(&css("h1")).next()?);
        if !self.matches(&heading) {
            return None;
        }
        match self.site {
            BAND => band::frame(&doc, self, &heading),
            MEDIA => media::frame(&doc, self, &heading),
            _ => dub::frame(&doc, self),
        }
    }
}

fn css(value: &'static str) -> Selector {
    Selector::parse(value).unwrap()
}

fn text(element: ElementRef<'_>) -> String {
    element
        .text()
        .flat_map(str::split_whitespace)
        .collect::<Vec<_>>()
        .join(" ")
}

fn unique<T: PartialEq>(mut values: impl Iterator<Item = T>) -> Option<T> {
    let first = values.next()?;
    values.all(|other| other == first).then_some(first)
}

fn variants(playlist: &str) -> Vec<(i32, &str)> {
    let mut lines = playlist
        .lines()
        .map(str::trim)
        .filter(|line| !line.is_empty());
    if lines.next() != Some("#EXTM3U") {
        return vec![];
    }
    let mut result = Vec::new();
    let mut height = None;
    for line in lines {
        if let Some(attrs) = line.strip_prefix("#EXT-X-STREAM-INF:") {
            height = attrs.split(',').find_map(|attr| {
                let (width, h) = attr.trim().strip_prefix("RESOLUTION=")?.split_once('x')?;
                if width.is_empty()
                    || !width.bytes().all(|b| b.is_ascii_digit())
                    || h.starts_with('0')
                    || !h.bytes().all(|b| b.is_ascii_digit())
                {
                    return None;
                }
                h.parse::<i32>().ok().filter(|h| (100..=4320).contains(h))
            });
        } else if let Some(h) = height.take() {
            result.push((h, line));
        }
    }
    result
}

async fn get(http: &Http, url: &str) -> Result<String, Error> {
    match http.get(url, LIMIT).await {
        Err(Error::Status(404 | 410)) => Ok(String::new()),
        result => result,
    }
}

pub(super) async fn resolve(http: &Http, q: &Query, provider: &str) -> Result<Vec<Stream>, Error> {
    let Some(target) = Target::new(q, provider) else {
        return Ok(vec![]);
    };
    let encoded = byte_serialize(target.title.as_bytes())
        .collect::<String>()
        .replace('+', "%20");
    let search = format!(
        "{}/index.php?do=search&subaction=search&story={encoded}",
        target.site
    );
    let Some(page) = target.release(&get(http, &search).await?) else {
        return Ok(vec![]);
    };
    let Some(frame) = target.frame(&get(http, &page).await?) else {
        return Ok(vec![]);
    };
    let body = get(http, &frame).await?;
    let mut rows = match target.site {
        BAND => band::options(http, &body, q.episode).await?,
        MEDIA => media::options(http, &body, &frame, q.episode).await?,
        _ => dub::options(http, &body, q.episode).await?,
    };
    rows.sort_by_key(|s| std::cmp::Reverse(s.height));
    rows.dedup_by_key(|s| s.height);
    Ok(rows)
}

pub(super) async fn refresh(http: &Http, master: &str, height: i32) -> Result<Vec<Stream>, Error> {
    dub::refresh(http, master, height).await
}
