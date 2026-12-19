//! Public movie page on TV. Follow only the watch action for the unique player.
use super::{http::https, Error, Http, Stream};
use scraper::{ElementRef, Html, Selector};
use serde_json::Value;
use std::time::{SystemTime, UNIX_EPOCH};
use url::Url;

const BASE: &str = "https://w140.zona.plus";

fn page_allowed(page: &str) -> bool {
    page.len() <= 512
        && page
            .strip_prefix(BASE)
            .and_then(|path| path.strip_prefix("/movies/"))
            .is_some_and(|slug| {
                !slug.is_empty()
                    && slug
                        .bytes()
                        .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'_'))
            })
}
fn within(el: ElementRef<'_>, selector: &Selector) -> bool {
    selector.matches(&el)
        || el
            .ancestors()
            .filter_map(ElementRef::wrap)
            .any(|p| selector.matches(&p))
}
fn movie_id(html: &str) -> Option<String> {
    let doc = Html::parse_document(html);
    let player = Selector::parse(".entity-player[data-id]").unwrap();
    let mut players = doc.select(&player);
    let el = players.next()?;
    let id = el.attr("data-id")?;
    let trailer = Selector::parse(".js-trailer,.entity-trailer").unwrap();
    if players.next().is_some()
        || !(1..=12).contains(&id.len())
        || id.starts_with('0')
        || !id.bytes().all(|c| c.is_ascii_digit())
        || within(el, &trailer)
        || el.select(&trailer).next().is_some()
    {
        return None;
    }
    let disabled =
        Selector::parse(".js-trailer,.entity-trailer,[hidden],[disabled],[aria-disabled=true]")
            .unwrap();
    let play = Selector::parse(".entity-play-btn").unwrap();
    let watch = doc.select(&play).any(|button| {
        if within(button, &disabled) || button.attr("data-id").is_some_and(|other| other != id) {
            return false;
        }
        let label = format!(
            "{} {} {}",
            button.text().collect::<String>(),
            button.attr("aria-label").unwrap_or(""),
            button.attr("title").unwrap_or("")
        )
        .to_lowercase();
        !label.contains("трейлер") && !label.contains("trailer")
    });
    watch.then(|| id.to_owned())
}

fn streams(doc: &Value) -> Vec<Stream> {
    if doc.get("success").is_some_and(|v| v != true && v != "true")
        || ["isTrailer", "trailer"]
            .iter()
            .any(|k| doc[*k] == true || doc[*k] == "true")
        || ["status", "code"].iter().any(|k| {
            doc[*k]
                .as_u64()
                .or_else(|| doc[*k].as_str()?.parse().ok())
                .unwrap_or_default()
                >= 400
        })
        || !(doc["error"].is_null() || doc["error"] == false)
    {
        return vec![];
    }
    [("lqHlsUrl", ".m3u8", "HLS"), ("url", ".mp4", "MP4")]
        .into_iter()
        .filter_map(|(key, suffix, voice)| {
            let raw = doc[key].as_str()?;
            let url = Url::parse(raw).ok()?;
            let host = url.domain()?;
            if !https(raw)
                || !(host == "vibio.tv" || host.ends_with(".vibio.tv"))
                || !url.path().to_ascii_lowercase().ends_with(suffix)
            {
                return None;
            }
            Some(Stream {
                provider: "published".into(),
                ..Stream::new(0, raw, voice)
            })
        })
        .collect()
}

pub(super) async fn resolve(http: &Http, page: &str) -> Result<Vec<Stream>, Error> {
    if !page_allowed(page) {
        return Ok(vec![]);
    }
    let Some(id) = movie_id(&http.get(page, 3 << 20).await?) else {
        return Ok(vec![]);
    };
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| Error::Invalid)?
        .as_millis();
    let reply = http
        .get(
            &format!("{BASE}/ajax/video/{id}?client_time={now}"),
            256 << 10,
        )
        .await?;
    Ok(streams(&serde_json::from_str(&reply)?))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    const PLAYER: &str = "<div class='entity-player' data-id='123'></div>";
    const WATCH: &str = "<button class='entity-play-btn' data-id='123'>Смотреть фильм</button>";
    const MP4: &str = "https://video.vibio.tv/sample.mp4?quality=hd";
    const HLS: &str = "https://cdn.vibio.tv/sample.m3u8?quality=sd";

    #[tokio::test]
    async fn only_movie_metadata_in_order() {
        let http = Http::mock(|url, _| {
            if url.ends_with("/movies/sample-2") {
                return Ok(format!("{PLAYER}{WATCH}"));
            }
            assert!(url.starts_with(&format!("{BASE}/ajax/video/123?client_time=")));
            Ok(json!({"lqHlsUrl":HLS,"url":MP4}).to_string())
        });
        let rows = resolve(&http, &format!("{BASE}/movies/sample-2"))
            .await
            .unwrap();
        assert_eq!(
            rows.iter().map(|r| r.url.as_str()).collect::<Vec<_>>(),
            [HLS, MP4]
        );
        for path in [
            "/movies/a?x",
            "/movies/a#b",
            "/movies/../b",
            "/movies/..%2fb",
            "/tvseries/sample",
            ".example.org/movies/a",
            "/movies/a/season-1",
        ] {
            assert!(!page_allowed(&format!("{BASE}{path}")));
        }
    }
    #[test]
    fn ambiguous_trailer_or_disabled() {
        let good = format!("{PLAYER}{WATCH}");
        for html in [
            PLAYER.into(),
            WATCH.into(),
            format!("{PLAYER}{good}"),
            format!("<div hidden>{good}</div>"),
            good.replace("<button", "<button disabled"),
            good.replace("фильм", "трейлер"),
            good.replace("123", "../456"),
            good.replace("123", "0"),
            good.replacen("123", "456", 1),
            good.replace("play-btn", "play-btn js-trailer"),
            good.replace("</div>", "<video class=js-trailer></video></div>"),
        ] {
            assert_eq!(movie_id(&html), None);
        }
    }
    #[test]
    fn check_origin_format_and_denials() {
        for raw in [
            HLS,
            "http://cdn.vibio.tv/a.mp4",
            "https://vibio.tv.example/a.mp4",
            "https://fakevibio.tv/a.mp4",
            "https://cdn.vibio.tv:8080/a.mp4",
            "https://name@cdn.vibio.tv/a.mp4",
            "https://vibio.tv/torrent?name=.mp4",
            "https://vibio.tv/a.mp4#preview",
        ] {
            assert!(streams(&json!({"url":raw,"lqHlsUrl":MP4})).is_empty());
        }
        for mut data in [
            json!({"success":false}),
            json!({"status":403}),
            json!({"code":"401"}),
            json!({"error":"denied"}),
            json!({"isTrailer":true}),
        ] {
            data["url"] = json!(MP4);
            assert!(streams(&data).is_empty());
        }
    }
}
