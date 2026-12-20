use super::{css, get, text, unique, variants, ElementRef, Error, Html, Http, Stream, Target, DUB};

const PLAYER: &str = "https://player.ladonyvesna2005.info";
use crate::provider_url::DUB_PATH as PATH;

pub(super) fn matches_card(link: ElementRef<'_>, target: &Target<'_>) -> bool {
    // The year itself is a link. HTML5 parsers close the outer anchor before it.
    let card = link
        .parent()
        .and_then(ElementRef::wrap)
        .filter(|e| e.value().classes().any(|name| name == "th-item"))
        .unwrap_or(link);
    let year = format!("{} ", target.query.year);
    let season = format!("{} сезон", target.season);
    let metadata = css(".th-subtitle");
    card.select(&metadata).any(|e| text(e).starts_with(&year))
        && (!target.query.series() || card.select(&metadata).any(|e| text(e) == season))
}

pub(super) fn frame(doc: &Html, target: &Target<'_>) -> Option<String> {
    let meta = doc.select(&css(".fmeta")).next()?;
    let year = format!("{DUB}/xfsearch/year/{}/", target.query.year);
    let links = css("a[href]");
    if !text(meta).contains("Аниме")
        || !meta.select(&links).any(|e| e.attr("href") == Some(&year))
        || meta
            .select(&links)
            .any(|e| e.attr("href") == Some("https://anidub.com/anime_movie/"))
            == target.query.series()
        || !text(doc.select(&css("h4")).next()?).starts_with(&format!("Сезон {},", target.season))
    {
        return None;
    }
    let frames = css("iframe#playeriframe[src]");
    let frame = unique(doc.select(&frames).filter_map(|e| e.attr("src")))?;
    let path = frame
        .strip_prefix(PLAYER)?
        .strip_prefix("/index.php?v=")?
        .strip_suffix("&playlist")?;
    PATH.is_match(path).then(|| frame.to_owned())
}

fn selected_path(body: &str, episode: i32) -> Option<String> {
    let doc = Html::parse_document(body);
    let selector = css("option[value]");
    let label = format!("{episode} серия");
    unique(doc.select(&selector).filter_map(|e| {
        let name = text(e);
        (name == label || episode == 0 && name == "1 серия").then_some(e.attr("value")?)
    }))
    .map(str::to_owned)
}

// Only repeat the failed player request, never the title search. Refresh
// already has its own budget for changing CDNs.
pub(super) async fn player(http: &Http, url: &str) -> Result<String, Error> {
    match get(http, url).await {
        Err(Error::Network | Error::Status(408 | 500 | 502..=504)) => get(http, url).await,
        result => result,
    }
}

pub(super) async fn options(http: &Http, body: &str, episode: i32) -> Result<Vec<Stream>, Error> {
    let Some(path) = selected_path(body, episode) else {
        return Ok(vec![]);
    };
    master(http, &path, true).await
}

async fn master(http: &Http, path: &str, retry: bool) -> Result<Vec<Stream>, Error> {
    if !PATH.is_match(path) {
        return Ok(vec![]);
    }
    let url = format!("{PLAYER}/vid.php?v={}", path.replace('/', "%2F"));
    let playlist = if retry {
        player(http, &url).await?
    } else {
        get(http, &url).await?
    };
    Ok(variants(&playlist)
        .into_iter()
        .filter_map(|(height, url)| {
            if !crate::provider_url::allowed("anidub", url, path) {
                return None;
            }
            let mut row = Stream::new(height, url, "AniDUB");
            row.master = path.to_owned();
            Some(row)
        })
        .collect())
}

// Master and chunks must use the same client identification. A new master may
// assign another CDN, but never silently change the selected episode or quality.
pub(super) async fn refresh(http: &Http, path: &str, height: i32) -> Result<Vec<Stream>, Error> {
    const MAX_MASTERS: usize = 4;
    let mut failed_cdn = None;
    for attempt in 0..MAX_MASTERS {
        let rows = match master(http, path, false).await {
            Err(Error::Network | Error::Status(500..=599)) if attempt == 0 => continue,
            result => result?,
        };
        let Some(row) = rows.into_iter().find(|r| r.height == height) else {
            return Ok(vec![]);
        };
        let cdn = url::Url::parse(&row.url)
            .map_err(|_| Error::Invalid)?
            .origin();
        // Spend the second playlist request on a different CDN if the master can offer one.
        if attempt + 1 < MAX_MASTERS && failed_cdn.as_ref() == Some(&cdn) {
            continue;
        }
        match get(http, &row.url).await {
            Ok(body)
                if body.starts_with("#EXTM3U")
                    && body.contains("#EXTINF:")
                    && body.contains("#EXT-X-ENDLIST") =>
            {
                return Ok(vec![row])
            }
            Ok(_) if attempt == 0 => continue,
            Ok(_) => return Ok(vec![]),
            Err(Error::Network) if attempt == 0 => failed_cdn = Some(cdn),
            Err(Error::Status(500..=599)) if attempt == 0 => continue,
            Err(error) => return Err(error),
        }
    }
    Ok(vec![])
}
