use super::{
    audio::{FOREIGN_LABEL, SUBTITLES},
    hash_of, magnet_hash, media_format, read_body, release_id, words, Client, Query, Release,
    MAX_RESPONSE,
};
use serde_json::Value;

const API: &str = "https://aniliberty.top/api/v1";
pattern!(RANGE, r"^\s*([0-9]{1,5})(?:\s*[-–—]\s*([0-9]{1,5}))?\s*$");

fn number(value: &Value) -> i32 {
    value
        .as_i64()
        .and_then(|n| i32::try_from(n).ok())
        .unwrap_or_default()
}

fn items(value: &Value) -> &[Value] {
    value.as_array().map(Vec::as_slice).unwrap_or_default()
}

fn matches(card: &Value, q: &Query) -> bool {
    let id = number(&card["id"]);
    let shiki = number(&card["shikimori"]["id"]);
    if !q.anime
        || id <= 0
        || q.year <= 0
        || q.year != number(&card["year"])
        || card["is_blocked_by_geo"] != false
        || card["is_blocked_by_copyrights"] != false
    {
        return false;
    }
    if q.liberty > 0 {
        if q.liberty != id || q.shiki > 0 && shiki > 0 && shiki != q.shiki {
            return false;
        }
    } else if q.shiki <= 0 || q.shiki != shiki {
        return false;
    }
    match card["type"]["value"]
        .as_str()
        .unwrap_or_default()
        .to_ascii_uppercase()
        .as_str()
    {
        "MOVIE" | "FILM" => q.season == 0 && q.episode == 0,
        "TV" | "ONA" | "OVA" | "SPECIAL" | "WEB" | "TV_SPECIAL" => q.season > 0 && q.episode > 0,
        _ => false,
    }
}

async fn get(request: reqwest::RequestBuilder) -> Result<Value, ()> {
    let response = request
        .header("Accept", "application/json")
        .header("User-Agent", "Vesper/1.8.1")
        .send()
        .await
        .map_err(|_| ())?;
    if response.status() != 200 {
        return Err(());
    }
    serde_json::from_slice(&read_body(response, MAX_RESPONSE).await?).map_err(|_| ())
}

pub(super) async fn search(client: &Client, q: &Query) -> Result<Vec<Release>, ()> {
    let mut id = q.liberty;
    if id <= 0 {
        let options = get(client
            .get(format!("{API}/app/search/releases"))
            .query(&[("query", q.term())]))
        .await?;
        for card in options
            .as_array()
            .ok_or(())?
            .iter()
            .filter(|c| matches(c, q))
        {
            let other = number(&card["id"]);
            if id > 0 && id != other {
                return Ok(vec![]);
            }
            id = other;
        }
        if id <= 0 {
            return Ok(vec![]);
        }
    }
    let detail = get(client.get(format!("{API}/anime/releases/{id}"))).await?;
    if number(&detail["id"]) <= 0 {
        return Err(());
    }
    if number(&detail["id"]) != id {
        return Ok(vec![]);
    }
    Ok(results(&detail, q))
}

fn results(detail: &Value, q: &Query) -> Vec<Release> {
    if !matches(detail, q)
        || !items(&detail["members"])
            .iter()
            .any(|m| m["role"]["value"] == "voicing")
    {
        return vec![];
    }
    let id = number(&detail["id"]);
    if q.episode > 0
        && !items(&detail["episodes"]).iter().any(|e| {
            e["ordinal"].as_f64() == Some(f64::from(q.episode))
                && (e["release_id"].is_null() || e["release_id"] == 0 || e["release_id"] == id)
        })
    {
        return vec![];
    }
    items(&detail["torrents"])
        .iter()
        .filter_map(|torrent| {
            let card = &torrent["release"];
            if !card.is_null()
                && (number(&card["id"]) != id
                    || card["is_blocked_by_geo"] == true
                    || card["is_blocked_by_copyrights"] == true)
            {
                return None;
            }
            let hash = torrent["hash"].as_str()?;
            if hash.len() != 40 {
                return None;
            }
            let key = hash_of(hash)?;
            let magnet = torrent["magnet"].as_str().unwrap_or_default();
            if !magnet.is_empty() && magnet_hash(magnet, None)? != key {
                return None;
            }
            let label = torrent["label"].as_str().unwrap_or_default();
            if SUBTITLES.is_match(&words(label)) || FOREIGN_LABEL.is_match(&words(label)) {
                return None;
            }
            let mut span = [0; 4];
            if q.episode > 0 {
                let m = RANGE.captures(torrent["description"].as_str()?)?;
                let first = m[1].parse().ok()?;
                let last = m
                    .get(2)
                    .map(|s| s.as_str().parse().ok())
                    .unwrap_or(Some(first))?;
                if first < 1 || first > q.episode || last < q.episode {
                    return None;
                }
                span = [q.season, q.season, first, last];
            }
            let (height, codec) = media_format(&format!(
                "{} {} {label}",
                torrent["quality"]["value"].as_str().unwrap_or_default(),
                torrent["codec"]["value"].as_str().unwrap_or_default()
            ));
            Some(Release {
                id: release_id(&key, q),
                key,
                span,
                codec,
                height,
                title: q.title.clone(),
                provider: "AniLiberty".into(),
                studios: vec!["AniLiberty".into()],
                audio: "Русская озвучка".into(),
                bytes: torrent["size"].as_i64().unwrap_or_default().max(0),
                seeds: torrent["seeders"]
                    .as_i64()
                    .and_then(|s| i32::try_from(s).ok())
                    .filter(|&n| n >= 0)
                    .unwrap_or(-1),
                ..Default::default()
            })
        })
        .collect()
}

#[test]
fn verify_release_and_rights() {
    use serde_json::json;
    let q = Query {
        title: "Фрирен".into(),
        year: 2023,
        shiki: 52991,
        anime: true,
        season: 1,
        episode: 1,
        ..Default::default()
    };
    let mut detail = json!({"id":9542,"type":{"value":"TV"},"year":2023,"shikimori":{"id":52991},"is_blocked_by_geo":false,"is_blocked_by_copyrights":false,
        "members":[{"role":{"value":"voicing"}}],"episodes":[{"ordinal":1,"release_id":9542}],"torrents":[{"description":"1-28","hash":"a".repeat(40),"quality":{"value":"1080p"},"codec":{"value":"x265/HEVC"},"seeders":15,"size":8200000000_i64}]});
    let rows = results(&detail, &q);
    assert_eq!(rows.len(), 1);
    assert_eq!(
        (
            rows[0].span,
            rows[0].height,
            rows[0].codec.as_str(),
            rows[0].bytes
        ),
        ([1, 1, 1, 28], 1080, "HEVC", 8200000000)
    );
    for field in ["is_blocked_by_geo", "is_blocked_by_copyrights"] {
        detail[field] = json!(true);
        assert!(results(&detail, &q).is_empty());
        detail[field] = json!(null);
        assert!(results(&detail, &q).is_empty());
        detail[field] = json!(false);
    }
    for (field, invalid) in [
        ("hash", json!("bad")),
        ("description", json!("2-28")),
        (
            "magnet",
            json!(format!("magnet:?xt=urn:btih:{}", "b".repeat(40))),
        ),
        ("release", json!({"id":99})),
    ] {
        let mut item = detail.clone();
        item["torrents"][0][field] = invalid;
        assert!(results(&item, &q).is_empty());
    }
    detail["members"][0]["role"]["value"] = json!("timing");
    assert!(results(&detail, &q).is_empty());
}
