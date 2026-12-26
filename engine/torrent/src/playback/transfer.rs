//! Session-scoped download and rewind I/O for vesper-engine. Closing stdin
//! cancels the future in protocol.rs. The engine never accepts a file path.
#[path = "transfer/cache.rs"]
mod cache;
#[path = "transfer/hls.rs"]
mod hls;
#[path = "transfer/media.rs"]
mod media;

use reqwest::{
    dns::{Addrs, Name, Resolve, Resolving},
    header, Client, Response, StatusCode, Url,
};
use std::{io, net::IpAddr, sync::Arc, time::Duration};
use tokio::time::timeout;

type Result<T> = std::result::Result<T, &'static str>;

// Resolve inside the connector. A second DNS lookup after validation could
// hand the transport a different address. IP literals skip DNS entirely.
pub(crate) struct PublicDns;
impl Resolve for PublicDns {
    fn resolve(&self, name: Name) -> Resolving {
        Box::pin(async move {
            let addresses: Vec<_> = tokio::net::lookup_host((name.as_str(), 443))
                .await?
                .collect();
            if addresses.is_empty() || addresses.iter().any(|a| !public(a.ip())) {
                return Err(io::Error::from(io::ErrorKind::PermissionDenied).into());
            }
            Ok(Box::new(addresses.into_iter()) as Addrs)
        })
    }
}

fn public(ip: IpAddr) -> bool {
    match ip.to_canonical() {
        IpAddr::V4(v) => !matches!(
            v.octets(),
            [0 | 10 | 127 | 224..=255, ..]
                | [100, 64..=127, ..]
                | [169, 254, ..]
                | [172, 16..=31, ..]
                | [192, 168, ..]
                | [192, 0, 0 | 2, _]
                | [192, 88, 99, _]
                | [198, 18 | 19, ..]
                | [198, 51, 100, _]
                | [203, 0, 113, _]
        ),
        IpAddr::V6(v) => {
            v.segments()[0] & 0xe000 == 0x2000
                && !matches!(v.segments(), [0x2001, 0 | 0xdb8, ..] | [0x2002, ..])
        }
    }
}

fn address(base: Option<&Url>, raw: &str) -> Result<Url> {
    if raw.is_empty() || raw.len() > 8192 || raw.bytes().any(|c| c <= 32 || c == 127 || c == b'\\')
    {
        return Err("url");
    }
    let url = Url::options()
        .base_url(base)
        .parse(raw)
        .map_err(|_| "url")?;
    let host_ok = match url.host() {
        Some(url::Host::Ipv4(v)) => public(v.into()),
        Some(url::Host::Ipv6(v)) => public(v.into()),
        Some(url::Host::Domain(host)) => {
            let name = host.trim_end_matches('.');
            name.contains('.')
                && ![
                    "localhost",
                    "local",
                    "internal",
                    "localdomain",
                    "lan",
                    "home",
                    "home.arpa",
                    "corp",
                    "intranet",
                    "private",
                    "test",
                    "invalid",
                    "example",
                    "onion",
                    "localtest.me",
                    "lvh.me",
                    "nip.io",
                    "sslip.io",
                    "xip.io",
                ]
                .iter()
                .any(|suffix| name == *suffix || name.ends_with(&format!(".{suffix}")))
        }
        None => false,
    };
    if !host_ok
        || url.as_str().len() > 8192
        || url.scheme() != "https"
        || url.port().is_some()
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
    {
        return Err("url");
    }
    Ok(url)
}

pub(crate) async fn run(
    op: &str,
    origin: &str,
    budget: u64,
    height: u32,
    updates: tokio::sync::mpsc::Receiver<String>,
) -> Result<()> {
    let source = address(None, origin)?;
    let path = percent_encoding::percent_decode_str(source.path())
        .decode_utf8()
        .map_err(|_| "url")?
        .to_ascii_lowercase();
    if origin.len() > 4096
        || path.contains("..")
        || path.contains(['\\', '\0'])
        || path.contains(".mpd")
        || [
            "license",
            "licence",
            "encrypted",
            "widevine",
            "playready",
            "fairplay",
        ]
        .iter()
        .any(|s| path.contains(s))
        || path
            .split('/')
            .any(|s| s.split(['.', '-', '_']).next() == Some("drm"))
    {
        return Err("url");
    }
    let playlist = source.path().to_ascii_lowercase().ends_with(".m3u8");
    let webm = path.ends_with(".webm")
        && source.host_str() == Some("upload.wikimedia.org")
        && source.path().starts_with("/wikipedia/commons/");
    let client = Client::builder()
        .no_proxy()
        .no_gzip()
        .redirect(reqwest::redirect::Policy::none())
        .https_only(true)
        .dns_resolver(Arc::new(PublicDns))
        .connect_timeout(Duration::from_secs(10))
        .user_agent(if op == "save" {
            "Vesper/2.5.10 Windows"
        } else {
            "Vesper/2.5.10"
        })
        .build()
        .map_err(|_| "local")?;
    match op {
        "save" if playlist => timeout(
            Duration::from_secs(21600),
            hls::save(client, source, height),
        )
        .await
        .map_err(|_| "network")?,
        "rewind"
            if playlist
                || webm
                || path.ends_with(".mp4")
                || crate::stream::Source::movie(origin).is_ok() =>
        {
            cache::serve(client, source, budget, playlist, webm, updates).await
        }
        _ => Err("url"),
    }
}

async fn get(
    client: &Client,
    mut url: Url,
    range: Option<(u64, u64)>,
    tag: Option<&header::HeaderValue>,
    seconds: u64,
) -> Result<Response> {
    for _ in 0..=5 {
        let mut req = client
            .get(url.clone())
            .timeout(Duration::from_secs(seconds));
        if let Some((start, end)) = range {
            req = req.header(header::RANGE, format!("bytes={start}-{end}"));
        }
        if let Some(etag) = tag {
            req = req.header(header::IF_MATCH, etag);
        }
        let response = req.send().await.map_err(|_| "network")?;
        if matches!(response.status().as_u16(), 301 | 302 | 303 | 307 | 308) {
            let location = response
                .headers()
                .get(header::LOCATION)
                .and_then(|v| v.to_str().ok())
                .ok_or("url")?;
            url = address(Some(&url), location)?;
            continue;
        }
        let expected = if range.is_some() {
            StatusCode::PARTIAL_CONTENT
        } else {
            StatusCode::OK
        };
        if response.status() != expected
            || response.headers().contains_key(header::CONTENT_ENCODING)
        {
            return Err("network");
        }
        return Ok(response);
    }
    Err("network")
}

async fn read(mut response: Response, limit: usize) -> Result<Vec<u8>> {
    if response.content_length().is_some_and(|n| n > limit as u64) {
        return Err("size");
    }
    let mut output = Vec::new();
    while let Some(bytes) = response.chunk().await.map_err(|_| "network")? {
        if bytes.len() > limit - output.len() {
            return Err("size");
        }
        output.extend_from_slice(&bytes);
    }
    if output.is_empty() {
        return Err("empty");
    }
    Ok(output)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn segments_and_redirects_must_stay_on_public_https() {
        let base = address(None, "https://cdn.example.org/path/master.m3u8").unwrap();
        assert_eq!(
            address(Some(&base), "../s.ts").unwrap().as_str(),
            "https://cdn.example.org/s.ts"
        );
        for bad in [
            "http://media.org/x",
            "//localhost/x",
            "//user@media.org/x",
            "//media.org:123/x",
            "//127.1/x",
            "//169.254.169.254/x",
            "//192.168.10.1/x",
            "//[::ffff:10.0.0.1]/x",
            "//[::1]/x",
            "//[fc00::2]/x",
            "//[2001:db8::1]/x",
            "//foo.local/x",
            "file:///tmp/x",
        ] {
            assert!(address(Some(&base), bad).is_err(), "{bad}");
        }
    }
}
