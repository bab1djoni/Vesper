use super::{encode, id, list, normalize, number, read, text, Error, Http, Query, Source};
use regex::Regex;
use serde_json::{json, Value};
use std::sync::LazyLock;

static POSTER: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"^https://img[0-9]{1,3}\.zonapic\.com/images/film_240/[0-9]{1,8}/([0-9]{1,10})\.jpg$",
    )
    .unwrap()
});
static OK: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"^https://ok\.ru/video/([0-9]{1,20})/?$").unwrap());
static RT: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"^https://rutube\.ru/(?:video|play/embed)/([0-9a-f]{32})/?$").unwrap()
});

pub fn exact_mobile<'a>(
    cards: &'a Value,
    title: &str,
    original: &str,
    year: i32,
    series: bool,
    candidate: Option<&str>,
) -> Option<&'a Value> {
    let items = list(&cards["data"]);
    if items.len() > 200 {
        return None;
    }
    let names = [normalize(title), normalize(original)];
    let kind = if series { "Serial" } else { "Movie" };
    let mut matched = items.iter().filter(|row| {
        row["_type"] == kind
            && number(&row["year"]) == year
            && candidate.is_none_or(|k| k == id(&row["id"]))
            && ["ru", "en", "original"].iter().any(|k| {
                let name = normalize(text(&row["name"][*k]));
                !name.is_empty() && names.contains(&name)
            })
    });
    let card = matched.next()?;
    matched.next().is_none().then_some(card)
}

pub fn mobile_search(title: &str) -> String {
    endpoint("search", json!({"query":title}))
}
fn endpoint(method: &str, params: Value) -> String {
    format!(
        "https://apirn1.mzona.net/{method}?params={}",
        encode(&params.to_string())
    )
}

async fn request(http: &Http, method: &str, params: Value) -> Result<Value, Error> {
    read(http, &endpoint(method, params)).await
}

pub(super) async fn find(http: &Http, q: &Query) -> Result<Vec<Source>, Error> {
    let candidate = POSTER.captures(&q.poster).map(|c| c[1].to_owned());
    let cards = if let Some(key) = &candidate {
        request(
            http,
            "getMovieOrSerialById",
            json!({"id":key,"occupancy":"Full"}),
        )
        .await?
    } else {
        read(http, &mobile_search(&q.title)).await?
    };
    let Some(card) = exact_mobile(
        &cards,
        &q.title,
        &q.original,
        q.year,
        q.series(),
        candidate.as_deref(),
    ) else {
        return Ok(vec![]);
    };
    let key = number(&card["id"]);
    let types = list(&card["movieSourceTypes"]);
    if key <= 0 || key.to_string() != id(&card["id"]) || types.len() > 128 {
        return Ok(vec![]);
    }
    let mut valid = vec![];
    for t in types.iter().filter_map(Value::as_str) {
        if (1..=6).contains(&t.len())
            && t.bytes().all(|c| c.is_ascii_digit())
            && !valid.contains(&t)
        {
            valid.push(t);
        }
    }
    if valid.is_empty() {
        return Ok(vec![]);
    }
    let mut episode = String::new();
    if q.series() {
        episode = format!("S{:02}E{:02}", q.season, q.episode);
        if !list(&card["episodes"]).iter().any(|e| *e == episode) {
            return Ok(vec![]);
        }
    }
    let reply = request(
        http,
        "getVideoSources",
        json!({"kinopoiskId":key,"episodeKey":episode,"movieSourceTypes":valid,"trailer":false}),
    )
    .await?;
    let mut sources = vec![];
    for row in list(&reply["data"]).iter().take(128) {
        if id(&row["kinopoisk_id"]) != key.to_string()
            || text(&row["episode_key"]) != episode
            || !valid.contains(&id(&row["video_source_type_id"]).as_str())
        {
            continue;
        }
        let link = text(&row["download_link_key"]);
        for (provider, pattern) in [("ok", &*OK), ("rutube", &*RT)] {
            if let Some(c) = pattern.captures(link) {
                sources.push(Source {
                    provider: provider.into(),
                    key: c[1].into(),
                    ..Default::default()
                });
            }
        }
    }
    Ok(sources)
}
