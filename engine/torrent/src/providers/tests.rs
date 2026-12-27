use super::*;
use serde_json::{json, Value};

fn film() -> Query {
    Query {
        title: "Кино".into(),
        original: "Test Film".into(),
        year: 2021,
        ..Default::default()
    }
}

#[tokio::test]
async fn reject_invalid_queries_before_network() {
    let http = Http::mock(|_, _| panic!("unexpected request"));
    for input in [
        json!({"mode":"resolve","provider":"unknown","query":{"title":"Кино"}}),
        json!({"mode":"find","provider":"ok","query":{"title":"Кино","season":1}}),
        json!({"mode":"extract","provider":"ok","query":{"title":"Кино"},"source":{"provider":"archive","key":"1"}}),
        json!({"mode":"extract","provider":"archive","query":{"title":"Кино"},"source":{"provider":"archive","key":"https://example.org"}}),
        json!({"mode":"refresh","provider":"anidub","height":0}),
    ] {
        let r: Request = serde_json::from_value(input).unwrap();
        assert_eq!(resolve(&http, &r, None).await.unwrap_err(), Error::Invalid);
    }
    for p in ["archive", "mosfilm", "commons"] {
        let q = Query {
            season: 1,
            episode: 2,
            ..film()
        };
        assert!(find(&http, &q, p).await.unwrap().is_empty());
    }
}

#[tokio::test]
async fn select_mosfilm_feature_not_trailer() {
    const STUDIO: &str = r#"<h1 class="lead-movie__title h-2">Кино</h1>
        Дата выхода:</span><span class="lead-movie__item-value t-3_m">2021</span>
        Длительность:</span><span class="lead-movie__item-value t-3_m">90 мин</span>
        data-tab-src="https://rutube.ru/play/embed/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/"
        id="modal-movie-1" data-tab-src="https://rutube.ru/play/embed/123456789012345678901234567890ab/"
        class="modal-video-player__video""#;
    let lookup = |page: String| {
        Http::mock(move |url, _| {
            if url.starts_with("https://www.mosfilm.ru/search/?search=") {
                return Ok(r#"<a href="/cinema/films/film/" class="card-shiny films-search__item swiper-slide"><div class="card-shiny__title t-2_m"><b>Кино</b></div><div class="card-shiny__bottom t-5"><span>2021</span></div></a>"#.into());
            }
            assert_eq!(url, "https://www.mosfilm.ru/cinema/films/film/");
            Ok(page.clone())
        })
    };
    let rows = find(&lookup(STUDIO.into()), &film(), "mosfilm")
        .await
        .unwrap();
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0].seconds, 5400);
    assert_eq!(rows[0].key, "123456789012345678901234567890ab");
    for (from, to) in [
        ("2021", "2020"),
        ("90 мин", "2 мин"),
        ("modal-movie-1", "modal-trailer"),
        ("rutube.ru/", "rutube.ru.example.org/"),
    ] {
        assert!(find(&lookup(STUDIO.replace(from, to)), &film(), "mosfilm")
            .await
            .unwrap()
            .is_empty());
    }
}

#[tokio::test]
async fn archive_requires_matching_metadata_before_range_probe() {
    let meta = json!({"identifier":"test_film","title":"Test Film (2021)","year":2021,"date":"2021-08-01",
        "mediatype":"movies","licenseurl":"https://creativecommons.org/publicdomain/mark/1.0/"});
    let doc = json!({"metadata":meta,"d1":"dn800307.us.archive.org","dir":"/0/items/test_film",
        "files":[{"name":"test film.mp4","height":"720","length":"5500","size":"123456"}]});
    let good = doc.clone();
    let http = Http::mock(move |url, range| {
        if url.starts_with("https://archive.org/advancedsearch.php?") {
            return Ok(json!({"response":{"docs":[meta]}}).to_string());
        }
        if url == "https://archive.org/metadata/test_film" {
            return Ok(good.to_string());
        }
        if !url.starts_with("https://dn800307.us.archive.org/") {
            return Err(Error::Network);
        }
        assert_eq!(
            url,
            "https://dn800307.us.archive.org/0/items/test_film/test%20film.mp4"
        );
        assert_eq!(range, Some("bytes=0-15"));
        Ok("mp4".into())
    });
    let source = find(&http, &film(), "archive").await.unwrap().remove(0);
    let streams = extract(&http, &film(), &source).await.unwrap();
    assert_eq!(streams[0].height, 720);
    // The macOS request must still return the valid publication when all
    // other providers fail, with enough metadata to preserve the selection.
    let desktop: Request = serde_json::from_value(json!({
        "mode": "resolve", "provider": "desktop",
        "query": {"title": "Кино", "original": "Test Film", "year": 2021, "minutes": 150}
    }))
    .unwrap();
    let result = resolve(&http, &desktop, None).await.unwrap();
    assert_eq!(result.streams.len(), 1);
    let row = &result.streams[0];
    assert_eq!((&row.key, &row.url), (&source.key, &streams[0].url));
    assert_eq!(row.provider, "archive");
    assert_eq!(row.seconds, 5500);
    assert_eq!(row.rank, Some(2));

    let refresh = Request {
        mode: "extract".into(),
        provider: "archive".into(),
        source: row.publication.clone().unwrap(),
        query: desktop.query.clone(),
        ..Default::default()
    };
    let refreshed = resolve(&http, &refresh, None).await.unwrap();
    assert_eq!(refreshed.streams[0].url, row.url);
    let mut changed = doc.clone();
    changed["files"][0]["name"] = json!("drm-video.mp4");
    let changed = Http::mock(move |_, range| {
        Ok(if range.is_some() {
            "mp4".into()
        } else {
            changed.to_string()
        })
    });
    assert!(resolve(&changed, &refresh, None)
        .await
        .unwrap()
        .streams
        .is_empty());

    let mut variants = doc.clone();
    for fallback in [false, true] {
        if fallback {
            variants["files"]
                .as_array_mut()
                .unwrap()
                .push(json!({"name":"low.mp4","height":360,"length":"5500","size":"65432"}));
        }
        let body = variants.to_string();
        let http = Http::mock(move |url, range| match range {
            None => Ok(body.clone()),
            Some(_) if url.ends_with("low.mp4") => Ok("mp4".into()),
            _ => Err(Error::Network),
        });
        let result = extract(&http, &film(), &source).await;
        if fallback {
            assert_eq!(result.unwrap()[0].height, 360);
        } else {
            assert!(matches!(result, Err(Error::Network)));
        }
    }
    for (path, bad) in [
        ("/metadata/identifier", "other"),
        ("/metadata/date", "2020"),
        ("/metadata/licenseurl", ""),
        ("/d1", "dn800307.us.archive.org.example.org"),
        ("/files/0/length", "120"),
        ("/files/0/name", "../bad.mp4"),
        ("/metadata/access-restricted-item", "true"),
    ] {
        let mut item = doc.clone();
        if path == "/metadata/access-restricted-item" {
            item["metadata"]["access-restricted-item"] = json!(true);
        } else {
            *item.pointer_mut(path).unwrap() = json!(bad);
        }
        let reject = Http::mock(move |url, _| {
            assert_eq!(url, "https://archive.org/metadata/test_film");
            Ok(item.to_string())
        });
        assert!(extract(&reject, &film(), &source).await.unwrap().is_empty());
    }
}

#[tokio::test]
async fn commons_rechecks_page_duration_and_host() {
    let response=json!({"query":{"pages":{"42":{"pageid":42,"ns":6,"title":"File:Test Film (2021).webm",
        "videoinfo":[{"duration":5460,"height":480,"url":"https://upload.wikimedia.org/wikipedia/commons/1/12/test.webm?unused",
        "derivatives":[{"height":720,"type":"video/webm","bandwidth":10000,"src":"https://example.org/upload.webm"}]}]}}}}).to_string();
    let body = |doc: String| {
        Http::mock(move |url, _| {
            assert!(url.starts_with("https://commons.wikimedia.org/w/api.php?"));
            Ok(doc.clone())
        })
    };
    let http = body(response.clone());
    let source = find(&http, &film(), "commons").await.unwrap().remove(0);
    let rows = extract(&http, &film(), &source).await.unwrap();
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0].height, 480);
    assert!(rows[0].url.ends_with("/test.webm"));
    for (from, to) in [
        ("Film (", "Film trailer ("),
        ("5460", "4567"),
        ("wikimedia.org", "wikimedia.org.example.org"),
        ("pageid\":42", "pageid\":52"),
    ] {
        assert!(extract(&body(response.replace(from, to)), &film(), &source)
            .await
            .unwrap()
            .is_empty());
    }
}

fn params(url: &str) -> Value {
    let url = url::Url::parse(url).unwrap();
    let (key, value) = url.query_pairs().next().unwrap();
    assert_eq!(key, "params");
    serde_json::from_str(&value).unwrap()
}
fn card() -> Value {
    json!({"id":42664,"_type":"Serial","name":{"ru":"Кино"},"year":2021,"movieSourceTypes":["1","3","3",4,"bad"],"episodes":["S02E03"]})
}
#[tokio::test]
async fn mobile_confirms_card_episode_and_publication() {
    let q = Query {
        season: 2,
        episode: 3,
        poster: "https://img1.zonapic.com/images/film_240/42/42664.jpg".into(),
        ..film()
    };
    let http = Http::mock(|url, _| {
        if url.starts_with("https://apirn1.mzona.net/getMovieOrSerialById?") {
            assert_eq!(params(url), json!({"id":"42664","occupancy":"Full"}));
            return Ok(json!({"data":[card()]}).to_string());
        }
        assert!(url.starts_with("https://apirn1.mzona.net/getVideoSources?"));
        assert_eq!(
            params(url),
            json!({"kinopoiskId":42664,"episodeKey":"S02E03","movieSourceTypes":["1","3"],"trailer":false})
        );
        let row = |link: &str| json!({"kinopoisk_id":42664,"episode_key":"S02E03","video_source_type_id":1,"download_link_key":link});
        let mut data: Vec<_> = [
            "0",
            "https://ok.ru/video/42",
            "https://ok.ru/video/42/",
            "https://ok.ru/video/43",
            "https://rutube.ru/video/0123456789abcdef0123456789abcdef/",
            "https://ok.ru/video/44?token=hidden",
            "https://ok.ru.evil.example/video/47",
            "https://127.0.0.1/a.mp4",
            "http://ok.ru/video/48",
            "javascript:bad()",
        ]
        .into_iter()
        .map(row)
        .collect();
        for (field, other) in [
            ("kinopoisk_id", "1"),
            ("episode_key", "S01E01"),
            ("video_source_type_id", "7"),
        ] {
            let mut bad = row("https://ok.ru/video/45");
            bad[field] = json!(other);
            data.push(bad);
        }
        Ok(json!({"data":data}).to_string())
    });
    let rows = find(&http, &q, "mobile").await.unwrap();
    assert_eq!(
        rows.iter().map(|s| s.key.as_str()).collect::<Vec<_>>(),
        ["42", "43", "0123456789abcdef0123456789abcdef"]
    );
    assert_eq!(publications(&rows, true, 0).len(), 3);
}

#[tokio::test]
async fn mobile_refuses_ambiguous_search_and_unlisted_episode() {
    for cards in [vec![card(), card()], vec![card()], vec![card(); 129]] {
        let episode = if cards.len() == 1 { 4 } else { 3 };
        let http = Http::mock(move |url, _| {
            assert!(url.starts_with("https://apirn1.mzona.net/search?"));
            assert_eq!(params(url), json!({"query":"Кино"}));
            Ok(json!({"data":cards}).to_string())
        });
        let q = Query {
            season: 2,
            episode,
            ..film()
        };
        assert!(find(&http, &q, "mobile").await.unwrap().is_empty());
    }
}

#[tokio::test]
async fn anime_partial_result_reuses_release_and_rejects_blocked_episodes() {
    let http = Http::mock(|url, _| {
        assert!(!url.starts_with(crate::endpoints::LIB));
        Err(Error::Network)
    });
    let film = json!({"id":"anime-42","anime":true,"title":"Тест","season":1,"series":true,
        "year":2024,"episodes":2,"shiki":42,"liberty":7});
    let mut release = json!({"id":7,"year":2024,"type":{"value":"TV"},"shikimori":{"id":42},
        "is_blocked_by_geo":false,"is_blocked_by_copyrights":false,
        "episodes":[{"ordinal":1,"release_id":7,"hls_720":"https://cache.libria.fun/1.m3u8"},
                    {"ordinal":2,"release_id":7,"hls_720":"https://cache.libria.fun/2.m3u8"}]});
    let mut batches = Vec::new();
    anime_sources_with(&http, &film, 2, Some(&release), None, |v| {
        batches.push(v);
        Ok(())
    })
    .await
    .unwrap();
    assert_eq!(batches.len(), crate::provider_policy::ANIME.len());
    let rows: Vec<_> = batches
        .iter()
        .flat_map(|b| b["sources"].as_array().unwrap())
        .collect();
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0]["key"], "aniliberty");
    assert_eq!(rows[0]["voice"], "AniLiberty");
    assert_eq!(rows[0]["url"], "https://cache.libria.fun/2.m3u8");
    let offline = Http::mock(|_, _| panic!("single studio refresh contacted another provider"));
    let mut exact = Vec::new();
    anime_sources_with(
        &offline,
        &film,
        2,
        Some(&release),
        Some("aniliberty"),
        |v| {
            exact.push(v);
            Ok(())
        },
    )
    .await
    .unwrap();
    assert_eq!(exact.len(), 1);
    assert_eq!(exact[0]["sources"][0], *rows[0]);
    assert!(anime_sources_with(
        &offline,
        &film,
        2,
        Some(&release),
        Some("unknown"),
        |_| panic!()
    )
    .await
    .is_err());
    release["is_blocked_by_geo"] = json!(true);
    assert!(
        anime_sources_with(&http, &film, 2, Some(&release), None, |v| {
            assert_eq!(v["sources"], json!([]));
            Ok(())
        })
        .await
        .is_err()
    );
    assert!(
        anime_sources_with(&http, &film, 0, Some(&release), None, |_| panic!())
            .await
            .is_err()
    );
}
