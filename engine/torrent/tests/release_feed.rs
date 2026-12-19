use serde_json::{json, Value};
use std::io::Write;
use std::process::{Command, Output, Stdio};

fn run(mode: &str, data: &[u8]) -> Output {
    let mut child = Command::new(env!("CARGO_BIN_EXE_vesper-engine"))
        .args(["release-feed", mode])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    child.stdin.take().unwrap().write_all(data).unwrap();
    child.wait_with_output().unwrap()
}

fn parse(mode: &str, rows: Vec<Value>) -> Vec<Value> {
    let input = serde_json::to_vec_pretty(&json!({"items": rows})).unwrap();
    let reply = run(mode, &input);
    assert!(reply.status.success());
    assert!(reply.stderr.is_empty());
    serde_json::from_slice(&reply.stdout).unwrap()
}

fn movie(id: u32) -> Value {
    json!({"id":id, "media_type":"movie", "release_date":"04.11.2014",
        "torrent":[{"name":"Интерстеллар","date":"18.04.2015","link":"private","magnet":"private"}]})
}

#[test]
fn metadata_only_and_distinct_media_ids() {
    let mut film = movie(42);
    film["vote_average"] = json!("8.4");
    film["genre_ids"] = json!([878, 18, -1, null]);
    film["countries"] = json!(["RU", "https://invalid", "GB"]);
    let mut tv = movie(42);
    tv["media_type"] = json!("tv");
    tv["vote_average"] = json!(20);
    tv["torrent"] =
        json!([null,{"name":" "},{"name":"  Мир&nbsp;&amp;\n  мы ","date":"2016-02-29"}]);
    let input = vec![Value::Null, json!({}), film.clone(), movie(42), tv];
    let both = parse("all", input.clone());
    assert_eq!(both.len(), 2);
    assert_eq!(both[0]["title"], "Мир & мы");
    assert_eq!(both[0]["rating"], 10.0);
    assert_eq!(
        both[1],
        json!({"id":42,"series":false,"year":2014,"rating":8.4,
        "title":"Интерстеллар","freshTicks":635649120000000000_i64,
        "genreIds":[878,18],"countries":["RU","GB"]})
    );
    assert_eq!(parse("movie", input.clone()), both[1..]);
    assert_eq!(parse("tv", input), both[..1]);
}

#[test]
fn invalid_first_row_does_not_hide_valid_release_or_expose_links() {
    let mut rows = vec![];
    for title in [
        "http://example.org",
        "MAGNET&#58;?xt=secret",
        "",
        &"🎬".repeat(91),
    ] {
        let mut bad = movie(4);
        bad["torrent"][0]["name"] = json!(title);
        rows.push(bad);
    }
    let mut no_year = movie(5);
    no_year["release_date"] = json!("");
    rows.extend([no_year, movie(0), movie(1_000_000_000), movie(4)]);
    assert_eq!(parse("all", rows), parse("all", vec![movie(4)]));
}

#[test]
fn large_feed_exceeds_command_pipe_limits_and_stops_at_3000_rows() {
    let rows = parse("movie", (1..=3001).map(movie).collect());
    assert_eq!(rows.len(), 3000);
    assert_eq!(rows[0]["id"], 1);
    assert_eq!(rows[2999]["id"], 3000);
}

#[test]
fn invalid_and_empty_feeds_are_different() {
    assert!(parse("all", vec![]).is_empty());
    for bytes in [
        b"{}".as_slice(),
        br#"{"items":{}}"#,
        br#"{"items":[null]}"#,
        br#"{"items":[]"#,
    ] {
        let result = run("movie", bytes);
        assert!(!result.status.success());
        assert!(result.stdout.is_empty() && result.stderr.is_empty());
    }
}

#[test]
fn accepts_full_size_document_but_rejects_one_more_byte() {
    let mut bytes = br#"{"items":[]}"#.to_vec();
    bytes.resize(4 << 20, b' ');
    let valid = run("all", &bytes);
    assert!(valid.status.success());
    assert_eq!(valid.stdout, b"[]");
    bytes.push(b' ');
    let oversized = run("all", &bytes);
    assert!(!oversized.status.success());
    assert!(oversized.stdout.is_empty());
}
