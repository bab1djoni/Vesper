use super::{
    css, get, normalize, text, unique, Error, Html, Http, LazyLock, Regex, Stream, Target, BAND,
};
use scraper::ElementRef;
use serde_json::Value;

static FRAME: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\A/v/play/[a-zA-Z0-9_()-]{1,200}\.html\z").unwrap());
static LIST: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r#"\bfile\s*:\s*"(/v/list/[a-zA-Z0-9_ ()-]{1,200}_list\.txt)""#).unwrap()
});
static EPISODE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?:\A|>)\s*Серия\s+0*([1-9][0-9]{0,4})\s*\z").unwrap());
// The studio publishes both index.m3u8 and named files under a numbered episode folder.
static VIDEO: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r"\A\[(480|720|1080)p\](/v/anime/[a-zA-Z0-9_ ().'!-]+/[a-zA-Z0-9_ ().'!-]+ - 0*([1-9][0-9]{0,4})[ _]+RUS_[0-9]+p?/(?:index|[a-zA-Z0-9_ ().'!-]+ - 0*([1-9][0-9]{0,4})[ _]+RUS_r?[0-9]+p?)\.m3u8)\z"
).unwrap()
});

pub(super) fn same_words(a: &str, b: &str) -> bool {
    if a == b {
        return true;
    }
    let mut left = a.split_whitespace().collect::<Vec<_>>();
    let mut right = b.split_whitespace().collect::<Vec<_>>();
    if left.len() < 4 || left.len() != right.len() {
        return false;
    }
    left.sort_unstable();
    right.sort_unstable();
    left == right
}

pub(super) fn frame(doc: &Html, target: &Target<'_>, heading: &str) -> Option<String> {
    if target.season > 1 && !normalize(heading).ends_with(&format!(" {}", target.season)) {
        return None;
    }
    let info = doc.select(&css(".first-info")).next()?;
    let year = target.query.year.to_string();
    if !info.child_elements().any(|e| text(e) == year)
        || !info.child_elements().any(|e| text(e) == "Аниме")
    {
        return None;
    }
    let original = normalize(&target.query.original);
    if !original.is_empty() && original != target.name {
        if let Some(subtitle) = doc.select(&css("small.infocontent")).next() {
            let name = normalize(&text(subtitle));
            if !name.is_empty() && !same_words(&name, &original) {
                return None;
            }
        }
    }
    let voice = doc
        .select(&css("strong"))
        .find(|e| text(*e) == "Озвучка:")?;
    let studio = voice.parent()?.next_siblings().find_map(ElementRef::wrap)?;
    if text(studio) != "Дубляж" {
        return None;
    }
    let frames = css("iframe[src]");
    let frame = unique(
        doc.select(&frames)
            .filter_map(|e| e.attr("src"))
            .filter(|path| FRAME.is_match(path)),
    )?;
    Some(format!("{BAND}{frame}"))
}

pub(super) async fn options(http: &Http, body: &str, episode: i32) -> Result<Vec<Stream>, Error> {
    let Some(list) = unique(
        LIST.captures_iter(body)
            .filter_map(|c| c.get(1).map(|name| name.as_str())),
    ) else {
        return Ok(vec![]);
    };
    let raw = get(http, &format!("{BAND}{}", list.replace(' ', "%20"))).await?;
    if raw.is_empty() {
        return Ok(vec![]);
    }
    let entries: Vec<Value> = serde_json::from_str(&raw)?;
    if entries.len() > 500 {
        return Ok(vec![]);
    }
    let mut matched = entries.iter().filter(|item| {
        item["title"]
            .as_str()
            .and_then(|label| EPISODE.captures(label))
            .and_then(|cap| cap[1].parse::<i32>().ok())
            == Some(episode)
    });
    let Some(files) = matched.next().and_then(|row| row["file"].as_str()) else {
        return Ok(vec![]);
    };
    if matched.next().is_some() {
        return Ok(vec![]);
    }
    Ok(files
        .split(',')
        .filter_map(|part| {
            let cap = VIDEO.captures(part.trim())?;
            if cap[2].contains("..")
                || cap[3].parse::<i32>().ok() != Some(episode)
                || cap
                    .get(4)
                    .is_some_and(|n| n.as_str().parse::<i32>().ok() != Some(episode))
            {
                return None;
            }
            let url = format!("{BAND}{}", cap[2].replace(' ', "%20"));
            (url.len() < 1024).then_some(Stream::new(cap[1].parse().ok()?, url, "Студийная Банда"))
        })
        .collect())
}
