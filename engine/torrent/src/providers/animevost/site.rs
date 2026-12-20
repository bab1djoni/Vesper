// The public site exposes the same episode IDs as the API. Never execute
// page scripts or forward a media host supplied by HTML.
use super::{episode_matches, Error, Http, LazyLock, Query, Regex, Search, Stream};
use crate::providers::verified_streams;
use scraper::{ElementRef, Html, Selector};
use serde_json::json;

const SITE: &str = "https://animevost.org";
const LIMIT: usize = 2 << 20;
static PATH: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"\A/tip/[a-z0-9_-]+/([1-9][0-9]{0,8})-[a-z0-9_-]{1,250}\.html\z").unwrap()
});

fn matches(card: ElementRef<'_>, title: &str, id: i32, search: &Search, q: &Query) -> bool {
    let fields = Selector::parse("p").unwrap();
    let mut row = json!({"title":title,"id":id});
    for p in card.select(&fields) {
        let s = p.text().collect::<String>();
        if let Some((label, value)) = s.split_once(':') {
            let key = match label.trim() {
                "Год выхода" => "year",
                "Тип" => "type",
                "Жанр" => "genre",
                _ => continue,
            };
            row[key] = json!(value.trim());
        }
    }
    search.match_id(&row, q) == Some(id)
}

fn release(html: &str, search: &Search, q: &Query) -> Option<(String, i32)> {
    let doc = Html::parse_document(html);
    let links = Selector::parse(".shortstoryHead a[href]").unwrap();
    let cards = Selector::parse(".shortstory").unwrap();
    let mut found = None;
    for card in doc.select(&cards) {
        let Some(a) = card.select(&links).next() else {
            continue;
        };
        let href = a.attr("href")?;
        let path = href.strip_prefix(SITE).unwrap_or(href);
        let Some(parts) = PATH.captures(path) else {
            continue;
        };
        let id = parts[1].parse().ok()?;
        if matches(card, &a.text().collect::<String>(), id, search, q) {
            if found.as_ref().is_some_and(|(_, prev)| *prev != id) {
                return None;
            }
            found = Some((format!("{SITE}{path}"), id));
        }
    }
    found
}

fn media_id(html: &str, id: i32, search: &Search, q: &Query) -> Option<u64> {
    let doc = Html::parse_document(html);
    let card = doc
        .select(&Selector::parse(".shortstory").unwrap())
        .next()?;
    let heading = card
        .select(&Selector::parse(".shortstoryHead h1").unwrap())
        .next()?;
    if !matches(card, &heading.text().collect::<String>(), id, search, q) {
        return None;
    }
    let mut lists = html.split("var data = {").skip(1);
    let raw = lists
        .next()?
        .split_once("};")?
        .0
        .trim()
        .trim_end_matches(',');
    if lists.next().is_some() {
        return None;
    }
    let mut found = None;
    for entry in raw.split(',') {
        let (key, value) = entry.split_once(':')?;
        let label: String = serde_json::from_str(key).ok()?;
        if !episode_matches(&label, q.episode) {
            continue;
        }
        let value: String = serde_json::from_str(value).ok()?;
        if found.is_some()
            || value.len() > 12
            || value.starts_with('0')
            || !value.bytes().all(|b| b.is_ascii_digit())
        {
            return None;
        }
        found = Some(value.parse().ok()?);
    }
    found
}

pub(super) async fn resolve(http: &Http, search: &Search, q: &Query) -> Result<Vec<Stream>, Error> {
    let Some(name) = search.queries.first() else {
        return Ok(vec![]);
    };
    let term = crate::endpoints::escape(&super::base(name).0);
    let url = format!("{SITE}/index.php?do=search&subaction=search&story={term}");
    let Some((url, id)) = release(&http.get(&url, LIMIT).await?, search, q) else {
        return Ok(vec![]);
    };
    let Some(video) = media_id(&http.get(&url, LIMIT).await?, id, search, q) else {
        return Ok(vec![]);
    };
    let probe = |height| async move {
        let path = if height == 720 { "720/" } else { "" };
        let url = format!("https://video.animetop.info/{path}{video}.mp4");
        Ok(http
            .probe(&url, None)
            .await?
            .then(|| Stream::new(height, url, "AnimeVost")))
    };
    let (hd, sd) = tokio::join!(probe(720), probe(480));
    verified_streams([hd, sd])
}

#[test]
fn rejects_ambiguous_or_foreign_data() {
    use super::tests::SITE_CARD;
    let q = super::tests::query();
    let s = Search::new(&q);
    for html in [
        SITE_CARD.replace("/tip/", "https://other.invalid/tip/"),
        SITE_CARD.replace("2006", "2005"),
        format!("{}{}", SITE_CARD, SITE_CARD.replace("154", "155")),
    ] {
        assert!(release(&html, &s, &q).is_none());
    }
    for raw in [
        r#""1 серия":"123""#,
        r#""2 серия":"123","02 серия":"124""#,
        r#""2 серия":"../123""#,
    ] {
        assert!(media_id(&format!("{SITE_CARD}var data = {{{raw}}};"), 154, &s, &q).is_none());
    }
}
