use super::*;
use serde_json::json;

const ID: &str = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const MASTER: &str = "https://bl.rutube.ru/playlist.m3u8";
const MEDIA: &str = "#EXTM3U\n#EXTINF:5000,\npart.ts\n#EXT-X-ENDLIST";

fn movie() -> Query {
    Query {
        title: "Кино".into(),
        year: 2021,
        ..Query::default()
    }
}

fn matches(q: &Query, raw: &str, seconds: i32, kind: &str, official: bool) -> bool {
    Title::parse(raw, seconds, kind, official).is_some_and(|title| title.matches(q))
}

fn search() -> Value {
    json!({"results":[{"id":ID,"title":"Кино (2021) | Cinema (Дубляж)","duration":5000,"is_locked":false,"is_paid":false,"movie_meta":{"content_type":"Фильм"}}]})
}

fn options() -> Value {
    json!({"video_id":ID,"has_video":true,"is_licensed":true,"acl_access":{"allowed":true},"video_balancer":{"m3u8":MASTER},"duration":5000000,"title":"Кино (2021) Дубляж"})
}

#[test]
fn search_excludes_restricted_or_unrelated_publications() {
    let q = movie();
    for (field, value) in [
        ("is_paid", json!(true)),
        ("is_locked", json!(true)),
        ("is_hidden", json!(true)),
        ("is_deleted", json!(true)),
        ("is_adult", json!(true)),
        ("id", json!("abc")),
        ("title", json!("Кино (2021) трейлер")),
        ("title", json!("Кино 2 (2021)")),
        ("title", json!("Кино (2020)")),
    ] {
        let mut data = search();
        data["results"][0][field] = value;
        assert!(
            publications(&data.to_string())
                .unwrap()
                .iter()
                .all(|hit| !hit.title.matches(&q)),
            "{field}"
        );
    }
    assert!(matches(
        &Query {
            title: "1917".into(),
            year: 2019,
            ..Query::default()
        },
        "1917 (2019)",
        5000,
        "Фильм",
        false
    ));
}

#[test]
fn restrict_to_exact_season_episode() {
    let q = Query {
        season: 2,
        episode: 3,
        ..movie()
    };
    for title in ["Кино, 2 сезон, 3 серия", "Кино. Сезон 2. Серия 3"] {
        assert!(matches(&q, title, 1400, "Сериал", false));
        assert!(!matches(&movie(), title, 5000, "Сериал", false));
    }
    for title in [
        "Кино, 2 сезон, 3-4 серии",
        "Кино, сезон 2, серия 3–4",
        "Кино, 2 сезон, 33 серия",
        "Кино, 1 сезон, 3 серия",
    ] {
        assert!(!matches(&q, title, 1400, "Сериал", false), "{title}");
    }
}

#[test]
fn options_require_public_licensed_and_unrestricted_content() {
    assert!(master(&options(), ID).is_some());
    assert!(master(&options(), "another").is_none());
    for (field, value) in [
        ("has_video", json!(false)),
        ("is_licensed", json!(false)),
        ("drm_token", json!("protected")),
        ("limits", json!(["geo"])),
        ("acl_access", json!({"allowed":false})),
        ("is_paid", json!(true)),
    ] {
        let mut data = options();
        data[field] = value;
        assert!(master(&data, ID).is_none());
    }
    for url in [
        "http://bl.rutube.ru/a",
        "https://rutube.ru.example.org/a",
        "https://localhost/a",
        "https://user@rtbcdn.ru/a",
        "https://@rtbcdn.ru/a",
        "https://rtbcdn.ru:1234/a",
    ] {
        assert!(hls::trusted(None, url).is_none(), "{url}");
    }
}

#[test]
fn validate_vod_duration_segments_and_initialization() {
    let base = Url::parse(MASTER).unwrap();
    assert!(hls::media(MEDIA, &base, 5000));
    assert!(!hls::media(MEDIA, &base, 5800));
    assert!(hls::media(
        &MEDIA.replace("#EXTINF", "#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF"),
        &base,
        5000
    ));
    for data in [
        MEDIA.replace("part.ts", "//other.test/file"),
        MEDIA.replace("part.ts", ""),
        MEDIA.replace("#EXT-X-ENDLIST", ""),
        MEDIA.replace("#EXTINF", "#EXT-X-KEY:METHOD=AES-128\n#EXTINF"),
        MEDIA.replace("#EXTINF", "#EXT-X-MAP:URI=\"//other.test/file\"\n#EXTINF"),
        MEDIA.replace("#EXTINF", "#EXT-X-BYTERANGE:123@0\n#EXTINF"),
    ] {
        assert!(!hls::media(&data, &base, 5000));
    }
}

#[tokio::test]
async fn resolve_muxed_variants_and_revalidate_mobile_publications() {
    let http = Http::mock(|url, _| {
        if url.starts_with("https://rutube.ru/api/search/video/?query=") {
            return Ok(search().to_string());
        }
        if url == format!("https://rutube.ru/api/play/options/{ID}/") {
            return Ok(options().to_string());
        }
        match url {
            MASTER=>Ok(concat!("#EXTM3U\n",
              "#EXT-X-STREAM-INF:BANDWIDTH=2000,RESOLUTION=1920x1080,AUDIO=\"external\"\nvideo.m3u8\n",
              "#EXT-X-STREAM-INF:BANDWIDTH=1800,RESOLUTION=1920x1080,CODECS=\"vp09,opus\"\nvp9.m3u8\n",
              "#EXT-X-STREAM-INF:BANDWIDTH=1600,RESOLUTION=1920x1080\nhttps://other.test/stream.m3u8\n",
              "#EXT-X-STREAM-INF:BANDWIDTH=1400,RESOLUTION=1280x720\nbad.m3u8\n",
              "#EXT-X-STREAM-INF:BANDWIDTH=1200,CODECS=\"avc1.42c014, mp4a.40.2\",RESOLUTION=1280x720\nhttps://a.rtbcdn.ru/good.m3u8\n").into()),
            "https://bl.rutube.ru/bad.m3u8"=>Err(Error::Network),
            "https://a.rtbcdn.ru/good.m3u8"=>Ok(MEDIA.into()),
            _=>panic!("unexpected request")
        }
    });
    let q = movie();
    let mut list = find(&http, &q).await.unwrap();
    assert_eq!(list.len(), 1);
    let source = list.pop().unwrap();
    assert_eq!(source.voice, "Дубляж");
    let streams = extract(&http, &q, &source).await.unwrap();
    assert_eq!(streams.len(), 1);
    assert_eq!(streams[0].height, 720);
    assert_eq!(streams[0].url, "https://a.rtbcdn.ru/good.m3u8");
    let mobile = Source {
        seconds: 0,
        voice: String::new(),
        ..source
    };
    assert_eq!(extract(&http, &q, &mobile).await.unwrap(), streams);
    assert!(extract(&http, &Query { year: 2001, ..q }, &mobile)
        .await
        .unwrap()
        .is_empty());
}

#[tokio::test]
async fn catalog_accepts_partial_titles_with_valid_posters_and_first_season_only() {
    let http = Http::mock(|url, _| {
        assert!(url.starts_with("https://rutube.ru/api/search/video/?query="));
        let base = search()["results"][0].clone();
        let row = |name: &str, kind: &str, poster: &str, official: bool| {
            let mut item = base.clone();
            item["title"] = json!(name);
            item["movie_meta"] = json!({"content_type":kind,"kinopoisk_rating":8.4});
            item["thumbnail_url"] = json!(poster);
            item["is_official"] = json!(official);
            item
        };
        let pic = "https://pic.rtbcdn.ru/pic.jpg";
        Ok(json!({"results":[
            row("Кино и мультфильмы (2021)", "Фильм", pic, false),
            row("Кино, 1 сезон, 2 серия", "Сериал", pic, true),
            row("Кино, 2 сезон, 2 серия", "Сериал", pic, true),
            row("Кино (2021)", "Фильм", "https://pic.rtbcdn.ru.invalid/a", false),
            row("Другое (2021)", "Фильм", pic, true)
        ]})
        .to_string())
    });
    let films = catalog(&http, &Query { year: 0, ..movie() }).await.unwrap();
    assert_eq!(films.len(), 2);
    assert_eq!(films[0]["name"], "Кино");
    assert_eq!(films[0]["type"], "series");
    assert_eq!(films[1]["type"], "movie");
    assert_eq!(films[1]["imdbRating"], 8.4);
    assert_eq!(films[1]["id"], format!("rutube-{ID}"));
    assert_eq!(
        catalog(&http, &movie()).await.unwrap(),
        vec![films[1].clone()]
    );
    assert!(find(
        &http,
        &Query {
            title: "мультфильмы".into(),
            ..movie()
        }
    )
    .await
    .unwrap()
    .is_empty());
}

#[tokio::test]
async fn prefer_matching_duration_before_official_compilation() {
    let http = Http::mock(|_, _| {
        let film = search()["results"][0].clone();
        let mut pack = film.clone();
        pack["duration"] = json!(12480);
        pack["is_official"] = json!(true);
        pack["id"] = json!("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        Ok(json!({"results":[pack,film]}).to_string())
    });
    let rows = find(
        &http,
        &Query {
            minutes: 83,
            ..movie()
        },
    )
    .await
    .unwrap();
    assert_eq!(rows.len(), 2);
    assert_eq!(rows[0].key, ID);
}

#[tokio::test]
async fn failed_variant_is_not_an_empty_result() {
    let http = Http::mock(|url, _| match url {
        MASTER => {
            Ok("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1400,RESOLUTION=1280x720\nbad.m3u8\n".into())
        }
        "https://bl.rutube.ru/bad.m3u8" => Err(Error::Status(503)),
        _ if url == format!("https://rutube.ru/api/play/options/{ID}/") => {
            Ok(options().to_string())
        }
        _ => panic!("unexpected request"),
    });
    let source = Source {
        key: ID.into(),
        ..Default::default()
    };
    assert!(matches!(
        extract(&http, &movie(), &source).await,
        Err(Error::Status(503))
    ));
}
