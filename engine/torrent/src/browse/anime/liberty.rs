use super::*;
use std::collections::{BTreeSet, HashMap};
use vesper_torrent::valid_hls;

pub(super) fn allowed(row: &Value) -> bool {
    row["is_blocked_by_geo"] == false
        && row["is_blocked_by_copyrights"] == false
        && matches!(
            row["age_rating"]["is_adult"],
            Value::Null | Value::Bool(false)
        )
}

fn has_video(ep: &Value) -> bool {
    ["hls_1080", "hls_720", "hls_480"]
        .iter()
        .any(|key| valid_hls(text(&ep[key])))
}

fn image(id: i32, field: &Value, frame: bool, tv: bool) -> String {
    static IMAGE: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"^[A-Za-z0-9_-]{1,95}\.(?:jpg|jpeg|webp|png)$").unwrap());
    let mut path = text(&field["preview"]);
    if path.is_empty() && !tv {
        path = text(&field["src"]);
    }
    let file = if frame {
        path.strip_prefix(&format!("/storage/releases/episodes/previews/{id}/"))
            .and_then(|tail| tail.split_once('/'))
            .filter(|(number, _)| {
                (1..=4).contains(&number.len()) && number.bytes().all(|b| b.is_ascii_digit())
            })
            .map(|(_, file)| file)
    } else {
        path.strip_prefix(&format!("/storage/releases/posters/{id}/"))
    };
    if file.is_some_and(|file| IMAGE.is_match(file) && (!tv || !file.ends_with(".jpeg"))) {
        format!("https://aniliberty.top{path}")
    } else {
        String::new()
    }
}

fn genres(row: &Value) -> Vec<String> {
    let mut seen = HashSet::new();
    rows(&row["genres"])
        .iter()
        .take(40)
        .map(|g| clean(&g["name"], false))
        .filter(|s| valid_name(s, 60) && seen.insert(s.to_lowercase()))
        .take(12)
        .collect()
}

fn card(row: &Value, tv: bool, latest: bool) -> Option<Card> {
    static AGE: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s+[0-9]{1,2}\+$").unwrap());
    let id = int(&row["id"]);
    let kind = text(&row["type"]["value"]);
    let year = int(&row["year"]);
    if id <= 0
        || year < 1900
        || !tv && (id > 99_999_999 || year > 2100)
        || !allowed(row)
        || !matches!(kind, "TV" | "ONA" | "OVA" | "MOVIE")
    {
        return None;
    }
    let series = kind != "MOVIE";
    let episode = &row["latest_episode"];
    let ordinal = int(&episode["ordinal"]);
    let belongs = int(&episode["release_id"]) == id;
    if latest && (!series || !belongs || !(2..=9999).contains(&ordinal) || !has_video(episode)) {
        return None;
    }
    let mut title = clean(&row["name"]["main"], tv);
    if !tv {
        title = AGE.replace(&title, "").trim().into();
    }
    if !valid_name(&title, 180) {
        return None;
    }
    let mut original = clean(&row["name"]["english"], tv);
    if original.contains("://")
        || !tv && (!valid_name(&original, 180) || normalized(&original) == normalized(&title))
    {
        original.clear();
    }
    let mut shiki = int(&row["shikimori"]["id"]).max(0);
    if !tv && shiki > 99_999_999 || tv && !series {
        shiki = 0;
    }
    let key = if series && shiki > 0 && !(tv && latest) {
        format!("anime-{shiki}")
    } else {
        format!("anime-lib-{id}")
    };
    let poster = image(id, &row["poster"], false, tv);
    if !tv && poster.is_empty() {
        return None;
    }
    let backdrop = if belongs && !tv {
        image(id, &episode["preview"], true, tv)
    } else {
        String::new()
    };
    let rating = if tv {
        0.
    } else {
        [
            &row["shikimori"]["rating"],
            &row["mal"]["rating"],
            &row["rating"]["average"],
        ]
        .into_iter()
        .map(decimal)
        .find(|n| *n > 0.)
        .unwrap_or_default()
        .min(10.)
    };
    let mut labels = if tv { Vec::new() } else { genres(row) };
    if labels.is_empty() {
        labels.push("Аниме".into());
    }
    Some(Card {
        id: key,
        liberty: id,
        shiki,
        kind: kind.into(),
        year,
        series,
        season: if series {
            season(&format!("{title} {original}"))
        } else {
            0
        },
        title,
        original,
        poster,
        backdrop,
        rating,
        genres: labels,
        episodes: if latest { ordinal } else { 0 },
        overview: if tv && !latest && text(&row["description"]).contains("://") {
            String::new()
        } else {
            overview(&row["description"], false, tv)
        },
        ..Default::default()
    })
}

fn has_more(body: &Value, page: i32, count: usize) -> bool {
    let pagination = &body["meta"]["pagination"];
    if !pagination.is_object() {
        return count > 0;
    }
    let current = int(&pagination["current_page"]);
    let total = int(&pagination["total_pages"]);
    if total > 0 {
        return (if current > 0 { current } else { page }) < total;
    }
    !text(&pagination["links"]["next"]).is_empty()
}

// The Swift diagnostic list shows public summaries before stream verification.
fn summary(row: &Value) -> Option<Card> {
    static TAG: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"<[^>]*>").unwrap());
    let liberty = int(&row["id"]);
    let title = text(&row["name"]["main"]);
    if !allowed(row) || liberty <= 0 || !row["id"].is_number() || title.is_empty() {
        return None;
    }
    let path = text(&row["poster"]["src"]);
    let poster = if path.starts_with(&format!("/storage/releases/posters/{liberty}/")) {
        format!("https://aniliberty.top{path}")
    } else {
        String::new()
    };
    let description = TAG.replace_all(text(&row["description"]), " ");
    Some(Card {
        id: format!("/anime/{liberty}"),
        liberty,
        title: title.into(),
        year: int(&row["year"]),
        poster,
        overview: clean(&Value::String(description.into_owned()), false),
        ..Default::default()
    })
}

pub(super) fn verification_url(ids: &str, tv: bool) -> String {
    let extra = if tv {
        "members.role"
    } else {
        "episodes.preview,members.role,genres"
    };
    vesper_torrent::endpoints::release_list(
        ids,
        &format!("episodes.hls_480,episodes.hls_720,episodes.hls_1080,{extra}"),
    )
}

// TV latest pages use two windows of 14 original positions. Invalid rows
// must not pull older releases into a window or change the next request.
pub(super) fn batches(body: &Value, request: &Value, tv: bool) -> Result<Value, ()> {
    let source = body
        .as_array()
        .or_else(|| body["data"].as_array())
        .ok_or(())?;
    let latest = tv && request["latest"] == true;
    let (_, indices) = select(
        source,
        request,
        tv,
        if tv && !latest {
            15
        } else {
            page_limit(request)
        },
    );
    let mut batches = Vec::new();
    let (width, windows) = if latest { (14, 2) } else { (source.len(), 1) };
    for window in 0..windows {
        let mut selected = Vec::new();
        let mut slots = HashMap::new();
        for &i in &indices {
            if !(window * width..(window + 1) * width).contains(&i) {
                continue;
            }
            let id = int(&source[i]["id"]);
            if id <= 0 {
                return Err(());
            }
            let slot = *slots.entry(id).or_insert(selected.len());
            if slot == selected.len() {
                selected.push((id, i));
            } else {
                selected[slot] = (id, i);
            }
        }
        for group in selected.chunks(50) {
            let ids = group
                .iter()
                .map(|(id, _)| id.to_string())
                .collect::<Vec<_>>()
                .join(",");
            let indices = group.iter().map(|(_, i)| *i).collect::<Vec<_>>();
            batches.push(json!({"indices":indices,"url":verification_url(&ids,tv)}));
        }
    }
    Ok(json!({"batches":batches,"hasMore":has_more(body,int(&request["page"]),source.len())}))
}

pub(super) fn page(body: &Value, req: &Value, tv: bool) -> Result<Value, ()> {
    let source = body
        .as_array()
        .or_else(|| body["data"].as_array())
        .ok_or(())?;
    let (items, indices) = select(source, req, tv, page_limit(req));
    Ok(
        json!({"items":items,"indices":indices,"hasMore":has_more(body,int(&req["page"]),source.len())}),
    )
}

fn page_limit(req: &Value) -> usize {
    req["limit"].as_u64().unwrap_or(120).min(120) as usize
}

fn select(source: &[Value], req: &Value, tv: bool, limit: usize) -> (Vec<Card>, Vec<usize>) {
    let swift = req["profile"] == "swift";
    let latest = req["latest"] == true;
    let query = text(&req["query"]);
    let year = int(&req["year"]);
    let mut seen = HashSet::new();
    let mut search_slots = HashMap::new();
    let mut items = Vec::new();
    let mut indices = Vec::new();
    for (index, row) in
        source
            .iter()
            .enumerate()
            .take(if tv && !latest { source.len() } else { 120 })
    {
        if items.len() >= limit {
            break;
        }
        let candidate = if swift {
            summary(row)
        } else {
            card(row, tv, latest)
        };
        let Some(item) = candidate else {
            continue;
        };
        if !tv && !seen.insert(item.liberty) {
            continue;
        }
        if req["series"]
            .as_bool()
            .is_some_and(|series| series != item.series)
            || year > 0 && item.year != year
        {
            continue;
        }
        let mut alternative = clean(&row["name"]["alternative"], tv);
        if !tv && !valid_name(&alternative, 180) {
            alternative.clear();
        }
        if !matches_query(query, &[&item.title, &item.original, &alternative], tv) {
            continue;
        }
        if tv && !latest {
            // Android search keeps the last matching row at the first ID's position.
            let slot = *search_slots.entry(item.liberty).or_insert(items.len());
            if slot < items.len() {
                indices[slot] = index;
                items[slot] = item;
                continue;
            }
        }
        indices.push(index);
        items.push(item);
    }
    (items, indices)
}

pub(super) fn episodes(release: &Value, tv: bool) -> (i32, String) {
    let id = int(&release["id"]);
    let eps = rows(&release["episodes"]);
    let voiced = rows(&release["members"])
        .iter()
        .take(if tv { usize::MAX } else { 200 })
        .any(|m| m["role"]["value"] == "voicing");
    if id <= 0 || !voiced || !(1..=9999).contains(&eps.len()) {
        return (0, String::new());
    }
    let mut seen = vec![false; eps.len() + 1];
    let mut preview = String::new();
    let mut ordinal = 0;
    for ep in eps {
        let n = int(&ep["ordinal"]);
        if int(&ep["release_id"]) != id
            || !(1..=eps.len() as i32).contains(&n)
            || seen[n as usize]
            || !has_video(ep)
        {
            return (0, String::new());
        }
        seen[n as usize] = true;
        if !tv && n > ordinal {
            let frame = image(id, &ep["preview"], true, tv);
            if !frame.is_empty() {
                preview = frame;
                ordinal = n;
            }
        }
    }
    (eps.len() as i32, preview)
}

pub(super) fn verify(body: &Value, req: &Value, tv: bool) -> Result<Value, ()> {
    let source = if tv {
        body.as_array()
    } else {
        body["data"].as_array()
    }
    .ok_or(())?;
    let candidates = req["candidates"].as_array().ok_or(())?;
    if candidates.len() > 50 {
        return Err(());
    }
    let latest = req["latest"] == true;
    let mut index = HashMap::new();
    for row in source.iter().take(if tv { source.len() } else { 100 }) {
        let id = int(&row["id"]);
        if index.insert(id, Some(row)).is_some() && tv {
            // Conflicting records in a TV batch cannot confirm availability.
            index.insert(id, None);
        }
    }
    let mut seen = HashSet::new();
    let mut items = Vec::new();
    for row in candidates {
        let Some(mut item) = card(row, tv, latest) else {
            continue;
        };
        let Some(Some(release)) = index.get(&item.liberty) else {
            continue;
        };
        let (count, frame) = episodes(release, tv);
        if (item.series && count < 2) || (!item.series && count != 1) {
            continue;
        }
        if tv {
            let identity = if item.shiki > 0 {
                item.shiki
            } else {
                -item.liberty
            };
            if !seen.insert(identity) || latest && count != item.episodes {
                continue;
            }
        } else {
            if !frame.is_empty() {
                item.backdrop = frame;
            }
            if item.backdrop.is_empty() {
                item.backdrop.clone_from(&item.poster);
            }
            let verified = genres(release);
            if !verified.is_empty() {
                item.genres = verified;
            }
        }
        item.episodes = count;
        items.push(item);
    }
    Ok(json!({"items":items}))
}

// Episode selection is independent of the current studio's HLS availability.
pub(super) fn detail(body: &Value, id: i32) -> Result<Value, ()> {
    if id <= 0 || !allowed(body) || !body["id"].is_number() || int(&body["id"]) != id {
        return Err(());
    }
    let numbers: BTreeSet<_> = body["episodes"]
        .as_array()
        .ok_or(())?
        .iter()
        .filter(|row| row["release_id"].is_number() && int(&row["release_id"]) == id)
        .filter(|row| row["ordinal"].is_number())
        .map(|row| int(&row["ordinal"]))
        .filter(|n| (1..=99999).contains(n))
        .collect();
    Ok(json!({"episodes":numbers}))
}
