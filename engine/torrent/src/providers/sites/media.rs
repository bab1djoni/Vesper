use super::{
    css, get, normalize, text, unique, variants, Error, Html, Http, LazyLock, Regex, Stream,
    Target, MEDIA,
};

static SEASON: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\(([0-9]{1,2}) сезон\)").unwrap());
static FRAME: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"\Ahttps://aser\.pro/vod/[0-9]{1,10}\z").unwrap());
static MASTER: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
    r#""(https://a[0-9]+\.aser\.pro/content/stream/[A-Za-z0-9_-]+/0*([1-9][0-9]{0,4})_([0-9]{1,10})/hls/index\.m3u8)""#
).unwrap()
});

pub(super) fn frame(doc: &Html, target: &Target<'_>, heading: &str) -> Option<String> {
    let meta = doc.select(&css(".amd-meta")).next()?;
    let year = format!("{MEDIA}/anime/god/{}/", target.query.year);
    if !meta
        .select(&css("a"))
        .any(|e| e.attr("href") == Some(&year))
        || text(meta).to_lowercase().contains("фильм")
    {
        return None;
    }
    let title = doc
        .select(&css("title"))
        .next()
        .map(text)
        .unwrap_or_default();
    if let Some(cap) = SEASON.captures(&title) {
        if cap[1].parse::<i32>().ok()? != target.season {
            let original = normalize(&target.query.original);
            if target.season > 1
                || original.is_empty()
                || normalize(&text(doc.select(&css(".amd-sub")).next()?)) != original
            {
                return None;
            }
        }
    } else if target.season > 1 && !normalize(heading).ends_with(&format!(" {}", target.season)) {
        return None;
    }
    let episode = target.query.episode.to_string();
    let links = css("a[data-vid][data-vlnk]");
    unique(
        doc.select(&links)
            .filter(|e| e.attr("data-vid") == Some(&episode))
            .filter_map(|e| e.attr("data-vlnk"))
            .filter(|url| FRAME.is_match(url)),
    )
    .map(str::to_owned)
}

pub(super) async fn options(
    http: &Http,
    body: &str,
    frame: &str,
    episode: i32,
) -> Result<Vec<Stream>, Error> {
    let id = frame.rsplit('/').next().unwrap_or_default();
    let decoded = body.replace(r"\/", "/");
    let Some(master) = unique(MASTER.captures_iter(&decoded).filter_map(|cap| {
        (cap[2].parse::<i32>().ok()? == episode && &cap[3] == id).then_some(cap.get(1)?.as_str())
    })) else {
        return Ok(vec![]);
    };
    let playlist = get(http, master).await?;
    let base = master.trim_end_matches("index.m3u8");
    Ok(variants(&playlist)
        .into_iter()
        .filter_map(|(height, url)| {
            let file = url.strip_prefix("./").unwrap_or(url);
            (file == format!("{height}/index.m3u8"))
                .then(|| Stream::new(height, format!("{base}{file}"), "AniMedia"))
        })
        .collect())
}
