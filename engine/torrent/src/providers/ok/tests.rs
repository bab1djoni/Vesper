use super::*;
use serde_json::json;
use std::sync::atomic::{AtomicUsize, Ordering};

const FILE: &str = "https://vd12.okcdn.ru/?id=123&expires=1999999999&sig=fixture";
const TITLE: &str = "Кино (2021) Дубляж";
const PLAYLIST: &str =
    "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=200000,QUALITY=sd,RESOLUTION=820x462\nstream.m3u8";

fn movie() -> Query {
    Query {
        title: "Кино".into(),
        year: 2021,
        ..Query::default()
    }
}
fn card(id: &str, title: &str) -> String {
    format!(
        r#"<div tsid="movie-card"><div class="video-card_duration">1:05:00</div><h3 class="video_search_result_name" title="{title}"><a href="/video/{id}?example"></a></h3></div>"#
    )
}
fn metadata() -> Value {
    json!({"provider":"UPLOADED_ODKL","hlsManifestUrl":"https://vd12.okcdn.ru/video.m3u8",
        "movie":{"id":"123","title":TITLE,"duration":"3900","status":"OK","isLive":false,"notPublished":false,"isPaid":false},
        "videos":[{"name":"sd","url":FILE,"disallowed":false}]})
}
fn page(data: Value) -> String {
    let root = json!({"playerId":"VideoPopup_player_123","flashvars":{"metadata":data}});
    let raw = root
        .to_string()
        .replace('&', "&amp;")
        .replace('"', "&quot;");
    format!(r#"<div data-options="{raw}"></div>"#)
}

#[test]
fn exact_episode_and_duration() {
    let q = Query {
        season: 1,
        episode: 2,
        ..movie()
    };
    assert!(matches(&q, "Кино. Сезон 1. Серия 2", 1400));
    assert!(matches(&q, "Кино 1 сезон 2 серия", 1400));
    assert!(!matches(&q, "Кино 1 сезон 22 серия", 1400));
    assert!(!matches(&q, "Кино 1 сезон 2-3 серии", 1400));
    assert!(!matches(&q, "Кино 1 сезон 2 серия", 90));
    assert!(!matches(&q, "Кино 1 сезон 2 серия обзор", 1400));
    assert_eq!(clock("45:04"), Some(2704));
    assert_eq!(clock("1:60:00"), None);
}

#[test]
fn horizontal_cards_pair_their_own_duration_and_title() {
    let html = r#"
        <div class="video_search_result_video-card video_search_result___horizontal">
          <div tsid="movie-card"><div class="video-card_duration">23:58</div></div>
          <div><h3 class="video_search_result_name" title="Кино (2021)"><a href="/video/100"></a></h3></div>
        </div>
        <div class="video_search_result_video-card video_search_result___horizontal">
          <div tsid="movie-card"><div class="video-card_duration">1:29:02</div></div>
          <div><h3 class="video_search_result_name" title="Кино (2021)"><a href="/video/200"></a></h3></div>
        </div>"#;
    let results = candidates(&movie(), html);
    assert_eq!(results.len(), 1);
    assert_eq!(results[0].key, "200");
    assert_eq!(results[0].seconds, 5342);
}

#[test]
fn search_deduplicates_and_prioritizes_different_translations() {
    let list = candidates(
        &movie(),
        &[
            card("123", TITLE),
            card("123", TITLE),
            card("124", TITLE),
            card("125", "Кино (2021) Оригинал"),
        ]
        .concat(),
    );
    assert_eq!(
        list.iter().map(|s| s.key.as_str()).collect::<Vec<_>>(),
        ["123", "125", "124"]
    );
    assert_eq!(list[1].voice, "Оригинал");
}

#[test]
fn player_ignores_unrelated_page_widgets() {
    let q = movie();
    let source = candidates(&q, &card("123", TITLE)).pop().unwrap();
    let widgets = r#"<div data-options="{}"></div>"#.repeat(8);
    let html = widgets + &page(metadata());
    assert!(player(&q, &source, &html).is_some());
}

#[test]
fn player_refuses_mismatched_or_unavailable_movie() {
    let q = movie();
    let s = candidates(&q, &card("123", TITLE)).pop().unwrap();
    for (path, value) in [
        ("/provider", json!("UNKNOWN")),
        ("/movie/id", json!("1234")),
        ("/movie/title", json!("Кино (2020)")),
        ("/movie/title", json!("Кино 2 (2021)")),
        ("/movie/title", json!("Кино (2021) трейлер")),
        ("/movie/title", json!("Кино (2021) Оригинал")),
        ("/movie/isPaid", json!(true)),
        ("/movie/isLive", json!(true)),
        ("/movie/duration", json!("4333")),
        ("/videos/0/disallowed", json!(true)),
        ("/videos/0/url", json!("https://other.test/a.mp4")),
        (
            "/hlsManifestUrl",
            json!("https://vd1.okcdn.ru.invalid/index.m3u8"),
        ),
    ] {
        let mut data = metadata();
        *data.pointer_mut(path).unwrap() = value;
        assert!(player(&q, &s, &page(data)).is_none(), "{path}");
    }
    let mut data = metadata();
    data["drm"] = json!({});
    assert!(player(&q, &s, &page(data)).is_none());
    for url in [
        FILE.replace("vd12.", "x."),
        FILE.replace(".ru/", ".ru.invalid/"),
        FILE.replace("sig=", "other="),
        format!("{FILE}&id=7"),
    ] {
        assert!(!is_file(&url));
    }
}

#[tokio::test]
async fn renew_expired_playlist_once_and_validate_file() {
    for probe in ["mp4", "bad"] {
        let loads = AtomicUsize::new(0);
        let http = Http::mock(move |url, range| {
            if url.starts_with("https://ok.ru/video/search?st.v.sq=") {
                return Ok(card("123", TITLE));
            }
            match url {
                "https://ok.ru/video/123" => {
                    assert!(loads.fetch_add(1, Ordering::Relaxed) < 2);
                    Ok(page(metadata()))
                }
                "https://vd12.okcdn.ru/video.m3u8" => {
                    if loads.load(Ordering::Relaxed) == 1 {
                        Err(Error::Status(400))
                    } else {
                        Ok(PLAYLIST.into())
                    }
                }
                FILE => {
                    assert_eq!(range, Some("bytes=0-15"));
                    Ok(probe.into())
                }
                _ => panic!("unexpected OK request"),
            }
        });
        let q = movie();
        let source = find(&http, &q).await.unwrap().pop().unwrap();
        assert_eq!(source.voice, "Дубляж");
        let streams = extract(&http, &q, &source).await.unwrap();
        if probe == "mp4" {
            assert_eq!(streams.len(), 1);
            assert_eq!(streams[0].height, 462);
            assert_eq!(streams[0].url, FILE);
            assert_eq!(streams[0].voice, "Дубляж");
        } else {
            assert!(streams.is_empty());
        }
    }
}

#[test]
fn search_reads_video_props_and_checks_identity_and_duration() {
    let q = Query {
        season: 1,
        episode: 2,
        ..movie()
    };
    let title = "Кино. Сезон 1. Серия 2";
    let row = json!({
        "name":title,"openMovieLink":"/video/123?example",
        "movie":{"id":"123","title":title,"duration":5342040,"blocked":false},
        "warning":false,"loading":false,"wait":false
    });
    let props = |rows: Value| {
        let data = json!({"videos":{"list":rows}})
            .to_string()
            .replace('"', "&quot;");
        format!(r#"<video-search-result data-props="{data}"></video-search-result>"#)
    };
    let list = candidates(&q, &props(json!([row, row])));
    assert_eq!(list.len(), 1);
    assert_eq!(list[0].key, "123");
    assert_eq!(list[0].seconds, 5342);
    for (field, invalid) in [
        ("/openMovieLink", json!("https://example.test/video/123")),
        ("/movie/id", json!("1234")),
        ("/movie/blocked", json!(true)),
        ("/movie/title", json!("Кино. Сезон 1. Серия 3")),
        ("/movie/duration", json!(1000)),
        ("/movie/duration", json!(4294972638000_u64)),
        ("/warning", json!(true)),
    ] {
        let mut bad = row.clone();
        *bad.pointer_mut(field).unwrap() = invalid;
        assert!(candidates(&q, &props(json!([bad]))).is_empty(), "{field}");
    }
    let other = Query { episode: 3, ..q };
    assert!(candidates(&other, &props(json!([row]))).is_empty());
}

#[tokio::test]
async fn failed_file_probe_is_not_an_empty_result() {
    let http = Http::mock(|url, _| match url {
        "https://ok.ru/video/123" => Ok(page(metadata())),
        "https://vd12.okcdn.ru/video.m3u8" => Ok(PLAYLIST.into()),
        FILE => Err(Error::Network),
        _ => panic!("unexpected request"),
    });
    let source = Source {
        key: "123".into(),
        ..Default::default()
    };
    assert!(matches!(
        extract(&http, &movie(), &source).await,
        Err(Error::Network)
    ));
}
