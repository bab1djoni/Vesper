#![cfg(feature = "loopback-test")]
// A real peer on loopback exercises the wire protocol, never the sound device.
use serde_json::{json, Value};
use sha1::{Digest, Sha1};
use std::{
    io::{self, BufRead, BufReader, Read, Write},
    net::{TcpListener, TcpStream},
    process::{Child, ChildStdout, Command, Stdio},
    thread,
    time::{Duration, Instant},
};
use vesper_torrent::catalog::{release_id, Query};

const PIECE: usize = 256 << 10;

fn data(i: usize) -> Vec<u8> {
    let mut result = vec![0; PIECE];
    for (n, b) in result.iter_mut().enumerate() {
        *b = (i * 17 + n * 7 + n / 231) as u8;
    }
    result
}

fn read_u32(stream: &mut impl Read) -> io::Result<u32> {
    let mut raw = [0; 4];
    stream.read_exact(&mut raw)?;
    Ok(u32::from_be_bytes(raw))
}

fn frame(stream: &mut TcpStream, payload: &[u8]) -> io::Result<()> {
    stream.write_all(&(payload.len() as u32).to_be_bytes())?;
    stream.write_all(payload)
}

fn seed(mut socket: TcpStream, info: Vec<u8>, count: usize) -> io::Result<()> {
    socket.set_nodelay(true)?;
    let mut handshake = [0; 68];
    socket.read_exact(&mut handshake)?;
    assert_eq!(handshake[28..48], Sha1::digest(&info)[..]);
    handshake[48..].fill(42);
    socket.write_all(&handshake)?;
    frame(
        &mut socket,
        format!(
            "\x14\0d1:md11:ut_metadatai1ee13:metadata_sizei{}ee",
            info.len()
        )
        .as_bytes(),
    )?;
    frame(
        &mut socket,
        &[&[5][..], &vec![255; count.div_ceil(8)]].concat(),
    )?;
    frame(&mut socket, &[1])?;
    let mut cached = None;
    loop {
        let n = read_u32(&mut socket)?;
        assert!(n < 65536);
        let mut msg = vec![0; n as usize];
        socket.read_exact(&mut msg)?;
        match msg.as_slice() {
            [20, 1, ..] => {
                assert!(info.len() <= 16384);
                frame(
                    &mut socket,
                    &[&b"\x14\x01d8:msg_typei1e5:piecei0ee"[..], &info].concat(),
                )?
            }
            [6, raw @ ..] => {
                let mut fields = raw;
                let id = read_u32(&mut fields)? as usize;
                let start = read_u32(&mut fields)? as usize;
                let len = read_u32(&mut fields)? as usize;
                let (i, bytes) = cached.get_or_insert_with(|| (id, data(id)));
                if *i != id {
                    *i = id;
                    *bytes = data(id);
                }
                frame(
                    &mut socket,
                    &[&[7][..], &raw[..8], &bytes[start..start + len]].concat(),
                )?
            }
            _ => {}
        }
    }
}

struct Engine {
    child: Child,
    out: BufReader<ChildStdout>,
}
impl Engine {
    fn start(pieces: usize, multiple: bool, stream: bool) -> Self {
        Self::launch(pieces, multiple, stream, "play", false)
    }

    fn launch(pieces: usize, multiple: bool, stream: bool, op: &str, corrupt: bool) -> Self {
        let mut hashes: Vec<_> = (0..pieces).flat_map(|i| Sha1::digest(data(i))).collect();
        if corrupt {
            hashes[0] ^= 1;
        }
        let layout = if multiple {
            let mut list = String::from("d5:filesl");
            for (file, size) in [
                ("S02E02.mkv", 7),
                ("S02E03.sample.mkv", 2),
                ("S02E03.720p.mkv", PIECE - 9),
                ("S02E03.1080p.mkv", (pieces - 1) * PIECE),
            ] {
                list.push_str(&format!("d6:lengthi{size}e4:pathl{}:{file}ee", file.len()))
            }
            list + "e4:name4:Show"
        } else {
            format!("d6:lengthi{}e4:name9:movie.mp4", pieces * PIECE)
        };
        let mut info =
            format!("{layout}12:piece lengthi{PIECE}e6:pieces{}:", hashes.len()).into_bytes();
        info.extend_from_slice(&hashes);
        info.push(b'e');
        let key = data_encoding::HEXLOWER.encode(&Sha1::digest(&info));
        let query = Query {
            title: "Show".into(),
            season: if multiple { 2 } else { 0 },
            episode: if multiple { 3 } else { 0 },
            ..Query::default()
        };
        let id = release_id(&key, &query);
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let mut child = Command::new(env!("CARGO_BIN_EXE_vesper-engine"))
            .env(
                "VESPER_LOOPBACK_PORT",
                listener.local_addr().unwrap().port().to_string(),
            )
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        thread::spawn(move || {
            let _ = seed(listener.accept().unwrap().0, info, pieces);
        });
        let out = BufReader::new(child.stdout.take().unwrap());
        let mut session = Self { child, out };
        session.line(&json!({"op":op,"id":id,"selection":{"id":id,"key":key},"query":query,"stream":stream,"allowFileChoice":multiple}).to_string());
        session
    }
    fn line(&mut self, line: &str) {
        writeln!(self.child.stdin.as_mut().unwrap(), "{line}").unwrap()
    }
    fn reply(&mut self) -> Value {
        let mut s = String::new();
        self.out.read_line(&mut s).unwrap();
        serde_json::from_str(&s).unwrap()
    }
    fn read(&mut self, start: usize, len: usize) -> Vec<u8> {
        self.line(&format!("{start} {len}"));
        let n = read_u32(&mut self.out).unwrap() as usize;
        assert!(n <= len);
        let mut bytes = vec![0; n];
        self.out.read_exact(&mut bytes).unwrap();
        bytes
    }
}
impl Drop for Engine {
    fn drop(&mut self) {
        self.child.stdin.take();
        let start = Instant::now();
        while self.child.try_wait().unwrap().is_none() {
            if start.elapsed() > Duration::from_secs(3) {
                self.child.kill().unwrap();
                let _ = self.child.wait();
                if !thread::panicking() {
                    panic!("engine did not exit on EOF")
                }
                break;
            }
            thread::sleep(Duration::from_millis(10))
        }
    }
}

#[test]
fn probe_verifies_first_piece_without_returning_a_stream() {
    let mut engine = Engine::launch(8, false, true, "probe", false);
    assert_eq!(engine.reply(), json!({"verified":true}));
}

#[test]
fn probe_skips_ambiguous_file_instead_of_waiting_for_a_pick() {
    let mut engine = Engine::launch(8, true, false, "probe", false);
    assert_eq!(engine.reply(), json!({"verified":false}));
}

#[test]
fn probe_rejects_bad_data_even_when_metadata_is_available() {
    let mut engine = Engine::launch(8, false, false, "probe", true);
    assert_eq!(engine.reply(), json!({"verified":false}));
}

#[test]
fn choose_version_then_seek() {
    let mut s = Engine::start(8, true, false);
    let list = s.reply();
    assert_eq!(list["error"], "episode");
    assert_eq!(list["files"].as_array().unwrap().len(), 2);
    assert_eq!(list["files"][1]["index"], 3);
    s.line(r#"{"fileIndex":3}"#);
    assert_eq!(s.reply(), json!({"length":7*PIECE,"extension":".mkv"}));
    for i in [0, 5, 3, 6, 0] {
        assert_eq!(s.read(i * PIECE + 27, 65536), data(i + 1)[27..65563]);
    }
    assert!(s.read(7 * PIECE, 8).is_empty());
    s.line(&format!("{} 1", 7 * PIECE + 1));
    assert_eq!(read_u32(&mut s.out).unwrap(), u32::MAX);
}

#[test]
fn unoffered_index_is_rejected() {
    let mut s = Engine::start(8, true, false);
    assert_eq!(s.reply()["error"], "episode");
    s.line(r#"{"fileIndex":0}"#);
    assert_eq!(s.reply(), json!({"error":"episode"}));
}

#[tokio::test]
async fn local_http_movie() {
    let mut engine = Engine::start(24, false, true);
    let url = engine.reply()["url"].as_str().unwrap().to_owned();
    let client = reqwest::Client::builder()
        .no_proxy()
        .timeout(Duration::from_secs(10))
        .build()
        .unwrap();
    let head = client.head(&url).send().await.unwrap();
    assert_eq!(head.headers()["content-length"], (24 * PIECE).to_string());
    for (span, expected) in [
        ("bytes=0-1".to_string(), data(0)[..2].to_vec()),
        ("bytes=-400".into(), data(23)[PIECE - 400..].to_vec()),
        (
            format!("bytes={}-{}", PIECE - 2, PIECE + 3),
            [&data(0)[PIECE - 2..], &data(1)[..4]].concat(),
        ),
    ] {
        let res = client.get(&url).header("Range", span).send().await.unwrap();
        assert_eq!(res.status(), 206);
        assert_eq!(res.bytes().await.unwrap(), expected);
    }
    assert_eq!(
        client
            .get(&url)
            .header("Range", "bytes=99999999-")
            .send()
            .await
            .unwrap()
            .status(),
        416
    );
    assert_eq!(
        client
            .get(&url)
            .header("Host", "invalid")
            .send()
            .await
            .unwrap()
            .status(),
        404
    );
}

#[test]
fn full_download_and_rewind() {
    for mib in [112, 144] {
        let count = mib * 4;
        let mut engine = Engine::start(count, false, false);
        assert_eq!(engine.reply(), json!({"length":count*PIECE}));
        for i in 0..count {
            let expected = data(i);
            for begin in [0, PIECE / 2] {
                assert_eq!(
                    engine.read(i * PIECE + begin, PIECE / 2),
                    expected[begin..begin + PIECE / 2]
                );
            }
        }
        assert_eq!(engine.read(0, 4096), data(0)[..4096]);
    }
}
