//! Clear VOD only. Preserve muxed video + audio, never fetch keys or concatenate
//! live streams. The native remuxer handles TS in the private job directory.
use super::{address, get, media, read, Client, Result, Url};
use crate::{cache_policy::HLS_LIMIT as LIMIT, manifest, protocol::send};
use serde_json::json;
use std::{io::Write, path::Path, time::Instant};

enum Playlist {
    Master(Vec<Url>),
    Vod {
        init: Option<Url>,
        segments: Vec<Url>,
    },
}

fn parse(text: &str, origin: &Url, height: u32) -> Result<Playlist> {
    let parsed = manifest::parse(text, height).map_err(|why| {
        if manifest::unsupported(why) {
            "unsupported"
        } else {
            "playlist"
        }
    })?;
    let urls = parsed
        .urls
        .into_iter()
        .map(|line| address(Some(origin), line))
        .collect::<Result<Vec<_>>>()?;
    if let Some(order) = parsed.order {
        return Ok(Playlist::Master(
            order.into_iter().map(|i| urls[i].clone()).collect(),
        ));
    }
    let init = parsed
        .init
        .map(|reference| address(Some(origin), reference))
        .transpose()?;
    Ok(Playlist::Vod {
        init,
        segments: urls,
    })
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

async fn playlist(client: &impl Fetch, url: Url, height: u32) -> Result<Playlist> {
    let response = client.fetch(url, 12).await?;
    let base = response.url().clone();
    let bytes = read(response, 1 << 20).await?;
    parse(
        std::str::from_utf8(&bytes).map_err(|_| "playlist")?,
        &base,
        height,
    )
}

async fn resolve(client: &impl Fetch, source: Url, height: u32) -> Result<(Option<Url>, Vec<Url>)> {
    match playlist(client, source, height).await? {
        Playlist::Vod { init, segments } => Ok((init, segments)),
        Playlist::Master(variants) => {
            for url in variants {
                match playlist(client, url, height).await {
                    Ok(Playlist::Vod { init, segments }) => return Ok((init, segments)),
                    Ok(Playlist::Master(_)) | Err("unsupported") => continue,
                    Err(error) => return Err(error),
                }
            }
            Err("unsupported")
        }
    }
}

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

pub(super) async fn save(client: Client, source: Url, height: u32) -> Result<()> {
    let (bytes, remux) = download(&client, source, Path::new("."), height).await?;
    send(json!({"bytes":bytes,"done":true,"remux":remux}))
}

async fn download(
    client: &impl Fetch,
    source: Url,
    folder: &Path,
    height: u32,
) -> Result<(u64, bool)> {
    let (init, segments) = resolve(client, source, height).await?;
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
    fn explicit_quality_never_silently_downloads_another_variant() {
        let url = Url::parse("https://cdn.example.org/master.m3u8").unwrap();
        let master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=400,RESOLUTION=1920x1080\nhigh.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=200,RESOLUTION=1280x720\nlow.m3u8";
        let Playlist::Master(urls) = parse(master, &url, 720).unwrap() else {
            panic!()
        };
        assert_eq!(urls, vec![url.join("low.m3u8").unwrap()]);
        let Playlist::Master(urls) = parse(master, &url, 480).unwrap() else {
            panic!()
        };
        assert!(urls.is_empty());
    }

    #[test]
    fn muxed_master_and_relative_map() {
        let base = Url::parse("https://cdn.example.org/path/master.m3u8").unwrap();
        let master="#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=400,AUDIO=\"dub\"\ndub.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH = 300, CODECS = \"avc1.42,mp4a.40.2\"\nmedia.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=500,CODECS=\"vp9\"\nvp9.m3u8";
        let Playlist::Master(urls) = parse(master, &base, 0).unwrap() else {
            panic!()
        };
        assert_eq!(urls.len(), 1);
        assert_eq!(urls[0].path(), "/path/media.m3u8");
        let text="#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXT-X-MAP:URI=\"../init.mp4\"\n#EXTINF:4.5,\ns.m4s\n#EXT-X-ENDLIST";
        let Playlist::Vod { init, segments } = parse(text, &urls[0], 0).unwrap() else {
            panic!()
        };
        assert_eq!(init.unwrap().path(), "/init.mp4");
        assert_eq!(segments[0].path(), "/path/s.m4s");
    }
    #[test]
    fn live_encrypted_or_ambiguous_playlists_are_not_downloadable() {
        let base = Url::parse("https://cdn.example.org/path/master.m3u8").unwrap();
        let valid = "#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXTINF:4.5,\ns.ts\n#EXT-X-ENDLIST";
        assert!(parse(valid, &base, 0).is_ok());
        assert!(parse(valid.trim_end_matches("#EXT-X-ENDLIST"), &base, 0).is_err());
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
                &base,
                0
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
                download(&Fixture { ts, broken: true }, url.clone(), folder.path(), 0)
                    .await
                    .is_err()
            );
            assert_eq!(std::fs::read_dir(folder.path()).unwrap().count(), 0);
            let fixture = Fixture { ts, broken: false };
            assert_eq!(
                download(&fixture, url.clone(), folder.path(), 0).await,
                Ok((expected.len() as u64, ts))
            );
            assert_eq!(std::fs::read(&target).unwrap(), expected);
            std::fs::write(&target, b"previous").unwrap();
            assert!(download(&fixture, url.clone(), folder.path(), 0)
                .await
                .is_err());
            assert_eq!(std::fs::read(&target).unwrap(), b"previous");
        }
    }
}
