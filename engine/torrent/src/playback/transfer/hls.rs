//! Clear VOD only. Preserve muxed video + audio, never fetch keys or concatenate
//! live streams. The native remuxer handles TS in the private job directory.
use super::{address, get, media, read, Client, Result, Url};
use crate::{
    cache_policy::{variant_order, Variant},
    protocol::send,
};
use serde_json::json;
use std::{collections::BTreeMap, io::Write, path::Path, time::Instant};

type Attributes<'a> = BTreeMap<&'a str, &'a str>;

fn attributes(mut text: &str) -> Result<Attributes<'_>> {
    let mut attrs = BTreeMap::new();
    while !text.is_empty() {
        let (key, rest) = text.split_once('=').ok_or("attributes")?;
        let key = key.trim();
        let rest = rest.trim_start();
        if key.is_empty()
            || !key
                .bytes()
                .all(|c| c.is_ascii_uppercase() || c.is_ascii_digit() || matches!(c, b'-' | b'_'))
        {
            return Err("attributes");
        }
        let (value, next) = if let Some(quoted) = rest.strip_prefix('"') {
            let (value, end) = quoted.split_once('"').ok_or("attributes")?;
            let end = end.trim_start();
            (
                value,
                if end.is_empty() {
                    ""
                } else {
                    end.strip_prefix(',').ok_or("attributes")?
                },
            )
        } else {
            let (value, next) = rest.split_once(',').unwrap_or((rest, ""));
            (value.trim(), next)
        };
        if attrs.insert(key, value).is_some() {
            return Err("attributes");
        }
        text = next.trim_start();
    }
    Ok(attrs)
}

fn variant(attrs: Attributes<'_>) -> Result<Variant> {
    let bandwidth = attrs
        .get("BANDWIDTH")
        .and_then(|v| v.parse::<u64>().ok())
        .filter(|&v| v > 0)
        .ok_or("playlist")?;
    let (width, height) = if let Some(res) = attrs.get("RESOLUTION") {
        let (w, h) = res.split_once(['x', 'X']).ok_or("playlist")?;
        let dim = |s: &str| {
            s.parse::<u32>()
                .ok()
                .filter(|v| (1..=32768).contains(v))
                .ok_or("playlist")
        };
        (dim(w)?, dim(h)?)
    } else {
        (0, 0)
    };
    let muxed = ["AUDIO", "VIDEO", "SUBTITLES", "CLOSED-CAPTIONS"]
        .iter()
        .all(|key| {
            attrs
                .get(key)
                .is_none_or(|value| value.is_empty() || value.eq_ignore_ascii_case("NONE"))
        });
    let mut video = false;
    let codecs = attrs
        .get("CODECS")
        .filter(|v| !v.is_empty())
        .is_none_or(|value| {
            value
                .to_ascii_lowercase()
                .split(',')
                .map(str::trim)
                .all(|codec| {
                    if matches!(
                        codec.split('.').next(),
                        Some("avc1" | "avc3" | "hvc1" | "hev1")
                    ) {
                        video = true;
                        true
                    } else {
                        codec.strip_prefix("mp4a.40.").is_some_and(|id| {
                            !id.is_empty() && id.bytes().all(|c| c.is_ascii_digit())
                        })
                    }
                })
                && video
        });
    Ok(Variant {
        width,
        height,
        bandwidth,
        compatible: muxed && codecs,
    })
}

enum Playlist {
    Master(Vec<Url>),
    Vod {
        init: Option<Url>,
        segments: Vec<Url>,
    },
}

fn parse(text: &str, origin: &Url) -> Result<Playlist> {
    let mut lines = text
        .trim_start_matches('\u{feff}')
        .lines()
        .map(str::trim)
        .filter(|s| !s.is_empty());
    if lines.next() != Some("#EXTM3U") {
        return Err("playlist");
    }
    let mut target = false;
    let mut end = false;
    let mut init = None;
    let mut urls = Vec::new();
    let mut variants = Vec::new();
    let mut pending = false;
    let mut master = false;
    for line in lines {
        if line.len() > 4096 || line.chars().any(|c| c.is_control() && c != '\t') {
            return Err("playlist");
        }
        if !line.starts_with('#') {
            if !pending || end || urls.len() >= 4096 {
                return Err("playlist");
            }
            urls.push(address(Some(origin), line)?);
            pending = false;
            continue;
        }
        let (tag, data) = line.split_once(':').unwrap_or((line, ""));
        match tag {
            "#EXT-X-STREAM-INF"
                if !pending
                    && !target
                    && init.is_none()
                    && !end
                    && variants.len() == urls.len()
                    && variants.len() < 64 =>
            {
                variants.push(variant(attributes(data)?)?);
                master = true;
                pending = true;
            }
            "#EXTINF" if !master && !pending && !end => {
                let duration = data
                    .split(',')
                    .next()
                    .unwrap_or("")
                    .trim()
                    .parse::<f64>()
                    .map_err(|_| "playlist")?;
                if !(duration > 0.0 && duration <= 604800.0) {
                    return Err("playlist");
                }
                pending = true;
            }
            "#EXT-X-TARGETDURATION" if !master && data.parse::<u64>().is_ok_and(|s| s > 0) => {
                target = true
            }
            "#EXT-X-ENDLIST" if !master && !pending && data.is_empty() => end = true,
            "#EXT-X-KEY" | "#EXT-X-SESSION-KEY"
                if attributes(data)?.get("METHOD") == Some(&"NONE") => {}
            "#EXT-X-MAP" if !master && urls.is_empty() => {
                let map = attributes(data)?;
                let url = address(Some(origin), map.get("URI").ok_or("playlist")?)?;
                if map.contains_key("BYTERANGE")
                    || init.as_ref().is_some_and(|previous| previous != &url)
                {
                    return Err("unsupported");
                }
                init = Some(url);
            }
            "#EXT-X-PLAYLIST-TYPE" if data == "VOD" => {}
            "#EXT-X-MEDIA-SEQUENCE" if data.parse::<u64>().is_ok() => {}
            "#EXT-X-VERSION" if data.parse::<u64>().is_ok_and(|n| n > 0) => {}
            "#EXT-X-MEDIA" | "#EXT-X-I-FRAME-STREAM-INF"
                if !target && !pending && variants.len() == urls.len() =>
            {
                attributes(data)?;
                master = true;
            }
            "#EXT-X-INDEPENDENT-SEGMENTS"
            | "#EXT-X-START"
            | "#EXT-X-SESSION-DATA"
            | "#EXT-X-DISCONTINUITY"
            | "#EXT-X-DISCONTINUITY-SEQUENCE"
            | "#EXT-X-PROGRAM-DATE-TIME"
            | "#EXT-X-DATERANGE"
            | "#EXT-X-BITRATE"
            | "#EXT-X-ALLOW-CACHE" => {}
            _ if !tag.starts_with("#EXT") => {}
            _ => return Err("unsupported"),
        }
    }
    if pending || urls.is_empty() {
        return Err("playlist");
    }
    if master {
        Ok(Playlist::Master(
            variant_order(&variants, 0)
                .into_iter()
                .map(|i| urls[i].clone())
                .collect(),
        ))
    } else if target && end {
        Ok(Playlist::Vod {
            init,
            segments: urls,
        })
    } else {
        Err("unsupported")
    }
}

// Keep the playlist and segment pipeline testable without a live provider.
trait Fetch {
    async fn fetch(&self, url: Url, seconds: u64) -> Result<reqwest::Response>;
}
impl Fetch for Client {
    async fn fetch(&self, url: Url, seconds: u64) -> Result<reqwest::Response> {
        get(self, url, None, None, seconds).await
    }
}

async fn playlist(client: &impl Fetch, url: Url) -> Result<Playlist> {
    let response = client.fetch(url, 12).await?;
    let base = response.url().clone();
    let bytes = read(response, 1 << 20).await?;
    parse(std::str::from_utf8(&bytes).map_err(|_| "playlist")?, &base)
}

async fn resolve(client: &impl Fetch, source: Url) -> Result<(Option<Url>, Vec<Url>)> {
    match playlist(client, source).await? {
        Playlist::Vod { init, segments } => Ok((init, segments)),
        Playlist::Master(variants) => {
            for url in variants {
                match playlist(client, url).await {
                    Ok(Playlist::Vod { init, segments }) => return Ok((init, segments)),
                    Ok(Playlist::Master(_)) | Err("unsupported") => continue,
                    Err(error) => return Err(error),
                }
            }
            Err("unsupported")
        }
    }
}

// HLS-only limit from SegmentedVideo.MaxTotalMediaBytes. Direct transfers
// retain their separate 64 GiB ceiling.
const LIMIT: u64 = 16 << 30;

struct Output {
    file: tempfile::NamedTempFile,
    bytes: u64,
    tick: Instant,
}

impl Output {
    fn append(&mut self, chunk: &[u8]) -> Result<()> {
        self.bytes += chunk.len() as u64;
        if self.bytes > LIMIT {
            return Err("size");
        }
        self.file.write_all(chunk).map_err(|_| "storage")?;
        if self.tick.elapsed().as_millis() >= 300 {
            send(json!({"bytes":self.bytes}))?;
            self.tick = Instant::now();
        }
        Ok(())
    }
}

pub(super) async fn save(client: Client, source: Url) -> Result<()> {
    let (bytes, remux) = download(&client, source, Path::new(".")).await?;
    send(json!({"bytes":bytes,"done":true,"remux":remux}))
}

async fn download(client: &impl Fetch, source: Url, folder: &Path) -> Result<(u64, bool)> {
    let (init, segments) = resolve(client, source).await?;
    let remux = init.is_none();
    let target = folder.join(if remux { "input.ts" } else { "video.part" });
    let file = tempfile::NamedTempFile::new_in(folder).map_err(|_| "storage")?;
    let mut output = Output {
        file,
        bytes: 0,
        tick: Instant::now(),
    };
    if let Some(init) = init {
        let data = read(client.fetch(init, 120).await?, 32 << 20).await?;
        let mut mp4 = media::Mp4::init(&data)?;
        output.append(&data)?;
        for url in segments {
            let data = read(
                client.fetch(url, 120).await?,
                (LIMIT - output.bytes).min(128 << 20) as usize,
            )
            .await?;
            mp4.fragment(&data)?;
            output.append(&data)?;
        }
    } else {
        let mut ts = media::Transport::default();
        for url in segments {
            let mut segment = client.fetch(url, 120).await?;
            let mut size = 0;
            while let Some(bytes) = segment.chunk().await.map_err(|_| "network")? {
                size += bytes.len();
                if size > 512 << 20 {
                    return Err("size");
                }
                ts.feed(&bytes)?;
                output.append(&bytes)?;
            }
            ts.end_segment()?;
        }
        ts.finish()?;
    }
    output.file.flush().map_err(|_| "storage")?;
    output
        .file
        .persist_noclobber(target)
        .map_err(|_| "storage")?;
    Ok((output.bytes, remux))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn muxed_master_and_relative_map() {
        let base = Url::parse("https://cdn.example.org/path/master.m3u8").unwrap();
        let master="#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=400,AUDIO=\"dub\"\ndub.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH = 300, CODECS = \"avc1.42,mp4a.40.2\"\nmedia.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=500,CODECS=\"vp9\"\nvp9.m3u8";
        let Playlist::Master(urls) = parse(master, &base).unwrap() else {
            panic!()
        };
        assert_eq!(urls.len(), 1);
        assert_eq!(urls[0].path(), "/path/media.m3u8");
        let text="#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXT-X-MAP:URI=\"../init.mp4\"\n#EXTINF:4.5,\ns.m4s\n#EXT-X-ENDLIST";
        let Playlist::Vod { init, segments } = parse(text, &urls[0]).unwrap() else {
            panic!()
        };
        assert_eq!(init.unwrap().path(), "/init.mp4");
        assert_eq!(segments[0].path(), "/path/s.m4s");
    }
    #[test]
    fn live_encrypted_or_ambiguous_playlists_are_not_downloadable() {
        let base = Url::parse("https://cdn.example.org/path/master.m3u8").unwrap();
        let valid = "#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXTINF:4.5,\ns.ts\n#EXT-X-ENDLIST";
        assert!(parse(valid, &base).is_ok());
        assert!(parse(valid.trim_end_matches("#EXT-X-ENDLIST"), &base).is_err());
        for tag in [
            "#EXT-X-PLAYLIST-TYPE:EVENT",
            "#EXT-X-KEY:METHOD=AES-128,URI=\"key\"",
            "#EXT-X-BYTERANGE:20",
            "#EXT-X-GAP",
            "#EXT-X-MAP:URI=\"file:///init\"",
            "#EXTINF:NaN,",
        ] {
            assert!(parse(
                &valid.replace("#EXTINF:", &format!("{tag}\n#EXTINF:")),
                &base
            )
            .is_err());
        }
    }
    struct Fixture {
        ts: bool,
        broken: bool,
    }
    const INIT: &[u8] =
        include_bytes!("../../../../../windows-tests/Segmented/fixtures/fmp4/init.mp4");
    const FIRST: &[u8] =
        include_bytes!("../../../../../windows-tests/Segmented/fixtures/fmp4/seg0.m4s");
    const SECOND: &[u8] =
        include_bytes!("../../../../../windows-tests/Segmented/fixtures/fmp4/seg1.m4s");
    const TS0: &[u8] = include_bytes!("../../../../../windows-tests/Segmented/fixtures/ts/seg0.ts");
    const TS1: &[u8] = include_bytes!("../../../../../windows-tests/Segmented/fixtures/ts/seg1.ts");

    impl Fetch for Fixture {
        async fn fetch(&self, url: Url, _seconds: u64) -> Result<reqwest::Response> {
            use reqwest::ResponseBuilderExt;
            let data:&[u8]=match url.path(){
                "/master.m3u8"=>b"#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=200\nvod.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=300\nlive.m3u8",
                "/live.m3u8"=>b"#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXTINF:5,\nnever.ts",
                "/vod.m3u8" if self.ts=>b"#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXTINF:5,\na.ts\n#EXTINF:5,\nb.ts\n#EXT-X-ENDLIST",
                "/vod.m3u8"=>b"#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:5,\na.m4s\n#EXTINF:5,\nb.m4s\n#EXT-X-ENDLIST",
                "/init.mp4"=>INIT,
                "/a.m4s"=>FIRST,
                "/b.m4s" | "/b.ts" if self.broken=>b"broken",
                "/b.m4s"=>SECOND,
                "/a.ts"=>TS0,
                "/b.ts"=>TS1,
                _=>panic!("unexpected segment {url}"),
            };
            Ok(axum::http::Response::builder()
                .url(url)
                .body(data)
                .unwrap()
                .into())
        }
    }

    #[tokio::test]
    async fn save_complete_vod_only_without_overwriting_existing_files() {
        let url = Url::parse("https://cdn.example.org/master.m3u8").unwrap();
        for ts in [false, true] {
            let folder = tempfile::tempdir().unwrap();
            let target = folder
                .path()
                .join(if ts { "input.ts" } else { "video.part" });
            let expected = if ts {
                [TS0, TS1].concat()
            } else {
                [INIT, FIRST, SECOND].concat()
            };
            assert!(
                download(&Fixture { ts, broken: true }, url.clone(), folder.path())
                    .await
                    .is_err()
            );
            assert_eq!(std::fs::read_dir(folder.path()).unwrap().count(), 0);
            let fixture = Fixture { ts, broken: false };
            assert_eq!(
                download(&fixture, url.clone(), folder.path()).await,
                Ok((expected.len() as u64, ts))
            );
            assert_eq!(std::fs::read(&target).unwrap(), expected);
            std::fs::write(&target, b"previous").unwrap();
            assert!(download(&fixture, url.clone(), folder.path())
                .await
                .is_err());
            assert_eq!(std::fs::read(&target).unwrap(), b"previous");
        }
    }
}
