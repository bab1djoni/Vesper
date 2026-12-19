use serde_json::{json, Value};
use std::io::Write;
use std::process::{Command, Output, Stdio};

fn browse(input: &[u8]) -> Output {
    let mut child = Command::new(env!("CARGO_BIN_EXE_vesper-engine"))
        .arg("browse")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    child.stdin.take().unwrap().write_all(input).unwrap();
    child.wait_with_output().unwrap()
}

#[test]
fn offline_protocol_and_large_batch() {
    let version = browse(br#"{"op":"version"}"#);
    assert!(version.status.success());
    assert_eq!(
        serde_json::from_slice::<Value>(&version.stdout).unwrap()["version"],
        "vesper-browse-v1"
    );
    let rows =
        vec![json!({"title":"Один и тот же заголовок", "year":2024}); 20_000];
    let request = json!({"op":"filter","items":rows,"filter":{"start":2020,"sort":1}});
    let reply = browse(&serde_json::to_vec(&request).unwrap());
    assert!(reply.status.success());
    let result: Value = serde_json::from_slice(&reply.stdout).unwrap();
    assert_eq!(result["indices"], json!((0..20_000).collect::<Vec<_>>()));
}

#[test]
fn malformed_overlong_and_unrelated_commands_yield_no_cards() {
    for data in [
        b"{".to_vec(),
        br#"{"op":"filter","items":null}"#.to_vec(),
        br#"{"op":"play"}"#.to_vec(),
        br#"{"op":"version"}{}"#.to_vec(),
        vec![b' '; (16 << 20) + 1],
    ] {
        let reply = browse(&data);
        assert!(!reply.status.success());
        assert!(reply.stdout.is_empty());
    }
}

#[test]
fn session_keeps_messages_separate_across_errors_and_large_replies() {
    use std::io::Read;
    let mut child = Command::new(env!("CARGO_BIN_EXE_vesper-engine"))
        .arg("catalog-v1")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    let mut input = child.stdin.take().unwrap();
    let mut output = child.stdout.take().unwrap();
    let mut call = |op, json: &[u8]| {
        input.write_all(&[op]).unwrap();
        input.write_all(&(json.len() as u32).to_be_bytes()).unwrap();
        input.write_all(json).unwrap();
        let mut size = [0; 4];
        output.read_exact(&mut size).unwrap();
        let mut reply = vec![0; u32::from_be_bytes(size) as usize];
        output.read_exact(&mut reply).unwrap();
        reply
    };
    let rows = vec![json!({"year":2024}); 20_000];
    let request = json!({"op":"filter","items":rows,"filter":{"start":2020}});
    let reply = call(b'B', &serde_json::to_vec_pretty(&request).unwrap());
    assert_eq!(
        serde_json::from_slice::<Value>(&reply).unwrap()["indices"],
        json!((0..20_000).collect::<Vec<_>>())
    );
    for mode in [b'M', b'T', b'A'] {
        assert_eq!(call(mode, br#"{"items":[]}"#), b"[]");
    }
    assert!(call(b'B', br#"{"op":"play"}"#).is_empty());
    assert!(call(b'A', b"{").is_empty());
    assert_eq!(
        call(b'B', br#"{"op":"version"}"#),
        br#"{"version":"vesper-browse-v1"}"#
    );
    drop(input);
    assert!(child.wait().unwrap().success());
}

#[test]
fn session_rejects_bad_headers_and_truncated_bodies() {
    for frame in [
        b"X".as_slice(),
        b"B\x00",
        b"B\x01\x00\x00\x01",
        b"T\x00\x40\x00\x01",
        b"B\x00\x00\x00\x04{}",
    ] {
        let mut child = Command::new(env!("CARGO_BIN_EXE_vesper-engine"))
            .arg("catalog-v1")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        child.stdin.take().unwrap().write_all(frame).unwrap();
        let reply = child.wait_with_output().unwrap();
        assert!(!reply.status.success());
        assert!(reply.stdout.is_empty());
    }
}
