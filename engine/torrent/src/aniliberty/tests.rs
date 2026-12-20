use super::*;
use serde_json::json;
use std::{cell::RefCell, future::ready};

fn query() -> Query {
    Query {
        anime: true,
        title: "Магическая битва".into(),
        year: 2020,
        shiki: 40748,
        season: 1,
        episode: 1,
        ..Default::default()
    }
}

fn series() -> Value {
    json!({"id":8789,"type":{"value":"TV"},"year":2020,"name":{"main":"Магическая битва!"},
    "shikimori":{"id":40748},"mal":{"id":40748},"age_rating":{"is_adult":false},
    "is_blocked_by_geo":false,"is_blocked_by_copyrights":false,
    "episodes":[
        {"ordinal":1,"release_id":8789,
         "hls_480":"https://cache.libria.fun/480/c.m3u8",
         "hls_720":"https://aniliberty.top/720/b.m3u8",
         "hls_1080":"https://cache.libria.fun/1080/a.m3u8?countryIso=DE&isAuthorized=0"},
        {"ordinal":2,"release_id":8789,"hls_720":"https://anilibria.top/720/d.m3u8"},
        {"ordinal":3,"release_id":8789,"hls_1080":"http://cache.libria.fun/1080/e.m3u8"}
    ]})
}

#[tokio::test]
async fn shared_release_checks_id_rights_and_episode() {
    let mut q = query();
    q.liberty = 8789;
    let mut doc = series();
    assert_eq!(streams(&q, Some(&doc)).await.unwrap().len(), 3);
    q.liberty += 1;
    assert!(streams(&q, Some(&doc)).await.unwrap().is_empty());
    q.liberty -= 1;
    doc["is_blocked_by_geo"] = json!(true);
    assert!(streams(&q, Some(&doc)).await.unwrap().is_empty());
    doc["is_blocked_by_geo"] = json!(false);
    q.episode = 4;
    assert!(streams(&q, Some(&doc)).await.unwrap().is_empty());
}

#[test]
fn title_type_rights_and_year_must_match() {
    let q = query();
    for field in ["is_blocked_by_geo", "is_blocked_by_copyrights"] {
        let mut row = series();
        row.as_object_mut().unwrap().remove(field);
        assert!(!matches(&q, &row));
        for value in [json!(true), json!(null), json!("false")] {
            row[field] = value;
            assert!(!matches(&q, &row));
        }
    }
    let mut row = series();
    row["age_rating"]["is_adult"] = json!(true);
    assert!(!matches(&q, &row));
    row.as_object_mut().unwrap().remove("age_rating");
    for kind in ["TV", "ONA", "OVA"] {
        row["type"]["value"] = json!(kind);
        assert!(matches(&q, &row));
    }
    row["year"] = json!(2019);
    assert!(!matches(&q, &row));
    row["year"] = json!(2020);
    row["type"]["value"] = json!("MOVIE");
    assert!(!matches(&q, &row));
    let movie = Query {
        season: 0,
        episode: 0,
        ..q
    };
    assert_eq!(episode(&movie, 8789, &row).len(), 3);
    assert!(episode(&movie, 8789, &series()).is_empty());
}

#[test]
fn explicit_id_wins_and_mal_needs_both_title_and_missing_shiki() {
    let mut row = series();
    let mut q = query();
    row["shikimori"]["id"] = json!(1);
    assert!(!matches(&q, &row));
    row["shikimori"] = Value::Null;
    assert!(matches(&q, &row));
    q.title.push_str(" 2");
    assert!(!matches(&q, &row));
    q.liberty = 8789;
    assert!(matches(&q, &row));
    q.liberty += 1;
    assert!(!matches(&q, &row));
}

#[test]
fn exact_episode_or_nothing() {
    let mut q = query();
    let mut row = series();
    let streams = episode(&q, 8789, &row);
    assert_eq!(
        streams.iter().map(|s| s.height).collect::<Vec<_>>(),
        [1080, 720, 480]
    );
    assert_eq!(
        streams[0].url,
        "https://cache.libria.fun/1080/a.m3u8?countryIso=DE&isAuthorized=0"
    );
    assert!(episode(&q, 8790, &row).is_empty());
    q.episode = 3;
    assert!(episode(&q, 8789, &row).is_empty());
    q.episode = 2;
    assert_eq!(episode(&q, 8789, &row)[0].height, 720);
    row["episodes"][1]["release_id"] = json!(4);
    assert!(episode(&q, 8789, &row).is_empty());
    row["episodes"][1]["release_id"] = json!(8789);
    row["episodes"][0]["ordinal"] = json!(2.0);
    assert!(episode(&q, 8789, &row).is_empty());
    row["episodes"][0]["ordinal"] = json!(2.5);
    assert_eq!(episode(&q, 8789, &row).len(), 1);
}

#[test]
fn only_provider_hls_with_an_unmodified_query() {
    assert!(valid_hls(
        "https://x.y.libria.fun/a/b.m3u8?token=A%2Fb&country=RU"
    ));
    for bad in [
        "http://libria.fun/a.m3u8",
        "https://libria.fun.invalid/a.m3u8",
        "https://evil-libria.fun/a.m3u8",
        "https://user@cache.libria.fun/a.m3u8",
        "https://cache.libria.fun:443/a.m3u8",
        "https://cache.libria.fun:8443/a.m3u8",
        "https://cache.libria.fun/a.m3u8#frag",
        "https://cache.libria.fun/a/../b.m3u8",
        "https://cache.libria.fun/a/%2e%2e/b.m3u8",
        "https://cache.libria.fun/a/b.mp4",
        "https://cache.libria.fun/a/b.m3u8 ",
        " https://cache.libria.fun/a.m3u8",
        "HTTPS://cache.libria.fun/a.m3u8",
        "https://cache.libria.fun\\@evil.invalid/a.m3u8",
        "https://cache.libria.fun/a.m3u8\n",
        "https://cache.libria.fun/b.M3U8",
        "https://cache.libria.fun/a%5cb.m3u8",
        "https://libria.fun?foo=/a.m3u8",
        "https://libria.fun/%00a.m3u8",
    ] {
        assert!(!valid_hls(bad), "{bad}");
    }
    assert!(!valid_hls(&format!(
        "https://libria.fun/{}.m3u8",
        "a".repeat(4100)
    )));
}

#[tokio::test]
async fn search_rechecks_details_and_rejects_ambiguous_titles() {
    let q = query();
    let calls = RefCell::new(vec![]);
    let found = resolve(&q, |url| {
        let first = calls.borrow().is_empty();
        calls.borrow_mut().push(url);
        ready(Ok(if first {
            json!([series(), series()])
        } else {
            series()
        }))
    })
    .await
    .unwrap();
    assert_eq!(found.len(), 3);
    let calls = calls.into_inner();
    assert_eq!(calls.len(), 2);
    assert!(calls[0].starts_with(&format!("{API}/app/search/releases?query=")));
    assert!(calls[0].contains("%20"));
    assert_eq!(calls[1], format!("{API}/anime/releases/8789"));
    let mut other = series();
    other["id"] = json!(1);
    let empty = resolve(&q, |url| {
        assert!(url.contains("/app/search/"));
        ready(Ok(json!([series(), other])))
    })
    .await
    .unwrap();
    assert!(empty.is_empty());
    let wrong = resolve(&q, |url| {
        ready(Ok(if url.contains("/app/search/") {
            json!([series()])
        } else {
            other.clone()
        }))
    })
    .await
    .unwrap();
    assert!(wrong.is_empty());
    assert!(resolve(&q, |_| ready(Err(()))).await.is_err());
    assert!(resolve(&q, |_| ready(Ok(json!({})))).await.is_err());
}

#[tokio::test]
async fn direct_id_skips_search_invalid_queries_never_request() {
    let q = query();
    let direct = Query {
        liberty: 8789,
        shiki: 0,
        ..q.clone()
    };
    let streams = resolve(&direct, |url| {
        assert_eq!(url, format!("{API}/anime/releases/8789"));
        ready(Ok(series()))
    })
    .await
    .unwrap();
    assert_eq!(streams.len(), 3);
    for invalid in [
        Query {
            title: "a".repeat(181),
            ..q.clone()
        },
        Query {
            season: 0,
            ..q.clone()
        },
        Query {
            episode: 0,
            ..q.clone()
        },
        Query {
            episode: 100000,
            ..q.clone()
        },
        Query {
            shiki: 0,
            ..q.clone()
        },
        Query {
            title: "".into(),
            ..q.clone()
        },
        Query { anime: false, ..q },
    ] {
        assert!(resolve(&invalid, |_| -> std::future::Ready<_> {
            panic!("unexpected request")
        })
        .await
        .unwrap()
        .is_empty());
    }
}
