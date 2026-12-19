use super::{address, get, read, Client, Result, Url};
use crate::{
    cache_policy::{block, slot, MAX_CACHE},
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
    store: Store,
    length: u64,
    etag: Option<HeaderValue>,
}

fn check_range(value: &str, start: u64, end: u64, length: u64) -> Result<u64> {
    let (span, total) = value
        .strip_prefix("bytes ")
        .and_then(|v| v.split_once('/'))
        .ok_or("range")?;
    let total = total.parse::<u64>().map_err(|_| "range")?;
    if total <= start
        || length != 0 && length != total
        || span != format!("{start}-{}", end.min(total - 1))
    {
        return Err("range");
    }
    Ok(total)
}

impl Direct {
    async fn part(&mut self, offset: u64) -> Result<(u64, Vec<u8>)> {
        let (start, end) = block(offset, self.length);
        if let Some(data) = self.store.read(start) {
            return Ok((start, data));
        }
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
        let tag = response
            .headers()
            .get(header::ETAG)
            .filter(|v| v.as_bytes().starts_with(b"\""));
        if self.etag.is_some() && tag.is_some() && self.etag.as_ref() != tag {
            return Err("range");
        }
        if self.length == 0 {
            self.etag = tag.cloned()
        }
        self.length = total;
        let size = (end.min(total - 1) - start + 1) as usize;
        let bytes = read(response, size).await?;
        if bytes.len() != size {
            return Err("range");
        }
        self.store.write(start, &bytes);
        Ok((start, bytes))
    }
}

struct Playlist {
    manifest: Vec<u8>,
    urls: Vec<Url>,
    client: Client,
    store: Mutex<Store>,
}

fn rewrite(text: &str, origin: &Url) -> Result<(Vec<u8>, Vec<Url>)> {
    let mut list = String::new();
    let mut urls = Vec::new();
    let mut end = false;
    for (i, line) in text
        .trim_start_matches('\u{feff}')
        .lines()
        .map(str::trim)
        .enumerate()
    {
        if (i == 0 && line != "#EXTM3U")
            || line.starts_with("#EXT-X-KEY")
            || line.starts_with("#EXT-X-BYTERANGE")
            || line.starts_with("#EXT-X-STREAM-INF")
            || line.contains("URI=")
            || line.contains('\r')
        {
            return Err("playlist");
        }
        if line == "#EXT-X-ENDLIST" {
            end = true
        }
        if line.is_empty() || line.starts_with('#') {
            list.push_str(line);
        } else {
            if urls.len() >= 30000 {
                return Err("size");
            }
            list.push_str(&format!("{}.ts", urls.len()));
            urls.push(address(Some(origin), line)?);
        }
        list.push('\n');
    }
    if !end || urls.is_empty() {
        return Err("playlist");
    }
    Ok((list.into_bytes(), urls))
}

impl Playlist {
    async fn part(&self, path: &str) -> Result<(Vec<u8>, &'static str)> {
        if path == "video.m3u8" {
            return Ok((self.manifest.clone(), "application/vnd.apple.mpegurl"));
        }
        let index = path
            .strip_suffix(".ts")
            .and_then(|v| v.parse::<usize>().ok())
            .ok_or("url")?;
        let url = self.urls.get(index).ok_or("url")?;
        let key = index as u64;
        let mut store = self.store.lock().await;
        let bytes = match store.read(key) {
            Some(bytes) => bytes,
            None => {
                let bytes = read(
                    get(&self.client, url.clone(), None, None, 25).await?,
                    24 << 20,
                )
                .await?;
                store.write(key, &bytes);
                bytes
            }
        };
        Ok((bytes, "video/mp2t"))
    }
}

enum Stream {
    Playlist(Playlist),
    Direct(Arc<Mutex<Direct>>, u64, &'static str),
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
                manifest,
                urls,
                client,
                store: Mutex::new(store),
            }))
        } else {
            let mut direct = Direct {
                source,
                client,
                store,
                length: 0,
                etag: None,
            };
            direct.part(0).await?;
            let length = direct.length;
            Ok(Self::Direct(
                Arc::new(Mutex::new(direct)),
                length,
                if webm { "video/webm" } else { "video/mp4" },
            ))
        }
    }

    async fn response(&self, path: &str, method: Method, headers: &HeaderMap) -> Response {
        let (length, kind, data) = match self {
            Self::Playlist(hls) => match hls.part(path).await {
                Ok((bytes, kind)) => (bytes.len() as u64, kind, Some(bytes)),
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
                    let (start, mut bytes) = direct
                        .lock()
                        .await
                        .part(span.start)
                        .await
                        .map_err(io::Error::other)?;
                    bytes.truncate((span.end - start) as usize);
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

pub(super) async fn serve(
    client: Client,
    source: Url,
    budget: u64,
    playlist: bool,
    webm: bool,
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
    axum::serve(listener, router(stream, host, prefix))
        .await
        .map_err(|_| "local")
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
    async fn cached_file_range_crosses_blocks_without_network() {
        let first = 256 << 10;
        let mut store = Store::new(32 << 20).unwrap();
        store.write(0, &vec![1; first]);
        store.write(first as u64, &[2, 3, 4]);
        let length = first as u64 + 3;
        let direct = Direct {
            source: Url::parse("https://unused.invalid/").unwrap(),
            client: Client::new(),
            store,
            length,
            etag: None,
        };
        let stream = Stream::Direct(Arc::new(Mutex::new(direct)), length, "video/mp4");
        let mut headers = HeaderMap::new();
        headers.insert(header::RANGE, "bytes=262142-262145".parse().unwrap());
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
            manifest,
            urls,
            client: offline,
            store: Mutex::new(store),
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
