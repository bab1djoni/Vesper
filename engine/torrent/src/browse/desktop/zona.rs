use super::*;
use pages::{card, Page};
use regex::Regex;
use std::sync::LazyLock;
use tokio::time::{timeout_at, Instant};
fn valid_path(path: &str, series: bool) -> bool {
    static PATH: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"^/(?:movies|tvseries)/[a-z0-9][a-z0-9-]{0,110}$").unwrap());
    PATH.is_match(path) && path.starts_with("/tvseries/") == series
}
async fn exact(s: &Session, film: &Value, unique: bool) -> Result<Option<Value>, ()> {
    let title = text(&film["title"]).trim();
    if !(1900..=2100).contains(&num(&film["year"])) || super::super::normalized(title).is_empty() {
        return Ok(None);
    }
    let html = s
        .get(&endpoints::zona(false, title, "", 1), Listing)
        .await?;
    let result = dispatch(
        &json!({"op":"zona.list","page":1,"html":&*html,"year":film["year"],"series":film["series"],"unique":unique,"exactTitle":title}),
    )?;
    Ok(array(&result["cards"]).first().cloned())
}
pub async fn path(s: &Session, film: &Value) -> Result<String, ()> {
    resolve(s, film, false).await
}
pub async fn resolve(s: &Session, film: &Value, by_title: bool) -> Result<String, ()> {
    let series = film["series"] == true;
    let id = text(&film["id"]);
    let path = if let Some(path) = id.strip_prefix("zona/") {
        format!("/{path}")
    } else if by_title || id.starts_with(if series { "num-tv-" } else { "num-movie-" }) {
        exact(s, film, true)
            .await?
            .map(|row| text(&row["path"]).to_owned())
            .unwrap_or_default()
    } else {
        String::new()
    };
    Ok(if valid_path(&path, series) {
        path
    } else {
        String::new()
    })
}
async fn detail(s: &Session, row: &Value) -> Result<Value, ()> {
    let path = text(&row["path"]);
    if !valid_path(path, row["series"] == true) {
        return Err(());
    }
    let mut request = row.clone();
    request["html"] = json!(&*s.get(&format!("{ZONA}{path}"), Detail).await?);
    request["op"] = json!("zona.detail");
    let mut film = dispatch(&request)?;
    film["id"] = json!(format!("zona{path}"));
    film["year"] = row["year"].clone();
    film["series"] = row["series"].clone();
    // The client decodes the background and can retry mirrors. A separate
    // HEAD for every card delays the listing and can reject a working GET.
    if !vesper_torrent::image_url::gallery(text(&film["backdrop"])) {
        film["backdrop"] = json!("")
    }
    Ok(card(film))
}
fn single<'a>(filter: &'a Value, field: &str) -> Option<&'a str> {
    match array(&filter[field]) {
        [v] if !text(v).is_empty() => Some(text(v)),
        _ => None,
    }
}
async fn section_url(s: &Session, series: bool, page: i64, f: &Value) -> String {
    let url = endpoints::zona(series, "", "", 1);
    let genre = single(f, "include");
    let country = single(f, "yes");
    let options = if genre.is_some() || country.is_some() {
        match s.get(&url, Listing).await {
            Ok(body) => dispatch(&json!({"op":"zona.list","html":&*body})).ok(),
            Err(_) => None,
        }
    } else {
        None
    };
    let slug = |field: &str, name: Option<&str>| {
        let name = super::super::label(name?, field == "countries");
        options.as_ref()?[field]
            .as_object()?
            .iter()
            .find(|(k, _)| super::super::label(k, field == "countries") == name)
            .map(|(_, v)| text(v).to_owned())
    };
    let year = num(&f["start"]);
    let rating = num(&f["rating"]);
    let rules = endpoints::filters(
        slug("genres", genre).into_iter().collect(),
        slug("countries", country).into_iter().collect(),
        year,
        num(&f["end"]),
        rating,
    );
    endpoints::zona(series, "", &rules, page)
}
pub async fn listing(
    s: &Session,
    series: bool,
    page: i64,
    f: &Value,
    query: Option<(&str, i64)>,
    deadline: Instant,
    ready: &dyn Fn(&Value) -> Result<(), ()>,
) -> Result<Page, ()> {
    let (url, year) = match query {
        Some((title, year)) => (endpoints::zona(false, title, "", 1), year),
        None => (section_url(s, series, page, f).await, 0),
    };
    enum Source {
        Web(Value),
        Mobile(Page),
    }
    let web = async {
        let html = s.get(&url, Listing).await?;
        let rows = dispatch(&json!({"op":"zona.list","html":&*html,"page":page,"year":year}))?;
        if page == 1
            && query.is_none()
            && !url.contains("/filter/")
            && array(&rows["cards"]).is_empty()
        {
            return Err(());
        }
        Ok(Source::Web(rows))
    };
    let backup = async {
        mobile::listing(s, series, page, query, deadline)
            .await
            .map(Source::Mobile)
    };
    // The mobile API uses different filters and pagination. Only race it
    // on the first unfiltered page or a title search.
    let source = if page == 1 && !url.contains("/filter/") {
        mobile::first_listing(
            web,
            backup,
            |s| matches!(s, Source::Mobile(p) if !p.items.is_empty()),
            mobile::BACKUP_DELAY,
        )
        .await?
    } else {
        match web.await {
            Ok(rows) => rows,
            Err(()) => backup.await?,
        }
    };
    let rows = match source {
        Source::Mobile(page) => return Ok(page),
        Source::Web(rows) => rows,
    };
    let jobs = array(&rows["cards"]).iter().map(|row| async move {
        let item = detail(s, row).await?;
        ready(&item)?;
        Ok(item)
    });
    let mut result = Page::good(vec![], query.is_none() && rows["hasMore"] == true);
    for answer in completed(jobs, deadline).await {
        match answer {
            Err(_) => result.ok = false,
            Ok(row)
                if !text(&row["poster"]).is_empty()
                    && (query.is_some() || !text(&row["backdrop"]).is_empty()) =>
            {
                result.items.push(row)
            }
            _ => {}
        }
    }
    Ok(result)
}
// A slow first card must not block later cards. Keep source order even
// when the page deadline expires with requests still in flight.
async fn completed<F: std::future::Future<Output = Result<Value, ()>>>(
    jobs: impl Iterator<Item = F>,
    deadline: Instant,
) -> Vec<Result<Value, ()>> {
    let mut pending = stream::iter(
        jobs.enumerate()
            .map(|(index, job)| async move { (index, job.await) }),
    )
    .buffer_unordered(12);
    let mut done = Vec::new();
    loop {
        match timeout_at(deadline, pending.next()).await {
            Ok(Some(pair)) => done.push(pair),
            Ok(None) => break,
            Err(_) => {
                done.push((usize::MAX, Err(())));
                break;
            }
        }
    }
    done.sort_unstable_by_key(|(index, _)| *index);
    done.into_iter().map(|(_, value)| value).collect()
}

#[tokio::test]
async fn deadline_keeps_later_cards_and_reports_partial_page() {
    let jobs = (0..3).map(|i| async move {
        if i == 0 {
            std::future::pending::<()>().await
        }
        Ok(json!(i))
    });
    let items = completed(jobs, Instant::now() + Duration::from_millis(20)).await;
    assert_eq!(items, vec![Ok(json!(1)), Ok(json!(2)), Err(())]);
}

pub(super) async fn feed(s: &Session, name: &str, series: Option<bool>) -> Result<Vec<Value>, ()> {
    let raw = s.get(&endpoints::feed(name), Feed).await?;
    let body = crate::release_feed::reply(raw.as_bytes().to_vec(), series).map_err(|_| ())?;
    let mut rows: Vec<Value> = serde_json::from_slice(&body).map_err(|_| ())?;
    for row in &mut rows {
        let kind = if row["series"] == true { "tv" } else { "movie" };
        row["id"] = json!(format!("num-{kind}-{}", num(&row["id"])));
    }
    Ok(rows)
}
async fn artwork(s: &Session, row: &Value) -> Result<Option<Value>, ()> {
    let Some(hit) = exact(s, row, false).await? else {
        return Ok(None);
    };
    let mut film = detail(s, &hit).await?;
    if text(&film["poster"]).is_empty() && text(&film["backdrop"]).is_empty() {
        return Ok(None);
    }
    film["id"] = row["id"].clone();
    if film["rating"].as_f64().unwrap_or_default() <= 0. {
        film["rating"] = row["rating"].clone()
    }
    Ok(Some(film))
}
async fn enrich(s: &Session, rows: &[Value], search: bool) -> Page {
    let mut page = Page::good(vec![], false);
    let mut pending = stream::iter(rows.iter().map(|r| artwork(s, r))).buffered(6);
    while let Some(result) = pending.next().await {
        match result {
            Err(_) => page.ok = false,
            Ok(Some(film))
                if if search {
                    !array(&film["genres"]).is_empty()
                } else {
                    !text(&film["poster"]).is_empty() && !text(&film["backdrop"]).is_empty()
                } =>
            {
                page.items.push(film)
            }
            _ => {}
        }
    }
    page
}
pub async fn supplement(s: &Session, series: bool, target: usize, f: &Value) -> Result<Page, ()> {
    let rows = feed(s, if series { "tv_id" } else { "movies_id" }, Some(series)).await?;
    let mut output = Page::good(vec![], false);
    for chunk in rows[..rows.len().min(64)].chunks(6) {
        let page = enrich(s, chunk, false).await;
        output.items.extend(
            pages::filtered(&page.items, f)?
                .into_iter()
                .take(target - output.items.len()),
        );
        output.ok &= page.ok;
        if !output.ok || output.items.len() == target {
            break;
        }
    }
    Ok(output)
}
pub async fn search(s: &Session, title: &str, year: i64, page: i64) -> Result<Page, ()> {
    let (movies, series) = tokio::join!(
        feed(s, "movies_id", Some(false)),
        feed(s, "tv_id", Some(true))
    );
    let ok = movies.is_ok() || series.is_ok();
    let mut hits = movies.unwrap_or_default();
    hits.extend(series.unwrap_or_default());
    let primary = hits.len();
    let choose = |rows: &[Value]| {
        dispatch(
            &json!({"op":"feed","items":rows,"primary":primary,"page":page,"query":title,"year":year}),
        )
    };
    let mut plan = choose(&hits)?;
    if plan["extra"] == true {
        for batch in futures_util::future::join_all(
            ["legends_id", "cartoons_id", "cartoons_tv_id"]
                .into_iter()
                .map(|name| feed(s, name, None)),
        )
        .await
        .into_iter()
        .flatten()
        {
            hits.extend(batch)
        }
        if hits.len() > primary {
            plan = choose(&hits)?
        }
    }
    let mut out = enrich(s, &pages::select(&hits, &plan), true).await;
    out.more = plan["hasMore"] == true;
    out.ok &= ok;
    Ok(out)
}
