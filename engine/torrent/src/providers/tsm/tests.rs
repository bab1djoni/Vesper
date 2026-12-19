use super::*;
use serde_json::json;

const PATH: &str = "/anime/107-hotaru-no-yomeiri";
const CARD: &str =
    r#"<a href='/anime/107-hotaru-no-yomeiri' class='m-ani-ti'><h2>Свадьба светлячков</h2></a>"#;
const PAGE: &str = r#"<h2 class="ani-full-name-ru">Свадьба светлячков</h2>
<span class="ani-full-name-alt">Firefly Wedding<br>ホタルの嫁入り</span>
<span class="ani-full-info-con"><b>Год: </b>2026</span>
<script>new Playerjs({id: "tsmp", file: [
{"title":"Трейлер 1","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/107/30001/hls/720/88db96c5fff0dc2e1ace900e1f84b582_720.m3u8"},
{"title":"Серия 02","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/070cb4c10efb65ceff705ba370d3d0be_720.m3u8,[1080p]https://nero.studiomir.club/animes/vids/encoded/107/2/hls/1080/070cb4c10efb65ceff705ba370d3d0be_1080.m3u8"}
]});</script>"#;
fn query() -> Query {
    Query {
        title: "Свадьба светлячков".into(),
        original: "Hotaru no Yomeiri".into(),
        year: 2026,
        season: 1,
        episode: 2,
        ..Default::default()
    }
}

#[tokio::test]
async fn episode_and_quality() {
    let http = Http::mock(|url, form| {
        if url == API {
            assert!(form.unwrap().starts_with("aniSeName=%D0%A1"));
            Ok(json!({"content":CARD}).to_string())
        } else {
            assert!(form.is_none());
            assert_eq!(url, format!("{SITE}{PATH}"));
            Ok(PAGE.to_owned())
        }
    });
    let rows = resolve(&http, &query()).await.unwrap();
    assert_eq!(rows.len(), 2);
    assert_eq!(rows[0].height, 1080);
    assert!(rows[0]
        .url
        .ends_with("/2/hls/1080/070cb4c10efb65ceff705ba370d3d0be_1080.m3u8"));
    assert_eq!(rows[1].height, 720);
    assert_eq!(rows[1].voice, "Студия МИР");
    assert!(resolve(
        &http,
        &Query {
            episode: 1,
            ..query()
        }
    )
    .await
    .unwrap()
    .is_empty());

    let page = r#"<script>new Playerjs({id: "tsmp", file: [
        {"title":"Серия 1","file":"[720p]https://nero.studiomir.club/animes/vids/encoded/102/1/hls/720/4941d20942302d2cec04f96ccab6e698_720.m3u8,[2160p]https://nero.studiomir.club/animes/vids/encoded/102/1/hls/4k/489e21d7bacb676ff1f290cbe4c3809a_4k.m3u8"}
    ]});</script>"#;
    assert_eq!(playlist(page, 102, 1)[0].height, 2160);
}

#[tokio::test]
async fn fallback_to_original_only_on_miss() {
    let http = Http::mock(|url, form| match form {
        Some("aniSeName=Missing&filters=&page=1&scrWdt=1920") => {
            Ok(json!({"content":""}).to_string())
        }
        Some("aniSeName=Firefly%20Wedding&filters=&page=1&scrWdt=1920") => {
            Ok(json!({"content":CARD}).to_string())
        }
        None => {
            assert_eq!(url, format!("{SITE}{PATH}"));
            Ok(PAGE.to_owned())
        }
        _ => panic!(),
    });
    let q = Query {
        title: "Missing".into(),
        original: "Firefly Wedding".into(),
        ..query()
    };
    assert_eq!(resolve(&http, &q).await.unwrap().len(), 2);
    let invalid = Http::mock(|_, form| {
        assert!(form.unwrap().starts_with("aniSeName=Missing"));
        Ok("bad JSON".into())
    });
    assert!(resolve(&invalid, &q).await.unwrap().is_empty());
    assert_eq!(
        resolve(&Http::mock(|_, _| Err(Error::Network)), &q)
            .await
            .unwrap_err(),
        Error::Network
    );
}

#[test]
fn card_links_and_counts() {
    let names = [normalize(&query().title), normalize(&query().original)];
    let cards = |input: String| candidates(&json!({"content":input}).to_string(), &names);
    let mixed = CARD.repeat(2)
        + &CARD.replace(PATH, &format!("{SITE}{PATH}"))
        + &CARD
            .replace("Свадьба светлячков", "Другое")
            .replace("107", "108");
    let result = cards(mixed).unwrap();
    assert_eq!(result.len(), 1);
    assert_eq!(result[0].id, 107);
    for link in [
        "https://outside.invalid/anime/107-a",
        "/anime/../107-a",
        "/anime/0-b",
        "/anime/107-a?query",
        "/anime/107-a#hash",
    ] {
        assert!(cards(CARD.replace(PATH, link)).unwrap().is_empty());
    }
    assert!(cards(CARD.repeat(61)).is_none());
    assert!(cards(
        (1..=5)
            .map(|id| CARD.replace("107", &id.to_string()))
            .collect()
    )
    .is_none());
}

#[tokio::test]
async fn reject_ambiguous_match_and_invalid_queries() {
    let http = Http::mock(|_, form| {
        if form.is_some() {
            Ok(json!({"content":CARD.to_owned()+&CARD.replace("107","108")}).to_string())
        } else {
            Ok(PAGE.into())
        }
    });
    assert!(resolve(&http, &query()).await.unwrap().is_empty());
    let never = Http::mock(|_, _| panic!());
    for bad in [
        Query {
            season: 0,
            ..query()
        },
        Query { year: 0, ..query() },
        Query {
            episode: 10000,
            ..query()
        },
        Query {
            title: "Season 3".into(),
            original: "Сезон 2".into(),
            ..query()
        },
        Query {
            season: 2,
            original: "3rd season".into(),
            ..query()
        },
    ] {
        assert!(resolve(&never, &bad).await.unwrap().is_empty());
    }
}

#[test]
fn metadata_and_seasons() {
    let q = query();
    let names = [normalize(&q.title), normalize(&q.original)];
    assert!(page_matches(PAGE, &names, 2026, 1));
    assert!(!page_matches(PAGE, &names, 2025, 1));
    assert!(!page_matches(PAGE, &names, 2026, 2));
    assert!(!page_matches(
        &PAGE.replace(&q.title, "Чужое"),
        &names,
        2026,
        1
    ));
    for field in [
        "<b>Год: </b>2025",
        "<b>Озвучка:</b>Субтитры",
        "<b>Тип:</b>Полнометражный фильм",
        "<b>Тип:</b>ТВ-субтитры",
        "<b>Перевод:</b>Японский оригинал",
    ] {
        assert!(!page_matches(
            &format!("{PAGE}<span class='ani-full-info-con'>{field}</span>"),
            &names,
            2026,
            1
        ));
    }
    assert!(!page_matches(
        &format!("{PAGE}<div><strong>Озвучка:</strong></div><div>Субтитры</div>"),
        &names,
        2026,
        1
    ));
    assert_eq!(season(["2-й сезон", "2nd Season", "第2期"]), Some(2));
    assert_eq!(season(["Season 2", "第3期"]), None);
    assert!(page_matches(
        &PAGE.replace("Firefly Wedding", "Firefly Wedding Season 2"),
        &names,
        2026,
        2
    ));
}

#[test]
fn require_one_player_one_episode_and_matching_hls_paths() {
    for (before, after) in [
        ("tsmp", "other"),
        ("file: [", "file: [{bad},"),
        ("file: [", "file: [], file: ["),
        ("Трейлер 1", "Серия 2"),
        ("Серия 02", "Серия 2 (спешл)"),
        ("Серия 02", "Серия 2.1"),
        ("https:", "http:"),
        ("nero.", "user@nero."),
        (".club/", ".club:443/"),
        (".club/", ".club.invalid/"),
        (".m3u8", ".m3u8?x=1"),
        ("/107/", "/108/"),
        ("/2/hls", "/30001/hls"),
        ("_720.m3u8", "_4k.m3u8,extra"),
    ] {
        let streams = playlist(&PAGE.replace(before, after), 107, 2);
        if before == "_720.m3u8" {
            assert_eq!(streams.len(), 1);
        } else {
            assert!(streams.is_empty(), "{after}");
        }
    }
    assert!(playlist(&PAGE.repeat(2), 107, 2).is_empty());
    assert_eq!(
        playlist(&PAGE.replace("[1080p]", "[720p]"), 107, 2).len(),
        1
    );
    assert!(playlist(
        &PAGE.replace("file: [", &format!("file: [{}", "{},".repeat(500))),
        107,
        2
    )
    .is_empty());
}
#[tokio::test]
async fn tv_card_season_is_checked_before_search() {
    let never = Http::mock(|_, _| panic!("conflicting season must not issue an HTTP request"));
    for (declared, season, original) in [
        (1, 2, "Example"),
        (0, 2, "Example"),
        (0, 1, "Example Season 2"),
        (2, 1, "Example Season 2"),
        (2, 2, "Example Season 3"),
        (-1, 1, "Example"),
        (100, 1, "Example"),
    ] {
        let q = Query {
            declared_season: Some(declared),
            season,
            original: original.into(),
            ..query()
        };
        assert!(resolve(&never, &q).await.unwrap().is_empty());
    }
    let offline = Http::mock(|_, _| Err(Error::Network));
    for (declared, season) in [(0, 2), (1, 1), (1, 2), (2, 2)] {
        let q = Query {
            declared_season: Some(declared),
            season,
            original: "Example Season 2".into(),
            ..query()
        };
        assert_eq!(resolve(&offline, &q).await, Err(Error::Network));
    }
}
