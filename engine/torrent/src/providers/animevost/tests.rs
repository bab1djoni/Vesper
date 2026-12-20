use super::*;
use serde_json::json;
use std::sync::{Arc, Mutex};

pub(super) fn query() -> Query {
    Query {
        title: "Тетрадь смерти".into(),
        original: "Death Note".into(),
        year: 2006,
        season: 1,
        episode: 2,
        ..Default::default()
    }
}
fn release(id: i32) -> Value {
    json!({"title":"Тетрадь Смерти / Death Note [1-37 из 37]","id":id,"year":"2006","type":"ТВ","series":"{'1 серия':'1'}"})
}
const PLAY: &str = r#"[{"name":"1 серия","hd":"http://video.animetop.info/720/2147383621.mp4"},
    {"name":"02  серия","hd":"http://video.animetop.info/720/2147383622.mp4","std":"http://video.animetop.info/2147383622.mp4"}]"#;

#[tokio::test]
async fn exact_episode_uses_api_id_and_upgrades_https() {
    let http = Http::mock(|url, form| match url {
        SEARCH => {
            assert_eq!(form,Some("name=%D0%A2%D0%B5%D1%82%D1%80%D0%B0%D0%B4%D1%8C+%D1%81%D0%BC%D0%B5%D1%80%D1%82%D0%B8"));
            Ok(json!({"state":{"status":"ok"},"data":[release(154),release(154)]}).to_string())
        }
        PLAYLIST => {
            assert_eq!(form, Some("id=154"));
            Ok(PLAY.into())
        }
        _ => panic!(),
    });
    let rows = resolve(&http, &query()).await.unwrap();
    assert_eq!(rows.len(), 2);
    assert_eq!(
        rows[0].url,
        "https://video.animetop.info/720/2147383622.mp4"
    );
    assert_eq!(rows[0].voice, "AnimeVost");
    assert_eq!(rows[1].height, 480);
}

#[tokio::test]
async fn retry_only_search_misses() {
    let calls = Arc::new(Mutex::new(Vec::new()));
    let record = calls.clone();
    let http = Http::mock(move |url, form| {
        assert_eq!(url, SEARCH);
        let mut seen = record.lock().unwrap();
        seen.push(form.unwrap().to_string());
        match seen.len() {
            1 => Err(Error::Status(404)),
            2 => Ok(json!({"error":"Ничего не найдено"}).to_string()),
            3 => Ok(json!({"data":[release(154)]}).to_string()),
            _ => panic!(),
        }
    });
    let q = query();
    assert_eq!(Search::new(&q).lookup(&http, &q).await.unwrap(), Some(154));
    assert_eq!(calls.lock().unwrap().len(), 3);
    for rows in [
        vec![],
        vec![release(154), release(155)],
        vec![release(154); 61],
    ] {
        let http = Http::mock(move |url, form| {
            assert_eq!(url, SEARCH);
            assert!(form.unwrap().contains('+') && !form.unwrap().contains("Death"));
            Ok(json!({"data":rows}).to_string())
        });
        assert!(resolve(&http, &q).await.unwrap().is_empty());
    }
    let offline = Http::mock(|_, _| Err(Error::Network));
    assert!(matches!(resolve(&offline, &q).await, Err(Error::Network)));
}

#[test]
fn suffixes_and_season_markers() {
    for (name, expected) in [
        ("Рандеву с Жизнью (четвёртый сезон)", 4),
        ("Date A Live IV", 4),
        ("Рандеву с жизнью 5", 5),
        ("Date a Live II", 2),
        ("Jujutsu Kaisen 2nd Season", 2),
        ("JUJUTSU KAISEN Season 2", 2),
        ("Цикл историй: Межсезонье и сезон монстров", 0),
        ("Сериал (2024)", 0),
        ("Фильм 2", 0),
        ("New Part II", 0),
        ("X 2-й сезон", 2),
    ] {
        assert_eq!(base(name).1, expected, "{name}");
    }
    let q = Query {
        title: "Магическая битва 2".into(),
        original: "Jujutsu Kaisen 2nd Season".into(),
        year: 2023,
        ..query()
    };
    let s = Search::new(&q);
    assert_eq!(s.queries[1], "Магическая битва");
    let mut row = json!({"id":"3014","title":"Магическая битва (второй сезон) / Jujutsu Kaisen II [1-23 из 23] [ОВА 1]","type":"ТВ","year":"2023+"});
    assert_eq!(s.match_id(&row, &q), Some(3014));
    for name in [
        "Магическая битва",
        "Магическая битва (второй сезон) / Jujutsu Kaisen III",
        "Магическая битва [анонс]",
    ] {
        row["title"] = json!(name);
        assert!(s.match_id(&row, &q).is_none());
    }
}

#[test]
fn filters_subtitles_missing_episodes_and_wrong_media() {
    let q = query();
    let search = Search::new(&q);
    for (field, v) in [
        ("id", json!(3071)),
        ("id", json!(598)),
        ("id", json!(809)),
        ("type", json!("полнометражный фильм")),
        ("title", json!("Тетрадь смерти [субтитры]")),
        ("genre", json!("subbed")),
        ("series", json!({})),
        ("series", json!("null")),
        ("series", Value::Null),
        ("year", json!("2005")),
    ] {
        let mut row = release(154);
        row[field] = v;
        assert!(search.match_id(&row, &q).is_none(), "{row}");
    }
}

#[tokio::test]
async fn film_requires_film_marker_and_exact_year() {
    let http = Http::mock(|url, _| {
        match url {
        SEARCH=>Ok(json!({"data":[{"id":1742,"title":"Твоё имя / Kimi no Na wa. [1 из 1]","year":2016,"type":"полнометражный фильм"}]}).to_string()),
        PLAYLIST=>Ok(PLAY.replace("02  серия","Фильм")),
        _=>panic!()
    }
    });
    let q = Query {
        title: "Твое имя".into(),
        year: 2016,
        ..Default::default()
    };
    assert_eq!(resolve(&http, &q).await.unwrap().len(), 2);
    assert!(playlist(PLAY, 0).is_empty());
}

#[test]
fn duplicate_episode_or_invalid_cdn_returns_no_streams() {
    assert!(playlist(&PLAY.replace("1 серия", "2 серия"), 2).is_empty());
    for name in [
        "2 серия (спешл)",
        "2 серия.",
        "серия 2",
        "12 серия",
        "ОВА",
        "Фильм",
        "",
    ] {
        assert!(playlist(&PLAY.replace("02  серия", name), 2).is_empty());
    }
    for value in [
        "outside.invalid",
        "video.animetop.info:443",
        "VIDEO.animetop.info.evil",
        "video.animetop.info/../",
        "user@video.animetop.info",
    ] {
        assert!(playlist(&PLAY.replace("video.animetop.info", value), 2).is_empty());
    }
    for tail in ["?x=1", "#hash", "/", "/../file.mp4", " "] {
        assert!(playlist(&PLAY.replace(".mp4", &format!(".mp4{tail}")), 2).is_empty());
    }
    let mut rows:Vec<_>=(1..=2500).map(|id|json!({"name":format!("{id} серия"),"hd":"http://video.animetop.info/720/10.mp4","std":"https://video.animetop.info/720/10.mp4"})).collect();
    assert_eq!(playlist(&json!(rows).to_string(), 2500).len(), 1);
    rows.push(Value::Null);
    assert!(playlist(&json!(rows).to_string(), 2500).is_empty());
}

pub(super) const SITE_CARD: &str = r#"<div class="shortstory"><div class="shortstoryHead">
<a href="/tip/tv/154-death-note1.html">Тетрадь Смерти / Death Note [1-37 из 37]</a>
<h1>Тетрадь Смерти / Death Note [1-37 из 37]</h1></div>
<p><strong>Год выхода: </strong>2006</p><p>Тип: ТВ</p></div>"#;

#[tokio::test]
async fn site_only_after_outage_checks_real_episode_and_media() {
    for playlist_failure in [false, true] {
        let http = Http::mock(move |url, form| match url {
            SEARCH if playlist_failure => Ok(json!({"data":[release(154)]}).to_string()),
            SEARCH => Err(Error::Network),
            PLAYLIST => Err(Error::Status(503)),
            u if u.starts_with("https://animevost.org/index.php?do=search&") => {
                Ok(SITE_CARD.into())
            }
            "https://animevost.org/tip/tv/154-death-note1.html" => Ok(format!(
                r#"{SITE_CARD}<script>var data = {{"1 серия":"101","2 серия":"102",}};</script>"#
            )),
            "https://video.animetop.info/720/102.mp4" => {
                assert_eq!(form, Some("bytes=0-15"));
                Ok("mp4".into())
            }
            "https://video.animetop.info/102.mp4" => Ok("html".into()),
            _ => panic!("unexpected request"),
        });
        let rows = resolve(&http, &query()).await.unwrap();
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].height, 720);
    }
    let http = Http::mock(|url, _| {
        assert_eq!(url, SEARCH);
        Err(Error::Legal)
    });
    assert!(matches!(resolve(&http, &query()).await, Err(Error::Legal)));
}
