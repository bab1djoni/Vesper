use super::*;

fn apply(request: Value) -> Value {
    dispatch(&request).unwrap()
}

fn source(name: &str, count: usize, ok: bool) -> Value {
    json!({"name":name,"count":count,"more":false,"ok":ok})
}

#[test]
fn separate_release_year_without_losing_numeric_titles() {
    for (q, name, year) in [
        ("1917", "1917", 0),
        ("1917 2019", "1917", 2019),
        ("Дюна ( 2021 )", "Дюна", 2021),
        ("Бегущий по лезвию 2049", "Бегущий по лезвию 2049", 0),
        ("! 2000", "! 2000", 0),
    ] {
        assert_eq!(
            apply(json!({"op":"query","query":q,"latest":2028})),
            json!({"title":name,"year":year})
        );
    }
}

#[test]
fn search_selects_richest_duplicate_then_scores_both_titles() {
    // The groups intentionally arrive in a different order than their priorities.
    let mut r = json!({"op":"page","section":"search","page":1,"query":"Ёж","year":2024,
    "filter":{},"sources":[source("zona",4,true),source("feed",1,true),source("rutube",1,true),
        source("liberty",2,true),source("shiki",1,false)],
    "items":[
        {"id":"z","year":2024,"title":"Еж. В пути","poster":true},
        {"id":"other","year":2024,"title":"Лес","original":"Ёж","poster":true},
        {"id":"bad","year":2023,"title":"Еж","poster":true},
        {"id":"miss","year":2024,"title":"Волк","poster":true},
        {"id":"f","year":2024,"title":"еж — в пути"},
        {"id":"r","year":2024,"title":"Еж","poster":true,"series":true},
        {"id":"a","year":2024,"title":"Еж","anime":true,"liberty":27},
        {"id":"b","year":2024,"title":"Ежик","anime":true,"liberty":27,"backdrop":true},
        {"id":"s","year":2024,"title":"Колючий ёж","anime":true}
    ]});
    assert_eq!(
        apply(r.clone()),
        json!({"indices":[1,5,7,0,8],"hasMore":true,"allOk":true})
    );
    r["page"] = json!(2);
    assert_eq!(apply(r)["allOk"], false);
}

#[test]
fn home_keeps_feed_order_and_preserves_partial_pages() {
    let mut r = json!({"op":"page","section":"home","page":1,"filter":{},
    "sources":[source("anime",1,true),source("movies",1,true),source("feedSeries",1,true),
        source("series",0,false),source("feedMovies",1,true)],
    "items":[
        {"id":"a","title":"Сезон","year":2020,"series":true},
        {"id":"m","title":"Фильм","year":2020},
        {"id":"s","title":"Фильм","year":2020,"series":true},
        {"id":"f","title":"Фильм","year":2020}
    ]});
    assert_eq!(
        apply(r.clone()),
        json!({"indices":[3,2,0],"allOk":false,"hasMore":true})
    );
    r["sources"][3]["ok"] = json!(true);
    r["filter"] = json!({"start":2021});
    assert_eq!(apply(r), json!({"indices":[],"allOk":true,"hasMore":false}));
}

#[test]
fn anime_dedupes_within_type_and_year_and_filters_after_merge() {
    let mut r = json!({"op":"page","section":"anime","page":1,
    "sources":[source("movies",1,true),source("series",3,true)],"filter":{},
    "items":[
        {"id":"m","title":"Лес","year":2020,"anime":true,"shiki":1},
        {"id":"s","title":"Лес","year":2020,"anime":true,"shiki":1,"series":true},
        {"id":"d","title":"Forest","year":2020,"anime":true,"shiki":1,"series":true,"rating":8},
        {"id":"n","title":"Лес","year":2022,"anime":true,"shiki":1,"series":true,"rating":9}
    ]});
    assert_eq!(apply(r.clone())["indices"], json!([1, 3, 0]));
    r["filter"] = json!({"rating":7});
    assert_eq!(apply(r)["indices"], json!([3]));
}

#[test]
fn feed_paginates_after_matching_and_deduplication() {
    let mut rows: Vec<_> = (0..11)
        .map(|id| {
            json!({"id":id.to_string(),"title":format!("Весна {id} в лесу"),
        "year":2024,"freshTicks":id})
        })
        .collect();
    rows.push(json!({"id":"ignored","year":2022,"title":"Весна в лесу"}));
    rows.push(json!({"id":"extra","year":2024,"title":"Весна 3 — в лесу","freshTicks":500}));
    let mut r =
        json!({"op":"feed","items":rows,"primary":12,"query":"ЛЕС весна","year":2024,"page":1});
    assert_eq!(
        apply(r.clone()),
        json!({"indices":[10,9,8,7,6,5,4,3,2,1],"hasMore":true,"extra":false})
    );
    r["page"] = json!(2);
    assert_eq!(apply(r)["indices"], json!([0]));
}

#[test]
fn filters_aliases_exclusions_and_stable_sorts() {
    let mut r = json!({"op":"filter","filter":{"include":["Короткометражка","Реалити"],
    "yes":["Южная Корея"],"no":["США"],"fresh":true,"end":2024,"rating":7,"sort":1},
    "items":[
        {"title":"Я","rating":7,"year":2024,"genres":["короткий метр"],"countries":["Корея Южная"]},
        {"title":"А","rating":8,"year":2024,"genres":["Реальное ТВ"],"countries":["южная корея"]},
        {"title":"Б","rating":8,"year":2024,"genres":["Реальное ТВ"],"countries":["южная корея","США"]},
        {"title":"В","rating":9,"year":2024,"genres":["Реалити"],"countries":["Южная Корея"],"watched":true},
        {"title":"Г","rating":9,"genres":["Реалити"],"countries":["Южная Корея"]}
    ]});
    assert_eq!(apply(r.clone())["indices"], json!([0, 1]));
    for sort in [2, 3] {
        r["filter"]["sort"] = json!(sort);
        assert_eq!(apply(r.clone())["indices"], json!([1, 0]));
    }
    r["filter"]["exclude"] = json!(["Реалити"]);
    assert_eq!(apply(r)["indices"], json!([0]));
}

#[test]
fn tv_late_preferred_row_replaces_a_slot_and_duplicates_do_not_consume_quota() {
    let mut rows = vec![
        json!({"id":"feed","title":"Ёж","year":2021}),
        json!({"id":"main","title":"Еж","year":2021}),
    ];
    rows.push(rows[0].clone());
    rows.extend((1..=8).map(|n| json!({"id":n.to_string()})));
    let r = json!({"op":"tvPage","items":rows,"existing":1,"primary":1,"last":false,"preferred":[],"seen":["feed"]});
    assert_eq!(
        apply(r),
        json!({"indices":[1,3,4,5,6,7,8,9],"consumed":8,"preferred":[0],"changed":true})
    );
}

#[test]
fn tv_filters_server_results_and_local_releases_differently() {
    let r = json!({"op":"filter","tv":true,"filter":{"ready":true,"include":["Драма"],"start":2020},
        "items":[{"year":2020,"serverFiltered":true,"available":true},
            {"year":2020,"available":true},{"year":2019,"serverFiltered":true,"available":true},
            {"year":2021,"genres":["Драма"],"available":true},{"year":2021,"genres":["Драма"]}]});
    assert_eq!(apply(r)["indices"], json!([0, 3]));
}

#[test]
fn malformed_source_ranges_and_unknown_operations_fail() {
    for r in [
        json!({"op":"tvPage","items":[],"existing":1}),
        json!({"op":"tvSearch","items":[],"primary":2,"query":"x"}),
        json!({"op":"page","items":[],"sources":[source("movies",1,true)],"section":"movies","page":1,"filter":{}}),
        json!({"op":"page","items":[],"sources":[source("zona",0,true),source("zona",0,true)],"section":"movies","page":1,"filter":{}}),
        json!({"op":"play"}),
    ] {
        assert!(dispatch(&r).is_err());
    }
}

#[test]
fn title_order_retains_platform_collation_and_input_order_on_ties() {
    let mut r = json!({"op":"filter","filter":{"sort":3},
        "items":[{"title":"Аватар"},{"title":"Ёлки"},{"title":"Я"},{"title":"аватар"}]});
    assert_eq!(apply(r.clone())["indices"], json!([1, 0, 3, 2]));
    r["tv"] = json!(true);
    assert_eq!(apply(r)["indices"], json!([0, 3, 2, 1]));
}

#[test]
fn common_title_keys_and_season_markers() {
    for label in [
        "Звезда (2 сезон)",
        "Звезда 2-й сезон",
        "Star Season 2",
        "Star 2nd Season",
    ] {
        assert_eq!(
            apply(json!({"op":"anime.season","title":label}))["season"],
            2
        );
    }
    let rows = json!([
        {"id":"1","title":"А Б","year":2024,"shiki":1},
        {"id":"2","title":"АБ","year":2024},
        {"id":"3","title":"А-Б","year":2024},
        {"id":"4","title":"Иное","year":2024,"shiki":1},
        {"id":"5","title":"А Б","year":2025},
        {"id":"6","title":"А Б","year":2024,"series":true},
        {"id":"7","title":"А Б"},{"id":"8","title":"А Б"}
    ]);
    assert_eq!(
        apply(json!({"op":"tvUnique","items":rows}))["indices"],
        json!([0, 1, 4, 5, 6, 7])
    );
}

#[test]
fn animego_supplements_existing_titles_without_replacing_saved_ids() {
    let result = apply(
        json!({"op":"page","section":"anime-series","page":1,"filter":{},
        "sources":[source("anime",1,true),source("animego",2,true)],"items":[
         {"id":"anime-63367","shiki":63367,"title":"Бирус","year":2026,"anime":true,"series":true},
         {"id":"anime-go-3894","title":"Бирус","year":2026,"anime":true,"series":true},
         {"id":"anime-go-2430","title":"Фрирен","year":2023,"anime":true,"series":true}]}),
    );
    assert_eq!(result["indices"], json!([0, 2]));
}
