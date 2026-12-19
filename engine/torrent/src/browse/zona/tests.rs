use super::*;

const ITEM: &str = r#"<li class="results-item-wrap">
<meta itemprop="image" content="https://img2.zonapic.com/images/film_240/1/1234.jpg">
<a class="results-item" href="/tvseries/test">
<div class="results-item-title">Тест &amp; Я</div>
<span class="results-item-rating"><span>8,2</span></span>
<span class="results-item-year">2026</span></a></li>"#;

#[test]
fn desktop_listing_filters_artwork_and_pagination() {
    let bad_poster = ITEM
        .replace("zonapic.com", "zonapic.com.evil")
        .replace("/test", "/bad");
    let wrong_path = ITEM.replace("/tvseries/test", "/tvseries/test?foo");
    let html = format!(
        r#"<select name=genre><option value=genre-drama>драма</option>
       <option value=genre-../foo>bad</option></select>
       <ul>{ITEM}{ITEM}{bad_poster}{wrong_path}</ul>
       <a class=pagination href="?page=2"></a>"#
    );
    let list = handle("zona.list", &json!({"html":html,"page":1})).unwrap();
    assert_eq!(list["genres"], json!({"Драма":"genre-drama"}));
    assert_eq!(list["cards"].as_array().unwrap().len(), 1);
    let row = &list["cards"][0];
    assert_eq!(row["title"], "Тест & Я");
    assert_eq!(row["rating"], 8.2);
    assert_eq!(row["series"], true);
    assert_eq!(list["hasMore"], true);
    let end = handle("zona.list", &json!({"html":html,"page":2})).unwrap();
    assert_eq!(end["hasMore"], false);
}

#[test]
fn exact_binding_respects_type_year_and_ambiguity() {
    let mut request =
        json!({"html":ITEM,"year":2026,"exactTitle":"ТЕСТ я","series":true,"unique":true});
    assert_eq!(
        handle("zona.list", &request).unwrap()["cards"][0]["path"],
        "/tvseries/test"
    );
    for extra in [
        ITEM.replace("tvseries", "movies"),
        ITEM.replace("2026", "2025"),
        ITEM.to_string(),
    ] {
        request["html"] = json!(format!("{ITEM}{extra}"));
        assert_eq!(
            handle("zona.list", &request).unwrap()["cards"]
                .as_array()
                .unwrap()
                .len(),
            1
        );
    }
    request["html"] = json!(format!("{ITEM}{}", ITEM.replace("/test", "/second")));
    assert_eq!(handle("zona.list", &request).unwrap()["cards"], json!([]));
    request["unique"] = json!(false);
    assert_eq!(
        handle("zona.list", &request).unwrap()["cards"][0]["path"],
        "/tvseries/test"
    );
}

#[test]
fn tv_empty_search_is_not_a_failed_page() {
    let list = handle(
        "zona.list",
        &json!({"profile":"tv","html":"<div class=results-not-found></div>"}),
    )
    .unwrap();
    assert_eq!(list["cards"], json!([]));
    assert!(handle(
        "zona.list",
        &json!({"profile":"tv","html":"<h1>Ошибка</h1>"})
    )
    .is_err());
    let partial = ITEM.replace("https://img2.zonapic.com", "http://images.example.org");
    let list = handle("zona.list", &json!({"profile":"tv","html":partial})).unwrap();
    assert_eq!(list["cards"][0]["poster"], "");
}

#[test]
fn native_swift_uses_plain_anchors() {
    let html = ITEM
        .replace(" class=\"results-item\"", "")
        .replace("film_240/1/1234.jpg", "other.jpg");
    let list = handle("zona.list", &json!({"profile":"swift","html":html})).unwrap();
    assert_eq!(list["cards"][0]["ratingText"], "8,2");
    let html =
        r#"<a href="/tvseries/test/season-2"><span class="entity-episode-link" data-episode="8">"#;
    let detail = handle(
        "zona.detail",
        &json!({"profile":"swift","path":"/tvseries/test","html":html}),
    )
    .unwrap();
    assert_eq!(detail["seasons"], json!([2]));
    assert_eq!(detail["numbers"], json!([8]));
}

#[test]
fn metadata_combines_teasers_and_resolves_artwork() {
    let html = r#"<h1>Тест 18+</h1>
        <meta itemprop=duration content=PT1H30M>
        <meta itemprop=alternativeHeadline content=Test>
        <a href='/movies/filter/genre-drama'>драма</a>
        <dd class=js-countries>США, Россия</dd>
        <div class=entity-desc-description>Часть.</div>
        <div class=entity-desc-description>Часть. Текст.</div>
        <div class=entity-desc-description>Конец.</div>
        <video poster="https://img2.zonapic.com/images/backdrop_640/29/29603.jpg"></video>"#;
    let result = handle(
        "zona.detail",
        &json!({"html":html,"poster":"fallback","title":"old","rating":7.6}),
    )
    .unwrap();
    assert_eq!(result["title"], "Тест");
    assert_eq!(result["original"], "Test");
    assert_eq!(result["overview"], "Часть. Текст.\n\nКонец.");
    assert_eq!(result["poster"], "fallback");
    assert_eq!(result["rating"], 7.6);
    assert_eq!(result["minutes"], 90);
    assert_eq!(
        result["backdrop"],
        "https://img2.zonapic.com/images/backdrop_1280/29/29603.jpg"
    );
    assert_eq!(result["genres"], json!(["Драма"]));
    assert_eq!(result["countries"], json!(["США", "Россия"]));
}

#[test]
fn season_links_are_bound_to_this_show_and_selection() {
    let html = r#"<a class="entity-season is-selected" href="/tvseries/test/season-2">1</a>
        <a class="entity-season" href="/tvseries/test/season-1">2</a>
        <a class="entity-season" href="/tvseries/other/season-3">3</a>
        <a class="entity-season" href="https://evil.invalid/tvseries/test/season-4">4</a>
        <a class="entity-season" href="/tvseries/test/season-5?extra">5</a>
        <span class=entity-episode-link data-episode=9><span class=entity-episode-name>Имя</span></span>
        <span class=entity-episode-link data-episode=2></span>
        <span class=entity-episode-link data-episode=2></span>
        <span class=entity-episode-link data-episode=01></span>"#;
    let mut req = json!({"path":"/tvseries/test","season":2,"html":html});
    assert_eq!(
        handle("zona.seasons", &req).unwrap()["seasons"],
        json!([1, 2])
    );
    assert_eq!(
        handle("zona.episodes", &req).unwrap()["episodes"],
        json!([{"number":2,"title":"Серия 2"},{"number":9,"title":"Имя"}])
    );
    req["season"] = json!(1);
    assert!(handle("zona.episodes", &req).is_err());
    req["html"] = json!("<link itemprop=url href='/tvseries/test/season-2'>");
    assert!(handle("zona.episodes", &req).is_err());
}

#[test]
fn desktop_keeps_paragraphs_and_removes_links() {
    let html = "<div class=entity-desc-description>Часть 1<br>Часть 2<p>Больше информации <a href='https://example.org'>https://example.org</a></p>Текст</div>";
    let result = handle("zona.detail", &json!({"html":html})).unwrap();
    assert_eq!(
        result["overview"],
        "Часть 1\nЧасть 2 Больше информации\nТекст"
    );
}

#[test]
fn oversized_documents_and_ambiguous_truncation_are_rejected() {
    assert!(handle("zona.list", &json!({"html":" ".repeat((4 << 20) + 1)})).is_err());
    let html: String = (0..1001)
        .map(|id| ITEM.replace("/test", &format!("/test-{id}")))
        .collect();
    assert!(handle(
        "zona.list",
        &json!({"html":html,"year":2026,"exactTitle":"ТЕСТ я","series":true,"unique":true})
    )
    .is_err());
}
