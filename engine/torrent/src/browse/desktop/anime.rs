use super::*;
use pages::{card, Page};

fn data(body: &Value) -> &Value {
    if body.is_array() {
        body
    } else {
        &body["data"]
    }
}
async fn genre(s: &Session, f: &Value, liberty: bool) -> Option<u64> {
    let [name] = array(&f["include"]) else {
        return None;
    };
    let label = fold(text(name));
    if label == "аниме" || label.is_empty() {
        return None;
    }
    let url = if liberty {
        format!("{LIB}/anime/genres")
    } else {
        format!("{SHIKI}/api/genres?kind=anime")
    };
    let body = s.json(&url).await.ok()?;
    array(data(&body))
        .iter()
        .take(200)
        .find(|r| {
            ["name", "russian"]
                .iter()
                .any(|k| fold(text(&r[*k])) == label)
        })
        .and_then(|r| r["id"].as_u64().or_else(|| text(&r["id"]).parse().ok()))
        .filter(|id| *id > 0)
}
pub async fn liberty(
    s: &Session,
    series: Option<bool>,
    page: i64,
    f: &Value,
    query: Option<(&str, i64)>,
) -> Result<Page, ()> {
    let (url, limit) = if let Some((q, _)) = query {
        if q.is_empty() {
            return Ok(Page::good(vec![], false));
        }
        (format!("{LIB}/app/search/releases?query={}", escape(q)), 50)
    } else {
        let types = if series == Some(true) {
            "TV&f%5Btypes%5D%5B1%5D=ONA&f%5Btypes%5D%5B2%5D=OVA"
        } else {
            "MOVIE"
        };
        let mut url = format!(
            "{LIB}/anime/catalog/releases?limit=30&page={page}&f%5Btypes%5D%5B0%5D={types}"
        );
        if let Some(id) = genre(s, f, true).await {
            url.push_str(&format!("&f%5Bgenres%5D%5B0%5D={id}"))
        }
        (url, 30)
    };
    let body = s.json(&url).await?;
    let choice = dispatch(
        &json!({"op":"anime.liberty","body":body,"page":page,"limit":limit,"series":series,"query":query.map(|q|q.0),"year":query.map_or(0,|q|q.1)}),
    )?;
    let selected = pages::select(array(data(&body)), &choice);
    let mut rows = vec![];
    for batch in selected.chunks(50) {
        let ids = batch
            .iter()
            .map(|r| num(&r["id"]).to_string())
            .collect::<Vec<_>>()
            .join(",");
        let body=s.json(&format!("{LIB}/anime/releases/list?ids={ids}&include=id,episodes.ordinal,episodes.release_id,episodes.hls_480,episodes.hls_720,episodes.hls_1080,episodes.preview,members.role,genres")).await?;
        let verified = dispatch(&json!({"op":"anime.verify","body":body,"candidates":batch}))?;
        for row in array(&verified["items"]) {
            let mut film = card(row.clone());
            film["anime"] = json!(true);
            rows.push(film)
        }
    }
    Ok(Page::good(
        rows,
        query.is_none() && choice["hasMore"] == true,
    ))
}
async fn verify(s: &Session, row: &Value) -> Result<Option<Value>, ()> {
    let id = num(&row["shiki"]);
    if id <= 0 || text(&row["poster"]).is_empty() {
        return Ok(None);
    }
    let mut v = row.clone();
    v["op"] = json!("anime.series");
    let body = s
        .json(&format!(
            "https://smotret-anime.org/api/series?myAnimeListId={id}&isHentai=0&limit=2"
        ))
        .await?;
    v["body"] = data(&body).clone();
    let series = num(&dispatch(&v)?["seriesId"]);
    if series <= 0 {
        return Ok(None);
    }
    let limit = if row["series"] == true { 20 } else { 5 };
    let body=s.json(&format!("https://smotret-anime.org/api/translations?type=voiceRu&seriesId={series}&limit={limit}")).await?;
    v["op"] = json!("anime.voices");
    v["seriesId"] = json!(series);
    v["body"] = data(&body).clone();
    if dispatch(&v)?["confirmed"] != true {
        return Ok(None);
    }
    let info = s
        .json(&format!("{SHIKI}/api/animes/{id}"))
        .await
        .unwrap_or_default();
    let mut labels: Vec<_> = array(&info["genres"])
        .iter()
        .take(40)
        .filter_map(|g| {
            [text(&g["russian"]), text(&g["name"])]
                .into_iter()
                .map(str::trim)
                .find(|n| !n.is_empty() && n.chars().count() <= 60 && !n.contains("://"))
        })
        .collect();
    if labels.is_empty() {
        labels.push("Аниме")
    }
    let mut film = card(row.clone());
    film["id"] = json!(format!("anime-{id}"));
    film["anime"] = json!(true);
    film["genres"] = json!(labels);
    Ok(Some(film))
}
pub async fn shiki(
    s: &Session,
    series: Option<bool>,
    page: i64,
    f: &Value,
    query: Option<(&str, i64)>,
) -> Result<Page, ()> {
    let (prefix, year) = if let Some((title, year)) = query {
        if title.is_empty() {
            return Ok(Page::good(vec![], false));
        }
        (
            format!("search={}&limit=28&page={page}", escape(title)),
            year,
        )
    } else {
        let kind = if series == Some(true) { "tv" } else { "movie" };
        let year = if f["start"] == f["end"] {
            num(&f["start"])
        } else {
            0
        };
        (format!("order=popularity&kind={kind}"), year)
    };
    let mut url = format!("{SHIKI}/api/animes?{prefix}");
    if year > 0 {
        url.push_str(&format!("&season={year}"))
    }
    if let Some(id) = genre(s, f, false).await {
        url.push_str(&format!("&genre={id}"))
    }
    if query.is_none() {
        url.push_str(&format!("&page={page}&limit=28"))
    }
    let body = s.json(&format!("{url}&censored=true")).await?;
    let result = dispatch(
        &json!({"op":"anime.shiki","body":body,"limit":28,"query":query.map(|q|q.0),"year":year}),
    )?;
    let mut out = Page::good(vec![], result["hasMore"] == true);
    let mut pending =
        stream::iter(array(&result["items"]).iter().map(|row| verify(s, row))).buffered(6);
    let deadline = tokio::time::Instant::now() + Duration::from_secs(10);
    loop {
        match tokio::time::timeout_at(deadline, pending.next()).await {
            Ok(Some(Ok(Some(row)))) => out.items.push(row),
            Ok(Some(Ok(None))) => {}
            Ok(Some(Err(_))) => out.ok = false,
            Ok(None) => break,
            Err(_) => {
                out.ok = false;
                break;
            }
        }
    }
    Ok(out)
}
pub async fn kind(s: &Session, series: bool, page: i64, f: &Value) -> Result<Page, ()> {
    let main = liberty(s, Some(series), page, f, None).await;
    if main.as_ref().is_ok_and(|p| page > 1 || !p.items.is_empty()) {
        return main;
    }
    let mut backup = shiki(s, Some(series), page, f, None).await?;
    if backup.items.is_empty() {
        backup.more |= main?.more
    }
    Ok(backup)
}
