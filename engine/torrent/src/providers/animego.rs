//! AnimeGO supplies the catalog and translation IDs. Only the AniBoom HLS
//! master is playable: variant playlists omit the separate audio rendition.
use super::{normalize, sites, Error, Http, Query, Reply, Stream};
use futures_util::{stream, StreamExt};
use scraper::{Html, Selector};
use serde_json::{json, Value};
use url::Url;

const LIMIT: usize = 2 << 20;
fn css(s: &str) -> Selector {
    Selector::parse(s).unwrap()
}

fn cards(body: &str) -> Vec<Value> {
    let doc = Html::parse_document(body);
    let image = css(".ani-grid__item-picture img");
    let link = css(".ani-grid__item-title a");
    let tags = css(".ani-grid__item-genres__link");
    let alt = css(".ani-grid__item-body .small");
    let score = css(".rating-badge");
    let parse = |row: scraper::ElementRef<'_>| {
        let anchor = row.select(&link).next()?;
        let title = anchor.attr("title")?.trim();
        let id = anchor
            .attr("href")?
            .strip_prefix("/anime/")?
            .rsplit_once('-')?
            .1
            .parse::<u32>()
            .ok()?;
        let poster = row.select(&image).next()?.attr("src")?;
        if id == 0
            || title.is_empty()
            || title.chars().count() > 180
            || !poster.starts_with("https://img.animego.me/v/250x350/anime/")
            || poster.len() > 180
        {
            return None;
        }
        let mut meta = row.select(&tags);
        let kind = meta.next()?.text().next()?.trim();
        let series = match kind {
            "Сериал" | "OVA" | "ONA" => true,
            "Фильм" => false,
            _ => return None,
        };
        let year = meta.next()?.text().next()?.trim().parse::<i32>().ok()?;
        if !(1900..=2100).contains(&year) {
            return None;
        }
        let field = |s: &Selector| {
            row.select(s)
                .next()
                .and_then(|el| el.text().next())
                .unwrap_or("")
                .trim()
                .to_owned()
        };
        let original = field(&alt);
        let rating = field(&score).parse::<f64>().unwrap_or_default();
        let season = crate::anime_season(title).map_or(1, |(_, n)| n.max(1));
        Some(json!({
            "id":format!("anime-go-{id}"),"title":title,"original":original,"series":series,"anime":true,
            "year":year,"poster":poster,"season":season,"rating":rating,"kind":if series{"tv"}else{"movie"},
            "liberty":0,"shiki":0,"anime365":0,"genres":[],"minutes":0,"overview":"","episodes":0
        }))
    };
    doc.select(&css(".ani-grid__item"))
        .take(64)
        .filter_map(parse)
        .collect()
}

fn search(title: &str) -> String {
    let mut url = Url::parse("https://animego.me/search/anime").unwrap();
    url.query_pairs_mut().append_pair("q", title);
    url.into()
}

struct Menu {
    episode_id: Option<u32>,
    total: i32,
    voices: Vec<(String, String)>,
}
fn menu(body: &str, episode: i32, known_total: Option<i32>) -> Result<Menu, Error> {
    let data: Value = serde_json::from_str(body)?;
    let html = Html::parse_fragment(data["data"]["content"].as_str().ok_or(Error::Invalid)?);
    let key = "data-anime-player-episodes-total-value";
    let total = known_total
        .or_else(|| {
            html.select(&css("[data-anime-player-episodes-total-value]"))
                .next()
                .and_then(|e| e.attr(key)?.parse::<i32>().ok())
                .filter(|n| (1..=99999).contains(n))
        })
        .unwrap_or(1);
    let episode_id = html
        .select(&css("[data-episode-number][data-episode]"))
        .find(|el| el.attr("data-episode-number").and_then(|v| v.parse().ok()) == Some(episode))
        .and_then(|el| el.attr("data-episode")?.parse::<u32>().ok())
        .filter(|n| *n > 0);
    let mut voices = vec![];
    if episode <= total {
        for el in html.select(&css(
            "[data-provider-slug=aniboom][data-player][data-translation-title]",
        )) {
            let voice = el.attr("data-translation-title").unwrap().trim();
            if voice.is_empty()
                || voice.chars().count() > 100
                || normalize(voice).contains("субтитр")
            {
                continue;
            }
            let Some(raw) = el
                .attr("data-player")
                .unwrap()
                .strip_prefix("//aniboom.one/embed/")
            else {
                continue;
            };
            let Some((id, _)) = raw.split_once('?') else {
                continue;
            };
            if !(1..=48).contains(&id.len())
                || !id
                    .bytes()
                    .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'_'))
            {
                continue;
            }
            let Ok(mut url) = Url::parse(&format!("https://aniboom.one/embed/{raw}")) else {
                continue;
            };
            let pairs = url
                .query_pairs()
                .filter(|(k, _)| k != "episode")
                .map(|(k, v)| (k.into_owned(), v.into_owned()))
                .collect::<Vec<_>>();
            url.query_pairs_mut()
                .clear()
                .append_pair("episode", &episode.to_string())
                .extend_pairs(pairs);
            if !voices.iter().any(|(name, _)| name == voice) {
                voices.push((voice.to_string(), url.to_string()))
            }
            if voices.len() >= 12 {
                break;
            }
        }
    }
    Ok(Menu {
        total,
        voices,
        episode_id,
    })
}
// Retry only the failed GET. The caller's deadline still covers the full lookup.
async fn playback_get(http: &Http, url: &str, limit: usize) -> Result<String, Error> {
    match http.get(url, limit).await {
        Err(Error::Network | Error::Status(408 | 500 | 502..=504)) => {
            tokio::time::sleep(std::time::Duration::from_millis(250)).await;
            http.get(url, limit).await
        }
        result => result,
    }
}

fn player_url(id: u32) -> String {
    format!("https://animego.me/player/{id}")
}

async fn player(http: &Http, id: u32, episode: i32) -> Result<Menu, Error> {
    let body = playback_get(http, &player_url(id), LIMIT).await?;
    let initial = menu(&body, episode, None)?;
    // The title menu describes the first episode. Later episodes can have
    // different translators or no AniBoom entry at all.
    if episode > 1 && episode <= initial.total {
        if let Some(key) = initial.episode_id {
            let url = format!("https://animego.me/player/videos/{key}");
            let body = playback_get(http, &url, LIMIT).await?;
            return menu(&body, episode, Some(initial.total));
        }
    }
    Ok(initial)
}
fn number(s: &str) -> Option<u32> {
    s.strip_prefix("anime-go-")?.parse().ok().filter(|n| *n > 0)
}

pub(super) async fn catalog(
    http: &Http,
    q: &Query,
    page: u32,
    series: Option<bool>,
) -> Result<Reply, Error> {
    if page > 500 || q.title.len() > 1024 {
        return Err(Error::Invalid);
    }
    let url = if q.title.is_empty() {
        let path = if page > 1 {
            format!("/{page}")
        } else {
            String::new()
        };
        format!("https://animego.me/anime{path}?view=grid&sort=rating&direction=desc")
    } else {
        search(&q.title)
    };
    let body = http.get(&url, LIMIT).await?;
    let query = normalize(&q.title);
    let rows = cards(&body).into_iter().filter(|r| {
        let names = normalize(&format!("{} {}", r["title"], r["original"]));
        query.split_whitespace().all(|word| names.contains(word))
            && series.is_none_or(|s| r["series"] == s)
            && (q.year == 0 || r["year"] == q.year)
    });
    let mut pending = stream::iter(rows.map(|mut row| async move {
        let id = number(row["id"].as_str()?)?;
        let body = http.get(&player_url(id), LIMIT).await.ok()?;
        let info = menu(&body, 1, None).ok()?;
        if info.voices.is_empty() {
            return None;
        }
        if row["series"] == true {
            row["episodes"] = json!(info.total)
        }
        Some(row)
    }))
    .buffered(4);
    let mut films = vec![];
    let until = tokio::time::Instant::now() + std::time::Duration::from_secs(5);
    while let Ok(Some(row)) = tokio::time::timeout_at(until, pending.next()).await {
        if let Some(row) = row {
            films.push(row)
        }
    }
    Ok(Reply {
        films: Some(films),
        ..Reply::default()
    })
}

fn master(body: &str, episode: i32, series: bool) -> Option<String> {
    let doc = Html::parse_document(body);
    if series {
        let title = doc.select(&css("title")).next()?.text().collect::<String>();
        if !normalize(&title).ends_with(&format!("эпизод {episode}")) {
            return None;
        }
    }
    let raw = doc
        .select(&css("video[data-parameters]"))
        .next()?
        .attr("data-parameters")?;
    let params: Value = serde_json::from_str(raw).ok()?;
    let hls: Value = serde_json::from_str(params["hls"].as_str()?).ok()?;
    let url = hls["src"].as_str()?;
    if !crate::provider_url::allowed("animego", url, "")
        || url.rsplit('/').nth(1) != params["id"].as_str()
    {
        return None;
    }
    Some(url.to_owned())
}

async fn release(http: &Http, q: &Query) -> Result<Option<u32>, Error> {
    if let Some(id) = number(&q.film_id) {
        return Ok(Some(id));
    }
    let names = [normalize(&q.title), normalize(&q.original)];
    for title in [&q.title, &q.original] {
        if title.trim().is_empty() {
            continue;
        }
        let rows = cards(&playback_get(http, &search(title), LIMIT).await?);
        let mut matches = rows.iter().filter(|r| {
            r["series"] == q.series()
                && (q.year == 0 || r["year"] == q.year)
                && ["title", "original"].iter().any(|k| {
                    r[*k]
                        .as_str()
                        .is_some_and(|s| !s.is_empty() && names.contains(&normalize(s)))
                })
        });
        if let Some(row) = matches.next() {
            return Ok(if matches.next().is_none() {
                number(row["id"].as_str().unwrap())
            } else {
                None
            });
        }
    }
    Ok(None)
}
pub(super) async fn resolve(http: &Http, q: &Query) -> Result<Vec<Stream>, Error> {
    let Some(id) = release(http, q).await? else {
        return Ok(vec![]);
    };
    let episode = q.episode.max(1);
    let info = player(http, id, episode).await?;
    let results = stream::iter(info.voices.into_iter().map(|(voice, url)| async move {
        let body = playback_get(http, &url, LIMIT).await?;
        let Some(url) = master(&body, episode, q.series()) else {
            return Ok(None);
        };
        let playlist = playback_get(http, &url, 256 << 10).await?;
        let height = sites::variants(&playlist).into_iter().map(|v| v.0).max();
        Ok(height.map(|h| Stream::new(h, url, voice)))
    }))
    .buffered(4)
    .collect::<Vec<_>>()
    .await;
    let mut rows = super::verified_streams(results)?;
    rows.sort_by_key(|r| std::cmp::Reverse(r.height));
    Ok(rows)
}

#[cfg(test)]
mod tests {
    use super::*;
    const URL: &str = "https://test.ya-low1.site/ab/Abc12345678/master.m3u8";
    const GRID: &str = r#"<div class="ani-grid__item">
        <a class="ani-grid__item-picture"><img src="https://img.animego.me/v/250x350/anime/ab/123456abcdef"></a>
        <div class="ani-grid__item-title"><a title="Бирус" href="/anime/birus-3894"></a></div>
        <span class="ani-grid__item-genres__link">Сериал</span>
        <span class="ani-grid__item-genres__link">2026</span></div>"#;
    fn options() -> String {
        json!({"data":{"content":r#"<div data-anime-player-episodes-total-value="12"><span data-episode-number="2" data-episode="56496"></span>
        <button data-provider-slug="aniboom" data-translation-title="JAM CLUB"
          data-player="//aniboom.one/embed/code?episode=1&amp;translation=16"></button>
        <button data-provider-slug="aniboom" data-translation-title="Другая"
          data-player="//aniboom.one.example/embed/code?episode=1"></button>
        <button data-provider-slug="aniboom" data-translation-title="Субтитры"
          data-player="//aniboom.one/embed/code?episode=1"></button></div>"#}})
        .to_string()
    }
    fn video(url: &str) -> String {
        let params = json!({"id":"Abc12345678","vast":true,"ads":[{"url":"https://ads.example/vast"}],
            "hls":json!({"src":url}).to_string()});
        format!("<title>Бирус эпизод 2</title><video data-parameters='{params}'></video>")
    }
    #[tokio::test]
    async fn catalog_and_selected_episode_keep_the_master_and_skip_ads() {
        let http = Http::mock(|url, _| {
            let playlist = concat!(
                "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,URI=\"audio.m3u8\"\n",
                "#EXT-X-STREAM-INF:RESOLUTION=1920x1080\nvideo.m3u8"
            );
            Ok(match url {
                s if s.starts_with("https://animego.me/search/anime?q=") => GRID.to_owned(),
                "https://animego.me/player/3894" => options().replace("JAM CLUB", "First only"),
                "https://animego.me/player/videos/56496" => options(),
                "https://aniboom.one/embed/code?episode=2&translation=16" => video(URL),
                URL => playlist.into(),
                _ => panic!("unexpected request: {url}"),
            })
        });
        let mut q = Query {
            title: "Бирус".into(),
            year: 2026,
            ..Query::default()
        };
        let films = catalog(&http, &q, 1, None).await.unwrap().films.unwrap();
        assert_eq!(films[0]["id"], "anime-go-3894");
        assert_eq!(films[0]["episodes"], 12);
        q.season = 1;
        q.episode = 2;
        for id in ["anime-63367", "anime-go-3894"] {
            q.film_id = id.into();
            let rows = resolve(&http, &q).await.unwrap();
            assert_eq!(rows, vec![Stream::new(1080, URL, "JAM CLUB")]);
        }
        q.episode = 13;
        assert!(resolve(&http, &q).await.unwrap().is_empty());
    }
    #[tokio::test]
    async fn second_episode_retries_only_the_failed_menu() {
        use std::sync::atomic::{AtomicUsize, Ordering::Relaxed};
        let initial = AtomicUsize::new(0);
        let attempts = AtomicUsize::new(0);
        let http = Http::mock(move |url, _| match url {
            "https://animego.me/player/3894" => {
                assert_eq!(initial.fetch_add(1, Relaxed), 0);
                Ok(options().replace("JAM CLUB", "First only"))
            }
            "https://animego.me/player/videos/56496" => match attempts.fetch_add(1, Relaxed) {
                0 => Err(Error::Status(503)),
                1 => Ok(options()),
                _ => panic!("extra retry"),
            },
            _ => panic!("unexpected request"),
        });
        let info = player(&http, 3894, 2).await.unwrap();
        assert_eq!(info.voices[0].0, "JAM CLUB");
    }

    #[tokio::test]
    async fn retry_is_bounded_and_respects_denials() {
        use std::sync::{
            atomic::{AtomicUsize, Ordering::Relaxed},
            Arc,
        };
        for (status, expected) in [(408, 2), (403, 1), (429, 1), (451, 1), (404, 1)] {
            let calls = Arc::new(AtomicUsize::new(0));
            let count = calls.clone();
            let http = Http::mock(move |_, _| {
                count.fetch_add(1, Relaxed);
                Err(Error::Status(status))
            });
            assert!(
                matches!(playback_get(&http, URL, LIMIT).await, Err(Error::Status(code)) if code == status)
            );
            assert_eq!(calls.load(Relaxed), expected);
        }
    }

    #[test]
    fn refuses_wrong_episode_video_and_untrusted_hosts() {
        assert_eq!(master(&video(URL), 1, true), None);
        for bad in [
            URL.replace("Abc", "Xyz"),
            URL.replace(".site/", ".site.invalid/"),
            URL.replace("https:", "http:"),
            URL.replace("/ab/", "/../"),
        ] {
            assert_eq!(master(&video(&bad), 2, true), None);
        }
    }
}
