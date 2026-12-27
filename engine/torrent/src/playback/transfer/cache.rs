use super::{address, get, read, Client, Result, Url};
use crate::{
    cache_policy::{block, check_range, same_entity, slot, AHEAD_MS, HISTORY_MS, MAX_CACHE},
    protocol::send,
    stream::range,
};
use axum::{
    body::Body,
    http::{header, HeaderMap, HeaderValue, Method, StatusCode, Uri},
    response::{IntoResponse, Response},
    routing::get as route_get,
    Router,
};
use serde_json::json;
use std::{
    collections::{HashMap, VecDeque},
    fs::File,
    io::{self, Read, Seek, SeekFrom, Write},
    sync::Arc,
    time::Duration,
};
use tokio::sync::{mpsc, watch};
use tokio::{net::TcpListener, sync::Mutex, time::timeout};

struct Store {
    file: File,
    capacity: u64,
    cursor: u64,
    order: VecDeque<u64>,
    records: HashMap<u64, (u64, usize)>,
}
impl Store {
    fn new(capacity: u64) -> Result<Self> {
        if !(32 << 20..=MAX_CACHE).contains(&capacity) {
            return Err("storage");
        }
        Ok(Self {
            file: tempfile::tempfile_in(".").map_err(|_| "storage")?,
            capacity,
            cursor: 0,
            order: VecDeque::new(),
            records: HashMap::new(),
        })
    }
    fn read(&mut self, key: u64) -> Option<Vec<u8>> {
        let &(start, size) = self.records.get(&key)?;
        let mut bytes = vec![0; size];
        self.file
            .seek(SeekFrom::Start(start % self.capacity))
            .ok()?;
        self.file.read_exact(&mut bytes).ok()?;
        Some(bytes)
    }
    fn write(&mut self, key: u64, bytes: &[u8]) {
        if self.records.contains_key(&key) {
            return;
        }
        let Some((start, before)) = slot(self.cursor, self.capacity, bytes.len() as u64) else {
            return;
        };
        while let Some(&key) = self.order.front() {
            if self.records[&key].0 >= before {
                break;
            }
            self.records.remove(&key);
            self.order.pop_front();
        }
        if self
            .file
            .seek(SeekFrom::Start(start % self.capacity))
            .is_ok()
            && self.file.write_all(bytes).is_ok()
        {
            self.records.insert(key, (start, bytes.len()));
            self.order.push_back(key);
            self.cursor = start + bytes.len() as u64;
        }
    }
}

struct Direct {
    source: Url,
    client: Client,
    store: Mutex<Store>,
    pending: Vec<Mutex<()>>,
    length: u64,
    etag: Option<HeaderValue>,
}

impl Direct {
    async fn part(&self, offset: u64) -> Result<(u64, Vec<u8>)> {
        let (start, end) = block(offset, self.length);
        if let Some(data) = self.store.lock().await.read(start) {
            return Ok((start, data));
        }
        // A slow speculative range must not block a seek into another part.
        let _fetch = self.pending[(start >> 16) as usize % self.pending.len()]
            .lock()
            .await;
        if let Some(data) = self.store.lock().await.read(start) {
            return Ok((start, data));
        }
        let (_, _, bytes) = self.fetch(start, end).await?;
        self.store.lock().await.write(start, &bytes);
        Ok((start, bytes))
    }
    async fn fetch(&self, start: u64, end: u64) -> Result<(u64, Option<HeaderValue>, Vec<u8>)> {
        let response = get(
            &self.client,
            self.source.clone(),
            Some((start, end)),
            self.etag.as_ref(),
            25,
        )
        .await?;
        let range = response
            .headers()
            .get(header::CONTENT_RANGE)
            .and_then(|v| v.to_str().ok())
            .ok_or("range")?;
        let total = check_range(range, start, end, self.length)?;
        let tag = response.headers().get(header::ETAG);
        if !same_entity(
            self.etag.as_ref().and_then(|v| v.to_str().ok()),
            tag.and_then(|v| v.to_str().ok()),
        ) {
            return Err("range");
        }
        let validator = tag.filter(|v| v.as_bytes().starts_with(b"\"")).cloned();
        let size = (end.min(total - 1) - start + 1) as usize;
        let bytes = read(response, size).await?;
        if bytes.len() != size {
            return Err("range");
        }
        Ok((total, validator, bytes))
    }
}

struct Playlist {
    manifest: Vec<u8>,
    ends: Vec<u64>,
    urls: Vec<Url>,
    client: Client,
    store: Arc<Mutex<Store>>,
    // Serialize a miss only with readers of the same segment.
    pending: Vec<Arc<Mutex<()>>>,
}

fn rewrite(text: &str, origin: &Url) -> Result<(Vec<u8>, Vec<Url>)> {
    let (manifest, refs) = crate::rewind::rewrite(text)?;
    let urls = refs
        .into_iter()
        .map(|line| address(Some(origin), line))
        .collect::<Result<Vec<_>>>()?;
    Ok((manifest.into_bytes(), urls))
}

enum Part {
    Complete(Vec<u8>, &'static str),
    Streaming(Body, u64),
}

impl Playlist {
    async fn part(&self, path: &str, stream: bool) -> Result<Part> {
        if path == "video.m3u8" {
            return Ok(Part::Complete(
                self.manifest.clone(),
                "application/vnd.apple.mpegurl",
            ));
        }
        let index = path
            .strip_suffix(".ts")
            .and_then(|v| v.parse::<usize>().ok())
            .ok_or("url")?;
        let url = self.urls.get(index).ok_or("url")?;
        let key = index as u64;
        let guard = self.pending[index].clone().lock_owned().await;
        if let Some(bytes) = self.store.lock().await.read(key) {
            return Ok(Part::Complete(bytes, "video/mp2t"));
        }
        let response = get(&self.client, url.clone(), None, None, 25).await?;
        const LIMIT: usize = 24 << 20;
        // A range, HEAD or background read still needs a complete, seekable segment.
        if let Some(length) = response.content_length().filter(|_| stream) {
            if !(1..=LIMIT as u64).contains(&length) {
                return Err("size");
            }
            let store = self.store.clone();
            let body = Body::from_stream(futures_util::stream::try_unfold(
                Some((response, guard, Vec::new())),
                move |state| {
                    let store = store.clone();
                    async move {
                        let Some((mut response, guard, mut data)) = state else {
                            return Ok::<_, io::Error>(None);
                        };
                        let bytes = response
                            .chunk()
                            .await
                            .map_err(io::Error::other)?
                            .ok_or_else(|| io::Error::from(io::ErrorKind::UnexpectedEof))?;
                        if bytes.len() > length as usize - data.len() {
                            return Err(io::Error::from(io::ErrorKind::InvalidData));
                        }
                        data.extend_from_slice(&bytes);
                        // The client may stop polling immediately after Content-Length.
                        // A cancelled or truncated response must never populate the cache.
                        if data.len() == length as usize {
                            store.lock().await.write(key, &data);
                            return Ok(Some((bytes, None)));
                        }
                        Ok(Some((bytes, Some((response, guard, data)))))
                    }
                },
            ));
            return Ok(Part::Streaming(body, length));
        }
        let bytes = read(response, LIMIT).await?;
        self.store.lock().await.write(key, &bytes);
        Ok(Part::Complete(bytes, "video/mp2t"))
    }
}

enum Stream {
    Playlist(Playlist),
    Direct(Arc<Direct>, u64, &'static str),
}

impl Stream {
    async fn open(
        client: Client,
        source: Url,
        budget: u64,
        playlist: bool,
        webm: bool,
    ) -> Result<Self> {
        let store = Store::new(budget)?;
        if playlist {
            let response = get(&client, source, None, None, 5).await?;
            let base = response.url().clone();
            let text = read(response, 2 << 20).await?;
            let (manifest, urls) =
                rewrite(std::str::from_utf8(&text).map_err(|_| "playlist")?, &base)?;
            Ok(Self::Playlist(Playlist {
                ends: segment_ends(&manifest, urls.len()),
                manifest,
                pending: urls.iter().map(|_| Arc::new(Mutex::new(()))).collect(),
                urls,
                client,
                store: Arc::new(Mutex::new(store)),
            }))
        } else {
            let mut direct = Direct {
                source,
                client,
                store: Mutex::new(store),
                pending: (0..67).map(|_| Mutex::new(())).collect(),
                length: 0,
                etag: None,
            };
            let (length, tag, probe) = direct.fetch(0, block(0, 0).1).await?;
            direct.length = length;
            direct.etag = tag;
            direct.store.get_mut().write(0, &probe);
            Ok(Self::Direct(
                Arc::new(direct),
                length,
                if webm { "video/webm" } else { "video/mp4" },
            ))
        }
    }

    async fn response(&self, path: &str, method: Method, headers: &HeaderMap) -> Response {
        let (length, kind, data) = match self {
            Self::Playlist(hls) => match hls
                .part(
                    path,
                    method == Method::GET && !headers.contains_key(header::RANGE),
                )
                .await
            {
                Ok(Part::Complete(bytes, kind)) => (bytes.len() as u64, kind, Some(bytes)),
                Ok(Part::Streaming(body, length)) => {
                    return Response::builder()
                        .header(header::CACHE_CONTROL, "no-store")
                        .header(header::ACCEPT_RANGES, "bytes")
                        .header(header::CONTENT_TYPE, "video/mp2t")
                        .header(header::CONTENT_LENGTH, length)
                        .body(body)
                        .unwrap()
                }
                Err("url") => return StatusCode::NOT_FOUND.into_response(),
                Err(_) => return StatusCode::BAD_GATEWAY.into_response(),
            },
            Self::Direct(_, length, kind) if path == "video" => (*length, *kind, None),
            _ => return StatusCode::NOT_FOUND.into_response(),
        };
        let mut reply = Response::builder()
            .header(header::CACHE_CONTROL, "no-store")
            .header(header::ACCEPT_RANGES, "bytes")
            .header(header::CONTENT_TYPE, kind);
        let span = if let Some(value) = headers.get(header::RANGE) {
            let Some(span) = value.to_str().ok().and_then(|s| range(s, length)) else {
                return (
                    StatusCode::RANGE_NOT_SATISFIABLE,
                    [(header::CONTENT_RANGE, format!("bytes */{length}"))],
                )
                    .into_response();
            };
            reply = reply.status(StatusCode::PARTIAL_CONTENT).header(
                header::CONTENT_RANGE,
                format!("bytes {}-{}/{length}", span.start, span.end - 1),
            );
            span
        } else {
            0..length
        };
        reply = reply.header(header::CONTENT_LENGTH, span.end - span.start);
        let body = if method == Method::HEAD {
            Body::empty()
        } else if let Some(mut bytes) = data {
            bytes.truncate(span.end as usize);
            Body::from(bytes.split_off(span.start as usize))
        } else if let Self::Direct(direct, ..) = self {
            Body::from_stream(futures_util::stream::try_unfold(
                (direct.clone(), span),
                |(direct, mut span)| async move {
                    if span.is_empty() {
                        return Ok::<_, io::Error>(None);
                    }
                    let (start, mut bytes) =
                        direct.part(span.start).await.map_err(io::Error::other)?;
                    bytes.truncate((span.end - start).min(bytes.len() as u64) as usize);
                    let body = bytes.split_off((span.start - start) as usize);
                    span.start += body.len() as u64;
                    Ok(Some((body, (direct, span))))
                },
            ))
        } else {
            unreachable!()
        };
        reply.body(body).unwrap()
    }
}

// Playback time, never bytes read by a demuxer probing the tail, drives lookahead.
#[derive(Clone, Copy, Default, serde::Deserialize)]
struct Clock {
    position: u64,
    duration: u64,
}
impl Clock {
    fn valid(self) -> bool {
        self.position <= self.duration && self.duration > 0 && self.duration <= 7 * 86400_000
    }
}
#[derive(Default)]
struct Coverage {
    end: u64,
    next: Option<u64>,
}

fn segment_ends(manifest: &[u8], count: usize) -> Vec<u64> {
    let mut time = 0.0;
    let mut ends = Vec::new();
    for line in String::from_utf8_lossy(manifest).lines() {
        if let Some(value) = line.strip_prefix("#EXTINF:") {
            let Ok(seconds) = value.split(',').next().unwrap_or("").trim().parse::<f64>() else {
                return vec![];
            };
            if !(0.001..=86400.).contains(&seconds) {
                return vec![];
            }
            time += seconds * 1000.;
            ends.push(time.round() as u64);
        }
    }
    if ends.len() == count {
        ends
    } else {
        vec![]
    }
}

fn scale(n: u64, from: u64, to: u64) -> u64 {
    (u128::from(n) * u128::from(to) / u128::from(from)) as u64
}
impl Stream {
    async fn coverage(&self, c: Clock) -> Coverage {
        if !c.valid() || c.position >= c.duration {
            return Coverage::default();
        }
        let (mut store, length, ends) = match self {
            Self::Playlist(p) if !p.ends.is_empty() => (p.store.lock().await, 0, p.ends.as_slice()),
            Self::Playlist(_) => return Coverage::default(),
            Self::Direct(d, len, _) => (d.store.lock().await, *len, &[][..]),
        };
        let key_at = |ms| {
            if length == 0 {
                ends.partition_point(|end| *end <= ms) as u64
            } else {
                block(scale(ms, c.duration, length), length).0
            }
        };
        let oldest = key_at(c.position.saturating_sub(HISTORY_MS));
        // Retire old entries while retaining the fixed ring file for reuse.
        if let Some(&first) = store.order.front() {
            if first < oldest {
                while store.order.front().is_some_and(|&key| key < oldest) {
                    let key = store.order.pop_front().unwrap();
                    store.records.remove(&key);
                }
            }
        }
        let mut key = key_at(c.position);
        let mut end = c.position;
        let mut size = 0u64;
        let target = c.duration.min(c.position + AHEAD_MS);
        while end < c.duration && (length != 0 || key < ends.len() as u64) {
            let Some(&(_, bytes)) = store.records.get(&key) else {
                // Leave room for history and the current frame. No chasing the
                // tail around the ring when a high bitrate exhausts the budget.
                let next = (end < target && size < store.capacity * 3 / 4).then_some(key);
                return Coverage { end, next };
            };
            size += bytes as u64;
            if length == 0 {
                end = ends[key as usize];
                key += 1;
            } else {
                key += bytes as u64;
                end = scale(key, length, c.duration);
                if key >= length {
                    break;
                }
            }
        }
        Coverage {
            end: end.min(c.duration),
            next: None,
        }
    }

    async fn prefetch(&self, mut rx: watch::Receiver<Clock>) {
        while rx.changed().await.is_ok() {
            let mut c = *rx.borrow_and_update();
            let Some(mut key) = self.coverage(c).await.next else {
                continue;
            };
            loop {
                let fetch = async {
                    match self {
                        Self::Direct(d, ..) => d.part(key).await.map(|_| ()),
                        Self::Playlist(p) => p.part(&format!("{key}.ts"), false).await.map(|_| ()),
                    }
                };
                let result = tokio::select! {
                    answer=fetch=>answer,
                    _=rx.wait_for(|clock| clock.position.abs_diff(c.position)>5000 || clock.duration!=c.duration)=>break,
                };
                if result.is_err() {
                    tokio::time::sleep(Duration::from_secs(2)).await;
                    break;
                }
                // Yield bandwidth to the foreground reader between requests.
                tokio::time::sleep(Duration::from_millis(100)).await;
                c = *rx.borrow_and_update();
                let Some(next) = self.coverage(c).await.next else {
                    break;
                };
                if next <= key {
                    break;
                }
                key = next;
            }
        }
    }
}

pub(super) async fn serve(
    client: Client,
    source: Url,
    budget: u64,
    playlist: bool,
    webm: bool,
    mut updates: mpsc::Receiver<String>,
) -> Result<()> {
    let stream = Arc::new(
        timeout(
            Duration::from_secs(5),
            Stream::open(client, source, budget, playlist, webm),
        )
        .await
        .map_err(|_| "network")??,
    );
    let listener = TcpListener::bind("127.0.0.1:0")
        .await
        .map_err(|_| "local")?;
    let host = listener.local_addr().map_err(|_| "local")?.to_string();
    let mut nonce = [0u8; 24];
    getrandom::fill(&mut nonce).map_err(|_| "local")?;
    let prefix = format!("/{}/", data_encoding::HEXLOWER.encode(&nonce));
    let name = if playlist { "video.m3u8" } else { "video" };
    send(json!({"url":format!("http://{host}{prefix}{name}")}))?;
    let (tx, rx) = watch::channel(Clock::default());
    let control = async {
        while let Some(line) = updates.recv().await {
            let clock: Clock = serde_json::from_str(&line).map_err(|_| "clock")?;
            if clock.valid() {
                tx.send_replace(clock);
            }
            let coverage = stream.coverage(clock).await;
            send(json!({"position":clock.position,"end":coverage.end}))?;
        }
        Ok(())
    };
    let serve = axum::serve(listener, router(stream.clone(), host, prefix));
    tokio::select! {
        result=async{serve.await}=>result.map_err(|_|"local"),
        result=control=>result,
        _=stream.prefetch(rx)=>Ok(())
    }
}

fn router(stream: Arc<Stream>, host: String, prefix: String) -> Router {
    Router::new().route(
        "/{*path}",
        route_get(
            move |method: Method, uri: Uri, headers: HeaderMap| async move {
                if !headers
                    .get(header::HOST)
                    .is_some_and(|h| h.as_bytes() == host.as_bytes())
                    || uri.query().is_some()
                {
                    return StatusCode::NOT_FOUND.into_response();
                }
                let Some(path) = uri.path().strip_prefix(&prefix) else {
                    return StatusCode::NOT_FOUND.into_response();
                };
                stream.response(path, method, &headers).await
            },
        ),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn short_probe_is_valid_but_changed_length_or_bad_ranges_are_not() {
        assert_eq!(check_range("bytes 0-23/24", 0, 999, 0), Ok(24));
        for raw in [
            "bytes 0-22/24",
            "bytes 0-23/25",
            "bytes 0-23/*",
            "bytes 1-23/24",
        ] {
            assert!(check_range(raw, 0, 999, 24).is_err());
        }
    }
    #[test]
    fn playlist_hides_expiring_addresses_and_requires_complete_clear_vod() {
        let base = Url::parse("https://cdn.example.org/path/master.m3u8").unwrap();
        let text = "#EXTM3U\n#EXTINF:5,\npart.ts?token=shortlived\n#EXT-X-ENDLIST";
        let (local, urls) = rewrite(text, &base).unwrap();
        assert_eq!(local, b"#EXTM3U\n#EXTINF:5,\n0.ts\n#EXT-X-ENDLIST\n");
        assert_eq!(urls[0].path(), "/path/part.ts");
        assert!(rewrite(text.trim_end_matches("#EXT-X-ENDLIST"), &base).is_err());
        assert!(rewrite(
            &text.replace("#EXTINF:5,", "#EXT-X-KEY:METHOD=AES-128"),
            &base
        )
        .is_err());
    }
    #[tokio::test]
    async fn preload_uses_contiguous_segments_and_retires_old_history() {
        let manifest = b"#EXTINF:4.125,\n0.ts\n#EXTINF:5.875,\n1.ts";
        assert_eq!(segment_ends(manifest, 2), [4125, 10000]);
        assert!(segment_ends(manifest, 3).is_empty());
        let mut store = Store::new(32 << 20).unwrap();
        for i in 0..=120 {
            if i != 29 {
                store.write(i, b"data");
            }
        }
        let stream = Stream::Playlist(Playlist {
            ends: (1..=180).map(|i| i * 10000).collect(),
            manifest: vec![],
            urls: vec![],
            client: Client::new(),
            pending: vec![],
            store: Arc::new(Mutex::new(store)),
        });
        let at = |position| Clock {
            position,
            duration: 1800000,
        };
        let gap = stream.coverage(at(0)).await;
        assert_eq!((gap.end, gap.next), (290000, Some(29)));
        assert_eq!(stream.coverage(at(300000)).await.next, None);
        assert_eq!(stream.coverage(at(1000000)).await.next, Some(121));
        let Stream::Playlist(p) = &stream else {
            unreachable!()
        };
        assert!(p.store.lock().await.read(9).is_none());
        assert_eq!(p.store.lock().await.read(10).unwrap(), b"data");
        assert_eq!(stream.coverage(at(50000)).await.next, Some(5));
        assert_eq!(stream.coverage(at(1800000)).await.next, None);
    }

    #[tokio::test]
    async fn cached_file_range_crosses_blocks_without_network() {
        let first = 64 << 10;
        let mut store = Store::new(32 << 20).unwrap();
        store.write(0, &vec![1; first]);
        store.write(first as u64, &[2, 3, 4]);
        let length = first as u64 + 3;
        let direct = Direct {
            source: Url::parse("https://unused.invalid/").unwrap(),
            client: Client::new(),
            store: Mutex::new(store),
            pending: vec![Mutex::new(())],
            length,
            etag: None,
        };
        let stream = Stream::Direct(Arc::new(direct), length, "video/mp4");
        assert_eq!(
            stream
                .coverage(Clock {
                    position: 0,
                    duration: 10000
                })
                .await
                .end,
            10000
        );
        let mut headers = HeaderMap::new();
        headers.insert(header::RANGE, "bytes=65534-65537".parse().unwrap());
        let reply = stream.response("video", Method::GET, &headers).await;
        assert_eq!(reply.status(), StatusCode::PARTIAL_CONTENT);
        assert_eq!(
            axum::body::to_bytes(reply.into_body(), 4)
                .await
                .unwrap()
                .as_ref(),
            [1, 1, 2, 3]
        );
    }
    #[cfg(feature = "loopback-test")]
    #[tokio::test]
    async fn hls_first_chunk_precedes_tail_and_cancelled_reads_are_not_cached() {
        use futures_util::{stream, StreamExt};
        use std::sync::atomic::{AtomicUsize, Ordering};
        let tail = Arc::new(tokio::sync::Notify::new());
        let requests = Arc::new(AtomicUsize::new(0));
        let local = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = Url::parse(&format!("http://{}/seg", local.local_addr().unwrap())).unwrap();
        let endpoint = {
            let tail = tail.clone();
            let requests = requests.clone();
            move || async move {
                requests.fetch_add(1, Ordering::SeqCst);
                let body = stream::once(async { Ok::<_, io::Error>("abc") }).chain(stream::once(
                    async move {
                        tail.notified().await;
                        Ok("def")
                    },
                ));
                Response::builder()
                    .header(header::CONTENT_LENGTH, 6)
                    .body(Body::from_stream(body))
                    .unwrap()
            }
        };
        let routes = Router::new().route("/seg", route_get(endpoint));
        let server = tokio::spawn(async move { axum::serve(local, routes).await.unwrap() });
        let store = Arc::new(Mutex::new(Store::new(32 << 20).unwrap()));
        let stream = Stream::Playlist(Playlist {
            manifest: vec![],
            ends: vec![5000],
            urls: vec![url],
            pending: vec![Arc::new(Mutex::new(()))],
            client: Client::builder()
                .no_proxy()
                .timeout(Duration::from_secs(3))
                .build()
                .unwrap(),
            store: store.clone(),
        });
        let headers = HeaderMap::new();
        timeout(Duration::from_secs(5), async {
            for cancel in [true, false] {
                let response = stream.response("0.ts", Method::GET, &headers).await;
                assert_eq!(response.headers()[header::CONTENT_LENGTH], "6");
                let mut chunks = response.into_body().into_data_stream();
                assert_eq!(chunks.next().await.unwrap().unwrap().as_ref(), b"abc");
                assert!(store.lock().await.read(0).is_none());
                if cancel {
                    drop(chunks);
                    continue;
                }
                let mut range = HeaderMap::new();
                range.insert(header::RANGE, "bytes=2-4".parse().unwrap());
                let reader = stream.response("0.ts", Method::GET, &range);
                tokio::pin!(reader);
                assert!(futures_util::poll!(&mut reader).is_pending());
                tail.notify_one();
                assert_eq!(chunks.next().await.unwrap().unwrap().as_ref(), b"def");
                let response = reader.await;
                assert_eq!(response.status(), StatusCode::PARTIAL_CONTENT);
                assert_eq!(
                    axum::body::to_bytes(response.into_body(), 3)
                        .await
                        .unwrap()
                        .as_ref(),
                    b"cde"
                );
            }
        })
        .await
        .unwrap();
        assert_eq!(requests.load(Ordering::SeqCst), 2);
        assert_eq!(store.lock().await.read(0).unwrap(), b"abcdef");
        server.abort();
    }

    #[cfg(feature = "loopback-test")]
    #[tokio::test]
    async fn cached_hls_is_private_and_seekable_over_loopback_http() {
        let local = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let host = local.local_addr().unwrap().to_string();
        let url = format!("http://{host}/unique/video.m3u8");
        let text = "#EXTM3U\n#EXTINF:5,\npart.ts?token=shortlived\n#EXT-X-ENDLIST";
        let base = Url::parse("https://cdn.example.org/path/master.m3u8").unwrap();
        let (manifest, urls) = rewrite(text, &base).unwrap();
        let mut store = Store::new(32 << 20).unwrap();
        store.write(0, b"cached video");
        let offline = Client::builder()
            .no_proxy()
            .resolve("cdn.example.org", "127.0.0.1:1".parse().unwrap())
            .build()
            .unwrap();
        let stream = Stream::Playlist(Playlist {
            ends: vec![5000],
            manifest,
            pending: urls.iter().map(|_| Arc::new(Mutex::new(()))).collect(),
            urls,
            client: offline,
            store: Arc::new(Mutex::new(store)),
        });
        let routes = router(Arc::new(stream), host, "/unique/".to_owned());
        let server = tokio::spawn(async move { axum::serve(local, routes).await.unwrap() });
        let http = Client::builder()
            .no_proxy()
            .timeout(Duration::from_secs(3))
            .build()
            .unwrap();
        let playlist = http.get(&url).send().await.unwrap().text().await.unwrap();
        assert!(playlist.contains("0.ts") && !playlist.contains("shortlived"));
        let part = url.replace("video.m3u8", "0.ts");
        let head = http.head(&part).send().await.unwrap();
        assert_eq!(head.headers()[header::CONTENT_LENGTH], "12");
        let response = http
            .get(&part)
            .header(header::RANGE, "bytes=3-5")
            .send()
            .await
            .unwrap();
        assert_eq!(response.status(), StatusCode::PARTIAL_CONTENT);
        assert_eq!(response.headers()[header::CONTENT_RANGE], "bytes 3-5/12");
        assert_eq!(response.bytes().await.unwrap().as_ref(), b"hed");
        assert_eq!(
            http.get(&part)
                .send()
                .await
                .unwrap()
                .bytes()
                .await
                .unwrap()
                .as_ref(),
            b"cached video"
        );
        assert_eq!(
            http.get(&part)
                .header(header::RANGE, "bytes=14-")
                .send()
                .await
                .unwrap()
                .status(),
            StatusCode::RANGE_NOT_SATISFIABLE
        );
        assert_eq!(
            http.get(&part)
                .header(header::HOST, "wrong.invalid")
                .send()
                .await
                .unwrap()
                .status(),
            StatusCode::NOT_FOUND
        );
        assert_eq!(
            http.get(part.replace("unique", "wrong"))
                .send()
                .await
                .unwrap()
                .status(),
            StatusCode::NOT_FOUND
        );
        server.abort();
    }
}
