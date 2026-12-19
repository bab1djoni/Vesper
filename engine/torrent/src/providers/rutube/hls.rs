use super::super::http::https;
use percent_encoding::percent_decode_str;
use std::collections::{BTreeMap, HashMap};
use url::Url;

pub(super) fn trusted(base: Option<&Url>, raw: &str) -> Option<Url> {
    if raw.is_empty()
        || raw
            .chars()
            .any(|c| c.is_control() || c.is_whitespace() || c == '\\')
    {
        return None;
    }
    // URL normalization may otherwise discard an empty user-info prefix.
    if let Some(authority) = raw
        .strip_prefix("https://")
        .or_else(|| raw.strip_prefix("//"))
    {
        let host = authority.split(['/', '?']).next()?;
        if host.is_empty() || host.contains('@') {
            return None;
        }
    }
    let url = match base {
        None => Url::parse(raw),
        Some(parent) => parent.join(raw),
    }
    .ok()?;
    if !https(url.as_str()) || (!raw.starts_with("https://") && base.is_none()) {
        return None;
    }
    let path = percent_decode_str(url.path()).decode_utf8().ok()?;
    if path.contains("..") || path.contains('\\') || path.contains('\0') {
        return None;
    }
    let host = url.domain()?;
    (matches!(host, "rutube.ru" | "rtbcdn.ru")
        || host.ends_with(".rutube.ru")
        || host.ends_with(".rtbcdn.ru"))
    .then_some(url)
}

fn lines(body: &str) -> Option<impl Iterator<Item = &str>> {
    let mut lines = body
        .trim_start_matches('\u{feff}')
        .lines()
        .map(str::trim)
        .filter(|s| !s.is_empty());
    if lines.next()? != "#EXTM3U"
        || body.contains("#EXT-X-SESSION-KEY")
        || body.contains("#EXT-X-KEY")
        || body.lines().any(|line| {
            line.len() > 4096 || line.bytes().any(|b| b.is_ascii_control() && b != b'\t')
        })
    {
        return None;
    }
    Some(lines)
}

// Quoted CODECS and URI attributes may contain commas.
fn attributes(mut text: &str) -> Option<HashMap<&str, &str>> {
    let mut fields = HashMap::new();
    while !text.is_empty() {
        let (key, rest) = text.split_once('=')?;
        let key = key.trim();
        if key.is_empty()
            || !key
                .bytes()
                .all(|c| c.is_ascii_uppercase() || c.is_ascii_digit() || c == b'-' || c == b'_')
        {
            return None;
        }
        let (value, tail) = if let Some(quoted) = rest.trim_start().strip_prefix('"') {
            let (value, tail) = quoted.split_once('"')?;
            let tail = tail.trim_start();
            (
                value,
                if tail.is_empty() {
                    ""
                } else {
                    tail.strip_prefix(',')?
                },
            )
        } else {
            rest.split_once(',').unwrap_or((rest, ""))
        };
        if fields.insert(key, value.trim()).is_some() {
            return None;
        }
        text = tail;
    }
    Some(fields)
}

fn resolution(fields: &HashMap<&str, &str>) -> Option<(i32, i32)> {
    let (width, height) = fields.get("RESOLUTION")?.split_once(['x', 'X'])?;
    let width: i32 = width.parse().ok()?;
    let height: i32 = height.parse().ok()?;
    ((1..=32768).contains(&width) && (1..=4320).contains(&height)).then_some((width, height))
}

fn compatible(fields: &HashMap<&str, &str>) -> bool {
    if ["AUDIO", "VIDEO", "SUBTITLES", "CLOSED-CAPTIONS"]
        .iter()
        .any(|name| {
            fields
                .get(name)
                .is_some_and(|s| !s.is_empty() && !s.eq_ignore_ascii_case("NONE"))
        })
    {
        return false;
    }
    let Some(codecs) = fields.get("CODECS") else {
        return true;
    };
    let mut video = false;
    for name in codecs.split(',') {
        let name = name.trim().to_ascii_lowercase();
        match name.split('.').next() {
            Some("avc1" | "avc3" | "hvc1" | "hev1") => video = true,
            Some("mp4a")
                if name
                    .strip_prefix("mp4a.40.")
                    .is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit())) =>
            {
                ()
            }
            _ => return false,
        }
    }
    video
}

pub(super) fn variants(body: &str, base: &Url) -> Vec<(i32, Vec<Url>)> {
    let Some(mut rows) = lines(body) else {
        return vec![];
    };
    let mut choices = Vec::new();
    let mut count = 0;
    while let Some(row) = rows.next() {
        let Some(payload) = row.strip_prefix("#EXT-X-STREAM-INF:") else {
            if !row.starts_with('#')
                || row.starts_with("#EXT-X-DEFINE")
                || row.starts_with("#EXT-X-CONTENT-STEERING")
            {
                return vec![];
            }
            continue;
        };
        count += 1;
        if count > 64 {
            return vec![];
        }
        let Some(path) = rows.next().filter(|s| !s.starts_with('#')) else {
            return vec![];
        };
        let Some(fields) = attributes(payload) else {
            continue;
        };
        let Some((width, height)) = resolution(&fields) else {
            continue;
        };
        let Some(rate) = fields
            .get("BANDWIDTH")
            .and_then(|s| s.parse::<u64>().ok())
            .filter(|v| *v > 0)
        else {
            continue;
        };
        if let Some(url) = trusted(Some(base), path).filter(|_| compatible(&fields)) {
            choices.push((width * height, rate, height, url));
        }
    }
    choices.sort_by_key(|(pixels, rate, ..)| std::cmp::Reverse((*pixels, *rate)));
    let mut groups = BTreeMap::<i32, Vec<Url>>::new();
    for (_, _, height, url) in choices {
        let group = groups.entry(height).or_default();
        if group.len() < 2 && !group.contains(&url) {
            group.push(url)
        }
    }
    groups.into_iter().rev().take(8).collect()
}

// OK only uses the HLS master to map the provider's quality names to actual MP4 heights.
pub(in super::super) fn heights(body: &str) -> HashMap<&str, i32> {
    let mut result = HashMap::new();
    let Some(rows) = lines(body) else {
        return result;
    };
    for line in rows.take(128) {
        let Some(fields) = line.strip_prefix("#EXT-X-STREAM-INF:").and_then(attributes) else {
            continue;
        };
        if let (Some(key), Some((_, height))) = (fields.get("QUALITY"), resolution(&fields)) {
            if !key.is_empty()
                && key
                    .bytes()
                    .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit())
            {
                result.entry(*key).or_insert(height);
            }
        }
    }
    result
}

pub(super) fn media(body: &str, base: &Url, seconds: i32) -> bool {
    let Some(rows) = lines(body) else {
        return false;
    };
    let mut duration = 0.0;
    let mut segments = 0;
    let mut pending = None;
    let mut end = false;
    let mut map = false;
    for row in rows {
        if let Some(payload) = row.strip_prefix("#EXTINF:") {
            let Ok(length) = payload
                .split(',')
                .next()
                .unwrap_or("")
                .trim()
                .parse::<f64>()
            else {
                return false;
            };
            if end || pending.is_some() || !length.is_finite() || length <= 0.0 || length > 604800.0
            {
                return false;
            }
            pending = Some(length);
        } else if let Some(payload) = row.strip_prefix("#EXT-X-MAP:") {
            let Some(fields) = attributes(payload) else {
                return false;
            };
            if end
                || map
                || segments > 0
                || fields.contains_key("BYTERANGE")
                || fields
                    .get("URI")
                    .and_then(|raw| trusted(Some(base), raw))
                    .is_none()
            {
                return false;
            }
            map = true;
        } else if row == "#EXT-X-ENDLIST" {
            if pending.is_some() || end {
                return false;
            }
            end = true;
        } else if let Some(payload) = row.strip_prefix("#EXT-X-TARGETDURATION:") {
            if payload.parse::<u32>().unwrap_or_default() == 0 {
                return false;
            }
        } else if row.starts_with('#') {
            let tag = row.split(':').next().unwrap_or_default();
            if row.contains("URI=")
                || (tag.starts_with("#EXT")
                    && row != "#EXT-X-PLAYLIST-TYPE:VOD"
                    && !matches!(
                        tag,
                        "#EXT-X-VERSION"
                            | "#EXT-X-MEDIA-SEQUENCE"
                            | "#EXT-X-INDEPENDENT-SEGMENTS"
                            | "#EXT-X-DISCONTINUITY"
                            | "#EXT-X-DISCONTINUITY-SEQUENCE"
                            | "#EXT-X-PROGRAM-DATE-TIME"
                            | "#EXT-X-DATERANGE"
                            | "#EXT-X-BITRATE"
                            | "#EXT-X-ALLOW-CACHE"
                            | "#EXT-X-START"
                            | "#EXT-X-SESSION-DATA"
                    ))
            {
                return false;
            }
        } else {
            let Some(length) = pending.take() else {
                return false;
            };
            if end || segments >= 4096 || trusted(Some(base), row).is_none() {
                return false;
            }
            duration += length;
            segments += 1;
        }
    }
    let expected = f64::from(seconds);
    end && segments > 0 && (duration - expected).abs() <= 30.0_f64.max(expected * 0.03)
}
