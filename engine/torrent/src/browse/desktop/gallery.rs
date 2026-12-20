use super::*;
use scraper::Html;
use vesper_torrent::{
    endpoints::LIB_IMAGES,
    image_url::{gallery as allowed, resolve},
};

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
        let url = format!("{LIB_IMAGES}{path}");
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
                if let Ok(doc) = s.json(&endpoints::previews(id)).await {
                    items = candidates(&doc, id);
                }
            }
        }
        let id = num(&film["shiki"]);
        if items.len() < 12 && (1..=99999999).contains(&id) {
            if let Ok(doc) = s.json(&endpoints::screenshots(id)).await {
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
    // Saved cards can reference the same preview on the old website.
    let mut seen = ["poster", "backdrop"]
        .into_iter()
        .filter_map(|field| resolve(text(&film[field])))
        .collect::<std::collections::HashSet<_>>();
    items.retain(|url| allowed(url) && seen.insert(url.clone()));
    // A frame can disappear after the catalog used it as a backdrop.
    let mut checks = stream::iter(
        items
            .into_iter()
            .take(12)
            .map(|url| async move { s.probe_image(&url).await.then_some(url) }),
    )
    .buffered(6);
    let mut result = vec![];
    while let Some(row) = checks.next().await {
        result.extend(row)
    }
    result
}
