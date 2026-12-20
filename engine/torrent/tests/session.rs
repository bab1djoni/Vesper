use serde_json::{json, Value};
use std::io::{BufRead, BufReader, Write};
use std::process::{Command, Stdio};

fn frame(out: &mut impl Write, id: u32, body: &[u8]) {
    out.write_all(&id.to_be_bytes()).unwrap();
    out.write_all(&(body.len() as u32).to_be_bytes()).unwrap();
    out.write_all(body).unwrap();
    out.flush().unwrap();
}

#[test]
fn session_recovers_from_bad_commands_and_ignores_late_fetches() {
    let dir = tempfile::tempdir().unwrap();
    let mut child = Command::new(env!("CARGO_BIN_EXE_vesper-engine"))
        .env("VESPER_CATALOG_CACHE", dir.path())
        .arg("session-v1")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    let mut input = child.stdin.take().unwrap();
    let mut lines = BufReader::new(child.stdout.take().unwrap()).lines();
    let mut read = || serde_json::from_str::<Value>(&lines.next().unwrap().unwrap()).unwrap();
    let end = json!({"end":true});
    for bad in [
        "{",
        r#"{"op":"invalid"}"#,
        r#"{"op":"gallery","release":"%%%"}"#,
    ] {
        frame(&mut input, 0, bad.as_bytes());
        assert!(read()["error"].is_string());
        assert_eq!(read(), end);
    }
    let cases: Vec<Value> = serde_json::from_str(include_str!("../../session-v1.json")).unwrap();
    for case in cases {
        frame(&mut input, 0, case["request"].to_string().as_bytes());
        assert_eq!(read(), case["reply"]);
        assert_eq!(read(), end);
    }
    // A cached episode guide must use the same URL on macOS and Windows.
    use sha2::{Digest, Sha256};
    let url = "https://w140.zona.plus/tvseries/test-1/season-2";
    let raw = dir.path().join("raw");
    std::fs::create_dir_all(&raw).unwrap();
    let time = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .as_millis() as u64;
    let doc = json!({"Url":url,"Saved":time,"Body":r#"<a href="/tvseries/test-1/season-2"><span class="entity-episode-link" data-episode="8">"#});
    std::fs::write(
        raw.join(format!("{:x}.json", Sha256::digest(url.as_bytes()))),
        doc.to_string(),
    )
    .unwrap();
    let guide = json!({"op":"guide","profile":"swift","transport":"client","film":{"id":"zona/tvseries/test-1","series":true},"season":2});
    frame(&mut input, 0, guide.to_string().as_bytes());
    assert_eq!(read()["numbers"], json!([8]));
    assert_eq!(read(), end);
    let mut last = 0;
    for body in ["first", "second"] {
        let command = json!({"op":"document","transport":"client","kind":"Api","url":format!("https://example.test/{body}")});
        frame(&mut input, 0, command.to_string().as_bytes());
        let id = read()["fetch"].as_u64().unwrap() as u32;
        assert!(id > last);
        if last > 0 {
            frame(&mut input, last, b"late");
        }
        let mut gzip = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
        gzip.write_all(body.as_bytes()).unwrap();
        frame(&mut input, id, &gzip.finish().unwrap());
        assert_eq!(read(), json!({"body":body,"stale":false}));
        assert_eq!(read(), end);
        last = id;
    }
    drop(input);
    assert!(child.wait().unwrap().success());
}
