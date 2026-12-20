//! Shared clear HLS VOD parser. No network, files or retained playlist data.
use super::cache_policy::{variant_order, Variant};
use std::collections::BTreeMap;
type Result<T> = std::result::Result<T, &'static str>;

type Attributes<'a> = BTreeMap<&'a str, &'a str>;

fn attributes(mut text: &str) -> Result<Attributes<'_>> {
    let mut attrs = BTreeMap::new();
    while !text.is_empty() {
        let (key, rest) = text.split_once('=').ok_or("Malformed HLS attribute list")?;
        let key = key.trim();
        let rest = rest.trim_start();
        if key.is_empty()
            || !key
                .bytes()
                .all(|c| c.is_ascii_uppercase() || c.is_ascii_digit() || matches!(c, b'-' | b'_'))
        {
            return Err("Malformed HLS attribute list");
        }
        let (value, next) = if let Some(quoted) = rest.strip_prefix('"') {
            let (value, end) = quoted
                .split_once('"')
                .ok_or("Malformed HLS attribute list")?;
            let end = end.trim_start();
            (
                value,
                if end.is_empty() {
                    ""
                } else {
                    end.strip_prefix(',')
                        .ok_or("Malformed HLS attribute list")?
                },
            )
        } else {
            let (value, next) = rest.split_once(',').unwrap_or((rest, ""));
            (value.trim(), next)
        };
        if attrs.insert(key, value).is_some() {
            return Err("Malformed HLS attribute list");
        }
        text = next.trim_start();
    }
    Ok(attrs)
}

fn variant(attrs: Attributes<'_>) -> Result<Variant> {
    let bandwidth = attrs
        .get("BANDWIDTH")
        .ok_or("missing bandwidth")?
        .trim()
        .parse::<i64>()
        .ok()
        .filter(|&v| v > 0)
        .ok_or("invalid bandwidth")? as u64;
    let (width, height) = if let Some(res) = attrs.get("RESOLUTION") {
        let (w, h) = res
            .trim()
            .split_once(['x', 'X'])
            .ok_or("invalid resolution")?;
        let dim = |s: &str| {
            s.parse::<u32>()
                .ok()
                .filter(|v| (1..=32768).contains(v))
                .ok_or("invalid resolution")
        };
        (dim(w)?, dim(h)?)
    } else {
        (0, 0)
    };
    let muxed = ["AUDIO", "VIDEO", "SUBTITLES", "CLOSED-CAPTIONS"]
        .iter()
        .all(|key| {
            attrs.get(key).is_none_or(|value| {
                value.trim().is_empty() || value.trim().eq_ignore_ascii_case("NONE")
            })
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

/// Only parses text. Resolve and validate every URI against the final response URL
/// in the transport, including candidates that will not be selected.
#[derive(serde::Serialize)]
pub(crate) struct Manifest<'a> {
    pub urls: Vec<&'a str>,
    pub durations: Vec<f64>,
    pub init: Option<&'a str>,
    pub order: Option<Vec<usize>>,
}

pub(crate) const MAX_VARIANTS: usize = 64;
pub(crate) const MAX_SEGMENTS: usize = 4096;

pub(crate) fn unsupported(reason: &str) -> bool {
    matches!(
        reason,
        "Encrypted HLS"
            | "Live HLS"
            | "Live or event HLS"
            | "Byte-range HLS"
            | "I-frame-only HLS"
            | "Low-latency or delta HLS"
            | "HLS variable substitution"
            | "Multiple or late HLS maps"
            | "Unsupported HLS tag"
            | "Nested master playlists"
    )
}

pub(crate) fn parse(text: &str, height: u32) -> Result<Manifest<'_>> {
    if text.len() > 1 << 20 {
        return Err("HLS playlist too large");
    }
    let mut urls = Vec::new();
    let mut durations = Vec::new();
    let mut variants = Vec::new();
    let mut init = None;
    let (mut header, mut master, mut pending, mut target, mut end) =
        (false, false, false, false, false);
    for raw in text.trim_start_matches('\u{feff}').lines() {
        if raw.len() > 4096 {
            return Err("HLS playlist line is too long");
        }
        if raw.chars().any(|c| c.is_control() && c != '\t') {
            return Err("HLS playlist contains control characters");
        }
        let line = raw.trim();
        if line.is_empty() {
            continue;
        }
        if !header {
            if line != "#EXTM3U" {
                return Err("Not an HLS playlist");
            }
            header = true;
            continue;
        }
        if !line.starts_with('#') {
            if !pending {
                return Err(if master {
                    "unexpected URI"
                } else {
                    "segment without duration"
                });
            }
            if urls.len() >= MAX_SEGMENTS {
                return Err("too many segments");
            }
            urls.push(line);
            pending = false;
            continue;
        }
        if master && pending {
            return Err("missing variant URI");
        }
        let (tag, data) = line.split_once(':').unwrap_or((line, ""));
        let data = data.trim();
        match tag {
            "#EXT-X-STREAM-INF" | "#EXT-X-MEDIA" | "#EXT-X-I-FRAME-STREAM-INF" => {
                if !durations.is_empty() || target || end || init.is_some() {
                    return Err("Nested master playlists");
                }
                master = true;
                let attrs = attributes(data)?;
                if tag == "#EXT-X-STREAM-INF" {
                    if variants.len() >= MAX_VARIANTS {
                        return Err("too many variants");
                    }
                    variants.push(variant(attrs)?);
                    pending = true;
                }
            }
            "#EXTINF" if !master && !pending && !end => {
                let duration = data
                    .split(',')
                    .next()
                    .unwrap_or("")
                    .trim()
                    .parse::<f64>()
                    .ok()
                    .filter(|&n| n > 0.0 && n <= 604800.0)
                    .ok_or("invalid segment duration")?;
                durations.push(duration);
                pending = true;
            }
            "#EXT-X-TARGETDURATION" if !master => {
                if !data.parse::<i64>().is_ok_and(|s| s > 0) {
                    return Err("invalid target duration");
                }
                target = true;
            }
            "#EXT-X-MEDIA-SEQUENCE" if !master => {
                if !data.parse::<i64>().is_ok_and(|s| s >= 0) {
                    return Err("invalid media sequence");
                }
            }
            "#EXT-X-ENDLIST" if !master && line == tag => {
                if pending {
                    return Err("missing segment URI");
                }
                end = true;
            }
            "#EXT-X-KEY" | "#EXT-X-SESSION-KEY" => {
                if attributes(data)?.get("METHOD") != Some(&"NONE") {
                    return Err("Encrypted HLS");
                }
            }
            "#EXT-X-MAP" if !master => {
                let attrs = attributes(data)?;
                if attrs.contains_key("BYTERANGE") {
                    return Err("Byte-range HLS");
                }
                let reference = *attrs
                    .get("URI")
                    .filter(|s| !s.trim().is_empty())
                    .ok_or("map without URI")?;
                if !urls.is_empty() || init.is_some_and(|v| v != reference) {
                    return Err("Multiple or late HLS maps");
                }
                init = Some(reference);
            }
            "#EXT-X-PLAYLIST-TYPE" if !master => match data {
                "VOD" => {}
                "EVENT" => return Err("Live or event HLS"),
                _ => return Err("invalid playlist type"),
            },
            "#EXT-X-VERSION" if data.parse::<i32>().is_ok_and(|n| n > 0) => {}
            "#EXT-X-BYTERANGE" => return Err("Byte-range HLS"),
            "#EXT-X-GAP" => return Err("segment gap"),
            "#EXT-X-I-FRAMES-ONLY" => return Err("I-frame-only HLS"),
            "#EXT-X-PART"
            | "#EXT-X-PART-INF"
            | "#EXT-X-PRELOAD-HINT"
            | "#EXT-X-RENDITION-REPORT"
            | "#EXT-X-SKIP"
            | "#EXT-X-SERVER-CONTROL" => return Err("Low-latency or delta HLS"),
            "#EXT-X-DEFINE" => return Err("HLS variable substitution"),
            "#EXT-X-START" | "#EXT-X-SESSION-DATA" => {
                attributes(data)?;
            }
            "#EXT-X-INDEPENDENT-SEGMENTS" if line == tag => {}
            "#EXT-X-DISCONTINUITY"
            | "#EXT-X-DISCONTINUITY-SEQUENCE"
            | "#EXT-X-PROGRAM-DATE-TIME"
            | "#EXT-X-DATERANGE"
            | "#EXT-X-BITRATE"
            | "#EXT-X-ALLOW-CACHE"
                if !master => {}
            _ if !tag.starts_with("#EXT") => {}
            _ => return Err("Unsupported HLS tag"),
        }
    }
    if !header {
        return Err("Not an HLS playlist");
    }
    if pending {
        return Err(if master {
            "missing variant URI"
        } else {
            "missing segment URI"
        });
    }
    if !master && !target {
        return Err("missing target duration");
    }
    if !master && !end {
        return Err("Live HLS");
    }
    if urls.is_empty() {
        return Err("empty HLS playlist");
    }
    Ok(Manifest {
        urls,
        durations,
        init,
        order: master.then(|| variant_order(&variants, height)),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn separate_master_and_media_even_for_irregular_ordering() {
        let master = "#EXT-X-STREAM-INF:BANDWIDTH=500\nsub.m3u8";
        let media = "#EXT-X-TARGETDURATION:5\n#EXTINF:4,\nclip.ts\n#EXT-X-ENDLIST";
        for (a, b) in [(master, media), (media, master)] {
            assert!(parse(&format!("#EXTM3U\n{a}\n{b}"), 0).is_err());
        }
    }

    #[test]
    fn refuse_ambiguous_encryption_or_map_before_resolving_uris() {
        for tag in [
            r#"#EXT-X-KEY:METHOD=NONE,METHOD=AES-128,URI="key""#,
            r#"#EXT-X-SESSION-KEY:METHOD=AES-128,URI="key""#,
            r#"#EXT-X-MAP:URI="a",URI="b""#,
        ] {
            assert!(parse(
                &format!(
                    "#EXTM3U\n{tag}\n#EXT-X-TARGETDURATION:5\n#EXTINF:4,\nclip.ts\n#EXT-X-ENDLIST"
                ),
                0
            )
            .is_err());
        }
    }
}
