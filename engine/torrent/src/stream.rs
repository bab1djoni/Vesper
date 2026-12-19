use crate::{protocol::send, Video};
use axum::{
    body::Body,
    http::{header, HeaderMap, Method, StatusCode},
    response::{IntoResponse, Response},
    routing::get,
    Router,
};
use reqwest::{Client, Url};
use serde_json::json;
use std::{io, ops::Range, time::Duration};
use tokio::{net::TcpListener, time::timeout};

#[derive(Clone)]
pub(crate) enum Source {
    Torrent(Video),
    Movie(Client, Url),
}

impl Source {
    pub fn movie(address: &str) -> Result<Self, &'static str> {
        let url = Url::parse(address).map_err(|_| "url")?;
        let digits = url
            .host_str()
            .and_then(|host| host.strip_prefix("vd")?.strip_suffix(".okcdn.ru"))
            .ok_or("url")?;
        if digits.is_empty()
            || !digits.bytes().all(|b| b.is_ascii_digit())
            || url.scheme() != "https"
            || url.port().is_some()
            || !url.username().is_empty()
            || url.password().is_some()
            || url.path() != "/"
            || url.fragment().is_some()
            || !address.starts_with(&format!("https://vd{digits}.okcdn.ru/?"))
            || !["id", "expires", "sig"]
                .iter()
                .all(|key| url.query_pairs().any(|(k, v)| k == *key && !v.is_empty()))
        {
            return Err("url");
        }
        let http = Client::builder()
            .no_proxy()
            .no_gzip()
            .redirect(reqwest::redirect::Policy::none())
            .read_timeout(Duration::from_secs(30))
            .build()
            .map_err(|_| "local")?;
        Ok(Source::Movie(http, url))
    }

    async fn response(self, method: Method, headers: HeaderMap) -> Response {
        let span = headers.get(header::RANGE);
        match self {
            Source::Torrent(video) => {
                let size = video.length;
                let range = match span {
                    None => 0..size,
                    Some(raw) => match raw.to_str().ok().and_then(|s| range(s, size)) {
                        Some(r) => r,
                        None => {
                            return (
                                StatusCode::RANGE_NOT_SATISFIABLE,
                                [(header::CONTENT_RANGE, format!("bytes */{size}"))],
                            )
                                .into_response()
                        }
                    },
                };
                let content = match video.extension {
                    ".mp4" | ".m4v" => "video/mp4",
                    ".mkv" => "video/x-matroska",
                    ".webm" => "video/webm",
                    ".avi" => "video/x-msvideo",
                    ".mov" => "video/quicktime",
                    ".m2ts" | ".ts" => "video/mp2t",
                    _ => "video/mpeg",
                };
                let mut reply = Response::builder()
                    .header(header::ACCEPT_RANGES, "bytes")
                    .header(header::CONTENT_TYPE, content)
                    .header(header::CONTENT_LENGTH, range.end - range.start);
                if span.is_some() {
                    reply = reply.status(StatusCode::PARTIAL_CONTENT).header(
                        header::CONTENT_RANGE,
                        format!("bytes {}-{}/{size}", range.start, range.end - 1),
                    );
                }
                let body = if method == Method::HEAD {
                    Body::empty()
                } else {
                    Body::from_stream(futures_util::stream::try_unfold(
                        (video, range),
                        |(video, mut r)| async move {
                            if r.is_empty() {
                                return Ok::<_, io::Error>(None);
                            }
                            let want = (r.end - r.start).min(128 << 10) as usize;
                            let bytes = timeout(Duration::from_secs(30), video.read(r.start, want))
                                .await??;
                            r.start += bytes.len() as u64;
                            Ok(Some((bytes, (video, r))))
                        },
                    ))
                };
                reply.body(body).unwrap()
            }
            Source::Movie(http, url) => {
                let mut request = http.request(method.clone(), url);
                if let Some(raw) = span {
                    request = request.header(header::RANGE, raw)
                }
                let Ok(media) = request.send().await else {
                    return StatusCode::BAD_GATEWAY.into_response();
                };
                if !matches!(media.status(), StatusCode::OK | StatusCode::PARTIAL_CONTENT)
                    || !media
                        .headers()
                        .get(header::CONTENT_TYPE)
                        .is_some_and(|v| v.as_bytes().starts_with(b"video/mp4"))
                {
                    return StatusCode::BAD_GATEWAY.into_response();
                }
                let mut reply = Response::builder().status(media.status());
                for name in [
                    header::CONTENT_TYPE,
                    header::CONTENT_RANGE,
                    header::CONTENT_LENGTH,
                    header::ACCEPT_RANGES,
                ] {
                    if let Some(value) = media.headers().get(&name) {
                        reply = reply.header(name, value)
                    }
                }
                reply
                    .body(if method == Method::HEAD {
                        Body::empty()
                    } else {
                        Body::from_stream(media.bytes_stream())
                    })
                    .unwrap()
            }
        }
    }
}

pub(crate) fn range(raw: &str, size: u64) -> Option<Range<u64>> {
    let (a, b) = raw.strip_prefix("bytes=")?.split_once('-')?;
    let (start, end) = if a.is_empty() {
        (size.saturating_sub(b.parse().ok()?), size)
    } else {
        (
            a.parse().ok()?,
            if b.is_empty() {
                size
            } else {
                b.parse::<u64>().ok()?.saturating_add(1).min(size)
            },
        )
    };
    (start < end).then_some(start..end)
}

pub(crate) async fn serve(source: Source) -> Result<(), &'static str> {
    let listener = TcpListener::bind("127.0.0.1:0")
        .await
        .map_err(|_| "local")?;
    let host = listener.local_addr().map_err(|_| "local")?.to_string();
    let mut nonce = [0u8; 24];
    getrandom::fill(&mut nonce).map_err(|_| "local")?;
    let ext = match &source {
        Source::Torrent(v) => v.extension,
        Source::Movie(..) => ".mp4",
    };
    let path = format!("/{}{ext}", data_encoding::HEXLOWER.encode(&nonce));
    send(json!({"url":format!("http://{host}{path}")}))?;
    let router = Router::new().route(
        &path,
        get(move |method: Method, headers: HeaderMap| async move {
            if !headers
                .get(header::HOST)
                .is_some_and(|h| h.as_bytes() == host.as_bytes())
            {
                return StatusCode::NOT_FOUND.into_response();
            }
            let mut reply = source.response(method, headers).await;
            reply
                .headers_mut()
                .insert(header::CACHE_CONTROL, "no-store".parse().unwrap());
            reply
        }),
    );
    axum::serve(listener, router).await.map_err(|_| "local")
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_fixed_video_can_be_relayed() {
        assert!(Source::movie("https://vd1.okcdn.ru/?id=1&expires=2&sig=3").is_ok());
        for url in [
            "https://vd1.okcdn.ru/",
            "https://vd1.okcdn.ru.evil.invalid/?id=1&expires=2&sig=3",
            "https://vd1.okcdn.ru/path?id=1&expires=2&sig=3",
            "http://vd1.okcdn.ru/?id=1&expires=2&sig=3",
        ] {
            assert!(Source::movie(url).is_err())
        }
    }
    #[test]
    fn range_edges() {
        assert_eq!(range("bytes=-400", 512), Some(112..512));
        assert_eq!(range("bytes=7-", 16), Some(7..16));
        assert_eq!(range("bytes=1-9", 3), Some(1..3));
        for raw in ["bytes=6-5", "bytes=0-1,4-5", "bytes=-0", "bytes=16-"] {
            assert_eq!(range(raw, 16), None)
        }
    }
}
