use super::*;
use std::sync::atomic::{AtomicUsize, Ordering};

fn series() -> Query {
    Query {
        title: "Звезда".into(),
        original: "Star".into(),
        year: 2026,
        season: 1,
        episode: 2,
        ..Default::default()
    }
}

#[tokio::test]
async fn band_checks_studio_episode_and_both_file_formats() {
    let http = Http::mock(|url, form| {
        assert!(form.is_none());
        Ok(match url.strip_prefix(BAND).unwrap() {
            path if path.starts_with("/index.php?do=search&subaction=search&story=")=>r#"<a class="info" href="/anime/1-star.html"><div class="info-title">Звезда</div>Аниме, 2026 г.</a>"#,
            "/anime/1-star.html"=>r#"<h1>Звезда</h1><div class="first-info"><span>2026</span><span>Аниме</span></div>
                <small class="infocontent">Star</small><div><strong>Озвучка:</strong></div><div>Дубляж</div><iframe src="/v/play/Star.html"></iframe>"#,
            "/v/play/Star.html"=>r#"file: "/v/list/Star_list.txt""#,
            "/v/list/Star_list.txt"=>r#"[{"title":"<div>24:00</div>Серия 02","file":"[480p]/v/anime/Star/Star - 01_RUS_2/index.m3u8,[720p]/v/anime/Star/Star - 02 RUS_720p/Star - 02 RUS_r720p.m3u8,[1080p]/v/anime/Star/Star - 02_RUS_0/index.m3u8"}]"#,
            _=>panic!("unexpected request"),
        }.into())
    });
    let rows = resolve(&http, &series(), "sameband").await.unwrap();
    assert_eq!(
        rows.iter().map(|r| r.height).collect::<Vec<_>>(),
        [1080, 720]
    );
    assert!(rows
        .iter()
        .all(|r| r.url.starts_with(BAND) && r.url.contains("%20") && r.voice == "Студийная Банда"));
    for q in [
        Query {
            episode: 1,
            ..series()
        },
        Query {
            year: 2025,
            ..series()
        },
        Query {
            season: 2,
            ..series()
        },
        Query {
            original: "Other".into(),
            ..series()
        },
    ] {
        assert!(resolve(&http, &q, "sameband").await.unwrap().is_empty());
    }
    let dup = Http::mock(|_, _| {
        Ok(r#"[{"title":"Серия 02","file":"[480p]/v/anime/Star/Star - 02_RUS_2/index.m3u8"},{"title":"Серия 2"}]"#.into())
    });
    assert!(band::options(&dup, r#"file:"/v/list/Star_list.txt""#, 2)
        .await
        .unwrap()
        .is_empty());
}

#[test]
fn band_reordered_titles_and_ambiguous_search() {
    let q = Query {
        title: "Остров: очень далеко отсюда".into(),
        ..series()
    };
    let target = Target::new(&q, "sameband").unwrap();
    let card = r#"<a class="info" href="/anime/1-star.html"><div class="info-title">Очень далеко отсюда остров</div>Аниме, 2026 г.</a>"#;
    assert!(target.release(card).is_some());
    assert!(target
        .release(&format!("{card}{}", card.replace("1-star", "2-star")))
        .is_none());
    assert!(target
        .release(&card.replace("/anime/", "//external.example/anime/"))
        .is_none());
    assert!(!band::same_words("a b", "b a"));
}

#[tokio::test]
async fn media_only_allows_the_selected_vod_id_episode_and_local_variants() {
    let http = Http::mock(|url, _| {
        Ok(match url {
        "https://amd.online/1-star.html"=>r#"<title>Звезда (1 сезон)</title><h1>Звезда</h1><div class="amd-meta"><a href="https://amd.online/anime/god/2026/">2026</a></div>
            <a data-vid="1" data-vlnk="https://aser.pro.invalid/vod/555"></a>
            <a data-vid="2" data-vlnk="https://aser.pro/vod/555"></a>
            <a data-vid="2" data-vlnk="https://another.invalid/vod/555"></a>"#,
        "https://aser.pro/vod/555"=>r#"play("https:\/\/a1.aser.pro\/content\/stream\/star\/002_555\/hls\/index.m3u8","https://a1.aser.pro/content/stream/star/002_999/hls/index.m3u8","https://a1.aser.pro/content/stream/star/001_555/hls/index.m3u8")"#,
        "https://a1.aser.pro/content/stream/star/002_555/hls/index.m3u8"=>"#EXTM3U\n#EXT-X-STREAM-INF:RESOLUTION=1280x720,BANDWIDTH=2000000\n./720/index.m3u8\n#EXT-X-STREAM-INF:RESOLUTION=640x360\nhttps://other.invalid/360/index.m3u8",
        v if v.starts_with("https://amd.online/index.php?")=>r#"<a href="/1-star.html" class="poster__link"><h3>Звезда</h3></a>"#,
        _=>panic!("unexpected request")
    }.into())
    });
    let rows = resolve(&http, &series(), "animedia").await.unwrap();
    assert_eq!(
        rows,
        [Stream::new(
            720,
            "https://a1.aser.pro/content/stream/star/002_555/hls/720/index.m3u8",
            "AniMedia"
        )]
    );
    for q in [
        Query {
            episode: 1,
            ..series()
        },
        Query {
            season: 2,
            ..series()
        },
        Query {
            year: 2025,
            ..series()
        },
    ] {
        assert!(resolve(&http, &q, "animedia").await.unwrap().is_empty());
    }
}

const PATH: &str = "/s11/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const MASTER: &str =
    "https://player.ladonyvesna2005.info/vid.php?v=%2Fs11%2Faaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
fn playlist(cdn: usize) -> String {
    format!("#EXTM3U\n#EXT-X-STREAM-INF:RESOLUTION=1280x720\nhttps://cdn{cdn}.anivids.link/vod7{PATH}/fhd.mp4/chunk.m3u8?temporary\n#EXT-X-STREAM-INF:RESOLUTION=1920x1080\nhttps://cdn1.anivids.link/vod7/s22/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/fhd.mp4/chunk.m3u8")
}

#[tokio::test]
async fn dub_nested_year_season_suffix_and_movie() {
    for movie in [false, true] {
        let season = if movie { 1 } else { 2 };
        let kind = if movie { "anime_movie" } else { "full" };
        let episode = if movie { 0 } else { 2 };
        let http = Http::mock(move |url, _| {
            Ok(match url {
                v if v.starts_with("https://anidub.com/index.php?") => format!(
                    r#"<div class="th-item"><a class="th-in" href="/2-star.html"><div class="th-title">Звезда</div>
                <div class="th-subtitle"><a href="/year/">2026</a> • Аниме</div><div class="th-subtitle">{season} сезон</div></a></div>"#
                ),
                "https://anidub.com/2-star.html" => format!(
                    r#"<h1>Звезда</h1><h4>Сезон {season}, серии 2 из 2</h4>
                <div class="fmeta"><a href="https://anidub.com/xfsearch/year/2026/">2026</a>
                <a href="https://anidub.com/{kind}/">Аниме</a></div>
                <iframe id="playeriframe" src="https://player.ladonyvesna2005.info/index.php?v={PATH}&amp;playlist"></iframe>"#
                ),
                v if v
                    == format!(
                        "https://player.ladonyvesna2005.info/index.php?v={PATH}&playlist"
                    ) =>
                {
                    format!(r#"<option value="{PATH}">{episode} серия</option>"#)
                }
                MASTER => playlist(1),
                _ => panic!("wrong season or host"),
            })
        });
        let q = if movie {
            Query {
                season: 0,
                episode: 0,
                ..series()
            }
        } else {
            Query {
                title: "Звезда (2 сезон)".into(),
                ..series()
            }
        };
        let rows = resolve(&http, &q, "anidub").await.unwrap();
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].master, PATH);
        assert_eq!(rows[0].height, 720);
        if !movie {
            assert!(resolve(
                &http,
                &Query {
                    episode: 1,
                    ..q.clone()
                },
                "anidub"
            )
            .await
            .unwrap()
            .is_empty());
            assert!(Target::new(&Query { season: 3, ..q }, "anidub").is_none());
        }
    }
}

#[tokio::test]
async fn dub_refresh_retries_same_quality_and_refuses_foreign_paths() {
    let masters = AtomicUsize::new(0);
    let http = Http::mock(move |url, _| match url {
        MASTER => Ok(playlist(masters.fetch_add(1, Ordering::Relaxed) + 1)),
        v if v.starts_with("https://cdn1.anivids.link/") => Err(Error::Network),
        v if v.starts_with("https://cdn2.anivids.link/") => {
            Ok("#EXTM3U\n#EXTINF:8,\n1.ts\n#EXT-X-ENDLIST".into())
        }
        _ => panic!("unexpected request"),
    });
    let rows = refresh(&http, PATH, 720).await.unwrap();
    assert_eq!(rows.len(), 1);
    assert!(rows[0].url.starts_with("https://cdn2.anivids.link/"));
    assert_eq!(rows[0].master, PATH);
    assert!(refresh(&http, PATH, 1080).await.unwrap().is_empty());
    assert!(refresh(&http, "https://anidub.com/", 720)
        .await
        .unwrap()
        .is_empty());
}

#[tokio::test]
async fn dub_refresh_avoids_a_reassigned_unreachable_cdn() {
    let masters = AtomicUsize::new(0);
    let failed = AtomicUsize::new(0);
    let http = Http::mock(move |url, _| match url {
        MASTER => Ok(match masters.fetch_add(1, Ordering::Relaxed) {
            0 => playlist(1),
            1 | 2 => playlist(1).replace("temporary", "renewed"),
            3 => playlist(2),
            _ => panic!("unbounded master refresh"),
        }),
        v if v.starts_with("https://cdn1.anivids.link/") => {
            assert_eq!(failed.fetch_add(1, Ordering::Relaxed), 0);
            Err(Error::Network)
        }
        v if v.starts_with("https://cdn2.anivids.link/") => {
            Ok("#EXTM3U\n#EXTINF:8,\n1.ts\n#EXT-X-ENDLIST".into())
        }
        _ => panic!("unexpected request"),
    });
    let rows = refresh(&http, PATH, 720).await.unwrap();
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0].height, 720);
    assert_eq!(rows[0].master, PATH);
    assert!(rows[0].url.starts_with("https://cdn2.anivids.link/"));
}

#[tokio::test]
async fn dub_refresh_bounds_repeated_outages_and_propagates_denials() {
    for error in [Error::Network, Error::Status(403), Error::Legal] {
        let masters = AtomicUsize::new(0);
        let requests = AtomicUsize::new(0);
        let http = Http::mock(move |url, _| {
            if url == MASTER {
                assert!(masters.fetch_add(1, Ordering::Relaxed) < 4);
                return Ok(playlist(1));
            }
            match requests.fetch_add(1, Ordering::Relaxed) {
                0 => Err(Error::Network),
                1 => Err(error),
                _ => panic!("more than two playlist requests"),
            }
        });
        assert_eq!(refresh(&http, PATH, 720).await, Err(error));
    }
}

#[tokio::test]
async fn band_skips_subtitles_foreign_frames_and_invalid_video_paths() {
    let q = series();
    let target = Target::new(&q, "sameband").unwrap();
    let page = r#"<h1>Звезда</h1><div class="first-info"><span>2026</span><span>Аниме</span></div>
        <div><strong>Озвучка:</strong></div><div>Дубляж</div><iframe src="/v/play/Star.html"></iframe>"#;
    assert!(target.frame(&page.replace("Дубляж", "Субтитры")).is_none());
    assert!(target
        .frame(&page.replace("/v/play", "//external.example/v/play"))
        .is_none());
    for bad in ["02_JPN", "03_RUS", "02_RUS/..", "02_RUS%2f"] {
        let http = Http::mock(move |_, _| {
            Ok(format!(
                r#"[{{"title":"Серия 02","file":"[720p]/v/anime/Star/Star - {bad}_2/index.m3u8"}}]"#
            ))
        });
        assert!(band::options(&http, r#"file:"/v/list/Star_list.txt""#, 2)
            .await
            .unwrap()
            .is_empty());
    }
}

#[tokio::test]
async fn dub_rejects_foreign_player_and_never_retries_denials() {
    let q = series();
    let target = Target::new(&q, "anidub").unwrap();
    let page = format!(
        r#"<h1>Звезда</h1><h4>Сезон 1, серии 2 из 2</h4>
        <div class="fmeta"><a href="https://anidub.com/xfsearch/year/2026/">2026</a>Аниме</div>
        <iframe id="playeriframe" src="https://player.ladonyvesna2005.info.invalid/index.php?v={PATH}&amp;playlist"></iframe>"#
    );
    assert!(target.frame(&page).is_none());
    for denied in [Error::Legal, Error::Status(403)] {
        let masters = AtomicUsize::new(0);
        let http = Http::mock(move |url, _| {
            if url == MASTER {
                assert_eq!(masters.fetch_add(1, Ordering::Relaxed), 0);
                Ok(playlist(1))
            } else {
                Err(denied)
            }
        });
        assert_eq!(refresh(&http, PATH, 720).await, Err(denied));
    }
}

#[tokio::test]
async fn dub_retries_only_transient_player_failures_once() {
    let calls = AtomicUsize::new(0);
    let http = Http::mock(move |url, _| {
        assert_eq!(url, MASTER);
        match calls.fetch_add(1, Ordering::Relaxed) {
            0 => Err(Error::Network),
            1 => Ok(playlist(1)),
            2 | 3 => Err(Error::Status(503)),
            4 => Err(Error::Legal),
            _ => panic!("extra retry"),
        }
    });
    let body = format!(r#"<option value="{PATH}">2 серия</option>"#);
    assert_eq!(dub::options(&http, &body, 2).await.unwrap().len(), 1);
    assert!(matches!(
        dub::player(&http, MASTER).await,
        Err(Error::Status(503))
    ));
    assert!(matches!(
        dub::player(&http, MASTER).await,
        Err(Error::Legal)
    ));
}
