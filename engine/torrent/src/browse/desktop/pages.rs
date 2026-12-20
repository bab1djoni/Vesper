use super::*;
use futures_util::{future::LocalBoxFuture, FutureExt};
use tokio::time::{timeout_at, Instant};
use vesper_torrent::provider_policy as rules;

#[derive(Default)]
pub(super) struct Page {
    pub items: Vec<Value>,
    pub more: bool,
    pub ok: bool,
}
impl Page {
    pub fn good(items: Vec<Value>, more: bool) -> Self {
        Self {
            items,
            more,
            ok: true,
        }
    }
    fn empty() -> Self {
        Self::good(vec![], false)
    }
}

pub(super) fn card(mut row: Value) -> Value {
    for (name, value) in [
        ("original", json!("")),
        ("poster", json!("")),
        ("backdrop", json!("")),
        ("overview", json!("")),
        ("anime", json!(false)),
        ("series", json!(false)),
        ("year", json!(0)),
        ("episodes", json!(0)),
        ("season", json!(1)),
        ("liberty", json!(0)),
        ("shiki", json!(0)),
        ("minutes", json!(0)),
        ("rating", json!(0)),
        ("genres", json!([])),
        ("countries", json!([])),
    ] {
        if row[name].is_null() {
            row[name] = value
        }
    }
    row
}
pub fn facts(rows: &[Value]) -> Vec<Value> {
    rows.iter()
        .map(|row| {
            let mut v = row.clone();
            for field in ["poster", "backdrop"] {
                v[field] = json!(!text(&row[field]).is_empty());
            }
            v
        })
        .collect()
}
pub fn select(rows: &[Value], choice: &Value) -> Vec<Value> {
    array(&choice["indices"])
        .iter()
        .filter_map(|i| rows.get(i.as_u64()? as usize).cloned())
        .collect()
}
pub fn filtered(rows: &[Value], filter: &Value) -> Result<Vec<Value>, ()> {
    Ok(select(
        rows,
        &dispatch(&json!({"op":"filter","filter":filter,"items":facts(rows)}))?,
    ))
}

fn scope(raw: &str, page: i64, filter: &Value) -> String {
    let key = |field: &str| {
        let mut labels: Vec<_> = array(&filter[field])
            .iter()
            .map(|x| text(x).trim())
            .filter(|s| !s.is_empty())
            .collect();
        labels.sort_unstable();
        labels.dedup();
        labels.into_iter().map(escape).collect::<Vec<_>>().join(",")
    };
    format!(
        "q={}|p={page}|f=s{},e{},r{},o0,w0,i{},x{},y{},n{}",
        escape(&fold(raw)),
        num(&filter["start"]),
        num(&filter["end"]),
        num(&filter["rating"]),
        key("include"),
        key("exclude"),
        key("yes"),
        key("no")
    )
}

async fn rutube(s: &Session, title: &str, year: i64) -> Result<Page, ()> {
    if title.is_empty() {
        return Ok(Page::empty());
    }
    let films = s
        .json(&format!(
            "https://rutube.ru/api/search/video/?vesper=cards-v1&year={year}&query={}",
            escape(title)
        ))
        .await?;
    let rows = films
        .as_array()
        .ok_or(())?
        .iter()
        .take(100)
        .filter(|r| {
            let id = text(&r["id"]);
            id.strip_prefix("rutube-")
                .is_some_and(|s| s.len() == 32 && s.bytes().all(|b| b.is_ascii_hexdigit()))
                && !text(&r["name"]).is_empty()
                && matches!(text(&r["type"]), "series" | "movie")
                && text(&r["poster"]).starts_with("https://pic.rtbcdn.ru/")
                && !text(&r["poster"]).contains('#')
        })
        .map(|r| {
            card(json!({
                "id": r["id"], "title": r["name"], "year": r["year"], "series": r["type"]=="series",
                "poster": r["poster"], "backdrop": r["poster"], "rating": r["imdbRating"]
            }))
        })
        .collect();
    Ok(Page::good(rows, false))
}

pub async fn load(
    s: &Session,
    v: &Value,
    send: impl Fn(Value) -> Result<(), ()>,
) -> Result<Value, ()> {
    let section = text(&v["section"]);
    let page = num(&v["page"]).max(1);
    let raw = text(&v["query"])
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ");
    let raw = raw.chars().take(120).collect::<String>();
    if section == "search" && raw.is_empty() {
        return Ok(json!({"items":[],"hasMore":false}));
    }
    let mut filter = v.get("filter").cloned().unwrap_or_else(|| json!({}));
    if !filter.is_object() {
        return Err(());
    }
    filter["sort"] = json!(0);
    filter["fresh"] = json!(false);
    let add_go = matches!(section, "anime" | "anime-movies" | "anime-series")
        || (section == "search" && page == 1);
    let mut scope = scope(&raw, page, &filter);
    if add_go {
        scope.push_str("|go1");
    }
    if !s.refresh {
        if let Some(hit) = s.cached(
            section,
            &scope,
            if section == "search" {
                rules::SEARCH_TTL
            } else {
                rules::PAGE_TTL
            },
        ) {
            return Ok(hit);
        }
    }
    let parsed =
        dispatch(&json!({"op":"query","query":raw,"latest":v["latest"].as_u64().unwrap_or(2100)}))?;
    let title = text(&parsed["title"]);
    let year = num(&parsed["year"]);
    let f = &filter;
    // Home can show a row as soon as its artwork and filters are ready.
    // Keep these cards out of pagination and the cache until the full page arrives.
    let first = page == 1;
    let home = first && section == "home";
    let shown = std::cell::Cell::new(0);
    let early = std::cell::RefCell::new(Vec::new());
    let show = |items: &[Value]| -> Result<(), ()> {
        if items.len() > shown.get() {
            shown.set(items.len());
            send(json!({"items":items,"preview":true}))?;
        }
        Ok(())
    };
    let ready = |item: &Value| -> Result<(), ()> {
        if !home
            || shown.get() >= 48
            || text(&item["poster"]).is_empty()
            || text(&item["backdrop"]).is_empty()
        {
            return Ok(());
        }
        let mut batch = early.borrow_mut();
        let Some(card) = filtered(std::slice::from_ref(item), f)?.pop() else {
            return Ok(());
        };
        batch.push(card);
        // Keep UI updates bounded even for a long listing.
        if matches!(batch.len(), 6 | 24 | 48) {
            show(&batch)?;
        }
        Ok(())
    };
    let mut jobs: Vec<(&str, LocalBoxFuture<'_, Result<Page, ()>>)> = Vec::new();
    let deadline = Instant::now()
        + Duration::from_secs(if matches!(section, "home" | "anime") {
            18
        } else {
            15
        });
    // Leave time to return completed cards before the outer job is cancelled.
    let listing_deadline = deadline - Duration::from_millis(250);
    let skip = || async { Ok(Page::empty()) }.boxed_local();
    match section {
        "movies" | "series" => {
            let series = section == "series";
            jobs.push((
                "zona",
                zona::listing(s, series, page, f, None, listing_deadline, &ready).boxed_local(),
            ));
            jobs.push((
                "feed",
                if first {
                    zona::supplement(s, series, if series { 8 } else { 12 }, f).boxed_local()
                } else {
                    skip()
                },
            ));
        }
        "home" => {
            jobs.push((
                "movies",
                zona::listing(s, false, page, f, None, listing_deadline, &ready).boxed_local(),
            ));
            jobs.push((
                "series",
                zona::listing(s, true, page, f, None, listing_deadline, &ready).boxed_local(),
            ));
            jobs.push(("anime", anime::kind(s, true, page, f).boxed_local()));
            for (name, series) in [("feedMovies", false), ("feedSeries", true)] {
                jobs.push((
                    name,
                    if first {
                        zona::supplement(s, series, 4, f).boxed_local()
                    } else {
                        skip()
                    },
                ))
            }
        }
        "anime" => {
            jobs.push((
                "series",
                anime::liberty(s, Some(true), page, f, None).boxed_local(),
            ));
            jobs.push((
                "movies",
                anime::liberty(s, Some(false), page, f, None).boxed_local(),
            ));
        }
        "anime-movies" | "anime-series" => jobs.push((
            "anime",
            anime::kind(s, section == "anime-series", page, f).boxed_local(),
        )),
        "search" => {
            let zona_year = if year == 0 && f["start"] == f["end"] {
                num(&f["start"])
            } else {
                year
            };
            jobs.push((
                "zona",
                if first {
                    zona::listing(
                        s,
                        false,
                        page,
                        f,
                        Some((title, zona_year)),
                        listing_deadline,
                        &ready,
                    )
                    .boxed_local()
                } else {
                    skip()
                },
            ));
            jobs.push((
                "liberty",
                if first {
                    anime::liberty(s, None, page, f, Some((title, year))).boxed_local()
                } else {
                    skip()
                },
            ));
            jobs.push(("feed", zona::search(s, title, year, page).boxed_local()));
            jobs.push((
                "rutube",
                if first {
                    rutube(s, title, year).boxed_local()
                } else {
                    skip()
                },
            ));
            jobs.push((
                "shiki",
                anime::shiki(s, None, page, f, Some((title, year))).boxed_local(),
            ));
        }
        _ => return Err(()),
    }
    if add_go && v["clientCards"] != true {
        let series = match section {
            "anime-movies" => Some(false),
            "anime-series" => Some(true),
            _ => None,
        };
        let term = if section == "search" { title } else { "" };
        jobs.push((
            "animego",
            anime::go(s, series, page, term, year).boxed_local(),
        ));
    }
    let mut pending = stream::iter(jobs.into_iter().enumerate().map(
        |(index, (name, job))| async move {
            (
                index,
                name,
                timeout_at(deadline, job)
                    .await
                    .ok()
                    .and_then(Result::ok)
                    .unwrap_or_default(),
            )
        },
    ))
    .buffer_unordered(6);
    let mut parts = Vec::new();
    while let Some((index, name, result)) = pending.next().await {
        if home && shown.get() == 0 && name != "anime" {
            show(&filtered(&result.items, f)?)?;
        }
        parts.push((index, name, result));
    }
    // Completion order only affects the preview. Keep source priority stable for deduplication.
    parts.sort_unstable_by_key(|row| row.0);
    let mut parts: Vec<_> = parts
        .into_iter()
        .map(|(_, name, result)| (name, result))
        .collect();
    if section == "anime"
        && parts
            .iter()
            .filter(|(name, _)| *name != "animego")
            .all(|(_, p)| p.items.is_empty())
        && (first || parts.iter().any(|(name, p)| *name != "animego" && !p.ok))
    {
        for (name, p) in parts.iter_mut().filter(|(name, _)| *name != "animego") {
            let backup = timeout_at(
                deadline,
                anime::shiki(s, Some(*name == "series"), page, f, None),
            )
            .await
            .ok()
            .and_then(Result::ok)
            .unwrap_or_default();
            if !backup.items.is_empty() || !backup.ok {
                s.stale();
                *p = backup
            }
        }
    }
    parts.retain(|(name, p)| *name != "animego" || !p.items.is_empty());
    let mut sources = vec![];
    let mut rows = vec![];
    for (name, p) in parts {
        if !p.ok {
            s.stale()
        }
        sources.push(json!({"name":name,"count":p.items.len(),"ok":p.ok,"more":p.more}));
        rows.extend(p.items);
    }
    let plan = dispatch(
        &json!({"op":"page","section":section,"page":page,"query":title,"year":year,
        "filter":f,"sources":sources,"items":facts(&rows)}),
    )?;
    let items = select(&rows, &plan);
    // If both cinema sources failed, prefer the last complete home page to anime alone.
    let only_anime = section == "home" && items.iter().all(|r| r["anime"] == true);
    if plan["allOk"] != true && (only_anime || items.iter().any(|r| r["mobile"] == true)) {
        if let Some(hit) = s.cached(section, &scope, rules::STALE_PAGE) {
            return Ok(hit);
        }
    }
    let result = json!({"items":items,"hasMore":plan["hasMore"],"allOk":plan["allOk"],"cacheable":s.cacheable()});
    if plan["allOk"] == true {
        s.save(section, &scope, &result)
    } else if items.is_empty() {
        return s.cached(section, &scope, rules::STALE_PAGE).ok_or(());
    }
    Ok(result)
}
