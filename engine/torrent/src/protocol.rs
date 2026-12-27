use crate::{
    catalog::{self, Query, Release},
    metadata::{self, Metadata},
    stream, Shared, Video, Window,
};
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::{
    io::{self, BufRead, Read, Write},
    sync::{atomic::Ordering::Relaxed, Arc},
    time::Duration,
};
use tokio::{
    sync::{mpsc, oneshot},
    time::timeout,
};

const BLOCK: usize = 128 << 10;
type Lines = mpsc::Receiver<String>;
type Reply<T = ()> = Result<T, &'static str>;

#[derive(Deserialize, Default)]
#[serde(default, rename_all = "camelCase")]
struct Command {
    op: String,
    origin: String,
    budget: u64,
    height: u32,
    query: Query,
    id: String,
    selection: Option<Release>,
    stream: bool,
    allow_file_choice: bool,
    release_bytes: usize,
}

fn line(input: &mut impl BufRead) -> Option<String> {
    let mut value = String::new();
    let n = input.take(65537).read_line(&mut value).ok()?;
    (n > 0 && n <= 65536).then_some(value)
}

pub(crate) fn send(value: impl Serialize) -> Reply {
    let mut data = serde_json::to_vec(&value).map_err(|_| "generic")?;
    if data.len() >= 256 << 10 {
        return Err("generic");
    }
    data.push(b'\n');
    let mut out = io::stdout().lock();
    out.write_all(&data)
        .and_then(|_| out.flush())
        .map_err(|_| "generic")
}

pub async fn run() {
    if let Err(code) = dispatch().await {
        let _ = send(json!({"error":code}));
    }
}

// An optional AniLiberty document follows the command. Keep the 64 KiB command limit.
fn release_document(cmd: &Command, input: impl Read) -> Reply<Option<serde_json::Value>> {
    if cmd.release_bytes == 0 {
        return Ok(None);
    }
    if cmd.release_bytes > 4 << 20
        || !matches!(cmd.op.as_str(), "search" | "aniliberty")
        || !cmd.query.anime
        || cmd.query.liberty <= 0
    {
        return Err("generic");
    }
    let mut data = vec![0; cmd.release_bytes];
    input
        .take(cmd.release_bytes as u64)
        .read_exact(&mut data)
        .map_err(|_| "generic")?;
    let value: serde_json::Value = serde_json::from_slice(&data).map_err(|_| "generic")?;
    if crate::aniliberty::number(&value["id"]) != cmd.query.liberty {
        return Err("generic");
    }
    Ok(Some(value))
}

async fn dispatch() -> Reply {
    let first = line(&mut io::stdin().lock()).ok_or("generic")?;
    let cmd: Command = serde_json::from_str(&first).map_err(|_| "generic")?;
    let release = release_document(&cmd, io::stdin().lock())?;
    match cmd.op.as_str() {
        "warm" => {
            crate::discovery::warm().await;
            return send(json!({"ok":true}));
        }
        "health" => return send(json!({"ok":true})),
        "provider" => return crate::providers::run(&first).await,
        "aniliberty" => {
            let streams = crate::aniliberty::streams(&cmd.query, release.as_ref())
                .await
                .map_err(|_| "network")?;
            return send(json!({"streams": streams}));
        }
        "search" => {
            let (results, sources) =
                catalog::search_with_release(&cmd.origin, &cmd.query, release.as_ref())
                    .await
                    .map_err(|_| "network")?;
            return send(json!({"results":results,"sources":sources}));
        }
        "play" | "probe" | "movie" | "rewind" | "save" => {}
        _ => return Err("generic"),
    }
    // A native reader can block on stdin without keeping the Tokio runtime
    // alive after a failed lookup. EOF cancels even a pending metadata read.
    let (writer, mut lines) = mpsc::channel(4);
    let (stop, closed) = oneshot::channel();
    std::thread::spawn(move || {
        let mut input = io::stdin().lock();
        while let Some(text) = line(&mut input) {
            if writer.blocking_send(text).is_err() {
                break;
            }
        }
        let _ = stop.send(());
    });
    tokio::select! {
        result=async {
            if matches!(cmd.op.as_str(), "rewind" | "save") {
                return crate::transfer::run(&cmd.op, &cmd.origin, cmd.budget, cmd.height, lines).await;
            }
            if cmd.op=="movie" {
                return stream::serve(stream::Source::movie(&cmd.origin)?).await;
            }
            if cmd.op == "probe" {
                let verified = matches!(
                    timeout(Duration::from_secs(9), probe(cmd, &mut lines)).await,
                    Ok(Ok(()))
                );
                return send(json!({"verified":verified}));
            }
            let video = open(&cmd, &mut lines).await?;
            if cmd.stream {
                let shared = video.shared.clone();
                tokio::select!{
                    result=stream::serve(stream::Source::Torrent(video))=>result,
                    _=async{while let Some(line)=lines.recv().await{if let Ok(ms)=line.trim().parse(){shared.duration(ms)}}}=>Ok(())
                }
            } else {
                if cmd.allow_file_choice {
                    send(json!({"length":video.length,"extension":video.extension}))?
                } else {
                    send(json!({"length":video.length}))?
                }
                serve_blocks(video,lines).await
            }
        }=>result,
        _=closed=>Ok(()),
    }
}

async fn release(cmd: &Command) -> Reply<Release> {
    if let Some(row) = &cmd.selection {
        if row.id == cmd.id
            && row.key.len() == 40
            && catalog::release_id(&row.key, &cmd.query) == row.id
        {
            return Ok(row.clone());
        }
    }
    // A check must only contact the exact swarm returned by this search.
    if cmd.op == "probe" {
        return Err("unavailable");
    }
    catalog::search(&cmd.origin, &cmd.query)
        .await
        .map_err(|_| "network")?
        .0
        .into_iter()
        .find(|r| r.id == cmd.id)
        .ok_or("unavailable")
}

// The file list and a handshake alone cannot prove playback is possible.
// The window releases the first byte only after validating its whole piece.
async fn probe(mut cmd: Command, lines: &mut Lines) -> Reply {
    if !cmd.query.valid() {
        return Err("unavailable");
    }
    cmd.allow_file_choice = false;
    let video = open(&cmd, lines).await?;
    match video.read(0, 1).await {
        Ok(data) if !data.is_empty() => Ok(()),
        _ => Err("unavailable"),
    }
}

async fn wait_metadata(shared: &Shared) -> Reply<&[u8]> {
    wait_for_info(shared, Duration::from_secs(1)).await
}

async fn wait_for_info(shared: &Shared, second: Duration) -> Reply<&[u8]> {
    let mut changed = shared.changed.subscribe();
    let ready = async {
        loop {
            if let Some(meta) = shared.metadata.get() {
                return Ok(meta.as_slice());
            }
            changed.changed().await.map_err(|_| "metadata")?;
        }
    };
    tokio::pin!(ready);
    // Allow time for both tracker transports and DHT. Only actual metadata
    // transfer should extend the wait beyond a stalled connection.
    if let Ok(result) = timeout(second * 12, &mut ready).await {
        return result;
    }
    if shared.attempts.load(Relaxed) == 0 {
        return Err("noPeers");
    }
    if let Ok(result) = timeout(second * 6, &mut ready).await {
        return result;
    }
    let mut previous = 0;
    // Keep the 47 s ceiling for a slow but progressing list. A single block
    // followed by silence must not buy the entire remaining 29 seconds.
    for seconds in [6, 6, 6, 6, 5] {
        let blocks = shared.metadata_blocks.load(Relaxed);
        if blocks == previous {
            return Err("metadata");
        }
        previous = blocks;
        if let Ok(result) = timeout(second * seconds, &mut ready).await {
            return result;
        }
    }
    Err("metadata")
}

async fn open(cmd: &Command, lines: &mut Lines) -> Reply<Video> {
    let row = release(cmd).await?;
    let hash = data_encoding::HEXLOWER
        .decode(row.key.to_ascii_lowercase().as_bytes())
        .map_err(|_| "unavailable")?;
    #[cfg(feature = "loopback-test")]
    let port = std::env::var("VESPER_LOOPBACK_PORT")
        .ok()
        .and_then(|s| s.parse().ok())
        .unwrap_or(0);
    #[cfg(not(feature = "loopback-test"))]
    let port = 0;
    let shared =
        Shared::start(hash.try_into().map_err(|_| "unavailable")?, port).ok_or("generic")?;
    let cached = shared.metadata.get().is_some();
    let raw = wait_metadata(&shared).await?;
    let meta = metadata::parse(raw).ok_or("metadata")?;
    if !cached && port == 0 {
        crate::swarm_cache::remember_info(raw);
    }
    let index = choose(cmd, &row, &meta, lines).await?;
    let extension = catalog::select::video_extension(&meta.paths[index]).ok_or("episode")?;
    let start = meta.sizes[..index].iter().sum::<i64>() as u64;
    // Keep probes to one piece. Do not fetch the container tail or prefetch
    // neighbouring video, even if the caller supplied a large cache budget.
    let length = if cmd.op == "probe" {
        1
    } else {
        meta.sizes[index] as u64
    };
    let mut window = Window::new(meta.size, meta.stride, meta.hashes).map_err(|_| "storage")?;
    window.start(start..start + length, cmd.budget);
    *shared.window.lock().unwrap() = Some(window);
    shared.wake();
    Ok(Video {
        shared,
        start,
        length,
        extension,
        reading: Arc::default(),
    })
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields, rename_all = "camelCase")]
struct Pick {
    file_index: usize,
}

#[derive(Serialize)]
struct Offered {
    index: usize,
    name: String,
    size: i64,
}

async fn choose(
    cmd: &Command,
    row: &Release,
    meta: &Metadata<'_>,
    lines: &mut Lines,
) -> Reply<usize> {
    let q = &cmd.query;
    if let Ok(index) = catalog::select(&meta.paths, &meta.sizes, q, row) {
        return Ok(index);
    }
    if !cmd.allow_file_choice || (q.season == 0 && !q.anime) {
        return Err("episode");
    }
    let files: Vec<_> = catalog::video_candidates(&meta.paths, &meta.sizes, q, row)
        .into_iter()
        .filter(|&i| meta.paths[i].chars().count() <= 512)
        .take(2049)
        .map(|index| Offered {
            index,
            name: meta.paths[index].replace('\\', "/"),
            size: meta.sizes[index],
        })
        .collect();
    if files.is_empty() || files.len() > 2048 {
        return Err("episode");
    }
    send(json!({"error":"episode","files":files})).map_err(|_| "episode")?;
    let selection = timeout(Duration::from_secs(180), lines.recv())
        .await
        .ok()
        .flatten()
        .ok_or("episode")?;
    let pick: Pick = serde_json::from_str(&selection).map_err(|_| "episode")?;
    files
        .iter()
        .find(|f| f.index == pick.file_index)
        .map(|f| f.index)
        .ok_or("episode")
}

fn request(line: &str) -> Option<(u64, usize)> {
    let mut parts = line.split_whitespace();
    let offset = parts.next()?.parse().ok()?;
    let len = parts.next()?.parse().ok()?;
    (parts.next().is_none() && (1..=BLOCK).contains(&len)).then_some((offset, len))
}

async fn serve_blocks(video: Video, mut lines: Lines) -> Reply {
    while let Some(line) = lines.recv().await {
        if let Some(ms) = line.strip_prefix('@').and_then(|s| s.trim().parse().ok()) {
            video.shared.duration(ms);
            continue;
        }
        let Some((offset, len)) = request(&line) else {
            break;
        };
        let data = timeout(Duration::from_secs(12), video.read(offset, len))
            .await
            .ok()
            .and_then(Result::ok);
        let count = data.as_ref().map_or(u32::MAX, |b| b.len() as u32);
        let mut out = io::stdout().lock();
        if out
            .write_all(&count.to_be_bytes())
            .and_then(|_| out.write_all(data.as_deref().unwrap_or_default()))
            .and_then(|_| out.flush())
            .is_err()
        {
            break;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn discovery_deadlines_distinguish_silence_from_a_slow_file_list() {
        let state = crate::peer::peer_state(0);
        let tick = Duration::from_millis(2);
        assert_eq!(wait_for_info(&state, tick).await, Err("noPeers"));
        state.attempts.store(10, Relaxed);
        assert_eq!(wait_for_info(&state, tick).await, Err("metadata"));
        state.metadata_blocks.store(1, Relaxed);
        let (res, ()) = tokio::join!(wait_for_info(&state, tick), async {
            tokio::time::sleep(tick * 20).await;
            state.metadata.set(vec![1, 2, 3]).unwrap();
            state.wake();
        });
        assert_eq!(res.unwrap(), &[1, 2, 3]);
    }

    #[tokio::test]
    async fn probe_never_repeats_a_search_for_a_stale_or_missing_selection() {
        let mut cmd = Command {
            op: "probe".into(),
            ..Command::default()
        };
        assert_eq!(release(&cmd).await, Err("unavailable"));
        cmd.selection = Some(Release {
            key: "a".repeat(40),
            ..Release::default()
        });
        assert_eq!(release(&cmd).await, Err("unavailable"));
    }

    #[test]
    fn only_a_single_integer_pick_is_allowed() {
        for value in [
            r#"{"fileIndex":1,"fileIndex":0}"#,
            r#"{"fileIndex":null}"#,
            r#"{"fileIndex":1.0}"#,
            r#"{"fileIndex":0,"x":1}"#,
            r#"{"fileIndex":-1}"#,
        ] {
            assert!(serde_json::from_str::<Pick>(value).is_err());
        }
    }
    #[test]
    fn offsets_can_exceed_four_gibibytes() {
        assert_eq!(request("4294967297 131072\n"), Some((4294967297, BLOCK)));
        for invalid in ["0 0", "-1 1", "0 131073", "1 2 3"] {
            assert!(request(invalid).is_none())
        }
    }
}

/// The reference torrent supplies only the expected bytes and info hash.
/// The session must fetch the metadata and the first piece from peers.
#[tokio::test]
#[ignore = "requires VESPER_TEST_TORRENT and a public swarm"]
async fn public_torrent() {
    use sha1::{Digest, Sha1};

    let file = std::fs::read(std::env::var_os("VESPER_TEST_TORRENT").unwrap()).unwrap();
    let info = metadata::public_info(&file)
        .unwrap()
        .expect("private torrent");
    let meta = metadata::parse(info).expect("v1 torrent");
    assert_eq!(meta.paths.len(), 1);
    assert!(meta.size >= meta.stride as u64);
    let shared = Shared::start(Sha1::digest(info).into(), 0).unwrap();
    assert_eq!(wait_metadata(&shared).await.unwrap(), info);
    *shared.window.lock().unwrap() =
        Some(Window::new(meta.size, meta.stride, meta.hashes).unwrap());
    shared.wake();
    let video = Video {
        shared,
        start: 0,
        length: meta.size,
        extension: "",
        reading: Arc::default(),
    };
    let mut digest = Sha1::new();
    timeout(Duration::from_secs(60), async {
        let mut offset = 0;
        while offset < meta.stride {
            let bytes = video
                .read(offset as u64, BLOCK.min(meta.stride - offset))
                .await
                .unwrap();
            assert!(!bytes.is_empty());
            offset += bytes.len();
            digest.update(bytes);
        }
    })
    .await
    .unwrap();
    assert_eq!(&digest.finalize()[..], &meta.hashes[..20]);
}

#[test]
fn release_frame_is_bounded_and_bound_to_the_requested_title() {
    let raw = br#"{"id":42}"#;
    let mut cmd = Command {
        op: "search".into(),
        query: Query {
            anime: true,
            liberty: 42,
            ..Default::default()
        },
        release_bytes: raw.len(),
        ..Default::default()
    };
    assert_eq!(release_document(&cmd, &raw[..]).unwrap().unwrap()["id"], 42);
    assert!(release_document(&cmd, &raw[1..]).is_err());
    cmd.query.liberty = 13;
    assert!(release_document(&cmd, &raw[..]).is_err());
    cmd.release_bytes = (4 << 20) + 1;
    assert!(release_document(&cmd, &raw[..]).is_err());
    cmd.release_bytes = 0;
    assert!(release_document(&cmd, &raw[..]).unwrap().is_none());
}
