use super::*;

fn poster(id: i32, path: &str) -> String {
    static RE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(
        r"^(?:/system/animes/original/([0-9]+)|/uploads/poster/animes/([0-9]+)/main(?:_alt)?-[a-f0-9]{32})\.(?:jpg|jpeg|png|webp)(?:\?[0-9]+)?$"
    ).unwrap()
    });
    if let Some(m) = RE.captures(path) {
        if m.get(1)
            .or_else(|| m.get(2))
            .is_some_and(|s| s.as_str() == id.to_string())
        {
            return format!(
                "https://shikimori.io{}",
                path.split('?').next().unwrap_or_default()
            );
        }
    }
    String::new()
}

// Shikimori counts planned episodes too. Only published episodes are selectable.
fn card(row: &Value, tv: bool) -> Option<Card> {
    static DATE: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"^([0-9]{4})-[0-9]{2}-[0-9]{2}$").unwrap());
    let id = int(&row["id"]);
    let year = DATE.captures(text(&row["aired_on"]))?[1].parse().ok()?;
    let status = text(&row["status"]);
    let kind = text(&row["kind"]);
    if id <= 0
        || (!tv && (id > 99_999_999 || !(1900..=2100).contains(&year)))
        || !matches!(status, "released" | "ongoing")
        || row["rating"] == "rx"
        || !matches!(
            kind,
            "tv" | "movie" | "ona" | "ova" | "tv_special" | "special"
        )
    {
        return None;
    }
    let original = clean(&row["name"], tv);
    let mut title = clean(&row["russian"], tv);
    if title.is_empty() {
        title.clone_from(&original);
    }
    if !valid_name(&title, 180) || (!tv && !original.is_empty() && !valid_name(&original, 220)) {
        return None;
    }
    let series = kind != "movie";
    let mut episodes = int(&row["episodes"]);
    if status == "ongoing" || episodes == 0 {
        episodes = int(&row["episodes_aired"]);
    }
    if series {
        if episodes < 2 {
            return None;
        }
    } else {
        if status != "released" {
            return None;
        }
        episodes = 1;
    }
    let mut genres = vec!["Аниме".into()];
    if tv {
        for genre in rows(&row["genres"]).iter().take(8) {
            let name = clean(&genre["russian"], tv);
            if !name.is_empty() {
                genres.push(name);
            }
        }
    }
    let minutes = int(&row["duration"]);
    Some(Card {
        id: format!("anime-{id}"),
        kind: kind.into(),
        shiki: id,
        year,
        series,
        episodes: episodes.min(9999),
        season: if series {
            season(&format!("{title} {original}"))
        } else {
            0
        },
        title,
        original,
        rating: decimal(&row["score"]).clamp(0., 10.),
        poster: poster(id, text(&row["image"]["original"])),
        overview: overview(&row["description"], true, tv),
        minutes: if tv && (1..1000).contains(&minutes) {
            minutes
        } else {
            0
        },
        genres,
        ..Default::default()
    })
}

pub(super) fn page(body: &Value, req: &Value, tv: bool) -> Result<Value, ()> {
    let source = body.as_array().ok_or(())?;
    let year = int(&req["year"]);
    let limit = int(&req["limit"]);
    let query = text(&req["query"]);
    let mut seen = HashSet::new();
    let mut items = Vec::new();
    for row in source.iter().take(if tv { 60 } else { 80 }) {
        let Some(item) = card(row, tv) else {
            continue;
        };
        if !tv && !seen.insert(item.shiki) {
            continue;
        }
        if year > 0 && item.year != year
            || !matches_query(query, &[&item.title, &item.original], tv)
        {
            continue;
        }
        if tv && !seen.insert(item.shiki) {
            continue;
        }
        items.push(item);
    }
    Ok(json!({"items":items, "hasMore":limit>0 && source.len()>=limit as usize}))
}

fn backup_card(r: &Value, year: i32, want: &str) -> Option<Card> {
    static POSTER: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(
        r"^https://smotret-anime\.org/posters/([0-9]{1,10})\.[0-9]{1,20}\.(?:jpg|jpeg|png|webp)$").unwrap()
    });
    let local = int(&r["id"]);
    let kind = text(&r["type"]);
    let actual = int(&r["year"]);
    if local <= 0
        || int(&r["isActive"]) != 1
        || (r["isHentai"].as_f64() != Some(0.0) && r["isHentai"] != "0")
        || !(1900..=2099).contains(&actual)
        || year > 0 && year != actual
        || !want.is_empty() && want != kind
    {
        return None;
    }
    let title = clean(&r["titles"]["ru"], true);
    let mut original = clean(&r["titles"]["romaji"], true);
    if original.is_empty() {
        original = clean(&r["titles"]["en"], true);
    }
    if title.is_empty() || original.encode_utf16().count() > 220 || original.contains("://") {
        return None;
    }
    let ongoing = int(&r["isAiring"]) == 1;
    let mut aired = int(&r["numberOfEpisodes"]);
    if ongoing || aired <= 0 {
        aired = rows(&r["episodes"])
            .iter()
            .filter(|ep| {
                int(&ep["isActive"]) == 1
                    && int(&ep["seriesId"]) == local
                    && ep["episodeType"] == kind
            })
            .map(|ep| int(&ep["episodeInt"]))
            .filter(|n| (1..=9999).contains(n))
            .max()
            .unwrap_or_default();
    }
    let genres: Vec<Value> = rows(&r["genres"])
        .iter()
        .take(8)
        .map(|g| clean(&g["title"], true))
        .filter(|name| valid_name(name, 60))
        .map(|name| json!({"russian":name}))
        .collect();
    let description = text(&r["descriptions"][0]["value"]);
    // Normalize before validation so the fallback shares bookmark and episode rules.
    let mut item = card(
        &json!({
            "id":r["myAnimeListId"],"kind":kind,"name":original,"russian":title,
            "status":if ongoing {"ongoing"} else {"released"}, "episodes":aired, "episodes_aired":aired,
            "aired_on":format!("{actual}-01-01"),"genres":genres,
            "description":if description.contains("://") {""} else {description},
            "score":r["myAnimeListScore"]
        }),
        true,
    )?;
    let poster = text(&r["posterUrl"]);
    if POSTER
        .captures(poster)
        .is_some_and(|caps| caps[1] == local.to_string())
    {
        item.poster = poster.into();
    }
    item.anime365 = local;
    Some(item)
}

pub(super) fn backup(body: &Value, req: &Value) -> Result<Value, ()> {
    let source = body["data"].as_array().ok_or(())?;
    let year = int(&req["year"]);
    let want = text(&req["kind"]);
    let mut seen = HashSet::new();
    let items: Vec<_> = source
        .iter()
        .take(50)
        .filter_map(|row| backup_card(row, year, want))
        .filter(|item| seen.insert(item.shiki))
        .collect();
    Ok(json!({"items":items}))
}

// Anime365 uses a different series ID than Shikimori. Check both identities
// again for the nested series on every translation, even for cached lookups.
pub(super) fn credits(op: &str, body: &Value, request: &Value, tv: bool) -> Result<Value, ()> {
    let rows = body.as_array().ok_or(())?;
    let shiki = int(&request["shiki"]);
    let year = int(&request["year"]);
    let kind = request["kind"].as_str().ok_or(())?;
    let episodes = int(&request["episodes"]);
    let series = request["series"].as_bool().ok_or(())?;
    let eligible = shiki > 0 && if series { episodes >= 2 } else { episodes == 1 };
    let same = |row: &Value, id: i32| {
        eligible
            && id > 0
            && int(&row["id"]) == id
            && int(&row["isActive"]) == 1
            && (row["isHentai"].as_f64() == Some(0.0)
                || row["isHentai"] == "0"
                || !tv && row["isHentai"].is_null())
            && int(&row["myAnimeListId"]) == shiki
            && int(&row["year"]) == year
            && text(&row["type"]).trim() == kind
    };
    if op == "anime.series" {
        let id = rows
            .iter()
            .take(if tv { rows.len() } else { 2 })
            .find_map(|r| {
                let id = int(&r["id"]);
                same(r, id).then_some(id)
            })
            .unwrap_or(0);
        return Ok(json!({"seriesId":id}));
    }
    let id = int(&request["seriesId"]);
    let mut first = None;
    for track in rows.iter().take(if tv { rows.len() } else { 100 }) {
        let ep = &track["episode"];
        let number = int(&ep["episodeInt"]);
        if int(&track["isActive"]) != 1
            || text(&track["type"]).trim() != "voiceRu"
            || text(&track["typeLang"]).trim() != "ru"
            || text(&track["typeKind"]).trim() != "voice"
            || int(&track["seriesId"]) != id
            || !same(&track["series"], id)
            || int(&ep["id"]) <= 0
            || int(&ep["id"]) != int(&track["episodeId"])
            || int(&ep["seriesId"]) != id
            || int(&ep["isActive"]) != 1
            || text(&ep["episodeType"]).trim() != kind
            || !(1..=episodes).contains(&number)
        {
            continue;
        }
        if !series || first.is_some_and(|n| n != number) {
            return Ok(json!({"confirmed":true}));
        }
        first = Some(number);
    }
    Ok(json!({"confirmed":false}))
}

#[cfg(test)]
mod tests {
    #[test]
    fn modern_poster_must_belong_to_title() {
        let path = "/uploads/poster/animes/64459/main_alt-5e0687e9cc73c52696a235efdb7cb75e.jpeg";
        assert_eq!(
            super::poster(64459, path),
            format!("https://shikimori.io{path}")
        );
        assert!(super::poster(64458, path).is_empty());
    }
}
