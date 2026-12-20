use super::*;

fn liberty_row() -> Value {
    json!({
        "id": 77, "year": 2005, "name": {"main":"Ёж 2-й сезон", "english":"Hedgehog", "alternative":"Aria"},
        "type": {"value":"TV"}, "shikimori":{"id":120,"rating":"8.1"},
        "poster":{"preview":"/storage/releases/posters/77/poster.webp"},
        "genres":[{"name":"Приключения"}],
        "is_blocked_by_geo": false, "is_blocked_by_copyrights":false,
        "description":"Сезон\n\n\n  второй https://discard.invalid/player"
    })
}

fn episode(number: i32) -> Value {
    json!({"release_id":77, "ordinal":number,
        "hls_720":"https://cache.libria.fun/test.m3u8?temporary=yes",
        "preview":{"preview":format!("/storage/releases/episodes/previews/77/{number}/frame.jpg")}})
}

fn verification() -> Value {
    json!({"id":77,"episodes":[episode(2),episode(1)],
        "members":[{"role":{"value":"voicing"}}],
        "genres":[{"name":"Музыка"},{"name":"музыка"}]})
}

#[test]
fn liberty_page_preserves_search_and_paging() {
    let candidate = liberty_row();
    let mut adult = candidate.clone();
    adult["age_rating"] = json!({"is_adult":true});
    let mut blocked = candidate.clone();
    blocked["is_blocked_by_geo"] = true.into();
    let mut wrong_poster = candidate.clone();
    wrong_poster["poster"]["preview"] = "/storage/releases/posters/78/poster.jpg".into();
    let mut request = json!({"body":{
        "data":[adult, blocked, wrong_poster, candidate, candidate],
        "meta":{"pagination":{"current_page":1,"total_pages":2}}
    }, "query":"Aria еж", "year":2005,"series":true,"limit":1});
    let groups = handle("anime.batches", &request).unwrap();
    assert_eq!(groups["hasMore"], true);
    assert!(groups["batches"][0]["url"]
        .as_str()
        .unwrap()
        .starts_with("https://api.anilibria.app/api/v1/anime/releases/list?ids=77&"));
    assert_eq!(
        groups["batches"],
        json!([{"indices":[3],"url":liberty::verification_url("77",false)}])
    );
    let page = handle("anime.liberty", &request).unwrap();
    assert_eq!(page["indices"], json!([3]));
    assert_eq!(page["hasMore"], true);
    let card = &page["items"][0];
    assert_eq!(card["rating"], 8.1);
    assert_eq!(card["season"], 2);
    assert_eq!(card["overview"], "Сезон\n\nвторой");
    request["series"] = false.into();
    assert!(rows(&handle("anime.liberty", &request).unwrap()["items"]).is_empty());
    request["series"] = true.into();
    request["year"] = 2006.into();
    assert!(rows(&handle("anime.liberty", &request).unwrap()["items"]).is_empty());
}

#[test]
fn verified_release_does_not_expose_video_urls() {
    let request = json!({"candidates":[liberty_row()],"body":{"data":[verification()]}});
    let result = handle("anime.verify", &request).unwrap();
    let item = &result["items"][0];
    assert_eq!(item["id"], "anime-120");
    assert_eq!(item["episodes"], 2);
    assert_eq!(
        item["backdrop"],
        "https://api.anilibria.app/storage/releases/episodes/previews/77/2/frame.jpg"
    );
    assert_eq!(item["genres"], json!(["Музыка"]));
    assert!(!result.to_string().contains("m3u8"));
    assert!(!result.to_string().contains("temporary"));
}

#[test]
fn reject_unvoiced_or_non_consecutive_releases() {
    let mut no_voice = verification();
    no_voice["members"] = json!([]);
    let mut fractional = verification();
    fractional["episodes"][0]["ordinal"] = 1.5.into();
    let mut wrong = verification();
    wrong["episodes"][0]["release_id"] = 78.into();
    let mut no_hls = verification();
    no_hls["episodes"][0]["hls_720"] = "https://libria.fun.example.org/v.m3u8".into();
    let mut duplicate = verification();
    duplicate["episodes"][0]["ordinal"] = 1.into();
    let mut gap = verification();
    gap["episodes"][0]["ordinal"] = 3.into();
    for row in [no_voice, fractional, wrong, no_hls, duplicate, gap] {
        assert_eq!(liberty::episodes(&row, false).0, 0);
        assert_eq!(liberty::episodes(&row, true).0, 0);
    }
}

#[test]
fn tv_keeps_history_keys_distinct_for_latest_search_and_movie() {
    let mut candidate = liberty_row();
    candidate["latest_episode"] = episode(2);
    let mut req = json!({"tv":true,"latest":true,"body":[verification()],"candidates":[candidate]});
    let verify = |r: &Value| handle("anime.verify", r).unwrap()["items"].take();
    let latest = verify(&req);
    assert_eq!(latest[0]["id"], "anime-lib-77");
    assert_eq!(latest[0]["shiki"], 120);
    req["candidates"][0]["latest_episode"] = episode(3);
    assert_eq!(verify(&req), json!([]));
    req["latest"] = false.into();
    assert_eq!(verify(&req)[0]["id"], "anime-120");
    req["candidates"][0]["type"]["value"] = "MOVIE".into();
    assert_eq!(verify(&req), json!([]));
    req["body"][0]["episodes"] = json!([episode(1)]);
    let movie = verify(&req);
    assert_eq!(movie[0]["id"], "anime-lib-77");
    assert_eq!(movie[0]["shiki"], 0);
    assert_eq!(movie[0]["season"], 0);
}

#[test]
fn mac_episode_selection_does_not_require_hls() {
    let mut row = liberty_row();
    row["episodes"] = json!([
        {"release_id":77,"ordinal":2},{"release_id":77,"ordinal":1},
        {"release_id":77,"ordinal":2},{"release_id":77,"ordinal":1.5},
        {"release_id":17,"ordinal":3},{"release_id":77,"ordinal":100000}
    ]);
    let mut req = json!({"body":row,"liberty":77});
    assert_eq!(
        handle("anime.detail", &req).unwrap()["episodes"],
        json!([1, 2])
    );
    req["body"]["is_blocked_by_copyrights"] = true.into();
    assert!(handle("anime.detail", &req).is_err());
    req["body"]["is_blocked_by_copyrights"] = false.into();
    req["body"]["id"] = 7.into();
    assert!(handle("anime.detail", &req).is_err());
}

#[test]
fn shiki_uses_aired_counts_and_matching_artwork() {
    let mut row = json!({"id":42,"kind":"tv","status":"ongoing","russian":"Тест","name":"Example 3rd Season",
            "aired_on":"2001-02-01","episodes":24,"episodes_aired":4,"score":"9.2",
            "image":{"original":"/system/animes/original/41.jpg?12"},
            "description":"[i]Первое[/i] [[слово]]"});
    let mut req = json!({"query":"example","limit":2,"body":[row,row]});
    let page = handle("anime.shiki", &req).unwrap();
    assert_eq!(page["hasMore"], true);
    assert_eq!(rows(&page["items"]).len(), 1);
    let card = &page["items"][0];
    assert_eq!(card["poster"], "");
    assert_eq!(card["season"], 3);
    assert_eq!(card["episodes"], 4);
    assert_eq!(card["overview"], "Первое слово");
    row["episodes_aired"] = 1.into();
    req["body"] = json!([row]);
    assert!(rows(&handle("anime.shiki", &req).unwrap()["items"]).is_empty());
    req["body"] = json!({});
    assert!(handle("anime.shiki", &req).is_err());
}

#[test]
fn swift_summary_and_detail_require_explicit_permission() {
    let mut row = json!({"id":77,"is_blocked_by_geo":false,"is_blocked_by_copyrights":false,
        "name":{"main":"Тест"},"description":"<b>Один</b> &amp; два",
        "poster":{"src":"/storage/releases/posters/77/image.jpg"}});
    let result = handle(
        "anime.liberty",
        &json!({"body":[row,row],"profile":"swift"}),
    )
    .unwrap();
    let items = rows(&result["items"]);
    assert_eq!(items.len(), 1);
    assert_eq!(items[0]["overview"], "Один & два");
    assert_eq!(
        items[0]["poster"],
        "https://api.anilibria.app/storage/releases/posters/77/image.jpg"
    );
    row["episodes"] = json!([{"release_id":77,"ordinal":""},{"release_id":77,"ordinal":"1"}]);
    let detail = handle("anime.detail", &json!({"body":row,"liberty":77})).unwrap();
    assert_eq!(detail["episodes"], json!([]));
    assert!(handle("anime.detail", &json!({"body":[],"liberty":77})).is_err());
    row["is_blocked_by_geo"] = Value::Null;
    let blocked = handle("anime.liberty", &json!({"body":[row],"profile":"swift"})).unwrap();
    assert_eq!(blocked["items"], json!([]));
}

#[test]
fn backup_binds_only_active_episodes_and_its_own_poster() {
    let mut row = json!({"id":87,"myAnimeListId":42,"type":"tv","isAiring":1,"isActive":1,"isHentai":0,
    "year":2005,"titles":{"ru":"Тест","en":"Test"},"numberOfEpisodes":12,
    "posterUrl":"https://smotret-anime.org/posters/88.123.jpg",
    "episodes":[
        {"seriesId":87,"episodeType":"tv","isActive":1,"episodeInt":2},
        {"seriesId":87,"episodeType":"preview","isActive":1,"episodeInt":6},
        {"seriesId":88,"episodeType":"tv","isActive":1,"episodeInt":7}
    ]});
    let parse = |r: &Value| {
        handle(
            "anime.backup",
            &json!({"body":{"data":[r]},"kind":"tv","year":2005}),
        )
        .unwrap()
    };
    let result = parse(&row);
    assert_eq!(result["items"][0]["id"], "anime-42");
    assert_eq!(result["items"][0]["anime365"], 87);
    assert_eq!(result["items"][0]["episodes"], 2);
    assert_eq!(result["items"][0]["poster"], "");
    for flag in [json!(1), json!("invalid"), json!(null)] {
        row["isHentai"] = flag;
        assert_eq!(parse(&row)["items"], json!([]));
    }
}

#[test]
fn tv_search_counts_distinct_releases_and_updates_the_first_slot() {
    let source: Vec<_> = [1, 2, 1]
        .into_iter()
        .chain(3..=16)
        .enumerate()
        .map(|(index, id)| {
            let mut item = liberty_row();
            item["id"] = id.into();
            item["name"]["main"] = format!("Название {index}").into();
            item
        })
        .collect();
    let result = handle(
        "anime.liberty",
        &json!({"body":source,"tv":true,"limit":15}),
    )
    .unwrap();
    assert_eq!(
        result["indices"],
        json!([2, 1, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15])
    );
    assert_eq!(result["items"][0]["title"], "Название 2");
    let groups = handle("anime.batches", &json!({"body":source,"tv":true})).unwrap();
    assert_eq!(groups["batches"][0]["indices"], result["indices"]);
    assert_eq!(rows(&groups["batches"]).len(), 1);
    assert_eq!(result["items"][14]["liberty"], 15);
}

#[test]
fn tv_keeps_links_in_shiki_and_latest_synopses_only() {
    let synopsis = "О сериале https://example.invalid/info";
    let shiki = json!({"id":42,"kind":"tv","status":"released","russian":"Тест",
        "aired_on":"2005-01-01","episodes":2,"description":format!("[i]{synopsis}[/i]")});
    let result = handle("anime.shiki", &json!({"tv":true,"body":[shiki]})).unwrap();
    assert_eq!(result["items"][0]["overview"], synopsis);

    let mut candidate = liberty_row();
    candidate["description"] = synopsis.into();
    candidate["latest_episode"] = episode(2);
    for (latest, expected) in [(true, synopsis), (false, "")] {
        let request =
            json!({"tv":true,"latest":latest,"candidates":[candidate],"body":[verification()]});
        let verified = handle("anime.verify", &request).unwrap();
        assert_eq!(verified["items"][0]["overview"], expected);
        assert!(!verified.to_string().contains("m3u8"));
    }

    let backup = json!({"id":87,"myAnimeListId":42,"type":"tv","isActive":1,"isHentai":0,
        "year":2005,"titles":{"ru":"Тест"},"numberOfEpisodes":2,"descriptions":[{"value":synopsis}]});
    let result = handle("anime.backup", &json!({"body":{"data":[backup]}})).unwrap();
    assert_eq!(result["items"][0]["overview"], "");
}

#[test]
fn anime365_links_the_original_series_and_distinct_voiced_episodes() {
    let series =
        json!({"id":23,"myAnimeListId":7,"year":2024,"type":"tv","isActive":1,"isHentai":0});
    let mut req = json!({"shiki":7,"year":2024,"kind":"tv","series":true,"episodes":3,"body":[{"id":11},series]});
    let track = |n: i32| {
        json!({"seriesId":23,"type":"voiceRu","typeLang":"ru","typeKind":"voice","isActive":1,
        "series":series,"episodeId":100+n,"episode":{"seriesId":23,"episodeType":"tv","isActive":1,"id":100+n,"episodeInt":n}})
    };
    for tv in [true, false] {
        req["tv"] = json!(tv);
        req["body"] = json!([{"id":11},series]);
        let result = handle("anime.series", &req).unwrap();
        assert_eq!(result["seriesId"], 23);
        req["seriesId"] = result["seriesId"].clone();
        req["body"] = json!([track(1), track(1), track(4)]);
        assert_eq!(handle("anime.voices", &req).unwrap()["confirmed"], false);
        req["body"] = json!([track(1), track(3)]);
        assert_eq!(handle("anime.voices", &req).unwrap()["confirmed"], true);
        req["body"][1]["series"]["myAnimeListId"] = json!(77);
        assert_eq!(handle("anime.voices", &req).unwrap()["confirmed"], false);
    }
}

#[test]
fn latest_release_batches_use_original_slots_and_keep_the_last_duplicate() {
    let mut candidate = liberty_row();
    candidate["latest_episode"] = episode(2);
    let mut source = vec![Value::Null; 29];
    for index in [0, 13, 14, 28] {
        source[index] = candidate.clone();
    }
    let groups = handle(
        "anime.batches",
        &json!({"body":source,"tv":true,"latest":true}),
    )
    .unwrap();
    let url = liberty::verification_url("77", true);
    assert_eq!(
        groups["batches"],
        json!([{"url":url,"indices":[13]},{"url":url,"indices":[14]}])
    );
}
