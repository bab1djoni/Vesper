//! Public AnimeVost search and MP4 playlist. Only a missing search response
//! permits a less specific query. A valid list with no unique match ends it.
use super::{decode, normalize, Error, Http, Query, Stream};
use regex::{Captures, Regex};
use serde_json::Value;
use std::sync::LazyLock;
use url::form_urlencoded;

mod site;

const SEARCH: &str = "https://api.animevost.org/v1/search";
const PLAYLIST: &str = "https://api.animevost.org/v1/playlist";
const MAX_BODY: usize = 512 << 10;
// The public API omits the category for these subtitle-only releases.
const SUBTITLE_IDS: &[i32] = &[
    403, 438, 445, 457, 509, 511, 518, 519, 551, 598, 599, 600, 601, 602, 605, 620, 725, 726, 809,
    865, 1007, 3071,
];

static SEASON: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?ix)\b(?:(первый|второй|третий|четв[её]ртый|пятый|шестой|седьмой|восьмой|девятый|десятый|одиннадцатый|двенадцатый)\s+сезон|(?:сезон|season)\s*([0-9]{1,2})|([0-9]{1,2})\s*(?:(?:-?[йя])?\s*сезон|(?:st|nd|rd|th)?\s+season))\b"
).unwrap()
});
static PARENS: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\(\s*(?:(?:18|19|20)[0-9]{2})?\s*\)").unwrap());
static REJECT: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"(?i)\[анонс\]|\(анонс\)|субтитр|(?:^|[^\p{L}])суб(?:[^\p{L}]|$)|\b(?:subtitles?|subbed|sub)\b"
).unwrap()
});
static MP4: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"\A(?i:https?://video\.animetop\.info)(/(?:720/)?[1-9][0-9]{0,11}\.mp4)\z").unwrap()
});
static EPISODE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)\A0*([1-9][0-9]{0,4}) +серия\z").unwrap());

fn compact(text: &str) -> String {
    text.split(|c: char| c.is_whitespace() || c.is_control())
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join(" ")
}

fn suffix_season(text: &str) -> Option<(&str, i32)> {
    let (before, token) = text.rsplit_once(' ')?;
    let n = match token.to_ascii_lowercase().as_str() {
        "ii" => 2,
        "iii" => 3,
        "iv" => 4,
        "v" => 5,
        "vi" => 6,
        "vii" => 7,
        "viii" => 8,
        "ix" => 9,
        "x" => 10,
        "xi" => 11,
        "xii" => 12,
        s if s.len() <= 2 && s.bytes().all(|c| c.is_ascii_digit()) => s.parse().ok()?,
        _ => return None,
    };
    let last = before.rsplit([' ', '(', '-']).next()?;
    if !(2..=30).contains(&n)
        || matches!(
            normalize(last).as_str(),
            "часть"
                | "part"
                | "том"
                | "volume"
                | "глава"
                | "chapter"
                | "фильм"
                | "movie"
                | "ova"
                | "ова"
                | "спецвыпуск"
                | "спэшл"
                | "спешл"
                | "special"
                | "серия"
                | "episode"
                | "эп"
                | "season"
                | "сезон"
        )
    {
        return None;
    }
    Some((before, n))
}

// Strip season markers but preserve spelling and punctuation for the literal search API.
fn base(raw: &str) -> (String, i32) {
    const ORDINALS: &[&str] = &[
        "первый",
        "второй",
        "третий",
        "четвертый",
        "пятый",
        "шестой",
        "седьмой",
        "восьмой",
        "девятый",
        "десятый",
        "одиннадцатый",
        "двенадцатый",
    ];
    let mut season = 0;
    let stripped = SEASON.replace_all(raw, |m: &Captures<'_>| {
        let n = if let Some(word) = m.get(1) {
            let word = normalize(word.as_str());
            ORDINALS
                .iter()
                .position(|v| *v == word)
                .map(|pos| pos as i32 + 1)
        } else {
            m.get(2)
                .or_else(|| m.get(3))
                .and_then(|v| v.as_str().parse().ok())
        };
        if let Some(n @ 1..=30) = n {
            season = season.max(n);
            " ".to_owned()
        } else {
            m[0].to_owned()
        }
    });
    let text = compact(&PARENS.replace_all(&stripped, " "));
    let mut title = text.as_str();
    for _ in 0..2 {
        let Some((before, n)) = suffix_season(title) else {
            break;
        };
        season = season.max(n);
        title = before;
    }
    let title = title.trim_matches([' ', ',', ';', ':', '–', '—', '-']);
    (title.to_owned(), season)
}

struct Search {
    queries: Vec<String>,
    names: [String; 2],
    season: i32,
}

impl Search {
    fn new(q: &Query) -> Self {
        let ru = compact(&decode(&q.title));
        let original = compact(&decode(&q.original));
        let (ru_base, a) = base(&ru);
        let (original_base, b) = base(&original);
        let mut queries = Vec::new();
        let mut keys = Vec::new();
        let token = [&ru_base, &original_base].into_iter().find_map(|s| {
            s.split(|c: char| !c.is_alphabetic())
                .map(|w| (w, w.encode_utf16().count()))
                .filter(|(_, n)| *n >= 4)
                .min_by_key(|(_, n)| std::cmp::Reverse(*n))
                .map(|(w, _)| w)
        });
        for candidate in [
            ru.as_str(),
            &ru_base,
            &original,
            &original_base,
            token.unwrap_or(""),
        ] {
            let key = candidate.to_lowercase().replace('ё', "е");
            if (2..=200).contains(&candidate.encode_utf16().count()) && !keys.contains(&key) {
                queries.push(candidate.to_owned());
                keys.push(key);
            }
        }
        Self {
            queries,
            names: [normalize(&ru_base), normalize(&original_base)],
            season: q.season.max(1).max(a).max(b),
        }
    }

    fn match_id(&self, row: &Value, q: &Query) -> Option<i32> {
        let id = number(&row["id"])?;
        if id <= 0 || SUBTITLE_IDS.contains(&id) || year(&row["year"]) != Some(q.year) {
            return None;
        }
        let kind = compact(&decode(row["type"].as_str()?)).to_lowercase();
        let series = match kind.as_str() {
            "полнометражный фильм" | "короткометражный фильм" => {
                false
            }
            "тв" | "ona" | "ova" | "тв-спэшл" | "тв-спешл" => true,
            _ => return None,
        };
        if series != q.series() || !has_episodes(row.get("series")) {
            return None;
        }
        let title = compact(&decode(row["title"].as_str()?));
        if title.encode_utf16().count() > 400
            || REJECT.is_match(&title)
            || REJECT.is_match(&decode(row["genre"].as_str().unwrap_or_default()))
        {
            return None;
        }
        let mut text = title.as_str();
        for _ in 0..8 {
            let Some((prefix, suffix)) = text.strip_suffix(']').and_then(|t| t.rsplit_once('['))
            else {
                break;
            };
            if suffix.contains(']') {
                break;
            }
            text = prefix.trim();
        }
        let (ru, original) = text.split_once(" / ").unwrap_or((text, ""));
        if ru.trim().is_empty() {
            return None;
        }
        let (first, a) = base(ru);
        let (second, b) = base(original);
        if (a > 0 && b > 0 && a != b) || self.season != a.max(b).max(1) {
            return None;
        }
        [first, second]
            .iter()
            .map(|name| normalize(name))
            .any(|key| !key.is_empty() && self.names.contains(&key))
            .then_some(id)
    }

    async fn lookup(&self, http: &Http, q: &Query) -> Result<Option<i32>, Error> {
        for query in &self.queries {
            let form = form_urlencoded::Serializer::new(String::new())
                .append_pair("name", query)
                .finish();
            let body = match http.post(SEARCH, &form, MAX_BODY).await {
                Err(Error::Status(404)) => continue,
                other => other?,
            };
            if body.trim().is_empty() {
                continue;
            }
            if body.len() > MAX_BODY {
                return Ok(None);
            }
            let Ok(root) = serde_json::from_str::<Value>(&body) else {
                return Ok(None);
            };
            if !root.is_object() {
                return Ok(None);
            }
            let Some(rows) = root["data"].as_array() else {
                continue;
            };
            if root["state"]
                .get("status")
                .is_some_and(|s| !s.as_str().is_some_and(|v| v.eq_ignore_ascii_case("ok")))
            {
                continue;
            }
            if rows.len() > 60 {
                return Ok(None);
            }
            let mut ids = rows.iter().filter_map(|row| self.match_id(row, q));
            let first = ids.next();
            return Ok(first.filter(|id| ids.all(|other| other == *id)));
        }
        Ok(None)
    }
}

fn number(value: &Value) -> Option<i32> {
    if let Some(n) = value.as_i64() {
        return n.try_into().ok();
    }
    value.as_str()?.trim().parse().ok()
}

fn year(value: &Value) -> Option<i32> {
    let Some(s) = value.as_str() else {
        return number(value);
    };
    let s = s.trim();
    let digits = s.strip_suffix('+').unwrap_or(s).trim();
    if digits.len() != 4 || !digits.bytes().all(|c| c.is_ascii_digit()) {
        return None;
    }
    digits.parse().ok()
}

fn has_episodes(value: Option<&Value>) -> bool {
    match value {
        None => true,
        Some(Value::String(s)) => !matches!(
            s.trim().to_ascii_lowercase().as_str(),
            "" | "[]" | "{}" | "null"
        ),
        Some(Value::Object(m)) => !m.is_empty(),
        Some(Value::Array(a)) => !a.is_empty(),
        _ => false,
    }
}

fn episode_matches(name: &str, episode: i32) -> bool {
    let name = name.trim().replace('\u{a0}', " ");
    if episode == 0 {
        return name.to_lowercase() == "фильм";
    }
    name.encode_utf16().count() <= 40
        && EPISODE
            .captures(&name)
            .and_then(|c| c[1].parse::<i32>().ok())
            == Some(episode)
}

fn playlist(body: &str, episode: i32) -> Vec<Stream> {
    if body.len() > MAX_BODY {
        return vec![];
    }
    let Ok(rows) = serde_json::from_str::<Vec<Value>>(body) else {
        return vec![];
    };
    if rows.len() > 2500 {
        return vec![];
    }
    let mut matches = rows.iter().filter(|row| {
        let Some(name) = row["name"].as_str() else {
            return false;
        };
        episode_matches(name, episode)
    });
    let Some(row) = matches.next() else {
        return vec![];
    };
    if matches.next().is_some() {
        return vec![];
    }
    let mut options = Vec::new();
    for (field, height) in [("hd", 720), ("std", 480)] {
        let Some(parts) = row[field].as_str().and_then(|s| MP4.captures(s)) else {
            continue;
        };
        let url = format!("https://video.animetop.info{}", &parts[1]);
        if !options.iter().any(|o: &Stream| o.url == url) {
            options.push(Stream::new(height, url, "AnimeVost"));
        }
    }
    options
}

pub(super) async fn resolve(http: &Http, q: &Query) -> Result<Vec<Stream>, Error> {
    if q.title.trim().is_empty()
        || q.title.encode_utf16().count() > 180
        || !(1900..=2100).contains(&q.year)
        || !(0..=99999).contains(&q.episode)
        || q.series() != (q.episode > 0)
        || !(0..=30).contains(&q.season)
    {
        return Ok(vec![]);
    }
    let search = Search::new(q);
    let api = async {
        let Some(id) = search.lookup(http, q).await? else {
            return Ok(vec![]);
        };
        let body = http.post(PLAYLIST, &format!("id={id}"), MAX_BODY).await?;
        Ok(playlist(&body, q.episode))
    };
    match api.await {
        Err(Error::Network | Error::Status(500..=599)) => site::resolve(http, &search, q).await,
        result => result,
    }
}

#[cfg(test)]
mod tests;
