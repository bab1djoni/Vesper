use super::*;
use regex::Regex;
use scraper::Html;
use std::sync::LazyLock;

pub(super) fn allowed(url: &str) -> bool {
    static IMAGE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(concat!(r"^https://(?:",
        r"shikimori\.io/system/screenshots/original/[a-fA-F0-9]{40}\.(?:jpg|jpeg|png)(?:\?[0-9]{1,12})?|",
        r"aniliberty\.top/storage/releases/episodes/previews/[0-9]{1,9}/[0-9]{1,4}/[0-9a-zA-Z_-]{1,95}\.(?:jpg|jpeg|png)|",
        r"img[0-9]{1,3}\.zonapic\.com/images/backdrop_(?:640|1280)/[0-9]{1,8}/[0-9]{1,10}\.jpg|",
        r"(?:[a-z0-9-]{1,40}\.imgzona\.video|img[1-4]\.zonapic\.com)/[0-9]{1,8}/[0-9]{1,10}/(?:frame[0-9]{1,6}|bigthumb0)\.jpg)$")).unwrap()
    });
    url.len() <= 400 && IMAGE.is_match(url)
}
fn previews(doc: &Value, id: i64) -> Vec<String> {
    if num(&doc["id"]) != id {
        return vec![];
    }
    let mut items = vec![];
    for ep in array(&doc["episodes"]).iter().take(500) {
        let n = num(&ep["ordinal"]);
        if num(&ep["release_id"]) != id || !(1..=9999).contains(&n) {
            continue;
        }
        let image = &ep["preview"];
        let path = if text(&image["preview"]).is_empty() {
            text(&image["src"])
        } else {
            text(&image["preview"])
        };
        let url = format!("https://aniliberty.top{path}");
        if path.starts_with(&format!("/storage/releases/episodes/previews/{id}/{n}/"))
            && allowed(&url)
        {
            items.push((n, url))
        }
    }
    items.sort_by_key(|r| r.0);
    items.into_iter().map(|r| r.1).collect()
}
fn screenshots(doc: &Value) -> Vec<String> {
    array(doc)
        .iter()
        .take(120)
        .map(|row| format!("{SHIKI}{}", text(&row["original"])))
        .filter(|url| allowed(url))
        .collect()
}

fn candidates(doc: &Value, id: i64) -> Vec<String> {
    array(&doc["data"])
        .iter()
        .take(20)
        .flat_map(|row| previews(row, id))
        .collect()
}

// Android TV supplies documents from its own transport to the offline catalog session.
pub(in crate::browse) fn parse(request: &Value) -> Result<Value, ()> {
    let body: Value = serde_json::from_str(request["body"].as_str().ok_or(())?).map_err(|_| ())?;
    let id = num(&request["id"]);
    if !(1..=99999999).contains(&id) {
        return Err(());
    }
    let mut items = match text(&request["provider"]) {
        "aniliberty" => candidates(&body, id),
        "shiki" => screenshots(&body),
        _ => return Err(()),
    };
    let mut seen = std::collections::HashSet::new();
    items.retain(|url| seen.insert(url.clone()));
    items.truncate(12);
    Ok(json!({"images":items}))
}
pub(super) async fn images(s: &Session, film: &Value, release: Option<&Value>) -> Vec<String> {
    let mut items = vec![];
    if film["anime"] == true {
        let id = num(&film["liberty"]);
        if (1..=99999999).contains(&id) {
            if let Some(doc) = release {
                items = previews(doc, id)
            }
            if items.is_empty() {
                if let Ok(doc)=s.json(&format!("{LIB}/anime/releases/list?ids={id}&include=id,episodes.ordinal,episodes.release_id,episodes.preview")).await{
                    items=candidates(&doc,id);
                }
            }
        }
        let id = num(&film["shiki"]);
        if items.len() < 12 && (1..=99999999).contains(&id) {
            if let Ok(doc) = s
                .json(&format!("{SHIKI}/api/animes/{id}/screenshots"))
                .await
            {
                items.extend(screenshots(&doc));
            }
        }
    } else if let Ok(path) = zona::path(s, film).await {
        if !path.is_empty() {
            if let Ok(html) = s.get(&format!("{ZONA}{path}"), Detail).await {
                items = super::super::zona::frames(
                    Html::parse_document(&html).root_element(),
                    film["series"] == true,
                )
            }
        }
    }
    let mut seen = std::collections::HashSet::from([
        text(&film["poster"]).to_owned(),
        text(&film["backdrop"]).to_owned(),
    ]);
    items.retain(|url| allowed(url) && seen.insert(url.clone()));
    let mut checks = stream::iter(
        items
            .into_iter()
            .take(12)
            .map(|url| async move { s.image(&url).await.then_some(url) }),
    )
    .buffered(6);
    let mut result = vec![];
    while let Some(row) = checks.next().await {
        result.extend(row)
    }
    result
}
