// Alternate Zona metadata when the web catalog is unavailable. Keep feed IDs
// for bookmarks. Mobile IDs are not web slugs or TMDB IDs.
use super::*;
use pages::{card, Page};
use std::collections::BTreeSet;
use vesper_torrent::{exact_mobile, mobile_search};

fn image(id: i64, kind: &str) -> String {
    if !(1..=i32::MAX as i64).contains(&id) {
        return String::new();
    }
    format!(
        "https://img1.zonapic.com/images/{kind}/{}/{id}.jpg",
        id / 1000
    )
}

fn film(row: &Value) -> Option<Value> {
    let series = match text(&row["_type"]) {
        "Movie" => false,
        "Serial" => true,
        _ => return None,
    };
    let id = text(&row["id"]).parse::<i32>().ok()?;
    let title = text(&row["name"]["ru"]).trim();
    let year = num(&row["year"]);
    if id <= 0
        || id.to_string() != text(&row["id"])
        || !(1900..=2100).contains(&year)
        || title.is_empty()
        || title.encode_utf16().count() > 250
    {
        return None;
    }
    // Counts in Film are used to synthesize 1...n when no guide is available.
    // Never use the total across seasons or fill gaps in a series.
    let episodes = if series {
        let (seasons, first) = episode_numbers(row, 1);
        if seasons.is_empty() {
            return None;
        }
        first
            .iter()
            .copied()
            .zip(1..)
            .take_while(|(a, b)| a == b)
            .count()
    } else {
        0
    };
    let original = text(&row["name"]["original"]);
    let overview = text(&row["description"]["ru"]);
    let rating = row["ratings"]["zona"]["value"]
        .as_f64()
        .filter(|v| (0.0..=10.0).contains(v))
        .unwrap_or_default();
    let poster = image(id.into(), "film_240");
    let backdrop = image(num(&row["backdropId"]), "backdrop_1280");
    Some(card(json!({
        "id":format!("mzona-{id}"),"mobile":true,"title":title,"year":year,"series":series,"episodes":episodes,
        "original":original.chars().take(250).collect::<String>(),
        "minutes":num(&row["runtime"]).clamp(0,10000),"rating":rating,
        "overview":overview.chars().take(4096).collect::<String>(),
        "poster":poster,"backdrop":if backdrop.is_empty(){&poster}else{&backdrop}
    })))
}

fn exact<'a>(cards: &'a Value, item: &Value) -> Option<&'a Value> {
    exact_mobile(
        cards,
        text(&item["title"]),
        text(&item["original"]),
        num(&item["year"]).try_into().ok()?,
        item["series"] == true,
        text(&item["id"]).strip_prefix("mzona-"),
    )
}

async fn related(s: &Session, seed: &Value) -> Result<(Option<Value>, Vec<Value>), ()> {
    // Use the release title as a discovery query. Only an unambiguous exact
    // match inherits its identity. Other results remain independent cards.
    let title = text(&seed["title"]);
    let term = if seed["series"] == true {
        title
            .split(|c: char| !c.is_alphanumeric())
            .find(|word| word.chars().count() >= 5)
            .unwrap_or(title)
    } else {
        title
    };
    let cards = s.json(&mobile_search(term)).await?;
    let rows = cards["data"]
        .as_array()
        .filter(|a| a.len() <= 200)
        .ok_or(())?;
    let matched = exact(&cards, seed).and_then(film).map(|mut hit| {
        hit["id"] = seed["id"].clone();
        if hit["rating"] == 0.0 {
            hit["rating"] = seed["rating"].clone()
        }
        hit["countries"] = seed["countries"].clone();
        hit
    });
    let other = rows
        .iter()
        .filter_map(film)
        .filter(|r| r["series"] == seed["series"])
        .take(16)
        .collect();
    Ok((matched, other))
}

pub(super) async fn listing(
    s: &Session,
    series: bool,
    page: i64,
    query: Option<(&str, i64)>,
    deadline: tokio::time::Instant,
) -> Result<Page, ()> {
    let mut result = Page::default();
    if let Some((title, year)) = query {
        let cards = s.json(&mobile_search(title)).await?;
        let rows = cards["data"]
            .as_array()
            .filter(|a| a.len() <= 200)
            .ok_or(())?;
        result.items = rows
            .iter()
            .filter(|r| year == 0 || num(&r["year"]) == year)
            .filter_map(film)
            .collect();
    } else {
        const SIZE: usize = 12;
        let feed = zona::feed(s, if series { "tv_id" } else { "movies_id" }, Some(series)).await?;
        let offset = (page as usize - 1).saturating_mul(SIZE);
        let rows = feed.get(offset..).unwrap_or_default();
        result.more = rows.len() > SIZE;
        let mut extra = Vec::new();
        let mut seen = BTreeSet::new();
        for group in rows[..rows.len().min(SIZE)].chunks(6) {
            let answers = futures_util::future::join_all(group.iter().map(|seed| async move {
                tokio::time::timeout_at(deadline, related(s, seed))
                    .await
                    .unwrap_or(Err(()))
            }))
            .await;
            if answers.iter().all(Result::is_err) {
                break;
            }
            for (hit, others) in answers.into_iter().flatten() {
                result.items.extend(hit);
                extra.extend(
                    others
                        .into_iter()
                        .filter(|v| seen.insert(text(&v["id"]).to_owned())),
                );
            }
            if extra.len() >= 20 {
                break;
            }
        }
        result.items.extend(extra.into_iter().take(20));
    }
    // A partial page must never replace a complete cached result.
    Ok(result)
}

// Don't duplicate a fast web request. If it stalls, take the first usable
// result. An empty mobile page must not beat a pending web page.
pub(super) async fn first_listing<T>(
    web: impl std::future::Future<Output = Result<T, ()>>,
    backup: impl std::future::Future<Output = Result<T, ()>>,
    has_rows: impl Fn(&T) -> bool,
    delay: Duration,
) -> Result<T, ()> {
    tokio::pin!(web, backup);
    match timeout(delay, &mut web).await {
        Ok(Ok(rows)) => return Ok(rows),
        Ok(Err(())) => return backup.await,
        Err(_) => {}
    }
    tokio::select! {
        biased;
        result = &mut web => match result {
            Ok(rows) => Ok(rows),
            Err(()) => backup.await,
        },
        result = &mut backup => match result {
            Ok(rows) if has_rows(&rows) => Ok(rows),
            other => web.await.or(other),
        }
    }
}

pub(super) const BACKUP_DELAY: Duration = Duration::from_millis(750);

// Preserve the TV HTML contract on success. Probe a failed web origin again
// after a short cooldown; never cache the fallback as a healthy web page.
pub(super) async fn tv_listing(s: &Session, v: &Value) -> Result<Value, ()> {
    let series = v["series"] == true;
    let page = num(&v["page"]);
    let query = text(&v["query"]);
    let rules = text(&v["rules"]);
    if !(1..=2000).contains(&page)
        || query.len() > 1024
        || rules.len() > 2048
        || (!rules.is_empty()
            && (!rules.starts_with("/filter/")
                || rules.contains(['?', '#', '\\'])
                || rules.contains("..")))
    {
        return Err(());
    }
    let url = endpoints::zona(series, query, rules, page);
    let web = async {
        let html = s.get(&url, Listing).await?;
        let rows = dispatch(&json!({"op":"zona.list","profile":"tv","html":&*html,"page":page}))?;
        if page == 1 && query.is_empty() && rules.is_empty() && array(&rows["cards"]).is_empty() {
            return Err(());
        }
        Ok::<_, ()>(rows)
    };
    let backup = async {
        let mut rows = if !query.is_empty() {
            if page > 1 {
                return Ok(
                    json!({"mobile":true,"retryMs":90000,"cards":[],"genres":{},"countries":{}}),
                );
            }
            let cards = s.json(&mobile_search(query)).await?;
            cards["data"]
                .as_array()
                .filter(|a| a.len() <= 200)
                .ok_or(())?
                .iter()
                .filter_map(film)
                .collect()
        } else {
            let deadline = tokio::time::Instant::now() + Duration::from_secs(5);
            let mut rows = listing(s, series, page, None, deadline).await?;
            if rows.items.is_empty() {
                let feed =
                    zona::feed(s, if series { "tv_id" } else { "movies_id" }, Some(series)).await?;
                rows.items = feed
                    .into_iter()
                    .skip((page as usize - 1) * 12)
                    .take(12)
                    .collect();
                if rows.items.is_empty() && page == 1 {
                    return Err(());
                }
            }
            std::mem::take(&mut rows.items)
        };
        rows.truncate(40);
        for row in &mut rows {
            if let Some(t) = row["overview"].as_str() {
                row["overview"] = json!(t.chars().take(500).collect::<String>());
            }
        }
        Ok::<_, ()>(json!({"mobile":true,"retryMs":90000,"cards":rows,"genres":{},"countries":{}}))
    };
    if v["cooldown"] == true {
        return match backup.await {
            Ok(rows) if !array(&rows["cards"]).is_empty() => Ok(rows),
            other => web.await.or(other),
        };
    }
    if !rules.is_empty() || page > 1 {
        return match web.await {
            Ok(rows) => Ok(rows),
            Err(()) => backup.await,
        };
    }
    first_listing(
        web,
        backup,
        |v| !array(&v["cards"]).is_empty(),
        BACKUP_DELAY,
    )
    .await
}

#[tokio::test]
async fn delayed_backup_never_replaces_fast_web_or_wins_with_an_empty_result() {
    use std::future::{pending, ready};
    let rows = |n: &i32| *n > 0;
    let unused = async { panic!("backup should not run") };
    assert_eq!(
        first_listing(ready(Ok(1)), unused, rows, BACKUP_DELAY).await,
        Ok(1)
    );
    let late = async {
        tokio::time::sleep(Duration::from_millis(20)).await;
        Ok(1)
    };
    assert_eq!(
        first_listing(late, ready(Ok(0)), rows, Duration::ZERO).await,
        Ok(1)
    );
    for (web, delay) in [(true, Duration::from_millis(5)), (false, BACKUP_DELAY)] {
        let primary = async move {
            if web {
                pending::<()>().await
            }
            Err(())
        };
        let result = timeout(
            Duration::from_millis(250),
            first_listing(primary, ready(Ok(2)), rows, delay),
        )
        .await;
        assert_eq!(result, Ok(Ok(2)));
    }
}

fn episode_numbers(row: &Value, season: i64) -> (BTreeSet<i64>, BTreeSet<i64>) {
    let episodes = &row["episodes"];
    let mut seasons = BTreeSet::new();
    let mut numbers = BTreeSet::new();
    for code in array(episodes).iter().take(10000) {
        let Some((a, b)) = text(code).strip_prefix('S').and_then(|v| v.split_once('E')) else {
            continue;
        };
        let (Ok(sn @ 1..=999), Ok(ep @ 1..=99999)) = (a.parse::<i64>(), b.parse::<i64>()) else {
            continue;
        };
        if format!("S{sn:02}E{ep:02}") != text(code) {
            continue;
        }
        seasons.insert(sn);
        if sn == season {
            numbers.insert(ep);
        }
    }
    (seasons, numbers)
}

pub(super) async fn guide(s: &Session, item: &Value, season: Option<i64>) -> Result<Value, ()> {
    let title = text(&item["title"]);
    if title.is_empty() || title.encode_utf16().count() > 250 {
        return Err(());
    }
    let cards = s.json(&mobile_search(title)).await?;
    let row = exact(&cards, item).ok_or(())?;
    let film = film(row).ok_or(())?;
    let (seasons, numbers) = episode_numbers(row, season.unwrap_or(1));
    let rows: Vec<_> = numbers.iter().map(|n| json!({"number":n})).collect();
    Ok(
        json!({"overview":film["overview"],"backdrop":film["backdrop"],"seasons":seasons,"numbers":numbers,"episodes":rows}),
    )
}
